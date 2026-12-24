using System.Runtime.CompilerServices;

namespace Mason.Code;

/// <summary>A session's file has a size limit (<see cref="CodeJournal.Limit"/>). A session that outgrows it, nearly always by
/// its screenshots, leaves its oldest pictures out of the file (docs/design/review-fixes.md §25). The session in use keeps
/// them, so the run in progress notices nothing.</summary>
static class CodeSavedPictures
{
    /// <summary>What the model reads in place of a picture that is gone.</summary>
    public const string Gone = "[picture no longer kept]";
    /// <summary>The room made at once: a run that takes a screenshot at every step doesn't start over at every save.</summary>
    const long Room = 4 * 1024 * 1024;

    sealed class LeftOut
    {
        /// <summary>The messages before this one have no pictures in the file.</summary>
        public int Before;
        /// <summary>The source hash of a checkpoint over the messages as the file has them, null when it no longer matched.</summary>
        public readonly Dictionary<(Guid Checkpoint, int Before), string?> Hashes = [];
    }
    static readonly ConditionalWeakTable<CodeSession, LeftOut> sessions = new();

    /// <summary>The session fits its file again: the next time starts over.</summary>
    public static void Forget(CodeSession session) => sessions.Remove(session);

    /// <summary>The session as it goes into a file that would be <paramref name="over"/> bytes too large, or null when leaving
    /// out all of its pictures isn't enough.</summary>
    public static CodeSession? Without(CodeSession session, long over, Func<string, long> size)
    {
        var known = sessions.GetOrCreateValue(session);
        lock (known)
        {
            var messages = session.Messages.ToList();
            // After a rewind there is less to leave out, so it is worked out again.
            if (known.Before > messages.Count) { known.Before = 0; known.Hashes.Clear(); }
            int before = known.Before;
            long Freed(CodeMessage message) => message.Images is { Count: > 0 } pictures ? pictures.Sum(size) - Gone.Length - 8 : 0;
            long freed = messages.Take(before).Sum(Freed);
            if (freed < over) while (before < messages.Count && freed < over + Room) freed += Freed(messages[before++]);
            if (freed < over) return null;
            known.Before = before;
            int first = messages.FindIndex(m => m.Images is { Count: > 0 });
            for (int i = 0; i < before; i++) if (messages[i].Images is { Count: > 0 }) messages[i] = Without(messages[i]);
            return session.WithMessages(messages, session.Checkpoints.Select(Moved).ToList());

            // A summary stays in use only while the messages it stands for hash to what they did when it was made.
            CodeCheckpoint Moved(CodeCheckpoint checkpoint)
            {
                if (checkpoint.ThroughMessages <= first) return checkpoint;
                var key = (checkpoint.Id, Math.Min(before, checkpoint.ThroughMessages));
                if (!known.Hashes.TryGetValue(key, out var hash))
                    known.Hashes[key] = hash = CodeContext.Matches(session, checkpoint) ? CodeContext.Hash(messages.Take(checkpoint.ThroughMessages).ToArray()) : null;
                return hash == null ? checkpoint : checkpoint.Over(hash);
            }
        }
    }
    static CodeMessage Without(CodeMessage message)
    {
        var content = message.Content;
        // A tool result is read as JSON, so the words go inside it.
        if (content.StartsWith("{\"tool_result\":", StringComparison.Ordinal))
        {
            try
            {
                var result = System.Text.Json.Nodes.JsonNode.Parse(content)!.AsObject();
                result["result"] = (result["result"] is { } said && said.GetValueKind() == System.Text.Json.JsonValueKind.String ? said.GetValue<string>() : result["result"]?.ToJsonString()) + "\n" + Gone;
                return message with { Images = null, Content = result.ToJsonString(CodeProtocol.ModelJson) };
            }
            catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException) { }
        }
        return message with { Images = null, Content = content + "\n" + Gone };
    }
}
