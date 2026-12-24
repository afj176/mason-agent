using Mason.Code;

/// <summary>What the message box of a session keeps when its request went into the background while another session was opened.</summary>
static class BackgroundDraftChecks
{
    public static void Run(Action<bool, string> check)
    {
        Guid mine = Guid.NewGuid(), other = Guid.NewGuid(); var held = new CodeHeldMessages();
        check(held.Sent(mine, "Make the page wider\n", "Make the page wider") == "", "the request that runs in the background is out of its session's box");
        check(held.Sent(mine, "And then the footer", "Make the page wider") == "And then the footer", "what was typed there since stays");
        held.Add(new(mine, "Wait for the model")); held.Draft(mine, "Make the page wider");
        check(held.Sent(mine, "Wait for the model\n\nMake the page wider", "Make the page wider") == "Wait for the model", "and so does a message that waits for the model");
        check(held.In(mine) && !held.In(other), "which goes on waiting");
    }
}
