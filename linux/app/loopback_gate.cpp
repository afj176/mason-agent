#include "loopback_gate.hpp"

#ifdef MASON_HAVE_WEBKIT
#include "preview.hpp"

#include <cstring>
#include <functional>
#include <set>
#include <utility>

#include <unistd.h>

namespace mason::app {
namespace {

/// What one view waits with until the rules are in place.
struct Gate {
    WebKitWebView* view = nullptr;
    bool open = false;
    std::function<void()> held;
};

/// The rules, compiled once for every view, and the views that wait for them. When they can't be compiled the views go on
/// waiting, and the next page asked for has them compiled again, for all.
WebKitUserContentFilter* rules = nullptr;
bool compiling = false;
std::set<Gate*>& waiting() {
    static auto* gates = new std::set<Gate*>;  // for as long as Mason runs: a view may be freed after everything else
    return *gates;
}

void pass(Gate& gate) {
    waiting().erase(&gate);
    webkit_user_content_manager_add_filter(webkit_web_view_get_user_content_manager(gate.view), rules);
    gate.open = true;
    if (const std::function<void()> page = std::exchange(gate.held, nullptr)) page();
}

void compiled(GObject* store, GAsyncResult* result, gpointer) {
    compiling = false;
    rules = webkit_user_content_filter_store_save_finish(WEBKIT_USER_CONTENT_FILTER_STORE(store), result, nullptr);
    g_object_unref(store);
    while (rules && !waiting().empty()) pass(**waiting().begin());
}

void ask(Gate& gate) {
    if (rules) return pass(gate);
    waiting().insert(&gate);
    if (std::exchange(compiling, true)) return;
    const fs::path folder = fs::temp_directory_path() / ("mason-web-filters-" + std::to_string(getuid()));
    GBytes* text = g_bytes_new_static(preview::kLoopbackOnly, std::strlen(preview::kLoopbackOnly));
    webkit_user_content_filter_store_save(webkit_user_content_filter_store_new(folder.c_str()), "mason-loopback-only", text, nullptr, compiled, nullptr);
    g_bytes_unref(text);
}

Gate& gate_of(GtkWidget* view) { return *static_cast<Gate*>(g_object_get_data(G_OBJECT(view), "mason-gate")); }

void load(GtkWidget* view, std::function<void()> page) {
    Gate& gate = gate_of(view);
    if (gate.open) return page();
    gate.held = std::move(page);
    ask(gate);
}

/// A navigation to anywhere but this computer is refused: these views are for the project, not for the web.
gboolean decide(WebKitWebView*, WebKitPolicyDecision* decision, WebKitPolicyDecisionType type, gpointer) {
    if (type != WEBKIT_POLICY_DECISION_TYPE_NAVIGATION_ACTION && type != WEBKIT_POLICY_DECISION_TYPE_NEW_WINDOW_ACTION) return FALSE;
    WebKitNavigationAction* action = webkit_navigation_policy_decision_get_navigation_action(WEBKIT_NAVIGATION_POLICY_DECISION(decision));
    const char* uri = webkit_uri_request_get_uri(webkit_navigation_action_get_request(action));
    if (uri && preview::loopback(uri) && type == WEBKIT_POLICY_DECISION_TYPE_NAVIGATION_ACTION) return FALSE;
    webkit_policy_decision_ignore(decision);
    return TRUE;
}

/// The moment a page's script follows a link, WebKit looks up the name of that computer and connects to it: before it asks
/// `decide`, and without a look at the rules. A name alone can carry something away. So whatever isn't for this computer is
/// sent to a port of it where nobody listens. One network serves every view.
void stay_here(WebKitWebView* view) {
    static bool done = false;
    if (std::exchange(done, true)) return;
    const char* const here[] = {"127.0.0.1", "localhost", "::1", nullptr};
    WebKitNetworkProxySettings* settings = webkit_network_proxy_settings_new("http://127.0.0.1:9", here);
    webkit_network_session_set_proxy_settings(webkit_web_view_get_network_session(view), WEBKIT_NETWORK_PROXY_MODE_CUSTOM, settings);
    webkit_network_proxy_settings_free(settings);
}

}  // namespace

GtkWidget* project_web_view(WebKitUserContentManager* manager, GtkWidget* beside) {
    GtkWidget* view = GTK_WIDGET(g_object_new(WEBKIT_TYPE_WEB_VIEW, "user-content-manager", manager, "related-view", beside, nullptr));
    g_signal_connect(view, "decide-policy", G_CALLBACK(decide), nullptr);
    stay_here(WEBKIT_WEB_VIEW(view));
    auto* gate = new Gate;
    gate->view = WEBKIT_WEB_VIEW(view);
    g_object_set_data_full(G_OBJECT(view), "mason-gate", gate, +[](gpointer data) {
        waiting().erase(static_cast<Gate*>(data));
        delete static_cast<Gate*>(data);
    });
    ask(*gate);
    return view;
}

void show_address(GtkWidget* view, const std::string& address) {
    load(view, [view, address] { webkit_web_view_load_uri(WEBKIT_WEB_VIEW(view), address.c_str()); });
}

void show_html(GtkWidget* view, const std::string& html, const std::string& address) {
    load(view, [view, html, address] { webkit_web_view_load_html(WEBKIT_WEB_VIEW(view), html.c_str(), address.empty() ? nullptr : address.c_str()); });
}

void reload_page(GtkWidget* view) {
    Gate& gate = gate_of(view);
    if (gate.open) webkit_web_view_reload(gate.view);
    else ask(gate);
}

}  // namespace mason::app
#endif
