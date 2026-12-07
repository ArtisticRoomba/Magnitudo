using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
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

            var slot = ReadLiteralSlot(creation);
            if (slot.IsUsable)
                CheckLiteralElements(context, slot, elements);

            // The elements of an implicit array must also agree with each other. A slot that reports the mismatch
            // already is enough, so QNT001 comes only when no element comparison against the slot can report it.
            if (creation.Syntax is not ImplicitArrayCreationExpressionSyntax)
                return;

            MergeElements(
                elements,
                (creation.Type as IArrayTypeSymbol)?.ElementType,
                (known, next, element, depth) =>
                {
                    if (!Compare(
                            context, known, next, FlowPosition.Branch, element, creation.Syntax, "new[]", probe: true))
                        return;

                    if (slot.IsUsable &&
                        (CoveredBySlot(context, slot, known, element, depth) ||
                         CoveredBySlot(context, slot, next, element, depth)))
                        return;

                    Compare(context, known, next, FlowPosition.Branch, element, creation.Syntax, "new[]");
                });
        }

        // A nested array literal or collection expression checks its own elements against the element of the slot,
        // so the comparison with the merged shadow goes down to those elements. A mismatch found inside a nested
        // collection expression sits `depth` levels below the elements of the array, and so does the slot to compare.
        private bool CoveredBySlot(
            OperationAnalysisContext context, LiteralSlot slot, Shadow value, IOperation element, int depth)
        {
            var target = slot.Shadow;
            for (var i = 0; i < depth; i++)
                target = ElementOf(target);

            return WouldReportElement(
                context, target, value, slot.Position, element, slot.AllowPlain, IsTargetTypedLiteral(element));
        }

        /// <summary>
        ///     Checks the elements of a <c>stackalloc</c> expression with an initializer.
        /// </summary>
        /// <remarks>
        ///     Roslyn 4.0 has no operation type for <c>stackalloc</c>. The operation has kind
        ///     <see cref="OperationKind.None" />, and its children are the size, then the element values.
        /// </remarks>
        internal void AnalyzeStackAlloc(OperationAnalysisContext context)
        {
            var operation = context.Operation;
            if (!IsStackAlloc(operation))
                return;

            CheckCollectionLiteral(context, operation, operation.Children.Skip(1));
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
        /// <param name="literal">A collection expression, an array creation, or a <c>stackalloc</c> expression.</param>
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
            var slot = ReadLiteralSlot(literal);
            if (slot.IsUsable)
            {
                CheckLiteralElements(context, slot, elements);
                return;
            }

            // A type with several, generic, or `params` `Add` overloads has no slot for the whole literal. Each element
            // can still meet the one overload that the compiler binds for it.
            if ((int)literal.Kind != CollectionExpressionKind || literal.Type is not { } literalType ||
                !NeedsBinding(AddOverloads(literalType, literal)))
                return;

            foreach (var element in elements)
            {
                if ((int)element.Kind != SpreadKind && IsTargetTypedLiteral(element))
                    continue;

                var elementSlot = ReadLiteralSlot(literal, element);
                if (elementSlot.IsUsable)
                    CheckLiteralElements(context, elementSlot, new[] { element });
            }
        }

        /// <summary>
        ///     Describes the slot that receives the elements of a literal.
        /// </summary>
        private readonly struct LiteralSlot
        {
            internal LiteralSlot(Shadow shadow, FlowPosition position, string? parameterName, bool allowPlain)
            {
                Shadow = shadow;
                Position = position;
                ParameterName = parameterName;
                AllowPlain = allowPlain;
            }

            internal Shadow Shadow { get; }

            internal FlowPosition Position { get; }

            internal string? ParameterName { get; }

            internal bool AllowPlain { get; }

            /// <summary>
            ///     Whether the slot has anything to compare with. An anonymous type is a leaf with no quantity of its
            ///     own, and its members still give the elements a slot.
            /// </summary>
            internal bool IsUsable =>
                !(Shadow.Kind == ShadowKind.TypeParameter || Shadow.IsEmpty && !(AllowPlain && Shadow.IsPlain));
        }

        private LiteralSlot ReadLiteralSlot(IOperation literal, IOperation? element = null)
        {
            var slot = ElementTarget(literal, out var position, out var parameterName, out var allowPlain, element);
            return new LiteralSlot(slot, position, parameterName, allowPlain);
        }

        private void CheckLiteralElements(
            OperationAnalysisContext context, LiteralSlot slot, IEnumerable<IOperation> elements)
        {
            foreach (var element in elements)
            {
                if ((int)element.Kind == SpreadKind)
                {
                    if (element.Children.FirstOrDefault() is { } source)
                        CheckSpread(context, slot, source);

                    continue;
                }

                if (IsTargetTypedLiteral(element))
                    continue;

                CompareElement(
                    context, slot.Shadow, ValueShadow(element), slot.Position, element, slot.ParameterName,
                    slot.AllowPlain);
            }
        }

        private void CheckSpread(OperationAnalysisContext context, LiteralSlot slot, IOperation source)
        {
            var parameterName = slot.ParameterName;
            if (slot.Shadow.Kind != ShadowKind.Leaf)
            {
                CompareElement(
                    context, slot.Shadow, ElementOf(ValueShadow(source)), slot.Position, source, parameterName,
                    slot.AllowPlain, true);

                return;
            }

            var expected = slot.Shadow.Quantity;
            var spread = GetElementQuantity(source, null);
            if (!AreIncompatible(expected, spread))
                return;

            var difference = Difference(expected, spread, ValueFactor);
            var arguments = parameterName is null
                ? new object?[] { ElementsText(spread), Text(expected), difference }
                : new object?[] { ElementsText(spread), parameterName, Text(expected), difference };

            var descriptor = slot.Position switch
            {
                FlowPosition.Argument => Diagnostics.IncompatibleArgument,
                FlowPosition.Return => Diagnostics.IncompatibleReturn,
                _ => Diagnostics.IncompatibleAssignment
            };

            context.ReportDiagnostic(Diagnostic.Create(descriptor, source.Syntax.GetLocation(), arguments));
        }
    }
}
