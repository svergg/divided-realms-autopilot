// Owner, 12/25: "max out power and end regen".
// "can you make it so everyone is always full of them both": twice a second, power and endurance back to full (not health).
// /autopilot regen on | off | raid on | raid off | breath on | breath off     raid: the companions in your group or raid too.
using System;
using System.Linq;
using DOL.GS.PacketHandler;

namespace DOL.GS.Autopilot
{
    public static class AutopilotRegen
    {
        public static bool Enabled = true;
        public static bool Raid = true;
        public static bool Breath = true;
        private const string Kept = "DR.Autopilot.Regen";
        private static ECSGameTimer _timer;

        public static void Start()
        {
            if (AppDomain.CurrentDomain.GetData(Kept) is bool[] k && k.Length >= 2) { Enabled = k[0]; Raid = k[1]; if (k.Length > 2) Breath = k[2]; }
            _timer = new ECSGameTimer(null, Tick, 1000);
        }

        public static void Stop() { _timer?.Stop(); _timer = null; }

        private static int Tick(ECSGameTimer t)
        {
            try
            {
                // "i need auto water breathing": always, for every character. A potion or a trial that ends takes it away; it is back at once.
                if (Breath)
                    foreach (var client in ClientService.Instance.GetClients())
                        if (client?.Player is { IsAlive: true, ObjectState: GameObject.eObjectState.Active, CanBreathUnderWater: false } diver)
                            diver.CanBreathUnderWater = true;
                if (!Enabled) return 500;
                foreach (var client in ClientService.Instance.GetClients())
                {
                    if (client?.Player is not GamePlayer p) continue;
                    Fill(p);
                    if (Raid) foreach (var g in AutopilotRaider.Guests(p)) Fill(g);
                    if (Raid && p.Group != null)
                        foreach (var m in p.Group.GetMembersInTheGroup().OfType<GameBot>()) Fill(m);
                }
            }
            catch { return 5000; }
            return 500;
        }

        private static void Fill(GameLiving l)
        {
            if (!l.IsAlive || l.ObjectState != GameObject.eObjectState.Active) return;
            if (l.Mana < l.MaxMana) l.ChangeMana(l, eManaChangeType.Regenerate, l.MaxMana - l.Mana);
            if (l.Endurance < l.MaxEndurance) l.ChangeEndurance(l, eEnduranceChangeType.Regenerate, l.MaxEndurance - l.Endurance);
        }

        public static void Command(GamePlayer p, string val, string val2)
        {
            if (val == "breath")
            {
                Breath = val2 != "off";
                if (!Breath) p.CanBreathUnderWater = false;
                AppDomain.CurrentDomain.SetData(Kept, new[] { Enabled, Raid, Breath });
                p.Out.SendMessage("[Autopilot] Water breathing: " + (Breath ? "always on." : "off."), eChatType.CT_Important, eChatLoc.CL_SystemWindow);
                return;
            }
            if (val == "raid") Raid = val2 != "off";
            else Enabled = val != "off";
            if (val == "raid" && Raid) Enabled = true;
            AppDomain.CurrentDomain.SetData(Kept, new[] { Enabled, Raid, Breath });
            p.Out.SendMessage("[Autopilot] Always full power and endurance: " + (Enabled ? "on" : "off")
                + (Enabled ? (Raid ? ", for your companions too." : ", for you only.") : "."), eChatType.CT_Important, eChatLoc.CL_SystemWindow);
        }
    }
}
