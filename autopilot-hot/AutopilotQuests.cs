// Living Server Autopilot - quest layer (stage 2a)
// Picks up classic quests for the character's level in the current region, does the steps the
// game's DataQuest system knows (kill, talk to, whisper to, deliver to, collect for) and hands them in.
// Quests with special steps (use an item at a spot, choose a reward, trade, search) are skipped for now.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using DOL.Database;
using DOL.GS.Quests;

namespace DOL.GS.Autopilot
{
    public sealed partial class AutopilotSession
    {
        public static bool QuestsEnabled = false;
        private const int MaxActiveQuests = 4;
        private const int TalkDistance = 180;

        private static List<DbDataQuest> _allQuests;
        private static HashSet<int> _customStepQuests;
        private static readonly object QuestCacheLock = new();

        private readonly Dictionary<int, long> _questSkipUntil = new();
        private long _nextOfferScan;
        private long _nextTalk;
        private int _talkStage;
        private int _talkQuestId;
        private (GameNPC npc, DataQuest quest)? _offer;
        private int _waitQuest;
        private long _waitSince;
        private long _waitStepStarted;
        private (int id, int step) _progressKey;
        private long _progressSince;
        private long _offerSince;
        public string QuestState { get; private set; } = "";

        private static readonly HashSet<DataQuest.eStepType> Supported = new()
        {
            DataQuest.eStepType.Kill, DataQuest.eStepType.KillFinish,
            DataQuest.eStepType.Deliver, DataQuest.eStepType.DeliverFinish,
            DataQuest.eStepType.Interact, DataQuest.eStepType.InteractFinish,
            DataQuest.eStepType.Whisper, DataQuest.eStepType.WhisperFinish,
            DataQuest.eStepType.Collect, DataQuest.eStepType.CollectFinish,
        };

        private static void EnsureQuestCache()
        {
            if (_allQuests != null) return;
            lock (QuestCacheLock)
            {
                if (_allQuests != null) return;
                var rows = GameServer.Database.SelectAllObjects<DbDataQuest>().ToList();
                var custom = new HashSet<int>();
                try
                {
                    // Quests whose classic steps need special handling (use an item, choose, trade...).
                    string path = System.IO.Path.Combine(AppContext.BaseDirectory, "classic-quests.json");
                    if (System.IO.File.Exists(path))
                    {
                        using var doc = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(path));
                        if (doc.RootElement.TryGetProperty("Quests", out var qs))
                            foreach (var q in qs.EnumerateObject())
                                if (q.Value.TryGetProperty("Steps", out var steps))
                                    foreach (var s in steps.EnumerateArray())
                                        if (s.ValueKind == System.Text.Json.JsonValueKind.Object &&
                                            s.TryGetProperty("Custom", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.Object &&
                                            c.TryGetProperty("Kind", out var k) && k.ValueKind == System.Text.Json.JsonValueKind.String)
                                        { if (int.TryParse(q.Name, out int id)) custom.Add(id); break; }
                    }
                }
                catch { /* without the file every quest counts as plain */ }
                _customStepQuests = custom;
                _allQuests = rows;
            }
        }

        private static bool PlainQuest(DbDataQuest q)
        {
            if (_customStepQuests.Contains(q.ID)) return false;
            if (string.IsNullOrEmpty(q.StepType)) return false;
            foreach (var part in q.StepType.Split('|'))
            {
                if (!byte.TryParse(part, out byte t)) return false;
                if (!Supported.Contains((DataQuest.eStepType)t)) return false;
            }
            return true;
        }

        private bool Skipped(int id) => _questSkipUntil.TryGetValue(id, out long until) && Environment.TickCount64 < until;
        private void Skip(int id, int seconds, string why)
        {
            _questSkipUntil[id] = Environment.TickCount64 + seconds * 1000L;
            SaveSkips();
            if (why != null) Say(why);
        }

        // Skips survive autopilot updates (each update starts a fresh session): kept in autopilot-hot/bars/<name>.skips.
        private string SkipFile => System.IO.Path.Combine(AppContext.BaseDirectory, "autopilot-hot", "bars", _p.Name + ".skips");
        private bool _skipsLoaded;

        private void SaveSkips()
        {
            try
            {
                long nowTick = Environment.TickCount64, nowUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var lines = _questSkipUntil.Where(kv => kv.Value > nowTick).Select(kv => kv.Key + "=" + (nowUtc + (kv.Value - nowTick)));
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(SkipFile));
                System.IO.File.WriteAllLines(SkipFile, lines);
            }
            catch { }
        }

        private void LoadSkips()
        {
            if (_skipsLoaded) return;
            _skipsLoaded = true;
            try
            {
                if (!System.IO.File.Exists(SkipFile)) return;
                long nowTick = Environment.TickCount64, nowUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                foreach (var line in System.IO.File.ReadAllLines(SkipFile))
                {
                    var parts = line.Split('=');
                    if (parts.Length == 2 && int.TryParse(parts[0], out int id) && long.TryParse(parts[1], out long untilUtc) && untilUtc > nowUtc)
                        _questSkipUntil[id] = nowTick + (untilUtc - nowUtc);
                }
            }
            catch { }
        }

        private readonly Dictionary<int, (string name, int step)> _openQuests = new();
        /// <summary>What he took, moved on with and finished, for the log; and an offer he already took is no offer any more.</summary>
        private void NoteQuests()
        {
            var active = _p.GetActiveDataQuests();
            if (_offer is { } had && active.Any(a => a.ID == had.quest.ID)) { LogEvent(_p.Name, $"Quest accepted: {had.quest.Name}."); _offer = null; }
            foreach (var q in active)
            {
                if (!_openQuests.TryGetValue(q.ID, out var known) || known.step != q.Step)
                    LogEvent(_p.Name, $"Quest \"{q.Name}\" step {q.Step}: {q.StepType} {q.TargetName}.");
                _openQuests[q.ID] = (q.Name, q.Step);
            }
            foreach (var gone in _openQuests.Keys.Where(id => active.All(a => a.ID != id)).ToList())
            {
                LogEvent(_p.Name, $"QUEST DONE: {_openQuests[gone].name}. Level {_p.Level}.");
                _openQuests.Remove(gone);
            }
        }

        /// <summary>One quest decision. True when the quest layer used this tick.</summary>
        private bool QuestThink()
        {
            LoadSkips();
            if (!QuestsEnabled) return false;
            EnsureQuestCache();
            NoteQuests();
            if (ShopThink()) return true;

            // 1. Work on quests already in the journal.
            foreach (var q in _p.GetActiveDataQuests().OrderBy(q => q.Step))
            {
                if (Skipped(q.ID)) continue;
                if (!Supported.Contains(q.StepType)) continue;
                if (q.TargetRegion != 0 && q.TargetRegion != _p.CurrentRegionID) continue;
                // A step that hasn't moved on in 15 minutes is set aside for half an hour.
                if (_progressKey != (q.ID, q.Step)) { _progressKey = (q.ID, q.Step); _progressSince = Environment.TickCount64; }
                else if (Environment.TickCount64 - _progressSince > 15 * 60000)
                {
                    Skip(q.ID, 1800, $"\"{q.Name}\" hasn't moved on in 15 minutes (step {q.Step}); trying something else for a while.");
                    _progressKey = (0, 0);
                    continue;
                }
                if (DoStep(q)) return true;
            }

            // 2. Pick up a new one.
            if (_offer == null && _p.GetActiveDataQuests().Count < MaxActiveQuests && Environment.TickCount64 > _nextOfferScan)
            {
                _nextOfferScan = Environment.TickCount64 + 15000;
                _offer = FindOffer();
                if (_offer != null)
                {
                    _offerSince = Environment.TickCount64;
                    _talkStage = 0;
                    Say($"Going to {_offer.Value.npc.Name} for the quest \"{_offer.Value.quest.Name}\".");
                }
            }
            if (_offer != null) return DoOffer();
            return false;
        }

        private (GameNPC, DataQuest)? FindOffer()
        {
            (GameNPC, DataQuest)? best = null;
            int bestDist = int.MaxValue;
            var active = new HashSet<string>(_p.GetActiveDataQuests().Select(a => a.Name));
            foreach (var row in _allQuests)
            {
                if (row.StartRegionID != _p.CurrentRegionID && row.StartRegionID != 0)
                {
                    // Only if its giver really stands in this region.
                    var here = WorldMgr.GetNPCsByNameFromRegion(row.StartName, _p.CurrentRegionID, _p.Realm);
                    if (here == null || here.Length == 0) continue;
                }
                if (row.MinLevel > _p.Level || (row.MaxLevel > 0 && row.MaxLevel < _p.Level)) continue;
                if (row.StartType != (byte)DataQuest.eStartType.Standard && row.StartType != (byte)DataQuest.eStartType.AutoStart) continue;
                if (Skipped(row.ID) || active.Contains(row.Name) || !PlainQuest(row)) continue;
                foreach (var npc in WorldMgr.GetNPCsByNameFromRegion(row.StartName, _p.CurrentRegionID, _p.Realm) ?? Array.Empty<GameNPC>())
                {
                    if (npc == null || npc.ObjectState != GameObject.eObjectState.Active) continue;
                    var dq = npc.DataQuestList?.FirstOrDefault(d => d.ID == row.ID);
                    if (dq == null || !dq.CheckQuestQualification(_p)) continue;
                    // Prefer quests made for our level (more XP), then the closest giver.
                    int d = _p.GetDistanceTo(npc) + Math.Max(0, _p.Level - row.MinLevel) * 6000;
                    if (d < bestDist) { bestDist = d; best = (npc, dq); }
                }
            }
            return best;
        }

        private int _goQuestId;                 // the quest a GoTo is for (0 = none)
        private GameObject _goFailObj;
        private GameObject _goProgressObj;
        private int _goBest;
        private long _goBestAt;
        private long _goFailSince;

        private bool GoTo(GameObject o)
        {
            if (_p.IsWithinRadius(o, TalkDistance)) { if (_steed != null) Dismount(); _goFailObj = null; _goProgressObj = null; return true; }
            NoteWantMove();
            // A trip that doesn't get any closer (a border crossing that leads nowhere, walking back and forth):
            // after 4 minutes without getting 500 closer, drop that quest for an hour.
            int distNow = _p.GetDistanceTo(o);
            if (_goProgressObj != o) { _goProgressObj = o; _goBest = distNow; _goBestAt = Environment.TickCount64; }
            else if (distNow < _goBest - 500) { _goBest = distNow; _goBestAt = Environment.TickCount64; }
            else if (!_p.InCombat && Environment.TickCount64 - _goBestAt > 4 * 60000)
            {
                _goProgressObj = null;
                if (_goQuestId != 0) Skip(_goQuestId, 3600, $"Not getting any closer to {o.Name}; skipping that quest for an hour.");
                if (_offer.HasValue && _offer.Value.npc == o) _offer = null;
                StopDriving();
                return false;
            }
            bool ok = true;
            // Re-plan only when the target walked well away (wandering NPCs made him restart his route every step).
            if (!Traveling || Vector3.Distance(TripGoal, Pos(o)) > Math.Max(600, _p.GetDistanceTo(o) / 3)) ok = Travel(Pos(o));
            if (ok) { if (_goFailObj == o) _goFailObj = null; return false; }
            // No walkable route (behind a locked door, another floor, an island): don't force it.
            if (_goFailObj != o) { _goFailObj = o; _goFailSince = Environment.TickCount64; }
            else if (Environment.TickCount64 - _goFailSince > 20000)
            {
                _goFailObj = null;
                if (_goQuestId != 0) Skip(_goQuestId, 3600, $"No walkable way to {o.Name}; skipping that quest for an hour.");
                if (_offer.HasValue && _offer.Value.npc == o) _offer = null;
            }
            return false;
        }

        private bool DoOffer()
        {
            var (npc, dq) = _offer.Value;
            _goQuestId = dq.ID;
            if (npc.ObjectState != GameObject.eObjectState.Active) { _offer = null; return false; }
            if (_p.GetActiveDataQuests().Any(a => a.ID == dq.ID)) { Say($"Quest accepted: {dq.Name}."); _offer = null; return false; }
            if (Environment.TickCount64 - _offerSince > (_roadRide ? 10 : 4) * 60000)
            {
                Skip(dq.ID, 3600, $"Couldn't reach {npc.Name} for \"{dq.Name}\"; skipping it for an hour.");
                _offer = null;
                return false;
            }
            QuestState = "getting quest " + dq.Name;
            State = QuestState;
            if (!GoTo(npc)) return true;
            if (Environment.TickCount64 < _nextTalk) return true;
            _nextTalk = Environment.TickCount64 + (_talkStage == 3 ? RoundPauseMs : TalkGapMs);

            _p.TargetObject = npc;
            int stage = _talkStage++;
            if (stage >= 4 && stage < 8) stage -= 4; // a second, slower round before giving up
            else if (stage >= 8) stage = 4;
            switch (stage)
            {
                case 0:
                    npc.Interact(_p);
                    break;
                case 1:
                    if (!string.IsNullOrWhiteSpace(dq.DBDataQuest.AcceptText)) _p.Whisper(npc, dq.DBDataQuest.AcceptText);
                    break;
                case 2:
                case 3:
                    // Some givers want the conversation keywords first.
                    foreach (var kw in Keywords(dq.DBDataQuest.Description).Take(_talkStage == 3 ? 1 : 3))
                        _p.Whisper(npc, kw);
                    if (!string.IsNullOrWhiteSpace(dq.DBDataQuest.AcceptText)) _p.Whisper(npc, dq.DBDataQuest.AcceptText);
                    break;
                default:
                    Skip(dq.ID, 900, $"Couldn't get \"{dq.Name}\" from {npc.Name} after two slow tries; trying again later.");
                    _offer = null;
                    break;
            }
            return true;
        }

        private static IEnumerable<string> Keywords(string text)
        {
            if (string.IsNullOrEmpty(text)) yield break;
            foreach (Match m in Regex.Matches(text, @"\[([^\]]+)\]")) yield return m.Groups[1].Value;
        }

        private GameNPC FindNamed(string name, bool hostile)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            IEnumerable<GameNPC> found = WorldMgr.GetNPCsByNameFromRegion(name, _p.CurrentRegionID, hostile ? eRealm.None : _p.Realm) ?? Array.Empty<GameNPC>();
            if (!found.Any()) found = WorldMgr.GetNPCsByNameFromRegion(name, _p.CurrentRegionID, hostile ? _p.Realm : eRealm.None) ?? Array.Empty<GameNPC>();
            return found.Where(n => n != null && n.ObjectState == GameObject.eObjectState.Active && n.IsAlive)
                        .OrderBy(n => _p.GetDistanceTo(n)).FirstOrDefault();
        }

        private bool DoStep(DataQuest q)
        {
            _goQuestId = q.ID;
            string target = q.TargetName;
            switch (q.StepType)
            {
                case DataQuest.eStepType.Kill:
                case DataQuest.eStepType.KillFinish:
                {
                    var mob = FindNamed(target, true);
                    if (mob == null)
                    {
                        // Event monsters appear when we reach the spot: go to the quest marker.
                        var marker = ClassicQuests.MarkerFor(q.ID, q.Step);
                        if (marker != null && marker.Region == _p.CurrentRegionID)
                        {
                            var at = new Vector3(marker.X, marker.Y, marker.Z);
                            State = $"quest {q.Name}: going to where {target} appears";
                            if (Vector3.Distance(at, Pos(_p)) > 400) { if (!Traveling) Travel(at); return true; }
                            if (_steed != null) Dismount();
                            if (_waitQuest != q.ID) { _waitQuest = q.ID; _waitSince = Environment.TickCount64; _waitStepStarted = Environment.TickCount64; }
                            if (Environment.TickCount64 - _waitStepStarted > 360000)
                            {
                                _waitQuest = 0;
                                Skip(q.ID, 900, $"\"{q.Name}\": {target} still hasn't appeared after 6 minutes; coming back later.");
                                return false;
                            }
                            // Many classic quests say "kill the monsters there until it appears": fight what's around the spot.
                            var nearby = _p.GetNPCsInRadius(1500)
                                .Where(n => n != null && n.IsAlive && n.Realm == eRealm.None && !(n is GameSummonedPet) && !(n is GameTaxi)
                                            && Vector3.Distance(Pos(n), at) < 1200 && _p.GetConLevel(n) <= 1
                                            && GameServer.ServerRules.IsAllowedToAttack(_p, n, true))
                                .OrderBy(n => _p.GetDistanceTo(n)).FirstOrDefault();
                            if (nearby != null)
                            {
                                _waitSince = Environment.TickCount64; // still making progress
                                _target = nearby;
                                State = $"quest {q.Name}: clearing {nearby.Name} until {target} appears";
                                return true;
                            }
                            if (Environment.TickCount64 - _waitSince > 90000)
                            {
                                Skip(q.ID, 600, $"\"{q.Name}\": {target} didn't show up; coming back later.");
                                return false;
                            }
                            return true; // wait for it to show up
                        }
                        Skip(q.ID, 300, null);
                        return false;
                    }
                    int con = _p.GetConLevel(mob);
                    if (con >= 2 && !GroupBigEnoughFor(mob))
                    {
                        // Growing the group for this one; stay with the quest instead of skipping it.
                        if (_steed != null && _p.IsWithinRadius(mob, 3000)) Dismount();
                        State = $"quest {q.Name}: gathering helpers for {mob.Name} (level {mob.Level})";
                        return true;
                    }
                    if (_target == null || !_target.IsAlive) _target = mob;
                    State = $"quest {q.Name}: hunting {mob.Name}";
                    return true; // Think() fights _target
                }
                case DataQuest.eStepType.Interact:
                case DataQuest.eStepType.InteractFinish:
                {
                    var npc = FindNamed(target, false);
                    if (npc == null) { Skip(q.ID, 600, $"\"{q.Name}\": can't find {target}; skipping it for now."); return false; }
                    State = $"quest {q.Name}: talking to {npc.Name}";
                    if (!GoTo(npc)) return true;
                    if (Environment.TickCount64 < _nextTalk) return true;
                    _p.TargetObject = npc;
                    TrackTalk(q);
                    npc.Interact(_p);
                    // Some steps need several clicks (or a pause before the NPC is ready): click slowly, several times.
                    _talkStage++;
                    _nextTalk = Environment.TickCount64 + (_talkStage % 3 == 0 ? RoundPauseMs : TalkGapMs);
                    if (_talkStage >= 3 * TalkRounds) Skip(q.ID, 600, $"\"{q.Name}\": clicking {npc.Name} didn't move the quest on; trying again in 10 minutes.");
                    return true;
                }
                case DataQuest.eStepType.Whisper:
                case DataQuest.eStepType.WhisperFinish:
                {
                    var npc = FindNamed(target, false);
                    if (npc == null) { Skip(q.ID, 600, $"\"{q.Name}\": can't find {target}; skipping it for now."); return false; }
                    State = $"quest {q.Name}: talking to {npc.Name}";
                    if (!GoTo(npc)) return true;
                    if (Environment.TickCount64 < _nextTalk) return true;
                    _p.TargetObject = npc;
                    TrackTalk(q);
                    // The exact words the step listens for come first; then words in [brackets] from the quest texts.
                    var words = new List<string>();
                    if (!string.IsNullOrWhiteSpace(q.CurrentAdvanceText)) words.Add(q.CurrentAdvanceText);
                    words.AddRange(Keywords(q.CurrentTargetText).Concat(Keywords(q.CurrentStepText)));
                    words = words.Distinct(StringComparer.Ordinal).ToList();
                    // One round = click the NPC, then say each word, slowly. Up to TalkRounds rounds, with a pause between.
                    int perRound = 1 + words.Count;
                    int round = _talkStage / perRound, inRound = _talkStage % perRound;
                    if (round >= TalkRounds) { Skip(q.ID, 600, $"\"{q.Name}\": {npc.Name} didn't respond after {TalkRounds} slow tries; trying again in 10 minutes."); return false; }
                    if (inRound == 0) npc.Interact(_p);
                    else _p.Whisper(npc, words[inRound - 1]);
                    _talkStage++;
                    _nextTalk = Environment.TickCount64 + (_talkStage % perRound == 0 ? RoundPauseMs : TalkGapMs);
                    return true;
                }
                case DataQuest.eStepType.Deliver:
                case DataQuest.eStepType.DeliverFinish:
                case DataQuest.eStepType.Collect:
                case DataQuest.eStepType.CollectFinish:
                {
                    var npc = FindNamed(target, false);
                    if (npc == null) { Skip(q.ID, 600, $"\"{q.Name}\": can't find {target}; skipping it for now."); return false; }
                    string itemId = q.StepType is DataQuest.eStepType.Collect or DataQuest.eStepType.CollectFinish
                        ? (string.IsNullOrEmpty(q.DBDataQuest.CollectItemTemplate) ? q.CurrentStepItemTemplate : q.DBDataQuest.CollectItemTemplate)
                        : q.CurrentStepItemTemplate;
                    DbInventoryItem item = null;
                    if (!string.IsNullOrEmpty(itemId))
                        foreach (var id in itemId.Split('|', ';', ','))
                        {
                            item = _p.Inventory.GetFirstItemByID(id.Trim(), eInventorySlot.FirstBackpack, eInventorySlot.LastBackpack);
                            if (item != null) break;
                        }
                    State = $"quest {q.Name}: bringing something to {npc.Name}";
                    if (!GoTo(npc)) return true;
                    if (Environment.TickCount64 < _nextTalk) return true;
                    _nextTalk = Environment.TickCount64 + 2500;
                    _p.TargetObject = npc;
                    if (item == null)
                    {
                        // The NPC may hand it out again, or the step is really a conversation.
                        npc.Interact(_p);
                        if (_talkQuestId != q.ID) { _talkQuestId = q.ID; _talkStage = 0; }
                        if (++_talkStage > 3) { Skip(q.ID, q.DBDataQuest.MaxLevel > 0 && q.DBDataQuest.MaxLevel < _p.Level ? 43200 : 1800, $"\"{q.Name}\": I don't have the item {npc.Name} wants; skipping it for now."); return false; }
                        return true;
                    }
                    int stepBefore = q.Step;
                    _p.Notify(DOL.Events.GamePlayerEvent.GiveItem, _p, new DOL.Events.GiveItemEventArgs(_p, npc, item));
                    if (item.OwnerID != null && q.Step == stepBefore) npc.ReceiveItem(_p, item);
                    return true;
                }
            }
            return false;
        }

        private const int TalkGapMs = 5000;      // between clicks / words
        private const int RoundPauseMs = 15000;  // between rounds of tries
        private const int TalkRounds = 3;
        private int _talkStep = -1;

        /// <summary>Starts the talk counter over for a new quest or when the step moved on (progress).</summary>
        private void TrackTalk(DataQuest q)
        {
            if (_talkQuestId != q.ID || _talkStep != q.Step) { _talkQuestId = q.ID; _talkStep = q.Step; _talkStage = 0; }
        }

        private void TalkedTo(DataQuest q)
        {
            if (_talkQuestId != q.ID) { _talkQuestId = q.ID; _talkStage = 0; }
            if (++_talkStage > 4) Skip(q.ID, 900, $"\"{q.Name}\": talking didn't move the quest on; skipping it for now.");
        }

        public void QuestReport()
        {
            EnsureQuestCache();
            var active = _p.GetActiveDataQuests();
            Say($"{active.Count} quests in your journal.");
            foreach (var q in active)
                Say($" - {q.Name}: step {q.Step} ({q.StepType} {q.TargetName}){(Skipped(q.ID) ? " [skipped for now]" : "")}");
            var offer = FindOffer();
            Say(offer == null ? "No new quest I can do here right now." : $"Next quest to pick up: \"{offer.Value.Item2.Name}\" from {offer.Value.Item1.Name}.");
        }
    }
}
