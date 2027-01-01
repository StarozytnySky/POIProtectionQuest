$ErrorActionPreference = "Stop"
$project = Join-Path $PSScriptRoot "tests\PPQ.Core.SmokeTests\PPQ.Core.SmokeTests.csproj"

dotnet run --project $project -c Release
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}
