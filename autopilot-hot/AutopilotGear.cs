// Divided Realms Autopilot - wears better gear it finds.
// Every minute out of combat it looks through the backpack for armor, jewelry and weapons the character can use
// that score higher than what is worn in the same slot, and puts them on (the old piece goes to the backpack).
// The score favours the class's own stats, hit points and power, then armor
// factor or weapon damage. /autopilot gear on|off; /autopilot gear now.

using System;
using System.Collections.Generic;
using System.Linq;
using DOL.Database;

namespace DOL.GS.Autopilot
{
    public sealed partial class AutopilotSession
    {
        public static bool GearEnabled = false;
        private long _nextGearCheck;

        private static readonly HashSet<int> WornSlots = new()
        {
            10, 11, 12, 13,                 // right hand, left hand, two-handed, ranged
            21, 22, 23, 24, 25, 26, 27, 28, // jewel (24), head, hands, feet, torso, cloak, legs, arms
            29, 32, 33, 34, 35, 36,         // neck, waist, wrists, rings
        };

        private double BonusWeight(int type)
        {
            var cc = _p.CharacterClass;
            var prop = (eProperty)type;
            if (cc != null)
            {
                if ((int)prop == (int)cc.PrimaryStat) return 3.0;
                if ((int)prop == (int)cc.SecondaryStat) return 2.0;
                if ((int)prop == (int)cc.TertiaryStat) return 1.5;
                if ((int)prop == (int)cc.ManaStat && cc.ManaStat != eStat.UNDEFINED) return 2.5;
            }
            return prop switch
            {
                eProperty.Constitution => 1.5,
                eProperty.MaxHealth => 0.25,
                eProperty.PowerPool => cc?.ClassType == eClassType.PureTank ? 0.1 : 2.0,
                eProperty.Quickness or eProperty.Dexterity => 0.8,
                _ => 0.5,
            };
        }

        private double Score(DbInventoryItem i)
        {
            if (i == null) return -1;
            double s = 0;
            var bonuses = new (int type, int val)[]
            {
                (i.Bonus1Type, i.Bonus1), (i.Bonus2Type, i.Bonus2), (i.Bonus3Type, i.Bonus3), (i.Bonus4Type, i.Bonus4),
                (i.Bonus5Type, i.Bonus5), (i.Bonus6Type, i.Bonus6), (i.Bonus7Type, i.Bonus7), (i.Bonus8Type, i.Bonus8),
                (i.Bonus9Type, i.Bonus9), (i.Bonus10Type, i.Bonus10), (i.ExtraBonusType, i.ExtraBonus),
            };
            foreach (var (t, v) in bonuses) if (t > 0 && v > 0) s += v * BonusWeight(t);
            bool weapon = i.Item_Type is 10 or 11 or 12 or 13;
            bool fighter = _p.CharacterClass?.ClassType != eClassType.ListCaster;
            double factor = weapon ? (fighter ? 2.0 : 0.3) : 0.6;    // weapon damage matters a lot to fighters
            s += i.DPS_AF * Math.Max(50, i.Quality) / 100.0 * (i.ConditionPercent / 100.0) * factor;
            return s;
        }

        private void CheckGear(bool loud, bool talk = true)
        {
            if (!GearEnabled) return;
            if (!loud && Environment.TickCount64 < _nextGearCheck) return;
            _nextGearCheck = Environment.TickCount64 + 60000;
            if (_p.InCombat || _p.IsCasting) return;

            var inv = _p.Inventory;
            int changed = 0;
            var backpack = inv.GetItemRange(eInventorySlot.FirstBackpack, eInventorySlot.LastBackpack)?.ToList() ?? new List<DbInventoryItem>();
            foreach (var item in backpack.OrderByDescending(Score))
            {
                if (item == null || !WornSlots.Contains(item.Item_Type)) continue;
                if (item.Level > _p.Level + 3) continue;
                if (!_p.HasAbilityToUseItem(item.Template)) continue;

                // Rings and wrists have two slots: compare with the weaker one.
                var slots = new List<eInventorySlot> { (eInventorySlot)item.Item_Type };
                if (item.Item_Type == 33) slots.Add((eInventorySlot)34);
                if (item.Item_Type == 35) slots.Add((eInventorySlot)36);
                // Keep the weapon setup: a one-handed weapon never replaces a worn two-hander, and back.
                if (item.Item_Type is 10 or 11 && inv.GetItem((eInventorySlot)12) != null) continue;
                if (item.Item_Type == 12 && (inv.GetItem((eInventorySlot)10) != null || inv.GetItem((eInventorySlot)11) != null)) continue;

                var target = slots.OrderBy(sl => Score(inv.GetItem(sl))).First();
                var worn = inv.GetItem(target);
                if (Score(item) <= Score(worn) + 0.5) continue;

                var from = (eInventorySlot)item.SlotPosition;
                if (inv.MoveItem(from, target, 1))
                {
                    changed++;
                    // A better cloak takes over the guild emblem.
                    if (target == eInventorySlot.Cloak && item.Emblem == 0 && _p.Guild is { IsStartingGuild: false, Emblem: not 0 } g)
                    {
                        item.Emblem = g.Emblem;
                        GameServer.Database.SaveObject(item);
                        _p.Out.SendInventorySlotsUpdate(new[] { eInventorySlot.Cloak });
                    }
                    Say($"Put on {item.Name}{(worn != null ? " (instead of " + worn.Name + ")" : "")}.");
                }
            }
            if (changed > 0)
            {
                _p.Out.SendUpdatePlayer();
                _p.Out.SendCharStatsUpdate();
                _p.UpdateEquipmentAppearance();
            }
            else if (loud && talk) Say("Nothing better to wear in your backpack.");
        }

        public void GearNow() => CheckGear(true);
    }
}
