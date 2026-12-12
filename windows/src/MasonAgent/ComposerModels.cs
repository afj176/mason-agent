namespace Mason;

/// <summary>Resolve the picker and the request against the same snapshot of warmed-up servers.</summary>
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

    public AiEndpointProfile? Resolve(Guid? id)
    {
        var selected = Choices.FirstOrDefault(p => p.Id == id);
        // External servers are checked on send. Never replace one just because Mason doesn't own it.
        if (selected != null && (selected.ManagedCapability == null || Running.Any(p => p.Id == id)))
            return selected;
        // A stale session can follow one running replacement. With several, let the user choose.
        return Running.Length == 1 ? Choices.First(p => p.Id == Running[0].Id) : selected;
    }
}
