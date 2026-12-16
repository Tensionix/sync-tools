#requires -Version 7.5
# Family VPN. Never infer the interface from the owner's BASE LAN tunnel.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Root,
    [ValidateSet('List','Client','Inspect','VerifyRequest','Configure','Add','Refresh','Pause','Resume','Rename','Revoke','Reply')]
    [string]$Action = 'List',
    [string]$File, [string]$Code, [string]$Name, [string]$Id,
    [string]$Interface, [string]$Gateway, [string]$Endpoint, [string]$Dns,
    [string]$Updates, [switch]$IsolationVerified
)
$ErrorActionPreference = 'Stop'
$session = $null
$lock = $null
$failure = 'storage'
$router = 'router-base'
# WireGuard identities are case-sensitive. A runtime peer can outlive a config entry.
$runtime = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
$peers = $null
$result = [ordered]@{ ok = $true }

function Save-State {
    $tmp = Join-Path $directory ([guid]::NewGuid().ToString() + '.tmp')
    [IO.File]::WriteAllText($tmp, ($state | ConvertTo-Json -Depth 8))
    [IO.File]::Move($tmp, $database, $true)
}
function Get-Code([byte[]]$Bytes) {
    $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Bytes))
    return ($hash.Substring(0,16) -replace '(.{4})(?!$)','$1 ').Trim()
}
function Confirm-Key([string]$Value) {
    if ($Value -cnotmatch '\A[A-Za-z0-9+/]{43}=\z' -or
        [Convert]::ToBase64String([Convert]::FromBase64String($Value)) -cne $Value -or $Value -cmatch '^A{43}=') { throw 'key' }
}
function Confirm-Ip([string]$Value) {
    $ip = [ipaddress]::Parse($Value)
    if ($ip.AddressFamily -ne 'InterNetwork' -or $ip.ToString() -cne $Value) { throw 'ip' }
}
function Read-Request {
    if ([IO.Path]::GetExtension($File) -ne '.gatereq') { throw 'type' }
    $stream = [IO.File]::OpenRead($File)
    try {
        if ($stream.Length -gt 8192) { throw 'size' }
        $bytes = [byte[]]::new($stream.Length)
        $stream.ReadExactly($bytes,0,$bytes.Length)
    } finally { $stream.Dispose() }
    $req = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json -Depth 3 -DateKind String
    if ($req.Version -ne 1 -or $req.Id -isnot [string] -or $req.PublicKey -isnot [string] -or
        $req.Name -isnot [string] -or $req.Name -notmatch '\A[\p{L}0-9_.-]{1,63}\z' -or
        $req.Id -notmatch '\A[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}\z' -or
        @($req.PSObject.Properties.Name).Count -ne 4) { throw 'request' }
    Confirm-Key $req.PublicKey
    $result.code = Get-Code $bytes
    $result.name = $req.Name
    return $req
}
function Read-Server {
    # Date the oldest observation, including time spent waiting for both RCI reads.
    $script:checkedAt = [datetimeoffset]::UtcNow.ToString('o')
    $faces = Invoke-Rci -Session $session -Path 'show/interface'
    $faces = @($faces.PSObject.Properties.Value | Where-Object type -eq 'Wireguard')
    $found = @($faces | Where-Object id -eq $settings.Interface)
    if ($found.Count -ne 1 -or $found[0].address -ne $settings.Gateway -or
        $found[0].mask -notin @('255.255.255.0','24') -or
        !($faces | Where-Object { $_.id -ne $settings.Interface -and $_.wireguard.PSObject.Properties['server-owned'] })) {
        throw 'dedicated'
    }
    $wg = $found[0].wireguard
    if ($Action -ne 'Configure' -and !$settings.ServerKey) { throw 'changed' }
    Confirm-Key $wg.'public-key'
    if ($settings.ServerKey -and ($settings.ServerKey -cne $wg.'public-key' -or $settings.Port -ne $wg.'listen-port')) { throw 'changed' }
    if ([int]$wg.'listen-port' -lt 1 -or [int]$wg.'listen-port' -gt 65535) { throw 'port' }
    $settings.ServerKey = $wg.'public-key'
    $settings.Port = [int]$wg.'listen-port'
    $config = Invoke-Rci -Session $session -Path 'show/running-config'
    if ($config -isnot [string]) { $config = $config.message }
    if ($config -isnot [string]) { throw 'config' }
    $inside = $false
    $seen = $false
    $complete = $false
    $peers = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    $key = ''
    foreach ($line in ($config -split '\r?\n')) {
        if ($line -match ('^\s*interface\s+' + [regex]::Escape($settings.Interface) + '\s*$')) {
            if ($seen) { throw 'duplicate' }
            $inside = $seen = $true
            continue
        }
        if (!$inside) { continue }
        if ($line -match '^\S') { $inside = $false; $complete = $true; continue }
        if ($line -match '^\s*wireguard\s+peer\b') {
            if ($line -notmatch '^\s*wireguard\s+peer\s+(\S+)') { throw 'peer' }
            $key = $Matches[1]
            Confirm-Key $key
            if ($peers.ContainsKey($key)) { throw 'duplicate' }
            $peers.Add($key,'')
        } elseif ($line -match '^\s*allow-ips\b') {
            if (!$key -or $peers[$key] -or $line -notmatch '^\s*allow-ips\s+(\d+\.\d+\.\d+\.\d+)\s+255\.255\.255\.255\s*$') { throw 'mask' }
            $peers[$key] = $Matches[1]
            Confirm-Ip $peers[$key]
        }
    }
    # A truncated section cannot prove absence, especially after Revoke.
    if (!$complete) { throw 'config' }
    $runtime.Clear()
    foreach ($peer in @($wg.peer)) {
        if ($null -eq $peer) { continue }
        Confirm-Key $peer.'public-key'
        $seconds = $null
        [long]$ts = 0
        if ([long]::TryParse([string]$peer.'last-handshake',[ref]$ts) -and $ts -ge 0 -and $ts -lt 2147483647) { $seconds = $ts }
        $runtime.Add($peer.'public-key',$seconds)
    }
    return $peers
}
function Get-Observation($Record) {
    if (!$peers.ContainsKey($Record.Key)) {
        if ($runtime.ContainsKey($Record.Key)) { return 'RuntimeOnly' }
        if ($Record.State -eq 'Active') { return 'Missing' }
        return 'Absent'
    }
    if ($peers[$Record.Key] -ne $Record.Address) { return 'Address' }
    if ($Record.State -ne 'Active') { return 'Unexpected' }
    return 'Present'
}
function Get-UnknownCount {
    $unknown = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $unknown.UnionWith($peers.Keys)
    $unknown.UnionWith($runtime.Keys)
    foreach ($record in $state.Devices) { [void]$unknown.Remove($record.Key) }
    return $unknown.Count
}
function Confirm-Roster {
    if ((Get-UnknownCount) -gt 0) { throw 'unmanaged' }
    foreach ($record in $state.Devices) {
        if ((Get-Observation $record) -notin 'Present','Absent') { throw 'drift' }
        if ($record.State -eq 'Pending' -and !($Action -eq 'Resume' -and $record.Id -eq $Id)) { throw 'pending' }
    }
}
function Send-Command([string]$Line) {
    $answer = Invoke-Rci -Session $session -Path '' -Body @(@{ parse = $Line })
    # RCI can wrap its status list in "parse". Silence is not a save acknowledgement.
    if (!$answer) { throw 'command' }
    foreach ($item in @($answer)) {
        $statuses = @($item.status) + @($item.parse.status)
        $confirmed = $false
        foreach ($entry in $statuses) {
            if ($null -eq $entry) { continue }
            $value = if ($entry -is [string]) { $entry } else { $entry.status }
            if ($value -notin 'ok','success','message','info') { throw 'command' }
            $confirmed = $true
        }
        if (!$confirmed) { throw 'command' }
    }
}
function Write-Reply {
    $reply = [ordered]@{
        Version=1; Id=$device.Id; PublicKey=$device.Key; ServerKey=$settings.ServerKey
        Host=$settings.Endpoint; Port=$settings.Port; Address=$device.Address; Dns=$settings.Dns; Updates=$settings.Updates
    }
    $bytes = [Text.Encoding]::UTF8.GetBytes(($reply | ConvertTo-Json -Compress))
    $result.code = Get-Code $bytes
    $result.reply = Join-Path $directory ($device.Id + '.gate')
    [IO.File]::WriteAllBytes($result.reply, $bytes)
}
try {
    if ($Action -eq 'Client') {
        if ([IO.Path]::GetExtension($File) -ne '.exe') { throw 'type' }
        [IO.File]::Copy((Join-Path $PSScriptRoot '..\..\App\Gate\AudionBaseGate.exe'),$File,$false)
        $result | ConvertTo-Json -Compress
        exit 0
    }
    if (![IO.Directory]::Exists($Root)) { throw 'root' }
    $directory = Join-Path $Root 'Tunnel\BaseGate'
    $database = Join-Path $directory 'registry.json'
    if ($Action -notin 'List','Inspect','VerifyRequest') {
        [void][IO.Directory]::CreateDirectory($directory)
        $lock = [IO.File]::Open((Join-Path $directory 'access.lock'), 'OpenOrCreate','ReadWrite','None')
    }
    $state = [pscustomobject]@{ Settings=$null; Devices=@() }
    if ([IO.File]::Exists($database)) { $state = [IO.File]::ReadAllText($database) | ConvertFrom-Json -DateKind String }
    $settings = $state.Settings
    if ($Action -in 'Inspect','VerifyRequest','Add') {
        $failure = 'request'
        $request = Read-Request
        if ($Action -in 'VerifyRequest','Add') {
            if ($Code -cne $result.code) { throw 'code' }
            if ($state.Devices | Where-Object { $_.Id -eq $request.Id -or $_.Key -ceq $request.PublicKey }) { throw 'duplicate' }
        }
        if ($Action -eq 'VerifyRequest') {
            # Offline comparison with a code supplied by the owner. Never echo the expected
            # code, the key or the roster. Add reopens and rechecks the file under its lock.
            [ordered]@{
                ok=$true; verified=$true; name=$request.Name; id=$request.Id
                configured=($null -ne $settings)
            } | ConvertTo-Json -Compress
            exit 0
        }
    }
    if ($Action -in 'Add','Rename') {
        $failure = 'name'
        if ($Action -eq 'Add' -and $Id) { throw 'unexpected id' }
        if ($Name -notmatch '\A[\p{L}\d][\p{L}\d ._-]{0,31}\z' -or
            ($state.Devices | Where-Object { $_.Name -eq $Name -and $_.Id -ne $Id -and $_.State -ne 'Revoked' })) { throw 'name' }
    }
    if ($Action -in 'Pause','Resume','Rename','Revoke','Reply') {
        $failure = 'device'
        $device = $state.Devices | Where-Object Id -eq $Id
        if (!$device -or $device.State -eq 'Revoked') { throw 'device' }
        if ($Action -eq 'Rename') { $device.Name = $Name; Save-State }
    }
    if ($Action -eq 'Configure') {
        $failure = 'settings'
        if (!$IsolationVerified -or ($state.Devices | Where-Object State -ne 'Revoked')) { throw 'isolation' }
        Confirm-Ip $Gateway
        Confirm-Ip $Dns
        if ($Gateway -notmatch '^(10\.|192\.168\.|172\.(1[6-9]|2\d|3[01])\.)' -or $Gateway -notmatch '\.1$' -or
            $Endpoint -notmatch '\A[a-z0-9.-]{1,253}\z' -or [uri]::CheckHostName($Endpoint) -notin 'Dns','IPv4' -or
            ($Updates -and ($Updates -notmatch '\Ahttps://[^\s]+\z' -or ![uri]::IsWellFormedUriString($Updates,'Absolute') -or ([uri]$Updates).UserInfo))) { throw 'settings' }
        $settings = [pscustomobject]@{ Interface=$Interface; Gateway=$Gateway; Endpoint=$Endpoint; Dns=$Dns; Updates=$Updates; ServerKey=''; Port=0
            IsolationVerifiedAt=[datetimeoffset]::UtcNow.ToString('o') }
    }
    if ($Action -notin 'List','Inspect','Rename') {
        $failure = 'settings'
        if (!$settings -or $settings.Interface -notmatch '\AWireguard[0-9]{1,3}\z') { throw 'settings' }
        $failure = 'router'
        Import-Module (Join-Path $PSScriptRoot '..\..\Tunnel\RemoteDesktop\RouterNdm.psm1') -DisableNameChecking -Force
        $pass = Get-RouterSecret -Router $router -Root $Root
        if (!$pass) { throw 'auth' }
        $session = Connect-Router -Address (Get-RouterAddress -Router $router -Root $Root) -Password $pass
        try { $peers = Read-Server }
        catch {
            if ($_.Exception.Message -in 'changed','dedicated') { $failure = 'changed' }
            throw
        }
        $failure = 'conflict'
        if ($Action -in 'Add','Resume','Reply') { Confirm-Roster }
        if ($Action -eq 'Configure') {
            if ($peers.Count -or $runtime.Count) { throw 'nonempty' }
            $state.Settings = $settings
            Save-State
        }
        if ($Action -eq 'Add') {
            if ($peers.ContainsKey($request.PublicKey) -or $request.PublicKey -ceq $settings.ServerKey) { throw 'key' }
            $prefix = $settings.Gateway -replace '\.1$','.'
            $taken = @($peers.Values) + @($state.Devices | Where-Object State -ne 'Revoked' | ForEach-Object Address)
            $free = 2..254 | ForEach-Object { "$prefix$_" } | Where-Object { $_ -notin $taken } | Select-Object -First 1
            if (!$free) { throw 'full' }
            $device = [pscustomobject]@{ Id=$request.Id; Name=$Name; Key=$request.PublicKey; Address=$free; State='Pending' }
            $state.Devices = @($state.Devices) + $device
            Save-State
        }
        if ($Action -in 'Add','Resume','Pause','Revoke','Reply') {
            $key = $device.Key
            Confirm-Key $key
            Confirm-Ip $device.Address
            if ($device.Id -notmatch '\A[a-f0-9-]{36}\z' -or $device.Address -notlike ($settings.Gateway -replace '\.1$','.*')) { throw 'record' }
            $face = $settings.Interface
            $exists = $peers.ContainsKey($key)
            if ($exists -and $peers[$key] -and $peers[$key] -ne $device.Address) { throw 'conflict' }
            if ($Action -in 'Add','Resume') {
                if ($exists -or $peers.ContainsValue($device.Address) -or $device.State -notin 'Pending','Paused') { throw 'occupied' }
                $label = 'Gate-' + $device.Id.Substring(0,8)
                $failure = 'write'
                try {
                    Send-Command "interface $face wireguard peer $key !$label"
                    Send-Command "interface $face wireguard peer $key allow-ips $($device.Address) 255.255.255.255"
                    Send-Command "interface $face wireguard peer $key connect"
                    Send-Command 'system configuration save'
                    $peers = Read-Server
                    if ($peers[$key] -ne $device.Address) { throw 'verify' }
                    $device.State = 'Active'
                    Confirm-Roster
                } catch {
                    try {
                        # Only roll back this issuance on the same gateway and address.
                        $peers = Read-Server
                        if ($peers.ContainsKey($key)) {
                            if ($peers[$key] -and $peers[$key] -ne $device.Address) { throw 'conflict' }
                            Send-Command "no interface $face wireguard peer $key"
                            Send-Command 'system configuration save'
                            $peers = Read-Server
                        }
                        if ($peers.ContainsKey($key) -or $runtime.ContainsKey($key)) { throw 'verify' }
                    } catch { $failure = 'uncertain' }
                    throw 'write'
                }
                Save-State
                Write-Reply
            } elseif ($Action -eq 'Reply') {
                if (!$exists -or $device.State -ne 'Active' -or $peers[$key] -ne $device.Address) { throw 'inactive' }
                Write-Reply
            } else {
                $failure = 'uncertain'
                if ($exists) { Send-Command "no interface $face wireguard peer $key" }
                Send-Command 'system configuration save'
                $peers = Read-Server
                if ($peers.ContainsKey($key) -or $runtime.ContainsKey($key)) { throw 'verify' }
                $device.State = if ($Action -eq 'Pause') { 'Paused' } else { 'Revoked' }
                Save-State
            }
        }
    }
    $result.configured = $null -ne $settings
    $result.isolationVerifiedAt = $settings.IsolationVerifiedAt
    if ($null -ne $peers) {
        $result.checkedAt = $script:checkedAt
        $result.unknownCount = Get-UnknownCount
    }
    $result.devices = @(
        foreach ($d in $state.Devices) {
            $status = $d.State
            $seconds = $null
            $observed = 'Unchecked'
            if ($null -ne $peers) {
                $observed = Get-Observation $d
                if ($observed -notin 'Present','Absent') { $status = 'Mismatch' }
                if ($observed -eq 'Present') { $seconds = $runtime[$d.Key] }
            }
            [ordered]@{ id=$d.Id; name=$d.Name; state=$status; age=$seconds; registered=$d.State; observed=$observed }
        }
    )
} catch {
    $result = @{ ok=$false; error=$failure }
} finally {
    if ($session) { Disconnect-Router -Session $session }
    if ($lock) { $lock.Dispose() }
}
$result | ConvertTo-Json -Compress -Depth 5
if (!$result.ok) { exit 1 }
