// Chat: a conversation with a model that is not tied to a project. It never reads the project, edits files or runs
// commands. It may read the web, read skills from bundles and Mason's own skills folder, and call the user's MCP
// servers, each switched on or off per conversation, and every new host and every MCP call asks first.
#pragma once
#include <mutex>
#include <set>

#include "agent.hpp"
#include "harness.hpp"
#include "network.hpp"
#include "web.hpp"

namespace mason {

/// How much the model thinks, kept with each chat and session (docs/design/models-page.md): the Thinking button and
/// /thinking.
namespace thinking {
struct Choice {
    std::string key;    ///< "auto", "off", "low", "medium", "high"
    std::string label;  ///< "Auto"
    std::string chat, code;  ///< What it does, in Chat and in Code.
};
const std::vector<Choice>& choices();
/// What a typed or saved choice is kept as: "" for Auto ("auto" and the older "default"), else its level ("max" is
/// "high"). Nothing for a word that is not a choice.
std::optional<std::string> parse(const std::string& text);
/// The same for a saved value: one Mason no longer knows is Auto.
std::string level_of(const std::string& saved);
/// "Auto", "Off", "Low", "Medium", "High".
std::string label(const std::string& level);
constexpr const char* kUsage = "Use auto, off, low, medium or high.";
}  // namespace thinking

/// What stands for the older messages of a long chat when the model reads it (docs/design/review-fixes.md §25): the
/// model's summary and, word for word, what the user wrote in them. The messages themselves stay in the conversation.
struct ChatSummary {
    size_t covered = 0;              ///< The index of the first message it does not stand for.
    std::string text;                ///< The model's summary. Empty when it wrote none; the next one then starts again from the first message.
    std::vector<std::string> words;  ///< The user's own words in those messages, oldest first.
    bool operator==(const ChatSummary&) const = default;
};

/// Conversations are saved on this computer, one JSON file each, apart from coding sessions.
struct ChatConversation {
    std::string id = new_id();
    std::string title = "New chat";
    std::string updated = now_iso();
    std::vector<ChatMessage> messages;
    std::string model;                  ///< The model that answered last, for display.
    std::string reasoning;              ///< off, low, medium or high; empty is Auto, which leaves it to the model.
    int max_tokens = 0;                 ///< The most tokens one answer may take; 0 leaves it to the server.
    std::string reference;              ///< Text the user pinned; the model is given it with every message.
    int prompt_tokens = 0;              ///< The server's count of the last prompt.
    int prompt_estimate = 0;            ///< What Mason took that prompt for, which tells how to read the next estimate.
    std::optional<ChatSummary> summary; ///< What the model reads in place of the older messages.
    std::string notice;                 ///< What the user is told about how the last message was sent.
    /// The first message whose thinking still goes to the model (docs/design/agent-loop.md §16). The thinking before it gave
    /// way to make room; it stays in the conversation.
    size_t thinking_from = 0;
    std::vector<ChatMessage> archived;  ///< Messages an earlier version set aside, where their place is not known.
    int compactions = 0;
    /// Which tools this conversation offers: the web and skills by default, MCP servers only when switched on.
    bool web = true, skills = true, mcp = false;
    /// What each tool call did, by call id, shown as a compact step where the call was made.
    std::vector<Activity> steps;
    /// Whether a long conversation is summarized when the context fills up. Chats saved before the setting existed are on.
    bool automatic_compaction = true;
};

/// A text file added to a chat message. Its content travels inside the message.
struct ChatAttachment {
    static constexpr size_t kMaxBytes = 256 * 1024;
    static constexpr size_t kMaxPerMessage = 5;
    static constexpr size_t kMaxImageBytes = 4 * 1024 * 1024, kMaxDocumentBytes = 20 * 1024 * 1024, kMaxExtracted = 200000;
    std::string name, content;
    std::string image = "";  ///< For a picture: its bytes as a data: address.
    /// Reads a file to attach. Text must be UTF-8 and at most 256 KiB; a picture at most 4 MiB; a PDF or Word document
    /// at most 20 MiB, and its text is what is attached. Anything else is refused with a reason.
    static ChatAttachment from_file(const fs::path& file);
    /// The text of a Word document, from its main part: paragraphs as lines, tabs kept.
    static std::string word_text(const std::string& xml);
};

class ChatStore {
public:
    explicit ChatStore(const fs::path& home = data_home());
    const fs::path& folder() const { return folder_; }
    /// Newest first.
    const std::vector<ChatConversation>& conversations() const { return conversations_; }
    /// The same as a copy that is safe to take while another thread writes an answer.
    std::vector<ChatConversation> all() const;
    /// Reads the folder again, newest first, so chats another program saved (mason chat, or the app) appear.
    void reload();
    /// The names of the files that can't be read as a chat. They stay as they are, and are left out of every list
    /// (docs/design/review-fixes.md §25).
    std::vector<std::string> unreadable() const;
    /// What a list of chats says about them: "1 chat could not be read: NAME.json", with five names at most. Empty when
    /// there are none.
    std::string unreadable_words() const;
    ChatConversation create();
    void save(ChatConversation& conversation);
    /// Saves a changed setting of a chat. A chat of its own for mason chat is saved with its first message
    /// (docs/design/review-fixes.md §14), so until then its settings wait too.
    void save_setting(ChatConversation& conversation) { if (conversation.messages.size() > 1) save(conversation); }
    /// The newest chat with a message in it, which mason chat --resume goes on with.
    std::optional<ChatConversation> latest() const;
    void remove(const std::string& id);

private:
    fs::path folder_;
    std::vector<ChatConversation> conversations_;
    std::set<std::string> unreadable_;
    mutable std::mutex lock_;
};

/// A table from an answer, as cells to lay out in a grid and, where a column is all numbers, as a series to chart.
struct TableSeries {
    std::string name;
    std::vector<double> values;
};
struct TableData {
    std::vector<std::string> headers;
    std::vector<std::vector<std::string>> rows;
    std::vector<TableSeries> series;  ///< The numeric columns, each against the first column's labels.
};

namespace tables {
/// A cell as a number: digits with an optional sign, thousands separators, a currency sign before or a percent sign after.
std::optional<double> number(const std::string& cell);
/// The most rows a table is read with.
constexpr size_t kMostRows = 2000;
/// The tables written in Markdown in `text`: a header row, a row of dashes, then 1 to 2000 rows with at most as many cells
/// as the header (at most 20 tables).
std::vector<TableData> find(const std::string& text);
/// `text` without the lines of its tables, for showing beside the tables laid out as grids.
std::string prose(const std::string& text);
}  // namespace tables

/// An answer to a question Chat asks: a host to read, or an MCP call to make.
enum class ChatAnswer { No, Once, Always };

/// What Chat needs to offer tools. Without it a chat has none.
struct ChatTools {
    fs::path home = data_home();
    /// Asked on the thread that sends. "network" requests name a host; "mcp_call" and "mcp_tools" name SERVER/TOOL.
    std::function<ChatAnswer(const ApprovalRequest&)> approve;
    /// Each step as it starts (state "running") and as it ends.
    std::function<void(const Activity&)> step;
    /// What Mason does before it asks the model, such as shortening the conversation, as a run tells it (ChatContext).
    std::function<void(const AgentEvent&)> event;
    /// Whether the connection can make native tool calls. Without it no tools are offered.
    bool calls_tools = true;
    /// For tests: how the web is reached instead of the network.
    web::Resolve resolve;
    web::Fetch fetch;
};

namespace chat {

constexpr size_t kMaxReference = 100000;
constexpr int kMaxToolRounds = 8;
/// Shown when the model cannot call tools.
constexpr const char* kNoTools = "This model can't call tools.";
/// Whether a connection can take tools. Every connection is offered them (a call a model writes as text is recovered)
/// until its server refuses a request that has them; it is then sent none for the rest of this run.
bool calls_tools(const ChatModel& model);
/// The same for a connection that may be gone by now: asking makes no client for it.
bool calls_tools(const ModelEndpoint& endpoint);
/// Remembers, for this run of the app or the CLI, that a connection refuses tools.
void mark_cannot_call_tools(const ChatModel& model);
/// A server refuses tools when it answers HTTP 501, or HTTP 400 or 422 with an error about tools or functions. Any other
/// error, such as a prompt that is too long, is not a refusal and leaves tools on.
bool refuses_tools(const std::exception& error);
/// The tools a conversation offers now: what its switches allow, less the web when the computer's network setting is
/// off, skills when there are none and MCP when no server is in use.
std::vector<ToolSpec> offered(const ChatConversation& conversation, const ChatTools& tools);
/// Switches web, skills or mcp on or off for a conversation.
void set_tool(ChatConversation& conversation, const std::string& group, bool on);
/// One line per switch, for /tools in mason chat.
std::string describe_tools(const ChatConversation& conversation, const ChatTools& tools);
/// The request fields for a conversation's output limit and reasoning level. The reasoning fields are the ones
/// llama.cpp reads; another server may ignore them.
json extra_body(const ChatConversation& conversation);
/// The request fields for a thinking level, shared by Chat and coding sessions. Empty for Auto.
json reasoning_body(const std::string& level);
/// Sets a conversation's thinking choice ("auto" clears it), output limit (0 clears it) and pinned reference.
void configure(ChatConversation& conversation, const std::string& reasoning, int max_tokens, const std::string& reference);
/// The text sent for one message: what was typed, followed by each attached file in a fenced block.
std::string compose(const std::string& text, const std::vector<ChatAttachment>& attachments);
/// The line over the message box when the model does not read all of the conversation as it stands there; empty when it
/// does.
std::string context_note(const ChatConversation& conversation);
/// Sends one message and appends the answer. The conversation is saved before the model is asked and again after,
/// so a stopped or failed request keeps the question. A long conversation is shortened for the model first when its
/// context is nearly full (ChatContext). A message that can't fit it goes back: the conversation is as it was before.
/// With `tools`, the model may call the conversation's tools, at most 8 rounds per message, and then must answer.
void send(ChatConversation& conversation, const std::string& text, const std::vector<ChatAttachment>& attachments, ChatModel& model, ChatStore& store,
          const std::function<void(const std::string&)>& on_text, const CancelToken& cancel = nullptr, const ChatTools* tools = nullptr);
/// The same, streaming thinking and tool calls as they start too (docs/design/live-runs.md). What the model thought is
/// kept with the conversation as a "thinking" step whose id is "thinking:" and the index of the message it came before.
void send(ChatConversation& conversation, const std::string& text, const std::vector<ChatAttachment>& attachments, ChatModel& model, ChatStore& store,
          const StreamSink& sink, const CancelToken& cancel = nullptr, const ChatTools* tools = nullptr);

}  // namespace chat

}  // namespace mason
