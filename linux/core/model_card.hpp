// What the Models card, the title bar list and `/models` say about a model on this computer (docs/design/models-page.md):
// its state, the context sizes and the memory each needs, how graphics memory is shared, and the buttons. The rules
// only; the app and the command line draw them. Sizes come from model_memory's estimates and Mason's own starts.
#pragma once
#include "models_view.hpp"

namespace mason::model_card {

/// What a model is started with: the context, where it runs and how its context is kept.
struct Settings {
    int context = 0;
    bool cpu = false;
    CachePlan cache{};
    bool operator==(const Settings& other) const { return context == other.context && cpu == other.cpu && cache.kv == other.cache.kv && cache.layers == other.cache.layers; }
};

/// One entry of the Run on and Context memory menus.
struct Choice {
    std::string key, label, hint;
};
/// "gpu", "split", "cpu". Without a graphics card only the processor; Transformers folders don't split.
std::vector<Choice> run_on(bool gpu, bool can_split);
/// "f16", "q8_0", "q4_0".
const std::vector<Choice>& context_memory();
/// Which Run on choice the settings are. Any layer count chosen in the terminal is a split.
std::string run_on_key(const Settings& settings);
/// The settings with another Run on choice: a split puts half of the model's blocks on the graphics card, and keeps a
/// layer count the user chose in the terminal.
Settings with_run_on(Settings settings, const std::string& key, int blocks);

/// The settings a model opens with: the last ones that loaded it, else the suggestion for the memory free now.
Settings remembered(const LocalModel& model, const MemoryProfile& profile, const MemoryReading& memory, const Preferences& preferences, const ModelRecord* record);
/// The profile under these settings, with the starts Mason saw at them.
MemoryProfile under(const LocalModel& model, const MemoryProfile& profile, const Settings& settings, const std::string& runtime, const MemoryReading& memory);

/// A model Mason has loaded.
struct Loaded {
    std::string name, path;
    /// What it takes of the memory on show (nothing when it runs on the processor beside a graphics card).
    double bytes = 0;
    bool in_use = false;
};
/// What a loaded model takes of the memory on show.
double loaded_bytes(const MemoryProfile& under, const Settings& settings, const MemoryReading& memory);

/// Where memory stands: everything loaded by Mason, and what other apps hold.
struct Room {
    MemoryReading memory;
    std::vector<Loaded> loaded;
    /// The name of a connected server's model in use, or empty.
    std::string connected;
    double other_apps() const;
    const Loaded* find(const std::string& path) const;
    const Loaded* in_use() const;
    /// The loaded models that stay beside `path` when it is loaded, switched to or kept.
    std::vector<const Loaded*> beside(const std::string& path) const;
    /// The memory with nothing of `path` in it and what stays beside it taken out: what `assess` compares with.
    MemoryReading free_for(const std::string& path) const;
};

/// The context sizes offered: 16K, 32K, 64K and 128K up to the model's own limit (the limit itself when it lies
/// between or below them), and the one chosen when it is none of those.
std::vector<int> contexts(const MemoryProfile& profile, int chosen = 0);

struct Tile {
    int tokens = 0;
    std::string label;    ///< "64K"
    std::string need;     ///< "19.7 GB", or empty when it can't be estimated
    std::string verdict;  ///< "Fits", "Tight", "Spills 1.2 GB", "Ran here before", "Checked when it loads"
    Tone tone = Tone::Muted;
    double share = 0;     ///< of the memory on show, with other apps and the models beside it
    bool spills = false, chosen = false;
};

struct Segment {
    enum class Kind { OtherApps, Model, Context, Loaded };
    Kind kind;
    std::string text;
    double share = 0;
};

enum class State { NotLoaded, Loading, InUse, OtherInUse, Loaded };
enum class Action { Load, Reload, Switch, Alongside, Use, Unload, TestSpeed };
struct Button {
    Action action;
    std::string text;
    bool accent = false;
};

struct Card {
    State state = State::NotLoaded;
    std::string state_line;
    std::vector<Tile> tiles;
    std::string memory_title;  ///< "Graphics memory", or "System memory" without a graphics card
    std::string memory_note;   ///< "RTX 5090 Laptop · 23.9 GB"
    std::vector<Segment> segments;
    std::string sentence;
    std::vector<Button> buttons;
};

/// The card for one model. `raw` is the model's profile as read; `at` gives it under other settings (`under`).
/// `running` is set when the model is loaded, with what it was started with. `loading` while it starts.
Card card(const std::string& name, const std::string& path, const Settings& chosen, const std::function<MemoryProfile(const Settings&)>& at,
          const std::optional<Settings>& running, bool loading, const Room& room);

/// "Up to 64K", "Tight at 16K", "Spills at 16K", "Checked when it loads": the lists' fit for a model with these memory
/// needs, in `memory` (Room::free_for).
struct Fits {
    std::string text;
    Tone tone = Tone::Muted;
    int context = 0;  ///< the largest size that fits, or 0
};
Fits fits(const MemoryProfile& profile, const MemoryReading& memory);

/// Something a model can or can't do, under its name: "Calls tools", "Thinks", "Reads images", "Can't read images".
struct Can {
    std::string text;
    bool yes = true;
    /// "Can't read images": the line carries **Show ones that can**.
    bool images = false;
};
std::vector<Can> can_do(const DeclaredAbilities& declared);
/// The Files page's Reads images column: "Yes", "No" or "Doesn't say".
std::string reads_images(const DeclaredAbilities& declared);
/// Its Coding test column: "Not tested", "Test again", "4 of 4 pass", or "Not for code" for a model that says nothing
/// about what it does, and for one Mason can't run.
std::string coding_test(const LocalModel& model, const DeclaredAbilities& declared, const std::optional<models_view::TestRecord>& test);

/// The model Mason offers when the one in use can't read images: one on this computer that declares it and fits at
/// 16K or more, a loaded one first, then the one with the most room.
struct ImageModel {
    LocalModel model;
    int context = 0;
    bool loaded = false;
};
std::optional<ImageModel> image_model(const std::vector<LocalModel>& models, const std::map<std::string, MemoryProfile>& profiles, const Room& room, const fs::path& home);
/// The card's words: "So it can't look at the page. X can, and it fits at 64K."
std::string image_ask(const std::string& what, const std::optional<ImageModel>& found);

/// The name a person reads: the file's name without its quantisation, which is shown beside it.
std::string display_name(const LocalModel& model);
/// The quantisation from the file's name, else its header; empty when neither says.
std::string quant(const LocalModel& model, const MemoryProfile* profile);

}  // namespace mason::model_card
