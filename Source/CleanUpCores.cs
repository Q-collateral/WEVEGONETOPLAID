using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime;
using System.Threading;
using Verse;

namespace GoneToPlaid
{
    // Memory clean-ups on several cores. .NET can clean up with one core or with many, and it decides that once, while the game starts, before any mod is there. It reads it from the environment of the program. A program that is started by another one gets
    // that one's environment. So the choice is written there: a restart from the options takes it along, and when the game comes up without it (after a start from Steam), it is started a second time right here, as early as a mod can: 2.5 seconds after the
    // start with 9 mods, 11.5 with 168. Nothing of the game's files or of Windows is changed; without the choice nothing of this happens.
    // On 7000 x 7000 the game stood still for clean-ups 0.4% of the time instead of 2.5%, and a new map was ready after 145 seconds instead of 186.
    public static class CleanUpCores
    {
        const string Mark = "PLAID_CLEANUPS"; public static bool OnNow => GCSettings.IsServerGC; public static string why = "";
        public static int Cores => Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
        static readonly (string name, Func<string> value)[] set = { ("DOTNET_gcServer", () => "1"), ("DOTNET_GCHeapCount", () => Cores.ToString("X")), ("DOTNET_GCDynamicAdaptationMode", () => "0"), ("DOTNET_GCgen0size", () => "0x4000000") };
        // what the next start from here on gets
        public static void ForNext(bool on)
        {
            try { bool ours = Environment.GetEnvironmentVariable(Mark) != null; if (on) { if (OnNow && !ours) return; foreach (var (n, v) in set) Environment.SetEnvironmentVariable(n, v()); Environment.SetEnvironmentVariable(Mark, "1"); } else if (ours) { foreach (var (n, _) in set) Environment.SetEnvironmentVariable(n, null); Environment.SetEnvironmentVariable(Mark, null); } }
            catch (Exception e) { why = e.Message; Log.Warning("[Gone to Plaid] Memory clean-ups on several cores: " + e.Message); }
        }
        public static string[] Arguments(string[] all, int pid) => all.Skip(1).Where(a => !a.StartsWith("-WaitForExitingPid", StringComparison.OrdinalIgnoreCase)).Append("-WaitForExitingPid=" + pid).ToArray();
        // called when the mod is made: is it wanted and not there?
        public static void AtStart(bool wanted)
        {
            if (!wanted) { ForNext(false); return; } if (OnNow) { ForNext(true); return; }
            if (Environment.GetEnvironmentVariable(Mark) != null) { why = "asked for, but the game came up without it"; Log.Warning("[Gone to Plaid] Memory clean-ups on several cores were asked for, but the game came up without them. It isn't started again."); return; }      // never twice
            try
            {
                string exe = Environment.ProcessPath; if (exe == null) { why = "the game's file isn't known"; return; } ForNext(true); if (why != "") return; var i = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Environment.CurrentDirectory }; foreach (var a in Arguments(Environment.GetCommandLineArgs(), Environment.ProcessId)) i.ArgumentList.Add(a);
                Log.Message("[Gone to Plaid] Memory clean-ups on " + Cores + " cores are switched on in the options. .NET only takes that in while it starts, so the game is started once more."); var p = Process.Start(i); if (p == null) { why = "the second start didn't work"; ForNext(false); return; }
                new Thread(() => { Thread.Sleep(4000); try { Process.GetCurrentProcess().Kill(); } catch { } }) { IsBackground = true }.Start(); Environment.Exit(0);
            }
            catch (Exception e) { why = e.Message; ForNext(false); Log.Warning("[Gone to Plaid] The second start for memory clean-ups on several cores didn't work: " + e.Message); }
        }
        public static string State(bool wanted) => (OnNow ? "on in this game" : "off in this game") + (wanted == OnNow ? "" : wanted ? ", on after a restart" : ", off after a restart") + (why == "" ? "" : " (" + why + ")");
    }
}
