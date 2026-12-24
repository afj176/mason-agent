import XCTest
@testable import MasonCore

/// Reading a web page: the time grows with the page's size and nothing else, and the page's words stay readable
/// (docs/design/review-fixes.md §25).
final class WebPageTextTests: XCTestCase {
    private let page = URL(string: "https://site.example.com/docs/index.html")

    private func text(_ html: String) -> String { HTMLText.convert(html, base: page).text }
    private func seconds(_ work: () -> Void) -> Double {
        let start = Date()
        work()
        return Date().timeIntervalSince(start)
    }

    func testTagsThatNeverCloseTakeNoLonger() {
        let tags = ["<svg>", "<svg viewBox=\"0 0 1 1\">x", "<nav><footer>", "<h1>", "<h1>x</h2 ", "<a href=\"/x\">", "<a href=\"/x\">word ", "<!-- ", "<title>", "<script>", "<style>",
                    "<li>", "<li>x", "<td>", "<p>", "</svg>", "<", "<a", "<h2><a href='/y'><svg>"]
        for tag in tags {
            let html = "<p>start</p>" + String(repeating: tag, count: 65_536 / tag.count) + "><p>the end</p>"
            var read = ""
            let took = seconds { read = text(html) }
            XCTAssertLessThan(took, 2, "64 KB of \(tag)")
            XCTAssertTrue(read.hasPrefix("start") && read.hasSuffix("the end"), "what stands around 64 KB of \(tag) is still there: \(read.prefix(60)) … \(read.suffix(60))")
        }
    }

    func testAWholePageOfOpenTagsIsReadAtOnce() {
        let html = String(repeating: "<svg><nav><h2>Part</h2><a href=\"/p\">one<li>two</nav><h3>x<!-- ", count: 30_000)
        var read = ""
        let took = seconds { read = text(html) }
        XCTAssertLessThan(took, 15, "\(html.count) characters")
        XCTAssertTrue(read.contains("x"))
    }

    func testWhatAReaderGets() {
        let pages: [(name: String, html: String, expected: String)] = [
            ("an open drawing hides nothing", "<p>Before</p><svg><path d=\"M0\"><p>After</p>", "Before\n\nAfter"),
            ("a closed one goes with all it holds", "<p>Before</p><svg><svg><text>logo</text></svg><text>more</text></svg><p>After</p>", "Before\n\nAfter"),
            ("a menu of links goes", "<p>Top</p><nav><a href=\"/a\">One</a> <a href=\"/b\">Two</a></nav><p>Text</p>", "Top\n\nText"),
            ("a menu inside a menu goes too", "<nav>Home <nav>Deep <b>er</b></nav> About</nav><p>Text</p>", "Text"),
            ("a link that never ends keeps the lines after it", "<p><a href=\"/x\">Go</p><p>One</p><p>Two</p>", "Go\n\nOne\n\nTwo"),
            ("a link ends where the next one begins", "<a href=\"/a\">One <a href=\"/b\">Two</a> three", "[One](https://site.example.com/a) [Two](https://site.example.com/b) three"),
            ("a heading inside a link is the link's words", "<a href=\"/a\"><h3>Title</h3><p>and more</p></a>", "[Title and more](https://site.example.com/a)"),
            ("a link inside a heading stays a link", "<h2>See <a href=\"/a\">this</a></h2><p>x</p>", "## See [this](https://site.example.com/a)\n\nx"),
            ("a drawing in a link that is still open hides nothing", "<a href=\"/a\"><svg>One</a><p>Two</p></svg>", "[One](https://site.example.com/a)\nTwo"),
            ("a heading without words leaves nothing", "<h2><img src=\"a.png\"></h2><p>x</p>", "x"),
            ("a smaller sign in the text is text", "<p>if a < b and c > d</p>", "if a < b and c > d"),
            ("code inside a script is not a tag", "<script>if (a < b) x('<svg><nav>');</script><p>x</p>", "x"),
            ("written-out tags stay as they were written", "<p>&lt;svg&gt; draws &amp;lt;</p>", "<svg> draws &lt;"),
            ("a comment goes, also one that holds tags", "a<!-- <svg> <nav> -->b", "ab"),
            ("the space around a link stays outside it", "<p>See<a href=\"/a\"> this </a>and<a href=\"/b\">that</a>.</p>", "See [this](https://site.example.com/a) and[that](https://site.example.com/b)."),
            ("two links never touch", "<a href=\"/a\">One</a><a href=\"/b\">Two</a>", "[One](https://site.example.com/a) [Two](https://site.example.com/b)"),
            ("a paragraph inside a list item stands beside its mark", "<ul><li><p>One</p></li><li><p>Two</p></li><li></li></ul><p>End</p>", "- One\n- Two\n\nEnd"),
            ("a sample of code keeps its lines", "<p>Run\nthis:</p><pre><code>let a = 1\nprint(a)</code></pre><p>Then\nread.</p>", "Run this:\n\nlet a = 1\nprint(a)\n\nThen read."),
            ("an address without quotes is read", "<a href=/a>One</a>", "[One](https://site.example.com/a)"),
            ("a link into the page is words", "<p>Back to <a href=\"#top\">the top</a>.</p>", "Back to the top."),
        ]
        for page in pages { XCTAssertEqual(text(page.html), page.expected, page.name) }
    }

    func testTheTitleIsNotPartOfTheText() {
        for html in ["<html><head><title>Mason &amp; <b>Co</b></title><style>p { }</style></head><body><p>x</p></body></html>",
                     "<!-- <title>Old</title> --><title lang=en>Mason &amp; <b>Co</b></title><p>x</p>"] {
            let read = HTMLText.convert(html, base: page)
            XCTAssertEqual(read.title, "Mason & Co")
            XCTAssertEqual(read.text, "x")
        }
        XCTAssertEqual(HTMLText.convert("<titles>no</titles><p>x</p>", base: page).title, "")
    }

    /// The page is read away from the main actor, which draws the window.
    @MainActor
    func testReadingAPageDoesNotHoldTheWindow() async throws {
        let html = "<h1>Long</h1>" + (0..<20_000).map { "<li><a href=\"/\($0)\">item \($0)</a>" }.joined()
        let alone = seconds { _ = text(html) }
        let web = FakeWeb()
        web.page("https://site.example.com/long", html)
        let reader = WebReader(ask: { _ in true }, transport: web, resolve: { _ in [[93, 184, 216, 34]] })
        let watch = Watch()
        let ticks = Task { @MainActor in
            var last = Date()
            while !watch.over {
                try await Task.sleep(nanoseconds: 1_000_000)
                watch.held = max(watch.held, Date().timeIntervalSince(last)); last = Date()
            }
        }
        let read = try await reader.fetch("https://site.example.com/long")
        watch.over = true
        try await ticks.value
        XCTAssertTrue(read.contains("# Long") && read.contains("[item 7](https://site.example.com/7)"), String(read.prefix(300)))
        XCTAssertLessThan(watch.held, max(0.1, alone / 2), "reading takes \(alone) s")
    }
}

@MainActor private final class Watch { var held = 0.0, over = false }
