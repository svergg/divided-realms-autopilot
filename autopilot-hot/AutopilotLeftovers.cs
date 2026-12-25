// Up to version 3.0 summoned wave monsters came back by themselves a few minutes after dying (RespawnInterval 0 means "default",
// not "never") and filled the camps. This takes those old ones away whenever they show up. Only monsters with exactly the make-up
// the wave spawner gives them are touched: script-made, never saved, plain GameNPC, speed 200, no roaming, aggro range 1000.
using System;
using System.Linq;
using DOL.AI.Brain;

namespace DOL.GS.Autopilot
{
    public static class AutopilotLeftovers
    {
        public const string Mark = "AutopilotWaveMob";
        private static ECSGameTimer _timer;
        private static int _removed; private static long _nextNote;

        public static void Start() { _timer = new ECSGameTimer(null, Tick, 3000); }
        public static void Stop() { _timer?.Stop(); _timer = null; }

        private static int Tick(ECSGameTimer t)
        {
            try
            {
                foreach (var region in WorldMgr.GetAllRegions())
                    foreach (var m in region.Objects.OfType<GameNPC>().Where(Ours).ToList())
                    {
                        m.RespawnInterval = -1;
                        m.Delete();
                        _removed++;
                    }
                if (_removed > 0 && Environment.TickCount64 > _nextNote)
                {
                    _nextNote = Environment.TickCount64 + 300000;
                    AutopilotSession.LogEvent("server", $"Leftover wave monsters removed: {_removed}.");
                    _removed = 0;
                }
            }
            catch (Exception e) { AutopilotSession.LogEvent("server", "Leftovers failed: " + e.GetBaseException().Message); return 300000; }
            return 180000;
        }

        private static bool Ours(GameNPC m) =>
            m != null && m.GetType() == typeof(GameNPC) && m.ObjectState == GameObject.eObjectState.Active && m.Realm == eRealm.None
            && m.LoadedFromScript && !m.SaveInDB && m.RespawnInterval > 0 && m.MaxSpeedBase == 200 && m.RoamingRange == 0
            && m.Brain is StandardMobBrain b && b.GetType() == typeof(StandardMobBrain) && b.AggroRange == 1000
            && !m.TempProperties.GetProperty<bool>(Mark);
    }
}
