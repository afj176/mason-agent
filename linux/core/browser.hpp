// Checking a page of the project in a real browser.
#pragma once
#include <map>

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

struct Result {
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
