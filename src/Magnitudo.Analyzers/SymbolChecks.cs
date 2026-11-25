using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Magnitudo.Analyzers;

public sealed partial class DimensionalAnalysisAnalyzer
{
    internal sealed partial class QuantityAnalysis
    {
        /// <summary>
        ///     Decides whether <c>[ElementQuantity]</c> means something on a declaration of this type: a collection, or
        ///     an iterator interface such as <c>IEnumerator&lt;T&gt;</c> or <c>IAsyncEnumerable&lt;T&gt;</c>.
        /// </summary>
        /// <remarks>
        ///     <c>Func&lt;Metre&gt;</c>, <c>Lazy&lt;Metre&gt;</c>, and <c>Task&lt;Metre&gt;</c> have a type argument but
        ///     no elements, so the analyzer never reads an element quantity from them.
        /// </remarks>
        private static bool HoldsElements(ITypeSymbol? type)
        {
            if (IsCollectionType(type))
                return true;

            return UnwrapNullable(type) is INamedTypeSymbol { IsGenericType: true } named &&
                   (named.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerator_T ||
                    named.OriginalDefinition.ToDisplayString() is "System.Collections.Generic.IAsyncEnumerable<T>"
                        or "System.Collections.Generic.IAsyncEnumerator<T>");
        }

        /// <summary>
        ///     Reports QNT009 for a field, property, method, constructor, indexer, or delegate whose declared type
        ///     names an alias and whose API other assemblies can see.
        /// </summary>
        internal void AnalyzeExposedSymbol(SymbolAnalysisContext context)
        {
            switch (context.Symbol)
            {
                case IFieldSymbol field:
                    if (IsExposed(field))
                        ReportExposed(context, field, field.Name, "member", field.GetAttributes());

                    break;
                case IPropertySymbol property:
                    if (!IsExposed(property) || property.IsOverride || !property.ExplicitInterfaceImplementations.IsEmpty)
                        break;

                    // A record's primary constructor parameter also declares a property. The parameter reports for both.
                    if (!property.DeclaringSyntaxReferences.Any(reference => reference.GetSyntax() is ParameterSyntax))
                    {
                        ReportExposed(
                            context,
                            property,
                            property.IsIndexer ? "this[]" : property.Name,
                            "member",
                            property.GetAttributes());
                    }

                    if (property.IsIndexer)
                        ReportParameters(context, property.Parameters);

                    break;
                case IMethodSymbol method:
                    if (!IsExposed(method) || method.IsOverride || !method.ExplicitInterfaceImplementations.IsEmpty)
                        break;

                    if (method.MethodKind is not (MethodKind.Ordinary or MethodKind.Constructor
                        or MethodKind.UserDefinedOperator or MethodKind.Conversion))
                        break;

                    if (method.MethodKind != MethodKind.Constructor)
                    {
                        ReportExposed(
                            context,
                            method,
                            method.Name,
                            "return",
                            method.GetReturnTypeAttributes());
                    }

                    ReportParameters(context, method.Parameters);
                    break;
                case INamedTypeSymbol { TypeKind: TypeKind.Delegate, DelegateInvokeMethod: { } invoke } delegateType:
                    if (!IsExposed(delegateType))
                        break;

                    ReportExposed(context, invoke, delegateType.Name, "return", invoke.GetReturnTypeAttributes());
                    ReportParameters(context, invoke.Parameters);

                    break;
            }
        }

        private void ReportParameters(SymbolAnalysisContext context, ImmutableArray<IParameterSymbol> parameters)
        {
            foreach (var parameter in parameters)
            {
                ReportExposed(
                    context,
                    parameter,
                    parameter.Name,
                    "parameter",
                    parameter.GetAttributes(),
                    GetRecordProperty(parameter));
            }
        }

        /// <summary>
        ///     Returns the property that the compiler generates for a parameter of a record's primary constructor.
        /// </summary>
        /// <returns>
        ///     The property, or <see langword="null" /> when the parameter is not a primary constructor parameter of a
        ///     record, the body declares the property itself, or other assemblies cannot see the property. An explicit
        ///     property is a normal member and has its own check.
        /// </returns>
        /// <remarks>
        ///     An unqualified attribute on such a parameter applies only to the parameter. The generated property
        ///     needs <c>[property: Quantity("id")]</c> to carry the quantity into metadata.
        /// </remarks>
        private static IPropertySymbol? GetRecordProperty(IParameterSymbol parameter)
        {
            if (parameter.ContainingSymbol is not IMethodSymbol { MethodKind: MethodKind.Constructor } constructor ||
                !parameter.DeclaringSyntaxReferences.Any(
                    reference => reference.GetSyntax() is ParameterSyntax
                    {
                        Parent: ParameterListSyntax { Parent: RecordDeclarationSyntax }
                    }))
                return null;

            foreach (var member in constructor.ContainingType.GetMembers(parameter.Name))
            {
                if (member is IPropertySymbol { IsStatic: false, IsIndexer: false } property &&
                    property.DeclaringSyntaxReferences.Any(reference => reference.GetSyntax() is ParameterSyntax) &&
                    IsExposed(property))
                    return property;
            }

            return null;
        }

        /// <summary>
        ///     Returns <see langword="true" /> when code in another assembly can see the symbol, which needs the
        ///     symbol and every containing type to be public or protected.
        /// </summary>
        /// <remarks>
        ///     <c>private protected</c> is visible only to derived types of the same assembly, so it does not count.
        /// </remarks>
        private static bool IsExposed(ISymbol symbol)
        {
            for (var current = symbol; current is not null; current = current.ContainingType)
            {
                if (current.DeclaredAccessibility is not
                    (Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal))
                    return false;
            }

            return true;
        }

        private static bool IsTaskType(ITypeSymbol type)
        {
            return type is INamedTypeSymbol { Name: "Task" or "ValueTask", ContainingNamespace: { } ns } &&
                   ns.ToDisplayString() == "System.Threading.Tasks";
        }

        private void ReportExposed(
            SymbolAnalysisContext context, ISymbol symbol, string name, string target,
            ImmutableArray<AttributeData> attributes, IPropertySymbol? recordProperty = null)
        {
            var typeSyntax = GetWrittenType(symbol, context.CancellationToken);
            if (typeSyntax is null)
                return;

            // A scalar alias or a lane vector needs [Quantity]. A collection of aliases needs [ElementQuantity].
            // `Task<Metre>` reads the alias in the type argument. Its `[return: Quantity]` describes the awaited value.
            var awaits = symbol is IMethodSymbol { ReturnType: { } returnType } && IsTaskType(returnType);
            var quantity = GetSyntaxQuantity(symbol, awaits);
            var attributeName = "Quantity";
            if (!quantity.IsKnown &&
                HoldsElements(symbol is IMethodSymbol method ? method.ReturnType : GetSymbolType(symbol)))
            {
                quantity = GetSyntaxQuantity(symbol, true);
                attributeName = "ElementQuantity";
            }

            if (!quantity.IsKnown || quantity.Id is not { } id)
                return;

            var attributeType = "Magnitudo." + attributeName + "Attribute";
            var parameterMissing = !attributes.Any(attribute => attribute.AttributeClass?.ToDisplayString() == attributeType);
            var propertyMissing = recordProperty is not null &&
                                  !recordProperty.GetAttributes()
                                      .Any(attribute => attribute.AttributeClass?.ToDisplayString() == attributeType);

            if (!parameterMissing && !propertyMissing)
                return;

            var properties = ImmutableDictionary<string, string?>.Empty
                .Add("Attribute", attributeName)
                .Add("QuantityId", id)
                .Add("Target", target);

            var add = "[" + attributeName + "(\"" + id + "\")]";
            if (recordProperty is not null)
            {
                var propertyAttribute = "[property: " + attributeName + "(\"" + id + "\")]";
                properties = properties
                    .Add("RecordProperty", propertyMissing ? "true" : "false")
                    .Add("ParameterMissing", parameterMissing ? "true" : "false");

                name = recordProperty.Name;
                add = parameterMissing && propertyMissing
                    ? add + " and " + propertyAttribute
                    : parameterMissing ? add : propertyAttribute;
            }

            context.ReportDiagnostic(
                Diagnostic.Create(
                    Diagnostics.PublicQuantityNeedsAttribute,
                    typeSyntax.GetLocation(),
                    properties,
                    name,
                    Text(quantity),
                    add));
        }

        private static bool IsVarType(TypeSyntax? type)
        {
            return StripNullableAndRef(type) is IdentifierNameSyntax { IsVar: true };
        }
    }
}
