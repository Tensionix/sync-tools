# Whitelist fields from an actual OpenSSH trace. Never return the raw trace.
function ConvertFrom-AbkSshHandshake {
    param([string]$Text)
    $hops = @()
    $hop = $null
    $accepted = ''
    $jumps = 0
    foreach ($line in ($Text -split '\r?\n')) {
        if ($line -match '^debug1: Setting implicit ProxyCommand from ProxyJump:') { $jumps++ }
        elseif ($line -match '^debug1: kex: algorithm: ([A-Za-z0-9@._+-]+)\s*$') {
            if ($hops.Count -lt $jumps) { $role = 'jump ' + ($hops.Count + 1) }
            else { $role = 'destination' }
            $hop = [pscustomobject]@{ Role=$role; Kex=$Matches[1]; HostSignature=''; Cipher=''; UserKey=''; Trust='unknown'; Auth='unknown' }
            $hops += $hop
            $accepted = ''
        } elseif (-not $hop) { continue }
        elseif ($line -match '^debug1: kex: host key algorithm: ([A-Za-z0-9@._+-]+)\s*$') { $hop.HostSignature = $Matches[1] }
        elseif ($line -match '^debug1: kex: server->client cipher: ([A-Za-z0-9@._+-]+) ') { $hop.Cipher = $Matches[1] }
        elseif ($line -match '^debug1: Host .+ is known and matches the .+ host key\.?$') { $hop.Trust = 'verified' }
        elseif ($line -match '^debug1: Server accepts key: .*\s([A-Za-z0-9@_.-]+) SHA256:') { $accepted = $Matches[1] }
        elseif ($line -match '^(?:debug1: )?Authenticated to .+ using "([A-Za-z0-9_-]+)"\.') {
            $hop.Auth = $Matches[1]
            if ($hop.Auth -eq 'publickey') { $hop.UserKey = $accepted }
        } elseif ($line -match '^Host key verification failed\.') { $hop.Trust = 'failed' }
        elseif ($line -match 'Permission denied \(') { $hop.Auth = 'failed' }
    }
    $hops
}

function Get-AbkSshEffectivePolicy {
    param([string]$Ssh, [string]$Alias, [string]$Config)
    $result = [ordered]@{ Source='effective config'; Alias=$Alias; Issue=''; Policy=$null }
    if ($Alias -notmatch '^[A-Za-z0-9_][A-Za-z0-9_.-]*$') { throw 'Invalid SSH alias' }
    if (-not (Test-Path -LiteralPath $Config -PathType Leaf)) {
        $result.Issue = 'SSH profile config is missing'
        return [pscustomobject]$result
    }
    $contents = [IO.File]::ReadAllText($Config, [Text.UTF8Encoding]::new($false, $true))
    # Evaluate a snapshot with declarative directives only. A different file could
    # replace the original after this check. Match, Include and DNS canonicalization
    # can perform work even when the caller only requests the effective policy.
    $declarative = @(
        'Host','HostName','User','Port','AddressFamily','IdentityFile','IdentitiesOnly','IdentityAgent','CertificateFile',
        'ProxyJump','ProxyCommand','UserKnownHostsFile','GlobalKnownHostsFile','StrictHostKeyChecking','UpdateHostKeys',
        'CheckHostIP','HostKeyAlias','HashKnownHosts','KexAlgorithms','HostKeyAlgorithms','PubkeyAcceptedAlgorithms',
        'PubkeyAcceptedKeyTypes','Ciphers','MACs','CASignatureAlgorithms','HostbasedAcceptedAlgorithms','BatchMode',
        'PreferredAuthentications','PubkeyAuthentication','PasswordAuthentication','KbdInteractiveAuthentication',
        'GSSAPIAuthentication','ForwardAgent','ForwardX11','LocalForward','RemoteForward','DynamicForward',
        'ExitOnForwardFailure','ConnectTimeout','ConnectionAttempts','ControlMaster','ControlPath','ControlPersist',
        'ServerAliveInterval','ServerAliveCountMax','TCPKeepAlive','Compression','LogLevel','SetEnv','SendEnv',
        'RequestTTY','AddKeysToAgent','RekeyLimit','CanonicalizeHostname'
    )
    foreach ($line in ($contents -split '\r?\n')) {
        $directive = $line.TrimStart(' ', "`t")
        if (-not $directive -or $directive.StartsWith('#')) { continue }
        $parts = $directive -split '[ \t=]+', 2
        if ($directive -match '[\x00-\x08\x0A-\x1F\x7F]' -or $parts.Count -ne 2 -or $parts[0] -notin $declarative -or
            ($parts[0] -eq 'CanonicalizeHostname' -and $parts[1] -notmatch '^no[ \t]*(?:#.*)?$')) {
            $result.Issue = 'SSH profile contains directives outside local-only inspection'
            return [pscustomobject]$result
        }
    }
    $snapshot = Join-Path ([IO.Path]::GetTempPath()) ('abk-ssh-policy-' + [guid]::NewGuid().ToString('N'))
    try {
        [IO.File]::WriteAllText($snapshot, $contents, [Text.UTF8Encoding]::new($false))
        $answer = Invoke-AbkOpenSshLocal -File $Ssh -Arguments @('-G','-F',$snapshot,$Alias)
        if ($answer.Code -ne 0) {
            $result.Issue = if ($answer.TimedOut) { 'ssh -G timed out' } else { 'ssh -G could not evaluate this profile' }
            return [pscustomobject]$result
        }
        $policy = [ordered]@{}
        foreach ($line in ($answer.Out -split '\r?\n')) {
            if ($line -cmatch '^(kexalgorithms|hostkeyalgorithms|pubkeyacceptedalgorithms|ciphers|macs|stricthostkeychecking|updatehostkeys) ([A-Za-z0-9_.,@+-]+)$') {
                $policy[$Matches[1]] = $Matches[2]
            }
        }
        $result.Policy = $policy
        return [pscustomobject]$result
    } finally { [IO.File]::Delete($snapshot) }
}

function Get-AbkSshFailure {
    param([string]$Text, [int]$ExitCode)
    switch -Regex ($Text) {
        '(?i)host key verification failed|remote host identification has changed|no .+ host key is known' { return 'host trust failed' }
        '(?i)no matching (key exchange|host key|cipher|mac)|no mutual signature|unsupported key type' { return 'algorithm mismatch' }
        '(?i)load key .+ (?:invalid format|bad permissions|incorrect passphrase)|sign_and_send_pubkey: signing failed' { return 'client key could not be used' }
        '(?i)permission denied|authentication failed|no supported authentication' { return 'authentication denied' }
        '(?i)connection refused' { return 'connection refused' }
        '(?i)could not resolve|no such host' { return 'name resolution failed' }
        '(?i)timed out|i/o timeout|context deadline exceeded' { return 'connection timed out' }
        '(?i)connection closed|connection reset|broken pipe' { return 'connection closed' }
        '(?i)subsystem request failed' { return 'SFTP subsystem unavailable' }
        default { return ('process exited with code {0}' -f $ExitCode) }
    }
}
