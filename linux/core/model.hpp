// Talking to a local model server, and the small HTTP layer under it.
#pragma once
#include <map>

#include "session.hpp"

namespace mason {

/// The model server could not be reached, or answered with an HTTP failure. A request ends as "model unavailable".
struct ModelUnavailable : Error {
    using Error::Error;
    ModelUnavailable(const std::string& message, int http_status) : Error(message), status(http_status) {}
    /// The HTTP status the model server answered with, when it answered with an error; 0 otherwise.
    int status = 0;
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
/// POSTs a body and hands each line of the reply to `on_line` as it arrives. Returns the status; a non-200 body goes to `error_body`.
long http_post_lines(const std::string& url, const std::vector<std::string>& headers, const std::string& body,
                     const std::function<void(const std::string&)>& on_line, const CancelToken& cancel, std::string* error_body);
/// Streams an https file to disk and returns its SHA-256. Redirects are followed only to the hosts given.
std::string http_download(const std::string& url, const fs::path& file, int64_t expected_bytes, const std::vector<std::string>& allowed_hosts,
                          const std::function<void(int64_t done, int64_t total)>& progress, const CancelToken& cancel);

/// The connection dropped or the server failed part way (no answer, a 5xx): the bytes already written are good to resume.
struct DownloadInterrupted : Error {
    using Error::Error;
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
/// before any byte is written. Throws DownloadInterrupted when the transfer breaks, Cancelled when cancelled; either way
/// the bytes received so far stay in `file`.
DownloadResult http_download_resume(const std::string& url, const fs::path& file, int64_t expected_bytes, const std::vector<std::string>& allowed_hosts,
                                    const std::string& etag, const std::function<void(const std::string& etag)>& on_etag,
                                    const std::function<void(int64_t done, int64_t total)>& progress, const CancelToken& cancel);

// ---- models ----------------------------------------------------------------------------------------------------

struct ToolSpec {
    std::string name, description;
    json parameters;  ///< JSON Schema of the arguments object.
};

struct ModelReply {
    std::string text;
    std::vector<ToolCall> tool_calls;
    int prompt_tokens = 0;
    std::string finish_reason;
    /// Generation speed the server reported for this reply, or 0 when it did not.
    double tokens_per_second = 0;
    /// What the model thought before answering (reasoning_content, or <think>…</think> taken out of the text). Not sent back.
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
};

struct ModelEndpoint {
    std::string url, model, key;
    bool operator==(const ModelEndpoint& other) const { return url == other.url && model == other.model; }
};
/// Mason only talks to models on this computer: http(s) on localhost or a literal loopback address.
/// Returns the server root, such as "http://127.0.0.1:8080/".
std::string validated_endpoint(const std::string& text);

/// Assembles a streamed chat completion from server-sent events. Separate from the network so it can be tested with recorded lines.
class StreamAssembler {
public:
    /// Feeds one line of the event stream. Returns newly received assistant text, if any (without <think> parts).
    /// With a sink, reasoning, tool-call starts and argument sizes are reported as they arrive.
    std::string feed(const std::string& line, const StreamSink* sink = nullptr);
    ModelReply finish();
private:
    /// Splits content into answer text and <think> reasoning, holding back a tag cut in two by the stream.
    std::string split_thinking(const std::string& piece, std::string& reasoning);
    ModelReply reply_;
    std::vector<ToolCall> partial_;
    std::vector<size_t> lines_;
    bool in_think_ = false;
    std::string held_;
};

/// An OpenAI-compatible chat completions client (llama.cpp, LM Studio, Ollama and others) with streaming and native tool calls.
class OpenAIClient : public ChatModel {
public:
    explicit OpenAIClient(ModelEndpoint endpoint);
    std::string name() const override { return endpoint_.model; }
    const ModelEndpoint& endpoint() const { return endpoint_; }
    /// Extra fields for the request body, set by a caller that wants an output limit or a reasoning level.
    void set_extra_body(json fields) { extra_body_ = std::move(fields); }
    /// Adds fields to the extra body, keeping the ones already there (such as the generation settings).
    void add_extra_body(const json& fields) { extra_body_.update(fields); }
    const json& extra_body() const { return extra_body_; }
    /// Thinking "On for planning only": each request says itself whether the model thinks (chat_template_kwargs
    /// enable_thinking): on for Mason's planning calls (PlanningCall), off for tool-call steps. Not a server setting.
    void set_thinking_for_planning(bool on) { thinking_for_planning_ = on; }
    bool thinking_for_planning() const { return thinking_for_planning_; }
    ModelReply complete(const std::vector<ChatMessage>& messages, const std::vector<ToolSpec>& tools,
                        const std::function<void(const std::string&)>& on_text, const CancelToken& cancel) override;
    ModelReply stream(const std::vector<ChatMessage>& messages, const std::vector<ToolSpec>& tools, const StreamSink& sink, const CancelToken& cancel) override;
    /// llama.cpp reports the loaded context size at /props. Other servers do not, and then compaction stays manual.
    /// Asked once per client: a client lives for one run, so a run asks the server once.
    int context_window() override;
    /// Model IDs the server lists, or nothing when it does not answer.
    static std::optional<std::vector<std::string>> models(const std::string& url, const std::string& key = "", double timeout_seconds = 2);
private:
    ModelEndpoint endpoint_;
    std::string base_;
    json extra_body_ = json::object();
    bool thinking_for_planning_ = false;
    std::optional<int> window_;
};

/// While one lives on this thread, the requests it makes are Mason's planning calls: working out the checks and the
/// plan before the work starts. With Thinking "On for planning only" the model thinks on these and not on tool-call steps.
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

/// While one lives on this thread, Thinking "On for planning only" is decided once for the agent's request instead of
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

/// Some local models write a tool call as text (fenced JSON, or inside <tool_call> tags) instead of using the server's
/// tool-call channel. When the text names one of the offered tools, that call is recovered so the request can continue.
std::optional<ToolCall> recover_tool_call(const std::string& text, const std::vector<ToolSpec>& tools);

}  // namespace mason
