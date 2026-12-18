#pragma warning disable MCPSDK001 // Typed (structured) responses are experimental in the SDK.

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Jolish.Core;
using Microsoft.Copilot;

namespace Jolish.Services;

internal sealed record ModelOption(string Id, string Display);

/// <summary>
/// One long-lived CopilotClient (runtime startup is the slow part); a fresh, tool-less session per request
/// so no conversation context accumulates and token cost stays per-request.
/// </summary>
internal sealed class CopilotService : IAsyncDisposable
{
    private static readonly TimeSpan TextTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan JsonTimeout = TimeSpan.FromSeconds(120);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    private readonly SemaphoreSlim _startLock = new(1, 1);
    private CopilotClient? _client;

    /// <summary>
    /// Empty mode sets COPILOT_DISABLE_KEYTAR=1 and keeps credentials under COPILOT_HOME (our BaseDirectory),
    /// so a regular `copilot login` (stored in the system keychain) is not visible. The user signs in once into
    /// Jolish's own home with this command, run in their own terminal.
    /// </summary>
    public static string LoginCommand => OperatingSystem.IsWindows()
        ? $"$env:COPILOT_HOME=\"{AppPaths.CopilotDir}\"; $env:COPILOT_DISABLE_KEYTAR=\"1\"; copilot login"
        : $"COPILOT_HOME=\"{AppPaths.CopilotDir}\" COPILOT_DISABLE_KEYTAR=1 copilot login";

    public IReadOnlyList<ModelOption> Models { get; private set; } = [];

    public bool IsConnected => _client is not null;

    /// <summary>(Re)starts the runtime and verifies authentication by listing models.</summary>
    public Task ConnectAsync(CancellationToken ct = default) => ConnectCoreAsync(reconnect: true, ct);

    /// <summary>
    /// Connects under the lock unless already connected. Concurrent requests (translation and polish start together)
    /// must share one client rather than each reconnecting and disposing the other's.
    /// </summary>
    private async Task<CopilotClient> EnsureConnectedAsync(CancellationToken ct)
    {
        if (_client is { } client)
        {
            return client;
        }

        await ConnectCoreAsync(reconnect: false, ct);
        return _client ?? throw new InvalidOperationException("Not connected to Copilot.");
    }

    private async Task ConnectCoreAsync(bool reconnect, CancellationToken ct)
    {
        await _startLock.WaitAsync(ct);
        try
        {
            if (_client is not null)
            {
                if (!reconnect)
                {
                    return;
                }

                await _client.DisposeAsync();
                _client = null;
            }

            Directory.CreateDirectory(AppPaths.CopilotDir);
            var runtime = RuntimeConnection.ForInProcess();
            runtime.BaseDirectory = AppPaths.CopilotDir;
            var client = new CopilotClient(new CopilotClientOptions { Mode = CopilotClientMode.Empty, Runtime = runtime });
            try
            {
                await client.StartAsync(ct);
                var models = await client.ListModelsAsync(ct);
                Models = models
                    .Select(m => new ModelOption(m.Id, FormatModel(m.Id, m.Name, $"{m.ModelPickerPriceCategory}")))
                    .OrderBy(m => m.Display, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch
            {
                await client.DisposeAsync();
                throw;
            }

            _client = client;
        }
        finally
        {
            _startLock.Release();
        }
    }

    public Task<string> TranslateToChineseAsync(string text, string? model, string systemPrompt, Action<string> onDelta, UsageMeter? usage, CancellationToken ct) =>
        WithSessionAsync(model, systemPrompt, streaming: true, usage,
            session => SendStreamingAsync(session, Prompts.WrapUserText(text), onDelta, ct), ct);

    public Task<EnglishVersions> TranslateToEnglishAsync(string text, string? model, string systemPrompt, UsageMeter? usage, CancellationToken ct) =>
        WithSessionAsync(model, systemPrompt, streaming: false, usage, session =>
            session.SendAndWaitAsync<EnglishVersions>(new MessageOptions { Prompt = Prompts.WrapUserText(text) }, JsonOptions, JsonTimeout, ct), ct);

    /// <summary>Retries once when the rewrite is implausible (empty or truncated), since that is a sporadic model glitch.</summary>
    public async Task<PolishResult> PolishAsync(string text, string? model, string systemPrompt, UsageMeter? usage, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var result = await WithSessionAsync(model, systemPrompt, streaming: false, usage, session =>
                session.SendAndWaitAsync<PolishResult>(new MessageOptions { Prompt = Prompts.WrapUserText(text) }, JsonOptions, JsonTimeout, ct), ct);
            if (PolishCheck.IsPlausible(text, result.Polished))
            {
                result.Issues = PolishCheck.MeaningfulIssues(result.Issues);
                return result;
            }

            Log.Info($"Implausible polish result (attempt {attempt}, {result.Polished.Trim().Length} of {text.Trim().Length} chars).");
            if (attempt == 2)
            {
                throw new InvalidOperationException("The model returned an incomplete rewrite. Please retry.");
            }
        }
    }

    /// <summary>A multi-turn conversation (Ask window). Context accumulates until the chat is disposed.</summary>
    public async Task<ChatSession> StartChatAsync(string? model, string systemPrompt, UsageMeter? usage, CancellationToken ct)
    {
        var (client, session) = await CreateSessionAsync(model, systemPrompt, streaming: true, usage, ct);
        return new ChatSession(client, session);
    }

    /// <summary>One plain completion with the caller's own prompts (the API server). Streams when <paramref name="onDelta"/> is set.</summary>
    public Task<string> CompleteAsync(string? model, string systemPrompt, string prompt, Action<string>? onDelta, UsageMeter? usage, CancellationToken ct) =>
        WithSessionAsync(model, systemPrompt, streaming: onDelta is not null, usage,
            session => SendStreamingAsync(session, prompt, onDelta ?? (_ => { }), ct), ct);

    internal static async Task<string> SendStreamingAsync(CopilotSession session, string prompt, Action<string> onDelta, CancellationToken ct)
    {
        using var sub = session.On<SessionEvent>(e =>
        {
            if (e is AssistantMessageDeltaEvent delta && !string.IsNullOrEmpty(delta.Data.DeltaContent))
            {
                onDelta(delta.Data.DeltaContent);
            }
        });
        var reply = await session.SendAndWaitAsync(new MessageOptions { Prompt = prompt }, TextTimeout, ct);
        return reply?.Data.Content?.Trim() ?? throw new InvalidOperationException("The model returned no content.");
    }

    private async Task<(CopilotClient Client, CopilotSession Session)> CreateSessionAsync(string? model, string systemPrompt, bool streaming, UsageMeter? usage, CancellationToken ct)
    {
        var client = await EnsureConnectedAsync(ct);
        var session = await client.CreateSessionAsync(new CreateSessionOptions
        {
            Model = string.IsNullOrWhiteSpace(model) ? null : model,
            SystemMessage = new SystemMessageConfig { Mode = SystemMessageMode.Replace, Content = systemPrompt },
            Tools = new SessionToolOptions { AvailableTools = [] },
            Events = new SessionEventOptions { Streaming = streaming },
        }, ct);
        if (usage is not null)
        {
            // One event per model call; the subscription ends when the session is disposed.
            session.On<SessionEvent>(e =>
            {
                if (e is AssistantUsageEvent u)
                {
                    usage.Add(u.Data.CopilotUsage?.TotalNanoAiu, u.Data.AiCreditsStatus == AiCreditsStatus.Complete);
                }
            });
        }

        return (client, session);
    }

    private async Task<T> WithSessionAsync<T>(string? model, string systemPrompt, bool streaming, UsageMeter? usage, Func<CopilotSession, Task<T>> run, CancellationToken ct)
    {
        var (client, session) = await CreateSessionAsync(model, systemPrompt, streaming, usage, ct);
        try
        {
            return await run(session);
        }
        catch (OperationCanceledException)
        {
            await AbortQuietlyAsync(session);
            throw;
        }
        finally
        {
            await DeleteQuietlyAsync(client, session);
        }
    }

    /// <summary>Cancelling only stops waiting; abort so the runtime stops generating (and billing) too.</summary>
    internal static async Task AbortQuietlyAsync(CopilotSession session)
    {
        try { await session.AbortAsync(); } catch { /* best effort */ }
    }

    internal static async Task DeleteQuietlyAsync(CopilotClient client, CopilotSession session)
    {
        var id = session.SessionId;
        await session.DisposeAsync();
        try
        {
            await client.DeleteSessionAsync(id);
        }
        catch (Exception ex)
        {
            Log.Info($"DeleteSession failed: {ex.GetType().Name}");
        }
    }

    private static string FormatModel(string id, string? name, string price)
    {
        var display = string.IsNullOrWhiteSpace(name) || name == id ? id : $"{name}  ({id})";
        return string.IsNullOrWhiteSpace(price) ? display : $"{display}  · price: {price}";
    }

    public static string Describe(Exception ex) => ex switch
    {
        RemoteRpcException r when r.Message.Contains("authenticat", StringComparison.OrdinalIgnoreCase) =>
            "Not signed in to Copilot (Jolish uses its own sign-in). Tray menu → \"Copy sign-in command\", run it in a terminal (PowerShell on Windows), then click \"Reconnect to Copilot\".",
        TimeoutException => "The request timed out. Please retry.",
        JsonException => "The model returned an unexpected format. Please retry.",
        _ => ex.Message,
    };

    public async ValueTask DisposeAsync()
    {
        if (_client is not null)
        {
            await _client.DisposeAsync();
            _client = null;
        }
    }
}
