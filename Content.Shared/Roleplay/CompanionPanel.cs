// SPDX-License-Identifier: GPL-3.0-only
using Content.Shared.Eui;
using Robust.Shared.Serialization;

namespace Content.Shared.Roleplay;

/// <summary>One line of a form. The server describes it, the client only draws it.</summary>
[Serializable, NetSerializable]
public sealed record PanelField(string Key, string Group, string Title, string Hint, PanelFieldKind Kind, string Value,
    List<PanelOption> Options);

[Serializable, NetSerializable]
public sealed record PanelOption(string Id, string Title);

[Serializable, NetSerializable]
public enum PanelFieldKind : byte
{
    Text,
    LongText,
    Number,
    Bool,
    Choice,
}

/// <summary>An item of a list: a character, a lorebook entry, a memory.</summary>
[Serializable, NetSerializable]
public sealed record PanelItem(string Id, string Title, string Note = "", bool Active = false);

[Serializable, NetSerializable]
public enum PanelOp : byte
{
    SaveSettings,
    DeepSeekPreset,
    SaveKey,
    DeleteKey,
    TestConnection,

    Start,
    StartMock,
    Stop,
    Pause,
    Resume,
    ForgetScene,
    ResetStats,

    ImportFile,
    ImportFromFolder,

    SelectCharacter,
    OpenCharacter,
    NewCharacter,
    SaveCharacter,
    DeleteCharacter,
    ExportCharacter,
    OpenBody,
    SaveBody,

    SelectPersona,
    OpenPersona,
    NewPersona,
    SavePersona,
    DeletePersona,

    ToggleLorebook,
    OpenLorebook,
    NewLorebook,
    DeleteLorebook,
    ExportLorebook,
    OpenLore,
    NewLore,
    SaveLore,
    DeleteLore,

    ListMemories,
    AddMemory,
    SaveMemory,
    PinMemory,
    DeleteMemory,
    ClearMemories,
    SaveSummary,

    SaveScenario,
    LoadScenario,
    DeleteScenario,

    Diagnostics,
}

/// <summary>Client request. Meaning of the fields depends on <see cref="PanelOp"/>.</summary>
[Serializable, NetSerializable]
public sealed class CompanionPanelRequest(PanelOp op, string id = "", string text = "", Dictionary<string, string>? fields = null, byte[]? data = null)
    : EuiMessageBase
{
    public readonly PanelOp Op = op;
    public readonly string Id = id;
    public readonly string Text = text;
    public readonly Dictionary<string, string> Fields = fields ?? new();
    public readonly byte[]? Data = data;
}

/// <summary>Server answer: a form, a list or just a line of text. Never contains the API key.</summary>
[Serializable, NetSerializable]
public sealed class CompanionPanelReply(PanelOp op, string id, string text, bool error = false, List<PanelField>? form = null, List<PanelItem>? items = null)
    : EuiMessageBase
{
    public readonly PanelOp Op = op;
    public readonly string Id = id;
    public readonly string Text = text;
    public readonly bool Error = error;
    public readonly List<PanelField>? Form = form;
    public readonly List<PanelItem>? Items = items;
}

[Serializable, NetSerializable]
public sealed class CompanionPanelState : EuiStateBase
{
    public bool Active;
    public bool Paused;
    public string Status = "";
    public string Error = "";
    public string KeyStatus = "";
    public string DataFolder = "";
    public string Mind = "";
    public string Stats = "";
    public List<PanelField> Settings = [];
    public List<PanelItem> Characters = [];
    public List<PanelItem> Personas = [];
    public List<PanelItem> Lorebooks = [];
    public List<PanelItem> Scenarios = [];
    public List<PanelItem> ImportFiles = [];
    /// <summary>Share of every context category in the last request.</summary>
    public List<PanelItem> Context = [];
}
