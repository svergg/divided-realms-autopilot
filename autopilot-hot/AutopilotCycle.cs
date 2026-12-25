// Guild members cycled through the camp group (owner: "can we cycle them in and out like we did before"). Two seats of the
// group are for guild members: the lowest levels come first, wait passively at a safe spot inside group-XP range while the rest
// of the group fights, join in once they are close to the player's level, and go home when they have caught up (or after
// 20 minutes), so the next ones come in. /autopilot cycle on|off|<seats 1-5>
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using DOL.AI.Brain;

namespace DOL.GS.Autopilot
{
    public sealed partial class AutopilotSession
    {
        public static bool CycleOn = false;     // owner, 12/23: "fill the group with helpers"; /autopilot cycle on brings the guild back in
        public static int CycleSeats = 2;
        private const string HomeKey = "AutopilotCycleHome", SinceKey = "AutopilotCycleSince";
        private long _nextCycle, _safeAt, _nextCycleIn;
        private Vector3? _safeSpot;
        private Vector3 _safeFor;
        private readonly Dictionary<GameBot, long> _cycleDead = new();
        private readonly Dictionary<string, long> _cycleSkip = new();

        private bool Cycling => CycleOn && WavesOn && GroupTarget > 4 && _p.Guild is { IsStartingGuild: false } && !BotLeads;
        private List<GameBot> Recruits => Members.OfType<GameBot>().Where(b => b.IsAutonomousWorldBot && !b.IsTemporaryGroupHelper).ToList();
        private bool TooLow(GameBot b) => b.Level < _p.Level - 3;
        /// <summary>Members who take part in the fights (not the ones waiting at the safe spot).</summary>
        private int Fighters => Members.Count(m => m is not GameBot b || b.IsTemporaryGroupHelper || !b.IsAutonomousWorldBot || !TooLow(b));

        private void CycleThink()
        {
            long now = Environment.TickCount64;
            if (now < _nextCycle) return;
            _nextCycle = now + 2000;
            var inGroup = Recruits;
            if (!Cycling || !_waveSpot.HasValue || _waveRegion != _p.CurrentRegionID)
            {
                if (!Cycling) foreach (var b in inGroup) CycleOut(b, "cycling is off");
                return;
            }
            var safe = SafeSpot(now);
            // More in than there are seats: the highest goes home.
            if (inGroup.Count > CycleSeats) { CycleOut(inGroup.OrderByDescending(b => b.Level).First(), "seat needed for the fighters"); return; }

            foreach (var b in inGroup)
            {
                if (!b.IsAlive)
                {
                    if (!_cycleDead.TryGetValue(b, out long at)) _cycleDead[b] = now;
                    else if (now - at > 60000) { _cycleDead.Remove(b); CycleOut(b, "died"); }
                    continue;
                }
                _cycleDead.Remove(b);
                long since = b.TempProperties.GetProperty<long>(SinceKey);
                if (since == 0) b.TempProperties.SetProperty(SinceKey, now);
                if (b.Level >= _p.Level) { CycleOut(b, $"caught up at level {b.Level}"); continue; }
                if (since != 0 && now - since > 20 * 60000 && !b.InCombat) { CycleOut(b, $"had its turn, level {b.Level}"); continue; }
                if (!TooLow(b))
                {
                    if (b.Stance == eBotStance.Passive)
                    {
                        b.Stance = eBotStance.Auto;
                        b.MoveTo(_p.CurrentRegionID, _p.X + 60, _p.Y + 60, _p.Z, b.Heading);
                        LogEvent(_p.Name, $"Cycle: {b.Name} is level {b.Level} and fights along now.");
                    }
                    continue;
                }
                b.Stance = eBotStance.Passive;
                if (b.IsAttacking) b.StopAttack();
                (b.Brain as BotBrain)?.ClearAggroList();
                if (b.CurrentRegionID != _p.CurrentRegionID || Vector2.Distance(new Vector2(b.X, b.Y), new Vector2(safe.X, safe.Y)) > 250)
                {
                    b.StopFollowing();
                    b.MoveTo(_p.CurrentRegionID, (int)safe.X, (int)safe.Y, (int)safe.Z, b.Heading);
                }
            }

            if (_p.InCombat || _wave.Count > 0 || now < _nextCycleIn || _p.Group == null || _p.Group.Leader != _p) return;
            if (Recruits.Count >= CycleSeats || _ramp < 3) return;     // the first waves with a full group of fighters
            _nextCycleIn = now + 4000;
            var members = AutonomousBotGuilds.OnlineMembers(_p.Guild).ToList();
            var next = members.Where(b => b.IsAlive && b.Level < _p.Level && b.Group == null && !b.InCombat && !b.IsTemporaryGroupHelper
                                          && BotGroupInvite.DutyOf(b) == BotGroupInvite.Duty.None
                                          && !(_cycleSkip.TryGetValue(b.Name, out long until) && until > now))
                              .OrderBy(b => b.Level).ThenBy(b => b.Experience).FirstOrDefault();
            if (next == null) return;
            // Make room: the extra called helpers go first; the tank, the healer and two more always stay.
            if (_p.Group.MemberCount >= GroupTarget)
            {
                var helpers = Members.OfType<GameBot>().Where(b => b.IsTemporaryGroupHelper).ToList();
                var extra = helpers.Count <= GroupTarget - 1 - CycleSeats ? null : helpers.Where(b => b.CharacterClass != null)
                    .OrderByDescending(b => Array.IndexOf(Helpers, ((eCharacterClass)b.CharacterClass.ID).ToString().ToLowerInvariant())).First();
                if (extra == null) return;
                LogEvent(_p.Name, $"Cycle: {extra.Name} leaves to make room for a guild member.");
                _p.Group.RemoveMember(extra);
                if (extra.ObjectState == GameObject.eObjectState.Active) extra.Delete();
            }
            next.TempProperties.SetProperty(HomeKey, $"{next.CurrentRegionID},{next.X},{next.Y},{next.Z}");
            next.TempProperties.SetProperty(SinceKey, now);
            bool ok = BotGroupInvite.TryInvite(_p, next) && next.Group == _p.Group;
            _cycleSkip[next.Name] = now + (ok ? 60000 : 10 * 60000);
            if (ok)
            {
                next.Stance = TooLow(next) ? eBotStance.Passive : eBotStance.Auto;
                next.StopFollowing();
                next.MoveTo(_p.CurrentRegionID, (int)safe.X, (int)safe.Y, (int)safe.Z, next.Heading);
            }
            LogEvent(_p.Name, $"Cycle: {next.Name} (level {next.Level} {(eCharacterClass)next.CharacterClass.ID}) {(ok ? "comes in" : "could not join")}; {members.Count(b => b.Level < _p.Level)} of {members.Count} guild members are below level {_p.Level}.");
        }

        private void CycleOut(GameBot b, string why)
        {
            try
            {
                _cycleSkip[b.Name] = Environment.TickCount64 + 60000;
                b.Group?.RemoveMember(b);
                b.Stance = eBotStance.Auto;
                var home = b.TempProperties.GetProperty<string>(HomeKey)?.Split(',');
                b.TempProperties.RemoveProperty(HomeKey); b.TempProperties.RemoveProperty(SinceKey);
                if (b.IsAlive && home?.Length == 4) b.MoveTo(ushort.Parse(home[0]), int.Parse(home[1]), int.Parse(home[2]), int.Parse(home[3]), b.Heading);
                LogEvent(_p.Name, $"Cycle: {b.Name} goes home ({why}).");
            }
            catch (Exception e) { LogEvent(_p.Name, $"Cycle: {b.Name} couldn't be sent home: {e.GetBaseException().Message}"); }
        }

        /// <summary>The quietest walkable point 2,000 to 3,200 from camp: out of the waves' sight, inside group-XP range.</summary>
        private Vector3 SafeSpot(long now)
        {
            var camp = _waveSpot.Value;
            if (_safeSpot.HasValue && Vector3.Distance(_safeFor, camp) < 50 && now - _safeAt < 5 * 60000) return _safeSpot.Value;
            var old = _safeSpot.HasValue && Vector3.Distance(_safeFor, camp) < 50 ? _safeSpot : null;
            _safeAt = now; _safeFor = camp;
            var mobs = _p.CurrentRegion.Objects.OfType<GameNPC>().Where(n => n != null && n.IsAlive && n.Realm == eRealm.None && !_wave.Contains(n)
                           && (n.Flags & GameNPC.eFlags.PEACE) == 0 && Vector2.Distance(new Vector2(n.X, n.Y), new Vector2(camp.X, camp.Y)) < 6000)
                           .Select(n => new Vector2(n.X, n.Y)).ToList();
            float Clear(Vector3 v) => mobs.Count == 0 ? 99999 : mobs.Min(m => Vector2.Distance(m, new Vector2(v.X, v.Y)));
            if (old.HasValue && Clear(old.Value) > 900) return old.Value;      // still quiet: don't move them around
            var nav = PathfindingProvider.Instance;
            Vector3 best = camp; float bestClear = -1;
            foreach (int r in new[] { 2000, 2600, 3200 })
                for (int k = 0; k < 24; k++)
                {
                    double a = Math.PI * 2 * k / 24;
                    var raw = new Vector3((float)(camp.X + Math.Cos(a) * r), (float)(camp.Y + Math.Sin(a) * r), camp.Z);
                    var zone = _p.CurrentRegion.GetZone((int)raw.X, (int)raw.Y);
                    if (zone == null || !nav.IsAvailable || !nav.HasNavmesh(zone)) continue;
                    var floor = nav.GetClosestPoint(zone, raw, 300, 300, 1500, nav.DefaultFilters);
                    if (!floor.HasValue) continue;
                    float c = Clear(floor.Value);
                    if (c > bestClear) { bestClear = c; best = floor.Value; }
                }
            _safeSpot = best;
            LogEvent(_p.Name, $"Cycle: safe spot ({(int)best.X},{(int)best.Y}), {(int)Vector3.Distance(best, camp)} from camp, nearest monster {(int)bestClear} away.");
            return best;
        }
    }
}
