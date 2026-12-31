// SPDX-License-Identifier: GPL-3.0-only
using System.Linq;
using Content.Server.Audio;
using Content.Server.Chat.Systems;
using Content.Shared.Bed.Sleep;
using Content.Shared.Buckle.Components;
using Content.Shared.Chat;
using Content.Shared.Damage.Systems;
using Content.Shared.Ghost.Components;
using Content.Shared.Hands;
using Content.Shared.IdentityManagement;
using Content.Shared.Interaction;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Components;
using Content.Shared.Radio;
using Robust.Shared.Player;

namespace Content.Server.Roleplay;

/// <summary>What the character notices. Everything is filtered by distance, walls and sight before it costs anything.</summary>
public sealed partial class CompanionSystem
{
    private const float WhisperRange = 2f;
    private const float WhisperNoticeRange = 5f;

    [Dependency] private SoundInsulationSystem _insulation = default!;

    private void InitializePerception()
    {
        SubscribeLocalEvent<PlayerLocalLine>(OnLine);
        SubscribeLocalEvent<RoleplayCompanionComponent, HeadsetRadioReceiveRelayEvent>(OnRadio);
        SubscribeLocalEvent<RoleplayCompanionComponent, DamageChangedEvent>(OnDamaged);
        SubscribeLocalEvent<RoleplayCompanionComponent, MobStateChangedEvent>(OnMobState);
        SubscribeLocalEvent<RoleplayCompanionComponent, InteractHandEvent>(OnTouched);
        SubscribeLocalEvent<RoleplayCompanionComponent, InteractionActionPerformedEvent>(OnInteraction);
        SubscribeLocalEvent<CompanionPartnerComponent, EmoteEvent>(OnPartnerEmote);
        SubscribeLocalEvent<CompanionPartnerComponent, DidEquipHandEvent>(OnPartnerTakes);
        SubscribeLocalEvent<CompanionPartnerComponent, BuckledEvent>(OnPartnerSits);
        SubscribeLocalEvent<CompanionPartnerComponent, UnbuckledEvent>(OnPartnerStands);
    }

    private bool Awake(Session s) => _mobs.IsAlive(s.Bot) && !HasComp<SleepingComponent>(s.Bot);

    /// <summary>The player is connected, conscious enough to talk and near. Otherwise nothing is ever sent.</summary>
    private bool IsPresent(Session s, bool needSight) =>
        s.Partner is { } partner && !TerminatingOrDeleted(partner) && !HasComp<GhostComponent>(partner) &&
        HasComp<MobStateComponent>(partner) && !_mobs.IsDead(partner) && Awake(s) &&
        Distance(s.Bot, partner) <= s.Settings.HearingRange + 1 &&
        (!needSight || Visible(s.Bot, partner, (float) s.Settings.HearingRange + 1));

    private void OnLine(PlayerLocalLine ev)
    {
        if (_active is not { } s || ev.Speaker == s.Bot || !Awake(s))
            return;
        var partner = ev.Speaker == s.Partner;
        if (!partner && !s.Settings.HearOthers || HasComp<GhostComponent>(ev.Speaker))
            return;
        var range = (float) s.Settings.HearingRange;
        var distance = Distance(s.Bot, ev.Speaker);
        if (distance > range)
            return;
        var name = PersonName(s, ev.Speaker);
        var text = ev.Message;
        var kind = "say";
        if (ev.Kind == InGameICChatType.Emote)
        {
            if (!Visible(s.Bot, ev.Speaker, range))
                return;
            kind = "me";
            s.LastTypedEmote = (ev.Speaker, _clock.CurTick);
        }
        else
        {
            var insulation = _insulation.GetSoundInsulation(ev.Speaker, s.Bot);
            if (insulation >= 0.95f)
                return;
            if (insulation > 0.1f)
                text = _insulation.ObfuscateMessageByInsulation(text, insulation);
            if (ev.Kind == InGameICChatType.Whisper)
            {
                kind = "whisper";
                if (distance > WhisperRange)
                {
                    if (distance <= WhisperNoticeRange && Visible(s.Bot, ev.Speaker, WhisperNoticeRange))
                        s.Mind.Notice(_clock.CurTime, $"{name} что-то шепчет, слов не разобрать");
                    return;
                }
            }
        }

        Perceive(s, name, kind, text, partner);
    }

    private void Perceive(Session s, string name, string kind, string text, bool partner)
    {
        if (s.Settings.InterruptOnMessage || s.IdleSteps)
            Interrupt(s);
        s.FailureAnswered = false;
        s.IdleGestures = 0;
        s.NextIdle = _clock.CurTime + TimeSpan.FromSeconds(30);
        s.Mind.Hear(_clock.CurTime, name, kind, text, partner);
        s.State = s.Request == null ? "Слушает" : "Думает";
    }

    private void React(Session s, string text)
    {
        if (s.Settings.InterruptOnMessage || s.IdleSteps)
            Interrupt(s);
        s.FailureAnswered = false;
        s.Mind.Notice(_clock.CurTime, text, react: true);
    }

    /// <summary>Emotes from the wheel do not produce a typed line, so they are picked up here.</summary>
    private void OnPartnerEmote(Entity<CompanionPartnerComponent> ent, ref EmoteEvent args)
    {
        if (_active is not { } s || s.Partner != ent.Owner)
            return;
        var text = args.Emote.ChatMessages.Count > 0 ? Loc.GetString(args.Emote.ChatMessages[0], ("entity", ent.Owner)) : Loc.GetString(args.Emote.Name);
        s.WheelEmotes.Add((text, _clock.CurTick));
    }

    private void FlushEmotes(Session s)
    {
        if (s.WheelEmotes.Count == 0)
            return;
        foreach (var (text, tick) in s.WheelEmotes)
        {
            // Involuntary ones, such as gasping without air, repeat for minutes. Once is enough.
            if (s.LastWheelEmote.Text == text && _clock.CurTime < s.LastWheelEmote.Until)
                continue;
            s.LastWheelEmote = (text, _clock.CurTime + TimeSpan.FromMinutes(1));
            // A typed "/me смеётся" raises both events in the same tick; the typed text wins.
            if (s.Partner is { } partner && s.LastTypedEmote != (partner, tick) && Awake(s) &&
                Visible(s.Bot, partner, (float) s.Settings.HearingRange))
                Perceive(s, s.Mind.User, "me", text, true);
        }

        s.WheelEmotes.Clear();
    }

    private void OnRadio(Entity<RoleplayCompanionComponent> ent, ref HeadsetRadioReceiveRelayEvent args)
    {
        // Announcers and machines talk a lot and expect no answer.
        var radio = args.RelayedEvent;
        if (_active is not { } s || s.Bot != ent.Owner || !s.Settings.Radio || radio.MessageSource == s.Bot ||
            !HasComp<ActorComponent>(radio.MessageSource) || !Awake(s))
            return;
        Perceive(s, PersonName(s, radio.MessageSource), "radio", radio.Message, radio.MessageSource == s.Partner);
    }

    private void OnDamaged(Entity<RoleplayCompanionComponent> ent, ref DamageChangedEvent args)
    {
        if (_active is not { } s || s.Bot != ent.Owner || !args.DamageIncreased || args.DamageDelta is not { } delta || !Awake(s) ||
            _clock.CurTime < s.NextPain)
            return;
        var amount = delta.DamageDict.Values.Where(v => v > 0).Sum(v => (double) v);
        if (amount < 3)
            return;
        s.NextPain = _clock.CurTime + TimeSpan.FromSeconds(8);
        if (args.Origin is { } origin && origin != s.Bot && HasComp<MobStateComponent>(origin))
        {
            var who = Visible(s.Bot, origin, 10) ? PersonName(s, origin) : "Кто-то";
            React(s, $"{who} причиняет тебе боль{(amount >= 15 ? ", удар сильный" : "")}");
        }
        else
            React(s, "Тебе внезапно больно");
    }

    private void OnMobState(Entity<RoleplayCompanionComponent> ent, ref MobStateChangedEvent args)
    {
        if (_active is not { } s || s.Bot != ent.Owner)
            return;
        if (args.NewMobState == MobState.Alive)
            s.Mind.Notice(_clock.CurTime, "Ты приходишь в себя", react: true);
        else if (args.OldMobState == MobState.Alive)
            s.Mind.Notice(_clock.CurTime, "Ты теряешь сознание");
    }

    private void OnTouched(Entity<RoleplayCompanionComponent> ent, ref InteractHandEvent args)
    {
        if (_active is not { } s || s.Bot != ent.Owner || args.User == s.Bot || !HasComp<ActorComponent>(args.User) || !Awake(s))
            return;
        // One click on a person is a hug in this game. Clicking repeatedly is still one touch.
        if (_clock.CurTime < s.NextTouch)
            return;
        s.NextTouch = _clock.CurTime + TimeSpan.FromSeconds(5);
        React(s, $"{PersonName(s, args.User)} обнимает тебя");
    }

    private void OnInteraction(Entity<RoleplayCompanionComponent> ent, ref InteractionActionPerformedEvent args)
    {
        if (_active is not { } s || s.Bot != ent.Owner || args.User == s.Bot || !Awake(s))
            return;
        React(s, $"{PersonName(s, args.User)} трогает тебя — {Loc.GetString(args.Action.Name).ToLowerInvariant()}");
    }

    private bool Watching(EntityUid partner, out Session session)
    {
        session = _active!;
        return _active is { } s && s.Partner == partner && Awake(s) && Visible(s.Bot, partner, (float) s.Settings.HearingRange);
    }

    private void OnPartnerTakes(Entity<CompanionPartnerComponent> ent, ref DidEquipHandEvent args)
    {
        // Sorting a backpack is not worth remembering item by item.
        if (!Watching(ent, out var s) || _clock.CurTime < s.NextGlance || args.Equipped == s.Offered)
            return;
        s.NextGlance = _clock.CurTime + TimeSpan.FromSeconds(10);
        s.Mind.Notice(_clock.CurTime, $"{s.Mind.User} берёт в руки: {Name(args.Equipped)}");
    }

    private void OnPartnerSits(Entity<CompanionPartnerComponent> ent, ref BuckledEvent args)
    {
        if (Watching(ent, out var s))
            s.Mind.Notice(_clock.CurTime, $"{s.Mind.User} садится: {Name(args.Strap)}");
    }

    private void OnPartnerStands(Entity<CompanionPartnerComponent> ent, ref UnbuckledEvent args)
    {
        if (!TerminatingOrDeleted(ent) && Watching(ent, out var s))
            s.Mind.Notice(_clock.CurTime, $"{s.Mind.User} встаёт");
    }
}
