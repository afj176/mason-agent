using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mason.Code;

/// <summary>One file of a Mason release: only ever a github.com/afj176/mason-agent release download with a published SHA-256.</summary>
public sealed record CodeReleaseAsset(string Name, long Size, string Sha256, string Url);

/// <summary>A release as GitHub describes it, after pinning: version, tag, page, first line of the notes and its files.</summary>
public sealed record CodeRelease(string Version, string Tag, string Url, string? Notes, CodeReleaseAsset[] Assets);

/// <summary>update-check.json in Mason's data folder, shared by the app and the CLI. Downloaded is a verified installer
/// for DownloadedVersion, kept until it is installed or a newer release replaces it.</summary>
public sealed record CodeUpdateState(bool Enabled = true, DateTimeOffset? Checked = null, string? Latest = null, string? Url = null, string? Dismissed = null,
    string? Notes = null, CodeReleaseAsset[]? Assets = null, bool AutoInstall = false, string? Downloaded = null, string? DownloadedVersion = null);

/// <summary>
/// Update notices: at most once a day, ask GitHub for the latest release and say when it is newer than this build.
/// A release is downloaded only when asked (Update, /update install, or "Install updates automatically"), only from
/// this repository's release downloads, and only kept when its SHA-256 matches the one GitHub publishes. The request
/// carries no identifying data and a generic User-Agent; check failures are silent.
/// </summary>
public static partial class CodeUpdates
{
    public const string Repository = "afj176/mason-agent";
    public const string Source = "https://api.github.com/repos/" + Repository + "/releases/latest";
    public const string ReleasePages = "https://github.com/" + Repository + "/releases/";
    public const string DownloadPrefix = "https://github.com/" + Repository + "/releases/download/";
    public const string UserAgent = "MasonAgent-UpdateCheck";
    public const string SettingNote = "Once a day, Mason asks GitHub for the latest release and, while Models is open, Hugging Face for newer versions of your downloaded models. App updates download from GitHub only when you choose Update or turn on automatic installs, and install only after they match the published files. Nothing about you or your projects is sent.";
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);
    /// <summary>No Mason download is larger than this; a bigger one is refused before it is written.</summary>
    public const long MaxAssetBytes = 1L << 30;

    static string File_(string root) => Path.Combine(root, "update-check.json");
    static readonly object gate = new();

    [GeneratedRegex(@"\A[vV]?(\d{1,9})(?:\.(\d{1,9}))?(?:\.(\d{1,9}))?(?:[-+][0-9A-Za-z.+-]*)?\z")] private static partial Regex VersionPattern();

    /// <summary>major.minor.patch from "2", "2.9", "2.9.0" or "v2.9.0" (missing parts are 0; build metadata after + or - is
    /// ignored); null for anything else.</summary>
    public static (int Major, int Minor, int Patch)? Parse(string? text)
    {
        if (text == null) return null;
        var match = VersionPattern().Match(text.Trim());
        if (!match.Success) return null;
        static int Part(Group g) => g.Success ? int.Parse(g.Value) : 0;
        return (Part(match.Groups[1]), Part(match.Groups[2]), Part(match.Groups[3]));
    }

    /// <summary>Numeric comparison of two versions; null when either is not a version.</summary>
    public static int? Compare(string? a, string? b)
    {
        if (Parse(a) is not { } x || Parse(b) is not { } y) return null;
        return x.CompareTo(y);
    }

    /// <summary>True only when <paramref name="latest"/> is a version newer than <paramref name="current"/>.</summary>
    public static bool IsNewer(string? latest, string? current) => Compare(latest, current) > 0;

    /// <summary>This build's version: the entry program's informational version without its +commit suffix.</summary>
    public static string CurrentVersion()
    {
        var assembly = System.Reflection.Assembly.GetEntryAssembly();
        var informational = assembly?.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false).OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion;
        var text = informational ?? assembly?.GetName().Version?.ToString(3) ?? "0.0.0";
        var plus = text.IndexOf('+');
        return plus >= 0 ? text[..plus] : text;
    }

    const string What = "The settings for updates";
    /// <summary>What is saved. While the file can't be read Mason looks for no update, because that may be switched off in it
    /// (docs/design/review-fixes.md §26).</summary>
    public static CodeUpdateState Load(string root)
    {
        try { return CodeSavedFile.Read<CodeUpdateState>(File_(root), What) ?? new(); }
        catch (IOException) { return new() { Enabled = false }; }
    }
    /// <summary>Why the settings for updates can't be read, for where they are shown; null when they can be.</summary>
    public static string? Problem(string root) => CodeSavedFile.Problem<CodeUpdateState>(File_(root), What);

    public static void Save(string root, CodeUpdateState state)
    {
        lock (gate) ModelRecords.WriteAtomic(File_(root), JsonSerializer.Serialize(state));
    }

    /// <summary>Whether a check may run now: switched on, and the last one is a day old (or in the future, after a clock change).</summary>
    public static bool Due(CodeUpdateState state, DateTimeOffset now) =>
        state.Enabled && (state.Checked is not { } at || now - at >= Interval || at - now > TimeSpan.FromHours(1));

    /// <summary>Changes what is saved. Throws, and says which file it is, when it can't be read.</summary>
    static CodeUpdateState Change(string root, Func<CodeUpdateState, CodeUpdateState> change)
    {
        lock (gate) { var state = change(CodeSavedFile.ToChange<CodeUpdateState>(File_(root), What) ?? new()); Save(root, state); return state; }
    }

    public static void SetEnabled(string root, bool on) => Change(root, saved => saved with { Enabled = on });
    /// <summary>Settings › General › Install updates automatically.</summary>
    public static void SetAutoInstall(string root, bool on) => Change(root, saved => saved with { AutoInstall = on });
    /// <summary>Hides the notice for this version only.</summary>
    public static void Dismiss(string root, string version) => Change(root, saved => saved with { Dismissed = version });

    /// <summary>The newer version to tell people about, or null.</summary>
    public static string? Newer(CodeUpdateState state, string current) => state.Enabled && IsNewer(state.Latest, current) ? state.Latest : null;
    /// <summary>The app's notice: newer and not dismissed.</summary>
    public static string? Notice(CodeUpdateState state, string current) => Newer(state, current) is { } latest && state.Dismissed != latest ? latest : null;

    /// <summary>A copy that was unpacked from the ZIP, or made portable with portable.flag. Setup would install a second Mason
    /// and leave this one as it is, so Update opens the release page instead (docs/design/review-fixes.md §25). Setup puts its
    /// uninstaller beside the program it installs.</summary>
    public static bool ZipCopy(string programFolder)
    {
        try { return File.Exists(Path.Combine(programFolder, "portable.flag")) || !Directory.EnumerateFiles(programFolder, "unins???.exe").Any(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }
    /// <summary>How a ZIP copy gets the new version: its data and portable.flag stay where they are.</summary>
    public static string ZipSteps(string version, string programFolder) =>
        $"This copy came as a ZIP: get MasonAgent-{version}-win-x64.zip from that page, close Mason, and copy its files into {Path.TrimEndingDirectorySeparator(programFolder)}";
    public static string SetupName(string version) => $"MasonAgent-{version}-Setup-x64.exe";
    /// <summary>The Windows installer of the latest release, when the release has one.</summary>
    public static CodeReleaseAsset? SetupAsset(CodeUpdateState state) => state.Latest is { } v ? state.Assets?.FirstOrDefault(a => a.Name == SetupName(v)) : null;
    public static CodeReleaseAsset? SumsAsset(CodeUpdateState state) => state.Assets?.FirstOrDefault(a => a.Name == "SHA256SUMS.txt");
    /// <summary>The verified installer already on disk for the latest release, or null.</summary>
    public static string? ReadyInstaller(CodeUpdateState state) =>
        state.Downloaded is { } path && state.DownloadedVersion == state.Latest && state.Latest != null && File.Exists(path) ? path : null;

    /// <summary>
    /// Reads a release from GitHub's JSON. The page is the release's own html_url only when it is this repository's
    /// release page, otherwise the canonical tag page, so "What's new" always opens something. Files are kept only
    /// when they are https downloads from this repository's release with this tag, carry a sha256 digest and are no
    /// larger than <see cref="MaxAssetBytes"/>. Null when the tag is not a version.
    /// </summary>
    public static CodeRelease? ParseRelease(JsonElement root)
    {
        var tag = root.TryGetProperty("tag_name", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        if (tag == null || Parse(tag) is not { } v || tag.IndexOfAny(['/', '\\', '?', '#']) >= 0) return null;
        var version = $"{v.Major}.{v.Minor}.{v.Patch}";
        var page = ReleasePages + "tag/" + Uri.EscapeDataString(tag);
        var url = root.TryGetProperty("html_url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
        if (url == null || !url.StartsWith(ReleasePages, StringComparison.Ordinal) || !Uri.TryCreate(url, UriKind.Absolute, out _)) url = page;
        string? notes = null;
        if (root.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.String) notes = FirstNote(b.GetString() ?? "");
        var assets = new List<CodeReleaseAsset>();
        if (root.TryGetProperty("assets", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var a in list.EnumerateArray())
            {
                if (a.ValueKind != JsonValueKind.Object) continue;
                var name = a.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
                var size = a.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var bytes) ? bytes : 0;
                var digest = a.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() ?? "" : "";
                var link = a.TryGetProperty("browser_download_url", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() ?? "" : "";
                var sha = digest.StartsWith("sha256:", StringComparison.Ordinal) ? digest[7..].ToLowerInvariant() : "";
                if (name.Length == 0 || name.IndexOfAny(['/', '\\', ':']) >= 0 || size <= 0 || size > MaxAssetBytes || sha.Length != 64 || !sha.All(Uri.IsHexDigit)) continue;
                if (!Pinned(link, tag, name)) continue;
                assets.Add(new(name, size, sha, link));
            }
        return new(version, tag, url, notes, assets.ToArray());
    }

    /// <summary>True only for https://github.com/afj176/mason-agent/releases/download/&lt;tag&gt;/&lt;name&gt;.</summary>
    public static bool Pinned(string link, string? tag, string name)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.Host != "github.com" || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.UserInfo) || !uri.IsDefaultPort) return false;
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        var prefix = "/" + Repository + "/releases/download/";
        if (!path.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var rest = path[prefix.Length..].Split('/');
        return rest.Length == 2 && (tag == null || rest[0] == tag) && rest[1] == name;
    }

    /// <summary>The first line of release notes worth showing: headings skipped, a list bullet and GitHub's
    /// " by @someone in https://…" tail removed, at most 140 characters.</summary>
    public static string? FirstNote(string body)
    {
        foreach (var raw in body.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("<!--", StringComparison.Ordinal) || line.StartsWith("**Full Changelog**", StringComparison.Ordinal)) continue;
            line = line.TrimStart('*', '-', ' ').Trim();
            line = ByTail().Replace(line, "").Trim();
            if (line.Length == 0) continue;
            return line.Length > 140 ? line[..139] + "…" : line;
        }
        return null;
    }
    [GeneratedRegex(@"\s+by\s+@[\w-]+(\s+in\s+https?://\S+)?\s*$")] private static partial Regex ByTail();

    /// <summary>
    /// Checks GitHub when due (or always with <paramref name="force"/>, which /update uses) and saves the result. Never
    /// throws: a failure keeps the last known result and still counts as the day's check, so an offline computer is not
    /// asked again until tomorrow. With checks off nothing is sent, even when forced.
    /// </summary>
    public static async Task<CodeUpdateState> Check(string root, bool force = false, HttpMessageHandler? handler = null, DateTimeOffset? now = null, CancellationToken cancellation = default)
    {
        var state = Load(root);
        var at = now ?? DateTimeOffset.UtcNow;
        if (!state.Enabled || !force && !Due(state, at)) return state;
        Func<CodeUpdateState, CodeUpdateState> answer = saved => saved with { Checked = at };
        try
        {
            using var client = handler == null ? new HttpClient() : new HttpClient(handler, false);
            client.Timeout = TimeSpan.FromSeconds(10);
            using var request = new HttpRequestMessage(HttpMethod.Get, Source);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue(UserAgent, null));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using var response = await client.SendAsync(request, cancellation);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellation));
            var release = json.RootElement.ValueKind == JsonValueKind.Object ? ParseRelease(json.RootElement) : null;
            answer = saved =>
            {
                var found = saved with { Checked = at, Latest = release?.Version, Url = release?.Url, Notes = release?.Notes, Assets = release?.Assets };
                // A download for an older release is no longer the one to install.
                return found.DownloadedVersion != null && found.DownloadedVersion != found.Latest ? found with { Downloaded = null, DownloadedVersion = null } : found;
            };
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException or InvalidOperationException or IOException) { }
        try { return Change(root, answer); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return answer(Load(root)); }
    }

    /// <summary>For an app that stays open (docs/design/review-fixes.md §25): the same check, when a day has gone by since the last
    /// one and Mason isn't <paramref name="busy"/>. Whether it looked.</summary>
    public static async Task<bool> CheckAgain(string root, bool busy, HttpMessageHandler? handler = null, DateTimeOffset? now = null)
    {
        if (busy || !Due(Load(root), now ?? DateTimeOffset.UtcNow)) return false;
        await Check(root, handler: handler, now: now);
        return true;
    }

    /// <summary>/update: "", on, off or install (install is handled by the caller, which can show progress).</summary>
    /// <param name="zipFolder">Where this copy is, when it came as a ZIP.</param>
    public static async Task<string> Command(string rest, string root, string current, HttpMessageHandler? handler = null, bool canInstall = false, string? zipFolder = null)
    {
        switch (rest.Trim().ToLowerInvariant())
        {
            case "off": SetEnabled(root, false); return "Update checks are off. /update on switches them back on.";
            case "on": SetEnabled(root, true); break;
            case "": break;
            default: return canInstall ? "Use /update, /update install, /update on or /update off." : "Use /update, /update on or /update off.";
        }
        if (Problem(root) is { } unread) return unread;
        var before = Load(root);
        if (!before.Enabled) return "Update checks are off. /update on switches them back on.";
        var state = await Check(root, force: true, handler: handler);
        if (Newer(state, current) is { } latest)
            return $"Mason {latest} is available: {state.Url}" + (zipFolder != null ? "\n" + ZipSteps(latest, zipFolder) : canInstall && SetupAsset(state) != null ? "\n/update install downloads, verifies and installs it." : "");
        if (state.Latest == null) return "Could not reach GitHub to check for updates. This is Mason " + current + ".";
        return "Mason " + current + " is the latest release.";
    }
}
