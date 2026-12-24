// The message boxes: a message goes to the session or chat it was typed in, also when it waits for a model
// (docs/design/review-fixes.md §18 and §25).
#include "message_box.hpp"

void test_message_boxes() {
    using namespace mason::message_box;
    const std::string one = "11", two = "22", chat = of_chat("11"), other_chat = of_chat("33");
    CHECK(is_chat(chat) && !is_chat(one) && chat != one && id_of(chat) == "11" && id_of(one) == "11");
    const auto file = [](const char* name) {
        ChatAttachment made;
        made.name = name;
        return made;
    };
    const auto names = [](const std::vector<ChatAttachment>& files) {
        std::string all;
        for (const ChatAttachment& item : files) all += item.name + " ";
        return all;
    };
    // Each box has its own text and attachments.
    {
        Drafts drafts;
        drafts[one].text = "fix the header";
        drafts[one].pictures = {{"a.png", "data:a"}};
        CHECK(drafts[two].text.empty() && drafts[two].pictures.empty() && drafts[chat].text.empty());
        drafts[two].text = "add a test";
        drafts[chat].text = "what is a monad?";
        CHECK(drafts[one].text == "fix the header" && drafts[two].text == "add a test" && drafts[chat].text == "what is a monad?");
        CHECK(drafts.has(one) && drafts.has(chat) && !drafts.has("44"));
        drafts.forget(one);
        CHECK(!drafts.has(one) && drafts[one].text.empty() && drafts[one].pictures.empty() && drafts[two].text == "add a test");
        drafts[two] = {" \n"};
        drafts[chat] = {"", {}, {file("a.txt")}};
        CHECK(!drafts.has(two) && drafts.has(chat));
    }
    // A text comes back in front of what was typed since; attachments once each.
    {
        Drafts drafts;
        drafts.put_back(one, {"first message"});
        CHECK(drafts[one].text == "first message");
        drafts[one] = {"typed since", {{"b.png", "data:b"}, {"a.png", "data:a"}}};
        drafts.put_back(one, {"first message", {{"a.png", "data:a"}}});
        CHECK(drafts[one].text == "first message\n\ntyped since" && drafts[one].pictures.size() == 2 && drafts[one].pictures[0].first == "a.png");
        drafts.put_back(one, {""});
        CHECK(drafts[one].text == "first message\n\ntyped since");
        drafts[chat].files = {file("b.txt"), file("a.txt")};
        drafts.put_back(chat, {"look", {}, {file("a.txt")}});
        CHECK(drafts[chat].text == "look" && names(drafts[chat].files) == "a.txt b.txt ");
    }
    // Another project picked before the session started: what is typed goes along.
    {
        Drafts drafts;
        drafts[one] = {"build a page", {{"a.png", "data:a"}}};
        drafts.move(one, one);
        CHECK(drafts[one].text == "build a page");
        drafts.move(one, two);
        CHECK(drafts[one].text.empty() && drafts[two].text == "build a page" && drafts[two].pictures.size() == 1);
        drafts[one].text = "something else";
        drafts.move(one, two);
        CHECK(drafts[one].text == "something else" && drafts[two].text == "build a page");
        // Typed while no session, or no chat, was there: it goes in the first one.
        drafts[""] = {"a first idea"};
        drafts[of_chat("")] = {"a first question"};
        CHECK(saved(drafts, {}).find("a first") == std::string::npos);
        drafts.move("", "44");
        drafts.move(of_chat(""), other_chat);
        CHECK(drafts["44"].text == "a first idea" && drafts[other_chat].text == "a first question" && !drafts.has("") && !drafts.has(of_chat("")));
    }
    // Held while a model loads: each belongs to its box, and one of each kind goes at a time, in the order they were sent.
    {
        Drafts drafts;
        Waiting held;
        held.hold({one, {"fix the header"}});
        held.hold({chat, {"hello", {}, {file("a.txt")}}});
        held.hold({two, {"add a test"}});
        CHECK(held.holds(one) && held.holds(two) && held.holds(chat) && !held.holds(other_chat));
        held.hold({one, {"and the footer"}});
        held.hold({two, {"add a test"}});  // Enter pressed twice
        const auto first = held.next(false);
        CHECK(first && first->box == one && first->message.text == "fix the header\n\nand the footer" && !held.holds(one));
        const auto asked = held.next(true);
        CHECK(asked && asked->box == chat && names(asked->message.files) == "a.txt " && !held.next(true));
        // The load fails before the other one went out.
        drafts[two].text = "typed since";
        held.give_back(drafts);
        CHECK(drafts[two].text == "add a test\n\ntyped since" && drafts[one].text.empty() && !held.holds(two) && !held.next(false));
    }
    // Cancelled in one box, the others wait on; a deleted session takes what waits for it along.
    {
        Drafts drafts;
        Waiting held;
        for (const std::string& box : {one, two, chat}) held.hold({box, {box}});
        held.give_back(drafts, two);
        CHECK(drafts[two].text == two && drafts[one].text.empty() && held.holds(one) && !held.holds(two) && held.holds(chat));
        held.forget(one);
        held.give_back(drafts);
        CHECK(drafts[one].text.empty() && drafts[chat].text == chat);
    }
    // What a button asked for, and a command, stay messages of their own; a button's words don't come back.
    {
        Drafts drafts;
        Waiting held;
        const auto variants = [](Agent&, Session&, const CancelToken&) {};
        held.hold({one, {"typed before"}});
        held.hold({one, {"Make 3 variants of home", {{"a.png", "data:a"}}}, variants});
        held.hold({one, {"typed after"}});
        held.hold({one, {"/fix the header"}});
        held.hold({one, {"and the footer"}});
        const auto before = held.next(false), drawn = held.next(false), after = held.next(false), command = held.next(false), last = held.next(false);
        CHECK(before && !before->work && before->message.text == "typed before");
        CHECK(drawn && drawn->work && drawn->message.text == "Make 3 variants of home");
        CHECK(after && after->message.text == "typed after" && command && command->message.text == "/fix the header" && last && last->message.text == "and the footer" && !held.holds(one));
        held.hold({one, {"typed before"}});
        held.hold({one, {"/continue", {{"a.png", "data:a"}}}});
        held.hold({one, {"/queue"}});
        held.hold({one, {"/Continue"}});
        held.hold({one, {"Make 3 variants of home"}, variants});
        held.hold({one, {"typed after"}});
        held.give_back(drafts);
        CHECK(drafts[one].text == "typed before\n\ntyped after" && drafts[one].pictures.size() == 1);
    }
    // One that can't go, as when its session is open in another mason, goes back with what else waits there; the next one
    // has its turn.
    {
        Drafts drafts;
        Waiting held;
        held.hold({one, {"fix the header"}});
        held.hold({two, {"add a test"}});
        held.hold({one, {"/fix the footer"}});
        drafts[one].text = "typed since";
        held.give_back(drafts, *held.next(false));
        CHECK(drafts[one].text == "fix the header\n\n/fix the footer\n\ntyped since" && !held.holds(one));
        const auto second = held.next(false);
        CHECK(second && second->box == two && second->message.text == "add a test" && !held.next(false));
    }
    // Closing Mason keeps what is typed, and what waits for a model in front of it; not the box of a deleted session.
    {
        Drafts drafts;
        Waiting held;
        const std::string empty = saved(drafts, held);
        CHECK(read(empty, {one, two, chat}).all().empty() && read("not json", {one}).all().empty() && read("[1]", {one}).all().empty());
        drafts[one] = {"typed since", {{"a.png", "data:a"}}};
        drafts[two].text = "\n";
        drafts["gone"].text = "for a session that was deleted";
        drafts[chat].text = "what is a monad?";
        CHECK(saved(drafts, held) != empty);
        held.hold({one, {"first"}});
        held.hold({one, {"/fix second"}});
        held.hold({one, {"/continue"}});
        held.hold({other_chat, {"hello"}});
        const std::string kept = saved(drafts, held);
        CHECK(held.holds(one) && drafts[one].text == "typed since" && kept.find("data:a") == std::string::npos);
        Drafts again = read(kept, {one, two, chat, other_chat});
        CHECK(again[one].text == "first\n\n/fix second\n\ntyped since" && again[one].pictures.empty() && again[chat].text == "what is a monad?" && again[other_chat].text == "hello");
        CHECK(!again.has(two) && !again.has("gone"));
    }
    // A chat that did not take a message, because it is too long or could not be saved, gives it back.
    {
        ChatConversation before;
        before.messages = {{"system", "", {}, ""}, {"user", "hello", {}, ""}, {"assistant", "Hi.", {}, ""}};
        ChatConversation after = before;
        CHECK(!took(before, &after) && !took(before, nullptr));
        after.messages.push_back({"user", "and now?", {}, ""});
        CHECK(took(before, &after));
        // One that was never answered is joined by the next.
        ChatConversation joined = after;
        joined.messages.back().content += "\n\nstill there?";
        CHECK(took(after, &joined));
    }
    CHECK(busy("Fix the header") == "A request is running in Fix the header. Wait for it to finish, or stop it there." && busy("") == "A request is running in another session. Wait for it to finish, or stop it there.");
    CHECK(after_request("Fix the header") == "Your message will send after the request in Fix the header.");
}
