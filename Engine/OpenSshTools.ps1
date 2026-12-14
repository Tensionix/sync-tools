# Resolve a Windows OpenSSH installation without consulting SSH configuration or the network.
function ConvertTo-AbkNativeArgument {
    param([AllowEmptyString()][string]$Value)
    '"' + ([regex]::Replace([regex]::Replace($Value, '(\\*)"', '$1$1\"'), '(\\+)$', '$1$1')) + '"'
}

function Invoke-AbkOpenSshLocal {
    param([string]$File, [string[]]$Arguments, [int]$TimeoutSeconds = 5, [string]$WorkingDirectory = '')
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = $File
    if ($WorkingDirectory) { $info.WorkingDirectory = $WorkingDirectory }
    $info.Arguments = ($Arguments | ForEach-Object { ConvertTo-AbkNativeArgument $_ }) -join ' '
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.StandardOutputEncoding = [Text.Encoding]::UTF8
    $info.StandardErrorEncoding = [Text.Encoding]::UTF8
    $process = [Diagnostics.Process]::Start($info)
    try {
        $process.StandardInput.Close()
        $out = $process.StandardOutput.ReadToEndAsync()
        $err = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
            try { $process.Kill() } catch { }
            return [pscustomobject]@{ Code = -1; Out = ''; Err = ''; TimedOut = $true }
        }
        return [pscustomobject]@{ Code = $process.ExitCode; Out = $out.GetAwaiter().GetResult();
            Err = $err.GetAwaiter().GetResult(); TimedOut = $false }
    } finally { $process.Dispose() }
}

function Get-AbkOpenSshCapability {
    param([string]$Ssh, [string]$Query)
    $answer = Invoke-AbkOpenSshLocal -File $Ssh -Arguments @('-Q', $Query)
    if ($answer.Code -ne 0) { throw ('ssh -Q {0} failed' -f $Query) }
    $algorithms = @($answer.Out -split '\r?\n' | Where-Object { $_ -match '^[A-Za-z0-9][A-Za-z0-9_.@+-]*$' })
    if (-not $algorithms.Count) { throw ('ssh -Q {0} returned no capabilities' -f $Query) }
    $algorithms
}

function Get-AbkOpenSshCandidates {
    $folders = @($env:ProgramW6432, $env:ProgramFiles, ${env:ProgramFiles(x86)}) | Where-Object { $_ } | Select-Object -Unique
    foreach ($folder in $folders) {
        Join-Path $folder 'OpenSSH\ssh.exe'
        Join-Path $folder 'OpenSSH-Win64\ssh.exe'
    }
    foreach ($cmd in @(Get-Command ssh.exe -CommandType Application -All -ErrorAction SilentlyContinue)) {
        $cmd.Source
    }
    if ($env:SystemRoot) { Join-Path $env:SystemRoot 'System32\OpenSSH\ssh.exe' }
}

function Resolve-AbkOpenSsh {
    param(
        [string]$DataRoot = '',
        [ValidateSet('ssh-keygen','ssh-keyscan','sftp')][string[]]$Require = @(),
        [switch]$RequireHybridKex
    )
    $configured = ''
    if ($DataRoot) {
        $path = Join-Path $DataRoot 'config\openssh.json'
        if (Test-Path -LiteralPath $path) {
            try { $settings = [IO.File]::ReadAllText($path) | ConvertFrom-Json }
            catch { throw 'DATA/config/openssh.json cannot be read' }
            if ($settings.clientDirectory -isnot [string] -or -not $settings.clientDirectory.Trim()) {
                throw 'DATA/config/openssh.json must contain clientDirectory'
            }
            $directory = $settings.clientDirectory
            if (-not [IO.Path]::IsPathRooted($directory)) { $directory = Join-Path $DataRoot $directory }
            $configured = [IO.Path]::GetFullPath((Join-Path $directory 'ssh.exe'))
            if (-not (Test-Path -LiteralPath $configured -PathType Leaf)) { throw 'Configured OpenSSH directory has no ssh.exe' }
        }
    }
    $candidates = if ($configured) { @($configured) } else { @(Get-AbkOpenSshCandidates) }
    $seen = @{}
    $working = @()
    $rejected = @()
    foreach ($path in $candidates) {
        if (-not $path -or -not (Test-Path -LiteralPath $path -PathType Leaf)) { continue }
        $file = Get-Item -LiteralPath $path
        if ($seen.ContainsKey($file.FullName)) { continue }
        $seen[$file.FullName] = $true
        try {
            if ($file.FullName -match '(?i)[\\/](?:WindowsApps|cygwin\d*|msys\d*)[\\/]|[\\/]usr[\\/]bin[\\/]') {
                throw 'Not a native Windows OpenSSH installation'
            }
            $banner = Invoke-AbkOpenSshLocal -File $file.FullName -Arguments @('-V')
            $match = [regex]::Match(($banner.Out + ' ' + $banner.Err), '\bOpenSSH_for_Windows_(\d+(?:\.\d+){1,2})(?:p(\d+))?')
            if ($banner.Code -ne 0 -or -not $match.Success) { throw 'Cannot determine a native OpenSSH version from ssh -V' }
            $kex = @(Get-AbkOpenSshCapability -Ssh $file.FullName -Query 'kex')
            $hybrid = @('mlkem768x25519-sha256','sntrup761x25519-sha512','sntrup761x25519-sha512@openssh.com' |
                Where-Object { $_ -cin $kex })
            if ($RequireHybridKex -and -not $hybrid.Count) { throw 'No supported hybrid KEX' }
            $companions = @{}
            foreach ($tool in 'ssh-keygen','ssh-keyscan','sftp') {
                $sibling = Join-Path $file.DirectoryName ($tool + '.exe')
                if (Test-Path -LiteralPath $sibling -PathType Leaf) { $companions[$tool] = $sibling }
                elseif ($tool -in $Require) { throw ('Missing companion {0}.exe in the same installation' -f $tool) }
            }
            $working += [pscustomobject]@{
                Ssh = $file.FullName; Directory = $file.DirectoryName; Version = $match.Value;
                Keygen = $companions['ssh-keygen']; Keyscan = $companions['ssh-keyscan']; Sftp = $companions['sftp'];
                Kex = $kex; HybridKex = $hybrid; MissingCompanions = @('ssh-keygen','ssh-keyscan','sftp' | Where-Object { -not $companions.ContainsKey($_) });
                VersionOrder = [version]$match.Groups[1].Value; PatchOrder = [int]$match.Groups[2].Value;
                FileModifiedUtc = $file.LastWriteTimeUtc; FileLength = $file.Length
            }
        } catch { $rejected += ('{0}: {1}' -f $file.FullName, $_.Exception.Message) }
    }
    if (-not $working.Count) {
        $why = if ($rejected.Count) { $rejected -join ' | ' } else { 'ssh.exe was not found' }
        throw ('No suitable Windows OpenSSH installation. ' + $why)
    }
    # Inspect the binaries on every selection, so replacing one or changing PATH takes effect.
    $selected = $working | Sort-Object -Property @{ Expression = { [bool]$_.HybridKex.Count }; Descending = $true },
        @{ Expression = 'VersionOrder'; Descending = $true }, @{ Expression = 'PatchOrder'; Descending = $true }, Ssh |
        Select-Object -First 1
    $selected | Add-Member -NotePropertyName Rejected -NotePropertyValue @($rejected)
    return $selected
}
