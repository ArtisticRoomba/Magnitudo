using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace Magnitudo.Analyzers;

public sealed partial class DimensionalAnalysisAnalyzer
{
    internal sealed partial class QuantityAnalysis
    {
        private static readonly string[] LinqNamespace = { "System", "Linq" };

        private static bool IsLinqType(INamedTypeSymbol? type)
        {
            return type is { Name: "Enumerable" or "Queryable" } &&
                   LaneVectors.IsInNamespace(type.ContainingNamespace, LinqNamespace);
        }

        /// <summary>
        ///     Decides whether a method is an overload of <c>Sum</c>, <c>Min</c>, <c>Max</c>, or <c>Average</c> in
        ///     <c>System.Linq</c> that returns a number.
        /// </summary>
        /// <remarks>
        ///     These overloads return a plain <c>float</c> or <c>double</c>, so the inferred type arguments cannot carry
        ///     the quantity. The generic <c>Max&lt;TSource&gt;(IEnumerable&lt;TSource&gt;)</c> returns its type
        ///     argument and does not match.
        /// </remarks>
        private static bool IsLinqAggregate(IMethodSymbol method)
        {
            return method.Name is "Sum" or "Min" or "Max" or "Average" &&
                   method.IsStatic && method.Parameters.Length is 1 or 2 &&
                   IsLinqType(method.ContainingType) && IsNumeric(method.OriginalDefinition.ReturnType);
        }

        /// <summary>
        ///     Infers the quantity that a LINQ aggregate returns.
        /// </summary>
        /// <returns>
        ///     The quantity of the elements, or of the return of the selector when the call passes one. The result is
        ///     unknown when the element has no quantity.
        /// </returns>
        /// <remarks>
        ///     <c>Sum</c> drops the affine flag, because a sum of absolute values is not an absolute value, as for
        ///     <c>+</c>. <c>Min</c>, <c>Max</c>, and <c>Average</c> keep it, like <c>Min</c> and <c>Max</c> of
        ///     <c>Math</c>. The kind stays in all four.
        /// </remarks>
        private QuantityValue InferLinqAggregate(IInvocationOperation invocation)
        {
            var method = invocation.TargetMethod;
            var element = LinqAggregateElement(invocation, out _);
            if (element.Kind != ShadowKind.Leaf || !element.Quantity.IsKnown)
                return QuantityValue.Unknown;

            return method.Name == "Sum" ? element.Quantity.WithoutAffine() : element.Quantity;
        }

        // The shadow that a LINQ aggregate sums, compares, or averages: the return of the selector, or else the element
        // of the sequence. `hidden` is true when the sequence has a type-parameter type, because the analyzer then
        // cannot see the elements, and no selector gives a quantity.
        private Shadow LinqAggregateElement(IInvocationOperation invocation, out bool hidden)
        {
            hidden = false;
            var source = GetArgument(invocation, 0);
            if (source is null)
                return Shadow.Opaque;

            var sequence = InferredShadow(source);
            var element = GetArgument(invocation, 1) is { } selector
                ? SelectorReturn(selector)
                : ElementOf(sequence);

            var seen = element.Kind == ShadowKind.Leaf && (element.Quantity.IsKnown || element.Quantity.IsLiteralScalar);
            hidden = sequence.Kind == ShadowKind.TypeParameter && !seen;

            return element;
        }

        // The return of a lambda or method group that is the selector of a call. The delegate shadow lists the
        // parameters, then the return.
        private Shadow SelectorReturn(IOperation selector)
        {
            if (FindDelegateConversion(selector) is not { } creation)
                return Shadow.Opaque;

            var natural = NaturalDelegateShadow(creation);
            return natural is { Kind: ShadowKind.Named, Children.Length: > 0 }
                ? natural.Children[natural.Children.Length - 1]
                : Shadow.Opaque;
        }
    }
}
