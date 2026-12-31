// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Text;

namespace Content.Server.Roleplay;

/// <summary>
/// Cheap local token estimate. No tokenizer is shipped, so the scale is corrected with real usage numbers.
/// </summary>
internal sealed class TokenEstimator
{
    public double Scale { get; private set; } = 1;

    public int Count(string? text) => string.IsNullOrEmpty(text) ? 0 : (int) Math.Ceiling(Raw(text) * Scale);

    private static double Raw(string text)
    {
        var sum = 0d;
        foreach (var c in text)
        {
            sum += c switch
            {
                ' ' => 0.05,
                >= 'a' and <= 'z' or >= 'A' and <= 'Z' => 0.28,
                >= '\u0400' and <= '\u04FF' => 0.38,
                >= '0' and <= '9' => 0.45,
                < '\u0080' => 0.55,
                _ => 0.8,
            };
        }

        return sum;
    }

    /// <summary>Moves the scale towards what the provider actually billed.</summary>
    public void Calibrate(int estimated, int actual)
    {
        if (estimated < 200 || actual < 100)
            return;
        var wanted = Math.Clamp(Scale * actual / estimated, 0.5, 2);
        Scale += (wanted - Scale) * 0.25;
    }

    public string Trim(string text, int budget)
    {
        if (budget <= 0)
            return "";
        if (Count(text) <= budget)
            return text;
        int lo = 0, hi = text.Length;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (Count(text[..mid]) <= budget - 1)
                lo = mid;
            else
                hi = mid - 1;
        }

        if (lo > 0 && char.IsHighSurrogate(text[lo - 1]))
            lo--;
        var cut = text[..lo];
        // Prefer a sentence boundary, but never throw away more than a third.
        var end = cut.LastIndexOfAny(['.', '!', '?', '\n']);
        return end > cut.Length * 2 / 3 ? cut[..(end + 1)] : cut.TrimEnd() + "…";
    }
}
