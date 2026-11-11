using System.Collections.Immutable;
using System.Composition;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Magnitudo.CodeFixes;

/// <summary>
///     Fixes QNT009 by adding the attribute that the diagnostic names.
/// </summary>
/// <remarks>
///     The fix adds a new attribute list and never merges into an existing one. A return target is written as
///     <c>[return: Quantity("id")]</c>. A positional record parameter can need two lists, <c>[Quantity("id")]</c>
///     for the parameter and <c>[property: Quantity("id")]</c> for the generated property. The attributes stay on the
///     line of the parameter, so a long parameter list is not reflowed. The attribute uses the short name when the file has <c>using Magnitudo;</c>.
///     Otherwise it uses the full name <c>Magnitudo.Quantity</c>, and the fix adds no using directive.
/// </remarks>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(QuantityAttributeCodeFixProvider)), Shared]
public sealed class QuantityAttributeCodeFixProvider : CodeFixProvider
{
    /// <inheritdoc />
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create("QNT009");

    /// <inheritdoc />
    public override FixAllProvider GetFixAllProvider()
    {
        return WellKnownFixAllProviders.BatchFixer;
    }

    /// <inheritdoc />
    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var diagnostic = context.Diagnostics[0];
        if (!diagnostic.Properties.TryGetValue(CodeFixHelpers.Attribute, out var attribute) ||
            !diagnostic.Properties.TryGetValue(CodeFixHelpers.QuantityId, out var id) ||
            !diagnostic.Properties.TryGetValue(CodeFixHelpers.Target, out var target) ||
            attribute is null || id is null)
            return;

        var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        var type = root?.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true);
        if (root is null || type is null)
            return;

        var declaration = FindDeclaration(type, target);
        if (declaration is null)
            return;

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

        var title = "Add " + string.Join(
            " and ",
            targets.Select(item => "[" + (item is null ? string.Empty : item + ": ") + attribute + "(\"" + id + "\")]"));

        context.RegisterCodeFix(
            CodeAction.Create(
                title,
                _ => Task.FromResult(
                    context.Document.WithSyntaxRoot(
                        root.ReplaceNode(declaration, AddAttributes(root, declaration, attribute, id, targets)))),
                "QNT009.AddAttribute"),
            diagnostic);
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
        SyntaxNode root, SyntaxNode declaration, string attribute, string id, List<string?> targets)
    {
        var name = HasMagnitudoUsing(root) ? attribute : "Magnitudo." + attribute;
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

        // A parameter keeps the attribute on its line. A member gets its own line at its own indentation.
        var indentation = leading.Reverse().TakeWhile(trivia => trivia.IsKind(SyntaxKind.WhitespaceTrivia)).Take(1);
        var separator = declaration is ParameterSyntax
            ? SyntaxFactory.TriviaList(SyntaxFactory.Whitespace(" "))
            : SyntaxFactory.TriviaList(SyntaxFactory.EndOfLine(CodeFixHelpers.GetEndOfLine(root)));

        if (lists.Count > 0)
        {
            var added = additions.Select(
                list => list.WithLeadingTrivia(declaration is ParameterSyntax ? default : SyntaxFactory.TriviaList(indentation))
                    .WithTrailingTrivia(separator));

            return declaration switch
            {
                ParameterSyntax parameter => parameter.WithAttributeLists(parameter.AttributeLists.AddRange(added)),
                _ => ((MemberDeclarationSyntax)declaration).WithAttributeLists(lists.AddRange(added))
            };
        }

        var fresh = additions.Select(
            (list, index) => (index == 0 ? list.WithLeadingTrivia(leading) : list.WithLeadingTrivia(
                declaration is ParameterSyntax ? default : SyntaxFactory.TriviaList(indentation)))
                .WithTrailingTrivia(separator));

        var stripped = declaration.ReplaceToken(
            firstToken,
            firstToken.WithLeadingTrivia(declaration is ParameterSyntax ? default : SyntaxFactory.TriviaList(indentation)));

        var freshLists = SyntaxFactory.List(fresh);
        return stripped switch
        {
            ParameterSyntax parameter => parameter.WithAttributeLists(freshLists),
            _ => ((MemberDeclarationSyntax)stripped).WithAttributeLists(freshLists)
        };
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
