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
            try { return new DisplayManager(new AppPaths()).RecoverOnly(); }
            catch { return 1; }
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
