// SPDX-License-Identifier: GPL-3.0-only
using System.Linq;
using System.Numerics;
using Content.Server.NPC.Components;
using Content.Shared.Buckle;
using Content.Shared.Buckle.Components;
using Content.Shared.Chat;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.IdentityManagement;
using Content.Shared.Interaction;
using Content.Shared.Item;
using Robust.Shared.Map;

namespace Content.Server.Roleplay;

public sealed partial class CompanionSystem
{
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private RotateToFaceSystem _rotate = default!;
    [Dependency] private SharedBuckleSystem _buckle = default!;
    [Dependency] private SharedInteractionSystem _interaction = default!;
    [Dependency] private SharedHandsSystem _hands = default!;

    private Scene Observe(Session s)
    {
        s.Targets.Clear();
        var nearby = new List<SceneObject>();
        var origin = _transform.GetMapCoordinates(s.Bot);
        float Distance(EntityUid uid) => Vector2.Distance(origin.Position, _transform.GetMapCoordinates(uid).Position);

        void Add(string id, EntityUid uid, string kind, string name)
        {
            s.Targets.Add(id, uid);
            nearby.Add(new SceneObject(id, kind, name.Length > 60 ? name[..60] : name,
                Math.Round(Distance(uid), 1)));
        }

        Add("player", s.Owner, "player", Identity.Name(s.Owner, EntityManager));
        // Opaque per-turn handles. Never show contents of inventories or containers to the model.
        var seats = _lookup.GetEntitiesInRange<StrapComponent>(origin, 4f, flags: LookupFlags.Uncontained);
        foreach (var seat in seats.Select(e => e.Owner).OrderBy(Distance)
                     .Where(e => Visible(s.Bot, e, 4f) && Transform(e).Anchored).Take(4))
            Add($"s{nearby.Count}", seat, "seat", Name(seat));

        if (s.Card.AllowItems)
        {
            var items = _lookup.GetEntitiesInRange<ItemComponent>(origin, 3f, flags: LookupFlags.Uncontained);
            foreach (var item in items.Select(e => e.Owner).OrderBy(Distance)
                         .Where(e => Visible(s.Bot, e, 3f) && !Transform(e).Anchored).Take(5))
                Add($"i{nearby.Count}", item, "item", Name(item));
        }

        s.Held = _hands.GetActiveItem(s.Bot);
        return new Scene(nearby[0].Name, _buckle.IsBuckled(s.Bot),
            s.Held is { } held ? Name(held) : null, nearby.ToArray());
    }

    private void StopWalking(Session s)
    {
        if (s.WalkingUntil == null)
            return;
        s.WalkingUntil = null;
        _steer.Unregister(s.Bot);
    }

    private void ExecuteNext(Session s, TimeSpan now)
    {
        var step = s.Steps.Peek();
        var bot = s.Bot;
        if (!CanConverse(s) || step.Target != null &&
            (!s.Targets.TryGetValue(step.Target, out var seen) || !Visible(bot, seen, 6f)))
        {
            AbortSteps(s, "Цель вне видимости");
            return;
        }
        var target = step.Target == null ? default : s.Targets[step.Target];
        bool ok;
        switch (step.Type)
        {
            case "say":
            case "me":
                var kind = step.Type == "say" ? InGameICChatType.Speak : InGameICChatType.Emote;
                _chat.TrySendInGameICMessage(bot, step.Text!, kind, ChatTransmitRange.Normal, checkRadioPrefix: false);
                ok = true;
                break;
            case "look":
                ok = _rotate.TryFaceCoordinates(bot, _transform.GetMapCoordinates(target).Position);
                break;
            case "approach":
                if (_buckle.IsBuckled(bot))
                {
                    AbortSteps(s, "Сначала нужно встать");
                    return;
                }
                if (s.WalkingUntil == null)
                {
                    _steer.Register(bot, new EntityCoordinates(target, Vector2.Zero)).Range =
                        target == s.Owner ? 1.15f : 0.75f;
                    s.WalkingUntil = now + TimeSpan.FromSeconds(8);
                    s.State = "Иду к цели";
                    return;
                }
                if (!TryComp<NPCSteeringComponent>(bot, out var steering) ||
                    now >= s.WalkingUntil || steering.Status == SteeringStatus.NoPath)
                {
                    AbortSteps(s, "Нет пути к цели");
                    return;
                }
                if (steering.Status != SteeringStatus.InRange)
                    return;
                StopWalking(s);
                _rotate.TryFaceCoordinates(bot, _transform.GetMapCoordinates(target).Position);
                ok = true;
                break;
            case "sit":
                ok = HasComp<StrapComponent>(target) && Transform(target).Anchored &&
                    _interaction.InRangeUnobstructed(bot, target) && _buckle.TryBuckle(bot, bot, target);
                break;
            case "stand":
                ok = !_buckle.IsBuckled(bot) || _buckle.TryUnbuckle(bot, bot);
                break;
            case "take":
                ok = s.Card.AllowItems && HasComp<ItemComponent>(target) && !Transform(target).Anchored &&
                    _interaction.InRangeUnobstructed(bot, target) && _hands.GetActiveItem(bot) == null &&
                    _hands.TryPickup(bot, target);
                if (ok)
                    s.Held = target;
                break;
            case "drop":
                ok = s.Card.AllowItems && s.Held is { } held && _hands.GetActiveItem(bot) == held &&
                    _hands.TryDrop(bot, held);
                if (ok)
                    s.Held = null;
                break;
            default:
                ok = false;
                break;
        }

        if (!ok)
        {
            AbortSteps(s, $"Не удалось выполнить {step.Type}");
            return;
        }
        s.Steps.Dequeue();
        s.Chat.Remember("self_" + step.Type, step.Text ?? (step.Target == null ? "" :
            target == s.Owner ? "player" : Name(target)));
        s.NextStep = now + TimeSpan.FromSeconds(step.Text == null ? 0.45 : 1.25);
        s.State = s.Steps.Count == 0 ? "Жду реплику или /me" : "Выполняю действия";
    }

    private void AbortSteps(Session s, string reason)
    {
        StopWalking(s);
        s.Steps.Clear();
        s.Chat.Remember("self_failed", reason);
        s.State = reason;
    }
}
