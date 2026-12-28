// Background jobs for components that download in the background, one job per boundary.
//
// Grasshopper runs SolveInstance once for each boundary (or each branch of a tree). Each run makes a "key" from its
// inputs and asks for that key's job:
//   - finished: its result is output;
//   - running: the component shows progress and waits;
//   - missing: a job is started for it.
// After the last run of a solve, jobs that no run asked for (inputs changed, boundary removed, Run off) are cancelled.
// When a job finishes, the component is solved again so the result comes out.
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
        }

        private readonly GH_Component _owner;
        private readonly Dictionary<string, Job> _jobs = new Dictionary<string, Job>();
        private HashSet<string> _used = new HashSet<string>();
        private readonly List<string> _usedOrder = new List<string>();

        public BackgroundJobs(GH_Component owner) { _owner = owner; }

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
                job = _jobs[key] = new Job();
                var ct = job.Cts.Token;
                var started = job;
                Task.Run(() =>
                {
                    T res;
                    // While the job runs, macOS is told Rhino is busy, so App Nap doesn't slow it when Rhino isn't in front
                    using var busy = new MacActivity("Heron is working in the background");
                    try
                    {
                        res = work(ct, s =>
                        {
                            started.Progress = s;
                            Rhino.RhinoApp.InvokeOnUiThread((Action)(() =>
                            {
                                if (IsCurrent(key, started)) { _owner.Message = ProgressMessage(); _owner.OnDisplayExpired(true); }
                            }));
                        });
                    }
                    // Stopped on purpose.  A web request that ran out of time also ends this way, but that is an error to show
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                    catch (Exception ex) { res = onError(WebErrors.Explain(ex)); }
                    if (ct.IsCancellationRequested) return;
                    Rhino.RhinoApp.InvokeOnUiThread((Action)(() =>
                    {
                        if (!IsCurrent(key, started)) return; // cancelled or replaced meanwhile
                        started.Result = res;
                        _owner.ExpireSolution(true);
                    }));
                }, ct);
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
