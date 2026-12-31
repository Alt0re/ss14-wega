// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Content.Server.Roleplay;

/// <summary>OpenAI-compatible Chat Completions. No game objects or access to the game thread.</summary>
internal sealed class CompanionApi
{
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
    })
    {
        Timeout = TimeSpan.FromSeconds(35),
        MaxResponseContentBufferSize = 64 * 1024,
    };

    private readonly Uri _endpoint;
    private readonly string _model;
    private readonly string? _key;
    private readonly HttpClient _client;

    internal CompanionApi(string? endpoint, string? model, string? key, HttpClient? client = null)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            !(uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            string.IsNullOrWhiteSpace(model))
            throw new InvalidDataException();
        _endpoint = uri;
        _model = model;
        _key = key;
        _client = client ?? Client;
    }

    public async Task<Step[]> Respond(string rules, string user, Scene scene, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint);
        if (!string.IsNullOrWhiteSpace(_key))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key);
        request.Content = JsonContent.Create(new
        {
            model = _model,
            stream = false,
            max_tokens = 420,
            messages = new[]
            {
                new { role = "system", content = rules },
                new { role = "user", content = user },
            },
        }, options: Dialogue.Json);
        using var response = await _client.SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        using var json = JsonDocument.Parse(body);
        var content = json.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content");
        return Dialogue.Validate(content.GetString() ?? throw new InvalidDataException(), scene);
    }

    public static Step[] Demo(string kind, bool idle, Scene scene, string text = "")
    {
        if (idle)
            return [new Step("me", "задумчиво оглядывается.")];
        if (kind == "me")
            return [new Step("look", Target: "player"), new Step("me", "замечает жест и кивает в ответ.")];
        if (kind == "touch")
            return [new Step("look", Target: "player"), new Step("say", "Да? Я здесь.")];
        var cue = text.Trim().TrimEnd('.', '!', '?').ToLowerInvariant();
        if (cue == "встань")
            return [new Step("stand"), new Step("me", "расправляет плечи.")];
        if (cue == "присядь")
        {
            var seat = scene.Nearby.FirstOrDefault(o => o.Kind == "seat");
            if (seat == null)
                return [new Step("say", "Здесь негде сесть.")];
            return [new Step("stand"), new Step("approach", Target: seat.Id), new Step("sit", Target: seat.Id)];
        }
        if (!scene.Seated && scene.Nearby[0].Distance > 1.6)
            return [new Step("approach", Target: "player"), new Step("say", "Слушаю. Как прошла смена?")];
        return [new Step("look", Target: "player"), new Step("say", "Я слышу тебя. Как прошла смена?")];
    }
}
