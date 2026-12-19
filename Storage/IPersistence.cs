using System;
using System.Collections.Generic;
using static IndxServer.Storage.Persistence;

namespace IndxServer.Storage
{
    /// <summary>
    /// Defines the contract for persistence operations managing datasets, JSON records, and document field configurations.
    /// </summary>
    public interface IPersistence : IDisposable
    {
        // Properties

        #region Public Properties
        /// <summary>
        /// Gets the name of the dataset.
        /// </summary>
        string DataSetName { get; }

        /// <summary>
        /// Gets the folder path where the database is stored.
        /// </summary>
        string PathAndFileName { get; }

        /// <summary>
        /// Gets the username associated with this persistence instance.
        /// </summary>
        string UserName { get; }
        #endregion Public Properties

        // Methods

        #region Public Methods
        /// <summary>
        /// Creates all folders in the specified path hierarchy.
        /// </summary>
        /// <param name="folderName">The folder path to create.</param>
        static abstract void CreateFolders(string folderName);

        /// <summary>
        /// Appends a JSON record to the database using an existing database handle.
        /// This method is optimized for batch operations when used with <see cref="BeginLoad"/>.
        /// </summary>
        /// <param name="handle">The database handle from BeginLoad.</param>
        /// <param name="appendText">The JSON text to append.</param>
        /// <param name="key">The record's key, as text (20 Nov 2026; a long until then).</param>
        /// <exception cref="ArgumentNullException">Thrown if handle is null.</exception>
        /// <exception cref="ObjectDisposedException">Thrown if Persistence has been disposed.</exception>
        void AppendRecordsToJsonDataDb(DatabaseHandle handle, string appendText, string key);
        /// <summary>
        /// Appends a single JSON record to the database.
        /// This method creates its own connection and transaction. For bulk operations, use <see cref="BeginLoad"/> instead.
        /// </summary>
        /// <param name="appendText">The JSON text to append.</param>
        /// <param name="key">The record's key, as text (20 Nov 2026; a long until then).</param>
        /// <exception cref="ObjectDisposedException">Thrown if Persistence has been disposed.</exception>
        void AppendRecordsToJsonDataDb(string appendText, string key);

        /// <summary>
        /// Calls to begin a load operation, returning a handle for the operation.
        /// Pass the handle to EndLoad when the load is complete.
        /// Use the handle for transaction management during the load process.
        /// Pass the handle to InsertJsonRecord for each record inserted during the load.
        /// </summary>
        /// <returns></returns>
        DatabaseHandle BeginLoad();

        /// <summary>
        /// Creates a new dataset or opens an existing one with the specified configuration.
        /// </summary>
        /// <param name="configuration">The index configuration value.</param>
        void CreateOrOpenDataSet(int configuration);
        /// <summary>
        /// Checks whether the current dataset exists in the database.
        /// </summary>
        /// <returns><c>true</c> if the dataset exists; otherwise, false.</returns>
        bool DataSetExists();
        /// <summary>
        /// Deletes the current dataset and all its associated JSON records.
        /// </summary>
        void DeleteDataSet();
        /// <summary>
        /// Deletes a specific JSON record by its ID.
        /// </summary>
        /// <param name="id">The unique identifier of the record to delete.</param>
        /// <returns><c>true</c> if the record was deleted; otherwise, false.</returns>
        bool DeleteJsonRecord(string id);
        /// <summary>
        /// Terminates the load transaction
        /// </summary>
        /// <param name="handle"></param>
        void EndLoad(DatabaseHandle handle);
        // Dispose() removed - handled by IDisposable
        /// <summary>
        /// Retrieves all JSON records for the current dataset using an iterator pattern.
        /// This method is memory-efficient for large datasets as it yields records lazily.
        /// </summary>
        /// <returns>An enumerable sequence of JSON record strings.</returns>
        IEnumerable<string> GetJsonRecords();

        /// <summary>
        /// Retrieves all dataset names for a specific user.
        /// </summary>
        /// <param name="userName">The username to query.</param>
        /// <returns>An array of dataset names.</returns>
        string[] GetUserDataSets(string userName);

        /// <summary>
        /// Notifies that a load operation from an external source (file or stream) is starting.
        /// This clears all existing JSON data for the dataset to prepare for the new data.
        /// </summary>
        /// <returns><c>true</c> if the dataset exists and was cleared; <c>false</c> if the dataset doesn't exist.</returns>
        bool NotifyStartOfLoadFromExternalSource();

        /// <summary>
        /// Notifies that a load from an external source is starting, clearing existing JSON data
        /// on the supplied load handle's transaction so the clear and the appends are one atomic unit.
        /// A failed or interrupted load rolls the clear back, leaving the previous data intact.
        /// </summary>
        /// <param name="handle">The database handle returned by <see cref="BeginLoad"/>.</param>
        /// <returns><c>true</c> if the dataset exists and was cleared; <c>false</c> if it doesn't exist.</returns>
        bool NotifyStartOfLoadFromExternalSource(DatabaseHandle handle);

        /// <summary>
        /// Gets the count of JSON records in the current dataset.
        /// </summary>
        /// <returns>The number of JSON records.</returns>
        int NumberOfJsonRecords();

        /// <summary>
        /// Reads the index configuration for the current dataset.
        /// </summary>
        /// <returns>The index configuration value, or null if not found.</returns>
        int? ReadDataSetConfiguration();

        /// <summary>
        /// Reads the serialized document fields configuration from the database.
        /// </summary>
        /// <returns>The serialized document fields string, or <c>null</c> if the dataset doesn't exist.</returns>
        string? ReadDocumentFields();

        /// <summary>
        /// Saves the serialized document fields configuration to the database.
        /// </summary>
        /// <param name="serializedDocumentFields">The serialized document fields string to save.</param>
        void SaveDocumentFields(string serializedDocumentFields);

        /// <summary>
        /// Saves the field configuration inside a load's transaction, so it is committed with the
        /// records written there or not at all.
        /// </summary>
        /// <param name="handle">The database handle returned by <see cref="BeginLoad"/>.</param>
        /// <param name="serializedDocumentFields">The serialized document fields string to save.</param>
        void SaveDocumentFields(DatabaseHandle handle, string serializedDocumentFields);

        /// <summary>
        /// Removes the record with the key inside a load's transaction; the dataset's count
        /// follows when <see cref="EndLoad"/> commits it.
        /// </summary>
        /// <param name="handle">The database handle returned by <see cref="BeginLoad"/>.</param>
        /// <param name="id">The record's key.</param>
        void DeleteJsonRecord(DatabaseHandle handle, string id);

        /// <summary>
        /// Reads this dataset's synonym list, as the JSON produced by
        /// <c>SynonymList.GetSerialized()</c>. Returns null when the dataset has none.
        /// The list belongs to the dataset, exactly as the field configuration does.
        /// </summary>
        string? ReadSynonyms();

        /// <summary>
        /// Stores this dataset's synonym list, replacing any list it already had.
        /// <paramref name="listJson"/> is the JSON from <c>SynonymList.GetSerialized()</c>.
        /// Returns false when the dataset does not exist.
        /// </summary>
        bool SaveSynonyms(string listJson);

        /// <summary>
        /// Removes this dataset's synonym list. Returns false when it had none.
        /// Deleting the dataset removes the list too, so this is only for clearing it on a
        /// dataset that stays.
        /// </summary>
        bool DeleteSynonyms();

        /// <summary>
        /// Reads the current dataset's keep-alive setting (hours): <see cref="int.MaxValue"/> =
        /// autoload and never dispose, <c>0</c> = no autoload (client-managed), other = idle-eviction
        /// countdown in hours.
        /// </summary>
        int ReadKeepAliveHrs();

        /// <summary>
        /// Sets the current dataset's keep-alive setting (hours). See <see cref="ReadKeepAliveHrs"/>.
        /// </summary>
        /// <returns><c>true</c> if a row was updated; <c>false</c> if the dataset was not found.</returns>
        bool UpdateKeepAliveHrs(int keepAliveHrs);
        #endregion Public Methods
    }
}