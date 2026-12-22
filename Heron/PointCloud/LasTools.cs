using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Grasshopper.Kernel;

namespace Heron
{
    /// <summary>What a LAStools program printed, and how it ended.</summary>
    ///This file has three parts:
    ///  LasToolsResult  what a run hands back.
    ///  LasTools        finds and runs the las2las and lasinfo programs that come with Heron.
    ///  LasToolsRuns    runs work in the background for a component, so Grasshopper doesn't freeze.  Import LAZ uses it too,
    ///                  for reading points rather than running a program.

    internal sealed class LasToolsResult
    {
        public int ExitCode;
        public string Output = "";
        public string Errors = "";
        public DateTime StartedUtc;

        /// <summary>Anything else a component's own run returns.</summary>
        ///"object" can hold anything; Import LAZ puts its point clouds here and turns them back into its own type when it reads them
        public object Payload;

        /// <summary>Shows the program's own errors and warnings on the component.</summary>
        public void AddMessages(GH_Component component, string tool)
        {
            ///LAStools prints lines starting with ERROR or WARNING; each one becomes a message on the component
            bool reported = false;
            foreach (string line in Errors.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
            {
                bool isError = line.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase);
                bool isWarning = line.StartsWith("WARNING", StringComparison.OrdinalIgnoreCase);
                if (!isError && !isWarning) continue;
                component.AddRuntimeMessage(isError ? GH_RuntimeMessageLevel.Error : GH_RuntimeMessageLevel.Warning, tool + ": " + line);
                ///"|=" sets reported to true once any line is an error, and leaves it true
                reported |= isError;
            }
            if (ExitCode != 0 && !reported)
                component.AddRuntimeMessage(GH_RuntimeMessageLevel.Error, tool + " stopped with exit code " + ExitCode + ".");
        }
    }

    /// <summary>
    /// Runs the LAStools programs that come with Heron (las2las and lasinfo) from the LAStools folder next to Heron.gha.
    /// See LAStools/README.md for where they come from.
    /// </summary>
    internal static class LasTools
    {
        ///The programs already made runnable this Rhino session, so it is only done once each
        private static readonly HashSet<string> _prepared = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>The full path of a LAStools program for this computer.</summary>
        public static string ProgramPath(string tool)
        {
            string folder = Path.Combine(HeronLocation.GetHeronFolder(), "LAStools");
            string path = Path.Combine(folder, OperatingSystem.IsWindows() ? tool + "64.exe" : tool);
            if (!File.Exists(path))
                throw new FileNotFoundException("Could not find " + tool + " at " + path + ". Try reinstalling Heron.");
            PrepareMacProgram(path);
            return path;
        }

        /// <summary>
        /// A program in a package made on Windows is not marked as runnable, and macOS may block a downloaded one.  Fixes both, once.
        /// </summary>
        private static void PrepareMacProgram(string path)
        {
            if (!OperatingSystem.IsMacOS()) return;
            lock (_prepared)
            {
                if (!_prepared.Add(path)) return;
            }

            ///Mark the program as runnable for everyone, like "chmod +x" in Terminal
            var mode = File.GetUnixFileMode(path);
            var run = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            if ((mode & run) != run) File.SetUnixFileMode(path, mode | run);

            try
            {
                ///Remove the quarantine mark macOS puts on downloaded files, like "xattr -d com.apple.quarantine" in Terminal
                using (var xattr = Process.Start(new ProcessStartInfo("/usr/bin/xattr", new[] { "-d", "com.apple.quarantine", path })
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true
                }))
                {
                    xattr?.WaitForExit(5000);
                }
            }
            catch (Exception)
            {
                // Nothing to remove, or xattr is not there: the program may still run
            }
        }

        /// <summary>Runs a program until it ends, or kills it if cancel is used.</summary>
        /// <param name="arguments">One entry per argument; paths may contain spaces.</param>
        ///"async" and "await" let this method wait for the program without holding up a thread while it waits
        public static async Task<LasToolsResult> RunAsync(string tool, IEnumerable<string> arguments, CancellationToken cancel)
        {
            ///Run the program without a window, and capture what it prints
            var info = new ProcessStartInfo(ProgramPath(tool))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetTempPath()
            };
            foreach (string argument in arguments) info.ArgumentList.Add(argument);

            var result = new LasToolsResult { StartedUtc = DateTime.UtcNow };
            using (var process = new Process { StartInfo = info })
            {
                process.Start();
                ///Read what it prints while it runs; a program can stall if nobody reads its output
                var output = process.StandardOutput.ReadToEndAsync();
                var errors = process.StandardError.ReadToEndAsync();
                try
                {
                    await process.WaitForExitAsync(cancel).ConfigureAwait(false);
                }
                ///The run was cancelled, for example because an input changed: stop the program and anything it started
                catch (OperationCanceledException)
                {
                    try { process.Kill(true); } catch (Exception) { }
                    throw;
                }
                result.ExitCode = process.ExitCode;
                result.Output = await output.ConfigureAwait(false);
                result.Errors = await errors.ConfigureAwait(false);
            }
            return result;
        }

        /// <summary>True if the options ask for the program's help or version, which it prints instead of doing anything.</summary>
        public static bool AsksForHelp(IEnumerable<string> arguments) =>
            arguments.Any(a => a == "-h" || a == "-help" || a == "-version");

        /// <summary>Splits options typed in Grasshopper into arguments.  Text in double quotes stays together, for paths with spaces.</summary>
        ///For example: -keep_class 2 -o "C:\My Files\out.laz" becomes four arguments, with the path kept whole
        public static List<string> SplitOptions(string options)
        {
            var arguments = new List<string>();
            if (string.IsNullOrWhiteSpace(options)) return arguments;

            var current = new StringBuilder();
            bool quoted = false, any = false;
            foreach (char c in options)
            {
                if (c == '"') { quoted = !quoted; any = true; }
                else if (char.IsWhiteSpace(c) && !quoted)
                {
                    if (any) arguments.Add(current.ToString());
                    current.Clear();
                    any = false;
                }
                else { current.Append(c); any = true; }
            }
            if (any) arguments.Add(current.ToString());
            return arguments;
        }
    }

    /// <summary>
    /// Runs LAStools programs for a component without making Grasshopper wait.  Each run has a key made from its inputs: a finished
    /// run is shown until the inputs change, and a run whose inputs are gone is stopped.  When the last run finishes, the component is
    /// solved again to show the results.  Everything here is used on the UI thread, apart from the programs themselves.
    /// </summary>
    ///The pattern, as a component uses it:
    ///  BeforeSolveInstance  runs.BeforeSolution()
    ///  SolveInstance        var result = runs.Get(key, start, out failure);
    ///                       null means not started (Run is off), or still running: show what is known so far and return.
    ///                       Otherwise the work is done: show its result.
    ///  AfterSolveInstance   runs.AfterSolution()
    ///When the work finishes, the component is solved again, and this time runs.Get hands back the result.
    internal sealed class LasToolsRuns
    {
        private readonly GH_Component _component;
        ///Finished results, runs still going (with a way to cancel each), and errors, all looked up by key
        private readonly Dictionary<string, LasToolsResult> _results = new Dictionary<string, LasToolsResult>();
        private readonly Dictionary<string, CancellationTokenSource> _running = new Dictionary<string, CancellationTokenSource>();
        private readonly Dictionary<string, string> _failed = new Dictionary<string, string>();
        ///The keys this solution asked for.  Anything else is from old inputs and is stopped or forgotten after the solution.
        private readonly HashSet<string> _used = new HashSet<string>();

        public LasToolsRuns(GH_Component component) { _component = component; }

        public bool IsRunning => _running.Count > 0;

        /// <summary>Call from BeforeSolveInstance.</summary>
        public void BeforeSolution() => _used.Clear();

        /// <summary>Call from AfterSolveInstance.  Stops runs and forgets results that this solution no longer asked for.</summary>
        public void AfterSolution()
        {
            foreach (string key in _running.Keys.Where(k => !_used.Contains(k)).ToList())
            {
                _running[key].Cancel();
                _running.Remove(key);
            }
            foreach (string key in _results.Keys.Where(k => !_used.Contains(k)).ToList()) _results.Remove(key);
            foreach (string key in _failed.Keys.Where(k => !_used.Contains(k)).ToList()) _failed.Remove(key);
            _component.Message = IsRunning ? "Running..." : "";
        }

        /// <summary>
        /// The result for these inputs if it has finished.  Otherwise starts it, if start is given, and returns null.
        /// Without start, a run that is already going is kept, so that a button can start one.
        /// </summary>
        public LasToolsResult Get(string key, Func<CancellationToken, Task<LasToolsResult>> start, out string failure)
        {
            _used.Add(key);
            _failed.TryGetValue(key, out failure);
            if (_results.TryGetValue(key, out var result)) return result;
            ///Failed, already running, or nothing to start (Run is off): nothing more to do
            if (failure != null || _running.ContainsKey(key) || start == null) return null;

            ///Start the work on a background thread.  ContinueWith runs when it ends, and InvokeOnUiThread moves back to Rhino's main
            ///thread, which is the only one allowed to change the component.
            var cancel = new CancellationTokenSource();
            _running[key] = cancel;
            Task.Run(() => start(cancel.Token)).ContinueWith(t => Rhino.RhinoApp.InvokeOnUiThread(new Action(() =>
            {
                if (!_running.TryGetValue(key, out var current) || current != cancel) return; // stopped or replaced
                _running.Remove(key);
                if (t.Status == TaskStatus.RanToCompletion) _results[key] = t.Result;
                else _failed[key] = t.Exception?.GetBaseException().Message ?? "The program did not finish.";
                ///Solve the component again to show the result
                if (!IsRunning) _component.ExpireSolution(true);
            })), TaskScheduler.Default);
            return null;
        }
    }
}
