// Owner, 12/25: "invite any unguilded bots into my guild". /autopilot recruit on: every gamebot of your realm without a guild gets
// an invitation, one every few seconds, also those that log in later; off to stop. Uses the game's own join for gamebots.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DOL.GS.Autopilot
{
    public static class AutopilotRecruit
    {
        private static ECSGameTimer _timer;
        private static readonly HashSet<string> For = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, int> Joined = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, long> NextNote = new(StringComparer.OrdinalIgnoreCase);
        private static string Dir => Path.Combine(AppContext.BaseDirectory, "autopilot-hot", "bars");
        private static string List => Path.Combine(Dir, "recruit-for.txt");

        public static void Start()
        {
            try { if (File.Exists(List)) foreach (var n in File.ReadAllLines(List)) if (n.Trim().Length > 0) For.Add(n.Trim()); } catch { }
            if (For.Count > 0) _timer = new ECSGameTimer(null, Tick, 5000);
        }

        public static void Stop() { _timer?.Stop(); _timer = null; For.Clear(); }

        private static void Save() { Directory.CreateDirectory(Dir); File.WriteAllLines(List, For); }

        private static bool Unguilded(GameBot b) => b != null && b.IsAutonomousWorldBot && b.DatabaseID > 0 && b.IsAlive
            && b.ObjectState == GameObject.eObjectState.Active && (b.Guild == null || b.Guild.IsStartingGuild)
            && AutonomousBotGuilds.GuildOf(b.DatabaseID) == null && !AutonomousBotRealmGuilds.TryGetMembership(b.DatabaseID, out _);

        private static List<GameBot> Candidates(GamePlayer p) =>
            AutonomousBotRegistry.Snapshot().Where(b => Unguilded(b) && b.Realm == p.Guild.Realm).ToList();

        public static string Command(GamePlayer p, string arg)
        {
            if (arg == "off") { For.Remove(p.Name); Save(); return "Recruiting is off."; }
            if (p.Guild == null || p.Guild.IsStartingGuild) return "You are not in a guild of your own.";
            if (arg == "on")
            {
                For.Add(p.Name); Save();
                _timer ??= new ECSGameTimer(null, Tick, 1000);
            }
            return $"Recruiting is {(For.Contains(p.Name) ? "on" : "off")}: {Candidates(p).Count} without a guild online now, {AutonomousBotGuilds.MembersOf(p.Guild).Count()} gamebots in {p.Guild.Name}.";
        }

        private static int Tick(ECSGameTimer t)
        {
            try
            {
                bool any = false;
                foreach (var p in ClientService.Instance.GetClients().Select(c => c?.Player).Where(x => x != null && x.ObjectState == GameObject.eObjectState.Active && For.Contains(x.Name)).ToList())
                {
                    if (p.Guild == null || p.Guild.IsStartingGuild) continue;
                    var list = Candidates(p);
                    if (!NextNote.TryGetValue(p.Name, out long note) || Environment.TickCount64 > note)
                    {
                        NextNote[p.Name] = Environment.TickCount64 + (list.Count > 0 ? 60000 : 1800000);
                        AutopilotSession.LogEvent(p.Name, $"Recruit: {list.Count} without a guild online, {Joined.GetValueOrDefault(p.Name)} joined since the last start, {AutonomousBotGuilds.MembersOf(p.Guild).Count()} gamebots in {p.Guild.Name}.");
                    }
                    var b = list.Where(x => !x.InCombat).FirstOrDefault();
                    if (b == null) continue;
                    any = true;
                    if (AutonomousBotGuilds.Join(p, b)) Joined[p.Name] = Joined.GetValueOrDefault(p.Name) + 1;
                    else AutopilotSession.LogEvent(p.Name, $"Recruit: {b.Name} did not join: {AutonomousBotGuilds.JoinRefusal(p, b) ?? "the database refused"}");
                }
                return any ? 2000 : 15000;
            }
            catch (Exception e) { AutopilotSession.LogEvent("-", "Recruit failed: " + e.GetBaseException().Message); return 60000; }
        }
    }
}
