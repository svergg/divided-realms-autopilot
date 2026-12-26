// Owner, 12/25: "i want my logged in character to go join raids and participate while i spectate; i want it to do everything
// it's supposed to".
// /autopilot raider on       - the character raids by itself with a companion raid of its own: bosses and trials (AutopilotTrials.cs)
// /autopilot raider bots     - a seat in a raid of the realm's bots instead; they take 15 minutes or more to gather
// /autopilot raider own      - only its own companion raids
// /autopilot raider skip     - leave this boss and take another
// /autopilot raider status | off
// /autopilot raider guild 45 | off  - guild members of that level and up come along on its own raids (default 45). The game lets only
//                              summoned companions into a raid of 40, so they come as parties of their own beside it.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using DOL.AI.Brain;
using DOL.GS.Commands;
using DOL.GS.PacketHandler;
using DOL.GS.Trials;

namespace DOL.GS.Autopilot
{
    public static class AutopilotRaider
    {
        private static readonly ConcurrentDictionary<string, AutopilotSession> On = new();
        private static readonly ConcurrentDictionary<string, ECSGameTimer> Timers = new();
        private const string Kept = "DR.Autopilot.Raider";

        private static void Say(GamePlayer p, string text) =>
            p.Out.SendMessage("[Autopilot] " + text, eChatType.CT_Important, eChatLoc.CL_SystemWindow);

        public static int GuildFrom = 45;      // 0: nobody
        /// <summary>Guild members who are along with this player now.</summary>
        public static IEnumerable<GameBot> Guests(GamePlayer p) => On.TryGetValue(p.InternalID, out var s) ? s.GuildAlong : Enumerable.Empty<GameBot>();

        public static void Command(GamePlayer p, string val, string val2)
        {
            On.TryGetValue(p.InternalID, out var s);
            if (val == "guild")
            {
                if (val2 == "off") GuildFrom = 0;
                else if (int.TryParse(val2, out int from)) GuildFrom = Math.Clamp(from, 1, 50);
                else if (val2 == "on") GuildFrom = 45;
                var all = p.Guild == null || p.Guild.IsStartingGuild ? new List<GameBot>() : AutonomousBotGuilds.OnlineMembers(p.Guild).Where(b => b != null).ToList();
                Say(p, GuildFrom == 0 ? "Guild members stay home." : $"Guild members of level {GuildFrom} and up come along on my own raids. Online now: {all.Count(b => b.Level >= GuildFrom)} of {all.Count}"
                    + (all.Count > 0 ? $", the highest is level {all.Max(b => b.Level)}." : "."));
                return;
            }
            if (val == "rvr-size")
            {
                if (int.TryParse(val2, out int many)) AutopilotRvr.Size = Math.Clamp(many, 4, 40);
                Say(p, $"RvR: {AutopilotRvr.Size} go, with you. /autopilot rvr size 8, 16 or 40");
                return;
            }
            switch (val)
            {
                case "off": Stop(p); Say(p, "Raider off. The character is yours again; fight mode is off too."); return;
                case "status": Say(p, s == null ? "Raider is off. /autopilot raider on" : "Raider: " + s.RaiderState); return;
                case "skip": if (s != null && AutopilotRvr.IsMode(s.RaiderMode)) s.WarSkip(); else if (s != null) s.RaiderSkip(); else Say(p, "Raider is off."); return;
                case "sell": if (s != null) s.RaiderSell(); else Say(p, "Raider is off. /autopilot tc lists your bags."); return;
                case "trial":
                    if (s == null)
                    {
                        if (val2 is null or "" or "list") { Say(p, "Trials on the roster: " + AutopilotTrialRoster.List()); return; }
                        if (p.Level < 50) { Say(p, "Trials need level 50."); return; }
                        s = Begin(p, "own");
                    }
                    s.RaiderTrial(val2);
                    return;
                case "rvr": case "rvr-hunt": case "rvr-all": case "on": case "bots": case "own": case "trials": case "bosses": case null: case "": break;
                default: Say(p, "/autopilot raider on, bots, own, trials, bosses, trial <number>, trial list, sell, skip, guild <level>, status or off."); return;
            }
            if (p.Level < 50) { Say(p, "Raids need level 50."); return; }
            Begin(p, AutopilotRvr.IsMode(val) || val is "bots" or "own" or "trials" or "bosses" ? val : "on");
        }

        private static AutopilotSession Begin(GamePlayer p, string mode)
        {
            Stop(p);
            var s = new AutopilotSession(p) { RaiderMode = mode };
            On[p.InternalID] = s;
            if (!AutopilotFight.IsOn(p)) AutopilotFight.Command(p, "on", null);
            Timers[p.InternalID] = new ECSGameTimer(p, _ =>
            {
                if (!On.TryGetValue(p.InternalID, out var mine) || mine != s) return 0;
                if (p.Client == null || p.Client.Player != p || p.ObjectState == GameObject.eObjectState.Deleted) { Stop(p); return 0; }
                if (p.ObjectState != GameObject.eObjectState.Active) return 1000;
                try { s.RaiderStep(); }
                catch (Exception e)
                {
                    AutopilotSession.LogEvent(p.Name, "Raider error: " + e);
                    if (++s.RaiderErrors > 20) { Say(p, "Raider stopped: too many errors. Tell Claude."); Stop(p); return 0; }
                    return 3000;
                }
                return s.Riding ? 200 : 1000;
            }, 1000);
            Say(p, "Raider on. Hands off the keys and watch. /autopilot raider status says what it is doing, /autopilot raider off gives the character back.");
            AutopilotSession.LogEvent(p.Name, "Raider on, mode: " + mode);
            return s;
        }

        public static bool IsOn(GamePlayer p) => On.ContainsKey(p.InternalID);

        public static void Stop(GamePlayer p)
        {
            if (Timers.TryRemove(p.InternalID, out var t)) t?.Stop();
            if (On.TryRemove(p.InternalID, out var s)) { s.WarStop(); s.GuildHome(); AutopilotFight.Stop(p); AutopilotRaid.Stop(p); }
        }

        public static void StopAll()
        {
            AppDomain.CurrentDomain.SetData(Kept, On.Select(x => x.Key + "|" + x.Value.RaiderMode).ToArray());
            foreach (var (_, t) in Timers) t?.Stop();
            foreach (var (_, s) in On) { s.WarStop(); s.GuildHome(); }
            Timers.Clear(); On.Clear();
        }

        /// <summary>After an update of these scripts: carry on for whoever had it on.</summary>
        public static void Resume()
        {
            var kept = AppDomain.CurrentDomain.GetData(Kept) as string[];
            AppDomain.CurrentDomain.SetData(Kept, null);
            if (kept == null) return;
            foreach (var client in ClientService.Instance.GetClients())
                if (client?.Player is GamePlayer p && kept.FirstOrDefault(k => k.StartsWith(p.InternalID + "|")) is string k2)
                    Begin(p, k2.Substring(p.InternalID.Length + 1));
        }

        // ---- raids of the realm's own bots (the game keeps these two for its invite box) ----
        private const BindingFlags Any = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly MethodInfo RaidsOf = typeof(AutonomousRealmRaid).GetMethod("RaidsOfRealm", Any);
        private static readonly MethodInfo Seat = typeof(AutonomousBotGroupCoordinator).GetMethod("TrySeatRaidGuest", Any);

        public static AutonomousRealmRaid.PlayerRaid[] BotRaids(eRealm realm) =>
            RaidsOf?.Invoke(null, new object[] { realm }) as AutonomousRealmRaid.PlayerRaid[] ?? Array.Empty<AutonomousRealmRaid.PlayerRaid>();

        public static bool TakeSeat(string id, GamePlayer p, out string why)
        {
            why = "not available in this version";
            if (Seat == null) return false;
            var args = new object[] { id, p, null };
            bool ok = (bool)Seat.Invoke(null, args);
            why = args[2] as string;
            return ok;
        }
    }

    public sealed partial class AutopilotSession
    {
        public string RaiderMode = "on";
        public int RaiderErrors;
        public string RaiderState { get; private set; } = "starting";

        private enum Leg { Choose, Fill, Prepare, Travel, Gather, Fight, Loot, Sell, TrialTravel, TrialGather, TrialFight }
        private Leg _leg = Leg.Choose;
        private long _legSince = Environment.TickCount64;
        private long _nextAsk, _nextJump, _nextOrder, _nextBuff, _stuckSince;
        private GameNPC _boss;
        private long _nextFill;
        private long _nextRegion = Environment.TickCount64 + 15000;     // not another change of region before this
        private ushort _seenRegion;
        private string _raidId;
        private Dictionary<string, long> _skipBoss => Remembered("boss");

        private int _jumps;
        private void Go(Leg leg) { _jumps = 0; _leg = leg; _legSince = Environment.TickCount64; }
        private long LegSeconds => (Environment.TickCount64 - _legSince) / 1000;

        private void Status(string text)
        {
            if (RaiderState == text) return;
            RaiderState = text;
            Say("Raider: " + text);
        }

        private void Order(string command) => ScriptMgr.HandleCommand(_p.Client, "&" + command);

        public void RaiderSkip()
        {
            if (_trialAt != null) { TrialFail("you asked for another"); return; }
            if (_boss != null) _skipBoss[_boss.Name] = Environment.TickCount64 + 45 * 60000;
            _boss = null;
            if (_p.Group != null && _p.Group.Leader == _p) Go(Leg.Choose);
            else Say("This is the bots' raid, they choose the boss. /autopilot raider own for your own raid.");
        }

        public void RaiderStep()
        {
            if (_seenRegion != _p.CurrentRegionID)
            {
                if (_seenRegion != 0) _nextRegion = Environment.TickCount64 + 60000;
                _seenRegion = _p.CurrentRegionID;
            }
            if (HandleDeath()) { RaiderState = "dead, waiting for a resurrection or a release"; return; }
            if (!AutopilotFight.IsOn(_p)) AutopilotFight.Command(_p, "on", null);
            if (_p.IsSitting && _p.InCombat) _p.Sit(false);

            if (AutopilotRvr.IsMode(RaiderMode)) { RvrStep(); return; }
            bool guest = _p.Group != null && _p.Group.Leader != _p;
            if (guest) { if (_guildParties.Count > 0) GuildHome(); GuestStep(); return; }
            if (_raidId != null)
            {
                // The bots' raid is over, or the party broke up.
                Say("The bots' raid is over.");
                _raidId = null;
                Go(Leg.Choose);
            }

            if (_leg == Leg.Choose && !OwnOnly && _trialWanted == null && TryBotRaid()) return;
            if (RaiderMode == "bots") return;
            OwnRaidStep();
            try { GuildThink(); }
            catch (Exception e) { LogEvent(_p.Name, "Guild party problem: " + e.GetBaseException().Message); _nextGuild = Environment.TickCount64 + 20000; }
        }

        // ---------------- a seat in the bots' raid ----------------

        /// <summary>True while there is a bot raid to wait for or join.</summary>
        private bool TryBotRaid()
        {
            long now = Environment.TickCount64;
            if (now < _nextAsk) { return RaiderMode == "bots"; }
            _nextAsk = now + 20000;
            if (_p.InCombat) return true;
            var raids = AutopilotRaider.BotRaids(_p.Realm);
            string why = null;
            foreach (var raid in raids.Where(r => !r.Started))
            {
                if (_p.Group != null)
                {
                    // Only our own helpers are in it: send them home, the bots' raid has its own people.
                    if (_p.Group.GetMembersInTheGroup().Any(m => m != _p && !(m is GameBot b && b.IsTemporaryGroupHelper))) break;
                    AutopilotRaid.Stop(_p);
                    Order("disband");
                    _nextAsk = now + 4000;
                    Status("sending my helpers home to join the raid on " + raid.Name);
                    return true;
                }
                if (AutopilotRaider.TakeSeat(raid.Id, _p, out why))
                {
                    _raidId = raid.Id;
                    Status($"joined the bots' raid on {raid.Name}. They gather at {raid.HubName} first; that can take 15 minutes or more");
                    return true;
                }
            }
            if (raids.Length == 0)
            {
                if (AutonomousRealmRaid.StartAutomaticForTest(_p.Realm, false, out string reason))
                {
                    Status("called for a raid of the realm's bots: " + reason);
                    _nextAsk = now + 10000;
                    return true;
                }
                why = reason;
            }
            else if (why is "no_party" or "no_seat")
            {
                _nextAsk = now + 15000;
                Status("a bot raid is forming, waiting for a party with room for me");
                return true;
            }
            else why ??= "their raid has already gone in";
            _nextAsk = now + (RaiderMode == "bots" ? 60000 : 600000);
            Status((RaiderMode == "bots" ? "no bot raid to join yet: " : "no bot raid to join, so I run my own: ") + why);
            return RaiderMode == "bots";
        }

        private void GuestStep()
        {
            var bots = Members.OfType<GameBot>().Where(b => b.IsAlive && b.ObjectState == GameObject.eObjectState.Active).ToList();
            if (_raidId == null) _raidId = "party";
            if (bots.Count == 0) { RaiderState = "waiting for the party to come back"; return; }
            var lead = bots.FirstOrDefault(b => b == _p.Group.LivingLeader) ?? bots.OrderBy(b => b.CurrentRegionID == _p.CurrentRegionID ? _p.GetDistanceTo(b) : int.MaxValue).First();

            // What the party fights, we fight.
            var target = PartyTarget(bots);
            if (target != null)
            {
                RaiderState = "fighting " + target.Name + " with the raid";
                if (_p.TargetObject is not GameNPC mine || !mine.IsAlive || !mine.InCombat || !Hostile(mine)) Select(target);
                Engage(_p.TargetObject as GameNPC ?? target);
                return;
            }
            KeepSelfBuffed();
            bool far = lead.CurrentRegionID != _p.CurrentRegionID || _p.GetDistanceTo(lead) > 450;
            RaiderState = far ? "catching up with " + lead.Name : "with the raid, following " + lead.Name;
            if (far && !_p.InCombat) JumpTo(lead);
        }

        private GameNPC PartyTarget(List<GameBot> bots) => bots
            .Select(b => b.TargetObject as GameNPC)
            .Where(n => n != null && n.CurrentRegionID == _p.CurrentRegionID && n.InCombat && Hostile(n) && _p.IsWithinRadius(n, 3500))
            .GroupBy(n => n).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();

        // ---------------- a raid of our own ----------------

        private int Alive => Members.Count(m => m.IsAlive);

        private void OwnRaidStep()
        {
            long now = Environment.TickCount64;
            int size = Members.Count;
            switch (_leg)
            {
                case Leg.Choose:
                    if (_p.InCombat) { PickTrial(); return; }
                    if (SellFirst()) return;
                    Go(Leg.Prepare);
                    return;

                case Leg.Fill:
                    // We are at the place already: the raid is called here, never taken through a change of region (SendHome says why).
                    if (_trialAt == null && Gone(_boss)) { Go(Leg.Choose); return; }
                    if (SmallRaid)
                    {
                        if (size >= SmallRaidSize) { AutopilotRaid.Stop(_p); TrimRaid(); Go(Leg.TrialGather); return; }
                        if (LegSeconds > 200 && size >= 8) { AutopilotRaid.Stop(_p); Go(Leg.TrialGather); return; }
                    }
                    if (size < 32 && LegSeconds < 240)
                    {
                        RaiderState = $"calling companions, {size} of {(SmallRaid ? SmallRaidSize : 40)}";
                        if (!AutopilotRaid.IsFilling(_p) && !_p.InCombat && now > _nextFill) { _nextFill = now + 20000; _nextBuff = 0; AutopilotRaid.Command(_p, "40"); Status("calling the raid here"); }
                        return;
                    }
                    if (size >= 32 && AutopilotRaid.IsFilling(_p) && LegSeconds < 240) return;
                    if (size < 16) { if (_trialAt != null) TrialFail("I couldn't get a raid together"); else Fail("I couldn't get a raid together"); return; }
                    Go(_trialAt != null ? Leg.TrialGather : Leg.Gather);
                    return;

                case Leg.Prepare:
                {
                    if (_p.InCombat) { if (LegSeconds > 600) Go(Leg.Choose); return; }
                    if (size - Alive > 0 && LegSeconds < 90)
                    {
                        RaiderState = $"getting the dead back up ({size - Alive})";
                        if (now > _nextOrder) { _nextOrder = now + 20000; Order("order rez"); }
                        return;
                    }
                    if (Rested() < 85 && LegSeconds < 150) { RaiderState = $"resting, the raid is at {Rested():0}% health"; return; }
                    if (PickTrial()) return;
                    _boss = RaiderMode == "trials" ? null : NextBoss();
                    if (_boss == null)
                    {
                        Status(RaiderMode == "trials" ? "no trial is left that I can do now; looking again in a minute" : "no boss is up that I can go to; looking again in a minute");
                        _trialsNow = true;
                        _legSince = now; _nextOrder = now + 60000; _nextAsk = Math.Min(_nextAsk, now + 60000);
                        if (!OwnOnly) Go(Leg.Choose);
                        return;
                    }
                    Order("defensive");
                    Status($"next boss: {_boss.Name} (level {_boss.Level}, {_boss.CurrentRegion.Description})");
                    Go(Leg.Travel);
                    return;
                }

                case Leg.Travel:
                    if (Gone(_boss)) { Go(Leg.Choose); return; }
                    if (_p.CurrentRegionID == _boss.CurrentRegionID && _p.IsWithinRadius(_boss, 4500)) { Select(null); _nextJump = now + 5000; Go(Leg.Fill); return; }
                    if (_p.InCombat && LegSeconds < 60) return;
                    if (now < _nextJump) return;
                    if (_boss.CurrentRegionID != _p.CurrentRegionID && now < _nextRegion)
                    {
                        _legSince = now;
                        RaiderState = $"resting before the trip to {_boss.Name}, {(_nextRegion - now) / 1000} s to go";
                        return;
                    }
                    if (_boss.CurrentRegionID != _p.CurrentRegionID && AutopilotRaid.SendHome(_p)) { _legSince = now; _nextJump = now + 4000; return; }
                    if (_jumps >= 5) { Fail("I couldn't get there"); return; }     // tries, not time: a fight on the way used the time up (1.8, 12/25)
                    _nextJump = now + 8000;
                    _jumps++;
                    AutopilotRaid.GoToBoss(_p, _boss.Name);
                    return;

                case Leg.Gather:
                {
                    if (Gone(_boss)) { Go(Leg.Choose); return; }
                    int near = Members.Count(m => m.IsAlive && m.CurrentRegionID == _p.CurrentRegionID && _p.IsWithinRadius(m, 2500));
                    RaiderState = $"gathering for {_boss.Name}: {near} of {size} here, {Rested():0}% health";
                    if (_p.InCombat) { if (LegSeconds > 240) Go(Leg.Fight); return; }     // adds: fight mode and the raid deal with them
                    if (now > _nextBuff) { _nextBuff = now + 15 * 60000; Order("buffme group"); return; }
                    if (LegSeconds < 20) return;
                    if (near < size * 0.8 && LegSeconds < 90) return;
                    if (Rested() < 85 && LegSeconds < 120) return;
                    if (near < 12) { Fail("too few of the raid made it here"); return; }
                    Status($"pulling {_boss.Name}");
                    Order("aggressive");
                    Select(_boss);
                    _nextOrder = now + 2000;
                    _stuckSince = 0;
                    Go(Leg.Fight);
                    return;
                }

                case Leg.Fight:
                {
                    if (_boss == null) { Go(Leg.Choose); return; }
                    if (!_boss.IsAlive)
                    {
                        Status($"{_boss.Name} is dead after {LegSeconds / 60} minutes and {LegSeconds % 60} seconds!");
                        _skipBoss[_boss.Name] = now + 60 * 60000;
                        _bossesInRow++;
                        Go(Leg.Loot);
                        return;
                    }
                    RaiderState = $"fighting {_boss.Name}: {_boss.HealthPercent}% health, {Alive} of {size} of us standing";
                    if (Gone(_boss)) { Fail("the boss left"); return; }
                    if (Alive < Math.Max(4, size / 6)) { Fail("the raid was beaten"); return; }
                    if (LegSeconds > 25 * 60) { Fail("it took too long"); return; }
                    // Nobody has got him to fight, or he went back home.
                    if (!_boss.InCombat)
                    {
                        if (_stuckSince == 0) _stuckSince = now;
                        if (now - _stuckSince > 90000) { Fail("he won't fight us"); return; }
                        if (now > _nextOrder && _p.IsWithinRadius(_boss, 3500)) { _nextOrder = now + 10000; Select(_boss); Order("pull"); }
                    }
                    else _stuckSince = 0;
                    var t = _p.TargetObject as GameNPC;
                    if (t == null || !t.IsAlive || !Hostile(t)) { Select(_boss); t = _boss; }
                    if (now > _nextOrder && _boss.InCombat && size - Alive >= 3) { _nextOrder = now + 45000; Order("order rez"); }
                    Engage(t);
                    if (_boss.InCombat) BringStragglers(t, now);
                    return;
                }

                case Leg.Sell:
                    RaiderState = "selling at the Realm Exchange";
                    if (AutopilotExchange.IsBusy(_p) && LegSeconds < 120) return;
                    Go(Leg.Choose);
                    return;

                case Leg.TrialTravel:
                case Leg.TrialGather:
                case Leg.TrialFight:
                    TrialStep();
                    return;

                case Leg.Loot:
                    RaiderState = "picking up and resting";
                    _boss = null;
                    if (_p.InCombat && LegSeconds < 120) return;
                    if (LegSeconds > 5 && now > _nextOrder) { _nextOrder = now + 10000; if (!_p.InCombat) Order("order rez"); }
                    if (LegSeconds < 35) return;
                    Go(Leg.Choose);
                    return;
            }
        }

        private void Fail(string why)
        {
            if (_boss != null) _skipBoss[_boss.Name] = Environment.TickCount64 + 60 * 60000;
            Status($"giving up on {_boss?.Name ?? "this boss"} for an hour: {why}");
            Order("order regroup");
            _boss = null;
            _bossesInRow++;
            Select(null);
            Go(Leg.Choose);
        }

        private static bool Gone(GameNPC n) => n == null || (!n.IsAlive || n.ObjectState != GameObject.eObjectState.Active || (n.Flags & GameNPC.eFlags.FLYING) != 0);

        private double Rested()
        {
            var alive = Members.Where(m => m.IsAlive).ToList();
            return alive.Count == 0 ? 0 : alive.Average(m => m.HealthPercent);
        }

        /// <summary>The easiest boss that is up, quiet and not beaten or given up on lately.</summary>
        private GameNPC NextBoss()
        {
            long now = Environment.TickCount64;
            return AutopilotRaid.Bosses(_p)
                .Where(n => n.Level <= 82 && !Gone(n) && !n.InCombat && !(_skipBoss.TryGetValue(n.Name, out long until) && until > now))
                .GroupBy(n => n.Name).Select(g => g.First())
                // Bosses in the place we are in come first: every change of region puts 40 companions back into the world at once,
                // and one of those took the game client down (12/25, 05:35).
                .OrderBy(n => n.Level + (n.CurrentRegionID == _p.CurrentRegionID ? 0 : 8)).ThenBy(_ => Random.Shared.Next()).FirstOrDefault();
        }

        // ---------------- both ----------------

        private void Select(GameNPC n)
        {
            if (_p.TargetObject == n) return;
            _p.TargetObject = n;
            _p.Out.SendChangeTarget(n);
        }

        /// <summary>Into casting range and in view; fight mode does the rest.</summary>
        private void Engage(GameNPC t)
        {
            if (t == null || _p.IsCasting || Environment.TickCount64 < _nextJump) return;
            int d = _p.GetDistanceTo(t);
            bool melee = MeleeClass();
            bool roof = Math.Abs(_p.Z - t.Z) > 600;      // on top of the building he is in (see LandingBy)
            // A weapon reaches 128; from 150 away a Valkyrie swung at the air until the monster died (12/25 18:12).
            if (d > (melee ? 115 : 1400) || roof)
            {
                long at = Environment.TickCount64;
                if (_farFrom != t) { _farFrom = t; _farSince = at; }
                _nextJump = at + (melee && !roof && d < 1000 ? 1300 : 3500);
                if (at - _farSince > (roof ? 1500 : melee ? 2400 : 5000)) { _farSince = at; GetNear(t, melee); }
                else StepTowards(t, melee ? 65 : 1200);
                return;
            }
            _farFrom = null;
            if (melee) return;
            long nothing = AutopilotFight.NothingLands(_p);
            if (nothing > _movedFor)
            {
                _movedFor = nothing;
                _nextJump = Environment.TickCount64 + 3500;
                GetNear(t, false, 700);
                return;
            }
            // In range but the game says there is something in the way: a few steps closer.
            if (_p.TargetObject == t && !_p.TargetInView)
            {
                if (_blockedSince == 0) _blockedSince = Environment.TickCount64;
                if (Environment.TickCount64 - _blockedSince > 4000 && d > 450)
                {
                    _blockedSince = 0; _nextJump = Environment.TickCount64 + 3500;
                    StepTowards(t, Math.Max(350, d - 350));
                }
            }
            else _blockedSince = 0;
        }
        private long _blockedSince;
        private long _movedFor;
        private GameNPC _farFrom;
        private long _farSince;

        /// <summary>The straight way didn't bring us any closer (no walking map there; she stood 2200 away from Kirkleis for a whole fight,
        /// 12/25 06:20): any walkable spot around him, else beside a companion who fights him, else right beside him.</summary>
        private void GetNear(GameNPC t, bool melee, int most = 1100)
        {
            var to = Pos(t);
            foreach (int r in melee ? new[] { 65, 90 }.AsEnumerable() : new[] { 1100, 800, 500, 300 }.Where(x => x <= most))
                for (int k = 0, first = Random.Shared.Next(12); k < 12; k++)
                {
                    double a = Math.PI * 2 * (k + first) / 12;
                    var spot = SafeDestination(to + new System.Numerics.Vector3((float)Math.Cos(a) * r, (float)Math.Sin(a) * r, 0));
                    if (!spot.HasValue) continue;
                    float off = System.Numerics.Vector3.Distance(spot.Value, to);
                    if (off > (melee ? 108 : 1350) || Math.Abs(spot.Value.Z - to.Z) > 350) continue;
                    PutAt(spot.Value.X, spot.Value.Y, spot.Value.Z, t);
                    return;
                }
            var friend = Members.OfType<GameBot>().Where(b => b.IsAlive && b.CurrentRegionID == t.CurrentRegionID && b.IsWithinRadius(t, melee ? 105 : 1300))
                .OrderByDescending(b => b.GetDistanceTo(t)).FirstOrDefault();
            if (friend != null) PutAt(friend.X, friend.Y, friend.Z, t);
            else PutAt(t.X + (melee ? 65 : 120), t.Y, t.Z, t);
        }

        private void PutAt(float x, float y, float z, GameObject face)
        {
            if (_p.IsSitting) _p.Sit(false);
            _p.MoveTo(_p.CurrentRegionID, (int)x, (int)y, (int)z + 30, _p.GetHeading(face.X, face.Y));
            _footPos = Pos(_p);
            _settleUntil = Environment.TickCount64 + 700;
        }

        private void JumpTo(GameLiving lead)
        {
            long now = Environment.TickCount64;
            if (now < _nextJump || _p.IsCasting) return;
            _nextJump = now + 4000;
            if (_p.IsSitting) _p.Sit(false);
            double a = Random.Shared.NextDouble() * Math.PI * 2;
            int x = lead.X + (int)(Math.Cos(a) * 130), y = lead.Y + (int)(Math.Sin(a) * 130), z = lead.Z;
            var nav = PathfindingProvider.Instance;
            if (lead.CurrentZone != null && nav.IsAvailable && nav.HasNavmesh(lead.CurrentZone))
            {
                var spot = nav.GetClosestPoint(lead.CurrentZone, new System.Numerics.Vector3(x, y, z), 120, 120, 200, nav.DefaultFilters);
                if (spot.HasValue) { x = (int)spot.Value.X; y = (int)spot.Value.Y; z = (int)spot.Value.Z; }
                else { x = lead.X; y = lead.Y; }
            }
            _p.MoveTo(lead.CurrentRegionID, x, y, z + 5, lead.Heading);
        }

        // ---------------- guild members beside our own raid ----------------

        private readonly List<(Group group, eAutonomousObjectiveKind kind)> _guildParties = new();
        private readonly Dictionary<GameBot, long> _guildDead = new();
        private readonly List<GameBot> _guildIn = new();
        private long _nextGuild, _nextGuildJoin;
        public IReadOnlyList<GameBot> GuildAlong { get { lock (_guildIn) return _guildIn.ToArray(); } }

        private void GuildThink()
        {
            long now = Environment.TickCount64;
            if (now < _nextGuild) return;
            _nextGuild = now + 2000;
            var along = GuildAlong;
            if (AutopilotRaider.GuildFrom == 0 || _p.Guild is not { IsStartingGuild: false }) { if (along.Count > 0) GuildHome(); return; }

            foreach (var b in along)
            {
                var party = _guildParties.FirstOrDefault(g => g.group == b.Group);
                if (b.ObjectState != GameObject.eObjectState.Active || b.Group == null || party.group == null) { GuildLeave(b); continue; }
                if (AutonomousObjectiveAssignments.KindFor(b) != party.kind) { GuildLeave(b); continue; }   // the server would break up the whole party
                if (b.IsAlive) { _guildDead.Remove(b); continue; }
                if (!_guildDead.TryGetValue(b, out long at)) _guildDead[b] = now;
                else if (now - at > 90000) { _crewSkip[b.Name] = now + 10 * 60000; GuildLeave(b); }
            }
            _guildParties.RemoveAll(g => g.group.MemberCount == 0 || GuildAlong.All(b => b.Group != g.group));

            // Come along between fights.
            if (_leg is Leg.Prepare or Leg.Gather && !_p.InCombat && now >= _nextGuildJoin)
            {
                _nextGuildJoin = now + 6000;
                foreach (var job in CrewPool().Where(b => b.Level >= AutopilotRaider.GuildFrom && b.Level <= 50)
                             .GroupBy(b => AutonomousObjectiveAssignments.KindFor(b)).OrderByDescending(g => g.Count()))
                {
                    foreach (var b in job.OrderByDescending(CrewHealer).ThenByDescending(CrewTank).ThenByDescending(b => b.Level).Take(8))
                    {
                        if (GuildAlong.Count >= 24) break;
                        GuildJoin(b, job.Key, now);
                    }
                }
            }

            bool settled = _leg is Leg.Prepare or Leg.Gather or Leg.Fight or Leg.Loot or Leg.TrialGather or Leg.TrialFight;
            int i = 0;
            foreach (var b in GuildAlong)
            {
                i++;
                if (!b.IsAlive || b.InCombat || !settled) continue;
                if (b.CurrentRegionID != _p.CurrentRegionID || !_p.IsWithinRadius(b, 1200))
                {
                    var at = SafeDestination(Pos(_p) + new System.Numerics.Vector3((float)Math.Cos(i) * 170, (float)Math.Sin(i) * 170, 0)) ?? Pos(_p);
                    b.StopFollowing();
                    b.MoveTo(_p.CurrentRegionID, (int)at.X, (int)at.Y, (int)at.Z, _p.Heading);
                    PlayerBotStay.Release(new[] { b });
                }
                else if (_leg == Leg.Fight && _boss != null && _boss.IsAlive && _boss.InCombat)
                {
                    PlayerBotStay.Release(new[] { b });
                    if (b.Brain is BotBrain { HasAggro: false } brain && b.IsWithinRadius(_boss, 3500)) brain.ForceAddToAggroList(_boss, 1);
                }
                else if (_leg == Leg.TrialFight && _p.TargetObject is TrialMob foe && foe.IsAlive && foe.InCombat)
                {
                    PlayerBotStay.Release(new[] { b });
                    if (b.Brain is BotBrain { HasAggro: false } brain && b.IsWithinRadius(foe, 3500)) brain.ForceAddToAggroList(foe, 1);
                }
                else if (!PlayerBotStay.IsHeld(b)) PlayerBotStay.Hold(_p, new[] { b });
            }
        }

        private void GuildJoin(GameBot b, eAutonomousObjectiveKind kind, long now)
        {
            if (string.IsNullOrEmpty(b.TempProperties.GetProperty<string>(HomeKey)))
                b.TempProperties.SetProperty(HomeKey, $"{b.CurrentRegionID},{b.X},{b.Y},{b.Z}");
            var party = _guildParties.FirstOrDefault(g => g.kind == kind && g.group.MemberCount is > 0 and < 8);
            if (party.group == null)
            {
                party = (new Group(b), kind);
                GroupMgr.AddGroup(party.group);
                _guildParties.Add(party);
            }
            if (!party.group.AddMember(b)) { _crewSkip[b.Name] = now + 10 * 60000; return; }
            if (!b.EnterPlayerLedGroup(_p)) { party.group.RemoveMember(b); _crewSkip[b.Name] = now + 10 * 60000; return; }
            b.Stance = eBotStance.Auto;
            lock (_guildIn) _guildIn.Add(b);
            Say($"{b.Name} of the guild comes along (level {b.Level} {ClassOfBot(b)}).");
        }

        private void GuildLeave(GameBot b)
        {
            lock (_guildIn) _guildIn.Remove(b);
            _guildDead.Remove(b);
            try
            {
                PlayerBotStay.Release(new[] { b });
                if (b.Group != null && _guildParties.Any(g => g.group == b.Group)) b.Group.RemoveMember(b);
                if (b.PlayerGroupLeader == _p && b.Group != _p.Group) b.LeavePlayerLedGroup();
                var home = b.TempProperties.GetProperty<string>(HomeKey)?.Split(',');
                b.TempProperties.RemoveProperty(HomeKey);
                if (b.IsAlive && b.ObjectState == GameObject.eObjectState.Active && b.Group == null && home?.Length == 4)
                    b.MoveTo(ushort.Parse(home[0]), int.Parse(home[1]), int.Parse(home[2]), int.Parse(home[3]), b.Heading);
            }
            catch (Exception e) { LogEvent(_p?.Name, $"{b.Name} couldn't be sent home: {e.GetBaseException().Message}"); }
        }

        /// <summary>Everybody of the guild back to where they were.</summary>
        public void GuildHome()
        {
            foreach (var b in GuildAlong) GuildLeave(b);
            _guildParties.Clear();
        }

        private void KeepSelfBuffed()
        {
            if (_p.InCombat || Environment.TickCount64 < _nextBuff) return;
            _nextBuff = Environment.TickCount64 + 15 * 60000;
            Order("buffme");
        }
    }
}
