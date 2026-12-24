using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mason.Code;

public sealed record ProjectNote(Guid Id, string Text, string Source, string? SourceHash, DateTimeOffset Saved);

public sealed class CodeProject
{
    public Guid Id { get; init; }=Guid.NewGuid();
    public string Workspace { get; init; }="";
    public Guid? LastSessionId { get; set; }
    public bool Expanded { get; set; }
    /// <summary>Notes saved by earlier versions. CodeNotes moves them to the data folder the first time they are read.</summary>
    public ProjectNote[] Notes { get; set; } = [];
    public CodeShellKind? PreferredShell { get; set; }
    /// <summary>The project's internet for new sessions, once the user chose "Allow internet for this project"; null
    /// follows the computer's setting.</summary>
    public CodeNetworkMode? Internet { get; set; }
    [JsonIgnore] public string Name=>Path.GetFileName(Workspace) is {Length:>0} name?name:Workspace;
}

public sealed partial class CodeStore
{
    sealed class ProjectState
    {
        public int Version { get; set; }=1;
        public Guid? SelectedProjectId { get; set; }
        public List<CodeProject> Projects { get; set; }=[];
        public List<CodeProject> RemovedProjects { get; set; }=[];
    }
    ProjectState projectState=new();
    string ProjectPath=>Path.Combine(Root,"code-projects.json");
    public IReadOnlyList<CodeProject> Projects=>projectState.Projects.AsReadOnly();
    public CodeProject? SelectedProject=>projectState.Projects.FirstOrDefault(p=>p.Id==projectState.SelectedProjectId);
    public CodeSession? SelectedSession=>SelectedProject is {} project?LastSession(project.Id):null;

    static string ProjectFolder(string folder)
    {
        if(string.IsNullOrWhiteSpace(folder)||folder.Length>4096||!Path.IsPathFullyQualified(folder))throw new InvalidDataException("A project requires an absolute folder path.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
    }
    static bool SameProject(string a,string b)=>ProjectFolder(a).Equals(ProjectFolder(b),StringComparison.OrdinalIgnoreCase);
    CodeProject RequireProject(Guid id)=>projectState.Projects.SingleOrDefault(p=>p.Id==id)??throw new ArgumentException("The selected project is not registered.");
    public CodeProject? ProjectFor(CodeSession session)=>projectState.Projects.FirstOrDefault(p=>SameProject(p.Workspace,Home(session)));
    /// <summary>The folder a session is listed under: its own workspace, or the project a background worktree came from.</summary>
    public static string Home(CodeSession session)=>session.ListedUnder is {Length:>0} listed?listed:session.Workspace;
    public CodeProject? ProjectForWorkspace(string workspace)=>projectState.Projects.FirstOrDefault(p=>SameProject(p.Workspace,workspace));
    public static bool NoteCurrent(CodeWorkspace scope, ProjectNote note) => CodeNotes.Current(scope, note);
    public void SetProjectShell(Guid id,CodeShellKind shell)
    {
        if(!Enum.IsDefined(shell))throw new ArgumentException("Unknown shell.");
        var project=RequireProject(id);var previous=project.PreferredShell;project.PreferredShell=shell;
        try{SaveProjects();}catch{project.PreferredShell=previous;throw;}
    }
    /// <summary>Saves the project's internet setting, which new sessions in it start with.</summary>
    public void SetProjectInternet(string workspace,CodeNetworkMode mode)
    {
        if(!Enum.IsDefined(mode))throw new ArgumentException("Unknown internet setting.");
        var project=ProjectForWorkspace(workspace)??AddProject(workspace);var previous=project.Internet;project.Internet=mode;
        try{SaveProjects();}catch{project.Internet=previous;throw;}
    }
    /// <summary>One project's sessions in full, newest first; loads only that project's sessions.</summary>
    public CodeSession[] SessionsFor(Guid projectId)=>SummariesFor(projectId).Select(r=>Find(r.Id)).OfType<CodeSession>().OrderByDescending(s=>s.Updated).ToArray();
    /// <summary>The project's selected session, else its newest; loads only that one.</summary>
    public CodeSession? LastSession(Guid projectId)
    {
        var last=RequireProject(projectId).LastSessionId;
        // When its file can't be read, the next one is it.
        return SummariesFor(projectId).OrderByDescending(r=>r.Id==last).Select(r=>Find(r.Id)).FirstOrDefault(s=>s!=null);
    }
    CodeSessionSummary? LastSummary(Guid projectId)
    {
        var project=RequireProject(projectId);var rows=SummariesFor(projectId);
        return rows.FirstOrDefault(s=>s.Id==project.LastSessionId)??rows.FirstOrDefault();
    }
    public CodeProject AddProject(string folder)
    {
        // Reuse the existing physical-folder/link checks; adding a project never
        // changes an existing conversation's workspace or permission.
        string workspace=new CodeWorkspace(folder).Root;
        if(projectState.Projects.FirstOrDefault(p=>SameProject(p.Workspace,workspace)) is {} known)return known;
        if(projectState.Projects.Count>=512)throw new InvalidOperationException("The project list is limited to 512 folders.");
        var removed = projectState.RemovedProjects.FirstOrDefault(p => SameProject(p.Workspace, workspace));
        var project = removed ?? new CodeProject { Workspace = workspace, Expanded = true };
        if (removed != null) projectState.RemovedProjects.Remove(removed);
        projectState.Projects.Add(project);
        try { SaveProjects(); }
        catch
        {
            projectState.Projects.Remove(project);
            if (removed != null) projectState.RemovedProjects.Add(removed);
            throw;
        }
        return project;
    }
    public void RemoveProject(Guid id)
    {
        var project = RequireProject(id);
        if (CodeRunInTheWay.Remove(SessionsFor(id).Select(s => s.State)) is { } why) throw new InvalidOperationException(why);
        CodeTrust.Forget(SettingsRoot, project.Workspace);

        // Only move the catalog entry. Journals, workspace files and offline folders are never opened.
        var projects = projectState.Projects;
        int index = projects.IndexOf(project);
        var previous = projectState.SelectedProjectId;
        projects.RemoveAt(index);
        projectState.RemovedProjects.Add(project);
        if (previous == id)
            projectState.SelectedProjectId = projects.Count == 0 ? null : projects[Math.Min(index, projects.Count - 1)].Id;
        try { SaveProjects(); }
        catch
        {
            projectState.RemovedProjects.Remove(project);
            projects.Insert(index, project);
            projectState.SelectedProjectId = previous;
            throw;
        }
    }
    public void ActivateProject(Guid projectId,Guid? sessionId=null)
    {
        var project=RequireProject(projectId);
        var selected=sessionId.HasValue?Find(sessionId.Value)??throw new ArgumentException("The selected session does not exist."):LastSession(projectId);
        if(selected!=null&&!SameProject(Home(selected),project.Workspace))throw new ArgumentException("A session can only be selected inside its own project.");
        var previous=projectState.SelectedProjectId;var last=project.LastSessionId;bool expanded=project.Expanded;
        projectState.SelectedProjectId=projectId;project.LastSessionId=selected?.Id;project.Expanded=true;
        try{SaveProjects();}catch{projectState.SelectedProjectId=previous;project.LastSessionId=last;project.Expanded=expanded;throw;}
    }
    /// <summary>Notes what is open, so that Mason begins there next time. When that can't be saved the session shows all the
    /// same, and this is the line that says so.</summary>
    public string? Remember(Guid projectId,Guid? sessionId)
    {
        try{ActivateProject(projectId,sessionId);return null;}
        catch(Exception e)when(e is ArgumentException||CodeSavedFile.Failed(e)){return "The project list could not be saved: "+Path.GetFileName(ProjectPath)+". Mason may open another session next time.";}
    }
    public void SetProjectExpanded(Guid id,bool expanded)
    {
        var project=RequireProject(id);if(project.Expanded==expanded)return;
        bool previous=project.Expanded;project.Expanded=expanded;
        try{SaveProjects();}catch{project.Expanded=previous;throw;}
    }
    void SaveProjects()
    {
        var data=JsonSerializer.SerializeToUtf8Bytes(projectState,Json);
        if(data.Length>2*1024*1024)throw new InvalidDataException("The saved project list exceeds 2 MiB.");
        PutAsideDamagedProjects();
        WriteSnapshot(ProjectPath,data);
    }
    static ProjectState ReadProjects(string path)
    {
        if(new FileInfo(path).Length>2*1024*1024)throw new InvalidDataException("The saved project list exceeds 2 MiB.");
        var read=JsonSerializer.Deserialize<ProjectState>(CodeSavedFile.Text(path)??"null",Json)??throw new InvalidDataException("Empty project list.");
        if(read.Version!=1||read.Projects==null||read.RemovedProjects==null||read.Projects.Count>512)throw new InvalidDataException("Unsupported project list.");
        var ids=new HashSet<Guid>();var folders=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var project in read.Projects.Concat(read.RemovedProjects))
        {
            if(project==null||project.Id==Guid.Empty||!ids.Add(project.Id)||!folders.Add(ProjectFolder(project.Workspace)))throw new InvalidDataException("Duplicate or invalid project identity.");
            if(project.PreferredShell.HasValue&&!Enum.IsDefined(project.PreferredShell.Value))throw new InvalidDataException("Unknown project shell.");
            if(project.Internet.HasValue&&!Enum.IsDefined(project.Internet.Value))throw new InvalidDataException("Unknown project internet setting.");
        }
        return read;
    }
    void LoadProjects()
    {
        bool changed=false;
        if(File.Exists(ProjectPath))
        {
            try{projectState=ReadProjects(ProjectPath);}
            catch(Exception error)when(error is not OutOfMemoryException){projectState=new();damagedProjects=Path.GetFileName(ProjectPath);changed=true;}
            // The session and project shown last only say where to begin.
            if(projectState.SelectedProjectId.HasValue && SelectedProject == null)projectState.SelectedProjectId=null;
        }
        // Migration is derived from journals, without rewriting or relocating
        // them. Missing/offline folders remain visible and recoverable.
        var removedFolders = projectState.RemovedProjects.Select(p => ProjectFolder(p.Workspace)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rows=Summaries;
        foreach(var session in rows)
        {
            if(removedFolders.Contains(ProjectFolder(session.ListedUnder)) || ProjectForWorkspace(session.ListedUnder)!=null)continue;
            if(projectState.Projects.Count>=512)break; // the newest come first
            projectState.Projects.Add(new(){Workspace=ProjectFolder(session.ListedUnder),LastSessionId=session.Id});changed=true;
        }
        foreach(var project in projectState.Projects)
        {
            var last=LastSummary(project.Id)?.Id;
            if(project.LastSessionId!=last){project.LastSessionId=last;changed=true;}
        }
        if(projectState.SelectedProjectId==null&&projectState.Projects.Count>0)
        {
            var project=rows.Select(s=>ProjectForWorkspace(s.ListedUnder)).FirstOrDefault(p=>p!=null)??projectState.Projects[0];
            projectState.SelectedProjectId=project.Id;project.Expanded=true;changed=true;
        }
        if(!changed)return;
        try{SaveProjects();}
        // The next change to the list saves it, and says so when it can't.
        catch(Exception error)when(error is IOException or UnauthorizedAccessException){}
    }
}
