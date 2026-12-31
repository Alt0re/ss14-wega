// SPDX-License-Identifier: GPL-3.0-only
using Content.Server.Administration;
using Content.Server.Administration.Managers;
using Content.Server.EUI;
using Content.Shared.Administration;
using Robust.Shared.Console;

namespace Content.Server.Roleplay;

/// <summary>Opens the panel. The menu button runs the same command, so nothing has to be typed by hand.</summary>
[AdminCommand(AdminFlags.Admin)]
public sealed partial class CompanionCommand : LocalizedEntityCommands
{
    [Dependency] private CompanionSystem _system = default!;
    [Dependency] private EuiManager _eui = default!;
    [Dependency] private IAdminManager _admins = default!;

    public override string Command => "companion";
    public override string Description => "Панель ИИ-персонажа для локальной игры.";
    public override string Help => "companion [start | demo | stop]\nБез аргументов открывает панель управления.";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (shell.Player is not { } player || !CompanionEui.Allowed(_admins, player))
        {
            shell.WriteError("ИИ-персонаж работает только в локальной игре: подключись к своему серверу по адресу localhost.");
            return;
        }

        switch (args.Length == 0 ? "" : args[0])
        {
            case "":
                _eui.OpenEui(new CompanionEui(), player);
                break;
            case "start" or "demo":
                shell.WriteLine(_system.Start(player, args[0] == "demo"));
                break;
            case "stop":
                shell.WriteLine(_system.Stop());
                break;
            default:
                shell.WriteLine(Help);
                break;
        }
    }

    public override CompletionResult GetCompletion(IConsoleShell shell, string[] args) =>
        args.Length == 1 ? CompletionResult.FromHintOptions(["start", "demo", "stop"], "действие") : CompletionResult.Empty;
}
