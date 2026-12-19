param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [switch]$RunTests,
    # Copies the service to this folder (appsettings.json and s3-secret.dat already there are kept).
    [string]$Deploy
)

$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    & dotnet build 'DWS-ImageSync.sln' -c $Configuration -nologo -v minimal
    if ($LASTEXITCODE -ne 0) { throw "Build failed: exit code $LASTEXITCODE" }

    if ($RunTests) {
        & ".\tests\DwsImageSync.Tests\bin\$Configuration\net48\DwsImageSync.Tests.exe"
        if ($LASTEXITCODE -ne 0) { throw "Tests failed: exit code $LASTEXITCODE" }
    }

    if ($Deploy) {
        New-Item -ItemType Directory -Path $Deploy -Force | Out-Null
        $keep = @('appsettings.json', 's3-secret.dat')
        # Service first, then the monitor window into the same folder (it reads the same appsettings.json).
        foreach ($output in @(".\src\DwsImageSync.Service\bin\$Configuration\net48", ".\src\DwsImageSync.Monitor\bin\$Configuration\net48")) {
            Get-ChildItem $output -Recurse -File | ForEach-Object {
                $relative = $_.FullName.Substring((Resolve-Path $output).Path.Length + 1)
                $target = Join-Path $Deploy $relative
                if (($keep -contains $relative) -and (Test-Path $target)) { return }
                New-Item -ItemType Directory -Path (Split-Path $target) -Force | Out-Null
                Copy-Item $_.FullName $target -Force
            }
        }
        Write-Host "Deployed to $Deploy (existing appsettings.json / s3-secret.dat kept)."
    }
}
finally {
    Pop-Location
}
