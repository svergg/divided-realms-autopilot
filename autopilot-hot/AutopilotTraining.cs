// Living Server Autopilot - automatic spec training.
// Whenever you have unspent specialization points (on level up, and every half minute while the
// autopilot runs), they are spent in your spec plan:
//   1. your main line (the one you trained highest) is kept at your level;
//   2. the rest goes into the next lines of the plan, in order.
// For a Bonedancer the default plan is: main line, then Bone Army, then Darkness, then Suppression.
// /autopilot spec                - show the plan
// /autopilot spec Darkness, Bone Army, Suppression   - set your own order (saved for this server run)
// /autopilot train               - spend points now
// /autopilot autotrain on|off

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using DOL.Events;
using DOL.GS.Commands;
using DOL.GS.PacketHandler;

namespace DOL.GS.Autopilot
{
    public static class AutopilotTraining
    {
        public static bool Enabled = true;
        private static readonly ConcurrentDictionary<string, List<string>> Plans = new();

        public static void OnScriptLoaded(DOLEvent e, object sender, EventArgs args)
        {
            GameEventMgr.AddHandler(GamePlayerEvent.LevelUp, new DOLEventHandler(OnLevelUp));
            GameEventMgr.AddHandler(GamePlayerEvent.GameEntered, new DOLEventHandler(OnLevelUp));
        }

        public static void OnScriptUnloaded(DOLEvent e, object sender, EventArgs args)
        {
            GameEventMgr.RemoveHandler(GamePlayerEvent.LevelUp, new DOLEventHandler(OnLevelUp));
            GameEventMgr.RemoveHandler(GamePlayerEvent.GameEntered, new DOLEventHandler(OnLevelUp));
        }

        private static void OnLevelUp(DOLEvent e, object sender, EventArgs args)
        {
            if (sender is GamePlayer p && Enabled)
                new ECSGameTimer(p, t => { TrainNow(p, quiet: false); return 0; }, 1500); // after the level-up settles
        }

        private static List<string> TrainableLines(GamePlayer p) =>
            p.GetSpecList().Where(s => s.Trainable).Select(s => s.KeyName).ToList();

        /// <summary>
        /// The spec targets (line -> level at 50) for this character: a custom order set with /autopilot spec, or
        /// else its class's levelling build from the game's era build catalog (period 1.65 templates with sources).
        /// </summary>
        public static Dictionary<string, int> TargetsFor(GamePlayer p, out string source)
        {
            var lines = TrainableLines(p);
            if (Plans.TryGetValue(p.InternalID, out var custom) && custom.Count > 0)
            {
                var d = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                int[] levels = { 50, 35, 20, 10, 5 };
                int i = 0;
                foreach (var c in custom.Where(c => lines.Contains(c, StringComparer.OrdinalIgnoreCase)))
                    d[lines.First(l => l.Equals(c, StringComparison.OrdinalIgnoreCase))] = levels[Math.Min(i++, levels.Length - 1)];
                source = "your own order";
                return d;
            }
            // Builds chosen from player guides, used in place of the era catalog for these classes.
            if (GuideBuilds.TryGetValue(p.CharacterClass?.Name ?? "", out var guide))
            {
                var g = guide.builds.Where(kv => lines.Contains(kv.Key, StringComparer.OrdinalIgnoreCase))
                                    .ToDictionary(kv => lines.First(l => l.Equals(kv.Key, StringComparison.OrdinalIgnoreCase)), kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                if (g.Count > 0) { source = guide.label; return g; }
            }
            source = "highest trained line first";
            var specs = p.GetSpecList().Where(s => s.Trainable).OrderByDescending(s => s.Level).ToList();
            return specs.Select((s, i) => (s.KeyName, lvl: i == 0 ? 50 : 20)).ToDictionary(x => x.KeyName, x => x.lvl, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Levelling builds from player guides (line -> level at 50). Bonedancer: Bone Army as high as possible for the
        /// commander, archer/tank subpets and DoTs; Suppression ~24 for the healer subpet; Darkness minimal (it pays off
        /// mainly at high level and in RvR). Sources: Eden-DAoC forum "About BoneDancers"; Phoenix "Bone Dancer Guide for New Players".
        /// </summary>
        public static readonly Dictionary<string, (string label, Dictionary<string, int> builds)> GuideBuilds = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Bonedancer"] = ("guide build \"Bone Army levelling\" (Eden/Phoenix player guides)",
                new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["Bone Army"] = 50, ["Suppression"] = 24, ["Darkness"] = 5 }),
            // Both weapon lines count for every swing of a dual wielder: Axe and Left Axe at level, the rest in Parry.
            ["Berserker"] = ("Axe and Left Axe",
                new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["Left Axe"] = 50, ["Axe"] = 50, ["Parry"] = 8 }),
            // Owner 2026-12-22 "animist ... bomber spec ... bomb heavy": the bombers are Arboreal Mastery spells, so
            // Arboreal Path 50 for the best bombers and main pet; the 1494 points at 50 leave Creeping 20 and Verdant 4.
            ["Animist"] = ("guide build \"Arboreal bomber\" (bomb heavy)",
                new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["Arboreal Path"] = 50, ["Creeping Path"] = 20, ["Verdant Path"] = 4 }),
        };

        /// <summary>Lines in training order: biggest target first.</summary>
        public static List<string> PlanFor(GamePlayer p)
        {
            var targets = TargetsFor(p, out _);
            var order = targets.OrderByDescending(kv => kv.Value).Select(kv => kv.Key).ToList();
            order.AddRange(TrainableLines(p).Where(l => !order.Contains(l, StringComparer.OrdinalIgnoreCase)));
            return order;
        }

        /// <summary>Where each line should be at this level: the main line at the level, the others in proportion.</summary>
        public static int Desired(GamePlayer p, Dictionary<string, int> targets, string line)
        {
            if (!targets.TryGetValue(line, out int t) || t <= 0) return 1;
            int max = targets.Values.Max();
            int want = Math.Max(1, Math.Min(t, (int)Math.Round(p.BaseLevel * t / (double)max)));
            // Animist: the first attacking mushroom is Creeping Path 5; get it early (owner: "once I get shrooms keep them out").
            if (p.CharacterClass?.ID == (int)eCharacterClass.Animist && line.Equals("Creeping Path", StringComparison.OrdinalIgnoreCase))
                want = Math.Max(want, Math.Min(5, (int)p.BaseLevel));
            return want;
        }

        public static void SetPlan(GamePlayer p, IEnumerable<string> lines) =>
            Plans[p.InternalID] = lines.Select(l => l.Trim()).Where(l => l.Length > 0).ToList();

        /// <summary>Spends all the specialization points the plan can use. Returns how many levels were trained.</summary>
        public static int TrainNow(GamePlayer p, bool quiet)
        {
            if (p?.Client == null || p.ObjectState != GameObject.eObjectState.Active) return 0;
            int trained = 0;
            var trainedText = new List<string>();
            var targets = TargetsFor(p, out _);
            var startLevels = p.GetSpecList().Where(s => s.Trainable).ToDictionary(s => s.KeyName, s => s.Level);
            for (int pass = 0; pass < 2; pass++)
            {
                // Pass 0: bring every line up to where it should be at this level, furthest behind first.
                // Pass 1: spend what's left toward the targets, biggest line first.
                while (true)
                {
                    var cands = p.GetSpecList().Where(s => s.Trainable && targets.ContainsKey(s.KeyName) && s.Level < p.BaseLevel
                                                           && s.Level < (pass == 0 ? Desired(p, targets, s.KeyName) : targets[s.KeyName])
                                                           && p.SkillSpecialtyPoints >= s.Level + 1)
                                       .OrderByDescending(s => pass == 0 ? (Desired(p, targets, s.KeyName) - s.Level) / (double)targets[s.KeyName] : targets[s.KeyName])
                                       .ToList();
                    if (cands.Count == 0) break;
                    var spec = cands[0];
                    int lvl = spec.Level;
                    if (!TrainCommandHandler.Train(p.Client, spec, lvl + 1) || spec.Level == lvl) break;
                    trained++;
                }
            }
            foreach (var s in p.GetSpecList().Where(s => s.Trainable))
                if (startLevels.TryGetValue(s.KeyName, out int b) && s.Level > b) trainedText.Add($"{s.Name} {s.Level}");
            if (trained > 0)
            {
                p.RefreshSpecDependantSkills(true);
                p.Out.SendUpdatePoints();
                p.Out.SendUpdatePlayer();
                p.Out.SendCharStatsUpdate();
                p.Out.SendUpdatePlayerSkills(true);
                p.SaveIntoDatabase();
                p.Out.SendMessage("[Autopilot] Trained: " + string.Join(", ", trainedText) + $". {p.SkillSpecialtyPoints} points left.",
                    eChatType.CT_Important, eChatLoc.CL_SystemWindow);
            }
            else if (!quiet)
                p.Out.SendMessage($"[Autopilot] Nothing to train right now ({p.SkillSpecialtyPoints} points left).", eChatType.CT_System, eChatLoc.CL_SystemWindow);
            return trained;
        }

        public static string Describe(GamePlayer p)
        {
            var targets = TargetsFor(p, out string source);
            return source + ": " + string.Join(", ", targets.OrderByDescending(kv => kv.Value).Select(kv =>
            {
                var s = p.GetSpecializationByName(kv.Key);
                return $"{kv.Key} {s?.Level ?? 0} now / {Desired(p, targets, kv.Key)} at your level / {kv.Value} at 50";
            }));
        }
    }
}
