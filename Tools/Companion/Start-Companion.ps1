# SPDX-License-Identifier: GPL-3.0-only
<#
.SYNOPSIS
    Запускает локальную игру: сервер только для этого компьютера и клиент, подключённый к нему.
.PARAMETER Map
    Карта станции, например WegaFalcon, WegaPacked, WegaMeta, WegaSilly.
.PARAMETER Preset
    Режим раунда: Greenshift (спокойная смена), Extended (с событиями), Sandbox и другие.
.PARAMETER Build
    Пересобрать игру. Нужно после обновления или правки кода.
.PARAMETER ServerOnly
    Запустить только сервер. Клиент подключается к localhost:<Port>.
#>
[CmdletBinding()]
param(
    [string] $Map = 'WegaFalcon',
    [string] $Preset = 'Greenshift',
    [int] $Port = 1212,
    [int] $LobbySeconds = 30,
    [switch] $Build,
    [switch] $ServerOnly
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$server = Join-Path $root 'bin\Content.Server\Content.Server.dll'
$client = Join-Path $root 'bin\Content.Client\Content.Client.dll'
$data = Join-Path $root 'local-data'

if (!(Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw 'Не найден .NET SDK 10. Установи его с https://dotnet.microsoft.com/download'
}
if (!(Test-Path (Join-Path $root 'RobustToolbox\MSBuild\Robust.Properties.targets'))) {
    throw 'Нет движка игры. Выполни в папке проекта: git submodule update --init --recursive'
}
if ($Build -or !(Test-Path $server) -or !(Test-Path $client)) {
    Write-Host 'Собираю игру. В первый раз это занимает несколько минут.'
    foreach ($project in 'Content.Server', 'Content.Client') {
        dotnet build (Join-Path $root "$project\$project.csproj") -c Release -v quiet -nologo '-clp:ErrorsOnly'
        if ($LASTEXITCODE -ne 0) { throw "$project не собрался. Сообщения об ошибках выше." }
    }
}
if (Get-NetTCPConnection -State Listen -LocalPort $Port -ErrorAction SilentlyContinue) {
    throw "Порт $Port занят. Возможно, сервер уже запущен. Закрой его или укажи другой: -Port 1213"
}

New-Item -ItemType Directory -Force $data | Out-Null
$token = [guid]::NewGuid().ToString('N')
$settings = @{
    'net.bindto' = '127.0.0.1'; 'net.port' = $Port; 'status.bind' = "127.0.0.1:$Port"; 'hub.advertise' = 'false'
    'console.loginlocal' = 'true'; 'watchdog.token' = $token; 'game.hostname' = 'Companion'
    'game.map' = $Map; 'game.defaultpreset' = $Preset; 'game.lobbyduration' = $LobbySeconds
    'game.role_timers' = 'false'; 'game.role_loadout_timers' = 'false'; 'afk.time' = '0'; 'admin.afk_time' = '0'
    'shuttle.arrivals' = 'false'; 'shuttle.auto_call_time' = '0'; 'pathfinding.enabled' = 'true'
}
$arguments = @("`"$server`"", '--data-dir', "`"$data`"")
foreach ($s in $settings.GetEnumerator()) { $arguments += '--cvar', "$($s.Key)=$($s.Value)" }

$process = Start-Process dotnet -ArgumentList $arguments -WorkingDirectory $root -PassThru -WindowStyle Minimized
Write-Host "Сервер запускается (карта $Map, режим $Preset). Персонажи, память и ключ лежат в $data"
$ready = $false
for ($i = 0; $i -lt 240 -and !$ready; $i++) {
    if ($process.HasExited) { throw "Сервер закрылся при запуске, код $($process.ExitCode)." }
    try { $null = Invoke-RestMethod "http://127.0.0.1:$Port/status" -TimeoutSec 2; $ready = $true }
    catch { Start-Sleep -Milliseconds 500 }
}
if (!$ready) { throw 'Сервер не ответил за две минуты. Посмотри сообщения в его окне.' }
if ($ServerOnly) {
    Write-Host "Готово. Подключайся к localhost:$Port. Чтобы закончить, набери shutdown в окне сервера."
    return
}

Write-Host 'Запускаю клиент. В игре: Esc, затем «ИИ-персонаж». Закрой игру, и сервер остановится сам.'
try {
    & dotnet $client --connect --connect-address "127.0.0.1:$Port" --username Player
}
finally {
    if (!$process.HasExited) {
        try {
            $null = Invoke-RestMethod "http://127.0.0.1:$Port/shutdown" -Method Post -Headers @{ WatchdogToken = $token } `
                -ContentType 'application/json' -Body '{"Reason":"Client closed"}' -TimeoutSec 10
        }
        catch { Write-Warning 'Сервер не принял команду остановки. Набери shutdown в его окне.' }
        $null = $process.WaitForExit(20000)
    }
}
