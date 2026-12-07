using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Mason.Code;

/// <summary>
/// Installing a Mason release on Windows: download the installer from the pinned release, check its SHA-256 against
/// the digest GitHub publishes (and SHA256SUMS.txt when the release has it), then hand over to a small relauncher that
/// waits for Mason to exit, runs the installer silently and opens Mason again through Explorer.
/// </summary>
public static partial class CodeUpdates
{
    /// <summary>Where downloads and the relauncher live: &lt;data&gt;\updates.</summary>
    public static string UpdatesFolder(string root) => Path.Combine(root, "updates");

    /// <summary>Redirects may only lead to github.com or GitHub's download hosts, over https.</summary>
    public static bool AllowedHost(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo) &&
        (uri.Host == "github.com" || uri.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Downloads one release file into <paramref name="folder"/> and returns its path. The file is written as .partial and
    /// moved into place only when its size and SHA-256 match the release (and its line in SHA256SUMS.txt, when given).
    /// Anything else is deleted and reported in plain words.
    /// </summary>
    public static async Task<string> Download(CodeReleaseAsset asset, string folder, Action<long, long>? progress, CancellationToken ct, HttpMessageHandler? handler = null, CodeReleaseAsset? sums = null)
    {
        if (!Pinned(asset.Url, null, asset.Name) || asset.Size <= 0 || asset.Size > MaxAssetBytes || asset.Sha256.Length != 64)
            throw new InvalidDataException("This download isn't one of Mason's GitHub release files, so it wasn't fetched.");
        Directory.CreateDirectory(folder);
        var final = Path.Combine(folder, asset.Name);
        var partial = final + ".partial";
        using var client = handler == null ? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) : new HttpClient(handler, false);
        client.Timeout = Timeout.InfiniteTimeSpan;
        try
        {
            string? listed = null;
            if (sums != null && sums.Size <= 65536)
            {
                using var text = new MemoryStream();
                await Fetch(client, sums, text, null, ct);
                listed = Listed(Encoding.ASCII.GetString(text.ToArray()), asset.Name);
                if (listed != null && !listed.Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The download didn't match the published file, so it was discarded.");
            }
            await using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, true))
                await Fetch(client, asset, output, progress, ct);
            File.Move(partial, final, true);
            return final;
        }
        finally { try { if (File.Exists(partial)) File.Delete(partial); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    /// <summary>The checksum SHA256SUMS.txt gives for <paramref name="name"/>, or null when it isn't listed.</summary>
    public static string? Listed(string sums, string name)
    {
        foreach (var line in sums.Replace("\r", "").Split('\n'))
        {
            var match = SumLine().Match(line.Trim());
            if (match.Success && match.Groups[2].Value.Trim() == name) return match.Groups[1].Value.ToLowerInvariant();
        }
        return null;
    }
    [GeneratedRegex(@"^([0-9A-Fa-f]{64})\s+\*?(.+)$")] private static partial Regex SumLine();

    static async Task Fetch(HttpClient client, CodeReleaseAsset asset, Stream output, Action<long, long>? progress, CancellationToken ct)
    {
        var uri = new Uri(asset.Url);
        for (int hops = 0; ; hops++)
        {
            if (hops > 5) throw new IOException("GitHub redirected the download too many times.");
            if (!AllowedHost(uri)) throw new IOException("GitHub sent the download somewhere other than GitHub, so it was stopped.");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue(UserAgent, null));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } next) { uri = next.IsAbsoluteUri ? next : new Uri(uri, next); continue; }
            if (!response.IsSuccessStatusCode) throw new IOException("GitHub answered HTTP " + (int)response.StatusCode + " for " + asset.Name + ".");
            if (response.Content.Headers.ContentLength is { } declared && declared != asset.Size) throw new InvalidDataException(asset.Name + " is a different size than the release says, so it wasn't kept.");
            await using var input = await response.Content.ReadAsStreamAsync(ct);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[1 << 16]; long total = 0; int read; var shown = DateTime.MinValue;
            while ((read = await input.ReadAsync(buffer, ct)) > 0)
            {
                total += read;
                if (total > asset.Size) throw new InvalidDataException(asset.Name + " is larger than the release says, so it wasn't kept.");
                hash.AppendData(buffer, 0, read); await output.WriteAsync(buffer.AsMemory(0, read), ct);
                if (progress != null && DateTime.UtcNow - shown > TimeSpan.FromMilliseconds(250)) { shown = DateTime.UtcNow; progress(total, asset.Size); }
            }
            progress?.Invoke(total, asset.Size);
            if (total != asset.Size) throw new IOException("The download of " + asset.Name + " ended early.");
            if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The download didn't match the published file, so it was discarded.");
            return;
        }
    }

    /// <summary>Checks a downloaded installer again just before it runs.</summary>
    public static bool Verify(string path, CodeReleaseAsset asset)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != asset.Size) return false;
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Downloads and verifies the latest installer and records it as ready. Returns its path.</summary>
    public static async Task<string> DownloadInstaller(string root, Action<long, long>? progress, CancellationToken ct, HttpMessageHandler? handler = null)
    {
        var state = Load(root);
        var asset = SetupAsset(state) ?? throw new InvalidOperationException("This release has no Windows installer yet. Try again later, or use the download page.");
        if (ReadyInstaller(state) is { } ready && Verify(ready, asset)) return ready;
        var path = await Download(asset, Path.Combine(UpdatesFolder(root), state.Latest!), progress, ct, handler, SumsAsset(state));
        Save(root, Load(root) with { Downloaded = path, DownloadedVersion = state.Latest });
        return path;
    }

    static string Batch(string path) => "\"" + path.Replace("%", "%%") + "\"";

    /// <summary>
    /// The relauncher: waits (up to two minutes) for process <paramref name="waitFor"/> to exit so Setup finds Mason closed,
    /// runs the installer silently with a log, records its exit code beside the log, then, when <paramref name="relaunch"/>
    /// is given, opens it through Explorer. Explorer starts Mason exactly as the Start menu does; started by Setup or by
    /// this script directly, Windows' RedirectionGuard would refuse the junctions model folders use (see MasonAgent.iss).
    /// </summary>
    public static string RelaunchScript(string setup, string log, int waitFor, string? relaunch)
    {
        var lines = new List<string>
        {
            "@echo off",
            "setlocal",
            "set tries=0",
            ":wait",
            $"tasklist /FI \"PID eq {waitFor}\" /NH 2>nul | find \" {waitFor} \" >nul",
            "if not errorlevel 1 goto again",
            // Gone on two looks a second apart: a busy machine can make one tasklist miss a running process.
            "ping -n 2 127.0.0.1 >nul",
            $"tasklist /FI \"PID eq {waitFor}\" /NH 2>nul | find \" {waitFor} \" >nul",
            "if errorlevel 1 goto install",
            ":again",
            "set /a tries+=1",
            "if %tries% GEQ 120 goto install",
            "ping -n 2 127.0.0.1 >nul",
            "goto wait",
            ":install",
            $"{Batch(setup)} /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /LOG={Batch(log)}",
            // Redirect first: "echo 0>file" would redirect handle 0 instead of writing the code.
            $">{Batch(log + ".exit")} echo %errorlevel%",
        };
        if (relaunch != null) lines.Add($"\"%SystemRoot%\\explorer.exe\" {Batch(relaunch)}");
        lines.Add("endlocal");
        return string.Join("\r\n", lines) + "\r\n";
    }

    /// <summary>Writes the relauncher next to the installer and starts it detached. Returns the installer log path.</summary>
    public static string StartInstaller(string root, string setup, int waitFor, string? relaunch)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(setup))!;
        var log = Path.Combine(folder, "setup-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + ".log");
        var script = Path.Combine(folder, "install-and-relaunch.cmd");
        File.WriteAllText(script, RelaunchScript(Path.GetFullPath(setup), log, waitFor, relaunch), Encoding.ASCII);
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var info = new ProcessStartInfo(Path.Combine(system, "cmd.exe"), "/d /c \"" + script + "\"")
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder,
            RedirectStandardInput = false, RedirectStandardOutput = false, RedirectStandardError = false
        };
        using var process = Process.Start(info) ?? throw new IOException("The installer helper could not be started.");
        return log;
    }
}
