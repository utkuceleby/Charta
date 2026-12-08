using Charta.Fuzz;
using Xunit;

namespace Charta.Tests.Reading;

/// <summary>
/// Replays the checked-in <c>pdf</c> fuzz corpus through the fuzz target's own sequence
/// (<see cref="PdfFuzzTarget.Run"/>), so a regression shows up without libFuzzer.
/// </summary>
public class FuzzCorpusReplayTests
{
    public static TheoryData<string> CorpusFiles()
    {
        var data = new TheoryData<string>();
        var dir = Path.Combine(AppContext.BaseDirectory, "FuzzCorpus", "pdf");
        foreach (var file in Directory.GetFiles(dir).OrderBy(f => f, StringComparer.Ordinal))
        {
            data.Add(Path.GetFileName(file));
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(CorpusFiles))]
    public void CorpusFile_RunsWithoutUnexpectedException(string name)
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "FuzzCorpus", "pdf", name));
        PdfFuzzTarget.Run(bytes);
    }
}
