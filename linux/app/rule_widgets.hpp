// A project's saved rules in the app (docs/design/review-fixes.md §1): the row in Settings that adds one, and "Always
// Allow…" on a question. And the command a question is about, all of it (§22), and when an answer to a question counts.
#pragma once
#include <adwaita.h>
#include <gtkmm.h>

#include <functional>
#include <string>

#include "agent.hpp"

namespace mason::app {

/// What the row that adds a rule is set to. The page keeps it while it is rebuilt.
struct NewRule {
    bool allow = true, edits = false;
};

/// The row that adds a rule: what it does, what it is for, its text and Add rule. `add` keeps the rule, or throws with what
/// is wrong with it; that shows under the row.
GtkWidget* add_rule_row(NewRule& rule, std::function<void(const std::string& typed)> add);

/// "Always Allow…" on a question: the rule it would save, which the user can change. `save` keeps it and allows, or throws
/// with what is wrong with it. Nothing when no rule could answer for the request.
Gtk::Widget* always_allow(const ApprovalRequest& request, std::function<void(const std::string& typed)> save);

/// A command as it can be shown, in a monospace box that wraps and scrolls past about eight lines.
Gtk::Widget* command_box(const std::string& command);

/// Whether an answer on a question's card counts: once the card has been on screen for 0.4 seconds, each time it comes into
/// view. A double click that answered one question never answers the next, which nobody has read yet.
std::function<bool()> answers_count(Gtk::Widget& card);

}  // namespace mason::app
