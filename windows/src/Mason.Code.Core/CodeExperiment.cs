using System.Text.RegularExpressions;

namespace Mason.Code;

public sealed record ExperimentOrigin(string Parent,Guid Session,Guid? Turn,string Revision);
public sealed record ExperimentHunk(string Title,string Patch,string Id);

public static class CodeExperiment
{
    internal static Task<string> Git(CodeWorkspace scope,IEnumerable<string> args,CancellationToken ct,string input="",string? index=null,bool raw=false,bool snapshotIdentity=true,GitUse use=GitUse.Look) =>
        CodeOwnGit.Ask(scope.Root,(snapshotIdentity?new[]{"-c","user.name=Mason Experiment","-c","user.email=mason@localhost"}:[]).Concat(args),ct,input,index,raw,use,90);

    /// <summary>The project as it stands, as a Git tree. <paramref name="use"/> is Add when the tree is for a commit the user asked for.</summary>
    internal static async Task<string> Snapshot(CodeWorkspace scope,CancellationToken ct,GitUse use=GitUse.Look)
    {
        var files=(await CodeGit.FullStatus(scope.Root,ct)).Files;
        var paths=files.SelectMany(f=>f.PreviousPath==null?new[]{f.Path}:new[]{f.Path,f.PreviousPath}).Distinct(StringComparer.Ordinal).ToArray();
        if(paths.Length>2000)throw new InvalidDataException("The experiment exceeds 2,000 changed paths.");
        foreach(var path in paths)scope.Resolve(path);
        string index=Path.Combine(Path.GetTempPath(),"mason-index-"+Guid.NewGuid().ToString("N"));
        try {
            await Git(scope,["read-tree","HEAD"],ct,index:index);
            if(paths.Length>0)
                await Git(scope,["add","--all","--pathspec-from-file=-","--pathspec-file-nul"],ct,string.Join('\0',paths)+"\0",index,use:use);
            return await Git(scope,["write-tree"],ct,index:index);
        } finally {if(File.Exists(index))File.Delete(index);if(File.Exists(index+".lock"))File.Delete(index+".lock");}
    }
    public static async Task<ExperimentOrigin> Fork(CodeSession session,string destination,string branch,CancellationToken ct)
    {
        var parent=new CodeWorkspace(session.Workspace);
        var head=await Git(parent,["rev-parse","HEAD"],ct);
        string tree=await Snapshot(parent,ct);
        if(tree!=await Snapshot(parent,ct) || head!=await Git(parent,["rev-parse","HEAD"],ct))
            throw new IOException("The checkout changed while capturing the experiment. Retry.");
        string revision=await Git(parent,["-c","commit.gpgsign=false","commit-tree",tree,"-p",head,"-m","Mason experiment starting state"],ct);
        await CodeWorktree.Create(parent.Root,destination,branch,ct,revision);
        return new(parent.Root,session.Id,session.Turns.LastOrDefault()?.Id,revision);
    }
    /// <summary>The session that goes on in the worktree: the conversation, its requests and the plan travel with it.</summary>
    public static CodeSession Continue(CodeStore store,CodeSession session,string destination,ExperimentOrigin origin,string title)
    {
        var fork=store.New(destination);fork.Experiment=origin;fork.Title=title;fork.Model=session.Model;fork.AskedForImages=session.AskedForImages;
        fork.Permission=session.Permission;fork.Mode=session.Mode;fork.Milestones=session.Milestones.ToArray();
        fork.Messages.AddRange(session.Messages);
        fork.Turns.AddRange(session.Turns.Where(t=>!t.Rewound).Select(t=>new CodeTurn{Role=t.Role,Text=t.Text,Evidence=t.Evidence,MessageIndex=t.MessageIndex}));
        fork.Shell=session.Shell;fork.ShellExecutable=session.ShellExecutable;fork.Reasoning=session.Reasoning;
        store.Save(fork);
        return fork;
    }
    public static async Task<string[]> Changed(CodeWorkspace fork,ExperimentOrigin origin,CancellationToken ct,bool forCommit=false)
    {
        string tree=await Snapshot(fork,ct,forCommit?GitUse.Add:GitUse.Look);
        var raw=await Git(fork,["diff","--no-ext-diff","--no-textconv","--no-renames","--name-only","-z",origin.Revision,tree,"--"],ct,raw:true);
        var paths=raw.Split('\0',StringSplitOptions.RemoveEmptyEntries);
        foreach(var path in paths)fork.Resolve(path);
        return paths;
    }
    public static async Task<ExperimentHunk[]> Hunks(CodeWorkspace fork,ExperimentOrigin origin,string path,CancellationToken ct,bool forCommit=false)
    {
        path=fork.Relative(fork.Resolve(path));
        var tree=await Snapshot(fork,ct,forCommit?GitUse.Add:GitUse.Look);
        var diff=await Git(fork,["diff","--no-color","--no-ext-diff","--no-textconv","--no-renames","--binary",origin.Revision,tree,"--",path],ct,raw:true);
        if(diff.Length==0)return [];
        var matches=Regex.Matches(diff,@"(?m)^@@ [-+0-9, ]+ @@[^\n]*");
        ExperimentHunk Hunk(string title,string patch)=>new(title,patch,CodeProtocol.Hash(System.Text.Encoding.UTF8.GetBytes(patch)));
        if(matches.Count==0 || diff.Contains("\nnew file mode ") || diff.Contains("\ndeleted file mode ") || diff.Contains("\nold mode "))
            return [Hunk("Whole file · "+path,diff)];
        var header=diff[..matches[0].Index];
        return matches.Select((m,i)=>Hunk(m.Value,header+diff[m.Index..(i+1<matches.Count?matches[i+1].Index:diff.Length)])).ToArray();
    }
    public static async Task Apply(CodeWorkspace fork,ExperimentOrigin origin,string path,string selected,CancellationToken ct)
    {
        var patch=(await Hunks(fork,origin,path,ct)).SingleOrDefault(h=>h.Id==selected)??throw new IOException("The experiment changed. Review the hunk again.");
        var parent=new CodeWorkspace(origin.Parent);parent.Resolve(path);
        if(patch.Title.StartsWith("@@",StringComparison.Ordinal))
        {
            var file=parent.Read(path);
            var lines=Lines(file.Content);var ops=Ops(patch);
            var expected=ops.Where(x=>x.Op!='+').ToArray();
            var matches=Enumerable.Range(0,Math.Max(0,lines.Length-expected.Length+1)).Where(at=>Fits(lines,expected,at)).Take(2).ToArray();
            if(expected.Length==0 || matches.Length!=1)throw new IOException("The target hunk is missing or ambiguous in the parent. Review the current diff.");
            parent.Edit(path,file.Sha256,file.Content,Rebuilt(lines,[(matches[0],ops)]),(_,_)=>{});return;
        }
        await Whole(parent,patch.Patch,ct);
    }

    /// <summary>Applies everything the experiment changed in one file, or nothing: the file is written once, when every change
    /// fits (docs/design/review-fixes.md §24).</summary>
    public static async Task ApplyFile(CodeWorkspace fork,ExperimentOrigin origin,string path,CancellationToken ct)
    {
        path=fork.Relative(fork.Resolve(path));
        var parent=new CodeWorkspace(origin.Parent);var target=parent.Resolve(path);
        IOException Changed(Exception? e=null)=>new(path+" changed in the project since, so its changes do not fit and nothing was changed.",e);
        if(await Task.Run(()=>CopyPointed(fork,origin,path,target,ct),ct) is {} copied){if(copied)return;throw Changed();}
        var hunks=await Hunks(fork,origin,path,ct);
        if(hunks.Length==0)throw new ArgumentException(path+" has no changes to apply.");
        if(!hunks[0].Title.StartsWith("@@",StringComparison.Ordinal))
        {
            try{await Whole(parent,hunks[0].Patch,ct);}catch(InvalidDataException e){throw Changed(e);}
            return;
        }
        if(!File.Exists(target))throw Changed();
        var file=parent.Read(path);var lines=Lines(file.Content);
        var parts=hunks.Select(h=>(At:Math.Max(0,int.Parse(Regex.Match(h.Title,@"-(\d+)").Groups[1].Value,System.Globalization.CultureInfo.InvariantCulture)-1),Ops:Ops(h))).ToArray();
        var expected=parts.Select(p=>p.Ops.Where(x=>x.Op!='+').ToArray()).ToArray();
        // Where the patch says when every part fits there, as in a file that did not change since; otherwise each part has
        // to fit in one place only, below the one before it.
        var at=parts.Select(p=>p.At).ToArray();
        if(!parts.Select((p,k)=>Fits(lines,expected[k],p.At) && (expected[k].Length>0 || lines.Length==0)).All(f=>f))
            for(int k=0,from=0;k<parts.Length;k++) {
                var places=Enumerable.Range(0,Math.Max(0,lines.Length-expected[k].Length+1)).Where(i=>Fits(lines,expected[k],i)).Take(2).ToArray();
                if(expected[k].Length==0 || places.Length!=1 || places[0]<from)throw Changed();
                at[k]=places[0];from=places[0]+expected[k].Length;
            }
        parent.Edit(path,file.Sha256,file.Content,Rebuilt(lines,at.Zip(parts,(i,p)=>(i,p.Ops)).ToArray()),(_,_)=>{});
    }

    /// <summary>A Git LFS file is copied as it is: the repository holds only a pointer to it, and that is no text a patch could
    /// change. Null when this is not such a file, false when the project's file is no longer the one the experiment began with.</summary>
    static bool? CopyPointed(CodeWorkspace fork,ExperimentOrigin origin,string path,string target,CancellationToken ct)
    {
        if(!CodeOwnGit.Pointed(fork.Root,CodeOwnGit.Programs(fork.Root,ct),origin.Revision,[path],ct).TryGetValue(path,out var began))return null;
        string source=fork.Resolve(path);
        static string Hash(string file){using var stream=File.OpenRead(file);return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));}
        if(!File.Exists(target)||Hash(target)!=began.Hash)return false;
        if(!File.Exists(source)){File.Delete(target);return true;}
        var temp=target+".mason-"+Guid.NewGuid().ToString("N")[..8];
        try{File.Copy(source,temp);File.Move(temp,target,true);}finally{File.Delete(temp);}
        return true;
    }

    // git apply checks the hunk's original context. The user's index is left intact.
    static async Task Whole(CodeWorkspace parent,string patch,CancellationToken ct)
    {
        await Git(parent,["apply","--check","--whitespace=nowarn","-"],ct,patch);
        await Git(parent,["apply","--whitespace=nowarn","-"],ct,patch);
    }

    static string Body(string line)=>line.TrimEnd('\r','\n');
    static string[] Lines(string text)=>Regex.Matches(text,@"[^\r\n]*(?:\r\n|\n|\r|$)").Select(m=>m.Value).Where(l=>l.Length>0).ToArray();
    static (char Op,string Text,bool End)[] Ops(ExperimentHunk hunk)
    {
        var ops=new List<(char Op,string Text,bool End)>();
        foreach(string l in hunk.Patch.ReplaceLineEndings("\n").Split('\n').SkipWhile(l=>!l.StartsWith("@@ ")).Skip(1).Where(l=>l.Length>0)) {
            if(l.StartsWith(@"\ No newline") && ops.Count>0){var previous=ops[^1];ops[^1]=(previous.Op,previous.Text,false);continue;}
            if(l[0] is not (' ' or '-' or '+'))throw new InvalidDataException("Unsupported hunk record.");
            ops.Add((l[0],l[1..],true));
        }
        return ops.ToArray();
    }
    static bool Fits(string[] lines,(char Op,string Text,bool End)[] expected,int at)=>at+expected.Length<=lines.Length &&
        expected.Select((x,k)=>Body(lines[at+k])==x.Text && (lines[at+k].Length>Body(lines[at+k]).Length)==x.End).All(b=>b);
    /// <summary>The text with these parts changed, each at its line. New lines take the line ending of the text around them.</summary>
    static string Rebuilt(string[] lines,(int At,(char Op,string Text,bool End)[] Ops)[] parts)
    {
        var rebuilt=new System.Text.StringBuilder();int i=0;
        foreach(var (at,ops) in parts) {
            while(i<at)rebuilt.Append(lines[i++]);
            string ending=lines.Skip(at).Concat(lines).Select(l=>l[Body(l).Length..]).FirstOrDefault(e=>e.Length>0)??Environment.NewLine;
            foreach(var op in ops) {
                if(op.Op==' ')rebuilt.Append(lines[i++]);
                else if(op.Op=='-')i++;
                else rebuilt.Append(op.Text).Append(op.End?ending:"");
            }
        }
        while(i<lines.Length)rebuilt.Append(lines[i++]);
        return rebuilt.ToString();
    }
}
