using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Magnitudo.Analyzers;

public sealed partial class DimensionalAnalysisAnalyzer
{
    internal sealed partial class QuantityAnalysis
    {
        private QuantityValue GetSymbolElementQuantity(ISymbol symbol)
        {
            return GetDeclaredQuantity(symbol, ElementQuantityAttributeName, true);
        }

        private QuantityValue GetSymbolQuantity(ISymbol symbol)
        {
            var declared = GetDeclaredQuantity(symbol, QuantityAttributeName, false);
            if (declared.IsKnown)
                return declared;

            return symbol switch
            {
                ILocalSymbol local => LeafQuantity(BindingShadow(local), null),
                IParameterSymbol { ContainingSymbol: IMethodSymbol { MethodKind: MethodKind.AnonymousFunction } } lambdaParameter =>
                    LeafQuantity(LambdaParameterShadow(lambdaParameter), null),
                _ => declared
            };
        }

        private QuantityValue GetMethodReturnQuantity(IMethodSymbol method)
        {
            if (method.MethodKind == MethodKind.PropertyGet && method.AssociatedSymbol is IPropertySymbol property)
                return GetSymbolQuantity(property);

            return GetDeclaredQuantity(method, QuantityAttributeName, false);
        }

        private QuantityValue GetReturnStatementQuantity(IMethodSymbol method)
        {
            // In an async method, `return x;` produces the T of Task<T>, not the task itself.
            return method.IsAsync ? GetAwaitedQuantity(method) : GetMethodReturnQuantity(method);
        }

        private QuantityValue GetAwaitedQuantity(IMethodSymbol method)
        {
            return GetDeclaredQuantity(method, QuantityAttributeName, true);
        }

        /// <summary>
        ///     Reads the quantity a symbol declares itself, or else the quantity it inherits.
        /// </summary>
        /// <param name="symbol">A property, parameter, method (for its return), field, or local.</param>
        /// <param name="attributeName">The attribute that declares the quantity.</param>
        /// <param name="element">Reads the element type of a collection or <c>Task&lt;T&gt;</c> instead.</param>
        /// <param name="expectedType">See <see cref="GetSyntaxQuantity" />.</param>
        private QuantityValue GetDeclaredQuantity(
            ISymbol symbol, string attributeName, bool element, ITypeSymbol? expectedType = null)
        {
            symbol = AccessorProperty(symbol) ?? symbol;
            var own = GetOwnQuantity(symbol, attributeName, element, expectedType);
            return own.IsKnown ? own : GetInheritedQuantity(symbol, attributeName, element, expectedType);
        }

        /// <summary>
        ///     Reads the quantity from the attributes and the declared type of the symbol, without inheritance.
        /// </summary>
        /// <remarks>
        ///     For a method the attributes are the ones on the return value.
        /// </remarks>
        private QuantityValue GetOwnQuantity(
            ISymbol symbol, string attributeName, bool element, ITypeSymbol? expectedType = null)
        {
            var attributed = GetAttributeQuantity(QuantityAttributes(symbol), attributeName);
            return attributed.IsKnown ? attributed : GetSyntaxQuantity(symbol, element, expectedType);
        }

        // Caches the inherited quantity per kind of lookup: scalar, element, and awaited. A lookup with an
        // expected type bypasses the cache. Two threads can compute the same entry and get the same answer.
        private readonly ConcurrentDictionary<ISymbol, QuantityValue>[] _inherited =
        {
            new(SymbolEqualityComparer.Default),
            new(SymbolEqualityComparer.Default),
            new(SymbolEqualityComparer.Default)
        };

        /// <summary>
        ///     Reads the quantity of the first base member that has one.
        /// </summary>
        /// <remarks>
        ///     The base members are the overridden member, then the interface members the symbol implements.
        ///     The walk goes only upward through base members, so it cannot loop.
        /// </remarks>
        private QuantityValue GetInheritedQuantity(
            ISymbol symbol, string attributeName, bool element, ITypeSymbol? expectedType)
        {
            if (symbol is not (IPropertySymbol or IMethodSymbol or IParameterSymbol))
                return QuantityValue.Unknown;

            var cache = _inherited[attributeName == ElementQuantityAttributeName ? 1 : element ? 2 : 0];
            if (expectedType is null && cache.TryGetValue(symbol, out var cached))
                return cached;

            var result = QuantityValue.Unknown;
            foreach (var baseSymbol in GetBaseSymbols(symbol))
            {
                result = GetDeclaredQuantity(baseSymbol, attributeName, element, expectedType);
                if (result.IsKnown)
                    break;
            }

            if (expectedType is null)
                cache[symbol] = result;

            return result;
        }

        /// <summary>
        ///     Lists the members that <paramref name="symbol" /> overrides or implements, or the matching
        ///     parameters of those members.
        /// </summary>
        /// <remarks>
        ///     The overridden member comes first. Interface members follow in the order of
        ///     <see cref="ITypeSymbol.AllInterfaces" />. Only direct bases appear, because each base resolves its own.
        ///     A parameter maps to the base parameter with the same ordinal.
        /// </remarks>
        private static List<ISymbol> GetBaseSymbols(ISymbol symbol)
        {
            var result = new List<ISymbol>();
            if (symbol is not IParameterSymbol parameter)
            {
                AddBaseMembers(symbol, result);
                return result;
            }

            // The parameters of an indexer accessor stand for the parameters of the indexer.
            var container = parameter.ContainingSymbol;
            if (container is IMethodSymbol { AssociatedSymbol: IPropertySymbol { IsIndexer: true } indexer })
                container = indexer;

            var members = new List<ISymbol>();
            AddBaseMembers(container, members);
            foreach (var member in members)
            {
                var parameters = member switch
                {
                    IMethodSymbol method => method.Parameters,
                    IPropertySymbol property => property.Parameters,
                    _ => default
                };

                if (!parameters.IsDefault && parameter.Ordinal < parameters.Length)
                    result.Add(parameters[parameter.Ordinal]);
            }

            return result;
        }

        private static void AddBaseMembers(ISymbol member, List<ISymbol> result)
        {
            if (member is IMethodSymbol { MethodKind: not (MethodKind.Ordinary or MethodKind.UserDefinedOperator or
                    MethodKind.Conversion or MethodKind.ExplicitInterfaceImplementation) })
                return;

            switch (member)
            {
                case IMethodSymbol method:
                    if (method.OverriddenMethod is { } overriddenMethod)
                        result.Add(overriddenMethod);

                    result.AddRange(method.ExplicitInterfaceImplementations);
                    break;
                case IPropertySymbol property:
                    if (property.OverriddenProperty is { } overriddenProperty)
                        result.Add(overriddenProperty);

                    result.AddRange(property.ExplicitInterfaceImplementations);
                    break;
                default:
                    return;
            }

            if (member.ContainingType is not { } type)
                return;

            foreach (var @interface in type.AllInterfaces)
            {
                foreach (var candidate in @interface.GetMembers(member.Name))
                {
                    if (candidate.Kind != member.Kind || result.Contains(candidate, SymbolEqualityComparer.Default))
                        continue;

                    if (SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(candidate), member))
                        result.Add(candidate);
                }
            }
        }

        /// <summary>
        ///     Reports QNT010 for a property, indexer, or method whose own quantity differs from the quantity of a
        ///     member it overrides or implements.
        /// </summary>
        /// <remarks>
        ///     A member without its own quantity inherits, so it never reports. When several interface members
        ///     disagree with each other, the first one in <see cref="GetBaseSymbols" /> order wins and nothing is
        ///     reported.
        /// </remarks>
        internal void AnalyzeBaseMember(SymbolAnalysisContext context)
        {
            var symbol = context.Symbol;
            if (symbol.IsImplicitlyDeclared)
                return;

            switch (symbol)
            {
                case IPropertySymbol property:
                    CheckAgainstBases(context, property);
                    foreach (var parameter in property.Parameters)
                        CheckAgainstBases(context, parameter);

                    break;
                case IMethodSymbol method when method.MethodKind is MethodKind.Ordinary or MethodKind.UserDefinedOperator
                    or MethodKind.Conversion or MethodKind.ExplicitInterfaceImplementation:
                    CheckAgainstBases(context, method);
                    foreach (var parameter in method.Parameters)
                        CheckAgainstBases(context, parameter);

                    break;
            }
        }

        private void CheckAgainstBases(SymbolAnalysisContext context, ISymbol symbol)
        {
            var bases = GetBaseSymbols(symbol);
            if (bases.Count == 0)
                return;

            // `Task<Metre>` has the awaited quantity. Reading it as elements too would report twice.
            var lookups = symbol is IMethodSymbol method && IsTaskType(method.ReturnType)
                ? new[] { (QuantityAttributeName, true) }
                : new[] { (QuantityAttributeName, false), (ElementQuantityAttributeName, true) };

            foreach (var (attributeName, element) in lookups)
            {
                var own = GetOwnQuantity(symbol, attributeName, element);
                if (!own.IsKnown)
                    continue;

                var isElements = attributeName == ElementQuantityAttributeName;
                foreach (var baseSymbol in bases)
                {
                    var inherited = GetDeclaredQuantity(baseSymbol, attributeName, element);
                    if (!AreIncompatible(own, inherited))
                        continue;

                    context.ReportDiagnostic(
                        Diagnostic.Create(
                            Diagnostics.ConflictingBaseQuantity,
                            GetTypeLocation(symbol),
                            Describe(symbol),
                            isElements ? ElementsText(own) : Text(own),
                            Describe(baseSymbol),
                            isElements ? ElementsText(inherited) : Text(inherited)));
                }
            }
        }

        private static string Describe(ISymbol symbol)
        {
            return symbol is IParameterSymbol parameter
                ? Describe(parameter.ContainingSymbol is IMethodSymbol { AssociatedSymbol: { } associated }
                    ? associated
                    : parameter.ContainingSymbol) + "." + parameter.Name
                : symbol.ContainingType.Name + "." + (symbol is IPropertySymbol { IsIndexer: true } ? "this[]" : symbol.Name);
        }

        private Location GetTypeLocation(ISymbol symbol)
        {
            return GetWrittenType(symbol)?.GetLocation() ?? symbol.Locations.FirstOrDefault() ?? Location.None;
        }

        // A method declares its quantity on the return value. Any other symbol declares it on itself.
        private static ImmutableArray<AttributeData> QuantityAttributes(ISymbol symbol)
        {
            return symbol is IMethodSymbol method ? method.GetReturnTypeAttributes() : symbol.GetAttributes();
        }

        // Matches `Magnitudo.QuantityAttribute` or `Magnitudo.ElementQuantityAttribute` by its name chain, from any
        // assembly. This avoids a display string for each attribute of each symbol.
        private static bool IsMagnitudoAttribute(INamedTypeSymbol? type, string attributeName)
        {
            // An unresolved attribute has no reliable namespace chain, so it keeps the display-string match.
            if (type is IErrorTypeSymbol)
                return type.ToDisplayString() == attributeName;

            string name = attributeName == ElementQuantityAttributeName ? "ElementQuantityAttribute" : "QuantityAttribute";
            return type is
                   {
                       ContainingType: null,
                       ContainingNamespace: { Name: "Magnitudo", ContainingNamespace.IsGlobalNamespace: true }
                   } &&
                   type.MetadataName == name;
        }

        private QuantityValue GetAttributeQuantity(ImmutableArray<AttributeData> attributes, string attributeName)
        {
            foreach (var attribute in attributes)
            {
                if (!IsMagnitudoAttribute(attribute.AttributeClass, attributeName) ||
                    attribute.ConstructorArguments.Length != 1 ||
                    attribute.ConstructorArguments[0].Value is not string id ||
                    !_catalog.TryGetId(id, out var definition))
                    continue;

                return QuantityValue.From(definition);
            }

            return QuantityValue.Unknown;
        }
    }
}
