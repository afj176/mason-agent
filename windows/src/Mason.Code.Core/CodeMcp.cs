using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Mason.Code;

// Servers and tool allowlists are configured in the user's Mason profile, outside project authority.
// docs/design/harness-parity.md §11: Headers go to an HTTPS server (an API key, say) and TimeoutSeconds is how long one
// request may take, set per server. The file has the same shape as on Linux and macOS.
public sealed record McpRegistration(string Name,string Endpoint,string[] Tools,string? Executable=null,string[]? Arguments=null,string[]? Resources=null,bool Enabled=true,
    Dictionary<string,string>? Headers=null,double TimeoutSeconds=20)
{
    /// <summary>How the server is reached, for display and approvals.</summary>
    [JsonIgnore] public string Transport=>Executable==null?Endpoint:Executable+" "+JsonSerializer.Serialize(Arguments??[]);
    [JsonIgnore] public TimeSpan Timeout=>TimeSpan.FromSeconds(Math.Clamp(TimeoutSeconds<=0?20:TimeoutSeconds,1,600));
}
internal static partial class CodeMcp
{
    internal const string ProtocolVersion="2025-06-18";
    const int ReplyLimit=1024*1024;
    internal static McpRegistration[] Read(string root) => ReadDirect(root).Concat(CodeBundles.Enabled(root).SelectMany(b=>b.Servers.Where(s=>s.Enabled).Select(s=>s with {Name=b.Name+"/"+s.Name}))).ToArray();
    static McpRegistration[] ReadDirect(string root)
    {
        var path=Path.Combine(root,"mcp-servers.json");
        if(!File.Exists(path))return [];
        if(new FileInfo(path).Length>262144)throw new InvalidDataException("MCP configuration exceeds 256 KiB.");
        var servers=JsonSerializer.Deserialize<McpRegistration[]>(File.ReadAllText(path),new JsonSerializerOptions{PropertyNameCaseInsensitive=true,UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow});
        if(servers==null||servers.Length>16||servers.Select(s=>s.Name).Distinct().Count()!=servers.Length)throw new InvalidDataException("Invalid MCP registrations.");
        foreach(var s in servers.Where(s=>s.Enabled))Validate(s);
        return servers.Where(s=>s.Enabled).ToArray();
    }
    [GeneratedRegex(@"^https://[A-Za-z0-9.\-]+(:\d{1,5})?(/[^#\s]*)?$")] private static partial Regex Secure();
    internal static void Validate(McpRegistration s)
    {
            if(s.Resources is {Length:>64} || s.Resources?.Any(v=>string.IsNullOrWhiteSpace(v)||v.Length>2000)==true)throw new InvalidDataException("Invalid MCP resource allowlist.");
            if(s.TimeoutSeconds is <1 or >600 && s.TimeoutSeconds!=0)throw new InvalidDataException("An MCP server's time limit is 1 to 600 seconds.");
            if(s.Executable!=null){
                if(string.IsNullOrWhiteSpace(s.Name) || s.Tools==null || s.Tools.Length>64 || !Path.IsPathFullyQualified(s.Executable) || !File.Exists(s.Executable) || !s.Executable.EndsWith(".exe",StringComparison.OrdinalIgnoreCase) || s.Arguments is {Length:>40} || s.Arguments?.Any(a=>a==null || a.Length>4000)==true)throw new InvalidDataException("Invalid user-registered MCP executable or arguments.");
                return;
            }
            if(string.IsNullOrWhiteSpace(s.Name)||s.Tools is not {Length:<=64})throw new InvalidDataException("Register MCP servers by literal HTTP loopback address and explicit tool names.");
            // Plain http only to a literal loopback address (a name could be pointed somewhere else); anything else is
            // https, and each new host asks before Mason talks to it (§11).
            bool loopback=Uri.TryCreate(s.Endpoint,UriKind.Absolute,out var uri)&&uri.Scheme=="http"&&IPAddress.TryParse(uri.Host.Trim('[',']'),out var ip)&&IPAddress.IsLoopback(ip)&&uri.UserInfo.Length==0&&uri.Fragment.Length==0;
            if(!loopback&&!Secure().IsMatch(s.Endpoint))
                throw new InvalidDataException("Register an MCP server by its https address, or its http address on this computer such as http://127.0.0.1:8088/mcp.");
            foreach(var (header,value) in s.Headers??[])
                if(header.Length==0||header.IndexOfAny([':','\r','\n',' '])>=0||value==null||value.IndexOfAny(['\r','\n'])>=0)throw new InvalidDataException("A header of "+s.Name+" is not valid.");
    }
    /// <summary>The host of an HTTPS server, or empty for one on this computer or started as a program.</summary>
    internal static string RemoteHost(McpRegistration server)=>server.Executable==null&&server.Endpoint.StartsWith("https://",StringComparison.OrdinalIgnoreCase)&&Uri.TryCreate(server.Endpoint,UriKind.Absolute,out var uri)?uri.Host.ToLowerInvariant():"";

    // A stdio server stays running for the session (§11): started once, then every request goes to it in turn.
    sealed class Pooled(CodeMcpStdio link){public CodeMcpStdio Link{get;}=link;public SemaphoreSlim Turn{get;}=new(1,1);}
    static readonly Dictionary<string,Pooled> pool=new(StringComparer.Ordinal);
    static int nextId=100;
    static CodeMcp(){AppDomain.CurrentDomain.ProcessExit+=(_,_)=>StopAll();}
    static string PoolKey(McpRegistration s)=>s.Name+"\x1f"+s.Executable+"\x1f"+string.Join("\x1f",s.Arguments??[]);
    /// <summary>Ends every stdio server kept running.</summary>
    internal static void StopAll(){List<Pooled> all;lock(pool){all=[..pool.Values];pool.Clear();}foreach(var item in all)item.Link.Dispose();}
    internal static int Running{get{lock(pool)return pool.Count;}}

    internal static async Task<string> Request(McpRegistration server,string? tool,JsonElement arguments,CancellationToken ct,bool resources=false,string? uri=null,bool discover=false,string? home=null,bool signIn=true)
    {
        if(tool!=null&&!server.Tools.Contains(tool,StringComparer.Ordinal))throw new UnauthorizedAccessException("Tool is outside the registered allowlist.");
        if(uri!=null && server.Resources?.Contains(uri,StringComparer.Ordinal)!=true)throw new UnauthorizedAccessException("Resource is outside the registered allowlist.");
        int baseId=Interlocked.Add(ref nextId,32);
        if(server.Executable!=null){
            Pooled? slot;string key=PoolKey(server);
            lock(pool){if(pool.TryGetValue(key,out slot)&&!slot.Link.Alive){pool.Remove(key);slot.Link.Dispose();slot=null;}}
            if(slot==null){
                var started=new CodeMcpStdio(server);
                try{
                    var hello=await started.Send("initialize",Hello,1,server.Timeout,ct);
                    if(!hello.TryGetProperty("protocolVersion",out var version)||version.GetString()!=ProtocolVersion)throw new InvalidDataException("Unsupported MCP protocol version.");
                    await started.Send("notifications/initialized",new{},null,server.Timeout,ct);
                }catch{started.Dispose();throw;}
                lock(pool){if(!pool.TryGetValue(key,out slot)){slot=new(started);pool[key]=slot;started=null;}}
                started?.Dispose();
            }
            await slot.Turn.WaitAsync(ct);
            try{return await Operate((method,parameters,id)=>slot.Link.Send(method,parameters,id,server.Timeout,ct),server,tool,arguments,resources,uri,discover,baseId);}
            catch(Exception e) when(e is not UnauthorizedAccessException){
                // A stdio server that failed mid-request is started again next time.
                lock(pool){if(pool.TryGetValue(key,out var same)&&same==slot)pool.Remove(key);}
                slot.Link.Dispose();throw;
            }
            finally{try{slot.Turn.Release();}catch(ObjectDisposedException){}}
        }
        using var handler=new HttpClientHandler{AllowAutoRedirect=false,UseProxy=false,UseCookies=false};
        using var client=new HttpClient(handler){Timeout=System.Threading.Timeout.InfiniteTimeSpan,MaxResponseContentBufferSize=ReplyLimit};
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
        string? session=null;
        bool authorized=server.Headers?.Keys.Any(h=>h.Equals("Authorization",StringComparison.OrdinalIgnoreCase))==true;
        // OAuth (§11): a token from an earlier sign-in goes with every request to an HTTPS server; a 401 starts the sign-in once.
        string tokenHome=home??CodeDataHome.Path;
        bool signsIn=!authorized&&RemoteHost(server).Length>0;
        string? bearer=signsIn?await CodeMcpOAuth.AccessToken(tokenHome,server.Endpoint,ct):null;
        async Task<HttpResponseMessage> Post(string body,string method,CancellationToken token){
            using var request=new HttpRequestMessage(HttpMethod.Post,server.Endpoint){Content=new StringContent(body,Encoding.UTF8,"application/json")};
            foreach(var (header,value) in server.Headers??[])request.Headers.TryAddWithoutValidation(header,value);
            if(bearer!=null)request.Headers.TryAddWithoutValidation("Authorization","Bearer "+bearer);
            if(session!=null)request.Headers.Add("Mcp-Session-Id",session);
            if(method!="initialize")request.Headers.Add("MCP-Protocol-Version",ProtocolVersion);
            return await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token);
        }
        async Task<JsonElement> Send(string method,object parameters,int? id)
        {
            var msg=new Dictionary<string,object>{{"jsonrpc","2.0"},{"method",method},{"params",parameters}};
            if(id.HasValue)msg["id"]=id.Value;
            var body=JsonSerializer.Serialize(msg);
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(server.Timeout);
            try{
                var response=await Post(body,method,timeout.Token);
                if(response.StatusCode==HttpStatusCode.Unauthorized&&signsIn&&signIn){
                    var challenge=response.Headers.WwwAuthenticate.ToString();response.Dispose();
                    bearer=(await CodeMcpOAuth.SignIn(tokenHome,server.Endpoint,challenge,300,ct)).AccessToken;
                    timeout.CancelAfter(server.Timeout);
                    response=await Post(body,method,timeout.Token);
                }
                using(response){
                    if(!response.IsSuccessStatusCode)throw new HttpRequestException(server.Name+" answered "+method+" with HTTP "+(int)response.StatusCode+".");
                    if(method=="initialize"&&response.Headers.TryGetValues("Mcp-Session-Id",out var ids))session=ids.Single();
                    if(!id.HasValue)return default;
                    bool sse=response.Content.Headers.ContentType?.MediaType=="text/event-stream";
                    using var stream=await response.Content.ReadAsStreamAsync(timeout.Token);
                    using var reader=new StreamReader(stream,Encoding.UTF8);
                    var buffer=new char[2048];var pending=new StringBuilder();int seen=0,n;
                    while((n=await reader.ReadAsync(buffer,timeout.Token))>0){
                        if((seen+=n)>ReplyLimit)throw new InvalidDataException("MCP reply too large.");
                        pending.Append(buffer,0,n);
                        if(!sse)continue;
                        var normalized=pending.ToString().Replace("\r\n","\n");
                        int end;
                        while((end=normalized.IndexOf("\n\n",StringComparison.Ordinal))>=0){
                            var json=string.Join("\n",normalized[..end].Split('\n').Where(l=>l.StartsWith("data:")).Select(l=>l[5..].TrimStart()));
                            if(json.Length>0 && Match(json,id.Value) is {} hit)return hit;
                            normalized=normalized[(end+2)..];
                        }
                        pending.Clear().Append(normalized);
                    }
                    if(sse){var json=string.Join("\n",pending.ToString().Replace("\r\n","\n").Split('\n').Where(l=>l.StartsWith("data:")).Select(l=>l[5..].TrimStart()));if(json.Length>0&&Match(json,id.Value) is {} last)return last;}
                    else if(Match(pending.ToString(),id.Value) is {} result)return result;
                    throw new InvalidDataException("Missing MCP response for the requested operation.");
                }
            }catch(OperationCanceledException) when(!ct.IsCancellationRequested){throw new TimeoutException(server.Name+" did not answer "+method+" within "+(int)server.Timeout.TotalSeconds+" seconds.");}
        }
        try{
            var hello=await Send("initialize",Hello,1);
            if(hello.GetProperty("protocolVersion").GetString()!=ProtocolVersion)throw new InvalidDataException("Unsupported MCP protocol version.");
            await Send("notifications/initialized",new{},null);
            return await Operate(Send,server,tool,arguments,resources,uri,discover,baseId);
        }finally{
            if(session!=null)try{using var end=new HttpRequestMessage(HttpMethod.Delete,server.Endpoint);end.Headers.Add("Mcp-Session-Id",session);end.Headers.Add("MCP-Protocol-Version",ProtocolVersion);
                foreach(var (header,value) in server.Headers??[])end.Headers.TryAddWithoutValidation(header,value);if(bearer!=null)end.Headers.TryAddWithoutValidation("Authorization","Bearer "+bearer);
                using var quick=new CancellationTokenSource(TimeSpan.FromSeconds(5));using var closed=await client.SendAsync(end,quick.Token);}catch(Exception e) when(e is HttpRequestException or OperationCanceledException){}
        }
    }
    static readonly object Hello=new{protocolVersion=ProtocolVersion,capabilities=new{},clientInfo=new{name="Mason Agent",version="2.0"}};
    static JsonElement? Match(string json,int id){
        using var doc=JsonDocument.Parse(json);var root=doc.RootElement;
        if(!root.TryGetProperty("id",out var got)||got.ValueKind!=JsonValueKind.Number||!got.TryGetInt32(out var number)||number!=id)return null;
        if(root.TryGetProperty("error",out var error))throw new InvalidDataException("MCP error: "+error);
        return root.GetProperty("result").Clone();
    }
    static async Task<string> Operate(Func<string,object,int?,Task<JsonElement>> send,McpRegistration server,string? tool,JsonElement arguments,bool resources,string? uri,bool discover,int baseId)
    {
        if(uri!=null){var read=await send("resources/read",new{uri},baseId);return read.GetRawText();}
        if(tool!=null){
            var result=await send("tools/call",new{name=tool,arguments=arguments.ValueKind==JsonValueKind.Object?arguments:JsonSerializer.SerializeToElement(new{})},baseId);
            if(result.TryGetProperty("isError",out var error)&&error.ValueKind==JsonValueKind.True)throw new InvalidDataException("MCP tool failed: "+result);
            return result.GetRawText();
        }
        var found=new List<JsonElement>();string? cursor=null;
        for(int page=0;page<16;page++){
            var listed=await send(resources?"resources/list":"tools/list",cursor==null?(object)new{}:new{cursor},baseId+1+page);
            if(resources)found.AddRange(listed.GetProperty("resources").EnumerateArray().Where(t=>discover||server.Resources?.Contains(t.GetProperty("uri").GetString()!)==true));
            else found.AddRange(listed.GetProperty("tools").EnumerateArray().Where(t=>discover||server.Tools.Contains(t.GetProperty("name").GetString())));
            cursor=listed.TryGetProperty("nextCursor",out var token)?token.GetString():null;
            if(string.IsNullOrEmpty(cursor))return JsonSerializer.Serialize(found);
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
    public static List<McpRegistration> ReadAll(string root)
    {
        var path=Path_(root);
        if(!File.Exists(path))return [];
        return JsonSerializer.Deserialize<List<McpRegistration>>(File.ReadAllText(path),new JsonSerializerOptions{PropertyNameCaseInsensitive=true})??[];
    }
    public static void Save(string root,IReadOnlyList<McpRegistration> servers)
    {
        if(servers.Count>16||servers.Select(s=>s.Name).Distinct(StringComparer.Ordinal).Count()!=servers.Count)throw new InvalidDataException("Register up to 16 MCP servers with distinct names.");
        foreach(var s in servers.Where(s=>s.Enabled))CodeMcp.Validate(s);
        Directory.CreateDirectory(root);
        var path=Path_(root);var temp=path+"."+Guid.NewGuid().ToString("N")[..8]+".tmp";
        var json=JsonSerializer.Serialize(servers,new JsonSerializerOptions{WriteIndented=true,DefaultIgnoreCondition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull});
        if(Encoding.UTF8.GetByteCount(json)>262144)throw new InvalidDataException("MCP configuration exceeds 256 KiB.");
        File.WriteAllText(temp,json);File.Move(temp,path,true);
    }
    /// <summary>The servers in use: switched-on registrations and the switched-on servers of enabled bundles.</summary>
    public static McpRegistration[] Active(string root)=>CodeMcp.Read(root);
    /// <summary>Calls one allowed tool with JSON object arguments. The caller has asked the user first.</summary>
    public static Task<string> Call(McpRegistration server,string tool,JsonElement arguments,CancellationToken ct,string? home=null)=>CodeMcp.Request(server,tool,arguments,ct,home:home);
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
    public static string FormatHeaders(McpRegistration? server)=>string.Join("\n",(server?.Headers??[]).Select(h=>h.Key+": "+h.Value));
    /// <summary>A time limit as typed: empty is the default 20 seconds.</summary>
    public static double ParseTimeout(string text)=>text.Trim().Length==0?20:double.TryParse(text.Trim(),System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out var seconds)&&seconds is >=1 and <=600?seconds:throw new InvalidDataException("An MCP server's time limit is 1 to 600 seconds.");
}
