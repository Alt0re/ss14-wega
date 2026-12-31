// SPDX-License-Identifier: GPL-3.0-only
using Content.Server.Roleplay;
using System.Net;
using System.Text.Json;

var passed = 0;
void Check(bool ok, string name)
{
    if (!ok) throw new Exception(name);
    Console.WriteLine($"PASS {++passed} {name}");
}

void Reject(Action action, string name)
{
    try { action(); }
    catch (Exception e) when (e is InvalidDataException or JsonException)
    {
        Check(true, name);
        return;
    }
    throw new Exception(name);
}

var card = CompanionCard.Parse("""
    {"data":{"name":"Лия","description":"Врач","idleSeconds":180,
     "lore":[{"keys":["мед"],"text":"Информация о медицине"},{"keys":["бриг"],"text":"Секрет"}]}}
    """);
var scene = new Scene("Гость", false, null, [
    new("player", "player", "Гость", 3), new("s1", "seat", "Стул", 1), new("i1", "item", "Книга", 1)]);
var d = new Dialogue(card);
TimeSpan At(int t) => TimeSpan.FromSeconds(t);
Check(!d.Ready(At(500)), "no spontaneous call on spawn");
d.Input(At(0), "say", "Где мед?");
d.Input(At(1), "me", "машет");
Check(!d.Ready(At(2)) && d.Ready(At(3)), "batch deadline");
var (rules, data, idle) = d.Begin(At(3), scene);
Check(rules.Contains("Лия") && !rules.Contains("машет") && data.Contains("машет") &&
    data.Contains("медицине") && !data.Contains("Секрет"), "card, separated user data and selective lore");
Check(!idle && !d.Ready(At(182)) && d.Ready(At(183)), "idle delay");
Check(d.Begin(At(183), scene).Idle && !d.Ready(At(999)), "only one idle turn");
d.Input(At(184), "say", "Привет");
Check(!d.Ready(At(186)) && d.Ready(At(188)), "cooldown");
d.Backoff(At(188));
Check(!d.Ready(At(217)), "error backoff");
var free = new Dialogue(new CompanionCard());
for (var i = 0; i < 20; i++) free.Input(At(i), "say", new string('a', 500));
Check(free.Count == 12 && free.Ready(At(19)), "bounded history, no starvation");
Check(free.Begin(At(19), scene).User.Length < 5000 && !free.Ready(At(9999)), "truncation and default idle off");
Check(Dialogue.Validate("""{"actions":[]}""", scene).Length == 0, "silence");
Check(Dialogue.Validate("""{"actions":[{"type":"me","text":"кивает."}]}""", scene)[0].Type == "me", "silent emote");
Check(Dialogue.Validate("""{"actions":[{"type":"stand"},{"type":"approach","target":"s1"},{"type":"sit","target":"s1"},{"type":"say","text":"Привет"}]}""", scene).Length == 4, "physical queue");
foreach (var bad in new[] {
    """{"type":"cmd","text":"admin"}""", """{"type":"approach","target":"123"}""",
    """{"type":"take","target":"s1"}""", """{"type":"say","text":" /admin"}""",
    """{"type":"me","text":"hello\ncmd"}""", """{"type":"stand","extra":3}""", "null" })
    Reject(() => Dialogue.Validate("{\"actions\":[" + bad + "]}", scene), "reject " + bad);
Reject(() => Dialogue.Validate("""{"actions":[{},{},{},{},{},{}]}""", scene), "too many steps");
Reject(() => CompanionCard.Parse("""{"idleSeconds":5}"""), "idle spam");
Reject(() => new CompanionApi("http://example.org", "model", "secret"), "plaintext remote");
Reject(() => new CompanionApi("https://example.org/?key=foo", "model", null), "URL secret");
Check(CompanionApi.Demo("say", false, scene)[0].Type == "approach" &&
    CompanionApi.Demo("me", false, scene).All(x => x.Type != "say"), "offline responses");
Check(CompanionApi.Demo("say", false, scene, "Присядь!").Last().Type == "sit", "offline seating");
Check(CompanionApi.Demo("say", false, scene, "Встань").First().Type == "stand", "offline standing");
var moving = new Dialogue(card);
moving.Input(At(0), "say", "Привет");
moving.LeaveScene();
Check(!moving.Ready(At(999)), "no stale requests after losing sight");
var example = Path.Combine(AppContext.BaseDirectory, "../../../../Companion/card.example.json");
Check(CompanionCard.Parse(File.ReadAllText(example)).Lore.Length == 3, "example card");
Reject(() => Dialogue.Validate("""{"actions":[{"type":"say","text":"+mind"}]}""", scene), "no mind prefix");
using var client = new HttpClient(new Stub());
var api = new CompanionApi("http://127.0.0.1:1234/v1/chat/completions", "test", "dummy", client);
var response = await api.Respond(rules, data, scene, CancellationToken.None);
Check(response.Single().Text == "Привет!", "HTTP contract and parsing");
Console.WriteLine($"{passed} checks passed.");

sealed class Stub : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
    {
        var str = await req.Content!.ReadAsStringAsync(token);
        using var doc = JsonDocument.Parse(str);
        if (req.Method != HttpMethod.Post || req.Headers.Authorization?.ToString() != "Bearer dummy" ||
            str.Contains("dummy") || doc.RootElement.GetProperty("messages").GetArrayLength() != 2)
            throw new Exception("invalid request");
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                {"choices":[{"message":{"content":"{\"actions\":[{\"type\":\"say\",\"text\":\"Привет!\"}]}"}}]}
                """, System.Text.Encoding.UTF8, "application/json")
        };
    }
}
