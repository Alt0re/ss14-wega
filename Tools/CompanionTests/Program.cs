// SPDX-License-Identifier: GPL-3.0-only
// Stand-alone checks of the companion core. No game, no network, no costs.
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Content.Server.Roleplay;
using Content.Shared.Roleplay;

var passed = 0;
var failed = 0;
void Check(bool ok, string name)
{
    if (ok) passed++; else failed++;
    if (!ok || args.Contains("-v")) Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
}

T? Throws<T>(Action action) where T : Exception
{
    try { action(); } catch (T e) { return e; }
    return null;
}

TimeSpan At(double s) => TimeSpan.FromSeconds(s);
LlmResult Answer(string json, int input = 1000) => new(json, "stop", new LlmUsage(input, 50, 0, input, 0, true), At(1));
string Say(string text) => new JsonObject { ["actions"] = new JsonArray(new JsonObject { ["do"] = "say", ["text"] = text }) }.ToJsonString(CompanionJson.Options);
var temp = Directory.CreateTempSubdirectory("companion-tests").FullName;

// ---------------------------------------------------------------- settings
{
    var s = CompanionSettings.FromJson("""{"temperature":99,"model":"m","keepEvents":500,"maxEvents":40}""");
    Check(s.Temperature == new CompanionSettings().Temperature && s.Model == "m", "out of range setting falls back to default");
    Check(s.KeepEvents < s.MaxEvents, "keep is below max");
    var original = new CompanionSettings { Radio = true, Style = "сухо", DailyUsd = 1.5 };
    Check(original.Clone().ToJson() == original.ToJson(), "settings round trip");
    Check(SettingDef.All.Select(d => d.Key).Distinct().Count() == SettingDef.All.Length && SettingDef.All.All(d => d.Hint.Length > 10), "every setting has unique key and hint");
    Check(Throws<InvalidDataException>(() => SettingDef.ByKey["temperature"].Set(s, "NaN")) != null, "NaN rejected");
    SettingDef.ByKey["temperature"].Set(s, "1,3");
    Check(Math.Abs(s.Temperature - 1.3) < 1e-9, "comma decimal accepted");
    Check(!original.ToJson().Contains("key", StringComparison.OrdinalIgnoreCase), "settings never contain a key field");
}

// ---------------------------------------------------------------- Russian text
{
    (string, string)[] same = [("медотдел", "медотделе"), ("медотдел", "медотдела"), ("врач", "врачами"), ("станция", "станции"), ("станция", "станцией"), ("капитан", "капитану"), ("шаттл", "шаттлом"), ("унатхи", "унатхов"), ("двигатель", "двигателя"), ("обещал", "обещала"), ("химик", "химиков"), ("тоннель", "тоннелях")];
    foreach (var (a, b) in same)
        Check(RussianText.Stem(a) == RussianText.Stem(b), $"stem {a} = {b} ({RussianText.Stem(a)}/{RussianText.Stem(b)})");
    foreach (var (a, b) in new[] { ("бар", "барон"), ("капитан", "капитал"), ("врач", "вратарь") })
        Check(RussianText.Stem(a) != RussianText.Stem(b), $"stem {a} != {b}");
}

// ---------------------------------------------------------------- text splitting
{
    var steps = RpText.Split("*Кивает.* Привет! *садится* Как дела?");
    Check(string.Join('|', steps.Select(x => x.Type + ":" + x.Text)) == "me:кивает.|say:Привет!|me:садится|say:Как дела?", "stars split in order");
    steps = RpText.Split("Она подняла голову. «Опять ты?» Помолчала.");
    Check(steps.Select(x => x.Type).SequenceEqual(["me", "say", "me"]), "quoted prose split");
    Check(RpText.Split("Просто речь").Single().Type == "say", "plain is speech");
    Check(RpText.CleanSpeech("/ooc привет") == "ooc привет" && RpText.CleanSpeech(";помогите") == "помогите", "command and radio prefixes stripped");
    Check(RpText.CleanSpeech("— «Да»") == "Да", "dash and quotes stripped");
    Check(RpText.CleanEmote("*Эвелин улыбается*", "Эвелин Коул") == "улыбается", "own name removed from emote");
    Check(RpText.CleanEmote("***") == "" && RpText.Split("* *").Count == 0, "empty emote dropped");
    var longText = string.Concat(Enumerable.Repeat("Длинное предложение для проверки. ", 60));
    var chunks = RpText.Chunks(longText).ToList();
    Check(chunks.All(c => c.Length <= RpText.MaxLine && c.EndsWith('.')) && string.Join(" ", chunks) == longText.Trim(), "long text cut by sentences without loss");
    Check(RpText.Expand("{{char}} и {{User}}, <BOT>{{// тайна}}", "Лия", "Макс", new Random(1)) == "Лия и Макс, Лия", "macros");
    Check(new[] { "а", "б" }.Contains(RpText.Expand("{{random:а,б}}", "", "", new Random(1))) && int.Parse(RpText.Expand("{{roll:d6}}", "", "", new Random(1))) is >= 1 and <= 6, "random and roll macros");
    Check(RpText.Flatten("a\u202Eb\nc") == "ab c", "bidi controls and newlines flattened");
}

// ---------------------------------------------------------------- reply parser
{
    ParsedReply P(string s, bool cut = false) => ReplyParser.Parse(s, "Лия", cut);
    var r = P("""{"actions":[{"do":"me","text":"Лия кивает"},{"do":"approach","target":"p1"},{"do":"say","text":"Привет"}],"mood":"радость","remember":["Макс обещал кофе"]}""");
    Check(r.Steps.Select(x => x.Type).SequenceEqual(["me", "approach", "say"]) && r.Steps[0].Text == "кивает" && r.Mood == "радость" && r.Remember.Count == 1, "normal reply");
    Check(P("```json\n{\"actions\":[]}\n```").Steps.Count == 0, "fenced silence");
    Check(P("""{"actions":[{"type":"goto","target":"s1"},{"do":"nuke"},{"do":"sit"}]}""").Steps.Single().Type == "approach", "aliases, unknown and incomplete actions");
    Check(P("""{"actions":[{"do":"say","text":"*вздыхает* Ладно."}]}""").Steps.Select(x => x.Type).SequenceEqual(["me", "say"]), "emote inside speech is separated");
    var cutReply = P("""{"actions":[{"do":"say","text":"Первая"},{"do":"say","text":"Втор""", true);
    Check(cutReply.Steps.Single().Text == "Первая" && cutReply.Notes.Count > 0, "truncated JSON is repaired");
    Check(P("*машет* Эй!").Steps.Count == 2, "plain prose fallback");
    foreach (var bad in new[] { "", "   ", "{", "[1,2]", "{}", "{\"foo\":1}", "{\"actions\":" })
        Check(Throws<InvalidDataException>(() => P(bad)) != null, $"rejects «{bad}»");
    Check(P("{\"actions\":[" + string.Join(',', Enumerable.Repeat("{\"do\":\"stand\"}", 50)) + "]}").Steps.Count == ReplyParser.MaxSteps, "step limit");
    Check(P("""{"actions":[{"do":"wait","seconds":9999}]}""").Steps[0].Seconds == 15, "wait is bounded");
    Check(P("""{"actions":[{"do":"say","text":123},null,5,{"do":["x"]}]}""").Steps.Single().Text == "123", "odd types survive");
    var rnd = new Random(7);
    var seed = """{"actions":[{"do":"me","text":"a\"b"},{"do":"sit","target":"s1"}],"mood":"x","summary":"y"}""";
    var crash = 0;
    for (var i = 0; i < 20000; i++)
    {
        var c = seed.ToCharArray();
        for (var j = 0; j < 3; j++) c[rnd.Next(c.Length)] = "{}[]\",:\\ax0"[rnd.Next(11)];
        try { P(new string(c)[..rnd.Next(c.Length)]); } catch (InvalidDataException) { } catch { crash++; }
    }
    Check(crash == 0, $"fuzzing causes only expected errors ({crash})");
}

// ---------------------------------------------------------------- cards
{
    const string v2 = """
        {"spec":"chara_card_v2","spec_version":"2.0","data":{"name":"Лия","description":"{{char}} — врач","personality":"сухая","scenario":"медбей",
        "first_mes":"*смотрит* Привет, {{user}}.","mes_example":"<START>\n{{char}}: Хм.","creator_notes":"для автора","system_prompt":"пиши скупо","post_history_instructions":"",
        "alternate_greetings":["Ты опоздал."],"tags":["ss14"],"creator":"я","character_version":"1","extensions":{"other":{"keep":5}},
        "character_book":{"entries":[{"keys":["брат"],"content":"Брат погиб.","enabled":true,"insertion_order":5,"extensions":{"sticky":3,"probability":100}}]}}}
        """;
    var card = CharacterCard.Import(Encoding.UTF8.GetBytes(v2));
    Check(card.Name == "Лия" && card.AlternateGreetings.Count == 1 && card.Book!.Entries[0].Sticky == 3 && card.CreatorNotes == "для автора", "V2 import");
    var again = CharacterCard.Parse(card.ToJson());
    Check(again.ToJson() == card.ToJson() && again.ToJson().Contains("\"keep\": 5"), "round trip keeps unknown extensions");

    byte[] Png(params (string Key, string Json)[] texts)
    {
        var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        void Chunk(string type, byte[] body)
        {
            ms.Write([(byte) (body.Length >> 24), (byte) (body.Length >> 16), (byte) (body.Length >> 8), (byte) body.Length]);
            ms.Write(Encoding.ASCII.GetBytes(type)); ms.Write(body); ms.Write(new byte[4]);
        }
        Chunk("IHDR", new byte[13]);
        foreach (var (k, j) in texts)
            Chunk("tEXt", [.. Encoding.ASCII.GetBytes(k), 0, .. Encoding.ASCII.GetBytes(Convert.ToBase64String(Encoding.UTF8.GetBytes(j)))]);
        Chunk("IEND", []);
        return ms.ToArray();
    }

    var v3 = v2.Replace("chara_card_v2", "chara_card_v3").Replace("\"Лия\"", "\"Лия3\"");
    Check(CharacterCard.Import(Png(("chara", v2))).Name == "Лия", "PNG V2");
    Check(CharacterCard.Import(Png(("chara", v2), ("ccv3", v3))).Name == "Лия3", "PNG prefers V3 chunk");
    Check(Throws<InvalidDataException>(() => CharacterCard.Import(Png())) != null, "PNG without card");
    var png = Png(("chara", v2));
    var bad = 0;
    var rnd = new Random(3);
    for (var i = 0; i < 5000; i++)
    {
        var c = (byte[]) png.Clone();
        for (var j = 0; j < 4; j++) c[rnd.Next(8, 60)] = (byte) rnd.Next(256);
        try { CharacterCard.Import(c[..rnd.Next(8, c.Length)]); } catch (InvalidDataException) { } catch { bad++; }
    }
    Check(bad == 0, "corrupted PNG never crashes");
    var zip = new MemoryStream();
    using (var z = new ZipArchive(zip, ZipArchiveMode.Create, true))
    using (var w = new StreamWriter(z.CreateEntry("card.json").Open()))
        w.Write(v3);
    Check(CharacterCard.Import(zip.ToArray()).Name == "Лия3", "CHARX");
    Check(CharacterCard.Parse("""{"name":"Старый","description":"x","first_mes":"y","personality":"","scenario":"","mes_example":""}""").FirstMessage == "y", "V1 flat card");
    var old = CharacterCard.Parse("""{"name":"Эва","male":true,"lore":[{"keys":["кпк"],"text":"Карта"}]}""");
    Check(old.Male && old.Book!.Entries.Count == 1, "format of the first companion version");
    foreach (var broken in new[] { "", "[]", "{}", "{\"name\":\"\"}", "{\"name\":\"[]\"}", "nope" })
        Check(Throws<InvalidDataException>(() => CharacterCard.Parse(broken)) != null, $"card rejects «{broken}»");
    Check(Throws<InvalidDataException>(() => CharacterCard.Import([0xFF, 0xFE, 0x7B])) != null, "non UTF-8 card");
    Check(CharacterCard.Parse("""{"name":"[color=red]Зло[/color]"}""").Name.IndexOfAny(['[', ']']) < 0, "markup removed from name");

    var warnings = new List<string>();
    var tokens = new TokenEstimator();
    var big = CharacterCard.Parse("""{"name":"Б"}""");
    big.Description = string.Concat(Enumerable.Repeat("Описание персонажа. ", 40));
    big.ExampleDialogues = string.Concat(Enumerable.Repeat("Пример реплики. ", 400));
    var text = PromptBuilder.BuildCard(big, x => x, tokens, 600, warnings);
    Check(tokens.Count(text) <= 620 && text.Contains(big.Description.Trim()) && warnings.Count == 1, "examples are shortened before description, with a warning");
}

// ---------------------------------------------------------------- lorebook
{
    var tokens = new TokenEstimator();
    LoreEngine Engine(params LoreEntry[] e) => new([new Lorebook { Entries = [.. e] }], 4, 2, tokens, new Random(5));
    List<string> Run(LoreEngine en, int n, string text, LoreContext? c = null, int budget = 400) =>
        en.Activate(text.Split('|'), n, c ?? new LoreContext(), budget, 2).Select(a => a.Entry.Title).ToList();

    var med = new LoreEntry { Title = "мед", Keys = ["медотдел"], Synonyms = ["медбей"], Content = "Лечат тут." };
    Check(Run(Engine(med), 1, "Я был в медотделе").Count == 1 && Run(Engine(med), 1, "иду из медбея").Count == 1 && Run(Engine(med), 1, "иду в бар").Count == 0, "word forms and synonyms");
    Check(Run(Engine(new LoreEntry { Title = "бар", Keys = ["бар"], Content = "x" }), 1, "барон и барабан").Count == 0, "short key needs a whole word");
    Check(Run(Engine(new LoreEntry { Title = "гв", Keys = ["главный врач"], Content = "x" }), 1, "позови главного врача!").Count == 1, "phrase key");
    LoreEntry Logic(LoreLogic l) => new() { Title = "л", Keys = ["кот"], SecondaryKeys = ["рыжий", "толстый"], Selective = true, Logic = l, Content = "x" };
    Check(Run(Engine(Logic(LoreLogic.AndAny)), 1, "рыжий кот").Count == 1 && Run(Engine(Logic(LoreLogic.AndAll)), 1, "рыжий кот").Count == 0 &&
        Run(Engine(Logic(LoreLogic.NotAny)), 1, "рыжий кот").Count == 0 && Run(Engine(Logic(LoreLogic.NotAll)), 1, "рыжий кот").Count == 1 &&
        Run(Engine(Logic(LoreLogic.NotAll)), 1, "рыжий толстый кот").Count == 0, "four secondary key modes");
    var sticky = Engine(new LoreEntry { Title = "s", Keys = ["ключ"], Content = "x", Sticky = 3, Cooldown = 5 });
    Check(Run(sticky, 10, "ключ").Count == 1 && Run(sticky, 12, "нет").Count == 1 && Run(sticky, 13, "нет").Count == 0 &&
        Run(sticky, 15, "ключ").Count == 0 && Run(sticky, 18, "ключ").Count == 1, "sticky then cooldown");
    Check(Run(Engine(new LoreEntry { Title = "d", Keys = ["ключ"], Content = "x", Delay = 5 }), 4, "ключ").Count == 0, "delay");
    var chain = Engine(new LoreEntry { Title = "1", Keys = ["альфа"], Content = "про бета" }, new LoreEntry { Title = "2", Keys = ["бета"], Content = "про гамма" },
        new LoreEntry { Title = "3", Keys = ["гамма"], Content = "про дельта" }, new LoreEntry { Title = "4", Keys = ["дельта"], Content = "про альфа" });
    Check(Run(chain, 1, "альфа").Order().SequenceEqual(["1", "2", "3"]), "recursion is limited to two passes");
    Check(Run(Engine(new LoreEntry { Title = "1", Keys = ["альфа"], Content = "бета", PreventRecursion = true }, new LoreEntry { Title = "2", Keys = ["бета"], Content = "x" }), 1, "альфа").Count == 1, "prevent recursion");
    var group = new[] { new LoreEntry { Title = "a", Keys = ["к"], Content = "x", Group = "g" }, new LoreEntry { Title = "b", Keys = ["к"], Content = "y", Group = "g" } };
    Check(Enumerable.Range(0, 30).All(_ => Run(Engine(group), 1, "к").Count == 1), "exclusive group gives one winner");
    group[1].GroupOverride = true;
    Check(Run(Engine(group), 1, "к").Single() == "b", "group override");
    var chance = new LoreEntry { Title = "p", Keys = ["к"], Content = "x", Probability = 30 };
    var engine = Engine(chance);
    var hits = Enumerable.Range(0, 1000).Count(i => Run(engine, i, "к").Count == 1);
    Check(hits is > 230 and < 370, $"probability 30% → {hits / 10}%");
    var heavy = Enumerable.Range(0, 20).Select(i => new LoreEntry { Title = i.ToString(), Keys = ["к"], Order = i, Content = string.Concat(Enumerable.Repeat("слово ", 40)) }).ToArray();
    var kept = Run(Engine(heavy), 1, "к");
    Check(kept.Count is > 1 and < 7 && kept[0] == "19", "budget keeps highest priority");
    Check(Run(Engine(new LoreEntry { Title = "j", Keys = ["к"], Content = "x", Jobs = ["Doctor"] }), 1, "к", new LoreContext("Engineer")).Count == 0 &&
        Run(Engine(new LoreEntry { Title = "j", Keys = ["к"], Content = "x", Jobs = ["Doctor"] }), 1, "к", new LoreContext("MedicalDoctor")).Count == 1, "job condition");
    Check(Run(Engine(new LoreEntry { Title = "r", Keys = ["/код\\s+\\d+/i"], Content = "x" }), 1, "КОД 42").Count == 1, "regex key");
    var watch = System.Diagnostics.Stopwatch.StartNew();
    Run(Engine(new LoreEntry { Title = "r", Keys = ["/(a+)+$/"], Content = "x" }, new LoreEntry { Title = "b", Keys = ["/(/"], Content = "x" }), 1, new string('a', 40) + "!");
    Check(watch.ElapsedMilliseconds < 500, "evil regex is stopped, broken one ignored");

    var st = Lorebook.Parse("""{"entries":{"0":{"uid":0,"key":["кот","кошка"],"keysecondary":[],"comment":"Коты","content":"Мяу","constant":false,"selective":true,"selectiveLogic":0,"order":50,"disable":false,"probability":40,"useProbability":false,"sticky":null,"group":"","scanDepth":null,"delayUntilRecursion":0},"1":{"key":["x"],"content":"выкл","disable":true}}}""");
    Check(st.Entries.Count == 2 && st.Entries[0].Probability == 100 && !st.Entries[1].Enabled && st.Entries[0].Title == "Коты", "SillyTavern World Info import");
    Check(Lorebook.Parse(st.ToJson()).ToJson() == st.ToJson(), "lorebook round trip");
    var decorated = Lorebook.Parse("""{"spec":"lorebook_v3","data":{"entries":[{"keys":["a"],"content":"@@scan_depth 7\n@@exclude_keys b\nТекст","enabled":true,"insertion_order":1,"use_regex":false,"extensions":{}}]}}""").Entries[0];
    Check(decorated.ScanDepth == 7 && decorated.Content == "Текст" && decorated.Logic == LoreLogic.NotAny && decorated.Selective, "V3 lorebook with decorators");
    Check(Throws<InvalidDataException>(() => Lorebook.Parse("{}")) != null && Throws<InvalidDataException>(() => Lorebook.Parse("{{")) != null, "bad lorebook rejected");

    var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../Resources/Companion"));
    foreach (var file in Directory.Exists(Path.Combine(root, "lorebooks")) ? Directory.GetFiles(Path.Combine(root, "lorebooks"), "*.json") : [])
    {
        var book = Lorebook.Parse(File.ReadAllText(file));
        Check(book.Entries.Count > 0 && book.Entries.All(e => (e.Constant || e.Keys.Count > 0) && tokens.Count(e.Content) <= 110), $"{Path.GetFileName(file)}: {book.Entries.Count} entries, all short and with keys");
    }
    foreach (var file in Directory.Exists(Path.Combine(root, "characters")) ? Directory.GetFiles(Path.Combine(root, "characters"), "*.json") : [])
        Check(CharacterCard.Import(File.ReadAllBytes(file)).FirstMessage.Length > 0, $"sample card {Path.GetFileName(file)}");
}

// ---------------------------------------------------------------- long-term memory
{
    var path = Path.Combine(temp, "memory.db");
    var a = new MemoryScope("лия", "макс", "");
    using (var store = new MemoryStore(path))
    {
        store.Add(a, "Макс обещал принести кофе после смены");
        store.Add(a, "Макс боится космоса");
        store.Add(a, "Лия рассказала про погибшего брата");
        for (var i = 0; i < 50; i++) store.Add(a, $"Обычный разговор номер {i} про погоду{i}");
        Check(store.Recall(a, "где мой кофе?", 5).FirstOrDefault()?.Text.Contains("кофе") == true, "recall by word");
        Check(store.Recall(a, "расскажи о брате", 5).FirstOrDefault()?.Text.Contains("брата") == true, "recall by word form");
        Check(store.Recall(a, "синхрофазотрон", 5).Count == 0, "irrelevant query recalls nothing");
        Check(store.List(a)[0].Kind == "promise" && store.List(a)[1].Kind == "preference", "local classification");
        var before = store.List(a).Count;
        store.Add(a, "Макс обещал принести кофе после смены.");
        Check(store.List(a).Count == before, "duplicate merged");
        store.Add(a, "Макс любит крепкий чёрный чай");
        store.Add(a, "Макс не любит крепкий чёрный чай");
        Check(store.List(a).Count == before + 2, "negation is not a duplicate");
        Check(store.Recall(a with { Player = "иван" }, "кофе", 5).Count == 0 && store.Recall(a with { Character = "борг" }, "кофе", 5).Count == 0 &&
            store.Recall(a with { Scenario = "другой" }, "кофе", 5).Count == 0, "scopes are isolated");
        var id = store.List(a)[1].Id;
        Check(store.Update(a, id, "Макс панически боится космоса", true) && store.Recall(a, "погода", 5)[0].Id == id, "edited and pinned memory always recalled");
        Check(!store.Delete(a with { Player = "иван" }, id) && !store.Update(a with { Player = "иван" }, id, "x", false), "other scope cannot edit");
    }

    using (var store = new MemoryStore(path))
    {
        Check(store.List(a).Any(m => m.Pinned && m.Text.Contains("панически")), "memory survives restart");
        store.Delete(a, store.List(a).First(m => m.Pinned).Id);
        Check(!store.List(a).Any(m => m.Pinned), "delete");
        store.Add(a, "'); DROP TABLE memories; --");
        Check(store.List(a).Any(m => m.Text.Contains("DROP")), "SQL text is just text");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 100; i++) store.Recall(a, "кофе после смены про погоду", 5);
        Check(watch.ElapsedMilliseconds < 1000, $"recall is fast ({watch.ElapsedMilliseconds / 100.0} ms)");
    }
}

// ---------------------------------------------------------------- conversation timing
{
    var settings = new CompanionSettings { SilenceSeconds = 60, MaxInitiatives = 2, LongTermMemory = false };
    Conversation New(CompanionSettings? s = null) => new(CharacterCard.Parse("""{"name":"Лия","description":"Врач","first_mes":"*смотрит* Привет, {{user}}."}"""), new Persona { Name = "Макс" }, [], s ?? settings);
    var c = New();
    Check(!c.Ready(At(30), true), "no call right after spawn");
    c.Hear(At(40), "Макс", "say", "Привет");
    c.Hear(At(41), "Макс", "me", "машет");
    Check(!c.Ready(At(42), true) && c.Ready(At(43), true), "messages are batched");
    var t = c.Begin(At(43), SceneView.Empty);
    Check(t.Request.Messages[^1].Content.Contains("Макс говорит: Привет") && t.Request.Messages[^1].Content.Contains("Макс *машет*"), "speech and emote are told apart");
    Check(!c.Ready(At(44), true), "one request per batch");
    c.Accept(t, Answer(Say("Здравствуй")));
    Check(c.Ready(At(104), true) && c.Begin(At(104), SceneView.Empty).Kind == TurnKind.Initiative, "initiative after silence");
    Check(!c.Ready(At(200), true) && c.Ready(At(225), true), "second initiative waits twice as long");
    c.Begin(At(225), SceneView.Empty);
    Check(!c.Ready(At(1e6), true), "initiatives are limited");
    var chatty = New();
    for (var i = 0; i < 30; i++) chatty.Hear(At(i), "Макс", "say", "ещё");
    Check(chatty.Ready(At(29), true), "endless typing cannot postpone the answer forever");
    var away = New();
    away.Hear(At(1), "Макс", "say", "Привет");
    Check(!away.Ready(At(50), false) && !away.Ready(At(51), true), "player left: request dropped");
    for (var i = 0; i < 100000; i += 10) if (away.Ready(At(i), false)) Check(false, "request without player");
    Check(!New(new CompanionSettings { Autonomy = "reactive" }).Ready(At(1e6), true), "reactive mode never starts first");
    Check(New().Greeting().Select(x => x.Type + ":" + x.Text).SequenceEqual(["me:смотрит", "say:Привет, Макс."]), "greeting without API");

    // Failures
    var f = New();
    f.Hear(At(0), "Макс", "say", "Привет");
    var turn = f.Begin(At(3), SceneView.Empty);
    Check(f.Fail(At(4), turn, new LlmException(LlmError.BadReply, "x")) && f.Ready(At(8), true), "bad reply retried once");
    turn = f.Begin(At(8), SceneView.Empty);
    f.Fail(At(9), turn, new LlmException(LlmError.BadReply, "x"));
    Check(!f.Ready(At(12), true) && f.Ready(At(20), true), "then backoff");
    var calls = 0;
    for (var i = 20d; i < 5000; i++)
    {
        if (!f.Ready(At(i), true)) continue;
        calls++;
        f.Fail(At(i), f.Begin(At(i), SceneView.Empty), new LlmException(LlmError.Server, "x"));
    }
    Check(calls <= 3, $"server failure does not loop ({calls})");
    f.Hear(At(6000), "Макс", "say", "Ау");
    Check(f.Ready(At(6010), true), "new input restarts after failures");
    f.Fail(At(6010), f.Begin(At(6010), SceneView.Empty), new LlmException(LlmError.Balance, "нет денег"));
    f.Hear(At(6020), "Макс", "say", "Ау");
    Check(f.Paused == "нет денег" && !f.Ready(At(9999), true), "no balance pauses");
    f.Resume();
    Check(f.Ready(At(9999), true), "resume keeps pending input");

    // Interruption
    var q = New();
    q.Did(new Step("say", "Раз"));
    q.Interrupted([new Step("approach", Target: "s1"), new Step("say", "Очень важная мысль")]);
    q.Hear(At(1), "Макс", "say", "Стой!");
    Check(q.Begin(At(9), SceneView.Empty).Request.Messages.Any(m => m.Content.Contains("Очень важная мысль")), "character knows it was interrupted");
    q.Did(new Step("approach", Target: "s1"), "Стул");
    Check(q.Begin(At(20), SceneView.Empty).Request.Messages.Any(m => m.Role == "assistant" && m.Content.Contains("\"target\":\"Стул\"")), "confirmed action in history");
    var repeat = New();
    repeat.Did(new Step("say", "Я уже говорила тебе об этом"));
    repeat.Hear(At(1), "Макс", "say", "а?");
    Check(repeat.Accept(repeat.Begin(At(9), SceneView.Empty), Answer(Say("Я уже говорила тебе об этом!"))).Steps.Count == 0, "verbatim repeat removed");
    var saved = repeat.Export();
    var copy = New();
    copy.Import(ConversationState.Parse(saved.ToJson()));
    Check(copy.Events.SequenceEqual(repeat.Events), "state survives save and load");
}

// ---------------------------------------------------------------- HTTP provider
{
    const string key = "sk-very-secret-value";
    var http = new Stub();
    using var client = new HttpClient(http);
    HttpLlmProvider Provider(CompanionSettings? s = null, string? k = key) => new(s ?? new CompanionSettings { TimeoutSeconds = 5 }, k, client);
    var request = new LlmRequest([new("system", "json"), new("user", "привет")], 1.2, 300);
    http.Reply = (200, "\n\n" + """{"choices":[{"finish_reason":"stop","message":{"content":"{\"actions\":[]}"}}],"usage":{"prompt_tokens":1000,"completion_tokens":20,"prompt_cache_hit_tokens":768,"prompt_cache_miss_tokens":232}}""");
    var ok = await Provider().Complete(request, default);
    var sent = JsonNode.Parse(http.LastBody)!;
    Check(ok.Usage is { Input: 1000, CacheHit: 768, CacheMiss: 232, Output: 20 }, "usage parsed after keep-alive lines");
    Check((string) sent["model"]! == "deepseek-flash" && (string) sent["thinking"]!["type"]! == "disabled" && (string) sent["response_format"]!["type"]! == "json_object" &&
        (int) sent["max_tokens"]! == 300 && http.LastUrl == "https://api.deepseek.com/chat/completions", "DeepSeek request format");
    Check(http.LastAuth == "Bearer " + key && !http.LastBody.Contains(key), "key only in the header");
    await new HttpLlmProvider(new CompanionSettings { Provider = "custom", Endpoint = "http://127.0.0.1:1234/v1/chat/completions", Model = "m", JsonMode = false }, null, client).Complete(request, default);
    sent = JsonNode.Parse(http.LastBody)!;
    Check(sent["thinking"] == null && sent["response_format"] == null && http.LastAuth == null, "generic server gets no DeepSeek fields");

    async Task<LlmException> Fails(int code, string body)
    {
        http.Reply = (code, body);
        try { await Provider().Complete(request, default); } catch (LlmException e) { return e; }
        throw new Exception("no failure for " + code);
    }

    foreach (var (code, kind, fatal) in new[] { (400, LlmError.BadRequest, true), (401, LlmError.Auth, true), (402, LlmError.Balance, true), (422, LlmError.BadRequest, true),
                 (429, LlmError.RateLimit, false), (500, LlmError.Server, false), (503, LlmError.Server, false) })
    {
        var e = await Fails(code, "{\"error\":{\"message\":\"key " + key + " is wrong\"}}");
        Check(e.Kind == kind && e.Fatal == fatal && !e.Message.Contains(key), $"HTTP {code} → {kind}, key hidden");
    }

    string Body(string content, string finish = "stop") => new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["finish_reason"] = finish, ["message"] = new JsonObject { ["content"] = content } }), ["usage"] = new JsonObject { ["prompt_tokens"] = 10, ["completion_tokens"] = 5 } }.ToJsonString();
    var empty = await Fails(200, Body("     "));
    Check(empty.Kind == LlmError.Empty && empty.Usage.Input == 10, "blank answer detected and still billed");
    Check((await Fails(200, Body("x", "content_filter"))).Kind == LlmError.Filtered, "content filter");
    Check((await Fails(200, "<html>")).Kind == LlmError.BadReply && (await Fails(200, "{\"choices\":[]}")).Kind == LlmError.BadReply, "not a completion");
    http.Hang = true;
    var slow = new CompanionSettings();
    slow.TimeoutSeconds = 1;
    try { await Provider(slow).Complete(request, default); Check(false, "timeout"); } catch (LlmException e) { Check(e.Kind == LlmError.Timeout, "timeout"); }
    using (var cancel = new CancellationTokenSource(50))
    {
        try { await Provider().Complete(request, cancel.Token); Check(false, "cancel"); } catch (OperationCanceledException) { Check(true, "cancel"); }
    }
    http.Hang = false;
    http.Break = true;
    try { await Provider().Complete(request, default); Check(false, "network"); } catch (LlmException e) { Check(e.Kind == LlmError.Network, "network error"); }
    http.Break = false;
    foreach (var url in new[] { "http://example.org/v1", "https://u:p@example.org/", "https://example.org/?key=1", "ftp://x", "" })
        Check(Throws<LlmException>(() => HttpLlmProvider.ValidateEndpoint(url)) != null, $"endpoint rejected «{url}»");
    Check(HttpLlmProvider.ValidateEndpoint("http://192.168.1.5:5001/v1/chat/completions").Port == 5001, "LAN model allowed");
    Check(Throws<LlmException>(() => Provider(k: null)) != null, "DeepSeek needs a key");
    Check(HttpLlmProvider.ParseBalance("""{"is_available":true,"balance_infos":[{"currency":"USD","total_balance":"1.50"}]}""") == "Баланс: 1.50 USD.", "balance");
}

// ---------------------------------------------------------------- costs
{
    var s = new CompanionSettings { SessionUsd = 0.01, DailyUsd = 0.02, HourlyRequests = 5 };
    var peak = new DateTime(2026, 12, 30, 2, 0, 0, DateTimeKind.Utc);
    var usage = new LlmUsage(1_000_000, 1_000_000, 500_000, 500_000, 0, true);
    Check(Math.Abs(UsageTracker.Cost(s, usage, peak) - (0.003 + 0.15 + 1.2)) < 1e-9, "peak price");
    Check(Math.Abs(UsageTracker.Cost(s, usage, peak.AddHours(3)) - (0.003 + 0.15 + 1.2) / 2) < 1e-9, "off-peak price");
    Check(!UsageTracker.IsPeak(new DateTime(2027, 1, 2, 2, 0, 0, DateTimeKind.Utc)), "weekend is off-peak");
    var u = new UsageTracker();
    for (var i = 0; i < 5; i++) u.Started(peak);
    Check(u.Blocked(s, peak)?.Contains("час") == true && u.Blocked(s, peak.AddHours(1.1)) == null, "hourly limit");
    u.Finished(s, new LlmUsage(10000, 8000, 0, 10000, 0, true), At(2), peak);
    Check(u.Blocked(s, peak.AddHours(2))?.Contains("сессию") == true, "session limit");
    u.ResetSession();
    Check(u.Blocked(s, peak.AddHours(2)) == null, "new session");
    u.Failed(s, new LlmUsage(10000, 8000, 0, 10000, 0, true), peak);
    u.ResetSession();
    var loaded = new UsageTracker();
    loaded.Load(u.ToJson());
    Check(loaded.Blocked(s, peak.AddHours(2))?.Contains("суточный") == true, "daily limit survives restart and counts failed answers");
    Check(loaded.Blocked(s, peak.AddDays(1)) == null, "next day");
}

// ---------------------------------------------------------------- 150 message dialogue
{
    var settings = new CompanionSettings { SilenceSeconds = 240 };
    using var store = new MemoryStore(Path.Combine(temp, "sim.db"));
    var card = CharacterCard.Parse("""{"name":"Лия Норд","description":"Лия, 31 год, хирург. Резкая и упрямая, ненавидит жалость. Маркер-характера.","personality":"Холодная, прямая.","scenario":"Ночная смена."}""");
    card.Description += string.Concat(Enumerable.Repeat(" Она много лет работает на станциях и не доверяет корпорации.", 12));
    var lore = new Lorebook
    {
        Entries =
        [
            new LoreEntry { Title = "Медотдел", Keys = ["медотдел"], Content = "ЛОР-МЕД: здесь лечат экипаж.", Sticky = 4 },
            new LoreEntry { Title = "Ядерный диск", Keys = ["ядерный диск"], Content = "ЛОР-ДИСК: хранится у капитана." },
        ],
    };
    var conversation = new Conversation(card, new Persona { Name = "Макс", Description = "Инженер.", Relationship = "давние коллеги" }, [lore], settings, store, random: new Random(1));
    var usage = new UsageTracker();
    var rnd = new Random(42);
    var topics = new[] { "Генератор опять барахлит.", "В баре сегодня пусто.", "Ты веришь в удачу?", "Кажется, шаттл задерживается.", "Я нашёл старый журнал.", "Дверь в тоннеле заклинило." };
    int requests = 0, failures = 0, summaries = 0, played = 0, interruptions = 0;
    var inputs = new List<int>();
    var cached = new List<double>();
    var loreOn = new List<int>();
    var scene = new SceneView("Медотдел", "сидишь", "книга", "", [new("p1", "person", "Макс", 1.2, "стоит"), new("s1", "seat", "стул", 2)]);
    var previous = "";
    var promiseSeen = false;
    var now = 0d;
    for (var i = 0; i < 150; i++)
    {
        now += 12 + rnd.Next(10);
        var text = i switch
        {
            5 => "Обещаю, после смены принесу тебе синий кристалл.",
            40 => "Пойдём в медотдел, там спокойнее.",
            120 => "Помнишь, что я обещал про кристалл?",
            _ => $"{topics[rnd.Next(topics.Length)]} Мысль номер {i}.",
        };
        conversation.Hear(At(now), "Макс", i % 5 == 3 ? "me" : "say", text);
        for (var attempt = 0; attempt < 6; attempt++)
        {
            now += 3;
            if (!conversation.Ready(At(now), true))
                continue;
            var turn = conversation.Begin(At(now), scene);
            requests++;
            var full = string.Join('\n', turn.Request.Messages.Select(m => m.Role + m.Content));
            inputs.Add(turn.Report.Total);
            var same = 0;
            while (same < full.Length && same < previous.Length && full[same] == previous[same]) same++;
            if (previous.Length > 0) cached.Add((double) same / full.Length);
            previous = full;
            if (full.Contains("ЛОР-МЕД")) loreOn.Add(i);
            if (!full.Contains("Маркер-характера")) Check(false, $"card missing in request {requests}");
            if (full.Contains("ЛОР-ДИСК")) Check(false, "irrelevant lore was sent");
            if (i == 120) promiseSeen = turn.Request.Messages[^1].Content.Contains("[Ты помнишь]") && turn.Request.Messages[^1].Content.Contains("синий кристалл");
            usage.Started(DateTime.UtcNow);
            // Every eleventh request breaks in one of four ways.
            if (requests % 11 == 0)
            {
                failures++;
                var error = new[] { LlmError.BadReply, LlmError.Timeout, LlmError.Empty, LlmError.Server }[requests / 11 % 4];
                conversation.Fail(At(now), turn, new LlmException(error, "сбой"));
                usage.Failed(settings, default, DateTime.UtcNow);
                continue;
            }

            var answer = new JsonObject { ["actions"] = new JsonArray(new JsonObject { ["do"] = "me", ["text"] = $"поправляет перчатку {i}." }, new JsonObject { ["do"] = "say", ["text"] = $"Мне всё равно, что ты думаешь об этом. Ответ {i}." }), ["mood"] = "раздражение" };
            if (i == 5) answer["remember"] = new JsonArray("Макс обещал принести синий кристалл после смены");
            if (turn.AsksSummary) { summaries++; if (summaries % 3 != 0) answer["summary"] = $"Макс и Лия говорили о работе, часть {summaries}. Напряжение растёт."; }
            var reply = conversation.Accept(turn, Answer(answer.ToJsonString(CompanionJson.Options), turn.Report.Total));
            usage.Finished(settings, new LlmUsage(turn.Report.Total, 80, 0, turn.Report.Total, 0, true), At(1), DateTime.UtcNow);
            if (i % 10 == 7)
            {
                interruptions++;
                conversation.Did(reply.Steps[0]);
                conversation.Interrupted(reply.Steps.Skip(1).ToList());
            }
            else foreach (var s in reply.Steps) { conversation.Did(s); played++; }
        }
    }

    var silence = 0;
    for (var t = 0; t < 6 * 3600; t++)
    {
        if (!conversation.Ready(At(now + t), true)) continue;
        silence++;
        conversation.Accept(conversation.Begin(At(now + t), scene), Answer("""{"actions":[]}"""));
    }

    var early = inputs.Skip(40).Take(40).Average();
    var late = inputs.TakeLast(40).Average();
    Check(requests <= 150 + failures && requests >= 140, $"requests {requests} for 150 messages with {failures} failures");
    Check(inputs.Max() <= settings.ContextBudget, $"largest request {inputs.Max()} of {settings.ContextBudget}");
    Check(late < early * 1.15, $"size is stable: {early:0} → {late:0}");
    Check(promiseSeen, "promise from message 5 is recalled at message 120");
    Check(loreOn.Count > 0 && loreOn.Min() == 40 && loreOn.Max() < 50, $"lore active only near its topic ({string.Join(',', loreOn.Distinct())})");
    Check(conversation.Summaries.Count > 0 && summaries >= 3, $"summaries {summaries}, kept {conversation.Summaries.Count}");
    Check(conversation.Events.Count <= settings.MaxEvents * 3, $"events {conversation.Events.Count}");
    Check(silence == settings.MaxInitiatives, $"six hours of silence cost {silence} requests");
    Check(cached.Average() > 0.6, $"average stable prefix {cached.Average():P0}");
    Check(played > 200 && interruptions == 15 - 0, $"played {played}, interrupted {interruptions}");
    Console.WriteLine($"Simulation: {requests} requests, input avg {inputs.Average():0} / max {inputs.Max()} tokens (estimated), stable prefix {cached.Average():P0}, summaries {summaries}, failures {failures}.");
}

Console.WriteLine($"{passed} passed, {failed} failed.");
try { Directory.Delete(temp, true); } catch (IOException) { }
return failed == 0 ? 0 : 1;

sealed class Stub : HttpMessageHandler
{
    public (int Code, string Body) Reply;
    public bool Hang, Break;
    public string LastBody = "", LastUrl = "";
    public string? LastAuth;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
    {
        if (Break) throw new HttpRequestException(HttpRequestError.ConnectionError);
        if (Hang) await Task.Delay(-1, token);
        LastBody = req.Content == null ? "" : await req.Content.ReadAsStringAsync(token);
        LastUrl = req.RequestUri!.ToString();
        LastAuth = req.Headers.Authorization?.ToString();
        return new HttpResponseMessage((HttpStatusCode) Reply.Code) { Content = new StringContent(Reply.Body) };
    }
}
