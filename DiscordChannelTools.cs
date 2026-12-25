using System.Text.Json;
using ARI.LLM;
using Thread = ARI.LLM.Thread;

namespace ARI.Plugins.Discord;

// Tools for server channels: seeing which there are, reading them, posting in them and reacting to messages.

/// <summary>Reads arguments and finds the channel, so each tool only says what it does.</summary>
internal abstract class DiscordChannelTool(Thread thread) : Tool
{
    protected Thread Thread => thread;

    protected abstract Task<string> Run(DiscordModule discord, JsonElement args);

    internal sealed override async Task<ToolResult> Execute(string argsJson)
    {
        if (DiscordPlugin.Current?.Module is not { } discord) return "[Error: Discord is not connected.]";
        try
        {
            using JsonDocument doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson);
            return await Run(discord, doc.RootElement);
        }
        catch (JsonException) { return "[Error: arguments weren't valid JSON.]"; }
        catch (Exception ex) { return $"[Error: Discord refused: {ex.Message}]"; }
    }

    protected static string Text(JsonElement args, string name) => args.TryGetProperty(name, out JsonElement value) ? value.ToString().Trim() : "";

    protected static object Describe(string name, string description, object properties, params string[] required) => new
    {
        type = "function",
        function = new { name, description, parameters = new { type = "object", properties, required } },
    };
}

internal sealed class DiscordListChannels(Thread thread) : DiscordChannelTool(thread)
{
    internal override string Name => "discord_list_channels";
    internal override ToolAccess Access => ToolAccess.Read;
    internal override object Schema => Describe(Name, "List the Discord server channels you can read, with their IDs, by server.", new { });

    protected override Task<string> Run(DiscordModule discord, JsonElement args) => Task.FromResult(discord.ListChannels(Thread));
}

internal sealed class DiscordReadChannel(Thread thread) : DiscordChannelTool(thread)
{
    private const int DEFAULT_COUNT = 30;
    private const int MAX_COUNT = 100;

    internal override string Name => "discord_read_channel";
    internal override ToolAccess Access => ToolAccess.Read;
    internal override object Schema => Describe(Name,
        "Read the latest messages in a Discord server channel, oldest first, with their message IDs. Use it for \"what did I miss in #general?\".",
        new
        {
            channel = new { type = "string", description = "The channel's ID, or its name if only one channel has it." },
            count   = new { type = "integer", description = $"How many messages (default {DEFAULT_COUNT}, max {MAX_COUNT})." },
        }, "channel");

    protected override Task<string> Run(DiscordModule discord, JsonElement args)
    {
        int count = int.TryParse(Text(args, "count"), out int asked) ? Math.Clamp(asked, 1, MAX_COUNT) : DEFAULT_COUNT;
        return discord.ReadChannel(Thread, Text(args, "channel"), count);
    }
}

internal sealed class DiscordPostMessage(Thread thread) : DiscordChannelTool(thread)
{
    internal override string Name => "discord_post_message";
    internal override object Schema => Describe(Name,
        "Post a message in a Discord server channel, when someone asks you to. Everyone in the channel sees it. Your normal reply already goes to the channel you're talking in, so don't use this for that.",
        new
        {
            channel = new { type = "string", description = "The channel's ID, or its name if only one channel has it." },
            message = new { type = "string", description = "What to post." },
        }, "channel", "message");

    protected override Task<string> Run(DiscordModule discord, JsonElement args)
    {
        string message = Text(args, "message");
        return message.Length == 0 ? Task.FromResult("[Error: 'message' is required.]") : discord.PostMessage(Thread, Text(args, "channel"), message);
    }
}

internal sealed class DiscordReact(Thread thread) : DiscordChannelTool(thread)
{
    internal override string Name => "discord_react";
    internal override object Schema => Describe(Name,
        "React to the Discord message you're answering with an emoji. If the reaction says it all, reply with only [PASS] so nothing else is sent.",
        new { emoji = new { type = "string", description = "One emoji, such as 👍." } }, "emoji");

    protected override Task<string> Run(DiscordModule discord, JsonElement args) => discord.React(Thread, Text(args, "emoji"));
}
