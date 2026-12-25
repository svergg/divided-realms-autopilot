// Hotbar upkeep (owner: "can you update my hotbar spells as i level?"). The client keeps its quickbars in memory and saves them
// to <settings>\LotM\<Name>-<n>.ini when the character logs out; it reads them again at login. So the new ranks are worked out
// while the character plays and put into that file while it is logged out. Spells stay in the slots the player chose and are
// only raised to the best known rank; empty slots of the first bar are filled with useful spells that are on no bar yet.
// /autopilot bars (show) | on | off
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DOL.Events;
using DOL.GS.Styles;

namespace DOL.GS.Autopilot
{
    public static class AutopilotBars
    {
        public static bool Enabled = true;
        private sealed class Plan { public Dictionary<string, string> Slot = new(StringComparer.OrdinalIgnoreCase); public List<string> Fill = new(); public List<string> Fill2 = new(); }
        private static readonly ConcurrentDictionary<string, Plan> Plans = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, DateTime> Done = new(StringComparer.OrdinalIgnoreCase);
        private static ECSGameTimer _timer;
        private static string PlanDir => Path.Combine(AppContext.BaseDirectory, "autopilot-hot", "bars");
        /// <summary>Divided Realms' own client profile only (Living Server has its own, with a character of the same name).</summary>
        private static string IniDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Electronic Arts", "Dark Age of Camelot", "LotM");

        public static void Start()
        {
            try
            {
                Directory.CreateDirectory(PlanDir);
                foreach (var f in Directory.GetFiles(PlanDir, "*.hotbar"))
                {
                    var plan = new Plan();
                    foreach (var l in File.ReadAllLines(f))
                    {
                        var x = l.Split('\t');
                        if (x.Length == 3 && x[0] == "S") plan.Slot[x[1]] = x[2];
                        else if (x.Length == 2 && x[0] == "F") plan.Fill.Add(x[1]);
                        else if (x.Length == 2 && x[0] == "G") plan.Fill2.Add(x[1]);
                    }
                    Plans[Path.GetFileNameWithoutExtension(f)] = plan;
                }
            }
            catch { }
            _timer = new ECSGameTimer(null, Tick, 5000);
        }

        public static void Stop() { _timer?.Stop(); _timer = null; }

        private static readonly HashSet<string> Left = new(StringComparer.OrdinalIgnoreCase);
        private static int _tick;
        private static int Tick(ECSGameTimer t)
        {
            try
            {
                if (!Enabled) return 5000;
                var online = ClientService.Instance.GetClients().Where(c => c?.Player != null).Select(c => c.Player).ToList();
                // At the character list the server still holds the character that just left; it is out of the world, so its file is free.
                foreach (var gone in online.Where(p => p.ObjectState == GameObject.eObjectState.Deleted && Left.Add(p.Name)))
                    try { Remember(gone); } catch (Exception e) { AutopilotSession.LogEvent(gone.Name, "Hotbars could not be worked out: " + e.Message); }
                online.RemoveAll(p => p.ObjectState == GameObject.eObjectState.Deleted);
                foreach (var p in online) Left.Remove(p.Name);
                if (_tick++ % 12 == 0) foreach (var p in online.Where(p => p.ObjectState == GameObject.eObjectState.Active)) Remember(p);
                foreach (var p in online) Done.TryRemove(p.Name, out _);
                foreach (var (name, plan) in Plans)
                    if (!online.Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) Apply(name, plan);
            }
            catch { }
            return 5000;
        }

        private static Plan Work(GamePlayer p)
        {
            // The client's own view of the spellbook: the server keeps extra "(Live)" lines that the client sees merged.
            var lists = StormforgedRules.ClientSpellLines(p.GetAllUsableListSpells(true));
            var all = new List<(Spell s, string line, string slot)>();
            // Hybrid classes (Heretic, Cleric, Friar, ...): the client shows one group per specialization, before the champion lists.
            var groups = new List<string>();
            var next = new Dictionary<string, int>();
            foreach (var (skill, parent) in p.GetAllUsableSkills())
            {
                if (skill is not Spell hs || parent is not SpellLine hl || hs.SkillType == eSkillPage.Songs) continue;
                string spec = hl.Spec ?? "";
                if (!groups.Contains(spec)) { groups.Add(spec); next[spec] = 0; }
                int icon = hs.InternalIconID > 0 ? hs.InternalIconID : hs.Icon;
                all.Add((hs, "hybrid " + hs.Name, $"10,{groups.IndexOf(spec) * 100 + next[spec]++},{hs.Name},{icon}"));
            }
            bool hybrid = groups.Count > 0;
            for (int li = 0; li < lists.Count; li++)
                for (int si = 0; si < lists[li].Item2.Count; si++)
                    if (lists[li].Item2[si] is Spell sp) all.Add((sp, lists[li].Item1.KeyName, $"10,{(groups.Count + li) * 100 + si},{sp.Name},{sp.Icon}"));
            static string Kind(Spell s)
            {
                // Champion and Master Level abilities are all different, not ranks of one spell: each keeps its own slot.
                if (s.SpellType.ToString() == "MasterLevelAbility") return s.Name;
                var sub = s.SubSpellID > 0 ? SkillBase.GetSpellByID(s.SubSpellID) : null;
                return $"{s.SpellType}/{s.Target}/{s.Radius > 0}/{sub?.SpellType}/{sub?.Target}";
            }
            var plan = new Plan();
            foreach (var g in all.GroupBy(a => (a.line, Kind(a.s))))
            {
                var best = g.OrderByDescending(a => a.s.Level).First();
                foreach (var a in g) plan.Slot[a.s.Name] = best.slot;
            }
            string Best(Func<Spell, bool> f) => all.Where(a => f(a.s)).OrderByDescending(a => a.s.Level).Select(a => a.slot).FirstOrDefault();
            bool SubIs(Spell s, Func<Spell, bool> f) => s.SubSpellID > 0 && SkillBase.GetSpellByID(s.SubSpellID) is Spell u && f(u);
            foreach (var slot in new[]
            {
                Best(s => s.SpellType == eSpellType.Bomber && s.Target == eSpellTarget.ENEMY),
                Best(s => s.SpellType == eSpellType.SummonAnimistFnF && SubIs(s, u => u.Damage > 0 && u.Target == eSpellTarget.ENEMY)),
                Best(s => s.SpellType == eSpellType.SummonAnimistPet),
                Best(s => (s.SpellType == eSpellType.DirectDamage || s.SpellType == eSpellType.Bolt) && s.Target == eSpellTarget.ENEMY),
                Best(s => s.SpellType == eSpellType.Lifedrain),
                Best(s => s.SpellType == eSpellType.SummonAnimistFnF && SubIs(s, u => u.SpellType == eSpellType.SpeedDecrease)),
                Best(s => s.SpellType == eSpellType.SummonAnimistFnF && SubIs(s, u => u.SpellType == eSpellType.Heal)),
                Best(s => s.SpellType == eSpellType.DamageShield),
                Best(s => s.SpellType == eSpellType.BaseArmorFactorBuff),
                // A Warlock's secondary spells only work with a primer stance up (range first, it has no penalty).
                Best(s => TypeOf(s) == "WarlockPrimer" && DOL.GS.Spells.ModernWarlock.PrimerMode(s) == 1) ?? Best(s => TypeOf(s) == "WarlockPrimer"),
            }) if (slot != null && !plan.Fill.Contains(slot)) plan.Fill.Add(slot);

            // Every class (owner: "make this automatic"): attacks, control and pets go on the first bar; buffs, heals and
            // the usable champion abilities on the second.
            var bests = all.GroupBy(a => (a.line, Kind(a.s))).Select(g => g.OrderByDescending(a => a.s.Level).First()).ToList();
            static string TypeOf(Spell s) => s.SpellType.ToString();
            void AddTo(List<string> bar, IEnumerable<(Spell s, string line, string slot)> from)
            {
                foreach (var a in from) if (!plan.Fill.Contains(a.slot) && !plan.Fill2.Contains(a.slot)) bar.Add(a.slot);
            }
            var plain = bests.Where(a => TypeOf(a.s) != "MasterLevelAbility").ToList();
            if (hybrid) AddTo(plan.Fill, plain.Where(a => a.s.Target == eSpellTarget.ENEMY && a.s.Damage > 0 && a.s.Radius > 0).OrderByDescending(a => a.s.Damage).Take(1));
            AddTo(plan.Fill, plain.Where(a => a.s.Target == eSpellTarget.ENEMY && a.s.Damage > 0).OrderByDescending(a => a.s.Damage).Take(5));
            AddTo(plan.Fill, plain.Where(a => a.s.Target == eSpellTarget.ENEMY && TypeOf(a.s) is "Mesmerize" or "Stun" or "SpeedDecrease").Take(3));
            // A Valkyrie's strikes go out in a cone in front of her.
            AddTo(plan.Fill, plain.Where(a => a.s.Target == eSpellTarget.CONE && TypeOf(a.s) is "DirectDamage" or "FrontalPulseConeDD").OrderByDescending(a => a.s.Damage).Take(2));
            AddTo(plan.Fill, plain.Where(a => a.s.Target == eSpellTarget.CONE && TypeOf(a.s) is "SpeedDecrease").Take(1));
            AddTo(plan.Fill, plain.Where(a => TypeOf(a.s).StartsWith("Summon")).Take(3));
            if (p.CharacterClass?.ClassType is eClassType.PureTank or eClassType.Hybrid && p.CharacterClass.ID != (int)eCharacterClass.Heretic) plan.Fill.AddRange(Styles(p));
            AddTo(plan.Fill, bests.Where(a => ChampionAttacks.Contains(a.s.Name)));
            AddTo(plan.Fill2, plain.Where(a => a.s.Target != eSpellTarget.ENEMY && TypeOf(a.s) is "Heal" or "HealOverTime").OrderByDescending(a => hybrid ? a.s.Level : 0).Take(3));
            AddTo(plan.Fill2, plain.Where(a => TypeOf(a.s) is "OffensiveProc" or "MagicAblativeArmor" && a.s.Target != eSpellTarget.ENEMY));
            if (hybrid) AddTo(plan.Fill2, plain.Where(a => TypeOf(a.s) is "Resurrect").OrderByDescending(a => a.s.Level).Take(1));
            AddTo(plan.Fill2, bests.Where(a => ChampionHelp.Contains(a.s.Name)));
            AddTo(plan.Fill2, plain.Where(a => a.s.Target != eSpellTarget.ENEMY && (TypeOf(a.s).EndsWith("Buff") || TypeOf(a.s).EndsWith("AblativeArmor")
                || TypeOf(a.s).StartsWith("Cure") || TypeOf(a.s) is "Bladeturn" or "DamageShield" or "SpeedEnhancement" or "Resurrect")));
            return plan;
        }

        /// <summary>The fighting styles of the best trained weapon: the best one that always works, then the strongest ones, each
        /// behind the style it follows. The client counts the styles per specialization, in the order the server sends them.</summary>
        private static List<string> Styles(GamePlayer p)
        {
            var groups = new List<string>();
            var slot = new Dictionary<int, string>();
            var next = new Dictionary<string, int>();
            var known = p.GetAllUsableSkills().Select(e => e.Item1).OfType<Style>().ToList();
            foreach (var s in known)
            {
                if (!groups.Contains(s.Spec)) { groups.Add(s.Spec); next[s.Spec] = 0; }
                slot[s.ID] = $"35,{groups.IndexOf(s.Spec) * 100 + next[s.Spec]++},{s.Name},{StyleIcon(s.Icon)}";
            }
            string weapon = groups.Where(g => g != Specs.Shields).OrderByDescending(g => p.GetBaseSpecLevel(g)).FirstOrDefault();
            if (weapon == null) return new();
            var mine = known.Where(s => s.Spec == weapon && !s.StealthRequirement).ToList();
            var picked = new List<Style>();
            var always = mine.Where(s => s.OpeningRequirementType == Style.eOpening.Offensive && s.AttackResultRequirement == Style.eAttackResultRequirement.Any)
                .OrderByDescending(s => s.GrowthRate).FirstOrDefault();
            if (always != null) picked.Add(always);
            foreach (var s in mine.OrderByDescending(s => s.SpecLevelRequirement))
            {
                var before = s.OpeningRequirementType == Style.eOpening.Offensive && s.AttackResultRequirement == Style.eAttackResultRequirement.Style
                    ? mine.FirstOrDefault(b => b.ID == s.OpeningRequirementValue) : null;
                if (before != null && !picked.Contains(before)) picked.Add(before);
                if (!picked.Contains(s)) picked.Add(s);
                if (picked.Count >= 6) break;
            }
            return picked.Take(6).Select(s => slot[s.ID]).ToList();
        }

        private static Dictionary<int, string> _styleIcons;
        private static string StyleIcon(int icon)
        {
            if (_styleIcons == null)
            {
                _styleIcons = new();
                var f = Path.Combine(PlanDir, "style-icons.tsv");
                if (File.Exists(f)) foreach (var l in File.ReadAllLines(f)) { var x = l.Split('\t'); if (x.Length == 2 && int.TryParse(x[0], out int k)) _styleIcons[k] = x[1]; }
            }
            return _styleIcons.TryGetValue(icon, out var picture) ? picture : icon.ToString();
        }

        private static readonly HashSet<string> ChampionAttacks = new() { "Spear of Lugh", "Wings of the Morrigan", "Smite", "Excalibur", "Frostbite Hurl", "Ragnarok" };
        private static readonly HashSet<string> ChampionHelp = new()
        {
            "Healing Spring", "Rebirth Grove", "Glamour Shift", "Shadowform", "Glamour Mist",
            "Lay on Hands", "Grace of Avalon", "Purify", "Holy Aegis", "Judgement",
            "Valhalla's Call", "Mead Hall", "Berserker's Break", "Unyielding", "Fimbulwinter",
        };

        /// <summary>The owner's autopilot buttons, put on the third bar of a character that has none.</summary>
        private static readonly (string Name, string Command)[] Buttons =
        {
            ("APON", "on"), ("APOFF", "off"), ("STATUS", "status"), ("WAVE+", "waves on"), ("WAVE-", "waves off"), ("QUEST+", "quests on"),
            ("QUEST-", "quests off"), ("SOLO", "group 1"), ("GROUP8", "group 8"), ("CREW+", "crews on"), ("CREW-", "crews off"), ("GT700", "gt 700"),
        };

        /// <summary>First line of a section and the line after its last entry; -1 when the section is missing.</summary>
        private static (int first, int end) Section(List<string> lines, string name)
        {
            int i = lines.FindIndex(l => l.Trim().Equals("[" + name + "]", StringComparison.OrdinalIgnoreCase));
            if (i < 0) return (-1, -1);
            int e = i + 1;
            while (e < lines.Count && !lines[e].StartsWith("[") && lines[e].Trim().Length > 0) e++;
            return (i + 1, e);
        }

        private static bool EmptyBar(List<string> lines, string name)
        {
            var (a, b) = Section(lines, name);
            return a >= 0 && !lines.GetRange(a, b - a).Any(l => l.StartsWith("Hotkey_"));
        }

        /// <summary>Fills the second and third bars, each only while it is completely empty: what the player arranged stays.</summary>
        private static bool FillNewBars(List<string> lines, Plan plan, HashSet<string> onBars)
        {
            bool changed = false;
            // Empty, or with no more than the one or two spells this script put there when the character was new.
            var (q0, q1) = Section(lines, "Quickbar2");
            var there = q0 < 0 ? null : lines.GetRange(q0, q1 - q0).Where(l => l.StartsWith("Hotkey_") && l.Contains('=')).ToList();
            if (there != null && there.Count <= 2 && there.All(l => l.Substring(l.IndexOf('=') + 1).StartsWith("10,")))
            {
                int at = q1, n = 0;
                foreach (var f in plan.Fill2.Where(f => !onBars.Contains(f.Split(',')[2])).ToList())
                {
                    while (n < 10 && there.Any(l => l.StartsWith($"Hotkey_{n}="))) n++;
                    if (n >= 10) break;
                    lines.Insert(at++, $"Hotkey_{n++}={Classic(f)}");
                    changed = true;
                }
            }
            var (m0, m1) = Section(lines, "Macros");
            if (m0 >= 0 && EmptyBar(lines, "Quickbar3") && !lines.GetRange(m0, m1 - m0).Any(l => l.TrimEnd().EndsWith("/autopilot on", StringComparison.OrdinalIgnoreCase)))
            {
                var keys = new List<string>();
                int id = 0;
                foreach (var (name, command) in Buttons)
                {
                    while (lines.GetRange(m0, m1 - m0).Any(l => l.StartsWith($"Macro_{id}="))) id++;
                    lines.Insert(m1++, $"Macro_{id}={name},/autopilot {command}");
                    keys.Add($"Hotkey_{keys.Count}=52,{id},Macro #{id},2389");
                }
                lines.InsertRange(Section(lines, "Quickbar3").end, keys);
                changed = true;
            }
            return changed;
        }

        public static void Remember(GamePlayer p)
        {
            var plan = Work(p);
            if (plan.Slot.Count == 0) return;
            Plans[p.Name] = plan;
            File.WriteAllLines(Path.Combine(PlanDir, p.Name + ".hotbar"),
                plan.Slot.Select(kv => $"S\t{kv.Key}\t{kv.Value}").Concat(plan.Fill.Select(f => "F\t" + f)).Concat(plan.Fill2.Select(f => "G\t" + f)));
        }

        // The last number of a hotbar line is the picture. Divided Realms' client uses the classic icons (owner: "the old spell
        // icons"); classic-icons.tsv is that column of the client's own spells.csv.
        private static Dictionary<string, string> _icons;
        private static string Classic(string slot)
        {
            if (slot.StartsWith("35,")) return slot;                                          // a style has its picture already
            if (_icons == null)
            {
                _icons = new();
                var f = Path.Combine(PlanDir, "classic-icons.tsv");
                if (File.Exists(f)) foreach (var l in File.ReadAllLines(f)) { var x = l.Split('\t'); if (x.Length == 2) _icons[x[0]] = x[1]; }
            }
            int c = slot.LastIndexOf(',');
            return _icons.TryGetValue(slot.Substring(c + 1), out var icon) ? slot.Substring(0, c + 1) + icon : slot;
        }

        private static void Apply(string name, Plan plan)
        {
            if (!Directory.Exists(IniDir)) return;
            var ini = new DirectoryInfo(IniDir).GetFiles(name + "-*.ini").OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
            if (ini == null || (Done.TryGetValue(name, out var at) && at == ini.LastWriteTimeUtc)) return;
            if (DateTime.UtcNow - ini.LastWriteTimeUtc < TimeSpan.FromSeconds(3)) return;     // the client may still be writing
            var lines = File.ReadAllLines(ini.FullName, System.Text.Encoding.Latin1).ToList();
            int first = lines.FindIndex(l => l.Trim().Equals("[Quickbar]", StringComparison.OrdinalIgnoreCase));
            if (first < 0) { Done[name] = ini.LastWriteTimeUtc; return; }
            bool changed = false;
            var onBars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var taken = new HashSet<int>();
            string section = "";
            for (int i = 0; i < lines.Count; i++)
            {
                if (lines[i].StartsWith("[")) { section = lines[i].Trim().ToLowerInvariant(); continue; }
                if (!section.StartsWith("[quickbar") || !lines[i].StartsWith("Hotkey_")) continue;
                int eq = lines[i].IndexOf('=');
                if (eq < 0) continue;
                if (section == "[quickbar]" && int.TryParse(lines[i].Substring(7, eq - 7), out int n)) taken.Add(n);
                var x = lines[i].Substring(eq + 1).Split(',');
                if (x.Length >= 4 && x[0] == "35") onBars.Add(x[2]);
                if (x.Length < 4 || x[0] != "10") continue;                                  // only list spells
                // A rank she no longer has (made level 50 in one go): the client presses whatever stands at that number now.
                if (!plan.Slot.TryGetValue(x[2], out var better)) better = plan.Slot.Values.FirstOrDefault(v => v.StartsWith($"10,{x[1]},"));
                if (better != null)
                {
                    onBars.Add(better.Split(',')[2]);
                    string line = lines[i].Substring(0, eq + 1) + Classic(better);
                    if (line != lines[i]) { lines[i] = line; changed = true; }
                }
                else onBars.Add(x[2]);
            }
            int insert = first + 1;
            while (insert < lines.Count && !lines[insert].StartsWith("[") && lines[insert].Trim().Length > 0) insert++;
            int slotNo = 0;
            foreach (var fill in plan.Fill.Where(f => !onBars.Contains(f.Split(',')[2])))
            {
                while (slotNo < 10 && taken.Contains(slotNo)) slotNo++;
                if (slotNo >= 10) break;
                lines.Insert(insert++, $"Hotkey_{slotNo}={Classic(fill)}");
                taken.Add(slotNo); changed = true;
            }
            if (FillNewBars(lines, plan, onBars)) changed = true;
            // The ground-target macro the owner asked for; made once, only when there is none.
            int macros = lines.FindIndex(l => l.Trim().Equals("[Macros]", StringComparison.OrdinalIgnoreCase));
            if (macros >= 0)
            {
                int end = macros + 1;
                while (end < lines.Count && lines[end].StartsWith("Macro_")) end++;
                var mine = lines.GetRange(macros + 1, end - macros - 1);
                if (!mine.Any(l => l.Contains("/autopilot gt", StringComparison.OrdinalIgnoreCase)))
                {
                    int m = 0;
                    while (mine.Any(l => l.StartsWith($"Macro_{m}="))) m++;
                    lines.Insert(end, $"Macro_{m}=GT300,/autopilot gt 300");
                    changed = true;
                }
            }
            if (changed)
            {
                string backup = ini.FullName + ".autopilot-backup";
                if (!File.Exists(backup)) File.Copy(ini.FullName, backup);                   // the player's own layout, kept once
                File.WriteAllLines(ini.FullName, lines, System.Text.Encoding.Latin1);
                ini.Refresh();
                AutopilotSession.LogEvent(name, $"Hotbars filled in: {string.Join(", ", plan.Fill.Concat(plan.Fill2).Select(f => f.Split(',')[1] + " " + f.Split(',')[2]))}.");
            }
            Done[name] = ini.LastWriteTimeUtc;
        }

        public static string Describe(GamePlayer p) => string.Join(" | ", Work(p).Fill.Select(f => f.Split(',')[2]));
    }
}
