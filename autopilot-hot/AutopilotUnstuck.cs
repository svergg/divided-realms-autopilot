// Stuck watchdog: when the autopilot keeps trying to go somewhere but the character hardly moves (fell into a
// ravine, wedged against a rock, off the navmesh), it gets out by itself, step by step:
//   1. ride to the nearest walkable spot and on to a random point 1500 away;
//   2. still stuck: hop straight onto the nearest walkable ground (navmesh), like the game's /stuck;
//   3. still stuck: go back to the bind point.
using System;
using System.Numerics;

namespace DOL.GS.Autopilot
{
    public sealed partial class AutopilotSession
    {
        private long _lastWantMove;               // last time we asked to go somewhere
        private Vector3 _stuckAnchor;
        private long _stuckAnchorAt;
        private int _stuckLevel;
        private long _stuckLevelAt;
        private const long StuckWindowMs = 40000;

        private void NoteWantMove() => _lastWantMove = Environment.TickCount64;

        /// <summary>Called every tick. True when it acted (the tick should end).</summary>
        private bool UnstuckWatch()
        {
            long now = Environment.TickCount64;
            var here = Pos(_p);
            bool wantsToMove = now - _lastWantMove < 5000;
            if (!wantsToMove || _p.InCombat && _target != null && _p.IsWithinRadius(_target, CastRange) || _resting)
            {
                _stuckAnchor = here; _stuckAnchorAt = now;
                if (now - _stuckLevelAt > 3 * 60000) _stuckLevel = 0;
                return false;
            }
            if (_stuckAnchorAt == 0 || Vector2.Distance(new Vector2(here.X, here.Y), new Vector2(_stuckAnchor.X, _stuckAnchor.Y)) > 250)
            {
                _stuckAnchor = here; _stuckAnchorAt = now;
                if (now - _stuckLevelAt > 3 * 60000) _stuckLevel = 0;
                return false;
            }
            if (now - _stuckAnchorAt < StuckWindowMs) return false;

            // Stuck: hardly moved for 40 s while trying to travel.
            _stuckAnchorAt = now;
            _stuckLevelAt = now;
            _stuckLevel++;
            _target = null;
            _travelDest = null;
            var nav = PathfindingProvider.Instance;
            var zone = _p.CurrentZone;
            bool hasNav = zone != null && nav.IsAvailable && nav.HasNavmesh(zone);
            LogEvent(_p.Name, $"Stuck at ({_p.X},{_p.Y},{_p.Z}) for {StuckWindowMs / 1000}s; unstuck step {_stuckLevel}.");

            if (_stuckLevel == 1 && hasNav)
            {
                var near = nav.GetClosestPoint(zone, here, 400, 400, 600, nav.DefaultFilters);
                var away = nav.GetRandomPoint(zone, near ?? here, 1500, nav.DefaultFilters);
                Say("I seem to be stuck; trying to ride out.");
                if (away.HasValue && Travel(away.Value)) return true;
                _stuckLevel = 2;
            }
            if (_stuckLevel == 2 && hasNav)
            {
                var ground = (_roadRide ? nav.GetClosestPoint(zone, here, 300, 300, 300, nav.DefaultFilters) : nav.GetClosestPoint(zone, here, 2000, 2000, 3000, nav.DefaultFilters))
                             ?? (_roadRide ? null : nav.GetRandomPoint(zone, _anchor, 1500, nav.DefaultFilters));
                if (ground.HasValue)
                {
                    CleanupSteed();
                    Say("Still stuck: hopping onto solid ground nearby.");
                    _p.MoveTo(_p.CurrentRegionID, (int)ground.Value.X, (int)ground.Value.Y, (int)ground.Value.Z + 20, _p.Heading);
                    _settleUntil = now + 3000;
                    return true;
                }
                _stuckLevel = 3;
            }
            // Last resort: give up on whatever we were trying to reach and hunt right here instead (no teleporting
            // back to the bind point: that just started the same trip over).
            CleanupSteed();
            if (_goQuestId != 0) Skip(_goQuestId, 3600, "Kept getting stuck on the way; skipping that quest for an hour.");
            _offer = null;
            MarkGroundEmpty();
            _anchor = Pos(_p);
            _stuckLevel = 0;
            Say("Couldn't get through; giving up on that trip and hunting around here instead.");
            return true;
        }
    }
}
