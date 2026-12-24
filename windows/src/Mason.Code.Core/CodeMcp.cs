using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Mason.Code;

// Servers and tool allowlists are configured in the user's Mason profile, outside project authority.
// docs/design/harness-parity.md §11: Headers go to an HTTPS server (an API key, say) and TimeoutSeconds is how long one
// request may take, set per server. Env is what a server program finds in its environment (docs/design/review-fixes.md §20);
// it is written only when there is one. The file has the same shape as on Linux and macOS.
public sealed record McpRegistration(string Name,string Endpoint,string[] Tools,string? Executable=null,string[]? Arguments=null,string[]? Resources=null,bool Enabled=true,
    Dictionary<string,string>? Headers=null,double TimeoutSeconds=20,[property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] Dictionary<string,string>? Env=null)
{
    /// <summary>How the server is reached, for display and approvals.</summary>
    [JsonIgnore] public string Transport=>Executable==null?Endpoint:Executable+" "+JsonSerializer.Serialize(Arguments??[]);
    [JsonIgnore] public TimeSpan Timeout=>TimeSpan.FromSeconds(Math.Clamp(TimeoutSeconds<=0?20:TimeoutSeconds,1,600));
}
internal static partial class CodeMcp
{
    internal static McpRegistration[] Read(string root) => ReadDirect(root).Concat(OfExtensions(root)).ToArray();
    static McpRegistration[] OfExtensions(string root) => CodeBundles.Enabled(root).SelectMany(b=>b.Servers.Where(s=>s.Enabled).Select(s=>s with {Name=b.Name+"/"+s.Name})).ToArray();
    /// <summary>The servers a run or a chat offers. A saved list that can't be read hides only the servers in it.</summary>
    internal static McpRegistration[] Usable(string root)
    {
        try{return Read(root);}
        catch(Exception e) when(CodeSavedFile.Failed(e)){return OfExtensions(root);}
    }
    static McpRegistration[] ReadDirect(string root)
    {
        var path=Path.Combine(root,"mcp-servers.json");
        if(File.Exists(path)&&new FileInfo(path).Length>262144)throw new InvalidDataException("MCP configuration exceeds 256 KiB.");
        var servers=CodeSavedFile.Read<McpRegistration[]>(path,CodeMcpRegistry.What,new JsonSerializerOptions{PropertyNameCaseInsensitive=true,UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow})??[];
        if(servers.Length>16||servers.Select(s=>s.Name).Distinct().Count()!=servers.Length)throw new InvalidDataException("Invalid MCP registrations.");
        // Each one is checked when it is used, so a program that is gone stops its own server and no other.
        return servers.Where(s=>s.Enabled).ToArray();
    }
    [GeneratedRegex(@"^https://[A-Za-z0-9.\-]+(:\d{1,5})?(/[^#\s]*)?$")] private static partial Regex Secure();
    internal static void Validate(McpRegistration s)
    {
            if(s.Resources is {Length:>64} || s.Resources?.Any(v=>string.IsNullOrWhiteSpace(v)||v.Length>2000)==true)throw new InvalidDataException("Invalid MCP resource allowlist.");
            if(s.TimeoutSeconds is <1 or >600 && s.TimeoutSeconds!=0)throw new InvalidDataException("An MCP server's time limit is 1 to 600 seconds.");
            if(string.IsNullOrWhiteSpace(s.Name)||s.Tools is not {Length:<=64})throw new InvalidDataException("An MCP server needs a short name and at most 64 tools.");
            if(s.Executable!=null){
                var program=CodeMcpEnvironment.Resolve(s.Executable,s.Name);
                if(!CodeMcpPrograms.CanStart(program))throw new InvalidDataException("Register a program by its full path. "+program+" is not a program Mason can start.");
                if(s.Arguments is {Length:>40} || s.Arguments?.Any(a=>a==null || a.Length>4000)==true)throw new InvalidDataException(s.Name+" has more than 40 arguments, or one that is too long.");
                CodeMcpEnvironment.Validate(s);
                return;
            }
            // Plain http only to a literal loopback address (a name could be pointed somewhere else); anything else is
            // https, and each new host asks before Mason talks to it (§11).
            var endpoint=CodeMcpEnvironment.Resolve(s.Endpoint??"",s.Name);
            bool loopback=Uri.TryCreate(endpoint,UriKind.Absolute,out var uri)&&uri.Scheme=="http"&&IPAddress.TryParse(uri.Host.Trim('[',']'),out var ip)&&IPAddress.IsLoopback(ip)&&uri.UserInfo.Length==0&&uri.Fragment.Length==0;
            if(!loopback&&!Secure().IsMatch(endpoint))
                throw new InvalidDataException("Register an MCP server by its https address, or its http address on this computer such as http://127.0.0.1:8088/mcp.");
            foreach(var (header,value) in s.Headers??[])
                if(header.Length==0||header.IndexOfAny([':','\r','\n',' '])>=0||value==null||value.IndexOfAny(['\r','\n'])>=0)throw new InvalidDataException("A header of "+s.Name+" is not valid.");
    }
    /// <summary>The host of an HTTPS server, or empty for one on this computer or started as a program. A variable in its
    /// address that isn't set leaves no host: the request itself then says what is missing.</summary>
    internal static string RemoteHost(McpRegistration server)
    {
        if(server.Executable!=null)return "";
        string endpoint;
        try{endpoint=CodeMcpEnvironment.Resolve(server.Endpoint??"",server.Name);}catch(InvalidDataException){return "";}
        return endpoint.StartsWith("https://",StringComparison.OrdinalIgnoreCase)&&Uri.TryCreate(endpoint,UriKind.Absolute,out var uri)?uri.Host.ToLowerInvariant():"";
    }

    // A stdio server stays running for the session (§11): started once, then every request goes to it in turn.
    sealed class Pooled(CodeMcpStdio link){public CodeMcpStdio Link{get;}=link;public SemaphoreSlim Turn{get;}=new(1,1);}
    static readonly Dictionary<string,Pooled> pool=new(StringComparer.Ordinal);
    static int nextId=100;
    static CodeMcp(){AppDomain.CurrentDomain.ProcessExit+=(_,_)=>StopAll();}
    static string PoolKey(McpRegistration s)=>s.Name+"\x1f"+s.Executable+"\x1f"+string.Join("\x1f",s.Arguments??[])+CodeMcpEnvironment.Key(s);
    /// <summary>Ends every stdio server kept running.</summary>
    internal static void StopAll(){List<Pooled> all;lock(pool){all=[..pool.Values];pool.Clear();}foreach(var item in all)item.Link.Dispose();}
    internal static int Running{get{lock(pool)return pool.Count;}}

    /// <summary>The program's link: the one running, or a new one when there is none or it has ended.</summary>
    static Pooled Started(McpRegistration server,McpRegistration ready)
    {
        CodeMcpStdio? old=null;string key=PoolKey(server);
        try{
            lock(pool){
                if(pool.TryGetValue(key,out var running)){if(running.Link.Alive)return running;old=running.Link;pool.Remove(key);}
                return pool[key]=new(new CodeMcpStdio(ready));
            }
        }finally{old?.Dispose();}
    }

    internal static async Task<string> Request(McpRegistration server,string? tool,JsonElement arguments,CancellationToken ct,bool resources=false,string? uri=null,bool discover=false,string? home=null,bool signIn=true)
        =>(await Run(server,tool,arguments,ct,resources,uri,discover,home,signIn)).Content;
    /// <summary>Calls a tool. An error the tool reports is its result too, marked as failed.</summary>
    internal static Task<CodeToolResult> Call(McpRegistration server,string tool,JsonElement arguments,CancellationToken ct,string? home=null)=>Run(server,tool,arguments,ct,home:home);

    static async Task<CodeToolResult> Run(McpRegistration server,string? tool,JsonElement arguments,CancellationToken ct,bool resources=false,string? uri=null,bool discover=false,string? home=null,bool signIn=true)
    {
        if(tool!=null&&!server.Tools.Contains(tool,StringComparer.Ordinal))throw new UnauthorizedAccessException("Tool is outside the registered allowlist.");
        if(uri!=null && server.Resources?.Contains(uri,StringComparer.Ordinal)!=true)throw new UnauthorizedAccessException("Resource is outside the registered allowlist.");
        Validate(server);
        var ready=CodeMcpEnvironment.Resolved(server);
        int baseId=Interlocked.Add(ref nextId,32);
        if(server.Executable==null){
            await using var http=await CodeMcpHttp.Open(ready,home??CodeDataHome.Path,signIn,ct);
            return await Operate(http.Send,server,tool,arguments,resources,uri,discover,baseId);
        }
        for(bool again=false;;again=true){
            var slot=Started(server,ready);
            await slot.Link.Ready(server.Timeout,ct);
            await slot.Turn.WaitAsync(ct);
            try{
                // It may have ended while another request had its turn, or just before this one: it is started again, once.
                if(!again&&!slot.Link.Alive)continue;
                try{return await Operate((method,parameters,id)=>slot.Link.Send(method,parameters,id,server.Timeout,ct),server,tool,arguments,resources,uri,discover,baseId);}
                catch(CodeMcpEndedException) when(!again){continue;}
            }finally{slot.Turn.Release();}
        }
    }
    static async Task<CodeToolResult> Operate(Func<string,object,int?,Task<JsonElement>> send,McpRegistration server,string? tool,JsonElement arguments,bool resources,string? uri,bool discover,int baseId)
    {
        if(uri!=null){var read=await send("resources/read",new{uri},baseId);return new(read.GetRawText());}
        if(tool!=null){
            var result=await send("tools/call",new{name=tool,arguments=arguments.ValueKind==JsonValueKind.Object?arguments:JsonSerializer.SerializeToElement(new{})},baseId);
            return new(result.GetRawText(),Failed:result.ValueKind==JsonValueKind.Object&&result.TryGetProperty("isError",out var error)&&error.ValueKind==JsonValueKind.True);
        }
        var found=new List<JsonElement>();string? cursor=null;string key=resources?"resources":"tools",id=resources?"uri":"name";
        for(int page=0;page<16;page++){
            var listed=await send(key+"/list",cursor==null?(object)new{}:new{cursor},baseId+1+page);
            if(listed.ValueKind==JsonValueKind.Object&&listed.TryGetProperty(key,out var items)&&items.ValueKind==JsonValueKind.Array)
                found.AddRange(items.EnumerateArray().Where(t=>t.ValueKind==JsonValueKind.Object&&t.TryGetProperty(id,out var given)&&given.ValueKind==JsonValueKind.String&&
                    (discover||(resources?server.Resources:server.Tools)?.Contains(given.GetString()!,StringComparer.Ordinal)==true)));
            cursor=listed.ValueKind==JsonValueKind.Object&&listed.TryGetProperty("nextCursor",out var token)&&token.ValueKind==JsonValueKind.String?token.GetString():null;
            if(string.IsNullOrEmpty(cursor))return new(JsonSerializer.Serialize(found));
        }
        throw new InvalidDataException("MCP tool list exceeded page limit.");
    }
}

/// <summary>Mason's data folder, the same one the app and mason use (MASON_DATA_HOME, the portable folder, or
/// %LOCALAPPDATA%\MasonAgent). Checks point it elsewhere.</summary>
public static class CodeDataHome
{
    static string? given;
    public static string Path
    {
        get => given ?? Environment.GetEnvironmentVariable("MASON_DATA_HOME") ?? (File.Exists(System.IO.Path.Combine(AppContext.BaseDirectory, "portable.flag")) ? System.IO.Path.Combine(AppContext.BaseDirectory, "data")
            : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MasonAgent"));
        set => given = value;
    }
}

/// <summary>A tool a server offers. ReadOnly is the server's own readOnlyHint annotation, when it gives one; Schema is its inputSchema.</summary>
public sealed record McpToolInfo(string Name,string Description,bool? ReadOnly=null,JsonElement? Schema=null);

/// <summary>Management surface for the profile's mcp-servers.json: every registration including disabled ones,
/// validated saves, and discovery of a server's tools so the user can choose the allowlist.</summary>
public static class CodeMcpRegistry
{
    static string Path_(string root)=>Path.Combine(root,"mcp-servers.json");
    static readonly JsonSerializerOptions Reading=new(){PropertyNameCaseInsensitive=true};
    internal const string What="The list of MCP servers";
    /// <summary>An <see cref="IOException"/> that names the file when it can't be read: then nothing may be written over it.</summary>
    public static List<McpRegistration> ReadAll(string root)=>CodeSavedFile.Read<List<McpRegistration>>(Path_(root),What,Reading)??[];
    public static void Save(string root,IReadOnlyList<McpRegistration> servers)
    {
        if(servers.Count>16||servers.Select(s=>s.Name).Distinct(StringComparer.Ordinal).Count()!=servers.Count)throw new InvalidDataException("Register up to 16 MCP servers with distinct names.");
        // One that is saved already as it is was checked then. Its program may be gone since, which stops no change to another.
        HashSet<string> saved=[..(CodeSavedFile.ToChange<List<McpRegistration>>(Path_(root),What,Reading)??[]).Select(s=>JsonSerializer.Serialize(s))];
        foreach(var s in servers.Where(s=>s.Enabled&&!saved.Contains(JsonSerializer.Serialize(s))))CodeMcp.Validate(s);
        var json=JsonSerializer.Serialize(servers,new JsonSerializerOptions{WriteIndented=true,DefaultIgnoreCondition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull});
        if(Encoding.UTF8.GetByteCount(json)>262144)throw new InvalidDataException("MCP configuration exceeds 256 KiB.");
        ModelRecords.WriteAtomic(Path_(root),json);
    }
    /// <summary>The servers in use: switched-on registrations and the switched-on servers of enabled bundles.</summary>
    public static McpRegistration[] Active(string root)=>CodeMcp.Read(root);
    /// <summary>The same without the ones that can't be read now.</summary>
    public static McpRegistration[] Usable(string root)=>CodeMcp.Usable(root);
    /// <summary>Calls one allowed tool with JSON object arguments. The caller has asked the user first.</summary>
    public static Task<CodeToolResult> Call(McpRegistration server,string tool,JsonElement arguments,CancellationToken ct,string? home=null)=>CodeMcp.Call(server,tool,arguments,ct,home);
    public static void Validate(McpRegistration server)=>CodeMcp.Validate(server);
    /// <summary>How the server is reached when it is on another computer (its HTTPS host), else "".</summary>
    public static string RemoteHost(McpRegistration server)=>CodeMcp.RemoteHost(server);
    /// <summary>Connects once and lists every tool the server offers, regardless of the current allowlist.</summary>
    public static async Task<McpToolInfo[]> Discover(McpRegistration server,CancellationToken ct,string? home=null,bool signIn=true)
    {
        CodeMcp.Validate(server);
        using var doc=JsonDocument.Parse(await CodeMcp.Request(server,null,default,ct,discover:true,home:home,signIn:signIn));
        return doc.RootElement.EnumerateArray().Select(t=>new McpToolInfo(t.GetProperty("name").GetString()??"",t.TryGetProperty("description",out var d)&&d.ValueKind==JsonValueKind.String?d.GetString()??"":"",
            t.TryGetProperty("annotations",out var a)&&a.ValueKind==JsonValueKind.Object&&a.TryGetProperty("readOnlyHint",out var r)&&r.ValueKind is JsonValueKind.True or JsonValueKind.False?r.GetBoolean():null,
            t.TryGetProperty("inputSchema",out var s)&&s.ValueKind==JsonValueKind.Object?s.Clone():null)).ToArray();
    }
    /// <summary>Ends every stdio server kept running for the session.</summary>
    public static void StopAll()=>CodeMcp.StopAll();
    /// <summary>Headers as the forms show them: one "Name: value" a line. Null when there are none.</summary>
    public static Dictionary<string,string>? ParseHeaders(string text)
    {
        var headers=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach(var line in text.Split('\r','\n').Select(l=>l.Trim()).Where(l=>l.Length>0)){
            int colon=line.IndexOf(':');
            if(colon<=0)throw new InvalidDataException("Write each header as Name: value.");
            headers[line[..colon].Trim()]=line[(colon+1)..].Trim();
        }
        return headers.Count==0?null:headers;
    }
    /// <summary>A server as typed after /mcp add: NAME [--env NAME=VALUE]… PROGRAM [ARGS], or NAME and an address.</summary>
    public static McpRegistration Typed(string[] words)
    {
        const string usage="Use /mcp add NAME http://127.0.0.1:PORT/mcp, or /mcp add NAME [--env NAME=VALUE] PROGRAM [ARGS].";
        var variables=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);int at=1;
        for(;at<words.Length&&words[at].StartsWith('-');at++){
            if(words[at]=="--"){at++;break;}
            if(words[at] is "--env" or "-e"&&at+1<words.Length)CodeMcpEnvironment.Add(variables,words[++at]);
            else if(words[at].StartsWith("--env=",StringComparison.Ordinal))CodeMcpEnvironment.Add(variables,words[at][6..]);
            else throw new ArgumentException(usage);
        }
        if(at>=words.Length)throw new ArgumentException(usage);
        if(!words[at].Contains("://",StringComparison.Ordinal))return new(words[0],"",[],CodeMcpPrograms.Require(words[at]),words[(at+1)..],Env:variables.Count==0?null:variables);
        return variables.Count==0&&at+1==words.Length?new(words[0],words[at],[]):throw new ArgumentException(usage);
    }
    public static string FormatHeaders(McpRegistration? server)=>string.Join("\n",(server?.Headers??[]).Select(h=>h.Key+": "+h.Value));
    /// <summary>A time limit as typed: empty is the default 20 seconds.</summary>
    public static double ParseTimeout(string text)=>text.Trim().Length==0?20:double.TryParse(text.Trim(),System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out var seconds)&&seconds is >=1 and <=600?seconds:throw new InvalidDataException("An MCP server's time limit is 1 to 600 seconds.");
}
