using Microsoft.Data.Sqlite;
using System.Collections.Generic;

namespace IndxServer.Storage
{
    /// <summary>
    /// Defines the contract for database operations managing users, datasets, and JSON records.
    /// </summary>
    public interface IDatabaseManager
    {
        // Properties

        #region Public Properties
        /// <summary>
        /// Gets the full path to the database file.
        /// </summary>
        string DatabaseFileFullPath { get; }
        #endregion Public Properties
        #region Public Methods
        // Methods
        /// <summary>
        /// This method is exposed in order to improve speed of InsertJsonRecord
        /// </summary>
        /// <returns></returns>
        SqliteConnection CreateConnection();
        /// <summary>
        /// Creates the database structure including User, DataSet, and JsonData tables with indexes.
        /// Existing tables will not be recreated. To start with an empty database, call <see cref="DropDatabase"/> first.
        /// </summary>
        /// <exception cref="System.Exception">Thrown when database creation fails.</exception>
        void CreateDatabase();

        /// <summary>
        /// Checks whether the database file exists on disk.
        /// </summary>
        /// <returns><c>true</c> if the database file exists; otherwise, <c>false</c>.</returns>
        bool DatabaseExists();

        /// <summary>
        /// Checks whether a specific dataset exists for a given user.
        /// </summary>
        /// <param name="name">The name of the dataset.</param>
        /// <param name="userName">The username of the dataset owner.</param>
        /// <returns><c>true</c> if the dataset exists; otherwise, <c>false</c>.</returns>
        bool DataSetExists(string name, string userName);
        /// <summary>
        /// Deletes all JSON records associated with a specific dataset.
        /// </summary>
        /// <param name="dataSetName">The name of the dataset.</param>
        /// <param name="userName">The username of the dataset owner.</param>
        /// <exception cref="System.Exception">Thrown when deletion fails.</exception>
        void DeleteAllJsonDataForDataSet(string dataSetName, string userName);

        /// <summary>
        /// Deletes all JSON records for a dataset using the caller's connection, without opening
        /// its own transaction. Lets a load operation clear and re-append within one atomic transaction.
        /// </summary>
        /// <param name="connection">An open connection whose transaction the caller manages.</param>
        /// <param name="dataSetName">The name of the dataset.</param>
        /// <param name="userName">The username of the dataset owner.</param>
        void DeleteAllJsonDataForDataSet(SqliteConnection connection, string dataSetName, string userName);

        /// <summary>
        /// Deletes a dataset and all its associated JSON records (via CASCADE).
        /// </summary>
        /// <param name="name">The name of the dataset to delete.</param>
        /// <param name="userName">The username of the dataset owner.</param>
        /// <exception cref="System.Exception">Thrown when deletion fails.</exception>
        void DeleteDataSet(string name, string userName);

        /// <summary>
        /// Deletes a specific JSON record by its ID.
        /// </summary>
        /// <param name="id">The unique identifier of the JSON record.</param>
        /// <param name="dataSetName">The name of the dataset.</param>
        /// <param name="userName">The username of the dataset owner.</param>
        /// <returns><c>true</c> if a record was deleted; otherwise, <c>false</c>.</returns>
        /// <exception cref="System.Exception">Thrown when deletion fails.</exception>
        bool DeleteJsonRecord(string id, string dataSetName, string userName);

        /// <summary>
        /// Deletes a user and all their datasets and JSON records (via CASCADE).
        /// </summary>
        /// <param name="userName">The username to delete.</param>
        /// <exception cref="System.Exception">Thrown when deletion fails.</exception>
        void DeleteUser(string userName);
        /// <summary>
        /// Drops the database by creating a backup and deleting the database file.
        /// </summary>
        /// <exception cref="System.Exception">Thrown when the operation fails.</exception>
        void DropDatabase();

        /// <summary>
        /// Retrieves JSON records for a dataset one at a time using an iterator pattern.
        /// This method is memory-efficient for large datasets as it yields records lazily.
        /// </summary>
        /// <param name="dataSetName">The name of the dataset.</param>
        /// <param name="userName">The user ID (username) of the dataset owner.</param>
        /// <returns>An enumerable sequence of JSON record strings.</returns>
        IEnumerable<string> GetJsonRecords(string dataSetName, string userName);

        /// <summary>
        /// Retrieves all dataset names belonging to a specific user.
        /// </summary>
        /// <param name="userName">The username to query.</param>
        /// <returns>A list of dataset names.</returns>
        List<string> GetUserDataSets(string userName);

        /// <summary>
        /// Retrieves all datasets across all users, ordered by username then dataset name.
        /// </summary>
        /// <returns>A list of (DataSetName, UserName) tuples.</returns>
        List<(string DataSetName, string UserName)> GetAllDataSets();

        /// <summary>
        /// Retrieves all usernames from the database, sorted alphabetically.
        /// </summary>
        /// <returns>A list of usernames.</returns>
        List<string> GetUsers();

        /// <summary>
        /// Inserts or replaces a dataset. Automatically creates the user if they don't exist.
        /// </summary>
        /// <param name="name">The name of the dataset.</param>
        /// <param name="userName">The username of the dataset owner.</param>
        /// <param name="indxConfig">The index configuration value.</param>
        /// <param name="documentFieldsSerialized">The field configuration as a string.</param>
        /// <exception cref="System.Exception">Thrown when insertion fails.</exception>
        void InsertDataSet(string name, string userName, int indxConfig, string documentFieldsSerialized);

        /// <summary>
        /// Inserts a new JSON record into the database. The dataset must exist.
        /// </summary>
        /// <param name="connection"></param>
        /// <param name="id">The unique identifier for the JSON record.</param>
        /// <param name="dataSetName">The name of the dataset.</param>
        /// <param name="userName">The username of the dataset owner.</param>
        /// <param name="rawText">The JSON data as a string.</param>
        /// <returns><c>true</c> if insertion succeeded; <c>false</c> if the dataset doesn't exist.</returns>
        /// <exception cref="System.Exception">Thrown when insertion fails.</exception>
        bool InsertJsonRecord(SqliteConnection connection, string id, string dataSetName, string userName, string rawText);

        /// <summary>
        /// Inserts a new user into the database.
        /// </summary>
        /// <param name="userName">The username to insert.</param>
        /// <exception cref="System.Exception">Thrown when insertion fails (e.g., user already exists).</exception>
        void InsertUser(string userName);

        /// <summary>
        /// Counts the number of JSON records in a specific dataset.
        /// </summary>
        /// <param name="dataSetName">The name of the dataset.</param>
        /// <param name="userName">The username of the dataset owner.</param>
        /// <returns>The number of JSON records.</returns>
        int NumberOfJsonRecordsInDataSet(string dataSetName, string userName);

        /// <summary>
        /// Reads the index configuration for a dataset.
        /// </summary>
        /// <param name="dataSetName">The name of the dataset.</param>
        /// <param name="userName">The user email (username) of the dataset owner.</param>
        /// <returns>The index configuration value, or null if not found.</returns>
        int? ReadDataSetConfiguration(string dataSetName, string userName);

        /// <summary>
        /// Reads the field configuration for a dataset.
        /// </summary>
        /// <param name="dataSetName">The name of the dataset.</param>
        /// <param name="userName">The username of the dataset owner.</param>
        /// <returns>The field configuration string, or null if not found.</returns>
        string? ReadDocumentFields(string dataSetName, string userName);

        /// <summary>
        /// Updates the field configuration for an existing dataset.
        /// </summary>
        /// <param name="dataSetName">The name of the dataset.</param>
        /// <param name="userName">The username of the dataset owner.</param>
        /// <param name="newFieldConfig">The new field configuration string.</param>
        /// <returns><c>true</c> if the update succeeded; <c>false</c> if no dataset was found.</returns>
        /// <exception cref="System.Exception">Thrown when update fails.</exception>
        bool UpdateFieldConfiguration(string dataSetName, string userName, string newFieldConfig);

        /// <summary>
        /// Idempotently adds the <c>KeepAliveTimeHrs</c> column to the <c>DataSet</c> table on a
        /// pre-existing database that predates the column. New databases already have it from the
        /// schema. Existing rows backfill to <see cref="int.MaxValue"/> (warm-at-startup, never
        /// disposed). Safe to call on every startup.
        /// </summary>
        void EnsureKeepAliveColumn();

        /// <summary>
        /// Creates the DatasetSynonyms table when it is missing. Safe to call on existing
        /// databases; call once at startup.
        /// </summary>
        void EnsureSynonymSchema();

        /// <summary>
        /// Reads the dataset's synonym list as the JSON produced by
        /// <c>SynonymList.GetSerialized()</c>, or null when the dataset has none.
        /// </summary>
        string? ReadSynonyms(string dataSetName, string userName);

        /// <summary>
        /// Stores the dataset's synonym list, replacing any list it already had.
        /// Returns false when the dataset does not exist.
        /// </summary>
        bool SaveSynonyms(string dataSetName, string userName, string listJson);

        /// <summary>
        /// Removes the dataset's synonym list. Returns false when it had none.
        /// Deleting the dataset itself removes the list too, via the foreign key.
        /// </summary>
        bool DeleteSynonyms(string dataSetName, string userName);

        /// <summary>
        /// Reads a dataset's keep-alive setting (hours): <see cref="int.MaxValue"/> = autoload and
        /// never dispose, <c>0</c> = no autoload (client-managed), any other value = idle-eviction
        /// countdown in hours. Returns <see cref="int.MaxValue"/> if the dataset/value is missing.
        /// </summary>
        int ReadKeepAliveHrs(string dataSetName, string userName);

        /// <summary>
        /// Sets a dataset's keep-alive setting (hours). See <see cref="ReadKeepAliveHrs"/>.
        /// </summary>
        /// <returns><c>true</c> if a row was updated; <c>false</c> if no dataset was found.</returns>
        bool UpdateKeepAliveHrs(string dataSetName, string userName, int keepAliveHrs);

        /// <summary>
        /// Inserts a new JSON record or updates it if it already exists (upsert operation).
        /// </summary>
        /// <param name="id">The unique identifier for the JSON record.</param>
        /// <param name="jsonData">The JSON data as a string.</param>
        /// <param name="dataSetName">The name of the dataset.</param>
        /// <param name="userName">The username of the dataset owner.</param>
        /// <exception cref="System.Exception">Thrown when the operation fails.</exception>
        void UpdateOrInsertJsonRecord(string id, string jsonData, string dataSetName, string userName);

        /// <summary>
        /// Checks whether a user exists in the database.
        /// </summary>
        /// <param name="userName">The username to check.</param>
        /// <returns><c>true</c> if the user exists; otherwise, <c>false</c>.</returns>
        bool UserExists(string userName);
        #endregion Public Methods
    }
}