namespace Mason;

/// <summary>The models chat and code can use, and the one in use, from one snapshot of saved connections and loaded models.</summary>
internal sealed class ComposerModels
{
    public AiEndpointProfile[] Choices { get; }
    public AiEndpointProfile[] Running { get; }

    public ComposerModels(IEnumerable<AiEndpointProfile> saved, IEnumerable<AiEndpointProfile> live)
    {
        static bool Usable(AiEndpointProfile p) => p.Model.Length > 0 && p.ForChat;
        Running = live.Where(Usable).DistinctBy(p => p.Id).ToArray();
        // A restart keeps the file's ID but can assign a new port. Keep per-connection sampling overrides.
        var stored = saved.Where(Usable).ToArray();
        Choices = stored.Select(p => Running.FirstOrDefault(r => r.Id == p.Id) is { } server
            ? server with { Sampling = p.Sampling ?? server.Sampling } : p)
            .Concat(Running).DistinctBy(p => p.Id).ToArray();
    }

    /// <summary>The model in use: the chosen one when it can answer (a connected server is checked on send), else the last
    /// one that loaded, else the chosen one though it is stopped, so a message box can offer to load it.</summary>
    public AiEndpointProfile? Resolve(Guid? id)
    {
        var selected = Choices.FirstOrDefault(p => p.Id == id);
        return selected is { ManagedCapability: null } || Running.Any(p => p.Id == id) || Running.Length == 0 ? selected
            : Choices.First(p => p.Id == Running[^1].Id);
    }
}
