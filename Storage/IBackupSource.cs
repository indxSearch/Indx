using Microsoft.Data.Sqlite;
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;

namespace IndxServer.Storage
{
    /// <summary>
    /// A store that can take a complete, verified copy of itself into a folder: what a backup job
    /// asks of each database it protects, without knowing how the store keeps its data. The SQLite
    /// stores (<see cref="SqLiteManager"/>, and <see cref="Persistence"/> through it) do it with
    /// <see cref="SqLiteBackup"/>; another storage behind <see cref="IPersistence"/> implements it its
    /// own way, or not at all. The job around it - when, how many copies are kept, who is told of a
    /// failure - is the caller's.
    /// </summary>
    // Oct 2026, backlog 26: until then the server's backup job reached past the storage layer and
    // copied the SQLite files itself.
    public interface IBackupSource
    {
        /// <summary>The store's name, which a copy is named after (<c>indx</c> for indx.db).</summary>
        string Name { get; }

        /// <summary>
        /// Takes a copy into <paramref name="folder"/> and verifies it. Null when there is nothing to
        /// copy (the store has not been created yet); otherwise the outcome, a failure included,
        /// which is reported in <see cref="BackupResult.Error"/> and never thrown.
        /// </summary>
        BackupResult? TryBackup(string folder);
    }

    /// <summary>One store's outcome of a backup: where the copy is and how large, how long it took,
    /// and on failure why (<see cref="CopyPath"/> null, no copy left behind).</summary>
    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    public sealed record BackupResult(string Database, string? CopyPath, long Bytes, TimeSpan Duration, string? Error);

    /// <summary>
    /// The SQLite copy: <c>VACUUM INTO</c> a timestamped file, writers on the live database carrying
    /// on (WAL), then <c>PRAGMA integrity_check</c> on the copy - which doubles as early corruption
    /// detection on the source: the day to learn a database is corrupt is backup day, not restore
    /// day. A copy that fails verification is deleted; a failed backup must never look like a good
    /// one. The copy is a plain SQLite file, so restoring it is a file copy.
    /// </summary>
    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    public static class SqLiteBackup
    {
        /// <summary>
        /// A verified copy of the database at <paramref name="databasePath"/> in
        /// <paramref name="folder"/>, named <c>{name}-{UTC timestamp}.db</c>; null when there is no
        /// such file.
        /// </summary>
        public static BackupResult? Take(string? databasePath, string folder, string name)
        {
            if (string.IsNullOrEmpty(databasePath) || !File.Exists(databasePath))
                return null;
            var target = Path.Combine(folder, $"{name}-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.db");
            var started = Stopwatch.StartNew();
            try
            {
                using (var conn = new SqliteConnection($"Data Source={databasePath}"))
                {
                    conn.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "VACUUM INTO $path";
                    cmd.Parameters.AddWithValue("$path", target);
                    cmd.CommandTimeout = 3600; // a gigabyte-class indx.db is a long rewrite
                    cmd.ExecuteNonQuery();
                }
                using (var check = new SqliteConnection($"Data Source={target};Mode=ReadOnly"))
                {
                    check.Open();
                    using var cmd = check.CreateCommand();
                    cmd.CommandText = "PRAGMA integrity_check";
                    if (cmd.ExecuteScalar() as string != "ok")
                    {
                        SqliteConnection.ClearPool(check);
                        File.Delete(target);
                        return new BackupResult(name, null, 0, started.Elapsed,
                            "the copy failed integrity_check — the SOURCE database may be corrupt; " +
                            "do not restart blindly, investigate first");
                    }
                }
                return new BackupResult(name, target, new FileInfo(target).Length, started.Elapsed, null);
            }
            catch (SqliteException ex)
            {
                try { if (File.Exists(target)) File.Delete(target); } catch (IOException) { }
                return new BackupResult(name, null, 0, started.Elapsed, ex.Message);
            }
        }
    }
}
