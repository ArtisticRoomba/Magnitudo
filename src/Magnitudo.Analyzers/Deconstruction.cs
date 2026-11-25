using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Magnitudo.Analyzers;

public sealed partial class DimensionalAnalysisAnalyzer
{
    internal sealed partial class QuantityAnalysis
    {
        /// <summary>
        ///     Reports QNT002 for each variable of a deconstruction whose quantity differs from the matching element
        ///     of the value.
        /// </summary>
        /// <remarks>
        ///     The value is a tuple or a type with a <c>Deconstruct</c> method. A <c>var</c> variable takes the
        ///     element, so it never reports. A discard is skipped. The report points at the variable.
        /// </remarks>
        internal void AnalyzeDeconstruction(OperationAnalysisContext context)
        {
            AnalyzeDeconstruction(context, context.Operation.Syntax, context.Operation);
        }

        /// <summary>
        ///     Reports QNT002 for each explicitly typed variable of a deconstruction assignment or a deconstructing
        ///     <c>foreach</c> whose quantity differs from the matching element of the value.
        /// </summary>
        /// <param name="context">The analysis context that receives the reports.</param>
        /// <param name="syntax">The assignment or the <see cref="ForEachVariableStatementSyntax" />.</param>
        internal void AnalyzeDeconstruction(OperationAnalysisContext context, SyntaxNode syntax)
        {
            AnalyzeDeconstruction(context, syntax, null);
        }

        private void AnalyzeDeconstruction(OperationAnalysisContext context, SyntaxNode syntax, IOperation? operation)
        {
            if (!TryGetDeconstruction(
                    syntax, GetSemanticModel(syntax), out var target, out var value, out var info, operation))
                return;

            CheckDeconstruction(context, target, value, info);
        }

        private void CheckDeconstruction(
            OperationAnalysisContext context, IOperation target, Shadow value, DeconstructionInfo info)
        {
            ZipDeconstruction(
                target,
                value,
                info,
                false,
                (leaf, element, isVar) =>
                {
                    if (isVar)
                        return;

                    var targetShadow = ValueShadow(leaf is IDeclarationExpressionOperation declaration ? declaration.Expression : leaf);

                    // A target such as `object` is no claim about a unit, so only numbers and aliases are compared.
                    if (targetShadow.Kind == ShadowKind.Leaf && !targetShadow.Quantity.IsKnown && !IsNumeric(leaf.Type))
                        return;

                    Compare(
                        context,
                        targetShadow,
                        StripOrigins(element),
                        FlowPosition.Assignment,
                        leaf,
                        leaf.Syntax,
                        fixable: false);
                });
        }

        // Finds the target tree, the value shadow, and the semantic info of a deconstruction assignment or a
        // deconstructing `foreach`. `known` is the operation of `root` when the caller already has it.
        private bool TryGetDeconstruction(
            SyntaxNode root, SemanticModel model, out IOperation target, out Shadow value, out DeconstructionInfo info,
            IOperation? known = null)
        {
            target = null!;
            value = Shadow.Opaque;
            info = default;
            switch (root)
            {
                case AssignmentExpressionSyntax assignment
                    when (known ?? model.GetOperation(assignment)) is IDeconstructionAssignmentOperation operation:
                    target = operation.Target;
                    value = ValueShadow(operation.Value);
                    info = model.GetDeconstructionInfo(assignment);
                    return true;
                case ForEachVariableStatementSyntax loopSyntax
                    when model.GetOperation(loopSyntax) is IForEachLoopOperation loop:
                    target = loop.LoopControlVariable;
                    value = ForEachElementShadow(loop.Collection);
                    info = model.GetDeconstructionInfo(loopSyntax);
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        ///     Walks a deconstruction target tree together with the value, and visits each variable with its element.
        /// </summary>
        /// <param name="target">
        ///     A tuple of targets, a declaration expression around one, a single target, or a discard.
        /// </param>
        /// <param name="value">The shadow of the deconstructed value.</param>
        /// <param name="info">The semantic info of this level, which names the <c>Deconstruct</c> method.</param>
        /// <param name="isVar">Whether a <c>var</c> declaration encloses the target.</param>
        /// <param name="visit">Receives the variable, its element shadow, and whether it is declared with <c>var</c>.</param>
        /// <remarks>
        ///     A nested tuple target pairs with the nested info of its position. A discard is skipped.
        /// </remarks>
        private void ZipDeconstruction(
            IOperation target, Shadow value, DeconstructionInfo info, bool isVar,
            Action<IOperation, Shadow, bool> visit)
        {
            switch (target)
            {
                case IDeclarationExpressionOperation { Expression: ITupleOperation inner } declaration:
                    ZipDeconstruction(inner, value, info, isVar || IsVarDeclaration(declaration), visit);
                    return;
                case ITupleOperation tuple:
                {
                    var elements = DeconstructElements(value, info, tuple.Elements.Length);
                    for (var i = 0; i < tuple.Elements.Length; i++)
                    {
                        var nested = !info.Nested.IsDefaultOrEmpty && i < info.Nested.Length ? info.Nested[i] : default;
                        ZipDeconstruction(tuple.Elements[i], elements[i], nested, isVar, visit);
                    }

                    return;
                }
                case IDiscardOperation:
                    return;
                case IDeclarationExpressionOperation declaration:
                    visit(declaration, value, isVar || IsVarDeclaration(declaration));
                    return;
                default:
                    visit(target, value, isVar);
                    return;
            }
        }

        private static bool IsVarDeclaration(IDeclarationExpressionOperation declaration)
        {
            return declaration.Syntax is DeclarationExpressionSyntax { Type: var type } && IsVarType(type);
        }

        // A tuple gives its elements. A type with a `Deconstruct` method gives none, so its variables are not checked.
        private Shadow[] DeconstructElements(Shadow value, DeconstructionInfo info, int count)
        {
            var result = new Shadow[count];
            for (var i = 0; i < count; i++)
                result[i] = info.Method is null && value.IsTuple ? TupleElement(value, i) : Shadow.Opaque;

            return result;
        }

        // The element at `index` of a value: the matching out parameter of the `Deconstruct` method that the compiler
        // bound, else the tuple element. An extension `Deconstruct` lists the receiver first, and it is not an out
        // parameter.
        private Shadow DeconstructElement(Shadow receiver, IMethodSymbol? deconstruct, int index)
        {
            if (deconstruct is null)
                return receiver.IsTuple ? TupleElement(receiver, index) : Shadow.Opaque;

            var position = 0;
            foreach (var parameter in deconstruct.Parameters)
            {
                if (parameter.RefKind != RefKind.Out)
                    continue;

                if (position++ == index)
                    return DeclaredMemberShadow(receiver, parameter);
            }

            return Shadow.Opaque;
        }

        // A tuple literal remembers where each element came from. A report on a variable points at the variable.
        private static Shadow StripOrigins(Shadow shadow)
        {
            return HasOrigin(shadow) ? shadow.WithOrigin(null).MapChildren(StripOrigins) : shadow;
        }

        private static bool HasOrigin(Shadow shadow)
        {
            if (shadow.Origin is not null)
                return true;

            foreach (var child in shadow.Children)
            {
                if (HasOrigin(child))
                    return true;
            }

            return false;
        }
    }
}
