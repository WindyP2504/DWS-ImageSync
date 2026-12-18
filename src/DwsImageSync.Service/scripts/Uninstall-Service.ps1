#Requires -RunAsAdministrator
$ErrorActionPreference = 'Stop'
$serviceName = 'DwsImageSync'

$service = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
if ($null -eq $service) {
    Write-Host "Service $serviceName is not installed."
    return
}
if ($service.Status -ne 'Stopped') {
    Stop-Service -Name $serviceName
    $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(90))
}
& sc.exe delete $serviceName | Out-Null
if ($LASTEXITCODE -ne 0) { throw "sc.exe delete failed with exit code $LASTEXITCODE" }
Write-Host "Removed $serviceName. Logs, appsettings.json, s3-secret.dat and the SQL table are kept."
