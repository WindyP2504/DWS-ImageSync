#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Registers DwsImageSync as a Windows Service (automatic, delayed start, restart on failure).

.PARAMETER Credential
  Windows account for the service. It needs: read/delete on the image folder, Internet access,
  and the SQL rights granted by sql\03_SERVICE_PERMISSIONS.sql (DWS_IMAGE_SYNC read/write,
  WCS_TRACK -> WCS_TRACK_HIS move).
  Omit to run as LocalSystem (then run that script with @Login = NT AUTHORITY\SYSTEM).
#>
param(
    [System.Management.Automation.PSCredential]$Credential
)

$ErrorActionPreference = 'Stop'
$serviceName = 'DwsImageSync'
$applicationDirectory = Split-Path -Parent $PSScriptRoot
$executablePath = Join-Path $applicationDirectory 'DwsImageSync.exe'

if (-not (Test-Path -LiteralPath $executablePath -PathType Leaf)) {
    throw "Run the copy of this script in the deployment folder: $executablePath"
}
if (Get-ScheduledTask -TaskName $serviceName -ErrorAction SilentlyContinue) {
    throw "Scheduled task $serviceName exists. Run Uninstall-Task.ps1 first (use either the task or the service)."
}
if (Get-Service -Name $serviceName -ErrorAction SilentlyContinue) {
    throw "Service $serviceName already exists. Run Uninstall-Service.ps1 first."
}

$logDirectory = Join-Path $applicationDirectory 'logs'
New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null

$parameters = @{
    Name           = $serviceName
    BinaryPathName = '"' + $executablePath + '"'
    DisplayName    = 'DWS Image Sync (S3)'
    Description    = 'Uploads DWS images from WCS-FTP-DWS to S3, saves links in DWS_IMAGE_SYNC and deletes local files after verified upload.'
    StartupType    = 'Automatic'
}
if ($null -ne $Credential) {
    $parameters.Credential = $Credential
    & icacls.exe $logDirectory '/grant' ($Credential.UserName + ':(OI)(CI)M') | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Unable to grant write access to the logs directory.' }
}
New-Service @parameters | Out-Null

& sc.exe config $serviceName 'start=' 'delayed-auto' | Out-Null
& sc.exe failure $serviceName 'reset=' '86400' 'actions=' 'restart/10000/restart/30000/restart/60000' | Out-Null
& sc.exe failureflag $serviceName '1' | Out-Null

Write-Host "Installed $serviceName (Automatic, delayed start, restart on failure)."
Write-Host 'Next: DwsImageSync.exe check, then Start-Service DwsImageSync'
