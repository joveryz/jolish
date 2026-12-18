using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Jolish.Api;

internal static class ApiServerDefaults
{
    public const int Port = 18000;

    public const int Concurrency = 4;
    public const int MinConcurrency = 1;
    public const int MaxConcurrency = 16;

    public static string NewKey() => "jolish-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    public static string EndpointUrl(int port) => $"http://127.0.0.1:{port}/v1/chat/completions";
}

/// <summary>A chat completion request reduced to what a Copilot session takes: one system prompt and one user prompt.</summary>
internal sealed record ChatPrompt(string System, string Prompt, bool Stream);

/// <summary>The subset of the OpenAI Chat Completions wire format the API server speaks.</summary>
internal static class OpenAiFormat
{
    public const string DefaultSystem = "You are a helpful assistant.";

    /// <summary>
    /// System messages become the session's system prompt. A single user message is sent as is; a longer
    /// conversation is flattened into a transcript, since every request gets a fresh session.
    /// </summary>
    public static ChatPrompt ParseRequest(string json)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new FormatException($"Invalid JSON: {ex.Message}");
        }

        if (root?["messages"] is not JsonArray messages || messages.Count == 0)
        {
            throw new FormatException("\"messages\" must be a non-empty array.");
        }

        var system = new List<string>();
        var turns = new List<(string Role, string Content)>();
        foreach (var message in messages)
        {
            var role = message?["role"]?.GetValue<string>() ?? throw new FormatException("Every message needs a \"role\".");
            var content = ContentText(message["content"]);
            if (role is "system" or "developer")
            {
                system.Add(content);
            }
            else
            {
                turns.Add((role, content));
            }
        }

        if (turns.Count == 0)
        {
            throw new FormatException("At least one user message is required.");
        }

        var prompt = turns is [(_, var only)]
            ? only
            : string.Join("\n\n", turns.Select(t => $"{(t.Role == "assistant" ? "Assistant" : "User")}: {t.Content}"));
        var stream = root["stream"] is JsonValue s && s.TryGetValue<bool>(out var b) && b;
        var systemPrompt = string.Join("\n\n", system.Where(s => s.Length > 0));
        return new ChatPrompt(systemPrompt.Length > 0 ? systemPrompt : DefaultSystem, prompt, stream);
    }

    /// <summary>Content is a string or an array of parts; only text parts are kept.</summary>
    private static string ContentText(JsonNode? content) => content switch
    {
        null => "",
        JsonValue v when v.TryGetValue<string>(out var text) => text,
        JsonArray parts => string.Concat(parts
            .Where(p => p?["type"]?.GetValue<string>() == "text")
            .Select(p => p!["text"]?.GetValue<string>() ?? "")),
        _ => throw new FormatException("Unsupported message content."),
    };

    public static string NewId() => "chatcmpl-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));

    public static string Completion(string id, string model, string content) => new JsonObject
    {
        ["id"] = id,
        ["object"] = "chat.completion",
        ["created"] = Now(),
        ["model"] = model,
        ["choices"] = new JsonArray(new JsonObject
        {
            ["index"] = 0,
            ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = content },
            ["finish_reason"] = "stop",
        }),
    }.ToJsonString();

    /// <summary>One server-sent event; <paramref name="finish"/> marks the last chunk of the message.</summary>
    public static string Chunk(string id, string model, string? content, bool first = false, bool finish = false)
    {
        var delta = new JsonObject();
        if (first)
        {
            delta["role"] = "assistant";
        }

        if (content is not null)
        {
            delta["content"] = content;
        }

        var chunk = new JsonObject
        {
            ["id"] = id,
            ["object"] = "chat.completion.chunk",
            ["created"] = Now(),
            ["model"] = model,
            ["choices"] = new JsonArray(new JsonObject
            {
                ["index"] = 0,
                ["delta"] = delta,
                ["finish_reason"] = finish ? "stop" : null,
            }),
        };
        return $"data: {chunk.ToJsonString()}\n\n";
    }

    public const string Done = "data: [DONE]\n\n";

    public static string Models(string model) => new JsonObject
    {
        ["object"] = "list",
        ["data"] = new JsonArray(new JsonObject { ["id"] = model, ["object"] = "model", ["owned_by"] = "github-copilot" }),
    }.ToJsonString();

    public static string Error(string message, string type) => new JsonObject
    {
        ["error"] = new JsonObject { ["message"] = message, ["type"] = type },
    }.ToJsonString();

    public static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
}
