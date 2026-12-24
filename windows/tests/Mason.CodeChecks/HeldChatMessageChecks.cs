using Mason.Code;

/// <summary>docs/design/review-fixes.md §18 in Chat: a message sent while a model loads waits in the box of its chat, and goes
/// once the model answers.</summary>
static class HeldChatMessageChecks
{
    public static void Run(Action<bool, string> check)
    {
        Guid bread = Guid.NewGuid(), tides = Guid.NewGuid(); var held = new HeldChatMessage<string>();
        HeldChatMessage<string>.Step Now(Guid open, bool loading = false, bool answers = true, bool working = false) => held.Next(open, loading, answers, working);
        const HeldChatMessage<string>.Step Wait = HeldChatMessage<string>.Step.Wait, Send = HeldChatMessage<string>.Step.Send, GiveBack = HeldChatMessage<string>.Step.GiveBack;
        check(!held.In(bread) && !held.InBox(bread) && Now(bread) == Wait, "with nothing waiting, nothing is sent when a model is ready");

        held.Hold(bread, null);
        check(held.InBox(bread) && !held.In(tides), "a message waits in the box of the chat it was sent in");
        check(Now(bread, loading: true) == Wait && Now(bread, loading: true, answers: false) == Wait, "it waits while the model loads");
        check(Now(bread) == Send, "and goes when the model answers");
        check(Now(bread, working: true) == Wait, "a run or another answer that works goes first");
        check(Now(bread, answers: false) == GiveBack && Now(bread, answers: false, working: true) == GiveBack, "when the model didn't load, it can be changed and sent again");
        check(Now(tides) == Wait && Now(tides, answers: false) == Wait && held.In(bread), "in another chat nothing is sent for it: it waits until its chat is open");
        held.Stop(); check(!held.In(bread) && Now(bread) == Wait, "after Cancel nothing waits");

        held.Hold(bread, "an earlier message");
        check(held.In(bread) && !held.InBox(bread) && held.Again == "an earlier message" && Now(bread) == Send, "Retry waits too, and the box stays free");
        held.Hold(bread, null); check(held.InBox(bread) && held.Again == null, "the last one sent is the one that waits");
    }
}
