using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Velopack;

namespace RejoinPass;

public static class Program
{
    private const string InstanceKey = "RejoinPass.Main";

    [STAThread]
    private static int Main(string[] args)
    {
        // Velopack hooks (install, uninstall, update). Must run first.
        VelopackApp.Build()
            .OnBeforeUninstallFastCallback(_ => Services.Uninstaller.Run())
            .Run();

        WinRT.ComWrappersSupport.InitializeComWrappers();

        // A second launch hands over to the running instance and exits
        var mainInstance = AppInstance.FindOrRegisterForKey(InstanceKey);
        if (!mainInstance.IsCurrent)
        {
            var activationArgs = AppInstance.GetCurrent().GetActivatedEventArgs();
            Task.Run(() => mainInstance.RedirectActivationToAsync(activationArgs).AsTask()).Wait();
            return 0;
        }

        mainInstance.Activated += (_, e) => App.OnRedirectedActivation(e);

        Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App(args);
        });

        return 0;
    }
}
