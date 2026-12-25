using ARI.LLM;
using Discord.WebSocket;
using Microsoft.Extensions.Logging;

namespace ARI.Plugins.Discord;

/// <summary>
/// Collects per-user Whisper transcript lines, assembles them into a labelled script, and fires
/// speculative LLM calls as the conversation unfolds. One compositor per voice channel session.
///
/// Flow:
///   Each user's final transcript → AddLine() → script grows
///   On each new line → cancel previous speculative call, start a new one with the full script
///   After <see cref="SilenceMs"/> ms with no new line from any user → fire the committed response
/// </summary>
internal sealed class DiscordVoiceCompositor : IDisposable
{
    // The worker already ends each utterance on its own pause; this only waits for others in the room to chime in.
    private const int SilenceMs = 700;

    private readonly LLMModule llm;
    private readonly string threadKey;
    private readonly string platformContext;
    private readonly Func<string, Task> sendReply;
    private readonly Func<ulong, string> nameOf;
    private readonly Action<ulong, string>? heard;
    private readonly ILogger? logger;

    private readonly List<(ulong UserId, string Text, DateTime At)> lines = new();
    private readonly object _lock = new();

    private CancellationTokenSource? responseCts;
    private System.Threading.Timer? silenceTimer;

    internal DiscordVoiceCompositor(
        LLMModule llm,
        string threadKey,
        string platformContext,
        Func<string, Task> sendReply,
        Func<ulong, string> nameOf,
        Action<ulong, string>? heard,
        ILogger? logger)
    {
        this.llm             = llm;
        this.threadKey       = threadKey;
        this.platformContext = platformContext;
        this.sendReply       = sendReply;
        this.nameOf          = nameOf;
        this.heard           = heard;
        this.logger          = logger;
    }

    /// <summary>Called by each user's audio session when Whisper emits a final transcript line.</summary>
    internal void AddLine(ulong userId, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        heard?.Invoke(userId, text);
        lock (_lock)
        {
            lines.Add((userId, text.Trim(), DateTime.UtcNow));
            // Someone spoke: restart the wait for the room to go quiet, and stop any reply still being spoken to an
            // earlier version of the conversation.
            silenceTimer?.Dispose();
            silenceTimer = new System.Threading.Timer(_ => OnSilence(), null, SilenceMs, Timeout.Infinite);
            responseCts?.Cancel();
        }
    }

    private void OnSilence()
    {
        string script;
        CancellationTokenSource cts = new();
        lock (_lock)
        {
            script = BuildScript();
            lines.Clear();
            responseCts?.Cancel();   // not disposed: its reply task may still be unwinding on that token
            responseCts = cts;
        }
        if (string.IsNullOrWhiteSpace(script)) return;
        logger?.LogInformation("[VoiceCompositor] responding to:\n{Script}", script);

        _ = Task.Run(async () =>
        {
            // Sentences are spoken in order as they're written, so she starts talking after the first one instead of
            // after the whole reply. A spoken turn (one that streams text) runs on the fast voice agent with Recall.
            System.Threading.Channels.Channel<string> spoken = System.Threading.Channels.Channel.CreateUnbounded<string>();
            Task speaker = Task.Run(async () =>
            {
                await foreach (string sentence in spoken.Reader.ReadAllAsync(cts.Token))
                    await sendReply(sentence);
            }, cts.Token);
            SentenceSplitter splitter = new(sentence =>
            {
                if (!sentence.Equals("[PASS]", StringComparison.OrdinalIgnoreCase)) spoken.Writer.TryWrite(sentence);
            });
            try
            {
                await llm.PromptStreaming(
                    threadKey, BuildPrompt(script),
                    username:        "voice",
                    platformContext: platformContext,
                    onDelta:         _ => Task.CompletedTask,
                    ct:              cts.Token,
                    priority:        InferencePriority.Voice,
                    onTextDelta:     text => { splitter.Feed(text.Replace("<!--ari-batch-end-->", "")); return Task.CompletedTask; });
                splitter.Flush();
            }
            catch (OperationCanceledException) { /* someone spoke again, or the session ended */ }
            catch (Exception ex) { logger?.LogWarning(ex, "[VoiceCompositor] response failed."); }
            finally
            {
                spoken.Writer.TryComplete();
                try { await speaker; } catch { /* cancelled */ }
            }
        });
    }

    private string BuildScript()
    {
        if (lines.Count == 0) return "";
        return string.Join("\n", lines.Select(l => $"{nameOf(l.UserId)}: {l.Text}"));
    }

    private static string BuildPrompt(string script) => $"[Voice conversation transcript]\n{script}";

    /// <summary>Turns streamed reply text (cumulative) into speakable pieces: the first clause as soon as it's written,
    /// then whole sentences.</summary>
    private sealed class SentenceSplitter(Action<string> emit)
    {
        private string full = "";
        private int done;

        internal void Feed(string cumulative)
        {
            if (cumulative.Length < done) done = 0;
            full = cumulative;
            for (int i = done; i < full.Length - 1; i++)
            {
                char c = full[i];
                bool end    = c is '.' or '!' or '?' or '\n';
                bool clause = done == 0 && c is ',' or ';' or ':' or '—';
                if (!(end || clause) || !char.IsWhiteSpace(full[i + 1])) continue;
                string piece = full[done..(i + 1)].Trim();
                if (piece.Length < (clause ? 20 : 12)) continue;
                emit(Clean(piece));
                done = i + 1;
            }
        }

        internal void Flush()
        {
            string rest = Clean(full[Math.Min(done, full.Length)..]);
            if (rest.Length > 0) emit(rest);
            done = full.Length;
        }

        private static string Clean(string s) => new string(s.Where(ch => ch is not ('*' or '`' or '#')).ToArray()).Trim();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            silenceTimer?.Dispose();
            responseCts?.Cancel();
            responseCts?.Dispose();
        }
    }
}
