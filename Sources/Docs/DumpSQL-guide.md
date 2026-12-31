# DumpSQL user guide

DumpSQL is a database viewer, editor, backup and restore tool for **SQL Server, MySQL, MariaDB and SQLite**, in the
style of HeidiSQL. It runs on Windows 10 and 11. The command line version, `dsql.exe`, is described in
[dsql-api.md](dsql-api.md).

## Contents

1. [Installing and starting](#1-installing-and-starting)
2. [Sessions](#2-sessions)
3. [Browsing and editing](#3-browsing-and-editing)
4. [Backup](#4-backup)
5. [Restore, transfer and SQLite](#5-restore-transfer-and-sqlite)
6. [SQL files](#6-sql-files)
7. [Jobs: pause, resume, schedule, move to another PC](#7-jobs-pause-resume-schedule-move-to-another-pc)
8. [Settings, data and portable mode](#8-settings-data-and-portable-mode)
9. [Keyboard and mouse](#9-keyboard-and-mouse)

---

## 1. Installing and starting

- Copy the whole folder (`DumpSQL.exe`, `dsql.exe`, the DLLs and `Docs`) anywhere, e.g. `C:\Tools\DumpSQL`. Both programs
  need the DLLs next to them.
- The .NET 9 Desktop Runtime is needed unless the folder was published as *self-contained*.
- DumpSQL starts with the **session manager**. The main window opens when you connect, or when you choose
  *Continue without connecting* (for jobs, backup folders and SQLite files).

## 2. Sessions

A session is a saved connection: engine, host, port, user, password and optional default database.

- **Engines:** SQL Server (SQL or Windows authentication), MySQL, MariaDB, SQLite (a file). The port is filled in for
  the engine (1433 / 3306). Each session shows the logo of its engine.
- **Passwords** are encrypted with Windows (DPAPI) for your Windows user only.
- **Network privacy:** a session can go through a **SOCKS5 proxy** (e.g. a VPN gateway or Tor) or an **SSH tunnel**,
  so the database server only sees the proxy / SSH host. Host names can be resolved on the proxy. *Hide client identity*
  stops the PC name and program name from being sent (e.g. SQL Server's `Workstation ID`).

## 3. Browsing and editing

- **Tree:** server → databases → tables, views, procedures, functions, triggers, with row counts.
- **Right-click a database** to create, rename or drop it. SQL Server renames in place (and offers to disconnect other
  users when the database is in use). MySQL/MariaDB have no rename command: like HeidiSQL, DumpSQL creates the new
  database, moves all tables with one `RENAME TABLE` (no data is copied) and drops the old one; databases with views,
  routines, triggers or events are refused (use a Transfer job). System databases are protected.
- **Host / Database / Table tabs:** databases, tables with sizes, and each table's structure. The Table tab has sub-tabs
  like HeidiSQL's: **Basic** (name, comment, columns), **Indexes**, **Foreign keys** and **CREATE code**.
- **Table designer (MySQL / MariaDB):** the sub-tabs can be edited; nothing changes on the server until **Save**
  (below the tabs; hover over it to see the SQL it runs), *Discard* goes back. Moving to another table with unsaved
  changes asks whether to save them.
  - **Basic:** rename the table, change its comment and edit the columns: name, type (type it or pick one), *Allow NULL*,
    *Auto inc.*, default (as SQL: `'text'`, `0`, `NULL`, `current_timestamp()`), comment and collation. **Add** inserts
    a column after the selected one, **Remove** drops it, **Up / Down** (Ctrl+Up / Ctrl+Down), or dragging a row by its
    number, change the order. Generated columns can be renamed and moved, but their expression is not changed here.
  - **Options:** auto increment, average row length, maximum row count, checksum, row format, default collation and
    engine. A new collation changes only the table's default (new columns), unless **Convert data** is ticked: then the
    text columns are converted too (`CONVERT TO CHARACTER SET`).
  - **Indexes:** add, remove or change an index: its name, type (PRIMARY, UNIQUE, INDEX, FULLTEXT, SPATIAL) and columns,
    typed with commas, e.g. `name(20), created_at DESC` (a prefix length in brackets, DESC for descending).
  - **Foreign keys:** add, remove or change one: name, columns, reference table (pick one, or `db.table` in another
    database), its columns, and what happens on update / on delete (RESTRICT, CASCADE, SET NULL, NO ACTION, SET DEFAULT).
  - Save runs: the foreign keys that go or change are dropped first, then one `ALTER TABLE` with only the changed
    columns, indexes and options, then the new foreign keys are added, then the comment and the new name.
  - SQL Server and SQLite tables, and views, are shown read-only.
- **Data tab:** pages through a table with `WHERE` and `ORDER BY` filters. Tables with a primary key can be edited:
  change cells, add rows at the bottom, *Delete rows*, then **Save** (or *Discard*).
  - **Foreign key columns** (e.g. `student_id` → `student.id`): click a selected cell again (or press F2) and a list of
    the referenced rows opens, shown as **`Name (key)`** – e.g. `Aarti Kakkar (1)`. **Type part of a name or a key** to
    search (the search runs on the server, so it also works for tables with millions of rows); Up / Down choose,
    Enter or a click takes the row, Esc cancels. The name is taken from a text column of the referenced table called
    `name`, `title`, `caption`, `label`, `description` or `code` (also `student_name`, `full_name` …), otherwise its
    first text column.
  - DATE columns are shown without a time; binary columns as a read-only hex preview.
  - **Column font:** text typed in a legacy font, e.g. Hindi in **Kruti Dev** or Punjabi in AnmolLipi, is stored as
    plain ASCII and reads as gibberish in a normal font. Right-click the column's header (or a cell) → *Font for this
    column…*, pick the font (the list shows each font with the column's own text) and, if needed, a larger size.
    Only the display changes, not the stored text. The choice is remembered for that column of that table (per
    session); *Normal font* goes back. The font must be installed on the computer.
  - Columns start at most 400 px wide (long values end in `…`); drag a column's edge to make it as wide as you like.
  - Clicking a column header sorts the rows shown: ascending, then descending, then back to unsorted (Shift+click
    sorts by several columns).
  - Clicking a cell highlights, in yellow, the other cells of that column with the same value (also in query results).
  - **Copy and paste** (also on the right-click menu): **Ctrl+C** copies the clicked cell (several selected rows: the
    rows, tab separated); **Ctrl+Shift+C** copies the selected rows with the column names, ready for Excel.
    **Ctrl+V** pastes into the clicked cell; a block copied from a grid or Excel fills the cells to the right and
    below (and adds rows at the bottom). One value with several rows selected goes into that column of each row.
    `NULL` pastes NULL; *Set NULL* is on the menu. Pasted cells are saved with **Save**, like typed ones.
- **Query tab:** SQL editor with highlighting. **F9** runs everything (or the selection), **Ctrl+F9** the statement
  under the cursor; each result set gets its own tab, with the row count below the grid. Below them, a **message log** like HeidiSQL's shows every
  statement as it runs (on one line, without its comment lines), followed by its result as a coloured comment: green `/* Info: 1 row affected */`, yellow
  server warnings (e.g. `/* Warning: (1265) Data truncated … */`), blue notes, red errors, and a summary at the end.
  The log is scrollable and can be copied or saved (right-click: copy, select all, wrap long lines, save to file…, clear). A script stops at
  the first error; the statements before it stay done.
- **Text size:** *View → Larger / Smaller / Normal text*, or Ctrl + / Ctrl − / Ctrl 0.

## 4. Backup

*Backup* (toolbar) opens a short dialog:

1. **What to back up** – in the sidebar on the left, like HeidiSQL's *Table tools*: the session at the top, then its
   databases with their size. Open or tick a database to back it up; its tables are listed with their size and are all
   ticked – untick the ones to leave out. *Table filter* narrows the list (*All* / *None* act on the tables shown), and
   the line at the bottom shows how many tables and how many MiB are selected. Transfer and *Save as SQLite* use the
   same sidebar.
2. **Save as** – *SQL file (.sql)* or *DumpSQL backup (folder)*, and the file or folder. The default name is
   `<database>_<dd-mm-yyyy>_<hhmm>`, e.g. `cms_17-12-2026_1706.sql`.
3. **When to run** – now, later (start it from the job list) or at a set time.

Everything else has good defaults and sits under **More options**: what to include (tables, data, views/routines,
indexes, foreign keys), compression, SQL dialect, the database statements, server load, the job name and what the PC
does when the job is finished.

### Choosing the format

| Format | What you get | Use it when |
|---|---|---|
| **DumpSQL backup (folder)** | A folder of compact, typed chunk files (`.dsb`, GZip or Brotli) | You restore with DumpSQL – into **any** engine (e.g. SQL Server → MariaDB). Smallest and fastest, and it can be turned into a `.sql` file at any time (section 6). |
| **SQL file (.sql)** | **One** `.sql` file – you choose its name and folder, nothing else is left | Someone else, another program or an AI tool needs the backup: HeidiSQL (*File → Run SQL file*), `mysql`, `sqlcmd`, `sqlite3`. |

Why only these two: a backup split into many small SQL chunk files cannot be run by other tools in any practical way
(hundreds of files that would have to be run in the right order), so it has no advantage over the binary format. The
*SQL file* option therefore always produces a single file. While the backup runs, the data is still downloaded in
small chunks – so it can be paused, stopped and resumed like any other job. The chunks are kept in a work folder
`<file>.parts` next to the file; at the end they are joined into the file and the work folder is removed, so – like
HeidiSQL – only the `.sql` file remains (unless *Also keep the DumpSQL backup folder* is ticked). The job file is kept in DumpSQL's
jobs folder; to continue a stopped SQL-file backup, open it in the job list or use *File → Open job file*.

Options of the SQL file (under *More options*):

- **Dialect:** same as the source, or MySQL, MariaDB, SQL Server, SQLite – e.g. a SQL Server database as a MariaDB
  script for HeidiSQL.
- **Database:** *No CREATE DATABASE*, *CREATE DATABASE IF NOT EXISTS + USE* or *DROP + CREATE DATABASE + USE*, like
  HeidiSQL's export, so the file runs without selecting a database first. The name can be changed.
- **Also keep the DumpSQL backup folder (.parts):** so DumpSQL can also restore it into another engine.
- **Compression:** *None* gives a plain `.sql` that other programs open directly; GZip gives `.sql.gz`.

Backup folders made with older versions in the *SQL chunks* format can still be restored and converted.

### Time zones (MySQL / MariaDB `TIMESTAMP` columns)

`TIMESTAMP` values are stored by the server in UTC and shown in each connection's time zone. Backups, restores and
transfers therefore read and write them in UTC, like HeidiSQL's and mysqldump's exports: the restored rows hold the
same moments even when the servers (or PCs) are set to different time zones. The SQL file says so at the top
(`SET TIME_ZONE = '+00:00'`) and puts the old setting back at the end. `DATETIME` and `DATE` columns are plain wall
times and are never shifted.

- Into SQL Server or SQLite, which have no session time zone, `TIMESTAMP` values arrive as UTC times; the job log
  mentions it.
- Backups made before version 2.2 (and jobs started by an older version) hold the server's local times; they are
  restored exactly as before.

### What is backed up

*Create / adjust tables*, *Data*, *Views, procedures, functions, triggers*, *Indexes*, *Foreign keys* – each can be
switched off.

### Light on the server

Expand *More options → Server load* in the backup dialog:

- **Rows per chunk** – each chunk is one short indexed query (keyset paging), no long-running cursor.
- **Delay between chunks**, **Max rows / second**.
- **Pause after rows … for minutes** – automatic breaks.
- **Only run between** – a daily time window, e.g. 01:00–06:00.
- **Read without locks** (`NOLOCK` / `READ UNCOMMITTED`) – never block other users.
- **Retries on connection loss** – reconnects and repeats the chunk.

### Partial backups

If the server became unreachable (or the job was stopped) before the end, the backup folder can still be restored to
another server or converted to a `.sql` file: everything that was downloaded is used, and the log lists the tables that
are missing or incomplete. Run the job again later to get the rest.

## 5. Restore, transfer and SQLite

- **Restore** has three parts, like the backup dialog:
  1. **Backup to restore** – in the sidebar on the left, like the backup dialog: *Browse…* and pick either a `.sql` /
     `.sql.gz` file (from DumpSQL, HeidiSQL, mysqldump …) or the `backup.json` inside a DumpSQL backup folder. A folder
     is shown with its tables and their size on disk, all ticked – untick the ones to leave out (with *Table filter*,
     *All* / *None*). A SQL file runs as a whole; the sidebar shows its size and, when the file creates and selects
     its own database (`USE …`), that name. *SQLite → Server* uses the same sidebar for the SQLite file.
  2. **Restore into** – session and database (created if missing). For a backup folder, *If tables exist*: keep them
     and add the rows, replace them (drop and create), empty them first, or only add rows.
  3. **When to run.**

  *More options* holds the job name, what to include, the batch size and *continue on errors* for SQL files, server
  load and what the PC does when the job is finished.

  | Backup | Into the same engine | Into another engine |
  |---|---|---|
  | Binary | ✔ | ✔ types are converted |
  | SQL file / SQL chunks in the target's dialect | ✔ | ✔ |
  | SQL chunks in the source's dialect (older backups) | ✔ | ✔ the values are read back and converted |

- **SQL Server → MySQL/MariaDB:** views, scalar functions and procedures are converted from T-SQL (`TOP`, `ISNULL`,
  `CONVERT`, `DATEADD`, string `+`, parameters, `DECLARE`, `IF/ELSE`, `WHILE`, `#temp` tables, transactions, `EXEC` …).
  Objects without a safe equivalent (TRY/CATCH, cursors, dynamic SQL, `MERGE`, `APPLY`, `PIVOT`, `FOR XML/JSON`,
  table-valued functions, triggers) are not converted; the log says why and SQL files keep the original as a comment.
  Check converted routines before relying on them.
- **Transfer** copies a database from one server (or engine) straight to another, in the same three-part dialog:
  **Copy from** (session, database; all tables, click *Tables: all … selected* to choose some), **Copy to** (session
  and database – the source name by default, created if missing – and *If tables exist*), **When to run**; the rest is
  under *More options*.
- **To SQLite** saves tables or a whole database as a `.sqlite` file; **SQLite → Server** copies a SQLite file into
  SQL Server, MySQL or MariaDB.

- **SQL files and character sets:** DumpSQL writes `.sql` files (except SQLite ones) as UTF-8 with a byte order mark,
  so HeidiSQL, SSMS and Notepad always read them as UTF-8. Without it, HeidiSQL's *Run SQL file* can read a file as
  ANSI; non-English characters are then mangled and long texts give *Data truncated* warnings. For files from other
  tools, choose the encoding *UTF-8* in HeidiSQL's open dialog. `mysql`, `mariadb`, `sqlcmd` and DumpSQL skip the mark.

## User manager

*Tools → User manager…* or **Users** on the toolbar (MySQL, MariaDB, SQL Server), like HeidiSQL's:

- On the left, the accounts (name, host, plugin) with a filter. **Add** makes a new account, **Clone** a new one with
  the same host and privileges, **Delete** removes the selected one.
- **Credentials:** user name, *From host* (`localhost` = this computer, `%` = anywhere, or an address or a name),
  password and repeat. Leave the password empty to keep an existing account's password.
- **Privileges:** *Global privileges* apply everywhere; *Add object* adds a database (or, on MySQL/MariaDB, one table
  of it) with its own privileges. Tick or untick privileges; the box of a group ticks all or none; right-click a group
  for *Select all / none* or *Remove* (revokes everything on it). Granted privileges are green.
- **Save** sends only the differences (`CREATE USER`, `RENAME USER`, `ALTER USER … IDENTIFIED BY`, `GRANT`, `REVOKE`)
  and lists them in the message log, with passwords hidden. Switching to another account or closing with unsaved
  changes asks whether to save them.
- **SQL Server:** the accounts are logins. *Global* are the server roles (sysadmin, dbcreator …); a database is the
  login's user there with its database roles (db_owner, db_datareader, db_datawriter …). Adding a database creates the
  user, removing it drops that user. A name like `DOMAIN\user` without a password becomes a Windows login.
- The connection needs the right to manage accounts (MySQL/MariaDB: `CREATE USER` and `GRANT OPTION`, and read access to
  `mysql.user`; SQL Server: `ALTER ANY LOGIN`, `securityadmin` or `sysadmin`).

## 6. SQL files

- **Run SQL file** (toolbar) runs very large `.sql` / `.sql.gz` scripts in transactional batches. It understands
  `DELIMITER`, `GO` and procedure bodies, and resumes from the exact place where it stopped. It runs MySQL's
  `/*!40103 … */` lines (as written by HeidiSQL, mysqldump and DumpSQL), and when it has to open a new connection –
  after a connection loss, or when the job is resumed later – it first repeats the session settings the file made so
  far (`SET TIME_ZONE`, `SET FOREIGN_KEY_CHECKS = 0`, `SET NAMES`, `USE` …).
- **File encoding:** like HeidiSQL, a file that is not valid UTF-8 (e.g. saved as *ANSI* by Notepad, Excel or an
  older tool) is read in the Windows ANSI code page (Windows-1252), so ’ – é arrive as themselves instead of `�`
  (which a latin1 column rejects with *Incorrect string value: '\xEF\xBF\xBD…'*). This applies to Run SQL file,
  restoring a `.sql` file and *Load* in the Query tab; the job log says when a file is read as ANSI.
- The bottom message log and a job's log in *Tasks* can be copied (Ctrl+C, right-click) and saved (*Save to file…*).
- **Convert backup to a single SQL file** (*Tools* menu, or *Single SQL file…* on a backup job) turns any backup
  folder – binary or SQL, complete or not – into one `.sql` / `.sql.gz` file in any dialect:
  - it drops and re-creates the tables, so it can be run again;
  - it starts with a readable summary (source, tables, row counts) – handy for people and AI tools;
  - *Rows per table* (e.g. 20) makes a short sample; without data it is the structure only;
  - optional `CREATE DATABASE` / `USE` at the start.

## 7. Jobs: pause, resume, schedule, move to another PC

- Every backup, restore, transfer and script run is a **job** shown in the *Tasks* tab, with progress, speed and log.
- **Remove from list** (or Delete) removes the selected jobs: Ctrl+click or Shift+click selects several. Only the list
  changes; job files and backups stay on disk. Running jobs are kept until they are stopped.
- **Pause / Resume / Stop** at any time. Connections are closed while a job is paused.
- Progress is saved to the job file (`*.dsjob`, inside the backup folder for backups) after every chunk, so a stopped,
  failed or interrupted job (power cut, crash, lost connection) continues where it stopped.
- **Move a job to another PC:** copy the backup folder (it contains `job.dsjob`) or the job file, then
  *File → Open job file* and *Resume*. If the saved passwords can't be decrypted there, DumpSQL asks for them.
- **Schedule:** *Start at* a date and time, or *Save only* to start it later by hand.
- **When finished:** sleep, hibernate or shut down the PC after a 60-second countdown that can be cancelled. While
  jobs run, Windows doesn't go to sleep by itself.
- Each job writes a log file next to its job file (`*.log`).
- The same jobs can be run from scripts and other programs with `dsql.exe` – see [dsql-api.md](dsql-api.md).

## 8. Settings, data and portable mode

- Sessions, the job list and settings are stored in `%AppData%\DumpSQL` (shared by DumpSQL.exe and dsql.exe).
- **Portable mode:** put an empty `portable.txt` next to `DumpSQL.exe`. Everything is then stored in a `Data` folder
  next to the exe, and passwords are only Base64-encoded instead of encrypted – keep that folder safe.

## 9. Keyboard and mouse

| Keys | Action |
|---|---|
| F9 / Ctrl+F9 | Run all (or selection) / statement under the cursor |
| Ctrl + / Ctrl − / Ctrl 0 | Larger / smaller / normal text |
| **Shift + mouse wheel** | Scroll sideways (data grids, query editor, lists) |
| F2 or a second click on a cell | Edit the cell (foreign keys: open the list of names) |
| Enter / Esc | Take / cancel a cell edit |
