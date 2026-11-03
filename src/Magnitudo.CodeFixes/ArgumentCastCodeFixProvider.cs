using System.Collections.Immutable;
using System.Composition;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;

namespace Magnitudo.CodeFixes;

/// <summary>
///     Fixes QNT003 for an unannotated argument by casting it to the alias of the parameter.
/// </summary>
/// <remarks>
///     A cast to an alias claims that quantity for the value, so <c>SetTarget(raw)</c> becomes
///     <c>SetTarget((Kelvin)raw)</c>. The analyzer sends <c>ParameterAliases</c> only when the argument is unknown.
///     A mismatch between two known quantities has no mechanical fix. An argument written with <c>in</c> or
///     <c>ref</c> gets no fix, because a cast cannot be passed by reference. The fix offers only aliases whose storage
///     type is the converted type of the argument, which is the parameter type or its <c>params</c> element type.
/// </remarks>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(ArgumentCastCodeFixProvider)), Shared]
public sealed class ArgumentCastCodeFixProvider : CodeFixProvider
{
    /// <inheritdoc />
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create("QNT003");

    /// <inheritdoc />
    public override FixAllProvider GetFixAllProvider()
    {
        return WellKnownFixAllProviders.BatchFixer;
    }

    /// <inheritdoc />
    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var diagnostic = context.Diagnostics[0];
        var aliases = CodeFixHelpers.GetAliases(diagnostic, CodeFixHelpers.ParameterAliases);
        if (aliases.IsEmpty)
            return;

        var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        var node = root?.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true);
        if (root is null || node is not ExpressionSyntax expression)
            return;

        // `in (Kelvin)raw` does not compile (CS8156), because a cast is not a variable that can be passed by reference.
        if (expression.Parent is ArgumentSyntax argument && !argument.RefKindKeyword.IsKind(SyntaxKind.None))
            return;

        var model = await context.Document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false);
        if (model is null)
            return;

        var target = model.GetTypeInfo(expression, context.CancellationToken).ConvertedType;
        aliases = CodeFixHelpers.FilterByStorage(model, expression.SpanStart, aliases, target);

        foreach (var alias in aliases)
        {
            var captured = alias;
            context.RegisterCodeFix(
                CodeAction.Create(
                    "Cast to '" + alias + "'",
                    _ => Task.FromResult(context.Document.WithSyntaxRoot(root.ReplaceNode(expression, Cast(expression, captured)))),
                    "QNT003.Cast." + alias),
                diagnostic);
        }
    }

    /// <summary>
    ///     Wraps an expression in a cast to an alias, with parentheses around the operand when the cast needs them.
    /// </summary>
    private static ExpressionSyntax Cast(ExpressionSyntax expression, string alias)
    {
        var operand = expression.WithoutTrivia();
        if (!IsPrimary(operand))
            operand = SyntaxFactory.ParenthesizedExpression(operand);

        return SyntaxFactory.CastExpression(SyntaxFactory.IdentifierName(alias), operand)
            .WithTriviaFrom(expression)
            .WithAdditionalAnnotations(Formatter.Annotation);
    }

    /// <summary>
    ///     Returns whether a cast binds to the whole expression without parentheses.
    /// </summary>
    /// <remarks>
    ///     <c>(Kelvin)-x</c> parses as a subtraction, and <c>(Kelvin)a + b</c> casts only <c>a</c>. Anything that is
    ///     not a primary expression gets parentheses.
    /// </remarks>
    private static bool IsPrimary(ExpressionSyntax expression)
    {
        return expression is IdentifierNameSyntax
            or GenericNameSyntax
            or MemberAccessExpressionSyntax
            or InvocationExpressionSyntax
            or ElementAccessExpressionSyntax
            or ParenthesizedExpressionSyntax
            or ThisExpressionSyntax
            or ObjectCreationExpressionSyntax
            or DefaultExpressionSyntax
            or TypeOfExpressionSyntax
            or ConditionalAccessExpressionSyntax
            || expression is LiteralExpressionSyntax literal && !literal.IsKind(SyntaxKind.DefaultLiteralExpression)
            || expression.IsKind(SyntaxKind.SuppressNullableWarningExpression);
    }
}
