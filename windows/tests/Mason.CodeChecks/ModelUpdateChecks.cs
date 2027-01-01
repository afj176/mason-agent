using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>
/// Newer versions of models that are here (docs/design/model-pages.md §7): when Mason says there is one, and that an update
/// fetches only what changed and changes places with the old version whole. Hugging Face is a handler in this process.
/// </summary>
internal static class ModelUpdateChecks
{
    sealed class Hub : HttpMessageHandler
    {
        public readonly Dictionary<string, byte[]> Files = []; public readonly List<string> Asked = []; public TaskCompletionSource? Hold; public bool Down;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath); lock (Asked) Asked.Add(path);
            if (Down) throw new HttpRequestException("no network");
            if (Hold is { } hold) await hold.Task.WaitAsync(ct);
            string name = path[(path.IndexOf("/resolve/", StringComparison.Ordinal) + 50)..]; var bytes = Files[name];
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes), RequestMessage = request };
        }
        public string[] Since(int mark) { lock (Asked) return [.. Asked.Skip(mark).Select(a => a[(a.LastIndexOf('/') + 1)..])]; }
    }
    static byte[] Bytes(int seed, int size) { var b = new byte[size]; new Random(seed).NextBytes(b); return b; }
    static HubFile Of(string path, byte[] content) => new(path, content.Length, Convert.ToHexStringLower(SHA256.HashData(content)), true);
    static HubVariant Main(HubRepository r) => r.Variants.First(v => v.Weights.Length > 0);
    static async Task<ModelDownload> Until(ModelDownloads queue, Guid id, Func<ModelDownload, bool> done)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (true) { var job = queue.Snapshot().First(j => j.Id == id); if (done(job)) return job; if (DateTime.UtcNow > until) throw new Exception($"FAIL timed out: {job.State} · {job.Detail}"); await Task.Delay(20); }
    }

    internal static async Task Run(string root, Action<bool, string> check)
    {
        var area = Path.Combine(root, "model-updates-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(area);
        const string one = "UD-IQ1_S/Fox-35B-UD-IQ1_S-00001-of-00002.gguf", two = "UD-IQ1_S/Fox-35B-UD-IQ1_S-00002-of-00002.gguf", eye = "mmproj-F16.gguf", id = "maker/Fox-35B-GGUF";
        byte[] first = Bytes(1, 600_000), second = Bytes(2, 900_000), reader = Bytes(3, 50_000), newer = Bytes(4, 640_000), same = Bytes(5, 600_000);
        HubRepository Repo(char revision, params HubFile[] files) => new(id, new string(revision, 40), "mit", false, HubClient.Variants(files));
        var was = Repo('a', Of(one, first), Of(two, second), Of(eye, reader)); var now = Repo('b', Of(one, newer), Of(two, second), Of(eye, reader)); int scene = 0;
        void Publish(Hub hub, bool latest) { hub.Files[one] = latest ? newer : first; hub.Files[two] = second; hub.Files[eye] = reader; }

        // A data folder with the version from before, downloaded by Mason.
        async Task<(string Data, Hub Web, HubClient Client, ModelDownloads Queue, ModelDownload Old, LocalModel Model)> Here()
        {
            var data = Path.Combine(area, "data-" + ++scene); var web = new Hub(); Publish(web, false); var client = new HubClient(() => "", web); var queue = new ModelDownloads(data, client);
            var old = await Until(queue, queue.Enqueue(was, Main(was), Path.Combine(data, "Models")).Id, j => j.Terminal); Publish(web, true);
            return (data, web, client, queue, old, new LocalModel("Fox-35B", Path.Combine(old.Folder, one.Replace('/', '\\')), id, "GGUF", "Chat", first.Length + second.Length, ""));
        }
        byte[] Read(ModelDownload j, string path) => File.ReadAllBytes(Path.Combine(j.Folder, path.Replace('/', '\\')));
        bool Left(ModelDownload j) => Directory.Exists(j.Staging) || Directory.Exists(j.Aside);

        // ---- when there is a newer version --------------------------------------------------------------------------
        {
            var (data, web, client, queue, old, model) = await Here(); ModelDownload[] jobs = queue.Snapshot();
            var update = ModelUpdates.Newer(model, id, now.Variants, jobs, [model]);
            check(update is { Fetch: 640_000, Old: not null } && update.Button == "Update, " + ModelsPage.Size(640_000) && update.Hint.StartsWith("Only what changed", StringComparison.Ordinal), "a build whose first part is another file now has a newer version, and only that part is fetched");
            check(ModelUpdates.Newer(model, id, was.Variants, jobs, [model]) == null, "a build that didn't change has none");
            check(ModelUpdates.Newer(model, id, Repo('c', Of(one, same), Of(two, second), Of(eye, reader)).Variants, jobs, [model]) is { Fetch: 600_000 }, "a file of the same size with another hash is newer too");
            check(ModelUpdates.Newer(model, id, Repo('c', Of("UD-Q4_K_M/Fox-35B-UD-Q4_K_M.gguf", newer)).Variants, jobs, [model]) == null, "another build of the repository isn't a newer version of this one");
            check(ModelUpdates.Newer(model, id, Repo('c', Of("UD-IQ1_S/Fox-35B-UD-IQ1_S.gguf", newer)).Variants, jobs, [model]) is { Fetch: 640_000 }, "the same build in one file instead of two is a newer version");
            check(ModelUpdates.Newer(model, id, Repo('c', Of(one, first), Of(two, second), Of(eye, reader), Of("mmproj-BF16.gguf", newer)).Variants, jobs, [model]) == null, "a file that was added beside it is no newer version");
            check(ModelUpdates.Newer(model, id, now.Variants, jobs, [model, model with { Path = @"D:\other\" + Path.GetFileName(one), Bytes = newer.Length + second.Length }]) == null, "nothing is said while the newer version is here already");
            var cached = model with { Path = @"C:\hub\models--maker--Fox-35B-GGUF\snapshots\abc\UD-IQ1_S\" + Path.GetFileName(one), Source = "Hugging Face" };
            check(ModelUpdates.Newer(cached, id, now.Variants, jobs, [cached]) is { Old: null } other && other.Fetch == Main(now).Bytes && other.Button.StartsWith("Get it, ", StringComparison.Ordinal), "a file in the Hugging Face cache has one too, which is a download of its own");
            check(ModelUpdates.Newer(cached, id, was.Variants, jobs, [cached]) == null && ModelUpdates.Newer(model with { Path = @"D:\mine\" + Path.GetFileName(one) }, id, now.Variants, jobs, []) == null, "not when it is the same, nor for a file whose place says nothing about where it came from");
            await queue.DisposeAsync(); client.Dispose();
        }
        // ---- asking: once a day, one list for the app and the terminal -----------------------------------------------
        {
            var (data, web, client, queue, old, model) = await Here(); int asked = 0; var day = new DateTimeOffset(2026, 12, 31, 9, 0, 0, TimeSpan.Zero);
            Task<HubRepository> Ask(string repository, CancellationToken _) { Interlocked.Increment(ref asked); return Task.FromResult(now); }
            LocalModel[] files = [model, model with { Path = @"D:\mine\own.gguf", Source = "D:\\mine" }]; var app = new ModelUpdates(data);
            // A scan knows a file by its folder; the download record says where it came from.
            var found = model with { Name = "ud-iq1_s", Source = "Downloaded \u00b7 " + id }; var named = ModelUpdates.Named(found, ModelDownloadFolders.Completed(data));
            check(ModelLadder.Repository(found) == null && named.Source == id && named.Name == ModelNames.FromFile(Path.GetFileName(one)) && ModelUpdates.Named(files[1], ModelDownloadFolders.Completed(data)) == files[1], "a scanned file gets the repository of its download, and another file stays as it is");
            check(app.Nothing(files, day).StartsWith("Hugging Face didn", StringComparison.Ordinal) && app.Nothing([files[1]], day).StartsWith("None of these", StringComparison.Ordinal), "nothing is called up to date before Hugging Face said so");
            check(app.Of(model, queue.Snapshot(), files) == null && await app.Check(files, Ask, default, day) && asked == 1 && app.Of(model, queue.Snapshot(), files) is { Fetch: 640_000 }, "the repository of a model is read, and files without one aren't asked about");
            check(!await app.Check(files, Ask, default, day.AddHours(23)) && asked == 1 && await app.Check(files, Ask, default, day.AddHours(25)) && asked == 2, "once a day");
            var terminal = new ModelUpdates(data);
            check(!await terminal.Check(files, Ask, default, day.AddHours(26)) && asked == 2 && terminal.Of(model, queue.Snapshot(), files) != null, "the terminal has what the app read");
            terminal.Learn(was, day.AddHours(27)); await app.Check(files, Ask, default, day.AddHours(28));
            check(asked == 2 && app.Of(model, queue.Snapshot(), files) == null, "and the app what the terminal read");
            Task<HubRepository> Silent(string repository, CancellationToken _) { asked++; throw new HttpRequestException("no network"); }
            check(!await app.Check(files, Silent, default, day.AddHours(60)) && !await app.Check(files, Silent, default, day.AddHours(60.5)) && asked == 3, "no answer is silent, and isn't asked for again at once");
            check(await app.Check(files, Ask, default, day.AddHours(61.1)) && asked == 4, "an hour later it is");
            Task<HubRepository> Gone(string repository, CancellationToken _) { asked++; throw new HubMissingException("gone"); }
            await app.Check(files, Gone, default, day.AddHours(90)); await app.Check(files, Gone, default, day.AddHours(92));
            check(asked == 5 && app.Of(model, queue.Snapshot(), files) == null, "a repository that is gone has no newer version");
            CodeUpdates.SetEnabled(data, false); var off = new ModelUpdates(data); off.Learn(now, day.AddHours(93));
            check(!await off.Check(files, Ask, default, day.AddHours(200)) && asked == 5 && off.Of(model, queue.Snapshot(), files) == null, "with update checks off nothing is asked and nothing is said");
            await queue.DisposeAsync(); client.Dispose();
            File.WriteAllText(Path.Combine(data, "model-updates.json"), "{ not json"); CodeUpdates.SetEnabled(data, true);
            check(await new ModelUpdates(data).Check(files, Ask, default, day.AddHours(300)) && asked == 6, "a list that can't be read is asked for again");
        }
        // ---- your own file with the name of a new one ------------------------------------------------------------------
        foreach (bool twin in new[] { false, true })
        {
            var data = Path.Combine(area, "data-" + ++scene); var web = new Hub(); Publish(web, false); var client = new HubClient(() => "", web); var queue = new ModelDownloads(data, client); var plain = Repo('a', Of(one, first), Of(two, second));
            var old = await Until(queue, queue.Enqueue(plain, Main(plain), Path.Combine(data, "Models")).Id, j => j.Terminal); Publish(web, true); File.WriteAllBytes(Path.Combine(old.Folder, eye), twin ? reader : Bytes(9, 50_000));
            var job = await Until(queue, queue.Update(old, now, Main(now)).Id, j => j.Terminal); var beside = Path.Combine(job.Folder, eye + ".before-update");
            check(job.State == "Ready in library" && Read(job, eye).AsSpan().SequenceEqual(reader) && File.Exists(beside) == !twin && (twin || File.ReadAllBytes(beside).AsSpan().SequenceEqual(Bytes(9, 50_000))), twin ? "the same file twice is one file" : "your own file with the name of a new one stays beside it");
            await queue.DisposeAsync(); client.Dispose();
        }
        // ---- an update fetches what changed and takes the old one's place ---------------------------------------------
        {
            var (data, web, client, queue, old, model) = await Here(); File.WriteAllText(Path.Combine(old.Folder, "my notes.txt"), "mine"); int mark = web.Asked.Count; web.Hold = new();
            var job = queue.Update(old, now, Main(now)); await Until(queue, job.Id, j => j.CurrentFile == two || web.Since(mark).Length > 0);
            var going = queue.Snapshot().First(j => j.Id == job.Id);
            check(going.Total == 640_000 && going.Folder == old.Folder && Read(old, one).AsSpan().SequenceEqual(first) && queue.Snapshot().Any(j => j.Id == old.Id && j.State == "Ready in library") && ModelUpdates.Coming(model, queue.Snapshot())?.Id == job.Id, "while it is fetched the version that is here stays whole, and only the changed bytes count");
            check(queue.Update(old, now, Main(now)).Id == job.Id, "asking twice is one download");
            web.Hold.SetResult(); web.Hold = null; job = await Until(queue, job.Id, j => j.Terminal || j.State == "Needs attention"); var left = queue.Snapshot();
            check(job.State == "Ready in library" && web.Since(mark).All(a => a == Path.GetFileName(one)), "only the changed part is asked for");
            check(File.Exists(model.Path) && Read(job, one).AsSpan().SequenceEqual(newer) && Read(job, two).AsSpan().SequenceEqual(second) && Read(job, eye).AsSpan().SequenceEqual(reader), "the newer version is where the old one was");
            check(left.Length == 1 && left[0].Id == job.Id && !Left(job), "one download is left of the two, and nothing beside it");
            check(File.ReadAllText(Path.Combine(job.Folder, "my notes.txt")) == "mine", "a file of yours in that folder stays");
            check(ModelUpdates.Newer(model with { Bytes = newer.Length + second.Length }, id, now.Variants, left, [model]) == null, "and then it is up to date");
            var folders = ModelDownloadFolders.Completed(data); check(folders.Length == 1 && folders[0].Folder == job.Folder && folders[0].Repository == id, "the library knows whose folder it is");
            await queue.DisposeAsync(); await using (var again = new ModelDownloads(data, client)) check(again.Snapshot() is [{ State: "Ready in library" }] && again.Snapshot()[0].Folder == job.Folder, "also when Mason is opened anew");
            // A second update of the same model.
            var last = Repo('d', Of(one, same), Of(two, second), Of(eye, reader)); web.Files[one] = same;
            await using (var next = new ModelDownloads(data, client))
            {
                var third = await Until(next, next.Update(next.Snapshot()[0], last, Main(last)).Id, j => j.Terminal || j.State == "Needs attention");
                check(third.State == "Ready in library" && third.Folder == old.Folder && next.Snapshot().Length == 1 && Read(third, one).AsSpan().SequenceEqual(same), "the one after that takes the same place");
            }
            client.Dispose();
        }
        // ---- a model that is loaded ----------------------------------------------------------------------------------
        {
            var (data, web, client, queue, old, model) = await Here(); bool loaded = true; queue.InUse = folder => loaded && model.Path.StartsWith(folder, StringComparison.OrdinalIgnoreCase);
            var job = await Until(queue, queue.Update(old, now, Main(now)).Id, j => j.State == "Paused"); int mark = web.Asked.Count;
            check(job.Waits && Read(old, one).AsSpan().SequenceEqual(first) && ModelPanels.Says(job) == ModelDownload.WaitsDetail && ModelUpdate.Coming(job).StartsWith("Newer version downloaded. ", StringComparison.Ordinal), "while the model is loaded the newer version waits and says so");
            queue.Unloaded(); check(queue.Snapshot().First(j => j.Id == job.Id).Waits, "it goes on waiting while the model stays loaded");
            loaded = false; queue.Unloaded(); job = await Until(queue, job.Id, j => j.Terminal);
            check(job.State == "Ready in library" && Read(job, one).AsSpan().SequenceEqual(newer) && web.Asked.Count == mark, "once it is unloaded it takes its place, with nothing fetched again");
            // Another program has the file open.
            await queue.DisposeAsync(); client.Dispose();
            (data, web, client, queue, old, model) = await Here();
            using (File.OpenRead(model.Path)) { job = await Until(queue, queue.Update(old, now, Main(now)).Id, j => j.State == "Needs attention"); check(job.Detail.Contains("another program", StringComparison.Ordinal) && Read(old, one).AsSpan().SequenceEqual(first), "a file that another program has open stays, and Mason says why: " + job.Detail); }
            queue.Resume(job.Id); job = await Until(queue, job.Id, j => j.Terminal); check(Read(job, one).AsSpan().SequenceEqual(newer) && !Left(job), "Retry finishes it");
            await queue.DisposeAsync(); client.Dispose();
        }
        // ---- cancelled, deleted and damaged --------------------------------------------------------------------------
        {
            var (data, web, client, queue, old, model) = await Here(); web.Hold = new(); int mark = web.Asked.Count; var job = queue.Update(old, now, Main(now)); await Until(queue, job.Id, _ => web.Since(mark).Length > 0);
            queue.Pause(job.Id, true); job = await Until(queue, job.Id, j => j.Terminal);
            check(job.State == "Cancelled" && !Left(job) && Read(old, one).AsSpan().SequenceEqual(first) && Read(old, two).AsSpan().SequenceEqual(second) && ModelUpdates.Coming(model, queue.Snapshot()) == null, "a cancelled update leaves the model as it was");
            mark = web.Asked.Count; job = queue.Update(old, now, Main(now)); await Until(queue, job.Id, _ => web.Since(mark).Length > 0); Directory.Delete(old.Folder, true); queue.ForgetDeleted(); job = await Until(queue, job.Id, j => j.Terminal);
            check(job.State == "Cancelled" && !Directory.Exists(old.Folder), "deleting the model stops its update, so it doesn't come back");
            await queue.DisposeAsync(); client.Dispose(); (data, web, client, queue, old, model) = await Here(); mark = web.Asked.Count;
            File.WriteAllBytes(Path.Combine(old.Folder, two.Replace('/', '\\')), Bytes(9, second.Length)); job = await Until(queue, queue.Update(old, now, Main(now)).Id, j => j.Terminal || j.State == "Needs attention");
            check(job.State == "Ready in library" && Read(job, two).AsSpan().SequenceEqual(second) && job.Total == newer.Length + second.Length && web.Since(mark).Length == 2, "a part that is damaged here is fetched too, and counts");
            await queue.DisposeAsync(); client.Dispose();
        }
        // ---- closed while the two change places ----------------------------------------------------------------------
        {
            var (data, web, client, queue, old, model) = await Here(); queue.InUse = _ => true; var job = await Until(queue, queue.Update(old, now, Main(now)).Id, j => j.Waits); await queue.DisposeAsync();
            Directory.Move(job.Folder, job.Aside); // the old one is out, the new one isn't in
            await using (var again = new ModelDownloads(data, client))
            {
                check(Read(old, one).AsSpan().SequenceEqual(first) && again.Snapshot().Any(j => j.Id == old.Id) && !Directory.Exists(job.Aside), "closed in between, the version that was here is here again");
                again.Resume(job.Id); job = await Until(again, job.Id, j => j.Terminal); check(Read(job, one).AsSpan().SequenceEqual(newer) && !Left(job) && again.Snapshot().Length == 1, "and the update still finishes");
            }
            client.Dispose(); (data, web, client, queue, old, model) = await Here(); queue.InUse = _ => true; job = await Until(queue, queue.Update(old, now, Main(now)).Id, j => j.Waits); await queue.DisposeAsync();
            File.WriteAllText(Path.Combine(job.Folder, "mine.txt"), "mine"); Directory.Move(job.Folder, job.Aside); Directory.Move(job.Staging, job.Folder); int mark = web.Asked.Count; // in place, but not written down
            await using (var again = new ModelDownloads(data, client))
            {
                check(Read(job, one).AsSpan().SequenceEqual(newer) && File.Exists(Path.Combine(job.Folder, "mine.txt")) && !Directory.Exists(job.Aside), "closed right after, the old one is cleared away and a file of yours is kept");
                again.Resume(job.Id); job = await Until(again, job.Id, j => j.Terminal); check(job.State == "Ready in library" && again.Snapshot().Length == 1 && web.Asked.Count == mark && Read(job, two).AsSpan().SequenceEqual(second), "and it is finished without fetching anything");
            }
            client.Dispose();
        }
        // ---- the Hugging Face cache ----------------------------------------------------------------------------------
        {
            var cache = Path.Combine(area, "hub"); var before = Path.Combine(cache, "models--maker--Fox-35B-GGUF", "snapshots", new string('a', 40), "UD-IQ1_S"); Directory.CreateDirectory(before);
            File.WriteAllBytes(Path.Combine(before, Path.GetFileName(one)), first); File.WriteAllBytes(Path.Combine(before, Path.GetFileName(two)), second);
            var data = Path.Combine(area, "data-cache"); var web = new Hub(); Publish(web, true); using var client = new HubClient(() => "", web); await using var queue = new ModelDownloads(data, client, [cache]);
            var job = await Until(queue, queue.Enqueue(now, Main(now), Path.Combine(data, "Models")).Id, j => j.Terminal);
            check(Read(job, two).AsSpan().SequenceEqual(second) && !web.Since(0).Contains(Path.GetFileName(two)) && File.Exists(Path.Combine(before, Path.GetFileName(one))), "a part that is in an earlier version of the cache is copied instead of fetched, and the cache stays as it is");
        }
    }
}
