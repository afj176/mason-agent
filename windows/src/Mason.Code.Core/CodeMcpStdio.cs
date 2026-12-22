using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Mason.Code;

/// <summary>A server started as a program: one JSON message per line on its standard input and output. It stays running
/// for the session (docs/design/harness-parity.md §11); each request has the server's own time limit.</summary>
internal sealed class CodeMcpStdio : IDisposable
{
    const int ReplyLimit = 1024 * 1024;
    readonly Process child;
    readonly string name;
    readonly CancellationTokenSource lifetime = new();
    readonly Task drain;
    readonly StringBuilder pending = new();
    int disposed;
    public CodeMcpStdio(McpRegistration registration)
    {
        string executable=registration.Executable!;name=registration.Name;
        var start=new ProcessStartInfo(executable){UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=Path.GetDirectoryName(executable)!,
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardInputEncoding=new UTF8Encoding(false),
            StandardOutputEncoding=new UTF8Encoding(false,true)};
        foreach(var arg in registration.Arguments??[])start.ArgumentList.Add(arg);
        foreach(var variable in new[]{"NODE_OPTIONS","NODE_PATH","PYTHONPATH","PYTHONHOME"})start.Environment.Remove(variable);
        child=Process.Start(start)??throw new IOException("Could not start registered MCP server.");
        drain=child.StandardError.BaseStream.CopyToAsync(Stream.Null,lifetime.Token);
    }
    public bool Alive => Volatile.Read(ref disposed) == 0 && !child.HasExited;
    public async Task<JsonElement> Send(string method,object parameters,int? id,TimeSpan timeout,CancellationToken token)
    {
        var message=new Dictionary<string,object>{{"jsonrpc","2.0"},{"method",method},{"params",parameters}};
        if(id!=null)message["id"]=id;
        string line=JsonSerializer.Serialize(message);
        if(line.Length>32768)throw new InvalidDataException("MCP request exceeds 32 KiB.");
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token,lifetime.Token);deadline.CancelAfter(timeout);
        try
        {
            await child.StandardInput.WriteLineAsync(line.AsMemory(),deadline.Token);
            await child.StandardInput.FlushAsync(deadline.Token);
            if(id==null)return default;
            var buffer=new char[4096];int received=0;
            while(true)
            {
                int end;
                while((end=pending.ToString().IndexOf('\n'))>=0)
                {
                    var text=pending.ToString(0,end).Trim();pending.Remove(0,end+1);
                    if(text.Length==0)continue;
                    using var record=JsonDocument.Parse(text);var root=record.RootElement;
                    if(!root.TryGetProperty("id",out var found)||found.ValueKind!=JsonValueKind.Number||!found.TryGetInt32(out var number)||number!=id)continue;
                    if(root.TryGetProperty("error",out var error))throw new InvalidDataException("MCP error: "+error);
                    return root.GetProperty("result").Clone();
                }
                int count=await child.StandardOutput.ReadAsync(buffer,deadline.Token);
                if(count<=0)throw new IOException(name+" stopped before answering "+method+".");
                if((received+=count)>ReplyLimit)throw new InvalidDataException("The reply from "+name+" is larger than 1 MiB.");
                pending.Append(buffer,0,count);
            }
        }
        catch(OperationCanceledException) when(!token.IsCancellationRequested){throw new TimeoutException(name+" did not answer "+method+" within "+(int)timeout.TotalSeconds+" seconds.");}
        catch(IOException) when(child.HasExited){throw new IOException(name+" stopped before answering "+method+".");}
    }
    public void Dispose()
    {
        if(Interlocked.Exchange(ref disposed,1)!=0)return;
        // A well-behaved server exits when its input ends.
        try{child.StandardInput.Close();}catch(IOException){}catch(InvalidOperationException){}
        try{if(!child.WaitForExit(250))child.Kill(true);}catch(InvalidOperationException){}catch(System.ComponentModel.Win32Exception){}
        lifetime.Cancel();
        try{drain.GetAwaiter().GetResult();}catch(Exception e) when(e is IOException or OperationCanceledException or ObjectDisposedException){}
        child.Dispose();lifetime.Dispose();
    }
}
