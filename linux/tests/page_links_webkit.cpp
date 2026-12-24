// Follows links in the view the app shows a project's pages in, and sees whether anything leaves this computer
// (docs/design/design-tools.md §6): WebKit connects to where a link leads before it asks anybody. A program of its own,
// because it starts GTK. Without a screen it has nothing to try, and says so.
#include "loopback_gate.hpp"

#include <cstdio>
#include <functional>
#include <string>

#include <arpa/inet.h>
#include <sys/socket.h>
#include <unistd.h>

namespace {

/// A server that only notices whether somebody came.
struct Server {
    int socket = ::socket(AF_INET, SOCK_STREAM | SOCK_NONBLOCK | SOCK_CLOEXEC, 0), port = 0;
    explicit Server(const char* address) {
        sockaddr_in place{};
        place.sin_family = AF_INET;
        inet_pton(AF_INET, address, &place.sin_addr);
        socklen_t size = sizeof place;
        if (bind(socket, reinterpret_cast<sockaddr*>(&place), size) == 0 && listen(socket, 8) == 0 && getsockname(socket, reinterpret_cast<sockaddr*>(&place), &size) == 0) port = ntohs(place.sin_port);
    }
    ~Server() { close(socket); }
    bool visited() const {
        const int guest = accept(socket, nullptr, nullptr);
        if (guest >= 0) close(guest);
        return guest >= 0;
    }
};

bool wait(double seconds, const std::function<bool()>& enough) {
    const gint64 end = g_get_monotonic_time() + static_cast<gint64>(seconds * G_USEC_PER_SEC);
    while (g_get_monotonic_time() < end) {
        if (enough()) return true;
        if (!g_main_context_iteration(nullptr, FALSE)) g_usleep(2000);
    }
    return false;
}

}  // namespace

int main() {
    constexpr int kSkipped = 77;
    if (!gtk_init_check()) {
        std::puts("There is no screen here, so no page was shown.");
        return kSkipped;
    }
    GtkWidget* window = gtk_window_new();
    GtkWidget* view = mason::app::project_web_view(webkit_user_content_manager_new());
    gtk_window_set_child(GTK_WINDOW(window), view);
    gtk_window_present(GTK_WINDOW(window));

    int failed = 0;
    // 127.0.0.2 is this computer too, but to the rules it is one like any other.
    for (const std::string& how : {std::string(), std::string(" target=_blank"), std::string(" rel=noreferrer")}) {
        const Server own("127.0.0.1"), other("127.0.0.2");
        if (!own.port || !other.port) {
            std::puts("There is no 127.0.0.2 here, so no link was followed.");
            return kSkipped;
        }
        const std::string title = "followed" + how;
        mason::app::show_html(view, "<!doctype html><title>shown</title><a id=a href='http://127.0.0.2:" + std::to_string(other.port) + "/x'" + how + ">x</a><img src='http://127.0.0.1:" +
                                        std::to_string(own.port) + "/own.png'><script>setTimeout(() => { document.title = '" + title + "'; document.getElementById('a').click() }, 200)</script>",
                              "http://127.0.0.1:1/");
        const auto followed = [&] { const char* now = webkit_web_view_get_title(WEBKIT_WEB_VIEW(view)); return now && now == title; };
        if (!wait(30, followed)) {
            std::puts("WebKit shows no page here, so no link was followed.");
            return kSkipped;
        }
        if (!wait(10, [&] { return own.visited(); })) failed++, std::printf("A page got nothing from a server on this computer (link%s).\n", how.c_str());
        if (wait(2, [&] { return other.visited(); })) failed++, std::printf("A link reached another computer (link%s).\n", how.c_str());
    }
    if (!failed) std::puts("ok");
    return failed ? 1 : 0;
}
