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
    private const int MAX_MESSAGE_LENGTH = 2000;
    private const int MESSAGE_SEND_DELAY_MS = 500;

    // Voice audio pipeline delays
    private const int AUDIO_BUFFER_DELAY_MS = 1500;
    private const int FRAME_ENCODE_DELAY_MS = 20;
    private const int SILENCE_TIMEOUT_MS = 1000;
    private const int CRASH_RECOVERY_DELAY_MS = 8000;

    public const string SERVICE = "discord";
    private const long MAX_FILE_BYTES = 10 * 1024 * 1024;

    private readonly DiscordSocketClient client;
    private readonly DiscordConfig config;
    private readonly IPluginHost host;
    private readonly LLMModule llmModule;
    private readonly HttpClient httpClient = new();
    private readonly ILogger _logger;
    private readonly Dictionary<ulong, IAudioClient>            audioClients   = new();
    private readonly Dictionary<ulong, CancellationTokenSource> silenceLoops   = new();
    private readonly Dictionary<ulong, SemaphoreSlim>           voiceWriteLock = new();
    private readonly Dictionary<ulong, DiscordVoiceReceiver>    voiceReceivers = new();
    // Last text channel where a message was received per guild.
    private readonly Dictionary<ulong, ISocketMessageChannel> lastTextChannels = new();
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
            "You are present in a Discord server. Each message shows who is speaking and in which channel. " +
            $"Your master's Discord user ID is {masterDiscordId}. Messages from other users are NOT from your master — reason carefully about what is appropriate to share. " +
            "The 'discord_tools' group gives you full Discord control: joining/leaving voice channels, sending messages, listing channels and members, and more. " +
            "NEVER state that you cannot do something in Discord without first loading discord_tools and attempting it — your capabilities come from those tools, not from assumptions. " +
            "IMPORTANT: When calling tools, write NO text whatsoever — not before, not after, not between calls. " +
            "Do not narrate, explain, or acknowledge what you are doing. Execute silently. " +
            "Only write a text reply if the user asked a direct question or an action explicitly failed.";
    }

    public DiscordModule(IPluginHost host, LLMModule llmModule, DiscordConfig config)
    {
        this.host = host;
        _logger = host.Loggers.CreateLogger("ARI.Discord");
        _logger.LogInformation("Initialising Discord...");

        this.llmModule = llmModule;
        this.config     = config;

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
            return;
        }

        try { await Task.Delay(Timeout.Infinite, linked.Token); }
        catch (OperationCanceledException) { }

        if (authFailed) _logger.LogError("Discord authentication failed (401 Unauthorized) - module disabled, will not retry.");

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
            foreach (string chunk in SplitIntoChunks(message))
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

        try
        {
            IUser master = await client.GetUserAsync(config.MasterDiscordId);
            knownNames[master.Id] = master.GlobalName ?? master.Username;
            DiscordContacts.Seen(master.Id, master.Username, master.GlobalName, "master");
            // A dev run restarts all the time; saying so each time would only be noise in the owner's DMs.
            if (Shared.DevMode) return;
            IDMChannel dm = await master.CreateDMChannelAsync();
            await dm.SendMessageAsync(AsBlockQuote("A·R·I is online."));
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

        string sub = cmd.Data.Options.FirstOrDefault()?.Name ?? string.Empty;

        // All other commands: reconstruct the text form and route through CommandService.
        string commandText = string.IsNullOrEmpty(sub)
            ? $"/{cmd.CommandName}"
            : $"/{cmd.CommandName} {sub}";

        // Defer immediately — sweep/refactor/backup can take well over 3 seconds.
        await cmd.DeferAsync(ephemeral: true);
        string result = await host.Command(commandText, isOwner: true) ?? $"Unknown command: {commandText}";
        await cmd.FollowupAsync(AsBlockQuote(result), ephemeral: true);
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
            Text = message.Content,
            Sent = message.Timestamp,
            Files = FilesOf(message),
        }, new Handling());
    }

    /// <summary>The Master and anyone on the whitelist may talk to ARI in a server, in text or by voice. Everyone else is ignored.</summary>
    private bool MayTalkToAri(ulong userId)
        => userId == config.MasterDiscordId || (config.WhitelistedUserIds?.Contains(userId) ?? false);

    private async Task HandleServerMessage(SocketMessage message, SocketGuildChannel guildChannel)
    {
        if (!MayTalkToAri(message.Author.Id))
        {
            _logger.LogDebug("Ignored server message from non-whitelisted user {UserId}", message.Author.Id);
            return;
        }

        if (config.AllowedGuildIds.Count > 0 && !config.AllowedGuildIds.Contains(guildChannel.Guild.Id))
        {
            _logger.LogDebug("Ignored message from non-allowed guild {GuildId}", guildChannel.Guild.Id);
            return;
        }

        bool isMentioned      = message.MentionedUsers.Any(u => u.Id == client.CurrentUser.Id);
        bool isWatchedChannel = config.WatchedChannelIds.Contains(message.Channel.Id);

        if (!isMentioned && !isWatchedChannel)
        {
            _logger.LogDebug("Ignored server message in non-watched channel {ChannelId} with no mention", message.Channel.Id);
            return;
        }

        // Track the most recent text channel per guild so voice replies have a destination.
        if (message.Channel is ISocketMessageChannel textCh)
            lastTextChannels[guildChannel.Guild.Id] = textCh;

        // Prefer server nickname → display name → username so Ari sees the name people actually go by.
        string displayName = message.Author is SocketGuildUser guildUser
            ? guildUser.Nickname ?? guildUser.DisplayName ?? guildUser.Username
            : message.Author.Username;

        _logger.LogInformation("Server message from {DisplayName} ({UserId}) in #{ChannelName}: {Content}",
            displayName, message.Author.Id, guildChannel.Name, message.Content);

        await host.Receive(new Message
        {
            Service = SERVICE,
            SenderId = message.Author.Id.ToString(),
            SenderName = displayName,
            ConversationId = guildChannel.Guild.Id.ToString(),
            Target = message.Channel.Id.ToString(),
            IsDirect = false,
            Addressed = isMentioned,
            Place = $"in #{guildChannel.Name}",
            Context = BuildServerPlatformContext(config.MasterDiscordId),
            Text = message.Content.Replace($"<@{client.CurrentUser.Id}>", "").Trim(),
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
        IMessageChannel? channel = ChannelFor(reply.Conversation);

        if (channel is null)
        {
            // A direct chat's channel isn't cached after a restart; the person's DMs always work.
            if (reply.Conversation.IsDirect && ulong.TryParse(reply.Conversation.Id, out ulong personId))
            {
                string? failure = await SendDirectMessageAsync(personId, text);
                if (failure is not null) _logger.LogWarning("Couldn't deliver a reply to {PersonId}: {Failure}", personId, failure);
            }
            return;
        }

        foreach (string chunk in SplitIntoChunks(text))
        {
            await channel.SendMessageAsync(chunk);
            await Task.Delay(MESSAGE_SEND_DELAY_MS);
        }
    }

    public async Task Typing(Conversation conversation)
    {
        IMessageChannel? channel = ChannelFor(conversation);
        if (channel is not null) await channel.TriggerTypingAsync();
    }

    public async Task<string?> SendFile(Conversation conversation, string path, string? text)
    {
        if (new FileInfo(path).Length > MAX_FILE_BYTES) return "it is too large to send on Discord (over 10 MB)";
        IMessageChannel? channel = ChannelFor(conversation);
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

    private IMessageChannel? ChannelFor(Conversation conversation)
    {
        if (ulong.TryParse(conversation.Target, out ulong channelId) && client.GetChannel(channelId) is IMessageChannel channel) return channel;
        if (!conversation.IsDirect && ulong.TryParse(conversation.Id, out ulong guildId) && lastTextChannels.TryGetValue(guildId, out ISocketMessageChannel? last)) return last;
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

            string threadKey = $"guild:{vc.Guild.Id}";
            Func<string, Task> sendReply = text => SpeakIntoVoiceAsync(audio, writeLock, text, CancellationToken.None);

            DiscordVoiceReceiver receiver = new(audio, llmModule, threadKey, BuildServerPlatformContext(config.MasterDiscordId), sendReply, whisperUrl, MayTalkToAri, _logger);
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
            await guild.CurrentUser!.VoiceChannel.DisconnectAsync();
            left.Add($"#{channelName} in {guild.Name}");
            _logger.LogInformation("Left voice channel #{ChannelName} in {GuildName}", channelName, guild.Name);
        }
        return left.Count > 0 ? $"Left {string.Join(", ", left)}." : "Not in any voice channel.";
    }

    // Fires when any user's voice state changes. Used to detect when ARI is unexpectedly disconnected
    // and reconnect automatically as long as intendedChannels still has an entry for that guild.
    private Task OnUserVoiceStateUpdated(SocketUser user, SocketVoiceState before, SocketVoiceState after)
    {
        if (user.Id != client.CurrentUser?.Id) return Task.CompletedTask;
        if (after.VoiceChannel is not null) return Task.CompletedTask;  // still/newly in a channel — fine
        if (before.VoiceChannel is null) return Task.CompletedTask;     // wasn't in one before either

        ulong guildId = before.VoiceChannel.Guild.Id;
        if (!intendedChannels.TryGetValue(guildId, out ulong targetChannelId)) return Task.CompletedTask;

        _logger.LogWarning("[Discord] Unexpectedly left voice in guild {GuildId} — reconnecting to channel {ChannelId}", guildId, targetChannelId);
        _ = Task.Run(() => ReconnectLoopAsync(guildId, targetChannelId));
        return Task.CompletedTask;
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

    private static IEnumerable<string> SplitIntoChunks(string text)
    {
        for (int i = 0; i < text.Length; i += MAX_MESSAGE_LENGTH)
            yield return text.Substring(i, Math.Min(MAX_MESSAGE_LENGTH, text.Length - i));
    }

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
