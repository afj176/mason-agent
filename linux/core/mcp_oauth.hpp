// OAuth 2.1 with PKCE for MCP servers over HTTPS (docs/design/harness-parity.md §11), as the MCP authorization spec
// describes: the server's protected-resource metadata names its authorization server, whose metadata gives the
// endpoints; Mason registers itself when the server offers dynamic client registration, opens the browser, takes the
// code on a loopback redirect, and keeps the token (and refreshes it) in Mason's data folder, readable only by the user.
#pragma once
#include "util.hpp"

#include <map>

namespace mason::mcp::oauth {

struct Token {
    std::string access_token, refresh_token, token_endpoint, client_id, resource;
    long long expires_at = 0;  ///< seconds since the epoch; 0 when the server did not say
};

/// Where a server's token is kept: <home>/mcp-tokens/<hash>.json (0600).
fs::path token_file(const fs::path& home, const std::string& endpoint);
std::optional<Token> load(const fs::path& home, const std::string& endpoint);
void save(const fs::path& home, const std::string& endpoint, const Token& token);
void forget(const fs::path& home, const std::string& endpoint);

/// A usable access token for the server: the stored one, refreshed first when it has expired. Nothing when there is
/// none (or the refresh failed).
std::optional<std::string> access_token(const fs::path& home, const std::string& endpoint);

/// How the browser is opened; tests replace it. The default runs xdg-open.
void set_opener(std::function<void(const std::string& url)> opener);

/// The whole sign-in: discovery from `www_authenticate` (the 401's header, may be empty) or the well-known addresses,
/// client registration when offered, the browser, the loopback redirect, the code exchange. Saves and returns the
/// token. Throws Error saying what went wrong. Waits at most `seconds` for the browser.
Token sign_in(const fs::path& home, const std::string& endpoint, const std::string& www_authenticate, double seconds = 300, const CancelToken& cancel = nullptr);

/// PKCE pieces, exposed for tests: a random verifier and its S256 challenge.
std::string make_verifier();
std::string challenge_of(const std::string& verifier);

}  // namespace mason::mcp::oauth
