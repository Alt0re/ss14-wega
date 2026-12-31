// SPDX-License-Identifier: GPL-3.0-only
using System.Net;
using Content.Server.Administration.Managers;
using Content.Server.EUI;
using Content.Shared.Administration;
using Content.Shared.Eui;
using Content.Shared.Roleplay;
using Robust.Shared.Player;

namespace Content.Server.Roleplay;

/// <summary>Panel session. Access is checked again for every message, not only when the window opens.</summary>
public sealed partial class CompanionEui : BaseEui
{
    [Dependency] private IAdminManager _admins = default!;
    [Dependency] private IEntityManager _entities = default!;
    private readonly CompanionSystem _system;

    public CompanionEui()
    {
        IoCManager.InjectDependencies(this);
        _system = _entities.System<CompanionSystem>();
    }

    /// <summary>The panel is for the person at this computer only.</summary>
    public static bool Allowed(IAdminManager admins, ICommonSession player) =>
        admins.HasAdminFlag(player, AdminFlags.Admin) &&
        (player.Channel.RemoteEndPoint is not { } from || IPAddress.IsLoopback(from.Address));

    public override void Opened()
    {
        base.Opened();
        _system.AddPanel(this);
        StateDirty();
    }

    public override void Closed()
    {
        base.Closed();
        _system.RemovePanel(this);
    }

    public override EuiStateBase GetNewState() => _system.PanelState();

    public override void HandleMessage(EuiMessageBase msg)
    {
        base.HandleMessage(msg);
        if (msg is not CompanionPanelRequest request)
            return;
        if (!Allowed(_admins, Player))
        {
            Close();
            return;
        }

        _system.HandlePanel(this, request);
    }

    public void Reply(CompanionPanelReply reply)
    {
        if (!IsShutDown)
            SendMessage(reply);
    }
}
