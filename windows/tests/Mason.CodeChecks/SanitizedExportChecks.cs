using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Mason.Code;

/// <summary>A sanitized export keeps its promise (docs/design/review-fixes.md §12): shared/tests/sanitized-export.json says
/// what must be gone and what must stay, the same on every platform.</summary>
static class SanitizedExportChecks
{
    const string Value = "q7Rt2Vx9Lm4Zp8Kd1Wn6";
    /// <summary>Put together here so that nobody's scanner takes it for a real one.</summary>
    static readonly string WebToken = string.Join('.', "eyJhbGciOiJIUzI1NiJ9", "eyJzdWIiOiIxMjM0NTY3ODkwIn0", "dozjgNryP4J3jVmNHl0w5N_XgL0n3I9PlFUP0THsR8U");

    static string Shared()
    {
        string? root = AppContext.BaseDirectory;
        while (root != null && !File.Exists(Path.Combine(root, "shared", "tests", "sanitized-export.json"))) root = Path.GetDirectoryName(root);
        return Path.Combine(root ?? throw new FileNotFoundException("shared/tests/sanitized-export.json"), "shared", "tests", "sanitized-export.json");
    }

    public static void Run(string root, Action<bool, string> check)
    {
        Words(check);
        Texts(check);
        Copies(root, check);
        Speed(check);
    }

    /// <summary>The word counts before and after a name, and a name with spaces stays whole: with a part of it lost, the whole
    /// session could be saved where a sanitized copy was asked for.</summary>
    static void Words(Action<bool, string> check)
    {
        (string Typed, string Name, bool Sanitized)[] lines =
        [
            ("session.json", "session.json", false), ("session.json sanitized", "session.json", true), ("My chat of today.json", "My chat of today.json", false),
            ("  ~/My chat.json   Sanitized ", "~/My chat.json", true), ("sanitized My chat.json", "My chat.json", true), ("\"C:\\My notes\\a b.json\" sanitized", "C:\\My notes\\a b.json", true),
            ("my sanitized chat.json", "my sanitized chat.json", false), ("sanitized.json", "sanitized.json", false), ("sanitized", "", true), ("", "", false),
        ];
        var wrong = lines.Where(l => CodeSessionTransfer.ExportWords(l.Typed) != (l.Name, l.Sanitized)).Select(l => l.Typed).ToArray();
        check(wrong.Length == 0, "/export takes the file's name and the word \"sanitized\" apart" + (wrong.Length == 0 ? "" : ": " + string.Join(" / ", wrong)));
    }

    static void Texts(Action<bool, string> check)
    {
        using var cases = JsonDocument.Parse(File.ReadAllText(Shared()));
        foreach (var item in cases.RootElement.GetProperty("cases").EnumerateArray())
        {
            var text = item.GetProperty("text").GetString()!;
            string[] hides = [.. item.GetProperty("hides").EnumerateArray().Select(v => v.GetString()!)], keeps = [.. item.GetProperty("keeps").EnumerateArray().Select(v => v.GetString()!)];
            // As it is, as the text of a message, and as a command's output inside a tool result, which is JSON inside JSON.
            string[] exports = [CodeSecrets.Hide(text), Exported(new CodeMessage("user", text)), Exported(new CodeMessage("user", CodeProtocol.ToolReceipt("run_command", Guid.NewGuid(), "Completed", "exit 0\n" + text)))];
            // Kept text may stand in the file as it is, or quoted once or more.
            bool Holds(string made, string kept)
            {
                for (int depth = 0; depth < 4; depth++, kept = JsonEncodedText.Encode(kept, System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString()) if (made.Contains(kept)) return true;
                return false;
            }
            check(exports.All(made => hides.All(h => !made.Contains(h)) && keeps.All(k => Holds(made, k))),
                "A sanitized export handles " + text.ReplaceLineEndings(" "));
        }

        void Hidden(string text, string expected) { var made = CodeSecrets.Hide(text); check(made == expected, "Hides only the value in " + text.ReplaceLineEndings("⏎") + (made == expected ? "" : " · got " + made)); }
        void Kept(string text) => Hidden(text, text);
        const string H = CodeSecrets.Hidden;
        foreach (var group in cases.RootElement.GetProperty("exact").EnumerateObject())
            foreach (var item in group.Value.EnumerateArray()) Hidden(item[0].GetString()!, item[item.GetArrayLength() - 1].GetString()!);
        // Written twice and three times over: a result inside a message inside a file.
        var once = JsonSerializer.Serialize(new { log = "{\"password\": \"" + Value + "\", \"user\": \"ana\"}" });
        var relaxed = new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var twice = JsonSerializer.Serialize(new { result = JsonSerializer.Serialize(new { log = "{\"password\": \"" + Value + "\", \"user\": \"ana\"}" }, relaxed) }, relaxed);
        check(!CodeSecrets.Hide(once).Contains(Value) && CodeSecrets.Hide(once).Contains("ana") && JsonDocument.Parse(CodeSecrets.Hide(once)).RootElement.GetProperty("log").GetString() == "{\"password\": \"" + H + "\", \"user\": \"ana\"}", "A password in JSON inside JSON is hidden and the JSON stays whole");
        check(!CodeSecrets.Hide(twice).Contains(Value) && JsonDocument.Parse(JsonDocument.Parse(CodeSecrets.Hide(twice)).RootElement.GetProperty("result").GetString()!).RootElement.GetProperty("log").GetString()!.Contains("ana"), "A password in JSON two levels down is hidden and the JSON stays whole");
        Hidden("{\"password\":\"ends in a backslash\\\\\",\"user\":\"ana\"}", "{\"password\":\"" + H + "\",\"user\":\"ana\"}");
        Hidden("{\"password\":\"has a \\\" in it\",\"user\":\"ana\"}", "{\"password\":\"" + H + "\",\"user\":\"ana\"}");
        Hidden("{\"token\": 12345678, \"next\": 1}", "{\"token\": \"" + H + "\", \"next\": 1}");
        Hidden("db.password=q7R x9L\nport=5432", "db.password=" + H + " x9L\nport=5432");
        Hidden("password: correct horse battery\nuser: ana", "password: " + H + "\nuser: ana");
        Hidden("  - password = correct horse battery  \n", "  - password = " + H + "  \n");
        Hidden("DB_PASSWORD=\nDB_HOST=localhost", "DB_PASSWORD=\nDB_HOST=localhost");
        Hidden("Server=localhost;User Id=ana;Password=" + Value + ";Database=shop", "Server=localhost;User Id=ana;Password=" + H + ";Database=shop");
        Hidden("https://api.example.com/v1?api_key=" + Value + "&page=2", "https://api.example.com/v1?api_key=" + H + "&page=2");
        Hidden("curl -H 'Authorization: Basic YW5hOnNlY3JldA==' -H \"X-Auth-Token: " + Value + "\" https://example.com/v1", "curl -H 'Authorization: " + H + "' -H \"X-Auth-Token: " + H + "\" https://example.com/v1");
        Hidden("curl -H 'Cookie: session=" + Value + "; theme=dark' https://example.com", "curl -H 'Cookie: " + H + "' https://example.com");
        Hidden("curl -u ana:hunter2 https://example.com", "curl -u ana:" + H + " https://example.com");
        Hidden("> Authorization: Bearer " + Value + "\n> Host: example.com", "> Authorization: " + H + "\n> Host: example.com");
        Hidden("headers.set(\"x-api-key\", \"" + Value + "\");", "headers.set(\"x-api-key\", \"" + H + "\");");
        Hidden("os.environ[\"API_KEY\"] = '" + Value + "'", "os.environ[\"API_KEY\"] = '" + H + "'");
        Hidden("deploy --token " + Value + " --region eu", "deploy --token " + H + " --region eu");
        Hidden("[\"--password\", \"" + Value + "\", \"--user\", \"ana\"]", "[\"--password\", \"" + H + "\", \"--user\", \"ana\"]");
        Hidden("<password>" + Value + "</password>", "<password>" + H + "</password>");
        Hidden("token = b'" + Value + "'", "token = b'" + H + "'");
        Hidden("fetch(u, {headers: {A: `Bearer " + Value + "`}})", "fetch(u, {headers: {A: `Bearer " + H + "`}})");
        Hidden("STRIPE_KEY=rk_live_" + Value, "STRIPE_KEY=" + H);
        Hidden("sk-abcdefghijklmnopqrstu and hf_abcdefghijklmnopqrstuv", H + " and " + H);
        Hidden("-----BEGIN RSA PRIVATE KEY-----\nMIIEow+/=\nabc\n-----END RSA PRIVATE KEY-----\nnext", "-----BEGIN RSA PRIVATE KEY-----" + H + "-----END RSA PRIVATE KEY-----\nnext");
        Hidden("key: \"-----BEGIN PRIVATE KEY-----\\nMIIEow\\nab", "key: \"-----BEGIN PRIVATE KEY-----" + H);
        Hidden("mysql://root:pa$s@db:3306/shop https://example.com:8443/a@b", "mysql://root:" + H + "@db:3306/shop https://example.com:8443/a@b");
        // Only spaces between the name and the value.
        Hidden("setx API_TOKEN \"" + Value + "\" /M", "setx API_TOKEN \"" + H + "\" /M");
        Hidden("aws configure set aws_secret_access_key wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY --profile ana", "aws configure set aws_secret_access_key " + H + " --profile ana");
        Hidden("setx DB_PASS hunter2-Zebra91&& run", "setx DB_PASS " + H + "&& run");
        Hidden("the token 3f786850e387550fdab836ed7e6dc881de23001b.", "the token " + H + ".");
        // A web token and a Google key inside other text; the parts keep no secret from their neighbours.
        Hidden("?jwt=" + WebToken + "&page=2", "?jwt=" + H + "&page=2");
        Hidden("[AI" + "zaSyA1234567890abcdefghijklmnopqrstuv]", "[" + H + "]");
        // YAML blocks: with a tag, a comment and marks of their own, as a diff shows them, at the end, and inside JSON.
        Hidden("a:\n  secret: !!binary |2-  # the old one\n      one two\n\n     three\n  next: 1", "a:\n  secret: !!binary |2-  # the old one\n      " + H + "\n  next: 1");
        Hidden("   password: >\n-    old one\n+    new one\n   user: ana", "   password: >\n-    " + H + "\n   user: ana");
        Hidden("password: |\r\n  one\r\n  two\r\nuser: ana\r\n", "password: |\r\n  " + H + "\r\nuser: ana\r\n");
        Hidden("password: |\n  one\n  two", "password: |\n  " + H);
        Hidden("{\"log\":\"password: |\\n  one \\\"two\\\"\\n  three\",\"user\":\"ana\"}", "{\"log\":\"password: |\\n  " + H + "\",\"user\":\"ana\"}");
        Hidden("{\"log\":\"{\\\"yaml\\\":\\\"  token: |\\\\n    one\\\\n  name: ana\\\"}\"}", "{\"log\":\"{\\\"yaml\\\":\\\"  token: |\\\\n    " + H + "\\\\n  name: ana\\\"}\"}");
        Hidden("key: |\n  " + Value + "\nname: ana", "key: |\n  " + H + "\nname: ana");
        Hidden("password = \"\"\"\none \"two\"\nthree\"\"\"\nuser = \"ana\"", "password = \"\"\"" + H + "\"\"\"\nuser = \"ana\"");
        Kept("key: |\n  some words of a text\nname: ana");
        Kept("password: |\nuser: ana");
        Kept("secret: |\n\n");
        Kept("The token count was 512 and the password policy changed in May2026.");
        Kept("the secret src/Auth/Login2 folder");
        Kept("eyJhbGciOiJIUzI1NiJ9 alone, eyJhbGciOiJIUzI1NiJ9.txt and AIzaShort");
        Kept("git clone ssh://git@github.com/ana/shop.git");
        Kept("task-management-application-overview.md and risk-assessment-for-the-project");
        Kept("PWD=/home/ana/shop");
        Kept("12 tests pass: 12, fail: 0");
        Kept("Password::from(value) and secret://vault");
        Kept("{\"password\": null, \"required\": [\"username\", \"password\", \"email\"]}");
        Kept("{\"token\": {\"type\": \"string\"}, \"key\": \"Section2-Heading-Main\", \"author\": \"Ana\"}");
        Kept("docker run -u 1000:1000 image");
        Kept("-----BEGIN CERTIFICATE-----\nMIIB\n-----END CERTIFICATE-----");
        Kept("Use --token to sign in. It is a token.");
    }

    static string Exported(params CodeMessage[] messages) => CodeSessionTransfer.Export(new CodeSession { Workspace = @"D:\projects\shop", Messages = [.. messages] }, sanitize: true);

    static void Copies(string root, Action<bool, string> check)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(root, "sanitized export", "Müller shop")).FullName;
        const string secretLine = "    return cart.total * 1.19  # the whole file";
        var file = string.Join("\n", Enumerable.Range(1, 40).Select(i => i == 20 ? secretLine : "line " + i)) + "\n";
        string Json(object value) => JsonSerializer.Serialize(value);
        string Call(string name, object arguments) => Json(new { version = 1, message = "Working on it.", tool = new { name, arguments } });
        var numbered = "Edited src/cart.py.\n" + string.Join("\n", file.TrimEnd('\n').Split('\n').Select((line, i) => i + 1 + "\t" + line)) + "\nTypes: no problems.";
        var patch = "*** Begin Patch\n*** Update File: src/cart.py\n@@\n-old\n+" + secretLine + "\n*** End Patch";
        var session = new CodeSession
        {
            Workspace = workspace, ListedUnder = workspace + " original", Title = "Fix " + workspace, State = "Completed", SuggestedNote = "Kept in " + workspace,
            Messages =
            [
                new("system", "Rules for " + workspace),
                new("user", Json(new { request = "Fix @src/cart.py in " + workspace.Replace('\\', '/'), references = new[] { new { Path = "src/cart.py", Content = file, Sha256 = "ab", instructions = "" } } }) + "\n[Images: shot.png]") { Images = ["data:image/png;base64,AAAA"] },
                new("assistant", Call("write_file", new { path = "src/cart.py", content = file })) { ReasoningContent = "The token is token=" + Value },
                new("user", CodeProtocol.ToolReceipt("write_file", Guid.NewGuid(), "Completed", numbered)),
                new("assistant", Call("edit_file", new { path = "src/cart.py", edits = new[] { new { old_text = "a\nb", new_text = secretLine } } })),
                new("assistant", Call("apply_patch", new { input = patch })),
                new("user", CodeProtocol.ToolReceipt("open_file", Guid.NewGuid(), "Completed", Json(new { Path = "src/cart.py", Content = file, Sha256 = "ab" }))),
                new("assistant", Json(new { version = 1, message = "I will write it.\n<tool_call>\n{\"name\": \"write_file\", \"arguments\": {\"path\": \"a\", \"content\": \"" + secretLine + "\"" })),
                new("assistant", Call("run_command", new { command = "curl -H \"x-api-key: " + Value + "\" https://example.com", directory = workspace })),
                new("assistant", Call("set_variables", new { variables = new object[] { new { name = "DB_PASS2", value = "hunter2" }, new { value = "hunter2", key = "API_KEY" }, new { key = "auth", secret_value = "hunter2" }, new { name = "HOST", value = "web01" } }, tokens = new[] { Value }, key = Value })),
            ],
            Activities =
            [
                new() { Tool = "write_file", State = "Completed", Arguments = Json(new { path = "src/cart.py", content = file }), Result = numbered },
                new() { Tool = "write_file", State = "Failed", Arguments = "{\"path\":\"src/cart.py\",\"content\":\"" + secretLine, Result = "The arguments were not JSON." },
                new() { Tool = "list_files", State = "Completed", Arguments = "{\"path\":\".\"}", Result = Json(new { root = workspace, files = new[] { "src/cart.py" } }) },
            ],
            Turns = [new() { Text = "Fix it", MessageIndex = 1, Edits = [new("src/cart.py", file, false, "ab")], Steering = ["the password is password=" + Value] }],
            Changes = [new() { Path = "src/cart.py", Before = file, After = file + "more\n", AfterHash = "ab" }, new() { Path = "gone.py", Before = file, AfterMissing = true }],
            Checkpoints = [new() { Summary = secretLine }],
            Helpers = [new() { Task = secretLine }],
            PendingInput = [new(Guid.NewGuid(), secretLine, false)],
        };
        var made = CodeSessionTransfer.Export(session, sanitize: true);
        check(!made.Contains("cart.total"), "A sanitized export holds none of a changed file's text: arguments, results, references, changes and undo history");
        check(!made.Contains(Value) && !made.Contains("AAAA") && made.Contains(CodeSanitizedCopy.PictureLeftOut), "A sanitized export holds no key and no picture");
        check(!made.Contains("Müller", StringComparison.OrdinalIgnoreCase) && !made.Contains("sanitized export"), "The project's folder is gone in every spelling: either slash, doubled in JSON, and with letters written as codes");
        using var parsed = JsonDocument.Parse(made);
        var copy = parsed.RootElement.GetProperty("Session");
        var change = copy.GetProperty("Changes")[0];
        check(change.GetProperty("Path").GetString() == "src/cart.py" && change.GetProperty("Before").GetString() == "[40 lines left out]" && change.GetProperty("After").GetString() == "[41 lines left out]", "A change keeps its path and how many lines there were");
        string Message(int i) => copy.GetProperty("Messages")[i].GetProperty("Content").GetString()!;
        check(Message(2).Contains("\"path\":\"src/cart.py\"") && Message(2).Contains("\"content\":\"[40 lines left out]\"") && Message(2).Contains("Working on it."), "A call that writes a file keeps its path, its line count and what the model said");
        check(Message(3).Contains("Edited src/cart.py.\\n[40 lines left out]\\nTypes: no problems."), "A result keeps its own words around the lines it showed");
        check(Message(5).Contains("*** Update File: src/cart.py\\n[3 lines left out]\\n*** End Patch"), "A patch keeps the lines that name its files");
        check(Message(7).Contains("I will write it.\\n[2 lines left out]"), "A call written as text keeps the words before it");
        check(Message(1).Contains("Fix @src/cart.py in <workspace>") && CodeProtocol.IsRequest(Message(1)), "A request keeps its words and its form");
        check(Message(9).Contains("{\"variables\":[{\"name\":\"DB_PASS2\",\"value\":\"<redacted>\"},{\"value\":\"<redacted>\",\"key\":\"API_KEY\"},{\"key\":\"auth\",\"secret_value\":\"<redacted>\"},{\"name\":\"HOST\",\"value\":\"web01\"}],\"tokens\":[\"<redacted>\"],\"key\":\"<redacted>\"}"), "A call hides the value whose name another field says, and the keys in a list");

        using var store = new CodeStore(Path.Combine(root, "sanitized export", "store"), Path.Combine(root, "sanitized export", "settings"));
        var imported = CodeSessionTransfer.Import(store, made, workspace);
        check(imported.Messages.Count == session.Messages.Count && imported.Turns.Single().MessageIndex == 1 && imported.Activities.Count == 3, "A sanitized copy imports with its messages, requests and steps");
        check(CodeSessionTransfer.Export(session, sanitize: false).Contains("cart.total"), "An export that is not sanitized holds the whole conversation");
    }

    static void Speed(Action<bool, string> check)
    {
        // 20 MB of what commands print, with the hardest texts for a search that tries again from every character.
        var noise = new StringBuilder();
        for (int i = 0; noise.Length < 400_000; i++) noise.Append(i % 3 == 0 ? "PATH=/usr/bin key: value " : i % 3 == 1 ? "{\"password\": \"" + Value + "\", \"n\": 1}\n" : "-----BEGIN PRIVATE KEY-----\n");
        string[] hard = [noise.ToString(), "password=\"" + new string('\\', 400_000), string.Concat(Enumerable.Repeat("token=\"\\\"", 50_000)), new string('a', 400_000) + "=", string.Concat(Enumerable.Repeat("://a:", 80_000)), string.Concat(Enumerable.Repeat("password=a;", 40_000)), string.Concat(Enumerable.Repeat("key=pwd=/", 50_000)),
            string.Concat(Enumerable.Repeat("eyJ-", 100_000)), string.Concat(Enumerable.Repeat("eyJa.", 80_000)), string.Concat(Enumerable.Repeat("password: |\n\n", 30_000)), string.Concat(Enumerable.Repeat("password: | #", 30_000)),
            "password: |\\n  " + new string('\\', 400_000), string.Concat(Enumerable.Repeat("password = \"\"\"", 25_000)), string.Concat(Enumerable.Repeat("token Ab3", 40_000)),
            string.Concat(Enumerable.Range(0, 1_500).Select(n => new string(' ', n) + "key: |\n")),
            // Names that wait for a value further on: in another field, in a list, below, in an element, after an option.
            .. new[] { "name: token value: ", "value: a ", "tokens: [\"a\", ", "tokens:\n- a\n", "`tokens:[a`,", "token:\n - ", "<a:password x>", "<a name=token ", "token || ", "**token:** ", "| token ", "mysql -p ", "curl -u'a ", "password=-----BEGIN PRIVATE KEY-----" }
                .Select(part => string.Concat(Enumerable.Repeat(part, 400_000 / part.Length)))];
        var session = new CodeSession { Workspace = @"D:\projects\shop" };
        for (int size = 0, i = 0; size < 20_000_000; size += hard[i++ % hard.Length].Length) session.Messages.Add(new("user", CodeProtocol.ToolReceipt("run_command", Guid.NewGuid(), "Completed", hard[i % hard.Length])));
        var watch = Stopwatch.StartNew();
        var made = CodeSessionTransfer.Export(session, sanitize: true);
        check(!made.Contains(Value) && watch.Elapsed < TimeSpan.FromSeconds(12), "A 20 MB session exports in a few seconds" + (watch.Elapsed.TotalSeconds > 5 ? " (took " + watch.Elapsed.TotalSeconds.ToString("0.0") + " s)" : ""));
        Console.WriteLine("  sanitized 20 MB in " + watch.Elapsed.TotalSeconds.ToString("0.0") + " s");
    }
}
