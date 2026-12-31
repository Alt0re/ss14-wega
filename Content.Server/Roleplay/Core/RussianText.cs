// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Content.Server.Roleplay;

/// <summary>Tokenizer and Snowball stemmer for Russian. Lets «медотделе» match the key «медотдел».</summary>
internal static class RussianText
{
    private const string Vowels = "аеиоуыэюя";

    // Longest first inside each group. Group 1 endings must follow «а» or «я».
    private static readonly string[] Gerund1 = ["вшись", "вши", "в"];
    private static readonly string[] Gerund2 = ["ившись", "ывшись", "ивши", "ывши", "ив", "ыв"];
    private static readonly string[] Adjective =
        ["ими", "ыми", "его", "ого", "ему", "ому", "ее", "ие", "ые", "ое", "ей", "ий", "ый", "ой", "ем", "им", "ым", "ом", "их", "ых", "ую", "юю", "ая", "яя", "ою", "ею"];
    private static readonly string[] Participle1 = ["ем", "нн", "вш", "ющ", "щ"];
    private static readonly string[] Participle2 = ["ивш", "ывш", "ующ"];
    private static readonly string[] Verb1 =
        ["ете", "йте", "ешь", "нно", "ла", "на", "ли", "ем", "ло", "но", "ет", "ют", "ны", "ть", "й", "л"]; // «н» is left out: it turns «капитан» into «капита».
    private static readonly string[] Verb2 =
        ["ейте", "уйте", "ила", "ыла", "ена", "ите", "или", "ыли", "ило", "ыло", "ено", "ует", "уют", "ены", "ить", "ыть", "ишь", "ей", "уй", "ил", "ыл", "им", "ым", "ен", "ят", "ит", "ыт", "ую", "ю"];
    private static readonly string[] Noun =
        ["иями", "ями", "ами", "ией", "иям", "ием", "иях", "ев", "ов", "ие", "ье", "еи", "ии", "ей", "ой", "ий", "ям", "ем", "ам", "ом", "ах", "ях", "ию", "ью", "ия", "ья", "а", "е", "и", "й", "о", "у", "ы", "ь", "ю", "я"];

    private static readonly HashSet<string> StopWords =
    [
        "и", "в", "во", "не", "что", "он", "на", "я", "с", "со", "как", "а", "то", "все", "она", "так", "его", "но", "да", "ты",
        "к", "у", "же", "вы", "за", "бы", "по", "только", "ее", "мне", "было", "вот", "от", "меня", "еще", "нет", "о", "из",
        "ему", "теперь", "когда", "даже", "ну", "ли", "если", "уже", "или", "ни", "быть", "был", "него", "до", "вас", "нибудь",
        "опять", "уж", "вам", "ведь", "там", "потом", "себя", "ничего", "ей", "может", "они", "тут", "где", "есть", "надо", "ней",
        "для", "мы", "тебя", "их", "чем", "была", "сам", "чтоб", "без", "будто", "чего", "раз", "тоже", "себе", "под", "будет",
        "ж", "тогда", "кто", "этот", "того", "потому", "этого", "какой", "совсем", "ним", "здесь", "этом", "один", "почти", "мой",
        "тем", "чтобы", "нее", "сейчас", "были", "куда", "зачем", "всех", "никогда", "можно", "при", "наконец", "два", "об",
        "другой", "хоть", "после", "над", "больше", "тот", "через", "эти", "нас", "про", "всего", "них", "какая", "много", "разве",
        "эту", "моя", "свою", "этой", "перед", "иногда", "лучше", "чуть", "том", "нельзя", "такой", "им", "более", "всегда",
        "конечно", "всю", "между", "это", "тебе", "меня", "просто", "очень", "свой", "the", "a", "and", "to", "of", "is", "in",
    ];

    public static List<string> Words(string text)
    {
        var result = new List<string>();
        var word = new StringBuilder();
        foreach (var raw in text)
        {
            var c = char.ToLowerInvariant(raw);
            if (c == 'ё')
                c = 'е';
            if (char.IsLetterOrDigit(c))
            {
                word.Append(c);
                continue;
            }

            if (word.Length > 0)
                result.Add(word.ToString());
            word.Clear();
        }

        if (word.Length > 0)
            result.Add(word.ToString());
        return result;
    }

    public static List<string> Stems(string text) => Words(text).ConvertAll(Stem);

    /// <summary>Distinct meaningful stems for memory search.</summary>
    public static HashSet<string> Terms(string text) =>
        Words(text).Where(w => w.Length > 2 && !StopWords.Contains(w)).Select(Stem).ToHashSet();

    public static string Stem(string word)
    {
        if (word.Length < 4)
            return word;
        var rv = -1;
        for (var i = 0; i < word.Length; i++)
        {
            if (!Vowels.Contains(word[i]))
                continue;
            rv = i + 1;
            break;
        }

        if (rv < 0 || rv >= word.Length)
            return word;
        var head = word[..rv];
        var s = word[rv..];
        var r2 = R2(word) - rv;

        // Step 1
        if (!(CutAfterA(ref s, Gerund1) || Cut(ref s, Gerund2)))
        {
            _ = Cut(ref s, "ся") || Cut(ref s, "сь");
            if (Cut(ref s, Adjective))
                _ = CutAfterA(ref s, Participle1) || Cut(ref s, Participle2);
            else if (!(CutAfterA(ref s, Verb1) || Cut(ref s, Verb2)))
                Cut(ref s, Noun);
        }

        // Step 2
        Cut(ref s, "и");
        // Step 3
        foreach (var end in new[] { "ость", "ост" })
        {
            if (!s.EndsWith(end, StringComparison.Ordinal) || s.Length - end.Length < r2)
                continue;
            s = s[..^end.Length];
            break;
        }

        // Step 4
        if (Cut(ref s, "ейше") || Cut(ref s, "ейш"))
        {
            if (s.EndsWith("нн", StringComparison.Ordinal))
                s = s[..^1];
        }
        else if (s.EndsWith("нн", StringComparison.Ordinal))
            s = s[..^1];
        else
            Cut(ref s, "ь");
        return head + s;
    }

    private static readonly HashSet<string> Endings =
        ["", "а", "я", "у", "ю", "е", "и", "ы", "о", "й", "ь", "ой", "ей", "ом", "ем", "ам", "ям", "ах", "ях", "ов", "ев", "ами", "ями"];

    /// <summary>Same word in another form. Covers nouns the stemmer cuts unevenly, such as «медбей» and «медбея».</summary>
    public static bool SameWord(string a, string b, string stemA, string stemB)
    {
        if (a == b)
            return true;
        if (a.Length < 4 || b.Length < 4)
            return false;
        if (stemA == stemB)
            return true;
        var p = 0;
        while (p < a.Length && p < b.Length && a[p] == b[p])
            p++;
        return p >= 5 && Endings.Contains(a[p..]) && Endings.Contains(b[p..]);
    }

    private static int R2(string word)
    {
        var from = 0;
        for (var pass = 0; pass < 2; pass++)
        {
            var found = false;
            for (var i = from + 1; i < word.Length; i++)
            {
                if (Vowels.Contains(word[i]) || !Vowels.Contains(word[i - 1]))
                    continue;
                from = i + 1;
                found = true;
                break;
            }

            if (!found)
                return word.Length;
        }

        return from;
    }

    private static bool Cut(ref string s, string end)
    {
        if (!s.EndsWith(end, StringComparison.Ordinal))
            return false;
        s = s[..^end.Length];
        return true;
    }

    private static bool Cut(ref string s, string[] ends)
    {
        var best = "";
        foreach (var end in ends)
        {
            if (end.Length > best.Length && s.EndsWith(end, StringComparison.Ordinal))
                best = end;
        }

        return best.Length > 0 && Cut(ref s, best);
    }

    private static bool CutAfterA(ref string s, string[] ends)
    {
        var best = "";
        foreach (var end in ends)
        {
            if (end.Length > best.Length && s.Length > end.Length && s.EndsWith(end, StringComparison.Ordinal) &&
                s[^(end.Length + 1)] is 'а' or 'я')
                best = end;
        }

        return best.Length > 0 && Cut(ref s, best);
    }
}
