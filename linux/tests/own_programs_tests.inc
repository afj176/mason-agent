// docs/design/review-fixes.md §4: the programs Mason starts for itself never come out of the project, however PATH leads
// there. The same checks as Windows (TrustChecks.cs).

namespace {

/// A repository with a project in it, and programs of the same names in the project, beside it in the repository and in a
/// folder of the user's. One that came with the project leaves its name in `ran` when it is started.
struct ProgramArea {
    fs::path base = fs::weakly_canonical(fs::temp_directory_path()) / ("mason-programs-" + new_id().substr(0, 12)), ran = base / "ran", started = fs::current_path();
    std::string site = made("site"), project = made("site/app"), planted = made("site/app/node_modules/.bin"), above = made("site/tools"), mine = made("mine"), data = made("data");
    ProgramArea() {
        put("site/.git/HEAD", "ref: refs/heads/main\n");
        for (const std::string& folder : {planted, above, mine}) {
            for (const char* name : {"tool", "rg", "git", "gh", "bwrap", "pdftotext", "unzip", "clangd", "npx", "python3", "llama-server"}) {
                std::ofstream(folder + "/" + name) << "#!/bin/sh\n" << (folder == mine ? std::string("true") : "echo " + std::string(name) + " >> '" + ran.string() + "'") << "\n";
                fs::permissions(folder + "/" + name, fs::perms::owner_all);
            }
        }
    }
    ~ProgramArea() {
        fs::current_path(started);
        std::error_code ignored;
        fs::remove_all(base, ignored);
    }
    std::string made(const std::string& path) const {
        fs::create_directories(base / path);
        return (base / path).string();
    }
    void put(const std::string& path, const std::string& text) const {
        fs::create_directories((base / path).parent_path());
        std::ofstream(base / path, std::ios::binary) << text;
    }
};

std::string refused_with(const std::function<void()>& step) {
    try { step(); } catch (const std::exception& error) { return error.what(); }
    return "";
}

}  // namespace

static void test_own_programs_found() {
    const ProgramArea area;
    const std::string mine = area.mine + "/tool";
    const auto search = [](const std::string& project, const std::vector<std::string>& folders) {
        const Variable path("PATH", join(folders, ":"));
        return programs::find("tool", project);
    };
    // One in the project is passed over, and there is none when PATH leads nowhere else.
    CHECK(search(area.project, {area.planted, area.mine}) == mine && search(area.project, {area.planted}).empty() && search(area.data, {area.planted}) == area.planted + "/tool");
    // The repository around the project counts as well, and what lies beside the program in the project's folder.
    CHECK(search(area.project, {area.above, area.mine}) == mine && search(area.above, {area.planted, area.mine}) == mine);
    // Links: a folder on PATH that leads into the project, a program that does, and one the project leads elsewhere with.
    fs::create_directory_symlink(area.planted, area.base / "alias");
    fs::create_directories(area.base / "shims");
    fs::create_symlink(area.planted + "/tool", area.base / "shims/tool");
    fs::create_directories(area.project + "/links");
    fs::create_symlink(mine, area.project + "/links/tool");
    fs::create_directory_symlink(area.project + "/links", area.base / "led");
    for (const std::string& folder : {(area.base / "alias").string(), (area.base / "shims").string(), area.project + "/links", (area.base / "led").string()}) CHECK(search(area.project, {folder, area.mine}) == mine);
    // The project by way of a link, and written another way.
    fs::create_directory_symlink(area.project, area.base / "work");
    CHECK(search((area.base / "work").string(), {area.planted, area.mine}) == mine && search(area.site + "/./tools/../app/", {area.planted, area.mine}) == mine);
    // A worktree passes over those of the folder it was made from.
    area.put("data/worktrees/task/.git", "gitdir: " + area.site + "/.git/worktrees/task\n");
    CHECK(search(area.data + "/worktrees/task", {area.planted, area.above, area.mine}) == mine);
    // A folder on PATH that isn't named in full is passed over. Without a project it is the folder Mason was started in.
    fs::current_path(area.project);
    CHECK(search(area.data, {"node_modules/.bin", ".", area.mine}) == mine && search("", {area.planted, area.mine}) == mine);
    fs::current_path(area.started);
    // Your home folder, the folders it is in and the whole disk came from nobody. A project in your home folder did.
    const Variable home("HOME", area.mine);
    for (const std::string& folder : {area.mine, area.base.string(), std::string("/")}) CHECK(search(folder, {area.mine}) == mine);
    CHECK(search(area.project, {area.planted, area.mine}) == mine);
}

static void test_own_programs_used() {
    const ProgramArea area;
    const Workspace workspace(area.project);
    const Variable data("MASON_DATA_HOME", area.data);
    {
        // Language servers, MCP servers, Python and the model server go by the same rule.
        const Variable path("PATH", area.planted + ":" + area.above + ":" + area.mine);
        const auto server = language_servers::server_for("c", area.data, area.project);
        CHECK(server && server->command[0] == area.mine + "/clangd" && mcp::find_program("npx", area.project) == area.mine + "/npx" && transformers::python(area.project) == area.mine + "/python3");
        fs::current_path(area.project);
        CHECK(llama::find() == area.mine + "/llama-server" && transformers::python() == area.mine + "/python3");
        // One you named is used, wherever it is.
        area.put("data/language-servers.json", json{{"c", {area.planted + "/clangd"}}}.dump());
        CHECK(language_servers::server_for("c", area.data, area.project)->command[0] == area.planted + "/clangd");
        const Variable python("MASON_PYTHON", area.planted + "/python3");
        CHECK(transformers::python(area.project) == area.planted + "/python3");
        Preferences chosen;
        chosen.runtime = area.planted + "/llama-server";
        chosen.save();
        CHECK(llama::find() == area.planted + "/llama-server");
        fs::current_path(area.started);
    }
    // With nothing but the project's own on PATH, Mason has none of them, and starts none of those.
    const Variable path("PATH", area.planted);
    fs::current_path(area.project);
    area.put("site/app/notes.txt", "the needle is here\n");
    area.put("site/app/plan.pdf", "%PDF");
    area.put("site/app/plan.docx", "PK");
    CHECK(workspace.search("needle").size() == 1);
    CHECK(refused_with([&] { own_git::ask(area.project, {"status"}); }) == "Git is not installed, or not on PATH.");
    CHECK(refused_with([&] { documents::pdf_text(area.project + "/plan.pdf", area.project, nullptr); }) == "Reading a PDF needs pdftotext (the poppler-utils package), which is not installed.");
    CHECK(refused_with([&] { ChatAttachment::from_file(area.project + "/plan.pdf"); }) == "Reading a PDF needs the pdftotext program (poppler-utils).");
    CHECK(refused_with([&] { ChatAttachment::from_file(area.project + "/plan.docx"); }) == "Reading a Word document needs the unzip program.");
    CHECK(has(refused_with([&] { shell::run("true", workspace, true, 10); }), "The sandbox (bubblewrap) is unavailable"));
    DeliveryDraft draft;
    draft.repository = "owner/name";
    draft.url = "https://github.com/owner/name/pull/1";
    CHECK(refused_with([&] { delivery::feedback(workspace, draft); }) == "The GitHub command line (gh) is not installed. Install it and sign in with: gh auth login");
    CHECK(program_output({"tool"}).empty());
    CHECK(!fs::exists(area.ran));
    if (fs::exists(area.ran)) std::cerr << "  these were started: " << replace_all(trim(read_file(area.ran)), "\n", ", ") << "\n";
}
