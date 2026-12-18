using IndxServer.Services;

namespace IndxServer.Models
{
    /// <summary>
    /// An analyze or load inside a server operation (a replace) that could not read the file. It
    /// carries the parser's report, so the answer can say which record and where, as the analyze
    /// and load routes do. An <see cref="InvalidOperationException"/>, as the failure was before.
    /// </summary>
    public sealed class ParseFailedException(string message, ParseReport report, Exception? inner = null)
        : InvalidOperationException(message, inner)
    {
        public ParseReport Report { get; } = report;
    }
}
