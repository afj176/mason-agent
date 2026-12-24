// llama-server keeps the prompts it has read in the computer's memory, so going back to one doesn't read it again.
// Unasked it takes up to 8 GB for them, which nobody sees. Mason gives it a share of the memory there is, and no more
// than the model leaves: they are optional, the model comes first (docs/design/review-fixes.md §21).
#pragma once
#include "model_memory.hpp"

namespace mason::saved_prompts {

/// An eighth of the computer's memory in MiB, in steps of 256, at most 8 GB.
int limit_mib(double memory_bytes);
/// What a start gets: what is left beside the model, at most that limit and at least one step. The limit when
/// `left_bytes` isn't known.
int amount_mib(double memory_bytes, const std::optional<double>& left_bytes);

/// Whether a start says how much: not to a build that doesn't know the option, nor when the user set an amount. The build
/// is asked once, from its own help; one that doesn't answer starts without it. Not for the main loop.
bool limited(const std::string& server);
/// What such a start gets, with what is free now beside the model's own share of the computer's memory (nothing: not known).
std::vector<std::string> arguments(const std::optional<double>& share_bytes);

/// The bytes they may take on a computer with this much memory. An engine that wasn't asked yet counts as one that has
/// the option, as every current one does.
double room(const std::string& server, double memory_bytes);
/// The same memory with that room left alone: a chip that shares the computer's memory has that much less, a card with its
/// own loses nothing. Nothing when they need none of it.
std::optional<MemoryReading> leaving_room(MemoryReading memory);

}  // namespace mason::saved_prompts
