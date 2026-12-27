# Pester 5+ tests for windows/AcgarageRelay.psm1 (pure functions only; they run on Linux too).
BeforeAll {
    $script:RelayDir = (Resolve-Path (Join-Path $PSScriptRoot '../..')).ProviderPath
    Import-Module (Join-Path $script:RelayDir 'windows/AcgarageRelay.psm1') -Force

    # Real configs from setup-relay.sh --dry-run, so both sides are tested together.
    $script:Generated = @{}
    $bash = Get-Command bash -ErrorAction SilentlyContinue
    if ($null -ne $bash) {
        $tmp = Join-Path ([System.IO.Path]::GetTempPath()) ('acgrelay-pester-' + [guid]::NewGuid())
        foreach ($mode in @('full', 'snat')) {
            $root = Join-Path $tmp $mode
            # --client-dir: under sudo (CI) the script would put the file into $SUDO_USER's home instead
            $null = & bash (Join-Path $script:RelayDir 'vps/setup-relay.sh') --dry-run --root $root --mode $mode `
                --game-ports 9600,9601 --http-ports 8081,8082 --endpoint 198.51.100.10 --client-dir /root/acgarage-relay 2>&1
            $script:Generated[$mode] = Get-Content -Raw (Join-Path $root 'root/acgarage-relay/home-peer.conf')
        }
        Remove-Item -Recurse -Force $tmp
    }

    $script:Sample = @'
# comment
# acgarage-relay: mode=full game-ports=9600 http-ports=8081 vps-tunnel-ip=10.96.0.1 lobby-ip=93.57.10.21 geoip-ip=208.95.112.1
[Interface]
PrivateKey = TESTONLYTESTONLYTESTONLYTESTONLYTESTONLYTEA=
Address = 10.96.0.2/24
MTU = 1380

[Peer]
PublicKey = TESTPEERTESTPEERTESTPEERTESTPEERTESTPEERTEA=
Endpoint = 198.51.100.10:51820
AllowedIPs = 0.0.0.0/1, 128.0.0.0/1
PersistentKeepalive = 25 # trailing comment
'@
}

Describe 'ConvertTo-PortList' {
    It 'accepts <In>' -ForEach @(
        @{ In = @('9600'); Out = @(9600) }
        @{ In = @('9600,9601'); Out = @(9600, 9601) }
        @{ In = @('9600, 9601'); Out = @(9600, 9601) }
        @{ In = @('9600', '9601'); Out = @(9600, 9601) }
        @{ In = @(9600, 9601); Out = @(9600, 9601) }
        @{ In = @('9600 9601'); Out = @(9600, 9601) }
    ) {
        $r = ConvertTo-PortList -InputObject $In
        ($r -join ',') | Should -Be ($Out -join ',')
    }
    It 'returns an array even for one port' {
        $r = ConvertTo-PortList -InputObject @('8081')
        $r.GetType().Name | Should -Be 'Int32[]'
        $r.Count | Should -Be 1
    }
    It 'rejects <In>' -ForEach @(
        @{ In = 'abc' }, @{ In = '0' }, @{ In = '70000' }, @{ In = '9600,9600' }, @{ In = '96.00' }, @{ In = '-1' }
    ) {
        { ConvertTo-PortList -InputObject @($In) } | Should -Throw
    }
}

Describe 'ConvertFrom-WireGuardConfig' {
    It 'parses sections, keys, metadata and strips comments' {
        $c = ConvertFrom-WireGuardConfig -Text $script:Sample
        $c.Interface['Address'] | Should -Be '10.96.0.2/24'
        $c.Interface['mtu'] | Should -Be '1380'   # keys are case-insensitive
        $c.Peers.Count | Should -Be 1
        $c.Peers[0]['PersistentKeepalive'] | Should -Be '25'
        $c.Peers[0]['AllowedIPs'] | Should -Be '0.0.0.0/1, 128.0.0.0/1'
        $c.Metadata['game-ports'] | Should -Be '9600'
        $c.Metadata['vps-tunnel-ip'] | Should -Be '10.96.0.1'
    }
    It 'handles CRLF line endings' {
        $c = ConvertFrom-WireGuardConfig -Text ($script:Sample -replace "`r?`n", "`r`n")
        $c.Peers[0]['Endpoint'] | Should -Be '198.51.100.10:51820'
    }
    It 'ignores a UTF-8 BOM (Notepad)' {
        $c = ConvertFrom-WireGuardConfig -Text ([string][char]0xFEFF + "[Interface]`nAddress = 10.96.0.2/24")
        $c.Interface['Address'] | Should -Be '10.96.0.2/24'
    }
    It 'joins repeated AllowedIPs lines' {
        $c = ConvertFrom-WireGuardConfig -Text "[Interface]`nAddress = 10.0.0.2/24`n[Peer]`nAllowedIPs = 10.0.0.0/24`nAllowedIPs = 93.57.10.21/32"
        $c.Peers[0]['AllowedIPs'] | Should -Be '10.0.0.0/24, 93.57.10.21/32'
    }
    It 'rejects garbage' {
        { ConvertFrom-WireGuardConfig -Text "[Foo]`nx = 1" } | Should -Throw
        { ConvertFrom-WireGuardConfig -Text 'Address = 1.2.3.4' } | Should -Throw
    }
}

Describe 'Get-RelayClientInfo' {
    It 'reads the sample' {
        $i = Get-RelayClientInfo -Config (ConvertFrom-WireGuardConfig -Text $script:Sample)
        $i.Mode | Should -Be 'full'
        $i.EndpointHost | Should -Be '198.51.100.10'
        $i.EndpointPort | Should -Be 51820
        $i.HomeTunnelIp | Should -Be '10.96.0.2'
        $i.VpsTunnelIp | Should -Be '10.96.0.1'
        ($i.GamePorts -join ',') | Should -Be '9600'
        ($i.HttpPorts -join ',') | Should -Be '8081'
        $i.Mtu | Should -Be 1380
    }
    It 'derives the VPS tunnel IP from Address without metadata' {
        $i = Get-RelayClientInfo -Config (ConvertFrom-WireGuardConfig -Text "[Interface]`nAddress = 10.77.5.2/24`n[Peer]`nEndpoint = relay.example.net:51999`nAllowedIPs = 10.77.5.0/24")
        $i.VpsTunnelIp | Should -Be '10.77.5.1'
        $i.EndpointHost | Should -Be 'relay.example.net'
        $i.Mode | Should -Be 'snat'
        $i.GamePorts.Count | Should -Be 0
    }
    It 'detects <Mode> mode from AllowedIPs <Allowed>' -ForEach @(
        @{ Allowed = @('0.0.0.0/1', '128.0.0.0/1'); Mode = 'full' }
        @{ Allowed = @('0.0.0.0/0'); Mode = 'full' }
        @{ Allowed = @('10.96.0.0/24', '93.57.10.21/32'); Mode = 'snat' }
        @{ Allowed = @('0.0.0.0/1'); Mode = 'snat' }
    ) {
        Get-RelayMode -AllowedIPs $Allowed | Should -Be $Mode
    }
}

Describe 'configs generated by setup-relay.sh' {
    It '<Mode> config is valid and recognized' -ForEach @(
        @{ Mode = 'full'; Allowed = '0.0.0.0/1,128.0.0.0/1' }
        @{ Mode = 'snat'; Allowed = '10.96.0.0/24,93.57.10.21/32,208.95.112.1/32' }
    ) {
        if (-not $script:Generated.ContainsKey($Mode)) { Set-ItResult -Skipped -Because 'bash not available'; return }
        $c = ConvertFrom-WireGuardConfig -Text $script:Generated[$Mode]
        @(Test-RelayClientConfig -Config $c).Count | Should -Be 0
        $i = Get-RelayClientInfo -Config $c
        $i.Mode | Should -Be $Mode
        ($i.AllowedIPs -join ',') | Should -Be $Allowed
        ($i.GamePorts -join ',') | Should -Be '9600,9601'
        ($i.HttpPorts -join ',') | Should -Be '8081,8082'
        $i.EndpointHost | Should -Be '198.51.100.10'
        $i.Mtu | Should -Be 1380
        $c.Peers[0]['PersistentKeepalive'] | Should -Be '25'
    }
}

Describe 'Test-RelayClientConfig' {
    It 'accepts the sample' {
        @(Test-RelayClientConfig -Config (ConvertFrom-WireGuardConfig -Text $script:Sample)).Count | Should -Be 0
    }
    It 'flags the endpoint placeholder' {
        $t = $script:Sample -replace 'Endpoint = .*', 'Endpoint = <VPS_PUBLIC_IP>:51820'
        @(Test-RelayClientConfig -Config (ConvertFrom-WireGuardConfig -Text $t)) -join ' ' | Should -Match 'placeholder'
    }
    It 'flags 0.0.0.0/0 (kill-switch)' {
        $t = $script:Sample -replace 'AllowedIPs = .*', 'AllowedIPs = 0.0.0.0/0'
        @(Test-RelayClientConfig -Config (ConvertFrom-WireGuardConfig -Text $t)) -join ' ' | Should -Match 'kill-switch'
    }
    It 'flags a missing or broken private key' {
        $t = $script:Sample -replace 'PrivateKey = .*', 'PrivateKey = nope'
        @(Test-RelayClientConfig -Config (ConvertFrom-WireGuardConfig -Text $t)) -join ' ' | Should -Match 'PrivateKey'
        $t = $script:Sample -replace 'PrivateKey = .*', ''
        @(Test-RelayClientConfig -Config (ConvertFrom-WireGuardConfig -Text $t)) -join ' ' | Should -Match 'no PrivateKey'
    }
    It 'flags a missing peer' {
        @(Test-RelayClientConfig -Config (ConvertFrom-WireGuardConfig -Text "[Interface]`nAddress = 10.96.0.2/24")) -join ' ' | Should -Match 'exactly one \[Peer\]'
    }
}

Describe 'Get-RelayFirewallRuleSpec' {
    It 'builds TCP+UDP rules for game ports and TCP rules for HTTP ports' {
        $s = Get-RelayFirewallRuleSpec -GamePorts @(9600, 9601) -HttpPorts @(8081, 8082)
        $s.Count | Should -Be 6
        ($s | ForEach-Object { '{0}/{1}' -f $_.Protocol, $_.LocalPort }) -join ' ' |
            Should -Be 'TCP/9600 UDP/9600 TCP/9601 UDP/9601 TCP/8081 TCP/8082'
        @($s.Name | Select-Object -Unique).Count | Should -Be 6
        $s[0].Name | Should -Be 'ACGarageRelay-Game-TCP-9600'
    }
    It 'single server defaults' {
        $s = Get-RelayFirewallRuleSpec -GamePorts @(9600) -HttpPorts @(8081)
        $s.Count | Should -Be 3
    }
    It 'rejects a port used as game and HTTP port' {
        { Get-RelayFirewallRuleSpec -GamePorts @(9600) -HttpPorts @(9600) } | Should -Throw
    }
    It 'uses one firewall group' {
        Get-RelayFirewallGroup | Should -Be 'ACGarage Relay'
    }
}

Describe 'Get-RelayExtraPort' {
    It 'is the port after an HTTP port when there are more HTTP ports than game ports' {
        @(Get-RelayExtraPort -GamePorts @(9600) -HttpPorts @(8081, 8082)) | Should -Be @(8082)
        @(Get-RelayExtraPort -GamePorts @(9600, 9601) -HttpPorts @(8081, 8082, 8083, 8084)) | Should -Be @(8082, 8084)
        @(Get-RelayExtraPort -GamePorts @(9600, 9601) -HttpPorts @(8091, 8081, 8092, 8082)) | Should -Be @(8082, 8092)
    }
    It 'is none for one HTTP port per server, or a port that does not follow another' {
        @(Get-RelayExtraPort -GamePorts @(9600) -HttpPorts @(8081)).Count | Should -Be 0
        @(Get-RelayExtraPort -GamePorts @(9600, 9601) -HttpPorts @(8081, 8082)).Count | Should -Be 0
        @(Get-RelayExtraPort -GamePorts @(9600) -HttpPorts @(8081, 8090)).Count | Should -Be 0
    }
}

Describe 'tunnel names' {
    It 'accepts <Name>' -ForEach @(@{ Name = 'acgarage' }, @{ Name = 'ac-relay_2' }, @{ Name = 'a.b+c=d' }) {
        Test-TunnelName -Name $Name | Should -BeTrue
    }
    It 'rejects <Name>' -ForEach @(@{ Name = '' }, @{ Name = 'has space' }, @{ Name = ('x' * 33) }, @{ Name = 'a/b' }, @{ Name = 'a$b' }) {
        Test-TunnelName -Name $Name | Should -BeFalse
    }
    It 'builds the WireGuard service name' {
        Get-TunnelServiceName -TunnelName 'acgarage' | Should -Be 'WireGuardTunnel$acgarage'
    }
}

Describe 'daily restart time' {
    It 'parses <Text>' -ForEach @(
        @{ Text = '05:10'; H = 5; M = 10 }, @{ Text = '5:10'; H = 5; M = 10 }, @{ Text = '23:59'; H = 23; M = 59 }, @{ Text = '00:00'; H = 0; M = 0 }
    ) {
        $t = ConvertTo-TimeOfDay -Text $Text
        $t.Hours | Should -Be $H
        $t.Minutes | Should -Be $M
    }
    It 'rejects <Text>' -ForEach @(@{ Text = '24:00' }, @{ Text = '05:60' }, @{ Text = '0510' }, @{ Text = 'abc' }, @{ Text = '' }) {
        { ConvertTo-TimeOfDay -Text $Text } | Should -Throw
    }
    It 'next run from <Now> is <Expected>' -ForEach @(
        @{ Now = '2026-03-01 04:00:00'; Expected = '2026-03-01 05:10:00' }
        @{ Now = '2026-03-01 05:10:00'; Expected = '2026-03-02 05:10:00' }
        @{ Now = '2026-03-01 05:09:59'; Expected = '2026-03-01 05:10:00' }
        @{ Now = '2026-03-01 23:00:00'; Expected = '2026-03-02 05:10:00' }
        @{ Now = '2026-12-31 06:00:00'; Expected = '2027-01-01 05:10:00' }
    ) {
        $culture = [Globalization.CultureInfo]::InvariantCulture
        $n = [datetime]::ParseExact($Now, 'yyyy-MM-dd HH:mm:ss', $culture)
        $e = [datetime]::ParseExact($Expected, 'yyyy-MM-dd HH:mm:ss', $culture)
        Get-NextDailyRun -Now $n -TimeOfDay '05:10' | Should -Be $e
    }
}

Describe 'scheduled task helpers' {
    It 'builds a valid task config' {
        $c = Get-ServerTaskConfig -TaskName 'chill' -ServerDir 'D:\AC Server\' -ServerArgs '--preset chill'
        $c.ServerDir | Should -Be 'D:\AC Server'
        $c.DailyRestartTime | Should -Be '05:10'
        $c.WaitForHost | Should -Be '10.96.0.1'
        $c.WaitTimeoutSec | Should -Be 300
        $c.ServerArgs | Should -Be '--preset chill'
    }
    It 'allows disabling the daily restart and the wait' {
        $c = Get-ServerTaskConfig -TaskName 'x' -ServerDir 'C:\s' -DailyRestartTime '' -WaitForHost ''
        $c.DailyRestartTime | Should -Be ''
        $c.WaitForHost | Should -Be ''
    }
    It 'rejects <Why>' -ForEach @(
        @{ Why = 'bad task name'; Params = @{ TaskName = 'a b'; ServerDir = 'C:\s' } }
        @{ Why = 'quote in dir'; Params = @{ TaskName = 'a'; ServerDir = 'C:\"s' } }
        @{ Why = 'bad time'; Params = @{ TaskName = 'a'; ServerDir = 'C:\s'; DailyRestartTime = '25:00' } }
        @{ Why = 'bad host'; Params = @{ TaskName = 'a'; ServerDir = 'C:\s'; WaitForHost = 'a b' } }
        @{ Why = 'multi-line args'; Params = @{ TaskName = 'a'; ServerDir = 'C:\s'; ServerArgs = "a`nb" } }
    ) {
        { Get-ServerTaskConfig @Params } | Should -Throw
    }
    It 'quotes paths in the task action arguments' {
        $s = Get-RunnerArgumentString -ScriptPath 'C:\ProgramData\ACGarageRelay\bin\Register-ServerTask.ps1' -TaskConfigPath 'C:\ProgramData\ACGarageRelay\bin\task-x y.json'
        $s | Should -BeLike '*-ExecutionPolicy Bypass*'
        $s | Should -BeLike '*-File "C:\ProgramData\ACGarageRelay\bin\Register-ServerTask.ps1" -RunLoop -TaskConfig "C:\ProgramData\ACGarageRelay\bin\task-x y.json"'
        { Get-RunnerArgumentString -ScriptPath 'C:\a"b.ps1' -TaskConfigPath 'c' } | Should -Throw
    }
}

Describe 'ConvertTo-ConfigWithPortNote' {
    It 'replaces the ports in the note and keeps everything else' {
        $t = ConvertTo-ConfigWithPortNote -Text $script:Sample -GamePorts @(9600, 9601) -HttpPorts @(8081, 8082)
        $c = ConvertFrom-WireGuardConfig -Text $t
        $c.Metadata['game-ports'] | Should -Be '9600,9601'
        $c.Metadata['http-ports'] | Should -Be '8081,8082'
        $c.Metadata['mode'] | Should -Be 'full'
        $c.Metadata['vps-tunnel-ip'] | Should -Be '10.96.0.1'
        $c.Interface['PrivateKey'] | Should -Be 'TESTONLYTESTONLYTESTONLYTESTONLYTESTONLYTEA='
        $c.Peers[0]['AllowedIPs'] | Should -Be '0.0.0.0/1, 128.0.0.0/1'
        ($t -split "`n").Count | Should -Be (($script:Sample -split "`r?`n").Count)
    }
    It 'adds a note when there is none' {
        $t = ConvertTo-ConfigWithPortNote -Text "[Interface]`nAddress = 10.96.0.2/24" -GamePorts @(9700) -HttpPorts @(8090)
        (ConvertFrom-WireGuardConfig -Text $t).Metadata['game-ports'] | Should -Be '9700'
    }
    It 'keeps CRLF line endings' {
        $t = ConvertTo-ConfigWithPortNote -Text ($script:Sample -replace "`r?`n", "`r`n") -GamePorts @(9600) -HttpPorts @(8081)
        $t | Should -Match "`r`n"
        $t | Should -Not -Match "[^`r]`n"
    }
}

Describe 'Invoke-NativeCommand' {
    It 'returns exit code and output, stderr included, without throwing under Stop' {
        $ErrorActionPreference = 'Stop'
        $sh = Get-Command sh -ErrorAction SilentlyContinue
        if ($null -eq $sh) { Set-ItResult -Skipped -Because 'no sh'; return }
        $r = Invoke-NativeCommand -FilePath $sh.Source -ArgumentList @('-c', 'echo out; echo err 1>&2; exit 3')
        $r.ExitCode | Should -Be 3
        # stdout and stderr are separate pipes: their order in the merged output is not fixed
        ($r.Output | Sort-Object) -join ',' | Should -Be 'err,out'
    }
}

Describe 'Get-MaskedIPv4' {
    It 'masks <In>' -ForEach @(
        @{ In = '203.0.113.45'; Out = '203.0.x.x' }
        @{ In = '2001:db8::1'; Out = '(IPv6 address hidden)' }
        @{ In = ''; Out = '' }
    ) {
        Get-MaskedIPv4 -Address $In | Should -Be $Out
    }
}
