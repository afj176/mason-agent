using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Mason.Code;

/// <summary>One test's result: passed, failed or skipped, with the first part of its failure message and its file when the
/// framework says.</summary>
public sealed record TestOutcome(string Id, string Outcome, string Message = "", string? File = null);

/// <summary>
/// Reads per-test results from the output frameworks already write (docs/design/test-proof.md, "Reading results"). A test
/// reported twice keeps its worst outcome. Readers never throw on odd content: what cannot be read is left out.
/// </summary>
public static class CodeTestReports
{
    public const int MaxTests = 20_000;
    static readonly Regex Ansi = new(@"\x1B\[[0-9;?]*[ -/]*[@-~]", RegexOptions.Compiled);

    public static List<TestOutcome> Read(string reader, IEnumerable<string> documents)
    {
        var results = new Dictionary<string, TestOutcome>(StringComparer.Ordinal);
        void Add(string? id, string outcome, string? message = null, string? file = null)
        {
            if (string.IsNullOrWhiteSpace(id) || results.Count >= MaxTests) return;
            id = id.Trim();
            if (id.Length > 400) id = id[..400];
            var entry = new TestOutcome(id, outcome, Short(message), string.IsNullOrWhiteSpace(file) ? null : file.Replace('\\', '/'));
            if (!results.TryGetValue(id, out var known) || Rank(outcome) > Rank(known.Outcome)) results[id] = entry;
        }
        foreach (var raw in documents)
        {
            var text = Ansi.Replace(raw ?? "", "");
            try
            {
                switch (reader)
                {
                    case "junit": Junit(text, Add); break;
                    case "trx": Trx(text, Add); break;
                    case "tap": Tap(text, Add); break;
                    case "go-json": GoJson(text, Add); break;
                    case "dart-json": DartJson(text, Add); break;
                    case "jest-json": JestJson(text, Add); break;
                    case "rspec-json": RspecJson(text, Add); break;
                    case "cargo-text": Lines(text, @"^test (?<id>\S+) \.\.\. (?<o>ok|FAILED|ignored)\b", o => o switch { "ok" => "passed", "FAILED" => "failed", _ => "skipped" }, Add); break;
                    case "nextest-text": Lines(text, @"^\s*(?<o>PASS|FAIL|SIGSEGV|SIGABRT|TIMEOUT|LEAK-FAIL|SKIP)\s+\[[^\]]*\]\s+(?<bin>\S+)\s+(?<id>\S+)\s*$", o => o switch { "PASS" => "passed", "SKIP" => "skipped", _ => "failed" }, Add, bin: true); break;
                    case "unittest-text": Unittest(text, Add); break;
                    case "minitest-text": Lines(text, @"^(?<id>\S+#\S+) = [\d.]+ s = (?<o>[.FES])\s*$", o => o switch { "." => "passed", "S" => "skipped", _ => "failed" }, Add); break;
                    case "exit": break;
                    default: throw new ArgumentException("Unknown test reader " + reader + ".");
                }
            }
            catch (Exception e) when (e is XmlException or JsonException or FormatException or InvalidOperationException or KeyNotFoundException) { }
        }
        return results.Values.ToList();
    }

    static int Rank(string outcome) => outcome switch { "failed" => 2, "passed" => 1, _ => 0 };

    public static string Short(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "";
        var text = Ansi.Replace(message, "").Trim();
        if (text.Length > 1200) text = text[..1200];
        return text;
    }

    static XDocument Xml(string text)
    {
        using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 64L * 1024 * 1024 });
        return XDocument.Load(reader);
    }

    static void Junit(string text, Action<string?, string, string?, string?> add)
    {
        // Some runners (busted -o junit, bats) print other lines around the XML.
        int start = text.IndexOf('<');
        if (start < 0) return;
        foreach (var e in Xml(text[start..]).Descendants().Where(x => x.Name.LocalName == "testcase"))
        {
            string? cls = (string?)e.Attribute("classname"), name = (string?)e.Attribute("name");
            string id = string.Join(".", new[] { cls, name }.Where(x => !string.IsNullOrEmpty(x)));
            var failure = e.Elements().FirstOrDefault(x => x.Name.LocalName is "failure" or "error");
            bool skipped = e.Elements().Any(x => x.Name.LocalName == "skipped");
            string? message = failure == null ? null : ((string?)failure.Attribute("message") is { Length: > 0 } m ? m + "\n" : "") + failure.Value;
            add(id, failure != null ? "failed" : skipped ? "skipped" : "passed", message, (string?)e.Attribute("file"));
        }
    }

    static void Trx(string text, Action<string?, string, string?, string?> add)
    {
        foreach (var e in Xml(text).Descendants().Where(x => x.Name.LocalName == "UnitTestResult"))
        {
            string? message = e.Descendants().FirstOrDefault(x => x.Name.LocalName == "Message")?.Value;
            add((string?)e.Attribute("testName"), (string?)e.Attribute("outcome") switch { "Passed" => "passed", "Failed" or "Error" or "Timeout" or "Aborted" => "failed", _ => "skipped" }, message, null);
        }
    }

    static void Tap(string text, Action<string?, string, string?, string?> add)
    {
        foreach (var line in text.Split('\n'))
        {
            var m = Regex.Match(line.TrimEnd('\r'), @"^\s*(?<o>not ok|ok)\s+\d+(?:\s+-)?\s+(?<id>.+?)(?:\s+#\s*(?<d>SKIP|TODO)\b.*)?$", RegexOptions.IgnoreCase);
            if (m.Success) add(m.Groups["id"].Value, m.Groups["d"].Success ? "skipped" : m.Groups["o"].Value.Equals("ok", StringComparison.OrdinalIgnoreCase) ? "passed" : "failed", null, null);
        }
    }

    static IEnumerable<JsonElement> JsonLines(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith('{')) continue;
            JsonDocument? document = null;
            try { document = JsonDocument.Parse(trimmed); } catch (JsonException) { }
            if (document != null) using (document) yield return document.RootElement.Clone();
        }
    }

    static void GoJson(string text, Action<string?, string, string?, string?> add)
    {
        var output = new Dictionary<string, System.Text.StringBuilder>();
        foreach (var e in JsonLines(text))
        {
            if (!e.TryGetProperty("Test", out var test) || !e.TryGetProperty("Action", out var action)) continue;
            string package = e.TryGetProperty("Package", out var p) ? p.GetString() ?? "" : "";
            string id = package + "/" + test.GetString();
            if (action.GetString() == "output" && e.TryGetProperty("Output", out var o))
            { if (!output.TryGetValue(id, out var sb)) output[id] = sb = new(); if (sb.Length < 4000) sb.Append(o.GetString()); continue; }
            var outcome = action.GetString() switch { "pass" => "passed", "fail" => "failed", "skip" => "skipped", _ => null };
            if (outcome != null) add(id, outcome, outcome == "failed" && output.TryGetValue(id, out var said) ? said.ToString() : null, null);
        }
    }

    static void DartJson(string text, Action<string?, string, string?, string?> add)
    {
        var names = new Dictionary<int, (string Name, string? File)>();
        var errors = new Dictionary<int, string>();
        foreach (var e in JsonLines(text))
        {
            if (!e.TryGetProperty("type", out var type)) continue;
            switch (type.GetString())
            {
                case "testStart":
                    var t = e.GetProperty("test");
                    string? file = t.TryGetProperty("root_url", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString()
                        : t.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                    if (file != null && Uri.TryCreate(file, UriKind.Absolute, out var uri) && uri.IsFile) file = uri.LocalPath;
                    names[t.GetProperty("id").GetInt32()] = (t.GetProperty("name").GetString() ?? "", file);
                    break;
                case "error":
                    errors[e.GetProperty("testID").GetInt32()] = e.TryGetProperty("error", out var err) ? err.GetString() ?? "" : "";
                    break;
                case "testDone":
                    if (e.TryGetProperty("hidden", out var hidden) && hidden.GetBoolean()) break;
                    int id = e.GetProperty("testID").GetInt32();
                    if (!names.TryGetValue(id, out var known)) break;
                    bool skipped = e.TryGetProperty("skipped", out var s) && s.GetBoolean();
                    string result = e.TryGetProperty("result", out var res) ? res.GetString() ?? "" : "";
                    add(known.Name, skipped ? "skipped" : result == "success" ? "passed" : "failed", errors.GetValueOrDefault(id), known.File);
                    break;
            }
        }
    }

    static void JestJson(string text, Action<string?, string, string?, string?> add)
    {
        using var document = JsonDocument.Parse(text);
        foreach (var file in document.RootElement.GetProperty("testResults").EnumerateArray())
        {
            string? path = file.TryGetProperty("name", out var n) ? n.GetString() : null;
            if (!file.TryGetProperty("assertionResults", out var assertions)) continue;
            foreach (var a in assertions.EnumerateArray())
            {
                string status = a.TryGetProperty("status", out var st) ? st.GetString() ?? "" : "";
                string? message = a.TryGetProperty("failureMessages", out var fm) && fm.ValueKind == JsonValueKind.Array ? string.Join("\n", fm.EnumerateArray().Select(x => x.GetString())) : null;
                string id = a.TryGetProperty("fullName", out var full) ? full.GetString() ?? "" : a.GetProperty("title").GetString() ?? "";
                add(id, status switch { "passed" => "passed", "failed" => "failed", _ => "skipped" }, message, path);
            }
        }
    }

    static void RspecJson(string text, Action<string?, string, string?, string?> add)
    {
        // RSpec may print other lines first ("Run options: exclude {:slow=>true}"); the report is the object that opens with a key.
        int start = text.IndexOf("{\"", StringComparison.Ordinal);
        if (start < 0) return;
        using var document = JsonDocument.Parse(text[start..]);
        foreach (var e in document.RootElement.GetProperty("examples").EnumerateArray())
        {
            string status = e.TryGetProperty("status", out var st) ? st.GetString() ?? "" : "";
            string? message = e.TryGetProperty("exception", out var ex) && ex.ValueKind == JsonValueKind.Object && ex.TryGetProperty("message", out var m) ? m.GetString() : null;
            string? file = e.TryGetProperty("file_path", out var f) ? f.GetString() : null;
            if (file != null && file.StartsWith("./", StringComparison.Ordinal)) file = file[2..];
            add(e.TryGetProperty("full_description", out var d) ? d.GetString() : e.GetProperty("id").GetString(),
                status switch { "passed" => "passed", "failed" => "failed", _ => "skipped" }, message, file);
        }
    }

    static void Unittest(string text, Action<string?, string, string?, string?> add)
    {
        // "test_total (calc_test.CalcTest.test_total) ... ok" (3.11+), "test_total (calc_test.CalcTest) ... ok" (older).
        foreach (var line in text.Split('\n'))
        {
            var m = Regex.Match(line.TrimEnd('\r'), @"^(?<name>\w+) \((?<where>[\w.]+)\)\s*\.\.\. (?<o>ok|FAIL|ERROR|skipped|expected failure|unexpected success)\b");
            if (!m.Success) continue;
            string where = m.Groups["where"].Value, name = m.Groups["name"].Value;
            string id = where.EndsWith("." + name, StringComparison.Ordinal) ? where : where + "." + name;
            string module = id.Contains('.') ? id[..id.LastIndexOf('.')] : id;
            if (module.Contains('.')) module = module[..module.LastIndexOf('.')];
            add(id, m.Groups["o"].Value switch { "ok" or "expected failure" => "passed", "skipped" => "skipped", _ => "failed" }, null, module.Replace('.', '/') + ".py");
        }
    }

    static void Lines(string text, string pattern, Func<string, string> outcome, Action<string?, string, string?, string?> add, bool bin = false)
    {
        var regex = new Regex(pattern);
        foreach (var line in text.Split('\n'))
        {
            var m = regex.Match(line.TrimEnd('\r'));
            if (m.Success) add((bin ? m.Groups["bin"].Value + " " : "") + m.Groups["id"].Value, outcome(m.Groups["o"].Value), null, null);
        }
    }
}
