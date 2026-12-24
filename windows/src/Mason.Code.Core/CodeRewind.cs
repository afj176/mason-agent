using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Mason.Code;

public sealed record TurnEdit(string Path,string? Before,bool Bom,string AfterHash,bool ExternalChange=false)
{
    /// <summary><see cref="Before"/> is the version the user saved while the request worked (docs/design/review-fixes.md §2).</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] public bool Saved {get;init;}
}
public static class CodeRewind
{
    /// <summary>The newest request whose whole effect (edit tools, commands, workflows) can be undone.</summary>
    public static CodeTurn? LatestUndoable(CodeSession session)=>session.Turns.LastOrDefault(t=>Recorded(t) && !t.Undone);
    /// <summary>The request redo brings back: the one undone last. A rewind undoes several at once; the earliest of them comes back
    /// first, so that each finds the files as it left them (docs/design/review-fixes.md §2).</summary>
    public static CodeTurn? LatestRedoable(CodeSession session)
    {
        var requests=session.Turns.Where(Recorded).ToList();
        if(requests.Where(t=>t.Undone).Max(t=>t.UndoNumber) is { } last)return requests.First(t=>t.Undone && t.UndoNumber==last);
        // An older version kept no order. It went back from the latest request, so the earliest of those undone in a row was the last.
        int at=requests.FindLastIndex(t=>t.Undone);
        while(at>0 && requests[at-1].Undone)at--;
        return at<0?null:requests[at];
    }
    static bool Recorded(CodeTurn turn)=>turn.Role=="user" && turn.SnapshotBefore!=null && turn.SnapshotAfter!=null;

    /// <summary>Marks requests as undone by one Undo or one rewind. One that is undone already keeps its place in the order.</summary>
    internal static void MarkUndone(CodeSession session,IEnumerable<CodeTurn> turns)
    {
        int number=1+(session.Turns.Max(t=>t.UndoNumber)??0);
        foreach(var turn in turns.Where(t=>!t.Undone)){turn.Undone=true;turn.UndoNumber=number;}
    }

    /// <summary>Files the undo of <paramref name="turn"/> would change, with conflicts marked.</summary>
    public static SnapshotChange[] PreviewUndo(CodeStore store,CodeSession session,CodeTurn turn)=>
        CodeSnapshots.Plan(store.SettingsRoot,session.Workspace,turn.SnapshotAfter!.Value,turn.SnapshotBefore!.Value);

    public static SnapshotRestore Undo(CodeStore store,CodeSession session,Guid turnId)=>Move(store,session,turnId,undo:true);
    public static SnapshotRestore Redo(CodeStore store,CodeSession session,Guid turnId)=>Move(store,session,turnId,undo:false);

    static SnapshotRestore Move(CodeStore store,CodeSession session,Guid turnId,bool undo)
    {
        if(session.State is "Running" or "Awaiting review")throw new InvalidOperationException("Stop the active turn before undoing or redoing.");
        var turn=(undo?LatestUndoable(session):LatestRedoable(session))??throw new InvalidOperationException(undo?"Nothing left to undo.":"Nothing to redo.");
        if(turn.Id!=turnId)throw new InvalidOperationException("The latest request has changed. Refresh and try again.");
        var result=undo
            ?CodeSnapshots.Restore(store.SettingsRoot,session.Workspace,turn.SnapshotAfter!.Value,turn.SnapshotBefore!.Value)
            :CodeSnapshots.Restore(store.SettingsRoot,session.Workspace,turn.SnapshotBefore!.Value,turn.SnapshotAfter!.Value);
        if(undo)MarkUndone(session,[turn]);else{turn.Undone=false;turn.UndoNumber=null;}
        CodeTurnRewind.Follow(session,result,redo:!undo);
        string summary=$"{(undo?"Undid":"Redid")} “{(turn.Text.Length>60?turn.Text[..60]+"…":turn.Text)}”: {result.Restored} restored, {result.Created} recreated, {result.Deleted} removed"+(result.Conflicts.Length>0?$", {result.Conflicts.Length} left as they are because they changed since: "+CodeTurnRewind.Names(result.Conflicts):"")+
            (result.NotPutBack.Length>0?$", {result.NotPutBack.Length} could not be put back: {result.NotPutBackWords}":"")+".";
        session.Messages.Add(new("user",summary+" Re-read affected files before relying on earlier observations."+(result.Conflicts.Length>0?" Unchanged because of later edits: "+string.Join(", ",result.Conflicts.Take(20)):"")+CodeTurnRewind.SavedForModel(result)));
        if(result.Saved.Length>0)summary+=" "+result.SavedWords;
        session.State="Ready";session.Detail=summary;
        session.Activities.Add(new(){Tool=undo?"undo_turn":"redo_turn",State="Completed",Result=summary});
        store.Save(session);
        return result;
    }

    public static CodeTurn? Latest(CodeSession session)=>session.Turns.LastOrDefault(t=>t.Edits.Count>0 && !t.Rewound);
    /// <summary>Notes what an edit tool does to a file in this request. Without a text the file is removed.</summary>
    internal static void Record(CodeTurn turn,string path,CodeFile? before,string? after)
    {
        var i=turn.Edits.FindIndex(e=>e.Path.Equals(path,StringComparison.OrdinalIgnoreCase));
        var hash=after==null?"":CodeProtocol.Hash(CodeWorkspace.Bytes(after,before?.Bom==true));
        if(i<0)turn.Edits.Add(new(path,before?.Content,before?.Bom==true,hash));
        // A file this request made and removed again is no edit.
        else if(after==null && turn.Edits[i].Before==null)turn.Edits.RemoveAt(i);
        else{
            var previous=turn.Edits[i];
            turn.Edits[i]=previous with{AfterHash=hash,ExternalChange=previous.ExternalChange || previous.AfterHash!=(before?.Sha256??"")};
        }
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern SafeFileHandle CreateFileW(string path,uint access,uint share,IntPtr security,uint disposition,uint flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool SetFileInformationByHandle(SafeFileHandle file,int infoClass,ref byte info,uint size);
    public static void Apply(CodeStore store,CodeSession session,Guid turnId)
    {
        if(session.State is "Running" or "Awaiting review")throw new InvalidOperationException("Stop the active turn before rewinding.");
        var turn=Latest(session);
        if(turn==null || turn.Id!=turnId)throw new InvalidOperationException("The latest editable turn has changed.");
        var scope=new CodeWorkspace(session.Workspace);
        var locked=new List<(TurnEdit Edit,FileStream File,byte[]? Bytes)>();
        try{
            // Lock and compare every target before changing the first file. A pending
            // rewind can resume after a crash, including files already restored.
            foreach(var edit in turn.Edits.OrderBy(e=>e.Path,StringComparer.OrdinalIgnoreCase)){
                var path=scope.Resolve(edit.Path);
                if(edit.ExternalChange)throw new IOException("Another editor changed this file between Mason edits: "+edit.Path);
                var desired=edit.Before==null?null:CodeWorkspace.Bytes(edit.Before,edit.Bom);
                if(!File.Exists(path) && desired==null && turn.RewindPending)continue;
                var handle=CreateFileW(CodePaths.NativePath(path),0xC0000000u|(desired==null?0x10000u:0),0,IntPtr.Zero,3,0,IntPtr.Zero);
                if(handle.IsInvalid){handle.Dispose();throw new IOException("Cannot lock "+edit.Path,new Win32Exception(Marshal.GetLastWin32Error()));}
                var file=new FileStream(handle,FileAccess.ReadWrite);
                locked.Add((edit,file,desired));
                var current=Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
                if(turn.RewindPending && desired!=null && CodeProtocol.Hash(desired)==current)continue;
                if(current!=edit.AfterHash)throw new IOException("Rewind conflict. Later changes were found in "+edit.Path);
            }
            turn.RewindPending=true;store.Save(session);
            foreach(var (_,file,bytes) in locked){
                if(bytes==null){
                    byte delete=1;
                    if(!SetFileInformationByHandle(file.SafeFileHandle,4,ref delete,1))throw new IOException("Could not remove the file created by this turn.",new Win32Exception(Marshal.GetLastWin32Error()));
                }else{file.Position=0;file.Write(bytes);file.SetLength(bytes.Length);file.Flush(true);}
            }
        }finally{foreach(var item in locked)item.File.Dispose();}
        foreach(var edit in turn.Edits){
            var tracked=session.Changes.LastOrDefault(c=>!c.Restored && c.Path.Equals(edit.Path,StringComparison.OrdinalIgnoreCase));
            if(tracked==null)continue;
            if(edit.Before==null || tracked.Before==edit.Before){tracked.Restored=true;continue;}
            tracked.After=edit.Before;tracked.AfterHash=CodeProtocol.Hash(CodeWorkspace.Bytes(edit.Before,edit.Bom));
        }
        session.Messages.Add(new("user","The user rewound this turn's file edits. Re-read the affected files and verify the current revision before claiming completion: "+string.Join(", ",turn.Edits.Select(e=>e.Path))));
        turn.Rewound=true;turn.RewindPending=false;
        session.State="Ready";session.Detail="Rewound "+turn.Edits.Count+" files. Verify the current revision.";
        session.Activities.Add(new(){Tool="rewind_turn",State="Completed",Result=session.Detail});
        store.Save(session);
    }
}
