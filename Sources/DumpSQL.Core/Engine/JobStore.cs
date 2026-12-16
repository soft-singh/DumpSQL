using DumpSQL.Core.Formats;

namespace DumpSQL.Core.Engine;

public static class JobStore
{
    private static readonly object SaveLock = new();

    public static JobManifest Load(string path)
    {
        var full = Path.GetFullPath(path);
        var job = Json.Load<JobManifest>(full) ?? throw new InvalidDataException("Invalid job file.");
        job.FilePath = full;
        return job;
    }

    /// <summary>Saves the job atomically. Paths inside the job folder are stored relative so the folder can be moved.</summary>
    public static void Save(JobManifest job, string? path = null)
    {
        if (path != null) job.FilePath = Path.GetFullPath(path);
        if (job.FilePath == null) throw new InvalidOperationException("Job has no file path.");
        lock (SaveLock)
        {
            var srcPath = job.Source.Path;
            var dstPath = job.Target.Path;
            try
            {
                job.Source.Path = MakeRelative(job, job.ResolvePath(srcPath));
                job.Target.Path = MakeRelative(job, job.ResolvePath(dstPath));
                job.UpdatedUtc = DateTime.UtcNow;
                Json.SaveAtomic(job.FilePath, job);
            }
            finally
            {
                job.Source.Path = job.ResolvePath(srcPath);
                job.Target.Path = job.ResolvePath(dstPath);
            }
        }
    }

    private static string? MakeRelative(JobManifest job, string? path)
    {
        if (string.IsNullOrEmpty(path) || job.Directory == null) return path;
        var rel = Path.GetRelativePath(job.Directory, path);
        return rel.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(rel) ? path : rel;
    }

    /// <summary>
    /// Job file of a backup into a single SQL file: in the jobs folder (the work folder next to the file is removed
    /// at the end), always the same for the same file, so an unfinished backup to that file can be found again.
    /// </summary>
    public static string SqlFileJobPath(string sqlFile, string jobsFolder)
    {
        var full = Path.GetFullPath(sqlFile);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(full.ToUpperInvariant())))[..8].ToLowerInvariant();
        var safe = string.Concat(Path.GetFileName(full).Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
        return Path.Combine(jobsFolder, $"{safe}-{hash}{JobManifest.Extension}");
    }

    /// <summary>Work folder of a backup into a single SQL file: "&lt;file&gt;.parts" next to it.</summary>
    public static string SqlFileWorkFolder(string sqlFile) => Path.GetFullPath(sqlFile) + ".parts";

    /// <summary>Default job file for a job: inside the backup folder for backups, next to the target otherwise.</summary>
    public static string DefaultJobPath(JobManifest job, string jobsFolder)
    {
        if (job.Type == JobType.Backup && !string.IsNullOrEmpty(job.Options.SqlFile))
            return SqlFileJobPath(job.Options.SqlFile, jobsFolder);
        if (job.Type == JobType.Backup && !string.IsNullOrEmpty(job.Target.Path))
            return Path.Combine(job.Target.Path, BackupLayout.JobFileName);
        if (job.Type == JobType.Restore && !string.IsNullOrEmpty(job.Source.Path))
            return Path.Combine(job.Source.Path, $"restore-{job.Id.ToString()[..8]}{JobManifest.Extension}");
        var safe = string.Concat(job.Name.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
        return Path.Combine(jobsFolder, $"{safe}-{job.Id.ToString()[..8]}{JobManifest.Extension}");
    }
}
