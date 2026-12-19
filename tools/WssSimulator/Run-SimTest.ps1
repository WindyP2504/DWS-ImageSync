<#
.SYNOPSIS
  End-to-end test on this machine: sample DWS images -> fake WCS rows -> DwsImageSync -> S3 test bucket -> fake WSS.

.DESCRIPTION
  1. Copies the sample images to simtest-run\<time>\images (the originals are never touched;
     DwsImageSync deletes the copies after a verified upload).
  2. Creates the test database (name must contain SIM or TEST) and runs sql\01_DWS_IMAGE_SYNC.sql.
  3. Starts the WSS simulator (API-1 + API-2) on 127.0.0.1:9800.
  4. "seed": plays WCS for every image (API-1 with all codes joined by '|', WCS_TRACK + WCS_PARCEL_FRAME).
  5. Runs DwsImageSync.exe console for -RunSeconds with Wms.Mode=Measurement pointed at the simulator.
     Uploads go to the real S3 bucket from config\appsettings.json, under the "simtest/" prefix.
  6. Prints what happened (SQL state, API-2 checks) and stops the simulator.

.EXAMPLE
  .\tools\WssSimulator\Run-SimTest.ps1
  .\tools\WssSimulator\Run-SimTest.ps1 -Api2Mode Flag0 -RunSeconds 60
#>
param(
    [string]$Images = (Join-Path $PSScriptRoot "..\..\samples\DWS-Images"),
    [string]$Server = ".\SQLEXPRESS",
    [string]$Database = "KV2_WCS_SIMTEST",
    [int]$RunSeconds = 90,
    [ValidateSet("Ok", "Flag0", "Http500", "Timeout")]
    [string]$Api2Mode = "Ok",
    [string]$SecretFile = "",
    [string]$KeyPrefix = "simtest/",
    [switch]$KeepDatabase
)

$ErrorActionPreference = "Stop"
$repo = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
$run = Join-Path $repo "simtest-run\$stamp"
$simExe = Join-Path $repo "tools\WssSimulator\bin\Debug\net48\WssSimulator.exe"
$syncExe = Join-Path $repo "src\DwsImageSync.Service\bin\Debug\net48\DwsImageSync.exe"
if (-not $SecretFile) { $SecretFile = Join-Path $repo "src\DwsImageSync.Service\bin\Debug\net48\s3-secret.dat" }
$connection = "Data Source=$Server;Initial Catalog=$Database;Integrated Security=True;Connect Timeout=10"

function Step($text) { Write-Host ""; Write-Host "=== $text" -ForegroundColor White }

if (-not (Test-Path $SecretFile)) { throw "S3 secret not found: $SecretFile. Run 'DwsImageSync.exe set-secret --from-file <SecretKey.txt>' first." }
if (-not (Test-Path $Images)) { throw "Image folder not found: $Images" }

Step "Build"
dotnet build (Join-Path $repo "DWS-ImageSync.sln") -c Debug -nologo -v q | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Build failed" }

Step "Copy images to $run\images"
New-Item -ItemType Directory -Force (Join-Path $run "images") | Out-Null
Copy-Item -Path (Join-Path $Images "*") -Destination (Join-Path $run "images") -Recurse
$copied = @(Get-ChildItem (Join-Path $run "images") -Recurse -File)
Write-Host "$($copied.Count) image(s) copied"

Step "Simulator config"
$simConfig = Get-Content (Join-Path $repo "tools\WssSimulator\wss-sim.json") -Raw | ConvertFrom-Json
$simConfig.Api2Mode = $Api2Mode
$simConfig.DataFolder = Join-Path $run "sim-data"
$simConfigPath = Join-Path $run "wss-sim.json"
$simConfig | ConvertTo-Json -Depth 10 | Set-Content $simConfigPath -Encoding UTF8
Write-Host "API-2 mode: $Api2Mode"

Step "Database $Database on $Server"
# Build the list explicitly: "if" output of a one-item array is unrolled to a plain string in PowerShell 5.1.
[string[]]$recreate = @()
if (-not $KeepDatabase) { $recreate += "--recreate" }
& $simExe setup-db --connection $connection $recreate --sync-sql (Join-Path $repo "sql\01_DWS_IMAGE_SYNC.sql")
if ($LASTEXITCODE -ne 0) { throw "setup-db failed" }

$sim = $null
try {
    Step "Start WSS simulator"
    $sim = Start-Process -FilePath $simExe -ArgumentList @("serve", "--config", "`"$simConfigPath`"") -PassThru -NoNewWindow `
        -RedirectStandardOutput (Join-Path $run "wss-simulator.log") -RedirectStandardError (Join-Path $run "wss-simulator.err.log")
    $ready = $false
    for ($i = 0; $i -lt 30 -and -not $ready; $i++) {
        Start-Sleep -Milliseconds 300
        try { Invoke-RestMethod "http://127.0.0.1:9800/health" -TimeoutSec 2 | Out-Null; $ready = $true } catch { }
    }
    if (-not $ready) { throw "WSS simulator did not start (port 9800 busy?). See $run\wss-simulator.err.log" }
    Write-Host "Simulator PID $($sim.Id) on http://127.0.0.1:9800"

    Step "Seed: WCS asks WSS API-1 and writes WCS_TRACK"
    & $simExe seed --config $simConfigPath --connection $connection --images (Join-Path $run "images")
    if ($LASTEXITCODE -ne 0) { throw "seed failed" }

    Step "DwsImageSync settings"
    $settings = Get-Content (Join-Path $repo "config\appsettings.json") -Raw | ConvertFrom-Json
    $settings.ImageRoot = Join-Path $run "images"
    $settings.ConnectionString = $connection
    $settings.S3.SecretFile = $SecretFile
    $settings.S3.KeyPrefix = $KeyPrefix
    $settings.Scan.MinFileAgeSeconds = 0
    $settings.Wms.Mode = "Measurement"
    $settings.Wms.Url = "http://127.0.0.1:9800/wss/api/v1/parcel/measurement"
    $settings.Wms.SendBackfill = $true
    $settings.Wms.TimeoutSeconds = 5
    $settings.Wms.MaxRetries = 3
    $settings.Log.Folder = Join-Path $run "logs"
    $settings.Log.SummaryIntervalSeconds = 30
    $settingsPath = Join-Path $run "appsettings.json"
    $settings | ConvertTo-Json -Depth 10 | Set-Content $settingsPath -Encoding UTF8
    Write-Host "Bucket $($settings.S3.Bucket), prefix '$KeyPrefix', WSS $($settings.Wms.Url)"

    Step "Run DwsImageSync for $RunSeconds s"
    & $syncExe console --config $settingsPath --run-for $RunSeconds 2>&1 | ForEach-Object {
        $line = "$_"
        if ($line -match "ERROR|FAILED") { Write-Host $line -ForegroundColor Red }
        elseif ($line -match "WARN") { Write-Host $line -ForegroundColor Yellow }
        elseif ($line -match "UPLOAD|WMS|ARCHIVE|MATCH") { Write-Host $line }
    }
}
finally {
    if ($sim -and -not $sim.HasExited) { Stop-Process -Id $sim.Id -Force }
}

Step "Result: images (dbo.DWS_IMAGE_SYNC)"
$q = @"
SET NOCOUNT ON;
SELECT FileName, CASE Status WHEN 0 THEN 'New' WHEN 1 THEN 'Ready' WHEN 2 THEN 'Uploaded' WHEN 3 THEN 'Done' WHEN 9 THEN 'Failed' END AS Status,
       CASE MatchKind WHEN 0 THEN 'Pending' WHEN 1 THEN 'Matched' WHEN 2 THEN 'Unmatched' WHEN 3 THEN 'Corrupt' END AS Match,
       TrackId, CASE WHEN WmsSentAt IS NULL THEN 'no' ELSE 'yes' END AS SentWss,
       CASE WHEN DeletedAt IS NULL THEN 'no' ELSE 'yes' END AS LocalDeleted, LEFT(ISNULL(LastError,''),60) AS LastError
FROM dbo.DWS_IMAGE_SYNC ORDER BY FileName;
"@
sqlcmd -S $Server -d $Database -E -W -s " | " -Q $q

Step "Result: parcels"
$q = @"
SET NOCOUNT ON;
SELECT 'WCS_TRACK' AS TableName, Id, BARCODE, ALLOC_DEST, ACTUAL_DEST, SEND_STATUS, SORT_STATE FROM dbo.WCS_TRACK
UNION ALL
SELECT 'WCS_TRACK_HIS', Id, BARCODE, ALLOC_DEST, ACTUAL_DEST, SEND_STATUS, SORT_STATE FROM dbo.WCS_TRACK_HIS
ORDER BY Id;
"@
sqlcmd -S $Server -d $Database -E -W -s " | " -Q $q

Step "Result: API-2 calls received by the simulator"
$api2 = Join-Path $run "sim-data\api2-measurement.jsonl"
if (Test-Path $api2) {
    Get-Content $api2 | ForEach-Object {
        $o = $_ | ConvertFrom-Json
        $color = if ($o.ok) { "Cyan" } else { "Red" }
        $urls = @($o.body.urls).Count
        Write-Host ("{0,-20} w={1,-6} L={2,-4} W={3,-4} H={4,-4} urls={5} known={6} {7}" -f $o.body.parcel_code, $o.body.weight, $o.body.length,
            $o.body.width, $o.body.height, $urls, $o.known_from_api1, (($o.problems + $o.notes) -join "; ")) -ForegroundColor $color
    }
} else { Write-Host "No API-2 call received." -ForegroundColor Yellow }

$left = @(Get-ChildItem (Join-Path $run "images") -Recurse -File).Count
Write-Host ""
Write-Host "Local copies left: $left of $($copied.Count)   (originals in $Images untouched)"
Write-Host "Run folder: $run"
