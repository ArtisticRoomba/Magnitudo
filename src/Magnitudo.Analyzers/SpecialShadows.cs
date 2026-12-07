using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Magnitudo.Analyzers;

public sealed partial class DimensionalAnalysisAnalyzer
{
    internal sealed partial class QuantityAnalysis
    {
        private static readonly string[] CompilerServicesNamespace = { "System", "Runtime", "CompilerServices" };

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

        /// <summary>
        ///     Returns the record property that an out parameter of a generated <c>Deconstruct</c> method copies.
        /// </summary>
        /// <param name="member">Any symbol. Only the parameters of a generated record <c>Deconstruct</c> match.</param>
        /// <remarks>
        ///     The compiler gives the parameter the name of the property and no syntax, so the property carries the
        ///     declared type and the attributes.
        /// </remarks>
        private static IPropertySymbol? RecordDeconstructProperty(ISymbol member)
        {
            if (member is not IParameterSymbol
                {
                    RefKind: RefKind.Out,
                    ContainingSymbol: IMethodSymbol { Name: "Deconstruct", IsImplicitlyDeclared: true } method
                } parameter)
                return null;

            foreach (var candidate in method.ContainingType.OriginalDefinition.GetMembers(parameter.Name))
            {
                if (candidate is IPropertySymbol { IsStatic: false } property)
                    return property;
            }

            return null;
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
            return GetFirstChild(access)?.Type is INamedTypeSymbol type ? FirstInstanceField(type) : null;
        }

        /// <summary>
        ///     Returns the field that gives the element of an <c>[InlineArray]</c> struct, or
        ///     <see langword="null" /> when the type is not one.
        /// </summary>
        private static IFieldSymbol? InlineArrayField(ITypeSymbol? type)
        {
            if (type is not INamedTypeSymbol { TypeKind: TypeKind.Struct } named)
                return null;

            foreach (var attribute in named.GetAttributes())
            {
                if (attribute.AttributeClass is { Name: "InlineArrayAttribute" } attributeClass &&
                    LaneVectors.IsInNamespace(attributeClass.ContainingNamespace, CompilerServicesNamespace))
                    return FirstInstanceField(named);
            }

            return null;
        }

        private static IFieldSymbol? FirstInstanceField(INamedTypeSymbol type)
        {
            foreach (var member in type.GetMembers())
            {
                if (member is IFieldSymbol { IsStatic: false, IsImplicitlyDeclared: false } field)
                    return field;
            }

            return null;
        }

        /// <summary>
        ///     Returns the shadow of a span over the elements of an <c>[InlineArray]</c> struct.
        /// </summary>
        /// <param name="inlineArray">The shadow of the struct value.</param>
        /// <param name="field">The element field of the struct.</param>
        /// <param name="spanType">The span type that the slice or the conversion produces.</param>
        private Shadow InlineArraySpan(Shadow inlineArray, IFieldSymbol field, INamedTypeSymbol spanType)
        {
            return Shadow.Named(spanType, ImmutableArray.Create(DeclaredMemberShadow(inlineArray, field)));
        }

        /// <summary>
        ///     Returns the shadow of an anonymous object, with a member for each initializer.
        /// </summary>
        /// <remarks>
        ///     An anonymous property has no written type, so the creation is the only place that fixes its quantity.
        ///     The initializers are assignments to the properties. Each member remembers its initializer, so a report
        ///     points at it, like a tuple element. A member access on a value of this shadow reads the member, see
        ///     <see cref="ShadowOf" />.
        /// </remarks>
        private Shadow AnonymousObjectShadow(IAnonymousObjectCreationOperation creation)
        {
            var members = ImmutableDictionary.CreateBuilder<string, Shadow>();
            foreach (var initializer in creation.Initializers)
            {
                if (initializer is ISimpleAssignmentOperation { Target: IPropertyReferenceOperation property } assignment)
                    members[property.Property.Name] = InferredShadow(assignment.Value).WithOrigin(assignment.Value);
            }

            return FromSymbol(creation.Type).WithMembers(members.ToImmutable());
        }
    }
}
