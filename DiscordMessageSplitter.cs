namespace ARI.Plugins.Discord;

/// <summary>Discord takes 2,000 characters a message. This cuts longer text where a reader would: between paragraphs, then lines, sentences
/// and words. A code block that has to be cut is closed and opened again, so both halves still show as code.</summary>
internal static class DiscordMessageSplitter
{
    internal const int MAX_LENGTH = 2000;
    private const string FENCE = "```";
    // Room to close a code block that has to be cut.
    private const int LIMIT = MAX_LENGTH - 8;
    // A cut earlier than this would leave a stub of a message, so the next kind of break is tried instead.
    private const double EARLIEST_CUT = 0.4;

    private static readonly string[] breaks = ["\n\n", "\n", ". ", "! ", "? ", " "];

    internal static List<string> Split(string text)
    {
        List<string> parts = [];
        string rest = text.Trim();
        while (rest.Length > MAX_LENGTH)
        {
            int cut = CutAt(rest);
            string part = rest[..cut].TrimEnd();
            rest = rest[cut..].TrimStart('\n', ' ');
            if (OpenFence(part) is { } fence)
            {
                part += "\n" + FENCE;
                rest = fence + "\n" + rest;
            }
            parts.Add(part);
        }
        if (rest.Length > 0) parts.Add(rest);
        return parts;
    }

    private static int CutAt(string text)
    {
        int earliest = (int)(LIMIT * EARLIEST_CUT);
        foreach (string mark in breaks)
        {
            int at = text.LastIndexOf(mark, LIMIT - mark.Length, StringComparison.Ordinal);
            if (at >= earliest) return at + mark.Length;
        }
        // Never between the two halves of an emoji.
        return char.IsHighSurrogate(text[LIMIT - 1]) ? LIMIT - 1 : LIMIT;
    }

    /// <summary>The opening line of a code block still open at the end of the text, or null.</summary>
    private static string? OpenFence(string text)
    {
        string? open = null;
        foreach (string line in text.Split('\n'))
        {
            string trimmed = line.Trim();
            if (!trimmed.StartsWith(FENCE, StringComparison.Ordinal)) continue;
            if (open is not null) open = null;
            else if (!trimmed[FENCE.Length..].Contains(FENCE)) open = trimmed.Length <= 30 ? trimmed : FENCE;
        }
        return open;
    }
}
