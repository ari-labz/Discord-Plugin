using System.Text.Json;
using ARI.Common;
using ARI.LLM;
using ARI.Sdk;
using Microsoft.Extensions.Logging;

namespace ARI.Plugins.Discord;

/// <summary>
/// Discord as a plugin. It owns the connection to Discord (<see cref="DiscordModule"/>), the settings that go with it, and the tools Ari
/// uses to act there. The control panel's Plugins page draws its card from <see cref="Settings"/>, so there is no Discord page of its own.
/// It is also the worked example of how to write a plugin.
/// </summary>
public sealed class DiscordPlugin : IPlugin, IToolProvider, IChannel, INotifier
{
    /// <summary>The plugin ARI has loaded, which the tools use to reach the connection.</summary>
    internal static DiscordPlugin? Current { get; private set; }

    private readonly IPluginHost host;
    private readonly ILoggerFactory loggers;
    private readonly SemaphoreSlim gate = new(1, 1);
    private DiscordModule? module;
    private string? error;

    public DiscordPlugin(IPluginHost host)
    {
        this.host = host;
        loggers = host.Loggers;
        Current = this;
    }

    public string Id => "discord";
    public string Name => "Discord";
    public string Description => "Reads and replies to messages in Discord servers and DMs, and joins voice channels. Adds tools so Ari can DM people, read and post in channels, react, and move between voice channels.";
    public string Author => "first-party";

    public byte[]? Icon => File.Exists(IconPath) ? File.ReadAllBytes(IconPath) : null;
    private string IconPath => Path.Combine(host.PluginsFolder, Id, "icon.png");

    public IReadOnlyDictionary<string, string> Source { get; } = PluginSource.Embedded(typeof(DiscordPlugin).Assembly);

    public string ToolsDescription => "Discord: find someone's user ID by name (ask for it if they aren't known, never guess), DM anyone (and wait for their reply), close a DM conversation, find which voice channel a user is in, join a voice channel, or leave one. In servers: list the channels, read what was said in one, post in one, or react to a message.";

    public IReadOnlyList<ProvidedTool> Tools { get; } =
    [
        new("discord_dm_user", "Send a Discord DM to anyone by user ID. It opens a conversation with them that gets all their DMs, which you handle there and which reports back to you.", t => new DiscordDmUser(t), Card: "messaging", Waits: DmLabels.Waits),
        new("discord_find_user", "Find someone's Discord user ID by a name they go by.", _ => new DiscordFindUser()),
        new("discord_save_user", "Remember a Discord user ID and the names someone goes by.", _ => new DiscordSaveUser()),
        new("discord_close_dm", "Close the DM conversation you opened with discord_dm_user once it's served its purpose.", _ => new DiscordCloseDm(), Card: "closing"),
        new("discord_list_voice_channels", "List all Discord voice channels a given user is currently in, across all servers Ari is a member of.", _ => new DiscordListVoiceChannels()),
        new("discord_join_voice_channel", "Join a Discord voice channel by its channel ID, leaving any voice channel she is already in within the same server.", _ => new DiscordJoinVoiceChannel()),
        new("discord_leave_voice_channel", "Leave the voice channel Ari is currently in, optionally only in one server.", _ => new DiscordLeaveVoiceChannel()),
        new("discord_list_channels", "List the server channels Ari can read, with their IDs.", t => new DiscordListChannels(t)),
        new("discord_read_channel", "Read the latest messages in a server channel.", t => new DiscordReadChannel(t)),
        new("discord_post_message", "Post a message in a server channel.", t => new DiscordPostMessage(t)),
        new("discord_react", "React to the message being answered with an emoji.", t => new DiscordReact(t)),
    ];

    public IReadOnlyList<PluginSetting> Settings { get; } =
    [
        new("token", "Bot token", PluginSettingType.Secret, "From the Discord developer portal. Never shown again once saved.", "Paste a bot token"),
        new("masterDiscordId", "Master's Discord ID", PluginSettingType.Text, "Who controls Ari on Discord. Only the Master can change this.", "e.g. 123456789012345678"),
        new("respondToEveryone", "Respond to everyone", PluginSettingType.Toggle, "On: anyone in an allowed server can talk to her, by text or voice. Off: only you and the whitelisted users below. DMs are not affected. On Discord: /respond."),
        new("whitelistedUserIds", "Whitelisted users", PluginSettingType.IdList, "People Ari will respond to in servers, whether or not they have an account here. On Discord: /whitelist user.", "User ID"),
        new("listenInAllChannels", "Listen in all channels", PluginSettingType.Toggle, "On: she follows every channel she can read and type in, and decides when to answer. Off: only the whitelisted channels below. Mentioning her works in any channel either way. On Discord: /listen."),
        new("watchedChannelIds", "Whitelisted channels", PluginSettingType.IdList, "Channels she follows. On Discord: use /whitelist channel in the channel itself.", "Channel ID"),
        new("allowedGuildIds", "Allowed servers", PluginSettingType.IdList, "Servers she is permitted to operate in.", "Server ID"),
        new("blockedUserIds", "Blocked users", PluginSettingType.IdList, "People she never answers in servers. On Discord: /block.", "User ID"),
        new("guestMessageLimit", "Message limit for others", PluginSettingType.Text, "How many messages someone who isn't whitelisted can send her every 10 minutes. 0 means no limit.", "20"),
        new("approvalsInDms", "Approve from my DMs", PluginSettingType.Toggle, "When she needs your OK, she also sends you a DM with Approve and Deny buttons. The command she wants to run is in that message. For chats in the app, only after 20 seconds without an answer there."),
        new("commandsFromDms", "Let my DMs run commands", PluginSettingType.Toggle, "On: she can use the shell, browser and other powerful tools when you ask in a DM, with the same approvals as in the app. Anyone who gets into your Discord account could then use them too."),
        new("autoJoinChannelIds", "Voice channels to join with me", PluginSettingType.IdList, "She joins when you enter one of these, and leaves when everyone has gone.", "Voice channel ID"),
        new("callNotes", "Take call notes", PluginSettingType.Toggle, "On: she tells everyone in the call that she is taking notes, then posts a short summary in the voice channel's chat when it ends. Only covers people who are allowed to talk to her."),
    ];

    public IReadOnlyList<PluginAction> Actions { get; } =
    [
        new("deleteRecent", "Delete recent messages", "Deletes every message Ari sent in the last 24 hours, in all reachable channels and the Master's DM. This can't be undone.", Confirm: true),
    ];

    /// <summary>The running connection, or null. For the host to say goodbye on shutdown.</summary>
    public DiscordModule? Module => module;

    public bool Enabled => DiscordStore.Get().Enabled;

    public PluginState State => module is not null ? PluginState.Running : error is not null ? PluginState.Error : PluginState.Stopped;

    public string? Status =>
        module is not null ? module.ConnectionSummary
        : error is not null ? error
        : !Enabled ? "Switched off"
        : string.IsNullOrWhiteSpace(DiscordStore.Get().Token) ? "Needs a bot token" : "Not running";

    public IReadOnlyDictionary<string, object?> GetValues()
    {
        DiscordSettings s = DiscordStore.Get();
        return new Dictionary<string, object?>
        {
            ["token"] = !string.IsNullOrWhiteSpace(s.Token),
            ["masterDiscordId"] = s.MasterDiscordId == 0 ? "" : s.MasterDiscordId.ToString(),
            ["respondToEveryone"] = s.RespondToEveryone,
            ["listenInAllChannels"] = s.ListenInAllChannels,
            ["whitelistedUserIds"] = s.WhitelistedUserIds.Select(x => x.ToString()).ToArray(),
            ["watchedChannelIds"] = s.WatchedChannelIds.Select(x => x.ToString()).ToArray(),
            ["allowedGuildIds"] = s.AllowedGuildIds.Select(x => x.ToString()).ToArray(),
            ["blockedUserIds"] = s.BlockedUserIds.Select(x => x.ToString()).ToArray(),
            ["guestMessageLimit"] = s.GuestMessageLimit.ToString(),
            ["approvalsInDms"] = s.ApprovalsInDms,
            ["commandsFromDms"] = s.CommandsFromDms,
            ["autoJoinChannelIds"] = s.AutoJoinChannelIds.Select(x => x.ToString()).ToArray(),
            ["callNotes"] = s.CallNotes,
        };
    }

    public string? SetValues(IReadOnlyDictionary<string, JsonElement> changes, bool callerIsMaster)
    {
        DiscordSettings current = DiscordStore.Get();
        bool enabled = current.Enabled;
        string token = current.Token;
        ulong master = current.MasterDiscordId;
        bool everyone = current.RespondToEveryone, allChannels = current.ListenInAllChannels;
        List<ulong> users = current.WhitelistedUserIds, channels = current.WatchedChannelIds, guilds = current.AllowedGuildIds;
        List<ulong> blocked = current.BlockedUserIds, autoJoin = current.AutoJoinChannelIds;
        int guestLimit = current.GuestMessageLimit;
        bool approvals = current.ApprovalsInDms, commands = current.CommandsFromDms, notes = current.CallNotes;

        foreach ((string key, JsonElement value) in changes)
        {
            switch (key)
            {
                case "enabled": enabled = value.ValueKind == JsonValueKind.True; break;
                case "token": if (value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())) token = value.GetString()!.Trim(); break;
                case "masterDiscordId":
                {
                    string raw = value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : "";
                    ulong parsed = 0;
                    if (raw.Length > 0 && !ulong.TryParse(raw, out parsed)) return "Master's Discord ID must be numeric.";
                    // Who the Master is on Discord decides who controls Ari there, so only the Master may change it.
                    if (parsed != current.MasterDiscordId && !(current.MasterDiscordId == 0 && raw.Length == 0) && !callerIsMaster)
                        return "Only the Master can change the Master's Discord ID.";
                    master = parsed;
                    break;
                }
                case "respondToEveryone": everyone = value.ValueKind == JsonValueKind.True; break;
                case "listenInAllChannels": allChannels = value.ValueKind == JsonValueKind.True; break;
                case "whitelistedUserIds": if (!TryIds(value, out users)) return "Whitelisted user IDs must be numeric."; break;
                case "watchedChannelIds": if (!TryIds(value, out channels)) return "Watched channel IDs must be numeric."; break;
                case "allowedGuildIds": if (!TryIds(value, out guilds)) return "Server IDs must be numeric."; break;
                case "blockedUserIds": if (!TryIds(value, out blocked)) return "Blocked user IDs must be numeric."; break;
                case "autoJoinChannelIds": if (!TryIds(value, out autoJoin)) return "Voice channel IDs must be numeric."; break;
                case "guestMessageLimit":
                {
                    string raw = value.ToString().Trim();
                    if (raw.Length == 0) guestLimit = DiscordMessageLimit.DEFAULT_LIMIT;
                    else if (!int.TryParse(raw, out guestLimit) || guestLimit < 0) return "The message limit must be a whole number, or 0 for no limit.";
                    break;
                }
                case "approvalsInDms": approvals = value.ValueKind == JsonValueKind.True; break;
                case "commandsFromDms":
                {
                    bool on = value.ValueKind == JsonValueKind.True;
                    // It hands the Master's own tools to a Discord account, so only the Master may.
                    if (on && !current.CommandsFromDms && !callerIsMaster) return "Only the Master can let DMs run commands.";
                    commands = on;
                    break;
                }
                case "callNotes": notes = value.ValueKind == JsonValueKind.True; break;
                default: return $"Discord has no setting called {key}.";
            }
        }

        DiscordStore.Set(new DiscordSettings
        {
            Enabled = enabled, Token = token, MasterDiscordId = master,
            RespondToEveryone = everyone, ListenInAllChannels = allChannels,
            WhitelistedUserIds = users, WatchedChannelIds = channels, AllowedGuildIds = guilds,
            BlockedUserIds = blocked, GuestMessageLimit = guestLimit, AutoJoinChannelIds = autoJoin,
            ApprovalsInDms = approvals, CommandsFromDms = commands, CallNotes = notes,
        });
        return null;
    }

    private static bool TryIds(JsonElement value, out List<ulong> ids)
    {
        ids = [];
        if (value.ValueKind != JsonValueKind.Array) return false;
        foreach (JsonElement item in value.EnumerateArray())
        {
            string s = item.ValueKind == JsonValueKind.String ? item.GetString() ?? "" : item.ToString();
            if (string.IsNullOrWhiteSpace(s)) continue;
            if (!ulong.TryParse(s.Trim(), out ulong id)) return false;
            if (!ids.Contains(id)) ids.Add(id);
        }
        return true;
    }

    public async Task<string?> StartAsync()
    {
        await gate.WaitAsync();
        try
        {
            if (module is not null) return null;
            error = null;
            DiscordSettings s = DiscordStore.Get();
            if (!s.Enabled) return null;
            if (string.IsNullOrWhiteSpace(s.Token)) { loggers.CreateLogger("ARI.Discord").LogWarning("Discord is enabled but no bot token is saved: add one on the Plugins page. Skipping Discord."); return "Needs a bot token"; }
            if (host.Llm is not { } model) return error = "Needs the language model module, which isn't running";

            loggers.CreateLogger("ARI.Discord").LogInformation("Discord plugin is enabled. Starting...");
            try
            {
                await DiscordDependencies.EnsureLibDave();
                DiscordModule started = new(host, model, new DiscordConfig
                {
                    Enabled = s.Enabled, Token = s.Token, MasterDiscordId = s.MasterDiscordId,
                    AllowedGuildIds = s.AllowedGuildIds, GuestMessageLimit = s.GuestMessageLimit, AutoJoinChannelIds = s.AutoJoinChannelIds,
                    CallNotes = s.CallNotes, ApprovalsInDms = s.ApprovalsInDms, CommandsFromDms = s.CommandsFromDms,
                }, new DiscordAccess(s));
                await started.StartAsync(host.Stopping);
                if (started.ExecuteTask is not null) host.Track(started.ExecuteTask);
                module = started;
                host.LinkOwner(DiscordModule.SERVICE, s.MasterDiscordId.ToString());
                return null;
            }
            catch (Exception ex) { return error = ex.Message; }
        }
        finally { gate.Release(); }
    }

    public async Task StopAsync()
    {
        await gate.WaitAsync();
        try
        {
            error = null;
            if (module is not { } running) return;
            module = null;
            await running.NotifyOffline();
            await running.StopAsync(host.Stopping);
            running.Dispose();
            loggers.CreateLogger("ARI.Discord").LogInformation("Discord stopped.");
        }
        finally { gate.Release(); }
    }

    // ── What ARI calls on a plugin that carries a chat service ───────────────

    public string Service => DiscordModule.SERVICE;

    public Task Deliver(Reply reply) => module?.Deliver(reply) ?? Task.CompletedTask;

    public Task Typing(Conversation conversation) => module?.Typing(conversation) ?? Task.CompletedTask;

    public Task<string?> SendFile(Conversation conversation, string path, string? text) =>
        module?.SendFile(conversation, path, text) ?? Task.FromResult<string?>("Discord isn't running.");

    public string? NameOf(string externalId) => module?.NameOf(externalId);

    public Task Notify(Notice notice) => module?.Notify(notice) ?? Task.CompletedTask;

    public async Task<string> RunActionAsync(string key)
    {
        if (key != "deleteRecent") return $"Discord has no action called {key}.";
        if (module is null) return "Discord isn't running.";
        int count = await module.DeleteRecentMessagesAsync(TimeSpan.FromHours(24));
        return $"Deleted {count} message{(count == 1 ? "" : "s")}.";
    }
}
