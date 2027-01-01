// Talking to a local model server, and the small HTTP layer under it.
#pragma once
#include <chrono>
#include <map>
#include <memory>

#include "reply_repeats.hpp"
#include "session.hpp"

namespace mason {

/// The model server could not be reached, or answered with an HTTP failure. A request ends as "model unavailable".
struct ModelUnavailable : Error {
    using Error::Error;
    ModelUnavailable(const std::string& message, int http_status) : Error(message), status(http_status) {}
    /// The HTTP status the model server answered with, when it answered with an error; 0 otherwise.
    int status = 0;
    /// Seconds the server asked to wait (Retry-After), or 0.
    double retry_after = 0;
    /// Set when the server was reached and the connection then dropped, or the stream stopped part way.
    bool dropped = false;
    /// The start of the server's whole answer; the message shows only its words.
    std::string answer;
    /// docs/design/harness-parity.md §2: a dropped connection, an incomplete stream, a 5xx or a 429 is worth the same
    /// step again; a server that is not there at all, or a 4xx (a wrong model name, a refused request), is not.
    bool retryable() const { return dropped || status == 429 || status >= 500; }
};

/// The model server kept dropping the step after every retry: the run pauses with Continue instead of failing.
struct ModelDropped : ModelUnavailable {
    using ModelUnavailable::ModelUnavailable;
};

// ---- HTTP ------------------------------------------------------------------------------------------------------

struct HttpResponse {
    long status = 0;
    std::string body;
};
/// A small GET. Throws Error when nothing answers.
HttpResponse http_get(const std::string& url, const std::vector<std::string>& headers = {}, double timeout_seconds = 30, const CancelToken& cancel = nullptr);
/// One request with a body, reading the whole reply. Redirects are not followed. `reply_headers`, when given, receives
/// the reply's header names in lower case. A reply larger than `max_bytes` is an error.
HttpResponse http_send(const std::string& method, const std::string& url, const std::vector<std::string>& headers, const std::string& body,
                       double timeout_seconds, size_t max_bytes, std::map<std::string, std::string>* reply_headers = nullptr, const CancelToken& cancel = nullptr);
/// How a request whose reply is read as it comes has ended: with the whole reply, because `on_data` had enough, because
/// its time was over, because nothing answered, or because the connection broke in the middle of the reply.
enum class StreamEnd { Whole, Enough, TimedOut, Unreached, Broken };
/// One request whose reply goes to `on_data` as it arrives, for as long as that returns true. Redirects are not followed.
/// `status` and `reply_headers` (names in lower case) are filled in before the first piece.
StreamEnd http_stream(const std::string& method, const std::string& url, const std::vector<std::string>& headers, const std::string& body, double timeout_seconds,
                      const std::function<bool(const char* data, size_t count)>& on_data, long& status, std::map<std::string, std::string>& reply_headers, const CancelToken& cancel = nullptr);
/// POSTs a body and hands each line of the reply to `on_line` as it arrives. Returns the status; a non-200 body goes to `error_body`.
long http_post_lines(const std::string& url, const std::vector<std::string>& headers, const std::string& body,
                     const std::function<void(const std::string&)>& on_line, const CancelToken& cancel, std::string* error_body,
                     std::map<std::string, std::string>* reply_headers = nullptr);
/// Streams an https file to disk and returns its SHA-256. Redirects are followed only to the hosts given.
std::string http_download(const std::string& url, const fs::path& file, int64_t expected_bytes, const std::vector<std::string>& allowed_hosts,
                          const std::function<void(int64_t done, int64_t total)>& progress, const CancelToken& cancel);

/// The connection dropped, or the answer says nothing about the file (none came, a 5xx, too many requests): the bytes
/// already written are good to resume. The message says which in plain words (DownloadRetry).
struct DownloadInterrupted : Error {
    explicit DownloadInterrupted(const std::string& message, int seconds = 0) : Error(message), wait(seconds) {}
    /// Seconds the server asked to wait; 0 when it named no time.
    int wait = 0;
};
/// Hugging Face wants to know who is asking, or its model's terms accepted first.
struct DownloadRefused : Error {
    using Error::Error;
};
/// What a download says while nothing arrives, and how a second of waiting passes.
struct DownloadWaits {
    /// "Connection lost. Trying again in 8 seconds."; an empty text when bytes arrive again. May be empty.
    std::function<void(const std::string& note)> say;
    /// Tests let a second pass at once. Empty: a real one.
    std::function<void()> second;
};
/// What a resumable download did: the SHA-256 of the whole file, the ETag the server named it by, and whether the bytes
/// already on disk were kept (resumed) or thrown away (restarted) because the server ignored the range or the file changed.
struct DownloadResult {
    std::string sha256, etag;
    bool resumed = false, restarted = false;
};
/// Like http_download, but keeps what `file` already holds: asks for the rest with an HTTP Range (and If-Range with a
/// strong `etag`) and appends to it. Starts again from nothing when the server sends the whole file instead (200), says
/// the range can't be served (416), or its Content-Range, size or ETag says the file is not the one those bytes came
/// from. The hash covers the whole file: the bytes already there are read first. `on_etag` hears the server's ETag
/// before any byte is written. A transfer that breaks is asked for again after a wait, from where it stopped (DownloadRetry);
/// `waits` says so meanwhile. Throws DownloadInterrupted when that didn't help, DownloadRefused for a 401 or 403, Cancelled
/// when cancelled, also during a wait; either way the bytes received so far stay in `file`.
DownloadResult http_download_resume(const std::string& url, const fs::path& file, int64_t expected_bytes, const std::vector<std::string>& allowed_hosts,
                                    const std::string& etag, const std::function<void(const std::string& etag)>& on_etag,
                                    const std::function<void(int64_t done, int64_t total)>& progress, const CancelToken& cancel, const DownloadWaits& waits = {});

/// One request of a ranged read: `take` gets the bytes of a 200 or 206 answer as they arrive and returns false when it
/// has enough. The answer's status, and where a redirect leads.
struct RangeReply {
    long status = 0;
    std::string location;
};
/// The host answered that the file isn't there, or isn't open to this person.
struct NotServed : Error {
    using Error::Error;
};
using RangeRequest = std::function<RangeReply(const std::string& url, const std::vector<std::string>& headers, const std::function<bool(const char*, size_t)>& take, const CancelToken& cancel, double seconds)>;
/// The first `limit` bytes of a file, until `take` has enough. Redirects are followed by hand, as for a download: every
/// host has to be one of `allowed_hosts`, and all of it ends by `deadline`. `request` stands in for the network in tests.
void http_first_bytes(const std::string& url, int64_t limit, const std::vector<std::string>& allowed_hosts, const std::function<bool(const char*, size_t)>& take, const CancelToken& cancel,
                      std::chrono::steady_clock::time_point deadline, const RangeRequest& request = nullptr);
/// The bytes from `from` up to and not including `to`, in the same way; nothing when the server doesn't serve a part of the
/// file, and less when the file ends sooner.
std::optional<std::string> http_part(const std::string& url, int64_t from, int64_t to, const std::vector<std::string>& allowed_hosts, const CancelToken& cancel,
                                     std::chrono::steady_clock::time_point deadline, const RangeRequest& request = nullptr);

// ---- models ----------------------------------------------------------------------------------------------------

struct ToolSpec {
    std::string name, description;
    json parameters;  ///< JSON Schema of the arguments object.
};

struct ModelReply {
    /// The most calls of one reply that run (docs/design/review-fixes.md §7).
    static constexpr size_t kMostCalls = 32;
    std::string text;
    std::vector<ToolCall> tool_calls;
    int prompt_tokens = 0;
    std::string finish_reason;
    /// Generation speed the server reported for this reply, or 0 when it did not.
    double tokens_per_second = 0;
    /// What the model thought before answering (reasoning_content, or <think>…</think> taken out of the text).
    std::string reasoning;
};

/// Everything a streamed reply reports while it arrives (docs/design/live-runs.md). Any callback may be empty.
struct StreamSink {
    /// Answer text, with any <think>…</think> taken out.
    std::function<void(const std::string&)> text;
    /// Reasoning text: reasoning_content / reasoning, or what was inside <think>…</think>.
    std::function<void(const std::string&)> reasoning;
    /// The moment a tool call's name arrives, before its arguments.
    std::function<void(size_t index, const std::string& name)> tool_call_started;
    /// The running size of a tool call's arguments, and their first bytes (enough for a path or a command).
    std::function<void(size_t index, size_t bytes, size_t lines, const std::string& head)> tool_args;
    /// A tool call's name and all of its arguments so far, as they stream: a design frame fills in as it is written.
    std::function<void(size_t index, const std::string& name, const std::string& arguments)> tool_partial = nullptr;
    /// The answer's text is the words between tool calls, not something written for the user that may hold the same line
    /// many times on purpose (docs/design/repeating-replies.md §1).
    bool only_words = false;
};

/// Anything that can produce the next assistant message. The engine and its tests depend only on this.
class ChatModel {
public:
    virtual ~ChatModel() = default;
    virtual std::string name() const = 0;
    virtual ModelReply complete(const std::vector<ChatMessage>& messages, const std::vector<ToolSpec>& tools,
                                const std::function<void(const std::string&)>& on_text, const CancelToken& cancel) = 0;
    /// Like complete, reporting reasoning and tool calls as they arrive too. A model that cannot reports text only.
    virtual ModelReply stream(const std::vector<ChatMessage>& messages, const std::vector<ToolSpec>& tools, const StreamSink& sink, const CancelToken& cancel) {
        return complete(messages, tools, sink.text ? sink.text : std::function<void(const std::string&)>([](const std::string&) {}), cancel);
    }
    /// How many tokens the model can take in one request, or 0 when the server does not say. Automatic compaction needs it.
    virtual int context_window() { return 0; }
    /// The markers the model's chat template writes around a tool call (§3), or none when the server does not say.
    virtual std::vector<std::pair<std::string, std::string>> template_markers() { return {}; }
    /// Whether the model's chat template keeps what it thought in earlier replies (docs/design/agent-loop.md §16). Then the
    /// thinking goes back with each reply; without it such a template writes that the model did not think.
    virtual bool keeps_thinking() { return false; }
    /// A client of its own on the same model and server, for work that runs at the same time (variant helpers), or
    /// nothing when this model cannot make one; that work then runs one after another.
    virtual std::unique_ptr<ChatModel> clone() const { return nullptr; }
};

struct ModelEndpoint {
    std::string url, model, key;
    bool operator==(const ModelEndpoint& other) const { return url == other.url && model == other.model; }
};
/// Mason talks to models on this computer (http(s) on localhost or a literal loopback address), and to a server on the
/// local network the user added explicitly (docs/design/harness-parity.md §15). Returns the server root, such as
/// "http://127.0.0.1:8080/".
std::string validated_endpoint(const std::string& text);

/// A model server on another computer of the local network, added by the user, with the API key entered for it.
struct RemoteServer {
    std::string url, key;
};
/// The remote servers the user added (remote-model-servers.json in Mason's data folder). None when the list can't be read;
/// `remote_servers_problem` says so then.
std::vector<RemoteServer> remote_servers(const fs::path& home);
std::string remote_servers_problem(const fs::path& home);
/// Adds one: a private address (10.x, 172.16–31.x, 192.168.x, fd../fe80 IPv6), a .local or .lan name, or a one-word
/// host name. Its key is sent to that host only.
void add_remote_server(const fs::path& home, const std::string& url, const std::string& key = "");
void remove_remote_server(const fs::path& home, const std::string& url);
/// Whether requests may go to this address: a server on this computer, or one the user added.
bool may_connect(const std::string& url);
/// Whether a URL is a server on another computer.
bool is_remote_url(const std::string& url);
/// The header with a model server's key, which goes with every request to it; nothing when it has none. A server on another
/// computer gets only the key added with it. No request follows a redirect, so a key reaches no other server.
std::vector<std::string> key_headers(const std::string& url, const std::string& key);
/// /remote [add URL [KEY] | remove URL]: what to print.
std::string remote_command(const std::string& arguments, const fs::path& home);

/// Assembles a streamed chat completion from server-sent events. Separate from the network so it can be tested with recorded lines.
class StreamAssembler {
public:
    explicit StreamAssembler(bool only_words = false) : answer_repeats_(!only_words) {}
    /// Feeds one line of the event stream. Returns newly received assistant text, if any (without <think> parts).
    /// With a sink, reasoning, tool-call starts and argument sizes are reported as they arrive.
    /// Throws ReplyRepeated once the reply goes round in circles; closing the connection ends it.
    std::string feed(const std::string& line, const StreamSink* sink = nullptr);
    ModelReply finish();
    /// Whether the stream said it was over ([DONE] or a finish_reason). One that stopped without it was cut off.
    bool ended() const { return ended_; }
private:
    /// A tool call as it arrives: the number the server gave it, if it gave one, and how many line breaks its texts hold.
    struct Streamed {
        std::optional<int64_t> number;
        ToolCall call;
        size_t lines = 0;
    };
    bool ended_ = false;
    /// Splits content into answer text and <think> reasoning, holding back a tag cut in two by the stream.
    std::string split_thinking(const std::string& piece, std::string& reasoning);
    /// Takes one piece of a tool call.
    void add_call(const json& piece, const StreamSink* sink);
    /// Nothing more comes for the last call: another one begins, or the reply is over.
    void call_finished() const;
    ReplyRepeats answer_repeats_, thought_repeats_{false}, call_repeats_{true};
    size_t watched_ = 0;
    ModelReply reply_;
    std::vector<Streamed> calls_;
    bool in_think_ = false;
    std::string held_;
};

/// An OpenAI-compatible chat completions client (llama.cpp, LM Studio, Ollama and others) with streaming and native tool calls.
class OpenAIClient : public ChatModel {
public:
    explicit OpenAIClient(ModelEndpoint endpoint);
    std::string name() const override { return endpoint_.model; }
    const ModelEndpoint& endpoint() const { return endpoint_; }
    /// Goes on with another model: what was learned about the last one's server is forgotten.
    void use(ModelEndpoint endpoint);
    /// Extra fields for the request body, set by a caller that wants an output limit or a reasoning level.
    void set_extra_body(json fields) { extra_body_ = std::move(fields); }
    /// Adds fields to the extra body, keeping the ones already there (such as the generation settings).
    void add_extra_body(const json& fields) { extra_body_.update(fields); }
    const json& extra_body() const { return extra_body_; }
    /// How much the model thinks, sent with every request: the fields of a level (chat::reasoning_body), or, with
    /// `for_planning`, on for Mason's planning calls (PlanningCall) and off for tool-call steps. Not a server setting.
    void set_thinking(json fields, bool for_planning) {
        thinking_ = std::move(fields);
        thinking_for_planning_ = for_planning;
    }
    const json& thinking() const { return thinking_; }
    bool thinking_for_planning() const { return thinking_for_planning_; }
    ModelReply complete(const std::vector<ChatMessage>& messages, const std::vector<ToolSpec>& tools,
                        const std::function<void(const std::string&)>& on_text, const CancelToken& cancel) override;
    ModelReply stream(const std::vector<ChatMessage>& messages, const std::vector<ToolSpec>& tools, const StreamSink& sink, const CancelToken& cancel) override;
    /// llama.cpp reports the loaded context size at /props. Other servers do not, and then compaction stays manual.
    /// Asked once per client: a client lives for one run, so a run asks the server once.
    int context_window() override;
    /// From the chat template llama.cpp reports at /props (chat_template), asked once per client.
    std::vector<std::pair<std::string, std::string>> template_markers() override;
    /// What llama.cpp says at /props (chat_template_caps.supports_preserve_reasoning), asked with the context's size.
    bool keeps_thinking() override;
    std::unique_ptr<ChatModel> clone() const override { return std::make_unique<OpenAIClient>(*this); }
    /// The model's chat template from wherever the server or the model file says it: llama.cpp's /props, Ollama's
    /// /api/show, or the GGUF's tokenizer.chat_template. Empty when nothing says.
    std::string chat_template_text();
    /// Model IDs the server lists, or nothing when it does not answer.
    static std::optional<std::vector<std::string>> models(const std::string& url, const std::string& key = "", double timeout_seconds = 2);
private:
    ModelEndpoint endpoint_;
    std::string base_;
    json extra_body_ = json::object(), thinking_ = json::object();
    bool thinking_for_planning_ = false;
    std::optional<int> window_;
    bool keeps_thinking_ = false;
    /// Set once the server rejected tools[]: tools then go as text (docs/design/agent-loop.md §4).
    bool tools_rejected_ = false;
    std::optional<std::vector<std::pair<std::string, std::string>>> markers_;
};

/// While one lives on this thread, the requests it makes are Mason's planning calls: working out the checks and the
/// plan before the work starts. With Thinking on Auto the model thinks on these and not on tool-call steps.
class PlanningCall {
public:
    PlanningCall();
    ~PlanningCall();
    PlanningCall(const PlanningCall&) = delete;
    PlanningCall& operator=(const PlanningCall&) = delete;
private:
    bool outer_;
};
bool in_planning_call();

/// While one lives on this thread, Thinking on Auto is decided once for the agent's request instead of
/// per step (docs/design/harness-speed.md §1): the request's steps all send `think`, so the prompt the server cached
/// does not change between steps. Mason's own planning calls (PlanningCall) still think.
class RequestThinking {
public:
    explicit RequestThinking(bool think);
    ~RequestThinking();
    RequestThinking(const RequestThinking&) = delete;
    RequestThinking& operator=(const RequestThinking&) = delete;
private:
    std::optional<bool> outer_;
};
/// The request's decision, when a RequestThinking lives on this thread.
std::optional<bool> request_thinking();

/// True when something accepts connections on 127.0.0.1:port within `timeout_ms`: the fast check before an HTTP probe,
/// so ports with nothing on them cost a refused connect instead of a request timeout (docs/design/harness-speed.md §9).
bool port_listening(int port, int timeout_ms = 150);
/// For a URL on this computer (127.0.0.1, localhost, ::1): whether its port is listening. Any other URL: true.
bool local_port_open(const std::string& url);

/// What a model request is for, sent as the X-Mason-Purpose header on every request (docs/design/harness-speed.md §9):
/// step, digest, plan, measure, review or test. While one lives on this thread its requests carry `purpose`.
class RequestPurpose {
public:
    explicit RequestPurpose(const char* purpose);
    ~RequestPurpose();
    RequestPurpose(const RequestPurpose&) = delete;
    RequestPurpose& operator=(const RequestPurpose&) = delete;
private:
    const char* outer_;
};
/// The purpose of a request made now on this thread: the innermost RequestPurpose, else "plan" in a PlanningCall, else "step".
std::string request_purpose();

/// The tools as text, for a server that rejected tools[]: how to write a call as JSON, then each tool.
std::string text_tools(const std::vector<ToolSpec>& tools);
/// The opening and closing markers a chat template writes around a tool call (a closer may be empty: it runs to the end).
std::vector<std::pair<std::string, std::string>> tool_call_markers(const std::string& chat_template);

}  // namespace mason
