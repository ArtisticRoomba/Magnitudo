using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Magnitudo.Analyzers;

public sealed partial class DimensionalAnalysisAnalyzer
{
    internal sealed partial class QuantityAnalysis
    {
        /// <summary>
        ///     Checks the elements of a collection expression, such as <c>Metre[] a = [length, time];</c>.
        /// </summary>
        /// <remarks>
        ///     The expanded form of a C# 13 <c>params</c> collection is not checked here, because
        ///     <see cref="AnalyzeArgument" /> reports it with the argument rule.
        /// </remarks>
        internal void AnalyzeCollectionExpression(OperationAnalysisContext context)
        {
            var operation = context.Operation;
            if (operation.Parent is IArgumentOperation argument &&
                (int)argument.ArgumentKind == ParamCollectionArgumentKind)
                return;

            CheckCollectionLiteral(context, operation, operation.Children);
        }

        /// <summary>
        ///     Checks the elements of an array creation with an initializer, such as
        ///     <c>new Metre[] { length, time }</c>, <c>new[] { length }</c>, or <c>Metre[,] m = { { length } }</c>.
        /// </summary>
        /// <remarks>
        ///     The array of an expanded <c>params</c> call is not checked here, because <see cref="AnalyzeArgument" />
        ///     reports it with the argument rule.
        /// </remarks>
        internal void AnalyzeArrayCreation(OperationAnalysisContext context)
        {
            var creation = (IArrayCreationOperation)context.Operation;
            if (creation.Initializer is null ||
                creation.Parent is IArgumentOperation { ArgumentKind: ArgumentKind.ParamArray })
                return;

            var elements = new List<IOperation>();
            CollectArrayElements(creation.Initializer, elements);
            CheckCollectionLiteral(context, creation, elements);
        }

        // The elements of a multi-dimensional initializer sit in nested initializers. All of them share one slot.
        internal static void CollectArrayElements(IArrayInitializerOperation initializer, List<IOperation> elements)
        {
            foreach (var value in initializer.ElementValues)
            {
                if (value is IArrayInitializerOperation nested)
                    CollectArrayElements(nested, elements);
                else
                    elements.Add(value);
            }
        }

        /// <summary>
        ///     Compares each element of a literal with the element slot of the literal.
        /// </summary>
        /// <param name="context">The analysis context that receives the reports.</param>
        /// <param name="literal">A collection expression or an array creation.</param>
        /// <param name="elements">The element expressions, including spreads.</param>
        /// <remarks>
        ///     An unknown element is a claim, as in an assignment. A plain numeric element slot follows the scalar
        ///     rule, so <c>float[] a = [length];</c> is QNT002 like <c>float x = length;</c>. An argument slot never
        ///     does. A spread compares the element quantity of its source and needs both sides known. A nested
        ///     literal takes its slot from this literal and checks its own elements, so the walk skips it.
        /// </remarks>
        private void CheckCollectionLiteral(
            OperationAnalysisContext context, IOperation literal, IEnumerable<IOperation> elements)
        {
            var slot = ElementTarget(literal, out var position, out var parameterName, out var allowPlain);
            if (slot.Kind is ShadowKind.Opaque or ShadowKind.TypeParameter ||
                slot.Kind == ShadowKind.Leaf && !slot.Quantity.IsKnown && !(allowPlain && slot.IsPlain))
                return;

            foreach (var element in elements)
            {
                if ((int)element.Kind == SpreadKind)
                {
                    if (element.Children.FirstOrDefault() is { } source)
                        CheckSpread(context, slot, source, position, parameterName, allowPlain);

                    continue;
                }

                if (IsTargetTypedLiteral(element))
                    continue;

                CompareElement(context, slot, ValueShadow(element), position, element, parameterName, allowPlain);
            }
        }

        private void CheckSpread(
            OperationAnalysisContext context, Shadow slot, IOperation source, FlowPosition position,
            string? parameterName, bool allowPlain)
        {
            if (slot.Kind != ShadowKind.Leaf)
            {
                CompareElement(
                    context, slot, ElementOf(ValueShadow(source)), position, source, parameterName, allowPlain, true);

                return;
            }

            var expected = slot.Quantity;
            var spread = GetElementQuantity(source, null);
            if (!AreIncompatible(expected, spread))
                return;

            var difference = Difference(expected, spread, ValueFactor);
            var arguments = parameterName is null
                ? new object?[] { ElementsText(spread), Text(expected), difference }
                : new object?[] { ElementsText(spread), parameterName, Text(expected), difference };

            var descriptor = position switch
            {
                FlowPosition.Argument => Diagnostics.IncompatibleArgument,
                FlowPosition.Return => Diagnostics.IncompatibleReturn,
                _ => Diagnostics.IncompatibleAssignment
            };

            context.ReportDiagnostic(Diagnostic.Create(descriptor, source.Syntax.GetLocation(), arguments));
        }
    }
}
