<img src="Sources/DumpSQL.App/Assets/DumpSQL-256.png" width="96" align="right" alt="DumpSQL logo" />

# DumpSQL
Database viewer, editor, backup and restore tool, similar to HeidiSQL, for **SQL Server, MySQL, MariaDB and SQLite**.
It's written in C# with WPF on .NET 9 and runs on Windows 10 and 11.

Documentation: [user guide](Sources/Docs/DumpSQL-guide.md) and [dsql.exe API for other programs](Sources/Docs/dsql-api.md) (both also in the `Docs` folder of a published build).

## Features

**Viewer and editor**
- DumpSQL starts with the session manager, like HeidiSQL; the main window opens once you connect (or choose *Continue without connecting* for jobs, backup files and SQLite files).
- Session manager for SQL Server (SQL or Windows authentication), MySQL, MariaDB and SQLite files. Passwords are encrypted with Windows DPAPI.
- Object tree: server → databases → tables, views, procedures, functions and triggers. Sessions show the logo of their engine (MySQL, MariaDB, SQLite; SQL Server has an icon of its own).
- Right-click a database to **create, rename or drop** it. SQL Server renames in place (and offers to disconnect other users when the database is in use). MySQL/MariaDB have no rename command: like HeidiSQL, DumpSQL creates the new database, moves all tables into it with one `RENAME TABLE` (no data is copied) and removes the old one; a database with views, routines, triggers or events is refused (use a Transfer job). System databases are protected.
- Host, Database and Table tabs show the databases, the tables with row counts and sizes, and each table's columns, indexes, foreign keys and `CREATE` script.
- The Data tab pages through a table with `WHERE` and `ORDER BY` filters. You can edit, insert and delete rows in tables that have a primary key.
- **Foreign key columns** (e.g. `student_id`): click a selected cell again (or F2) and, like HeidiSQL, a list of the referenced rows opens as `Name (key)`, e.g. `Aarti Kakkar (1)`. Unlike HeidiSQL you can **type part of a name or a key to search**; the search runs on the server, so it also works for very large tables. DATE columns are shown without a time.
- **Shift + mouse wheel** scrolls sideways (data grids, query editor, lists).
- The Query tab has a SQL editor with syntax highlighting. F9 runs everything or the selected text, Ctrl+F9 runs the statement under the cursor, and each result set gets its own tab.
- Slim scroll bars. Text size: *View → Larger / Smaller / Normal text* or **Ctrl + / Ctrl − / Ctrl 0**. The size is remembered. Icons are from [Fluent UI System Icons](https://github.com/microsoft/fluentui-system-icons) (MIT).
- In the session manager, the port is filled in for the server type (SQL Server 1433, MySQL/MariaDB 3306).
- A column shown with the default `'NULL'` (in quotes) really has the *text* `NULL` as its default (as in `DEFAULT 'NULL'`); a real NULL default is shown as `NULL` without quotes. This is how the source database defines it.

**Backup, restore and transfer jobs**
- **Backup** has two formats:
  - **DumpSQL backup (folder)**: a folder of compact, typed chunk files (`.dsb`, GZip or Brotli). Only DumpSQL reads them, but it restores them into **any** engine (also when the backup was not completed) and turns them into a `.sql` file at any time.
  - **SQL file (.sql)**: one `.sql` (or `.sql.gz`) file that you name (default `<database>_<dd-mm-yyyy>_<hhmm>.sql`, e.g. `cms_17-12-2026_1706.sql`) and nothing else, like HeidiSQL, ready for HeidiSQL (*File → Run SQL file*), `mysql`, `sqlcmd`, `sqlite3` or an AI tool, in the dialect you choose (same as the source, MySQL, MariaDB, SQL Server or SQLite). The data is still downloaded in chunks, so the job can be paused and resumed; at the end the chunks are joined into the file and deleted (tick *More options → Also keep the DumpSQL backup folder* to keep them, so DumpSQL can also restore them into another engine). The file can start with `CREATE DATABASE IF NOT EXISTS` + `USE` (or drop and create), like HeidiSQL's export, so it runs without selecting a database first.
  - The former third choice, *SQL chunks* (many small `.sql` files), is gone: other tools can't run hundreds of chunk files in the right order, so it had no advantage over the binary format. Older backups in that format can still be restored and converted.
- **Restore** loads a backup folder into a server, or only the tables you select:

  | Backup made as | Restore into the same engine | Restore into another engine (e.g. SQL Server → MariaDB) |
  |---|---|---|
  | Binary | ✔ | ✔ types are converted; views/procedures: see below |
  | SQL file with its DumpSQL backup folder kept, or older SQL chunks, dialect = target engine | ✔ | ✔ choose the target dialect when making the backup |
  | the same, dialect = source engine (e.g. SQL Server) | ✔ | ✔ the INSERT values are read back and converted; views/procedures: see below; rowversion/computed columns are empty (they were not in the backup) |
- **Views, functions and procedures from SQL Server → MySQL/MariaDB** are converted from T-SQL during restore, transfer and the single-file export:
  - Views (`TOP`, `ISNULL`, `CONVERT`, `DATEADD`, string `+` …), scalar functions and procedures (parameters and `OUTPUT`, `DECLARE`, `IF/ELSE`, `WHILE`/`BREAK`/`CONTINUE`, `SELECT @v = …`, `#temp` tables, `RAISERROR`/`THROW`, transactions, `EXEC`).
  - Objects that use something without a safe MySQL equivalent (TRY/CATCH, cursors, dynamic SQL, `MERGE`, `APPLY`, `PIVOT`, `FOR XML/JSON`, table-valued functions, triggers) are not converted. The job log says why, and the single SQL file keeps the original definition as a comment so it can be rewritten by hand.
  - Converted routines should be checked before they are relied on.
- **Time zones:** MySQL/MariaDB `TIMESTAMP` values are backed up, restored and transferred in UTC (like HeidiSQL's export), so they keep the same moment on servers set to different time zones; `DATETIME` is never shifted. Backups made before 2.2 are restored as before. *Run SQL file* repeats a script's session settings (`SET TIME_ZONE`, `FOREIGN_KEY_CHECKS` …) on a new connection, e.g. when a stopped import is resumed.
- **Partial backups can be restored.** If the server became unreachable (or the job was stopped) before the end, the backup folder can still be restored to another server or converted to a single SQL file: everything that was downloaded is restored, and the log lists the tables that are missing or only partly downloaded. A last chunk that was cut off mid-write is detected and skipped. Run the backup job again later to get the rest.
- **Transfer** copies tables from one server or engine to another and converts the types.
- **Convert backup to a single SQL file** (*Tools* menu, or *📄 Single SQL file…* on a backup job) joins the many chunk files of a backup folder into one `.sql` (or `.sql.gz`) script, like the file HeidiSQL or `mysqldump` makes:
  - Run it in HeidiSQL with *File → Run SQL file*, or with `mysql`, `sqlcmd` or `sqlite3`, inside an empty target database. It drops and re-creates the tables, so it can be run again.
  - It starts with a readable summary (source, tables, row counts), so it is also easy to give to a person or an AI tool. Set *Rows per table* (for example 20) for a short sample, or leave out the data for structure only.
  - Any backup can be written in any dialect (MySQL, MariaDB, SQL Server, SQLite). For example, a SQL backup made from SQL Server in the SQL Server dialect becomes a MariaDB script for HeidiSQL: its values are read back and rewritten.
- **Restore** takes a `.sql` file (from DumpSQL, HeidiSQL, mysqldump …) or a DumpSQL backup folder, in the same simple three-part dialog as the backup.
- **Save as SQLite** exports selected tables or a whole database into a `.sqlite` file.
- **SQLite → server** copies a SQLite file into SQL Server, MySQL or MariaDB.
- **Run SQL file** runs very large `.sql` or `.sql.gz` scripts in transactional batches. It understands `DELIMITER`, `GO` and procedure bodies, and it can resume from the exact byte where it stopped.

**Command line: `dsql.exe`** (next to `DumpSQL.exe`, for scripts, schedulers and other programs; full reference with examples for C#, Python, PowerShell and Node.js in [Docs/dsql-api.md](Sources/Docs/dsql-api.md))
- Commands: `backup`, `restore`, `transfer`, `run-sql`, `export-sql`, `run` (run or resume any job file, also one made in the app), `status`, `backup-info`, `sessions`, `databases`, `tables`. `dsql help` lists every option.
- Backup formats: `--format binary` (default) or `--format sql` (one `.sql` file that you name with `--out shop.sql`; nothing else is left, like HeidiSQL; with `--dialect`, `--keep-chunks`, `--create-database` / `--drop-database`, `--database-name`).
- Connections: the name of a session saved in DumpSQL, or a URL such as `mariadb://user@host:3306`, `sqlserver://host?integrated=true`, `sqlite:C:\data\file.db`. Give passwords in the environment variables `DSQL_SOURCE_PASSWORD` / `DSQL_TARGET_PASSWORD` (or `--source-password` / `--target-password`).
- **JSON for other programs:** with `--json`, every line on stdout is one JSON object with a `type` of `log`, `progress`, `status`, `data` or `result` (the last line). Requests can also be sent as JSON: `dsql request job.json` or `… | dsql request -`, e.g. `{"command": "backup", "source": "Prod", "database": "shop", "out": "D:\\Backups\\shop", "format": "sql"}`.
- Exit codes: `0` completed, `1` failed, `2` wrong arguments, `3` stopped / not finished. Ctrl+C stops after the current chunk; `dsql run <job file>` continues from there.

```
set DSQL_SOURCE_PASSWORD=secret
dsql backup --source mariadb://backup@db1:3306 --database shop --out D:\Backups\shop.sql --format sql --exclude "log_*"
dsql restore --in D:\Backups\shop --target "Test server" --database shop_copy --json
dsql run D:\Backups\shop\job.dsjob
```

**Light on the server, resumable and portable**
- Each table is read with keyset paging: one short indexed query per chunk, and no long-running cursors. Reads can run without locks (`NOLOCK` / `READ UNCOMMITTED`).
- Throttling settings: rows per chunk, delay between chunks, a maximum number of rows per second, an **automatic pause after N rows for M minutes**, and a daily **time window** (for example, only run between 01:00 and 06:00).
- You can pause, resume or stop a job by hand. Connections are closed while a job is paused.
- After a connection loss, a job reconnects and retries the chunk on its own.
- Progress is saved to the job file (`*.dsjob`) after every chunk. A stopped or interrupted job continues from where it stopped.
- **Moving a job to another computer:** copy the backup folder (it contains `job.dsjob`), or the job file, to the new PC. Use *File → Open job file* and press *Resume*. If the stored passwords can't be decrypted on the new PC, DumpSQL asks for them.
- **Scheduler:** a job can start at a set date and time. When it finishes, the PC can **sleep, hibernate or shut down**, after a 60-second countdown that you can cancel. While jobs are running, Windows won't go to sleep on its own.

**Network privacy**
- You can route connections through a **SOCKS5 proxy** (for example a VPN gateway or Tor) or an **SSH tunnel**. The database server then only sees the address of the proxy or SSH host. Host names can be resolved on the proxy, so no DNS lookup happens on your PC.
- *Hide client identity* stops the PC name and application name from being sent to the server (for example SQL Server's `Workstation ID`).

## Folder structure

```
DumpSQL.sln                 solution
Directory.Build.props       version and common build settings
Sources/
  Docs/                     user guide and dsql.exe API (copied into the Publish folder as Docs)
  DumpSQL.Core/             engine: providers, schema, jobs, formats, tunnels (no UI)
  DumpSQL.App/              WPF application (DumpSQL.exe)
  DumpSQL.Cli/              command line version (dsql.exe)
  DumpSQL.Tests/            xUnit tests (SQLite always, MySQL/MariaDB optional)
Scripts/
  Publish.cmd / .ps1              build and publish without Visual Studio
  PullAndPublish.cmd / .ps1       git pull, publish, commit, tag, push
  RemoveObsoleteFiles.cmd / .ps1  remove build output and obsolete files
  ObsoleteFiles.txt               list of obsolete paths for RemoveObsoleteFiles
```

## Building

You need the [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0). Visual Studio is optional.

- Double-click `Scripts\Publish.cmd`, or right-click `Publish.ps1` and choose *Run with PowerShell*. The script runs the tests and publishes `DumpSQL.exe`, `dsql.exe`, the libraries (DLLs) they share and the `Docs` folder into `Publish\`. Copy the whole folder: the exes need the DLLs next to them. The folder then holds only the latest version: older binaries are removed (a `portable.txt` and the `Data` folder are kept), and no zip file is made.
  - Options: `-SelfContained` (no .NET runtime needed on the target PC), `-Runtime win-arm64`, `-SkipTests`, `-NoPause`.
- `Scripts\PullAndPublish.cmd` pulls from GitHub, publishes, commits any pending changes, creates the tag `v<Version>` and pushes the commit and the tag. If that tag already exists, a build suffix is added.
- `Scripts\RemoveObsoleteFiles.cmd` deletes `bin`/`obj`/`Publish`/`.vs` and the paths listed in `Scripts\ObsoleteFiles.txt`. Use `-WhatIf` to see the list without deleting anything.

The version number is in `Directory.Build.props`. It is set in the sources together with each change: the **minor** version goes up for new features and fixes (1.4 → 1.5), the **major** version for changes that break compatibility (1.x → 2.0). `Publish` and `PullAndPublish` never change it or ask for it; `PullAndPublish` tags the release as `v<version>` (with a build suffix if that tag already exists). The version is shown in *Help → About*.

## Tests

```
dotnet test Sources/DumpSQL.Tests
```

The MySQL/MariaDB tests run only when the environment variable `DUMPSQL_TEST_MYSQL=host;port;user;password;mariadb` (or `;mysql`) is set.

## Settings and data

- Sessions, the job list and settings are stored in `%AppData%\DumpSQL`.
- **Portable mode:** put an empty `portable.txt` next to `DumpSQL.exe`. Everything is then stored in a `Data` folder next to the exe, and passwords are only Base64-encoded instead of encrypted.
- Each job writes a log next to its job file (`*.log`).
