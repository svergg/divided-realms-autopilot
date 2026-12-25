// Owner, 12/25: "can you list all my loot in the tc to sell".
// /autopilot tc        - goes to the Realm Exchange (like /tc) and puts every tradable backpack item up for sale.
// /autopilot tc back   - takes your unsold listings back into the backpack, as far as it has room.
// Everything goes through the broker's own windows and rules, the way it does by hand. Worn gear is never touched.
using System;
using System.Collections.Generic;
using System.Linq;
using DOL.Database;
using DOL.GS.PacketHandler;

namespace DOL.GS.Autopilot
{
    public static class AutopilotExchange
    {
        private const string PageProperty = "OfflineRealmExchange.ListingsPage";

        private static void Say(GamePlayer p, string text) =>
            p.Out.SendMessage("[Autopilot] " + text, eChatType.CT_Important, eChatLoc.CL_SystemWindow);

        private static RealmExchangeBroker Broker(GamePlayer p) => DOL.GS.Commands.TeleportToExchangeCommandHandler.FindBroker(p.Realm,
            WorldMgr.GetRegion(DOL.GS.Commands.TeleportToExchangeCommandHandler.CapitalRegion(p.Realm))?.Objects.OfType<GameNPC>());

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Busy = new();
        /// <summary>On the way there or listing.</summary>
        public static bool IsBusy(GamePlayer p) => Busy.ContainsKey(p.InternalID);

        public static void Command(GamePlayer p, string val)
        {
            if (!p.IsAlive || p.InCombat) { Say(p, "Not while you are dead or fighting."); return; }
            var broker = Broker(p);
            if (broker == null) { Say(p, "The Realm Exchange broker isn't there right now."); return; }
            if (p.CurrentRegionID != broker.CurrentRegionID) AutopilotRaid.SendHome(p);
            if (!p.IsWithinRadius(broker, 200)) new DOL.GS.Commands.TeleportToExchangeCommandHandler().OnCommand(p.Client, new[] { "&tc" });
            int waited = 0;
            Busy[p.InternalID] = true;
            new ECSGameTimer(p, _ =>
            {
                try
                {
                    if (p.Client == null || p.ObjectState == GameObject.eObjectState.Deleted) { Busy.TryRemove(p.InternalID, out bool _); return 0; }
                    if (p.ObjectState != GameObject.eObjectState.Active || !p.IsWithinRadius(broker, 200))
                    {
                        if (++waited < 60) return 1000;
                        Say(p, "I didn't reach the Realm Exchange, so nothing was listed.");
                        Busy.TryRemove(p.InternalID, out bool _);
                        return 0;
                    }
                    if (val == "back") TakeBack(p, broker); else ListAll(p, broker);
                }
                catch (Exception e) { Say(p, "Stopped: " + e.Message); AutopilotSession.LogEvent(p.Name, "Exchange error: " + e); }
                Busy.TryRemove(p.InternalID, out bool _);
                return 0;
            }, 2500);
        }

        /// <summary>What the gamebots would ask for it, and never less than a merchant would pay.</summary>
        private static int PriceOf(DbInventoryItem item)
        {
            long market = AutonomousBotEconomy.RecommendListingPrice(item);
            long merchant = item.Price * Math.Max(1, item.Count) / Math.Max(1, item.PackSize) * ServerProperties.Properties.ITEM_SELL_RATIO / 100;
            return (int)Math.Clamp(Math.Max(market, merchant), 1, 2_000_000_000);
        }

        private static bool Open(GamePlayer p, RealmExchangeBroker broker, int page)
        {
            p.TempProperties.SetProperty(PageProperty, page);
            broker.WhisperReceive(p, "manage my listings");
            return p.ActiveInventoryObject == broker;
        }

        private static void ListAll(GamePlayer p, RealmExchangeBroker broker)
        {
            int page = 0;
            if (!Open(p, broker, page)) { Say(p, "The broker didn't open your listings."); return; }
            int listed = 0, kept = 0; long total = 0;
            var log = new List<string>();
            for (var slot = eInventorySlot.FirstBackpack; slot <= eInventorySlot.LastBackpack; slot++)
            {
                var item = p.Inventory.GetItem(slot);
                if (item == null) continue;
                if (!item.IsTradable) { kept++; continue; }
                int free = Free(p, broker);
                while (free < 0 && page < 20) { if (!Open(p, broker, ++page)) break; free = Free(p, broker); }
                if (free < 0) break;
                int price = PriceOf(item);
                string label = (item.Count > 1 ? item.Count + " " : "") + item.Name;
                if (!broker.MoveItem(p, slot, (eInventorySlot)free, 0) || p.Inventory.GetItem(slot) != null) { kept++; log.Add("not moved: " + label); continue; }
                // The price window counts slots from 0.
                if (!broker.SetSellPrice(p, (eInventorySlot)(free - (int)broker.FirstClientSlot), (uint)price)) { log.Add("no price: " + label); continue; }
                listed++; total += price;
                log.Add($"{label} {Money.GetString(price)}");
            }
            Open(p, broker, 0);
            Say(p, $"Listed {listed} items for {Money.GetString(total)} in all. {kept} can't be traded and stay with you. Money from sales waits at this broker: Claim sale proceeds.");
            AutopilotSession.LogEvent(p.Name, $"Exchange: listed {listed}, kept {kept}, asking {Money.GetString(total)}: " + string.Join("; ", log));
        }

        private static int Free(GamePlayer p, RealmExchangeBroker broker)
        {
            var used = broker.GetClientInventory(p);
            for (int s = (int)broker.FirstClientSlot; s < (int)broker.FirstClientSlot + 100; s++) if (!used.ContainsKey(s)) return s;
            return -1;
        }

        private static void TakeBack(GamePlayer p, RealmExchangeBroker broker)
        {
            int back = 0;
            for (int page = 0; page < 20; page++)
            {
                if (!Open(p, broker, page)) break;
                foreach (int s in broker.GetClientInventory(p).Keys.OrderBy(x => x).ToList())
                {
                    var to = p.Inventory.FindFirstEmptySlot(eInventorySlot.FirstBackpack, eInventorySlot.LastBackpack);
                    if (to == eInventorySlot.Invalid) { page = 99; break; }
                    if (broker.MoveItem(p, (eInventorySlot)s, to, 0) && p.Inventory.GetItem(to) != null) back++;
                }
            }
            Open(p, broker, 0);
            Say(p, $"Took back {back} items. {broker.GetDbItems(p).Count()} are still listed.");
        }
    }
}
