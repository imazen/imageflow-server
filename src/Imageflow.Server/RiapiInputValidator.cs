using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Imageflow.Server
{
    internal sealed class InvalidImageCommandException : ArgumentException
    {
        public InvalidImageCommandException(string message) : base(message) { }
    }

    internal sealed class InputTooLargeException : InvalidOperationException
    {
        public InputTooLargeException(string message) : base(message) { }
    }

    /// <summary>
    /// Targeted managed-side guard against known native RIAPI parsing DoS/panic edge cases
    /// (unbounded comma-separated lists on list-parsed RIAPI keys, and unparseable command URIs).
    /// Deliberately does NOT cap total URL length or inspect non-RIAPI keys such as referrers,
    /// UTM parameters, or authentication tokens.
    /// </summary>
    internal static class RiapiInputValidator
    {
        internal const int MaxRiapiListCommas = 16;
        internal const int MaxRiapiListValueLength = 512;
        internal const int MaxCommaSeparatedNames = 32;

        // Every RIAPI key parsed via split(',') in imageflow_riapi/src/ir4/parsing.rs.
        private static readonly HashSet<string> CommaListRiapiKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "c",
            "crop",
            "s.roundcorners",
            "c.gravity",
            "anchor",
        };

        internal static void ValidateCommaSeparatedNames(string key, string value)
        {
            if (string.IsNullOrEmpty(value)) return;
            var commas = CountCommasUpTo(value, MaxCommaSeparatedNames + 1);
            if (commas > MaxCommaSeparatedNames)
            {
                throw new InvalidImageCommandException(
                    $"Query parameter '{key}' contains too many comma-separated entries (maximum {MaxCommaSeparatedNames + 1}).");
            }
        }

        internal static void ValidateCommandQuery(IReadOnlyDictionary<string, string> query, string serializedCommandString)
        {
            if (query != null)
            {
                foreach (var kvp in query)
                {
                    if (string.IsNullOrEmpty(kvp.Key) || string.IsNullOrEmpty(kvp.Value))
                    {
                        continue;
                    }

                    if (CommaListRiapiKeys.Contains(kvp.Key))
                    {
                        if (kvp.Value.Length > MaxRiapiListValueLength)
                        {
                            throw new InvalidImageCommandException(
                                $"RIAPI parameter '{kvp.Key}' exceeds maximum allowed length ({MaxRiapiListValueLength} characters).");
                        }

                        var commas = CountCommasUpTo(kvp.Value, MaxRiapiListCommas + 1);
                        if (commas > MaxRiapiListCommas)
                        {
                            throw new InvalidImageCommandException(
                                $"RIAPI parameter '{kvp.Key}' contains too many comma-separated values (maximum {MaxRiapiListCommas + 1}).");
                        }
                    }
                    else if (kvp.Key.Equals("watermark", StringComparison.OrdinalIgnoreCase) ||
                             kvp.Key.Equals("preset", StringComparison.OrdinalIgnoreCase))
                    {
                        ValidateCommaSeparatedNames(kvp.Key, kvp.Value);
                    }
                }
            }

            if (!string.IsNullOrEmpty(serializedCommandString))
            {
                if (!Uri.TryCreate("https://fakeurl/img.jpg?" + serializedCommandString, UriKind.Absolute, out _))
                {
                    throw new InvalidImageCommandException("The serialized image command string is not a valid URI query.");
                }
            }
        }

        private static int CountCommasUpTo(string value, int limit)
        {
            var count = 0;
            for (var i = 0; i < value.Length; i++)
            {
                if (value[i] == ',')
                {
                    count++;
                    if (count >= limit) return count;
                }
            }
            return count;
        }
    }

    /// <summary>
    /// Wraps a source stream and fails immediately if more than <see cref="_maxBytes"/> are read,
    /// protecting all decoders (even on non-seekable streams) against oversized input bombs.
    /// </summary>
    internal sealed class BoundedReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _maxBytes;
        private long _totalRead;

        public BoundedReadStream(Stream inner, long maxBytes)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _maxBytes = maxBytes;
            if (inner.CanSeek && inner.Length - inner.Position > maxBytes)
            {
                throw new InputTooLargeException(
                    $"Source image exceeds maximum allowed size of {maxBytes} bytes.");
            }
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private void Account(int bytesRead)
        {
            if (bytesRead <= 0) return;
            _totalRead += bytesRead;
            if (_totalRead > _maxBytes)
            {
                throw new InputTooLargeException(
                    $"Source image exceeds maximum allowed size of {_maxBytes} bytes.");
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = _inner.Read(buffer, offset, count);
            Account(read);
            return read;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var read = await _inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            Account(read);
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            Account(read);
            return read;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
