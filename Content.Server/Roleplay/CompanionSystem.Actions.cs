// SPDX-License-Identifier: GPL-3.0-only
using System.Linq;
using System.Numerics;
using Content.Server.NPC.Components;
using Content.Server.NPC.Pathfinding;
using Content.Server.Offer;
using Content.Server.Power.Components;
using Content.Shared.ActionBlocker;
using Content.Shared.Bed.Sleep;
using Content.Shared.Buckle;
using Content.Shared.Buckle.Components;
using Content.Shared.CCVar;
using Content.Shared.Chat;
using Content.Shared.Damage.Systems;
using Content.Shared.DeviceLinking.Components;
using Content.Shared.Doors.Components;
using Content.Shared.Doors.Systems;
using Content.Shared.Examine;
using Content.Shared.Hands.Components;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Humanoid;
using Content.Shared.IdentityManagement;
using Content.Shared.Interaction;
using Content.Shared.Interaction.Components;
using Content.Shared.Item;
using Content.Shared.Maps;
using Content.Shared.Offer;
using Content.Shared.Physics;
using Content.Shared.Pinpointer;
using Content.Shared.Standing;
using Content.Shared.Storage.Components;
using Content.Shared.Stunnable;
using Content.Shared.Tools.Components;
using Content.Shared.Trigger.Components;
using Robust.Shared.Configuration;
using Robust.Shared.Map;

namespace Content.Server.Roleplay;

/// <summary>
/// Turns queued steps into ordinary game actions. Every step goes through the same systems a player uses,
/// is confirmed by the game before it reaches the character's memory, and never needs another request.
/// </summary>
public sealed partial class CompanionSystem
{
    private const float ItemRange = 3.5f;
    private const float SeatRange = 5f;
    private const float FollowRange = 1.7f;

    [Dependency] private ActionBlockerSystem _blocker = default!;
    [Dependency] private DamageableSystem _damage = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private ExamineSystemShared _examine = default!;
    [Dependency] private InteractionActionSystem _touch = default!;
    [Dependency] private NavMapSystem _navMap = default!;
    [Dependency] private IConfigurationManager _config = default!;
    [Dependency] private PathfindingSystem _paths = default!;
    [Dependency] private OfferItemSystem _offers = default!;
    [Dependency] private RotateToFaceSystem _rotate = default!;
    [Dependency] private SharedBuckleSystem _buckle = default!;
    [Dependency] private SharedDoorSystem _doors = default!;
    [Dependency] private SharedHandsSystem _hands = default!;
    [Dependency] private SharedInteractionSystem _interaction = default!;
    [Dependency] private SharedStunSystem _stun = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private StandingStateSystem _standing = default!;
    [Dependency] private TurfSystem _turf = default!;

    private T Pick<T>(IReadOnlyList<T> list) => list[_random.Next(list.Count)];

    private enum Progress : byte
    {
        Working,
        Done,
        Failed,
    }

    // ---- What is around ----------------------------------------------------------------------------------------

    private float Distance(EntityUid a, EntityUid b)
    {
        var from = _transform.GetMapCoordinates(a);
        var to = _transform.GetMapCoordinates(b);
        return from.MapId == to.MapId ? Vector2.Distance(from.Position, to.Position) : float.PositiveInfinity;
    }

    private bool Visible(EntityUid bot, EntityUid other, float range) =>
        !TerminatingOrDeleted(other) && !_containers.IsEntityOrParentInContainer(other) && Distance(bot, other) <= range &&
        _examine.InRangeUnOccluded(bot, other, MathF.Min(range, _examine.GetExaminerRange(bot)));

    /// <summary>Compact list with opaque handles. Contents of bags, lockers and other rooms never get here.</summary>
    private SceneView Observe(Session s)
    {
        var bot = s.Bot;
        s.Targets.Clear();
        var nearby = new List<SceneItem>();
        var origin = _transform.GetMapCoordinates(bot);
        var range = (float) s.Settings.HearingRange;

        void Add(string prefix, EntityUid uid, string name, string note = "")
        {
            if (s.Targets.ContainsValue(uid))
                return;
            var id = prefix + (nearby.Count(i => i.Kind == prefix) + 1);
            s.Targets.Add(id, uid);
            nearby.Add(new SceneItem(id, prefix, name.Length > 48 ? name[..48] : name, Math.Round(Distance(bot, uid), 1), note));
        }

        if (s.Partner is { } partner && Visible(bot, partner, range))
            Add("p", partner, s.Mind.User, Looks(partner));
        foreach (var other in _lookup.GetEntitiesInRange<HumanoidProfileComponent>(origin, range, LookupFlags.Uncontained)
                     .Select(e => e.Owner).Where(e => e != bot && e != s.Partner && Visible(bot, e, range))
                     .OrderBy(e => Distance(bot, e)).Take(3))
            Add("p", other, Identity.Name(other, EntityManager, bot), Looks(other));

        if (s.Settings.AllowItems && OfferedTo(bot) is { } offered)
            Add("i", offered.Item, Name(offered.Item), $"протягивает {PersonName(s, offered.From)}");

        var straps = _lookup.GetEntitiesInRange<StrapComponent>(origin, SeatRange, LookupFlags.Uncontained)
            .Where(e => IsFreeSeat(e) && Visible(bot, e, SeatRange)).OrderBy(e => Distance(bot, e)).ToList();
        foreach (var seat in straps.Where(e => e.Comp.Position != StrapPosition.Down).Take(3))
            Add("s", seat, Name(seat));
        foreach (var bed in straps.Where(e => e.Comp.Position == StrapPosition.Down).Take(1))
            Add("b", bed, Name(bed));

        if (s.Settings.AllowItems)
        {
            foreach (var item in _lookup.GetEntitiesInRange<ItemComponent>(origin, ItemRange, LookupFlags.Uncontained)
                         .Select(e => e.Owner).Where(e => !Transform(e).Anchored && Visible(bot, e, ItemRange))
                         .OrderBy(e => Distance(bot, e)).DistinctBy(e => Name(e)).Take(5))
                Add("i", item, Name(item));
        }

        if (s.Settings.AllowDoors)
        {
            foreach (var door in _lookup.GetEntitiesInRange<DoorComponent>(origin, SeatRange, LookupFlags.Uncontained)
                         .Where(e => Visible(bot, e, SeatRange)).OrderBy(e => Distance(bot, e)).Take(2))
                Add("d", door, Name(door), IsOpen(door.Comp) ? "открыта" : "закрыта");
        }

        foreach (var thing in Usable(origin).Where(e => Visible(bot, e, ItemRange)).OrderBy(e => Distance(bot, e)).Take(2))
            Add("o", thing, Name(thing));

        var held = string.Join(", ", _hands.EnumerateHeld(bot).Select(e => Name(e)));
        return s.Scene = new SceneView(LocationName(bot), Posture(bot), held, Condition(bot), nearby);
    }

    private IEnumerable<EntityUid> Usable(MapCoordinates origin) =>
        _lookup.GetEntitiesInRange<SignalSwitchComponent>(origin, ItemRange, LookupFlags.Uncontained).Select(e => e.Owner)
            .Concat(_lookup.GetEntitiesInRange<EntityStorageComponent>(origin, ItemRange, LookupFlags.Uncontained).Select(e => e.Owner));

    private bool IsFreeSeat(Entity<StrapComponent> seat) =>
        seat.Comp.Enabled && seat.Comp.BuckledEntities.Count == 0 && Transform(seat).Anchored;

    private static bool IsOpen(DoorComponent door) => door.State is DoorState.Open or DoorState.Opening;

    private string PersonName(Session s, EntityUid uid) =>
        uid == s.Partner ? s.Mind.User : Identity.Name(uid, EntityManager, s.Bot);

    private string LocationName(EntityUid uid)
    {
        if (!_navMap.TryGetNearestBeacon(uid, out var beacon, out _) || Distance(uid, beacon.Value) > 30)
            return "";
        return beacon.Value.Comp.Text ?? "";
    }

    private string Posture(EntityUid uid)
    {
        if (TryComp<BuckleComponent>(uid, out var buckle) && buckle.BuckledTo is { } strap)
            return $"{(TryComp<StrapComponent>(strap, out var on) && on.Position == StrapPosition.Down ? "лежишь" : "сидишь")} ({Name(strap)})";
        return _standing.IsDown(uid) ? "лежишь на полу" : "стоишь";
    }

    private string Condition(EntityUid uid) => (double) _damage.GetTotalDamage(uid) switch
    {
        > 60 => "тяжело ранен, больно",
        > 20 => "ранен, болит",
        _ => "",
    };

    /// <summary>What anybody can see about a person.</summary>
    private string Looks(EntityUid uid)
    {
        var parts = new List<string>();
        if (!_mobs.IsAlive(uid))
            parts.Add(_mobs.IsDead(uid) ? "без признаков жизни" : "без сознания");
        else if (HasComp<SleepingComponent>(uid))
            parts.Add("спит");
        if (_buckle.IsBuckled(uid))
            parts.Add("сидит");
        else if (_standing.IsDown(uid))
            parts.Add("лежит");
        if (_damage.GetTotalDamage(uid) > 30)
            parts.Add("ранен");
        if (_hands.EnumerateHeld(uid).Select(e => (EntityUid?) e).FirstOrDefault() is { } item)
            parts.Add("держит: " + Name(item));
        return string.Join(", ", parts);
    }

    private (EntityUid Item, EntityUid From)? OfferedTo(EntityUid bot) =>
        TryComp<OfferReceiverComponent>(bot, out var offer) && offer is { Item: { } item, Offerer: { } from } &&
        !TerminatingOrDeleted(item) ? (item, from) : null;

    // ---- Queue -------------------------------------------------------------------------------------------------

    private void Enqueue(Session s, IEnumerable<Step> steps, bool idle = false)
    {
        // Walking after the player must not be taken for the walk of the new step.
        if (s.Steps.Count == 0)
            StopWalking(s);
        s.IdleSteps = idle;
        s.Spoke = false;
        foreach (var step in steps)
            s.Steps.Enqueue(step);
    }

    private TimeSpan Pause(Session s, double seconds) => _clock.CurTime + TimeSpan.FromSeconds(seconds * s.Settings.Pace);

    /// <summary>Drops the rest of the queue. The character learns what it had no time for.</summary>
    private void Interrupt(Session s, bool silent = false)
    {
        StopWalking(s);
        if (s.Steps.Count == 0)
            return;
        if (!silent && !s.IdleSteps)
            s.Mind.Interrupted(s.Steps.ToArray());
        s.Steps.Clear();
    }

    private void Finish(Session s, Step step, double pause, string label = "")
    {
        StopWalking(s);
        s.Steps.Dequeue();
        // Idle business stays out of the dialogue. Gestures are kept, because the player saw them.
        if (!s.IdleSteps || step.Type == "me")
            s.Mind.Did(step, label);
        s.NextStep = Pause(s, pause);
        s.State = s.Steps.Count == 0 ? "Ждёт" : "Действует";
    }

    private void Fail(Session s, string reason)
    {
        StopWalking(s);
        s.Steps.Clear();
        if (s.IdleSteps)
            return;
        s.State = $"Не вышло: {reason}";
        s.Mind.CouldNot(reason);
        // Later lines were written as if the action had worked, so they are dropped.
        // If nothing was said at all, the character gets one chance to react.
        if (s.Spoke || s.FailureAnswered)
            return;
        s.FailureAnswered = true;
        s.Mind.React(_clock.CurTime);
    }

    private void ExecuteNext(Session s, TimeSpan now)
    {
        var step = s.Steps.Peek();
        var bot = s.Bot;
        EntityUid? target = null;
        if (step.Target != null)
        {
            if (s.Scene.Find(step.Target) is not { } seen || !s.Targets.TryGetValue(seen.Id, out var uid) ||
                TerminatingOrDeleted(uid))
            {
                if (step.Type == "look")
                    s.Steps.Dequeue();
                else
                    Fail(s, $"{Verb(step.Type)}: цели рядом нет");
                return;
            }

            target = uid;
        }

        if (HasComp<SleepingComponent>(bot))
        {
            Interrupt(s);
            return;
        }

        switch (step.Type)
        {
            case "say" or "whisper" or "radio" or "me":
                Speak(s, step);
                return;
            case "wait":
                Finish(s, step, step.Seconds);
                return;
            case "stop":
                s.Following = null;
                Finish(s, step, 0.2);
                return;
            case "look":
                _rotate.TryFaceCoordinates(bot, _transform.GetMapCoordinates(target!.Value).Position);
                Finish(s, step, 0.4, Label(s, target.Value));
                return;
            case "emote":
                Emote(s, step);
                return;
        }

        var (progress, reason) = Act(s, step, target, now);
        if (progress != Progress.Working)
            s.SpotTries = 0;
        if (progress == Progress.Failed)
            Fail(s, $"{Verb(step.Type)}: {reason}");
        else if (progress == Progress.Done)
            Finish(s, step, 0.5, step.Type == "touch" ? $"{Label(s, target!.Value)} — {step.Text ?? "обнять"}" : target is { } t ? Label(s, t) : reason);
    }

    private string Label(Session s, EntityUid uid) =>
        TerminatingOrDeleted(uid) ? "" : s.Mind.User.Length > 0 && uid == s.Partner ? s.Mind.User : HasComp<HumanoidProfileComponent>(uid) ? PersonName(s, uid) : Name(uid);

    private static string Verb(string type) => type switch
    {
        "approach" => "подойти",
        "follow" => "идти следом",
        "retreat" => "отойти",
        "sit" => "сесть",
        "lie" => "лечь",
        "stand" => "встать",
        "take" => "взять",
        "drop" => "положить",
        "give" => "передать",
        "use" => "использовать",
        "open" => "открыть",
        "close" => "закрыть",
        "touch" => "прикоснуться",
        _ => type,
    };

    // ---- Speech ------------------------------------------------------------------------------------------------

    private void Speak(Session s, Step step)
    {
        var bot = s.Bot;
        var text = step.Text ?? "";
        if (step.Type == "me" ? !_blocker.CanEmote(bot) : !_blocker.CanSpeak(bot))
        {
            Fail(s, step.Type == "me" ? "не можешь пошевелиться" : "не можешь говорить");
            return;
        }

        if (s.Partner is { } partner && step.Type != "me" && s.Following == null && Visible(bot, partner, 8))
            _rotate.TryFaceCoordinates(bot, _transform.GetMapCoordinates(partner).Position);

        switch (step.Type)
        {
            case "me":
                _chat.TrySendInGameICMessage(bot, text, InGameICChatType.Emote, ChatTransmitRange.Normal, checkRadioPrefix: false);
                break;
            case "whisper":
                _chat.TrySendInGameICMessage(bot, text, InGameICChatType.Whisper, ChatTransmitRange.Normal, checkRadioPrefix: false);
                break;
            case "radio" when s.Settings.Radio:
                _chat.TrySendInGameICMessage(bot, SharedChatSystem.RadioCommonPrefix + text, InGameICChatType.Speak, ChatTransmitRange.Normal);
                break;
            default:
                _chat.TrySendInGameICMessage(bot, text, InGameICChatType.Speak, ChatTransmitRange.Normal, checkRadioPrefix: false);
                break;
        }

        s.Spoke |= step.Type != "me";
        // Leave time to read, like a person who types the next line.
        Finish(s, step, Math.Min(4, 0.6 + text.Length * 0.03));
    }

    private static readonly (string Word, string Emote)[] Emotes =
    [
        ("сме", "Laugh"), ("хохо", "Laugh"), ("laugh", "Laugh"), ("вздох", "Sigh"), ("вздых", "Sigh"), ("sigh", "Sigh"),
        ("пла", "Crying"), ("рыда", "Crying"), ("cry", "Crying"), ("крик", "Scream"), ("крич", "Scream"), ("scream", "Scream"),
        ("аплод", "Clap"), ("хлоп", "Clap"), ("clap", "Clap"), ("свист", "Whistle"), ("whistl", "Whistle"),
        ("салют", "Salute"), ("честь", "Salute"), ("salut", "Salute"), ("щелч", "Snap"), ("щёлк", "Snap"), ("щелк", "Snap"),
        ("ахн", "Gasp"), ("ах", "Gasp"), ("gasp", "Gasp"),
    ];

    private void Emote(Session s, Step step)
    {
        var word = (step.Text ?? step.Target ?? "").ToLowerInvariant();
        var id = Emotes.FirstOrDefault(e => word.StartsWith(e.Word)).Emote;
        if (id != null && _chat.TryEmoteWithChat(s.Bot, id))
        {
            Finish(s, step, 0.8, word);
            return;
        }

        // Unknown to the game or unavailable for this species: show it as an ordinary gesture.
        var text = word.Length == 0 ? "" : word.StartsWith("зев") ? "зевает." : word.EndsWith('т') || word.EndsWith("тся") ? word + "." : "";
        if (text.Length > 0)
        {
            s.Steps.Dequeue();
            s.Steps.Enqueue(new Step("me", text));
            for (var i = 1; i < s.Steps.Count; i++)
                s.Steps.Enqueue(s.Steps.Dequeue());
            return;
        }

        s.Steps.Dequeue();
    }

    // ---- Physical actions --------------------------------------------------------------------------------------

    private (Progress, string) Act(Session s, Step step, EntityUid? target, TimeSpan now)
    {
        var bot = s.Bot;
        if (step.Type is "sit" or "lie" or "retreat" or "approach")
            s.Following = null;
        if (!_blocker.CanInteract(bot, null))
            return (Progress.Failed, "ты обездвижен");
        if (step.Type is "take" or "drop" or "give" or "use" && !s.Settings.AllowItems)
            return (Progress.Failed, "предметы сейчас не трогаем");
        if (step.Type is "open" or "close" && !s.Settings.AllowDoors)
            return (Progress.Failed, "двери сейчас не трогаем");

        switch (step.Type)
        {
            case "stand":
                return StandUp(s, now);
            case "approach":
                return MoveTo(s, target!.Value, HasComp<HumanoidProfileComponent>(target) ? 1.2f : 1.3f, now);
            case "follow":
                if (target == bot || !HasComp<HumanoidProfileComponent>(target))
                    return (Progress.Failed, "за этим не пойти");
                if (StandUp(s, now) is var (up, why) && up != Progress.Done)
                    return (up, why);
                s.Following = target;
                return (Progress.Done, "");
            case "retreat":
                return Retreat(s, now);
            case "sit":
                return Sit(s, target!.Value, now);
            case "lie" when target != null:
                return Sit(s, target.Value, now);
            case "lie":
                if (_buckle.IsBuckled(bot) && !_buckle.TryUnbuckle(bot, bot))
                    return (Progress.Failed, "не получается подняться с места");
                return _standing.IsDown(bot) || _stun.TryCrawling(bot, time: null, autoStand: false, drop: false)
                    ? (Progress.Done, "на пол") : (Progress.Failed, "не вышло");
            case "take":
                return Take(s, target!.Value, now);
            case "drop":
                return Drop(s);
            case "give":
                return Give(s, target!.Value, now);
            case "use":
                return Use(s, target, now);
            case "open" or "close":
                return Door(s, target!.Value, step.Type == "open", now);
            case "touch":
                return Touch(s, target!.Value, step.Text ?? "", now);
            default:
                return (Progress.Failed, "неизвестное действие");
        }
    }

    private void StopWalking(Session s)
    {
        s.StandUntil = null;
        s.WalkSpot = null;
        s.WalkRetry = null;
        s.WalkRetried = false;
        if (!s.Walking)
            return;
        s.Walking = false;
        _steer.Unregister(s.Bot);
    }

    private (Progress, string) StandUp(Session s, TimeSpan now)
    {
        var bot = s.Bot;
        if (_buckle.IsBuckled(bot) && !_buckle.TryUnbuckle(bot, bot))
            return (Progress.Failed, "тебя что-то держит");
        if (!HasComp<KnockedDownComponent>(bot))
        {
            s.StandUntil = null;
            return _standing.IsDown(bot) ? (Progress.Failed, "ноги не держат") : (Progress.Done, "");
        }

        // Standing up is a do-after, so ask once and wait for the game.
        if (s.StandUntil == null)
        {
            s.StandUntil = now + TimeSpan.FromSeconds(8);
            _stun.SetAutoStand(bot, true);
        }

        if (now >= s.StandUntil)
            return (Progress.Failed, "не получается подняться");
        if (Comp<KnockedDownComponent>(bot).DoAfterId == null)
            _stun.TryStanding(bot);
        return (Progress.Working, "");
    }

    private (Progress, string) MoveTo(Session s, EntityUid target, float range, TimeSpan now)
    {
        if (Distance(s.Bot, target) <= range && _interaction.InRangeUnobstructed(s.Bot, target))
        {
            if (s.Walking)
                StopWalking(s);
            _rotate.TryFaceCoordinates(s.Bot, _transform.GetMapCoordinates(target).Position);
            return (Progress.Done, "");
        }

        return Walk(s, new EntityCoordinates(target, Vector2.Zero), range, Distance(s.Bot, target), now);
    }

    private (Progress, string) Walk(Session s, EntityCoordinates to, float range, float distance, TimeSpan now)
    {
        if (!s.Walking)
        {
            var (up, why) = StandUp(s, now);
            if (up != Progress.Done)
                return (up, why);
            if (!_blocker.CanMove(s.Bot))
                return (Progress.Failed, "не можешь сдвинуться");
            _steer.Unregister(s.Bot);
            _steer.Register(s.Bot, to).Range = MathF.Max(0.2f, range - 0.15f);
            s.Walking = true;
            s.WalkUntil = now + TimeSpan.FromSeconds(Math.Clamp(5 + distance * 1.5, 6, 25));
            s.State = "Идёт";
            return (Progress.Working, "");
        }

        if (now >= s.WalkUntil)
            return (Progress.Failed, "не дойти, путь перекрыт");
        if (!TryComp<NPCSteeringComponent>(s.Bot, out var steering) || steering.Status == SteeringStatus.NoPath)
        {
            // The path graph is rebuilt with a delay after doors and furniture change, so try once more.
            if (s.WalkRetry == null)
                s.WalkRetry = now + TimeSpan.FromSeconds(0.8);
            if (now < s.WalkRetry)
                return (Progress.Working, "");
            if (s.WalkRetried)
                return (Progress.Failed, "туда нет прохода");
            s.WalkRetried = true;
            s.WalkRetry = null;
            _steer.Unregister(s.Bot);
            _steer.Register(s.Bot, to).Range = MathF.Max(0.2f, range - 0.15f);
        }

        return (Progress.Working, "");
    }

    private (Progress, string) Retreat(Session s, TimeSpan now)
    {
        s.WalkSpot ??= FindSpot(s, away: true);
        if (s.WalkSpot is not { } spot)
            return (Progress.Failed, "некуда");
        var result = WalkToSpot(s, spot, now);
        if (result.Item1 != Progress.Failed || s.SpotTries >= 2)
            return result;
        // A chair or a plant may be in the way: another corner will do.
        StopWalking(s);
        s.SpotTries++;
        s.WalkSpot = FindSpot(s, away: s.SpotTries < 2);
        return s.WalkSpot == null ? result : (Progress.Working, "");
    }

    private (Progress, string) WalkToSpot(Session s, EntityCoordinates spot, TimeSpan now)
    {
        var distance = Vector2.Distance(_transform.GetMapCoordinates(s.Bot).Position, _transform.ToMapCoordinates(spot).Position);
        if (distance <= 0.7f)
            return (Progress.Done, "");
        var result = Walk(s, spot, 0.6f, distance, now);
        s.WalkSpot = spot;
        return result;
    }

    /// <summary>A free, visible floor tile a few steps away.</summary>
    private EntityCoordinates? FindSpot(Session s, bool away)
    {
        var from = _transform.GetMapCoordinates(s.Bot);
        var direction = _random.NextAngle();
        if (away && s.Partner is { } partner && Distance(s.Bot, partner) is var d and > 0.05f and < 30)
            direction = new Angle(from.Position - _transform.GetMapCoordinates(partner).Position);
        for (var i = 0; i < 12; i++)
        {
            // Widen the search to both sides of the wanted direction.
            var angle = direction + Angle.FromDegrees((i + 1) / 2 * 28 * (i % 2 == 0 ? 1 : -1));
            var length = i < 6 ? 3.2f : 2.1f;
            var spot = new MapCoordinates(from.Position + angle.ToVec() * length, from.MapId);
            if (!_examine.InRangeUnOccluded(from, spot, length + 1, null) ||
                !_turf.TryGetTileRef(_transform.ToCoordinates(spot), out var tile))
                continue;
            var center = _turf.GetTileCenter(tile.Value);
            if (!center.Equals(s.LastSpot) && IsFreeTile(center) && IsWalkable(center))
            {
                s.LastSpot = center;
                return center;
            }
        }

        return null;
    }

    private bool IsWalkable(EntityCoordinates spot) =>
        !_config.GetCVar(CCVars.PathfindingEnabled) || _paths.GetPoly(spot) is { Data.IsFreeSpace: true };

    private bool IsFreeTile(EntityCoordinates spot) =>
        _turf.TryGetTileRef(spot, out var tile) && !_turf.IsSpace(tile.Value) && !_turf.IsTileBlocked(tile.Value, CollisionGroup.MobMask);

    /// <summary>Where to put a new body: next to the player, never inside a wall or in space.</summary>
    private EntityCoordinates FreeSpot(EntityUid owner)
    {
        var center = Transform(owner).Coordinates;
        foreach (var direction in new[] { Vector2.UnitX, -Vector2.UnitX, Vector2.UnitY, -Vector2.UnitY, Vector2.One, -Vector2.One })
        {
            var spot = center.Offset(direction * 1.1f);
            if (IsFreeTile(spot) && _interaction.InRangeUnobstructed(owner, spot, 2f))
                return spot;
        }

        return center;
    }

    private (Progress, string) Sit(Session s, EntityUid seat, TimeSpan now)
    {
        var bot = s.Bot;
        if (TryComp<BuckleComponent>(bot, out var buckle) && buckle.BuckledTo == seat)
            return (Progress.Done, "");
        if (!TryComp<StrapComponent>(seat, out var strap))
            return (Progress.Failed, "сюда нельзя");
        if (!IsFreeSeat((seat, strap)))
            return (Progress.Failed, "место занято");
        var move = MoveTo(s, seat, 1.1f, now);
        if (move.Item1 != Progress.Done)
            return move;
        if (_buckle.IsBuckled(bot) && !_buckle.TryUnbuckle(bot, bot))
            return (Progress.Failed, "тебя что-то держит");
        _buckle.TryBuckle(bot, bot, seat, popup: false);
        return _buckle.IsBuckled(bot) ? (Progress.Done, "") : (Progress.Failed, "не получилось устроиться");
    }

    private (Progress, string) Take(Session s, EntityUid target, TimeSpan now)
    {
        var bot = s.Bot;
        if (_hands.IsHolding(bot, target))
            return (Progress.Done, "");
        if (OfferedTo(bot) is { } offer && (offer.Item == target || offer.From == target))
        {
            if (!_hands.TryGetEmptyHand(bot, out _))
                return (Progress.Failed, "руки заняты");
            _offers.TryAcceptOffer(bot, offer.From);
            if (!_hands.IsHolding(bot, offer.Item))
                return (Progress.Failed, "не удалось принять предмет");
            s.Carried.Add(offer.Item);
            return (Progress.Done, "");
        }

        if (!HasComp<ItemComponent>(target) || Transform(target).Anchored || _containers.IsEntityOrParentInContainer(target))
            return (Progress.Failed, "это не взять");
        if (!_hands.TryGetEmptyHand(bot, out _))
            return (Progress.Failed, "руки заняты");
        var move = MoveTo(s, target, 1.3f, now);
        if (move.Item1 != Progress.Done)
            return move;
        if (!_hands.TryPickupAnyHand(bot, target))
            return (Progress.Failed, "не поднять");
        if (_hands.IsHolding(bot, target, out var hand))
            _hands.TrySetActiveHand(bot, hand);
        s.Carried.Add(target);
        return (Progress.Done, "");
    }

    /// <summary>Active hand first, then any other: the model does not know about hands.</summary>
    private EntityUid? HeldItem(EntityUid bot)
    {
        if (_hands.GetActiveItem(bot) is { } active)
            return active;
        foreach (var item in _hands.EnumerateHeld(bot))
        {
            if (_hands.IsHolding(bot, item, out var hand) && _hands.TrySetActiveHand(bot, hand))
                return item;
        }

        return null;
    }

    private (Progress, string) Drop(Session s)
    {
        if (HeldItem(s.Bot) is not { } item)
            return (Progress.Failed, "в руках пусто");
        var name = Name(item);
        if (!_hands.TryDrop(s.Bot, item))
            return (Progress.Failed, "не отпускается");
        s.Carried.Remove(item);
        return (Progress.Done, name);
    }

    private (Progress, string) Give(Session s, EntityUid target, TimeSpan now)
    {
        var bot = s.Bot;
        if (HeldItem(bot) is not { } item)
            return (Progress.Failed, "в руках пусто");
        if (!HasComp<HandsComponent>(target) || !_mobs.IsAlive(target))
            return (Progress.Failed, "некому отдать");
        var move = MoveTo(s, target, 1.2f, now);
        if (move.Item1 != Progress.Done)
            return move;
        // The other side has to accept, exactly like an offer between players.
        _offers.CancelOffer(bot);
        if (!_offers.TryToggleOfferMode(bot) || !_offers.TryOfferTo(bot, target))
        {
            _offers.CancelOffer(bot);
            return (Progress.Failed, "не получилось протянуть предмет");
        }

        s.Offered = item;
        s.OfferedTo = target;
        s.OfferUntil = now + TimeSpan.FromSeconds(25);
        return (Progress.Done, "");
    }

    private void UpdateOffer(Session s, TimeSpan now)
    {
        // Somebody offers something to the character.
        var incoming = OfferedTo(s.Bot);
        if (incoming?.Item != s.Incoming)
        {
            s.Incoming = incoming?.Item;
            if (incoming is { } offer && s.Settings.AllowItems)
                s.Mind.Notice(now, $"{PersonName(s, offer.From)} протягивает тебе: {Name(offer.Item)}", react: true);
        }

        if (s.Offered is not { } item)
            return;
        var to = s.OfferedTo is { } person && !TerminatingOrDeleted(person) ? person : (EntityUid?) null;
        if (!TerminatingOrDeleted(item) && _hands.IsHolding(s.Bot, item))
        {
            var waiting = TryComp<OfferGiverComponent>(s.Bot, out var giver) && giver.Target != null;
            if (waiting && now < s.OfferUntil)
                return;
            _offers.CancelOffer(s.Bot);
            if (to != null)
                s.Mind.Notice(now, $"{PersonName(s, to.Value)} не берёт {Name(item)}, предмет остался у тебя");
        }
        else
        {
            s.Carried.Remove(item);
            if (to != null && !TerminatingOrDeleted(item) && _hands.IsHolding(to.Value, item))
                s.Mind.Notice(now, $"{PersonName(s, to.Value)} берёт у тебя {Name(item)}");
        }

        s.Offered = null;
        s.OfferedTo = null;
    }

    private (Progress, string) Use(Session s, EntityUid? target, TimeSpan now)
    {
        var bot = s.Bot;
        if (target == null || _hands.IsHolding(bot, target))
        {
            if ((target ?? HeldItem(bot)) is not { } held)
                return (Progress.Failed, "в руках пусто");
            // One wrong word from the model must not blow up the bar.
            if (HasComp<TimerTriggerComponent>(held))
                return (Progress.Failed, "это слишком опасно включать");
            var name = Name(held);
            return _interaction.UseInHandInteraction(bot, held) ? (Progress.Done, name) : (Progress.Failed, "ничего не произошло");
        }

        if (!HasComp<SignalSwitchComponent>(target) && !HasComp<EntityStorageComponent>(target))
            return (Progress.Failed, "непонятно, как этим пользоваться");
        var move = MoveTo(s, target.Value, 1.35f, now);
        if (move.Item1 != Progress.Done)
            return move;
        return _interaction.InteractionActivate(bot, target.Value) ? (Progress.Done, "") : (Progress.Failed, "не поддаётся");
    }

    private (Progress, string) Door(Session s, EntityUid target, bool open, TimeSpan now)
    {
        if (!TryComp<DoorComponent>(target, out var door))
        {
            return HasComp<EntityStorageComponent>(target) ? Use(s, target, now) : (Progress.Failed, "это не дверь");
        }

        if (IsOpen(door) == open)
            return (Progress.Done, "");
        var move = MoveTo(s, target, 1.4f, now);
        if (move.Item1 != Progress.Done)
            return move;
        if (TryComp<WeldableComponent>(target, out var weld) && weld.IsWelded)
            return (Progress.Failed, "дверь заварена");
        if (TryComp<ApcPowerReceiverComponent>(target, out var power) && !power.Powered)
            return (Progress.Failed, "дверь обесточена");
        if (!_doors.HasAccess(target, s.Bot, door))
            return (Progress.Failed, "нет доступа");
        return (open ? _doors.TryOpen(target, door, s.Bot) : _doors.TryClose(target, door, s.Bot))
            ? (Progress.Done, "") : (Progress.Failed, "дверь не поддаётся");
    }

    private (Progress, string) Touch(Session s, EntityUid target, string text, TimeSpan now)
    {
        if (!s.Settings.AllowContact)
            return (Progress.Failed, "прикосновения отключены");
        if (target == s.Bot || !HasComp<HumanoidProfileComponent>(target))
            return (Progress.Failed, "так не получится");
        text = text.ToLowerInvariant();
        var move = MoveTo(s, target, text.Contains("встать") || text.Contains("подн") ? 0.78f : 1.1f, now);
        if (move.Item1 != Progress.Done)
            return move;
        // Only harmless entries of the interaction panel, each with its own conditions and cooldown.
        var action = text switch
        {
            _ when text.Contains("встать") || text.Contains("подн") => "StandInteraction",
            _ when text.Contains("уш") => "PatEarsInteraction",
            _ when text.Contains("глад") => "PatInteraction",
            _ when text.Contains("целов") || text.Contains("поцел") => "KissInteraction",
            _ => null,
        };
        if (action != null)
            return _touch.TryPerform(action, s.Bot, target) ? (Progress.Done, "") : (Progress.Failed, "сейчас не выходит");
        if (!HasComp<InteractionPopupComponent>(target))
            return (Progress.Failed, "так не получится");
        _interaction.InteractHand(s.Bot, target);
        return (Progress.Done, "");
    }

    // ---- Local behaviour without requests ----------------------------------------------------------------------

    private void UpdateFollow(Session s)
    {
        if (s.Following is not { } leader)
            return;
        if (TerminatingOrDeleted(leader) || Distance(s.Bot, leader) > 25 || !_mobs.IsAlive(leader))
        {
            s.Following = null;
            StopWalking(s);
            if (!TerminatingOrDeleted(leader))
                s.Mind.Notice(_clock.CurTime, $"Ты теряешь из виду {PersonName(s, leader)}");
            return;
        }

        if (s.Walking)
        {
            // Steering blends directions between ticks and slides past the point of arrival, so stop the body right here.
            if (Distance(s.Bot, leader) <= FollowRange && _interaction.InRangeUnobstructed(s.Bot, leader, FollowRange + 0.5f))
                StopWalking(s);
            else if (!TryComp<NPCSteeringComponent>(s.Bot, out var steering) || steering.Status == SteeringStatus.NoPath)
            {
                // A door was closed for a moment or the leader stands on something. Try again a little later.
                StopWalking(s);
                s.NextFollow = _clock.CurTime + TimeSpan.FromSeconds(1);
            }

            return;
        }

        if (_clock.CurTime < s.NextFollow || Distance(s.Bot, leader) <= FollowRange + 1)
            return;
        if (StandUp(s, _clock.CurTime).Item1 != Progress.Done)
            return;
        _steer.Unregister(s.Bot);
        _steer.Register(s.Bot, new EntityCoordinates(leader, Vector2.Zero)).Range = FollowRange;
        s.Walking = true;
        s.WalkUntil = TimeSpan.MaxValue;
    }

    /// <summary>Small things to do while nobody talks. Costs no tokens.</summary>
    private void Idle(Session s, TimeSpan now)
    {
        if (!s.Settings.IdleActions || now < s.NextIdle)
            return;
        s.NextIdle = now + TimeSpan.FromSeconds(_random.NextDouble(25, 70));
        if (HasComp<SleepingComponent>(s.Bot))
            return;
        var scene = Observe(s);
        var options = new List<Step>();
        if (scene.Nearby.Count > 0)
            options.Add(new Step("look", Target: Pick(scene.Nearby.ToList()).Id));
        // Gestures appear in chat, so there are few of them and never the same one twice in a row.
        if (s.IdleGestures < 2)
        {
            var gestures = s.Card.IdleGestures.Where(g => g != s.LastGesture && g.Length > 0).ToList();
            if (gestures.Count > 0)
                options.Add(new Step("me", RpText.CleanEmote(Pick(gestures), s.Card.Name)));
        }

        if (s.Following == null)
        {
            var sitting = _buckle.IsBuckled(s.Bot);
            if (!sitting && !_standing.IsDown(s.Bot))
            {
                if (scene.Nearby.FirstOrDefault(i => i.Kind == "s") is { } seat)
                    options.Add(new Step("sit", Target: seat.Id));
                if (s.Settings.IdleWander && s.Partner is { } partner && Distance(s.Bot, partner) < 4)
                    options.Add(new Step("retreat"));
            }
        }

        if (options.Count == 0)
            return;
        var step = Pick(options);
        if (step.Type == "me")
        {
            s.IdleGestures++;
            s.LastGesture = s.Card.IdleGestures.FirstOrDefault(g => RpText.CleanEmote(g, s.Card.Name) == step.Text) ?? "";
        }

        if (step.Type == "retreat")
        {
            s.WalkSpot = FindSpot(s, away: false);
            if (s.WalkSpot == null)
                return;
        }

        Enqueue(s, [step], idle: true);
    }
}
