using Mason.Code;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace Mason;

/// <summary>Closing the window (docs/design/review-fixes.md §25): a run or an answer in Chat is asked about, then everything is
/// stopped and saved and the program ends. The updater's restart and Windows shutting down go the same way.</summary>
public sealed partial class MainWindow
{
    /// <summary>The name of the session a run works in, and of the chat that is being answered. Null when there is none.</summary>
    Func<string?>? runningSession, answeredChat;
    CodeClosing closing = null!;
    bool windowMayGo;

    void WatchClosing()
    {
        closing = new(() => WorkGoingOn, AskToStop, StopAll, () => codeOperation == null && aiOperation == null && modelLoad == null, LetGo, () => { windowMayGo = true; Close(); });
        AppWindow.Closing += async (_, e) => { if (windowMayGo) return; e.Cancel = true; await closing.Request(); };
        windowMessages.SessionEnds = EndSession;
    }

    bool WorkGoingOn => runningSession?.Invoke() != null || answeredChat?.Invoke() != null;

    async Task<bool> AskToStop()
    {
        string title, words;
        if (runningSession?.Invoke() is { } session) (title, words) = ("Stop the run and close Mason?", $"“{session}” is still working. What it has done so far is saved.");
        else (title, words) = ("Stop the answer and close Mason?", $"“{answeredChat?.Invoke()}” is still being answered. What has arrived so far is saved.");
        const string stop = "Stop and close", keep = "Keep working";
        // Closed from the taskbar the window may be minimized; the question has to be seen.
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } hidden) hidden.Restore();
        Activate();
        var text = new TextBlock { Text = words, TextWrapping = TextWrapping.Wrap };
        if (!dialogOpen)
        {
            dialogOpen = true;
            try { return await new ContentDialog { XamlRoot = root.XamlRoot, RequestedTheme = root.ActualTheme, Title = title, Content = text, PrimaryButtonText = stop, CloseButtonText = keep, DefaultButton = ContentDialogButton.Close }.ShowAsync() == ContentDialogResult.Primary; }
            finally { dialogOpen = false; }
        }
        // Only one dialog can be open at a time, and what is typed in that one stays: the question comes under the close button.
        var answer = new TaskCompletionSource<bool>(); var flyout = Fluent.Acrylic(new Flyout()); text.MaxWidth = 320;
        var stay = Button(keep, (_, _) => flyout.Hide(), true);
        flyout.Content = Stack(new TextBlock { Text = title, Style = Token("MasonBodyStrong") }, text, Row(Button(stop, (_, _) => { answer.TrySetResult(true); flyout.Hide(); }), stay));
        flyout.Opened += (_, _) => stay.Focus(FocusState.Programmatic);
        flyout.Closed += (_, _) => answer.TrySetResult(false);
        flyout.ShowAt(root, new FlyoutShowOptions { Position = new(root.ActualWidth - 16, 40), Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
        return await answer.Task;
    }

    void StopAll()
    {
        codeOperation?.Cancel(); aiOperation?.Cancel(); modelScanCancel?.Invoke(); updateDownload?.Cancel();
        // A form or menu that is open waits for an answer nobody gives any more.
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)) if (popup.Child is ContentDialog dialog) dialog.Hide(); else popup.IsOpen = false;
    }

    async Task LetGo()
    {
        // The strip of computer use is a window too. It is only hidden after use, and would keep the program alive without one to see.
        computerStrip?.Close(); computerStrip = null;
        try { if (modelDownloads != null) await modelDownloads.DisposeAsync(); }
        finally { modelServing.Dispose(); }
    }

    /// <summary>Windows shuts down, the user signs out, or Setup closes Mason. The program can be ended as soon as this returns,
    /// so it returns when everything is saved, or when the time Windows gives is nearly over.</summary>
    void EndSession()
    {
        installOnClose = null; // an update waits for the next time the user closes Mason
        var saved = new DispatcherExitDeferral(); bool done = false;
        void Done() { if (done) return; done = true; saved.Complete(); }
        async void Finish() { try { await closing.Request(quiet: true, TimeSpan.FromSeconds(2)); } finally { Done(); } }
        async void Limit() { await Task.Delay(TimeSpan.FromSeconds(4.5)); Done(); }
        Finish(); Limit();
        if (!done) DispatcherQueue.RunEventLoop(DispatcherRunOptions.None, saved);
    }
}
