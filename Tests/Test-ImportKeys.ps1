#requires -Version 5.1
[CmdletBinding()]
param([string]$AppRoot = '')
$ErrorActionPreference = 'Stop'
if (-not $AppRoot) { $AppRoot = Split-Path -Parent $PSScriptRoot }
$failed = 0
function Check([bool]$Ok, [string]$Message) {
    if ($Ok) { Write-Host ('PASS ' + $Message) }
    else { Write-Host ('FAIL ' + $Message); $script:failed++ }
}
function Put([string]$Path, [string]$Text) {
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $Path))
    [IO.File]::WriteAllText($Path, $Text, [Text.UTF8Encoding]::new($Path.EndsWith('.ps1')))
}
$lab = Join-Path ([IO.Path]::GetTempPath()) ('abk-import-force-' + [guid]::NewGuid().ToString('N'))
$fixtureApp = Join-Path $lab 'program'
$fixtureScript = Join-Path $fixtureApp 'Engine\Scripts\Import-AudionKeys.ps1'
$exportScript = Join-Path $fixtureApp 'Engine\Scripts\Export-AudionKeys.ps1'
$hostExe = (Get-Process -Id $PID).Path
$readOnlyFixture = ''
function New-Case([string]$Name) {
    $dir = Join-Path $lab $Name
    $data = Join-Path $dir 'data'
    $profile = Join-Path $dir 'profile'
    Put (Join-Path $profile 'config') "# synthetic profile`r`n"
    $store = Join-Path $data 'Tunnel\Export\SSH'
    [void][IO.Directory]::CreateDirectory($store)
    foreach ($key in @('a_test', 'z_test')) {
        Copy-Item -LiteralPath $seedNew[$key] -Destination (Join-Path $store $key)
        Copy-Item -LiteralPath ($seedNew[$key] + '.pub') -Destination (Join-Path $store ($key + '.pub'))
    }
    Copy-Item -LiteralPath $seedOld -Destination (Join-Path $profile 'a_test')
    Copy-Item -LiteralPath ($seedOld + '.pub') -Destination (Join-Path $profile 'a_test.pub')
    return @{ Dir=$dir; Data=$data; Profile=$profile; Key=(Join-Path $profile 'a_test') }
}
function Same([string]$Path, [string]$Other) {
    return (Test-Path -LiteralPath $Path) -and (Get-FileHash -LiteralPath $Path).Hash -eq (Get-FileHash -LiteralPath $Other).Hash
}
function Run-Import($Case, [string]$Options, [switch]$Export) {
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = $hostExe
    $scriptPath = if ($Export) { $exportScript } else { $fixtureScript }
    $command = '[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false); & ''' +
        $scriptPath.Replace("'", "''") + ''' -Root ''' + $Case.Data.Replace("'", "''") + ''' ' + $Options
    $info.Arguments = '-NoProfile -ExecutionPolicy Bypass -EncodedCommand ' + [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($command))
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.EnvironmentVariables.Remove('PSModulePath')
    $info.EnvironmentVariables['ABK_IMPORT_TEST_PROFILE'] = $Case.Profile
    $process = [Diagnostics.Process]::Start($info)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(30000)) { $process.Kill(); throw 'Import fixture timed out' }
        $output = $stdout.Result + $stderr.Result
        Put (Join-Path $Case.Dir 'run.log') $output
        return @{ Exit=$process.ExitCode; Output=$output }
    } finally { $process.Dispose() }
}
try {
    $source = [IO.File]::ReadAllText((Join-Path $AppRoot 'Engine\Scripts\Import-AudionKeys.ps1'))
    $anchor = '$SshDir = Join-Path $HOME ''.ssh'''
    if ([regex]::Matches($source, [regex]::Escape($anchor)).Count -ne 1) { throw 'Profile isolation anchor changed' }
    # Run the entire script with both profile writes and legacy host discovery isolated.
    $source = $source.Replace($anchor, '$SshDir = $env:ABK_IMPORT_TEST_PROFILE')
    $lookup = 'Get-AbkSecondVps -AppRoot $AppRoot -DataRoot $Root'
    if ([regex]::Matches($source, [regex]::Escape($lookup)).Count -ne 1) { throw 'SSH discovery isolation anchor changed' }
    Put $fixtureScript ($source.Replace($lookup, $lookup + ' -SshConfig $SshConfig'))
    $source = [IO.File]::ReadAllText((Join-Path $AppRoot 'Engine\Scripts\Export-AudionKeys.ps1'))
    if ([regex]::Matches($source, [regex]::Escape($anchor)).Count -ne 1) { throw 'Export profile isolation anchor changed' }
    Put $exportScript ($source.Replace($anchor, '$SshDir = $env:ABK_IMPORT_TEST_PROFILE'))
    foreach ($name in @('Secrets.ps1', 'Targets.ps1', 'DataRoot.ps1', 'SshProfile.ps1', 'KeyPair.ps1', 'SshKeyStorage.ps1', 'OpenSshTools.ps1')) {
        Copy-Item -LiteralPath (Join-Path $AppRoot ('Engine\' + $name)) -Destination (Join-Path $fixtureApp ('Engine\' + $name))
    }
    . (Join-Path $AppRoot 'Engine\SshKeyStorage.ps1')
    $seedNew = @{ a_test=(Join-Path $lab 'seed-new-ed'); z_test=(Join-Path $lab 'seed-new-p384') }
    $seedOld = Join-Path $lab 'seed-old-ed'
    if (-not (New-AbkKeyPair -Path $seedNew.a_test -Comment fixture).Ok -or
        -not (New-AbkKeyPair -Path $seedNew.z_test -Type ecdsa-p384 -Comment fixture).Ok -or
        -not (New-AbkKeyPair -Path $seedOld -Comment fixture).Ok) { throw 'Cannot prepare synthetic key pairs' }

    $case = New-Case 'identical-readonly'
    Copy-Item -LiteralPath $seedNew.a_test -Destination $case.Key -Force
    Copy-Item -LiteralPath ($seedNew.a_test + '.pub') -Destination ($case.Key + '.pub') -Force
    (Get-Item -LiteralPath $case.Key).LastWriteTimeUtc = [datetime]'2020-01-02T03:04:05Z'
    if (-not (Protect-AbkSshPrivateKey $case.Key)) { throw 'Cannot protect fixture' }
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    & icacls.exe $case.Key /grant:r ('*' + $sid + ':R') /Q | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Cannot make fixture read-only' }
    $readOnlyFixture = $case.Key
    $beforeAcl = (Get-Acl -LiteralPath $case.Key).Sddl
    $beforeTime = (Get-Item -LiteralPath $case.Key).LastWriteTimeUtc
    $handle = [IO.File]::Open($case.Key, 'Open', 'Read', 'Read')
    try { $result = Run-Import $case '-Force' } finally { $handle.Dispose() }
    Check ($result.Exit -eq 0) 'Force succeeds with an identical read-only key'
    Check ((Get-Acl -LiteralPath $case.Key).Sddl -eq $beforeAcl -and (Get-Item -LiteralPath $case.Key).LastWriteTimeUtc -eq $beforeTime) 'identical key keeps its ACL and modification time'
    $p384 = Join-Path $case.Profile 'z_test'
    Check ((Same $p384 $seedNew.z_test) -and (Read-AbkPublicKey ($p384 + '.pub')).Type -eq 'ecdsa-sha2-nistp384') 'P-384 is imported without changing the private bytes'

    $freshData = Join-Path $lab 'roundtrip-data'
    $freshProfile = Join-Path $lab 'roundtrip-profile'
    [void][IO.Directory]::CreateDirectory($freshData)
    $tools = Resolve-AbkOpenSsh
    $modern = Join-Path $case.Profile 'ml_test'
    $modernAvailable = 'ssh-mldsa44-ed25519' -cin @(Get-AbkOpenSshCapability $tools.Ssh 'key')
    if ($modernAvailable) {
        Check (New-AbkKeyPair -Path $modern -Type mldsa44-ed25519 -Comment fixture).Ok 'current ML-DSA generates a client pair'
    }
    $result = Run-Import @{ Dir=$case.Dir; Data=$freshData; Profile=$case.Profile } '' -Export
    $exported = Join-Path $freshData 'Tunnel\Export\SSH\z_test'
    Check ($result.Exit -eq 0 -and (Same $exported $p384) -and (Same ($exported + '.pub') ($p384 + '.pub'))) 'P-384 export preserves both halves'
    $result = Run-Import @{ Dir=$case.Dir; Data=$freshData; Profile=$freshProfile } ''
    $imported = Join-Path $freshProfile 'z_test'
    Check ($result.Exit -eq 0 -and (Same $imported $p384) -and (Same ($imported + '.pub') ($p384 + '.pub'))) 'P-384 import from the new export preserves both halves'
    if ($modernAvailable) {
        $imported = Join-Path $freshProfile 'ml_test'
        Check ((Same $imported $modern) -and (Same ($imported + '.pub') ($modern + '.pub'))) 'current ML-DSA export and import preserve both halves'
    } else { Write-Host 'SKIP actual ML-DSA export/import: the selected client does not support the current format.' }

    $case = New-Case 'legacy-name'
    $private = Join-Path $case.Data 'Tunnel\Export\SSH\a_test'
    [IO.File]::Move($private, ($private + '_ed25519'))
    $result = Run-Import $case ''
    $imported = Join-Path $case.Profile 'a_test_ed25519'
    Check ($result.Exit -eq 0 -and (Same $imported $seedNew.a_test) -and (Same ($imported + '.pub') ($seedNew.a_test + '.pub'))) 'legacy split-name Ed25519 preserves the private name and both halves'

    $case = New-Case 'different-public-half'
    $public = Join-Path $case.Data 'Tunnel\Export\SSH\a_test.pub'
    Copy-Item -LiteralPath ($seedOld + '.pub') -Destination $public -Force
    $result = Run-Import $case '-Force'
    Check ($result.Exit -eq 1 -and $result.Output -match 'halves differ' -and (Same $case.Key $seedOld) -and
        (Same ($case.Key + '.pub') ($seedOld + '.pub'))) 'a mismatched source pair leaves the previous pair intact'

    $case = New-Case 'different-existing-algorithm'
    Copy-Item -LiteralPath $seedNew.z_test -Destination $case.Key -Force
    Copy-Item -LiteralPath ($seedNew.z_test + '.pub') -Destination ($case.Key + '.pub') -Force
    $result = Run-Import $case '-Force'
    Check ($result.Exit -eq 1 -and $result.Output -match 'type disagrees' -and (Same $case.Key $seedNew.z_test) -and
        (Same ($case.Key + '.pub') ($seedNew.z_test + '.pub'))) 'even Force preserves an existing pair of a different algorithm'

    $git = (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source
    $case = New-Case 'git ремонт'
    $relative = 'Tunnel/SSH/servers/пара связи'
    $forgejo = Join-Path $case.Data $relative
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $forgejo))
    Copy-Item -LiteralPath $seedNew.z_test -Destination $forgejo
    Put (Join-Path $case.Data 'config\mirror.json') ((@{ forgejo=@{ identity=$relative } } | ConvertTo-Json -Compress))
    $checkout = Join-Path $case.Data 'legacy checkout'
    if ((Invoke-AbkOpenSshLocal $git @('init','--quiet',$checkout)).Code -ne 0) { throw 'Cannot prepare git repair fixture' }
    $config = @('-C',$checkout,'config')
    $command = 'ssh -i "X:/old fixtures/missing" -J audion-vps'
    if ((Invoke-AbkOpenSshLocal $git ($config + @('core.sshCommand',$command))).Code -ne 0) { throw 'Cannot prepare old git command' }
    $result = Run-Import $case '-Check'
    $read = $config + @('--get','core.sshCommand')
    Check ($result.Exit -eq 0 -and (Invoke-AbkOpenSshLocal $git $read).Out.Trim() -eq $command) 'Check leaves the git command intact'
    $result = Run-Import $case ''
    $fixed = (Invoke-AbkOpenSshLocal $git $read).Out.Trim()
    $identityRecorded = $fixed.Contains($forgejo.Replace('\','/'))
    $clientRecorded = $fixed.Contains($tools.Ssh.Replace('\','/'))
    $jumpRecorded = $fixed.Contains('"[%h]:%p" "audion-vps"')
    $strictCount = [regex]::Matches($fixed,'StrictHostKeyChecking=yes').Count
    Check ($result.Exit -eq 0 -and $identityRecorded -and $clientRecorded -and $jumpRecorded -and $strictCount -eq 2) `
        ('legacy git repair preserves Unicode paths and strict trust on both hops (exit {0}, identity {1}, client {2}, jump {3}, strict {4})' -f
            $result.Exit,$identityRecorded,$clientRecorded,$jumpRecorded,$strictCount)
    if ((Invoke-AbkOpenSshLocal $git ($config + @('core.sshCommand',$command))).Code -ne 0) { throw 'Cannot prepare locked git config' }
    Put (Join-Path $checkout '.git\config.lock') 'synthetic git lock'
    $result = Run-Import $case ''
    Check ($result.Exit -eq 1 -and $result.Output -match 'could not repair the SSH command' -and
        (Invoke-AbkOpenSshLocal $git $read).Out.Trim() -eq $command) 'a git refusal is reported and leaves the existing command in place'

    $case = New-Case 'changed'
    $result = Run-Import $case '-Force'
    Check ($result.Exit -eq 0 -and (Same $case.Key $seedNew.a_test)) 'Force replaces different content of the same length'

    $case = New-Case 'kept'
    $result = Run-Import $case ''
    Check ($result.Exit -eq 0 -and (Same $case.Key $seedOld)) 'without Force existing content stays intact'

    $case = New-Case 'dry-run'
    $beforeAcl = (Get-Acl -LiteralPath $case.Key).Sddl
    $beforeTime = (Get-Item -LiteralPath $case.Key).LastWriteTimeUtc
    $result = Run-Import $case '-Force -Check'
    Check ($result.Exit -eq 0 -and (Same $case.Key $seedOld) -and (Get-Acl -LiteralPath $case.Key).Sddl -eq $beforeAcl -and (Get-Item -LiteralPath $case.Key).LastWriteTimeUtc -eq $beforeTime -and -not (Test-Path -LiteralPath (Join-Path $case.Profile 'z_test'))) 'Force Check changes neither bytes, ACL, timestamps nor missing keys'

    $case = New-Case 'locked-key'
    $handle = [IO.File]::Open($case.Key, 'Open', 'Read', 'Read')
    try { $result = Run-Import $case '-Force' } finally { $handle.Dispose() }
    Check ($result.Exit -eq 1 -and $result.Output -match 'failed: 1 - import is incomplete') 'failed overwrite is reported with a nonzero exit code'
    Check ((Same $case.Key $seedOld) -and (Same ($case.Key + '.pub') ($seedOld + '.pub'))) 'failed private copy leaves its public half unchanged'
    Check (Test-Path -LiteralPath (Join-Path $case.Profile 'z_test')) 'one failed key does not stop the next pair'

    # After a clean reinstall of Windows the account has a new SID, and DATA still carries explicit
    # entries of the previous one. icacls cannot remove a SID that maps to no name (08.11.2026, BASE).
    $case = New-Case 'vanished-account'
    $sourceKey = Join-Path $case.Data 'Tunnel\Export\SSH\a_test'
    $vanished = 'S-1-5-21-1-2-3-1000'
    $item = Get-Item -LiteralPath $sourceKey
    $native = $null -ne $item.PSObject.Methods['GetAccessControl']
    $sections = [Security.AccessControl.AccessControlSections]::Access
    $acl = if ($native) { $item.GetAccessControl($sections) } else { [IO.FileSystemAclExtensions]::GetAccessControl($item, $sections) }
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]::new($vanished), 'FullControl', 'Allow'))
    if ($native) { $item.SetAccessControl($acl) } else { [IO.FileSystemAclExtensions]::SetAccessControl($item, $acl) }
    if ((Test-AbkSecretAcl -Path $sourceKey) -notcontains $vanished) { throw 'Cannot give the fixture an entry of a vanished account' }
    $result = Run-Import $case ''
    Check ($result.Exit -eq 0 -and (Test-AbkSshPrivateKeyAcl -Path $sourceKey)) 'source key with an entry of a vanished account is protected, import completes'

    $case = New-Case 'locked-credentials'
    Put (Join-Path $case.Data 'Tunnel\Export\rclone\r2.credentials') 'NEW synthetic credentials'
    $credentials = Join-Path $case.Data 'config\rclone\r2.credentials'
    Put $credentials 'OLD synthetic credentials'
    $handle = [IO.File]::Open($credentials, 'Open', 'Read', 'Read')
    try { $result = Run-Import $case '-Force' } finally { $handle.Dispose() }
    Check ($result.Exit -eq 1 -and (Test-Path -LiteralPath (Join-Path $case.Profile 'z_test')) -and [IO.File]::ReadAllText($credentials) -eq 'OLD synthetic credentials') 'one failed credential file does not stop SSH imports'
} finally {
    $resolved = [IO.Path]::GetFullPath($lab)
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
    if (-not $resolved.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase) -or (Split-Path -Leaf $resolved) -notlike 'abk-import-force-*') { throw 'Unsafe fixture cleanup' }
    if ($readOnlyFixture -and (Test-Path -LiteralPath $readOnlyFixture)) {
        if (-not (Protect-AbkSecret -Path $readOnlyFixture)) { throw 'Cannot restore fixture write access for cleanup' }
    }
    if (Test-Path -LiteralPath $resolved) { Remove-Item -LiteralPath $resolved -Recurse -Force }
}
if ($failed) { throw ('Failed import checks: ' + $failed) }
Write-Host 'All import checks passed.'
