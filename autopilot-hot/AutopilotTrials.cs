// Owner, 12/25: "add them to the raid roster and check bags and list whatever you can on the tc".
// The raider (AutopilotRaider.cs) also does the Master Level trials of Atlantis, and sells what is in the bags at the Realm Exchange.
// /autopilot raider on        - bosses and trials in turn (4 of each), so there are few changes of region
// /autopilot raider trials    - only trials          /autopilot raider bosses - only bosses
// /autopilot raider trial 2.9 - this trial next      /autopilot raider trial list - which are on the roster
// /autopilot raider sell      - to the exchange after this fight. It goes by itself when the raider starts and when the bags are nearly full.
using System;
using System.Collections.Generic;
using System.Linq;
using DOL.AI.Brain;
using DOL.Database;
using DOL.GS.PacketHandler;
using DOL.GS.Trials;

namespace DOL.GS.Autopilot
{
    public static class AutopilotTrialRoster
    {
        /// <summary>Fights, at most with something to touch on the way. Left out: solo trials (companions can't help there), escorts,
        /// races, puzzles and choices.</summary>
        public static readonly string[] Keys =
        {
            "1.3", "1.4", "1.6", "1.7", "1.8", "1.9", "1.10",
            "2.2", "2.3", "2.4", "2.6", "2.9", "2.10",
            "3.2", "3.3", "3.4", "3.5", "3.6", "3.7", "3.9", "3.10",
            "4.3", "4.4", "4.5", "4.6", "4.9", "4.10",
            "5.1", "5.2", "5.3", "5.4", "5.5", "5.6", "5.7", "5.8",
            "6.1", "6.2", "6.4", "6.6", "6.7", "6.8", "6.9", "6.10",
            "7.7", "7.8", "7.9", "7.10",
            "8.1", "8.2", "8.4", "8.6", "8.8",
            "9.1", "9.3", "9.5", "9.6", "9.7", "9.9", "9.10",
        };

        public static string List() => string.Join(", ", Keys.Select(k => TrialCatalog.Find(k)).Where(t => t != null).Select(t => t.Key + " " + t.Name));
    }

    public sealed partial class AutopilotSession
    {
        /// <summary>These put their monsters on a fixed list of spots and, for a raid of more than 16, ask for more spots than there are: the
        /// game's own code fails and the trial is lost (4.9 and 4.10, 12/25). So they are done with 16.</summary>
        private static readonly HashSet<string> SmallOnly = new() { "3.10", "4.9", "4.10" };
        private const int SmallRaidSize = 16;
        private bool SmallRaid => _trialAt != null && SmallOnly.Contains(_trialAt.Definition.Key);

        /// <summary>The last ones who came go home until 16 are left.</summary>
        private void TrimRaid()
        {
            var helpers = Members.OfType<GameBot>().Where(b => b.IsTemporaryGroupHelper && b.Owner == _p).ToList();
            int extra = Members.Count - SmallRaidSize;
            foreach (var b in helpers.AsEnumerable().Reverse().Take(Math.Max(0, extra))) b.Delete();
            if (extra > 0) LogEvent(_p.Name, $"Raider: {extra} companions sent home, {TrialName(_trialAt)} only works with {SmallRaidSize}.");
        }

        private const int Block = 4;                 // this many bosses, then this many trials
        private TrialStarter _trialAt;
        private TrialRun _trial;
        private string _trialWanted;
        private int _bossesInRow, _trialsInRow;
        private string _trialMark;
        private long _trialMoved, _nextClick;
        private Dictionary<string, long> _skipTrial => Remembered("trials-3");

        /// <summary>What was done or given up lately: kept for as long as the server runs, so an update of the scripts doesn't start over.</summary>
        private Dictionary<string, long> Remembered(string what)
        {
            string key = $"DR.Autopilot.Skip.{what}.{_p.InternalID}";
            if (AppDomain.CurrentDomain.GetData(key) is Dictionary<string, long> kept) return kept;
            var fresh = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            // Taken over from the memory before this one: what was finished (6 hours), not what was given up (3 hours).
            if (what == "trials-3")
                foreach (string old in new[] { "trial", "trials-2" })
                    if (AppDomain.CurrentDomain.GetData($"DR.Autopilot.Skip.{old}.{_p.InternalID}") is Dictionary<string, long> before)
                        foreach (var (k, until) in before)
                            if (until > Environment.TickCount64 + 3 * 60 * 60000L) fresh[k] = until;
            AppDomain.CurrentDomain.SetData(key, fresh);
            return fresh;
        }

        // "on" runs its own raid from start to end. It used to look for a bot raid first, sent its own 40 home for one that had no
        // room yet and stood there alone (12/25, 05:45). Bot raids only on request now.
        private bool OwnOnly => RaiderMode != "bots";

        public void RaiderTrial(string key)
        {
            if (key is null or "" or "list") { Say("Trials on the roster: " + AutopilotTrialRoster.List()); return; }
            var t = TrialCatalog.Find(key);
            if (t == null) { Say($"There is no trial {key}. Write it like 2.9."); return; }
            if (t.Scope == TrialScope.Solo) { Say($"{t.Key} {t.Name} is a solo trial: companions can't hurt anything there, so I leave that one to you."); return; }
            _trialWanted = key;
            _skipTrial.Remove(key);
            Say($"Next: trial {t.Key} {t.Name}." + (AutopilotTrialRoster.Keys.Contains(key) ? "" : " It has a puzzle, a choice or an escort in it, so I may not manage it alone."));
        }

        private bool TrialsTurn()
        {
            if (_trialWanted != null) return true;
            if (RaiderMode == "bosses") return false;
            if (RaiderMode == "trials") return true;
            if (_bossesInRow >= Block) { _bossesInRow = 0; _trialsInRow = 0; _trialsNow = true; }
            if (_trialsInRow >= Block) { _bossesInRow = 0; _trialsInRow = 0; _trialsNow = false; }
            return _trialsNow;
        }
        private bool _trialsNow = true;

        private TrialStarter NextTrial()
        {
            long now = Environment.TickCount64;
            var keys = _trialWanted != null ? new[] { _trialWanted } : AutopilotTrialRoster.Keys;
            return keys.Where(k => !(_skipTrial.TryGetValue(k, out long until) && until > now))
                .Select((k, i) => (at: TrialCatalog.Find(k) is { } t ? TrialManager.StarterFor(_p, t) : null, i))
                .Where(x => x.at != null && (Ours(x.at.Run) || x.at.Run == null && GameLoop.GameLoopTime >= x.at.AvailableAt))
                .OrderBy(x => Ours(x.at.Run) ? 0 : 1)
                .ThenBy(x => _p.HasFinishedMLStep(x.at.Definition.ML, x.at.Definition.Step) ? 1 : 0).ThenBy(x => x.at.CurrentRegionID == _p.CurrentRegionID ? 0 : 1).ThenBy(x => x.i).Select(x => x.at).FirstOrDefault();
        }

        /// <summary>A trial that this character began, by hand or by the raider.</summary>
        private bool Ours(TrialRun run) => run != null && run.State == TrialRunState.Running && run.Leader?.InternalID == _p.InternalID;

        private static string TrialName(TrialStarter at) => $"trial {at.Definition.Key} {at.Definition.Name}";

        /// <summary>Where to land beside a starter. Inside the temples the game client sometimes pushes a character that lands a little
        /// too low up through the roof: right spot, 900 to 2300 too high, outside the building in a green nothing (2.3, 3.6 and 3.9,
        /// 12/25). So each new try lands a bit higher, then on walkable ground a few steps away.</summary>
        private System.Numerics.Vector3 LandingBy(GameObject o, int attempt)
        {
            var at = Pos(o);
            if (attempt <= 0) return at + new System.Numerics.Vector3(0, 0, 10);
            if (attempt == 1) return at + new System.Numerics.Vector3(0, 0, 50);
            if (attempt == 2) return at + new System.Numerics.Vector3(0, 0, 110);
            int r = attempt <= 5 ? 160 : 330;
            for (int k = 0; k < 8; k++)
            {
                double a = Math.PI * 2 * (k + attempt * 0.37) / 8;
                var want = at + new System.Numerics.Vector3((float)Math.Cos(a) * r, (float)Math.Sin(a) * r, 0);
                var zone = o.CurrentRegion?.GetZone((int)want.X, (int)want.Y);
                var nav = PathfindingProvider.Instance;
                if (zone == null || !nav.IsAvailable || !nav.HasNavmesh(zone)) break;
                var spot = nav.GetClosestPoint(zone, want, 120, 120, 200, nav.DefaultFilters);
                if (spot.HasValue && Math.Abs(spot.Value.Z - at.Z) < 200) return spot.Value + new System.Numerics.Vector3(0, 0, attempt % 2 == 0 ? 60 : 25);
            }
            return at + new System.Numerics.Vector3(0, 0, 80);
        }

        /// <summary>True when a trial was picked and the raid is on its way.</summary>
        private bool PickTrial()
        {
            // One of ours is running already (begun by hand, or the scripts were updated in the middle of it): go on with it.
            var running = TrialManager.AllStarters.FirstOrDefault(x => Ours(x.Run) && x.CurrentRegionID == _p.CurrentRegionID);
            if (running == null && _p.InCombat) return false;
            if (running == null && !TrialsTurn()) return false;
            if (running != null) { _trialAt = running; BeginFight(Environment.TickCount64, "going on with "); return true; }
            _trialAt = NextTrial();
            if (_trialAt == null)
            {
                if (_trialWanted != null) { Say($"Trial {_trialWanted} is busy or not in the world right now."); _trialWanted = null; }
                _trialsNow = false;
                return false;
            }
            Status($"next: {TrialName(_trialAt)} ({_trialAt.CurrentRegion.Description})");
            Go(Leg.TrialTravel);
            return true;
        }

        private GameObject _reentered;
        private void TrialStep()
        {
            long now = Environment.TickCount64;
            int size = Members.Count;
            if (_trialAt == null) { Go(Leg.Choose); return; }
            // Many starters stand on the sea floor, and the trial lends breath only once it runs.
            if (!_p.CanBreathUnderWater) SeaFloorBreath.Lend(_p);
            switch (_leg)
            {
                case Leg.TrialTravel:
                    if (_p.CurrentRegionID == _trialAt.CurrentRegionID && _p.IsWithinRadius(_trialAt, 600)) { Go(Leg.Fill); return; }
                    if (_p.InCombat && LegSeconds < 60) return;
                    if (_trialAt.CurrentRegionID != _p.CurrentRegionID && now < _nextRegion)
                    {
                        _legSince = now;
                        RaiderState = $"resting before the trip to {TrialName(_trialAt)}, {(_nextRegion - now) / 1000} s to go";
                        return;
                    }
                    if (_trialAt.CurrentRegionID != _p.CurrentRegionID && AutopilotRaid.SendHome(_p)) { _legSince = now; _nextJump = now + 4000; return; }
                    // Inside the same region the client sometimes sets us down on the roof, 2500 above the starter, however often we try
                    // (3.6, 3.7 and 3.9, 12/25). Coming in from another region it never does: out and in again, once.
                    if (_jumps >= 4 && _reentered != _trialAt && _trialAt.CurrentRegionID == _p.CurrentRegionID && now >= _nextJump && !_p.InCombat)
                    {
                        LogEvent(_p.Name, $"Raider: {_p.Z - _trialAt.Z} above {TrialName(_trialAt)} after {_jumps} tries; out of the region and in again.");
                        if (AutopilotRaid.SendHome(_p)) { _legSince = now; _nextJump = now + 4000; return; }
                        _reentered = _trialAt; _legSince = now; _jumps = 0; _nextJump = now + 8000;
                        _p.MoveToBind();
                        return;
                    }
                    if (_jumps >= 9) { TrialFail("I couldn't get there"); return; }
                    if (now < _nextJump) return;
                    _nextJump = now + (_trialAt.CurrentRegionID == _p.CurrentRegionID ? 4000 : 8000);
                    _jumps++;
                    Order("defensive");
                    Select(null);
                    if (_p.IsOnHorse) _p.IsOnHorse = false;
                    if (_p.IsSitting) _p.Sit(false);
                    var land = LandingBy(_trialAt, _jumps - 1);
                    _p.MoveTo(_trialAt.CurrentRegionID, (int)land.X, (int)land.Y, (int)land.Z, _trialAt.Heading);
                    return;

                case Leg.TrialGather:
                {
                    // The player has clicked [begin] already (or the scripts were updated in the middle of it): straight into the fight.
                    if (Ours(_trialAt.Run)) { BeginFight(now, "joining in: "); return; }
                    int near = Members.Count(m => m.IsAlive && m.CurrentRegionID == _p.CurrentRegionID && _p.IsWithinRadius(m, 2500));
                    RaiderState = $"gathering for {TrialName(_trialAt)}: {near} of {size} here, {Rested():0}% health";
                    if (_p.InCombat && LegSeconds < 240) return;
                    if (now > _nextBuff) { _nextBuff = now + 15 * 60000; Order("buffme group"); return; }
                    if (LegSeconds < 20) return;
                    if (near < size * 0.8 && LegSeconds < 90) return;
                    if (Rested() < 85 && LegSeconds < 120) return;
                    if (near < 8) { TrialFail("too few of the raid made it here"); return; }
                    // Click the starter and say [begin], the way a player does.
                    if (!_p.IsWithinRadius(_trialAt, 600))                                    // thrown out through the roof
                    {
                        if (_thrownFrom != _trialAt) { _thrownFrom = _trialAt; _thrown = 0; }
                        if (++_thrown > 4) TrialFail("I keep landing on the roof"); else Go(Leg.TrialTravel);
                        return;
                    }
                    if (!_p.IsWithinRadius(_trialAt, 150) && _jumps < 3)
                    {
                        if (now >= _nextJump) _jumps++;
                        if (now < _nextJump) return;
                        _nextJump = now + 3000;
                        _p.MoveTo(_trialAt.CurrentRegionID, _trialAt.X + 60, _trialAt.Y, _trialAt.Z + 5, _trialAt.Heading);
                        return;
                    }
                    if (_p.TargetObject != _trialAt) { Select(_trialAt); FaceTarget(_trialAt); _trialAt.Interact(_p); _nextClick = now + 2500; return; }
                    if (now < _nextClick) return;
                    _trialAt.WhisperReceive(_p, "begin");
                    if (!Ours(_trialAt.Run) && !TrialManager.TryStart(_trialAt, _p, out string why)) { TrialFail(why); return; }
                    BeginFight(now, "clicked begin, started ");
                    return;
                }

                case Leg.TrialFight:
                    TrialFight(now, size);
                    return;
            }
        }

        private void BeginFight(long now, string how)
        {
            _trial = _trialAt.Run;
            _trialMark = null; _trialMoved = now;
            Select(null);
            Order("aggressive");
            Status(how + TrialName(_trialAt));
            Go(Leg.TrialFight);
        }

        private int _phaseSeen = -1;
        private TrialRun _phaseOf;
        private long _phaseSince;
        private readonly HashSet<TrialMob> _phaseThings = new();
        private readonly Dictionary<TrialMob, int> _urgentTries = new();

        private void TrialFight(long now, int size)
        {
            if (_trial == null) { TrialFail("it didn't start"); return; }
            if (_trial.State == TrialRunState.Completed)
            {
                Status($"{TrialName(_trialAt)} is done in {LegSeconds / 60} minutes and {LegSeconds % 60} seconds!");
                _skipTrial[_trialAt.Definition.Key] = now + 6 * 60 * 60000;
                TrialOver();
                Go(Leg.Loot);
                return;
            }
            if (_trial.State == TrialRunState.Failed) { TrialFail("the trial was lost"); return; }
            if (_p.CurrentRegionID != _trialAt.CurrentRegionID) { TrialFail("I'm no longer there"); return; }
            if (Alive < Math.Max(3, size / 8)) { TrialFail("the raid was beaten"); return; }

            var mobs = _trial.Mobs().ToList();
            // Anything that moves the trial on: a new stage, fewer monsters, less health.
            string mark = $"{_trial.Definition.Phases.IndexOf(_trial.Phase)}|{mobs.Count}|{mobs.Sum(m => (long)m.HealthPercent)}";
            if (mark != _trialMark) { _trialMark = mark; _trialMoved = now; }
            else if (now - _trialMoved > 4 * 60000) { TrialFail("nothing moves it on; it needs something I can't do"); return; }

            bool magic = !MeleeClass();
            var foes = mobs.Where(m => !m.Spec.Objective && !m.Immune && Hostile(m)).ToList();
            RaiderState = $"{TrialName(_trialAt)}: {foes.Count} to fight, {Alive} of {size} of us standing";
            if (now > _nextOrder && size - Alive >= 3) { _nextOrder = now + 45000; Order("order rez"); }

            // Something to touch that turned up during the fight (the ruby light that keeps Cetus from running home to heal) can't wait
            // until the fight is over; nor can the mirror that is used while he is strong.
            int phase = _trial.Definition.Phases.IndexOf(_trial.Phase);
            if (_phaseSeen != phase || _phaseOf != _trial) { _phaseSeen = phase; _phaseOf = _trial; _phaseSince = now; _phaseThings.Clear(); }
            var things = mobs.Where(m => m.Spec.Objective).ToList();
            if (now - _phaseSince < 3000) foreach (var m in things) if (m.Spec.Tag != "mirror") _phaseThings.Add(m);
            var urgent = foes.Count == 0 ? null : things.Where(m => !_phaseThings.Contains(m)).OrderBy(m => _p.GetDistanceTo(m)).FirstOrDefault();
            if (urgent != null && now >= _nextClick && now - _phaseSince >= 3000)
            {
                _nextClick = now + 1000;
                if (!_p.IsWithinRadius(urgent, 120)) PutAt(urgent.X + 60, urgent.Y, urgent.Z, urgent);
                else
                {
                    _urgentTries[urgent] = _urgentTries.GetValueOrDefault(urgent) + 1;
                    if (_urgentTries[urgent] > 4) _phaseThings.Add(urgent);        // it doesn't want to be touched (now): back to the fight
                    urgent.Interact(_p);
                    LogEvent(_p.Name, $"Raider: touched {urgent.Name}.");
                }
                return;
            }

            var target = _p.TargetObject as TrialMob;
            if (target == null || !foes.Contains(target))
                target = foes.OrderByDescending(m => m.Spec.Required)
                    .ThenByDescending(m => m.Spec.Hurts.HasFlag(magic ? TrialDamageKind.Spell : TrialDamageKind.Melee))
                    .ThenBy(m => _p.GetDistanceTo(m)).FirstOrDefault();
            if (target != null)
            {
                Select(target);
                if (!target.InCombat && now > _nextOrder && _p.IsWithinRadius(target, 2500)) { _nextOrder = now + 10000; Order("pull"); }
                Engage(target);
                BringStragglers(target, now);
                return;
            }

            // Nobody to fight: is there something to touch?
            var thing = mobs.Where(m => m.Spec.Objective).OrderByDescending(m => m.Spec.Required).ThenBy(m => _p.GetDistanceTo(m)).FirstOrDefault();
            if (thing == null || now < _nextClick || _p.IsCasting) return;
            if (!_p.IsWithinRadius(thing, 120))
            {
                _nextClick = now + 3000;
                _p.MoveTo(thing.CurrentRegionID, thing.X + 60, thing.Y, thing.Z + 5, thing.Heading);
                return;
            }
            _nextClick = now + (thing.Spec.Required ? 4000 : 20000);
            Select(thing);
            thing.Interact(_p);
        }

        private readonly Dictionary<GameBot, long> _awaySince = new();
        private long _nextHerd;

        /// <summary>Companions who have a target but can't find the way to it (the sea floor is full of such places) stand still far off:
        /// all the fighters did in trial 1.4, 5000 away from a barrier that only weapons can break (12/25). After 6 seconds they are put
        /// beside the fight: fighters at the monster, the others with us. A few a second, never all at once.</summary>
        private void BringStragglers(GameNPC foe, long now)
        {
            if (now < _nextHerd || foe == null || !foe.IsAlive || !_p.IsAlive || foe.CurrentRegionID != _p.CurrentRegionID) return;
            _nextHerd = now + 1000;
            int moved = 0;
            foreach (var b in Members.OfType<GameBot>())
            {
                if (!b.IsAlive || b.ObjectState != GameObject.eObjectState.Active || !b.IsTemporaryGroupHelper || b.CurrentRegionID != _p.CurrentRegionID) { _awaySince.Remove(b); continue; }
                bool fighter = b.CharacterClass?.ClassType != eClassType.ListCaster && !IsHealerClass(b);
                bool away = fighter ? !b.IsWithinRadius(foe, 1200) : !b.IsWithinRadius(foe, 1900) && !b.IsWithinRadius(_p, 1500);
                if (!away) { _awaySince.Remove(b); continue; }
                if (!_awaySince.TryGetValue(b, out long since)) { _awaySince[b] = now; continue; }
                if (now - since < 6000 || moved >= 4) continue;
                _awaySince[b] = now + 4000;
                moved++;
                GameObject to = fighter ? foe : _p;
                double a = Random.Shared.NextDouble() * Math.PI * 2;
                int r = fighter ? 70 : 120;
                b.StopFollowing();
                b.MoveTo(to.CurrentRegionID, to.X + (int)(Math.Cos(a) * r), to.Y + (int)(Math.Sin(a) * r), to.Z + 5, to.Heading);
                if (b.Brain is BotBrain brain) brain.ForceAddToAggroList(foe, 1);
            }
            if (moved > 0 && now > _nextHerdNote) { _nextHerdNote = now + 30000; LogEvent(_p.Name, $"Raider: bringing stuck companions to {foe.Name}."); }
        }
        private long _nextHerdNote;

        private TrialStarter _thrownFrom;
        private int _thrown;

        private void TrialOver()
        {
            if (_trialWanted == _trialAt?.Definition.Key) _trialWanted = null;
            _trialsInRow++;
            _trial = null; _trialAt = null;
        }

        private void TrialFail(string why)
        {
            if (_trialAt != null) _skipTrial[_trialAt.Definition.Key] = Environment.TickCount64 + 3 * 60 * 60000;
            Status($"leaving {(_trialAt == null ? "this trial" : TrialName(_trialAt))} for now: {why}");
            Order("order regroup");
            Select(null);
            TrialOver();
            Go(Leg.Choose);
        }

        // ---------------- the bags ----------------

        private bool _sellAsked, _firstLook = true;     // when the raider starts: only if there is a fair load
        private long _nextBagSale;

        public void RaiderSell() { _sellAsked = true; _nextBagSale = 0; Say("To the exchange after this one."); }

        /// <summary>True while the bags are being emptied at the Realm Exchange.</summary>
        private bool SellFirst()
        {
            long now = Environment.TickCount64;
            if (now < _nextBagSale) return false;
            int free = 0, goods = 0;
            for (var slot = eInventorySlot.FirstBackpack; slot <= eInventorySlot.LastBackpack; slot++)
            {
                var item = _p.Inventory.GetItem(slot);
                if (item == null) free++;
                else if (item.IsTradable) goods++;
            }
            if (goods == 0 || !_sellAsked && free > 6 && !(_firstLook && goods >= 8)) { _sellAsked = false; _firstLook = false; return false; }
            if (now < _nextRegion) { RaiderState = $"resting before the trip to the exchange, {(_nextRegion - now) / 1000} s to go"; return true; }
            _sellAsked = false; _firstLook = false;
            _nextBagSale = now + 20 * 60000;
            Status($"off to the Realm Exchange with {goods} things to sell");
            Order("defensive");
            AutopilotExchange.Command(_p, null);
            Go(Leg.Sell);
            return true;
        }
    }
}
