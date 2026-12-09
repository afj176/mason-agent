namespace Mason.Code;

/// <summary>What the app and the command line say when a session has no model of its own: none at all, or one Mason picked.</summary>
public static class CodeModelWords
{
    public const string NoModelTitle = "Choose a model first";
    public const string NoModel = "This session has no model to run. Add or start one in Models, then send again.";
    public const string PickRunning = "it is the model running now";
    public const string PickRecent = "you used it last";
    public const string PickFirst = "it is the first saved model";

    /// <summary>"Using Qwen4 · this session had no model, so Mason picked it because it is the model running now. Change it under ⋯ › More › Model."</summary>
    public static string Picked(string model, string why) =>
        "Using " + model + " · this session had no model, so Mason picked it because " + why + ". Change it under ⋯ › More › Model.";
}
