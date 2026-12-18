using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Jolish.Core;
using Jolish.Services;

namespace Jolish.Api;

/// <summary>Runs one completion; streams through the callback when it is set, and returns the full text.</summary>
internal delegate Task<string> CompleteFunc(ChatPrompt prompt, Action<string>? onDelta, CancellationToken ct);

/// <summary>
/// An OpenAI-compatible Chat Completions endpoint on 127.0.0.1, so other local apps (for example a page-translation
/// browser extension) can use Copilot through Jolish. Every request needs the bearer key: any web page in a browser
/// can reach localhost, and CORS is open so browser extensions can call it.
/// </summary>
internal sealed class ApiServer : IDisposable
{
    private const int MaxBodyBytes = 1 << 20;

    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _slots;
    private readonly byte[] _key;
    private readonly Func<string> _model;
    private readonly CompleteFunc _complete;

    /// <param name="concurrency">Completions run at once; further requests wait for a free slot.</param>
    public ApiServer(int port, string key, int concurrency, Func<string> model, CompleteFunc complete)
    {
        Port = port;
        Concurrency = Math.Clamp(concurrency, ApiServerDefaults.MinConcurrency, ApiServerDefaults.MaxConcurrency);
        _slots = new SemaphoreSlim(Concurrency);
        _key = Encoding.UTF8.GetBytes(key);
        _model = model;
        _complete = complete;
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
    }

    public int Port { get; }

    public int Concurrency { get; }

    /// <summary>Throws <see cref="HttpListenerException"/> when the port is taken.</summary>
    public void Start()
    {
        _listener.Start();
        _ = AcceptLoopAsync();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception) when (_stop.IsCancellationRequested || !_listener.IsListening)
            {
                return;
            }
            catch (Exception ex)
            {
                Log.Error("API Server accept failed", ex);
                continue;
            }

            _ = Task.Run(() => HandleAsync(context));
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        var request = context.Request;
        var response = context.Response;
        try
        {
            response.AddHeader("Access-Control-Allow-Origin", "*");
            response.AddHeader("Access-Control-Allow-Headers", "Authorization, Content-Type");
            response.AddHeader("Access-Control-Allow-Methods", "GET, POST, OPTIONS");
            response.AddHeader("Access-Control-Allow-Private-Network", "true");

            if (request.HttpMethod == "OPTIONS")
            {
                response.StatusCode = (int)HttpStatusCode.NoContent;
                return;
            }

            if (!IsAuthorized(request))
            {
                await WriteJsonAsync(response, HttpStatusCode.Unauthorized, OpenAiFormat.Error("Missing or wrong API key (see Jolish Settings → API Server).", "invalid_api_key"));
                return;
            }

            var path = request.Url?.AbsolutePath.TrimEnd('/') ?? "";
            switch (request.HttpMethod, path)
            {
                case ("GET", "/v1/models" or "/models"):
                    await WriteJsonAsync(response, HttpStatusCode.OK, OpenAiFormat.Models(_model()));
                    break;
                case ("POST", "/v1/chat/completions" or "/chat/completions"):
                    await ChatAsync(request, response);
                    break;
                default:
                    await WriteJsonAsync(response, HttpStatusCode.NotFound, OpenAiFormat.Error($"Unknown endpoint: {request.HttpMethod} {path}", "not_found"));
                    break;
            }
        }
        catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException)
        {
            // The client went away.
        }
        catch (Exception ex)
        {
            Log.Error("API Server request failed", ex);
        }
        finally
        {
            try { response.Close(); } catch { /* already closed */ }
        }
    }

    private bool IsAuthorized(HttpListenerRequest request)
    {
        var header = request.Headers["Authorization"];
        const string prefix = "Bearer ";
        if (header is null || !header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(header[prefix.Length..].Trim()), _key);
    }

    private async Task ChatAsync(HttpListenerRequest request, HttpListenerResponse response)
    {
        if (request.ContentLength64 > MaxBodyBytes)
        {
            await WriteJsonAsync(response, HttpStatusCode.RequestEntityTooLarge, OpenAiFormat.Error("The request is too large.", "invalid_request_error"));
            return;
        }

        ChatPrompt prompt;
        try
        {
            using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
            prompt = OpenAiFormat.ParseRequest(await reader.ReadToEndAsync(_stop.Token));
        }
        catch (FormatException ex)
        {
            await WriteJsonAsync(response, HttpStatusCode.BadRequest, OpenAiFormat.Error(ex.Message, "invalid_request_error"));
            return;
        }

        var model = _model();
        var id = OpenAiFormat.NewId();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        await _slots.WaitAsync(cts.Token);
        try
        {
            if (prompt.Stream)
            {
                await StreamAsync(response, prompt, id, model, cts);
                return;
            }

            string text;
            try
            {
                text = await _complete(prompt, null, cts.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Error("API Server completion failed", ex);
                await WriteJsonAsync(response, HttpStatusCode.BadGateway, OpenAiFormat.Error(CopilotService.Describe(ex), "upstream_error"));
                return;
            }

            await WriteJsonAsync(response, HttpStatusCode.OK, OpenAiFormat.Completion(id, model, text));
        }
        finally
        {
            _slots.Release();
        }
    }

    /// <summary>Server-sent events. If the client disconnects, the completion is cancelled (which stops billing).</summary>
    private async Task StreamAsync(HttpListenerResponse response, ChatPrompt prompt, string id, string model, CancellationTokenSource cts)
    {
        response.StatusCode = (int)HttpStatusCode.OK;
        response.ContentType = "text/event-stream; charset=utf-8";
        response.AddHeader("Cache-Control", "no-cache");
        response.SendChunked = true;

        var deltas = Channel.CreateUnbounded<string>();
        var work = Task.Run(async () =>
        {
            try
            {
                return await _complete(prompt, d => deltas.Writer.TryWrite(d), cts.Token);
            }
            finally
            {
                deltas.Writer.TryComplete();
            }
        });

        try
        {
            await WriteEventAsync(response, OpenAiFormat.Chunk(id, model, null, first: true));
            var sent = false;
            await foreach (var delta in deltas.Reader.ReadAllAsync(cts.Token))
            {
                await WriteEventAsync(response, OpenAiFormat.Chunk(id, model, delta));
                sent = true;
            }

            string text;
            try
            {
                text = await work;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Error("API Server completion failed", ex);
                await WriteEventAsync(response, $"data: {OpenAiFormat.Error(CopilotService.Describe(ex), "upstream_error")}\n\n");
                return;
            }

            if (!sent)
            {
                await WriteEventAsync(response, OpenAiFormat.Chunk(id, model, text));
            }

            await WriteEventAsync(response, OpenAiFormat.Chunk(id, model, null, finish: true));
            await WriteEventAsync(response, OpenAiFormat.Done);
        }
        catch (Exception) when (!work.IsCompleted)
        {
            cts.Cancel();
            try { await work; } catch { /* cancelled */ }
            throw;
        }
    }

    private static async Task WriteEventAsync(HttpListenerResponse response, string text)
    {
        var bytes = OpenAiFormat.Utf8(text);
        await response.OutputStream.WriteAsync(bytes);
        await response.OutputStream.FlushAsync();
    }

    private static async Task WriteJsonAsync(HttpListenerResponse response, HttpStatusCode status, string json)
    {
        var bytes = OpenAiFormat.Utf8(json);
        response.StatusCode = (int)status;
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _listener.Close(); } catch { /* best effort */ }
        _stop.Dispose();
    }
}
