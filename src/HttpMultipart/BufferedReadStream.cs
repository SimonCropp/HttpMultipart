// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// Vendored from dotnet/aspnetcore, src/Http/WebUtilities, and adapted to this project's conventions.

namespace HttpMultipart;

using System;
using System.Buffers;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// A Stream that wraps another stream and allows reading lines. The data is buffered in memory.
/// </summary>
sealed class BufferedReadStream :
    Stream
{
    const byte cr = (byte)'\r';
    const byte lf = (byte)'\n';

    Stream inner;
    byte[] buffer;
    ArrayPool<byte> bytePool;
    int bufferOffset;
    int bufferCount;
    bool disposed;

    readonly bool leaveOpen;

    /// <summary>Creates a new stream, which disposes <paramref name="inner"/> along with itself.</summary>
    public BufferedReadStream(Stream inner, int bufferSize)
        : this(inner, bufferSize, leaveOpen: false)
    {
    }

    /// <summary>
    /// Creates a new stream. With <paramref name="leaveOpen"/>, disposing returns the pooled buffer but
    /// leaves <paramref name="inner"/> open — which is what lets a reader that does not own the stream
    /// it was handed still return its buffer.
    /// </summary>
    public BufferedReadStream(Stream inner, int bufferSize, bool leaveOpen)
    {
        this.inner = inner;
        this.leaveOpen = leaveOpen;
        bytePool = ArrayPool<byte>.Shared;
        buffer = bytePool.Rent(bufferSize);
    }

    /// <summary>The currently buffered data.</summary>
    public ArraySegment<byte> BufferedData =>
        new(buffer, bufferOffset, bufferCount);

    public override bool CanRead => inner.CanRead || bufferCount > 0;

    public override bool CanSeek => inner.CanSeek;

    public override bool CanTimeout => inner.CanTimeout;

    public override bool CanWrite => inner.CanWrite;

    public override long Length => inner.Length;

    public override long Position
    {
        get => inner.Position - bufferCount;
        set
        {
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Position must be positive.");
            }

            if (value == Position)
            {
                return;
            }

            // Backwards?
            if (value <= inner.Position)
            {
                // Forward within the buffer?
                // Kept in long: cast to int first, a backward seek of 2^32 on a stream this size
                // truncates to zero and silently takes the branch below without moving anything.
                var innerOffset = inner.Position - value;
                if (innerOffset <= bufferCount)
                {
                    // Yes, just skip some of the buffered data.
                    bufferOffset += bufferCount - (int) innerOffset;
                    bufferCount = (int) innerOffset;
                }
                else
                {
                    // No, reset the buffer.
                    bufferOffset = 0;
                    bufferCount = 0;
                    inner.Position = value;
                }
            }
            else
            {
                // Forward, reset the buffer.
                bufferOffset = 0;
                bufferCount = 0;
                inner.Position = value;
            }
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        if (origin == SeekOrigin.Begin)
        {
            Position = offset;
        }
        else if (origin == SeekOrigin.Current)
        {
            Position += offset;
        }
        else
        {
            Position = Length + offset;
        }

        return Position;
    }

    public override void SetLength(long value) =>
        inner.SetLength(value);

    protected override void Dispose(bool disposing)
    {
        if (!disposed)
        {
            disposed = true;
            bytePool.Return(buffer);

            if (disposing &&
                !leaveOpen)
            {
                inner.Dispose();
            }
        }
    }

    public override void Flush() =>
        inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) =>
        inner.FlushAsync(cancellationToken);

    public override void Write(byte[] buffer, int offset, int count) =>
        inner.Write(buffer, offset, count);

    public override void Write(ReadOnlySpan<byte> buffer) =>
        inner.Write(buffer);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken) =>
        inner.WriteAsync(buffer, cancellationToken);

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        inner.WriteAsync(buffer, offset, count, cancellationToken);

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        CheckDisposed();

        if (bufferCount > 0)
        {
            return DrainBuffer(buffer.AsSpan(offset, count));
        }

        // Forward to the matching inner overload. Going through Read(Span<byte>) would fall back
        // to Stream's rent-and-copy shim if the inner stream doesn't override it.
        return inner.Read(buffer, offset, count);
    }

    /// <remarks>
    /// Overridden rather than left to the base <see cref="Stream"/> shim, which rents an array, calls
    /// the <c>byte[]</c> overload and copies into the span. Both read paths in
    /// <c>MultipartReaderStream</c> call this one, so without it every read pays a pooled array and a
    /// full extra copy of the payload.
    /// </remarks>
    public override int Read(Span<byte> buffer)
    {
        CheckDisposed();

        if (bufferCount > 0)
        {
            return DrainBuffer(buffer);
        }

        return inner.Read(buffer);
    }

    int DrainBuffer(Span<byte> buffer)
    {
        var toCopy = Math.Min(bufferCount, buffer.Length);
        this.buffer.AsSpan(bufferOffset, toCopy).CopyTo(buffer);
        bufferOffset += toCopy;
        bufferCount -= toCopy;
        return toCopy;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        CheckDisposed();
        // Drain buffer.
        if (bufferCount > 0)
        {
            var toCopy = Math.Min(bufferCount, buffer.Length);
            this.buffer.AsMemory(bufferOffset, toCopy).CopyTo(buffer);
            bufferOffset += toCopy;
            bufferCount -= toCopy;
            return toCopy;
        }

        return await inner.ReadAsync(buffer, cancellationToken);
    }

    /// <summary>Ensures that the buffer is not empty.</summary>
    public bool EnsureBuffered()
    {
        CheckDisposed();
        if (bufferCount > 0)
        {
            return true;
        }

        // Downshift to make room.
        bufferOffset = 0;
        bufferCount = inner.Read(buffer, 0, buffer.Length);
        return bufferCount > 0;
    }

    /// <summary>Ensures that the buffer is not empty.</summary>
    public async Task<bool> EnsureBufferedAsync(CancellationToken cancel)
    {
        CheckDisposed();
        if (bufferCount > 0)
        {
            return true;
        }

        // Downshift to make room.
        bufferOffset = 0;
        bufferCount = await inner.ReadAsync(buffer.AsMemory(), cancel);
        return bufferCount > 0;
    }

    /// <summary>Ensures that a minimum amount of buffered data is available.</summary>
    public bool EnsureBuffered(int minCount)
    {
        CheckDisposed();
        if (minCount > buffer.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(minCount), minCount, "The value must be smaller than the buffer size: " + buffer.Length);
        }

        while (bufferCount < minCount)
        {
            // Downshift to make room.
            if (bufferOffset > 0)
            {
                if (bufferCount > 0)
                {
                    Buffer.BlockCopy(buffer, bufferOffset, buffer, 0, bufferCount);
                }

                bufferOffset = 0;
            }

            var read = inner.Read(buffer, bufferOffset + bufferCount, buffer.Length - bufferCount - bufferOffset);
            bufferCount += read;
            if (read == 0)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Ensures that a minimum amount of buffered data is available.</summary>
    public async Task<bool> EnsureBufferedAsync(int minCount, CancellationToken cancel)
    {
        CheckDisposed();
        if (minCount > buffer.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(minCount), minCount, "The value must be smaller than the buffer size: " + buffer.Length);
        }

        while (bufferCount < minCount)
        {
            // Downshift to make room.
            if (bufferOffset > 0)
            {
                if (bufferCount > 0)
                {
                    Buffer.BlockCopy(buffer, bufferOffset, buffer, 0, bufferCount);
                }

                bufferOffset = 0;
            }

            var read = await inner.ReadAsync(buffer.AsMemory(bufferOffset + bufferCount, buffer.Length - bufferCount - bufferOffset), cancel);
            bufferCount += read;
            if (read == 0)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Takes the line at the front of the buffered data, without its CRLF, if all of it is already
    /// buffered. Otherwise returns false and consumes nothing, leaving the line to
    /// <see cref="ReadLine"/> or <see cref="ReadLineAsync"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A section's headers and the rest of a boundary line are nearly always buffered whole, so this is
    /// how they are read: straight from the buffer, where the general path copies every line into a
    /// <see cref="MemoryStream"/> first. The returned span is valid until the next read.
    /// </para>
    /// <para>
    /// The general path counts the CR against <paramref name="lengthLimit"/> and not the LF, so a line
    /// it would refuse is left to it here, to be refused with the same message.
    /// </para>
    /// </remarks>
    public bool TryTakeBufferedLine(int lengthLimit, out ReadOnlySpan<byte> line)
    {
        CheckDisposed();
        var buffered = buffer.AsSpan(bufferOffset, bufferCount);
        var end = buffered.IndexOf("\r\n"u8);
        if (end < 0 ||
            end >= lengthLimit)
        {
            line = default;
            return false;
        }

        line = buffered[..end];
        bufferOffset += end + 2;
        bufferCount -= end + 2;
        return true;
    }

    /// <summary>
    /// <see cref="TryTakeBufferedLine"/>, decoded. An async caller uses this one, since it cannot hold
    /// the span.
    /// </summary>
    public bool TryReadBufferedLine(int lengthLimit, out string line)
    {
        if (TryTakeBufferedLine(lengthLimit, out var bytes))
        {
            line = Encoding.UTF8.GetString(bytes);
            return true;
        }

        line = "";
        return false;
    }

    /// <summary>
    /// Reads a line. A line is defined as a sequence of characters followed by a carriage return
    /// immediately followed by a line feed. The resulting string does not contain the terminating
    /// carriage return and line feed.
    /// </summary>
    public string ReadLine(int lengthLimit)
    {
        if (TryReadBufferedLine(lengthLimit, out var line))
        {
            return line;
        }

        using var builder = new MemoryStream(200);
        bool foundCr = false, foundCrlf = false;
        var lineLength = 0;

        while (!foundCrlf && EnsureBuffered())
        {
            ProcessLineChar(builder, ref lineLength, lengthLimit, ref foundCr, ref foundCrlf);
        }

        return DecodeLine(builder, foundCrlf);
    }

    /// <summary>
    /// Reads a line. A line is defined as a sequence of characters followed by a carriage return
    /// immediately followed by a line feed. The resulting string does not contain the terminating
    /// carriage return and line feed.
    /// </summary>
    public async Task<string> ReadLineAsync(int lengthLimit, CancellationToken cancel)
    {
        if (TryReadBufferedLine(lengthLimit, out var line))
        {
            return line;
        }

        using var builder = new MemoryStream(200);
        bool foundCr = false, foundCrlf = false;
        var lineLength = 0;

        while (!foundCrlf && await EnsureBufferedAsync(cancel))
        {
            ProcessLineChar(builder, ref lineLength, lengthLimit, ref foundCr, ref foundCrlf);
        }

        return DecodeLine(builder, foundCrlf);
    }

    void ProcessLineChar(MemoryStream builder, ref int lineLength, int lengthLimit, ref bool foundCr, ref bool foundCrlf)
    {
        var writeCount = 0;
        while (bufferCount > 0)
        {
            var b = buffer[bufferOffset];
            bufferOffset++;
            bufferCount--;
            writeCount++;
            if (b == lf && foundCr)
            {
                builder.Write(buffer.AsSpan(bufferOffset - writeCount, writeCount));
                lineLength += writeCount;
                foundCrlf = true;
                return;
            }

            foundCr = b == cr;

            // lineLength is the cumulative length of the line accumulated by previous invocations of
            // this method (one per buffer refill), and writeCount holds the bytes consumed from the
            // current buffer that have not been flushed yet. Comparing the cumulative total against
            // the limit ensures the limit is enforced even when a single line spans multiple buffers.
            if (lineLength + writeCount > lengthLimit)
            {
                throw new InvalidDataException($"Line length limit {lengthLimit} exceeded.");
            }
        }

        builder.Write(buffer.AsSpan(bufferOffset - writeCount, writeCount));
        lineLength += writeCount;
    }

    static string DecodeLine(MemoryStream builder, bool foundCrlf)
    {
        // Drop the final CRLF, if any.
        var length = foundCrlf ? builder.Length - 2 : builder.Length;
        return Encoding.UTF8.GetString(builder.GetBuffer(), 0, (int)length);
    }

    void CheckDisposed() =>
        ObjectDisposedException.ThrowIf(disposed, this);
}
