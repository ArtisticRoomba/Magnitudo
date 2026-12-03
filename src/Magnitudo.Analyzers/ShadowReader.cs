using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Magnitudo.Analyzers;

public sealed partial class DimensionalAnalysisAnalyzer
{
    internal sealed partial class QuantityAnalysis
    {
        private const int MaxAliasDepth = 16;

        // The shadow of each declaring reference in this compilation, in declaration order.
        private readonly ConcurrentDictionary<ISymbol, ImmutableArray<Shadow>> _syntaxShadows =
            new(SymbolEqualityComparer.Default);

        // The shadow of each written type, with the type that the syntax binds to. Two threads can compute the same
        // entry, and both get the same answer.
        private readonly ConcurrentDictionary<TypeSyntax, (Shadow Shadow, ITypeSymbol? Bound)> _writtenTypes = new();

        /// <summary>
        ///     Reads the quantities that a written type puts at each position of the erased type.
        /// </summary>
        /// <param name="syntax">The type as written, or <see langword="null" /> when there is none.</param>
        /// <param name="type">
        ///     The erased type that <paramref name="syntax" /> names, or <see langword="null" /> when it is not known.
        ///     When the syntax binds to a different type, the result is <see cref="FromSymbol" /> of this type.
        /// </param>
        /// <remarks>
        ///     <c>Nullable&lt;T&gt;</c>, <c>ref</c>, and <c>scoped</c> are transparent. Syntax from another
        ///     compilation has no usable semantic model here, so it reads like a missing syntax.
        /// </remarks>
        internal Shadow ReadType(TypeSyntax? syntax, ITypeSymbol? type)
        {
            syntax = StripTransparent(syntax);
            if (syntax is null || !_compilation.ContainsSyntaxTree(syntax.SyntaxTree))
                return FromSymbol(type);

            if (!_writtenTypes.TryGetValue(syntax, out var written))
            {
                // The read and the bound type depend on the syntax alone, never on `type`.
                var read = ReadCore(syntax, 0);
                written = (read, read.Kind != ShadowKind.Opaque ? BoundType(GetSemanticModel(syntax), syntax) : null);
                _writtenTypes[syntax] = written;
            }

            if (type is not null && written.Shadow.Kind != ShadowKind.Opaque && written.Bound is { } bound &&
                !SameDefinition(bound, type))
                return FromSymbol(type);

            return written.Shadow;
        }

        /// <summary>
        ///     Returns <paramref name="declared" />, or the structure of <paramref name="type" /> when the declared
        ///     shadow has no information.
        /// </summary>
        internal Shadow DeclaredOrStructure(Shadow declared, ITypeSymbol? type)
        {
            return declared.Kind == ShadowKind.Opaque ? FromSymbol(type) : declared;
        }

        /// <summary>
        ///     Builds the structure of an erased type with no quantities.
        /// </summary>
        /// <remarks>
        ///     A type without generic arguments is a leaf with an unknown quantity. A type parameter keeps its
        ///     own kind. A <see langword="null" /> type is <see cref="Shadow.Opaque" />.
        /// </remarks>
        internal Shadow FromSymbol(ITypeSymbol? type)
        {
            type = UnwrapNullable(type);
            switch (type)
            {
                case null:
                    return Shadow.Opaque;
                case ITypeParameterSymbol:
                    return Shadow.TypeParameter(type);
                case IArrayTypeSymbol array:
                    return Shadow.Array(array, FromSymbol(array.ElementType));
                case IPointerTypeSymbol pointer:
                    return Shadow.Pointer(pointer, FromSymbol(pointer.PointedAtType));
                case IFunctionPointerTypeSymbol functionPointer:
                {
                    var children = ImmutableArray.CreateBuilder<Shadow>();
                    foreach (var parameter in functionPointer.Signature.Parameters)
                        children.Add(FromSymbol(parameter.Type));

                    children.Add(FromSymbol(functionPointer.Signature.ReturnType));
                    return Shadow.FunctionPointer(functionPointer, children.ToImmutable());
                }
                case INamedTypeSymbol named when !LaneVectors.IsLaneVector(named):
                {
                    var children = new List<Shadow>();
                    AddSymbolChildren(children, named);
                    return children.Count == 0
                        ? Shadow.Leaf(named, QuantityValue.Unknown)
                        : Shadow.Named(named, children.ToImmutableArray());
                }
                default:
                    return Shadow.Leaf(type, QuantityValue.Unknown);
            }
        }

        // Whether FromSymbol gives a leaf, without building the shadow. The two must stay in step.
        private static bool IsLeafType(ITypeSymbol? type)
        {
            type = UnwrapNullable(type);
            switch (type)
            {
                case null or ITypeParameterSymbol or IArrayTypeSymbol or IPointerTypeSymbol or IFunctionPointerTypeSymbol:
                    return false;
                case INamedTypeSymbol named when !LaneVectors.IsLaneVector(named):
                    for (var container = named; container is not null; container = container.ContainingType)
                    {
                        if (container.TypeArguments.Length > 0)
                            return false;
                    }

                    return true;
                default:
                    return true;
            }
        }

        /// <summary>
        ///     Returns the shadow of the first declaration of <paramref name="symbol" /> that writes a type.
        /// </summary>
        /// <remarks>
        ///     Only declarations in this compilation count. A symbol with no such declaration gets
        ///     <see cref="Shadow.Opaque" />.
        /// </remarks>
        internal Shadow GetSyntaxShadow(ISymbol symbol)
        {
            var shadows = GetSyntaxShadows(symbol);
            return shadows.IsEmpty ? Shadow.Opaque : shadows[0];
        }

        /// <summary>
        ///     Returns the shadow of each declaration of <paramref name="symbol" /> that writes a type.
        /// </summary>
        /// <remarks>
        ///     A partial member can write its type on more than one declaration. Callers that look for a known
        ///     quantity try the shadows in order.
        /// </remarks>
        private ImmutableArray<Shadow> GetSyntaxShadows(ISymbol symbol)
        {
            return _syntaxShadows.GetOrAdd(symbol, key =>
            {
                var builder = ImmutableArray.CreateBuilder<Shadow>();
                foreach (var reference in InCompilation(DeclaringReferences(key)))
                {
                    var type = GetDeclaredType(reference.GetSyntax());
                    if (type is null)
                        continue;

                    builder.Add(ReadType(type, GetDeclaredSymbolType(key)));
                }

                return builder.ToImmutable();
            });
        }

        private static readonly System.Reflection.PropertyInfo?[] PartialPartProperties =
        {
            typeof(IPropertySymbol).GetProperty("PartialDefinitionPart"),
            typeof(IPropertySymbol).GetProperty("PartialImplementationPart"),
            typeof(IEventSymbol).GetProperty("PartialDefinitionPart"),
            typeof(IEventSymbol).GetProperty("PartialImplementationPart")
        };

        /// <summary>
        ///     Lists the declaring references of a symbol, with the defining declaration of a partial member first.
        /// </summary>
        /// <remarks>
        ///     Partial properties, indexers, and events exist only in newer Roslyn versions, so the other part is
        ///     found by reflection. A host without them gives the references in declaration order.
        /// </remarks>
        private static IEnumerable<SyntaxReference> DeclaringReferences(ISymbol symbol)
        {
            ISymbol? definition = null;
            ISymbol? implementation = null;
            switch (symbol)
            {
                case IMethodSymbol method:
                    definition = method.PartialDefinitionPart;
                    implementation = method.PartialImplementationPart;
                    break;
                case IPropertySymbol:
                    definition = ReadOptionalProperty(PartialPartProperties[0], symbol) as ISymbol;
                    implementation = ReadOptionalProperty(PartialPartProperties[1], symbol) as ISymbol;
                    break;
                case IEventSymbol:
                    definition = ReadOptionalProperty(PartialPartProperties[2], symbol) as ISymbol;
                    implementation = ReadOptionalProperty(PartialPartProperties[3], symbol) as ISymbol;
                    break;
            }

            if (definition is null && implementation is null)
                return symbol.DeclaringSyntaxReferences;

            // The symbol is one part. A definition part names its implementation, and the reverse.
            var parts = definition is not null
                ? new[] { definition, symbol }
                : new[] { symbol, implementation! };

            return parts.SelectMany(part => part.DeclaringSyntaxReferences).Distinct();
        }

        /// <summary>
        ///     Prints the shadow of the declared type of <paramref name="symbol" /> for tests.
        /// </summary>
        internal string DescribeDeclaredShadow(ISymbol symbol)
        {
            return GetSyntaxShadow(symbol).ToString();
        }

        /// <summary>
        ///     Returns the shadow that the old syntax readers treated as the element of a collection type.
        /// </summary>
        /// <remarks>
        ///     An array gives its innermost element, so <c>Metre[][]</c> holds <c>Metre</c>. A lane vector is its
        ///     own element. A generic type gives the type argument that its <c>IEnumerable&lt;T&gt;</c> uses. A
        ///     dictionary entry and a group give their value. A type that is not enumerable gives its last own
        ///     argument. Anything else, including a tuple, gives <see cref="Shadow.Opaque" />.
        /// </remarks>
        internal Shadow LegacyElementOf(Shadow shadow)
        {
            switch (shadow.Kind)
            {
                case ShadowKind.Array:
                {
                    var element = shadow.Children[0];
                    while (element.Kind == ShadowKind.Array)
                        element = element.Children[0];

                    return element;
                }
                case ShadowKind.Leaf:
                    return LaneVectors.IsLaneVector(shadow.Type) ? shadow : Shadow.Opaque;
                case ShadowKind.Named when !shadow.IsTuple:
                {
                    var index = LegacyElementIndex(shadow);
                    return index < 0 ? Shadow.Opaque : shadow.Children[index];
                }
                default:
                    return Shadow.Opaque;
            }
        }

        /// <summary>
        ///     Returns the index in <see cref="Shadow.Children" /> of the element that <see cref="LegacyElementOf" />
        ///     picks for a named type, or -1 when there is none.
        /// </summary>
        internal int LegacyElementIndex(Shadow shadow)
        {
            var named = shadow.Type as INamedTypeSymbol;
            var own = named?.TypeArguments.Length ?? shadow.Children.Length;
            if (own == 0 || own > shadow.Children.Length)
                return -1;

            var offset = shadow.Children.Length - own;
            if (named is null)
                return shadow.Children.Length - 1;

            return GetEnumerableElementIndex(named) switch
            {
                -1 => shadow.Children.Length - 1,
                var index and >= 0 when index < own => offset + index,
                _ => -1
            };
        }

        /// <summary>
        ///     Returns the shadow of a tuple element by its flat index.
        /// </summary>
        /// <remarks>
        ///     A tuple of eight or more elements nests the rest in its eighth child. The index counts through
        ///     the nesting. An index past the end gives <see cref="Shadow.Opaque" />.
        /// </remarks>
        internal Shadow TupleElement(Shadow tuple, int index)
        {
            while (index >= 7 && tuple.Children.Length == 8 && tuple.Children[7].IsTuple)
            {
                tuple = tuple.Children[7];
                index -= 7;
            }

            return index >= 0 && index < tuple.Children.Length
                ? tuple.Children[index]
                : Shadow.Opaque;
        }

        /// <summary>
        ///     Returns the shadow of a field of a tuple by its position.
        /// </summary>
        /// <param name="tuple">The shadow of the tuple value.</param>
        /// <param name="field">A field of the tuple type, such as <c>Item1</c>, <c>Item9</c>, <c>Rest</c>, or a name.</param>
        /// <remarks>
        ///     A named element maps to its <c>ItemN</c> field. The result is <see cref="Shadow.Opaque" /> when
        ///     <paramref name="tuple" /> is not a tuple.
        /// </remarks>
        internal Shadow TupleFieldShadow(Shadow tuple, IFieldSymbol field)
        {
            if (!tuple.IsTuple)
                return Shadow.Opaque;

            var name = (field.CorrespondingTupleField ?? field).Name;
            if (name == "Rest")
                return tuple.Children.Length == 8 ? tuple.Children[7] : Shadow.Opaque;

            return name.StartsWith("Item", StringComparison.Ordinal) &&
                   int.TryParse(name.Substring(4), out var number) && number >= 1
                ? TupleElement(tuple, number - 1)
                : Shadow.Opaque;
        }

        private QuantityValue LeafQuantity(Shadow shadow, ITypeSymbol? expectedType)
        {
            if (shadow.Kind != ShadowKind.Leaf || !shadow.Quantity.IsKnown)
                return QuantityValue.Unknown;

            if (expectedType is not null)
            {
                // An element of `Vector<Pascal>[]` has type `Vector<float>` and resolves to the lane alias.
                var target = LaneVectors.TryGetLaneType(shadow.Type, out var vectorLane) ? vectorLane : shadow.Type;
                var expected = UnwrapNullable(expectedType);
                bool matches = SymbolEqualityComparer.Default.Equals(target, expected) ||
                               (LaneVectors.TryGetLaneType(expected, out var lane) &&
                                SymbolEqualityComparer.Default.Equals(target, lane));

                if (!matches)
                    return QuantityValue.Unknown;
            }

            return shadow.Quantity;
        }

        private SemanticModel GetSemanticModel(SyntaxNode node)
        {
            return _semanticModels.GetOrAdd(node.SyntaxTree, tree => _compilation.GetSemanticModel(tree));
        }

        /// <summary>
        ///     Returns the declaring syntax of <paramref name="symbol" /> that belongs to this compilation.
        /// </summary>
        /// <remarks>
        ///     A <c>CompilationReference</c> from an IDE project reference exposes syntax of another compilation.
        ///     <c>GetSemanticModel</c> throws for such a tree, so callers must not see it.
        /// </remarks>
        private IEnumerable<SyntaxNode> SourceDeclarations(ISymbol symbol, CancellationToken token = default)
        {
            foreach (var reference in InCompilation(symbol.DeclaringSyntaxReferences))
                yield return reference.GetSyntax(token);
        }

        // Keeps the order of the references. A CompilationReference from an IDE project reference exposes syntax of
        // another compilation, and GetSemanticModel throws for such a tree.
        private IEnumerable<SyntaxReference> InCompilation(IEnumerable<SyntaxReference> references)
        {
            foreach (var reference in references)
            {
                if (_compilation.ContainsSyntaxTree(reference.SyntaxTree))
                    yield return reference;
            }
        }

        private bool IsDeclaredInSource(ISymbol symbol)
        {
            foreach (var reference in symbol.DeclaringSyntaxReferences)
            {
                if (_compilation.ContainsSyntaxTree(reference.SyntaxTree))
                    return true;
            }

            return false;
        }

        /// <summary>
        ///     Returns the first type that a source declaration of <paramref name="symbol" /> writes, or
        ///     <see langword="null" />.
        /// </summary>
        private TypeSyntax? GetWrittenType(ISymbol symbol, CancellationToken token = default)
        {
            return SourceDeclarations(symbol, token).Select(GetDeclaredType).FirstOrDefault(type => type is not null);
        }

        // `scoped` appeared in Roslyn 4.4. The analyzer compiles against 4.0, so it matches the node by name.
        private static TypeSyntax? StripTransparent(TypeSyntax? type)
        {
            while (type is not null)
            {
                if (type is NullableTypeSyntax nullable)
                    type = nullable.ElementType;
                else if (type is RefTypeSyntax reference)
                    type = reference.Type;
                else if (type.GetType().Name == "ScopedTypeSyntax")
                    type = type.ChildNodes().OfType<TypeSyntax>().FirstOrDefault();
                else
                    break;
            }

            return type;
        }

        private static ITypeSymbol? BoundType(SemanticModel model, TypeSyntax syntax)
        {
            return UnwrapNullable(WrittenType(model, syntax));
        }

        // The type of a name in a `new` expression has no type info, so the symbol info stands in.
        private static ITypeSymbol? WrittenType(SemanticModel model, TypeSyntax syntax)
        {
            var type = model.GetTypeInfo(syntax).Type;
            if (type is null or IErrorTypeSymbol)
                type = model.GetSymbolInfo(syntax).Symbol as ITypeSymbol ?? type;

            return type;
        }

        private static bool SameDefinition(ITypeSymbol left, ITypeSymbol right)
        {
            return SymbolEqualityComparer.Default.Equals(
                UnwrapNullable(left)!.OriginalDefinition, UnwrapNullable(right)!.OriginalDefinition);
        }

        private Shadow ReadCore(TypeSyntax? syntax, int aliasDepth)
        {
            syntax = StripTransparent(syntax);
            if (syntax is null || !_compilation.ContainsSyntaxTree(syntax.SyntaxTree))
                return Shadow.Opaque;

            var model = GetSemanticModel(syntax);
            switch (syntax)
            {
                case ArrayTypeSyntax array:
                    return ReadArray(model, array, 0, BoundType(model, array), aliasDepth);
                case TupleTypeSyntax tuple:
                    return NestTuple(
                        tuple.Elements.Count,
                        i => ReadCore(tuple.Elements[i].Type, aliasDepth),
                        BoundType(model, tuple) as INamedTypeSymbol);
                case PointerTypeSyntax pointer:
                    return Shadow.Pointer(BoundType(model, pointer), ReadCore(pointer.ElementType, aliasDepth));
                case FunctionPointerTypeSyntax functionPointer:
                {
                    var children = ImmutableArray.CreateBuilder<Shadow>();
                    foreach (var parameter in functionPointer.ParameterList.Parameters)
                        children.Add(ReadCore(parameter.Type, aliasDepth));

                    return Shadow.FunctionPointer(BoundType(model, functionPointer), children.ToImmutable());
                }
                case NameSyntax name:
                    return ReadName(model, name, aliasDepth);
                default:
                    return syntax is PredefinedTypeSyntax
                        ? Shadow.Leaf(BoundType(model, syntax), QuantityValue.Unknown)
                        : FromSymbol(BoundType(model, syntax));
            }
        }

        // The first rank specifier is the outermost array, so `Metre[][,]` is a one-dimensional array of
        // two-dimensional arrays.
        private Shadow ReadArray(SemanticModel model, ArrayTypeSyntax array, int index, ITypeSymbol? symbol, int depth)
        {
            if (index == array.RankSpecifiers.Count)
                return ReadCore(array.ElementType, depth);

            var element = (symbol as IArrayTypeSymbol)?.ElementType;
            return Shadow.Array(symbol, ReadArray(model, array, index + 1, element, depth));
        }

        private Shadow ReadName(SemanticModel model, NameSyntax name, int aliasDepth)
        {
            if (name is IdentifierNameSyntax { IsVar: true })
                return Shadow.Opaque;

            var written = WrittenType(model, name);
            var bound = UnwrapNullable(written);
            var alias = model.GetAliasInfo(name);
            if (alias is not null)
            {
                if (_catalog.TryGetAlias(alias.Name, out var definition))
                    return Shadow.Leaf(alias.Target as ITypeSymbol ?? bound, QuantityValue.From(definition));

                // C# 12 allows `using Pair = (Metre, Second);`. The compiler erases the alias, so read its target.
                if (aliasDepth < MaxAliasDepth &&
                    alias.DeclaringSyntaxReferences.FirstOrDefault() is { } reference &&
                    _compilation.ContainsSyntaxTree(reference.SyntaxTree) &&
                    reference.GetSyntax() is UsingDirectiveSyntax directive &&
                    directive.ChildNodes().OfType<TypeSyntax>().LastOrDefault() is { } target)
                {
                    return ReadCore(target, aliasDepth + 1);
                }

                return FromSymbol(alias.Target as ITypeSymbol ?? bound);
            }

            if (bound is ITypeParameterSymbol)
                return Shadow.TypeParameter(bound);

            var generic = GetGenericName(name);

            // `Nullable<Metre>` reads like `Metre?`.
            if (generic is { TypeArgumentList.Arguments.Count: 1 } &&
                written is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T })
                return ReadCore(generic.TypeArgumentList.Arguments[0], aliasDepth);

            if (generic is { TypeArgumentList.Arguments.Count: 1 } && LaneVectors.IsLaneVector(bound))
            {
                // A vector has the quantity of its lanes: `Vector<Pascal>` is a pressure.
                var lane = ReadCore(generic.TypeArgumentList.Arguments[0], aliasDepth);
                return Shadow.Leaf(bound, lane.Kind == ShadowKind.Leaf ? lane.Quantity : QuantityValue.Unknown);
            }

            if (bound is not INamedTypeSymbol named)
                return Shadow.Leaf(bound, QuantityValue.Unknown);

            var children = new List<Shadow>();
            AddNameChildren(children, name, named, aliasDepth);
            return children.Count == 0
                ? Shadow.Leaf(named, QuantityValue.Unknown)
                : Shadow.Named(named, children.ToImmutableArray());
        }

        private static GenericNameSyntax? GetGenericName(NameSyntax name)
        {
            return name switch
            {
                GenericNameSyntax generic => generic,
                QualifiedNameSyntax { Right: GenericNameSyntax generic } => generic,
                AliasQualifiedNameSyntax { Name: GenericNameSyntax generic } => generic,
                _ => null
            };
        }

        // The type arguments of each containing type come first, then the own arguments. A written level
        // reads its arguments from the syntax. A level the name does not spell out reads from the symbol.
        private void AddNameChildren(List<Shadow> children, NameSyntax? name, INamedTypeSymbol symbol, int aliasDepth)
        {
            if (symbol.ContainingType is { } container)
            {
                if (name is QualifiedNameSyntax qualified)
                    AddNameChildren(children, qualified.Left, container, aliasDepth);
                else
                    AddSymbolChildren(children, container);
            }

            var generic = name is null ? null : GetGenericName(name);
            if (generic is not null && generic.TypeArgumentList.Arguments.Count == symbol.TypeArguments.Length)
            {
                foreach (var argument in generic.TypeArgumentList.Arguments)
                    children.Add(ReadCore(argument, aliasDepth));

                return;
            }

            foreach (var argument in symbol.TypeArguments)
                children.Add(FromSymbol(argument));
        }

        private void AddSymbolChildren(List<Shadow> children, INamedTypeSymbol symbol)
        {
            if (symbol.ContainingType is { } container)
                AddSymbolChildren(children, container);

            foreach (var argument in symbol.TypeArguments)
                children.Add(FromSymbol(argument));
        }

        /// <summary>
        ///     Decides whether a type holds elements that carry a quantity: an array, a span, a memory, or an
        ///     <c>IEnumerable&lt;T&gt;</c>.
        /// </summary>
        /// <remarks>
        ///     A lane vector and <c>Nullable&lt;T&gt;</c> are scalars with one quantity, so they do not count.
        /// </remarks>
        private static bool IsCollectionType(ITypeSymbol? type)
        {
            type = UnwrapNullable(type);
            if (type is IArrayTypeSymbol)
                return true;

            if (type is not INamedTypeSymbol { IsGenericType: true } named || LaneVectors.IsLaneVector(type))
                return false;

            if (LaneVectors.IsSpanOrMemory(named))
                return true;

            return named.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T ||
                   named.AllInterfaces.Any(
                       @interface => @interface.OriginalDefinition.SpecialType ==
                                     SpecialType.System_Collections_Generic_IEnumerable_T);
        }

        private static ITypeSymbol? GetSymbolType(ISymbol symbol)
        {
            return symbol switch
            {
                ILocalSymbol local => local.Type,
                IFieldSymbol field => field.Type,
                IPropertySymbol property => property.Type,
                IParameterSymbol parameter => parameter.Type,
                _ => null
            };
        }

        /// <summary>
        ///     Reads a quantity from the alias in the declared type of <paramref name="symbol" />.
        /// </summary>
        /// <param name="symbol">The declared symbol.</param>
        /// <param name="element">Reads the element type of an array or generic type instead.</param>
        /// <param name="expectedType">
        ///     When not <see langword="null" />, the alias must erase to this type, ignoring <c>Nullable&lt;T&gt;</c>.
        /// </param>
        /// <remarks>
        ///     Only a real alias resolves. A user type that shares a name with a catalog alias is not a quantity.
        ///     Declarations in another compilation have no syntax tree here, so they count as unannotated. That
        ///     matches the rule that aliases do not cross assemblies.
        /// </remarks>
        private QuantityValue GetSyntaxQuantity(ISymbol symbol, bool element, ITypeSymbol? expectedType = null)
        {
            foreach (var shadow in GetSyntaxShadows(symbol))
            {
                var quantity = LeafQuantity(element ? LegacyElementOf(shadow) : shadow, expectedType);
                if (quantity.IsKnown)
                    return quantity;
            }

            return QuantityValue.Unknown;
        }

        /// <summary>
        ///     Reads the quantity of the alias that a written type names.
        /// </summary>
        /// <param name="type">The type syntax, such as the <c>Metre</c> of <c>Metre h</c>.</param>
        /// <param name="expectedType">
        ///     When not <see langword="null" />, the alias must erase to this type, ignoring <c>Nullable&lt;T&gt;</c>.
        /// </param>
        /// <returns>The quantity, or <see cref="QuantityValue.Unknown" /> when the type is not a catalog alias.</returns>
        /// <remarks>
        ///     <c>Metre?</c> and <c>Vector&lt;Metre&gt;</c> have the quantity of <c>Metre</c>.
        /// </remarks>
        private QuantityValue GetTypeSyntaxQuantity(TypeSyntax? type, ITypeSymbol? expectedType = null)
        {
            return LeafQuantity(ReadType(type, null), expectedType);
        }

        private static TypeSyntax? GetDeclaredType(SyntaxNode syntax)
        {
            return syntax switch
            {
                ParameterSyntax parameter => parameter.Type,
                VariableDeclaratorSyntax variable => (variable.Parent as VariableDeclarationSyntax)?.Type,
                SingleVariableDesignationSyntax { Parent: DeclarationExpressionSyntax declaration } => declaration.Type,
                SingleVariableDesignationSyntax { Parent: DeclarationPatternSyntax pattern } => pattern.Type,
                ForEachStatementSyntax forEach => forEach.Type,
                PropertyDeclarationSyntax property => property.Type,
                EventDeclarationSyntax @event => @event.Type,
                IndexerDeclarationSyntax indexer => indexer.Type,
                MethodDeclarationSyntax method => method.ReturnType,
                LocalFunctionStatementSyntax localFunction => localFunction.ReturnType,
                ParenthesizedLambdaExpressionSyntax lambda => lambda.ReturnType,
                DelegateDeclarationSyntax @delegate => @delegate.ReturnType,
                OperatorDeclarationSyntax @operator => @operator.ReturnType,
                ConversionOperatorDeclarationSyntax conversion => conversion.Type,
                _ => null
            };
        }

        private static TypeSyntax? StripNullableAndRef(TypeSyntax? type)
        {
            while (type is NullableTypeSyntax or RefTypeSyntax)
                type = type is NullableTypeSyntax nullable ? nullable.ElementType : ((RefTypeSyntax)type).Type;

            return type;
        }

        /// <summary>
        ///     Returns the type that a declaration of <paramref name="symbol" /> has, including the return type of a
        ///     method.
        /// </summary>
        private static ITypeSymbol? GetDeclaredSymbolType(ISymbol symbol)
        {
            return symbol is IMethodSymbol method ? method.ReturnType : GetSymbolType(symbol);
        }

        /// <summary>
        ///     Decides whether a type enumerates <c>KeyValuePair</c> entries, as a dictionary does.
        /// </summary>
        /// <remarks>
        ///     A report names the value position of such a type by its type argument, because the entry has a key
        ///     next to it.
        /// </remarks>
        private static bool EnumeratesPairs(INamedTypeSymbol type)
        {
            var definition = type.OriginalDefinition;
            var enumerable = definition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T
                ? definition
                : definition.AllInterfaces.FirstOrDefault(
                    @interface => @interface.OriginalDefinition.SpecialType ==
                                  SpecialType.System_Collections_Generic_IEnumerable_T);

            return enumerable?.TypeArguments[0] is INamedTypeSymbol { Name: "KeyValuePair", TypeArguments.Length: 2 } entry &&
                   entry.ContainingNamespace?.ToDisplayString() == "System.Collections.Generic";
        }

        /// <summary>
        ///     Finds which type argument of a generic type is the element of its <c>IEnumerable&lt;T&gt;</c>.
        /// </summary>
        /// <returns>
        ///     The index of the argument. <c>-1</c> when the type is not enumerable. <c>-2</c> when the enumerable
        ///     element is not one of the type's own arguments, or when the type enumerates two element types.
        /// </returns>
        private static int GetEnumerableElementIndex(INamedTypeSymbol type)
        {
            var definition = type.OriginalDefinition;
            INamedTypeSymbol? enumerable = null;
            var count = 0;
            if (definition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T)
            {
                enumerable = definition;
                count = 1;
            }
            else
            {
                foreach (var @interface in definition.AllInterfaces)
                {
                    if (@interface.OriginalDefinition.SpecialType != SpecialType.System_Collections_Generic_IEnumerable_T)
                        continue;

                    enumerable = @interface;
                    count++;
                }
            }

            if (enumerable is null)
                return -1;

            if (count > 1)
                return -2;

            var element = enumerable.TypeArguments[0];

            // A dictionary entry and a group keep the value in the last argument.
            if (element is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 2 } pair &&
                pair.OriginalDefinition.Name is "KeyValuePair" or "IGrouping" &&
                pair.ContainingNamespace?.ToDisplayString() is "System.Collections.Generic" or "System.Linq")
                element = pair.TypeArguments[1];

            return element is ITypeParameterSymbol parameter &&
                   SymbolEqualityComparer.Default.Equals(parameter.ContainingSymbol, definition)
                ? parameter.Ordinal
                : -2;
        }
    }
}
