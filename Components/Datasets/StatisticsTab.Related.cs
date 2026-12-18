using Indx.Systm.Blazor;
using IndxServer.Services;

namespace IndxServer.Components.Datasets
{
    /// <summary>
    /// The Statistics tab's Related section: the lists of related records shown beside
    /// a record (more like this, similar items), how often a record was opened from them, and which
    /// record was opened from which. Shown once there are lists in the window.
    /// </summary>
    public partial class StatisticsTab
    {
        private List<RelatedKindStat> _relatedKinds = [];
        private List<RelatedPairStat> _relatedPairs = [];

        private IEnumerable<Tabs.TabItem> RelatedSection =>
            _relatedKinds.Count > 0 ? [new("Related", "related", DatasetIcons.Related)] : [];

        private void LoadRelated(StatisticsStore store, string team, string ds, long fromDay, long toDay, string? source)
        {
            _relatedKinds = store.RelatedKinds(team, ds, fromDay, toDay, source);
            _relatedPairs = _relatedKinds.Count == 0 ? [] : store.RelatedPairs(team, ds, fromDay, toDay, 20, source: source);
            if (_section == "related" && _relatedKinds.Count == 0) _section = "overview";
        }

        private static string KindName(string kind) => kind switch
        {
            "moreLikeThis" => "More like this",
            "similar" => "Similar items",
            _ => kind,
        };

        private long RelatedLists => _relatedKinds.Sum(k => k.Lists);
        private long RelatedListsOpened => _relatedKinds.Sum(k => k.ListsOpened);
        private long RelatedOpens => _relatedKinds.Sum(k => k.Opens);
        private long RelatedConverts => _relatedKinds.Sum(k => k.Converts);

        private static string AveragePosition(long positionSum, long opens) =>
            opens == 0 ? "–" : ((double)positionSum / opens).ToString("0.0");
    }
}
