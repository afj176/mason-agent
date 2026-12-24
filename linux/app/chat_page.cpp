// The Chat page in the thread look (docs/design/thread-first.md §1): a 48 px header with the chat's title and ⋯, one
// 720 px column of request bubbles and plain replies, and the same request box as a session. Attach, Options and
// Tools live in its + menu; New chat and Delete chat in ⋯.
#include "window.hpp"
#include "visible.hpp"

#include <algorithm>
#include <chrono>
#include <cstdlib>
#include <tuple>

namespace mason::app {

namespace {

Gtk::Label* wrapped(const std::string& text) {
    auto* label = Gtk::make_managed<Gtk::Label>(text);
    label->set_xalign(0);
    wrap_text(*label);
    label->set_selectable(true);
    label->set_can_focus(false);
    return label;
}

/// What the person asked: a bubble at the right of the column, as in a session's thread.
Gtk::Label* request_bubble(const std::string& text) {
    auto* label = wrapped(text);
    label->add_css_class("request-bubble");
    label->set_halign(Gtk::Align::END);
    label->set_max_width_chars(60);
    return label;
}

/// A closed table in an answer, as a grid with a chart of each numeric column.
Gtk::Widget* chat_tables(const std::string& text) { return table_grid(text); }

/// A message with attached files shows the file names, not their whole content.
std::string shown(const std::string& content) {
    const std::string marker = "Attached file ";
    std::string text;
    size_t from = 0;
    while (true) {
        size_t at = content.find(marker, from);
        // Only a marker at the start of a paragraph is an attachment.
        while (at != std::string::npos && at != 0 && content.compare(at - 2 < content.size() ? at - 2 : 0, 2, "\n\n") != 0) at = content.find(marker, at + 1);
        if (at == std::string::npos) {
            if (from == 0) text = content;
            break;
        }
        if (from == 0) text = trim(content.substr(0, at));
        const size_t colon = content.find(':', at);
        if (colon == std::string::npos) break;
        text += (text.empty() ? "" : "\n") + std::string("📎 ") + content.substr(at + marker.size(), colon - at - marker.size());
        from = colon;
    }
    return text;
}

}  // namespace

ChatPage::ChatPage(Controller& controller) : Gtk::Box(Gtk::Orientation::HORIZONTAL, 0), controller_(controller), thinking_(controller, true) {
    // ---- the list of chats ----
    auto* side = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
    side->set_size_request(250, -1);
    side->add_css_class("sidebar-pane");
    list_.set_selection_mode(Gtk::SelectionMode::SINGLE);
    list_.add_css_class("navigation-sidebar");
    list_.signal_row_selected().connect([this](Gtk::ListBoxRow* row) {
        if (updating_ || !row) return;
        controller_.select_chat(row->get_name());
    });
    auto* list_scroll = Gtk::make_managed<Gtk::ScrolledWindow>();
    list_scroll->set_policy(Gtk::PolicyType::NEVER, Gtk::PolicyType::AUTOMATIC);
    list_scroll->set_child(list_);
    list_scroll->set_vexpand(true);
    auto* add = Gtk::make_managed<Gtk::Button>("New Chat");
    add->set_margin(8);
    add->signal_clicked().connect([this] { controller_.new_chat(); draft_.grab_focus(); });
    side->append(*list_scroll);
    side->append(*add);
    // The window's sidebar lists the chats (docs/design/thread-first.md §1), so this list stays out of view.
    side->set_visible(false);

    // ---- the conversation: one centred 720 px column ----
    transcript_.set_margin(24);
    transcript_.set_margin_top(28);
    transcript_.set_spacing(18);
    transcript_.set_valign(Gtk::Align::START);
    GtkWidget* clamp = adw_clamp_new();
    adw_clamp_set_maximum_size(ADW_CLAMP(clamp), 720 + 48);
    adw_clamp_set_tightening_threshold(ADW_CLAMP(clamp), 720 + 48);
    adw_clamp_set_child(ADW_CLAMP(clamp), GTK_WIDGET(transcript_.gobj()));
    gtk_scrolled_window_set_child(transcript_scroll_.gobj(), clamp);
    transcript_scroll_.set_vexpand(true);
    transcript_scroll_.set_hexpand(true);
    transcript_scroll_.set_policy(Gtk::PolicyType::NEVER, Gtk::PolicyType::AUTOMATIC);
    {
        // New words are followed only while the chat is within 40 px of the bottom.
        const auto adjustment = transcript_scroll_.get_vadjustment();
        adjustment->signal_value_changed().connect([this] {
            if (scrolling_) return;
            const auto now = transcript_scroll_.get_vadjustment();
            pinned_ = now->get_value() + now->get_page_size() >= now->get_upper() - 40;
        });
        adjustment->signal_changed().connect([this] {
            if (pinned_) scroll_to_latest();
        });
    }

    draft_.set_wrap_mode(Gtk::WrapMode::WORD_CHAR);
    draft_.set_accepts_tab(false);
    draft_.set_top_margin(12);
    draft_.set_bottom_margin(4);
    draft_.set_left_margin(14);
    draft_.set_right_margin(14);
    draft_.set_tooltip_text("Message the model. Ctrl+Enter sends.");
    gtk_accessible_update_property(GTK_ACCESSIBLE(draft_.gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Message", -1);
    auto keys = Gtk::EventControllerKey::create();
    keys->signal_key_pressed().connect([this](guint key, guint, Gdk::ModifierType state) {
        if ((key == GDK_KEY_Return || key == GDK_KEY_KP_Enter) && (state & Gdk::ModifierType::CONTROL_MASK) == Gdk::ModifierType::CONTROL_MASK) {
            // Now, not after the button's animation, by when another chat could be in view.
            g_signal_emit_by_name(send_.gobj(), "clicked");
            return true;
        }
        return false;
    }, false);
    draft_.add_controller(keys);
    draft_.get_buffer()->signal_changed().connect([this] {
        if (showing_draft_) return;
        // What is typed belongs to its chat, and is there again when that one is opened (docs/design/review-fixes.md §18).
        controller_.drafts[box_shown_].text = draft_.get_buffer()->get_text();
        refresh_buttons();
    });
    auto* draft_scroll = Gtk::make_managed<Gtk::ScrolledWindow>();
    draft_scroll->set_child(draft_);
    draft_scroll->set_min_content_height(40);
    draft_scroll->set_max_content_height(150);
    draft_scroll->set_propagate_natural_height(true);

    attach_.set_tooltip_text("Attach text files, pictures, PDFs or Word documents to this message (up to 5)");
    attach_.signal_clicked().connect([this] { choose_files(); });
    // Send and Stop: 28 px squares, as in a session's request box.
    {
        auto* arrow = Gtk::make_managed<Gtk::Image>();
        arrow->set_from_icon_name("go-up-symbolic");
        arrow->set_pixel_size(14);
        send_.set_child(*arrow);
        auto* square = Gtk::make_managed<Gtk::Image>();
        square->set_from_icon_name("media-playback-stop-symbolic");
        square->set_pixel_size(14);
        stop_.set_child(*square);
    }
    send_.set_tooltip_text("Send (Ctrl+Enter)");
    gtk_accessible_update_property(GTK_ACCESSIBLE(send_.gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Send", -1);
    stop_.set_tooltip_text("Stop the answer");
    gtk_accessible_update_property(GTK_ACCESSIBLE(stop_.gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Stop", -1);
    send_.add_css_class("suggested-action");
    for (Gtk::Button* button : {&send_, &stop_}) {
        button->add_css_class("send-square");
        button->set_valign(Gtk::Align::CENTER);
    }
    attach_.set_label("Attach files…");
    attach_.add_css_class("flat");
    attach_.add_css_class("plus-row");
    send_.signal_clicked().connect([this] {
        // One that can't be sent stays in the box.
        const std::string box = box_shown_;
        if (!controller_.send_chat(draft_.get_buffer()->get_text())) return;
        controller_.drafts[box].text.clear();
        show_draft();
        refresh_buttons();
    });
    stop_.signal_clicked().connect([this] { controller_.stop_chat(); });
    // The + menu: Attach files…, Options and Tools, one row each.
    auto* menu = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 2);
    menu->set_margin(6);
    menu->add_css_class("plus-menu");
    menu->append(attach_);
    attach_.signal_clicked().connect([this] { plus_popover_.popdown(); });
    // Options for this chat: how long an answer may be, and a reference it always has.
    options_.set_label("Options");
    options_.add_css_class("plus-row");
    options_.set_direction(Gtk::ArrowType::RIGHT);
    options_.set_tooltip_text("This chat's answer length and pinned reference");
    auto* panel = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 8);
    panel->set_margin(12);
    panel->set_size_request(380, -1);
    auto* limit_label = Gtk::make_managed<Gtk::Label>("Most tokens in one answer");
    limit_label->set_xalign(0);
    options_limit_.set_placeholder_text("Left to the server");
    auto* reference_label = Gtk::make_managed<Gtk::Label>("Pinned notes: text the model is given with every message");
    reference_label->set_xalign(0);
    reference_label->set_wrap(true);
    options_reference_.set_wrap_mode(Gtk::WrapMode::WORD_CHAR);
    gtk_accessible_update_property(GTK_ACCESSIBLE(options_reference_.gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Pinned notes", -1);
    auto* reference_scroll = Gtk::make_managed<Gtk::ScrolledWindow>();
    reference_scroll->set_min_content_height(140);
    reference_scroll->add_css_class("card");
    reference_scroll->set_child(options_reference_);
    auto* apply = Gtk::make_managed<Gtk::Button>("Apply");
    apply->add_css_class("suggested-action");
    apply->set_halign(Gtk::Align::END);
    apply->signal_clicked().connect([this] {
        const std::string digits = trim(options_limit_.get_text());
        if (!digits.empty() && (digits.size() > 7 || digits.find_first_not_of("0123456789") != std::string::npos)) {
            controller_.notice.emit("An answer's limit is a number of tokens, or empty.");
            return;
        }
        options_popover_.popdown();
        options_shown_.clear();
        const ChatConversation* current = controller_.chat();
        controller_.configure_chat(current ? current->reasoning : "", digits.empty() ? 0 : std::stoi(digits), options_reference_.get_buffer()->get_text());
    });
    // Applies at once, like the Tools switches.
    options_auto_compact_.set_label("Automatic conversation compaction");
    options_auto_compact_.set_tooltip_text("Summarize a long conversation when the context fills up. Off, the full history is sent until the context is full.");
    options_auto_compact_.signal_toggled().connect([this] {
        if (!options_updating_) controller_.set_chat_automatic_compaction(options_auto_compact_.get_active());
    });
    for (Gtk::Widget* widget : std::vector<Gtk::Widget*>{limit_label, &options_limit_, &options_auto_compact_, reference_label, reference_scroll, apply}) panel->append(*widget);
    options_popover_.set_child(*panel);
    options_.set_popover(options_popover_);
    menu->append(options_);
    // Tools for this chat: the web, skills and MCP servers, each on or off, saved with the conversation.
    tools_.set_label("Tools");
    tools_.add_css_class("plus-row");
    tools_.set_direction(Gtk::ArrowType::RIGHT);
    tools_.set_tooltip_text("What this chat may use: the web, skills and your MCP servers");
    auto* tools_panel = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 10);
    tools_panel->set_margin(12);
    tools_panel->set_size_request(340, -1);
    auto* tools_title = Gtk::make_managed<Gtk::Label>("What Mason can use");
    tools_title->set_xalign(0);
    tools_title->add_css_class("title-4");
    tools_panel->append(*tools_title);
    tools_subtitle_.set_xalign(0);
    tools_subtitle_.add_css_class("dim-label");
    tools_panel->append(tools_subtitle_);
    const std::tuple<Gtk::Switch*, const char*, const char*, const char*> switches[] = {
        {&tools_web_, "web", "Web search and pages", "Read web pages and search. Every new host asks first."},
        {&tools_skills_, "skills", "Skills", "Instructions from your bundles and Mason's skills folder."},
        {&tools_mcp_, "mcp", "Connectors · MCP", "Your MCP servers' allowed tools. Every call asks first."},
    };
    for (const auto& [toggle, key, title, detail] : switches) {
        auto* line = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 12);
        auto* words = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 2);
        auto* name = Gtk::make_managed<Gtk::Label>(title);
        name->set_xalign(0);
        auto* about = dim_label(detail);
        about->add_css_class("caption");
        about->set_wrap(true);
        about->set_max_width_chars(36);
        words->append(*name);
        words->append(*about);
        words->set_hexpand(true);
        toggle->set_valign(Gtk::Align::CENTER);
        gtk_accessible_update_property(GTK_ACCESSIBLE(toggle->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, ("Use " + std::string(title)).c_str(), -1);
        const std::string group = key;
        Gtk::Switch* control = toggle;
        toggle->property_active().signal_changed().connect([this, control, group] {
            if (tools_updating_) return;
            controller_.set_chat_tool(group, control->get_active());
        });
        line->append(*words);
        line->append(*toggle);
        tools_panel->append(*line);
    }
    tools_note_.set_xalign(0);
    tools_note_.set_wrap(true);
    tools_note_.set_max_width_chars(40);
    tools_note_.add_css_class("dim-label");
    tools_note_.add_css_class("caption");
    tools_panel->append(tools_note_);
    auto* add_tools = Gtk::make_managed<Gtk::Button>("Add tools…");
    add_tools->add_css_class("suggested-action");
    add_tools->set_halign(Gtk::Align::START);
    add_tools->signal_clicked().connect([this] {
        tools_popover_.popdown();
        controller_.add_tools_requested.emit("skills");
    });
    tools_panel->append(*add_tools);
    tools_popover_.set_child(*tools_panel);
    tools_.set_popover(tools_popover_);
    menu->append(tools_);
    plus_popover_.set_child(*menu);
    plus_popover_.set_has_arrow(false);
    plus_.set_popover(plus_popover_);
    plus_.set_icon_name("list-add-symbolic");
    plus_.add_css_class("composer-icon");
    plus_.set_valign(Gtk::Align::CENTER);
    plus_.set_tooltip_text("Attach files, or this chat's options and tools");
    gtk_accessible_update_property(GTK_ACCESSIBLE(plus_.gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "More for this message", -1);

    // + · Thinking · gap · Stop / Send, all 28 px.
    auto* buttons = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
    buttons->add_css_class("composer-row");
    buttons->append(plus_);
    buttons->append(thinking_);
    auto* gap = Gtk::make_managed<Gtk::Box>();
    gap->set_hexpand(true);
    buttons->append(*gap);
    buttons->append(stop_);
    buttons->append(send_);

    // A hint in the empty box, in front of the text and out of the way of the pointer.
    placeholder_ = Gtk::make_managed<Gtk::Label>("Ask anything");
    placeholder_->add_css_class("composer-hint");
    placeholder_->set_halign(Gtk::Align::START);
    placeholder_->set_valign(Gtk::Align::START);
    placeholder_->set_margin_start(14);
    placeholder_->set_margin_top(12);
    placeholder_->set_can_target(false);
    auto* draft_overlay = Gtk::make_managed<Gtk::Overlay>();
    draft_overlay->set_child(*draft_scroll);
    draft_overlay->add_overlay(*placeholder_);
    attachments_.set_margin_start(10);
    attachments_.set_margin_top(8);
    auto* composer = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
    composer->add_css_class("composer-card");
    composer->append(attachments_);
    composer->append(*draft_overlay);
    composer->append(*buttons);
    // Above the box, as in a session: the held message while a model loads or another chat is answered, and the no-model
    // line (docs/design/small-model-harness.md §7).
    for (Gtk::Label* words : {&held_text_, &gate_text_, &context_text_}) {
        words->add_css_class("held-note");
        words->set_xalign(0);
        words->set_hexpand(true);
        words->set_wrap(true);
    }
    held_cancel_.add_css_class("header-button");
    held_cancel_.set_valign(Gtk::Align::CENTER);
    held_cancel_.signal_clicked().connect([this] { Glib::signal_idle().connect_once([this] { controller_.cancel_held(true); }); });
    held_row_.add_css_class("held-row");
    held_row_.append(held_text_);
    held_row_.append(held_cancel_);
    held_row_.set_visible(false);
    gate_load_.add_css_class("suggested-action");
    gate_load_.set_valign(Gtk::Align::CENTER);
    gate_load_.signal_clicked().connect([this] { Glib::signal_idle().connect_once([this] { controller_.load_chosen(); }); });
    gate_models_.add_css_class("header-button");
    gate_models_.set_valign(Gtk::Align::CENTER);
    gate_models_.signal_clicked().connect([this] { controller_.models_requested.emit(); });
    gate_row_.add_css_class("held-row");
    gate_row_.append(gate_text_);
    gate_row_.append(gate_load_);
    gate_row_.append(gate_models_);
    gate_row_.set_visible(false);
    context_text_.set_visible(false);
    auto* composer_stack = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 8);
    composer_stack->append(held_row_);
    composer_stack->append(gate_row_);
    composer_stack->append(context_text_);
    composer_stack->append(*composer);
    GtkWidget* composer_clamp = adw_clamp_new();
    adw_clamp_set_maximum_size(ADW_CLAMP(composer_clamp), 720);
    adw_clamp_set_tightening_threshold(ADW_CLAMP(composer_clamp), 720);
    adw_clamp_set_child(ADW_CLAMP(composer_clamp), GTK_WIDGET(composer_stack->gobj()));
    auto* composer_place = Glib::wrap(composer_clamp);
    composer_place->set_margin_start(24);
    composer_place->set_margin_end(24);
    composer_place->set_margin_top(12);
    composer_place->set_margin_bottom(18);

    // ---- the header (48 px): the chat's title, "Chat", and ⋯ with New chat and Delete chat ----
    auto* header = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 10);
    header->add_css_class("session-header");
    header_title_.add_css_class("session-title");
    header_title_.set_ellipsize(Pango::EllipsizeMode::END);
    header_title_.set_xalign(0);
    auto* where = Gtk::make_managed<Gtk::Label>("Chat");
    where->add_css_class("session-where");
    where->set_xalign(0);
    where->set_hexpand(true);
    more_.set_icon_name("view-more-horizontal-symbolic");
    more_.add_css_class("flat");
    more_.add_css_class("header-icon");
    more_.set_valign(Gtk::Align::CENTER);
    more_.set_tooltip_text("More for this chat");
    gtk_accessible_update_property(GTK_ACCESSIBLE(more_.gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "More", -1);
    {
        auto model = Gio::Menu::create();
        model->append("New chat", "chat.new");
        model->append("Delete chat", "chat.delete");
        auto actions = Gio::SimpleActionGroup::create();
        actions->add_action("new", [this] {
            Glib::signal_idle().connect_once([this] {
                controller_.new_chat();
                draft_.grab_focus();
            });
        });
        actions->add_action("delete", [this] {
            Glib::signal_idle().connect_once([this] {
                if (const ChatConversation* current = controller_.chat()) controller_.delete_chat(current->id);
            });
        });
        more_.set_menu_model(model);
        more_.insert_action_group("chat", actions);
    }
    header->append(header_title_);
    header->append(*where);
    header->append(more_);

    auto* main = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
    main->set_hexpand(true);
    main->append(*header);
    main->append(transcript_scroll_);
    main->append(*composer_place);
    append(*side);
    append(*main);
    refresh();
}

void ChatPage::choose_files() {
    auto dialog = Gtk::FileDialog::create();
    dialog->set_title("Attach text files");
    Gtk::Window* parent = dynamic_cast<Gtk::Window*>(get_root());
    auto done = [this, dialog](const Glib::RefPtr<Gio::AsyncResult>& result) {
        try {
            for (const Glib::RefPtr<Gio::File>& file : dialog->open_multiple_finish(result)) controller_.attach_to_chat(file->get_path());
        } catch (const Glib::Error&) {
            // The dialog was closed without a choice.
        }
    };
    if (parent) dialog->open_multiple(*parent, done);
    else dialog->open_multiple(done);
}

void ChatPage::show_draft() {
    const std::string box = controller_.chat_box();
    // What was typed while there was no chat goes in the first one.
    if (box_shown_ == message_box::of_chat("")) controller_.drafts.move(box_shown_, box);
    const std::string& typed = controller_.chat_draft().text;
    if (box == box_shown_ && typed == draft_.get_buffer()->get_text().raw()) return;
    showing_draft_ = true;
    show_typed(draft_, typed, box == box_shown_);
    showing_draft_ = false;
    box_shown_ = box;
}

void ChatPage::refresh_buttons() {
    const bool running = controller_.answering_here();
    const std::vector<ChatAttachment>& files = controller_.chat_draft().files;
    const bool has_chat = controller_.chat() != nullptr;
    send_.set_visible(!running);
    stop_.set_visible(running);
    // No model to answer: the draft is kept and Send waits (docs/design/small-model-harness.md §7).
    send_.set_sensitive(has_chat && !gate_.blocks() && (!trim(draft_.get_buffer()->get_text()).empty() || !files.empty()));
    send_.set_tooltip_text(gate_.blocks() ? gate_.text() : "Send (Ctrl+Enter)");
    attach_.set_sensitive(has_chat && !running && files.size() < ChatAttachment::kMaxPerMessage);
    options_.set_sensitive(has_chat && !running);
    if (const ChatConversation* current = controller_.chat()) {
        // The popover shows the selected chat's own settings; it is filled when the chat or its settings change, not while typing.
        const std::string print = current->id + "|" + std::to_string(current->max_tokens) + "|" + std::to_string(current->reference.size()) + (current->automatic_compaction ? "|a" : "|-");
        if (print != options_shown_) {
            options_shown_ = print;
            options_limit_.set_text(current->max_tokens > 0 ? std::to_string(current->max_tokens) : "");
            options_reference_.get_buffer()->set_text(current->reference);
            options_updating_ = true;
            options_auto_compact_.set_active(current->automatic_compaction);
            options_updating_ = false;
            const bool set = current->max_tokens > 0 || !current->reference.empty();
            options_.set_label(set ? "Options •" : "Options");
        }
    }
    draft_.set_sensitive(has_chat);
    placeholder_->set_visible(draft_.get_buffer()->get_char_count() == 0);
    {
        const ChatConversation* current = controller_.chat();
        header_title_.set_text(current ? current->title : "Chat");
    }
    plus_.set_sensitive(has_chat);
    thinking_.refresh();

    // The Tools control shows the selected chat's switches; a model that cannot call tools gets none.
    const bool can_call = controller_.chat_calls_tools();
    const ChatConversation* current = controller_.chat();
    const bool online = !controller_.home().empty() && network_settings::web(controller_.home());
    const std::string tools_print = (current ? current->id + (current->web ? "w" : "-") + (current->skills ? "s" : "-") + (current->mcp ? "m" : "-") : std::string("none")) + (can_call ? "c" : "-") + (online ? "o" : "-");
    if (tools_print != tools_shown_) {
        tools_shown_ = tools_print;
        tools_updating_ = true;
        tools_web_.set_active(current && current->web);
        tools_skills_.set_active(current && current->skills);
        tools_mcp_.set_active(current && current->mcp);
        tools_updating_ = false;
        int on = current ? (current->web && online ? 1 : 0) + (current->skills ? 1 : 0) + (current->mcp ? 1 : 0) : 0;
        tools_.set_label(can_call && current ? "Tools " + std::to_string(on) : "Tools");
        tools_subtitle_.set_text("This chat · " + std::to_string(on) + " on");
        tools_note_.set_text(!can_call ? chat::kNoTools : online ? "Chat never reads your files or runs commands." : "The internet is off on this computer, so the web tools are not offered. Change it in Settings, under Internet.");
        tools_.set_tooltip_text(can_call ? "What this chat may use: the web, skills and your MCP servers" : chat::kNoTools);
    }
    tools_web_.set_sensitive(can_call && online && !running);
    tools_skills_.set_sensitive(can_call && !running);
    tools_mcp_.set_sensitive(can_call && !running);
    tools_.set_sensitive(has_chat && !running && can_call);
}

Gtk::Widget* ChatPage::step_row(const Activity& step) {
    auto* row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
    if (step.state == "running") {
        auto* spinner = Gtk::make_managed<Gtk::Spinner>();
        spinner->start();
        row->append(*spinner);
    } else {
        auto* icon = Gtk::make_managed<Gtk::Image>();
        icon->set_from_icon_name(step.state == "completed" ? "emblem-ok-symbolic" : step.state == "denied" ? "action-unavailable-symbolic" : "dialog-error-symbolic");
        icon->add_css_class(step.state == "completed" ? "success" : step.state == "denied" ? "warning" : "error");
        row->append(*icon);
    }
    auto* name = Gtk::make_managed<Gtk::Label>();
    name->set_markup("<b>" + escape(label_of(step.tool)) + "</b>");
    auto* subject = dim_label(replace_all(step.subject, "\n", " "));
    subject->set_wrap(false);
    subject->set_ellipsize(Pango::EllipsizeMode::MIDDLE);
    subject->set_hexpand(true);
    row->append(*name);
    row->append(*subject);
    if (step.state == "running" || step.result.empty()) return row;
    auto* expander = Gtk::make_managed<Gtk::Expander>();
    expander->set_label_widget(*row);
    auto* result = text_label(utf8_prefix(step.result, 2000));
    result->add_css_class("monospace");
    result->add_css_class("code-block");
    result->add_css_class("caption");
    expander->set_child(*result);
    return expander;
}

Gtk::Widget* ChatPage::approval_card(const ApprovalRequest& request) {
    auto* card = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 10);
    card->add_css_class("approval-card");
    auto* top = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 14);
    top->append(*pose_picture(pose::approval, 28, "waiting for your decision"));
    auto* heading = Gtk::make_managed<Gtk::Label>(visible::text(request.title));
    heading->set_xalign(0);
    heading->set_wrap(true);
    heading->set_hexpand(true);
    heading->add_css_class("heading");
    top->append(*heading);
    card->append(*top);
    if (!request.detail.empty()) {
        auto* detail = text_label(visible::text(visible::part(request.detail, 1200)));
        detail->add_css_class("dim-label");
        if (request.tool != "network") detail->add_css_class("monospace");
        card->append(*detail);
    }
    auto* buttons = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
    auto* once = Gtk::make_managed<Gtk::Button>("Once");
    once->add_css_class("suggested-action");
    const auto counts = answers_count(*card);
    once->signal_clicked().connect([this, counts] { if (counts()) controller_.answer_chat(ChatAnswer::Once); });
    auto* always = Gtk::make_managed<Gtk::Button>("Always");
    always->set_tooltip_text(request.tool == "network" ? "Keep this host for every chat on this computer" : "Keep this call allowed in Chat");
    always->signal_clicked().connect([this, counts] { if (counts()) controller_.answer_chat(ChatAnswer::Always); });
    auto* spacer = Gtk::make_managed<Gtk::Box>();
    spacer->set_hexpand(true);
    auto* no = Gtk::make_managed<Gtk::Button>("No");
    no->signal_clicked().connect([this, counts] { if (counts()) controller_.answer_chat(ChatAnswer::No); });
    buttons->append(*once);
    buttons->append(*always);
    buttons->append(*spacer);
    buttons->append(*no);
    card->append(*buttons);
    return card;
}

void ChatPage::refresh() {
    // ---- list ----
    std::string list_print = controller_.chat_selection;
    for (const ChatConversation& chat : controller_.chats()) list_print += "|" + chat.id + chat.title;
    if (list_print != list_shown_) {
        list_shown_ = list_print;
        updating_ = true;
        while (Gtk::Widget* child = list_.get_first_child()) list_.remove(*child);
        for (const ChatConversation& chat : controller_.chats()) {
            auto* title = Gtk::make_managed<Gtk::Label>(chat.title);
            title->set_xalign(0);
            title->set_ellipsize(Pango::EllipsizeMode::END);
            title->set_hexpand(true);
            auto* remove = Gtk::make_managed<Gtk::Button>();
            remove->set_icon_name("user-trash-symbolic");
            remove->add_css_class("flat");
            remove->set_tooltip_text("Delete this chat");
            gtk_accessible_update_property(GTK_ACCESSIBLE(remove->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, ("Delete chat " + chat.title).c_str(), -1);
            const std::string id = chat.id;
            remove->signal_clicked().connect([this, id] { controller_.delete_chat(id); });
            auto* line = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
            line->append(*title);
            line->append(*remove);
            auto* row = Gtk::make_managed<Gtk::ListBoxRow>();
            row->set_child(*line);
            row->set_name(chat.id);
            list_.append(*row);
            if (chat.id == controller_.chat_selection) list_.select_row(*row);
        }
        updating_ = false;
    }

    // ---- what is typed, and attachments waiting to be sent ----
    show_draft();
    const std::vector<ChatAttachment>& files = controller_.chat_draft().files;
    std::string attachment_print;
    for (const ChatAttachment& file : files) attachment_print += file.name + "|";
    if (attachment_print != attachments_shown_) {
        attachments_shown_ = attachment_print;
        clear(attachments_);
        for (const ChatAttachment& file : files) {
            auto* chip = Gtk::make_managed<Gtk::Button>("📎 " + file.name + "  ✕");
            chip->add_css_class("flat");
            chip->add_css_class("caption");
            chip->set_tooltip_text("Remove " + file.name);
            const std::string name = file.name;
            chip->signal_clicked().connect([this, name] { controller_.detach_from_chat(name); });
            attachments_.append(*chip);
        }
        attachments_.set_visible(!files.empty());
    }

    // ---- conversation ----
    // The saved messages' widgets are kept; new messages are added after them; the answer being written is one live
    // part at the end, updated row by row (docs/design/live-runs.md).
    const ChatConversation* chat = controller_.chat();
    const bool answering = controller_.answering_here();
    const std::string chat_id = chat ? chat->id : "none";
    const size_t count = chat ? chat->messages.size() : 0;
    const bool hint = (!chat || chat->messages.size() <= 1) && !answering;
    const std::string start = chat_id + (hint ? "|hint" : "");
    // A question that got no answer takes in the next message, so the last one on the page may have more in it now.
    const bool more = shown_messages_ > 0 && shown_messages_ <= count && chat->messages[shown_messages_ - 1].content != shown_last_;
    if (start != shown_chat_ || count < shown_messages_ || more) {
        shown_chat_ = start;
        shown_messages_ = 0;
        live_box_ = nullptr;
        live_view_.reset();
        live_shown_.clear();
        clear(transcript_);
        pinned_ = true;
        if (hint) {
            auto* note = dim_label(chat ? "Ask anything. Chat cannot read your project, edit files or run commands; use Code for that. With Tools it can read the web, use skills and call your MCP servers, asking first."
                                        : "Talk a problem through with the running model. Chats are saved on this computer. Choose New Chat to begin.");
            note->set_wrap(true);
            note->set_justify(Gtk::Justification::CENTER);
            note->set_halign(Gtk::Align::CENTER);
            auto* face = pose_picture(pose::listening, 88, "listening");
            face->set_margin_top(60);
            transcript_.append(*face);
            transcript_.append(*note);
        }
        Glib::signal_idle().connect_once([this] { scroll_to_latest(); });
    }
    const bool failed = !answering && chat && !chat->messages.empty() && chat->messages.back().role == "user";
    // Why there is no answer is known for the chat answered last.
    const std::string problem = chat && chat->id == controller_.running_chat ? controller_.chat_problem : "";
    std::string live_print;
    if (answering) live_print = "run|" + controller_.chat_sending + "|" + (controller_.chat_approval ? std::to_string(controller_.chat_approval->number) : "");
    else if (failed) live_print = "failed|" + problem;
    if (count > shown_messages_ || live_print != live_shown_) {
        // The live part goes before the saved messages that now hold it are added; an approval changes only its card.
        const bool same_run = live_box_ && answering && count == shown_messages_ && starts_with(live_shown_, "run|" + controller_.chat_sending + "|");
        if (live_box_ && !same_run) {
            transcript_.remove(*live_box_);
            live_box_ = nullptr;
            live_view_.reset();
            live_shown_.clear();
        }
        if (same_run) {
            clear(*approval_slot_);
            if (controller_.chat_approval) approval_slot_->append(*approval_card(*controller_.chat_approval));
            live_shown_ = live_print;
        }
    }
    for (size_t i = shown_messages_; chat && i < count; i++) {
        if (Gtk::Widget* made = message_widget(*chat, i)) transcript_.append(*made);
    }
    shown_messages_ = count;
    shown_last_ = count > 0 ? chat->messages.back().content : "";
    if (!live_box_ && !live_print.empty()) {
        live_shown_ = live_print;
        live_box_ = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 16);
        if (answering) {
            // The message being answered, until the saved conversation holds it, then the answer as it is written.
            if (!trim(controller_.chat_sending).empty()) live_box_->append(*request_bubble(controller_.chat_sending));
            live_view_ = std::make_unique<LiveView>(true, chat_tables);
            if (open_settings) live_view_->on_search_settings(open_settings);
            live_box_->append(live_view_->widget());
            live_view_->update(controller_.chat_turn);
            approval_slot_ = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
            if (controller_.chat_approval) approval_slot_->append(*approval_card(*controller_.chat_approval));
            live_box_->append(*approval_slot_);
        } else {
            // The question was saved but no answer came back.
            auto* row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 10);
            row->append(*pose_picture(pose::failed, 28, "no answer"));
            auto* note = wrapped(problem.empty() ? "No answer arrived. Send the message again to retry." : "No answer arrived: " + problem);
            note->add_css_class("error");
            note->set_hexpand(true);
            row->append(*note);
            live_box_->append(*row);
        }
        transcript_.append(*live_box_);
    }
    refresh_gate();
    refresh_buttons();
}

bool ChatPage::says(const std::string& problem) const {
    return !problem.empty() && (live_shown_ == "failed|" + problem || (context_text_.get_visible() && context_text_.get_text().raw() == problem));
}

void ChatPage::refresh_gate() {
    gate_ = controller_.send_gate();
    const bool loading = gate_.kind == models_view::SendGate::Kind::Loading;
    const std::string held = controller_.held_line(true);
    held_row_.set_visible(!held.empty() && controller_.chat() != nullptr);
    held_text_.set_text(held);
    held_cancel_.set_tooltip_text(loading ? "Keep the message in the box and stop loading the model" : "Keep the message in the box");
    const bool blocked = gate_.blocks() && controller_.chat() != nullptr;
    gate_row_.set_visible(blocked);
    const std::string line = blocked || !held.empty() ? "" : controller_.chat_line();
    context_text_.set_visible(!line.empty());
    context_text_.set_text(line);
    if (!blocked) return;
    gate_text_.set_text(gate_.text());
    const bool known = gate_.kind == models_view::SendGate::Kind::StoppedKnown;
    gate_load_.set_visible(known);
    gate_load_.set_label("Load " + gate_.name);
    gate_load_.set_tooltip_text("Start " + gate_.name + " with the context and device it used last");
    gate_load_.set_sensitive(controller_.starting_path.empty());
}

Gtk::Widget* ChatPage::message_widget(const ChatConversation& chat, size_t index) {
    const ChatMessage& message = chat.messages[index];
    if (message.role == "user") return request_bubble(shown(message.content));
    if (message.role != "assistant") return nullptr;
    // What the model thought, its text before tool calls and the calls themselves, drawn as they were live.
    live::Turn items;
    const auto thought = std::find_if(chat.steps.begin(), chat.steps.end(), [&](const Activity& step) { return step.id == "thinking:" + std::to_string(index); });
    const auto now = live::Clock::now();
    if (thought != chat.steps.end()) {
        live::Item item;
        item.kind = live::ItemKind::Thinking;
        item.text = thought->result;
        item.state = "completed";
        item.closed = true;
        // With its time kept the row reads "Thought for 12s", as it did live; without it, "Thought".
        const int thought_seconds = std::atoi(thought->subject.c_str());
        item.replayed = thought_seconds <= 0;
        item.started = now - std::chrono::seconds(thought_seconds);
        item.ended = now;
        items.add(std::move(item));
    }
    if (!message.tool_calls.empty()) {
        if (!trim(message.content).empty()) {
            live::Item text;
            text.kind = live::ItemKind::Text;
            text.text = message.content;
            text.state = "completed";
            text.closed = true;
            items.add(std::move(text));
        }
        for (const ToolCall& call : message.tool_calls) {
            const auto found = std::find_if(chat.steps.begin(), chat.steps.end(), [&](const Activity& step) { return step.id == call.id; });
            Activity step;
            if (found != chat.steps.end()) step = *found;
            else {
                step.tool = call.name;
                step.state = "failed";
                step.subject = "not run";
            }
            live::Item row;
            row.kind = live::ItemKind::Tool;
            row.tool = step.tool;
            row.subject = step.subject;
            row.state = step.state == "running" ? "failed" : step.state;
            row.activity = step;
            row.closed = true;
            row.started = row.ended = now;
            items.add(std::move(row));
        }
    }
    auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 8);
    if (!items.items.empty()) {
        LiveView view(false, chat_tables);
        if (open_settings) view.on_search_settings(open_settings);
        view.update(items);
        box->append(view.widget());
    }
    if (message.tool_calls.empty()) {
        // A reply is plain text in the column, with no speaker line; a table in it is laid out as a grid with a chart.
        Gtk::Widget* answer = answer_view(message.content, chat_tables);
        answer->add_css_class("answer");
        box->append(*answer);
    }
    return box;
}

void ChatPage::scroll_to_latest() {
    const auto adjustment = transcript_scroll_.get_vadjustment();
    scrolling_ = true;
    adjustment->set_value(adjustment->get_upper() - adjustment->get_page_size());
    scrolling_ = false;
    pinned_ = true;
}

void ChatPage::live_frame() {
    if (live_view_ && controller_.answering_here()) live_view_->update(controller_.chat_turn);
}

void ChatPage::live_tick() {
    if (live_view_ && controller_.answering_here()) live_view_->tick(controller_.chat_turn);
}

}  // namespace mason::app
