// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Content.Server.Roleplay;

/// <summary>One queued action. Target is a short per-turn handle, never an entity id.</summary>
internal sealed record Step(string Type, string? Text = null, string? Target = null, double Seconds = 0);

internal sealed class ParsedReply
{
    public List<Step> Steps { get; } = [];
    public string? Mood { get; set; }
    public string? Goal { get; set; }
    public string? Relation { get; set; }
    public string? Summary { get; set; }
    public List<string> Remember { get; } = [];
    /// <summary>Repairs made and parts ignored. Shown in diagnostics only.</summary>
    public List<string> Notes { get; } = [];
}

/// <summary>Tolerant reader for model output. Unknown actions are dropped, everything else is still played.</summary>
internal static class ReplyParser
{
    public const int MaxSteps = 14;

    /// <summary>Action → does it need a target.</summary>
    public static readonly Dictionary<string, bool> Physical = new()
    {
        ["look"] = true,
        ["approach"] = true,
        ["follow"] = true,
        ["stop"] = false,
        ["retreat"] = false,
        ["sit"] = true,
        ["lie"] = false,
        ["stand"] = false,
        ["take"] = true,
        ["drop"] = false,
        ["give"] = true,
        ["use"] = false,
        ["open"] = true,
        ["close"] = true,
        ["emote"] = false,
        ["touch"] = true,
        ["wait"] = false,
    };

    private static readonly Dictionary<string, string> Aliases = new()
    {
        ["speak"] = "say", ["speech"] = "say", ["talk"] = "say", ["action"] = "me", ["gesture"] = "me",
        ["goto"] = "approach", ["go"] = "approach", ["move"] = "approach", ["walk"] = "approach", ["face"] = "look",
        ["turn"] = "look", ["lay"] = "lie", ["getup"] = "stand", ["standup"] = "stand", ["pickup"] = "take",
        ["pick"] = "take", ["grab"] = "take", ["interact"] = "use", ["leave"] = "retreat", ["pause"] = "wait",
    };

    public static ParsedReply Parse(string raw, string characterName, bool truncated = false)
    {
        var reply = new ParsedReply();
        var start = raw.IndexOf('{');
        if (start < 0)
        {
            // Some local models ignore the JSON request. Their prose is still a usable turn.
            var prose = raw.Replace("```", "").Trim();
            if (prose.Length == 0 || prose[0] is '[' or '<')
                throw new InvalidDataException("В ответе нет JSON.");
            reply.Notes.Add("Модель ответила обычным текстом вместо JSON.");
            reply.Steps.AddRange(RpText.Split(prose).Take(MaxSteps));
            return reply;
        }

        var json = raw[start..];
        var end = json.LastIndexOf('}');
        if (!TryRead(end < 0 ? json : json[..(end + 1)], out var doc))
        {
            var fixedJson = Repair(json);
            if (fixedJson == null || !TryRead(fixedJson, out doc))
                throw new InvalidDataException("Ответ модели не удалось прочитать.");
            reply.Notes.Add("Ответ был оборван, лишнее отброшено.");
        }
        else if (truncated)
            reply.Notes.Add("Ответ упёрся в предел длины.");

        using (doc)
        {
            var root = doc!.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Ответ модели — не объект.");
            reply.Mood = Short(root, "mood", 80);
            reply.Goal = Short(root, "goal", 160);
            reply.Relation = Short(root, "relation", 200);
            reply.Summary = Short(root, "summary", 1600);
            if (root.TryGetProperty("remember", out var memories))
            {
                if (memories.ValueKind == JsonValueKind.String)
                    AddMemory(memories.GetString());
                else if (memories.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in memories.EnumerateArray())
                        AddMemory(m.ValueKind == JsonValueKind.String ? m.GetString() : null);
                }
            }

            if (root.TryGetProperty("actions", out var actions) && actions.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in actions.EnumerateArray())
                    ReadAction(a);
            }
            else if (root.TryGetProperty("do", out _))
                ReadAction(root);
            else if (reply.Summary == null && reply.Remember.Count == 0 && reply.Mood == null)
                throw new InvalidDataException("В ответе модели нет actions.");
        }

        if (reply.Steps.Count > MaxSteps)
        {
            reply.Notes.Add($"Слишком много действий, оставлено {MaxSteps}.");
            reply.Steps.RemoveRange(MaxSteps, reply.Steps.Count - MaxSteps);
        }

        return reply;

        void AddMemory(string? text)
        {
            text = text == null ? "" : RpText.Flatten(text);
            if (text.Length > 3 && reply.Remember.Count < 3)
                reply.Remember.Add(text.Length > 300 ? text[..300] : text);
        }

        void ReadAction(JsonElement a)
        {
            if (a.ValueKind == JsonValueKind.String)
            {
                reply.Steps.AddRange(RpText.Split(a.GetString()!));
                return;
            }

            if (a.ValueKind != JsonValueKind.Object)
                return;
            var type = (Get(a, "do") ?? Get(a, "type") ?? Get(a, "action") ?? "").Trim().ToLowerInvariant();
            type = Aliases.GetValueOrDefault(type, type);
            var text = Get(a, "text") ?? Get(a, "content") ?? "";
            switch (type)
            {
                case "say":
                    reply.Steps.AddRange(RpText.Split(text).Select(s =>
                        s.Type == "me" ? s with { Text = RpText.CleanEmote(s.Text!, characterName) } : s));
                    return;
                case "whisper":
                case "radio":
                    reply.Steps.AddRange(RpText.Chunks(RpText.CleanSpeech(text)).Select(t => new Step(type, t)));
                    return;
                case "me":
                    reply.Steps.AddRange(RpText.Chunks(RpText.CleanEmote(text, characterName)).Select(t => new Step("me", t)));
                    return;
            }

            if (!Physical.TryGetValue(type, out var needsTarget))
            {
                reply.Notes.Add($"Неизвестное действие «{Clip(type, 30)}» пропущено.");
                return;
            }

            var target = Get(a, "target")?.Trim();
            if (string.IsNullOrEmpty(target))
                target = null;
            if (needsTarget && target == null)
            {
                reply.Notes.Add($"У действия «{type}» нет цели, пропущено.");
                return;
            }

            var seconds = a.TryGetProperty("seconds", out var sec) && sec.ValueKind == JsonValueKind.Number &&
                sec.TryGetDouble(out var n) ? Math.Clamp(n, 0.5, 15) : 2;
            reply.Steps.Add(new Step(type, text.Length > 0 ? Clip(RpText.Flatten(text), 40) : null,
                target == null ? null : Clip(target, 40), type == "wait" ? seconds : 0));
        }
    }

    private static string Clip(string text, int max) => text.Length > max ? text[..max] : text;

    private static string? Get(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetDouble().ToString(CultureInfo.InvariantCulture),
            _ => null,
        } : null;

    private static string? Short(JsonElement e, string name, int max)
    {
        var text = Get(e, name);
        if (text == null)
            return null;
        text = RpText.Flatten(text);
        return text.Length == 0 ? null : Clip(text, max);
    }

    private static bool TryRead(string json, out JsonDocument? doc)
    {
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                MaxDepth = 12, AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip,
            });
            return true;
        }
        catch (JsonException)
        {
            doc = null;
            return false;
        }
    }

    /// <summary>Cuts a truncated object back to its last complete nested value and closes the brackets.</summary>
    private static string? Repair(string json)
    {
        var stack = new Stack<char>();
        var inString = false;
        var escaped = false;
        string? best = null;
        for (var i = 0; i < json.Length; i++)
        {
            var c = json[i];
            if (inString)
            {
                if (escaped)
                    escaped = false;
                else if (c == '\\')
                    escaped = true;
                else if (c == '"')
                    inString = false;
                continue;
            }

            switch (c)
            {
                case '"':
                    inString = true;
                    break;
                case '{':
                    stack.Push('}');
                    break;
                case '[':
                    stack.Push(']');
                    break;
                case '}' or ']':
                    if (!stack.TryPop(out var open) || open != c)
                        return best;
                    best = json[..(i + 1)] + string.Concat(stack);
                    if (stack.Count == 0)
                        return best;
                    break;
            }
        }

        return best;
    }
}
