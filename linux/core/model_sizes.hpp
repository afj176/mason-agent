// Sizes, best fit and the coding floor (docs/design/models-page.md): one function for each rule, called by the Models
// card, the title bar's list, the Files table, downloads and picks, and `/models`. Nothing here is a fixed list of
// sizes: the sizes come from the model (ladder_steps and context_label in model_memory), the coding floor is measured,
// and the best fit has no ceiling of its own.
#pragma once
#include <functional>
#include <optional>

#include "abilities.hpp"
#include "model_memory.hpp"

namespace mason::sizes {

// ---- the coding floor -------------------------------------------------------------------------------------------

/// About how many tokens Mason's own instructions and tool descriptions for a code session take: the system prompt
/// and the tool definitions a new session is sent, counted the way the context meter counts (four characters a token).
int instructions_tokens();
/// The floor for an instructions size: four times it, rounded up to the next size (they double from 2K).
int coding_floor(int instructions);
/// The coding floor here: coding_floor(instructions_tokens()), measured once.
int coding_floor();
/// The one rule for "enough for coding". Mason's record at this size decides when it has coding runs there: enough
/// when most of them finished without running out of room, too small when they mostly ran out. Without runs, a size
/// of at least the coding floor is enough.
bool enough_for_coding(int tokens, const ModelRecord* record);

// ---- what fits --------------------------------------------------------------------------------------------------

/// What a size takes where the model runs, in GiB: the lower estimate, or rough_need when the file says too little.
double need_gib(const MemoryProfile& profile, const MemoryReading& memory, int tokens);
/// Whether the need at a size comes from the model's header or the engine, and is not the rough one.
bool known(const MemoryProfile& profile, int tokens);
/// Mason started the model at this size here: a start kept for these settings, or (for a profile not yet narrowed to
/// settings) the model's record.
bool started_here(const MemoryProfile& profile, int tokens, const ModelRecord* record);
/// The one rule for "sits wholly in this memory": known (it started here and is not too large for what is free now)
/// or estimated (the upper estimate and the reserve fit). A size whose only record is a failed start does not.
/// The one judge of fit. Fits: known (it started here) or estimated to fit with the reserve. JustFits: the lower
/// estimate fits but leaves no reserve. Never tighter for a size than for a larger one.
enum class Verdict { Fits, JustFits, TooBig, Unread };
Verdict judge(const MemoryProfile& profile, const MemoryReading& memory, int tokens, const ModelRecord* record);
bool sits_wholly(const MemoryProfile& profile, const MemoryReading& memory, int tokens, const ModelRecord* record);
/// How much too big a size is for the memory, in GiB: the upper estimate and the reserve, less what is free. Never
/// less than 0.1, so nothing is ever "0.0 GB too big".

struct BestFit {
    int context = 0;
    /// It sits wholly where it runs, with the reserve: on the graphics chip, or in system memory on the processor.
    bool whole = false;
    /// It runs on the processor: there is no graphics chip the engine can use, or not one layer fits on it.
    bool processor = false;
    /// Only part of it goes to the graphics chip: "Suggested", not "Best fit".
    bool partly = false;
    /// Nothing fits on this computer, not even in system memory.
    bool too_big = false;
    /// No larger size fits.
    bool largest = true;
    /// "largest that fits the graphics card", "ran here before", "memory is measured when it loads", …
    std::string why;
};
/// The one rule for the size Mason picks: the largest that is enough for coding and sits wholly on the graphics chip;
/// with none, the smallest that is enough for coding, when it just fits there; with none of those, the largest that sits
/// wholly. When only part can go to the chip it is the coding floor (or all the model
/// holds when that is less), since a larger one is slower. On the processor it is the largest that fits free system
/// memory, by the same rule. When the coding floor is too big for the computer it is the largest smaller size that isn't;
/// `too_big` only when every size is. It has no ceiling of its own. A size that is enough for coding and leaves room for
/// the prompts the model's server keeps comes before a larger one that doesn't (saved_prompts.hpp).
BestFit best_fit(const MemoryProfile& profile, const MemoryReading& memory, const ModelRecord* record);
/// The same without that room: the most that fits, which is what a list says ("Up to 128K").
BestFit most_fit(const MemoryProfile& profile, const MemoryReading& memory, const ModelRecord* record);

// ---- the chips --------------------------------------------------------------------------------------------------

/// How many sizes the card shows at once.
constexpr size_t kChips = 4;
/// The one rule for the chips: the best fit, the size below it, the size above it and the most the model holds.
/// Duplicates drop out and the nearest remaining sizes fill in. A size chosen elsewhere (All sizes, Custom size)
/// takes the place of the neighbour nearest to it. `sizes` is ladder_steps, ascending.
std::vector<int> chips(const std::vector<int>& sizes, int best, int chosen = 0);

// ---- a custom size ----------------------------------------------------------------------------------------------

struct CustomSize {
    std::optional<int> tokens;
    /// "NAME holds up to 1M.", or how to type a size.
    std::string problem;
};
/// The one rule for a typed size: `48k`, `200000` or `1m`, refused above what the model declares. A size that reads
/// the same as the declared one ("1m" for 1,000,000) is the declared one.
CustomSize custom_size(const std::string& text, const MemoryProfile& profile, const std::string& name);

// ---- placement --------------------------------------------------------------------------------------------------

/// How a size that is too big for graphics memory fits: part in system memory (the default), or the conversation
/// packed tighter.
enum class Answer { SystemMemory, Pack };
struct Placement {
    int context = 0;
    bool cpu = false;
    CachePlan cache{};
    /// All of it in graphics memory at full accuracy (or in system memory on a computer without a card).
    bool whole = true;
    /// Free memory could not be read: it is placed on the card and checked when it loads.
    bool unread = false;
    /// It runs on the processor: no card, or not even one layer fits beside what the card already holds.
    bool processor = false;
    /// The conversation is packed (cache.kv says how).
    bool packed = false;
    bool just = false;     ///< whole, with no reserve left: "Just fits"
    bool no_room = false;  ///< the part for system memory (all of it, with shared memory) is more than is free there
    bool too_big = false;  ///< "Too big for this computer"
    /// All it needs where it goes: with the tables in system memory when some of it runs there.
    double needs_gib = 0;
    /// How much too big for the memory, 0 when it fits.
    double over_gib = 0;
    /// What "Put N GB in system memory" moves, and what the answer in force moves.
    double split_gib = 0, moved_gib = 0;
    /// What stays on the card under "Put N GB in system memory"; nothing when no part of it fits.
    std::optional<CachePlan> part;
    /// "q8_0" or "q4_0" when packing makes the size fit, else empty: the second answer is offered only then.
    std::string pack_kv;
};
/// A model's needs on the processor, from its needs on the graphics chip.
MemoryProfile on_processor(MemoryProfile profile);
/// The model's profile under a cache and layer choice, with the starts Mason saw at it.
using Under = std::function<MemoryProfile(const CachePlan&)>;
/// The plan with the model's own prediction layers guessing ahead, when there is room for them beside the model
/// (docs/design/faster-replies.md §2). A model wholly on the chip, or on the processor, needs the reserve free as well: it
/// does without them before it gives anything else up.
CachePlan predicting(CachePlan plan, bool cpu, int context, const Under& under, const MemoryReading& memory);
/// The one rule for placement. A size that sits wholly goes wholly on the graphics card. One that doesn't keeps what fits
/// on the card and puts the rest in system memory: every layer without the experts of the first ones, as few as it takes,
/// else the most whole layers. Either leaves room for the model's own prediction layers first. Or it packs
/// the conversation (q8_0, then q4_0) when that is the answer and makes it fit. Too big is judged against system memory
/// once: with a card's own memory the overflow has to fit there, with shared memory the whole model does. `gguf`: the file can be split and packed.
Placement place(int context, Answer answer, const Under& under, const MemoryReading& memory, const ModelRecord* record, bool gguf);

// ---- the lists' marks -------------------------------------------------------------------------------------------

/// The fit of a model at a glance, for the terminal's list: one mark for each of the chips' sizes and a short note.
FitSummary summarize_fit(const LocalModel& model, const MemoryProfile& profile, const MemoryReading& memory);

}  // namespace mason::sizes
