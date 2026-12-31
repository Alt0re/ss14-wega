// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Content.Server.Roleplay;

/// <summary>Scripted answers without network and costs. Used for trying out the body and for automatic tests.</summary>
internal sealed class MockLlmProvider : ILlmProvider
{
    private int _turn;
    public string Name => "тестовый режим";
    public TimeSpan Delay { get; init; }
    public Func<LlmRequest, int, string>? Script { get; init; }

    public async Task<LlmResult> Complete(LlmRequest request, CancellationToken token)
    {
        if (Delay > TimeSpan.Zero)
            await Task.Delay(Delay, token).ConfigureAwait(false);
        var turn = Interlocked.Increment(ref _turn);
        var text = Script != null ? Script(request, turn) : Default(request);
        var estimate = new TokenEstimator();
        var input = request.Messages.Sum(m => estimate.Count(m.Content));
        return new LlmResult(text, "stop", new LlmUsage(input, estimate.Count(text), 0, input, 0, true), Delay);
    }

    private string Default(LlmRequest request)
    {
        var last = request.Messages[^1].Content;
        var said = last.Split('\n').LastOrDefault(l => l.Contains(" говорит: ") || l.Contains(" шепчет: "))?.ToLowerInvariant() ?? "";
        var near = last.Split('\n').LastOrDefault(l => l.StartsWith("Рядом: ", StringComparison.Ordinal))?[7..]
            .Split("; ").Select(i => i.Split(' ')[0]).ToArray() ?? [];
        string? First(char kind) => near.FirstOrDefault(i => i.Length > 1 && i[0] == kind && char.IsDigit(i[1]));
        var actions = new JsonArray();
        void Do(string type, string? text = null, string? target = null)
        {
            var o = new JsonObject { ["do"] = type };
            if (text != null) o["text"] = text;
            if (target != null) o["target"] = target;
            actions.Add((JsonNode) o);
        }

        bool Has(params string[] words) => words.Any(said.Contains);
        if (last.Contains("молчит уже"))
            Do("me", "задумчиво оглядывается по сторонам.");
        else if (Has("присядь", "сядь") && First('s') is { } seat)
        {
            Do("approach", target: seat);
            Do("sit", target: seat);
        }
        else if (Has("ляг", "приляг"))
            Do("lie", target: First('b'));
        else if (Has("встань", "поднимись"))
            Do("stand");
        else if (Has("за мной", "следуй") && First('p') is { } leader)
            Do("follow", target: leader);
        else if (Has("стой", "остановись"))
            Do("stop");
        else if (Has("отойди"))
            Do("retreat");
        else if (Has("возьми", "подними") && First('i') is { } item)
        {
            Do("approach", target: item);
            Do("take", target: item);
        }
        else if (Has("брось", "положи"))
            Do("drop");
        else if (Has("дай", "отдай") && First('p') is { } taker)
            Do("give", target: taker);
        else if (Has("открой") && First('d') is { } door)
        {
            Do("approach", target: door);
            Do("open", target: door);
        }
        else if (Has("обними") && First('p') is { } friend)
        {
            Do("approach", target: friend);
            Do("touch", "обнять", friend);
        }
        else
        {
            if (First('p') is { } partner)
                Do("look", target: partner);
            Do("me", $"слушает и кивает ({_turn}).");
            if (said.Length > 0)
                Do("say", $"Я тебя слышу. Это тестовый режим, ход {_turn}.");
        }

        var reply = new JsonObject { ["actions"] = actions };
        if (last.Contains("Добавь поле summary"))
            reply["summary"] = $"Тестовое резюме хода {_turn}.";
        return reply.ToJsonString(CompanionJson.Options);
    }
}
