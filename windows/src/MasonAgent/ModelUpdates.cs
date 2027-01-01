using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mason.Code;

namespace Mason;

/// <summary>A newer version of a model that is here. <see cref="Fetch"/> is what has to be downloaded for it. With
/// <see cref="Old"/>, the download it replaces, it takes that one's place; without, the file belongs to another program and
/// the newer one is a model of its own.</summary>
public sealed record ModelUpdate(string Repository, HubVariant Build, long Fetch, ModelDownload? Old)
{
    public const string Title = "Newer version available";
    /// <summary>"Update, 10.4 GB", or "Get it, 21.9 GB" where the old file stays.</summary>
    public string Button => (Old != null ? "Update, " : "Get it, ") + ModelsPage.Size(Fetch);
    /// <summary>What the button does, under it or as its tooltip.</summary>
    public string Hint => Old == null ? "The file you have belongs to another program and stays where it is."
        : Fetch < Build.Bytes ? $"Only what changed is downloaded. It takes the place of the one you have." : "It takes the place of the one you have.";
    public static string Coming(ModelDownload job) => job.Waits ? "Newer version downloaded. Mason puts it in place when you unload the model." : job.State == "Needs attention" ? "The newer version stopped downloading" : "Newer version: " + ModelPanels.Progress(job);
}

/// <summary>
/// What Hugging Face has now of the models that are here, one list for the app and the terminal (docs/design/model-pages.md §7).
/// A repository is asked for at most once a day, and not at all while "Check for updates" is off. The request names only the
/// repository, and goes without the user's key. The list keeps its files with size and hash, and a model has a newer version when its build has other files now.
/// </summary>
public sealed class ModelUpdates
{
    /// <summary>One repository as it was when it was last read. A repository that is gone or closed has no files.</summary>
    public sealed record Read(DateTimeOffset Checked, HubFile[] Files);
    sealed record Saved(int Version, Dictionary<string, Read> Repositories);

    readonly string path, root; readonly object gate = new();
    Dictionary<string, Read> read; readonly Dictionary<string, HubVariant[]> builds = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, DateTimeOffset> tried = new(StringComparer.OrdinalIgnoreCase); DateTime seen;
    (bool On, long At)? allowed;
    /// <summary>"Check for updates" in the settings. Every row of a list asks, so the file is read every few seconds at most.</summary>
    bool Allowed() => (allowed is { } last && Environment.TickCount64 - last.At < 3000 ? last : (allowed = (CodeUpdates.Load(root).Enabled, Environment.TickCount64)).Value).On;
    public ModelUpdates(string root) { this.root = root; path = Path.Combine(root, "model-updates.json"); read = Load(); }

    Dictionary<string, Read> Load()
    {
        var found = new Dictionary<string, Read>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 16 << 20) return found;
            seen = File.GetLastWriteTimeUtc(path);
            if (JsonSerializer.Deserialize<Saved>(File.ReadAllText(path)) is { Version: 1, Repositories: { } all })
                foreach (var (id, one) in all) if (one is { Files: { } files } && files.All(f => f is { Path: not null, Hash: not null })) found[id] = one;
        }
        // It is only what Hugging Face said, so a list that can't be read is asked for again.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { }
        return found;
    }
    /// <summary>Takes over what the app or the terminal beside this one has read since.</summary>
    void Refresh()
    {
        try { if (!File.Exists(path) || File.GetLastWriteTimeUtc(path) == seen) return; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        foreach (var (id, one) in Load()) if (read.GetValueOrDefault(id) is not { } mine || mine.Checked < one.Checked) { read[id] = one; builds.Remove(id); }
    }
    void Learn(string repository, HubFile[] files, DateTimeOffset at)
    {
        lock (gate)
        {
            Refresh(); read[repository] = new(at, files.Where(f => f.Path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)).ToArray()); builds.Remove(repository);
            try { ModelRecords.WriteAtomic(path, JsonSerializer.Serialize(new Saved(1, read))); seen = File.GetLastWriteTimeUtc(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
    /// <summary>What Hugging Face said just now, before an update. Never what Discover has: that may be from earlier, and leaves out
    /// builds that are too small to be the model.</summary>
    public void Learn(HubRepository repository, DateTimeOffset? at = null) => Learn(repository.Id, repository.Variants.SelectMany(v => v.Files).DistinctBy(f => f.Path).ToArray(), at ?? DateTimeOffset.UtcNow);

    /// <summary>Asks for the repositories of <paramref name="models"/> that weren't asked for today. Returns whether any was
    /// read. A failure is silent, and tried again after an hour.</summary>
    public async Task<bool> Check(IEnumerable<LocalModel> models, Func<string, CancellationToken, Task<HubRepository>> inspect, CancellationToken ct, DateTimeOffset? now = null)
    {
        if (!Allowed()) return false;
        var at = now ?? DateTimeOffset.UtcNow; string[] due;
        lock (gate)
        {
            Refresh();
            due = models.Where(m => m.Format == "GGUF" && m.Launchable).Select(ModelLadder.Repository).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(id => !(tried.GetValueOrDefault(id) is var failed && at >= failed && at - failed < TimeSpan.FromHours(1)) && (read.GetValueOrDefault(id) is not { } last || at - last.Checked >= CodeUpdates.Interval || last.Checked - at > TimeSpan.FromHours(1))).ToArray();
        }
        bool any = false;
        await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (id, token) =>
        {
            try { Learn((await inspect(id, token).ConfigureAwait(false)) with { Id = id }, at); any = true; }
            catch (HubMissingException) { Learn(id, [], at); }
            catch (Exception e) when (!ct.IsCancellationRequested && e is IOException or HttpRequestException or InvalidDataException or OperationCanceledException or JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException or FormatException) { lock (gate) tried[id] = at; }
        }).ConfigureAwait(false);
        return any;
    }

    /// <summary>A model as its download record knows it: the repository is its source, and a GGUF file has one clean name
    /// ("gemma-4-26B-A4B-it · UD-Q4_K_M"). Without it nobody knows where the file came from.</summary>
    public static LocalModel Named(LocalModel model, DownloadedFolder[] downloads) => ModelDownloadFolders.Owner(downloads, model.Path) is not { } job ? model
        : model with { Name = job.Format == "GGUF" || model.Path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) ? ModelNames.FromFile(Path.GetFileName(model.Path)) : job.Repository.Split('/').Last(), Source = job.Repository };

    /// <summary>What to say when no model has a newer version: that they are up to date only when Hugging Face said so.</summary>
    public string Nothing(IEnumerable<LocalModel> models, DateTimeOffset? now = null)
    {
        if (!Allowed()) return "Update checks are off. /update on switches them back on.";
        var at = now ?? DateTimeOffset.UtcNow; var from = models.Where(m => m.Format == "GGUF" && m.Launchable).Select(ModelLadder.Repository).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (from.Length == 0) return "None of these models came from Hugging Face, so Mason doesn’t know of newer ones.";
        lock (gate) return from.All(id => read.GetValueOrDefault(id) is { } last && at - last.Checked < CodeUpdates.Interval) ? "Your models are up to date." : "Hugging Face didn’t answer, so Mason doesn’t know of newer ones. Try again later.";
    }

    /// <summary>The newer version of a model, or null. Only what its own repository has now of the very build it is counts, and only
    /// while it isn't here yet.</summary>
    public ModelUpdate? Of(LocalModel model, IReadOnlyCollection<ModelDownload> downloads, IEnumerable<LocalModel> files)
    {
        if (model.Format != "GGUF" || !model.Launchable || ModelLadder.Repository(model) is not { } repository || !Allowed()) return null;
        HubVariant[] all;
        lock (gate)
        {
            if (read.GetValueOrDefault(repository) is not { Files.Length: > 0 } known) return null;
            if (!builds.TryGetValue(repository, out all!)) builds[repository] = all = HubClient.Variants(known.Files);
        }
        return Newer(model, repository, all, downloads, files);
    }
    /// <summary>The same against a repository that was just read.</summary>
    public static ModelUpdate? Newer(LocalModel model, string repository, HubVariant[] builds, IReadOnlyCollection<ModelDownload> downloads, IEnumerable<LocalModel> files)
    {
        var old = downloads.FirstOrDefault(j => j.State == "Ready in library" && j.Format == "GGUF" && model.Path.StartsWith(j.Folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        string? inside = old != null ? Path.GetRelativePath(old.Folder, model.Path).Replace('\\', '/') : Regex.Match(model.Path, @"[\\/]snapshots[\\/][^\\/]+[\\/](?<path>.+)$") is { Success: true } cached ? cached.Groups["path"].Value.Replace('\\', '/') : null;
        if (inside == null || builds.FirstOrDefault(v => v.Weights is { Length: > 0 } w && Whole(w[0].Path) == Whole(inside)) is not { } build) return null;
        // The build as it is now may be here already, as another file.
        if (files.Any(f => f.Path != model.Path && f.Format == "GGUF" && f.Bytes == build.WeightBytes && Path.GetFileName(f.Path).Equals(Path.GetFileName(build.Weights[0].Path), StringComparison.OrdinalIgnoreCase)
            && (ModelLadder.Repository(f)?.Equals(repository, StringComparison.OrdinalIgnoreCase) ?? false))) return null;
        if (old == null) return model.Bytes == build.WeightBytes && build.Weights.Select((w, i) => (w, Part(model.Path, build.Weights.Length, i))).All(x => Stored(x.Item2) is not { } hash || hash == x.w.Hash) ? null : new(repository, build, build.Bytes, null);
        bool Has(HubFile f) => old.Files.Any(o => o.Path == f.Path && o.Size == f.Size && o.Hash == f.Hash);
        var now = builds.SelectMany(v => v.Files).DistinctBy(f => f.Path).ToDictionary(f => f.Path);
        bool newer = build.Weights.Any(w => !Has(w)) || old.Files.Any(o => now.TryGetValue(o.Path, out var f) && (f.Size != o.Size || f.Hash != o.Hash));
        return newer ? new(repository, build, build.Files.Where(f => !Has(f)).Sum(f => f.Size), old) : null;
    }
    /// <summary>A build's name without its parts: it is the same build when it is split another way.</summary>
    static string Whole(string path) => Regex.Replace(path, @"-\d{5}-of-\d{5}\.gguf$", ".gguf", RegexOptions.IgnoreCase).ToLowerInvariant();
    static string Part(string first, int parts, int index) => parts < 2 ? first : Regex.Replace(first, @"-\d{5}-of-(\d{5}\.gguf)$", $"-{index + 1:00000}-of-$1", RegexOptions.IgnoreCase);
    /// <summary>The hash a Hugging Face cache names a file's contents by; null where it keeps no such names.</summary>
    static string? Stored(string file) => stored.GetOrAdd(file, static f =>
    {
        try { return Path.GetFileName(new FileInfo(f).LinkTarget) is { } name && Regex.IsMatch(name, "^[a-fA-F0-9]{64}$") ? name.ToLowerInvariant() : ""; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }) is { Length: > 0 } hash ? hash : null;
    static readonly ConcurrentDictionary<string, string> stored = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The download that brings the newer version of a model, while it isn't finished.</summary>
    public static ModelDownload? Coming(LocalModel model, IEnumerable<ModelDownload> downloads) =>
        downloads.LastOrDefault(j => j.Home != null && !j.Terminal && model.Path.StartsWith(j.Folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
}
