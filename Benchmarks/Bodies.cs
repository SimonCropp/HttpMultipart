using System.Text;

namespace Benchmarks;

/// <summary>
/// Builds the multipart bodies the benchmarks read. They are written with <see cref="MultipartWriter"/>
/// rather than hand-assembled, so what is measured is a body the writer in this package actually
/// produces, and a framing bug could not quietly make the reader's job easier.
/// </summary>
static class Bodies
{
    /// <summary>A body of one part of <paramref name="size"/> bytes.</summary>
    public static (byte[] Body, string Boundary) OnePart(int size, bool declareLength = false)
    {
        var content = new byte[size];
        // Content that is not all one byte, and never contains a CR, so the reader's partial-boundary
        // scan finds no false positives to skew the measurement either way.
        for (var i = 0; i < content.Length; i++)
        {
            content[i] = (byte) ('a' + i % 26);
        }

        var stream = new MemoryStream();
        var writer = MultipartWriter.Create(stream);
        if (declareLength)
        {
            writer.WritePart("application/octet-stream", content).GetAwaiter().GetResult();
        }
        else
        {
            writer.OpenPart("application/octet-stream").GetAwaiter().GetResult();
            stream.Write(content);
        }

        writer.Terminate().GetAwaiter().GetResult();
        return (stream.ToArray(), writer.Boundary);
    }

    /// <summary>
    /// A body of one part of <paramref name="size"/> bytes of CRLF-terminated lines. The boundary scan
    /// looks for the delimiter's leading CR first, so this is the shape where it finds a candidate every
    /// line and has to compare, rather than sailing through content that holds no CR at all.
    /// </summary>
    public static (byte[] Body, string Boundary) OneTextPart(int size)
    {
        var line = Encoding.UTF8.GetBytes(new string('x', 38) + "\r\n");
        var content = new byte[size];
        for (var i = 0; i < content.Length; i++)
        {
            content[i] = line[i % line.Length];
        }

        var stream = new MemoryStream();
        var writer = MultipartWriter.Create(stream);
        writer.OpenPart("text/plain").GetAwaiter().GetResult();
        stream.Write(content);
        writer.Terminate().GetAwaiter().GetResult();
        return (stream.ToArray(), writer.Boundary);
    }

    /// <summary>A body of <paramref name="count"/> parts, each carrying a short line of text.</summary>
    public static (byte[] Body, string Boundary) ManyParts(int count)
    {
        var stream = new MemoryStream();
        var writer = MultipartWriter.Create(stream);
        for (var i = 0; i < count; i++)
        {
            writer.OpenPart("text/plain").GetAwaiter().GetResult();
            stream.Write(Encoding.UTF8.GetBytes($"part {i} of {count}"));
        }

        writer.Terminate().GetAwaiter().GetResult();
        return (stream.ToArray(), writer.Boundary);
    }

    // Headers a real part might carry. Each arm takes a prefix of this list, so every arm's lines are a
    // subset of the next one's, and the long Content-Disposition line is in every arm past the first.
    static readonly string[] headerLines =
    [
        "Content-Type: application/json; charset=utf-8",
        "Content-Disposition: form-data; name=\"attachment\"; filename=\"quarterly-report.json\"",
        "X-Request-Id: 0f8fad5b-d9cb-469f-a165-70867728950e",
        "Content-ID: <part@example.org>",
        "Content-Location: /items/42",
        "Content-Transfer-Encoding: binary",
        "Content-Length: 16",
        "Content-Language: en"
    ];

    /// <summary>
    /// A body of <paramref name="count"/> parts, each carrying the first <paramref name="headers"/> of
    /// <see cref="headerLines"/>.
    /// </summary>
    /// <remarks>
    /// The one body here that is hand-assembled: the writer frames a part with <c>Content-Type</c> and at
    /// most <c>Content-Length</c>, and the point of this one is the lines past that. The benchmark reads
    /// the first section back and checks it has every header, so a framing mistake here cannot pass for a
    /// cheaper read.
    /// </remarks>
    public static (byte[] Body, string Boundary) ManyHeaders(int count, int headers)
    {
        var boundary = Guid.NewGuid().ToString("N");
        var builder = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            builder.Append($"--{boundary}\r\n");
            for (var header = 0; header < headers; header++)
            {
                builder.Append($"{headerLines[header]}\r\n");
            }

            // Sixteen bytes, which is what the Content-Length line declares.
            builder.Append("\r\na row of content\r\n");
        }

        builder.Append($"--{boundary}--\r\n");
        return (Encoding.UTF8.GetBytes(builder.ToString()), boundary);
    }

    /// <summary><paramref name="count"/> CRLF-terminated header-sized lines.</summary>
    public static byte[] Lines(int count)
    {
        var builder = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            builder.Append($"{headerLines[i % headerLines.Length]}\r\n");
        }

        return Encoding.UTF8.GetBytes(builder.ToString());
    }
}
