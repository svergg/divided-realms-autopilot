// Owner, 12/25: "ok start the one you recommend" - one command that opens a companion raid and fills it with a balanced
// roster, one companion at a time. It does not travel, pull or fight by itself.
// /autopilot raid 40 | 80 | stop
// /autopilot boss <name>  - takes you (and the companions who follow you) to a clear spot near that boss, wherever he is.
// /autopilot boss         - lists the bosses that are up right now.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using DOL.GS.Commands;
using DOL.GS.PacketHandler;

namespace DOL.GS.Autopilot
{
    public static class AutopilotRaid
    {
        private static readonly ConcurrentDictionary<string, ECSGameTimer> Filling = new();

        // One party of eight, repeated: 1 tank, 2 main healers, 1 support, 4 damage.
        private static string[] Party(eRealm realm) => realm switch
        {
            eRealm.Hibernia => new[] { "hero", "druid", "druid", "bard", "eldritch", "enchanter", "champion", "eldritch" },
            eRealm.Albion => new[] { "armsman", "cleric", "cleric", "paladin", "wizard", "theurgist", "mercenary", "wizard" },
            _ => new[] { "warrior", "healer", "healer", "shaman", "runemaster", "spiritmaster", "berserker", "runemaster" },
        };

        private static void Say(GamePlayer p, string text) =>
            p.Out.SendMessage("[Autopilot] " + text, eChatType.CT_Important, eChatLoc.CL_SystemWindow);

        public static bool IsFilling(GamePlayer p) => Filling.ContainsKey(p.InternalID);

        /// <summary>Named bosses of level 65 and up that this character's realm can reach.</summary>
        public static IEnumerable<GameNPC> Bosses(GamePlayer p) => Reachable(p).Where(n => n.Level >= 65 && n.Name.Length > 0 && char.IsUpper(n.Name[0]));

        public static void Stop(GamePlayer p)
        {
            if (Filling.TryRemove(p.InternalID, out var timer)) timer?.Stop();
        }

        /// <summary>Sends a companion raid home before a change of region. The game puts every companion back into the world several
        /// times over on such a trip (127 tries for 40 of them in one second), and that took the game client down twice on 12/25.
        /// Travel alone, call them again there. True when there was a raid to send home.</summary>
        public static bool SendHome(GamePlayer p)
        {
            if (p.Group == null || p.Group.Leader != p) return false;
            int helpers = p.Group.GetMembersInTheGroup().OfType<GameBot>().Count(b => b.IsTemporaryGroupHelper && b.Owner == p);
            if (helpers <= 8) return false;
            Stop(p);
            ScriptMgr.HandleCommand(p.Client, "&disband");
            Say(p, "The raid goes home for the trip; I call a new one when we are there. (A trip with all of them crashes the game.)");
            return true;
        }

        public static void Command(GamePlayer p, string val)
        {
            if (val == "stop")
            {
                Stop(p);
                Say(p, "Stopped calling companions. /disband closes the raid.");
                return;
            }
            int size = val == "80" ? 80 : val == "8" ? 8 : 40;
            if (p.Level < 50) { Say(p, "Raids need level 50."); return; }
            if (!p.IsAlive || p.InCombat) { Say(p, "Not while you are dead or fighting."); return; }
            Stop(p);
            if (size > 8) new CompanionRaidCommand().OnCommand(p.Client, new[] { "&raid", size.ToString() });
            if (size > 8 && (p.Group == null || p.Group.MaximumMemberCount < size))
            {
                Say(p, "The raid did not open. Type /disband, then try again.");
                return;
            }
            string[] party = Party(p.Realm);
            int misses = 0, last = p.Group?.MemberCount ?? 1;
            Say(p, $"Calling {size - last} companions, about one a second. Stay here. /autopilot raid stop to end it.");
            Filling[p.InternalID] = new ECSGameTimer(p, timer =>
            {
                try
                {
                    var group = p.Group;
                    if (p.Client == null || group == null && size > 8 || p.ObjectState != GameObject.eObjectState.Active) { Filling.TryRemove(p.InternalID, out _); return 0; }
                    if (p.InCombat || !p.IsAlive) return 3000;
                    int have = group?.MemberCount ?? 1;
                    if (have >= size)
                    {
                        Say(p, $"Ready: {have} with you.");
                        Filling.TryRemove(p.InternalID, out _);
                        return 0;
                    }
                    misses = have == last ? misses + 1 : 0;
                    last = have;
                    if (misses > 5)
                    {
                        Say(p, $"No more companions could join. The raid has {have}.");
                        Filling.TryRemove(p.InternalID, out _);
                        return 0;
                    }
                    new SpawnTemporaryGroupBotCommandHandler().OnCommand(p.Client, new[] { "&spawn", party[(have - 1) % party.Length] });
                    return 1200;
                }
                catch (Exception e)
                {
                    Say(p, "Calling the raid failed: " + e.Message);
                    Filling.TryRemove(p.InternalID, out _);
                    return 0;
                }
            }, 1500);
        }

        public static void GoToBoss(GamePlayer p, string name)
        {
            if (string.IsNullOrWhiteSpace(name)) { ListBosses(p); return; }
            if (!p.IsAlive || p.InCombat) { Say(p, "Not while you are dead or fighting."); return; }
            if (p.Steed != null || p.IsOnHorse) { Say(p, "Get off your horse first."); return; }
            if (GameRelic.IsPlayerCarryingRelic(p)) { Say(p, GameRelic.CarrierPortRefusal); return; }
            // This place first, then the rest of the world that your realm can reach.
            var boss = Pick(Monsters(p, p.CurrentRegion), name) ?? Pick(Reachable(p), name);
            if (boss == null) { Say(p, $"{name} isn't up right now, or your realm can't get there. Type /autopilot boss for a list."); return; }
            if ((boss.Flags & GameNPC.eFlags.FLYING) != 0 || boss.InCombat) { Say(p, $"{boss.Name} is {((boss.Flags & GameNPC.eFlags.FLYING) != 0 ? "flying around" : "already fighting")}. Try again in a few minutes."); return; }
            var npcs = Monsters(p, boss.CurrentRegion).ToList();
            var nav = PathfindingProvider.Instance;
            var zone = boss.CurrentZone;
            if (zone == null || !nav.IsAvailable || !nav.HasNavmesh(zone)) { Say(p, "There is no walking map of this place, so I can't find a safe spot."); return; }
            var hostile = npcs.Where(n => (n.Flags & GameNPC.eFlags.PEACE) == 0).ToList();
            var at = new Vector3(boss.X, boss.Y, boss.Z);
            Vector3? best = null; double bestScore = double.MinValue;
            foreach (int r in new[] { 1400, 1800, 2200, 2700, 3200 })
                for (int k = 0; k < 24; k++)
                {
                    double a = Math.PI * 2 * k / 24;
                    var spot = nav.GetClosestPoint(zone, new Vector3((float)(at.X + Math.Cos(a) * r), (float)(at.Y + Math.Sin(a) * r), at.Z), 250, 250, 900, nav.DefaultFilters);
                    if (!spot.HasValue || Vector3.Distance(spot.Value, at) < 1200 || Math.Abs(spot.Value.Z - at.Z) > 500) continue;
                    double walk = WalkLength(nav, zone, spot.Value, at);
                    if (walk < 0 || walk > 7000) continue;                                  // no way from there to the boss, or a long way round
                    double clear = hostile.Count == 0 ? 3000 : hostile.Min(n => Vector3.Distance(new Vector3(n.X, n.Y, n.Z), spot.Value));
                    if (clear < 600) continue;                                               // would land in the middle of monsters
                    double score = Math.Min(clear, 1500) - Math.Abs(walk - 2000) * 0.25;
                    if (score > bestScore) { bestScore = score; best = spot; }
                }
            if (!best.HasValue) { Say(p, $"I found no clear spot near {boss.Name}. Clear some monsters first, then try again."); return; }
            // Fight mode stays on, but with nothing selected, so nobody pulls by accident on arrival.
            p.TargetObject = null;
            p.Out.SendChangeTarget(null);
            var to = best.Value;
            bool light = boss.CurrentRegionID != p.CurrentRegionID && SendHome(p);
            if (!p.MoveTo(boss.CurrentRegionID, (int)to.X, (int)to.Y, (int)to.Z + 10, Face(to, at))) { Say(p, "The game refused the move."); return; }
            if (light && !AutopilotRaider.IsOn(p))
            {
                int waited = 0;
                new ECSGameTimer(p, _ =>
                {
                    if (p.Client == null || p.ObjectState == GameObject.eObjectState.Deleted || ++waited > 30) return 0;
                    if (p.ObjectState != GameObject.eObjectState.Active || p.CurrentRegionID != boss.CurrentRegionID || p.InCombat) return 2000;
                    Command(p, "40");
                    return 0;
                }, 6000);
            }
            Say(p, $"{boss.Name} (level {boss.Level}) is {(int)Vector3.Distance(to, at)} away. Wait for everyone and heal up before you pull. Select him when you want to start.");
        }

        private static IEnumerable<GameNPC> Monsters(GamePlayer p, Region region) => region == null ? Enumerable.Empty<GameNPC>() :
            region.Objects.OfType<GameNPC>().Where(n => n.IsAlive && n.ObjectState == GameObject.eObjectState.Active &&
                n.CurrentZone != null && PlayerMobNavigator.IsExperienceMonster(n));

        private static IEnumerable<GameNPC> Reachable(GamePlayer p) => WorldMgr.GetAllRegions()
            .Where(r => r != null && AutonomousCapnBryGoalCatalog.IsClassicOrShroudedIslesExpansion(r.Expansion))
            .SelectMany(r => Monsters(p, r)).Where(n => IsZoneAccessible(p.Realm, n.CurrentZone));

        private static GameNPC Pick(IEnumerable<GameNPC> from, string name)
        {
            var all = from.Where(n => n.Name.Contains(name, StringComparison.OrdinalIgnoreCase)).OrderByDescending(n => n.Level).ToList();
            return all.FirstOrDefault(n => n.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? all.FirstOrDefault(n => n.Level >= 55);
        }

        /// <summary>Named monsters of level 65 and up; one line per place.</summary>
        private static void ListBosses(GamePlayer p)
        {
            Say(p, "Bosses up right now. Go with /autopilot boss and the name:");
            foreach (var place in Reachable(p).Where(n => n.Level >= 65 && char.IsUpper(n.Name[0]))
                         .GroupBy(n => n.CurrentRegion.Description).OrderBy(g => g.Key))
                Say(p, place.Key + ": " + string.Join(", ", place.GroupBy(n => n.Name).OrderBy(g => g.Max(n => n.Level)).Take(14).Select(g => $"{g.Key} {g.Max(n => n.Level)}")));
        }

        // Same rule as /tele mob (private there).
        private static bool IsZoneAccessible(eRealm realm, Zone zone)
        {
            if (zone?.ZoneRegion == null || zone.ZoneRegion.IsDisabled ||
                zone.ZoneRegion.ID == 249 && !DOL.GS.ServerRules.DFEnterJumpPoint.CanRealmEnter(realm) ||
                !AutonomousCapnBryGoalCatalog.IsClassicOrShroudedIslesExpansion(zone.ZoneRegion.Expansion))
                return false;
            eRealm owner = ProtectedRealm(zone.ZoneRegion.ID, zone.ID);
            return owner == eRealm.None || owner == realm;
        }

        private static eRealm ProtectedRealm(ushort regionId, ushort zoneId)
        {
            if (regionId == 1)
                return zoneId is 11 or 12 or 14 or 15 ? eRealm.None : eRealm.Albion;
            if (regionId == 100)
                return zoneId is 111 or 112 or 113 or 115 ? eRealm.None : eRealm.Midgard;
            if (regionId == 200)
                return zoneId is 210 or 211 or 212 or 214 ? eRealm.None : eRealm.Hibernia;
    
            if (regionId is 10 or 20 or 21 or 22 or 23 or 24 or 50 or 51 or 60 or 61 or 62)
                return eRealm.Albion;
            if (regionId is 101 or 125 or 126 or 127 or 128 or 129 or 150 or 151 or 160 or 161)
                return eRealm.Midgard;
            if (regionId is 180 or 181 or 190 or 191 or 192 or 193 or 194 or 201 or 220 or 221 or 222 or 223 or 224)
                return eRealm.Hibernia;
            return eRealm.None;
        }

        private static ushort Face(Vector3 from, Vector3 to) =>
            new Point2D((int)from.X, (int)from.Y).GetHeading(new Point2D((int)to.X, (int)to.Y));

        /// <summary>Walking distance between two points, or -1 when there is no complete way.</summary>
        private static double WalkLength(IPathfindingMgr nav, Zone zone, Vector3 from, Vector3 to)
        {
            Span<WrappedPathfindingNode> nodes = stackalloc WrappedPathfindingNode[256];
            var res = nav.GetPathStraight(zone, from, to, nav.DefaultFilters, nodes);
            if (res.Status != PathfindingStatus.PathFound || res.NodeCount < 1) return -1;
            double sum = 0; var last = from;
            for (int i = 0; i < Math.Min(res.NodeCount, nodes.Length); i++) { sum += Vector3.Distance(last, nodes[i].Position); last = nodes[i].Position; }
            return Vector3.Distance(last, to) > 250 ? -1 : sum;
        }
    }
}
