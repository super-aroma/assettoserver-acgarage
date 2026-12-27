# AcgarageRelay.psm1 - shared, side-effect-free helpers for the ACGarage relay
# Windows scripts (Install-RelayClient.ps1, Test-Relay.ps1, Register-ServerTask.ps1).
# Must stay compatible with Windows PowerShell 5.1 and pure ASCII.
# Part of deploy/relay of the ACGarage fork of AssettoServer (AGPL-3.0-or-later).

Set-StrictMode -Version 2.0

$script:FirewallGroup = 'ACGarage Relay'

function Get-RelayFirewallGroup {
    [CmdletBinding()]
    [OutputType([string])]
    param()
    return $script:FirewallGroup
}

function ConvertTo-PortList {
    <#
    .SYNOPSIS
    Normalizes port arguments: 9600 / '9600,9601' / @('9600','9601') / '9600 9601' -> [int[]].
    Throws on anything that is not a list of unique ports 1-65535.
    #>
    [CmdletBinding()]
    [OutputType([int[]])]
    param(
        [Parameter(Mandatory = $true)]
        [AllowEmptyCollection()]
        [object[]]$InputObject,
        [string]$Name = 'ports'
    )
    $result = New-Object System.Collections.Generic.List[int]
    foreach ($item in $InputObject) {
        if ($null -eq $item) { continue }
        foreach ($token in ([string]$item -split '[,\s;]+')) {
            if ($token -eq '') { continue }
            if ($token -notmatch '^[0-9]{1,5}$') {
                throw ("{0}: '{1}' is not a port number" -f $Name, $token)
            }
            $port = [int]$token
            if ($port -lt 1 -or $port -gt 65535) {
                throw ("{0}: port {1} is out of range 1-65535" -f $Name, $port)
            }
            if ($result.Contains($port)) {
                throw ("{0}: port {1} is listed twice" -f $Name, $port)
            }
            $result.Add($port)
        }
    }
    return ,$result.ToArray()
}

function ConvertFrom-WireGuardConfig {
    <#
    .SYNOPSIS
    Parses wg-quick style text. Returns Interface (hashtable), Peers (array of hashtables)
    and Metadata (the "# acgarage-relay: key=value ..." comment written by setup-relay.sh).
    Keys are case-insensitive, repeated keys (AllowedIPs) are joined with ", ".
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [AllowEmptyString()]
        [string]$Text
    )
    $interface = @{}
    $peers = New-Object System.Collections.ArrayList
    $metadata = @{}
    $current = $null
    foreach ($rawLine in ($Text.TrimStart([char]0xFEFF) -split "`r?`n")) {
        $line = $rawLine.Trim()
        if ($line -match '^#\s*acgarage-relay:\s*(.*)$') {
            foreach ($pair in ($Matches[1] -split '\s+')) {
                if ($pair -match '^([A-Za-z0-9_-]+)=(.*)$') { $metadata[$Matches[1]] = $Matches[2] }
            }
            continue
        }
        $hash = $line.IndexOf('#')
        if ($hash -ge 0) { $line = $line.Substring(0, $hash).Trim() }
        if ($line -eq '') { continue }
        if ($line -match '^\[(.+)\]$') {
            $section = $Matches[1].Trim()
            if ($section -eq 'Interface') {
                $current = $interface
            } elseif ($section -eq 'Peer') {
                $current = @{}
                [void]$peers.Add($current)
            } else {
                throw ("unknown section [{0}]" -f $section)
            }
            continue
        }
        if ($line -notmatch '^([^=]+?)\s*=\s*(.*)$') { throw ("cannot parse line: {0}" -f $line) }
        if ($null -eq $current) { throw ("key outside of a section: {0}" -f $line) }
        $key = $Matches[1].Trim()
        $value = $Matches[2].Trim()
        if ($current.ContainsKey($key)) {
            $current[$key] = $current[$key] + ', ' + $value
        } else {
            $current[$key] = $value
        }
    }
    return [pscustomobject]@{
        Interface = $interface
        Peers     = $peers.ToArray()
        Metadata  = $metadata
    }
}

function Split-AllowedIpList {
    [CmdletBinding()]
    [OutputType([string[]])]
    param([AllowEmptyString()][string]$Value)
    if ([string]::IsNullOrEmpty($Value)) { return ,@() }
    return ,@($Value -split '\s*,\s*' | Where-Object { $_ -ne '' })
}

function Get-RelayMode {
    <#
    .SYNOPSIS
    'full' when the peer routes all IPv4 (0.0.0.0/1 + 128.0.0.0/1, or 0.0.0.0/0), else 'snat'.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param([string[]]$AllowedIPs)
    if ($AllowedIPs -contains '0.0.0.0/0') { return 'full' }
    if (($AllowedIPs -contains '0.0.0.0/1') -and ($AllowedIPs -contains '128.0.0.0/1')) { return 'full' }
    return 'snat'
}

function Get-RelayClientInfo {
    <#
    .SYNOPSIS
    Extracts what the scripts need from a parsed home-peer.conf.
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory = $true)]$Config)
    $peer = $null
    if ($Config.Peers.Count -gt 0) { $peer = $Config.Peers[0] }
    $allowed = @()
    $endpointHost = ''
    $endpointPort = 0
    if ($null -ne $peer) {
        if ($peer.ContainsKey('AllowedIPs')) { $allowed = Split-AllowedIpList $peer['AllowedIPs'] }
        if ($peer.ContainsKey('Endpoint') -and $peer['Endpoint'] -match '^(.+):([0-9]{1,5})$') {
            $endpointHost = $Matches[1].Trim('[', ']')
            $endpointPort = [int]$Matches[2]
        }
    }
    $homeIp = ''
    $vpsIp = ''
    if ($Config.Interface.ContainsKey('Address') -and $Config.Interface['Address'] -match '^([0-9]+\.[0-9]+\.[0-9]+)\.([0-9]+)(/[0-9]+)?') {
        $homeIp = '{0}.{1}' -f $Matches[1], $Matches[2]
        $vpsIp = '{0}.1' -f $Matches[1]
    }
    $meta = $Config.Metadata
    if ($meta.ContainsKey('vps-tunnel-ip')) { $vpsIp = $meta['vps-tunnel-ip'] }
    $mode = Get-RelayMode -AllowedIPs $allowed
    $gamePorts = @()
    $httpPorts = @()
    if ($meta.ContainsKey('game-ports')) { $gamePorts = ConvertTo-PortList -InputObject @($meta['game-ports']) -Name 'game-ports' }
    if ($meta.ContainsKey('http-ports')) { $httpPorts = ConvertTo-PortList -InputObject @($meta['http-ports']) -Name 'http-ports' }
    $lobbyIp = '93.57.10.21'
    $geoIp = '208.95.112.1'
    if ($meta.ContainsKey('lobby-ip')) { $lobbyIp = $meta['lobby-ip'] }
    if ($meta.ContainsKey('geoip-ip')) { $geoIp = $meta['geoip-ip'] }
    $mtu = 0
    if ($Config.Interface.ContainsKey('MTU')) { $mtu = [int]$Config.Interface['MTU'] }
    return [pscustomobject]@{
        Mode         = $mode
        AllowedIPs   = $allowed
        EndpointHost = $endpointHost
        EndpointPort = $endpointPort
        HomeTunnelIp = $homeIp
        VpsTunnelIp  = $vpsIp
        GamePorts    = $gamePorts
        HttpPorts    = $httpPorts
        LobbyIp      = $lobbyIp
        GeoIpIp      = $geoIp
        Mtu          = $mtu
    }
}

function Test-RelayClientConfig {
    <#
    .SYNOPSIS
    Returns a list of problems (empty = usable) for a parsed home-peer.conf.
    #>
    [CmdletBinding()]
    [OutputType([string[]])]
    param([Parameter(Mandatory = $true)]$Config)
    $problems = New-Object System.Collections.Generic.List[string]
    foreach ($k in @('PrivateKey', 'Address')) {
        if (-not $Config.Interface.ContainsKey($k)) { $problems.Add("[Interface] has no $k") }
    }
    if ($Config.Interface.ContainsKey('PrivateKey') -and $Config.Interface['PrivateKey'] -notmatch '^[A-Za-z0-9+/]{42}[AEIMQUYcgkosw048]=$') {
        $problems.Add('[Interface] PrivateKey is not a WireGuard key')
    }
    if ($Config.Peers.Count -ne 1) {
        $problems.Add(('expected exactly one [Peer] section, found {0}' -f $Config.Peers.Count))
    } else {
        $peer = $Config.Peers[0]
        foreach ($k in @('PublicKey', 'Endpoint', 'AllowedIPs')) {
            if (-not $peer.ContainsKey($k)) { $problems.Add("[Peer] has no $k") }
        }
        if ($peer.ContainsKey('Endpoint') -and $peer['Endpoint'] -match '[<>]') {
            $problems.Add('[Peer] Endpoint is still the placeholder; re-run setup-relay.sh with --endpoint <VPS public IP>')
        }
        if ($peer.ContainsKey('AllowedIPs') -and ((Split-AllowedIpList $peer['AllowedIPs']) -contains '0.0.0.0/0')) {
            $problems.Add('[Peer] AllowedIPs contains 0.0.0.0/0, which turns on the WireGuard kill-switch; use 0.0.0.0/1, 128.0.0.0/1')
        }
    }
    # one string per problem; callers wrap the call in @()
    foreach ($p in $problems) { Write-Output $p }
}

function Test-TunnelName {
    [CmdletBinding()]
    [OutputType([bool])]
    param([string]$Name)
    # the rule WireGuard for Windows applies to tunnel (= config file) names
    return ($Name -match '^[A-Za-z0-9_=+.-]{1,32}$')
}

function Get-TunnelServiceName {
    [CmdletBinding()]
    [OutputType([string])]
    param([Parameter(Mandatory = $true)][string]$TunnelName)
    return ('WireGuardTunnel$' + $TunnelName)
}

function Get-RelayExtraPort {
    <#
    .SYNOPSIS
    HTTP ports beyond one per game port that follow another HTTP port and have no /INFO
    (9600 with 8081, 8082 -> 8082). Callers wrap the call in @().
    #>
    [CmdletBinding()]
    [OutputType([int])]
    param(
        [Parameter(Mandatory = $true)][int[]]$GamePorts,
        [Parameter(Mandatory = $true)][int[]]$HttpPorts
    )
    if ($HttpPorts.Count -le $GamePorts.Count) { return }
    $extra = @()
    foreach ($p in ($HttpPorts | Sort-Object)) {
        if ($HttpPorts -contains ($p - 1) -and $extra -notcontains ($p - 1)) { $extra += $p }
    }
    foreach ($p in $extra) { Write-Output $p }
}

function Get-RelayFirewallRuleSpec {
    <#
    .SYNOPSIS
    Inbound allow rules the PC needs: game ports TCP+UDP, HTTP ports TCP.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][int[]]$GamePorts,
        [Parameter(Mandatory = $true)][int[]]$HttpPorts
    )
    foreach ($p in $HttpPorts) {
        if ($GamePorts -contains $p) { throw ("port {0} is both a game port and an HTTP port" -f $p) }
    }
    $specs = New-Object System.Collections.ArrayList
    foreach ($p in $GamePorts) {
        foreach ($proto in @('TCP', 'UDP')) {
            [void]$specs.Add([pscustomobject]@{
                Name        = ('ACGarageRelay-Game-{0}-{1}' -f $proto, $p)
                DisplayName = ('ACGarage Relay - AssettoServer game {0} {1}' -f $proto, $p)
                Protocol    = $proto
                LocalPort   = $p
            })
        }
    }
    foreach ($p in $HttpPorts) {
        [void]$specs.Add([pscustomobject]@{
            Name        = ('ACGarageRelay-Http-TCP-{0}' -f $p)
            DisplayName = ('ACGarage Relay - AssettoServer HTTP TCP {0}' -f $p)
            Protocol    = 'TCP'
            LocalPort   = $p
        })
    }
    return ,$specs.ToArray()
}

function ConvertTo-TimeOfDay {
    <#
    .SYNOPSIS
    '05:10' -> TimeSpan 05:10:00. Throws on anything that is not HH:mm (00:00-23:59).
    #>
    [CmdletBinding()]
    [OutputType([TimeSpan])]
    param([Parameter(Mandatory = $true)][string]$Text)
    if ($Text -notmatch '^([01]?[0-9]|2[0-3]):([0-5][0-9])$') {
        throw ("'{0}' is not a time of day like 05:10" -f $Text)
    }
    return New-Object TimeSpan ([int]$Matches[1]), ([int]$Matches[2]), 0
}

function Get-NextDailyRun {
    <#
    .SYNOPSIS
    The next occurrence of TimeOfDay strictly after Now.
    #>
    [CmdletBinding()]
    [OutputType([datetime])]
    param(
        [Parameter(Mandatory = $true)][datetime]$Now,
        [Parameter(Mandatory = $true)][string]$TimeOfDay
    )
    $t = ConvertTo-TimeOfDay -Text $TimeOfDay
    $candidate = $Now.Date.Add($t)
    if ($candidate -le $Now) { $candidate = $candidate.AddDays(1) }
    return $candidate
}

function Get-ServerTaskConfig {
    <#
    .SYNOPSIS
    Validated settings for one AssettoServer instance run by Register-ServerTask.ps1.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][string]$TaskName,
        [Parameter(Mandatory = $true)][string]$ServerDir,
        [AllowEmptyString()][string]$ServerArgs = '',
        [AllowEmptyString()][string]$DailyRestartTime = '05:10',
        [AllowEmptyString()][string]$WaitForHost = '10.96.0.1',
        [int]$WaitTimeoutSec = 300
    )
    if ($TaskName -notmatch '^[A-Za-z0-9_.-]{1,64}$') {
        throw ("TaskName '{0}' may only contain letters, digits, '_', '.', '-'" -f $TaskName)
    }
    if ($ServerDir -match '"') { throw 'ServerDir must not contain double quotes' }
    if ($ServerArgs -match '[\r\n]') { throw 'ServerArgs must be one line' }
    if ($DailyRestartTime -ne '') { [void](ConvertTo-TimeOfDay -Text $DailyRestartTime) }
    if ($WaitForHost -ne '' -and $WaitForHost -notmatch '^[A-Za-z0-9.:-]+$') {
        throw ("WaitForHost '{0}' is not a host name or IP address" -f $WaitForHost)
    }
    if ($WaitTimeoutSec -lt 0 -or $WaitTimeoutSec -gt 3600) { throw 'WaitTimeoutSec must be 0-3600' }
    return [pscustomobject]@{
        TaskName         = $TaskName
        ServerDir        = $ServerDir.TrimEnd('\')
        ServerArgs       = $ServerArgs
        DailyRestartTime = $DailyRestartTime
        WaitForHost      = $WaitForHost
        WaitTimeoutSec   = $WaitTimeoutSec
    }
}

function Get-RunnerArgumentString {
    <#
    .SYNOPSIS
    The powershell.exe argument string of the scheduled task action.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory = $true)][string]$ScriptPath,
        [Parameter(Mandatory = $true)][string]$TaskConfigPath
    )
    foreach ($p in @($ScriptPath, $TaskConfigPath)) {
        if ($p -match '"') { throw ("path must not contain double quotes: {0}" -f $p) }
    }
    return ('-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File "{0}" -RunLoop -TaskConfig "{1}"' -f $ScriptPath, $TaskConfigPath)
}

function ConvertTo-ConfigWithPortNote {
    <#
    .SYNOPSIS
    Returns the config text with game-ports/http-ports in the "# acgarage-relay:" note set
    to the given ports (adds the note if missing), so Test-Relay.ps1 checks the right ports.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory = $true)][AllowEmptyString()][string]$Text,
        [Parameter(Mandatory = $true)][int[]]$GamePorts,
        [Parameter(Mandatory = $true)][int[]]$HttpPorts
    )
    $newline = "`n"
    if ($Text -match "`r`n") { $newline = "`r`n" }
    $lines = New-Object System.Collections.Generic.List[string]
    $found = $false
    foreach ($line in ($Text.TrimStart([char]0xFEFF) -split "`r?`n")) {
        if (-not $found -and $line -match '^\s*#\s*acgarage-relay:\s*(.*)$') {
            $found = $true
            $pairs = New-Object System.Collections.Generic.List[string]
            foreach ($pair in ($Matches[1] -split '\s+')) {
                if ($pair -eq '' -or $pair -match '^(game-ports|http-ports)=') { continue }
                $pairs.Add($pair)
            }
            $pairs.Insert([Math]::Min(1, $pairs.Count), ('http-ports=' + ($HttpPorts -join ',')))
            $pairs.Insert([Math]::Min(1, $pairs.Count), ('game-ports=' + ($GamePorts -join ',')))
            $line = '# acgarage-relay: ' + ($pairs -join ' ')
        }
        $lines.Add($line)
    }
    if (-not $found) {
        $lines.Insert(0, ('# acgarage-relay: game-ports={0} http-ports={1}' -f ($GamePorts -join ','), ($HttpPorts -join ',')))
    }
    return ($lines -join $newline)
}

function Invoke-NativeCommand {
    <#
    .SYNOPSIS
    Runs an external program and returns ExitCode and Output (stdout+stderr as strings).
    Windows PowerShell 5.1 turns stderr lines into terminating errors when
    $ErrorActionPreference is 'Stop' and stderr is redirected; this avoids that.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [string[]]$ArgumentList = @()
    )
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = @(& $FilePath @ArgumentList 2>&1 | ForEach-Object { [string]$_ })
        $code = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $previous
    }
    return [pscustomobject]@{ ExitCode = $code; Output = $output; Text = ($output -join ' ').Trim() }
}

function Get-MaskedIPv4 {
    <#
    .SYNOPSIS
    203.0.113.45 -> 203.0.x.x, so output can be shared without leaking the home IP.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param([AllowEmptyString()][string]$Address)
    if ($Address -match '^([0-9]+\.[0-9]+)\.[0-9]+\.[0-9]+$') { return ($Matches[1] + '.x.x') }
    if ($Address -match ':') { return '(IPv6 address hidden)' }
    return $Address
}

Export-ModuleMember -Function @(
    'Get-RelayFirewallGroup', 'ConvertTo-PortList', 'ConvertFrom-WireGuardConfig', 'Split-AllowedIpList',
    'Get-RelayMode', 'Get-RelayClientInfo', 'Test-RelayClientConfig', 'Test-TunnelName',
    'Get-TunnelServiceName', 'Get-RelayExtraPort', 'Get-RelayFirewallRuleSpec', 'ConvertTo-TimeOfDay', 'Get-NextDailyRun',
    'Get-ServerTaskConfig', 'Get-RunnerArgumentString', 'ConvertTo-ConfigWithPortNote', 'Invoke-NativeCommand', 'Get-MaskedIPv4'
)
