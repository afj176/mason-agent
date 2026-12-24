using System.Text.Json;

namespace Mason.Code;

/// <summary>A program the model started with start_terminal runs until it is stopped, also when mason is left. /bg lists it below
/// the runs and stops it by its number, and leaving names it.</summary>
public static partial class CodeBackground
{
    /// <summary>This project's terminals that still run, in the order they were started. /bg numbers them on from the runs.</summary>
    public static Guid[] OpenTerminals(LocalTasks tasks, string project) => tasks.All(project).Select(id =>
        {
            try { return (Id: id, Open: tasks.Spec(id).Terminal != null && tasks.Status(id).Active, tasks.Status(id).Started); }
            catch (Exception e) when (e is IOException or JsonException or InvalidDataException) { return (id, false, 0); }
        }).Where(t => t.Open).OrderBy(t => t.Started).Select(t => t.Id).ToArray();

    /// <summary>What a run or a terminal is called in the list: a terminal by what it runs, as it would be typed.</summary>
    public static string ListName(LocalTaskSpec spec) => spec.Terminal is { } terminal ? CodeVisible.Line(CodeCommand.Shown(terminal.Executable, terminal.Arguments)) : spec.Name;

    /// <summary>What is said on leaving mason about the programs that go on running; nothing when there are none.</summary>
    public static string[] StillRunning(LocalTasks tasks, string project)
    {
        var open = OpenTerminals(tasks, project);
        return open.Length == 0 ? [] : [.. open.Select(id => "Still running: " + ListName(tasks.Spec(id))), "Start mason here again and type /bg to stop " + (open.Length == 1 ? "it." : "them.")];
    }
}
