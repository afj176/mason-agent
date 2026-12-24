// The web views that show the project's pages: Preview, a page opened in Files, and every frame of the Design tab. They
// load only from this computer (docs/design/design-tools.md §6).
#pragma once
#ifdef MASON_HAVE_WEBKIT
#include <string>

#include <webkit/webkit.h>

namespace mason::app {

/// A view for the project's pages: it navigates only on this computer, and nothing a page does reaches another one
/// (preview::kLoopbackOnly). `beside`: a view whose web process this one shares, or nullptr for a process of its own.
GtkWidget* project_web_view(WebKitUserContentManager* manager, GtkWidget* beside = nullptr);

/// Shows an address, or HTML that stands at one, in a view of project_web_view: now, or as soon as the rules are in
/// place, because what a page asks for before that would go out. Of several asked for meanwhile, the last. While the
/// rules can't be compiled nothing is shown, and the next page asked for tries again.
void show_address(GtkWidget* view, const std::string& address);
void show_html(GtkWidget* view, const std::string& html, const std::string& address = "");
/// Reads the page again.
void reload_page(GtkWidget* view);

}  // namespace mason::app
#endif
