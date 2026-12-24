using System.Net;
using Mason;
using Mason.Code;

/// <summary>The day's list and a search ask Hugging Face for the same models. Each of them can be stopped by itself, and Discover
/// always ends with a list or a reason.</summary>
static class DiscoverSharingChecks
{
    public static async Task Run(string area, Action<bool, string> check)
    {
        await Shared(check);
        string Home(string name) => Directory.CreateDirectory(Path.Combine(area, name + "-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        static async Task<string> Ends(Task<DiscoverDay> day) { try { return (await day.WaitAsync(TimeSpan.FromSeconds(10))).Models.Length + " models"; } catch (Exception e) { return e.GetType().Name; } }
        static async Task<string> Found(Task<DiscoverModel[]> search) { try { return (await search.WaitAsync(TimeSpan.FromSeconds(10))).Length + " models"; } catch (OperationCanceledException) { return "stopped"; } }

        using (var hub = new HubClient(handler: new Hub("acme/_Nova-30B")))
        {
            var said = await Ends(new DiscoverReader(hub, Home("odd")).Day(default));
            check(said == "1 models", "a model that names an odd one it was made from doesn't keep the day's list away: " + said);
        }
        // The search is changed while the day's list waits for the same model.
        {
            var web = new Hub("acme/Nova-30B", slow: true); using var hub = new HubClient(handler: web); var reader = new DiscoverReader(hub, Home("typed")); using var typed = new CancellationTokenSource();
            var search = Found(reader.Search(new DiscoverAsk { Name = "nova" }, null, typed.Token)); await web.Asked.Task; var day = Ends(reader.Day(default)); await Task.Delay(200);
            typed.Cancel(); check(await search == "stopped", "a search that was changed stops at once"); web.Go.TrySetResult();
            var said = await day; check(said == "1 models" && web.Times == 1, $"the day's list still gets the model both waited for, which was asked for once: {said}, asked {web.Times} times");
        }
        // Discover is closed while a search waits for the same model.
        {
            var web = new Hub("acme/Nova-30B", slow: true); using var hub = new HubClient(handler: web); var reader = new DiscoverReader(hub, Home("closed")); using var closing = new CancellationTokenSource();
            var day = Ends(reader.Day(closing.Token)); await web.Asked.Task; var search = Found(reader.Search(new DiscoverAsk { Name = "nova" }, null, default)); await Task.Delay(200);
            closing.Cancel(); await day; web.Go.TrySetResult(); var said = await search; check(said == "1 models" && web.Times == 1, "and a search gets it when the day's list was stopped: " + said);
        }
        // Nobody waits any more.
        {
            var web = new Hub("acme/Nova-30B", slow: true); using var hub = new HubClient(handler: web); var reader = new DiscoverReader(hub, Home("both")); using var both = new CancellationTokenSource();
            var day = Ends(reader.Day(both.Token)); await web.Asked.Task; var search = Found(reader.Search(new DiscoverAsk { Name = "nova" }, null, both.Token)); await Task.Delay(200);
            both.Cancel(); await day; await search; check(await Task.WhenAny(web.Ended.Task, Task.Delay(5000)) == web.Ended.Task, "with both stopped the request ends too");
            web.Go.TrySetResult(); var said = await Ends(reader.Day(default)); check(said == "1 models" && web.Times == 2, "and the model is asked for again the next time: " + said);
        }
    }

    static async Task Shared(Action<bool, string> check)
    {
        var shared = new SharedAsk<int>(); int asked = 0; var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<int> Ask(CancellationToken ct) { int n = Interlocked.Increment(ref asked); try { await go.Task.WaitAsync(ct); } catch (OperationCanceledException) { ended.TrySetResult(); throw; } return n; }
        using CancellationTokenSource first = new(), second = new();
        Task<int> one = shared.Get("a", Ask, first.Token), two = shared.Get("a", Ask, second.Token), other = shared.Get("b", Ask, default);
        // Both are under way before anybody leaves: one that nobody waits for any more isn't even begun.
        while (Volatile.Read(ref asked) < 2) await Task.Delay(5);
        first.Cancel(); bool left = false; try { await one; } catch (OperationCanceledException) { left = true; }
        check(left && !two.IsCompleted && !ended.Task.IsCompleted, "one who stops waiting leaves the request to the other");
        second.Cancel(); try { await two; } catch (OperationCanceledException) { }
        check(await Task.WhenAny(ended.Task, Task.Delay(5000)) == ended.Task && !other.IsCompleted, "the last one ends it, and only that one");
        go.TrySetResult(); int answer = await other, again = await shared.Get("a", Ask, default); check(asked == 3 && again == 3 && answer < 3, "afterwards it is asked for again");
        static Task<int> Fail(CancellationToken ct) => throw new IOException("no answer");
        string said = ""; try { await shared.Get("c", Fail, default); } catch (IOException e) { said = e.Message; }
        check(said == "no answer" && await shared.Get("c", Ask, default) == 4, "a failure reaches who waits and isn't kept");
    }

    /// <summary>A stand-in for Hugging Face with one trending copy of a model that takes as long to answer as the check wants.</summary>
    sealed class Hub(string parent, bool slow = false) : HttpMessageHandler
    {
        public readonly TaskCompletionSource Asked = new(TaskCreationOptions.RunContinuationsAsynchronously), Go = new(TaskCreationOptions.RunContinuationsAsynchronously), Ended = new(TaskCreationOptions.RunContinuationsAsynchronously); public int Times;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery); string? body = null; const string model = "\"pipeline_tag\":\"text-generation\",\"tags\":[\"gguf\"]";
            if (url.StartsWith("/api/models?", StringComparison.Ordinal))
                body = url.Contains("base_model:", StringComparison.Ordinal) ? "[]" : "[{\"id\":\"u/Nova-30B-GGUF\"," + model + ",\"trendingScore\":40,\"baseModels\":{\"relation\":\"quantized\",\"models\":[{\"id\":\"" + parent + "\"}]}}]";
            else if (url.StartsWith("/api/models/u/Nova-30B-GGUF?", StringComparison.Ordinal)) body = "{\"id\":\"u/Nova-30B-GGUF\"," + model + "}";
            else if (url.StartsWith("/api/models/acme/Nova-30B?", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref Times); Asked.TrySetResult();
                if (slow) try { await Go.Task.WaitAsync(ct); } catch (OperationCanceledException) { Ended.TrySetResult(); throw; }
                body = "{\"id\":\"acme/Nova-30B\"," + model + ",\"trendingScore\":5}";
            }
            return new HttpResponseMessage(body == null ? HttpStatusCode.NotFound : HttpStatusCode.OK) { Content = new StringContent(body ?? "") };
        }
    }
}
