<#
.SYNOPSIS
    Publie Twitch Drops Miner (WinUI 3 / .NET 10 win-x64 self-contained, 0 prérequis)
    dans publish/, nettoie les langues satellites inutiles, puis compile l'installateur Inno Setup 6.
#>
[CmdletBinding()]
param(
    [switch]$SkipInstaller
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$Root = $PSScriptRoot
$PublishDir = Join-Path $Root 'publish'
$DistDir = Join-Path $Root 'dist'
$IssPath = Join-Path $Root 'installer\TwitchDropsMiner.iss'
$PropsPath = Join-Path $Root 'Directory.Build.props'

[xml]$propsXml = Get-Content -LiteralPath $PropsPath -Raw -Encoding UTF8
$AppVersion = ($propsXml.Project.PropertyGroup.VersionPrefix | Select-Object -First 1).Trim()
if ([string]::IsNullOrWhiteSpace($AppVersion)) {
    throw "Impossible de lire <VersionPrefix> dans $PropsPath"
}
Write-Host "Version détectée (Directory.Build.props) : v$AppVersion" -ForegroundColor Cyan

function Invoke-Checked {
    param([string]$File, [string[]]$Arguments)
    Write-Host ">> $File $($Arguments -join ' ')" -ForegroundColor Cyan
    & $File @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "Commande échouée ($LASTEXITCODE) : $File"
    }
}

function Find-Iscc {
    $candidates = @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
        'C:\Program Files\Inno Setup 6\ISCC.exe'
    )
    foreach ($c in $candidates) {
        if (Test-Path -LiteralPath $c) { return $c }
    }
    $cmd = Get-Command 'ISCC.exe' -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    throw "ISCC.exe (Inno Setup 6) introuvable."
}

Write-Host '=== 1. Arrêt des instances éventuelles et nettoyage ===' -ForegroundColor Green
Get-Process -Name 'TwitchDropsMiner' -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith($PublishDir, [StringComparison]::OrdinalIgnoreCase) } |
    Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 250

if (Test-Path -LiteralPath $PublishDir) {
    Remove-Item -LiteralPath $PublishDir -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $PublishDir, $DistDir | Out-Null

Write-Host '=== 2. Publication de TwitchDropsMiner.App (WinUI 3 + WindowsAppSDK self-contained) ===' -ForegroundColor Green
Invoke-Checked 'dotnet' @(
    'publish', (Join-Path $Root 'src\TwitchDropsMiner.App\TwitchDropsMiner.App.csproj'),
    '-c', 'Release',
    '-r', 'win-x64',
    '-p:Platform=x64',
    '--self-contained', 'true',
    '-p:PublishReadyToRun=false',
    '-o', $PublishDir
)

Write-Host '=== 3. Nettoyage des langues satellites inutiles et des symboles .pdb ===' -ForegroundColor Green
$keepLocales = @('fr', 'fr-FR', 'en', 'en-US')
$localePattern = '^[a-z]{2,3}(-[A-Za-z0-9]{2,8}){0,2}$'
$nonLocaleDirs = @('Assets', 'Microsoft.UI.Xaml', 'runtimes', 'win-x64', 'cache', 'webview2')

Get-ChildItem -Path $PublishDir -Directory | ForEach-Object {
    $name = $_.Name
    if ($nonLocaleDirs -contains $name) { return }
    if ($name -match $localePattern -and ($keepLocales -notcontains $name)) {
        Remove-Item -LiteralPath $_.FullName -Recurse -Force
    }
}

Get-ChildItem -Path $PublishDir -Filter '*.pdb' -Recurse -File | Remove-Item -Force

$pubSizeMb = [Math]::Round(((Get-ChildItem -Path $PublishDir -Recurse -File | Measure-Object Length -Sum).Sum / 1MB), 1)
Write-Host "Dossier publish/ prêt : $pubSizeMb Mo" -ForegroundColor Yellow

if (-not $SkipInstaller) {
    Write-Host "=== 4. Compilation de l'installateur Inno Setup 6 (v$AppVersion) ===" -ForegroundColor Green
    $iscc = Find-Iscc
    Invoke-Checked $iscc @("/DAppVersion=$AppVersion", $IssPath)
    $setupFile = Join-Path $DistDir "TwitchDropsMiner-Setup-$AppVersion.exe"
    if (Test-Path -LiteralPath $setupFile) {
        $setupMb = [Math]::Round(((Get-Item -LiteralPath $setupFile).Length / 1MB), 1)
        Write-Host "Installateur généré : $setupFile ($setupMb Mo)" -ForegroundColor Green
    }
}
