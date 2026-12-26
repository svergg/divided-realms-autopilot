// Divided Realms Autopilot (basic edition): group, travel, hunt, rest, fight. Ported from the Living Server autopilot.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using DOL.GS.PacketHandler;
using DOL.GS.Movement;

namespace DOL.GS.Autopilot
{
    public sealed partial class AutopilotSession
    {
        private const int TickMs = 250;
        private const int UserOverrideDistance = 300;
                private const int CastRange = 1300;

        private readonly GamePlayer _p;
        private readonly ECSGameTimer _timer;
        private Vector3 _anchor;
        private ushort _anchorRegion;
        private int _radius;
        private Vector3? _footPos;                // where we left the character on foot
        private GameTaxi _steed;
        private Vector3? _travelDest;
        private long _travelStarted;
        private GameNPC _target;
        private long _nextWanderAt;
        private long _lastMinionTry;
        private long _lastSummonTry;
        private long _lastFailNote;
        private long _nextTrainCheck;
        private long _pausedUntil;
        private int _errorCount;
        private int _clientMoveTicks;
        private long _settleUntil;   // after getting off the horse, wait before casting
        private Vector3 _stillAt; private long _stillSince;
        private bool Settled
        {
            get
            {
                long now = Environment.TickCount64;
                if (Vector3.Distance(_stillAt, Pos(_p)) > 5) { _stillAt = Pos(_p); _stillSince = now; }
                // The game can go on saying "moving" after a ride: standing in one spot for 2 seconds is standing still.
                if (_p.IsMoving && now - _stillSince > 2000) _p.CurrentSpeed = 0;
                return now >= _settleUntil && !_p.IsMoving;
            }
        }
        private int _losFails;
        private long _losMoveUntil;
        private bool _resting;
        private bool _walkTest;
        private int _walkTestLeg;
        private Vector3 _walkTestHome;

        public string State { get; private set; } = "starting";
        public GamePlayer Player => _p;
        public string PlayerName => _p?.Name;
        public bool Running { get; private set; }

        public AutopilotSession(GamePlayer player)
        {
            _p = player;
            _timer = new ECSGameTimer(player, Tick);
        }

        public void Start(int radius, bool walkTest)
        {
            _radius = radius;
            _anchor = Pos(_p);
            _anchorRegion = _p.CurrentRegionID;
            _walkTest = walkTest;
            _walkTestLeg = 0;
            _walkTestHome = _anchor;
            _footPos = Pos(_p);
            _target = null;
            Running = true;
            _timer.Start(TickMs);
            _roadRide = AutopilotQuester.IsOn(_p);
            if (_roadRide) { AutopilotQuester.Settings(); _settleUntil = Environment.TickCount64 + 8000; }
            _warRide = _roadRide || _warRide && AutopilotRaider.IsOn(_p);
            if (!_roadRide) StartCrews();
        }

        public void Stop(string why)
        {
            if (!Running) return;
            Running = false;
            _timer.Stop();
            MeterOff();
            EndWaves();
            StopCrews("autopilot off");
            Dismount();
            State = "off";
            if (_p.ObjectState == GameObject.eObjectState.Active && why != null)
                Say("Autopilot off: " + why);
            else LogEvent(_p?.Name, "stopped" + (why != null ? ": " + why : ""));
        }

        private static Vector3 Pos(GameObject o) => new(o.X, o.Y, o.Z);

        private void Say(string msg)
        {
            _p.Out?.SendMessage("[Autopilot] " + msg, eChatType.CT_System, eChatLoc.CL_SystemWindow);
            LogEvent(_p.Name, msg);
        }

        private void Note(string msg)
        {
            // Rate-limited problem report so the chat isn't flooded.
            if (Environment.TickCount64 - _lastFailNote < 10000) return;
            _lastFailNote = Environment.TickCount64;
            Say(msg);
        }

        private int Tick(ECSGameTimer t)
        {
            try
            {
                if (!Running) return 0;
                // Logged out (or this character object was replaced by a new login): end this session.
                if (_p.Client == null || _p.Client.Player != _p || _p.ObjectState == GameObject.eObjectState.Deleted) { Stop(null); return 0; }
                // Mid-teleport (zoning, a house exit, a portal): wait it out, but no more than a minute.
                if (_p.ObjectState != GameObject.eObjectState.Active)
                {
                    if (_zoningSince == 0) _zoningSince = Environment.TickCount64;
                    if (Environment.TickCount64 - _zoningSince > 60000) { Stop(null); return 0; }
                    State = "zoning";
                    return TickMs;
                }
                _zoningSince = 0;
                if (HandleDeath()) return TickMs;
                if (_p.CurrentRegionID != _anchorRegion)
                {
                    // New region (a release, a portal): hunt around here from now on.
                    CleanupSteed();
                    _travelDest = null;
                    _anchor = Pos(_p);
                    _anchorRegion = _p.CurrentRegionID;
                    _footPos = Pos(_p);
                    _target = null;
                    _offer = null;
                }

                // Paused because the character was moved by someone else (you, or the game itself).
                if (Environment.TickCount64 < _pausedUntil)
                {
                    State = "paused (you moved your character)";
                    if (Vector3.Distance(_footPos ?? Pos(_p), Pos(_p)) > 50) { _footPos = Pos(_p); _pausedUntil = Environment.TickCount64 + 60000; }
                    return TickMs;
                }
                // On foot and somewhere we didn't put them: the person took the controls (or the game moved them).
                // Pause for a minute instead of quitting; if nothing moves the character in that minute, carry on.
                // Only movement reported by the game client counts (you pressing keys); the server repositioning the
                // character (taxi sync, companion travel, knockbacks) doesn't.
                bool clientMoving = _steed == null && !Traveling && !_onFoot && _p.IsMoving && _p.CurrentSpeed > 0
                                    && Environment.TickCount64 > _settleUntil + 2000; // leftover motion right after a dismount doesn't count
                _clientMoveTicks = clientMoving ? _clientMoveTicks + 1 : 0;
                if (!clientMoving && _steed == null) _footPos = Pos(_p);
                if (_steed == null && _clientMoveTicks >= (_roadRide ? 12 : 3) && !(_roadRide && _p.InCombat) && _footPos.HasValue && Vector3.Distance(_footPos.Value, Pos(_p)) > 0)
                {
                    _footPos = Pos(_p);
                    _travelDest = null;
                    _target = null;
                    _pausedUntil = Environment.TickCount64 + 60000;
                    Say("You moved your character, so I'm pausing. I'll carry on after a minute with no movement (/autopilot off to stop for good).");
                    return TickMs;
                }
                // Riding, but off the horse now (you jumped off, or the game dismounted us): carry on on foot.
                if (_steed != null && _p.Steed != _steed)
                {
                    CleanupSteed();
                    _travelDest = null;
                    _footPos = Pos(_p);
                    _settleUntil = Environment.TickCount64 + 1800;
                    if (_p.IsSwimming && !_warRide) SwimHop();
                    else LogEvent(_p.Name, "Off the horse unexpectedly; carrying on on foot.");
                }
                else if (!Camping && !_warRide && _p.IsSwimming && Environment.TickCount64 - _lastWantMove < 5000) SwimHop();

                UpdateTravel();
                if (!Camping && UnstuckWatch()) return TickMs;
                WriteStatus();
                if (AutopilotTraining.Enabled && Environment.TickCount64 > _nextTrainCheck)
                {
                    _nextTrainCheck = Environment.TickCount64 + 30000;
                    if (!_p.InCombat) AutopilotTraining.TrainNow(_p, quiet: true);
                }
                if (_walkTest) WalkTest();
                else Think();
            }
            catch (Exception e)
            {
                // Log and keep going; only give up if errors keep coming.
                LogEvent(_p.Name, "ERROR " + e);
                if (++_errorCount > 20) { Stop("too many internal errors (" + e.GetType().Name + ": " + e.Message + ")"); return 0; }
                _travelDest = null;
                _target = null;
                return 1000;
            }
            return Running ? TickMs : 0;
        }

        // ---------------- movement (mounted) ----------------

        public static short Speed = 500; // /autopilot speed <n>
        private bool _stayInHousing;
        private long _zoningSince;
        private long _nextOffMapNote;     // set while the person wants to stay in a house area (not used by default)

        private short TravelSpeed(float distance) => (short)Math.Max(_roadRide ? 450 : _warRide ? 600 : 300, (int)_p.MaxSpeedBase); // the horse keeps to your run speed

        /// <summary>Owner: "get rid of the horse". Without it, trips are hops: the player and the whole group move together.</summary>
        public static bool HorseOn = false;
        private long _nextGroupHop;

        private bool HopTo(Vector3 dest)
        {
            long now = Environment.TickCount64;
            if (now < _nextGroupHop) return true;    // still arriving from the last one
            _nextGroupHop = now + 5000;
            if (_steed != null) CleanupSteed();
            if (_p.IsSitting) _p.Sit(false);
            _p.MoveTo(_p.CurrentRegionID, (int)dest.X, (int)dest.Y, (int)dest.Z + 5, _p.Heading);
            int i = 0;
            foreach (var b in Members.OfType<GameBot>())
                if (b.IsAlive && !b.InCombat && b.CurrentRegionID == _p.CurrentRegionID)
                {
                    b.StopMoving();
                    b.MoveTo(_p.CurrentRegionID, (int)dest.X + 50 + 25 * (i % 4), (int)dest.Y + 50 - 30 * (i / 4), (int)dest.Z + 5, b.Heading);
                    i++;
                }
            _travelDest = null;
            _footPos = Pos(_p);
            _settleUntil = now + 1500;
            return true;
        }

        private bool Mount()
        {
            // Owner 15:52: "get rid of the pony he won't need it anymore" - no horse while the power group camps.
            
            if (_steed != null && _p.Steed == _steed) return true;
            if (_p.IsSwimming && !_warRide) { SwimHop(); return false; } // a horse can't swim
            // On the way to war it does: the sea between the realms is part of the way (12/25). It starts at the surface.
            float z = _p.IsSwimming && SafeDestination(Pos(_p)) is { } top && top.Z > _p.Z ? top.Z : _p.Z;
            if (_p.IsSitting) _p.Sit(false);
            var steed = new GameTaxi
            {
                Name = _p.Name + "'s horse",
                Realm = _p.Realm,
                CurrentRegionID = _p.CurrentRegionID,
                X = _p.X, Y = _p.Y, Z = (int)z,
                Heading = _p.Heading,
                Model = GameTaxi.RideableModel(449),
                Flags = GameNPC.eFlags.PEACE | GameNPC.eFlags.CANTTARGET,
            };
            if (!steed.AddToWorld()) { Note("couldn't create the travel horse."); return false; }
            if (!_p.MountSteed(steed, true))
            {
                steed.Delete();
                Note("couldn't get on the travel horse.");
                return false;
            }
            _steed = steed;
            return true;
        }

        private void CleanupSteed()
        {
            _wholeRide = false;
            if (_steed == null) return;
            var s = _steed;
            _steed = null;
            s.StopMoving();
            if (s.ObjectState == GameObject.eObjectState.Active) s.Delete();
        }

        private void Dismount()
        {
            _travelDest = null;
            if (_steed == null) return;
            var at = Pos(_steed);
            ushort heading = _steed.Heading;
            _steed.StopMoving();
            if (_p.Steed == _steed) _p.DismountSteed(true);
            CleanupSteed();
            if (_p.ObjectState == GameObject.eObjectState.Active)
                _p.MoveTo(_p.CurrentRegionID, (int)at.X, (int)at.Y, (int)at.Z, heading);
            _footPos = Pos(_p);
            _settleUntil = Environment.TickCount64 + 1800;
        }

        /// <summary>Moves the commander (and its subpets) next to a spot we're arriving at.</summary>
        private void BringPetAlong(Vector3 at)
        {
            var cmd = _p.ControlledBrain?.Body;
            if (cmd == null || !cmd.IsAlive || cmd is TurretPet) return;
            void Move(GameNPC n, int off)
            {
                if (n == null || !n.IsAlive) return;
                n.StopMoving();
                n.MoveTo(_p.CurrentRegionID, (int)at.X + off, (int)at.Y + off, (int)at.Z, n.Heading);
            }
            Move(cmd, 60);
            if (cmd is CommanderPet c && c.ControlledNpcList != null)
            {
                int i = 0;
                foreach (var b in c.ControlledNpcList) Move(b?.Body, 90 + 30 * i++);
            }
        }

        private long _nextHop;
        private List<Vector3> _route;
        /// <summary>Walk, doors and jumps, but no swimming: the horse can't swim.</summary>
        private static readonly EDtPolyFlags[] DryFilters = { EDtPolyFlags.All ^ EDtPolyFlags.Disabled ^ EDtPolyFlags.Swim, 0 };
        private int _routeIndex;
        private short _routeSpeed;
        private int _nodeRetries;
        private long _nextRouteLog;

        /// <summary>The navmesh path (corner points) from start to dest inside one zone; just [dest] without navmesh data.</summary>
        private List<Vector3> PlanRoute(Vector3 start, Vector3 dest) => PlanRouteRaw(start, dest);

        private List<Vector3> PlanRouteRaw(Vector3 start, Vector3 dest)
        {
            var list = new List<Vector3>();
            var zone = _p.CurrentRegion?.GetZone((int)start.X, (int)start.Y);
            var nav = PathfindingProvider.Instance;
            if (zone != null && nav.IsAvailable && nav.HasNavmesh(zone))
            {
                Span<WrappedPathfindingNode> nodes = stackalloc WrappedPathfindingNode[256];
                var res = nav.GetPathStraight(zone, start, dest, DryFilters, nodes);   // keep out of water if possible
                if (res.Status != PathfindingStatus.PathFound && res.Status != PathfindingStatus.BufferTooSmall)
                    res = nav.GetPathStraight(zone, start, dest, nav.DefaultFilters, nodes);   // walking: never through water
                int n = Math.Min(res.NodeCount, nodes.Length);
                for (int i = 0; i < n; i++)
                {
                    var pt = nodes[i].Position;
                    if (i == 0 && Vector2.Distance(new Vector2(pt.X, pt.Y), new Vector2(start.X, start.Y)) < 30) continue;
                    list.Add(pt);
                }
            }
            if (list.Count == 0 || Vector2.Distance(new Vector2(list[^1].X, list[^1].Y), new Vector2(dest.X, dest.Y)) > 60) list.Add(dest);
            return list;
        }

        /// <summary>Sends the horse to the next corner of the route. False when the route is finished.</summary>
        private bool NextRouteNode()
        {
            if (_steed == null || _route == null || _routeIndex >= _route.Count) return false;
            _steed.WalkTo(_route[_routeIndex], _routeSpeed);
            return true;
        }
        private long _nextCityLeave;
        private long _nextNoRouteNote;
        public Vector3? LastNoRoute;
        public long LastNoRouteAt;

        private void NoRoute(Vector3 dest, string why)
        {
            LastNoRoute = dest; LastNoRouteAt = Environment.TickCount64;
            if (Environment.TickCount64 < _nextNoRouteNote) return;
            _nextNoRouteNote = Environment.TickCount64 + 60000;
            LogEvent(_p.Name, $"No walkable route to ({(int)dest.X},{(int)dest.Y}): {why}.");
        }
        private Vector3? _lastHopGoal;

        /// <summary>True when a full walkable path inside one zone leads from start to dest, every point on the map.</summary>
        /// <summary>The nearest point on the walkable map (dry if possible), within 700 units, or null.</summary>
        private Vector3? NearestWalkable(Vector3 at)
        {
            var zone = _p.CurrentRegion?.GetZone((int)at.X, (int)at.Y);
            var nav = PathfindingProvider.Instance;
            if (zone == null || !nav.IsAvailable || !nav.HasNavmesh(zone)) return null;
            foreach (float r in new[] { 120f, 300f, 700f })
            {
                var pt = nav.GetClosestPoint(zone, at, r, r, r, DryFilters) ?? nav.GetClosestPoint(zone, at, r, r, r, nav.DefaultFilters);
                if (pt.HasValue && Vector2.Distance(new Vector2(pt.Value.X, pt.Value.Y), new Vector2(at.X, at.Y)) > 15) return pt;
            }
            return null;
        }

        private bool RideableRoute(Vector3 start, Vector3 dest, out string why)
        {
            why = null;
            var region = _p.CurrentRegion;
            var zoneStart = region?.GetZone((int)start.X, (int)start.Y);
            var zoneDest = region?.GetZone((int)dest.X, (int)dest.Y);
            if (zoneStart == null || zoneDest == null) { why = "off the map"; return false; }
            if (zoneStart != zoneDest) { why = $"{zoneStart.Description} to {zoneDest.Description}"; return false; }
            var nav = PathfindingProvider.Instance;
            if (!nav.IsAvailable || !nav.HasNavmesh(zoneStart)) return true; // no map data: nothing better to go on
            Span<WrappedPathfindingNode> nodes = stackalloc WrappedPathfindingNode[256];
            var res = nav.GetPathStraight(zoneStart, start, dest, nav.DefaultFilters, nodes);
            if (res.Status != PathfindingStatus.PathFound && res.Status != PathfindingStatus.BufferTooSmall) { why = "no walkable path: " + res.Status; return false; }
            int n = Math.Min(res.NodeCount, nodes.Length);
            if (n > 0 && Vector2.Distance(new Vector2(nodes[n - 1].Position.X, nodes[n - 1].Position.Y), new Vector2(dest.X, dest.Y)) > 300)
            { why = "path stops short"; return false; }
            for (int i = 0; i < n; i++)
                if (region.GetZone((int)nodes[i].Position.X, (int)nodes[i].Position.Y) != zoneStart) { why = "path leaves the zone"; return false; }
            return true;
        }

        /// <summary>A long winding way comes from the pathfinder in pieces, each ending where the search stopped; the realm's bots
        /// chain them the same way. Null when the pieces go in circles or stop short.</summary>
        private List<Vector3> ChainRoute(Vector3 start, Vector3 dest)
        {
            var zone = _p.CurrentRegion?.GetZone((int)start.X, (int)start.Y);
            var nav = PathfindingProvider.Instance;
            if (zone == null || zone != _p.CurrentRegion.GetZone((int)dest.X, (int)dest.Y) || !nav.IsAvailable || !nav.HasNavmesh(zone)) return null;
            var all = new List<Vector3>();
            var ends = new List<Vector3> { start };
            var nodes = new WrappedPathfindingNode[512];
            for (int piece = 0; piece < 16; piece++)
            {
                var res = nav.GetPathStraight(zone, ends[^1], dest, nav.DefaultFilters, nodes);
                if (res.NodeCount < 1 || res.NodeCount > nodes.Length || res.Status != PathfindingStatus.PathFound && res.Status != PathfindingStatus.PartialPathFound) return null;
                for (int i = 0; i < res.NodeCount; i++) all.Add(nodes[i].Position);
                var last = nodes[res.NodeCount - 1].Position;
                if (Vector3.Distance(last, dest) <= 60) return all;
                if (res.Status == PathfindingStatus.PathFound || ends.Any(e => Vector3.Distance(e, last) < 1)) return null;
                ends.Add(last);
            }
            return null;
        }

        private long _nextSwimHop;
        private Vector3? _swimGoal;

        /// <summary>
        /// In water the horse throws him off and the server can't swim him on foot (movement on foot comes from the
        /// game client). So hop out: onto the travel destination if it's within 4000, else onto the nearest dry
        /// walkable ground in its direction, else the nearest walkable ground at all.
        /// </summary>
        private void SwimHop()
        {
            if (Environment.TickCount64 < _nextSwimHop) return;
            _nextSwimHop = Environment.TickCount64 + 4000;
            var here = Pos(_p);
            var goal = _swimGoal ?? _travelDest ?? _anchor;
            Vector3? land = null;
            if (Vector2.Distance(new Vector2(here.X, here.Y), new Vector2(goal.X, goal.Y)) <= 4000) land = SafeDestination(goal);
            if (!land.HasValue)
            {
                var dir = Vector2.Normalize(new Vector2(goal.X - here.X, goal.Y - here.Y));
                if (float.IsNaN(dir.X)) dir = Vector2.UnitX;
                for (int step = 1500; step <= 4500 && !land.HasValue; step += 1000)
                {
                    var c = SafeDestination(new Vector3(here.X + dir.X * step, here.Y + dir.Y * step, here.Z));
                    if (c.HasValue && c.Value.Z > here.Z + 50) land = c;   // ground above the water line
                }
            }
            land ??= SafeDestination(here);
            if (!land.HasValue) { LogEvent(_p.Name, "Swimming and no dry ground found nearby."); return; }
            CleanupSteed();
            _travelDest = null;
            _p.MoveTo(_p.CurrentRegionID, (int)land.Value.X, (int)land.Value.Y, (int)land.Value.Z + 20, _p.Heading);
            BringPetAlong(land.Value);
            _settleUntil = Environment.TickCount64 + 2500;
            LogEvent(_p.Name, $"In the water: hopped onto dry ground at ({(int)land.Value.X},{(int)land.Value.Y}).");
        }

        /// <summary>The place a trip is really for (the ride itself may first head to a border crossing or a stable).</summary>
        private Vector3? _travelGoal;
        private Vector3 TripGoal => _travelGoal ?? _travelDest ?? Pos(_p);

        private bool Travel(Vector3 dest)
        {
            if (Camping) return false;      // the camp stays put; the monsters come to us
            _travelGoal = dest;
            // Long trips use the realm's stable horse routes, like the bots do (AutopilotStables.cs).
            return TravelGround(dest);
        }

        private bool TravelGround(Vector3 dest)
        {
            _swimGoal = dest;
            if (_roadRide && WaitForGuide()) return true;
            if (_roadRide) _beyond = null;
            NoteWantMove();
            var safe = SafeDestination(dest);
            if (!safe.HasValue)
            {
                if (Environment.TickCount64 > _nextOffMapNote)
                {
                    _nextOffMapNote = Environment.TickCount64 + 60000;
                    LogEvent(_p.Name, $"Won't ride to ({(int)dest.X},{(int)dest.Y}): off the map or not walkable.");
                }
                return false;
            }
            dest = safe.Value;
            float dryLen = 0;
            var dry = _roadRide ? DryRoute(Pos(_p), dest, out dryLen) : null;
            // In a lake or river: swim to dry land first (toward where he's going), then plan from there.
            // A trail he has walked successfully before beats a fresh plan.
            // Ride only on the walkable map, like the realm's own bots: inside one zone along a full navmesh path;
            // into another zone via the proper ground crossing on the border (the bots' zone itinerary), never in a
            // straight line over cliffs, water, walls or the map edge, and never by teleporting.
            var region = _p.CurrentRegion;
            var zoneHere = region?.GetZone(_p.X, _p.Y);
            var zoneDest = region?.GetZone((int)dest.X, (int)dest.Y);
            if (dry == null && zoneHere != null && zoneDest != null && zoneHere != zoneDest)
            {
                var nav = PathfindingProvider.Instance;
                if (!AutonomousZoneItinerary.TryNextStep(region, zoneHere, zoneDest, Pos(_p), dest, nav, out var step))
                {
                    NoRoute(dest, $"no ground crossing from {zoneHere.Description} toward {zoneDest.Description}");
                    return false;
                }
                // At the crossing: step over the border (a few dozen units), then carry on from the other side.
                if (_roadRide) _beyond = step.Outside;       // straight over the border on the horse
                else if (Vector2.Distance(new Vector2(_p.X, _p.Y), new Vector2(step.Inside.X, step.Inside.Y)) < 200)
                {
                    CleanupSteed();
                    _travelDest = null;
                    BringPetAlong(step.Outside);
                    _p.MoveTo(_p.CurrentRegionID, (int)step.Outside.X, (int)step.Outside.Y, (int)step.Outside.Z + 10, _p.Heading);
                    BringPetAlong(step.Outside);
                    _settleUntil = Environment.TickCount64 + 1500;
                    LogEvent(_p.Name, $"Crossed from {zoneHere.Description} into the next zone toward {zoneDest.Description}.");
                    return true;
                }
                dest = step.Inside; // ride to the crossing first
            }
            List<Vector3> lead = dry;
            if (dry == null && !RideableRoute(Pos(_p), dest, out string noRide))
            {
                // Often he's just standing a little off the walkable map (a rock, a slope, a ledge, shallow water),
                // so the pathfinder can't start. Start from the nearest walkable spot instead and step onto it first.
                var onMap = NearestWalkable(Pos(_p));
                // At war every wall counts: only a step beside him, never "the nearest ground" behind a wall or under a floor (12/25 12:37).
                if (_warRide && onMap is { } beside && (Vector2.Distance(new(beside.X, beside.Y), new(_p.X, _p.Y)) > 90 || Math.Abs(beside.Z - _p.Z) > 60)) onMap = null;
                if (onMap.HasValue && RideableRoute(onMap.Value, dest, out _))
                {
                    lead = new List<Vector3> { onMap.Value };
                    lead.AddRange(PlanRoute(onMap.Value, dest));
                }
                else if (_warRide && ChainRoute(onMap ?? Pos(_p), dest) is { } chain) lead = chain;
                else
                {
                    NoRoute(dest, noRide);
                    return false;
                }
            }
            if (!HorseOn && !_warRide) return HopTo(dest);
            bool led = _roadRide && TakeGuide(dest);
            if (!led && !Mount()) return false;
            _travelDest = dest;
            _travelStarted = Environment.TickCount64;
            // Taxi horses get no pathfinding from the server (it walks them in a straight line), so steer this one
            // ourselves along the navmesh path, node by node, the way the bots' own movement follows it.
            _route = lead ?? PlanRoute(led ? Pos(_p) : Pos(_steed), dest);
            _routeIndex = 0;
            _nodeRetries = 0;
            if (Vector3.Distance(Pos(_p), dest) > 1500 && Environment.TickCount64 > _nextRouteLog) { _nextRouteLog = Environment.TickCount64 + 20000; LogEvent(_p.Name, $"{(_roadRide ? State + ". " : "")}Route to ({(int)dest.X},{(int)dest.Y}): {_route.Count} corners, {(int)Vector3.Distance(Pos(_p), dest)} away{(dry != null ? $", {(int)dryLen} by dry land" : _roadRide ? ", no dry way" : "")}."); }
            _routeSpeed = TravelSpeed(Vector3.Distance(Pos(_p), dest));
            if (_warRide) StartRide(); else NextRouteNode();
            return true;
        }

        // Owner, 12/25: "the horse ride is glitchy". It stood still at every bend until the next order came. Now it gets the whole way
        // at once, as the stable horses do: needless bends taken out, a point every 350 or so at the height of the ground.
        private Vector3? _beyond;       // a point just over the border to end the ride at, without getting off
        private bool _wholeRide;
        private GameLiving _tankFor;
        private long _tankSince;
        private Vector2 _horseAt;
        private long _horseSince;
        /// <summary>He goes everywhere on the ground: one smooth ride from here to there, never a hop.</summary>
        private bool _roadRide;

        private void StartRide()
        {
            var nav = PathfindingProvider.Instance;
            GameNPC mover = _guide != null ? _guide : _steed;
            var zone = _p.CurrentRegion.GetZone(_p.X, _p.Y);
            var start = _guide != null ? Pos(_p) : Pos(_steed);
            var region = _p.CurrentRegion;
            Zone At(Vector3 v) => region.GetZone((int)v.X, (int)v.Y) ?? zone;
            bool Clear(Vector3 a, Vector3 b) { var z = At(a); return z == At(b) && nav.HasLineOfSight(z, a, b, _roadRide ? DryFilters : nav.DefaultFilters); }
            var bends = new List<Vector3> { start };
            foreach (var p in _route) if (Vector3.Distance(p, bends[^1]) > 25) bends.Add(p);
            var kept = new List<Vector3> { start };
            for (int i = 0; i < bends.Count - 1;)
            {
                int best = i + 1;
                for (int j = i + 2; j < bends.Count && j <= i + 14 && Vector2.Distance(new(bends[i].X, bends[i].Y), new(bends[j].X, bends[j].Y)) < 1600; j++)
                {
                    if (!Clear(bends[i], bends[j])) break;
                    best = j;
                }
                kept.Add(bends[best]);
                i = best;
            }
            // Bends are ridden as a curve, where there is room for one.
            var round = new List<Vector3> { kept[0] };
            for (int i = 1; i < kept.Count - 1; i++)
            {
                float before = Vector3.Distance(kept[i - 1], kept[i]), after = Vector3.Distance(kept[i], kept[i + 1]);
                float cut = Math.Min(150, Math.Min(before, after) / 2.5f);
                var into = Vector3.Lerp(kept[i], kept[i - 1], cut / Math.Max(1, before));
                var from = Vector3.Lerp(kept[i], kept[i + 1], cut / Math.Max(1, after));
                if (cut > 40 && Clear(into, from))
                {
                    var middle = Vector3.Lerp(Vector3.Lerp(into, from, 0.5f), kept[i], 0.5f);
                    round.Add(into); round.Add(middle); round.Add(from);
                }
                else round.Add(kept[i]);
            }
            if (kept.Count > 1) round.Add(kept[^1]);
            kept = round;
            var points = new List<Vector3>();
            for (int i = 1; i < kept.Count; i++)
            {
                var a = kept[i - 1]; var b = kept[i];
                int parts = Math.Max(1, (int)(Vector3.Distance(a, b) / 220));
                for (int k = 1; k < parts; k++)
                {
                    var m = Vector3.Lerp(a, b, k / (float)parts);
                    zone = At(m);
                    if (nav.GetClosestPoint(zone, m, 40, 40, 300, nav.DefaultFilters) is { } ground && Math.Abs(ground.Z - m.Z) <= 300 && nav.GetClosestPoint(zone, ground, 4, 4, 30, nav.DefaultFilters) != null && AutonomousZoneItinerary.HasCompleteCorridor(nav, zone, a, ground)) m.Z = ground.Z;
                    points.Add(m);
                }
                points.Add(b);
            }
            if (_beyond is { } far) points.Add(far);
            PathPoint first = null, last = null;
            foreach (var p in points)
            {
                var point = new PathPoint((int)p.X, (int)p.Y, (int)p.Z, _routeSpeed, DOL.Database.EPathType.Once) { Prev = last };
                if (last != null) last.Next = point; else first = point;
                last = point;
            }
            if (first == null) { _travelDest = null; return; }
            last.WaitTime = 36000;                  // a taxi leaves the world at the end of its way; this one waits for us
            if (_guide == null) _steed.MaxSpeedBase = _routeSpeed;
            mover.CurrentPathPoint = first;
            mover.MoveOnPath(_routeSpeed);
            _travelDest = points[^1];
            _wholeRide = true;
            _horseAt = new(mover.X, mover.Y); _horseSince = Environment.TickCount64;
        }

        private bool Traveling => _travelDest.HasValue;

        private void UpdateTravel()
        {
            if (_guide != null && (!_travelDest.HasValue || _steed != null)) LetGuideGo();
            if (_guide != null) { NoteWantMove(); GuideThink(); return; }
            SkaldStands();
            if (!_travelDest.HasValue || _steed == null) return;
            NoteWantMove();
            if (_wholeRide)
            {
                long riding = Environment.TickCount64 - _travelStarted;
                NoteTrail(Pos(_steed));
                float left = Vector2.Distance(new(_steed.X, _steed.Y), new(_travelDest.Value.X, _travelDest.Value.Y));
                // At every point of the way the horse counts as standing for a moment. Only when it stays on the spot has it stopped (12/25 18:38:
                // the ride was thrown away and begun again every 2 seconds).
                if (Vector2.Distance(new(_steed.X, _steed.Y), _horseAt) > 15) { _horseAt = new(_steed.X, _steed.Y); _horseSince = Environment.TickCount64; }
                bool stopped = riding > 2000 && !_steed.IsMoving && Environment.TickCount64 - _horseSince > 1800;
                if (stopped && left >= 60) LogEvent(_p.Name, $"The ride stopped {(int)left} short at ({_steed.X},{_steed.Y},{_steed.Z}) after {riding / 1000}s.");
                if (left < 60 || stopped || riding > 600000) { _travelDest = null; _route = null; _wholeRide = false; }
                return;
            }
            // Safety net: never let the horse carry him over a zone border or off the map (the server removes a
            // character whose position is in no zone). Stop; the next think re-plans via the border crossing.
            var region = _p.CurrentRegion;
            bool nearEnd = Vector2.Distance(new Vector2(_steed.X, _steed.Y), new Vector2(_travelDest.Value.X, _travelDest.Value.Y)) < 700;
            if (region != null && _steed.IsMoving && !nearEnd)
            {
                var ahead = new Point2D(_steed.X, _steed.Y).GetPointFromHeading(_steed.Heading, 600);
                var zHere = region.GetZone(_steed.X, _steed.Y);
                var zAhead = region.GetZone(ahead.X, ahead.Y);
                if (zHere == null || zAhead == null || zAhead != zHere)
                {
                    CleanupSteed();
                    _travelDest = null;
                    LogEvent(_p.Name, zAhead == null ? $"Stopped before the map edge near ({ahead.X},{ahead.Y})." : "Stopped at a zone border; re-planning the crossing.");
                    return;
                }
            }
            // Keep the commander with us: at riding speed it falls behind and gets lost, costing a re-summon.
            var cmd = _p.ControlledBrain?.Body;
            if (cmd != null && cmd.IsAlive && cmd is not TurretPet && !cmd.InCombat && !_p.IsWithinRadius(cmd, 1200)) BringPetAlong(Pos(_steed));
            var d = Vector3.Distance(new Vector3(_steed.X, _steed.Y, 0), new Vector3(_travelDest.Value.X, _travelDest.Value.Y, 0));
            // Follow the route corner by corner: next corner when this one is reached (or the horse stopped at it).
            if (_route != null && _routeIndex < _route.Count)
            {
                var node = _route[_routeIndex];
                float nd = Vector2.Distance(new Vector2(_steed.X, _steed.Y), new Vector2(node.X, node.Y));
                if (nd < 60 || (!_steed.IsMoving && Environment.TickCount64 - _travelStarted > 800))
                {
                    if (nd < 200 || ++_nodeRetries > 6) { _routeIndex++; _nodeRetries = 0; }
                    if (_routeIndex < _route.Count) { NextRouteNode(); return; }
                }
                else return;
            }
            bool stuck = !_steed.IsMoving && Environment.TickCount64 - _travelStarted > 2500;
            if (d < 120 || stuck || Environment.TickCount64 - _travelStarted > 180000)
            {
                _travelDest = null; // arrived (or gave up); stay mounted until something needs us on foot
                _route = null;
            }
        }

        private void WalkTest()
        {
            State = "walk test";
            if (Traveling) return;
            if (_walkTestLeg == 0)
            {
                double a = _p.Heading * Math.PI * 2 / 4096.0;
                var dest = new Vector3(_walkTestHome.X - (float)(Math.Sin(a) * 800), _walkTestHome.Y + (float)(Math.Cos(a) * 800), _walkTestHome.Z);
                Say("Walk test: riding forward...");
                if (!Travel(dest)) { Stop("walk test: couldn't start moving."); return; }
                _walkTestLeg = 1;
            }
            else if (_walkTestLeg == 1)
            {
                Say("Walk test: riding back...");
                Travel(_walkTestHome);
                _walkTestLeg = 2;
            }
            else
            {
                Dismount();
                Stop("walk test finished. Tell Claude how it looked.");
            }
        }

        // ---------------- brain ----------------

        private long _busyAt; private long _busyXp; private int _busyWave;

        /// <summary>Nothing achieved for 2 minutes (no experience, no new wave, not dead): start over from a clean slate.</summary>
        private void StallWatch()
        {
            long now = Environment.TickCount64;
            if (_busyAt == 0 || _p.Experience != _busyXp || _waveNo != _busyWave || !_p.IsAlive || Traveling) { _busyAt = now; _busyXp = _p.Experience; _busyWave = _waveNo; return; }
            if (now - _busyAt < 120000) return;
            _busyAt = now;
            LogEvent(_p.Name, $"STALLED 2 minutes at level {_p.Level}: state \"{State}\", target {_target?.Name ?? "-"}, combat {_p.InCombat}, casting {_p.IsCasting}, moving {_p.IsMoving}, sitting {_p.IsSitting}, mana {_p.ManaPercent}%, wave left {_wave.Count}. Resetting.");
            if (_p.IsCasting) _p.StopCurrentSpellcast();
            if (_p.IsSitting) _p.Sit(false);
            _resting = false; _target = null; _pullTarget = null; _lastCastId = 0; _travelDest = null;
            _blockedSpells.Clear();
            EndWaves();
        }

        private void Think()
        {
            StallWatch();
            var pet = _p.ControlledBrain?.Body;
            if (pet is TurretPet)
            {
                // A main turret stays where it was planted: let go of one that was left behind, and never wait for it.
                if (!_p.InCombat && !_p.IsWithinRadius(pet, 1500)) _p.CommandNpcRelease();
                pet = null;
            }
            if (pet != null && _commanderBody == null && _commanderSpellLevel > 0) _commanderBody = pet;

            // 0. Get out of a fight that is going badly; keep a healer at all times.
            if (Escape()) return;
            if (!_p.InCombat && KeepHealer()) return;
            if (!_p.InCombat && KeepGroup()) return;

            // 1. Pets first (on foot).
            if (pet == null || !pet.IsAlive)
            {
                if (!_p.InCombat && !_p.IsCasting && Environment.TickCount64 - _lastSummonTry > 9000 && UsableSpells().Any(x => IsPetSpell(x.spell)))
                {
                    _lastSummonTry = Environment.TickCount64;
                    if (Traveling || _steed != null) Dismount();
                    if (!Settled) { _lastSummonTry = 0; State = "getting ready to summon"; return; }
                    if (TrySummonCommander(out string why)) { State = "summoning commander"; return; }
                    if (why != null) Note("Can't summon my pet: " + why);
                }
                else if (_p.IsCasting) return;
            }
            else if (!_p.InCombat && Environment.TickCount64 - _lastMinionTry > 8000)
            {
                if (pet is CommanderPet cmd && MinionCount(cmd) < cmd.SubPetCapacity
                    && UsableSpells().Any(x => x.spell.SpellType == eSpellType.SummonMinion && OffCooldown(x.spell) && Affordable(x.spell)))
                {
                    _lastMinionTry = Environment.TickCount64;
                    if (_steed != null) Dismount();
                    if (!Settled) { _lastMinionTry = 0; return; }
                    if (TrySummonMinion(cmd)) { State = "summoning minion"; return; }
                }
            }
            if (_p.IsCasting) { WhileCasting(); return; }

            // 1c. Assist: whatever the commander (or a subpet or groupmate) is fighting, we fight too, straight away:
            // no sitting down, no riding off to a quest while the pet is in a fight.
            var assist = AssistTarget(pet);
            // Not straight back into a fight we just ran from, and not while badly hurt (unless it's hitting us anyway).
            if (assist != null && assist.TargetObject != _p
                && (Environment.TickCount64 - _lastEscapeAt < 30000 || _p.HealthPercent < 50))
                assist = null;
            if (assist != null)
            {
                OverdueWave();
                if (_target != assist && (_target == null || !_target.IsAlive || !IsBeingFought(_target, pet)))
                {
                    if (_target != assist) LogEvent(_p.Name, $"Assisting the {(pet != null && pet.TargetObject == assist ? "commander" : "group")} on {assist.Name}.");
                    _target = assist;
                }
                if (_resting || _p.IsSitting) { _resting = false; if (_p.IsSitting) _p.Sit(false); }
                Fight(pet);
                return;
            }

            // 2. Rest.
            if (!_p.InCombat)
            {
                bool power = _p.MaxMana > 10;       // a Berserker has none to wait for
                bool low = _p.HealthPercent < 40 || power && _p.ManaPercent < 25 || (pet != null && pet.HealthPercent < 35);
                bool full = _p.HealthPercent >= 80 && (!power || _p.ManaPercent >= 75) && (pet == null || pet.HealthPercent >= 75);
                if (low) _resting = true;
                if (_resting && !full)
                {
                    if (_steed != null) Dismount();
                    _target = null;
                    if (!_p.IsSitting) _p.Sit(true);
                    State = "resting";
                    return;
                }
                if (_resting && full)
                {
                    _resting = false;
                    if (_p.IsSitting) _p.Sit(false);
                }
            }

            if (!_p.InCombat && UpgradeCommander(pet)) return;
            if (!_p.InCombat && KeepBuffs(pet)) { State = "buffing"; return; }

            // 3. Targets.
            if (_target != null && (!_target.IsAlive || _target.ObjectState != GameObject.eObjectState.Active || !_p.IsWithinRadius(_target, 4000)))
                _target = null;

            var attacker = FindAttacker(pet);
            if (attacker != null && attacker != _target) _target = attacker;

            // Named monsters (capitalized names, like Riv) that con blue to yellow and are close: take them on the way.
            if (_target == null && !WavesOn && !_p.InCombat && Environment.TickCount64 >= _escapeUntil && GroupTank() == null)
            {
                var named = FindNamedPrey();
                if (named != null) { _target = named; Say($"{named.Name} (named, level {named.Level}) is right here: taking it on."); }
            }

            if (_target == null && FollowBotLeader()) return;

            // Wave mode: stay at the camp, the monsters come to us.
            if (_target == null && WaveThink()) return;

            // Quests come before plain hunting.
            if (_target == null && !_p.InCombat && QuestThink() && _target == null)
                return;
            _goQuestId = 0;

            // The group's tank pulls (and in a dungeon he camps a room and lets the tank bring monsters to him).
            if (_target == null && TankPullThink()) return;

            if (_target == null && !_p.InCombat)
            {
                // Dungeon grind: no re-picking on level-up; he stays put until the place is all yellow.
                if (_groundLevel != 0 && _groundLevel != _p.Level && !Traveling && PickHuntingGround("New level")) return;
                _target = FindPrey();
                if (_target != null) { _noPreySince = 0; Say("Hunting " + _target.Name + " (level " + _target.Level + ")."); }
                else
                {
                    if (_noPreySince == 0) _noPreySince = Environment.TickCount64;
                    if (Environment.TickCount64 - _noPreySince > 45000 && !Traveling)
                    {
                        _noPreySince = Environment.TickCount64;
                        MarkGroundEmpty();
                        if (PickHuntingGround("Nothing worth hunting here")) return;
                    }
                }
            }

            if (_target != null) { Fight(pet); return; }

            // 4. Wander the hunting ground (mounted).
            if (_roadRide && !Traveling && Vector2.Distance(new(_anchor.X, _anchor.Y), new(_p.X, _p.Y)) > 4000) { _anchor = Pos(_p); _radius = 1800; }
            State = "looking for monsters";
            if (!Traveling && Environment.TickCount64 > _nextWanderAt)
            {
                _nextWanderAt = Environment.TickCount64 + 3000;
                var nav = PathfindingProvider.Instance;
                Vector3? point = null;
                if (_p.CurrentZone != null && nav.IsAvailable && nav.HasNavmesh(_p.CurrentZone))
                    point = nav.GetRandomPoint(_p.CurrentZone, _anchor, _radius, nav.DefaultFilters);
                if (point.HasValue) Travel(point.Value);
            }
        }

        private void Fight(GameLiving pet)
        {
            State = "fighting " + _target.Name;

            bool melee = MeleeClass();
            int reach = melee ? 125 : 1300;
            FightReport(melee);
            if (!_roadRide || _p.IsWithinRadius(_target, 1500)) KeepGroupFighting();
            if (_roadRide && !_p.IsWithinRadius(_target, reach) && (_steed != null || !_p.IsWithinRadius(_target, melee ? (_onFoot && _target.InCombat ? 1000 : 380) : 1600)))
            {
                // Close by, the tank brings him to us.
                if (_steed == null && !_target.InCombat && Members.Count > 1 && _p.IsWithinRadius(_target, 1500) && !_p.InCombat)
                {
                    if (_tankFor != _target) { _tankFor = _target; _tankSince = Environment.TickCount64; }
                    if (Environment.TickCount64 - _tankSince < 15000) { if (_guide != null || Traveling) { LetGuideGo(); _travelDest = null; } return; }
                }
                // Up to him on the horse, over the ground, and off it only when we are there.
                if (!_target.InCombat) _fightSince = Environment.TickCount64;
                if (!Traveling || Vector3.Distance(TripGoal, Pos(_target)) > Math.Max(120, _p.GetDistanceTo(_target) / 4))
                    if (!Travel(Pos(_target))) { if (_steed != null && _p.IsWithinRadius(_target, 500)) Dismount(); else _target = null; }
                return;
            }
            if (!_p.IsWithinRadius(_target, reach))
            {
                // Still far off and nobody fighting it yet: ride closer first.
                if (!_target.InCombat && !_p.InCombat && !_p.IsWithinRadius(_target, 1800))
                {
                    _fightSince = Environment.TickCount64;
                    if (!Traveling || Vector3.Distance(TripGoal, Pos(_target)) > 600)
                        if (!Travel(Pos(_target))) _target = null;   // no way there: pick another
                    return;
                }
                // Riding sends the helpers away, so with a group the tank brings it to us; otherwise step in on foot.
                if (_steed != null) { Dismount(); return; }
                if (!melee && GroupTank() != null && _target.InCombat && Environment.TickCount64 - _fightSince < 12000) return;
                StepTowards(_target, melee ? 80 : 900);
                return;
            }

            // Close enough: on foot (unless we're repositioning for a clear view).
            if (Traveling && Environment.TickCount64 < _losMoveUntil) return;
            if (_steed != null) Dismount();
            if (_p.TargetObject != _target)
            {
                _p.TargetObject = _target;
                _p.Out.SendChangeTarget(_target); // show it in your target window too
            }
            FaceTarget(_target);

            // Send the commander only when it isn't already busy with something else that's fighting us.
            if (pet != null && pet.IsAlive && pet.TargetObject != _target && _p.IsWithinRadius(_target, 2000)
                && !(pet.TargetObject is GameNPC busy && Hostile(busy) && busy.InCombat))
                _p.ControlledBrain?.Attack(_target);

            if (melee) Melee();
            if (melee && (_p.CharacterClass?.ClassType == eClassType.PureTank || _p.ManaPercent < 50)) return; // tanks don't cast; hybrids cast with power to spare
            if (_p.IsCasting || _p.ManaPercent < 5 || !_target.IsAlive || !Settled) return;

            // Blocked by a tree or a hill: step closer once, then try anyway (the map isn't always right).
            if (!HasClearView(_target) && _losFails < 2)
            {
                _losFails++;
                StepTowards(_target, 350);
                return;
            }

            RotationStep(pet);
        }

        private GameLiving _fightWith;
        private long _fightSince, _nextFightReport, _nextGroupOrder, _nextStep;

        /// <summary>Every 10 seconds of a fight, a line in the log with what it sees (to find out why a fight drags on).</summary>
        private void FightReport(bool melee)
        {
            long now = Environment.TickCount64;
            if (_fightWith != _target) { _fightWith = _target; _fightSince = now; _losFails = 0; _nextFightReport = now + 10000; _nextGroupOrder = now + 4000; }
            if (now < _nextFightReport) return;
            _nextFightReport = now + 10000;
            LogEvent(_p.Name, $"Fight: {_target.Name} {_target.HealthPercent}% at {_p.GetDistanceTo(_target)}, for {(now - _fightSince) / 1000}s; mana {_p.ManaPercent}%, melee {melee}, casting {_p.IsCasting}, moving {_p.IsMoving}, sitting {_p.IsSitting}, view {HasClearView(_target)}, spells {UsableSpells().Count}, next: {RotationStep(_p.ControlledBrain?.Body, dryRun: true) ?? "nothing"}, its target {_target.TargetObject?.Name ?? "-"}.");
        }

        /// <summary>Helpers that lost track of the fight (after a ride, say) are sent at the target again.</summary>
        private void KeepGroupFighting()
        {
            long now = Environment.TickCount64;
            if (now < _nextGroupOrder || BotLeads || Members.Count < 2) return;
            _nextGroupOrder = now + 6000;
            if (Members.OfType<GameBot>().Any(b => b.IsAlive && b.TargetObject == _target && (b.InCombat || b.IsAttacking))) return;
            PlayerLedPullCoordinator.Begin(_p, _target);
        }

        /// <summary>Moves on foot to within a distance of the target, on walkable ground, at most every 2 seconds.</summary>
        private void StepTowards(GameObject o, int within)
        {
            long now = Environment.TickCount64;
            if (Camping || now < _nextStep || _p.IsCasting) return;
            _nextStep = now + 2000;
            var me = Pos(_p); var to = Pos(o);
            float d = Vector3.Distance(me, to);
            if (d <= within) return;
            var spot = SafeDestination(Vector3.Lerp(to, me, within / d));
            if (!spot.HasValue) return;
            if (_p.IsSitting) _p.Sit(false);
            _p.MoveTo(_p.CurrentRegionID, (int)spot.Value.X, (int)spot.Value.Y, (int)spot.Value.Z, _p.GetHeading(o.X, o.Y));
            _footPos = Pos(_p);
            _settleUntil = now + 700;
        }

        private bool HasClearView(GameObject target)
        {
            var nav = PathfindingProvider.Instance;
            var zone = _p.CurrentZone;
            if (zone == null || !nav.IsAvailable || !nav.HasNavmesh(zone)) return true;
            var eye = Pos(_p) + new Vector3(0, 0, 80);
            var tgt = Pos(target) + new Vector3(0, 0, 60);
            return nav.HasLineOfSight(zone, eye, tgt, nav.DefaultFilters);
        }

        /// <summary>True for our own pets and subpets.</summary>
        private bool IsMine(GameObject o) =>
            o == _p || (o is GameNPC n && n.Brain is DOL.AI.Brain.IControlledBrain cb && cb.GetPlayerOwner() == _p);

        private bool IsFriend(GameObject o) =>
            IsMine(o) || (o is GamePlayer gp && _p.Group != null && _p.Group.IsInTheGroup(gp))
            || (o is GameNPC gn && gn.Brain is DOL.AI.Brain.IControlledBrain gcb && _p.Group != null && gcb.GetPlayerOwner() is GamePlayer owner && _p.Group.IsInTheGroup(owner))
            || (o is GameLiving gl && _p.Group != null && _p.Group.IsInTheGroup(gl));

        private bool Hostile(GameNPC npc) =>
            npc != null && npc.IsAlive && npc.ObjectState == GameObject.eObjectState.Active
            && (npc.Realm == eRealm.None || npc.Realm != _p.Realm && DOL.GS.ServerRules.HybridCoopRules.IsWarLocation(_p) && AutopilotFight.IsOn(_p))   // the enemy realms, in the frontiers
            && !IsMine(npc) && GameServer.ServerRules.IsAllowedToAttack(_p, npc, true);

        private bool IsBeingFought(GameLiving t, GameLiving pet) =>
            t != null && t.IsAlive && (t.TargetObject is GameObject o && IsFriend(o) || pet != null && pet.TargetObject == t);

        /// <summary>The monster to help with: the commander's target while it fights, else anything attacking us, our
        /// pets or our group.</summary>
        private GameNPC AssistTarget(GameLiving pet)
        {
            if (pet != null && pet.IsAlive && pet.TargetObject is GameNPC pt && Hostile(pt) && pet.IsWithinRadius(pt, 2500)
                && (pet.InCombat || pet.IsAttacking || pt.TargetObject is GameObject po && IsFriend(po)))
                return pt;
            GameNPC best = null;
            int bestDist = int.MaxValue;
            foreach (var npc in _p.GetNPCsInRadius(2000))
            {
                if (!Hostile(npc) || !npc.InCombat || npc.TargetObject is not GameObject victim || !IsFriend(victim)) continue;
                int d = _p.GetDistanceTo(npc);
                if (victim == _p) d -= 1000; // whatever is hitting us first
                if (d < bestDist) { bestDist = d; best = npc; }
            }
            return best;
        }

        private GameNPC FindAttacker(GameLiving pet)
        {
            foreach (var npc in _p.GetNPCsInRadius(1800))
            {
                if (npc == null || !npc.IsAlive || npc.Realm != eRealm.None) continue;
                if ((npc.TargetObject == _p || (pet != null && npc.TargetObject == pet)) && npc.InCombat
                    && GameServer.ServerRules.IsAllowedToAttack(_p, npc, true))
                    return npc;
            }
            return null;
        }

        /// <summary>Turns the character to face something, in the client too (it decides "facing" for casting and melee).</summary>
        private void FaceTarget(GameObject o)
        {
            if (o == null) return;
            ushort heading = _p.GetHeading(o.X, o.Y);
            int diff = Math.Abs(heading - _p.Heading) % 4096;
            if (diff > 2048) diff = 4096 - diff;
            if (diff < 60) return; // already facing it (about 5 degrees)
            _p.Heading = heading;
            _p.Out.SendPlayerJump(true);
            DOL.GS.PacketHandler.Client.v168.PlayerHeadingUpdateHandler.BroadcastHeading(_p.Client);
        }

        private GameNPC FindNamedPrey()
        {
            foreach (var npc in _p.GetNPCsInRadius(1500))
            {
                if (npc == null || !npc.IsAlive || npc.Realm != eRealm.None || npc.InCombat) continue;
                if (string.IsNullOrEmpty(npc.Name) || !char.IsUpper(npc.Name[0])) continue;   // named monsters are capitalized
                if (npc is GameSummonedPet || npc is GameTaxi || npc.ObjectState != GameObject.eObjectState.Active) continue;
                if (!GameServer.ServerRules.IsAllowedToAttack(_p, npc, true)) continue;
                int con = _p.GetConLevel(npc);
                if (!MobFits(npc, con)) continue;
                return npc;
            }
            return null;
        }

        private GameNPC FindPrey()
        {
            GameNPC best = null;
            int bestDist = int.MaxValue;
            foreach (var npc in _p.GetNPCsInRadius(2500))
            {
                if (npc == null || !npc.IsAlive || npc.Realm != eRealm.None) continue;
                if (npc.ObjectState != GameObject.eObjectState.Active) continue;
                if (npc.InCombat) continue;
                if (npc is GameSummonedPet || npc is GameTaxi) continue;
                if (!GameServer.ServerRules.IsAllowedToAttack(_p, npc, true)) continue;
                int con = _p.GetConLevel(npc);                    // -3 grey ... 0 yellow ... +3 purple
                if (!MobFits(npc, con)) continue;
                if (Vector3.Distance(Pos(npc), _anchor) > _radius + 500) continue;
                if (Math.Abs(npc.Z - _p.Z) > 1500 || (npc.Flags & GameNPC.eFlags.PEACE) != 0) continue; // flying out of reach / peaceful
                int d = _p.GetDistanceTo(npc);
                if (d < bestDist) { bestDist = d; best = npc; }
            }
            return best;
        }

        // ---------------- spells ----------------

        private List<(Spell spell, SpellLine line)> UsableSpells()
        {
            // The game rebuilds one shared list for this. Fight mode and the raider asking at the same moment broke it ("Collection was
            // modified", 12/25 06:11), so it is read by one at a time and kept for a second. Nobody changes the list they get.
            lock (SpellGate)
            {
                long now = Environment.TickCount64;
                if (SpellsOf.TryGetValue(_p, out var kept) && now - kept.at < 1000) return kept.list;
                var list = new List<(Spell, SpellLine)>();
                foreach (var (line, skills) in _p.GetAllUsableListSpells(true))
                    foreach (var s in skills)
                        if (s is Spell sp) list.Add((sp, line));
                // Heretics, Paladins, Friars and other hybrids have no spell book: their spells are among the skills, beside the styles.
                foreach (var (skill, from) in _p.GetAllUsableSkills())
                    if (skill is Spell own && from is SpellLine ownLine && !list.Any(x => x.Item1.ID == own.ID)) list.Add((own, ownLine));
                SpellsOf.AddOrUpdate(_p, new KeptSpells { at = now, list = list });
                return list;
            }
        }
        private sealed class KeptSpells { public long at; public List<(Spell, SpellLine)> list; }
        private static readonly object SpellGate = new();
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<GamePlayer, KeptSpells> SpellsOf = new();

        private int PowerCost(Spell s) => s.Power < 0 ? _p.MaxMana * -s.Power / 100 : s.Power;
        private bool OffCooldown(Spell s) => _p.GetSkillDisabledDuration(s) <= 0;
        private bool Affordable(Spell s) => _p.Mana >= PowerCost(s);

        private static int MinionCount(CommanderPet c) =>
            c.ControlledNpcList?.Count(x => x != null && x.Body != null && x.Body.IsAlive) ?? 0;

        private bool TrySummonCommander(out string why)
        {
            why = null;
            // Pets can't be summoned in the capital cities ("You can't do that here!"): wait until outside.
            if (_p.CurrentRegion != null && _p.CurrentRegion.IsCapitalCity) return false;
            var all = UsableSpells().Where(x => IsPetSpell(x.spell)).OrderByDescending(x => x.spell.Level).ToList();
            if (all.Count == 0) { why = null; return false; } // this class has no permanent pet
            var best = all.FirstOrDefault(x => OffCooldown(x.spell) && Affordable(x.spell));
            if (best.spell == null) { why = "not enough power or on cooldown, waiting."; return false; }
            if (_p.IsSitting) _p.Sit(false);
            _p.TargetObject = _p;
            if (!_p.CastSpell(best.spell, best.line)) { why = "the cast was refused (" + best.spell.Name + ")."; return false; }
            _commanderSpellLevel = best.spell.Level;
            _commanderBody = null; // set once it appears
            Say("Summoning " + best.spell.Name + ".");
            return true;
        }

        /// <summary>A spell that summons a lasting pet (Bonedancer commander, Spiritmaster, Druid, Necromancer, Hunter...).</summary>
        private static bool IsPetSpell(Spell s)
        {
            string n = s.SpellType.ToString();
            if (!n.StartsWith("Summon") || s.Target != eSpellTarget.SELF) return false;
            foreach (var no in new[] { "Minion", "Theurgist", "Animist", "Novelty", "Merchant", "Vault", "Siege", "Mount", "Horse", "Banner", "Item", "Jeweler", "Tutorial" })
                if (n.Contains(no)) return false;
            return s.Duration == 0 || s.Duration >= 600;
        }

        private bool TrySummonMinion(CommanderPet commander)
        {
            var spells = UsableSpells().Where(x => x.spell.SpellType == eSpellType.SummonMinion && OffCooldown(x.spell) && Affordable(x.spell))
                                       .OrderByDescending(x => x.spell.Level).ToList();
            if (spells.Count == 0) return false;
            var pick = spells[(int)(Environment.TickCount64 / 8000 % spells.Count)];
            if (_p.IsSitting) _p.Sit(false);
            _p.TargetObject = commander;
            return _p.CastSpell(pick.spell, pick.line);
        }

        private (Spell spell, SpellLine line) PickDamageSpell()
        {
            bool dotOn = _target.effectListComponent.ContainsEffectForEffectType(eEffect.DamageOverTime);
            int dist = _p.GetDistanceTo(_target);
            return UsableSpells()
                .Where(x => x.spell.Target == eSpellTarget.ENEMY && OffCooldown(x.spell) && Affordable(x.spell)
                            && (x.spell.SpellType == eSpellType.Lifedrain || x.spell.SpellType == eSpellType.DirectDamage
                                || x.spell.SpellType == eSpellType.Bolt
                                || (x.spell.SpellType == eSpellType.DamageOverTime && !dotOn))
                            && (x.spell.Range == 0 || x.spell.Range >= dist))
                .OrderByDescending(x => x.spell.SpellType == eSpellType.DamageOverTime)          // open with the DoT
                .ThenByDescending(x => x.spell.SpellType == eSpellType.Lifedrain && _p.HealthPercent < 70)
                .ThenByDescending(x => x.spell.Level)
                .FirstOrDefault();
        }

        public void Debug()
        {
            var spells = UsableSpells();
            Say($"Level {_p.Level} {_p.CharacterClass?.Name}, mana {_p.Mana}/{_p.MaxMana}, pet: {(_p.ControlledBrain?.Body?.Name ?? "none")}.");
            Say($"I can see {spells.Count} usable spells.");
            foreach (var (s, l) in spells.Where(x => x.spell.SpellType is eSpellType.SummonCommander or eSpellType.SummonMinion
                                                     or eSpellType.DirectDamage or eSpellType.Lifedrain or eSpellType.DamageOverTime))
                Say($" - {s.Name} [{s.SpellType}] line {l.Name}, lvl {s.Level}, cost {PowerCost(s)}, cooldown {_p.GetSkillDisabledDuration(s) / 1000}s");
            if (_p.ControlledBrain == null)
            {
                bool ok = TrySummonCommander(out string why);
                Say(ok ? "Test summon: started casting." : "Test summon failed: " + why);
            }
        }
    }

    public static class AutopilotRegistry
    {
        public static readonly ConcurrentDictionary<string, AutopilotSession> Sessions = new();

        public static AutopilotSession For(GamePlayer p) =>
            Sessions.AddOrUpdate(p.InternalID, _ => new AutopilotSession(p),
                (_, old) => old.Running && old.Player == p ? old : Replace(old, p));

        private static AutopilotSession Replace(AutopilotSession old, GamePlayer p)
        {
            if (old.Running) old.Stop(null); // bound to the character object from before a relog
            return new AutopilotSession(p);
        }
    }
}

namespace DOL.GS.Commands
{
    using DOL.GS.Autopilot;

    public class AutopilotCommandHandler : AbstractCommandHandler, ICommandHandler
    {
        public void OnCommand(GameClient client, string[] args)
        {
            var p = client?.Player;
            if (p == null) return;
            string sub = args.Length > 1 ? args[1].ToLowerInvariant() : "status";
            string val = args.Length > 2 ? args[2].ToLowerInvariant() : null;
            AutopilotRegistry.Sessions.TryGetValue(p.InternalID, out var current);
            void Tell(string m) => DisplayMessage(client, "[Autopilot] " + m);
            switch (sub)
            {
                case "on":
                {
                    current?.Stop(null);
                    AutopilotFight.Stop(p);
                    int radius = int.TryParse(val, out var r) ? Math.Clamp(r, 500, 8000) : 2500;
                    if (PlayerSpeed.Get(p) == null) PlayerSpeed.Set(p, PlayerSpeed.DefaultRun, PlayerSpeed.DefaultSwim);
                    AutopilotRegistry.For(p).Start(radius, false);
                    Tell($"On. Hunting within {radius} of here with a group of {AutopilotSession.GroupTarget}. /autopilot off to stop.");
                    break;
                }
                case "walktest":
                    current?.Stop(null);
                    AutopilotRegistry.For(p).Start(2500, true);
                    Tell("Walk test: hands off the keys and watch the ride.");
                    break;
                case "fight":
                    if (current != null && current.Running) current.Stop("fight mode takes over.");
                    AutopilotFight.Command(p, val, args.Length > 3 ? args[3].ToLowerInvariant() : null);
                    break;
                case "rvr":
                    if (current != null && current.Running) current.Stop("going to war.");
                    AutopilotRaider.Command(p, val is null or "" or "on" or "keeps" ? "rvr" : val is "hunt" or "all" or "size" ? "rvr-" + val : val is "off" or "skip" or "status" ? val : "help", args.Length > 3 ? args[3].ToLowerInvariant() : null);
                    break;
                case "quester":
                    if (val == "on" && AutopilotRaider.IsOn(p)) AutopilotRaider.Command(p, "off", null);
                    Tell(AutopilotQuester.Command(p, val));
                    break;
                case "skald":
                    if (val is "on" or "off") AutopilotSession.FollowSkald = val == "on";
                    Tell(current?.SkaldNow() ?? "Turn the autopilot on first.");
                    break;
                case "trolls":
                    Tell(AutopilotSession.Trolls(p, val));
                    break;
                case "recruit":
                    Tell(AutopilotRecruit.Command(p, val));
                    break;
                case "raider":
                    if (current != null && current.Running) current.Stop("the raider takes over.");
                    AutopilotRaider.Command(p, val, args.Length > 3 ? args[3].ToLowerInvariant() : null);
                    break;
                case "toon":
                case "toons":
                    AutopilotToons.Command(p, val);
                    break;
                case "tc":
                    if (current != null && current.Running) current.Stop("you are off to the exchange.");
                    AutopilotExchange.Command(p, val);
                    break;
                case "regen":
                    AutopilotRegen.Command(p, val, args.Length > 3 ? args[3].ToLowerInvariant() : null);
                    break;
                case "boss":
                    if (current != null && current.Running) current.Stop("you lead from here.");
                    AutopilotRaid.GoToBoss(p, string.Join(" ", args.Skip(2)));
                    break;
                case "raid":
                    if (current != null && current.Running) current.Stop("the raid is yours to lead.");
                    AutopilotRaid.Command(p, val);
                    break;
                case "off":
                    AutopilotQuester.Off(p);
                    if (AutopilotRaider.IsOn(p)) { AutopilotRaider.Command(p, "off", null); break; }
                    if (current != null && current.Running) current.Stop("as you asked.");
                    else Tell("It's not running.");
                    break;
                case "group":
                    if (int.TryParse(val, out int g)) AutopilotSession.GroupTarget = Math.Clamp(g, 1, 8);
                    Tell($"Group size: {AutopilotSession.GroupTarget} (counting you; 1 = no helpers). /autopilot group <1-8>");
                    break;
                case "speed":
                case "runspeed":
                case "swim":
                {
                    var now = PlayerSpeed.Get(p) ?? ((short)GamePlayer.PLAYER_BASE_SPEED, 0);
                    if (val == "off") { PlayerSpeed.Off(p); Tell("Speed back to normal."); break; }
                    if (int.TryParse(val, out int sp)) PlayerSpeed.Set(p, sub == "swim" ? now.Item1 : sp, sub == "swim" ? sp : now.Item2 > 0 ? now.Item2 : PlayerSpeed.DefaultSwim);
                    now = PlayerSpeed.Get(p) ?? now;
                    Tell($"Run speed {now.Item1} (normal {GamePlayer.PLAYER_BASE_SPEED}), swimming +{now.Item2}%. /autopilot speed <191-600>, /autopilot swim <0-200>, /autopilot speed off");
                    break;
                }
                case "horse":
                    if (val is "on" or "off") AutopilotSession.HorseOn = val == "on";
                    Tell("Horse: " + (AutopilotSession.HorseOn ? "on" : "off") + ". /autopilot horse on|off");
                    break;
                case "gt":
                    if (int.TryParse(val, out int gd)) AutopilotSession.GroundTargetDistance = Math.Clamp(gd, 50, 900);
                    (current ?? AutopilotRegistry.For(p)).SetCampGroundTarget();
                    Tell($"Ground target set {AutopilotSession.GroundTargetDistance} in front of you. Mushrooms go there.");
                    break;
                case "sell":
                    if (val is "on" or "off") AutopilotSession.SellOn = val == "on";
                    if (val == "now") AutopilotRegistry.For(p).SellNow();
                    else Tell($"Auto-sell is {(AutopilotSession.SellOn ? "on" : "off")}. {AutopilotRegistry.For(p).DescribeSales()} /autopilot sell on|off|now");
                    break;
                case "crews":
                    if (val is "on" or "off") AutopilotSession.CrewsWanted = val == "on" ? 2 : 0;
                    else if (int.TryParse(val, out int crews)) AutopilotSession.CrewsWanted = Math.Clamp(crews, 0, 3);
                    Tell($"Other guild groups: {AutopilotRegistry.For(p).DescribeCrews()}. /autopilot crews on|off|<1-3>");
                    break;
                case "cycle":
                    if (val is "on" or "off") AutopilotSession.CycleOn = val == "on";
                    else if (int.TryParse(val, out int seats)) { AutopilotSession.CycleSeats = Math.Clamp(seats, 1, 5); AutopilotSession.CycleOn = true; }
                    Tell($"Guild members cycling through the group: {(AutopilotSession.CycleOn ? $"on, {AutopilotSession.CycleSeats} at a time" : "off")}. /autopilot cycle on|off|<1-5>");
                    break;
                case "gear":
                    if (val is "on" or "off") { AutopilotSession.GearEnabled = val == "on"; Tell($"Wearing better gear from the bags: {val}."); }
                    else AutopilotRegistry.For(p).GearNow();
                    break;
                case "bars":
                    if (val is "on" or "off") AutopilotBars.Enabled = val == "on";
                    Tell($"Hotbar upkeep {(AutopilotBars.Enabled ? "on" : "off")}; shows at your next login. Best spells now: {AutopilotBars.Describe(p)}");
                    break;
                case "shrooms":
                    if (int.TryParse(val, out int sh)) AutopilotSession.ShroomsWanted = Math.Clamp(sh, 0, 10);
                    Tell($"Keeping {AutopilotSession.ShroomsWanted} mushrooms out at the ground target. /autopilot shrooms <0-10>");
                    break;
                case "waves":
                case "wave":
                    if (val is "on" or "off") { AutopilotSession.WavesOn = val == "on"; if (val == "off") current?.EndWaves(); else current?.NewCamp(); }
                    else if (val == "here") current?.NewCamp();
                    else if (val == "home") { AutopilotSession.WavesOn = true; Tell(current?.GoHome() ?? "Turn the autopilot on first: /autopilot on"); break; }
                    else if (val == "size") AutopilotSession.WaveSizeWanted = args.Length > 3 && int.TryParse(args[3], out int ws) ? Math.Clamp(ws, 0, 8) : 0;
                    Tell($"Waves {(AutopilotSession.WavesOn ? "on" : "off")}, size {(AutopilotSession.WaveSizeWanted == 0 ? "auto" : AutopilotSession.WaveSizeWanted.ToString())}. /autopilot waves on|off|here, /autopilot waves size <1-8 or auto>");
                    break;
                case "quests":
                    if (val is "on" or "off") { AutopilotSession.QuestsEnabled = val == "on"; Tell("Questing " + val + "."); }
                    else (current ?? AutopilotRegistry.For(p)).QuestReport();
                    break;
                case "waypoints":
                    if (val is "on" or "off")
                    {
                        QuestWaypoints.Enabled = val == "on";
                        if (!QuestWaypoints.Enabled) QuestWaypoints.ClearAll(p);
                    }
                    Tell("Quest markers on the map: " + (QuestWaypoints.Enabled ? "on" : "off") + ". /autopilot waypoints on|off");
                    break;
                case "train":
                    AutopilotTraining.TrainNow(p, quiet: false);
                    break;
                case "autotrain":
                    if (val is "on" or "off") AutopilotTraining.Enabled = val == "on";
                    Tell("Training by itself: " + (AutopilotTraining.Enabled ? "on" : "off") + ". Plan: " + AutopilotTraining.Describe(p));
                    break;
                case "spec":
                    if (args.Length > 2) AutopilotTraining.SetPlan(p, string.Join(" ", args.Skip(2)).Split(','));
                    Tell(AutopilotTraining.Describe(p));
                    break;
                case "rotation":
                    (current ?? AutopilotRegistry.For(p)).RotationReport();
                    break;
                case "debug":
                    (current ?? AutopilotRegistry.For(p)).Debug();
                    break;
                default:
                    Tell(current != null && current.Running ? "On: " + current.State + "." : "Off. /autopilot on to start.");
                    Tell("Commands: on [radius], off, status, group <1-8>, waves on|off|here|size <n>, speed <191-600>, swim <0-200>, quests on|off, train, autotrain on|off, spec, rotation, debug, version");
                    break;
            }
        }
    }
}
