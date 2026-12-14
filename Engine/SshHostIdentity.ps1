# sshd identity belongs to the selected DATA folder, not to the Windows profile.
# Tunnel\SSHD is intentionally separate from client golden copies and Export.
# Remove-AbkAccessBySid: entries icacls cannot take off.
. (Join-Path $PSScriptRoot 'Secrets.ps1')
. (Join-Path $PSScriptRoot 'KeyPair.ps1')
function Protect-AbkHostIdentityFile {
    param([string]$Path, [switch]$Archive, [switch]$Directory)
    $owner = if ($Archive) { [Security.Principal.WindowsIdentity]::GetCurrent().User.Value } else { 'S-1-5-32-544' }
    $allowed = @($owner, 'S-1-5-18', 'S-1-5-32-544') | Select-Object -Unique
    # Set-Acl with a fresh descriptor requests SeSecurityPrivilege on some hosts.
    # icacls applies only the owner/DACL we need, including removal of explicit ACEs.
    $currentOwner = $null
    try {
        $currentOwner = (Get-Acl -LiteralPath $Path -ErrorAction Stop).GetOwner([Security.Principal.SecurityIdentifier]).Value
    } catch { } # Try taking ownership even when the descriptor cannot be read yet.
    if ($currentOwner -ne $owner) {
        & icacls.exe $Path /setowner ('*' + $owner) /Q 2>&1 | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Cannot set SSHD key owner' }
    }
    $rights = if ($Directory) { ':(OI)(CI)(F)' } else { ':(F)' }
    $grants = @($allowed | ForEach-Object { '*' + $_ + $rights })
    & icacls.exe $Path /inheritance:r /grant:r @grants /Q 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Cannot restrict SSHD key permissions' }
    foreach ($rule in (Get-Acl -LiteralPath $Path).Access) {
        $sid = $rule.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value
        if ($rule.AccessControlType -eq 'Deny' -or $sid -notin $allowed) {
            $remove = if ($rule.AccessControlType -eq 'Deny') { '/remove:d' } else { '/remove:g' }
            try {
                & icacls.exe $Path $remove ('*' + $sid) /Q 2>&1 | Out-Null
                if ($LASTEXITCODE -eq 0) { continue }
            } catch { }
            # Unresolved SIDs can make icacls fail after a clean Windows install.
            # Purging a SID removes both rule types, so keep the grants of allowed accounts.
            if ($sid -in $allowed -or -not (Remove-AbkAccessBySid -Path $Path -Sid $sid)) {
                throw 'Cannot remove foreign SSHD key permissions'
            }
        }
    }
    $acl = Get-Acl -LiteralPath $Path
    if (-not $acl.AreAccessRulesProtected -or $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -ne $owner -or
        @($acl.Access | Where-Object { $_.AccessControlType -ne 'Allow' -or $_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value -notin $allowed }).Count) { throw 'SSHD key ACL verification failed' }
}

function Test-AbkHostIdentityName {
    param([string]$Name)
    return ($Name -cmatch '^ssh_host_[a-z0-9]+(?:[_-][a-z0-9]+)*_key(?:\.pub)?$')
}

function Get-AbkHostIdentityFiles {
    param([string]$Directory)
    foreach ($file in @(Get-ChildItem -LiteralPath $Directory -Filter 'ssh_host_*_key*' -File -ErrorAction SilentlyContinue)) {
        if ($file.Name -notmatch '_key(?:\.pub)?$') { continue }
        if (-not (Test-AbkHostIdentityName $file.Name) -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Invalid SSHD host key filename or reparse point'
        }
        $file
    }
}

function Read-AbkHostIdentityManifest {
    param([string]$Store)
    $manifestPath = Join-Path $Store 'identity.json'
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) { throw 'SSHD identity archive is incomplete: identity.json is missing' }
    foreach ($item in (Get-Item -LiteralPath $Store), (Get-Item -LiteralPath $manifestPath)) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'SSHD identity reparse point refused' }
    }
    $manifest = [IO.File]::ReadAllText($manifestPath) | ConvertFrom-Json
    $files = @($manifest.Files)
    if ($manifest.Version -ne 1 -or $files.Count -lt 2) { throw 'Invalid SSHD identity manifest' }
    $seen = @{}
    foreach ($entry in $files) {
        if (-not (Test-AbkHostIdentityName $entry.Name) -or $seen.ContainsKey($entry.Name)) { throw 'Invalid or duplicate SSHD identity filename' }
        $seen[$entry.Name] = $true
        $file = Join-Path $Store $entry.Name
        if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw ('SSHD identity archive is incomplete: ' + $entry.Name) }
        $item = Get-Item -LiteralPath $file
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $item.Length -eq 0 -or
            (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $entry.Sha256) {
            throw ('SSHD identity archive is damaged: ' + $entry.Name)
        }
    }
    foreach ($entry in $files) {
        $peer = if ($entry.Name.EndsWith('.pub')) { $entry.Name.Substring(0,$entry.Name.Length-4) } else { $entry.Name + '.pub' }
        if (-not $seen.ContainsKey($peer)) { throw ('Incomplete SSHD host key pair: ' + $entry.Name) }
    }
    foreach ($file in @(Get-AbkHostIdentityFiles $Store)) {
        if (-not $seen.ContainsKey($file.Name)) { throw ('Unlisted SSHD host key in archive: ' + $file.Name) }
    }
    return $manifest
}

function Get-AbkSshdPath {
    # Read the service registration directly, including under the packaged PowerShell.
    $service = Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Services\sshd' -Name ImagePath -ErrorAction SilentlyContinue
    if ($service) {
        $image = [Environment]::ExpandEnvironmentVariables([string]$service.ImagePath)
        $match = [regex]::Match($image, '^"?(.+?sshd\.exe)"?(?:\s|$)', 'IgnoreCase')
        if (-not $match.Success -or -not (Test-Path -LiteralPath $match.Groups[1].Value -PathType Leaf)) {
            throw 'Cannot find the executable registered for the sshd service'
        }
        return $match.Groups[1].Value
    }
    if ($env:SystemRoot) {
        $installed = Join-Path $env:SystemRoot 'System32\OpenSSH\sshd.exe'
        if (Test-Path -LiteralPath $installed -PathType Leaf) { return $installed }
    }
    return ''
}

function Test-AbkHostIdentityPairs {
    param([string]$Directory, [string[]]$Names, [string]$DataRoot, [string]$SshdPath)
    $keygen = if ($SshdPath) { Join-Path (Split-Path -Parent $SshdPath) 'ssh-keygen.exe' }
    else { (Resolve-AbkOpenSsh -DataRoot $DataRoot -Require ssh-keygen).Keygen }
    if (-not (Test-Path -LiteralPath $keygen -PathType Leaf)) { throw 'The target sshd installation is missing its companion ssh-keygen' }
    foreach ($name in $Names) {
        $private = Join-Path $Directory $name
        $pair = Test-AbkKeyPair $private ($private + '.pub') $keygen -Unencrypted
        if (-not $pair.Ok) { throw ('SSHD pair {0}: {1}' -f $name, $pair.Issue) }
        $pair.Type
    }
}

function Assert-AbkSshdAcceptsIdentity {
    param([string]$SshdPath, [string]$Stage, [string[]]$Keys, [string[]]$Types)
    if (-not $SshdPath) {
        if (@($Types | Where-Object { $_ -notmatch '^(ssh-rsa|ssh-ed25519|ecdsa-sha2-nistp(?:256|384|521))$' }).Count) {
            throw 'Install a compatible sshd before applying the saved host key algorithm'
        }
        # The Windows bootstrap restores legacy keys before installing/enabling sshd.
        return
    }
    $config = Join-Path $Stage 'sshd-check.conf'
    $signatures = @($Types | ForEach-Object { if ($_ -eq 'ssh-rsa') { 'rsa-sha2-512'; 'rsa-sha2-256' } else { $_ } } | Select-Object -Unique)
    $lines = @('HostKeyAlgorithms ' + ($signatures -join ','))
    foreach ($key in $Keys) { $lines += 'HostKey "' + (Join-Path $Stage $key).Replace('\','/') + '"' }
    [IO.File]::WriteAllLines($config,$lines,[Text.UTF8Encoding]::new($false))
    try {
        $answer = Invoke-AbkOpenSshLocal $SshdPath @('-t','-f',$config) 15
        if ($answer.Code -ne 0) { throw 'Target sshd refused the staged host identity or signature algorithm' }
    } finally { [IO.File]::Delete($config) }
}

function Restore-AbkSshHostIdentity {
    param([Parameter(Mandatory)][string]$DataRoot, [string]$SshDirectory = (Join-Path $env:ProgramData 'ssh'),
        [switch]$Replace, [string]$Backup, [string]$SshdPath)
    $store = Join-Path $DataRoot 'Tunnel\SSHD'
    if (-not (Test-Path -LiteralPath $store)) { return 'not-saved' }
    if (-not $PSBoundParameters.ContainsKey('SshDirectory') -and -not $SshdPath) { $SshdPath = Get-AbkSshdPath }
    $manifest = Read-AbkHostIdentityManifest -Store $store
    # Reclaim the validated archive's ACL after a Windows reinstall changed the user's SID.
    Protect-AbkHostIdentityFile -Path $store -Archive -Directory
    foreach ($file in @(Get-ChildItem -LiteralPath $store -File)) { Protect-AbkHostIdentityFile -Path $file.FullName -Archive }

    $savedNames = @($manifest.Files | ForEach-Object { $_.Name })
    $keys = @($savedNames | Where-Object { -not $_.EndsWith('.pub') })
    $types = @(Test-AbkHostIdentityPairs $store $keys $DataRoot $SshdPath)
    $changes = @()
    $conflicts = @()
    foreach ($entry in $manifest.Files) {
        $name = $entry.Name
        $target = Join-Path $SshDirectory $name
        if (-not (Test-Path -LiteralPath $target)) { $changes += $name; continue }
        $item = Get-Item -LiteralPath $target
        if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Unsafe live SSHD host key path' }
        if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $entry.Sha256) {
            if (-not $Replace) { throw ('SSHD identity conflict; existing and saved keys preserved: ' + $name) }
            $conflicts += $name
            $changes += $name
        }
    }
    $liveFiles = @(Get-AbkHostIdentityFiles $SshDirectory)
    foreach ($file in $liveFiles) {
        if ($file.Name -notin $savedNames) {
            if (-not $Replace) { throw ('SSHD identity conflict: live key absent from archive: ' + $file.Name) }
            $conflicts += $file.Name
        }
    }
    if (-not $changes.Count -and -not $conflicts.Count) {
        foreach ($name in $savedNames) { Protect-AbkHostIdentityFile -Path (Join-Path $SshDirectory $name) }
        return 'verified'
    }
    if ($conflicts.Count -and -not $Backup) { throw 'SSHD identity replace needs a backup folder' }

    $stage = Join-Path $SshDirectory ('.abk-identity-' + [guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($stage)
    $stageOld = Join-Path $stage 'previous'
    $oldMoved = @()
    $newMoved = @()
    $cleanup = $true
    try {
        Protect-AbkHostIdentityFile -Path $stage -Archive -Directory
        foreach ($entry in $manifest.Files) {
            $staged = Join-Path $stage $entry.Name
            [IO.File]::Copy((Join-Path $store $entry.Name),$staged)
            if ((Get-FileHash -LiteralPath $staged).Hash -ne $entry.Sha256) { throw 'SSHD archive changed while preparing restore' }
            Protect-AbkHostIdentityFile -Path $staged
        }
        # Check the exact binaries and bytes before moving any live key.
        Assert-AbkSshdAcceptsIdentity $SshdPath $stage $keys $types
        if ($conflicts.Count) {
            $kept = Join-Path $Backup 'ProgramData-ssh'
            [void][IO.Directory]::CreateDirectory($kept)
            Protect-AbkHostIdentityFile -Path $kept -Archive -Directory
            [void][IO.Directory]::CreateDirectory($stageOld)
            # Keep the entire previous identity independently restorable, even
            # when only one half of a pair disagrees with DATA.
            foreach ($file in $liveFiles) {
                $copy = Join-Path $kept $file.Name
                if (-not [IO.File]::Exists($copy)) { [IO.File]::Copy($file.FullName,$copy) }
                if (((Get-Item -LiteralPath $copy).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                    (Get-FileHash -LiteralPath $file.FullName).Hash -ne (Get-FileHash -LiteralPath $copy).Hash) {
                    throw 'SSHD rollback copy differs from live identity'
                }
            }
            foreach ($name in $conflicts) {
                [IO.File]::Move((Join-Path $SshDirectory $name),(Join-Path $stageOld $name))
                $oldMoved += $name
            }
        }
        foreach ($name in $changes) {
            [IO.File]::Move((Join-Path $stage $name),(Join-Path $SshDirectory $name))
            $newMoved += $name
        }
    } catch {
        $failure = $_
        try {
            foreach ($name in $newMoved) { [IO.File]::Move((Join-Path $SshDirectory $name),(Join-Path $stage $name)) }
            foreach ($name in $oldMoved) { [IO.File]::Move((Join-Path $stageOld $name),(Join-Path $SshDirectory $name)) }
        } catch {
            $cleanup = $false
            throw ('SSHD rollback needs recovery from ' + $stage)
        }
        throw $failure
    } finally {
        if ($cleanup) {
            foreach ($name in $savedNames) { [IO.File]::Delete((Join-Path $stage $name)) }
            if ([IO.Directory]::Exists($stageOld)) {
                foreach ($name in $oldMoved) { [IO.File]::Delete((Join-Path $stageOld $name)) }
                [IO.Directory]::Delete($stageOld)
            }
            [IO.Directory]::Delete($stage)
        }
    }
    if ($conflicts.Count) { return 'replaced' }
    return 'restored'
}

function Save-AbkSshHostIdentity {
    param([Parameter(Mandatory)][string]$DataRoot, [string]$SshDirectory = (Join-Path $env:ProgramData 'ssh'))
    $store = Join-Path $DataRoot 'Tunnel\SSHD'
    $sshd = if (-not $PSBoundParameters.ContainsKey('SshDirectory')) { Get-AbkSshdPath } else { '' }
    if (Test-Path -LiteralPath $store) {
        # Verify live identity against the immutable archive, including a complete pair.
        foreach ($entry in (Read-AbkHostIdentityManifest $store).Files) {
            $file = Join-Path $SshDirectory $entry.Name
            if (-not [IO.File]::Exists($file) -or (Get-FileHash -LiteralPath $file).Hash -ne $entry.Sha256) {
                throw ('SSHD identity conflict; existing and saved keys preserved: ' + $entry.Name)
            }
        }
        $null = Restore-AbkSshHostIdentity -DataRoot $DataRoot -SshDirectory $SshDirectory -SshdPath $sshd
        return 'verified'
    }
    $files = @(Get-AbkHostIdentityFiles $SshDirectory)
    if (-not $files.Count) { throw 'SSHD produced no host keys; identity was not saved' }
    $stage = Join-Path $DataRoot ('Tunnel\SSHD.pending-' + [guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($stage)
    try {
        Protect-AbkHostIdentityFile -Path $stage -Archive -Directory
        $entries = @()
        foreach ($file in $files) {
            $target = Join-Path $stage $file.Name
            [IO.File]::Copy($file.FullName,$target)
            Protect-AbkHostIdentityFile -Path $target -Archive
            $entries += @{ Name = $file.Name; Sha256 = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash }
        }
        $manifest = @{ Version = 1; SavedComputer = $env:COMPUTERNAME; Files = $entries } | ConvertTo-Json -Depth 4
        [IO.File]::WriteAllText((Join-Path $stage 'identity.json'),$manifest,[Text.UTF8Encoding]::new($false))
        $null = Read-AbkHostIdentityManifest -Store $stage
        $null = Test-AbkHostIdentityPairs $stage @($entries.Name | Where-Object { -not $_.EndsWith('.pub') }) $DataRoot $sshd
        [IO.Directory]::Move($stage,$store)
    } finally {
        if ([IO.Directory]::Exists($stage)) {
            try {
                foreach ($file in @(Get-ChildItem -LiteralPath $stage -File)) { Remove-Item -LiteralPath $file.FullName -Force -ErrorAction Stop }
                [IO.Directory]::Delete($stage)
            } catch { Write-Warning ('Cannot clean up protected SSHD archive staging area: ' + $stage) }
        }
    }
    return 'saved'
}
