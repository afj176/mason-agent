using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Mason.Code;

namespace Mason;

/// <summary>
/// What Discover knows (docs/design/discover.md): the day's list, the search, the models that were opened and where the
/// person is. The page, the title bar's list and the card's dropdown all read this one state; the rules are in
/// <see cref="Discover"/> and the reading in <see cref="DiscoverReader"/>.
/// </summary>
public sealed partial class MainWindow
{
    enum DiscoverStep { Home, Search, Model, Compare, Made }
    sealed record DiscoverSpot(DiscoverStep Step, string Id = "", string Kind = "", string[]? Ids = null);
    /// <summary>What is kept between starts: the title bar rows that were put away and the files to test once they are here.</summary>
    sealed record DiscoverKept(string[] PutAway, string[] ToTest);

    DiscoverReader? discoverReader; HubClient? discoverHub;
    DiscoverDay? discoverDay; string discoverProblem = ""; bool discoverReading, discoverSavedRead;
    DiscoverSpot discoverAt = new(DiscoverStep.Home); readonly Stack<(DiscoverSpot Spot, double Scroll)> discoverBack = [];
    readonly Dictionary<string, DiscoverModel> discoverOpened = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> discoverOpening = new(StringComparer.OrdinalIgnoreCase), discoverMissing = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The build picked for a model on its page, by the file's name.</summary>
    readonly Dictionary<string, string> discoverPicked = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, ImageSource?> makerPictures = new(StringComparer.OrdinalIgnoreCase);
    readonly CancellationTokenSource discoverClosing = new();

    // The search
    DiscoverAsk discoverAsk = new(), discoverKeep = new(); DiscoverOrder discoverOrder; DiscoverModel[]? discoverFound; string discoverChosen = "", discoverSearchProblem = "";
    CancellationTokenSource? discoverSearch;
    int discoverSpotlight;

    DiscoverReader Reader() => discoverReader ??= new(modelHub ?? (discoverHub = new(() => hubToken)), Store.Root);
    void CloseDiscover() { discoverClosing.Cancel(); discoverSearch?.Cancel(); discoverHub?.Dispose(); }

    /// <summary>The list read before, from this computer only.</summary>
    DiscoverDay? KnownDay()
    {
        if (discoverDay != null || discoverSavedRead) return discoverDay;
        discoverSavedRead = true; return discoverDay = Reader().Saved();
    }
    /// <summary>Reads the day's list when it is a day old, then the headers it doesn't know yet.</summary>
    async void ReadDay(bool again = false)
    {
        if (discoverReading) return; var day = KnownDay(); discoverReading = true;
        if (again) discoverProblem = "";
        try
        {
            if (again || day == null || DateTimeOffset.UtcNow - day.At > DiscoverReader.Fresh) { ModelsChanged?.Invoke(); discoverDay = await Reader().Day(discoverClosing.Token); discoverProblem = ""; }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception e) when (e is IOException or HttpRequestException or System.Text.Json.JsonException) { discoverProblem = e is HubBusyException ? e.Message : "Hugging Face didn’t answer."; }
        finally { discoverReading = false; ModelsChanged?.Invoke(); }
        if (discoverDay is { } list) await LearnShapes(list.Models.OrderByDescending(m => m.Trending), DiscoverReader.DayModels, discoverClosing.Token);
    }
    async Task LearnShapes(IEnumerable<DiscoverModel> models, int most, CancellationToken ct)
    {
        try { await Reader().Learn(models, most, () => DispatcherQueue.TryEnqueue(() => { discoverShapes++; ModelsChanged?.Invoke(); }), ct); }
        catch (OperationCanceledException) { }
    }

    // ---- how models sit here ------------------------------------------------------------------------------------------

    int discoverShapes; object? fitsFor; readonly Dictionary<(string Id, string Build, double Under), DiscoverFit> discoverFits = [];
    DiscoverPc discoverPc = new(new PcMemory(null, 0));
    /// <summary>This computer as a newcomer would find it: the model in use has made room, others that are loaded stay.</summary>
    DiscoverPc PcNow()
    {
        var loaded = Loaded(); var used = ModelInUseNow()?.Id;
        var key = (gpuSample, string.Join('|', loaded.Select(s => s.Id)), used, discoverShapes, string.Join('|', libraryFiles.Select(f => f.Path)), hubToken.Length > 0, runtimeFacts);
        if (key.Equals(fitsFor)) return discoverPc;
        fitsFor = key; discoverFits.Clear();
        var room = ModelsCard.Room(gpuSample, loaded.Select(Held).ToArray(), loaded.Where(s => s.Id != used).Select(Held).ToArray());
        return discoverPc = new(PcMemory.From(room ?? gpuSample, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / ModelsPage.GiB, llamaBuild?.Backend ?? ""), room);
    }
    IEnumerable<LocalModel> FilesHere(DiscoverModel m) => ListedFiles().Where(f => Discover.IsFile(m, f)).OrderByDescending(f => LoadedModel(f) != null);
    LocalModel? FileHere(DiscoverModel m) => FilesHere(m).FirstOrDefault();
    /// <summary>How a model does here: the build that was named, else the one on this computer, else (or with <paramref name="best"/>) the best fit.</summary>
    DiscoverFit FitHere(DiscoverModel m, HubVariant? build = null, DiscoverAsk? ask = null, bool best = false)
    {
        var pc = PcNow(); var key = (m.Id + "@" + m.Build?.Id + (best ? "|best" : ""), build?.Name ?? ask?.Quant ?? "", ask?.UnderGb ?? 0);
        if (discoverFits.TryGetValue(key, out var known)) return known;
        bool? Loads(string architecture) => architecture.Length == 0 ? null : runtimeFacts.Loads(architecture);
        // An account's token opens what needs access.
        var judged = m.Build is { Gated: true } gated && hubToken.Length > 0 ? m with { Build = gated with { Gated = false } } : m;
        // The file that is here and was asked for; without one, the best build, which may be here too.
        if (!best) build ??= FilesHere(m).Select(f => Discover.Mine(m, f, ask?.Quant ?? "", ask?.UnderGb)).FirstOrDefault(v => v != null);
        build ??= Discover.Fit(judged, pc, ask?.Quant ?? "", Loads, "", Reader().Known, ask?.UnderGb).Variant;
        if (build == null) return discoverFits[key] = Discover.Fit(judged, pc, known: Reader().Known);
        var file = OnThisPc(build, ListedFiles()); var live = file == null ? null : LoadedModel(file);
        string here = file == null ? "" : live != null && live.Id == ModelInUseNow()?.Id ? "In use" : "On this computer";
        var fit = Discover.Fit(judged, build, pc, Loads, here, Reader().Known);
        if (here == "In use" && live != null) fit = fit with { Room = SetupOf(live).Context };
        return discoverFits[key] = fit;
    }
    DiscoverHit HitOf(DiscoverModel m) => new(m, FitHere(m));
    DiscoverHit[] DayHits() => KnownDay()?.Models.Select(HitOf).ToArray() ?? [];
    DiscoverModel? ModelOf(string id) => discoverOpened.GetValueOrDefault(id) ?? discoverDay?.Models.FirstOrDefault(m => m.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) ?? discoverFound?.FirstOrDefault(m => m.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
    /// <summary>The model in use, when the day's list or the search has it.</summary>
    DiscoverModel? ModelInUseHere() => ModelInUseNow() is { } now ? (discoverDay?.Models ?? []).Concat(discoverFound ?? []).Concat(discoverOpened.Values).FirstOrDefault(m => Discover.IsFile(m, now.Model)) : null;
    string MakerName(string maker) => Reader().MakerOf(maker)?.Name is { Length: > 0 } name ? name : Discover.MakerName(discoverDay, maker);

    /// <summary>A maker's picture once it is on this computer; until then (or without one) its first letter is drawn.</summary>
    ImageSource? MakerPicture(string maker)
    {
        if (makerPictures.TryGetValue(maker, out var known)) return known;
        makerPictures[maker] = null; if (maker.Length > 0) Load(); return null;
        async void Load()
        {
            try
            {
                if (await Reader().Picture(maker, discoverClosing.Token) is not { } file) return;
                using var stream = new MemoryStream(await File.ReadAllBytesAsync(file)); var picture = new BitmapImage { DecodePixelWidth = 160 };
                await picture.SetSourceAsync(stream.AsRandomAccessStream()); makerPictures[maker] = picture; ModelsChanged?.Invoke();
            }
            catch (Exception e) when (e is not OutOfMemoryException) { }
        }
    }

    // ---- moving about -------------------------------------------------------------------------------------------------

    /// <summary>Opens Discover where it was left, or with a search.</summary>
    void OpenDiscover(string? search = null, DiscoverSpot? at = null)
    {
        OpenModels(ModelsView.Discover);
        if (search is { Length: > 0 }) { discoverKeep = new(); SetSearchText(search); StartSearch(true); }
        else if (at != null) GoTo(at);
    }
    void GoTo(DiscoverSpot spot)
    {
        if (spot == discoverAt) return;
        discoverBack.Push((discoverAt, modelsScroll?.VerticalOffset ?? 0)); Enter(spot, 0);
    }
    void GoBack()
    {
        if (discoverBack.TryPop(out var last)) Enter(last.Spot, last.Scroll); else Enter(new(DiscoverStep.Home), 0);
    }
    void Enter(DiscoverSpot spot, double scroll)
    {
        discoverAt = spot; modelsSeen = ""; modelsHead.Content = DiscoverHead();
        if (spot.Step == DiscoverStep.Model) OpenModelPage(spot.Id);
        if (spot.Step == DiscoverStep.Compare) foreach (var id in spot.Ids ?? []) OpenModelPage(id);
        if (spot.Step == DiscoverStep.Made) ReadMade(spot);
        ShowModels();
        if (scroll <= 0) modelsScroll?.ChangeView(null, 0, null, true);
        else DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { modelsScroll?.UpdateLayout(); modelsScroll?.ChangeView(null, scroll, null, true); });
    }
    void OpenModelPage(string id) { if (ModelOf(id) is { } known) { discoverOpened.TryAdd(known.Id, known); _ = LearnShapes([known], 1, discoverClosing.Token); } else ReadModel(id); }
    async void ReadModel(string id)
    {
        if (!discoverOpening.Add(id)) return; discoverMissing.Remove(id);
        try
        {
            if (await Reader().Model(id, discoverClosing.Token) is { } model)
            {
                discoverOpened[model.Id] = model; if (!model.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) discoverOpened[id] = model;
                await LearnShapes([model], 1, discoverClosing.Token);
            }
            else discoverMissing.Add(id);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is IOException or HttpRequestException or InvalidDataException or System.Text.Json.JsonException) { discoverMissing.Add(id); }
        finally { discoverOpening.Remove(id); ModelsChanged?.Invoke(); }
    }

    // ---- what was made from a model -------------------------------------------------------------------------------------

    (string Id, long Downloads, bool Gguf)[]? discoverMade; string discoverMadeFor = "", discoverMadeProblem = "";
    async void ReadMade(DiscoverSpot spot)
    {
        string key = spot.Kind + ":" + spot.Id; if (key == discoverMadeFor && discoverMade != null) return;
        discoverMadeFor = key; discoverMade = null; discoverMadeProblem = "";
        try { var made = await Reader().MadeFrom(spot.Id, spot.Kind, discoverClosing.Token); if (discoverMadeFor == key) { discoverMade = made; if (made.Length == 0) discoverMadeProblem = "Hugging Face didn’t give a list."; } }
        catch (OperationCanceledException) { }
        ModelsChanged?.Invoke();
    }
    /// <summary>A build from another maker: the model's page with that repository's files.</summary>
    async void OpenBuild(string model, string repository)
    {
        if (ModelOf(model) is not { } m) return;
        try
        {
            var build = await Reader().Build(repository, discoverClosing.Token);
            if (Discover.Runnable(build).Length == 0) { await Notice("Discover", "That repository has no file Mason can run."); return; }
            discoverOpened[m.Id] = m with { Build = Discover.Whole(build, m.Parameters) }; discoverPicked.Remove(m.Id); discoverFits.Clear(); GoBack();
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is IOException or HttpRequestException or InvalidDataException or System.Text.Json.JsonException) { await Notice("Discover", "Its files couldn’t be read."); }
    }

    // ---- search ---------------------------------------------------------------------------------------------------------

    /// <summary>Reads what is in the box and looks for it: in the day's list at once, on Hugging Face when <paramref name="ask"/> is set.</summary>
    void StartSearch(bool ask)
    {
        discoverAsk = Discover.Join(Discover.Parse(discoverBox?.Text ?? ""), discoverKeep);
        if (discoverAsk.Empty) { discoverSearch?.Cancel(); discoverSearch = null; discoverFound = null; if (discoverAt.Step == DiscoverStep.Search) { discoverBack.Clear(); Enter(new(DiscoverStep.Home), 0); } return; }
        if (ask && discoverAsk.Repository.Length > 0) { GoTo(new(DiscoverStep.Model, discoverAsk.Repository)); return; }
        discoverChosen = "";
        if (discoverAt.Step != DiscoverStep.Search) { discoverBack.Clear(); discoverBack.Push((new(DiscoverStep.Home), 0)); Enter(new(DiscoverStep.Search), 0); }
        discoverFound = null; discoverSearchProblem = ""; if (ask) AskHub(); ModelsChanged?.Invoke();
    }
    async void AskHub()
    {
        discoverSearch?.Cancel(); var ct = CancellationTokenSource.CreateLinkedTokenSource(discoverClosing.Token); ct.CancelAfter(TimeSpan.FromSeconds(60)); discoverSearch = ct; var asked = discoverAsk;
        try
        {
            var found = await Reader().Search(asked, KnownDay(), ct.Token); if (discoverSearch != ct) return;
            discoverFound = found; ModelsChanged?.Invoke();
            await LearnShapes(SearchHits().Matches.Concat(SearchHits().Close).Select(h => h.Model).ToArray(), 6, ct.Token);
        }
        catch (OperationCanceledException) { if (discoverSearch == ct && !discoverClosing.IsCancellationRequested) discoverSearchProblem = "Hugging Face took too long to answer."; }
        catch (Exception e) when (e is IOException or HttpRequestException or InvalidDataException or System.Text.Json.JsonException) { if (discoverSearch == ct) discoverSearchProblem = e is HubBusyException ? e.Message : "Hugging Face didn’t answer."; }
        if (discoverSearch == ct) { discoverSearch = null; ModelsChanged?.Invoke(); }
    }
    /// <summary>The results in order. Until Hugging Face answers they come from the day's list.</summary>
    (DiscoverHit[] Matches, DiscoverHit[] Close) SearchHits()
    {
        var all = discoverFound ?? KnownDay()?.Models ?? []; var words = discoverAsk.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (discoverFound == null) all = all.Where(m => words.All(w => (m.Id + " " + Discover.Title(m.Id)).Contains(w, StringComparison.OrdinalIgnoreCase))).ToArray();
        // An owner/name typed by hand lists that model; pasted or with Enter it opens.
        if (discoverAsk.Repository.Length > 0) all = all.Where(m => m.Id.StartsWith(discoverAsk.Repository, StringComparison.OrdinalIgnoreCase)).ToArray();
        // The day's list is there for asks without a maker; a maker's search holds only that maker's.
        if (discoverAsk.Maker.Length > 0) all = all.Where(m => m.Maker.Equals(discoverAsk.Maker, StringComparison.OrdinalIgnoreCase)).ToArray();
        return Discover.Find(all.Select(m => (m, FitHere(m, null, discoverAsk))), discoverAsk, discoverOrder, discoverDay?.CodingKey ?? "", DateTimeOffset.UtcNow);
    }

    // ---- the coding test once a download is here (section 8) ----------------------------------------------------------------

    const string DiscoverKeptFile = "discover-state.json"; DiscoverKept? discoverKept;
    DiscoverKept Kept
    {
        get
        {
            if (discoverKept != null) return discoverKept;
            try { discoverKept = Store.Read<DiscoverKept>(DiscoverKeptFile); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
            return discoverKept = discoverKept is { PutAway: not null, ToTest: not null } ? discoverKept : new([], []);
        }
        set { discoverKept = value; try { Store.Write(DiscoverKeptFile, value); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }
    static string TestKey(HubVariant v) => v.Weights is { Length: > 0 } w ? Path.GetFileName(w[0].Path) + "|" + w.Sum(f => f.Size) : "";
    void TestLater(HubVariant v, bool on) { var key = TestKey(v); if (key.Length > 0) Kept = Kept with { ToTest = on ? [.. Kept.ToTest.Append(key).Distinct().TakeLast(20)] : Kept.ToTest.Where(k => k != key).ToArray() }; ModelsChanged?.Invoke(); }
    /// <summary>Starts a test that was asked for, once its file is here and nothing is running.</summary>
    void RunWaitingTest()
    {
        if (loadedPreview != null || Kept.ToTest.Length == 0 || testRunning != null || modelLoad != null || modelScan != null || codeOperation != null || aiOperation != null || dialogOpen) return;
        if (ModelInUseNow() is { } used && modelServing.Busy(used.Profile.Id)) return;
        foreach (var file in ListedFiles())
        {
            var key = Path.GetFileName(file.Path) + "|" + file.Bytes; if (!Kept.ToTest.Contains(key)) continue;
            Kept = Kept with { ToTest = Kept.ToTest.Where(k => k != key).ToArray() };
            if (CantRun(file) == null) { _ = CodingTest(file, false); return; }
        }
    }
}
