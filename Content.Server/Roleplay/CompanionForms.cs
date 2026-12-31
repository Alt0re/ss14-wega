// SPDX-License-Identifier: GPL-3.0-only
using System.Globalization;
using System.IO;
using System.Linq;
using Content.Shared.Roleplay;

namespace Content.Server.Roleplay;

/// <summary>Editable fields of an object, with texts for the panel. Used for cards, personas and lorebook entries.</summary>
internal sealed class Form<T>
{
    private sealed record Field(PanelField View, Func<T, string> Get, Action<T, string> Set);

    private readonly List<Field> _fields = [];
    private string _group = "";

    public Form<T> Group(string name)
    {
        _group = name;
        return this;
    }

    private Form<T> Add(string key, string title, string hint, PanelFieldKind kind, Func<T, string> get, Action<T, string> set, List<PanelOption>? options = null)
    {
        _fields.Add(new Field(new PanelField(key, _group, title, hint, kind, "", options ?? []), get, set));
        return this;
    }

    public Form<T> Text(string key, string title, string hint, Func<T, string> get, Action<T, string> set, bool lines = false, int max = 20000) =>
        Add(key, title, hint, lines ? PanelFieldKind.LongText : PanelFieldKind.Text, get, (o, v) =>
        {
            if (v.Length > max)
                throw new InvalidDataException($"«{title}»: не длиннее {max} символов.");
            set(o, v.Trim());
        });

    public Form<T> List(string key, string title, string hint, Func<T, List<string>> get, Action<T, List<string>> set, bool lines = false) =>
        Add(key, title, hint, lines ? PanelFieldKind.LongText : PanelFieldKind.Text, o => string.Join(lines ? "\n" : ", ", get(o)),
            (o, v) => set(o, v.Split(lines ? '\n' : ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(100).ToList()));

    public Form<T> Number(string key, string title, string hint, int min, int max, Func<T, int> get, Action<T, int> set) =>
        Add(key, title, $"{hint} Допустимо: {min}–{max}.", PanelFieldKind.Number, o => get(o).ToString(CultureInfo.InvariantCulture), (o, v) =>
        {
            if (!int.TryParse(v, out var n) || n < min || n > max)
                throw new InvalidDataException($"«{title}»: нужно целое число от {min} до {max}.");
            set(o, n);
        });

    public Form<T> Flag(string key, string title, string hint, Func<T, bool> get, Action<T, bool> set) =>
        Add(key, title, hint, PanelFieldKind.Bool, o => get(o) ? "true" : "false", (o, v) => set(o, v == "true"));

    public Form<T> Choice(string key, string title, string hint, List<PanelOption> options, Func<T, string> get, Action<T, string> set) =>
        Add(key, title, hint, PanelFieldKind.Choice, get, (o, v) =>
        {
            if (options.All(x => x.Id != v))
                throw new InvalidDataException($"«{title}»: неизвестное значение.");
            set(o, v);
        }, options);

    public List<PanelField> Show(T value) => _fields.Select(f => f.View with { Value = f.Get(value) }).ToList();

    public void Apply(T value, IReadOnlyDictionary<string, string> values)
    {
        foreach (var field in _fields)
        {
            if (values.TryGetValue(field.View.Key, out var text))
                field.Set(value, text);
        }
    }
}

internal static class CompanionForms
{
    /// <summary>Greetings may span several lines, so they are separated by a line of dashes.</summary>
    private const string GreetingBreak = "\n---\n";

    public static Form<CharacterCard> Character(List<PanelOption> jobs) => new Form<CharacterCard>()
        .Group("Личность")
        .Text("name", "Имя", "Имя персонажа и его тела в игре.", c => c.Name, (c, v) => c.Name = CharacterCard.CleanName(v), max: 60)
        .Text("nickname", "Как называть", "Короткое имя, под которым персонаж думает о себе. Можно оставить пустым.", c => c.Nickname, (c, v) => c.Nickname = v.Length == 0 ? "" : CharacterCard.CleanName(v), max: 60)
        .Text("description", "Описание", "Кто это, внешность, прошлое, важные факты. Главное поле карточки.", c => c.Description, (c, v) => c.Description = v, true)
        .Text("personality", "Характер", "Черты характера, ценности, слабости, страхи.", c => c.Personality, (c, v) => c.Personality = v, true)
        .Text("behavior", "Привычки и поведение", "Как ведёт себя в разных ситуациях, на что злится, чего избегает.", c => c.Behavior, (c, v) => c.Behavior = v, true)
        .Text("attitude", "Отношение к тебе", "Что персонаж думает об игроке в начале истории.", c => c.Attitude, (c, v) => c.Attitude = v, true)
        .Text("scenario", "Обстановка", "Где и при каких обстоятельствах вы встречаетесь.", c => c.Scenario, (c, v) => c.Scenario = v, true)
        .Group("Речь")
        .Text("style", "Стиль повествования", "Манера речи и описания действий.", c => c.Style, (c, v) => c.Style = v, true)
        .Text("examples", "Примеры диалогов", "Показывают манеру речи. Первыми сокращаются, если карточка не помещается в бюджет.", c => c.ExampleDialogues, (c, v) => c.ExampleDialogues = v, true)
        .Text("first", "Первое сообщение", "Отыгрывается при появлении без запроса к API. Действия пиши в *звёздочках*.", c => c.FirstMessage, (c, v) => c.FirstMessage = v, true)
        .Text("greetings", "Другие приветствия", "Варианты первого сообщения. Разделяй строкой из трёх дефисов: ---", c => string.Join(GreetingBreak, c.AlternateGreetings),
            (c, v) => c.AlternateGreetings = v.Replace("\r", "").Split(GreetingBreak, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(30).ToList(), true)
        .List("gestures", "Жесты в ожидании", "По одному на строку, например: «перелистывает журнал.» Персонаж делает их сам, без запросов к API.", c => c.IdleGestures, (c, v) => c.IdleGestures = v, true)
        .Text("author", "Указания автора", "Дополнительные инструкции модели из карточки.", c => c.AuthorNote, (c, v) => c.AuthorNote = v, true)
        .Text("post", "Напоминание", "Короткая инструкция, на которую модель обращает особое внимание.", c => c.PostHistory, (c, v) => c.PostHistory = v, true)
        .Group("Тело")
        .Choice("job", "Профессия", "Определяет одежду, вещи и доступ к дверям. Действует при следующем вызове.", jobs, c => jobs.Any(j => j.Id == c.Job) ? c.Job : "Passenger", (c, v) => c.Job = v)
        .Choice("sex", "Пол", "Используется, пока внешность не задана в редакторе.", [new("f", "Женский"), new("m", "Мужской")], c => c.Male ? "m" : "f", (c, v) => c.Male = v == "m")
        .Number("age", "Возраст", "Используется, пока внешность не задана в редакторе.", 18, 120, c => c.Age, (c, v) => c.Age = v)
        .Group("О карточке")
        .List("tags", "Теги", "Через запятую. В запрос не попадают.", c => c.Tags, (c, v) => c.Tags = v)
        .Text("notes", "Заметки", "Для себя. В запрос не попадают.", c => c.CreatorNotes, (c, v) => c.CreatorNotes = v, true);

    public static readonly Form<Persona> PersonaForm = new Form<Persona>()
        .Text("name", "Имя", "Как персонаж называет тебя. Пусто — имя твоего персонажа в игре.", p => p.Name, (p, v) => p.Name = v.Length == 0 ? "" : CharacterCard.CleanName(v), max: 60)
        .Text("description", "Описание", "Внешность, характер, роль. Персонаж будет это знать, поэтому тайны сюда лучше не писать.", p => p.Description, (p, v) => p.Description = v, true, 6000)
        .Text("relationship", "Ваши отношения", "С чего начинается история: незнакомцы, коллеги, старые друзья, соперники.", p => p.Relationship, (p, v) => p.Relationship = v, true, 1000);

    public static readonly Form<LoreEntry> Lore = new Form<LoreEntry>()
        .Group("Запись")
        .Text("title", "Название", "Видно только в этой панели.", e => e.Title, (e, v) => e.Title = v, max: 120)
        .Choice("category", "Категория", "Для порядка в списке.", Lorebook.Categories.Select(c => new PanelOption(c.Id, c.Title)).ToList(),
            e => Lorebook.Categories.Any(c => c.Id == e.Category) ? e.Category : "world", (e, v) => e.Category = v)
        .Text("content", "Текст", "Что персонаж знает. Коротко: одна-три фразы.", e => e.Content, (e, v) => e.Content = v, true)
        .Flag("enabled", "Включена", "Выключенная запись не используется.", e => e.Enabled, (e, v) => e.Enabled = v)
        .Flag("constant", "Всегда активна", "Входит в каждый запрос. Используй редко.", e => e.Constant, (e, v) => e.Constant = v)
        .Group("Когда срабатывает")
        .List("keys", "Ключи", "Через запятую. Русские падежи учитываются сами: «капитан» найдёт «капитану».", e => e.Keys, (e, v) => e.Keys = v)
        .List("synonyms", "Синонимы", "Другие слова с тем же действием, например жаргон.", e => e.Synonyms, (e, v) => e.Synonyms = v)
        .List("secondary", "Вторичные ключи", "Дополнительное условие к основным ключам.", e => e.SecondaryKeys, (e, v) =>
        {
            e.SecondaryKeys = v;
            e.Selective = v.Count > 0;
        })
        .Choice("logic", "Условие вторичных", "Как учитывать вторичные ключи.",
            [new("AndAny", "Есть хотя бы один"), new("AndAll", "Есть все"), new("NotAny", "Нет ни одного"), new("NotAll", "Нет хотя бы одного")],
            e => e.Logic.ToString(), (e, v) => e.Logic = Enum.Parse<LoreLogic>(v))
        .List("jobs", "Профессии", "ID профессий персонажа, для которых запись доступна. Пусто — для всех.", e => e.Jobs, (e, v) => e.Jobs = v)
        .List("species", "Расы", "ID рас персонажа, например Human. Пусто — для всех.", e => e.Species, (e, v) => e.Species = v)
        .List("locations", "Места", "Части названия места на станции. Пусто — везде.", e => e.Locations, (e, v) => e.Locations = v)
        .List("characters", "Персонажи", "Имена персонажей, которые это знают. Пусто — все.", e => e.Characters, (e, v) => e.Characters = v)
        .Flag("regex", "Регулярные выражения", "Ключи — регулярные выражения.", e => e.UseRegex, (e, v) => e.UseRegex = v)
        .Flag("case", "Учитывать регистр", "Различать большие и маленькие буквы.", e => e.CaseSensitive, (e, v) => e.CaseSensitive = v)
        .Group("Приоритет и длительность")
        .Number("order", "Приоритет", "Больше — важнее, когда не хватает бюджета.", -10000, 10000, e => e.Order, (e, v) => e.Order = v)
        .Number("probability", "Вероятность, %", "Шанс срабатывания при совпадении.", 0, 100, e => e.Probability, (e, v) => e.Probability = v)
        .Number("depth", "Глубина поиска", "Сколько последних событий просматривать. 0 — как в общих настройках.", 0, 200, e => e.ScanDepth ?? 0, (e, v) => e.ScanDepth = v == 0 ? null : v)
        .Number("sticky", "Держать активной", "Сколько событий запись остаётся после срабатывания.", 0, 500, e => e.Sticky, (e, v) => e.Sticky = v)
        .Number("cooldown", "Перезарядка", "Сколько событий запись не срабатывает повторно.", 0, 500, e => e.Cooldown, (e, v) => e.Cooldown = v)
        .Text("group", "Группа", "Из записей одной группы срабатывает только одна.", e => e.Group, (e, v) => e.Group = v, max: 100)
        .Number("weight", "Вес в группе", "Чем больше, тем вероятнее будет выбрана.", 1, 10000, e => e.GroupWeight, (e, v) => e.GroupWeight = v)
        .Flag("noRecursion", "Не вызывать другими записями", "Текст других записей не активирует эту.", e => e.ExcludeRecursion, (e, v) => e.ExcludeRecursion = v)
        .Flag("stopRecursion", "Не вызывать другие записи", "Текст этой записи не активирует остальные.", e => e.PreventRecursion, (e, v) => e.PreventRecursion = v);

    public static List<PanelField> Settings(CompanionSettings s) => SettingDef.All.Select(d => new PanelField(d.Key, d.Group, d.Title, d.Hint,
        d.Kind switch
        {
            "number" => PanelFieldKind.Number,
            "bool" => PanelFieldKind.Bool,
            "choice" => PanelFieldKind.Choice,
            _ => PanelFieldKind.Text,
        }, d.Get(s), d.Options.Select(o => new PanelOption(o.Value, o.Label)).ToList())).ToList();
}
