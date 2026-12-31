// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace Content.Server.Roleplay;

/// <summary>Whose memories these are. Another character, player or scenario never sees them.</summary>
internal sealed record MemoryScope(string Character, string Player, string Scenario);

internal sealed class MemoryRecord
{
    public long Id { get; init; }
    public string Kind { get; set; } = "fact";
    public string Text { get; set; } = "";
    public int Importance { get; set; } = 2;
    public bool Pinned { get; set; }
    public DateTime Created { get; init; }
    public DateTime LastUsed { get; set; }
    public HashSet<string> Terms { get; set; } = [];
}

/// <summary>Level 4: long-term memory in a local SQLite file. Search is done locally by word stems.</summary>
internal sealed class MemoryStore : IDisposable
{
    public const int MaxPerScope = 1500;
    public const int MaxText = 600;

    public static readonly (string Id, string Title, int Importance)[] Kinds =
    [
        ("fact", "Событие", 2),
        ("promise", "Обещание", 4),
        ("preference", "Предпочтение", 3),
        ("acquaintance", "Знакомство", 3),
        ("relation", "Отношения", 4),
        ("scene", "Прошлая сцена", 2),
    ];

    private readonly SqliteConnection _db;
    private readonly Dictionary<MemoryScope, List<MemoryRecord>> _cache = new();

    public MemoryStore(string path)
    {
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _db.Open();
        Run("PRAGMA journal_mode=WAL");
        Run("PRAGMA synchronous=NORMAL");
        Run("""
            CREATE TABLE IF NOT EXISTS memories(
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                character TEXT NOT NULL, player TEXT NOT NULL, scenario TEXT NOT NULL,
                kind TEXT NOT NULL, text TEXT NOT NULL, importance INTEGER NOT NULL,
                pinned INTEGER NOT NULL DEFAULT 0, created TEXT NOT NULL, last_used TEXT NOT NULL)
            """);
        Run("CREATE INDEX IF NOT EXISTS memories_scope ON memories(character, player, scenario)");
    }

    public void Dispose() => _db.Dispose();

    private int Run(string sql, params (string, object)[] args)
    {
        using var cmd = Command(sql, args);
        return cmd.ExecuteNonQuery();
    }

    private SqliteCommand Command(string sql, (string, object)[] args)
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args)
            cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }

    private static string Stamp(DateTime t) => t.ToString("O", CultureInfo.InvariantCulture);
    private static DateTime Time(string t) => DateTime.Parse(t, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    public IReadOnlyList<MemoryRecord> List(MemoryScope scope)
    {
        if (_cache.TryGetValue(scope, out var list))
            return list;
        list = [];
        using var cmd = Command("SELECT id,kind,text,importance,pinned,created,last_used FROM memories " +
            "WHERE character=$c AND player=$p AND scenario=$s ORDER BY id",
            [("$c", scope.Character), ("$p", scope.Player), ("$s", scope.Scenario)]);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var text = reader.GetString(2);
            list.Add(new MemoryRecord
            {
                Id = reader.GetInt64(0),
                Kind = reader.GetString(1),
                Text = text,
                Importance = reader.GetInt32(3),
                Pinned = reader.GetInt32(4) != 0,
                Created = Time(reader.GetString(5)),
                LastUsed = Time(reader.GetString(6)),
                Terms = RussianText.Terms(text),
            });
        }

        return _cache[scope] = list;
    }

    /// <summary>Stores a memory, or refreshes a nearly identical one instead of duplicating it.</summary>
    public MemoryRecord? Add(MemoryScope scope, string text, string? kind = null, DateTime? at = null)
    {
        text = RpText.Flatten(text);
        if (text.Length == 0)
            return null;
        if (text.Length > MaxText)
            text = text[..MaxText];
        var now = at ?? DateTime.UtcNow;
        kind ??= Classify(text);
        var info = Kinds.FirstOrDefault(k => k.Id == kind);
        if (info.Id == null)
            info = Kinds[0];
        var list = (List<MemoryRecord>) List(scope);
        var terms = RussianText.Terms(text);
        var twin = list.FirstOrDefault(m => m.Kind == info.Id && Similar(m, text, terms));
        if (twin != null)
        {
            twin.LastUsed = now;
            Run("UPDATE memories SET last_used=$t WHERE id=$id", ("$t", Stamp(now)), ("$id", twin.Id));
            return twin;
        }

        using var cmd = Command("INSERT INTO memories(character,player,scenario,kind,text,importance,created,last_used) " +
            "VALUES($c,$p,$s,$k,$x,$i,$t,$t) RETURNING id",
            [("$c", scope.Character), ("$p", scope.Player), ("$s", scope.Scenario), ("$k", info.Id), ("$x", text),
                ("$i", info.Importance), ("$t", Stamp(now))]);
        var record = new MemoryRecord
        {
            Id = (long) cmd.ExecuteScalar()!,
            Kind = info.Id,
            Text = text,
            Importance = info.Importance,
            Created = now,
            LastUsed = now,
            Terms = terms,
        };
        list.Add(record);
        if (list.Count > MaxPerScope && list.Where(m => !m.Pinned).MinBy(m => (m.Importance, m.LastUsed)) is { } weakest)
            Delete(scope, weakest.Id);
        return record;
    }

    /// <summary>Same words are not enough: «не любит чай» must not be swallowed by «любит чай».</summary>
    private static bool Similar(MemoryRecord m, string text, HashSet<string> terms)
    {
        if (string.Equals(m.Text, text, StringComparison.OrdinalIgnoreCase))
            return true;
        if (terms.Count < 3 || m.Terms.Count < 3)
            return false;
        static bool Negative(string t) => RussianText.Words(t).Any(w => w is "не" or "нет" or "никогда" or "больше");
        var common = terms.Count(m.Terms.Contains);
        return common >= 0.85 * (terms.Count + m.Terms.Count - common) && Negative(m.Text) == Negative(text);
    }

    public static string Classify(string text)
    {
        var words = RussianText.Words(text);
        bool Has(params string[] roots) => words.Any(s => roots.Any(r => s.StartsWith(r, StringComparison.Ordinal)));
        if (Has("обеща", "обещ", "покля", "договор", "должен", "должн"))
            return "promise";
        if (Has("довер", "влюб", "ссор", "помир", "обид", "друж", "ненавид", "ревн", "отношен"))
            return "relation";
        if (Has("познаком", "зовут", "представ", "знаком"))
            return "acquaintance";
        return Has("люб", "нрав", "предпочита", "терпет", "боит") ? "preference" : "fact";
    }

    /// <summary>Pinned records first, then the best matches. Nothing relevant means nothing is returned.</summary>
    public List<MemoryRecord> Recall(MemoryScope scope, string query, int count, Func<MemoryRecord, bool>? skip = null)
    {
        var all = List(scope);
        if (count <= 0 || all.Count == 0)
            return [];
        var terms = RussianText.Terms(query);
        var now = DateTime.UtcNow;
        var frequency = new Dictionary<string, int>();
        foreach (var m in all)
        foreach (var t in m.Terms.Where(terms.Contains))
            frequency[t] = frequency.GetValueOrDefault(t) + 1;

        double Score(MemoryRecord m)
        {
            var match = m.Terms.Where(terms.Contains).Sum(t => Math.Log(1 + (double) all.Count / frequency[t]));
            if (match <= 0)
                return 0;
            var days = Math.Max(0, (now - m.LastUsed).TotalDays);
            return match / Math.Sqrt(3 + m.Terms.Count) * (1 + 0.15 * m.Importance) * (0.7 + 0.3 / (1 + days / 14));
        }

        var found = all.Where(m => skip == null || !skip(m))
            .Select(m => (m, score: m.Pinned ? double.MaxValue : Score(m)))
            .Where(p => p.score > 0.25)
            .OrderByDescending(p => p.score).ThenByDescending(p => p.m.Id)
            .Take(count).Select(p => p.m).ToList();
        foreach (var m in found.Where(m => now - m.LastUsed > TimeSpan.FromHours(1)))
        {
            m.LastUsed = now;
            Run("UPDATE memories SET last_used=$t WHERE id=$id", ("$t", Stamp(now)), ("$id", m.Id));
        }

        return found;
    }

    private MemoryRecord? Find(MemoryScope scope, long id) => List(scope).FirstOrDefault(m => m.Id == id);

    public bool Update(MemoryScope scope, long id, string text, bool pinned)
    {
        text = RpText.Flatten(text);
        if (text.Length is 0 or > MaxText || Find(scope, id) is not { } m)
            return false;
        m.Text = text;
        m.Pinned = pinned;
        m.Terms = RussianText.Terms(text);
        return Run("UPDATE memories SET text=$x,pinned=$p WHERE id=$id", ("$x", text), ("$p", pinned ? 1 : 0), ("$id", id)) == 1;
    }

    public bool Delete(MemoryScope scope, long id)
    {
        if (Find(scope, id) is not { } m)
            return false;
        ((List<MemoryRecord>) List(scope)).Remove(m);
        return Run("DELETE FROM memories WHERE id=$id", ("$id", id)) == 1;
    }

    public int Clear(MemoryScope scope)
    {
        _cache.Remove(scope);
        return Run("DELETE FROM memories WHERE character=$c AND player=$p AND scenario=$s",
            ("$c", scope.Character), ("$p", scope.Player), ("$s", scope.Scenario));
    }
}
