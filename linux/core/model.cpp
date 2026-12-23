#include "model.hpp"
#include "download_retry.hpp"
#include "gpu_lock.hpp"
#include "generation.hpp"
#include "model_memory.hpp"
#include "models.hpp"
#include "numbers.hpp"
#include "policy.hpp"
#include "rx.hpp"

#include <algorithm>
#include <array>
#include <cstdio>
#include <chrono>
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
    rx::smatch match;
    static const rx::regex pattern(R"(^https?://([^/:?#]+))", rx::regex::icase);
    return rx::regex_search(url, match, pattern) ? to_lower(match[1].str()) : "";
}
/// The host with its port, to tell one server from another.
std::string place_of(const std::string& url) {
    const size_t start = url.find("://");
    return start == std::string::npos ? "" : to_lower(url.substr(start + 3, url.find('/', start + 3) - start - 3));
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
    if (method != "DELETE" && !(method == "GET" && body.empty())) {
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
struct PieceSink {
    const std::function<bool(const char*, size_t)>* on_data;
    long* status;
    CURL* curl;
    bool enough = false;
    std::exception_ptr failure;
};
size_t piece_writer(char* data, size_t size, size_t count, void* user) {
    auto* sink = static_cast<PieceSink*>(user);
    curl_easy_getinfo(sink->curl, CURLINFO_RESPONSE_CODE, sink->status);
    try {
        sink->enough = !(*sink->on_data)(data, size * count);
    } catch (...) {
        sink->failure = std::current_exception();
    }
    return sink->enough || sink->failure ? 0 : size * count;
}
}  // namespace

StreamEnd http_stream(const std::string& method, const std::string& url, const std::vector<std::string>& headers, const std::string& body, double timeout_seconds,
                      const std::function<bool(const char*, size_t)>& on_data, long& status, std::map<std::string, std::string>& reply_headers, const CancelToken& cancel) {
    ensure_curl();
    Handle handle;
    if (!handle.curl) throw Error("The network library could not start.");
    PieceSink sink{&on_data, &status, handle.curl, false, nullptr};
    status = 0;
    handle.set_headers(headers);
    curl_easy_setopt(handle.curl, CURLOPT_URL, url.c_str());
    curl_easy_setopt(handle.curl, CURLOPT_CUSTOMREQUEST, method.c_str());
    if (method == "POST") {
        curl_easy_setopt(handle.curl, CURLOPT_POSTFIELDS, body.c_str());
        curl_easy_setopt(handle.curl, CURLOPT_POSTFIELDSIZE_LARGE, static_cast<curl_off_t>(body.size()));
    }
    curl_easy_setopt(handle.curl, CURLOPT_TIMEOUT_MS, std::max(1L, static_cast<long>(timeout_seconds * 1000)));
    curl_easy_setopt(handle.curl, CURLOPT_NOSIGNAL, 1L);
    curl_easy_setopt(handle.curl, CURLOPT_FOLLOWLOCATION, 0L);
    curl_easy_setopt(handle.curl, CURLOPT_PROXY, "");
    curl_easy_setopt(handle.curl, CURLOPT_WRITEFUNCTION, piece_writer);
    curl_easy_setopt(handle.curl, CURLOPT_WRITEDATA, &sink);
    curl_easy_setopt(handle.curl, CURLOPT_HEADERFUNCTION, collect_header);
    curl_easy_setopt(handle.curl, CURLOPT_HEADERDATA, &reply_headers);
    watch_cancel(handle.curl, &cancel);
    const CURLcode code = curl_easy_perform(handle.curl);
    if (sink.failure) std::rethrow_exception(sink.failure);
    if (code == CURLE_ABORTED_BY_CALLBACK && is_cancelled(cancel)) throw Cancelled();
    curl_easy_getinfo(handle.curl, CURLINFO_RESPONSE_CODE, &status);
    if (sink.enough) return StreamEnd::Enough;
    if (code == CURLE_OK) return StreamEnd::Whole;
    if (code == CURLE_OPERATION_TIMEDOUT) return StreamEnd::TimedOut;
    return status == 0 ? StreamEnd::Unreached : StreamEnd::Broken;
}

namespace {
struct LineSink {
    const std::function<void(const std::string&)>* on_line;
    std::string buffer, error_body;
    CURL* curl;
    std::exception_ptr failure;
    std::map<std::string, std::string>* headers = nullptr;
};
size_t header_collector(char* data, size_t size, size_t count, void* user) {
    auto* headers = static_cast<std::map<std::string, std::string>*>(user);
    const std::string line(data, size * count);
    const size_t colon = line.find(':');
    if (headers && colon != std::string::npos) (*headers)[to_lower(trim(line.substr(0, colon)))] = trim(line.substr(colon + 1));
    return size * count;
}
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
                     const std::function<void(const std::string&)>& on_line, const CancelToken& cancel, std::string* error_body,
                     std::map<std::string, std::string>* reply_headers) {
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
    if (reply_headers) {
        curl_easy_setopt(handle.curl, CURLOPT_HEADERFUNCTION, header_collector);
        curl_easy_setopt(handle.curl, CURLOPT_HEADERDATA, reply_headers);
    }
    watch_cancel(handle.curl, &cancel);
    const CURLcode code = curl_easy_perform(handle.curl);
    if (sink.failure) std::rethrow_exception(sink.failure);
    if (code == CURLE_ABORTED_BY_CALLBACK && is_cancelled(cancel)) throw Cancelled();
    if (code != CURLE_OK) {
        ModelUnavailable failure("The model server did not answer: " + std::string(error[0] ? error : curl_easy_strerror(code)));
        // Reached, then lost: worth asking again. Nothing listening, or no such host: not.
        failure.dropped = code != CURLE_COULDNT_CONNECT && code != CURLE_COULDNT_RESOLVE_HOST && code != CURLE_COULDNT_RESOLVE_PROXY && code != CURLE_UNSUPPORTED_PROTOCOL && code != CURLE_URL_MALFORMAT;
        throw failure;
    }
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
    bool other = false;          ///< a mismatch because the file itself isn't the one those bytes came from
    std::string etag;
    const std::function<void(const std::string&)>* on_etag = nullptr;
    const std::function<void(int64_t, int64_t)>* progress = nullptr;
    DownloadNote* note = nullptr;
    CURL* curl = nullptr;
    std::string failure;
    int disk_error = 0;          ///< the errno, when it was the disk that failed
    void disk_failed() {
        disk_error = errno;
        failure = DownloadRetry::disk_words(disk_error);
    }
    /// Both name the file, and not the same one.
    bool changed() const { return !known_etag.empty() && !etag.empty() && etag != known_etag; }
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
    static const rx::regex pattern(R"(^\s*bytes\s+(\d+)-(\d+)/(\d+)\s*$)", rx::regex::icase);
    rx::smatch match;
    if (!rx::regex_match(text, match, pattern)) return std::nullopt;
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
            if (sink->offset == 0 || !same_place || sink->changed()) {
                sink->mismatch = true;
                sink->other = sink->changed() || !range || (sink->expected > 0 && (*range)[2] != sink->expected);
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
            if (sink->offset > 0) sink->note->say(sink->changed() ? DownloadRetry::changed : DownloadRetry::not_continued, true);
        }
        sink->file = std::fopen(sink->path->c_str(), sink->appending ? "ab" : "wb");
        if (!sink->file) {
            sink->disk_failed();
            return 0;
        }
        if (sink->appending && sink->etag.empty()) sink->etag = sink->known_etag;
        if (*sink->on_etag) (*sink->on_etag)(sink->etag);
    }
    if (sink->expected > 0 && sink->received + static_cast<int64_t>(bytes) > sink->expected) {
        sink->failure = "The download is larger than declared.";
        return 0;
    }
    if (std::fwrite(data, 1, bytes, sink->file) != bytes) {
        sink->disk_failed();
        return 0;
    }
    sink->hash.update(data, bytes);
    sink->received += static_cast<int64_t>(bytes);
    sink->note->arrived();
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
/// What is on disk of a download: its hash so far, its length, and the ETag it came with. Kept from one try to the next,
/// so nothing is read twice.
struct Part {
    Sha256 hash;
    int64_t bytes = 0;
    std::string etag;
};
/// How one try ended when it didn't break off: with the whole file, or because the bytes here can't be continued.
enum class Ended { Whole, Changed, NotContinued };

/// Asks once for the rest of a file, following its redirects. Throws DownloadInterrupted when it breaks off; `part` then
/// says what has arrived.
Ended ask_for_rest(const std::string& first_url, const fs::path& file, int64_t expected_bytes, const std::vector<std::string>& allowed_hosts, Part& part, DownloadResult& result,
                   const std::function<void(const std::string&)>& on_etag, const std::function<void(int64_t, int64_t)>& progress, DownloadNote& note, const CancelToken& cancel) {
    std::string url = first_url;
    for (int hop = 0; hop < 8; hop++) {
        if (!host_allowed(url, allowed_hosts)) throw Error("Refusing to download from " + (host_of(url).empty() ? std::string("an unknown host") : host_of(url)) + ".");
        Handle handle;
        if (!handle.curl) throw Error("The network library could not start.");
        const int64_t offset = part.bytes;
        ResumeSink sink;
        sink.path = &file;
        sink.kept = part.hash;
        sink.offset = offset;
        sink.expected = expected_bytes;
        sink.known_etag = part.etag;
        sink.on_etag = &on_etag;
        sink.progress = &progress;
        sink.note = &note;
        sink.curl = handle.curl;
        std::vector<std::string> headers;
        if (offset > 0) {
            headers.push_back("Range: bytes=" + std::to_string(offset) + "-");
            // If-Range takes a strong ETag only: with a weak one the server could not promise the same bytes.
            if (!part.etag.empty() && !starts_with(part.etag, "W/")) headers.push_back("If-Range: " + part.etag);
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
        // The last bytes go to the disk only now, and a full one says so only now.
        if (sink.file && std::fclose(sink.file) != 0 && sink.failure.empty()) sink.disk_failed();
        if (sink.disk_error == ENOSPC || sink.disk_error == EDQUOT) DownloadRetry::make_room(file);
        long status = 0;
        curl_easy_getinfo(handle.curl, CURLINFO_RESPONSE_CODE, &status);
        if (sink.decided && !sink.mismatch) {
            part = {sink.hash, sink.received, sink.etag};
            result.etag = sink.etag;
            result.resumed = sink.appending;
            if (!sink.appending && offset > 0) result.restarted = true;
        }
        if (code == CURLE_ABORTED_BY_CALLBACK && is_cancelled(cancel)) throw Cancelled();
        if (!sink.failure.empty()) throw Error(sink.failure);
        // The rest the server offered is of another file, or of the same file from another place: start again.
        if (sink.mismatch) return sink.other ? Ended::Changed : Ended::NotContinued;
        if (status == 416 && offset > 0) return Ended::Changed;
        if (status >= 400) {
            const int wait = DownloadRetry::asked(sink.headers);
            if (status == 429 || (status == 503 && wait > 0)) throw DownloadInterrupted(DownloadRetry::busy, wait);
            const bool denied = status == 401 || status == 403;
            // A refusal by the host that keeps the files is about the address, which runs out; Hugging Face gives a new one.
            if (status >= 500 || status == 408 || (denied && place_of(url) != place_of(first_url))) throw DownloadInterrupted(DownloadRetry::silent);
            if (denied) throw DownloadRefused("Access was refused (HTTP " + std::to_string(status) + ").");
            throw Error("The download failed (HTTP " + std::to_string(status) + ").");
        }
        if (code != CURLE_OK) throw DownloadInterrupted(status == 0 && code == CURLE_OPERATION_TIMEDOUT ? DownloadRetry::silent : DownloadRetry::lost);
        if (status >= 300) {
            char* next = nullptr;
            curl_easy_getinfo(handle.curl, CURLINFO_REDIRECT_URL, &next);
            if (!next) throw Error("The download was redirected without a destination.");
            url = next;
            continue;
        }
        if (status != 200 && status != 206) throw Error("The download failed (HTTP " + std::to_string(status) + ").");
        if (!sink.decided && expected_bytes <= 0) {
            // An empty body: nothing was written, which only fits an empty file.
            std::FILE* empty = std::fopen(file.c_str(), "wb");
            if (empty) std::fclose(empty);
            part = {};
        }
        if (expected_bytes > 0 && (!sink.decided || sink.received != expected_bytes)) throw DownloadInterrupted(DownloadRetry::lost);
        return Ended::Whole;
    }
    throw Error("Too many download redirects.");
}
}  // namespace

DownloadResult http_download_resume(const std::string& url, const fs::path& file, int64_t expected_bytes, const std::vector<std::string>& allowed_hosts,
                                    const std::string& etag, const std::function<void(const std::string&)>& on_etag,
                                    const std::function<void(int64_t, int64_t)>& progress, const CancelToken& cancel, const DownloadWaits& waits) {
    ensure_curl();
    DownloadResult result;
    std::error_code failure;
    Part part;
    std::tie(part.hash, part.bytes) = hash_of_file(file, cancel);
    part.etag = etag;
    const auto start_over = [&] {
        fs::remove(file, failure);
        part = {};
        result.restarted = true;
    };
    if (part.bytes > 0 && expected_bytes > 0 && part.bytes > expected_bytes) start_over();
    // A file already as long as the published one needs no request: only its hash.
    if (part.bytes > 0 && part.bytes == expected_bytes) {
        result.sha256 = part.hash.hex();
        result.etag = etag;
        result.resumed = true;
        if (progress) progress(part.bytes, expected_bytes);
        return result;
    }
    DownloadRetry retry;
    DownloadNote note(waits.say);
    int restarts = 0;
    while (true) {
        // A connection that keeps breaking and a server that can't go on would otherwise fetch the same bytes for ever.
        if (restarts > 3) throw Error(DownloadRetry::too_often);
        const int64_t before = part.bytes;
        const bool restarted = std::exchange(result.restarted, false);
        try {
            const Ended ended = ask_for_rest(url, file, expected_bytes, allowed_hosts, part, result, on_etag, progress, note, cancel);
            if (ended == Ended::Whole) {
                result.restarted = result.restarted || restarted;
                result.sha256 = part.hash.hex();
                note.end();
                return result;
            }
            restarts++;
            start_over();
            note.say(ended == Ended::Changed ? DownloadRetry::changed : DownloadRetry::not_continued, true);
        } catch (const DownloadInterrupted& broke) {
            if (part.bytes > (result.restarted ? 0 : before)) retry.arrived();
            if (result.restarted) restarts++;
            result.restarted = result.restarted || restarted;
            const auto seconds = retry.next(broke.wait);
            if (!seconds) throw DownloadInterrupted(DownloadRetry::kept(broke.what()));
            for (int left = *seconds; left > 0; left--) {
                note.say(DownloadRetry::line(broke.what(), left));
                if (waits.second) waits.second();
                for (int tenth = 0; tenth < 10; tenth++) {
                    if (is_cancelled(cancel)) throw Cancelled();
                    if (!waits.second) std::this_thread::sleep_for(std::chrono::milliseconds(100));
                }
            }
            note.say(DownloadRetry::line(broke.what(), 0));
        }
    }
}

namespace {
struct FirstBytesSink {
    const std::function<bool(const char*, size_t)>* take;
    CURL* curl;
    std::exception_ptr failure;
    bool enough = false;
};
size_t first_bytes_writer(char* data, size_t size, size_t count, void* user) {
    auto* sink = static_cast<FirstBytesSink*>(user);
    long status = 0;
    curl_easy_getinfo(sink->curl, CURLINFO_RESPONSE_CODE, &status);
    if (status != 200 && status != 206) return size * count;  // a redirect or error body is not the file
    try {
        sink->enough = !(*sink->take)(data, size * count);
    } catch (...) {
        sink->failure = std::current_exception();
    }
    return sink->enough || sink->failure ? 0 : size * count;
}
RangeReply range_request(const std::string& url, const std::vector<std::string>& headers, const std::function<bool(const char*, size_t)>& take, const CancelToken& cancel, double seconds) {
    ensure_curl();
    Handle handle;
    if (!handle.curl) throw Error("The network library could not start.");
    FirstBytesSink sink{&take, handle.curl, nullptr};
    char error[CURL_ERROR_SIZE] = "";
    handle.set_headers(headers);
    curl_easy_setopt(handle.curl, CURLOPT_URL, url.c_str());
    curl_easy_setopt(handle.curl, CURLOPT_NOSIGNAL, 1L);
    curl_easy_setopt(handle.curl, CURLOPT_FOLLOWLOCATION, 0L);
    curl_easy_setopt(handle.curl, CURLOPT_CONNECTTIMEOUT, 30L);
    curl_easy_setopt(handle.curl, CURLOPT_TIMEOUT_MS, static_cast<long>(seconds * 1000));
    curl_easy_setopt(handle.curl, CURLOPT_WRITEFUNCTION, first_bytes_writer);
    curl_easy_setopt(handle.curl, CURLOPT_WRITEDATA, &sink);
    curl_easy_setopt(handle.curl, CURLOPT_ERRORBUFFER, error);
    watch_cancel(handle.curl, &cancel);
    const CURLcode code = curl_easy_perform(handle.curl);
    if (sink.failure) std::rethrow_exception(sink.failure);
    if (code == CURLE_ABORTED_BY_CALLBACK && is_cancelled(cancel)) throw Cancelled();
    if (code != CURLE_OK && !sink.enough) throw Error("No answer from " + host_of(url) + ": " + (error[0] ? error : curl_easy_strerror(code)));
    RangeReply reply;
    curl_easy_getinfo(handle.curl, CURLINFO_RESPONSE_CODE, &reply.status);
    char* next = nullptr;
    curl_easy_getinfo(handle.curl, CURLINFO_REDIRECT_URL, &next);
    if (next) reply.location = next;
    return reply;
}
}  // namespace

void http_first_bytes(const std::string& first_url, int64_t limit, const std::vector<std::string>& allowed_hosts, const std::function<bool(const char*, size_t)>& take, const CancelToken& cancel,
                      std::chrono::steady_clock::time_point deadline, const RangeRequest& request) {
    std::string url = first_url;
    for (int hop = 0; hop < 8; hop++) {
        if (!host_allowed(url, allowed_hosts)) throw Error("Refusing to read from " + (host_of(url).empty() ? std::string("an unknown host") : host_of(url)) + ".");
        const double left = std::chrono::duration<double>(deadline - std::chrono::steady_clock::now()).count();
        if (left < 0.001) throw Error("The file took too long to read.");
        const RangeReply reply = (request ? request : range_request)(url, {"Range: bytes=0-" + std::to_string(limit - 1)}, take, cancel, left);
        if (reply.status >= 300 && reply.status < 400 && !reply.location.empty()) {
            url = reply.location;
            continue;
        }
        if (reply.status != 200 && reply.status != 206) throw Error("The file could not be read (HTTP " + std::to_string(reply.status) + ").");
        return;
    }
    throw Error("Too many redirects.");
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

namespace {

std::string server_host(const std::string& url) {
    static const rx::regex pattern(R"(^https?://(\[[0-9a-fA-F:]+\]|[A-Za-z0-9.\-]+)(:\d{1,5})?(/.*)?$)");
    rx::smatch match;
    const std::string trimmed = trim(url);
    if (!rx::regex_match(trimmed, match, pattern)) return "";
    std::string host = to_lower(match[1].str());
    if (host.front() == '[') host = host.substr(1, host.size() - 2);
    return host;
}

bool loopback_host(const std::string& host) {
    static const rx::regex loopback(R"(127(\.\d{1,3}){3})");
    return host == "localhost" || host == "::1" || rx::regex_match(host, loopback);
}

/// A host on the local network: a private or link-local address, a .local/.lan/.home.arpa name or a one-word name.
bool lan_host(const std::string& host) {
    rx::smatch match;
    static const rx::regex four(R"((\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3}))");
    if (rx::regex_match(host, match, four)) {
        const int a = std::stoi(match[1].str()), b = std::stoi(match[2].str());
        return a == 10 || (a == 172 && b >= 16 && b <= 31) || (a == 192 && b == 168) || (a == 169 && b == 254);
    }
    if (host.find(':') != std::string::npos) return starts_with(host, "fd") || starts_with(host, "fc") || starts_with(host, "fe80");
    if (host.find('.') == std::string::npos) return !host.empty();
    for (const char* suffix : {".local", ".lan", ".home.arpa", ".internal"}) {
        if (host.size() > std::strlen(suffix) && host.compare(host.size() - std::strlen(suffix), std::strlen(suffix), suffix) == 0) return true;
    }
    return false;
}

fs::path remote_file(const fs::path& home) { return home / "remote-model-servers.json"; }

std::string root_of(const std::string& url) {
    std::string root = trim(url);
    while (!root.empty() && root.back() == '/') root.pop_back();
    if (root.size() >= 3 && root.compare(root.size() - 3, 3, "/v1") == 0) root.resize(root.size() - 3);
    return root + "/";
}

}  // namespace

std::vector<RemoteServer> remote_servers(const fs::path& home) {
    std::vector<RemoteServer> found;
    std::error_code failure;
    if (!fs::is_regular_file(remote_file(home), failure)) return found;
    try {
        const json list = json::parse(read_file(remote_file(home)), nullptr, false);
        if (!list.is_array()) return found;
        for (const json& item : list) {
            if (item.is_object() && item.contains("url") && item["url"].is_string()) found.push_back({item["url"].get<std::string>(), item.value("key", "")});
        }
    } catch (const std::exception&) {
    }
    return found;
}

bool is_remote_url(const std::string& url) {
    const std::string host = server_host(url);
    return !host.empty() && !loopback_host(host);
}

void add_remote_server(const fs::path& home, const std::string& url, const std::string& key) {
    const std::string host = server_host(url);
    if (host.empty()) throw Error("Use the server's address, such as http://192.168.1.20:8080.");
    if (loopback_host(host)) throw Error("That server is on this computer; it needs no adding.");
    if (!lan_host(host)) throw Error(host + " is not on the local network. Add a server by its private address (192.168.x.x, 10.x.x.x), a .local name, or its one-word host name.");
    std::vector<RemoteServer> servers = remote_servers(home);
    const std::string root = root_of(url);
    servers.erase(std::remove_if(servers.begin(), servers.end(), [&](const RemoteServer& item) { return root_of(item.url) == root; }), servers.end());
    servers.push_back({root, key});
    json list = json::array();
    for (const RemoteServer& item : servers) list.push_back({{"url", item.url}, {"key", item.key}});
    fs::create_directories(home);
    write_file_atomic(remote_file(home), list.dump(2));
}

void remove_remote_server(const fs::path& home, const std::string& url) {
    std::vector<RemoteServer> servers = remote_servers(home);
    const std::string root = root_of(url);
    const size_t before = servers.size();
    servers.erase(std::remove_if(servers.begin(), servers.end(), [&](const RemoteServer& item) { return root_of(item.url) == root; }), servers.end());
    if (servers.size() == before) throw Error("No remote server " + url + " was added.");
    json list = json::array();
    for (const RemoteServer& item : servers) list.push_back({{"url", item.url}, {"key", item.key}});
    write_file_atomic(remote_file(home), list.dump(2));
}

std::string remote_command(const std::string& arguments, const fs::path& home) {
    const std::vector<std::string> words = split(trim(arguments), ' ', false);
    const std::string verb = words.empty() ? "" : to_lower(words[0]);
    if (verb == "add" && words.size() >= 2 && words.size() <= 3) {
        add_remote_server(home, words[1], words.size() == 3 ? words[2] : "");
        return "Added " + root_of(words[1]) + " (remote)." + (words.size() == 3 ? " Its key is sent to that host only." : "") + " Choose it with --endpoint or /model.";
    }
    if (verb == "remove" && words.size() == 2) {
        remove_remote_server(home, words[1]);
        return "Removed " + root_of(words[1]) + ".";
    }
    if (!verb.empty()) throw Error("Use /remote, /remote add URL [API_KEY] or /remote remove URL.");
    const std::vector<RemoteServer> servers = remote_servers(home);
    if (servers.empty()) return "No model servers on other computers. Add one with /remote add http://192.168.1.20:8080 [API_KEY].";
    std::string said;
    for (const RemoteServer& item : servers) said += (said.empty() ? "" : "\n") + item.url + "  (remote" + (item.key.empty() ? "" : ", with a key") + ")";
    return said;
}

std::string validated_endpoint(const std::string& text) {
    static const rx::regex pattern(R"(^(https?)://(\[[0-9a-fA-F:]+\]|[A-Za-z0-9.\-]+)(:(\d{1,5}))?(/[^?#]*)?$)");
    rx::smatch match;
    const std::string trimmed = trim(text);
    if (!rx::regex_match(trimmed, match, pattern)) throw Error("Use an http URL on this computer, such as http://127.0.0.1:8080.");
    std::string host = match[2].str();
    const std::string bare = host.front() == '[' ? host.substr(1, host.size() - 2) : host;
    // A literal loopback address only: a name such as 127.0.0.1.example.com resolves wherever its owner likes.
    static const rx::regex loopback(R"(127(\.\d{1,3}){3})");
    if (!(to_lower(bare) == "localhost" || bare == "::1" || rx::regex_match(bare, loopback))) {
        // A server on another computer only when the user added it (§15).
        const std::string root = match[1].str() + "://" + host + (match[4].matched ? ":" + match[4].str() : "") + "/";
        const std::vector<RemoteServer> added = remote_servers(data_home());
        const bool known = std::any_of(added.begin(), added.end(), [&](const RemoteServer& item) { return to_lower(root_of(item.url)) == to_lower(root); });
        if (!known) throw Error("Local model connections require localhost or a loopback address. A server on another computer of your network can be used once you add it: /remote add " + root);
    }
    const std::string path = match[5].str();
    if (!(path.empty() || path == "/" || path == "/v1" || path == "/v1/")) throw Error("Use the server's root URL or its /v1 base URL.");
    if (to_lower(bare) == "localhost") host = "127.0.0.1";
    return match[1].str() + "://" + host + (match[4].matched ? ":" + match[4].str() : "") + "/";
}

bool may_connect(const std::string& url) {
    try {
        validated_endpoint(url);
        return true;
    } catch (const std::exception&) {
        return false;
    }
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
    if (payload == "[DONE]") ended_ = true;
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
    if (choice.contains("finish_reason") && choice["finish_reason"].is_string()) {
        reply_.finish_reason = choice["finish_reason"].get<std::string>();
        ended_ = true;
    }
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
                    if (sink && sink->tool_partial && !piece.empty()) sink->tool_partial(index, current.name, current.arguments);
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

std::string text_tools(const std::vector<ToolSpec>& tools) {
    // docs/design/harness-like-codex-claude.md §4: protocol version 2, several calls a reply.
    std::string text = "To call tools, reply with only one JSON object: {\"version\":2,\"message\":\"A short update for the user.\",\"tools\":[{\"name\":\"TOOL\",\"arguments\":{...}}]}. "
                       "Put every tool call this step needs in tools (1 to 8); they run in order. "
                       "Each result comes back in a message that starts with [Tool result]. To answer, reply in plain text. The tools:";
    for (const ToolSpec& tool : tools) text += "\n- " + tool.name + ": " + tool.description + " Arguments: " + tool.parameters.dump();
    return text;
}

OpenAIClient::OpenAIClient(ModelEndpoint endpoint) : endpoint_(std::move(endpoint)), base_(validated_endpoint(endpoint_.url)) {
    // The generation settings the user keeps for this connection go with every request, unless a caller sets its own.
    extra_body_ = generation::body(endpoint_);
}

void OpenAIClient::use(ModelEndpoint endpoint) { *this = OpenAIClient(std::move(endpoint)); }

ModelReply OpenAIClient::complete(const std::vector<ChatMessage>& messages, const std::vector<ToolSpec>& tools,
                                  const std::function<void(const std::string&)>& on_text, const CancelToken& cancel) {
    StreamSink sink;
    sink.text = on_text;
    return stream(messages, tools, sink, cancel);
}

ModelReply OpenAIClient::stream(const std::vector<ChatMessage>& messages, const std::vector<ToolSpec>& tools, const StreamSink& sink, const CancelToken& cancel) {
    // One request at a time on the GPU, across every Mason on this computer: the turn is held until the reply is in.
    const gpu_lock::Turn turn(cancel);
    // Every OpenAI-compatible server gets tools[] (docs/design/agent-loop.md §4). Only a server that rejected them is
    // sent the tools as text, with calls written as JSON and read back by recover_tool_calls.
    const bool native = tools.empty() || !tools_rejected_;
    json wire = json::array();
    for (const ChatMessage& message : messages) {
        if (!native) {
            std::string content = message.content;
            if (&message == &messages.front() && message.role == "system") content += "\n\n" + text_tools(tools);
            // A reply's calls as the protocol writes them (§4): one version 2 object with its message and tools.
            if (!message.tool_calls.empty()) {
                json calls = json::array();
                for (const ToolCall& call : message.tool_calls) {
                    const json arguments = json::parse(call.arguments, nullptr, false);
                    calls.push_back({{"name", call.name}, {"arguments", arguments.is_discarded() ? json(call.arguments) : arguments}});
                }
                content = json{{"version", 2}, {"message", protocol_message(content).value_or(content)}, {"tools", calls}}.dump();
            }
            wire.push_back({{"role", message.role == "tool" ? "user" : message.role}, {"content", message.role == "tool" ? "[Tool result]\n" + content : content}});
            continue;
        }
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
    for (auto field = thinking_.begin(); field != thinking_.end(); ++field) body[field.key()] = field.value();
    // Auto: this request alone says whether the model thinks. llama.cpp hands chat_template_kwargs to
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
    if (!tools.empty() && native) {
        body["tools"] = json::array();
        for (const ToolSpec& tool : tools) {
            body["tools"].push_back({{"type", "function"}, {"function", {{"name", tool.name}, {"description", tool.description}, {"parameters", tool.parameters}}}});
        }
    }
    std::vector<std::string> headers = {"Content-Type: application/json", "X-Mason-Purpose: " + request_purpose()};
    // An API key goes only to the host it was entered for: a remote server gets the key added with it (§15).
    if (is_remote_url(base_)) {
        for (const RemoteServer& item : remote_servers(data_home())) {
            if (to_lower(root_of(item.url)) == to_lower(base_) && !item.key.empty()) headers.push_back("Authorization: Bearer " + item.key);
        }
    } else if (!endpoint_.key.empty()) {
        headers.push_back("Authorization: Bearer " + endpoint_.key);
    }
    StreamAssembler assembler;
    std::string error_body;
    const std::string payload = body.dump(-1, ' ', false, json::error_handler_t::replace);
    // A server still loading its model answers 503 ("Loading model"): asked again for up to two minutes instead of failing.
    const auto patience = std::chrono::steady_clock::now() + std::chrono::minutes(2);
    long status = 0;
    std::map<std::string, std::string> reply_headers;
    while (true) {
        error_body.clear();
        reply_headers.clear();
        status = http_post_lines(base_ + "v1/chat/completions", headers, payload,
                                 [&](const std::string& line) {
                                     const std::string text = assembler.feed(line, &sink);
                                     if (!text.empty() && sink.text) sink.text(text);
                                 },
                                 cancel, &error_body, &reply_headers);
        if (status != 503 || std::chrono::steady_clock::now() >= patience) break;
        for (int waited = 0; waited < 10; waited++) {
            check_cancel(cancel);
            std::this_thread::sleep_for(std::chrono::milliseconds(100));
        }
    }
    if (status != 200 && native && !tools.empty() && (status == 400 || status == 422 || status == 500 || status == 501) && contains_ci(error_body, "tool")) {
        // The server rejects tools[]: from now on this client sends them as text.
        tools_rejected_ = true;
        return stream(messages, tools, sink, cancel);
    }
    if (status != 200) {
        const std::string detail = trim(error_body);
        ModelUnavailable failure("The model server returned HTTP " + std::to_string(status) + "." + (detail.empty() ? "" : " " + utf8_prefix(detail, 600)), static_cast<int>(status));
        if (const auto wait = reply_headers.find("retry-after"); wait != reply_headers.end()) {
            const std::string& value = wait->second;
            if (!value.empty() && value.find_first_not_of("0123456789.") == std::string::npos) failure.retry_after = std::min(300.0, decimal_number(value).value_or(0));
        }
        throw failure;
    }
    // A stream that stopped without saying it was over was cut off: the step is asked again.
    if (!assembler.ended()) {
        ModelUnavailable failure("The model server's reply stopped part way.", 0);
        failure.dropped = true;
        throw failure;
    }
    return assembler.finish();
}

std::vector<std::pair<std::string, std::string>> OpenAIClient::template_markers() {
    if (markers_) return *markers_;
    markers_.emplace();
    *markers_ = tool_call_markers(chat_template_text());
    return *markers_;
}

std::string OpenAIClient::chat_template_text() {
    // docs/design/harness-parity.md §3: llama.cpp's /props, then Ollama's /api/show, then the GGUF file's own
    // tokenizer.chat_template (the file /props names, else the one Mason last started).
    std::string model_path;
    try {
        const HttpResponse response = http_get(base_ + "props", {}, 3);
        const json object = response.status == 200 ? json::parse(response.body, nullptr, false) : json();
        if (object.is_object() && object.contains("chat_template") && object["chat_template"].is_string() && !object["chat_template"].get<std::string>().empty()) return object["chat_template"].get<std::string>();
        if (object.is_object() && object.contains("model_path") && object["model_path"].is_string()) model_path = object["model_path"].get<std::string>();
    } catch (const std::exception&) {
    }
    try {
        const HttpResponse shown = http_send("POST", base_ + "api/show", {"Content-Type: application/json"}, json{{"model", endpoint_.model}}.dump(), 3, 4 * 1024 * 1024);
        const json object = shown.status == 200 ? json::parse(shown.body, nullptr, false) : json();
        if (object.is_object() && object.contains("template") && object["template"].is_string() && !object["template"].get<std::string>().empty()) return object["template"].get<std::string>();
    } catch (const std::exception&) {
    }
    // A GGUF on this computer only: a remote server's path means nothing here.
    if (is_remote_url(base_)) return "";
    std::error_code failure;
    if (model_path.empty() || !fs::is_regular_file(model_path, failure)) {
        try {
            model_path = Preferences::load().last_model_path;
        } catch (const std::exception&) {
            model_path.clear();
        }
    }
    if (model_path.empty() || to_lower(fs::path(model_path).extension().string()) != ".gguf" || !fs::is_regular_file(model_path, failure)) return "";
    try {
        return read_gguf_profile(model_path).chat_template;
    } catch (const std::exception&) {
        return "";
    }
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
    static const rx::regex local(R"(^https?://(127\.0\.0\.1|localhost|\[::1\])(:(\d+))?(/|$))", rx::regex::icase);
    rx::smatch match;
    if (!rx::regex_search(url, match, local)) return true;
    const int port = match[3].matched ? whole_number(match[3].str()).value_or(0) : (starts_with(to_lower(url), "https") ? 443 : 80);
    if (match[1].str() == "[::1]") return true;  // IPv6 loopback: left to the HTTP probe
    return port > 0 && port < 65536 ? port_listening(port) : true;
}

std::optional<std::vector<std::string>> OpenAIClient::models(const std::string& url, const std::string& key, double timeout_seconds) {
    try {
        // Nothing listening on a local port: no HTTP request, so a closed port costs a refused connect, not a timeout.
        if (!local_port_open(url)) return std::nullopt;
        std::vector<std::string> headers;
        // A remote server gets only the key added with it (§15).
        if (is_remote_url(url)) {
            for (const RemoteServer& item : remote_servers(data_home())) {
                if (to_lower(root_of(item.url)) == to_lower(validated_endpoint(url)) && !item.key.empty()) headers.push_back("Authorization: Bearer " + item.key);
            }
        } else if (!key.empty()) {
            headers.push_back("Authorization: Bearer " + key);
        }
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

namespace {

/// Offered, or accepted under an older name for an offered tool (§3: run_shell for run_command, check_page for browse_page).
bool offered(const std::vector<ToolSpec>& tools, const std::string& name) {
    const std::string now = canonical_tool(name);
    return std::any_of(tools.begin(), tools.end(), [&](const ToolSpec& tool) { return tool.name == name || tool.name == now; });
}

/// The protocol object's calls (§4): version 2's tools, or version 1's one tool. Nothing for another object.
std::optional<std::vector<json>> protocol_calls(const json& value, std::string* why) {
    if (!value.is_object() || !value.contains("version") || !(value.contains("tools") || value.contains("tool"))) return std::nullopt;
    std::vector<json> calls;
    if (value.contains("tools")) {
        const json& listed = value["tools"];
        if (listed.is_null()) return calls;
        if (!listed.is_array()) {
            if (why) *why = "tools must be a list of calls";
            return calls;
        }
        if (listed.size() > kProtocolCalls) {
            if (why) *why = "tools holds " + std::to_string(listed.size()) + " calls; send at most " + std::to_string(kProtocolCalls) + " in one reply";
            return calls;
        }
        for (const json& item : listed) calls.push_back(item);
        return calls;
    }
    if (value["tool"].is_object()) calls.push_back(value["tool"]);
    return calls;
}

/// One call from a JSON object in any of the usual shapes: {"name", "arguments"}, {"function": {...}}, {"tool", "parameters"}.
std::optional<ToolCall> call_from_json(const json& object, const std::vector<ToolSpec>& tools, std::string* why) {
    if (!object.is_object()) return std::nullopt;
    const json& inner = object.contains("function") && object["function"].is_object() ? object["function"] : object;
    std::string name;
    if (inner.contains("name") && inner["name"].is_string()) name = inner["name"].get<std::string>();
    else if (inner.contains("tool") && inner["tool"].is_string()) name = inner["tool"].get<std::string>();
    if (name.empty()) return std::nullopt;
    if (!offered(tools, name)) {
        if (why) *why = "there is no tool named " + name + " here";
        return std::nullopt;
    }
    json arguments = inner.contains("arguments") ? inner["arguments"] : inner.contains("parameters") ? inner["parameters"] : json::object();
    // Arguments written as a string stay as written: the agent repairs almost-JSON.
    if (arguments.is_string()) return ToolCall{"recovered_" + new_id().substr(0, 8), name, arguments.get<std::string>()};
    if (!arguments.is_object()) {
        if (why) *why = "the arguments of " + name + " are not an object";
        return std::nullopt;
    }
    return ToolCall{"recovered_" + new_id().substr(0, 8), name, arguments.dump()};
}

/// <function=name><parameter=key>value</parameter>…</function> (Qwen3-Coder and others). A value that reads as JSON
/// (a number, true, an array) is kept as that; anything else is text.
std::vector<ToolCall> calls_from_parameters(const std::string& body, const std::vector<ToolSpec>& tools, std::string* why) {
    std::vector<ToolCall> calls;
    static const rx::regex function(R"(<function=([A-Za-z0-9_.\-]+)>([\s\S]*?)(?:</function>|$))");
    static const rx::regex parameter(R"(<parameter=([A-Za-z0-9_.\-]+)>\n?([\s\S]*?)\n?</parameter>)");
    for (rx::sregex_iterator it(body.begin(), body.end(), function), end; it != end; ++it) {
        const std::string name = (*it)[1].str(), inside = (*it)[2].str();
        if (!offered(tools, name)) {
            if (why) *why = "there is no tool named " + name + " here";
            continue;
        }
        json arguments = json::object();
        for (rx::sregex_iterator p(inside.begin(), inside.end(), parameter); p != end; ++p) {
            const std::string value = (*p)[2].str();
            const json parsed = json::parse(value, nullptr, false);
            arguments[(*p)[1].str()] = !parsed.is_discarded() && !parsed.is_string() && !value.empty() && (parsed.is_number() || parsed.is_boolean() || parsed.is_array() || parsed.is_object()) ? parsed : json(value);
        }
        calls.push_back({"recovered_" + new_id().substr(0, 8), name, arguments.dump()});
    }
    return calls;
}

/// Every JSON value written one after another in `text` (objects, or arrays of them), read from its first '{' or '['.
std::vector<json> json_values(const std::string& text) {
    std::vector<json> values;
    size_t at = 0;
    while (at < text.size()) {
        const size_t open = text.find_first_of("{[", at);
        if (open == std::string::npos) break;
        // The value's end: the bracket that closes the first one, outside strings.
        int depth = 0;
        bool quoted = false, escaped = false;
        size_t close = std::string::npos;
        for (size_t i = open; i < text.size(); i++) {
            const char c = text[i];
            if (quoted) {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') quoted = false;
                continue;
            }
            if (c == '"') quoted = true;
            else if (c == '{' || c == '[') depth++;
            else if ((c == '}' || c == ']') && --depth == 0) { close = i; break; }
        }
        const std::string piece = text.substr(open, close == std::string::npos ? std::string::npos : close - open + 1);
        const json value = json::parse(piece, nullptr, false);
        if (!value.is_discarded()) values.push_back(value);
        else values.push_back(json(piece));  // kept as text: perhaps almost-JSON
        if (close == std::string::npos) break;
        at = close + 1;
    }
    return values;
}

std::vector<ToolCall> calls_in_body(const std::string& body, const std::vector<ToolSpec>& tools, std::string* why) {
    if (body.find("<function=") != std::string::npos) return calls_from_parameters(body, tools, why);
    std::vector<ToolCall> calls;
    for (const json& value : json_values(body)) {
        if (const std::optional<std::vector<json>> listed = protocol_calls(value, why)) {
            for (const json& item : *listed) {
                if (auto call = call_from_json(item, tools, why)) calls.push_back(*call);
            }
            continue;
        }
        if (value.is_array()) {
            for (const json& item : value) {
                if (auto call = call_from_json(item, tools, why)) calls.push_back(*call);
            }
        } else if (value.is_string()) {
            // Almost-JSON: the name is read, the arguments are left for the agent to repair.
            static const rx::regex named(R"re("name"\s*:\s*"([A-Za-z0-9_.\-]+)"[\s\S]*?"(?:arguments|parameters)"\s*:\s*(\{[\s\S]*))re");
            rx::smatch found;
            const std::string written = value.get<std::string>();
            if (rx::regex_search(written, found, named) && offered(tools, found[1].str())) {
                std::string arguments = found[2].str();
                while (!arguments.empty() && (arguments.back() == '}' || std::isspace(static_cast<unsigned char>(arguments.back())))) arguments.pop_back();
                calls.push_back({"recovered_" + new_id().substr(0, 8), found[1].str(), arguments + "}"});
            } else if (why) {
                *why = "the call is not valid JSON";
            }
        } else if (auto call = call_from_json(value, tools, why)) {
            calls.push_back(*call);
        }
    }
    return calls;
}

std::string escape_regex(const std::string& text) {
    static const rx::regex special(R"([.^$|()\[\]{}*+?\\])");
    return rx::regex_replace(text, special, R"(\$&)");
}

}  // namespace

std::vector<std::pair<std::string, std::string>> tool_call_markers(const std::string& chat_template) {
    std::vector<std::pair<std::string, std::string>> markers;
    auto add = [&](const std::string& open, const std::string& close) {
        if (std::find(markers.begin(), markers.end(), std::make_pair(open, close)) == markers.end()) markers.emplace_back(open, close);
    };
    // Tags the template writes around a call: <tool_call>…</tool_call>, <|tool_call_start|>…<|tool_call_end|>,
    // <｜tool▁call▁begin｜>…<｜tool▁call▁end｜>, and a lone opener such as [TOOL_CALLS] or <|python_tag|> that runs to the end.
    static const rx::regex tag(R"((<\|?[^<>\s"']{0,40}tool[^<>\s"']{0,40}\|?>|<｜[^｜]{0,40}tool[^｜]{0,40}｜>|\[TOOL_CALLS\]|<\|python_tag\|>|<function_calls>))", rx::regex::icase);
    std::vector<std::string> found;
    for (rx::sregex_iterator it(chat_template.begin(), chat_template.end(), tag), end; it != end; ++it) {
        const std::string token = (*it)[1].str();
        if (std::find(found.begin(), found.end(), token) == found.end()) found.push_back(token);
    }
    for (const std::string& token : found) {
        if (starts_with(token, "</")) continue;
        const std::string lowered = to_lower(token);
        if (lowered.find("end") != std::string::npos || lowered.find("response") != std::string::npos || lowered.find("output") != std::string::npos || lowered.find("result") != std::string::npos) continue;
        // Its closer: </name>, or the same token with begin/start turned into end.
        std::string close;
        if (token.size() > 2 && token[0] == '<' && token[1] != '|' && token.find("｜") == std::string::npos) close = "</" + token.substr(1);
        for (const char* opener : {"begin", "start"}) {
            const size_t at = lowered.find(opener);
            if (close.empty() && at != std::string::npos) close = token.substr(0, at) + "end" + token.substr(at + std::strlen(opener));
        }
        if (!close.empty() && std::find(found.begin(), found.end(), close) == found.end() && chat_template.find(close) == std::string::npos) close.clear();
        add(token, close);
    }
    return markers;
}

std::vector<ToolCall> recover_tool_calls(const std::string& text, const std::vector<ToolSpec>& tools, const std::vector<std::pair<std::string, std::string>>& template_markers, std::string* why) {
    // The template's own markers first, then the ones most templates use.
    std::vector<std::pair<std::string, std::string>> markers = template_markers;
    for (const auto& usual : std::vector<std::pair<std::string, std::string>>{{"<tool_call>", "</tool_call>"}, {"<|tool_call_start|>", "<|tool_call_end|>"}, {"[TOOL_CALLS]", ""}, {"<|python_tag|>", ""}}) {
        if (std::find(markers.begin(), markers.end(), usual) == markers.end()) markers.push_back(usual);
    }
    for (const auto& [open, close] : markers) {
        if (open.empty() || text.find(open) == std::string::npos) continue;
        std::vector<ToolCall> calls;
        const rx::regex between(escape_regex(open) + R"(([\s\S]*?))" + (close.empty() ? std::string("(?=" + escape_regex(open) + "|$)") : "(?:" + escape_regex(close) + "|$)"));
        for (rx::sregex_iterator it(text.begin(), text.end(), between), end; it != end; ++it) {
            const std::vector<ToolCall> found = calls_in_body((*it)[1].str(), tools, why);
            calls.insert(calls.end(), found.begin(), found.end());
            if (it->length(0) == 0) break;
        }
        if (!calls.empty()) return calls;
    }
    // Bare <function=…> blocks, fenced JSON, or a reply that is one JSON object.
    if (text.find("<function=") != std::string::npos) {
        std::vector<ToolCall> calls = calls_from_parameters(text, tools, why);
        if (!calls.empty()) return calls;
    }
    std::vector<ToolCall> calls;
    static const rx::regex fenced(R"(```[A-Za-z_]*\s*\n([\s\S]*?)```)");
    for (rx::sregex_iterator it(text.begin(), text.end(), fenced), end; it != end; ++it) {
        const std::string body = trim((*it)[1].str());
        if (body.empty() || (body.front() != '{' && body.front() != '[')) continue;
        const std::vector<ToolCall> found = calls_in_body(body, tools, why);
        calls.insert(calls.end(), found.begin(), found.end());
    }
    if (!calls.empty()) return calls;
    const std::string whole = trim(text);
    if (!whole.empty() && ((whole.front() == '{' && whole.back() == '}') || (whole.front() == '[' && whole.back() == ']'))) return calls_in_body(whole, tools, why);
    return {};
}

std::optional<std::string> protocol_message(const std::string& text) {
    std::string body = trim(text);
    // A fenced object reads the same.
    if (starts_with(body, "```")) {
        const size_t line = body.find('\n');
        const size_t fence = body.rfind("```");
        if (line == std::string::npos || fence == std::string::npos || fence <= line) return std::nullopt;
        body = trim(body.substr(line + 1, fence - line - 1));
    }
    if (body.empty() || body.front() != '{' || body.back() != '}') return std::nullopt;
    const json value = json::parse(body, nullptr, false);
    if (!value.is_object() || !value.contains("version") || !value["version"].is_number_integer() || !(value.contains("tools") || value.contains("tool"))) return std::nullopt;
    const int version = value["version"].get<int>();
    if (version != 1 && version != 2) return std::nullopt;
    return value.contains("message") && value["message"].is_string() ? value["message"].get<std::string>() : std::string();
}

std::optional<ToolCall> recover_tool_call(const std::string& text, const std::vector<ToolSpec>& tools) {
    const std::vector<ToolCall> calls = recover_tool_calls(text, tools);
    if (calls.empty()) return std::nullopt;
    return calls.front();
}

bool looks_like_tool_call(const std::string& text, const std::vector<std::pair<std::string, std::string>>& template_markers) {
    for (const auto& [open, close] : template_markers) {
        if (!open.empty() && text.find(open) != std::string::npos) return true;
    }
    for (const char* sign : {"<tool_call>", "<function=", "<|tool_call", "[TOOL_CALLS]", "<|python_tag|>"}) {
        if (text.find(sign) != std::string::npos) return true;
    }
    return false;
}

}  // namespace mason
