using System.Text;

namespace IndxServer.Storage
{
    /// <summary>
    /// The dataset's stored records as one stream of JSON, a top-level array of the records in the
    /// order the store gives them, for an engine's Load. Read once, forward only: the rows come
    /// from the store as the engine asks for bytes, so no copy of the dataset is held. Progress is
    /// reported every thousand rows as a percentage of the store's count, up to 99, and a stop
    /// asked for between rows ends the read with <see cref="OperationCanceledException"/>, which the
    /// engine takes as a failed load.
    /// </summary>
    public sealed class StoredRecordsStream : Stream
    {
        private readonly IEnumerator<string> _rows;
        private readonly int _total;
        private readonly Action<int>? _progress;
        private readonly Func<bool>? _stop;
        private byte[] _pending = [(byte)'['];
        private int _at, _read;
        private bool _first = true, _ended;

        /// <summary>
        /// The records of <paramref name="store"/>'s dataset. <paramref name="progress"/>, when
        /// given, is told the percentage read; <paramref name="stop"/>, when given, is asked between
        /// rows whether to end the read.
        /// </summary>
        public StoredRecordsStream(IPersistence store, Action<int>? progress = null, Func<bool>? stop = null)
        {
            ArgumentNullException.ThrowIfNull(store);
            _rows = store.GetJsonRecords().GetEnumerator();
            _total = Math.Max(1, store.NumberOfJsonRecords());
            _progress = progress;
            _stop = stop;
        }

        /// <inheritdoc />
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        /// <inheritdoc />
        public override int Read(Span<byte> buffer)
        {
            int written = 0;
            while (written < buffer.Length)
            {
                if (_at == _pending.Length)
                {
                    if (_ended) break;
                    if (!Next()) { _pending = [(byte)']']; _ended = true; }
                    _at = 0;
                }
                int n = Math.Min(buffer.Length - written, _pending.Length - _at);
                _pending.AsSpan(_at, n).CopyTo(buffer[written..]);
                _at += n; written += n;
            }
            return written;
        }

        /// <summary>The next row that holds a record, with the comma before it.</summary>
        private bool Next()
        {
            while (_rows.MoveNext())
            {
                if (++_read % 1000 == 0)
                {
                    _progress?.Invoke((int)Math.Min(99, 100L * _read / _total));
                    if (_stop?.Invoke() == true)
                        throw new OperationCanceledException("The load from the store was cancelled.");
                }
                string record = _rows.Current;
                if (string.IsNullOrEmpty(record)) continue;
                _pending = Encoding.UTF8.GetBytes(_first ? record : "," + record);
                _first = false;
                return true;
            }
            return false;
        }

        /// <inheritdoc />
        public override bool CanRead => true;
        /// <inheritdoc />
        public override bool CanSeek => false;
        /// <inheritdoc />
        public override bool CanWrite => false;
        /// <inheritdoc />
        public override long Length => throw new NotSupportedException();
        /// <inheritdoc />
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        /// <inheritdoc />
        public override void Flush() { }
        /// <inheritdoc />
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        /// <inheritdoc />
        public override void SetLength(long value) => throw new NotSupportedException();
        /// <inheritdoc />
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        /// <inheritdoc />
        protected override void Dispose(bool disposing)
        {
            if (disposing) _rows.Dispose();
            base.Dispose(disposing);
        }
    }
}
