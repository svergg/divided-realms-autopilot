// Living Server Autopilot - entry points used by the host script (scripts/Autopilot/AutopilotHost.cs).
// The host compiles this folder (autopilot-hot) while the server runs, calls Shutdown() on the old version and
// Startup() on the new one, and forwards /autopilot to OnCommand.

using System;
using System.Collections.Generic;
using System.Linq;

namespace DOL.GS.Autopilot
{
    public static class AutopilotEntry
    {
        public const string Version = "Divided Realms Autopilot 4.0 (2026-12-25)";

        public static void Startup(string[] resume)
        {
            QuestWaypoints.OnScriptLoaded(null, null, EventArgs.Empty);
            AutopilotTraining.OnScriptLoaded(null, null, EventArgs.Empty);

            PlayerSpeed.Start();
            AutopilotBars.Start();
            AutopilotLeftovers.Start();
            AutopilotFight.Resume();
            AutopilotRegen.Start();
            AutopilotToons.Start();
            AutopilotRecruit.Start();
            AutopilotQuester.Start();
            AutopilotRaider.Resume();
            AutopilotRvr.StartByFile();
            var again = new HashSet<string>(resume ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            foreach (var client in ClientService.Instance.GetClients())
            {
                var p = client?.Player;
                if (p == null) continue;
                if (p.ObjectState != GameObject.eObjectState.Active)
                {
                    // Mid-teleport (zoning) at reload time: try again every 2 s for up to a minute, so the autopilot
                    // doesn't stay off after a hot reload that landed during a region change.
                    if (again.Contains(p.Name))
                    {
                        int tries = 0; var pl = p;
                        new ECSGameTimer(null, t =>
                        {
                            if (pl.ObjectState == GameObject.eObjectState.Active && pl.Client != null)
                            {
                                if (!AutopilotRegistry.For(pl).Running) AutopilotRegistry.For(pl).Start(2500, false);
                                return 0;
                            }
                            return ++tries < 30 ? 2000 : 0;
                        }, 2000);
                    }
                    continue;
                }
                if (again.Contains(p.Name))
                {
                    AutopilotRegistry.For(p).Start(2500, false);
                    p.Out.SendMessage("[Autopilot] Updated to a new version and carrying on.", PacketHandler.eChatType.CT_Important, PacketHandler.eChatLoc.CL_SystemWindow);
                }
            }
        }

        public static string[] Shutdown()
        {
            var running = new List<string>();
            foreach (var (_, session) in AutopilotRegistry.Sessions)
            {
                if (session.Running) { running.Add(session.PlayerName); session.Stop(null); }
            }
            AutopilotRegistry.Sessions.Clear();
            QuestWaypoints.StopAll();
            QuestWaypoints.OnScriptUnloaded(null, null, EventArgs.Empty);
            AutopilotTraining.OnScriptUnloaded(null, null, EventArgs.Empty);
            PlayerSpeed.Stop();
            AutopilotBars.Stop();
            AutopilotRaider.StopAll();
            AutopilotRecruit.Stop();
            AutopilotQuester.Stop();
            AutopilotFight.StopAll();
            AutopilotRegen.Stop();
            AutopilotToons.Stop();
            AutopilotLeftovers.Stop();
            return running.ToArray();
        }

        public static void OnCommand(GameClient client, string[] args) =>
            new DOL.GS.Commands.AutopilotCommandHandler().OnCommand(client, args);
    }
}
