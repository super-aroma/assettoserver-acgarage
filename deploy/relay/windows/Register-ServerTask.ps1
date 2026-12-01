#Requires -Version 5.1
<#
.SYNOPSIS
Optional: runs AssettoServer.exe as a scheduled task that starts at boot, whether
anyone is logged on or not, restarts it when it exits, and restarts it once a day.

.DESCRIPTION
Registers the task \ACGarage\<TaskName>. The task runs a small supervisor loop
(this same script with -RunLoop, copied to C:\ProgramData\ACGarageRelay\bin) that:
  1. waits until the VPS answers through the tunnel (-WaitForHost, max -WaitTimeoutSec),
     because AssettoServer registers to the Kunos lobby only once at startup and does
     not retry if that fails;
  2. starts AssettoServer.exe in -ServerDir (with -ServerArgs);
  3. restarts it 15 s after it exits or crashes;
  4. restarts it every day at -DailyRestartTime (default 05:10; if the router reboots
     at a fixed time, pick a time a little after it), so it re-registers to the lobby
     with a fresh connection.
Log: <ServerDir>\acgarage-runner-<TaskName>.log

Two servers on one PC: run this twice with different -TaskName (and -ServerDir or
-ServerArgs '--preset <name>').

.PARAMETER ServerDir
Folder that contains AssettoServer.exe.

.PARAMETER TaskName
Default: AssettoServer. Letters, digits, '_', '.', '-'.

.PARAMETER ServerArgs
Extra command line for AssettoServer.exe, e.g. '--preset timeattack'.

.PARAMETER DailyRestartTime
HH:mm, local time. Default 05:10. Pass '' to disable the daily restart.

.PARAMETER WaitForHost
Host that must answer ping before the server starts. Default 10.96.0.1 (the VPS
through the tunnel). Pass '' to disable.

.PARAMETER RunAsSystem
Run as SYSTEM instead of the current user (S4U logon, no password stored).

.PARAMETER NoStart
Register only; do not start the task now.

.PARAMETER Stop
Stop the task and the AssettoServer process it started.

.PARAMETER Unregister
Stop and remove the task.

.EXAMPLE
.\Register-ServerTask.ps1 -ServerDir 'D:\AssettoServer'

.EXAMPLE
.\Register-ServerTask.ps1 -ServerDir 'D:\AssettoServer' -TaskName chill -ServerArgs '--preset chill'
#>
[CmdletBinding(DefaultParameterSetName = 'Register')]
param(
    [Parameter(Mandatory = $true, ParameterSetName = 'Register')]
    [string]$ServerDir,

    [Parameter(ParameterSetName = 'Register')]
    [Parameter(ParameterSetName = 'Stop')]
    [Parameter(ParameterSetName = 'Unregister')]
    [string]$TaskName = 'AssettoServer',

    [Parameter(ParameterSetName = 'Register')]
    [AllowEmptyString()]
    [string]$ServerArgs = '',

    [Parameter(ParameterSetName = 'Register')]
    [AllowEmptyString()]
    [string]$DailyRestartTime = '05:10',

    [Parameter(ParameterSetName = 'Register')]
    [AllowEmptyString()]
    [string]$WaitForHost = '10.96.0.1',

    [Parameter(ParameterSetName = 'Register')]
    [int]$WaitTimeoutSec = 300,

    [Parameter(ParameterSetName = 'Register')]
    [switch]$RunAsSystem,

    [Parameter(ParameterSetName = 'Register')]
    [switch]$NoStart,

    [Parameter(Mandatory = $true, ParameterSetName = 'Stop')]
    [switch]$Stop,

    [Parameter(Mandatory = $true, ParameterSetName = 'Unregister')]
    [switch]$Unregister,

    # internal: used by the scheduled task
    [Parameter(Mandatory = $true, ParameterSetName = 'RunLoop')]
    [switch]$RunLoop,

    [Parameter(Mandatory = $true, ParameterSetName = 'RunLoop')]
    [string]$TaskConfig
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'AcgarageRelay.psm1') -Force

$TaskPath = '\ACGarage\'
$BinDir = Join-Path (Join-Path $env:ProgramData 'ACGarageRelay') 'bin'

function Get-PidFilePath([string]$Dir, [string]$Name) { return (Join-Path $Dir ('acgarage-runner-' + $Name + '.pid')) }

function Invoke-RecordedServerStop([string]$PidFile) {
    # stops the AssettoServer.exe recorded in the pid file, if it is still that process
    if (-not (Test-Path -LiteralPath $PidFile)) { return $false }
    $parts = (Get-Content -LiteralPath $PidFile -Raw).Trim() -split ';'
    Remove-Item -LiteralPath $PidFile -Force -ErrorAction SilentlyContinue
    if ($parts.Count -ne 2) { return $false }
    $proc = Get-Process -Id ([int]$parts[0]) -ErrorAction SilentlyContinue
    if ($null -eq $proc -or $proc.ProcessName -ne 'AssettoServer') { return $false }
    if ($proc.StartTime.ToUniversalTime().Ticks -ne [long]$parts[1]) { return $false }
    Stop-Process -Id $proc.Id -Force
    return $true
}

# =========================================================== supervisor loop
if ($RunLoop) {
    $cfg = Get-Content -LiteralPath $TaskConfig -Raw | ConvertFrom-Json
    $exe = Join-Path $cfg.ServerDir 'AssettoServer.exe'
    $log = Join-Path $cfg.ServerDir ('acgarage-runner-' + $cfg.TaskName + '.log')
    $pidFile = Get-PidFilePath -Dir $cfg.ServerDir -Name $cfg.TaskName

    function Write-RunnerLog([string]$Text) {
        try {
            if ((Test-Path -LiteralPath $log) -and (Get-Item -LiteralPath $log).Length -gt 5MB) {
                Move-Item -LiteralPath $log -Destination ($log + '.old') -Force
            }
            Add-Content -LiteralPath $log -Value ('{0:yyyy-MM-dd HH:mm:ss} {1}' -f (Get-Date), $Text)
        } catch {
            Write-Verbose ('cannot write the runner log: ' + $_.Exception.Message)
        }
    }

    Write-RunnerLog ('runner started (pid {0}) for {1} {2}' -f $PID, $exe, $cfg.ServerArgs)
    if (Invoke-RecordedServerStop -PidFile $pidFile) { Write-RunnerLog 'stopped a server left over from the previous runner' }

    while ($true) {
        if ($cfg.WaitForHost) {
            $deadline = (Get-Date).AddSeconds([int]$cfg.WaitTimeoutSec)
            $up = $false
            while ((Get-Date) -lt $deadline) {
                $answered = $false
                try { $answered = Test-Connection -ComputerName $cfg.WaitForHost -Count 1 -Quiet } catch { $answered = $false }
                if ($answered) { $up = $true; break }
                Start-Sleep -Seconds 5
            }
            if ($up) { Write-RunnerLog ('{0} answers; starting the server' -f $cfg.WaitForHost) }
            else { Write-RunnerLog ('{0} did not answer within {1}s; starting anyway (lobby registration may fail)' -f $cfg.WaitForHost, $cfg.WaitTimeoutSec) }
        }
        if (-not (Test-Path -LiteralPath $exe)) {
            Write-RunnerLog "$exe not found; retrying in 60 s"
            Start-Sleep -Seconds 60
            continue
        }
        $startArgs = @{ FilePath = $exe; WorkingDirectory = $cfg.ServerDir; PassThru = $true; WindowStyle = 'Hidden' }
        if ($cfg.ServerArgs) { $startArgs['ArgumentList'] = $cfg.ServerArgs }
        try {
            $proc = Start-Process @startArgs
        } catch {
            Write-RunnerLog ('cannot start AssettoServer: {0}; retrying in 60 s' -f $_.Exception.Message)
            Start-Sleep -Seconds 60
            continue
        }
        $null = $proc.Handle   # keeps ExitCode readable after the process exits
        try { $proc.PriorityClass = [System.Diagnostics.ProcessPriorityClass]::Normal } catch { Write-RunnerLog 'could not set priority' }
        Set-Content -LiteralPath $pidFile -Value ('{0};{1}' -f $proc.Id, $proc.StartTime.ToUniversalTime().Ticks)
        Write-RunnerLog ('AssettoServer started, pid {0}' -f $proc.Id)

        $restartAt = $null
        if ($cfg.DailyRestartTime) { $restartAt = Get-NextDailyRun -Now (Get-Date) -TimeOfDay $cfg.DailyRestartTime }
        $daily = $false
        while (-not $proc.HasExited) {
            if ($null -ne $restartAt -and (Get-Date) -ge $restartAt) { $daily = $true; break }
            [void]$proc.WaitForExit(15000)
        }
        if ($daily) {
            Write-RunnerLog ('daily restart ({0})' -f $cfg.DailyRestartTime)
            Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
            [void]$proc.WaitForExit(30000)
        } else {
            Write-RunnerLog ('AssettoServer exited with code {0}; restarting in 15 s' -f $proc.ExitCode)
        }
        Remove-Item -LiteralPath $pidFile -Force -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 15
    }
}

# =========================================================== management
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if (-not ([Security.Principal.WindowsPrincipal]$identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this from an administrator PowerShell.'
}
$taskConfigPath = Join-Path $BinDir ('task-' + $TaskName + '.json')

function Invoke-ServerTaskStop {
    $task = Get-ScheduledTask -TaskPath $TaskPath -TaskName $TaskName -ErrorAction SilentlyContinue
    if ($null -ne $task) { Stop-ScheduledTask -TaskPath $TaskPath -TaskName $TaskName }
    if (Test-Path -LiteralPath $taskConfigPath) {
        $c = Get-Content -LiteralPath $taskConfigPath -Raw | ConvertFrom-Json
        if (Invoke-RecordedServerStop -PidFile (Get-PidFilePath -Dir $c.ServerDir -Name $TaskName)) {
            Write-Host "stopped AssettoServer ($TaskName)"
        }
    }
}

if ($Stop) {
    Invoke-ServerTaskStop
    Write-Host "Stopped. Start again with: Start-ScheduledTask -TaskPath '$TaskPath' -TaskName '$TaskName'"
    return
}

if ($Unregister) {
    Invoke-ServerTaskStop
    if ($null -ne (Get-ScheduledTask -TaskPath $TaskPath -TaskName $TaskName -ErrorAction SilentlyContinue)) {
        Unregister-ScheduledTask -TaskPath $TaskPath -TaskName $TaskName -Confirm:$false
    }
    Remove-Item -LiteralPath $taskConfigPath -Force -ErrorAction SilentlyContinue
    Write-Host "Removed the task $TaskPath$TaskName."
    return
}

# ------------------------------------------------------------------ register
$ServerDir = (Resolve-Path -LiteralPath $ServerDir).ProviderPath
if (-not (Test-Path -LiteralPath (Join-Path $ServerDir 'AssettoServer.exe'))) {
    throw "AssettoServer.exe not found in $ServerDir"
}
$cfg = Get-ServerTaskConfig -TaskName $TaskName -ServerDir $ServerDir -ServerArgs $ServerArgs `
    -DailyRestartTime $DailyRestartTime -WaitForHost $WaitForHost -WaitTimeoutSec $WaitTimeoutSec

# The task runs a copy of this script from a folder only administrators can change
# (Users may read and run it).
if (-not (Test-Path -LiteralPath $BinDir)) { New-Item -ItemType Directory -Path $BinDir -Force | Out-Null }
$r = Invoke-NativeCommand -FilePath 'icacls.exe' -ArgumentList @($BinDir, '/grant:r', '*S-1-5-18:(OI)(CI)F', '*S-1-5-32-544:(OI)(CI)F', '*S-1-5-32-545:(OI)(CI)RX')
if ($r.ExitCode -ne 0) { throw ("icacls failed: {0}" -f $r.Text) }
$r = Invoke-NativeCommand -FilePath 'icacls.exe' -ArgumentList @($BinDir, '/inheritance:r')
if ($r.ExitCode -ne 0) { throw ("icacls failed: {0}" -f $r.Text) }
Copy-Item -LiteralPath $PSCommandPath -Destination (Join-Path $BinDir 'Register-ServerTask.ps1') -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'AcgarageRelay.psm1') -Destination (Join-Path $BinDir 'AcgarageRelay.psm1') -Force
$cfg | ConvertTo-Json | Set-Content -LiteralPath $taskConfigPath -Encoding UTF8

$psExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$argString = Get-RunnerArgumentString -ScriptPath (Join-Path $BinDir 'Register-ServerTask.ps1') -TaskConfigPath $taskConfigPath
$action = New-ScheduledTaskAction -Execute $psExe -Argument $argString -WorkingDirectory $ServerDir
$trigger = New-ScheduledTaskTrigger -AtStartup
$trigger.Delay = 'PT30S'
# Priority 4 = normal (the default 7 is below normal, and AssettoServer would inherit it).
# ExecutionTimeLimit 0 = run forever (the default stops tasks after 3 days).
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable `
    -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1) `
    -MultipleInstances IgnoreNew -Priority 4
if ($RunAsSystem) {
    $principal = New-ScheduledTaskPrincipal -UserId 'NT AUTHORITY\SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    $who = 'SYSTEM'
} else {
    $who = '{0}\{1}' -f $env:USERDOMAIN, $env:USERNAME
    $principal = New-ScheduledTaskPrincipal -UserId $who -LogonType S4U -RunLevel Limited
}
$description = 'ACGarage: runs AssettoServer.exe from {0} at boot, restarts it on exit and daily at {1}.' -f $ServerDir, $DailyRestartTime
Register-ScheduledTask -TaskPath $TaskPath -TaskName $TaskName -Action $action -Trigger $trigger -Settings $settings `
    -Principal $principal -Description $description -Force | Out-Null
Write-Host ("Registered the task {0}{1} (runs as {2}, whether logged on or not)." -f $TaskPath, $TaskName, $who) -ForegroundColor Green

if (-not $NoStart) {
    Invoke-ServerTaskStop
    Start-ScheduledTask -TaskPath $TaskPath -TaskName $TaskName
    Write-Host 'Started.'
}
Write-Host ''
Write-Host ('Log:        {0}' -f (Join-Path $ServerDir ('acgarage-runner-' + $TaskName + '.log')))
Write-Host ('Stop:       .\Register-ServerTask.ps1 -Stop -TaskName {0}' -f $TaskName)
Write-Host ("Start:      Start-ScheduledTask -TaskPath '{0}' -TaskName '{1}'" -f $TaskPath, $TaskName)
Write-Host ('Remove:     .\Register-ServerTask.ps1 -Unregister -TaskName {0}' -f $TaskName)
if ($DailyRestartTime) { Write-Host ('Restarts every day at {0} (local time).' -f $DailyRestartTime) }
