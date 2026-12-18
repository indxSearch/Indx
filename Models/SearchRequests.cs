using Indx.Http;

namespace IndxServer.Models
{
    /// <summary>
    /// A search as the server's search routes take it: the library's <see cref="QueryProxy"/>, with
    /// what only the server does (12 Nov 2026). A subclass, not new members on
    /// QueryProxy, because QueryProxy ships in the Indx package and these mean nothing to the library.
    /// </summary>
    public class ServerQueryProxy : QueryProxy
    {
        /// <summary>
        /// With <c>includeDocuments</c>: only these top-level fields of each record in
        /// <c>documents</c>, in the record's own order; a field a record lacks is left out of it.
        /// Null or empty: the whole record. Holds every field of <c>collapseBy</c>, or the search is
        /// refused.
        /// </summary>
        public string[]? IncludeFields { get; set; }
    }

    /// <summary>
    /// A search of <c>search/hybrid</c>: the text search's own body, with the vector beside it and
    /// how the two lists are merged (Dec 2026). A body written for the library's
    /// <see cref="HybridQueryProxy"/> binds to it unchanged: every field it has is here by the same
    /// name, and it is answered as before, by the weighted merge.
    /// </summary>
    public sealed class HybridSearchRequest : ServerQueryProxy
    {
        /// <summary>Ten rows when the body names none, as <see cref="HybridQueryProxy"/> had it.</summary>
        public HybridSearchRequest() => MaxNumberOfRecordsToReturn = 10;

        /// <summary>The field marked Embeddable that <see cref="Vector"/> belongs to.</summary>
        public string EmbeddingField { get; set; } = string.Empty;

        /// <summary>The text's vector, from the model the field's vectors were made with; its length
        /// is the field's.</summary>
        public float[] Vector { get; set; } = [];

        /// <summary>
        /// How the text's list and the vectors' are put together: <c>weighted</c> (left out: the
        /// default, the scores blended by <see cref="Alpha"/>, answered as keys and scores, as the
        /// route always has), <c>wordsFirst</c> (the records holding every word first, the nearest by
        /// vector below; for search as you type, where visitors name what they want) or
        /// <c>mixed</c> (rank fusion of the two; for descriptions and questions). The last two are
        /// answered as the search route answers: records, documents, count, facets.
        /// </summary>
        public string? Merge { get; set; }

        /// <summary>The weighted merge's weight of the vectors: 0 the text alone, 1 the vectors alone.
        /// Not read by <c>wordsFirst</c> and <c>mixed</c>.</summary>
        public float Alpha { get; set; } = 0.5f;

        /// <summary>The body as the weighted merge takes it.</summary>
        internal HybridQueryProxy ToWeighted() => new()
        {
            Text = Text,
            MaxNumberOfRecordsToReturn = MaxNumberOfRecordsToReturn,
            Filter = Filter,
            FilterExpression = FilterExpression,
            FilterParameters = FilterParameters,
            TimeOutLimitMilliseconds = TimeOutLimitMilliseconds,
            EmbeddingField = EmbeddingField,
            Vector = Vector,
            Alpha = Alpha,
        };
    }

    /// <summary>
    /// One search of <c>search/multi</c>: a search with its own say in the statistics, over the
    /// query string's, so a page can send its visitor's search beside its helper searches in one
    /// call and count only the first.
    /// </summary>
    public sealed class MultiSearchItem : SearchRequest
    {
        /// <summary>Whether this search is a visitor's, as <c>?count=</c>; null: the query string's.</summary>
        public bool? Count { get; set; }

        /// <summary>The surface this search came from, as <c>?source=</c>; null: the query string's.</summary>
        public string? Source { get; set; }

        /// <summary>The page-load session, as <c>?session=</c>; null: the query string's.</summary>
        public string? Session { get; set; }

        /// <summary>Who searched, as <c>?actor=</c>: <c>agent</c> for an AI agent; null: the query string's.</summary>
        public string? Actor { get; set; }
    }

    /// <summary>
    /// The body of <c>search</c> and of each search in <c>search/multi</c>: a search, and with a
    /// <see cref="Vector"/> a hybrid search. The vector is all a page adds: the field is the
    /// dataset's one Embeddable field unless named, and the merge is words first unless named.
    /// </summary>
    public class SearchRequest : ServerQueryProxy
    {
        /// <summary>The text's vector, from the model the records' vectors were made with: this
        /// search is then the text search and the nearest by meaning merged.</summary>
        public float[]? Vector { get; set; }

        /// <summary>The Embeddable field the records' vectors are in. Left out: the dataset's only
        /// one; named only when the dataset has several.</summary>
        public string? EmbeddingField { get; set; }

        /// <summary>How the lists are merged: <c>wordsFirst</c> (left out) or <c>mixed</c>.</summary>
        public string? Merge { get; set; }
    }

    /// <summary>
    /// The body of <c>search/groups</c>: one text and its settings, split into named sections, each
    /// with its own filter, rows and count: a search box's books, authors and events in one call.
    /// The members of the search itself are every group's; a group's own filter is ANDed with the
    /// search's, and its own candidates, ranking and match replace the search's.
    /// </summary>
    public sealed class GroupedSearchRequest : ServerQueryProxy
    {
        /// <summary>The sections, answered by name. One to <c>MaxSearchesPerCall</c>.</summary>
        public SearchGroup[]? Groups { get; set; }
    }

    /// <summary>One section of a <see cref="GroupedSearchRequest"/>.</summary>
    public sealed class SearchGroup
    {
        /// <summary>The section's name, its key in the answer's <c>groups</c>. Unique in the request.</summary>
        public string Name { get; set; } = string.Empty;

        /// <summary>A filter expression for the section (<c>contentType = "event"</c>), ANDed with
        /// the search's own. Null: the search's filter alone.</summary>
        public string? Filter { get; set; }

        /// <summary>How many records the section lists. 0 lists none and still counts.</summary>
        public int Rows { get; set; }

        /// <summary>A filter expression to count by instead of <see cref="Filter"/>: list the
        /// upcoming events, count them all. Only the answer's <c>count</c> is this one's.</summary>
        public string? CountFilter { get; set; }

        /// <summary>The section's own candidates (the fallback on for books, off for the rest); null:
        /// the search's. Replaces the search's whole, not member by member.</summary>
        public CandidateProxy? Candidates { get; set; }

        /// <summary>The section's own ranking (a boost for books only); null: the search's.</summary>
        public RankingProxy? Ranking { get; set; }

        /// <summary>The section's own match; null: the search's.</summary>
        public MatchProxy? Match { get; set; }

        /// <summary>The section that is the visitor's search: recorded in the statistics, its
        /// <c>queryId</c> the request's. One at most; none marked: the first.</summary>
        public bool Primary { get; set; }
    }

    /// <summary>The body of <c>facets/{field}/search</c>: what a visitor typed into a facet's own
    /// search field ("Search actors…"), how many values to answer, and the search the facet belongs
    /// to, so the counts are of its records.</summary>
    public sealed class FacetValueSearchRequest
    {
        /// <summary>What was typed. Empty: the field's commonest values.</summary>
        public string? Text { get; set; }

        /// <summary>How many values to answer, 1 to <c>MaxFacetValueRows</c>. Default 10.</summary>
        public int Rows { get; set; } = 10;

        /// <summary>The search the facet belongs to: the values it finds are counted in its records,
        /// and those it holds none of left out. Null: counted over every record.</summary>
        public ServerQueryProxy? Search { get; set; }

        /// <summary>Match among these values only (at most <c>FacetValueIndex.AmongLimit</c>): a panel
        /// that holds its facet's values and counts for the visitor's search sends them, and the server
        /// need not count that search again on every keystroke.</summary>
        public string[]? Values { get; set; }
    }

    /// <summary>
    /// The body of <c>POST more-like-this</c> (experimental): the records that look most like one
    /// record, from the catalogue alone, by its most distinctive words and the Facetable values it
    /// shares.
    /// </summary>
    public sealed class MoreLikeThisRequest
    {
        /// <summary>The record's key, as <c>key</c> in a search's records.</summary>
        public string Key { get; set; } = string.Empty;
        /// <summary>How many records, 5 by default.</summary>
        public int Rows { get; set; } = 5;
        /// <summary>The search that led to the record, when there was one: its words in the record
        /// are kept and come first.</summary>
        public string? LastSearchText { get; set; }
        /// <summary>The words' share of the likeness, 0 to 1; the shared values have the rest. Left
        /// out: the library's default.</summary>
        public float? TextWeight { get; set; }
        /// <summary>Only records in this filter expression are returned.</summary>
        public string? FilterExpression { get; set; }
        /// <summary>The records' JSON in <c>documents</c>, true by default.</summary>
        public bool IncludeDocuments { get; set; } = true;
        /// <summary>With <see cref="IncludeDocuments"/>, these top-level fields of each only.</summary>
        public string[]? IncludeFields { get; set; }
        /// <summary>Whose list it is, as a search's <c>subject</c>: recorded with the list.</summary>
        public string? Subject { get; set; }
    }

    /// <summary>
    /// The body of <c>POST similar</c> (experimental): the records nearest to one record by meaning,
    /// its own stored vector searched in an Embeddable field. No embedding is made.
    /// </summary>
    public sealed class SimilarRequest
    {
        /// <summary>The record's key, as <c>key</c> in a search's records.</summary>
        public string Key { get; set; } = string.Empty;
        /// <summary>The Embeddable field whose vector is searched; the record holds it. May be left
        /// out when the dataset has one.</summary>
        public string? EmbeddingField { get; set; }
        /// <summary>How many records, 5 by default.</summary>
        public int Rows { get; set; } = 5;
        /// <summary>Only records in this filter expression are returned.</summary>
        public string? FilterExpression { get; set; }
        /// <summary>The records' JSON in <c>documents</c>, true by default.</summary>
        public bool IncludeDocuments { get; set; } = true;
        /// <summary>With <see cref="IncludeDocuments"/>, these top-level fields of each only.</summary>
        public string[]? IncludeFields { get; set; }
        /// <summary>Whose list it is, as a search's <c>subject</c>: recorded with the list.</summary>
        public string? Subject { get; set; }
    }
}
