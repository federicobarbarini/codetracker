using System;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using EnvDTE;
using EnvDTE80;
using Task = System.Threading.Tasks.Task;

namespace CodeTracker.VS
{
    /// <summary>
    /// CodeTracker — estensione Visual Studio (IDE completo).
    /// Ascolta l'attività dell'editor via DTE, invia heartbeat al server
    /// centrale e rileva i nuovi commit osservando .git/logs/HEAD.
    /// Configurazione in %APPDATA%\CodeTracker\config.json:
    ///   { "serverUrl": "http://server:8077", "apiKey": "ct_..." }
    /// </summary>
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [Guid("7e6f1a2b-3c4d-5e6f-7a8b-9c0d1e2f3a4b")]
    [ProvideAutoLoad(Microsoft.VisualStudio.VSConstants.UICONTEXT.SolutionExists_string, PackageAutoLoadFlags.BackgroundLoad)]
    [ProvideAutoLoad(Microsoft.VisualStudio.VSConstants.UICONTEXT.NoSolution_string, PackageAutoLoadFlags.BackgroundLoad)]
    public sealed class CodeTrackerPackage : AsyncPackage
    {
        private DTE2 _dte;
        private TrackerService _tracker;
        private GitWatcher _gitWatcher;

        // I riferimenti agli oggetti-evento DTE vanno tenuti in campi,
        // altrimenti il GC li raccoglie e gli handler smettono di scattare.
        private TextEditorEvents _textEvents;
        private DocumentEvents _docEvents;
        private WindowEvents _windowEvents;
        private SolutionEvents _solutionEvents;

        protected override async Task InitializeAsync(CancellationToken ct, IProgress<ServiceProgressData> progress)
        {
            try
            {
                await JoinableTaskFactory.SwitchToMainThreadAsync(ct);

                Log.Info("=== CodeTracker (Visual Studio) in avvio === log: " + Log.FilePath);
                _dte = (DTE2)await GetServiceAsync(typeof(DTE));
                if (_dte == null)
                {
                    Log.Error("Servizio DTE non disponibile: estensione non attiva");
                    return;
                }

                _tracker = new TrackerService();
                _gitWatcher = new GitWatcher(_tracker);

                var events = (Events2)_dte.Events;
                _textEvents = events.TextEditorEvents;
                _docEvents = events.DocumentEvents;
                _windowEvents = events.WindowEvents;
                _solutionEvents = events.SolutionEvents;

                _textEvents.LineChanged += (sp, ep, hint) => OnActivity();
                _docEvents.DocumentSaved += d => OnActivity();
                _windowEvents.WindowActivated += (got, lost) => OnActivity();
                _solutionEvents.Opened += HookSolution;

                HookSolution();
                Log.Info("Eventi editor agganciati, tracking attivo");
            }
            catch (Exception ex)
            {
                Log.Error($"Error: {ex.Message}");
                Log.Error($"StackTrace: {ex.StackTrace}");
            }
        }

        private void HookSolution()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var sln = _dte.Solution?.FullName;
            if (!string.IsNullOrEmpty(sln))
                _gitWatcher.WatchSolution(System.IO.Path.GetDirectoryName(sln));
        }

        private void OnActivity()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                var doc = _dte.ActiveDocument;
                if (doc == null) return;
                var slnDir = string.IsNullOrEmpty(_dte.Solution?.FullName)
                    ? "" : System.IO.Path.GetDirectoryName(_dte.Solution.FullName);
                _tracker.RecordActivity(
                    file: doc.FullName,
                    project: string.IsNullOrEmpty(slnDir) ? "" : System.IO.Path.GetFileName(slnDir),
                    language: doc.Language ?? "",
                    gitInfo: _gitWatcher.InfoFor(doc.FullName));
            }
            catch (Exception ex)
            {
                Log.Debug("OnActivity ignorata: " + ex.Message); // mai far cadere l'IDE per un errore di tracking
            }
        }

        protected override void Dispose(bool disposing)
        {
            _tracker?.Dispose();
            _gitWatcher?.Dispose();
            base.Dispose(disposing);
        }
    }
}
