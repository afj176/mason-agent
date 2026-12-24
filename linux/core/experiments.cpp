#include "experiments.hpp"

#include "git_state.hpp"
#include "patch_places.hpp"
#include "project_choices.hpp"
#include "shell.hpp"
#include "saved_file.hpp"
#include "rx.hpp"

#include <fstream>
#include <set>

namespace mason::experiments {

namespace {

struct Removed {
    fs::path path;
    ~Removed() { std::error_code ignored; fs::remove(path, ignored); fs::remove(path.string() + ".lock", ignored); }
};

/// The tree of everything in the checkout now, built in a private index so the user's own index is untouched. Only what
/// Git calls changed is read, and a Git LFS file that is what its pointer names stays the pointer.
std::string snapshot(const Workspace& workspace, own_git::Use use = own_git::Use::Look) {
    const git_state::Status status = git_state::read_status(workspace.root());
    std::vector<std::string> known;
    for (const git_state::Dirty& file : status.files) {
        if (!file.base.empty()) known.push_back(file.path);
    }
    const std::vector<std::string> same = git_state::same_as_pointer(workspace.root(), "HEAD", known);
    const std::set<std::string> left(same.begin(), same.end());
    std::string there, gone;
    for (const git_state::Dirty& file : status.files) {
        if (left.count(file.path)) continue;
        std::error_code ignored;
        const fs::file_status found = fs::symlink_status(fs::path(workspace.root()) / file.path, ignored);
        // A repository in the project is listed as a folder, with a slash at its end.
        (fs::is_regular_file(found) || fs::is_symlink(found) || ends_with(file.path, "/") ? there : gone) += file.path + '\0';
    }
    const Removed index{fs::temp_directory_path() / ("mason-index-" + new_id())};
    git(workspace, {"read-tree", "HEAD"}, {.index = index.path.string()});
    // First what is gone: a folder may be in its place by now, with files in it that the repository ignores. One that was only
    // staged is no file that HEAD knows.
    if (!gone.empty()) git(workspace, {"update-index", "--force-remove", "-z", "--stdin"}, {.input = gone, .index = index.path.string()});
    // None of these is ignored, or Git would not list it; "--force" is for one the user added all the same.
    if (!there.empty()) git(workspace, {"add", "--force", "--pathspec-from-file=-", "--pathspec-file-nul"}, {.use = use, .input = there, .index = index.path.string()});
    return trim(git(workspace, {"write-tree"}, {.index = index.path.string()}));
}

std::string real(const std::string& path) {
    std::error_code ignored;
    const fs::path resolved = fs::weakly_canonical(path, ignored);
    return resolved.empty() ? path : resolved.string();
}

constexpr const char* kExperiments = "The list of experiments";

std::vector<Experiment> experiments_from(const json& saved) {
    std::vector<Experiment> all;
    for (const json& item : saved_file::list(saved)) {
        all.push_back({item.at("name").get<std::string>(), item.value("parent", ""), item.at("path").get<std::string>(), item.value("branch", ""), item.value("revision", ""),
                       static_cast<std::time_t>(item.value("created", 0LL))});
    }
    return all;
}

std::vector<Experiment> to_change(const fs::path& home) { return saved_file::to_change(home / "experiments.json", kExperiments, experiments_from); }

void save(const std::vector<Experiment>& all, const fs::path& home) {
    json list = json::array();
    for (const Experiment& item : all) {
        list.push_back({{"name", item.name}, {"parent", item.parent}, {"path", item.path}, {"branch", item.branch}, {"revision", item.revision}, {"created", static_cast<long long>(item.created)}});
    }
    saved_file::write(home / "experiments.json", list.dump(2), kExperiments, experiments_from);
}

bool same(const Experiment& a, const Experiment& b) { return a.parent == b.parent && a.name == b.name && a.path == b.path; }

}  // namespace

std::string fingerprint(const std::string& text) {
    uint64_t hash = 0xcbf29ce484222325ULL;
    for (unsigned char byte : text) { hash ^= byte; hash *= 0x00000100000001b3ULL; }
    static const char* digits = "0123456789abcdef";
    std::string name;
    do { name.insert(name.begin(), digits[hash & 15]); hash >>= 4; } while (hash != 0);
    return name.size() > 8 ? name.substr(name.size() - 8) : name;
}

std::string git(const Workspace& workspace, const std::vector<std::string>& arguments, const own_git::Call& call, bool identity) {
    std::vector<std::string> line = {"-c", "commit.gpgsign=false"};
    if (identity) line.insert(line.end(), {"-c", "user.name=Mason Experiment", "-c", "user.email=mason@localhost"});
    line.insert(line.end(), arguments.begin(), arguments.end());
    return own_git::ask(workspace.root(), line, call);
}

const char* const kUsage =
    "/experiment                       List this project's experiments and what each has changed\n"
    "/experiment new NAME              Copy the project as it stands into a worktree beside it (PROJECT-NAME, branch mason/NAME)\n"
    "/experiment diff NAME [PATH]      The files an experiment changed, or one file's hunks with their ids\n"
    "/experiment apply NAME PATH ID    Apply one hunk to this project (or \"all\" for every hunk of the file)\n"
    "/experiment forget NAME           Drop the record; the worktree and branch are left for you to remove";

std::string create_worktree(const Workspace& project, const std::string& destination, const std::string& branch, const std::string& revision) {
    if (revision != "HEAD" && !rx::regex_match(revision, rx::regex("(?:[0-9a-f]{40}|[0-9a-f]{64})"))) throw Error("Invalid base revision.");
    if (!rx::regex_match(branch, rx::regex(R"(\w[\w/-]{0,100})")) || branch.find("..") != std::string::npos || branch.find("//") != std::string::npos || branch.back() == '/') {
        throw Error("Use a new Git branch name.");
    }
    const fs::path target = fs::absolute(destination).lexically_normal();
    if (!fs::is_directory(target.parent_path())) throw Error("The folder that would hold the worktree does not exist.");
    const std::string place = real(target.parent_path().string()) + "/" + target.filename().string(), root = real(project.root());
    if (fs::exists(place) || place == root || (place + "/").rfind(root + "/", 0) == 0 || (root + "/").rfind(place + "/", 0) == 0) {
        throw Error("Choose a new worktree path outside the project.");
    }
    git(project, {"worktree", "add", "-b", branch, "--", place, revision});
    git_state::fill_pointers(place);
    return real(place);
}

std::vector<Experiment> load(const fs::path& home) { return saved_file::read(home / "experiments.json", kExperiments, experiments_from); }

std::vector<Experiment> list(const Workspace& workspace, const fs::path& home) {
    const std::string root = real(workspace.root());
    std::vector<Experiment> mine;
    for (const Experiment& item : load(home)) {
        if (item.parent == root && fs::exists(item.path)) mine.push_back(item);
    }
    return mine;
}

Experiment capture(const Workspace& workspace, const std::string& name, const std::string& branch, const std::string& destination) {
    const std::string root = real(workspace.root());
    if (!git_state::is_repository(root)) throw Error("This project is not a Git repository.");
    const std::string head = trim(git(workspace, {"rev-parse", "HEAD"}));
    const std::string tree = snapshot(workspace);
    if (snapshot(workspace) != tree || trim(git(workspace, {"rev-parse", "HEAD"})) != head) throw Error("The project changed while it was being copied. Try again.");
    Experiment experiment;
    experiment.name = name;
    experiment.parent = root;
    experiment.branch = branch;
    experiment.revision = trim(git(workspace, {"commit-tree", tree, "-p", head, "-m", "Mason starting state"}));
    experiment.path = create_worktree(workspace, destination, experiment.branch, experiment.revision);
    experiment.created = std::time(nullptr);
    return experiment;
}

void discard(const Experiment& experiment) {
    const Workspace parent(experiment.parent);
    if (!rx::regex_match(experiment.branch, rx::regex(R"(mason/[\w/-]{1,100})"))) throw Error("Only a branch Mason made (mason/...) is removed this way.");
    std::error_code ignored;
    // Twice: a command that runs in the project right now may have it locked (sandbox_git.cpp).
    if (fs::exists(experiment.path, ignored)) git(parent, {"worktree", "remove", "--force", "--force", experiment.path});
    else git(parent, {"worktree", "prune"});
    git(parent, {"branch", "-D", experiment.branch});
}

std::pair<int, int> counts(const std::string& patch) {
    int added = 0, removed = 0;
    for (const std::string& line : split(patch, '\n')) {
        if (starts_with(line, "+++") || starts_with(line, "---")) continue;
        if (starts_with(line, "+")) added++;
        else if (starts_with(line, "-")) removed++;
    }
    return {added, removed};
}

Experiment fork(const Workspace& workspace, const std::string& name, const fs::path& home) {
    if (!rx::regex_match(name, rx::regex("[A-Za-z0-9][A-Za-z0-9_-]{0,40}"))) throw Error("Name the experiment with letters, digits, - or _ (up to 41 characters).");
    const std::string root = real(workspace.root());
    std::vector<Experiment> all = to_change(home);
    for (const Experiment& item : all) {
        if (item.parent == root && to_lower(item.name) == to_lower(name)) throw Error("This project already has an experiment named " + name + ".");
    }
    if (!git_state::is_repository(root)) throw Error("Experiments need a Git repository, and this project is not one.");
    const std::string place = (fs::path(root).parent_path() / (fs::path(root).filename().string() + "-" + name)).string();
    const ProjectChoices choices(root, place, home);
    const Experiment experiment = capture(workspace, name, "mason/" + name, place);
    choices.give(experiment.path);
    all.push_back(experiment);
    save(all, home);
    return experiment;
}

std::vector<std::string> changed(const Experiment& experiment, own_git::Use use) {
    const Workspace fork(experiment.path);
    const std::string tree = snapshot(fork, use);
    return split(git(fork, {"diff", "--no-ext-diff", "--no-textconv", "--no-renames", "--name-only", "-z", experiment.revision, tree, "--"}), '\0', false);
}

namespace {
/// Everything the experiment changed in one file, as Git writes it.
std::string whole_diff(const Experiment& experiment, const std::string& path, own_git::Use use = own_git::Use::Look) {
    const Workspace fork(experiment.path);
    bool outside = !path.empty() && path[0] == '/';
    for (const std::string& part : split(path, '/')) outside = outside || part == "..";
    if (outside || path.empty()) throw Error("Name a file inside the experiment.");
    const std::string tree = snapshot(fork, use);
    const std::string diff = git(fork, {"diff", "--no-color", "--no-ext-diff", "--no-textconv", "--no-renames", "--binary", experiment.revision, tree, "--", path});
    // When a file takes a folder's place, or a folder a file's, Git goes on with what is in the folder. A file that became a
    // link, or a link that became a file, comes in two parts of one name.
    const std::string name = diff.substr(0, diff.find('\n') + 1);
    size_t next = diff.find("\ndiff --git ");
    while (next != std::string::npos && diff.compare(next + 1, name.size(), name) == 0) next = diff.find("\ndiff --git ", next + 1);
    return next == std::string::npos ? diff : diff.substr(0, next + 1);
}
}  // namespace

std::vector<ExperimentHunk> hunks(const Experiment& experiment, const std::string& path, own_git::Use use) {
    const std::string diff = whole_diff(experiment, path, use);
    std::vector<ExperimentHunk> found;
    if (diff.empty()) return found;
    if (patch_places::one_piece(diff)) {
        found.push_back({fingerprint(diff), "Whole file · " + path, diff});
        return found;
    }
    const std::vector<size_t> starts = patch_places::starts(diff);
    const std::string header = diff.substr(0, starts[0]);
    for (size_t i = 0; i < starts.size(); i++) {
        const size_t end = i + 1 < starts.size() ? starts[i + 1] : diff.size();
        const std::string patch = header + diff.substr(starts[i], end - starts[i]);
        const size_t line_end = diff.find('\n', starts[i]);
        found.push_back({fingerprint(patch), diff.substr(starts[i], (line_end == std::string::npos ? diff.size() : line_end) - starts[i]), patch});
    }
    return found;
}

namespace {

/// One file of the experiment and its place in the project.
struct Place {
    std::string path;
    const Workspace &fork, &parent;
    fs::path source, target;
    std::string was;            ///< Git's name for what the file was when the experiment began; empty when it was none.
    bool plain = false;         ///< A file on both sides, or none, and no link is or was in its place or on the way to it.
    bool made = false;          ///< The experiment has the file.

    Place(const Experiment& experiment, const Workspace& fork, const Workspace& parent, const std::string& path)
        : path(path), fork(fork), parent(parent), source(fs::path(fork.root()) / path), target(fs::path(parent.root()) / path) {
        std::error_code failure;
        // Nothing is read or written by way of a link to a folder.
        const auto no_link = [&](const fs::path& file) {
            return (is(file, fs::file_type::regular) || is(file, fs::file_type::directory) || is(file, fs::file_type::not_found)) && fs::weakly_canonical(file.parent_path(), failure) == file.parent_path();
        };
        // What it was: "100644 blob ID<tab>path". A folder or a link was no file.
        const std::string listed = git(fork, {"ls-tree", "-z", "--full-tree", experiment.revision, "--", path});
        const std::vector<std::string> about = split(listed.substr(0, listed.find('\t')), ' ');
        const bool link = about[0] == "120000";
        if (about.size() == 3 && about[1] == "blob" && !link) was = about[2];
        plain = !link && no_link(source) && no_link(target);
        made = is(source, fs::file_type::regular);
    }

    static bool is(const fs::path& file, fs::file_type type) {
        std::error_code failure;
        return fs::symlink_status(file, failure).type() == type;
    }
    bool there() const { return is(target, fs::file_type::regular); }
    /// Whether the project still has the file as the experiment found it, compared the way Git compares: other line endings
    /// alone are no change.
    bool as_found() const { return !was.empty() && trim(git(parent, {"hash-object", "--path=" + path, "--", path})) == was; }
    void check_readable() const {
        if ((made && !std::ifstream(source)) || (there() && !std::ifstream(target))) throw Error(path + " can't be read, so nothing was changed.");
    }
    /// The file keeps the project's mode, unless the experiment made it runnable or no longer so.
    void take_mode(const std::string& diff) const {
        const bool runs = diff.find("\nnew mode 100755\n") != std::string::npos;
        if (!runs && diff.find("\nnew mode 100644\n") == std::string::npos) return;
        std::error_code failure;
        fs::permissions(target, fs::perms::owner_exec | fs::perms::group_exec | fs::perms::others_exec, runs ? fs::perm_options::add : fs::perm_options::remove, failure);
        if (failure) throw Error(path + " could not be written.");
    }
    void write(const std::string& text) const {
        std::error_code failure;
        const fs::file_status was_there = fs::status(target, failure);
        try {
            write_file_atomic(target, text);
        } catch (const std::exception&) {
            throw Error(path + " could not be written.");
        }
        if (fs::exists(was_there)) fs::permissions(target, was_there.permissions(), failure);
    }
};

/// Whether the project has what the run made in a link's place: the same link, the same file, or neither of them.
bool has_already(const Place& place, const std::string& diff) {
    if (diff.find(" 160000\n") != std::string::npos) return false;  // a submodule, which is a folder
    std::error_code failure;
    const bool link = Place::is(place.source, fs::file_type::symlink), there = Place::is(place.target, fs::file_type::symlink);
    if (link != there || place.made != place.there()) return false;
    if (link) return fs::read_symlink(place.source, failure) == fs::read_symlink(place.target, failure);
    return !place.made || read_file(place.source) == read_file(place.target);
}

/// Takes a plain file over byte for byte, whatever its encoding, when the project does not have it or still has it as the
/// experiment found it. False when it changed in the project: then it depends on whether the changes fit.
bool take_over(const Place& place, const std::string& diff) {
    std::error_code failure;
    if (Place::is(place.target, fs::file_type::directory)) {
        // The file is gone already, or the folder that was here has to make room for it.
        if (!place.made) return true;
        if (!fs::is_empty(place.target, failure) || !fs::remove(place.target, failure)) throw Error(place.path + " · a folder with other files is in its place, so nothing was changed.");
    }
    place.check_readable();
    const bool there = place.there();
    const bool same = place.made == there && (!place.made || (fs::file_size(place.source) == fs::file_size(place.target) && read_file(place.source) == read_file(place.target)));
    if (!same && there && !place.as_found()) return false;
    if (!same && !place.made) {
        if (!fs::remove(place.target, failure)) throw Error(place.path + " could not be deleted.");
        // The folders it leaves empty go with it, as Git does it.
        for (fs::path folder = place.target.parent_path(); folder != fs::path(place.parent.root()) && fs::is_empty(folder, failure) && fs::remove(folder, failure);) folder = folder.parent_path();
    } else if (!same) {
        fs::create_directories(place.target.parent_path(), failure);
        if (!git_state::copy_into(place.source, place.target)) throw Error(place.path + " could not be written.");
    }
    place.take_mode(diff);
    return true;
}

}  // namespace

void apply(const Experiment& experiment, const std::string& path, const std::string& id) {
    std::optional<ExperimentHunk> chosen;
    for (const ExperimentHunk& hunk : hunks(experiment, path)) {
        if (hunk.id == id) chosen = hunk;
    }
    if (!chosen) throw Error("The experiment changed, or there is no hunk " + id + " in " + path + ". Read the diff again.");
    const Workspace fork(experiment.path), parent(experiment.parent);
    const Place place(experiment, fork, parent, path);
    if (!place.plain || patch_places::one_piece(chosen->patch)) return apply_file(experiment, path);
    place.check_readable();
    std::optional<std::string> text;
    if (place.there()) text = patch_places::applied(chosen->patch, read_file(place.target), place.as_found());
    if (!text) throw Error("The hunk does not fit the project as it is now, so nothing was changed.");
    place.write(*text);
}

void apply_file(const Experiment& experiment, const std::string& path) {
    const Workspace fork(experiment.path), parent(experiment.parent);
    const std::string left = ", so its changes do not fit and nothing was changed.";
    const Error differs(path + " changed in the project since" + left);
    // A Git LFS file is copied as it is: the repository holds only a pointer to it, and that is no text a patch could change.
    for (const auto& [name, began] : git_state::pointed(fork.root(), experiment.revision, {path})) {
        const fs::path source = fork.resolve(path), target = parent.resolve(path);
        if (!git_state::is_original(target, began)) throw differs;
        if (!fs::exists(source)) parent.remove(path);
        else if (!git_state::copy_into(source, target)) throw Error(path + " could not be written.");
        return;
    }
    const std::string diff = whole_diff(experiment, path);
    if (diff.empty()) throw Error(path + " has no changes to apply.");
    const Place place(experiment, fork, parent, path);
    if (!place.plain) {
        // A link or a submodule: Git puts it in place.
        if (has_already(place, diff)) return;
        try {
            git(parent, {"apply", "--check", "--whitespace=nowarn", "-"}, {.input = diff});
        } catch (const Error&) {
            throw differs;
        }
        git(parent, {"apply", "--whitespace=nowarn", "-"}, {.input = diff});
        return;
    }
    if (take_over(place, diff)) return;
    std::optional<std::string> text;
    if (place.made && !place.was.empty()) text = patch_places::applied(diff, read_file(place.target), false);
    if (!text) {
        // The folder's file is not what the repository holds then, whether or not it changed.
        if (git_state::filtered(parent.root(), path)) throw Error(path + " goes through a Git filter" + left);
        throw differs;
    }
    place.write(*text);
    place.take_mode(diff);
}

std::string command(const std::string& rest, const Workspace& workspace, const fs::path& home) {
    const std::vector<std::string> words = split(trim(rest), ' ', false);
    const std::string verb = words.empty() ? "list" : to_lower(words[0]);
    if (verb == "new" || verb == "forget") to_change(home);  // a change is refused in the words for one
    const std::vector<Experiment> all = list(workspace, home);
    auto named = [&](size_t at) -> Experiment {
        const std::string name = at < words.size() ? words[at] : "";
        for (const Experiment& item : all) {
            if (to_lower(item.name) == to_lower(name)) return item;
        }
        throw Error("No experiment named " + name + " in this project. /experiment lists them.");
    };
    auto joined = [&](size_t from, size_t to) {
        std::string text;
        for (size_t i = from; i < to; i++) text += (i > from ? " " : "") + words[i];
        return text;
    };
    if (verb == "list") {
        if (all.empty()) return "No experiments. /experiment new NAME copies this project, as it stands, into a worktree beside it.";
        std::string text;
        for (const Experiment& item : all) {
            std::vector<std::string> files;
            try { files = changed(item); } catch (const std::exception&) {}
            const std::vector<std::string> shown(files.begin(), files.begin() + static_cast<std::ptrdiff_t>(std::min<size_t>(8, files.size())));
            text += (text.empty() ? "" : "\n") + item.name + "  ·  " + item.path + "  ·  " + std::to_string(files.size()) + (files.size() == 1 ? " file changed" : " files changed") +
                    (files.empty() ? "" : ": " + join(shown, ", ") + (files.size() > 8 ? ", …" : ""));
        }
        return text;
    }
    if (verb == "new") {
        if (words.size() != 2) throw Error("Use /experiment new NAME.");
        const Experiment made = fork(workspace, words[1], home);
        return "Started the experiment " + made.name + " in " + made.path + " on the branch " + made.branch + ", from this project as it stands.\nWork on it with: mason --workspace " + shell::quote(made.path);
    }
    if (verb == "diff") {
        const Experiment experiment = named(1);
        if (words.size() == 2) {
            const std::vector<std::string> files = changed(experiment);
            return files.empty() ? experiment.name + " has changed nothing yet." : experiment.name + " changed:\n" + join(files, "\n") + "\n/experiment diff " + experiment.name + " PATH shows a file's hunks.";
        }
        const std::string path = joined(2, words.size());
        const std::vector<ExperimentHunk> found = hunks(experiment, path);
        if (found.empty()) return experiment.name + " has not changed " + path + ".";
        std::string text;
        for (const ExperimentHunk& hunk : found) text += "hunk " + hunk.id + "  " + hunk.title + "\n" + (hunk.patch.size() > 6000 ? utf8_prefix(hunk.patch, 6000) : hunk.patch) + "\n";
        return text + "Apply one with /experiment apply " + experiment.name + " " + path + " ID.";
    }
    if (verb == "apply") {
        if (words.size() < 4) throw Error("Use /experiment apply NAME PATH ID.");
        const Experiment experiment = named(1);
        const std::string path = joined(2, words.size() - 1), id = words.back();
        if (to_lower(id) == "all") {
            const std::vector<ExperimentHunk> found = hunks(experiment, path);
            if (found.empty()) throw Error(experiment.name + " has not changed " + path + ".");
            apply_file(experiment, path);
            return "Applied " + std::to_string(found.size()) + (found.size() == 1 ? " hunk of " : " hunks of ") + path + " from " + experiment.name + " to this project.";
        }
        apply(experiment, path, id);
        return "Applied hunk " + id + " of " + path + " from " + experiment.name + " to this project.";
    }
    if (verb == "forget") {
        const Experiment experiment = named(1);
        std::vector<Experiment> kept;
        for (const Experiment& item : to_change(home)) {
            if (!same(item, experiment)) kept.push_back(item);
        }
        save(kept, home);
        return "Forgot " + experiment.name + ". Its worktree is still at " + experiment.path + "; remove it with: git worktree remove " + shell::quote(experiment.path);
    }
    return kUsage;
}

}  // namespace mason::experiments
