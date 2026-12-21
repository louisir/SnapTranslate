using SnapTranslate.Runtime;

namespace SnapTranslate;

public partial class App : System.Windows.Application
{
    private AppController? _controller;
    private Mutex? _instance;

    protected override async void OnStartup(System.Windows.StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown;

        if (CaptureTestRunner.IsCaptureTest(e.Args))
        {
            int exitCode = await CaptureTestRunner.RunAsync(e.Args);
            Shutdown(exitCode);
            return;
        }

        // Only one set of tray hooks and clipboard listeners per Windows session.
        _instance = new Mutex(false, @"Local\SnapTranslate.Tray", out bool created);
        if (!created)
        {
            Shutdown();
            return;
        }

        _controller = new AppController(this);
        _controller.Start();
    }

    protected override void OnExit(System.Windows.ExitEventArgs e)
    {
        _controller?.Dispose();
        _instance?.Dispose();
        base.OnExit(e);
    }
}
