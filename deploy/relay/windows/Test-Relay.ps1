#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
Checks the ACGarage relay from the home Windows PC.

.DESCRIPTION
- the WireGuard tunnel service is running and has a recent handshake with the VPS
- the VPS answers ping through the tunnel
- lobby (93.57.10.21) and ip-api.com traffic is routed through the tunnel
- AssettoServer is listening on the game ports (TCP+UDP) and HTTP ports (TCP)
- the firewall rules exist and no rule blocks AssettoServer.exe
- /INFO on each HTTP port publishes the VPS IP, not the home IP
- in "full" mode: the public IPv4 address of this PC is the VPS
  (asks https://api.ipify.org, a third-party service; skip with -SkipPublicIpCheck)

Output can be shared: the home IP is masked. Exit code 1 if anything FAILed.

.PARAMETER TunnelName
Default: acgarage.

.PARAMETER ConfigPath
Default: C:\ProgramData\ACGarageRelay\<TunnelName>.conf (where Install-RelayClient.ps1 puts it).

.PARAMETER GamePorts
Default: from the config (written by setup-relay.sh), else 9600.

.PARAMETER HttpPorts
Default: from the config, else 8081.

.EXAMPLE
.\Test-Relay.ps1
#>
[CmdletBinding()]
param(
    [string]$TunnelName = 'acgarage',
    [string]$ConfigPath,
    [string[]]$GamePorts,
    [string[]]$HttpPorts,
    [switch]$SkipPublicIpCheck
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'AcgarageRelay.psm1') -Force
# Windows PowerShell 5.1 may default to TLS 1.0
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

$script:Fails = 0
$script:Warns = 0
function Write-Ok([string]$Text) { Write-Host ('  [ OK ] ' + $Text) -ForegroundColor Green }
function Write-Fail([string]$Text) { $script:Fails++; Write-Host ('  [FAIL] ' + $Text) -ForegroundColor Red }
function Write-Warn([string]$Text) { $script:Warns++; Write-Host ('  [WARN] ' + $Text) -ForegroundColor Yellow }
function Write-Info([string]$Text) { Write-Host ('  [INFO] ' + $Text) }
function Write-Header([string]$Text) { Write-Host ''; Write-Host ('== ' + $Text + ' ==') -ForegroundColor Cyan }

if (-not $ConfigPath) { $ConfigPath = Join-Path (Join-Path $env:ProgramData 'ACGarageRelay') ($TunnelName + '.conf') }
$WgExe = Join-Path $env:ProgramFiles 'WireGuard\wg.exe'
$ServiceName = Get-TunnelServiceName -TunnelName $TunnelName

# ---------------------------------------------------------------- config
Write-Header 'Config'
if (-not (Test-Path -LiteralPath $ConfigPath)) {
    Write-Fail "$ConfigPath not found. Run Install-RelayClient.ps1 first (or pass -ConfigPath)."
    exit 1
}
$info = Get-RelayClientInfo -Config (ConvertFrom-WireGuardConfig -Text (Get-Content -LiteralPath $ConfigPath -Raw))
if ($GamePorts) { $game = ConvertTo-PortList -InputObject $GamePorts -Name 'GamePorts' }
elseif ($info.GamePorts.Count -gt 0) { $game = $info.GamePorts }
else { $game = @(9600) }
if ($HttpPorts) { $http = ConvertTo-PortList -InputObject $HttpPorts -Name 'HttpPorts' }
elseif ($info.HttpPorts.Count -gt 0) { $http = $info.HttpPorts }
else { $http = @(8081) }
Write-Info ("mode={0} VPS={1}:{2} tunnel: this PC {3}, VPS {4}, game ports {5}, HTTP ports {6}" -f `
        $info.Mode, $info.EndpointHost, $info.EndpointPort, $info.HomeTunnelIp, $info.VpsTunnelIp, ($game -join ','), ($http -join ','))

$vpsPublicIp = ''
try {
    $addr = [System.Net.Dns]::GetHostAddresses($info.EndpointHost) |
        Where-Object { $_.AddressFamily -eq [System.Net.Sockets.AddressFamily]::InterNetwork } | Select-Object -First 1
    if ($null -ne $addr) { $vpsPublicIp = $addr.IPAddressToString }
} catch {
    Write-Warn ("cannot resolve the VPS endpoint '{0}': {1}" -f $info.EndpointHost, $_.Exception.Message)
}

# ---------------------------------------------------------------- tunnel
Write-Header 'Tunnel'
$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($null -eq $svc) {
    Write-Fail "service $ServiceName does not exist (run Install-RelayClient.ps1)"
} else {
    if ([string]$svc.Status -eq 'Running') { Write-Ok "service $ServiceName is running" }
    else { Write-Fail ("service {0} is {1} (Start-Service '{0}')" -f $ServiceName, $svc.Status) }
    $startType = (Get-CimInstance -ClassName Win32_Service -Filter ("Name='{0}'" -f ($ServiceName -replace "'", "''"))).StartMode
    if ($startType -eq 'Auto') { Write-Ok 'service starts automatically at boot' }
    else { Write-Warn "service start mode is $startType, expected Auto" }
}

if (Test-Path -LiteralPath $WgExe) {
    $hs = Invoke-NativeCommand -FilePath $WgExe -ArgumentList @('show', $TunnelName, 'latest-handshakes')
    if ($hs.ExitCode -eq 0) {
        foreach ($line in $hs.Output) {
            $parts = ([string]$line).Trim() -split '\s+'
            if ($parts.Count -lt 2) { continue }
            $epoch = [long]$parts[1]
            if ($epoch -eq 0) {
                Write-Fail 'no handshake with the VPS yet (VPS down? UDP port closed in the OCI Security List? wrong Endpoint?)'
            } else {
                $age = [long](([DateTimeOffset]::UtcNow.ToUnixTimeSeconds()) - $epoch)
                if ($age -le 180) { Write-Ok "last handshake ${age}s ago" }
                else { Write-Fail "last handshake ${age}s ago (more than 3 minutes: the tunnel is not working)" }
            }
        }
    } else {
        Write-Warn ("wg.exe show failed: {0}" -f $hs.Text)
    }
} else {
    Write-Warn "$WgExe not found; skipping the handshake check"
}

$tunnelIf = $null
if ($info.HomeTunnelIp) {
    $tunnelIf = Get-NetIPAddress -AddressFamily IPv4 -IPAddress $info.HomeTunnelIp -ErrorAction SilentlyContinue | Select-Object -First 1
}
if ($null -eq $tunnelIf) {
    Write-Fail ("no network adapter has the tunnel address {0}" -f $info.HomeTunnelIp)
} else {
    $mtu = (Get-NetIPInterface -InterfaceIndex $tunnelIf.InterfaceIndex -AddressFamily IPv4).NlMtu
    Write-Ok ("adapter '{0}' has {1} (MTU {2})" -f $tunnelIf.InterfaceAlias, $info.HomeTunnelIp, $mtu)
}

if ($info.VpsTunnelIp) {
    if (Test-Connection -ComputerName $info.VpsTunnelIp -Count 2 -Quiet) { Write-Ok ("ping {0} (VPS through the tunnel)" -f $info.VpsTunnelIp) }
    else { Write-Fail ("ping {0} failed: the tunnel does not carry traffic" -f $info.VpsTunnelIp) }
}

# ---------------------------------------------------------------- routing
Write-Header 'Routing (which traffic uses the VPS)'
$routeChecks = @(
    @{ Ip = $info.LobbyIp; What = 'Kunos lobby'; Must = $true },
    @{ Ip = $info.GeoIpIp; What = 'ip-api.com (the IP that AssettoServer publishes in /INFO)'; Must = $true }
)
if ($info.Mode -eq 'full') { $routeChecks += @{ Ip = '1.1.1.1'; What = 'the rest of the internet (full mode)'; Must = $true } }
foreach ($rc in $routeChecks) {
    try {
        $route = Find-NetRoute -RemoteIPAddress $rc.Ip -ErrorAction Stop | Select-Object -First 1
        if ($null -ne $tunnelIf -and $route.InterfaceIndex -eq $tunnelIf.InterfaceIndex) {
            Write-Ok ("{0} ({1}) goes through the tunnel" -f $rc.What, $rc.Ip)
        } else {
            Write-Fail ("{0} ({1}) goes through '{2}', not the tunnel: the lobby/players would see your home IP" -f $rc.What, $rc.Ip, $route.InterfaceAlias)
        }
    } catch {
        Write-Fail ("no route to {0}: {1}" -f $rc.Ip, $_.Exception.Message)
    }
}

# ---------------------------------------------------------------- server
Write-Header 'AssettoServer'
foreach ($p in $game) {
    $tcp = @(Get-NetTCPConnection -State Listen -LocalPort $p -ErrorAction SilentlyContinue)
    if ($tcp.Count -gt 0) {
        $proc = Get-Process -Id $tcp[0].OwningProcess -ErrorAction SilentlyContinue
        $name = '?'
        if ($null -ne $proc) { $name = $proc.ProcessName }
        Write-Ok ("TCP {0} is listening ({1})" -f $p, $name)
    } else {
        Write-Fail ("nothing listens on TCP {0}: is AssettoServer running with TCP_PORT={0}?" -f $p)
    }
    $udp = @(Get-NetUDPEndpoint -LocalPort $p -ErrorAction SilentlyContinue)
    if ($udp.Count -gt 0) { Write-Ok ("UDP {0} is open" -f $p) }
    else { Write-Fail ("nothing listens on UDP {0}: is UDP_PORT={0}?" -f $p) }
}
$servers = 0
$noInfo = @()
foreach ($p in $http) {
    $tcp = @(Get-NetTCPConnection -State Listen -LocalPort $p -ErrorAction SilentlyContinue)
    if ($tcp.Count -eq 0) {
        $noInfo += @{ Port = $p; Listening = $false; Problem = "nothing listens on TCP {0}: is AssettoServer running with HTTP_PORT={0}?" -f $p }
        continue
    }
    try {
        $r = Invoke-RestMethod -Uri ("http://127.0.0.1:{0}/INFO" -f $p) -TimeoutSec 5 -UseBasicParsing
        Write-Ok ("http://127.0.0.1:{0}/INFO: '{1}', {2}/{3} players, tcp {4}, udp {5}" -f $p, $r.name, $r.clients, $r.maxclients, $r.tport, $r.port)
        $servers++
        if ($r.tport -ne $r.port) { Write-Warn ("TCP_PORT {0} and UDP_PORT {1} differ; the relay forwards both protocols on the same number" -f $r.tport, $r.port) }
        if (-not ($game -contains [int]$r.port)) { Write-Fail ("this server uses game port {0}, which the relay does not forward" -f $r.port) }
        if ([string]::IsNullOrEmpty($r.ip)) {
            Write-Warn '/INFO has an empty "ip": AssettoServer could not reach ip-api.com at startup. Restart it while the tunnel is up.'
        } elseif ($vpsPublicIp -and $r.ip -eq $vpsPublicIp) {
            Write-Ok ("/INFO publishes ip={0} (the VPS)" -f $r.ip)
        } else {
            Write-Fail ("/INFO publishes ip={0}, not the VPS: your home IP may be public. Restart AssettoServer while the tunnel is up." -f (Get-MaskedIPv4 $r.ip))
        }
    } catch {
        $noInfo += @{ Port = $p; Listening = $true; Problem = "GET http://127.0.0.1:{0}/INFO failed: {1}" -f $p, $_.Exception.Message }
    }
}
# One HTTP port per game port has to answer /INFO; only then the others are extra ports
foreach ($n in $noInfo) {
    if ($servers -lt @($game).Count) { Write-Fail $n.Problem }
    elseif ($n.Listening) { Write-Ok ("TCP {0} is listening (extra port)" -f $n.Port) }
    else { Write-Warn ("nothing listens on TCP {0} (extra port)" -f $n.Port) }
}

# ---------------------------------------------------------------- firewall
Write-Header 'Windows Firewall'
$group = Get-RelayFirewallGroup
$existing = @(Get-NetFirewallRule -Group $group -ErrorAction SilentlyContinue)
foreach ($spec in (Get-RelayFirewallRuleSpec -GamePorts $game -HttpPorts $http)) {
    $rule = $existing | Where-Object { $_.Name -eq $spec.Name } | Select-Object -First 1
    if ($null -eq $rule) { Write-Fail ("missing inbound rule for {0} {1} (run Install-RelayClient.ps1 again)" -f $spec.Protocol, $spec.LocalPort) }
    elseif ([string]$rule.Enabled -ne 'True') { Write-Fail ("rule '{0}' is disabled" -f $spec.DisplayName) }
    else { Write-Ok ("inbound {0} {1} allowed" -f $spec.Protocol, $spec.LocalPort) }
}
# A "block" rule for AssettoServer.exe (e.g. from clicking Cancel in the first-run
# firewall prompt) wins over every allow rule.
$blockRules = @(Get-NetFirewallApplicationFilter -ErrorAction SilentlyContinue |
        Where-Object { $_.Program -like '*\AssettoServer.exe' } |
        Get-NetFirewallRule -ErrorAction SilentlyContinue |
        Where-Object { [string]$_.Action -eq 'Block' -and [string]$_.Enabled -eq 'True' -and [string]$_.Direction -eq 'Inbound' })
if ($blockRules.Count -gt 0) {
    foreach ($b in $blockRules) { Write-Fail ("firewall rule '{0}' BLOCKS AssettoServer.exe; delete or disable it in wf.msc" -f $b.DisplayName) }
} else {
    Write-Ok 'no firewall rule blocks AssettoServer.exe'
}

# ---------------------------------------------------------------- public IP
Write-Header 'Public IPv4 of this PC'
if ($SkipPublicIpCheck) {
    Write-Info 'skipped (-SkipPublicIpCheck)'
} elseif ($info.Mode -ne 'full') {
    Write-Info 'snat mode: this PC keeps its home IP for normal traffic (expected); skipped'
} else {
    try {
        # third-party "what is my IP" service, IPv4 only
        $publicIp = (Invoke-RestMethod -Uri 'https://api.ipify.org' -TimeoutSec 10 -UseBasicParsing).ToString().Trim()
        if ($vpsPublicIp -and $publicIp -eq $vpsPublicIp) {
            Write-Ok ("the internet sees this PC as {0} (the VPS)" -f $publicIp)
        } else {
            Write-Fail ("the internet sees this PC as {0}, not the VPS {1}: traffic is not going through the tunnel" -f (Get-MaskedIPv4 $publicIp), $vpsPublicIp)
        }
    } catch {
        Write-Warn ("could not ask api.ipify.org: {0}" -f $_.Exception.Message)
    }
}

Write-Header 'Summary'
Write-Host ("  {0} failed, {1} warnings" -f $script:Fails, $script:Warns)
if ($vpsPublicIp -and $http.Count -gt 0) {
    Write-Host ("  Join link: https://acstuff.ru/s/q:race/online/join?ip={0}&httpPort={1}" -f $vpsPublicIp, $http[0])
}
if ($script:Fails -gt 0) { exit 1 }
exit 0
