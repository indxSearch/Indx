using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace IndxServer.Storage;
/// <summary>
/// Provides SQLite-based implementation of database operations for managing users, datasets, and JSON records.
/// This class is thread-safe and supports multi-threaded access.
/// </summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
public class SqLiteManager : IDatabaseManager, IBackupSource
{
    #region Public Constructors
    /// <summary>
    /// Initializes a new instance of the <see cref="SqLiteManager"/> class.
    /// The folder will be created if it doesn't exist.
    /// </summary>
    /// <param name="databaseFileFullPath">The folder path where the database file will be stored.</param>
    /// <param name="createOrOpenDatabase"></param>
    /// <exception cref="Exception">Thrown when SQLite doesn't support multithreading.</exception>
    public SqLiteManager(string databaseFileFullPath, bool createOrOpenDatabase = false)
    {
        SQLitePCL.Batteries.Init();
        // ensure multi-threading is supported
        if (SQLitePCL.raw.sqlite3_threadsafe() != 1)
            throw new Exception(nameof(SqLiteManager) + ":ctor sqLite mode do not support multithreading");
        DatabaseFileFullPath = databaseFileFullPath;
        Name = Path.GetFileNameWithoutExtension(databaseFileFullPath);
        var folders = Path.GetDirectoryName(databaseFileFullPath);
        Persistence.CreateFolders(folders);
        if (createOrOpenDatabase && !DatabaseExists())
            CreateDatabase();
    }
    #endregion Public Constructors

    #region Public Properties
    /// <inheritdoc/>
    public string DatabaseFileFullPath { get; }

    /// <summary>The records each dataset holds, counted once and kept by the writes
    /// (<see cref="JsonRecordCounts"/>, 27 Nov 2026).</summary>
    internal JsonRecordCounts Counts => _counts ??= JsonRecordCounts.For(DatabaseFileFullPath);
    private JsonRecordCounts? _counts;

    /// <summary>What a backup copy is named after (<see cref="IBackupSource"/>): the database file's
    /// name without its extension (<c>indx</c> for indx.db) unless set at construction, as a server
    /// does whose copies keep one name whatever its file is called.</summary>
    public string Name { get; init; }
    #endregion Public Properties

    #region Public Methods
    /// <summary>A verified copy of the database file in <paramref name="folder"/>
    /// (<see cref="SqLiteBackup.Take"/>); null before the database exists.</summary>
    public BackupResult? TryBackup(string folder) => SqLiteBackup.Take(DatabaseFileFullPath, folder, Name);

    /// <inheritdoc/>
    public SqliteConnection CreateConnection()
    {
        var connection = new SqliteConnection($"Data Source={DatabaseFileFullPath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA foreign_keys = ON;";
        command.ExecuteNonQuery();
        // The first connection to the file in this process brings it to the current shape.
        SqLiteSchema.EnsureCurrent(DatabaseFileFullPath, connection);
        return connection;
    }

    /// <summary>
    /// Brings the file to the current shape if it is older (<see cref="SqLiteSchema"/>: datasets
    /// with ids, records keyed by them, 1 Dec 2026), and says whether it had to. Every connection
    /// the manager makes does this the first time, so calling it is only a way to choose when the
    /// migration's minutes are spent (about 4 per 5 million records, with the VACUUM after it) and
    /// to log it.
    /// </summary>
    /// <returns>True when the file was migrated now.</returns>
    public bool EnsureCurrentSchema()
    {
        if (!DatabaseExists())
            return false;
        var connection = new SqliteConnection($"Data Source={DatabaseFileFullPath}");
        connection.Open();
        try
        {
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA foreign_keys = ON;";
                command.ExecuteNonQuery();
            }
            return SqLiteSchema.EnsureCurrent(DatabaseFileFullPath, connection);
        }
        finally
        {
            connection.Dispose();
        }
    }

    /// <inheritdoc/>
    public void CreateDatabase()
    {
        using var connection = CreateConnection();
        using var transaction = connection.BeginTransaction();
        try
        {
            using (var command = connection.CreateCommand())
            {
                command.CommandText = @"
                    CREATE TABLE IF NOT EXISTS User (
                        UserName VARCHAR(50) PRIMARY KEY
                    );

                    " + SqLiteSchema.DataSetTable + @"

                    CREATE TABLE IF NOT EXISTS DatasetSynonyms (
                        DataSetName VARCHAR(50) NOT NULL,
                        UserName VARCHAR(50) NOT NULL,
                        ListJson TEXT,
                        UpdatedUtc TEXT,
                        PRIMARY KEY (DataSetName, UserName),
                        FOREIGN KEY(DataSetName, UserName)
                            REFERENCES DataSet(Name, UserName) ON DELETE CASCADE
                    );

                    " + SqLiteSchema.JsonDataTable + @"
                    " + SqLiteSchema.PendingDeletesTable + @"

                    CREATE TABLE IF NOT EXISTS DataSetAccess (
                        DataSetName     VARCHAR(50) NOT NULL,
                        OwnerUserName   VARCHAR(50) NOT NULL,
                        GranteeUserName VARCHAR(50) NOT NULL,
                        Role            VARCHAR(20) NOT NULL,
                        PRIMARY KEY (DataSetName, OwnerUserName, GranteeUserName),
                        FOREIGN KEY (DataSetName, OwnerUserName)
                            REFERENCES DataSet(Name, UserName) ON DELETE CASCADE
                    );

                    CREATE INDEX IF NOT EXISTS idx_GranteeUserName ON DataSetAccess(GranteeUserName);
                    ";
                command.ExecuteNonQuery();
            }
            // A file made anew (one deleted under the process, in the tests) holds nothing held before.
            Counts.Commit(transaction.Commit, c => c.ForgetAll());
        }
        catch (Exception ex)
        {
            transaction.Rollback();
            throw new Exception("CreateDatabase failed, rolling back", ex);
        }
    }

    /// <inheritdoc/>
    public bool DatabaseExists()
    {
        return File.Exists(DatabaseFileFullPath);
    }

    /// <inheritdoc/>
    public bool DataSetExists(string name, string userName)
    {
        using var connection = CreateConnection();
        using var command = connection.CreateCommand();
        // Check if the DataSet table exists
        command.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name='DataSet'";
        lock (_lock)
        {
            var tableExists = command.ExecuteScalar() != null;
            if (!tableExists)
                return false;
        }
        // Check if the specified dataset exists
        command.CommandText = "SELECT COUNT(*) FROM DataSet WHERE Name = @Name AND UserName = @UserName";
        command.Parameters.AddWithValue("@Name", name);
        command.Parameters.AddWithValue("@UserName", userName);

        return Convert.ToInt32(command.ExecuteScalar()) > 0;
    }
    /// <inheritdoc/>
    public void DeleteAllJsonDataForDataSet(string dataSetName, string userName)
    {
        SqliteTransaction transaction = null;
        try
        {
            using var connection = CreateConnection();
            using (transaction = connection.BeginTransaction())
            using (SqliteCommand command = connection.CreateCommand())
            {
                command.CommandText = "DELETE FROM JsonData WHERE " + SqLiteSchema.InDataSet;
                command.Parameters.AddWithValue("@Name", dataSetName);
                command.Parameters.AddWithValue("@UserName", userName);
                command.ExecuteNonQuery();
                Counts.Commit(transaction.Commit, c => c.Set(dataSetName, userName, 0));
            }
        }
        catch (Exception ex) when (transaction != null)
        {
            transaction.Rollback();
            throw new Exception("SqLiteManager DeleteAllJsonForDataSet failed", ex);
        }
    }

    /// <inheritdoc/>
    public void DeleteAllJsonDataForDataSet(SqliteConnection connection, string dataSetName, string userName)
    {
        // The caller's commit is not seen here, so the count can no longer be kept.
        Counts.MarkUncounted(dataSetName, userName);
        DeleteAllJsonDataInLoad(connection, dataSetName, userName);
    }

    /// <summary><see cref="DeleteAllJsonDataForDataSet(SqliteConnection, string, string)"/> for a
    /// load handle, whose commit (Persistence.EndLoad) keeps the count.</summary>
    internal void DeleteAllJsonDataInLoad(SqliteConnection connection, string dataSetName, string userName)
    {
        // DO NOT create a transaction here - the caller (the load handle) owns it so the
        // clear and the subsequent appends commit/roll back as a single atomic unit.
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM JsonData WHERE " + SqLiteSchema.InDataSet;
        command.Parameters.AddWithValue("@Name", dataSetName);
        command.Parameters.AddWithValue("@UserName", userName);
        command.ExecuteNonQuery();
    }

    /// <inheritdoc/>
    public void DeleteDataSet(string name, string userName) => DeleteDataSet(name, userName, null);

    /// <summary>
    /// Deletes a dataset and its records, the records in batches (<see cref="DeleteBatchRecords"/>),
    /// each its own transaction, reporting the records deleted so far after each.
    /// <para>The dataset goes first, in one small transaction: its <c>DataSet</c> row, its synonyms
    /// and its access grants, with the records left behind and the delete recorded in
    /// <c>PendingDataSetDeletes</c> by the dataset's id. From then on the dataset does not exist,
    /// so nothing can load its records again while they go, and a new dataset of the name gets a
    /// new id. Then the records, a batch at a time, so other writers to the file get in between:
    /// one transaction over millions of records held the file's one write lock for minutes, and a
    /// writer waiting longer than the command timeout, 30 s, failed. Measured on a customer's
    /// dataset of 646 000 records: 14 s in all, the longest batch 2.6 s. The last batch removes the pending
    /// row.</para>
    /// <para>A delete stopped part way (a crash) is finished by <see cref="FinishPendingDeletes"/>.</para>
    /// </summary>
    /// <param name="name">The dataset.</param>
    /// <param name="userName">Its owner.</param>
    /// <param name="recordsDeleted">Called after each batch with the records deleted so far; may be null.</param>
    public void DeleteDataSet(string name, string userName, Action<long>? recordsDeleted)
    {
        BeginDeleteDataSet(name, userName);
        FinishDeleteDataSet(name, userName, recordsDeleted);
    }

    /// <summary>
    /// The first half of <see cref="DeleteDataSet(string, string, Action{long})"/>: the dataset's
    /// own rows go (its <c>DataSet</c> row, synonyms and access grants) and the delete is recorded
    /// as pending, in one small transaction. Its records stay until
    /// <see cref="FinishDeleteDataSet"/>. A caller holding the dataset in memory lets go of it
    /// between the two, so it is not kept for the minutes the records take.
    /// </summary>
    public void BeginDeleteDataSet(string name, string userName) => RemoveDataSetRows(name, userName);

    /// <summary>
    /// The second half of <see cref="DeleteDataSet(string, string, Action{long})"/>: the records of
    /// every delete of this name and owner begun by <see cref="BeginDeleteDataSet"/>, in batches,
    /// and then their pending rows.
    /// </summary>
    /// <param name="name">The dataset.</param>
    /// <param name="userName">Its owner.</param>
    /// <param name="recordsDeleted">Called after each batch with the records deleted so far; may be null.</param>
    public void FinishDeleteDataSet(string name, string userName, Action<long>? recordsDeleted)
    {
        long before = 0;
        foreach (var (id, _, _) in PendingDeletes(name, userName))
        {
            long offset = before;
            before += DeleteRecordsOfPendingDelete(id, recordsDeleted == null ? null : done => recordsDeleted(offset + done));
        }
    }

    /// <summary>
    /// Finishes every delete that was stopped part way (<see cref="DeleteDataSet(string, string, Action{long})"/>):
    /// deletes the records left behind, in batches, and the pending rows. A server calls it at
    /// startup; it may run beside the server's work, since the records it deletes belong to no
    /// dataset any more.
    /// </summary>
    /// <param name="recordsDeleted">Called after each batch with the dataset, its owner and the records deleted so far; may be null.</param>
    /// <returns>The deletes finished.</returns>
    public int FinishPendingDeletes(Action<string, string, long>? recordsDeleted = null)
    {
        var pending = PendingDeletes(null, null);
        foreach (var (id, name, userName) in pending)
            DeleteRecordsOfPendingDelete(id, recordsDeleted == null ? null : done => recordsDeleted(name, userName, done));
        return pending.Count;
    }

    /// <summary>The records a delete removes per transaction (30 Nov 2026: at most 2.6 s a batch on a customer's dataset of 646 000 records).</summary>
    internal int DeleteBatchRecords { get; set; } = 50_000;

    private List<(long Id, string Name, string UserName)> PendingDeletes(string? name, string? userName)
    {
        var pending = new List<(long, string, string)>();
        using var connection = CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = name == null
            ? "SELECT DataSetId, Name, UserName FROM PendingDataSetDeletes ORDER BY DataSetId"
            : "SELECT DataSetId, Name, UserName FROM PendingDataSetDeletes WHERE Name = @Name AND UserName = @UserName ORDER BY DataSetId";
        if (name != null)
        {
            command.Parameters.AddWithValue("@Name", name);
            command.Parameters.AddWithValue("@UserName", userName);
        }
        using var reader = command.ExecuteReader();
        while (reader.Read())
            pending.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2)));
        return pending;
    }

    /// <summary>The dataset's own rows, and the pending delete recorded, in one transaction. The
    /// foreign keys are off for it, so the records stay: they go in batches after.</summary>
    private void RemoveDataSetRows(string name, string userName)
    {
        using var connection = CreateConnection();
        using (var fkOff = connection.CreateCommand())
        {
            fkOff.CommandText = "PRAGMA foreign_keys = OFF;";
            fkOff.ExecuteNonQuery();
        }
        try
        {
            using var transaction = connection.BeginTransaction();
            try
            {
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = @"INSERT OR IGNORE INTO PendingDataSetDeletes (DataSetId, Name, UserName, Started)
                        SELECT Id, Name, UserName, @Started FROM DataSet WHERE Name = @Name AND UserName = @UserName";
                    cmd.Parameters.AddWithValue("@Name", name);
                    cmd.Parameters.AddWithValue("@UserName", userName);
                    cmd.Parameters.AddWithValue("@Started", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    cmd.ExecuteNonQuery();
                }
                // The children that cascade went with the DataSet row before; a database made before
                // either table existed does not have it.
                foreach (var (table, nameColumn, ownerColumn) in new[] {
                    ("DataSetAccess", "DataSetName", "OwnerUserName"),
                    ("DatasetSynonyms", "DataSetName", "UserName") })
                {
                    if (!TableExists(connection, table))
                        continue;
                    using var cmd = connection.CreateCommand();
                    cmd.CommandText = $"DELETE FROM {table} WHERE {nameColumn} = @Name AND {ownerColumn} = @UserName";
                    cmd.Parameters.AddWithValue("@Name", name);
                    cmd.Parameters.AddWithValue("@UserName", userName);
                    cmd.ExecuteNonQuery();
                }
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM DataSet WHERE Name = @Name AND UserName = @UserName";
                    cmd.Parameters.AddWithValue("@Name", name);
                    cmd.Parameters.AddWithValue("@UserName", userName);
                    cmd.ExecuteNonQuery();
                }
                Counts.Commit(transaction.Commit, c => c.Forget(name, userName));
            }
            catch (Exception ex)
            {
                transaction.Rollback();
                throw new Exception("DeleteDataSet failed, transaction rolled back.", ex);
            }
        }
        finally
        {
            using var fkOn = connection.CreateCommand();
            fkOn.CommandText = "PRAGMA foreign_keys = ON;";
            fkOn.ExecuteNonQuery();
        }
    }

    /// <summary>The records of a pending delete, a batch per transaction by the primary key's
    /// order, and then its pending row. Returns the records deleted.</summary>
    private long DeleteRecordsOfPendingDelete(long dataSetId, Action<long>? recordsDeleted)
    {
        using var connection = CreateConnection();
        long done = 0;
        while (true)
        {
            int deleted;
            using (var transaction = connection.BeginTransaction())
            {
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = @"DELETE FROM JsonData WHERE rowid IN
                        (SELECT rowid FROM JsonData WHERE DataSetId = @Id LIMIT @Batch)";
                    cmd.Parameters.AddWithValue("@Id", dataSetId);
                    cmd.Parameters.AddWithValue("@Batch", DeleteBatchRecords);
                    deleted = cmd.ExecuteNonQuery();
                }
                if (deleted < DeleteBatchRecords)
                {
                    // The last batch: the delete is over with it.
                    using var cmd = connection.CreateCommand();
                    cmd.CommandText = "DELETE FROM PendingDataSetDeletes WHERE DataSetId = @Id";
                    cmd.Parameters.AddWithValue("@Id", dataSetId);
                    cmd.ExecuteNonQuery();
                }
                transaction.Commit();
            }
            done += deleted;
            if (deleted > 0)
                recordsDeleted?.Invoke(done);
            if (deleted < DeleteBatchRecords)
                return done;
        }
    }

    private static bool TableExists(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = @Table";
        command.Parameters.AddWithValue("@Table", table);
        return command.ExecuteScalar() != null;
    }

    /// <summary>A record's key as the Id column holds it (20 Nov 2026): a plain whole number as the
    /// number, as every key was until then; any other text with "t:" before it. The column is an
    /// INTEGER, and SQLite stores a text that reads as a number ("007", "12.0", " 8", "+9", "1e3")
    /// as that number, so "007" and 7 would be one row; with the prefix no text reads as one.</summary>
    internal static object StoredId(string id) =>
        Indx.Json.TextKeys.AsNumber(id) is long number ? number : "t:" + id;

    /// <summary>Removes a record on a load handle's connection, inside its transaction; the
    /// handle's commit (Persistence.EndLoad) keeps the count. The rows removed, 0 or 1.</summary>
    internal int DeleteJsonRecordInLoad(SqliteConnection connection, string id, string dataSetName, string userName)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM JsonData WHERE Id = @Id AND " + SqLiteSchema.InDataSet;
        command.Parameters.AddWithValue("@Id", StoredId(id));
        command.Parameters.AddWithValue("@Name", dataSetName);
        command.Parameters.AddWithValue("@UserName", userName);
        return command.ExecuteNonQuery();
    }

    /// <summary>Saves the field configuration on a load handle's connection, inside its
    /// transaction, so it commits with the load's records or not at all.</summary>
    internal void UpdateFieldConfigurationInLoad(SqliteConnection connection, string dataSetName, string userName, string newFieldConfig)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE DataSet SET FieldConfiguration = @NewFieldConfig WHERE Name = @Name AND UserName = @UserName";
        command.Parameters.AddWithValue("@NewFieldConfig", newFieldConfig);
        command.Parameters.AddWithValue("@Name", dataSetName);
        command.Parameters.AddWithValue("@UserName", userName);
        command.ExecuteNonQuery();
    }

    /// <inheritdoc/>
    public bool DeleteJsonRecord(string id, string dataSetName, string userName)
    {
        using var connection = CreateConnection();
        using var transaction = connection.BeginTransaction();
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM JsonData WHERE Id = @Id AND " + SqLiteSchema.InDataSet;
            command.Parameters.AddWithValue("@Id", StoredId(id));
            command.Parameters.AddWithValue("@Name", dataSetName);
            command.Parameters.AddWithValue("@UserName", userName);

            int affectedRows = command.ExecuteNonQuery();
            Counts.Commit(transaction.Commit, c => c.Add(dataSetName, userName, -affectedRows));

            return affectedRows > 0;
        }
        catch (Exception ex)
        {
            transaction.Rollback();
            throw new Exception("DeleteJsonRecord failed, transaction rolled back.", ex);
        }
    }

    /// <inheritdoc/>
    public void DeleteUser(string userName)
    {
        using var connection = CreateConnection();
        using var transaction = connection.BeginTransaction();
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM User WHERE UserName = @UserName";
            command.Parameters.AddWithValue("@UserName", userName);
            command.ExecuteNonQuery();
            // Its datasets and their records go by cascade.
            Counts.Commit(transaction.Commit, c => c.ForgetUser(userName));
        }
        catch (Exception ex)
        {
            transaction.Rollback();
            throw new Exception("DeleteUser failed, transaction rolled back.", ex);
        }
    }
    /// <inheritdoc/>
    public void DropDatabase()
    {
        if (DatabaseExists())
        {
            try
            {
                string backupPath = DatabaseFileFullPath + ".backup";
                File.Copy(DatabaseFileFullPath, backupPath, true);
                File.Delete(DatabaseFileFullPath);
                // WAL mode creates sidecar files that must be removed with the database
                var walPath = DatabaseFileFullPath + "-wal";
                var shmPath = DatabaseFileFullPath + "-shm";
                if (File.Exists(walPath)) File.Delete(walPath);
                if (File.Exists(shmPath)) File.Delete(shmPath);
                Counts.Commit(() => { }, c => c.ForgetAll());
                SqLiteSchema.Forget(DatabaseFileFullPath);
            }
            catch (Exception)
            {
                throw;
            }
        }
    }

    /// <inheritdoc/>
    public IEnumerable<string> GetJsonRecords(string dataSetName, string userName)
    {
        using var connection = CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT RawText FROM JsonData WHERE " + SqLiteSchema.InDataSet;
        command.Parameters.AddWithValue("@Name", dataSetName);
        command.Parameters.AddWithValue("@UserName", userName);

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            yield return reader.GetString(0);
        }
    }

    /// <inheritdoc/>
    public List<string> GetUserDataSets(string userName)
    {
        List<string> names = [];
        using (var connection = CreateConnection())
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT DISTINCT Name FROM DataSet WHERE UserName = @UserName";
            command.Parameters.AddWithValue("@UserName", userName);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                names.Add(reader.GetString(0));
            }
        }
        return names;
    }

    /// <inheritdoc/>
    public List<(string DataSetName, string UserName)> GetAllDataSets()
    {
        var results = new List<(string, string)>();
        using (var connection = CreateConnection())
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT DISTINCT Name, UserName FROM DataSet ORDER BY UserName, Name";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                results.Add((reader.GetString(0), reader.GetString(1)));
        }
        return results;
    }

    /// <inheritdoc/>
    public List<string> GetUsers()
    {
        List<string> users = [];

        using (var connection = CreateConnection())
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT UserName FROM User ORDER BY UserName";

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                users.Add(reader.GetString(0));
            }
        }

        return users;
    }

    /// <inheritdoc/>
    public void InsertDataSet(string name, string userName, int indxConfig, string documentFieldsSerialized)
    {
        using var connection = CreateConnection();
        using var transaction = connection.BeginTransaction();
        try
        {
            // Ensure user exists first
            using (var checkUserCommand = connection.CreateCommand())
            {
                checkUserCommand.CommandText = "INSERT OR IGNORE INTO User (UserName) VALUES (@UserName)";
                checkUserCommand.Parameters.AddWithValue("@UserName", userName);
                checkUserCommand.ExecuteNonQuery();
            }

            // Use INSERT OR REPLACE for atomic insert
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT OR REPLACE INTO DataSet (Name, UserName, IndxConfiguration, FieldConfiguration) VALUES (@Name, @UserName, @IndxConfig, @FieldConfig)";
            command.Parameters.AddWithValue("@Name", name);
            command.Parameters.AddWithValue("@UserName", userName);
            command.Parameters.AddWithValue("@IndxConfig", indxConfig);
            command.Parameters.AddWithValue("@FieldConfig", documentFieldsSerialized);
            command.ExecuteNonQuery();

            // A replace deletes the row it replaces, which may take its records by cascade.
            Counts.Commit(transaction.Commit, c => c.Forget(name, userName));
        }
        catch (Exception ex)
        {
            transaction.Rollback();
            throw new Exception("InsertDataSet failed, transaction rolled back.", ex);
        }
    }

    /// <inheritdoc/>
    /// <inheritdoc/>
    public bool InsertJsonRecord(SqliteConnection connection, string id, string dataSetName, string userName, string rawText)
    {
        // The caller's commit is not seen here, so the count can no longer be kept.
        Counts.MarkUncounted(dataSetName, userName);
        return InsertJsonRecordInLoad(connection, id, dataSetName, userName, rawText);
    }

    /// <summary><see cref="InsertJsonRecord(SqliteConnection, string, string, string, string)"/> for a
    /// load handle, whose commit (Persistence.EndLoad) keeps the count.</summary>
    internal bool InsertJsonRecordInLoad(SqliteConnection connection, string id, string dataSetName, string userName, string rawText)
    {
        // DO NOT create transaction here - let the caller manage it for batch operations
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO JsonData (DataSetId, Id, RawText) VALUES ((SELECT Id FROM DataSet WHERE Name = @Name AND UserName = @UserName), @Id, @RawText)";
        command.Parameters.AddWithValue("@Id", StoredId(id));
        command.Parameters.AddWithValue("@Name", dataSetName);
        command.Parameters.AddWithValue("@UserName", userName);
        command.Parameters.AddWithValue("@RawText", rawText);

        command.ExecuteNonQuery();
        return true;
    }

    /// <inheritdoc/>
    public void InsertUser(string userName)
    {
        using var connection = CreateConnection();
        using var transaction = connection.BeginTransaction();
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO User (UserName) VALUES (@UserName)";
            command.Parameters.AddWithValue("@UserName", userName);
            command.ExecuteNonQuery();
            transaction.Commit();
        }
        catch (Exception ex)
        {
            transaction.Rollback();
            throw new Exception("InsertUser failed, transaction rolled back.", ex);
        }
    }

    /// <inheritdoc/>
    public int NumberOfJsonRecordsInDataSet(string dataSetName, string userName) =>
        Counts.Get(dataSetName, userName, () => CountJsonRecords(dataSetName, userName));

    /// <summary>The count from the table itself, which <see cref="NumberOfJsonRecordsInDataSet"/>
    /// takes once and then keeps (27 Nov 2026).</summary>
    internal int CountJsonRecords(string dataSetName, string userName)
    {
        using var connection = CreateConnection();

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM JsonData WHERE " + SqLiteSchema.InDataSet;
        command.Parameters.AddWithValue("@Name", dataSetName);
        command.Parameters.AddWithValue("@UserName", userName);

        return Convert.ToInt32(command.ExecuteScalar());
    }

    /// <inheritdoc/>
    public int? ReadDataSetConfiguration(string dataSetName, string userName)
    {
        if (!DataSetExists(dataSetName, userName))
        {
            return null;
        }
        using var connection = CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT IndxConfiguration FROM DataSet WHERE Name = @Name AND UserName = @UserName";
        command.Parameters.AddWithValue("@Name", dataSetName);
        command.Parameters.AddWithValue("@UserName", userName);

        var result = command.ExecuteScalar();
        if (result == null)
        {
            return null;
        }
        else
        {
            return Convert.ToInt32(result);
        }
    }

    /// <inheritdoc/>
    public string? ReadDocumentFields(string dataSetName, string userName)
    {
        if (!DataSetExists(dataSetName, userName))
        {
            return null;
        }
        using var connection = CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT FieldConfiguration FROM DataSet WHERE Name = @Name AND UserName = @UserName";
        command.Parameters.AddWithValue("@Name", dataSetName);
        command.Parameters.AddWithValue("@UserName", userName);

        var result = command.ExecuteScalar();
        if (result == null)
            return null;
        else
            return result.ToString();
    }

    /// <inheritdoc/>
    public bool UpdateFieldConfiguration(string dataSetName, string userName, string newFieldConfig)
    {
        using var connection = CreateConnection();
        using var transaction = connection.BeginTransaction();
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE DataSet SET FieldConfiguration = @NewFieldConfig WHERE Name = @Name AND UserName = @UserName";
            command.Parameters.AddWithValue("@NewFieldConfig", newFieldConfig);
            command.Parameters.AddWithValue("@Name", dataSetName);
            command.Parameters.AddWithValue("@UserName", userName);

            int affectedRows = command.ExecuteNonQuery();
            transaction.Commit();
            return affectedRows > 0;
        }
        catch (Exception ex)
        {
            transaction.Rollback();
            throw new Exception("UpdateFieldConfiguration failed, transaction rolled back.", ex);
        }
    }

    /// <inheritdoc/>
    public void EnsureKeepAliveColumn()
    {
        lock (_lock)
        {
            using var connection = CreateConnection();

            // PRAGMA table_info returns one row per column (empty if the table doesn't exist yet —
            // then CreateDatabase will add the column with the schema above, so nothing to migrate).
            bool tableExists = false, hasColumn = false;
            using (var info = connection.CreateCommand())
            {
                info.CommandText = "PRAGMA table_info(DataSet)";
                using var reader = info.ExecuteReader();
                while (reader.Read())
                {
                    tableExists = true;
                    if (string.Equals(reader.GetString(1), "KeepAliveTimeHrs", StringComparison.OrdinalIgnoreCase))
                    {
                        hasColumn = true;
                        break;
                    }
                }
            }

            if (tableExists && !hasColumn)
            {
                using var alter = connection.CreateCommand();
                // Existing rows backfill to the sentinel (int.MaxValue) so pre-migration datasets keep
                // today's "warmed at startup, never disposed" behaviour.
                alter.CommandText = "ALTER TABLE DataSet ADD COLUMN KeepAliveTimeHrs INTEGER NOT NULL DEFAULT 2147483647";
                alter.ExecuteNonQuery();
            }
        }
    }

    /// <inheritdoc/>
    public void EnsureSynonymSchema()
    {
        lock (_lock)
        {
            using var connection = CreateConnection();
            using var command = connection.CreateCommand();
            // Purely additive, so CREATE IF NOT EXISTS covers a fresh database and one that predates
            // synonyms alike. No column migration: the list lives in its own table, keyed by the
            // dataset it belongs to, and the foreign key removes it with the dataset.
            command.CommandText = @"
                CREATE TABLE IF NOT EXISTS DatasetSynonyms (
                    DataSetName VARCHAR(50) NOT NULL,
                    UserName VARCHAR(50) NOT NULL,
                    ListJson TEXT,
                    UpdatedUtc TEXT,
                    PRIMARY KEY (DataSetName, UserName),
                    FOREIGN KEY(DataSetName, UserName)
                        REFERENCES DataSet(Name, UserName) ON DELETE CASCADE
                );";
            command.ExecuteNonQuery();
        }
    }

    /// <inheritdoc/>
    public string? ReadSynonyms(string dataSetName, string userName)
    {
        using var connection = CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ListJson FROM DatasetSynonyms WHERE DataSetName = @Name AND UserName = @UserName";
        command.Parameters.AddWithValue("@Name", dataSetName);
        command.Parameters.AddWithValue("@UserName", userName);
        return command.ExecuteScalar() as string;
    }

    /// <inheritdoc/>
    public bool SaveSynonyms(string dataSetName, string userName, string listJson)
    {
        lock (_lock)
        {
            // The foreign key is enforced (PRAGMA foreign_keys = ON), so a missing dataset would
            // surface as a constraint violation. Answer false instead, matching how
            // UpdateFieldConfiguration reports a dataset that is not there.
            if (!DataSetExists(dataSetName, userName))
                return false;

            using var connection = CreateConnection();
            using var command = connection.CreateCommand();
            command.CommandText = @"
                INSERT INTO DatasetSynonyms (DataSetName, UserName, ListJson, UpdatedUtc)
                VALUES (@Name, @UserName, @ListJson, @UpdatedUtc)
                ON CONFLICT(DataSetName, UserName) DO UPDATE SET ListJson = @ListJson, UpdatedUtc = @UpdatedUtc";
            command.Parameters.AddWithValue("@Name", dataSetName);
            command.Parameters.AddWithValue("@UserName", userName);
            command.Parameters.AddWithValue("@ListJson", listJson);
            command.Parameters.AddWithValue("@UpdatedUtc", DateTime.UtcNow.ToString("o"));
            command.ExecuteNonQuery();
            return true;
        }
    }

    /// <inheritdoc/>
    public bool DeleteSynonyms(string dataSetName, string userName)
    {
        lock (_lock)
        {
            using var connection = CreateConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM DatasetSynonyms WHERE DataSetName = @Name AND UserName = @UserName";
            command.Parameters.AddWithValue("@Name", dataSetName);
            command.Parameters.AddWithValue("@UserName", userName);
            return command.ExecuteNonQuery() > 0;
        }
    }

    /// <inheritdoc/>
    public int ReadKeepAliveHrs(string dataSetName, string userName)
    {
        using var connection = CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT KeepAliveTimeHrs FROM DataSet WHERE Name = @Name AND UserName = @UserName";
        command.Parameters.AddWithValue("@Name", dataSetName);
        command.Parameters.AddWithValue("@UserName", userName);

        var result = command.ExecuteScalar();
        // Default to the sentinel for a missing dataset/value: never auto-dispose something we can't classify.
        return result == null || result is DBNull ? int.MaxValue : Convert.ToInt32(result);
    }

    /// <inheritdoc/>
    public bool UpdateKeepAliveHrs(string dataSetName, string userName, int keepAliveHrs)
    {
        using var connection = CreateConnection();
        using var transaction = connection.BeginTransaction();
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE DataSet SET KeepAliveTimeHrs = @KeepAlive WHERE Name = @Name AND UserName = @UserName";
            command.Parameters.AddWithValue("@KeepAlive", keepAliveHrs);
            command.Parameters.AddWithValue("@Name", dataSetName);
            command.Parameters.AddWithValue("@UserName", userName);

            int affectedRows = command.ExecuteNonQuery();
            transaction.Commit();
            return affectedRows > 0;
        }
        catch (Exception ex)
        {
            transaction.Rollback();
            throw new Exception("UpdateKeepAliveHrs failed, transaction rolled back.", ex);
        }
    }

    /// <inheritdoc/>
    public void UpdateOrInsertJsonRecord(string id, string jsonData, string dataSetName, string userName)
    {
        using var connection = CreateConnection();
        using var transaction = connection.BeginTransaction();
        try
        {
            // An update first, then an insert when it changed nothing: the same row as the upsert
            // it replaced, and the count knows whether a record was added (27 Nov 2026).
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE JsonData SET RawText = @RawText WHERE Id = @Id AND " + SqLiteSchema.InDataSet;
            command.Parameters.AddWithValue("@Id", StoredId(id));
            command.Parameters.AddWithValue("@Name", dataSetName);
            command.Parameters.AddWithValue("@UserName", userName);
            command.Parameters.AddWithValue("@RawText", jsonData);

            bool inserted = false;
            if (command.ExecuteNonQuery() == 0)
            {
                command.CommandText = "INSERT INTO JsonData (DataSetId, Id, RawText) VALUES ((SELECT Id FROM DataSet WHERE Name = @Name AND UserName = @UserName), @Id, @RawText)";
                command.ExecuteNonQuery();
                inserted = true;
            }
            Counts.Commit(transaction.Commit, c => c.Add(dataSetName, userName, inserted ? 1 : 0));
        }
        catch (Exception ex)
        {
            transaction.Rollback();
            throw new Exception("UpdateOrInsertJsonRecord failed, transaction rolled back.", ex);
        }
    }

    /// <inheritdoc/>
    public bool UserExists(string userName)
    {
        using var connection = CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM User WHERE UserName = @UserName";
        command.Parameters.AddWithValue("@UserName", userName);

        return Convert.ToInt32(command.ExecuteScalar()) > 0;
    }
    /// <summary>
    /// Creates the DataSetAccess table if it doesn't exist. Safe to call on existing databases.
    /// </summary>
    public void EnsureDataSetAccessTableExists()
    {
        using var connection = CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS DataSetAccess (
                DataSetName     VARCHAR(50) NOT NULL,
                OwnerUserName   VARCHAR(50) NOT NULL,
                GranteeUserName VARCHAR(50) NOT NULL,
                Role            VARCHAR(20) NOT NULL,
                PRIMARY KEY (DataSetName, OwnerUserName, GranteeUserName),
                FOREIGN KEY (DataSetName, OwnerUserName)
                    REFERENCES DataSet(Name, UserName) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS idx_GranteeUserName ON DataSetAccess(GranteeUserName);";
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Grants (or updates) access for a grantee on an owned dataset.
    /// </summary>
    public void GrantAccess(string dataSetName, string ownerUserName, string granteeUserName, string role)
    {
        using var connection = CreateConnection();
        using var transaction = connection.BeginTransaction();
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = @"
                INSERT INTO DataSetAccess (DataSetName, OwnerUserName, GranteeUserName, Role)
                VALUES (@DataSetName, @OwnerUserName, @GranteeUserName, @Role)
                ON CONFLICT(DataSetName, OwnerUserName, GranteeUserName)
                DO UPDATE SET Role = excluded.Role;";
            command.Parameters.AddWithValue("@DataSetName", dataSetName);
            command.Parameters.AddWithValue("@OwnerUserName", ownerUserName);
            command.Parameters.AddWithValue("@GranteeUserName", granteeUserName);
            command.Parameters.AddWithValue("@Role", role);
            command.ExecuteNonQuery();
            transaction.Commit();
        }
        catch (Exception ex)
        {
            transaction.Rollback();
            throw new Exception("GrantAccess failed, transaction rolled back.", ex);
        }
    }

    /// <summary>
    /// Revokes a grantee's access to an owned dataset.
    /// </summary>
    public void RevokeAccess(string dataSetName, string ownerUserName, string granteeUserName)
    {
        using var connection = CreateConnection();
        using var transaction = connection.BeginTransaction();
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = @"DELETE FROM DataSetAccess
                WHERE DataSetName = @DataSetName
                AND OwnerUserName = @OwnerUserName
                AND GranteeUserName = @GranteeUserName";
            command.Parameters.AddWithValue("@DataSetName", dataSetName);
            command.Parameters.AddWithValue("@OwnerUserName", ownerUserName);
            command.Parameters.AddWithValue("@GranteeUserName", granteeUserName);
            command.ExecuteNonQuery();
            transaction.Commit();
        }
        catch (Exception ex)
        {
            transaction.Rollback();
            throw new Exception("RevokeAccess failed, transaction rolled back.", ex);
        }
    }

    /// <summary>
    /// Returns all grants for a specific owned dataset.
    /// </summary>
    public List<(string GranteeUserName, string Role)> GetAccessGrants(string dataSetName, string ownerUserName)
    {
        var result = new List<(string, string)>();
        using var connection = CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = @"SELECT GranteeUserName, Role FROM DataSetAccess
            WHERE DataSetName = @DataSetName AND OwnerUserName = @OwnerUserName";
        command.Parameters.AddWithValue("@DataSetName", dataSetName);
        command.Parameters.AddWithValue("@OwnerUserName", ownerUserName);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result.Add((reader.GetString(0), reader.GetString(1)));
        return result;
    }

    /// <summary>
    /// Returns all datasets shared with a given grantee (datasets they don't own but have access to).
    /// </summary>
    public List<(string DataSetName, string OwnerUserName, string Role)> GetAccessibleDataSets(string granteeUserName)
    {
        var result = new List<(string, string, string)>();
        using var connection = CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = @"SELECT DataSetName, OwnerUserName, Role FROM DataSetAccess
            WHERE GranteeUserName = @GranteeUserName";
        command.Parameters.AddWithValue("@GranteeUserName", granteeUserName);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return result;
    }

    /// <summary>
    /// Returns "owner", "editor", "viewer", or null if no access.
    /// </summary>
    public string? GetEffectiveRole(string dataSetName, string ownerUserName, string requestingUserName)
    {
        if (requestingUserName == ownerUserName)
            return DataSetExists(dataSetName, ownerUserName) ? "owner" : null;
        using var connection = CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = @"SELECT Role FROM DataSetAccess
            WHERE DataSetName = @DataSetName
            AND OwnerUserName = @OwnerUserName
            AND GranteeUserName = @GranteeUserName";
        command.Parameters.AddWithValue("@DataSetName", dataSetName);
        command.Parameters.AddWithValue("@OwnerUserName", ownerUserName);
        command.Parameters.AddWithValue("@GranteeUserName", requestingUserName);
        return command.ExecuteScalar()?.ToString();
    }

    /// <summary>
    /// Atomically renames a dataset: every row keyed by (Name, UserName) — DataSetAccess,
    /// DatasetSynonyms, then DataSet itself — gets the new name, children before the parent. The
    /// records are keyed by the dataset's id and are not touched (1 Dec 2026; until then every
    /// record was rewritten, 11 s for a customer's dataset of 646 000 records). FK
    /// enforcement is off for the duration because SQLite does not cascade UPDATEs; the sibling
    /// of <see cref="TransferOwnership"/>, which rewrites the other half of the same key. Throws
    /// if the source does not exist or the target name is taken for this owner.
    /// </summary>
    public void RenameDataSet(string dataSetName, string owner, string newName)
    {
        using var connection = CreateConnection();
        using (var fkOff = connection.CreateCommand())
        {
            fkOff.CommandText = "PRAGMA foreign_keys = OFF;";
            fkOff.ExecuteNonQuery();
        }
        using var transaction = connection.BeginTransaction();
        try
        {
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM DataSet WHERE Name = @NewName AND UserName = @Owner";
                cmd.Parameters.AddWithValue("@NewName", newName);
                cmd.Parameters.AddWithValue("@Owner", owner);
                if (Convert.ToInt64(cmd.ExecuteScalar()) > 0)
                    throw new InvalidOperationException($"RenameDataSet: a dataset named '{newName}' already exists for owner '{owner}'");
            }
            foreach (var (table, column) in new[] { ("DataSetAccess", "DataSetName"), ("DatasetSynonyms", "DataSetName") })
            {
                using var cmd = connection.CreateCommand();
                var ownerColumn = table == "DataSetAccess" ? "OwnerUserName" : "UserName";
                cmd.CommandText = $"UPDATE {table} SET {column} = @NewName WHERE {column} = @OldName AND {ownerColumn} = @Owner";
                cmd.Parameters.AddWithValue("@NewName", newName);
                cmd.Parameters.AddWithValue("@OldName", dataSetName);
                cmd.Parameters.AddWithValue("@Owner", owner);
                cmd.ExecuteNonQuery();
            }
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "UPDATE DataSet SET Name = @NewName WHERE Name = @OldName AND UserName = @Owner";
                cmd.Parameters.AddWithValue("@NewName", newName);
                cmd.Parameters.AddWithValue("@OldName", dataSetName);
                cmd.Parameters.AddWithValue("@Owner", owner);
                if (cmd.ExecuteNonQuery() == 0)
                    throw new InvalidOperationException($"RenameDataSet: dataset '{dataSetName}' not found for owner '{owner}'");
            }
            Counts.Commit(transaction.Commit, c => c.Move(dataSetName, owner, newName, owner));
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
        finally
        {
            using var fkOn = connection.CreateCommand();
            fkOn.CommandText = "PRAGMA foreign_keys = ON;";
            fkOn.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Atomically transfers dataset ownership. Updates DataSet, DataSetAccess and DatasetSynonyms
    /// rows; the records are keyed by the dataset's id and are not touched (1 Dec 2026: until then
    /// every record was rewritten, 23 s for a customer's dataset of 646 000 records, holding the file's write
    /// lock throughout). Temporarily disables FK enforcement because SQLite does not cascade UPDATEs.
    /// </summary>
    public void TransferOwnership(string dataSetName, string currentOwner, string newOwner)
    {
        using var connection = CreateConnection();
        // FK enforcement must be off so we can update the parent (DataSet) row without
        // violating the children's (Name, UserName) references during the update sequence.
        using (var fkOff = connection.CreateCommand())
        {
            fkOff.CommandText = "PRAGMA foreign_keys = OFF;";
            fkOff.ExecuteNonQuery();
        }
        using var transaction = connection.BeginTransaction();
        try
        {
            // Ensure new owner exists in User table
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "INSERT OR IGNORE INTO User (UserName) VALUES (@UserName)";
                cmd.Parameters.AddWithValue("@UserName", newOwner);
                cmd.ExecuteNonQuery();
            }
            // Update DataSetAccess OwnerUserName
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = @"UPDATE DataSetAccess SET OwnerUserName = @NewOwner
                    WHERE DataSetName = @DataSetName AND OwnerUserName = @CurrentOwner";
                cmd.Parameters.AddWithValue("@NewOwner", newOwner);
                cmd.Parameters.AddWithValue("@DataSetName", dataSetName);
                cmd.Parameters.AddWithValue("@CurrentOwner", currentOwner);
                cmd.ExecuteNonQuery();
            }
            // Move the dataset's synonym list with it — it belongs to the dataset, so the new owner
            // gets a dataset that still searches the way it did. Child before parent.
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = @"UPDATE DatasetSynonyms SET UserName = @NewOwner
                    WHERE DataSetName = @DataSetName AND UserName = @CurrentOwner";
                cmd.Parameters.AddWithValue("@NewOwner", newOwner);
                cmd.Parameters.AddWithValue("@DataSetName", dataSetName);
                cmd.Parameters.AddWithValue("@CurrentOwner", currentOwner);
                cmd.ExecuteNonQuery();
            }
            // Remove any grant the new owner had as a grantee on this dataset
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = @"DELETE FROM DataSetAccess
                    WHERE DataSetName = @DataSetName
                    AND OwnerUserName = @NewOwner
                    AND GranteeUserName = @NewOwner";
                cmd.Parameters.AddWithValue("@DataSetName", dataSetName);
                cmd.Parameters.AddWithValue("@NewOwner", newOwner);
                cmd.ExecuteNonQuery();
            }
            // Update DataSet (parent) last
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = @"UPDATE DataSet SET UserName = @NewOwner
                    WHERE Name = @DataSetName AND UserName = @CurrentOwner";
                cmd.Parameters.AddWithValue("@NewOwner", newOwner);
                cmd.Parameters.AddWithValue("@DataSetName", dataSetName);
                cmd.Parameters.AddWithValue("@CurrentOwner", currentOwner);
                int rows = cmd.ExecuteNonQuery();
                if (rows == 0)
                    throw new InvalidOperationException(
                        $"TransferOwnership: dataset '{dataSetName}' not found for owner '{currentOwner}'");
            }
            Counts.Commit(transaction.Commit, c => c.Move(dataSetName, currentOwner, dataSetName, newOwner));
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
        finally
        {
            using var fkOn = connection.CreateCommand();
            fkOn.CommandText = "PRAGMA foreign_keys = ON;";
            fkOn.ExecuteNonQuery();
        }
    }

    #endregion Public Methods

    #region Private Fields
    private readonly System.Threading.Lock _lock = new();
    #endregion Private Fields
}