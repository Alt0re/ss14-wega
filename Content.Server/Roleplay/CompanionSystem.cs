// SPDX-License-Identifier: GPL-3.0-only
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Content.Server.Chat.Systems;
using Content.Server.NPC.Systems;
using Content.Shared.Body;
using Content.Shared.GameTicking;
using Content.Shared.Ghost.Components;
using Content.Shared.Humanoid;
using Content.Shared.IdentityManagement;
using Content.Shared.Mind.Components;
using Content.Shared.Mobs.Systems;
using Content.Shared.NPC;
using Content.Shared.Nutrition.Components;
using Content.Shared.Preferences;
using Content.Shared.Roles;
using Content.Shared.SSDIndicator;
using Content.Shared.Station;
using Content.Shared.Station.Systems;
using Robust.Server.Player;
using Robust.Shared.Containers;
using Robust.Shared.ContentPack;
using Robust.Shared.Enums;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Content.Server.Roleplay;

/// <summary>Marks the body controlled by the companion.</summary>
[RegisterComponent]
public sealed partial class RoleplayCompanionComponent : Component;

/// <summary>Marks the player character the companion is talking to, so its visible actions can be noticed.</summary>
[RegisterComponent]
public sealed partial class CompanionPartnerComponent : Component;

/// <summary>
/// Connects one AI character to the game. All entity access happens here on the game thread;
/// requests run in the background and are only polled.
/// </summary>
public sealed partial class CompanionSystem : EntitySystem
{
    public const int MaxImport = 12 * 1024 * 1024;

    [Dependency] private IGameTiming _clock = default!;
    [Dependency] private IPlayerManager _players = default!;
    [Dependency] private IPrototypeManager _prototypes = default!;
    [Dependency] private IResourceManager _resources = default!;
    [Dependency] private IRobustRandom _random = default!;
    [Dependency] private ChatSystem _chat = default!;
    [Dependency] private MobStateSystem _mobs = default!;
    [Dependency] private MetaDataSystem _meta = default!;
    [Dependency] private SharedContainerSystem _containers = default!;
    [Dependency] private NPCSteeringSystem _steer = default!;
    [Dependency] private StationSpawningSystem _spawning = default!;
    [Dependency] private StationSystem _station = default!;

    private sealed class Session
    {
        public required NetUserId User;
        public required EntityUid Bot;
        public required Conversation Mind;
        public required CharacterCard Card;
        public required CompanionSettings Settings;
        public required ILlmProvider Provider;
        public required string SaveId;
        public required string Species;
        public required string CharacterId;
        public required string PersonaId;
        public required string Scenario;
        public required bool Mock;
        public bool Reload;
        public readonly CancellationTokenSource Cancel = new();
        public readonly Queue<Step> Steps = new();
        public readonly Dictionary<string, EntityUid> Targets = new();
        public EntityUid? Partner;
        public Turn? Turn;
        public Task<LlmResult>? Request;
        public TimeSpan NextStep;
        public TimeSpan NextIdle;
        public TimeSpan NextSave;
        public TimeSpan NextPain;
        public string State = "Ждёт";
        public string LastError = "";
        public string LastReply = "";
        public readonly List<string> Notes = [];

        // Body, see CompanionSystem.Actions
        public SceneView Scene = SceneView.Empty;
        public bool IdleSteps;
        public bool Spoke;
        public bool FailureAnswered;
        public int IdleGestures;
        public string LastGesture = "";
        public EntityUid? Following;
        public EntityCoordinates? WalkSpot;
        public TimeSpan WalkUntil;
        public bool Walking;
        public TimeSpan NextFollow;
        public TimeSpan? WalkRetry;
        public bool WalkRetried;
        public int SpotTries;
        public EntityCoordinates LastSpot;
        public TimeSpan? StandUntil;
        public EntityUid? Offered;
        public EntityUid? OfferedTo;
        public EntityUid? Incoming;
        public TimeSpan OfferUntil;
        public readonly HashSet<EntityUid> Carried = [];

        // Senses, see CompanionSystem.Perception
        public TimeSpan NextTouch;
        public TimeSpan NextGlance;
        public (EntityUid, GameTick) LastTypedEmote;
        public (string Text, TimeSpan Until) LastWheelEmote;
        public readonly List<(string Text, GameTick Tick)> WheelEmotes = [];
    }

    private Session? _active;
    private CompanionStorage _storage = default!;
    private MemoryStore? _memories;
    private readonly UsageTracker _usage = new();
    private readonly TokenEstimator _tokens = new();
    private CompanionSettings _settings = new();
    private CompanionSelection _selection = new();
    private bool _usageDirty;

    /// <summary>Tests replace the network with a script.</summary>
    internal Func<CompanionSettings, ILlmProvider>? ProviderOverride;

    public override void Initialize()
    {
        base.Initialize();
        _storage = new CompanionStorage(_resources.UserData);
        _settings = _storage.Load("settings.json", CompanionSettings.FromJson, () => new CompanionSettings(), Log);
        _selection = _storage.Load("selection.json",
            t => JsonSerializer.Deserialize<CompanionSelection>(t, CompanionJson.Options) ?? new CompanionSelection(),
            () => new CompanionSelection(), Log);
        _storage.Load("usage.json", t =>
        {
            _usage.Load(t);
            return true;
        }, () => false, Log);
        try
        {
            if (!_selection.Seeded)
            {
                _storage.Seed(_resources, _selection);
                SaveSelection();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"Companion: не удалось подготовить папку данных: {e.Message}");
        }

        InitializePerception();
        SubscribeLocalEvent<RoundRestartCleanupEvent>(_ => Stop("Раунд завершён"));
    }

    public override void Shutdown()
    {
        Stop("Сервер остановлен", removeBody: false);
        FlushUsage();
        _memories?.Dispose();
        _memories = null;
        base.Shutdown();
    }

    private void SaveSelection() => _storage.Save("selection.json", JsonSerializer.Serialize(_selection, CompanionJson.Pretty));

    private void FlushUsage()
    {
        if (!_usageDirty)
            return;
        _usageDirty = false;
        try
        {
            _storage.Save("usage.json", _usage.ToJson());
        }
        catch (IOException e)
        {
            Log.Warning($"Companion: статистика не сохранена: {e.Message}");
        }
    }

    /// <summary>Opened on first use: most servers never need it.</summary>
    private MemoryStore? Memories()
    {
        if (_memories != null)
            return _memories;
        try
        {
            return _memories = new MemoryStore(_storage.DiskPath == null ? ":memory:" : Path.Combine(_storage.DiskPath, "memory.db"));
        }
        catch (Microsoft.Data.Sqlite.SqliteException e)
        {
            Log.Error($"Companion: база воспоминаний недоступна: {e.Message}");
            return null;
        }
    }

    private ILlmProvider CreateProvider(CompanionSettings settings)
    {
        if (ProviderOverride != null)
            return ProviderOverride(settings);
        return settings.Provider == "mock"
            ? new MockLlmProvider { Delay = TimeSpan.FromSeconds(0.4) }
            : new HttpLlmProvider(settings, _storage.Secrets.Load());
    }

    // ---- Life cycle --------------------------------------------------------------------------------------------

    internal string Start(ICommonSession player, bool mock = false)
    {
        if (_active != null)
            return "Персонаж уже вызван. Сначала убери его.";
        if (player.AttachedEntity is not { } owner || !_mobs.IsAlive(owner) || HasComp<GhostComponent>(owner) ||
            _containers.IsEntityOrParentInContainer(owner))
            return "Нужно быть в раунде живым персонажем и не внутри контейнера.";

        var settings = _settings.Clone();
        if (mock)
            settings.Provider = "mock";
        CharacterCard card;
        Persona persona;
        List<Lorebook> books;
        ILlmProvider provider;
        ConversationState? saved = null;
        string saveId;
        try
        {
            if (!_storage.Exists(CompanionStorage.Characters, _selection.Character))
                return "Не выбран персонаж. Открой панель и выбери или импортируй карточку.";
            card = ReadCard(_selection.Character);
            persona = _storage.Exists(CompanionStorage.Personas, _selection.Persona) ? ReadPersona(_selection.Persona) : new Persona();
            if (persona.Name.Length == 0)
                persona.Name = Name(owner);
            books = SelectedBooks();
            saveId = SaveId(card, persona.Name);
            if (settings.Resume && _storage.Read(CompanionStorage.Sessions, saveId) is { } state)
                saved = ConversationState.Parse(state);
            provider = CreateProvider(settings);
        }
        catch (LlmException e)
        {
            return e.Message + " Открой раздел «Настройки» → «Нейросеть».";
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or IOException)
        {
            return $"Не удалось загрузить данные: {e.Message}";
        }

        var profile = LoadBody(card, player);
        var bot = SpawnBody(card, profile, owner, settings);
        var mind = new Conversation(card, persona, books, settings, Memories(), _selection.Scenario, profile.Species,
            _tokens, new System.Random(_random.Next()), _clock.CurTime);
        if (saved != null)
        {
            mind.Import(saved);
            mind.Notice(_clock.CurTime, "Прошло время, вы снова встретились.");
        }

        _usage.ResetSession();
        _active = new Session
        {
            User = player.UserId,
            Bot = bot,
            Mind = mind,
            Card = card,
            Settings = settings,
            Provider = provider,
            SaveId = saveId,
            Species = profile.Species,
            CharacterId = _selection.Character,
            PersonaId = _selection.Persona,
            Scenario = _selection.Scenario,
            Mock = mock,
            NextIdle = _clock.CurTime + TimeSpan.FromSeconds(20),
            NextSave = _clock.CurTime + TimeSpan.FromMinutes(1),
        };
        SetPartner(_active, owner);
        if (settings.Greeting && saved == null)
        {
            Enqueue(_active, mind.Greeting());
            _active.NextStep = _clock.CurTime + TimeSpan.FromSeconds(1);
        }

        Log.Info($"Companion started: {provider.Name}");
        return $"{card.DisplayName} рядом. Провайдер: {provider.Name}." + (saved != null ? " Прошлая сцена восстановлена." : "");
    }

    private List<Lorebook> SelectedBooks()
    {
        var books = new List<Lorebook>();
        foreach (var id in _selection.Lorebooks)
        {
            if (_storage.Read(CompanionStorage.Lorebooks, id) is { } json)
                books.Add(Lorebook.Parse(json, id));
        }

        return books;
    }

    private string SaveId(CharacterCard card, string player) => CompanionStorage.Id($"{card.Name}-{player}-{_selection.Scenario}");

    /// <summary>Edits made in the panel reach the running character between two turns.</summary>
    private void Reload()
    {
        if (_active is { } s)
            s.Reload = true;
    }

    private void ApplyReload(Session s)
    {
        s.Reload = false;
        try
        {
            var settings = _settings.Clone();
            if (s.Mock)
                settings.Provider = "mock";
            var card = _storage.Exists(CompanionStorage.Characters, s.CharacterId) ? ReadCard(s.CharacterId) : s.Card;
            var persona = _storage.Exists(CompanionStorage.Personas, s.PersonaId) ? ReadPersona(s.PersonaId) : new Persona();
            // Renaming would silently switch to other memories, so names stay until the next call.
            card.Name = s.Card.Name;
            card.Nickname = s.Card.Nickname;
            persona.Name = s.Mind.User;
            var provider = CreateProvider(settings);
            var mind = new Conversation(card, persona, SelectedBooks(), settings, Memories(), s.Scenario, s.Species, _tokens,
                new System.Random(_random.Next()), _clock.CurTime);
            mind.Import(s.Mind.Export());
            // A pause caused by a wrong key or address is over once they were changed.
            if (s.Mind.Paused is { } paused && s.LastError.Length == 0)
                mind.Pause(paused);
            if (s.Mind.Pending)
                mind.React(_clock.CurTime);
            s.Mind = mind;
            s.Card = card;
            s.Settings = settings;
            s.Provider = provider;
            s.LastError = "";
        }
        catch (Exception e) when (e is LlmException or InvalidDataException or JsonException or IOException)
        {
            s.LastError = e.Message;
            s.Mind.Pause(e.Message);
        }
    }

    private EntityUid SpawnBody(CharacterCard card, HumanoidCharacterProfile profile, EntityUid owner, CompanionSettings settings)
    {
        ProtoId<JobPrototype>? job = _prototypes.TryIndex<JobPrototype>(card.Job, out var proto) && proto.JobEntity == null
            ? card.Job : "Passenger";
        var bot = _spawning.SpawnPlayerMob(FreeSpot(owner), job, profile, _station.GetOwningStation(owner));
        EnsureComp<RoleplayCompanionComponent>(bot);
        EnsureComp<ActiveNPCComponent>(bot);
        // Without a player the game marks the body as disconnected and puts it to sleep forever after ten minutes.
        RemComp<SSDIndicatorComponent>(bot);
        RemComp<MindExaminableComponent>(bot);
        if (settings.DisableNeeds)
            RemComp<SatiationComponent>(bot);
        return bot;
    }

    private HumanoidCharacterProfile LoadBody(CharacterCard card, ICommonSession player)
    {
        if (card.Body.Length > 0)
        {
            try
            {
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(card.Body));
                return HumanoidCharacterProfile.FromStream(stream, player).WithName(card.Name);
            }
            catch (Exception e)
            {
                // The profile reader throws many different exceptions on damaged or outdated data.
                Log.Warning($"Companion: внешность не прочитана ({e.GetType().Name}), взято стандартное тело.");
            }
        }

        var sex = card.Male ? Sex.Male : Sex.Female;
        var profile = HumanoidCharacterProfile.DefaultWithSpecies(sex: sex).WithName(card.Name)
            .WithGender(card.Male ? Gender.Male : Gender.Female).WithAge(card.Age);
        profile.Voice = card.Male ? "MaleHuman" : "FemaleHuman";
        profile.TTSVoice = HumanoidProfileSystem.DefaultSexVoice[sex];
        return profile;
    }

    public string Stop(string reason = "Убран", bool removeBody = true)
    {
        if (_active is not { } s)
            return "Персонаж не вызван.";
        SaveSession(s);
        _active = null;
        s.Cancel.Cancel();
        s.Cancel.Dispose();
        FlushUsage();
        if (s.Partner is { } partner)
            RemComp<CompanionPartnerComponent>(partner);
        if (removeBody && !TerminatingOrDeleted(s.Bot))
        {
            StopWalking(s);
            RemComp<RoleplayCompanionComponent>(s.Bot);
            RemComp<ActiveNPCComponent>(s.Bot);
            // Never delete a body possessed by a player, and give back whatever was picked up.
            if (!HasComp<ActorComponent>(s.Bot))
            {
                foreach (var item in s.Carried.Where(i => !TerminatingOrDeleted(i) && _hands.IsHolding(s.Bot, i)))
                    _hands.TryDrop(s.Bot, item, checkActionBlocker: false);
                QueueDel(s.Bot);
            }
        }

        return $"{s.Card.DisplayName}: {reason.ToLowerInvariant()}. Сцена сохранена.";
    }

    private void SaveSession(Session s)
    {
        s.NextSave = _clock.CurTime + TimeSpan.FromMinutes(1);
        try
        {
            _storage.Write(CompanionStorage.Sessions, s.SaveId, s.Mind.Export().ToJson());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"Companion: сцена не сохранена: {e.Message}");
        }
    }

    public EntityUid? CurrentBot => _active?.Bot;
    internal Conversation? CurrentMind => _active?.Mind;
    internal string CurrentState => _active?.State ?? "";
    internal UsageTracker Usage => _usage;
    internal CompanionSettings Settings => _settings;
    internal CompanionStorage Storage => _storage;
    internal CompanionSelection Selection => _selection;

    // ---- Main loop ---------------------------------------------------------------------------------------------

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        UpdatePanels();
        if (_active is not { } s)
            return;
        if (TerminatingOrDeleted(s.Bot) || HasComp<ActorComponent>(s.Bot))
        {
            Stop("Тело больше не доступно");
            return;
        }

        var now = _clock.CurTime;
        RefreshPartner(s);
        if (now >= s.NextSave)
        {
            SaveSession(s);
            FlushUsage();
        }

        if (!_mobs.IsAlive(s.Bot))
        {
            Interrupt(s, silent: true);
            s.State = "Без сознания";
        }

        PollRequest(s, now);
        if (!_mobs.IsAlive(s.Bot))
            return;

        FlushEmotes(s);
        UpdateOffer(s, now);
        if (s.Steps.Count > 0)
        {
            if (now >= s.NextStep)
                ExecuteNext(s, now);
            return;
        }

        UpdateFollow(s);
        if (s.Request != null)
            return;
        if (s.Reload && (!s.Mind.Pending || s.Mind.Paused != null))
            ApplyReload(s);

        var present = IsPresent(s, needSight: !s.Mind.Pending);
        if (s.Mind.Ready(now, present))
            Think(s, now);
        else if (present && !s.Mind.Pending)
            Idle(s, now);

        if (s.Request == null && s.Steps.Count == 0)
            s.State = s.Mind.Paused is { } paused ? $"Пауза: {paused}" : present ? "Ждёт" : "Рядом никого, запросы не отправляются";
    }

    private void RefreshPartner(Session s)
    {
        EntityUid? current = _players.TryGetSessionById(s.User, out var player) && player.Status == SessionStatus.InGame
            ? player.AttachedEntity : null;
        if (current != s.Partner)
            SetPartner(s, current);
    }

    private void SetPartner(Session s, EntityUid? partner)
    {
        if (s.Partner is { } old && !TerminatingOrDeleted(old))
            RemComp<CompanionPartnerComponent>(old);
        s.Partner = partner;
        if (partner is { } uid)
            EnsureComp<CompanionPartnerComponent>(uid);
    }

    private void Think(Session s, TimeSpan now)
    {
        var utc = DateTime.UtcNow;
        if (_usage.Blocked(s.Settings, utc) is { } limit)
        {
            s.Mind.Pause(limit);
            s.LastError = limit;
            return;
        }

        var turn = s.Mind.Begin(now, Observe(s));
        s.Turn = turn;
        s.State = "Думает";
        _usage.Started(utc);
        _usageDirty = true;
        // Task.Run keeps even the synchronous part of the provider away from the game thread.
        var provider = s.Provider;
        var token = s.Cancel.Token;
        s.Request = Task.Run(() => provider.Complete(turn.Request, token), token);
    }

    private void PollRequest(Session s, TimeSpan now)
    {
        if (s.Request is not { IsCompleted: true } task || s.Turn is not { } turn)
            return;
        s.Request = null;
        s.Turn = null;
        var utc = DateTime.UtcNow;
        _usageDirty = true;
        try
        {
            var result = task.GetAwaiter().GetResult();
            _usage.Finished(s.Settings, result.Usage.Reported ? result.Usage : Guess(turn, result), result.Latency, utc);
            s.LastReply = result.Content;
            var reply = s.Mind.Accept(turn, result);
            s.Notes.Clear();
            s.Notes.AddRange(reply.Notes);
            s.LastError = "";
            if (_mobs.IsAlive(s.Bot))
                Enqueue(s, reply.Steps);
            s.NextStep = now;
            s.State = reply.Steps.Count == 0 ? "Молчит" : "Действует";
        }
        catch (LlmException e)
        {
            _usage.Failed(s.Settings, e.Usage, utc);
            var again = s.Mind.Fail(now, turn, e);
            s.LastError = e.Message;
            s.State = e.Message;
            Log.Warning($"Companion: {e.Kind}: {e.Message} {(again ? "Будет повтор." : "")}");
        }
        catch (OperationCanceledException)
        {
            s.State = "Запрос отменён";
        }
        catch (Exception e)
        {
            // A provider bug must not kill the server tick.
            Log.Error($"Companion: неожиданная ошибка провайдера: {e.GetType().Name}");
            s.LastError = "Внутренняя ошибка обращения к провайдеру.";
            s.Mind.Fail(now, turn, new LlmException(LlmError.Server, s.LastError));
        }
    }

    private LlmUsage Guess(Turn turn, LlmResult result) =>
        new(turn.Report.Total, _tokens.Count(result.Content), 0, turn.Report.Total, 0, false);

    internal void ApplySettings(CompanionSettings settings)
    {
        _settings = settings;
        _storage.Save("settings.json", settings.ToJson());
        Reload();
    }

    internal void ResumeRequests()
    {
        if (_active is not { } s)
            return;
        // Limits and a wrong key are the usual reasons for a pause, so take the new values.
        s.Reload = true;
        s.LastError = "";
        s.Mind.Resume();
    }

    internal void PauseRequests() => _active?.Mind.Pause("остановлено вручную");
}
