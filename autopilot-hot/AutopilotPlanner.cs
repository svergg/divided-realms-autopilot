// Living Server Autopilot - planning helpers:
//  * hunting grounds by level: when there is nothing worth hunting where it is (or after a level-up), it rides to
//    the nearest place in the region with plenty of monsters that con blue to yellow;
//  * status file: logs/autopilot-status.txt (what it is doing, every 30 seconds) and logs/autopilot-events.log
//    (everything it says), so its progress can be checked without the game.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using DOL.Database;

namespace DOL.GS.Autopilot
{
    public sealed partial class AutopilotSession
    {
        private static readonly object LogLock = new();
        private static string LogDir => Path.Combine(AppContext.BaseDirectory, "logs");
        private long _nextStatusWrite;
        private int _groundLevel;
        private long _noPreySince;

        internal static void LogEvent(string who, string msg)
        {
            try
            {
                lock (LogLock)
                {
                    Directory.CreateDirectory(LogDir);
                    File.AppendAllText(Path.Combine(LogDir, "autopilot-events.log"), $"{DateTime.Now:MM/dd HH:mm:ss} | {who} | {msg}{Environment.NewLine}");
                }
            }
            catch { }
        }

        private void WriteStatus()
        {
            if (Environment.TickCount64 < _nextStatusWrite) return;
            _nextStatusWrite = Environment.TickCount64 + 30000;
            try
            {
                var lines = new List<string>
                {
                    $"time: {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
                    $"player: {_p.Name} level {_p.Level} ({_p.Experience} xp) hp {_p.HealthPercent}% mana {_p.ManaPercent}%",
                    $"where: region {_p.CurrentRegionID} {_p.CurrentZone?.Description} ({_p.X},{_p.Y})",
                    $"state: {State}",
                    $"target: {_target?.Name ?? "-"} (lvl {_target?.Level})",
                    $"pet: {_p.ControlledBrain?.Body?.Name ?? "none"}",
                    $"group: {string.Join(", ", (_p.Group?.GetMembersInTheGroup() ?? new List<GameLiving>()).Select(m => m.Name + (m.IsAlive ? "" : " (dead)")))}",
                    $"money: {_p.GetCurrentMoney()} copper",
                    $"hunting ground: {_anchor} radius {_radius}",
                    "quests:",
                };
                foreach (var q in _p.GetActiveDataQuests())
                    lines.Add($"  - {q.Name}: step {q.Step} {q.StepType} {q.TargetName}{(Skipped(q.ID) ? " [skipped for now]" : "")}");
                lock (LogLock)
                {
                    Directory.CreateDirectory(LogDir);
                    File.WriteAllLines(Path.Combine(LogDir, "autopilot-status.txt"), lines);
                }
            }
            catch { }
        }

        /// <summary>Moves the hunting ground to a busy spot of blue-to-yellow monsters nearby. True if it moved.</summary>
        /// <summary>
        /// Picks where to hunt from the monsters that are alive in the world right now (not the spawn database):
        /// the densest pack of monsters he can fight (blue to yellow, or green if nothing else), weighed against
        /// how far it is. The spot is a real monster's position snapped to walkable ground inside the map.
        /// </summary>
        private bool PickHuntingGround(string why)
        {
            try
            {
                var region = _p.CurrentRegion;
                if (region == null) return false;
                var me = Pos(_p);
                var live = new List<GameNPC>();
                foreach (var o in region.Objects)
                {
                    if (o is not GameNPC n || !n.IsAlive || n.ObjectState != GameObject.eObjectState.Active || n.Realm != eRealm.None) continue;
                    if (n is GameSummonedPet || n is GameTaxi || n.Brain is DOL.AI.Brain.IControlledBrain) continue;
                    if ((n.Flags & GameNPC.eFlags.PEACE) != 0 || !GameServer.ServerRules.IsAllowedToAttack(_p, n, true)) continue;
                    int con = _p.GetConLevel(n);
                    if (!MobFits(n, con)) continue;
                    if (Math.Abs(n.Z - _p.Z) > 1500) continue;                   // flying / far underground
                    if (region.GetZone(n.X, n.Y) == null) continue;
                    live.Add(n);
                }
                if (live.Count == 0) { LogEvent(_p.Name, "No monsters of my level alive in this region."); return false; }
                // Hunt in the zone he's in when it has enough; other zones mean a hop and losing the pets.
                var myZone = _p.CurrentZone;
                var local = live.Where(n => n.CurrentZone == myZone).ToList();
                if (local.Count >= 3) live = local;

                // Score each monster by how many huntable ones are around it (prefer blue/yellow), minus travel.
                GameNPC best = null; double bestScore = double.MinValue; int bestCount = 0;
                foreach (var c in live)
                {
                    int count = 0; double worth = 0;
                    foreach (var o in live)
                    {
                        if (!c.IsWithinRadius(o, 1500)) continue;
                        count++;
                        worth += ConFits(_p.GetConLevel(o)) ? 1.0 : 0.5;
                    }
                    if (count < 3) continue;
                    double dist = Vector3.Distance(Pos(c), me);
                    double score = worth * 1000 - dist / 4;
                    if (Vector3.Distance(Pos(c), _lastEmptyGround) < 1500 && Environment.TickCount64 - _lastEmptyAt < 15 * 60000) score -= 100000;
                    if (score > bestScore) { bestScore = score; best = c; bestCount = count; }
                }
                if (best == null) { LogEvent(_p.Name, "No pack of 3+ huntable monsters in this region."); return false; }

                var spot = SafeDestination(Pos(best));
                if (!spot.HasValue) return false;
                _anchor = spot.Value;
                _radius = 1800;
                _groundLevel = _p.Level;
                Say($"{why}: heading to the {best.Name}s ({bestCount} alive there).");
                Travel(spot.Value);
                return true;
            }
            catch (Exception e)
            {
                LogEvent(_p.Name, "PickHuntingGround failed: " + e.Message);
                return false;
            }
        }

        private Vector3 _lastEmptyGround;
        private long _lastEmptyAt;

        /// <summary>Remembers a hunting ground that turned out empty, so the next pick goes somewhere else.</summary>
        private void MarkGroundEmpty() { _lastEmptyGround = _anchor; _lastEmptyAt = Environment.TickCount64; }

        /// <summary>
        /// A ride destination that is safe: inside a zone of this region (never past the map edge, where the server
        /// logs the character out) and on walkable ground (navmesh). Null when there is no such spot nearby.
        /// </summary>
        private Vector3? SafeDestination(Vector3 dest)
        {
            var region = _p.CurrentRegion;
            if (region == null) return null;
            var zone = region.GetZone((int)dest.X, (int)dest.Y);
            if (zone == null) return null;
            var nav = PathfindingProvider.Instance;
            if (nav.IsAvailable && nav.HasNavmesh(zone))
            {
                var p = nav.GetClosestPoint(zone, dest, 600, 600, 1000, nav.DefaultFilters);
                if (!p.HasValue) return null;
                if (region.GetZone((int)p.Value.X, (int)p.Value.Y) == null) return null;
                return p;
            }
            return dest;
        }
    }
}
