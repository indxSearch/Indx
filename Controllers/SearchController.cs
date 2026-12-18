using Asp.Versioning;
using IndxServer.Engine;
using Indx.Api;
using Indx.Http;
using Indx.Core;
using IndxServer.Storage;
using Indx.Utilities;
using IndxServer.Models;
using IndxServer.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using System.Diagnostics;
using System.Security.Claims;
using System.Text;
using System.Text.Json;

namespace IndxServer.Controllers
{
    /// <summary>
    /// Search: text, vector and hybrid.
    /// Team scoping, authentication and the error contract are declared on
    /// <see cref="DatasetApiController"/>.
    /// </summary>
    public class SearchController(TeamContextResolver resolver, StatisticsService statistics,
        QueryParameterStore queryParameters, IConfiguration configuration,
        Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Mvc.JsonOptions> mvcJson, FacetValueIndex facetValues)
        : DatasetApiController(resolver)
    {
        /// <summary>A search's own steps as a <c>Server-Timing</c> header (milliseconds): the team
        /// lookup, the dataset lookup with its state check, the engine's search, and what follows it
        /// (the query-parameter header, the statistics). What a browser's network panel and
        /// <c>curl -D -</c> show, so the time a search costs can be split from the outside: on
        /// cloud.indx.co a search took about twice the library's own time (22 Oct 2026), and this is
        /// how to see where. Off with <c>Indx:ServerTiming=false</c>.</summary>
        private void ServerTiming(long start, long team, long dataset, long search)
            => ServerTiming(start, team, dataset, search - dataset, 1);

        /// <summary><see cref="ServerTiming(long, long, long, long)"/> for a call of several searches:
        /// <paramref name="searching"/> is their engine time together (Stopwatch ticks), named with how
        /// many there were, and <c>after</c> what is left of the call (the records' JSON, the cold
        /// storage, the statistics).</summary>
        private void ServerTiming(long start, long team, long dataset, long searching, int searches)
        {
            if (!configuration.GetValue("Indx:ServerTiming", true)) return;
            var end = Stopwatch.GetTimestamp();
            static string Ms(long from, long to) => Stopwatch.GetElapsedTime(from, to).TotalMilliseconds.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
            var search = dataset + searching;
            var desc = searches == 1 ? "" : $";desc=\"{searches} searches\"";
            Response.Headers["Server-Timing"] =
                $"team;dur={Ms(start, team)}, dataset;dur={Ms(team, dataset)}, search;dur={Ms(dataset, search)}{desc}, after;dur={Ms(search, end)}, total;dur={Ms(start, end)}";
        }

        /// <summary>
        /// Search will validate the search query and return the search result. With
        /// <c>includeDocuments</c> the records' JSON comes with it, in <c>documents</c>, in the order
        /// of <c>records</c> (null for a record gone since), so a search is one call, not two;
        /// <c>includeFields</c> keeps only the fields named.
        /// <para>With a <c>vector</c> (the text's, from the model the records' vectors were made with)
        /// it is a hybrid search: the records holding every word first and the nearest by meaning
        /// below them, or the two mixed with <c>merge: "mixed"</c>, answered as a search with the
        /// records found by meaning marked and a <c>hybrid</c> part. The field is the dataset's only
        /// Embeddable one unless <c>embeddingField</c> names another.</para>
        /// </summary>
        [KeyAccess(ApiKeyLevel.Search)]
        [HttpPost(DataSetRoute + "/search")]
        public ActionResult<Indx.Api.Result> Search(string teamName, string dataSetName, [FromBody] SearchRequest query)
        {
            var tStart = Stopwatch.GetTimestamp();
            var ctx = ResolveTeam(teamName, out var error);
            var tTeam = Stopwatch.GetTimestamp();
            if (ctx == null) return error!;
            if (query == null)
                return ApiProblems.InvalidArgument("Search query body is required");
            var matcher = IndxServerInternalApi.Manager.ResolveEngine(dataSetName, ctx.OwnerKey);
            if (matcher == null)
                return ApiProblems.DatasetNotFound(dataSetName);
            if (RequireState(matcher, "Search", SystemState.Ready) is { } stateError)
                return stateError;
            var tDataset = Stopwatch.GetTimestamp();
            if (query.Vector is { Length: > 0 })
            {
                // A vector makes it a hybrid search, answered as a search is, with the records found
                // by meaning marked.
                var (node, problem, merged) = Hybrid(ctx, dataSetName, matcher, query, SearchStats.FromQueryString);
                if (problem != null) return problem;
                if (merged!.FromDataset.Count > 0)
                    Response.Headers[QueryParameterResolution.ResponseHeader] = string.Join(", ", merged.FromDataset);
                if (merged.QueryId != null)
                    Response.Headers["Indx-Query-Id"] = merged.QueryId;
                ServerTiming(tStart, tTeam, tDataset, merged.SearchedAt);
                return Ok(node);
            }
            var outcome = RunSearch(ctx, dataSetName, matcher, query, SearchStats.FromQueryString);
            if (outcome.Problem != null) return outcome.Problem;
            if (outcome.Refocused is not RefocusOutcome.None)
                Response.Headers[Refocusing.ResponseHeader] = outcome.Refocused.ToString().ToLowerInvariant();
            // Which values the dataset's query parameters decided, because the request left
            // them out: "why does my search find so few" is answered by one response. Absent
            // when the request (or the engine default) decided everything.
            if (outcome.FromDataset.Count > 0)
                Response.Headers[QueryParameterResolution.ResponseHeader] = string.Join(", ", outcome.FromDataset);
            if (outcome.QueryId != null)
                Response.Headers["Indx-Query-Id"] = outcome.QueryId;
            ServerTiming(tStart, tTeam, tDataset, outcome.SearchedAt);
            var cold = ColdOf(ctx, dataSetName, outcome.Result!);
            if (query.IncludeDocuments)
                return Ok(WithCold(WithDocuments(outcome.Result!, matcher, query.IncludeFields), cold));
            // The result as it is, unless a record holds cold storage to say so.
            return cold.Count == 0 ? outcome.Result! : Ok(WithCold(ToNode(outcome.Result!), cold));
        }

        /// <summary>The most searches one <see cref="MultiSearch"/> call takes.</summary>
        public const int MaxSearchesPerCall = 20;

        /// <summary>
        /// Several searches of the dataset in one call, answered in the order sent: what an
        /// InstantSearch page asks for at once, its list and the counts of each refined OR facet
        /// without that facet's own filter (11 Nov 2026, backlog 90 step 4). Each runs as
        /// <see cref="Search"/> runs it, the statistics and the query string's parameters included;
        /// a search that fails is an <c>error</c> in its place, with the status and problem a single
        /// search would have answered, and the others are answered. Each answer carries its
        /// <c>queryId</c> where a single search's header would. At most
        /// <see cref="MaxSearchesPerCall"/> searches.
        /// <para>A search may say for itself whether it counts in the statistics, and its source and
        /// session (<c>count</c>, <c>source</c>, <c>session</c> in its body), over the query string's:
        /// a page sends its visitor's search beside its helper searches and counts only the first
        /// (12 Nov 2026). <c>Server-Timing</c> gives the searches' time together.</para>
        /// <para>The engine searches them in one call, at once on the search slots it has free and one
        /// after the other when none is (ISearchEngine.Search(Query[]), 12 Nov 2026); <c>Server-Timing</c>'s
        /// search is the time until the last is answered.</para>
        /// <para>A search with a <c>vector</c> (and <c>embeddingField</c>) is a hybrid search, merged
        /// as <c>merge</c> says (<c>wordsFirst</c> when left out, or <c>mixed</c>) and answered as
        /// <c>search/hybrid</c> answers, in its place in the list.</para>
        /// </summary>
        [KeyAccess(ApiKeyLevel.Search)]
        [HttpPost(DataSetRoute + "/search/multi")]
        public ActionResult MultiSearch(string teamName, string dataSetName, [FromBody] MultiSearchItem[] queries)
        {
            var tStart = Stopwatch.GetTimestamp();
            var ctx = ResolveTeam(teamName, out var error);
            var tTeam = Stopwatch.GetTimestamp();
            if (ctx == null) return error!;
            if (queries == null || queries.Length == 0)
                return ApiProblems.InvalidArgument("The body must be a JSON array of one or more searches.");
            if (queries.Length > MaxSearchesPerCall)
                return ApiProblems.InvalidArgument($"{queries.Length} searches; one call takes at most {MaxSearchesPerCall}.");
            var matcher = IndxServerInternalApi.Manager.ResolveEngine(dataSetName, ctx.OwnerKey);
            if (matcher == null)
                return ApiProblems.DatasetNotFound(dataSetName);
            if (RequireState(matcher, "Search", SystemState.Ready) is { } stateError)
                return stateError;
            var tDataset = Stopwatch.GetTimestamp();
            SearchStats StatsOf(MultiSearchItem? query) => query == null ? SearchStats.NotRecorded : SearchStats.FromQueryString with
            {
                Count = query.Count, Source = query.Source, Session = query.Session, Actor = query.Actor,
            };
            // A search with a vector is a hybrid search, run on its own below; the others together.
            static bool IsHybrid(MultiSearchItem? query) => query?.Vector is { Length: > 0 };
            var outcomes = RunSearches(ctx, dataSetName, [.. queries.Select(query =>
                IsHybrid(query) ? (null, SearchStats.NotRecorded) : ((QueryProxy?)query, StatsOf(query)))], out long searching);
            var answers = new System.Text.Json.Nodes.JsonArray();
            for (int i = 0; i < queries.Length; i++)
            {
                if (IsHybrid(queries[i]))
                {
                    var started = Stopwatch.GetTimestamp();
                    answers.Add(HybridInList(ctx, dataSetName, matcher, queries[i]!, StatsOf(queries[i])));
                    searching += Stopwatch.GetTimestamp() - started;
                    continue;
                }
                answers.Add(outcomes[i] switch
                {
                    null => ErrorOf(ApiProblems.InvalidArgument("A search in the list is null.")),
                    { Problem: { } problem } => ErrorOf(problem),
                    var outcome => Answer(ctx, dataSetName, matcher, queries[i], outcome),
                });
            }
            ServerTiming(tStart, tTeam, tDataset, searching, queries.Length);
            return Ok(answers);
        }

        /// <summary>A hybrid search in <see cref="MultiSearch"/>'s list: answered as <see cref="Search"/>
        /// answers it, with its <c>queryId</c>, or an <c>error</c> in its place with the problem the
        /// route would have answered.</summary>
        private System.Text.Json.Nodes.JsonObject HybridInList(TeamContext ctx, string dataSetName, IServerSearchEngine matcher,
            MultiSearchItem item, SearchStats stats)
        {
            var (node, problem, outcome) = Hybrid(ctx, dataSetName, matcher, item, stats);
            if (problem != null) return ErrorOf(problem);
            if (outcome!.QueryId != null) node!["queryId"] = outcome.QueryId;
            return node!;
        }

        /// <summary>A search with a vector, as <see cref="Search"/> and <see cref="MultiSearch"/> take
        /// it: the dataset's Embeddable field unless one is named, merged words first unless
        /// <c>mixed</c> is named. The weighted merge answers in another shape and is
        /// <c>search/hybrid</c>'s only.</summary>
        private (System.Text.Json.Nodes.JsonObject? Node, ObjectResult? Problem, SearchOutcome? Outcome) Hybrid(
            TeamContext ctx, string dataSetName, IServerSearchEngine matcher, SearchRequest item, SearchStats stats)
        {
            var kind = string.IsNullOrEmpty(item.Merge) ? HybridMergeKind.WordsFirst : HybridMerge.Parse(item.Merge);
            if (kind is not (HybridMergeKind.WordsFirst or HybridMergeKind.Mixed))
                return (null, ApiProblems.InvalidArgument($"merge is wordsFirst or mixed, not '{item.Merge}'."), null);
            if (EmbeddingFieldOf(matcher, item.EmbeddingField, out var fieldProblem) is not { } field)
                return (null, fieldProblem, null);
            var options = mvcJson.Value.JsonSerializerOptions;
            var query = System.Text.Json.JsonSerializer.Deserialize<HybridSearchRequest>(
                System.Text.Json.JsonSerializer.Serialize(item, item.GetType(), options), options)!;
            query.EmbeddingField = field;
            try
            {
                return Merged(ctx, dataSetName, matcher, query, kind.Value, stats);
            }
            catch (UnknownFilterException ex) { return (null, ApiProblems.UnknownFilter(ex.Message), null); }
            catch (InvalidFilterExpressionException ex) { return (null, ApiProblems.InvalidFilterExpression(ex.Expression, ex.Errors), null); }
            catch (Exception ex) when (ex is UnknownEmbeddingFieldException or ArgumentException or InvalidOperationException)
            {
                return (null, ApiProblems.InvalidArgument(ex.Message), null);
            }
        }

        /// <summary>The Embeddable field a request means: the one it names, else the dataset's only
        /// one. Null, with the problem, when the dataset has none, or several and none is named.</summary>
        private static string? EmbeddingFieldOf(IServerSearchEngine matcher, string? named, out ObjectResult? problem)
        {
            problem = null;
            if (!string.IsNullOrEmpty(named)) return named;
            var fields = IndxServer.Storage.PersistedEngine.Concrete(matcher)?.EmbeddingFields.Keys.ToArray() ?? [];
            if (fields.Length == 1) return fields[0];
            problem = ApiProblems.InvalidArgument(fields.Length == 0
                ? "The dataset has no Embeddable field."
                : $"embeddingField is required: the dataset has {fields.Length} ({string.Join(", ", fields)}).");
            return null;
        }

        /// <summary>The most groups one <see cref="GroupedSearch"/> takes.</summary>
        public const int MaxGroupsPerCall = MaxSearchesPerCall;

        /// <summary>
        /// One text, answered in named sections: a search box's products, brands, articles and pages
        /// in one call, each section with its own filter (ANDed with the search's), rows and count
        /// (12 Nov 2026: one search per keystroke instead of several). A section may count
        /// by another filter than it lists (<c>countFilter</c>: list the ones in stock, count them
        /// all), and take its own candidates, ranking and match. The answer is
        /// <c>{ "groups": { name: result }, "queryId" }</c>, each result as a single search's, a
        /// section that fails an error in its place.
        /// <para>One search in the statistics: the section marked <c>primary</c>, else the first,
        /// whose <c>queryId</c> (also the <c>Indx-Query-Id</c> header) a click in any section
        /// references. Each section is its own search in the engine, all of them searched in one call,
        /// at once on the free search slots (ISearchEngine.Search(Query[]), 12 Nov 2026); were the
        /// library to match once for them all,
        /// the request and answer would stay as they are.</para>
        /// </summary>
        [KeyAccess(ApiKeyLevel.Search)]
        [HttpPost(DataSetRoute + "/search/groups")]
        public ActionResult GroupedSearch(string teamName, string dataSetName, [FromBody] GroupedSearchRequest request)
        {
            var tStart = Stopwatch.GetTimestamp();
            var ctx = ResolveTeam(teamName, out var error);
            var tTeam = Stopwatch.GetTimestamp();
            if (ctx == null) return error!;
            if (request?.Groups is not { Length: > 0 } groups)
                return ApiProblems.InvalidArgument("The search needs one or more groups.");
            if (groups.Length > MaxGroupsPerCall)
                return ApiProblems.InvalidArgument($"{groups.Length} groups; one search takes at most {MaxGroupsPerCall}.");
            if (groups.Any(g => g == null || string.IsNullOrWhiteSpace(g.Name)))
                return ApiProblems.InvalidArgument("Every group needs a name.");
            if (groups.GroupBy(g => g.Name, StringComparer.Ordinal).FirstOrDefault(n => n.Count() > 1) is { } twice)
                return ApiProblems.InvalidArgument($"Two groups are named '{twice.Key}'; a name answers one group.");
            if (groups.Count(g => g.Primary) > 1)
                return ApiProblems.InvalidArgument("Only one group can be primary: the one that is the visitor's search.");
            if (groups.FirstOrDefault(g => g.Rows < 0) is { } negative)
                return ApiProblems.InvalidArgument($"Group '{negative.Name}' asks for {negative.Rows} rows.");
            var matcher = IndxServerInternalApi.Manager.ResolveEngine(dataSetName, ctx.OwnerKey);
            if (matcher == null)
                return ApiProblems.DatasetNotFound(dataSetName);
            if (RequireState(matcher, "Search", SystemState.Ready) is { } stateError)
                return stateError;
            var tDataset = Stopwatch.GetTimestamp();

            var primary = groups.FirstOrDefault(g => g.Primary) ?? groups[0];
            string? queryId = null;
            // Each group's search, then each count by its own filter: the same search, one row,
            // nothing recorded. All searched by the engine in one call.
            var listed = groups.Select(group => GroupQuery(request, group, group.Filter, group.Rows)).ToArray();
            var counting = groups.Select(group =>
            {
                if (group.CountFilter == null) return null;
                var count = GroupQuery(request, group, group.CountFilter, 1);
                count.IncludeDocuments = false;
                // Facets cost and are thrown away here, but an empty text is answered through
                // them: off, a
                // browse would count nothing.
                if (!string.IsNullOrWhiteSpace(count.Text)) count.EnableFacets = false;
                return count;
            }).ToArray();
            var outcomes = RunSearches(ctx, dataSetName,
                [.. listed.Select((query, i) => ((QueryProxy?)query, groups[i] == primary ? SearchStats.FromQueryString : SearchStats.NotRecorded)),
                 .. counting.Select(query => ((QueryProxy?)query, SearchStats.NotRecorded))], out long searching);
            int searches = listed.Length + counting.Count(c => c != null);
            var answers = new System.Text.Json.Nodes.JsonObject();
            for (int i = 0; i < groups.Length; i++)
            {
                var group = groups[i];
                var outcome = outcomes[i]!;
                if (outcome.Problem != null)
                {
                    answers[group.Name] = ErrorOf(outcome.Problem);
                    continue;
                }
                if (group == primary) queryId = outcome.QueryId;
                var answer = Answer(ctx, dataSetName, matcher, listed[i], outcome with { QueryId = null });
                if (outcomes[groups.Length + i] is { } counted)
                {
                    if (counted.Problem != null)
                    {
                        answers[group.Name] = ErrorOf(counted.Problem);
                        continue;
                    }
                    answer["count"] = counted.Result!.Count;
                }
                answers[group.Name] = answer;
            }
            if (queryId != null)
                Response.Headers["Indx-Query-Id"] = queryId;
            ServerTiming(tStart, tTeam, tDataset, searching, searches);
            var body = new System.Text.Json.Nodes.JsonObject { ["groups"] = answers };
            if (queryId != null) body["queryId"] = queryId;
            return Ok(body);
        }

        /// <summary>The most values one <see cref="FacetValueSearch"/> answers: InstantSearch's
        /// <c>maxFacetHits</c> goes to 100.</summary>
        public const int MaxFacetValueRows = 100;

        /// <summary>
        /// Searches the values of a facetable field, for a long facet's own search field ("Search
        /// actors…", InstantSearch's searchable refinement list): the values that match what was typed,
        /// with Indx's matching (typos, word starts, whole words anywhere in a value), each with how
        /// many records hold it, the most first (FacetValueIndex, 14 Nov 2026). With <c>search</c>
        /// the counts are of that search's records, as its facet would count them, and a value it
        /// holds none of is left out; a field ticked in its <c>facetSelections</c> is counted without
        /// its own ticks, as InstantSearch asks. Answers <c>{ values: [{ value, count }], exhaustive }</c>;
        /// the counts are exact. Nothing goes into the statistics.
        /// </summary>
        [KeyAccess(ApiKeyLevel.Search)]
        [HttpPost(DataSetRoute + "/facets/{field}/search")]
        public ActionResult FacetValueSearch(string teamName, string dataSetName, string field, [FromBody] FacetValueSearchRequest request)
        {
            var tStart = Stopwatch.GetTimestamp();
            var ctx = ResolveTeam(teamName, out var error);
            var tTeam = Stopwatch.GetTimestamp();
            if (ctx == null) return error!;
            if (request == null) return ApiProblems.InvalidArgument("The body is required.");
            if (request.Rows is < 1 or > MaxFacetValueRows)
                return ApiProblems.InvalidArgument($"rows is from 1 to {MaxFacetValueRows}.");
            var matcher = IndxServerInternalApi.Manager.ResolveEngine(dataSetName, ctx.OwnerKey);
            if (matcher == null) return ApiProblems.DatasetNotFound(dataSetName);
            if (RequireState(matcher, "Search", SystemState.Ready) is { } stateError) return stateError;
            if (matcher.DocumentFields?.GetField(field) is not { Facetable: true })
                return ApiProblems.InvalidArgument($"'{field}' is not a facetable field of this dataset.");
            if (request.Values is { Length: > FacetValueIndex.AmongLimit })
                return ApiProblems.InvalidArgument($"values holds at most {FacetValueIndex.AmongLimit}.");
            var tDataset = Stopwatch.GetTimestamp();

            // The counts: the facet over the visitor's search, or over every record. Over every record
            // it is the engine's own empty search, which the engine caches and clears on any change;
            // the counts made from its answer are kept with that answer, so a keystroke costs no
            // counting and a change in the data reaches the counts at once (14 Nov 2026).
            Dictionary<string, int> counts;
            long searchedAt;
            if (request.Search == null)
            {
                var facet = IndxServerInternalApi.Manager.Search(
                    new QueryProxy { Text = "", EnableFacets = true, FacetFields = [field], FacetValueLimit = 0, MaxNumberOfRecordsToReturn = 0 },
                    dataSetName, ctx.OwnerKey).Facets?.GetValueOrDefault(field) ?? [];
                counts = CountsOf(facet);
                searchedAt = Stopwatch.GetTimestamp();
            }
            else
            {
                var options = mvcJson.Value.JsonSerializerOptions;
                var counting = JsonSerializer.Deserialize<ServerQueryProxy>(JsonSerializer.Serialize(request.Search, options), options)!;
                counting.EnableFacets = true;
                counting.FacetFields = [field];
                counting.FacetValueLimit = 0;
                counting.MaxNumberOfRecordsToReturn = 0;
                counting.IncludeDocuments = false;
                var outcome = RunSearch(ctx, dataSetName, matcher, counting, SearchStats.NotRecorded);
                if (outcome.Problem != null) return outcome.Problem;
                counts = CountsOf(outcome.Result?.Facets?.GetValueOrDefault(field) ?? []);
                searchedAt = outcome.SearchedAt;
            }

            IEnumerable<KeyValuePair<string, int>> values;
            IReadOnlyList<string> found = [];
            bool fallback = false;
            var text = request.Text?.Trim() ?? "";
            // Every value of the field with its count over every record: the engine's cached empty
            // search, a new answer only when the data changed (FacetValueIndex keeps in step by it).
            KeyValuePair<string, int>[] All() => IndxServerInternalApi.Manager.Search(
                    new QueryProxy { Text = "", EnableFacets = true, FacetFields = [field], FacetValueLimit = 0, MaxNumberOfRecordsToReturn = 0 },
                    dataSetName, ctx.OwnerKey).Facets?.GetValueOrDefault(field) ?? [];
            if (text.Length == 0)
            {
                values = counts.OrderByDescending(v => v.Value);
                // The panel asks with no text when its field gets the focus: the micro-index is built
                // then, not on the first letter typed (0.7 s for 89 367 actors).
                _ = Task.Run(() => facetValues.Warm(ctx.OwnerKey, dataSetName, matcher, field, All));
            }
            else
            {
                // Among the values the caller names (a panel's own, whose counts it holds), or those a
                // visitor's search holds when they are few; else the whole field, and the values the
                // search does not hold dropped.
                var among = request.Values ?? (request.Search != null && counts.Count <= FacetValueIndex.AmongLimit ? counts.Keys.ToArray() : null);
                (found, fallback) = among != null
                    ? facetValues.FindAmong(ctx.OwnerKey, dataSetName, field, among, text)
                    : facetValues.Find(ctx.OwnerKey, dataSetName, matcher, field, text, All);
                values = found.Where(counts.ContainsKey).Select(v => new KeyValuePair<string, int>(v, counts[v]));
                // The match decides which values, the count their order: "jackson" gives Samuel L.
                // Jackson (111 films) before Jackson Yee (5), whose name merely starts with it. Not when
                // no value held every word: then the closest first, as the micro-index ordered them.
                if (!fallback) values = values.OrderByDescending(v => v.Value);
            }
            var answer = values.Take(request.Rows)
                .Select(v => new { value = v.Key, count = v.Value }).ToList();
            ServerTiming(tStart, tTeam, tDataset, searchedAt);
            return Ok(new { values = answer, fallback, exhaustive = true });
        }

        /// <summary>A facet's counts by value, kept with the facet array the engine answered: the same
        /// array (the engine's cached empty search) gives the same counts without making them again,
        /// and a new array, after any change to the data, makes new ones.</summary>
        private static Dictionary<string, int> CountsOf(KeyValuePair<string, int>[] facet) =>
            FacetCounts.GetValue(facet, f =>
            {
                var counts = new Dictionary<string, int>(f.Length, StringComparer.Ordinal);
                foreach (var (value, count) in f)
                    if (count > 0 && value is not ("null" or "")) counts[value] = count;
                return counts;
            });

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<KeyValuePair<string, int>[], Dictionary<string, int>> FacetCounts = new();

        /// <summary>A group's search: the request's, its filter ANDed with <paramref name="filter"/>,
        /// <paramref name="rows"/> rows, and the group's own candidates, ranking and match where it
        /// gives them. A copy, so one group's settings never reach the next.</summary>
        private ServerQueryProxy GroupQuery(GroupedSearchRequest request, SearchGroup group, string? filter, int rows)
        {
            var options = mvcJson.Value.JsonSerializerOptions;
            var query = JsonSerializer.Deserialize<ServerQueryProxy>(JsonSerializer.Serialize<ServerQueryProxy>(request, options), options)!;
            query.MaxNumberOfRecordsToReturn = rows;
            query.FilterExpression = (query.FilterExpression, filter) switch
            {
                ({ Length: > 0 } a, { Length: > 0 } b) => $"({a}) AND ({b})",
                (_, { Length: > 0 } b) => b,
                var (a, _) => a,
            };
            if (group.Candidates != null) query.Candidates = group.Candidates;
            if (group.Ranking != null) query.Ranking = group.Ranking;
            if (group.Match != null) query.Match = group.Match;
            return query;
        }

        /// <summary>One search's answer in a list: the result, its records' JSON when asked for, the
        /// cold storage they hold, and its <c>queryId</c>.</summary>
        private System.Text.Json.Nodes.JsonObject Answer(TeamContext ctx, string dataSetName, IServerSearchEngine matcher,
            ServerQueryProxy query, SearchOutcome outcome)
        {
            var answer = WithCold(query.IncludeDocuments ? WithDocuments(outcome.Result!, matcher, query.IncludeFields) : ToNode(outcome.Result!),
                ColdOf(ctx, dataSetName, outcome.Result!));
            if (outcome.QueryId != null) answer["queryId"] = outcome.QueryId;
            return answer;
        }

        /// <summary>What one search came to: its result, or the problem a single search answers
        /// with; the refocus, the parameters the dataset decided and the query id, which a single
        /// search sends as headers.</summary>
        private sealed record SearchOutcome(Indx.Api.Result? Result, ObjectResult? Problem, RefocusOutcome Refocused,
            IReadOnlyList<string> FromDataset, string? QueryId, long SearchedAt);

        /// <summary>How a search goes into the statistics: recorded or not at all, and whether it
        /// counts, its source and its session where the search says so itself (null: the query
        /// string's <c>?count=</c>, <c>?source=</c>, <c>?session=</c>).</summary>
        private sealed record SearchStats(bool Record, bool? Count = null, string? Source = null, string? Session = null, string? Actor = null)
        {
            public static readonly SearchStats FromQueryString = new(true);
            public static readonly SearchStats NotRecorded = new(false);
        }

        /// <summary>One search as the search route runs it, for <see cref="Search"/>,
        /// <see cref="MultiSearch"/> and <see cref="GroupedSearch"/> alike: one way in, so they cannot drift.</summary>
        private SearchOutcome RunSearch(TeamContext ctx, string dataSetName, IServerSearchEngine matcher, QueryProxy query, SearchStats stats)
        {
            // When the search was asked for, not when it finished: a short text can take longer than
            // the keystroke after it, and the keystroke rule reads the session's searches in order.
            long askedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (Objection(query) is { } objection)
                return Failed(objection);
            IndxServerInternalApi.Searched searched;
            try
            {
                var res = IndxServerInternalApi.Manager.Search(query, dataSetName, ctx.OwnerKey, out var filterKey, RefocusAsked());
                searched = new(res, filterKey, null);
            }
            catch (Exception ex) when (ex is UnknownFilterException or InvalidFilterExpressionException or ArgumentException)
            {
                searched = new(null, null, ex);
            }
            return Finish(ctx, dataSetName, query, stats, askedAt, searched);
        }

        /// <summary>?refocus=true: a search no record holds every word of comes back in BM25F's
        /// order (Services.Refocusing); intrface asks while the judge reads a question or a
        /// description.</summary>
        private bool RefocusAsked() =>
            string.Equals(Request.Query["refocus"].FirstOrDefault()?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

        /// <summary>Why a search is refused before it runs, or null. The fields collapsed by come
        /// with the documents (12 Nov 2026): a record left out for its value must be seen to hold it.</summary>
        private static ObjectResult? Objection(QueryProxy query) =>
            query is ServerQueryProxy { IncludeFields: { Length: > 0 } include, CollapseBy: { Length: > 0 } collapse }
                && collapse.Except(include).ToList() is { Count: > 0 } missing
                ? ApiProblems.InvalidArgument($"includeFields must hold the fields of collapseBy; it lacks {string.Join(", ", missing)}.")
                : null;

        private static SearchOutcome Failed(ObjectResult problem) => new(null, problem, RefocusOutcome.None, [], null, 0);

        /// <summary>
        /// Several searches as the search route runs each, the engine searching them in one call
        /// (<see cref="IndxServerInternalApi.SearchMany"/>: at once on its free search slots): for
        /// <see cref="MultiSearch"/> and <see cref="GroupedSearch"/>. A null query is answered null,
        /// for the caller to say why. <paramref name="searching"/> is the time the engine took for
        /// them all.
        /// </summary>
        private SearchOutcome?[] RunSearches(TeamContext ctx, string dataSetName, (QueryProxy? Query, SearchStats Stats)[] searches, out long searching)
        {
            long askedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var outcomes = new SearchOutcome?[searches.Length];
            var proxies = new QueryProxy?[searches.Length];
            for (int i = 0; i < searches.Length; i++)
            {
                if (searches[i].Query is not { } query) continue;
                if (Objection(query) is { } objection) outcomes[i] = Failed(objection);
                else proxies[i] = query;
            }
            var before = Stopwatch.GetTimestamp();
            var searched = IndxServerInternalApi.Manager.SearchMany(proxies, dataSetName, ctx.OwnerKey, RefocusAsked());
            searching = Stopwatch.GetTimestamp() - before;
            for (int i = 0; i < searches.Length; i++)
                if (proxies[i] is { } query)
                    outcomes[i] = Finish(ctx, dataSetName, query, searches[i].Stats, askedAt, searched[i]);
            return outcomes;
        }

        /// <summary>What follows a search, for one or several: its problem when it was refused, the
        /// refocus, the parameters the dataset decided, and the statistics.</summary>
        private SearchOutcome Finish(TeamContext ctx, string dataSetName, QueryProxy query, SearchStats stats, long askedAt,
            IndxServerInternalApi.Searched searched)
        {
            switch (searched.Error)
            {
                case UnknownFilterException ex: return Failed(ApiProblems.UnknownFilter(ex.Message));
                case InvalidFilterExpressionException ex: return Failed(ApiProblems.InvalidFilterExpression(ex.Expression, ex.Errors));
                // A sort naming a field the dataset lacks, or both a field and a position, is an
                // ArgumentException from the request's own reading (SortOf). PrepareSorting throws one
                // ("invalid type") for a sort field whose type
                // is not one it can compare. Reaching it takes a field that is Sortable and untyped, which
                // the Field setters now refuse and Deserialize strips, and Search drops a field sort that is
                // not Sortable before sorting runs - so this is a guard, not a live path. It is here
                // because the cost of being wrong is asymmetric: a caller mistake logged as our incident
                // costs us an alert and tells them nothing. Same mapping fields/configuration already uses.
                case ArgumentException ex: return Failed(ApiProblems.InvalidArgument(ex.Message));
            }
            var res = searched.Result!;
            var resolvedFilterKey = searched.FilterKey;
            {
                var refocused = Refocusing.OutcomeOf(res);
                var tSearch = Stopwatch.GetTimestamp();
                var fromDataset = QueryParameterResolution.Resolve(query,
                    queryParameters.Load(ctx.OwnerKey, dataSetName)).FromDataset;
                string? minted = null;
                // The search event is logged server-side - that is what makes the zero-hit list
                // exist at all - and the minted queryId is what select/convert events reference.
                // Cost on this path is a struct and a queue append (measured); the query's optional
                // subject gives per-subject history.
                if (statistics.Enabled && stats.Record)
                {
                    var queryId = Guid.NewGuid().ToString("N");
                    minted = queryId;
                    var subject = query.Subject;
                    // ?session= is any per-page-load random id. It identifies no one; it lets the
                    // rollup see that "o", "os", "osl", "oslo" were one visitor typing one search.
                    var session = stats.Session ?? Request.Query["session"].FirstOrDefault();
                    // ?typed= is what the visitor typed when the page searched something else for
                    // it (the Ask phrases taken off a question): the keystroke rule follows the
                    // typing, which the searched text jumps out of as the phrases start to match.
                    var typed = Request.Query["typed"].FirstOrDefault();
                    // ?source=<name> names the surface the search came from: a search box, an app,
                    // an agent. ?count=false says it is not a visitor's search - an agent looking at
                    // what a query returns, a monitor, a test - so it is stored but left out of
                    // every aggregate, as the console's preview is, and whoever reads the statistics
                    // does not read their own probes back. Two facts, two parameters: until Oct 2026
                    // one ?probe= did both, and a surface that should count could not be named.
                    // A caller can only hide its own searches.
                    var source = StatisticsService.CleanSource(stats.Source ?? Request.Query["source"].FirstOrDefault());
                    // ?locale=<tag> is the language the page was in, as the storefront reports it
                    // (intrface sends the document's lang, else the browser's). Without it, the
                    // browser's own preference from Accept-Language, which a storefront calling from
                    // the visitor's browser sends for free; a server calling on the visitor's behalf
                    // sends its own or none, and then ?locale= is the way. Which languages people
                    // search in, not where they are: nothing here reads an address.
                    var locale = StatisticsService.CleanLocale(Request.Query["locale"].FirstOrDefault())
                                 ?? StatisticsService.CleanLocale(StatisticsService.FirstAcceptLanguage(Request.Headers.AcceptLanguage));
                    bool counted = stats.Count ?? !string.Equals(Request.Query["count"].FirstOrDefault()?.Trim(), "false",
                        StringComparison.OrdinalIgnoreCase);
                    // The header is minted either way, so a client can always read one; a click
                    // that references an unrecorded search is accepted as an orphan and still
                    // counts on the document.
                    var filterKey = statistics.FilterKeyToRecord(resolvedFilterKey, ctx.OwnerKey, dataSetName);
                    // ?pickField=&pickValue=&pickText=&pickFallback=true: this search is the one a tick
                    // made, of a value found by typing into its facet's own search field (intrface's
                    // ValueFilterPanel). Only with the filter recorded: the pick is a step of it.
                    var pick = filterKey == null ? null : StatisticsService.CleanPick(
                        Request.Query["pickField"].FirstOrDefault(), Request.Query["pickValue"].FirstOrDefault(),
                        Request.Query["pickText"].FirstOrDefault(), Request.Query["pickFallback"].FirstOrDefault());
                    if (StatisticsService.ShouldRecord(query, filterKey, res))
                        statistics.Writer!.RecordSearch(new SearchEventRow(
                            queryId, ctx.OwnerKey, dataSetName, query.Text ?? string.Empty,
                            // The resolved filter's serialized key: it resolved, or the search
                            // above would have thrown.
                            filterKey,
                            res.Records?.Length ?? 0, string.IsNullOrWhiteSpace(subject) ? null : subject,
                            askedAt,
                            Session: string.IsNullOrWhiteSpace(session) ? null : session,
                            Source: source, Counted: counted,
                            Covered: StatisticsService.CoverageConfirmed(query, res),
                            Typed: string.IsNullOrWhiteSpace(typed) ? null : typed.Length > 1000 ? typed[..1000] : typed,
                            Locale: locale,
                            PickField: pick?.Field, PickValue: pick?.Value, PickText: pick?.Text, PickFallback: pick?.Fallback,
                            // ?actor=agent: an AI agent's search, as the caller marks it (25 Nov 2026,
                            // opt-in: a caller that sends nothing leaves it a person's).
                            Agent: string.Equals((stats.Actor ?? Request.Query["actor"].FirstOrDefault())?.Trim(), "agent",
                                StringComparison.OrdinalIgnoreCase)));
                }
                return new SearchOutcome(res, null, refocused, fromDataset, minted, tSearch);
            }
        }

        /// <summary>The result as the response writes it, with the records' JSON in
        /// <c>documents</c>, in the order of <c>records</c>: each an object, null for a record gone
        /// since the search. With <paramref name="fields"/>, each record with those top-level fields
        /// only: a display card and an id rather than the long text and the filter fields.</summary>
        private System.Text.Json.Nodes.JsonObject WithDocuments(Indx.Api.Result result, IServerSearchEngine engine, string[]? fields)
        {
            var node = ToNode(result);
            node["documents"] = DocumentsOf(engine.GetJsonDataOfKeys(result.Records ?? []), fields);
            return node;
        }

        /// <summary>Records' JSON as <c>documents</c> writes them: each an object, null for a record
        /// gone; with <paramref name="fields"/>, those top-level fields only.</summary>
        private static System.Text.Json.Nodes.JsonArray DocumentsOf(string[] jsons, string[]? fields)
        {
            var kept = fields is { Length: > 0 } ? new HashSet<string>(fields, StringComparer.Ordinal) : null;
            var documents = new System.Text.Json.Nodes.JsonArray();
            foreach (var json in jsons)
            {
                var document = string.IsNullOrEmpty(json) ? null : System.Text.Json.Nodes.JsonNode.Parse(json);
                if (kept != null && document is System.Text.Json.Nodes.JsonObject whole)
                {
                    var only = new System.Text.Json.Nodes.JsonObject();
                    foreach (var name in whole.Select(p => p.Key).Where(kept.Contains).ToList())
                    {
                        var value = whole[name];
                        whole.Remove(name);
                        only[name] = value;
                    }
                    document = only;
                }
                documents.Add(document);
            }
            return documents;
        }

        /// <summary>Which of the result's records hold cold storage the caller may read, by key, from
        /// the store's memory, as <see cref="ColdValues.AccessFor"/> lets the caller.</summary>
        private Dictionary<long, string[]> ColdOf(TeamContext ctx, string dataSetName, Indx.Api.Result result) =>
            ColdOf(ctx, dataSetName, [.. (result.Records ?? []).Select(r => r.DocumentKey)]);

        /// <summary>As above, for records named by their keys.</summary>
        private Dictionary<long, string[]> ColdOf(TeamContext ctx, string dataSetName, IReadOnlyList<long> keys)
        {
            if (IndxServerInternalApi.Manager.Cold is not { } store || keys.Count == 0) return [];
            if (ColdValues.AccessFor(ApiKeyScope.For(HttpContext), ctx.Role) is not { } access) return [];
            return store.NamesOf(ctx.OwnerKey, dataSetName, keys, access);
        }

        /// <summary>The answer with <c>cold</c>, the names each record holds by its key, where any does.</summary>
        private static System.Text.Json.Nodes.JsonObject WithCold(System.Text.Json.Nodes.JsonObject node, Dictionary<long, string[]> cold)
        {
            if (cold.Count == 0) return node;
            var map = new System.Text.Json.Nodes.JsonObject();
            foreach (var (key, names) in cold)
                map[key.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new System.Text.Json.Nodes.JsonArray(names.Select(n => (System.Text.Json.Nodes.JsonNode?)n).ToArray());
            node["cold"] = map;
            return node;
        }

        /// <summary>The result as the response writes it (MVC's own JSON options), as a node.</summary>
        private System.Text.Json.Nodes.JsonObject ToNode(Indx.Api.Result result) =>
            System.Text.Json.JsonSerializer.SerializeToNode(result, result.GetType(), mvcJson.Value.JsonSerializerOptions)!.AsObject();

        /// <summary>A failed search in a multi-search's list: the status and the problem a single
        /// search would have answered with.</summary>
        private System.Text.Json.Nodes.JsonObject ErrorOf(ObjectResult problem) => new()
        {
            ["error"] = System.Text.Json.JsonSerializer.SerializeToNode(problem.Value, mvcJson.Value.JsonSerializerOptions),
            ["status"] = problem.StatusCode,
        };

        /// <summary>
        /// Searches a single embedding field using approximate nearest-neighbour search.
        /// </summary>
        [KeyAccess(ApiKeyLevel.Search)]
        [HttpPost(DataSetRoute + "/search/vector")]
        public ActionResult<Indx.Http.EmbeddingResultEntry[]> VectorSearch(
            string teamName, string dataSetName, [FromBody] Indx.Http.VectorQueryProxy query)
        {
            var ctx = ResolveTeam(teamName, out var error);
            if (ctx == null) return error!;
            if (query?.Vector == null || query.Vector.Length == 0)
                return ApiProblems.InvalidArgument("Vector must be a non-empty float array");
            if (string.IsNullOrEmpty(query.FieldName))
                return ApiProblems.InvalidArgument("FieldName is required");
            if (query.SearchWidth is < 0 or > Indx.Embeddings.IEmbeddingIndex.MaxSearchWidth)
                return ApiProblems.InvalidArgument($"searchWidth is 0 (the default, 50) or from 1 to {Indx.Embeddings.IEmbeddingIndex.MaxSearchWidth}");
            var matcher = IndxServerInternalApi.Manager.ResolveEngine(dataSetName, ctx.OwnerKey);
            if (matcher == null)
                return ApiProblems.DatasetNotFound(dataSetName);
            if (RequireState(matcher, "VectorSearch", SystemState.Ready) is { } stateError)
                return stateError;
            try
            {
                return IndxServerInternalApi.Manager.VectorSearch(query, dataSetName, ctx.OwnerKey);
            }
            catch (UnknownFilterException ex)
            {
                return ApiProblems.UnknownFilter(ex.Message);
            }
            catch (InvalidFilterExpressionException ex)
            {
                return ApiProblems.InvalidFilterExpression(ex.Expression, ex.Errors);
            }
            catch (UnknownEmbeddingFieldException ex)
            {
                return ApiProblems.InvalidArgument(ex.Message);
            }
            catch (ArgumentException ex)
            {
                // Wrong vector length for this field's index — the message names both lengths.
                return ApiProblems.InvalidArgument(ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                // The field is embeddable but its index was never built: no document carried a
                // vector for it. A caller mistake, not a server fault.
                return ApiProblems.InvalidArgument(ex.Message);
            }
        }

        /// <summary>
        /// Experimental: the records that look most like one record, from the catalogue alone: its
        /// most distinctive words, searched with BM25F, and the Facetable values it shares, a rare
        /// value counting more. For "more of this" on a hit, or alternatives on a product page: the
        /// same names, series and makers (for the same feeling, <c>similar</c>). The record itself is
        /// never returned; <c>words</c> says which of its words were searched and
        /// <c>valueFields</c> which fields' values counted.
        /// <para>Answered as <c>similar</c> answers: <c>records</c> (key and a score from 0 to 1),
        /// <c>documents</c>, and a <c>queryId</c> (also the <c>Indx-Query-Id</c> header) to send with
        /// a select or conversion of a record opened from the list. The list is recorded in the
        /// statistics with the record it was for, as a search is (<c>?session=</c>, <c>?source=</c>,
        /// <c>?count=false</c>).</para>
        /// </summary>
        [KeyAccess(ApiKeyLevel.Search)]
        [HttpPost(DataSetRoute + "/more-like-this")]
        public ActionResult MoreLikeThis(string teamName, string dataSetName, [FromBody] MoreLikeThisRequest request)
        {
            var ctx = ResolveTeam(teamName, out var error);
            if (ctx == null) return error!;
            if (request == null || string.IsNullOrEmpty(request.Key))
                return ApiProblems.InvalidArgument("key is required");
            var matcher = IndxServerInternalApi.Manager.ResolveEngine(dataSetName, ctx.OwnerKey);
            if (matcher == null)
                return ApiProblems.DatasetNotFound(dataSetName);
            if (RequireState(matcher, "MoreLikeThis", SystemState.Ready) is { } stateError)
                return stateError;
            MoreLikeThisResult result;
            try
            {
                Filter? filter = null;
                if (!string.IsNullOrWhiteSpace(request.FilterExpression))
                {
                    filter = matcher.CreateFilter(request.FilterExpression, out var errors);
                    if (filter == null)
                        return ApiProblems.InvalidFilterExpression(request.FilterExpression, errors);
                }
                var setup = new MoreLikeThisSetup
                {
                    Rows = Math.Clamp(request.Rows, 1, 100),
                    LastSearchText = request.LastSearchText,
                    Filter = filter,
                };
                if (request.TextWeight is float weight) setup.TextWeight = weight;
                result = matcher.MoreLikeThis(request.Key, setup);
            }
            catch (InvalidFilterExpressionException ex)
            {
                return ApiProblems.InvalidFilterExpression(ex.Expression, ex.Errors);
            }
            catch (ArgumentException ex)
            {
                return ApiProblems.InvalidArgument(ex.Message);
            }
            var records = (result.Records ?? []).Select(r => (r.DocumentKey, Key: (string?)matcher.GetKeyText(r.DocumentKey), Score: r.Score / 65535.0)).ToArray();
            var node = RelatedAnswer(ctx, dataSetName, matcher, "moreLikeThis", request.Key, request.Subject, records,
                request.IncludeDocuments, request.IncludeFields);
            node["words"] = new System.Text.Json.Nodes.JsonArray([.. result.Words.Select(w => (System.Text.Json.Nodes.JsonNode?)w)]);
            node["usedLastSearchText"] = result.UsedLastSearchText;
            node["valueFields"] = new System.Text.Json.Nodes.JsonArray([.. result.ValueFields.Select(f => (System.Text.Json.Nodes.JsonNode?)f)]);
            if (result.Reason != null) node["reason"] = System.Text.Json.JsonSerializer.SerializeToNode(result.Reason, mvcJson.Value.JsonSerializerOptions);
            return Ok(node);
        }

        /// <summary>
        /// Experimental: the records nearest to one record by meaning, its own stored vector searched
        /// in an Embeddable field, the record itself left out. For "you might also like": the same
        /// feeling, not the same names (for those, <c>more-like-this</c>). No embedding is made, so it
        /// costs a vector search. <c>embeddingField</c> may be left out when the dataset has one.
        /// Answered and recorded as <c>more-like-this</c> is, the score the cosine similarity.
        /// </summary>
        [KeyAccess(ApiKeyLevel.Search)]
        [HttpPost(DataSetRoute + "/similar")]
        public ActionResult Similar(string teamName, string dataSetName, [FromBody] SimilarRequest request)
        {
            var ctx = ResolveTeam(teamName, out var error);
            if (ctx == null) return error!;
            if (request == null || string.IsNullOrEmpty(request.Key))
                return ApiProblems.InvalidArgument("key is required");
            var matcher = IndxServerInternalApi.Manager.ResolveEngine(dataSetName, ctx.OwnerKey);
            if (matcher == null)
                return ApiProblems.DatasetNotFound(dataSetName);
            if (RequireState(matcher, "Similar", SystemState.Ready) is { } stateError)
                return stateError;

            if (EmbeddingFieldOf(matcher, request.EmbeddingField, out var fieldProblem) is not { } field)
                return fieldProblem!;
            var json = matcher.GetJsonDataOfKey(request.Key);
            if (string.IsNullOrEmpty(json))
                return ApiProblems.InvalidArgument($"No record has the key '{request.Key}'.");
            if (VectorIn(json, field) is not { Length: > 0 } vector)
                return ApiProblems.InvalidArgument($"The record '{request.Key}' has no vector in '{field}'.");

            int rows = Math.Clamp(request.Rows, 1, 100);
            EmbeddingResultEntry[] nearest;
            try
            {
                nearest = IndxServerInternalApi.Manager.VectorSearch(new VectorQueryProxy
                {
                    FieldName = field,
                    Vector = vector,
                    MaxResults = rows + 1,
                    FilterExpression = request.FilterExpression,
                }, dataSetName, ctx.OwnerKey);
            }
            catch (UnknownFilterException ex) { return ApiProblems.UnknownFilter(ex.Message); }
            catch (InvalidFilterExpressionException ex) { return ApiProblems.InvalidFilterExpression(ex.Expression, ex.Errors); }
            catch (Exception ex) when (ex is UnknownEmbeddingFieldException or ArgumentException or InvalidOperationException)
            {
                return ApiProblems.InvalidArgument(ex.Message);
            }

            var records = nearest.Where(n => n.Key != request.Key).Take(rows)
                .Select(n => (n.DocumentKey, Key: (string?)(n.Key ?? matcher.GetKeyText(n.DocumentKey)), Score: (double)n.Score)).ToArray();
            return Ok(RelatedAnswer(ctx, dataSetName, matcher, "similar", request.Key, request.Subject, records,
                request.IncludeDocuments, request.IncludeFields));
        }

        /// <summary>The answer of a related list (<c>more-like-this</c>, <c>similar</c>): the records,
        /// their documents and the list's query id; the list recorded in the statistics with the
        /// record it was for, unless the caller said not to count it or statistics are off.</summary>
        private System.Text.Json.Nodes.JsonObject RelatedAnswer(TeamContext ctx, string dataSetName, IServerSearchEngine matcher,
            string kind, string key, string? subject, (long DocumentKey, string? Key, double Score)[] records,
            bool includeDocuments, string[]? includeFields)
        {
            var node = new System.Text.Json.Nodes.JsonObject
            {
                ["records"] = new System.Text.Json.Nodes.JsonArray([.. records.Select(r => (System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
                {
                    ["documentKey"] = r.DocumentKey,
                    ["key"] = r.Key,
                    ["score"] = Math.Round(r.Score, 6),
                })]),
            };
            if (includeDocuments)
                node["documents"] = DocumentsOf(matcher.GetJsonDataOfKeys([.. records.Select(r => r.DocumentKey)]), includeFields);

            var listId = Guid.NewGuid().ToString("N");
            node["queryId"] = listId;
            Response.Headers["Indx-Query-Id"] = listId;
            // An empty list too: a record with nothing to offer beside it is worth knowing.
            if (statistics.Enabled)
            {
                var session = Request.Query["session"].FirstOrDefault();
                bool counted = !string.Equals(Request.Query["count"].FirstOrDefault()?.Trim(), "false", StringComparison.OrdinalIgnoreCase);
                statistics.Writer!.RecordRelated(new RelatedEventRow(
                    listId, ctx.OwnerKey, dataSetName, kind, DocumentsController.KeyNumber(matcher, key),
                    string.Join(",", records.Select(r => r.DocumentKey)),
                    string.IsNullOrWhiteSpace(subject) ? null : subject,
                    string.IsNullOrWhiteSpace(session) ? null : session,
                    StatisticsService.CleanSource(Request.Query["source"].FirstOrDefault()),
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), counted));
            }
            return node;
        }

        /// <summary>The vector a record holds in a field, by its name or a dotted path; null when the
        /// record has none there or it is not an array of numbers.</summary>
        private static float[]? VectorIn(string json, string field)
        {
            System.Text.Json.Nodes.JsonNode? node = System.Text.Json.Nodes.JsonNode.Parse(json);
            if (node is System.Text.Json.Nodes.JsonObject whole && whole.ContainsKey(field))
                node = whole[field];
            else
                foreach (var part in field.Split('.'))
                    node = node is System.Text.Json.Nodes.JsonObject o ? o[part] : null;
            if (node is not System.Text.Json.Nodes.JsonArray array) return null;
            var vector = new float[array.Count];
            for (int i = 0; i < array.Count; i++)
            {
                if (array[i] is not System.Text.Json.Nodes.JsonValue value || !value.TryGetValue(out double d)) return null;
                vector[i] = (float)d;
            }
            return vector;
        }

        /// <summary>
        /// The text search and the nearest by vector, merged. <c>merge</c> says how: <c>wordsFirst</c>
        /// (the records holding every word first, the nearest by vector below them; for search as you
        /// type) or <c>mixed</c> (rank fusion of BM25F alone and the vectors; for descriptions and
        /// questions), answered as <c>search</c> answers, with the records found by their vector
        /// alone marked <c>source: "Vector"</c>; or <c>weighted</c>, the default, the scores blended
        /// by <c>alpha</c>, answered as keys and scores, as this route always has.
        /// <para>The body is the search's own, with <c>embeddingField</c> and <c>vector</c>: the
        /// filter, the facet selections and ranges apply to both lists, the search's settings to the
        /// text, and <c>offset</c> pages through the merged list. The count and the facets are the
        /// records the text search counts, under either merge: the records only the vectors found are
        /// shown and not counted, as a search's fill below its counted records. A search with a sort, an empty text or no rows is the text search alone,
        /// and says so in <c>hybrid</c>.</para>
        /// </summary>
        [KeyAccess(ApiKeyLevel.Search)]
        [HttpPost(DataSetRoute + "/search/hybrid")]
        [ProducesResponseType(typeof(Indx.Api.Result), StatusCodes.Status200OK)]
        public ActionResult HybridSearch(string teamName, string dataSetName, [FromBody] HybridSearchRequest query)
        {
            var tStart = Stopwatch.GetTimestamp();
            var ctx = ResolveTeam(teamName, out var error);
            var tTeam = Stopwatch.GetTimestamp();
            if (ctx == null) return error!;
            if (query == null)
                return ApiProblems.InvalidArgument("Search query body is required");
            if (HybridMerge.Parse(query.Merge) is not { } kind)
                return ApiProblems.InvalidArgument($"merge is weighted, wordsFirst or mixed, not '{query.Merge}'.");
            if (query.Vector == null || query.Vector.Length == 0)
                return ApiProblems.InvalidArgument("Vector must be a non-empty float array");
            var matcher = IndxServerInternalApi.Manager.ResolveEngine(dataSetName, ctx.OwnerKey);
            if (matcher == null)
                return ApiProblems.DatasetNotFound(dataSetName);
            if (RequireState(matcher, "HybridSearch", SystemState.Ready) is { } stateError)
                return stateError;
            if (EmbeddingFieldOf(matcher, query.EmbeddingField, out var fieldProblem) is not { } field)
                return fieldProblem!;
            query.EmbeddingField = field;
            var tDataset = Stopwatch.GetTimestamp();
            try
            {
                if (kind == HybridMergeKind.Weighted)
                    return Ok(IndxServerInternalApi.Manager.HybridSearch(query.ToWeighted(), dataSetName, ctx.OwnerKey));
                return MergedSearch(ctx, dataSetName, matcher, query, kind, tStart, tTeam, tDataset);
            }
            catch (UnknownFilterException ex)
            {
                return ApiProblems.UnknownFilter(ex.Message);
            }
            catch (InvalidFilterExpressionException ex)
            {
                return ApiProblems.InvalidFilterExpression(ex.Expression, ex.Errors);
            }
            catch (UnknownEmbeddingFieldException ex)
            {
                return ApiProblems.InvalidArgument(ex.Message);
            }
            catch (ArgumentException ex)
            {
                // Wrong vector length for this field's index — the message names both lengths.
                return ApiProblems.InvalidArgument(ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                // The field is embeddable but its index was never built: no document carried a
                // vector for it. A caller mistake, not a server fault.
                return ApiProblems.InvalidArgument(ex.Message);
            }
        }

        /// <summary>
        /// <c>wordsFirst</c> and <c>mixed</c>: the text search as the search route runs it (to the
        /// depth of the page asked for, from the first record), the nearest by vector to the same
        /// depth under the same filter, the merge, and the page cut from it. The vector search runs
        /// before the search is recorded, so a vector the field cannot take is refused without a
        /// search in the statistics.
        /// </summary>
        private ActionResult MergedSearch(TeamContext ctx, string dataSetName, IServerSearchEngine matcher,
            HybridSearchRequest query, HybridMergeKind kind, long tStart, long tTeam, long tDataset)
        {
            var (node, problem, outcome) = Merged(ctx, dataSetName, matcher, query, kind, SearchStats.FromQueryString);
            if (problem != null) return problem;
            if (outcome!.FromDataset.Count > 0)
                Response.Headers[QueryParameterResolution.ResponseHeader] = string.Join(", ", outcome.FromDataset);
            if (outcome.QueryId != null)
                Response.Headers["Indx-Query-Id"] = outcome.QueryId;
            ServerTiming(tStart, tTeam, tDataset, outcome.SearchedAt);
            return Ok(node);
        }

        /// <summary>A merged hybrid search (words first or mixed), as <c>search/hybrid</c> and a hybrid
        /// search in <c>search/multi</c> run it: the answer, or the problem a single search answers
        /// with, and the text search's outcome (its query id, timing and the dataset's parameters).
        /// Recorded as <paramref name="stats"/> says.</summary>
        private (System.Text.Json.Nodes.JsonObject? Node, ObjectResult? Problem, SearchOutcome? Outcome) Merged(
            TeamContext ctx, string dataSetName, IServerSearchEngine matcher, HybridSearchRequest query, HybridMergeKind kind,
            SearchStats stats)
        {
            int rows = query.MaxNumberOfRecordsToReturn, offset = Math.Max(0, query.Offset);
            string? alone = rows <= 0 ? "no rows were asked for"
                : string.IsNullOrWhiteSpace(query.Text) ? "the text is empty"
                : query.Sort != null || !string.IsNullOrEmpty(query.SortBy) ? "a sort was asked for"
                : null;
            // The search that counts: the request's own, to the page's depth. Its count and facets are
            // the answer's under either merge; the records the vectors bring are shown, not counted, as
            // the records a search fills its page with below the counted ones. Mixed merges another
            // list, BM25F alone, whose count would be every record holding any word.
            var text = alone != null ? query : TextSearchOf(query, HybridMergeKind.WordsFirst, offset + rows);
            if (Objection(text) is { } objection) return (null, objection, null);

            long askedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            IndxServerInternalApi.Searched searched;
            Result? listed = null;
            try
            {
                var res = IndxServerInternalApi.Manager.Search(text, dataSetName, ctx.OwnerKey, out var filterKey, refocus: false);
                searched = new(res, filterKey, null);
                if (alone == null && kind == HybridMergeKind.Mixed)
                    listed = IndxServerInternalApi.Manager.Search(TextSearchOf(query, kind, offset + rows), dataSetName, ctx.OwnerKey, out _, refocus: false);
            }
            catch (Exception ex) when (ex is UnknownFilterException or InvalidFilterExpressionException or ArgumentException)
            {
                searched = new(null, null, ex);
            }
            if (searched.Error != null)
                return (null, Finish(ctx, dataSetName, text, stats, askedAt, searched).Problem!, null);

            EmbeddingResultEntry[] nearest = [];
            if (alone == null)
                nearest = IndxServerInternalApi.Manager.VectorSearch(new VectorQueryProxy
                {
                    FieldName = query.EmbeddingField,
                    Vector = query.Vector,
                    MaxResults = offset + rows,
                    Filter = query.Filter,
                    FilterParameters = query.FilterParameters,
                    FilterExpression = HybridMerge.VectorFilterExpression(query,
                        field => matcher.DocumentFields?.GetField(field)?.Type == System.Text.Json.JsonValueKind.Number),
                }, dataSetName, ctx.OwnerKey);

            var outcome = Finish(ctx, dataSetName, text, stats, askedAt, searched);
            if (outcome.Problem != null) return (null, outcome.Problem, null);
            var result = outcome.Result!;

            var node = ToNode(result);
            var list = listed ?? result;
            var listNode = listed != null ? ToNode(listed) : node;
            List<long> keys;
            if (alone != null)
                keys = [.. (result.Records ?? []).Select(r => r.DocumentKey)];
            else
                keys = [.. HybridMerge.Merge(kind, HybridMerge.TextOf(list), list.IsFallback,
                    [.. nearest.Select(n => n.DocumentKey)], offset + rows).Skip(offset).Take(rows)];

            // The text's records as it wrote them; a record only the vectors found, by its key.
            var textRecords = new Dictionary<long, System.Text.Json.Nodes.JsonNode>();
            var textMatches = new Dictionary<long, System.Text.Json.Nodes.JsonNode>();
            if (listNode["records"] is System.Text.Json.Nodes.JsonArray written)
                foreach (var r in written)
                    if (r?["documentKey"]?.GetValue<long>() is long k) textRecords.TryAdd(k, r);
            foreach (var reported in listed != null ? new[] { node, listNode } : [node])
                if (reported["matchReport"]?["matches"] is System.Text.Json.Nodes.JsonArray matches)
                    foreach (var m in matches)
                        if (m?["documentKey"]?.GetValue<long>() is long k) textMatches.TryAdd(k, m);
            var keyText = nearest.ToDictionary(n => n.DocumentKey, n => n.Key);
            int byVector = 0;
            var records = new System.Text.Json.Nodes.JsonArray();
            foreach (var k in keys)
            {
                if (textRecords.TryGetValue(k, out var r)) { records.Add(r.DeepClone()); continue; }
                byVector++;
                records.Add(new System.Text.Json.Nodes.JsonObject
                {
                    ["documentKey"] = k,
                    ["key"] = keyText.GetValueOrDefault(k) ?? matcher.GetKeyText(k),
                    ["score"] = 0,
                    ["source"] = "Vector",
                });
            }
            node["records"] = records;
            if (node["matchReport"] is System.Text.Json.Nodes.JsonObject report && report["matches"] is System.Text.Json.Nodes.JsonArray)
                report["matches"] = new System.Text.Json.Nodes.JsonArray([.. keys.Select(k =>
                    textMatches.TryGetValue(k, out var m) ? m.DeepClone()
                        : new System.Text.Json.Nodes.JsonObject { ["documentKey"] = k, ["words"] = new System.Text.Json.Nodes.JsonArray() })]);
            if (query.IncludeDocuments)
                node["documents"] = DocumentsOf(matcher.GetJsonDataOfKeys([.. keys]), query.IncludeFields);
            node["hybrid"] = new System.Text.Json.Nodes.JsonObject
            {
                ["merge"] = HybridMerge.NameOf(kind),
                ["byVector"] = byVector,
                ["textAlone"] = alone,
            };
            node = WithCold(node, ColdOf(ctx, dataSetName, keys));
            return (node, null, outcome);
        }

        /// <summary>The text search of a merged hybrid search: the request's own, from the first record
        /// to <paramref name="depth"/>; for <c>mixed</c> BM25F alone, not reranked, as the merge was
        /// measured with.</summary>
        private HybridSearchRequest TextSearchOf(HybridSearchRequest query, HybridMergeKind kind, int depth)
        {
            var options = mvcJson.Value.JsonSerializerOptions;
            var text = System.Text.Json.JsonSerializer.Deserialize<HybridSearchRequest>(
                System.Text.Json.JsonSerializer.Serialize(query, options), options)!;
            text.Offset = 0;
            text.MaxNumberOfRecordsToReturn = depth;
            if (kind == HybridMergeKind.Mixed)
            {
                text.Mode = SearchMode.Bm25f;
                text.Ranking ??= new RankingProxy();
                text.Ranking.Rerank = false;
            }
            return text;
        }
    }
}
