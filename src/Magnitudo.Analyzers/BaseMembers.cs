using System.Collections.Concurrent;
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
        ///     Returns the shadow that the base list of <paramref name="derived" /> writes for the type
        ///     <paramref name="owner" />.
        /// </summary>
        /// <param name="derived">The type that overrides or implements a member.</param>
        /// <param name="owner">The generic type that declares the base member.</param>
        /// <param name="depth">The depth of the walk through intermediate base types.</param>
        /// <returns>
        ///     The shadow of the base list entry, such as <c>IShape&lt;Metre&gt;</c>. An entry that only derives from
        ///     <paramref name="owner" /> is projected through its own base list. The result is
        ///     <see cref="Shadow.Opaque" /> when no declaration in this compilation names the base.
        /// </returns>
        private Shadow BaseListShadow(INamedTypeSymbol derived, INamedTypeSymbol owner, int depth = 0)
        {
            if (depth > MaxAliasDepth)
                return Shadow.Opaque;

            foreach (var declaration in SourceDeclarations(derived))
            {
                if (declaration is not BaseTypeDeclarationSyntax { BaseList: { } list })
                    continue;

                foreach (var entry in list.Types)
                {
                    var shadow = ReadType(entry.Type, null);
                    if (shadow.Type is not INamedTypeSymbol named || !DerivesFrom(named, owner))
                        continue;

                    if (SameDefinition(named, owner))
                        return shadow;

                    var parameters = AllTypeParameters(named.OriginalDefinition);
                    var inner = BaseListShadow(named.OriginalDefinition, owner, depth + 1);
                    if (inner.Kind != ShadowKind.Opaque && shadow.Children.Length == parameters.Count)
                    {
                        return Substitute(
                            inner,
                            parameter =>
                            {
                                var index = IndexOf(parameters, parameter);
                                return index < 0 ? null : shadow.Children[index];
                            });
                    }

                    var aligned = AsDefinition(shadow, owner);
                    if (aligned.Kind != ShadowKind.Opaque)
                        return aligned;
                }
            }

            return Shadow.Opaque;
        }

        private static bool DerivesFrom(INamedTypeSymbol type, INamedTypeSymbol owner)
        {
            var definition = owner.OriginalDefinition;
            if (SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, definition))
                return true;

            // An interface that the type implements twice is ambiguous for FindBase, and it is still a base.
            return FindBase(type, definition, out var ambiguous) is not null || ambiguous;
        }

        /// <summary>
        ///     Returns the shadow that stands for the base type of an override or implementation, as the derived
        ///     type writes it.
        /// </summary>
        /// <remarks>
        ///     The result is <see cref="Shadow.Opaque" /> when the base member belongs to a type with no type
        ///     parameters, because the base member then needs no substitution.
        /// </remarks>
        private Shadow BaseReceiver(ISymbol symbol, ISymbol baseSymbol)
        {
            var baseOwner = (baseSymbol.OriginalDefinition is IParameterSymbol baseParameter
                ? baseParameter.ContainingSymbol
                : baseSymbol.OriginalDefinition).ContainingType;

            var derivedOwner = (symbol is IParameterSymbol parameter ? parameter.ContainingSymbol : symbol).ContainingType;
            if (baseOwner is null || derivedOwner is null)
                return Shadow.Opaque;

            for (var container = baseOwner; container is not null; container = container.ContainingType)
            {
                if (container.TypeParameters.Length > 0)
                    return BaseListShadow(derivedOwner, baseOwner);
            }

            return Shadow.Opaque;
        }

        /// <summary>
        ///     Reads the quantity that a base member declares, with the type arguments that the derived type writes.
        /// </summary>
        /// <remarks>
        ///     When the base member is not in a generic type, or the derived type writes no alias for it, this is
        ///     <see cref="GetDeclaredQuantity" /> of the base member. A base member that inherits through a second
        ///     generic base is not projected.
        /// </remarks>
        private QuantityValue GetBaseQuantity(
            ISymbol symbol, ISymbol baseSymbol, string attributeName, bool element, ITypeSymbol? expectedType)
        {
            var receiver = BaseReceiver(symbol, baseSymbol);
            if (receiver.Kind != ShadowKind.Opaque)
            {
                var attributed = GetAttributeQuantity(QuantityAttributes(baseSymbol), attributeName);
                if (attributed.IsKnown)
                    return attributed;

                var shadow = MemberShadow(receiver, baseSymbol);
                var projected = LeafQuantity(element ? LegacyElementOf(shadow) : shadow, expectedType);
                if (projected.IsKnown)
                    return projected;
            }

            return GetDeclaredQuantity(baseSymbol, attributeName, element, expectedType);
        }

        // The written shadow of a member plus the quantities of its own attributes. A Task return takes the
        // awaited quantity from [Quantity].
        private Shadow OwnDeclaredShadow(ISymbol symbol, bool task)
        {
            return OverlayAttributes(GetSyntaxShadow(symbol), symbol, task);
        }

        private Shadow OverlayAttributes(Shadow shadow, ISymbol symbol, bool task)
        {
            var attributes = QuantityAttributes(symbol);
            var root = GetAttributeQuantity(attributes, QuantityAttributeName);
            return task
                ? Overlay(shadow, QuantityValue.Unknown, root)
                : Overlay(shadow, root, GetAttributeQuantity(attributes, ElementQuantityAttributeName));
        }

        // The shadow of a base member as the derived type sees it: the projected written type, then the
        // attributes and inherited quantities of the base member in the positions that are still unknown.
        private Shadow BaseMemberShadow(ISymbol symbol, ISymbol baseSymbol, bool task)
        {
            var shadow = OverlayAttributes(MemberShadow(BaseReceiver(symbol, baseSymbol), baseSymbol), baseSymbol, task);
            var root = task || IsKnownLeaf(shadow)
                ? QuantityValue.Unknown
                : GetDeclaredQuantity(baseSymbol, QuantityAttributeName, false);

            var elementShadow = LegacyElementOf(shadow);
            var element = IsKnownLeaf(elementShadow)
                ? QuantityValue.Unknown
                : task
                    ? GetDeclaredQuantity(baseSymbol, QuantityAttributeName, true)
                    : GetDeclaredQuantity(baseSymbol, ElementQuantityAttributeName, true);

            return Overlay(shadow, root, element);
        }

        private static bool IsKnownLeaf(Shadow shadow)
        {
            return shadow.Kind == ShadowKind.Leaf && shadow.Quantity.IsKnown;
        }

        // Walks both shadows together and collects each position where both sides are known and disagree. A position
        // below the root carries the last edge that led to it, so the message can name it. A tuple only groups
        // positions and keeps the edge of its parent. The awaited quantity of a task is the quantity of the member,
        // so the argument of the task itself has no edge.
        private void CollectBaseConflicts(
            Shadow own, Shadow other, FlowEdge? edge, bool task,
            List<(QuantityValue Own, QuantityValue Base, FlowEdge? Edge)> found)
        {
            switch (own.Kind)
            {
                case ShadowKind.Leaf when other.Kind == ShadowKind.Leaf:
                    if (AreIncompatible(own.Quantity, other.Quantity))
                        found.Add((own.Quantity, other.Quantity, edge));

                    break;
                case ShadowKind.Array when other.Kind == ShadowKind.Array:
                    CollectBaseConflicts(own.Children[0], other.Children[0], new FlowEdge(own, 0), task, found);
                    break;
                case ShadowKind.Pointer when other.Kind == ShadowKind.Pointer:
                    CollectBaseConflicts(own.Children[0], other.Children[0], new FlowEdge(own, 0), task, found);
                    break;
                case ShadowKind.FunctionPointer when other.Kind == ShadowKind.FunctionPointer &&
                                                     own.Children.Length == other.Children.Length:
                    for (var i = 0; i < own.Children.Length; i++)
                        CollectBaseConflicts(own.Children[i], other.Children[i], new FlowEdge(own, i), task, found);

                    break;
                case ShadowKind.Named when other.Kind == ShadowKind.Named &&
                                           own.Children.Length == other.Children.Length &&
                                           own.Type is not null && other.Type is not null &&
                                           SameDefinition(own.Type, other.Type):
                {
                    var plain = task && edge is null && IsTaskType(own.Type);
                    for (var i = 0; i < own.Children.Length; i++)
                    {
                        CollectBaseConflicts(
                            own.Children[i],
                            other.Children[i],
                            own.IsTuple ? edge : plain ? null : new FlowEdge(own, i),
                            task,
                            found);
                    }

                    break;
                }
            }
        }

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
                result = GetBaseQuantity(symbol, baseSymbol, attributeName, element, expectedType);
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
            var task = symbol is IMethodSymbol method && IsTaskType(method.ReturnType);
            var own = OwnDeclaredShadow(symbol, task);
            if (own.Kind == ShadowKind.Opaque)
                return;

            var found = new List<(QuantityValue Own, QuantityValue Base, FlowEdge? Edge)>();
            foreach (var baseSymbol in bases)
            {
                found.Clear();
                CollectBaseConflicts(own, BaseMemberShadow(symbol, baseSymbol, task), null, task, found);
                foreach (var (ownQuantity, baseQuantity, edge) in found)
                {
                    context.ReportDiagnostic(
                        Diagnostic.Create(
                            Diagnostics.ConflictingBaseQuantity,
                            GetTypeLocation(symbol),
                            Describe(symbol),
                            QuantityAt(edge, ownQuantity),
                            Describe(baseSymbol),
                            QuantityAt(edge, baseQuantity)));
                }
            }
        }

        private static string Describe(ISymbol symbol)
        {
            if (symbol is IParameterSymbol parameter)
            {
                return Describe(parameter.ContainingSymbol is IMethodSymbol { AssociatedSymbol: { } associated }
                    ? associated
                    : parameter.ContainingSymbol) + "." + parameter.Name;
            }

            return symbol.ContainingType.Name + "." + MemberName(symbol);
        }

        // An explicit implementation is named `IG<Metre>.Get` as written. The symbol name has the erased type
        // arguments, as in `IG<System.Single>.Get`, and that hides the alias.
        private static string MemberName(ISymbol symbol)
        {
            foreach (var reference in symbol.DeclaringSyntaxReferences)
            {
                var written = reference.GetSyntax() switch
                {
                    MethodDeclarationSyntax { ExplicitInterfaceSpecifier: { } specifier } method =>
                        specifier.Name.WithoutTrivia() + "." + method.Identifier.ValueText,
                    PropertyDeclarationSyntax { ExplicitInterfaceSpecifier: { } specifier } property =>
                        specifier.Name.WithoutTrivia() + "." + property.Identifier.ValueText,
                    IndexerDeclarationSyntax { ExplicitInterfaceSpecifier: { } specifier } =>
                        specifier.Name.WithoutTrivia() + ".this[]",
                    _ => null
                };

                if (written is not null)
                    return written;
            }

            return symbol is IPropertySymbol { IsIndexer: true } ? "this[]" : symbol.Name;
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
