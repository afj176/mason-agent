#include "instructions.hpp"
#include "design.hpp"
#include "git_state.hpp"
#include "rx.hpp"
#include "trust.hpp"
#include <algorithm>


namespace mason::instructions {

namespace {

std::string clip(const std::string& text, size_t limit, const std::string& name) {
    if (text.size() <= limit) return text;
    return utf8_prefix(text, limit) + "\n[" + name + " was clipped: it is longer than " + std::to_string(limit / 1024) + " KB.]";
}

std::string read_text(const fs::path& file) {
    std::error_code failure;
    if (!fs::is_regular_file(file, failure)) return "";
    try {
        std::string text = read_file(file);
        if (text.size() > 4 * kFileLimit) text.resize(4 * kFileLimit);
        return is_valid_utf8(text) ? text : "";
    } catch (const std::exception&) {
        return "";
    }
}

/// The folders from `top` down to `bottom` (both included), when bottom is inside top.
std::vector<fs::path> chain(const fs::path& top, const fs::path& bottom) {
    std::vector<fs::path> folders;
    fs::path at = bottom;
    while (true) {
        folders.insert(folders.begin(), at);
        if (at == top || !at.has_parent_path() || at.parent_path() == at) break;
        at = at.parent_path();
    }
    if (folders.front() != top) return {bottom};
    return folders;
}

/// The repository root above a project: the nearest folder with .git, or the project itself.
fs::path repository_root(const fs::path& project) {
    for (fs::path at = project; !at.empty(); at = at.parent_path()) {
        if (git_state::is_repository(at.string())) return at;
        if (at.parent_path() == at) break;
    }
    return project;
}

/// One file's text with its @path imports (one level) put in, clipped to kFileLimit. A line whose file is not read
/// stays as written, with the reason after it.
std::string read_with_imports(const fs::path& file, Imports& imports, bool personal) {
    const std::string real = imports.open(file, personal), text = real.empty() ? "" : read_text(real);
    if (text.empty()) return "";
    // "@path" at the start of a line or after a space, outside code fences: the file is put in its place (one level).
    static const rx::regex import(R"((^|\s)@((?:~/|\.{0,2}/)?[A-Za-z0-9_\-./]+[A-Za-z0-9_\-]))");
    std::string out;
    bool fenced = false;
    for (std::string line : split(text, '\n')) {
        if (!line.empty() && line.back() == '\r') line.pop_back();
        if (starts_with(trim(line), "```")) fenced = !fenced;
        out += line;
        std::vector<std::string> targets;
        for (rx::sregex_iterator it(line.begin(), line.end(), import), end; !fenced && it != end; ++it) {
            // An @mention without a path is only a name.
            if (const std::string target = (*it)[2].str(); target.find_first_of("/.") != std::string::npos) targets.push_back(target);
        }
        std::string added;
        for (const std::string& target : targets) {
            const Imports::Found found = imports.find(target, file, personal);
            if (!found.refused.empty()) out += (targets.size() > 1 ? " [@" + target + " not read: " : " [not read: ") + found.refused + "]";
            else if (const std::string imported = found.file.empty() ? "" : trim(read_text(found.file)); !imported.empty()) added += "\n[" + target + "]\n" + clip(imported, kFileLimit, target) + "\n";
        }
        out += "\n" + added;
    }
    return clip(out, kFileLimit, file.filename().string());
}

void add_folder(const fs::path& folder, Imports& imports, std::string& out, const std::string& label) {
    for (const std::string& name : names()) {
        const fs::path file = folder / name;
        const std::string text = trim(read_with_imports(file, imports, false));
        if (!text.empty()) out += "\n\n## " + (label.empty() ? file.string() : label + "/" + name) + "\n" + text;
    }
}

}  // namespace

const std::vector<std::string>& names() {
    static const std::vector<std::string> list = {"AGENTS.md", "CLAUDE.md", "CLAUDE.local.md"};
    return list;
}

std::string context(const std::string& project, Imports& imports) {
    std::string out;
    for (const char* name : {".mason/AGENTS.md", ".codex/AGENTS.md", ".claude/CLAUDE.md"}) {
        const std::string text = trim(read_with_imports(fs::path(imports.home()) / name, imports, true));
        if (!text.empty()) out += std::string("\n\n## ~/") + name + "\n" + text;
    }
    const fs::path root = fs::path(project);
    for (const fs::path& folder : chain(repository_root(root), root)) {
        std::error_code failure;
        const std::string label = folder == root ? "." : fs::relative(folder, root, failure).string();
        add_folder(folder, imports, out, label);
    }
    if (out.empty()) return "";
    out = "Project instructions (from AGENTS.md and CLAUDE.md files; deeper folders add to and override earlier ones):" + out;
    return clip(out, kTotalLimit, "The project instructions");
}

std::string for_path(const std::string& project, const std::string& relative, Imports& imports) {
    if (relative.empty() || relative == ".") return "";
    const fs::path root(project);
    fs::path folder = (root / relative).parent_path();
    std::error_code failure;
    if (fs::is_directory(root / relative, failure)) folder = root / relative;
    std::string out;
    for (const fs::path& each : chain(root, folder)) {
        // A path the model wrote may lead out of the project, by .. or through a link: what is there isn't the project's.
        if (each == root || !trust::within(trust::real(project), trust::real(each.string()))) continue;
        add_folder(each, imports, out, fs::relative(each, root, failure).string());
    }
    if (out.empty()) return "";
    return clip("[Instructions for this folder, from its AGENTS.md / CLAUDE.md:" + out + "]", kTotalLimit, "These instructions");
}

}  // namespace mason::instructions

namespace mason::builtin_skills {

const std::vector<Skill>& all() {
    // The text of each is the built-in prompt's line as it was, word for word (§2: open models keep their scaffolding).
    static const std::vector<Skill> list = {
        {"winui-project", "the project has a .csproj referencing Microsoft.WindowsAppSDK, or the request names WinUI",
         "Frameworks are usually packages, not SDK workloads or templates: when a template is missing, write the project files yourself and restore the packages (for example a WinUI 3 app is a hand-written csproj that references the Microsoft.WindowsAppSDK NuGet package; it needs no workload)."},
        {"browser-javascript", "the project has .html with .js, and no build tool config",
         "For a browser HTML/CSS/JavaScript task, Node --check may validate JavaScript syntax without changing the project stack; it does not prove browser rendering or behavior."},
        {"node-loader", "NODE_OPTIONS is set by Mason's Auto runtime", "Preserve Auto's NODE_OPTIONS loader settings."},
        // docs/design/design-tools.md §9.2, word for word.
        {"design", "the request is design work or touches design/",
         // docs/design/run-fixes.md §6: ask first, before the skill's other text.
         "When the request is a new design and does not already say who it is for, how it should feel, and which pages or screens to draw, ask first: one short message with two or "
         "three questions, each with offered answers (use the ask tool). For example: who it is for; the look (offer three directions in a few words each, such as \"bright and "
         "playful\", \"clean and calm\", \"bold and editorial\"); which pages or screens. If the user says to just go, or the request already answers these, start drawing. Draw the "
         "first frame early so the user sees it in the Design tab.\n"
         "Design work in this project lives in design/. A frame is one self-contained .html or .svg file; set its size with <meta name=\"mason:frame\" content=\"1440x900\"> (Desktop 1440x900, Tablet 834x1194, Phone 390x844, Slide 1920x1080). "
         // docs/design/design-canvas.md §5.
         "For anything else, such as a poster, banner or email, also say what it is with <meta name=\"mason:kind\" content=\"Poster\">. Name another size of a page after it: mobile-home.html is home.html on a phone. "
         "A deck is a folder of slides ordered by file name. Link design/tokens.css and use its variables, never raw colours or sizes, so the design system stays the one source. Read design/DESIGN.md first when it exists. "
         "Frames load only local files: copy fonts and pictures into design/assets/. Declare a knob by putting /* knob: Label, min–max */ after a CSS variable. Look at every frame you write with view_design before you finish, and fix what it reports."
         // docs/design/design-live.md §1, §6 and §8.
         " When you look again after a fix, give view_design your verdict: ok, or the issues you still see, one per line. Omit if unknown. Never describe what you plan to check. Link screens with real links (<a href=\"shop.html\">) so the flow can be played. "
         "The Design tab redraws by itself when a file changes: never ask the user to refresh it. "
         "When the request already gives the look (Sketch is a rough wireframe in greys; Finished), the design system or references, skip the questions it answers."},
        {"design-system", "the request is Make a design system",
         "Make the project's design system from what it already uses. Read its stylesheets, theme files and main components (buttons, cards, inputs, navigation) and any pictures or documents attached. "
         "Write design/DESIGN.md (purpose, voice, colours with names and uses, type scale, spacing, radius, components with their states) and design/tokens.css (the same as CSS variables: --color-*, --font-*, --text-*, --space-*, --radius-*). "
         "Use the values the code really uses; name what you inferred as inferred."},
    };
    return list;
}

namespace {

std::string extension(const std::string& path) {
    const size_t slash = path.rfind('/'), dot = path.rfind('.');
    if (dot == std::string::npos || (slash != std::string::npos && dot < slash)) return "";
    return to_lower(path.substr(dot));
}

std::string base_name(const std::string& path) {
    const size_t slash = path.rfind('/');
    return to_lower(slash == std::string::npos ? path : path.substr(slash + 1));
}

/// A file that sets up a JavaScript build: package.json, tsconfig.json, or a tool's *.config.js / .mjs / .cjs / .ts.
bool build_config(const std::string& path) {
    const std::string name = base_name(path);
    if (name == "package.json" || name == "tsconfig.json") return true;
    for (const char* ending : {".config.js", ".config.mjs", ".config.cjs", ".config.ts"}) {
        if (ends_with(name, ending)) return true;
    }
    return false;
}

}  // namespace

std::vector<std::string> matching(const Facts& facts) {
    std::vector<std::string> found;
    bool winui = to_lower(facts.request).find("winui") != std::string::npos;
    bool html = false, script = false, built = false;
    for (const std::string& path : facts.files) {
        const std::string kind = extension(path);
        if (!winui && kind == ".csproj" && facts.read && facts.read(path).find("Microsoft.WindowsAppSDK") != std::string::npos) winui = true;
        html = html || kind == ".html" || kind == ".htm";
        script = script || kind == ".js" || kind == ".mjs";
        built = built || build_config(path);
    }
    if (winui) found.push_back("winui-project");
    if (html && script && !built) found.push_back("browser-javascript");
    if (facts.node_options_by_auto) found.push_back("node-loader");
    // Design (design-tools.md §9.2): the request asks for design work, or the project has design/ and the request or
    // the files it names concern it.
    const bool has_design = std::any_of(facts.files.begin(), facts.files.end(), [](const std::string& path) { return design::in_design(path); });
    bool touches = design::about_design(facts.request) || std::any_of(facts.touched.begin(), facts.touched.end(), [](const std::string& path) { return design::in_design(path); });
    if (!touches && has_design) {
        const std::string asked = to_lower(facts.request);
        touches = asked.find("design") != std::string::npos || std::any_of(facts.files.begin(), facts.files.end(), [&](const std::string& path) {
            return (design::is_frame_path(path, "design") || design::is_frame_path(path, "designs")) && asked.find(to_lower(fs::path(path).filename().string())) != std::string::npos;
        });
    }
    if (touches) found.push_back("design");
    if (facts.design_system || design::about_design_system(facts.request)) found.push_back("design-system");
    return found;
}

std::string context(const std::vector<std::string>& names) {
    std::string text;
    for (const std::string& name : names) {
        for (const Skill& skill : all()) {
            if (skill.name == name) text += "Built-in skill " + skill.name + " (added because " + skill.when + "):\n" + skill.text + "\n";
        }
    }
    return text;
}

}  // namespace mason::builtin_skills
