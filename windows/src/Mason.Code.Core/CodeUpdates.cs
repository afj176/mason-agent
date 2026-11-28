using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mason.Code;

/// <summary>update-check.json in Mason's data folder, shared by the app and the CLI.</summary>
public sealed record CodeUpdateState(bool Enabled = true, DateTimeOffset? Checked = null, string? Latest = null, string? Url = null, string? Dismissed = null);

/// <summary>
/// Update notices: at most once a day, ask GitHub for the latest release number and say when it is newer than this build.
/// Nothing is downloaded or installed. The request carries no identifying data and a generic User-Agent; failures are silent.
/// </summary>
public static partial class CodeUpdates
{
    public const string Source = "https://api.github.com/repos/afj176/mason-agent/releases/latest";
    public const string UserAgent = "MasonAgent-UpdateCheck";
    public const string SettingNote = "Once a day, Mason asks GitHub for the latest release number. Nothing about you or your projects is sent.";
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    static string File_(string root) => Path.Combine(root, "update-check.json");
    static readonly object gate = new();

    [GeneratedRegex(@"\A[vV]?(\d{1,9})\.(\d{1,9})\.(\d{1,9})(?:[-+][0-9A-Za-z.+-]*)?\z")] private static partial Regex VersionPattern();

    /// <summary>major.minor.patch from "2.9.0" or "v2.9.0" (build metadata after + or - is ignored); null for anything else.</summary>
    public static (int Major, int Minor, int Patch)? Parse(string? text)
    {
        if (text == null) return null;
        var match = VersionPattern().Match(text.Trim());
        if (!match.Success) return null;
        return (int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value), int.Parse(match.Groups[3].Value));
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

    public static CodeUpdateState Load(string root)
    {
        try
        {
            var path = File_(root);
            if (!File.Exists(path) || new FileInfo(path).Length > 8192) return new();
            return JsonSerializer.Deserialize<CodeUpdateState>(File.ReadAllText(path)) ?? new();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    public static void Save(string root, CodeUpdateState state)
    {
        lock (gate)
        {
            Directory.CreateDirectory(root);
            var path = File_(root); var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            try { File.WriteAllText(temp, JsonSerializer.Serialize(state)); File.Move(temp, path, true); }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }

    /// <summary>Whether a check may run now: switched on, and the last one is a day old (or in the future, after a clock change).</summary>
    public static bool Due(CodeUpdateState state, DateTimeOffset now) =>
        state.Enabled && (state.Checked is not { } at || now - at >= Interval || at - now > TimeSpan.FromHours(1));

    public static void SetEnabled(string root, bool on) { var state = Load(root); Save(root, state with { Enabled = on }); }
    /// <summary>Hides the notice for this version only.</summary>
    public static void Dismiss(string root, string version) { var state = Load(root); Save(root, state with { Dismissed = version }); }

    /// <summary>The newer version to tell people about, or null.</summary>
    public static string? Newer(CodeUpdateState state, string current) => state.Enabled && IsNewer(state.Latest, current) ? state.Latest : null;
    /// <summary>The app's notice: newer and not dismissed.</summary>
    public static string? Notice(CodeUpdateState state, string current) => Newer(state, current) is { } latest && state.Dismissed != latest ? latest : null;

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
            var tag = json.RootElement.TryGetProperty("tag_name", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            var url = json.RootElement.TryGetProperty("html_url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
            var version = Parse(tag) is { } v ? $"{v.Major}.{v.Minor}.{v.Patch}" : null;
            // Only a GitHub page is ever offered as the What's new link.
            if (url != null && !url.StartsWith("https://github.com/", StringComparison.Ordinal)) url = null;
            state = Load(root) with { Checked = at, Latest = version, Url = version == null ? null : url };
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException or InvalidOperationException or IOException)
        {
            state = Load(root) with { Checked = at };
        }
        try { Save(root, state); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return state;
    }

    /// <summary>/update in the CLI: "", on or off.</summary>
    public static async Task<string> Command(string rest, string root, string current, HttpMessageHandler? handler = null)
    {
        switch (rest.Trim().ToLowerInvariant())
        {
            case "off": SetEnabled(root, false); return "Update checks are off. /update on switches them back on.";
            case "on": SetEnabled(root, true); break;
            case "": break;
            default: return "Use /update, /update on or /update off.";
        }
        var before = Load(root);
        if (!before.Enabled) return "Update checks are off. /update on switches them back on.";
        var state = await Check(root, force: true, handler: handler);
        if (Newer(state, current) is { } latest) return $"Mason {latest} is available: {state.Url}";
        if (state.Latest == null) return "Could not reach GitHub to check for updates. This is Mason " + current + ".";
        return "Mason " + current + " is the latest release.";
    }
}
