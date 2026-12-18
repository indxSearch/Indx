using Indx.Api;

namespace IndxServer.Services
{
    /// <summary>How <c>search/hybrid</c> puts the text search's list and the nearest by vector
    /// together: one merge for the route and for Search or ask, so what a visitor sees and what the
    /// judge and the answer read cannot drift.</summary>
    public enum HybridMergeKind
    {
        /// <summary>The scores blended by a weight, <c>alpha × vector + (1 − alpha) × text</c>, over
        /// BM25F alone; answered as keys and scores. What the route did before the other two, and its
        /// default, so a body that names no merge is answered as before.</summary>
        Weighted,
        /// <summary>Words first: for search as you type, where visitors name what they want. The records holding
        /// every word first, untouched, in the text search's order; the nearest by vector not among
        /// them below; then the rest of the text's list. When no record holds every word, the text's
        /// list and the vectors fused by reciprocal rank. A name typed right, or within the edits the
        /// search allows, is never pushed down by a record found by meaning.</summary>
        WordsFirst,
        /// <summary>Mixed: for a description or a question, reciprocal rank fusion of BM25F alone (not
        /// reranked) and the vectors. Meaning first; better for descriptions, worse for exact names
        /// and half-typed words.</summary>
        Mixed,
    }

    /// <summary>The merges of <see cref="HybridMergeKind.WordsFirst"/> and <see cref="HybridMergeKind.Mixed"/>.
    /// Measured on a film catalogue and a product catalogue: neither wins on both, which is why the
    /// page chooses.</summary>
    public static class HybridMerge
    {
        /// <summary>The constant of reciprocal rank fusion, as it was published and as other engines default to.</summary>
        public const int RrfK = 60;

        /// <summary>The merge's name as a request writes it and an answer says it.</summary>
        public static string NameOf(HybridMergeKind kind) => kind switch
        {
            HybridMergeKind.WordsFirst => "wordsFirst",
            HybridMergeKind.Mixed => "mixed",
            _ => "weighted",
        };

        /// <summary>The merge a request names, or null for a name it does not know. Null or empty is
        /// <see cref="HybridMergeKind.Weighted"/>.</summary>
        public static HybridMergeKind? Parse(string? name) => name?.Trim().ToLowerInvariant() switch
        {
            null or "" or "weighted" => HybridMergeKind.Weighted,
            "wordsfirst" => HybridMergeKind.WordsFirst,
            "mixed" => HybridMergeKind.Mixed,
            _ => null,
        };

        /// <summary>The text result's records with whether each was counted: the records holding every
        /// word. Without the word lookup (a Bm25f search) and in the fallback none is.</summary>
        public static List<(long Key, bool Counted)> TextOf(Result result) =>
            [.. (result.Records ?? []).Select(r => (r.DocumentKey, !result.IsFallback && r.Source == RecordSource.Counted))];

        /// <summary>The merged order of keys, at most <paramref name="rows"/>. <paramref name="text"/> is
        /// the text search's records in its order, each saying whether it was counted;
        /// <paramref name="nearest"/> the records nearest by vector, nearest first. Words first keeps the
        /// counted records first, unless <paramref name="fallback"/>: then, as mixed always, the two
        /// lists are fused by reciprocal rank.</summary>
        public static List<long> Merge(HybridMergeKind kind, IReadOnlyList<(long Key, bool Counted)> text, bool fallback,
            IReadOnlyList<long> nearest, int rows)
        {
            if (kind == HybridMergeKind.Mixed || fallback)
                return Fuse(text.Select(t => t.Key).ToList(), nearest, rows);
            var merged = new List<long>(rows);
            var seen = new HashSet<long>();
            void Take(long key) { if (merged.Count < rows && seen.Add(key)) merged.Add(key); }
            foreach (var t in text) if (t.Counted) Take(t.Key);
            foreach (var key in nearest) Take(key);
            foreach (var t in text) Take(t.Key);
            return merged;
        }

        /// <summary>
        /// The filter expression the vector search runs with, so it leaves out what the text search
        /// leaves out: the request's own expression, each facet selection as <c>field IN [...]</c>
        /// (the values of one field are alternatives, the fields all apply, as the search reads
        /// them) and each facet range as written. The request's filter token and parameters go to
        /// the vector search beside it. Null when there is nothing to add.
        /// </summary>
        /// <param name="query">The search as the request sent it.</param>
        /// <param name="isNumber">Whether a field is a Number field: its values are written as numbers.</param>
        public static string? VectorFilterExpression(Indx.Http.QueryProxy query, Func<string, bool> isNumber)
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(query.FilterExpression)) parts.Add($"({query.FilterExpression})");
            foreach (var (field, values) in query.FacetSelections ?? [])
            {
                if (values is not { Length: > 0 }) continue;
                var number = isNumber(field);
                var written = values.Select(v => number && double.TryParse(v, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out _) ? v.Trim() : Quoted(v));
                parts.Add($"{Name(field)} IN [{string.Join(", ", written)}]");
            }
            foreach (var (_, expression) in query.FacetRanges ?? [])
                if (!string.IsNullOrWhiteSpace(expression)) parts.Add($"({expression})");
            return parts.Count == 0 ? null : string.Join(" AND ", parts);
        }

        private static string Quoted(string text) => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        private static string Name(string field) => "`" + field.Replace("`", "``") + "`";

        /// <summary>Reciprocal rank fusion of two lists, k = <see cref="RrfK"/>, which needs no weight
        /// between a text score and a cosine. Ties keep the text's order first.</summary>
        private static List<long> Fuse(IReadOnlyList<long> text, IReadOnlyList<long> nearest, int rows)
        {
            var points = new Dictionary<long, double>();
            void Add(IEnumerable<long> list)
            {
                int rank = 0;
                foreach (var key in list)
                    points[key] = points.GetValueOrDefault(key) + 1.0 / (RrfK + ++rank);
            }
            Add(text);
            Add(nearest);
            var order = text.Select((k, i) => (Key: k, i)).Concat(nearest.Select((k, i) => (Key: k, i: text.Count + i)))
                .GroupBy(x => x.Key).ToDictionary(g => g.Key, g => g.Min(x => x.i));
            return [.. points.OrderByDescending(p => p.Value).ThenBy(p => order[p.Key]).Select(p => p.Key).Take(rows)];
        }
    }
}
