// The chat mason chat begins with (docs/design/review-fixes.md §14): one of its own, saved with its first message.

static void test_chat_of_its_own() {
    Sandbox box;
    ChatStore app(box.home);
    const std::string empty = app.create().id;

    // Two programs on the same chats.
    ChatStore first(box.home), second(box.home);
    ChatConversation one, two;
    one.reasoning = "high";
    first.save_setting(one);
    app.reload();
    CHECK(app.conversations().size() == 1 && app.conversations().front().id == empty);
    CHECK(!first.latest().has_value());

    ScriptedModel model;
    model.replies = {{"Hello.", {}}, {"Hi.", {}}, {"Hello again.", {}}};
    chat::send(one, "To the first", {}, model, first, nullptr, nullptr);
    chat::send(two, "To the second", {}, model, second, nullptr, nullptr);
    chat::send(one, "Again to the first", {}, model, first, nullptr, nullptr);
    app.reload();
    CHECK(app.conversations().size() == 3);
    for (const ChatConversation& chat : app.conversations()) {
        std::string said;
        for (const ChatMessage& message : chat.messages) if (message.role == "user") said += message.content + "|";
        CHECK(said == (chat.id == one.id ? "To the first|Again to the first|" : chat.id == two.id ? "To the second|" : ""));
        if (chat.id == one.id) CHECK(chat.reasoning == "high");
    }
    // --resume goes on with the newest chat that has a message, not with an empty one.
    ChatConversation later = app.create();
    app.reload();
    CHECK(app.latest().has_value() && app.latest()->messages.size() > 1);
    // A setting of a chat with messages is saved at once.
    one.reasoning = "low";
    first.save_setting(one);
    app.reload();
    CHECK(std::any_of(app.conversations().begin(), app.conversations().end(), [&](const ChatConversation& chat) { return chat.id == one.id && chat.reasoning == "low"; }));
}
