// Owner, 12/23: "set up a auto sell for this group and the other 2". Every minute the loot in the bags is sold on the spot at
// what a merchant pays, for the player and for the guild members in all three groups. (Called helpers take no loot.)
// The player keeps: quest and no-drop items, anything better than what he wears (also for a later level), and things with a
// charge or spell (potions and such). Guild members keep what the server's own rules protect (their upgrades, quest and craft
// items); their coin is theirs, minus the guild dues. Every item sold is written to logs\autopilot-sold.log.
// /autopilot sell on | off | now
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DOL.Database;

namespace DOL.GS.Autopilot
{
    public sealed partial class AutopilotSession
    {
        public static bool SellOn = true;
        private long _nextSell, _sellNote, _soldCoin, _guildCoin;
        private int _soldItems, _guildItems;

        private void SellThink(bool force = false)
        {
            long now = Environment.TickCount64;
            if (!force && (!SellOn || now < _nextSell || !Running)) return;
            _nextSell = now + 60000;
            var log = new List<string>();
            // Better gear on first, so what comes off is sold right away.
            try { if (_p.IsAlive) { CheckGear(true, false); SellMine(log); } } catch (Exception e) { LogEvent(_p.Name, "Selling failed: " + e.GetBaseException().Message); }
            foreach (var b in Recruits.Concat(_crews.SelectMany(c => c.All)).Distinct().Where(b => b.IsAlive && !b.InCombat).ToList())
                try { SellFor(b, log); } catch (Exception e) { LogEvent(_p.Name, $"Selling for {b.Name} failed: {e.GetBaseException().Message}"); }
            if (log.Count > 0)
                try { File.AppendAllLines(Path.Combine(AppContext.BaseDirectory, "logs", "autopilot-sold.log"), log); } catch { }
            if ((_soldItems > 0 || _guildItems > 0) && (force || now > _sellNote))
            {
                _sellNote = now + 10 * 60000;
                Say(DescribeSales());
            }
        }

        public void SellNow() { _sellNote = 0; SellThink(true); }

        public string DescribeSales() => $"Sold so far: {_soldItems} of your items for {Money.GetShortString(_soldCoin)}, {_guildItems} from guild members for {Money.GetShortString(_guildCoin)}.";

        private void SellMine(List<string> log)
        {
            foreach (var i in _p.Inventory.GetItemRange(eInventorySlot.FirstBackpack, eInventorySlot.LastBackpack).ToList())
            {
                if (i == null || i.Price <= 0 || !i.IsDropable) continue;
                // Potions and other things with a spell stay. Outgrown gear goes, spell or guild emblem or not.
                bool gear = WornSlots.Contains(i.Item_Type);
                if (!gear && (i.SpellID > 0 || i.SpellID1 > 0 || i.Charges > 0 || i.Emblem != 0)) continue;
                if (i.Emblem != 0 && _p.Inventory.GetItem((eInventorySlot)i.Item_Type) == null) continue;
                if ((i.Id_nb ?? "").StartsWith("cq_", StringComparison.OrdinalIgnoreCase) || ForQuest(i) || BetterThanWorn(i)) continue;
                long value = (long)i.Price * Math.Max(1, i.Count) / Math.Max(1, i.PackSize) * ServerProperties.Properties.ITEM_SELL_RATIO / 100;
                string name = i.Name; int level = i.Level;
                if (value <= 0 || !_p.Inventory.RemoveItem(i)) continue;
                _p.AddMoney(value);
                _soldCoin += value; _soldItems++;
                log.Add($"{DateTime.Now:MM/dd HH:mm:ss} | {_p.Name} | {name} (level {level}) | {Money.GetShortString(value)}");
            }
        }

        private bool ForQuest(DbInventoryItem i) => _p.GetActiveDataQuests().Any(q =>
            (q.DBDataQuest.StepItemTemplates ?? "").Contains(i.Id_nb, StringComparison.OrdinalIgnoreCase)
            || (q.DBDataQuest.CollectItemTemplate ?? "").Contains(i.Id_nb, StringComparison.OrdinalIgnoreCase));

        private bool BetterThanWorn(DbInventoryItem i)
        {
            if (!WornSlots.Contains(i.Item_Type) || !_p.HasAbilityToUseItem(i.Template)) return false;
            var slots = new List<eInventorySlot> { (eInventorySlot)i.Item_Type };
            if (i.Item_Type == 33) slots.Add((eInventorySlot)34);
            if (i.Item_Type == 35) slots.Add((eInventorySlot)36);
            return slots.Any(s => Score(i) > Score(_p.Inventory.GetItem(s)) + 0.5);
        }

        private void SellFor(GameBot b, List<string> log)
        {
            for (int n = 0; n < 6 && AutonomousBotEconomy.TryEquipBestOwnedUpgrade(b, out var worn); n++)
                log.Add($"{DateTime.Now:MM/dd HH:mm:ss} | {b.Name} | puts on {worn?.Name} (level {worn?.Level})");
            for (int n = 0; n < 40; n++)
            {
                var i = AutonomousBotEconomy.FindVendorTrashCandidate(b);
                if (i == null) return;
                long value = AutonomousBotEconomy.CalculateStandardVendorSaleCopper(i);
                string name = i.Name; int level = i.Level; int slot = i.SlotPosition;
                if (value <= 0 || !b.Inventory.RemoveItem(i)) return;
                long mine = AutonomousBotGuildEconomy.ShareAfterDues(b, value, out long dues, out Guild guild);
                if (!AutonomousBotEconomy.AddMoney(b.DatabaseID, mine)) { b.Inventory.AddItem((eInventorySlot)slot, i); return; }
                if (dues > 0 && !AutonomousBotGuildEconomy.DepositDues(guild, dues)) AutonomousBotEconomy.AddMoney(b.DatabaseID, dues);
                b.MarkAutonomousStateDirty();
                AutonomousBotEconomy.MarkInventoryChanged(b);
                AutonomousBotStatusPersistence.Queue(b, true);
                _guildCoin += value; _guildItems++;
                log.Add($"{DateTime.Now:MM/dd HH:mm:ss} | {b.Name} | {name} (level {level}) | {Money.GetShortString(value)}, dues {Money.GetShortString(dues)}");
            }
        }
    }
}
