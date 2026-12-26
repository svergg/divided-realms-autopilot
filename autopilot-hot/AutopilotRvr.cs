// Owner, 12/25: "ok let's go start doing some rvr". The character goes to war by itself in the frontiers of the three realms.
// /autopilot rvr on     - takes keeps and towers, and joins the sieges of its own realm; people only when they come to us
//                         (owner, 12/25: "stop hunting individual bots, just focus on keeps and towers")
// /autopilot rvr all    - people as well, and keeps in between
// /autopilot rvr hunt   - only people
// /autopilot rvr size 8 | 16 | 40 - how many go, with you (owner, 12/25: 8, for people and for keeps)
// /autopilot rvr skip   - leave this target | status | off
// With more than 8 the companions do the siege work themselves (rams, catapults, doors, the lord): the game's own
// CompanionRaidSiege. A group of 8 beats the door down by hand. This script brings them to the place, keeps the character near them and fighting, and picks the next target.
// It runs as a mode of the raider: same timer, same fight mode, same way home after a death.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using DOL.GS.Keeps;

namespace DOL.GS.Autopilot
{
    public static class AutopilotRvr
    {
        public static int Size = 8;

        public static bool IsMode(string mode) => mode != null && mode.StartsWith("rvr");

        public static bool IsFrontier(Region r) => r != null && (r.ID == 163);

        /// <summary>Enemy people (gamebots of the other two realms) who are out in a frontier and can be fought there.</summary>
        public static List<GameBot> Foes(GamePlayer p) => WorldMgr.GetAllRegions().Where(IsFrontier)
            .SelectMany(r => r.Objects.OfType<GameBot>())
            .Where(b => b.IsAlive && b.ObjectState == GameObject.eObjectState.Active && b.Realm != eRealm.None && b.Realm != p.Realm
                && b.Level >= 35 && !b.IsStealthed && !b.IsOnHorse && DOL.GS.ServerRules.HybridCoopRules.IsWarLocation(b) && !Protected(b)).ToList();

        private static bool Protected(GameLiving l) => l.CurrentRegion.GetAreasOfSpot(l)
            .Any(a => a is AbstractArea { IsSafeArea: true } || a is KeepArea { Keep.IsPortalKeep: true });

        /// <summary>Standing among the guards of a border keep or another keep: they can't be beaten, or not worth it.</summary>
        public static bool Guarded(GameNPC foe) => foe.GetNPCsInRadius(2200).Count(n => n is not GameBot && n.IsAlive && n.Realm == foe.Realm && n.Level >= 45
            && n.Brain is not DOL.AI.Brain.IControlledBrain) >= 3;

        /// <summary>Keeps in enemy hands that this script may attack: no relic keeps, portal keeps or battlegrounds.</summary>
        public static List<AbstractGameKeep> EnemyKeeps(GamePlayer p) => GameServer.KeepManager.GetAllKeeps().OfType<AbstractGameKeep>()
            .Where(k => k.Realm != p.Realm && k.Realm != eRealm.None && !k.IsRelic && !k.IsPortalKeep && !k.IsBattlegroundKeep && k.BaseLevel >= 50
                && DOL.GS.ServerRules.HybridCoopRules.IsWarKeep(k) && AutonomousRvrKeepPolicy.IsSiegeObjective(k) && k.Doors.Count > 0 && k.Guards.Values.OfType<GuardLord>().Any(l => l.IsAlive)
                && IsFrontier(WorldMgr.GetRegion(k.Region))).ToList();

        /// <summary>The main gate, then the keep door: the first on the way in that still stands, else null: the way to the lord is open.</summary>
        public static GameKeepDoor Gate(AbstractGameKeep k, bool standing = true)
        {
            var doors = k.Doors.Values.Where(d => d.IsAttackableDoor && !k.Doors.Values.Any(q => q != d && q.IsPostern && q.IsWithinRadius(d, 200))).ToList();
            if (doors.Count == 0) return null;
            int ground = doors.Min(d => d.Z);
            return doors.Where(d => d.Z - ground <= 250 && (!standing || d.IsAlive && d.State == eDoorState.Closed))
                .OrderBy(d => d.DoorId % 100)      // the game's own order: 1 is the main gate, then the keep door; never a side door first
                .ThenBy(d => SideDoor(k, d))
                .ThenByDescending(d => Vector2.Distance(new(d.X, d.Y), new(k.X, k.Y))).FirstOrDefault();
        }

        /// <summary>A little door up a few steps in the outer wall. Dun Bolg's has number 1 as well, like the main gate (12/25 12:47).</summary>
        public static bool SideDoor(AbstractGameKeep k, GameKeepDoor d)
        {
            int up = d.Z - k.Doors.Values.Where(q => q.IsAttackableDoor).Min(q => q.Z);
            return d.IsPostern || k is not GameKeepTower && up is > 40 and <= 250 && Vector2.Distance(new(d.X, d.Y), new(k.X, k.Y)) > 1000;
        }

        /// <summary>The doorsill of a broken tower door, where the map lacks it (Dun Bolg Spire: the floor lies 51 above the ground
        /// outside, 12/25 13:16). A is outside, B inside with the way to the stairs, both right at the door.</summary>
        public static (Vector3 A, Vector3 B)? Doorsill(Zone zone, Vector3 tower, Vector3 door, Vector3 from)
        {
            var nav = PathfindingProvider.Instance;
            bool Way(Vector3 a, Vector3 b) => AutonomousZoneItinerary.HasCompleteCorridor(nav, zone, a, b);
            Vector3? stairs = null;
            for (int x = -420; x <= 420 && stairs == null; x += 20)
                for (int y = -420; y <= 420 && stairs == null; y += 20)
                    if (nav.GetClosestPoint(zone, new Vector3(tower.X + x, tower.Y + y, tower.Z + 443), 14, 14, 14, nav.DefaultFilters) is { } p && Math.Abs(p.Z - tower.Z - 443) < 7) stairs = p;
            if (stairs is not { } up) return null;
            var spots = new List<Vector3>();
            for (int x = -220; x <= 220; x += 15)
                for (int y = -220; y <= 220; y += 15)
                    foreach (int z in new[] { -80, -50, -20, 10, 40 })
                        if (nav.GetClosestPoint(zone, new Vector3(door.X + x, door.Y + y, door.Z + z), 12, 12, 25, nav.DefaultFilters) is { } c && !spots.Any(q => Vector3.Distance(q, c) < 8)) spots.Add(c);
            var outside = spots.Where(a => Way(from, a)).ToList();
            var inside = spots.Where(b => !outside.Contains(b) && Way(b, up)).ToList();
            float Off(Vector3 v) => Vector2.Distance(new(v.X, v.Y), new(door.X, door.Y));
            return outside.SelectMany(a => inside.Select(b => (A: a, B: b))).Where(x => Vector3.Distance(x.A, x.B) < 90 && Math.Abs(x.A.Z - x.B.Z) < 60)
                .OrderBy(x => Vector3.Distance(x.A, x.B) + Off(x.A) * 0.3f).Select(x => ((Vector3 A, Vector3 B)?)x).FirstOrDefault();
        }

        /// <summary>The missing step in a tower's stairs: A can be walked to from here, B leads on to the goal, a pace apart.</summary>
        public static (Vector3 A, Vector3 B)? StairStep(Zone zone, Vector3 tower, Vector3 from, Vector3 goal)
        {
            var nav = PathfindingProvider.Instance;
            bool Way(Vector3 a, Vector3 b) => AutonomousZoneItinerary.HasCompleteCorridor(nav, zone, a, b);
            List<Vector3> Floor(float up, float least, float most)
            {
                var list = new List<Vector3>();
                for (int x = -420; x <= 420; x += 20)
                    for (int y = -420; y <= 420; y += 20)
                        if (nav.GetClosestPoint(zone, new Vector3(tower.X + x, tower.Y + y, tower.Z + up), 14, 14, 14, nav.DefaultFilters) is { } p
                            && p.Z - tower.Z >= least && p.Z - tower.Z <= most && !list.Any(q => Vector3.Distance(q, p) < 12)) list.Add(p);
                return list;
            }
            var low = Floor(443, 438, 449); var high = Floor(475, 470, 479);
            bool climbing = from.Z - tower.Z < 460;
            var mine = climbing ? low : high; var next = climbing ? high : low;
            var pairs = mine.SelectMany(a => next.Select(b => (A: a, B: b, D: Vector3.Distance(a, b)))).Where(x => x.D < 75).OrderBy(x => x.D).ToList();
            var reach = new Dictionary<Vector3, bool>(); var leads = new Dictionary<Vector3, bool>();
            foreach (var x in pairs)
            {
                if (!reach.TryGetValue(x.A, out bool here)) reach[x.A] = here = Way(from, x.A);
                if (!here) continue;
                if (!leads.TryGetValue(x.B, out bool on)) leads[x.B] = on = Way(x.B, goal);
                if (on) return (x.A, x.B);
            }
            return null;
        }

        /// <summary>The whole way over the ground, zone by zone, checked before setting out. The points are just past every border.</summary>
        public static bool Way(Region region, Vector3 from, Vector3 goal, out List<(Vector3 In, Vector3 Out)> via)
        {
            via = new List<(Vector3 In, Vector3 Out)>();
            var nav = PathfindingProvider.Instance;
            var end = region.GetZone((int)goal.X, (int)goal.Y);
            var pos = from;
            for (int i = 0; i < 9 && end != null; i++)
            {
                var zone = region.GetZone((int)pos.X, (int)pos.Y);
                if (zone == null) return false;
                if (zone == end) return AutonomousZoneItinerary.HasCompleteCorridor(nav, zone, pos, goal);
                if (!AutonomousZoneItinerary.TryNextStep(region, zone, end, pos, goal, nav, out var step)) return false;
                pos = step.Outside;
                via.Add((step.Inside, step.Outside));
            }
            return false;
        }

        /// <summary>One start by file (autopilot-hot/start-rvr.txt with the character's name), used once: the owner asked in chat.</summary>
        public static void StartByFile()
        {
            string f = Path.Combine(AppContext.BaseDirectory, "autopilot-hot", "start-rvr.txt");
            if (!File.Exists(f)) return;
            string name = File.ReadAllText(f).Trim();
            File.Delete(f);
            int tries = 0;
            new ECSGameTimer(null, _ =>
            {
                var p = ClientService.Instance.GetClients().Select(c => c?.Player).FirstOrDefault(x => x != null && x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (p == null || p.ObjectState != GameObject.eObjectState.Active) return ++tries < 60 ? 2000 : 0;
                if (AutopilotRegistry.Sessions.TryGetValue(p.InternalID, out var s) && s.Running) s.Stop("going to war.");
                AutopilotRaider.Command(p, "rvr", null);
                return 0;
            }, 6000);
        }
    }

    public sealed partial class AutopilotSession
    {
        private enum War { Choose, Plan, Travel, Fill, Hunt, Siege, Rest, Leave }
        private War _war = War.Choose;
        private long _warSince = Environment.TickCount64, _warNext, _warLog, _warHit;
        private GameBot _foe;
        private AbstractGameKeep _keep;
        private int _hunts, _warTries;
        private readonly Dictionary<string, long> _warSkip = new();

        private void Now(War w) { if (w != War.Siege) RamHome(); _war = w; _warSince = Environment.TickCount64; _warNext = 0; _warTries = 0; }
        private long WarSeconds => (Environment.TickCount64 - _warSince) / 1000;
        private bool Skipped(string id) => _warSkip.TryGetValue(id, out long until) && until > Environment.TickCount64;
        private void SkipFor(string id, int minutes) => _warSkip[id] = Environment.TickCount64 + minutes * 60000L;

        private void WarSay(string text)
        {
            if (RaiderState == text) return;
            RaiderState = text;
            Say("RvR: " + text);
        }

        public void WarSkip()
        {
            if (_keep != null) SkipFor("k" + _keep.KeepID, 30);
            if (_foe != null) SkipFor("f" + _foe.Name, 15);
            WarOver("you asked for another target");
        }

        private void WarOver(string why)
        {
            WarSay(why);
            _foe = null; _keep = null;
            Select(null);
            Now(War.Rest);
        }

        private static Vector3 KeepPos(AbstractGameKeep k) => new(k.X, k.Y, k.Z);
        private int Near(int radius) => Members.Count(m => m.IsAlive && m.CurrentRegionID == _p.CurrentRegionID && _p.IsWithinRadius(m, radius));

        public void RvrStep()
        {
            long now = Environment.TickCount64;
            if (now > _warLog && _war is War.Hunt or War.Siege && _p.InCombat)
            {
                _warLog = now + 60000;
                LogEvent(_p.Name, $"RvR: {_war}, {Alive} of {Members.Count} standing, realm points {_p.RealmPoints}, target {_p.TargetObject?.Name ?? "-"}.");
            }
            // A held fire counts as casting. After the lord of Dun Crauchon died he stood there holding it for minutes (12/25 11:02).
            if (_p.IsCasting)
            {
                WhileCasting();
                var c = _p.castingComponent;
                if (c.IsFocusChanneling && c.SpellHandler is DOL.GS.Spells.SpellHandler h && (_war is not (War.Hunt or War.Siege) || h.Target is GameNPC held && !Hostile(held))) h.CancelFocusSpells();
            }
            if (Standstill(now)) return;
            if (TrimWar()) return;
            switch (_war)
            {
                case War.Choose: WarChoose(now); return;
                case War.Leave: WarLeave(now); return;
                case War.Plan: WarPlan(now); return;
                case War.Travel: WarTravel(now); return;
                case War.Fill: WarFill(now); return;
                case War.Hunt: WarHunt(now); return;
                case War.Siege: WarSiege(now); return;
                case War.Rest:
                    if (!_p.InCombat) WarStop();
                    if (_p.InCombat && FightBack(1800, true) && WarSeconds < 120) return;
                    if (now > _warNext && Members.Count > Alive) { _warNext = now + 20000; Order("order rez"); }
                    if (WarSeconds < 12) return;
                    if ((Members.Count > Alive || Rested() < 80) && WarSeconds < 75) return;
                    Now(War.Choose);
                    return;
            }
        }

        private void WarChoose(long now)
        {
            if (now < _warNext) return;
            _warNext = now + 10000;
            string mode = RaiderMode;
            // 1. A siege of our own realm that is going on: help there.
            AbstractGameKeep keep = null;
            if (mode != "rvr-hunt")
                foreach (var s in AutonomousRvrEventLayer.ActiveSieges(GameLoop.GameLoopTime).Where(s => s.Attacker == _p.Realm && s.BattleStarted && !s.RelicKeep))
                    if (int.TryParse(s.TargetId.Split('-').Last(), out int id) && GameServer.KeepManager.GetKeepByID(id) is AbstractGameKeep k
                        && k.Realm != _p.Realm && !Skipped("k" + k.KeepID) && AutopilotRvr.IsFrontier(WorldMgr.GetRegion(k.Region))) { keep = k; break; }
            var picks = new List<Pick>();
            if (keep != null) picks.Add(new Pick(keep, null, 0));
            // 2. People. The biggest group we can beat, those close by first.
            if (keep == null && Hunting && (_hunts < 4 || mode == "rvr-hunt"))
            {
                var all = AutopilotRvr.Foes(_p);
                var ranked = new List<(GameBot foe, int with, double score)>();
                foreach (var f in all.Where(f => !Skipped("f" + f.Name)))
                {
                    int with = all.Count(o => o.CurrentRegionID == f.CurrentRegionID && o.IsWithinRadius(f, 2000));
                    if (with > AutopilotRvr.Size * 5 / 4) continue;
                    double score = Math.Min(with, Math.Min(12, AutopilotRvr.Size * 3 / 4)) * 2 + (f.CurrentRegionID == _p.CurrentRegionID ? 6 - _p.GetDistanceTo(f) / 6000.0 : 0) + (f.Level - 45) * 0.4 + Random.Shared.NextDouble();
                    ranked.Add((f, with, score));
                }
                foreach (var x in ranked.OrderByDescending(x => x.score).Take(12))
                    if (picks.Count < 5 && !AutopilotRvr.Guarded(x.foe)) picks.Add(new Pick(null, x.foe, x.with));
            }
            // 3. Keeps and towers.
            if (keep == null && mode != "rvr-hunt")
                picks.AddRange(AutopilotRvr.EnemyKeeps(_p).Where(k => !Skipped("k" + k.KeepID))
                    .OrderBy(k => (k.Region == _p.CurrentRegionID && Vector2.Distance(new(_p.X, _p.Y), new(k.X, k.Y)) < 6000 && k.Doors.Values.Any(d => d.IsAttackableDoor && (!d.IsAlive || d.State == eDoorState.Open || d.HealthPercent < 100)) ? -500 : 0)     // the one we have begun
                        + k.Guards.Values.Count(g => g.IsAlive) + (k.Region == _p.CurrentRegionID ? Vector2.Distance(new(_p.X, _p.Y), new(k.X, k.Y)) / 8000 : 6) + Random.Shared.Next(4))
                    .Take(6).Select(k => new Pick(k, null, 0)));
            if (picks.Count == 0) { _hunts = 0; WarSay("nobody to fight right now; looking again every few seconds"); return; }
            Order("aggressive");
            // Already in the middle of one: carry on, no way to plan.
            if (picks[0].Keep is { } begun && begun.Region == _p.CurrentRegionID && Vector2.Distance(new(_p.X, _p.Y), new(begun.X, begun.Y)) < 3000
                && begun.Doors.Values.Any(d => d.IsAttackableDoor && (!d.IsAlive || d.State == eDoorState.Open || d.HealthPercent < 100)))
            {
                TakePick(picks[0], null); _warGoalFor = begun; _warGoal = Pos(_p); Now(War.Siege); return;
            }
            if (_p.CurrentRegionID != 163) { TakePick(picks[0], null); return; }       // first into the frontier; the way is planned there
            var plans = new List<(Pick pick, Vector3 goal)>();
            foreach (var x in picks)
            {
                if (x.Foe != null) { plans.Add((x, Pos(x.Foe))); continue; }
                var gate = AutopilotRvr.Gate(x.Keep) ?? AutopilotRvr.Gate(x.Keep, false);
                var spot = WarSpot(163, gate != null ? Pos(gate) : KeepPos(x.Keep), x.Keep, new[] { 1300, 1600, 1000 }, 0);
                if (spot.HasValue) plans.Add((x, spot.Value));
            }
            var region = _p.CurrentRegion; var from = Pos(_p);
            var hubs = GameServer.KeepManager.GetAllKeeps().OfType<AbstractGameKeep>().Where(k => k.Region == 163 && !k.IsPortalKeep && !k.IsRelic && k is not GameKeepTower)
                .Select(k => KeepPos(k)).ToList();
            RaiderState = "planning the way";
            _planning = Task.Run(() =>
            {
                foreach (var (pick, goal) in plans)
                    if (AutopilotRvr.Way(region, from, goal, out var via)) return ((Pick, List<(Vector3 In, Vector3 Out)>, Vector3)?)(pick, via, goal);
                foreach (var hub in hubs)
                {
                    AutopilotRvr.Way(region, from, hub, out var part);
                    for (int i = part.Count - 1; i >= 0; i--)
                        foreach (var (pick, goal) in plans)
                            if (AutopilotRvr.Way(region, part[i].Out, goal, out var rest)) return (pick, part.Take(i + 1).Concat(rest).ToList(), goal);
                }
                return null;
            });
            Now(War.Plan);
        }

        private sealed record Pick(AbstractGameKeep Keep, GameBot Foe, int Crowd);
        private Task<(Pick, List<(Vector3 In, Vector3 Out)>, Vector3)?> _planning;
        private readonly Queue<(Vector3 In, Vector3 Out)> _via = new();

        private void TakePick(Pick x, List<(Vector3 In, Vector3 Out)> via)
        {
            _keep = x.Keep; _foe = x.Foe; _chases = 0;
            _via.Clear();
            if (via != null) foreach (var v in via) _via.Enqueue(v);
            if (_keep != null) { _hunts = 0; WarSay($"going for {_keep.Name} ({GlobalConstants.RealmToName(_keep.Realm)}), {_keep.Guards.Values.Count(g => g.IsAlive)} guards"); }
            else { _hunts++; WarSay($"hunting {_foe.Name} ({GlobalConstants.RealmToName(_foe.Realm)} {_foe.CharacterClass?.Name}, level {_foe.Level}) in {_foe.CurrentZone?.Description}, {x.Crowd} of them there"); }
            Now(War.Travel);
        }

        private void WarPlan(long now)
        {
            if (_p.InCombat) FightBack(1800, true);
            if (_planning == null) { Now(War.Choose); return; }
            if (!_planning.IsCompleted) return;
            var done = _planning; _planning = null;
            if (done.IsFaulted) { LogEvent(_p.Name, "RvR: planning failed: " + done.Exception?.GetBaseException().Message); Now(War.Rest); return; }
            if (done.Result is not { } way) { _stranded = 9; NoWayThere(); return; }
            _stranded = 0; _leaves = 0;
            TakePick(way.Item1, way.Item2);
            if (_keep != null) { _warGoalFor = _keep; _warGoal = way.Item3; }
            LogEvent(_p.Name, $"RvR: the way has {way.Item2.Count} border crossings.");
        }

        private bool Hunting => RaiderMode is "rvr-all" or "rvr-hunt";
        private bool TargetGone => _keep != null ? _keep.Realm == _p.Realm : _foe == null || !_foe.IsAlive || _foe.ObjectState != GameObject.eObjectState.Active || !AutopilotRvr.IsFrontier(_foe.CurrentRegion);

        // ---- on the ground: owner, 12/25: "when in rvr run, do not port". The server can't move a player's legs, only a mount, so
        // the way is ridden at running speed with the group running along. The one port left is the way in from another land.
        private bool _warRide;
        private Vector3 _rideFor;
        private long _nextPlan, _blockedView;
        private int _noWay;
        public bool Riding => _steed != null;
        private void WarStopRiding() { if (_steed != null) Dismount(); }
        public void WarStop() { RamHome(); if (_steed != null) Dismount(); }

        /// <summary>False when there is no way there. True while under way, or there (then on foot).</summary>
        private bool RideTo(Vector3 to, int within, bool sameFloor = false)
        {
            long now = Environment.TickCount64;
            float d = Vector2.Distance(new(_p.X, _p.Y), new(to.X, to.Y));
            if (d <= within && (!sameFloor || Math.Abs(_p.Z - to.Z) <= 130)) { if (_steed != null) Dismount(); _noWay = 0; return true; }
            _warRide = true;
            if (_steed != null && _p.Steed != _steed) { CleanupSteed(); _travelDest = null; _nextPlan = now + 1500; LogEvent(_p.Name, "RvR: off the horse, getting back on."); }
            if (Traveling) UpdateTravel();
            bool moved = Vector2.Distance(new(_rideFor.X, _rideFor.Y), new(to.X, to.Y)) > Math.Max(400, d / 8);
            if (Traveling && !(moved && now > _nextPlan)) return true;
            if (now < _nextPlan - 2500 || now < _settleUntil || _p.IsCasting) return true;
            _nextPlan = now + 3000;
            _rideFor = to;
            if (Travel(to) || PartWay(to, d)) { _noWay = 0; return true; }
            return ++_noWay < 3;
        }

        /// <summary>The map only knows part of a long way: ride that part, and look again from there.</summary>
        private bool PartWay(Vector3 to, float d)
        {
            var zone = _p.CurrentZone;
            var nav = PathfindingProvider.Instance;
            if (zone == null || !nav.IsAvailable || !nav.HasNavmesh(zone)) return false;
            Span<WrappedPathfindingNode> nodes = stackalloc WrappedPathfindingNode[256];
            var res = nav.GetPathStraight(zone, Pos(_p), to, nav.DefaultFilters, nodes);
            int n = Math.Min(res.NodeCount, nodes.Length);
            if (n < 2) return false;
            var end = nodes[n - 1].Position;
            return Vector3.Distance(end, to) < Vector3.Distance(Pos(_p), to) - Math.Clamp(d * 0.25f, 90, 1500) && Vector3.Distance(end, Pos(_p)) > 90 && Travel(end);
        }

        /// <summary>No way to this target. Twice in a row: we stand on a piece of ground with no way off it, so back to our border keep.</summary>
        private void NoWayThere()
        {
            WarStop();
            if (_keep != null) SkipFor("k" + _keep.KeepID, 5);
            if (_foe != null) SkipFor("f" + _foe.Name, 5);
            LogEvent(_p.Name, $"RvR: no way on the ground from {_p.X},{_p.Y},{_p.Z} to {_keep?.Name ?? _foe?.Name}.");
            _foe = null; _keep = null; _noWay = 0;
            if (StartRetreat()) { Now(War.Travel); return; }
            if (_stranded < 20 && OurDoors().Count > 0 && _leaves < 4) { _leaves++; Now(War.Leave); return; }     // shut in: out by the door first
            if (++_stranded >= 2 && !_p.InCombat && Ways.TryGetValue(_p.Realm, out var ways))
            {
                var here = Pos(_p);
                bool atHome = ways.Any(w => Vector3.Distance(w, here) < 1500);
                var home = atHome ? ways.OrderByDescending(w => Vector3.Distance(w, here)).First() : ways[_homeTry++ % ways.Length];
                _stranded = 0;
                WarSay("there is no way off this spot on foot: back to our border keep, and we run from there");
                if (_p.IsSitting) _p.Sit(false);
                _p.MoveTo(_p.CurrentRegionID, (int)home.X, (int)home.Y, (int)home.Z, _p.Heading);
                _settleUntil = Environment.TickCount64 + 3000;
                Now(War.Rest);
                return;
            }
            if (OurDoors().Count > 0) { Now(War.Leave); return; }
            RaiderState = "no way there, looking for another target";
            Now(War.Choose);
        }
        private int _stranded, _homeTry, _leaves;

        // The way we came, a point every 150 or so. Stuck somewhere: back along it to good ground, not through the air.
        private readonly List<Vector3> _trail = new();
        private int _trailRegion;
        private List<Vector3> _retreat;
        private long _retreatUntil, _nextRetreat;

        private void NoteTrail(Vector3 at)
        {
            if (_retreat != null) return;
            if (_trailRegion != _p.CurrentRegionID || _trail.Count > 0 && Vector3.Distance(_trail[^1], at) > 1500) { _trail.Clear(); _trailRegion = _p.CurrentRegionID; }
            if (_trail.Count > 0 && Vector3.Distance(_trail[^1], at) < 150) return;
            _trail.Add(at);
            if (_trail.Count > 40) _trail.RemoveAt(0);
        }

        private bool StartRetreat()
        {
            long now = Environment.TickCount64;
            if (now < _nextRetreat || _trail.Count < 4 || _trailRegion != _p.CurrentRegionID || Vector3.Distance(_trail[^1], Pos(_p)) > 700) return false;
            var nav = PathfindingProvider.Instance;
            var zone = _p.CurrentZone;
            var mine = _trail.Where(t => _p.CurrentRegion.GetZone((int)t.X, (int)t.Y) == zone).ToList();
            if (mine.Count < 4) return false;
            var back = new List<Vector3>();
            for (int i = mine.Count - 1; i > 0; i--)
            {
                back.Add(mine[i]);
                if (Vector3.Distance(mine[i], Pos(_p)) > 250 && AutonomousZoneItinerary.HasCompleteCorridor(nav, zone, mine[i], mine[0])) break;
                if (i == 1) return false;
            }
            _nextRetreat = now + 60000; _retreatUntil = now + 25000;
            _retreat = back;
            LogEvent(_p.Name, $"RvR: back along the way we came, {back.Count} points.");
            return true;
        }

        private void WarRetreat(long now)
        {
            RaiderState = "going back the way we came";
            var end = _retreat[^1];
            if (now > _retreatUntil || Vector2.Distance(new(_p.X, _p.Y), new(end.X, end.Y)) < 70) { WarStop(); _retreat = null; _trail.Clear(); _nextPlan = 0; Now(War.Choose); return; }
            if (Traveling) { UpdateTravel(); return; }
            if (now < _settleUntil || _p.IsCasting) return;
            _warRide = true;
            if (_steed == null && !Mount()) return;
            _beyond = null;
            _route = _retreat.SkipWhile((t, i) => i + 1 < _retreat.Count && Vector3.Distance(t, Pos(_p)) < 60).ToList();
            _routeSpeed = TravelSpeed(500);
            _travelStarted = now;
            StartRide();
        }

        // A tower or keep we have just taken shuts its doors: he stood inside with no way out and had to start again from home
        // (6 minutes, 12/25 10:30). Out by the door, as a player does.
        private GameKeepDoor _passed;
        private long _passedAt;

        private List<GameKeepDoor> OurDoors() => GameServer.KeepManager.GetKeepsOfRegion(_p.CurrentRegionID)
            .Where(k => k.Realm == _p.Realm && Vector2.Distance(new(k.X, k.Y), new(_p.X, _p.Y)) < 3000)
            .SelectMany(k => k.Doors.Values).Where(d => d.ObjectState == GameObject.eObjectState.Active && !(d == _passed && Environment.TickCount64 - _passedAt < 60000)).ToList();

        private void WarLeave(long now)
        {
            if (_p.InCombat && FightBack(1500, false) && WarSeconds < 60) return;
            var nav = PathfindingProvider.Instance;
            var here = Pos(_p);
            if (WarSeconds < 10) return;                                                          // the others finish what they are doing
            bool free = _warGoalFor != null && _warGoal != default && AutonomousZoneItinerary.HasCompleteCorridor(nav, _p.CurrentZone, here, _warGoal);
            if (free || WarSeconds > 150) { WarStop(); Now(War.Choose); return; }
            // The door on the ground floor; the ones upstairs lead onto the roof (Dun Crauchon Spire, 12/25 11:13).
            var ours = OurDoors(); int low = ours.Count == 0 ? 0 : ours.Min(d => d.Z);
            var door = ours.Where(d => d.Z - low <= 250).OrderBy(d => _p.GetDistanceTo(d)).FirstOrDefault();
            if (door == null) { Now(War.Choose); return; }
            RaiderState = "leaving by the door";
            if (!_p.IsWithinRadius(door, 190))
            {
                // Just inside the door, on the floor of the hall.
                var middle = Vector2.Normalize(new Vector2(door.Component.Keep.X - door.X, door.Component.Keep.Y - door.Y));
                var hall = nav.GetClosestPoint(_p.CurrentZone, new Vector3(door.X + middle.X * 130, door.Y + middle.Y * 130, door.Z + 60), 70, 70, 70, nav.DefaultFilters) ?? Pos(door);
                if (WayOpen(hall, now)) { if (!RideTo(hall, 60, true)) { WarStop(); Now(War.Choose); } }
                else if (!TakeStairs(hall, now)) { WarStop(); Now(War.Choose); }
                return;
            }
            if (_steed != null) { Dismount(); return; }
            if (now < _settleUntil) return;
            door.Interact(_p);
            _passed = door; _passedAt = now; _footPos = Pos(_p); _settleUntil = now + 1500;
            LogEvent(_p.Name, $"RvR: out by the door of {door.Component?.Keep?.Name}, now at {_p.X},{_p.Y},{_p.Z}.");
        }

        private static readonly Dictionary<eRealm, Vector3[]> Ways = new()
        {
            [eRealm.Albion] = new[] { new Vector3(652700, 617189, 9560), new Vector3(616381, 679321, 9560) },
            [eRealm.Midgard] = new[] { new Vector3(651761, 313723, 9432), new Vector3(715347, 364830, 9432) },
            [eRealm.Hibernia] = new[] { new Vector3(396557, 618469, 9825), new Vector3(432550, 680367, 9752) },
        };

        private void WarTravel(long now)
        {
            if (TargetGone) { WarOver("the target is gone"); return; }
            if (_retreat != null) { WarRetreat(now); return; }
            if (_p.InCombat && FightBack(1800, true)) return;
            ushort region = _keep?.Region ?? _foe.CurrentRegionID;
            if (region != _p.CurrentRegionID)
            {
                // Into the frontier the way everyone goes: the teleporter to our own border keep.
                if (_p.InCombat || now < _warNext) return;
                if (now < _nextRegion) { RaiderState = $"resting before the trip, {(_nextRegion - now) / 1000} s to go"; return; }
                WarStop();
                _warNext = now + 8000;
                if (AutopilotRaid.SendHome(_p)) return;
                if (region != 163 || !Ways.TryGetValue(_p.Realm, out var ways)) { WarSkipQuiet("I don't know the way there"); return; }
                var aim = _keep != null ? KeepPos(_keep) : Pos(_foe);
                var gateIn = ways.OrderBy(w => Vector3.Distance(w, aim)).First();
                if (_p.IsSitting) _p.Sit(false);
                WarSay("taking the teleporter to our border keep; from there we run");
                _p.MoveTo(163, (int)gateIn.X, (int)gateIn.Y, (int)gateIn.Z, _p.Heading);
                return;
            }
            if (Members.Count < AutopilotRvr.Size * 3 / 4) { WarStop(); Now(War.Fill); return; }
            if (WarSeconds > 20 * 60) { WarSkipQuiet("the way is too long"); return; }
            // Somebody on the way is as good as the one we are after.
            if (Hunting && now > _warNext)
            {
                _warNext = now + 1500;
                var met = _p.GetNPCsInRadius(2300).OfType<GameBot>().Where(b => Hostile(b) && !b.IsStealthed && !Skipped("t" + b.Name)).OrderBy(b => _p.GetDistanceTo(b)).FirstOrDefault();
                if (met != null && !AutopilotRvr.Guarded(met))
                {
                    if (met != _foe) WarSay($"met {met.Name} ({GlobalConstants.RealmToName(met.Realm)}) on the way");
                    _foe = met; _keep = null; WarStop(); Now(War.Hunt); return;
                }
            }
            Vector3 goal; int within;
            if (_keep != null)
            {
                if (_warGoalFor != _keep)
                {
                    var gate = AutopilotRvr.Gate(_keep) ?? AutopilotRvr.Gate(_keep, false);
                    var spot = WarSpot(region, gate != null ? Pos(gate) : KeepPos(_keep), _keep, new[] { 1300, 1600, 1000 }, 0);
                    if (spot == null) { WarSkipQuiet("no place to stand there"); return; }
                    _warGoalFor = _keep; _warGoal = spot.Value;
                }
                goal = _warGoal; within = 250;
            }
            else { goal = Pos(_foe); within = 1300; }
            // A crossing is behind us only when we stand on its far side, however near the border we rode along it (12/25 11:18).
            var land = _p.CurrentRegion.GetZone(_p.X, _p.Y);
            while (_via.Count > 0 && _p.CurrentRegion.GetZone((int)_via.Peek().Out.X, (int)_via.Peek().Out.Y) == land) _via.Dequeue();
            float left = Vector2.Distance(new(_p.X, _p.Y), new(goal.X, goal.Y));
            RaiderState = $"on the way to {(_keep != null ? _keep.Name : _foe.Name)}, {left:0} to go";
            if (_via.Count > 0)
            {
                _beyond = _via.Peek().Out;              // straight over the border, without getting off
                bool ok = RideTo(_via.Peek().In, -1);
                _beyond = null;
                if (!ok) NoWayThere();
                return;
            }
            if (!RideTo(goal, within)) { NoWayThere(); return; }
            if (WarSeconds > 15 && Traveling) _stranded = 0;
            if (left <= within) Now(_keep != null ? War.Siege : War.Hunt);
        }
        private AbstractGameKeep _warGoalFor;
        private Vector3 _warGoal;

        /// <summary>Close enough to fight him, over the ground.</summary>
        private void WarEngage(GameNPC t)
        {
            if (t == null || _p.IsCasting) return;
            long now = Environment.TickCount64;
            bool blade = MeleeClass();
            int d = _p.GetDistanceTo(t), reach = blade ? 115 : 1450;
            // On another floor (he stood right under the lord of Dun Crauchon and did nothing, 12/25 11:00): up the stairs to him.
            if (Math.Abs(t.Z - _p.Z) > 150 && !(_steed == null && _p.TargetObject == t && _p.TargetInView && HasClearView(t)))
            {
                if (!RideTo(Pos(t), MeleeClass() ? 100 : 350, true)) { if (t is not GuardLord) SkipFor("t" + t.Name, 1); WarStopRiding(); }
                return;
            }
            if (d > reach || !blade && _steed != null && d > reach - 300)
            {
                if (!RideTo(Pos(t), blade ? 65 : reach - 250, blade)) { SkipFor("t" + t.Name, 2); WarStop(); Select(null); }
                return;
            }
            if (_steed != null)
            {
                if (_blockedView != 0 && !HasClearView(t) && RideTo(Pos(t), 140, true) && _steed != null) return;
                _blockedView = 0; WarStopRiding(); return;
            }
            // In range, but something is in the way: closer.
            // (The game client may say "in view" through a floor; spell after spell without any result tells the truth.)
            long nothing = AutopilotFight.NothingLands(_p);
            if (nothing > _movedFor) { _movedFor = nothing; _blockedView = now - 3000; }
            else if (now - nothing > 6000 && (MeleeClass() || _p.TargetObject != t || _p.TargetInView)) { _blockedView = 0; return; }
            if (_blockedView == 0) _blockedView = now;
            else if (now - _blockedView > 2500 && d > 170)
            {
                // Stay on the move until he is in sight, however near that is (on the stairs below a lord it is nearly beside him).
                if (!RideTo(Pos(t), d > 700 ? Math.Max(350, d - 500) : 140, d <= 700)) { _blockedView = 0; if (t is not GuardLord) SkipFor("t" + t.Name, 1); WarStop(); }
            }
        }

        private void WarSkipQuiet(string why)
        {
            if (_keep != null) SkipFor("k" + _keep.KeepID, 20);
            if (_foe != null) SkipFor("f" + _foe.Name, 10);
            WarOver(why);
        }

        /// <summary>A walkable place at one of these distances, on the outer side of a keep, clear of anything hostile when asked.</summary>
        private Vector3? WarSpot(ushort regionId, Vector3 at, AbstractGameKeep keep, int[] rings, int clearOf)
        {
            var region = WorldMgr.GetRegion(regionId);
            var nav = PathfindingProvider.Instance;
            if (region == null || !nav.IsAvailable) return null;
            var enemies = region.Objects.OfType<GameNPC>().Where(n => n.IsAlive && n.ObjectState == GameObject.eObjectState.Active && n.Realm != _p.Realm
                && (n.Realm != eRealm.None || n.Level >= 40) && (n.Flags & GameNPC.eFlags.PEACE) == 0
                && Math.Abs(n.X - at.X) < 10000 && Math.Abs(n.Y - at.Y) < 10000).Select(n => Pos(n)).ToList();
            Vector3? best = null; double bestClear = -1;
            foreach (int r in rings)
            {
                for (int k = 0; k < 16; k++)
                {
                    double a = Math.PI * 2 * k / 16;
                    float x = at.X + (float)Math.Cos(a) * r, y = at.Y + (float)Math.Sin(a) * r;
                    if (keep != null && Vector2.Distance(new(x, y), new(keep.X, keep.Y)) < Vector2.Distance(new(at.X, at.Y), new(keep.X, keep.Y)) + r * 0.7) continue;
                    var zone = region.GetZone((int)x, (int)y);
                    if (zone == null || !DOL.GS.ServerRules.HybridCoopRules.IsWarLocation(regionId, zone.ID) || !nav.HasNavmesh(zone)) continue;
                    var spot = nav.GetClosestPoint(zone, new Vector3(x, y, at.Z), 300, 300, 1500, nav.DefaultFilters);
                    if (!spot.HasValue) continue;
                    double clear = enemies.Count == 0 ? 5000 : enemies.Min(e => Vector3.Distance(e, spot.Value));
                    if (clear > bestClear) { bestClear = clear; best = spot; }
                }
                if (best != null && bestClear >= Math.Max(clearOf, 700)) return best;
            }
            return best;
        }

        private void WarFill(long now)
        {
            int size = Members.Count;
            int want = AutopilotRvr.Size;
            if (size >= want || (size >= want * 3 / 4 && WarSeconds > 25 + want * 2))
            {
                AutopilotRaid.Stop(_p);
                if (_p.InCombat && WarSeconds < 150) { FightBack(1800, true); return; }
                if (now > _nextBuff) { _nextBuff = now + 15 * 60000; Order("aggressive"); Order("buffme group"); _warSince = now - 125000; _warNext = now + 12000; return; }
                if (now < _warNext) return;
                WarSay($"the group is here, {size} of us");
                Now(War.Choose);
                return;
            }
            RaiderState = $"calling companions, {size} of {want}";
            WarStop();
            if (_p.InCombat) { FightBack(1800, true); }
            else if (!AutopilotRaid.IsFilling(_p) && now > _nextFill) { _nextFill = now + 20000; _nextBuff = 0; AutopilotRaid.Command(_p, want <= 8 ? "8" : "40"); }
            if (WarSeconds > 240) WarSkipQuiet("I couldn't get a group together");
        }

        /// <summary>The nearest enemy to fight: people first, then guards and monsters that are on us.</summary>
        private GameNPC _blindOn;
        private long _blindSince, _blindAsk;
        private bool FightBack(int radius, bool chase)
        {
            if (_p.IsCasting && _p.TargetObject is GameNPC busy && busy.IsAlive) return true;
            long none = AutopilotFight.NothingLands(_p), clock = Environment.TickCount64;
            if (none > _missedAt && _p.TargetObject is GameNPC wall) { _missedAt = none; _cantHit[wall.ObjectID] = clock + 60000; }
            GameNPC best = null; double score = double.MaxValue;
            foreach (var n in _p.GetNPCsInRadius((ushort)radius))
            {
                if (!Hostile(n) || n is GuardLord { ShieldedFromBots: true } || Skipped("t" + n.Name) || n is not GameBot && n.Level > 75) continue;     // level 255 border guards
                bool person = n is GameBot, enemyRealm = n.Realm != eRealm.None;
                if (_war == War.Travel && !person && Math.Abs(n.Z - _p.Z) > 200) continue;      // up on a tower we only pass: leave him there
                if (_war == War.Hunt && !person && n.TargetObject != _p && !(n.InCombat && n.TargetObject is GameObject w && IsFriend(w))) continue;
                if (!person && !enemyRealm && !(n.InCombat && n.TargetObject is GameObject v && IsFriend(v))) continue;
                if (_cantHit.TryGetValue(n.ObjectID, out long until) && until > clock) continue;
                if (!chase && (Math.Abs(n.Z - _p.Z) > 250 || !HasClearView(n))) continue;
                double s = _p.GetDistanceTo(n) + (person ? 0 : enemyRealm ? 600 : 1200) + n.HealthPercent * 4 - (n == _p.TargetObject ? 500 : 0) - (IsHealerClass(n) ? 300 : 0);
                if (s < score) { score = s; best = n; }
            }
            if (best == null) return false;
            Select(best);
            // A fighter goes to him when he is near; from the door she would only watch the others.
            if (!chase && MeleeClass() && _p.IsWithinRadius(best, 600) && Math.Abs(best.Z - _p.Z) < 90) chase = true;
            // Chosen, but the game client lost the target or can't see it: he stood by the door doing nothing (12/25 12:49). Pick it
            // again; after a few seconds somebody else, or the door.
            if (chase || _steed != null || _p.TargetInView || _p.IsMoving || clock < _settleUntil) _blindOn = null;
            else if (_blindOn != best) { _blindOn = best; _blindSince = _blindAsk = clock; }
            else if (clock - _blindSince > 4500) { _blindOn = null; _cantHit[best.ObjectID] = clock + 15000; Select(null); return false; }
            else if (clock - _blindAsk > 1200) { _blindAsk = clock; _p.Out.SendChangeTarget(best); FaceTarget(best); }
            if (chase) WarEngage(best);
            else if (_steed != null) Dismount();        // nobody fights from this horse
            return true;
        }

        private Vector3 _stoodAt;
        private long _stoodSince;
        private int _stood;
        private string _stoodState;

        /// <summary>Nobody just stands there: no step and no fight for 30 seconds while there is somewhere to go, and he starts over.</summary>
        private bool Standstill(long now)
        {
            var here = Pos(_p);
            string doing = _war + "/" + (_war == War.Siege ? _door?.HealthPercent + "/" + (_p.TargetObject as GameLiving)?.HealthPercent : "");
            if (_stoodSince == 0 || Vector3.Distance(here, _stoodAt) > 120 || _stoodState != doing || _war is War.Fill or War.Plan or War.Rest || !_p.IsAlive || _p.CurrentRegionID != 163 && now < _nextRegion)
            { _stoodAt = here; _stoodSince = now; _stoodState = doing; return false; }
            if (now - _stoodSince < 30000) return false;
            _stoodSince = now; _stood++;
            LogEvent(_p.Name, $"RvR: standing still for 30 s ({_war}, {RaiderState}; casting {_p.IsCasting}, held {_p.castingComponent.IsFocusChanneling}, horse {_steed != null}, combat {_p.InCombat}, target {_p.TargetObject?.Name ?? "-"}); starting over.");
            _p.castingComponent.CancelFocusSpells(false);
            _p.StopCurrentSpellcast();
            CleanupSteed(); _travelDest = null; _nextPlan = 0; _noWay = 0; _settleUntil = 0; _doorAt = 0; _blockedView = 0;
            if (_war == War.Siege) { if (_stood % 4 == 0) { WarSkipQuiet("we are not getting anywhere here"); } return true; }
            Now(_stood % 2 == 1 && OurDoors().Count > 0 ? War.Leave : War.Choose);
            return true;
        }

        private bool Beaten => Alive < Math.Max(3, Members.Count / 6);

        /// <summary>Only so many go to war: the last ones called go home. Never in a fight.</summary>
        private bool TrimWar()
        {
            int extra = Members.Count - AutopilotRvr.Size;
            if (extra <= 0 || _p.InCombat || AutopilotRaid.IsFilling(_p)) return false;
            foreach (var b in Members.OfType<GameBot>().Where(b => b.IsTemporaryGroupHelper && b.Owner == _p).Reverse().Take(extra).ToList()) b.Delete();
            WarSay($"{extra} companions sent home, we go on with {AutopilotRvr.Size}");
            return true;
        }

        private long _nextDoor;
        /// <summary>A group of 8 has no siege crews: everyone who fights goes for the door, as the realm's bots do.</summary>
        private void BeatDoor(GameKeepDoor gate, long now)
        {
            if (now < _nextDoor) return;
            _nextDoor = now + 4000;
            foreach (var b in Members.OfType<GameBot>())
                if (b.IsAlive && b.Brain is DOL.AI.Brain.BotBrain brain && b.IsWithinRadius(gate, 2500) && (!brain.HasAggro || b.TargetObject is GameKeepGuard g && Math.Abs(g.Z - b.Z) > 250))
                    brain.AssistPlayerAttack(gate);
        }

        // Owner, 12/25: "have one of my group bots lay down siege". One of the fighters sets up a ram and works it, the rest hit
        // the door as before. (Catapults and the like can only be manned in a raid of 40; the game does that by itself.)
        private GameSiegeRam _ram;
        private GameKeepDoor _ramDoor;
        private GameBot _rammer;
        private long _nextRam;
        private static readonly System.Reflection.MethodInfo PlaceSiege = typeof(AutonomousWorldBotController).GetMethod("ChooseSiegePosition",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
        private long _nextSwing;
        private GameKeepDoor _swingFor;
        private Vector3? _swingAt;

        /// <summary>Within arm's length of the door, beside the ram ("the Keep Door is too far away to attack", 12/25 12:34).</summary>
        private Vector3? SwingSpot(GameKeepDoor gate)
        {
            var nav = PathfindingProvider.Instance;
            var door = Pos(gate); var here = Pos(_p);
            double front = gate.Heading * Math.PI * 2 / 4096;
            var one = new Vector2(-(float)Math.Sin(front), (float)Math.Cos(front));
            // The side of the door we stand on.
            if (Vector2.Dot(one, new Vector2(here.X - door.X, here.Y - door.Y)) < 0) one = -one;
            var side = new Vector2(-one.Y, one.X);
            foreach (int off in new[] { 45, -45, 70, -70, 0 })
                foreach (int far in new[] { 70, 85, 55 })
                    if (nav.GetClosestPoint(_p.CurrentZone, new Vector3(door.X + one.X * far + side.X * off, door.Y + one.Y * far + side.Y * off, door.Z), 16, 16, 110, nav.DefaultFilters) is { } c
                        && Vector3.Distance(c, door) < 112 && AutonomousZoneItinerary.HasCompleteCorridor(nav, _p.CurrentZone, here, c)) return c;
            return null;
        }

        private void RamHome()
        {
            var ram = _ram; _ram = null; _ramDoor = null; _rammer = null;
            if (ram == null) return;
            try { ram.ReleaseControl(); if (ram.ObjectState == GameObject.eObjectState.Active) ram.Delete(); }
            catch (Exception e) { LogEvent(_p.Name, "RvR: could not put the ram away: " + e.Message); }
        }

        private void WorkRam(GameKeepDoor gate, long now)
        {
            if (now < _nextRam) return;
            _nextRam = now + 1000;
            if (_ram != null && (!_ram.IsAlive || _ram.ObjectState != GameObject.eObjectState.Active || _ramDoor != gate)) RamHome();
            bool Fighter(GameBot b) => b.IsAlive && !b.IsIncapacitated && b.CharacterClass?.ClassType is eClassType.PureTank or eClassType.Hybrid && !IsHealerClass(b);
            if (_rammer == null || !Fighter(_rammer))
            {
                _ram?.ReleaseControl();
                _rammer = Members.OfType<GameBot>().Where(Fighter).OrderBy(b => b.GetDistanceTo(gate)).FirstOrDefault();
            }
            if (_rammer == null) return;
            if (_ram == null)
            {
                if (!_rammer.IsWithinRadius(gate, 400)) return;       // on his way to the door with the others
                // Where the game's own siege crews would put it: straight out from the outer face of the door, on open ground (it stood
                // in a wall when I chose the place myself, 12/25).
                var engines = _rammer.GetNPCsInRadius(3000).OfType<GameSiegeWeapon>().Where(w => w.IsAlive).ToArray();
                var ask = new object[] { _rammer, gate, BotSiegeKind.Ram, engines, _keep, null };
                var spot = PlaceSiege?.Invoke(null, ask) as Vector3?;
                if (!spot.HasValue) { LogEvent(_p.Name, $"RvR: no place for a ram at this door ({ask[5]})."); _nextRam = now + 10000; return; }
                if (Vector3.Distance(Pos(_rammer), spot.Value) > 200) { _rammer.PathTo(spot.Value, _rammer.MaxSpeed); return; }
                if (AutonomousWorldBotController.CreateSiegeWeapon(BotSiegeKind.Ram) is not GameSiegeRam ram) return;
                ram.CurrentRegion = _rammer.CurrentRegion;
                ram.X = (int)spot.Value.X; ram.Y = (int)spot.Value.Y; ram.Z = (int)spot.Value.Z;
                ram.Realm = _p.Realm;
                if (!ram.AddToWorld()) { _nextRam = now + 10000; return; }
                ram.Heading = ram.GetHeading(gate);
                if (!AutonomousWorldBotController.InSiegeRange(ram, gate) || !ram.TryTakeControl(_rammer))
                {
                    LogEvent(_p.Name, $"RvR: {_rammer.Name} could not set up the ram ({ram.GetDistanceTo(gate)} from the door).");
                    ram.Delete(); _nextRam = now + 10000; return;
                }
                _ram = ram; _ramDoor = gate;
                Say($"RvR: {_rammer.Name} sets up a siege ram at the door.");
                return;
            }
            if (_ram.Owner != _rammer && !_ram.TryTakeControl(_rammer)) { if (!_rammer.IsWithinRadius(_ram, 230)) (_rammer.Brain as DOL.AI.Brain.BotBrain)?.AssistPlayerAttack(gate); return; }
            if (_ram.SiegeWeaponTimer.IsAlive) return;
            _rammer.TargetObject = gate;
            if (_ram.TargetObject != gate) { _ram.TargetObject = gate; _ram.CurrentState &= ~GameSiegeWeapon.eState.Aimed; }
            _ram.UpdateRamStatus();
            if ((_ram.CurrentState & GameSiegeWeapon.eState.Armed) == 0) _ram.Arm();
            else if ((_ram.CurrentState & GameSiegeWeapon.eState.Aimed) == 0) _ram.Aim();
            else { _ram.Fire(); if (_ram.ShotsFired % 5 == 1) LogEvent(_p.Name, $"RvR: ram of {_rammer.Name}: {_ram.ShotsFired} shots, {_ram.ConfirmedHits} hits, door {gate.HealthPercent}%."); }
        }

        private readonly Dictionary<int, long> _cantHit = new();      // guards behind a wall: spell after spell did nothing
        private long _missedAt;

        private void WarHunt(long now)
        {
            if (Beaten) { WarSkipQuiet("they beat us"); return; }
            RaiderState = $"fighting {_foe?.Name ?? "them"}, {Alive} of {Members.Count} of us standing";
            if (FightBack(2400, true)) { _warHit = now; if (WarSeconds > 600) WarSkipQuiet("this fight takes too long"); return; }
            if (TargetGone)
            {
                if (_foe != null && !_foe.IsAlive) { WarOver($"{_foe.Name} is down. Realm points: {_p.RealmPoints}"); return; }
                WarOver("they are gone");
                return;
            }
            if (now - Math.Max(_warHit, _warSince) < 6000 || now < _warNext) return;
            // Nobody close: they moved on. After them, a few times.
            if (_foe.CurrentRegionID != _p.CurrentRegionID || ++_chases > 5) { _chases = 0; WarSkipQuiet($"{_foe.Name} got away"); return; }
            _keep = null; Now(War.Choose);
        }
        private int _chases;

        // The big keeps of New Frontiers have a dozen doors: outer gates, tower doors, side doors and the door of the keep itself.
        // Owner, 12/25: "they must attack the main keep door, not the side door". So: the innermost main door we can walk up to.
        private GameKeepDoor _door;
        private Vector3 _doorSpot;
        private long _doorAt;
        private AbstractGameKeep _doorOf, _saidShield, _outsideOf;
        private Vector3 _outside;        // just outside the first door of the last siege

        private GameKeepDoor NextDoor(long now)
        {
            if (_doorOf == _keep && now - _doorAt < (_door == null ? 5000 : 15000) && (_door == null || _door.IsAlive && _door.State == eDoorState.Closed)) return _door;
            var had = _doorOf == _keep ? _door : null;
            _doorOf = _keep; _doorAt = now;
            var nav = PathfindingProvider.Instance;
            var here = Pos(_p); var centre = KeepPos(_keep);
            var all = _keep.Doors.Values.Where(d => d.IsAttackableDoor && !_keep.Doors.Values.Any(q => q != d && q.IsPostern && q.IsWithinRadius(d, 200))).ToList();
            int ground = all.Count == 0 ? 0 : all.Min(d => d.Z);
            var closed = all.Where(d => d.IsAlive && d.State == eDoorState.Closed).ToList();       // upstairs too
            var low = closed.Where(d => d.Z - ground <= 250).ToList();
            var lord = _keep.Guards.Values.OfType<GuardLord>().FirstOrDefault(l => l.IsAlive);
            bool Open(Vector3 to) => _p.CurrentZone != null && AutonomousZoneItinerary.HasCompleteCorridor(nav, _p.CurrentZone, here, to);
            bool WalkUp(GameKeepDoor d, out Vector3 spot)
            {
                var at = Pos(d); spot = at;
                if (_p.IsWithinRadius(d, 220)) { spot = here; return true; }
                double front = d.Heading * Math.PI * 2 / 4096;
                var ways = new[] { Vector2.Normalize(new(at.X - centre.X, at.Y - centre.Y)), new Vector2(-(float)Math.Sin(front), (float)Math.Cos(front)), new Vector2((float)Math.Sin(front), -(float)Math.Cos(front)) };
                foreach (var way in ways)
                    if (nav.GetClosestPoint(_p.CurrentZone, new Vector3(at.X + way.X * 130, at.Y + way.Y * 130, at.Z), 50, 50, 200, nav.DefaultFilters) is { } c && Open(c)) { spot = c; return true; }
                return false;
            }
            _door = null;
            if (closed.Count > 0)
            {
                bool toLord = lord != null && Open(Pos(lord));
                // First the way to him, on whatever floor: of the doors we can walk up to, the one nearest to him. Then, because the
                // game keeps bots from hurting him while a door on the ground floor stands, those that are left down there.
                var aim = lord != null ? Pos(lord) : centre;
                if (!toLord) foreach (var d in closed.OrderBy(d => AutopilotRvr.SideDoor(_keep, d)).ThenBy(d => Vector3.Distance(Pos(d), aim))) if (WalkUp(d, out var spot)) { _door = d; _doorSpot = spot; break; }
                if (_door == null && (!toLord || lord is { ShieldedFromBots: true }))
                    foreach (var d in low.OrderBy(d => AutopilotRvr.SideDoor(_keep, d)).ThenBy(d => d.DoorId % 100 != 1).ThenByDescending(d => d.DoorId % 100 == 1 ? Vector2.Distance(new(d.X, d.Y), new(centre.X, centre.Y)) : 0).ThenBy(d => _p.GetDistanceTo(d))) if (WalkUp(d, out var spot)) { _door = d; _doorSpot = spot; break; }
                if (_door == null && !toLord) { _door = had != null && had.IsAlive && had.State == eDoorState.Closed ? had : AutopilotRvr.Gate(_keep); if (_door != null && _door != had) _doorSpot = _warGoal; }
                if (toLord && _door != null && _saidShield != _keep) { _saidShield = _keep; Say("RvR: the way to the lord is open, but bots can't hurt him until every door on the ground floor is down. Breaking those first."); }
            }
            if (_door != null && _door.DoorId % 100 == 1 && _doorSpot != default && Vector2.Distance(new(_doorSpot.X, _doorSpot.Y), new(centre.X, centre.Y)) > Vector2.Distance(new(_door.X, _door.Y), new(centre.X, centre.Y))
                && _outsideOf != _keep) { _outside = _doorSpot; _outsideOf = _keep; }
            if (_door != had)
                LogEvent(_p.Name, $"RvR: next door {(_door == null ? "none, the way to the lord is open" : $"{_door.DoorId % 100}, {_door.GetDistanceTo(new Point3D(_keep.X, _keep.Y, _keep.Z))} from the middle")}; doors: "
                    + string.Join(", ", _keep.Doors.Values.Select(d => $"{d.DoorId % 100}{(d.IsPostern ? "side" : "")} at {Vector2.Distance(new(d.X, d.Y), new(centre.X, centre.Y)):0} up {d.Z - ground} {(d.IsAlive && d.State == eDoorState.Closed ? d.HealthPercent + "%" : "open")}")));
            return _door;
        }

        private void WarSiege(long now)
        {
            if (_keep == null) { Now(War.Choose); return; }
            if (_keep.Realm == _p.Realm) { SkipFor("k" + _keep.KeepID, 60); WarOver($"{_keep.Name} is ours after {WarSeconds / 60} minutes! Realm points: {_p.RealmPoints}"); Now(War.Leave); return; }
            if (Beaten) { WarSkipQuiet($"the guards of {_keep.Name} beat us"); return; }
            if (WarSeconds > 45 * 60) { WarSkipQuiet($"{_keep.Name} takes too long"); return; }

            var gate = NextDoor(now);
            var lord = _keep.Guards.Values.OfType<GuardLord>().FirstOrDefault(l => l.IsAlive);
            var centre = new Point3D(_keep.X, _keep.Y, _keep.Z);
            bool raiding = CompanionRaidSiege.Active(_p);
            RaiderState = $"siege of {_keep.Name}: " + (gate != null ? $"door at {gate.HealthPercent}%" : $"way in is open, lord at {lord?.HealthPercent ?? 0}%") + $", {Alive} of {Members.Count} standing";
            if (now > _warNext)
            {
                _warNext = now + 15000;
                if (!raiding && Members.Count > 8 && _p.IsWithinRadius(centre, 4000)) CompanionRaidSiege.RequestAssault(_p, _keep);
                if (Members.Count - Alive >= 4) Order("order rez");
                LogEvent(_p.Name, "RvR: " + RaiderState + $" (me: {(_p.IsAttacking ? "swinging at" : _p.IsCasting ? "casting at" : _steed != null ? "riding" : "idle,")} {_p.TargetObject?.Name}{(_p.TargetObject == null || _p.TargetInView ? "" : ", out of view")}{(_p.IsMoving ? ", moving" : "")})" + (raiding || Members.Count <= 8 ? "" : ", squads not at work yet"));
            }
            if (_p.IsCasting) return;
            // On foot, a target chosen, but the game client let go of it: he stood before the captain and did nothing (12/25 13:07).
            if (_steed == null && now > _askSeen && now > _settleUntil && !_p.TargetInView && _p.TargetObject is GameNPC { IsAlive: true } lost && _p.IsWithinRadius(lost, 1500))
            { _askSeen = now + 1200; _p.Out.SendChangeTarget(lost); FaceTarget(lost); }

            // Too far for the squads to be sent out, or they moved on: go with them.
            if (!_p.IsWithinRadius(centre, 3900) && gate != null && _warGoalFor == _keep) { if (!RideTo(_warGoal, 250)) WarSkipQuiet("the way back to the gate is shut"); return; }
            if (gate != null)
            {
                // The doors are the crews' work, or the group's: fight whoever shows up, from here.
                if (!raiding) { BeatDoor(gate, now); WorkRam(gate, now); }
                if (!FightBack(1600, false))
                {
                    if (_p.TargetObject is GameNPC) Select(null);
                    // Nobody to burn: spells do nothing to a door, the mace does.
                    if (_swingFor != gate) { _swingFor = gate; _swingAt = SwingSpot(gate); }
                    if (!_p.IsWithinRadius(gate, 118) && _swingAt is { } arm) RideTo(arm, 25);
                    else if (!_p.IsWithinRadius(gate, 190)) RideTo(_doorSpot, 70);
                    else if (_steed != null) Dismount();
                    else if (now > _nextSwing && now > _settleUntil)
                    {
                        _nextSwing = now + 5000;
                        if (_p.TargetObject != gate) { _p.TargetObject = gate; _p.Out.SendChangeTarget(gate); }
                        FaceTarget(gate);
                        if (!_p.IsAttacking) _p.attackComponent.RequestStartAttack(gate);
                    }
                }
                return;
            }
            RamHome();
            // The way in is open: to the lord with the storming party.
            if (lord == null) { FightBack(1800, true); return; }
            if (_p.TargetObject is not GameBot || !FightBack(900, false)) Select(lord);
            if (_steed == null && now > _nextDoor)
            {
                _nextDoor = now + 4000;
                if (!raiding) foreach (var b in Members.OfType<GameBot>()) if (b.IsAlive && b.Brain is DOL.AI.Brain.BotBrain { HasAggro: false } brain) brain.AssistPlayerAttack(lord);
            }
            if (_warOpen != _keep) { _warOpen = _keep; _nextJump = now + 12000; }        // let the others clear the yard first
            if (now < _nextJump && !_p.IsWithinRadius(lord, 1500)) { FightBack(1500, false); return; }
            // Owner, 12/25: "all game boundaries must be followed": up the real stairs, never through a floor.
            if (!WayOpen(Pos(lord), now))
            {
                if (TakeStairs(Pos(lord), now)) { _noStairs = 0; return; }
                if (_noStairs == 0) _noStairs = now;
                if (now - _noStairs > 40000) { _noStairs = 0; WarSkipQuiet($"I find no way up to {lord.Name}"); }
                else FightBack(1500, false);
                return;
            }
            _noStairs = 0;
            WarEngage(_p.TargetObject as GameNPC ?? lord);
        }
        private long _noStairs, _askSeen;

        private Vector3 _openTo; private long _openAt; private bool _open;
        private bool WayOpen(Vector3 to, long now)
        {
            if (now - _openAt < 2500 && Vector3.Distance(_openTo, to) < 150) return _open;
            _openAt = now; _openTo = to;
            return _open = _p.CurrentZone != null && AutonomousZoneItinerary.HasCompleteCorridor(PathfindingProvider.Instance, _p.CurrentZone, Pos(_p), to);
        }

        private Task<(Vector3 A, Vector3 B)?> _stepTask;
        private (Vector3 A, Vector3 B)? _step;
        private Vector3 _stepGoal;
        private long _stepAt;

        /// <summary>The walking map of New Frontiers lacks one step in the stairs of every tower: the lower flight ends at 443, the
        /// upper begins at 475 above the ground, a pace apart. Walk to the one, take the step, walk on. False when there is none.</summary>
        private bool TakeStairs(Vector3 goal, long now)
        {
            if (Vector3.Distance(_stepGoal, goal) > 250 || now - _stepAt > 90000)
            {
                _stepGoal = goal; _stepAt = now; _step = null;
                var zone = _p.CurrentZone; var from = Pos(_p);
                var tower = GameServer.KeepManager.GetKeepsOfRegion(_p.CurrentRegionID).OfType<AbstractGameKeep>()
                    .OrderBy(k => Vector2.Distance(new(k.X, k.Y), new(_p.X, _p.Y))).FirstOrDefault();
                if (tower is not GameKeepTower || Vector2.Distance(new(tower.X, tower.Y), new(_p.X, _p.Y)) > 2500) { _stepTask = null; return false; }
                var centre = KeepPos(tower);
                var open = tower.Doors.Values.Where(d => d.IsAttackableDoor && (!d.IsAlive || d.State == eDoorState.Open)).OrderBy(d => d.Z).Select(d => (Vector3?)Pos(d)).FirstOrDefault();
                _stepTask = Task.Run(() => AutopilotRvr.StairStep(zone, centre, from, goal) ?? (open is { } door && from.Z - centre.Z < 200 ? AutopilotRvr.Doorsill(zone, centre, door, from) : null));
            }
            if (_stepTask != null)
            {
                if (!_stepTask.IsCompleted) return true;
                _step = _stepTask.IsFaulted ? null : _stepTask.Result;
                _stepTask = null;
                LogEvent(_p.Name, _step is { } f ? $"RvR: the stairs: step from {f.A.X:0},{f.A.Y:0},{f.A.Z:0} to {f.B.X:0},{f.B.Y:0},{f.B.Z:0} ({Vector3.Distance(f.A, f.B):0} apart)." : "RvR: no stairs and no doorsill found.");
            }
            if (_step is not { } step) return false;
            if (Vector2.Distance(new(_p.X, _p.Y), new(step.A.X, step.A.Y)) > 45 || Math.Abs(_p.Z - step.A.Z) > 60) return RideTo(step.A, 40, true);
            if (_steed != null) { Dismount(); return true; }
            if (now < _settleUntil || _p.IsCasting) return true;
            PutAt(step.B.X, step.B.Y, step.B.Z - 25, _p);
            _step = null; _stepGoal = default; _openAt = 0; _nextPlan = 0;
            return true;
        }
        private AbstractGameKeep _warOpen;
    }
}
