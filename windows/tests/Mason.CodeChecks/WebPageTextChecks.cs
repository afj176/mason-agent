using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Mason.Code;

/// <summary>Reading a web page: the time grows with the page's size and nothing else, and never holds the window
/// (docs/design/review-fixes.md §25).</summary>
static class WebPageTextChecks
{
    static readonly Uri Page = new("https://site.example.com/docs/index.html");

    public static async Task Run(string root, Action<bool, string> check)
    {
        static string Text(string html) => CodeWeb.HtmlToText(html, Page, out _);
        // ── tags that never close ─────────────────────────────────────────────────────────────────────
        foreach (var tag in new[] { "<svg>", "<svg viewBox=\"0 0 1 1\">x", "<nav><footer>", "<h1>", "<h1>x</h2 ", "<a href=\"/x\">", "<a href=\"/x\">word ", "<!-- ", "<title>", "<script>", "<style>", "<li>", "<li>x", "<td>", "<p>", "</svg>", "<", "<a", "<h2><a href='/y'><svg>" })
        {
            var html = "<p>start</p>" + string.Concat(Enumerable.Repeat(tag, 65536 / tag.Length)) + "><p>the end</p>";
            var clock = Stopwatch.StartNew(); var text = Text(html); clock.Stop();
            check(clock.Elapsed < TimeSpan.FromSeconds(1) && text.StartsWith("start") && text.TrimEnd().EndsWith("the end"), $"64 KB of {tag} are read in {clock.ElapsedMilliseconds} ms, and what follows is still there");
        }
        var long2 = string.Concat(Enumerable.Repeat("<svg><nav><h2>Part</h2><a href=\"/p\">one<li>two</nav><h3>x<!-- ", 40_000));
        var whole = Stopwatch.StartNew(); var read = Text(long2); whole.Stop();
        check(whole.Elapsed < TimeSpan.FromSeconds(5) && read.Contains("x"), $"a page of {long2.Length / 1048576.0:0.0} MB full of open tags is read in {whole.ElapsedMilliseconds} ms");

        // ── what a reader gets ────────────────────────────────────────────────────────────────────────
        foreach (var (name, html, expected) in new[]
        {
            ("an open drawing hides nothing", "<p>Before</p><svg><path d=\"M0\"><p>After</p>", "Before\n\nAfter"),
            ("a closed one goes with all it holds", "<p>Before</p><svg><svg><text>logo</text></svg><text>more</text></svg><p>After</p>", "Before\n\nAfter"),
            ("a menu inside a menu goes too", "<nav>Home <nav>Deep <b>er</b></nav> About</nav><p>Text</p>", "Text"),
            ("a link that never ends keeps the lines after it", "<p><a href=\"/x\">Go</p><p>One</p><p>Two</p>", "Go\n\nOne\n\nTwo"),
            ("a link ends where the next one begins", "<a href=\"/a\">One <a href=\"/b\">Two</a> three", "[One](https://site.example.com/a) [Two](https://site.example.com/b) three"),
            ("a heading inside a link is the link's words", "<a href=\"/a\"><h3>Title</h3><p>and more</p></a>", "[Title and more](https://site.example.com/a)"),
            ("a link inside a heading stays a link", "<h2>See <a href=\"/a\">this</a></h2><p>x</p>", "## See [this](https://site.example.com/a)\n\nx"),
            ("a heading without words leaves nothing", "<h2><img src=\"a.png\"></h2><p>x</p>", "x"),
            ("a smaller sign in the text is text", "<p>if a < b and c > d</p>", "if a < b and c > d"),
            ("code inside a script is not a tag", "<script>if (a < b) x('<svg><nav>');</script><p>x</p>", "x"),
            ("written-out tags stay as they were written", "<p>&lt;svg&gt; draws &amp;lt;</p>", "<svg> draws &lt;"),
            ("a comment goes, also one that holds tags", "a<!-- <svg> <nav> -->b", "a b"),
        })
        {
            var text = Text(html);
            check(text == expected, $"{name}: {text.Replace("\n", "\\n")}");
        }

        // ── the window ────────────────────────────────────────────────────────────────────────────────
        var big = "<h1>Long</h1>" + string.Concat(Enumerable.Range(0, 60_000).Select(i => $"<li><a href=\"/{i}\">item {i}</a>"));
        Text(big); var alone = Stopwatch.StartNew(); Text(big); alone.Stop();
        var web = new CodeWeb((_, _) => Task.FromResult(true), async (_, _) =>
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(big)) { Headers = { ContentType = new MediaTypeHeaderValue("text/html") } } };
        }, (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Parse("93.184.216.34")]));
        await web.Fetch(Page.AbsoluteUri, 0, default);
        var (held, page) = WindowThread.Run(() => web.Fetch(Page.AbsoluteUri, 0, default));
        check(page.Contains("# Long") && held < alone.Elapsed / 2, $"reading a page that takes {alone.ElapsedMilliseconds} ms holds the window for {held.TotalMilliseconds:0} ms at most");
    }
}
