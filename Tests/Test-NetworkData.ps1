#requires -Version 7.5
# Offline synthetic machine folders only. Never read a live network policy.
$ErrorActionPreference = 'Stop'
$app = Split-Path -Parent $PSScriptRoot
. (Join-Path $app 'Engine\DataRoot.ps1')
$lab = Join-Path $app ('._runtime\tests\network-data-' + [guid]::NewGuid().ToString('N'))
function Assert-NetworkTest([bool]$Pass, [string]$Message) {
    if (!$Pass) { throw $Message }
    Write-Host "ok $Message"
}
function Expect-Refusal([string]$Path,[string]$Kind) {
    $rejected = $false
    $seen = [Collections.Generic.List[string]]::new()
    try { Get-AbkNetworkList -DataRoot $Path -Kind $Kind | ForEach-Object { $seen.Add($_) } }
    catch { $rejected = $_.Exception.Message -like '*DATA\Tunnel\*' }
    if (!$rejected -or $seen.Count) { throw "Invalid or partial $Kind list accepted" }
}
$a=Join-Path $lab 'DATA A'
$b=Join-Path $lab 'DATA B'
foreach ($data in $a,$b) {
    foreach ($sub in 'Tunnel\RemoteDesktop\config','Tunnel\WG') { [void][IO.Directory]::CreateDirectory((Join-Path $data $sub)) }
    Expect-Refusal $data SSH
    Expect-Refusal $data WG
    Assert-NetworkTest (@(Get-AbkNetworkList -DataRoot $data -Kind WG -DisplayOnly).Count -eq 0) 'no default routes'
}
foreach ($kind in 'SSH','WG') {
    $rel = if ($kind -eq 'SSH') { 'Tunnel\RemoteDesktop\config\trusted-networks.txt' } else { 'Tunnel\WG\routes.txt' }
    $file=Join-Path $a $rel
    foreach ($bad in '', '# empty', '0.0.0.0/0','::/0','Any','192.0.2.0/33','192.0.2.17/24','192.0.2.256','192.0.2.0/24,invalid','192.0.2.1/32;0.0.0.0/0') {
        [IO.File]::WriteAllText($file,$bad)
        Expect-Refusal $a $kind
    }
    [IO.File]::WriteAllText($file,"192.0.2.0/24 # doc`r`n203.0.113.1, 203.0.113.1/32; 198.51.100.128/25")
    [IO.File]::WriteAllText((Join-Path $b $rel),'198.51.100.3/32')
    Assert-NetworkTest ((@(Get-AbkNetworkList -DataRoot $a -Kind $kind) -join ',') -eq '192.0.2.0/24,203.0.113.1/32,198.51.100.128/25') "$kind comments, masks and duplicates"
    Assert-NetworkTest ((@(Get-AbkNetworkList -DataRoot $b -Kind $kind) -join ',') -eq '198.51.100.3/32') "$kind selected DATA only"
}
foreach ($name in 'Install-OpenSSH.ps1','Setup-SshServer.ps1','Setup-BaseVpn.ps1') {
    $script = [IO.File]::ReadAllText((Join-Path $app "Tunnel\RemoteDesktop\$name"))
    $read = $script.IndexOf('Get-AbkNetworkList')
    Assert-NetworkTest ($read -gt 0 -and $read -lt $script.IndexOf('-Verb RunAs')) "$name validates before elevation"
}
exit 0
