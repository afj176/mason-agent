// Checking a page of the project in a real browser.
#pragma once
#include <map>
#include <tuple>

#include "workspace.hpp"

namespace mason {

/// Loads a project page, optionally clicks, fills and looks for text, and reports what the page shows and any script
/// errors. It drives an installed Chromium-family browser headless, with no profile and no network beyond this
/// computer, against a small server that serves only the project.
namespace browser {

struct Step {
    std::string action;
    bool ok = false;
    std::string detail;
};

/// What a capture step took from the page (docs/design/design-tools.md §3): the element's HTML with its computed
/// styles inlined, pointing its pictures at assets/NAME, and those pictures as data: addresses.
struct Capture {
    std::string selector, html;
    int elements = 0;
    std::vector<std::pair<std::string, std::string>> pictures;  ///< name, data: address
};

struct Result {
    std::vector<Capture> captures;
    std::string title, text;
    std::vector<std::string> errors;
    std::vector<Step> steps;
    /// What can be clicked or filled, each as "selector | kind | label".
    std::vector<std::string> controls;
    /// The page's console messages other than errors ("log: …", "warn: …"), at most 40.
    std::vector<std::string> console;
    /// True when every step did what it was asked and the page raised no script error.
    bool passed() const;
};

struct Reply {
    int status = 404;
    std::string content_type, body;
};

/// A page with the error recorder added at the top, after the doctype when there is one.
std::string with_recorder(const std::string& html);

/// The program of an installed Chromium-family browser, or empty. `MASON_BROWSER` names one explicitly.
std::string find();
/// What the page server answers for a request target. Only project files and the harness are served.
Reply respond(const std::string& target, const Workspace& workspace);
/// Loads `page` (a project-relative path to an HTML file) and carries out `steps`, a JSON array of objects such as
/// {"action": "click", "text": "Add"} or {"action": "fill", "selector": "#name", "value": "Ada"}; also scroll, press (a key),
/// hover and screenshot (a picture of the page after the steps, docs/design/computer-use.md §6).
/// `screenshot`, when given, is where a picture of the page is written after the steps.
Result run(const Workspace& workspace, const std::string& page, const json& steps = json::array(), const CancelToken& cancel = nullptr, const fs::path& screenshot = {});
/// The result as the model reads it.
std::string report(const Result& result, const std::string& page);
/// Whether the steps ask for a picture of the page.
bool wants_screenshot(const json& steps);
/// browse_page's steps as the page runner reads them (docs/design/harness-like-codex-claude.md §3): type is fill (its
/// text is the value when it names its element by selector), and load, look and console are dropped, since every check
/// loads the page and reports what it shows and its console. check_page's own steps pass through as they are.
json offered_steps(const json& steps);

/// What rendering a design frame found (docs/design/design-tools.md §9.2).
struct Render {
    std::vector<std::string> console;   ///< script errors, then other console lines
    std::vector<std::string> overflow;  ///< "{selector} is {N}px wider than the frame"
    std::vector<std::string> requests;  ///< addresses the frame asked for beyond its own origin and this computer
    /// What it shows: "Page background …" (or, for a region, the element with its size and place), then the visible
    /// parts inside, aria-hidden decoration marked "(decoration)" (docs/design/run-fixes.md §5).
    std::vector<std::string> shows;
    bool region_missing = false;
    int document_height = 0;
    /// With render_page: every element you can see, {selector, text, x, y, width, height, color, background, font}.
    json elements = json::array();
};
/// The same as render with the page's elements, for Compare and Draw (docs/design/design-live.md §2, §7). `page` is a
/// project path, or an address on this computer (http://127.0.0.1:5173/index.html) that is fetched through the page
/// server so the harness can read it as its own origin.
Render render_page(const Workspace& workspace, const std::string& page, int width, int height, const fs::path& picture, const CancelToken& cancel = nullptr);
/// Renders `page` (a project-relative HTML or SVG file) at width × height in a fresh headless browser and reports what
/// it found. With `picture`, a PNG is written there too: the whole frame, or only `region` (a CSS selector), at
/// `scale` (1 or 2).
Render render(const Workspace& workspace, const std::string& page, int width, int height, const std::string& region, const fs::path& picture, int scale = 1, const CancelToken& cancel = nullptr, bool full_page = false);
/// Prints pages into one PDF, each page its frame's size: {path, width, height}.
void print_pdf(const Workspace& workspace, const std::vector<std::tuple<std::string, int, int>>& pages, const fs::path& pdf, const CancelToken& cancel = nullptr);
/// Saves a capture's pictures under the project's design/assets/ and says so: "Captured #hero: 12 elements, 2 pictures
/// saved to design/assets/". The HTML already points at them.
std::string save_capture(const Workspace& workspace, const Capture& capture);

/// Serves the project's files on 127.0.0.1 for as long as it is kept, for the Website tab.
class PageServer {
public:
    explicit PageServer(const Workspace& workspace);
    ~PageServer();
    int port() const;
    /// The address of a project page, given its path relative to the project.
    std::string address_of(const std::string& page) const;

private:
    struct Impl;
    std::unique_ptr<Impl> impl_;
};

}  // namespace browser
}  // namespace mason
