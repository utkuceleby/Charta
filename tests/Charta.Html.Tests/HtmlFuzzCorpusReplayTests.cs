using Charta.Fuzz;
using Xunit;

namespace Charta.Html.Tests;

/// <summary>
/// Replays the checked-in <c>html</c> fuzz corpus through the fuzz target's own sequence
/// (<see cref="HtmlFuzzTarget.Run"/>), so a regression shows up without libFuzzer.
/// </summary>
public class HtmlFuzzCorpusReplayTests
{
    public static TheoryData<string> CorpusFiles()
    {
        var data = new TheoryData<string>();
        var dir = Path.Combine(AppContext.BaseDirectory, "FuzzCorpus", "html");
        foreach (var file in Directory.GetFiles(dir).OrderBy(f => f, StringComparer.Ordinal))
        {
            data.Add(Path.GetFileName(file));
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(CorpusFiles))]
    public void CorpusFile_RunsWithoutUnexpectedException(string name) =>
        HtmlFuzzTarget.Run(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "FuzzCorpus", "html", name)));
}
