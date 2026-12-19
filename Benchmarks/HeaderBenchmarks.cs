using BenchmarkDotNet.Attributes;

namespace Benchmarks;

/// <summary>
/// What each header line costs, apart from the rest of a section. <c>SectionBenchmarks</c> parts carry
/// one header; these carry one, four or eight, so the growth across the arms is the cost of a line.
/// </summary>
/// <remarks>
/// The parts are the same in every arm apart from their headers, so the difference between the
/// one-header and eight-header arms, divided by seven thousand, is what a header line costs to read.
/// </remarks>
[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, iterationCount: 10)]
public class HeaderBenchmarks
{
    const int parts = 1000;

    byte[] body = null!;
    string boundary = null!;

    [Params(1, 4, 8)]
    public int Headers { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        (body, boundary) = Bodies.ManyHeaders(parts, Headers);

        // The body is hand-assembled, so check it reads back as intended before measuring it.
        using var reader = new MultipartReader(boundary, new MemoryStream(body));
        var section = reader.ReadNextSectionAsync().GetAwaiter().GetResult();
        if (section?.Headers?.Count != Headers)
        {
            throw new InvalidOperationException($"Expected {Headers} headers, read {section?.Headers?.Count}.");
        }
    }

    [Benchmark(Description = "read 1000 sections, draining each body")]
    public async Task<int> ReadAll()
    {
        using var reader = new MultipartReader(boundary, new MemoryStream(body));
        var count = 0;
        while (await reader.ReadNextSectionAsync() is {} section)
        {
            await section.Body.CopyToAsync(System.IO.Stream.Null);
            count += section.Headers!.Count;
        }

        return count;
    }
}
