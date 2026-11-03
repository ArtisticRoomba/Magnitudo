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
///     <c>[return: Quantity("id")]</c>. The attribute uses the short name when the file has <c>using Magnitudo;</c>.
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

        context.RegisterCodeFix(
            CodeAction.Create(
                "Add [" + (target == "return" ? "return: " : string.Empty) + attribute + "(\"" + id + "\")]",
                _ => Task.FromResult(
                    context.Document.WithSyntaxRoot(
                        root.ReplaceNode(declaration, AddAttribute(root, declaration, attribute, id, target == "return")))),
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

    private static SyntaxNode AddAttribute(SyntaxNode root, SyntaxNode declaration, string attribute, string id, bool isReturn)
    {
        var name = HasMagnitudoUsing(root) ? attribute : "Magnitudo." + attribute;
        var list = SyntaxFactory.AttributeList(
            SyntaxFactory.SingletonSeparatedList(
                SyntaxFactory.Attribute(
                    SyntaxFactory.ParseName(name),
                    SyntaxFactory.AttributeArgumentList(
                        SyntaxFactory.SingletonSeparatedList(
                            SyntaxFactory.AttributeArgument(
                                SyntaxFactory.LiteralExpression(
                                    SyntaxKind.StringLiteralExpression,
                                    SyntaxFactory.Literal(id))))))));

        if (isReturn)
        {
            list = list.WithTarget(
                SyntaxFactory.AttributeTargetSpecifier(SyntaxFactory.Token(SyntaxKind.ReturnKeyword)));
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
            ? SyntaxFactory.TriviaList(SyntaxFactory.Space)
            : SyntaxFactory.TriviaList(SyntaxFactory.EndOfLine(CodeFixHelpers.GetEndOfLine(root)));

        if (lists.Count > 0)
        {
            list = list.WithLeadingTrivia(declaration is ParameterSyntax ? default : SyntaxFactory.TriviaList(indentation))
                .WithTrailingTrivia(separator);

            return declaration switch
            {
                ParameterSyntax parameter => parameter.WithAttributeLists(parameter.AttributeLists.Add(list)),
                _ => ((MemberDeclarationSyntax)declaration).WithAttributeLists(lists.Add(list))
            };
        }

        list = list.WithLeadingTrivia(leading).WithTrailingTrivia(separator);
        var stripped = declaration.ReplaceToken(
            firstToken,
            firstToken.WithLeadingTrivia(declaration is ParameterSyntax ? default : SyntaxFactory.TriviaList(indentation)));

        return stripped switch
        {
            ParameterSyntax parameter => parameter.WithAttributeLists(SyntaxFactory.SingletonList(list)),
            _ => ((MemberDeclarationSyntax)stripped).WithAttributeLists(SyntaxFactory.SingletonList(list))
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
