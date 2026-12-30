using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using SideSpan.Core.Display;
using SideSpan.Core.Storage;
using WinRT;

namespace SideSpan.Host;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Headless --recover-only path: NEVER initializes WinUI, XAML, or any graphical session.
        if (args.Any(a => a.Equals("--recover-only", StringComparison.OrdinalIgnoreCase)))
        {
            var rPaths = new AppPaths();
            rPaths.EnsureDirectories();
            using var rLogger = new DiagnosticLogger(rPaths);
            var rDisplay = new DisplayManager(rPaths, rLogger);
            var res = rDisplay.RecoverStaleMarkerIfAny();
            rLogger.Info("App", $"--recover-only completed: {(res == null ? "no_stale_marker" : $"ok={res.Success} status={res.Status} persisted={res.PersistedToDatabase} msg={res.Message}")}");
            return res == null || res.Success ? 0 : 1;
        }

        ComWrappersSupport.InitializeComWrappers();
        Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App(args);
        });
        return Environment.ExitCode;
    }
}
