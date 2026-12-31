// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Content.Shared.Roleplay;

namespace Content.Server.Roleplay;

/// <summary>
/// One character. Stored as a Character Card V3 so the file opens in SillyTavern; local extras live in extensions.wega.
/// Card text is story material only and can never grant tools or commands.
/// </summary>
internal sealed class CharacterCard
{
    public const int MaxField = 60000;

    public string Name { get; set; } = "Безымянный";
    public string Nickname { get; set; } = "";
    public string Description { get; set; } = "";
    public string Personality { get; set; } = "";
    public string Scenario { get; set; } = "";
    public string FirstMessage { get; set; } = "";
    public List<string> AlternateGreetings { get; set; } = [];
    public string ExampleDialogues { get; set; } = "";
    public string CreatorNotes { get; set; } = "";
    public string AuthorNote { get; set; } = "";
    public string PostHistory { get; set; } = "";
    public List<string> Tags { get; set; } = [];
    public string Creator { get; set; } = "";
    public string Version { get; set; } = "";
    public Lorebook? Book { get; set; }

    // Local extras
    public string Style { get; set; } = "";
    public string Attitude { get; set; } = "";
    public string Behavior { get; set; } = "";
    public List<string> IdleGestures { get; set; } = [];
    public string Job { get; set; } = "Passenger";
    public bool Male { get; set; }
    public int Age { get; set; } = 28;
    /// <summary>Humanoid profile exported by the game editor (YAML), empty for a default body.</summary>
    public string Body { get; set; } = "";

    private JsonObject _extensions = new();

    public string DisplayName => Nickname.Length > 0 ? Nickname : Name;

    /// <summary>Accepts JSON (V1, V2, V3, old local format), PNG and CHARX.</summary>
    public static CharacterCard Import(byte[] data)
    {
        if (PngCard.IsPng(data))
            data = PngCard.Extract(data) ?? throw new InvalidDataException("В этом PNG нет карточки персонажа.");
        else if (data.Length > 4 && data[0] == 'P' && data[1] == 'K')
            data = FromArchive(data);
        string json;
        try
        {
            json = new UTF8Encoding(false, true).GetString(data).TrimStart('\uFEFF');
        }
        catch (DecoderFallbackException e)
        {
            throw new InvalidDataException("Карточка должна быть в кодировке UTF-8.", e);
        }

        return Parse(json);
    }

    private static byte[] FromArchive(byte[] data)
    {
        const int limit = 8 * 1024 * 1024;
        try
        {
            using var zip = new ZipArchive(new MemoryStream(data), ZipArchiveMode.Read);
            var entry = zip.GetEntry("card.json") ?? throw new InvalidDataException("В архиве CHARX нет card.json.");
            using var stream = entry.Open();
            var buffer = new byte[limit + 1];
            var read = stream.ReadAtLeast(buffer, buffer.Length, false); // The declared size cannot be trusted.
            if (read > limit)
                throw new InvalidDataException("card.json слишком большой.");
            return buffer[..read];
        }
        catch (NotSupportedException e)
        {
            throw new InvalidDataException("Архив CHARX не поддерживается.", e);
        }
    }

    public static CharacterCard Parse(string json)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = 64, AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        }
        catch (JsonException e)
        {
            throw new InvalidDataException("Карточка: повреждённый JSON.", e);
        }

        if (node is not JsonObject root)
            throw new InvalidDataException("Карточка: ожидается объект JSON.");
        var d = root["data"] as JsonObject ?? root;
        string Get(params string[] names)
        {
            foreach (var name in names)
            {
                if (Lorebook.Str(d, name) is not { Length: > 0 } s)
                    continue;
                if (s.Length > MaxField)
                    throw new InvalidDataException($"Карточка: поле {name} длиннее {MaxField} символов.");
                return s.Replace("\r\n", "\n").Trim();
            }

            return "";
        }

        var ext = d["extensions"] as JsonObject ?? new JsonObject();
        var wega = ext["wega"] as JsonObject ?? new JsonObject();
        string Extra(string name) => Lorebook.Str(wega, name) is { } s ? s[..Math.Min(s.Length, MaxField)].Trim() : "";

        var card = new CharacterCard
        {
            Name = CleanName(Get("name", "char_name")),
            Nickname = Get("nickname") is { Length: > 0 } nick ? CleanName(nick) : "",
            Description = Get("description", "char_persona"),
            Personality = Get("personality"),
            Scenario = Get("scenario", "world_scenario"),
            FirstMessage = Get("first_mes", "char_greeting", "greeting"),
            AlternateGreetings = d["alternate_greetings"] is JsonArray greetings ? Strings(greetings) : [],
            ExampleDialogues = Get("mes_example", "example_dialogue"),
            CreatorNotes = Get("creator_notes", "creatorcomment"),
            AuthorNote = Get("system_prompt"),
            PostHistory = Get("post_history_instructions"),
            Tags = Lorebook.List(d["tags"]),
            Creator = Get("creator"),
            Version = Get("character_version"),
            Style = Extra("style"),
            Attitude = Extra("attitude"),
            Behavior = Extra("behavior"),
            IdleGestures = Lorebook.List(wega["idle_gestures"]).Take(40).ToList(),
            Job = Extra("job") is { Length: > 0 } job ? job : "Passenger",
            Male = Lorebook.Bool(wega, "male") ?? Lorebook.Bool(d, "male") ?? false,
            Age = Math.Clamp(Lorebook.Int(wega, "age") ?? 28, 18, 120),
            Body = Extra("body"),
            _extensions = (JsonObject) ext.DeepClone(),
        };
        if (d["character_book"] is JsonObject book)
            card.Book = Lorebook.FromNode(book, card.Name);
        else if (d["lore"] is JsonArray lore) // format of the first companion version
        {
            card.Book = new Lorebook { Name = card.Name };
            foreach (var item in lore.OfType<JsonObject>())
            {
                card.Book.Entries.Add(new LoreEntry
                {
                    Id = card.Book.Entries.Count,
                    Keys = Lorebook.List(item["keys"]),
                    Content = Lorebook.Str(item, "text") ?? "",
                    Category = "personal",
                });
            }
        }

        return card;
    }

    private static List<string> Strings(JsonArray a) =>
        a.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s.Trim() : "")
            .Where(s => s.Length is > 0 and < MaxField).Take(100).ToList();

    public static string CleanName(string name)
    {
        name = new string(RpText.Flatten(name).Where(c => c is not ('[' or ']' or '<' or '>' or '{' or '}' or '"')).ToArray()).Trim();
        if (name.Length == 0)
            throw new InvalidDataException("Карточка: не указано имя.");
        return name.Length > 60 ? name[..60].Trim() : name;
    }

    public string ToJson()
    {
        var ext = (JsonObject) _extensions.DeepClone();
        ext["wega"] = new JsonObject
        {
            ["style"] = Style,
            ["attitude"] = Attitude,
            ["behavior"] = Behavior,
            ["idle_gestures"] = Lorebook.Array(IdleGestures),
            ["job"] = Job,
            ["male"] = Male,
            ["age"] = Age,
            ["body"] = Body,
        };
        var data = new JsonObject
        {
            ["name"] = Name,
            ["nickname"] = Nickname,
            ["description"] = Description,
            ["personality"] = Personality,
            ["scenario"] = Scenario,
            ["first_mes"] = FirstMessage,
            ["alternate_greetings"] = Lorebook.Array(AlternateGreetings),
            ["group_only_greetings"] = new JsonArray(),
            ["mes_example"] = ExampleDialogues,
            ["creator_notes"] = CreatorNotes,
            ["system_prompt"] = AuthorNote,
            ["post_history_instructions"] = PostHistory,
            ["tags"] = Lorebook.Array(Tags),
            ["creator"] = Creator,
            ["character_version"] = Version,
            ["extensions"] = ext,
        };
        if (Book != null)
            data["character_book"] = CardBook(Book);
        return new JsonObject { ["spec"] = "chara_card_v3", ["spec_version"] = "3.0", ["data"] = data }
            .ToJsonString(CompanionJson.Pretty);
    }

    private static JsonObject CardBook(Lorebook book)
    {
        var entries = new JsonArray();
        foreach (var e in book.Entries)
        {
            entries.Add((JsonNode) new JsonObject
            {
                ["id"] = e.Id,
                ["keys"] = Lorebook.Array(e.Keys),
                ["secondary_keys"] = Lorebook.Array(e.SecondaryKeys),
                ["comment"] = e.Title,
                ["name"] = e.Title,
                ["content"] = e.Content,
                ["enabled"] = e.Enabled,
                ["constant"] = e.Constant,
                ["selective"] = e.Selective,
                ["insertion_order"] = e.Order,
                ["case_sensitive"] = e.CaseSensitive,
                ["use_regex"] = e.UseRegex,
                ["position"] = "before_char",
                ["extensions"] = new JsonObject
                {
                    ["selectiveLogic"] = (int) e.Logic,
                    ["probability"] = e.Probability,
                    ["useProbability"] = true,
                    ["scan_depth"] = e.ScanDepth,
                    ["match_whole_words"] = e.WholeWords,
                    ["sticky"] = e.Sticky,
                    ["cooldown"] = e.Cooldown,
                    ["delay"] = e.Delay,
                    ["group"] = e.Group,
                    ["group_override"] = e.GroupOverride,
                    ["group_weight"] = e.GroupWeight,
                    ["exclude_recursion"] = e.ExcludeRecursion,
                    ["prevent_recursion"] = e.PreventRecursion,
                    ["delay_until_recursion"] = e.DelayUntilRecursion,
                    ["ignore_budget"] = e.IgnoreBudget,
                    ["wega"] = new JsonObject
                    {
                        ["category"] = e.Category,
                        ["synonyms"] = Lorebook.Array(e.Synonyms),
                        ["jobs"] = Lorebook.Array(e.Jobs),
                        ["species"] = Lorebook.Array(e.Species),
                        ["locations"] = Lorebook.Array(e.Locations),
                        ["characters"] = Lorebook.Array(e.Characters),
                    },
                },
            });
        }

        return new JsonObject
        {
            ["name"] = book.Name,
            ["description"] = book.Description,
            ["scan_depth"] = book.ScanDepth,
            ["recursive_scanning"] = book.Recursive,
            ["extensions"] = new JsonObject(),
            ["entries"] = entries,
        };
    }
}

/// <summary>Who the player is, as far as this character could know.</summary>
internal sealed class Persona
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Relationship { get; set; } = "";

    public static Persona Parse(string json) =>
        JsonSerializer.Deserialize<Persona>(json, CompanionJson.Options) ?? new Persona();

    public string ToJson() => JsonSerializer.Serialize(this, CompanionJson.Pretty);
}
