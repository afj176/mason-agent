#include "mcp_oauth.hpp"

#include "model.hpp"
#include "planning.hpp"
#include "programs.hpp"
#include "rx.hpp"

#include <arpa/inet.h>
#include <netinet/in.h>
#include <poll.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <fcntl.h>
#include <sys/wait.h>
#include <unistd.h>

#include <chrono>
#include <fstream>
#include <mutex>
#include <random>
#include <thread>

namespace mason::mcp::oauth {

namespace {

std::mutex& opener_lock() {
    static std::mutex lock;
    return lock;
}
std::function<void(const std::string&)>& opener() {
    static std::function<void(const std::string&)> open = [](const std::string& url) {
        const std::string program = programs::find("xdg-open");
        if (program.empty()) return;
        // xdg-open with the address as one argument, no shell.
        const pid_t child = fork();
        if (child == 0) {
            setsid();
            execl(program.c_str(), "xdg-open", url.c_str(), static_cast<char*>(nullptr));
            _exit(127);
        }
        if (child > 0) {
            int status = 0;
            waitpid(child, &status, 0);
        }
    };
    return open;
}

std::string encode(const std::string& text) {
    static const char* hex = "0123456789ABCDEF";
    std::string out;
    for (unsigned char c : text) {
        if (std::isalnum(c) || c == '-' || c == '_' || c == '.' || c == '~') out += static_cast<char>(c);
        else {
            out += '%';
            out += hex[c >> 4];
            out += hex[c & 15];
        }
    }
    return out;
}

std::string decode(const std::string& text) {
    std::string out;
    for (size_t i = 0; i < text.size(); i++) {
        if (text[i] == '%' && i + 2 < text.size() && std::isxdigit(static_cast<unsigned char>(text[i + 1])) && std::isxdigit(static_cast<unsigned char>(text[i + 2]))) {
            out += static_cast<char>(std::stoi(text.substr(i + 1, 2), nullptr, 16));
            i += 2;
        } else {
            out += text[i] == '+' ? ' ' : text[i];
        }
    }
    return out;
}

std::string base64url(const std::string& bytes) {
    static const char* alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
    std::string text;
    for (size_t i = 0; i < bytes.size(); i += 3) {
        const unsigned a = static_cast<unsigned char>(bytes[i]), b = i + 1 < bytes.size() ? static_cast<unsigned char>(bytes[i + 1]) : 0, c = i + 2 < bytes.size() ? static_cast<unsigned char>(bytes[i + 2]) : 0;
        text += alphabet[a >> 2];
        text += alphabet[((a & 3) << 4) | (b >> 4)];
        if (i + 1 < bytes.size()) text += alphabet[((b & 15) << 2) | (c >> 6)];
        if (i + 2 < bytes.size()) text += alphabet[c & 63];
    }
    return text;
}

std::string random_text(size_t length) {
    static const char* alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~";
    std::random_device device;
    std::string out;
    for (size_t i = 0; i < length; i++) out += alphabet[device() % 66];
    return out;
}

/// "https://host:port" of a URL.
std::string origin_of(const std::string& url) {
    static const rx::regex pattern(R"(^(https?://[^/?#]+))");
    rx::smatch match;
    return rx::regex_search(url, match, pattern) ? match[1].str() : "";
}

std::string path_of(const std::string& url) {
    const std::string origin = origin_of(url);
    std::string path = url.substr(origin.size());
    const size_t cut = path.find_first_of("?#");
    if (cut != std::string::npos) path.resize(cut);
    while (!path.empty() && path.back() == '/') path.pop_back();
    return path;
}

/// OAuth endpoints go over https, or plain http only on this computer.
void check_secure(const std::string& url, const std::string& what) {
    static const rx::regex local(R"(^http://(127(\.\d{1,3}){3}|\[::1\]|localhost)(:\d{1,5})?(/.*)?$)");
    if (starts_with(url, "https://") || rx::regex_match(url, local)) return;
    throw Error("The " + what + " " + url + " is not https, so Mason will not sign in through it.");
}

json get_json(const std::string& url) {
    check_secure(url, "address");
    const HttpResponse response = http_send("GET", url, {"Accept: application/json"}, "", 15, 256 * 1024);
    if (response.status != 200) return json();
    return outside_json(response.body);
}

json post(const std::string& url, const std::string& type, const std::string& body) {
    check_secure(url, "address");
    const HttpResponse response = http_send("POST", url, {"Content-Type: " + type, "Accept: application/json"}, body, 15, 256 * 1024);
    const json parsed = outside_json(response.body);
    if (response.status < 200 || response.status >= 300) {
        const std::string detail = parsed.is_object() ? parsed.value("error_description", parsed.value("error", "")) : "";
        throw Error(url + " answered HTTP " + std::to_string(response.status) + (detail.empty() ? "." : ": " + detail));
    }
    if (!parsed.is_object()) throw Error(url + " did not answer with JSON.");
    return parsed;
}

std::string form(const std::vector<std::pair<std::string, std::string>>& fields) {
    std::string out;
    for (const auto& [name, value] : fields) {
        if (value.empty()) continue;
        out += (out.empty() ? "" : "&") + encode(name) + "=" + encode(value);
    }
    return out;
}

long long now_seconds() { return std::chrono::duration_cast<std::chrono::seconds>(std::chrono::system_clock::now().time_since_epoch()).count(); }

Token from_reply(const json& reply, Token token) {
    if (!reply.contains("access_token") || !reply["access_token"].is_string()) throw Error("The sign-in gave no access token.");
    token.access_token = reply["access_token"].get<std::string>();
    if (reply.contains("refresh_token") && reply["refresh_token"].is_string()) token.refresh_token = reply["refresh_token"].get<std::string>();
    token.expires_at = reply.contains("expires_in") && reply["expires_in"].is_number() ? now_seconds() + reply["expires_in"].get<long long>() : 0;
    return token;
}

/// A one-shot loopback listener for the redirect.
struct Redirect {
    int listener = -1, port = 0;
    Redirect() {
        listener = ::socket(AF_INET, SOCK_STREAM | SOCK_CLOEXEC, 0);
        if (listener < 0) throw Error("Mason could not listen for the sign-in.");
        sockaddr_in address{};
        address.sin_family = AF_INET;
        address.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
        if (::bind(listener, reinterpret_cast<sockaddr*>(&address), sizeof address) != 0 || ::listen(listener, 4) != 0) {
            ::close(listener);
            throw Error("Mason could not listen for the sign-in.");
        }
        socklen_t length = sizeof address;
        ::getsockname(listener, reinterpret_cast<sockaddr*>(&address), &length);
        port = ntohs(address.sin_port);
    }
    ~Redirect() {
        if (listener >= 0) ::close(listener);
    }
    std::string uri() const { return "http://127.0.0.1:" + std::to_string(port) + "/callback"; }
    /// The query of the first request to /callback.
    std::map<std::string, std::string> wait(double seconds, const CancelToken& cancel) {
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(static_cast<long long>(seconds * 1000));
        while (std::chrono::steady_clock::now() < deadline) {
            check_cancel(cancel);
            pollfd ready{listener, POLLIN, 0};
            if (::poll(&ready, 1, 100) <= 0) continue;
            const int client = ::accept4(listener, nullptr, nullptr, SOCK_CLOEXEC);
            if (client < 0) continue;
            std::string request;
            char buffer[4096];
            const auto until = std::chrono::steady_clock::now() + std::chrono::seconds(5);
            while (request.find("\r\n\r\n") == std::string::npos && request.size() < 16384 && std::chrono::steady_clock::now() < until) {
                pollfd readable{client, POLLIN, 0};
                if (::poll(&readable, 1, 100) <= 0) continue;
                const ssize_t count = ::recv(client, buffer, sizeof buffer, 0);
                if (count <= 0) break;
                request.append(buffer, static_cast<size_t>(count));
            }
            const std::string line = request.substr(0, request.find("\r\n"));
            const std::vector<std::string> words = split(line, ' ', false);
            const std::string target = words.size() > 1 ? words[1] : "";
            const bool ours = starts_with(target, "/callback");
            const std::string page = ours ? "<html><body><p>Signed in. You can close this tab and go back to Mason.</p></body></html>" : "Not found";
            const std::string reply = std::string("HTTP/1.1 ") + (ours ? "200 OK" : "404 Not Found") + "\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: " + std::to_string(page.size()) + "\r\nConnection: close\r\n\r\n" + page;
            ::send(client, reply.data(), reply.size(), MSG_NOSIGNAL);
            ::close(client);
            if (!ours) continue;
            std::map<std::string, std::string> query;
            const size_t mark = target.find('?');
            if (mark != std::string::npos) {
                for (const std::string& pair : split(target.substr(mark + 1), '&', false)) {
                    const size_t equals = pair.find('=');
                    query[decode(pair.substr(0, equals))] = equals == std::string::npos ? "" : decode(pair.substr(equals + 1));
                }
            }
            return query;
        }
        throw Error("The sign-in was not finished in the browser in time.");
    }
};

}  // namespace

fs::path token_file(const fs::path& home, const std::string& endpoint) {
    uint64_t hash = 1469598103934665603ULL;
    for (unsigned char c : endpoint) {
        hash ^= c;
        hash *= 1099511628211ULL;
    }
    char name[32];
    std::snprintf(name, sizeof name, "%016llx.json", static_cast<unsigned long long>(hash));
    return home / "mcp-tokens" / name;
}

std::optional<Token> load(const fs::path& home, const std::string& endpoint) {
    std::error_code failure;
    const fs::path file = token_file(home, endpoint);
    if (!fs::is_regular_file(file, failure)) return std::nullopt;
    const json saved = json::parse(read_file(file), nullptr, false);
    if (!saved.is_object() || saved.value("endpoint", "") != endpoint) return std::nullopt;
    Token token{saved.value("accessToken", ""), saved.value("refreshToken", ""), saved.value("tokenEndpoint", ""), saved.value("clientId", ""), saved.value("resource", "")};
    token.expires_at = saved.value("expiresAt", 0LL);
    if (token.access_token.empty()) return std::nullopt;
    return token;
}

void save(const fs::path& home, const std::string& endpoint, const Token& token) {
    const fs::path file = token_file(home, endpoint);
    fs::create_directories(file.parent_path());
    ::chmod(file.parent_path().c_str(), 0700);
    const std::string text = json{{"endpoint", endpoint}, {"accessToken", token.access_token}, {"refreshToken", token.refresh_token}, {"tokenEndpoint", token.token_endpoint},
                                  {"clientId", token.client_id}, {"resource", token.resource}, {"expiresAt", token.expires_at}}.dump(1);
    // Written 0600 from the start: the token is never readable by others, not even for a moment.
    const fs::path temporary = file.string() + ".tmp";
    std::error_code ignored;
    fs::remove(temporary, ignored);
    const int fd = ::open(temporary.c_str(), O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC, 0600);
    if (fd < 0) throw Error("The sign-in could not be saved.");
    const ssize_t written = ::write(fd, text.data(), text.size());
    ::close(fd);
    if (written != static_cast<ssize_t>(text.size())) throw Error("The sign-in could not be saved.");
    fs::rename(temporary, file);
}

void forget(const fs::path& home, const std::string& endpoint) {
    std::error_code ignored;
    fs::remove(token_file(home, endpoint), ignored);
}

std::optional<std::string> access_token(const fs::path& home, const std::string& endpoint) {
    std::optional<Token> token = load(home, endpoint);
    if (!token) return std::nullopt;
    if (token->expires_at == 0 || token->expires_at > now_seconds() + 30) return token->access_token;
    if (token->refresh_token.empty() || token->token_endpoint.empty()) return std::nullopt;
    try {
        const json reply = post(token->token_endpoint, "application/x-www-form-urlencoded",
                                form({{"grant_type", "refresh_token"}, {"refresh_token", token->refresh_token}, {"client_id", token->client_id}, {"resource", token->resource}}));
        Token fresh = from_reply(reply, *token);
        save(home, endpoint, fresh);
        return fresh.access_token;
    } catch (const std::exception&) {
        return std::nullopt;
    }
}

void set_opener(std::function<void(const std::string&)> open) {
    std::lock_guard<std::mutex> guard(opener_lock());
    opener() = std::move(open);
}

std::string make_verifier() { return random_text(64); }

std::string challenge_of(const std::string& verifier) {
    const std::string hex = sha256_hex(verifier);
    std::string bytes;
    for (size_t i = 0; i + 1 < hex.size(); i += 2) bytes += static_cast<char>(std::stoi(hex.substr(i, 2), nullptr, 16));
    return base64url(bytes);
}

Token sign_in(const fs::path& home, const std::string& endpoint, const std::string& www_authenticate, double seconds, const CancelToken& cancel) {
    // 1. The protected resource's metadata: from the 401's resource_metadata, else the well-known addresses.
    std::vector<std::string> places;
    static const rx::regex named(R"re(resource_metadata\s*=\s*"([^"]+)")re");
    rx::smatch match;
    if (rx::regex_search(www_authenticate, match, named)) places.push_back(match[1].str());
    const std::string origin = origin_of(endpoint), path = path_of(endpoint);
    if (!path.empty()) places.push_back(origin + "/.well-known/oauth-protected-resource" + path);
    places.push_back(origin + "/.well-known/oauth-protected-resource");
    json resource;
    for (const std::string& place : places) {
        resource = get_json(place);
        if (resource.is_object()) break;
    }
    std::string issuer = origin;
    if (resource.is_object() && resource.contains("authorization_servers") && resource["authorization_servers"].is_array() && !resource["authorization_servers"].empty() &&
        resource["authorization_servers"][0].is_string()) {
        issuer = resource["authorization_servers"][0].get<std::string>();
    }
    const std::string resource_id = resource.is_object() && resource.contains("resource") && resource["resource"].is_string() ? resource["resource"].get<std::string>() : endpoint;
    // 2. The authorization server's metadata.
    while (!issuer.empty() && issuer.back() == '/') issuer.pop_back();
    const std::string issuer_origin = origin_of(issuer), issuer_path = path_of(issuer);
    json metadata;
    for (const std::string& place : {issuer_origin + "/.well-known/oauth-authorization-server" + issuer_path, issuer_origin + "/.well-known/openid-configuration" + issuer_path, issuer + "/.well-known/openid-configuration"}) {
        metadata = get_json(place);
        if (metadata.is_object() && metadata.contains("authorization_endpoint")) break;
    }
    if (!metadata.is_object() || !metadata.contains("authorization_endpoint") || !metadata.contains("token_endpoint")) throw Error(endpoint + " asks for a sign-in, but its authorization server does not say how.");
    const std::string authorize = metadata["authorization_endpoint"].get<std::string>(), token_endpoint = metadata["token_endpoint"].get<std::string>();
    check_secure(authorize, "sign-in page");
    check_secure(token_endpoint, "token address");
    if (metadata.contains("code_challenge_methods_supported") && metadata["code_challenge_methods_supported"].is_array()) {
        const json& methods = metadata["code_challenge_methods_supported"];
        if (std::find(methods.begin(), methods.end(), "S256") == methods.end()) throw Error("The authorization server does not offer PKCE (S256), so Mason will not sign in through it.");
    }
    Redirect redirect;
    // 3. The client: the one registered before for this server, else a new registration when the server offers it.
    std::string client_id;
    if (const std::optional<Token> before = load(home, endpoint); before && !before->client_id.empty()) client_id = before->client_id;
    if (client_id.empty() && metadata.contains("registration_endpoint") && metadata["registration_endpoint"].is_string()) {
        const json registered = post(metadata["registration_endpoint"].get<std::string>(), "application/json",
                                     json{{"client_name", "Mason Agent"}, {"redirect_uris", {redirect.uri()}}, {"grant_types", {"authorization_code", "refresh_token"}},
                                          {"response_types", {"code"}}, {"token_endpoint_auth_method", "none"}}.dump());
        client_id = registered.value("client_id", "");
    }
    if (client_id.empty()) throw Error(endpoint + " asks for a sign-in, and its authorization server offers no client registration.");
    // 4. The browser, with PKCE and a state the redirect must bring back.
    const std::string verifier = make_verifier(), state = random_text(32);
    std::string scope;
    if (resource.is_object() && resource.contains("scopes_supported") && resource["scopes_supported"].is_array()) {
        for (const json& item : resource["scopes_supported"]) {
            if (item.is_string()) scope += (scope.empty() ? "" : " ") + item.get<std::string>();
        }
    }
    const std::string address = authorize + (authorize.find('?') == std::string::npos ? "?" : "&") +
                                form({{"response_type", "code"}, {"client_id", client_id}, {"redirect_uri", redirect.uri()}, {"code_challenge", challenge_of(verifier)},
                                      {"code_challenge_method", "S256"}, {"state", state}, {"scope", scope}, {"resource", resource_id}});
    {
        std::function<void(const std::string&)> open;
        {
            std::lock_guard<std::mutex> guard(opener_lock());
            open = opener();
        }
        std::thread([open, address] { open(address); }).detach();
    }
    const std::map<std::string, std::string> answer = redirect.wait(seconds, cancel);
    if (answer.count("error")) throw Error("The sign-in was refused: " + answer.at("error") + (answer.count("error_description") ? " (" + answer.at("error_description") + ")" : ""));
    if (!answer.count("state") || answer.at("state") != state) throw Error("The sign-in came back with the wrong state, so it was not used.");
    if (!answer.count("code") || answer.at("code").empty()) throw Error("The sign-in came back without a code.");
    // 5. The code for a token.
    const json reply = post(token_endpoint, "application/x-www-form-urlencoded",
                            form({{"grant_type", "authorization_code"}, {"code", answer.at("code")}, {"redirect_uri", redirect.uri()}, {"client_id", client_id}, {"code_verifier", verifier}, {"resource", resource_id}}));
    Token token;
    token.token_endpoint = token_endpoint;
    token.client_id = client_id;
    token.resource = resource_id;
    token = from_reply(reply, token);
    save(home, endpoint, token);
    return token;
}

}  // namespace mason::mcp::oauth
