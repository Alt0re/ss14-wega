// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Content.Server.Roleplay;

internal sealed class UsageTotals
{
    public int Requests { get; set; }
    public int Failures { get; set; }
    public long Input { get; set; }
    public long Output { get; set; }
    public long CacheHit { get; set; }
    public long CacheMiss { get; set; }
    public double Usd { get; set; }
    public double LatencySeconds { get; set; }
    public int Timed { get; set; }

    public void Add(LlmUsage usage, double usd)
    {
        Input += usage.Input;
        Output += usage.Output;
        CacheHit += usage.CacheHit;
        CacheMiss += usage.CacheMiss;
        Usd += usd;
    }
}

/// <summary>Statistics and spending limits based on the usage block returned by the provider.</summary>
internal sealed class UsageTracker
{
    private sealed class Saved
    {
        public string Day { get; set; } = "";
        public UsageTotals Today { get; set; } = new();
        public UsageTotals All { get; set; } = new();
    }

    private readonly Queue<DateTime> _hour = new();
    private Saved _saved = new();

    public UsageTotals Session { get; private set; } = new();
    public UsageTotals Today => _saved.Today;
    public UsageTotals All => _saved.All;
    /// <summary>Provider did not return usage, so the numbers are local estimates.</summary>
    public bool Estimated { get; private set; }

    public static double Cost(CompanionSettings s, LlmUsage usage, DateTime utc)
    {
        if (s.Provider == "mock")
            return 0;
        var rate = s.OffPeakDiscount && s.IsDeepSeek && !IsPeak(utc) ? 0.5 : 1;
        return rate * (usage.CacheHit * s.PriceHit + usage.CacheMiss * s.PriceMiss + usage.Output * s.PriceOutput) / 1e6;
    }

    public static bool IsPeak(DateTime utc) =>
        utc.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) &&
        utc.Hour is (>= 1 and < 4) or (>= 6 and < 10);

    /// <summary>Null when another request is allowed, otherwise a reason for the user.</summary>
    public string? Blocked(CompanionSettings s, DateTime utc)
    {
        Roll(utc);
        if (s.SessionUsd > 0 && Session.Usd >= s.SessionUsd)
            return $"Достигнут лимит расходов за сессию (${s.SessionUsd:0.##}).";
        if (s.DailyUsd > 0 && Today.Usd >= s.DailyUsd)
            return $"Достигнут суточный лимит расходов (${s.DailyUsd:0.##}).";
        if (s.HourlyRequests > 0 && _hour.Count >= s.HourlyRequests)
            return $"Достигнут лимит запросов в час ({s.HourlyRequests}).";
        return null;
    }

    public void Started(DateTime utc)
    {
        Roll(utc);
        _hour.Enqueue(utc);
        foreach (var t in Every())
            t.Requests++;
    }

    public void Finished(CompanionSettings s, LlmUsage usage, TimeSpan latency, DateTime utc)
    {
        Roll(utc);
        Estimated |= !usage.Reported;
        var usd = Cost(s, usage, utc);
        foreach (var t in Every())
        {
            t.Add(usage, usd);
            t.LatencySeconds += latency.TotalSeconds;
            t.Timed++;
        }
    }

    public void Failed(CompanionSettings s, LlmUsage usage, DateTime utc)
    {
        Roll(utc);
        var usd = Cost(s, usage, utc);
        foreach (var t in Every())
        {
            t.Failures++;
            t.Add(usage, usd);
        }
    }

    public void ResetSession()
    {
        Session = new UsageTotals();
        Estimated = false;
    }

    private IEnumerable<UsageTotals> Every()
    {
        yield return Session;
        yield return Today;
        yield return All;
    }

    private void Roll(DateTime utc)
    {
        while (_hour.TryPeek(out var first) && utc - first > TimeSpan.FromHours(1))
            _hour.Dequeue();
        var day = utc.ToString("yyyy-MM-dd");
        if (_saved.Day == day)
            return;
        _saved.Day = day;
        _saved.Today = new UsageTotals();
    }

    public string ToJson() => JsonSerializer.Serialize(_saved, CompanionJson.Pretty);

    public void Load(string json) =>
        _saved = JsonSerializer.Deserialize<Saved>(json, CompanionJson.Options) ?? new Saved();
}
