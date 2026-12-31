// SPDX-License-Identifier: GPL-3.0-only
using System.Net;
using Content.Server.Administration;
using Content.Shared.Administration;
using Robust.Shared.Console;

namespace Content.Server.Roleplay;

[AdminCommand(AdminFlags.Admin)]
public sealed partial class CompanionCommand : LocalizedEntityCommands
{
    [Dependency] private CompanionSystem _system = default!;
    public override string Command => "companion";
    public override string Description => "Локальный ролевой собеседник для одного игрока.";
    public override string Help => "companion demo | start | status | stop";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (shell.Player is not { } player ||
            !IPAddress.IsLoopback(player.Channel.RemoteEndPoint.Address))
        {
            shell.WriteError("Используй F8 при подключении к 127.0.0.1.");
            return;
        }

        if (args.Length != 1)
        {
            shell.WriteLine(Help);
            return;
        }

        switch (args[0])
        {
            case "demo":
            case "start":
                if (player.AttachedEntity is not { } owner)
                {
                    shell.WriteError("Зайди в раунд живым персонажем.");
                    return;
                }
                shell.WriteLine(_system.Start(owner, args[0] == "demo"));
                break;
            case "stop":
                _system.Stop();
                shell.WriteLine("Сеанс завершён. История бота очищена.");
                break;
            case "status":
                shell.WriteLine(_system.Status());
                break;
            default:
                shell.WriteLine(Help);
                break;
        }
    }
}
