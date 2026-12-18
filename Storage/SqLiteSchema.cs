using Microsoft.Data.Sqlite;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;

namespace IndxServer.Storage;

/// <summary>
/// The tables that hold a dataset and its records, and the migration from the shape before them
/// (1 Dec 2026).
///
/// <para>A dataset has an id (<c>DataSet.Id</c>, <c>AUTOINCREMENT</c>, never reused) and its records
/// are keyed by it (<c>JsonData (DataSetId, Id)</c>). Until then a record carried its dataset's name
/// and owner, so moving a dataset to another team or renaming it rewrote every record and every
/// index entry in one transaction: 23 s for a customer's dataset of 646 000 records, during which another
/// writer to the file waited 22.6 s, and a writer waiting past the command timeout (30 s) fails.
/// Both are now one row. An id that is never reused is also what lets a delete leave its records
/// behind for a while (<see cref="SqLiteManager.DeleteDataSet(string, string, Action{long})"/>):
/// a new dataset of the same name gets a new id and cannot take them over.</para>
///
/// <para><c>DataSetAccess</c> and <c>DatasetSynonyms</c> still refer to a dataset by name and owner,
/// which <c>UNIQUE (Name, UserName)</c> allows; they hold a row or two per dataset.</para>
/// </summary>
internal static class SqLiteSchema
{
    internal const string DataSetTable = @"
        CREATE TABLE IF NOT EXISTS DataSet (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            Name VARCHAR(50) NOT NULL,
            UserName VARCHAR(50) NOT NULL,
            IndxConfiguration INTEGER,
            FieldConfiguration TEXT,
            KeepAliveTimeHrs INTEGER NOT NULL DEFAULT 2147483647,
            UNIQUE (Name, UserName),
            FOREIGN KEY(UserName) REFERENCES User(UserName) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS idx_UserName ON DataSet(UserName);";

    internal const string JsonDataTable = @"
        CREATE TABLE IF NOT EXISTS JsonData (
            DataSetId INTEGER NOT NULL,
            Id INTEGER,
            RawText TEXT,
            PRIMARY KEY (DataSetId, Id),
            FOREIGN KEY(DataSetId) REFERENCES DataSet(Id) ON DELETE CASCADE
        );";

    /// <summary>A delete whose dataset is gone and whose records are not yet all deleted.</summary>
    internal const string PendingDeletesTable = @"
        CREATE TABLE IF NOT EXISTS PendingDataSetDeletes (
            DataSetId INTEGER PRIMARY KEY,
            Name      VARCHAR(50) NOT NULL,
            UserName  VARCHAR(50) NOT NULL,
            Started   INTEGER     NOT NULL
        );";

    /// <summary>The records of one dataset, by name and owner (@Name, @UserName), in a WHERE: the
    /// subquery is not correlated, so SQLite reads the id once and the primary key serves the rest.</summary>
    internal const string InDataSet = "DataSetId = (SELECT Id FROM DataSet WHERE Name = @Name AND UserName = @UserName)";

    private static readonly ConcurrentDictionary<string, object> Checked = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Migrates the file to the current shape the first time this process opens it, and never asks
    /// again. Every connection the manager makes passes here, so no caller can reach the tables in
    /// the old shape. Returns true when it migrated.
    /// </summary>
    internal static bool EnsureCurrent(string databaseFileFullPath, SqliteConnection connection)
    {
        string key = Path.GetFullPath(databaseFileFullPath);
        if (Checked.TryGetValue(key, out var done) && done is bool)
            return false;
        var gate = Checked.GetOrAdd(key, _ => new object());
        if (gate is bool)
            return false;
        lock (gate)
        {
            if (Checked.TryGetValue(key, out done) && done is bool)
                return false;
            bool migrated = IsBeforeDataSetIds(connection) && Migrate(connection);
            Checked[key] = true;
            return migrated;
        }
    }

    /// <summary>A file made anew under a path this process has checked (a test deleting its file) is
    /// made in the current shape, so it is not checked again; a file replaced by an older one is.</summary>
    internal static void Forget(string databaseFileFullPath) => Checked.TryRemove(Path.GetFullPath(databaseFileFullPath), out _);

    /// <summary>A DataSet table without an Id column: the shape before 1 Dec 2026.</summary>
    private static bool IsBeforeDataSetIds(SqliteConnection connection)
    {
        var columns = Columns(connection, "DataSet");
        return columns.Count > 0 && !columns.Contains("Id");
    }

    private static HashSet<string> Columns(SqliteConnection connection, string table)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var info = connection.CreateCommand();
        info.CommandText = $"PRAGMA table_info({table})";
        using var reader = info.ExecuteReader();
        while (reader.Read())
            columns.Add(reader.GetString(1));
        return columns;
    }

    /// <summary>
    /// DataSet and JsonData rebuilt in one transaction: each dataset given an id, each record copied
    /// with its dataset's id in place of the name and owner. A record whose dataset is gone (a
    /// delete stopped part way) is not copied. A failure leaves the file as it was. Then a VACUUM
    /// gives back the old tables' pages. Measured on a customer's dataset of 646 000 records: 28.8 s in all,
    /// the file 1313 MB before and 1196 MB after (two indexes fewer), so about 4 minutes per 5
    /// million records.
    /// </summary>
    private static bool Migrate(SqliteConnection connection)
    {
        var dataSetColumns = Columns(connection, "DataSet");
        bool hasJsonData = Columns(connection, "JsonData").Count > 0;
        string keepAlive = dataSetColumns.Contains("KeepAliveTimeHrs") ? "KeepAliveTimeHrs" : "2147483647";

        Exec(connection, "PRAGMA foreign_keys = OFF;");
        try
        {
            using var transaction = connection.BeginTransaction();
            Exec(connection, DataSetTable.Replace("EXISTS DataSet (", "EXISTS DataSet_new (")
                                         .Replace("CREATE INDEX IF NOT EXISTS idx_UserName ON DataSet(UserName);", ""));
            Exec(connection, $@"INSERT INTO DataSet_new (Name, UserName, IndxConfiguration, FieldConfiguration, KeepAliveTimeHrs)
                SELECT Name, UserName, IndxConfiguration, FieldConfiguration, {keepAlive} FROM DataSet ORDER BY UserName, Name");
            if (hasJsonData)
            {
                Exec(connection, JsonDataTable.Replace("EXISTS JsonData (", "EXISTS JsonData_new ("));
                Exec(connection, @"INSERT INTO JsonData_new (DataSetId, Id, RawText)
                    SELECT d.Id, j.Id, j.RawText FROM JsonData j
                    JOIN DataSet_new d ON d.Name = j.Name AND d.UserName = j.UserName");
                Exec(connection, "DROP TABLE JsonData");
            }
            Exec(connection, "DROP TABLE DataSet");
            Exec(connection, "ALTER TABLE DataSet_new RENAME TO DataSet");
            Exec(connection, hasJsonData ? "ALTER TABLE JsonData_new RENAME TO JsonData" : JsonDataTable);
            Exec(connection, "CREATE INDEX IF NOT EXISTS idx_UserName ON DataSet(UserName)");
            // Pending deletes kept by name, from before ids: their records were not copied.
            Exec(connection, "DROP TABLE IF EXISTS PendingDataSetDeletes");
            Exec(connection, PendingDeletesTable);
            transaction.Commit();
        }
        finally
        {
            Exec(connection, "PRAGMA foreign_keys = ON;");
        }
        // The old tables' pages are free but still in the file, which would otherwise keep the
        // size of both shapes until new records fill it. Needs room for a copy of the file while
        // it runs; a failure here leaves a migrated file that is only larger.
        Exec(connection, "VACUUM");
        return true;
    }

    private static void Exec(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandTimeout = 0;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
