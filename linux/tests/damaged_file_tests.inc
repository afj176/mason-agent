// One damaged session or chat file is left out and named, and every other one shows (docs/design/review-fixes.md §25).

static void test_damaged_session() {
    Sandbox box;
    const std::string project = Workspace(box.project.string()).root(), half = "{\"id\": \"half a ses";
    std::string first, second, third;
    {
        SessionStore store(box.home);
        first = with_request(store, project, "The cart", "Add the total").id;
        second = with_request(store, project, "A post", "Write it").id;
        third = with_request(store, project, "The total", "Round it").id;
        CHECK(store.unreadable().empty() && store.unreadable_words().empty());
        store.leave();
    }
    const auto file = [&](const std::string& id) { return box.home / "sessions" / (id + ".json"); };
    const auto titles = [](const std::vector<Session>& sessions) {
        std::set<std::string> all;
        for (const Session& item : sessions) all.insert(item.title);
        return all;
    };
    // Damaged since it was last listed: known when Mason starts.
    write_file_atomic(file(first), half);
    {
        SessionStore store(box.home);
        CHECK(titles(store.listing()) == (std::set<std::string>{"A post", "The total"}) && titles(store.sessions()) == titles(store.listing()));
        CHECK(store.unreadable() == std::vector<std::string>{first + ".json"} && store.unreadable_words() == "1 session could not be read: " + first + ".json");
        Session again = *store.load(second);
        again.title = "A longer post";
        store.save(again);
        CHECK(store.create(project).workspace == project && read_file(file(first)) == half);
    }
    // Damaged without a change the list could see: it is known once the session is opened.
    SessionStore::flush();
    std::string whole = read_file(file(third));
    const std::string good = whole;
    const auto time = fs::last_write_time(file(third));
    whole.replace(whole.size() / 2, 40, std::string(40, '\x01'));
    {
        std::ofstream(file(third), std::ios::binary | std::ios::trunc) << whole;
        fs::last_write_time(file(third), time);
        SessionStore store(box.home);
        const std::string both = first < third ? first + ".json, " + third + ".json" : third + ".json, " + first + ".json";
        CHECK(titles(store.listing()).count("The total") == 1);
        CHECK(!store.open(third) && store.unreadable_words() == "2 sessions could not be read: " + both && !titles(store.listing()).count("The total"));
        CHECK(!store.has(third));  // nobody is kept from putting it right
        CHECK(!store.load(third) && titles(store.sessions()).count("A longer post") == 1 && read_file(file(third)) == whole);
        std::vector<std::string> skipped;
        const std::optional<Session> newest = store.open_newest(project, true, skipped);
        CHECK(newest && newest->title == "A longer post" && skipped.empty());
        store.leave();
    }
    // Put right again, it is back.
    write_file_atomic(file(third), good);
    SessionStore store(box.home);
    CHECK(titles(store.listing()).count("The total") == 1 && store.unreadable() == std::vector<std::string>{first + ".json"} && read_file(file(first)) == half);
}

static void test_damaged_chat() {
    using Names = std::set<std::string>;
    Sandbox box;
    const auto file = [&](const std::string& name) { return box.home / "chats" / name; };
    const auto titles = [](const ChatStore& store) {
        Names all;
        for (const ChatConversation& item : store.all()) all.insert(item.title);
        return all;
    };
    ChatStore store(box.home);
    std::map<std::string, std::string> ids;
    for (const std::string title : {"Good one", "Bread", "Taxes"}) {
        ChatConversation chat;
        chat.title = title;
        chat.messages = {{"user", "About " + title, {}, "", {}}, {"assistant", "Yes.", {}, "", {}}};
        store.save(chat);
        ids[title] = chat.id;
    }
    CHECK(store.unreadable().empty() && store.unreadable_words().empty());

    // One was written by half, and one is something else altogether.
    const std::string bread = ids["Bread"] + ".json", list = "a list.json", half = "{\"id\": \"half a ch", other = "[\"not a chat\"]", good = read_file(file(bread));
    write_file_atomic(file(bread), half);
    write_file_atomic(file(list), other);
    store.reload();
    const std::string both = bread < list ? bread + ", " + list : list + ", " + bread;
    CHECK(titles(store) == (Names{"Good one", "Taxes"}) && store.unreadable_words() == "2 chats could not be read: " + both);

    // Whatever happens to the other chats, both files stay as they are.
    ChatConversation changed;
    for (const ChatConversation& item : store.all()) {
        if (item.title == "Good one") changed = item;
    }
    changed.title = "A longer one";
    store.save(changed);
    store.create();
    store.remove(ids["Taxes"]);
    {
        ChatStore later(box.home);
        CHECK(titles(later) == (Names{"A longer one", "New chat"}) && later.unreadable_words() == store.unreadable_words());
        CHECK(read_file(file(bread)) == half && read_file(file(list)) == other);
    }

    // Put right again, it is back, and only the other one is named.
    write_file_atomic(file(bread), good);
    store.reload();
    CHECK(titles(store).count("Bread") == 1 && store.unreadable_words() == "1 chat could not be read: " + list);

    // Of many, five are named.
    for (int i = 1; i <= 7; i++) write_file_atomic(box.base / "many" / "chats" / (std::to_string(i) + ".json"), half);
    CHECK(ChatStore(box.base / "many").unreadable_words() == "7 chats could not be read: 1.json, 2.json, 3.json, 4.json, 5.json and 2 more");
}
