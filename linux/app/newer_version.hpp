// Newer versions of the models that are here (docs/design/model-pages.md §7): the card, Files and a model's page in Discover
// say so from one list, and one button gets it.
#pragma once
#include "models_parts.hpp"

namespace mason::app {

class Controller;

/// "Newer version available" with its button, or how far it is. Nothing when there is none. `see_why` opens the page that says
/// why the download stopped.
Gtk::Widget* newer_line(Controller& controller, const LocalModel& model, std::function<void()> see_why);
/// The same under a name in Files, where a download has a place of its own.
Gtk::Widget* newer_small(Controller& controller, const LocalModel& model);
/// What those two show, to know when they are out of date.
std::string newer_print(Controller& controller, const LocalModel& model);

}  // namespace mason::app
