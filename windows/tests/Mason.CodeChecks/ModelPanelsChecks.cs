using System.Text.Json;
using Mason;

/// <summary>The Files and Engine tabs and panels, against the examples every platform runs (shared/models/panels.json).</summary>
static class ModelPanelsChecks
{
    static string Examples()
    {
        string? root = AppContext.BaseDirectory;
        while (root != null && !File.Exists(Path.Combine(root, "shared", "models", "panels.json"))) root = Path.GetDirectoryName(root);
        return Path.Combine(root ?? throw new FileNotFoundException("shared/models/panels.json"), "shared", "models", "panels.json");
    }
    static ModelDownload Job(string state, double received, double total, double speed = 0) => new()
    {
        Repository = "maker/Model-GGUF", Variant = "Q4_K_M", Format = "GGUF", BytesPerSecond = speed, Received = (long)(received * ModelsPage.GiB), Files = [new("a", (long)(total * ModelsPage.GiB), "", true)],
        State = state switch { "downloading" => "Downloading", "waiting" => "Queued", "paused" => "Paused", "stopped" => "Needs attention", _ => state }
    };
    public static void Run(Action<bool, string> check)
    {
        using var file = JsonDocument.Parse(File.ReadAllText(Examples())); var all = file.RootElement;
        foreach (var e in all.GetProperty("filesTab").EnumerateArray())
        {
            var news = ModelPanels.FilesTab(e.GetProperty("jobs").EnumerateArray().Select(j => Job(j.GetProperty("state").GetString()!, j.GetProperty("received").GetDouble(), j.GetProperty("total").GetDouble())).ToArray());
            check(news.Text == e.GetProperty("text").GetString() && news.Warn == e.GetProperty("warn").GetBoolean(), "the Files tab: " + e.GetProperty("why").GetString() + " (" + news.Text + ")");
        }
        foreach (var e in all.GetProperty("engineTab").EnumerateArray())
        {
            bool Is(string name) => e.GetProperty(name).GetBoolean(); var news = ModelPanels.EngineTab(Is("installed"), Is("problem"), Is("working"), Is("update"));
            check(news.Text == e.GetProperty("text").GetString() && news.Warn == Is("warn") && news.Dot == (news.Text == "Update"), "the Engine tab says \"" + news.Text + "\"");
        }
        foreach (var e in all.GetProperty("disk").EnumerateArray())
        {
            long Bytes(JsonElement x) => (long)(x.GetDouble() * ModelsPage.GiB);
            var disk = ModelPanels.DiskLeft(Bytes(e.GetProperty("free")), Bytes(e.GetProperty("coming")), e.GetProperty("models").EnumerateArray().Select(Bytes), "C:");
            check(disk.Foot == e.GetProperty("foot").GetString() && disk.Title == e.GetProperty("title").GetString() && disk.Text == e.GetProperty("text").GetString(), "the disk: " + e.GetProperty("why").GetString() + " (" + disk + ")");
        }
        check(ModelPanels.First([Job("paused", 1, 2), Job("waiting", 0, 2), Job("downloading", 1, 2)])?.State == "Downloading" && ModelPanels.First([Job("downloading", 1, 2), Job("stopped", 1, 2)])?.State == "Needs attention" && ModelPanels.First([]) == null, "the panel shows the download that needs the person, then the one that moves");
        check(ModelPanels.Progress(Job("downloading", 9.6, 18.4, 60e6)) == "9.6 of 18.4 GB · 3 min left" && ModelPanels.Progress(Job("paused", 9.6, 18.4)) == "9.6 of 18.4 GB · Paused", "the panel's progress leaves the speed out: " + ModelPanels.Progress(Job("downloading", 9.6, 18.4, 60e6)));
        check(ModelPanels.Others(new[] { (16, 9L), (128, 4L), (128, 7L) }, x => x.Item1, x => x.Item2).SequenceEqual([(128, 7L), (128, 4L)]), "the models offered: most context first, then the larger file");
        check(ModelPanels.EngineLine(true, 13034, "CUDA", 13368, false) == "llama.cpp b13034 · CUDA · b13368 is out" && ModelPanels.EngineLine(true, 13368, "CUDA", null, true) == "llama.cpp b13368 · CUDA · up to date" && ModelPanels.EngineLine(false, null, null, null, false) == "llama.cpp isn’t set up", "the terminal's Engine line");
        var noon = new DateTimeOffset(DateTime.Today.AddHours(12)); check(ModelPanels.EngineChecked(noon.AddHours(-3), noon) == "Checked today" && ModelPanels.EngineChecked(noon.AddDays(-1), noon) == "Checked yesterday" && ModelPanels.EngineChecked(noon.AddDays(-3), noon) == "Checked 3 days ago" && ModelPanels.EngineChecked(null, noon) == "", "when the engine was last checked");
    }
}
