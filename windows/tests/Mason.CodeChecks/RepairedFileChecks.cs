using Mason;
using Mason.Code;

/// <summary>docs/design/review-fixes.md §26: a file with nothing in it counts as none, what is said about one that can't be
/// read is the real reason, and once it is right again everything goes on without a restart.</summary>
static class RepairedFileChecks
{
    public static async Task Run(string root, Action<bool, string> check)
    {
        string Home(string name) => Directory.CreateDirectory(Path.Combine(root, name + "-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        static string Said(Action act) { try { act(); return ""; } catch (Exception e) { return e is IOException or InvalidDataException ? e.Message : e.GetType().Name; } }

        var home = Home("schedules"); var file = Path.Combine(home, "schedules.json"); var plan = new CodeSchedule(Guid.NewGuid(), "Nightly", home, "Run the tests", Guid.NewGuid(), false, ScheduleCadence.Daily, new TimeOnly(9, 0));
        File.WriteAllBytes(file, new byte[64]); var said = Said(() => CodeSchedules.Read(home));
        check(said == "" && CodeSchedules.Read(home).Count == 0, "a list of schedules of only zero bytes counts as none: " + said);
        said = Said(() => CodeSchedules.Add(home, plan)); check(said == "" && CodeSchedules.Read(home).Count == 1, "and a schedule can be added: " + said);
        var good = File.ReadAllText(file); File.WriteAllText(file, good[..20]);
        check(Said(() => CodeSchedules.Read(home)) == CodeSchedules.Unreadable && Said(() => CodeSchedules.Add(home, plan)).Length > 0 && File.ReadAllText(file) == good[..20], "a damaged one is said and stays as it is");
        File.WriteAllText(file, good); check(CodeSchedules.Read(home).Count == 1 && Said(() => CodeSchedules.Remove(home, plan.Id)) == "", "once it is right again it is read and changed as before");

        home = Home("chats"); file = Path.Combine(home, "chat-library.json");
        using (var library = new ChatLibrary(home)) { library.New().Title = "Kept"; library.Save(); }
        good = File.ReadAllText(file); File.WriteAllText(file, "{"); said = Said(() => new ChatLibrary(home).Dispose());
        check(said.Contains("chat-library.json", StringComparison.Ordinal), "saved chats that can't be read are named: " + said);
        File.WriteAllText(file, good); using (var library = new ChatLibrary(home)) check(library.State.Conversations.Single().Title == "Kept", "and Chat opens with them once they can be, in the same window");

        home = Home("downloads"); using var hub = new HubClient();
        await using (var first = new ModelDownloads(home, hub))
        {
            Exception? why = null; try { await using var second = new ModelDownloads(home, hub); } catch (Exception e) { why = e; }
            check(why is ModelDownloads.DownloadsElsewhereException, "with the downloads in another Mason, that is said: " + why?.Message);
        }
        await using (var again = new ModelDownloads(home, hub)) check(again.Lost == null, "and once that one is closed they are here");
        File.WriteAllText(Path.Combine(home, "model-downloads.json"), "[]"); File.SetAttributes(Path.Combine(home, "model-downloads.json"), FileAttributes.ReadOnly);
        Exception? other = null; try { await using var locked = new ModelDownloads(home, hub); } catch (Exception e) { other = e; } finally { File.SetAttributes(Path.Combine(home, "model-downloads.json"), FileAttributes.Normal); }
        check(other is not (null or ModelDownloads.DownloadsElsewhereException), "a list that can't be written isn't taken for another Mason: " + other?.Message);
        await using (var repaired = new ModelDownloads(home, hub)) check(repaired.Lost == null, "and once it can be written the downloads are there");
    }
}
