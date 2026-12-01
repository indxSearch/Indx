using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace IndxServer.Engine
{
    /// <summary>What is being done to a whole dataset: deleting it or moving it to another team.</summary>
    public enum DatasetOperationKind { Delete, Transfer }

    /// <summary>
    /// A delete or transfer of a dataset, as the server sees it while it runs and for a while after.
    /// <c>Records</c> is how many records it began with (0 when that was not known), <c>Percent</c>
    /// how far the step that reports progress has come (a transfer's load and index under the new
    /// team), null while the step that cannot report (the database statement) runs.
    /// <c>Finished</c> is set once it is over, with <c>Error</c> when it failed.
    /// </summary>
    public sealed record DatasetOperation(
        DatasetOperationKind Kind,
        string DataSetName,
        string TeamId,
        string? TargetTeamId,
        DateTimeOffset Started,
        long Records,
        string Step,
        int? Percent = null,
        DateTimeOffset? Finished = null,
        string? Error = null)
    {
        public bool Running => Finished == null;
    }

    /// <summary>
    /// The deletes and transfers in progress, keyed by dataset (30 Nov 2026).
    ///
    /// Both ran on the page that started them, as far as anyone could tell: the work itself was on
    /// the server and went on when the page was left, but nothing said so. Coming back, the dataset
    /// was still in the list, unchanged, until the database was done, and on a dataset of millions
    /// of records that is minutes: it looked as if leaving had stopped it. Here every delete and
    /// transfer, from the console, the admin page or the API, is recorded while it runs, so any page
    /// can show it, and a second one on the same dataset (or a rename) is refused until it is over.
    ///
    /// One that failed is kept a few minutes, so a page opened after it ended can still say so; one
    /// that succeeded is forgotten at once, since the dataset is no longer under that key. The
    /// database statements themselves are one transaction each and report nothing; a transfer's
    /// reload under the new team does. Steps: "records" (the statement), "reload" (the transfer's
    /// load and index under the new team).
    /// </summary>
    internal sealed partial class IndxServerInternalApi
    {
        private static readonly TimeSpan FinishedOperationsKept = TimeSpan.FromMinutes(10);
        private readonly ConcurrentDictionary<string, DatasetOperation> _operations = new();

        /// <summary>The delete or transfer running on this dataset, or the last one if it ended
        /// in the last few minutes; null when there is none.</summary>
        internal DatasetOperation? GetOperation(string dataSetName, string teamId)
        {
            var op = _operations.TryGetValue(MakeKey(dataSetName, teamId), out var o) ? o : null;
            if (op == null || (!op.Running && DateTimeOffset.UtcNow - op.Finished > FinishedOperationsKept)) return null;
            // A transfer's reload under the new team reports through its monitor, read as it is asked for.
            return op is { Running: true, Kind: DatasetOperationKind.Transfer, TargetTeamId: { } target }
                ? op with { Percent = GetProgressPercent(dataSetName, target) }
                : op;
        }

        /// <summary>The team's datasets with a delete or transfer running, and the datasets on
        /// their way in from another team.</summary>
        internal IReadOnlyList<DatasetOperation> GetRunningOperations(string teamId) =>
            _operations.Values.Where(o => o.Running && (o.TeamId == teamId || o.TargetTeamId == teamId)).ToList();

        /// <summary>Why this dataset cannot be deleted, moved or renamed now, or null.</summary>
        internal string? OperationObjection(string dataSetName, string teamId) =>
            _operations.TryGetValue(MakeKey(dataSetName, teamId), out var o) && o.Running
                ? o.Kind == DatasetOperationKind.Delete ? $"'{dataSetName}' is being deleted." : $"'{dataSetName}' is being moved to another team."
                : null;

        /// <summary>Records a delete or transfer as started; throws when one is running on the
        /// dataset already. The caller ends it with <see cref="EndOperation"/>.</summary>
        private void BeginOperation(DatasetOperationKind kind, string dataSetName, string teamId, string? targetTeamId, long records, string step)
        {
            SweepOperations();
            var op = new DatasetOperation(kind, dataSetName, teamId, targetTeamId, DateTimeOffset.UtcNow, records, step);
            var key = MakeKey(dataSetName, teamId);
            while (true)
            {
                if (_operations.TryGetValue(key, out var existing))
                {
                    if (existing.Running) throw new InvalidOperationException(OperationObjection(dataSetName, teamId));
                    if (_operations.TryUpdate(key, op, existing)) return;
                }
                else if (_operations.TryAdd(key, op)) return;
            }
        }

        private void StepOperation(string dataSetName, string teamId, string step) =>
            _operations.AddOrUpdate(MakeKey(dataSetName, teamId), _ => throw new InvalidOperationException("No operation to step."),
                (_, o) => o with { Step = step });

        /// <summary>Ends it: one that succeeded is forgotten (the dataset is gone from this key, and
        /// a new dataset of the name must not inherit it); one that failed is kept a few minutes.</summary>
        private void EndOperation(string dataSetName, string teamId, string? error)
        {
            var key = MakeKey(dataSetName, teamId);
            if (error == null) _operations.TryRemove(key, out _);
            else _operations.AddOrUpdate(key, _ => throw new InvalidOperationException("No operation to end."),
                (_, o) => o with { Finished = DateTimeOffset.UtcNow, Error = error, Percent = null });
        }

        /// <summary>The records a dataset holds, for the console's line, or 0 when they cannot be counted.</summary>
        private static long RecordsOf(string dataSetName, string teamId)
        {
            try { return Services.DatasetRecordCounts.Get(dataSetName, teamId); }
            catch { return 0; }
        }

        /// <summary>Holds an operation open until disposed, for tests of what is refused meanwhile: a
        /// real delete is over before a test can ask. <c>Error</c> set before disposing ends it as failed.</summary>
        internal OperationHold HoldOperationForTest(DatasetOperationKind kind, string dataSetName, string teamId, string? targetTeamId = null)
        {
            BeginOperation(kind, dataSetName, teamId, targetTeamId, RecordsOf(dataSetName, teamId), "records");
            return new OperationHold(() => EndOperation(dataSetName, teamId, null), error => EndOperation(dataSetName, teamId, error));
        }

        internal sealed class OperationHold(Action succeed, Action<string> fail) : IDisposable
        {
            public string? Error { get; set; }
            public void Dispose() { if (Error is { } e) fail(e); else succeed(); }
        }

        private void SweepOperations()
        {
            var cutoff = DateTimeOffset.UtcNow - FinishedOperationsKept;
            foreach (var (key, o) in _operations)
                if (o.Finished < cutoff) _operations.TryRemove(key, out _);
        }

    }
}
