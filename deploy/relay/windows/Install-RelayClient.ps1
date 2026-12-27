#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
Installs the ACGarage relay WireGuard tunnel on the home Windows PC.

.DESCRIPTION
- Checks that WireGuard for Windows is installed.
- Copies home-peer.conf (made by setup-relay.sh on the VPS) to
  C:\ProgramData\ACGarageRelay\<TunnelName>.conf, readable only by SYSTEM and Administrators.
- Installs it as a Windows service (wireguard.exe /installtunnelservice): the tunnel
  starts at boot, before anyone logs on, and reconnects by itself (e.g. after the
  router reboots).
- Adds Windows Firewall inbound allow rules for the game ports (TCP+UDP) and the
  HTTP ports (TCP) on all profiles (the WireGuard adapter is usually "Public").

Run it again at any time (e.g. with a new home-peer.conf): it replaces the tunnel
and the firewall rules. To change Endpoint or MTU without a new key, edit
C:\ProgramData\ACGarageRelay\<TunnelName>.conf in an administrator editor and run
this script with -ConfigPath pointing at that file. Remove everything with -Uninstall.

.PARAMETER ConfigPath
The home-peer.conf copied from the VPS.

.PARAMETER TunnelName
Name of the tunnel / network adapter / service (WireGuardTunnel$<name>). Default: acgarage.

.PARAMETER GamePorts
Game ports (TCP_PORT = UDP_PORT of each AssettoServer). Default: the ports written into
home-peer.conf by setup-relay.sh, else 9600. Example: -GamePorts 9600,9601

.PARAMETER HttpPorts
HTTP ports (HTTP_PORT of each AssettoServer). Default: from home-peer.conf, else 8081.

.PARAMETER RemoveSourceConfig
Delete ConfigPath after a successful install (it contains the private key).

.PARAMETER Uninstall
Remove the tunnel service, the firewall rules and the stored config.

.EXAMPLE
powershell -ExecutionPolicy Bypass -File .\Install-RelayClient.ps1 -ConfigPath .\home-peer.conf

.EXAMPLE
.\Install-RelayClient.ps1 -Uninstall
#>
[CmdletBinding(DefaultParameterSetName = 'Install')]
param(
    [Parameter(Mandatory = $true, ParameterSetName = 'Install')]
    [string]$ConfigPath,

    [string]$TunnelName = 'acgarage',

    [Parameter(ParameterSetName = 'Install')]
    [string[]]$GamePorts,

    [Parameter(ParameterSetName = 'Install')]
    [string[]]$HttpPorts,

    [Parameter(ParameterSetName = 'Install')]
    [switch]$RemoveSourceConfig,

    [Parameter(Mandatory = $true, ParameterSetName = 'Uninstall')]
    [switch]$Uninstall
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'AcgarageRelay.psm1') -Force

$WireGuardExe = Join-Path $env:ProgramFiles 'WireGuard\wireguard.exe'
$DataDir = Join-Path $env:ProgramData 'ACGarageRelay'
$FirewallGroup = Get-RelayFirewallGroup

function Write-Step([string]$Text) { Write-Host ('==> ' + $Text) -ForegroundColor Cyan }
function Write-Note([string]$Text) { Write-Host ('    ' + $Text) }
function Write-Problem([string]$Text) { Write-Host ('!!  ' + $Text) -ForegroundColor Yellow }

function Invoke-WireGuard([string[]]$Arguments) {
    # wireguard.exe is a GUI program: Start-Process -Wait is needed to wait for it
    $p = Start-Process -FilePath $WireGuardExe -ArgumentList $Arguments -Wait -PassThru
    return $p.ExitCode
}

function Wait-ServiceState([string]$Name, [string]$State, [int]$Seconds) {
    # State: 'Running' or 'Gone'
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $deadline) {
        $svc = Get-Service -Name $Name -ErrorAction SilentlyContinue
        if ($State -eq 'Gone' -and $null -eq $svc) { return $true }
        if ($State -ne 'Gone' -and $null -ne $svc -and [string]$svc.Status -eq $State) { return $true }
        Start-Sleep -Milliseconds 500
    }
    return $false
}

function Uninstall-Tunnel([string]$Name) {
    $svcName = Get-TunnelServiceName -TunnelName $Name
    if ($null -ne (Get-Service -Name $svcName -ErrorAction SilentlyContinue)) {
        Write-Step "Removing the existing tunnel service $svcName"
        $code = Invoke-WireGuard @('/uninstalltunnelservice', $Name)
        if ($code -ne 0) { Write-Problem "wireguard.exe /uninstalltunnelservice exited with $code" }
        if (-not (Wait-ServiceState -Name $svcName -State 'Gone' -Seconds 20)) {
            throw "the service $svcName did not go away; check services.msc"
        }
    }
}

function Grant-AdminOnlyAccess([string]$Path) {
    # SYSTEM (S-1-5-18) and Administrators (S-1-5-32-544) only, inherited by the files inside
    $r = Invoke-NativeCommand -FilePath 'icacls.exe' -ArgumentList @($Path, '/grant:r', '*S-1-5-18:(OI)(CI)F', '*S-1-5-32-544:(OI)(CI)F')
    if ($r.ExitCode -ne 0) { throw ("icacls /grant failed: {0}" -f $r.Text) }
    $r = Invoke-NativeCommand -FilePath 'icacls.exe' -ArgumentList @($Path, '/inheritance:r')
    if ($r.ExitCode -ne 0) { throw ("icacls /inheritance:r failed: {0}" -f $r.Text) }
    $r = Invoke-NativeCommand -FilePath 'icacls.exe' -ArgumentList @($Path, '/setowner', '*S-1-5-32-544')
    if ($r.ExitCode -ne 0) { throw ("icacls /setowner failed: {0}" -f $r.Text) }
}

if (-not (Test-TunnelName -Name $TunnelName)) {
    throw "TunnelName '$TunnelName' is invalid: use 1-32 letters, digits or _ = + . -"
}
$ServiceName = Get-TunnelServiceName -TunnelName $TunnelName
$StoredConfig = Join-Path $DataDir ($TunnelName + '.conf')

# ------------------------------------------------------------------ uninstall
if ($Uninstall) {
    if (Test-Path -LiteralPath $WireGuardExe) {
        Uninstall-Tunnel -Name $TunnelName
    } elseif ($null -ne (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue)) {
        Write-Problem "WireGuard is not installed but $ServiceName exists; remove it with: sc.exe delete `"$ServiceName`""
    }
    Write-Step "Removing firewall rules (group '$FirewallGroup')"
    Get-NetFirewallRule -Group $FirewallGroup -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    if (Test-Path -LiteralPath $StoredConfig) {
        Remove-Item -LiteralPath $StoredConfig -Force
        Write-Note "deleted $StoredConfig"
    }
    Write-Host ''
    Write-Host 'Done. The PC uses its normal internet connection again.'
    Write-Host 'WireGuard itself can be removed in Settings > Apps if you no longer need it.'
    Write-Host 'If you registered server tasks: .\Register-ServerTask.ps1 -Unregister -TaskName <name>'
    return
}

# -------------------------------------------------------------------- install
if (-not (Test-Path -LiteralPath $WireGuardExe)) {
    Write-Problem 'WireGuard for Windows is not installed.'
    Write-Host '    Download and install it from https://www.wireguard.com/install/'
    Write-Host '    (direct link: https://download.wireguard.com/windows-client/wireguard-installer.exe)'
    Write-Host '    then run this script again.'
    exit 1
}

$ConfigPath = (Resolve-Path -LiteralPath $ConfigPath).ProviderPath
Write-Step "Checking $ConfigPath"
$configBytes = [System.IO.File]::ReadAllBytes($ConfigPath)
$config = ConvertFrom-WireGuardConfig -Text ([System.Text.Encoding]::UTF8.GetString($configBytes).TrimStart([char]0xFEFF))
$problems = @(Test-RelayClientConfig -Config $config)
if ($problems.Count -gt 0) {
    foreach ($p in $problems) { Write-Problem $p }
    exit 1
}
$info = Get-RelayClientInfo -Config $config

if ($PSBoundParameters.ContainsKey('GamePorts')) {
    $game = ConvertTo-PortList -InputObject $GamePorts -Name 'GamePorts'
} elseif ($info.GamePorts.Count -gt 0) {
    $game = $info.GamePorts
} else {
    $game = @(9600)
}
if ($PSBoundParameters.ContainsKey('HttpPorts')) {
    $http = ConvertTo-PortList -InputObject $HttpPorts -Name 'HttpPorts'
} elseif ($info.HttpPorts.Count -gt 0) {
    $http = $info.HttpPorts
} else {
    $http = @(8081)
}
if ($info.GamePorts.Count -gt 0 -and (($game -join ',') -ne ($info.GamePorts -join ','))) {
    Write-Problem ("the config was made for game ports {0}; using {1}. Make sure the VPS forwards them (setup-relay.sh --game-ports)." -f ($info.GamePorts -join ','), ($game -join ','))
}
if ($info.HttpPorts.Count -gt 0 -and (($http -join ',') -ne ($info.HttpPorts -join ','))) {
    Write-Problem ("the config was made for HTTP ports {0}; using {1}. Make sure the VPS forwards them (setup-relay.sh --http-ports)." -f ($info.HttpPorts -join ','), ($http -join ','))
}
$ruleSpecs = Get-RelayFirewallRuleSpec -GamePorts $game -HttpPorts $http
Write-Note ("mode: {0}, VPS: {1}:{2}, tunnel IP of this PC: {3}" -f $info.Mode, $info.EndpointHost, $info.EndpointPort, $info.HomeTunnelIp)

Write-Step "Storing the config in $DataDir (SYSTEM and Administrators only)"
if (-not (Test-Path -LiteralPath $DataDir)) { New-Item -ItemType Directory -Path $DataDir | Out-Null }
Grant-AdminOnlyAccess -Path $DataDir
Uninstall-Tunnel -Name $TunnelName
# Re-installing from the stored copy (e.g. after editing Endpoint or MTU in it) is allowed.
$reinstallFromStored = ($ConfigPath -eq [System.IO.Path]::GetFullPath($StoredConfig))
# Written from memory (the old tunnel service is gone by now, whatever it did to its file),
# with the port note updated so Test-Relay.ps1 checks the ports used here.
$storedText = ConvertTo-ConfigWithPortNote -Text ([System.Text.Encoding]::UTF8.GetString($configBytes)) -GamePorts $game -HttpPorts $http
[System.IO.File]::WriteAllText($StoredConfig, $storedText, (New-Object System.Text.UTF8Encoding($false)))
$r = Invoke-NativeCommand -FilePath 'icacls.exe' -ArgumentList @($StoredConfig, '/reset')
if ($r.ExitCode -ne 0) { throw ("icacls /reset failed: {0}" -f $r.Text) }

Write-Step "Installing the tunnel service $ServiceName"
$code = Invoke-WireGuard @('/installtunnelservice', ('"{0}"' -f $StoredConfig))
if ($code -ne 0) { throw "wireguard.exe /installtunnelservice exited with $code" }
if (-not (Wait-ServiceState -Name $ServiceName -State 'Running' -Seconds 30)) {
    throw "the service $ServiceName is not running; check Event Viewer > Windows Logs > Application (source WireGuard)"
}
Set-Service -Name $ServiceName -StartupType Automatic
# restart the service if it ever crashes (5 s, 10 s, then every 60 s)
$r = Invoke-NativeCommand -FilePath 'sc.exe' -ArgumentList @('failure', $ServiceName, 'reset=', '86400', 'actions=', 'restart/5000/restart/10000/restart/60000')
if ($r.ExitCode -ne 0) { Write-Problem ("could not set the service recovery options: {0}" -f $r.Text) }
Write-Note 'the tunnel starts automatically at boot and reconnects by itself'

Write-Step "Windows Firewall: allowing inbound game/HTTP ports (group '$FirewallGroup', all profiles)"
Get-NetFirewallRule -Group $FirewallGroup -ErrorAction SilentlyContinue | Remove-NetFirewallRule
foreach ($spec in $ruleSpecs) {
    New-NetFirewallRule -Name $spec.Name -DisplayName $spec.DisplayName -Group $FirewallGroup `
        -Direction Inbound -Action Allow -Protocol $spec.Protocol -LocalPort $spec.LocalPort `
        -Profile Any -Enabled True | Out-Null
    Write-Note ('{0} {1}' -f $spec.Protocol, $spec.LocalPort)
}

if ($RemoveSourceConfig -and -not $reinstallFromStored) {
    Remove-Item -LiteralPath $ConfigPath -Force
    Write-Note "deleted $ConfigPath"
}

Write-Host ''
Write-Host 'Done.' -ForegroundColor Green
if ($info.Mode -eq 'full') {
    Write-Host 'Mode "full": ALL IPv4 internet traffic of this PC now goes through the VPS.'
    Write-Host 'If the VPS is down, this PC has no IPv4 internet (LAN and IPv6 keep working).'
} else {
    Write-Host 'Mode "snat": only lobby/GeoIP traffic of this PC goes through the VPS; players appear as the VPS tunnel IP.'
}
Write-Host ''
Write-Host 'Next:'
$extra = @(Get-RelayExtraPort -GamePorts $game -HttpPorts $http)
$serverHttp = @($http | Where-Object { $extra -notcontains $_ })
Write-Host ('  1. server_cfg.ini: REGISTER_TO_LOBBY=1, TCP_PORT=UDP_PORT={0}, HTTP_PORT={1} (per server)' -f ($game -join '/'), ($serverHttp -join '/'))
Write-Host '  2. (re)start AssettoServer AFTER the tunnel is up, e.g. with .\Register-ServerTask.ps1'
Write-Host '  3. check everything: .\Test-Relay.ps1'
if (-not $RemoveSourceConfig -and -not $reinstallFromStored) {
    Write-Host ''
    Write-Problem ("{0} contains the private key. Delete it (and every other copy) now:" -f $ConfigPath)
    Write-Host ("    Remove-Item '{0}'" -f $ConfigPath)
}
Write-Host ''
Write-Host 'To uninstall:'
Write-Host ('  .\Install-RelayClient.ps1 -Uninstall -TunnelName {0}' -f $TunnelName)
Write-Host ('  (or by hand: & "{0}" /uninstalltunnelservice {1})' -f $WireGuardExe, $TunnelName)
