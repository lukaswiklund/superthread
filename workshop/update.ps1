#Requires -Version 7
# Uploads a new build to the Workshop item in item-id.txt. Title, description, preview and tags stay as
# they are on Steam. The first upload happens in game (see README), because only the game tags it "Mod".
param(
    [Parameter(Mandatory)] [string] $SteamUser,
    [Parameter(Mandatory)] [string] $ChangeNote
)
$ErrorActionPreference = 'Stop'

$idFile = Join-Path $PSScriptRoot 'item-id.txt'
if (-not (Test-Path $idFile)) { throw "Missing $idFile. Publish from the game first, then put the item's ID in it." }
$itemId = (Get-Content $idFile -Raw).Trim()

$steamcmd = $env:STEAMCMD ?? (Get-Command steamcmd -ErrorAction SilentlyContinue)?.Source
if (-not $steamcmd) { throw 'SteamCMD not found: put steamcmd on PATH or set STEAMCMD to steamcmd.exe.' }

$staging = Join-Path ([IO.Path]::GetTempPath()) 'superthread-workshop'
Remove-Item $staging -Recurse -Force -ErrorAction SilentlyContinue
dotnet build (Join-Path $PSScriptRoot '../src/Superthread') -c Release "-p:LocalModsDir=$staging"
if ($LASTEXITCODE) { exit $LASTEXITCODE }

# VDF treats backslashes as escapes, so values use forward slashes and no double quotes.
$content = (Join-Path $staging 'Superthread') -replace '\\', '/'
$note = $ChangeNote -replace '\\', '/' -replace '"', "'"
$vdf = Join-Path $staging 'item.vdf'
@"
"workshopitem"
{
    "appid" "255710"
    "publishedfileid" "$itemId"
    "contentfolder" "$content"
    "changenote" "$note"
}
"@ | Set-Content $vdf

# Prompts for the password and Steam Guard code.
& $steamcmd +login $SteamUser +workshop_build_item $vdf +quit
exit $LASTEXITCODE
