using Microsoft.Data.Sqlite;

namespace IndxServer.Services
{
    /// <summary>One list of related records shown for a record (experimental): <c>more-like-this</c>
    /// (its words and shared values) or <c>similar</c> (nearest by meaning). ListId is the list's
    /// query id; a select or conversion sent with it is a record opened from the list, and the pair
    /// (the record the list was for, the record opened) is what "visitors who looked at this also
    /// opened" is learnt from. ShownKeys are the document keys shown, comma separated, in order.</summary>
    public readonly record struct RelatedEventRow(
        string ListId, string TeamId, string DataSet, string Kind, long SourceKey, string ShownKeys,
        string? Subject, string? Session, string? Source, long Timestamp, bool Counted = true);

    /// <summary>A window's lists of one kind: how many were shown, how many had a record opened from
    /// them, the opens and their position sum (the average position is PositionSum / Opens), and the
    /// conversions sent with a list's id.</summary>
    public readonly record struct RelatedKindStat(string Kind, long Lists, long ListsOpened, long Opens, long PositionSum, long Converts);

    /// <summary>A record opened from another's list, and how often, in a window.</summary>
    public readonly record struct RelatedPairStat(string Kind, long SourceKey, long OpenedKey, long Opens,
        string? SourceLabel = null, string? OpenedLabel = null);

    public sealed partial class StatisticsStore
    {
        private static void EnsureRelatedSchema(SqliteConnection conn)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS RelatedEvents (
    ListId      TEXT    PRIMARY KEY,
    TeamId      TEXT    NOT NULL,
    DataSet     TEXT    NOT NULL,
    Kind        TEXT    NOT NULL,
    SourceKey   INTEGER NOT NULL,
    ShownKeys   TEXT    NOT NULL,
    Subject     TEXT,
    Session     TEXT,
    Source      TEXT,
    Timestamp   INTEGER NOT NULL,
    Counted     INTEGER NOT NULL DEFAULT 1
);
CREATE INDEX IF NOT EXISTS IX_Related_Ds_Ts ON RelatedEvents (TeamId, DataSet, Timestamp);";
            cmd.ExecuteNonQuery();
        }

        /// <summary>Writes the lists in one transaction. Called only by <see cref="StatisticsWriter"/>.</summary>
        public void WriteRelated(IReadOnlyList<RelatedEventRow> lists)
        {
            if (lists.Count == 0) return;
            using var conn = Open();
            using var tx = conn.BeginTransaction();
            foreach (var r in lists)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = @"INSERT OR IGNORE INTO RelatedEvents
                    (ListId, TeamId, DataSet, Kind, SourceKey, ShownKeys, Subject, Session, Source, Timestamp, Counted)
                    VALUES ($id, $t, $d, $k, $src_key, $shown, $subj, $sess, $src, $ts, $cnt)";
                cmd.Parameters.AddWithValue("$id", r.ListId);
                cmd.Parameters.AddWithValue("$t", r.TeamId);
                cmd.Parameters.AddWithValue("$d", r.DataSet);
                cmd.Parameters.AddWithValue("$k", r.Kind);
                cmd.Parameters.AddWithValue("$src_key", r.SourceKey);
                cmd.Parameters.AddWithValue("$shown", r.ShownKeys);
                cmd.Parameters.AddWithValue("$subj", (object?)r.Subject ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$sess", (object?)r.Session ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$src", (object?)r.Source ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$ts", r.Timestamp);
                cmd.Parameters.AddWithValue("$cnt", r.Counted ? 1 : 0);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }

        private string RelatedWindow(string alias, string? source) =>
            $"{alias}.TeamId = $t AND {alias}.DataSet = $d AND {alias}.Timestamp >= $from AND {alias}.Timestamp < $to AND {alias}.Counted = 1"
            + (source == null ? "" : $" AND {alias}.Source = $src");

        private SqliteCommand RelatedCommand(SqliteConnection conn, string teamId, string dataSet, long fromDay, long toDay, string? source)
        {
            var tz = ZoneOf(teamId, dataSet);
            var cmd = conn.CreateCommand();
            cmd.Parameters.AddWithValue("$t", teamId);
            cmd.Parameters.AddWithValue("$d", dataSet);
            cmd.Parameters.AddWithValue("$from", StatisticsDays.Start(tz, fromDay));
            cmd.Parameters.AddWithValue("$to", StatisticsDays.Start(tz, toDay + 1));
            if (source != null) cmd.Parameters.AddWithValue("$src", source);
            return cmd;
        }

        /// <summary>The window's lists per kind, from the raw rows (as far back as they are kept).</summary>
        public List<RelatedKindStat> RelatedKinds(string teamId, string dataSet, long fromDay, long toDay, string? source = null)
        {
            using var conn = Open();
            using var cmd = RelatedCommand(conn, teamId, dataSet, fromDay, toDay, source);
            cmd.CommandText = $@"
SELECT l.Kind, COUNT(*),
       SUM(EXISTS (SELECT 1 FROM SelectEvents x WHERE x.QueryId = l.ListId AND x.Counted = 1)),
       COALESCE(SUM((SELECT COUNT(*) FROM SelectEvents x WHERE x.QueryId = l.ListId AND x.Counted = 1)), 0),
       COALESCE(SUM((SELECT SUM(x.Position) FROM SelectEvents x WHERE x.QueryId = l.ListId AND x.Counted = 1)), 0),
       COALESCE(SUM((SELECT COUNT(*) FROM ConvertEvents c WHERE c.QueryId = l.ListId AND c.Counted = 1)), 0)
  FROM RelatedEvents l
 WHERE {RelatedWindow("l", source)}
 GROUP BY l.Kind ORDER BY l.Kind";
            var stats = new List<RelatedKindStat>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
                stats.Add(new RelatedKindStat(r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5)));
            return stats;
        }

        /// <summary>The records most often opened from another's list in the window, most first: the
        /// item-to-item pairs. A record opened twice from one list counts once.</summary>
        public List<RelatedPairStat> RelatedPairs(string teamId, string dataSet, long fromDay, long toDay, int limit,
            string? kind = null, string? source = null)
        {
            using var conn = Open();
            using var cmd = RelatedCommand(conn, teamId, dataSet, fromDay, toDay, source);
            cmd.CommandText = $@"
SELECT l.Kind, l.SourceKey, x.DocumentKey, COUNT(DISTINCT l.ListId) AS Opens
  FROM RelatedEvents l JOIN SelectEvents x ON x.QueryId = l.ListId AND x.Counted = 1
 WHERE {RelatedWindow("l", source)}{(kind == null ? "" : " AND l.Kind = $kind")}
 GROUP BY l.Kind, l.SourceKey, x.DocumentKey
 ORDER BY Opens DESC, l.SourceKey, x.DocumentKey
 LIMIT $limit";
            if (kind != null) cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$limit", limit);
            var pairs = new List<RelatedPairStat>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
                pairs.Add(new RelatedPairStat(r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3)));
            return pairs;
        }
    }
}
