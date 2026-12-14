#requires -Version 5.1
param([string]$AppRoot = (Split-Path -Parent $PSScriptRoot))
$ErrorActionPreference = 'Stop'
. (Join-Path $AppRoot 'Engine\KeyPair.ps1')
. (Join-Path $AppRoot 'Engine\SshHostIdentity.ps1')
. (Join-Path $AppRoot 'Engine\SshDiagnostics.ps1')

function Assert([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
    Write-Host ('PASS ' + $Message)
}

$temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
$lab = Join-Path $temp ('abk-openssh-' + [guid]::NewGuid().ToString('N') + ' тест')
[void][IO.Directory]::CreateDirectory($lab)
try {
    & {
        $new = Join-Path $lab 'Набор SSH\ssh.exe'
        $old = Join-Path $lab 'System32\OpenSSH\ssh.exe'
        $git = Join-Path $lab 'Git\usr\bin\ssh.exe'
        $unknown = Join-Path $lab 'Unknown\ssh.exe'
        foreach ($file in $new,$old,$git,$unknown) {
            [void][IO.Directory]::CreateDirectory((Split-Path -Parent $file))
            [IO.File]::WriteAllText($file,'fixture')
        }
        $keygen = Join-Path (Split-Path -Parent $old) 'ssh-keygen.exe'
        [IO.File]::WriteAllText($keygen,'fixture')
        function Get-AbkOpenSshCandidates { $git; $old; $unknown; $new }
        function Invoke-AbkOpenSshLocal($File,$Arguments) {
            if ($File -eq $git) { throw 'Git SSH must not run' }
            $version = if ($File -eq $unknown) { 'unknown' } elseif ($File -eq $new) { 'OpenSSH_for_Windows_10.4p1' } else { 'OpenSSH_for_Windows_9.5p2' }
            if ($Arguments[0] -eq '-V') { return @{ Code=0; Out=''; Err=$version } }
            $kex = 'curve25519-sha256'
            if ($File -eq $new -and [IO.File]::ReadAllText($new) -ne 'changed') { $kex += "`nmlkem768x25519-sha256" }
            @{ Code=0; Out=$kex; Err='' }
        }
        $selected = Resolve-AbkOpenSsh
        Assert ($selected.Ssh -eq $new -and $selected.HybridKex.Count -eq 1) 'native hybrid SSH wins over PATH order'
        Assert ((Resolve-AbkOpenSsh -Require ssh-keygen).Ssh -eq $old) 'an operation uses all tools from one installation'
        $data = Join-Path $lab 'fixture DATA'
        $settings = Join-Path $data 'config\openssh.json'
        [void][IO.Directory]::CreateDirectory((Split-Path -Parent $settings))
        @{clientDirectory=(Split-Path -Parent $old)} | ConvertTo-Json | Set-Content -LiteralPath $settings -Encoding UTF8
        Assert ((Resolve-AbkOpenSsh -DataRoot $data).Ssh -eq $old) 'an explicit usable preference is respected'
        $said = try { Resolve-AbkOpenSsh -DataRoot $data -RequireHybridKex } catch { $_.Exception.Message }
        Assert ($said -match 'No supported hybrid KEX') 'hybrid-only operation reports refusal instead of downgrade'
        @{clientDirectory=(Split-Path -Parent $new)} | ConvertTo-Json | Set-Content -LiteralPath $settings -Encoding UTF8
        $said = try { Resolve-AbkOpenSsh -DataRoot $data -Require ssh-keygen } catch { $_.Exception.Message }
        Assert ($said -match 'Missing companion ssh-keygen') 'an explicit incomplete installation reports the missing tool'
        [IO.File]::WriteAllText($new,'changed')
        Assert (-not (Resolve-AbkOpenSsh).HybridKex.Count) 'a replaced executable is queried again'
    }

    $tools = Resolve-AbkOpenSsh -Require ssh-keygen
    $conf = Join-Path $lab 'fixture-config'
    [IO.File]::WriteAllLines($conf,@('Host *','  HostName 127.0.0.1','  Port 1','  BatchMode yes',
        '  StrictHostKeyChecking yes','  UpdateHostKeys no','  ConnectTimeout 1','  SetEnv ABK_NOTE=DO-NOT-REPORT'))
    $effective = Get-AbkSshEffectivePolicy $tools.Ssh 'target-fixture' $conf
    Assert (-not $effective.Issue -and $effective.Policy.stricthostkeychecking -in 'yes','true' -and $effective.Policy.kexalgorithms) 'effective policy is collected with the selected OpenSSH'
    Assert (($effective | ConvertTo-Json -Depth 5) -notmatch 'DO-NOT-REPORT|127\.0\.0\.1|setenv') 'effective policy exposes only allowed fields'
    $jump = Invoke-AbkOpenSshLocal $tools.Ssh @('-vv','-F','fixture-config','-J','jump-fixture','target-fixture','echo OK') 10 $lab
    $proxyLines = @($jump.Err -split '\r?\n' | Where-Object { $_ -match 'Executing proxy command' })
    $used = ($proxyLines -join ' ').Replace('\\','\').Replace('\','/')
    Assert ($used -match [regex]::Escape($tools.Ssh.Replace('\','/')) -and $jump.Err -match 'Connecting to 127\.0\.0\.1.* port 1') 'native ProxyJump keeps the chosen binary and config in a Unicode directory'
    foreach ($deferred in 'Match all','Include other-config','CanonicalizeHostname yes') {
        [IO.File]::AppendAllText($conf, $deferred + [Environment]::NewLine)
        $effective = Get-AbkSshEffectivePolicy $tools.Ssh 'target-fixture' $conf
        Assert ($effective.Issue -and -not $effective.Policy) 'config outside local-only inspection is deferred'
        [IO.File]::WriteAllText($conf, '')
    }

    $private = Join-Path $lab 'машина & тест'
    $made = New-AbkKeyPair -Path $private -Type 'ecdsa-p384' -Comment 'fixture & "quoted"'
    Assert ($made.Ok -and $made.Type -eq 'ecdsa-sha2-nistp384') 'P-384 is generated with native arguments and an empty passphrase'
    $pair = Test-AbkKeyPair $private ($private + '.pub') $tools.Keygen -Unencrypted
    Assert ($pair.Ok -and $pair.Type -eq $made.Type) 'P-384 private and public halves agree'
    if ('ssh-mldsa44-ed25519' -cin @(Get-AbkOpenSshCapability $tools.Ssh 'key')) {
        $modern = New-AbkKeyPair -Path (Join-Path $lab 'new-format') -Type 'mldsa44-ed25519' -Comment fixture
        Assert ($modern.Ok -and $modern.Type -ceq 'ssh-mldsa44-ed25519') 'current ML-DSA format is verified'
    } else {
        $unsupported = Join-Path $lab 'unsupported'
        $made = New-AbkKeyPair -Path $unsupported -Type 'mldsa44-ed25519' -Comment fixture
        Assert (-not $made.Ok -and ($made.Said -match 'Unsupported key type') -and -not (Test-Path -LiteralPath $unsupported)) 'the experimental format cannot satisfy a current ML-DSA request'
        Write-Host 'SKIP actual ML-DSA generation: the selected client does not support the current format.'
    }

    # A recorded experimental pair can still be archived by the installation
    # that supports it. A synthetic P-384 compound basename covers the cycle on older hosts.
    $windows = Join-Path $lab 'host fixture'
    $restore = Join-Path $lab 'host restore fixture'
    $data = Join-Path $lab 'archive fixture'
    [void][IO.Directory]::CreateDirectory($windows)
    $formats = @(Get-AbkOpenSshCapability $tools.Ssh 'key')
    if (@($formats -clike 'ssh-mldsa44-ed25519*').Count) {
        $name = 'ssh_host_mldsa44_ed25519_key'
        $generation = @('-t','mldsa44-ed25519')
    } else {
        $name = 'ssh_host_ecdsa_nistp384_key'
        $generation = @('-t','ecdsa','-b','384')
    }
    $hostKey = Join-Path $windows $name
    $generated = Invoke-AbkOpenSshLocal $tools.Keygen ($generation + @('-q','-N','','-f',$hostKey)) 30
    Assert ($generated.Code -eq 0) 'a compound host identity fixture exists'
    Assert ((Save-AbkSshHostIdentity -DataRoot $data -SshDirectory $windows) -eq 'saved') 'compound host key and public half are archived'
    $store = Join-Path $data 'Tunnel\SSHD'
    $manifestFile = Join-Path $store 'identity.json'
    $manifestText = [IO.File]::ReadAllText($manifestFile)
    foreach ($badName in '../outside_key','C:\ssh_host_bad_key','ssh_host_.._key',$name.ToUpperInvariant()) {
        $bad = $manifestText | ConvertFrom-Json
        $bad.Files[0].Name = $badName
        [IO.File]::WriteAllText($manifestFile,($bad | ConvertTo-Json -Depth 4))
        $refused = $false
        try { $null = Read-AbkHostIdentityManifest $store } catch { $refused = $true }
        Assert $refused 'invalid or unsafe host filename is refused'
    }
    $duplicate = $manifestText | ConvertFrom-Json
    $duplicate.Files += $duplicate.Files[0]
    [IO.File]::WriteAllText($manifestFile,($duplicate | ConvertTo-Json -Depth 4))
    $refused = $false
    try { $null = Read-AbkHostIdentityManifest $store } catch { $refused = $true }
    Assert $refused 'duplicate manifest members are refused'
    [IO.File]::WriteAllText($manifestFile,$manifestText)
    & {
        $protect = ${function:Protect-AbkHostIdentityFile}
        function Protect-AbkHostIdentityFile { param($Path,[switch]$Archive,[switch]$Directory) & $protect -Path $Path -Archive -Directory:$Directory }
        function Assert-AbkSshdAcceptsIdentity { param($SshdPath,$Stage,$Keys,$Types) }
        Assert ((Restore-AbkSshHostIdentity -DataRoot $data -SshDirectory $restore) -eq 'restored') 'a compatible fixture restores the complete compound pair'
        Assert ((Get-FileHash -LiteralPath (Join-Path $restore $name)).Hash -eq (Get-FileHash -LiteralPath $hostKey).Hash -and
            (Get-FileHash -LiteralPath (Join-Path $restore ($name + '.pub'))).Hash -eq (Get-FileHash -LiteralPath ($hostKey + '.pub')).Hash) 'both restored host halves are byte-identical'
    }

    $trace = @'
debug1: Setting implicit ProxyCommand from ProxyJump: fixture
debug1: kex: algorithm: sntrup761x25519-sha512@openssh.com
debug1: kex: host key algorithm: ssh-ed25519
debug1: kex: server->client cipher: chacha20-poly1305@openssh.com MAC: <implicit>
debug1: Host 'jump.invalid' is known and matches the ED25519 host key.
debug1: Server accepts key: C:/DO-NOT-REPORT/private ED25519 SHA256:EXAMPLE
Authenticated to jump.invalid using "publickey".
debug1: kex: algorithm: mlkem768x25519-sha256
debug1: kex: host key algorithm: rsa-sha2-512
debug1: kex: server->client cipher: aes256-gcm@openssh.com MAC: <implicit>
debug1: Host 'destination.invalid' is known and matches the RSA host key.
debug1: Server accepts key: C:/DO-NOT-REPORT/private ECDSA SHA256:EXAMPLE
Authenticated to destination.invalid using "publickey".
'@
    $hops = @(ConvertFrom-AbkSshHandshake $trace)
    Assert ($hops.Count -eq 2 -and $hops[0].Role -eq 'jump 1' -and $hops[1].Role -eq 'destination' -and
        $hops[0].Kex -like 'sntrup*' -and $hops[1].HostSignature -eq 'rsa-sha2-512' -and
        $hops[1].UserKey -eq 'ECDSA' -and $hops[1].Trust -eq 'verified') 'the two handshakes retain distinct KEX, signatures and authentication types'
    Assert (($hops | ConvertTo-Json -Depth 4) -notmatch 'DO-NOT-REPORT|SHA256:EXAMPLE|destination\.invalid|jump\.invalid') 'reports omit private paths, fingerprints and addresses'
    $outerOnly = @(ConvertFrom-AbkSshHandshake ($trace -replace '(?s)\r?\ndebug1: kex: algorithm: mlkem.*$', ''))
    Assert ($outerOnly.Count -eq 1 -and $outerOnly[0].Role -eq 'jump 1') 'an observed jump is not reported as the destination when it cannot connect farther'
} finally {
    $item = Get-Item -LiteralPath $lab
    if ($item.Parent.FullName -eq $temp -and $item.Name.StartsWith('abk-openssh-') -and -not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $item.FullName -Recurse -Force
    }
}
