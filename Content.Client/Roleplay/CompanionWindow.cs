// SPDX-License-Identifier: GPL-3.0-only
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using Content.Client.Lobby;
using Content.Client.Lobby.UI;
using Content.Client.Players.PlayTimeTracking;
using Content.Client.Stylesheets;
using Content.Client.UserInterface.Controls;
using Content.Shared.Humanoid.Markings;
using Content.Shared.Preferences;
using Content.Shared.Roleplay;
using Robust.Client.Player;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Configuration;
using Robust.Shared.ContentPack;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.Client.Roleplay;

/// <summary>
/// Control panel of the AI character. It only shows what the server describes and sends requests back:
/// all files, keys and rules stay on the server side.
/// </summary>
public sealed partial class CompanionWindow : FancyWindow
{
    [Dependency] private IFileDialogManager _files = default!;
    [Dependency] private IClientPreferencesManager _preferences = default!;
    [Dependency] private IConfigurationManager _config = default!;
    [Dependency] private IEntityManager _entities = default!;
    [Dependency] private ILogManager _log = default!;
    [Dependency] private IPlayerManager _players = default!;
    [Dependency] private IPrototypeManager _prototypes = default!;
    [Dependency] private IResourceManager _resources = default!;
    [Dependency] private JobRequirementsManager _requirements = default!;
    [Dependency] private MarkingManager _markings = default!;

    public event Action<CompanionPanelRequest>? Request;

    private readonly RichTextLabel _status = new() { HorizontalExpand = true };
    internal readonly RichTextLabel _notice = new() { HorizontalExpand = true, MinHeight = 22 };
    private readonly Button _start = new() { Text = "Вызвать" };
    private readonly Button _startMock = new() { Text = "Вызвать для проверки" };
    private readonly Button _stop = new() { Text = "Убрать" };
    private readonly Button _pause = new() { Text = "Пауза" };
    internal readonly TabContainer _tabs = new() { HorizontalExpand = true, VerticalExpand = true };

    private readonly ItemPicker _characters;
    private readonly ItemPicker _personas;
    private readonly ItemPicker _books;
    internal readonly ItemPicker _entries;
    private readonly ItemPicker _scenarios;
    internal readonly CompanionFormControl _characterForm = new();
    private readonly CompanionFormControl _personaForm = new();
    private readonly CompanionFormControl _loreForm = new();
    internal readonly CompanionFormControl _settingsForm = new();
    private readonly CompanionFormControl _summaryForm = new();
    private readonly BoxContainer _memories = Column();
    private readonly BoxContainer _imports = Column();
    private readonly LineEdit _key = new() { PlaceHolder = "sk-…", HorizontalExpand = true };
    private readonly RichTextLabel _keyStatus = new();
    private readonly RichTextLabel _stats = new() { HorizontalExpand = true };
    private readonly RichTextLabel _context = new() { HorizontalExpand = true };
    internal readonly TextEdit _prompt = new() { Editable = false, VerticalExpand = true, HorizontalExpand = true };

    private string _character = "";
    private string _persona = "";
    private string _book = "";
    private string _entry = "";
    private string _settingsStamp = "";
    private bool _busy;
    private bool _shutdown;
    private bool _memoryLoaded;
    private CompanionPanelState _state = new();
    internal DefaultBodyWindow? _body;

    public CompanionWindow()
    {
        IoCManager.InjectDependencies(this);
        Title = "ИИ-персонаж";
        SetSize = new Vector2(980, 720);
        MinSize = new Vector2(760, 480);

        _characters = new ItemPicker(id => Send(PanelOp.OpenCharacter, id));
        _personas = new ItemPicker(id => Send(PanelOp.OpenPersona, id));
        _books = new ItemPicker(id => Send(PanelOp.OpenLorebook, id));
        _entries = new ItemPicker(id => Send(PanelOp.OpenLore, $"{_book}/{id}"), true);
        _scenarios = new ItemPicker(id => _scenarios!.Selected = id);

        _start.OnPressed += _ => Send(PanelOp.Start);
        _startMock.OnPressed += _ => Send(PanelOp.StartMock);
        _startMock.ToolTip = "Готовые ответы без сети и расходов. Удобно, чтобы проверить тело: скажи «присядь», «за мной», «возьми».";
        _stop.OnPressed += _ => Send(PanelOp.Stop);
        _pause.OnPressed += _ => Send(_state.Paused ? PanelOp.Resume : PanelOp.Pause);

        var root = Column();
        root.Margin = new Thickness(8);
        root.VerticalExpand = true;
        root.AddChild(Row(_status, _startMock, _start, _pause, _stop));
        root.AddChild(_notice);
        root.AddChild(_tabs);
        ContentsContainer.AddChild(root);

        AddTab("Персонаж", CharacterTab());
        AddTab("Ты", PersonaTab());
        AddTab("Знания", LoreTab());
        AddTab("Память", MemoryTab());
        AddTab("Сценарии", ScenarioTab());
        AddTab("Настройки", SettingsTab());
        AddTab("Расходы", StatsTab());
        AddTab("Диагностика", DiagnosticsTab());
        _tabs.OnTabChanged += index =>
        {
            if (index == 3)
                Send(PanelOp.ListMemories);
            else if (index == 7)
                Send(PanelOp.Diagnostics);
        };
    }

    public void Shutdown()
    {
        _shutdown = true;
        _body?.Close();
        Close();
    }

    // ---- Tabs --------------------------------------------------------------------------------------------------

    private Control CharacterTab()
    {
        var select = Btn("Выбрать", () => Send(PanelOp.SelectCharacter, _character));
        var body = Btn("Внешность…", () => Send(PanelOp.OpenBody, _character));
        return Split(Column(
                _characters,
                Btn("Создать", () => Send(PanelOp.NewCharacter)),
                Btn("Импорт карточки…", ImportFile),
                CompanionFormControl.Hint("Карточки SillyTavern и JanitorAI: JSON, PNG или CHARX."),
                _imports),
            Editor(_characterForm,
                Btn("Сохранить", () => Save(PanelOp.SaveCharacter, _character, _characterForm)),
                select, body,
                Btn("Экспорт…", () => Send(PanelOp.ExportCharacter, _character)),
                Confirm("Удалить", () => Send(PanelOp.DeleteCharacter, _character))));
    }

    private Control PersonaTab() => Split(Column(
            _personas,
            Btn("Создать", () => Send(PanelOp.NewPersona)),
            Btn("Без роли", () => Send(PanelOp.SelectPersona)),
            CompanionFormControl.Hint("Роль рассказывает персонажу, кто ты. Без роли он знает только имя твоего персонажа.")),
        Editor(_personaForm,
            Btn("Сохранить", () => Save(PanelOp.SavePersona, _persona, _personaForm)),
            Btn("Выбрать", () => Send(PanelOp.SelectPersona, _persona)),
            Confirm("Удалить", () => Send(PanelOp.DeletePersona, _persona))));

    private Control LoreTab()
    {
        var name = new LineEdit { PlaceHolder = "Название новой книги", HorizontalExpand = true };
        return Split(Column(
                _books,
                Row(name, Btn("Создать", () =>
                {
                    Send(PanelOp.NewLorebook, text: name.Text);
                    name.Text = "";
                })),
                Btn("Подключить или отключить", () => Send(PanelOp.ToggleLorebook, _book)),
                Btn("Импорт Lorebook…", ImportFile),
                Btn("Экспорт…", () => Send(PanelOp.ExportLorebook, _book)),
                Confirm("Удалить книгу", () => Send(PanelOp.DeleteLorebook, _book)),
                new Label { Text = "Записи книги" },
                _entries,
                Btn("Новая запись", () => Send(PanelOp.NewLore, _book))),
            Editor(_loreForm,
                Btn("Сохранить", () => Save(PanelOp.SaveLore, _entry, _loreForm)),
                Confirm("Удалить запись", () => Send(PanelOp.DeleteLore, _entry))), 330);
    }

    private Control MemoryTab()
    {
        var add = new LineEdit { PlaceHolder = "Что персонаж должен помнить", HorizontalExpand = true };
        return Scroll(Column(
            _summaryForm,
            Row(Btn("Сохранить резюме", () => Send(PanelOp.SaveSummary, text: _summaryForm.Values().GetValueOrDefault("summary", ""))),
                Confirm("Начать историю заново", () => Send(PanelOp.ForgetScene)),
                Confirm("Очистить воспоминания", () => Send(PanelOp.ClearMemories)),
                Btn("Обновить", () => Send(PanelOp.ListMemories))),
            Heading("Долговременные воспоминания"),
            CompanionFormControl.Hint("Хранятся на диске отдельно для каждой пары персонаж — игрок и для каждого сценария. В запрос попадают только подходящие к разговору. Закреплённые важнее."),
            Row(add, Btn("Добавить", () =>
            {
                Send(PanelOp.AddMemory, text: add.Text);
                add.Text = "";
            })),
            _memories));
    }

    private Control ScenarioTab()
    {
        var name = new LineEdit { PlaceHolder = "Название", HorizontalExpand = true };
        return Scroll(Column(
            CompanionFormControl.Hint("Сценарий запоминает выбранного персонажа, твою роль, книги знаний, настройки и ход истории. У каждого сценария своя долговременная память.", false),
            Row(name, Btn("Сохранить как", () => Send(PanelOp.SaveScenario, text: name.Text))),
            _scenarios,
            Row(Btn("Загрузить", () => Send(PanelOp.LoadScenario, _scenarios.Selected)),
                Confirm("Удалить", () => Send(PanelOp.DeleteScenario, _scenarios.Selected)))));
    }

    private Control SettingsTab()
    {
        var key = Column(
            Heading("Ключ API"),
            _keyStatus,
            Row(_key, Btn("Сохранить ключ", () =>
            {
                Send(PanelOp.SaveKey, text: _key.Text);
                _key.Text = "";
            }), Confirm("Удалить ключ", () => Send(PanelOp.DeleteKey))),
            CompanionFormControl.Hint("Ключ хранится только на этом компьютере в зашифрованном виде. Он не попадает в карточки, сценарии, журнал и диагностику."),
            Row(Btn("Проверить связь", () => Send(PanelOp.TestConnection)), Btn("Вернуть настройки DeepSeek", () => Send(PanelOp.DeepSeekPreset))),
            CompanionFormControl.Hint("Проверка запрашивает список моделей и баланс. Токены на неё не тратятся."));
        return Column(
            Expand(Scroll(Column(key, _settingsForm))),
            Row(Btn("Сохранить настройки", () => Save(PanelOp.SaveSettings, "", _settingsForm))));
    }

    private Control StatsTab() => Scroll(Column(
        _stats,
        Row(Confirm("Обнулить сессию", () => Send(PanelOp.ResetStats))),
        Heading("Из чего состоял последний запрос"),
        _context));

    private Control DiagnosticsTab()
    {
        var frame = CompanionFormControl.Framed(_prompt);
        frame.VerticalExpand = true;
        return Column(
            CompanionFormControl.Hint("Последний подготовленный запрос целиком и ответ модели. Ключа API здесь нет.", false),
            frame,
            Row(Btn("Обновить", () => Send(PanelOp.Diagnostics))));
    }

    // ---- Server → window ---------------------------------------------------------------------------------------

    public void Update(CompanionPanelState state)
    {
        _state = state;
        var status = state.Status + (state.Mind.Length > 0 ? "\n" + state.Mind : "");
        CompanionFormControl.SetText(_status, status);
        if (state.Error.Length > 0)
            Notice(state.Error, true);
        _start.Visible = _startMock.Visible = !state.Active;
        _stop.Visible = _pause.Visible = state.Active;
        _pause.Text = state.Paused ? "Продолжить" : "Пауза";
        CompanionFormControl.SetText(_keyStatus, state.KeyStatus);
        CompanionFormControl.SetText(_stats, state.Stats);
        CompanionFormControl.SetText(_context, state.Context.Count == 0 ? "Запросов ещё не было."
            : string.Join("\n", state.Context.Select(c => $"{c.Title}: {c.Id}")) + $"\nВсего: {state.Context.Sum(c => int.TryParse(c.Id, out var n) ? n : 0)} токенов (оценка)");

        _characters.Fill(state.Characters, _character);
        _personas.Fill(state.Personas, _persona);
        _books.Fill(state.Lorebooks, _book);
        _scenarios.Fill(state.Scenarios, _scenarios.Selected);

        // Never throw away what is being typed.
        var stamp = string.Join("\n", state.Settings.Select(f => f.Value));
        if (stamp != _settingsStamp && !_settingsForm.Dirty)
        {
            _settingsStamp = stamp;
            _settingsForm.Fill(state.Settings);
        }

        _imports.RemoveAllChildren();
        if (state.ImportFiles.Count > 0)
            _imports.AddChild(new Label { Text = "В папке import" });
        foreach (var file in state.ImportFiles)
            _imports.AddChild(Btn(file.Title, () => Send(PanelOp.ImportFromFolder, file.Id)));

        // Show the selected character right away instead of an empty form.
        if (_character.Length == 0 && state.Characters.FirstOrDefault(c => c.Active) is { } active)
        {
            _character = active.Id;
            Send(PanelOp.OpenCharacter, active.Id);
        }
    }

    public void Handle(CompanionPanelReply reply)
    {
        _busy = false;
        if (reply.Text.Length > 0 && reply.Op is not (PanelOp.Diagnostics or PanelOp.OpenBody or PanelOp.ExportCharacter or PanelOp.ExportLorebook))
            Notice(reply.Text, reply.Error);
        if (reply.Error)
            return;

        switch (reply.Op)
        {
            case PanelOp.OpenCharacter:
                _character = reply.Id;
                _characterForm.Fill(reply.Form!);
                _characters.Fill(_state.Characters, _character);
                break;
            case PanelOp.SaveCharacter:
                Send(PanelOp.OpenCharacter, reply.Id);
                break;
            case PanelOp.DeleteCharacter:
                _character = "";
                _characterForm.Fill([]);
                break;
            case PanelOp.OpenPersona:
                _persona = reply.Id;
                _personaForm.Fill(reply.Form!);
                _personas.Fill(_state.Personas, _persona);
                break;
            case PanelOp.SavePersona:
                Send(PanelOp.OpenPersona, reply.Id);
                break;
            case PanelOp.DeletePersona:
                _persona = "";
                _personaForm.Fill([]);
                break;
            case PanelOp.OpenLorebook:
                _book = reply.Id;
                _entry = "";
                _loreForm.Fill([]);
                _entries.Fill(reply.Items ?? [], "");
                _books.Fill(_state.Lorebooks, _book);
                break;
            case PanelOp.DeleteLorebook:
                _book = _entry = "";
                _loreForm.Fill([]);
                _entries.Fill([], "");
                break;
            case PanelOp.OpenLore:
                _entry = reply.Id;
                _loreForm.Fill(reply.Form!);
                if (reply.Items != null)
                    _entries.Fill(reply.Items, "");
                _entries.Selected = reply.Id[(reply.Id.LastIndexOf('/') + 1)..];
                break;
            case PanelOp.ListMemories:
                ShowMemories(reply);
                break;
            case PanelOp.ForgetScene:
                Send(PanelOp.ListMemories);
                break;
            case PanelOp.SaveSettings or PanelOp.DeepSeekPreset or PanelOp.LoadScenario:
                // The next state carries the stored values.
                _settingsStamp = "";
                _settingsForm.Fill([]);
                break;
            case PanelOp.Diagnostics:
                _prompt.TextRope = new Rope.Leaf(reply.Text);
                break;
            case PanelOp.ExportCharacter or PanelOp.ExportLorebook:
                SaveFile(reply.Text);
                break;
            case PanelOp.OpenBody:
                OpenBody(reply.Id, reply.Text);
                break;
        }
    }

    private void ShowMemories(CompanionPanelReply reply)
    {
        if (!_summaryForm.Dirty || !_memoryLoaded || reply.Text.Length > 0)
            _summaryForm.Fill(reply.Form!.Where(f => f.Key == "summary").Select(f => f with { Hint = $"{reply.Form![0].Title} {f.Hint}" }));
        _memoryLoaded = true;
        _memories.RemoveAllChildren();
        if (reply.Items is not { Count: > 0 })
        {
            _memories.AddChild(CompanionFormControl.Hint("Пока пусто. Персонаж сам запоминает обещания, имена и важные события."));
            return;
        }

        foreach (var item in reply.Items)
        {
            var text = new LineEdit { Text = item.Title, HorizontalExpand = true };
            _memories.AddChild(Row(
                text,
                new Label { Text = item.Note, StyleClasses = { StyleClass.LabelSubText } },
                Btn("Сохранить", () => Send(PanelOp.SaveMemory, item.Id, text.Text)),
                Btn(item.Active ? "Открепить" : "Закрепить", () => Send(PanelOp.PinMemory, item.Id)),
                Confirm("Удалить", () => Send(PanelOp.DeleteMemory, item.Id))));
        }
    }

    // ---- Files -------------------------------------------------------------------------------------------------

    private async void ImportFile()
    {
        if (_busy)
            return;
        _busy = true;
        try
        {
            var (stream, name) = await _files.GetFileAndName(new FileDialogFilters(new FileDialogFilters.Group("json", "png", "charx")), FileAccess.Read);
            if (stream == null || _shutdown)
                return;
            await using (stream)
            {
                const int limit = 12 * 1024 * 1024;
                if (stream.Length > limit)
                {
                    Notice("Файл слишком большой (до 12 МБ).", true);
                    return;
                }

                var data = new byte[stream.Length];
                await stream.ReadExactlyAsync(data);
                // The picture is not needed: send only the card hidden inside.
                if (PngCard.IsPng(data))
                {
                    if (PngCard.Extract(data) is not { } card)
                    {
                        Notice("В этом PNG нет карточки персонажа. Возможно, картинку пересохранили и данные потерялись.", true);
                        return;
                    }

                    data = card;
                }

                Request?.Invoke(new CompanionPanelRequest(PanelOp.ImportFile, name ?? "", data: data));
            }
        }
        catch (Exception e)
        {
            _log.GetSawmill("companion").Warning($"Import failed: {e.GetType().Name}");
            Notice("Файл не удалось прочитать.", true);
        }
        finally
        {
            _busy = false;
        }
    }

    private async void SaveFile(string text)
    {
        try
        {
            if (await _files.SaveFile(new FileDialogFilters(new FileDialogFilters.Group("json"))) is not { } file)
                return;
            await using (file.fileStream)
                await file.fileStream.WriteAsync(Encoding.UTF8.GetBytes(text));
            Notice("Файл сохранён.", false);
        }
        catch (Exception e)
        {
            _log.GetSawmill("companion").Warning($"Export failed: {e.GetType().Name}");
            Notice("Файл не удалось сохранить.", true);
        }
    }

    // ---- Body --------------------------------------------------------------------------------------------------

    internal sealed class DefaultBodyWindow : FancyWindow;

    /// <summary>The ordinary character editor of the game, in a window of its own.</summary>
    private void OpenBody(string id, string yaml)
    {
        _body?.Close();
        HumanoidCharacterProfile? profile = null;
        if (yaml.Length > 0)
        {
            try
            {
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(yaml));
                profile = HumanoidCharacterProfile.FromStream(stream, _players.LocalSession!);
            }
            catch (Exception e)
            {
                _log.GetSawmill("companion").Warning($"Stored body is unreadable: {e.GetType().Name}");
                Notice("Сохранённая внешность не прочиталась, начнём со стандартной.", true);
            }
        }

        var name = _state.Characters.FirstOrDefault(c => c.Id == id)?.Title ?? "";
        profile ??= HumanoidCharacterProfile.DefaultWithSpecies();
        if (name.Length > 0)
            profile = profile.WithName(name);
        var editor = new HumanoidProfileEditor(_preferences, _config, _entities, _files, _log, _players, _prototypes, _resources, _requirements, _markings)
        {
            HorizontalExpand = true, VerticalExpand = true,
        };
        editor.SetProfile(profile, null);
        editor.IsDirty = true;
        _body = new DefaultBodyWindow { Title = $"Внешность: {name}", SetSize = new Vector2(1100, 760), MinSize = new Vector2(800, 600) };
        _body.ContentsContainer.AddChild(editor);
        editor.Save += () =>
        {
            if (editor.Profile is { } edited)
                SaveBody(id, edited);
        };
        _body.OpenCentered();
    }

    internal void SaveBody(string id, HumanoidCharacterProfile profile)
    {
        using var stream = new MemoryStream();
        using (var writer = new StreamWriter(stream, leaveOpen: true))
            profile.ToDataNode().Write(writer);
        Send(PanelOp.SaveBody, id, Encoding.UTF8.GetString(stream.ToArray()));
        _body?.Close();
    }

    // ---- Small helpers -----------------------------------------------------------------------------------------

    internal void Raise(CompanionPanelRequest request) => Request?.Invoke(request);

    internal void Send(PanelOp op, string id = "", string text = "") => Request?.Invoke(new CompanionPanelRequest(op, id, text));

    internal void Save(PanelOp op, string id, CompanionFormControl form)
    {
        if (op != PanelOp.SaveSettings && id.Length == 0)
        {
            Notice("Сначала выбери, что сохранять.", true);
            return;
        }

        var changes = form.Changes();
        if (changes.Count == 0)
        {
            Notice("Изменений нет.", false);
            return;
        }

        Request?.Invoke(new CompanionPanelRequest(op, id, fields: changes));
    }

    private void Notice(string text, bool error) =>
        CompanionFormControl.SetText(_notice, text, error ? Color.FromHex("#ff7b6b") : Color.FromHex("#8fd18f"));

    private void AddTab(string title, Control content)
    {
        content.Margin = new Thickness(6);
        _tabs.AddChild(content);
        TabContainer.SetTabTitle(content, title);
    }

    private static Label Heading(string text) => new() { Text = text, StyleClasses = { StyleClass.LabelHeading }, Margin = new Thickness(0, 8, 0, 0) };

    private static BoxContainer Column(params Control[] children) => Box(BoxContainer.LayoutOrientation.Vertical, children);
    private static BoxContainer Row(params Control[] children) => Box(BoxContainer.LayoutOrientation.Horizontal, children);

    private static BoxContainer Box(BoxContainer.LayoutOrientation orientation, Control[] children)
    {
        var box = new BoxContainer { Orientation = orientation, SeparationOverride = 5, HorizontalExpand = true };
        foreach (var child in children)
            box.AddChild(child);
        return box;
    }

    private static Control Scroll(Control content)
    {
        var scroll = new ScrollContainer { HScrollEnabled = false, HorizontalExpand = true, VerticalExpand = true };
        content.Margin = new Thickness(0, 0, 12, 0);
        scroll.AddChild(content);
        return scroll;
    }

    private static Control Expand(Control control)
    {
        control.VerticalExpand = true;
        return control;
    }

    private static Control Split(Control list, Control editor, float width = 250)
    {
        var left = Scroll(list);
        left.HorizontalExpand = false;
        left.MinWidth = left.MaxWidth = width;
        var row = Row(left, editor);
        row.VerticalExpand = true;
        return row;
    }

    private static Control Editor(CompanionFormControl form, params Control[] buttons)
    {
        var column = Column(Scroll(form), Row(buttons));
        column.VerticalExpand = true;
        return column;
    }

    private static Button Btn(string text, Action pressed)
    {
        var button = new Button { Text = text };
        button.OnPressed += _ => pressed();
        return button;
    }

    private static Button Confirm(string text, Action pressed)
    {
        var button = new ConfirmButton { Text = text, ConfirmationText = "Точно?" };
        button.OnPressed += _ => pressed();
        return button;
    }

    /// <summary>A list where one row is open. Active rows are the ones in use.</summary>
    internal sealed class ItemPicker : BoxContainer
    {
        private readonly Action<string> _open;
        private readonly bool _grouped;
        private readonly Dictionary<string, Button> _buttons = new();
        private string _stamp = "";
        private string _selected = "";

        public ItemPicker(Action<string> open, bool grouped = false)
        {
            _open = open;
            _grouped = grouped;
            Orientation = LayoutOrientation.Vertical;
            HorizontalExpand = true;
        }

        public string Selected
        {
            get => _selected;
            set
            {
                _selected = value;
                foreach (var (id, button) in _buttons)
                    button.Pressed = id == value;
            }
        }

        public void Fill(List<PanelItem> items, string selected)
        {
            var stamp = string.Join("\n", items.Select(i => $"{i.Id}|{i.Title}|{i.Note}|{i.Active}"));
            if (stamp != _stamp)
            {
                _stamp = stamp;
                RemoveAllChildren();
                _buttons.Clear();
                var group = "";
                foreach (var item in items)
                {
                    if (_grouped && item.Note != group)
                    {
                        group = item.Note;
                        AddChild(new Label { Text = group, StyleClasses = { StyleClass.LabelSubText }, Margin = new Thickness(0, 6, 0, 0) });
                    }

                    var button = new Button
                    {
                        Text = _grouped ? (item.Active ? item.Title : $"{item.Title} (выкл.)") : (item.Active ? "● " : "○ ") + item.Title,
                        ToggleMode = true, ClipText = true, HorizontalExpand = true, TextAlign = Label.AlignMode.Left,
                    };
                    button.OnPressed += _ =>
                    {
                        button.Pressed = item.Id == _selected;
                        _open(item.Id);
                    };
                    _buttons[item.Id] = button;
                    AddChild(button);
                }

                if (items.Count == 0)
                    AddChild(CompanionFormControl.Hint("Пусто"));
            }

            Selected = selected;
        }
    }
}
