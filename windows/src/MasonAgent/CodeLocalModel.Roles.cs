using System.Diagnostics;
using System.Text.Json;
using Mason.Code;

namespace Mason;

/// <summary>Roles make model proposals. The engine retains the workspace, permission and completion checks.</summary>
public sealed class RoleModels(CodeLocalModel implementer, CodeLocalModel reviewer, CodeLocalModel visual,
    string profileRoot, Action<string>? progress = null, string? traceDirectory = null, bool inspectBrowserFrames = false,Func<CodeLocalModel,CancellationToken,Task>? prepare = null,int roleLimit=64,
    bool background = false, Action<bool>? waitingForGpu = null) :
    ICodeContextModel, ICodeAcceptancePlanner, ICodeCatalogPlanner, ICodeBrowserOperator, ICodeChangeReviewer, IReviewPrediction,
    ICodeInvestigator, ICodeVisualVerifier, IProjectProbeReviewer, ICodeVisualJudge, ICodeImageReader
{
    /// <summary>harness-parity §13: read_file returns a picture when the coding model's server declares image input.</summary>
    public Task<bool> ReadsImages(CancellationToken ct) => implementer.CanSeeImages(ct);
    /// <summary>The judge for A8: the visual role model when one is set and its server reads images, otherwise the coding model when its server does.</summary>
    async Task<CodeLocalModel?> Judge(CancellationToken ct)
    {
        if (inspectBrowserFrames && await visual.CanSeeImages(ct)) return visual;
        return await implementer.CanSeeImages(ct) ? implementer : null;
    }
    public async Task<string?> VisualJudge(CancellationToken ct) => (await Judge(ct))?.ModelIdentity;
    public async Task<CodeVisualVerdict> JudgePage(string request, IReadOnlyList<string> unverified, DesktopFrame frame, CancellationToken ct)
    {
        var judge = await Judge(ct) ?? throw new InvalidOperationException(CodeVisualCheck.NoJudge);
        return await Invoke("Visual verifier", judge, () => judge.JudgePage(request, unverified, frame, ct), ct,"Looking at the page");
    }
    readonly Dictionary<string,int> calls=new(StringComparer.Ordinal);
    public bool Enabled => inspectBrowserFrames;
    public string VisualModel => visual.ModelIdentity;
    async Task<T> Invoke<T>(string role,CodeLocalModel model,Func<Task<T>> work,CancellationToken ct,string? label=null)
    {
        // A secondary call shows as a named live row with its time (live-runs.md); a step shows its own thinking and text.
        var sink=label==null?null:CodeLive.Sink.Value;
        sink?.ModelCallStarted(role,label);
        try{return await InvokeCore(role,model,work,ct);}
        finally{sink?.ModelCallEnded(role);}
    }
    async Task<T> InvokeCore<T>(string role,CodeLocalModel model,Func<Task<T>> work,CancellationToken ct)
    {
        // B7: one request at a time on the GPU across the app, the CLI and background runs; the foreground goes first.
        progress?.Invoke("Waiting for "+role+" · "+model.ModelIdentity);
        using(await CodeGpuTurns.Take(profileRoot,background,waiting=>{if(waiting)progress?.Invoke(CodeGpuTurns.Waiting);waitingForGpu?.Invoke(waiting);},ct)) {
            var prior=LocalAiClient.TraceSink.Value;
            try {
                if(prepare!=null)await prepare(model,ct);
                if(role is "Reviewer" or "Browser verifier" or "Visual verifier"){
                    int count=calls.GetValueOrDefault(role)+1;
                    if(count>roleLimit)throw new InvalidOperationException(role+" exhausted its per-turn call budget of "+roleLimit+".");
                    calls[role]=count;
                }
                if(traceDirectory!=null)LocalAiClient.TraceSink.Value=(body,response,receipt)=>ModelTrace.Save(traceDirectory,role,model.ModelIdentity,body,response,receipt);
                progress?.Invoke(role+" · "+model.ModelIdentity);
                return await work();
            } finally {LocalAiClient.TraceSink.Value=prior;}
        }
    }
    public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages,Action<string> text,CancellationToken ct)=>
        Invoke("Implementer",implementer,()=>implementer.Next(messages,text,ct),ct);
    public Task<CodeContextUsage> Measure(IReadOnlyList<CodeMessage> messages,bool digest,CancellationToken ct)=>
        Invoke("Context",implementer,()=>implementer.Measure(messages,digest,ct),ct);
    public Task<CodeDigest> Summarize(IReadOnlyList<CodeMessage> messages,CancellationToken ct)=>
        Invoke("Context",implementer,()=>implementer.Summarize(messages,ct),ct,"Compacting the conversation");
    public Task<CatalogSpec> ExtractCatalog(string request,CancellationToken ct)=>
        Invoke("Implementer",implementer,()=>implementer.ExtractCatalog(request,ct),ct,"Reading the request");
    public Task<bool> ArgumentsInterchangeable(string request,ExampleProbe example,bool sourceSymmetric,CancellationToken ct)=>
        Invoke("Reviewer",reviewer,()=>reviewer.ArgumentsInterchangeable(request,example,sourceSymmetric,ct),ct,"Having the reviewer check an example");
    public Task<List<AcceptanceCheck>> PlanAcceptance(string request,string[] units,CodeFiles inventory,CancellationToken ct)=>
        Invoke("Reviewer",reviewer,()=>reviewer.PlanAcceptance(request,units,inventory,ct),ct,"Checking the request");
    public Task<ReviewFinding[]> ReviewChanges(string request,IReadOnlyList<ReviewSource> sources,CancellationToken ct)=>
        Invoke("Reviewer",reviewer,()=>reviewer.ReviewChanges(request,sources,ct),ct,"Having the reviewer read the changes");
    public Task<ReviewPrediction> Predict(ReviewFinding finding,IReadOnlyDictionary<string,AcceptanceCheck> cases,CancellationToken ct)=>
        Invoke("Reviewer",reviewer,()=>reviewer.Predict(finding,cases,ct),ct,"Having the reviewer check a finding");
    public Task<WorkerFinding[]> Investigate(string question,CodeFile[] files,CancellationToken ct)=>
        Invoke("Reviewer",reviewer,()=>reviewer.Investigate(question,files,ct),ct,"Having the reviewer look into it");
    public Task<ComputerAction> ChooseAction(string task,ComputerObservation observation,IReadOnlyList<string> history,CancellationToken ct)=>
        Invoke("Browser verifier",visual,()=>visual.ChooseAction(task,observation,history,ct),ct,"Trying the page in a browser");
    public Task<BrowserScenario[]> DesignReview(string request,string path,ComputerObservation observation,CancellationToken ct)=>
        Invoke("Reviewer",reviewer,()=>reviewer.DesignReview(request,path,observation,ct),ct,"Having the reviewer look at the page");
    public Task<PixelDecision> See(string task,DesktopFrame frame,bool observeOnly,CancellationToken ct)=>
        Invoke("Visual verifier",visual,()=>visual.See(task,frame,observeOnly,ct),ct,"Looking at the page");
}

public sealed partial class CodeLocalModel
{
    public string ModelIdentity => profile.Model; internal Guid ProfileId=>profile.Id;
    internal void RouteTo(AiEndpointProfile next){if(next.Id!=profile.Id)throw new InvalidOperationException("Role identity changed.");profile=next;lock(serverGate)server=null;}
    // The server's identity and controls (/v1/models, /props), read once per run (live-runs.md) and again after a minute
    // or after a failed request. Each step's model call no longer asks twice.
    readonly object serverGate=new(); (ChatServerInfo Info,DateTime At)? server;
    async Task<ChatServerInfo> Server(LocalAiClient client,CancellationToken ct)
    {
        lock(serverGate)if(server is {} known && DateTime.UtcNow-known.At<TimeSpan.FromMinutes(1))return known.Info;
        var info=await client.ChatServer(profile,key,ct).ConfigureAwait(false);
        lock(serverGate)server=(info,DateTime.UtcNow);
        return info;
    }
}

public static class ModelTrace
{
    public sealed record Entry(string Role,string Model,string Request,string Response,string Receipt);
    public static void Save(string folder,string role,string model,string payload,string response,string receipt)
    {
        // A trace stays in the host profile. Retain bounded text decisions and exclude image-bearing requests.
        if(payload.Length>512000 || payload.Contains("data:image",StringComparison.OrdinalIgnoreCase))return;
        Directory.CreateDirectory(folder);
        string name=DateTime.UtcNow.ToString("yyyyMMddHHmmssfffffff")+"-"+Guid.NewGuid().ToString("N")[..8]+".json";
        string temp=Path.Combine(folder,name+".tmp");
        try {
            File.WriteAllText(temp,JsonSerializer.Serialize(new Entry(role,model,payload,response[..Math.Min(response.Length,100000)],receipt)));
            File.Move(temp,Path.Combine(folder,name));
            foreach(var old in Directory.GetFiles(folder,"*.json").Order(StringComparer.Ordinal).Reverse().Skip(12))File.Delete(old);
        } finally {if(File.Exists(temp))File.Delete(temp);}
    }
    public static async Task<object> Predict(string path,AiEndpointProfile profile,string key,CancellationToken ct)
    {
        if(new FileInfo(path).Length>4*1024*1024)throw new InvalidDataException("Decision trace exceeds the limit.");
        var entry=JsonSerializer.Deserialize<Entry>(File.ReadAllText(path))??throw new InvalidDataException("Empty trace.");
        var body=System.Text.Json.Nodes.JsonNode.Parse(entry.Request)?.AsObject()??throw new InvalidDataException("Invalid recorded request.");
        if(!body.ContainsKey("messages") || body["stream"]?.GetValue<bool>()!=true)throw new InvalidDataException("Expected a streaming chat trace.");
        body["model"]=profile.Model;
        using var client=new HttpClient(new SocketsHttpHandler{AllowAutoRedirect=false,UseProxy=false}){Timeout=TimeSpan.FromMinutes(8)};
        using var post=new HttpRequestMessage(HttpMethod.Post,new Uri(LocalAiClient.ValidateEndpoint(profile.Endpoint),"v1/chat/completions"));
        if(key.Length!=0)post.Headers.Authorization=new("Bearer",key);
        post.Content=new StringContent(body.ToJsonString(),System.Text.Encoding.UTF8,"application/json");
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromMinutes(8));
        var clock=Stopwatch.StartNew();
        using var reply=await client.SendAsync(post,HttpCompletionOption.ResponseHeadersRead,deadline.Token);reply.EnsureSuccessStatusCode();
        await using var stream=await reply.Content.ReadAsStreamAsync(deadline.Token);
        var text=new System.Text.StringBuilder();
        var result=await LocalAiClient.ReadChatStream(stream,s=>{if(text.Length+s.Length>100000)throw new InvalidDataException("Response too large.");text.Append(s);},deadline.Token,allowToolCalls:body.ContainsKey("tools"));
        if(result.ObservedModel!=null && result.ObservedModel!=profile.Model)throw new InvalidDataException("The comparison endpoint returned another model.");
        return new { original=entry.Model,entry.Role,originalResponse=entry.Response,originalReceipt=entry.Receipt, comparison=profile.Model,
            proposed=text.ToString(),result.ToolCalls,result.FinishReason,elapsedMs=clock.ElapsedMilliseconds,executedTools=0 };
    }
}
