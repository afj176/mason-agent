#include "model.hpp"
#include "gpu_lock.hpp"
#include "generation.hpp"

#include <algorithm>
#include <array>
#include <cstdio>
#include <chrono>
#include <regex>
#include <thread>
#include <curl/curl.h>
#include <cerrno>
#include <arpa/inet.h>
#include <netinet/in.h>
#include <poll.h>
#include <sys/socket.h>
#include <unistd.h>

namespace mason {

namespace {

struct CurlGlobal {
    CurlGlobal() { curl_global_init(CURL_GLOBAL_DEFAULT); }
    ~CurlGlobal() { curl_global_cleanup(); }
};
void ensure_curl() { static CurlGlobal once; }

struct Handle {
    CURL* curl = nullptr;
    curl_slist* headers = nullptr;
    bool* busy = nullptr;
    /// `reuse`: this thread's kept handle, so the connection to the model server stays open between steps
    /// (keep-alive, docs/design/harness-speed.md §9). A nested request on the same thread gets a fresh handle.
    explicit Handle(bool reuse = false) {
        if (reuse) {
            thread_local struct Kept {
                CURL* curl = nullptr;
                bool busy = false;
                ~Kept() { if (curl) curl_easy_cleanup(curl); }
            } kept;
            if (!kept.busy) {
                if (!kept.curl) kept.curl = curl_easy_init();
                else curl_easy_reset(kept.curl);  // options cleared; open connections kept
                if (kept.curl) {
                    kept.busy = true;
                    busy = &kept.busy;
                    curl = kept.curl;
                    return;
                }
            }
        }
        curl = curl_easy_init();
    }
    Handle(const Handle&) = delete;
    Handle& operator=(const Handle&) = delete;
    ~Handle() {
        if (headers) curl_slist_free_all(headers);
        if (busy) *busy = false;
        else if (curl) curl_easy_cleanup(curl);
    }
    void set_headers(const std::vector<std::string>& values) {
        for (const std::string& value : values) headers = curl_slist_append(headers, value.c_str());
        headers = curl_slist_append(headers, "User-Agent: MasonAgent");
        curl_easy_setopt(curl, CURLOPT_HTTPHEADER, headers);
    }
};

int cancel_callback(void* user, curl_off_t, curl_off_t, curl_off_t, curl_off_t) {
    const CancelToken* token = static_cast<const CancelToken*>(user);
    return is_cancelled(*token) ? 1 : 0;
}

void watch_cancel(CURL* curl, const CancelToken* token) {
    curl_easy_setopt(curl, CURLOPT_NOPROGRESS, 0L);
    curl_easy_setopt(curl, CURLOPT_XFERINFOFUNCTION, cancel_callback);
    curl_easy_setopt(curl, CURLOPT_XFERINFODATA, token);
}

size_t append_body(char* data, size_t size, size_t count, void* user) {
    std::string* body = static_cast<std::string*>(user);
    if (body->size() + size * count > 32 * 1024 * 1024) return 0;
    body->append(data, size * count);
    return size * count;
}

std::string host_of(const std::string& url) {
    std::smatch match;
    static const std::regex pattern(R"(^https?://([^/:?#]+))", std::regex::icase);
    return std::regex_search(url, match, pattern) ? to_lower(match[1].str()) : "";
}

}  // namespace

HttpResponse http_get(const std::string& url, const std::vector<std::string>& headers, double timeout_seconds, const CancelToken& cancel) {
    ensure_curl();
    Handle handle;
    if (!handle.curl) throw Error("The network library could not start.");
    HttpResponse response;
    char error[CURL_ERROR_SIZE] = "";
    handle.set_headers(headers);
    curl_easy_setopt(handle.curl, CURLOPT_URL, url.c_str());
    curl_easy_setopt(handle.curl, CURLOPT_TIMEOUT_MS, static_cast<long>(timeout_seconds * 1000));
    curl_easy_setopt(handle.curl, CURLOPT_NOSIGNAL, 1L);
    curl_easy_setopt(handle.curl, CURLOPT_FOLLOWLOCATION, 0L);
    curl_easy_setopt(handle.curl, CURLOPT_WRITEFUNCTION, append_body);
    curl_easy_setopt(handle.curl, CURLOPT_WRITEDATA, &response.body);
    curl_easy_setopt(handle.curl, CURLOPT_ERRORBUFFER, error);
    watch_cancel(handle.curl, &cancel);
    const CURLcode code = curl_easy_perform(handle.curl);
    if (code == CURLE_ABORTED_BY_CALLBACK && is_cancelled(cancel)) throw Cancelled();
    if (code != CURLE_OK) throw Error("No answer from " + host_of(url) + ": " + (error[0] ? error : curl_easy_strerror(code)));
    curl_easy_getinfo(handle.curl, CURLINFO_RESPONSE_CODE, &response.status);
    return response;
}

namespace {
struct Capped {
    std::string body;
    size_t limit;
    bool over = false;
};
size_t append_capped(char* data, size_t size, size_t count, void* user) {
    Capped* sink = static_cast<Capped*>(user);
    if (sink->body.size() + size * count > sink->limit) { sink->over = true; return 0; }
    sink->body.append(data, size * count);
    return size * count;
}
size_t collect_header(char* data, size_t size, size_t count, void* user) {
    auto* found = static_cast<std::map<std::string, std::string>*>(user);
    const std::string line(data, size * count);
    const size_t colon = line.find(':');
    if (colon != std::string::npos) (*found)[to_lower(trim(line.substr(0, colon)))] = trim(line.substr(colon + 1));
    return size * count;
}
}  // namespace

HttpResponse http_send(const std::string& method, const std::string& url, const std::vector<std::string>& headers, const std::string& body,
                       double timeout_seconds, size_t max_bytes, std::map<std::string, std::string>* reply_headers, const CancelToken& cancel) {
    ensure_curl();
    Handle handle;
    if (!handle.curl) throw Error("The network library could not start.");
    Capped sink{"", max_bytes};
    char error[CURL_ERROR_SIZE] = "";
    handle.set_headers(headers);
    curl_easy_setopt(handle.curl, CURLOPT_URL, url.c_str());
    curl_easy_setopt(handle.curl, CURLOPT_CUSTOMREQUEST, method.c_str());
    if (method != "DELETE") {
        curl_easy_setopt(handle.curl, CURLOPT_POSTFIELDS, body.c_str());
        curl_easy_setopt(handle.curl, CURLOPT_POSTFIELDSIZE_LARGE, static_cast<curl_off_t>(body.size()));
    }
    curl_easy_setopt(handle.curl, CURLOPT_TIMEOUT_MS, static_cast<long>(timeout_seconds * 1000));
    curl_easy_setopt(handle.curl, CURLOPT_NOSIGNAL, 1L);
    curl_easy_setopt(handle.curl, CURLOPT_FOLLOWLOCATION, 0L);
    curl_easy_setopt(handle.curl, CURLOPT_PROXY, "");
    curl_easy_setopt(handle.curl, CURLOPT_WRITEFUNCTION, append_capped);
    curl_easy_setopt(handle.curl, CURLOPT_WRITEDATA, &sink);
    if (reply_headers) {
        curl_easy_setopt(handle.curl, CURLOPT_HEADERFUNCTION, collect_header);
        curl_easy_setopt(handle.curl, CURLOPT_HEADERDATA, reply_headers);
    }
    curl_easy_setopt(handle.curl, CURLOPT_ERRORBUFFER, error);
    watch_cancel(handle.curl, &cancel);
    const CURLcode code = curl_easy_perform(handle.curl);
    if (code == CURLE_ABORTED_BY_CALLBACK && is_cancelled(cancel)) throw Cancelled();
    if (sink.over) throw Error("The reply from " + host_of(url) + " is larger than Mason reads.");
    if (code != CURLE_OK) throw Error("No answer from " + host_of(url) + ": " + (error[0] ? error : curl_easy_strerror(code)));
    HttpResponse response;
    response.body = std::move(sink.body);
    curl_easy_getinfo(handle.curl, CURLINFO_RESPONSE_CODE, &response.status);
    return response;
}

namespace {
struct LineSink {
    const std::function<void(const std::string&)>* on_line;
    std::string buffer, error_body;
    CURL* curl;
    std::exception_ptr failure;
};
size_t line_writer(char* data, size_t size, size_t count, void* user) {
    LineSink* sink = static_cast<LineSink*>(user);
    long status = 0;
    curl_easy_getinfo(sink->curl, CURLINFO_RESPONSE_CODE, &status);
    if (status != 200) {
        if (sink->error_body.size() < 4000) sink->error_body.append(data, size * count);
        return size * count;
    }
    sink->buffer.append(data, size * count);
    size_t newline;
    try {
        while ((newline = sink->buffer.find('\n')) != std::string::npos) {
            std::string line = sink->buffer.substr(0, newline);
            sink->buffer.erase(0, newline + 1);
            if (!line.empty() && line.back() == '\r') line.pop_back();
            (*sink->on_line)(line);
        }
    } catch (...) {
        sink->failure = std::current_exception();
        return 0;
    }
    return size * count;
}
}  // namespace

long http_post_lines(const std::string& url, const std::vector<std::string>& headers, const std::string& body,
                     const std::function<void(const std::string&)>& on_line, const CancelToken& cancel, std::string* error_body) {
    ensure_curl();
    Handle handle(true);
    if (!handle.curl) throw Error("The network library could not start.");
    LineSink sink{&on_line, "", "", handle.curl, nullptr};
    char error[CURL_ERROR_SIZE] = "";
    handle.set_headers(headers);
    curl_easy_setopt(handle.curl, CURLOPT_URL, url.c_str());
    curl_easy_setopt(handle.curl, CURLOPT_POST, 1L);
    curl_easy_setopt(handle.curl, CURLOPT_POSTFIELDS, body.data());
    curl_easy_setopt(handle.curl, CURLOPT_POSTFIELDSIZE_LARGE, static_cast<curl_off_t>(body.size()));
    curl_easy_setopt(handle.curl, CURLOPT_NOSIGNAL, 1L);
    curl_easy_setopt(handle.curl, CURLOPT_CONNECTTIMEOUT, 10L);
    // A model can take a long time before its first token; give up only when nothing at all arrives for ten minutes.
    curl_easy_setopt(handle.curl, CURLOPT_LOW_SPEED_LIMIT, 1L);
    curl_easy_setopt(handle.curl, CURLOPT_LOW_SPEED_TIME, 600L);
    curl_easy_setopt(handle.curl, CURLOPT_WRITEFUNCTION, line_writer);
    curl_easy_setopt(handle.curl, CURLOPT_WRITEDATA, &sink);
    curl_easy_setopt(handle.curl, CURLOPT_ERRORBUFFER, error);
    watch_cancel(handle.curl, &cancel);
    const CURLcode code = curl_easy_perform(handle.curl);
    if (sink.failure) std::rethrow_exception(sink.failure);
    if (code == CURLE_ABORTED_BY_CALLBACK && is_cancelled(cancel)) throw Cancelled();
    if (code != CURLE_OK) throw ModelUnavailable("The model server did not answer: " + std::string(error[0] ? error : curl_easy_strerror(code)));
    if (!sink.buffer.empty()) on_line(sink.buffer);
    long status = 0;
    curl_easy_getinfo(handle.curl, CURLINFO_RESPONSE_CODE, &status);
    if (error_body) *error_body = sink.error_body;
    return status;
}

namespace {
struct DownloadSink {
    std::FILE* file;
    Sha256 hash;
    int64_t received = 0, expected = 0;
    const std::function<void(int64_t, int64_t)>* progress;
    CURL* curl;
    std::string failure;
};
size_t download_writer(char* data, size_t size, size_t count, void* user) {
    DownloadSink* sink = static_cast<DownloadSink*>(user);
    long status = 0;
    curl_easy_getinfo(sink->curl, CURLINFO_RESPONSE_CODE, &status);
    if (status != 200) return size * count;  // a redirect or error body is not the file
    const size_t bytes = size * count;
    if (std::fwrite(data, 1, bytes, sink->file) != bytes) {
        sink->failure = "Could not write the download to disk.";
        return 0;
    }
    sink->hash.update(data, bytes);
    sink->received += static_cast<int64_t>(bytes);
    if (sink->expected > 0 && sink->received > sink->expected) {
        sink->failure = "The download is larger than declared.";
        return 0;
    }
    if (*sink->progress) (*sink->progress)(sink->received, std::max(sink->expected, sink->received));
    return bytes;
}
bool host_allowed(const std::string& url, const std::vector<std::string>& allowed) {
    const std::string host = host_of(url);
    // Plain http only to a loopback server that is named outright (a local test server); never to a real host.
    if (starts_with(url, "http://127.0.0.1:") && host == "127.0.0.1") return std::find(allowed.begin(), allowed.end(), "127.0.0.1") != allowed.end();
    if (!starts_with(url, "https://")) return false;
    return std::any_of(allowed.begin(), allowed.end(), [&](const std::string& a) { return host == a || ends_with(host, "." + a); });
}

/// One hop of a resumable download: which response it is, and where its body goes.
struct ResumeSink {
    std::FILE* file = nullptr;
    const fs::path* path = nullptr;
    Sha256 hash;
    Sha256 kept;                 ///< the hash of the bytes that were already on disk
    int64_t offset = 0;          ///< bytes already on disk when the request was sent
    int64_t received = 0;        ///< bytes in the file now
    int64_t expected = 0;
    std::string known_etag;
    std::map<std::string, std::string> headers;
    std::string status_line;
    bool decided = false, appending = false, mismatch = false;
    std::string etag;
    const std::function<void(const std::string&)>* on_etag = nullptr;
    const std::function<void(int64_t, int64_t)>* progress = nullptr;
    CURL* curl = nullptr;
    std::string failure;
};
size_t resume_header(char* data, size_t size, size_t count, void* user) {
    ResumeSink* sink = static_cast<ResumeSink*>(user);
    const std::string line(data, size * count);
    // A new status line starts a new response (after a 100 Continue, say): its headers replace the last ones.
    if (starts_with(line, "HTTP/")) {
        sink->headers.clear();
        sink->status_line = trim(line);
        return size * count;
    }
    const size_t colon = line.find(':');
    if (colon != std::string::npos) sink->headers[to_lower(trim(line.substr(0, colon)))] = trim(line.substr(colon + 1));
    return size * count;
}
/// "bytes 100-999/1000" → {100, 999, 1000}; nothing when it isn't that shape.
std::optional<std::array<int64_t, 3>> content_range(const std::string& text) {
    static const std::regex pattern(R"(^\s*bytes\s+(\d+)-(\d+)/(\d+)\s*$)", std::regex::icase);
    std::smatch match;
    if (!std::regex_match(text, match, pattern)) return std::nullopt;
    try {
        return std::array<int64_t, 3>{std::stoll(match[1].str()), std::stoll(match[2].str()), std::stoll(match[3].str())};
    } catch (const std::exception&) {
        return std::nullopt;
    }
}
size_t resume_writer(char* data, size_t size, size_t count, void* user) {
    ResumeSink* sink = static_cast<ResumeSink*>(user);
    long status = 0;
    curl_easy_getinfo(sink->curl, CURLINFO_RESPONSE_CODE, &status);
    if (status != 200 && status != 206) return size * count;  // a redirect or error body is not the file
    const size_t bytes = size * count;
    if (!sink->decided) {
        sink->decided = true;
        const auto found = sink->headers.find("etag");
        sink->etag = found != sink->headers.end() ? found->second : "";
        if (status == 206) {
            // The rest of the same file: it starts where the bytes on disk end, is as long as the published file, and
            // carries the ETag the first bytes came with.
            const auto range = sink->headers.count("content-range") ? content_range(sink->headers["content-range"]) : std::nullopt;
            const bool same_place = range && (*range)[0] == sink->offset && (sink->expected <= 0 || ((*range)[2] == sink->expected && (*range)[1] == sink->expected - 1));
            const bool same_file = sink->known_etag.empty() || sink->etag.empty() || sink->etag == sink->known_etag;
            if (sink->offset == 0 || !same_place || !same_file) {
                sink->mismatch = true;
                return 0;
            }
            sink->appending = true;
            sink->hash = sink->kept;
            sink->received = sink->offset;
        } else {
            // The whole file: what was on disk is thrown away and the hash starts again.
            sink->appending = false;
            sink->hash = Sha256();
            sink->received = 0;
        }
        sink->file = std::fopen(sink->path->c_str(), sink->appending ? "ab" : "wb");
        if (!sink->file) {
            sink->failure = "Cannot write " + sink->path->string() + ".";
            return 0;
        }
        if (*sink->on_etag) (*sink->on_etag)(sink->etag);
    }
    if (sink->expected > 0 && sink->received + static_cast<int64_t>(bytes) > sink->expected) {
        sink->failure = "The download is larger than declared.";
        return 0;
    }
    if (std::fwrite(data, 1, bytes, sink->file) != bytes) {
        sink->failure = "Could not write the download to disk.";
        return 0;
    }
    sink->hash.update(data, bytes);
    sink->received += static_cast<int64_t>(bytes);
    if (*sink->progress) (*sink->progress)(sink->received, std::max(sink->expected, sink->received));
    return bytes;
}
/// The SHA-256 of what a file holds now, and its size.
std::pair<Sha256, int64_t> hash_of_file(const fs::path& path, const CancelToken& cancel) {
    Sha256 hash;
    int64_t size = 0;
    std::FILE* in = std::fopen(path.c_str(), "rb");
    if (!in) return {hash, 0};
    std::vector<char> buffer(1 << 20);
    size_t got;
    while ((got = std::fread(buffer.data(), 1, buffer.size(), in)) > 0) {
        if (is_cancelled(cancel)) {
            std::fclose(in);
            throw Cancelled();
        }
        hash.update(buffer.data(), got);
        size += static_cast<int64_t>(got);
    }
    std::fclose(in);
    return {hash, size};
}
}  // namespace

DownloadResult http_download_resume(const std::string& first_url, const fs::path& file, int64_t expected_bytes, const std::vector<std::string>& allowed_hosts,
                                    const std::string& etag, const std::function<void(const std::string&)>& on_etag,
                                    const std::function<void(int64_t, int64_t)>& progress, const CancelToken& cancel) {
    ensure_curl();
    DownloadResult result;
    std::error_code failure;
    // A file already as long as the published one needs no request: only its hash.
    auto [kept, offset] = hash_of_file(file, cancel);
    if (offset > 0 && expected_bytes > 0 && offset > expected_bytes) {
        fs::remove(file, failure);
        kept = Sha256();
        offset = 0;
        result.restarted = true;
    }
    if (offset > 0 && offset == expected_bytes) {
        result.sha256 = kept.hex();
        result.etag = etag;
        result.resumed = true;
        if (progress) progress(offset, expected_bytes);
        return result;
    }
    // At most one fresh start: a server that won't give the rest gets asked for the whole file once.
    for (int attempt = 0; attempt < 2; attempt++) {
        std::string url = first_url;
        bool fresh_start = false;
        for (int hop = 0; hop < 8; hop++) {
            if (!host_allowed(url, allowed_hosts)) throw Error("Refusing to download from " + (host_of(url).empty() ? std::string("an unknown host") : host_of(url)) + ".");
            Handle handle;
            if (!handle.curl) throw Error("The network library could not start.");
            ResumeSink sink;
            sink.path = &file;
            sink.kept = kept;
            sink.offset = offset;
            sink.expected = expected_bytes;
            sink.known_etag = etag;
            sink.on_etag = &on_etag;
            sink.progress = &progress;
            sink.curl = handle.curl;
            std::vector<std::string> headers;
            if (offset > 0) {
                headers.push_back("Range: bytes=" + std::to_string(offset) + "-");
                // If-Range takes a strong ETag only: with a weak one the server could not promise the same bytes.
                if (!etag.empty() && !starts_with(etag, "W/")) headers.push_back("If-Range: " + etag);
            }
            char error[CURL_ERROR_SIZE] = "";
            handle.set_headers(headers);
            curl_easy_setopt(handle.curl, CURLOPT_URL, url.c_str());
            curl_easy_setopt(handle.curl, CURLOPT_NOSIGNAL, 1L);
            curl_easy_setopt(handle.curl, CURLOPT_FOLLOWLOCATION, 0L);
            curl_easy_setopt(handle.curl, CURLOPT_CONNECTTIMEOUT, 30L);
            curl_easy_setopt(handle.curl, CURLOPT_LOW_SPEED_LIMIT, 1L);
            curl_easy_setopt(handle.curl, CURLOPT_LOW_SPEED_TIME, 60L);
            curl_easy_setopt(handle.curl, CURLOPT_HEADERFUNCTION, resume_header);
            curl_easy_setopt(handle.curl, CURLOPT_HEADERDATA, &sink);
            curl_easy_setopt(handle.curl, CURLOPT_WRITEFUNCTION, resume_writer);
            curl_easy_setopt(handle.curl, CURLOPT_WRITEDATA, &sink);
            curl_easy_setopt(handle.curl, CURLOPT_ERRORBUFFER, error);
            watch_cancel(handle.curl, &cancel);
            const CURLcode code = curl_easy_perform(handle.curl);
            if (sink.file) std::fclose(sink.file);
            long status = 0;
            curl_easy_getinfo(handle.curl, CURLINFO_RESPONSE_CODE, &status);
            if (sink.decided && !sink.mismatch) {
                result.etag = sink.etag;
                result.resumed = sink.appending;
                if (!sink.appending && offset > 0) result.restarted = true;
            }
            if (code == CURLE_ABORTED_BY_CALLBACK && is_cancelled(cancel)) throw Cancelled();
            if (!sink.failure.empty()) throw Error(sink.failure);
            // The rest the server offered is of another file, or of the same file from another place: start again.
            if (sink.mismatch || (status == 416 && offset > 0)) {
                fresh_start = true;
                break;
            }
            if (code != CURLE_OK) throw DownloadInterrupted("The download stopped: " + std::string(error[0] ? error : curl_easy_strerror(code)));
            if (status >= 300 && status < 400) {
                char* next = nullptr;
                curl_easy_getinfo(handle.curl, CURLINFO_REDIRECT_URL, &next);
                if (!next) throw Error("The download was redirected without a destination.");
                url = next;
                continue;
            }
            if (status == 401 || status == 403) throw Error("Access was refused (HTTP " + std::to_string(status) + "). The repository may need you to accept its terms on its model page.");
            if (status >= 500) throw DownloadInterrupted("The download stopped: the server answered HTTP " + std::to_string(status) + ".");
            if (status != 200 && status != 206) throw Error("The download failed (HTTP " + std::to_string(status) + ").");
            if (!sink.decided) {
                // An empty body: nothing was written, which only fits an empty file.
                if (expected_bytes > 0) throw DownloadInterrupted("The download stopped before any data arrived.");
                std::FILE* empty = std::fopen(file.c_str(), "wb");
                if (empty) std::fclose(empty);
            }
            if (expected_bytes > 0 && sink.received != expected_bytes) {
                throw DownloadInterrupted("The download ended early (" + std::to_string(sink.received) + " of " + std::to_string(expected_bytes) + " bytes).");
            }
            result.sha256 = (sink.decided ? sink.hash : Sha256()).hex();
            return result;
        }
        if (!fresh_start) throw Error("Too many download redirects.");
        fs::remove(file, failure);
        kept = Sha256();
        offset = 0;
        result.restarted = true;
    }
    throw Error("The server would not send the file from the start.");
}

// ---- planning calls --------------------------------------------------------------------------------------------

namespace {
thread_local bool planning_now = false;
}
PlanningCall::PlanningCall() : outer_(planning_now) { planning_now = true; }
PlanningCall::~PlanningCall() { planning_now = outer_; }
bool in_planning_call() { return planning_now; }

namespace {
thread_local std::optional<bool> request_think;
}
RequestThinking::RequestThinking(bool think) : outer_(request_think) { request_think = think; }
RequestThinking::~RequestThinking() { request_think = outer_; }
std::optional<bool> request_thinking() { return request_think; }

namespace {
thread_local const char* purpose_now = nullptr;
}
RequestPurpose::RequestPurpose(const char* purpose) : outer_(purpose_now) { purpose_now = purpose; }
RequestPurpose::~RequestPurpose() { purpose_now = outer_; }
std::string request_purpose() { return purpose_now ? purpose_now : planning_now ? "plan" : "step"; }

std::string http_download(const std::string& first_url, const fs::path& file, int64_t expected_bytes, const std::vector<std::string>& allowed_hosts,
                          const std::function<void(int64_t, int64_t)>& progress, const CancelToken& cancel) {
    ensure_curl();
    std::string url = first_url;
    // Redirects are followed by hand so each hop can be checked against the allowed hosts.
    for (int hop = 0; hop < 8; hop++) {
        if (!host_allowed(url, allowed_hosts)) throw Error("Refusing to download from " + (host_of(url).empty() ? std::string("an unknown host") : host_of(url)) + ".");
        Handle handle;
        if (!handle.curl) throw Error("The network library could not start.");
        std::FILE* out = std::fopen(file.c_str(), "wb");
        if (!out) throw Error("Cannot write " + file.string() + ".");
        DownloadSink sink{out, Sha256(), 0, expected_bytes, &progress, handle.curl, ""};
        char error[CURL_ERROR_SIZE] = "";
        handle.set_headers({});
        curl_easy_setopt(handle.curl, CURLOPT_URL, url.c_str());
        curl_easy_setopt(handle.curl, CURLOPT_NOSIGNAL, 1L);
        curl_easy_setopt(handle.curl, CURLOPT_FOLLOWLOCATION, 0L);
        curl_easy_setopt(handle.curl, CURLOPT_CONNECTTIMEOUT, 30L);
        curl_easy_setopt(handle.curl, CURLOPT_LOW_SPEED_LIMIT, 1L);
        curl_easy_setopt(handle.curl, CURLOPT_LOW_SPEED_TIME, 60L);
        curl_easy_setopt(handle.curl, CURLOPT_WRITEFUNCTION, download_writer);
        curl_easy_setopt(handle.curl, CURLOPT_WRITEDATA, &sink);
        curl_easy_setopt(handle.curl, CURLOPT_ERRORBUFFER, error);
        watch_cancel(handle.curl, &cancel);
        const CURLcode code = curl_easy_perform(handle.curl);
        std::fclose(out);
        if (code == CURLE_ABORTED_BY_CALLBACK && is_cancelled(cancel)) throw Cancelled();
        if (!sink.failure.empty()) throw Error(sink.failure);
        if (code != CURLE_OK) throw Error("The download failed: " + std::string(error[0] ? error : curl_easy_strerror(code)));
        long status = 0;
        curl_easy_getinfo(handle.curl, CURLINFO_RESPONSE_CODE, &status);
        if (status >= 300 && status < 400) {
            char* next = nullptr;
            curl_easy_getinfo(handle.curl, CURLINFO_REDIRECT_URL, &next);
            if (!next) throw Error("The download was redirected without a destination.");
            url = next;
            continue;
        }
        if (status == 401 || status == 403) throw Error("Access was refused (HTTP " + std::to_string(status) + "). The repository may need you to accept its terms on its model page.");
        if (status != 200) throw Error("The download failed (HTTP " + std::to_string(status) + ").");
        if (expected_bytes > 0 && sink.received != expected_bytes) {
            throw Error("The download ended early (" + std::to_string(sink.received) + " of " + std::to_string(expected_bytes) + " bytes).");
        }
        return sink.hash.hex();
    }
    throw Error("Too many download redirects.");
}

// ---- endpoint --------------------------------------------------------------------------------------------------

std::string validated_endpoint(const std::string& text) {
    static const std::regex pattern(R"(^(https?)://(\[[0-9a-fA-F:]+\]|[A-Za-z0-9.\-]+)(:(\d{1,5}))?(/[^?#]*)?$)");
    std::smatch match;
    const std::string trimmed = trim(text);
    if (!std::regex_match(trimmed, match, pattern)) throw Error("Use an http URL on this computer, such as http://127.0.0.1:8080.");
    std::string host = match[2].str();
    const std::string bare = host.front() == '[' ? host.substr(1, host.size() - 2) : host;
    // A literal loopback address only: a name such as 127.0.0.1.example.com resolves wherever its owner likes.
    static const std::regex loopback(R"(127(\.\d{1,3}){3})");
    if (!(to_lower(bare) == "localhost" || bare == "::1" || std::regex_match(bare, loopback))) throw Error("Local model connections require localhost or a loopback address.");
    const std::string path = match[5].str();
    if (!(path.empty() || path == "/" || path == "/v1" || path == "/v1/")) throw Error("Use the server's root URL or its /v1 base URL.");
    if (to_lower(bare) == "localhost") host = "127.0.0.1";
    return match[1].str() + "://" + host + (match[4].matched ? ":" + match[4].str() : "") + "/";
}

// ---- streaming -------------------------------------------------------------------------------------------------

namespace {
/// How much of `tag` ends `text`: a tag the stream cut in two.
size_t partial_tag(const std::string& text, const std::string& tag) {
    for (size_t length = std::min(text.size(), tag.size() - 1); length > 0; length--) {
        if (text.compare(text.size() - length, length, tag, 0, length) == 0) return length;
    }
    return 0;
}
}  // namespace

std::string StreamAssembler::split_thinking(const std::string& piece, std::string& reasoning) {
    static const std::string open = "<think>", close = "</think>";
    std::string rest = held_ + piece, text;
    held_.clear();
    while (!rest.empty()) {
        const std::string& tag = in_think_ ? close : open;
        const size_t at = rest.find(tag);
        if (at == std::string::npos) {
            const size_t cut = partial_tag(rest, tag);
            held_ = rest.substr(rest.size() - cut);
            (in_think_ ? reasoning : text) += rest.substr(0, rest.size() - cut);
            break;
        }
        (in_think_ ? reasoning : text) += rest.substr(0, at);
        rest.erase(0, at + tag.size());
        in_think_ = !in_think_;
    }
    return text;
}

std::string StreamAssembler::feed(const std::string& line, const StreamSink* sink) {
    if (!starts_with(line, "data:")) return "";
    const std::string payload = trim(line.substr(5));
    if (payload == "[DONE]" || payload.empty()) return "";
    const json object = json::parse(payload, nullptr, false);
    if (!object.is_object()) return "";
    if (object.contains("error") && object["error"].is_object()) throw Error("The model server reported: " + object["error"].value("message", "an error"));
    if (object.contains("usage") && object["usage"].is_object() && object["usage"].contains("prompt_tokens") && object["usage"]["prompt_tokens"].is_number()) {
        reply_.prompt_tokens = object["usage"]["prompt_tokens"].get<int>();
    }
    // llama.cpp reports how fast it generated in its last event.
    if (object.contains("timings") && object["timings"].is_object() && object["timings"].contains("predicted_per_second") && object["timings"]["predicted_per_second"].is_number()) {
        reply_.tokens_per_second = object["timings"]["predicted_per_second"].get<double>();
    }
    if (!object.contains("choices") || !object["choices"].is_array() || object["choices"].empty()) return "";
    const json& choice = object["choices"][0];
    if (choice.contains("finish_reason") && choice["finish_reason"].is_string()) reply_.finish_reason = choice["finish_reason"].get<std::string>();
    if (!choice.contains("delta") || !choice["delta"].is_object()) return "";
    const json& delta = choice["delta"];
    std::string thought;
    // Servers that separate the reasoning send it as reasoning_content (llama.cpp, LM Studio) or reasoning (Ollama).
    for (const char* field : {"reasoning_content", "reasoning"}) {
        if (delta.contains(field) && delta[field].is_string()) thought += delta[field].get<std::string>();
    }
    if (delta.contains("tool_calls") && delta["tool_calls"].is_array()) {
        for (const json& call : delta["tool_calls"]) {
            const size_t index = call.value("index", size_t{0});
            if (index > 16) continue;
            if (partial_.size() <= index) {
                partial_.resize(index + 1);
                lines_.resize(index + 1, 0);
            }
            ToolCall& current = partial_[index];
            if (call.contains("id") && call["id"].is_string() && !call["id"].get<std::string>().empty()) current.id = call["id"].get<std::string>();
            if (call.contains("function") && call["function"].is_object()) {
                const json& function = call["function"];
                if (function.contains("name") && function["name"].is_string()) {
                    const bool first = current.name.empty();
                    current.name += function["name"].get<std::string>();
                    if (first && !current.name.empty() && sink && sink->tool_call_started) sink->tool_call_started(index, current.name);
                }
                if (function.contains("arguments") && function["arguments"].is_string()) {
                    const std::string piece = function["arguments"].get<std::string>();
                    // A line break inside a JSON string travels as the two characters \ and n.
                    const size_t from = current.arguments.empty() ? 0 : current.arguments.size() - 1;
                    current.arguments += piece;
                    for (size_t at = current.arguments.find("\\n", from); at != std::string::npos; at = current.arguments.find("\\n", at + 2)) lines_[index]++;
                    if (sink && sink->tool_args && !piece.empty()) sink->tool_args(index, current.arguments.size(), lines_[index], current.arguments.substr(0, 400));
                }
            }
        }
    }
    std::string text;
    if (delta.contains("content") && delta["content"].is_string()) text = split_thinking(delta["content"].get<std::string>(), thought);
    if (!thought.empty()) {
        reply_.reasoning += thought;
        if (sink && sink->reasoning) sink->reasoning(thought);
    }
    reply_.text += text;
    return text;
}

ModelReply StreamAssembler::finish() {
    // A cut tag that never completed was text after all.
    if (!held_.empty()) {
        (in_think_ ? reply_.reasoning : reply_.text) += held_;
        held_.clear();
    }
    for (size_t index = 0; index < partial_.size(); index++) {
        ToolCall call = partial_[index];
        if (call.name.empty()) continue;
        if (call.id.empty()) call.id = "call_" + std::to_string(index);
        if (trim(call.arguments).empty()) call.arguments = "{}";
        reply_.tool_calls.push_back(std::move(call));
    }
    return reply_;
}

OpenAIClient::OpenAIClient(ModelEndpoint endpoint) : endpoint_(std::move(endpoint)), base_(validated_endpoint(endpoint_.url)) {
    // The generation settings the user keeps for this connection go with every request, unless a caller sets its own.
    extra_body_ = generation::body(endpoint_);
}

ModelReply OpenAIClient::complete(const std::vector<ChatMessage>& messages, const std::vector<ToolSpec>& tools,
                                  const std::function<void(const std::string&)>& on_text, const CancelToken& cancel) {
    StreamSink sink;
    sink.text = on_text;
    return stream(messages, tools, sink, cancel);
}

ModelReply OpenAIClient::stream(const std::vector<ChatMessage>& messages, const std::vector<ToolSpec>& tools, const StreamSink& sink, const CancelToken& cancel) {
    // One request at a time on the GPU, across every Mason on this computer: the turn is held until the reply is in.
    const gpu_lock::Turn turn(cancel);
    json wire = json::array();
    for (const ChatMessage& message : messages) {
        json item = {{"role", message.role}, {"content", message.content}};
        if (!message.images.empty()) {
            // Text and pictures travel as parts of one message.
            item["content"] = json::array({{{"type", "text"}, {"text", message.content}}});
            for (const std::string& image : message.images) item["content"].push_back({{"type", "image_url"}, {"image_url", {{"url", image}}}});
        }
        if (!message.tool_calls.empty()) {
            item["tool_calls"] = json::array();
            for (const ToolCall& call : message.tool_calls) {
                item["tool_calls"].push_back({{"id", call.id}, {"type", "function"}, {"function", {{"name", call.name}, {"arguments", call.arguments}}}});
            }
        }
        if (!message.tool_call_id.empty()) item["tool_call_id"] = message.tool_call_id;
        wire.push_back(std::move(item));
    }
    json body = {{"model", endpoint_.model}, {"stream", true}, {"stream_options", {{"include_usage", true}}}, {"messages", wire}};
    // What a caller asked for beyond the usual: an output limit, a reasoning level.
    for (auto field = extra_body_.begin(); field != extra_body_.end(); ++field) body[field.key()] = field.value();
    // On for planning only: this request alone says whether the model thinks. llama.cpp hands chat_template_kwargs to
    // the chat template for this request (enable_thinking), so the server is never restarted for it.
    // A planning call is Mason's own planning (PlanningCall) and every request that does not answer a tool result (the
    // first call of a request, a call after Mason handed back a failed check); one whose last message is a tool result
    // is a tool-call step. The same rule as on macOS and Windows.
    if (thinking_for_planning_) {
        // Inside an agent request the choice was made once for the whole request (RequestThinking).
        const std::optional<bool> pinned = request_thinking();
        const bool think = in_planning_call() || (pinned ? *pinned : messages.empty() || messages.back().role != "tool");
        json kwargs = body.contains("chat_template_kwargs") && body["chat_template_kwargs"].is_object() ? body["chat_template_kwargs"] : json::object();
        kwargs["enable_thinking"] = think;
        body["chat_template_kwargs"] = kwargs;
    }
    if (!tools.empty()) {
        body["tools"] = json::array();
        for (const ToolSpec& tool : tools) {
            body["tools"].push_back({{"type", "function"}, {"function", {{"name", tool.name}, {"description", tool.description}, {"parameters", tool.parameters}}}});
        }
    }
    std::vector<std::string> headers = {"Content-Type: application/json", "X-Mason-Purpose: " + request_purpose()};
    if (!endpoint_.key.empty()) headers.push_back("Authorization: Bearer " + endpoint_.key);
    StreamAssembler assembler;
    std::string error_body;
    const std::string payload = body.dump(-1, ' ', false, json::error_handler_t::replace);
    // A server still loading its model answers 503 ("Loading model"): asked again for up to two minutes instead of failing.
    const auto patience = std::chrono::steady_clock::now() + std::chrono::minutes(2);
    long status = 0;
    while (true) {
        error_body.clear();
        status = http_post_lines(base_ + "v1/chat/completions", headers, payload,
                                 [&](const std::string& line) {
                                     const std::string text = assembler.feed(line, &sink);
                                     if (!text.empty() && sink.text) sink.text(text);
                                 },
                                 cancel, &error_body);
        if (status != 503 || std::chrono::steady_clock::now() >= patience) break;
        for (int waited = 0; waited < 10; waited++) {
            check_cancel(cancel);
            std::this_thread::sleep_for(std::chrono::milliseconds(100));
        }
    }
    if (status != 200) {
        const std::string detail = trim(error_body);
        throw ModelUnavailable("The model server returned HTTP " + std::to_string(status) + "." + (detail.empty() ? "" : " " + utf8_prefix(detail, 600)), static_cast<int>(status));
    }
    return assembler.finish();
}

int OpenAIClient::context_window() {
    if (window_) return *window_;
    window_ = 0;
    try {
        const HttpResponse response = http_get(base_ + "props", {}, 3);
        if (response.status != 200) return 0;
        const json object = json::parse(response.body, nullptr, false);
        if (!object.is_object()) return 0;
        if (object.contains("default_generation_settings") && object["default_generation_settings"].is_object()) {
            const json& settings = object["default_generation_settings"];
            if (settings.contains("n_ctx") && settings["n_ctx"].is_number_integer()) window_ = std::max(0, settings["n_ctx"].get<int>());
        }
        if (*window_ == 0 && object.contains("n_ctx") && object["n_ctx"].is_number_integer()) window_ = std::max(0, object["n_ctx"].get<int>());
    } catch (const std::exception&) {
    }
    return *window_;
}

bool port_listening(int port, int timeout_ms) {
    const int sock = ::socket(AF_INET, SOCK_STREAM | SOCK_NONBLOCK | SOCK_CLOEXEC, 0);
    if (sock < 0) return true;  // cannot tell: let the HTTP probe decide
    sockaddr_in address{};
    address.sin_family = AF_INET;
    address.sin_port = htons(static_cast<uint16_t>(port));
    address.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    bool open = false;
    if (::connect(sock, reinterpret_cast<const sockaddr*>(&address), sizeof address) == 0) {
        open = true;
    } else if (errno == EINPROGRESS) {
        pollfd waiting{sock, POLLOUT, 0};
        if (::poll(&waiting, 1, timeout_ms) == 1) {
            int failure = 0;
            socklen_t size = sizeof failure;
            open = ::getsockopt(sock, SOL_SOCKET, SO_ERROR, &failure, &size) == 0 && failure == 0;
        }
    }
    ::close(sock);
    return open;
}

bool local_port_open(const std::string& url) {
    static const std::regex local(R"(^https?://(127\.0\.0\.1|localhost|\[::1\])(:(\d+))?(/|$))", std::regex::icase);
    std::smatch match;
    if (!std::regex_search(url, match, local)) return true;
    const int port = match[3].matched ? std::stoi(match[3].str()) : (starts_with(to_lower(url), "https") ? 443 : 80);
    if (match[1].str() == "[::1]") return true;  // IPv6 loopback: left to the HTTP probe
    return port > 0 && port < 65536 ? port_listening(port) : true;
}

std::optional<std::vector<std::string>> OpenAIClient::models(const std::string& url, const std::string& key, double timeout_seconds) {
    try {
        // Nothing listening on a local port: no HTTP request, so a closed port costs a refused connect, not a timeout.
        if (!local_port_open(url)) return std::nullopt;
        std::vector<std::string> headers;
        if (!key.empty()) headers.push_back("Authorization: Bearer " + key);
        const HttpResponse response = http_get(validated_endpoint(url) + "v1/models", headers, timeout_seconds);
        if (response.status != 200) return std::nullopt;
        const json object = json::parse(response.body, nullptr, false);
        std::vector<std::string> ids;
        if (object.is_object() && object.contains("data") && object["data"].is_array()) {
            for (const json& item : object["data"]) {
                if (item.is_object() && item.contains("id") && item["id"].is_string()) ids.push_back(item["id"].get<std::string>());
            }
        }
        return ids;
    } catch (const Error&) {
        return std::nullopt;
    }
}

// ---- tool call recovery ----------------------------------------------------------------------------------------

std::optional<ToolCall> recover_tool_call(const std::string& text, const std::vector<ToolSpec>& tools) {
    std::vector<std::string> candidates;
    static const std::regex tagged(R"(<tool_call>\s*([\s\S]*?)\s*</tool_call>)");
    static const std::regex fenced(R"(```[A-Za-z_]*\s*\n([\s\S]*?)```)");
    for (const std::regex* pattern : {&tagged, &fenced}) {
        for (std::sregex_iterator it(text.begin(), text.end(), *pattern), end; it != end; ++it) candidates.push_back(trim((*it)[1].str()));
    }
    const std::string whole = trim(text);
    if (!whole.empty() && whole.front() == '{' && whole.back() == '}') candidates.push_back(whole);

    for (const std::string& candidate : candidates) {
        if (candidate.empty() || candidate.front() != '{') continue;
        const json object = json::parse(candidate, nullptr, false);
        if (!object.is_object()) continue;
        // {"name": ..., "arguments": {...}} or the OpenAI shape {"function": {"name": ..., "arguments": ...}}.
        const json& inner = object.contains("function") && object["function"].is_object() ? object["function"] : object;
        std::string name;
        if (inner.contains("name") && inner["name"].is_string()) name = inner["name"].get<std::string>();
        else if (inner.contains("tool") && inner["tool"].is_string()) name = inner["tool"].get<std::string>();
        if (std::none_of(tools.begin(), tools.end(), [&](const ToolSpec& tool) { return tool.name == name; })) continue;
        json arguments = inner.contains("arguments") ? inner["arguments"] : inner.contains("parameters") ? inner["parameters"] : json::object();
        if (arguments.is_string()) arguments = json::parse(arguments.get<std::string>(), nullptr, false);
        if (!arguments.is_object()) continue;
        return ToolCall{"recovered_" + new_id().substr(0, 8), name, arguments.dump()};
    }
    return std::nullopt;
}

}  // namespace mason
