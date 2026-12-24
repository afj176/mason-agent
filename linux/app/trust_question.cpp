// The questions before Mason works in a folder, and before it starts a command from the project's own files
// (docs/design/review-fixes.md §4).
#include <adwaita.h>
#include <gtkmm.h>

#include "project_command.hpp"
#include "trust.hpp"
#include "visible.hpp"
#include "window.hpp"

namespace mason::app {

void MainWindow::ask_trust(const std::string& folder) {
    // The path in full, in bold: it is what the user is asked about.
    const std::string body = "<b>" + Glib::Markup::escape_text(visible::line(Glib::filename_display_name(folder))).raw() + "</b>\n\n" + Glib::Markup::escape_text(trust::kText).raw();
    // After the dialog has closed: what goes on may ask something of its own.
    auto respond = +[](GObject*, const char* response, gpointer self) {
        const bool yes = response && std::string(response) == "trust";
        Glib::signal_idle().connect_once([window = static_cast<MainWindow*>(self), yes] { window->controller_.answer_trust(yes); });
    };
    // Return and Escape both cancel: trusting a folder takes a choice.
#if ADW_CHECK_VERSION(1, 5, 0)
    AdwDialog* dialog = adw_alert_dialog_new(trust::kTitle, body.c_str());
    adw_alert_dialog_set_body_use_markup(ADW_ALERT_DIALOG(dialog), TRUE);
    adw_alert_dialog_add_response(ADW_ALERT_DIALOG(dialog), "cancel", trust::kCancel);
    adw_alert_dialog_add_response(ADW_ALERT_DIALOG(dialog), "trust", trust::kAccept);
    adw_alert_dialog_set_response_appearance(ADW_ALERT_DIALOG(dialog), "trust", ADW_RESPONSE_SUGGESTED);
    adw_alert_dialog_set_default_response(ADW_ALERT_DIALOG(dialog), "cancel");
    adw_alert_dialog_set_close_response(ADW_ALERT_DIALOG(dialog), "cancel");
    g_signal_connect(dialog, "response", G_CALLBACK(respond), this);
    adw_dialog_present(dialog, GTK_WIDGET(window_));
#else
    GtkWidget* dialog = adw_message_dialog_new(GTK_WINDOW(window_), trust::kTitle, body.c_str());
    adw_message_dialog_set_body_use_markup(ADW_MESSAGE_DIALOG(dialog), TRUE);
    adw_message_dialog_add_response(ADW_MESSAGE_DIALOG(dialog), "cancel", trust::kCancel);
    adw_message_dialog_add_response(ADW_MESSAGE_DIALOG(dialog), "trust", trust::kAccept);
    adw_message_dialog_set_response_appearance(ADW_MESSAGE_DIALOG(dialog), "trust", ADW_RESPONSE_SUGGESTED);
    adw_message_dialog_set_default_response(ADW_MESSAGE_DIALOG(dialog), "cancel");
    adw_message_dialog_set_close_response(ADW_MESSAGE_DIALOG(dialog), "cancel");
    g_signal_connect(dialog, "response", G_CALLBACK(respond), this);
    gtk_window_present(GTK_WINDOW(dialog));
#endif
}

bool MainWindow::trusted_to_send(Gtk::Button& button) {
    const Session* session = controller_.session();
    return !session || controller_.trusts(session->workspace, [&button] { g_signal_emit_by_name(button.gobj(), "clicked"); });
}

void MainWindow::when_trusted(const std::function<void()>& work) {
    const Session* session = controller_.session();
    if (session && controller_.trusts(session->workspace, work)) work();
}

void MainWindow::open_folder(const std::string& folder) {
    if (!controller_.trusts(folder, [this, folder] { open_folder(folder); })) return;
    controller_.pick_project(folder);
    adw_view_stack_set_visible_child_name(stack_, "code");
}

// ---- the project's server, for the Website panel ----

void MainWindow::close_web_question() {
    if (web_question_) website_.remove(*web_question_);
    web_question_ = nullptr;
}

void MainWindow::start_server() {
    const Session* session = controller_.session();
    if (!session) return;
    close_web_question();
    const std::string workflow = trim(web_workflow_.get_text()), digits = trim(web_port_.get_text()), folder = session->workspace;
    if (workflow.empty() || digits.empty() || digits.size() > 5 || digits.find_first_not_of("0123456789") != std::string::npos) {
        web_note_.set_text("Name the workflow that starts the server, and the port it listens on.");
        return;
    }
    if (!controller_.trusts(folder, [this] { start_server(); })) return;
    const int port = std::stoi(digits);
    project_command::Server server;
    try {
        server = project_command::server(workflow, Workspace(folder), *session, controller_.home());
    } catch (const std::exception& error) {
        web_note_.set_text(error.what());
        return;
    }
    if (server.answer == project_command::Server::Answer::Starts) {
        run_server(folder, workflow, server.command, port);
        return;
    }
    if (server.answer == project_command::Server::Answer::Refused) {
        web_note_.set_text(project_command::kRefused);
        return;
    }
    // The command, what it is under it, and the two answers, as a run's own question shows them. A new card each time: one
    // that is filled again keeps the height of the question before.
    auto* card = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 8);
    card->add_css_class("approval-card");
    const auto words = [card](const std::string& text, std::initializer_list<const char*> looks) {
        auto* label = Gtk::make_managed<Gtk::Label>(visible::text(visible::part(text, 20000)));
        label->set_xalign(0);
        label->set_wrap(true);
        label->set_wrap_mode(Pango::WrapMode::WORD_CHAR);
        label->set_selectable(true);
        for (const char* look : looks) label->add_css_class(look);
        card->append(*label);
    };
    words(server.question.title, {"monospace", "command-box"});  // all of it: the panel scrolls
    words(server.question.detail, {"dim-label", "caption"});
    auto* buttons = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
    auto* allow = Gtk::make_managed<Gtk::Button>("Allow Once");
    allow->add_css_class("suggested-action");
    auto* decline = Gtk::make_managed<Gtk::Button>("Decline");
    // After the click is done: the answer takes these buttons away.
    allow->signal_clicked().connect([this, folder, workflow, shown = server.command, port, id = session->id] {
        Glib::signal_idle().connect_once([this, folder, workflow, shown, port, id] {
            if (!web_question_) return;
            close_web_question();
            project_command::allow_server(shown, id);
            run_server(folder, workflow, shown, port);
        });
    });
    decline->signal_clicked().connect([this] {
        Glib::signal_idle().connect_once([this] {
            close_web_question();
            web_note_.set_text("The server was not started.");
        });
    });
    buttons->append(*allow);
    buttons->append(*decline);
    card->append(*buttons);
    website_.insert_child_after(*card, *web_note_.get_prev_sibling());
    web_question_ = card;
    web_note_.set_text("");
}

void MainWindow::run_server(const std::string& folder, const std::string& workflow, const std::string& command, int port) {
    web_server_.set_sensitive(false);
    web_note_.set_text("Starting " + workflow + " with your account, and waiting for port " + std::to_string(port) + "…");
    server_start_.start([this, folder, workflow, command, port](const CancelToken& closing) {
        std::string problem;
        try {
            server_started_ = std::make_shared<preview::DevServer>(Workspace(folder), workflow, command, port, closing);
        } catch (const std::exception& error) {
            problem = error.what();
        }
        if (is_cancelled(closing)) return;
        Glib::signal_idle().connect_once([this, folder, problem] {
            web_server_.set_sensitive(true);
            const std::shared_ptr<preview::DevServer> started = std::move(server_started_);
            // Another project is shown by now: this one's server ends here.
            if (folder != pages_root_) return;
            if (!started) { web_note_.set_text(problem); return; }
            dev_server_ = started;
            web_server_.set_label("Stop");
            web_address_.set_text(started->address());
            open_address(started->address());
        });
    });
}

}  // namespace mason::app
