#include "written_calls.hpp"

#include <algorithm>
#include <map>

#include "policy.hpp"
#include "util.hpp"

namespace mason {

namespace {

constexpr size_t kNowhere = std::string::npos;
const std::string kFence = "```", kFunctionOpen = "<function=", kFunctionClose = "</function>", kParameterOpen = "<parameter=", kParameterClose = "</parameter>";

bool is_space(char c) { return c == ' ' || (c >= '\t' && c <= '\r'); }
bool is_letter(char c) { return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == '_'; }
bool is_name(char c) { return is_letter(c) || (c >= '0' && c <= '9') || c == '.' || c == ':' || c == '-'; }
bool stands(const std::string& text, size_t at, const std::string& what) { return text.compare(at, what.size(), what) == 0; }

/// Past the spaces at a place, and a code fence with its language.
size_t past(const std::string& text, size_t at) {
    const auto spaces = [&] { while (at < text.size() && is_space(text[at])) at++; };
    spaces();
    if (at >= text.size() || !stands(text, at, kFence)) return at;
    at += kFence.size();
    while (at < text.size() && is_letter(text[at])) at++;
    spaces();
    return at;
}

/// The object of the JSON fallback (§4). One without tools holds nothing but its message.
bool is_protocol(const json& value) {
    if (!value.is_object() || !value.contains("version") || (value["version"] != 1 && value["version"] != 2)) return false;
    return value.contains("tools") || value.contains("tool") || (value.size() == 2 && value.contains("message") && value["message"].is_string());
}

/// The message of a reply in the JSON fallback that stopped inside it. An answer that was cut short is still an answer.
std::optional<std::string> begun_message(const std::string& written) {
    // The last character may be half an escape such as \u00.
    for (size_t less = 0; less < 7 && less < written.size(); less++) {
        const json value = json::parse(written.substr(0, written.size() - less) + "\"}", nullptr, false);
        if (value.is_object() && value.contains("version") && value.contains("message") && value["message"].is_string()) return value["message"].get<std::string>();
    }
    return std::nullopt;
}

/// Whether a schema takes text and nothing else. Null beside it only means that the value may be left out.
bool says_text(const json& schema) {
    if (!schema.is_object()) return false;
    for (const char* field : {"type", "anyOf", "oneOf"}) {
        const auto given = schema.find(field);
        if (given == schema.end()) continue;
        if (!given->is_array()) return *given == "string";
        bool text = false;
        for (const json& one : *given) {
            if (one == "null" || (one.is_object() && one.contains("type") && one["type"] == "null")) continue;
            if (one != "string" && !says_text(one)) return false;
            text = true;
        }
        return text;
    }
    return false;
}

/// A call read from the text. Cut: the reply stopped inside it. Bare: a tag with neither values nor an end.
struct Found {
    std::string name, arguments;
    bool cut = false, bare = false;
};
/// The calls at one place of the reply, from the marker before them to where they end.
struct Place {
    size_t at = 0, end = 0;
    std::vector<Found> calls;
};
/// The places of the <parameter=…> and </parameter> tags, and where a value that is still open at each of them ends.
struct ParameterTags {
    std::vector<size_t> at, ends;
};

struct Reader {
    using Markers = std::pair<std::string, std::string>;
    const std::string& text;
    const std::vector<ToolSpec>& tools;
    const bool length_limit;
    std::string why;
    std::map<std::string, std::pair<size_t, size_t>> found_ahead = {};
    std::map<const Markers*, ParameterTags> parameter_tags = {};

    /// Where `what` stands next, or the end of the text. Kept while it still lies ahead, so a long reply is read in one pass.
    size_t next(const std::string& what, size_t at) {
        const auto known = found_ahead.find(what);
        if (known != found_ahead.end() && at >= known->second.first && at <= known->second.second) return known->second.second;
        const size_t place = std::min(text.find(what, at), text.size());
        found_ahead[what] = {at, place};
        return place;
    }

    /// Offered, or accepted under an older name for an offered tool (harness-like-codex-claude.md §3: run_shell for
    /// run_command, check_page for browse_page).
    bool offered(const std::string& name) const { return spec(name) != nullptr; }
    const ToolSpec* spec(const std::string& name) const {
        const std::string now = canonical_tool(name);
        const auto found = std::find_if(tools.begin(), tools.end(), [&](const ToolSpec& tool) { return tool.name == name || tool.name == now; });
        return found == tools.end() ? nullptr : &*found;
    }
    /// Whether a parameter of a tool is text, as its schema says.
    bool is_text(const std::string& tool, const std::string& parameter) const {
        const ToolSpec* offer = spec(tool);
        if (!offer || !offer->parameters.is_object()) return false;
        const auto properties = offer->parameters.find("properties");
        if (properties == offer->parameters.end() || !properties->is_object()) return false;
        const auto found = properties->find(parameter);
        return found != properties->end() && says_text(*found);
    }
    bool offered(const std::vector<Found>& calls) const {
        return std::any_of(calls.begin(), calls.end(), [&](const Found& call) { return offered(call.name); });
    }
    bool offered(const std::vector<Place>& places) const {
        return std::any_of(places.begin(), places.end(), [&](const Place& place) { return offered(place.calls); });
    }

    // ---- behind markers ----

    std::vector<Place> marked(const std::vector<Markers>& markers) {
        std::vector<Place> first;
        for (const Markers& marker : markers) {
            if (marker.first.empty()) continue;
            std::vector<Place> found;
            for (size_t start = text.find(marker.first); start != kNowhere;) {
                size_t at = start + marker.first.size();
                if (call_follows(at)) {
                    Place place{start, 0, {}};
                    place.calls = read_calls(at, &marker, place.end);
                    at = std::max(at, place.end);
                    found.push_back(std::move(place));
                }
                start = text.find(marker.first, at);
            }
            if (offered(found)) return found;
            if (first.empty()) first = std::move(found);
        }
        return first;
    }

    /// Whether a call follows a marker: a "{" (alone or in a list), a <function=…> block, or the name of an offered tool
    /// where a call's name stands. Nothing after it is a call only when the reply stopped there.
    bool call_follows(size_t at) const {
        at = past(text, at);
        if (at < text.size() && text[at] == '[') at = past(text, at + 1);
        if (at >= text.size()) return length_limit;
        if (text[at] == '{' || stands(text, at, kFunctionOpen)) return true;
        std::string name;
        if (named(at, name) != kNowhere && (offered(name) || offered(name.substr(0, name.find(':'))))) return true;
        if (!length_limit || text.size() - at > 100) return false;
        const std::string rest = trim(text.substr(at));
        return starts_with(kFunctionOpen, rest) || std::any_of(tools.begin(), tools.end(), [&](const ToolSpec& tool) { return starts_with(tool.name, rest); });
    }

    /// A tool's name where a call has it: before its arguments, a tag, a line break or the end, not in a sentence.
    /// Returns where it ends.
    size_t named(size_t at, std::string& name) const {
        if (const size_t after = past_separator(at); after != kNowhere) at = after;
        else {
            for (const std::string lead : {"<invoke name=\"", "functions."}) {
                if (stands(text, at, lead)) { at += lead.size(); break; }
            }
        }
        if (at >= text.size() || !is_letter(text[at])) return kNowhere;
        size_t end = at;
        while (end < text.size() && is_name(text[end])) end++;
        for (; end > at; end--) {
            size_t after = end;
            while (after < text.size() && (text[after] == ' ' || text[after] == '\t')) after++;
            if (after == text.size() || std::string("\r\n{[<(:\"").find(text[after]) != kNowhere) {
                name = text.substr(at, end - at);
                return end;
            }
        }
        return kNowhere;
    }
    /// DeepSeek writes the name behind a separator marker: "function<sep>name".
    size_t past_separator(size_t at) const {
        if (stands(text, at, "function")) at += 8;
        while (at < text.size() && is_space(text[at])) at++;
        if (at >= text.size() || text[at] != '<') return kNowhere;
        const size_t end = text.find_first_of("<>", at + 1);
        if (end == kNowhere || text[end] != '>' || text.substr(at, end - at).find("sep") == kNowhere) return kNowhere;
        for (at = end + 1; at < text.size() && is_space(text[at]);) at++;
        return at;
    }

    /// The calls from a place on: JSON (one after another, or a list), <function=…> blocks, or a name followed by its
    /// JSON arguments. A file being written may hold the closing marker itself, so a call ends where it ends, not at the
    /// first marker in it.
    std::vector<Found> read_calls(size_t from, const Markers* marker, size_t& end) {
        size_t at = past(text, from);
        if (at < text.size() && stands(text, at, kFunctionOpen)) return function_blocks(at, marker, end);
        // "name {json}" or "name\n{json}"; DeepSeek writes "function<sep>name\n```json {…} ```".
        std::string name;
        if (const size_t after = named(at, name); after != kNowhere) at = past(text, after);
        std::vector<Found> calls;
        if (at < text.size() && (text[at] == '{' || (name.empty() && text[at] == '['))) {
            WrittenJson read = WrittenJson::read(text, at);
            if (!name.empty() && read.state != WrittenJson::State::Unreadable) {
                end = read.end;
                return {{name, read.json, !read.runs(length_limit)}};
            }
            while (read.state != WrittenJson::State::Unreadable) {
                end = read.end;
                for (Found& call : json_calls(read)) calls.push_back(std::move(call));
                // Another one right after it.
                size_t more = end;
                while (more < text.size() && (is_space(text[more]) || text[more] == ',' || text[more] == ';')) more++;
                if (more >= text.size() || text[more] != '{') return calls;
                read = WrittenJson::read(text, more);
            }
            if (!calls.empty()) return calls;
        }
        end = markers_end(from, marker);
        if (!name.empty() && at >= text.size() && length_limit) calls.push_back({name, "{}", true});
        return calls;
    }

    /// Where the markers end a call: the closing one, the next opening one, or the end of the reply.
    size_t markers_end(size_t from, const Markers* marker) {
        if (!marker) return text.size();
        return std::min(marker->second.empty() ? text.size() : next(marker->second, from), next(marker->first, from));
    }

    // ---- JSON ----

    std::vector<Found> json_calls(const WrittenJson& read) {
        const json value = json::parse(read.json, nullptr, false);
        // Only the last call of a list can be the one the reply stopped inside of, and only when more was open than what
        // stands around the calls.
        size_t around = 0;
        const json* list = nullptr;
        json one = json::array();
        if (value.is_array()) {
            list = &value;
            around = 1;
        } else if (is_protocol(value) && value.contains("tools")) {
            list = &value["tools"];
            around = 2;
            if (list->is_null()) return {};
            if (!list->is_array()) {
                why = "tools must be a list of calls";
                return {};
            }
            if (list->size() > kProtocolCalls) {
                why = "tools holds " + std::to_string(list->size()) + " calls; send at most " + std::to_string(kProtocolCalls) + " in one reply";
                return {};
            }
        } else {
            if (is_protocol(value)) around = 1;
            one.push_back(around == 0 ? value : value.contains("tool") ? value["tool"] : json());
            list = &one;
        }
        std::vector<Found> calls;
        for (size_t i = 0; i < list->size(); i++) {
            std::optional<Found> call = json_call((*list)[i]);
            if (!call) continue;
            if (i + 1 == list->size() && !read.runs(length_limit) && (around == 0 || read.open > around)) call->cut = true;
            calls.push_back(std::move(*call));
        }
        return calls;
    }

    /// One call in any of the usual shapes: {"name", "arguments"}, {"function": {...}}, {"tool", "parameters"}.
    std::optional<Found> json_call(const json& object) {
        if (!object.is_object()) return std::nullopt;
        const json& inner = object.contains("function") && object["function"].is_object() ? object["function"] : object;
        std::string name;
        if (inner.contains("name") && inner["name"].is_string()) name = inner["name"].get<std::string>();
        else if (inner.contains("tool") && inner["tool"].is_string()) name = inner["tool"].get<std::string>();
        if (name.empty()) return std::nullopt;
        const json arguments = inner.contains("arguments") ? inner["arguments"] : inner.contains("parameters") ? inner["parameters"] : json();
        if (arguments.is_null()) return Found{name, "{}"};
        if (arguments.is_string()) {
            const std::string written = arguments.get<std::string>();
            const auto read = WrittenJson::arguments(written, length_limit);
            return read ? Found{name, read->json, read->cut} : Found{name, written};  // refused with the reason when it is its turn
        }
        if (!arguments.is_object()) {
            why = "the arguments of " + name + " are not an object";
            return std::nullopt;
        }
        return Found{name, arguments.dump()};
    }

    // ---- <function=name><parameter=key>value</parameter>…</function> (Qwen3-Coder and others) ----

    /// A value of a parameter that is not text is kept as the JSON it reads as (a number, true, a list); anything else is
    /// text. A value without its closing tag is unfinished, so its call is too.
    std::vector<Found> function_blocks(size_t from, const Markers* marker, size_t& end) {
        std::vector<Found> calls;
        size_t at = from;
        while (true) {
            while (at < text.size() && is_space(text[at])) at++;
            if (at >= text.size() || !stands(text, at, kFunctionOpen)) break;
            size_t name_end = at + kFunctionOpen.size();
            const size_t name_at = name_end;
            while (name_end < text.size() && is_name(text[name_end])) name_end++;
            if (name_end == name_at || name_end >= text.size() || text[name_end] != '>') break;
            Found call{text.substr(name_at, name_end - name_at), ""};
            at = name_end + 1;
            json arguments = json::object();
            size_t close = next(kFunctionClose, at), stop = markers_end(at, marker);
            while (true) {
                const size_t parameter = next(kParameterOpen, at);
                if (parameter >= std::min(close, stop)) break;
                const size_t value = next(">", parameter) + 1;
                const size_t ends = value > text.size() ? text.size() : value_end(value, marker);
                if (ends == text.size()) {
                    call.cut = true;
                    break;
                }
                const size_t key_at = parameter + kParameterOpen.size();
                const std::string key = text.substr(key_at, value - 1 - key_at);
                arguments[key] = parameter_value(text.substr(value, ends - value), is_text(call.name, key));
                // The value may hold the closing tags as text; the ones that count come after it.
                at = ends + kParameterClose.size();
                close = next(kFunctionClose, at);
                stop = markers_end(at, marker);
            }
            // What stands after an unfinished value belongs to it, also when it looks like the call's end or another call.
            const bool closed = !call.cut && close < stop;
            at = call.cut ? text.size() : closed ? close + kFunctionClose.size() : stop;
            call.cut = call.cut || (!closed && length_limit);
            call.bare = !closed && !call.cut && arguments.empty();
            call.arguments = arguments.dump(-1, ' ', false, json::error_handler_t::replace);
            calls.push_back(std::move(call));
            // Another block before the closing marker.
            if (marker) {
                if (const size_t another = next(kFunctionOpen, at); another < markers_end(at, marker)) at = another;
            }
        }
        end = calls.empty() ? markers_end(at, marker) : at;
        return calls;
    }
    /// Where a parameter's value ends: at the closing tag after which the call goes on, with its next parameter or its own
    /// end, or after which the reply ends. The value may hold other ones: a project's XML, or an example of a call, whose
    /// parameters have closing tags of their own. When none is like that, the first one ends it, or in a reply that stopped
    /// at its length limit none does.
    size_t value_end(size_t from, const Markers* marker) {
        const ParameterTags& tags = tags_for(marker);
        const size_t end = tags.ends[std::lower_bound(tags.at.begin(), tags.at.end(), from) - tags.at.begin()];
        return end != kNowhere ? end : length_limit ? text.size() : next(kParameterClose, from);
    }
    /// Each tag is looked at once, from the last to the first, because where a value ends depends on the tags after it. So a
    /// reply full of them is still read in one pass.
    const ParameterTags& tags_for(const Markers* marker) {
        const auto [known, added] = parameter_tags.try_emplace(marker);
        ParameterTags& tags = known->second;
        if (!added) return tags;
        for (size_t at = 0; (at = std::min(next(kParameterOpen, at), next(kParameterClose, at))) < text.size(); at++) tags.at.push_back(at);
        tags.ends.assign(tags.at.size() + 1, kNowhere);
        std::vector<size_t> closing;
        for (size_t tag = tags.at.size(); tag-- > 0;) {
            if (stands(text, tags.at[tag], kParameterClose)) {
                closing.push_back(tag);
                tags.ends[tag] = call_goes_on(tags.at[tag] + kParameterClose.size(), marker) ? tags.at[tag] : tags.ends[tag + 1];
            } else if (!closing.empty()) {
                // A tag that opens inside a value has a closing tag of its own, which ends only that.
                tags.ends[tag] = tags.ends[closing.back() + 1];
                closing.pop_back();
            }
        }
        return tags;
    }
    /// Whether what stands after a value is the next part of a call, or the end of the reply.
    bool call_goes_on(size_t at, const Markers* marker) const {
        while (at < text.size() && is_space(text[at])) at++;
        if (at == text.size() || stands(text, at, kParameterOpen) || stands(text, at, kFunctionClose) || stands(text, at, kFunctionOpen)) return true;
        return marker && (stands(text, at, marker->first) || (!marker->second.empty() && stands(text, at, marker->second)));
    }
    static json parameter_value(std::string value, bool is_text) {
        if (!value.empty() && value.front() == '\n') value.erase(0, 1);
        if (!value.empty() && value.back() == '\n') value.pop_back();
        if (is_text) return value;
        json read = outside_json(value);
        return read.is_number() || read.is_boolean() || read.is_array() || read.is_object() ? read : json(value);
    }

    // ---- without markers: only calls to offered tools count ----

    std::vector<Place> blocks() {
        std::vector<Place> found;
        for (size_t start = text.find(kFunctionOpen); start != kNowhere;) {
            Place place{start, 0, {}};
            place.calls = function_blocks(start, nullptr, place.end);
            size_t at = start + kFunctionOpen.size();
            if (!place.calls.empty()) {
                at = place.end;
                // The tag in a sentence is not a call.
                std::erase_if(place.calls, [](const Found& call) { return call.bare; });
                keep_offered(place);
                if (!place.calls.empty()) found.push_back(std::move(place));
            }
            start = text.find(kFunctionOpen, at);
        }
        return found;
    }
    /// Code blocks that hold a call.
    std::vector<Place> fenced() {
        std::vector<Place> found;
        for (size_t start = text.find(kFence); start != kNowhere;) {
            size_t from = start + kFence.size();
            if (auto place = json_at(start, past(text, start))) {
                from = place->end;
                found.push_back(std::move(*place));
            }
            // The next one opens after this one's end.
            const size_t close = text.find(kFence, from);
            start = close == kNowhere ? kNowhere : text.find(kFence, close + kFence.size());
        }
        return found;
    }
    /// The whole reply as one JSON value.
    std::vector<Place> whole() {
        const size_t start = text.find_first_not_of(" \t\r\n\v\f");
        if (start == kNowhere) return {};
        auto place = json_at(start, start);
        if (!place) return {};
        const std::string after = trim(text.substr(place->end));
        if (!after.empty() && after.back() != '}' && after.back() != ']') return {};
        return {std::move(*place)};
    }
    std::optional<Place> json_at(size_t start, size_t from) {
        if (from >= text.size() || (text[from] != '{' && text[from] != '[')) return std::nullopt;
        const WrittenJson read = WrittenJson::read(text, from);
        if (read.state == WrittenJson::State::Unreadable) return std::nullopt;
        const std::string before = why;
        Place place{start, read.end, json_calls(read)};
        why = before;
        keep_offered(place);
        if (place.calls.empty()) return std::nullopt;
        return place;
    }
    void keep_offered(Place& place) const {
        std::erase_if(place.calls, [&](const Found& call) { return !offered(call.name); });
    }

    /// What stands in a code block of an answer that goes on after it is an example, unless it calls an offered tool.
    /// The places are asked about in their order.
    bool is_example(const Place& place) {
        for (size_t fence = next(kFence, fences_read); fence < place.at; fence = next(kFence, fences_read)) {
            in_block = !in_block;
            fences_read = fence + kFence.size();
        }
        const size_t close = in_block ? next(kFence, place.end) : text.size();
        return close < text.size() && text.find_first_not_of(" \t\r\n\v\f", close + kFence.size()) != kNowhere;
    }
    size_t fences_read = 0;
    bool in_block = false;

    /// The words before the first call, without the code fence or the section marker that opens it.
    std::string before(size_t at, const std::vector<Markers>& markers) const {
        std::string said = trim(text.substr(0, at));
        size_t fence = said.size();
        while (fence > 0 && is_letter(said[fence - 1])) fence--;
        if (fence >= kFence.size() && stands(said, fence - kFence.size(), kFence)) said = trim(said.substr(0, fence - kFence.size()));
        for (const Markers& marker : markers) {
            if (!marker.first.empty() && ends_with(said, marker.first)) said = trim(said.substr(0, said.size() - marker.first.size()));
        }
        return said;
    }
};

ToolCall made(const Found& call) {
    ToolCall made{"recovered_" + new_id().substr(0, 8), call.name, call.arguments};
    made.cut = call.cut;
    return made;
}

}  // namespace

WrittenCalls written_calls(const std::string& text, const std::vector<ToolSpec>& tools, const std::vector<std::pair<std::string, std::string>>& template_markers, bool length_limit) {
    WrittenCalls result;
    result.text = text;
    Reader reader{text, tools, length_limit, ""};
    const auto unreadable = [&](bool cut) {
        result.cut = cut;
        result.why = cut ? "the reply reached its length limit in the middle of it" : reader.why.empty() ? "its format could not be read" : reader.why;
    };
    // The JSON fallback is the whole reply, so what is wrong with one of its calls is said.
    if (const std::optional<std::string> message = protocol_message(text)) {
        const WrittenJson read = WrittenJson::read(text, past(text, 0));
        for (const Found& call : reader.json_calls(read)) {
            if (reader.offered(call.name)) result.calls.push_back(made(call));
            else if (reader.why.empty()) reader.why = "there is no tool named " + call.name + " here";
        }
        const bool begun = !read.runs(length_limit) && read.open > 1;
        if (result.calls.empty() && (begun || !reader.why.empty())) unreadable(begun && reader.why.empty());
        else result.text = *message;
        return result;
    }

    // The template's own markers first, then the ones most templates use.
    std::vector<std::pair<std::string, std::string>> markers = template_markers;
    for (const auto& usual : std::vector<std::pair<std::string, std::string>>{{"<tool_call>", "</tool_call>"}, {"<|tool_call_start|>", "<|tool_call_end|>"}, {"[TOOL_CALLS]", ""}, {"<|python_tag|>", ""}}) {
        if (std::find(markers.begin(), markers.end(), usual) == markers.end()) markers.push_back(usual);
    }
    const std::vector<Place> marked = reader.marked(markers);
    // A call may write a file that holds another one, so the one around it is the call.
    std::vector<Place> places;
    for (const std::vector<Place>& found : {marked, reader.blocks(), reader.fenced(), reader.whole()}) {
        if (reader.offered(found) && (places.empty() || (found.front().at < places.front().at && found.front().end > places.front().at))) places = found;
    }
    std::string why;
    for (const Place& place : places.empty() ? marked : places) {
        if (!reader.offered(place.calls) && reader.is_example(place)) continue;
        // Nothing readable, or not even the tool's name arrived.
        if (place.calls.empty() && result.why.empty()) unreadable(length_limit && place.end == text.size());
        for (const Found& call : place.calls) {
            if (!reader.offered(call.name)) {
                if (result.why.empty()) result.why = "there is no tool named " + call.name + " here";
                continue;
            }
            if (result.calls.empty()) result.text = reader.before(place.at, markers);
            result.calls.push_back(made(call));
        }
    }
    if (!result.calls.empty()) {
        result.why.clear();
        result.cut = false;
    }
    if (result.calls.size() > ModelReply::kMostCalls) result.calls.resize(ModelReply::kMostCalls);
    return result;
}

std::vector<std::string> read_arguments(ModelReply& reply) {
    std::vector<std::string> repaired;
    const bool length_limit = reply.finish_reason == "length";
    for (size_t i = 0; i < reply.tool_calls.size(); i++) {
        ToolCall& call = reply.tool_calls[i];
        if (call.cut) continue;
        if (trim(call.arguments).empty()) {
            // A call that takes no arguments is complete once another one follows it.
            call.arguments = "{}";
            call.cut = length_limit && i + 1 == reply.tool_calls.size();
            continue;
        }
        const auto read = WrittenJson::arguments(call.arguments, length_limit);
        if (!read) {
            // It would go back to the server with every request from now on, and be read there.
            if (nests_too_deep(call.arguments)) call.arguments = "\"\"";
            continue;
        }
        call.cut = read->cut;
        if (!read->cut && read->json != trim(call.arguments)) repaired.push_back(call.name);
        call.arguments = read->json;
    }
    return repaired;
}

std::optional<std::string> protocol_message(const std::string& text) {
    const size_t start = past(text, 0);
    if (start >= text.size() || text[start] != '{') return std::nullopt;
    const WrittenJson read = WrittenJson::read(text, start);
    if (read.state == WrittenJson::State::Unreadable) return std::nullopt;
    const json value = json::parse(read.json, nullptr, false);
    if (read.state == WrittenJson::State::Cut && read.open == 1 && value.size() == 1) return begun_message(text.substr(start));
    if (!is_protocol(value)) return std::nullopt;
    // Nothing else follows it: a closing code fence, or a bracket too many.
    std::string after = trim(text.substr(read.end));
    if (starts_with(after, kFence)) after = trim(after.substr(kFence.size()));
    if (after.find_first_not_of("}] \t\r\n") != kNowhere) return std::nullopt;
    return value.contains("message") && value["message"].is_string() ? value["message"].get<std::string>() : std::string();
}

}  // namespace mason
