using System.Collections.Immutable;
using System.Composition;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Magnitudo.CodeFixes;

/// <summary>
///     Fixes QNT009 by adding the attribute that the diagnostic names.
/// </summary>
/// <remarks>
///     The fix adds a new attribute list and never merges into an existing one. A return target is written as
///     <c>[return: Quantity("id")]</c>. A positional record parameter can need two lists, <c>[Quantity("id")]</c>
///     for the parameter and <c>[property: Quantity("id")]</c> for the generated property. The attribute uses the short
///     name when the file has <c>using Magnitudo;</c>. Otherwise it uses the full name <c>Magnitudo.Quantity</c>, and
///     the fix adds no using directive.
///     <para>
///         The attributes stay on the line of the parameter. A positional record with two or more parameters on one
///         line moves each parameter to its own line when the changed line is longer than <see cref="MaxLineWidth" />.
///         A list that already spans several lines keeps its layout.
///     </para>
///     <para>
///         Fix All edits whole documents. It adds every attribute and reflows each parameter list once, so the
///         edits to separate parameters of one record cannot conflict.
///     </para>
/// </remarks>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(QuantityAttributeCodeFixProvider)), Shared]
public sealed class QuantityAttributeCodeFixProvider : CodeFixProvider
{
    /// <inheritdoc />
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create("QNT009");

    /// <summary>
    ///     The widest line, in characters, that the fix leaves on one line before it reflows a record parameter list.
    /// </summary>
    /// <remarks>
    ///     120 is the common limit of C# style guides and of the default IDE wrap guide. A line that crosses it does
    ///     not fit beside the other tools in a split editor, and a diff of the line shows one long change.
    /// </remarks>
    internal const int MaxLineWidth = 120;

    private readonly static SyntaxAnnotation ChangedAnnotation = new("Magnitudo.QuantityAttributeFix");

    private readonly static FixAllProvider FixAll = FixAllProvider.Create(
        (context, document, diagnostics) => FixDocumentAsync(document, diagnostics, context.CancellationToken)!);

    /// <inheritdoc />
    public override FixAllProvider GetFixAllProvider()
    {
        return FixAll;
    }

    /// <inheritdoc />
    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var diagnostic = context.Diagnostics[0];
        var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        if (root is null || GetEdit(root, diagnostic) is not { } edit)
            return;

        var title = "Add " + string.Join(
            " and ",
            edit.Targets.Select(
                item => "[" + (item is null ? string.Empty : item + ": ") + edit.Attribute + "(\"" + edit.Id + "\")]"));

        context.RegisterCodeFix(
            CodeAction.Create(
                title,
                token => FixDocumentAsync(context.Document, ImmutableArray.Create(diagnostic), token)!,
                "QNT009.AddAttribute"),
            diagnostic);
    }

    private sealed class Edit
    {
        internal Edit(SyntaxNode declaration, string attribute, string id, List<string?> targets)
        {
            Declaration = declaration;
            Attribute = attribute;
            Id = id;
            Targets = targets;
        }

        internal SyntaxNode Declaration { get; }
        internal string Attribute { get; }
        internal string Id { get; }
        internal List<string?> Targets { get; }
    }

    /// <summary>
    ///     Reads a diagnostic into the declaration to change and the attribute lists to add.
    /// </summary>
    /// <returns>The edit, or <see langword="null" /> when the diagnostic carries no usable data.</returns>
    private static Edit? GetEdit(SyntaxNode root, Diagnostic diagnostic)
    {
        if (!diagnostic.Properties.TryGetValue(CodeFixHelpers.Attribute, out var attribute) ||
            !diagnostic.Properties.TryGetValue(CodeFixHelpers.QuantityId, out var id) ||
            !diagnostic.Properties.TryGetValue(CodeFixHelpers.Target, out var target) ||
            attribute is null || id is null)
            return null;

        var type = root.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true);
        var declaration = FindDeclaration(type, target);
        if (declaration is null)
            return null;

        // Both keys are absent for a plain parameter, which always needs its own attribute.
        var addProperty = diagnostic.Properties.TryGetValue(CodeFixHelpers.RecordProperty, out var recordProperty) &&
                          recordProperty == "true";
        var addParameter = !diagnostic.Properties.TryGetValue(CodeFixHelpers.ParameterMissing, out var missing) ||
                           missing != "false";

        var targets = new List<string?>();
        if (addParameter)
            targets.Add(target == "return" ? "return" : null);

        if (addProperty)
            targets.Add("property");

        return new Edit(declaration, attribute, id, targets);
    }

    /// <summary>
    ///     Applies the edits of all diagnostics to one document and reflows the record parameter lists that grew.
    /// </summary>
    /// <remarks>
    ///     The edits replace nodes in one pass, so a method and its parameters can both change. Reflow runs after the
    ///     edits, because only then is the final line width known. Two diagnostics for one declaration give one edit.
    /// </remarks>
    private static async Task<Document?> FixDocumentAsync(
        Document document, ImmutableArray<Diagnostic> diagnostics, CancellationToken token)
    {
        var root = await document.GetSyntaxRootAsync(token).ConfigureAwait(false);
        if (root is null)
            return null;

        var edits = new Dictionary<SyntaxNode, Edit>();
        foreach (var diagnostic in diagnostics)
        {
            if (GetEdit(root, diagnostic) is { } edit && !edits.ContainsKey(edit.Declaration))
                edits.Add(edit.Declaration, edit);
        }

        if (edits.Count == 0)
            return document;

        // Both values depend only on the document, so each pass reads them once and not once per edit.
        var endOfLine = CodeFixHelpers.GetEndOfLine(root);
        var hasUsing = HasMagnitudoUsing(root);
        var changed = root.ReplaceNodes(
            edits.Keys,
            (original, rewritten) =>
            {
                var edit = edits[original];
                return AddAttributes(rewritten, edit.Attribute, edit.Id, edit.Targets, endOfLine, hasUsing)
                    .WithAdditionalAnnotations(ChangedAnnotation);
            });

        return document.WithSyntaxRoot(Reflow(changed, endOfLine));
    }

    /// <summary>
    ///     Puts each parameter of a changed record parameter list on its own line when the line is too wide.
    /// </summary>
    private static SyntaxNode Reflow(SyntaxNode root, string endOfLine)
    {
        var text = root.GetText();
        var lists = new Dictionary<ParameterListSyntax, ParameterListSyntax>();
        bool? tabs = null;
        foreach (var node in root.GetAnnotatedNodes(ChangedAnnotation))
        {
            if (node is not ParameterSyntax { Parent: ParameterListSyntax { Parent: RecordDeclarationSyntax } list } ||
                lists.ContainsKey(list))
                continue;

            // One parameter cannot spread over lines, and a list with line breaks keeps its layout.
            if (list.Parameters.Count < 2 || list.ToString().Contains('\n'))
                continue;

            var line = text.Lines.GetLineFromPosition(list.CloseParenToken.SpanStart);
            if (line.Span.Length <= MaxLineWidth)
                continue;

            tabs ??= UsesTabs(text);
            lists.Add(list, Spread(list, text, line, tabs.Value, endOfLine));
        }

        return lists.Count == 0 ? root : root.ReplaceNodes(lists.Keys, (original, _) => lists[original]);
    }

    /// <summary>
    ///     Returns <see langword="true" /> when any line of the document starts with a tab.
    /// </summary>
    /// <remarks>
    ///     The scan reads one character per line and allocates nothing. It does not skip string literals or
    ///     comments, so a continuation line of a multi-line string that starts with a tab counts as indentation.
    /// </remarks>
    private static bool UsesTabs(SourceText text)
    {
        foreach (var line in text.Lines)
        {
            if (line.Start < text.Length && text[line.Start] == '\t')
                return true;
        }

        return false;
    }

    private static ParameterListSyntax Spread(
        ParameterListSyntax list, SourceText text, TextLine line, bool tabs, string endOfLine)
    {
        var lineText = text.ToString(line.Span);
        var indentation = new string(lineText.TakeWhile(character => character is ' ' or '\t').ToArray());

        // A file that indents with tabs gets a tab, and any other file gets four spaces.
        var unit = tabs || indentation.Contains('\t') ? "\t" : "    ";

        var lead = SyntaxFactory.EndOfLine(endOfLine);
        var parameters = new List<SyntaxNodeOrToken>();

        // A comment after `(` or `,` on the same line, as in `/* name */ float a`, belongs to the next parameter. It
        // moves with that parameter to the new line and keeps one space before the parameter.
        var carried = TrimWhitespace(list.OpenParenToken.TrailingTrivia);
        foreach (var item in list.Parameters.GetWithSeparators())
        {
            if (item.IsToken)
            {
                carried = TrimWhitespace(item.AsToken().TrailingTrivia);
                parameters.Add(item.AsToken().WithTrailingTrivia(SyntaxFactory.TriviaList()));
                continue;
            }

            var parameter = item.AsNode()!;
            var first = parameter.GetFirstToken();
            var trivia = SyntaxFactory.TriviaList(lead, SyntaxFactory.Whitespace(indentation + unit))
                .AddRange(carried)
                .AddRange(carried.Count > 0 ? new[] { SyntaxFactory.Whitespace(" ") } : Array.Empty<SyntaxTrivia>())
                .AddRange(first.LeadingTrivia.SkipWhile(item => item.IsKind(SyntaxKind.WhitespaceTrivia)));

            var last = parameter.GetLastToken();
            var spread = parameter.ReplaceTokens(
                new[] { first, last }.Distinct(),
                (token, _) => token == first && token == last
                    ? token.WithLeadingTrivia(trivia).WithTrailingTrivia(TrimWhitespace(token.TrailingTrivia))
                    : token == first
                        ? token.WithLeadingTrivia(trivia)
                        : token.WithTrailingTrivia(TrimWhitespace(token.TrailingTrivia)));

            parameters.Add(spread);
        }

        return list
            .WithOpenParenToken(list.OpenParenToken.WithTrailingTrivia(SyntaxFactory.TriviaList()))
            .WithParameters(SyntaxFactory.SeparatedList<ParameterSyntax>(parameters));
    }

    /// <summary>
    ///     Removes the whitespace before the first and after the last non-whitespace trivia.
    /// </summary>
    private static SyntaxTriviaList TrimWhitespace(SyntaxTriviaList trivia)
    {
        var items = trivia.SkipWhile(item => item.IsKind(SyntaxKind.WhitespaceTrivia)).Reverse()
            .SkipWhile(item => item.IsKind(SyntaxKind.WhitespaceTrivia)).Reverse();

        return SyntaxFactory.TriviaList(items);
    }

    /// <summary>
    ///     Finds the declaration that owns the type the diagnostic points at.
    /// </summary>
    private static SyntaxNode? FindDeclaration(SyntaxNode type, string? target)
    {
        var parent = type.Parent;
        while (parent is RefTypeSyntax or NullableTypeSyntax && target != "parameter")
            parent = parent.Parent;

        if (target == "parameter")
            return parent as ParameterSyntax;

        return parent switch
        {
            VariableDeclarationSyntax { Parent: FieldDeclarationSyntax field } => field,
            PropertyDeclarationSyntax property => property,
            IndexerDeclarationSyntax indexer => indexer,
            MethodDeclarationSyntax method => method,
            DelegateDeclarationSyntax @delegate => @delegate,
            OperatorDeclarationSyntax @operator => @operator,
            ConversionOperatorDeclarationSyntax conversion => conversion,
            _ => null
        };
    }

    private static SyntaxNode AddAttributes(
        SyntaxNode declaration, string attribute, string id, List<string?> targets, string endOfLine,
        bool hasUsing)
    {
        var name = hasUsing ? attribute : "Magnitudo." + attribute;
        var additions = new List<AttributeListSyntax>();
        foreach (var target in targets)
        {
            // Parsed nodes carry no elastic trivia, so the formatter that runs after a code action leaves the
            // spacing between adjacent lists alone.
            var text = "[" + (target is null ? string.Empty : target + ": ") + name + "(" +
                       SyntaxFactory.Literal(id).Text + ")]";
            var list = SyntaxFactory.ParseParameterList("(" + text + " int p)").Parameters[0].AttributeLists[0]
                .WithoutTrivia();

            additions.Add(list);
        }

        var firstToken = declaration.GetFirstToken();
        var leading = firstToken.LeadingTrivia;
        var lists = declaration switch
        {
            ParameterSyntax parameter => parameter.AttributeLists,
            MemberDeclarationSyntax member => member.AttributeLists,
            _ => default
        };

        // A parameter keeps the attribute on its line. A member that starts its line gets its own line at its own
        // indentation. A member that shares a line with other code, as in `class C { float x; }`, keeps the attribute
        // inline. With existing lists, the line break after the last list decides, because the first list starts
        // its line even in `[Obsolete] public Pascal G;`.
        var inline = declaration is ParameterSyntax ||
                     (lists.Count > 0
                         ? !EndsLine(lists[lists.Count - 1].GetLastToken())
                         : !StartsOwnLine(firstToken));
        var indentation = leading.Reverse().TakeWhile(trivia => trivia.IsKind(SyntaxKind.WhitespaceTrivia)).Take(1);
        var separator = inline
            ? SyntaxFactory.TriviaList(SyntaxFactory.Whitespace(" "))
            : SyntaxFactory.TriviaList(SyntaxFactory.EndOfLine(endOfLine));

        if (lists.Count > 0)
        {
            var added = additions.Select(
                list => list.WithLeadingTrivia(inline ? default : SyntaxFactory.TriviaList(indentation))
                    .WithTrailingTrivia(separator));

            return declaration switch
            {
                ParameterSyntax parameter => parameter.WithAttributeLists(parameter.AttributeLists.AddRange(added)),
                _ => ((MemberDeclarationSyntax)declaration).WithAttributeLists(lists.AddRange(added))
            };
        }

        var fresh = additions.Select(
            (list, index) => (index == 0 ? list.WithLeadingTrivia(leading) : list.WithLeadingTrivia(
                inline ? default : SyntaxFactory.TriviaList(indentation)))
                .WithTrailingTrivia(separator));

        var stripped = declaration.ReplaceToken(
            firstToken,
            firstToken.WithLeadingTrivia(inline ? default : SyntaxFactory.TriviaList(indentation)));

        var freshLists = SyntaxFactory.List(fresh);
        return stripped switch
        {
            ParameterSyntax parameter => parameter.WithAttributeLists(freshLists),
            _ => ((MemberDeclarationSyntax)stripped).WithAttributeLists(freshLists)
        };
    }

    /// <summary>
    ///     Returns <see langword="true" /> when a line break ends the trailing trivia of the token.
    /// </summary>
    private static bool EndsLine(SyntaxToken token)
    {
        return token.TrailingTrivia.LastOrDefault().IsKind(SyntaxKind.EndOfLineTrivia);
    }

    /// <summary>
    ///     Returns <see langword="true" /> when only whitespace separates the token from the start of its line.
    /// </summary>
    private static bool StartsOwnLine(SyntaxToken token)
    {
        foreach (var trivia in token.LeadingTrivia.Reverse())
        {
            if (trivia.IsKind(SyntaxKind.WhitespaceTrivia))
                continue;

            // End-of-line trivia, line comments, documentation comments, and directives all end with a line break.
            return trivia.ToFullString().EndsWith("\n", StringComparison.Ordinal);
        }

        var previous = token.GetPreviousToken();
        return previous.IsKind(SyntaxKind.None) ||
               previous.TrailingTrivia.LastOrDefault().IsKind(SyntaxKind.EndOfLineTrivia);
    }

    private static bool HasMagnitudoUsing(SyntaxNode root)
    {
        return root.DescendantNodes()
            .OfType<UsingDirectiveSyntax>()
            .Any(directive => directive.Alias is null &&
                              directive.StaticKeyword.IsKind(SyntaxKind.None) &&
                              directive.Name?.ToString() == "Magnitudo");
    }
}
