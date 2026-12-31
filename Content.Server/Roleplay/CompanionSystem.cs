// SPDX-License-Identifier: GPL-3.0-only
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Content.Server.Chat.Systems;
using Content.Server.NPC.Systems;
using Content.Shared.Audio;
using Content.Shared.Body;
using Content.Shared.Chat;
using Content.Shared.Examine;
using Content.Shared.GameTicking;
using Content.Shared.Ghost.Components;
using Content.Shared.Humanoid;
using Content.Shared.Interaction;
using Content.Shared.Mobs.Systems;
using Content.Shared.NPC;
using Content.Shared.Nutrition.Components;
using Content.Shared.Preferences;
using Robust.Shared.Containers;
using Robust.Shared.Enums;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Content.Server.Roleplay;

[RegisterComponent]
public sealed partial class RoleplayCompanionComponent : Component { }

/// <summary>One opt-in, private conversation per local server. Only this system touches ECS state.</summary>
public sealed partial class CompanionSystem : EntitySystem
{
    [Dependency] private IGameTiming _clock = default!;
    [Dependency] private ChatSystem _chat = default!;
    [Dependency] private MobStateSystem _mobs = default!;
    [Dependency] private MetaDataSystem _meta = default!;
    [Dependency] private HumanoidProfileSystem _profiles = default!;
    [Dependency] private SharedVisualBodySystem _body = default!;
    [Dependency] private ExamineSystemShared _examine = default!;
    [Dependency] private SharedSoundInsulationSystem _sound = default!;
    [Dependency] private SharedContainerSystem _containers = default!;
    [Dependency] private NPCSteeringSystem _steer = default!;

    private sealed class Session(EntityUid owner, ICommonSession player, EntityUid bot,
        CompanionCard card, CompanionApi? api)
    {
        public readonly EntityUid Owner = owner;
        public readonly ICommonSession Player = player;
        public readonly EntityUid Bot = bot;
        public readonly CompanionCard Card = card;
        public readonly CompanionApi? Api = api;
        public readonly Dialogue Chat = new(card);
        public readonly CancellationTokenSource Cancel = new();
        public readonly Queue<Step> Steps = new();
        public readonly Dictionary<string, EntityUid> Targets = new();
        public Task<Step[]>? Request;
        public TimeSpan NextStep;
        public TimeSpan? WalkingUntil;
        public EntityUid? Held;
        public string State = "Жду реплику или /me";
    }

    private Session? _active;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<PlayerLocalLine>(OnLine);
        SubscribeLocalEvent<RoleplayCompanionComponent, InteractHandEvent>(OnTouch);
        SubscribeLocalEvent<GameRunLevelChangedEvent>(ev =>
        {
            if (ev.New == GameRunLevel.PreRoundLobby)
                Stop();
        });
    }

    public override void Shutdown()
    {
        Stop(false);
        base.Shutdown();
    }

    public string Start(EntityUid owner, bool demo)
    {
        if (_active != null)
            return "Уже запущено. Сначала companion stop.";
        if (!TryComp<ActorComponent>(owner, out var actor) || !_mobs.IsAlive(owner) ||
            HasComp<GhostComponent>(owner) || _containers.IsEntityOrParentInContainer(owner))
            return "Нужен живой персонаж вне контейнера.";

        CompanionCard card;
        CompanionApi? api;
        try
        {
            var path = Environment.GetEnvironmentVariable("WEGA_RP_CARD");
            card = string.IsNullOrWhiteSpace(path) ? new CompanionCard() :
                new FileInfo(path).Length <= 65536 ? CompanionCard.Parse(File.ReadAllText(path)) :
                throw new InvalidDataException();
            api = demo ? null : new CompanionApi(
                Environment.GetEnvironmentVariable("WEGA_RP_URL"),
                Environment.GetEnvironmentVariable("WEGA_RP_MODEL"),
                Environment.GetEnvironmentVariable("WEGA_RP_KEY"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or JsonException or NotSupportedException)
        {
            return "Проверь WEGA_RP_CARD, WEGA_RP_URL и WEGA_RP_MODEL. Для проверки без API набери companion demo.";
        }

        var bot = SpawnAtPosition("MobCivilian", Transform(owner).Coordinates);
        _active = new Session(owner, actor.PlayerSession, bot, card, api);
        var sex = card.Male ? Sex.Male : Sex.Female;
        var profile = HumanoidCharacterProfile.DefaultWithSpecies(sex: sex).WithName(card.Name)
            .WithGender(card.Male ? Gender.Male : Gender.Female).WithAge(28);
        profile.Voice = card.Male ? "MaleHuman" : "FemaleHuman";
        profile.TTSVoice = HumanoidProfileSystem.DefaultSexVoice[sex];
        _body.ApplyProfileTo(bot, profile);
        _profiles.ApplyProfileTo(bot, profile);
        _meta.SetEntityName(bot, card.Name);
        RemComp<SatiationComponent>(bot);
        EnsureComp<ActiveNPCComponent>(bot);
        EnsureComp<RoleplayCompanionComponent>(bot);
        return $"{card.Name} рядом. " + (demo ? "Демо без сети." : "API включён для твоих реплик.") +
            " Скажи что-нибудь или напиши /me кивает.";
    }

    public EntityUid? CurrentBot => _active?.Bot;
    public int TurnCount => _active?.Chat.Requests ?? 0;
    public int MemoryCount => _active?.Chat.Count ?? 0;

    public string Status() => _active is not { } s ? "Сеанс не запущен." :
        $"{s.Card.Name} ({(s.Api == null ? "демо" : "API")}) · {s.State} · " +
        $"ходов {s.Chat.Requests}, событий в памяти {s.Chat.Count}/12.";

    public void Stop(bool removeBody = true)
    {
        if (_active is not { } s)
            return;
        _active = null;
        s.Cancel.Cancel();
        s.Cancel.Dispose();
        if (!removeBody || TerminatingOrDeleted(s.Bot))
            return;
        StopWalking(s);
        // Never delete a body possessed by a player. Return picked-up items before despawning.
        if (HasComp<ActorComponent>(s.Bot))
        {
            RemComp<RoleplayCompanionComponent>(s.Bot);
            RemComp<ActiveNPCComponent>(s.Bot);
            return;
        }
        if (s.Held is { } held && !TerminatingOrDeleted(held) && _hands.GetActiveItem(s.Bot) == held)
            _hands.TryDrop(s.Bot, held, checkActionBlocker: false);
        QueueDel(s.Bot);
    }

    private bool Connected(Session s) =>
        !TerminatingOrDeleted(s.Owner) && !TerminatingOrDeleted(s.Bot) &&
        s.Player.AttachedEntity == s.Owner && TryComp<ActorComponent>(s.Owner, out var actor) &&
        actor.PlayerSession == s.Player && !HasComp<ActorComponent>(s.Bot) &&
        HasComp<RoleplayCompanionComponent>(s.Bot);

    private bool CanConverse(Session s) => _mobs.IsAlive(s.Bot) && _mobs.IsAlive(s.Owner) &&
        !HasComp<GhostComponent>(s.Owner) && !_containers.IsEntityOrParentInContainer(s.Bot) &&
        _examine.GetExaminerRange(s.Bot) > ExamineSystemShared.CritExamineRange &&
        Visible(s.Bot, s.Owner, 6f);

    private bool Visible(EntityUid bot, EntityUid other, float range) =>
        !TerminatingOrDeleted(other) && !_containers.IsEntityOrParentInContainer(other) &&
        Transform(bot).MapID == Transform(other).MapID &&
        _examine.InRangeUnOccluded(bot, other, MathF.Min(range, _examine.GetExaminerRange(bot)));

    private void OnLine(PlayerLocalLine ev)
    {
        if (_active is not { } s || ev.Speaker != s.Owner || !Connected(s) || !CanConverse(s))
            return;
        if (ev.Kind == InGameICChatType.Speak && _sound.GetSoundInsulation(s.Owner, s.Bot) > 0.1f)
            return;
        s.Chat.Input(_clock.CurTime, ev.Kind == InGameICChatType.Emote ? "me" : "say", ev.Message);
        s.State = "Собираю сообщения";
    }

    private void OnTouch(EntityUid uid, RoleplayCompanionComponent component, InteractHandEvent ev)
    {
        if (_active is { } s && uid == s.Bot && ev.User == s.Owner && Connected(s) && CanConverse(s))
            s.Chat.Input(_clock.CurTime, "touch", "Собеседник касается тебя рукой.");
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        if (_active is not { } s)
            return;
        if (!Connected(s) || _mobs.IsDead(s.Bot) || _mobs.IsDead(s.Owner))
        {
            Stop();
            return;
        }

        var now = _clock.CurTime;
        if (s.Request is { } task)
        {
            if (!task.IsCompleted)
                return;
            s.Request = null;
            if (!task.IsCompletedSuccessfully)
            {
                var cause = task.Exception?.GetBaseException();
                s.State = cause is HttpRequestException http ? $"Ошибка HTTP {http.StatusCode}" :
                    task.IsCanceled ? "Запрос отменён или истекло время ожидания" : "Некорректный ответ API";
                Log.Warning($"Companion: {s.State}. Cooldown 30s.");
                s.Chat.Backoff(now);
                return;
            }
            if (!CanConverse(s))
            {
                s.Chat.LeaveScene();
                s.State = "Собеседник недоступен";
                return;
            }
            if (!s.Chat.Pending)
            {
                foreach (var step in task.GetAwaiter().GetResult())
                    s.Steps.Enqueue(step);
                s.State = s.Steps.Count == 0 ? "Молчит" : "Выполняю действия";
            }
        }

        if (s.Steps.Count > 0)
        {
            if (now >= s.NextStep)
                ExecuteNext(s, now);
            return;
        }
        if (!s.Chat.Ready(now))
            return;
        if (!CanConverse(s))
        {
            s.State = "Собеседник недоступен";
            s.Chat.LeaveScene();
            return;
        }

        var scene = Observe(s);
        var turn = s.Chat.Begin(now, scene);
        s.State = "Ожидаю ответ";
        if (s.Api == null)
            s.Request = Task.FromResult(CompanionApi.Demo(s.Chat.LastInput, turn.Idle, scene, s.Chat.LastText));
        else
            s.Request = s.Api.Respond(turn.System, turn.User, scene, s.Cancel.Token);
    }
}
