namespace ARI.Plugins.Discord;

/// <summary>Stops one person keeping the model busy. The Master and whitelisted users have no limit.</summary>
internal sealed class DiscordMessageLimit(int perWindow)
{
    internal const int DEFAULT_LIMIT = 20;
    private static readonly TimeSpan window = TimeSpan.FromMinutes(10);

    private readonly object gate = new();
    private readonly Dictionary<ulong, Queue<DateTime>> sent = new();
    private readonly HashSet<ulong> told = [];

    /// <summary>Counts a message. FirstRefusal is true once each time someone reaches the limit, so they can be told once.</summary>
    internal (bool Allowed, bool FirstRefusal) Take(ulong userId)
    {
        if (perWindow <= 0) return (true, false);
        DateTime now = DateTime.UtcNow;
        lock (gate)
        {
            foreach (ulong quiet in sent.Where(s => s.Key != userId && s.Value.All(at => now - at > window)).Select(s => s.Key).ToList())
            {
                sent.Remove(quiet);
                told.Remove(quiet);
            }
            if (!sent.TryGetValue(userId, out Queue<DateTime>? times)) sent[userId] = times = new();
            while (times.Count > 0 && now - times.Peek() > window) times.Dequeue();
            if (times.Count >= perWindow) return (false, told.Add(userId));
            times.Enqueue(now);
            told.Remove(userId);
            return (true, false);
        }
    }
}
