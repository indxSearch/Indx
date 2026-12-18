using System.Text;
using Indx.Api;
using Indx.Json;

namespace IndxServer.Services
{
    /// <summary>
    /// Where a record of an uploaded file could not be read, or was repaired, in a form small
    /// enough to send in an answer. Built from a monitor's (or a status's) RecoverableErrors and
    /// UnrecoverableErrors after Init or Load.
    /// <para>The lists are capped at <see cref="MaxEntries"/>, with the totals beside them, so a
    /// dirty file cannot make an enormous answer; the record's text is never sent whole, only an
    /// excerpt round the place of the fault. The full lists stay in <c>GET .../status</c>.</para>
    /// </summary>
    public sealed record ParseReport(
        IReadOnlyList<ParseReportEntry> UnrecoverableErrors,
        int UnrecoverableErrorCount,
        IReadOnlyList<ParseReportEntry> RecoverableErrors,
        int RecoverableErrorCount,
        int RepairedRecords)
    {
        /// <summary>How many entries of each list an answer carries.</summary>
        public const int MaxEntries = 20;

        /// <summary>The response header a successful analyze, load or replace carries when the
        /// parser repaired records on the way: how many.</summary>
        public const string RepairedRecordsHeader = "Indx-Repaired-Records";

        public static readonly ParseReport Empty = new([], 0, [], 0, 0);

        public bool IsEmpty => UnrecoverableErrorCount == 0 && RecoverableErrorCount == 0;

        public static ParseReport From(ProcessMonitor monitor) =>
            From([.. monitor.RecoverableErrors], [.. monitor.UnrecoverableErrors]);

        public static ParseReport From(SystemStatus status) =>
            From([.. status.RecoverableErrors], [.. status.UnrecoverableErrors]);

        public static ParseReport From(IReadOnlyList<ProcessErrorCount> recoverable, IReadOnlyList<ProcessError> unrecoverable)
        {
            // A repair is the parser's own recoverable error: the record was rewritten and read.
            int repaired = recoverable
                .Where(e => e.Error.ParseError is { WasSanitized: true })
                .Sum(e => e.Count);
            return new ParseReport(
                unrecoverable.Take(MaxEntries).Select(e => ParseReportEntry.From(e, 1)).ToList(),
                unrecoverable.Count,
                recoverable.Take(MaxEntries).Select(e => ParseReportEntry.From(e.Error, e.Count)).ToList(),
                recoverable.Count,
                repaired);
        }

        /// <summary>Adds the report to a problem's extensions, beside its title, status, detail
        /// and code, which stay as they were.</summary>
        public void AddTo(Microsoft.AspNetCore.Mvc.ProblemDetails problem)
        {
            problem.Extensions["unrecoverableErrors"] = UnrecoverableErrors;
            problem.Extensions["unrecoverableErrorCount"] = UnrecoverableErrorCount;
            problem.Extensions["recoverableErrors"] = RecoverableErrors;
            problem.Extensions["recoverableErrorCount"] = RecoverableErrorCount;
            problem.Extensions["repairedRecords"] = RepairedRecords;
        }

        /// <summary>The first unrecoverable parse fault with its place, as one sentence, or null
        /// when there is none with a place. Record and line are counted from 1 here, for a person.</summary>
        public string? FirstFaultSentence() =>
            UnrecoverableErrors.FirstOrDefault(e => e.ParseError != null) is { ParseError: { } p }
                ? $"Record {p.RecordIndex + 1:N0}{Place(p)} could not be read: {ParseReportEntry.KindText(p.ErrorType)}."
                : null;

        private static string Place(ParseReportDetail p)
        {
            var sb = new StringBuilder();
            if (p.LineNumber is long line) sb.Append($", line {line + 1:N0}");
            if (p.BytePositionInLine is long pos) sb.Append($", byte {pos + 1:N0}");
            if (!string.IsNullOrEmpty(p.JsonPath)) sb.Append($", at {p.JsonPath}");
            return sb.ToString();
        }
    }

    /// <summary>One error of the report: as <see cref="ProcessError"/>, with the count of a
    /// recoverable one (1 for an unrecoverable one) and the parse details cut to an excerpt.</summary>
    public sealed record ParseReportEntry(string Source, string Message, int Count, ParseReportDetail? ParseError)
    {
        public static ParseReportEntry From(ProcessError error, int count) =>
            new(error.Source, error.Message, count,
                error.ParseError is { } p ? ParseReportDetail.From(p) : null);

        /// <summary>The kind of fault in words, for a person.</summary>
        public static string KindText(JsonErrorType kind) => kind switch
        {
            JsonErrorType.ControlCharacters => "a control character inside a text",
            JsonErrorType.TrailingComma => "a comma before a closing bracket",
            JsonErrorType.UnescapedQuotes => "a quote inside a text that is not escaped",
            JsonErrorType.UnescapedBackslash => "a backslash inside a text that is not escaped",
            JsonErrorType.StructuralError => "a missing or extra bracket, colon or comma",
            _ => "not valid JSON",
        };
    }

    /// <summary>
    /// The parse details of one record, as the library's ParseResult names them. RecordIndex,
    /// LineNumber and BytePositionInLine count from 0; the line and byte are within the record,
    /// not the file, and the byte indexes the record's UTF-8 text as it came. <see cref="Excerpt"/>
    /// is that text round the place, at most about <see cref="ExcerptLength"/> characters, "..."
    /// where it was cut; never the whole record.
    /// </summary>
    public sealed record ParseReportDetail(
        int RecordIndex,
        long? LineNumber,
        long? BytePositionInLine,
        string? JsonPath,
        JsonErrorType ErrorType,
        bool WasSanitized,
        string? ErrorMessage,
        string? Excerpt)
    {
        /// <summary>The longest excerpt, in characters, besides the "..." marks.</summary>
        public const int ExcerptLength = 80;

        public static ParseReportDetail From(ParseResult p) =>
            new(p.RecordIndex, p.LineNumber, p.BytePositionInLine, p.JsonPath, p.ErrorType, p.WasSanitized,
                string.IsNullOrEmpty(p.ErrorMessage) ? null : p.ErrorMessage,
                Cut(p.OriginalToken ?? p.Token, p.LineNumber, p.BytePositionInLine));

        /// <summary>
        /// The record's text round (line, byte): half the length before the place, half after.
        /// Without a place, the start of the record. Cut on whole characters, so a name with
        /// æ, ø or å is not split in two.
        /// </summary>
        internal static string? Cut(string? record, long? lineNumber, long? bytePosition)
        {
            if (string.IsNullOrEmpty(record))
                return null;
            const int half = ExcerptLength / 2;
            string line = record;
            if (lineNumber is long ln && ln > 0)
            {
                var lines = record.Split('\n');
                line = ln < lines.Length ? lines[ln] : record;
            }
            line = line.TrimEnd('\r');
            int at = 0;
            if (bytePosition is long bytes && bytes > 0)
                at = CharIndexOfByte(line, bytes);
            int from = bytePosition is null ? 0 : Math.Max(0, at - half);
            int to = Math.Min(line.Length, from + ExcerptLength);
            if (from > 0 && char.IsLowSurrogate(line[from])) from--;
            if (to < line.Length && to > 0 && char.IsHighSurrogate(line[to - 1])) to--;
            return (from > 0 ? "..." : "") + line[from..to] + (to < line.Length ? "..." : "");
        }

        /// <summary>The character index of a UTF-8 byte offset into <paramref name="text"/>.</summary>
        private static int CharIndexOfByte(string text, long byteOffset)
        {
            long bytes = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (bytes >= byteOffset)
                    return i;
                int c = text[i];
                if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length) { bytes += 4; i++; continue; }
                bytes += c < 0x80 ? 1 : c < 0x800 ? 2 : 3;
            }
            return text.Length;
        }
    }
}
