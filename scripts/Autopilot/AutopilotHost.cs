// Divided Realms Autopilot - host (the only autopilot file in scripts/).
// It owns the /autopilot command and runs the autopilot code from runtime/server/autopilot-hot/*.cs, which it
// compiles itself. When a file in that folder changes, it compiles the new version in the background, stops the old
// one cleanly and starts the new one - no server restart, no logout. If the new version does not compile, the old
// one keeps running and the errors go to logs/autopilot-hot.log.
//
// Uninstall: delete scripts/Autopilot and autopilot-hot, then restart the server.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using DOL.Events;

namespace DOL.GS.Autopilot
{
    public static class AutopilotHost
    {
        private static readonly object Gate = new();
        private static string HotDir => Path.Combine(AppContext.BaseDirectory, "autopilot-hot");
        private static string BinDir => Path.Combine(HotDir, "bin");
        private static string LogFile => Path.Combine(AppContext.BaseDirectory, "logs", "autopilot-hot.log");

        private static Type _entry;           // the running version's AutopilotEntry
        private static string _loadedSignature = "";
        private static string _seenSignature = "";
        private static long _seenAt;
        private static Task<(Assembly asm, string sig, List<string> errors)> _compiling;
        private static ECSGameTimer _watch;

        [ScriptLoadedEvent]
        public static void OnScriptLoaded(DOLEvent e, object sender, EventArgs args)
        {
            try
            {
                Directory.CreateDirectory(HotDir);
                var (asm, sig, errors) = Compile();
                if (asm != null) Swap(asm, sig);
                else Log("First compile failed:" + Environment.NewLine + string.Join(Environment.NewLine, errors));
            }
            catch (Exception ex) { Log("Startup failed: " + ex); }
            _watch = new ECSGameTimer(null, Watch, 10000);
        }

        [ScriptUnloadedEvent]
        public static void OnScriptUnloaded(DOLEvent e, object sender, EventArgs args)
        {
            _watch?.Stop();
            try { Call("Shutdown"); } catch { }
        }

        public static void OnCommand(GameClient client, string[] args)
        {
            if (args.Length > 1 && args[1].Equals("version", StringComparison.OrdinalIgnoreCase))
            {
                string v = _entry?.GetField("Version")?.GetValue(null) as string ?? "none loaded";
                client.Out.SendMessage($"[Autopilot] Running version: {v}.", PacketHandler.eChatType.CT_System, PacketHandler.eChatLoc.CL_SystemWindow);
                return;
            }
            if (_entry == null)
            {
                client.Out.SendMessage("[Autopilot] Not loaded (see logs/autopilot-hot.log).", PacketHandler.eChatType.CT_System, PacketHandler.eChatLoc.CL_SystemWindow);
                return;
            }
            Call("OnCommand", client, args);
        }

        private static object Call(string method, params object[] args) =>
            _entry?.GetMethod(method, BindingFlags.Public | BindingFlags.Static)?.Invoke(null, args);

        private static string Signature() =>
            string.Join(";", Directory.GetFiles(HotDir, "*.cs").OrderBy(f => f)
                .Select(f => { var i = new FileInfo(f); return $"{i.Name}:{i.Length}:{i.LastWriteTimeUtc.Ticks}"; }));

        private static (Assembly, string, List<string>) Compile()
        {
            lock (Gate)
            {
                string sig = Signature();
                var files = Directory.GetFiles(HotDir, "*.cs").Select(f => new FileInfo(f)).ToList();
                if (files.Count == 0) return (null, sig, new List<string> { "no .cs files in autopilot-hot" });
                Directory.CreateDirectory(BinDir);
                var output = new FileInfo(Path.Combine(BinDir, $"autopilot_{DateTime.Now:yyyyMMdd_HHmmss}.dll"));
                try
                {
                    var compiler = new DOLScriptCompiler();
                    var asm = compiler.Compile(output, files);
                    if (compiler.HasErrors) return (null, sig, compiler.GetDetailedErrorMessages().ToList());
                    return (asm, sig, new List<string>());
                }
                catch (Exception ex)
                {
                    // A half-written or unloadable DLL must not wedge the watcher (2026-12-20: "Bad IL format" loop).
                    return (null, sig, new List<string> { "compile/load error: " + ex.Message });
                }
            }
        }

        private static void Swap(Assembly asm, string sig)
        {
            var entry = asm.GetType("DOL.GS.Autopilot.AutopilotEntry");
            if (entry == null) { Log("New version has no DOL.GS.Autopilot.AutopilotEntry; keeping the old one."); return; }
            string[] resume = Array.Empty<string>();
            try { resume = Call("Shutdown") as string[] ?? resume; } catch (Exception ex) { Log("Old version shutdown error: " + ex.Message); }
            _entry = entry;
            _loadedSignature = sig;
            try { Call("Startup", new object[] { resume }); }
            catch (Exception ex) { Log("New version startup error: " + ex); }
            Log($"Loaded version {entry.GetField("Version")?.GetValue(null)} ({asm.GetName().Name}), resumed: {string.Join(", ", resume)}");
        }

        private static int Watch(ECSGameTimer t)
        {
            try
            {
                if (_compiling != null)
                {
                    if (!_compiling.IsCompleted) return 2000;
                    var task = _compiling;
                    _compiling = null;
                    if (task.IsFaulted) { _loadedSignature = Signature(); Log("Compile task failed: " + task.Exception?.GetBaseException().Message); return 10000; }
                    var (asm, sig, errors) = task.Result;
                    if (asm != null) Swap(asm, sig);
                    else
                    {
                        _loadedSignature = sig; // don't retry the same broken files
                        Log("Compile failed, keeping the running version:" + Environment.NewLine + string.Join(Environment.NewLine, errors));
                    }
                    return 10000;
                }

                string now = Signature();
                if (now == _loadedSignature) return 10000;
                // Wait until the files have stopped changing for a few seconds (a copy in progress).
                if (now != _seenSignature) { _seenSignature = now; _seenAt = Environment.TickCount64; return 3000; }
                if (Environment.TickCount64 - _seenAt < 5000) return 2000;
                Log("Change detected, compiling...");
                _compiling = Task.Run(Compile);
                return 2000;
            }
            catch (Exception ex) { Log("Watch error: " + ex.Message); return 10000; }
        }

        private static void Log(string msg)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogFile));
                File.AppendAllText(LogFile, $"{DateTime.Now:MM/dd HH:mm:ss} | {msg}{Environment.NewLine}");
            }
            catch { }
        }
    }
}

namespace DOL.GS.Commands
{
    [CmdAttribute("&autopilot", ePrivLevel.Player, "Let the autopilot play your character.",
        "/autopilot on [radius] | off | status | group <1-8> | quests on|off | train | autotrain on|off | debug | version")]
    public class AutopilotHostCommandHandler : AbstractCommandHandler, ICommandHandler
    {
        public void OnCommand(GameClient client, string[] args) => DOL.GS.Autopilot.AutopilotHost.OnCommand(client, args);
    }
}
