using System.Diagnostics;
using System.Text.Json;

namespace Mason.Code;

public sealed record TerminalLaunch(string Executable,string[] Arguments,string Directory);
public sealed record TerminalLine(string? Text);
public sealed record TaskModelConnection(string Endpoint,string Model,string ProtectedKey,Guid? Lifetime);
/// <summary>The model a background run uses, and how much it thinks.</summary>
public sealed record TaskModelOptions(TaskModelConnection Main,string Reasoning);
/// <param name="Project">B2: the project the run belongs to when <paramref name="Workspace"/> is its worktree.</param>
/// <param name="Branch">The worktree's branch (mason/SLUG), or null for a run in the project folder.</param>
/// <param name="Origin">The snapshot the worktree started from, which its changes are compared with.</param>
/// <param name="Warning">Said with the run when it edits the project folder directly.</param>
public sealed record LocalTaskSpec(Guid Id, string Workspace, string Prompt, string Endpoint, string Model, CodePermission Permission, Guid? ModelLifetime = null, TerminalLaunch? Terminal = null, TaskModelOptions? Models = null,
    string? Project = null, string? Branch = null, ExperimentOrigin? Origin = null, string? Title = null, string? Warning = null, string? Schedule = null, Guid? Connection = null)
{
    /// <summary>The project folder this run is listed under.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string Home => Project ?? Workspace;
    [System.Text.Json.Serialization.JsonIgnore] public string Name => Title ?? CodeBackground.Title(Prompt);
}
public sealed record TaskDecision(Guid Id, CodeApproval Approval);
/// <summary>A client's answer to a background approval: allow or not, and for a question with choices, which one; -1 when none was picked.</summary>
public sealed record TaskAnswer(bool Allow, int Chosen = -1);
public sealed record LocalTaskStatus(string State, string Detail, int Pid, long Started, Guid? Session = null, TaskDecision? Decision = null,
    int Step = 0, int Caught = 0, int Files = 0, string? Ending = null, bool GpuWait = false, string? WaitingFor = null)
{
    public bool Active => State is "Starting" or "Running" or "Waiting for approval";
}

/// <summary>The detached worker is the sole journal writer. Clients submit one decision for a particular prompt.</summary>
public sealed class LocalTasks
{
    readonly string root;
    public LocalTasks(string profile) { Profile = Path.GetFullPath(profile); root = Path.Combine(Profile, "background-tasks"); }
    /// <summary>Mason's data folder, which the runs' worktrees and workspace snapshots are kept under too.</summary>
    public string Profile { get; }
    string Folder(Guid id) => Path.Combine(root, id.ToString("N"));
    public string Journal(Guid id) => Path.Combine(Folder(id), "run");
    static T Read<T>(string path)
    {
        using var stream = OpenRead(path);
        if (stream.Length > 2 * 1024 * 1024) throw new InvalidDataException("Invalid task record.");
        return JsonSerializer.Deserialize<T>(stream) ?? throw new InvalidDataException("Missing task record.");
    }
    /// <summary>Opens a task record to read, retrying briefly while a writer is replacing it.</summary>
    static FileStream OpenRead(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete); }
            catch (Exception e) when (attempt < 40 && e is UnauthorizedAccessException or IOException && e is not FileNotFoundException && e is not DirectoryNotFoundException)
            { Thread.Sleep(50); }
        }
    }
    static void Write<T>(string target, T data, bool replace)
    {
        string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            using (var stream = new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            { JsonSerializer.Serialize(stream, data); stream.Flush(true); }
            // Windows refuses to replace a file for a moment while another process has it open (a client reading
            // status.json, or a virus scanner opening the new file). That is transient, so retry for up to two
            // seconds instead of failing the task.
            for (int attempt = 0; ; attempt++)
            {
                try { File.Move(temp,target,replace); break; }
                catch (Exception e) when (replace && attempt < 40 && e is UnauthorizedAccessException or IOException && e is not FileNotFoundException && e is not DirectoryNotFoundException)
                { Thread.Sleep(50); }
            }
        } finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    public LocalTaskSpec Spec(Guid id) => Read<LocalTaskSpec>(Path.Combine(Folder(id),"request.json"));
    /// <summary>The user deleted the run's session, so it isn't listed again. The run keeps its place in /bg, and its files.</summary>
    public void SessionDeleted(Guid id) { if (Directory.Exists(Folder(id))) File.WriteAllText(Path.Combine(Folder(id),"session-deleted"), ""); }
    public bool IsSessionDeleted(Guid id) => File.Exists(Path.Combine(Folder(id),"session-deleted"));
    public void ForgetKeys(LocalTaskSpec spec)
    {
        if(spec.Models is not {} options)return;
        Write(Path.Combine(Folder(spec.Id),"request.json"),spec with {Models=options with {Main=options.Main with{ProtectedKey=""}}},true);
    }
    public LocalTaskStatus Status(Guid id)
    {
        var result = Read<LocalTaskStatus>(Path.Combine(Folder(id),"status.json"));
        if (!result.Active || result.Pid == 0) return result;
        try {
            using var process = Process.GetProcessById(result.Pid);
            if (!process.HasExited && process.StartTime.ToUniversalTime().Ticks == result.Started) return result;
        } catch (ArgumentException) { } catch (InvalidOperationException) { }
        return result with {State="Interrupted", Detail="The worker exited. Its journal is retained. Tools were not replayed.", Decision=null};
    }
    public void Update(Guid id, LocalTaskStatus status) => Write(Path.Combine(Folder(id),"status.json"),status,true);
    public IEnumerable<Guid> All(string workspace) => Everything().Where(Readable).Where(id => { var spec = Spec(id); return string.Equals(spec.Home,workspace,StringComparison.OrdinalIgnoreCase) || string.Equals(spec.Workspace,workspace,StringComparison.OrdinalIgnoreCase); }).ToArray();
    /// <summary>A record that can't be read is left out where runs are listed, so the others still show.</summary>
    public bool Readable(Guid id)
    {
        try { Spec(id); Status(id); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) { return false; }
    }
    /// <summary>Every task in the profile that has a status, except the ones the user discarded.</summary>
    public IEnumerable<Guid> Everything() => Directory.Exists(root) ? Directory.EnumerateDirectories(root)
        .Select(Path.GetFileName).Where(x => Guid.TryParseExact(x,"N",out _)).Select(x => Guid.Parse(x!))
        .Where(id => File.Exists(Path.Combine(Folder(id),"status.json")) && File.Exists(Path.Combine(Folder(id),"request.json")) && !File.Exists(Path.Combine(Folder(id),"hidden.json"))).ToArray() : [];
    /// <summary>Leaves a finished task out of every list (after Discard). Its records stay on disk.</summary>
    public void Hide(Guid id) { if (Status(id).Active) throw new InvalidOperationException("Stop the run before discarding it."); Write(Path.Combine(Folder(id),"hidden.json"),true,true); }

    public Guid Start(string executable, string workspace, string prompt, string endpoint, string model, CodePermission permission, Guid? modelLifetime = null, TerminalLaunch? terminal = null, TaskModelOptions? models = null,
        BackgroundPlace? place = null, string? schedule = null, Guid? connection = null)
    {
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable)) throw new FileNotFoundException("The installed mason CLI is required.",executable);
        var scope = new CodeWorkspace(workspace);
        if (CodePaths.Contains(scope.Root,root) || CodePaths.Contains(root,scope.Root)) throw new ArgumentException("Task storage and workspace must be separate.");
        if (string.IsNullOrWhiteSpace(prompt) || prompt.Length>16000 || string.IsNullOrWhiteSpace(model) || model.Length>256)
            throw new ArgumentException("Enter a task up to 16,000 characters and a local model.");
        if(terminal!=null){if(permission!=CodePermission.Auto || terminal.Arguments.Length>40 || terminal.Arguments.Any(a=>a.Length>4000))throw new ArgumentException("A terminal requires Auto and bounded arguments.");scope.Resolve(terminal.Directory,true);}
        var id = Guid.NewGuid();
        Directory.CreateDirectory(Folder(id));
        Write(Path.Combine(Folder(id),"request.json"),new LocalTaskSpec(id,scope.Root,prompt,endpoint,model,permission,modelLifetime,terminal,models,
            place?.Project,place?.Branch,place?.Origin,CodeBackground.Title(prompt),place?.Warning,schedule,connection),false);
        string[] arguments=["task-worker","--id",id.ToString(),"--task-home",Path.GetDirectoryName(root)!];
        // Publish the initial identity before releasing the worker to claim the request.
        using var launch = new FileStream(Path.Combine(Folder(id),"launch.lock"),FileMode.CreateNew,FileAccess.Write,FileShare.None);
        try {
            using var child=CodeCommand.StartDetachedWorker(executable,arguments);
            Update(id,new("Starting","Opening journal",child.Id,child.StartTime.ToUniversalTime().Ticks));
            return id;
        } catch (Exception e) { Update(id,new("Failed",e.Message,0,0)); throw; }
    }
    /// <summary>Records a run's request with a "Starting" status and no worker process, for a worker that runs in this
    /// process (the checks drive <see cref="BackgroundWorker"/> this way).</summary>
    public Guid Register(string workspace, string prompt, string model, CodePermission permission, BackgroundPlace? place = null)
    {
        var scope = new CodeWorkspace(workspace);
        var id = Guid.NewGuid();
        Directory.CreateDirectory(Folder(id));
        Write(Path.Combine(Folder(id),"request.json"),new LocalTaskSpec(id,scope.Root,prompt,"http://127.0.0.1:1/",model,permission,Project:place?.Project,Branch:place?.Branch,Origin:place?.Origin,Title:CodeBackground.Title(prompt),Warning:place?.Warning),false);
        Update(id,new("Starting","Opening journal",0,DateTime.UtcNow.Ticks));
        return id;
    }
    public async Task<FileStream> Claim(Guid id, CancellationToken token)
    {
        for(int attempt=0;;attempt++) {
            token.ThrowIfCancellationRequested();
            try { using var gate=File.Open(Path.Combine(Folder(id),"launch.lock"),FileMode.Open,FileAccess.Read,FileShare.Read); break; }
            catch(IOException) when(attempt<100) {await Task.Delay(50,token);}
        }
        var lease = new FileStream(Path.Combine(Folder(id),"worker.lock"),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);
        try {
            var status=Status(id);
            if(status.Pid!=Environment.ProcessId || status.State!="Starting") throw new InvalidOperationException("This worker does not own the task.");
            return lease;
        } catch { lease.Dispose(); throw; }
    }
    public void Decide(Guid task, Guid request, bool allow, int chosen = -1)
    {
        var state=Status(task);
        if (state.State!="Waiting for approval" || state.Decision?.Id!=request) throw new InvalidOperationException("The selected approval is no longer pending.");
        var choices=state.Decision.Approval.Choices;
        if (chosen>=choices.Count || chosen<-1 || chosen>=0 && choices.Count==0) throw new ArgumentException("Choose one of the offered answers.");
        // The choice decides: only the last choice (Keep blocked) declines.
        if (chosen>=0) allow=chosen<choices.Count-1;
        Write(Path.Combine(Folder(task),"decision-"+request.ToString("N")+".json"),new TaskAnswer(allow,chosen),false);
    }
    public async Task<bool> AwaitDecision(Guid task, Guid request, CancellationToken token) => (await AwaitAnswer(task, request, token)).Allow;
    /// <summary>The answer, read from its decision file; a file from an older Mason holds a bare true or false.</summary>
    public async Task<TaskAnswer> AwaitAnswer(Guid task, Guid request, CancellationToken token)
    {
        var path=Path.Combine(Folder(task),"decision-"+request.ToString("N")+".json");
        while(!File.Exists(path)) await Task.Delay(200,token);
        token.ThrowIfCancellationRequested();
        var said=Read<JsonElement>(path);
        return said.ValueKind is JsonValueKind.True or JsonValueKind.False ? new(said.GetBoolean()) : said.Deserialize<TaskAnswer>() ?? new(false);
    }
    public void SendLine(Guid id,string? line)
    {
        if(Spec(id).Terminal==null || !Status(id).Active)throw new InvalidOperationException("Select an active terminal.");
        if(line!=null && (line.Length>4000 || line.IndexOfAny(['\r','\n','\0'])>=0))throw new ArgumentException("Send a single terminal input line.");
        string folder=Path.Combine(Folder(id),"input");Directory.CreateDirectory(folder);
        if(Directory.EnumerateFiles(folder,"*.json").Take(64).Count()>=64)throw new InvalidOperationException("The input queue is full.");
        Write(Path.Combine(folder,DateTime.UtcNow.ToString("yyyyMMddHHmmssfffffff")+"-"+Guid.NewGuid().ToString("N")+".json"),new TerminalLine(line),false);
    }
    public async Task<CodeCommandResult> Terminal(Guid id,LocalTaskSpec spec,CancellationToken token)
    {
        var command=spec.Terminal??throw new InvalidDataException("This task has no terminal.");
        if(spec.Permission!=CodePermission.Auto)throw new UnauthorizedAccessException("Terminal requires Auto.");
        var scope=new CodeWorkspace(spec.Workspace);using var input=new CodeTerminalInput();
        var folder=Path.Combine(Folder(id),"input");Directory.CreateDirectory(folder);
        Func<string>? tail=null;string previous="";
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(token);
        var run=CodeCommand.Run(CodeCommand.ResolveExecutable(command.Executable,scope.Root),command.Arguments,scope.Resolve(command.Directory,true),
            lifetime.Token,timeout:TimeSpan.FromMinutes(30),observeLog:read=>Volatile.Write(ref tail,read),terminal:input);
        try {
            while(!run.IsCompleted) {
                token.ThrowIfCancellationRequested();
                foreach(var file in Directory.EnumerateFiles(folder,"*.json").Order(StringComparer.Ordinal)) {
                    var item=Read<TerminalLine>(file);
                    if(item.Text==null)input.Eof();else if(!input.TrySend(item.Text))break;
                    File.Delete(file);
                }
                var output=Volatile.Read(ref tail)?.Invoke()??"";
                if(output!=previous){Event(id,"terminal.output",output[^Math.Min(8000,output.Length)..]);previous=output;}
                await Task.WhenAny(run,Task.Delay(180,token));
            }
            var result=await run;Event(id,"terminal.exit",new{result.ExitCode,result.Truncated,output=result.Output[^Math.Min(8000,result.Output.Length)..]});return result;
        } finally {lifetime.Cancel();try{await run;}catch(Exception) when(run.IsCanceled||run.IsFaulted){}}
    }
    public void Cancel(Guid id)
    {
        if (!Status(id).Active) return;
        Write(Path.Combine(Folder(id),"cancel.json"),true,true);
    }
    public async Task WatchCancellation(Guid id,CancellationTokenSource source)
    {
        try { while (!source.IsCancellationRequested && !File.Exists(Path.Combine(Folder(id),"cancel.json"))) await Task.Delay(200,source.Token); }
        catch (OperationCanceledException) when(source.IsCancellationRequested) {}
        source.Cancel();
    }
    public void Event(Guid id,string type,object detail)
    {
        string line=JsonSerializer.Serialize(new{at=DateTimeOffset.UtcNow,type,detail});
        using var stream=new FileStream(Path.Combine(Folder(id),"events.jsonl"),FileMode.Append,FileAccess.Write,FileShare.ReadWrite);
        using var writer=new StreamWriter(stream);
        writer.WriteLine(line);
    }
    public string[] Tail(Guid id)
    {
        string path=Path.Combine(Folder(id),"events.jsonl");
        if (!File.Exists(path)) return [];
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite);
        bool partial=stream.Length>65536;
        if(partial)stream.Seek(-65536,SeekOrigin.End);
        using var reader=new StreamReader(stream);
        if(partial)reader.ReadLine();
        var content=reader.ReadToEnd();
        int complete=content.LastIndexOf('\n');
        return complete<0?[]:content[..complete].Split('\n',StringSplitOptions.RemoveEmptyEntries).TakeLast(40).ToArray();
    }
}
