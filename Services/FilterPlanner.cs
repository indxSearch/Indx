using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace IndxServer.Services
{
    /// <summary>How a field is filtered on a page: a list of values (as checkboxes or as buttons), a
    /// range or buckets of a number, an on/off switch, or the category menu over level fields.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<FilterKind>))]
    public enum FilterKind
    {
        [JsonStringEnumMemberName("values")] Values,
        [JsonStringEnumMemberName("buttons")] Buttons,
        [JsonStringEnumMemberName("range")] Range,
        [JsonStringEnumMemberName("buckets")] Buckets,
        [JsonStringEnumMemberName("toggle")] Toggle,
        [JsonStringEnumMemberName("hierarchy")] Hierarchy,
    }

    /// <summary>The control a list of values or buckets is drawn with.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<FilterControl>))]
    public enum FilterControl
    {
        [JsonStringEnumMemberName("checkboxes")] Checkboxes,
        [JsonStringEnumMemberName("radio")] Radio,
        [JsonStringEnumMemberName("buttons")] Buttons,
    }

    /// <summary>The order of a list of values or categories: most records first, A to Z, or as numbers.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<FilterSort>))]
    public enum FilterSort
    {
        [JsonStringEnumMemberName("count")] Count,
        [JsonStringEnumMemberName("alphabetical")] Alphabetical,
        [JsonStringEnumMemberName("numeric")] Numeric,
    }

    /// <summary>Whether several ticked values ask for records holding all of them or any.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<FilterMatch>))]
    public enum FilterMatch
    {
        [JsonStringEnumMemberName("all")] All,
        [JsonStringEnumMemberName("any")] Any,
    }

    /// <summary>Whether a panel is always there, or arrives when it applies: when a good share of the
    /// results have a value in its field and the field splits them (30 Nov 2026).</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<FilterWhen>))]
    public enum FilterWhen
    {
        [JsonStringEnumMemberName("always")] Always,
        [JsonStringEnumMemberName("applies")] Applies,
    }

    /// <summary>How a panel that applies arrives: at the bottom of the column, or unfolding in its place.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<FilterArrive>))]
    public enum FilterArrive
    {
        [JsonStringEnumMemberName("appear")] Appear,
        [JsonStringEnumMemberName("unfold")] Unfold,
    }

    /// <summary>
    /// How a filter's panel is drawn (28 Nov 2026), as intrface's <c>FilterDisplay</c>: one set of
    /// settings for every kind, each read by the kinds it fits; null is the default. A range is three
    /// layers, top to bottom: the histogram (off by default), the slider and the Min and Max inputs
    /// (both on); at least one of the slider and the inputs, and the histogram only over the slider.
    /// </summary>
    public sealed record FilterDisplay
    {
        /// <summary>Range: bars of how many records hold each part of the range. Default false.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Histogram { get; init; }
        /// <summary>Range: the two-thumb slider. Default true.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Slider { get; init; }
        /// <summary>Range: the Min and Max inputs. Default true.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Inputs { get; init; }
        /// <summary>Values and buckets: checkboxes (default), radio, or buttons in a grid.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public FilterControl? Control { get; init; }
        /// <summary>Values and categories: how many are listed before Show more. Default 10. 0 lists
        /// nothing before the visitor types: the panel is its search field and what is ticked.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Shown { get; init; }
        /// <summary>Values: a value stays listed, at 0, when a search no longer holds it. Default false.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Preserve { get; init; }
        /// <summary>Values: a search field over the values; null (or "auto") for a list longer than it shows.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        [JsonConverter(typeof(BoolOrAutoConverter))]
        public bool? Search { get; init; }
        /// <summary>Values, buckets and categories: the number of records beside each. Default true.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Counts { get; init; }
        /// <summary>Values and categories: the order of the list (29 Nov 2026). Null: as numbers for a
        /// number listed as values, else most records first. Numeric is for values only.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public FilterSort? Sort { get; init; }
        /// <summary>Values: the values keep the order they first came in, whatever their counts become.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? KeepOrder { get; init; }
        /// <summary>Values: several ticked values ask for all of them or any. Null: all on a field that
        /// holds a list (genres), any on one that holds one value per record (a decade).</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public FilterMatch? Match { get; init; }
        /// <summary>Any panel but the category menu: always there, or arriving when it applies (30 Nov
        /// 2026). Null: a page decides, a field few records have arriving when it applies.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public FilterWhen? When { get; init; }
        /// <summary>A panel that applies: appearing at the bottom of the column (null, the default) or unfolding in its place.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public FilterArrive? Arrive { get; init; }
        /// <summary>A panel that applies: arrives when this percentage of the results have a value in
        /// its field, 1 to 100; null, 30.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? AppliesFrom { get; init; }
        /// <summary>A panel that applies: or arrives when its field is this many times as common in the
        /// results as in the whole dataset, in at least 5% and 10 of them; 0 turns it off; null, 3.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? JumpFrom { get; init; }

        /// <summary>Nothing set: every default.</summary>
        [JsonIgnore] public bool IsEmpty => this == new FilterDisplay();
    }

    /// <summary>true, false, or "auto" (read as null, the default), as intrface writes a search setting.</summary>
    internal sealed class BoolOrAutoConverter : JsonConverter<bool?>
    {
        public override bool? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
        {
            JsonTokenType.True => true,
            JsonTokenType.False => false,
            JsonTokenType.Null => null,
            JsonTokenType.String when reader.GetString() == "auto" => null,
            _ => throw new JsonException("Expected true, false or \"auto\"."),
        };

        public override void Write(Utf8JsonWriter writer, bool? value, JsonSerializerOptions options)
        {
            if (value is { } b) writer.WriteBooleanValue(b); else writer.WriteNullValue();
        }

        public override bool HandleNull => true;
    }

    /// <summary>One filter a page shows, in the order it is shown.</summary>
    /// <param name="Field">The field, or for the category menu its top level (or its path field).</param>
    /// <param name="Kind">The panel.</param>
    /// <param name="Label">What the visitor reads.</param>
    /// <param name="ValueCount">Distinct values over the dataset; null when they are not known.</param>
    /// <param name="Levels">The category menu's level fields from the top.</param>
    /// <param name="Separator">The category menu over one path field: what separates its levels.</param>
    /// <param name="Edges">Buckets: the lower edge of each, the last closing the final one.</param>
    /// <param name="Display">How its panel is drawn, as the owner set it; null, the defaults.</param>
    /// <param name="StartCollapsed">Its panel starts folded, as the owner set it; null when not.</param>
    public sealed record PlannedFilter(
        string Field,
        FilterKind Kind,
        string Label,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ValueCount = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Levels = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Separator = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<double>? Edges = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FilterDisplay? Display = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? StartCollapsed = null);

    /// <summary>What a plan is made from: the dataset's field roles and types, and every field's values
    /// over the whole dataset (an empty search with facets). An empty <see cref="Values"/> means the
    /// values are not known, and nothing is left out for them. <see cref="Lists"/>: the fields whose
    /// records hold a list of values (genres), where several ticked values narrow; null, not known.</summary>
    public sealed record FilterPlanDataset(
        IReadOnlyList<string> Filterable,
        IReadOnlyList<string> Facetable,
        IReadOnlyDictionary<string, string> FieldTypes,
        IReadOnlyDictionary<string, IReadOnlyList<string>> Values,
        IReadOnlyCollection<string>? Lists = null);

    /// <summary>The page's or the owner's choices. Every one may be left out.</summary>
    public sealed record FilterPlanOptions
    {
        /// <summary>These fields, in this order; the rules that leave a field out do not apply to them.</summary>
        public IReadOnlyList<string>? Fields { get; init; }
        public IReadOnlyCollection<string>? Exclude { get; init; }
        public IReadOnlyDictionary<string, string>? Labels { get; init; }
        public IReadOnlyDictionary<string, FilterKind>? Kinds { get; init; }
        /// <summary>Level fields of a category menu, from the top: one filter, first, in place of its levels.</summary>
        public IReadOnlyList<string>? Hierarchy { get; init; }
        /// <summary>A text field with more values than this is left out (an id, a title, a director).</summary>
        public int MaxValues { get; init; } = 200;
        /// <summary>A number field with at most this many values is a list (a generation, a rating), not a range.</summary>
        public int ListNumbersUpTo { get; init; } = 20;
    }

    /// <summary>
    /// The filters a dataset offers by itself: the same rules as intrface's <c>planFilters</c>
    /// (packages/indx-intrface/src/core/filterPlan.ts, 26 Nov 2026), so a page that reads the plan from
    /// the server and one that makes it in the browser show the same column. A list for text, a range
    /// for numbers, a list for a number with few values, a switch for true and false; a field with one
    /// value, or text with more than <see cref="FilterPlanOptions.MaxValues"/>, is left out. The tests
    /// (FilterPlannerTests) hold the same cases as intrface's: change both together.
    /// </summary>
    public static partial class FilterPlanner
    {
        private static readonly HashSet<string> BooleanKeys = new(StringComparer.Ordinal) { "true", "false", "null" };
        private static readonly HashSet<string> BooleanTypes = new(StringComparer.Ordinal) { "True", "False", "Boolean", "Bool" };

        [GeneratedRegex("([a-z])([A-Z])")] private static partial Regex LowerUpper();
        [GeneratedRegex("([A-Za-z])([0-9])")] private static partial Regex LetterDigit();
        [GeneratedRegex(@"[\s_.\-]+")] private static partial Regex Separators();

        /// <summary>A readable name from a field's name: base_total "Base total", isLegendary "Is
        /// legendary", type1 "Type 1", productID "Product ID". A dotted name keeps every part.</summary>
        public static string FieldLabel(string field)
        {
            var spaced = LetterDigit().Replace(LowerUpper().Replace(field, "$1 $2"), "$1 $2");
            var words = Separators().Split(spaced)
                .Where(w => w.Length > 0)
                // An abbreviation (ID, ISBN) stays as written; every other word in lower case.
                .Select(w => w.Length > 1 && w == w.ToUpperInvariant() ? w : w.ToLowerInvariant());
            var text = string.Join(' ', words);
            return text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
        }

        private static bool IsNumber(string key) =>
            key.Trim().Length > 0 && double.TryParse(key, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d);

        /// <summary>The filters a dataset offers, in the order they are shown.</summary>
        public static IReadOnlyList<PlannedFilter> Plan(FilterPlanDataset dataset, FilterPlanOptions? options = null)
        {
            options ??= new FilterPlanOptions();
            var usable = new HashSet<string>(dataset.Facetable.Where(dataset.Filterable.Contains), StringComparer.Ordinal);
            var skip = new HashSet<string>((options.Exclude ?? []).Concat(options.Hierarchy ?? []), StringComparer.Ordinal);
            // The values may be unknown (the empty search failed): nothing is left out for them.
            var valuesKnown = dataset.Values.Count > 0;
            string NameOf(string field) => options.Labels?.GetValueOrDefault(field) ?? FieldLabel(field);

            PlannedFilter? PlanOne(string field, bool chosen)
            {
                var keys = (dataset.Values.GetValueOrDefault(field) ?? []).Where(k => k != "null" && k != "").ToList();
                var type = dataset.FieldTypes.GetValueOrDefault(field);
                var numeric = type == "Number" || (type == null && keys.Count > 0 && keys.All(IsNumber));
                var boolean = (type != null && BooleanTypes.Contains(type)) || (keys.Count > 0 && keys.All(BooleanKeys.Contains));
                var kind = options.Kinds != null && options.Kinds.TryGetValue(field, out var k) ? k
                    : boolean ? FilterKind.Toggle
                    : numeric && !(valuesKnown && keys.Count <= options.ListNumbersUpTo) ? FilterKind.Range
                    : FilterKind.Values;
                var entry = new PlannedFilter(field, kind, NameOf(field), valuesKnown ? keys.Count : null);
                if (chosen || !valuesKnown) return entry;
                // Left out unless asked for: a field the dataset never holds, one that holds one value
                // only, and text with too many values to list.
                if (keys.Count == 0) return null;
                if (kind == FilterKind.Toggle) return keys.Contains("true") && keys.Contains("false") ? entry : null;
                if (keys.Count < 2) return null;
                if (kind == FilterKind.Values && !numeric && keys.Count > options.MaxValues) return null;
                return entry;
            }

            var plan = new List<PlannedFilter>();
            if (options.Hierarchy is { Count: > 0 } levels && levels.All(usable.Contains))
            {
                plan.Add(new PlannedFilter(levels[0], FilterKind.Hierarchy,
                    options.Labels?.GetValueOrDefault(levels[0]) ?? "Categories", Levels: levels.ToList()));
            }
            var order = options.Fields ?? dataset.Facetable;
            foreach (var field in order)
            {
                if (!usable.Contains(field) || skip.Contains(field)) continue;
                if (PlanOne(field, chosen: options.Fields != null) is { } entry) plan.Add(entry);
            }
            return plan;
        }
    }
}
