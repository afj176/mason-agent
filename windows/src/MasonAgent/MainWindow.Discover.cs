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
    enum DiscoverStep { Home, Search, Model, Made }
    sealed record DiscoverSpot(DiscoverStep Step, string Id = "", string Kind = "");
    /// <summary>What is kept between starts: the title bar rows that were put away.</summary>
    sealed record DiscoverKept(string[] PutAway);

    DiscoverReader? discoverReader; HubClient? discoverHub;
    DiscoverDay? discoverDay; string discoverProblem = ""; bool discoverReading, discoverSavedRead;
    /// <summary>The first list while it is read: the models that have arrived, and how many there will be.</summary>
    (DiscoverModel[] Models, int Total)? discoverArriving;
    DiscoverSpot discoverAt = new(DiscoverStep.Home); readonly Stack<(DiscoverSpot Spot, double Scroll)> discoverBack = [];
    readonly Dictionary<string, DiscoverModel> discoverOpened = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Models that are being read and since when, those Hugging Face doesn't have, and those it gave no answer about.</summary>
    readonly Dictionary<string, DateTime> discoverOpening = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> discoverMissing = new(StringComparer.OrdinalIgnoreCase), discoverFailed = new(StringComparer.OrdinalIgnoreCase);
    static readonly TimeSpan SlowerThanUsual = TimeSpan.FromSeconds(10);
    /// <summary>The build picked for a model on its page, by the file's name.</summary>
    readonly Dictionary<string, string> discoverPicked = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The models whose list of builds is open, not only the ladder.</summary>
    readonly HashSet<string> discoverAllBuilds = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, ImageSource?> makerPictures = new(StringComparer.OrdinalIgnoreCase);
    readonly CancellationTokenSource discoverClosing = new();

    // The search
    DiscoverAsk discoverAsk = new(), discoverKeep = new(); DiscoverOrder discoverOrder; DiscoverModel[]? discoverFound; string discoverChosen = "", discoverSearchProblem = "";
    CancellationTokenSource? discoverSearch, discoverSearchFits;
    string discoverSpotlight = "";

    DiscoverReader Reader() => discoverReader ??= new(modelHub ?? (discoverHub = new(() => hubToken)), Store.Root);
    void CloseDiscover() { discoverClosing.Cancel(); discoverSearch?.Cancel(); discoverHub?.Dispose(); }

    /// <summary>The list read before, from this computer only.</summary>
    DiscoverDay? KnownDay()
    {
        if (discoverDay != null || discoverSavedRead) return discoverDay;
        discoverSavedRead = true; return discoverDay = Reader().Saved();
    }
    /// <summary>Reads the day's list when it is a day old, or only what was missing in it, then the headers it doesn't know yet.</summary>
    async void ReadDay(bool again = false)
    {
        if (discoverReading) return; var day = KnownDay(); discoverReading = true;
        if (again) discoverProblem = "";
        try
        {
            if (again || day == null || day.Old(DateTimeOffset.UtcNow))
            {
                // An earlier list stays until the new one is whole.
                if (day == null) discoverArriving = ([], 0); ModelsChanged?.Invoke();
                discoverDay = await Reader().Day(discoverClosing.Token, day != null ? null : (models, total) => DispatcherQueue.Later(() => { if (discoverArriving is { } now && models.Length >= now.Models.Length) { discoverArriving = (models, total); ModelsChanged?.Invoke(); } }));
                discoverProblem = "";
            }
            else if (day.Models.Any(m => m.Missed)) { discoverDay = await Reader().Mend(day, discoverClosing.Token); discoverFits.Clear(); }
        }
        catch (OperationCanceledException) when (discoverClosing.IsCancellationRequested) { return; }
        // Whatever it was, the page says that there is no list and offers to try again.
        catch (Exception e)
        {
            discoverProblem = e is HubBusyException ? e.Message : "Hugging Face didn’t answer.";
            if (e is not (IOException or HttpRequestException or InvalidDataException or System.Text.Json.JsonException or OperationCanceledException)) App.Crashed(e);
        }
        finally { discoverReading = false; discoverArriving = null; ModelsChanged?.Invoke(); }
        if (discoverDay is { } list) await LearnShapes(list.Models.OrderByDescending(m => m.Trending), DiscoverReader.DayModels, discoverClosing.Token, longest: TimeSpan.FromMinutes(1));
    }
    /// <summary>Works out what models need (docs/design/model-pages.md §4): for a list the builds that would be shown first, for a
    /// model that was opened <paramref name="every"/> one.</summary>
    async Task LearnShapes(IEnumerable<DiscoverModel> models, int most, CancellationToken ct, bool every = false, TimeSpan? longest = null)
    {
        if (loadedPreview != null) return;
        // Beside the window: what it asks is taken along, with a reading that stays new.
        var now = PcNow(); var open = PcOpen(); var known = Reader().Known;
        static DiscoverPc New(DiscoverPc pc) => pc.Room == null ? pc : pc with { Room = pc.Room with { At = DateTimeOffset.Now } };
        IEnumerable<HubVariant> Builds(DiscoverModel m) => every ? Discover.Runnable(m.Build) : new[] { now, open }.OfType<DiscoverPc>().Select(pc => Discover.Fit(m, New(pc), known: known).Variant).OfType<HubVariant>().DistinctBy(v => v.Name);
        try { await Reader().Learn(models, most, () => DispatcherQueue.Later(() => { discoverShapes++; ModelsChanged?.Invoke(); }), ct, Builds, longest); }
        catch (OperationCanceledException) { }
    }

    // ---- how models sit here ------------------------------------------------------------------------------------------

    int discoverShapes; object? fitsFor; readonly Dictionary<(string Id, string Build, double Under, bool Alone), DiscoverFit> discoverFits = [];
    DiscoverPc discoverPc = new(new PcMemory(null, 0)); DiscoverPc? discoverOpen;
    /// <summary>All of Discover shows what fits with nothing else open (docs/design/model-pages.md §5), until Mason is closed or there is nothing to give back.</summary>
    bool discoverAlone; bool Alone => discoverAlone && PcOpen() != null;
    /// <summary>This computer as a newcomer would find it: the model in use has made room, others that are loaded stay.</summary>
    DiscoverPc PcNow() { ReadRooms(); return discoverPc; }
    /// <summary>The same with nothing else open. Null when that gives back too little to speak of.</summary>
    DiscoverPc? PcOpen() { ReadRooms(); return discoverOpen; }
    DiscoverPc PcShown() => Alone ? PcOpen()! : PcNow();
    void ReadRooms()
    {
        var loaded = Loaded(); var used = ModelInUseNow()?.Id;
        var key = (gpuSample?.Adapters, gpuSample?.Devices, gpuSample?.SystemFreeGiB, gpuSample?.Engine, string.Join('|', loaded.Select(s => s.Id)), used, discoverShapes, string.Join('|', libraryFiles.Select(f => f.Path)), hubToken.Length > 0, runtimeFacts, librarySettings.LlamaServer);
        if (!key.Equals(fitsFor))
        {
            fitsFor = key; discoverFits.Clear(); HeldMemory[] all = [.. loaded.Select(Held)], stay = [.. loaded.Where(s => s.Id != used).Select(Held)];
            DiscoverPc Pc(GpuSample? room) => new(PcMemory.From(room ?? gpuSample, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / ModelsPage.GiB, llamaBuild?.Backend ?? ""), room);
            discoverPc = Pc(ModelsCard.Room(gpuSample, all, stay)); discoverOpen = OpenRoom(gpuSample, all, stay) is { } open ? Pc(open) : null;
            Reader().Engine = FitEngine.Of(librarySettings.LlamaServer, discoverPc.Room);
        }
        // The same reading, taken again: one that is old is no longer judged by.
        if (discoverPc.Room != null) discoverPc = discoverPc with { Room = discoverPc.Room with { At = DateTimeOffset.Now } };
        if (discoverOpen?.Room != null) discoverOpen = discoverOpen with { Room = discoverOpen.Room with { At = DateTimeOffset.Now } };
    }
    /// <summary>Design review only: what other apps hold at the least.</summary>
    LeastUse? openPreview;
    /// <summary>The memory there would be with nothing else open; null when that gives back too little to speak of.</summary>
    GpuSample? OpenRoom(GpuSample? sample, HeldMemory[] loaded, HeldMemory[] stays, ModelMemoryProfile? profile = null) =>
        openPreview != null ? ModelsCard.Room(sample, loaded, stays, profile, openPreview) : loadedPreview != null ? null : LeastUsed.Room(Store.Root, sample, loaded, stays, profile);
    /// <summary>The model with the builds of it that are here among its own, also those its repository doesn't have (any more).</summary>
    DiscoverModel WithFilesHere(DiscoverModel m) => m.Unread ? m : Discover.WithFiles(m, FilesHere(m));
    IEnumerable<LocalModel> FilesHere(DiscoverModel m) => ListedFiles().Where(f => Discover.IsFile(m, f)).OrderByDescending(f => LoadedModel(f) != null);
    LocalModel? FileHere(DiscoverModel m) => FilesHere(m).FirstOrDefault();
    /// <summary>How a model does here: the build that was named, else the one on this computer, else (or with <paramref name="best"/>) the best fit;
    /// right now or with nothing else open, whichever Discover shows unless <paramref name="alone"/> says.</summary>
    DiscoverFit FitHere(DiscoverModel m, HubVariant? build = null, DiscoverAsk? ask = null, bool best = false, bool? alone = null)
    {
        bool open = (alone ?? Alone) && PcOpen() != null; var pc = open ? PcOpen()! : PcNow(); var key = (m.Id + "@" + m.Build?.Id + (m.Unread ? "?" : "") + (best ? "|best" : ""), build?.Name ?? ask?.Quant ?? "", ask?.UnderGb ?? 0, open);
        if (discoverFits.TryGetValue(key, out var known)) return known;
        bool? Loads(string architecture) => architecture.Length == 0 ? null : runtimeFacts.Loads(architecture);
        // An account's token opens what needs access.
        var judged = m.Build is { Gated: true } gated && hubToken.Length > 0 ? m with { Build = gated with { Gated = false } } : m;
        // The file that is here and was asked for; without one, the best build, which may be here too.
        if (!best && build == null) { var files = FilesHere(m).ToArray(); build = Discover.Mine(m, files, files.Length > 0 && LoadedModel(files[0]) != null, pc, Reader().Known, ask?.Quant ?? "", ask?.UnderGb); }
        build ??= Discover.Fit(judged, pc, ask?.Quant ?? "", Loads, "", Reader().Known, ask?.UnderGb).Variant;
        if (build == null) return discoverFits[key] = Discover.Fit(judged, pc, known: Reader().Known);
        var file = OnThisPc(build, ListedFiles()); var live = file == null ? null : LoadedModel(file);
        string here = file == null ? "" : live != null && live.Id == ModelInUseNow()?.Id ? "In use" : "On this computer";
        var fit = Discover.Fit(judged, build, pc, Loads, here, Reader().Known);
        // A file that is here is judged as the card does, from the file itself and what Mason has seen of it.
        if (file != null && ProfileOf(file) is { } own && (open ? OpenRoomFor(file) : RoomFor(file)) is { } room && Discover.Placed(build, TilesIn(file, room), RecordOf(file), own, room) is { } placed) fit = placed with { Here = here };
        if (file != null) fit = fit with { OnDisk = file.OnDisk };
        if (here == "In use" && live != null) fit = fit with { Room = SetupOf(live).Context };
        // Until it is worked out nothing is said; what was only estimated could be another answer.
        if (here.Length == 0 && fit.Place is DiscoverPlace.Graphics or DiscoverPlace.Split or DiscoverPlace.TooBig && (Reader().Checking(m) || discoverArriving != null && loadedPreview == null && Reader().Known(m, build) == null)) fit = fit with { Checking = true };
        return file != null ? fit : discoverFits[key] = fit;
    }
    /// <summary>The model's answer in the other of the two rooms, when it is another one: right now while Discover shows nothing else open, and the other way round.</summary>
    DiscoverFit? OtherFit(DiscoverModel m, HubVariant? build = null, bool best = false)
    {
        if (PcOpen() == null) return null; bool alone = Alone; var shown = FitHere(m, build, best: best, alone: alone); var other = FitHere(m, build, best: best, alone: !alone);
        return shown.Checking || other.Checking || !shown.Differs(other) ? null : other;
    }
    /// <summary>With nothing else open some model of the day's list has another answer.</summary>
    bool DayDiffers => PcOpen() != null && KnownDay() is { } day && day.Models.Any(m => OtherFit(m) != null);
    DiscoverHit HitOf(DiscoverModel m) => new(m, FitHere(m));
    DiscoverHit[] DayHits() => KnownDay()?.Models.Select(HitOf).ToArray() ?? [];
    DiscoverModel? ModelOf(string id) => discoverOpened.GetValueOrDefault(id) is { Missed: false } opened ? opened : ListedModel(id) is { Missed: false } listed ? listed : discoverOpened.GetValueOrDefault(id) ?? ListedModel(id);
    DiscoverModel? ListedModel(string id) => (discoverDay?.Models ?? discoverArriving?.Models)?.FirstOrDefault(m => m.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) ?? discoverFound?.FirstOrDefault(m => m.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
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
        discoverAt = spot; modelsSeen = ""; SetHead();
        if (spot.Step == DiscoverStep.Model) OpenModelPage(spot.Id);
        if (spot.Step == DiscoverStep.Made) ReadMade(spot);
        ShowModels();
        if (scroll <= 0) modelsScroll?.ChangeView(null, 0, null, true);
        else DispatcherQueue.Later(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { modelsScroll?.UpdateLayout(); modelsScroll?.ChangeView(null, scroll, null, true); });
    }
    void OpenModelPage(string id) { if (ModelOf(id) is { Missed: false } known) { discoverOpened.TryAdd(known.Id, known); _ = LearnShapes([known], 1, discoverClosing.Token, true); } else ReadModel(id); }
    /// <summary>Reads a model that isn't known, or what was missing of one that is. What is known stays in view meanwhile.</summary>
    async void ReadModel(string id)
    {
        if (loadedPreview != null || !discoverOpening.TryAdd(id, DateTime.UtcNow)) return; discoverMissing.Remove(id); discoverFailed.Remove(id); ModelsChanged?.Invoke(); SayWhenSlow();
        DiscoverModel? read = null;
        try
        {
            read = await Reader().Model(id, discoverClosing.Token);
            if (read == null) discoverMissing.Add(id); else if (read.Unread) discoverFailed.Add(id);
            if (read != null && !(read.Unread && ModelOf(id) is { Unread: false }))
            {
                // A repository of builds that was asked for may be what couldn't be read, not the model's own.
                bool own = read.Id.Equals(id, StringComparison.OrdinalIgnoreCase); if (!(read.Unread && ModelOf(read.Id) is { Unread: false })) discoverOpened[read.Id] = read; if (!own) discoverOpened[id] = read;
                // Only what was missing in the lists, which have the builds most people get.
                if (own && discoverDay is { } day) discoverDay = Reader().With(day, [read]); if (own && discoverFound is { } found) discoverFound = [.. found.Select(m => m.Missed && m.Id.Equals(id, StringComparison.OrdinalIgnoreCase) ? read : m)]; discoverFits.Clear();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is IOException or HttpRequestException or InvalidDataException or System.Text.Json.JsonException) { discoverFailed.Add(id); }
        finally { discoverOpening.Remove(id); ModelsChanged?.Invoke(); }
        if (read is { Unread: false }) await LearnShapes([read], 1, discoverClosing.Token, true);
        async void SayWhenSlow() { await Task.Delay(SlowerThanUsual + TimeSpan.FromMilliseconds(100)); if (discoverOpening.ContainsKey(id)) ModelsChanged?.Invoke(); }
    }
    bool ReadingModel(string id) => discoverOpening.ContainsKey(id);
    bool ReadingSlowly(string id) => discoverOpening.TryGetValue(id, out var since) && DateTime.UtcNow - since > SlowerThanUsual;

    // ---- what was made from a model -------------------------------------------------------------------------------------

    (string Id, long Downloads, bool Gguf)[]? discoverMade; string discoverMadeFor = "", discoverMadeProblem = "";
    async void ReadMade(DiscoverSpot spot)
    {
        string key = spot.Kind + ":" + spot.Id; if (key == discoverMadeFor && discoverMade is { Length: > 0 }) return;
        discoverMadeFor = key; discoverMade = null; discoverMadeProblem = "";
        try { var made = await Reader().MadeFrom(spot.Id, spot.Kind, discoverClosing.Token); if (discoverMadeFor == key) { discoverMade = made; if (made.Length == 0) discoverMadeProblem = "Hugging Face didn’t give a list."; } }
        catch (OperationCanceledException) { }
        catch (IOException e) { if (discoverMadeFor == key) { discoverMade = []; discoverMadeProblem = e.Message; } }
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
            discoverOpened[m.Id] = m with { Build = Discover.Whole(build, m.Parameters), Unread = false }; discoverPicked.Remove(m.Id); discoverFits.Clear(); GoBack();
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is IOException or HttpRequestException or InvalidDataException or System.Text.Json.JsonException) { await Notice("Discover", "Its files couldn’t be read."); }
    }

    // ---- search ---------------------------------------------------------------------------------------------------------

    /// <summary>Reads what is in the box and looks for it: in the day's list at once, on Hugging Face when <paramref name="ask"/> is set.</summary>
    void StartSearch(bool ask)
    {
        // New words end the search before them at once: an answer to other words is never shown.
        discoverAsk = Discover.Join(Discover.Parse(discoverBox?.Text ?? ""), discoverKeep); discoverSearch?.Cancel(); discoverSearchFits?.Cancel(); discoverSearch = null;
        if (discoverAsk.Empty) { discoverFound = null; if (discoverAt.Step == DiscoverStep.Search) { discoverBack.Clear(); Enter(new(DiscoverStep.Home), 0); } return; }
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
            discoverFound = found; discoverSearch = null; ModelsChanged?.Invoke();
            var (today, more, close) = SearchHits(); discoverSearchFits?.Cancel(); var fits = discoverSearchFits = CancellationTokenSource.CreateLinkedTokenSource(discoverClosing.Token);
            await LearnShapes([.. more.Concat(today).Concat(close).Select(h => h.Model)], 6, fits.Token);
        }
        catch (OperationCanceledException) { if (discoverSearch == ct && !discoverClosing.IsCancellationRequested) discoverSearchProblem = "Hugging Face took too long to answer."; }
        catch (Exception e) when (e is IOException or HttpRequestException or InvalidDataException or System.Text.Json.JsonException) { if (discoverSearch == ct) discoverSearchProblem = e is HubBusyException ? e.Message : "Hugging Face didn’t answer."; }
        if (discoverSearch == ct) { discoverSearch = null; ModelsChanged?.Invoke(); }
    }
    /// <summary>What matches on the day's list, which is there at the first letter and stays where it is; what Hugging Face found
    /// besides; and what comes close.</summary>
    (DiscoverHit[] Today, DiscoverHit[] More, DiscoverHit[] Close) SearchHits()
    {
        var today = Discover.OnTheList(KnownDay()?.Models ?? [], discoverAsk); var more = (discoverFound ?? []).Where(m => !today.Any(t => t.Id.Equals(m.Id, StringComparison.OrdinalIgnoreCase)));
        (DiscoverHit[] Matches, DiscoverHit[] Close) In(IEnumerable<DiscoverModel> models) => Discover.Find(models.Select(m => (m, FitHere(m, null, discoverAsk))), discoverAsk, discoverOrder, discoverDay?.CodingKey ?? "", DateTimeOffset.UtcNow);
        var (own, near) = In(today); var (found, near2) = In(more); return (own, found, [.. near.Concat(near2).Take(discoverAsk.Name.Length > 0 ? 12 : 4)]);
    }
    /// <summary>Hugging Face is being asked, or will be as soon as the typing stops.</summary>
    bool Searching => discoverSearch != null || discoverWait?.IsEnabled == true;

    // ---- what is kept between starts ---------------------------------------------------------------------------------------

    const string DiscoverKeptFile = "discover-state.json"; DiscoverKept? discoverKept;
    DiscoverKept Kept
    {
        get
        {
            if (discoverKept != null) return discoverKept;
            try { discoverKept = CodeSavedFile.ReadOrPutAside<DiscoverKept>(Path.Combine(Store.Root, DiscoverKeptFile)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
            return discoverKept = discoverKept is { PutAway: not null } ? discoverKept : new([]);
        }
        set { discoverKept = value; try { Store.Write(DiscoverKeptFile, value); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }
}
