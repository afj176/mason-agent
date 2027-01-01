using System.Globalization;

namespace Mason;

/// <summary>
/// What the Files and Engine tabs and panels say (docs/design/models-page.md, Files and Engine up front). The app and the
/// terminal call the same functions; shared/models/panels.json holds the examples each platform's tests run.
/// </summary>
public static class ModelPanels
{
    /// <summary>One short word beside a tab's name; empty when there is no news. Update has a dot.</summary>
    public readonly record struct News(string Text, bool Warn = false) { public bool Dot => Text == "Update"; }

    public static bool Coming(ModelDownload job) => job.State is "Downloading" or "Verifying files" or "Queued";
    static bool Stopped(ModelDownload job) => job.State == "Needs attention";

    /// <summary>The Files tab: "Stopped", "52%" over everything that is coming, or "Paused".</summary>
    public static News FilesTab(IReadOnlyCollection<ModelDownload> queue)
    {
        var open = queue.Where(j => !j.Terminal).ToArray(); var coming = open.Where(Coming).ToArray();
        if (open.Any(Stopped)) return new("Stopped", true);
        if (coming.Length > 0)
        {
            double total = coming.Sum(j => (double)j.Total), received = coming.Sum(j => (double)j.Received);
            // It says 100% only by going away.
            return new((total > 0 ? Math.Clamp((int)Math.Floor(received * 100 / total + 1e-9), 0, 99) : 0).ToString(CultureInfo.InvariantCulture) + "%");
        }
        return new(open.Length > 0 ? "Paused" : "");
    }
    /// <summary>The Engine tab: "Fix", "Working…", "Set up" or "Update".</summary>
    public static News EngineTab(bool installed, bool problem, bool working, bool update) =>
        problem ? new("Fix", true) : new(working ? "Working…" : !installed ? "Set up" : update ? "Update" : "");

    /// <summary>The download the panel shows: one that stopped, then one that moves, then what waits or is paused.</summary>
    public static ModelDownload? First(IEnumerable<ModelDownload> queue) =>
        queue.Where(j => !j.Terminal).OrderBy(j => Stopped(j) ? 0 : j.Active ? 1 : j.State == "Queued" ? 2 : 3).FirstOrDefault();
    /// <summary>The sentence under a download's bar: why it stopped, or why nothing arrives right now. Empty while all is well.</summary>
    public static string Says(ModelDownload job) => Stopped(job) || job.Waits ? job.Detail : job.State == "Downloading" ? job.Notice : "";
    /// <summary>"9.6 of 18.4 GB · 3 min left": the panel leaves the speed to the Files tab.</summary>
    public static string Progress(ModelDownload job) => string.Join(" · ", ModelsPage.DownloadLine(job.Received, job.Total, job.State, job.BytesPerSecond).Split(" · ").Where(part => !part.EndsWith("/s", StringComparison.Ordinal)));

    /// <summary>What the disk has left: the line under the panel, and a notice when it is too little for the download or for
    /// another model like the ones here.</summary>
    public readonly record struct Disk(string Foot, string Title = "", string Text = "") { public bool Low => Title.Length > 0; }
    /// <summary><paramref name="models"/> are the sizes of the models that can run here; <paramref name="drive"/> is "C:".</summary>
    public static Disk DiskLeft(long free, long coming, IEnumerable<long> models, string drive)
    {
        long left = free - coming; string on = " on " + drive;
        if (left < 0) return new(ModelsPage.Size(free) + " free" + on, $"Not enough room{on} for this download", $"It needs {ModelsPage.Size(-left)} more.");
        var sizes = models.Order().ToArray(); string foot = ModelsPage.Size(left) + " free" + on + (coming > 0 ? " when this is done" : "");
        return sizes.Length > 0 && left < sizes[(sizes.Length - 1) / 2] ? new(foot, ModelsPage.Size(left) + " left" + on, "Most of your models are bigger than that.") : new(foot);
    }
    /// <summary>The disk a folder is on: its free bytes and "C:" or "\\server\share". Null when Windows can't say.</summary>
    public static (long Free, string Drive)? Space(string folder) => DiskSpace.Free(folder) is { } free ? (free, DiskSpace.Name(folder)) : null;
    /// <summary>For the terminal: a network folder whose computer is away takes its time to say so, and isn't waited for.</summary>
    public static Disk DiskOf(string folder, IEnumerable<ModelDownload> queue, IEnumerable<long> models)
    {
        var asked = Task.Run(() => Space(folder));
        return DiskOf(asked.Wait(TimeSpan.FromSeconds(DiskSpace.Remote(folder) ? 2 : 30)) ? asked.Result : null, queue, models);
    }
    public static Disk DiskOf((long Free, string Drive)? space, IEnumerable<ModelDownload> queue, IEnumerable<long> models) =>
        space is { } at ? DiskLeft(at.Free, queue.Where(Coming).Sum(j => Math.Max(0, j.Total - j.Received)), models, at.Drive) : new("");

    /// <summary>The models offered beside the one on the card: most context first, then the larger file.</summary>
    public static T[] Others<T>(IEnumerable<T> models, Func<T, int> room, Func<T, long> bytes, int most = 2) => models.OrderByDescending(room).ThenByDescending(bytes).Take(most).ToArray();

    /// <summary>The graphics problem in the panel's few words; what the button does is the notice's.</summary>
    public static (string Title, string Text, string Button) Slow(string card, EngineNotice problem) => ($"Not using your {card}", "Models run on the processor.", problem.Backend == null ? problem.Button : "Fix it");
    /// <summary>"b13034 · CUDA".</summary>
    public static string Build(int? build, string? backend) => string.Join(" · ", new[] { build is { } b ? "b" + b.ToString(CultureInfo.InvariantCulture) : "", backend ?? "" }.Where(s => s.Length > 0));
    /// <summary>"llama.cpp b13034 · CUDA · b13368 is out", for the terminal.</summary>
    public static string EngineLine(bool installed, int? build, string? backend, int? newer, bool current) => !installed ? "llama.cpp isn’t set up"
        : string.Join(" · ", new[] { ("llama.cpp " + Build(build, backend)).Trim(), newer is { } n ? $"b{n.ToString(CultureInfo.InvariantCulture)} is out" : current ? "up to date" : "" }.Where(s => s.Length > 0));
    /// <summary>"Checked today", "Checked yesterday", "Checked 3 days ago"; empty when nothing was checked.</summary>
    public static string EngineChecked(DateTimeOffset? at, DateTimeOffset now) => at is not { } t ? "" : (now.ToLocalTime().Date - t.ToLocalTime().Date).Days switch { <= 0 => "Checked today", 1 => "Checked yesterday", var days => $"Checked {days} days ago" };
}
