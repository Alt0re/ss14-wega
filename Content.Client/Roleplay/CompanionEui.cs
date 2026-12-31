// SPDX-License-Identifier: GPL-3.0-only
using Content.Client.Eui;
using Content.Shared.Eui;
using Content.Shared.Roleplay;
using JetBrains.Annotations;

namespace Content.Client.Roleplay;

[UsedImplicitly]
public sealed class CompanionEui : BaseEui
{
    private readonly CompanionWindow _window;

    public CompanionEui()
    {
        _window = new CompanionWindow();
        _window.Request += SendMessage;
        _window.OnClose += () => SendMessage(new CloseEuiMessage());
    }

    public override void Opened()
    {
        base.Opened();
        _window.OpenCentered();
    }

    public override void Closed()
    {
        base.Closed();
        _window.Shutdown();
    }

    public override void HandleState(EuiStateBase state)
    {
        if (state is CompanionPanelState s)
            _window.Update(s);
    }

    public override void HandleMessage(EuiMessageBase msg)
    {
        base.HandleMessage(msg);
        if (msg is CompanionPanelReply reply)
            _window.Handle(reply);
    }
}
