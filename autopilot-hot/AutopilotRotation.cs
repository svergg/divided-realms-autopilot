// Living Server Autopilot - Bonedancer combat rotation.
//
// Based on classic Bonedancer play as players describe it (Camelot Herald class library, Freddyshouse and Uthgard
// forums): let the commander tank, debuff once it's hitting, put the DoTs on, then nuke; heal the commander and
// lifetap when needed. In order:
//   out of combat: self Magic Shield; commander Str/Con, Dex/Qui, damage add and ablative buffs (kept up)
//   1. send the commander and wait until it is hitting the target (so it holds the monster's attention)
//   2. heal the commander when it is below 50%
//   3. instant lifedrain when our own health is below 65%
//   4. Dex debuff, then Str debuff (instant)
//   5. DoTs: baseline Bone Army DoT, then the spec-line DoT, each kept on the target
//   6. damage + snare (Bone Mystics) when it's off cooldown
//   7. best nuke (Darkness direct damage), spammed
//   8. instant lifedrain as a filler whenever it's ready
// /autopilot rotation shows what it would cast now.

using System;
using System.Collections.Generic;
using System.Linq;
using DOL.GS.Spells;
using DOL.GS.Styles;

namespace DOL.GS.Autopilot
{
    public sealed partial class AutopilotSession
    {
        private long _engagedAt;
        private GameNPC _engagedTarget;
        private long _nextBuffCheck;
        internal int _commanderSpellLevel;
        internal GameLiving _commanderBody;

        private static readonly string[] PetBuffTypes =
        {
            nameof(eSpellType.StrengthConstitutionBuff), nameof(eSpellType.DexterityQuicknessBuff),
            nameof(eSpellType.DamageAdd), nameof(eSpellType.AblativeArmor),
        };

        /// <summary>True if the living already carries this spell, or (anyRankSameType) any spell of the same kind.</summary>
        private static bool Has(GameLiving l, Spell s, bool anyRankSameType = true)
        {
            if (l == null) return false;
            foreach (var e in l.effectListComponent.GetSpellEffects())
            {
                var sp = e?.SpellHandler?.Spell;
                if (sp == null) continue;
                if (sp.ID == s.ID) return true;
                if (anyRankSameType && sp.SpellType == s.SpellType) return true;
            }
            return false;
        }

        private (Spell spell, SpellLine line) Best(Func<Spell, bool> where) =>
            UsableSpells().Where(x => where(x.spell)).OrderByDescending(x => x.spell.Level).FirstOrDefault();

        private bool Ready(Spell s) => s != null && OffCooldown(s) && Affordable(s) && !(_blockedSpells.TryGetValue(s.ID, out long until) && Environment.TickCount64 < until);

        // A spell the game keeps refusing (wrong target, not in view...) is left alone for a while, so it can't block the others.
        private readonly Dictionary<int, long> _blockedSpells = new();
        private int _lastCastId, _lastCastRefusals;
        private long _lastCastAt;

        /// <summary>Before the next cast: did the last one really start? False while it's too early to tell.</summary>
        private bool LastCastSettled()
        {
            long now = Environment.TickCount64;
            if (_lastCastId == 0) return true;
            if (now - _lastCastAt < Math.Min(700, _lastCastLength * 0.9)) return false;
            if (!_lastCastSeen && now - _lastCastAt < Math.Min(1500, _lastCastLength * 0.9))
            {
                // Idle again before the cast can have finished: the game refused it. (A fast caster needs about 1 second for a
                // spell; a fixed 1.5 seconds took her good casts for refusals and locked out the best spells, 12/25.)
                if (++_lastCastRefusals >= 3)
                {
                    _blockedSpells[_lastCastId] = now + (AutopilotFight.IsOn(_p) || _p.CharacterClass?.ClassType == eClassType.ListCaster ? 2000 : 20000);   // in fight mode it is mostly interruptions
                    LogEvent(_p.Name, $"The game keeps refusing {SkillBase.GetSpellByID(_lastCastId)?.Name}; using something else for a moment.");
                    _lastCastRefusals = 0;
                }
            }
            else _lastCastRefusals = 0;
            _lastCastId = 0;
            return true;
        }
        /// <summary>Remembers that the cast really started, and lets go of a held spell once its monster is dead.</summary>
        private void WhileCasting()
        {
            if (Environment.TickCount64 - _lastCastAt > 200) _lastCastSeen = true;
            var c = _p.castingComponent;
            if (c.IsFocusChanneling && c.SpellHandler is SpellHandler h && h.Spell.IsHarmful && (h.Target == null || !h.Target.IsAlive || h.Target.ObjectState != GameObject.eObjectState.Active))
                h.CancelFocusSpells();
        }
        private double _lastCastLength = 2000;
        private bool _lastCastSeen;      // seen casting for a while, so it did start (an interrupted spell isn't a refused one)
        private void NoteCast(Spell s)
        {
            if (s.CastTime <= 0) return;
            _lastCastId = s.ID; _lastCastAt = Environment.TickCount64; _lastCastSeen = false;
            _lastCastLength = CastMs(s);
        }

        private readonly Dictionary<int, (long at, double ms)> _castMs = new();
        /// <summary>How long this character really needs for the spell now, in milliseconds.</summary>
        private double CastMs(Spell s)
        {
            if (s.CastTime <= 0) return 0;
            long now = Environment.TickCount64;
            if (_castMs.TryGetValue(s.ID, out var k) && now - k.at < 5000) return k.ms;
            double ms = s.CastTime;
            var line = UsableSpells().FirstOrDefault(x => x.spell.ID == s.ID).line;
            if (line != null && ScriptMgr.CreateSpellHandler(_p, s, line) is SpellHandler h) ms = Math.Max(250, h.CalculateCastingTime());
            _castMs[s.ID] = (now, ms);
            return ms;
        }

        /// <summary>What a turret or bomber really does is in its sub-spell.</summary>
        private static bool Attacks(Spell s)
        {
            var sub = s.SubSpellID > 0 ? SkillBase.GetSpellByID(s.SubSpellID) : null;
            return sub != null && sub.Target == eSpellTarget.ENEMY && sub.Damage > 0;
        }

        private bool Cast((Spell spell, SpellLine line) x, GameObject target)
        {
            if (x.spell == null || !Ready(x.spell)) return false;
            var old = _p.TargetObject;
            _p.TargetObject = target;
            if (target != _p && target is GameLiving) FaceTarget(target);
            if (target is GameLiving) _p.TargetInView = true; // the map says the view is clear; the client's flag lags behind
            bool ok = _p.CastSpell(x.spell, x.line);
            if (ok) NoteCast(x.spell);
            if (!ok) _p.TargetObject = old;
            return ok;
        }

        // Kinds that are never "buffs to keep up" even if long and friendly.
        private static readonly HashSet<eSpellType> NotBuffs = new()
        {
            eSpellType.Heal, eSpellType.SummonCommander, eSpellType.SummonMinion, eSpellType.Resurrect,
        };

        /// <summary>
        /// Keeps every long buff up between fights: the best rank of each kind of self/group buff and pet buff the
        /// character knows. New kinds (bladeturn at 19, absorbs at 30+...) are picked up as they're learned.
        /// True if it started a cast.
        /// </summary>
        private bool KeepBuffs(GameLiving pet)
        {
            return KeepBuffsNow(pet);
        }

        // A buff that doesn't stick (a groupmate's better one is on already, say) is not cast over and over.
        private readonly Dictionary<int, long> _buffTried = new();
        private bool BuffTried(Spell s) => _buffTried.TryGetValue(s.ID, out long at) && Environment.TickCount64 - at < 300000;

        private bool KeepBuffsNow(GameLiving pet)
        {
            if (_p.InCombat || _p.IsCasting || !Settled || Environment.TickCount64 < _nextBuffCheck) return false;
            _nextBuffCheck = Environment.TickCount64 + 3000;

            var spells = UsableSpells().Where(x => x.spell.Duration >= 600 && !NotBuffs.Contains(x.spell.SpellType) && !x.spell.SpellType.ToString().StartsWith("Summon")
                                                   && x.spell.Target != eSpellTarget.ENEMY).ToList();
            // Best rank per kind and target.
            var best = spells.GroupBy(x => (x.spell.SpellType, x.spell.Target))
                             .Select(g => g.OrderByDescending(x => x.spell.Level).First()).ToList();

            foreach (var x in best.Where(b => b.spell.Target is eSpellTarget.SELF or eSpellTarget.GROUP))
            {
                if (Has(_p, x.spell) || !Ready(x.spell) || BuffTried(x.spell)) continue;
                if (_steed != null) { Dismount(); return true; }
                _buffTried[x.spell.ID] = Environment.TickCount64;
                return Cast(x, _p);
            }
            if (pet == null || !pet.IsAlive) return false;
            foreach (var x in best.Where(b => b.spell.Target == eSpellTarget.PET))
            {
                if (Has(pet, x.spell) || !Ready(x.spell) || BuffTried(x.spell)) continue;
                if (!_p.IsWithinRadius(pet, x.spell.Range > 0 ? x.spell.Range : 1000)) continue;
                if (_steed != null) { Dismount(); return true; }
                _buffTried[x.spell.ID] = Environment.TickCount64;
                return Cast(x, pet);
            }
            return false;
        }

        /// <summary>Replaces the commander when a stronger commander spell has been learned. True if it acted.</summary>
        private bool UpgradeCommander(GameLiving pet)
        {
            if (pet == null || !pet.IsAlive || _p.InCombat || _p.IsCasting || !Settled) return false;
            var best = Best(s => s.SpellType == eSpellType.SummonCommander);
            if (best.spell == null) return false;
            // Which commander is out: the one we summoned (tracked), or for one summoned before, Bone Boss if it
            // can't hold any minions.
            int currentLevel;
            if (_commanderSpellLevel > 0 && _commanderBody == pet) currentLevel = _commanderSpellLevel;
            else if (pet is CommanderPet cp && cp.SubPetCapacity == 0) currentLevel = 1;
            else return false;
            if (best.spell.Level <= currentLevel) return false;
            if (!Ready(best.spell) || _p.ManaPercent < 60) return false;
            Say($"Learned {best.spell.Name}: replacing the old commander with the stronger one.");
            _p.CommandNpcRelease();
            _lastSummonTry = 0;
            return true;
        }

        private bool Plant((Spell spell, SpellLine line) x, Point3D spot)
        {
            _p.SetGroundTarget(spot.X, spot.Y, spot.Z);
            _p.GroundTargetInView = true;
            if (!_p.CastSpell(x.spell, x.line)) return false;
            NoteCast(x.spell);
            return true;
        }

        /// <summary>Picks and casts the next spell of the fight. Returns what it cast, or null.</summary>
        private string RotationStep(GameLiving pet, bool dryRun = false)
        {
            var t = _target;
            if (t == null || !t.IsAlive) return null;
            int dist = _p.GetDistanceTo(t);
            bool InRange(Spell s) => s.Range == 0 || s.Range >= dist;

            // 1. Let the commander get the monster's attention first.
            if (_engagedTarget != t) { _engagedTarget = t; _engagedAt = Environment.TickCount64; }
            bool petOnIt = pet != null && pet.IsAlive && (t.TargetObject == pet || pet.IsWithinRadius(t, 250));
            bool waited = Environment.TickCount64 - _engagedAt > 4000;
            bool targetOnMe = t.TargetObject == _p;
            if (pet != null && pet.IsAlive && !petOnIt && !waited && !targetOnMe) return dryRun ? "(waiting for the commander to engage)" : null;

            if (!dryRun && !LastCastSettled()) return null;
            // Casters without a pet hunt with fight mode's own choice: the most damage per second. The list below is made for a
            // Bonedancer and had a Warlock tap life with a level 3 spell whenever she was hurt (12/25).
            if (pet == null && !dryRun && _p.CharacterClass?.ID != (int)eCharacterClass.Animist && (_p.CharacterClass?.ClassType == eClassType.ListCaster || IsHeretic) && !MeleeClass())
            {
                if (_p.TargetObject != t) { _p.TargetObject = t; _p.Out.SendChangeTarget(t); }
                // A Heretic's fire grows for as long as it is held on the same monster.
                if (_p.castingComponent.IsFocusChanneling && _p.castingComponent.SpellHandler?.Target == t && t.IsAlive) return null;
                if (_fightLogged != t || Environment.TickCount64 - _meterStart > 60000) MeterOn(t);   // also tells whether the spells land
                _p.TargetInView = true;
                _lastFightSpell = null;
                CasterStep(t);
                if (_lastFightSpell != null) return "best damage: " + _lastFightSpell;
                return null;
            }
            var choices = new List<((Spell spell, SpellLine line) x, GameObject on, string why)>();

            // 0. Animist, bomb heavy (owner 2026-12-22): bombers first - they fly to the target and explode - then
            //    fire-and-forget turrets dropped at the target's feet (ground target) while the bomber is cooling down.
            if (_p.CharacterClass?.ID == (int)eCharacterClass.Animist)
            {
                bool camp = WavesOn && _campGt != null && _p.IsWithinRadius(_campGt, 950);
                var spot = camp ? _campGt : _p.IsWithinRadius(t, 900) ? new Point3D(t.X, t.Y, t.Z) : null;
                if (camp && !dryRun && KeepShrooms(50)) return "mushroom at the camp";
                // Main turret first, near the fight, when none is out.
                var main = Best(s => s.SpellType == eSpellType.SummonAnimistPet);
                if (spot != null && !dryRun && _p.ControlledBrain == null && Ready(main.spell) && Plant(main, spot)) return "main turret: " + main.spell.Name;
                // Then a few attacking mushrooms.
                var fnf = Best(s => (s.SpellType == eSpellType.SummonAnimistFnF || s.SpellType == eSpellType.SummonAnimistFnFCustom) && Attacks(s));
                if (!camp && spot != null && !dryRun && _p.ManaPercent > 40 && Ready(fnf.spell) && MyMushroomsNear(t) < 3 && Plant(fnf, spot)) return "mushroom: " + fnf.spell.Name;
                // Then bombers at the target (only the ones for enemies: the healing ones are bombers too).
                choices.Add((Best(s => s.SpellType == eSpellType.Bomber && s.Target == eSpellTarget.ENEMY && InRange(s)), t, "bomber"));
            }

            // 1b. Heal ourselves when low (classes with heals).
            if (_p.HealthPercent < 45)
                choices.Add((Best(s => s.SpellType == eSpellType.Heal && (s.Target == eSpellTarget.SELF || s.Target == eSpellTarget.REALM || s.Target == eSpellTarget.GROUP)), _p, "heal myself"));
            // 2. Pet heal.
            if (pet != null && pet.IsAlive && pet.HealthPercent < 50)
                choices.Add((Best(s => s.SpellType == eSpellType.Heal && (s.Target == eSpellTarget.PET || s.Target == eSpellTarget.REALM)), pet, "heal the pet"));
            // 3. Lifedrain when hurt.
            if (_p.HealthPercent < 65)
                choices.Add((Best(s => s.SpellType == eSpellType.Lifedrain && s.Level >= _p.Level / 2 && InRange(s)), t, "lifedrain (hurt)"));
            // 4. Debuffs.
            var dex = Best(s => s.SpellType == eSpellType.DexterityDebuff && InRange(s));
            if (dex.spell != null && !Has(t, dex.spell)) choices.Add((dex, t, "Dex debuff"));
            var str = Best(s => s.SpellType == eSpellType.StrengthDebuff && InRange(s));
            if (str.spell != null && !Has(t, str.spell)) choices.Add((str, t, "Str debuff"));
            // 4b. Any other kind of debuff learned later (body resist debuff at 22, ...), best rank, once.
            foreach (var g in UsableSpells().Where(x => x.spell.Target == eSpellTarget.ENEMY && x.spell.SpellType.ToString().EndsWith("Debuff")
                                                       && x.spell.SpellType != eSpellType.DexterityDebuff && x.spell.SpellType != eSpellType.StrengthDebuff
                                                       && InRange(x.spell))
                                            .GroupBy(x => x.spell.SpellType))
            {
                var d = g.OrderByDescending(x => x.spell.Level).First();
                if (!Has(t, d.spell)) choices.Add((d, t, "debuff"));
            }
            // 5. DoTs, one per spell line.
            foreach (var lineName in UsableSpells().Where(x => x.spell.SpellType == eSpellType.DamageOverTime && x.spell.Target == eSpellTarget.ENEMY)
                                                   .Select(x => x.line.KeyName).Distinct().ToList())
            {
                var dot = Best(s => s.SpellType == eSpellType.DamageOverTime && InRange(s) && LineOf(s) == lineName);
                if (dot.spell != null && !Has(t, dot.spell, anyRankSameType: false)) choices.Add((dot, t, "DoT (" + lineName + ")"));
            }
            // 6. Damage + snare.
            var dsd = Best(s => s.SpellType == eSpellType.DamageSpeedDecrease && InRange(s));
            if (dsd.spell != null && !Has(t, dsd.spell)) choices.Add((dsd, t, "damage + snare"));
            // 7. Nuke.
            choices.Add((Best(s => (s.SpellType == eSpellType.DirectDamage || s.SpellType == eSpellType.Bolt) && s.Target == eSpellTarget.ENEMY && InRange(s)), t, "nuke"));
            // 8. Lifedrain filler.
            choices.Add((Best(s => s.SpellType == eSpellType.Lifedrain && s.Level >= _p.Level / 2 && InRange(s)), t, "lifedrain"));

            foreach (var (x, on, why) in choices)
            {
                if (x.spell == null || !Ready(x.spell)) continue;
                if (dryRun) return $"{why}: {x.spell.Name}";
                if (Cast(x, on)) return $"{why}: {x.spell.Name}";
            }
            return null;
        }

        private bool IsHeretic => _p.CharacterClass?.ID == (int)eCharacterClass.Heretic;

        /// <summary>Tanks always fight in melee; hybrids too (and cast when they have the power); casters only without damage spells.</summary>
        private bool MeleeClass()
        {
            if (IsHeretic && UsableSpells().Any(x => x.spell.SpellType == eSpellType.RampingDamageFocus)) return false;   // a hybrid on paper, a caster in play
            var type = _p.CharacterClass?.ClassType ?? eClassType.ListCaster;
            if (type == eClassType.PureTank || type == eClassType.Hybrid) return true;
            return !UsableSpells().Any(x => x.spell.Target == eSpellTarget.ENEMY && x.spell.Damage > 0);
        }

        /// <summary>Keeps auto-attack going and queues the best weapon style that can be used right now.</summary>
        private void Melee()
        {
            var t = _target;
            if (t == null || !t.IsAlive) return;
            FaceTarget(t);
            if (!_p.IsAttacking || _p.TargetObject != t)
            {
                _p.TargetObject = t;
                _p.attackComponent.RequestStartAttack(t);
            }
            if (_p.styleComponent.NextCombatStyle != null || _p.EndurancePercent < 15 || _p.ActiveWeapon == null) return;
            var last = _p.attackComponent.attackAction?.LastAttackData;
            // By what it does, not by its level: Razor Edge (39) hits for less than Whirling Spear (34). A style that opens a stronger
            // one counts as the mean of the two.
            var styles = _p.GetAllUsableSkills().Select(e => e.Item1).OfType<Style>().ToList();
            double After(Style s) => styles.Where(f => f.OpeningRequirementType == Style.eOpening.Offensive
                && f.AttackResultRequirement == Style.eAttackResultRequirement.Style && f.OpeningRequirementValue == s.ID).Select(f => f.GrowthRate).DefaultIfEmpty(0).Max();
            var style = styles.Where(s => StyleProcessor.CanUseStyle(last, _p, s, _p.ActiveWeapon))
                .OrderByDescending(s => Math.Max(s.GrowthRate, (s.GrowthRate + After(s)) / 2)).ThenByDescending(s => s.SpecLevelRequirement).FirstOrDefault();
            if (style != null) _p.styleComponent.NextCombatStyle = style;
        }

        private readonly Dictionary<int, string> _lineOfSpell = new();
        private string LineOf(Spell s)
        {
            if (_lineOfSpell.TryGetValue(s.ID, out var l)) return l;
            foreach (var (sp, line) in UsableSpells())
                _lineOfSpell[sp.ID] = line.KeyName;
            return _lineOfSpell.TryGetValue(s.ID, out l) ? l : "";
        }

        public void RotationReport()
        {
            var pet = _p.ControlledBrain?.Body;
            Say(_p.CharacterClass?.ID == (int)eCharacterClass.Animist ? "Rotation: bombers, up to 5 mushrooms at the target, then nukes." : "Rotation: pet first, debuffs, DoTs, nukes; heals when hurt.");
            if (_target != null) Say("Next on " + _target.Name + ": " + (RotationStep(pet, dryRun: true) ?? "nothing ready"));
            else Say("No target right now.");
        }
    }
}
