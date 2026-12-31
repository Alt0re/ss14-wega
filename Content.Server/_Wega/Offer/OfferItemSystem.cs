using Content.Shared.Alert;
using Content.Shared.Hands.Components;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.IdentityManagement;
using Content.Shared.Interaction;
using Content.Shared.Offer;
using Content.Shared.Popups;

namespace Content.Server.Offer;

public sealed partial class OfferItemSystem : SharedOfferItemSystem
{
    [Dependency] private AlertsSystem _alerts = default!;
    [Dependency] private SharedHandsSystem _hands = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedPopupSystem _popup = default!;

    public override void Initialize()
    {
        base.Initialize();

        SubscribeNetworkEvent<RequestToggleOfferEvent>(OnRequestToggleOffer);

        SubscribeLocalEvent<OfferGiverComponent, InteractUsingEvent>(OnGiverInteractUsing);
        SubscribeLocalEvent<OfferReceiverComponent, AcceptOfferAlertEvent>(OnReceiverAlertAcceptOffer);
    }

    private void OnRequestToggleOffer(RequestToggleOfferEvent msg)
    {
        TryToggleOfferMode(GetEntity(msg.Player));
    }

    private void OnGiverInteractUsing(Entity<OfferGiverComponent> ent, ref InteractUsingEvent args)
    {
        if (TryOfferTo(args.User, args.Target))
            args.Handled = true;
    }

    /// <summary>
    /// Points an active offer at somebody. The receiver still has to accept it.
    /// </summary>
    public bool TryOfferTo(EntityUid user, EntityUid target)
    {
        if (!TryComp<OfferGiverComponent>(user, out var offer))
            return false;

        if (!offer.IsOffering || user == target || !HasComp<HandsComponent>(target))
            return false;

        if (!_transform.InRange(user, target, offer.MaxOfferDistance))
            return false;

        offer.Target = target;
        offer.IsOffering = false;
        Dirty(user, offer);

        var receiver = EnsureComp<OfferReceiverComponent>(target);
        receiver.Offerer = user;
        receiver.Item = offer.Item;
        Dirty(target, receiver);

        _alerts.ShowAlert(target, receiver.Alert);

        if (offer.Item is { } item)
        {
            _popup.PopupEntity(Loc.GetString("offer-item-try-give",
                ("item", Name(item)), ("target", Identity.Name(target, EntityManager, user))), user, user);

            _popup.PopupEntity(Loc.GetString("offer-item-try-give-target",
                ("user", Identity.Name(user, EntityManager, target)), ("item", Name(item))), target, target);
        }

        return true;
    }

    private void OnReceiverAlertAcceptOffer(EntityUid uid, OfferReceiverComponent component, AcceptOfferAlertEvent args)
    {
        if (args.AlertId != component.Alert || component.Offerer is not { } offerer)
            return;

        TryAcceptOffer(uid, offerer);
    }

    public bool TryAcceptOffer(EntityUid acceptor, EntityUid offerer)
    {
        if (!TryComp<OfferGiverComponent>(offerer, out var offerComp) || !HasComp<HandsComponent>(acceptor))
            return false;

        if (_hands.GetEmptyHandCount(acceptor) == 0)
        {
            _popup.PopupEntity(Loc.GetString("offer-item-full-hand"), acceptor, acceptor);
            CancelOffer(offerer, offerComp);
            return false;
        }

        if (offerComp.Item is { } item)
        {
            if (_hands.TryPickupAnyHand(acceptor, item))
            {
                _popup.PopupEntity(Loc.GetString("offer-item-give",
                    ("item", Name(item)), ("target", Identity.Name(acceptor, EntityManager, offerer))), offerer, offerer);

                _popup.PopupEntity(Loc.GetString("offer-item-give-target",
                    ("item", Name(item)), ("target", Identity.Name(offerer, EntityManager, acceptor))), acceptor, acceptor);
            }
            else
            {
                _popup.PopupEntity(Loc.GetString("offer-item-no-give",
                    ("item", Name(item)), ("target", Identity.Name(acceptor, EntityManager, offerer))), offerer, offerer);
            }
        }

        CancelOffer(offerer, offerComp);

        return true;
    }
}
