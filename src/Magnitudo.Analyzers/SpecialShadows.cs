using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Magnitudo.Analyzers;

public sealed partial class DimensionalAnalysisAnalyzer
{
    internal sealed partial class QuantityAnalysis
    {
        /// <summary>
        ///     Returns the property that an implicit accessor symbol stands for.
        /// </summary>
        /// <param name="symbol">Any symbol.</param>
        /// <returns>
        ///     The property when <paramref name="symbol" /> is the implicit <c>value</c> parameter of a <c>set</c> or
        ///     <c>init</c> accessor, or the implicit backing field that the C# 14 <c>field</c> keyword names.
        ///     Otherwise <see langword="null" />.
        /// </returns>
        /// <remarks>
        ///     Neither symbol has a written type or an attribute, so both take the declared quantity of the property.
        /// </remarks>
        private static IPropertySymbol? AccessorProperty(ISymbol symbol)
        {
            return symbol switch
            {
                IParameterSymbol
                {
                    Name: "value",
                    IsImplicitlyDeclared: true,
                    ContainingSymbol: IMethodSymbol
                    {
                        MethodKind: MethodKind.PropertySet,
                        AssociatedSymbol: IPropertySymbol setterProperty
                    }
                } => setterProperty,
                IFieldSymbol { IsImplicitlyDeclared: true, AssociatedSymbol: IPropertySymbol backedProperty } =>
                    backedProperty,
                _ => null
            };
        }

        // `System.Range` marks a slice. `System.Index` marks one element.
        private static bool IsRangeOperand(IOperation operation)
        {
            return operation.Type is
            {
                Name: "Range",
                ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true }
            };
        }

        // The operation of an implicit indexer reference or an inline array access has no interface in Roslyn 4.0.
        // Its children are the instance and the index.
        private static IOperation? GetFirstChild(IOperation operation)
        {
            foreach (var child in operation.Children)
                return child;

            return null;
        }

        private static IOperation? GetLastChild(IOperation operation)
        {
            IOperation? last = null;
            foreach (var child in operation.Children)
                last = child;

            return last;
        }

        /// <summary>
        ///     Returns the single instance field of the <c>[InlineArray]</c> struct that an access indexes.
        /// </summary>
        private static IFieldSymbol? GetInlineArrayField(IOperation access)
        {
            if (GetFirstChild(access)?.Type is not INamedTypeSymbol type)
                return null;

            foreach (var member in type.GetMembers())
            {
                if (member is IFieldSymbol { IsStatic: false, IsImplicitlyDeclared: false } field)
                    return field;
            }

            return null;
        }
    }
}
