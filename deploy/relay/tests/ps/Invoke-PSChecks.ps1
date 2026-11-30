<#
Static checks + unit tests for deploy/relay/windows, runnable with pwsh on Linux:
  1. every .ps1/.psm1 parses with the PowerShell parser
  2. every .ps1/.psm1 is pure ASCII (Windows PowerShell 5.1 reads BOM-less files as ANSI)
  3. PSScriptAnalyzer: PSUseCompatibleSyntax (5.1), PSUseCompatibleCommands and
     PSUseCompatibleTypes against the Windows 10 / PowerShell 5.1 profile, plus the
     default rules (minus PSAvoidUsingWriteHost: these are interactive scripts)
  4. Pester unit tests of AcgarageRelay.psm1
Steps 3 and 4 are skipped (with a message) when the module is not installed.
Exit code = number of failed steps.
#>
param(
    [string]$WindowsDir = (Join-Path $PSScriptRoot '../../windows'),
    [switch]$InstallModules
)
$ErrorActionPreference = 'Stop'
$WindowsDir = (Resolve-Path $WindowsDir).ProviderPath
$files = @(Get-ChildItem -Path $WindowsDir -Include '*.ps1', '*.psm1' -Recurse) +
         @(Get-ChildItem -Path $PSScriptRoot -Include '*.ps1' -Recurse)
$failed = 0
$skipped = New-Object System.Collections.Generic.List[string]

function Show-Result([string]$Step, [bool]$Ok, [string]$Detail) {
    if ($Ok) { Write-Host ("  ok   - {0} {1}" -f $Step, $Detail) }
    else { Write-Host ("  FAIL - {0} {1}" -f $Step, $Detail); $script:failed++ }
}

Write-Host "# 1. PowerShell parser ($($PSVersionTable.PSVersion))"
foreach ($f in $files) {
    $tokens = $null
    $errors = $null
    [void][System.Management.Automation.Language.Parser]::ParseFile($f.FullName, [ref]$tokens, [ref]$errors)
    if ($errors.Count -gt 0) {
        foreach ($e in $errors) { Write-Host ("    {0}:{1}: {2}" -f $f.Name, $e.Extent.StartLineNumber, $e.Message) }
    }
    Show-Result 'parse' ($errors.Count -eq 0) $f.Name
}

Write-Host '# 1b. Join-Path with more than two positional paths (PowerShell 6+ only; the analyzer misses it)'
foreach ($f in (Get-ChildItem -Path $WindowsDir -Include '*.ps1', '*.psm1' -Recurse)) {
    $ast = [System.Management.Automation.Language.Parser]::ParseFile($f.FullName, [ref]$null, [ref]$null)
    $bad = @($ast.FindAll({ param($n)
                $n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Join-Path' -and
                @($n.CommandElements | Select-Object -Skip 1 | Where-Object { $_ -isnot [System.Management.Automation.Language.CommandParameterAst] }).Count -gt 2
            }, $true))
    foreach ($b in $bad) { Write-Host ("    {0}:{1}: {2}" -f $f.Name, $b.Extent.StartLineNumber, $b.Extent.Text) }
    Show-Result 'join-path' ($bad.Count -eq 0) $f.Name
}

Write-Host '# 2. ASCII only'
foreach ($f in (Get-ChildItem -Path $WindowsDir -Include '*.ps1', '*.psm1' -Recurse)) {
    $bytes = [System.IO.File]::ReadAllBytes($f.FullName)
    $bad = @($bytes | Where-Object { $_ -gt 127 }).Count
    Show-Result 'ascii' ($bad -eq 0) ("{0} ({1} non-ASCII bytes)" -f $f.Name, $bad)
}

function Test-ModuleOrInstall([string]$Name, [string]$MinimumVersion) {
    $m = Get-Module -ListAvailable -Name $Name | Where-Object { $_.Version -ge [version]$MinimumVersion } | Select-Object -First 1
    if ($null -ne $m) { return $true }
    if (-not $InstallModules) { return $false }
    try {
        Write-Host "  installing $Name from the PowerShell Gallery..."
        Install-Module -Name $Name -MinimumVersion $MinimumVersion -Scope CurrentUser -Force -SkipPublisherCheck -ErrorAction Stop
        return $true
    } catch {
        Write-Host ("  cannot install {0}: {1}" -f $Name, $_.Exception.Message)
        return $false
    }
}

Write-Host '# 3. PSScriptAnalyzer'
if (Test-ModuleOrInstall 'PSScriptAnalyzer' '1.21.0') {
    Import-Module PSScriptAnalyzer
    $profile51 = 'win-48_x64_10.0.17763.0_5.1.17763.316_x64_4.0.30319.42000_framework'
    $compatSettings = @{
        IncludeRules = @('PSUseCompatibleSyntax', 'PSUseCompatibleCommands', 'PSUseCompatibleTypes')
        Rules        = @{
            PSUseCompatibleSyntax   = @{ Enable = $true; TargetVersions = @('5.1') }
            PSUseCompatibleCommands = @{ Enable = $true; TargetProfiles = @($profile51) }
            PSUseCompatibleTypes    = @{ Enable = $true; TargetProfiles = @($profile51) }
        }
    }
    # canary: PS7-only code must be flagged, otherwise the rules are not really running
    $canary = Get-Content -Raw (Join-Path $PSScriptRoot 'fixtures/NotCompatible51.ps1.txt')
    $r = @(Invoke-ScriptAnalyzer -ScriptDefinition $canary -Settings $compatSettings)
    $flagged = @($r | ForEach-Object { $_.Line } | Select-Object -Unique)
    # lines 4-9: ??, ternary, &&, -Parallel, Join-Path -AdditionalChildPath, Test-Connection -TargetName
    # (note: the rules do not see a 3rd POSITIONAL Join-Path argument; no script here uses one)
    $expected = 4..9
    $missing = @($expected | Where-Object { $flagged -notcontains $_ })
    Show-Result 'canary: PS7-only constructs are flagged' ($missing.Count -eq 0) ("(flagged lines {0}; missing {1})" -f ($flagged -join ','), ($missing -join ','))
    foreach ($f in (Get-ChildItem -Path $WindowsDir -Include '*.ps1', '*.psm1' -Recurse)) {
        $r = @(Invoke-ScriptAnalyzer -Path $f.FullName -Settings $compatSettings)
        foreach ($d in $r) { Write-Host ("    {0}:{1} [{2}] {3}" -f $f.Name, $d.Line, $d.RuleName, $d.Message) }
        Show-Result 'compatible with Windows PowerShell 5.1' ($r.Count -eq 0) $f.Name
        $r = @(Invoke-ScriptAnalyzer -Path $f.FullName -ExcludeRule 'PSAvoidUsingWriteHost' -Severity @('Error', 'Warning'))
        foreach ($d in $r) { Write-Host ("    {0}:{1} [{2}] {3}" -f $f.Name, $d.Line, $d.RuleName, $d.Message) }
        Show-Result 'default analyzer rules' ($r.Count -eq 0) $f.Name
    }
} else {
    $skipped.Add('PSScriptAnalyzer (module not installed / PowerShell Gallery unreachable)')
}

Write-Host '# 4. Pester'
if (Test-ModuleOrInstall 'Pester' '5.3.0') {
    Import-Module Pester -MinimumVersion 5.3.0
    $config = New-PesterConfiguration
    $config.Run.Path = (Join-Path $PSScriptRoot 'AcgarageRelay.Tests.ps1')
    $config.Run.PassThru = $true
    $config.Output.Verbosity = 'Detailed'
    $result = Invoke-Pester -Configuration $config
    Show-Result 'pester' ($result.FailedCount -eq 0) ("{0} passed, {1} failed, {2} skipped" -f $result.PassedCount, $result.FailedCount, $result.SkippedCount)
} else {
    $skipped.Add('Pester (module not installed / PowerShell Gallery unreachable)')
}

foreach ($s in $skipped) { Write-Host "  SKIP - $s" }
Write-Host ("powershell checks: {0} failed step(s), {1} skipped" -f $failed, $skipped.Count)
exit $failed
