// Pieces the basic edition needs: group upkeep by realm, tank pulls, following a bot leader, and escaping a lost fight.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using DOL.GS.Commands;
using DOL.GS.Quests;

namespace DOL.GS.Autopilot
{
    public static class DrCompat
    {
        public static List<DataQuest> GetActiveDataQuests(this GamePlayer p) => p.QuestList.Keys.OfType<DataQuest>().ToList();
    }

    public sealed partial class AutopilotSession
    {
        /// <summary>Wanted group size, counting the player. /autopilot group 1-8</summary>
        public static int GroupTarget = 8;

        private string[] Helpers => OnlyTrolls ? TrollClasses : _p.Realm switch
        {
            eRealm.Hibernia => new[] { "hero", "druid", "eldritch", "bard", "enchanter", "champion", "warden", "ranger" },
            eRealm.Albion => new[] { "armsman", "cleric", "wizard", "paladin", "mercenary", "sorcerer", "friar", "scout" },
            _ => new[] { "warrior", "healer", "runemaster", "shaman", "berserker", "spiritmaster", "thane", "hunter" },
        };
        private string[] ExtraHelpers => Helpers;
        private string HealerClass => GroupTarget < 2 ? "off" : OnlyTrolls ? "shaman" : _p.Realm switch { eRealm.Hibernia => "druid", eRealm.Albion => "cleric", _ => "healer" };

        private List<GameLiving> Members => _p.Group?.GetMembersInTheGroup().ToList() ?? new List<GameLiving> { _p };
        private bool FullGroup => Members.Count >= 7;
        private bool ConFits(int con) => FullGroup ? con >= -1 && con <= 1 : con >= -2 && con <= 0;
        private bool MobFits(GameNPC n, int con) => ConFits(con);
        private bool BotLeads => _p.Group?.LivingLeader is GameBot;

        private long _nextGroupCall;
        private readonly Dictionary<GameBot, long> _deadSince = new();

        /// <summary>A called helper that has been dead for over a minute (no one could resurrect it) is let go; a new one is called.</summary>
        private void ReplaceDeadHelpers(long now)
        {
            var bots = Members.OfType<GameBot>().ToList();
            foreach (var gone in _deadSince.Keys.Where(b => b.IsAlive || !bots.Contains(b)).ToList()) _deadSince.Remove(gone);
            foreach (var b in bots.Where(b => !b.IsAlive && b.IsTemporaryGroupHelper))
            {
                if (!_deadSince.TryGetValue(b, out long at)) { _deadSince[b] = now; continue; }
                if (now - at < 60000) continue;
                _deadSince.Remove(b);
                LogEvent(_p.Name, $"{b.Name} stayed dead; calling a replacement.");
                try { _p.Group?.RemoveMember(b); b.Delete(); } catch (Exception e) { LogEvent(_p.Name, "Couldn't let the dead helper go: " + e.Message); }
            }
        }

        /// <summary>Calls one helper at a time until the group has GroupTarget members. True if it called one.</summary>
        private bool KeepGroup()
        {
            long now = Environment.TickCount64;
            if (GroupTarget < 2 || BotLeads || !_p.IsAlive || now < _nextGroupCall) return false;
            if (_p.Group != null && _p.Group.Leader != _p) return false;
            ReplaceDeadHelpers(now);
            KeepTrollsOnly();
            int size = Members.Count;
            if (size >= GroupTarget) return false;
            // Seats kept for guild members (AutopilotCycle), as long as there are some to bring in.
            if (Cycling && _ramp >= 3 && size - Recruits.Count >= GroupTarget - CycleSeats
                && AutonomousBotGuilds.OnlineMembers(_p.Guild).Any(b => b.IsAlive && b.Level < _p.Level)) return false;
            _nextGroupCall = now + 4000;
            var have = Members.OfType<GameBot>().Where(b => b.CharacterClass != null)
                              .Select(b => ((eCharacterClass)b.CharacterClass.ID).ToString().ToLowerInvariant()).ToHashSet();
            string next = Helpers.FirstOrDefault(c => !have.Contains(c)) ?? Helpers[0];
            Say($"Calling a {next} ({size + 1} of {GroupTarget}).");
            CallHelper(next);
            return true;
        }

        private GameBot GroupTank() => Members.OfType<GameBot>()
            .Where(b => b.IsAlive && b.Stance != eBotStance.Passive && BotPartyRoles.IsTank(b) && !b.IsCrowdControlled && b.CurrentRegionID == _p.CurrentRegionID && _p.IsWithinRadius(b, 2000))
            .OrderByDescending(b => b.Level).ThenBy(b => b.Name).FirstOrDefault();

        private GameNPC _pullTarget;
        private long _pullOrderedAt, _nextPullTry, _afterRideUntil;
        private int _pullRefusals;
        private readonly Dictionary<GameNPC, long> _pullSkip = new();

        /// <summary>With a tank in the group, the tank goes first (the same as /pull). True while waiting for it.</summary>
        private bool TankPullThink()
        {
            var tank = GroupTank();
            if (tank == null || _p.InCombat || _resting || BotLeads) { _pullTarget = null; return false; }
            long now = Environment.TickCount64;
            foreach (var k in _pullSkip.Where(kv => kv.Value < now).Select(kv => kv.Key).ToList()) _pullSkip.Remove(k);
            if (_pullTarget != null)
            {
                if (!_pullTarget.IsAlive || _pullTarget.ObjectState != GameObject.eObjectState.Active) { _pullTarget = null; return false; }
                if (_pullTarget.InCombat) { _target = _pullTarget; _pullTarget = null; return false; }
                if (now - _pullOrderedAt > 20000) { _pullSkip[_pullTarget] = now + 120000; _pullTarget = null; return false; }
                State = $"{tank.Name} is pulling {_pullTarget.Name}";
                return true;
            }
            // Helpers are put away during a ride: get off when there's something to hunt close by, then give the tank a
            // moment to come back before the pull.
            if (_steed != null)
            {
                var near = FindPrey();
                if (near == null || _pullSkip.ContainsKey(near) || !_p.IsWithinRadius(near, 1300)) return false;
                Dismount();
                _afterRideUntil = now + 8000;
                return true;
            }
            if (tank.StowedForRide && now < _afterRideUntil) { State = "waiting for the group after the ride"; return true; }
            if (now < _nextPullTry) return true;
            var prey = FindPrey();
            if (prey == null || _pullSkip.ContainsKey(prey) || !_p.IsWithinRadius(prey, 1500)) return false;
            if (_steed != null) Dismount();
            string answer = PlayerLedPullCoordinator.Begin(_p, prey);
            if (answer != null && answer.Contains("cancelled")) { if (++_pullRefusals >= 4) { _pullRefusals = 0; _pullSkip[prey] = now + 120000; } _nextPullTry = now + 2000; State = "getting the tank ready"; return true; }
            _pullRefusals = 0;
            _pullTarget = prey; _pullOrderedAt = now;
            LogEvent(_p.Name, $"Pull: {prey.Name} (level {prey.Level}) - {answer}");
            return true;
        }

        /// <summary>In a group a bot leads: stay near it and help with its fights (the assist code does the fighting).</summary>
        private bool FollowBotLeader()
        {
            if (!BotLeads) return false;
            var lead = _p.Group.LivingLeader;
            State = "following " + lead.Name;
            if (_p.InCombat || lead.CurrentRegionID != _p.CurrentRegionID) return true;
            int d = _p.GetDistanceTo(lead);
            if (d > 500 && (!Traveling || Vector3.Distance(TripGoal, Pos(lead)) > 400)) Travel(Pos(lead));
            else if (d <= 300 && _steed != null) Dismount();
            return true;
        }

        private int MyMushroomsNear(GameLiving t) =>
            t.GetNPCsInRadius(1000).Count(n => n.IsAlive && n.Brain is DOL.AI.Brain.TurretFNFBrain b && b.GetPlayerOwner() == _p);

        private void StopDriving() { if (_steed != null) Dismount(); else _travelDest = null; }

        private long _escapeUntil;
        private long _lastEscapeAt = -60000;
        /// <summary>Runs away from a fight that is going badly. True while escaping.</summary>
        private bool Escape()
        {
            if (Environment.TickCount64 < _escapeUntil)
            {
                State = "escaping";
                if (!Traveling) _escapeUntil = 0; // arrived
                return _escapeUntil != 0;
            }
            if (!_p.InCombat || _p.HealthPercent >= (Camping ? 45 : 25)) return false;
            if (Camping) { TankSaveMe(); return false; }

            var enemies = _p.GetNPCsInRadius(1500)
                .Where(n => n != null && n.IsAlive && n.Realm == eRealm.None && (n.TargetObject == _p || n.TargetObject == _p.ControlledBrain?.Body))
                .ToList();
            if (enemies.Count == 0) return false;

            var me = Pos(_p);
            var away = enemies.Aggregate(Vector3.Zero, (acc, n) => acc + (me - Pos(n)));
            away = away == Vector3.Zero ? new Vector3(1, 0, 0) : Vector3.Normalize(new Vector3(away.X, away.Y, 0));
            var dest = me + away * 2500;
            var nav = PathfindingProvider.Instance;
            if (_p.CurrentZone != null && nav.IsAvailable && nav.HasNavmesh(_p.CurrentZone))
                dest = nav.GetClosestPoint(_p.CurrentZone, dest, 1500, 1500, 1500, nav.DefaultFilters)
                       ?? nav.GetRandomPoint(_p.CurrentZone, me, 2500, nav.DefaultFilters) ?? dest;
            _target = null;
            if (_p.IsCasting) _p.StopCurrentSpellcast();
            if (Travel(dest))
            {
                _escapeUntil = Environment.TickCount64 + 15000;
                _lastEscapeAt = Environment.TickCount64;
                _resting = true;
                Say($"Health {_p.HealthPercent}%: getting out of this fight.");
                NoteTrouble("escaped a fight");
                return true;
            }
            return false;
        }

    }
}
