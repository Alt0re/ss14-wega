// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Content.Server.Roleplay;

internal static class CompanionJson
{
    internal static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        MaxDepth = 64,
    };

    internal static readonly JsonSerializerOptions Pretty = new(Options) { WriteIndented = true };
}

internal enum AutonomyMode : byte
{
    Reactive,
    Balanced,
    Autonomous,
}

/// <summary>
/// Everything the user can tune. Never contains the API key: that one lives in <see cref="SecretStore"/>.
/// </summary>
internal sealed class CompanionSettings
{
    public const string DeepSeekEndpoint = "https://api.deepseek.com/chat/completions";
    public const string DeepSeekModel = "deepseek-flash";

    // Provider
    public string Provider { get; set; } = "deepseek";
    public string Endpoint { get; set; } = DeepSeekEndpoint;
    public string Model { get; set; } = DeepSeekModel;
    public bool Thinking { get; set; }
    public bool JsonMode { get; set; } = true;
    public double Temperature { get; set; } = 1.2;
    public int MaxOutputTokens { get; set; } = 600;
    public int TimeoutSeconds { get; set; } = 60;
    public int Retries { get; set; } = 1;

    // Prices, USD per million tokens at the peak rate.
    public double PriceHit { get; set; } = 0.006;
    public double PriceMiss { get; set; } = 0.30;
    public double PriceOutput { get; set; } = 1.20;
    public bool OffPeakDiscount { get; set; } = true;

    // Context budget, tokens
    public int ContextBudget { get; set; } = 4000;
    public int CardBudget { get; set; } = 1200;
    public int HistoryBudget { get; set; } = 1700;
    public int LoreBudget { get; set; } = 400;
    public int MemoryBudget { get; set; } = 600;

    // Role play
    public string ReplyLength { get; set; } = "auto";
    public string Style { get; set; } = "";
    public bool Greeting { get; set; } = true;
    public bool InterruptOnMessage { get; set; } = true;
    public double Pace { get; set; } = 1;

    // Memory
    public int MaxEvents { get; set; } = 40;
    public int KeepEvents { get; set; } = 24;
    public bool LongTermMemory { get; set; } = true;
    public int RecallCount { get; set; } = 5;
    public bool Resume { get; set; } = true;

    // Lore
    public int LoreScanDepth { get; set; } = 4;
    public int LoreRecursion { get; set; } = 1;

    // Autonomy
    public string Autonomy { get; set; } = "balanced";
    public int SilenceSeconds { get; set; } = 240;
    public int MaxInitiatives { get; set; } = 2;
    public int AutonomousSeconds { get; set; } = 120;
    public bool IdleActions { get; set; } = true;
    public bool IdleWander { get; set; } = true;

    // Perception and body
    public double HearingRange { get; set; } = 7;
    public bool HearOthers { get; set; } = true;
    public bool Radio { get; set; }
    public bool AllowItems { get; set; } = true;
    public bool AllowDoors { get; set; } = true;
    public bool AllowContact { get; set; } = true;
    public bool DisableNeeds { get; set; } = true;

    // Spending limits, 0 disables a limit
    public double SessionUsd { get; set; } = 0.25;
    public double DailyUsd { get; set; } = 0.50;
    public int HourlyRequests { get; set; } = 150;
    public double BatchSeconds { get; set; } = 2;
    public double MinRequestInterval { get; set; } = 4;

    [JsonIgnore]
    public AutonomyMode Mode => Autonomy switch
    {
        "reactive" => AutonomyMode.Reactive,
        "autonomous" => AutonomyMode.Autonomous,
        _ => AutonomyMode.Balanced,
    };

    [JsonIgnore]
    public bool IsDeepSeek => Uri.TryCreate(Endpoint, UriKind.Absolute, out var uri) &&
        uri.Host.Equals("api.deepseek.com", StringComparison.OrdinalIgnoreCase);

    public CompanionSettings Clone() => FromJson(ToJson());
    public string ToJson() => JsonSerializer.Serialize(this, CompanionJson.Pretty);

    public static CompanionSettings FromJson(string json)
    {
        var parsed = JsonSerializer.Deserialize<CompanionSettings>(json, CompanionJson.Options) ?? new CompanionSettings();
        // Round trip through the definitions so a hand-edited file cannot introduce out of range values.
        foreach (var def in SettingDef.All)
        {
            try
            {
                def.Set(parsed, def.Get(parsed));
            }
            catch (InvalidDataException)
            {
                def.Set(parsed, def.Get(new CompanionSettings()));
            }
        }

        parsed.KeepEvents = Math.Min(parsed.KeepEvents, parsed.MaxEvents - 4);
        return parsed;
    }

    public void ApplyPreset(string preset)
    {
        Provider = preset;
        if (preset != "deepseek")
            return;
        var fresh = new CompanionSettings();
        Endpoint = fresh.Endpoint;
        Model = fresh.Model;
        Thinking = false;
        JsonMode = true;
        PriceHit = fresh.PriceHit;
        PriceMiss = fresh.PriceMiss;
        PriceOutput = fresh.PriceOutput;
        OffPeakDiscount = true;
    }
}

/// <summary>Describes one setting for the UI, so labels, hints and validation live in one place.</summary>
internal sealed record SettingDef(
    string Key,
    string Group,
    string Title,
    string Hint,
    string Kind, // text, number, bool, choice
    Func<CompanionSettings, string> Get,
    Action<CompanionSettings, string> Set,
    (string Value, string Label)[] Options)
{
    public static readonly SettingDef[] All = Build().ToArray();
    public static readonly Dictionary<string, SettingDef> ByKey = All.ToDictionary(d => d.Key);

    private static SettingDef Text(string key, string group, string title, string hint, int max,
        Func<CompanionSettings, string> get, Action<CompanionSettings, string> set) =>
        new(key, group, title, hint, "text", get, (s, v) =>
        {
            if (v == null || v.Length > max)
                throw new InvalidDataException($"«{title}»: не длиннее {max} символов.");
            set(s, v.Trim());
        }, []);

    private static SettingDef Num(string key, string group, string title, string hint, double min, double max,
        Func<CompanionSettings, double> get, Action<CompanionSettings, double> set) =>
        new(key, group, title, $"{hint} Допустимо: {min.ToString(CultureInfo.InvariantCulture)}–{max.ToString(CultureInfo.InvariantCulture)}.",
            "number", s => get(s).ToString("0.######", CultureInfo.InvariantCulture), (s, v) =>
            {
                if (!double.TryParse(v?.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ||
                    !double.IsFinite(n) || n < min || n > max)
                    throw new InvalidDataException($"«{title}»: нужно число от {min} до {max}.");
                set(s, n);
            }, []);

    private static SettingDef Flag(string key, string group, string title, string hint,
        Func<CompanionSettings, bool> get, Action<CompanionSettings, bool> set) =>
        new(key, group, title, hint, "bool", s => get(s) ? "true" : "false", (s, v) => set(s, v == "true"), []);

    private static SettingDef Choice(string key, string group, string title, string hint,
        (string, string)[] options, Func<CompanionSettings, string> get, Action<CompanionSettings, string> set) =>
        new(key, group, title, hint, "choice", get, (s, v) =>
        {
            if (options.All(o => o.Item1 != v))
                throw new InvalidDataException($"«{title}»: неизвестное значение.");
            set(s, v);
        }, options);

    private static IEnumerable<SettingDef> Build()
    {
        const string api = "Нейросеть";
        yield return Choice("provider", api, "Провайдер", "DeepSeek — официальный API. «Другой» — любой OpenAI-совместимый сервис или локальная модель (LM Studio, Ollama, KoboldCpp). «Тестовый» — готовые ответы без сети и расходов.",
            [("deepseek", "DeepSeek"), ("custom", "Другой / локальный"), ("mock", "Тестовый (без сети)")], s => s.Provider, (s, v) => s.Provider = v);
        yield return Text("endpoint", api, "Адрес API", "Полный адрес Chat Completions. Для Ollama: http://127.0.0.1:11434/v1/chat/completions. Незащищённый http разрешён только для локальной сети.", 300,
            s => s.Endpoint, (s, v) => s.Endpoint = v);
        yield return Text("model", api, "Модель", "Точное имя модели у провайдера. Для DeepSeek: deepseek-flash.", 120, s => s.Model, (s, v) => s.Model = v);
        yield return Flag("thinking", api, "Режим размышлений", "Модель рассуждает перед ответом. Дороже и медленнее, температура при этом не действует. Для отыгрыша обычно не нужен.", s => s.Thinking, (s, v) => s.Thinking = v);
        yield return Flag("jsonMode", api, "Строгий JSON", "Просит API гарантировать корректный формат. Отключи, если локальная модель отвечает ошибкой 400.", s => s.JsonMode, (s, v) => s.JsonMode = v);
        yield return Num("temperature", api, "Температура", "Выше — разнообразнее и непредсказуемее. Для ролевого общения удобно 1.0–1.4.", 0, 2, s => s.Temperature, (s, v) => s.Temperature = v);
        yield return Num("timeout", api, "Ожидание ответа, с", "После этого времени запрос отменяется.", 5, 300, s => s.TimeoutSeconds, (s, v) => s.TimeoutSeconds = (int) v);
        yield return Num("retries", api, "Повторы при плохом ответе", "Сколько раз сразу повторить запрос, если ответ пустой или нечитаемый. Каждый повтор оплачивается.", 0, 2, s => s.Retries, (s, v) => s.Retries = (int) v);

        const string rp = "Отыгрыш";
        yield return Choice("replyLength", rp, "Длина ответов", "Ориентир для персонажа. «По ситуации» позволяет ему решать самому.",
            [("auto", "По ситуации"), ("short", "Короткие"), ("medium", "Средние"), ("long", "Подробные")], s => s.ReplyLength, (s, v) => s.ReplyLength = v);
        yield return Num("maxOutput", rp, "Предел ответа, токенов", "Жёсткий потолок длины. Слишком малое значение обрывает ответы.", 120, 4000, s => s.MaxOutputTokens, (s, v) => s.MaxOutputTokens = (int) v);
        yield return Text("style", rp, "Стиль повествования", "Общие пожелания к тексту, например: «сдержанно, с мелкими деталями, без пафоса».", 600, s => s.Style, (s, v) => s.Style = v);
        yield return Flag("greeting", rp, "Приветствие из карточки", "При появлении персонаж отыгрывает первое сообщение карточки. Запрос к API не нужен.", s => s.Greeting, (s, v) => s.Greeting = v);
        yield return Flag("interrupt", rp, "Можно перебить", "Новая реплика игрока останавливает оставшиеся действия персонажа.", s => s.InterruptOnMessage, (s, v) => s.InterruptOnMessage = v);
        yield return Num("pace", rp, "Темп пауз", "Множитель задержек между репликами и жестами. Меньше — быстрее.", 0.1, 3, s => s.Pace, (s, v) => s.Pace = v);
        yield return Num("batch", rp, "Сбор реплик, с", "Сколько ждать после последней реплики, чтобы объединить несколько сообщений в один запрос.", 0.5, 15, s => s.BatchSeconds, (s, v) => s.BatchSeconds = v);

        const string budget = "Бюджет токенов";
        yield return Num("contextBudget", budget, "Весь запрос", "Верхний предел входных токенов на один ход.", 1500, 64000, s => s.ContextBudget, (s, v) => s.ContextBudget = (int) v);
        yield return Num("cardBudget", budget, "Карточка", "Если карточка длиннее, сначала сокращаются примеры диалогов, затем описание.", 200, 16000, s => s.CardBudget, (s, v) => s.CardBudget = (int) v);
        yield return Num("historyBudget", budget, "Свежий диалог", "Старые события сверх предела сжимаются в резюме.", 300, 32000, s => s.HistoryBudget, (s, v) => s.HistoryBudget = (int) v);
        yield return Num("loreBudget", budget, "Lorebook", "Предел для активированных записей.", 0, 8000, s => s.LoreBudget, (s, v) => s.LoreBudget = (int) v);
        yield return Num("memoryBudget", budget, "Память", "Предел для резюме и воспоминаний вместе.", 0, 8000, s => s.MemoryBudget, (s, v) => s.MemoryBudget = (int) v);

        const string mem = "Память и знания";
        yield return Num("maxEvents", mem, "Событий в диалоге, максимум", "При превышении старые события сжимаются.", 16, 200, s => s.MaxEvents, (s, v) => s.MaxEvents = (int) v);
        yield return Num("keepEvents", mem, "Оставлять после сжатия", "Сколько последних событий сохранить дословно.", 8, 160, s => s.KeepEvents, (s, v) => s.KeepEvents = (int) v);
        yield return Flag("longTerm", mem, "Долговременная память", "Хранить важные воспоминания на диске между играми.", s => s.LongTermMemory, (s, v) => s.LongTermMemory = v);
        yield return Num("recall", mem, "Воспоминаний за ход", "Сколько подходящих воспоминаний можно добавить в запрос.", 0, 20, s => s.RecallCount, (s, v) => s.RecallCount = (int) v);
        yield return Flag("resume", mem, "Продолжать прошлую сцену", "При вызове того же персонажа восстановить диалог, резюме и отношения.", s => s.Resume, (s, v) => s.Resume = v);
        yield return Num("loreDepth", mem, "Глубина поиска Lorebook", "Сколько последних событий просматривать в поисках ключевых слов.", 1, 40, s => s.LoreScanDepth, (s, v) => s.LoreScanDepth = (int) v);
        yield return Num("loreRecursion", mem, "Рекурсия Lorebook", "Сколько раз активные записи могут вызвать другие записи. 0 — выключено.", 0, 5, s => s.LoreRecursion, (s, v) => s.LoreRecursion = (int) v);

        const string auto = "Самостоятельность";
        yield return Choice("autonomy", auto, "Режим", "Только ответы — ждёт игрока. Сбалансированный — изредка проявляет инициативу после долгого молчания. Самостоятельный — сам выбирает занятия.",
            [("reactive", "Только ответы"), ("balanced", "Сбалансированный"), ("autonomous", "Самостоятельный")], s => s.Autonomy, (s, v) => s.Autonomy = v);
        yield return Num("silence", auto, "Молчание до инициативы, с", "Для сбалансированного режима. Каждая следующая инициатива ждёт вдвое дольше.", 30, 7200, s => s.SilenceSeconds, (s, v) => s.SilenceSeconds = (int) v);
        yield return Num("maxInitiatives", auto, "Инициатив подряд", "После этого персонаж ждёт игрока. В самостоятельном режиме предел вчетверо выше.", 0, 20, s => s.MaxInitiatives, (s, v) => s.MaxInitiatives = (int) v);
        yield return Num("autonomousSeconds", auto, "Период самостоятельности, с", "Как часто думать в самостоятельном режиме.", 30, 7200, s => s.AutonomousSeconds, (s, v) => s.AutonomousSeconds = (int) v);
        yield return Flag("idleActions", auto, "Занятия в ожидании", "Взгляд, посадка, жесты из карточки. Выполняются без запросов к API.", s => s.IdleActions, (s, v) => s.IdleActions = v);
        yield return Flag("idleWander", auto, "Прогулки рядом", "Разрешить изредка прохаживаться поблизости.", s => s.IdleWander, (s, v) => s.IdleWander = v);

        const string body = "Тело и восприятие";
        yield return Num("range", body, "Дальность внимания, клеток", "На каком расстоянии персонаж слышит и видит игрока. Дальше запросы не отправляются.", 2, 12, s => s.HearingRange, (s, v) => s.HearingRange = v);
        yield return Flag("others", body, "Слышать других игроков", "Учитывать речь и жесты всех игроков рядом.", s => s.HearOthers, (s, v) => s.HearOthers = v);
        yield return Flag("radio", body, "Радиосвязь", "Слышать каналы своей гарнитуры и отвечать в общий. Заметно увеличивает расходы.", s => s.Radio, (s, v) => s.Radio = v);
        yield return Flag("items", body, "Предметы", "Поднимать, передавать, класть и использовать предметы.", s => s.AllowItems, (s, v) => s.AllowItems = v);
        yield return Flag("doors", body, "Двери", "Открывать и закрывать двери в пределах доступа своей ID-карты.", s => s.AllowDoors, (s, v) => s.AllowDoors = v);
        yield return Flag("contact", body, "Прикосновения", "Разрешить персонажу безобидный контакт с тобой: обнять, погладить, помочь встать. Выключи, если не хочешь.", s => s.AllowContact, (s, v) => s.AllowContact = v);
        yield return Flag("needs", body, "Без голода и жажды", "Действует при следующем вызове персонажа.", s => s.DisableNeeds, (s, v) => s.DisableNeeds = v);

        const string cost = "Расходы";
        yield return Num("sessionUsd", cost, "Лимит за сессию, $", "При достижении запросы останавливаются. 0 — без лимита.", 0, 100, s => s.SessionUsd, (s, v) => s.SessionUsd = v);
        yield return Num("dailyUsd", cost, "Лимит за сутки, $", "Сутки считаются по UTC. 0 — без лимита.", 0, 100, s => s.DailyUsd, (s, v) => s.DailyUsd = v);
        yield return Num("hourly", cost, "Запросов в час", "Защита от зацикливания. 0 — без лимита.", 0, 2000, s => s.HourlyRequests, (s, v) => s.HourlyRequests = (int) v);
        yield return Num("interval", cost, "Пауза между запросами, с", "Минимальное время между началом двух запросов.", 1, 120, s => s.MinRequestInterval, (s, v) => s.MinRequestInterval = v);
        yield return Num("priceHit", cost, "Цена: кэш, $ за 1M", "Входные токены из кэша, пиковый тариф.", 0, 1000, s => s.PriceHit, (s, v) => s.PriceHit = v);
        yield return Num("priceMiss", cost, "Цена: вход, $ за 1M", "Входные токены мимо кэша, пиковый тариф.", 0, 1000, s => s.PriceMiss, (s, v) => s.PriceMiss = v);
        yield return Num("priceOutput", cost, "Цена: ответ, $ за 1M", "Выходные токены, пиковый тариф.", 0, 1000, s => s.PriceOutput, (s, v) => s.PriceOutput = v);
        yield return Flag("offPeak", cost, "Скидка вне пика", "Тариф DeepSeek вдвое ниже вне 01:00–04:00 и 06:00–10:00 UTC по будням. Китайские праздники не учитываются, поэтому оценка может быть немного завышена.", s => s.OffPeakDiscount, (s, v) => s.OffPeakDiscount = v);
    }
}
