#include "message_box.hpp"

#include <algorithm>

#include "agent.hpp"
#include "saved_file.hpp"

namespace mason::message_box {

namespace {

constexpr const char* kChat = "chat:";

std::string joined(const std::string& first, const std::string& then) { return trim(then).empty() ? first : trim(first).empty() ? then : first + "\n\n" + then; }

/// `first`, then what `then` adds to it by name.
template <typename Items, typename Name>
Items joined(Items first, const Items& then, Name name) {
    for (const auto& item : then) {
        if (std::none_of(first.begin(), first.end(), [&](const auto& had) { return name(had) == name(item); })) first.push_back(item);
    }
    return first;
}

Message joined(const Message& first, const Message& then) {
    return {joined(first.text, then.text), joined(first.pictures, then.pictures, [](const auto& picture) { return picture.first; }),
            joined(first.files, then.files, [](const ChatAttachment& file) { return file.name; })};
}

bool from_button(const Outgoing& message) {
    const std::string text = to_lower(trim(message.message.text));
    return message.work || text == Agent::kContinue || text == "/queue";
}

/// Goes on its own, whatever else waits in its box.
bool alone(const Outgoing& message) { return message.work || starts_with(trim(message.message.text), "/"); }

std::string named(const std::string& title, const char* other) { return title.empty() ? other : title; }

Drafts drafts_from(const json& kept, const std::set<std::string>& boxes) {
    Drafts drafts;
    for (const char* kind : {"sessions", "chats"}) {
        const auto place = kept.find(kind);
        if (place == kept.end() || !place->is_object()) continue;
        for (const auto& [id, text] : place->items()) {
            const std::string box = std::string(kind) == "chats" ? of_chat(id) : id;
            if (text.is_string() && boxes.count(box)) drafts[box].text = text.get<std::string>();
        }
    }
    return drafts;
}

}  // namespace

std::string of_chat(const std::string& id) { return kChat + id; }
bool is_chat(const std::string& box) { return starts_with(box, kChat); }
std::string id_of(const std::string& box) { return is_chat(box) ? box.substr(std::string(kChat).size()) : box; }

bool Drafts::has(const std::string& box) const {
    const auto found = typed_.find(box);
    return found != typed_.end() && (!trim(found->second.text).empty() || !found->second.pictures.empty() || !found->second.files.empty());
}

void Drafts::put_back(const std::string& box, const Message& message) { typed_[box] = joined(message, typed_[box]); }

void Drafts::put_back(const Outgoing& message) {
    Message back = message.message;
    if (from_button(message)) back.text.clear();
    put_back(message.box, back);
}

void Drafts::move(const std::string& from, const std::string& to) {
    if (from == to || !trim(typed_[to].text).empty()) return;
    typed_[to] = joined(typed_[to], typed_[from]);
    typed_.erase(from);
}

void Waiting::hold(Outgoing message) {
    const auto last = std::find_if(waiting_.rbegin(), waiting_.rend(), [&](const Outgoing& held) { return held.box == message.box; });
    if (last == waiting_.rend() || alone(*last) || alone(message)) {
        waiting_.push_back(std::move(message));
        return;
    }
    // The same words sent twice are one message.
    if (last->message.text == message.message.text) message.message.text.clear();
    last->message = joined(last->message, message.message);
}

bool Waiting::holds(const std::string& box) const {
    return std::any_of(waiting_.begin(), waiting_.end(), [&](const Outgoing& held) { return held.box == box; });
}

std::optional<Outgoing> Waiting::next(bool chat) {
    const auto found = std::find_if(waiting_.begin(), waiting_.end(), [&](const Outgoing& held) { return is_chat(held.box) == chat; });
    if (found == waiting_.end()) return std::nullopt;
    Outgoing message = std::move(*found);
    waiting_.erase(found);
    return message;
}

void Waiting::forget(const std::string& box) {
    waiting_.erase(std::remove_if(waiting_.begin(), waiting_.end(), [&](const Outgoing& held) { return held.box == box; }), waiting_.end());
}

void Waiting::give_back(Drafts& drafts, const std::optional<std::string>& box) {
    // From the last to the first, so the one sent first ends up in front.
    for (auto held = waiting_.rbegin(); held != waiting_.rend(); ++held) {
        if (!box || held->box == *box) drafts.put_back(*held);
    }
    if (box) forget(std::string(*box));
    else waiting_.clear();
}

void Waiting::give_back(Drafts& drafts, const Outgoing& message) {
    give_back(drafts, message.box);
    drafts.put_back(message);
}

std::string saved(const Drafts& drafts, const Waiting& held) {
    std::map<std::string, std::string> texts;
    for (const auto& [box, message] : drafts.all()) texts[box] = message.text;
    for (auto one = held.all().rbegin(); one != held.all().rend(); ++one) {
        if (!from_button(*one)) texts[one->box] = joined(one->message.text, texts[one->box]);
    }
    json kept = {{"sessions", json::object()}, {"chats", json::object()}};
    for (const auto& [box, text] : texts) {
        if (!id_of(box).empty() && !trim(text).empty()) kept[is_chat(box) ? "chats" : "sessions"][id_of(box)] = text;
    }
    return kept.dump(2, ' ', false, json::error_handler_t::replace);
}

Drafts read(const std::string& saved, const std::set<std::string>& boxes) {
    const json kept = json::parse(saved, nullptr, false);
    return kept.is_object() ? drafts_from(kept, boxes) : Drafts();
}

Drafts load(const fs::path& file, const std::set<std::string>& boxes) {
    return saved_file::read_or_put_aside(file, [&](const json& saved) { return drafts_from(saved_file::object(saved), boxes); });
}

bool took(const ChatConversation& before, const ChatConversation* after) {
    const auto asked = [](const ChatConversation& chat) {
        std::vector<std::string> said;
        for (const ChatMessage& message : chat.messages) {
            if (message.role == "user") said.push_back(message.content);
        }
        return said;
    };
    return after && asked(*after) != asked(before);
}

bool took(const Outgoing& message, size_t turns, const Session& after) { return from_button(message) || after.turns.size() > turns; }

std::string over_chat(const ChatConversation& chat, const std::string& problem) {
    const bool unanswered = !chat.messages.empty() && chat.messages.back().role == "user";
    return !problem.empty() && !unanswered ? problem : chat::context_note(chat);
}

std::string busy(const std::string& title) { return "A request is running in " + named(title, "another session") + ". Wait for it to finish, or stop it there."; }
std::string chat_busy(const std::string& title) { return "An answer is being written in " + named(title, "another chat") + ". Wait for it to finish, or stop it there."; }
std::string after_request(const std::string& title) { return "Your message will send after the request in " + named(title, "another session") + "."; }

}  // namespace mason::message_box
