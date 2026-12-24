# Search providers

Status: approved 2026-12-10 (mockup boards A–C). Same on Windows, macOS, Linux and `mason`.

`web_search` has only ever asked DuckDuckGo's HTML page, which now refuses most automated searches
(small-model-harness.md §5). People who run their own models expect to choose where searches go: Open WebUI, LibreChat,
Jan, LM Studio plugins, HF chat-ui and smolagents all let you pick a provider, and SearXNG, Brave and Tavily are the
common choices there. Mason gets one computer-wide choice, used by Coding, Chat and `mason`.

## 1. Providers

| Provider | Needs | Notes shown to the user |
| --- | --- | --- |
| DuckDuckGo (default) | nothing | Free, no key. Often refuses automated searches. |
| SearXNG | the address of your server | Free and private: your own metasearch server. Its JSON output must be switched on. |
| Brave Search | an API key | Brave's own index. Free monthly credit, then paid per search. |
| Tavily | an API key | Made for AI agents. 1,000 searches a month free, no card. |

Allowance wording checked 2026-12-10 against brave.com/search/api and tavily.com/pricing; Brave's page gives no fixed search count, so its line names none.

Every provider answers in the same shape the model already gets: up to 8 numbered results with title, address and
snippet, marked as untrusted data, fitted to the window (small-model-harness.md §2).

| Provider | Request | Results |
| --- | --- | --- |
| SearXNG | `GET <address>/search?q=…&format=json` | `results[]`: `title`, `url`, `content` |
| Brave | `GET https://api.search.brave.com/res/v1/web/search?q=…&count=8`, header `X-Subscription-Token` | `web.results[]`: `title`, `url`, `description` |
| Tavily | `POST https://api.tavily.com/search` `{query, max_results: 8}`, `Authorization: Bearer` | `results[]`: `title`, `url`, `content` |

(Endpoints and fields are confirmed against each provider's docs when built; tests use stub servers, never real keys.)

## 2. Rules

- **One choice, never a silent fallback.** A query goes only to the provider the user chose. When it fails, the model
  and the user are told which provider failed and why, and where to change it (§4).
- **Choosing a provider allows its address.** Searches do not ask about the search host each time. Pages opened from
  the results still ask per site, as now. A project whose Internet is Off still has no web tools.
- **SearXNG may be local.** The exact address the user typed (scheme, host and port) may be `http://` and on this
  computer or the local network. Nothing else private becomes reachable, and redirects away from it are refused.
- **Keys stay private.** Windows: Windows data protection, as MCP sign-ins. macOS and Linux: a file only the user can
  read (0600), as MCP sign-ins (§6). Keys never appear in project files, the model's context, logs, exports or
  error text. The settings field shows only that a key is saved.
- **The tool description names no provider:** "Search the web. Returns up to 8 results with title, address and snippet.
  Read a result with web_fetch."

## 3. Settings › Web search

A section between "When Mason changes files" and "General":

- A one-line intro: "Where web_search sends searches, in Coding, Chat and mason."
- Four choices, one row each, with the provider's name and its line from §1.
- Under the chosen one: the address (SearXNG) or the key (Brave, Tavily), and **Test**.
- **Test** runs one search ("mason agent") and says either `Found 8 results in 0.6 s` or the plain problem from §4.
- Saving happens on change, like the rest of Settings. Choosing a provider, or entering its key or address, runs
  Test once on its own, so a broken setup shows straight away; the choice is saved even when the test fails.

Mockup: https://claude.ai/artifact/YUBLPF9yJ2F1hXEjvBp5zQ (A settings, B failures, C `mason`).

## 4. What failures say

The same words go to the model (as the tool result) and to the user (on the step row, with a "Search settings" link).

| Case | Words |
| --- | --- |
| DuckDuckGo check page | DuckDuckGo refused this automated search. Choose another search provider in Settings › Web search. Meanwhile, fetch a documentation address you know with web_fetch. |
| Key missing | Brave Search needs an API key. Add it in Settings › Web search. |
| Key rejected (401/403) | Brave Search rejected the API key. Check it in Settings › Web search. |
| Allowance used up (429, Tavily 432) | Tavily's search allowance is used up for now. Try again later or choose another provider in Settings › Web search. |
| SearXNG answers without JSON (403, or HTML) | Your SearXNG server isn't answering in JSON. Add `json` under `search: formats` in its settings.yml and restart it. |
| Cannot connect | Mason couldn't reach your SearXNG server at http://localhost:8888. |
| No results | No results. |

## 5. `mason`

```
/search                     Web search: Brave Search · key saved
/search use duckduckgo
/search use searxng http://localhost:8888
/search use brave           asks for the key without showing it
/search use tavily
/search test [query]        Found 8 results in 0.6 s
```

The choice is the same file the apps read, so a change in one shows in the others.

## 6. Shared contract (all platforms)

- **Choice:** `web-search.json` in Mason's data folder (the same folder as the update-check file), UTF-8:
  `{"provider":"duckduckgo"|"searxng"|"brave"|"tavily","searxng":"http://localhost:8888"}`. Missing file or
  unknown provider = DuckDuckGo. While the file can't be read no provider is asked, and Mason names the file
  (`review-fixes.md`, section 26). `searxng` is kept when another provider is chosen. Written atomically.
- **Keys:** never in `web-search.json`. Windows: `web-search-<provider>.key`, protected with Windows data protection
  (CurrentUser), as MCP sign-ins and model server keys. macOS and Linux: `web-search-keys.json`
  (`{"brave":"…","tavily":"…"}`) created with mode 0600, as MCP sign-ins. (Not the Keychain: the CLI, the app and tests
  share one store, and this matches how MCP tokens are kept.)
- **Read per search:** each web_search reads the choice and key afresh, so a change in Settings or `/search` applies to
  the next search of a run already going.
- **SearXNG address:** `http://` or `https://`, a host and optional port, optional path prefix (the request goes to
  `<address>/search`); no user name or password, no query. Its exact scheme, host and port may be loopback or private;
  redirects are not followed. Answers over 2 MB, or after 20 s, fail like web_fetch.
- **Brave and Tavily:** fixed hosts `api.search.brave.com` and `api.tavily.com`, HTTPS 443, through the same vetted
  public-address connection as web_fetch. Neither the search host nor the configured SearXNG address is put to the per-host
  ask. Snippets have HTML tags removed and entities decoded (Brave wraps matches in `<strong>`).
- **Test:** searches "mason agent" and reports `Found N results in X.X s` or the §4 words. Choosing a provider in
  Settings, or saving its key or address, runs it once.
- **Words** (exact, shared): provider names `DuckDuckGo`, `SearXNG`, `Brave Search`, `Tavily`; the §1 notes; the §4
  messages; the tool description in §2. Settings intro: "Where web_search sends searches, in Coding, Chat and mason.
  Pages opened from the results still ask per site." Footer: "Your search words go to the provider you choose. Mason
  never switches to another one on its own." Key links: https://brave.com/search/api/ ("Get a Brave Search key") and
  https://app.tavily.com/ ("Get a Tavily key").
- **Empty results:** "No results." (no longer "or DuckDuckGo changed its page").
- **Errors** other than §4 (5xx, a body that isn't the expected JSON): "<Provider> answered with an error (HTTP 503).
  Try again later or choose another provider in Settings › Web search." — never the raw body.

## 7. Docs

README: the "A browser and the web" feature line names the providers, and Privacy says search words go to the
provider you chose. The site does not mention web tools, so it is unchanged.
