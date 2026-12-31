// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Content.Server.Roleplay;

internal enum LoreLogic : byte
{
    AndAny = 0,
    NotAll = 1,
    NotAny = 2,
    AndAll = 3,
}

internal sealed class LoreEntry
{
    public int Id { get; set; }
    public string Title { get; set; } = "";
    public string Category { get; set; } = "world";
    public List<string> Keys { get; set; } = [];
    public List<string> SecondaryKeys { get; set; } = [];
    public List<string> Synonyms { get; set; } = [];
    public LoreLogic Logic { get; set; }
    public bool Selective { get; set; }
    public string Content { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool Constant { get; set; }
    public int Order { get; set; } = 100;
    public int Probability { get; set; } = 100;
    public int? ScanDepth { get; set; }
    public bool CaseSensitive { get; set; }
    public bool? WholeWords { get; set; }
    public bool UseRegex { get; set; }
    public int Sticky { get; set; }
    public int Cooldown { get; set; }
    public int Delay { get; set; }
    public string Group { get; set; } = "";
    public bool GroupOverride { get; set; }
    public int GroupWeight { get; set; } = 100;
    public bool ExcludeRecursion { get; set; }
    public bool PreventRecursion { get; set; }
    public bool DelayUntilRecursion { get; set; }
    public bool IgnoreBudget { get; set; }

    // Local conditions. Empty means "always".
    public List<string> Jobs { get; set; } = [];
    public List<string> Species { get; set; } = [];
    public List<string> Locations { get; set; } = [];
    public List<string> Characters { get; set; } = [];
}

internal sealed class Lorebook
{
    public const int MaxEntries = 4000;

    /// <summary>The nine categories from the design, with stable ids used in files.</summary>
    public static readonly (string Id, string Title)[] Categories =
    [
        ("world", "Вселенная SS14"),
        ("station", "Устройство станции"),
        ("species", "Расы"),
        ("job", "Профессии"),
        ("corporation", "Корпорации и организации"),
        ("personal", "Личные знания персонажа"),
        ("relations", "Отношения"),
        ("scenario", "События сценария"),
        ("server", "Особенности этого мира"),
    ];

    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public int? ScanDepth { get; set; }
    public bool? Recursive { get; set; }
    public List<LoreEntry> Entries { get; set; } = [];

    /// <summary>Reads SillyTavern World Info, V2/V3 character_book and the standalone lorebook_v3 wrapper.</summary>
    public static Lorebook Parse(string json, string fallbackName = "Lorebook")
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        }
        catch (JsonException e)
        {
            throw new InvalidDataException("Lorebook: повреждённый JSON.", e);
        }

        if (root is not JsonObject obj)
            throw new InvalidDataException("Lorebook: ожидается объект JSON.");
        if (Str(obj, "spec") == "lorebook_v3" && obj["data"] is JsonObject inner)
            obj = inner;
        var book = FromNode(obj, fallbackName);
        if (book.Entries.Count == 0 && obj["entries"] is null)
            throw new InvalidDataException("Lorebook: нет раздела entries.");
        return book;
    }

    public static Lorebook FromNode(JsonObject obj, string fallbackName)
    {
        var book = new Lorebook
        {
            Name = Str(obj, "name") is { Length: > 0 } name ? name : fallbackName,
            Description = Str(obj, "description") ?? "",
            ScanDepth = Int(obj, "scan_depth"),
            Recursive = Bool(obj, "recursive_scanning"),
        };
        IEnumerable<JsonNode?> list = obj["entries"] switch
        {
            JsonArray a => a,
            JsonObject o => o.Select(p => p.Value),
            _ => [],
        };
        foreach (var node in list)
        {
            if (node is not JsonObject e)
                continue;
            if (book.Entries.Count >= MaxEntries)
                throw new InvalidDataException($"Lorebook: больше {MaxEntries} записей.");
            var entry = ReadEntry(e);
            entry.Id = book.Entries.Count;
            if (entry.Content.Length > 0)
                book.Entries.Add(entry);
        }

        return book;
    }

    private static LoreEntry ReadEntry(JsonObject e)
    {
        var ext = e["extensions"] as JsonObject ?? new JsonObject();
        var wega = e["wega"] as JsonObject ?? ext["wega"] as JsonObject ?? new JsonObject();
        var useProbability = Bool(e, "useProbability") ?? Bool(ext, "useProbability") ?? true;
        var entry = new LoreEntry
        {
            Title = Str(e, "comment") is { Length: > 0 } c ? c : Str(e, "name") ?? "",
            Keys = List(e["key"] ?? e["keys"]),
            SecondaryKeys = List(e["keysecondary"] ?? e["secondary_keys"]),
            Content = Str(e, "content") ?? "",
            Enabled = !(Bool(e, "disable") ?? !(Bool(e, "enabled") ?? true)),
            Constant = Bool(e, "constant") ?? false,
            Order = Int(e, "order") ?? Int(e, "insertion_order") ?? 100,
            Probability = useProbability ? Math.Clamp(Int(e, "probability") ?? Int(ext, "probability") ?? 100, 0, 100) : 100,
            Logic = (LoreLogic) Math.Clamp(Int(e, "selectiveLogic") ?? Int(ext, "selectiveLogic") ?? 0, 0, 3),
            ScanDepth = Int(e, "scanDepth") ?? Int(ext, "scan_depth"),
            CaseSensitive = Bool(e, "caseSensitive") ?? Bool(e, "case_sensitive") ?? Bool(ext, "case_sensitive") ?? false,
            WholeWords = Bool(e, "matchWholeWords") ?? Bool(ext, "match_whole_words"),
            UseRegex = Bool(e, "use_regex") ?? false,
            Sticky = Int(e, "sticky") ?? Int(ext, "sticky") ?? 0,
            Cooldown = Int(e, "cooldown") ?? Int(ext, "cooldown") ?? 0,
            Delay = Int(e, "delay") ?? Int(ext, "delay") ?? 0,
            Group = Str(e, "group") ?? Str(ext, "group") ?? "",
            GroupOverride = Bool(e, "groupOverride") ?? Bool(ext, "group_override") ?? false,
            GroupWeight = Math.Max(1, Int(e, "groupWeight") ?? Int(ext, "group_weight") ?? 100),
            ExcludeRecursion = Bool(e, "excludeRecursion") ?? Bool(ext, "exclude_recursion") ?? false,
            PreventRecursion = Bool(e, "preventRecursion") ?? Bool(ext, "prevent_recursion") ?? false,
            DelayUntilRecursion = Truthy(e["delayUntilRecursion"] ?? ext["delay_until_recursion"]),
            IgnoreBudget = Bool(e, "ignoreBudget") ?? Bool(ext, "ignore_budget") ?? false,
            Category = Str(wega, "category") is { } cat && Categories.Any(x => x.Id == cat) ? cat : "world",
            Synonyms = List(wega["synonyms"]),
            Jobs = List(wega["jobs"]),
            Species = List(wega["species"]),
            Locations = List(wega["locations"]),
            Characters = List(wega["characters"]),
        };
        entry.Selective = (Bool(e, "selective") ?? true) && entry.SecondaryKeys.Count > 0;
        ReadDecorators(entry);
        return entry;
    }

    /// <summary>Character Card V3 keeps per-entry options as @@lines at the top of the text.</summary>
    private static void ReadDecorators(LoreEntry entry)
    {
        if (!entry.Content.Contains("@@"))
        {
            entry.Content = entry.Content.Trim();
            return;
        }

        var text = new List<string>();
        foreach (var line in entry.Content.Replace("\r\n", "\n").Split('\n'))
        {
            if (!line.StartsWith("@@", StringComparison.Ordinal))
            {
                text.Add(line);
                continue;
            }

            var parts = line.TrimStart('@').Split(' ', 2, StringSplitOptions.TrimEntries);
            var arg = parts.Length > 1 ? parts[1] : "";
            _ = int.TryParse(arg, out var n);
            switch (parts[0])
            {
                case "scan_depth": entry.ScanDepth = n; break;
                case "activate_only_after": entry.Delay = n; break;
                case "additional_keys": entry.Synonyms.AddRange(Split(arg)); break;
                case "exclude_keys":
                    entry.SecondaryKeys = Split(arg);
                    entry.Selective = true;
                    entry.Logic = LoreLogic.NotAny;
                    break;
                case "activate": entry.Constant = true; break;
                case "dont_activate": entry.Enabled = false; break;
                case "keep_activate_after_match": entry.Sticky = int.MaxValue; break;
            }
        }

        entry.Content = string.Join('\n', text).Trim();
    }

    /// <summary>SillyTavern can open the result. Local extras are kept under "wega".</summary>
    public string ToJson()
    {
        var entries = new JsonObject();
        for (var i = 0; i < Entries.Count; i++)
        {
            var e = Entries[i];
            entries[i.ToString()] = new JsonObject
            {
                ["uid"] = i,
                ["key"] = Array(e.Keys),
                ["keysecondary"] = Array(e.SecondaryKeys),
                ["comment"] = e.Title,
                ["content"] = e.Content,
                ["constant"] = e.Constant,
                ["selective"] = e.Selective,
                ["selectiveLogic"] = (int) e.Logic,
                ["order"] = e.Order,
                ["position"] = 0,
                ["disable"] = !e.Enabled,
                ["probability"] = e.Probability,
                ["useProbability"] = true,
                ["scanDepth"] = e.ScanDepth,
                ["caseSensitive"] = e.CaseSensitive,
                ["matchWholeWords"] = e.WholeWords,
                ["use_regex"] = e.UseRegex,
                ["sticky"] = e.Sticky,
                ["cooldown"] = e.Cooldown,
                ["delay"] = e.Delay,
                ["group"] = e.Group,
                ["groupOverride"] = e.GroupOverride,
                ["groupWeight"] = e.GroupWeight,
                ["excludeRecursion"] = e.ExcludeRecursion,
                ["preventRecursion"] = e.PreventRecursion,
                ["delayUntilRecursion"] = e.DelayUntilRecursion,
                ["ignoreBudget"] = e.IgnoreBudget,
                ["wega"] = new JsonObject
                {
                    ["category"] = e.Category,
                    ["synonyms"] = Array(e.Synonyms),
                    ["jobs"] = Array(e.Jobs),
                    ["species"] = Array(e.Species),
                    ["locations"] = Array(e.Locations),
                    ["characters"] = Array(e.Characters),
                },
            };
        }

        return new JsonObject
        {
            ["name"] = Name,
            ["description"] = Description,
            ["scan_depth"] = ScanDepth,
            ["recursive_scanning"] = Recursive,
            ["entries"] = entries,
        }.ToJsonString(CompanionJson.Pretty);
    }

    internal static JsonArray Array(IEnumerable<string> list) => new(list.Select(s => (JsonNode?) JsonValue.Create(s)).ToArray());
    internal static List<string> Split(string text) =>
        text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    internal static List<string> List(JsonNode? node) => node switch
    {
        JsonArray a => a.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s.Trim() : "").Where(s => s.Length > 0).ToList(),
        JsonValue v when v.TryGetValue<string>(out var s) => Split(s),
        _ => [],
    };

    internal static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    internal static bool? Bool(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    internal static int? Int(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<double>(out var n) && double.IsFinite(n) ? (int) Math.Clamp(n, int.MinValue, int.MaxValue) : null;

    private static bool Truthy(JsonNode? node) =>
        node is JsonValue v && (v.TryGetValue<bool>(out var b) && b || v.TryGetValue<double>(out var n) && n > 0);
}

/// <summary>What the activation conditions can look at.</summary>
internal sealed record LoreContext(string Job = "", string Species = "", string Location = "", string Character = "");

internal sealed record ActiveLore(LoreEntry Entry, string Text, int Tokens, string Reason);

/// <summary>Local keyword activation. Keeps sticky and cooldown timers for one conversation.</summary>
internal sealed class LoreEngine
{
    private sealed class Source(LoreEntry entry, int scanDepth, bool recursive)
    {
        public readonly LoreEntry Entry = entry;
        public readonly int ScanDepth = scanDepth;
        public readonly bool Recursive = recursive;
        public readonly List<Matcher> Primary = entry.Keys.Concat(entry.Synonyms).Select(k => new Matcher(k, entry)).ToList();
        public readonly List<Matcher> Secondary = entry.SecondaryKeys.Select(k => new Matcher(k, entry)).ToList();
        public int StickyUntil = -1;
        public int CooldownUntil = -1;
    }

    private readonly List<Source> _sources = [];
    private readonly Random _random;
    private readonly TokenEstimator _tokens;

    public int Count => _sources.Count;

    public LoreEngine(IEnumerable<Lorebook> books, int scanDepth, int recursion, TokenEstimator tokens, Random random)
    {
        _random = random;
        _tokens = tokens;
        foreach (var book in books)
        foreach (var entry in book.Entries.Where(e => e.Enabled))
        {
            _sources.Add(new Source(entry, entry.ScanDepth ?? book.ScanDepth ?? scanDepth,
                recursion > 0 && book.Recursive != false));
        }
    }

    /// <summary>Always-on entries belong to the cached prefix, not to the per-turn block.</summary>
    public IEnumerable<LoreEntry> Constants(LoreContext context) =>
        _sources.Where(s => s.Entry.Constant && Allowed(s.Entry, context)).Select(s => s.Entry)
            .OrderByDescending(e => e.Order);

    /// <param name="messages">Newest last.</param>
    /// <param name="messageCount">Total number of messages so far, used by timers.</param>
    public List<ActiveLore> Activate(IReadOnlyList<string> messages, int messageCount, LoreContext context,
        int budget, int recursion)
    {
        var active = new Dictionary<Source, string>();
        var failed = new HashSet<Source>();
        var haystacks = new Dictionary<int, Haystack>();

        Haystack Recent(int depth)
        {
            if (!haystacks.TryGetValue(depth, out var h))
                haystacks[depth] = h = new Haystack(string.Join('\n', messages.Skip(Math.Max(0, messages.Count - depth))));
            return h;
        }

        foreach (var s in _sources)
        {
            var e = s.Entry;
            if (e.Constant || !Allowed(e, context))
                continue;
            if (messageCount < s.StickyUntil)
            {
                active[s] = "удержание";
                continue;
            }

            if (messageCount < s.CooldownUntil || messageCount < e.Delay || e.DelayUntilRecursion)
                continue;
            if (Matches(s, Recent(s.ScanDepth), out var key))
                TryAdd(s, key);
        }

        for (var pass = 0; pass < recursion; pass++)
        {
            var text = string.Join('\n', active.Keys.Where(s => s.Recursive && !s.Entry.PreventRecursion).Select(s => s.Entry.Content));
            if (text.Length == 0)
                break;
            var hay = new Haystack(text);
            var before = active.Count;
            foreach (var s in _sources)
            {
                if (s.Entry.Constant || !s.Recursive || s.Entry.ExcludeRecursion || active.ContainsKey(s) ||
                    failed.Contains(s) || !Allowed(s.Entry, context) || messageCount < s.CooldownUntil ||
                    messageCount < s.Entry.Delay)
                    continue;
                if (Matches(s, hay, out var key))
                    TryAdd(s, key + " (из другой записи)");
            }

            if (active.Count == before)
                break;
        }

        ResolveGroups(active, messageCount);

        var result = new List<ActiveLore>();
        var used = 0;
        foreach (var (s, reason) in active.OrderByDescending(p => p.Value == "удержание" ? 0 : 1).ThenByDescending(p => p.Key.Entry.Order))
        {
            var cost = _tokens.Count(s.Entry.Content) + 2;
            if (!s.Entry.IgnoreBudget && used + cost > budget)
                continue;
            used += cost;
            result.Add(new ActiveLore(s.Entry, s.Entry.Content, cost, reason));
            if (messageCount < s.StickyUntil)
                continue;
            var e = s.Entry;
            s.StickyUntil = e.Sticky > 0 ? (int) Math.Min(int.MaxValue, (long) messageCount + e.Sticky) : -1;
            s.CooldownUntil = e.Cooldown > 0
                ? (int) Math.Min(int.MaxValue, (long) messageCount + Math.Max(0, e.Sticky) + e.Cooldown)
                : -1;
        }

        return result;

        void TryAdd(Source s, string key)
        {
            if (s.Entry.Probability < 100 && _random.Next(100) >= s.Entry.Probability)
                failed.Add(s);
            else
                active[s] = key;
        }
    }

    private void ResolveGroups(Dictionary<Source, string> active, int messageCount)
    {
        var groups = active.Keys.SelectMany(s => Lorebook.Split(s.Entry.Group).Select(g => (g, s)))
            .GroupBy(p => p.g, p => p.s, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var group in groups)
        {
            var members = group.Where(active.ContainsKey).ToList();
            if (members.Count < 2)
                continue;
            var winner = members.FirstOrDefault(s => messageCount < s.StickyUntil)
                ?? members.Where(s => s.Entry.GroupOverride).MaxBy(s => s.Entry.Order);
            if (winner == null)
            {
                var roll = _random.Next(members.Sum(s => s.Entry.GroupWeight));
                winner = members[^1];
                foreach (var s in members)
                {
                    roll -= s.Entry.GroupWeight;
                    if (roll >= 0)
                        continue;
                    winner = s;
                    break;
                }
            }

            foreach (var s in members.Where(s => s != winner))
                active.Remove(s);
        }
    }

    private static bool Allowed(LoreEntry e, LoreContext c) =>
        Any(e.Jobs, c.Job) && Any(e.Species, c.Species) && Any(e.Locations, c.Location) && Any(e.Characters, c.Character);

    private static bool Any(List<string> wanted, string actual) =>
        wanted.Count == 0 || wanted.Any(w => actual.Contains(w, StringComparison.OrdinalIgnoreCase));

    private static bool Matches(Source s, Haystack text, out string key)
    {
        key = "";
        var hit = s.Primary.FirstOrDefault(m => m.In(text));
        if (hit == null)
            return false;
        key = hit.Key;
        if (!s.Entry.Selective)
            return true;
        return s.Entry.Logic switch
        {
            LoreLogic.AndAll => s.Secondary.All(m => m.In(text)),
            LoreLogic.NotAny => !s.Secondary.Any(m => m.In(text)),
            LoreLogic.NotAll => !s.Secondary.All(m => m.In(text)),
            _ => s.Secondary.Any(m => m.In(text)),
        };
    }

    private sealed class Haystack
    {
        public readonly string Text;
        public readonly List<string> Words;
        public readonly List<string> Stems;

        public Haystack(string text)
        {
            Text = text;
            Words = RussianText.Words(text);
            Stems = Words.ConvertAll(RussianText.Stem);
        }
    }

    private sealed class Matcher
    {
        public readonly string Key;
        private readonly Regex? _regex;
        private readonly bool _broken;
        private readonly bool _caseSensitive;
        private readonly bool _substring;
        private readonly bool _prefix;
        private readonly List<string> _words;
        private readonly List<string> _stems;

        public Matcher(string key, LoreEntry entry)
        {
            Key = key;
            _caseSensitive = entry.CaseSensitive;
            _prefix = key.EndsWith('*');
            _words = RussianText.Words(key);
            _stems = _words.ConvertAll(RussianText.Stem);
            // SillyTavern matches substrings unless told otherwise. Short keys would fire everywhere, so they need whole words.
            _substring = entry.WholeWords == false && key.Length >= 4 || _words.Count == 0;
            var close = key.LastIndexOf('/');
            var pattern = entry.UseRegex ? key : key.Length > 2 && key[0] == '/' && close > 0 ? key[1..close] : null;
            if (pattern == null)
                return;
            var options = RegexOptions.CultureInvariant;
            var flags = entry.UseRegex ? entry.CaseSensitive ? "" : "i" : key[(close + 1)..];
            if (flags.Contains('i')) options |= RegexOptions.IgnoreCase;
            if (flags.Contains('m')) options |= RegexOptions.Multiline;
            if (flags.Contains('s')) options |= RegexOptions.Singleline;
            try
            {
                // Imported patterns run on the game thread, so they get a hard time limit.
                _regex = new Regex(pattern, options, TimeSpan.FromMilliseconds(20));
            }
            catch (ArgumentException)
            {
                _broken = true;
            }
        }

        public bool In(Haystack h)
        {
            if (_broken)
                return false;
            if (_regex != null)
            {
                try
                {
                    return _regex.IsMatch(h.Text);
                }
                catch (RegexMatchTimeoutException)
                {
                    return false;
                }
            }

            if (_caseSensitive)
                return h.Text.Contains(Key, StringComparison.Ordinal);
            if (_substring && h.Text.Contains(Key, StringComparison.OrdinalIgnoreCase))
                return true;
            if (_words.Count == 0)
                return false;
            for (var i = 0; i + _words.Count <= h.Words.Count; i++)
            {
                var ok = true;
                for (var j = 0; j < _words.Count && ok; j++)
                {
                    var last = j == _words.Count - 1;
                    ok = RussianText.SameWord(h.Words[i + j], _words[j], h.Stems[i + j], _stems[j]) ||
                         last && _prefix && h.Words[i + j].StartsWith(_words[j], StringComparison.Ordinal);
                }

                if (ok)
                    return true;
            }

            return false;
        }
    }
}
