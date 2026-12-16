# Chat entry point. No parameter binding, wildcard expansion or command evaluation.
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$App = Split-Path -Parent $PSScriptRoot
$reply = [ordered]@{ok=$false; operation='help'; machine=[Environment]::MachineName}
$json = $args -contains '--json'
$flags = @{}
$paths = @()
$chosen = ''
$exitCode = 1

function Stop-Agent([string]$reason, [int]$code=2) {
    $script:reply.error = $reason
    $script:exitCode = $code
    throw 'Command refused'
}

function Test-Usage([int]$count, [string[]]$allowed=@()) {
    if ($paths.Count -ne $count) { Stop-Agent 'invalid_arguments' }
    foreach ($flag in $flags.Keys) {
        if ($flag -notin $allowed) { Stop-Agent 'unsupported_option' }
    }
}

# Capture both streams without deadlocks. Never forward a child's command line, log or stderr.
function Invoke-Tool([string]$exe, [string[]]$arguments, [int]$seconds=120) {
    $info = [Diagnostics.ProcessStartInfo]::new($exe)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.WorkingDirectory = $App
    $info.RedirectStandardOutput = $info.RedirectStandardError = $info.RedirectStandardInput = $true
    $info.StandardOutputEncoding = $info.StandardErrorEncoding = [Text.Encoding]::UTF8
    foreach ($arg in $arguments) { $info.ArgumentList.Add($arg) }
    foreach ($key in @($info.Environment.Keys)) {
        if ($key -like 'RCLONE_*' -or $key -like 'AWS_*') { [void]$info.Environment.Remove($key) }
    }
    foreach ($key in $environment.Keys) { $info.Environment[$key] = $environment[$key] }
    $info.Environment['GIT_TERMINAL_PROMPT'] = '0'
    $info.Environment['GIT_OPTIONAL_LOCKS'] = '0'
    $proc = [Diagnostics.Process]::Start($info)
    try {
        $proc.StandardInput.Close()
        $out = $proc.StandardOutput.ReadToEndAsync()
        $err = $proc.StandardError.ReadToEndAsync()
        if ($seconds -eq 0) { $proc.WaitForExit() }
        elseif (!$proc.WaitForExit($seconds * 1000)) {
            $proc.Kill($true)
            Stop-Agent 'timeout' 1
        }
        $stdout = $out.GetAwaiter().GetResult()
        $stderr = $err.GetAwaiter().GetResult()
        if ($proc.ExitCode -ne 0) {
            $reply.toolExit = $proc.ExitCode
            $reason = switch -Regex ($stderr + $stdout) {
                'Unknown -Only folders' { 'unknown_project'; break }
                'AccessDenied|Forbidden|permission denied|unauthorized' { 'access_denied'; break }
                'no such host|could not resolve|name resolution' { 'dns_failed'; break }
                'timed out|timeout|connection refused|unreachable' { 'route_unavailable'; break }
                'host key verification failed' { 'host_key_failed'; break }
                'immutable' { 'conflict'; break }
                'file not found|directory not found|no such file' { 'not_found'; break }
                default { 'tool_failed' }
            }
            Stop-Agent $reason 1
        }
        return $stdout
    } finally { $proc.Dispose() }
}

function Invoke-Transport([string[]]$arguments, [int]$seconds=120) {
    if (!$state.rclone) { Stop-Agent 'rclone_missing' 1 }
    $standard = @('--ask-password=false','--contimeout','10s','--timeout','60s','--retries','2','--low-level-retries','3','--stats','0')
    Invoke-Tool $binary ($baseArgs + $standard + $arguments) $seconds
}

function Get-Transports {
    if (!$state.config) { Stop-Agent 'transport_config_missing' 1 }
    $result = @{}
    $listing = Invoke-Transport @('listremotes','--long')
    foreach ($line in ($listing -split '\r?\n')) {
        if ($line -match '^([a-zA-Z0-9_-]{2,}):\s+(\w+)\s*$') {
            if ($Matches[2] -eq 'sftp' -or ($Matches[1] -ceq 'r2' -and $Matches[2] -eq 's3')) {
                $result[$Matches[1]] = $Matches[2]
            }
        }
    }
    return $result
}

function Assert-R2 {
    if (!$state.r2Credentials) { Stop-Agent 'r2_credentials_missing' 1 }
}

function Get-LocalPath([string]$value) {
    if ($value -notmatch '^[a-z]:[\\/]' -or $value.Substring(2) -match '[:*?"<>|\x00-\x1f]') { Stop-Agent 'absolute_path_required' }
    $item = [IO.Path]::GetFullPath($value).TrimEnd('\')
    if ($item.Length -le 2) { Stop-Agent 'drive_root_refused' }
    for ($cursor=$item; $cursor.Length -gt 3; $cursor=[IO.Path]::GetDirectoryName($cursor)) {
        if ([IO.Path]::GetFileName($cursor) -match '[. ]$|^(con|nul|aux|prn|com\d|lpt\d)(\.|$)') { Stop-Agent 'invalid_path' }
        if ([IO.Path]::Exists($cursor) -and ([IO.File]::GetAttributes($cursor) -band [IO.FileAttributes]::ReparsePoint)) {
            Stop-Agent 'link_refused'
        }
    }
    return $item
}

function Test-Overlap([string]$left,[string]$right) {
    $a = $left.TrimEnd('/','\').Replace('\','/') + '/'
    $b = $right.TrimEnd('/','\').Replace('\','/') + '/'
    return $a.StartsWith($b,[StringComparison]::OrdinalIgnoreCase) -or $b.StartsWith($a,[StringComparison]::OrdinalIgnoreCase)
}

function Resolve-Endpoint([string]$value, [switch]$parent) {
    if ($value.StartsWith('@')) {
        $name = $value.Substring(1)
        if (!$aliases.Contains($name)) { Stop-Agent 'unknown_alias' }
        $value = $aliases[$name]
    }
    if ($value -match '(^|[\\/])\.\.?([\\/]|$)|[\x00-\x1f]') { Stop-Agent 'invalid_path' }
    if ($value -match '^([a-z0-9_-]{2,}):(.*)$') {
        $remote = $Matches[1]
        $tail = $Matches[2].TrimEnd('/')
        if ($remote -cnotin $transports.Keys) { Stop-Agent 'unknown_remote' }
        if ($tail -match '[\\*?"<>|]|//|:(?!/)' -or ($tail.Contains(':') -and $tail -notmatch '^/?[a-z]:/[^:]+$')) { Stop-Agent 'invalid_remote_path' }
        if ($remote -eq 'r2' -and $tail -cnotmatch '^[a-z0-9][a-z0-9-]{1,61}[a-z0-9](/.+)?$') { Stop-Agent 'invalid_bucket' }
        if ($remote -eq 'r2') { Assert-R2 }
        if (!$tail -and $value.EndsWith('/')) { $tail = '/' }
        return @{path=$remote+':'+$tail; remote=$remote; tail=$tail}
    }
    if ($parent -and $value -match '^[a-z]:[\\/]$') {
        return @{path=$value.Substring(0,2); remote=''; tail=$value}
    }
    $local = Get-LocalPath $value
    if ((Test-Overlap $local $Data) -or (Test-Overlap $local $App)) { Stop-Agent 'protected_path' }
    return @{path=$local; remote=''; tail=$local}
}

# Do not let a nested junction redirect writes, or silently omit linked source files.
function Test-Tree([string]$path) {
    if (![IO.Directory]::Exists($path)) { return }
    foreach ($entry in [IO.Directory]::EnumerateFileSystemEntries($path,'*',[IO.SearchOption]::AllDirectories)) {
        if ([IO.File]::GetAttributes($entry) -band [IO.FileAttributes]::ReparsePoint) { Stop-Agent 'link_refused' }
    }
}


function Get-Listing([string]$path, [switch]$probe) {
    $reply.stage = 'list'
    $raw = Invoke-Transport @('lsjson',$path,'--no-mimetype','--no-modtime','--max-depth','1') 45
    $rows = ConvertFrom-Json -InputObject $raw -NoEnumerate
    if ($rows -isnot [array]) { Stop-Agent 'invalid_listing' 1 }
    if ($probe) { $reply.reachable = $true; return }
    $reply.count = $rows.Count
    $reply.entries = @($rows | Select-Object -First 200 -Property Name,IsDir,Size)
    $reply.truncated = $rows.Count -gt 200
}

function Test-Content([string]$from, [string]$to, [bool]$folder) {
    $reply.stage = 'verify_content'
    if ($folder) {
        $null = Invoke-Transport @('check',$from,$to,'--one-way','--download') 0
    } else {
        $digests = foreach ($file in $from,$to) {
            $line = Invoke-Transport @('hashsum','SHA-256',$file,'--download') 0
            if ($line -notmatch '\A([0-9a-f]{64})\s+.+\r?\n?\z') { Stop-Agent 'hash_unavailable' 1 }
            $Matches[1]
        }
        if ($digests[0] -ne $digests[1]) { Stop-Agent 'content_mismatch' 1 }
        $reply.sha256 = $digests[0]
    }
    $reply.verified = $true
}

# Match the GUI's drive-root check. An absent provider ID still permits the
# normal plan comparison, but losing a previously reported ID is a conflict.
function Get-DriveIdentity($endpoint) {
    if (!$endpoint.remote -or $endpoint.remote -eq 'r2' -or $endpoint.tail -notmatch '^(/?[a-z]:/)') { return }
    $root = $endpoint.remote + ':' + $Matches[1]
    $rootStat = (Invoke-Transport @('lsjson',$root,'--stat','--no-mimetype','--no-modtime') 15) | ConvertFrom-Json
    if ($rootStat.IsDir -isnot [bool] -or !$rootStat.IsDir -or
        ($null -ne $rootStat.ID -and $rootStat.ID -isnot [string])) { Stop-Agent 'conflict' 3 }
    if (![string]::IsNullOrWhiteSpace($rootStat.ID)) { return $rootStat.ID }
}

function Invoke-Transfer {
    $compare = $reply.operation -eq 'compare'
    if ($compare) { Test-Usage 2 } else { Test-Usage 2 @('--dry-run','--overwrite') }
    $src = Resolve-Endpoint $paths[0]
    $dst = Resolve-Endpoint $paths[1] -parent
    if ($src.remote -and $dst.remote) { Stop-Agent 'one_local_side_required' }
    if ($reply.operation -eq 'r2 upload' -and $dst.remote -ne 'r2') { Stop-Agent 'r2_destination_required' }
    if ($reply.operation -eq 'r2 download' -and $src.remote -ne 'r2') { Stop-Agent 'r2_source_required' }
    if (($src.remote -eq 'r2' -and !$src.tail.Contains('/')) -or
        ($dst.remote -eq 'r2' -and !$dst.tail.Contains('/')) -or
        ($src.remote -and !$src.tail.Trim('/')) -or ($dst.remote -and !$dst.tail.Trim('/'))) { Stop-Agent 'remote_root_refused' }
    $leaf = ($src.tail -split '[/\\]')[-1]
    $from = $src.path
    $to = $dst.path + '/' + $leaf
    if (!$dst.remote) {
        $to = Get-LocalPath $to
        if ((Test-Overlap $to $App) -or (Test-Overlap $to $Data)) { Stop-Agent 'protected_path' }
        if ([IO.File]::Exists($dst.path)) { Stop-Agent 'destination_must_be_directory' }
        Test-Tree $to
    }
    if (Test-Overlap $from $to) { Stop-Agent 'overlapping_paths' }
    $reply.source = $from
    $reply.destination = $to
    $reply.stage = 'source'
    $remoteSide = if ($src.remote) { $src } else { $dst }
    $driveId = Get-DriveIdentity $remoteSide
    if (!$src.remote) {
        if (![IO.Path]::Exists($from)) { Stop-Agent 'source_missing' }
        $folder = [IO.Directory]::Exists($from)
        Test-Tree $from
    } else {
        $entry = (Invoke-Transport @('lsjson','--stat',$from,'--no-mimetype')) | ConvertFrom-Json
        if ($entry.IsDir -isnot [bool]) { Stop-Agent 'invalid_source' 1 }
        $folder = $entry.IsDir
    }
    if (!$dst.remote -and [IO.Path]::Exists($to) -and [IO.Directory]::Exists($to) -ne $folder) {
        Stop-Agent 'type_conflict'
    }
    $verb = if ($folder) { 'copy' } else { 'copyto' }
    $operation = @($verb,$from,$to,'--checksum','--no-update-modtime','--no-update-dir-modtime','--combined','-')
    $reply.stage = 'preview'
    $log = Invoke-Transport ($operation + '--dry-run') 0
    $counts = [ordered]@{new=0; changed=0; unchanged=0; extra=0}
    foreach ($line in ($log -split '\r?\n')) {
        if (!$line) { continue }
        switch ($line[0]) {
            '+' { $counts.new++ }
            '*' { $counts.changed++ }
            '=' { $counts.unchanged++ }
            '-' { $counts.extra++ }
            default { Stop-Agent 'invalid_preview' 1 }
        }
    }
    $reply.plan = $counts
    $reply.overwrite = [bool]$flags['--overwrite']
    $reply.wouldBlock = $counts.changed -gt 0 -and !$reply.overwrite
    if ($compare) {
        $reply.matches = ($counts.changed + $counts.new) -eq 0
        if ($reply.matches) { Test-Content $from $to $folder }
        return
    }
    if ($flags['--dry-run']) { $reply.dryRun = $true; return }
    if ($reply.wouldBlock) { Stop-Agent 'conflict' 3 }
    # Parallel listings are unordered. Compare actions and literal names, not just totals.
    $again = Invoke-Transport ($operation + '--dry-run') 0
    if ($log -cne $again) {
        [string[]]$expected = $log -split '\r?\n'
        [string[]]$current = $again -split '\r?\n'
        [Array]::Sort($expected, [StringComparer]::Ordinal)
        [Array]::Sort($current, [StringComparer]::Ordinal)
        if (![Linq.Enumerable]::SequenceEqual($expected, $current, [StringComparer]::Ordinal)) {
            Stop-Agent 'conflict' 3
        }
    }
    if ($driveId -cne (Get-DriveIdentity $remoteSide)) { Stop-Agent 'conflict' 3 }
    # Revalidate local parents and descendants after the last remote read.
    if (!$src.remote) {
        $null = Get-LocalPath $from
        if (![IO.Path]::Exists($from) -or [IO.Directory]::Exists($from) -ne $folder) { Stop-Agent 'conflict' 3 }
        Test-Tree $from
    }
    if (!$dst.remote) {
        $null = Get-LocalPath $to
        if ([IO.File]::Exists($dst.path) -or ([IO.Path]::Exists($to) -and [IO.Directory]::Exists($to) -ne $folder)) {
            Stop-Agent 'type_conflict'
        }
        Test-Tree $to
    }
    if (!$reply.overwrite) { $operation += @('--immutable','--ignore-existing') }
    else {
        # A multipart object may have no common hash. Force explicit replacements even at equal size.
        $operation = @($verb,$from,$to,'--ignore-times','--no-update-dir-modtime')
    }
    if ($folder -and $dst.remote -ne 'r2') { $operation += '--create-empty-src-dirs' }
    $reply.stage = 'transfer'
    $reply.writeStarted = $true
    $null = Invoke-Transport $operation 0
    Test-Content $from $to $folder
}

function Read-Catalog {
    $reply.stage = 'catalog'
    $path = Get-LocalPath (Join-Path $Data 'BACKUP-CATALOG.json')
    if (![IO.File]::Exists($path)) { Stop-Agent 'catalog_missing' 1 }
    $catalog = [IO.File]::ReadAllText($path) | ConvertFrom-Json -AsHashtable -DateKind String
    if ($catalog.version -ne 2 -or $catalog.status -ne 'verified' -or
        $catalog.snapshot.sha256 -notmatch '^[a-f0-9]{64}$' -or !$catalog.snapshot.payloads.Count) {
        Stop-Agent 'invalid_catalog' 1
    }
    $reply.catalog = [ordered]@{
        createdAt=$catalog.createdAt; selected=$catalog.selected; mirrorsInstalled=$catalog.mirrorsInstalled
        repositories=$catalog.mirrors.Count; projects=$catalog.projects.Count
        payloads=$catalog.snapshot.payloads.Count; operationalFiles=$catalog.snapshot.operationalFiles
    }
    return $catalog
}

function Get-CheckedFile([string]$base,[string]$name) {
    if (!$name -or $name -match '(^|[/\\])\.\.?([/\\]|$)|^[/\\]|:') { Stop-Agent 'unsafe_catalog_path' }
    $path = Get-LocalPath ([IO.Path]::Combine($base,$name))
    if (!$path.StartsWith($base+'\',[StringComparison]::OrdinalIgnoreCase)) { Stop-Agent 'unsafe_catalog_path' }
    return $path
}

function Test-Digest([string]$path,[string]$digest) {
    if ($digest -notmatch '^[a-f0-9]{64}$' -or ![IO.File]::Exists($path) -or
        (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $digest) { Stop-Agent 'checksum_failed' 1 }
}

function Test-Mirror($entry) {
    $tree = Get-CheckedFile $Data 'Forgejo Mirror'
    $repo = Get-CheckedFile $tree $entry.repository
    if (![IO.Directory]::Exists($repo)) { $repo = Get-CheckedFile $tree ([IO.Path]::GetFileName($entry.repository)) }
    if (![IO.File]::Exists((Get-CheckedFile $repo 'HEAD'))) { Stop-Agent 'mirror_missing' 1 }
    $options = @('--no-optional-locks','-c','core.hooksPath=','--git-dir',$repo)
    $refs = Invoke-Tool 'git.exe' ($options + @('for-each-ref','--format=%(objectname) %(refname)'))
    $actual = ($refs.Trim() -split '\r?\n' | Sort-Object -CaseSensitive) -join '|'
    $expected = ($entry.refs | ForEach-Object { $_.oid + ' ' + $_.ref } | Sort-Object -CaseSensitive) -join '|'
    if ($actual -cne $expected) { Stop-Agent 'mirror_refs_mismatch' 1 }
    $null = Invoke-Tool 'git.exe' ($options + @('fsck','--full')) 0
    if ($entry.head) {
        $head = Invoke-Tool 'git.exe' ($options + @('rev-parse','--verify','HEAD'))
        if ($head.Trim() -ne $entry.head) { Stop-Agent 'mirror_head_mismatch' 1 }
    }
}

function Test-Catalog($catalog) {
    $reply.stage = 'archive'
    $hash = $catalog.snapshot.sha256
    $stamp = $hash.Substring(0,16)
    $snap = Get-CheckedFile $Data 'Snapshots'
    Test-Digest (Get-CheckedFile $snap "audion-main-server-recovery-$stamp.tar.gz") $hash
    $payload = Get-CheckedFile $snap "Recovery-$stamp\payload"
    $reply.stage = 'payload'
    foreach ($name in $catalog.snapshot.payloads.Keys) {
        $proof = $catalog.snapshot.payloads[$name]
        $path = Get-CheckedFile $payload $name
        Test-Digest $path $proof.sha256
        if ([IO.FileInfo]::new($path).Length -ne $proof.bytes) { Stop-Agent 'size_mismatch' 1 }
    }
    $reply.stage = 'projects'
    $published = 0
    $heads = 0
    foreach ($project in $catalog.projects) {
        $dir = Get-CheckedFile $Data $project.folder
        if (!$project.repository) { continue }
        if (![IO.Directory]::Exists((Get-CheckedFile $dir '.git'))) { Stop-Agent 'checkout_missing' 1 }
        if ($project.head) {
            $actual = Invoke-Tool 'git.exe' @('--no-optional-locks','-C',$dir,'rev-parse','--verify','HEAD')
            if ($actual.Trim() -ne $project.head) { Stop-Agent 'head_mismatch' 1 }
            $heads++
        }
        foreach ($file in $project.publications.Keys) {
            Test-Digest (Get-CheckedFile $dir $file) $project.publications[$file]
            $published++
        }
    }
    $reply.stage = 'mirrors'
    $mirrors = 0
    if ($catalog.mirrorsInstalled) {
        foreach ($entry in $catalog.mirrors) { Test-Mirror $entry; $mirrors++ }
    }
    $reply.verified = @{archiveSha256=$hash; payloads=$catalog.snapshot.payloads.Count; checkoutHeads=$heads; publications=$published; mirrors=$mirrors}
}


function Invoke-Job([string]$name,[string[]]$options,[int]$seconds) {
    $ps = Join-Path $App 'App\AudionPs.exe'
    $file = Join-Path $PSScriptRoot "Scripts\$name.ps1"
    Invoke-Tool $ps (@('-NoLogo','-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File',$file,'-Root',$Data,'-NoPause') + $options) $seconds
}

function Invoke-Library {
    $options = @()
    if ($reply.operation -eq 'sync project') {
        Test-Usage 1 @('--dry-run')
        $folder = $paths[0]
        if (!$folder.Trim() -or $folder -match '[,\\:\x00-\x1f]|^-|(^|/)\.{1,2}(/|$)|^/|/$|//|^(Forgejo Mirror|Snapshots|Repositories)$|^(config|Tunnel|Recovery|\._runtime)(/|$)' -or $folder -ne $folder.Trim()) {
            Stop-Agent 'invalid_project'
        }
        $options += @('-Only',$folder)
    } else { Test-Usage 0 @('--dry-run') }
    $reply.stage = 'inventory'
    $preview = Invoke-Job 'Sync-AudionBackup' ($options + '-WhatIf') 180
    if ($preview -notmatch '(?m)^Discovered repositories: (\d+)') { Stop-Agent 'invalid_inventory' 1 }
    $reply.repositories = [int]$Matches[1]
    if ($preview -notmatch '(?m)^Managed folders: (.+)$') { Stop-Agent 'invalid_inventory' 1 }
    $reply.folders = ConvertFrom-Json -InputObject $Matches[1] -NoEnumerate
    if ($reply.folders -isnot [array] -or ($options.Count -and
        ($reply.folders.Count -ne 1 -or $reply.folders[0] -cne $folder))) { Stop-Agent 'invalid_inventory' 1 }
    $reply.mode = 'MIR'
    $reply.replacesLocalChanges = $true
    $reply.dryRun = [bool]$flags['--dry-run']
    if ($reply.dryRun) { return }
    Assert-R2
    if (!$state.config -or !$state.rclone) { Stop-Agent 'transport_missing' 1 }
    $reply.stage = 'sync'
    $reply.writeStarted = $true
    $null = Invoke-Job 'Sync-AudionBackup' $options 0
    $written = Read-Catalog
    if ($written.selected -isnot [array] -or
        ($options.Count -and ($written.selected.Count -ne 1 -or $written.selected[0] -cne $folder -or $written.mirrorsInstalled -ne $false)) -or
        (!$options.Count -and ($written.selected.Count -ne 0 -or $written.mirrorsInstalled -ne $true))) {
        Stop-Agent 'invalid_catalog' 1
    }
}

function Invoke-Private {
    Test-Usage 1 @('--publish')
    $dir = Get-LocalPath $paths[0]
    foreach ($kind in '_archives_private_full','_archives_private_git') {
        Test-Tree (Get-LocalPath (Join-Path $dir $kind))
    }
    if (!$state.config -or !$state.rclone -or !$state.r2Credentials -or (Get-Transports).r2 -ne 's3') { Stop-Agent 'r2_setup_missing' 1 }
    $options = @('-ArchiveRoot',$dir)
    $reply.stage = 'private_preview'
    $preview = Invoke-Job 'Backup-AudionArchives' ($options + @('-Status','-ShowPlanId')) 180
    if ($preview -notmatch '(?m)^Plan ID\s+:\s+([0-9A-F]{64})\r?$') { Stop-Agent 'invalid_preview' 1 }
    $planId = $Matches[1]
    if ($preview -notmatch '(?m)^Files\s+:\s+(\d+)') { Stop-Agent 'invalid_preview' 1 }
    $reply.files = [int]$Matches[1]
    $reply.dryRun = !$flags['--publish']
    $reply.mayRemove = @()
    if ($preview -match '(?m)^May remove\s+:\s+([0-9, -]+)') { $reply.mayRemove = $Matches[1].Trim() -split ', ' }
    if ($reply.dryRun) { return }
    $reply.stage = 'private_backup'
    $reply.writeStarted = $true
    $result = Invoke-Job 'Backup-AudionArchives' ($options + @('-Publish','-ExpectedPlan',$planId)) 0
    $reply.rotationWarning = $result.Contains('[WARN]')
    $reply.removed = @([regex]::Matches($result,'(?m)^Removed\s+:\s+(\d{4}-\d\d-\d\d)') | ForEach-Object { $_.Groups[1].Value })
    $reply.verified = $result.Contains('Backup complete:')
    if (!$reply.verified) { Stop-Agent 'backup_unconfirmed' 1 }
}

function Invoke-Agent {
    if ($reply.operation -in 'help','--help') {
        Test-Usage 0
        $reply.commands = @('status','machines','diagnose [remote:]','backup status','backup verify',
            'backup private <archiveRoot> [--publish]','sync all [--dry-run]','sync project <folder> [--dry-run]',
            'r2 known','r2 buckets','r2 list <r2:bucket/prefix>','list <remote:path>',
            'r2 upload <local> <r2:bucket/parent>','r2 download <r2:bucket/item> <localParent>',
            'copy <item> <parent>','compare <item> <parent>')
        $reply.options = 'Global --json --root <DATA>. Copy/upload/download preserve the item name. Use --dry-run or --overwrite. MIR replaces managed folders. Private publish rotates old snapshots.'
        return
    }
    . (Join-Path $PSScriptRoot 'DataRoot.ps1')
    Import-Module (Join-Path $PSScriptRoot 'BackupRclone.psm1') -DisableNameChecking
    $reply.stage = 'data'
    # Leave persisted DATA validation and discovery to the same resolver as RESTORE.
    if ($chosen) { $chosen = Get-LocalPath $chosen }
    $Data = Get-LocalPath (Get-AbkDataRootPath -AppRoot $App -Root $chosen)
    if (![IO.Directory]::Exists($Data) -or (Test-Overlap $Data $App)) { Stop-Agent 'invalid_data_root' }
    $reply.dataRoot = $Data
    $binary = Join-Path $App 'Tools\rclone\rclone.exe'
    $baseArgs = @(Get-AbkRcloneArgs -AppRoot $App -DataRoot $Data)
    $environment = Get-AbkRcloneEnvironment -AppRoot $App -DataRoot $Data
    $state = [ordered]@{
        rclone=[IO.File]::Exists($binary); config=[IO.File]::Exists($baseArgs[1])
        r2Credentials=[IO.File]::Exists($environment.AWS_SHARED_CREDENTIALS_FILE)
        syncPlan=[IO.File]::Exists((Join-Path $Data 'config\mirror.json'))
        catalog=[IO.File]::Exists((Join-Path $Data 'BACKUP-CATALOG.json'))
        git=[bool](Get-Command git.exe -ErrorAction SilentlyContinue)
    }
    $aliases = @{}
    $aliasPath = Join-Path $Data 'config\agent.json'
    if ([IO.File]::Exists($aliasPath)) {
        $aliases = ([IO.File]::ReadAllText($aliasPath) | ConvertFrom-Json -AsHashtable).aliases
        if ($aliases -isnot [Collections.IDictionary]) { Stop-Agent 'invalid_aliases' }
        foreach ($key in $aliases.Keys) {
            if ($key -notmatch '^[\w-]+$' -or $aliases[$key] -isnot [string]) { Stop-Agent 'invalid_aliases' }
        }
    }
    $reply.stage = 'arguments'
    switch ($reply.operation) {
        'status' { Test-Usage 0; $reply.state=$state; $reply.aliases=@($aliases.Keys); return }
        'r2 known' {
            Test-Usage 0
            $reply.networkTested = $false
            $reply.destinations = @(foreach ($key in $aliases.Keys) {
                if ($aliases[$key] -cmatch '^r2:([a-z0-9][a-z0-9-]{1,61}[a-z0-9])(?:/.*)?$') {
                    [ordered]@{alias='@'+$key; bucket=$Matches[1]}
                }
            })
            return
        }
        'backup status' { Test-Usage 0; $null=Read-Catalog; return }
        'backup verify' { Test-Usage 0; Test-Catalog (Read-Catalog); return }
        'backup private' { Invoke-Private; return }
        {$_ -in 'sync all','sync project'} { Invoke-Library; return }
        'diagnose' {
            if ($paths.Count -gt 1) { Stop-Agent 'invalid_arguments' }
            Test-Usage $paths.Count
            $reply.state=$state
            $reply.networkTested=$false
            $reply.sshClient=[bool](Get-Command ssh.exe -ErrorAction SilentlyContinue)
            $reply.interfaces=@([Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces() |
                Where-Object { $_.OperationalStatus -eq 'Up' } | ForEach-Object { $_.NetworkInterfaceType.ToString() })
            if (!$paths.Count) { return }
        }
        {$_ -in 'machines','r2 buckets','r2 list','list','r2 upload','r2 download','copy','compare'} { break }
        default { Stop-Agent 'unknown_command' }
    }
    $reply.stage = 'transport'
    $transports = @{}
    if ($state.config) { $transports = Get-Transports }
    switch ($reply.operation) {
        'machines' {
            Test-Usage 0
            $reply.routes = @($transports.Keys | Where-Object { $transports[$_] -eq 'sftp' } | Sort-Object)
            $reply.networkTested = $false
        }
        'r2 buckets' {
            Test-Usage 0
            if ($transports.r2 -ne 's3') { Stop-Agent 'r2_setup_missing' 1 }
            Assert-R2
            Get-Listing 'r2:'
        }
        {$_ -in 'diagnose','r2 list','list'} {
            Test-Usage 1
            $target = Resolve-Endpoint $paths[0]
            if (!$target.remote -or ($reply.operation -eq 'r2 list' -and $target.remote -ne 'r2')) { Stop-Agent 'remote_required' }
            $reply.remote = $target.remote
            $reply.networkTested = $true
            Get-Listing $target.path -probe:($reply.operation -eq 'diagnose')
        }
        default { Invoke-Transfer }
    }
}

try {
    for ($i=0; $i -lt $args.Count; $i++) {
        $word = [string]$args[$i]
        if ($word -eq '--root') {
            if ($chosen -or ++$i -ge $args.Count -or !$args[$i]) { Stop-Agent 'invalid_data_root' }
            $chosen = $args[$i]
        } elseif ($word -eq '--json') { continue }
        elseif ($word.StartsWith('-') -and $word -ne '--help') { $flags[$word]=$true }
        else { $paths += $word }
    }
    if ($paths.Count) {
        $n = if ($paths[0] -in 'backup','sync','r2') { 2 } else { 1 }
        $name = ($paths | Select-Object -First $n) -join ' '
        if ($name -notmatch '^[a-z2-]+( [a-z]+)?$') { Stop-Agent 'unknown_command' }
        $reply.operation = $name.ToLowerInvariant()
        $paths = @($paths | Select-Object -Skip $n)
    }
    Invoke-Agent
    $reply.ok = $true
    $reply.Remove('stage')
    $exitCode = 0
} catch {
    if (!$reply.error) {
        $reply.error = 'operation_failed'
        $reply.line = $_.InvocationInfo.ScriptLineNumber
    }
}
[Console]::WriteLine((ConvertTo-Json -InputObject $reply -Depth 10 -Compress:$json))
exit $exitCode
