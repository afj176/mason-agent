using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>docs/design/review-fixes.md §26: a damaged extension is named where the extensions are listed, and hides nothing
/// but itself. The other extensions and the MCP servers of the user stay in use, and so does an extension whose neighbour, the
/// saved list of MCP servers, is damaged.</summary>
static class DamagedExtensionChecks
{
    public static void Run(string root, Action<bool, string> check)
    {
        var home = Directory.CreateDirectory(Path.Combine(root, "extensions-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        static McpRegistration Server(string name, int port) => new(name, "http://127.0.0.1:" + port + "/mcp", ["search"]);
        static HarnessBundle Extension(string name, int port) => new(name, "1.0", new() { [name + "-review"] = "Read the change." }, [Server("tools", port)], []);
        string File_(string name) => Path.Combine(home, "harness-bundles", name + ".json");
        string Servers() { try { return string.Join(" ", CodeMcpRegistry.Active(home).Select(s => s.Name)); } catch (Exception e) { return e.GetType().Name + ": " + e.Message; } }
        string Skills() => string.Join(" ", CodeSkills.Computer(home).Select(s => s.Name));

        CodeMcpRegistry.Save(home, [Server("mine", 9000)]);
        foreach (var (name, port) in new[] { ("alpha", 9001), ("beta", 9002), ("gamma", 9003) }) CodeBundles.Save(home, Extension(name, port), true);
        check(Servers() == "mine alpha/tools beta/tools gamma/tools" && CodeBundles.Damaged(home).Length == 0, "the servers of the user and of three extensions are in use: " + Servers());

        var good = File.ReadAllText(File_("beta")); const string line = "The extension beta could not be read: beta.json.";
        foreach (var (how, text) in new[] { ("cut off", good[..(good.Length / 2)]), ("a list", "[1]"), ("without its package", "{\"Enabled\":true}"), ("without its servers", "{\"Package\":{\"Name\":\"beta\",\"Version\":\"1.0\",\"Skills\":{},\"Docs\":[]},\"Enabled\":true}") })
        {
            File.WriteAllText(File_("beta"), text);
            check(Servers() == "mine alpha/tools gamma/tools", "an extension file that is " + how + " hides only its own servers: " + Servers());
            check(Skills() == "alpha-review gamma-review", "and only its own skills: " + Skills());
            check(CodeBundles.Damaged(home) is [{ Name: "beta", Line: line }] && CodeBundles.Command("", home).Split('\n') is [var first, var second, line] && first.StartsWith("alpha 1.0") && second.StartsWith("gamma 1.0"), "it is named where the extensions are listed: " + CodeBundles.Command("", home).ReplaceLineEndings(" / "));
        }
        File.WriteAllText(File_("beta"), good + new string(' ', 1024 * 1024));
        check(Servers() == "mine alpha/tools gamma/tools" && CodeBundles.Damaged(home) is [{ Line: "The extension beta could not be read: beta.json is larger than 1 MiB." }], "one that grew too large is named with the limit: " + string.Join(" ", CodeBundles.Damaged(home).Select(d => d.Line)));
        File.WriteAllBytes(File_("beta"), new byte[64]);
        check(Servers() == "mine alpha/tools gamma/tools" && CodeBundles.Damaged(home).Length == 0, "one of only zero bytes counts as none");

        File.WriteAllText(File_("beta"), good[..20]); CodeBundles.Save(home, Extension("beta", 9002), true);
        check(Servers() == "mine alpha/tools gamma/tools beta/tools" && CodeBundles.Damaged(home).Length == 0, "installing it again puts it right: " + Servers());
        File.WriteAllText(File_("beta"), good[..20]);
        check(CodeBundles.Command("remove beta", home) == "Removed beta." && !File.Exists(File_("beta")) && CodeBundles.List(home).Length == 2, "and it can be removed");

        for (int i = CodeBundles.List(home).Length; i < 32; i++) CodeBundles.Save(home, Extension("more-" + i, 9100 + i), false);
        File.WriteAllText(File_("more-9"), "{"); string refused = ""; try { CodeBundles.Save(home, Extension("last", 9200), true); } catch (InvalidOperationException e) { refused = e.Message; }
        check(refused == "32 extensions are already installed." && Servers() == "mine alpha/tools gamma/tools", "a damaged one counts for the 32 that can be installed: " + refused);

        var list = Path.Combine(home, "mcp-servers.json"); var saved = File.ReadAllText(list); File.WriteAllText(list, saved[..^5]);
        check(Servers() == "IOException: The list of MCP servers could not be read: mcp-servers.json." && string.Join(" ", CodeMcpRegistry.Usable(home).Select(s => s.Name)) == "alpha/tools gamma/tools", "a list of MCP servers that can't be read hides only the servers in it: " + Servers());
        File.WriteAllText(list, saved); check(string.Join(" ", CodeMcpRegistry.Usable(home).Select(s => s.Name)) == "mine alpha/tools gamma/tools", "once it is right again they are all there");
    }
}
