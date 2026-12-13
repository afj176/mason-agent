namespace Mason;

/// <summary>
/// The one model chat and code use (docs/design/models-page.md), kept in model-in-use.json. The title bar, the Models page,
/// chat and code all read this and hear <see cref="Changed"/>, so a choice made on one screen shows on every other.
/// It names a connection: a file Mason loads always has the same id (ModelServing.ProfileId).
/// </summary>
public sealed class ModelInUse
{
    const string FileName = "model-in-use.json";
    sealed record Saved(Guid? Model);
    readonly string root;
    public Guid? Id { get; private set; }
    public event Action? Changed;
    public ModelInUse(string dataRoot)
    {
        root = dataRoot;
        try
        {
            var path = Path.Combine(root, FileName);
            if (File.Exists(path)) Id = System.Text.Json.JsonSerializer.Deserialize<Saved>(File.ReadAllText(path))?.Model;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
    }
    public void Use(Guid? model)
    {
        if (Id == model) return;
        Id = model;
        try { Directory.CreateDirectory(root); File.WriteAllText(Path.Combine(root, FileName), System.Text.Json.JsonSerializer.Serialize(new Saved(model))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // the choice still holds until Mason closes
        Changed?.Invoke();
    }

    // ---- the rules for several loaded models -----------------------------------------------------------------------

    /// <summary>The loaded model a load stops: the same file (a reload), else the one in use, or none when loading alongside.</summary>
    public static Guid? Replaces(Guid model, Guid? inUse, IReadOnlyCollection<Guid> loaded, bool alongside) =>
        loaded.Contains(model) ? model : !alongside && inUse is { } id && loaded.Contains(id) ? id : null;
    /// <summary>Whether a model that just loaded becomes the one in use: always, unless it loaded beside one that still
    /// answers (another loaded model, or a connected server).</summary>
    public static bool TakesOver(Guid model, Guid? inUse, IReadOnlyCollection<Guid> loaded, bool alongside, bool connected) =>
        !alongside || inUse is not { } id || id == model || !loaded.Contains(id) && !connected;
}
