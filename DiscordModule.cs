using ARI.Common;
using System.Net;
using System.Text;
using ARI.LLM;
using ARI.Sdk;
using Discord;
using Discord.Audio;
using Discord.Net;
using Discord.WebSocket;
using DiscordAttachment = global::Discord.Attachment;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ARI.Plugins.Discord;

public record VoiceChannelInfo(ulong ChannelId, string ChannelName, ulong GuildId, string GuildName);

public class DiscordModule : BackgroundService
{
    private const int MESSAGE_SEND_DELAY_MS = 500;

    // Voice audio pipeline delays
    private const int AUDIO_BUFFER_DELAY_MS = 1500;
    private const int FRAME_ENCODE_DELAY_MS = 20;
    private const int SILENCE_TIMEOUT_MS = 1000;
    private const int CRASH_RECOVERY_DELAY_MS = 8000;

    private const int MAX_QUOTE_CHARS = 500;
    public const string SERVICE = "discord";
    private const long MAX_FILE_BYTES = 10 * 1024 * 1024;

    private readonly DiscordSocketClient client;
    private readonly DiscordConfig config;
    private readonly DiscordAccess access;
    private readonly IPluginHost host;
    private readonly LLMModule llmModule;
    private readonly HttpClient httpClient = new();
    private readonly ILogger _logger;
    private readonly Dictionary<ulong, IAudioClient>            audioClients   = new();
    private readonly Dictionary<ulong, CancellationTokenSource> silenceLoops   = new();
    private readonly Dictionary<ulong, SemaphoreSlim>           voiceWriteLock = new();
    private readonly Dictionary<ulong, DiscordVoiceReceiver>    voiceReceivers = new();
    private readonly DiscordMessageLimit limit;
    private readonly DiscordApprovals? approvals;
    // The message this turn answers. It follows the turn, so a reply finds its own message even when others have arrived since.
    private readonly AsyncLocal<SocketMessage?> answering = new();
    // The newest message handed to ARI in each channel, by channel ID.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, SocketMessage> newest = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, DiscordCallNotes> callNotes = new();
    // Servers where she joined by following the Master, so she leaves by herself when the call empties.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, ulong> followed = new();
    // Channels ARI intends to be in. Populated by JoinVoiceChannelAsync, cleared by LeaveVoiceChannelAsync.
    // As long as an entry exists, auto-reconnect will fire on unexpected disconnects.
    private readonly Dictionary<ulong, ulong> intendedChannels = new();
    // Names of the Master and of anyone ARI has messaged or heard from, for when the client cache doesn't hold them.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, string> knownNames = new();

    // 20ms of silence at 48kHz stereo 16-bit PCM — the minimum heartbeat to keep a voice connection alive.
    private static readonly byte[] SilenceFrame = new byte[48000 / 50 * 2 * 2];
    
    
    private static string BuildDmPlatformContext(ulong masterDiscordId, string username)
    {
        return $"You are in a Discord DM with {username}, who is NOT your master (your master's Discord user ID is {masterDiscordId}). " +
               "You started this conversation. Reason carefully about what is appropriate to share.";
    }

    private static string BuildServerPlatformContext(ulong masterDiscordId)
    {
        return
            "You are present in a channel of a Discord server. Each message shows who is speaking. Other channels are separate conversations; read one to know what was said there. " +
            $"Your master's Discord user ID is {masterDiscordId}. Messages from other users are NOT from your master — reason carefully about what is appropriate to share. " +
            "The 'discord_tools' group covers what you can do in Discord: joining and leaving voice channels, listing channels, reading them, posting in them, reacting to messages, and sending DMs. " +
            "NEVER state that you cannot do something in Discord without first loading discord_tools and attempting it — your capabilities come from those tools, not from assumptions. " +
            "IMPORTANT: When calling tools, write NO text whatsoever — not before, not after, not between calls. " +
            "Do not narrate, explain, or acknowledge what you are doing. Execute silently. " +
            "Only write a text reply if the user asked a direct question or an action explicitly failed.";
    }

    public DiscordModule(IPluginHost host, LLMModule llmModule, DiscordConfig config, DiscordAccess access)
    {
        this.host = host;
        _logger = host.Loggers.CreateLogger("ARI.Discord");
        _logger.LogInformation("Initialising Discord...");

        this.llmModule = llmModule;
        this.config     = config;
        this.access     = access;
        limit           = new DiscordMessageLimit(config.GuestMessageLimit);

        client = new DiscordSocketClient(new DiscordSocketConfig
        {
            GatewayIntents             = GatewayIntents.AllUnprivileged | GatewayIntents.MessageContent | GatewayIntents.GuildVoiceStates,
            ConnectionTimeout          = 60000,
            EnableVoiceDaveEncryption  = true,   // Discord mandated E2EE (DAVE protocol) on all voice channels
        });

        client.Log                 += LogAsync;
        client.Ready               += OnReady;
        client.Disconnected        += OnDisconnected;
        client.MessageReceived     += message => { _ = Task.Run(() => OnMessageReceived(message)); return Task.CompletedTask; };
        client.SlashCommandExecuted += cmd => { _ = Task.Run(() => OnSlashCommand(cmd)); return Task.CompletedTask; };
        client.UserVoiceStateUpdated += OnUserVoiceStateUpdated;
        if (config.ApprovalsInDms) approvals = new DiscordApprovals(llmModule, client, config.MasterDiscordId, _logger);
    }

    // Tripped when Discord rejects our credentials (401 / invalid token). Discord.Net would otherwise
    // reconnect forever; cancelling this token unblocks ExecuteAsync so the module shuts itself down.
    private readonly CancellationTokenSource authFailedCts = new();
    private volatile bool authFailed;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Connecting to Discord...");

        using CancellationTokenSource linked =
            CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, authFailedCts.Token);

        try
        {
            await client.LoginAsync(TokenType.Bot, config.Token);
            await client.StartAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError("Discord login failed - disabling module, will not retry. {Message}", ex.Message);
            approvals?.Dispose();
            return;
        }

        try { await Task.Delay(Timeout.Infinite, linked.Token); }
        catch (OperationCanceledException) { }

        if (authFailed) _logger.LogError("Discord authentication failed (401 Unauthorized) - module disabled, will not retry.");

        approvals?.Dispose();

        // Always let go of the connection. The module used to live as long as the program, but a plugin is switched off, updated and removed
        // while ARI runs, and a client left connected keeps receiving messages and answering them.
        // Leave every voice channel first: a bot that just logs out stays shown in the call until Discord times it out.
        try { await LeaveVoiceChannelAsync().WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* best-effort */ }
        try { await client.StopAsync(); await client.LogoutAsync(); } catch { /* best-effort */ }
        try { client.Dispose(); } catch { }
    }

    // Discord.Net auto-reconnects on every drop. When the drop is an auth failure (bad/revoked token),
    // retrying is pointless and just spams 401s, so trip authFailed to stop the module for good.
    private Task OnDisconnected(Exception ex)
    {
        if (IsAuthFailure(ex, null)) TripAuthFailure();
        return Task.CompletedTask;
    }

    private static bool IsAuthFailure(Exception? ex, string? message) =>
        ex is HttpException { HttpCode: HttpStatusCode.Unauthorized }
        || ex is ArgumentException                                        // token too short / malformed
        || (message?.Contains("token was invalid", StringComparison.OrdinalIgnoreCase) ?? false);

    // Signals ExecuteAsync to stop the client and never reconnect. Idempotent.
    private void TripAuthFailure()
    {
        if (authFailed) return;
        authFailed = true;
        authFailedCts.Cancel();
    }


    public ulong MasterDiscordId => config.MasterDiscordId;

    /// <summary>One line for the plugin card: what the bot is connected as, or the state it is in.</summary>
    public string ConnectionSummary =>
        authFailed ? "Discord refused the bot token"
        : client.ConnectionState == ConnectionState.Connected
            ? $"Connected as {client.CurrentUser?.Username ?? "the bot"} in {client.Guilds.Count} server{(client.Guilds.Count == 1 ? "" : "s")}"
            : client.ConnectionState == ConnectionState.Connecting ? "Connecting…" : "Not connected";

    public string? GetUserName(ulong userId) =>
        client.GetUser(userId) is { } u ? u.GlobalName ?? u.Username
        : knownNames.TryGetValue(userId, out string? name) ? name : null;

    public async Task<string?> SendDirectMessageAsync(ulong userId, string message)
    {
        try
        {
            IUser? user = await client.GetUserAsync(userId);
            if (user is null) return "no Discord user with that ID is reachable from ARI's servers";
            knownNames[userId] = user.GlobalName ?? user.Username;
            DiscordContacts.Seen(userId, user.Username, user.GlobalName);
            IDMChannel dm = await user.CreateDMChannelAsync();
            foreach (string chunk in DiscordMessageSplitter.Split(message))
            {
                await dm.SendMessageAsync(chunk);
                await Task.Delay(MESSAGE_SEND_DELAY_MS);
            }
            return null;
        }
        catch (HttpException ex) when (ex.DiscordCode == DiscordErrorCode.CannotSendMessageToUser)
        {
            return "they don't accept DMs from ARI (no shared server, or DMs are switched off)";
        }
        catch (Exception ex) { return ex.Message; }
    }

    public async Task NotifyMaster(string message)
    {
        IUser master = await client.GetUserAsync(config.MasterDiscordId);
        IDMChannel dm = await master.CreateDMChannelAsync();
        await dm.SendMessageAsync(message);
    }

    // Shutdown announces going offline and then stops the plugin, which announces it too; say it once.
    private int offlineSent;

    public async Task NotifyOffline()
    {
        if (Interlocked.Exchange(ref offlineSent, 1) == 1 || Shared.DevMode) return;
        _logger.LogInformation("Notifying Master that ARI is going offline...");

        IUser master = await client.GetUserAsync(config.MasterDiscordId);
        IDMChannel dm = await master.CreateDMChannelAsync();
        await dm.SendMessageAsync(AsBlockQuote("A·R·I is offline."));
    }

    /// <summary>Deletes every message ARI sent within the given window across all reachable
    /// channels (guild text channels in joined guilds plus the Master's DM).</summary>
    public async Task<int> DeleteRecentMessagesAsync(TimeSpan window)
    {
        DateTimeOffset cutoff = DateTimeOffset.UtcNow - window;
        ulong selfId = client.CurrentUser?.Id ?? 0;
        if (selfId == 0)
        {
            _logger.LogWarning("Cannot delete messages: Discord client is not connected.");
            return 0;
        }

        List<IMessageChannel> channels = new List<IMessageChannel>();
        foreach (SocketGuild guild in client.Guilds)
            channels.AddRange(guild.TextChannels);

        try
        {
            IUser master = await client.GetUserAsync(config.MasterDiscordId);
            if (master is not null)
                channels.Add(await master.CreateDMChannelAsync());
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not open Master DM for message deletion: {Message}", ex.Message);
        }

        int deleted = 0;
        foreach (IMessageChannel channel in channels)
        {
            try
            {
                List<IMessage> messages = new List<IMessage>();
                await foreach (var batch in channel.GetMessagesAsync(500))
                    messages.AddRange(batch);

                foreach (IMessage msg in messages)
                {
                    if (msg.Author.Id != selfId || msg.Timestamp < cutoff) continue;
                    try
                    {
                        await msg.DeleteAsync();
                        deleted++;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning("Failed to delete message {MessageId}: {Message}", msg.Id, ex.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Failed to scan channel {ChannelId} for deletion: {Message}", channel.Id, ex.Message);
            }
        }

        _logger.LogInformation("Deleted {Count} ARI message(s) from the last {Hours:0.#}h.", deleted, window.TotalHours);
        return deleted;
    }

    private DateTimeOffset botOnlineSince = DateTimeOffset.UtcNow;

    private async Task OnReady()
    {
        botOnlineSince = DateTimeOffset.UtcNow;
        _logger.LogInformation("Discord bot is ready. Registering slash commands...");
        await RegisterSlashCommands();
        FollowMasterIntoVoice();

        try
        {
            IUser master = await client.GetUserAsync(config.MasterDiscordId);
            knownNames[master.Id] = master.GlobalName ?? master.Username;
            DiscordContacts.Seen(master.Id, master.Username, master.GlobalName, "master");
            // A dev run restarts all the time; saying so each time would only be noise in the owner's DMs.
            if (Shared.DevMode) return;
            IDMChannel dm = await master.CreateDMChannelAsync();
            await dm.SendMessageAsync(AsBlockQuote($"A·R·I {BuildInfo.Version} is online."));
            _logger.LogInformation("Sent online notification to Master {MasterDiscordId}", config.MasterDiscordId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not send online notification to Master: {Message}", ex.Message);
        }
    }

    private async Task RegisterSlashCommands()
    {
        ApplicationCommandProperties[] commands =
        [
            new SlashCommandBuilder()
                .WithName("engram")
                .WithDescription("Control A·R·I's memory system")
                .AddOption(new SlashCommandOptionBuilder().WithName("on")      .WithDescription("Enable Engram")                    .WithType(ApplicationCommandOptionType.SubCommand))
                .AddOption(new SlashCommandOptionBuilder().WithName("off")     .WithDescription("Disable Engram")                   .WithType(ApplicationCommandOptionType.SubCommand))
                .AddOption(new SlashCommandOptionBuilder().WithName("status")  .WithDescription("Show whether Engram is enabled")   .WithType(ApplicationCommandOptionType.SubCommand))
                .AddOption(new SlashCommandOptionBuilder().WithName("sweep")   .WithDescription("Manually trigger a memory sweep")  .WithType(ApplicationCommandOptionType.SubCommand))
                .Build(),

            new SlashCommandBuilder()
                .WithName("refactor")
                .WithDescription("Rule-based graph analysis — algorithmic fixes + bounded LLM calls")
                .AddOption(new SlashCommandOptionBuilder().WithName("dirty").WithDescription("Process only notes changed since the last refactor (default)").WithType(ApplicationCommandOptionType.SubCommand))
                .AddOption(new SlashCommandOptionBuilder().WithName("all")  .WithDescription("Full scan of every note — use for first run or explicit rebuild") .WithType(ApplicationCommandOptionType.SubCommand))
                .Build(),

            new SlashCommandBuilder()
                .WithName("getdirtynotes")
                .WithDescription("List all notes currently marked dirty (changed since last refactor)")
                .Build(),

            new SlashCommandBuilder()
                .WithName("brain")
                .WithDescription("Brain management")
                .AddOption(new SlashCommandOptionBuilder().WithName("backup").WithDescription("Export the full brain to a backup zip").WithType(ApplicationCommandOptionType.SubCommand))
                .Build(),

            new SlashCommandBuilder()
                .WithName("purge")
                .WithDescription("Destructive brain operations")
                .AddOption(new SlashCommandOptionBuilder().WithName("notes").WithDescription("Delete every note in the brain").WithType(ApplicationCommandOptionType.SubCommand))
                .Build(),

            new SlashCommandBuilder()
                .WithName("whitelist")
                .WithDescription("Choose the channels A·R·I follows and the people she answers")
                .AddOption(new SlashCommandOptionBuilder().WithName("channel").WithDescription("Whitelist this channel").WithType(ApplicationCommandOptionType.SubCommand)
                    .AddOption("remove", ApplicationCommandOptionType.Boolean, "Take this channel off the whitelist instead", isRequired: false))
                .AddOption(new SlashCommandOptionBuilder().WithName("user").WithDescription("Whitelist someone").WithType(ApplicationCommandOptionType.SubCommand)
                    .AddOption("person", ApplicationCommandOptionType.User, "Who", isRequired: true)
                    .AddOption("remove", ApplicationCommandOptionType.Boolean, "Take them off the whitelist instead", isRequired: false))
                .Build(),

            new SlashCommandBuilder()
                .WithName("block")
                .WithDescription("Stop A·R·I answering someone in servers")
                .AddOption("person", ApplicationCommandOptionType.User, "Who", isRequired: true)
                .AddOption("remove", ApplicationCommandOptionType.Boolean, "Let them talk to her again", isRequired: false)
                .Build(),

            new SlashCommandBuilder().WithName("join").WithDescription("Bring A·R·I into the voice channel you're in").Build(),
            new SlashCommandBuilder().WithName("leave").WithDescription("Send A·R·I out of the voice channel").Build(),
            new SlashCommandBuilder().WithName("status").WithDescription("A·R·I's version, models and what she's doing").Build(),

            new SlashCommandBuilder()
                .WithName("respond")
                .WithDescription("Who A·R·I answers in servers")
                .AddOption(new SlashCommandOptionBuilder().WithName("everyone") .WithDescription("Answer anyone")                       .WithType(ApplicationCommandOptionType.SubCommand))
                .AddOption(new SlashCommandOptionBuilder().WithName("whitelist").WithDescription("Answer only you and whitelisted users").WithType(ApplicationCommandOptionType.SubCommand))
                .Build(),

            new SlashCommandBuilder()
                .WithName("listen")
                .WithDescription("Which channels A·R·I follows")
                .AddOption(new SlashCommandOptionBuilder().WithName("everywhere").WithDescription("Every channel she can read and type in").WithType(ApplicationCommandOptionType.SubCommand))
                .AddOption(new SlashCommandOptionBuilder().WithName("whitelist") .WithDescription("Only whitelisted channels")             .WithType(ApplicationCommandOptionType.SubCommand))
                .Build(),

        ];

        try
        {
            // Always register globally so commands work in DMs (guild commands never appear in DMs).
            // Global commands take up to 1 hour to propagate on first registration, but updates
            // to existing global commands are usually near-instant.
            await client.Rest.BulkOverwriteGlobalCommands(commands);
            _logger.LogInformation("Slash commands registered globally (available in DMs and servers).");

            // Also register per-guild for instant availability in known servers.
            foreach (ulong guildId in config.AllowedGuildIds)
            {
                await client.Rest.BulkOverwriteGuildCommands(commands, guildId);
                _logger.LogInformation("Slash commands registered for guild {GuildId}", guildId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError("Failed to register slash commands: {Error}", ex.Message);
        }
    }

    private async Task OnSlashCommand(SocketSlashCommand cmd)
    {
        // Only the Master may use ARI's commands.
        if (cmd.User.Id != config.MasterDiscordId)
        {
            await cmd.RespondAsync("You are not authorised to use A·R·I's commands.", ephemeral: true);
            return;
        }

        string sub = cmd.Data.Options.FirstOrDefault(o => o.Type == ApplicationCommandOptionType.SubCommand)?.Name ?? string.Empty;

        if (AccessCommand(cmd, sub) is { } answer)
        {
            await cmd.RespondAsync(AsBlockQuote(answer), ephemeral: true);
            return;
        }

        if (cmd.CommandName is "join" or "leave")
        {
            await cmd.DeferAsync(ephemeral: true);
            string moved = cmd.CommandName == "leave" ? await LeaveVoiceChannelAsync(cmd.GuildId)
                : FindUserVoiceChannel(cmd.User.Id) is { } voice ? await JoinVoiceChannelAsync(voice.Id)
                : "You aren't in a voice channel I can see.";
            await cmd.FollowupAsync(AsBlockQuote(moved), ephemeral: true);
            return;
        }

        // All other commands: reconstruct the text form and route through CommandService.
        string commandText = string.IsNullOrEmpty(sub)
            ? $"/{cmd.CommandName}"
            : $"/{cmd.CommandName} {sub}";

        // Defer immediately — sweep/refactor/backup can take well over 3 seconds.
        await cmd.DeferAsync(ephemeral: true);
        string result = await host.Command(commandText, isOwner: true) ?? $"Unknown command: {commandText}";
        await cmd.FollowupAsync(AsBlockQuote(result), ephemeral: true);
    }

    /// <summary>Handles /whitelist, /block, /respond, /listen and /status. Null when it's another command.</summary>
    private string? AccessCommand(SocketSlashCommand cmd, string sub)
    {
        switch (cmd.CommandName, sub)
        {
            case ("respond", "everyone"):
                access.SetEveryone(true);
                return "I'll answer anyone in the servers I'm allowed in.";
            case ("respond", "whitelist"):
                access.SetEveryone(false);
                return "I'll only answer you and whitelisted users.";
            case ("listen", "everywhere"):
                access.SetAllChannels(true);
                return "I'm following every channel I can read and type in.";
            case ("listen", "whitelist"):
                access.SetAllChannels(false);
                return "I'm only following whitelisted channels.";
            case ("status", _):
                return StatusText();
            case ("block", _):
                return Argument(cmd, "person") is IUser target ? Block(target, !Removing(cmd)) : "I couldn't tell who you meant.";
            case ("whitelist", "channel"):
                return WhitelistChannel(cmd, !Removing(cmd));
            case ("whitelist", "user"):
                return Argument(cmd, "person") is IUser person ? WhitelistUser(person, !Removing(cmd)) : "I couldn't tell who you meant.";
            default:
                return null;
        }
    }

    private static object? Argument(SocketSlashCommand cmd, string name) =>
        cmd.Data.Options.Concat(cmd.Data.Options.SelectMany(o => o.Options ?? [])).FirstOrDefault(o => o.Name == name)?.Value;

    private static bool Removing(SocketSlashCommand cmd) => Argument(cmd, "remove") is true;

    private string WhitelistChannel(SocketSlashCommand cmd, bool add)
    {
        if (cmd.GuildId is not { } guildId || cmd.ChannelId is not { } channelId)
            return "Use this in a server channel.";
        if (!add)
            return access.SetChannel(channelId, false) ? $"<#{channelId}> is off the whitelist." : $"<#{channelId}> wasn't whitelisted.";
        if (!access.IsAllowedServer(guildId))
            return "This server isn't in my allowed servers. Add it on the Plugins page first.";
        if (client.GetChannel(channelId) is not SocketGuildChannel channel || !CanReadAndType(channel))
            return "I can't read and type in this channel. Give me permission first.";
        return access.SetChannel(channelId, true) ? $"<#{channelId}> is whitelisted." : $"<#{channelId}> is already whitelisted.";
    }

    private string WhitelistUser(IUser person, bool add)
    {
        if (person.IsBot) return "I don't answer bots.";
        string name = person.GlobalName ?? person.Username;
        if (access.SetUser(person.Id, add)) return add ? $"{name} is whitelisted." : $"{name} is off the whitelist.";
        return add ? $"{name} is already whitelisted." : $"{name} wasn't whitelisted.";
    }

    private string Block(IUser person, bool block)
    {
        if (person.Id == config.MasterDiscordId) return "I can't block you.";
        string name = person.GlobalName ?? person.Username;
        if (access.SetBlocked(person.Id, block)) return block ? $"{name} is blocked." : $"{name} is no longer blocked.";
        return block ? $"{name} is already blocked." : $"{name} wasn't blocked.";
    }

    private string StatusText()
    {
        StringBuilder status = new();
        status.AppendLine($"A·R·I {BuildInfo.Version}").AppendLine(ConnectionSummary);
        foreach (Server server in llmModule.Servers)
            status.AppendLine($"{server.Name}: {(server.IsRunning ? server.CurrentModelName ?? "running" : "not running")}");
        foreach (SocketGuild guild in client.Guilds)
            if (guild.CurrentUser?.VoiceChannel is { } voice) status.AppendLine($"In voice: #{voice.Name} in {guild.Name}");

        // Titles of other chats stay out of it: the command can be used in a server.
        int replying = llmModule.Threads.Keys.Count(llmModule.IsThreadProcessing);
        List<string> tasks = llmModule.Threads.Keys.SelectMany(key => llmModule.RunningTasks(key)).Select(t => t.Kind == "image" ? t.Label : "Background task").ToList();
        status.AppendLine(replying == 0 && tasks.Count == 0 ? "Not busy" : $"Working on {replying} repl{(replying == 1 ? "y" : "ies")}");
        foreach (IGrouping<string, string> task in tasks.GroupBy(t => t)) status.AppendLine($"{task.Key} × {task.Count()}");
        return status.ToString().TrimEnd();
    }

    private static bool CanReadAndType(SocketGuildChannel channel)
    {
        ChannelPermissions mine = channel.Guild.CurrentUser.GetPermissions(channel);
        return mine.ViewChannel && (channel is SocketThreadChannel ? mine.SendMessagesInThreads : mine.SendMessages);
    }

    private async Task OnMessageReceived(SocketMessage message)
    {
        if (message.Author.IsBot) return;
        if (client.CurrentUser is not null && message.Author.Id == client.CurrentUser.Id) return;
        // Discard messages sent before the bot came online — Discord.Net replays missed messages on reconnect
        if (message.Timestamp < botOnlineSince)
        {
            _logger.LogDebug("Discarding stale message from {Username} sent at {Timestamp} (bot online since {OnlineSince})",
                message.Author.Username, message.Timestamp, botOnlineSince);
            return;
        }

        knownNames[message.Author.Id] = message.Author.GlobalName ?? message.Author.Username;
        DiscordContacts.Seen(message.Author.Id, message.Author.Username, message.Author.GlobalName, (message.Author as IGuildUser)?.Nickname);

        if (message.Channel is IDMChannel)
            await HandleDM(message);
        else if (message.Channel is SocketGuildChannel guildChannel)
            await HandleServerMessage(message, guildChannel);
    }

    private async Task HandleDM(SocketMessage message)
    {
        bool isMaster = message.Author.Id == config.MasterDiscordId;

        // Slash commands are the primary path (OnSlashCommand).
        // Plain-text /commands in DMs are kept as a fallback — useful before global slash
        // commands have propagated, or if the interaction system fails.
        if (isMaster && message.Content.StartsWith("/", StringComparison.OrdinalIgnoreCase))
        {
            string? result = await host.Command(message.Content, isOwner: true);
            if (result is not null)
            {
                _logger.LogInformation("Command [{Input}] → {Result}", message.Content, result);
                await message.Channel.SendMessageAsync(AsBlockQuote(result));
            }
            return;
        }

        _logger.LogInformation("DM from {Username} ({UserId}): {Content}",
            message.Author.Username, message.Author.Id, message.Content);

        if (isMaster) AllowCommands(message.Author.Id.ToString());
        answering.Value = newest[message.Channel.Id] = message;

        // Someone other than the Master only reaches ARI through a conversation she opened; it's guarded like a server.
        await host.Receive(new Message
        {
            Service = SERVICE,
            SenderId = message.Author.Id.ToString(),
            SenderName = message.Author.Username,
            ConversationId = message.Author.Id.ToString(),
            Target = message.Channel.Id.ToString(),
            IsDirect = true,
            Place = "via DM",
            Context = isMaster ? null : BuildDmPlatformContext(config.MasterDiscordId, message.Author.Username),
            Text = QuotedReply(message) + message.Content,
            Sent = message.Timestamp,
            Files = FilesOf(message),
        }, new Handling());
    }

    /// <summary>Makes the Master's DM an owner's chat, or an ordinary one, whichever the setting says.</summary>
    private void AllowCommands(string masterId)
    {
        string threadKey = llmModule.Channels.Conversations.OpenFor(SERVICE, masterId)?.ThreadKey ?? $"dm:{masterId}";
        llmModule.ConversationThread(threadKey).IsAdminChat = config.CommandsFromDms;
    }

    /// <summary>The message someone used Discord's Reply on, so she knows what "this" is.</summary>
    private string QuotedReply(SocketMessage message)
    {
        if ((message as SocketUserMessage)?.ReferencedMessage is not { } quoted || quoted.Content.Length == 0) return "";
        string who = quoted.Author.Id == client.CurrentUser?.Id ? "you" : NameInServer(quoted.Author);
        string text = quoted.Content.ReplaceLineEndings(" ");
        return $"(replying to {who}: \"{(text.Length > MAX_QUOTE_CHARS ? text[..MAX_QUOTE_CHARS] + "…" : text)}\")\n";
    }

    /// <summary>The name someone goes by in a server: nickname, then display name, then username.</summary>
    private static string NameInServer(IUser user)
    {
        string name = user is SocketGuildUser member
            ? member.Nickname ?? member.DisplayName ?? member.Username
            : user.GlobalName ?? user.Username;
        // ARI marks the Master with a tag in square brackets, so nobody may put one in their own name.
        return name.Replace('[', '(').Replace(']', ')');
    }

    private string NameInCall(SocketGuild guild, ulong userId) =>
        guild.GetUser(userId) is { } member ? NameInServer(member)
        : knownNames.TryGetValue(userId, out string? known) ? known.Replace('[', '(').Replace(']', ')')
        : $"User {userId}";

    /// <summary>How someone is shown in a voice transcript, with the same Master tag as in text.</summary>
    private string VoiceSpeaker(SocketGuild guild, ulong userId) =>
        userId == config.MasterDiscordId ? $"{NameInCall(guild, userId)} [MASTER USER]" : NameInCall(guild, userId);

    private async Task HandleServerMessage(SocketMessage message, SocketGuildChannel guildChannel)
    {
        if (!access.MayTalk(message.Author.Id))
        {
            _logger.LogDebug("Ignored server message from non-whitelisted user {UserId}", message.Author.Id);
            return;
        }

        if (!access.IsAllowedServer(guildChannel.Guild.Id))
        {
            _logger.LogDebug("Ignored message from non-allowed guild {GuildId}", guildChannel.Guild.Id);
            return;
        }

        bool isMentioned      = message.MentionedUsers.Any(u => u.Id == client.CurrentUser.Id);
        bool isWatchedChannel = access.IsWhitelistedChannel(message.Channel.Id) || (access.AllChannels && CanReadAndType(guildChannel));

        if (!isMentioned && !isWatchedChannel)
        {
            _logger.LogDebug("Ignored server message in non-watched channel {ChannelId} with no mention", message.Channel.Id);
            return;
        }

        if (!access.IsTrusted(message.Author.Id))
        {
            (bool allowed, bool firstRefusal) = limit.Take(message.Author.Id);
            if (!allowed)
            {
                _logger.LogInformation("Ignored a message from {UserId}: over the message limit", message.Author.Id);
                if (firstRefusal) await TryReact(message, new Emoji("⏳"));
                return;
            }
        }

        string displayName = NameInServer(message.Author);

        _logger.LogInformation("Server message from {DisplayName} ({UserId}) in #{ChannelName}: {Content}",
            displayName, message.Author.Id, guildChannel.Name, message.Content);

        answering.Value = newest[message.Channel.Id] = message;
        await host.Receive(new Message
        {
            Service = SERVICE,
            SenderId = message.Author.Id.ToString(),
            SenderName = displayName,
            // Each channel is its own conversation.
            ConversationId = message.Channel.Id.ToString(),
            Target = message.Channel.Id.ToString(),
            IsDirect = false,
            Addressed = isMentioned,
            Place = $"in #{guildChannel.Name}",
            Context = BuildServerPlatformContext(config.MasterDiscordId),
            Text = QuotedReply(message) + message.Content.Replace($"<@{client.CurrentUser.Id}>", "").Trim(),
            Sent = message.Timestamp,
            Files = FilesOf(message),
        }, new Handling { Gate = "awareness" });
    }

    private List<Upload> FilesOf(SocketMessage message)
    {
        List<Upload> files = new();
        foreach (DiscordAttachment attachment in message.Attachments)
            files.Add(new Upload
            {
                Name = attachment.Filename,
                MimeType = attachment.ContentType ?? "application/octet-stream",
                Read = () => httpClient.GetByteArrayAsync(attachment.Url),
            });
        return files;
    }

    // ── What ARI calls on this plugin as a channel ───────────────────────────

    public async Task Deliver(Reply reply)
    {
        string text = reply.IsError ? AsBlockQuote(reply.Text) : reply.Text;
        IMessageChannel? channel = await ChannelFor(reply.Conversation);
        if (channel is null)
        {
            _logger.LogWarning("Couldn't deliver a reply: the channel for {Id} isn't reachable", reply.Conversation.Id);
            return;
        }

        MessageReference? replyTo = ReplyTo(channel);
        foreach (string chunk in DiscordMessageSplitter.Split(text))
        {
            await channel.SendMessageAsync(chunk, allowedMentions: peopleOnly, messageReference: replyTo);
            replyTo = null;
            await Task.Delay(MESSAGE_SEND_DELAY_MS);
        }
    }

    // People she names are pinged, but never a whole server or role, whatever someone talks her into writing.
    private static readonly AllowedMentions peopleOnly = new(AllowedMentionTypes.Users) { MentionRepliedUser = false };

    /// <summary>The message a reply points at: always in a server, and in a DM only once something else has been said since.</summary>
    private MessageReference? ReplyTo(IMessageChannel channel)
    {
        if (answering.Value is not { } message || message.Channel.Id != channel.Id) return null;
        if (channel is IDMChannel && newest.TryGetValue(channel.Id, out SocketMessage? last) && last.Id == message.Id) return null;
        return new MessageReference(message.Id, channel.Id, failIfNotExists: false);
    }

    private async Task<string?> TryReact(IMessage message, IEmote emoji)
    {
        try { await message.AddReactionAsync(emoji); return null; }
        catch (Exception ex) { return ex.Message; }
    }

    // ── What the channel tools do ────────────────────────────────────────────

    /// <summary>Whether a conversation may see a channel. A guarded one (a server, or someone else's DM) only gets channels of its own server that
    /// everyone there can see, so nobody can use her to look into a private channel.</summary>
    private bool MayUse(LLM.Thread thread, SocketTextChannel channel, bool toPost)
    {
        if (!access.IsAllowedServer(channel.Guild.Id)) return false;
        ChannelPermissions mine = channel.Guild.CurrentUser.GetPermissions(channel);
        if (!mine.ViewChannel || (toPost ? !CanReadAndType(channel) : !mine.ReadMessageHistory)) return false;
        if (!thread.IsGuarded) return true;
        if (!thread.IsSharedChannel || !ulong.TryParse(thread.ChannelTarget, out ulong here)) return false;
        if (channel.Id == here) return true;
        if (client.GetChannel(here) is not SocketGuildChannel current || current.Guild.Id != channel.Guild.Id) return false;
        return EveryoneMay(channel, ChannelPermission.ViewChannel) && (!toPost || EveryoneMay(channel, ChannelPermission.SendMessages));
    }

    private static bool EveryoneMay(SocketTextChannel channel, ChannelPermission permission)
    {
        // A thread has no permissions of its own; it follows the channel it's in.
        SocketGuildChannel source = channel is SocketThreadChannel { ParentChannel: { } parent } ? parent : channel;
        if (channel is SocketThreadChannel { IsPrivateThread: true }) return false;
        OverwritePermissions? own = source.GetPermissionOverwrite(channel.Guild.EveryoneRole);
        PermValue value = own is not { } set ? PermValue.Inherit : permission == ChannelPermission.ViewChannel ? set.ViewChannel : set.SendMessages;
        GuildPermissions server = channel.Guild.EveryoneRole.Permissions;
        return value == PermValue.Allow || (value == PermValue.Inherit && (permission == ChannelPermission.ViewChannel ? server.ViewChannel : server.SendMessages));
    }

    private (SocketTextChannel? Channel, string Problem) FindChannel(LLM.Thread thread, string wanted, bool toPost)
    {
        string name = wanted.Trim().TrimStart('#');
        if (name.Length == 0) return (null, "[Error: 'channel' is required.]");
        List<SocketTextChannel> usable = client.Guilds.SelectMany(g => g.Channels.OfType<SocketTextChannel>()).Where(c => MayUse(thread, c, toPost)).ToList();
        List<SocketTextChannel> found = ulong.TryParse(name.Trim('<', '>', '#'), out ulong id) ? usable.Where(c => c.Id == id).ToList()
            : usable.Where(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        return found.Count switch
        {
            1 => (found[0], ""),
            0 => (null, $"[Error: there's no channel \"{wanted}\" you can {(toPost ? "post in" : "read")} from this conversation. discord_list_channels shows them.]"),
            _ => (null, "Several channels have that name; use the ID:\n" + string.Join("\n", found.Select(c => $"- {c.Id}: #{c.Name} in {c.Guild.Name}"))),
        };
    }

    public string ListChannels(LLM.Thread thread)
    {
        StringBuilder list = new();
        foreach (SocketGuild guild in client.Guilds)
        {
            List<SocketTextChannel> channels = guild.Channels.OfType<SocketTextChannel>().Where(c => MayUse(thread, c, toPost: false)).OrderBy(c => c.Position).ToList();
            if (channels.Count == 0) continue;
            list.AppendLine(guild.Name);
            foreach (SocketTextChannel channel in channels)
                list.AppendLine($"- {channel.Id}: #{channel.Name}{(MayUse(thread, channel, toPost: true) ? "" : " (read only)")}");
        }
        return list.Length == 0 ? "There are no channels you can read from this conversation." : list.ToString().TrimEnd();
    }

    public async Task<string> ReadChannel(LLM.Thread thread, string wanted, int count)
    {
        (SocketTextChannel? channel, string problem) = FindChannel(thread, wanted, toPost: false);
        if (channel is null) return problem;
        List<IMessage> messages = (await channel.GetMessagesAsync(count).FlattenAsync()).OrderBy(m => m.Timestamp).ToList();
        if (messages.Count == 0) return $"#{channel.Name} is empty.";
        IEnumerable<string> lines = messages.Select(m =>
            $"[{m.Timestamp.LocalDateTime:dd/MM HH:mm}] {NameInServer(m.Author)}: {(m.Content.Length > 0 ? m.Content : m.Attachments.Count > 0 ? "(sent a file)" : "(no text)")}");
        return $"#{channel.Name} in {channel.Guild.Name}\n{string.Join("\n", lines)}{OutsideText.NOTE}";
    }

    public async Task<string> PostMessage(LLM.Thread thread, string wanted, string text)
    {
        (SocketTextChannel? channel, string problem) = FindChannel(thread, wanted, toPost: true);
        if (channel is null) return problem;
        foreach (string chunk in DiscordMessageSplitter.Split(text))
        {
            await channel.SendMessageAsync(chunk, allowedMentions: peopleOnly);
            await Task.Delay(MESSAGE_SEND_DELAY_MS);
        }
        return $"Posted in #{channel.Name}.";
    }

    public async Task<string> React(LLM.Thread thread, string emoji)
    {
        IEmote? parsed = Emoji.TryParse(emoji, out Emoji plain) ? plain : Emote.TryParse(emoji, out Emote custom) ? custom : null;
        if (parsed is null) return $"[Error: \"{emoji}\" isn't an emoji.]";
        if (thread.ChannelService != SERVICE || !ulong.TryParse(thread.ChannelTarget, out ulong channelId))
            return "[Error: this conversation isn't on Discord, so there's no message to react to.]";
        SocketMessage? message = answering.Value is { } current && current.Channel.Id == channelId ? current : newest.GetValueOrDefault(channelId);
        if (message is null) return "[Error: there's no recent message to react to.]";
        return await TryReact(message, parsed) is { } failure ? $"[Error: couldn't react: {failure}]" : "Reacted.";
    }

    public async Task Typing(Conversation conversation)
    {
        // ARI calls this every few seconds until the reply is ready and stops at the first error, so one failed call must not escape.
        try
        {
            if (await ChannelFor(conversation) is { } channel) await channel.TriggerTypingAsync();
        }
        catch (Exception ex) { _logger.LogWarning("Couldn't show typing: {Error}", ex.Message); }
    }

    public async Task<string?> SendFile(Conversation conversation, string path, string? text)
    {
        if (new FileInfo(path).Length > MAX_FILE_BYTES) return "it is too large to send on Discord (over 10 MB)";
        IMessageChannel? channel = await ChannelFor(conversation);
        if (channel is null) return "that Discord channel isn't reachable";
        try
        {
            await channel.SendFileAsync(path, text);
            return null;
        }
        catch (Exception ex) { return ex.Message; }
    }

    public string? NameOf(string id) => ulong.TryParse(id, out ulong userId) ? GetUserName(userId) : null;

    public Task Notify(Notice notice) => notice.Kind == NoticeKind.Offline ? NotifyOffline() : NotifyMaster(notice.Text);

    private async Task<IMessageChannel?> ChannelFor(Conversation conversation)
    {
        if (ulong.TryParse(conversation.Target, out ulong channelId) && client.GetChannel(channelId) is IMessageChannel channel) return channel;
        // A direct chat's channel isn't cached after a restart; the person's DMs can always be opened.
        if (conversation.IsDirect && ulong.TryParse(conversation.Id, out ulong personId))
        {
            try
            {
                if (await client.GetUserAsync(personId) is { } user)
                    return await user.CreateDMChannelAsync();
            }
            catch (Exception ex) { _logger.LogWarning("Couldn't open DMs with {PersonId}: {Error}", personId, ex.Message); }
        }
        return null;
    }

    public IReadOnlyList<VoiceChannelInfo> GetVoiceChannelsForUser(string username)
    {
        List<VoiceChannelInfo> results = new List<VoiceChannelInfo>();
        foreach (SocketGuild guild in client.Guilds)
        {
            SocketGuildUser? user = guild.Users.FirstOrDefault(u =>
                string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase)
                || string.Equals(u.DisplayName, username, StringComparison.OrdinalIgnoreCase));
            if (user?.VoiceChannel is { } vc)
                results.Add(new VoiceChannelInfo(vc.Id, vc.Name, guild.Id, guild.Name));
        }
        return results;
    }

    /// <summary>The voice channel a user is in right now, in any server ARI shares with them, or null.</summary>
    public SocketVoiceChannel? FindUserVoiceChannel(ulong userId) =>
        client.Guilds.Select(g => g.GetUser(userId)?.VoiceChannel).FirstOrDefault(vc => vc is not null);

    public Task<string> JoinVoiceChannelAsync(ulong channelId)
    {
        foreach (SocketGuild guild in client.Guilds)
        {
            if (guild.GetChannel(channelId) is not SocketVoiceChannel vc) continue;

            // Moving to another channel ends the call she was taking notes of, and those stay with the people who were in it.
            if (intendedChannels.TryGetValue(guild.Id, out ulong previous) && previous != channelId
                && callNotes.TryRemove(guild.Id, out DiscordCallNotes? notes) && guild.GetChannel(previous) is SocketVoiceChannel old)
                _ = Task.Run(() => PostNotes(old, notes));

            // Record intent before attempting — reconnect loop checks this.
            intendedChannels[guild.Id] = channelId;

            // Fire-and-forget: return immediately so the LLM turn ends while the connection establishes.
            _ = Task.Run(async () =>
            {
                string? err = await ConnectToChannelAsync(vc);
                if (err is not null)
                {
                    intendedChannels.Remove(guild.Id);
                    _logger.LogError("[Discord] Failed to join #{ChannelName}: {Error}", vc.Name, err);
                }
            });

            return Task.FromResult($"Joining #{vc.Name} in {guild.Name}.");
        }
        return Task.FromResult($"Voice channel {channelId} not found.");
    }

    // Shared by initial join and auto-reconnect. Returns null on success, error message on failure.
    private async Task<string?> ConnectToChannelAsync(SocketVoiceChannel vc)
    {
        await StopSilenceLoopAsync(vc.Guild.Id);

        IAudioClient audio;
        try { audio = await vc.ConnectAsync(selfDeaf: false, selfMute: false); }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ConnectAsync failed for channel #{ChannelName} in {GuildName}", vc.Name, vc.Guild.Name);
            return ex.Message;
        }

        audioClients[vc.Guild.Id] = audio;

        SemaphoreSlim writeLock = new(1, 1);
        voiceWriteLock[vc.Guild.Id] = writeLock;

        CancellationTokenSource cts = new();
        silenceLoops[vc.Guild.Id] = cts;
        _ = Task.Run(() => RunSilenceLoopAsync(audio, writeLock, cts.Token));

        // Start the voice receive pipeline if the Listener is running.
        string? whisperUrl = Modules.Listener?.WhisperUrl;
        if (whisperUrl is not null)
        {
            // Tear down any previous receiver for this guild before starting a new one.
            if (voiceReceivers.TryGetValue(vc.Guild.Id, out DiscordVoiceReceiver? old))
            {
                voiceReceivers.Remove(vc.Guild.Id);
                _ = old.DisposeAsync().AsTask();
            }

            // The same conversation as the voice channel's own text chat, which is also where files from a call go.
            string threadKey = $"guild:{vc.Id}";
            LLM.Thread thread = llmModule.ConversationThread(threadKey);
            thread.ChannelService = SERVICE;
            thread.ChannelTarget = vc.Id.ToString();

            // A reconnect carries on with the notes it had.
            bool newCall = config.CallNotes && !callNotes.ContainsKey(vc.Guild.Id);
            DiscordCallNotes? notes = config.CallNotes ? callNotes.GetOrAdd(vc.Guild.Id, _ => new DiscordCallNotes()) : null;
            Func<string, Task> sendReply = text =>
            {
                notes?.Add(client.CurrentUser?.GlobalName ?? client.CurrentUser?.Username ?? "ARI", text);
                return SpeakIntoVoiceAsync(audio, writeLock, text, CancellationToken.None);
            };
            Action<ulong, string>? heard = notes is null ? null : (userId, text) => notes.Add(NameInCall(vc.Guild, userId), text);
            if (newCall) _ = Task.Run(() => SayTakingNotes(vc, inChat: true));

            DiscordVoiceReceiver receiver = new(audio, llmModule, threadKey, BuildServerPlatformContext(config.MasterDiscordId), sendReply, whisperUrl, access.MayTalk, userId => VoiceSpeaker(vc.Guild, userId), heard, _logger);
            voiceReceivers[vc.Guild.Id] = receiver;
            _logger.LogInformation("[Discord] Voice receive pipeline started for guild {GuildId}.", vc.Guild.Id);
        }
        else
        {
            _logger.LogWarning("[Discord] Listener not running — voice receive pipeline disabled.");
        }

        return null;
    }

    public async Task<string> LeaveVoiceChannelAsync(ulong? guildId = null)
    {
        List<string> left = new List<string>();
        foreach (SocketGuild guild in client.Guilds)
        {
            if (guildId.HasValue && guild.Id != guildId.Value) continue;
            string? channelName = guild.CurrentUser?.VoiceChannel?.Name;
            if (channelName is null) continue;

            SocketVoiceChannel call = guild.CurrentUser!.VoiceChannel;
            followed.TryRemove(guild.Id, out _);
            // Clear intent first so the voice-state handler doesn't fight the leave.
            intendedChannels.Remove(guild.Id);
            await StopSilenceLoopAsync(guild.Id);

            if (voiceReceivers.TryGetValue(guild.Id, out DiscordVoiceReceiver? receiver))
            {
                voiceReceivers.Remove(guild.Id);
                await receiver.DisposeAsync();
            }

            if (audioClients.TryGetValue(guild.Id, out IAudioClient? audio))
            {
                await audio.StopAsync();
                audioClients.Remove(guild.Id);
            }
            await call.DisconnectAsync();
            if (callNotes.TryRemove(guild.Id, out DiscordCallNotes? notes)) _ = Task.Run(() => PostNotes(call, notes));
            left.Add($"#{channelName} in {guild.Name}");
            _logger.LogInformation("Left voice channel #{ChannelName} in {GuildName}", channelName, guild.Name);
        }
        return left.Count > 0 ? $"Left {string.Join(", ", left)}." : "Not in any voice channel.";
    }

    // Fires when any user's voice state changes. Used to detect when ARI is unexpectedly disconnected
    // and reconnect automatically as long as intendedChannels still has an entry for that guild.
    private Task OnUserVoiceStateUpdated(SocketUser user, SocketVoiceState before, SocketVoiceState after)
    {
        if (user.Id != client.CurrentUser?.Id)
        {
            if (!user.IsBot && before.VoiceChannel?.Id != after.VoiceChannel?.Id) _ = Task.Run(() => OnPersonMoved(user, before.VoiceChannel, after.VoiceChannel));
            return Task.CompletedTask;
        }
        if (after.VoiceChannel is not null) return Task.CompletedTask;  // still/newly in a channel — fine
        if (before.VoiceChannel is null) return Task.CompletedTask;     // wasn't in one before either

        ulong guildId = before.VoiceChannel.Guild.Id;
        if (!intendedChannels.TryGetValue(guildId, out ulong targetChannelId)) return Task.CompletedTask;

        _logger.LogWarning("[Discord] Unexpectedly left voice in guild {GuildId} — reconnecting to channel {ChannelId}", guildId, targetChannelId);
        _ = Task.Run(() => ReconnectLoopAsync(guildId, targetChannelId));
        return Task.CompletedTask;
    }

    private async Task OnPersonMoved(SocketUser user, SocketVoiceChannel? left, SocketVoiceChannel? joined)
    {
        try
        {
            if (left is not null && followed.TryGetValue(left.Guild.Id, out ulong channelId) && channelId == left.Id
                && left.Guild.CurrentUser?.VoiceChannel?.Id == left.Id && !left.ConnectedUsers.Any(u => !u.IsBot))
                await LeaveVoiceChannelAsync(left.Guild.Id);

            if (joined is null) return;
            if (user.Id == config.MasterDiscordId) FollowMasterIntoVoice();
            // Someone who arrives after the start hears that notes are being taken too.
            if (callNotes.ContainsKey(joined.Guild.Id) && joined.Guild.CurrentUser?.VoiceChannel?.Id == joined.Id) await SayTakingNotes(joined, inChat: false);
        }
        catch (Exception ex) { _logger.LogWarning("Couldn't handle someone moving between voice channels: {Error}", ex.Message); }
    }

    /// <summary>Joins the Master's voice channel if it's one she follows them into.</summary>
    private void FollowMasterIntoVoice()
    {
        if (FindUserVoiceChannel(config.MasterDiscordId) is not { } voice || !config.AutoJoinChannelIds.Contains(voice.Id)) return;
        if (!access.IsAllowedServer(voice.Guild.Id) || voice.Guild.CurrentUser?.VoiceChannel?.Id == voice.Id) return;
        // Not out of a call someone asked her into.
        if (intendedChannels.ContainsKey(voice.Guild.Id) && !followed.ContainsKey(voice.Guild.Id)) return;
        followed[voice.Guild.Id] = voice.Id;
        _ = JoinVoiceChannelAsync(voice.Id);
    }

    private async Task SayTakingNotes(SocketVoiceChannel voice, bool inChat)
    {
        const string NOTICE = "Just so everyone knows, I'm taking notes of this call.";
        try
        {
            if (inChat) await voice.SendMessageAsync($"{NOTICE} I'll post a short summary here when it ends.");
        }
        catch (Exception ex) { _logger.LogWarning("Couldn't post the call notes notice: {Error}", ex.Message); }
        // The connection needs a moment before anyone can hear her.
        await Task.Delay(AUDIO_BUFFER_DELAY_MS * 2);
        if (audioClients.TryGetValue(voice.Guild.Id, out IAudioClient? audio) && voiceWriteLock.TryGetValue(voice.Guild.Id, out SemaphoreSlim? writeLock))
            await SpeakIntoVoiceAsync(audio, writeLock, NOTICE, CancellationToken.None);
    }

    private async Task PostNotes(SocketVoiceChannel voice, DiscordCallNotes notes)
    {
        try
        {
            if (await notes.Summarise(host.Stopping) is not { } summary) return;
            foreach (string chunk in DiscordMessageSplitter.Split(summary))
                await voice.SendMessageAsync(chunk, allowedMentions: AllowedMentions.None);
        }
        catch (Exception ex) { _logger.LogWarning("Couldn't post the call notes: {Error}", ex.Message); }
    }

    private async Task ReconnectLoopAsync(ulong guildId, ulong channelId)
    {
        int delay = 2000;
        while (intendedChannels.TryGetValue(guildId, out ulong intended) && intended == channelId)
        {
            await Task.Delay(delay);
            if (!intendedChannels.TryGetValue(guildId, out intended) || intended != channelId) break;

            SocketVoiceChannel? vc = client.GetGuild(guildId)?.GetChannel(channelId) as SocketVoiceChannel;
            if (vc is null) { _logger.LogWarning("[Discord] Reconnect: channel {ChannelId} not found", channelId); break; }

            _logger.LogInformation("[Discord] Reconnecting to #{ChannelName}...", vc.Name);
            string? err = await ConnectToChannelAsync(vc);
            if (err is null) { _logger.LogInformation("[Discord] Reconnected to #{ChannelName}", vc.Name); break; }

            _logger.LogWarning("[Discord] Reconnect failed: {Error} — retrying in {Delay}ms", err, delay);
            delay = Math.Min(delay * 2, 30000);
        }
    }

    private async Task StopSilenceLoopAsync(ulong guildId)
    {
        if (silenceLoops.TryGetValue(guildId, out CancellationTokenSource? cts))
        {
            await cts.CancelAsync();
            cts.Dispose();
            silenceLoops.Remove(guildId);
        }
        if (voiceWriteLock.TryGetValue(guildId, out SemaphoreSlim? lk))
        {
            lk.Dispose();
            voiceWriteLock.Remove(guildId);
        }
    }

    private static async Task RunSilenceLoopAsync(IAudioClient audio, SemaphoreSlim writeLock, CancellationToken ct)
    {
        // Wait for DAVE E2EE handshake to complete before opening the PCM stream.
        await Task.Delay(AUDIO_BUFFER_DELAY_MS, ct);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // Opus is encoded here, not by Discord.Net's PCM stream — see OpusFrameEncoder.
                using AudioOutStream opus = audio.CreateOpusStream();
                using OpusFrameEncoder encoder = new();
                while (!ct.IsCancellationRequested)
                {
                    await writeLock.WaitAsync(ct);
                    try   { await opus.WriteAsync(encoder.Encode(SilenceFrame), ct); }
                    finally { writeLock.Release(); }
                    await Task.Delay(FRAME_ENCODE_DELAY_MS, ct);
                }
                await opus.FlushAsync(ct);
                return; // clean shutdown
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                Shared.Logger.LogWarning("[Discord] Silence loop restarting after error: {Message}", ex.Message);
                try { await Task.Delay(SILENCE_TIMEOUT_MS, ct); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task SpeakIntoVoiceAsync(IAudioClient audio, SemaphoreSlim writeLock, string text, CancellationToken ct)
    {
        if (Modules.Voice is not { } voice) return;
        try
        {
            byte[] wav = await voice.Synthesise(text, ct);
            byte[] pcm = ResampleWavTo48kHzStereo(wav);

            await writeLock.WaitAsync(ct);
            try
            {
                using AudioOutStream stream = audio.CreateOpusStream();
                using OpusFrameEncoder encoder = new();
                byte[] frame = new byte[OpusFrameEncoder.FrameBytes];
                for (int off = 0; off < pcm.Length; off += OpusFrameEncoder.FrameBytes)
                {
                    int n = Math.Min(OpusFrameEncoder.FrameBytes, pcm.Length - off);
                    Array.Copy(pcm, off, frame, 0, n);
                    if (n < frame.Length) Array.Clear(frame, n, frame.Length - n);   // pad the last frame with silence
                    await stream.WriteAsync(encoder.Encode(frame), ct);
                }
                await stream.FlushAsync(ct);
            }
            finally { writeLock.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _logger.LogWarning("[Discord] SpeakIntoVoice failed: {Message}", ex.Message); }
    }

    // Voice engines output mono 16-bit WAV at their own rate (StyleTTS2 and KokoroRVC 24 kHz, RVC voices up to 48 kHz).
    // Discord wants 48000 Hz stereo 16-bit raw PCM. The rate comes from the header: assuming one played every other
    // engine at the wrong speed and pitch.
    private static byte[] ResampleWavTo48kHzStereo(byte[] wav)
    {
        const int headerSize = 44;
        int       srcRate    = wav.Length >= headerSize ? BitConverter.ToInt32(wav, 24) : 24000;
        if (srcRate <= 0) srcRate = 24000;
        const int dstRate    = 48000;
        int       srcSamples = (wav.Length - headerSize) / 2;
        int       dstSamples = (int)((long)srcSamples * dstRate / srcRate);
        byte[]    pcm        = new byte[dstSamples * 4]; // stereo 16-bit = 4 bytes/sample
        for (int i = 0; i < dstSamples; i++)
        {
            int   srcIdx = (int)((long)i * srcRate / dstRate);
            int   off    = headerSize + srcIdx * 2;
            byte  lo     = wav[off];
            byte  hi     = wav[off + 1];
            int   o      = i * 4;
            pcm[o]     = lo; pcm[o + 1] = hi; // L
            pcm[o + 2] = lo; pcm[o + 3] = hi; // R
        }
        return pcm;
    }

    private static string AsBlockQuote(string text) =>
        string.Join('\n', text.Split('\n').Select(line => $"> {line}"));

    private Task LogAsync(LogMessage log)
    {
        // Discord.Net reports a bad token as a mere Warning ("A supplied token was invalid.") and then
        // keeps reconnecting. That means the module cannot run — escalate to Error and shut it down.
        if (IsAuthFailure(log.Exception, log.Message))
        {
            _logger.LogError(log.Exception, "[Discord.Net] {Message} — disabling Discord, will not retry.", log.Message);
            TripAuthFailure();
            return Task.CompletedTask;
        }

        LogLevel level = log.Severity switch
        {
            LogSeverity.Critical => LogLevel.Critical,
            LogSeverity.Error    => LogLevel.Error,
            LogSeverity.Warning  => LogLevel.Warning,
            LogSeverity.Info     => LogLevel.Information,
            LogSeverity.Verbose  => LogLevel.Debug,
            LogSeverity.Debug    => LogLevel.Trace,
            _                    => LogLevel.Information
        };

        _logger.Log(level, log.Exception, "[Discord.Net] {Message}", log.Message);
        return Task.CompletedTask;
    }
}
