using System.Text;
using System.Text.Json;
using ARI.Common;
using ARI.LLM;
using Thread = ARI.LLM.Thread;

namespace ARI.Plugins.Discord;

// The Discord plugin's tools. They exist only while the plugin is switched on and running (see DiscordPlugin.Tools).

internal sealed class DiscordListVoiceChannels : Tool
{
    internal override string     Name   => "discord_list_voice_channels";
    internal override ToolAccess Access => ToolAccess.Read;
    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "discord_list_voice_channels",
            description = "List all Discord voice channels a given user is currently in, across all guilds ARI is a member of. Pass the username exactly as it appears in the message header.",
            parameters  = new
            {
                type       = "object",
                properties = new
                {
                    username = new { type = "string", description = "Discord username of the user to look up." }
                },
                required = new[] { "username" }
            }
        }
    };

    internal override Task<ToolResult> Execute(string argsJson)
    {
        if (DiscordPlugin.Current?.Module is not { } discord)
            return Task.FromResult<ToolResult>("Discord is not connected.");

        JsonElement el;
        try { el = JsonDocument.Parse(string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson).RootElement; }
        catch { return Task.FromResult<ToolResult>("Error: invalid arguments."); }

        if (!el.TryGetProperty("username", out JsonElement unEl) || unEl.GetString() is not { } username || username.Length == 0)
            return Task.FromResult<ToolResult>("Error: 'username' is required.");

        IReadOnlyList<VoiceChannelInfo> channels = discord.GetVoiceChannelsForUser(username);
        if (channels.Count == 0)
            return Task.FromResult<ToolResult>("That user is not in any voice channel right now.");

        StringBuilder sb = new StringBuilder();
        foreach (VoiceChannelInfo ch in channels)
            sb.AppendLine($"- #{ch.ChannelName} (channel_id: {ch.ChannelId}) in server \"{ch.GuildName}\" (guild_id: {ch.GuildId})");

        return Task.FromResult<ToolResult>(sb.ToString().TrimEnd());
    }
}

internal sealed class DiscordJoinVoiceChannel : Tool
{
    internal override string Name => "discord_join_voice_channel";
    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "discord_join_voice_channel",
            description = "Join a Discord voice channel and talk there. Give channel_id for a specific channel, or leave it out to join " +
                          "whoever asked: the voice channel user_id is in right now (default: your master), in any server you share with them. " +
                          "Use this when someone says \"join me\", \"call me\" or \"hop in voice\". Discord doesn't let you join DM calls, only server " +
                          "voice channels. You leave any channel you're already in within that server.",
            parameters  = new
            {
                type       = "object",
                properties = new
                {
                    channel_id = new { type = "string", description = "Discord voice channel ID (snowflake) to join. Omit to join user_id's current channel." },
                    user_id    = new { type = "string", description = "Join the voice channel this Discord user is in. Defaults to your master." }
                },
                required = Array.Empty<string>()
            }
        }
    };

    internal override Task<ToolResult> Execute(string argsJson)
    {
        if (DiscordPlugin.Current?.Module is not { } discord)
            return Task.FromResult<ToolResult>("Discord is not connected.");

        JsonElement el;
        try { el = JsonDocument.Parse(string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson).RootElement; }
        catch { return Task.FromResult<ToolResult>("Error: invalid arguments."); }

        if (el.TryGetProperty("channel_id", out JsonElement idEl) && idEl.GetString() is { Length: > 0 } idStr)
            return ulong.TryParse(idStr, out ulong channelId)
                ? discord.JoinVoiceChannelAsync(channelId).AsToolResult()
                : Task.FromResult<ToolResult>("Error: 'channel_id' must be a Discord snowflake.");

        // No channel: join the person where they are.
        string? userStr = el.TryGetProperty("user_id", out JsonElement uEl) ? uEl.GetString() : null;
        ulong userId = ulong.TryParse(userStr, out ulong u) ? u : discord.MasterDiscordId;
        if (userId == 0) return Task.FromResult<ToolResult>("Error: no user_id given and no master Discord ID is configured.");
        if (discord.FindUserVoiceChannel(userId) is not { } vc)
            return Task.FromResult<ToolResult>($"<@{userId}> isn't in a voice channel I can see. Discord doesn't let me join DM calls, so they need to be in a server voice channel I'm in.");
        return discord.JoinVoiceChannelAsync(vc.Id).AsToolResult();
    }
}

internal sealed class DiscordLeaveVoiceChannel : Tool
{
    internal override string Name => "discord_leave_voice_channel";
    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "discord_leave_voice_channel",
            description = "Leave the voice channel ARI is currently in. Optionally restrict to a specific guild.",
            parameters  = new
            {
                type       = "object",
                properties = new
                {
                    guild_id = new { type = "string", description = "Optional guild ID to leave only that server's voice channel. Omit to leave all." }
                }
            }
        }
    };

    internal override Task<ToolResult> Execute(string argsJson)
    {
        if (DiscordPlugin.Current?.Module is not { } discord)
            return Task.FromResult<ToolResult>("Discord is not connected.");

        ulong? guildId = null;
        try
        {
            JsonElement el = JsonDocument.Parse(string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson).RootElement;
            if (el.TryGetProperty("guild_id", out JsonElement gEl) && gEl.GetString() is { } gStr
                && ulong.TryParse(gStr, out ulong parsed))
                guildId = parsed;
        }
        catch { }

        return discord.LeaveVoiceChannelAsync(guildId).AsToolResult();
    }
}

/// <summary>discord_dm_user: DM anyone by user ID. Opens a conversation (its own thread) with that person, which gets
/// all their DMs and a brief from this thread; ARI talks it through there and reports the result back here. Can hold
/// this turn until that report arrives. See <see cref="Conversations"/> and <see cref="ParentReports"/>.</summary>
internal sealed class DiscordDmUser(Thread parent) : Tool
{
    private const int DefaultWaitSeconds = 300;
    private const int MaxWaitSeconds     = 1800;
    private const int TranscriptMessages = 20;
    private const int TranscriptChars    = 8000;
    private static readonly TimeSpan WaitPoll = TimeSpan.FromMilliseconds(250);

    internal override string Name => "discord_dm_user";

    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "discord_dm_user",
            description = "Send a Discord DM to anyone by user ID. It opens a conversation with them that gets all their DMs. It stays open until they've been " +
                          "quiet for 30 minutes: you keep talking to them there, using the brief, and anything they ask you to pass on, or that you need back, " +
                          "reaches this conversation as a report. Set wait_for_reply to hold your reply open until the first report arrives; " +
                          "if it comes later, it wakes this conversation. " +
                          "Get the user ID with discord_find_user. If they aren't found, ask whoever you're talking to for it " +
                          "(in Discord: right-click the person, Copy User ID) and save it with discord_save_user. Never guess an ID.",
            parameters  = new
            {
                type       = "object",
                properties = new
                {
                    user_id        = new { type = "string",  description = "Their Discord user ID (snowflake)." },
                    message        = new { type = "string",  description = "What to send." },
                    brief          = new { type = "string",  description = "Everything the DM conversation needs to talk to them on its own: who is asking, exactly what they asked and why, what you need back, and that anything they ask you to pass on should come back here." },
                    wait_for_reply = new { type = "boolean", description = "Hold until the conversation reports back, and return the report." },
                    max_seconds    = new { type = "integer", description = $"Longest to wait (default {DefaultWaitSeconds}, max {MaxWaitSeconds})." }
                },
                required = new[] { "user_id", "message", "brief" }
            }
        }
    };

    internal override async Task<ToolResult> Execute(string argsJson)
    {
        if (DiscordPlugin.Current?.Module is not { } discord || Modules.Llm is not LLMModule llm) return "Discord is not connected.";

        ulong userId; string message, brief = ""; bool wait = false; int maxSeconds = 0;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(argsJson);
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("user_id", out JsonElement idEl) || !ulong.TryParse(idEl.ToString(), out userId))
                return "[Error: 'user_id' is required and must be a Discord user ID.]";
            message = root.TryGetProperty("message", out JsonElement m) ? m.GetString() ?? "" : "";
            if (message.Trim().Length == 0) return "[Error: 'message' is required.]";
            if (root.TryGetProperty("brief", out JsonElement b)) brief = b.GetString() ?? "";
            if (root.TryGetProperty("wait_for_reply", out JsonElement w)) wait = w.ValueKind == JsonValueKind.True;
            if (root.TryGetProperty("max_seconds", out JsonElement s) && s.TryGetInt32(out int secs)) maxSeconds = secs;
        }
        catch (JsonException) { return "[Error: arguments weren't valid JSON.]"; }

        if (parent.IsGuarded && userId != discord.MasterDiscordId)
            return "[Error: in this conversation you can only DM your master.]";

        (Conversations.Chat convo, bool isNew) = llm.Channels.Conversations.GetOrOpen(DiscordModule.SERVICE, userId.ToString());
        if (await discord.SendDirectMessageAsync(userId, message) is { } failure)
        {
            if (isNew) llm.Channels.Conversations.Close(DiscordModule.SERVICE, userId.ToString());
            return $"[Error: couldn't send the DM: {failure}]";
        }
        llm.RecordAriMessage(convo.ThreadKey, message);

        // Point the conversation at this thread, and give it the brief. The Master's DM also gets this thread's recent
        // messages, so it can answer whatever they ask; anyone else gets the written brief only.
        convo.ParentKey = parent.Key;
        if (convo.ThreadKey != parent.Key)
        {
            Thread child = llm.ConversationThread(convo.ThreadKey);
            child.ReportsTo = parent.Key;
            child.Brief     = BuildBrief(brief, userId == discord.MasterDiscordId);
            if (!child.tools.ContainsKey("report_to_parent")) new ReportToParent(child).Register(child);
        }

        string opened = isNew
            ? "Opened a new conversation with them. You'll handle their replies there and report back here."
            : "Sent in your open conversation with them, which now reports back here.";
        if (!wait) return $"Sent. {opened}";

        int seconds = maxSeconds <= 0 ? DefaultWaitSeconds : Math.Min(maxSeconds, MaxWaitSeconds);
        DateTime until = DateTime.Now.AddSeconds(seconds);
        string? stopped = null;
        while (true)
        {
            if (ParentReports.TakeFrom(parent.Key, convo.ThreadKey) is { } report) return $"{opened}\n{Conversations.REPORT_PREFIX}{report}";
            if (parent.HasInterjections)           { stopped = "Stopped waiting: a message arrived in this conversation. Read it; the report will still reach you."; break; }
            if (DateTime.Now >= until)             { stopped = $"No report within {seconds}s."; break; }
            if (parent.Ct.IsCancellationRequested) { stopped = "Your turn was stopped."; break; }
            try { await Task.Delay(WaitPoll, parent.Ct); }
            catch (OperationCanceledException) { }
        }
        return $"{opened}\n{stopped} The conversation stays open; its report will wake this conversation when it comes.";
    }

    private string BuildBrief(string brief, bool toMaster)
    {
        ThreadMessage? request = parent.GetChatHistory(maxMessages: 8, maxChars: 4000).LastOrDefault(m => m.Role == MessageRole.User && !string.IsNullOrWhiteSpace(m.Content));
        string where = parent.IsSharedChannel                    ? "a Discord server channel"
                     : parent.Medium == ThreadMedium.Channel     ? "another Discord DM"
                     : "a chat in the ARI app";
        StringBuilder sb = new();
        sb.AppendLine("--- **Why you're in this conversation** ---").AppendLine();
        sb.AppendLine($"You opened this DM on behalf of {where}. Everything said in this DM comes from the other person, talking to you; if it isn't clear who something they say is meant for, ask them. " +
                      "The conversation stays open until they've been quiet for 30 minutes, so keep talking with them for as long as they want to, answering from what you know below.");
        sb.AppendLine().AppendLine("Passing things back: if they ask you to tell the conversation that opened this something, or say anything it would want to know (an answer to what you came to ask, " +
                                   "something you can't answer yourself), call report_to_parent with their words exactly as they wrote them, then answer them in your own voice, for example that you'll pass it on. " +
                                   "Use done=false and the conversation stays open. Only use done=true when the conversation has clearly finished, or you were told to end it.");
        if (request is not null) sb.AppendLine().AppendLine($"What you were asked, exactly ({request.Username}): {request.Content.Trim()}")
                                   .AppendLine("(That is private to them. Use it to do the job; don't repeat more of it than the job needs.)");
        if (brief.Trim().Length > 0) sb.AppendLine().AppendLine($"Brief: {brief.Trim()}");
        if (toMaster)
        {
            List<ThreadMessage> recent = parent.GetChatHistory(maxMessages: TranscriptMessages, maxChars: TranscriptChars);
            if (recent.Count > 0)
            {
                sb.AppendLine().AppendLine("Recent messages in that conversation:");
                foreach (ThreadMessage msg in recent)
                    sb.AppendLine($"{(msg.Role == MessageRole.Assistant ? "ARI" : msg.Username)}: {msg.Content}");
            }
        }
        return sb.ToString().TrimEnd();
    }

    internal override Func<string, string>? Display => args =>
        $"<!--ari-tool-start:discord_dm_user:{DmLabels.Name(args)}{(DmLabels.Waits(args) ? "|wait" : "")}-->";
}

/// <summary>report_to_parent: hands the result of a DM conversation back to the thread that opened it, which gets it
/// in its wait, at its next step, or as a new turn if it's idle. Registered on the conversation's thread by
/// discord_dm_user.</summary>
internal sealed class ReportToParent(Thread thread) : Tool
{
    internal override string Name => "report_to_parent";

    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "report_to_parent",
            description = "Send something from this conversation back to the one that opened it, which acts on it. Use it when they ask you to pass something on, or tell you something the other conversation needs: quote their words exactly. " +
                          "The chat itself stays here and stays open. Then answer them in your own voice.",
            parameters  = new
            {
                type       = "object",
                properties = new
                {
                    report = new { type = "string",  description = "What was decided or found out, with anything the other conversation needs to act on it." },
                    done   = new { type = "boolean", description = "Also close this DM conversation. Leave it off unless the conversation has clearly finished or you were told to end it. Their next DM starts a new one." }
                },
                required = new[] { "report" }
            }
        }
    };

    internal override Task<ToolResult> Execute(string argsJson)
    {
        string report = ""; bool done = false;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(argsJson);
            if (doc.RootElement.TryGetProperty("report", out JsonElement r)) report = r.GetString() ?? "";
            if (doc.RootElement.TryGetProperty("done", out JsonElement d)) done = d.ValueKind == JsonValueKind.True;
        }
        catch (JsonException) { return Task.FromResult<ToolResult>("[Error: arguments weren't valid JSON.]"); }
        if (report.Trim().Length == 0) return Task.FromResult<ToolResult>("[Error: 'report' is required.]");
        if (thread.ReportsTo is not { } parentKey || Modules.Llm is not LLMModule llm)
            return Task.FromResult<ToolResult>("[Error: this conversation has nothing to report to.]");
        if (!llm.HasThread(parentKey))
            return Task.FromResult<ToolResult>("The conversation that opened this one has ended, so there's nobody to report to.");

        Conversations.Chat? convo = llm.Channels.Conversations.ForThread(thread.Key);
        string name = convo is not null && ulong.TryParse(convo.PersonId, out ulong personId) ? DiscordPlugin.Current?.Module?.GetUserName(personId) ?? "them" : "them";
        bool closing = done && convo is not null;
        // Their own words, as they wrote them, so the report never depends only on how this conversation summed them up.
        List<string> theirs = thread.GetChatHistory(maxMessages: 12, maxChars: 3000).Where(m => m.Role == MessageRole.User).TakeLast(4).Select(m => "- " + m.Content.Trim().Replace("\n", " ")).ToList();
        string quoted = theirs.Count > 0 ? "\n\nTheir latest messages, exactly:\n" + string.Join("\n", theirs) : "";
        ParentReports.Send(parentKey, thread.Key,
            $"[Report from your DM conversation with {name}{(closing ? "; it has closed itself" : "; it is still open")}]\n{report.Trim()}{quoted}");

        if (closing)
        {
            llm.Channels.Conversations.Close(convo!.Service, convo.PersonId);
            llm.CloseThreadWhenIdle(thread.Key);
            return Task.FromResult<ToolResult>("Reported. This conversation is closed once you finish this reply.");
        }
        return Task.FromResult<ToolResult>("Reported. This conversation stays open. Now answer them in your own voice, for example that you'll pass it on.");
    }
}

/// <summary>discord_close_dm: end the conversation discord_dm_user opened; the person's next DM starts a new thread.</summary>
internal sealed class DiscordCloseDm : Tool
{
    internal override string Name => "discord_close_dm";

    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "discord_close_dm",
            description = "Close the DM conversation you opened with discord_dm_user once it's served its purpose. Their next DM starts a new conversation.",
            parameters  = new
            {
                type       = "object",
                properties = new { user_id = new { type = "string", description = "Their Discord user ID." } },
                required   = new[] { "user_id" }
            }
        }
    };

    internal override Task<ToolResult> Execute(string argsJson)
    {
        ulong userId;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(argsJson);
            if (!doc.RootElement.TryGetProperty("user_id", out JsonElement idEl) || !ulong.TryParse(idEl.ToString(), out userId))
                return Task.FromResult<ToolResult>("[Error: 'user_id' is required.]");
        }
        catch (JsonException) { return Task.FromResult<ToolResult>("[Error: arguments weren't valid JSON.]"); }

        if (Modules.Llm is not LLMModule llm) return Task.FromResult<ToolResult>("[Error: the language model module isn't running.]");
        if (llm.Channels.Conversations.Close(DiscordModule.SERVICE, userId.ToString()) is not { } threadKey)
            return Task.FromResult<ToolResult>("There's no open conversation with them.");
        _ = llm.CloseThreadAsync(threadKey);
        return Task.FromResult<ToolResult>("Closed. Their next DM starts a new conversation.");
    }

    internal override Func<string, string>? Display => args =>
        $"<!--ari-tool-start:discord_close_dm:{DmLabels.Name(args)}-->";
}

/// <summary>Chip labels for the DM tools: the person's name rather than their raw ID.</summary>
internal static class DmLabels
{
    internal static string Name(string argsJson)
    {
        string? name = null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(argsJson);
            if (doc.RootElement.TryGetProperty("user_id", out JsonElement idEl) && ulong.TryParse(idEl.ToString(), out ulong id))
                name = DiscordPlugin.Current?.Module?.GetUserName(id);
        }
        catch (JsonException) { }
        name = (name ?? "Discord user").Replace("|", " ").Replace(":", " ").Replace("\n", " ").Trim();
        return ToolCallParser.EscapeLabel(name);
    }

    internal static bool Waits(string argsJson)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(argsJson);
            return doc.RootElement.TryGetProperty("wait_for_reply", out JsonElement w) && w.ValueKind == JsonValueKind.True;
        }
        catch (JsonException) { return false; }
    }
}

internal sealed class DiscordFindUser : Tool
{
    internal override string Name => "discord_find_user";

    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "discord_find_user",
            description = "Find someone's Discord user ID by a name they go by (username, display name, nickname or a name you saved). " +
                          "\"master\" finds your master. If nobody matches, ask for their user ID instead of guessing.",
            parameters  = new
            {
                type       = "object",
                properties = new { name = new { type = "string", description = "A name they go by." } },
                required   = new[] { "name" }
            }
        }
    };

    internal override Task<ToolResult> Execute(string argsJson)
    {
        string name;
        try { name = JsonDocument.Parse(argsJson).RootElement.GetProperty("name").GetString() ?? ""; }
        catch { return Task.FromResult<ToolResult>("[Error: 'name' is required.]"); }
        if (name.Trim().Length == 0) return Task.FromResult<ToolResult>("[Error: 'name' is required.]");
        List<(ulong Id, List<string> Names)> found = DiscordContacts.Find(name);
        if (found.Count == 0)
            return Task.FromResult<ToolResult>($"No one called \"{name}\" is known on Discord. Ask for their Discord user ID (right-click them, Copy User ID), then save it with discord_save_user.");
        if (found.Count > 1 && !found[0].Names.Any(n => n.Equals(name.Trim().TrimStart('@'), StringComparison.OrdinalIgnoreCase)))
            return Task.FromResult<ToolResult>("Several people match; ask which one is meant:\n" + string.Join("\n", found.Take(5).Select(f => $"- {f.Id}: {string.Join(", ", f.Names)}")));
        (ulong id, List<string> names) = found[0];
        return Task.FromResult<ToolResult>($"{id} ({string.Join(", ", names)})");
    }
}

internal sealed class DiscordSaveUser : Tool
{
    internal override string Name => "discord_save_user";

    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "discord_save_user",
            description = "Remember a Discord user ID and every name or alias someone goes by (a real name and an online handle are one person, one ID), so any of them finds the same person with discord_find_user. Adds to the names already saved. " +
                          "Only with an ID you were given or saw, never one you worked out.",
            parameters  = new
            {
                type       = "object",
                properties = new
                {
                    user_id = new { type = "string", description = "Their Discord user ID (snowflake)." },
                    names   = new { type = "array", items = new { type = "string" }, description = "Every name and alias they go by (real name, nickname, online handles): all of them point to this one ID." }
                },
                required = new[] { "user_id", "names" }
            }
        }
    };

    internal override Task<ToolResult> Execute(string argsJson)
    {
        ulong userId; List<string> names = [];
        try
        {
            using JsonDocument doc = JsonDocument.Parse(argsJson);
            if (!doc.RootElement.TryGetProperty("user_id", out JsonElement idEl) || !ulong.TryParse(idEl.ToString(), out userId))
                return Task.FromResult<ToolResult>("[Error: 'user_id' must be a Discord user ID.]");
            if (doc.RootElement.TryGetProperty("names", out JsonElement n) && n.ValueKind == JsonValueKind.Array)
                names = n.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Trim().Length > 0).ToList();
        }
        catch (JsonException) { return Task.FromResult<ToolResult>("[Error: arguments weren't valid JSON.]"); }
        if (names.Count == 0) return Task.FromResult<ToolResult>("[Error: give at least one name.]");
        DiscordContacts.AddNames(userId, names);
        return Task.FromResult<ToolResult>($"Saved {userId} as {string.Join(", ", names)}.");
    }
}
