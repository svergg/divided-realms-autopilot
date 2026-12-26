// Owner, 12/25: "can you make me auto attack running a correct rotation for my class and spec".
// Fight mode: casts (or swings) for you and nothing else. It never walks, rides, teleports, sells, calls helpers or pulls:
// it attacks what you select, and when nothing is selected it joins your group's fights. It stays on while you move, change
// region, die or load an update; it is only off after "fight off" or logging out.
// /autopilot fight on | off | aoe on | aoe off | wait on | wait off   (wait on: never start a fight in a group)
//
// Casters: heal and defend when hurt; champion strike; the resist debuff when it pays off on this monster; then the spell with
// the most damage per second by the game's own formula (spec, level difference, resists, real casting time). Area spells and
// bolts that splash count every monster they hit, and are left out while they would wake one that isn't fighting.
// Animists and pet classes use the autopilot's own rotation; fighters use auto-attack with their best styles.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using DOL.Events;
using DOL.GS.PacketHandler;
using DOL.GS.Spells;

namespace DOL.GS.Autopilot
{
    public static class AutopilotFight
    {
        private static readonly ConcurrentDictionary<string, ECSGameTimer> On = new();
        private static readonly ConcurrentDictionary<string, AutopilotSession> Sessions = new();
        public static bool Aoe = true;
        public static bool Wait = false;
        private const string Kept = "DR.Autopilot.FightOn";

        private static void Say(GamePlayer p, string text) =>
            p.Out.SendMessage("[Autopilot] " + text, eChatType.CT_Important, eChatLoc.CL_SystemWindow);

        public static bool IsOn(GamePlayer p) => On.ContainsKey(p.InternalID);
        /// <summary>When spells last went off without any result (TickCount64), 0 for never.</summary>
        public static long NothingLands(GamePlayer p) => Sessions.TryGetValue(p.InternalID, out var s) ? s.NothingLandsAt : 0;

        public static void Stop(GamePlayer p)
        {
            if (On.TryRemove(p.InternalID, out var timer)) timer?.Stop();
            if (Sessions.TryRemove(p.InternalID, out var s)) s.MeterOff();
        }

        public static void StopAll()
        {
            // Remember who had it on, for the new version of the script.
            AppDomain.CurrentDomain.SetData(Kept, On.Keys.ToArray());
            foreach (var (_, timer) in On) timer?.Stop();
            On.Clear();
            foreach (var (_, s) in Sessions) s.MeterOff();
            Sessions.Clear();
        }

        public static void Resume()
        {
            var ids = AppDomain.CurrentDomain.GetData(Kept) as string[];
            AppDomain.CurrentDomain.SetData(Kept, null);
            if (ids == null) return;
            foreach (var client in ClientService.Instance.GetClients())
                if (client?.Player is GamePlayer p && ids.Contains(p.InternalID)) Command(p, "on", null);
        }

        public static void Command(GamePlayer p, string val, string val2)
        {
            if (val == "aoe")
            {
                if (val2 is "on" or "off") Aoe = val2 == "on";
                Say(p, "Area spells: " + (Aoe ? "on, only when 3 or more monsters are already fighting." : "off."));
                return;
            }
            if (val == "wait")
            {
                if (val2 is "on" or "off") Wait = val2 == "on";
                Say(p, Wait ? "In a group I now wait until a fight has started." : "I attack what you select, in a group too.");
                return;
            }
            if (val == "off" || (val == null && IsOn(p)))
            {
                Stop(p);
                Say(p, "Fight mode off.");
                return;
            }
            Stop(p);
            var session = new AutopilotSession(p);
            Sessions[p.InternalID] = session;
            int errors = 0;
            On[p.InternalID] = new ECSGameTimer(p, _ =>
            {
                try
                {
                    if (p.Client == null || p.ObjectState == GameObject.eObjectState.Deleted) { On.TryRemove(p.InternalID, out var gone); session.MeterOff(); return 0; }
                    if (p.ObjectState != GameObject.eObjectState.Active || !p.IsAlive) return 1000;
                    session.FightModeStep();
                    return 100;
                }
                catch (Exception e)
                {
                    if (++errors < 10) return 1000;
                    Say(p, "Fight mode stopped after errors: " + e.Message);
                    On.TryRemove(p.InternalID, out var gone);
                    session.MeterOff();
                    return 0;
                }
            }, 300);
            Say(p, "Fight mode on: select a monster and I fight it. With nothing selected I help your group. It stays on while you move; /autopilot fight off to stop.");
        }
    }

    public sealed partial class AutopilotSession
    {
        private long _fightNextCast;
        private string _lastFightSpell;
        private int _castsWithoutResult;
        private long _nothingLands;
        public long NothingLandsAt => _nothingLands;
        private GameNPC _fightLogged;
        private readonly Dictionary<int, long> _instantTried = new();
        private readonly Dictionary<string, int> _fightCasts = new();

        // Damage meter: what every spell really did, one line per fight (or per minute of a long one) in autopilot-events.log.
        private sealed class Tally { public int Hits, Missed; public long Damage, Crit; }
        private readonly Dictionary<string, Tally> _tally = new();
        private long _meterStart, _meterMana, _noPowerMs, _meterTick;

        private void MeterHit(DOLEvent e, object sender, EventArgs args)
        {
            if (args is not AttackedByEnemyEventArgs a || a.AttackData?.Attacker != _p) return;
            var ad = a.AttackData;
            string name = ad.SpellHandler?.Spell?.Name ?? "other";
            _castsWithoutResult = 0;
            lock (_tally)
            {
                if (!_tally.TryGetValue(name, out var y)) _tally[name] = y = new Tally();
                if (ad.Damage <= 0) { y.Missed++; return; }
                y.Hits++; y.Damage += ad.Damage; y.Crit += ad.CriticalDamage;
            }
        }

        private void MeterOn(GameNPC t)
        {
            MeterOff();
            _castsWithoutResult = 0;
            _fightLogged = t;
            _meterStart = _meterTick = Environment.TickCount64; _meterMana = _p.Mana; _noPowerMs = 0;
            if (t != null) GameEventMgr.AddHandler(t, GameLivingEvent.AttackedByEnemy, MeterHit);
        }

        internal void MeterOff()
        {
            if (_fightLogged == null) return;
            GameEventMgr.RemoveHandler(_fightLogged, GameLivingEvent.AttackedByEnemy, MeterHit);
            double secs = Math.Max(1, (Environment.TickCount64 - _meterStart) / 1000.0);
            lock (_tally)
            {
                if (_fightCasts.Count > 0 || _tally.Count > 0)
                {
                    long all = _tally.Values.Sum(y => y.Damage + y.Crit);
                    LogEvent(_p.Name, $"Fought {_fightLogged.Name} (level {_fightLogged.Level}) for {secs:0} s: {all} damage, {all / secs:0} per second; "
                        + $"power {_meterMana} -> {_p.Mana} of {_p.MaxMana}, {_noPowerMs / 1000} s without power for a nuke. Cast: "
                        + string.Join(", ", _fightCasts.OrderByDescending(x => x.Value).Select(x => $"{x.Key} x{x.Value}")) + ". Hit: "
                        + string.Join(", ", _tally.OrderByDescending(x => x.Value.Damage).Select(x =>
                            $"{x.Key} {x.Value.Hits} hits avg {(x.Value.Hits > 0 ? (x.Value.Damage + x.Value.Crit) / x.Value.Hits : 0)} missed {x.Value.Missed}")));
                }
                _tally.Clear();
            }
            _fightCasts.Clear();
            _fightLogged = null;
        }

        /// <summary>The selected enemy if it may be attacked, else what the group is fighting.</summary>
        private GameNPC FightModeTarget(GameLiving pet)
        {
            if (_p.TargetObject is GameNPC chosen && chosen.IsAlive && Hostile(chosen) && _p.IsWithinRadius(chosen, 2000)
                && (chosen.InCombat || _p.Group == null || !AutopilotFight.Wait))
                return chosen;
            // A friend or a merchant selected on purpose (to heal, talk or trade): hands off.
            if (_p.TargetObject is GameLiving other && other.IsAlive && other != _p && !(other is GameNPC n && Hostile(n))) return null;
            return AssistTarget(pet);
        }

        private bool FightCast((Spell spell, SpellLine line) x, GameLiving on)
        {
            if (x.spell == null || !Ready(x.spell)) return false;
            if (x.spell.CastTime <= 0)
            {
                // An instant that the game quietly turns down must not be tried on every step: that crowds out the nukes.
                long now = Environment.TickCount64;
                if (_instantTried.TryGetValue(x.spell.ID, out long last) && now - last < 3000) return false;
                _instantTried[x.spell.ID] = now;
            }
            long now0 = Environment.TickCount64;
            bool ok = _p.CastSpell(x.spell, x.line);
            if (ok && x.spell.CastTime > 0 && ++_castsWithoutResult >= 8)
            {
                // Cast after cast and the monster never notices: something is in the way (44 bolts at Runihura for nothing, 12/25 06:40).
                // Leave this spell alone for a while; the raider looks for another spot as well.
                _castsWithoutResult = 0;
                _nothingLands = now0;
                _blockedSpells[x.spell.ID] = now0 + 15000;
                LogEvent(_p.Name, $"Nothing lands on {_p.TargetObject?.Name}: leaving {x.spell.Name} alone for 15 seconds.");
            }
            if (ok) { _lastFightSpell = x.spell.Name; NoteCast(x.spell); _fightCasts[x.spell.Name] = _fightCasts.GetValueOrDefault(x.spell.Name) + 1; }
            return ok;
        }

        private (Spell spell, SpellLine line) Named(string name) => UsableSpells().FirstOrDefault(x => x.spell.Name == name);

        public void FightModeStep()
        {
            long now = Environment.TickCount64;
            if (_p.IsCasting && now - _lastCastAt > 300) _lastCastSeen = true;
            // A Heretic's fire keeps burning, and grows, for as long as it is held on the same monster: leave it alone until the
            // monster is dead or another one is picked. The next cast then takes its place.
            bool holding = _p.castingComponent.IsFocusChanneling;
            if (holding)
            {
                var burning = _p.castingComponent.SpellHandler?.Target;
                var next = FightModeTarget(null);
                if (next == _fightLogged && next != null && now - _meterStart > 60000) MeterOn(next);
                if (next == null || (burning == next && next.IsAlive)) return;
            }
            if ((_p.IsMezzed || _p.IsStunned) && now >= _fightNextCast)
                foreach (string free in new[] { "Berserker's Break", "Purify", "Glamour Shift" })
                    if (FightCast(Named(free), _p)) { _fightNextCast = now + 500; return; }
            if ((_p.IsCasting && !holding) || _p.IsMezzed || _p.IsStunned || now < _fightNextCast) return;
            var pet = _p.ControlledBrain?.Body;

            // Emergency help for ourselves: instant, works on the move, needs no enemy.
            if (_p.InCombat)
            {
                bool hunted = _p.GetNPCsInRadius(500).Any(n => n.IsAlive && n.TargetObject == _p && Hostile(n));
                if (_p.HealthPercent < 35 && hunted && FightCast(Named("Shadowform"), _p)) { _fightNextCast = now + 500; return; }
                var spring = Named("Healing Spring");
                if (_p.HealthPercent < 50 && spring.spell != null && Ready(spring.spell))
                {
                    var before = _p.TargetObject;
                    _p.TargetObject = _p;
                    bool ok = FightCast(spring, _p);
                    _p.TargetObject = before;
                    if (ok) { _fightNextCast = now + 500; return; }
                }
            }

            if (_p.IsSitting || _p.IsRiding) return;
            var t = FightModeTarget(pet);
            if (t != _fightLogged || (t != null && now - _meterStart > 60000)) MeterOn(t);
            if (t == null) { _target = null; return; }
            if (_target != t) { _target = t; _engagedTarget = null; }
            if (_p.TargetObject != t)
            {
                _p.TargetObject = t;
                _p.Out.SendChangeTarget(t);      // the game client now reports whether it is in view
                _fightNextCast = now + 400;
                return;
            }

            if (_p.InCombat && now >= _nextBig && BigMoves(t, now)) { _nextBig = now + 1200; if (!MeleeClass()) return; }
            if (MeleeClass())
            {
                if (_p.IsWithinRadius(t, 250)) Melee();
                if (_p.TargetInView && !_p.IsCasting && now >= _fightNextCast && !Strike(t, _p.GetDistanceTo(t))) InstantStrike(t, _p.GetDistanceTo(t));
                return;
            }
            if (_p.IsMoving || !Settled)
            {
                // On the move only the instant strike can be cast; the rest goes on as soon as you stand still.
                if (_p.TargetInView) Strike(t, _p.GetDistanceTo(t));
                return;
            }

            if (pet != null || _p.CharacterClass?.ID == (int)eCharacterClass.Animist)
            {
                if (!_p.TargetInView) return;
                if (pet != null && pet.IsAlive && pet.TargetObject != t && !pet.InCombat && t.InCombat && _p.IsWithinRadius(t, 2000)) _p.ControlledBrain?.Attack(t);
                FaceTarget(t);
                RotationStep(pet);
                return;
            }
            if (!_p.TargetInView || !LastCastSettled()) return;
            CasterStep(t);
        }

        private static bool IsNuke(Spell s) => s.Target == eSpellTarget.ENEMY && s.Damage > 0
            && s.SpellType is eSpellType.DirectDamage or eSpellType.Bolt or eSpellType.DamageSpeedDecrease or eSpellType.Lifedrain
                or eSpellType.RampingDamageFocus;

        private static bool IsRamping(Spell s) => s.SpellType == eSpellType.RampingDamageFocus && s.Frequency > 0;

        /// <summary>How many times its first hit a growing spell does on average: short on small monsters, near its cap on big ones.</summary>
        private static double Growth(Spell s, GameNPC t) => !IsRamping(s) ? 1
            : 1 + (t.MaxHealth > 20000 ? s.AmnesiaChance * 0.8 : Math.Min(s.AmnesiaChance, s.LifeDrainReturn * 1.5)) / 100.0;

        private long _nextBig;
        /// <summary>The instant abilities of the Champion and Master Levels. They cost nothing and the group gains from them, yet nobody
        /// used them: heals when we are hurt, and the group's damage and defence against anything big.</summary>
        private bool BigMoves(GameNPC t, long now)
        {
            var mine = UsableSpells().Where(x => x.spell.CastTime == 0 && x.spell.SpellType.ToString() == "MasterLevelAbility" && Ready(x.spell))
                .GroupBy(x => x.spell.Name).ToDictionary(g => g.Key, g => g.First());
            if (mine.Count == 0) return false;
            bool Use(params string[] names)
            {
                foreach (string n in names) if (mine.TryGetValue(n, out var x) && FightCast(x, t)) return true;
                return false;
            }
            bool OnSelf(string name)
            {
                if (!mine.TryGetValue(name, out var x)) return false;
                var before = _p.TargetObject;
                _p.TargetObject = _p;
                bool ok = FightCast(x, _p);
                _p.TargetObject = before;
                return ok;
            }
            if (_p.HealthPercent < 35 && Use("Unyielding", "Holy Aegis")) return true;
            if (_p.HealthPercent < 55 && (Use("Valhalla's Call") || OnSelf("Lay on Hands"))) return true;
            var near = (_p.Group?.GetMembersInTheGroup() ?? new List<GameLiving> { _p }).Where(m => m.IsAlive && m.CurrentRegionID == _p.CurrentRegionID && _p.IsWithinRadius(m, 1400)).ToList();
            double health = near.Count == 0 ? 100 : near.Average(m => m.HealthPercent);
            if (health < 65 && Use("Mead Hall", "Grace of Avalon", "Rebirth Grove")) return true;
            if (health < 80 && Use("Bolstering Battlecry")) return true;
            bool big = (t.Level >= 60 || t is Keeps.GuardLord) && t.InCombat && t.HealthPercent > 20 && _p.IsWithinRadius(t, 1500);
            if (!big) return false;
            if (Use("Leadership", "Warhorn of Heimdall", "Guided Strike", "Banestrike", "Chaotic Power", "Banner of Camelot", "Warguard", "Resilient Will", "Demoralization", "Inexorable Defeat")) return true;
            if (t.HealthPercent > 40 && Use("Excalibur")) return true;
            return t.HealthPercent > 40 && _p.IsWithinRadius(t, 500) && Use("Ragnarok", "Wings of the Morrigan");
        }

        /// <summary>A fighter's instant damage spells between the swings (a Valkyrie's Odin's Ram and Valhalla's Rage).</summary>
        private void InstantStrike(GameNPC t, int dist)
        {
            foreach (var x in UsableSpells().Where(x => x.spell.SpellType == eSpellType.DirectDamage && x.spell.CastTime == 0 && !x.spell.IsPulsing
                         && x.spell.Target is eSpellTarget.ENEMY or eSpellTarget.CONE && x.spell.Range >= dist).GroupBy(x => x.spell.Target)
                         .Select(g => g.OrderByDescending(x => x.spell.Damage).First()).OrderByDescending(x => x.spell.Damage).ToList())
                if (_p.GetSkillDisabledDuration(x.spell) <= 0 && FightCast(x, t)) return;
        }

        private bool Strike(GameNPC t, int dist)
        {
            foreach (string name in new[] { "Spear of Lugh", "Smite", "Frostbite Hurl", "Incinerating Embers" })
            {
                var strike = Named(name);
                if (strike.spell != null && strike.spell.Range >= dist && FightCast(strike, t)) return true;
            }
            return false;
        }

        /// <summary>Expected damage of one cast on this monster, by the server's own rules.</summary>
        private double Expected((Spell spell, SpellLine line) x, GameNPC t, double resistDrop = 0)
        {
            if (ScriptMgr.CreateSpellHandler(_p, x.spell, x.line) is not SpellHandler h) return 0;
            h.CalculateDamageVariance(t, out double min, out double max);
            // Low-rank spells are resisted far more often by high-level monsters; under 55% to hit the damage drops as well.
            double chance = h.CalculateToHitChance(t);
            if (chance <= 0) return 0;
            double raw = Math.Min(h.CalculateDamageBase(t) * (min + max) / 2, x.spell.Damage * 3) * Math.Min(100, chance) / 100.0;
            raw = Math.Max(0, h.AdjustDamageForHitChance(raw, chance));
            double magic = raw * (100 - t.GetResist(x.spell.DamageType) + resistDrop) / 100.0;
            if (x.spell.SpellType != eSpellType.Bolt) return magic;
            // Half of a bolt is magic, the other half goes against armor.
            double armor = AttackComponent.CalculateTargetArmor(t, eArmorSlot.NOTSET, out _, out _);
            return magic * 0.5 + raw * 0.5 * (armor > 0 ? Math.Min(1.5, _p.Level * 2.5 / armor) : 1);
        }

        /// <summary>Some bosses have a fixed resistance that no debuff changes.</summary>
        private static bool Debuffable(GameNPC t, eDamageType kind) => t.GetResist(kind) == t.GetModified(GameLiving.GetResistTypeForDamage(kind));

        private void CasterStep(GameNPC t)
        {
            int dist = _p.GetDistanceTo(t);
            bool Usable(Spell s) => s.Range >= dist && Ready(s);
            FaceTarget(t);
            if (Strike(t, dist)) return;                        // instant

            var spells = UsableSpells();
            // A Warlock's secondary spells need a primer stance. Casting an active one again would switch it off, so only when
            // there is none. The range stance first: it has no penalty; else the one that makes secondaries free.
            bool primed = ModernWarlock.Primer(_p) != null;
            if (!primed && ModernWarlock.IsPlayer(_p))
            {
                var stance = spells.Where(x => x.spell.SpellType == eSpellType.WarlockPrimer && Ready(x.spell) && ModernWarlock.PrimerMode(x.spell) != 2)
                    .OrderBy(x => ModernWarlock.PrimerMode(x.spell)).ThenByDescending(x => x.spell.Level).FirstOrDefault();
                if (stance.spell != null && FightCast(stance, _p)) { _fightNextCast = Environment.TickCount64 + 500; return; }
                spells = spells.Where(x => !ModernWarlock.Secondary(_p, x.spell)).ToList();
            }
            var others = t.GetNPCsInRadius(500).Where(n => n != t && n.IsAlive && Hostile(n)).ToList();
            bool saving = _p.Mana < _p.MaxMana * 0.35 && t.HealthPercent > 10 && t.MaxHealth > 20000;
            var options = new List<((Spell spell, SpellLine line) x, double dps)>();
            // Only the strongest castable rank of each kind of spell.
            // Low on power, the ones she can't pay for yet count too: better to wait for a good one than to waste it on weak ones.
            bool Possible(Spell s) => Usable(s) || (saving && s.Range >= dist && OffCooldown(s) && !Affordable(s));
            var ranks = spells.Where(x => IsNuke(x.spell) && Possible(x.spell))
                .GroupBy(x => (x.line.KeyName, x.spell.SpellType, x.spell.DamageType, x.spell.Radius > 0))
                .Select(g => g.OrderByDescending(x => x.spell.Damage * Growth(x.spell, t) / (IsRamping(x.spell) ? x.spell.Frequency : 1000)).First());
            foreach (var x in ranks)
            {
                double hit = Expected(x, t);
                if (x.spell.Radius > 0)
                {
                    if (!AutopilotFight.Aoe) continue;
                    var splash = others.Where(n => n.IsWithinRadius(t, x.spell.Radius + 100)).ToList();
                    if (splash.Any(n => !n.InCombat)) continue;   // never wake monsters that aren't in the fight
                    foreach (var n in splash.Where(n => n.IsWithinRadius(t, x.spell.Radius)).Take(8)) hit += Expected(x, n) * 0.6;
                }
                // Low on power in a fight that isn't nearly won: the most damage per point of power instead of per second.
                options.Add((x, saving ? hit / Math.Max(1, PowerCost(x.spell)) : hit * Growth(x.spell, t) * 1000 / (IsRamping(x.spell) ? x.spell.Frequency : Math.Max(250, CastMs(x.spell)))));
            }
            long tick = Environment.TickCount64;
            if (options.Count == 0 || !Affordable(options.OrderByDescending(o => o.dps).First().x.spell)) _noPowerMs += Math.Min(2000, tick - _meterTick);
            _meterTick = tick;
            if (options.Count == 0) return;
            options = options.OrderByDescending(o => o.dps).ToList();
            var best = options[0];
            if (!Affordable(best.x.spell)) return;

            // A resist debuff first, when the damage it adds while it lasts is worth more than the time it takes to cast.
            if (t.HealthPercent > 25)
            {
                foreach (var g in spells.Where(x => x.spell.Target == eSpellTarget.ENEMY && x.spell.Radius == 0 && Usable(x.spell)
                                                    && x.spell.SpellType.ToString().EndsWith("ResistDebuff")).GroupBy(x => x.spell.SpellType))
                {
                    var debuff = g.OrderByDescending(x => x.spell.Value).First();
                    string kind = g.Key.ToString().Replace("ResistDebuff", "");
                    var with = options.Where(o => o.x.spell.DamageType.ToString() == kind && o.x.spell.SpellType != eSpellType.Bolt).FirstOrDefault();
                    if (with.x.spell == null || Has(t, debuff.spell) || !Debuffable(t, with.x.spell.DamageType)) continue;
                    double lasts = debuff.spell.Duration * (100 - Math.Max(0, t.GetResist(debuff.spell.DamageType))) / 100.0, takes = CastMs(debuff.spell);
                    double plain = Expected(with.x, t);
                    if (plain <= 0 || lasts < 2000) continue;
                    double boosted = with.dps * Expected(with.x, t, debuff.spell.Value) / plain;
                    if (boosted * lasts < best.dps * (lasts + takes) * 1.05) continue;
                    if (FightCast(debuff, t)) return;
                }
            }
            foreach (var o in options) if (FightCast(o.x, t)) return;
        }
    }
}
