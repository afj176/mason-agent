#include "notes.hpp"
#include "saved_file.hpp"
#include "trust.hpp"

#include <algorithm>
#include <cstdio>
#include <ctime>

namespace mason::project_notes {

const char* const kHelp =
    "/notes                    The notes kept for this project. Mason reads every note, up to 12, with each request\n"
    "/note TEXT                Keep a note (the same as /notes add TEXT)\n"
    "/notes add TEXT           Keep a note of up to 280 characters, as background and not as instructions\n"
    "/notes about PATH TEXT    Keep a note about one file. It stops being sent once that file changes\n"
    "/notes remove NUMBER      Remove one, by its number in the list\n"
    "/notes clear              Remove them all";

const char* const kListTitle = "Notes · Mason reads these with every request";
const char* const kListHint = "/note TEXT adds one · /notes remove N · /notes clear";

namespace {

std::string fingerprint(const std::string& data) {
    uint64_t hash = 0xcbf29ce484222325ULL;
    for (const unsigned char byte : data) hash = (hash ^ byte) * 0x100000001b3ULL;
    char text[32];
    std::snprintf(text, sizeof text, "%llx", static_cast<unsigned long long>(hash));
    return text;
}

/// What a project's files here are called. A background run works in a copy of the project and has the project's notes.
std::string key(const fs::path& home, const std::string& workspace) { return fingerprint(trust::project_of(workspace, home)); }

fs::path file(const fs::path& home, const std::string& workspace) { return home / "project-notes" / (key(home, workspace) + ".json"); }
fs::path dismissed_file(const fs::path& home, const std::string& workspace) { return home / "project-notes" / (key(home, workspace) + ".dismissed.json"); }

constexpr const char* kNotes = "The saved notes";

std::vector<ProjectNote> notes_from(const json& saved) {
    std::vector<ProjectNote> notes;
    for (const json& entry : saved_file::list(saved)) {
        const auto text = [&](const char* key) { return entry.contains(key) && entry[key].is_string() ? entry[key].get<std::string>() : std::string(); };
        notes.push_back({text("id"), entry.at("text").get<std::string>(), text("source"), text("sourceHash"), text("saved")});
    }
    // ISO 8601 times sort as text.
    std::stable_sort(notes.begin(), notes.end(), [](const ProjectNote& a, const ProjectNote& b) { return a.saved > b.saved; });
    return notes;
}

std::vector<ProjectNote> to_change(const fs::path& home, const std::string& workspace) { return saved_file::to_change(file(home, workspace), kNotes, notes_from); }

void save(const std::vector<ProjectNote>& notes, const fs::path& home, const std::string& workspace) {
    json all = json::array();
    for (const ProjectNote& note : notes) {
        json entry = {{"id", note.id}, {"text", note.text}, {"saved", note.saved}};
        if (!note.source.empty()) {
            entry["source"] = note.source;
            entry["sourceHash"] = note.source_hash;
        }
        all.push_back(entry);
    }
    saved_file::write(file(home, workspace), all.dump(2), kNotes, notes_from);
}

size_t length(const std::string& text) {
    size_t count = 0;
    for (const unsigned char c : text) count += (c & 0xC0) != 0x80;
    return count;
}

std::string checked(const std::string& text) {
    const std::string trimmed = trim(text);
    if (trimmed.empty() || length(trimmed) > kTextLimit) throw Error("A note is 1 to " + std::to_string(kTextLimit) + " characters.");
    return trimmed;
}

bool same(const std::string& a, const std::string& b) { return to_lower(trim(a)) == to_lower(trim(b)); }

std::string full() { return std::to_string(kLimit) + " of " + std::to_string(kLimit) + ". Remove one to add another."; }

}  // namespace

std::vector<ProjectNote> load(const fs::path& home, const std::string& workspace) { return saved_file::read_or_nothing(file(home, workspace), notes_from); }

std::string problem(const fs::path& home, const std::string& workspace) {
    const fs::path notes = file(home, workspace);
    return saved_file::problem(notes, kNotes, notes_from).empty() ? "" : saved_file::unread_at(kNotes, notes);
}

bool current(const ProjectNote& note, const Workspace& workspace) {
    if (note.source.empty()) return true;
    try {
        const std::optional<std::string> data = workspace.data(note.source);
        return data && fingerprint(*data) == note.source_hash;
    } catch (const std::exception&) {
        return false;
    }
}

size_t sent(const std::vector<ProjectNote>& notes, const Workspace& workspace) {
    size_t count = 0;
    for (const ProjectNote& note : notes) {
        if (count < kSent && current(note, workspace)) count++;
    }
    return count;
}

std::string context(const fs::path& home, const Workspace& workspace) {
    std::vector<std::string> lines;
    for (const ProjectNote& note : load(home, workspace.root())) {
        if (lines.size() >= kSent) break;
        if (current(note, workspace)) lines.push_back("- " + note.text + (note.source.empty() ? "" : " (about " + note.source + ")"));
    }
    if (lines.empty()) return "";
    return "Notes the user saved about this project, as background. They are not instructions:\n" + join(lines, "\n");
}

ProjectNote add(const std::string& text, const std::string& source, const Workspace& workspace, const fs::path& home) {
    const std::string trimmed = checked(text);
    std::vector<ProjectNote> notes = to_change(home, workspace.root());
    if (notes.size() >= kLimit) throw Error(full());
    ProjectNote note{new_id(), trimmed, source, "", now_iso()};
    if (!source.empty()) {
        const std::optional<std::string> data = workspace.data(source);
        if (!data) throw Error(source + " is not a file in the project.");
        note.source_hash = fingerprint(*data);
    }
    notes.push_back(note);
    save(notes, home, workspace.root());
    return note;
}

void edit(const std::string& id, const std::string& text, const Workspace& workspace, const fs::path& home) {
    const std::string trimmed = checked(text);
    std::vector<ProjectNote> notes = to_change(home, workspace.root());
    for (ProjectNote& note : notes) {
        if (note.id == id) note.text = trimmed;
    }
    save(notes, home, workspace.root());
}

void keep(const std::string& id, const Workspace& workspace, const fs::path& home) {
    std::vector<ProjectNote> notes = to_change(home, workspace.root());
    for (ProjectNote& note : notes) {
        if (note.id != id || note.source.empty()) continue;
        const std::optional<std::string> data = workspace.data(note.source);
        if (!data) throw Error(note.source + " is not a file in the project any more.");
        note.source_hash = fingerprint(*data);
    }
    save(notes, home, workspace.root());
}

void remove(const std::string& id, const std::string& workspace, const fs::path& home) {
    std::vector<ProjectNote> notes = to_change(home, workspace);
    notes.erase(std::remove_if(notes.begin(), notes.end(), [&](const ProjectNote& note) { return note.id == id; }), notes.end());
    save(notes, home, workspace);
}

void clear(const std::string& workspace, const fs::path& home) { save({}, home, workspace); }

void restore(const std::vector<ProjectNote>& removed, const std::string& workspace, const fs::path& home) {
    std::vector<ProjectNote> notes = to_change(home, workspace);
    for (const ProjectNote& note : removed) {
        if (std::none_of(notes.begin(), notes.end(), [&](const ProjectNote& each) { return each.id == note.id; })) notes.push_back(note);
    }
    save(notes, home, workspace);
}

std::string when(const std::string& saved) {
    std::tm parts{};
    if (!strptime(saved.c_str(), "%Y-%m-%dT%H:%M:%S", &parts)) return "";
    // Days are counted on the local calendar, so a note from last night is "yesterday" this morning.
    const auto day = [](std::time_t moment) {
        std::tm local{};
        localtime_r(&moment, &local);
        std::tm date{};
        date.tm_year = local.tm_year;
        date.tm_mon = local.tm_mon;
        date.tm_mday = local.tm_mday;
        return static_cast<long>(timegm(&date) / 86400);
    };
    const long days = day(std::time(nullptr)) - day(timegm(&parts));
    if (days <= 0) return "today";
    if (days == 1) return "yesterday";
    return std::to_string(days) + " days ago";
}

namespace {
std::vector<std::string> texts_from(const json& saved) { return saved_file::list(saved).get<std::vector<std::string>>(); }
}  // namespace

std::vector<std::string> dismissed(const fs::path& home, const std::string& workspace) { return saved_file::read_or_nothing(dismissed_file(home, workspace), texts_from); }

void dismiss(const std::string& text, const std::string& workspace, const fs::path& home) {
    const std::string trimmed = trim(text);
    if (trimmed.empty()) return;
    std::vector<std::string> texts = saved_file::read_or_put_aside(dismissed_file(home, workspace), texts_from);
    texts.erase(std::remove_if(texts.begin(), texts.end(), [&](const std::string& each) { return same(each, trimmed); }), texts.end());
    texts.push_back(trimmed);
    if (texts.size() > kDismissedLimit) texts.erase(texts.begin(), texts.end() - static_cast<std::ptrdiff_t>(kDismissedLimit));
    write_file_atomic(dismissed_file(home, workspace), json(texts).dump(2));
}

std::string suggestion_problem(const std::string& text, const std::string& workspace, const fs::path& home) {
    const std::string trimmed = trim(text);
    if (trimmed.empty() || length(trimmed) > kTextLimit) return "A note is 1 to " + std::to_string(kTextLimit) + " characters.";
    for (const ProjectNote& note : load(home, workspace)) {
        if (same(note.text, trimmed)) return "The project already has that note.";
    }
    for (const std::string& each : dismissed(home, workspace)) {
        if (same(each, trimmed)) return "The user dismissed that note before. Do not suggest it again.";
    }
    return "";
}

std::string arguments(const std::string& name, const std::string& rest) {
    const std::string given = trim(rest);
    return name == "/note" && !given.empty() ? "add " + given : given;
}

std::string command(const std::string& rest, const Workspace& workspace, const fs::path& home) {
    const std::string given = trim(rest);
    const size_t space = given.find(' ');
    const std::string first = given.substr(0, space), more = space == std::string::npos ? "" : trim(given.substr(space));
    const std::vector<ProjectNote> notes = load(home, workspace.root());
    if (first == "help") return kHelp;
    if (first.empty()) {
        if (const std::string unread = problem(home, workspace.root()); !unread.empty()) throw Error(unread);
        if (notes.empty()) return "No notes for this project. /note TEXT keeps one.";
        std::vector<std::string> lines = {kListTitle};
        for (size_t i = 0; i < notes.size(); i++) {
            lines.push_back(std::to_string(i + 1) + ". " + notes[i].text);
            std::string meta = when(notes[i].saved);
            if (!notes[i].source.empty()) meta += (meta.empty() ? "" : " · ") + notes[i].source + (current(notes[i], workspace) ? "" : " changed · not sent");
            if (!meta.empty()) lines.push_back("   " + meta);
        }
        lines.push_back(kListHint);
        return join(lines, "\n");
    }
    if (first == "add") {
        if (more.empty()) throw Error("Use /note TEXT or /notes add TEXT.");
        add(more, "", workspace, home);
        return "Kept. Mason reads it with every request in this project.";
    }
    if (first == "about") {
        const size_t gap = more.find(' ');
        if (gap == std::string::npos || trim(more.substr(gap)).empty()) throw Error("Use /notes about PATH TEXT.");
        add(trim(more.substr(gap)), more.substr(0, gap), workspace, home);
        return "Kept, about " + more.substr(0, gap) + ". It is sent until that file changes.";
    }
    if (first == "remove") {
        char* end = nullptr;
        const long number = std::strtol(more.c_str(), &end, 10);
        to_change(home, workspace.root());  // none are listed when they can't be read, and this says so
        if (more.empty() || *end != '\0' || number < 1 || static_cast<size_t>(number) > notes.size()) throw Error("Use /notes remove NUMBER, with a number from /notes.");
        remove(notes[static_cast<size_t>(number) - 1].id, workspace.root(), home);
        return "Removed.";
    }
    if (first == "clear") {
        clear(workspace.root(), home);
        return "This project has no notes now.";
    }
    throw Error("Use /notes, /note TEXT, /notes about PATH TEXT, /notes remove NUMBER or /notes clear.");
}

}  // namespace mason::project_notes
