using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Grasshopper.Kernel;

namespace Heron
{
    /// <summary>
    /// Downloads files for a component while Grasshopper stays usable.  When all of them have finished, the component is solved again,
    /// and Done is true during that solution so that it can output the files.
    /// Everything here runs on the UI thread, apart from the downloads themselves.
    /// </summary>
    internal class BackgroundDownloads
    {
        private readonly GH_Component _component;
        private readonly Action<long, long?> _showProgress;
        private readonly Action _finished;

        private readonly HashSet<string> _saved = new HashSet<string>();
        private readonly List<string> _errors = new List<string>();
        private CancellationTokenSource _cancel;
        private int _running;
        private bool _newSolution;

        /// <param name="showProgress">Shows the bytes so far, and the total if the server gave it.</param>
        /// <param name="finished">Called when all downloads have finished, just before the component is solved again.</param>
        public BackgroundDownloads(GH_Component component, Action<long, long?> showProgress, Action finished)
        {
            _component = component;
            _showProgress = showProgress;
            _finished = finished;
        }

        /// <summary>True during the solution that follows the downloads.</summary>
        public bool Done { get; private set; }

        /// <summary>True if this file was downloaded by the last set of downloads.</summary>
        public bool IsSaved(string filename) => _saved.Contains(filename);

        /// <summary>Call from BeforeSolveInstance.</summary>
        public void BeforeSolution() => _newSolution = true;

        /// <summary>Call from AfterSolveInstance.  Shows any errors here, because solving a component clears the messages it had before.</summary>
        public void AfterSolution()
        {
            if (!Done) return;
            foreach (string error in _errors) _component.AddRuntimeMessage(GH_RuntimeMessageLevel.Error, error);
            Done = false;
        }

        /// <param name="check">Returns what is wrong with the file, or null.  A file with a problem isn't kept.  Not called on the UI thread.</param>
        /// <param name="extras">For a service that needs more than its address.</param>
        /// <summary>Starts a download.  The first one in a solution replaces any that are still running from an earlier solution.</summary>
        public void Start(string url, string filename, Func<string, string> check = null, HeronHttp.Extras extras = null)
        {
            var uri = new Uri(url);

            if (_newSolution)
            {
                _newSolution = false;
                _cancel?.Cancel();
                _cancel = new CancellationTokenSource();
                _running = 0;
                _saved.Clear();
                _errors.Clear();
            }

            var cancel = _cancel.Token;
            _running++;

            Task.Run(async () =>
            {
                string error = null;
                try
                {
                    await HeronHttp.DownloadFileAsync(uri, filename, (received, total) => OnUiThread(cancel, () => _showProgress(received, total)), cancel, check, extras);
                }
                catch (Exception e)
                {
                    error = "Download failed.  " + e.Message;
                }
                OnUiThread(cancel, () => Finished(filename, error));
            });
        }

        /// <summary>Does something on the UI thread, for messages that come while a download runs.</summary>
        public void Show(Action action) => OnUiThread(_cancel.Token, action);

        private void Finished(string filename, string error)
        {
            if (error == null) _saved.Add(filename);
            else _errors.Add(error);

            if (--_running > 0) return;

            Done = true;
            _finished();
            _component.ExpireSolution(true);
        }

        /// <summary>Does nothing if the download has been replaced by a newer one by then.</summary>
        private static void OnUiThread(CancellationToken cancel, Action action)
        {
            Rhino.RhinoApp.InvokeOnUiThread(new Action(() =>
            {
                if (!cancel.IsCancellationRequested) action();
            }));
        }
    }
}
