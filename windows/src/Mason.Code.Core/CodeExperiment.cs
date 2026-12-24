using System.Text;

namespace Mason.Code;

public sealed record ExperimentOrigin(string Parent,Guid Session,Guid? Turn,string Revision);
/// <summary>One change of a file. <paramref name="Patch"/> is for reading; a file need not be UTF-8, and <see cref="Bytes"/> is what Git wrote.</summary>
public sealed record ExperimentHunk(string Title,string Patch,string Id){internal byte[] Bytes{get;init;}=[];}

public static partial class CodeExperiment
{
    internal static Task<string> Git(CodeWorkspace scope,IEnumerable<string> args,CancellationToken ct,string input="",string? index=null,bool raw=false,bool snapshotIdentity=true,GitUse use=GitUse.Look) =>
        CodeOwnGit.Ask(scope.Root,(snapshotIdentity?new[]{"-c","user.name=Mason Experiment","-c","user.email=mason@localhost"}:[]).Concat(args),ct,input,index,raw,use,90);

    /// <summary>The project as it stands, as a Git tree: every change Git lists, whatever the file's name. A link is stored as a link, and what
    /// lies behind one to a folder stays out, as does a repository of its own. <paramref name="use"/> is Add when the tree is for a commit
    /// the user asked for.</summary>
    internal static async Task<string> Snapshot(CodeWorkspace scope,CancellationToken ct,GitUse use=GitUse.Look)
    {
        var files=(await CodeGit.FullStatus(scope.Root,ct,32<<20)).Files;
        var folders=new Dictionary<string,bool>(StringComparer.OrdinalIgnoreCase);
        bool Link(string path)=>new DirectoryInfo(Path.Combine(scope.Root,path)).LinkTarget!=null;
        // Git for Windows lists the files behind a link to a folder as if they were in the project.
        bool Behind(string path)
        {
            for(int end=path.IndexOf('/');end>0;end=path.IndexOf('/',end+1))
            {
                if(!folders.TryGetValue(path[..end],out var link))folders[path[..end]]=link=Link(path[..end]);
                if(link)return true;
            }
            return false;
        }
        var paths=files.SelectMany(f=>f.PreviousPath==null?new[]{f.Path}:new[]{f.Path,f.PreviousPath}).Distinct(StringComparer.Ordinal).Where(p=>!p.EndsWith('/')&&!Behind(p)).ToArray();
        if(paths.Length>2000)throw new InvalidDataException("The experiment exceeds 2,000 changed paths.");
        // One that isn't there can have a folder in its place, or be staged only, so that HEAD doesn't know it.
        var there=paths.ToLookup(p=>File.Exists(Path.Combine(scope.Root,p))||Link(p));
        static string Names(IEnumerable<string> names)=>string.Concat(names.Select(n=>n+"\0"));
        string index=Path.Combine(Path.GetTempPath(),"mason-index-"+Guid.NewGuid().ToString("N"));
        try {
            await Git(scope,["read-tree","HEAD"],ct,index:index);
            if(there.Contains(false))await Git(scope,["update-index","--force-remove","-z","--stdin"],ct,Names(there[false]),index);
            // None of these is ignored, or Git would not list it; "--force" is for one the user added all the same.
            if(there.Contains(true))await Git(scope,["add","--force","--pathspec-from-file=-","--pathspec-file-nul"],ct,Names(there[true]),index,use:use);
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
    public static async Task<string[]> Changed(CodeWorkspace fork,ExperimentOrigin origin,CancellationToken ct,bool forCommit=false) =>
        (await Look(fork,origin,ct,forCommit)).Files.Select(f=>f.Path).ToArray();
    public static async Task<ExperimentHunk[]> Hunks(CodeWorkspace fork,ExperimentOrigin origin,string path,CancellationToken ct,bool forCommit=false)
    {
        path=Inside(path);
        return await Hunks(fork,origin,await Snapshot(fork,ct,forCommit?GitUse.Add:GitUse.Look),path,ct);
    }
    internal static async Task<ExperimentHunk[]> Hunks(CodeWorkspace fork,ExperimentOrigin origin,string tree,string path,CancellationToken ct)
    {
        var diff=await Task.Run(()=>Diff(fork,origin,tree,path,ct),ct);
        if(diff.Length==0)return [];
        ExperimentHunk Hunk(string title,byte[] patch)=>new(title,Readable(patch),CodeProtocol.Hash(patch)){Bytes=patch};
        if(CodePatchPlaces.OnePiece(diff))return [Hunk("Whole file · "+path,diff)];
        var starts=CodePatchPlaces.Starts(diff);
        return starts.Select((at,i)=>Hunk(Readable(diff[at..Array.IndexOf(diff,(byte)'\n',at)]).TrimEnd('\r'),
            [..diff.AsSpan(0,starts[0]),..diff.AsSpan(at..(i+1<starts.Count?starts[i+1]:diff.Length))])).ToArray();
    }
    /// <summary>A file's path as Git writes it. It has to lead into the experiment.</summary>
    static string Inside(string path)
    {
        path=path.Replace('\\','/');if(path.StartsWith("./",StringComparison.Ordinal))path=path[2..];
        return path.Length==0 || path[0]=='/' || path.Contains(':') || path.Split('/').Contains("..")?throw new ArgumentException("Name a file inside the experiment."):path;
    }
    /// <summary>A patch to look at, its first megabytes when it is longer: UTF-8, or a character for each byte when it isn't that.</summary>
    static string Readable(byte[] patch)
    {
        if(patch.Length>2<<20)patch=patch[..(patch.AsSpan(0,2<<20).LastIndexOf((byte)'\n')+1)];
        try{return new UTF8Encoding(false,true).GetString(patch);}catch(DecoderFallbackException){return Encoding.Latin1.GetString(patch);}
    }
}
