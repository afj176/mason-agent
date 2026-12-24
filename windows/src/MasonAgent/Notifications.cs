using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace Mason;

/// <summary>
/// Windows notifications for a finished run or a waiting approval, shown only while Mason is in the background.
/// Registration needs the app identity Mason sets up for its shortcut; without it the notification is skipped and the
/// taskbar flash still tells the user.
/// </summary>
public static class Notifications
{
    static bool listening, registered;
    /// <summary>Raised with the notification's argument when the user clicks one (B5 opens the Done card this way).</summary>
    public static event Action<string>? Invoked;

    /// <param name="pose">A file in Assets/Poses (without extension) shown as the notification's picture, or null for none.</param>
    /// <param name="argument">Handed to <see cref="Invoked"/> when the user clicks the notification, as "key=value".</param>
    public static void Show(string title, string body, IntPtr window, string? pose = null, string? argument = null)
    {
        if (GetForegroundWindow() == window) return;
        try
        {
            if (!listening)
            {
                // The handler must be attached before Register for clicks to reach this running instance.
                AppNotificationManager.Default.NotificationInvoked += (_, e) =>
                {
                    foreach (var (key, value) in e.Arguments) if (key.Length > 0) Invoked?.Invoke(key + "=" + value);
                };
                listening = true;
            }
            if (!registered) { AppNotificationManager.Default.Register(); registered = true; }
            var builder = new AppNotificationBuilder()
                .AddText(title)
                .AddText(body.Length > 180 ? body[..180] + "…" : body);
            if (argument != null && argument.IndexOf('=') is > 0 and var split) builder.AddArgument(argument[..split], argument[(split + 1)..]);
            // Unpackaged apps cannot use ms-appx URIs here, so the pose is referenced by its installed file.
            var picture = pose == null ? null : Path.Combine(AppContext.BaseDirectory, "Assets", "Poses", pose + ".png");
            if (picture != null && File.Exists(picture)) builder.SetAppLogoOverride(new Uri(picture), AppNotificationImageCrop.Default);
            var notification = builder.BuildNotification();
            AppNotificationManager.Default.Show(notification);
        }
        // Windows can refuse one, while it starts or while its notification service is busy. The next one is tried again.
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException or UnauthorizedAccessException or ArgumentException) { }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
}
