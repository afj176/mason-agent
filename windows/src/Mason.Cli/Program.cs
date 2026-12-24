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
    if(args.Length>0&&args[0]=="theme"){Term.Start();Interactive.Theme(string.Join(' ',args[1..]));return 0;}
    if(args.Length>0&&args[0]=="discover"){
        try{return await Interactive.StartDiscover(args[1..]);}
        catch(Exception e) when(e is ArgumentException or IOException or UnauthorizedAccessException or InvalidDataException){Console.Error.WriteLine(CodeVisible.Text(e.Message));return 1;}
    }
    if(!help&&(args.Length==0?!Console.IsInputRedirected:args[0]=="chat"||args[0].StartsWith("--",StringComparison.Ordinal))){
        try{return args.Length>0&&args[0]=="chat"?await Interactive.StartChat(args[1..]):await Interactive.Start(args);}
        catch(Exception e) when(e is ArgumentException or DirectoryNotFoundException or UnauthorizedAccessException or InvalidDataException){Console.Error.WriteLine(CodeVisible.Text(e.Message));return 1;}
    }
    if(args.Length==0||help){
        Console.WriteLine(Interactive.Usage);
        Console.WriteLine(Interactive.ExecUsage);
        Console.WriteLine("""
            mason review --workspace PATH --endpoint LOOPBACK --model ID --prompt TEXT --path SOURCE_FILE
            mason browse --workspace PATH --endpoint LOOPBACK --model ID --prompt TEXT [--page index.html]
            mason serve --workspace PATH --workflow NAME --port PORT --endpoint LOOPBACK --model ID --prompt TEXT [--page index.html]
            serve explicitly launches the named development workflow under your Windows account and stops it after browser interaction.
            mason symbol --workspace PATH --path FILE --line N --column N --mode definitions|references|diagnostics
            mason worktree --workspace PATH --destination NEW_PATH --branch NEW_BRANCH
            mason map --workspace PATH --query SYMBOL
            mason task-start --workspace PATH --endpoint LOOPBACK --model ID --prompt TEXT [--auto] [--same-folder] [--trust]
            task-start works in its own worktree (branch mason/NAME) unless --same-folder; a folder without Git runs in place.
            exec --fail-on-approval exits 2 if any tool needed interactive approval, even after recovery.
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
    var values=new Dictionary<string,string>(StringComparer.Ordinal);bool auto=false,edits=false,failOnApproval=false,trust=false;var images=new List<string>();string? positional=null;
    for(int i=1;i<args.Length;i++){
        if(args[0]=="exec"&&args[i]=="--fail-on-approval"){failOnApproval=true;continue;}
        if(args[i]=="--auto"){auto=true;continue;}
        if(args[0] is "exec" or "task-start"&&args[i]=="--trust"){trust=true;continue;}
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
    if(args[0].StartsWith("task-",StringComparison.Ordinal) || args[0].StartsWith("terminal-",StringComparison.Ordinal))return await TaskCommands.Run(args[0],values,auto,trust,Event,stop.Token);
    if(args[0]=="exec"&&!values.ContainsKey("workspace"))values["workspace"]=Environment.CurrentDirectory; // exec works in the current folder (§14)
    var scope=new CodeWorkspace(Get("workspace"));var ct=stop.Token;
    if(args[0]=="worktree"){
        var settings=CodeCopySettings.Of(Path.GetFullPath(Interactive.DataHome()),scope.Root);
        var path=await CodeWorktree.Create(scope.Root,Get("destination"),Get("branch"),ct);
        settings(path);Event("worktree.created",new{path});return 0;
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
    if(CodePaths.Contains(scope.Root,Path.GetFullPath(profile)))throw new ArgumentException("Keep the journal outside the project.");
    string reasoning = args[0] == "exec" ? Interactive.ExecReasoning(values) : CodeThinking.Auto;
    var model=new CodeLocalModel(new AiEndpointProfile{Endpoint=Get("endpoint"),Model=Get("model"),ManagedCapability=AiCapability.Chat},execKey,args[0]=="exec"?CodeThinking.ForCode(reasoning,planning:!auto&&!edits):"default",_=>{});
    if(args[0] is "browse" or "serve"){
        await using var live=args[0]=="serve"?await CodePreviewServer.Start(scope,Get("workflow"),int.Parse(Get("port")),ct):null;
        if(live!=null)Event("server.ready",new{workflow=Get("workflow"),port=int.Parse(Get("port"))});
        Event("browser.result",JsonSerializer.Deserialize<JsonElement>(await CodeComputerUse.Run(scope,values.GetValueOrDefault("page","index.html"),prompt,model,Path.Combine(profile,"browser"),ct,live)));
        if(live!=null)Event("server.output",new{output=live.Output});
        return 0;
    }
    if(args[0]=="review"){
        {
            var file=scope.Read(Get("path"));
            var findings=await CodeChangeReview.Review(model,prompt,[new(file.Path,null,file.Content,file.Sha256)],ct);
            if(scope.Read(file.Path).Sha256!=file.Sha256)throw new InvalidDataException("File changed during independent review.");
            Event("review.result",new{file.Path,file.Sha256,findings});return findings.Length==0?0:2;
        }
    }
    var host=Path.GetFullPath(Interactive.DataHome());
    CodeTrust.FirstStart(host);
    if(trust&&CodeTrust.Trust(host,scope.Root) is {} note)Console.Error.WriteLine(CodeVisible.Text(note));
    using var store=CodeTerminalStores.Journal(profile,host,values.ContainsKey("resume"));
    var session=values.TryGetValue("resume",out var id)?store.Find(Guid.Parse(id))??throw new InvalidOperationException("No saved session has that id."):store.New(scope.Root);
    if(!scope.Root.Equals(session.Workspace,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Resumed workspace mismatch.");
    session.Mode=auto||edits?"build":"ask";session.Permission=auto?CodePermission.Auto:edits?CodePermission.WorkspaceEdits:CodePermission.ReadOnly;
    session.ActionLimit=Interactive.ExecSteps(values,host);
    session.Reasoning = reasoning;
    Event("run.started",new{session.Id,workspace=scope.Root,profile,model=Get("model"),session.Mode});int emitted=0;string? leftOut=null;
    void Progress(){
        while(emitted<session.Activities.Count && session.Activities[emitted].State is not ("Pending" or "Running")){
            var a=session.Activities[emitted++];
            if(a.Tool==CodeTrust.LeftOutTool)leftOut=a.Result;
            if(a.Tool is CodeTrust.LeftOutTool or CodeApprovalRules.UnreadTool){Console.Error.WriteLine(a.Result);continue;}
            Event("tool.result",new{a.Id,a.Tool,a.State,a.Result});
        }
    }
    // agent-loop.md §12: nobody can answer during exec; questions get the standard reply and the run continues.
    int approvalsUnavailable=0;
    var engine=new CodeEngine(store,new SessionModel(model,host),(approval,_)=>{Interlocked.Increment(ref approvalsUnavailable);Event("approval.required",approval);return Task.FromResult(false);},Progress){Unattended=true};
    int firstActivity=session.Activities.Count;var runStarted=DateTimeOffset.UtcNow;string? runFailure=null;
    try{await engine.Run(session,prompt,ct);}catch(Exception e) when(e is not OperationCanceledException){runFailure=e.Message;throw;}
    finally{Progress();ModelAbilities.RecordRun(session,new AiEndpointProfile{Endpoint=Get("endpoint"),Model=Get("model")},firstActivity,runStarted,failure:runFailure,dataRoot:host);}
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
    var request = session.Turns.LastOrDefault(t => t.Role == "user");
    Event("run.checks", new { approvalsUnavailable, session.Verification, session.SaveWarning, paths = request?.CommandPaths, snapshot = request?.VerifiedSnapshot, leftOut });
    // With what became of the commit after the run (review-fixes.md §3).
    var Detail=session.CommitSaid is {} committed?session.Detail+" · "+committed:session.Detail;
    Event("run.finished",outputSchema==null?new{session.Id,session.State,Detail,answer}:follows?new{session.Id,session.State,Detail,answer,output}:(object)new{session.Id,session.State,Detail,answer,output_error="The final answer does not follow the schema: "+string.Join("; ",wrong)});
    return session.State=="Completed"&&follows&&(!failOnApproval||approvalsUnavailable==0)?0:2;
}catch(Exception e){Event("error",new{message=e.Message});return 1;}

