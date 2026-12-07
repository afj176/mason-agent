using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
namespace Mason;

public partial class App : Application
{
    // Kept alive for the full process lifetime; Setup checks this before replacing files.
    readonly System.Threading.Mutex installerMutex=new(false,@"Local\MasonAgent.Desktop.App");
    Window? window;
    public App() { ShellIdentity.Initialize(); if (Environment.GetCommandLineArgs().Contains("--integration-ui") && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MASON_DATA_HOME"))) Environment.SetEnvironmentVariable("MASON_DATA_HOME", Path.Combine(AppContext.BaseDirectory, "ui-qa-data")); InitializeComponent(); UnhandledException += (_, e) => { Directory.CreateDirectory(Store.Root); File.WriteAllText(Path.Combine(Store.Root, "crash.txt"), e.Exception.ToString()); }; }
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            // One window per profile, as on macOS and Linux: opening Mason again brings the open window forward.
            // A copy with another data folder (tests, captures) is a different profile and runs beside it.
            var key = "MasonAgent-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(Store.Root).ToUpperInvariant())))[..24];
            var instance = AppInstance.FindOrRegisterForKey(key);
            if (!instance.IsCurrent)
            {
                AllowSetForegroundWindow(-1);
                var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
                // Redirecting waits on the UI thread's message loop, so it runs on another thread.
                Task.Run(() => instance.RedirectActivationToAsync(activation).AsTask()).Wait(TimeSpan.FromSeconds(5));
                Environment.Exit(0);
                return;
            }
            instance.Activated += (_, _) => window?.DispatcherQueue.TryEnqueue(() =>
            {
                if (window == null) return;
                var handle = WinRT.Interop.WindowNative.GetWindowHandle(window);
                if (IsIconic(handle)) ShowWindow(handle, 9); // SW_RESTORE
                window.Activate(); SetForegroundWindow(handle);
            });
            // The theme palette goes in before Styles/Mason.xaml, whose styles use its keys; both before the first window.
            ThemePalette.Install(Mason.Code.ThemeFamilies.Saved(Store.Root));
            Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("ms-appx:///Styles/Mason.xaml") });
            var main = new MainWindow(); window = main; main.Activate(); if (Environment.GetEnvironmentVariable("MASON_UI_CAPTURE") is { Length: > 0 } capture) main.DispatcherQueue.TryEnqueue(async () => await main.CaptureForReview(capture)); else if (Environment.GetEnvironmentVariable("MASON_LIVE_DEMO") is "chat" or "code") main.DispatcherQueue.TryEnqueue(async () => await main.LiveDemo(Environment.GetEnvironmentVariable("MASON_LIVE_DEMO")!)); }
        catch (Exception error) { Directory.CreateDirectory(Store.Root); File.WriteAllText(Path.Combine(Store.Root, "crash.txt"), error.ToString()); throw; }
    }
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int processId);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr window);
}
