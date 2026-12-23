// Tool calls a model wrote in its text instead of sending them through the server's tool-call channel
// (docs/design/harness-parity.md §3). The markers around them come from the model's chat template and then the usual
// ones; between them stands JSON (one call, several, or a list) or <function=name><parameter=key>value</parameter>
// blocks. What stands between quotes is never changed, and the words that mark a call are a call only when a call
// follows them: an answer that only mentions them is an answer (docs/design/review-fixes.md §11).
#pragma once
#include <optional>
#include <string>
#include <utility>
#include <vector>

#include "model.hpp"
#include "written_json.hpp"

namespace mason {

struct WrittenCalls {
    std::vector<ToolCall> calls;
    /// What the reply says beside them: the words before the first call, the message of the JSON fallback, or the whole
    /// text when it holds no call.
    std::string text;
    /// Why a call that was there could not be read; empty when there was none.
    std::string why;
    /// The reply stopped inside that call before it said which tool it is for (review-fixes.md §6).
    bool cut = false;
};
/// Every call a reply's text holds, for the tools offered. `length_limit`: the reply stopped at its length limit.
WrittenCalls written_calls(const std::string& text, const std::vector<ToolSpec>& tools, const std::vector<std::pair<std::string, std::string>>& template_markers, bool length_limit);

/// Reads the arguments of a reply's calls. Almost-JSON (a code fence, a comma too many, a missing bracket) is repaired;
/// a call the reply stopped inside of is marked and keeps only what was complete. What is no JSON object stays as it
/// was written. Returns the names of the calls that were repaired.
std::vector<std::string> read_arguments(ModelReply& reply);

/// docs/design/harness-like-codex-claude.md §4: the JSON fallback a model writes when its server takes no tools[]:
/// {"version":2,"message":…,"tools":[{"name":…,"arguments":{…}}, …]} with 1–8 calls run in order, or version 1 with
/// one "tool" (or null). The message of such a reply, or nothing when the text is not one.
std::optional<std::string> protocol_message(const std::string& text);
inline constexpr size_t kProtocolCalls = 8;

}  // namespace mason
