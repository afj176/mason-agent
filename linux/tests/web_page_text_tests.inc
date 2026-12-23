// The text of a web page. The page is read once from start to end, whatever it leaves open, and none of its words are
// lost (docs/design/review-fixes.md §25).

void test_web_page_text() {
    const auto text = [](const std::string& html) { return web::html_to_text(html, "https://site.example.com/docs/index.html", nullptr); };
    // Half a megabyte of tags that never close, or of signs that mean nothing: what follows is still there.
    std::vector<std::pair<std::string, std::string>> pages;
    for (const std::string tag : {"<svg>", "<svg viewBox=\"0 0 1 1\">x", "<nav><footer>", "<h1>", "<a href=\"/x\">word ", "<!-- ", "<title>", "<script>", "<style>", "<li>", "<td>", "<p>", "</svg>", "<", "<a", "&", "&amp", "<h2><a href='/y'><svg>"}) {
        std::string html = "<p>start</p>";
        while (html.size() < 512 * 1024) html += tag;
        pages.push_back({tag, html + "><p>the end</p>"});
    }
    std::string nested = "<p>start</p>";
    for (const char* tag : {"<a href=\"/x\">word ", "</a>"}) {
        for (int count = 0; count < 25000; count++) nested += tag;
    }
    pages.push_back({"links inside links", nested + "<p>the end</p>"});
    for (const auto& [name, html] : pages) {
        const auto before = std::chrono::steady_clock::now();
        const std::string read = text(html);
        const auto took = std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now() - before).count();
        const bool right = took < 1000 && starts_with(read, "start") && ends_with(read, "the end");
        if (!right) std::cerr << "  " << name << ": " << took << " ms, " << read.size() << " characters\n";
        CHECK(right);
    }

    const std::vector<std::pair<std::string, std::string>> expected = {
        // Code is not tags: only a script's own end counts.
        {"<html><head><title>T</title><script>if (a < b) { // don't\n}</script></head><body><p>Text</p></body></html>", "Text"},
        {"<body><script>for (i=0;i<n;i++) x('<svg>');</script><p>Text</p></body>", "Text"},
        {"<style>a::after { content: '<nav>' }</style><p>Text</p>", "Text"},
        // An open element hides nothing; a closed one goes with all it holds.
        {"<p>Before</p><svg><path d=\"M0\"><p>After</p>", "Before\nAfter"},
        {"<html><head><title>T</title><body><p>Text</p>", "T\nText"},
        {"<p>Before</p><svg><svg><text>logo</text></svg><text>more</text></svg><p>After</p>", "Before\nAfter"},
        {"<p>Before</p><svg><svg viewBox=\"0 0 1 1\"/><text>logo</text></svg><p>After</p>", "Before\nAfter"},
        {"<nav>Home <nav>Deep <b>er</b></nav> <a href=\"/a\">About</a></nav><p>Text</p>", "Text"},
        {"<p>One</p><!-- two<p>Three</p>", "One\nThree"},
        // A link ends where the next one begins, and one that never ends keeps the lines after it.
        {"<a href=\"/a\">One <a href=\"/b\">Two</a> three", "[One](https://site.example.com/a) [Two](https://site.example.com/b) three"},
        {"<p><a href=\"/x\">Go</p><p>One</p><p>Two</p>", "Go\nOne\nTwo"},
        {"<a href=\"/a\"><svg><title>i</title></svg> Logo</a> and <a href=\"/b\">more</a>", "[Logo](https://site.example.com/a) and [more](https://site.example.com/b)"},
        {"<p>if a < b and c > d</p>", "if a < b and c > d"},
        {"AT&T &amp; R&D; &#8212; &lt;b&gt; &averyverylongname;", "AT&T & R&D; — <b> &averyverylongname;"},
    };
    for (const auto& [html, words] : expected) {
        const std::string read = text(html);
        if (read != words) std::cerr << "  " << html << "\n  -> " << read << "\n";
        CHECK(read == words);
    }
}
