using Mason.Code;

/// <summary>docs/design/review-fixes.md §18: a message sent while a model loads belongs to its session, with the text it had.</summary>
static class HeldMessageChecks
{
    public static void Run(Action<bool, string> check)
    {
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        var held = new CodeHeldMessages();
        check(held.Next == null && !held.In(first) && held.Draft(first, "typed") == "typed" && held.Box(first, "typed") == "typed", "with nothing waiting, a session's draft is what is in its box");

        held.Add(new(first, "Fix the menu"));
        string draft = held.Draft(first, "");
        check(held.In(first) && !held.In(second) && held.Next is { Text: "Fix the menu" } next && next.Session == first, "a message waits in the session it was sent in");
        check(draft == "Fix the menu" && held.Box(first, draft) == "", "it has left the box, and the session's draft keeps it");
        check(held.Draft(second, "half a thought") == "half a thought" && held.Box(second, "half a thought") == "half a thought", "another session's box and draft are not touched");
        draft = held.Draft(first, "and the footer");
        check(draft == "Fix the menu\n\nand the footer" && held.Box(first, draft) == "and the footer" && held.Next!.Text == "Fix the menu", "what is typed afterwards stays in the box and does not change what waits");

        held.Add(new(second, "Write the tests"));
        held.Add(new(first, "and the footer")); held.Draft(first, "");
        check(held.Next is { Text: "Fix the menu\n\nand the footer" } joined && joined.Session == first, "a second message in the same session goes with the first");
        held.Add(new(first, "Fix the menu\n\nand the footer")); held.Draft(first, "");
        check(held.Next!.Text == "Fix the menu\n\nand the footer", "the same message sent twice waits once");

        held.Remove(held.Next!);
        check(!held.In(first) && held.Draft(first, "") == "" && held.Next is { Text: "Write the tests" } after && after.Session == second, "once the run has it, the next one follows in the order they were sent");
        draft = held.Draft(second, "more");
        held.GiveBack(second);
        check(held.Next == null && held.Box(second, draft) == "Write the tests\n\nmore", "after a failed load the text is back in its box, before what was typed since");

        held.Add(new(first, "One")); held.Add(new(second, "Two")); held.Draft(first, ""); held.Draft(second, "");
        held.GiveBack(first);
        check(!held.In(first) && held.In(second), "Cancel gives back only the message of the session it is in");
        held.GiveBack(); check(held.Next == null, "a failed load gives back all of them");

        held.Add(new(first, CodeEngine.ContinueRequest, Resume: true));
        check(held.Draft(first, "typed") == "typed" && held.Box(first, "typed") == "typed", "Continue waits too, and its words never go into the box");
        held.Add(new(first, "but skip the tests"));
        check(held.Next is { Resume: false } both && both.Text == CodeEngine.ContinueRequest + "\n\nbut skip the tests", "a message typed after Continue goes with it");
        held.GiveBack();

        // It is sent while another session is open: what is typed there, and beside the message in its own session, stays.
        held.Add(new(first, "Fix the menu")); draft = held.Draft(first, "and one more thing");
        check(held.Taken(held.Next!, draft) == "and one more thing" && !held.In(first), "once the run has it, its session keeps only what was typed in its box since");
        held.Add(new(first, "Fix the menu")); draft = held.Draft(first, "");
        check(held.Taken(held.Next!, draft) == "" && held.Next == null, "and nothing when nothing was typed");
        check(held.Taken(new(second, "Try again"), "half a thought") == "half a thought", "a message that did not wait takes nothing out of the box");
        check(CodeHeldMessages.Rest("Fix the menu", "Fix the menu") == "" && CodeHeldMessages.Rest("Fix the menu and the footer", "Fix the menu") == " and the footer", "what is typed after a message that is on its way stays in the box");
        check(CodeHeldMessages.Rest("Write the tests", "Fix the menu") == "Write the tests" && CodeHeldMessages.Rest("Write the tests", "") == "Write the tests", "and so does another text");
        Func<CodeEngine, CodeSession, CancellationToken, Task> work = (_, _, _) => Task.CompletedTask;
        held.Add(new(first, "", Work: work)); held.Add(new(first, "Then this"));
        bool own = held.Next?.Work == work && held.Draft(first, "") == "Then this"; held.Remove(held.Next!);
        check(own && held.Next is { Work: null, Text: "Then this" }, "design variants wait on their own, and the message after them follows");
    }
}
