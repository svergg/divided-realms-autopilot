// Run and swim speed for the player (owner: "I will need my speed higher than the bot speed"; no water breathing potions).
// Kept per character in autopilot-hot/bars/<name>.speed and applied whether the autopilot is on or off.
using System;
using System.IO;

namespace DOL.GS.Autopilot
{
    public static class PlayerSpeed
    {
        public const int DefaultRun = 350, DefaultSwim = 100;
        private static ECSGameTimer _timer;

        private static string FileOf(GamePlayer p) => Path.Combine(AppContext.BaseDirectory, "autopilot-hot", "bars", p.Name + ".speed");

        public static void Start() => _timer = new ECSGameTimer(null, Tick, 3000);
        public static void Stop() { _timer?.Stop(); _timer = null; }

        /// <summary>The saved run speed and swim bonus (percent), or null when speed is left alone.</summary>
        public static (short run, int swim)? Get(GamePlayer p)
        {
            try
            {
                string f = FileOf(p);
                if (!File.Exists(f)) return null;
                var parts = File.ReadAllText(f).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                return parts.Length == 2 && short.TryParse(parts[0], out short r) && int.TryParse(parts[1], out int s) ? (r, s) : null;
            }
            catch { return null; }
        }

        public static void Set(GamePlayer p, int run, int swim)
        {
            run = Math.Clamp(run, GamePlayer.PLAYER_BASE_SPEED, 600);
            swim = Math.Clamp(swim, 0, 200);
            Directory.CreateDirectory(Path.GetDirectoryName(FileOf(p)));
            File.WriteAllText(FileOf(p), $"{run} {swim}");
            Apply(p, (short)run, swim);
        }

        public static void Off(GamePlayer p)
        {
            try { File.Delete(FileOf(p)); } catch { }
            Apply(p, GamePlayer.PLAYER_BASE_SPEED, 0);
            p.CanBreathUnderWater = false;
        }

        private static void Apply(GamePlayer p, short run, int swim)
        {
            if (swim > 0 && !p.CanBreathUnderWater) p.CanBreathUnderWater = true;
            if (p.MaxSpeedBase == run && p.SpecBuffBonusCategory[eProperty.WaterSpeed] == swim) return;
            p.MaxSpeedBase = run;
            // Nothing else in the game uses the "spec" half of water speed, so it can simply be set.
            p.SpecBuffBonusCategory[eProperty.WaterSpeed] = swim;
            p.Out.SendUpdateMaxSpeed();
        }

        private static int Tick(ECSGameTimer t)
        {
            try
            {
                foreach (var c in ClientService.Instance.GetClients())
                {
                    var p = c?.Player;
                    if (p == null || p.ObjectState != GameObject.eObjectState.Active) continue;
                    var want = Get(p);
                    if (want.HasValue) Apply(p, want.Value.run, want.Value.swim);
                }
            }
            catch { }
            return 3000;
        }
    }
}
