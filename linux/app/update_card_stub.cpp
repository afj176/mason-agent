// Stand-ins for the shared contracts of docs/design/updates-models.md, until the updates and models work (PR #84,
// tf-linux-models) lands on this branch: the update card has nothing to say yet, the model chip reads the running
// endpoint, every local model can be picked and nothing loads in the background. Delete this file, and its line in
// meson.build, when update_card.cpp and controller_models.cpp arrive.
#include "window.hpp"

namespace mason::app {

Gtk::Widget& MainWindow::update_card() {
    if (!update_card_) {
        update_card_ = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
        update_card_->set_visible(false);
    }
    return *update_card_;
}

void MainWindow::refresh_update_card() {}

Controller::ModelChip Controller::model_chip() const {
    using State = ModelChip::State;
    if (!starting_path.empty()) return {State::Loading, "Loading " + fs::path(starting_path).stem().string(), ""};
    if (!endpoint) return {State::None, "No model running", ""};
    const bool local = endpoint->url.find("127.0.0.1") != std::string::npos || endpoint->url.find("localhost") != std::string::npos;
    return {State::Ready, endpoint_name + (local ? " · local" : ""), ""};
}

bool Controller::model_ready() const { return endpoint.has_value(); }

void Controller::cancel_load() {}

Controller::PickState Controller::pick_state(const std::string&) const { return {}; }

}  // namespace mason::app
