namespace Mason.Code;

/// <summary>docs/design/review-fixes.md §18 in Chat: a message sent while a model loads waits. It stays in the box of its chat
/// until it goes, so it is there when the model doesn't load and when Mason closes. One waits at a time: the last one sent.</summary>
/// <typeparam name="T">A message of the chat that is sent again. It waits the same way, and the box stays free.</typeparam>
public sealed class HeldChatMessage<T> where T : class
{
    public enum Step { Wait, Send, GiveBack }
    Guid? chat;
    public T? Again { get; private set; }

    public void Hold(Guid chat, T? again) { this.chat = chat; Again = again; }
    public void Stop() { chat = null; Again = null; }
    public bool In(Guid open) => chat == open;
    /// <summary>What waits is the text in the box of the open chat: it can't be changed until it has gone or was given back.</summary>
    public bool InBox(Guid open) => In(open) && Again == null;

    /// <summary>What happens to it now. It goes when its chat is open, the model answers and nothing else works.</summary>
    /// <param name="open">The chat on screen.</param>
    /// <param name="loading">A model is still being loaded.</param>
    /// <param name="answers">There is a model that answers.</param>
    /// <param name="working">A run or another answer has the model.</param>
    public Step Next(Guid open, bool loading, bool answers, bool working) =>
        !In(open) || loading ? Step.Wait : !answers ? Step.GiveBack : working ? Step.Wait : Step.Send;
}
