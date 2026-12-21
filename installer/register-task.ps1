# Registers the "G14 Pilot" scheduled task: starts the background logger at logon with the highest privileges
# (needed for the Ryzen power route) without a UAC prompt each time. Run by the installer.
param([Parameter(Mandatory = $true)][string]$ExePath)

$ErrorActionPreference = 'Stop'
$user = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name

$action    = New-ScheduledTaskAction -Execute $ExePath -Argument '--background'
$trigger   = New-ScheduledTaskTrigger -AtLogOn -User $user
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest
$settings  = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
              -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -StartWhenAvailable

Register-ScheduledTask -TaskName 'G14 Pilot' -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
