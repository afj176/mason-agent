// What the Models card, the title bar list and `/models` say about a model on this computer (docs/design/models-page.md):
// its state, the size in view, the memory bar, the other sizes, how a size that is too big fits, and the buttons. The
// words only; the app and the command line draw them. The rules behind them (sizes, best fit, the coding floor, the
// chips and placement) are each one function in model_sizes.
#pragma once
#include "model_sizes.hpp"
#include "models_view.hpp"

namespace mason::model_card {

/// What a model is started with: the context, where it runs and how its context is kept.
struct Settings {
    int context = 0;
    bool cpu = false;
    CachePlan cache{};
    /// Whether both load the same server. Mason settles by itself, at every start, whether there is room for guessing ahead:
    /// that isn't another setup.
    bool operator==(const Settings& other) const {
        return context == other.context && cpu == other.cpu && cache.kv == other.cache.kv && cache.layers == other.cache.layers && cache.experts_out == other.cache.experts_out;
    }
};

/// What a placement loads the model with.
Settings settings_of(const sizes::Placement& placed);
/// Which answer to "How should it fit?" the settings are: packed when the conversation is kept smaller with every
/// layer on the card, else part in system memory.
sizes::Answer answer_of(const Settings& settings);
/// The settings for a size, placed by Mason (sizes::place).
Settings placed(int context, sizes::Answer answer, const sizes::Under& under, const MemoryReading& memory, const ModelRecord* record, bool gguf);

/// The settings a model opens with: the size and the answer of the last load, placed again for the memory free now
/// (a model placed by hand in the terminal keeps what was chosen), else the best fit.
Settings remembered(const LocalModel& model, const sizes::Under& under, const MemoryReading& memory, const Preferences& preferences, const ModelRecord* record);
/// What a model is started with: the size asked for, or the one it was used at before, placed again for
/// the engine and memory here, so one once put on the processor by mistake moves to the graphics chip. A model placed
/// by hand keeps what was chosen. It takes a memory reading, so never on the app's main loop.
Settings placed_again(const LocalModel& model, const std::string& runtime, const Settings& last);
/// The profile under these settings, with the starts Mason saw at them.
MemoryProfile under(const LocalModel& model, const MemoryProfile& profile, const Settings& settings, const std::string& runtime, const MemoryReading& memory);

/// A model Mason has loaded.
struct Loaded {
    std::string name, path;
    /// What it takes of the memory on show (nothing when it runs on the processor beside a card with its own memory).
    double bytes = 0;
    bool in_use = false;
    /// What it takes of system memory: its overflow, all of it on the processor or on a chip that shares the memory.
    double system_bytes = 0;
    /// The engine's devices it runs on, or empty when that isn't known.
    std::string devices = {};
};
/// A loaded model's entry, with what it takes at these settings. `at` gives its profile under settings (`under`).
Loaded loaded(const std::string& name, const std::string& path, const std::function<MemoryProfile(const Settings&)>& at, const Settings& settings, const MemoryReading& memory,
              const std::string& devices, bool in_use);
/// What a start takes of the computer's own memory in bytes, to know what is left beside it: all of it on the processor or
/// on a chip that shares that memory, and on a card with its own what isn't there. Nothing when the file doesn't say.
std::optional<double> system_share(const std::function<MemoryProfile(const Settings&)>& at, const Settings& settings, const MemoryReading& memory);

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
    /// The same room seen from the processor: system memory, and what each loaded model takes of it.
    Room processor() const;
    /// Whether a loaded model takes the memory on show: one on another card does not.
    bool here(const Loaded& model) const;
    /// What a loaded model takes of the memory on show. One on several cards holds an equal part of each.
    double held(const Loaded& model) const;
};
/// The room for one model, with what the models that leave for it give back: on the card with its own memory that has
/// the most free then, on two or more together only when it is too big for that one at the coding floor, and where
/// PyTorch runs for a Transformers model. `as_it_runs`: a loaded model is seen on the devices it was started on, and
/// not where another setup of it would go.
Room room_for(const Room& room, const LocalModel& model, const MemoryProfile& profile, const std::string& runtime, const ModelRecord* record = nullptr, bool as_it_runs = true);

/// The memory there is once the model in use has made room and the others that are loaded stay: on every card with its own
/// memory together, since a model that fits on none of them alone runs on all.
MemoryReading emptied(const Room& room);

// ---- another build of the same model (docs/design/model-pages.md §1) ----

/// The state line while another build of the model on the card is in use: "Q4_K_M is in use".
std::string build_in_use(const std::string& used);
/// The buttons then: "Switch to Q6_K", the main one, and "Keep Q4_K_M". One that isn't here yet has its Get in the place of
/// the switch.
std::pair<std::string, std::string> switch_buttons(const std::string& used, const std::string& next);
std::string keeps_running(const std::string& used, const std::string& next, bool here);
/// "2 of 10 builds are on this computer"; empty when there is only the one that is here.
std::string builds_here(int here, const std::optional<int>& all);

// ---- nothing else open (docs/design/model-pages.md §5) ----

inline constexpr const char* kFitsAlone = "Fits with nothing else open";
/// The words over the headline when the answer is another one with nothing else open: they say which one it is.
std::string when(const std::string& label, bool alone);
/// "RTX 4090, 15.8 of 24 GB free", for the memory of `emptied`; empty when it can't be read.
std::string free_line(const MemoryReading& free);
/// "23.2 GB free", or with `kind` "23.2 GB graphics memory free".
std::string free_only(const MemoryReading& free, bool kind = false);
/// What other apps hold of each memory a model can go in: one that the graphics share is one memory.
struct Hold {
    std::string name;
    double apps_gib = 0, total_gib = 0;
};
std::vector<Hold> apps_hold(const Room& room);

/// One of the lines under the headline: a tick when it is good news, amber when it costs something.
struct Line {
    std::string text;
    Tone tone = Tone::Good;
};

/// What a context is good for with this model, the first line of the card.
Line coding_line(int tokens, const ModelRecord* record, const MemoryProfile& profile);

/// A size and its one line: a chip under "Context size", and a row of "All N context sizes" (where `need` is shown too).
struct Chip {
    int tokens = 0;
    std::string label;  ///< "64K"
    std::string line;   ///< "Best fit", "Ran here before", "Short chats only", "Fits", "Slower: 1.3 GB too big", "Fits, slowest", "Most this model holds"
    std::string need;   ///< "23.8 GB"
    Tone tone = Tone::Muted;
    bool chosen = false;
    /// It is the best fit, and it fits where models run with no part of it elsewhere.
    bool best = false, fits = false;
};

/// "How should it fit?": shown only when the chosen size is too big for graphics memory and there are two answers.
struct Option {
    sizes::Answer answer;
    std::string title, hint;
    bool chosen = false;
};
struct Question {
    std::string title;  ///< "128K is 1.3 GB too big for this card. How should it fit?"
    std::vector<Option> options;
};

struct Segment {
    enum class Kind { OtherApps, Model, Context, Loaded };
    Kind kind;
    std::string text;
    double share = 0;
};

/// What stands between the engine and the graphics chip, in the card's notice box.
struct Notice {
    enum class Fix { None, GetVulkan, CheckAgain, UpdateEngine, OpenReleases };
    std::string heading, text, button;
    Fix fix = Fix::None;
};
/// The notice for this reading, or nothing. `full_speed`: this model would sit wholly on the chip.
std::optional<Notice> engine_notice(const MemoryReading& memory, bool full_speed);
/// A model that runs without its reader: what is off, and the newer engine (`update`, its tag) that may read it.
Notice reader_notice(const std::string& note, const std::string& update, bool managed);

enum class State { NotLoaded, Loading, InUse, OtherInUse, Loaded };
enum class Action { Load, Reload, Switch, Keep, Alongside, Use, Unload, TestSpeed };
struct Button {
    Action action;
    std::string text;
    bool accent = false;
};

struct Card {
    State state = State::NotLoaded;
    std::string state_line;
    std::optional<Notice> notice;
    /// The size in view: "Best fit for this computer" or "Your choice", "64K context", and the coding, placement and
    /// memory lines. Too big for the computer: a red label, and "Needs 247.1 GB".
    std::string label, headline;
    Tone label_tone = Tone::Good;
    bool best = false;
    std::vector<Line> lines;
    /// The memory bar, and the sentence under it: empty when there is nothing to say.
    std::vector<Segment> segments;
    std::string sentence;
    /// "Coding sessions need 64K or more".
    std::string floor_note;
    std::vector<Chip> chips;
    /// Every size, for "All N context sizes"; `all_sizes` is the link's words, empty when the chips already show them all.
    std::vector<Chip> sizes;
    std::string all_sizes;
    std::optional<Question> question;
    /// "Mason places the model for you and remembers your choice for NAME."
    std::string remembers;
    std::vector<Button> buttons;
};

/// The card for one model. `at` gives the model's profile under settings (`under`). `running` is set when the model is
/// loaded, with what it was started with. `loading` while it starts. `record` is Mason's record of its runs, and
/// `gguf` whether the file can be split between the card and system memory, and its conversation packed.
Card card(const std::string& name, const std::string& path, const Settings& chosen, const std::function<MemoryProfile(const Settings&)>& at,
          const std::optional<Settings>& running, bool loading, const Room& room, const ModelRecord* record = nullptr, bool gguf = true);

/// Another build of the model on the card is in use (`used`): the card says which one, what switching to `next` does, and
/// that nothing stops until then. One that isn't on this computer has its Get in the place of the switch.
void beside_build(Card& card, const std::string& used, const std::string& next, bool here);
/// What the card would say with nothing else open, when that is something else (docs/design/model-pages.md §5).
struct Alone {
    /// The best fit then, "256K context", when it is another one. The label then says that it is for right now.
    std::string answer;
    /// Something on the card would be different, if only one of its sizes.
    bool differs = false;
};
/// Compares the card with `open`, the same card with nothing else open. A size that only fits then says so.
Alone beside_open(Card& card, const Card& open);

/// "Up to 64K", "Spills at 32K", "Checked when it loads": the lists' fit for a model with these memory needs, in
/// `memory` (Room::free_for): the most that fits (sizes::most_fit) when that sits wholly in the memory.
struct Fits {
    std::string text;
    Tone tone = Tone::Muted;
    int context = 0;  ///< the largest size that fits, or 0
};
Fits fits(const MemoryProfile& profile, const MemoryReading& memory, const ModelRecord* record = nullptr);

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

/// The model Mason offers when the one in use can't read images: one on this computer that declares it and fits at
/// a size that is enough for coding, a loaded one first, then the one with the most room.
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
