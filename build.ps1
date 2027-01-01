param(
    [Parameter(Mandatory = $false)]
    [string]$GameDir = "C:\Program Files (x86)\Steam\steamapps\common\7 Days To Die Dedicated Server",
    [Parameter(Mandatory = $false)]
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$project = Join-Path $PSScriptRoot "src\PPQ.Game\PPQ.Game.csproj"

dotnet build $project -c $Configuration -p:GameDir="$GameDir"
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

Write-Host "PPQ build output: $PSScriptRoot\dist\Mods\POIProtectionQuest"
