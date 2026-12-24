using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mason.Code;

internal sealed record ProjectWorkflow(string Executable,string[] Arguments,string Directory=".",bool BeforeVerify=false,string[]? Events=null);
internal sealed record ProjectWorkflows(Dictionary<string,ProjectWorkflow> Workflows)
{
    const string Name="mason.workflows.json";
    static readonly JsonSerializerOptions Loose=new(){PropertyNameCaseInsensitive=true};
    sealed record Manifest(int Version,Dictionary<string,JsonElement>? Workflows);
    /// <summary>The project's workflows, or words for the user about what is wrong with their file.</summary>
    internal static ProjectWorkflows Load(CodeWorkspace scope)
    {
        if(!File.Exists(scope.Resolve(Name)))return new([]);
        var text=scope.Read(Name).Content; Manifest? listed;
        try{using var _=JsonDocument.Parse(text);}
        catch(JsonException e){throw new InvalidDataException($"Line {(e.LineNumber??0)+1} of {Name} is not valid JSON.");}
        try{listed=JsonSerializer.Deserialize<Manifest>(text,Loose);}catch(JsonException){listed=null;}
        if(listed is not {Version:1,Workflows.Count:<=24})throw new InvalidDataException(Name+" must be version 1 with at most 24 workflows.");
        var found=new Dictionary<string,ProjectWorkflow>();
        foreach(var (name,written) in listed.Workflows){
            ProjectWorkflow? flow;
            try{flow=written.Deserialize<ProjectWorkflow>(Loose);}catch(JsonException){flow=null;}
            var shown=name.Length>60?name[..60]+"…":name;
            if(!Regex.IsMatch(name,@"\A[a-zA-Z][\w-]{0,49}\z")||flow is null||string.IsNullOrWhiteSpace(flow.Executable)||flow.Arguments is {Length:>40}||flow.Arguments?.Any(a=>a==null||a.Length>4000)==true)
                throw new InvalidDataException($"The workflow {shown} in {Name} is not valid.");
            if(flow.Events?.Any(e=>e is not ("afterPlan" or "afterEdit" or "beforeVerify"))==true)throw new InvalidDataException($"The workflow {shown} in {Name} names an event other than afterPlan, afterEdit or beforeVerify.");
            flow=flow with{Arguments=flow.Arguments??[],Directory=flow.Directory??"."};
            try{scope.Resolve(flow.Directory,true);}
            catch(Exception e)when(e is not OperationCanceledException){throw new InvalidDataException($"The workflow {shown} in {Name} runs in a folder that is not in this project.");}
            found[name]=flow;
        }
        return new(found);
    }
}

internal sealed class CodeRunServices(CodeWorkspace scope,CancellationToken lifetime,Dictionary<string,string> unverified,string? settingsRoot=null):IAsyncDisposable
{
    sealed class Job(CancellationTokenSource stop,string key)
    {
        public CancellationTokenSource Stop {get;}=stop;
        public Task<CodeCommandResult> Task {get;set;}=null!;
        public Func<string>? Tail;
        public bool Collected;
        public string Key {get;}=key;
    }
    readonly Dictionary<string,Job> jobs=[];
    /// <summary>This request's hooks (docs/design/harness-parity.md §12).</summary>
    public CodeHookRun? Hooks {get;set;}
    /// <summary>Hosts of HTTPS MCP servers the user let this request talk to (§11).</summary>
    public HashSet<string> McpHosts {get;}=new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The language servers this request has started.</summary>
    public CodeLanguageSessions Languages {get;}=new();
    readonly Lazy<(ProjectWorkflows Found,string? Problem)> manifest=new(()=>{
        try{return (ProjectWorkflows.Load(scope),null);}
        catch(Exception e)when(e is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException){return (new([]),"This project's workflows were left out. "+e.Message);}
    });
    public ProjectWorkflows Workflows=>manifest.Value.Found;
    /// <summary>Why the project's workflows are left out: their file can't be read (docs/design/review-fixes.md §7).</summary>
    public string? WorkflowsProblem=>manifest.Value.Problem;
    public string Start(string executable,string[] arguments,string directory)
    {
        if(jobs.Count>=24||jobs.Values.Count(j=>!j.Task.IsCompleted)>=3)throw new InvalidOperationException("Background job limit reached.");
        (var resolved,arguments)=CodeCommand.ResolveCommand(executable,arguments,scope.Root);
        var working=scope.Resolve(directory,true);
        if(arguments.Length>40||arguments.Any(a=>a.Length>4000))throw new ArgumentException("Invalid job arguments.");
        var key=JsonSerializer.Serialize(new{executable=resolved,arguments,directory=working});
        if(jobs.Values.Any(j=>j.Key==key&&!j.Collected))throw new InvalidOperationException("Collect the existing job before starting the same command.");
        var job=new Job(CancellationTokenSource.CreateLinkedTokenSource(lifetime),key);
        unverified.TryAdd(key,"Outcome pending");
        string id=Guid.NewGuid().ToString("N");
        job.Task=CodeCommand.Run(resolved,arguments,working,job.Stop.Token,timeout:TimeSpan.FromMinutes(30),observeLog:tail=>Volatile.Write(ref job.Tail,tail));
        jobs.Add(id,job);
        return id;
    }
    public async Task<CodeToolResult> Observe(string id,bool stop,int waitMs,CancellationToken ct)
    {
        if(!jobs.TryGetValue(id,out var job))throw new ArgumentException("Unknown job for this run.");
        if(waitMs is <0 or >10000)throw new ArgumentException("Wait must be between 0 and 10000 ms.");
        if(stop)job.Stop.Cancel();
        if(!stop && !job.Task.IsCompleted && waitMs>0)await Task.WhenAny(job.Task,Task.Delay(waitMs,ct));
        ct.ThrowIfCancellationRequested();
        if(!stop&&!job.Task.IsCompleted)return new(JsonSerializer.Serialize(new{id,state="Running",output=Volatile.Read(ref job.Tail)?.Invoke()??""}));
        job.Collected=true;
        try{
            var result=await job.Task;
            if(result.ExitCode==0)unverified.Remove(job.Key);
            else unverified[job.Key]="Command failed";
            return new(JsonSerializer.Serialize(new{id,state=result.TimedOut?"Stopped":"Exited",result.ExitCode,result.Output,result.Truncated}),Failed:result.ExitCode!=0);
        }catch(OperationCanceledException)when(job.Stop.IsCancellationRequested&&!ct.IsCancellationRequested){if(unverified.GetValueOrDefault(job.Key)=="Outcome pending")unverified.Remove(job.Key);return new(JsonSerializer.Serialize(new{id,state="Stopped"}));}
    }
    public bool NeedsCollection=>jobs.Values.Any(j=>!j.Collected);
    /// <summary>A job is at work, so files can change between two steps without the user.</summary>
    public bool Working=>jobs.Values.Any(j=>!j.Task.IsCompleted);
    public CodeRepositoryMap Map { get; } = CodeRepositoryMap.For(scope);
    public CodeRepositorySearch Search {get;}=new(scope);
    public int WorkerCalls {get;set;}
    public HashSet<string> Enabled {get;}=new(StringComparer.Ordinal);
    /// <summary>Every skill for this project, hidden and switched-off ones included. Read fresh on every use, so a
    /// bundle or skill switched off during a run is gone from that run at once.</summary>
    public IReadOnlyList<CodeSkill> SkillList=>CodeSkills.List(settingsRoot,scope.Root);
    /// <summary>The skills the agent may read: not hidden, not switched off.</summary>
    public string[] Skills=>SkillList.Where(s=>!s.Hidden&&s.Enabled).Select(s=>s.Name).ToArray();
    public string Skill(string name)=>CodeSkills.Read(SkillList,name);
    /// <summary>Hosts allowed in this request, which are not asked about again. A "no" is in <see cref="CodeRunAnswers"/>.</summary>
    public HashSet<string> WebAllowed {get;}=new(StringComparer.Ordinal);
    public void Enable(string group,CodeSession session)
    {
        bool auto=session.Mode=="build" && session.Permission >= CodePermission.Auto;
        string[] tools=group switch{
            // harness-like-codex-claude.md §3: find_symbol, offered always, does what repository_map and inspect_symbol did.
            "code" when session.Mode=="build" && session.Permission!=CodePermission.ReadOnly && session.EditScope==null=>["git_status","delegate_readonly","delegate_task"],
            "code"=>["git_status","delegate_readonly"],
            "docs"=>["read_documentation"],
            "workflows"=>auto?["read_skill","run_workflow"]:["read_skill"],
            "jobs" when auto=>["start_job","poll_job","stop_job","start_terminal","terminal_input","terminal_status","terminal_stop"],
            "browser" when auto=>["browse_page"],
            // design-tools.md §3: looking at a frame changes nothing, so the Design group loads at every level.
            CodeDesignTools.Group=>[CodeDesignTools.ViewTool],
            "mcp" when auto=>["mcp_tools","mcp_call","mcp_resources","mcp_read"],
            // Reading the web changes nothing here, so it is offered in every mode; every new host still asks.
            "web" when CodeNetworkSettings.WebOffered(session)=>["web_fetch","web_search"],
            "web"=>throw new UnauthorizedAccessException("This session has no internet. The user can turn it on with /network ask."),
            _=>throw new UnauthorizedAccessException("This capability isn't available at this access level.")
        };
        Enabled.UnionWith(tools);
    }
    /// <summary>How long a workflow may run; checks make it short.</summary>
    internal static TimeSpan WorkflowLimit {get;set;}=TimeSpan.FromSeconds(CodeCommand.DefaultTimeoutSeconds);
    public Task<CodeCommandResult> Workflow(string name,CancellationToken ct)
    {
        if(!Workflows.Workflows.TryGetValue(name,out var flow))throw new ArgumentException(WorkflowsProblem??"Unknown project workflow.");
        return CodeCommand.Run(CodeCommand.ResolveExecutable(flow.Executable,scope.Root),flow.Arguments,scope.Resolve(flow.Directory,true),ct,WorkflowLimit);
    }
    public async ValueTask DisposeAsync()
    {
        Search.Dispose();
        await Languages.DisposeAsync();
        foreach(var job in jobs.Values)job.Stop.Cancel();
        foreach(var job in jobs.Values){try{await job.Task;}catch(Exception){/* The foreground task records explicit failures. */}finally{job.Stop.Dispose();}}
    }
}
