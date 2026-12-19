#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Runs DwsImageSync from Task Scheduler ("DwsImageSync.exe console"), as SYSTEM, at Windows start.

  - Starts 1 minute after boot (SQL Server is up by then), no login needed.
  - A second trigger every 5 minutes starts it again if it has exited; only one copy ever runs.
  - No time limit. Stopping the task kills the process; nothing is lost (state is in SQL,
    a file is deleted only after its upload is verified), the next start continues.
  Do not also install the Windows Service (Install-Service.ps1): use one or the other.

.PARAMETER Credential
  Run as this Windows account instead of SYSTEM. It needs read/delete on the image folder,
  Internet access and the SQL rights of sql\03_SERVICE_PERMISSIONS.sql.
#>
param(
    [System.Management.Automation.PSCredential]$Credential
)

$ErrorActionPreference = 'Stop'
$taskName = 'DwsImageSync'
$applicationDirectory = Split-Path -Parent $PSScriptRoot
$executablePath = Join-Path $applicationDirectory 'DwsImageSync.exe'

if (-not (Test-Path -LiteralPath $executablePath -PathType Leaf)) {
    throw "Run the copy of this script in the deployment folder: $executablePath"
}
if (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue) {
    throw "Task $taskName already exists. Run Uninstall-Task.ps1 first."
}
if (Get-Service -Name $taskName -ErrorAction SilentlyContinue) {
    throw "Windows Service $taskName is installed. Run Uninstall-Service.ps1 first (use either the service or the task)."
}

$action = New-ScheduledTaskAction -Execute $executablePath -Argument 'console' -WorkingDirectory $applicationDirectory

$atStartup = New-ScheduledTaskTrigger -AtStartup
$atStartup.Delay = 'PT1M'
$watchdog = New-ScheduledTaskTrigger -Once -At (Get-Date).Date -RepetitionInterval (New-TimeSpan -Minutes 5)

$settings = New-ScheduledTaskSettingsSet `
    -ExecutionTimeLimit ([TimeSpan]::Zero) `
    -MultipleInstances IgnoreNew `
    -StartWhenAvailable `
    -AllowStartIfOnBatteries `
    -DontStopIfGoingOnBatteries `
    -RestartCount 999 `
    -RestartInterval (New-TimeSpan -Minutes 1)

$description = 'DWS-ImageSync: uploads DWS images to S3, sends them to WSS, moves finished parcels to WCS_TRACK_HIS. Log: ' +
    (Join-Path $applicationDirectory 'DwsImageSync-yyyy-MM-dd.txt')

if ($null -ne $Credential) {
    # Log files DwsImageSync-yyyy-MM-dd.txt are written next to the exe.
    & icacls.exe $applicationDirectory '/grant' ($Credential.UserName + ':(OI)(CI)M') | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Unable to grant write access to the program folder (log files).' }
    Register-ScheduledTask -TaskName $taskName -Description $description -Action $action `
        -Trigger $atStartup, $watchdog -Settings $settings -RunLevel Highest `
        -User $Credential.UserName -Password $Credential.GetNetworkCredential().Password | Out-Null
}
else {
    $principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    Register-ScheduledTask -TaskName $taskName -Description $description -Action $action `
        -Trigger $atStartup, $watchdog -Settings $settings -Principal $principal | Out-Null
}

Write-Host "Created task $taskName (at startup + every 5 min if not running, no time limit)."
Write-Host 'Start now:  Start-ScheduledTask DwsImageSync'
Write-Host 'Status:     Get-ScheduledTask DwsImageSync | Get-ScheduledTaskInfo'
Write-Host 'Stop:       Disable-ScheduledTask DwsImageSync; Stop-ScheduledTask DwsImageSync   (Stop alone restarts within 5 min)'
