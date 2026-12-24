// Mason Agent for Linux: a GTK 4 and libadwaita app over the masoncore engine.
#include <adwaita.h>
#include <clocale>
#include <gtkmm.h>
#include <iostream>

#include "controller.hpp"
#include "design.hpp"
#include "gpu_lock.hpp"
#include "window.hpp"

int main(int argc, char** argv) {
    // Inside the sandbox this program is started as the forwarder to Mason's network relay.
    if (const auto forwarded = mason::network::maybe_forward(argc, argv)) return *forwarded;
    // The system's language, except for how it writes numbers: Mason's own words are English, and its numbers go into
    // files, pages and commands, where 1240.5 has a point. GTK and gtkmm would each set all of it when they start.
    std::setlocale(LC_ALL, "");
    std::setlocale(LC_NUMERIC, "C");
    gtk_disable_setlocale();
    Glib::set_init_to_users_preferred_locale(false);
    // The app's requests take their turn on the GPU ahead of background runs.
    mason::gpu_lock::configure(mason::data_home(), false);
    // It reads its command line (`--open-session FILE --design FRAME`, docs/design/design-tools.md §9.4); a second
    // `mason-agent …` hands its arguments to the one already running.
    auto application = Gtk::Application::create("site.masonagent.MasonAgent", Gio::Application::Flags::HANDLES_COMMAND_LINE);
    // The last net under every button, timer and drawing. gtkmm ends the program for an error nobody caught there; with
    // this it is written down, and Mason goes on.
    Glib::add_exception_handler([] {
        try {
            throw;
        } catch (const std::exception& error) {
            std::cerr << "Mason went on after an error: " << error.what() << std::endl;
        }
    });
    std::unique_ptr<mason::app::Controller> controller;
    std::unique_ptr<mason::app::MainWindow> window;

    application->signal_startup().connect([&] {
        adw_init();
        application->set_accel_for_action("app.new-session", "<Control>n");
        application->set_accel_for_action("app.quit", "<Control>q");
    });
    application->signal_activate().connect([&] {
        if (!window) {
            controller = std::make_unique<mason::app::Controller>();
            window = std::make_unique<mason::app::MainWindow>(*application, *controller);
            application->add_action("new-session", [&] { controller->new_session(); });
            application->add_action("quit", [&] { application->quit(); });
        }
        window->present();
    });
    application->signal_command_line().connect([&](const Glib::RefPtr<Gio::ApplicationCommandLine>& line) {
        int count = 0;
        char** given = line->get_arguments(count);
        std::vector<std::string> arguments;
        for (int i = 1; i < count; i++) arguments.emplace_back(given[i] ? given[i] : "");
        g_strfreev(given);
        application->activate();
        const mason::design::OpenRequest open = mason::design::parse_open_arguments(arguments);
        if (!open.session_file.empty() && controller && window) {
            // The session from the terminal is selected (an id already here is not copied), then Design opens on the frame.
            if (controller->open_handed_off(open.session_file)) window->open_design(open.frame);
        } else if (!open.frame.empty() && window) {
            window->open_design(open.frame);
        }
        return 0;
    }, false);
    const int status = application->run(argc, argv);
    // The window goes first; the controller then stops any run and the model it started.
    window.reset();
    controller.reset();
    return status;
}
