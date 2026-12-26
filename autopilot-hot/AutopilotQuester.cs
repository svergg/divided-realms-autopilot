// Owner, 12/25: "i want him quested not boosted". /autopilot quester on: the character levels the ordinary way. Quests for his level
// come first, monsters of his level in between; a group of his own level comes along. Nothing is given away. Goes on after a
// script update or a new login, until /autopilot quester off or /autopilot off.
// bars\found-guild.txt ("Name=Guild name") founds a guild once, with that character as its leader.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;

namespace DOL.GS.Autopilot
{
    public static class AutopilotQuester
    {
        private const int Party = 8;
        private static ECSGameTimer _timer;
        private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, long> Seen = new(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> Started = new(StringComparer.OrdinalIgnoreCase);
        private static string Dir => Path.Combine(AppContext.BaseDirectory, "autopilot-hot", "bars");
        private static string List => Path.Combine(Dir, "quester.txt");
        private static string Found => Path.Combine(Dir, "found-guild.txt");

        public static void Start()
        {
            try { if (File.Exists(List)) foreach (var n in File.ReadAllLines(List)) if (n.Trim().Length > 0) Names.Add(n.Trim()); } catch { }
            _timer = new ECSGameTimer(null, Tick, 5000);
        }

        public static void Stop() { _timer?.Stop(); _timer = null; }

        private static void Save() { Directory.CreateDirectory(Dir); File.WriteAllLines(List, Names); }

        public static string Command(GamePlayer p, string arg)
        {
            if (arg == "on") { Names.Add(p.Name); Save(); Begin(p); return "Questing on: quests first, monsters of your level in between, a group of your own level. /autopilot quester off to stop."; }
            if (arg == "off") { Off(p); if (AutopilotRegistry.Sessions.TryGetValue(p.InternalID, out var s) && s.Running) s.Stop("questing is off."); return "Questing off."; }
            return $"Questing is {(Names.Contains(p.Name) ? "on" : "off")}. /autopilot quester on or off";
        }

        /// <summary>He goes out to the monsters and quests himself; nothing is called to him. Also after a reload.</summary>
        public static void Settings()
        {
            AutopilotSession.QuestsEnabled = true;
            AutopilotSession.WavesOn = false;
            AutopilotSession.GroupTarget = Party;
        }

        public static bool IsOn(GamePlayer p) => p != null && Names.Contains(p.Name);
        public static void Off(GamePlayer p) { if (Names.Remove(p.Name)) Save(); }

        private static void Begin(GamePlayer p)
        {
            if (AutopilotRegistry.Sessions.TryGetValue(p.InternalID, out var old) && old.Running) old.Stop(null);
            Started.Add(p.Name);
            AutopilotSession.QuestsEnabled = true;
            AutopilotSession.GroupTarget = Party;
            AutopilotSession.WavesOn = false;            // no monsters called to him: he goes out to them
            AutopilotFight.Stop(p);
            if (PlayerSpeed.Get(p) == null) PlayerSpeed.Set(p, PlayerSpeed.DefaultRun, PlayerSpeed.DefaultSwim);
            AutopilotRegistry.For(p).Start(2500, false);
            AutopilotSession.LogEvent(p.Name, $"Questing on, level {p.Level}.");
        }

        private static int Tick(ECSGameTimer t)
        {
            var online = ClientService.Instance.GetClients().Select(c => c?.Player).Where(x => x != null && x.ObjectState == GameObject.eObjectState.Active).ToList();
            try { FoundGuild(online); } catch (Exception e) { AutopilotSession.LogEvent("-", "Founding the guild failed: " + e.GetBaseException().Message); }
            long now = Environment.TickCount64;
            foreach (var gone in Started.Where(n => !online.Any(p => p.Name.Equals(n, StringComparison.OrdinalIgnoreCase))).ToList()) { Started.Remove(gone); Seen.Remove(gone); }
            foreach (var p in online.Where(p => Names.Contains(p.Name) && !Started.Contains(p.Name)))
            {
                if (!Seen.TryGetValue(p.Name, out long at)) { Seen[p.Name] = now; continue; }
                if (now - at < 8000 || !p.IsAlive || p.InCombat || AutopilotRaider.IsOn(p)) continue;
                try { Begin(p); } catch (Exception e) { AutopilotSession.LogEvent(p.Name, "Questing did not start: " + e.GetBaseException().Message); Started.Add(p.Name); }
            }
            return 5000;
        }

        private static void FoundGuild(List<GamePlayer> online)
        {
            if (!File.Exists(Found)) return;
            var x = File.ReadAllText(Found).Trim().Split('=', 2);
            if (x.Length != 2) { File.Delete(Found); return; }
            var p = online.FirstOrDefault(q => q.Name.Equals(x[0].Trim(), StringComparison.OrdinalIgnoreCase));
            if (p == null) return;
            string name = x[1].Trim();
            File.Delete(Found);                                   // once, whatever comes of it
            AutopilotSession.LogEvent(p.Name, "Guild: " + Make(p, name));
        }

        private static string Make(GamePlayer p, string name)
        {
            if (p.Guild != null && !p.Guild.IsStartingGuild) return $"nothing done, already in {p.Guild.Name}.";
            if (GuildMgr.DoesGuildExist(name)) return $"nothing done, there is a guild called {name}.";
            if (p.Guild != null && !p.Guild.RemovePlayer(p.Name, p)) return "he could not leave the starter guild.";
            var guild = GuildMgr.CreateGuild(p.Realm, name, p);
            if (guild == null) return "the server would not create it.";
            if (!guild.AddPlayer(p, guild.GetRankByID(0))) return "created, but joining it failed.";
            guild.SaveIntoDatabase();
            p.Out.SendUpdatePlayer();
            p.SaveIntoDatabase();
            p.Out.SendMessage($"[Autopilot] Your guild {guild.Name} is founded and you are its guild master.", PacketHandler.eChatType.CT_Important, PacketHandler.eChatLoc.CL_SystemWindow);
            return $"{guild.Name} founded in {p.Realm}; {p.Name} leads it (rank {p.GuildRank?.RankLevel}).";
        }
    }

    // Owner, 12/25: "make it a only troll group and keep it that way". /autopilot trolls on | off, kept per character in bars\trolls.txt.
    public sealed partial class AutopilotSession
    {
        private static readonly string[] TrollClasses = { "warrior", "shaman", "skald", "thane", "savage", "berserker", "bonedancer" };
        private static HashSet<string> _trollLeaders;
        private static string TrollFile => Path.Combine(AppContext.BaseDirectory, "autopilot-hot", "bars", "trolls.txt");
        private static HashSet<string> TrollLeaders => _trollLeaders ??= new HashSet<string>(File.Exists(TrollFile)
            ? File.ReadAllLines(TrollFile).Select(l => l.Trim()).Where(l => l.Length > 0) : Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        private bool OnlyTrolls => _p.Realm == eRealm.Midgard && TrollLeaders.Contains(_p.Name);

        public static string Trolls(GamePlayer p, string arg)
        {
            if (p.Realm != eRealm.Midgard) return "Only Midgard has trolls.";
            if (arg == "on") TrollLeaders.Add(p.Name); else if (arg == "off") TrollLeaders.Remove(p.Name);
            if (arg is "on" or "off") File.WriteAllLines(TrollFile, TrollLeaders);
            return TrollLeaders.Contains(p.Name) ? "Trolls only: every helper I call for you is a troll." : "Helpers of any race.";
        }

        /// <summary>A helper who is no troll goes home, between fights.</summary>
        private void KeepTrollsOnly()
        {
            if (!OnlyTrolls || _p.InCombat) return;
            foreach (var b in Members.OfType<GameBot>().Where(b => b.IsTemporaryGroupHelper && b.Owner == _p && !b.InCombat && b.Race != (short)eRace.Troll).ToList())
            {
                LogEvent(_p.Name, $"{b.Name} is no troll and goes home.");
                try { _p.Group?.RemoveMember(b); b.Delete(); } catch (Exception e) { LogEvent(_p.Name, "He would not go: " + e.Message); }
            }
        }

        /// <summary>The same as /spawn, only that /spawn draws the race by lot.</summary>
        private void CallHelper(string name)
        {
            if (!OnlyTrolls || !Commands.TemporaryGroupClassCatalog.TryResolve(_p.Realm, name, out var cls))
            {
                new Commands.SpawnTemporaryGroupBotCommandHandler().OnCommand(_p.Client, new[] { "&spawn", name });
                return;
            }
            if (_p.Group != null && _p.Group.MemberCount >= _p.Group.MaximumMemberCount) return;
            AutonomousBotIdentityGenerator.Identity who = default;
            bool found = false;
            for (int i = 0; i < 400 && !found; i++)
            {
                who = AutonomousBotIdentityGenerator.GenerateForClass(_p.Realm, i % 2 == 0 ? eGender.Male : eGender.Female, cls, forPlayer: true);
                found = who.Race == eRace.Troll;
            }
            if (!found) { LogEvent(_p.Name, $"No troll can be a {name}."); return; }
            var helper = new GameBot(_p, (byte)cls, who.Name, (byte)who.Race, (byte)who.Gender, temporaryGroupHelper: true, equipmentLevel: _p.Level, chosenSpec: null);
            double a = Random.Shared.NextDouble() * Math.PI * 2;
            var here = Pos(_p);
            var at = PathfindingProvider.Instance.GetMoveAlongSurface(_p.CurrentZone, here, here + new System.Numerics.Vector3((float)Math.Cos(a) * 150, (float)Math.Sin(a) * 150, 0),
                PathfindingProvider.Instance.DefaultFilters) ?? here;
            helper.X = (int)at.X; helper.Y = (int)at.Y; helper.Z = (int)at.Z; helper.Heading = _p.Heading; helper.CurrentRegionID = _p.CurrentRegionID;
            if (!helper.AddToWorld()) { helper.Delete(); return; }
            if (_p.Group == null) { var g = new Group(_p); GroupMgr.AddGroup(g); g.AddMember(_p); }
            if (!_p.Group.AddMember(helper)) { helper.Delete(); return; }
            helper.EnterPlayerLedGroup(_p);
            helper.Follow(_p, BotManager.FOLLOW_DISTANCE, BotManager.MAX_FOLLOW_DISTANCE);
            if (helper.Brain is DOL.AI.Brain.BotBrain brain) brain.FSM.SetCurrentState(eFSMStateType.FOLLOW);
        }
    }

    // Owner, 12/25: "instead of using the horse why dont you use a skald with fast travel". The server cannot move a player's legs, but
    // the game client can: with /follow on he runs after his Skald, and the Skald is ours to steer. No follow, no harm: then the horse.
    public sealed partial class AutopilotSession
    {
        public static bool FollowSkald = true;
        private GameBot _guide;
        private bool _onFoot;                   // he has been seen running after the Skald
        private long _guideSince, _noGuideUntil, _behindSince;
        private Vector2 _guideStart;
        private bool _guideWaits;
        private static int _noFollow;           // times nobody pressed FOLLOW
        private float _guideBest;

        public string SkaldNow()
        {
            _noGuideUntil = 0; _guideWaitSince = 0; _noFollow = 0;
            _wantFootUntil = Environment.TickCount64 + 60000;
            if (_steed != null && FollowSkald && _roadRide) Dismount();
            var s = Members.OfType<GameBot>().FirstOrDefault(IsGuide);
            if (s != null) { _p.TargetObject = s; _p.Out.SendChangeTarget(s); }
            return !FollowSkald ? "By horse." : s == null ? "No Skald in the group; by horse until one comes." : $"On foot behind {s.Name}: press FOLLOW when he is your target.";
        }

        private static bool IsGuide(GameBot b) => b.IsAlive && ClassOfBot(b) == eCharacterClass.Skald;

        /// <summary>On foot he does not climb on a horse because the Skald is still busy with a fight: he waits for him a little.</summary>
        private bool WaitForGuide()
        {
            if (!FollowSkald || !_onFoot && Environment.TickCount64 > _wantFootUntil || _guide != null || _steed != null || _p.IsSwimming) return false;
            long now = Environment.TickCount64;
            var s = Members.OfType<GameBot>().FirstOrDefault(b => IsGuide(b) && b.Owner == _p && b.CurrentRegionID == _p.CurrentRegionID);
            bool busy = s != null && (s.InCombat || _p.InCombat || s.StowedForRide || !s.IsWithinRadius(_p, 900));
            if (!busy) { _guideWaitSince = 0; return false; }
            if (_guideWaitSince == 0) _guideWaitSince = now;
            if (now - _guideWaitSince > 25000) { if (now - _guideWaitSince > 60000) _guideWaitSince = 0; return false; }
            return true;
        }
        private long _guideWaitSince, _wantFootUntil = Environment.TickCount64 + 60000;     // a session starts on foot, if there is a Skald

        private bool TakeGuide(Vector3 dest)
        {
            long now = Environment.TickCount64;
            if (!FollowSkald || _steed != null || _p.InCombat || _p.IsSwimming || now < _noGuideUntil) return false;
            var s = _guide ?? Members.OfType<GameBot>().FirstOrDefault(b => IsGuide(b) && b.Owner == _p && b.CurrentRegionID == _p.CurrentRegionID && !b.StowedForRide && b.IsWithinRadius(_p, 900));
            if (s == null || s.InCombat || !_onFoot && Vector3.Distance(Pos(_p), dest) < 2500) return false;
            if (_p.IsSitting) _p.Sit(false);
            if (_guide == null)
            {
                _guide = s; _guideWaits = false; _behindSince = now;
                _guideSince = now; _guideStart = new(_p.X, _p.Y); _guideBest = float.MaxValue;
                _p.TargetObject = s;
                _p.Out.SendChangeTarget(s);
                if (!_onFoot) Say($"{s.Name} leads the way: press FOLLOW and we run behind him.");
            }
            if (s.Brain is DOL.AI.Brain.BotBrain brain) brain.FSM.SetCurrentState(eFSMStateType.PASSIVE);
            return true;
        }

        private void LetGuideGo()
        {
            var s = _guide; _guide = null; _wholeRide = false; _guideWaits = false;
            if (s == null) return;
            s.StopMoving();
            s.CurrentPathPoint = null;
            if (s.Brain is DOL.AI.Brain.BotBrain brain && !s.InCombat) brain.FSM.SetCurrentState(eFSMStateType.FOLLOW);
        }

        /// <summary>He follows the Skald, so between trips the Skald must not follow him: they would run round each other.</summary>
        private void SkaldStands()
        {
            if (!_onFoot || !FollowSkald) return;
            var s = Members.OfType<GameBot>().FirstOrDefault(b => IsGuide(b) && b.Owner == _p);
            if (s?.Brain is not DOL.AI.Brain.BotBrain brain || s.StowedForRide) return;
            var state = brain.FSM.GetCurrentState()?.StateType;
            bool stand = !_p.InCombat && !s.InCombat && _steed == null && _target == null && s.IsWithinRadius(_p, 700);
            if (stand && state == eFSMStateType.FOLLOW) { s.StopMoving(); brain.FSM.SetCurrentState(eFSMStateType.PASSIVE); }
            else if (!stand && state == eFSMStateType.PASSIVE) brain.FSM.SetCurrentState(eFSMStateType.FOLLOW);
        }

        private void GuideThink()
        {
            long now = Environment.TickCount64;
            var s = _guide;
            void End(string why, bool horse)
            {
                if (why != null) LogEvent(_p.Name, $"{s.Name}: {why} (he at {s.X},{s.Y},{s.Z}, me at {_p.X},{_p.Y},{_p.Z}).");
                LetGuideGo(); _travelDest = null; _route = null;
                if (horse) { _onFoot = false; _wantFootUntil = 0; _noGuideUntil = now + (++_noFollow >= 2 ? 30 : 3) * 60000; }
            }
            if (!s.IsAlive || s.CurrentRegionID != _p.CurrentRegionID) { End("the Skald is gone", false); return; }
            if (_p.InCombat || s.InCombat) { End(null, false); return; }
            float d = Vector2.Distance(new(s.X, s.Y), new(_p.X, _p.Y));
            float meLeft = Vector2.Distance(new(_p.X, _p.Y), new(_travelDest.Value.X, _travelDest.Value.Y));
            float heLeft = Vector2.Distance(new(s.X, s.Y), new(_travelDest.Value.X, _travelDest.Value.Y));
            bool ran = Vector2.Distance(new(_p.X, _p.Y), _guideStart) > 120;
            if (ran && !_onFoot) { _onFoot = true; _noFollow = 0; LogEvent(_p.Name, $"On foot behind {s.Name}, speed {_p.MaxSpeed}."); }
            if (meLeft < 130 || heLeft < 60 && d < 160) { End(null, false); return; }
            if (!ran && now - _guideSince > (_onFoot || now < _wantFootUntil + 30000 ? 20000 : 9000)) { End("nobody pressed FOLLOW, taking the horse", true); return; }
            // He does not come along: no FOLLOW. The Skald waits a little way off, then we take the horse.
            if (d < _guideBest - 40 || d < 350) { _guideBest = d; _behindSince = now; }
            if (d > 600 && now - _behindSince > (_onFoot || now < _wantFootUntil + 30000 ? 25000 : 9000)) { End(_onFoot ? "I lost him, taking the horse" : "nobody pressed FOLLOW, taking the horse", true); return; }
            if (heLeft < 60 && now - _behindSince > 9000) { End("he is there and I am not", true); return; }
            if (!_guideWaits && d > 650) { _guideWaits = true; _guideBest = d; _behindSince = now; s.StopMoving(); if (_onFoot) { _p.TargetObject = s; _p.Out.SendChangeTarget(s); Say($"{s.Name} is waiting: press FOLLOW again."); LogEvent(_p.Name, $"Fell behind {s.Name} by {(int)d}; he waits."); } return; }
            if (_guideWaits && d < 350)
            {
                _guideWaits = false;
                if (s.CurrentPathPoint != null) s.CurrentPathPoint.Prev = null;        // on from here, not back to the point before
            }
            if (!_guideWaits && !s.IsMovingOnPath && s.CurrentPathPoint != null && heLeft > 60)
            {
                if (s.Brain is DOL.AI.Brain.BotBrain brain) brain.FSM.SetCurrentState(eFSMStateType.PASSIVE);
                s.CurrentPathPoint.Prev = null;
                s.MoveOnPath(_routeSpeed);
            }
            // His pace is ours, a touch faster while we are close.
            short pace = (short)Math.Clamp((int)_p.MaxSpeed, 190, 600);
            if (Math.Abs(pace - _routeSpeed) > 15)
            {
                _routeSpeed = pace;
                for (var point = s.CurrentPathPoint; point != null; point = point.Next) point.MaxSpeed = pace;
            }
        }
    }
}
