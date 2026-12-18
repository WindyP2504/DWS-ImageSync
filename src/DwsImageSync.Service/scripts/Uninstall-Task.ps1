#Requires -RunAsAdministrator
$ErrorActionPreference = 'Stop'
$taskName = 'DwsImageSync'

$task = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
if ($null -eq $task) {
    Write-Host "Task $taskName is not installed."
    return
}
if ($task.State -eq 'Running') { Stop-ScheduledTask -TaskName $taskName }
Unregister-ScheduledTask -TaskName $taskName -Confirm:$false
Write-Host "Removed task $taskName. Logs, appsettings.json, s3-secret.dat and the SQL table are kept."
