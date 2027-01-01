using System;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace MultiTerminal.Conversation
{
    public sealed partial class ConversationDocument
    {
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2213:Disposable fields should be disposed",
            Justification = "The run owns the source until its process and background children have exited.")]
        private CancellationTokenSource _projectShellCancellation;

        internal Task<ProjectShellResult> StartScopedProjectCommand(string shell, string script, CancellationToken request)
        {
            // The caller has verified this pane's registered identity on the UI thread.
            if (_disposing || IsDisposed || !_working || _stopRequested || string.IsNullOrEmpty(_session.WorkingDirectory))
                return null;
            if (_projectShellCancellation != null)
                throw new InvalidOperationException("This conversation already has a project command running.");
            var cancel = CancellationTokenSource.CreateLinkedTokenSource(request);
            cancel.CancelAfter(TimeSpan.FromSeconds(90));
            _projectShellCancellation = cancel;
            return FinishScopedProjectCommandAsync(_session.WorkingDirectory, shell, script, cancel);
        }

        private async Task<ProjectShellResult> FinishScopedProjectCommandAsync(string workspace, string shell, string script,
            CancellationTokenSource cancellation)
        {
            using (cancellation)
            {
                try
                {
                    return await Task.Run(() => ProjectShellRunner.RunAsync(workspace, shell, script, cancellation.Token),
                        cancellation.Token);
                }
                catch (Exception error) when (error is Win32Exception or UnauthorizedAccessException or
                                              IOException or System.Runtime.InteropServices.ExternalException)
                {
                    _broker.DebugLogService?.Warning("ProjectShell", $"Isolated command failed with {error.GetType().Name}.");
                    throw new InvalidOperationException("The private project command could not run. Check workspace and sandbox availability.");
                }
                finally
                {
                    if (_projectShellCancellation == cancellation) _projectShellCancellation = null;
                }
            }
        }
    }
}
