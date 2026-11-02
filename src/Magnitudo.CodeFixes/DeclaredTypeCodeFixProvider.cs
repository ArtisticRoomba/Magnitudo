using System.Collections.Immutable;
using System.Composition;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Magnitudo.CodeFixes;

/// <summary>
///     Fixes QNT002 and QNT004 by changing the declared type to a catalog alias that matches the value.
/// </summary>
/// <remarks>
///     The fix offers one action per alias in <c>ValueAliases</c>. It covers a local, a field, or a property that
///     takes the value from an initializer, a plain assignment to a local in the same document, and the return type
///     of a method, local function, property, or indexer. It offers nothing for a collection mismatch, a <c>var</c>,
///     an <c>async</c> method, or a lambda. It offers only aliases whose storage type is the type being replaced.
/// </remarks>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(DeclaredTypeCodeFixProvider)), Shared]
public sealed class DeclaredTypeCodeFixProvider : CodeFixProvider
{
    /// <inheritdoc />
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create("QNT002", "QNT004");

    /// <inheritdoc />
    public override FixAllProvider GetFixAllProvider()
    {
        return WellKnownFixAllProviders.BatchFixer;
    }

    /// <inheritdoc />
    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var diagnostic = context.Diagnostics[0];
        if (diagnostic.Properties.ContainsKey(CodeFixHelpers.Collection))
            return;

        var aliases = CodeFixHelpers.GetAliases(diagnostic, CodeFixHelpers.ValueAliases);
        if (aliases.IsEmpty)
            return;

        var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        var node = root?.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true);
        if (root is null || node is null)
            return;

        var model = await context.Document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false);
        var declaredType = diagnostic.Id == "QNT004"
            ? FindReturnType(node)
            : FindDeclaredType(node, model, context.CancellationToken);

        if (declaredType is null || model is null)
            return;

        // Every alias gives the same shape, so one probe tells whether the declared type can change.
        if (CodeFixHelpers.ReplaceWithAlias(declaredType, aliases[0]) is null)
            return;

        var current = model.GetTypeInfo(declaredType, context.CancellationToken).Type;
        aliases = CodeFixHelpers.FilterByStorage(model, declaredType.SpanStart, aliases, current);

        foreach (var alias in aliases)
        {
            var captured = alias;
            context.RegisterCodeFix(
                CodeAction.Create(
                    "Change type to '" + alias + "'",
                    _ => Task.FromResult(
                        context.Document.WithSyntaxRoot(
                            root.ReplaceNode(declaredType, CodeFixHelpers.ReplaceWithAlias(declaredType, captured)!))),
                    diagnostic.Id + ".ChangeType." + alias),
                diagnostic);
        }
    }

    /// <summary>
    ///     Finds the type to change for a QNT002 on an initializer value or on an assignment.
    /// </summary>
    private static TypeSyntax? FindDeclaredType(SyntaxNode node, SemanticModel? model, CancellationToken token)
    {
        if (node is AssignmentExpressionSyntax assignment &&
            assignment.IsKind(SyntaxKind.SimpleAssignmentExpression))
        {
            // Only a local of this document is safe to retype. A field or property can have other users.
            if (assignment.Left is not IdentifierNameSyntax left ||
                model?.GetSymbolInfo(left, token).Symbol is not ILocalSymbol local)
                return null;

            foreach (var reference in local.DeclaringSyntaxReferences)
            {
                if (reference.SyntaxTree != node.SyntaxTree)
                    continue;

                if (reference.GetSyntax(token) is VariableDeclaratorSyntax declarator)
                    return GetLocalType(declarator);
            }

            return null;
        }

        if (node.Parent is not EqualsValueClauseSyntax { Parent: { } owner })
            return null;

        return owner switch
        {
            VariableDeclaratorSyntax declarator => GetVariableType(declarator, true),
            PropertyDeclarationSyntax property => property.Type,
            _ => null
        };
    }

    private static TypeSyntax? GetLocalType(VariableDeclaratorSyntax declarator)
    {
        return GetVariableType(declarator, false);
    }

    /// <summary>
    ///     Returns the declared type of a variable that is alone in its declaration, or <see langword="null" />.
    /// </summary>
    /// <remarks>
    ///     A declaration such as <c>float a = p, b = q;</c> shares one type, so changing it would also change the
    ///     other variable.
    /// </remarks>
    private static TypeSyntax? GetVariableType(VariableDeclaratorSyntax declarator, bool allowField)
    {
        if (declarator.Parent is not VariableDeclarationSyntax { Variables.Count: 1 } declaration)
            return null;

        return declaration.Parent switch
        {
            LocalDeclarationStatementSyntax => declaration.Type,
            FieldDeclarationSyntax when allowField => declaration.Type,
            _ => null
        };
    }

    /// <summary>
    ///     Finds the return type for a QNT004 on a returned expression.
    /// </summary>
    private static TypeSyntax? FindReturnType(SyntaxNode node)
    {
        foreach (var ancestor in node.Ancestors())
        {
            switch (ancestor)
            {
                case SimpleLambdaExpressionSyntax or ParenthesizedLambdaExpressionSyntax or AnonymousMethodExpressionSyntax:
                    return null;
                case MethodDeclarationSyntax method:
                    return method.Modifiers.Any(SyntaxKind.AsyncKeyword) ? null : method.ReturnType;
                case LocalFunctionStatementSyntax local:
                    return local.Modifiers.Any(SyntaxKind.AsyncKeyword) ? null : local.ReturnType;
                case PropertyDeclarationSyntax property:
                    return property.Type;
                case IndexerDeclarationSyntax indexer:
                    return indexer.Type;
                case OperatorDeclarationSyntax @operator:
                    return @operator.ReturnType;
                case ConversionOperatorDeclarationSyntax conversion:
                    return conversion.Type;
                case AccessorDeclarationSyntax { Parent.Parent: PropertyDeclarationSyntax property }:
                    return property.Type;
                case AccessorDeclarationSyntax { Parent.Parent: IndexerDeclarationSyntax indexer }:
                    return indexer.Type;
                case AccessorDeclarationSyntax:
                    // An event accessor has no value to return.
                    return null;
                case BaseMethodDeclarationSyntax or DelegateDeclarationSyntax:
                    // A constructor or destructor has no return type.
                    return null;
            }
        }

        return null;
    }
}
