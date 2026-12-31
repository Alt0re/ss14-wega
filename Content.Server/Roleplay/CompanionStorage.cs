// SPDX-License-Identifier: GPL-3.0-only
using System.IO;
using System.Linq;
using System.Text.Json;
using Robust.Shared.ContentPack;
using Robust.Shared.Utility;

namespace Content.Server.Roleplay;

/// <summary>What is chosen in the panel right now.</summary>
internal sealed class CompanionSelection
{
    public string Character { get; set; } = "";
    public string Persona { get; set; } = "";
    public string Scenario { get; set; } = "";
    public List<string> Lorebooks { get; set; } = [];
    public bool Seeded { get; set; }
}

/// <summary>A complete setup: who, with whom, where, with which rules and how far the story went.</summary>
internal sealed class CompanionScenario
{
    public string Name { get; set; } = "";
    public string Character { get; set; } = "";
    public string Persona { get; set; } = "";
    public List<string> Lorebooks { get; set; } = [];
    public CompanionSettings Settings { get; set; } = new();
    public ConversationState? State { get; set; }
}

/// <summary>Files under data/companion on the server. Only names produced by <see cref="Id"/> reach the disk.</summary>
internal sealed class CompanionStorage
{
    public const string Characters = "characters";
    public const string Personas = "personas";
    public const string Lorebooks = "lorebooks";
    public const string Scenarios = "scenarios";
    public const string Sessions = "sessions";
    public const string Imports = "import";

    private static readonly ResPath Root = new("/companion");
    private static readonly string[] Reserved = ["con", "prn", "aux", "nul"];
    private readonly IWritableDirProvider _dir;

    public SecretStore Secrets { get; }
    /// <summary>Null when the data directory is virtual, as in tests.</summary>
    public string? DiskPath { get; }

    public CompanionStorage(IWritableDirProvider dir)
    {
        _dir = dir;
        foreach (var folder in new[] { Characters, Personas, Lorebooks, Scenarios, Sessions, Imports })
            dir.CreateDir(Root / folder);
        DiskPath = dir.RootDir == null ? null : Path.Combine(dir.RootDir, "companion");
        Secrets = new SecretStore(DiskPath == null ? null : Path.Combine(DiskPath, "api-key.bin"));
    }

    public static string Id(string name)
    {
        var id = new string(name.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray());
        while (id.Contains("--"))
            id = id.Replace("--", "-");
        id = id.Trim('-');
        if (id.Length > 60)
            id = id[..60].Trim('-');
        if (id.Length == 0)
            id = "x";
        var device = id.Length == 4 && (id.StartsWith("com") || id.StartsWith("lpt")) && char.IsDigit(id[3]);
        return device || Reserved.Contains(id) ? "_" + id : id;
    }

    private static ResPath PathOf(string folder, string id) => Root / folder / (Id(id) + ".json");

    public List<string> List(string folder)
    {
        return _dir.DirectoryEntries(Root / folder).Where(f => f.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            .Select(f => f[..^5]).Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public bool Exists(string folder, string id) => id.Length > 0 && _dir.Exists(PathOf(folder, id));
    public string? Read(string folder, string id) => Exists(folder, id) ? _dir.ReadAllText(PathOf(folder, id)) : null;
    public void Delete(string folder, string id) => _dir.Delete(PathOf(folder, id));

    /// <summary>Written to a neighbour first, so a crash cannot leave half a file.</summary>
    public void Write(string folder, string id, string text) => WriteSafe(PathOf(folder, id), text);

    private void WriteSafe(ResPath path, string text)
    {
        var temp = new ResPath(path + ".tmp");
        _dir.WriteAllText(temp, text);
        _dir.Delete(path);
        _dir.Rename(temp, path);
    }

    public string FreeId(string folder, string name)
    {
        var id = Id(name);
        for (var i = 2; Exists(folder, id); i++)
            id = $"{Id(name)}-{i}";
        return id;
    }

    public T Load<T>(string file, Func<string, T> parse, Func<T> fallback, ISawmill log)
    {
        var path = Root / file;
        if (!_dir.Exists(path))
            return fallback();
        try
        {
            return parse(_dir.ReadAllText(path));
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or IOException or NotSupportedException)
        {
            log.Warning($"Companion: файл {file} повреждён, взяты значения по умолчанию.");
            return fallback();
        }
    }

    public void Save(string file, string text) => WriteSafe(Root / file, text);

    /// <summary>Files dropped by the user into data/companion/import.</summary>
    public List<string> ImportFiles() => _dir.DirectoryEntries(Root / Imports)
        .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".json" or ".png" or ".charx").Order().ToList();

    public byte[] ReadImport(string name)
    {
        if (!ImportFiles().Contains(name))
            throw new InvalidDataException("Файл не найден в папке import.");
        using var stream = _dir.OpenRead(Root / Imports / name);
        if (stream.Length > CompanionSystem.MaxImport)
            throw new InvalidDataException("Файл слишком большой.");
        var data = new byte[stream.Length];
        stream.ReadExactly(data);
        return data;
    }

    /// <summary>Copies bundled samples once. Later edits and deletions by the user are respected.</summary>
    public void Seed(IResourceManager resources, CompanionSelection selection)
    {
        if (selection.Seeded)
            return;
        foreach (var folder in new[] { Characters, Personas, Lorebooks })
        {
            foreach (var file in resources.ContentFindFiles(new ResPath("/Companion") / folder).Where(f => f.Extension == "json"))
            {
                var id = Id(file.FilenameWithoutExtension);
                if (!Exists(folder, id))
                    Write(folder, id, resources.ContentFileReadAllText(file));
                if (folder == Lorebooks)
                    selection.Lorebooks.Add(id);
            }
        }

        selection.Character = List(Characters).FirstOrDefault() ?? "";
        selection.Persona = List(Personas).FirstOrDefault() ?? "";
        selection.Seeded = true;
    }
}
