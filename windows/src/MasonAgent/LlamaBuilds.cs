using System.Text.RegularExpressions;

namespace Mason;

/// <summary>The llama.cpp builds Mason installed earlier (docs/design/review-fixes.md §21). Once a build has served a reply,
/// the ones it replaces go. A newer one stays, and so do the one chosen in settings, one that runs or is loaded in any Mason,
/// and whatever else lies in that folder. A build that can't go now is left for the next time, without a word.</summary>
public static partial class LlamaBuilds
{
    const string Going = ".removing-";

    /// <summary><paramref name="answered"/> is the llama-server.exe that has just served a reply.</summary>
    public static void PruneOlder(string answered)
    {
        try
        {
            var root = new DirectoryInfo(LlamaRuntime.ManagedRoot);
            // A link leads to a folder that isn't Mason's own.
            if (!LlamaRuntime.IsManaged(answered) || !root.Exists || IsLink(root) || root.Parent is not { } runtimes || IsLink(runtimes)) return;
            var kept = new[] { answered, Chosen(), RuntimeDiscovery.Find().LlamaServer, EmbeddedLlamaServer.LoadedFolder }.Select(path => FolderOf(root, path)).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (Number(FolderOf(root, answered)) is not { } newest) return;
            foreach (var folder in root.GetDirectories())
            {
                if (Number(folder.Name) is not { } build || IsLink(folder)) continue;
                // One that couldn't be removed completely the last time.
                if (folder.Name.Contains(Going)) { Delete(folder.FullName); continue; }
                // One that is still being installed isn't a build yet. One where no file came or went for a day never will be: Mason
                // was closed meanwhile. A file that is still being written keeps the folder where it is.
                bool installing = folder.Name.Contains(LlamaRuntime.Installing);
                if (installing ? folder.LastWriteTimeUtc > DateTime.UtcNow.AddDays(-1) : build > newest || kept.Contains(folder.Name) || InUse(folder)) continue;
                // Moved aside first: a build is there whole or not at all, also when Mason is closed meanwhile.
                var aside = folder.FullName + Going + Guid.NewGuid().ToString("N")[..8];
                try { folder.MoveTo(aside); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                Delete(aside);
            }
        }
        // Without its settings Mason doesn't know which build was chosen, so nothing goes.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or System.Text.Json.JsonException) { }
    }

    /// <summary>The build in the settings as they are now: another window or the terminal may have changed them.</summary>
    static string? Chosen() => ModelLibrarySettings.ReadSaved(Path.Combine(Store.Root, "model-library.json"))?.LlamaServer;

    /// <summary>The name of the build folder a program lies in (or that a folder is), or null when it isn't one of Mason's.</summary>
    static string? FolderOf(DirectoryInfo root, string? path) => LlamaRuntime.IsManaged(path) ? Path.GetRelativePath(root.FullName, Path.GetFullPath(path!)).Split(Path.DirectorySeparatorChar)[0] : null;
    static int? Number(string? folder) => folder != null && Name().Match(folder) is { Success: true } name ? int.Parse(name.Groups[1].Value) : null;
    static bool IsLink(FileSystemInfo folder) => (folder.Attributes & FileAttributes.ReparsePoint) != 0;

    /// <summary>Windows lets nobody write to a program while it runs or to a library while it is loaded, whoever started it.</summary>
    static bool InUse(DirectoryInfo folder)
    {
        try
        {
            foreach (var file in folder.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint }))
                if (file.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) || file.Extension.Equals(".dll", StringComparison.OrdinalIgnoreCase))
                    using (new FileStream(file.FullName, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }
    static void Delete(string folder) { try { Directory.Delete(folder, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }

    [GeneratedRegex(@"^b([0-9]{1,9})-")] private static partial Regex Name();
}
