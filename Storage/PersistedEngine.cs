using Indx.Api;
using System.Text.Json;

namespace IndxServer.Storage
{
    /// <summary>
    /// The dataset's engine with its store beside it. Every change to the documents and to the
    /// field configuration goes to the engine first and then to the store, so the store holds what
    /// the engine answers with; the engine itself holds no connection and writes nothing, and a
    /// load from the store reads the stored records into the engine as one stream of JSON. The
    /// server holds one of these per dataset where it held the engine, and reaches the engine
    /// itself through <see cref="Engine"/> (or <see cref="Concrete"/>) for what only the concrete
    /// class offers: the vector fields, a clone.
    /// <para>A run with a monitor (Init, Load, a batch of records) returns at once, as the engine's
    /// does. The store is written when the engine's run has succeeded, and the caller's monitor is
    /// marked finished after that, so a waiter sees the engine and the store agree. A load whose
    /// records could not be written fails on its monitor: the engine holds the records, the store
    /// those from before, and the next load from the store brings the engine back to it.</para>
    /// <para>The key of a record written is read from the record (<see cref="RecordKeys"/>); a
    /// record that names none is keyed by the engine, and such a batch is told apart by the keys
    /// held before and after. A record's text in the store is what the engine holds for it.</para>
    /// </summary>
    public sealed class PersistedEngine : IServerSearchEngine
    {
        private readonly IServerSearchEngine _engine;
        private readonly IPersistence _store;
        private readonly object _followLock = new();
        private DocumentFields? _followed;
        private Task? _pending;
        private bool _disposed;

        /// <summary>
        /// Wraps <paramref name="engine"/> with <paramref name="store"/>, which this disposes with
        /// the engine. An engine wrapped already is refused: its records would be written twice.
        /// </summary>
        public PersistedEngine(IServerSearchEngine engine, IPersistence store)
        {
            ArgumentNullException.ThrowIfNull(engine);
            ArgumentNullException.ThrowIfNull(store);
            if (engine is PersistedEngine)
                throw new ArgumentException("The engine already has a store beside it.", nameof(engine));
            _engine = engine;
            _store = store;
            Follow();
        }

        /// <summary>The engine itself, for what only the concrete class offers.</summary>
        public IServerSearchEngine Engine => _engine;

        /// <summary>
        /// The engine behind any <see cref="IServerSearchEngine"/> as the concrete class: the one
        /// inside a PersistedEngine, or the engine itself. Null for another implementation.
        /// </summary>
        public static SearchEngine? Concrete(IServerSearchEngine? engine) => engine switch
        {
            PersistedEngine persisted => persisted._engine as SearchEngine,
            SearchEngine concrete => concrete,
            _ => null,
        };

        #region The store

        /// <summary>The dataset's store, given when the PersistedEngine is made and never replaced.</summary>
        public IPersistence Persistence => _store;

        /// <inheritdoc />
        public DocumentFields DocumentFields => _engine.DocumentFields;

        /// <inheritdoc />
        public void SetDocumentFieldsInternal(DocumentFields fields)
        {
            _engine.SetDocumentFieldsInternal(fields);
            Follow();
        }

        /// <summary>Reads the stored field configuration onto the engine; false when there is none to read.</summary>
        public bool LoadDocumentFieldsFromDb() => LoadDocumentFieldsFromDb(out _);

        /// <summary>
        /// Reads the stored field configuration onto the engine, as <see cref="LoadDocumentFieldsFromDb()"/>,
        /// with the reason for a false in <paramref name="error"/>: the dataset has no stored
        /// configuration (it has not been analyzed), or the stored one could not be read. Empty on success.
        /// </summary>
        public bool LoadDocumentFieldsFromDb(out string error)
        {
            bool read = ReadStoredFields(_engine, _store, out error);
            Follow();
            return read;
        }

        /// <summary>
        /// Reads the stored field configuration onto <paramref name="engine"/>, as
        /// <see cref="LoadDocumentFieldsFromDb(out string)"/> does, for an engine that is not yet
        /// wrapped: a replace reads the configuration from before onto its new engine while it must
        /// hold no connection. False, with the reason, when the dataset has no stored configuration
        /// or it could not be read. An engine that finds its fields only from records has none to
        /// read the roles onto until it has seen them: it is given the stored records, and the
        /// configuration again.
        /// </summary>
        public static bool ReadStoredFields(IServerSearchEngine engine, IPersistence store, out string error)
        {
            ArgumentNullException.ThrowIfNull(engine);
            ArgumentNullException.ThrowIfNull(store);
            error = string.Empty;
            string? stored = store.ReadDocumentFields();
            if (string.IsNullOrEmpty(stored))
            {
                error = "LoadDocumentFieldsFromDb failed, the dataset has no stored field configuration: it has not been analyzed.";
                return false;
            }
            DocumentFields? fields;
            try
            {
                fields = DocumentFields.Deserialize(stored);
            }
            catch (JsonException ex)
            {
                error = $"LoadDocumentFieldsFromDb failed, the stored field configuration could not be read: {ex.Message}";
                return false;
            }
            if (fields == null)
            {
                error = "LoadDocumentFieldsFromDb failed, the stored field configuration could not be read.";
                return false;
            }
            engine.SetDocumentFieldsInternal(fields);
            if (engine.GetFieldList().Count == 0 && store.NumberOfJsonRecords() > 0)
            {
                using var records = new StoredRecordsStream(store);
                engine.Init(records, fields.NameOfDocumentKeyField);
                engine.SetDocumentFieldsInternal(fields);
            }
            return true;
        }

        /// <summary>
        /// Loads the stored records into the engine: the stored field configuration first, then the
        /// records as one stream (<see cref="StoredRecordsStream"/>) through the engine's Load.
        /// Returns when the load is over, the monitor marked finished with its outcome; the store is
        /// not written, it is what was read.
        /// </summary>
        public void LoadFromDatabaseSync(ProcessMonitor monitor)
        {
            ArgumentNullException.ThrowIfNull(monitor);
            monitor.MarkStarted();
            try
            {
                if (!LoadDocumentFieldsFromDb(out var fieldsError))
                {
                    monitor.MarkFailed(fieldsError);
                    return;
                }
                using var records = new StoredRecordsStream(_store, p => monitor.ProgressPercent = p, () => monitor.IsCancelled);
                using var inner = new ProcessMonitor { ThreadPriority = monitor.ThreadPriority };
                _engine.Load(records, inner);
                inner.WaitForCompletion();
                CarryErrors(inner, monitor);
                if (inner.Succeeded)
                    monitor.MarkSucceeded();
                else
                    monitor.MarkFailed(inner.ErrorMessage, inner.Exception);
            }
            catch (Exception ex)
            {
                monitor.MarkFailed(ex.Message, ex);
            }
        }

        /// <inheritdoc />
        public async Task LoadAsync(Stream jsonStream, ProcessMonitor? monitor = null)
        {
            if (monitor == null)
            {
                await _engine.LoadAsync(jsonStream, null).ConfigureAwait(false);
                if (_engine.Status.SystemState == SystemState.Loaded)
                    MirrorLoad(null);
                return;
            }
            monitor.MarkStarted();
            using var inner = Follower(monitor, LoadShare);
            await _engine.LoadAsync(jsonStream, inner).ConfigureAwait(false);
            FinishLoad(monitor, inner);
        }

        /// <inheritdoc />
        public bool HasActiveSearches() => _engine.HasActiveSearches();

        /// <inheritdoc />
        public bool IsDisposed => _disposed || _engine.IsDisposed;

        #endregion

        #region Init and Load

        /// <inheritdoc />
        public void Init(Stream jsonStream, string nameOfKeyField, ProcessMonitor? monitor = null, bool optimizeBM25b = true)
        {
            HoldFieldsForTheLoad();
            if (monitor == null)
            {
                _engine.Init(jsonStream, nameOfKeyField, null, optimizeBM25b);
                AfterInit();
                return;
            }
            monitor.MarkStarted();
            var inner = Follower(monitor);
            _engine.Init(jsonStream, nameOfKeyField, inner, optimizeBM25b);
            AfterRun(monitor, inner, true, AfterInit, followsEngine: false);
        }

        /// <inheritdoc />
        public void Init(Stream jsonStream, ProcessMonitor? monitor = null, bool optimizeBM25b = true)
        {
            HoldFieldsForTheLoad();
            if (monitor == null)
            {
                _engine.Init(jsonStream, null, optimizeBM25b);
                AfterInit();
                return;
            }
            monitor.MarkStarted();
            var inner = Follower(monitor);
            _engine.Init(jsonStream, inner, optimizeBM25b);
            AfterRun(monitor, inner, true, AfterInit, followsEngine: false);
        }

        /// <summary>
        /// After an analysis: the engine's field set is a new object, so it is followed anew, and
        /// saved when the analysis found fields. Over a store that holds records it is saved with
        /// the load that brings the records it was made for (<see cref="MirrorLoad"/>), so the
        /// store never pairs it with the records from before.
        /// </summary>
        private void AfterInit()
        {
            Follow();
            if (!_fieldsAwaitLoad) SaveFields();
        }

        /// <summary>
        /// Set before an analysis runs, since the engine tells of field changes while it analyzes:
        /// over a store that holds records the analysis's fields wait for the load.
        /// </summary>
        private void HoldFieldsForTheLoad() => _fieldsAwaitLoad = _store.NumberOfJsonRecords() > 0;

        /// <inheritdoc />
        public void Load(Stream jsonStream, ProcessMonitor? monitor = null)
        {
            if (monitor == null)
            {
                _engine.Load(jsonStream, null);
                if (_engine.Status.SystemState == SystemState.Loaded)
                    MirrorLoad(null);
                return;
            }
            monitor.MarkStarted();
            var inner = Follower(monitor, LoadShare);
            _engine.Load(jsonStream, inner);
            _pending = Task.Run(() =>
            {
                inner.WaitForCompletion();
                FinishLoad(monitor, inner);
                inner.Dispose();
            });
        }

        /// <summary>The share of a load's progress that is the engine's; the rest is the writing of the store.</summary>
        private const int LoadShare = 80;

        /// <summary>
        /// Ends a load with a monitor once the engine's run is over: the records are written to
        /// the store when it succeeded, and the caller's monitor is marked with the outcome.
        /// </summary>
        private void FinishLoad(ProcessMonitor monitor, ProcessMonitor inner)
        {
            CarryErrors(inner, monitor);
            if (!inner.Succeeded)
            {
                monitor.MarkFailed(inner.ErrorMessage, inner.Exception);
                return;
            }
            try
            {
                MirrorLoad(p => monitor.ProgressPercent = LoadShare + (99 - LoadShare) * p / 100);
                monitor.MarkSucceeded();
            }
            catch (Exception ex)
            {
                monitor.MarkFailed($"The records were loaded but could not be written to the store: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// Writes what a load gave the engine to the store: the field configuration and every
        /// record, in one transaction that first clears the records from before, so a failure
        /// leaves the store as it was, the configuration from before with the records from before.
        /// </summary>
        private void MirrorLoad(Action<int>? progress)
        {
            long[] keys = _engine.DocumentKeys();
            using var handle = _store.BeginLoad();
            var fields = _engine.DocumentFields;
            if (fields != null && fields.GetFieldList().Count > 0)
                _store.SaveDocumentFields(handle, fields.GetSerialized());
            _store.NotifyStartOfLoadFromExternalSource(handle);
            for (int i = 0; i < keys.Length; i++)
            {
                _store.AppendRecordsToJsonDataDb(handle, _engine.GetRecordForStore(keys[i]), _engine.GetKeyText(keys[i]));
                if (progress != null && (i + 1) % 1000 == 0)
                    progress((int)(100L * (i + 1) / keys.Length));
            }
            _store.EndLoad(handle);
            _fieldsAwaitLoad = false;
        }

        #endregion

        #region The field configuration

        /// <summary>
        /// The engine's fields come from an analysis made over a store that holds records, and
        /// are saved with the next load's records, not before: a configuration saved on its own
        /// would be read back with the records from before should that load fail.
        /// </summary>
        private volatile bool _fieldsAwaitLoad;

        /// <summary>
        /// Follows the engine's field set: a change to it is saved. The set is a new object after
        /// an analysis or when one is given, so this is called after those, and moves the
        /// subscription when the object has changed.
        /// </summary>
        private void Follow()
        {
            lock (_followLock)
            {
                var now = _engine.DocumentFields;
                if (ReferenceEquals(now, _followed)) return;
                if (_followed != null) _followed.NotifyChanged -= FieldsChanged;
                _followed = now;
                if (now != null) now.NotifyChanged += FieldsChanged;
            }
        }

        private void FieldsChanged()
        {
            if (!_fieldsAwaitLoad) SaveFields();
        }

        /// <summary>Saves the engine's field configuration, when it has fields.</summary>
        private void SaveFields()
        {
            var fields = _engine.DocumentFields;
            if (fields != null && fields.GetFieldList().Count > 0)
                _store.SaveDocumentFields(fields.GetSerialized());
        }

        /// <inheritdoc />
        public bool LoadFieldConfiguration(string configurationFile) => LoadFieldConfiguration(configurationFile, out _);

        /// <inheritdoc />
        public bool LoadFieldConfiguration(string configurationFile, out string error)
        {
            bool read = _engine.LoadFieldConfiguration(configurationFile, out error);
            Follow();
            if (read) SaveFields();
            return read;
        }

        /// <inheritdoc />
        public bool SaveFieldConfiguration(string configurationFile) => _engine.SaveFieldConfiguration(configurationFile);
        /// <inheritdoc />
        public bool SaveFieldConfiguration(string configurationFile, out string error) => _engine.SaveFieldConfiguration(configurationFile, out error);
        /// <inheritdoc />
        public bool TrySetFieldConfiguration(FieldProxy[] fields, out string error) => _engine.TrySetFieldConfiguration(fields, out error);
        /// <inheritdoc />
        public bool TryValidateFieldConfiguration(FieldProxy[] fields, out string error) => _engine.TryValidateFieldConfiguration(fields, out error);
        /// <inheritdoc />
        [Obsolete("Use TrySetFieldConfiguration(fields, out error): it returns true on success, like every neighbour, where this returns null on success.")]
        public string? SetFieldConfiguration(FieldProxy[] fields) => _engine.SetFieldConfiguration(fields);
        /// <inheritdoc />
        public FieldProxy[] GetFieldConfiguration() => _engine.GetFieldConfiguration();
        /// <inheritdoc />
        public List<Field> GetFacetableFieldList() => _engine.GetFacetableFieldList();
        /// <inheritdoc />
        public Field? GetField(string fieldName) => _engine.GetField(fieldName);
        /// <inheritdoc />
        public List<Field> GetFieldList() => _engine.GetFieldList();
        /// <inheritdoc />
        public List<Field> GetFilterableFieldList() => _engine.GetFilterableFieldList();

        #endregion

        #region Records written

        /// <summary>
        /// What a write of records will touch: each key named by a record, with whether the engine
        /// held it before, and the keys held before when some record names none.
        /// </summary>
        private sealed class Written
        {
            public readonly List<(string Text, bool HeldBefore)> Keys = [];
            public HashSet<long>? HeldBefore;
        }

        /// <summary>The key field the records are read by.</summary>
        private string KeyField => _engine.DocumentFields?.NameOfDocumentKeyField ?? "id";

        private Written Plan(IEnumerable<string?> keyTexts)
        {
            var plan = new Written();
            bool keyless = false;
            foreach (string? text in keyTexts)
            {
                if (text == null) { keyless = true; continue; }
                plan.Keys.Add((text, _engine.GetKeyNumber(text) is long key && Held(key)));
            }
            if (keyless)
                plan.HeldBefore = [.. _engine.DocumentKeys()];
            return plan;
        }

        private Written PlanRecords(IEnumerable<string> records)
        {
            string keyField = KeyField;
            return Plan(records.Select(record => RecordKeys.In(record, keyField)));
        }

        private Written PlanArray(ReadOnlySpan<byte> array) => Plan(RecordKeys.InArray(array, KeyField));

        /// <summary>
        /// Writes the records of a plan to the store as the engine holds them now: a key held is
        /// written, after the row from before when there was one; a key no longer held is removed.
        /// A record the engine keyed itself is found among the keys held now and not before.
        /// </summary>
        /// <remarks>One transaction for the whole plan: a record replaced is removed and written
        /// again in it, so a failure halfway leaves every record of the plan as it was stored.</remarks>
        private void MirrorWritten(Written plan)
        {
            using var handle = _store.BeginLoad();
            foreach (var (text, heldBefore) in plan.Keys)
            {
                string json = _engine.GetKeyNumber(text) is long key ? _engine.GetRecordForStore(key) : string.Empty;
                if (heldBefore)
                    _store.DeleteJsonRecord(handle, text);
                if (json.Length > 0)
                    _store.AppendRecordsToJsonDataDb(handle, json, text);
            }
            if (plan.HeldBefore != null)
                foreach (long key in _engine.DocumentKeys())
                    if (!plan.HeldBefore.Contains(key))
                        _store.AppendRecordsToJsonDataDb(handle, _engine.GetRecordForStore(key), _engine.GetKeyText(key));
            _store.EndLoad(handle);
        }

        /// <summary>Removes from the store the records among <paramref name="keyTexts"/> the
        /// engine no longer holds, in one transaction.</summary>
        private void MirrorDeleted(IEnumerable<string> keyTexts)
        {
            using var handle = _store.BeginLoad();
            foreach (string text in keyTexts)
                if (_engine.GetKeyNumber(text) is not long key || !Held(key))
                    _store.DeleteJsonRecord(handle, text);
            _store.EndLoad(handle);
        }

        /// <summary>
        /// Whether the engine holds a record under the key: read as the record itself, since a key's
        /// number alone is answered for a plain number whether or not a record has it.
        /// </summary>
        private bool Held(long key) => _engine.GetJsonDataOfKey(key).Length > 0;

        /// <summary>The key texts of the records <paramref name="ids"/> name, read before a delete: a text key's text is gone with its record.</summary>
        private string[] TextsOf(IEnumerable<long> ids) => ids.Select(_engine.GetKeyText).ToArray();

        /// <summary>A seekable copy of a request's records, for the engine and for the keys read from it.</summary>
        private static MemoryStream CopyOf(Stream jsonStream)
        {
            var copy = new MemoryStream();
            jsonStream.CopyTo(copy);
            copy.Position = 0;
            return copy;
        }

        /// <inheritdoc />
        public bool InsertJsonRecord(string jsonData, out string error)
        {
            var plan = PlanRecords([jsonData]);
            bool done = _engine.InsertJsonRecord(jsonData, out error);
            MirrorWritten(plan);
            return done;
        }

        /// <inheritdoc />
        public bool InsertJsonRecords(Stream jsonStream, ProcessMonitor? monitor, out string error)
        {
            var copy = CopyOf(jsonStream);
            var plan = PlanArray(copy.GetBuffer().AsSpan(0, (int)copy.Length));
            if (monitor == null)
            {
                using (copy)
                {
                    bool done = _engine.InsertJsonRecords(copy, null, out error);
                    MirrorWritten(plan);
                    return done;
                }
            }
            monitor.MarkStarted();
            var inner = Follower(monitor);
            bool started = _engine.InsertJsonRecords(copy, inner, out error);
            AfterRun(monitor, inner, started, () => { using (copy) MirrorWritten(plan); }, error);
            return started;
        }

        /// <inheritdoc />
        public bool InsertJsonRecords(IEnumerable<string> records, ProcessMonitor? monitor, out string error)
        {
            var all = records as IReadOnlyList<string> ?? records.ToList();
            var plan = PlanRecords(all);
            if (monitor == null)
            {
                bool done = _engine.InsertJsonRecords(all, null, out error);
                MirrorWritten(plan);
                return done;
            }
            monitor.MarkStarted();
            var inner = Follower(monitor);
            bool started = _engine.InsertJsonRecords(all, inner, out error);
            AfterRun(monitor, inner, started, () => MirrorWritten(plan), error);
            return started;
        }

        /// <inheritdoc />
        public bool UpdateJsonRecord(string jsonData, out string error)
        {
            var plan = PlanRecords([jsonData]);
            bool done = _engine.UpdateJsonRecord(jsonData, out error);
            MirrorWritten(plan);
            return done;
        }

        /// <inheritdoc />
        public bool UpdateJsonRecords(Stream jsonStream, ProcessMonitor? monitor, out string error)
        {
            var copy = CopyOf(jsonStream);
            var plan = PlanArray(copy.GetBuffer().AsSpan(0, (int)copy.Length));
            if (monitor == null)
            {
                using (copy)
                {
                    bool done = _engine.UpdateJsonRecords(copy, null, out error);
                    MirrorWritten(plan);
                    return done;
                }
            }
            monitor.MarkStarted();
            var inner = Follower(monitor);
            bool started = _engine.UpdateJsonRecords(copy, inner, out error);
            AfterRun(monitor, inner, started, () => { using (copy) MirrorWritten(plan); }, error);
            return started;
        }

        /// <inheritdoc />
        public bool UpdateJsonRecords(IEnumerable<string> records, ProcessMonitor? monitor, out string error)
        {
            var all = records as IReadOnlyList<string> ?? records.ToList();
            var plan = PlanRecords(all);
            if (monitor == null)
            {
                bool done = _engine.UpdateJsonRecords(all, null, out error);
                MirrorWritten(plan);
                return done;
            }
            monitor.MarkStarted();
            var inner = Follower(monitor);
            bool started = _engine.UpdateJsonRecords(all, inner, out error);
            AfterRun(monitor, inner, started, () => MirrorWritten(plan), error);
            return started;
        }

        /// <inheritdoc />
        public bool UpdateField(long id, string fieldName, object value, out string error)
        {
            var plan = Plan([_engine.GetKeyText(id)]);
            bool done = _engine.UpdateField(id, fieldName, value, out error);
            if (done) MirrorWritten(plan);
            return done;
        }

        /// <inheritdoc />
        public bool UpdateField(string key, string fieldName, object value, out string error)
        {
            var plan = Plan([key]);
            bool done = _engine.UpdateField(key, fieldName, value, out error);
            if (done) MirrorWritten(plan);
            return done;
        }

        /// <inheritdoc />
        public int UpdateFieldInFilter(Filter filter, string fieldName, object value, out string error)
        {
            var plan = Plan(TextsOf(_engine.DocumentKeys(filter)));
            int count = _engine.UpdateFieldInFilter(filter, fieldName, value, out error);
            if (count > 0) MirrorWritten(plan);
            return count;
        }

        /// <inheritdoc />
        public bool DeleteJsonRecord(long id) => DeleteJsonRecord(id, out _);

        /// <inheritdoc />
        public bool DeleteJsonRecord(long id, out string error)
        {
            string text = _engine.GetKeyText(id);
            bool done = _engine.DeleteJsonRecord(id, out error);
            if (done) _store.DeleteJsonRecord(text);
            return done;
        }

        /// <inheritdoc />
        public bool DeleteJsonRecord(string key) => DeleteJsonRecord(key, out _);

        /// <inheritdoc />
        public bool DeleteJsonRecord(string key, out string error)
        {
            bool done = _engine.DeleteJsonRecord(key, out error);
            if (done) _store.DeleteJsonRecord(key);
            return done;
        }

        /// <inheritdoc />
        public bool DeleteJsonRecords(IEnumerable<long> ids, ProcessMonitor? monitor = null) => DeleteJsonRecords(ids, monitor, out _);

        /// <inheritdoc />
        public bool DeleteJsonRecords(IEnumerable<long> ids, ProcessMonitor? monitor, out string error)
        {
            var all = ids as IReadOnlyList<long> ?? ids.ToList();
            var texts = TextsOf(all);
            if (monitor == null)
            {
                bool done = _engine.DeleteJsonRecords(all, null, out error);
                MirrorDeleted(texts);
                return done;
            }
            monitor.MarkStarted();
            var inner = Follower(monitor);
            bool started = _engine.DeleteJsonRecords(all, inner, out error);
            AfterRun(monitor, inner, started, () => MirrorDeleted(texts), error);
            return started;
        }

        /// <inheritdoc />
        public bool DeleteJsonRecords(IEnumerable<string> keys, ProcessMonitor? monitor, out string error)
        {
            var all = keys as IReadOnlyList<string> ?? keys.ToList();
            if (monitor == null)
            {
                bool done = _engine.DeleteJsonRecords(all, null, out error);
                MirrorDeleted(all);
                return done;
            }
            monitor.MarkStarted();
            var inner = Follower(monitor);
            bool started = _engine.DeleteJsonRecords(all, inner, out error);
            AfterRun(monitor, inner, started, () => MirrorDeleted(all), error);
            return started;
        }

        /// <inheritdoc />
        public void DeleteRecordsInFilter(Filter filter)
        {
            var texts = TextsOf(_engine.DocumentKeys(filter));
            _engine.DeleteRecordsInFilter(filter);
            MirrorDeleted(texts);
        }

        #endregion

        #region Runs with a monitor

        /// <summary>
        /// A monitor for the engine's part of a run the caller follows on <paramref name="monitor"/>:
        /// its progress is passed on, up to <paramref name="upTo"/>, and a cancel asked of the
        /// caller's is passed down.
        /// </summary>
        /// <summary>
        /// What the engine's run met, from its monitor to the caller's: the records the parser
        /// repaired (recoverable, with their counts) and the record it could not read
        /// (unrecoverable, with its place), so a caller reads them from its own monitor as it would
        /// from the engine's (the parse report of analyze, load and replace).
        /// </summary>
        private static void CarryErrors(ProcessMonitor inner, ProcessMonitor monitor)
        {
            foreach (var error in inner.RecoverableErrors) monitor.RecoverableErrors.Add(error);
            foreach (var error in inner.UnrecoverableErrors) monitor.UnrecoverableErrors.Add(error);
        }

        private static ProcessMonitor Follower(ProcessMonitor monitor, int upTo = 99)
        {
            var inner = new ProcessMonitor { ThreadPriority = monitor.ThreadPriority };
            inner.ProgressChanged += p =>
            {
                monitor.ProgressPercent = Math.Min(p, upTo);
                if (monitor.IsCancelled && !inner.IsCancelled) inner.Cancel();
            };
            return inner;
        }

        /// <summary>
        /// Ends a run the engine was started on with <paramref name="inner"/>: when its run is over
        /// and succeeded <paramref name="then"/> writes the store, and the caller's monitor is marked
        /// with the outcome. An engine that refused the run without starting it (<paramref name="started"/>
        /// false and the inner monitor never running) fails the caller's monitor with <paramref name="error"/>
        /// at once.
        /// <para>With <paramref name="followsEngine"/> (the writes and deletes, whose mirror writes
        /// the store as the engine holds it now) <paramref name="then"/> runs when the run failed or
        /// was cancelled too: the engine keeps what it did before it stopped, and a store that kept
        /// the records it had deleted would bring them back at the next start.</para>
        /// </summary>
        private void AfterRun(ProcessMonitor monitor, ProcessMonitor inner, bool started, Action then, string? error = null, bool followsEngine = true)
        {
            if (!started && !inner.IsRunning && !inner.IsCompleted)
            {
                monitor.MarkFailed(string.IsNullOrEmpty(error) ? "The engine refused the operation." : error);
                inner.Dispose();
                return;
            }
            _pending = Task.Run(() =>
            {
                inner.WaitForCompletion();
                CarryErrors(inner, monitor);
                try
                {
                    if (inner.Succeeded)
                    {
                        then();
                        monitor.MarkSucceeded();
                    }
                    else
                    {
                        if (followsEngine) then();
                        monitor.MarkFailed(inner.ErrorMessage, inner.Exception);
                    }
                }
                catch (Exception ex)
                {
                    monitor.MarkFailed($"The engine's work is done but the store could not be written: {ex.Message}", ex);
                }
                finally
                {
                    inner.Dispose();
                }
            });
        }

        #endregion

        #region Forwarded as they are

        /// <inheritdoc />
        public int NumberOfFilters => _engine.NumberOfFilters;
        /// <inheritdoc />
        public SystemStatus Status => _engine.Status;
        /// <inheritdoc />
        public SynonymList? SynonymList { get => _engine.SynonymList; set => _engine.SynonymList = value; }
        /// <inheritdoc />
        public ScoringSetup Scoring => _engine.Scoring;
        /// <inheritdoc />
        public void Index(ProcessMonitor? monitor = null) => _engine.Index(monitor);
        /// <inheritdoc />
        public bool Unload(out string errorMessage) => _engine.Unload(out errorMessage);
        /// <inheritdoc />
        public bool Hibernate(out string errorMessage) => _engine.Hibernate(out errorMessage);
        /// <inheritdoc />
        public bool WakeUp() => _engine.WakeUp();
        /// <inheritdoc />
        public bool WakeUp(out string error) => _engine.WakeUp(out error);
        /// <inheritdoc />
        public bool WakeUp(int maxThreadCount) => _engine.WakeUp(maxThreadCount);
        /// <inheritdoc />
        public bool WakeUp(int maxThreadCount, out string error) => _engine.WakeUp(maxThreadCount, out error);
        /// <inheritdoc />
        public bool LoadSynonyms(string synonymFile) => _engine.LoadSynonyms(synonymFile);
        /// <inheritdoc />
        public bool LoadSynonyms(string synonymFile, out string error) => _engine.LoadSynonyms(synonymFile, out error);
        /// <inheritdoc />
        public bool SaveSynonyms(string synonymFile) => _engine.SaveSynonyms(synonymFile);
        /// <inheritdoc />
        public bool SaveSynonyms(string synonymFile, out string error) => _engine.SaveSynonyms(synonymFile, out error);
        /// <inheritdoc />
        public string GetJsonDataOfKey(long key) => _engine.GetJsonDataOfKey(key);
        /// <inheritdoc />
        public string GetRecordForStore(long documentKey) => _engine.GetRecordForStore(documentKey);
        /// <inheritdoc />
        public string GetJsonDataOfKey(string key) => _engine.GetJsonDataOfKey(key);
        /// <inheritdoc />
        public string GetKeyText(long documentKey) => _engine.GetKeyText(documentKey);
        /// <inheritdoc />
        public long? GetKeyNumber(string key) => _engine.GetKeyNumber(key);
        /// <inheritdoc />
        public long[] DocumentKeys(Filter? filter = null) => _engine.DocumentKeys(filter);
        /// <inheritdoc />
        public string[] GetJsonDataOfKeys(long[] keys, int start = 0, int? length = null) => _engine.GetJsonDataOfKeys(keys, start, length);
        /// <inheritdoc />
        public string[] GetJsonDataOfKeys(string[] keys, int start = 0, int? length = null) => _engine.GetJsonDataOfKeys(keys, start, length);
        /// <inheritdoc />
        public string[] GetJsonDataOfKeys(ScoreEntry16[] records, int start = 0, int? length = null) => _engine.GetJsonDataOfKeys(records, start, length);
        /// <inheritdoc />
        public SearchEngine CreateInMemoryClone(ProcessMonitor? monitor = null, FieldProxy[]? fieldOverrides = null) => _engine.CreateInMemoryClone(monitor, fieldOverrides);
        /// <inheritdoc />
        public Boost? CreateBoost(Filter filter, BoostStrength strength, out string? error) => _engine.CreateBoost(filter, strength, out error);
        /// <inheritdoc />
        public Bury? CreateBury(Filter filter, BuryStrength strength, out string? error) => _engine.CreateBury(filter, strength, out error);
        /// <inheritdoc />
        public Filter? CreateRangeFilter(string fieldName, double lowerInclusiveLimit, double upperInclusiveLimit, out string? error) => _engine.CreateRangeFilter(fieldName, lowerInclusiveLimit, upperInclusiveLimit, out error);
        /// <inheritdoc />
        public Filter? CreateValueFilter(string fieldName, object filterValue, out string? error) => _engine.CreateValueFilter(fieldName, filterValue, out error);
        /// <inheritdoc />
        public Filter? CreateValueFilter(string fieldName, object filterValue, bool isCaseSensitive, out string? error) => _engine.CreateValueFilter(fieldName, filterValue, isCaseSensitive, out error);
        /// <inheritdoc />
        public Filter? CreateFilter(string expression, out IReadOnlyList<FilterExpressionError> errors) => _engine.CreateFilter(expression, out errors);
        /// <inheritdoc />
        public Filter? CreateFilter(string expression, IReadOnlyDictionary<string, Filter> parameters, out IReadOnlyList<FilterExpressionError> errors) => _engine.CreateFilter(expression, parameters, out errors);
        /// <inheritdoc />
        public Filter? CreateInFilter(string fieldName, IEnumerable<object> values, out string? error) => _engine.CreateInFilter(fieldName, values, out error);
        /// <inheritdoc />
        public Filter? CreateInFilter(string fieldName, IEnumerable<object> values, bool isCaseSensitive, out string? error) => _engine.CreateInFilter(fieldName, values, isCaseSensitive, out error);
        /// <inheritdoc />
        public Filter? CreatePositionFilter(string fieldName, GeoPosition position, float withinMeter, out string? error) => _engine.CreatePositionFilter(fieldName, position, withinMeter, out error);
        /// <inheritdoc />
        public void DeleteAllFilters() => _engine.DeleteAllFilters();
        /// <inheritdoc />
        public bool DeleteFilter(Filter filter) => _engine.DeleteFilter(filter);
        /// <inheritdoc />
        public bool DeleteFilter(Filter filter, out string error) => _engine.DeleteFilter(filter, out error);
        /// <inheritdoc />
        public Filter? GetFilterFromKey(string key, out string reason) => _engine.GetFilterFromKey(key, out reason);
        /// <inheritdoc />
        public void LoadAllFilters(ProcessMonitor? monitor = null) => _engine.LoadAllFilters(monitor);
        /// <inheritdoc />
        public void LoadAllFilters(int maxThreadCount, ProcessMonitor? monitor = null) => _engine.LoadAllFilters(maxThreadCount, monitor);
        /// <inheritdoc />
        public bool LoadFilters(Filter[] filters) => _engine.LoadFilters(filters);
        /// <inheritdoc />
        public bool LoadFilters(Filter[] filterList, out string error) => _engine.LoadFilters(filterList, out error);
        /// <inheritdoc />
        public bool LoadFilters(Filter[] filterList, int maxThreadCount) => _engine.LoadFilters(filterList, maxThreadCount);
        /// <inheritdoc />
        public bool LoadFilters(Filter[] filterList, int maxThreadCount, out string error) => _engine.LoadFilters(filterList, maxThreadCount, out error);
        /// <inheritdoc />
        public Result Search(Query query) => _engine.Search(query);
        /// <inheritdoc />
        public Result[] Search(Query[] queries) => _engine.Search(queries);
        /// <inheritdoc />
        public MoreLikeThisResult MoreLikeThis(string documentKey, MoreLikeThisSetup setup) => _engine.MoreLikeThis(documentKey, setup);

        #endregion

        /// <summary>
        /// Disposes the engine and then the store. A store write still running behind a run with a
        /// monitor is waited for first, so the store is not closed under it.
        /// </summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            var pending = _pending;
            if (pending != null)
            {
                try { pending.Wait(); }
                catch (AggregateException) { }
            }
            lock (_followLock)
            {
                if (_followed != null) _followed.NotifyChanged -= FieldsChanged;
                _followed = null;
            }
            _engine.Dispose();
            _store.Dispose();
        }
    }
}
