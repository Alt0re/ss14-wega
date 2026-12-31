// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Content.Server.Roleplay;

internal enum TurnKind : byte
{
    Reply,
    Initiative,
}

internal sealed record Turn(TurnKind Kind, LlmRequest Request, SceneView Scene, PromptReport Report, bool AsksSummary);

/// <summary>Everything needed to continue a scene later.</summary>
internal sealed class ConversationState
{
    public List<MemoryEvent> Events { get; set; } = [];
    public List<string> Summaries { get; set; } = [];
    public List<string> Digest { get; set; } = [];
    public string Mood { get; set; } = "";
    public string Goal { get; set; } = "";
    public string Relation { get; set; } = "";
    public long Seq { get; set; }

    public string ToJson() => JsonSerializer.Serialize(this, CompanionJson.Pretty);
    public static ConversationState Parse(string json) =>
        JsonSerializer.Deserialize<ConversationState>(json, CompanionJson.Options) ?? throw new InvalidDataException();
}

/// <summary>
/// The mind of one character: memory levels 1–3, turn timing and prompt assembly.
/// Pure logic without game types, so long dialogues can be simulated in tests.
/// </summary>
internal sealed class Conversation
{
    public const int MaxConsecutiveFailures = 3;

    private readonly CharacterCard _card;
    private readonly CompanionSettings _s;
    private readonly MemoryStore? _store;
    private readonly LoreEngine _lore;
    private readonly Random _random;
    private readonly List<MemoryEvent> _events = [];
    private readonly List<string> _summaries = [];
    private readonly List<string> _digest = [];
    private readonly Dictionary<long, long> _freshMemories = new();
    private readonly List<string> _cardWarnings = [];
    private readonly LoreContext _context;
    private readonly string _system;
    private readonly PromptSection[] _systemSections;
    private int _digestAttempts;
    private long _seq;

    private TimeSpan _first;
    private TimeSpan _due;
    private TimeSpan _next;
    private TimeSpan _lastActivity;
    private int _retries;

    public string Character { get; }
    public string User { get; }
    public MemoryScope Scope { get; }
    public TokenEstimator Tokens { get; }
    public string Mood { get; set; } = "";
    public string Goal { get; set; } = "";
    public string Relation { get; set; }
    public bool Pending { get; private set; }
    public int Initiatives { get; private set; }
    public int Failures { get; private set; }
    public string? Paused { get; private set; }
    public PromptReport? LastReport { get; private set; }
    public LlmRequest? LastRequest { get; private set; }

    public IReadOnlyList<MemoryEvent> Events => _events;
    public IReadOnlyList<string> Summaries => _summaries;
    public int DigestSize => _digest.Count;

    public Conversation(CharacterCard card, Persona persona, IEnumerable<Lorebook> books, CompanionSettings settings,
        MemoryStore? store = null, string scenario = "", string species = "", TokenEstimator? tokens = null, Random? random = null,
        TimeSpan now = default)
    {
        _card = card;
        _s = settings;
        _store = settings.LongTermMemory ? store : null;
        _random = random ?? new Random();
        Tokens = tokens ?? new TokenEstimator();
        Character = card.DisplayName;
        User = persona.Name.Length > 0 ? persona.Name : "собеседник";
        Scope = ScopeOf(card, User, scenario);
        Relation = Expand(persona.Relationship);
        _lastActivity = now;
        _context = new LoreContext(card.Job, species, "", card.Name);

        var all = books.ToList();
        if (card.Book != null)
            all.Add(card.Book);
        _lore = new LoreEngine(all, settings.LoreScanDepth, settings.LoreRecursion, Tokens, _random);

        var rules = PromptBuilder.BuildRules(Character, User, settings);
        var body = PromptBuilder.BuildCard(card, Expand, Tokens, settings.CardBudget, _cardWarnings);
        var who = persona.Description.Length == 0 ? "" :
            $"\n\nСОБЕСЕДНИК — {User}: {Tokens.Trim(Expand(persona.Description), Math.Max(150, settings.CardBudget / 4))}";
        var constant = "";
        var used = 0;
        foreach (var e in _lore.Constants(_context))
        {
            var text = Expand(e.Content);
            var cost = Tokens.Count(text);
            if (!e.IgnoreBudget && used + cost > settings.LoreBudget)
                continue;
            used += cost;
            constant += "\n- " + text;
        }

        if (constant.Length > 0)
            constant = "\n\nЧТО ТЫ ЗНАЕШЬ ВСЕГДА" + constant;
        _system = $"{rules}\n\n{body}{who}{constant}";
        _systemSections =
        [
            new("Инструкции", Tokens.Count(rules)),
            new("Карточка", Tokens.Count(body)),
            new("Persona", Tokens.Count(who)),
            new("Lorebook (постоянный)", Tokens.Count(constant)),
        ];
    }

    public static MemoryScope ScopeOf(CharacterCard card, string player, string scenario) =>
        new(card.Name.ToLowerInvariant(), player.ToLowerInvariant(), scenario.ToLowerInvariant());

    private string Expand(string text) => RpText.Expand(text, Character, User, _random);

    // ---- Input -------------------------------------------------------------------------------------------------

    /// <summary>Something another person said or did that this character actually perceived.</summary>
    public void Hear(TimeSpan now, string name, string kind, string text, bool partner = true)
    {
        text = RpText.Flatten(text);
        if (text.Length == 0)
            return;
        Append(partner ? "user" : "other", name, kind, text.Length > 1000 ? text[..1000] : text);
        if (!Pending)
            _first = now;
        Pending = true;
        // Wait for the player to finish, but never longer than three batch windows.
        var batch = TimeSpan.FromSeconds(_s.BatchSeconds);
        _due = Min(now + batch, _first + batch * 3);
        _lastActivity = now;
        Initiatives = 0;
        Failures = 0;
        _retries = 0;
    }

    /// <summary>World event. Most of them are only context and do not deserve a request of their own.</summary>
    public void Notice(TimeSpan now, string text, bool react = false)
    {
        // Repeated facts such as the same door status are noise.
        if (_events.Count > 0 && _events[^1].Kind == "event" && _events[^1].Text == text)
            return;
        Append("world", "", "event", text);
        if (react)
            React(now);
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private void Append(string actor, string name, string kind, string text) =>
        _events.Add(new MemoryEvent(++_seq, actor, name, kind, text));

    // ---- Own actions, recorded only after the game confirmed them ---------------------------------------------

    public void Did(Step step, string label = "")
    {
        if (step.Text != null && step.Type is "say" or "me" or "whisper" or "radio")
            Append("self", Character, step.Type, step.Text!);
        else if (step.Type != "wait")
            Append("self", Character, "do", label.Length > 0 ? $"{step.Type} {label}" : step.Type);
    }

    public void CouldNot(string what) => Append("self", Character, "fail", what);

    /// <summary>Asks for a turn although nobody spoke, for example after a failed action.</summary>
    public void React(TimeSpan now)
    {
        if (!Pending)
            _first = now;
        Pending = true;
        _due = Min(now + TimeSpan.FromSeconds(_s.BatchSeconds), _first + TimeSpan.FromSeconds(_s.BatchSeconds * 3));
        _lastActivity = now;
    }

    /// <summary>The queue was cut short; the character knows what it had no time to say.</summary>
    public void Interrupted(IReadOnlyCollection<Step> rest)
    {
        if (rest.FirstOrDefault(s => s.Type is "say" or "whisper") is { } speech)
            CouldNot($"тебя перебили, осталось несказанным «{(speech.Text!.Length > 80 ? speech.Text[..80] + "…" : speech.Text)}»");
        else if (rest.Any(s => s.Type != "wait"))
            CouldNot("тебя отвлекли, начатое не закончено");
    }

    // ---- Turn timing -------------------------------------------------------------------------------------------

    /// <param name="present">The player is connected and close enough. Without them nothing is ever sent.</param>
    public bool Ready(TimeSpan now, bool present)
    {
        if (!present)
        {
            Pending = false;
            _lastActivity = now;
            return false;
        }

        if (Paused != null || now < _next)
            return false;
        if (Pending)
            return now >= _due;
        return Failures == 0 && now >= NextInitiative();
    }

    private TimeSpan NextInitiative() => _s.Mode switch
    {
        AutonomyMode.Balanced when Initiatives < _s.MaxInitiatives =>
            _lastActivity + TimeSpan.FromSeconds(_s.SilenceSeconds * Math.Pow(2, Math.Min(Initiatives, 10))),
        AutonomyMode.Autonomous when Initiatives < _s.MaxInitiatives * 4 =>
            _lastActivity + TimeSpan.FromSeconds(_s.AutonomousSeconds),
        _ => TimeSpan.MaxValue,
    };

    public void Resume()
    {
        Paused = null;
        Failures = 0;
        _next = TimeSpan.Zero;
    }

    public void Pause(string reason) => Paused = reason;

    // ---- Requests ----------------------------------------------------------------------------------------------

    public Turn Begin(TimeSpan now, SceneView scene)
    {
        var kind = Pending ? TurnKind.Reply : TurnKind.Initiative;
        Pending = false;
        _next = now + TimeSpan.FromSeconds(_s.MinRequestInterval);
        var silence = now - _lastActivity;
        _lastActivity = now;
        if (kind == TurnKind.Initiative)
            Initiatives++;

        var report = new PromptReport();
        report.Sections.AddRange(_systemSections);
        report.Warnings.AddRange(_cardWarnings);
        var fixedCost = _systemSections.Sum(x => x.Tokens);
        var left = Math.Max(600, _s.ContextBudget - fixedCost);
        Compact(Math.Min(_s.HistoryBudget, left * 6 / 10));

        // Per-turn tail, never part of the cached prefix.
        var recent = _events.TakeLast(Math.Max(_s.LoreScanDepth, 12)).Select(e => e.Text).ToList();
        var lore = _lore.Activate(recent, (int) Math.Min(int.MaxValue, _seq), _context with { Location = scene.Location },
            Math.Min(_s.LoreBudget, left / 4), _s.LoreRecursion);
        var loreText = lore.Count == 0 ? "" : "[Ты знаешь]\n" + string.Join('\n', lore.Select(l => "- " + Expand(l.Text)));
        report.Lore.AddRange(lore.Select(l => $"{(l.Entry.Title.Length > 0 ? l.Entry.Title : l.Entry.Keys.FirstOrDefault() ?? "?")} ← {l.Reason}"));

        var summary = _summaries.Count == 0 ? "" : "[Раньше]\n" + string.Join('\n', _summaries);
        var memoryText = RecallText(Math.Min(_s.MemoryBudget, left / 4) - Tokens.Count(summary));
        var sceneText = PromptBuilder.Scene(scene, Mood, Goal, Relation, User);
        var task = kind == TurnKind.Initiative
            ? $"[Задача] {User} молчит уже {Math.Max(1, (int) silence.TotalMinutes)} мин. Если персонажу есть чем заняться или что сказать, сделай это по-своему. Если нет — пустой actions."
            : "";
        var digestText = "";
        if (_digest.Count > 0)
        {
            digestText = "[Задача] Добавь поле summary: сжато, до 80 слов, факты, обещания и перемены в отношениях из этих ушедших событий:\n" +
                Tokens.Trim(string.Join('\n', _digest), 900);
        }

        var history = PromptBuilder.History(_events);
        var tail = string.Join('\n', new[] { memoryText, loreText, sceneText, digestText, task }.Where(t => t.Length > 0));
        var messages = new List<LlmMessage> { new("system", _system) };
        // Kept as the first user message: it changes only when old events are compacted.
        messages.Add(new LlmMessage("user", summary.Length > 0 ? summary : "[Начало сцены]"));
        messages.AddRange(history);
        messages.Add(new LlmMessage("user", tail));

        report.Sections.Add(new("Резюме", Tokens.Count(summary)));
        report.Sections.Add(new("Диалог", history.Sum(m => Tokens.Count(m.Content) + 4)));
        report.Sections.Add(new("Воспоминания", Tokens.Count(memoryText)));
        report.Sections.Add(new("Lorebook", Tokens.Count(loreText)));
        report.Sections.Add(new("Окружение", Tokens.Count(sceneText) + Tokens.Count(task)));
        if (digestText.Length > 0)
            report.Sections.Add(new("Сжатие старых событий", Tokens.Count(digestText)));
        if (report.Total > _s.ContextBudget)
            report.Warnings.Add($"Запрос ({report.Total}) больше бюджета ({_s.ContextBudget}): карточка и инструкции занимают слишком много.");

        var request = new LlmRequest(PromptBuilder.Merge(messages), _s.Temperature,
            _s.MaxOutputTokens + (digestText.Length > 0 ? 250 : 0));
        LastReport = report;
        LastRequest = request;
        return new Turn(kind, request, scene, report, digestText.Length > 0);
    }

    private string RecallText(int budget)
    {
        if (_store == null || budget <= 20)
            return "";
        var query = string.Join(' ', _events.TakeLast(4).Select(e => e.Name + " " + e.Text)) + " " + Goal;
        var oldest = _events.Count > 0 ? _events[0].Seq : 0;
        // A memory created from lines that are still visible would only repeat them.
        var found = _store.Recall(Scope, query, _s.RecallCount,
            m => _freshMemories.TryGetValue(m.Id, out var seq) && seq >= oldest);
        var lines = new List<string>();
        var used = 6;
        foreach (var m in found)
        {
            var cost = Tokens.Count(m.Text) + 2;
            if (used + cost > budget)
                continue;
            used += cost;
            lines.Add("- " + m.Text);
        }

        return lines.Count == 0 ? "" : "[Ты помнишь]\n" + string.Join('\n', lines);
    }

    /// <summary>Drops old events in one large step, so the cached prefix survives many turns in between.</summary>
    private void Compact(int budget)
    {
        int Size() => PromptBuilder.History(_events).Sum(m => Tokens.Count(m.Content) + 4);
        var size = Size();
        if (Messages() <= _s.MaxEvents && size <= budget)
            return;
        var target = budget * 6 / 10;
        while (_events.Count > 4 && (Messages() > _s.KeepEvents || size > target))
        {
            var e = _events[0];
            _events.RemoveAt(0);
            _digest.Add(e.Line);
            size = Size();
        }
    }

    /// <summary>One turn of the character counts as one message, however many gestures it has.</summary>
    private int Messages() => _events.Where((e, i) => !e.IsSelf || i == 0 || !_events[i - 1].IsSelf).Count();

    /// <summary>Applies the answer to memory and returns what to perform. Throws <see cref="LlmException"/> if unusable.</summary>
    public ParsedReply Accept(Turn turn, LlmResult result)
    {
        ParsedReply reply;
        try
        {
            reply = ReplyParser.Parse(result.Content, Character, result.FinishReason == "length");
        }
        catch (InvalidDataException e)
        {
            // Usage was already counted by the caller.
            throw new LlmException(LlmError.BadReply, e.Message);
        }

        if (result.Usage.Reported)
            Tokens.Calibrate(turn.Report.Total, result.Usage.Input);
        Failures = 0;
        _retries = 0;
        Mood = reply.Mood ?? Mood;
        Goal = reply.Goal ?? Goal;
        Relation = reply.Relation ?? Relation;
        foreach (var text in reply.Remember)
        {
            if (_store?.Add(Scope, text) is { } m)
                _freshMemories[m.Id] = _seq;
        }

        if (turn.AsksSummary)
            FinishDigest(reply.Summary);
        RemoveRepeats(reply);
        return reply;
    }

    private void FinishDigest(string? summary)
    {
        if (summary == null)
        {
            if (++_digestAttempts < 2)
                return;
            // The model ignored the task twice. A crude local digest is better than paying again.
            summary = Tokens.Trim(string.Join(" ", _digest.Where(l => !l.StartsWith('(')).TakeLast(8)
                .Select(l => l.Length > 90 ? l[..90] + "…" : l)), 160);
        }

        _digest.Clear();
        _digestAttempts = 0;
        if (summary.Length > 0)
            _summaries.Add(summary);
        // Old summaries are never rewritten by the model: they move to long-term memory, or shrink locally.
        while (_summaries.Count > 1 && _summaries.Sum(Tokens.Count) > _s.MemoryBudget * 6 / 10)
        {
            _store?.Add(Scope, _summaries[0], "scene");
            _summaries.RemoveAt(0);
        }

        if (_summaries.Count == 1)
            _summaries[0] = Tokens.Trim(_summaries[0], Math.Max(80, _s.MemoryBudget * 6 / 10));
    }

    private void RemoveRepeats(ParsedReply reply)
    {
        static string Key(string? t) => string.Join(' ', RussianText.Words(t ?? ""));
        var recent = _events.Where(e => e.IsSelf && e.Kind is "say" or "me" or "whisper").TakeLast(10).Select(e => Key(e.Text)).ToHashSet();
        var removed = reply.Steps.RemoveAll(s => s.Type is "say" or "me" or "whisper" && Key(s.Text) is var k &&
            // Short answers such as «Да» may repeat, long identical lines may not.
            k.Count(c => c == ' ') >= 2 && !recent.Add(k));
        if (removed > 0)
            reply.Notes.Add($"Убраны дословные повторы: {removed}.");
    }

    /// <summary>Decides what happens after a failed request. Returns true when it will be retried by itself.</summary>
    public bool Fail(TimeSpan now, Turn turn, LlmException error)
    {
        if (error.Fatal)
        {
            Paused = error.Message;
            Pending |= turn.Kind == TurnKind.Reply;
            return false;
        }

        if (error.Kind is LlmError.Empty or LlmError.BadReply && _retries < _s.Retries)
        {
            _retries++;
            _next = now + TimeSpan.FromSeconds(1);
            RequeueIfReply();
            return true;
        }

        _retries = 0;
        Failures++;
        _next = now + TimeSpan.FromSeconds(Math.Min(120, 10 * Math.Pow(2, Failures - 1)));
        // An answer rejected by a content filter will be rejected again.
        if (Failures >= MaxConsecutiveFailures || error.Kind == LlmError.Filtered)
            return false;
        return RequeueIfReply();

        bool RequeueIfReply()
        {
            if (turn.Kind != TurnKind.Reply)
                return false;
            Pending = true;
            if (_due < now)
                _due = now;
            return true;
        }
    }

    // ---- Persistence -------------------------------------------------------------------------------------------

    public ConversationState Export() => new()
    {
        Events = _events.ToList(),
        Summaries = _summaries.ToList(),
        Digest = _digest.ToList(),
        Mood = Mood,
        Goal = Goal,
        Relation = Relation,
        Seq = _seq,
    };

    public void Import(ConversationState state)
    {
        _events.Clear();
        _events.AddRange(state.Events.Where(e => e is { Text: not null, Kind: not null, Actor: not null }).TakeLast(400));
        _summaries.Clear();
        _summaries.AddRange(state.Summaries);
        _digest.Clear();
        _digest.AddRange(state.Digest);
        Mood = state.Mood;
        Goal = state.Goal;
        Relation = state.Relation;
        _seq = Math.Max(state.Seq, _events.Count > 0 ? _events.Max(e => e.Seq) : 0);
    }

    public void ReplaceSummaries(IEnumerable<string> summaries)
    {
        _summaries.Clear();
        _summaries.AddRange(summaries.Select(RpText.Flatten).Where(s => s.Length > 0));
    }

    /// <summary>First message of the card, played locally without a request.</summary>
    public List<Step> Greeting(int index = -1)
    {
        var all = new[] { _card.FirstMessage }.Concat(_card.AlternateGreetings).Where(g => g.Length > 0).ToList();
        if (all.Count == 0)
            return [];
        var text = Expand(all[index >= 0 && index < all.Count ? index : _random.Next(all.Count)]);
        var steps = text.Split("\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .SelectMany(line => RpText.Split(line)).ToList();
        return steps.Select(s => s.Type == "me" ? s with { Text = RpText.CleanEmote(s.Text!, Character) } : s)
            .Where(s => s.Text!.Length > 0).Take(10).ToList();
    }
}
