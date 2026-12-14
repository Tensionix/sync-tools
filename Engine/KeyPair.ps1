# SSH key types, associations and validation shared by client and host recovery.
. (Join-Path $PSScriptRoot 'OpenSshTools.ps1')

function Read-AbkPublicKey {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return $null }
    $line = Get-Content -LiteralPath $Path -Encoding UTF8 -TotalCount 1
    $match = [regex]::Match([string]$line, '^(ssh-ed25519|ssh-rsa|ssh-dss|ecdsa-sha2-nistp(?:256|384|521)|(?:sk-ssh-ed25519|sk-ecdsa-sha2-nistp256)@openssh\.com|ssh-mldsa44-ed25519(?:@openssh\.com)?)\s+([A-Za-z0-9+/]+={0,3})(?:\s|$)')
    if (-not $match.Success) { return $null }
    [pscustomobject]@{ Type=$match.Groups[1].Value; Body=$match.Groups[2].Value }
}

function Find-AbkPrivateHalf {
    param([IO.FileInfo]$PublicFile)
    $exact = Join-Path $PublicFile.DirectoryName $PublicFile.BaseName
    $candidates = @($exact)
    # Older CLIENTS layouts gave the public half a different basename.
    $legacy = Join-Path $PublicFile.DirectoryName ($PublicFile.BaseName + '_ed25519')
    if ($PublicFile.BaseName -notlike '*_ed25519' -and (Test-Path -LiteralPath $legacy -PathType Leaf)) {
        $pub = Read-AbkPublicKey -Path $PublicFile.FullName
        if ($pub.Type -ne 'ssh-ed25519') { throw ('Legacy SSH association requires an Ed25519 public key: ' + $PublicFile.Name) }
        $candidates += $legacy
    }
    $found = @($candidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf })
    if ($found.Count -gt 1) { throw ('Ambiguous SSH key pair: ' + $PublicFile.Name) }
    if ($found.Count) { return $found[0] }
    return ''
}

function Test-AbkKeyPair {
    param([string]$PrivatePath, [string]$PublicPath, [string]$Keygen, [switch]$Unencrypted)
    $pub = Read-AbkPublicKey -Path $PublicPath
    if (-not $pub -or -not (Test-Path -LiteralPath $PrivatePath -PathType Leaf)) {
        return [pscustomobject]@{ Ok=$false; Type=''; Issue='missing or unsupported public key' }
    }
    $derived = Invoke-AbkOpenSshLocal -File $Keygen -Arguments @('-y','-P','','-f',$PrivatePath) -TimeoutSeconds 15
    $parts = $derived.Out.Trim() -split '\s+'
    if ($derived.Code -eq 0) {
        $ok = $parts.Count -ge 2 -and $parts[0] -ceq $pub.Type -and $parts[1] -ceq $pub.Body
        return [pscustomobject]@{ Ok=$ok; Type=$pub.Type; Issue=$(if (-not $ok) { 'private and public halves differ' }) }
    }
    if (-not $Unencrypted -and $derived.Err -match '(?i)incorrect passphrase' -and
        -not (Test-Path -LiteralPath ($PrivatePath + '.pub'))) {
        # The staged private file stands alone. With a .pub alongside it,
        # ssh-keygen -l could return the fingerprint of that file instead.
        $fingerprint = Invoke-AbkOpenSshLocal $Keygen @('-l','-f',$PrivatePath) 15
        $expected = Invoke-AbkOpenSshLocal $Keygen @('-l','-f',$PublicPath) 15
        $actualHash = [regex]::Match($fingerprint.Out, 'SHA256:[A-Za-z0-9+/]+').Value
        $publicHash = [regex]::Match($expected.Out, 'SHA256:[A-Za-z0-9+/]+').Value
        if ($fingerprint.Code -eq 0 -and $expected.Code -eq 0 -and $actualHash -and $actualHash -ceq $publicHash) {
            return [pscustomobject]@{ Ok=$true; Type=$pub.Type; Issue='' }
        }
    }
    $issue = if ($derived.TimedOut) { 'private key validation timed out' } else { 'private key cannot be verified by the selected ssh-keygen' }
    [pscustomobject]@{ Ok=$false; Type=$pub.Type; Issue=$issue }
}

function Test-AbkKeyOpens {
    param([Parameter(Mandatory)][string]$Path, [int]$TimeoutSeconds = 15, [string]$DataRoot = '')
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return $false }
    try {
        $tools = Resolve-AbkOpenSsh -DataRoot $DataRoot -Require ssh-keygen
        $answer = Invoke-AbkOpenSshLocal $tools.Keygen @('-y','-P','','-f',$Path) $TimeoutSeconds
        return ($answer.Code -eq 0 -and $answer.Out -match '^(ssh-|ecdsa-)[A-Za-z0-9@.-]+\s+[A-Za-z0-9+/]+=*')
    } catch { return $false }
}

function Get-AbkClientKeyFormat {
    param([ValidateSet('ed25519','ecdsa-p384','mldsa44-ed25519')][string]$Type)
    switch ($Type) {
        'ed25519' { @{ Public='ssh-ed25519'; Arguments=@('-t','ed25519') } }
        'ecdsa-p384' { @{ Public='ecdsa-sha2-nistp384'; Arguments=@('-t','ecdsa','-b','384') } }
        'mldsa44-ed25519' { @{ Public='ssh-mldsa44-ed25519'; Arguments=@('-t','mldsa44-ed25519') } }
    }
}

function New-AbkKeyPair {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$Comment,
        [ValidateSet('ed25519','ecdsa-p384','mldsa44-ed25519')][string]$Type = 'ed25519',
        [string]$DataRoot = ''
    )
    if ((Test-Path -LiteralPath $Path) -or (Test-Path -LiteralPath ($Path + '.pub'))) {
        return @{ Ok=$false; Said=@('A destination half already exists') }
    }
    $format = Get-AbkClientKeyFormat $Type
    $stage = $Path + '.pending-' + [guid]::NewGuid().ToString('N')
    $privateMoved = $false
    try {
        $tools = Resolve-AbkOpenSsh -DataRoot $DataRoot -Require ssh-keygen
        if ($format.Public -cnotin @(Get-AbkOpenSshCapability $tools.Ssh 'key')) {
            return @{ Ok=$false; Said=@('Unsupported key type in selected OpenSSH: ' + $format.Public) }
        }
        # The native argument builder preserves a true empty argument on PS 5.1.
        $answer = Invoke-AbkOpenSshLocal $tools.Keygen ($format.Arguments + @('-q','-f',$stage,'-N','','-C',$Comment)) 30
        if ($answer.Code -ne 0) { return @{ Ok=$false; Said=@('ssh-keygen failed (exit ' + $answer.Code + ')') } }
        $verified = Test-AbkKeyPair $stage ($stage + '.pub') $tools.Keygen -Unencrypted
        if (-not $verified.Ok -or $verified.Type -cne $format.Public) {
            return @{ Ok=$false; Said=@('Generated SSH key pair did not match the requested format') }
        }
        [IO.File]::Move($stage, $Path)
        $privateMoved = $true
        [IO.File]::Move(($stage + '.pub'), ($Path + '.pub'))
        return @{ Ok=$true; Said=@(); Type=$verified.Type }
    } catch {
        if ($privateMoved) { [IO.File]::Move($Path,$stage) }
        return @{ Ok=$false; Said=@($_.Exception.Message) }
    } finally {
        foreach ($file in $stage, ($stage + '.pub')) {
            if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue }
        }
    }
}
