// SPDX-License-Identifier: GPL-3.0-only
#nullable enable
using Content.IntegrationTests.Fixtures;
using Content.IntegrationTests.Fixtures.Attributes;
using Content.Server.Chat.Systems;
using Content.Server.Roleplay;
using Content.Shared.Chat;
using Content.Shared.NPC;
using Content.Shared.Nutrition.Components;
using Robust.Shared.GameObjects;

namespace Content.IntegrationTests.Tests.Chat;

public sealed class CompanionTest : GameTest
{
    public override PoolSettings PoolSettings => new() { Connected = true, DummyTicker = false };

    [SidedDependency(Side.Server)] private readonly CompanionSystem _companion = default!;
    [SidedDependency(Side.Server)] private readonly ChatSystem _chat = default!;

    [Test]
    public async Task PrivateDemoRoundTrip()
    {
        EntityUid bot = default;
        await Server.WaitAssertion(() =>
        {
            var player = ServerSession!;
            var owner = player.AttachedEntity!.Value;
            var result = _companion.Start(owner, demo: true);
            Assert.That(_companion.CurrentBot, Is.Not.Null, result);
            bot = _companion.CurrentBot!.Value;
            Assert.That(SEntMan.HasComponent<ActiveNPCComponent>(bot), Is.True);
            Assert.That(SEntMan.HasComponent<SatiationComponent>(bot), Is.False);
            _chat.TrySendInGameICMessage(owner, "Секрет", InGameICChatType.Whisper,
                ChatTransmitRange.Normal, player: player);
            _chat.TrySendInGameICMessage(owner, "Системный текст", InGameICChatType.Speak,
                ChatTransmitRange.Normal);
            Assert.That(_companion.MemoryCount, Is.Zero);
            _chat.TrySendInGameICMessage(owner, "Привет", InGameICChatType.Speak,
                ChatTransmitRange.Normal, player: player);
            _chat.TrySendInGameICMessage(owner, "поднимает бровь", InGameICChatType.Emote,
                ChatTransmitRange.Normal, player: player);
            Assert.That(_companion.MemoryCount, Is.EqualTo(2));
        });
        await RunSeconds(4);
        await Server.WaitAssertion(() =>
        {
            Assert.That(_companion.TurnCount, Is.EqualTo(1));
            // One gaze and one emote, neither of which should feed back into the next request.
            Assert.That(_companion.MemoryCount, Is.EqualTo(4));
            _companion.Stop();
            Assert.That(_companion.MemoryCount, Is.Zero);
        });
        await RunTicksSync(3);
        await Server.WaitAssertion(() => Assert.That(SEntMan.Deleted(bot), Is.True));
    }
}
