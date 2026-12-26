using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using DOL.Database;

namespace DOL.GS.Autopilot
{
    /// <summary>
    /// A character who levels by himself (AutopilotQuester) looks after his gear like anyone else: what he finds and is better he puts on,
    /// and every few levels he goes to a smith and buys what he lacks with his own money. Nothing is given to him.
    /// </summary>
    public sealed partial class AutopilotSession
    {
        /// <summary>The weapons a class fights with here: main hand, other hand.</summary>
        private static readonly Dictionary<eCharacterClass, (eObjectType right, eObjectType left)> Arms = new()
        {
            [eCharacterClass.Berserker] = (eObjectType.Axe, eObjectType.LeftAxe),
        };

        private int _shoppedAt;
        private long _nextWear, _errandSince;
        private readonly Queue<(GameMerchant from, List<(int slot, DbItemTemplate what)> buy)> _errands = new();
        private bool _respecTried;

        private static readonly int[] ArmorSlots = { 21, 22, 23, 25, 27, 28 };

        private bool RightWeapon(int slot, int type) => !Arms.TryGetValue((eCharacterClass)_p.CharacterClass.ID, out var arms)
            || slot switch { 10 => type == (int)arms.right, 11 => type == (int)arms.left, _ => false };

        private double Worth(int slot, DbInventoryItem i) => i == null || slot is 10 or 11 && !RightWeapon(slot, i.Object_Type) ? -1 : Score(i);

        private void WearBest()
        {
            if (_p.InCombat || _p.IsCasting) return;
            bool changed = false;
            var pack = _p.Inventory.GetItemRange(eInventorySlot.FirstBackpack, eInventorySlot.LastBackpack)?.Where(i => i != null).ToList() ?? new List<DbInventoryItem>();
            foreach (var item in pack.OrderByDescending(Score))
            {
                int type = item.Item_Type;
                if (!WornSlots.Contains(type) || type is 12 or 13 || item.Level > _p.Level || !_p.HasAbilityToUseItem(item.Template)) continue;
                if (type is 10 or 11 && !RightWeapon(type, item.Object_Type)) continue;
                var slots = new List<int> { type };
                if (type == 33) slots.Add(34);
                if (type == 35) slots.Add(36);
                int slot = slots.OrderBy(s => Worth(s, _p.Inventory.GetItem((eInventorySlot)s))).First();
                var worn = _p.Inventory.GetItem((eInventorySlot)slot);
                if (Score(item) <= Worth(slot, worn) + 0.5) continue;
                if (!_p.Inventory.MoveItem((eInventorySlot)item.SlotPosition, (eInventorySlot)slot, 1)) continue;
                changed = true;
                LogEvent(_p.Name, $"Put on {item.Name} (level {item.Level}){(worn != null ? $" instead of {worn.Name} (level {worn.Level})" : "")}.");
            }
            if (!changed) return;
            if (_p.Inventory.GetItem(eInventorySlot.RightHandWeapon) != null && _p.ActiveWeaponSlot != eActiveWeaponSlot.Standard) _p.SwitchWeapon(eActiveWeaponSlot.Standard);
            _p.Out.SendUpdatePlayer();
            _p.Out.SendCharStatsUpdate();
            _p.UpdateEquipmentAppearance();
        }

        /// <summary>True when shopping used this tick.</summary>
        private bool ShopThink()
        {
            if (!_roadRide || _p.InCombat) return false;
            long now = Environment.TickCount64;
            if (!_respecTried)
            {
                _respecTried = true;
                // Points in a second weapon are lost points: the game's own free respec puts that right.
                if ((eCharacterClass)_p.CharacterClass.ID == eCharacterClass.Berserker && _p.GetSpecList().Any(s => s.KeyName is "Hammer" or "Sword" && s.Level > 1))
                {
                    bool done = _p.RespecAll();
                    LogEvent(_p.Name, done ? "Respecced to Axe and Left Axe." : "No respec to be had.");
                    if (done) AutopilotTraining.TrainNow(_p, quiet: false);
                }
            }
            if (now > _nextWear) { _nextWear = now + 60000; WearBest(); SellThink(); }
            if (_errands.Count == 0)
            {
                if (_shoppedAt != 0 && _p.Level < _shoppedAt + 4) return false;
                _shoppedAt = _p.Level;
                PlanErrands();
                _errandSince = now;
                if (_errands.Count == 0) return false;
            }
            var (from, buy) = _errands.Peek();
            if (from.ObjectState != GameObject.eObjectState.Active || now - _errandSince > 6 * 60000)
            {
                LogEvent(_p.Name, $"Did not get to {from.Name}; going without.");
                _errands.Dequeue(); _errandSince = now;
                return true;
            }
            State = $"shopping at {from.Name}'s";
            _goQuestId = 0;
            if (!GoTo(from)) return true;
            _p.TargetObject = from;
            foreach (var (slot, what) in buy)
            {
                if (_p.GetCurrentMoney() < what.Price) { LogEvent(_p.Name, $"Can't afford {what.Name}."); continue; }
                from.OnPlayerBuy(_p, slot, 1);
                LogEvent(_p.Name, $"Bought {what.Name} (level {what.Level}) from {from.Name} for {Money.GetString(what.Price)}.");
            }
            _errands.Dequeue(); _errandSince = now;
            WearBest();
            return true;
        }

        private void PlanErrands()
        {
            var best = new Dictionary<int, (GameMerchant m, int slot, DbItemTemplate t, double worth)>();
            var arms = Arms.TryGetValue((eCharacterClass)_p.CharacterClass.ID, out var a) ? a : default;
            foreach (var o in _p.CurrentRegion.Objects)
            {
                if (o is not GameMerchant m || m.GetType() != typeof(GameMerchant) || m.ObjectState != GameObject.eObjectState.Active || m.Realm != _p.Realm || m.TradeItems == null) continue;
                int far = _p.GetDistanceTo(m);
                if (far > 30000) continue;
                foreach (DictionaryEntry e in m.TradeItems.GetAllItems())
                {
                    if (e.Value is not DbItemTemplate t || t.Level > _p.Level || t.Level < 1 || t.Price <= 0 || t.Price > _p.GetCurrentMoney() / 10) continue;
                    int slot = t.Item_Type;
                    bool weapon = slot is 10 or 11 && arms.right != default && RightWeapon(slot, t.Object_Type);
                    if (!weapon && !(ArmorSlots.Contains(slot) && t.Object_Type is >= 32 and <= 38) || !_p.HasAbilityToUseItem(t)) continue;
                    double worth = t.DPS_AF * Math.Max(50, t.Quality) / 100.0 * (weapon ? 2.0 : 0.6);
                    if (worth <= Worth(slot, _p.Inventory.GetItem((eInventorySlot)slot)) * 1.1 + 1) continue;
                    worth -= far / 4000.0;                       // the next smith will do
                    if (best.TryGetValue(slot, out var had) && had.worth >= worth) continue;
                    best[slot] = (m, (int)e.Key, t, worth);
                }
            }
            foreach (var g in best.Values.GroupBy(b => b.m).OrderBy(g => _p.GetDistanceTo(g.Key)))
                _errands.Enqueue((g.Key, g.Select(b => (b.slot, b.t)).ToList()));
            if (_errands.Count > 0) LogEvent(_p.Name, "Shopping: " + string.Join("; ", _errands.Select(e => $"{e.from.Name}: {string.Join(", ", e.buy.Select(b => $"{b.what.Name} ({b.what.Level})"))}")));
        }
    }
}
