// SPDX-License-Identifier: GPL-3.0-only
#nullable enable
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Content.Client.Lobby.UI;
using Content.Client.Roleplay;
using Content.IntegrationTests.Fixtures;
using Content.IntegrationTests.Fixtures.Attributes;
using Content.Server.Administration.Managers;
using Content.Server.Mind;
using Content.Server.Roleplay;
using Content.Shared.Roleplay;
using Robust.Client.UserInterface;
using Robust.Server.Console;
using Robust.Shared.GameObjects;
using Robust.Shared.Utility;

namespace Content.IntegrationTests.Tests.Chat;

/// <summary>Drives the real window on a client against a real server.</summary>
public sealed class CompanionPanelTest : GameTest
{
    public override PoolSettings PoolSettings => new() { Connected = true, DummyTicker = false, Dirty = true };

    [SidedDependency(Side.Server)] private readonly CompanionSystem _companion = default!;
    [SidedDependency(Side.Server)] private readonly MindSystem _minds = default!;

    private const string Secret = "sk-test-0123456789abcdef";
    private CompanionWindow? _window;
    private readonly List<CompanionPanelState> _states = [];

    private IEnumerable<Control> Windows => Client.ResolveDependency<IUserInterfaceManager>().WindowRoot.Children;

    private async Task Open()
    {
        await Server.WaitPost(() =>
        {
            var admins = Server.ResolveDependency<IAdminManager>();
            if (!admins.IsAdmin(ServerSession!))
                admins.PromoteHost(ServerSession!);
            Server.ResolveDependency<IServerConsoleHost>().RemoteExecuteCommand(ServerSession, "companion");
        });
        await RunTicksSync(15);
        await Client.WaitAssertion(() =>
        {
            _window = Windows.OfType<CompanionWindow>().SingleOrDefault();
            Assert.That(_window, Is.Not.Null, "Окно не открылось");
        });
    }

    /// <summary>Sends a request the way a button does and waits for the answer.</summary>
    private async Task Send(PanelOp op, string id = "", string text = "", Dictionary<string, string>? fields = null, byte[]? data = null)
    {
        await Client.WaitPost(() => _window!.Raise(new CompanionPanelRequest(op, id, text, fields, data)));
        await RunTicksSync(12);
    }

    private string Notice => FormattedMessage.RemoveMarkupPermissive(_window!._notice.GetMessage() ?? "");

    [Test]
    public async Task EditsEverythingWithoutLeakingTheKey()
    {
        EntityUid owner = default;
        var map = await CreateTestMap();
        await Server.WaitPost(() =>
        {
            owner = SEntMan.SpawnEntity("MobHuman", map.GridCoords);
            var mind = _minds.GetMind(ServerSession!.UserId) ?? _minds.CreateMind(ServerSession.UserId, "Игрок");
            _minds.TransferTo(mind, owner);
        });
        await Open();

        // The samples are there and the active one is already open.
        await Client.WaitAssertion(() =>
        {
            Assert.That(_window!._characterForm.Values().GetValueOrDefault("name"), Is.EqualTo("Эвелин Коул"));
            Assert.That(_window._settingsForm.Values(), Has.Count.GreaterThan(20));
            for (var i = 0; i < _window._tabs.ChildCount; i++)
                _window._tabs.CurrentTab = i;
        });
        await RunTicksSync(10);

        // Settings: good values are stored, bad ones are refused as a whole.
        await Send(PanelOp.SaveSettings, fields: new() { ["maxOutput"] = "422" });
        await Server.WaitAssertion(() => Assert.That(_companion.Settings.MaxOutputTokens, Is.EqualTo(422)));
        await Send(PanelOp.SaveSettings, fields: new() { ["maxOutput"] = "450", ["endpoint"] = "http://example.com/v1" });
        await Client.WaitAssertion(() => Assert.That(Notice, Is.Not.Empty));
        await Server.WaitAssertion(() => Assert.That(_companion.Settings.MaxOutputTokens, Is.EqualTo(422), "Неверный набор применился частично"));
        await Send(PanelOp.SaveSettings, fields: new() { ["maxOutput"] = "много" });
        await Server.WaitAssertion(() => Assert.That(_companion.Settings.MaxOutputTokens, Is.EqualTo(422)));

        // Import: broken files are explained, good ones open.
        await Send(PanelOp.ImportFile, "bad.json", data: "{\"x\":"u8.ToArray());
        await Client.WaitAssertion(() => Assert.That(Notice, Does.Contain("JSON")));
        await Send(PanelOp.ImportFile, "../../evil.json", data: Encoding.UTF8.GetBytes(
            """{"spec":"chara_card_v2","data":{"name":"Рина","description":"Инженер","first_mes":"Привет"}}"""));
        await Client.WaitAssertion(() => Assert.That(_window!._characterForm.Values()["name"], Is.EqualTo("Рина")));
        await Send(PanelOp.ImportFile, "книга.json", data: Encoding.UTF8.GetBytes(
            """{"entries":{"0":{"key":["чай"],"content":"Рина любит чай.","comment":"Чай"}}}"""));
        await Client.WaitAssertion(() => Assert.That(_window!._entries.ChildCount, Is.GreaterThan(0)));
        await Server.WaitAssertion(() =>
        {
            Assert.That(_companion.Selection.Lorebooks, Does.Contain("книга"));
            Assert.That(_companion.Storage.List(CompanionStorage.Characters), Does.Contain("рина"));
        });
        await Send(PanelOp.OpenCharacter, "../settings");
        await Client.WaitAssertion(() => Assert.That(Notice, Is.Not.Empty));

        // The stock appearance editor opens and its result reaches the card.
        await Send(PanelOp.OpenBody, "рина");
        await Client.WaitAssertion(() =>
        {
            Assert.That(_window!._body?.IsOpen, Is.True);
            var editor = _window._body!.ContentsContainer.Children.OfType<HumanoidProfileEditor>().Single();
            Assert.That(editor.Profile!.Sex, Is.EqualTo(Content.Shared.Humanoid.Sex.Female), "Редактор должен начинать с данных карточки");
            editor.Profile = editor.Profile!.WithSpecies("Vulpkanin");
            _window.SaveBody("рина", editor.Profile);
        });
        await RunTicksSync(12);
        await Server.WaitAssertion(() =>
            Assert.That(CharacterCard.Parse(_companion.Storage.Read(CompanionStorage.Characters, "рина")!).Body, Does.Contain("Vulpkanin")));

        // Start the offline mode, edit while it is running, look at the prompt.
        await Send(PanelOp.SaveKey, text: Secret);
        await Server.WaitAssertion(() => Assert.That(_companion.Storage.Secrets.Load(), Is.EqualTo(Secret)));
        await Send(PanelOp.StartMock);
        await RunSeconds(1);
        await Server.WaitAssertion(() =>
        {
            Assert.That(_companion.CurrentBot, Is.Not.Null);
            Assert.That(SEntMan.GetComponent<MetaDataComponent>(_companion.CurrentBot!.Value).EntityName, Is.EqualTo("Рина"));
            Assert.That(SEntMan.GetComponent<Content.Shared.Humanoid.HumanoidProfileComponent>(_companion.CurrentBot!.Value).Species.Id, Is.EqualTo("Vulpkanin"));
        });
        var before = _companion.CurrentBot;
        await Send(PanelOp.SaveCharacter, "рина", fields: new() { ["description"] = "Инженер с рыжей косой" });
        await Server.WaitPost(() => Server.System<Content.Server.Chat.Systems.ChatSystem>().TrySendInGameICMessage(owner, "Выпьем чай?",
            Content.Shared.Chat.InGameICChatType.Speak, Content.Shared.Chat.ChatTransmitRange.Normal, player: ServerSession));
        await RunSeconds(8);
        await Send(PanelOp.Diagnostics);
        await Client.WaitAssertion(() =>
        {
            var prompt = Rope.Collapse(_window!._prompt.TextRope);
            Assert.That(prompt, Does.Contain("рыжей косой").And.Contain("Рина любит чай."), prompt);
            Assert.That(prompt, Does.Not.Contain(Secret));
        });
        Assert.That(_companion.CurrentBot, Is.EqualTo(before), "Правка карточки не должна пересоздавать тело");

        // Pause, scenario, memory.
        await Send(PanelOp.Pause);
        await Server.WaitAssertion(() => Assert.That(_companion.CurrentMind!.Paused, Is.Not.Null));
        await Send(PanelOp.Resume);
        await Server.WaitAssertion(() => Assert.That(_companion.CurrentMind!.Paused, Is.Null));
        await Send(PanelOp.AddMemory, text: "Игрок обещал починить свет");
        await Client.WaitAssertion(() => Assert.That(Notice, Is.EqualTo("Воспоминание добавлено.")));
        var events = 0;
        await Server.WaitPost(() => events = _companion.CurrentMind!.Events.Count());
        await Send(PanelOp.SaveScenario, text: "Вечер в баре");
        await Send(PanelOp.Stop);
        await Send(PanelOp.SelectCharacter, "evelyn-cole");
        await Send(PanelOp.LoadScenario, "вечер-в-баре");
        await Server.WaitAssertion(() =>
        {
            Assert.That(_companion.Selection.Character, Is.EqualTo("рина"));
            Assert.That(_companion.Storage.Read(CompanionStorage.Scenarios, "вечер-в-баре"), Does.Not.Contain(Secret));
        });
        await Send(PanelOp.StartMock);
        await Server.WaitAssertion(() => Assert.That(_companion.CurrentMind!.Events.Count(), Is.GreaterThanOrEqualTo(events - 1).And.GreaterThan(1), "История сценария не вернулась"));

        // Whatever the server tells the client, the key is not in it.
        await Server.WaitAssertion(() =>
        {
            var state = _companion.PanelState();
            var text = System.Text.Json.JsonSerializer.Serialize(state, new System.Text.Json.JsonSerializerOptions { IncludeFields = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            Assert.That(text, Does.Contain("Рина"));
            Assert.That(text, Does.Not.Contain(Secret));
        });
        await Send(PanelOp.DeleteKey);
        await Send(PanelOp.Stop);
        await Client.WaitPost(() => _window!.Close());
        await RunTicksSync(10);
        await Client.WaitAssertion(() => Assert.That(Windows.OfType<CompanionWindow>(), Is.Empty));
    }

    [Test]
    public async Task SampleBodyIsReadable()
    {
        await Server.WaitAssertion(() =>
        {
            var card = CharacterCard.Parse(_companion.Storage.Read(CompanionStorage.Characters, "evelyn-cole")!);
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(card.Body));
            var body = Content.Shared.Preferences.HumanoidCharacterProfile.FromStream(stream, ServerSession!);
            Assert.That(body.Age, Is.EqualTo(29));
            Assert.That(body.Appearance.Markings.Values.SelectMany(l => l.Values).SelectMany(m => m), Is.Not.Empty, "Причёска не прошла проверку игры");
        });
    }

    [Test]
    public async Task OnlyForAdmins()
    {
        await Server.WaitPost(() =>
        {
            var admins = Server.ResolveDependency<IAdminManager>();
            if (admins.IsAdmin(ServerSession!))
                admins.DeAdmin(ServerSession!);
            Assert.That(Content.Server.Roleplay.CompanionEui.Allowed(admins, ServerSession!), Is.False);
            // Even with a window somehow open, its first automatic request is refused and closes it.
            Server.ResolveDependency<Content.Server.EUI.EuiManager>().OpenEui(new Content.Server.Roleplay.CompanionEui(), ServerSession!);
        });
        await RunTicksSync(15);
        await Client.WaitAssertion(() => Assert.That(Windows.OfType<CompanionWindow>(), Is.Empty));
    }
}
