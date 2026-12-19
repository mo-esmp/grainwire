using System.Globalization;
using System.Text.RegularExpressions;

namespace GrainWire.Bench.Tests;

/// <remarks>
/// heap-sample.gcdump is a dump that dotnet-gcdump 10.0.750501 took of a small program holding 1,000 strings of 100 to
/// 149 characters and 1,000 byte arrays of 1,000 to 1,999 bytes; heap-sample-report.txt is its "dotnet-gcdump report".
/// The expected figures are what dotnet-gcdump's own reader (GCHeapDump, and MemoryGraph.GetHistogramByType) gives for
/// the file, read once for these tests.
/// </remarks>
public partial class HeapDumpTests
{
    private const string Sample = "heap-sample.gcdump";

    [Fact]
    public void Every_object_is_counted_at_its_own_size_so_the_types_add_up_to_the_dumps_own_total()
    {
        HeapDump dump = HeapDump.Read(Sample);
        Assert.Equal(2_123_782, dump.TotalBytes);
        Assert.Equal(5_998, dump.Objects);
        Assert.Equal(dump.TotalBytes, dump.Types.Sum(type => type.Bytes));
        Assert.Equal(dump.Objects, dump.Types.Sum(type => type.Objects));
    }

    [Fact]
    public void Strings_and_arrays_are_counted_at_their_own_sizes_not_at_the_one_size_the_report_prints_for_them()
    {
        HeapDump dump = HeapDump.Read(Sample);

        // The report prints 22 × 2,241 for these strings: 22 bytes is the size of an empty string.
        Assert.Equal(new HeapType("System.String", 2_241, 336_572), dump.Types.Single(type => type.Name == "System.String"));

        // And 1,024 × 1,000 for these arrays, whose own sizes are 1,024 to 2,024 bytes.
        Assert.Equal(new HeapType("System.Byte[] (Bytes > 1K)", 1_000, 1_523_500), dump.Types.Single(type => type.Name == "System.Byte[] (Bytes > 1K)"));
    }

    [Fact]
    public void A_dump_has_as_many_objects_of_each_type_as_its_report_and_the_same_total()
    {
        HeapDump dump = HeapDump.Read(Sample);
        string report = File.ReadAllText("heap-sample-report.txt");

        // A name can be on two lines of the report, as two types of the dump: compare the sums by name.
        Dictionary<string, long> inReport = [];
        int lines = 0;
        foreach (string line in report.Split('\n'))
        {
            Match match = TypeLine().Match(line);
            if (match.Success)
            {
                lines++;
                string name = match.Groups["type"].Value;
                inReport[name] = inReport.GetValueOrDefault(name) + long.Parse(match.Groups["count"].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture);
            }
        }

        foreach ((string name, long count) in inReport)
        {
            Assert.Equal(count, dump.Types.Where(type => type.Name == name).Sum(type => type.Objects));
        }

        Assert.Equal(138, lines);
        Assert.Contains(string.Create(CultureInfo.InvariantCulture, $"{dump.TotalBytes:N0}  GC Heap bytes"), report, StringComparison.Ordinal);
        Assert.Contains(string.Create(CultureInfo.InvariantCulture, $"{dump.Objects:N0}  GC Heap objects"), report, StringComparison.Ordinal);
    }

    [Fact]
    public void A_file_that_is_not_a_heap_dump_is_refused()
    {
        Assert.Throws<InvalidDataException>(() => HeapDump.Read(File.ReadAllBytes("heap-sample-report.txt")));
        Assert.Throws<InvalidDataException>(() => HeapDump.Read([]));
    }

    [Fact]
    public void A_heap_dump_that_is_cut_off_is_refused()
    {
        byte[] whole = File.ReadAllBytes(Sample);
        Assert.Throws<InvalidDataException>(() => HeapDump.Read(whole[..(whole.Length / 2)]));
        Assert.Throws<InvalidDataException>(() => HeapDump.Read(whole[..100]));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(16)]
    [InlineData(64)]
    [InlineData(88)]
    public void A_heap_dump_cut_off_after_its_objects_is_refused(int missing)
    {
        // The last 88 bytes follow the multipliers: the dump's own fields, its end, and the stream's table and trailer.
        byte[] whole = File.ReadAllBytes(Sample);
        Assert.Throws<InvalidDataException>(() => HeapDump.Read(whole[..^missing]));
    }

    [Fact]
    public void A_heap_dump_with_bytes_after_its_end_is_refused()
    {
        byte[] whole = File.ReadAllBytes(Sample);
        Assert.Throws<InvalidDataException>(() => HeapDump.Read([.. whole, 0, 0, 0, 0]));
    }

    [Fact]
    public void A_heap_dump_is_read_the_same_from_its_file_as_from_its_bytes()
    {
        HeapDump fromFile = HeapDump.Read(Sample);
        HeapDump fromBytes = HeapDump.Read(File.ReadAllBytes(Sample));
        Assert.Equal(fromBytes.TotalBytes, fromFile.TotalBytes);
        Assert.Equal(fromBytes.Objects, fromFile.Objects);
        Assert.Equal(fromBytes.Types, fromFile.Types);
    }

    [Fact]
    public void A_sampled_heap_dump_is_refused_since_its_objects_are_not_the_whole_heap()
    {
        // After the graph come its multipliers, 1.0 and 1.0 when nothing was sampled (dotnet-gcdump never samples).
        byte[] bytes = File.ReadAllBytes(Sample);
        byte[] unsampled = [0x00, 0x00, 0x80, 0x3F, 0x00, 0x00, 0x80, 0x3F];
        int at = bytes.AsSpan().LastIndexOf(unsampled);
        Assert.True(at > 0);
        BitConverter.GetBytes(2.0f).CopyTo(bytes, at);

        InvalidDataException refused = Assert.Throws<InvalidDataException>(() => HeapDump.Read(bytes));
        Assert.Contains("sampled", refused.Message, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"^\s*(?<bytes>\d[\d,]*)\s+(?<count>\d[\d,]*)\s+(?<type>\S.*?)(?:\s+\[[^\]]*\])?\s*$")]
    private static partial Regex TypeLine();
}
