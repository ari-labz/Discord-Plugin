namespace ARI.Plugins.Discord;

/// <summary>Who ARI answers in servers and where she listens. Slash commands change it while she runs, and every change is saved.</summary>
public sealed class DiscordAccess
{
    private readonly object gate = new();
    private readonly ulong masterDiscordId;

    private bool everyone;
    private bool allChannels;
    private HashSet<ulong> users = [];
    private HashSet<ulong> channels = [];
    private HashSet<ulong> guilds = [];
    private HashSet<ulong> blocked = [];

    public DiscordAccess(DiscordSettings settings)
    {
        masterDiscordId = settings.MasterDiscordId;
        Read(settings);
    }

    public bool AllChannels { get { lock (gate) return allChannels; } }

    public bool MayTalk(ulong userId)
    {
        lock (gate) return userId == masterDiscordId || (!blocked.Contains(userId) && (everyone || users.Contains(userId)));
    }

    /// <summary>The Master and whitelisted users have no message limit.</summary>
    public bool IsTrusted(ulong userId)
    {
        lock (gate) return userId == masterDiscordId || users.Contains(userId);
    }

    public bool IsWhitelistedChannel(ulong channelId)
    {
        lock (gate) return channels.Contains(channelId);
    }

    public bool IsAllowedServer(ulong guildId)
    {
        lock (gate) return guilds.Count == 0 || guilds.Contains(guildId);
    }

    public void SetEveryone(bool on) => Change(s => s.RespondToEveryone = on);

    public void SetAllChannels(bool on) => Change(s => s.ListenInAllChannels = on);

    /// <returns>False when the list already was that way.</returns>
    public bool SetChannel(ulong channelId, bool whitelisted) => Change(s => Put(s.WatchedChannelIds, channelId, whitelisted));

    /// <returns>False when the list already was that way.</returns>
    public bool SetUser(ulong userId, bool whitelisted) => Change(s => Put(s.WhitelistedUserIds, userId, whitelisted));

    /// <returns>False when the list already was that way.</returns>
    public bool SetBlocked(ulong userId, bool block) => Change(s => Put(s.BlockedUserIds, userId, block));

    private static bool Put(List<ulong> ids, ulong id, bool present)
    {
        if (!present) return ids.RemoveAll(x => x == id) > 0;
        if (ids.Contains(id)) return false;
        ids.Add(id);
        return true;
    }

    private T Change<T>(Func<DiscordSettings, T> edit)
    {
        lock (gate)
        {
            DiscordSettings settings = DiscordStore.Get();
            T result = edit(settings);
            DiscordStore.Set(settings);
            Read(settings);
            return result;
        }
    }

    private void Read(DiscordSettings settings)
    {
        everyone = settings.RespondToEveryone;
        allChannels = settings.ListenInAllChannels;
        users = [.. settings.WhitelistedUserIds];
        channels = [.. settings.WatchedChannelIds];
        guilds = [.. settings.AllowedGuildIds];
        blocked = [.. settings.BlockedUserIds];
    }
}
