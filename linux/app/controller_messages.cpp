// The message boxes: every session and every chat has one of its own, and a message goes where it was typed, also when it
// waits for a model (docs/design/review-fixes.md §18 and §25). The rules are in core/message_box.hpp.
#include "controller.hpp"
#include "documents.hpp"

namespace mason::app {

void Controller::pick_project(const std::string& folder) {
    const Session* current = session();
    const bool fresh = current && current->turn_count() == 0;
    const std::string from = box();
    try {
        if (fresh && current->workspace == Workspace(folder).root()) return;
    } catch (const std::exception&) {
        // Making the session says what is wrong with the folder.
    }
    if (!trusts(folder, [this, folder] { pick_project(folder); })) return;
    new_session(folder);
    if (!fresh) return;
    drafts.move(from, box());
    changed.emit();
}

void Controller::attach_image(const std::string& path) {
    const std::string name = fs::path(path).filename().string();
    const auto& pictures = draft().pictures;
    if (std::any_of(pictures.begin(), pictures.end(), [&](const auto& had) { return had.first == name; })) return;
    if (pictures.size() >= 5) { notice.emit("Attach at most 5 images to one request."); return; }
    try {
        if (documents::kind_of(path) != "image") throw Error(name + " is not an image Mason can send (png, jpg, gif or webp).");
        std::error_code failure;
        if (fs::file_size(path, failure) > 10 * 1024 * 1024) throw Error(name + " is larger than 10 MB.");
        attach_picture(name, documents::data_url(path, read_file(path)));
        changed.emit();
    } catch (const std::exception& error) {
        notice.emit(error.what());
    }
}

void Controller::attach_picture(const std::string& name, const std::string& data) {
    auto& pictures = draft().pictures;
    std::erase_if(pictures, [&](const auto& had) { return had.first == name; });
    if (pictures.size() < 5) pictures.emplace_back(name, data);
}

bool Controller::busy_elsewhere() {
    if (!running || running_here()) return false;
    notice.emit(message_box::busy(running_title()));
    return true;
}

bool Controller::submit(const std::string& text, message_box::Work work) {
    // One request runs at a time: the one in another session goes on, and what was typed here stays here.
    if (busy_elsewhere() || running || !session()) return false;
    const bool loading = !endpoint && !starting_path.empty();
    if (!endpoint && !loading) {
        no_model.emit();
        return false;
    }
    if (loading && !may_start(box())) return false;
    message_box::Outgoing message{box(), {text, std::exchange(draft().pictures, {})}, std::move(work)};
    if (loading) {
        held.hold(std::move(message));
        changed.emit();
        return true;
    }
    if (begin(message)) return true;
    draft().pictures = std::move(message.message.pictures);
    return false;
}

void Controller::send_held() {
    if (!endpoint) {
        // Nothing loads any more, so there is no model to wait for.
        if (starting_path.empty()) held.give_back(drafts);
        return;
    }
    while (!running) {
        const auto message = held.next(false);
        if (!message) break;
        if (!begin(*message)) held.give_back(drafts, *message);
    }
    while (!chat_running) {
        const auto message = held.next(true);
        if (!message) break;
        if (!begin_chat(*message)) held.give_back(drafts, *message);
    }
}

std::string Controller::held_line(bool in_chat) const {
    // While a model loads the line is there before anything is sent. A request that waits for a model that reads images
    // has its own card, and takes messages as any running request does.
    if (!endpoint && !starting_path.empty() && (in_chat || !image_ask())) return message_box::kForModel;
    if (!held.holds(in_chat ? chat_box() : box())) return "";
    return in_chat ? message_box::kAfterAnswer : message_box::after_request(running_title());
}

std::string Controller::chat_line() const {
    const ChatConversation* open = chat();
    return !open || answering_here() ? "" : message_box::over_chat(*open, open->id == running_chat ? chat_problem : "");
}

void Controller::cancel_held(bool in_chat) {
    if (!endpoint && !starting_path.empty()) {
        cancel_load();
        return;
    }
    held.give_back(drafts, in_chat ? chat_box() : box());
    changed.emit();
}

void Controller::keep_drafts() {
    if (!store_) return;
    const std::string now = message_box::saved(drafts, held);
    if (now == drafts_saved_) return;
    drafts_saved_ = now;
    try {
        write_file_atomic(store_->home() / "drafts.json", now);
    } catch (const std::exception&) {
        // It is in its box still; the next change tries again.
    }
}

}  // namespace mason::app
