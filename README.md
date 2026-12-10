<img src="Sources/DumpSQL.App/Assets/DumpSQL-256.png" width="96" align="right" alt="DumpSQL logo" />

# DumpSQL
Database viewer, editor, backup and restore tool, similar to HeidiSQL, for **SQL Server, MySQL, MariaDB and SQLite**.
It's written in C# with WPF on .NET 9 and runs on Windows 10 and 11.

## Features

**Viewer and editor**
- Session manager for SQL Server (SQL or Windows authentication), MySQL, MariaDB and SQLite files. Passwords are encrypted with Windows DPAPI.
- Object tree: server → databases → tables, views, procedures, functions and triggers.
- Host, Database and Table tabs show the databases, the tables with row counts and sizes, and each table's columns, indexes, foreign keys and `CREATE` script.
- The Data tab pages through a table with `WHERE` and `ORDER BY` filters. You can edit, insert and delete rows in tables that have a primary key.
- The Query tab has a SQL editor with syntax highlighting. F9 runs everything or the selected text, Ctrl+F9 runs the statement under the cursor, and each result set gets its own tab.

**Backup, restore and transfer jobs**
- **Backup** writes a database to a folder of small chunk files in one of two formats:
  - **Binary** (`.dsb`, GZip or Brotli): compact and typed. It doesn't depend on any one engine, so you can restore it to any of them.
  - **SQL** (`.sql`, `.sql.gz` or `.sql.br`): plain `INSERT` statements. You can pick the dialect: same as the source, MySQL, MariaDB, SQL Server or SQLite.
- **Restore** loads a backup folder into a server, or only the tables you select:

  | Backup made as | Restore into the same engine | Restore into another engine (e.g. SQL Server → MariaDB) |
  |---|---|---|
  | Binary | ✔ | ✔ types are converted; views/procedures are skipped |
  | SQL, dialect = target engine (e.g. MariaDB) | ✔ | ✔ choose the target dialect when making the backup |
  | SQL, dialect = source engine (e.g. SQL Server) | ✔ | ✔ the INSERT values are read back and converted; views/procedures are skipped, and rowversion/computed columns are empty (they were not in the backup) |
- **Transfer** copies tables from one server or engine to another and converts the types.
- **Convert backup to a single SQL file** (*Tools* menu, or *📄 Single SQL file…* on a backup job) joins the many chunk files of a backup folder into one `.sql` (or `.sql.gz`) script, like the file HeidiSQL or `mysqldump` makes:
  - Run it in HeidiSQL with *File → Run SQL file*, or with `mysql`, `sqlcmd` or `sqlite3`, inside an empty target database. It drops and re-creates the tables, so it can be run again.
  - It starts with a readable summary (source, tables, row counts), so it is also easy to give to a person or an AI tool. Set *Rows per table* (for example 20) for a short sample, or leave out the data for structure only.
  - Any backup can be written in any dialect (MySQL, MariaDB, SQL Server, SQLite). For example, a SQL backup made from SQL Server in the SQL Server dialect becomes a MariaDB script for HeidiSQL: its values are read back and rewritten.
- **Save as SQLite** exports selected tables or a whole database into a `.sqlite` file.
- **SQLite → server** copies a SQLite file into SQL Server, MySQL or MariaDB.
- **Run SQL file** runs very large `.sql` or `.sql.gz` scripts in transactional batches. It understands `DELIMITER`, `GO` and procedure bodies, and it can resume from the exact byte where it stopped.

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
  DumpSQL.Core/             engine: providers, schema, jobs, formats, tunnels (no UI)
  DumpSQL.App/              WPF application
  DumpSQL.Tests/            xUnit tests (SQLite always, MySQL/MariaDB optional)
Scripts/
  Publish.cmd / .ps1              build and publish without Visual Studio
  PullAndPublish.cmd / .ps1       git pull, publish, commit, tag, push
  RemoveObsoleteFiles.cmd / .ps1  remove build output and obsolete files
  ObsoleteFiles.txt               list of obsolete paths for RemoveObsoleteFiles
```

## Building

You need the [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0). Visual Studio is optional.

- Double-click `Scripts\Publish.cmd`, or right-click `Publish.ps1` and choose *Run with PowerShell*. The script runs the tests, publishes a single `DumpSQL.exe` into `Publish\DumpSQL-<version>-win-x64\` and creates a zip.
  - Options: `-SelfContained` (no .NET runtime needed on the target PC), `-Runtime win-arm64`, `-SkipTests`, `-NoPause`.
- `Scripts\PullAndPublish.cmd` pulls from GitHub, publishes, commits any pending changes, creates the tag `v<Version>` and pushes the commit and the tag. If that tag already exists, a build suffix is added.
- `Scripts\RemoveObsoleteFiles.cmd` deletes `bin`/`obj`/`Publish`/`.vs` and the paths listed in `Scripts\ObsoleteFiles.txt`. Use `-WhatIf` to see the list without deleting anything.

The version number is in `Directory.Build.props`.

## Tests

```
dotnet test Sources/DumpSQL.Tests
```

The MySQL/MariaDB tests run only when the environment variable `DUMPSQL_TEST_MYSQL=host;port;user;password;mariadb` (or `;mysql`) is set.

## Settings and data

- Sessions, the job list and settings are stored in `%AppData%\DumpSQL`.
- **Portable mode:** put an empty `portable.txt` next to `DumpSQL.exe`. Everything is then stored in a `Data` folder next to the exe, and passwords are only Base64-encoded instead of encrypted.
- Each job writes a log next to its job file (`*.log`).
