using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mason.Code;

internal sealed record CodeSearchMatch(string Path,int Line,string Text);
/// <summary>A line search_files reports: a match (":" in the output) or a context line ("-").</summary>
internal sealed record CodeGrepLine(string Path,int Line,string Text,bool Match);
/// <summary>docs/design/harness-parity.md §7: a search with the options Claude Code's Grep has, as on Linux and macOS. The
/// pattern is literal unless <see cref="Regex"/>; case-insensitive unless <see cref="CaseSensitive"/>; lines around each
/// match come with <see cref="Context"/>; <see cref="Mode"/> is lines, files or count.</summary>
internal sealed record CodeGrep(string Pattern,string Under=".",string? Glob=null,bool Regex=false,bool CaseSensitive=false,int Context=0,string Mode="lines");

/// <summary>search_files and search_next. ripgrep finds the matching lines when it is installed or bundled; the built-in
/// scanner otherwise. Both are handed exactly the files the ignore rules leave, so they give the same result.</summary>
internal sealed class CodeRepositorySearch(CodeWorkspace scope) : IDisposable
{
    /// <summary>Matches per page (harness-speed §3: 100, with search_next for the rest).</summary>
    public const int PageMatches=100;
    /// <summary>The largest file read_file pages through (harness-parity §5).</summary>
    const int MaxBytes=64*1024*1024;
    /// <summary>Whether search uses ripgrep when one is found; checks switch it off to compare.</summary>
    internal static bool UseRipgrep=true;
    CodeGrep? last;

    public static CodeGrep Query(JsonElement a)
    {
        static string? Text(JsonElement a,string key)=>a.TryGetProperty(key,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString():null;
        static bool Flag(JsonElement a,string key)=>a.TryGetProperty(key,out var v)&&(v.ValueKind==JsonValueKind.True||v.ValueKind==JsonValueKind.String&&v.GetString()=="true");
        // pattern is the name the spec uses; query is still read for saved sessions and models that learned it.
        var pattern=Text(a,"pattern")??Text(a,"query")??throw new ArgumentException("search_files needs a pattern.");
        var mode=Text(a,"output_mode")??"lines";
        if(mode is not ("lines" or "files" or "count"))throw new ArgumentException("output_mode is lines, files or count.");
        int context=a.TryGetProperty("context",out var c)&&c.ValueKind==JsonValueKind.Number&&c.TryGetInt32(out var n)?Math.Clamp(n,0,20):0;
        return new(pattern,Text(a,"path") is {Length:>0} p?p:".",Text(a,"glob")?.Trim() is {Length:>0} g?g:null,Flag(a,"regex"),Flag(a,"case_sensitive"),context,mode);
    }

    /// <summary>search_files: the first page, as text the model reads.</summary>
    public string Search(CodeGrep query,CancellationToken ct){last=query;return Report(query,0,ct);}
    /// <summary>search_next: the page from the cursor the last search returned.</summary>
    public string Next(string cursor,CancellationToken ct)
    {
        if(last==null)throw new ArgumentException("search_next continues a search_files call, and this request has not made one.");
        if(cursor.Length is 0 or > 9 || !cursor.All(char.IsAsciiDigit) || int.Parse(cursor)==0)throw new ArgumentException("search_next needs the cursor the search returned.");
        return Report(last,int.Parse(cursor),ct);
    }
    string Report(CodeGrep query,int skip,CancellationToken ct)
    {
        var lines=Grep(query,skip,query.Mode=="lines"?PageMatches:100_000,out int matched,ct);
        var found=new StringBuilder();
        if(query.Mode=="lines")
        {
            string lastPath="";int lastLine=0;
            foreach(var line in lines)
            {
                if(query.Context>0 && lastPath.Length>0 && (line.Path!=lastPath || line.Line!=lastLine+1))found.Append("--\n");
                found.Append(line.Path).Append(line.Match?':':'-').Append(line.Line).Append(line.Match?": ":"- ").Append(line.Text).Append('\n');
                lastPath=line.Path;lastLine=line.Line;
            }
            if(matched>=PageMatches)found.Append("[There may be more matches. Continue with search_next and cursor \""+(skip+PageMatches)+"\".]");
        }
        else
        {
            var counts=new List<(string Path,int Count)>();
            foreach(var line in lines.Where(l=>l.Match))
            {
                if(counts.Count==0 || counts[^1].Path!=line.Path)counts.Add((line.Path,0));
                counts[^1]=(counts[^1].Path,counts[^1].Count+1);
            }
            foreach(var (path,count) in counts)found.Append(query.Mode=="files"?path+"\n":path+": "+count+"\n");
        }
        return found.Length==0?(skip>0?"No more matches.":"No matches."):found.ToString().TrimEnd('\n');
    }

    /// <summary>Matching lines (with context lines) in file order, skipping the first <paramref name="skip"/> matches.</summary>
    internal List<CodeGrepLine> Grep(CodeGrep query,int skip,int limit,out int matched,CancellationToken ct)
    {
        if(string.IsNullOrEmpty(query.Pattern) || query.Pattern.Length>400)throw new ArgumentException("Search for a pattern of 1–400 characters.");
        Regex? pattern=null;
        if(query.Regex)
        {
            try{pattern=new Regex(query.Pattern,(query.CaseSensitive?RegexOptions.None:RegexOptions.IgnoreCase)|RegexOptions.CultureInvariant,TimeSpan.FromSeconds(2));}
            catch(ArgumentException error){throw new ArgumentException("The pattern is not a valid regular expression ("+error.Message+"). Leave regex out to search for the text as written.");}
        }
        int context=Math.Clamp(query.Context,0,20);
        var paths=Files(query.Under,query.Glob,ct);
        Dictionary<string,HashSet<int>>? byRipgrep=UseRipgrep && Ripgrep() is {} rg?RipgrepMatches(rg,query,paths,ct):null;
        var output=new List<CodeGrepLine>();int seen=0;
        foreach(var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            HashSet<int>? rgLines=null;
            if(byRipgrep!=null && !byRipgrep.TryGetValue(path,out rgLines))continue;
            string content;
            try{content=ReadText(scope.Resolve(path),CodeWorkspace.FileLimit);}
            catch(Exception e) when(e is IOException or UnauthorizedAccessException or InvalidDataException or DecoderFallbackException){continue;}
            var lines=content.Split('\n');
            if(lines.Length>0 && lines[^1].Length==0)lines=lines[..^1];
            for(int i=0;i<lines.Length;i++)if(lines[i].EndsWith('\r'))lines[i]=lines[i][..^1];
            bool Matches(int index)
            {
                if(rgLines!=null)return rgLines.Contains(index+1);
                try{return pattern!=null?pattern.IsMatch(lines[index]):lines[index].Contains(query.Pattern,query.CaseSensitive?StringComparison.Ordinal:StringComparison.OrdinalIgnoreCase);}
                catch(RegexMatchTimeoutException){return false;}
            }
            int shownTo=-1;
            for(int i=0;i<lines.Length;i++)
            {
                if(!Matches(i))continue;
                if(++seen<=skip)continue;
                for(int j=Math.Max(i-context,shownTo+1);j<i;j++)output.Add(new(path,j+1,Clip(lines[j]),false));
                output.Add(new(path,i+1,Clip(lines[i]),true));
                shownTo=i;
                // Context after: lines that are not matches themselves (a match there is reported as one).
                for(int j=i+1;j<lines.Length && j<=i+context;j++)
                {
                    if(Matches(j))break;
                    output.Add(new(path,j+1,Clip(lines[j]),false));
                    shownTo=j;
                }
                if(seen-skip>=limit){matched=seen-skip;return output;}
            }
        }
        matched=Math.Max(0,seen-skip);
        return output;
    }

    /// <summary>The files a search looks at: one named file, or every file under a folder that the ignore rules leave
    /// (secrets and links skipped), narrowed by the glob, in a stable order.</summary>
    List<string> Files(string under,string? glob,CancellationToken ct)
    {
        var start=string.IsNullOrWhiteSpace(under)?".":under;
        var full=scope.Resolve(start);
        if(File.Exists(full))return [scope.Relative(full)];
        if(!Directory.Exists(full))throw new ArgumentException(start.Replace('\\','/')+" does not exist.");
        var prefix=start=="."||full.Equals(scope.Root,StringComparison.OrdinalIgnoreCase)?"":scope.Relative(full)+"/";
        var ignore=new CodeIgnore(scope.Root);
        var paths=new List<string>();var pending=new Stack<string>();pending.Push(full);
        while(pending.Count>0 && paths.Count<20_000)
        {
            ct.ThrowIfCancellationRequested();
            var folder=pending.Pop();
            IEnumerable<string> entries;
            try{CodeWorkspace.CheckLinks(folder);entries=Directory.EnumerateFileSystemEntries(folder).ToArray();}
            catch(Exception e) when(e is IOException or UnauthorizedAccessException){continue;}
            foreach(var path in entries)
            {
                FileAttributes attributes;
                try{attributes=File.GetAttributes(path);}catch(Exception e) when(e is IOException or UnauthorizedAccessException){continue;}
                if(CodeWorkspace.Forbidden(Path.GetFileName(path)) || attributes.HasFlag(FileAttributes.ReparsePoint))continue;
                bool directory=attributes.HasFlag(FileAttributes.Directory);
                var relative=scope.Relative(path);
                if(ignore.IgnoredHere(relative,directory))continue;
                if(directory){pending.Push(path);continue;}
                if(!CodeGlob.Match(glob,relative.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)?relative[prefix.Length..]:relative))continue;
                paths.Add(relative);
            }
        }
        paths.Sort(StringComparer.Ordinal);
        return paths;
    }

    /// <summary>rg.exe on PATH, or one bundled beside Mason; null when there is none.</summary>
    internal static string? Ripgrep()=>ripgrep.Value;
    static readonly Lazy<string?> ripgrep=new(()=>
    {
        foreach(var folder in new[]{AppContext.BaseDirectory,Path.Combine(AppContext.BaseDirectory,"tools")}.Concat((Environment.GetEnvironmentVariable("PATH")??"").Split(Path.PathSeparator,StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries)))
        {
            try{var candidate=Path.Combine(folder.Trim('"'),"rg.exe");if(File.Exists(candidate))return candidate;}
            catch(ArgumentException){}
        }
        return null;
    });

    /// <summary>The matching line numbers ripgrep finds in exactly these files, run directly (no shell) in batches that
    /// stay within the command-line limit.</summary>
    Dictionary<string,HashSet<int>> RipgrepMatches(string rg,CodeGrep query,List<string> paths,CancellationToken ct)
    {
        var found=new Dictionary<string,HashSet<int>>(StringComparer.Ordinal);
        for(int from=0;from<paths.Count;)
        {
            var start=new ProcessStartInfo(rg){WorkingDirectory=scope.Root,UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true,StandardOutputEncoding=new UTF8Encoding(false)};
            foreach(var argument in new[]{"--json","--no-config","--no-ignore","--hidden","--no-messages","--line-number","--crlf",query.CaseSensitive?"--case-sensitive":"--ignore-case"})start.ArgumentList.Add(argument);
            if(!query.Regex)start.ArgumentList.Add("--fixed-strings");
            start.ArgumentList.Add("--regexp");start.ArgumentList.Add(query.Pattern);start.ArgumentList.Add("--");
            int length=0;
            while(from<paths.Count && (length==0 || length+paths[from].Length<24_000)){start.ArgumentList.Add(paths[from]);length+=paths[from].Length+3;from++;}
            using var process=Process.Start(start)??throw new InvalidOperationException("ripgrep could not be started.");
            using var stop=ct.Register(()=>{try{process.Kill(true);}catch(InvalidOperationException){}});
            _=process.StandardError.ReadToEndAsync(CancellationToken.None);
            string? line;
            while((line=process.StandardOutput.ReadLine())!=null)
            {
                if(!line.StartsWith("{\"type\":\"match\"",StringComparison.Ordinal))continue;
                try
                {
                    using var item=JsonDocument.Parse(line);
                    var data=item.RootElement.GetProperty("data");
                    if(!data.GetProperty("path").TryGetProperty("text",out var p) || !data.TryGetProperty("line_number",out var n) || n.ValueKind!=JsonValueKind.Number)continue;
                    var path=p.GetString()!.Replace('\\','/');
                    if(path.StartsWith("./",StringComparison.Ordinal))path=path[2..];
                    if(!found.TryGetValue(path,out var set))found[path]=set=[];
                    set.Add(n.GetInt32());
                }
                catch(Exception e) when(e is JsonException or KeyNotFoundException or InvalidOperationException){}
            }
            process.WaitForExit();
            ct.ThrowIfCancellationRequested();
            // 0: matches, 1: none, anything else: ripgrep failed (a pattern it reads differently, say).
            if(process.ExitCode>1)throw new ArgumentException("ripgrep could not run this search: check the pattern.");
        }
        return found;
    }

    static string Clip(string line)=>line.Length<=300?line:line[..300];
    internal static string Text(string path)=>ReadText(path,MaxBytes);
    static string ReadText(string path,int limit)
    {
        using var input=File.OpenRead(path);
        if(input.Length>limit)throw new InvalidDataException(limit==MaxBytes?"Text file exceeds the 64 MiB read limit.":"File is too large to search.");
        var bytes=new byte[(int)input.Length];input.ReadExactly(bytes);
        if(bytes.Contains((byte)0))throw new InvalidDataException("Binary file.");
        return new UTF8Encoding(false,true).GetString(bytes).TrimStart('\uFEFF');
    }
    public static object Range(CodeWorkspace scope,string path,int start,int count)
    {
        if(start<1 || count is <1 or >200)throw new ArgumentException("Use a 1-based line number and 1–200 lines.");
        var lines=ReadText(scope.Resolve(path),MaxBytes).ReplaceLineEndings("\n").Split('\n');
        if(start>lines.Length)throw new ArgumentException("The starting line is past the end of the file.");
        var slice=lines.Skip(start-1).Take(count).Select((s,i)=>new{line=start+i,text=s.Length<=400?s:s[..400]+" [line clipped]"}).ToArray();
        return new{path,lines=slice,totalLines=lines.Length,nextLine=start-1+slice.Length<lines.Length?(int?)(start+slice.Length):null};
    }
    public void Dispose(){last=null;}
}
