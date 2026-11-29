using System.Text;
using System.Text.Json;

namespace Mason.Code;

/// <summary>
/// The per-project record of test results (docs/design/test-proof.md, "Flaky tests"): for each suite::test, the last 20
/// results with the fingerprint of the code they ran on. A test that has passed and failed on the same fingerprint is
/// flaky. It only records runs Mason makes anyway.
/// </summary>
public sealed class CodeTestRecords
{
    public const int Keep = 20;
    public sealed record Entry(string Fingerprint, string Outcome, DateTimeOffset At);
    sealed class Document
    {
        public int Version { get; set; } = 1;
        public Dictionary<string, List<Entry>> Tests { get; set; } = new(StringComparer.Ordinal);
    }

    readonly string path;
    readonly Document document;
    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    CodeTestRecords(string path, Document document) { this.path = path; this.document = document; }

    public static string PathFor(string settingsRoot, string root) => Path.Combine(settingsRoot, "test-records",
        CodeProtocol.Hash(Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).ToLowerInvariant()))[..24] + ".json");

    public static CodeTestRecords Load(string settingsRoot, string root)
    {
        var path = PathFor(settingsRoot, root);
        Document? document = null;
        try { if (File.Exists(path)) document = JsonSerializer.Deserialize<Document>(File.ReadAllText(path), Json); }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { }
        document ??= new();
        document.Tests = new(document.Tests ?? [], StringComparer.Ordinal);
        return new(path, document);
    }

    static string Key(string suite, string id) => suite + "::" + id;

    public void Add(string suite, TestRun run, string fingerprint)
    {
        if (!run.Usable) return;
        var now = DateTimeOffset.UtcNow;
        foreach (var result in run.Results)
        {
            if (result.Outcome is not ("passed" or "failed")) continue;
            var key = Key(suite, result.Id);
            if (!document.Tests.TryGetValue(key, out var list)) document.Tests[key] = list = [];
            list.Add(new(fingerprint, result.Outcome, now));
            if (list.Count > Keep) list.RemoveRange(0, list.Count - Keep);
        }
    }

    /// <summary>True when the test has both passed and failed on the same code.</summary>
    public bool IsFlaky(string suite, string id) =>
        document.Tests.TryGetValue(Key(suite, id), out var list) &&
        list.GroupBy(e => e.Fingerprint).Any(g => g.Any(e => e.Outcome == "passed") && g.Any(e => e.Outcome == "failed"));

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Keep the file bounded: the 5000 most recently run tests.
        if (document.Tests.Count > 5000)
            document.Tests = document.Tests.OrderByDescending(p => p.Value.LastOrDefault()?.At).Take(5000).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(document, Json));
        File.Move(temp, path, true);
    }
}
