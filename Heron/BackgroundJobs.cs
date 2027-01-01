// Background jobs for components that download in the background, one job per boundary.
//
// Grasshopper runs SolveInstance once for each boundary (or each branch of a tree). Each run makes a "key" from its
// inputs and asks for that key's job:
//   - finished: its result is output;
//   - running: the component shows progress and waits;
//   - missing: a job is started for it.
// After the last run of a solve, jobs that no run asked for (inputs changed, boundary removed, Run off) are cancelled.
// When a job finishes, the component is solved again so the result comes out.
// Rhino Compute, which Hops also uses, runs a definition once without a window and then sends the results back.  A second solve would come too late, so
// there a component can wait for its jobs instead (WaitIfNoWindow).  With a window nothing ever waits.
//
// (Before this, a component kept a single job, so two boundaries kept cancelling each other's job and it never finished.)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Grasshopper.Kernel;

namespace Heron
{
    public sealed class BackgroundJobs<T> where T : class
    {
        private sealed class Job
        {
            public CancellationTokenSource Cts = new CancellationTokenSource();
            public T Result;                 // set on the UI thread when the job is done
            public volatile string Progress = "Loading...";
            public Task<T> Work;             // gives the result, or null if the job was cancelled
            public Func<Exception, T> OnError;
        }

        private readonly GH_Component _owner;
        private readonly Dictionary<string, Job> _jobs = new Dictionary<string, Job>();
        private HashSet<string> _used = new HashSet<string>();
        private readonly List<string> _usedOrder = new List<string>();

        public BackgroundJobs(GH_Component owner) { _owner = owner; }

        // ---- Without a window ----

        // True in Rhino Compute.  A field, so that a test can say so in a Rhino that has a window
        private Func<bool> _noWindow = () => Rhino.RhinoApp.IsRunningHeadless;

        // The downloads have time limits of their own, for a service that doesn't answer.  This one is for a service that keeps sending, but far too slowly
        private TimeSpan _longestWait = TimeSpan.FromMinutes(10);

        /// <summary>
        /// Without a window: waits until the jobs of this solve are done, and returns true if there was anything to wait for.  Then the component has to
        /// be solved again.  With a window it returns false at once.  All jobs were started before, so they run at the same time.
        /// </summary>
        public bool WaitIfNoWindow()
        {
            if (!_noWindow()) return false;
            var running = _usedOrder.Where(k => _jobs.TryGetValue(k, out var j) && j.Result == null).Select(k => _jobs[k]).ToList();
            if (running.Count == 0) return false;
            Task.WaitAll(running.Select(j => (Task)j.Work).ToArray(), _longestWait);
            foreach (var job in running)
            {
                if (job.Work.IsCompletedSuccessfully) job.Result = job.Work.Result;
                if (job.Result != null) continue;
                job.Cts.Cancel();
                job.Result = job.OnError(new TimeoutException("It took longer than " + _longestWait.TotalMinutes.ToString("0.#") + " minutes."));
            }
            return true;
        }

        /// <summary>
        /// Without a window: forgets the results after a solve.  Compute keeps a definition in memory and there is nobody to turn Run off and on, so
        /// each run downloads again.  Otherwise an error would stay until the inputs change.
        /// </summary>
        public void ForgetIfNoWindow() { if (_noWindow()) CancelAll(); }

        // ---- Jobs ----

        /// <summary>Call from BeforeSolveInstance.</summary>
        public void BeginSolve() { _used = new HashSet<string>(); _usedOrder.Clear(); }

        /// <summary>
        /// The job for these inputs: its result if it is done (true), or null while it runs (false). Starts it if there is
        /// none. <paramref name="work"/> runs in the background and gets a cancellation token and a progress reporter.
        /// <paramref name="onStart"/>, if given, runs here on the UI thread just before a new job starts (for things that
        /// must be set up on the UI thread, once per job).
        /// </summary>
        public bool Get(string key, Func<CancellationToken, Action<string>, T> work, Func<Exception, T> onError, out T result, out string progress,
                        Action onStart = null)
        {
            if (_used.Add(key)) _usedOrder.Add(key);
            if (!_jobs.TryGetValue(key, out var job))
            {
                onStart?.Invoke();
                job = _jobs[key] = new Job { OnError = onError };
                var ct = job.Cts.Token;
                var started = job;
                // Without a window there is nobody to show progress to, and the main thread can be the one that waits, so it isn't asked for anything
                bool noWindow = _noWindow();
                job.Work = Task.Run(() =>
                {
                    T res;
                    // While the job runs, macOS is told Rhino is busy, so App Nap doesn't slow it when Rhino isn't in front
                    using var busy = new MacActivity("Heron is working in the background");
                    try
                    {
                        res = work(ct, s =>
                        {
                            started.Progress = s;
                            if (noWindow) return;
                            Rhino.RhinoApp.InvokeOnUiThread((Action)(() =>
                            {
                                if (IsCurrent(key, started)) { _owner.Message = ProgressMessage(); _owner.OnDisplayExpired(true); }
                            }));
                        });
                    }
                    // Stopped on purpose.  A web request that ran out of time also ends this way, but that is an error to show
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
                    catch (Exception ex) { res = onError(WebErrors.Explain(ex)); }
                    if (ct.IsCancellationRequested) return null;
                    if (noWindow) return res;
                    Rhino.RhinoApp.InvokeOnUiThread((Action)(() =>
                    {
                        if (!IsCurrent(key, started)) return; // cancelled or replaced meanwhile
                        started.Result = res;
                        _owner.ExpireSolution(true);
                    }));
                    return res;
                });
            }
            result = job.Result;
            progress = job.Progress;
            return result != null;
        }

        private bool IsCurrent(string key, Job job) => _jobs.TryGetValue(key, out var j) && j == job;

        /// <summary>Call from AfterSolveInstance: cancels the jobs no run asked for.</summary>
        public void EndSolve()
        {
            foreach (var key in _jobs.Keys.Where(k => !_used.Contains(k)).ToList())
            {
                _jobs[key].Cts.Cancel();
                _jobs.Remove(key);
            }
        }

        public void CancelAll()
        {
            foreach (var j in _jobs.Values) j.Cts.Cancel();
            _jobs.Clear();
        }

        /// <summary>Results of the jobs used in this solve, in order (only the finished ones).</summary>
        public IEnumerable<T> Results => _usedOrder.Select(k => _jobs.TryGetValue(k, out var j) ? j.Result : null).Where(r => r != null);

        /// <summary>Jobs used in this solve.</summary>
        public int Count => _usedOrder.Count;

        /// <summary>True when every job used in this solve has finished.</summary>
        public bool AllDone => _usedOrder.All(k => _jobs.TryGetValue(k, out var j) && j.Result != null);

        /// <summary>One job's progress, or how many of several are done.</summary>
        public string ProgressMessage()
        {
            var running = _usedOrder.Where(k => _jobs.TryGetValue(k, out var j) && j.Result == null).ToList();
            if (_usedOrder.Count <= 1) return running.Count == 1 ? _jobs[running[0]].Progress : "";
            return (_usedOrder.Count - running.Count) + " of " + _usedOrder.Count + " done";
        }
    }
}
