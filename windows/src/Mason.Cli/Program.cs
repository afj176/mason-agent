using System.Text.Json;
using Mason;
using Mason.Code;

static void Event(string type,object data)=>Console.WriteLine(JsonSerializer.Serialize(new{type,data}));
using var stop=new CancellationTokenSource();
if(!OperatingSystem.IsWindows()){Event("error",new{message="Mason requires Windows."});return 1;}
Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;stop.Cancel();};
try{
    // No arguments in a terminal, "chat", or options alone open the interactive session. Scripts keep the JSON Lines operations below.
    bool help=args.Length>0&&args[0] is "--help" or "-h";
    if(args.Length>0&&args[0]=="sandbox-setup")return await SandboxSetup(args.Length>1&&args[1]=="status");
    if(args.Length>0&&args[0]=="theme"){Term.Start();Interactive.Theme(string.Join(' ',args[1..]));return 0;}
    if(!help&&(args.Length==0?!Console.IsInputRedirected:args[0]=="chat"||args[0].StartsWith("--",StringComparison.Ordinal))){
        try{return args.Length>0&&args[0]=="chat"?await Interactive.StartChat(args[1..]):await Interactive.Start(args);}
        catch(Exception e) when(e is ArgumentException or DirectoryNotFoundException or UnauthorizedAccessException or InvalidDataException){Console.Error.WriteLine(e.Message);return 1;}
    }
    if(args.Length==0||help){
        Console.WriteLine(Interactive.Usage);
        Console.WriteLine(Interactive.ExecUsage);
        Console.WriteLine("""
            mason review --workspace PATH --endpoint LOOPBACK --model ID --prompt TEXT [--page index.html]
            mason review --workspace PATH --endpoint LOOPBACK --model ID --prompt TEXT --path SOURCE_FILE
            mason browse --workspace PATH --endpoint LOOPBACK --model ID --prompt TEXT [--page index.html]
            mason serve --workspace PATH --workflow NAME --port PORT --endpoint LOOPBACK --model ID --prompt TEXT [--page index.html]
            serve explicitly launches the named development workflow under your Windows account and stops it after browser interaction.
            mason symbol --workspace PATH --path FILE --line N --column N --mode definitions|references|diagnostics
            mason worktree --workspace PATH --destination NEW_PATH --branch NEW_BRANCH
            mason map --workspace PATH --query SYMBOL
            mason task-start --workspace PATH --endpoint LOOPBACK --model ID --prompt TEXT [--auto] [--same-folder]
            task-start works in its own worktree (branch mason/NAME) unless --same-folder; a folder without Git runs in place.
            mason compare-decision --trace FILE --endpoint LOOPBACK --model ID
            exec accepts --review-model ID --review-endpoint LOOPBACK --visual-model ID --visual-endpoint LOOPBACK and --trace-dir LOCAL_FOLDER.
            mason terminal-start --workspace PATH --executable PROGRAM --arguments JSON_ARRAY [--directory RELATIVE_PATH]
            mason terminal-send --id TASK_ID --line TEXT
            mason terminal-eof --id TASK_ID
            mason task-list --workspace PATH
            mason task-show|task-cancel --id TASK_ID
            mason task-allow|task-deny --id TASK_ID --request APPROVAL_ID
            mason git-status --workspace PATH
            Use --prompt-file PATH to read a UTF-8 task. Output is JSON Lines. Exit 0 means completed.
            Each invocation uses a separate journal by default. Use --profile PATH --resume SESSION_ID to continue.
            """);return 0;
    }
    var values=new Dictionary<string,string>(StringComparer.Ordinal);bool auto=false,edits=false;var images=new List<string>();string? positional=null;
    for(int i=1;i<args.Length;i++){
        if(args[i]=="--auto"){auto=true;continue;}
        // docs/design/harness-parity.md §14: --plan (the default), --edits, -o FILE, -i IMAGE and a plain prompt for exec.
        if(args[0]=="exec"&&args[i]=="--edits"){edits=true;continue;}
        if(args[0]=="exec"&&args[i]=="--plan")continue;
        if(args[0]=="exec"&&args[i] is "-i" or "--image"&&i+1<args.Length){images.Add(args[++i]);continue;}
        if(args[0]=="exec"&&args[i]=="-o"&&i+1<args.Length&&!values.ContainsKey("output-last-message")){values["output-last-message"]=args[++i];continue;}
        if(args[0]=="exec"&&positional==null&&(args[i]=="-"||!args[i].StartsWith('-'))){positional=args[i];continue;}
        if(args[i]=="--same-folder"){values["same-folder"]="1";continue;}
        if(!args[i].StartsWith("--")||i+1>=args.Length||!values.TryAdd(args[i][2..],args[++i]))throw new ArgumentException("Expected unique --option value pairs.");
    }
    string Get(string name)=>values.TryGetValue(name,out var value)?value:throw new ArgumentException("--"+name+" is required.");
    if(args[0]=="compare-decision"){Event("decision.comparison",await ModelTrace.Predict(Get("trace"),new AiEndpointProfile{Endpoint=Get("endpoint"),Model=Get("model")},"",stop.Token));return 0;}
    if(args[0].StartsWith("task-",StringComparison.Ordinal) || args[0].StartsWith("terminal-",StringComparison.Ordinal))return await TaskCommands.Run(args[0],values,auto,Event,stop.Token);
    if(args[0]=="exec"&&!values.ContainsKey("workspace"))values["workspace"]=Environment.CurrentDirectory; // exec works in the current folder (§14)
    var scope=new CodeWorkspace(Get("workspace"));var ct=stop.Token;
    if(args[0]=="worktree"){
        var path=await CodeWorktree.Create(scope.Root,Get("destination"),Get("branch"),ct);Event("worktree.created",new{path});return 0;
    }
    if(args[0]=="map"){ Event("map.result",await new CodeRepositoryMap(scope).Query(Get("query"),32,ct)); return 0; }
    if(args[0]=="git-status"){Event("git.status",await CodeGit.FullStatus(scope.Root,ct));return 0;}
    if(args[0]=="symbol"){
        var result=await CodeSemantic.Query(scope,Get("path"),int.Parse(Get("line")),int.Parse(Get("column")),Get("mode"),ct);
        Event("symbol.result",JsonSerializer.Deserialize<JsonElement>(result));return 0;
    }
    if(args[0] is not ("exec" or "review" or "browse" or "serve"))throw new ArgumentException("Unknown operation.");
    var prompt=args[0]=="exec"?Interactive.ExecPrompt(values,positional):values.ContainsKey("prompt-file")?File.ReadAllText(Get("prompt-file")):Get("prompt");
    JsonElement? outputSchema=null;string[] attached=[];string execKey="";
    if(args[0]=="exec"){
        if(values.ContainsKey("output-schema")){var (schema,asked)=Interactive.ExecSchema(Get("output-schema"),prompt);outputSchema=schema;prompt=asked;}
        attached=Interactive.ExecImages(images);
        // §13: the engine sends images the request names with @ (as the model's vision allows).
        if(attached.Length>0)prompt+="\n\nAttached images: "+string.Join(" ",attached.Select(a=>"@\""+Path.GetFullPath(a)+"\""));
        if(values.ContainsKey("endpoint")!=values.ContainsKey("model"))throw new ArgumentException("Use --endpoint and --model together.");
        // Without --endpoint and --model: the same model interactive mason uses (§14).
        if(!values.ContainsKey("endpoint")){
            var chosen=await Interactive.ExecModel(Path.GetFullPath(Interactive.DataHome()))??throw new ArgumentException("No model is running. Start one with mason, or give --endpoint URL --model ID.");
            values["endpoint"]=chosen.Profile.Endpoint;values["model"]=chosen.Profile.Model;execKey=chosen.Key;
        }
    }
    string profile=values.GetValueOrDefault("profile")??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MasonAgent","cli-runs",Guid.NewGuid().ToString("N"));
    if(CodeSandbox.ContainsHost(scope.Root,Path.GetFullPath(profile)))throw new ArgumentException("Keep the journal outside the project.");
    var model=new CodeLocalModel(new AiEndpointProfile{Endpoint=Get("endpoint"),Model=Get("model"),ManagedCapability=AiCapability.Chat},execKey,"default",_=>{});
    if(args[0] is "browse" or "serve"){
        await using var live=args[0]=="serve"?await CodePreviewServer.Start(scope,Get("workflow"),int.Parse(Get("port")),ct):null;
        if(live!=null)Event("server.ready",new{workflow=Get("workflow"),port=int.Parse(Get("port"))});
        Event("browser.result",JsonSerializer.Deserialize<JsonElement>(await CodeComputerUse.Run(scope,values.GetValueOrDefault("page","index.html"),prompt,model,Path.Combine(profile,"browser"),ct,live)));
        if(live!=null)Event("server.output",new{output=live.Output});
        return 0;
    }
    if(args[0]=="review"){
        if(values.TryGetValue("path",out var sourcePath)){
            var file=scope.Read(sourcePath);
            var findings=await CodeChangeReview.Review(model,prompt,[new(file.Path,null,file.Content,file.Sha256)],ct);
            if(scope.Read(file.Path).Sha256!=file.Sha256)throw new InvalidDataException("File changed during independent review.");
            Event("review.result",new{file.Path,file.Sha256,findings});return findings.Length==0?0:2;
        }
        var page=values.GetValueOrDefault("page","index.html");
        var checks=await CodeComputerUse.Review(scope,page,prompt,model,ct);
        var plan=new CodeAcceptancePlan{Request=prompt,Units=[prompt],Checks=checks.Select(s=>new AcceptanceCheck(1,s.Requirement,"browser_flow",page,s.Id,"Independent review"){Steps=s.Steps}).ToList()};
        await CodeAcceptance.Verify(plan,scope,CodePermission.Auto,ct);
        Event("review.result",new{checks,plan.Results,plan.VerifiedRevision});return plan.Results.All(r=>r.Passed)?0:2;
    }
    var host=Environment.GetEnvironmentVariable("MASON_DATA_HOME")??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MasonAgent");
    using var store=new CodeStore(profile,host,lazy:true);
    var session=values.TryGetValue("resume",out var id)?store.Find(Guid.Parse(id))??throw new InvalidOperationException("No saved session has that id."):store.New(scope.Root);
    if(!scope.Root.Equals(session.Workspace,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Resumed workspace mismatch.");
    session.Mode=auto||edits?"build":"ask";session.Permission=auto?CodePermission.Auto:edits?CodePermission.WorkspaceEdits:CodePermission.ReadOnly;
    Event("run.started",new{session.Id,workspace=scope.Root,profile,model=Get("model"),session.Mode});int emitted=0;
    void Progress(){
        while(emitted<session.Activities.Count && session.Activities[emitted].State is not ("Pending" or "Running")){
            var a=session.Activities[emitted++];Event("tool.result",new{a.Id,a.Tool,a.State,a.Result});
        }
    }
    CodeLocalModel Role(string role)=>values.TryGetValue(role+"-model",out var id)?new CodeLocalModel(new AiEndpointProfile{Endpoint=values.GetValueOrDefault(role+"-endpoint")??Get("endpoint"),Model=id,ManagedCapability=AiCapability.Chat},"","default",_=>{}):model;
    var trace=values.GetValueOrDefault("trace-dir");
    if(trace!=null && CodeSandbox.ContainsHost(scope.Root,Path.GetFullPath(trace)))throw new ArgumentException("Keep decision traces outside the project.");
    var roles=new RoleModels(model,Role("review"),Role("visual"),host,traceDirectory:trace,inspectBrowserFrames:values.ContainsKey("visual-model"));
    // agent-loop.md §12: nobody can answer during exec; questions get the standard reply and the run continues.
    var engine=new CodeEngine(store,roles,(approval,_)=>{Event("approval.required",approval);return Task.FromResult(false);},Progress){Unattended=true};
    int firstActivity=session.Activities.Count;var runStarted=DateTimeOffset.UtcNow;string? runFailure=null;
    try{await engine.Run(session,prompt,ct);}catch(Exception e) when(e is not OperationCanceledException){runFailure=e.Message;throw;}
    finally{Progress();ModelAbilities.RecordRun(session,new AiEndpointProfile{Endpoint=Get("endpoint"),Model=Get("model")},firstActivity,runStarted,failure:runFailure,dataRoot:host,visualProfile:values.TryGetValue("visual-model",out var visualId)?new AiEndpointProfile{Endpoint=values.GetValueOrDefault("visual-endpoint")??Get("endpoint"),Model=visualId}:null);}
    string Answer()=>session.Turns.LastOrDefault(t=>t.Role=="assistant")?.Text??"";
    var answer=Answer();bool follows=true;JsonElement? output=null;List<string> wrong=[];
    if(outputSchema is {} wanted){
        // The final answer is checked against the schema; a wrong one gets one request to fix it (§14).
        (output,wrong)=Interactive.ExecJudge(answer,wanted);follows=wrong.Count==0;
        if(!follows&&session.State=="Completed"){
            Event("output.retry",new{problems=wrong});
            await engine.Run(session,"Your final answer does not follow the JSON Schema: "+string.Join("; ",wrong)+". Reply with only the corrected JSON value.",ct);Progress();
            answer=Answer();(output,wrong)=Interactive.ExecJudge(answer,wanted);follows=wrong.Count==0;
        }
    }
    if(values.TryGetValue("output-last-message",out var outFile)){
        try{File.WriteAllText(outFile,outputSchema!=null&&follows?JsonSerializer.Serialize(output,new JsonSerializerOptions{WriteIndented=true}):answer);}
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or ArgumentException){throw new IOException("The -o file could not be written.");}
    }
    Event("run.finished",outputSchema==null?new{session.Id,session.State,session.Detail,answer}:follows?new{session.Id,session.State,session.Detail,answer,output}:(object)new{session.Id,session.State,session.Detail,answer,output_error="The final answer does not follow the schema: "+string.Join("; ",wrong)});
    return session.State=="Completed"&&follows?0:2;
}catch(Exception e){Event("error",new{message=e.Message});return 1;}

// The one-time administrator setup (network rules, the folders above the user profile and the drive roots), the same helper the app runs.
static async Task<int> SandboxSetup(bool statusOnly)
{
    var helper=Path.Combine(AppContext.BaseDirectory,"sandbox-setup","Mason.SandboxSetup.exe");
    var folders=Mason.Code.CodeSandboxFolders.Missing();var network=Mason.Code.CodeSandboxNetwork.State();
    Console.WriteLine("Network: "+network+(network==Mason.Code.CodeSandboxNetwork.SetupState.Current?"":" (only Node, Python and .NET reach the internet)"));
    Console.WriteLine("Folders: "+(folders.Count==0?"Current":"Missing on "+string.Join(", ",folders)+" (Auto cannot read these: Git fails in projects under them, their programs cannot run, and Windows PowerShell cannot delete files on that drive)"));
    bool powerShell=Mason.Code.CodePowerShellLogging.Provisioned;
    Console.WriteLine("Windows PowerShell: "+(powerShell?"Current":"Not set up (Windows PowerShell 5.1 cannot start in Auto)"));
    if(statusOnly)return 0;
    if(network==Mason.Code.CodeSandboxNetwork.SetupState.Current&&folders.Count==0&&powerShell){Console.WriteLine("Nothing to do.");return 0;}
    if(!File.Exists(helper)){Console.Error.WriteLine("The setup helper is missing: "+helper+". Install the complete Mason Agent release.");return 1;}
    Console.WriteLine("Windows will ask for administrator approval once.");
    try
    {
        using var process=System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(helper,"install"){UseShellExecute=true,Verb="runas",WindowStyle=System.Diagnostics.ProcessWindowStyle.Hidden})??throw new IOException("The setup did not start.");
        await process.WaitForExitAsync();
    }
    catch(System.ComponentModel.Win32Exception){Console.Error.WriteLine("The administrator prompt was declined; nothing changed.");return 1;}
    Mason.Code.CodeSandboxFolders.Forget();
    bool done=Mason.Code.CodeSandboxNetwork.Ready&&Mason.Code.CodeSandboxFolders.Current&&Mason.Code.CodePowerShellLogging.Provisioned;
    Console.WriteLine(done?"Sandbox setup is ready.":"Setup did not complete. Run: mason sandbox-setup status");
    return done?0:1;
}
