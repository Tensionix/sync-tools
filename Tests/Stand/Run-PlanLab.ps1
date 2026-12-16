#requires -Version 7.5
# Run only against new local folders. No account, machine, or live DATA is used.
param([string]$Dll)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if (!$Dll) { $Dll = Join-Path $root 'App\AudionSyncTools.dll' }
$built = Get-Item -LiteralPath $Dll
$lab = Join-Path $root ('._runtime\tests\plan-' + [guid]::NewGuid().ToString('N'))
foreach ($folder in 'App\config','config','Engine','Tools\rclone') {
    [void][IO.Directory]::CreateDirectory((Join-Path $lab $folder))
}
[IO.File]::WriteAllText((Join-Path $lab 'Engine\DataRoot.ps1'),'')
[IO.File]::WriteAllText((Join-Path $lab 'lab.marker'),'')
Copy-Item -LiteralPath (Join-Path $root 'Tools\rclone\rclone.exe') -Destination (Join-Path $lab 'Tools\rclone')
Copy-Item -LiteralPath (Join-Path $built.DirectoryName 'config\i18n.json') -Destination (Join-Path $lab 'App\config')
$project = Join-Path $lab 'PlanLab.csproj'
[IO.File]::WriteAllText($project, @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="$(Join-Path $PSScriptRoot 'PlanLab.cs')" />
    <Reference Include="AudionSyncTools"><HintPath>$($built.FullName)</HintPath></Reference>
    <Reference Include="Avalonia.Base"><HintPath>$(Join-Path $built.DirectoryName 'Avalonia.Base.dll')</HintPath></Reference>
  </ItemGroup>
</Project>
"@)
dotnet build $project -c Release -o (Join-Path $lab 'App') --nologo -v quiet
if ($LASTEXITCODE) { exit $LASTEXITCODE }
dotnet (Join-Path $lab 'App\PlanLab.dll') $lab
if ($LASTEXITCODE) { exit $LASTEXITCODE }

# The CLI refuses to write inside its application. Give it a sibling of the GUI fixtures.
$agent = Join-Path $lab 'cli\Engine'
$data = Join-Path $lab 'Audion Backup Lab'
[void][IO.Directory]::CreateDirectory($agent)
[void][IO.Directory]::CreateDirectory((Join-Path $data 'config\rclone'))
[IO.File]::WriteAllText((Join-Path $data 'config\rclone\rclone.conf'), '')
foreach ($file in 'Agent.ps1','DataRoot.ps1','BackupRclone.psm1') {
    Copy-Item -LiteralPath (Join-Path $root "Engine\$file") -Destination $agent
}
Copy-Item -LiteralPath (Join-Path $lab 'Tools') -Destination (Join-Path $lab 'cli\Tools') -Recurse
$entry = Join-Path $agent 'Agent.ps1'
function Test-LabCopy([string]$source, [string]$parent, [int]$expected, [string[]]$flags=@()) {
    $out = @(& (Join-Path $root 'App\AudionPs.exe') -NoProfile -File $entry --root $data copy $source $parent @flags --json)
    $code = $LASTEXITCODE
    $row = $out | ConvertFrom-Json
    if ($code -ne $expected -or $out.Count -ne 1 -or $row.operation -ne 'copy' -or $row.dataRoot -ne $data -or
        $row.ok -ne ($expected -eq 0) -or ($expected -eq 3 -and ($row.error -ne 'conflict' -or $row.writeStarted))) {
        throw "Unexpected CLI result $code $out"
    }
    return $row
}
$source = Join-Path $lab 'from\shared'
$target = Join-Path $lab 'to'
$existing = Join-Path $target 'shared\name.txt'
$previous = [IO.File]::ReadAllText($existing)
$plan = Test-LabCopy $source $target 0 @('--dry-run')
$refusal = Test-LabCopy $source $target 3
if (!$plan.dryRun -or !$plan.wouldBlock -or $plan.plan.changed -ne 1 -or $refusal.destination -ne (Join-Path $target 'shared') -or
    [IO.File]::ReadAllText($existing) -ne $previous) { throw 'CLI changed a GUI conflict without consent' }
'OK GUI and CLI agree on nested conflict, no write, JSON and exit 3'
$brackets = Join-Path $lab 'special\Файл [1].txt'
$null = Test-LabCopy $brackets (Join-Path $lab 'special-target') 3
'OK literal bracket conflict also blocked by CLI'
$done = Test-LabCopy $source $target 0 @('--overwrite')
if (!$done.verified -or !$done.writeStarted -or [IO.File]::ReadAllText($existing) -ne 'update' -or
    [IO.File]::ReadAllText((Join-Path $target 'extra\remove.txt')) -ne 'more') { throw 'Wrong CLI transfer scope' }
'OK explicit replacement preserves destination extras'
# Inject a deterministic rename only in the disposable CLI, between the two real previews.
$hook = '$log = Invoke-Transport ($operation + ''--dry-run'') 0'
$script = [IO.File]::ReadAllText($entry)
if (!$script.Contains($hook)) { throw 'Preview hook missing' }
[IO.File]::WriteAllText($entry, $script.Replace($hook, $hook + [Environment]::NewLine +
    '[IO.File]::Move((Join-Path $from "name.txt"), (Join-Path $from "changed.txt"))'))
$fresh = Join-Path $lab 'new-destination'
$null = Test-LabCopy $source $fresh 3 @('--overwrite')
if ([IO.Directory]::Exists($fresh)) { throw 'Stale CLI plan started writing' }
'OK same counts with a changed name stop CLI before writing'

# Only the disposable copy gets a synthetic SFTP provider. No network or remote writes.
$transport = 'function Invoke-Transport([string[]]$arguments, [int]$seconds=120) {'
if (!$script.Contains($transport)) { throw 'Transport hook missing' }
$fixture = @'
    if ($arguments[0] -eq 'listremotes') { return 'lab: sftp' }
    if ($arguments[0] -eq 'lsjson' -and $arguments[1] -eq 'lab:/S:/' -and $arguments -contains '--stat') {
        $script:reads++
        if ($script:reads -eq 1) { return '{"IsDir":true,"ID":"original"}' }
        return [IO.File]::ReadAllText((Join-Path $Data 'drive.json'))
    }
    if ($arguments[0] -eq 'copy' -and $arguments -contains '--dry-run') { return '+ changed.txt' }
    throw 'Unexpected transfer in drive test'
'@
[IO.File]::WriteAllText($entry, $script.Replace($transport, $transport + [Environment]::NewLine + $fixture + [Environment]::NewLine))
foreach ($stat in '{"IsDir":true,"ID":"replacement"}','{"IsDir":true}','{"IsDir":false}') {
    [IO.File]::WriteAllText((Join-Path $data 'drive.json'), $stat)
    $null = Test-LabCopy $source 'lab:/S:/work' 3
    'OK remote drive change blocked before transfer ' + $stat
}
exit 0
