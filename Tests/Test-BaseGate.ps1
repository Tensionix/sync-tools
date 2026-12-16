#requires -Version 7.5
# Run only a copied script, with a stub module instead of NDMS. No real network, keys or DATA.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$lab = Join-Path $root ('._runtime\tests\gate-' + [guid]::NewGuid().ToString('N'))
$script = Join-Path $lab 'Engine\Scripts\Base-Gate.ps1'
$module = Join-Path $lab 'Tunnel\RemoteDesktop\RouterNdm.psm1'
[void][IO.Directory]::CreateDirectory((Split-Path $script))
[void][IO.Directory]::CreateDirectory((Split-Path $module))
Copy-Item -LiteralPath (Join-Path $root 'Engine\Scripts\Base-Gate.ps1') -Destination $script
$mock = @'
function Get-RouterSecret { 'stub' }
function Get-RouterAddress { 'stub' }
function Connect-Router { [IO.File]::WriteAllText((Join-Path $PSScriptRoot 'connected'),'1'); @{ stub=$true } }
function Disconnect-Router {}
function Invoke-Rci {
    param($Session, $Path, $Body)
    $state = Join-Path $PSScriptRoot 'stub'
    $key = [Convert]::ToBase64String([byte[]](@(1)*32))
    $server = [Convert]::ToBase64String([byte[]](@(2)*32))
    $peer = [IO.File]::Exists($state) -and [IO.File]::ReadAllText($state) -eq 'ok'
    $modeFile = Join-Path $PSScriptRoot 'mode'
    $mode = if ([IO.File]::Exists($modeFile)) { [IO.File]::ReadAllText($modeFile) } else { '' }
    if ($mode -eq 'offline') { throw 'unreachable' }
    $port = if ($mode -eq 'port') { 51821 } else { 51820 }
    if ($mode -eq 'changed') { $server = [Convert]::ToBase64String([byte[]](@(4)*32)) }
    $other = [Convert]::ToBase64String([byte[]](@(3)*32))
    if ($mode -eq 'missing') { $peer = $false }
    if ($mode -eq 'returned') { $peer = $true }
    if ($Path -eq 'show/interface') {
        $current = @(
            if ($peer -or $mode -eq 'runtime') { [pscustomobject]@{ 'public-key'=$key; 'last-handshake'=25 } }
            if ($mode -eq 'extra') { [pscustomobject]@{ 'public-key'=$other; 'last-handshake'=7 } }
        )
        return [pscustomobject]@{
            personal=[pscustomobject]@{ id='Wireguard0'; type='Wireguard'; wireguard=[pscustomobject]@{'server-owned'=$true} }
            family=[pscustomobject]@{ id='Wireguard9'; type='Wireguard'; address='10.98.7.1'; mask='255.255.255.0'
                wireguard=[pscustomobject]@{ 'listen-port'=$port; 'public-key'=$server; peer=$current } }
        }
    }
    if ($Path -eq 'show/running-config') {
        $text = "interface Wireguard9"
        if ($peer) { $text += [Environment]::NewLine + "  wireguard peer $key !Lab" + [Environment]::NewLine + '    allow-ips 10.98.7.2 255.255.255.255' }
        if ($mode -eq 'address') { $text = $text.Replace('10.98.7.2','10.98.7.9') }
        if ($mode -eq 'extra') { $text += [Environment]::NewLine + "  wireguard peer $other !Other" + [Environment]::NewLine + '    allow-ips 10.98.7.3 255.255.255.255' }
        if ($mode -eq 'cut') { return "interface Wireguard9" }
        return $text + [Environment]::NewLine + '!'
    }
    $line = $Body[0].parse
    if ($line -match 'Wireguard0') { throw 'personal interface' }
    [IO.File]::AppendAllText((Join-Path $PSScriptRoot 'commands'),'.')
    if ($line.Contains($other)) { throw 'unmanaged' }
    if ($line -eq 'system configuration save') {
        if ($mode -eq 'nosave') { return @{} }
        if ($mode -eq 'denied') { return @{parse=@{status=@(@{status='message'},@{status='denied'})}} }
        return @{parse=@{status=@(@{status='message'})}}
    }
    if ($line -match '^no interface Wireguard9 ' -and $mode -notin 'stuck','interrupted') { [IO.File]::WriteAllText($state,'off') }
    if ($line -match ' connect$') {
        if (Test-Path (Join-Path $PSScriptRoot 'fail')) { return @{ status=@(@{status='error'}) } }
        [IO.File]::WriteAllText($state,'ok')
        if ($mode -eq 'interrupted') { throw 'lost reply' }
    }
    return @{ status=@(@{status='ok'}) }
}
'@
[IO.File]::WriteAllText($module,$mock)
function Check([bool]$Passed, [string]$Title) { if (!$Passed) { throw $Title }; Write-Host "ok $Title" }
function Step {
    param([string]$Verb,[string[]]$Params=@(),[switch]$Fail)
    $json = & (Join-Path $root 'App\AudionPs.exe') -NoProfile -NonInteractive -File $script -Root $lab -Action $Verb @Params
    $code = $LASTEXITCODE
    if ($json -match '[A-Za-z0-9+/]{43}=|10\.98\.7\.|example\.org') { throw 'sensitive output' }
    $value = $json | ConvertFrom-Json
    Check ($null -ne $value -and $value.ok -eq (!$Fail) -and ($code -eq 0) -eq (!$Fail)) "$Verb $($value.error)"
    return $value
}
$req = Join-Path $lab 'lab.gatereq'
$dummy = [Convert]::ToBase64String([byte[]](@(1)*32))
$uuid = [guid]::NewGuid().ToString()
[IO.File]::WriteAllText($req,(@{Version=1; Id=$uuid; Name='LAB'; PublicKey=$dummy} | ConvertTo-Json -Compress))
$options = @('-Interface','Wireguard9','-Gateway','10.98.7.1','-Endpoint','example.org','-Dns','1.1.1.1')
$first = Step List
Check (!$first.configured) 'no default gateway'
$seen = Step Inspect @('-File',$req)
$verify = @('-File',$req,'-Code',$seen.code)
$before = Step VerifyRequest $verify
Check ($before.verified -and !$before.configured -and $before.id -eq $uuid -and $before.name -eq 'LAB') 'offline verification'
Check ((@($before.PSObject.Properties.Name) -join ',') -eq 'ok,verified,name,id,configured') 'no roster, keys or expected code'
[void](Step VerifyRequest @('-File',$req) -Fail)
[void](Step VerifyRequest @('-File',$req,'-Code','bad') -Fail)
Check (!(Test-Path (Join-Path $lab 'Tunnel\BaseGate')) -and !(Test-Path (Join-Path $lab 'Tunnel\RemoteDesktop\connected'))) 'no storage or router on verification'
[void](Step Configure $options -Fail)
[void](Step Configure ($options + '-IsolationVerified'))
$add = @('-Name','LAB','-File',$req,'-Code',$seen.code)
[void](Step Add @('-Name','LAB','-File',$req,'-Code','bad') -Fail)
$registry = Join-Path $lab 'Tunnel\BaseGate\registry.json'
$original = (Get-FileHash $registry).Hash
$checked = Step VerifyRequest $verify
Check ($checked.configured -and $checked.verified) 'configured gateway reported separately'
$bytes = [IO.File]::ReadAllBytes($req)
[IO.File]::AppendAllText($req,' ')
[void](Step VerifyRequest $verify -Fail)
[void](Step Add $add -Fail)
Check ((Get-FileHash $registry).Hash -eq $original) 'substituted file rejected without registry writes'
[IO.File]::WriteAllBytes($req,$bytes)
$mockRoot = Join-Path $lab 'Tunnel\RemoteDesktop'
function Mode([string]$Setting) { [IO.File]::WriteAllText((Join-Path $mockRoot 'mode'),$Setting) }
function CommandCount { return (Get-Item (Join-Path $mockRoot 'commands') -ErrorAction SilentlyContinue).Length }
Mode extra
Check ((Step Add $add -Fail).error -eq 'conflict' -and (Get-FileHash $registry).Hash -eq $original -and !(CommandCount)) 'unknown peer blocks Add before Pending'
Mode interrupted
Check ((Step Add $add -Fail).error -eq 'uncertain') 'lost answer and unconfirmed rollback'
$pending = Step Refresh
Check ($pending.devices[0].registered -eq 'Pending' -and $pending.devices[0].observed -eq 'Unexpected' -and
    !(Test-Path (Join-Path $lab "Tunnel\BaseGate\$uuid.gate"))) 'interrupted issuance remains visible without a reply'
[void](Step Add $add -Fail)
Mode normal
[void](Step Revoke @('-Id',$uuid))
[void](Step VerifyRequest $verify -Fail)
# A different request on the empty stand, keeping the previous revoked record.
$uuid = [guid]::NewGuid().ToString()
$dummy = [Convert]::ToBase64String([byte[]](@(5)*32))
[IO.File]::WriteAllText($req,(@{Version=1; Id=$uuid; Name='LAB'; PublicKey=$dummy} | ConvertTo-Json -Compress))
[IO.File]::WriteAllText($module,$mock.Replace('@(1)*32','@(5)*32'))
$seen = Step Inspect @('-File',$req)
$verify = @('-File',$req,'-Code',$seen.code)
$add = @('-Name','LAB') + $verify
$added = Step Add $add
[void](Step VerifyRequest $verify -Fail)
$reply = Get-Content -LiteralPath $added.reply -Raw | ConvertFrom-Json
Check ($reply.Id -eq $uuid -and $reply.Address -eq '10.98.7.2' -and !$reply.PrivateKey) 'response bound to request'
Check ($added.code -eq ((Get-FileHash $added.reply).Hash.Substring(0,16) -replace '(.{4})(?!$)','$1 ')) 'reply fingerprint'
[void](Step Add $add -Fail)
$target = @('-Id',$uuid)
$live = Step Refresh
Check ($live.devices[-1].age -eq 25 -and $live.devices[-1].observed -eq 'Present' -and $live.checkedAt -and $live.isolationVerifiedAt) 'handshake, check and manual attestation separate'
$offline = Step List
Check (!$offline.checkedAt -and $offline.devices[-1].observed -eq 'Unchecked' -and $null -eq $offline.devices[-1].age) 'local roster never claims live status'
$original = (Get-FileHash $registry).Hash
$writes = CommandCount
foreach ($case in 'missing','address','extra','changed','port','offline','cut') {
    Mode $case
    if ($case -in 'changed','port','offline','cut') {
        $bad = Step Refresh -Fail
        Check (!$bad.checkedAt -and !$bad.devices -and $bad.error -eq $(if ($case -in 'changed','port') { 'changed' } else { 'router' })) "no fresh response on $case"
    } else {
        $report = Step Refresh
        if ($case -eq 'extra') { Check ($report.unknownCount -eq 1) 'unknown counted once without identity' }
        else {
            $row = $report.devices[-1]
            Check ($row.state -eq 'Mismatch' -and $row.registered -eq 'Active' -and $row.observed -eq $case -and $null -eq $row.age) "detect $case"
        }
    }
    [void](Step Reply $target -Fail)
    if ($case -in 'changed','port','address','cut') { [void](Step Revoke $target -Fail) }
}
Check ((Get-FileHash $registry).Hash -eq $original -and (CommandCount) -eq $writes) 'read and failed preflights leave registry and router alone'
Mode normal
[void](Step Rename ($target + @('-Name','Test PC')))
[void](Step Pause $target)
Mode returned
$paused = (Step Refresh).devices[-1]
Check ($paused.registered -eq 'Paused' -and $paused.observed -eq 'Unexpected') 'paused peer reappeared'
[void](Step Resume $target -Fail)
Mode normal
[void](Step Reply $target -Fail)
$failFile = Join-Path $lab 'Tunnel\RemoteDesktop\fail'
[IO.File]::WriteAllText($failFile,'')
[void](Step Resume $target -Fail)
[IO.File]::Move($failFile, "$failFile.done")
[void](Step Resume $target)
[void](Step Reply $target)
foreach ($case in 'stuck','nosave','denied','runtime') {
    Mode $case
    Check ((Step Revoke $target -Fail).error -eq 'uncertain' -and (Step List).devices[-1].registered -eq 'Active') "no false revocation on $case"
}
Check ((Step Refresh).devices[-1].observed -eq 'RuntimeOnly') 'running interface contradicts config'
Mode normal
[void](Step Revoke $target)
Mode returned
$writes = CommandCount
$returned = (Step Refresh).devices[-1]
Check ($returned.state -eq 'Mismatch' -and $returned.registered -eq 'Revoked' -and $returned.observed -eq 'Unexpected' -and (CommandCount) -eq $writes) 'returned revoked peer visible and untouched'
[void](Step VerifyRequest $verify -Fail)
[void](Step Resume $target -Fail)
[void](Step Add $add -Fail)
exit 0
