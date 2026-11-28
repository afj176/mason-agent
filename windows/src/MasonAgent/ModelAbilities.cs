using Mason.Code;

namespace Mason;

/// <summary>One group of declared abilities with the source that declared them ("Declared by its model card").</summary>
public sealed record AbilityGroup(string Source, string[] Chips);

/// <summary>What a model declares and what Mason recorded for it, for the app's model detail and the CLI's /models.
/// Shared by the app and the CLI so both say the same words. Declarations come from the running server (cached),
/// the GGUF header and folder, and the Hugging Face card saved at download; the file name is a last resort and is
/// labelled "guessed from the file name".</summary>
public static class ModelAbilities
{
    /// <summary>A connection's record key. A profile built on the fly (CLI exec, background tasks) is matched to the saved
    /// connection with the same endpoint and model, so a model Mason started keeps one record under its file name.</summary>
    public static string KeyFor(AiEndpointProfile profile, string? dataRoot = null)
    {
        dataRoot ??= Store.Root;
        if (ModelRecords.LaunchedFile(dataRoot, profile.Id) == null)
            try
            {
                var path = Path.Combine(dataRoot, "ai-connections.json");
                if (File.Exists(path) && System.Text.Json.JsonSerializer.Deserialize<List<AiEndpointProfile>>(File.ReadAllText(path)) is { } saved &&
                    saved.FirstOrDefault(p => p.Id != profile.Id && p.Model == profile.Model && p.Endpoint.TrimEnd('/').Equals(profile.Endpoint.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) is { } match)
                    profile = match;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        return ModelRecords.KeyForConnection(dataRoot, profile.Id, profile.Endpoint, profile.Model);
    }
    public static string KeyFor(LocalModel model) => ModelRecords.Key(model.Path, "", "");

    /// <summary>The declaration groups for a local file, server first.</summary>
    public static (AbilityGroup[] Groups, ModelDeclaration? Merged, string? Specialty) Describe(LocalModel model)
    {
        var server = ModelDeclarations.Find(Store.Root, KeyFor(model));
        ModelDeclaration? file = null, card = null;
        if (model.Format == "GGUF" && File.Exists(model.Path))
        {
            // The header (with its chat template) is read once per file version; never call this on the UI thread.
            var header = ModelFileDeclarations.Get(Store.Root, model.Path, path => GgufHeader.TryRead(path, template: true) is { } h ? ModelDeclaration.FromFiles(h.Architecture, h.ContextLength, h.Parameters, false, h.ChatTemplate) : null);
            bool companion = false;
            try { companion = model.Task == "Chat" && ModelServing.Projector(model.Path) != null; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            if (header != null || companion) file = (header ?? ModelDeclaration.FromFiles(model.Architecture, null, null, false)) with { CompanionVision = companion };
        }
        // The card: saved with a Mason download, else fetched once for the repository (Hugging Face cache folder or an older download).
        var download = ModelDownloadFolders.Owner(ModelDownloadFolders.Completed(Store.Root), model.Path);
        if (download is { } d && (d.PipelineTag.Length > 0 || d.Tags.Length > 0)) card = ModelDeclaration.FromCard(d.PipelineTag, d.Tags, d.Repository);
        else if ((download?.Repository ?? ModelCards.RepoFromPath(model.Path)) is { } repo && ModelCards.Find(Store.Root, repo) is { } fetched)
            card = ModelDeclaration.FromCard(fetched.PipelineTag, fetched.Tags, repo);
        var groups = new List<AbilityGroup>();
        // Once the server answered it confirms the file: its answer replaces the template reading where they differ.
        if (server != null && Chips(ModelDeclaration.Merge(server, file)!) is { Length: > 0 } s) groups.Add(new(ModelDeclaration.SourceLabel(server.Source), s));
        // The file's facts are shown only when no server has declared them yet.
        if (server == null && file != null && Chips(file) is { Length: > 0 } f) groups.Add(new(ModelDeclaration.SourceLabel("file"), f));
        if (card != null && Chips(card) is { Length: > 0 } c) groups.Add(new(ModelDeclaration.SourceLabel("card"), c));
        if (groups.Count == 0 && server == null && file == null && card == null && model.Role is not (AgentRole.Implementer or AgentRole.Unknown or AgentRole.NotUsed))
            groups.Add(new(ModelDeclaration.SourceLabel("name"), [ModelVerdict.Label(model.Role)]));
        var merged = ModelDeclaration.Merge(server, file, card);
        return (groups.ToArray(), merged, card == null ? null : ModelDeclaration.Specialty(card.PipelineTag, card.CardTags));
    }

    /// <summary>The declaration for a saved connection: what its server declared (cached), plus the file's when Mason started it.</summary>
    public static (AbilityGroup[] Groups, ModelDeclaration? Merged) Describe(AiEndpointProfile profile)
    {
        var server = ModelDeclarations.Find(Store.Root, KeyFor(profile));
        if (ModelRecords.LaunchedFile(Store.Root, profile.Id) is { } path && File.Exists(path))
        {
            var local = Describe(new LocalModel(Path.GetFileNameWithoutExtension(path), path, "", path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) ? "GGUF" : "", "Chat", 0, ""));
            return (local.Groups, local.Merged);
        }
        return server == null ? ([], null) : ([new(ModelDeclaration.SourceLabel(server.Source), Chips(server))], server);
    }

    static string[] Chips(ModelDeclaration declaration) => declaration.Chips();

    /// <summary>The group lines for a terminal: "Declared by the model file and llama.cpp: Reads images · Calls tools", or "Not declared".</summary>
    public static IEnumerable<string> Lines(AbilityGroup[] groups) =>
        groups.Length == 0 ? new[] { ModelDeclaration.NotDeclared } : groups.Select(g => g.Source + ": " + string.Join(" · ", g.Chips));

    /// <summary>The "Mason caught" ledger kinds recorded since <paramref name="since"/>.</summary>
    public static IEnumerable<string> CaughtSince(CodeSession session, DateTimeOffset since)
    {
        try { return session.Caught.ToArray().Where(c => c.At >= since).Select(c => c.Kind).ToArray(); }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException) { return []; }   // the engine appended while this thread copied
    }

    /// <summary>Called by every host after a run. <paramref name="coding"/> is the connection that did the work.</summary>
    public static void RecordRun(CodeSession session, AiEndpointProfile coding, int firstActivity, DateTimeOffset started, int? peakPromptTokens = null, string? failure = null, IReadOnlyList<AiEndpointProfile>? connections = null, string? dataRoot = null, AiEndpointProfile? visualProfile = null)
    {
        dataRoot ??= Store.Root;
        try
        {
            var run = ModelRecords.FromRun(session, firstActivity, peakPromptTokens, CaughtSince(session, started), failure);
            string? visualKey = null, visualName = "";
            var visual = visualProfile;
            if (visual == null && session.VisualModel is { } visualId && visualId != coding.Id)
                visual = (connections ?? (IReadOnlyList<AiEndpointProfile>?)Store.Read<List<AiEndpointProfile>>("ai-connections.json") ?? []).FirstOrDefault(p => p.Id == visualId);
            if (visual != null) { visualKey = KeyFor(visual, dataRoot); visualName = visual.DisplayName; }
            var key = KeyFor(coding, dataRoot);
            ModelRecords.Update(dataRoot, key, coding.Name == "Local AI connection" ? coding.Model : coding.DisplayName, run, visualKey, visualName);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException) { }
    }

    /// <summary>Asks a saved connection's server what it declares and caches it.</summary>
    public static async Task RememberDeclaration(AiEndpointProfile profile)
    {
        try
        {
            using var http = new HttpClient();
            if (await ModelDeclaration.Fetch(http, profile.Endpoint, profile.Model, CancellationToken.None) is { } declared) ModelDeclarations.Save(Store.Root, KeyFor(profile), declared);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or InvalidOperationException or UriFormatException) { }
    }

    /// <summary>B6: why a model can't do computer use or visual checks, and which of the user's models declare image input.</summary>
    public static string NoImagesLine(string model, bool? declared = false) => (declared == false
        ? $"{model} doesn't read images (its model file says text only)."
        : $"{model} doesn't declare image input.") + " Computer use and visual checks need a model that does.";

    /// <summary>Whether the connection declares image input. Null when nothing is declared.</summary>
    public static bool? ReadsImages(AiEndpointProfile profile)
    {
        var merged = Describe(profile).Merged;
        return merged == null || !merged.ImagesDeclared ? null : merged.ReadsImages;
    }

    /// <summary>Every model the user has that declares image input: saved chat connections and local library models
    /// (declared by the GGUF header, a companion file, the card or the server cache), each with its record for
    /// <paramref name="job"/> ("visual" or "computerUse") or "not tried for this yet". A local row has Model set and no
    /// Profile: choosing it starts it first.</summary>
    public static (ImageChoice Choice, AiEndpointProfile? Profile, LocalModel? Model)[] ImageModels(IEnumerable<AiEndpointProfile> connections, IEnumerable<LocalModel> locals, string job)
    {
        var records = ModelRecords.Load(Store.Root).Models;
        var profiles = connections.Where(p => p.ForChat).ToArray();
        var files = locals.Where(m => m.Task == "Chat" && m.Launchable && m.Role != AgentRole.Projector).DistinctBy(m => m.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        var candidates = profiles.Select(p => (p.DisplayName, KeyFor(p), ReadsImages(p) == true, false))
            .Concat(files.Select(m => (ModelNames.FromFile(Path.GetFileName(m.Path)), KeyFor(m), Describe(m).Merged?.ReadsImages == true, true))).ToList();
        return ModelRecords.ImageChoices(candidates, records, job)
            .Select(c => (c, c.Index < profiles.Length ? profiles[c.Index] : null, c.Index >= profiles.Length ? files[c.Index - profiles.Length] : null)).ToArray();
    }

    /// <summary>The Hugging Face repositories of local models whose card Mason has not saved yet.</summary>
    public static string[] ReposWithoutCards(IEnumerable<LocalModel> locals)
    {
        var downloads = ModelDownloadFolders.Completed(Store.Root);
        return locals.Select(m => ModelDownloadFolders.Owner(downloads, m.Path) is { } d ? (d.PipelineTag.Length > 0 || d.Tags.Length > 0 ? null : d.Repository) : ModelCards.RepoFromPath(m.Path))
            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
