# SPDX-License-Identifier: GPL-3.0-only
[CmdletBinding()]
param(
    [string] $Card = (Join-Path $PSScriptRoot 'card.example.json'),
    [string] $Endpoint = '',
    [string] $Model = '',
    [switch] $AskKey
)

$ErrorActionPreference = 'Stop'
if ([bool]$Endpoint -ne [bool]$Model -or ($AskKey -and !$Endpoint)) {
    throw 'Set -Endpoint and -Model together. -AskKey requires both.'
}
$cardPath = (Resolve-Path -LiteralPath $Card).Path
$oldUrl = $env:WEGA_RP_URL
$oldModel = $env:WEGA_RP_MODEL
$oldKey = $env:WEGA_RP_KEY
$oldCard = $env:WEGA_RP_CARD
Push-Location (Join-Path $PSScriptRoot '..\..')
try {
    if (!(Test-Path 'RobustToolbox\MSBuild\Robust.Properties.targets')) {
        throw 'Missing engine. Use git clone --recursive or git submodule update --init --recursive.'
    }
    $env:WEGA_RP_KEY = $null
    dotnet build Content.Server/Content.Server.csproj
    if ($LASTEXITCODE -ne 0) { throw 'Server build failed.' }
    $env:WEGA_RP_CARD = $cardPath
    $env:WEGA_RP_URL = $Endpoint
    $env:WEGA_RP_MODEL = $Model
    if ($AskKey) {
        $secret = Read-Host 'Provider API key' -AsSecureString
        try {
            $env:WEGA_RP_KEY = [System.Net.NetworkCredential]::new('', $secret).Password
        } finally { $secret.Dispose() }
    }
    if ($Endpoint) { Write-Host 'F8 > companion start' } else { Write-Host 'F8 > companion demo' }
    dotnet bin/Content.Server/Content.Server.dll --cvar net.bindto=127.0.0.1 --cvar status.bind=127.0.0.1:1212 --cvar hub.advertise=false
    if ($LASTEXITCODE -ne 0) { throw 'Server exited with an error.' }
} finally {
    $env:WEGA_RP_KEY = $oldKey
    $env:WEGA_RP_CARD = $oldCard
    $env:WEGA_RP_MODEL = $oldModel
    $env:WEGA_RP_URL = $oldUrl
    Pop-Location
}
