<#
.SYNOPSIS
    SSH-KEYGEN: the key pair of THIS machine, into the profile, into CLIENTS and into Export Keys.

.DESCRIPTION
    The private half stays on this machine. Both halves are also laid into the data folder: the
    public one into CLIENTS, from where SSH-COPY-ID hands it out, and the pair into CLIENTS and
    into Export Keys - the profile lives on the system disk and dies with a reinstall of Windows,
    the data folder lies on another partition and IMPORT KEYS brings the pair back.

    The name of the machine becomes the name of the key file and the signature in
    authorized_keys on every target: lower-case Latin letters, digits, dash and underscore only.

.PARAMETER Describe
    Print as JSON what the window shows before asking: the suggested name, the names already there.

.PARAMETER Fix
    Print as JSON how a name would be written: whether it is fit, and its fit form.

.PARAMETER Name
    The name of the machine. A name that is not fit is refused: ask with -Fix first.

.PARAMETER SshDir
    Where the profile keeps its keys. ~\.ssh by default; a test names a throwaway folder.

.EXAMPLE
    .\New-ClientKey.ps1 -Root "E:\TOOLS\Audion Backup Laptop" -Name sample-carbon
#>
[CmdletBinding()]
param(
    [string]$Root,
    [switch]$Describe,
    [string]$Fix = '',
    [string]$Name = '',
    [string]$SshDir = '',
    [ValidateSet('ed25519','ecdsa-p384','mldsa44-ed25519')][string]$Type = 'ed25519'
)

$ErrorActionPreference = 'Stop'
$AppRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
# The rules of a machine name.
Import-Module (Join-Path $AppRoot 'Engine\BackupEngine.psm1') -Force -DisableNameChecking
# The module keeps what it dot-sources to itself: the same files are read here for this script.
. (Join-Path $AppRoot 'Engine\DataRoot.ps1')
. (Join-Path $AppRoot 'Engine\SshKeyStorage.ps1')

if ($Fix) {
    $fixed = ConvertTo-AbkClientName -Name $Fix
    [ordered]@{ valid = [bool](Test-AbkClientName -Name $Fix); fixed = [string]$fixed; fixedValid = [bool](Test-AbkClientName -Name $fixed) } | ConvertTo-Json -Compress
    exit 0
}

$data = Get-AbkDataRootPath -AppRoot $AppRoot -Root $Root
$store = Join-Path $data 'Tunnel\SSH\clients'

if ($Describe) {
    $known = @(Get-ChildItem -LiteralPath $store -Filter '*.pub' -ErrorAction SilentlyContinue | ForEach-Object { $_.BaseName })
    [ordered]@{ guess = [string](Get-AbkSuggestedName); known = $known; user = $env:USERNAME; computer = $env:COMPUTERNAME } | ConvertTo-Json -Compress
    exit 0
}

$Name = $Name.Trim()
if (-not (Test-AbkClientName -Name $Name)) {
    Write-Host ('[keys] the name is not fit: {0}' -f $Name)
    Write-Host '[keys] fit are lower-case Latin letters, digits, dash and underscore'
    exit 1
}
if (-not (Test-Path -LiteralPath $data -PathType Container)) { Write-Host ('[keys] no data folder: {0}' -f $data); exit 1 }
if (-not $SshDir) { $SshDir = Join-Path $HOME '.ssh' }
$names = @($Name, ($Name + '_ed25519'))
$keys = @($names | ForEach-Object { Join-Path $SshDir $_ } | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf })
if ($keys.Count -gt 1) { throw ('Ambiguous private key for CLIENTS name: ' + $Name) }
$key = if ($keys.Count) { $keys[0] } else { Join-Path $SshDir $Name }
$kit = Join-Path $data 'Tunnel\Export\SSH'
if (-not $keys.Count) {
    foreach ($candidate in $names) {
        if ((Test-Path -LiteralPath (Join-Path $store $candidate)) -or (Test-Path -LiteralPath (Join-Path $store ($candidate + '.pub'))) -or
            (Test-Path -LiteralPath (Join-Path $kit $candidate)) -or (Test-Path -LiteralPath (Join-Path $kit ($candidate + '.pub')))) {
            throw 'This CLIENTS identity already exists in DATA. Run IMPORT KEYS before generating a replacement.'
        }
    }
    New-Item -ItemType Directory -Path $SshDir -Force | Out-Null
    $made = New-AbkKeyPair -Path $key -Comment $Name -Type $Type -DataRoot $data
    if (-not $made.Ok) { throw ($made.Said -join ' ') }
    Write-Host ('made: {0}' -f $key)
} else { Write-Host ('already there: {0}' -f $key) }

$tools = Resolve-AbkOpenSsh -DataRoot $data -Require ssh-keygen
$nameOnDisk = [IO.Path]::GetFileName($key)
$public = $key + '.pub'
if (-not (Test-Path -LiteralPath $public -PathType Leaf) -and $nameOnDisk -ne $Name) {
    $legacy = Join-Path $SshDir ($Name + '.pub')
    if ((Test-Path -LiteralPath $legacy -PathType Leaf) -and (Find-AbkPrivateHalf (Get-Item -LiteralPath $legacy)) -eq $key) {
        $public = $legacy
    }
}
$pub = Read-AbkPublicKey -Path $public
if (-not $pub) { throw 'The profile is missing the matching public key or its format is unsupported' }
if ($PSBoundParameters.ContainsKey('Type') -and $pub.Type -cne (Get-AbkClientKeyFormat $Type).Public) {
    throw 'The existing key has a different type. Choose a separate CLIENTS name for a new key.'
}
foreach ($folder in $store,$kit) {
    $target = Join-Path $folder $nameOnDisk
    $publicName = if ($folder -eq $store -and $nameOnDisk -ne $Name) { $Name + '.pub' } else { $nameOnDisk + '.pub' }
    $toPublic = Join-Path $folder $publicName
    if ((Test-Path -LiteralPath $target) -and (Get-FileHash -LiteralPath $target).Hash -ne (Get-FileHash -LiteralPath $key).Hash) {
        throw ('Another private key is already kept under the name ' + $nameOnDisk)
    }
    if ((Test-Path -LiteralPath $toPublic) -and $pub.Body -cne (Read-AbkPublicKey $toPublic).Body) {
        throw ('Another public key is already kept under the name ' + $publicName)
    }
}
foreach ($folder in $store,$kit) {
    $target = Join-Path $folder $nameOnDisk
    $publicName = if ($folder -eq $store -and $nameOnDisk -ne $Name) { $Name + '.pub' } else { $nameOnDisk + '.pub' }
    $parameters = @{ Private=$key; Public=$public; ToPrivate=$target; ToPublic=(Join-Path $folder $publicName); Keygen=$tools.Keygen }
    $status = Copy-AbkVerifiedKeyPair @parameters
    Write-Host ('{0}: {1}' -f $status, $target)
}
exit 0
