// Owner, 12/23: "set up 2 other groups cycling in 2 guild members at a time". Two more leveling groups made only of guild
// members, each at its own quiet camp in the player's region: six steady members (tank and healer first, then the highest
// levels) and two seats for the lowest levels, who fight along and
// go home when they have caught up or after 20 minutes, so the next two come in. Each group gets its own waves near its level.
// They count as led by the player (the server then leaves them alone) and hold their camp with the server's own "stay" order.
// /autopilot crews | on | off | 1-3
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using DOL.AI.Brain;

namespace DOL.GS.Autopilot
{
    public sealed partial class AutopilotSession
    {
        public static int CrewsWanted = 2;
        private const int CrewSteady = 6, CrewCycle = 2, CrewTurnMs = 20 * 60000;

        private sealed class Crew
        {
            public int No;
            /// <summary>The server breaks up a group whose members have different jobs (solo hunting, group hunting, ...), so one job each.</summary>
            public eAutonomousObjectiveKind Kind;
            public ushort Region;
            public Vector3 Camp;
            public Group Group;
            public readonly List<GameBot> Steady = new(), Cyclers = new();
            public readonly Dictionary<GameBot, long> Since = new(), Dead = new();
            public readonly List<GameNPC> Wave = new();
            /// <summary>What each monster of this wave is worth, and everyone's experience when it came.</summary>
            public readonly List<long> Worth = new();
            public readonly Dictionary<GameBot, long> XpBefore = new();
            public long NextWave, WaveAt, NextJoin, NextLog;
            public long FormedAt; public int QuickBreaks;
            public int Size = 1, Waves, Deaths, DeathsAtWave, Finished;
            public IEnumerable<GameBot> All => Steady.Concat(Cyclers);
        }

        private readonly List<Crew> _crews = new();
        private readonly Dictionary<string, long> _crewSkip = new();
        private ECSGameTimer _crewTimer;
        private long _nextCrewCamp;
        /// <summary>Spots the server can't plan a route from; it breaks up every group that forms there.</summary>
        private readonly List<Vector3> _badCamps = new();

        private void StartCrews() { _crewTimer ??= new ECSGameTimer(null, CrewTick, 5000); }

        private void StopCrews(string why)
        {
            _crewTimer?.Stop(); _crewTimer = null;
            foreach (var c in _crews.ToList()) EndCrew(c, why);
        }

        private void EndCrew(Crew c, string why)
        {
            foreach (var m in c.Wave) try { if (m.IsAlive && m.ObjectState == GameObject.eObjectState.Active) m.Delete(); } catch { }
            c.Wave.Clear();
            foreach (var b in c.All.ToList()) CrewLeave(c, b, null);
            _crews.Remove(c);
            LogEvent(_p?.Name, $"Group {c.No} ends ({why}).");
        }

        private int CrewTick(ECSGameTimer t)
        {
            if (!Running) return 0;
            try
            {
                if (_p.ObjectState != GameObject.eObjectState.Active) return 2000;
                long now = Environment.TickCount64;
                SellThink();
                bool may = _p.Guild is { IsStartingGuild: false };
                foreach (var c in _crews.Where(c => !may || c.No > CrewsWanted || c.Region != _p.CurrentRegionID).ToList())
                    EndCrew(c, c.Region != _p.CurrentRegionID ? "you left the region" : "switched off");
                if (may && _waveSpot.HasValue && _crews.Count < CrewsWanted && now >= _nextCrewCamp)
                {
                    _nextCrewCamp = now + 15000;
                    var avoid = _crews.Select(c => c.Camp).Append(_waveSpot.Value).Concat(_badCamps).ToList();
                    int level = (int)Math.Round(CrewPool().OrderByDescending(b => b.Level).Take(12).Select(b => (double)b.Level).DefaultIfEmpty(_p.Level).Average());
                    var at = QuietCamp(level, avoid, 6500);
                    if (at.HasValue)
                    {
                        int no = Enumerable.Range(1, CrewsWanted).First(n => _crews.All(c => c.No != n));
                        _crews.Add(new Crew { No = no, Region = _p.CurrentRegionID, Camp = at.Value, NextWave = now + 25000, NextLog = now + 100000 });
                        Say($"Guild group {no} is setting up camp at {(int)at.Value.X}, {(int)at.Value.Y}.");
                    }
                }
                foreach (var c in _crews.ToList())
                    try { CrewThink(c, now); }
                    catch (Exception e) { LogEvent(_p.Name, $"Group {c.No} problem: {e.GetBaseException().Message}"); c.NextJoin = now + 10000; }
            }
            catch (Exception e) { LogEvent(_p?.Name, "Groups problem: " + e.GetBaseException().Message); return 15000; }
            return 1500;
        }

        /// <summary>Guild members who are free to join a group.</summary>
        private List<GameBot> CrewPool()
        {
            long now = Environment.TickCount64;
            return AutonomousBotGuilds.OnlineMembers(_p.Guild).Where(b => b != null && b.IsAlive && b.ObjectState == GameObject.eObjectState.Active && b.IsAutonomousWorldBot
                    && !b.IsTemporaryGroupHelper && !b.InCombat && b.Group == null && !b.IsPlayerLedGroup && BotGroupInvite.DutyOf(b) == BotGroupInvite.Duty.None
                    && !(_crewSkip.TryGetValue(b.Name, out long until) && until > now)).ToList();
        }

        private static eCharacterClass ClassOfBot(GameBot b) => b.CharacterClass == null ? 0 : (eCharacterClass)b.CharacterClass.ID;
        private static bool CrewTank(GameBot b) => ClassOfBot(b) is eCharacterClass.Hero or eCharacterClass.Champion or eCharacterClass.Blademaster;
        private static bool CrewHealer(GameBot b) => ClassOfBot(b) is eCharacterClass.Druid;

        private void CrewThink(Crew c, long now)
        {
            // Who is gone, dead, or done.
            if (c.FormedAt != 0 && c.All.Any() && c.All.All(b => b.Group != c.Group))
            {
                // The server broke up the whole group.
                bool quick = now - c.FormedAt < 30000;
                c.QuickBreaks = quick ? c.QuickBreaks + 1 : 0;
                c.FormedAt = 0;
                foreach (var b in c.All.ToList()) CrewLeave(c, b, null);
                c.NextJoin = now + 10000;
                LogEvent(_p.Name, $"Group {c.No}: the server broke it up{(quick ? " right away" : "")}; forming again.");
                if (c.QuickBreaks >= 2)
                {
                    _badCamps.Add(c.Camp);
                    if (_badCamps.Count > 12) _badCamps.RemoveAt(0);
                    _nextCrewCamp = now + 5000;
                    EndCrew(c, "this camp doesn't work, looking for another");
                }
                return;
            }
            // Someone whose job changed leaves before the server breaks up the whole group.
            foreach (var b in c.All.Where(b => b.Group == c.Group && AutonomousObjectiveAssignments.KindFor(b) != c.Kind).ToList())
                CrewLeave(c, b, "has another job now");
            foreach (var b in c.All.ToList())
            {
                if (b.ObjectState != GameObject.eObjectState.Active || b.Group != c.Group) { CrewLeave(c, b, "left the group"); continue; }
                if (!b.IsAlive)
                {
                    if (!c.Dead.TryGetValue(b, out long at)) { c.Dead[b] = now; c.Deaths++; }
                    else if (now - at > 60000) { _crewSkip[b.Name] = now + 10 * 60000; CrewLeave(c, b, "died and nobody raised them"); }
                    continue;
                }
                c.Dead.Remove(b);
            }
            double steadyLevel = c.Steady.Count == 0 ? 0 : c.Steady.Average(b => b.Level);
            foreach (var b in c.Cyclers.Where(b => b.IsAlive && !b.InCombat).ToList())
                if (c.Steady.Count >= 3 && b.Level >= steadyLevel) { c.Finished++; _crewSkip[b.Name] = now + 5 * 60000; CrewLeave(c, b, $"caught up at level {b.Level}"); }
                else if (now - c.Since[b] > CrewTurnMs) { c.Finished++; _crewSkip[b.Name] = now + 20 * 60000; CrewLeave(c, b, $"had its turn, level {b.Level}"); }

            // Fill: the steady six first, then the two cycling seats.
            // Three at once: the server breaks up a group that has only one member.
            if (now >= c.NextJoin && c.Wave.Count == 0)
            for (int k = 0; k < 3; k++)
            {
                c.NextJoin = now + 2000;
                GameBot next = null; bool steady = c.Steady.Count < CrewSteady;
                var pool = CrewPool();
                if (c.Steady.Count == 0)
                {
                    // The job with the most free members, with a tank and a healer among them.
                    var job = pool.GroupBy(b => AutonomousObjectiveAssignments.KindFor(b)).Where(g => g.Count() >= 3)
                        .OrderByDescending(g => (g.Any(CrewTank) ? 2 : 0) + (g.Any(CrewHealer) ? 1 : 0)).ThenByDescending(g => Math.Min(g.Count(), 8)).ThenByDescending(g => g.Max(b => b.Level)).FirstOrDefault();
                    if (job == null) { c.NextJoin = now + 15000; break; }
                    c.Kind = job.Key;
                }
                pool = pool.Where(b => AutonomousObjectiveAssignments.KindFor(b) == c.Kind).ToList();
                if (steady)
                {
                    var top = pool.OrderByDescending(b => b.Level).ToList();
                    if (!c.Steady.Any(CrewTank)) next = top.FirstOrDefault(CrewTank);
                    else if (!c.Steady.Any(CrewHealer)) next = top.FirstOrDefault(CrewHealer);
                    next ??= top.FirstOrDefault();
                }
                else if (c.Cyclers.Count < CrewCycle)
                    next = pool.Where(b => b.Level < steadyLevel - 1 && b.Level >= steadyLevel - 9).OrderBy(b => b.Level).ThenBy(b => b.Experience).FirstOrDefault();
                if (next == null || c.Steady.Count == 0 && pool.Count < 3) break;
                CrewJoin(c, next, steady, now);
            }

            // Everyone on their spot around the camp.
            int slot = 0;
            foreach (var b in c.All.ToList())
            {
                slot++;
                if (!b.IsAlive || b.InCombat) continue;
                double a = Math.PI * 2 * slot / 8;
                int r = CrewTank(b) ? 60 : 150;
                var at = new Vector3(c.Camp.X + (float)Math.Cos(a) * r, c.Camp.Y + (float)Math.Sin(a) * r, c.Camp.Z);
                bool far = b.CurrentRegionID != c.Region || Vector2.Distance(new Vector2(b.X, b.Y), new Vector2(c.Camp.X, c.Camp.Y)) > 700;
                if (far)
                {
                    b.StopFollowing();
                    b.MoveTo(c.Region, (int)at.X, (int)at.Y, (int)at.Z, b.Heading);
                    PlayerBotStay.Release(new[] { b });
                }
                else if (!PlayerBotStay.IsHeld(b)) PlayerBotStay.Hold(_p, new[] { b });
            }

            CrewWaves(c, now);

            if (now > c.NextLog)
            {
                c.NextLog = now + 5 * 60000;
                if (c.Steady.Count > 0)
                    LogEvent(_p.Name, $"Group {c.No}: {string.Join(", ", c.Steady.Select(b => $"{b.Name} {b.Level} {ClassOfBot(b)}"))} | cycling {string.Join(", ", c.Cyclers.Select(b => $"{b.Name} {b.Level}"))} | waves {c.Waves}, last wave {c.Wave.Count} of size {c.Size}, deaths {c.Deaths}, turns done {c.Finished}.");
            }
        }

        private void CrewWaves(Crew c, long now)
        {
            c.Wave.RemoveAll(m => !m.IsAlive || m.ObjectState != GameObject.eObjectState.Active);
            var alive = c.All.Where(b => b.IsAlive && b.CurrentRegionID == c.Region).ToList();
            if (c.Wave.Count > 0)
            {
                if (now - c.WaveAt > 150000 || alive.Count == 0)
                {
                    LogEvent(_p.Name, $"Group {c.No}: wave took too long, cleared away.");
                    foreach (var m in c.Wave) m.Delete();
                    c.Worth.Clear(); c.XpBefore.Clear();
                    c.Wave.Clear(); c.Size = Math.Max(1, c.Size - 1); c.NextWave = now + 20000;
                    return;
                }
                // Everyone goes for what has come to the camp.
                foreach (var b in alive.Where(b => b.Brain is BotBrain { HasAggro: false }))
                {
                    var m = c.Wave.Where(m => b.IsWithinRadius(m, 900)).OrderBy(m => b.GetDistanceTo(m)).FirstOrDefault();
                    if (m != null) ((BotBrain)b.Brain).ForceAddToAggroList(m, 1);
                }
                return;
            }
            if (c.NextWave == 0)
            {
                ShareXp(c);
                long took = now - c.WaveAt;
                if (c.Deaths > c.DeathsAtWave) c.Size = Math.Max(1, c.Size - 1);
                else if (took < 20000) c.Size = Math.Min(5, c.Size + 1);
                c.NextWave = now + 8000;
                return;
            }
            if (now < c.NextWave || c.Steady.Count < 4 || !alive.Any(CrewTank)) return;
            bool tired = c.All.Any(b => !b.IsAlive || b.InCombat || b.HealthPercent < 70) || alive.Any(b => CrewHealer(b) && b.ManaPercent < 40);
            if (tired && now - c.NextWave < 60000) return;

            double steady = c.Steady.Average(b => b.Level);
            int low = c.Cyclers.Where(b => b.IsAlive).Select(b => (int)b.Level).DefaultIfEmpty(50).Min();
            int level = (int)Math.Round(Math.Max(steady - 2, Math.Min(steady - 1, low + 5)));
            var tank = alive.Where(CrewTank).OrderByDescending(b => b.Level).First();
            level = Math.Clamp(Math.Min(level, tank.Level + 2), 1, 50);
            var look = PickLook(level);
            if (look == null) { c.NextWave = now + 15000; return; }
            c.Worth.Clear(); c.XpBefore.Clear();
            foreach (var b in alive) c.XpBefore[b] = b.Experience;
            double turn = Random.Shared.NextDouble() * Math.PI * 2;
            for (int i = 0; i < c.Size; i++)
            {
                double a = turn + Math.PI * 1.2 * i / Math.Max(1, c.Size);
                var at = SafeDestination(new Vector3(c.Camp.X + (float)Math.Cos(a) * 600, c.Camp.Y + (float)Math.Sin(a) * 600, c.Camp.Z));
                if (!at.HasValue || Math.Abs(at.Value.Z - c.Camp.Z) > 250 || Vector3.Distance(at.Value, c.Camp) > 1000 || !RideableRoute(at.Value, c.Camp, out _))
                    at = c.Camp + new Vector3(60 + 30 * i, 60, 0);
                var mob = new GameNPC
                {
                    Name = look.Name, Model = look.Model, Size = look.Size, BodyType = look.BodyType, Race = look.Race,
                    MeleeDamageType = look.MeleeDamageType, Realm = eRealm.None, MaxSpeedBase = 200, RoamingRange = 0,
                    RespawnInterval = -1, LoadedFromScript = true, SaveInDB = false,
                    CurrentRegionID = c.Region, X = (int)at.Value.X, Y = (int)at.Value.Y, Z = (int)at.Value.Z,
                };
                var brain = new StandardMobBrain { AggroLevel = 100, AggroRange = 1000 };
                mob.SetOwnBrain(brain);
                mob.Level = (byte)level;
                mob.TempProperties.SetProperty(AutopilotLeftovers.Mark, true);
                if (!mob.AddToWorld()) continue;
                mob.Health = mob.MaxHealth;
                c.Wave.Add(mob);
                c.Worth.Add(mob.ExperienceValue);
                brain.AddToAggroList(tank, 60);
            }
            c.WaveAt = now; c.NextWave = c.Wave.Count > 0 ? 0 : now + 10000; c.Waves++; c.DeathsAtWave = c.Deaths;
        }

        /// <summary>
        /// In a player's group everyone near a kill gets a share; in a group of only guild members the server pays just those
        /// who hit the monster, so the low ones got next to nothing. After a wave each living member is topped up to the
        /// ordinary share: worth / members, at most the level's own cap per kill, plus the ordinary group bonus.
        /// </summary>
        private void ShareXp(Crew c)
        {
            foreach (var b in c.All.Where(b => b.IsAlive && b.Level < 50 && c.XpBefore.ContainsKey(b)).ToList())
            {
                int members = Math.Max(1, c.XpBefore.Count);
                long cap = GameServer.ServerRules.GetExperienceForLiving(b.Level) * ServerProperties.Properties.XP_CAP_PERCENT / 100;
                long basic = c.Worth.Sum(w => Math.Min(w / members, cap));
                long due = basic + (long)(basic * (members - 1) * 0.125) - (b.Experience - c.XpBefore[b]);
                if (due > 0)
                    b.GainExperience(new DOL.Events.GainedExperienceEventArgs(due, 0, 0, 0, 0, 0, false, true, eXPSource.NPC));
            }
            c.Worth.Clear(); c.XpBefore.Clear();
        }

        private void CrewJoin(Crew c, GameBot b, bool steady, long now)
        {
            if (string.IsNullOrEmpty(b.TempProperties.GetProperty<string>(HomeKey)))
                b.TempProperties.SetProperty(HomeKey, $"{b.CurrentRegionID},{b.X},{b.Y},{b.Z}");
            if (c.Group == null || c.Group.MemberCount == 0)
            {
                foreach (var old in c.All.ToList()) CrewLeave(c, old, null);
                c.Group = new Group(b);
                c.FormedAt = now;
                GroupMgr.AddGroup(c.Group);
            }
            if (b.Group != c.Group && !c.Group.AddMember(b)) { _crewSkip[b.Name] = now + 10 * 60000; return; }
            if (!b.EnterPlayerLedGroup(_p)) { c.Group.RemoveMember(b); _crewSkip[b.Name] = now + 10 * 60000; return; }
            b.Stance = eBotStance.Auto;
            b.StopFollowing();
            b.MoveTo(c.Region, (int)c.Camp.X + 80, (int)c.Camp.Y + 80, (int)c.Camp.Z, b.Heading);
            (steady ? c.Steady : c.Cyclers).Add(b);
            c.Since[b] = now;
            LogEvent(_p.Name, $"Group {c.No}: {b.Name} (level {b.Level} {ClassOfBot(b)}) {(steady ? "joins" : "cycles in")}.");
        }

        private void CrewLeave(Crew c, GameBot b, string why)
        {
            c.Steady.Remove(b); bool cycler = c.Cyclers.Remove(b); c.Since.Remove(b); c.Dead.Remove(b);
            try
            {
                PlayerBotStay.Release(new[] { b });
                if (b.Group != null && b.Group == c.Group) b.Group.RemoveMember(b);
                if (b.PlayerGroupLeader == _p && b.Group != _p.Group) b.LeavePlayerLedGroup();
                var home = b.TempProperties.GetProperty<string>(HomeKey)?.Split(',');
                b.TempProperties.RemoveProperty(HomeKey);
                if (b.IsAlive && b.ObjectState == GameObject.eObjectState.Active && b.Group == null && home?.Length == 4)
                    b.MoveTo(ushort.Parse(home[0]), int.Parse(home[1]), int.Parse(home[2]), int.Parse(home[3]), b.Heading);
            }
            catch (Exception e) { LogEvent(_p?.Name, $"Group {c.No}: {b.Name} couldn't be sent home: {e.GetBaseException().Message}"); }
            if (why != null) LogEvent(_p.Name, $"Group {c.No}: {b.Name} goes home ({why}).");
        }

        public string DescribeCrews() => _crews.Count == 0 ? $"none yet ({CrewsWanted} wanted; they start once you are camped)" : string.Join(" | ", _crews.Select(c =>
            $"group {c.No}: {c.Steady.Count} steady (about level {(c.Steady.Count == 0 ? 0 : (int)c.Steady.Average(b => b.Level))}), cycling {string.Join(", ", c.Cyclers.Select(b => $"{b.Name} {b.Level}"))}, {c.Waves} waves, {c.Deaths} deaths"));
    }
}
