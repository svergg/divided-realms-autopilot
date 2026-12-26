using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;

namespace DOL.GS.Autopilot
{
    /// <summary>
    /// Owner, 12/25: "lets really work on the pathing and nail it this time". The game's path search only looks a short way ahead; on a long
    /// trip it ended at a river bank and the trip went by water. bars\roads-(region).txt is a net of points on dry, walkable ground, made
    /// from the same walk maps, where every link between two neighbours was tried out. The trip is planned on that net, over the borders of
    /// the zones too, and the game's own search then only has to find the way from one point to the next.
    /// </summary>
    public sealed partial class AutopilotSession
    {
        private sealed class RoadNet
        {
            public Vector3[] At; public int[] ZoneId; public (int to, float len)[][] Links;
            public Dictionary<(int, int), List<int>> Cells = new();
            public const float Cell = 1500;
        }
        private static readonly Dictionary<int, RoadNet> Roads = new();

        private static RoadNet RoadsOf(int region)
        {
            lock (Roads)
            {
                if (Roads.TryGetValue(region, out var had)) return had;
                RoadNet net = null;
                string file = Path.Combine(AppContext.BaseDirectory, "autopilot-hot", "bars", $"roads-{region}.txt");
                try
                {
                    if (File.Exists(file))
                    {
                        var at = new List<Vector3>(); var zone = new List<int>(); var links = new List<List<(int, float)>>();
                        foreach (var line in File.ReadLines(file))
                        {
                            var p = line.Split(' ');
                            if (p[0] == "N") { zone.Add(int.Parse(p[1])); at.Add(new(int.Parse(p[2]), int.Parse(p[3]), int.Parse(p[4]))); links.Add(new()); }
                            else if (p[0] == "E") { int a = int.Parse(p[1]), b = int.Parse(p[2]); float len = int.Parse(p[3]); links[a].Add((b, len)); links[b].Add((a, len)); }
                        }
                        net = new RoadNet { At = at.ToArray(), ZoneId = zone.ToArray(), Links = links.Select(l => l.ToArray()).ToArray() };
                        for (int i = 0; i < net.At.Length; i++)
                        {
                            var key = ((int)(net.At[i].X / RoadNet.Cell), (int)(net.At[i].Y / RoadNet.Cell));
                            if (!net.Cells.TryGetValue(key, out var list)) net.Cells[key] = list = new();
                            list.Add(i);
                        }
                    }
                }
                catch (Exception e) { LogEvent("roads", $"Couldn't read {file}: {e.Message}"); net = null; }
                return Roads[region] = net;
            }
        }

        /// <summary>The corners of the dry way between two points of one zone, or null when it does not lead all the way.</summary>
        private static List<Vector3> DryLeg(Zone zone, Vector3 a, Vector3 b, out float length, float miss = 60)
        {
            length = 0;
            if (zone == null) return null;
            Span<WrappedPathfindingNode> nodes = stackalloc WrappedPathfindingNode[256];
            var res = PathfindingProvider.Instance.GetPathStraight(zone, a, b, DryFilters, nodes);
            if (res.Status != PathfindingStatus.PathFound || res.NodeCount < 1 || res.NodeCount > nodes.Length) return null;
            var way = new List<Vector3>(res.NodeCount);
            var last = a;
            for (int i = 0; i < res.NodeCount; i++) { var p = nodes[i].Position; length += Vector3.Distance(last, p); way.Add(p); last = p; }
            return Vector2.Distance(new(last.X, last.Y), new(b.X, b.Y)) <= miss ? way : null;
        }

        private List<Vector3> DryRoute(Vector3 from, Vector3 to, out float length)
        {
            length = 0;
            var region = _p.CurrentRegion;
            var nav = PathfindingProvider.Instance;
            var net = region == null || !nav.IsAvailable ? null : RoadsOf(region.ID);
            if (net == null) return null;
            Zone ZoneAt(Vector3 v) => region.GetZone((int)v.X, (int)v.Y);
            var first = new List<Vector3>();
            var zFrom = ZoneAt(from); var zTo = ZoneAt(to);
            if (zFrom == null || zTo == null) return null;
            if (zFrom == zTo && DryLeg(zFrom, from, to, out length) is { } straight) return straight;
            // In the water, or a step off the map: to the nearest dry ground first.
            if (!Doors(from).Any())
            {
                Vector3? shore = null;
                foreach (float r in new[] { 100f, 300f, 800f, 2000f, 4000f }) if ((shore = nav.GetClosestPoint(zFrom, from, r, r, Math.Max(300, r / 2), DryFilters)) != null) break;
                if (shore == null) return null;
                if (Vector2.Distance(new(shore.Value.X, shore.Value.Y), new(from.X, from.Y)) > 120 && !RideableRoute(from, shore.Value, out _)) return null;
                first.AddRange(PlanRoute(from, shore.Value));
                from = shore.Value;
            }
            IEnumerable<(int i, float len)> Doors(Vector3 v)
            {
                var zone = ZoneAt(v);
                int cx = (int)(v.X / RoadNet.Cell), cy = (int)(v.Y / RoadNet.Cell);
                var near = new List<(float d, int i)>();
                for (int x = cx - 1; x <= cx + 1; x++) for (int y = cy - 1; y <= cy + 1; y++)
                    if (net.Cells.TryGetValue((x, y), out var list)) foreach (int i in list) if (net.ZoneId[i] == zone.ID) near.Add((Vector3.Distance(net.At[i], v) + Math.Abs(net.At[i].Z - v.Z), i));
                int found = 0;
                foreach (var (_, i) in near.OrderBy(n => n.d).Take(16))
                {
                    if (DryLeg(zone, v, net.At[i], out float len) == null) continue;
                    yield return (i, len);
                    if (++found >= 4) yield break;
                }
            }
            var starts = Doors(from).ToList();
            var ends = Doors(to).ToDictionary(e => e.i, e => e.len);
            if (starts.Count == 0 || ends.Count == 0) return null;
            var best = new Dictionary<int, (float g, int prev)>();
            var open = new PriorityQueue<int, float>();
            foreach (var (i, len) in starts) { best[i] = (len, -1); open.Enqueue(i, len + Vector3.Distance(net.At[i], to)); }
            var done = new HashSet<int>();
            int goal = -1; float goalLen = float.MaxValue;
            while (open.TryDequeue(out int u, out float f) && f < goalLen)
            {
                if (!done.Add(u)) continue;
                float g = best[u].g;
                if (ends.TryGetValue(u, out float tail) && g + tail < goalLen) { goalLen = g + tail; goal = u; }
                foreach (var (w, len) in net.Links[u])
                {
                    if (done.Contains(w) || best.TryGetValue(w, out var had) && had.g <= g + len) continue;
                    best[w] = (g + len, u);
                    open.Enqueue(w, g + len + Vector3.Distance(net.At[w], to));
                }
            }
            if (goal < 0) return null;
            var stops = new List<Vector3> { to };
            for (int u = goal; u >= 0; u = best[u].prev) stops.Add(net.At[u]);
            stops.Add(from);
            stops.Reverse();
            // From stop to stop, leaving out the ones that only make him zigzag.
            var way = first;
            length = 0;
            for (int i = 0; i < stops.Count - 1;)
            {
                var zone = ZoneAt(stops[i]);
                List<Vector3> leg = null; int next = i + 1; float legLen = 0;
                for (int j = Math.Min(stops.Count - 1, i + 7); j > i; j--)
                {
                    if (ZoneAt(stops[j]) != zone) continue;
                    leg = DryLeg(zone, stops[i], stops[j], out float len);
                    if (leg == null) continue;
                    float along = 0; for (int k = i; k < j; k++) along += Vector3.Distance(stops[k], stops[k + 1]);
                    if (len > along * 1.1f + 100) { leg = null; continue; }
                    next = j; legLen = len; break;
                }
                if (leg == null)
                {
                    if (ZoneAt(stops[i + 1]) == zone && Vector3.Distance(stops[i], stops[i + 1]) > 200) return null;       // the map changed under us
                    leg = new List<Vector3> { stops[i + 1] }; legLen = Vector3.Distance(stops[i], stops[i + 1]);          // the step over the border
                }
                way.AddRange(leg);
                length += legLen;
                i = next;
            }
            return way;
        }
    }
}
