// SPDX-License-Identifier: GPL-3.0-only
#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Content.IntegrationTests.Fixtures;
using Content.IntegrationTests.Fixtures.Attributes;
using Content.Server.Atmos.EntitySystems;
using Content.Server.Chat.Systems;
using Content.Server.Gravity;
using Content.Server.Mind;
using Content.Server.Offer;
using Content.Server.Power.EntitySystems;
using Content.Server.Roleplay;
using Content.Shared.Atmos;
using Content.Shared.Buckle;
using Content.Shared.CCVar;
using Content.Shared.Chat;
using Content.Shared.Damage.Systems;
using Content.Shared.Doors.Components;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Interaction;
using Content.Shared.NPC;
using Content.Shared.Nutrition.Components;
using Content.Shared.Offer;
using Content.Shared.SSDIndicator;
using Content.Shared.Standing;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;

namespace Content.IntegrationTests.Tests.Chat;

/// <summary>Runs the companion on a real server with a scripted model, so every action goes through the actual game.</summary>
public sealed class CompanionTest : GameTest
{
    public override PoolSettings PoolSettings => new() { Connected = true, DummyTicker = false, Dirty = true };

    [SidedDependency(Side.Server)] private readonly CompanionSystem _companion = default!;
    [SidedDependency(Side.Server)] private readonly ChatSystem _chat = default!;
    [SidedDependency(Side.Server)] private readonly SharedHandsSystem _hands = default!;
    [SidedDependency(Side.Server)] private readonly SharedBuckleSystem _buckle = default!;
    [SidedDependency(Side.Server)] private readonly StandingStateSystem _standing = default!;
    [SidedDependency(Side.Server)] private readonly SharedTransformSystem _xform = default!;
    [SidedDependency(Side.Server)] private readonly SharedMapSystem _maps = default!;
    [SidedDependency(Side.Server)] private readonly AtmosphereSystem _atmos = default!;
    [SidedDependency(Side.Server)] private readonly PowerReceiverSystem _power = default!;
    [SidedDependency(Side.Server)] private readonly GravitySystem _gravity = default!;
    [SidedDependency(Side.Server)] private readonly SharedGodmodeSystem _godmode = default!;
    [SidedDependency(Side.Server)] private readonly OfferItemSystem _offers = default!;
    [SidedDependency(Side.Server)] private readonly SharedInteractionSystem _interaction = default!;
    [SidedDependency(Side.Server)] private readonly MindSystem _minds = default!;

    private readonly Queue<string> _script = new();
    private readonly List<string> _requests = [];
    private EntityUid _owner;
    private EntityUid _bot;
    private EntityUid _grid;

    private EntityCoordinates At(float x, float y) => new(_grid, new Vector2(x + 0.5f, y + 0.5f));
    private EntityUid Spawn(string proto, float x, float y) => SEntMan.SpawnEntity(proto, At(x, y));
    private float BotTo(EntityUid uid) =>
        Vector2.Distance(_xform.GetWorldPosition(_bot), _xform.GetWorldPosition(uid));
    private IEnumerable<MemoryEvent> Events => _companion.CurrentMind!.Events;
    private bool Remembers(string kind, string text) => Events.Any(e => e.Kind == kind && e.Text.Contains(text));
    private string Dump() => $"{_companion.CurrentState}\n" + string.Join("\n", Events.Select(e => $"{e.Actor}/{e.Kind}: {e.Text}")) +
        "\n---\n" + _requests.LastOrDefault();

    private async Task Until(Func<bool> done, string what, float seconds = 20)
    {
        for (var i = 0; i < seconds * 6; i++)
        {
            var ok = false;
            await Server.WaitPost(() => ok = done());
            if (ok)
                return;
            await RunTicksSync(5);
        }

        await Server.WaitAssertion(() => Assert.Fail($"Не дождались: {what}\n{Dump()}"));
    }

    private void Say(string text, InGameICChatType kind = InGameICChatType.Speak) =>
        _chat.TrySendInGameICMessage(_owner, text, kind, ChatTransmitRange.Normal, player: ServerSession);

    /// <summary>The player says something and the scripted model answers with the given actions.</summary>
    private async Task Turn(string actions, string line = "Давай")
    {
        await Server.WaitPost(() =>
        {
            _script.Enqueue($"{{\"actions\":[{actions}]}}");
            Say(line);
        });
        await Until(() => _script.Count == 0, "запрос к модели");
    }

    private async Task Setup(Action<CompanionSettings>? tune = null, bool start = true)
    {
        await OverrideCVar(Side.Server, CCVars.PathfindingEnabled, true);
        var map = await CreateTestMap();
        _grid = map.Grid;
        _script.Clear();
        _requests.Clear();
        await Server.WaitAssertion(() =>
        {
            var plating = map.Tile.Tile;
            var grid = SEntMan.GetComponent<MapGridComponent>(_grid);
            for (var x = -8; x <= 8; x++)
            for (var y = -8; y <= 8; y++)
                _maps.SetTile(_grid, grid, new Vector2i(x, y), plating);
            _gravity.EnableGravity(_grid);
            var air = new GasMixture(2500) { Temperature = 293.15f };
            air.AdjustMoles(Gas.Oxygen, 21.8f);
            air.AdjustMoles(Gas.Nitrogen, 82.1f);
            _atmos.SetMapAtmosphere(map.MapUid, false, air);

            _owner = SEntMan.SpawnEntity("MobHuman", At(0, 0));
            var mind = _minds.GetMind(ServerSession!.UserId) ?? _minds.CreateMind(ServerSession.UserId, "Игрок");
            _minds.TransferTo(mind, _owner);
            _godmode.EnableGodmode(_owner);

            var settings = new CompanionSettings
            {
                BatchSeconds = 0.5, MinRequestInterval = 1, Pace = 0.1, Autonomy = "reactive", IdleActions = false,
                Greeting = false, Resume = false, LongTermMemory = false,
            };
            tune?.Invoke(settings);
            _companion.ApplySettings(settings);
            var card = new CharacterCard { Name = "Вера Ланская", Description = "Врач станции.", Job = "Passenger" };
            _companion.Storage.Write(CompanionStorage.Characters, "test", card.ToJson());
            _companion.Selection.Character = "test";
            _companion.Selection.Persona = "";
            _companion.Selection.Lorebooks.Clear();
            _companion.ProviderOverride = _ => new MockLlmProvider
            {
                Script = (request, _) =>
                {
                    lock (_requests)
                        _requests.Add(string.Join("\n", request.Messages.Select(m => m.Content)));
                    return _script.TryDequeue(out var reply) ? reply : "{\"actions\":[]}";
                },
            };
            if (!start)
                return;
            var result = _companion.Start(ServerSession);
            Assert.That(_companion.CurrentBot, Is.Not.Null, result);
            _bot = _companion.CurrentBot!.Value;
            _godmode.EnableGodmode(_bot);
        });
        await RunTicksSync(30);
    }

    private async Task Finish()
    {
        await Server.WaitPost(() =>
        {
            _companion.Stop();
            _companion.ProviderOverride = null;
        });
        await RunTicksSync(3);
        await Server.WaitAssertion(() => Assert.That(SEntMan.Deleted(_bot), Is.True));
    }

    [Test]
    public async Task HearsOnlyWhatItCould()
    {
        await Setup();
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.HasComponent<ActiveNPCComponent>(_bot));
            Assert.That(SEntMan.HasComponent<SatiationComponent>(_bot), Is.False);
            Assert.That(SEntMan.HasComponent<SSDIndicatorComponent>(_bot), Is.False, "Тело без игрока уснёт");
            // Not typed by a player.
            _chat.TrySendInGameICMessage(_owner, "Системный текст", InGameICChatType.Speak, ChatTransmitRange.Normal);
            Assert.That(Events, Is.Empty);

            Say("Привет");
            Say("поднимает бровь", InGameICChatType.Emote);
            Say("Это секрет", InGameICChatType.Whisper);
            Assert.That(Events.Select(e => e.Kind), Is.EqualTo(new[] { "say", "me", "whisper" }), Dump());
            _script.Enqueue("""{"actions":[{"do":"look","target":"p1"},{"do":"me","text":"кивает."},{"do":"say","text":"Привет."}],"mood":"спокойствие"}""");
        });
        await Until(() => Remembers("say", "Привет.") && Events.Any(e => e.IsSelf && e.Kind == "me"), "ответ");
        await RunSeconds(4);
        await Server.WaitAssertion(() =>
        {
            Assert.That(_requests, Has.Count.EqualTo(1), "Три реплики — один запрос, свои слова не порождают новых");
            Assert.That(_companion.CurrentMind!.Mood, Is.EqualTo("спокойствие"));
            Assert.That(_requests[0], Does.Not.Contain(_bot.ToString()).And.Not.Contain(SEntMan.GetNetEntity(_owner).ToString() + ")"));

            // Out of whisper range: noticed, not understood, no request.
            _xform.SetCoordinates(_owner, At(-4, 0));
            _xform.SetCoordinates(_bot, At(0, 0));
            Say("Тайна у стены", InGameICChatType.Whisper);
            Assert.That(Remembers("whisper", "Тайна"), Is.False);
            Assert.That(Remembers("event", "что-то шепчет"), Dump());

            // Behind a wall gestures are invisible.
            for (var y = -8; y <= 8; y++)
                Spawn("WallSolid", -2, y);
        });
        await RunTicksSync(5);
        await Server.WaitAssertion(() =>
        {
            Say("машет рукой", InGameICChatType.Emote);
            Assert.That(Remembers("me", "машет"), Is.False);
            _xform.SetCoordinates(_owner, At(-8, 8));
            Say("Я очень далеко");
            Assert.That(Remembers("say", "далеко"), Is.False);
        });
        await RunSeconds(3);
        await Server.WaitAssertion(() => Assert.That(_requests, Has.Count.EqualTo(1)));
        await Finish();
    }

    [Test]
    public async Task MovesSitsAndLiesDown()
    {
        await Setup();
        EntityUid chair = default, bed = default;
        await Server.WaitPost(() =>
        {
            chair = Spawn("Chair", 4, 0);
            bed = Spawn("Bed", 4, 3);
        });
        await RunTicksSync(30);

        await Turn("""{"do":"sit","target":"s1"},{"do":"say","text":"Удобно."}""");
        await Until(() => Remembers("say", "Удобно"), "посадка");
        await Server.WaitAssertion(() =>
        {
            Assert.That(_buckle.IsBuckled(_bot), Dump());
            Assert.That(BotTo(chair), Is.LessThan(0.6f));
        });

        await Turn("""{"do":"lie","target":"b1"}""");
        await Until(() => _buckle.IsBuckled(_bot) && BotTo(bed) < 0.8f, "кровать");

        await Turn("""{"do":"approach","target":"p1"}""");
        await Until(() => BotTo(_owner) < 1.4f && Remembers("do", "approach"), "подход к игроку");

        await Turn("""{"do":"lie"}""");
        await Until(() => _standing.IsDown(_bot), "лечь на пол");
        await Turn("""{"do":"stand"}""");
        await Until(() => !_standing.IsDown(_bot) && Remembers("do", "stand"), "подъём");

        await Turn("""{"do":"retreat"}""");
        await Until(() => BotTo(_owner) > 2.2f && Remembers("do", "retreat"), "отход");

        await Turn("""{"do":"follow","target":"p1"}""");
        await Until(() => Remembers("do", "follow"), "следование");
        await Server.WaitPost(() => _xform.SetCoordinates(_owner, At(-6, -6)));
        await Until(() => BotTo(_owner) < 2.5f, "догнать игрока");
        // Watch the way it moves, not only where it ends up.
        await RunSeconds(1);
        var last = Vector2.Zero;
        var moved = 0f;
        await Server.WaitPost(() => last = _xform.GetWorldPosition(_bot));
        for (var i = 0; i < 90; i++)
        {
            await RunTicksSync(1);
            await Server.WaitPost(() =>
            {
                var here = _xform.GetWorldPosition(_bot);
                moved += Vector2.Distance(last, here);
                last = here;
            });
        }

        await Server.WaitAssertion(() =>
        {
            Assert.That(moved, Is.LessThan(0.3f), "Дойдя, должен стоять, а не топтаться");
            Assert.That(BotTo(_owner), Is.InRange(0.8f, 2.9f), "Идёт следом, но не встаёт на ту же клетку");
        });
        await Turn("""{"do":"stop"}""");
        await Until(() => Remembers("do", "stop"), "остановка");
        await Server.WaitPost(() => _xform.SetCoordinates(_owner, At(-2, -6)));
        await RunSeconds(3);
        await Server.WaitAssertion(() => Assert.That(BotTo(_owner), Is.GreaterThan(2.5f), "После stop не должен идти следом"));
        await Finish();
    }

    [Test]
    public async Task HandlesItemsOffersAndDoors()
    {
        await Setup();
        EntityUid mug = default, door = default, pen = default;
        await Server.WaitPost(() =>
        {
            mug = Spawn("DrinkMug", 2, 1);
            door = Spawn("AirlockCommandGlassLocked", 0, 5);
            _power.SetNeedsPower(door, false);
        });
        await RunTicksSync(30);

        await Turn("""{"do":"take","target":"i1"}""");
        await Until(() => _hands.IsHolding(_bot, mug), "взять кружку");

        // The player accepts the offer.
        await Turn("""{"do":"give","target":"p1"}""");
        await Until(() => SEntMan.TryGetComponent<OfferReceiverComponent>(_owner, out var o) && o.Offerer == _bot, "предложение");
        await Server.WaitAssertion(() => Assert.That(_offers.TryAcceptOffer(_owner, _bot)));
        await Until(() => _hands.IsHolding(_owner, mug) && Remembers("event", "берёт у тебя"), "передача");

        // And offers it back.
        await Server.WaitAssertion(() =>
        {
            _script.Enqueue("""{"actions":[{"do":"take","target":"i1"},{"do":"drop"}]}""");
            _xform.SetCoordinates(_owner, _xform.GetMoverCoordinates(_bot).Offset(new Vector2(0.8f, 0)));
            Assert.That(_hands.IsHolding(_owner, mug, out var hand));
            _hands.TrySetActiveHand(_owner, hand);
            Assert.That(_offers.TryToggleOfferMode(_owner) && _offers.TryOfferTo(_owner, _bot));
        });
        await Until(() => Remembers("do", "drop"), "принять и положить");
        await Server.WaitAssertion(() =>
        {
            Assert.That(Remembers("event", "протягивает тебе"));
            Assert.That(_hands.IsHolding(_bot, mug), Is.False);
            Assert.That(_hands.IsHolding(_owner, mug), Is.False);
        });

        // Failure is reported and later lines, written as if it had worked, are not said.
        await Turn("""{"do":"give","target":"p1"},{"do":"say","text":"Вот, держи."}""");
        await Until(() => Remembers("fail", "в руках пусто"), "сообщение о неудаче");
        await Server.WaitAssertion(() => Assert.That(Remembers("say", "держи"), Is.False));
        var before = _requests.Count;
        await RunSeconds(4);
        await Server.WaitAssertion(() =>
        {
            Assert.That(_requests, Has.Count.LessThanOrEqualTo(before + 1), "Не больше одной реакции на неудачу");
            Assert.That(_requests[^1], Does.Contain("не вышло"));
        });

        // No access for a passenger: the door must stay closed.
        await Server.WaitPost(() =>
        {
            _xform.SetCoordinates(_bot, At(0, 2));
            _xform.SetCoordinates(_owner, At(1, 2));
        });
        await Turn("""{"do":"open","target":"d1"}""");
        await Until(() => Remembers("fail", "нет доступа"), "отказ двери");
        await Server.WaitPost(() =>
        {
            Assert.That(SEntMan.GetComponent<DoorComponent>(door).State, Is.EqualTo(DoorState.Closed));
            SEntMan.DeleteEntity(door);
            door = Spawn("AirlockGlass", 0, 5);
            _power.SetNeedsPower(door, false);
            pen = Spawn("Pen", 1, 1);
        });
        await RunTicksSync(30);
        await Turn("""{"do":"open","target":"d1"}""");
        await Until(() => Remembers("do", "open") , "открыть дверь: " + pen);
        await Finish();
    }

    [Test]
    public async Task ReactsToTouchPainAndInterruption()
    {
        await Setup();
        await Server.WaitPost(() => _xform.SetCoordinates(_owner, _xform.GetMoverCoordinates(_bot).Offset(new Vector2(0.7f, 0))));
        await RunTicksSync(5);
        await Server.WaitPost(() =>
        {
            _script.Enqueue("""{"actions":[{"do":"touch","target":"p1","text":"обнять"},{"do":"touch","target":"p1","text":"погладить"}]}""");
            _interaction.InteractHand(_owner, _bot);
        });
        await Until(() => Remembers("event", "обнимает тебя"), "объятие замечено");
        await Until(() => Remembers("do", "погладить"), "ответные прикосновения");

        // A new line stops the rest of a long speech and the character knows it.
        await Turn("""{"do":"say","text":"Первая фраза."},{"do":"wait","seconds":15},{"do":"wait","seconds":15},{"do":"wait","seconds":15},{"do":"wait","seconds":15},{"do":"say","text":"Последняя фраза."}""");
        await Until(() => Remembers("say", "Первая фраза"), "начало речи");
        await Server.WaitAssertion(() =>
        {
            Say("Погоди!");
            Assert.That(Remembers("fail", "Последняя фраза"), Dump());
            Assert.That(Remembers("say", "Последняя фраза"), Is.False);
        });
        await RunSeconds(3);

        // Pressing the client side "laugh" emote is visible too.
        await Server.WaitPost(() => _chat.TryEmoteWithChat(_owner, "Laugh"));
        await Until(() => Events.Any(e => e.Actor == "user" && e.Kind == "me"), "эмоция из колеса");
        await Finish();
    }

    [Test]
    public async Task StaysSilentWithoutPlayer()
    {
        await Setup(s =>
        {
            s.Autonomy = "autonomous";
            s.AutonomousSeconds = 30;
            s.IdleActions = true;
        });
        await Server.WaitPost(() =>
        {
            Say("Я сейчас вернусь");
            _xform.SetCoordinates(_owner, At(60, 60));
        });
        await RunSeconds(35);
        await Server.WaitAssertion(() => Assert.That(_requests, Is.Empty, "Игрок ушёл, а запросы идут"));

        // Limits stop requests even when the player is near.
        await Server.WaitPost(() =>
        {
            _xform.SetCoordinates(_owner, _xform.GetMoverCoordinates(_bot).Offset(new Vector2(1, 0)));
            Say("Я вернулся");
        });
        await Until(() => _requests.Count == 1, "ответ после возвращения");
        await Finish();
    }
}
