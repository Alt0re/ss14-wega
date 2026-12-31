// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Content.Server.Roleplay;

/// <summary>Conversions between chat role play notation and separate SAY / ME steps, plus card macros.</summary>
internal static partial class RpText
{
    public const int MaxLine = 480;

    [GeneratedRegex(@"\*+([^*]+)\*+")]
    private static partial Regex Stars();

    [GeneratedRegex("«([^»]+)»|“([^”]+)”|\"([^\"]+)\"")]
    private static partial Regex Quotes();

    [GeneratedRegex(@"\{\{\s*(random|pick)\s*:{1,2}(.*?)\}\}", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex RandomMacro();

    [GeneratedRegex(@"\{\{\s*roll\s*:\s*(?:1?d)?(\d{1,6})\s*\}\}", RegexOptions.IgnoreCase)]
    private static partial Regex RollMacro();

    [GeneratedRegex(@"\{\{\s*(?://.*?|comment\s*:.*?|hidden_key\s*:.*?|original|trim)\s*\}\}", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Hidden();

    [GeneratedRegex(@"\{\{\s*(char|user|newline)\s*\}\}|<(char|bot|user)>", RegexOptions.IgnoreCase)]
    private static partial Regex Names();

    /// <summary>Expanded once per session, otherwise random macros would break prompt caching.</summary>
    public static string Expand(string text, string character, string user, Random random)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        text = Hidden().Replace(text, "");
        text = RandomMacro().Replace(text, m =>
        {
            var body = m.Groups[2].Value;
            var parts = body.Contains("::") ? body.Split("::") : body.Replace("\\,", "\u0001").Split(',');
            return parts[random.Next(parts.Length)].Replace('\u0001', ',').Trim();
        });
        text = RollMacro().Replace(text, m =>
            random.Next(1, Math.Max(1, int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)) + 1).ToString(CultureInfo.InvariantCulture));
        text = Names().Replace(text, m => (m.Groups[1].Value + m.Groups[2].Value).ToLowerInvariant() switch
        {
            "user" => user,
            "newline" => "\n",
            _ => character,
        });
        return text.Replace("\r\n", "\n").Trim();
    }

    /// <summary>Splits prose such as «*кивает* Привет.» into ordered steps.</summary>
    public static List<Step> Split(string text, string fallback = "say")
    {
        var result = new List<Step>();
        text = text.Trim();
        if (text.Length == 0)
            return result;
        var stars = Stars();
        if (stars.IsMatch(text))
            Walk(stars, inside: "me", outside: "say");
        else if (fallback == "say" && Quotes().IsMatch(text) && Quotes().Replace(text, "").Any(char.IsLetter))
            Walk(Quotes(), inside: "say", outside: "me");
        else
            Emit(fallback, text);
        return result;

        void Walk(Regex regex, string inside, string outside)
        {
            var at = 0;
            foreach (Match m in regex.Matches(text))
            {
                Emit(outside, text[at..m.Index]);
                Emit(inside, m.Groups.Values.Skip(1).First(g => g.Success).Value);
                at = m.Index + m.Length;
            }

            Emit(outside, text[at..]);
        }

        void Emit(string kind, string part)
        {
            part = kind == "me" ? CleanEmote(part) : CleanSpeech(part);
            foreach (var chunk in Chunks(part))
                result.Add(new Step(kind, chunk));
        }
    }

    public static string CleanSpeech(string text)
    {
        text = Flatten(text).Replace("*", "");
        text = text.TrimStart('—', '–', '-', ' ', '>', ';', ':', '.', ',', '/', '\\', '[', ']', '@', '%', '+', '_', '!', '?').TrimEnd();
        if (text.Length > 1 && (text[0], text[^1]) is ('«', '»') or ('“', '”') or ('"', '"') &&
            text.IndexOfAny(['»', '”', '"'], 1) == text.Length - 1)
            text = text[1..^1].Trim();
        return text.Any(char.IsLetterOrDigit) ? text : "";
    }

    /// <summary>The game prints «Имя » before an emote, so it starts with a lowercase verb.</summary>
    public static string CleanEmote(string text, string? name = null)
    {
        text = Flatten(text).Trim('*', ' ', '—', '–', '-', '(', ')', '/', '[', ']', '_').TrimStart('.', ',', ';', ':');
        if (name != null)
        {
            foreach (var part in new[] { name, name.Split(' ')[0] })
            {
                if (part.Length <= 1 || !text.StartsWith(part + " ", StringComparison.OrdinalIgnoreCase))
                    continue;
                text = text[(part.Length + 1)..].TrimStart();
                break;
            }
        }

        if (!text.Any(char.IsLetterOrDigit))
            return "";
        // Do not lowercase abbreviations and names in the middle of a sentence.
        if (char.IsUpper(text[0]) && (text.Length == 1 || !char.IsUpper(text[1])))
            text = char.ToLowerInvariant(text[0]) + text[1..];
        return text;
    }

    public static string Flatten(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            var add = char.IsControl(c) || char.IsWhiteSpace(c) ? ' ' : c;
            if (add == ' ' && (sb.Length == 0 || sb[^1] == ' '))
                continue;
            if (char.GetUnicodeCategory(c) == UnicodeCategory.Format)
                continue;
            sb.Append(add);
        }

        return sb.ToString().Trim();
    }

    public static IEnumerable<string> Chunks(string text)
    {
        while (text.Length > MaxLine)
        {
            var cut = text.LastIndexOfAny(['.', '!', '?', '…'], MaxLine - 1);
            if (cut < MaxLine / 3)
                cut = text.LastIndexOf(' ', MaxLine - 1);
            if (cut < MaxLine / 3)
                cut = MaxLine - 1;
            yield return text[..(cut + 1)].Trim();
            text = text[(cut + 1)..].Trim();
        }

        if (text.Length > 0)
            yield return text;
    }
}
