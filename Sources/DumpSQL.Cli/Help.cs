namespace DumpSQL.Cli;

internal static class Help
{
    public static string Text(string version) => $$"""
        dsql {{version}} - DumpSQL command line: backup, restore and transfer jobs for SQL Server, MySQL, MariaDB and SQLite.

        USAGE
          dsql <command> [options]
          dsql request <file.json | ->        the same, with the options as a JSON object (see below)

        JOBS (resumable: progress is saved after every chunk; Ctrl+C stops cleanly, "dsql run <job>" continues)
          backup      --source <conn> --database <db> [--out <folder | file.sql[.gz]>] [--format binary|sql] [--compression gzip|brotli|none] [--restart]
                      binary: a backup folder of compact chunk files that DumpSQL restores into any engine (default)
                      sql:    one .sql file that any tool can run (HeidiSQL, mysql, sqlcmd, sqlite3) and nothing else:
                              --out D:\Backups\shop.sql names the file (a folder gives <folder>\<database>.sql).
                              Still downloaded in resumable chunks (in "<file>.parts"), joined at the end; that
                              folder is then removed. Continue a stopped one with "dsql run <file.sql>"
                      with --format sql: [--dialect mariadb|mysql|sqlserver|sqlite] [--keep-chunks]
                                         [--create-database | --drop-database] [--database-name N]
                                  the file starts with CREATE DATABASE IF NOT EXISTS (or DROP + CREATE) and USE
          restore     --in <backup folder | file.sql[.gz]> --target <conn> [--database <db>] [--mode create-if-missing|drop-and-create|truncate|append]
                      (also restores backups that were not completed, e.g. after the server became unreachable;
                      a .sql file is run like run-sql, so --mode and --tables do not apply to it)
          transfer    --source <conn> --source-database <db> --target <conn> [--target-database <db>] [--mode ...]
          run-sql     --file <script.sql[.gz]> --target <conn> --database <db> [--continue-on-error]
          run         <job file | backup folder | file.sql> [--restart]     run or resume a job (also one made in DumpSQL.exe)
          export-sql  --in <backup folder> [--out <file.sql[.gz]>] [--dialect ...] [--rows N] [--no-data] [--keep-existing]
                      [--create-database | --drop-database] [--database-name N]

        INFORMATION
          status      <job file | folder | file.sql>       state of a job (exit code 0 = completed, 1 = failed, 3 = not finished)
          backup-info <backup folder>
          sessions                                     sessions saved in DumpSQL (passwords are never shown)
          databases   --source <conn>
          tables      --source <conn> --database <db> [--views]

        CONNECTIONS (<conn>)
          "My server"                                  a session saved in DumpSQL (with its password, proxy and SSH tunnel)
          mariadb://user:password@host:3306            also mysql://...
          sqlserver://user:password@host:1433          sqlserver://host?integrated=true&encrypt=true&trust=true
          sqlite:C:\data\file.db                       or simply a path ending in .db / .sqlite
          ...?proxy=socks5://127.0.0.1:9050            route through a SOCKS5 proxy
          Passwords: --source-password / --target-password, or (better, not visible in the process list)
          the environment variables DSQL_SOURCE_PASSWORD / DSQL_TARGET_PASSWORD.

        COMMON OPTIONS
          --tables a,b,sales.*   --exclude log_*      tables to include / leave out (* and ? wildcards)
          --no-data  --no-schema  --no-objects  --no-indexes  --no-foreign-keys
          --chunk-rows N  --delay-ms N  --rows-per-second N  --pause-after-rows N --pause-minutes M  --window 01:00-06:00
          --read-committed  --retries N  --retry-delay S  --target-schema S  --name "job name"  --job-file <path>
          --json      machine readable output: one JSON object per line ("type": log | progress | status | data | result)
          --quiet     only warnings, errors and the result

        EXIT CODES
          0 completed   1 failed   2 wrong arguments   3 stopped / not finished (resume with "dsql run")

        JSON REQUEST EXAMPLE (dsql request job.json --json, or pipe it into "dsql request -")
          { "command": "backup", "source": "mariadb://backup@db1:3306", "database": "shop",
            "out": "D:\\Backups\\shop.sql", "format": "sql", "dialect": "mariadb", "tables": ["orders", "customers"] }

        DOCUMENTATION
          Docs\dsql-api.md next to dsql.exe: every command, the JSON output and how to call dsql from other programs.
        """;
}
