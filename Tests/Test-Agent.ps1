# Local test DATA, no production remotes. Run the public batch entry as an agent would.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$cli = Join-Path $root 'Runs\agent.cmd'
$lab = [IO.Directory]::CreateTempSubdirectory('audion-chat-').FullName
$data = Join-Path $lab 'test data'
$source = Join-Path $lab 'Папка 1'
$dest = Join-Path $lab 'target'
$item = Join-Path $source 'doc.txt'
$copy = Join-Path $dest 'Папка 1\doc.txt'
$checks = 0

function Confirm-Result($ok,[string]$title) {
    if (!$ok) { throw "Failed $title" }
    $script:checks++
}
function Invoke-Case([string[]]$words, [string]$errorCode='') {
    $out = @(& $cli --root $data @words --json)
    $code = $LASTEXITCODE
    $row = $out | ConvertFrom-Json
    Confirm-Result ($out.Count -eq 1 -and $row.ok -eq (!$errorCode) -and ($code -eq 0) -eq $row.ok -and
        [string]$row.error -eq $errorCode) ("$($words[0]) $errorCode -> " + $out)
    return $row
}

$previous = [Console]::OutputEncoding
try {
    [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
    $config = Join-Path $data 'config\rclone'
    foreach ($dir in $config,$source) { [void][IO.Directory]::CreateDirectory($dir) }
    [IO.File]::WriteAllText((Join-Path $config 'rclone.conf'), "[localtest]`ntype = local`n")
    [IO.File]::WriteAllText((Join-Path $data 'config\agent.json'), (@{aliases=@{inbox=$dest; report='r2:test-bucket/docs'; backup='r2:archive-fixture'}} | ConvertTo-Json))
    [IO.File]::WriteAllText($item,'alpha')
    # First access matters. An initializer after Build once cleared only the first PRIVATE BACKUP target.
    [void][Reflection.Assembly]::LoadFrom((Join-Path $root 'App\AudionSyncTools.dll'))
    [AudionSyncTools.Core.DataRoot]::Name($data)
    Confirm-Result ([AudionSyncTools.Core.Sources]::PrivateTarget -eq 'r2:archive-fixture/Projects') 'GUI initial bucket'
    Confirm-Result ([AudionSyncTools.Core.Paths]::Logs -eq (Join-Path $data 'logs')) 'GUI logs in DATA'
    Confirm-Result ([AudionSyncTools.Core.Rclone]::BaseArgs() -contains (Join-Path $data '._runtime\rclone-cache')) 'GUI cache in DATA'
    [AudionSyncTools.Core.DataRoot]::Name($source)
    [AudionSyncTools.Core.Sources]::Rebuild()
    Confirm-Result (![AudionSyncTools.Core.Sources]::PrivateTarget -and ![AudionSyncTools.Core.Sources]::All.ContainsKey('backup')) 'no cross-DATA fallback'
    $other = Join-Path $lab 'bucket-selection'
    [void][IO.Directory]::CreateDirectory("$other\config")
    [IO.File]::WriteAllText("$other\config\mirror.json",'{"bucket":"r2:fixture-default"}')
    [AudionSyncTools.Core.DataRoot]::Name($other)
    [AudionSyncTools.Core.Sources]::Rebuild()
    Confirm-Result ([AudionSyncTools.Core.Sources]::PrivateTarget -eq 'r2:fixture-default/Projects') 'missing alias uses mirror bucket'
    [IO.File]::WriteAllText("$other\config\agent.json",'{"aliases":{"backup":"invalid"}}')
    Confirm-Result (![AudionSyncTools.Core.Sources]::CurrentPrivateTarget()) 'invalid alias cannot redirect to default'
    $state = Invoke-Case @('status')
    Confirm-Result ($state.dataRoot -eq $data -and $state.aliases -contains 'inbox') 'DATA and aliases'
    $known = Invoke-Case @('r2','known')
    Confirm-Result (!$known.networkTested -and $known.destinations.Count -eq 2 -and $known.destinations.alias -contains '@report') 'offline R2 aliases'
    $null = Invoke-Case @('backup','status') 'catalog_missing'
    $null = Invoke-Case @('diagnose')
    $null = Invoke-Case @('machines')
    $null = Invoke-Case @('r2','buckets') 'r2_setup_missing'
    $null = Invoke-Case @('r2','upload',$item,$dest) 'r2_destination_required'
    $null = Invoke-Case @('r2','download',$item,$dest) 'r2_source_required'
    $null = Invoke-Case @('copy',$item,'unknown:docs') 'unknown_remote'
    $null = Invoke-Case @('copy',$item,'@missing') 'unknown_alias'
    $null = Invoke-Case @('copy',$source,$data) 'protected_path'
    $null = Invoke-Case @('copy',$source,$source) 'overlapping_paths'
    $null = Invoke-Case @('copy',$item,"$dest\..\bad") 'invalid_path'
    $null = Invoke-Case @('copy',$item,$dest,'--delete-after') 'unsupported_option'
    foreach ($name in 'One,Two','../Project','config','Tunnel/nested','Recovery','Project/') {
        $null = Invoke-Case @('sync','project',$name) 'invalid_project'
    }
    $null = Invoke-Case @('sync','all','--overwrite') 'unsupported_option'
    $null = Invoke-Case @('delete',$source) 'unknown_command'
    $plan = Invoke-Case @('copy',$source,'@inbox','--dry-run')
    Confirm-Result ($plan.plan.new -eq 1 -and !(Test-Path -LiteralPath $dest)) 'dry-run has no side effects'
    $result = Invoke-Case @('copy',$source,'@inbox')
    Confirm-Result ($result.verified -and [IO.File]::ReadAllText($copy) -eq 'alpha') 'folder name and bytes'
    $same = Invoke-Case @('compare',$source,$dest)
    Confirm-Result $same.matches 'comparison'
    $oldTime = [IO.File]::GetLastWriteTimeUtc($copy)
    [IO.File]::WriteAllText($item,'bravo')
    [IO.File]::SetLastWriteTimeUtc($item,$oldTime)
    $null = Invoke-Case @('copy',$source,$dest) 'conflict'
    Confirm-Result ([IO.File]::ReadAllText($copy) -eq 'alpha') 'no replacement'
    $null = Invoke-Case @('copy',$source,$dest,'--overwrite')
    Confirm-Result ([IO.File]::ReadAllText($copy) -eq 'bravo') 'explicit replacement'
    $single = Invoke-Case @('copy',$item,$dest)
    Confirm-Result ($single.sha256 -eq (Get-FileHash -LiteralPath $item).Hash) 'single file digest'
    $null = Invoke-Case @('copy',$item,$dest)
    [void][IO.Directory]::CreateDirectory("$lab\other")
    $junction = New-Item -ItemType Junction -Path "$source\linked" -Target "$lab\other"
    $null = Invoke-Case @('copy',$source,$dest) 'link_refused'
    $junction.Delete()
    # Disposable anonymous S3 on loopback. Never copy a real DATA config into the lab.
    $store = Join-Path $lab 'store'
    [void][IO.Directory]::CreateDirectory((Join-Path $store 'test-bucket'))
    $older = "$store\archive-fixture\Projects\2000-01-01\_archives_private_full"
    [void][IO.Directory]::CreateDirectory($older)
    [IO.File]::WriteAllText("$older\Demo_v0.zip",'old')
    [void][IO.Directory]::CreateDirectory("$lab\releases\_archives_private_full")
    [IO.File]::WriteAllText("$lab\releases\_archives_private_full\Demo_v1.zip",'demo')
    [IO.File]::WriteAllText("$config\r2.credentials",'')
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
    $listener.Start()
    $port = $listener.LocalEndpoint.Port
    $listener.Stop()
    $address = "127.0.0.1:$port"
    $serverInfo = [Diagnostics.ProcessStartInfo]::new((Join-Path $root 'Tools\rclone\rclone.exe'))
    $serverInfo.UseShellExecute = $false
    $serverInfo.CreateNoWindow = $true
    $serverInfo.RedirectStandardError = $true
    foreach ($arg in 'serve','s3',$store,'--config','NUL','--addr',$address) { $serverInfo.ArgumentList.Add($arg) }
    $server = [Diagnostics.Process]::Start($serverInfo)
    try {
        $errors = $server.StandardError.ReadToEndAsync()
        $settings = @"
[r2]
type = s3
provider = Other
endpoint = http://$address
env_auth = false
region = us-east-1
"@
        [IO.File]::WriteAllText((Join-Path $config 'rclone.conf'),$settings)
        $env:RCLONE_CONFIG_R2_TYPE = 'local'
        $env:AWS_PROFILE = 'wrong-test-profile'
        # Keep the actual launcher, argument parsing, exit codes and receipt reader.
        # Only the inventory/sync worker is a fixture. No VPS request can leave it.
        $kit = "$lab\kit"
        foreach ($part in 'Runs','Engine\Scripts','Tools\rclone') { [void][IO.Directory]::CreateDirectory("$kit\$part") }
        foreach ($file in 'Runs\agent.cmd','Engine\Agent.ps1','Engine\BackupRclone.psm1','Engine\DataRoot.ps1') {
            Copy-Item -LiteralPath "$root\$file" -Destination "$kit\$file"
        }
        [IO.File]::WriteAllText("$kit\Tools\rclone\rclone.exe",'unused')
        [IO.File]::WriteAllText("$kit\Engine\Scripts\Sync-AudionBackup.ps1",@'
param([string]$Root,[string[]]$Only,[switch]$WhatIf,[switch]$NoPause)
if ($WhatIf) {
    $folders = if (!$Only -or $Only[0] -eq 'Wider') { 'Scope One','Other' } else { $Only }
    Write-Host 'Discovered repositories: 2'
    Write-Host ('Managed folders: ' + (ConvertTo-Json -InputObject @($folders) -Compress))
    exit 0
}
[IO.File]::AppendAllText("$Root\writes.txt","run")
if ($Only -and $Only[0] -eq 'Mismatch') { $Only = @('Other') }
@{version=2;status='verified';snapshot=@{sha256=('a'*64);payloads=@{fake=1}}
  selected=@($Only | Where-Object { $_ });mirrorsInstalled=(!$Only);mirrors=@();projects=@()} |
    ConvertTo-Json -Depth 5 | Set-Content -LiteralPath "$Root\BACKUP-CATALOG.json"
'@)
        $runtime = New-Item -ItemType Junction -Path "$kit\App" -Target "$root\App"
        $original = $cli
        try {
            $cli = "$kit\Runs\agent.cmd"
            $plan = Invoke-Case @('sync','project','Scope One','--dry-run')
            Confirm-Result ($plan.dryRun -and $plan.folders.Count -eq 1 -and $plan.folders[0] -ceq 'Scope One') 'project preview'
            $null = Invoke-Case @('sync','project','Wider') 'invalid_inventory'
            Confirm-Result (!(Test-Path -LiteralPath "$data\writes.txt")) 'no write on widened plan'
            $single = Invoke-Case @('sync','project','Scope One')
            Confirm-Result ($single.catalog.selected.Count -eq 1 -and $single.catalog.selected[0] -ceq 'Scope One' -and !$single.catalog.mirrorsInstalled) 'project receipt'
            $null = Invoke-Case @('sync','project','Mismatch') 'invalid_catalog'
            $all = Invoke-Case @('sync','all')
            Confirm-Result ($all.catalog.mirrorsInstalled -and !$all.catalog.selected.Count) 'full sync receipt'
        } finally { $cli = $original; $runtime.Delete() }
        $null = Invoke-Case @('r2','buckets')
        Confirm-Result (!$server.HasExited) 'isolated S3 listener'
        $null = Invoke-Case @('r2','upload',$item,'r2:test-bucket') 'remote_root_refused'
        $null = Invoke-Case @('r2','upload',$item,'r2:test-bucket/docs','--dry-run')
        Confirm-Result (!(Test-Path -LiteralPath "$store\test-bucket\docs\doc.txt")) 'S3 dry run'
        $null = Invoke-Case @('r2','upload',$item,'@report')
        $rows = Invoke-Case @('r2','list','r2:test-bucket/docs')
        Confirm-Result ($rows.count -eq 1 -and $rows.entries[0].Name -eq 'doc.txt') 'S3 list'
        $null = Invoke-Case @('r2','download','r2:test-bucket/docs/doc.txt',"$lab\retrieved")
        Confirm-Result ([IO.File]::ReadAllText("$lab\retrieved\doc.txt") -eq 'bravo') 'S3 readback'
        $null = Invoke-Case @('r2','upload',$source,'r2:test-bucket/tree')
        $null = Invoke-Case @('r2','download','r2:test-bucket/tree/Папка 1',"$lab\return")
        Confirm-Result ([IO.File]::ReadAllText("$lab\return\Папка 1\doc.txt") -eq 'bravo') 'S3 tree'
        $private = Invoke-Case @('backup','private',"$lab\releases")
        Confirm-Result ($private.dryRun -and $private.files -eq 1 -and $private.mayRemove -contains '2000-01-01') 'private plan'
        $sent = Invoke-Case @('backup','private',"$lab\releases",'--publish')
        Confirm-Result ($sent.verified -and !$sent.dryRun -and $sent.removed -contains '2000-01-01') 'private backup'
    } finally {
        if (!$server.HasExited) { $server.Kill($true); $server.WaitForExit() }
        $server.Dispose()
    }
    Write-Host "$checks checks passed"
} finally {
    [Console]::OutputEncoding = $previous
    if ([IO.Path]::GetDirectoryName($lab) -eq [IO.Path]::GetTempPath().TrimEnd('\') -and
        [IO.Path]::GetFileName($lab).StartsWith('audion-chat-')) {
        Remove-Item -LiteralPath $lab -Recurse -Force
    }
}
