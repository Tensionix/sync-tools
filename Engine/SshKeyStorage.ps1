# Copy a verified pair within a single destination directory. The old pair is
# recoverable until both new halves have been put in place.
. (Join-Path $PSScriptRoot 'KeyPair.ps1')
. (Join-Path $PSScriptRoot 'Secrets.ps1')

function Copy-AbkVerifiedKeyPair {
    param([string]$Private, [string]$Public, [string]$ToPrivate, [string]$ToPublic,
        [string]$Keygen, [switch]$Check, [switch]$Force)
    $name = [IO.Path]::GetFileName($ToPrivate)
    $incoming = Read-AbkPublicKey $Public
    if (-not $incoming) { throw ('Unsupported public key format: ' + $name) }
    $destinations = @($ToPrivate,$ToPublic)
    $sources = @($Private,$Public)
    $present = @($destinations | Where-Object { Test-Path -LiteralPath $_ })
    foreach ($path in $present) {
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw ('SSH key destination is not a file: ' + $name) }
    }
    if ($ToPublic -in $present) {
        $existing = Read-AbkPublicKey $ToPublic
        if (-not $existing -or $existing.Type -cne $incoming.Type) {
            throw ('Existing public key type disagrees with the source: ' + $name)
        }
    }
    $same = @()
    for ($i=0; $i -lt $sources.Count; $i++) {
        $dest = $destinations[$i]
        if ($dest -in $present -and
            (Get-FileHash -LiteralPath $dest).Hash -eq (Get-FileHash -LiteralPath $sources[$i]).Hash) { $same += $dest }
    }
    $kept = $same.Count -eq 2 -or ($present.Count -eq 2 -and -not $Force)
    if (-not $kept -and -not $Force -and $present.Count -ne $same.Count) {
        throw ('Existing SSH key half disagrees with the source: ' + $name)
    }
    if ($Check) { if ($kept) { return 'kept' } else { return 'would place' } }
    if ($kept) {
        if (-not (Protect-AbkSshPrivateKey $ToPrivate)) { throw ('Cannot protect private key ACL: ' + $name) }
        return 'kept'
    }

    $parent = Split-Path -Parent $ToPrivate
    if ((Split-Path -Parent $ToPublic) -ne $parent) { throw 'SSH key halves need one destination directory' }
    $stage = Join-Path $parent ('.abk-key-' + [guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($stage)
    $staged = @((Join-Path $stage 'new-private'), (Join-Path $stage 'new-public'))
    $saved = @((Join-Path $stage 'old-private'), (Join-Path $stage 'old-public'))
    $installed = @()
    $movedAside = @()
    $cleanup = $true
    try {
        [IO.File]::Copy($Private, $staged[0])
        if (-not (Protect-AbkSshPrivateKey $staged[0])) { throw ('Cannot protect staged SSH private key: ' + $name) }
        [IO.File]::Copy($Public, $staged[1])
        $pair = Test-AbkKeyPair $staged[0] $staged[1] $Keygen
        if (-not $pair.Ok) { throw ('SSH pair {0}: {1}' -f $name, $pair.Issue) }

        for ($i=0; $i -lt $destinations.Count; $i++) {
            $dest = $destinations[$i]
            if ($dest -in $same) { continue }
            if ($dest -in $present) {
                [IO.File]::Move($dest, $saved[$i])
                $movedAside += $i
            }
            [IO.File]::Move($staged[$i], $dest)
            $installed += $i
        }
    } catch {
        $failure = $_
        try {
            foreach ($i in $installed) { [IO.File]::Move($destinations[$i], $staged[$i]) }
            foreach ($i in $movedAside) { [IO.File]::Move($saved[$i], $destinations[$i]) }
        } catch {
            $cleanup = $false
            throw ('SSH pair rollback needs recovery from ' + $stage)
        }
        throw $failure
    } finally {
        if ($cleanup) {
            try {
                foreach ($file in ($staged + $saved)) {
                    if ([IO.File]::Exists($file)) { Remove-Item -LiteralPath $file -Force -ErrorAction Stop }
                }
                [IO.Directory]::Delete($stage)
            } catch { Write-Warning ('Cannot clean up protected SSH key staging area: ' + $stage) }
        }
    }
    return 'placed'
}
