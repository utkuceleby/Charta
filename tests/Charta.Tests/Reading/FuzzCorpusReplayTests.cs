using Charta.Fuzz;
using Xunit;

namespace Charta.Tests.Reading;

/// <summary>
/// Replays the checked-in <c>pdf</c>, <c>svg</c> and <c>gpos</c> fuzz corpora through each fuzz target's own
/// sequence (<see cref="PdfFuzzTarget.Run"/>, <see cref="SvgFuzzTarget.Run"/>, <see cref="GposFuzzTarget.Run"/>),
/// so a regression shows up without libFuzzer.
/// </summary>
public class FuzzCorpusReplayTests
{
    public static TheoryData<string> CorpusFiles() => Files("pdf");

    public static TheoryData<string> SvgCorpusFiles() => Files("svg");

    public static TheoryData<string> GposCorpusFiles() => Files("gpos");

    private static TheoryData<string> Files(string target)
    {
        var data = new TheoryData<string>();
        var dir = Path.Combine(AppContext.BaseDirectory, "FuzzCorpus", target);
        foreach (var file in Directory.GetFiles(dir).OrderBy(f => f, StringComparer.Ordinal))
        {
            data.Add(Path.GetFileName(file));
        }

        return data;
    }

    private static byte[] Read(string target, string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "FuzzCorpus", target, name));

    [Theory]
    [MemberData(nameof(CorpusFiles))]
    public void CorpusFile_RunsWithoutUnexpectedException(string name) => PdfFuzzTarget.Run(Read("pdf", name));

    [Theory]
    [MemberData(nameof(SvgCorpusFiles))]
    public void SvgCorpusFile_RunsWithoutUnexpectedException(string name) => SvgFuzzTarget.Run(Read("svg", name));

    [Theory]
    [MemberData(nameof(GposCorpusFiles))]
    public void GposCorpusFile_RunsWithoutUnexpectedException(string name) => GposFuzzTarget.Run(Read("gpos", name));
}
