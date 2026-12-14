#requires -Version 5.1
[CmdletBinding()]
param([string]$Root, [ValidateRange(1,30)][int]$TimeoutSeconds = 20, [string]$ResultPath,
    [switch]$CapabilitiesOnly, [string]$EffectiveFor, [switch]$RequireHybridKex)
$ErrorActionPreference = 'Stop'
$AppRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
. (Join-Path $AppRoot 'Engine\DataRoot.ps1')
. (Join-Path $AppRoot 'Engine\SshHosts.ps1')
. (Join-Path $AppRoot 'Engine\Targets.ps1')
. (Join-Path $AppRoot 'Engine\OpenSshTools.ps1')
. (Join-Path $AppRoot 'Engine\SshDiagnostics.ps1')
Import-Module (Join-Path $AppRoot 'Engine\BackupRclone.psm1') -Force -DisableNameChecking
$data = Get-AbkDataRootPath -AppRoot $AppRoot -Root $Root

if ($CapabilitiesOnly -or $EffectiveFor) {
    $selected = Resolve-AbkOpenSsh -DataRoot $data -RequireHybridKex:$RequireHybridKex
    $report = [ordered]@{ Source='binary'; Path=$selected.Ssh; Version=$selected.Version;
        Kex=$selected.Kex; HybridKex=$selected.HybridKex; MissingCompanions=$selected.MissingCompanions;
        KeyTypes=@(Get-AbkOpenSshCapability $selected.Ssh 'key'); Signatures=@(Get-AbkOpenSshCapability $selected.Ssh 'sig') }
    if ($EffectiveFor) {
        $report.Effective = Get-AbkSshEffectivePolicy -Ssh $selected.Ssh -Alias $EffectiveFor -Config (Join-Path $HOME '.ssh\config')
    }
    $report | ConvertTo-Json -Depth 5
    if ($EffectiveFor -and $report.Effective.Issue) { exit 2 }
    exit 0
}

function Test-ProbeAnswer {
    param($Request, $Answer)
    if (-not $Answer -or $Answer.TimedOut -or $Answer.ExitCode -ne 0) { return $false }
    if ($Request.Key.StartsWith('sftp:')) {
        # A root stat returns a nonempty JSON object even for an empty directory.
        try { return (($Answer.Out | ConvertFrom-Json).IsDir -eq $true) } catch { return $false }
    }
    return ($Answer.Out -match '(?m)^AUDION_RESTORE_OK\s*$')
}

function Get-ProbeReason {
    <# One line a person can act on: the last error line, the exit code, or the silence. #>
    param($Answer)
    if (-not $Answer) { return 'did not run' }
    if ($Answer.TimedOut) { return ('no answer in {0} s' -f $TimeoutSeconds) }
    if ($Answer.ExitCode -ne 0) { return (Get-AbkSshFailure -Text $Answer.Err -ExitCode $Answer.ExitCode) }
    if (-not ([string]$Answer.Out).Trim()) { return 'empty answer' }
    return 'unexpected response'
}
$rows = $null
$details = @()
$client = $null
$issue = 'probe'
$strictConfig = $null
try {
    $targets = [IO.File]::ReadAllText((Join-Path $data 'Tunnel\RemoteDesktop\config\targets.json')) | ConvertFrom-Json
    $profileConfig = Join-Path $HOME '.ssh\config'
    $known = Join-Path $data 'config\rclone\known_hosts'
    if (-not (Test-Path -LiteralPath $profileConfig) -or -not (Test-Path -LiteralPath $known)) {
        $issue = 'trust'
        throw 'SSH config or retained DATA known_hosts is missing'
    }
    # This dedicated child owns a job: timed-out SSH proxies die when it exits.
    Initialize-AbkHostScanLifetime
    $client = Resolve-AbkOpenSsh -DataRoot $data -RequireHybridKex:$RequireHybridKex
    $configDir = [IO.Path]::GetTempPath()
    $configName = 'abk-restore-' + [guid]::NewGuid().ToString('N') + '.sshconfig'
    $strictConfig = Join-Path $configDir $configName
    $kexLine = if ($RequireHybridKex) { '    KexAlgorithms ' + ($client.HybridKex -join ',') + [Environment]::NewLine } else { '' }
    $quotedKnown = $known.Replace('\','/').Replace('%','%%')
    $quotedProfile = $profileConfig.Replace('\','/').Replace('%','%%')
    [IO.File]::WriteAllText($strictConfig, "Host *`r`n    BatchMode yes`r`n    StrictHostKeyChecking yes`r`n    UpdateHostKeys no`r`n    ConnectTimeout 8`r`n    ConnectionAttempts 1`r`n$($kexLine)    UserKnownHostsFile `"$quotedKnown`"`r`nInclude `"$quotedProfile`"`r`n", [Text.UTF8Encoding]::new($false))
    $hosts = @(Read-AbkSshConfig -Path $profileConfig)
    $requests = @(); $missing = @()
    $rclone = Find-AbkRclone -AppRoot $AppRoot
    if (-not $rclone) {
        $issue = 'rclone'
        throw 'rclone is missing: run UPDATE before testing SFTP'
    }
    $rcloneConfig = Join-Path $data 'config\rclone\rclone.conf'
    foreach ($prop in $targets.PSObject.Properties) {
        if ($prop.Name.StartsWith('_') -or $prop.Name.StartsWith('router-') -or $prop.Value.keyAuth -eq $false) { continue }
        $target = $prop.Value
        if (-not $target.host -and -not $target.lan -and -not $target.user -and
            (-not $target.sshHost -or -not @($hosts | Where-Object { $_.Names -contains $target.sshHost }).Count)) { continue }
        $alias = if ($target.sshHost) { [string]$target.sshHost } else { $prop.Name }
        if ($alias -notmatch '^[a-zA-Z0-9_.-]+$' -or $alias.StartsWith('-')) { throw 'Invalid SSH alias in DATA' }
        if (-not @($hosts | Where-Object { $_.Names -contains $alias }).Count) {
            # ssh -G is not sufficient: an unknown alias is also accepted as a DNS name.
            $missing += [pscustomobject]@{ Route=$alias; SSH='NOT CONFIGURED'; SFTP='NOT CONFIGURED' }
            continue
        }
        $requests += [pscustomobject]@{ Key=$alias; File=$client.Ssh; SshDirectory=$client.Directory; WorkingDirectory=$configDir;
            Arguments=@('-F', $configName, '-v', '-T', $alias, 'echo AUDION_RESTORE_OK') }
        # Probe SFTP through the identical authenticated SSH route, including jumps.
        # A root stat returns a nonempty JSON object even for an empty directory.
        # --sftp-shell-type: an on-the-fly :sftp: remote otherwise detects the
        # shell and rewrites rclone.conf; seven parallel rewrites on Windows made
        # every SFTP probe fail at random (BASE, 26.09.2026).
        $sshCommand = '"' + $client.Ssh + '" -F ' + $configName + ' ' + $alias
        $requests += [pscustomobject]@{ Key=('sftp:' + $alias); File=$rclone; SshDirectory=$client.Directory; WorkingDirectory=$configDir;
            Arguments=@('lsjson', '--stat', ':sftp:/', '--config', $rcloneConfig, '--sftp-ssh', $sshCommand, '--sftp-disable-hashcheck', '--sftp-shell-type', 'none', '--retries', '1', '--low-level-retries', '1', '--contimeout', '8s', '--timeout', '12s') }
    }
    $first = Invoke-AbkHostScanBatch -Requests $requests -TimeoutSeconds $TimeoutSeconds -Detailed
    $ok = @{}
    $receipts = @{}
    $notes = New-Object System.Collections.Generic.List[object]
    foreach ($request in $requests) {
        $answer = $first[$request.Key]
        $receipts[$request.Key] = $answer
        if (Test-ProbeAnswer $request $answer) { $ok[$request.Key] = $true; continue }
        $reason = Get-ProbeReason $answer
        # A fast failure is rechecked alone before the route is called dead.
        # Inside RESTORE MIRROR on 26.09.2026 every SFTP probe failed at once,
        # while each route answered when asked again: the table said FAILED
        # and nothing else. The first reason is kept either way.
        $again = $null
        if (-not $answer.TimedOut) { $again = (Invoke-AbkHostScanBatch -Requests @($request) -TimeoutSeconds $TimeoutSeconds -Detailed)[$request.Key] }
        $ok[$request.Key] = [bool]($again -and (Test-ProbeAnswer $request $again))
        if ($again) { $receipts[$request.Key] = $again }
        $isSftp = $request.Key.StartsWith('sftp:')
        $route = if ($isSftp) { $request.Key.Substring(5) } else { $request.Key }
        $protocol = if ($isSftp) { 'SFTP' } else { 'SSH' }
        $detail = if ($ok[$request.Key]) { 'OK on the second try. First attempt: ' + $reason }
            elseif ($again) { Get-ProbeReason $again } else { $reason }
        $notes.Add([pscustomobject]@{ Route = $route; Protocol = $protocol; Detail = $detail })
    }
    $rows = @($missing)
    foreach ($request in $requests) {
        if ($request.Key.StartsWith('sftp:')) { continue }
        $hops = @(ConvertFrom-AbkSshHandshake -Text $receipts[$request.Key].Err)
        foreach ($hop in $hops) {
            $details += [pscustomobject]@{ Route=$request.Key; Hop=$hop.Role; Source='SSH handshake'; Kex=$hop.Kex;
                HostSignature=$hop.HostSignature; Cipher=$hop.Cipher; UserKey=$hop.UserKey; Trust=$hop.Trust; Auth=$hop.Auth }
        }
        $rows += [pscustomobject]@{ Route=$request.Key; SSH=$(if ($ok[$request.Key]) { 'OK' } else { 'FAILED' }); SFTP=$(if ($ok['sftp:' + $request.Key]) { 'OK' } else { 'FAILED' }) }
    }
    $issue = ''
    $ready = @($rows | Where-Object { $_.SSH -eq 'OK' -and $_.SFTP -eq 'OK' }).Count
    Write-Host ('SSH and SFTP are available on {0} of {1} routes.' -f $ready, $rows.Count)
    $rows | Format-Table Route, SSH, SFTP -AutoSize -Wrap | Out-Host
    Write-Host ('SSH client: {0} ({1})' -f $client.Version, $client.Ssh)
    if ($details.Count) {
        Write-Host 'Negotiated SSH connections:'
        $details | Format-Table Route, Hop, Kex, HostSignature, Cipher, UserKey, Trust, Auth -AutoSize -Wrap | Out-Host
    }
    if ($notes.Count) {
        Write-Host 'Connection details:'
        $notes | Format-Table Route, Protocol, Detail -AutoSize -Wrap | Out-Host
    }
    if (-not $rows.Count -or $ready -ne $rows.Count) { exit 2 }
} finally {
    # Exact file created above, no directory cleanup or profile mutation.
    if ($strictConfig -and (Test-Path -LiteralPath $strictConfig)) { Remove-Item -LiteralPath $strictConfig -Force -ErrorAction SilentlyContinue }
    if ($ResultPath) {
        try {
            # Share only the whitelisted facts. Raw native output is never written.
            $report = ConvertTo-Json -InputObject @{ Routes=$rows; Issue=$issue; Handshakes=$details;
                SshVersion=$client.Version; SshPath=$client.Ssh } -Depth 4 -Compress
            [IO.File]::WriteAllText($ResultPath, $report, [Text.UTF8Encoding]::new($false))
        } catch { Write-Warning 'Cannot write the SSH/SFTP result file' }
    }
}
