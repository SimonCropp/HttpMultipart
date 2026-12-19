using BenchmarkDotNet.Attributes;

namespace Benchmarks;

/// <summary>
/// <c>BufferedReadStream</c>'s line reads on their own — what the reader calls for the rest of a
/// boundary line, and for any header line that will not fit in what is buffered.
/// </summary>
/// <remarks>
/// The 4 KB buffer is the reader's default and holds every line whole, which is the shape a section's
/// headers almost always have. The 32-byte buffer is shorter than half of the lines, so those run
/// across a refill: it is here to show that path costs about what it did.
/// </remarks>
[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, iterationCount: 10)]
public class LineBenchmarks
{
    const int lines = 1000;

    byte[] body = null!;

    [Params(4 * 1024, 32)]
    public int BufferSize { get; set; }

    [GlobalSetup]
    public void Setup() =>
        body = Bodies.Lines(lines);

    [Benchmark(Baseline = true, Description = "ReadLineAsync, 1000 lines")]
    public async Task<int> ReadLinesAsync()
    {
        using var stream = new BufferedReadStream(new MemoryStream(body), BufferSize);
        var total = 0;
        for (var i = 0; i < lines; i++)
        {
            total += (await stream.ReadLineAsync(1024, CancellationToken.None)).Length;
        }

        return total;
    }

    [Benchmark(Description = "ReadLine, 1000 lines")]
    public int ReadLines()
    {
        using var stream = new BufferedReadStream(new MemoryStream(body), BufferSize);
        var total = 0;
        for (var i = 0; i < lines; i++)
        {
            total += stream.ReadLine(1024).Length;
        }

        return total;
    }
}
