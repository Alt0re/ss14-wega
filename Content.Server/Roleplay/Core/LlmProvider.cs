// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Content.Server.Roleplay;

internal sealed record LlmMessage(string Role, string Content);
internal sealed record LlmRequest(IReadOnlyList<LlmMessage> Messages, double Temperature, int MaxTokens);
internal readonly record struct LlmUsage(int Input, int Output, int CacheHit, int CacheMiss, int Reasoning, bool Reported);
internal sealed record LlmResult(string Content, string FinishReason, LlmUsage Usage, TimeSpan Latency);

internal enum LlmError : byte
{
    Configuration,
    Auth,
    Balance,
    RateLimit,
    BadRequest,
    Server,
    Timeout,
    Network,
    Filtered,
    Empty,
    BadReply,
}

/// <summary>A failure that is safe to show and log: messages never contain the API key.</summary>
internal sealed class LlmException(LlmError kind, string message, LlmUsage usage = default) : Exception(message)
{
    public LlmError Kind { get; } = kind;
    /// <summary>Failed answers can still be billed.</summary>
    public LlmUsage Usage { get; } = usage;
    /// <summary>Retrying cannot help until the user changes something.</summary>
    public bool Fatal => Kind is LlmError.Configuration or LlmError.Auth or LlmError.Balance or LlmError.BadRequest;
}

internal interface ILlmProvider
{
    string Name { get; }
    Task<LlmResult> Complete(LlmRequest request, CancellationToken token);
}

/// <summary>OpenAI-compatible Chat Completions with DeepSeek extensions. Never touches game state.</summary>
internal sealed class HttpLlmProvider : ILlmProvider
{
    private const int MaxResponseBytes = 1024 * 1024;

    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, // A redirect could carry the key to another host.
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
        MaxResponseContentBufferSize = MaxResponseBytes,
    };

    private readonly Uri _endpoint;
    private readonly string _model;
    private readonly string? _key;
    private readonly bool _json;
    private readonly bool _thinking;
    private readonly bool _deepSeek;
    private readonly TimeSpan _timeout;
    private readonly HttpClient _client;

    public string Name => $"{_endpoint.Host} · {_model}";

    public HttpLlmProvider(CompanionSettings settings, string? key, HttpClient? client = null)
    {
        _endpoint = ValidateEndpoint(settings.Endpoint);
        if (string.IsNullOrWhiteSpace(settings.Model))
            throw new LlmException(LlmError.Configuration, "Не указана модель.");
        _model = settings.Model;
        _key = string.IsNullOrWhiteSpace(key) ? null : key.Trim();
        _json = settings.JsonMode;
        _thinking = settings.Thinking;
        _deepSeek = settings.IsDeepSeek;
        _timeout = TimeSpan.FromSeconds(settings.TimeoutSeconds);
        _client = client ?? SharedClient;
        if (_deepSeek && _key == null)
            throw new LlmException(LlmError.Configuration, "Не задан ключ API DeepSeek.");
        if (_key != null && _key.Any(c => c is < '!' or > '~'))
            throw new LlmException(LlmError.Configuration, "Ключ API содержит недопустимые символы.");
    }

    public static Uri ValidateEndpoint(string? endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new LlmException(LlmError.Configuration, "Некорректный адрес API. Нужен полный адрес без ключей и параметров.");
        if (uri.Scheme == "http" && !IsLocal(uri))
            throw new LlmException(LlmError.Configuration, "Для внешнего сервиса нужен https.");
        return uri;
    }

    private static bool IsLocal(Uri uri)
    {
        if (uri.IsLoopback)
            return true;
        if (!IPAddress.TryParse(uri.Host, out var ip) || ip.GetAddressBytes() is not { Length: 4 } b)
            return false;
        return b[0] == 10 || b[0] == 192 && b[1] == 168 || b[0] == 172 && b[1] is >= 16 and <= 31;
    }

    public string BuildBody(LlmRequest request)
    {
        var body = new JsonObject
        {
            ["model"] = _model,
            ["stream"] = false,
            ["max_tokens"] = request.MaxTokens,
            ["temperature"] = request.Temperature,
            ["messages"] = new JsonArray(request.Messages.Select(m =>
                (JsonNode) new JsonObject { ["role"] = m.Role, ["content"] = m.Content }).ToArray()),
        };
        if (_json)
            body["response_format"] = new JsonObject { ["type"] = "json_object" };
        // Unknown fields make some local servers fail, so this goes to DeepSeek only.
        if (_deepSeek)
            body["thinking"] = new JsonObject { ["type"] = _thinking ? "enabled" : "disabled" };
        return body.ToJsonString(CompanionJson.Options);
    }

    public async Task<LlmResult> Complete(LlmRequest request, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        using var http = new HttpRequestMessage(HttpMethod.Post, _endpoint);
        http.Content = new StringContent(BuildBody(request), Encoding.UTF8, "application/json");
        var (status, body) = await Send(http, token).ConfigureAwait(false);
        if (status != HttpStatusCode.OK)
            throw Failure(status, body);
        return ParseResponse(body, watch.Elapsed);
    }

    private async Task<(HttpStatusCode, string)> Send(HttpRequestMessage http, CancellationToken token)
    {
        if (_key != null)
            http.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(_timeout);
        try
        {
            using var response = await _client.SendAsync(http, limit.Token).ConfigureAwait(false);
            // DeepSeek may prepend blank keep-alive lines. JSON parsers skip leading whitespace.
            var body = await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
            return (response.StatusCode, body);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new LlmException(LlmError.Timeout, $"Нет ответа за {_timeout.TotalSeconds:0} с.");
        }
        catch (HttpRequestException e)
        {
            throw new LlmException(LlmError.Network, $"Нет связи с {_endpoint.Host} ({e.HttpRequestError}).");
        }
    }

    internal static LlmResult ParseResponse(string body, TimeSpan latency)
    {
        LlmUsage usage = default;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            usage = ParseUsage(root);
            var choice = root.GetProperty("choices")[0];
            var finish = choice.TryGetProperty("finish_reason", out var f) && f.ValueKind == JsonValueKind.String
                ? f.GetString()! : "stop";
            var message = choice.GetProperty("message");
            var content = message.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String
                ? c.GetString()! : "";
            if (finish == "content_filter")
                throw new LlmException(LlmError.Filtered, "Провайдер отклонил ответ своим фильтром.", usage);
            if (finish is "insufficient_system_resource" or "aborted")
                throw new LlmException(LlmError.Server, "Провайдер прервал ответ из-за нагрузки.", usage);
            // In JSON mode DeepSeek replaces unusable output with spaces.
            if (string.IsNullOrWhiteSpace(content))
                throw new LlmException(LlmError.Empty, "Модель вернула пустой ответ.", usage);
            return new LlmResult(content, finish, usage, latency);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException
                                      or IndexOutOfRangeException or FormatException)
        {
            throw new LlmException(LlmError.BadReply, "Ответ сервера не похож на Chat Completions.", usage);
        }
    }

    private static LlmUsage ParseUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object)
            return default;
        int? Int(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) &&
            v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;
        JsonElement Child(string name) => u.TryGetProperty(name, out var v) ? v : default;

        var input = Int(u, "prompt_tokens") ?? 0;
        var hit = Int(u, "prompt_cache_hit_tokens") ?? Int(Child("prompt_tokens_details"), "cached_tokens") ?? 0;
        var miss = Int(u, "prompt_cache_miss_tokens") ?? Math.Max(0, input - hit);
        return new LlmUsage(input, Int(u, "completion_tokens") ?? 0, hit, miss,
            Int(Child("completion_tokens_details"), "reasoning_tokens") ?? 0, true);
    }

    private LlmException Failure(HttpStatusCode status, string body)
    {
        var code = (int) status;
        var detail = Detail(body);
        return code switch
        {
            401 or 403 => new LlmException(LlmError.Auth, $"Ключ API не принят ({code}). Проверь ключ в настройках."),
            402 => new LlmException(LlmError.Balance, "На счёте провайдера закончились средства (402)."),
            429 => new LlmException(LlmError.RateLimit, "Превышен лимит запросов провайдера (429)."),
            408 or >= 500 => new LlmException(LlmError.Server, $"Сервер провайдера недоступен ({code})."),
            _ => new LlmException(LlmError.BadRequest, $"Запрос отклонён ({code}). {detail}".Trim()),
        };
    }

    private string Detail(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("error", out var error))
                return "";
            var text = error.ValueKind == JsonValueKind.String ? error.GetString() :
                error.TryGetProperty("message", out var m) ? m.GetString() : null;
            text ??= "";
            if (_key != null)
                text = text.Replace(_key, "***");
            text = new string(text.Where(c => !char.IsControl(c)).ToArray());
            return text.Length > 200 ? text[..200] : text;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return "";
        }
    }

    /// <summary>Checks key and address without spending tokens.</summary>
    public async Task<string> Probe(CancellationToken token)
    {
        var path = _endpoint.AbsolutePath;
        var cut = path.LastIndexOf("/chat/completions", StringComparison.Ordinal);
        var root = new Uri(_endpoint, (cut >= 0 ? path[..cut] : "") + "/models");
        var (status, body) = await Get(root, token).ConfigureAwait(false);
        if (status != HttpStatusCode.OK)
            throw Failure(status, body);

        var models = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(body);
            foreach (var m in doc.RootElement.GetProperty("data").EnumerateArray())
                models.Add(m.GetProperty("id").GetString() ?? "");
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new LlmException(LlmError.BadReply, "Сервер ответил, но список моделей не читается.");
        }

        var text = models.Contains(_model)
            ? $"Связь есть, модель «{_model}» доступна."
            : $"Связь есть, но модели «{_model}» нет в списке. Доступны: {string.Join(", ", models.Take(12))}.";
        if (!_deepSeek)
            return text;

        (status, body) = await Get(new Uri(_endpoint, "/user/balance"), token).ConfigureAwait(false);
        return status == HttpStatusCode.OK ? $"{text} {ParseBalance(body)}" : text;
    }

    private async Task<(HttpStatusCode, string)> Get(Uri uri, CancellationToken token)
    {
        using var http = new HttpRequestMessage(HttpMethod.Get, uri);
        return await Send(http, token).ConfigureAwait(false);
    }

    internal static string ParseBalance(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var sums = doc.RootElement.GetProperty("balance_infos").EnumerateArray()
                .Select(b => $"{b.GetProperty("total_balance").GetString()} {b.GetProperty("currency").GetString()}");
            var ok = doc.RootElement.GetProperty("is_available").GetBoolean();
            return $"Баланс: {string.Join(", ", sums)}{(ok ? "" : " (средств не хватает для запросов)")}.";
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return "";
        }
    }
}
