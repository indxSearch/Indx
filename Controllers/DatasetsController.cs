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
using System.Security.Claims;
using System.Text;
using System.Text.Json;

namespace IndxServer.Controllers
{
    /// <summary>
    /// Dataset lifecycle: create/open, analyze, load, replace, index, status, hibernate and wake, delete - and the dataset listings.
    /// Team scoping, authentication and the error contract are declared on
    /// <see cref="DatasetApiController"/>.
    /// </summary>
    public class DatasetsController(TeamContextResolver resolver, TeamService teams) : DatasetApiController(resolver)
    {
        /// <summary>
        /// As Analyze but handles a stream as input text.
        /// </summary>
        [UploadSizeLimit]
        [HttpPost(DataSetRoute + "/analyze")]
        public async Task<ActionResult<SystemStatus>> AnalyzeStreamAsync(string teamName, string dataSetName)
        {
            var ctx = ResolveTeam(teamName, out var error, write: true);
            if (ctx == null) return error!;
            HttpContext.Request.EnableBuffering();
            IndxServer.Storage.PersistedEngine? matcher;
            try { matcher = IndxServerInternalApi.Manager.FindSearchEngineForInit(dataSetName, ctx.OwnerKey); }
            catch (ShadowBusyException ex) { return ApiProblems.ShadowBusy(ex.Message); }
            if (matcher == null)
                return ApiProblems.DatasetNotFound(dataSetName);
            var state = matcher.Status;
            if (state.InvalidDataSetName)
                return ApiProblems.InvalidDatasetName(dataSetName);
            return AnalyzeInto(matcher, HttpContext.Request.Body, state,
                failed: (report, _) => ApiProblems.LoadFailed("Analyze failed - the request body is not parseable JSON.", report));
        }

        /// <summary>
        /// Init on the dataset's engine, for both forms of analyze: the stream and the text. A file
        /// that could not be read answers with where (the parser's report in the problem's
        /// extensions); one whose records were repaired answers 200 with the count in
        /// <see cref="ParseReport.RepairedRecordsHeader"/>, and the status it returns lists them.
        /// </summary>
        private ActionResult<SystemStatus> AnalyzeInto(IndxServer.Storage.PersistedEngine matcher, Stream json, SystemStatus state,
            Func<ParseReport, string, ObjectResult> failed)
        {
            var pm = new ProcessMonitor();
            matcher.Init(json, pm);
            pm.WaitForCompletion();
            var report = ParseReport.From(pm);
            if (!pm.Succeeded)
                return failed(report, pm.ErrorMessage);
            if (matcher.DocumentFields == null)
                return ApiProblems.OperationFailed("Analyze did not produce a field set.");
            if (matcher.Persistence == null)
                return ApiProblems.OperationFailed("The dataset has no storage attached, so the analyzed fields could not be saved.");
            matcher.Persistence.SaveDocumentFields(matcher.DocumentFields.GetSerialized());
            SayRepaired(report.RepairedRecords);
            return Ok(state);
        }

        /// <summary>The count of repaired records on a successful answer, when there were any.</summary>
        private void SayRepaired(int repairedRecords)
        {
            if (repairedRecords > 0)
                Response.Headers[ParseReport.RepairedRecordsHeader] = repairedRecords.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Analyze the fields of a string containing json. Since json may be invalid, which will cause
        /// a 400 error, it is sent as plain text.
        /// </summary>
        [UploadSizeLimit]
        [HttpPost(DataSetRoute + "/analyze/text")]
        public ActionResult<SystemStatus> AnalyzeString(string teamName, string dataSetName, [FromBody] string jsonData)
        {
            var ctx = ResolveTeam(teamName, out var error, write: true);
            if (ctx == null) return error!;
            if (string.IsNullOrEmpty(jsonData))
                return ApiProblems.InvalidArgument("null or empty jsonData argument");
            var state = IndxServerInternalApi.Manager.GetState(dataSetName, ctx.OwnerKey);
            if (state == null || state.InvalidDataSetName)
                return ApiProblems.InvalidDatasetName(dataSetName);
            IndxServer.Storage.PersistedEngine? matcher;
            try { matcher = IndxServerInternalApi.Manager.FindSearchEngineForInit(dataSetName, ctx.OwnerKey); }
            catch (ShadowBusyException ex) { return ApiProblems.ShadowBusy(ex.Message); }
            if (matcher == null)
                return ApiProblems.DatasetNotFound(dataSetName);
            // Through the engine's Init, as the stream form, not DocumentFields.Analyze(string):
            // that reads a file that does not parse whole by its first record alone, so a broken
            // record further on went unseen and its fields were missed, and it gives no place.
            using var json = new MemoryStream(Encoding.UTF8.GetBytes(jsonData));
            return AnalyzeInto(matcher, json, state,
                failed: (report, message) => ApiProblems.InvalidArgument(
                    string.IsNullOrEmpty(message) ? "The text is not parseable JSON." : message, report));
        }

        /// <summary>
        /// Creates the data set (201). Idempotent: an existing data set is left exactly as it is and
        /// answers 200.
        /// <para>
        /// There is no longer a <c>configuration</c> query parameter — there was one configuration to
        /// choose from, so choosing was theatre. Clients that still send <c>?configuration=400</c>
        /// (every published <c>@indxsearch/intrface</c> does) are unaffected: a query value that binds
        /// to nothing is ignored, which <c>UnknownQueryParameterTests</c> pins. Note the one
        /// behaviour change that comes with it — a garbage value used to be a validation 400 from
        /// enum binding and is now simply ignored, which is safe only because the value no longer
        /// reaches anything.
        /// </para>
        /// <para><paramref name="filterCacheMB"/> is how many megabytes the filters the dataset keeps
        /// between searches may take, 256 when not given and 0 for none. It is read when the dataset
        /// is created and kept with it; on one that exists it changes nothing. What they take is in
        /// the dataset's status (<c>filterCacheBytes</c>).</para>
        /// </summary>
        [KeyAccess(ApiKeyLevel.Search)]
        [HttpPut(DataSetRoute)]
        [ProducesResponseType(StatusCodes.Status201Created)]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public IActionResult CreateOrOpen(string teamName, string dataSetName, [FromQuery] int? filterCacheMB = null)
        {
            // Opening a dataset that exists changes nothing, so it needs only read access; creating
            // one needs write. Every published @indxsearch/intrface calls this PUT when a search box
            // starts, so requiring write here meant every intrface front-end had to ship an Editor
            // or Admin credential to the browser — and no Search or Read key could run one.
            var ctx = ResolveTeam(teamName, out var error);
            if (ctx == null) return error!;
            if (!FileNameValidity.IsValid(dataSetName))
                return ApiProblems.InvalidDatasetName(dataSetName);
            using var persistence = new Persistence(IndxServerInternalApi.SearchDbConnectionString, dataSetName, ctx.OwnerKey);
            if (persistence.DataSetExists())
                return Ok();
            if (ResolveTeam(teamName, out error, write: true) == null) return error!;
            // Still writes 400. The column is kept for the serialized configuration it will hold, and
            // until then ResolveConfiguration reads 400 as ConfigurationParameters.Default — so this
            // and that have to keep agreeing. ConfigurationResolutionTests asserts they do.
            if (filterCacheMB is < 0 or > IndxServerInternalApi.MostFilterCacheMB)
                return ApiProblems.InvalidArgument($"filterCacheMB must be 0 to {IndxServerInternalApi.MostFilterCacheMB}; it was {filterCacheMB}.");
            // Before the dataset exists, so that no request can make its engine without it.
            if (filterCacheMB is int megabytes)
                IndxServerInternalApi.Manager.SaveFilterCacheMB(dataSetName, ctx.OwnerKey, megabytes);
            persistence.CreateOrOpenDataSet(IndxServerInternalApi.DefaultConfigurationNumber);
            return StatusCode(StatusCodes.Status201Created);
        }

        /// <summary>
        /// DeleteDataSet, will delete the entire dataSet including all contained Documents.
        /// Requires team Admin. 409 datasetBusy while the dataset is already being deleted or
        /// moved to another team.
        /// </summary>
        [HttpDelete(DataSetRoute)]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        public IActionResult DeleteDataSet(string teamName, string dataSetName)
        {
            var ctx = ResolveTeam(teamName, out var error, admin: true);
            if (ctx == null) return error!;
            try
            {
                if (!IndxServerInternalApi.Manager.DeleteDataSet(dataSetName, ctx.OwnerKey))
                    return ApiProblems.DatasetNotFound(dataSetName);
            }
            catch (InvalidOperationException busy)
            {
                return ApiProblems.DatasetBusy(busy.Message);
            }
            return NoContent();
        }

        /// <summary>
        /// GetStatus will return the status of the dataSetName in the search engine.
        /// </summary>
        [KeyAccess(ApiKeyLevel.Search)]
        [HttpGet(DataSetRoute + "/status")]
        public ActionResult<ServerSystemStatus> GetStatus(string teamName, string dataSetName)
        {
            var ctx = ResolveTeam(teamName, out var error);
            if (ctx == null) return error!;
            var status = IndxServerInternalApi.Manager.GetServerStatus(dataSetName, ctx.OwnerKey);
            if (status == null)
                return ApiProblems.DatasetNotFound(dataSetName);
            return status;
        }

        /// <summary>
        /// Returns all datasets the current user can reach via team membership, across every team
        /// they belong to. Each entry carries the owning team name and the caller's role on it.
        /// </summary>
        [KeyAccess(ApiKeyLevel.Read, FiltersToKeyScope = true)]
        [HttpGet("me/datasets")]
        public async Task<ActionResult<DataSetListDto[]>> GetMyDataSets()
        {
            var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            var scope = ApiKeyScope.For(HttpContext);
            if (string.IsNullOrEmpty(userId) && scope?.IsTeamKey != true)
                return Unauthorized();

            // A scoped key sees only its own team, and only the datasets it names.
            var result = new List<DataSetListDto>();
            foreach (var (team, role) in await teams.GetTeamsForCallerAsync(userId, scope))
            {
                if (scope != null && !scope.AllowsTeam(team.Id)) continue;
                foreach (var name in IndxServerInternalApi.Manager.GetTeamDataSets(team.Id.ToString()))
                    if (scope == null || scope.AllowsDataset(name))
                        result.Add(new DataSetListDto(name, team.Name, role));
            }
            return result.ToArray();
        }

        /// <summary>
        /// Lists the datasets owned by a single team.
        /// </summary>
        [KeyAccess(ApiKeyLevel.Read)]
        [HttpGet("teams/{teamName}/datasets")]
        public ActionResult<string[]> GetTeamDataSets(string teamName)
        {
            var ctx = ResolveTeam(teamName, out var error);
            if (ctx == null) return error!;
            var scope = ApiKeyScope.For(HttpContext);
            return IndxServerInternalApi.Manager.GetTeamDataSets(ctx.OwnerKey)
                .Where(name => scope == null || scope.AllowsDataset(name))
                .ToArray();
        }

        /// <summary>
        /// IndexDataSet starts the index build and answers 202 with the status as it is then; the
        /// build goes on in the background. A Loaded dataset is indexed for the first time: poll
        /// GET status until <c>systemState</c> is Ready (a build that fails leaves the state it
        /// fell back to and <c>errorMessage</c>). A Ready dataset is rebuilt on a shadow engine
        /// and keeps serving meanwhile: poll until <c>shadowBuildInProgress</c> is false, then
        /// read <c>shadowBuildError</c>. Until Oct 2026 the request waited for the build.
        /// </summary>
        [HttpPost(DataSetRoute + "/index")]
        [ProducesResponseType(typeof(ServerSystemStatus), StatusCodes.Status202Accepted)]
        public IActionResult IndexDataSet(string teamName, string dataSetName)
        {
            var ctx = ResolveTeam(teamName, out var error, write: true);
            if (ctx == null) return error!;

            var matcher = IndxServerInternalApi.Manager.ResolveEngine(dataSetName, ctx.OwnerKey);
            if (matcher == null)
                return ApiProblems.DatasetNotFound(dataSetName);

            // First-time indexing needs Loaded; a Ready dataset is re-indexed via shadow-swap.
            // Created / Loading / Indexing / Error are not indexable here → 409.
            if (RequireState(matcher, "IndexDataSet", SystemState.Loaded, SystemState.Ready) is { } stateError)
                return stateError;

            if (matcher.Status.SystemState == SystemState.Ready)
            {
                // Re-index without blocking searches: build shadow (which loads + indexes
                // internally) and swap it in. Empty FieldProxy[] means no field-config changes.
                try
                {
                    IndxServerInternalApi.Manager.StartFieldConfigurationOnShadow(
                        dataSetName, ctx.OwnerKey, Array.Empty<FieldProxy>());
                }
                catch (ShadowBusyException ex)
                {
                    return ApiProblems.ShadowBusy(ex.Message);
                }
            }
            else if (!IndxServerInternalApi.Manager.StartIndex(dataSetName, ctx.OwnerKey))
            {
                // Loaded a moment ago and not now: someone else started the build in between.
                return ApiProblems.OperationFailed("Indexing could not be started.");
            }

            var status = IndxServerInternalApi.Manager.GetServerStatus(dataSetName, ctx.OwnerKey);
            if (status == null)
                return ApiProblems.OperationFailed("Indexing did not report a status.");
            return Accepted(status);
        }

        /// <summary>
        /// Loads the jsonData into search engine from the database.
        /// </summary>
        [HttpPost(DataSetRoute + "/load/from-database")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        public async Task<ActionResult> LoadFromDatabaseAsync(string teamName, string dataSetName)
        {
            var ctx = ResolveTeam(teamName, out var error, write: true);
            if (ctx == null) return error!;

            if (IndxServerInternalApi.Manager.ResolveEngine(dataSetName, ctx.OwnerKey) == null)
                return ApiProblems.DatasetNotFound(dataSetName);
            var pm = new ProcessMonitor();
            bool success;
            try { success = IndxServerInternalApi.Manager.LoadFromDatabase(dataSetName, ctx.OwnerKey, pm); }
            catch (ShadowBusyException ex) { return ApiProblems.ShadowBusy(ex.Message); }
            if (!success)
                return ApiProblems.LoadFailed("LoadFromDatabase failed.");
            await pm.WaitForCompletionAsync();
            if (!pm.Succeeded)
                return ApiProblems.LoadFailed(pm.ErrorMessage, ParseReport.From(pm));
            SayRepaired(ParseReport.From(pm).RepairedRecords);
            return NoContent();
        }

        /// <summary>
        /// Loads the jsonData into search engine as a stream.
        /// </summary>
        [UploadSizeLimit]
        [HttpPost(DataSetRoute + "/load")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        public ActionResult LoadStreamAsync(string teamName, string dataSetName)
        {
            var ctx = ResolveTeam(teamName, out var error, write: true);
            if (ctx == null) return error!;
            if (IndxServerInternalApi.Manager.ResolveEngine(dataSetName, ctx.OwnerKey) == null)
                return ApiProblems.DatasetNotFound(dataSetName);
            HttpContext.Request.EnableBuffering();
            if (HttpContext.Request.ContentLength == null || HttpContext.Request.ContentLength == 0)
                return ApiProblems.InvalidArgument("Empty request body, stream missing");
            var bodyStream = HttpContext.Request.Body;
            bodyStream.Position = 0;

            // In-place load: streams straight into the engine (peak memory ~1× — no second copy). A
            // failed load is non-destructive on disk (the lib's clear+append is atomic) and leaves the
            // dataset recoverable (Error → WakeUp/reload). For zero-downtime updates, use replace.
            var pm = new ProcessMonitor();
            bool started;
            try { started = IndxServerInternalApi.Manager.Load(dataSetName, ctx.OwnerKey, bodyStream, pm); }
            catch (ShadowBusyException ex) { return ApiProblems.ShadowBusy(ex.Message); }
            if (started)
                pm.WaitForCompletion();
            else
                return ApiProblems.LoadFailed("LoadStream failed.");
            var report = ParseReport.From(pm);
            if (!pm.Succeeded)
                return ApiProblems.LoadFailed(IndxServerInternalApi.Manager.DescribeLoadFailure(dataSetName, ctx.OwnerKey, pm.ErrorMessage), report);
            SayRepaired(report.RepairedRecords);

            return NoContent();
        }

        /// <summary>
        /// Atomically replaces the entire dataset's documents with the streamed JSON. Unlike
        /// delete+recreate this preserves the dataset's identity, field configuration, boost rules
        /// and description, serves the old data with zero downtime until the new index is ready, and
        /// leaves the old dataset untouched if the new JSON fails to build. Works whether the dataset
        /// is Ready, hibernated or idle-evicted (the old documents are never reloaded). Returns a
        /// summary of how the new schema differed from the previous field configuration.
        /// </summary>
        [UploadSizeLimit]
        [HttpPost(DataSetRoute + "/replace")]
        public ActionResult<ReplaceSchemaChange> Replace(string teamName, string dataSetName)
        {
            var ctx = ResolveTeam(teamName, out var error, write: true);
            if (ctx == null) return error!;
            if (!FileNameValidity.IsValid(dataSetName))
                return ApiProblems.InvalidDatasetName(dataSetName);
            HttpContext.Request.EnableBuffering();
            if (HttpContext.Request.ContentLength is null or 0)
                return ApiProblems.InvalidArgument("Empty request body, stream missing");
            var bodyStream = HttpContext.Request.Body;
            bodyStream.Position = 0;
            try
            {
                var summary = IndxServerInternalApi.Manager.RunReplaceFromJson(dataSetName, ctx.OwnerKey, bodyStream);
                SayRepaired(summary.RepairedRecords);
                return Ok(summary);
            }
            catch (ShadowBusyException ex)
            {
                return ApiProblems.ShadowBusy(ex.Message);
            }
            catch (DataSetNotFoundException)
            {
                return ApiProblems.DatasetNotFound(dataSetName);
            }
            catch (ParseFailedException ex)
            {
                // The file could not be read: which record, and where.
                return ApiProblems.LoadFailed(ex.Message, ex.Report);
            }
            catch (Exception ex)
            {
                // Build failed (bad JSON / index error). The old dataset is unchanged unless the
                // load had already committed, in which case the engine is reloaded from the store.
                return ApiProblems.LoadFailed(ex.Message);
            }
        }

        /// <summary>
        /// Loads the jsonData into search engine as a string.
        /// </summary>
        [UploadSizeLimit]
        [HttpPost(DataSetRoute + "/load/text")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        public IActionResult LoadString(string teamName, string dataSetName, [FromBody] string jsonData)
        {
            var ctx = ResolveTeam(teamName, out var error, write: true);
            if (ctx == null) return error!;
            if (IndxServerInternalApi.Manager.ResolveEngine(dataSetName, ctx.OwnerKey) == null)
                return ApiProblems.DatasetNotFound(dataSetName);
            var memoryStream = new MemoryStream();
            using (var writer = new StreamWriter(memoryStream, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(jsonData);
                writer.Flush();
            }
            memoryStream.Position = 0;
            var pm = new ProcessMonitor();
            bool started;
            try { started = IndxServerInternalApi.Manager.Load(dataSetName, ctx.OwnerKey, memoryStream, pm); }
            catch (ShadowBusyException ex) { return ApiProblems.ShadowBusy(ex.Message); }
            if (started)
                pm.WaitForCompletion();
            else
                return ApiProblems.LoadFailed("LoadString failed.");
            var report = ParseReport.From(pm);
            if (!pm.Succeeded)
                return ApiProblems.LoadFailed(IndxServerInternalApi.Manager.DescribeLoadFailure(dataSetName, ctx.OwnerKey, pm.ErrorMessage), report);
            SayRepaired(report.RepairedRecords);
            return NoContent();
        }

        /// <summary>
        /// Sets how many megabytes the filters the dataset keeps between searches may take, 0 for
        /// none (24 Nov 2026; until then only when the dataset was created). A dataset that is
        /// loaded is rebuilt from its store with the new limit and swapped in, as a field change
        /// is: 202, then poll GET status until <c>shadowBuildInProgress</c> is false and read
        /// <c>shadowBuildError</c> (a failed rebuild keeps the old limit). One that is not loaded
        /// takes it when it is next loaded: 204. What the cache holds is in the status
        /// (<c>filterCacheBytes</c> of <c>filterCacheLimitBytes</c>).
        /// </summary>
        [HttpPut(DataSetRoute + "/filter-cache")]
        [ProducesResponseType(StatusCodes.Status202Accepted)]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        public IActionResult SetFilterCache(string teamName, string dataSetName, [FromQuery] int megabytes)
        {
            var ctx = ResolveTeam(teamName, out var error, write: true);
            if (ctx == null) return error!;
            if (!FileNameValidity.IsValid(dataSetName))
                return ApiProblems.InvalidDatasetName(dataSetName);
            using (var persistence = new Persistence(IndxServerInternalApi.SearchDbConnectionString, dataSetName, ctx.OwnerKey))
                if (!persistence.DataSetExists())
                    return ApiProblems.DatasetNotFound(dataSetName);
            var refused = IndxServerInternalApi.Manager.SetFilterCacheMB(dataSetName, ctx.OwnerKey, megabytes, out bool rebuilding);
            if (refused != null)
                return rebuilding ? ApiProblems.ShadowBusy(refused) : ApiProblems.InvalidArgument(refused);
            return rebuilding ? Accepted() : NoContent();
        }

        /// <summary>
        /// Hibernates the dataset: everything leaves memory while the documents stay in the store.
        /// The dataset reports Created with recordsOnDisk &gt; 0 afterwards, and WakeUp — or, for a
        /// timed/pinned dataset, simply the next access — restores it.
        /// </summary>
        [HttpPost(DataSetRoute + "/hibernate")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        public ActionResult Hibernate(string teamName, string dataSetName)
        {
            var ctx = ResolveTeam(teamName, out var error, write: true);
            if (ctx == null) return error!;
            if (!FileNameValidity.IsValid(dataSetName))
                return ApiProblems.InvalidDatasetName(dataSetName);
            // FindSearchEngine, not ResolveEngine: resolving auto-loads a sleeping timed dataset,
            // and waking a dataset in order to put it to sleep helps nobody.
            var matcher = IndxServerInternalApi.Manager.FindSearchEngine(dataSetName, ctx.OwnerKey);
            if (matcher == null)
                return ApiProblems.DatasetNotFound(dataSetName);
            if (RequireState(matcher, "Hibernate", SystemState.Ready) is { } stateError)
                return stateError;
            // The vector graphs go to a file first, for the wake to read in place of building them.
            IndxServerInternalApi.Manager.SaveEmbeddingsForSleep(matcher, dataSetName, ctx.OwnerKey);
            var result = IndxServerInternalApi.Manager.UnloadForSleep(matcher, dataSetName, ctx.OwnerKey, out string errorMessage);
            if (!result)
                return ApiProblems.InvalidArgument(errorMessage);
            IndxServerInternalApi.Manager.ReportChange(dataSetName, ctx.OwnerKey,
                IndxServer.Services.DatasetChangeKind.Hibernate, new { reason = "manual" });
            return NoContent();
        }

        /// <summary>
        /// Wakes a hibernated dataset — Created with records in the store — by reloading the
        /// documents from the store and rebuilding the index. The same operation the console's
        /// Wake button runs, so its progress shows there too.
        /// </summary>
        [HttpPost(DataSetRoute + "/wakeup")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        public async Task<ActionResult> WakeUp(string teamName, string dataSetName)
        {
            var ctx = ResolveTeam(teamName, out var error, write: true);
            if (ctx == null) return error!;
            if (!FileNameValidity.IsValid(dataSetName))
                return ApiProblems.InvalidDatasetName(dataSetName);
            // FindSearchEngine, not ResolveEngine: resolving would wake a timed dataset as a side
            // effect and then report 409 "already Ready" for the wake the caller asked for.
            var matcher = IndxServerInternalApi.Manager.FindSearchEngine(dataSetName, ctx.OwnerKey);
            if (matcher == null)
                return ApiProblems.DatasetNotFound(dataSetName);
            if (RequireState(matcher, "WakeUp", SystemState.Created) is { } stateError)
                return stateError;
            if (matcher.Persistence == null || matcher.Persistence.NumberOfJsonRecords() == 0)
                return ApiProblems.OperationFailed(
                    "WakeUp failed - the dataset has no records in the store to restore. Load data first.");
            // No change event here: the wake runs through RunWake, which reports it on success.
            // Reporting here as well would record every API wake twice.
            var wakeError = await IndxServerInternalApi.Manager.WakeAndWaitAsync(dataSetName, ctx.OwnerKey);
            if (wakeError != null)
                return ApiProblems.OperationFailed(wakeError);
            return NoContent();
        }
    }
    /// <summary>One row of the "my datasets" listing: a dataset with the team it belongs to and the caller's role.</summary>
    public record DataSetListDto(string Name, string TeamName, string Role);
}
