using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace IndxServer.Storage
{
    /// <summary>
    /// Provides persistence functionality for Indx.SearchEngine using SQLite.
    /// This class manages datasets, JSON records, and document field configurations with automatic database synchronization.
    /// </summary>
    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    public class Persistence : IPersistence, IBackupSource
    {
        #region Nested Types

        /// <summary>
        /// Handle for managing database connections during batch operations.
        /// Dispose of this handle when done to properly close the connection and commit/rollback transactions.
        /// </summary>
        public sealed class DatabaseHandle : IDisposable
        {
            internal SqliteConnection Connection { get; }
            internal SqliteTransaction? Transaction { get; private set; }
            /// <summary>Whether the load cleared the dataset first, and how many records it added:
            /// applied to the dataset's count when it commits (EndLoad, 27 Nov 2026).</summary>
            internal bool Cleared { get; set; }
            internal int Added { get; set; }
            private bool _committed;
            private bool _disposed;

            internal DatabaseHandle(SqliteConnection connection)
            {
                Connection = connection ?? throw new ArgumentNullException(nameof(connection));
            }

            internal void BeginTransaction()
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(DatabaseHandle));
                if (Transaction != null)
                    throw new InvalidOperationException("Transaction already started");

                Transaction = Connection.BeginTransaction();
            }

            internal void Commit()
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(DatabaseHandle));
                if (Transaction == null)
                    throw new InvalidOperationException("No transaction to commit");

                Transaction.Commit();
                _committed = true;
            }
            /// <summary>
            /// Acc Dispose pattern
            /// </summary>
            public void Dispose()
            {
                if (_disposed)
                    return;

                // Auto-rollback if transaction exists but wasn't committed
                if (Transaction != null && !_committed)
                {
                    try
                    {
                        Transaction.Rollback();
                    }
                    catch
                    {
                        // Ignore rollback errors during dispose
                    }
                }

                Transaction?.Dispose();
                Connection?.Dispose();
                _disposed = true;
            }
        }

        #endregion Nested Types

        #region Public Constructors

        /// <summary>
        /// Initializes a new instance of the <see cref="Persistence"/> class.
        /// </summary>
        /// <param name="fileAndPathName">The path and file name where the database will be stored. Created if it doesn't exist.</param>
        /// <param name="dataSetName">The name of the dataset (mandatory).</param>
        /// <param name="userName">The username associated with this dataset (optional, defaults to single space).</param>
        public Persistence(string fileAndPathName, string dataSetName, string userName = " ")
        {
            string directory = Path.GetDirectoryName(fileAndPathName);
            if (!Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }
            DataSetName = dataSetName;
            UserName = userName;
            PathAndFileName = fileAndPathName;
            _sqLiteManager = new SqLiteManager(fileAndPathName, true);
        }

        #endregion Public Constructors

        #region Public Properties

        /// <inheritdoc/>
        public string DataSetName { get; }

        /// <inheritdoc/>
        public string PathAndFileName { get; }

        /// <summary>The database file's name without its extension: a backup copy's name. The copy
        /// is of the whole database file, every dataset in it (<see cref="IBackupSource"/>).</summary>
        public string Name => Path.GetFileNameWithoutExtension(PathAndFileName);

        /// <summary>A verified copy of the database file this persistence writes to, every dataset
        /// in it; null before it exists (<see cref="SqLiteBackup.Take"/>).</summary>
        public BackupResult? TryBackup(string folder) => SqLiteBackup.Take(PathAndFileName, folder, Name);

        /// <inheritdoc/>
        public string UserName { get; }

        #endregion Public Properties

        #region Public Methods

        /// <inheritdoc/>
        public static void CreateFolders(string folderName)
        {
            if (string.IsNullOrEmpty(folderName)) return;
            // Preserve the root (e.g. "/" on Unix, "C:\" on Windows) so that
            // splitting an absolute path doesn't produce an empty leading component
            // that causes Directory.CreateDirectory("") to throw.
            var root = Path.GetPathRoot(folderName) ?? string.Empty;
            var levels = folderName[root.Length..]
                .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            var concatenatedLevels = root;

            foreach (var level in levels)
            {
                concatenatedLevels = Path.Combine(concatenatedLevels, level);
                if (!Directory.Exists(concatenatedLevels))
                    Directory.CreateDirectory(concatenatedLevels);
            }
        }

        /// <inheritdoc/>
        public DatabaseHandle BeginLoad()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(Persistence));

            var connection = _sqLiteManager.CreateConnection();
            var handle = new DatabaseHandle(connection);
            handle.BeginTransaction();
            return handle;
        }

        /// <inheritdoc/>
        public void EndLoad(DatabaseHandle handle)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(Persistence));
            if (handle == null)
                throw new ArgumentNullException(nameof(handle));

            _sqLiteManager.Counts.Commit(handle.Commit, c =>
            {
                if (handle.Cleared) c.Set(DataSetName, UserName, handle.Added);
                else c.Add(DataSetName, UserName, handle.Added);
            });
        }

        /// <inheritdoc/>
        public void AppendRecordsToJsonDataDb(DatabaseHandle handle, string appendText, string key)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(Persistence));
            if (handle == null)
                throw new ArgumentNullException(nameof(handle));

            _sqLiteManager.InsertJsonRecordInLoad(handle.Connection, key, DataSetName, UserName, appendText);
            handle.Added++;
        }

        /// <inheritdoc/>
        public void AppendRecordsToJsonDataDb(string appendText, string key)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(Persistence));

            using var handle = BeginLoad();
            try
            {
                AppendRecordsToJsonDataDb(handle, appendText, key);
                EndLoad(handle);
            }
            catch
            {
                // Transaction will auto-rollback on dispose
                throw;
            }
        }

        /// <inheritdoc/>
        public void CreateOrOpenDataSet(int configuration)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(Persistence));
            if (!_sqLiteManager.DatabaseExists())
                _sqLiteManager.CreateDatabase();
            if (!_sqLiteManager.DataSetExists(DataSetName, UserName))
                _sqLiteManager.InsertDataSet(DataSetName, UserName, configuration, string.Empty);
        }

        /// <inheritdoc/>
        public void DeleteDataSet()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(Persistence));

            _sqLiteManager.DeleteDataSet(DataSetName, UserName);
        }

        /// <inheritdoc/>
        public bool DeleteJsonRecord(string id)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(Persistence));

            return _sqLiteManager.DeleteJsonRecord(id, DataSetName, UserName);
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <inheritdoc/>
        public bool DataSetExists()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(Persistence));
            if (!_sqLiteManager.DatabaseExists())
                return false;

            return _sqLiteManager.DataSetExists(DataSetName, UserName);
        }

        /// <inheritdoc/>
        public IEnumerable<string> GetJsonRecords()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(Persistence));

            return _sqLiteManager.GetJsonRecords(DataSetName, UserName);
        }

        /// <inheritdoc/>
        public string[] GetUserDataSets(string userName)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(Persistence));

            return [.. _sqLiteManager.GetUserDataSets(userName)];
        }

        /// <inheritdoc/>
        public bool NotifyStartOfLoadFromExternalSource()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(Persistence));

            if (!DataSetExists())
                return false;

            _sqLiteManager.DeleteAllJsonDataForDataSet(DataSetName, UserName);
            return true;
        }

        /// <inheritdoc/>
        public bool NotifyStartOfLoadFromExternalSource(DatabaseHandle handle)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(Persistence));
            if (handle == null)
                throw new ArgumentNullException(nameof(handle));

            if (!DataSetExists())
                return false;

            // Clear runs on the load handle's connection/transaction so it commits (or rolls
            // back) together with the appends — a failed load no longer empties the dataset.
            _sqLiteManager.DeleteAllJsonDataInLoad(handle.Connection, DataSetName, UserName);
            handle.Cleared = true;
            handle.Added = 0;
            return true;
        }

        /// <inheritdoc/>
        public int NumberOfJsonRecords()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(Persistence));
            return _sqLiteManager.NumberOfJsonRecordsInDataSet(DataSetName, UserName);
        }

        /// <inheritdoc/>
        public int? ReadDataSetConfiguration()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(Persistence));

            return _sqLiteManager.ReadDataSetConfiguration(DataSetName, UserName);
        }

        /// <inheritdoc/>
        public string? ReadDocumentFields()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(Persistence));

            if (!DataSetExists())
                return null;

            return _sqLiteManager.ReadDocumentFields(DataSetName, UserName);
        }

        /// <inheritdoc/>
        public void SaveDocumentFields(string serializedDocumentFields)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(Persistence));

            _sqLiteManager.UpdateFieldConfiguration(DataSetName, UserName, serializedDocumentFields);
        }

        /// <inheritdoc/>
        public void SaveDocumentFields(DatabaseHandle handle, string serializedDocumentFields)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(Persistence));
            ArgumentNullException.ThrowIfNull(handle);
            _sqLiteManager.UpdateFieldConfigurationInLoad(handle.Connection, DataSetName, UserName, serializedDocumentFields);
        }

        /// <inheritdoc/>
        public void DeleteJsonRecord(DatabaseHandle handle, string id)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(Persistence));
            ArgumentNullException.ThrowIfNull(handle);
            handle.Added -= _sqLiteManager.DeleteJsonRecordInLoad(handle.Connection, id, DataSetName, UserName);
        }

        /// <inheritdoc/>
        public string? ReadSynonyms()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(Persistence));

            if (!DataSetExists())
                return null;

            return _sqLiteManager.ReadSynonyms(DataSetName, UserName);
        }

        /// <inheritdoc/>
        public bool SaveSynonyms(string listJson)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(Persistence));

            return _sqLiteManager.SaveSynonyms(DataSetName, UserName, listJson);
        }

        /// <inheritdoc/>
        public bool DeleteSynonyms()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(Persistence));

            return _sqLiteManager.DeleteSynonyms(DataSetName, UserName);
        }

        /// <inheritdoc/>
        public int ReadKeepAliveHrs()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(Persistence));

            return _sqLiteManager.ReadKeepAliveHrs(DataSetName, UserName);
        }

        /// <inheritdoc/>
        public bool UpdateKeepAliveHrs(int keepAliveHrs)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(Persistence));

            return _sqLiteManager.UpdateKeepAliveHrs(DataSetName, UserName, keepAliveHrs);
        }

        #endregion Public Methods

        #region Internal Methods

        /// <summary>
        /// Updates an existing JSON record or inserts it if it doesn't exist (upsert operation).
        /// </summary>
        /// <param name="id">The unique identifier for the JSON record.</param>
        /// <param name="jsonData">The JSON data string.</param>
        internal void UpdateOrInsertJsonRecord(string id, string jsonData)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(Persistence));

            _sqLiteManager.UpdateOrInsertJsonRecord(id, jsonData, DataSetName, UserName);
        }

        #endregion Internal Methods

        #region Protected Methods

        /// <summary>
        /// Releases the unmanaged resources used by the <see cref="Persistence"/> and optionally releases the managed resources.
        /// </summary>
        /// <param name="disposing"><c>true</c> to release both managed and unmanaged resources; <c>false</c> to release only unmanaged resources.</param>
        protected virtual void Dispose(bool disposing)
        {
            if (_disposed) return;

            if (disposing)
            {
                // Dispose SqLiteManager if it implements IDisposable
                (_sqLiteManager as IDisposable)?.Dispose();
            }

            _disposed = true;
        }

        #endregion Protected Methods

        #region Private Fields

#pragma warning disable CA1859 // Use concrete types when possible for improved performance
        // rule cannot be applied here, since the purpose of this interface is to allow
        // clients to customize the db or replace the dbms.
        private readonly SqLiteManager _sqLiteManager;
#pragma warning restore CA1859 // Use concrete types when possible for improved performance
        private bool _disposed;

        #endregion Private Fields

        #region Private Destructors

        /// <summary>Releases the connection when Dispose was not called.</summary>
        ~Persistence()
        {
            Dispose(false);
        }

        #endregion Private Destructors
    }
}