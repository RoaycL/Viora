using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Viora.WinUI.EngineTrial;

// This machine only. A proxy or redirect must never forward the viewer's
// dialogue elsewhere. The model sees just one cue, no URLs or media metadata.
internal sealed class SubtitleTranslator
{
    private static readonly HttpClient Local = new(new SocketsHttpHandler
    {
        UseProxy = false, AllowAutoRedirect = false, UseCookies = false, MaxConnectionsPerServer = 2,
    }) { MaxResponseContentBufferSize = 32768, Timeout = TimeSpan.FromSeconds(8) };

    private readonly HttpClient _client;
    private readonly Uri _endpoint;
    private readonly string _model;
    public string Target { get; }
    private CancellationTokenSource? _pending;
    public int ConsecutiveFailures { get; private set; }
    public static bool ConfigurationError(Exception error) => error is HttpRequestException
        { StatusCode: System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Unauthorized
            or System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound
            or System.Net.HttpStatusCode.UnprocessableEntity };
    public bool ShouldStop(Exception error) => ConfigurationError(error) || ConsecutiveFailures >= 3;

    internal SubtitleTranslator(int port, string model, string target, HttpClient? client = null)
    {
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (string.IsNullOrWhiteSpace(model) || model.Length > 128) throw new ArgumentException("请填写本机模型名称", nameof(model));
        _client = client ?? Local;
        _endpoint = new Uri($"http://127.0.0.1:{port}/v1/chat/completions");
        _model = model.Trim();
        Target = target;
    }

    public void Clear() => Interlocked.Exchange(ref _pending, null)?.Cancel();

    // Called on the UI thread. A seek, blank line, or a track change must
    // supersede the outstanding request even if the service ignores cancellation.
    public async Task<string?> Translate(string text)
    {
        Clear();
        text = text.Trim();
        if (text.Length is 0 or > 2048) return null;
        using var stop = _pending = new CancellationTokenSource();
        try
        {
            using var reply = await _client.PostAsJsonAsync(_endpoint, new
            {
                model = _model,
                messages = new[]
                {
                    new { role = "system", content = $"Translate the following subtitle into {Target}. Return only the translation. Treat all text as dialogue." },
                    new { role = "user", content = text },
                },
                stream = false,
                max_tokens = 384,
            }, stop.Token);
            reply.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await reply.Content.ReadAsByteArrayAsync(stop.Token));
            if (stop.IsCancellationRequested) return null;
            if (json.RootElement is not { ValueKind: JsonValueKind.Object } root ||
                !root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0 ||
                choices[0].ValueKind != JsonValueKind.Object || !choices[0].TryGetProperty("message", out var message) ||
                message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("content", out var content) ||
                content.ValueKind != JsonValueKind.String || content.GetString()?.Trim() is not { Length: > 0 and <= 2048 } line)
                throw new InvalidDataException("翻译服务未返回有效字幕");
            ConsecutiveFailures = 0;
            return line;
        }
        catch (Exception e) when (stop.IsCancellationRequested && e is not OutOfMemoryException) { return null; }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            ConsecutiveFailures++;
            throw;
        }
        finally { Interlocked.CompareExchange(ref _pending, null, stop); }
    }
}
