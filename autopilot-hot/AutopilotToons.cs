// Owner, 12/25: "give me the option to have any one of my toons join as a bot and become autonomous and help".
// /autopilot toon              - lists your other characters
// /autopilot toon <name>       - brings that one into your group, or sends it home when it is already with you
// /autopilot toon all | home   - everybody in, everybody home
// The game's own /companion does this for characters of the realm you are playing. This one also takes characters of the other
// two realms: while they help they count as your realm. A companion's save writes down where it stands, which would leave a
// character of another realm stranded in yours, so their own spot is kept in bars\<name>.home and put back when they leave.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using DOL.AI.Brain;
using DOL.Database;
using DOL.GS.PacketHandler;

namespace DOL.GS.Autopilot
{
    public static class AutopilotToons
    {
        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "autopilot-hot", "bars");
        private static ECSGameTimer _timer;

        private static void Say(GamePlayer p, string text) =>
            p.Out.SendMessage("[Autopilot] " + text, eChatType.CT_Important, eChatLoc.CL_SystemWindow);

        public static void Start() { _timer = new ECSGameTimer(null, _ => { try { SendHome(); } catch { } return 1000; }, 3000); }
        public static void Stop() { _timer?.Stop(); _timer = null; }

        public static void Command(GamePlayer p, string name)
        {
            var mine = AccountCompanionManager.AccountCharacters(p);
            if (mine.Count == 0) { Say(p, "You have no other characters on this account."); return; }
            if (string.IsNullOrWhiteSpace(name)) { List(p, mine); return; }
            if (name == "home")
            {
                var with = AccountCompanionManager.ActiveFor(p);
                foreach (var bot in with) AccountCompanionManager.Dismiss(bot);
                Say(p, with.Count == 0 ? "None of your characters is with you." : "Sent home and saved: " + string.Join(", ", with.Select(b => b.Name)) + ".");
                return;
            }
            if (!p.IsAlive || p.InCombat) { Say(p, "Not while you are dead or fighting."); return; }
            if (name == "all")
            {
                foreach (var c in mine.Where(c => !AccountCompanionManager.IsSummoned(c.ObjectId))) Bring(p, c);
                return;
            }
            var one = mine.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                      ?? mine.FirstOrDefault(c => c.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase));
            if (one == null) { Say(p, $"You have no other character called {name}."); List(p, mine); return; }
            var here = AccountCompanionManager.ActiveFor(p).FirstOrDefault(b => b.CompanionCharacterId == one.ObjectId);
            if (here != null) { AccountCompanionManager.Dismiss(here); Say(p, $"{one.Name} heads home, saved."); return; }
            Bring(p, one);
        }

        private static void List(GamePlayer p, IReadOnlyList<DbCoreCharacter> mine)
        {
            Say(p, "Your characters. /autopilot toon and a name brings one or sends it home:");
            foreach (var c in mine)
                Say(p, $"{c.Name}: level {c.Level} {ScriptMgr.FindCharacterClass(c.Class)?.Name}, {(eRealm)c.Realm}{(AccountCompanionManager.IsSummoned(c.ObjectId) ? " - with you" : "")}");
        }

        private static void Bring(GamePlayer p, DbCoreCharacter c)
        {
            try
            {
                if (c.Realm == (int)p.Realm)
                {
                    AccountCompanionManager.Summon(p, c, out string message);
                    Say(p, message);
                    return;
                }
                if (File.Exists(HomeFile(c.Name))) { Say(p, $"{c.Name} is still on the way home. Try again in a few seconds."); return; }
                Guest(p, c);
            }
            catch (Exception e)
            {
                Say(p, $"{c.Name} could not come: {(e.InnerException ?? e).Message}");
                AutopilotSession.LogEvent(p.Name, "Toon error: " + e);
            }
        }

        /// <summary>The same steps as AccountCompanionManager.Summon, for a character of another realm.</summary>
        private static void Guest(GamePlayer p, DbCoreCharacter c)
        {
            if (AccountCompanionManager.IsSummoned(c.ObjectId)) { Say(p, $"{c.Name} is already out."); return; }
            if (!AccountCompanionManager.HasAdvancedClass(c)) { Say(p, $"{c.Name} has to choose a class at a trainer first."); return; }
            if (BotSpec.GetSpec((eCharacterClass)c.Class) == null) { Say(p, $"The game has no bot brain for {c.Name}'s class."); return; }
            if (p.Group != null && p.Group.MemberCount >= p.Group.MaximumMemberCount) { Say(p, "Your group is full."); return; }

            var manager = typeof(AccountCompanionManager);
            var active = (ConcurrentDictionary<string, GameBot>)manager.GetField("Active", Any).GetValue(null);
            var beside = manager.GetMethod("PlaceBeside", Any) ?? throw new MissingMethodException("PlaceBeside");
            var joined = typeof(GameBot).GetMethod("MarkCompanionJoined", Any) ?? throw new MissingMethodException("MarkCompanionJoined");
            var save = typeof(GameBot).GetMethod("SaveAccountCompanion", Any) ?? throw new MissingMethodException("SaveAccountCompanion");
            var autosave = typeof(GameBot).GetMethod("StartCompanionAutosave", Any) ?? throw new MissingMethodException("StartCompanionAutosave");

            // On disk before anything can be saved, so that even a crash can't lose it.
            Directory.CreateDirectory(Folder);
            File.WriteAllText(HomeFile(c.Name), string.Join("|", c.ObjectId, c.Region, c.Xpos, c.Ypos, c.Zpos, c.Direction));

            var bot = new GameBot(p, c, AccountCompanionManager.LoadRecord(c.ObjectId)) { Realm = p.Realm };
            if (!active.TryAdd(c.ObjectId, bot)) { bot.Delete(); Say(p, $"{c.Name} is already out."); return; }
            beside.Invoke(null, new object[] { p, bot });
            if (!bot.AddToWorld()) { bot.Delete(); Say(p, $"{c.Name} could not enter this place."); return; }
            if (p.Group == null)
            {
                var group = new Group(p);
                GroupMgr.AddGroup(group);
                group.AddMember(p);
            }
            if (!p.Group.AddMember(bot)) { bot.Delete(); Say(p, $"{c.Name} could not join your group."); return; }
            joined.Invoke(bot, null);
            bot.EnterPlayerLedGroup(p);
            bot.Follow(p, BotManager.FOLLOW_DISTANCE, BotManager.MAX_FOLLOW_DISTANCE);
            if (bot.Brain is BotBrain brain) brain.FSM.SetCurrentState(eFSMStateType.FOLLOW);
            save.Invoke(bot, new object[] { "summon" });
            autosave.Invoke(bot, null);
            Say(p, $"{c.Name}, your level {bot.Level} {bot.ClassName}, joins you with their own gear.");
            AutopilotSession.LogEvent(p.Name, $"{c.Name} ({(eRealm)c.Realm}) joined as a companion.");
        }

        private static string HomeFile(string name) => Path.Combine(Folder, name + ".home");

        /// <summary>Puts characters of another realm back on their own spot once they are no longer out.</summary>
        private static void SendHome()
        {
            if (!Directory.Exists(Folder)) return;
            foreach (string file in Directory.GetFiles(Folder, "*.home"))
            {
                string[] f = File.ReadAllText(file).Split('|');
                if (f.Length != 6 || AccountCompanionManager.IsSummoned(f[0])) continue;
                if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(file)).TotalSeconds < 5) continue;     // only just being called
                // Already being played before the trip home was over (after a crash, say): bring them home in the game itself.
                var playing = ClientService.Instance.GetClients().FirstOrDefault(c => c?.Player?.ObjectId == f[0])?.Player;
                if (playing != null)
                {
                    if (playing.ObjectState != GameObject.eObjectState.Active || playing.InCombat || !playing.IsAlive) continue;
                    if (playing.MoveTo(ushort.Parse(f[1]), int.Parse(f[2]), int.Parse(f[3]), int.Parse(f[4]), ushort.Parse(f[5]))) File.Delete(file);
                    continue;
                }
                var targets = new List<DbCoreCharacter>();
                foreach (var client in ClientService.Instance.GetClients())
                {
                    var cached = client?.Account?.Characters?.FirstOrDefault(c => c?.ObjectId == f[0]);
                    if (cached != null) targets.Add(cached);
                }
                if (targets.Count == 0)
                {
                    var row = DOLDB<DbCoreCharacter>.SelectObject(DB.Column("DOLCharacters_ID").IsEqualTo(f[0]));
                    if (row != null) targets.Add(row);
                }
                bool saved = targets.Count > 0;
                foreach (var c in targets)
                {
                    c.Region = int.Parse(f[1]); c.Xpos = int.Parse(f[2]); c.Ypos = int.Parse(f[3]); c.Zpos = int.Parse(f[4]); c.Direction = int.Parse(f[5]);
                    saved &= GameServer.Database.SaveObject(c);
                }
                if (saved) File.Delete(file);
            }
        }
    }
}
