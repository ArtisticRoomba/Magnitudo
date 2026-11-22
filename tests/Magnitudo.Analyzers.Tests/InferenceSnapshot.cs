using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Magnitudo.Analyzers.Tests;

/// <summary>
///     Collects the inferred quantities of every analyzed test compilation and writes them to a file.
/// </summary>
/// <remarks>
///     The snapshot is off unless <c>MAGNITUDO_INFERENCE_SNAPSHOT</c> names an output path. Compare two snapshots
///     with <c>eng/compare-inference.py</c> to check that a refactor keeps inference intact.
/// </remarks>
[SetUpFixture]
public sealed class InferenceSnapshot
{
    private const string VariableName = "MAGNITUDO_INFERENCE_SNAPSHOT";

    private static readonly ConcurrentDictionary<string, string[]> Entries = new(StringComparer.Ordinal);

    internal static void Record(Compilation compilation, string catalog)
    {
        if (Environment.GetEnvironmentVariable(VariableName) is null)
            return;

        var analysis = new DimensionalAnalysisAnalyzer.QuantityAnalysis(
            compilation,
            UnitCatalog.Parse([new Text("Test.magnitudo", catalog)], CancellationToken.None));

        var trees = compilation.SyntaxTrees
            .Where(tree => !tree.FilePath.Contains("QuantityAliases"))
            .ToList();

        var testName = TestContext.CurrentContext.Test.FullName;
        foreach (var tree in trees)
        {
            var key = trees.Count > 1 ? $"{testName} [{tree.FilePath}]" : testName;
            Entries[key] = analysis.DumpInference(tree, CancellationToken.None).ToArray();
        }
    }

    [OneTimeTearDown]
    public void WriteSnapshot()
    {
        var path = Environment.GetEnvironmentVariable(VariableName);
        if (string.IsNullOrEmpty(path))
            return;

        var lines = new List<string>();
        foreach (var entry in Entries.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            lines.Add("### " + entry.Key);
            lines.AddRange(entry.Value);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllLines(path, lines);
    }

    private sealed class Text : AdditionalText
    {
        private readonly SourceText _text;

        internal Text(string path, string text)
        {
            Path = path;
            _text = SourceText.From(text);
        }

        public override string Path { get; }

        public override SourceText GetText(CancellationToken cancellationToken = default)
        {
            return _text;
        }
    }
}
