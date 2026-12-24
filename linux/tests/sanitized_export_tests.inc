// A sanitized export keeps its promise (docs/design/review-fixes.md §12): shared/tests/sanitized-export.json says what must
// be gone and what must stay, the same on every platform.
#include "sanitized.hpp"
#include "secrets.hpp"

static const std::string kSecretValue = "q7Rt2Vx9Lm4Zp8Kd1Wn6";
/// Put together here so that nobody's scanner takes it for a real one.
static const std::string kWebToken = std::string("eyJhbGciOiJIUzI1NiJ9") + "." + "eyJzdWIiOiIxMjM0NTY3ODkwIn0" + "." + "dozjgNryP4J3jVmNHl0w5N_XgL0n3I9PlFUP0THsR8U";

static std::string repeated(const std::string& text, size_t times) {
    std::string made;
    made.reserve(text.size() * times);
    for (size_t i = 0; i < times; i++) made += text;
    return made;
}

static void test_sanitized_texts() {
    const auto holds = [](const std::string& text, const std::string& part) { return text.find(part) != std::string::npos; };
    const json shared = json::parse(read_file(fs::path(MASON_SHARED_SOURCE) / "tests" / "sanitized-export.json"));
    CHECK(shared["cases"].size() >= 20);
    for (const json& item : shared["cases"]) {
        const std::string text = item["text"];
        // As it is, as a message, and as what a command printed.
        Session session;
        session.workspace = "/home/ana/projects/shop";
        session.messages = {{"user", text, {}, ""}, {"tool", "exit 0\n" + text, {}, "1"}};
        const std::string file = transfer::export_session(session, true);
        const Session made = session_from_json(json::parse(file)["session"]);
        for (const std::string& shown : {secrets::hide(text), made.messages[0].content, made.messages[1].content}) {
            for (const json& secret : item["hides"]) { CHECK(!holds(shown, secret)); if (holds(shown, secret)) std::cerr << "    " << text << " -> " << shown << "\n"; }
            for (const json& kept : item["keeps"]) { CHECK(holds(shown, kept)); if (!holds(shown, kept)) std::cerr << "    " << text << " -> " << shown << "\n"; }
        }
        for (const json& secret : item["hides"]) CHECK(!holds(file, secret));
    }

    const std::string H = secrets::kHidden, V = kSecretValue;
    const auto hidden = [](const std::string& text, const std::string& expected) {
        const std::string made = secrets::hide(text);
        CHECK(made == expected);
        if (made != expected) std::cerr << "    " << text << "\n -> " << made << "\n";
    };
    const auto kept = [&](const std::string& text) { hidden(text, text); };
    for (const auto& [group, items] : shared["exact"].items())
        for (const json& item : items) hidden(item.front(), item.back());
    hidden(R"({"password":"ends in a backslash\\","user":"ana"})", R"({"password":")" + H + R"(","user":"ana"})");
    hidden(R"({"password":"has a \" in it","user":"ana"})", R"({"password":")" + H + R"(","user":"ana"})");
    hidden(R"({"token": 12345678, "next": 1})", R"({"token": ")" + H + R"(", "next": 1})");
    hidden("db.password=q7R x9L\nport=5432", "db.password=" + H + " x9L\nport=5432");
    hidden("password: correct horse battery\nuser: ana", "password: " + H + "\nuser: ana");
    hidden("  - password = correct horse battery  \n", "  - password = " + H + "  \n");
    kept("DB_PASSWORD=\nDB_HOST=localhost");
    hidden("Server=localhost;User Id=ana;Password=" + V + ";Database=shop", "Server=localhost;User Id=ana;Password=" + H + ";Database=shop");
    hidden("https://api.example.com/v1?api_key=" + V + "&page=2", "https://api.example.com/v1?api_key=" + H + "&page=2");
    hidden("curl -H 'Authorization: Basic YW5hOnNlY3JldA==' -H \"X-Auth-Token: " + V + "\" https://example.com/v1", "curl -H 'Authorization: " + H + "' -H \"X-Auth-Token: " + H + "\" https://example.com/v1");
    hidden("curl -H 'Cookie: session=" + V + "; theme=dark' https://example.com", "curl -H 'Cookie: " + H + "' https://example.com");
    hidden("curl -u ana:hunter2 https://example.com", "curl -u ana:" + H + " https://example.com");
    hidden("> Authorization: Bearer " + V + "\n> Host: example.com", "> Authorization: " + H + "\n> Host: example.com");
    hidden("headers.set(\"x-api-key\", \"" + V + "\");", "headers.set(\"x-api-key\", \"" + H + "\");");
    hidden("os.environ[\"API_KEY\"] = '" + V + "'", "os.environ[\"API_KEY\"] = '" + H + "'");
    hidden("deploy --token " + V + " --region eu", "deploy --token " + H + " --region eu");
    hidden("[\"--password\", \"" + V + "\", \"--user\", \"ana\"]", "[\"--password\", \"" + H + "\", \"--user\", \"ana\"]");
    hidden("<password>" + V + "</password>", "<password>" + H + "</password>");
    hidden("token = b'" + V + "'", "token = b'" + H + "'");
    hidden("fetch(u, {headers: {A: `Bearer " + V + "`}})", "fetch(u, {headers: {A: `Bearer " + H + "`}})");
    hidden("STRIPE_KEY=rk_live_" + V, "STRIPE_KEY=" + H);
    hidden("sk-abcdefghijklmnopqrstu and hf_abcdefghijklmnopqrstuv", H + " and " + H);
    hidden("-----BEGIN RSA PRIVATE KEY-----\nMIIEow+/=\nabc\n-----END RSA PRIVATE KEY-----\nnext", "-----BEGIN RSA PRIVATE KEY-----" + H + "-----END RSA PRIVATE KEY-----\nnext");
    hidden("key: \"-----BEGIN PRIVATE KEY-----\\nMIIEow\\nab", "key: \"-----BEGIN PRIVATE KEY-----" + H);
    hidden("mysql://root:pa$s@db:3306/shop https://example.com:8443/a@b", "mysql://root:" + H + "@db:3306/shop https://example.com:8443/a@b");
    // Only spaces between the name and the value.
    hidden("setx API_TOKEN \"" + V + "\" /M", "setx API_TOKEN \"" + H + "\" /M");
    hidden("aws configure set aws_secret_access_key wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY --profile ana", "aws configure set aws_secret_access_key " + H + " --profile ana");
    hidden("setx DB_PASS hunter2-Zebra91&& run", "setx DB_PASS " + H + "&& run");
    hidden("the token 3f786850e387550fdab836ed7e6dc881de23001b.", "the token " + H + ".");
    // A web token and a Google key inside other text; the parts keep no secret from their neighbours.
    hidden("?jwt=" + kWebToken + "&page=2", "?jwt=" + H + "&page=2");
    hidden(std::string("[AI") + "zaSyA1234567890abcdefghijklmnopqrstuv]", "[" + H + "]");
    // YAML blocks: with a tag, a comment and marks of their own, as a diff shows them, at the end, and inside JSON.
    hidden("a:\n  secret: !!binary |2-  # the old one\n      one two\n\n     three\n  next: 1", "a:\n  secret: !!binary |2-  # the old one\n      " + H + "\n  next: 1");
    hidden("   password: >\n-    old one\n+    new one\n   user: ana", "   password: >\n-    " + H + "\n   user: ana");
    hidden("password: |\r\n  one\r\n  two\r\nuser: ana\r\n", "password: |\r\n  " + H + "\r\nuser: ana\r\n");
    hidden("password: |\n  one\n  two", "password: |\n  " + H);
    hidden(R"({"log":"password: |\n  one \"two\"\n  three","user":"ana"})", R"({"log":"password: |\n  )" + H + R"(","user":"ana"})");
    hidden(R"({"log":"{\"yaml\":\"  token: |\\n    one\\n  name: ana\"}"})", R"({"log":"{\"yaml\":\"  token: |\\n    )" + H + R"(\\n  name: ana\"}"})");
    hidden("key: |\n  " + V + "\nname: ana", "key: |\n  " + H + "\nname: ana");
    hidden("password = \"\"\"\none \"two\"\nthree\"\"\"\nuser = \"ana\"", "password = \"\"\"" + H + "\"\"\"\nuser = \"ana\"");
    // JSON inside JSON inside JSON stays whole.
    const std::string inner = "{\"password\": \"" + V + "\", \"user\": \"ana\"}", expected = "{\"password\": \"" + H + "\", \"user\": \"ana\"}";
    CHECK(json::parse(secrets::hide(json{{"log", inner}}.dump()))["log"] == expected);
    CHECK(json::parse(json::parse(secrets::hide(json{{"log", json{{"log", inner}}.dump()}}.dump()))["log"].get<std::string>())["log"] == expected);

    kept("key: |\n  some words of a text\nname: ana");
    kept("password: |\nuser: ana");
    kept("secret: |\n\n");
    kept("The token count was 512 and the password policy changed in May2026.");
    kept("the secret src/Auth/Login2 folder");
    kept("eyJhbGciOiJIUzI1NiJ9 alone, eyJhbGciOiJIUzI1NiJ9.txt and AIzaShort");
    kept("git clone ssh://git@github.com/ana/shop.git");
    kept("task-management-application-overview.md and risk-assessment-for-the-project");
    kept("PWD=/home/ana/shop");
    kept("12 tests pass: 12, fail: 0");
    kept("Password::from(value) and secret://vault");
    kept(R"({"password": null, "required": ["username", "password", "email"]})");
    kept(R"({"token": {"type": "string"}, "key": "Section2-Heading-Main", "author": "Ana"})");
    kept("docker run -u 1000:1000 image");
    kept("-----BEGIN CERTIFICATE-----\nMIIB\n-----END CERTIFICATE-----");
    kept("Use --token to sign in. It is a token.");
}

static void test_sanitized_copy() {
    const auto holds = [](const std::string& text, const std::string& part) { return text.find(part) != std::string::npos; };
    const std::string root = "/home/ana/Müller shop", secret_line = "    return cart.total * 1.19  # the whole file";
    std::string file, numbered = "Edited src/cart.py.\n";
    for (int i = 1; i <= 40; i++) {
        const std::string line = i == 20 ? secret_line : "line " + std::to_string(i);
        file += line + "\n";
        numbered += std::to_string(i) + "\t" + line + "\n";
    }
    numbered += "Types: no problems.";
    const std::string patch = "*** Begin Patch\n*** Update File: src/cart.py\n@@\n-old\n+" + secret_line + "\n*** End Patch";
    Session session;
    session.workspace = root;
    session.title = "Fix " + root;
    ChatMessage request{"user", "Fix @src/cart.py in " + root + "\n\n" + file_mentions::kReferencedHeader + "\n\n--- src/cart.py ---\n" + file + "\n\n--- src/note.txt ---\n--- " + secret_line + "\n", {}, ""};
    request.images = {"data:image/png;base64,AAAA"};
    const ChatMessage working{"assistant", "Working on it.", {
        {"1", "write_file", json{{"path", "src/cart.py"}, {"content", file}}.dump()},
        {"2", "edit_file", json{{"path", "src/cart.py"}, {"edits", {{{"old_text", "a\nb"}, {"new_text", secret_line}}}}}.dump()},
        {"3", "apply_patch", json{{"input", patch}}.dump()},
        {"4", "write_file", "{\"path\":\"src/cart.py\",\"content\":\"" + secret_line},
        {"5", "run_command", json{{"command", "curl -H \"x-api-key: " + kSecretValue + "\" https://example.com"}, {"directory", root}}.dump()},
        {"7", "set_variables", json::parse(R"({"variables":[{"name":"DB_PASS2","value":"hunter2"},{"value":"hunter2","key":"API_KEY"},{"key":"auth","secret_value":"hunter2"},{"name":"HOST","value":"web01"}],"tokens":[")" + kSecretValue + R"("],"key":")" + kSecretValue + R"("})").dump()}}, ""};
    session.messages = {{"system", "Rules for " + root, {}, ""}, request, working, {"tool", numbered, {}, "1"},
                        {"assistant", "I will write it.\n<tool_call>\n{\"name\": \"write_file\", \"arguments\": {\"path\": \"a\", \"content\": \"" + secret_line + "\"}}\n</tool_call>", {{"6", "write_file", "{}"}}, ""}};
    session.archived = {working};
    Activity wrote;
    wrote.tool = "write_file"; wrote.subject = "src/cart.py"; wrote.state = "completed"; wrote.result = numbered; wrote.image = "data:image/png;base64,AAAA";
    helpers::Card card;
    card.task = "Fix the cart in " + root;
    card.report = helpers::Report{};
    card.report->summary = "token=" + kSecretValue;
    wrote.helper = card.to_text();
    session.activities = {wrote};
    Turn turn;
    turn.request = "Fix it";
    turn.steering = {"the password is password=" + kSecretValue};
    turn.changes = {{"src/cart.py", file, file + "more\n"}, {"gone.py", file, "", "", "", true}};
    turn.design = {{"page.html", file, file + "mine\n"}};
    turn.notes = {{"text", "```json\n{\"name\": \"write_file\", \"content\": \"" + secret_line + "\"}\n```", 0, 0, ""}, {"thinking", "The token is token=" + kSecretValue, 0, 2, ""}};
    session.turns = {turn};
    ReviewComment comment;
    comment.path = "src/cart.py"; comment.quote = secret_line; comment.note = "why";
    session.comments = {comment};
    session.pending_note = secret_line;
    session.pending_input = {{new_id(), secret_line, false}};

    const std::string text = transfer::export_session(session, true);
    CHECK(!holds(text, "cart.total"));  // none of a file's text is left: arguments, results, references, changes and calls written as text
    CHECK(!holds(text, kSecretValue) && !holds(text, "AAAA"));
    CHECK(!holds(text, "Müller") && !holds(text, "Rules for"));
    const Session made = session_from_json(json::parse(text)["session"]);
    const std::vector<FileChange>& changes = made.turns.at(0).changes;
    CHECK(changes.size() == 2 && changes[0].path == "src/cart.py" && changes[0].before == "[40 lines left out]" && changes[0].after == "[41 lines left out]" && changes[1].after_missing);
    const std::vector<FileChange>& design = made.turns.at(0).design;
    CHECK(design.size() == 1 && design[0].path == "page.html" && design[0].before == "[40 lines left out]" && design[0].after == "[41 lines left out]");
    const std::vector<ToolCall>& calls = made.messages.at(2).tool_calls;
    CHECK(calls.at(0).arguments == R"({"content":"[40 lines left out]","path":"src/cart.py"})");
    CHECK(calls.at(1).arguments == R"({"edits":[{"new_text":"[1 line left out]","old_text":"[2 lines left out]"}],"path":"src/cart.py"})");
    CHECK(holds(calls.at(2).arguments, R"(*** Update File: src/cart.py\n[3 lines left out]\n*** End Patch)"));
    CHECK(calls.at(3).arguments == R"({"content":"[1 line left out]"})");
    CHECK(holds(calls.at(4).arguments, R"("directory":"<workspace>")") && holds(calls.at(4).arguments, "https://example.com"));
    // The value whose name another field says, and the keys in a list.
    CHECK(calls.at(5).arguments == R"({"key":"<redacted>","tokens":["<redacted>"],"variables":[{"name":"DB_PASS2","value":"<redacted>"},{"key":"API_KEY","value":"<redacted>"},{"key":"auth","secret_value":"<redacted>"},{"name":"HOST","value":"web01"}]})");
    CHECK(made.messages[3].content == "Edited src/cart.py.\n[40 lines left out]\nTypes: no problems." && made.activities.at(0).result == made.messages[3].content);
    CHECK(starts_with(made.messages[1].content, std::string("Fix @src/cart.py in <workspace>\n\n") + file_mentions::kReferencedHeader + "\n\n--- src/cart.py ---\n[40 lines left out]\n"));
    CHECK(ends_with(made.messages[1].content, sanitized::kPictureLeftOut));
    CHECK(made.messages[2].content == "Working on it." && made.messages[4].content == "I will write it.\n[3 lines left out]");
    CHECK(made.messages.size() == session.messages.size() && made.archived.size() == 1 && made.comments.empty());
    CHECK(holds(made.activities[0].helper, "Fix the cart in <workspace>") && holds(made.activities[0].helper, secrets::kHidden));
    CHECK(holds(transfer::export_session(session, false), "cart.total"));  // an export that is not sanitized holds the whole conversation

    // The project's folder, in every spelling.
    session.project = "/home/ana/shop";
    for (const std::string& spelled : {"/home/ana/Müller shop/src", "\\/home\\/ana\\/Müller shop\\/src", "\\\\/home\\\\/ana\\\\/Müller shop\\\\/src", "/home/ana/M\\u00fcller shop/src", "/home/ana/shop/src"}) {
        session.title = spelled;
        CHECK(replace_all(sanitized::copy(session).title, "\\", "") == "<workspace>/src");
    }
    session.title = "/home/ana/other and //home/ and /";
    CHECK(sanitized::copy(session).title == session.title);
}

/// The time grows with the length alone, also for the texts that are hardest to search.
static void test_sanitized_speed() {
    std::string noise;
    for (int i = 0; noise.size() < 400000; i++) noise += i % 3 == 0 ? "PATH=/usr/bin key: value " : i % 3 == 1 ? "{\"password\": \"" + kSecretValue + "\", \"n\": 1}\n" : "-----BEGIN PRIVATE KEY-----\n";
    std::string nested;
    for (size_t n = 0; n < 1500; n++) nested += std::string(n, ' ') + "key: |\n";
    std::vector<std::string> hard = {noise, nested, repeated("eyJ-", 100000), repeated("eyJa.", 80000), repeated("password: |\n\n", 30000), repeated("password: | #", 30000),
                                           "password: |\\n  " + std::string(400000, '\\'), repeated("password = \"\"\"", 25000), repeated("token Ab3", 40000),
                                           "password=\"" + std::string(400000, '\\'), repeated("token=\"\\\"", 50000), std::string(400000, 'a') + "=", repeated("://a:", 80000),
                                           repeated("password=a;", 40000), std::string(400000, '/'), repeated("/home/ana/projects/", 20000), repeated("key=pwd=/", 50000)};
    // Names that wait for a value further on: in another field, in a list, below, in an element, after an option.
    for (const std::string part : {"name: token value: ", "value: a ", "tokens: [\"a\", ", "tokens:\n- a\n", "`tokens:[a`,", "token:\n - ", "<a:password x>", "<a name=token ", "token || ", "**token:** ", "| token ", "mysql -p ", "curl -u'a ", "password=-----BEGIN PRIVATE KEY-----"})
        hard.push_back(repeated(part, 400000 / part.size()));
    Session session;
    session.workspace = "/home/ana/projects/shop";
    for (size_t size = 0, i = 0; size < 20000000; i++) {
        session.messages.push_back({"tool", hard[i % hard.size()], {}, "1"});
        size += hard[i % hard.size()].size();
    }
    const auto started = std::chrono::steady_clock::now();
    const std::string text = transfer::export_session(session, true);
    const double seconds = std::chrono::duration<double>(std::chrono::steady_clock::now() - started).count();
    std::cout << "  (sanitized 20 MB in " << seconds << " s)\n";
    CHECK(text.find(kSecretValue) == std::string::npos && seconds < 20);
}
