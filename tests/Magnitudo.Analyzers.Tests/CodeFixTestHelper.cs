using System.Collections.Immutable;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Magnitudo.Analyzers.Tests;

/// <summary>
///     Runs the generator, the analyzer, and a code fix provider over a source snippet in an
///     <see cref="AdhocWorkspace" />.
/// </summary>
/// <remarks>
///     The generated alias sources are documents of the project, so the aliases resolve like they do in a real build.
/// </remarks>
internal static class CodeFixTestHelper
{
    internal const string Catalog = """
                                    length | Metre | float | length=1
                                    time | Second | float | time=1
                                    temperature | Kelvin | float | temperature=1
                                    temperature64 | Kelvin64 | double | temperature=1
                                    pressure | Pascal | float | mass=1,length=-1,time=-2
                                    """;

    /// <summary>
    ///     Returns the title of each action that the provider registers for one diagnostic.
    /// </summary>
    internal static async Task<ImmutableArray<string>> GetTitles(
        CodeFixProvider provider, string source, string diagnosticId, int index = 0)
    {
        var actions = await GetActions(provider, source, diagnosticId, index);
        return actions.Select(item => item.Action.Title).ToImmutableArray();
    }

    /// <summary>
    ///     Applies the action at <paramref name="actionIndex" /> and returns the new text of the test document.
    /// </summary>
    internal static async Task<string> ApplyFix(
        CodeFixProvider provider, string source, string diagnosticId, int actionIndex = 0, int index = 0)
    {
        var actions = await GetActions(provider, source, diagnosticId, index);
        Assert.That(actions, Has.Length.GreaterThan(actionIndex), "The provider offered too few actions.");

        var operations = await actions[actionIndex].Action.GetOperationsAsync(CancellationToken.None);
        var apply = operations.OfType<ApplyChangesOperation>().Single();
        var changed = apply.ChangedSolution.GetDocument(actions[actionIndex].Document.Id)!;
        return (await changed.GetTextAsync()).ToString();
    }

    /// <summary>
    ///     Runs the Fix All action of the provider over the test document and returns the new text.
    /// </summary>
    /// <param name="provider">The provider under test.</param>
    /// <param name="source">The text of the test document.</param>
    /// <param name="diagnosticId">The diagnostic to fix.</param>
    /// <param name="equivalenceKey">The key of the action to apply everywhere, such as <c>QNT003.Cast.Kelvin</c>.</param>
    /// <param name="scope">The Fix All scope. The default is the document.</param>
    internal static async Task<string> ApplyFixAll(
        CodeFixProvider provider, string source, string diagnosticId, string equivalenceKey = "QNT009.AddAttribute",
        FixAllScope scope = FixAllScope.Document)
    {
        var (document, diagnostics) = await Analyze(source);
        var matching = diagnostics.Where(item => item.Id == diagnosticId).ToImmutableArray();
        var fixAllContext = new FixAllContext(
            document,
            provider,
            scope,
            equivalenceKey,
            new[] { diagnosticId },
            new FixedDiagnosticProvider(matching),
            CancellationToken.None);

        var action = await provider.GetFixAllProvider()!.GetFixAsync(fixAllContext);
        Assert.That(action, Is.Not.Null);

        var operations = await action!.GetOperationsAsync(CancellationToken.None);
        var apply = operations.OfType<ApplyChangesOperation>().Single();
        return (await apply.ChangedSolution.GetDocument(document.Id)!.GetTextAsync()).ToString();
    }

    /// <summary>
    ///     Calls the document-level step of the Fix All provider with the given token in the context.
    /// </summary>
    /// <remarks>
    ///     The Fix All framework checks the token before and after it calls the provider, so a full Fix All run
    ///     throws for a cancelled token even when the provider ignores the token. This helper skips the framework.
    ///     It calls the protected <c>FixAllAsync</c> method of the provider directly. The document is not parsed yet,
    ///     so the provider must pass <see cref="FixAllContext.CancellationToken" /> on to observe the cancellation.
    ///     The diagnostics come from an analyzed copy of the same text.
    /// </remarks>
    /// <param name="provider">The provider under test.</param>
    /// <param name="source">The text of the test document.</param>
    /// <param name="diagnosticId">The diagnostic to fix.</param>
    /// <param name="equivalenceKey">The key of the action to apply everywhere.</param>
    /// <param name="cancellationToken">The token of the Fix All context.</param>
    /// <returns>The fixed document, or <see langword="null" /> when the provider makes no change.</returns>
    internal static async Task<Document?> FixAllDocument(
        CodeFixProvider provider, string source, string diagnosticId, string equivalenceKey,
        CancellationToken cancellationToken)
    {
        var (_, diagnostics) = await Analyze(source);
        var matching = diagnostics.Where(item => item.Id == diagnosticId).ToImmutableArray();

        var workspace = new AdhocWorkspace();
        var document = workspace.AddProject("CancelTest", LanguageNames.CSharp).AddDocument("Test.cs", source);
        var fixAllContext = new FixAllContext(
            document,
            provider,
            FixAllScope.Document,
            equivalenceKey,
            new[] { diagnosticId },
            new FixedDiagnosticProvider(matching),
            cancellationToken);

        var method = typeof(DocumentBasedFixAllProvider).GetMethod(
            "FixAllAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        var task = (Task<Document?>)method.Invoke(
            provider.GetFixAllProvider(), new object[] { fixAllContext, document, matching })!;

        return await task;
    }

    private sealed class FixedDiagnosticProvider : FixAllContext.DiagnosticProvider
    {
        private readonly ImmutableArray<Diagnostic> _diagnostics;

        internal FixedDiagnosticProvider(ImmutableArray<Diagnostic> diagnostics)
        {
            _diagnostics = diagnostics;
        }

        public override Task<IEnumerable<Diagnostic>> GetDocumentDiagnosticsAsync(
            Document document, CancellationToken cancellationToken)
        {
            return Task.FromResult<IEnumerable<Diagnostic>>(
                _diagnostics.Where(item => item.Location.SourceTree?.FilePath == document.FilePath ||
                                           item.Location.SourceTree is not null));
        }

        public override Task<IEnumerable<Diagnostic>> GetProjectDiagnosticsAsync(
            Project project, CancellationToken cancellationToken)
        {
            return Task.FromResult<IEnumerable<Diagnostic>>(ImmutableArray<Diagnostic>.Empty);
        }

        public override Task<IEnumerable<Diagnostic>> GetAllDiagnosticsAsync(
            Project project, CancellationToken cancellationToken)
        {
            return Task.FromResult<IEnumerable<Diagnostic>>(_diagnostics);
        }
    }

    private static async Task<ImmutableArray<(CodeAction Action, Document Document)>> GetActions(
        CodeFixProvider provider, string source, string diagnosticId, int index)
    {
        var (document, diagnostics) = await Analyze(source);
        var diagnostic = diagnostics.Where(item => item.Id == diagnosticId).ElementAt(index);

        var actions = ImmutableArray.CreateBuilder<(CodeAction, Document)>();
        var context = new CodeFixContext(
            document,
            diagnostic,
            (action, _) => actions.Add((action, document)),
            CancellationToken.None);

        await provider.RegisterCodeFixesAsync(context);
        return actions.ToImmutable();
    }

    private static async Task<(Document Document, ImmutableArray<Diagnostic> Diagnostics)> Analyze(string source)
    {
        var trustedAssemblies = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        var references = trustedAssemblies
            .Append(typeof(QuantityAttribute).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToImmutableArray();

        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var seed = CSharpCompilation.Create(
            "FixTest",
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var additionalText = new InMemoryText("Test.magnitudo", Catalog);
        var driver = CSharpGeneratorDriver
            .Create([new QuantityAliasGenerator().AsSourceGenerator()], [additionalText], parseOptions)
            .RunGenerators(seed);

        var workspace = new AdhocWorkspace();
        var project = workspace.AddProject("FixTest", LanguageNames.CSharp)
            .WithCompilationOptions(seed.Options)
            .WithParseOptions(parseOptions)
            .WithMetadataReferences(references);

        var document = project.AddDocument("Test.cs", SourceText.From(source));
        project = document.Project;
        foreach (var tree in driver.GetRunResult().GeneratedTrees)
            project = project.AddDocument(Path.GetFileName(tree.FilePath), tree.GetText()).Project;

        var compilation = (await project.GetCompilationAsync())!;
        InferenceSnapshot.Record(compilation, Catalog);
        var options = new AnalyzerOptions(ImmutableArray.Create<AdditionalText>(additionalText));
        var diagnostics = await compilation
            .WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new DimensionalAnalysisAnalyzer()), options)
            .GetAnalyzerDiagnosticsAsync();

        return (project.GetDocument(document.Id)!, diagnostics);
    }

    private sealed class InMemoryText : AdditionalText
    {
        private readonly SourceText _text;

        internal InMemoryText(string path, string text)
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
