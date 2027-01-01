#include "newer_version.hpp"

#include "controller.hpp"
#include "discover_page.hpp"
#include "models_page.hpp"

namespace mason::app {
using namespace parts;

namespace {
void soon(std::function<void()> work) { Glib::signal_idle().connect_once(std::move(work)); }

constexpr const char* kAsking = "Asking Hugging Face…";

struct Coming {
    std::string text;
    bool stopped = false;
};

std::optional<Coming> coming(Controller& c, const LocalModel& model) {
    const std::optional<UnfinishedDownload> job = c.newer_coming(model);
    if (!job) return std::nullopt;
    std::string far;
    if (c.download && c.download->key == job->key()) {
        // A wait, or the check of what didn't change, in place of the time that is left.
        far = c.download->note.empty() ? progress_text(*c.download, false) : bytes_of(c.download->done, c.download->total) + " · " + c.download->note;
    } else {
        far = bytes_of(job->done(), job->total()) + (job->running() ? " · Downloading in another Mason window" : " · Paused");
    }
    return Coming{ModelUpdate::coming_text(*job, far), !job->problem.empty()};
}

/// The button that gets it, as `make` draws it.
template <class Make>
Gtk::Button* get_button(Controller& c, const LocalModel& model, const ModelUpdate& newer, const Make& make) {
    const bool asking = c.getting_newer == model.path;
    Gtk::Button* get = make(asking ? kAsking : newer.button(), [&c, model] { soon([&c, model] { c.get_newer(model); }); }, !asking);
    const std::string quant = model_card::quant(model, nullptr);
    accessible(*get, newer.button() + ". " + model_card::display_name(model) + (quant.empty() ? "" : " " + quant));
    get->set_tooltip_text(newer.hint());
    return get;
}

}  // namespace

Gtk::Widget* newer_line(Controller& c, const LocalModel& model, std::function<void()> see_why) {
    if (const std::optional<Coming> far = coming(c, model)) {
        auto* line = row(10);
        line->append(*wrapped(far->text, {"mp-13", far->stopped ? "mp-tight" : "mp-muted"}));
        if (far->stopped && see_why) line->append(*link("See why", [see_why = std::move(see_why)] { soon(see_why); }));
        return line;
    }
    const std::optional<ModelUpdate> newer = c.newer_of(model);
    if (!newer) return nullptr;
    auto* line = row(12);
    auto* words = row(8);
    words->append(*accent_dot());
    words->append(*label(ModelUpdate::kTitle, {"mp-13", "mp-strong"}));
    line->append(*words);
    line->append(*get_button(c, model, *newer, [](const std::string& text, std::function<void()> action, bool enabled) { return button(text, std::move(action), false, enabled); }));
    return line;
}

Gtk::Widget* newer_small(Controller& c, const LocalModel& model) {
    if (c.newer_coming(model)) return nullptr;
    const std::optional<ModelUpdate> newer = c.newer_of(model);
    if (!newer) return nullptr;
    // In a narrow window the button goes under the words, so that they never make the table wider.
    auto* line = Gtk::make_managed<WrapRow>(8, 0);
    line->append(*label(ModelUpdate::kTitle, {"mp-small-text", "mp-muted"}));
    Gtk::Button* get = get_button(c, model, *newer, [](const std::string& text, std::function<void()> action, bool enabled) { return link(text, std::move(action), enabled); });
    get->add_css_class("mp-small-text");
    line->append(*get);
    return line;
}

std::string newer_print(Controller& c, const LocalModel& model) {
    if (const std::optional<Coming> far = coming(c, model)) return far->text;
    const std::optional<ModelUpdate> newer = c.newer_of(model);
    return !newer ? "" : newer->button() + newer->hint() + (c.getting_newer == model.path ? kAsking : "");
}

}  // namespace mason::app
