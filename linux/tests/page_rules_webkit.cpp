// Gives content rules to WebKit itself. In a file of its own, because WebKit's header brings all of GTK's.
#include <webkit/webkit.h>

#include <string>

/// What WebKit says of a list of content rules: nothing when it takes them, and why not otherwise.
std::string webkit_refuses(const std::string& rules, const std::string& folder) {
    struct Answer {
        bool given = false;
        std::string problem = "WebKit did not answer";
    };
    static Answer answer;
    answer = {};
    WebKitUserContentFilterStore* store = webkit_user_content_filter_store_new(folder.c_str());
    GBytes* text = g_bytes_new(rules.data(), rules.size());
    webkit_user_content_filter_store_save(store, "rules", text, nullptr, +[](GObject* source, GAsyncResult* result, gpointer) {
        GError* error = nullptr;
        WebKitUserContentFilter* filter = webkit_user_content_filter_store_save_finish(WEBKIT_USER_CONTENT_FILTER_STORE(source), result, &error);
        answer = {true, filter ? "" : error ? error->message : "WebKit gave no filter"};
        if (filter) webkit_user_content_filter_unref(filter);
        g_clear_error(&error);
    }, nullptr);
    g_bytes_unref(text);
    const gint64 end = g_get_monotonic_time() + 60 * G_USEC_PER_SEC;
    while (!answer.given && g_get_monotonic_time() < end) {
        if (!g_main_context_iteration(nullptr, FALSE)) g_usleep(2000);
    }
    if (answer.given) g_object_unref(store);
    return answer.problem;
}
