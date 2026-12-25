using System.Collections.Concurrent;
using ARI.LLM;
using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Logging;

namespace ARI.Plugins.Discord;

/// <summary>Puts Approve and Deny buttons in the Master's DMs when ARI needs their OK. Only the Master's press counts, and the app's own
/// buttons keep working: whichever is pressed first decides.</summary>
internal sealed class DiscordApprovals : IDisposable
{
    private const string APPROVE = "ari-approve:";
    private const string DENY = "ari-deny:";
    private const int MAX_COMMAND_CHARS = 1500;
    // Someone at the app answers there, so their phone only buzzes when they haven't.
    private static readonly TimeSpan appHeadStart = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan poll = TimeSpan.FromSeconds(1);

    private readonly LLMModule llm;
    private readonly DiscordSocketClient client;
    private readonly ulong masterDiscordId;
    private readonly ILogger logger;
    private readonly CancellationTokenSource stopping = new();
    private readonly ConcurrentDictionary<string, string> threads = new();
    private readonly ConcurrentDictionary<string, string> answers = new();

    internal DiscordApprovals(LLMModule llm, DiscordSocketClient client, ulong masterDiscordId, ILogger logger)
    {
        this.llm = llm;
        this.client = client;
        this.masterDiscordId = masterDiscordId;
        this.logger = logger;
        llm.ApprovalWaiting += OnWaiting;
        client.ButtonExecuted += OnButton;
    }

    public void Dispose()
    {
        llm.ApprovalWaiting -= OnWaiting;
        client.ButtonExecuted -= OnButton;
        stopping.Cancel();
    }

    private void OnWaiting(string threadKey) => _ = Task.Run(() => Ask(threadKey));

    private async Task Ask(string threadKey)
    {
        if (ToolApprovals.Get(threadKey) is not { } request) return;
        bool StillOpen() => ToolApprovals.Get(threadKey)?.Id == request.Id;
        IUserMessage? message = null;
        try
        {
            if (!threadKey.StartsWith("dm:", StringComparison.Ordinal)) await Task.Delay(appHeadStart, stopping.Token);
            if (!StillOpen() || !threads.TryAdd(request.Id, threadKey)) return;

            IUser? master = await client.GetUserAsync(masterDiscordId);
            if (master is null) return;
            string body = Describe(request);
            message = await (await master.CreateDMChannelAsync()).SendMessageAsync(body, allowedMentions: AllowedMentions.None,
                components: new ComponentBuilder().WithButton("Approve", APPROVE + request.Id, ButtonStyle.Success).WithButton("Deny", DENY + request.Id, ButtonStyle.Danger).Build());

            while (StillOpen()) await Task.Delay(poll, stopping.Token);
            string outcome = answers.TryRemove(request.Id, out string? answer) ? answer : "Answered in the app, or it ran out of time.";
            await message.ModifyAsync(m => { m.Content = $"{body}\n**{outcome}**"; m.Components = new ComponentBuilder().Build(); });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { logger.LogWarning("Couldn't ask for approval on Discord: {Error}", ex.Message); }
        finally
        {
            threads.TryRemove(request.Id, out _);
            answers.TryRemove(request.Id, out _);
        }
    }

    private static string Describe(ToolApprovals.Pending request)
    {
        // A cut command could hide its worst part, so it says so instead of looking complete.
        bool cut = request.Command.Length > MAX_COMMAND_CHARS;
        string command = (cut ? request.Command[..MAX_COMMAND_CHARS] : request.Command).Replace("```", "'''");
        string title = request.Title.Length > 200 ? request.Title[..200] + "…" : request.Title;
        return $"**I need your OK:** {title}\n```\n{command}\n```" + (cut ? "\n⚠️ This is cut short. Open the app to read all of it before approving." : "");
    }

    private async Task OnButton(SocketMessageComponent press)
    {
        string id = press.Data.CustomId;
        bool approve = id.StartsWith(APPROVE, StringComparison.Ordinal);
        if (!approve && !id.StartsWith(DENY, StringComparison.Ordinal)) return;
        try
        {
            if (press.User.Id != masterDiscordId)
            {
                await press.RespondAsync("Only my master can answer this.", ephemeral: true);
                return;
            }
            string requestId = id[(approve ? APPROVE : DENY).Length..];
            answers[requestId] = approve ? "Approved." : "Denied.";
            if (threads.TryGetValue(requestId, out string? threadKey) && ToolApprovals.Resolve(threadKey, requestId, approve ? ApprovalDecision.Allow : ApprovalDecision.Deny))
            {
                await press.DeferAsync();
                return;
            }
            answers.TryRemove(requestId, out _);
            await press.RespondAsync("That one has already been answered or ran out of time.", ephemeral: true);
        }
        catch (Exception ex) { logger.LogWarning("An approval button failed: {Error}", ex.Message); }
    }
}
