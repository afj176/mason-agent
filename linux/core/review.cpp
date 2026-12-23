#include "review.hpp"

#include <algorithm>

namespace mason {

namespace review {

ReviewFindings findings(const Session& session, const Workspace& workspace, ChatModel& model, const CancelToken& cancel) {
    const RequestPurpose purpose("review");
    std::vector<std::string> paths;
    std::string request;
    for (const Turn& turn : session.turns) {
        if (turn.undone) continue;
        if (!turn.changes.empty()) request = turn.request;
        for (const FileChange& change : turn.changes) {
            if (!change.opaque() && !change.deleted() && std::find(paths.begin(), paths.end(), change.path) == paths.end()) paths.push_back(change.path);
        }
    }
    struct Source {
        std::string path, data;
        std::vector<std::string> lines;
    };
    std::vector<Source> sources;
    size_t size = 0;
    for (size_t i = 0; i < paths.size() && i < 12; i++) {
        std::optional<std::string> data;
        try {
            data = workspace.data(paths[i]);
        } catch (const std::exception&) {
        }
        if (!data || !is_valid_utf8(*data) || size + data->size() > 120000) continue;
        size += data->size();
        std::vector<std::string> lines = split(replace_all(*data, "\r\n", "\n"), '\n');
        if (!lines.empty() && lines.back().empty()) lines.pop_back();
        sources.push_back({paths[i], *data, std::move(lines)});
    }
    if (sources.empty()) throw Error("This session has not changed any text files to review.");
    std::string listing;
    ReviewFindings found;
    for (const Source& source : sources) {
        found.files.push_back(source.path);
        listing += (listing.empty() ? "" : "\n\n") + std::string("File: ") + source.path;
        for (size_t i = 0; i < source.lines.size(); i++) listing += "\n" + std::to_string(i + 1) + "\t" + source.lines[i];
    }
    const std::string system =
        "You review a change another engineer just made. Report only real defects: wrong results, crashes, broken edge cases, security problems. Not style.\n"
        "Reply with only a JSON array. Each finding is {\"path\": file, \"line\": line number, \"evidence\": text copied exactly from that line, \"problem\": one or two sentences}.\n"
        "Reply [] when you find nothing.";
    const ModelReply reply = model.complete({{"system", system, {}, ""}, {"user", "The request was: " + utf8_prefix(request, 2000) + "\n\nThe changed files as they are now, with line numbers:\n\n" + listing, {}, ""}},
                                            {}, [](const std::string&) {}, cancel);
    const size_t start = reply.text.find('['), end = reply.text.rfind(']');
    const json items = start == std::string::npos || end == std::string::npos || start > end ? json() : json::parse(reply.text.substr(start, end - start + 1), nullptr, false);
    if (!items.is_array()) throw Error("The model did not answer with a list of findings.");
    for (const json& item : items) {
        if (found.comments.size() >= kLimit) break;
        const std::string path = item.is_object() && item.contains("path") && item["path"].is_string() ? item["path"].get<std::string>() : "";
        const std::string evidence = item.is_object() && item.contains("evidence") && item["evidence"].is_string() ? trim(item["evidence"].get<std::string>()) : "";
        const std::string problem = item.is_object() && item.contains("problem") && item["problem"].is_string() ? trim(item["problem"].get<std::string>()) : "";
        int line = 0;
        if (item.is_object() && item.contains("line")) {
            if (item["line"].is_number_integer()) line = item["line"].get<int>();
            else if (item["line"].is_string()) line = std::atoi(item["line"].get<std::string>().c_str());
        }
        const auto source = std::find_if(sources.begin(), sources.end(), [&](const Source& each) { return each.path == path; });
        if (source == sources.end() || evidence.empty() || problem.empty() || line < 1 || static_cast<size_t>(line) > source->lines.size() ||
            source->lines[static_cast<size_t>(line) - 1].find(evidence) == std::string::npos) {
            found.dropped++;
            continue;
        }
        ReviewComment made;
        made.path = source->path;
        made.revision = sha256_hex(source->data);
        made.line = line;
        made.quote = source->lines[static_cast<size_t>(line) - 1];
        made.note = utf8_prefix(problem, 2000);
        found.comments.push_back(std::move(made));
    }
    return found;
}

std::string summary(const ReviewFindings& found) {
    const size_t count = found.comments.size();
    std::string text = count == 0 ? "The review of " + join(found.files, ", ") + " found nothing to report."
                                  : "The review found " + std::to_string(count) + (count == 1 ? " thing in " : " things in ") + join(found.files, ", ") + ":";
    for (const ReviewComment& item : found.comments) text += "\n" + location(item) + " — " + item.note;
    if (found.dropped > 0) text += "\n" + std::to_string(found.dropped) + (found.dropped == 1 ? " finding was" : " findings were") + " left out because the text quoted was not on the line named.";
    if (count > 0) text += "\nThey are pinned as comments and go with your next request. A model wrote them: check each before acting on it.";
    return text;
}

}  // namespace review

}  // namespace mason
