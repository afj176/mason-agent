// Saved rules for commands and edits (docs/design/review-fixes.md §1): what they answer for, what "Always allow…" offers
// and how a rule is made. shared/tests/command-rules.json holds the cases every platform runs.
#include "saved_rules.hpp"

/// A computer that has only the programs, folders and variables a test names.
struct RuleSheet : saved_rules::Lookups {
    std::map<std::string, std::string> programs, links;
    std::set<std::string> variables, missing;
    std::optional<std::string> on_path(const std::string& name, const std::string&, const std::string& outside) const override {
        const auto found = programs.find(name);
        if (found == programs.end() || (!outside.empty() && starts_with(found->second, outside + "/"))) return std::nullopt;
        return found->second;
    }
    bool can_enter(const std::string& folder) const override { return !missing.count(folder); }
    std::string real(const std::string& path) const override {
        for (const auto& [link, target] : links) {
            if (path == link || starts_with(path, link + "/")) return target + path.substr(link.size());
        }
        return path;
    }
    bool is_set(const std::string& variable) const override { return variables.count(variable) > 0; }
};

static const std::string kRuleProject = "/home/me/project";

/// PATH leads into the project first: its own git, and behind it the one that is installed.
struct OwnGitFirst : RuleSheet {
    std::optional<std::string> on_path(const std::string& name, const std::string&, const std::string& outside) const override {
        if (name != "git") return std::nullopt;
        return outside.empty() ? kRuleProject + "/bin/git" : "/usr/bin/git";
    }
};

static RuleSheet rule_sheet() {
    static const json shared = json::parse(read_file(fs::path(MASON_SHARED_SOURCE) / "tests" / "command-rules.json"));
    RuleSheet sheet;
    for (const auto& [name, path] : shared["programs"]["unix"].items()) sheet.programs[name] = path;
    for (const json& name : shared["variables"]) sheet.variables.insert(name.get<std::string>());
    return sheet;
}

static std::vector<saved_rules::Rule> rule_list(const std::string& tool, const json& item) {
    std::vector<saved_rules::Rule> rules;
    for (const json& text : item.value("allow", json::array())) rules.push_back({tool, text, true});
    for (const json& text : item.value("deny", json::array())) rules.push_back({tool, text, false});
    return rules;
}

static std::string rule_word(const saved_rules::Verdict& verdict) {
    return verdict.answer == saved_rules::Answer::Allow ? "allow" : verdict.answer == saved_rules::Answer::Deny ? "deny" : "ask";
}

/// What the rules say about a line that bash reads in the project.
static saved_rules::Verdict rule_line(const std::vector<saved_rules::Rule>& rules, const std::string& text, const saved_rules::Lookups& sheet, const std::string& tool = "run_command") {
    return saved_rules::judge_command(rules, tool, saved_rules::Command::line(text, "/bin/bash", kRuleProject, kRuleProject), sheet);
}

static void test_saved_rules_shared() {
    using namespace saved_rules;
    const json shared = json::parse(read_file(fs::path(MASON_SHARED_SOURCE) / "tests" / "command-rules.json"));
    const RuleSheet sheet = rule_sheet();
    const auto here = [](const json& item) { return !item.value("windows", false) && item.value("shell", "posix") == "posix"; };
    size_t commands = 0, suggestions = 0, edits = 0;
    const auto wrong = [](const json& item, const std::string& said) {
        failures++;
        std::cerr << "  FAILED shared case " << item.dump() << " -> " << said << "\n";
    };
    CHECK(shared["root"]["unix"] == kRuleProject);
    for (const json& item : shared["commands"]) {
        if (!here(item)) continue;
        commands++;
        const std::string said = rule_word(rule_line(rule_list("run_command", item), item["command"], sheet));
        if (item["expect"] != said) wrong(item, said);
    }
    for (const json& item : shared["suggestions"]) {
        if (!here(item)) continue;
        suggestions++;
        const std::optional<std::string> offer = rule_line({}, item["command"], sheet).offer;
        const std::string command = item["command"];
        if ((offer ? json(*offer) : json()) != item["suggest"]) wrong(item, offer.value_or("nothing"));
        // What is offered has to end the question.
        else if (offer && command.find("&&") == std::string::npos && rule_line({{"run_command", *offer}}, command, sheet).answer != Answer::Allow) wrong(item, "an offer that does not answer");
    }
    for (const json& item : shared["edits"]) {
        if (!here(item)) continue;
        edits++;
        const std::string said = rule_word(judge_edit(rule_list(kEdits, item), "edit_file", kRuleProject, item["paths"], sheet));
        if (item["expect"] != said) wrong(item, said);
    }
    for (const json& item : shared["edit_suggestions"]) {
        const std::optional<std::string> offer = judge_edit({}, "edit_file", kRuleProject, {item["path"].get<std::string>()}, sheet).offer;
        if (offer != std::optional<std::string>(item["suggest"].get<std::string>())) wrong(item, offer.value_or("nothing"));
    }
    // A name: a workflow, or a server's tool.
    size_t names = 0, typed = 0;
    for (const json& item : shared["names"]) {
        names++;
        Sandbox box;
        ApprovalRules rules(box.home, box.project.string());
        for (const Rule& rule : rule_list(item["tool"], item)) rules.add(rule.tool, rule.prefix, rule.allow);
        const Verdict verdict = rules.judge({item["tool"], "", "", item["name"]});
        if (item["expect"] != rule_word(verdict) || (verdict.answer == Answer::Ask && verdict.offer != item["name"].get<std::string>())) wrong(item, rule_word(verdict) + " " + verdict.offer.value_or("nothing"));
    }
    // A line typed into a terminal: nobody knows what reads it there.
    for (const json& item : shared["typed"]) {
        if (!here(item)) continue;
        typed++;
        const std::string said = rule_word(judge_command(rule_list("run_command", item), "terminal_input", {item["line"], Reads::Unknown, kRuleProject, kRuleProject}, sheet));
        if (item["expect"] != said) wrong(item, said);
    }
    CHECK(commands > 100 && suggestions > 15 && edits > 20 && names > 10 && typed > 9);
}

static void test_saved_rules_commands() {
    using namespace saved_rules;
    RuleSheet sheet = rule_sheet();
    const auto said = [&](const std::vector<Rule>& rules, const std::string& text, const std::string& tool = "run_command") { return rule_word(rule_line(rules, text, sheet, tool)); };
    const auto allow = [&](const std::string& rule, const std::string& text) { return said({{"run_command", rule}}, text); };
    const auto deny = [&](const std::string& rule, const std::string& text) { return said({{"run_command", rule, false}}, text); };

    // Older names and other tools.
    CHECK(said({{"run_shell", "git status"}}, "git status") == "allow");
    CHECK(said({{"start_job", "git status"}}, "git status") == "ask" && said({{"start_job", "git status"}}, "git status", "start_job") == "allow");
    CHECK(said({{"start_job", "git push", false}}, "git push") == "deny" && said({{"run_command", "git push", false}}, "git push", "start_terminal") == "deny");
    CHECK(said({{kEdits, "git"}, {"mcp_call", "git"}}, "git status") == "ask" && said({{kEdits, "git", false}}, "git status") == "ask");
    CHECK(said({{"run_command", "", false}}, "git status $(") == "deny" && said({{"run_command", " "}}, "git status") == "ask");
    // A shell Mason does not know: a rule can only refuse.
    const Verdict fish = judge_command({{"run_command", "git status"}}, "run_command", Command::line("git status", "/usr/bin/fish", kRuleProject, kRuleProject), sheet);
    CHECK(fish.answer == Answer::Ask && !fish.plain && !fish.offer);
    CHECK(judge_command({{"run_command", "git push", false}}, "run_command", Command::line("git push", "/usr/bin/fish", kRuleProject, kRuleProject), sheet).answer == Answer::Deny);
    // dash knows no &>: there "a &>f b" runs a in the background and then b.
    const auto in_shell = [&](const std::string& shell, const Rule& rule, const std::string& text) { return rule_word(judge_command({rule}, "run_command", Command::line(text, shell, kRuleProject, kRuleProject), sheet)); };
    for (const char* bash : {"/bin/bash", "/usr/bin/zsh"}) CHECK(in_shell(bash, {"run_command", "git status"}, "git status &>/dev/null") == "allow" && in_shell(bash, {"run_command", "git status"}, "git status >/dev/null 2>&1") == "allow");
    for (const char* other : {"/bin/sh", "/bin/dash", "/bin/ksh"}) {
        CHECK(in_shell(other, {"run_command", "git status"}, "git status &>/dev/null npm test") == "ask" && in_shell(other, {"run_command", "git status"}, "git status &>/dev/null") == "ask" && in_shell(other, {"run_command", "git status"}, "git status >/dev/null 2>&1") == "allow");
        CHECK(in_shell(other, {"run_command", "git push", false}, "true &>/dev/null git push") == "deny" && in_shell(other, {"run_command", "git push", false}, "git -C . push &>/dev/null") == "deny" && in_shell(other, {"run_command", "git push", false}, "git status &>/dev/null") == "ask");
    }

    // One program with its own words, which no shell reads.
    const auto program = [&](const Rule& rule, const std::vector<std::string>& words) { return rule_word(judge_command({rule}, "run_command", Command::program(words, kRuleProject, kRuleProject), sheet)); };
    CHECK(program({"run_command", "git status"}, {"git", "status", "; rm -rf build"}) == "allow" && program({"run_command", "git log"}, {"git", "log", "$(x)", "> y"}) == "allow");
    CHECK(program({"run_command", "git status"}, {"git status"}) == "ask" && program({"run_command", "git status"}, {"git", "status x"}) == "ask");
    CHECK(program({"run_command", "git push", false}, {"git", "-C", ".", "push"}) == "deny" && program({"run_command", "git push", false}, {"bash", "-c", "git push"}) == "deny");
    CHECK(program({"run_command", "git push", false}, {"env", "-S", "git push"}) == "deny" && program({"run_command", "git push", false}, {"cmd.exe", "/c", "git push"}) == "deny");
    CHECK(program({"run_command", "bash"}, {"bash", "-c", "git push"}) == "ask" && program({"run_command", "bash"}, {"bash", "build.sh"}) == "allow" && program({"run_command", "bash"}, {}) == "ask");
    CHECK(program({"run_command", "./build.sh"}, {"./build.sh"}) == "allow");

    // The program is the file that would run.
    sheet.programs["tool"] = kRuleProject + "/bin/tool";
    CHECK(allow("tool", "tool x") == "allow" && allow("./bin/tool", "tool x") == "allow" && allow("tool", "./bin/tool x") == "allow" && allow("tool", "./other/tool x") == "ask");
    // The project's own git stands in for the installed one, however it is called.
    const OwnGitFirst own;
    for (const char* text : {"git status", "./bin/git status", "bin/git status"}) CHECK(rule_word(rule_line({{"run_command", "git status"}}, text, own)) == "ask");
    CHECK(rule_word(rule_line({{"run_command", "./bin/git status"}}, "./bin/git status", own)) == "allow");
    CHECK(allow("Git status", "git status") == "ask" && allow("git status", "GIT status") == "ask" && deny("git push", "GIT push") == "deny" && deny("git push", "git.exe push") == "deny" && allow("git status", "git.exe status") == "ask");
    CHECK(allow("nothere x", "nothere x") == "allow" && allow("nothere x", "./nothere x") == "ask" && allow("./nothere", "nothere") == "ask");
    // Behind a link .. goes up from where the link leads, but a cd takes away the name before it.
    sheet.links[kRuleProject + "/link"] = "/srv/other/deep";
    CHECK(allow("./build.sh", "sub/../build.sh") == "allow" && allow("./build.sh", "link/../build.sh") == "ask" && allow("/srv/other/build.sh", "link/../build.sh") == "allow");
    CHECK(allow("./build.sh", "cd link && ./build.sh") == "ask" && allow("npm test", "cd link && npm test") == "ask");
    // A folder that can't be entered: what follows ; runs where it was.
    sheet.missing.insert(kRuleProject + "/gone");
    CHECK(allow("./gone/run.sh", "cd gone && ./run.sh") == "allow" && allow("./gone/run.sh", "cd gone; ./run.sh") == "ask" && allow("./sub/run.sh", "cd sub; ./run.sh") == "allow");
    sheet.variables.insert("CDPATH");
    CHECK(allow("npm test", "cd sub && npm test") == "ask" && allow("npm test", "cd ./sub && npm test") == "allow" && allow("./.sub/run.sh", "cd .sub && ./run.sh") == "ask");

    // Control characters, and bytes that are no text.
    for (const char* text : {"git status \x01", "git status \r", "git status \x7f", "git status \xc2\x9b", "git status \xff", "git status \xe2\x80"}) CHECK(allow("git status", text) == "ask");
    CHECK(allow("git commit", "git commit -m \"Größe geändert ✓ 日本語\"") == "allow");
    CHECK(rule_line({}, "git status \x01", sheet).offer == std::nullopt);
    CHECK(deny("git push", "git push\r") == "deny" && deny("git push", "git push \x01") == "deny");

    // A long command costs a few milliseconds, whatever is in it. The limit is for slow machines; time that grew with the
    // square of the length would be seconds.
    for (const char* unit : {"a", "git status;", "\\\"", "$a", "'a' ", "{git,push ", "git -a ", "$(git ", "\"$a ", "~", "@{a", "sudo git ", "env -S ", "cd a;", "../", "a/../", "printf -a ", "env printf ", "set -e ", "git\n", "é", "\xc2"}) {
        std::string text;
        while (text.size() + std::strlen(unit) <= 100000) text += unit;
        const std::vector<Rule> rules = {{"run_command", "git status"}, {"run_command", "git push", false}, {"run_command", "rm", false}};
        double best = 1e9;
        for (int i = 0; i < 4; i++) {
            const auto started = std::chrono::steady_clock::now();
            (void)rule_line(rules, text, sheet);
            (void)judge_command(rules, "run_command", Command::line(text, "/bin/bash", kRuleProject, kRuleProject));
            best = std::min(best, std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - started).count());
        }
        CHECK(best < 500);
        if (best >= 500) std::cerr << "    " << unit << ": " << best << " ms\n";
    }
}

static void test_saved_rules_words() {
    using namespace saved_rules;
    CHECK(refusal({"run_command", "git push", false}) == "A saved rule for this project says never to run \"git push\". Don't try it another way. If the request needs it, ask the user.");
    CHECK(refusal({kEdits, "secrets/", false}) == "A saved rule for this project says never to change secrets/. Don't try it another way. If the request needs it, ask the user.");
    CHECK(starts_with(refusal({"edit_file", "", false}), "A saved rule for this project says never to change any file.") && starts_with(refusal({"run_command", "", false}), "A saved rule for this project says never to run any command."));
    CHECK(denied({"run_command", "git push", false}) == "Denied by project rule · git push" && denied({kEdits, "", false}) == "Denied by project rule · any");
    // An old rule that names nothing still shows as any, and says when it no longer allows.
    CHECK((Rule{"run_command", ""}).label() == "Always allow run command (any, no longer used)" && (Rule{"edit_file", "", false}).label() == "Always deny edit file (any)" && (Rule{"mcp_call", ""}).label() == "Always allow mcp call (any)");
    CHECK((Rule{kEdits, "src/"}).label() == "Always allow edits · src/" && (Rule{kEdits, "src/"}).covers() == "src/" && (Rule{"run_command", "git status"}).covers() == "Starts with git status");
    CHECK((Rule{"run_command", ""}).covers() == "Any, no longer used" && (Rule{"run_command", "", false}).covers() == "Any" && (Rule{"mcp_call", ""}).covers() == "Any");
    // What is allowed by its whole name shows just the name.
    CHECK((Rule{"mcp_call", "docs/search"}).covers() == "docs/search" && (Rule{"mcp_call", "docs/"}).covers() == "docs/" && (Rule{"run_workflow", "test"}).covers() == "test" && (Rule{kHosts, "shop.example"}).covers() == "shop.example");
    // What leads out of a folder again is not in it, however the browser would read that.
    const Rule site{"browse_page", "site/"};
    CHECK(site.names("site/a..b/index.html") && !site.names("site/%2e%2E/private.html") && !site.names("site/a/..%2f..\\private.html") && !site.names("site/.."));
    CHECK((Rule{"mcp_call", "docs/delete", false}).covers() == "Starts with docs/delete" && (Rule{kHosts, "shop.example", false}).covers() == "Starts with shop.example" && (Rule{kEdits, "src/", false}).covers() == "src/");
}

static void test_saved_rules_edits() {
    using namespace saved_rules;
    Sandbox box;
    const std::string project = Workspace(box.project.string()).root();
    box.write("secrets/key.txt", "x");
    box.write("src/a.txt", "x");
    fs::create_directory_symlink(box.project / "secrets", box.project / "notes");
    const auto edit = [&](const std::string& tool, const Rule& rule, const std::vector<std::string>& files) { return rule_word(judge_edit({rule}, tool, project, files)); };
    CHECK(edit("write_file", {"create_file", "src/"}, {"src/app.js"}) == "allow" && edit("edit_file", {"create_file", "src/"}, {"src/app.js"}) == "ask");
    CHECK(edit("edit_file", {"write_file", "src/", false}, {"src/app.js"}) == "deny" && edit("apply_patch", {"write_file", "src/", false}, {"src/app.js"}) == "deny" && edit("edit_file", {"run_command", "src/", false}, {"src/a.txt"}) == "ask");
    // Upper and lower case are two names here, and \ is part of one.
    CHECK(edit("edit_file", {kEdits, "src/", false}, {"SRC/a.txt"}) == "ask" && edit("edit_file", {kEdits, "src/", false}, {"src\\a.txt"}) == "ask");
    // A link to the folder is that folder.
    CHECK(edit("edit_file", {kEdits, "secrets/", false}, {"notes/key.txt"}) == "deny" && edit("write_file", {kEdits, "secrets/", false}, {"notes/new.txt"}) == "deny" && edit("edit_file", {kEdits, "notes/"}, {"notes/key.txt"}) == "ask");
    CHECK(judge_edit({{kEdits, "src/"}}, "apply_patch", project, {"src/a.cs", "docs/b.md"}).offer == std::optional<std::string>("docs/"));
    // Behind a link a rule for the path alone would never answer, so none is offered.
    CHECK(!judge_edit({}, "edit_file", project, {"notes/key.txt"}).offer && judge_edit({}, "edit_file", project, {"secrets/key.txt"}).offer == std::optional<std::string>("secrets/"));
    CHECK(!judge_edit({}, "edit_file", project, {"../x.txt"}).offer && !judge_edit({}, "edit_file", project, {""}).offer && !judge_edit({}, "edit_file", project, {}).offer);
}

static void test_saved_rules_making() {
    using namespace saved_rules;
    Sandbox box;
    const std::string project = Workspace(box.project.string()).root();
    fs::create_directories(box.project / "docs");
    const auto made = [&](const std::string& tool, const std::string& typed) -> std::string {
        try {
            const Rule rule = make(tool, false, typed, project);
            CHECK(!rule.allow);
            return rule.tool + "|" + rule.prefix;
        } catch (const Error& wrong) {
            return std::string("- ") + wrong.what();
        }
    };
    const std::string outside = "- That is outside the project. Name a file or a folder in it, such as secrets/.", whole = "- That is the whole project. Name a file or a folder in it, such as secrets/.";
    const std::vector<std::vector<std::string>> want = {
        {"run_command", " git push ", "run_command|git push"}, {"run_shell", "git push", "run_command|git push"}, {"run_command", "node \"my script.js\"", "run_command|node \"my script.js\""}, {"run_command", "./build.sh", "run_command|./build.sh"},
        {"run_command", "  ", "- Type the start of a command, such as git push."}, {"run_command", "\"\"", "- Type the start of a command, such as git push."},
        {"run_command", "git push; ls", "- A rule names one command, without ;."}, {"run_command", "npm test > x", "- A rule names one command, without >."}, {"run_command", "git log \"a;b\"", "run_command|git log \"a;b\""},
        {"run_command", "git push *", "- A rule covers every command that starts with it. Leave out the *."}, {"run_command", "say \"hi", "- A quote is not closed."}, {"run_command", "$GIT push", "- Start the rule with a program's name, such as git."},
        {"run_command", "A=1 git push", "- Start the rule with a program's name, such as git."}, {"run_command", "git\npush", "- Put the rule on one line."}, {"run_command", std::string(401, 'a'), "- A rule can have up to 400 characters."},
        {"run_command", "écho ✓", "run_command|écho ✓"},
        {"edit_file", "secrets/", "edits|secrets/"}, {kEdits, "./src/app/", "edits|src/app/"}, {kEdits, "docs", "edits|docs/"}, {kEdits, "README.md", "edits|README.md"}, {kEdits, "\"my notes/\"", "edits|my notes/"}, {kEdits, "src/../docs/a.md", "edits|docs/a.md"},
        {kEdits, project + "/src/", "edits|src/"}, {kEdits, "", "- Type a file or a folder in the project, such as secrets/."}, {kEdits, "src/*.cs", "- A rule covers everything in the folder it names. Leave out the *."},
        {kEdits, "../other", outside}, {kEdits, "/etc", outside}, {kEdits, "~/other", outside}, {kEdits, project + "2/x", outside}, {kEdits, "./", whole}, {kEdits, project, whole}, {kEdits, "a\nb", "- Put the rule on one line."},
        {"mcp_call", " github/ ", "mcp_call|github/"}, {"mcp_call", " ", "- Type what the rule is for."},
    };
    for (const auto& item : want) {
        const std::string got = made(item[0], item[1]);
        CHECK(got == item[2]);
        if (got != item[2]) std::cerr << "    " << item[1] << " -> " << got << "\n";
    }
}
