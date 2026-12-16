# Chat and command line

[Русский](AGENT_RU.md) · Agent instructions in the program folder — `SKILL.md` · [Script reference](Agent/REFERENCE.md)

## Quick start

Ask an agent with local computer access to check the latest backup, preview an update or copy D:\Reports into Documents on HOME. Point a new agent to the root `SKILL.md`. No MCP service or open window is required. Network operations connect on demand using the machine's configured DATA.

```powershell
$cli = Join-Path $PWD 'Runs\agent.cmd'
& $cli help --json
& $cli status --json
& $cli machines --json
& $cli diagnose home: --json
& $cli list home:Documents --json
& $cli r2 known --json
& $cli r2 buckets --json
& $cli r2 list r2:example-bucket/docs --json
```

`status` reports paths, prerequisites and alias names. `machines` lists configured SFTP routes. `diagnose` inspects the local environment. With a target it reads one directory level without returning names or changing routes and settings. Select the exact route reported by `machines`. `r2 known` lists destinations from local aliases offline. A token with access to one bucket may lack permission to list all buckets. `list` returns up to 200 entries. Narrow the prefix if `truncated` is true.

DATA comes from `--root "D:\Data"`, the saved profile or a unique adjacent folder. Optionally add `config\agent.json` in DATA using the [sample](../config/agent.sample.json). Store only names and paths. Use `"@reports"` for `"reports": "r2:example-bucket/reports"`. Shell metacharacters such as `%` and `&` may change arguments. For arbitrary names call `& .\Engine\Agent.ps1 @arguments` in bundled PowerShell with a string array. Never interpolate chat text into a shell command.

For STORAGE panels set the bucket roots in `aliases` under `backup`, `releases`, `share`, `media` and `vault`. Only configured destinations appear. If `backup` is absent, the application checks `bucket` in `DATA/config/mirror.json`. PRIVATE BACKUP uses its `Projects` prefix and the snapshot panel uses `daily`. Aliases grant no permissions. Public links require buckets that match their respective sites.

Window and network logs go to `DATA/logs`, and rclone cache to `DATA/._runtime`. The application stores the DATA pointer and display preferences. OpenSSH also uses the Windows profile. Keep working keys and tokens outside the application.

## Files and folders

```powershell
& $cli copy 'D:\Reports' 'home:Documents' --dry-run --json
& $cli copy 'D:\Reports' 'home:Documents' --json
& $cli compare 'D:\Reports' 'home:Documents' --json
& $cli r2 upload 'D:\May.pdf' 'r2:example-bucket/docs' --json
& $cli r2 download 'r2:example-bucket/docs/May.pdf' 'D:\Inbox' --json
```

Use absolute local paths. The destination is a parent folder. The first three commands target `home:Documents/Reports`. Separate remote path segments with `/`. Local copies and one remote endpoint are supported. Application and DATA folders are protected. Links, overlapping paths, whole bucket transfers and uploads to a bucket root are refused. R2 stores objects and may omit empty folders.

Before writing, `copy`, `r2 upload` and `r2 download` check the names and actions in the plan again. A changed list stops the command with `error=conflict` and exit 3 even with `--overwrite`. Review a new plan. Both checks run within one command. A separate `--dry-run` does not reserve files, and content changes that leave names and actions unchanged can go undetected.

`plan` gives rclone estimates of new, changed and matching files. Conflicts block transfer unless explicitly authorized with `--overwrite`. Extras remain. Verification reads the contents back, which can add time and traffic. `compare` checks one way and ignores destination extras. Without a common hash, preview may rely on size alone. Failed verification does not roll back writes. Check the destination before retrying. See the script reference for BISYNC, panel MIR and cloud sessions.

## Backups and updates

`backup status` reads the latest BACKUP-CATALOG.json. `backup verify` checks archive and payload SHA-256, checkout HEADs, publication hashes and installed mirror refs, HEADs and fsck against the recorded scope. It cannot establish server freshness or detect every working tree edit.

`sync all --dry-run` requests MAIN VPS inventory. `sync project "Folder name" --dry-run` also validates the selection. Omit `--dry-run` to apply. [MIR](SYNC_ALL_EN.md) replaces local edits and removes extras within managed folders. A selective run still verifies all inputs, installs the snapshot and replaces the shared catalog with a report for the selection. Requires Git, OpenSSH and Python 3.10+. The `sync project` preview must contain exactly the requested project. A wider selection returns `invalid_inventory` before writing. A scope mismatch in the final receipt returns `invalid_catalog` after the job ran. Check `writeStarted` and DATA before retrying.

`backup private "D:\Releases"` previews PRIVATE BACKUP. Add `--publish` only with explicit authorization. The existing job synchronizes today's archives, checks names and sizes and retains one snapshot when project coverage permits. Inspect `mayRemove` before writing and `removed` and `rotationWarning` afterwards. A single `--publish` invocation rechecks its own plan before uploading. Separate calls are independent. The check covers archive names, sizes and modification times, path, date and snapshot list. It does not hash archive contents.

For SFTP copies involving paths such as `machine:/S:/work`, a changed or lost root ID stops the transfer with `conflict` and exit code 3. If no ID was ever provided, path and plan checks still apply but cannot establish physical drive identity.

## Results

`--json` returns one UTF-8 object. Exit 0 and `ok=true` mean the command succeeded. `dryRun=true` indicates a preview. `matches=false` reports differences. `verified` describes verification. Inspect `stage`, `error` and `toolExit` on failure. Exit 2 indicates refused input, 3 a preview conflict and 1 an execution failure. With `writeStarted=true`, some changes may already be present. Keep trust checks and keys intact on `access_denied` or `host_key_failed`.
