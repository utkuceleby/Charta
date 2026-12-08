using Charta.Fuzz;
using Xunit;

namespace Charta.PDFFiller.Tests;

/// <summary>
/// The <c>form</c> fuzz target without libFuzzer: its checked-in seed corpus replayed, and a bounded, deterministic
/// in-process mutation run over small fixtures. Both hold the target's contract (<see cref="FormFuzzTarget"/>): only
/// <see cref="PdfFormException"/> may escape the package, and no input may hang.
/// </summary>
public class FormFuzzTests
{
    private const int Seed = 20261208;
    private const int Mutations = 2_000;
    private static readonly TimeSpan PerInput = TimeSpan.FromSeconds(5);

    private static readonly string[] Fixtures = ["rl-text.pdf", "rl-checkbox.pdf", "rl-choice.pdf"];

    /// <summary>Single bytes a mutation writes besides random ones: PDF delimiters, digits and whitespace.</summary>
    private static readonly byte[] Interesting = "()<>[]/%0123456789 \n\r-.RobjendstreamTf"u8.ToArray();

    public static TheoryData<string> CorpusFiles()
    {
        var data = new TheoryData<string>();
        foreach (var file in Directory.GetFiles(CorpusDirectory).OrderBy(f => f, StringComparer.Ordinal))
        {
            data.Add(Path.GetFileName(file));
        }

        return data;
    }

    private static string CorpusDirectory => Path.Combine(AppContext.BaseDirectory, "FuzzCorpus", "form");

    [Theory]
    [MemberData(nameof(CorpusFiles))]
    public void CorpusFile_RunsWithoutUnexpectedException(string name)
    {
        var bytes = File.ReadAllBytes(Path.Combine(CorpusDirectory, name));
        RunBounded(bytes, name);
    }

    [Fact]
    public void Mutations_KeepTheContract_AndStayBounded()
    {
        var sources = Fixtures.Select(f => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Data", f))).ToArray();
        var random = new Random(Seed);
        for (var i = 0; i < Mutations; i++)
        {
            var input = Mutate(sources[i % sources.Length], random);
            RunBounded(input, $"mutation {i} (seed {Seed})");
        }
    }

    /// <summary>Runs the target on <paramref name="input"/> within <see cref="PerInput"/>; its exceptions propagate.</summary>
    private static void RunBounded(byte[] input, string what)
    {
        var task = Task.Run(() => FormFuzzTarget.Run(input));
        Assert.True(task.Wait(PerInput), $"{what} did not finish within {PerInput}");
        task.GetAwaiter().GetResult();
    }

    /// <summary>1 to 8 byte edits: a random byte, an interesting byte, or (rarely) a truncation.</summary>
    private static byte[] Mutate(byte[] source, Random random)
    {
        var bytes = (byte[])source.Clone();
        var edits = random.Next(1, 9);
        for (var e = 0; e < edits; e++)
        {
            var at = random.Next(bytes.Length);
            switch (random.Next(10))
            {
                case 0:
                    return bytes[..Math.Max(1, at)];
                case < 5:
                    bytes[at] = (byte)random.Next(256);
                    break;
                default:
                    bytes[at] = Interesting[random.Next(Interesting.Length)];
                    break;
            }
        }

        return bytes;
    }
}
