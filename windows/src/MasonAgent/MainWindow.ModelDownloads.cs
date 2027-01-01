using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using Mason.Code;

namespace Mason;

/// <summary>The download queue this window owns, where new downloads go and the Hugging Face token. The Models pages show it.</summary>
public sealed partial class MainWindow
{
    ModelDownloads? modelDownloads;
    HubClient? modelHub;
    DownloadSettings downloadSettings = new(Path.Combine(Store.Root, "Models"));
    string hubToken = "";
    /// <summary>Why this window has no download queue, in plain words; null when it has.</summary>
    string? downloadsProblem;
    /// <summary>Design review only: stand-in downloads shown instead of the real queue.</summary>
    ModelDownload[]? downloadsPreview;
    ModelDownload[] Queue() => downloadsPreview ?? modelDownloads?.Snapshot() ?? [];

    static void Accessible(DependencyObject control, string name) => AutomationProperties.SetName(control, name);

    /// <summary>Finished downloads: the live queue when this window owns it, plus model-downloads.json read from disk, so
    /// the library always scans them even when another window or the CLI holds the queue.</summary>
    DownloadedFolder[] CompletedDownloads() => (modelDownloads?.Snapshot() ?? []).Where(j => j.State == "Ready in library")
        .Select(j => new DownloadedFolder(j.Repository, j.Folder, j.Format, j.PipelineTag, j.Tags))
        .Concat(ModelDownloadFolders.Completed(Store.Root)).DistinctBy(d => d.Folder, StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>Whether this window has its downloads. When it couldn't get them, it tries again each time they are wanted, so
    /// nothing needs a restart once the cause is gone (docs/design/review-fixes.md §26).</summary>
    bool DownloadsReady()
    {
        if (modelDownloads == null && downloadsPreview == null) StartDownloads();
        return modelDownloads != null;
    }
    void StartDownloads()
    {
        downloadsProblem = null;
        try { downloadSettings = Store.Read<DownloadSettings>("model-download-settings.json") ?? downloadSettings; }
        catch (IOException error) { downloadsProblem = "Downloads aren't available: " + error.Message; return; }
        try
        {
            if (!Path.IsPathFullyQualified(downloadSettings.Folder)) throw new InvalidDataException("the download folder in your settings isn't a full path.");
            hubToken = Store.Unprotect(downloadSettings.ProtectedToken);
            modelHub = new(() => hubToken);
            modelDownloads = new(Store.Root, modelHub, ModelDiscovery.CommonLocations().Where(x => x.Name.StartsWith("Hugging Face", StringComparison.Ordinal)).Select(x => x.Path)) { InUse = folder => modelServing.Running.ToArray().Any(s => s.Owner.IsRunning && Under(s.Model.Path, folder)) || modelServing.Starting is { } starting && Under(starting.Model.Path, folder) };
        }
        catch (Exception error)
        {
            modelHub?.Dispose(); modelHub = null;
            downloadsProblem = error is ModelDownloads.DownloadsElsewhereException ? error.Message : "Downloads aren't available: " + error.Message;
        }
    }

    /// <summary>Asks for the folder new downloads go to. Returns whether it changed.</summary>
    async Task<bool> ChangeDownloadFolder()
    {
        try
        {
            var folder = await new FolderPicker(AppWindow.Id).PickSingleFolderAsync(); if (folder == null) return false;
            HubFormat.NoLinks(folder.Path);
            var next = (Store.ToChange<DownloadSettings>("model-download-settings.json") ?? downloadSettings) with { Folder = Path.GetFullPath(folder.Path) };
            Store.Write("model-download-settings.json", next);
            downloadSettings = next;
            return true;
        }
        catch (Exception error) { await Notice("Download storage", error.Message); return false; }
    }

    async Task HubCredentials()
    {
        if (dialogOpen) return;
        var token = new PasswordBox { Header = "Hugging Face read token", PlaceholderText = hubToken.Length > 0 ? "A token is saved · enter to replace" : "hf_…" };
        var reason = ReasonLine();
        var dialog = new ContentDialog
        {
            XamlRoot = root.XamlRoot, RequestedTheme = root.ActualTheme, Title = "Hugging Face access", PrimaryButtonText = "Save token", SecondaryButtonText = "Remove token", CloseButtonText = "Close",
            Content = Stack(Text("Public repositories do not require a token. For gated models, accept access terms on the model page first.", 14), token, reason, Text("Stored with Windows user encryption. Used only for Hugging Face, separately from your connection keys.", 12))
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (System.Text.RegularExpressions.Regex.IsMatch(token.Password.Trim(), "^hf_[A-Za-z0-9]+$")) return;
            args.Cancel = true; ShowReason(reason, "Enter a Hugging Face token beginning with hf_.");
        };
        var result = await ShowDialog(dialog);
        if (result is null or ContentDialogResult.None) return;
        try
        {
            var secret = result == ContentDialogResult.Secondary ? "" : token.Password.Trim();
            var next = (Store.ToChange<DownloadSettings>("model-download-settings.json") ?? downloadSettings) with { ProtectedToken = secret.Length == 0 ? "" : Store.Protect(secret) }; Store.Write("model-download-settings.json", next); downloadSettings = next; hubToken = secret;
        }
        catch (Exception error) { await Notice("Hugging Face access", error.Message); }
        finally { token.Password = ""; }
    }
}
