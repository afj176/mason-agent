#include "script.hpp"
#include "gpu_lock.hpp"

#include "agent.hpp"
#include "background.hpp"
#include "experiments.hpp"
#include "git_state.hpp"
#include "computer.hpp"
#include "browse.hpp"
#include "navigation.hpp"
#include "preview.hpp"
#include "review.hpp"
#include "shell.hpp"

#include "abilities.hpp"
#include "chat.hpp"
#include "documents.hpp"
#include "json_schema.hpp"
#include "models.hpp"
#include "project_choices.hpp"
#include "trust.hpp"
#include "visible.hpp"

#include <unistd.h>

#include <fstream>
#include <iostream>
#include <sstream>

namespace mason::script {

const std::set<std::string>& names() {
    static const std::set<std::string> all = {"exec", "map", "symbol", "git-status", "worktree", "review", "serve", "browse", "task-start", "task-list", "task-show", "task-allow", "task-deny", "task-cancel", "task-run"};
    return all;
}

const char* const kUsage =
    "mason exec [PROMPT | --prompt TEXT | stdin] [--workspace PATH] [--endpoint URL --model ID] [--plan | --edits | --auto]\n"
    "           [--output-schema FILE] [-o FILE] [-i IMAGE]... [--profile PATH] [--resume SESSION_ID]\n"
    "           [--max-steps N] [--thinking auto|off|low|medium|high] [--trust]\n"
    "mason review --workspace PATH --endpoint URL --model ID --prompt TEXT --path FILE\n"
    "mason browse --workspace PATH --endpoint URL --model ID --prompt TEXT [--page index.html]\n"
    "mason serve --workspace PATH --workflow NAME --port PORT [--page PATH]\n"
    "mason map --workspace PATH --query NAME\n"
    "mason symbol --workspace PATH --path FILE --line N --column N --mode definitions|references|diagnostics\n"
    "mason git-status --workspace PATH\n"
    "mason worktree --workspace PATH --destination NEW_PATH --branch NEW_BRANCH\n"
    "mason task-start --workspace PATH --endpoint URL --model ID --prompt TEXT [--auto] [--here] [--trust]\n"
    "mason task-list [--workspace PATH]\n"
    "mason task-show --id TASK_ID\n"
    "mason task-allow|task-deny --id TASK_ID --request APPROVAL_ID\n"
    "mason task-cancel --id TASK_ID\n"
    "  For scripts: one operation, printed as JSON Lines, then exit. 0 means it completed, 2 that it ran and did not, 1 an error.\n"
    "  exec --fail-on-approval exits 2 if any tool needed interactive approval, even after recovery.\n"
    "  exec runs at Plan (it only reads) unless you pass --edits (it edits files; commands are declined) or --auto, which\n"
    "  runs it at Auto: it edits files and runs commands in the sandbox. Nothing is ever asked: an approval it would need is\n"
    "  reported and declined. Without --endpoint and --model it uses the model interactive mason last used, else the first\n"
    "  one running. The prompt is the first plain argument, --prompt, --prompt-file PATH, or stdin. --output-schema FILE\n"
    "  asks for a final answer that is JSON following the schema; -o FILE writes the final message to a file; -i attaches an image.\n"
    "  Each exec keeps its own journal, or the one in --profile.\n"
    "  exec has no step limit unless Step limit is set; --max-steps N (1 to 500) sets one for this run.\n"
    "  In a folder you don't trust yet, exec leaves out the project's workflows, hooks and imports, and says so on stderr\n"
    "  and as leftOut in run.checks. Open the folder in mason once, or add --trust.\n"
    "  review has the model read one file against what it was meant to do; it exits 2 when it finds something.\n"
    "  browse has the model carry out a task on a project page in a real browser, one step at a time; it exits 2 when the task was not done.\n"
    "  serve starts the workflow with your account, waits for the port, fetches the page, and stops the server.\n"
    "  A task runs in the background and keeps going after this command returns, in its own worktree on a mason/ branch\n"
    "  (--here runs it in the project folder, as does a project without Git). Without --auto it runs at\n"
    "  Ask before changes and waits for task-allow before each edit and command; task-show prints the approval it is waiting on.\n";

int run(const std::vector<std::string>& arguments, const std::function<void(const std::string&)>& write, ChatModel* model, const CancelToken& cancel) {
    // A question about a site comes from another thread than the rest, and each event is a line of its own.
    std::mutex writing;
    auto event = [&](const std::string& type, const json& data) {
        const std::lock_guard<std::mutex> hold(writing);
        write(visible::json(json{{"type", type}, {"data", data}}.dump(-1, ' ', false, json::error_handler_t::replace)));
    };
    try {
        if (arguments.empty() || !names().count(arguments[0])) throw Error("Unknown operation.");
        const std::string& operation = arguments[0];
        std::map<std::string, std::string> values;
        bool automatic = false, here = false, edits_only = false, fail_on_approval = false, trusts = false;
        std::vector<std::string> images;
        std::string positional;
        for (size_t i = 1; i < arguments.size(); i++) {
            if (operation == "exec" && arguments[i] == "--fail-on-approval") { fail_on_approval = true; continue; }
            if ((operation == "exec" || operation == "task-start") && arguments[i] == "--trust") { trusts = true; continue; }
            if (arguments[i] == "--auto") { automatic = true; continue; }
            if (arguments[i] == "--edits") { edits_only = true; continue; }
            if (arguments[i] == "--plan") continue;
            if (arguments[i] == "--here") { here = true; continue; }
            if ((arguments[i] == "-i" || arguments[i] == "--image") && i + 1 < arguments.size()) { images.push_back(arguments[++i]); continue; }
            if (arguments[i] == "-o" && i + 1 < arguments.size() && !values.count("output-last-message")) { values["output-last-message"] = arguments[++i]; continue; }
            if (operation == "exec" && arguments[i].rfind("-", 0) != 0 && positional.empty()) { positional = arguments[i]; continue; }
            if (arguments[i].rfind("--", 0) != 0 || i + 1 >= arguments.size() || values.count(arguments[i].substr(2))) throw Error("Expected unique --option value pairs.");
            values[arguments[i].substr(2)] = arguments[i + 1];
            i++;
        }
        auto get = [&](const std::string& name) -> std::string {
            const auto found = values.find(name);
            if (found == values.end()) throw Error("--" + name + " is required.");
            return found->second;
        };
        auto whole = [&](const std::string& name) -> int {
            const std::string digits = get(name);
            if (digits.empty() || digits.size() > 9 || digits.find_first_not_of("0123456789") != std::string::npos || std::stoi(digits) < 1) throw Error("--line and --column are numbers from 1.");
            return std::stoi(digits);
        };
        const auto trust_folder = [&](const Workspace& folder, const fs::path& home) {
            if (const std::string note = trusts ? trust::accept(folder.root(), home) : ""; !note.empty()) std::cerr << note << std::endl;
        };
        if (operation.rfind("task-", 0) == 0) {
            const fs::path home = values.count("task-home") ? fs::path(values["task-home"]) : data_home();
            if (operation == "task-run") {
                background::detach();
                // Every model request of this run takes its turn on the GPU, after any foreground request waiting.
                gpu_lock::configure(home, true);
                return background::work(get("id"), home, model);
            }
            if (operation == "task-start") {
                std::string prompt;
                if (values.count("prompt-file")) {
                    std::ifstream file(values["prompt-file"], std::ios::binary);
                    if (!file) throw Error("The prompt file could not be read.");
                    std::ostringstream content;
                    content << file.rdbuf();
                    prompt = content.str();
                } else {
                    prompt = get("prompt");
                }
                const ModelEndpoint endpoint{validated_endpoint(get("endpoint")), get("model"), ""};
                const Workspace project(get("workspace"));
                trust_folder(project, home);
                background::StartOptions options;
                // A run works in its own worktree; --here, or a project without Git, runs it in the project folder.
                options.here = here || !background::has_repository(project);
                if (options.here && !here) event("task.warning", {{"message", background::kNoGitWarning}});
                const std::string id = background::start(background::own_program(), project, prompt, endpoint, automatic ? Permission::Auto : Permission::ReviewEdits, home, options);
                const auto made = background::task(id, home);
                event("task.started", {{"id", id}, {"worktree", made && made->isolated() ? made->run_in : ""}, {"branch", made ? made->branch : ""}});
            } else if (operation == "task-list") {
                std::optional<Workspace> only;
                if (values.count("workspace")) only.emplace(values["workspace"]);
                json tasks = json::array();
                for (const auto& [task, status] : background::all(only ? &*only : nullptr, home)) {
                    tasks.push_back({{"id", task.id}, {"workspace", task.workspace}, {"prompt", task.prompt}, {"state", status.state}, {"detail", status.detail}, {"worktree", task.isolated() ? task.run_in : ""}, {"branch", task.branch}});
                }
                event("tasks", {{"tasks", tasks}});
            } else if (operation == "task-show") {
                const std::string id = get("id");
                const TaskStatus state = background::status(id, home);
                json events = json::array();
                for (const std::string& line : background::tail(id, 40, home)) {
                    const json parsed = json::parse(line, nullptr, false);
                    if (parsed.is_object()) events.push_back(parsed);
                }
                json data = {{"id", id}, {"state", state.state}, {"detail", state.detail}, {"session", state.session}, {"events", events}};
                if (state.approval) data["approval"] = {{"id", state.approval->id}, {"tool", state.approval->tool}, {"title", state.approval->title}, {"detail", state.approval->detail}, {"subject", state.approval->subject}};
                event("task", data);
            } else if (operation == "task-allow" || operation == "task-deny") {
                background::decide(get("id"), get("request"), operation == "task-allow", home);
                event("task.decision", {{"id", get("id")}, {"request", get("request")}, {"allowed", operation == "task-allow"}});
            } else {
                background::cancel(get("id"), home);
                event("task.cancel", {{"id", get("id")}});
            }
            return 0;
        }
        // exec works in the current folder when --workspace is left out (§14).
        if (operation == "exec" && !values.count("workspace")) values["workspace"] = fs::current_path().string();
        const Workspace workspace(get("workspace"));

        if (operation == "map") {
            const std::string query = get("query");
            const MapResult result = repository_map::query(workspace, query, ".", 32, cancel);
            json matches = json::array();
            for (const MapMatch& match : result.matches) matches.push_back({{"path", match.path}, {"line", match.line}, {"kind", match.kind}, {"name", match.name}, {"text", match.text}});
            event("map.result", {{"query", query}, {"files", result.files}, {"partial", result.partial}, {"matches", matches}});
            return 0;
        }
        if (operation == "review") {
            std::string prompt;
            if (values.count("prompt-file")) {
                std::ifstream file(values["prompt-file"], std::ios::binary);
                if (!file) throw Error("The prompt file could not be read.");
                std::ostringstream content;
                content << file.rdbuf();
                prompt = content.str();
            } else {
                prompt = get("prompt");
            }
            const std::string path = get("path");
            if (!workspace.exists(path)) throw Error(path + " is not a file in the project.");
            std::unique_ptr<OpenAIClient> owned;
            if (!model) {
                owned = std::make_unique<OpenAIClient>(ModelEndpoint{validated_endpoint(get("endpoint")), get("model"), ""});
                model = owned.get();
            }
            // The review pass reads what a session changed; here that is the one file, against the stated intent.
            Session reading;
            reading.workspace = workspace.root();
            Turn turn;
            turn.request = prompt;
            turn.changes.push_back(FileChange{path, std::nullopt, workspace.read(path)});
            reading.turns.push_back(turn);
            const ReviewFindings found = review::findings(reading, workspace, *model, cancel);
            json findings = json::array();
            for (const ReviewComment& item : found.comments) findings.push_back({{"line", item.line}, {"quote", item.quote}, {"problem", item.note}});
            event("review.result", {{"path", path}, {"dropped", found.dropped}, {"findings", findings}});
            return found.comments.empty() ? 0 : 2;
        }
        if (operation == "browse") {
            std::string prompt;
            if (values.count("prompt-file")) {
                std::ifstream file(values["prompt-file"], std::ios::binary);
                if (!file) throw Error("The prompt file could not be read.");
                std::ostringstream content;
                content << file.rdbuf();
                prompt = content.str();
            } else {
                prompt = get("prompt");
            }
            std::unique_ptr<OpenAIClient> owned;
            if (!model) {
                owned = std::make_unique<OpenAIClient>(ModelEndpoint{validated_endpoint(get("endpoint")), get("model"), ""});
                model = owned.get();
            }
            // The answer is checked in a context of its own, with a picture of the page when the model reads images.
            const bool picture = owned && abilities::read_server(owned->endpoint()).reads_images();
            const BrowseOutcome outcome = browse::run(workspace, values.count("page") ? values["page"] : "index.html", prompt, *model, 12, cancel, values.count("no-review") ? nullptr : model, picture);
            json data = {{"completed", outcome.completed}, {"answer", outcome.answer}, {"steps", outcome.steps}, {"errors", outcome.errors}, {"turns", outcome.turns}};
            if (outcome.reviewed) data["supported"] = outcome.supported;
            if (!outcome.review.empty()) data["review"] = outcome.review;
            event("browser.result", data);
            return outcome.completed ? 0 : 2;
        }
        if (operation == "serve") {
            const std::string name = get("workflow");
            const int port = whole("port");
            preview::DevServer server(workspace, name, port, cancel);
            event("server.ready", {{"workflow", name}, {"port", port}, {"address", server.address()}});
            const std::string page = values.count("page") ? values["page"] : "";
            json fetched = {{"address", server.address() + page}};
            const std::optional<std::string> body = preview::fetch(port, "/" + page);
            if (body) {
                fetched["bytes"] = body->size();
                const size_t open = to_lower(*body).find("<title"), start = open == std::string::npos ? open : body->find('>', open), end = start == std::string::npos ? start : body->find('<', start);
                fetched["title"] = end == std::string::npos ? "" : trim(body->substr(start + 1, end - start - 1));
            } else {
                fetched["error"] = "The server listened, but the page could not be fetched.";
            }
            event("page.result", fetched);
            event("server.output", {{"output", server.output()}});
            return body ? 0 : 2;
        }
        if (operation == "worktree") {
            const ProjectChoices choices(workspace.root(), get("destination"), data_home());
            const std::string made = experiments::create_worktree(workspace, get("destination"), get("branch"));
            choices.give(made);
            event("worktree.created", {{"path", made}});
            return 0;
        }
        if (operation == "git-status") {
            if (!git_state::is_repository(workspace.root())) {
                event("git.status", {{"repository", false}, {"output", ""}});
                return 0;
            }
            const auto [code, said] = git_state::status_text(workspace.root(), cancel);
            event("git.status", {{"repository", true}, {"exit", code}, {"output", said}});
            return code == 0 ? 0 : 2;
        }
        if (operation == "symbol") {
            const std::string path = get("path"), mode = get("mode");
            const int line = whole("line"), column = whole("column");
            std::string report;
            if (symbols::handles(path)) {
                report = symbols::query(workspace, path, line, column, mode, cancel);
            } else {
                const std::string extension = fs::path(path).extension().string();
                const std::optional<LanguageServer> server = language_servers::server_for(extension.empty() ? "" : extension.substr(1), data_home(), workspace.root());
                const std::string unread = server ? "" : language_servers::problem();
                if (!server) throw Error("No language server for " + (extension.empty() ? std::string("this file") : extension + " files") + " was found on this computer." + (unread.empty() ? "" : " " + unread));
                // A language server may run the project's build, and a script has nobody to ask, so it only runs sandboxed.
                if (!shell::sandbox_available()) throw Error(server->name + " is only started inside the sandbox here, and the sandbox is unavailable.");
                report = language_servers::query(workspace, *server, path, line, column, mode, true, cancel);
            }
            event("symbol.result", {{"path", path}, {"line", line}, {"column", column}, {"mode", mode}, {"report", report}});
            return 0;
        }

        std::string prompt;
        if (values.count("prompt-file")) {
            std::ifstream file(values["prompt-file"], std::ios::binary);
            if (!file) throw Error("The prompt file could not be read.");
            std::ostringstream content;
            content << file.rdbuf();
            prompt = content.str();
        } else if (values.count("prompt")) {
            prompt = values["prompt"];
        } else if (!positional.empty() && positional != "-") {
            prompt = positional;
        } else if (positional == "-" || !isatty(0)) {
            std::ostringstream content;
            content << std::cin.rdbuf();
            prompt = content.str();
        }
        if (trim(prompt).empty()) throw Error("Give a prompt: mason exec \"what to do\", --prompt, --prompt-file or stdin.");
        std::optional<json> schema;
        if (values.count("output-schema")) {
            std::ifstream file(values["output-schema"], std::ios::binary);
            if (!file) throw Error("The output schema file could not be read.");
            std::ostringstream content;
            content << file.rdbuf();
            schema = outside_json(content.str());
            if (schema->is_discarded() || !schema->is_object()) throw Error("The output schema is not a JSON object.");
            prompt += "\n\nEnd with a final answer that is only a JSON value following this JSON Schema, with no other text:\n" + schema->dump(2);
        }
        const fs::path profile = values.count("profile") ? fs::absolute(values["profile"]).lexically_normal() : data_home() / "cli-runs" / new_id();
        // Compared as real paths, so a link cannot hide a journal inside the project. The journal may not exist yet.
        std::error_code ignored;
        const std::string real = fs::weakly_canonical(profile, ignored).string(), root = fs::weakly_canonical(workspace.root(), ignored).string();
        if (((real.empty() ? profile.string() : real) + "/").rfind((root.empty() ? workspace.root() : root) + "/", 0) == 0) throw Error("Keep the journal outside the project.");
        std::unique_ptr<OpenAIClient> owned;
        if (!model) {
            if (values.count("endpoint") != values.count("model")) throw Error("Use --endpoint and --model together.");
            std::optional<ModelEndpoint> chosen;
            if (values.count("endpoint")) {
                chosen = ModelEndpoint{validated_endpoint(values["endpoint"]), values["model"], ""};
            } else {
                // The same model interactive mason uses: the last one chosen, else the first server running.
                chosen = Preferences::load().last_endpoint;
                if (!chosen) {
                    const std::vector<RunningServer> servers = detect_servers();
                    if (!servers.empty()) chosen = servers[0].endpoint;
                }
                if (!chosen) throw Error("No model is running. Start one with mason, or give --endpoint URL --model ID.");
                values["model"] = chosen->model;
            }
            owned = std::make_unique<OpenAIClient>(*chosen);
            model = owned.get();
        }
        trust_folder(workspace, data_home());
        const Permission level = automatic ? Permission::Auto : edits_only ? Permission::WorkspaceEdits : Permission::ReadOnly;
        SessionStore store(profile);
        std::optional<Session> session;
        if (values.count("resume")) {
            for (const Session& item : store.sessions_in(workspace.root())) {
                if (item.id == values["resume"]) session = item;
            }
            if (session) session = store.open(session->id);
            if (!session) throw Error("No session " + values["resume"] + " for this project in that journal.");
            session->permission = level;
        } else {
            session = store.create(workspace.root(), level);
        }
        session->ask_only = level == Permission::ReadOnly;
        // Images given with -i travel with the request.
        for (const std::string& image : images) {
            std::ifstream file(image, std::ios::binary);
            if (!file || documents::kind_of(image) != "image") throw Error(image + " is not an image Mason can read (png, jpg, gif or webp).");
            std::ostringstream content;
            content << file.rdbuf();
            session->pending_images.push_back(documents::data_url(image, content.str()));
        }
        event("run.started", {{"id", session->id}, {"workspace", workspace.root()}, {"profile", profile.string()}, {"model", values.count("model") ? values["model"] : ""}, {"mode", automatic ? "build" : edits_only ? "edits" : "ask"}});
        if (const std::string unread = Agent::rules_unread(*session, data_home()); !unread.empty()) std::cerr << unread << std::endl;
        std::atomic<int> approvals_unavailable{0};
        bool left_out = false;
        Agent agent(store, *model,
                    [&](const ApprovalRequest& request) {
                        ++approvals_unavailable;
                        event("approval.required", {{"tool", request.tool}, {"title", request.title}, {"subject", request.subject}});
                        return false;
                    },
                    [&](const AgentEvent& change) {
                        if (change.kind == AgentEvent::Kind::Check && change.state == kNoteState && change.text == trust::kLeftOut) {
                            left_out = true;
                            std::cerr << trust::kLeftOut << std::endl;
                        }
                        if (change.kind == AgentEvent::Kind::Check && change.state == kNoteState && (starts_with(change.text, workflows::kLeftOut) || starts_with(change.text, language_servers::kNamedServers))) std::cerr << change.text << std::endl;
                        if (change.kind != AgentEvent::Kind::ActivityFinished) return;
                        event("tool.result", {{"tool", change.activity.tool}, {"subject", change.activity.subject}, {"state", change.activity.state}, {"result", change.activity.result}});
                    }, data_home());
        {
            const Preferences chosen = Preferences::load();
            // mason exec (§1): no step limit unless the user saved one, or gives --max-steps N.
            agent.action_limit = Agent::step_limit(chosen.step_limit);
            for (const char* option : {"thinking", "reasoning"}) {
                if (!values.count(option)) continue;
                const std::optional<std::string> level = thinking::parse(values.at(option));
                if (!level) throw Error(std::string("--") + option + ": " + thinking::kUsage);
                session->reasoning = *level;
            }
            if (values.count("max-steps")) {
                const std::string given = trim(values["max-steps"]);
                if (given.empty() || given.size() > 3 || given.find_first_not_of("0123456789") != std::string::npos || std::stoi(given) < Agent::kMinActionLimit || std::stoi(given) > Agent::kMaxActionLimit) throw Error("--max-steps takes a number from 1 to 500.");
                agent.action_limit = std::stoi(given);
            }
            agent.time_limit = Agent::time_limit_for(chosen.time_limit_minutes);
            agent.unattended = true;
        }
        agent.run(*session, prompt, cancel);
        std::string answer = session->turns.empty() ? "" : session->turns.back().answer;
        bool follows = true;
        json output;
        std::vector<std::string> wrong;
        if (schema) {
            // The final answer is checked against the schema; a wrong one gets one request to fix it.
            auto judge = [&] {
                output = json_schema::parse_answer(answer);
                wrong = output.is_discarded() ? std::vector<std::string>{"the final answer is not JSON"} : json_schema::problems(output, *schema);
                return wrong.empty();
            };
            follows = judge();
            if (!follows && session->state == "Completed") {
                event("output.retry", {{"problems", wrong}});
                agent.run(*session, "Your final answer does not follow the JSON Schema: " + join(wrong, "; ") + ". Reply with only the corrected JSON value.", cancel);
                answer = session->turns.empty() ? "" : session->turns.back().answer;
                follows = judge();
            }
        }
        if (const auto error = store.take_write_error(session->id); !error.empty()) throw Error(error);
        json finished = {{"id", session->id}, {"state", session->state}, {"detail", session->detail}, {"answer", answer}};
        if (schema) {
            if (follows) finished["output"] = output;
            else finished["output_error"] = "The final answer does not follow the schema: " + join(wrong, "; ");
        }
        if (values.count("output-last-message")) {
            std::ofstream file(values["output-last-message"], std::ios::binary | std::ios::trunc);
            if (!file) throw Error("The -o file could not be written.");
            file << (schema && follows ? finished["output"].dump(2) : answer);
        }
        std::vector<std::string> paths;
        if (!session->turns.empty()) for (const auto& change : session->turns.back().changes)
            if (change.by_command) paths.push_back(change.path);
        event("run.checks", {{"approvalsUnavailable", approvals_unavailable.load()}, {"verification", session->verification}, {"leftOut", left_out ? json(trust::kLeftOut) : json()}, {"paths", paths}});
        event("run.finished", finished);
        return session->state == "Completed" && follows && (!fail_on_approval || approvals_unavailable == 0) ? 0 : 2;
    } catch (const std::exception& error) {
        event("error", {{"message", error.what()}});
        return 1;
    }
}

}  // namespace mason::script
