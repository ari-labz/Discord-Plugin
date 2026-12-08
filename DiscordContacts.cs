using System.Text.Json;

using ARI.Common;

namespace ARI.Plugins.Discord;

/// <summary>
/// Discord user IDs and the names people go by, kept in app data (never in the repo) so ARI can DM someone by name.
/// Learned from every message she sees, plus names she's told ("Hesus is 1234…"). An ID is never guessed: a name with
/// no entry means asking for the ID.
/// </summary>
internal static class DiscordContacts
{
    private static readonly string FilePath = Path.Combine(Paths.PersistentData, "DiscordContacts.json");
    private static readonly object Lock = new();
    private static Dictionary<string, Contact>? cache;

    internal sealed class Contact
    {
        public List<string> Names { get; set; } = [];
        public DateTime LastSeen { get; set; }
    }

    /// <summary>Records a user seen in a message or lookup, adding any names not already known.</summary>
    internal static void Seen(ulong id, params string?[] names) => Update(id, names, touch: true);

    internal static void AddNames(ulong id, IEnumerable<string> names) => Update(id, names.ToArray(), touch: false);

    internal static List<(ulong Id, List<string> Names)> Find(string query)
    {
        string q = query.Trim().TrimStart('@');
        lock (Lock)
            return Load()
                .Where(kv => kv.Value.Names.Any(n => n.Equals(q, StringComparison.OrdinalIgnoreCase))
                             || kv.Value.Names.Any(n => n.Contains(q, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(kv => kv.Value.Names.Any(n => n.Equals(q, StringComparison.OrdinalIgnoreCase)))
                .ThenByDescending(kv => kv.Value.LastSeen)
                .Select(kv => (ulong.Parse(kv.Key), kv.Value.Names.ToList()))
                .ToList();
    }

    private static void Update(ulong id, string?[] names, bool touch)
    {
        if (id == 0) return;
        lock (Lock)
        {
            Dictionary<string, Contact> all = Load();
            if (!all.TryGetValue(id.ToString(), out Contact? c))
                all[id.ToString()] = c = new Contact();
            bool changed = false;
            foreach (string name in names.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!.Trim()))
                if (!c.Names.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    c.Names.Add(name);
                    changed = true;
                }
            // Last-seen only matters to the day, so most messages cost no write.
            if (touch && c.LastSeen.Date != DateTime.UtcNow.Date)
            {
                c.LastSeen = DateTime.UtcNow;
                changed = true;
            }
            if (changed)
                Save(all);
        }
    }

    private static Dictionary<string, Contact> Load()
    {
        if (cache is not null) return cache;
        try
        {
            cache = File.Exists(FilePath)
                ? JsonSerializer.Deserialize<Dictionary<string, Contact>>(File.ReadAllText(FilePath)) ?? new()
                : new();
        }
        catch { cache = new(); }
        return cache;
    }

    private static void Save(Dictionary<string, Contact> all)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true }));
    }
}
