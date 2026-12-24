using Mason;
using Mason.Code;

internal static class TaskCommands
{
    /// <summary>Whether the model server answers at all (B7): a short GET of its model list.</summary>
    static async Task<bool> Answers(string endpoint,string key,CancellationToken ct)
    {
        try{
            using var http=new HttpClient(new SocketsHttpHandler{UseProxy=false,AllowAutoRedirect=false}){Timeout=TimeSpan.FromSeconds(3)};
            using var question=new HttpRequestMessage(HttpMethod.Get,new Uri(LocalAiClient.ValidateEndpoint(endpoint),"v1/models"));
            if(RemoteModelServers.KeyFor(question.RequestUri!,key) is {Length:>0} sent)question.Headers.Authorization=new("Bearer",sent);
            using var reply=await http.SendAsync(question,ct);
            return (int)reply.StatusCode<500;
        }catch(Exception e) when(e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested){return false;}
    }
    public static async Task<int> Run(string action, Dictionary<string,string> args, bool auto, bool trust, Action<string,object> emit, CancellationToken ct)
    {
        string Get(string key) => args.GetValueOrDefault(key) ?? throw new ArgumentException("--"+key+" is required.");
        string home=args.GetValueOrDefault("task-home") ?? Interactive.DataHome();
        CodeTrust.FirstStart(home);
        var tasks=new LocalTasks(home);
        if(action=="terminal-start"){
            var launch=new TerminalLaunch(Get("executable"),System.Text.Json.JsonSerializer.Deserialize<string[]>(Get("arguments"))??[],args.GetValueOrDefault("directory")??".");
            var id=tasks.Start(Path.Combine(AppContext.BaseDirectory,"mason.exe"),Get("workspace"),"Terminal · "+launch.Executable,"","terminal",CodePermission.Auto,terminal:launch);
            emit("terminal.started",new{id});return 0;
        }
        if(action=="task-start") {
            string exe=Path.Combine(AppContext.BaseDirectory,"mason.exe");
            if(trust&&CodeTrust.Trust(home,Get("workspace")) is {} note)Console.Error.WriteLine(CodeVisible.Text(note));
            string prompt=args.ContainsKey("prompt-file") ? File.ReadAllText(Get("prompt-file")) : Get("prompt");
            // B2: a background run works in its own worktree unless --same-folder (or the folder has no Git).
            var place=await CodeBackground.Prepare(Get("workspace"),home,prompt,args.ContainsKey("same-folder"),ct);
            var id=tasks.Start(exe,place.Workspace,prompt,LocalAiClient.ValidateEndpoint(Get("endpoint")).AbsoluteUri,Get("model"),
                auto?CodePermission.Auto:CodePermission.ReviewEdits,place:place);
            emit("task.started",new{id,workspace=place.Workspace,branch=place.Branch,warning=place.Warning}); return 0;
        }
        if(action=="task-list") {emit("tasks",tasks.All(new CodeWorkspace(Get("workspace")).Root).Select(id=>new{id,status=tasks.Status(id)}));return 0;}
        Guid task=Guid.Parse(Get("id"));
        switch(action) {
            case "terminal-send":tasks.SendLine(task,Get("line"));emit("terminal.input",task);return 0;
            case "terminal-eof":tasks.SendLine(task,null);emit("terminal.eof",task);return 0;
            case "task-show": emit("task",new {task,status=tasks.Status(task),events=tasks.Tail(task)});return 0;
            case "task-cancel": tasks.Cancel(task); emit("cancel.requested",task);return 0;
            case "task-allow": case "task-deny":
                // --choice N (0-based) answers a question with choices; a bare allow picks the last choice.
                tasks.Decide(task,Guid.Parse(Get("request")),action=="task-allow",args.TryGetValue("choice",out var choice)?int.Parse(choice):-1); emit("decision.recorded",task);return 0;
            case "task-worker": break;
            default: throw new ArgumentException("Unknown background task command.");
        }
        using var lease=await tasks.Claim(task,ct);
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(ct);
        var monitor=tasks.WatchCancellation(task,stop);
        var worker=new BackgroundWorker(tasks,task);
        var runtimes=new List<IDisposable>();
        try {
            var spec=tasks.Spec(task);
            if(spec.Terminal!=null){
                worker.Phase("Running","Terminal · "+spec.Terminal.Executable);
                var result=await tasks.Terminal(task,spec,stop.Token);worker.Phase(result.ExitCode==0?"Completed":"Failed",result.TimedOut?"The terminal was stopped after 30 minutes.":"Terminal exit "+result.ExitCode);
                return result.ExitCode==0?0:2;
            }
            var options=spec.Models;
            tasks.ForgetKeys(spec);
            var main=options?.Main??new TaskModelConnection(spec.Endpoint,spec.Model,"",spec.ModelLifetime);
            if(main.Lifetime is {} id)runtimes.Add(OwnedModelProcess.RetainForTask(id));
            using var store=new CodeStore(tasks.Journal(task),home);
            // B3: the run is a session titled "Background: …", listed under its project and compared with where it started.
            var session=worker.Begin(store,spec);
            string KeyOf(TaskModelConnection binding)
            {
                if(binding.ProtectedKey.Length==0)return "";
                if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException();
                byte[] bytes=System.Security.Cryptography.ProtectedData.Unprotect(Convert.FromBase64String(binding.ProtectedKey),null,System.Security.Cryptography.DataProtectionScope.CurrentUser);
                try{return System.Text.Encoding.UTF8.GetString(bytes);}finally{System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);}
            }
            string key=KeyOf(main);
            var model=new CodeLocalModel(new AiEndpointProfile{Endpoint=LocalAiClient.ValidateEndpoint(main.Endpoint).AbsoluteUri,Model=main.Model,ManagedCapability=AiCapability.Chat},key,options?.Reasoning??"default",_=>{});
            // B7: a model that is not answering may be starting or in use: wait for it, never start or stop one.
            if(!await Answers(main.Endpoint,key,stop.Token)){
                worker.WaitingFor(spec.Model);
                while(!await Answers(main.Endpoint,key,stop.Token))await Task.Delay(3000,stop.Token);
                worker.WaitingFor(null);
            }
            var working=new SessionModel(model,home,background:true,waitingForGpu:worker.GpuWaiting);
            int firstActivity=session.Activities.Count;var runStarted=DateTimeOffset.UtcNow;string? runFailure=null;
            try{await worker.Run(store,working,spec.Prompt,stop.Token,spec.Model);}
            catch(Exception e) when(e is not OperationCanceledException){runFailure=e.Message;throw;}
            finally{ModelAbilities.RecordRun(session,new AiEndpointProfile{Endpoint=main.Endpoint,Model=main.Model},firstActivity,runStarted,failure:runFailure,dataRoot:home);}
            return session.State=="Completed"?0:2;
        } catch(OperationCanceledException) when(stop.IsCancellationRequested) {worker.Phase("Stopped","Task cancelled.");return 2;}
        catch(Exception e) {worker.Fail(e.Message); return 1;}
        finally {foreach(var runtime in runtimes)runtime.Dispose();stop.Cancel();await monitor;}
    }
}
