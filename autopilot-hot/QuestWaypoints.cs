// Living Server Autopilot - quest waypoints on the map.
// Every quest in your journal gets a red marker on the map (the same marker the classic quests use)
// pointing at where its current step happens: the monster to kill, the NPC to talk to or to hand
// something to. Steps that already have a classic quest marker keep that one. Works with the autopilot
// on or off. /autopilot waypoints on|off.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using DOL.Events;
using DOL.GS.Quests;

namespace DOL.GS.Autopilot
{
    public static class QuestWaypoints
    {
        public static bool Enabled = true;
        private const uint BaseId = 0xFFFD1000;
        private const int Slots = 25;
        private const int IntervalMs = 3000;

        private static readonly ConcurrentDictionary<GamePlayer, Dictionary<uint, (ushort R, int X, int Y)>> Shown = new();

        public static void OnScriptLoaded(DOLEvent e, object sender, EventArgs args)
        {
            GameEventMgr.AddHandler(GamePlayerEvent.GameEntered, new DOLEventHandler(OnEntered));
            // Players already in the world when the scripts load.
            foreach (var client in ClientService.Instance.GetClients())
                if (client?.Player != null) Start(client.Player);
        }

        public static void OnScriptUnloaded(DOLEvent e, object sender, EventArgs args) =>
            GameEventMgr.RemoveHandler(GamePlayerEvent.GameEntered, new DOLEventHandler(OnEntered));

        private static void OnEntered(DOLEvent e, object sender, EventArgs args)
        {
            if (sender is GamePlayer p) Start(p);
        }

        private static readonly ConcurrentDictionary<GamePlayer, ECSGameTimer> Timers = new();

        public static void Start(GamePlayer p)
        {
            if (Timers.TryRemove(p, out var old)) old.Stop();
            Shown[p] = new Dictionary<uint, (ushort, int, int)>();
            Timers[p] = new ECSGameTimer(p, t => Tick(p), IntervalMs);
        }

        public static void StopAll()
        {
            foreach (var (p, t) in Timers) { t.Stop(); try { ClearAll(p); } catch { } }
            Timers.Clear();
            Shown.Clear();
        }

        public static void ClearAll(GamePlayer p)
        {
            if (!Shown.TryGetValue(p, out var map)) return;
            foreach (var id in map.Keys.ToList()) p.Out?.SendMinotaurRelicMapRemove(id);
            map.Clear();
        }

        private static int Tick(GamePlayer p)
        {
            try
            {
                if (p.ObjectState != GameObject.eObjectState.Active || p.Client == null)
                {
                    Shown.TryRemove(p, out _);
                    return 0;
                }
                if (!Shown.TryGetValue(p, out var map)) return 0;
                if (!Enabled) { ClearAll(p); return IntervalMs; }

                var wanted = new Dictionary<uint, (ushort, int, int)>();
                int slot = 0;
                foreach (var q in p.GetActiveDataQuests().OrderBy(q => q.ID))
                {
                    if (slot >= Slots) break;
                    uint id = BaseId + (uint)slot++;
                    // A classic marker for this step is already on the map.
                    if (ClassicQuests.MarkerFor(q.ID, q.Step) != null) continue;
                    var point = WhereIsStep(p, q);
                    if (point.HasValue) wanted[id] = point.Value;
                }

                foreach (var old in map.Keys.ToList())
                    if (!wanted.ContainsKey(old)) { p.Out.SendMinotaurRelicMapRemove(old); map.Remove(old); }

                foreach (var (id, pt) in wanted)
                {
                    if (map.TryGetValue(id, out var cur) && cur.R == pt.Item1 &&
                        Math.Abs(cur.X - pt.Item2) < 150 && Math.Abs(cur.Y - pt.Item3) < 150)
                        continue;
                    p.Out.SendMinotaurRelicMapUpdate(id, pt.Item1, pt.Item2, pt.Item3, 0);
                    map[id] = pt;
                }
            }
            catch
            {
                // Never let the map markers disturb play.
            }
            return IntervalMs;
        }

        private static (ushort, int, int)? WhereIsStep(GamePlayer p, DataQuest q)
        {
            string name = q.TargetName;
            if (string.IsNullOrWhiteSpace(name)) return null;
            ushort region = q.TargetRegion != 0 ? q.TargetRegion : p.CurrentRegionID;
            bool hostile = q.StepType is DataQuest.eStepType.Kill or DataQuest.eStepType.KillFinish;

            IEnumerable<GameNPC> found =
                WorldMgr.GetNPCsByNameFromRegion(name, region, hostile ? eRealm.None : p.Realm) ?? Array.Empty<GameNPC>();
            if (!found.Any())
                found = WorldMgr.GetNPCsByNameFromRegion(name, region, hostile ? p.Realm : eRealm.None) ?? Array.Empty<GameNPC>();
            var list = found.Where(n => n != null && n.ObjectState == GameObject.eObjectState.Active).ToList();
            if (list.Count == 0) return null;

            // Nearest living one; for monsters that are all dead, the nearest spawn point.
            var alive = list.Where(n => n.IsAlive).ToList();
            if (alive.Count > 0)
            {
                var n = region == p.CurrentRegionID ? alive.OrderBy(a => p.GetDistanceTo(a)).First() : alive[0];
                return (region, n.X, n.Y);
            }
            var sp = list[0].SpawnPoint;
            return sp != null ? (region, sp.X, sp.Y) : null;
        }
    }
}
