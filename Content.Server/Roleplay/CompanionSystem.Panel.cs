// SPDX-License-Identifier: GPL-3.0-only
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Content.Shared.Preferences;
using Content.Shared.Roleplay;
using Content.Shared.Roles;

namespace Content.Server.Roleplay;

/// <summary>Server half of the control panel.</summary>
public sealed partial class CompanionSystem
{
    private readonly HashSet<CompanionEui> _panels = [];
    private (CompanionEui Panel, Task<string> Task, CancellationTokenSource Cancel)? _probe;
    private TimeSpan _nextPanelUpdate;
    private string _panelStamp = "";

    internal void AddPanel(CompanionEui panel) => _panels.Add(panel);
    internal void RemovePanel(CompanionEui panel) => _panels.Remove(panel);

    private void UpdatePanels()
    {
        if (_probe is { Task.IsCompleted: true } probe)
        {
            _probe = null;
            var (text, error) = ("", false);
            try
            {
                text = probe.Task.GetAwaiter().GetResult();
            }
            catch (LlmException e)
            {
                (text, error) = (e.Message, true);
            }
            catch (OperationCanceledException)
            {
                (text, error) = ("Сервер не ответил вовремя.", true);
            }

            probe.Cancel.Dispose();
            probe.Panel.Reply(new CompanionPanelReply(PanelOp.TestConnection, "", text, error));
        }

        if (_panels.Count == 0 || _clock.CurTime < _nextPanelUpdate)
            return;
        _nextPanelUpdate = _clock.CurTime + TimeSpan.FromSeconds(1);
        // Resend only what the user can see changing by itself.
        var stamp = $"{_active?.State}|{_active?.LastError}|{_active?.Mind.Paused}|{_usage.Session.Requests}|{_usage.Session.Output}|{_active?.Mind.Mood}|{_active?.Mind.Goal}";
        if (stamp == _panelStamp)
            return;
        _panelStamp = stamp;
        RefreshPanels();
    }

    private void RefreshPanels()
    {
        foreach (var panel in _panels)
            panel.StateDirty();
    }

    // ---- State -------------------------------------------------------------------------------------------------

    internal CompanionPanelState PanelState()
    {
        var s = _active;
        return new CompanionPanelState
        {
            Active = s != null,
            Paused = s?.Mind.Paused != null,
            Status = s == null ? "Персонаж не вызван" : $"{s.Card.DisplayName}: {s.State}",
            Error = s?.LastError ?? "",
            KeyStatus = Environment.GetEnvironmentVariable(SecretStore.EnvironmentVariable) is { Length: > 0 }
                ? $"Ключ взят из переменной {SecretStore.EnvironmentVariable}."
                : _storage.Secrets.Load() != null ? "Ключ сохранён на этом компьютере." : "Ключ не задан.",
            DataFolder = _storage.DiskPath ?? "",
            Mind = s == null ? "" : string.Join("\n", new[]
            {
                s.Mind.Mood.Length > 0 ? "Настроение: " + s.Mind.Mood : "",
                s.Mind.Goal.Length > 0 ? "Намерение: " + s.Mind.Goal : "",
                s.Mind.Relation.Length > 0 ? "Отношение к тебе: " + s.Mind.Relation : "",
            }.Where(t => t.Length > 0)),
            Stats = Stats(),
            Settings = CompanionForms.Settings(_settings),
            Characters = Names(CompanionStorage.Characters, _selection.Character, t => CharacterCard.Parse(t).Name),
            Personas = Names(CompanionStorage.Personas, _selection.Persona, t => Persona.Parse(t).Name),
            Lorebooks = _storage.List(CompanionStorage.Lorebooks)
                .Select(id => new PanelItem(id, id, Active: _selection.Lorebooks.Contains(id))).ToList(),
            Scenarios = _storage.List(CompanionStorage.Scenarios)
                .Select(id => new PanelItem(id, id, Active: id == CompanionStorage.Id(_selection.Scenario) && _selection.Scenario.Length > 0)).ToList(),
            ImportFiles = _storage.ImportFiles().Select(f => new PanelItem(f, f)).ToList(),
            Context = s?.Mind.LastReport is { } report
                ? report.Sections.Where(x => x.Tokens > 0).Select(x => new PanelItem(x.Tokens.ToString(CultureInfo.InvariantCulture), x.Name)).ToList()
                : [],
        };
    }

    private readonly Dictionary<string, (string Text, string Name)> _names = new();

    private List<PanelItem> Names(string folder, string active, Func<string, string> name)
    {
        var result = new List<PanelItem>();
        foreach (var id in _storage.List(folder))
        {
            var text = _storage.Read(folder, id) ?? "";
            if (!_names.TryGetValue(folder + id, out var known) || known.Text != text)
            {
                try
                {
                    known = (text, name(text));
                }
                catch (Exception e) when (e is InvalidDataException or JsonException)
                {
                    known = (text, "(файл повреждён)");
                }

                _names[folder + id] = known;
            }

            result.Add(new PanelItem(id, known.Name.Length > 0 ? known.Name : id, id, id == active));
        }

        return result;
    }

    private string Stats()
    {
        static string Line(string title, UsageTotals t)
        {
            var cached = t.CacheHit + t.CacheMiss == 0 ? 0 : 100.0 * t.CacheHit / (t.CacheHit + t.CacheMiss);
            var each = Math.Max(1, t.Requests - t.Failures);
            return string.Create(CultureInfo.InvariantCulture, $"""
                {title}
                  Запросов: {t.Requests}, из них с ошибкой: {t.Failures}
                  Входных токенов: {t.Input:N0}, в среднем {t.Input / each:N0} на запрос
                  Ответных токенов: {t.Output:N0}, в среднем {t.Output / each:N0}
                  Кэш: {t.CacheHit:N0} попаданий, {t.CacheMiss:N0} мимо ({cached:0}% из кэша)
                  Средняя задержка: {(t.Timed == 0 ? 0 : t.LatencySeconds / t.Timed):0.0} с
                  Стоимость: ${t.Usd:0.00000}
                """);
        }

        return Line("ЭТА СЕССИЯ", _usage.Session) + "\n\n" + Line("СЕГОДНЯ (UTC)", _usage.Today) + "\n\n" + Line("ЗА ВСЁ ВРЕМЯ", _usage.All) +
            (_usage.Estimated ? "\n\nПровайдер не сообщил расход, поэтому часть чисел — местная оценка." : "") +
            "\n\nСтоимость — расчёт по ценам из настроек. Точную сумму смотри в кабинете провайдера.";
    }

    // ---- Requests ----------------------------------------------------------------------------------------------

    internal void HandlePanel(CompanionEui panel, CompanionPanelRequest r)
    {
        CompanionPanelReply? reply;
        try
        {
            reply = Handle(panel, r);
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or LlmException or FormatException)
        {
            reply = new CompanionPanelReply(r.Op, r.Id, e is JsonException ? "Файл повреждён: это не корректный JSON." : e.Message, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            Log.Warning($"Companion panel: {e.GetType().Name}: {e.Message}");
            reply = new CompanionPanelReply(r.Op, r.Id, "Не удалось записать или прочитать файл на диске.", true);
        }

        if (reply != null)
            panel.Reply(reply);
        RefreshPanels();
    }

    private CompanionPanelReply? Handle(CompanionEui panel, CompanionPanelRequest r)
    {
        CompanionPanelReply Ok(string text = "", string? id = null, List<PanelField>? form = null, List<PanelItem>? items = null) =>
            new(r.Op, id ?? r.Id, text, false, form, items);

        switch (r.Op)
        {
            // Settings
            case PanelOp.SaveSettings:
            {
                var next = _settings.Clone();
                foreach (var (key, value) in r.Fields)
                {
                    if (SettingDef.ByKey.TryGetValue(key, out var def))
                        def.Set(next, value);
                }

                if (next.KeepEvents > next.MaxEvents - 4)
                    throw new InvalidDataException("«Оставлять после сжатия» должно быть хотя бы на 4 меньше максимума событий.");
                if (next.Provider != "mock")
                    HttpLlmProvider.ValidateEndpoint(next.Endpoint);
                ApplySettings(next);
                return Ok("Настройки сохранены.");
            }
            case PanelOp.DeepSeekPreset:
            {
                var next = _settings.Clone();
                next.ApplyPreset("deepseek");
                ApplySettings(next);
                return Ok("Адрес, модель и цены DeepSeek восстановлены.");
            }
            case PanelOp.SaveKey:
                _storage.Secrets.Save(r.Text);
                Reload();
                return Ok("Ключ сохранён на этом компьютере. Обратно в игру он не передаётся.");
            case PanelOp.DeleteKey:
                _storage.Secrets.Delete();
                return Ok("Ключ удалён.");
            case PanelOp.TestConnection:
            {
                if (_settings.Provider == "mock")
                    return Ok("Включён тестовый режим, сеть не нужна.");
                if (_probe != null)
                    return Ok("Проверка уже идёт…");
                var provider = new HttpLlmProvider(_settings, _storage.Secrets.Load());
                var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                _probe = (panel, Task.Run(() => provider.Probe(cancel.Token), cancel.Token), cancel);
                return Ok("Проверяю связь…");
            }

            // Life cycle
            case PanelOp.Start or PanelOp.StartMock:
            {
                var text = Start(panel.Player, r.Op == PanelOp.StartMock);
                return new CompanionPanelReply(r.Op, "", text, _active == null);
            }
            case PanelOp.Stop:
                return Ok(Stop());
            case PanelOp.Pause:
                PauseRequests();
                return Ok("Запросы остановлены. Тело остаётся рядом.");
            case PanelOp.Resume:
                ResumeRequests();
                return Ok("Запросы возобновлены.");
            case PanelOp.ForgetScene:
                return Ok(ForgetScene(panel.Player.AttachedEntity));
            case PanelOp.ResetStats:
                _usage.ResetSession();
                return Ok("Счётчики сессии обнулены.");

            // Import
            case PanelOp.ImportFile:
                return Import(r.Id, r.Data ?? throw new InvalidDataException("Файл пуст."));
            case PanelOp.ImportFromFolder:
                return Import(r.Id, _storage.ReadImport(r.Id));

            // Characters
            case PanelOp.SelectCharacter:
                Require(CompanionStorage.Characters, r.Id);
                _selection.Character = r.Id;
                SaveSelection();
                return Ok(_active != null ? "Выбран. Чтобы сменить персонажа, убери нынешнего и вызови заново." : "Персонаж выбран.");
            case PanelOp.OpenCharacter:
                return Ok(form: CharacterForm().Show(ReadCard(r.Id)));
            case PanelOp.NewCharacter:
            {
                var card = new CharacterCard { Name = "Новый персонаж", FirstMessage = "*оборачивается.* Здравствуй." };
                var id = _storage.FreeId(CompanionStorage.Characters, card.Name);
                _storage.Write(CompanionStorage.Characters, id, card.ToJson());
                return new CompanionPanelReply(PanelOp.OpenCharacter, id, "Создан новый персонаж.", form: CharacterForm().Show(card));
            }
            case PanelOp.SaveCharacter:
            {
                var card = ReadCard(r.Id);
                CharacterForm().Apply(card, r.Fields);
                _storage.Write(CompanionStorage.Characters, r.Id, card.ToJson());
                Reload();
                return Ok("Карточка сохранена.");
            }
            case PanelOp.DeleteCharacter:
                Require(CompanionStorage.Characters, r.Id);
                _storage.Delete(CompanionStorage.Characters, r.Id);
                if (_selection.Character == r.Id)
                    _selection.Character = _storage.List(CompanionStorage.Characters).FirstOrDefault() ?? "";
                SaveSelection();
                return Ok("Карточка удалена. Воспоминания остаются, пока ты их не очистишь.");
            case PanelOp.ExportCharacter:
                return Ok(ReadCard(r.Id).ToJson());
            case PanelOp.OpenBody:
                return Ok(BodyText(LoadBody(ReadCard(r.Id), panel.Player)));
            case PanelOp.SaveBody:
            {
                if (r.Text.Length > 200_000)
                    throw new InvalidDataException("Описание внешности слишком большое.");
                var card = ReadCard(r.Id);
                card.Body = r.Text;
                _storage.Write(CompanionStorage.Characters, r.Id, card.ToJson());
                return Ok("Внешность сохранена и появится при следующем вызове.");
            }

            // Personas
            case PanelOp.SelectPersona:
                if (r.Id.Length > 0)
                    Require(CompanionStorage.Personas, r.Id);
                _selection.Persona = r.Id;
                SaveSelection();
                return Ok("Роль выбрана, действует при следующем вызове персонажа.");
            case PanelOp.OpenPersona:
                return Ok(form: CompanionForms.PersonaForm.Show(ReadPersona(r.Id)));
            case PanelOp.NewPersona:
            {
                var persona = new Persona { Description = "Опиши себя: внешность, занятие, характер." };
                var id = _storage.FreeId(CompanionStorage.Personas, "роль");
                _storage.Write(CompanionStorage.Personas, id, persona.ToJson());
                return new CompanionPanelReply(PanelOp.OpenPersona, id, "Создана новая роль.", form: CompanionForms.PersonaForm.Show(persona));
            }
            case PanelOp.SavePersona:
            {
                var persona = ReadPersona(r.Id);
                CompanionForms.PersonaForm.Apply(persona, r.Fields);
                _storage.Write(CompanionStorage.Personas, r.Id, persona.ToJson());
                Reload();
                return Ok("Роль сохранена.");
            }
            case PanelOp.DeletePersona:
                Require(CompanionStorage.Personas, r.Id);
                _storage.Delete(CompanionStorage.Personas, r.Id);
                if (_selection.Persona == r.Id)
                    _selection.Persona = "";
                SaveSelection();
                return Ok("Роль удалена.");

            // Lorebooks
            case PanelOp.ToggleLorebook:
                Require(CompanionStorage.Lorebooks, r.Id);
                if (!_selection.Lorebooks.Remove(r.Id))
                    _selection.Lorebooks.Add(r.Id);
                SaveSelection();
                Reload();
                return Ok(_selection.Lorebooks.Contains(r.Id) ? "Книга подключена." : "Книга отключена.");
            case PanelOp.OpenLorebook:
                return Ok(items: LoreItems(ReadBook(r.Id)));
            case PanelOp.NewLorebook:
            {
                var id = _storage.FreeId(CompanionStorage.Lorebooks, r.Text.Length > 0 ? r.Text : "мои знания");
                _storage.Write(CompanionStorage.Lorebooks, id, new Lorebook { Name = r.Text.Length > 0 ? r.Text : id }.ToJson());
                _selection.Lorebooks.Add(id);
                SaveSelection();
                return new CompanionPanelReply(PanelOp.OpenLorebook, id, "Книга создана и подключена.", items: []);
            }
            case PanelOp.DeleteLorebook:
                Require(CompanionStorage.Lorebooks, r.Id);
                _storage.Delete(CompanionStorage.Lorebooks, r.Id);
                _selection.Lorebooks.Remove(r.Id);
                SaveSelection();
                Reload();
                return Ok("Книга удалена.");
            case PanelOp.ExportLorebook:
                return Ok(ReadBook(r.Id).ToJson());
            case PanelOp.OpenLore:
            {
                var (_, _, entry) = ReadLore(r.Id);
                return Ok(form: CompanionForms.Lore.Show(entry));
            }
            case PanelOp.NewLore:
            {
                var book = ReadBook(r.Id);
                if (book.Entries.Count >= Lorebook.MaxEntries)
                    throw new InvalidDataException("В книге слишком много записей.");
                var entry = new LoreEntry { Id = book.Entries.Select(e => e.Id).DefaultIfEmpty(0).Max() + 1, Title = "Новая запись" };
                book.Entries.Add(entry);
                _storage.Write(CompanionStorage.Lorebooks, r.Id, book.ToJson());
                return new CompanionPanelReply(PanelOp.OpenLore, $"{r.Id}/{entry.Id}", "", form: CompanionForms.Lore.Show(entry), items: LoreItems(book));
            }
            case PanelOp.SaveLore:
            {
                var (id, book, entry) = ReadLore(r.Id);
                CompanionForms.Lore.Apply(entry, r.Fields);
                _storage.Write(CompanionStorage.Lorebooks, id, book.ToJson());
                Reload();
                var warning = entry is { Constant: false, Keys.Count: 0 } ? " Внимание: без ключей она никогда не сработает." : "";
                return new CompanionPanelReply(PanelOp.OpenLorebook, id, "Запись сохранена." + warning, items: LoreItems(book));
            }
            case PanelOp.DeleteLore:
            {
                var (id, book, entry) = ReadLore(r.Id);
                book.Entries.Remove(entry);
                _storage.Write(CompanionStorage.Lorebooks, id, book.ToJson());
                Reload();
                return new CompanionPanelReply(PanelOp.OpenLorebook, id, "Запись удалена.", items: LoreItems(book));
            }

            // Memory
            case PanelOp.ListMemories:
                return MemoryReply(panel);
            case PanelOp.AddMemory:
                Store().Add(Scope(panel), r.Text);
                return MemoryReply(panel, "Воспоминание добавлено.");
            case PanelOp.SaveMemory or PanelOp.PinMemory:
            {
                var scope = Scope(panel);
                var id = MemoryId(r.Id);
                var old = Store().List(scope).FirstOrDefault(m => m.Id == id) ?? throw new InvalidDataException("Воспоминание не найдено.");
                var pin = r.Op == PanelOp.PinMemory;
                if (!Store().Update(scope, id, pin ? old.Text : r.Text, pin ? !old.Pinned : old.Pinned))
                    throw new InvalidDataException($"Текст должен быть не пустым и не длиннее {MemoryStore.MaxText} символов.");
                return MemoryReply(panel, "Сохранено.");
            }
            case PanelOp.DeleteMemory:
                Store().Delete(Scope(panel), MemoryId(r.Id));
                return MemoryReply(panel, "Воспоминание удалено.");
            case PanelOp.ClearMemories:
                Store().Clear(Scope(panel));
                return MemoryReply(panel, "Долговременная память этой пары очищена.");
            case PanelOp.SaveSummary:
                if (_active == null)
                    throw new InvalidDataException("Резюме можно изменить, когда персонаж вызван.");
                _active.Mind.ReplaceSummaries(r.Text.Split('\n'));
                return MemoryReply(panel, "Резюме сохранено.");

            // Scenarios
            case PanelOp.SaveScenario:
            {
                var name = r.Text.Trim();
                if (name.Length is 0 or > 60)
                    throw new InvalidDataException("Название сценария: от 1 до 60 символов.");
                var id = CompanionStorage.Id(name);
                _selection.Scenario = name;
                _storage.Write(CompanionStorage.Scenarios, id, JsonSerializer.Serialize(new CompanionScenario
                {
                    Name = name, Character = _selection.Character, Persona = _selection.Persona, Lorebooks = _selection.Lorebooks.ToList(),
                    Settings = _settings, State = _active?.Mind.Export() ?? LastState(panel),
                }, CompanionJson.Pretty));
                SaveSelection();
                return Ok("Сценарий сохранён: персонаж, роль, книги, настройки и ход истории. Ключа API в нём нет.", id);
            }
            case PanelOp.LoadScenario:
            {
                if (_active != null)
                    throw new InvalidDataException("Сначала убери персонажа.");
                var scenario = JsonSerializer.Deserialize<CompanionScenario>(Require(CompanionStorage.Scenarios, r.Id), CompanionJson.Options)
                    ?? throw new InvalidDataException("Сценарий пуст.");
                Require(CompanionStorage.Characters, scenario.Character);
                _selection.Character = scenario.Character;
                _selection.Persona = _storage.Exists(CompanionStorage.Personas, scenario.Persona) ? scenario.Persona : "";
                _selection.Lorebooks = scenario.Lorebooks.Where(b => _storage.Exists(CompanionStorage.Lorebooks, b)).ToList();
                _selection.Scenario = scenario.Name;
                ApplySettings(CompanionSettings.FromJson(scenario.Settings.ToJson()));
                SaveSelection();
                if (scenario.State != null)
                    _storage.Write(CompanionStorage.Sessions, SaveId(ReadCard(scenario.Character), PersonaName(panel)), scenario.State.ToJson());
                return Ok("Сценарий загружен. Вызови персонажа, чтобы продолжить.");
            }
            case PanelOp.DeleteScenario:
                Require(CompanionStorage.Scenarios, r.Id);
                _storage.Delete(CompanionStorage.Scenarios, r.Id);
                if (CompanionStorage.Id(_selection.Scenario) == r.Id)
                    _selection.Scenario = "";
                SaveSelection();
                return Ok("Сценарий удалён.");

            case PanelOp.Diagnostics:
                return Ok(Diagnostics());
            default:
                return null;
        }
    }

    // ---- Helpers -----------------------------------------------------------------------------------------------

    private Form<CharacterCard> CharacterForm() => CompanionForms.Character(_prototypes.EnumeratePrototypes<JobPrototype>()
        .Where(j => j is { SetPreference: true, JobEntity: null }).Select(j => new PanelOption(j.ID, j.LocalizedName))
        .Append(new PanelOption("Passenger", Loc.GetString("job-name-passenger"))).DistinctBy(o => o.Id).OrderBy(o => o.Title).ToList());

    private string Require(string folder, string id) =>
        _storage.Read(folder, id) ?? throw new InvalidDataException("Файл не найден. Возможно, его уже удалили.");

    private CharacterCard ReadCard(string id) => CharacterCard.Parse(Require(CompanionStorage.Characters, id));
    private Persona ReadPersona(string id) => Persona.Parse(Require(CompanionStorage.Personas, id));
    private Lorebook ReadBook(string id) => Lorebook.Parse(Require(CompanionStorage.Lorebooks, id), id);

    private (string, Lorebook, LoreEntry) ReadLore(string path)
    {
        var cut = path.LastIndexOf('/');
        if (cut < 1 || !int.TryParse(path[(cut + 1)..], out var number))
            throw new InvalidDataException("Запись не найдена.");
        var book = ReadBook(path[..cut]);
        return (path[..cut], book, book.Entries.FirstOrDefault(e => e.Id == number) ?? throw new InvalidDataException("Запись не найдена."));
    }

    private static List<PanelItem> LoreItems(Lorebook book)
    {
        var titles = Lorebook.Categories.ToDictionary(c => c.Id, c => c.Title);
        var order = Lorebook.Categories.Select(c => c.Id).ToList();
        return book.Entries.OrderBy(e => order.IndexOf(e.Category)).ThenBy(e => e.Title)
            .Select(e => new PanelItem(e.Id.ToString(CultureInfo.InvariantCulture),
                e.Title.Length > 0 ? e.Title : e.Keys.FirstOrDefault() ?? "Без названия", titles.GetValueOrDefault(e.Category, "Прочее"), e.Enabled)).ToList();
    }

    private CompanionPanelReply Import(string name, byte[] data)
    {
        if (data.Length is 0 or > MaxImport)
            throw new InvalidDataException("Файл пуст или слишком большой (до 12 МБ).");
        name = Path.GetFileNameWithoutExtension(name);
        // SillyTavern world info has "entries" at the top level, cards never do.
        if (data[0] is (byte) '{' or 0xEF or (byte) ' ' or (byte) '\n' or (byte) '\r')
        {
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(data).TrimStart('\uFEFF'), new JsonDocumentOptions
            {
                AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip,
            });
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("entries", out _))
            {
                var book = Lorebook.Parse(doc.RootElement.GetRawText(), name);
                var bookId = _storage.FreeId(CompanionStorage.Lorebooks, name.Length > 0 ? name : book.Name);
                _storage.Write(CompanionStorage.Lorebooks, bookId, book.ToJson());
                _selection.Lorebooks.Add(bookId);
                SaveSelection();
                Reload();
                return new CompanionPanelReply(PanelOp.OpenLorebook, bookId, $"Lorebook «{bookId}» добавлен и подключён, записей: {book.Entries.Count}.", items: LoreItems(book));
            }
        }

        var card = CharacterCard.Import(data);
        var id = _storage.FreeId(CompanionStorage.Characters, card.Name);
        _storage.Write(CompanionStorage.Characters, id, card.ToJson());
        if (_active == null)
            _selection.Character = id;
        SaveSelection();
        return new CompanionPanelReply(PanelOp.OpenCharacter, id, $"Карточка «{card.Name}» добавлена." +
            (card.Book is { } own ? $" Встроенный Lorebook: {own.Entries.Count} записей." : ""), form: CharacterForm().Show(card));
    }

    private static long MemoryId(string id) => long.TryParse(id, out var n) ? n : throw new InvalidDataException("Воспоминание не найдено.");
    private MemoryStore Store() => Memories() ?? throw new InvalidDataException("База воспоминаний недоступна.");

    private string PersonaName(CompanionEui panel)
    {
        var name = _storage.Exists(CompanionStorage.Personas, _selection.Persona) ? ReadPersona(_selection.Persona).Name : "";
        return name.Length > 0 ? name : panel.Player.AttachedEntity is { } owner ? Name(owner) : panel.Player.Name;
    }

    private MemoryScope Scope(CompanionEui panel) => _active?.Mind.Scope ??
        Conversation.ScopeOf(ReadCard(_selection.Character), PersonaName(panel), _selection.Scenario);

    private ConversationState? LastState(CompanionEui panel) =>
        _storage.Read(CompanionStorage.Sessions, SaveId(ReadCard(_selection.Character), PersonaName(panel))) is { } json ? ConversationState.Parse(json) : null;

    private static string BodyText(HumanoidCharacterProfile profile)
    {
        using var text = new StringWriter();
        profile.ToDataNode().Write(text);
        return text.ToString();
    }

    private CompanionPanelReply MemoryReply(CompanionEui panel, string text = "")
    {
        var scope = Scope(panel);
        var kinds = MemoryStore.Kinds.ToDictionary(k => k.Id, k => k.Title);
        var items = Store().List(scope).OrderByDescending(m => m.Pinned).ThenByDescending(m => m.Created).Take(300)
            .Select(m => new PanelItem(m.Id.ToString(CultureInfo.InvariantCulture), m.Text,
                $"{kinds.GetValueOrDefault(m.Kind, "Событие")}, {m.Created.ToLocalTime():dd.MM.yyyy}", m.Pinned)).ToList();
        var summary = _active != null ? string.Join('\n', _active.Mind.Summaries) : string.Join('\n', LastState(panel)?.Summaries ?? []);
        var who = $"Помнит: {_active?.Card.Name ?? ReadCard(_selection.Character).Name}. О ком: {PersonaName(panel)}." + (scope.Scenario.Length > 0 ? $" Сценарий: {scope.Scenario}." : "");
        var form = new List<PanelField>
        {
            new("who", "", who, text, PanelFieldKind.Text, "", []),
            new("summary", "", "Сжатое резюме прошедшего", "Входит в каждый запрос. Одна мысль на строку.", PanelFieldKind.LongText, summary, []),
        };
        return new CompanionPanelReply(PanelOp.ListMemories, "", text, form: form, items: items);
    }

    /// <summary>Starts the story over, keeping long-term memories.</summary>
    private string ForgetScene(EntityUid? owner)
    {
        if (_active is { } s)
        {
            if (s.Request != null)
                return "Персонаж сейчас думает, попробуй через пару секунд.";
            Interrupt(s, silent: true);
            s.Mind.Import(new ConversationState());
            SaveSession(s);
            return "Диалог, резюме и настроение начаты заново. Долговременная память сохранена.";
        }

        if (owner == null || !_storage.Exists(CompanionStorage.Characters, _selection.Character))
            return "Нечего забывать.";
        var persona = _storage.Exists(CompanionStorage.Personas, _selection.Persona) ? ReadPersona(_selection.Persona).Name : "";
        _storage.Delete(CompanionStorage.Sessions, SaveId(ReadCard(_selection.Character), persona.Length > 0 ? persona : Name(owner.Value)));
        return "Прошлая сцена забыта. Долговременная память сохранена.";
    }

    /// <summary>The prepared request in readable form. The key is an HTTP header, so it cannot appear here.</summary>
    private string Diagnostics()
    {
        if (_active is not { } s || s.Mind.LastRequest is not { } request || s.Mind.LastReport is not { } report)
            return "Запросов ещё не было. Вызови персонажа и поговори с ним, затем обнови.";
        var text = new StringBuilder();
        text.AppendLine($"Провайдер: {s.Provider.Name}. Оценка входа: {report.Total} токенов из {s.Settings.ContextBudget}. Предел ответа: {request.MaxTokens}.");
        foreach (var warning in report.Warnings.Concat(s.Notes))
            text.AppendLine("! " + warning);
        if (report.Lore.Count > 0)
            text.AppendLine("Lorebook: " + string.Join("; ", report.Lore));
        foreach (var message in request.Messages)
            text.AppendLine($"\n===== {message.Role} =====\n{message.Content}");
        if (s.LastReply.Length > 0)
            text.AppendLine($"\n===== ответ модели =====\n{s.LastReply}");
        return text.ToString();
    }
}
