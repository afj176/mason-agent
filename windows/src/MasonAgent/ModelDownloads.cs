using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mason;

public sealed record DownloadSettings(string Folder, string ProtectedToken = "");
public sealed record ModelDownload
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Repository { get; init; } = "";
    public string Revision { get; init; } = "";
    public string Variant { get; init; } = "";
    public string Format { get; init; } = "";
    public string License { get; init; } = "";
    /// <summary>The Hugging Face card's pipeline_tag and tags at download time (older records have none).</summary>
    public string PipelineTag { get; init; } = "";
    public string[] Tags { get; init; } = [];
    public string StorageRoot { get; init; } = "";
    public HubFile[] Files { get; init; } = [];
    public string State { get; init; } = "Queued";
    public string Detail { get; init; } = "Waiting for a transfer slot";
    public long Received { get; init; }
    public double BytesPerSecond { get; init; }
    /// <summary>Why nothing arrives right now, and when Mason tries again: "Connection lost. Trying again in 8 seconds."
    /// It belongs to the moment, so it isn't saved.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string Notice { get; init; } = "";
    public string CurrentFile { get; init; } = "";
    public int VerifiedFiles { get; init; }
    public DateTimeOffset Created { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? Completed { get; init; }
    public DateTimeOffset? LastByteAt { get; init; }
    /// <summary>The file whose partial copy (<see cref="PartialSuffix"/>) is on disk, the strong ETag its bytes came with
    /// and the pinned revision they came from. A resume sends the ETag as If-Range and restarts the file from the
    /// beginning when the server, the ETag, the size or the revision says the remote file is no longer the same.</summary>
    public string ResumeFile { get; init; } = "";
    public string ResumeTag { get; init; } = "";
    public string ResumeRevision { get; init; } = "";
    /// <summary>A newer version of a download that is here: whose folder it takes, the paths of the version it takes the
    /// place of, and which of its files that version has already (docs/design/model-pages.md §7).</summary>
    public Guid? Home { get; init; }
    public string[] Former { get; init; } = [];
    public string[] Kept { get; init; } = [];
    /// <summary>It is all here, and the model it takes the place of is loaded.</summary>
    public const string WaitsDetail = "Downloaded. Mason puts it in place when you unload the model.";
    [System.Text.Json.Serialization.JsonIgnore] public bool Waits => Home != null && State == "Paused" && Detail == WaitsDetail;
    /// <summary>A file still arriving is kept beside where it will go, as "&lt;file&gt;.partial", and only takes its own
    /// name once its hash, over the whole file, matches.</summary>
    public const string PartialSuffix = ".partial";
    /// <summary>What is fetched: what the version before it has already doesn't count.</summary>
    public long Total => Files.Sum(f=>Kept.Contains(f.Path)?0:f.Size);
    public double Percent => Total == 0 ? 0 : Math.Clamp(Received * 100d / Total,0,100);
    public string Name => Repository.Split('/').Last();
    // Earlier releases saved downloads under "db-cowboy-" names. A download that already has such a folder keeps it,
    // so nothing on disk is orphaned; every new download uses the "mason-" names.
    static string? Existing(string path) => Directory.Exists(path) ? path : null;
    public static string FolderFor(string storageRoot, Guid id) => Existing(Path.Combine(storageRoot,"db-cowboy-"+id.ToString("N"))) ?? Path.Combine(storageRoot,"mason-"+id.ToString("N"));
    public string Folder => FolderFor(StorageRoot,Home??Id);
    public string Staging => Existing(Path.Combine(StorageRoot,ModelDiscovery.LegacyStagingFolder,Id.ToString("N"))) ?? Path.Combine(StorageRoot,ModelDiscovery.StagingFolder,Id.ToString("N"));
    /// <summary>Where the version before it stands while the two change places.</summary>
    public string Aside => Path.Combine(StorageRoot,ModelDiscovery.StagingFolder,Id.ToString("N")+"-old");
    public bool Active => State is "Downloading" or "Verifying files" or "Pausing";
    public bool Terminal => State is "Ready in library" or "Cancelled";
}

/// <summary>One durable queue per data directory, independent of page lifetime. Only verified bundles are published.</summary>
public sealed class ModelDownloads : IAsyncDisposable
{
    readonly object gate = new();
    readonly string statePath;
    readonly HubClient hub;
    readonly FileStream ownership;
    readonly List<ModelDownload> jobs;
    readonly string[] caches;
    CancellationTokenSource? current;
    Guid? currentId;
    string stopState = "Paused";
    Task worker = Task.CompletedTask;
    bool stopping;
    /// <summary>Only one Mason at a time looks after the downloads, and another one does.</summary>
    public sealed class DownloadsElsewhereException(Exception why):IOException("Another Mason window or terminal is looking after downloads. Use that one, or close it and open Mason again.",why);
    /// <summary>Says that the saved list could not be read, and under which name it is kept. Null when it could.</summary>
    public string? Lost { get; }
    /// <summary>How a second passes, and where the bytes go: tests put their own in.</summary>
    internal Func<TimeSpan,CancellationToken,Task> Sleep { get; init; } = Task.Delay;
    internal Func<Stream,Stream> Disk { get; init; } = stream=>stream;
    /// <summary>A connection that brings nothing for this long is taken for lost.</summary>
    internal TimeSpan Quiet { get; init; } = TimeSpan.FromSeconds(45);
    /// <summary>Whether a model in this folder is loaded: a newer version waits until it isn't.</summary>
    public Func<string,bool> InUse { get; set; } = _=>false;
    public ModelDownloads(string dataRoot, HubClient hub, IEnumerable<string>? cacheRoots = null)
    {
        this.hub = hub; Directory.CreateDirectory(dataRoot);
        try{ownership = new FileStream(Path.Combine(dataRoot,"downloads.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);}
        catch(IOException e)when((e.HResult&0xFFFF)is 32 or 33){throw new DownloadsElsewhereException(e);} // open in another program
        statePath = Path.Combine(dataRoot,"model-downloads.json");
        caches=(cacheRoots??[]).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        try
        {
            // The list is Mason's own: one that can't be read doesn't stop new downloads (docs/design/review-fixes.md §26).
            jobs=Mason.Code.CodeSavedFile.ReadOrPutAside<List<ModelDownload>>(statePath,out var aside)??[];
            if(aside!=null)Lost="The list of downloads could not be read. It is kept as "+aside+".";
            if(jobs.Count>500)throw new InvalidDataException("Download history is too large.");
            foreach(var j in jobs)Validate(j);
            if(jobs.Select(j=>j.Id).Distinct().Count()!=jobs.Count)throw new InvalidDataException("Duplicate download IDs.");
            for(int i=0;i<jobs.Count;i++)
            {
                var job=jobs[i];
                if(job.Active||job.State=="Queued")jobs[i]=job with{State="Paused",Detail="Interrupted by app closure · resume when ready",BytesPerSecond=0};
            }
            // Mason was closed while two versions changed places: the one that was here is here again.
            foreach(var j in jobs)if(j.Home!=null)try{Settle(j);}catch(Exception e)when(e is IOException or UnauthorizedAccessException or InvalidDataException){}
            // A finished download whose model was deleted since is not a download problem: the queue forgets it.
            // (Earlier releases turned it into "Needs attention" with Retry, so those records are forgotten too.)
            jobs.RemoveAll(Deleted);
            try{Persist();}
            catch(Exception e)when(e is IOException or UnauthorizedAccessException){throw new IOException("the list of downloads can't be saved: "+Path.GetFileName(statePath)+".",e);}
        }
        catch { ownership.Dispose(); throw; }
    }
    const string MissingDetail="Published files are missing or changed.";
    /// <summary>True for a finished download whose model folder or files are gone, on a drive that is still there (a
    /// drive that is unplugged keeps its downloads). Partial or failed transfers are never "deleted".</summary>
    public static bool Deleted(ModelDownload job)
    {
        bool finished=job.State=="Ready in library"||job.State=="Needs attention"&&job.Detail.StartsWith(MissingDetail,StringComparison.Ordinal);
        if(!finished)return false;
        try
        {
            if(Path.GetPathRoot(job.StorageRoot) is not {Length:>0} drive||!Directory.Exists(drive))return false;
            return job.Files.Any(f=>!File.Exists(HubFormat.Under(job.Folder,f.Path)));
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException){return false;}
    }
    /// <summary>Forgets finished downloads whose model was deleted (from the library or on disk). Running, paused or
    /// failed transfers stay.</summary>
    public int ForgetDeleted()
    {
        lock(gate)
        {
            var gone=jobs.Where(Deleted).ToArray();if(gone.Length==0)return 0;
            jobs.RemoveAll(j=>gone.Contains(j));Persist();
            // A newer version on its way to a deleted model isn't wanted any more.
            foreach(var j in jobs.Where(j=>j.Home!=null&&!j.Terminal&&gone.Any(g=>g.Folder.Equals(j.Folder,StringComparison.OrdinalIgnoreCase))).ToArray())Pause(j.Id,true);
            return gone.Length;
        }
    }
    static void Validate(ModelDownload j)
    {
        if(j==null||j.Files==null||j.Repository==null||j.Revision==null||j.StorageRoot==null||j.Variant==null||j.Files.Any(f=>f==null||f.Path==null||f.Hash==null))throw new InvalidDataException("Invalid saved download manifest. Existing state is preserved.");
        if(j.State is not("Queued" or "Downloading" or "Verifying files" or "Pausing" or "Paused" or "Needs attention" or "Ready in library" or "Cancelled"))throw new InvalidDataException("Unknown saved download state. Existing state is preserved.");
        HubFormat.Repo(j.Repository);
        if(j.Id==Guid.Empty||!Regex.IsMatch(j.Revision,"^[a-fA-F0-9]{40}$")||!Path.IsPathFullyQualified(j.StorageRoot)||j.Files.Length is 0 or > 10000||j.Variant.Length>250)throw new InvalidDataException("Invalid saved download manifest. Existing state is preserved.");
        if(j.Files.Select(f=>f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=j.Files.Length)throw new InvalidDataException("Conflicting file names.");
        foreach(var f in j.Files){HubFormat.Relative(f.Path);if(f.Size<0||!Regex.IsMatch(f.Hash,f.Lfs?"^[a-fA-F0-9]{64}$":"^[a-fA-F0-9]{40}$"))throw new InvalidDataException("Invalid saved integrity metadata.");}
        if(j.ResumeFile==null||j.ResumeTag==null||j.ResumeRevision==null||j.ResumeTag.Length>300||j.ResumeFile.Length>0&&!j.Files.Any(f=>f.Path==j.ResumeFile))throw new InvalidDataException("Invalid saved resume state.");
        if(j.Home==Guid.Empty||j.Former==null||j.Kept==null||j.Former.Length>10000||j.Kept.Any(k=>!j.Files.Any(f=>f.Path==k)))throw new InvalidDataException("Invalid saved update.");
        foreach(var former in j.Former)HubFormat.Relative(former);
        checked { _=j.Total; }
    }
    public ModelDownload[] Snapshot(){lock(gate)return jobs.Select(j=>j with{Files=j.Files.ToArray()}).ToArray();}
    public bool Busy{get{lock(gate)return !worker.IsCompleted;}}
    /// <summary>Fetches a newer version of <paramref name="old"/>, a finished download: only the files that changed. It takes the
    /// old one's folder once all of it is verified, so the model keeps its place and its settings.</summary>
    public ModelDownload Update(ModelDownload old,HubRepository repo,HubVariant variant)
    {
        lock(gate)
        {
            if(jobs.FirstOrDefault(j=>j.Home!=null&&!j.Terminal&&j.Folder.Equals(old.Folder,StringComparison.OrdinalIgnoreCase)) is {} coming)return coming;
            return Enqueue(repo,variant,old.StorageRoot,replaces:old);
        }
    }
    /// <summary>Goes on with what waited for a model to be unloaded.</summary>
    public void Unloaded()
    {
        ModelDownload[] ready;lock(gate){if(stopping)return;ready=jobs.Where(j=>j.Waits).ToArray();}
        foreach(var j in ready)if(!InUse(j.Folder))Resume(j.Id);
    }
    public ModelDownload Enqueue(HubRepository repo, HubVariant variant, string destination,Guid? reviewedId=null,ModelDownload? replaces=null)
    {
        var job=new ModelDownload{Id=reviewedId??Guid.NewGuid(),Repository=repo.Id,Revision=repo.Revision,Variant=variant.Name,Format=variant.Format,License=repo.License,PipelineTag=repo.PipelineTag,Tags=repo.Tags.ToArray(),StorageRoot=Path.GetFullPath(destination),Files=variant.Files.ToArray()};
        if(replaces!=null)job=job with{Home=replaces.Home??replaces.Id,Former=replaces.Files.Select(f=>f.Path).ToArray(),Kept=job.Files.Where(f=>replaces.Files.Any(o=>o.Path==f.Path&&o.Size==f.Size&&o.Hash==f.Hash)).Select(f=>f.Path).ToArray()};
        Validate(job);HubFormat.NoLinks(job.StorageRoot);
        lock(gate)
        {
            if(stopping)throw new InvalidOperationException("Downloads are shutting down.");
            jobs.RemoveAll(j=>j.Repository==job.Repository&&j.Revision==job.Revision&&j.Variant==job.Variant&&Deleted(j));
            var duplicate=jobs.FirstOrDefault(j=>j.Repository==job.Repository&&j.Revision==job.Revision&&j.Variant==job.Variant&&j.State!="Cancelled");
            if(duplicate!=null)return duplicate;
            if(jobs.Any(j=>j.Id==job.Id))throw new InvalidOperationException("This download review has already been used.");
            if(jobs.Count>=500)throw new InvalidOperationException("Download history limit reached.");
            jobs.Add(job);try{Persist();}catch{jobs.Remove(job);throw;}Pump();return job;
        }
    }
    public void Resume(Guid id)
    {
        lock(gate){if(stopping)throw new InvalidOperationException("Downloads are shutting down.");var j=Find(id);if(j.State is not("Paused" or "Needs attention"))return;Set(j with{State="Queued",Detail="Waiting for a transfer slot",BytesPerSecond=0},true);Pump();}
    }
    public void Pause(Guid id,bool cancel=false)
    {
        lock(gate)
        {
            var j=Find(id);if(j.Terminal)return;
            if(currentId==id){stopState=cancel?"Cancelled":"Paused";Set(j with{State="Pausing",Detail=cancel?"Stopping · the partial file will be deleted":"Stopping safely · partial files retained",BytesPerSecond=0,Notice=""},true);current?.Cancel();}
            else if(cancel)Set(j with{State="Cancelled",Detail=Discard(j),BytesPerSecond=0,ResumeFile="",ResumeTag="",ResumeRevision=""},true);
            else Set(j with{State="Paused",Detail="Partial files retained",BytesPerSecond=0},true);
        }
    }
    /// <summary>Cancel deletes what this download had fetched: its staging folder, partial files included. Published
    /// library folders are never touched.</summary>
    static string Discard(ModelDownload j)
    {
        try
        {
            if(j.Home!=null)Settle(j);
            if(Directory.Exists(j.Folder)&&!Directory.Exists(j.Staging))return "Download cancelled";
            if(Directory.Exists(j.Staging)){HubFormat.NoLinks(j.Staging);Directory.Delete(j.Staging,true);}
            return "Download cancelled · partial file deleted";
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException){return "Download cancelled · the partial file couldn't be deleted: "+j.Staging;}
    }
    ModelDownload Find(Guid id)=>jobs.First(j=>j.Id==id);
    void Set(ModelDownload j,bool persist=false)
    {
        int index=jobs.FindIndex(x=>x.Id==j.Id);
        var previous=jobs[index];
        jobs[index]=j;
        if(!persist)return;
        try{Persist();}
        catch{jobs[index]=previous;throw;}
    }
    void Persist()
    {
        var temporary=statePath+".tmp";
        using(var stream=new FileStream(temporary,FileMode.Create,FileAccess.Write,FileShare.None)){JsonSerializer.Serialize(stream,jobs,new JsonSerializerOptions{WriteIndented=true});stream.Flush(true);}
        Mason.Code.CodeSavedFile.Replace(temporary,statePath);
    }
    void Pump(){if(!stopping&&worker.IsCompleted)worker=Task.Run(Run);}
    async Task Run()
    {
        // While the list can't be saved the others wait. The next Resume or download that can be saved starts them again.
        bool unsaved=false;
        while(true)
        {
            ModelDownload job;CancellationToken ct;
            lock(gate)
            {
                if(stopping||unsaved||jobs.FirstOrDefault(j=>j.State=="Queued") is not {} next){worker=Task.CompletedTask;return;}
                job=next;current=new();ct=current.Token;currentId=job.Id;stopState="Paused";
                Set(job with{State="Downloading",Detail="Preparing pinned files",BytesPerSecond=0,LastByteAt=null,VerifiedFiles=0});
            }
            try { await Transfer(job,ct).ConfigureAwait(false); }
            catch(Exception e)
            {
                lock(gate)
                {
                    var state=ct.IsCancellationRequested?stopState:"Needs attention";
                    string detail=ct.IsCancellationRequested?(state=="Cancelled"?Discard(Find(job.Id)):"Partial files retained · resume when ready"):DownloadRetry.Stopped(e);
                    Set(state=="Cancelled"?Find(job.Id) with{State=state,Detail=detail,BytesPerSecond=0,Notice="",ResumeFile="",ResumeTag="",ResumeRevision=""}:Find(job.Id) with{State=state,Detail=detail,BytesPerSecond=0,Notice=""});
                    try{Persist();}catch(IOException){Set(Find(job.Id) with{State="Needs attention",Detail="Cannot save download state. Check free space and access to the app data folder. Partial files retained."});unsaved=true;}
                    catch(UnauthorizedAccessException){Set(Find(job.Id) with{State="Needs attention",Detail="Cannot save download state. Restore access to the app data folder. Partial files retained."});unsaved=true;}
                }
            }
            finally{lock(gate){current?.Dispose();current=null;currentId=null;}}
        }
    }
    async Task Transfer(ModelDownload job,CancellationToken ct)
    {
        HubFormat.NoLinks(job.StorageRoot);Directory.CreateDirectory(job.StorageRoot);
        // An update is always put together beside the version that is here, also when Mason was closed while it took its place.
        bool update=job.Home!=null,published=!update&&Directory.Exists(job.Folder);string work=published?job.Folder:job.Staging;
        HubFormat.NoLinks(work);Directory.CreateDirectory(work);
        long received=0,networkBytes=0;var clock=Stopwatch.StartNew();var saveClock=Stopwatch.StartNew();var said=DateTime.MinValue;
        void Progress(string file,long bytes)
        {
            lock(gate){var j=Find(job.Id);Set(j with{Received=bytes,CurrentFile=file,BytesPerSecond=networkBytes/Math.Max(.1,clock.Elapsed.TotalSeconds),LastByteAt=DateTimeOffset.UtcNow,Detail="Downloading pinned files",Notice=DateTime.UtcNow<said?j.Notice:""},saveClock.Elapsed.TotalSeconds>=3);if(saveClock.Elapsed.TotalSeconds>=3)saveClock.Restart();}
        }
        // The speed is that of the connection there is now, so a wait doesn't count.
        void Say(string notice,bool stays)
        {
            networkBytes=0;clock.Restart();said=stays?DateTime.UtcNow.AddSeconds(10):DateTime.MinValue;
            lock(gate)if(Find(job.Id) is {State:"Downloading"} j)Set(j with{BytesPerSecond=0,Notice=notice});
        }
        // Every file is hashed in full exactly once in this pass: a file already there by Verify, a cached copy before it
        // is copied, and a fetched file as it is written (a resume first hashes the bytes already on disk).
        var checkedNow=new HashSet<string>(StringComparer.Ordinal);
        foreach(var file in job.Files)
        {
            bool kept=job.Kept.Contains(file.Path);void Here(){checkedNow.Add(file.Path);if(!kept)received+=file.Size;Progress(file.Path,received);}
            ct.ThrowIfCancellationRequested();var path=HubFormat.Under(work,file.Path);var partial=path+ModelDownload.PartialSuffix;
            HubFormat.NoLinks(path);HubFormat.NoLinks(partial);Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if(File.Exists(path))
            {
                if(new FileInfo(path).Length==file.Size&&await Verify(path,file,ct).ConfigureAwait(false)){Here();continue;}
                if(published)throw new InvalidDataException("A published file has changed. Existing library files were preserved; choose a fresh download after inspecting storage.");
                // Earlier releases kept the partial under the file's own name. Its bytes become the partial; the resume
                // still hashes them, so a bad byte costs a restart of this one file, never a bad model.
                if(!File.Exists(partial))File.Move(path,partial);else File.Delete(path);
            }
            if(published)throw new InvalidDataException("A published file is missing or incomplete. Existing library files were preserved.");
            if(update&&!File.Exists(partial)&&await Reuse(HubFormat.Under(job.Folder,file.Path),file,path,true,ct).ConfigureAwait(false)){Here();continue;}
            // The version that is here should have had it, and has it damaged or not at all: it is fetched with the rest.
            if(kept){kept=false;lock(gate){var j=Find(job.Id);Set(j with{Kept=j.Kept.Where(k=>k!=file.Path).ToArray()},true);}}
            if(!File.Exists(partial)&&await ReuseCache(job,file,path,ct).ConfigureAwait(false)){Here();continue;}
            long before=received;
            try{await Fetch(job,file,path,partial,(bytes,network)=>{networkBytes+=network;Progress(file.Path,before+bytes);},Say,ct).ConfigureAwait(false);}
            catch(Exception e) when(DownloadRetry.DiskFull(e)){DownloadRetry.MakeRoom(partial);throw;}
            checkedNow.Add(file.Path);received+=file.Size;
        }
        lock(gate)Set(Find(job.Id) with{State="Verifying files",Received=Find(job.Id).Total,BytesPerSecond=0,Notice="",VerifiedFiles=0,Detail="Transfer complete · checking file integrity"},true);
        int verified=0;
        foreach(var file in job.Files)
        {
            var path=HubFormat.Under(work,file.Path);HubFormat.NoLinks(path);
            if(!checkedNow.Contains(file.Path)&&!await Verify(path,file,ct).ConfigureAwait(false))
            {
                if(!published)File.Delete(path);
                throw new InvalidDataException("Integrity check failed: "+file.Path+". Retry downloads this file again; other verified files are retained.");
            }
            lock(gate)Set(Find(job.Id) with{CurrentFile=file.Path,VerifiedFiles=++verified,Detail="Verified "+verified+" of "+job.Files.Length+" files"},true);
        }
        ct.ThrowIfCancellationRequested();
        if(update){TakePlace(job,work,ct);return;}
        if(!published){HubFormat.NoLinks(job.Folder);Directory.Move(work,job.Folder);}
        lock(gate){ct.ThrowIfCancellationRequested();Set(Find(job.Id) with{State="Ready in library",Detail="All selected files verified. Model has not been started.",Completed=DateTimeOffset.UtcNow,BytesPerSecond=0},true);}
    }
    /// <summary>The verified newer version changes places with the one that is here, folder for folder, so a model is never half
    /// of each. While the model is loaded it waits.</summary>
    void TakePlace(ModelDownload job,string work,CancellationToken ct)
    {
        string home=job.Folder;
        if(InUse(home)){lock(gate)Set(Find(job.Id) with{State="Paused",Detail=ModelDownload.WaitsDetail,BytesPerSecond=0},true);return;}
        Settle(job);HubFormat.NoLinks(home);
        // Under the lock: between the two moves the folder isn't there, and nobody may take the model for deleted.
        lock(gate)
        {
            bool had=Directory.Exists(home);
            if(had)try{Directory.Move(home,job.Aside);}
                catch(Exception e)when(e is IOException or UnauthorizedAccessException){throw new InvalidDataException("It is downloaded, but another program is using the model. Close that program, then retry.");}
            try{Directory.Move(work,home);}catch{if(had)Directory.Move(job.Aside,home);throw;}
        }
        // What can't be deleted now goes the next time Mason opens.
        try{Settle(job);}catch(Exception e)when(e is IOException or UnauthorizedAccessException){}
        lock(gate)
        {
            jobs.RemoveAll(j=>j.Id!=job.Id&&j.State=="Ready in library"&&j.Folder.Equals(home,StringComparison.OrdinalIgnoreCase));
            Set(Find(job.Id) with{State="Ready in library",Detail="All selected files verified. It took the place of the version before it.",Completed=DateTimeOffset.UtcNow,BytesPerSecond=0},true);
        }
    }
    /// <summary>Clears up after two versions changed places. The old one goes back when the new one never took its place. Otherwise
    /// it is deleted, and files in its folder that Mason didn't download stay in the folder.</summary>
    static void Settle(ModelDownload job)
    {
        string home=job.Folder,aside=job.Aside;if(!Directory.Exists(aside))return;HubFormat.NoLinks(aside);
        if(!Directory.Exists(home)){Directory.Move(aside,home);return;}
        foreach(var file in Directory.EnumerateFiles(aside,"*",new EnumerationOptions{RecurseSubdirectories=true,AttributesToSkip=FileAttributes.ReparsePoint}).ToArray())
        {
            var name=Path.GetRelativePath(aside,file);var path=name.Replace('\\','/');var target=Path.Combine(home,name);
            if(job.Former.Contains(path,StringComparer.OrdinalIgnoreCase))continue;
            // A file of the user's with the name of one of the new ones stays beside it.
            if(File.Exists(target)){if(SameContents(file,target))continue;string kept=target+".before-update";target=kept;for(int n=2;File.Exists(target);n++)target=kept+"-"+n;}
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);File.Move(file,target);
        }
        Directory.Delete(aside,true);
    }
    static bool SameContents(string one,string other)
    {
        if(new FileInfo(one).Length!=new FileInfo(other).Length)return false;
        using var a=File.OpenRead(one);using var b=File.OpenRead(other);byte[] x=new byte[1<<20],y=new byte[1<<20];
        while(true){int n=a.ReadAtLeast(x,x.Length,false),m=b.ReadAtLeast(y,y.Length,false);if(n!=m||!x.AsSpan(0,n).SequenceEqual(y.AsSpan(0,m)))return false;if(n==0)return true;}
    }
    /// <summary>Takes a file that is on this computer already, once its hash matches. On the same drive it can be the very same
    /// file under a second name, which takes no time and no room; otherwise it is copied.</summary>
    static async Task<bool> Reuse(string from,HubFile file,string target,bool link,CancellationToken ct)
    {
        if(!File.Exists(from))return false;
        try
        {
            if(!await Verify(from,file,ct).ConfigureAwait(false))return false;
            if(link&&CreateHardLinkW(target,from,0))return true;
            if(DiskSpace.Free(target) is {} free&&free<file.Size+16*1024*1024)throw new IOException("Not enough disk space. Free space on the destination drive, then retry. Partial files were retained.");
            try
            {
                await using var input=File.OpenRead(from);await using var output=new FileStream(target,FileMode.CreateNew,FileAccess.Write,FileShare.None,131072,true);
                await input.CopyToAsync(output,ct).ConfigureAwait(false);
            }
            catch{File.Delete(target);throw;}
            return true;
        }
        catch(UnauthorizedAccessException){return false;}
    }
    [System.Runtime.InteropServices.DllImport("kernel32.dll",CharSet=System.Runtime.InteropServices.CharSet.Unicode,SetLastError=true)]
    [return:System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    static extern bool CreateHardLinkW(string name,string existing,nint security);
    /// <summary>Fetches one file into "&lt;file&gt;.partial", going on with Range when part of it is already there. The
    /// hash runs over the bytes already on disk first and then over each new byte, so the check covers the whole file.
    /// A connection that breaks is asked for again after a wait (<see cref="DownloadRetry"/>), from where it stopped. When
    /// the server ignores Range, or the remote file isn't the one the partial came from (another ETag, another size,
    /// another pinned revision), the file starts over from byte 0 and says so. A resumed file whose hash doesn't match is
    /// fetched once more from the start before the download stops.</summary>
    async Task Fetch(ModelDownload job,HubFile file,string path,string partial,Action<long,long> progress,Action<string,bool> say,CancellationToken ct)
    {
        var url=HubClient.FileUrl(job.Repository,job.Revision,file.Path);
        void Forget(){lock(gate)Set(Find(job.Id) with{ResumeFile="",ResumeTag="",ResumeRevision=""},true);}
        IncrementalHash Fresh(){var h=IncrementalHash.CreateHash(file.Lfs?HashAlgorithmName.SHA256:HashAlgorithmName.SHA1);if(!file.Lfs)h.AppendData(Encoding.UTF8.GetBytes("blob "+file.Size+"\0"));return h;}
        for(int round=0;;round++)
        {
            bool continued,matches;
            await using(var output=Disk(new FileStream(partial,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.Read,131072,true)))
            {
                long here=output.Length;string tag;
                lock(gate)
                {
                    var saved=Find(job.Id);bool same=saved.ResumeFile==file.Path&&saved.ResumeRevision==job.Revision;
                    // Longer than the pinned file, or saved for another file or revision: not this file's bytes.
                    if(here>file.Size||here>0&&saved.ResumeFile.Length>0&&!same)here=0;
                    tag=here>0&&same?saved.ResumeTag:"";
                }
                if(DiskSpace.Free(path) is {} free&&free<file.Size-here+16*1024*1024)throw new IOException("Not enough disk space. Free space on the destination drive, then retry. Partial files were retained.");
                var hash=Fresh();
                try
                {
                    // The bytes from before the pause are part of the hash. They are read before the server is asked, so no
                    // connection waits for a large file to be read.
                    output.SetLength(here);output.Position=0;var buffer=new byte[131072];
                    for(long read=0;read<here;){int n=await output.ReadAsync(buffer.AsMemory(0,(int)Math.Min(buffer.Length,here-read)),ct).ConfigureAwait(false);if(n==0)throw new IOException("The partial file changed while it was being checked.");hash.AppendData(buffer,0,n);read+=n;}
                    output.Position=here;progress(here,0);continued=here>0;
                    var retry=new DownloadRetry();int restarts=0;
                    void StartOver(string why)
                    {
                        // A connection that keeps breaking and a server that can't go on would otherwise fetch the same bytes for ever.
                        if(++restarts>3)throw new IOException("The file had to start over too often. Retry when the connection is steady.");
                        hash.Dispose();hash=Fresh();output.SetLength(0);output.Position=0;here=0;tag="";continued=false;say(why,true);
                    }
                    while(here<file.Size)
                    {
                        long had=here;
                        try
                        {
                            using var response=await hub.Send(url,here,ct,tag.Length>0?tag:null).ConfigureAwait(false);
                            string etag=response.Headers.ETag is {IsWeak:false} strong?strong.Tag:"";
                            if(here>0)
                            {
                                var range=response.Content.Headers.ContentRange;bool changed=tag.Length>0&&etag.Length>0&&etag!=tag;
                                bool goesOn=response.StatusCode==HttpStatusCode.PartialContent&&range?.From==here&&range.To==file.Size-1&&range.Length==file.Size&&!changed;
                                if(!goesOn)
                                {
                                    // 200 is the whole file (Range ignored, or If-Range saw a change): it is written from byte 0. A 206
                                    // that doesn't line up with the partial is dropped and the whole file asked for instead.
                                    StartOver(changed||response.StatusCode==HttpStatusCode.PartialContent&&range?.Length!=file.Size?DownloadRetry.Changed:DownloadRetry.NotContinued);had=0;
                                    if(response.StatusCode!=HttpStatusCode.OK)continue;
                                }
                            }
                            else if(response.StatusCode==HttpStatusCode.PartialContent)throw new InvalidDataException("Server returned a byte range that wasn't asked for. Download stopped.");
                            if(here==0||etag.Length>0)tag=etag;
                            lock(gate)Set(Find(job.Id) with{ResumeFile=file.Path,ResumeTag=tag,ResumeRevision=job.Revision},true);
                            await using var input=await Online(()=>response.Content.ReadAsStreamAsync(ct),ct).ConfigureAwait(false);
                            while(true)
                            {
                                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(Quiet);
                                int count=await Online(()=>input.ReadAsync(buffer,timeout.Token).AsTask(),ct).ConfigureAwait(false);if(count==0)break;
                                if(here+count>file.Size)throw new InvalidDataException("File exceeds the pinned size. Download stopped.");
                                await output.WriteAsync(buffer.AsMemory(0,count),ct).ConfigureAwait(false);hash.AppendData(buffer,0,count);here+=count;progress(here,count);
                            }
                            if(here<file.Size)throw new ConnectionLostException();
                        }
                        catch(HubRangeException) when(here>0){StartOver(DownloadRetry.Changed);}
                        catch(Exception e) when(!ct.IsCancellationRequested)
                        {
                            if(here>had)retry.Arrived();
                            if(retry.Next(e) is not {} next)throw;
                            for(int left=(int)next.Wait.TotalSeconds;left>0;left--){say(DownloadRetry.Line(next.What,left),false);await Sleep(TimeSpan.FromSeconds(1),ct).ConfigureAwait(false);}
                            say(DownloadRetry.Line(next.What,0),false);
                        }
                    }
                    await output.FlushAsync(ct).ConfigureAwait(false);
                    matches=Convert.ToHexString(hash.GetHashAndReset()).Equals(file.Hash,StringComparison.OrdinalIgnoreCase);
                }
                finally{hash.Dispose();}
            }
            if(matches){File.Move(partial,path,false);Forget();return;}
            File.Delete(partial);Forget();
            if(continued&&round==0)continue;
            throw new InvalidDataException("Integrity check failed: "+file.Path+". Retry downloads this file again; other verified files are retained.");
        }
    }
    /// <summary>Reads from the network: whatever goes wrong here is the connection, not the disk.</summary>
    static async Task<T> Online<T>(Func<Task<T>> read,CancellationToken ct)
    {
        try{return await read().ConfigureAwait(false);}
        catch(Exception e) when(!ct.IsCancellationRequested&&e is IOException or HttpRequestException or OperationCanceledException){throw new ConnectionLostException(e);}
    }
    async Task<bool> ReuseCache(ModelDownload job,HubFile file,string target,CancellationToken ct)
    {
        foreach(var cache in caches)
        {
            var repo=Path.Combine(cache,"models--"+job.Repository.Replace("/","--"));
            var candidates=new List<string>{HubFormat.Under(Path.Combine(repo,"snapshots",job.Revision),file.Path),Path.Combine(repo,"blobs",file.Hash)};
            // Without links the cache keeps whole files under each version: one that didn't change is in an earlier one.
            try{if(Directory.Exists(Path.Combine(repo,"snapshots")))candidates.AddRange(Directory.EnumerateDirectories(Path.Combine(repo,"snapshots")).Select(version=>HubFormat.Under(version,file.Path)));}
            catch(Exception e)when(e is IOException or UnauthorizedAccessException){}
            foreach(var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))if(await Reuse(candidate,file,target,false,ct).ConfigureAwait(false))return true;
        }
        return false;
    }
    public static async Task<bool> Verify(string path,HubFile file,CancellationToken ct)
    {
        await using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,131072,true);
        if(stream.Length!=file.Size)return false;
        using var hash=IncrementalHash.CreateHash(file.Lfs?HashAlgorithmName.SHA256:HashAlgorithmName.SHA1);
        if(!file.Lfs)hash.AppendData(Encoding.UTF8.GetBytes("blob "+file.Size+"\0"));
        var buffer=new byte[131072];int count;
        while((count=await stream.ReadAsync(buffer,ct).ConfigureAwait(false))>0)hash.AppendData(buffer,0,count);
        return Convert.ToHexString(hash.GetHashAndReset()).Equals(file.Hash,StringComparison.OrdinalIgnoreCase);
    }
    public async ValueTask DisposeAsync()
    {
        Task pending;lock(gate){stopping=true;stopState="Paused";current?.Cancel();pending=worker;}
        try{await pending.ConfigureAwait(false);}finally{ownership.Dispose();}
    }
}
