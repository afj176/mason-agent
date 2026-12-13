namespace Mason.Code;

/// <summary>What the app says when no model can answer.</summary>
public static class CodeModelWords
{
    // small-model-harness.md §7: the line above the message box while nothing can answer.
    public const string NotRunning = "No model is running.";
    public const string ChooseToStart = "Choose a model to start.";
    public const string OpenModels = "Open Models";
    public static string Load(string model) => "Load " + model;
}

/// <summary>small-model-harness.md §7: whether the composer may send, from what the app knows about the chosen model.</summary>
public enum CodeModelGate { Ready, Loading, Stopped, None }

public static class CodeModelGates
{
    /// <param name="chosen">A model is chosen for the session or chat.</param>
    /// <param name="managed">Mason runs that model (a library model), so Mason knows whether it is up.</param>
    /// <param name="running">Mason is serving it now.</param>
    /// <param name="loading">Mason is loading a model now.</param>
    public static CodeModelGate Of(bool chosen, bool managed, bool running, bool loading) =>
        loading ? CodeModelGate.Loading
        : !chosen ? CodeModelGate.None
        : !managed || running ? CodeModelGate.Ready
        : CodeModelGate.Stopped;
    /// <summary>Send is allowed when a model answers or is on its way (a message sent while loading is held).</summary>
    public static bool CanSend(CodeModelGate gate) => gate is CodeModelGate.Ready or CodeModelGate.Loading;
}
