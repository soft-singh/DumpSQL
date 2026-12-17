# dsql.exe – command line and API for other programs

`dsql.exe` is the command line version of DumpSQL. It sits next to `DumpSQL.exe` in the same folder and uses the
same libraries, the same saved sessions and the same job files. Use it from:

- batch files, PowerShell scripts and the Windows Task Scheduler,
- your own programs (C#, Python, Node.js, PHP, Delphi …): start `dsql.exe`, read its JSON output line by line and
  look at the exit code.

There is no server, port or DLL to link against: the interface is **command line arguments in, JSON Lines out**.

---

## 1. Calling convention

```
dsql <command> [options] [--json]
dsql request <file.json | ->          the options as one JSON object (file, or "-" for standard input)
dsql help                             all commands and options
dsql --version
```

- Options are `--name value`, `--name=value` or, for switches, just `--name`.
- Lists are comma separated: `--tables orders,customers,sales.*` (`*` and `?` are wildcards).
- `--json` switches the output to JSON Lines (see section 3). Always use it from programs.
- `--quiet` (text mode only) prints only warnings, errors and the result.

### Exit codes

| Code | Meaning | What to do |
|---|---|---|
| `0` | Completed | – |
| `1` | Failed (connection lost and retries used up, SQL error, file error …) | Read `error` in the result line; the job can usually be resumed with `dsql run <job file>` |
| `2` | Wrong arguments (unknown command, missing option, bad value) | Fix the call; nothing was started |
| `3` | Stopped / not finished (Ctrl+C, stopped from outside, outside the time window) | Run `dsql run <job file>` later: it continues where it stopped |

---

## 2. Commands

### Jobs (resumable)

Every job writes its progress to a job file (`*.dsjob`) after each chunk. If it stops for any reason,
`dsql run <job file>` (or *File → Open job file* in DumpSQL) continues from there – on this PC or on another one.

| Command | Purpose | Main options |
|---|---|---|
| `backup` | Database → backup folder or `.sql` file | `--source <conn> --database <db> [--out <folder \| file.sql[.gz]>] [--format binary\|sql] [--compression gzip\|brotli\|none] [--restart]` |
| `restore` | Backup folder or `.sql` file → server | `--in <folder \| file.sql[.gz]> --target <conn> [--database <db>] [--mode create-if-missing\|drop-and-create\|truncate\|append]` |
| `transfer` | Server → server (any engines) | `--source <conn> --source-database <db> --target <conn> [--target-database <db>] [--mode …]` |
| `run-sql` | Run a large `.sql` / `.sql.gz` script in batches | `--file <script> --target <conn> --database <db> [--continue-on-error]` |
| `export-sql` | Backup folder → one `.sql` file | `--in <folder> [--out <file.sql[.gz]>] [--dialect …] [--rows N] [--no-data] [--keep-existing]` |
| `run` | Run or resume a job file (also one made in DumpSQL.exe) | `<job file \| backup folder \| file.sql> [--restart]` |

**Backup formats**

| `--format` | Result | Read by |
|---|---|---|
| `binary` (default) | Folder of compact typed chunk files (`.dsb`) | DumpSQL / dsql only – restores into **any** engine, also when the backup was not completed; `export-sql` turns it into a `.sql` file at any time |
| `sql` | **One** `.sql` file and nothing else (like HeidiSQL) | Any tool: HeidiSQL (*File → Run SQL file*), `mysql`, `sqlcmd`, `sqlite3`, DumpSQL |

With `--format sql`, `--out` names the file: `--out D:\Backups\shop.sql` (or `.sql.gz`). A folder gives
`<folder>\<database>.sql`; without `--out` it is `<database>_<dd-MM-yyyy_HHmm>.sql` (e.g. `cms_17-12-2026_1706.sql`) in the current folder. The data is
still downloaded in resumable chunks into a work folder `<file>.parts`; at the end they are joined into the file and the
work folder is removed. The job file is kept in DumpSQL's jobs folder (or `--job-file`); `dsql run D:\Backups\shop.sql`
continues a stopped backup. Starting another backup into the same file while an unfinished one exists is refused
(exit code 2) unless `--restart` is given. Extra options for `--format sql`:

- `--dialect mariadb|mysql|sqlserver|sqlite` – the SQL dialect of the file (default: the source engine).
- `--keep-chunks` – keep the `<file>.parts` folder too, so DumpSQL can also restore it into another engine.
- `--create-database` / `--drop-database` – start the file with `CREATE DATABASE IF NOT EXISTS` (or `DROP` + `CREATE`)
  and `USE`, like HeidiSQL's export, so it runs without selecting a database first. `--database-name N` changes the name.
- `--compression gzip` gives a `.sql.gz` (default for this format: none, a plain `.sql`; the extension of `--out` also decides it).

(`--single-file` is the older spelling of `--format sql` and still works.)

MySQL/MariaDB `TIMESTAMP` values are read and written in UTC by every job, so they keep the same moment across
servers in different time zones (`DATETIME` is never shifted). See *Time zones* in the user guide.

### Information

| Command | Answer (`data` line, see 3.4) |
|---|---|
| `status <job file \| backup folder>` | State of a job; exit code 0 = completed, 1 = failed, 3 = not finished |
| `backup-info <backup folder>` | Contents of a backup: engine, format, tables, row counts, complete or not |
| `sessions` | Sessions saved in DumpSQL (passwords are never shown) |
| `databases --source <conn>` | Databases on a server |
| `tables --source <conn> --database <db> [--views]` | Tables (and views) of a database |

### Common options (all jobs)

| Option | Meaning |
|---|---|
| `--tables a,b,sales.*` / `--exclude log_*` | Tables to include / leave out |
| `--no-data` `--no-schema` `--no-objects` `--no-indexes` `--no-foreign-keys` | Leave parts out |
| `--chunk-rows N` | Rows per query and per chunk (smaller = lighter on the server) |
| `--delay-ms N` | Pause between chunks |
| `--rows-per-second N` | Speed limit |
| `--pause-after-rows N --pause-minutes M` | Automatic pause |
| `--window 01:00-06:00` | Only work inside this daily time window (local time) |
| `--read-committed` | Read with locks (default: without locks, `NOLOCK` / `READ UNCOMMITTED`) |
| `--retries N --retry-delay S` | Reconnect after a connection loss |
| `--target-schema S` | SQL Server target schema |
| `--name "job name"` `--job-file <path>` | Name and place of the job file |

---

## 3. Output with `--json`

Every line on **stdout** is one complete JSON object. Read stdout line by line; each line has a `type`:

| `type` | When |
|---|---|
| `log` | Messages, with `level` = `info`, `warning` or `error` |
| `progress` | After every chunk |
| `status` | The job changed state |
| `data` | Answer of an information command |
| `result` | **Always the last line** of a job command (also on errors) |

Property names are camelCase, values that are not known are left out, times are ISO 8601.

### 3.1 log

```json
{"type":"log","time":"2026-12-12T10:37:10.0342468+05:30","level":"info","message":"Table customers: starting"}
```

### 3.2 progress

```json
{"type":"progress","table":"orders","tableRows":3000,"tableTotal":5000,"rows":5000,"totalRows":7000,"percent":71.4,
 "bytes":83378,"rowsPerSecond":12500.0,"tablesDone":1,"tablesTotal":2}
```

`tableTotal`, `totalRows` and `percent` are estimates from the server's statistics; they may be missing.

### 3.3 status

```json
{"type":"status","status":"Running"}
{"type":"status","status":"AutoPaused","detail":"Pausing 5 minutes after 1,000,000 rows"}
```

Values: `Scheduled`, `Running`, `Paused`, `AutoPaused`, `WaitingWindow`, `Retrying`, `Completed`, `Failed`, `Stopped`.

### 3.4 data

```json
{"type":"data","kind":"tables","data":[{"name":"customers","isView":false},{"name":"orders","isView":false}]}
{"type":"data","kind":"status","data":{"name":"Backup shop","type":"Backup","status":"Completed","jobFile":"D:\\Backups\\shop\\job.dsjob",
 "rows":7000,"totalRows":7000,"tables":[{"name":"customers","status":"Done","rows":2000,"totalRows":2000}]}}
```

`kind` is `sessions`, `databases`, `tables`, `status`, `backup` or `version` (for `--version --json`).

### 3.5 result (last line)

```json
{"type":"result","status":"Completed","exitCode":0,"job":"Backup shop","jobType":"Backup",
 "jobFile":"D:\\Backups\\shop\\job.dsjob","backupFolder":"D:\\Backups\\shop",
 "rows":7000,"durationSeconds":0.2,
 "tables":[{"name":"customers","status":"Done","rows":2000,"totalRows":2000},{"name":"orders","status":"Done","rows":5000,"totalRows":5000}]}
```

For `--format sql` the result has `"singleFile"` (the `.sql` file) and no `backupFolder`, because the work folder was removed.

On errors:

```json
{"type":"result","status":"Error","exitCode":2,"error":"--source is required (a saved session name or a connection like mariadb://user@host:3306)."}
```

`exitCode` in the result line is the same as the process exit code. **stderr** is not used with `--json`
(it may still carry a .NET crash message if something unexpected happens – log it if you get one).

---

## 4. JSON requests

Instead of command line options, a program can send one JSON object. Every property is an option of the command:

- `"command"`: the command name (required),
- `true` = switch on, `false` / `null` = left out,
- arrays become comma separated lists,
- `"args"`: positional values (for `run`, `status`, `backup-info`).

```json
{
  "command": "backup",
  "source": "Production",
  "database": "shop",
  "out": "D:\\Backups\\shop_2026-12-12",
  "format": "sql",
  "dialect": "mariadb",
  "create-database": true,
  "tables": ["orders", "customers"],
  "exclude": ["log_*"],
  "chunk-rows": 5000,
  "json": true
}
```

Option names are exactly the command line names without `--`, e.g. `"create-database"`, `"chunk-rows"`
(not `createDatabase`): names that are not options are ignored. Options given on the command line next to
`request` (such as `--json`) are added to the request.

```
dsql request job.json
type job.json | dsql request -
```

---

## 5. Connections (`<conn>`)

| Form | Example |
|---|---|
| Name of a session saved in DumpSQL | `"Production"` – uses its password, proxy and SSH tunnel |
| MySQL / MariaDB | `mariadb://user:password@host:3306`, `mysql://user@host` |
| SQL Server | `sqlserver://user:password@host:1433`, `sqlserver://host?integrated=true&encrypt=true&trust=true` |
| SQLite | `sqlite:C:\data\file.db`, or just a path ending in `.db` / `.sqlite` |
| Through a SOCKS5 proxy | `...?proxy=socks5://127.0.0.1:9050` |

**Passwords:** pass them in the environment variables `DSQL_SOURCE_PASSWORD` / `DSQL_TARGET_PASSWORD`
(they don't appear in the process list), or with `--source-password` / `--target-password`.
Saved sessions already carry their password. (The older names `DS_SOURCE_PASSWORD` / `DS_TARGET_PASSWORD` still work.)

---

## 6. Examples

### Batch file / Task Scheduler

```bat
@echo off
set DSQL_SOURCE_PASSWORD=secret
"C:\Tools\DumpSQL\dsql.exe" backup --source mariadb://backup@db1:3306 --database shop ^
    --out D:\Backups\shop_%DATE:~-4%%DATE:~3,2%%DATE:~0,2%.sql --format sql --create-database --window 01:00-06:00
if %ERRORLEVEL%==3 echo Not finished - run again later to continue
if %ERRORLEVEL%==1 echo Failed - see the log next to the job file
```

Resume an interrupted job: `dsql run D:\Backups\shop_20261212` (the folder or its `job.dsjob`).

### PowerShell

```powershell
$env:DSQL_SOURCE_PASSWORD = 'secret'
& 'C:\Tools\DumpSQL\dsql.exe' backup --source 'Production' --database shop --out D:\Backups\shop --json |
    ForEach-Object {
        $m = $_ | ConvertFrom-Json
        switch ($m.type) {
            'progress' { Write-Progress -Activity 'Backup' -Status $m.table -PercentComplete $(if ($m.percent) { [int]$m.percent } else { 0 }) }
            'log'      { if ($m.level -ne 'info') { Write-Warning $m.message } }
            'result'   { $result = $m }
        }
    }
"Exit code $LASTEXITCODE, $($result.rows) rows, file: $($result.singleFile)"
```

### C# (.NET)

```csharp
using System.Diagnostics;
using System.Text.Json;

var psi = new ProcessStartInfo(@"C:\Tools\DumpSQL\dsql.exe")
{
    RedirectStandardOutput = true,
    RedirectStandardError = true,
    UseShellExecute = false,
    CreateNoWindow = true
};
foreach (var a in new[] { "backup", "--source", "Production", "--database", "shop", "--out", @"D:\Backups\shop", "--json" })
    psi.ArgumentList.Add(a);
psi.Environment["DSQL_SOURCE_PASSWORD"] = "secret"; // not needed for a saved session

using var p = Process.Start(psi)!;
_ = p.StandardError.ReadToEndAsync();               // keep stderr from blocking
JsonElement? result = null;
while (await p.StandardOutput.ReadLineAsync() is { } line)
{
    using var doc = JsonDocument.Parse(line);
    var m = doc.RootElement;
    switch (m.GetProperty("type").GetString())
    {
        case "progress":
            Console.WriteLine($"{m.GetProperty("table")}: {m.GetProperty("rows")} rows");
            break;
        case "log" when m.GetProperty("level").GetString() != "info":
            Console.WriteLine("! " + m.GetProperty("message"));
            break;
        case "result":
            result = m.Clone();
            break;
    }
}
await p.WaitForExitAsync();
Console.WriteLine($"exit {p.ExitCode}: {result?.GetProperty("status")}");
```

To stop a running job cleanly from your program, send Ctrl+C (e.g. with `GenerateConsoleCtrlEvent`) or simply kill
the process: progress is saved after every chunk, so `dsql run <job file>` continues from the last finished chunk
either way (exit code `3` for a clean stop).

### Python

```python
import json, os, subprocess

env = dict(os.environ, DSQL_SOURCE_PASSWORD="secret")
p = subprocess.Popen([r"C:\Tools\DumpSQL\dsql.exe", "backup", "--source", "mariadb://backup@db1:3306",
                      "--database", "shop", "--out", r"D:\Backups\shop.sql", "--format", "sql", "--json"],
                     stdout=subprocess.PIPE, text=True, encoding="utf-8", env=env)
result = None
for line in p.stdout:
    m = json.loads(line)
    if m["type"] == "progress":
        print(f'{m["table"]}: {m.get("percent", "?")}%')
    elif m["type"] == "result":
        result = m
p.wait()
print(p.returncode, result["status"], result.get("singleFile"))
```

### JSON request from standard input (Node.js)

```js
const { spawn } = require("child_process");
const p = spawn("C:\\Tools\\DumpSQL\\dsql.exe", ["request", "-"]);
p.stdin.end(JSON.stringify({ command: "status", args: ["D:\\Backups\\shop"], json: true }));
require("readline").createInterface({ input: p.stdout }).on("line", l => console.log(JSON.parse(l)));
p.on("exit", code => console.log("exit", code));
```

---

## 7. Notes for integrators

- **Job files are shared** with DumpSQL.exe: a job started by `dsql` can be watched or resumed in the app and the other
  way round. Don't run the same job file in two processes at once.
- **Sessions** come from the same place as the app: `%AppData%\DumpSQL`, or the `Data` folder in portable mode
  (`portable.txt` next to the exes).
- The output is UTF-8. Paths in JSON have their backslashes escaped (`\\`), as JSON requires.
- New properties may be added to the JSON lines in later versions; ignore the ones you don't know.
  Renaming or removing properties, commands or exit codes raises the major version.
