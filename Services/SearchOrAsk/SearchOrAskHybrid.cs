using Indx.Api;
using Indx.Http;
using IndxServer.Engine;
using IndxServer.Models;
using IndxServer.Services;

namespace IndxServer.Services.SearchOrAsk
{
    /// <summary>
    /// Search or ask's searches with the page's vector beside the text (experimental). A page that
    /// embeds what the visitor types for its own list sends that vector with <c>intent</c> and
    /// <c>ask</c>, and the dataset's Search or ask settings name the vector field it belongs to; the
    /// judge then reads the list the visitor sees, and an answer is written from it.
    /// <para>The merge is <c>search/hybrid</c>'s (<see cref="HybridMerge"/>), words first or mixed as
    /// the page sends it.</para>
    /// </summary>
    public static class SearchOrAskHybrid
    {
        /// <summary>The records nearest to <paramref name="vector"/> in the dataset's vector field, or
        /// null when the field or the vector cannot be used (no such field, its index not built, the
        /// wrong length): the search is then the text's alone, never a failed request.</summary>
        internal static IReadOnlyList<long>? Nearest(string dataSetName, string teamId, string? field, float[]? vector, int rows, ILogger logger)
        {
            if (string.IsNullOrEmpty(field) || vector is not { Length: > 0 }) return null;
            try
            {
                return [.. IndxServerInternalApi.Manager.VectorSearch(new VectorQueryProxy { FieldName = field, Vector = vector, MaxResults = rows }, dataSetName, teamId)
                    .Select(r => r.DocumentKey)];
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or UnknownEmbeddingFieldException)
            {
                logger.LogWarning("Search or ask: the vector sent for {Dataset} was not used: {Error}", dataSetName, ex.Message);
                return null;
            }
        }
    }
}
