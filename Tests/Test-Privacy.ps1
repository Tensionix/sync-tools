# Offline. Never read credentials, system profiles or DATA. Report only paths and rule names.
$ErrorActionPreference = 'Stop'
$app = Split-Path -Parent $PSScriptRoot
$issues = [Collections.Generic.List[string]]::new()
$forbidden = '^(?:diagnostics\.json|trusted-networks\.txt|routes\.txt|rclone\.conf|.*\.credentials(?:\.json)?|credentials\.json|auth\.json|clouds\.(?:key|conf)|known_hosts(?:_forgejo)?|authorized_keys|targets\.json|mirror\.json|agent\.json|\.env|.*\.pem|.*\.ppk|.*\.pfx|.*\.key|.*ed25519|id_rsa)(?:\.bak|\.old)?$'
$checks = @{
    machineNetwork='(?<![\d.])(?:10\.\d{1,3}|192\.168|172\.(?:1[6-9]|2\d|3[01]))\.\d{1,3}\.(?:\d{1,3}|x|\*)(?![\d.])'
    localRelease='(?i)/[a-z]:/Releases/_archives_private_'
    key='-----BEGIN (?:OPENSSH |RSA |EC |DSA |ENCRYPTED )?PRIVATE KEY-----\s+[a-zA-Z0-9+/]{20,}'
    token='(?:gh[pousr]_[A-Za-z0-9]{28,}|github_pat_[\w]{38,}|(?:AKIA|ASIA)[A-Z0-9]{16}|sk-(?:proj-|ant-)?[A-Za-z0-9_-]{35,}|ya29\.[\w.-]{30,}|xox[baprs]-[A-Za-z0-9-]{15,}|[0-9]{8,12}:[A-Za-z0-9_-]{34,}|eyJ[A-Za-z0-9_-]{16,}\.eyJ[A-Za-z0-9_-]{12,}\.[A-Za-z0-9_-]{8,})'
    embedded='(?i)https?://[A-Za-z0-9_%@.-]+:[^\s@/]{4,}@|[a-f0-9]{32}\.r2\.cloudflarestorage\.com|(?:ssh-ed25519|ssh-rsa|ecdsa-sha2-\S+)\s+AAAA[A-Za-z0-9+/]{28,}'
    assignment='(?i)(?:access[_-]?key(?:_id)?|secret[_-]?(?:access[_-]?)?key|auth[_-]?token|password|client_secret|api[_-]?key|token|passphrase|bearer|refresh_token|account_id|authorization|access_token|x-amz-signature|x-amz-credential)["'']?\s*[:=]\s*["'']?(?:bearer\s+)?(?=[a-zA-Z0-9+.%~/_=-]*[0-9])[a-zA-Z0-9+.%~/_=-]{18,}'
}
$seen = 0
function Test-ProgramTree([string]$dir) {
    foreach ($item in Get-ChildItem -LiteralPath $dir -Force) {
        $rel = [IO.Path]::GetRelativePath($app,$item.FullName)
        if ($rel -in '.git','._runtime','Source\bin','Source\obj','Source\Ps\bin','Source\Ps\obj','Engine\__pycache__') { continue }
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { $issues.Add("link $rel"); continue }
        if ($item.PSIsContainer) { Test-ProgramTree $item.FullName; continue }
        if ($item.Name -match $forbidden -or $rel -like 'config\rclone\*' -or $item.Extension -eq '.log') {
            $issues.Add("private file $rel")
            continue
        }
        # The vendor manuals include example API keys. Only inspect our own text.
        if ($rel -match '^(Tools|licenses|Recovery)\\|^App\\(?!config\\)' -or
            $item.Extension -notin '.md','.txt','.cmd','.json','.conf','.ps1','.psm1','.psd1','.cs','.axaml','.py','.csproj','.xml') { continue }
        $script:seen++
        $body = [IO.File]::ReadAllText($item.FullName)
        foreach ($rule in $checks.Keys) {
            # Synthetic tests and generated .NET assembly versions are not machine addresses.
            if ($rule -eq 'machineNetwork' -and $rel -match '^(Tests\\|GateClient\\(bin\\|obj\\|Checks\.cs$))') { continue }
            if ($body -cmatch $checks[$rule]) { $issues.Add("$rule $rel") }
        }
        if ($rel -eq 'config\profile.json') {
            $fields = ($body | ConvertFrom-Json).PSObject.Properties.Name
            if ($fields | Where-Object { $_ -notin 'dataRoot','profile' }) { $issues.Add("profile fields $rel") }
        }
    }
}
Test-ProgramTree $app
if ($issues.Count) { $issues; exit 1 }
if ($seen -lt 100) { throw 'Incomplete project scan' }
Write-Host "Privacy checks passed. $seen text files inspected."
exit 0
