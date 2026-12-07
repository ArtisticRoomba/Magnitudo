using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Magnitudo.Analyzers;

public sealed partial class DimensionalAnalysisAnalyzer
{
    internal sealed partial class QuantityAnalysis
    {
        /// <summary>
        ///     Expresses <paramref name="value" /> as the generic type <paramref name="definition" />.
        /// </summary>
        /// <param name="value">A shadow, such as <c>List&lt;Metre&gt;</c>.</param>
        /// <param name="definition">The target generic definition, such as <c>IEnumerable&lt;T&gt;</c>.</param>
        /// <returns>
        ///     A shadow of the base type or interface that matches <paramref name="definition" />, with the
        ///     quantities of <paramref name="value" /> carried over. The result is <see cref="Shadow.Opaque" /> when
        ///     <paramref name="value" /> does not derive from the definition, or when it implements the definition
        ///     more than once.
        /// </returns>
        /// <remarks>
        ///     A base type or interface of a definition is written in terms of the type parameters of that
        ///     definition. The method builds a template from it and replaces each parameter with the matching child of
        ///     <paramref name="value" />. A source type supplies the template from its base list, so
        ///     <c>class B : A&lt;Metre&gt;</c> aligns to <c>A&lt;Metre&gt;</c> and not to <c>A&lt;float&gt;</c>. The template does not recurse into the children, so a type such as
        ///     <c>Node&lt;T&gt; : IEnumerable&lt;Node&lt;T&gt;&gt;</c> ends after one step. The type of the result is the
        ///     erased base type or interface of the type of <paramref name="value" />. An array aligns to the
        ///     single-dimension collection and span types, and the result holds the element as its only child. Its
        ///     type is <see langword="null" /> when the compiler cannot construct the target for the element.
        /// </remarks>
        internal Shadow AsDefinition(Shadow value, INamedTypeSymbol definition)
        {
            definition = definition.OriginalDefinition;
            switch (value.Kind)
            {
                case ShadowKind.Array:
                    return ArrayAsDefinition(value, definition);
                case ShadowKind.Leaf when InlineArrayField(value.Type) is { } inlineField:
                    return InlineArrayAsDefinition(value, inlineField, definition);
                case ShadowKind.Named or ShadowKind.Leaf when value.Type is INamedTypeSymbol named:
                {
                    if (named.IsTupleType && named.TupleUnderlyingType is { } underlying)
                        named = underlying;

                    var valueDefinition = named.OriginalDefinition;
                    if (SymbolEqualityComparer.Default.Equals(valueDefinition, definition))
                        return value;

                    if (value.Children.Length == 1 && IsReadOnlyCounterpart(valueDefinition, definition))
                        return ReadOnlyCounterpart(value, named, definition);

                    var parameters = AllTypeParameters(valueDefinition);
                    if (value.Children.Length != parameters.Count)
                        return Shadow.Opaque;

                    var template = FindBase(valueDefinition, definition, out var ambiguous);
                    if (ambiguous || template is null)
                        return Shadow.Opaque;

                    FindBase(named, definition, out _, out var constructed);

                    // The base list of a source type writes the aliases that the erased base type lost. A metadata
                    // type or a base list without the definition gives the structure of the template.
                    var written = BaseListShadow(valueDefinition, definition);
                    var projected = Substitute(
                        written.Kind == ShadowKind.Named && written.Children.Length == AllTypeParameters(definition).Count
                            ? written
                            : FromSymbol(template),
                        parameter =>
                        {
                            var index = IndexOf(parameters, parameter);
                            return index < 0 ? null : value.Children[index];
                        });

                    return projected.Kind == ShadowKind.Named
                        ? Shadow.Named(constructed ?? projected.Type, projected.Children)
                        : projected;
                }
                default:
                    return Shadow.Opaque;
            }
        }

        /// <summary>
        ///     Rebuilds a template and replaces its type parameters.
        /// </summary>
        /// <param name="template">The shadow to copy.</param>
        /// <param name="map">
        ///     Returns the replacement for a type parameter, or <see langword="null" /> to keep the parameter.
        /// </param>
        /// <remarks>
        ///     Only <see cref="ShadowKind.TypeParameter" /> nodes change, so a known leaf in the template wins. The
        ///     copy keeps the type symbols of the template, which still name the type parameters.
        /// </remarks>
        internal Shadow Substitute(Shadow template, Func<ITypeParameterSymbol, Shadow?> map)
        {
            switch (template.Kind)
            {
                case ShadowKind.TypeParameter:
                    return template.Type is ITypeParameterSymbol parameter && map(parameter) is { } replacement
                        ? replacement
                        : template;
                case ShadowKind.Array or ShadowKind.Named or ShadowKind.Pointer or ShadowKind.FunctionPointer:
                    return template.MapChildren(child => Substitute(child, map));
                default:
                    return template;
            }
        }

        /// <summary>
        ///     Returns the shadow that <paramref name="receiver" /> gives to a type parameter of a named type.
        /// </summary>
        /// <param name="receiver">The shadow of a value, such as <c>K&lt;int, Second&gt;</c>.</param>
        /// <param name="parameter">A type parameter of a type that the receiver derives from, or of its own type.</param>
        /// <returns>
        ///     The child at the position of the parameter, or <see cref="Shadow.Opaque" /> when the receiver does not
        ///     give one.
        /// </returns>
        /// <remarks>
        ///     A receiver of <c>K&lt;A, B&gt; : G&lt;B&gt;</c> answers a parameter of <c>G&lt;T&gt;</c> from its second
        ///     child. A parameter of a type that contains the receiver type, as <c>Outer&lt;T&gt;.Inner&lt;U&gt;</c>,
        ///     reads the first child. A parameter of <c>Nullable&lt;T&gt;</c> reads the receiver itself, because a
        ///     nullable shadow is the shadow of its underlying type.
        /// </remarks>
        internal Shadow TypeArgument(Shadow receiver, ITypeParameterSymbol parameter)
        {
            if (parameter.TypeParameterKind != TypeParameterKind.Type ||
                parameter.ContainingSymbol is not INamedTypeSymbol owner)
                return Shadow.Opaque;

            // A nullable value has the shadow of its underlying value, so the receiver is the type argument.
            if (owner.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
                return receiver;

            if (receiver.Type is INamedTypeSymbol { IsTupleType: false } own &&
                receiver.Kind is ShadowKind.Named or ShadowKind.Leaf)
            {
                var ownParameters = AllTypeParameters(own.OriginalDefinition);
                var ownIndex = IndexOf(ownParameters, parameter);
                if (ownIndex >= 0)
                    return ownIndex < receiver.Children.Length && receiver.Children.Length == ownParameters.Count
                        ? receiver.Children[ownIndex]
                        : Shadow.Opaque;
            }

            var aligned = AsDefinition(receiver, owner);
            var parameters = AllTypeParameters(owner.OriginalDefinition);
            var index = IndexOf(parameters, parameter);
            return aligned.Kind == ShadowKind.Named && index >= 0 && aligned.Children.Length == parameters.Count
                ? aligned.Children[index]
                : Shadow.Opaque;
        }

        /// <summary>
        ///     Returns the shadow of a member reached through <paramref name="receiver" />.
        /// </summary>
        /// <param name="receiver">The shadow of the value that holds the member.</param>
        /// <param name="member">
        ///     A field, property (including an indexer), event, method, or parameter. A method gives its return
        ///     type. A parameter gives its own type.
        /// </param>
        /// <param name="methodTypeArguments">
        ///     The shadows of the type arguments of a generic method, in order, or the default array.
        /// </param>
        /// <remarks>
        ///     The template is the declared shadow of the original definition, or the structure of its type when no
        ///     source declaration writes one. Each type parameter of the containing types comes from the receiver.
        ///     A parameter of the method comes from <paramref name="methodTypeArguments" />. A parameter with no
        ///     answer stays a <see cref="ShadowKind.TypeParameter" /> node. The members of a C# 14 extension block
        ///     take their type parameters from the extension parameter instead, matched against the receiver. The
        ///     members of a synthesized delegate read <see cref="Shadow.Members" /> of the receiver.
        /// </remarks>
        internal Shadow MemberShadow(
            Shadow receiver, ISymbol member, ImmutableArray<Shadow> methodTypeArguments = default)
        {
            var definition = RecordDeconstructProperty(member.OriginalDefinition) ?? member.OriginalDefinition;
            if (receiver.Members is { } members && SynthesizedDelegateKey(definition) is { } key)
                return members.TryGetValue(key, out var found) ? found : Shadow.Opaque;

            var template = GetSyntaxShadow(definition);
            if (template.Kind == ShadowKind.Opaque)
            {
                template = FromSymbol(definition switch
                {
                    IFieldSymbol field => field.Type,
                    IPropertySymbol property => property.Type,
                    IEventSymbol @event => @event.Type,
                    IMethodSymbol returning => returning.ReturnType,
                    IParameterSymbol parameter => parameter.Type,
                    _ => null
                });
            }

            var method = definition as IMethodSymbol ?? (definition as IParameterSymbol)?.ContainingSymbol as IMethodSymbol;
            TypeArgumentBindings? extension = null;
            return Substitute(
                template,
                parameter =>
                {
                    Shadow? result = null;
                    if (parameter.TypeParameterKind == TypeParameterKind.Type)
                    {
                        // The receiver of an extension block member is not an instance of the block type.
                        result = parameter.ContainingSymbol is INamedTypeSymbol owner && IsExtensionBlock(owner)
                            ? (extension ??= BindExtensionBlock(owner, receiver)).Get(parameter.Ordinal)
                            : TypeArgument(receiver, parameter);
                    }
                    else if (parameter.TypeParameterKind == TypeParameterKind.Method &&
                             !methodTypeArguments.IsDefault &&
                             method is not null &&
                             SymbolEqualityComparer.Default.Equals(parameter.ContainingSymbol, method.OriginalDefinition) &&
                             parameter.Ordinal < methodTypeArguments.Length)
                        result = methodTypeArguments[parameter.Ordinal];

                    return result is { Kind: not ShadowKind.Opaque } ? result : null;
                });
        }

        /// <summary>
        ///     Returns the shadow of a member reached through <paramref name="receiver" />, with the quantities from
        ///     its attributes and its bases.
        /// </summary>
        /// <remarks>
        ///     <see cref="MemberShadow" /> reads only the written type of the member. This form adds the quantity
        ///     from <c>[Quantity]</c>, <c>[ElementQuantity]</c>, and inheritance, as the checks of a symbol see it.
        /// </remarks>
        internal Shadow DeclaredMemberShadow(
            Shadow receiver, ISymbol member, ImmutableArray<Shadow> methodTypeArguments = default)
        {
            var shadow = MemberShadow(receiver, member, methodTypeArguments);
            var declaring = RecordDeconstructProperty(member.OriginalDefinition) ?? member;
            return OverlayDeclared(shadow, declaring);
        }

        /// <summary>
        ///     Reads the type arguments that a call or a method group writes for its generic method.
        /// </summary>
        /// <param name="syntax">
        ///     An invocation, a method group, or the name of a method, such as <c>x.Apply&lt;Metre&gt;(1)</c>. The
        ///     <c>from</c> or <c>join</c> clause of a typed range variable stands for its implicit <c>Cast</c> call.
        /// </param>
        /// <param name="method">
        ///     The method, or <see langword="null" />. Its type arguments give the erased types, and the written
        ///     count must match its type parameters.
        /// </param>
        /// <returns>One shadow per written argument, or the default array when the call writes none.</returns>
        internal ImmutableArray<Shadow> WrittenMethodTypeArguments(SyntaxNode? syntax, IMethodSymbol? method = null)
        {
            if (GetWrittenRangeType(syntax, method) is { } rangeType)
                return ImmutableArray.Create(ReadType(rangeType, method!.TypeArguments[0]));

            var generic = GetWrittenGenericName(syntax);
            if (generic is null || !_compilation.ContainsSyntaxTree(generic.SyntaxTree))
                return default;

            var arguments = generic.TypeArgumentList.Arguments;
            if (method is not null && method.TypeArguments.Length != arguments.Count)
                return default;

            var builder = ImmutableArray.CreateBuilder<Shadow>(arguments.Count);
            for (var i = 0; i < arguments.Count; i++)
                builder.Add(ReadType(arguments[i], method?.TypeArguments[i]));

            return builder.MoveToImmutable();
        }

        /// <summary>
        ///     Builds a shadow of an operation from its declarations, for use as a receiver.
        /// </summary>
        /// <remarks>
        ///     This covers references to locals, parameters, fields, properties, indexers, array elements, and events,
        ///     calls, object and array creation (a target-typed <c>new(...)</c> takes its target), assignments,
        ///     <c>default(T)</c>, conditional, coalesce, and switch expressions, <c>??=</c>, conditional access,
        ///     <c>this</c> and <c>base</c>, and the implicit receiver of an initializer. Any other operation gives
        ///     <see cref="Shadow.Opaque" />. A <c>var</c> local follows its initializer.
        /// </remarks>
        internal Shadow ShadowOf(IOperation? operation)
        {
            return ShadowOfCore(operation, out _);
        }

        /// <summary>
        ///     Builds the shadow of an operation and reports whether its root quantity came from <see cref="Infer" />.
        /// </summary>
        /// <param name="operation">The operation, as for <see cref="ShadowOf" />.</param>
        /// <param name="rootInferred">
        ///     <see langword="true" /> when the result already holds the inferred quantities, as a leaf with
        ///     <c>Infer(operation)</c> or as a shadow built from inferred parts. A caller can then skip
        ///     <see cref="Infer" /> and the element overlay.
        /// </param>
        private Shadow ShadowOfCore(IOperation? operation, out bool rootInferred)
        {
            rootInferred = false;
            var original = operation;
            if (FindExplicitCast(operation) is { } explicitCast)
            {
                // An integer holds an address and no pointee, so the cast ends the shape of its operand.
                if (explicitCast.Operand.Type is IPointerTypeSymbol or IFunctionPointerTypeSymbol &&
                    IsAddressInteger(explicitCast.Type))
                    return Shadow.Leaf(explicitCast.Type, QuantityValue.Unknown);

                if (ReadType(((CastExpressionSyntax)explicitCast.Syntax).Type, explicitCast.Type) is
                    { Kind: not (ShadowKind.Leaf or ShadowKind.Opaque or ShadowKind.TypeParameter) } cast)
                    return FillUnknown(cast, ShadowOf(explicitCast.Operand));
            }

            operation = UnwrapShadowOperation(operation);
            switch (operation)
            {
                case ILocalReferenceOperation local:
                    return BindingShadow(local.Local);
                case IDeclarationExpressionOperation { Expression: ILocalReferenceOperation { IsDeclaration: true } declared }:
                    // `out Metre[] xs` declares a local, and the argument has its shadow.
                    return BindingShadow(declared.Local);
                case IParameterReferenceOperation parameter:
                    return ParameterShadow(parameter.Parameter);
                case IFieldReferenceOperation { Field.IsConst: true } constant when IsPrimitiveNumericType(constant.Field.ContainingType):
                    // A literal value spelled as a name, like `float.NaN`. See Infer.
                    return Shadow.Leaf(UnwrapNullable(constant.Type), QuantityValue.LiteralScalar);
                case IFieldReferenceOperation field:
                {
                    // The C# 14 `field` keyword reads the backing field of the property that the accessor belongs to.
                    if (AccessorProperty(field.Field) is { } backed)
                        return MemberReferenceShadow(backed, field.Instance, field.Syntax);

                    // A tuple field reads the element of the tuple value, also past `Item7` and through `Rest`.
                    if (field.Field.ContainingType.IsTupleType && field.Instance is { } tuple &&
                        TupleFieldShadow(ShadowOf(tuple), field.Field) is { Kind: not ShadowKind.Opaque } element)
                        return element;

                    return MemberReferenceShadow(field.Field, field.Instance, field.Syntax);
                }
                case IPropertyReferenceOperation { Property.ContainingType.IsAnonymousType: true } anonymous:
                    return AnonymousMember(ShadowOf(anonymous.Instance), anonymous.Property);
                case IPropertyReferenceOperation { Property.IsIndexer: false } property:
                    return MemberReferenceShadow(property.Property, property.Instance, property.Syntax);
                case IEventReferenceOperation @event:
                    return MemberReferenceShadow(@event.Event, @event.Instance, @event.Syntax);
                case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } self:
                    return SelfShadow(self, out rootInferred);
                case IConditionalAccessInstanceOperation:
                    return FindConditionalAccess(operation) is { } access ? ShadowOf(access.Operation) : Shadow.Opaque;
                case IConditionalAccessOperation { Type: { } accessType } nullConditional
                    when !IsLeafType(accessType):
                    // The placeholder in `WhenNotNull` reads the receiver. A leaf result goes through Infer below.
                    return ShadowOfCore(nullConditional.WhenNotNull, out rootInferred);
                case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ImplicitReceiver }:
                {
                    var child = operation;
                    for (var parent = operation.Parent; parent is not null; child = parent, parent = parent.Parent)
                    {
                        switch (parent)
                        {
                            case IMemberInitializerOperation nested when ReferenceEquals(nested.Initializer, child):
                                // `Arr = { [0] = x }` initializes the member, not the object that holds it.
                                return ShadowOf(nested.InitializedMember);
                            case IObjectCreationOperation creation:
                                return ShadowOf(creation);
                            case IWithOperation with:
                                return ShadowOf(with.Operand);
                            case IAnonymousObjectCreationOperation:
                                return Shadow.Opaque;
                        }
                    }

                    return Shadow.Opaque;
                }
                case IInvocationOperation invocation:
                {
                    var method = invocation.TargetMethod;

                    // An aggregate returns a plain number. A sequence of a type-parameter type hides its elements, so
                    // the result is a position that the analyzer cannot see, like `l.First()` on such a sequence.
                    if (IsLinqAggregate(method))
                    {
                        LinqAggregateElement(invocation, out var hidden);
                        if (hidden)
                            return Shadow.TypeParameter(invocation.Type);
                    }

                    var receiver = CallReceiver(invocation);

                    var typeArguments = WrittenMethodTypeArguments(invocation.Syntax, method);
                    if (typeArguments.IsDefault)
                        typeArguments = InferMethodTypeArguments(invocation);

                    return MemberShadow(receiver, method, typeArguments);
                }
                case ITranslatedQueryOperation query:
                    return ShadowOf(query.Operation);
                case IAnonymousObjectCreationOperation anonymousCreation:
                    return AnonymousObjectShadow(anonymousCreation);
                case IWithOperation with:
                    return InferredShadow(with.Operand);
                case IAwaitOperation awaited:
                    return AwaitedShadow(InferredShadow(awaited.Operation));
                case IArrayElementReferenceOperation { Indices.Length: 1 } slice when IsRangeOperand(slice.Indices[0]):
                    return InferredShadow(slice.ArrayReference);
                case IArrayElementReferenceOperation element:
                    rootInferred = true;
                    return ElementOf(InferredShadow(element.ArrayReference));
                case IPropertyReferenceOperation { Property.IsIndexer: true } indexer
                    when !LaneVectors.IsLaneVector(indexer.Instance?.Type):
                    rootInferred = true;
                    return IndexerShadow(indexer.Property, indexer.Instance, indexer.Type);
                case { } indexer when (int)indexer.Kind == ImplicitIndexerReferenceKind &&
                                      GetLastChild(indexer) is { } index && IsRangeOperand(index):
                    return GetFirstChild(indexer) is { } sliced ? InferredShadow(sliced) : Shadow.Opaque;
                case { } implicitIndexer when (int)implicitIndexer.Kind == ImplicitIndexerReferenceKind:
                    rootInferred = true;
                    return ImplicitIndexerShadow(implicitIndexer);
                case IAssignmentOperation { Target: not IDiscardOperation } assignment
                    when assignment is ISimpleAssignmentOperation or ICompoundAssignmentOperation:
                    // The value of an assignment is the value of its target, with the declared type.
                    rootInferred = true;
                    return InferredShadow(assignment.Target);
                case IDefaultValueOperation { Syntax: DefaultExpressionSyntax { Type: { } defaultType } } defaultValue:
                {
                    // `default(Second)` claims a quantity. Bare `default` and `default(float)` stay literals.
                    rootInferred = true;
                    var written = ReadType(defaultType, defaultValue.Type);
                    return written.Kind == ShadowKind.Leaf && !written.Quantity.IsKnown
                        ? written.WithQuantity(QuantityValue.LiteralScalar)
                        : written;
                }
                case IConditionalOperation { WhenFalse: { } whenFalse, Type: not null } conditional:
                    rootInferred = true;
                    return BranchShadow(conditional, new[] { conditional.WhenTrue, whenFalse }, conditional.Type);
                case ICoalesceOperation coalesce:
                    rootInferred = true;
                    return BranchShadow(coalesce, new[] { coalesce.Value, coalesce.WhenNull }, coalesce.Type);
                case ICoalesceAssignmentOperation { Type: { } coalesceType } assignment when !IsLeafType(coalesceType):
                    rootInferred = true;
                    return BranchShadow(assignment, new[] { assignment.Target, assignment.Value }, coalesceType);
                case ISwitchExpressionOperation { Type: { } switchType } switchExpression when HasArmShape(switchType):
                    rootInferred = true;
                    return BranchShadow(
                        switchExpression, switchExpression.Arms.Select(arm => arm.Value).ToList(), switchType);
                case { } inline when (int)inline.Kind == InlineArrayAccessKind:
                {
                    if (GetInlineArrayField(inline) is not { } inlineField)
                        return Shadow.Opaque;

                    // A slice is a span over the elements, not one element.
                    return GetLastChild(inline) is { } inlineIndex && IsRangeOperand(inlineIndex)
                        ? inline.Type is INamedTypeSymbol sliceType && GetFirstChild(inline) is { } inlineSource
                            ? InlineArraySpan(InferredShadow(inlineSource), inlineField, sliceType)
                            : Shadow.Opaque
                        : MemberReferenceShadow(inlineField, GetFirstChild(inline), inline.Syntax);
                }
                case IUnaryOperation { OperatorMethod: { } unaryMethod } userUnary when IsQuantityOperator(unaryMethod):
                    return OperatorResultShadow(unaryMethod, new[] { userUnary.Operand });
                case IBinaryOperation { OperatorMethod: { } binaryMethod } userBinary when IsQuantityOperator(binaryMethod):
                    return OperatorResultShadow(binaryMethod, new[] { userBinary.LeftOperand, userBinary.RightOperand });
                case IDelegateCreationOperation delegateCreation:
                    return NaturalDelegateShadow(delegateCreation);
                case IAnonymousFunctionOperation { Parent: IDelegateCreationOperation lambdaCreation }:
                    return NaturalDelegateShadow(lambdaCreation);
                case IMethodReferenceOperation { Parent: IDelegateCreationOperation groupCreation }:
                    return NaturalDelegateShadow(groupCreation);
                case IObjectCreationOperation creation:
                    return creation.Syntax switch
                    {
                        ObjectCreationExpressionSyntax { Type: { } written } => ReadType(written, creation.Type),
                        ImplicitObjectCreationExpressionSyntax => TargetedCreationShadow(creation),
                        _ => FromSymbol(creation.Type)
                    };
                case IArrayCreationOperation array:
                    return ArrayCreationShadow(array);
                case { } literal when (int)literal.Kind == CollectionExpressionKind:
                {
                    var target = TargetShadow(literal);
                    return DeclaredOrStructure(target, literal.Type);
                }
                case { } stackAlloc when stackAlloc.Kind == OperationKind.None && IsStackAllocSyntax(stackAlloc.Syntax):
                    return StackAllocShadow(stackAlloc);
                case IBinaryOperation { Type: IPointerTypeSymbol, OperatorMethod: null } pointerSum:
                    // Pointer arithmetic keeps the pointee: `p + 1` points at the same type as `p`.
                    return InferredShadow(pointerSum.LeftOperand.Type is IPointerTypeSymbol
                        ? pointerSum.LeftOperand
                        : pointerSum.RightOperand);
                case IIncrementOrDecrementOperation { Type: IPointerTypeSymbol } step:
                    return InferredShadow(step.Target);
                case IIncrementOrDecrementOperation { OperatorMethod: { IsStatic: true } stepMethod } userStep
                    when IsQuantityOperator(stepMethod):
                    return OperatorResultShadow(stepMethod, new[] { userStep.Target });
                case IIncrementOrDecrementOperation { OperatorMethod: { } stepMethod } userStep
                    when IsQuantityOperator(stepMethod):
                    // A C# 14 instance operator changes its target in place, so the value keeps the target shadow.
                    return InferredShadow(userStep.Target);
                case { } pointerAccess when IsPointerAccess(pointerAccess):
                    rootInferred = true;
                    return PointeeShadow(pointerAccess);
                case { } pointerCall when (int)pointerCall.Kind == FunctionPointerInvocationKind:
                    rootInferred = true;
                    return FunctionPointerResult(pointerCall);
                case IAddressOfOperation { Reference: not IMethodReferenceOperation } address:
                    // `&length` points at a `Metre`, also when the pointer goes into a `var`.
                    rootInferred = true;
                    return Shadow.Pointer(address.Type, InferredShadow(address.Reference));
                case { Kind: OperationKind.None, Type: IPointerTypeSymbol pinned } pin when IsFixedInitializer(pin):
                    rootInferred = true;
                    return PinnedShadow(pin, pinned);
                case ITupleOperation tuple:
                {
                    // A target-typed literal such as `(1, null)` has no natural type. The conversion gives it.
                    var tupleType = tuple.Type as INamedTypeSymbol ??
                                    (original?.Type is INamedTypeSymbol { IsTupleType: true } converted ? converted : null);

                    return tupleType is null
                        ? Shadow.Opaque
                        : NestTuple(tuple.Elements.Length, i => ElementShadow(tuple.Elements[i]), tupleType);
                }
                default:
                {
                    // An expression with no structure of its own is a leaf. Infer calls ShadowOf on the operation it
                    // infers only for kinds that an earlier case of this switch handles, so this call ends the
                    // recursion. A guard on such a case must match the guard in Infer.
                    if (original is null || !IsLeafType(original.Type))
                        return Shadow.Opaque;

                    rootInferred = true;
                    return Shadow.Leaf(UnwrapNullable(original.Type), Infer(original));
                }
            }
        }

        // `this` has the type parameters of its type, which a base list can answer. `base` is `this` seen as the
        // base type, so it aligns the shadow of `this` to that type.
        private Shadow SelfShadow(IInstanceReferenceOperation self, out bool rootInferred)
        {
            rootInferred = IsLeafType(self.Type);
            if (rootInferred)
                return Shadow.Leaf(UnwrapNullable(self.Type), Infer(self));

            var shadow = FromSymbol(self.Type);
            if (self.Syntax is BaseExpressionSyntax && self.Type is INamedTypeSymbol baseType &&
                GetSemanticModel(self.Syntax).GetEnclosingSymbol(self.Syntax.SpanStart)?.ContainingType is { } derived)
            {
                var aligned = AsDefinition(FromSymbol(derived), baseType);
                if (aligned.Kind != ShadowKind.Opaque)
                    shadow = aligned;
            }

            return shadow;
        }

        // `Box<Metre> b = new(s)` writes no type. The slot that receives the value gives it, and the slot always
        // names the created type.
        private Shadow TargetedCreationShadow(IObjectCreationOperation creation)
        {
            var target = TargetShadow(creation);
            return target.Kind == ShadowKind.Named && target.Type is { } targetType && creation.Type is { } created &&
                   SameDefinition(targetType, created)
                ? target
                : FromSymbol(creation.Type);
        }

        // The element of an indexer reference, as the property returns it through its receiver. A quantity that the
        // indexer declares wins. An element quantity on the indexed symbol, or on a lane cast, fills a root that the
        // property leaves unknown. It applies only when the indexer returns a type parameter, so a `float` indexer of
        // `Grid<Metre>` stays plain.
        private Shadow IndexerShadow(IPropertySymbol property, IOperation? instance, ITypeSymbol? type)
        {
            var receiver = instance is not null && ReadsReceiver(property) ? InferredShadow(instance) : Shadow.Opaque;
            var shadow = DeclaredMemberShadow(receiver, property);
            if (shadow.Kind is ShadowKind.Leaf or ShadowKind.Opaque or ShadowKind.TypeParameter &&
                !IsKnownLeaf(shadow) &&
                MentionsTypeParameter(property.OriginalDefinition.Type) &&
                GetElementQuantity(instance, type) is { IsKnown: true } element)
                return WithLeafQuantity(shadow, element);

            return shadow;
        }

        private static bool MentionsTypeParameter(ITypeSymbol? type)
        {
            return type switch
            {
                ITypeParameterSymbol => true,
                IArrayTypeSymbol array => MentionsTypeParameter(array.ElementType),
                IPointerTypeSymbol pointer => MentionsTypeParameter(pointer.PointedAtType),
                INamedTypeSymbol named => named.TypeArguments.Any(MentionsTypeParameter),
                _ => false
            };
        }

        // Roslyn 4.0 has no interface for `*p` or `p[i]`. The operation has kind None, and its first child is the
        // pointer.
        private static bool IsPointerAccess(IOperation operation)
        {
            return operation.Kind == OperationKind.None &&
                   operation.Syntax is PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.PointerIndirectionExpression }
                       or ElementAccessExpressionSyntax &&
                   GetFirstChild(operation)?.Type is IPointerTypeSymbol;
        }

        // The initializer of a `fixed` declaration wraps the pinned value, which is an array, a span, `&x`, or a string.
        // Roslyn 4.0 gives it no interface, only the pointer type and one child.
        private static bool IsFixedInitializer(IOperation operation)
        {
            return operation.Parent is IVariableInitializerOperation &&
                   operation.Syntax.Parent?.Parent?.Parent?.Parent is FixedStatementSyntax;
        }

        // `fixed (Metre* p = lengths)` points at the elements of `lengths`, and `fixed (Metre* p = &x)` at `x`. Another
        // pinned value, such as a string or a type with `GetPinnableReference`, gives no shadow.
        private Shadow PinnedShadow(IOperation pin, ITypeSymbol pointerType)
        {
            if (GetFirstChild(pin) is not { } pinned)
                return Shadow.Opaque;

            var value = InferredShadow(pinned);
            if (value.Kind == ShadowKind.Pointer)
                return value;

            var element = value.Kind == ShadowKind.Array ||
                          value.Type is INamedTypeSymbol named && LaneVectors.IsSpanOrMemory(named)
                ? ElementOf(value)
                : Shadow.Opaque;

            return element.Kind == ShadowKind.Opaque ? Shadow.Opaque : Shadow.Pointer(pointerType, element);
        }

        // The call result is the return of the function pointer type, which is its last child.
        private Shadow FunctionPointerResult(IOperation call)
        {
            return FunctionPointerOf(call) is { } pointer ? pointer.Children[pointer.Children.Length - 1] : Shadow.Opaque;
        }

        // The shadow of the pointer that a call goes through, or null when the analyzer cannot read it.
        private Shadow? FunctionPointerOf(IOperation call)
        {
            return GetFirstChild(call) is { } target &&
                   ValueShadow(target) is { Kind: ShadowKind.FunctionPointer, Children.IsDefaultOrEmpty: false } pointer
                ? pointer
                : null;
        }

        // The shadow of the pointed-at type, as `Metre* p` writes it. A pointer that has no pointer shadow, such as a
        // stored `void*`, gives a plain leaf, because the unit of the target is unknown.
        private Shadow PointeeShadow(IOperation access)
        {
            if (GetFirstChild(access) is { } pointer && InferredShadow(pointer) is { Kind: ShadowKind.Pointer } shadow)
                return shadow.Children[0];

            return Shadow.Leaf(UnwrapNullable(access.Type), QuantityValue.Unknown);
        }

        // `values[^1]` on a type with a `Length` or `Count` and an `int` indexer. The compiler indexes with an
        // `int`, so the shadow is the one of that indexer.
        private Shadow ImplicitIndexerShadow(IOperation access)
        {
            if (GetFirstChild(access) is not { } instance)
                return Shadow.Opaque;

            var symbol = ReadOptionalProperty(s_indexerSymbolProperty, access) as ISymbol ??
                         GetSemanticModel(access.Syntax).GetSymbolInfo(access.Syntax).Symbol;

            return symbol is IPropertySymbol property ? IndexerShadow(property, instance, access.Type) : Shadow.Opaque;
        }

        // Roslyn 4.0 has no interface for an implicit indexer reference, so the indexer is read by name. When the host
        // lacks the property, the semantic model gives the symbol.
        private static readonly PropertyInfo? s_indexerSymbolProperty = typeof(IOperation).Assembly
            .GetType("Microsoft.CodeAnalysis.Operations.IImplicitIndexerReferenceOperation")
            ?.GetProperty("IndexerSymbol");

        // A branch that throws, that is a bare `null` or `default`, or that takes its type from the other branches,
        // as `new()` and `[]` do, says nothing about the value.
        private static bool IsEmptyBranch(IOperation? operation)
        {
            if (IsThrow(operation))
                return true;

            operation = SkipImplicit(operation);
            return operation is ILiteralOperation { ConstantValue: { HasValue: true, Value: null } } ||
                   operation is IDefaultValueOperation { Syntax: LiteralExpressionSyntax } ||
                   operation is IObjectCreationOperation { Syntax: ImplicitObjectCreationExpressionSyntax } ||
                   operation is not null && (int)operation.Kind == CollectionExpressionKind;
        }

        // A switch expression of an anonymous type has a leaf type that still carries members to merge.
        private static bool HasArmShape(ITypeSymbol type)
        {
            return !IsLeafType(type) || type.IsAnonymousType;
        }

        /// <summary>
        ///     Returns the shadow of a conditional, coalesce, or switch expression, or of a <c>??=</c> assignment.
        /// </summary>
        /// <param name="owner">The expression whose value is one of the branches.</param>
        /// <param name="branches">
        ///     The <c>true</c> and <c>false</c> branches, the value that <c>??</c> tests and its fallback, the target
        ///     and value of <c>??=</c>, or the arms of a switch expression.
        /// </param>
        /// <param name="type">The type of the whole expression.</param>
        /// <remarks>
        ///     A branch that throws, is a bare <c>null</c> or <c>default</c>, or is a <c>new()</c> or collection
        ///     expression that takes its type from the others, drops out. The rest merge in order.
        ///     Two scalar branches merge with <see cref="Merge" />, so a mismatch gives an unknown quantity. Structured
        ///     branches merge position by position under the same rule. The branches of other shapes give the one
        ///     whose type is the type of the expression. A lambda or method group checks its own returns and
        ///     parameters against the slot that receives it. The result is <see cref="Shadow.Opaque" /> when
        ///     <paramref name="owner" /> has such a slot. Without one, as in
        ///     <c>var pick = flag ? f : (Metre x = 1f) =&gt; x;</c>, the natural delegate shadows merge. When the
        ///     expression has a delegate type, the branches that are not a lambda or method group decide it.
        /// </remarks>
        internal Shadow BranchShadow(IOperation owner, IReadOnlyList<IOperation> branches, ITypeSymbol? type)
        {
            if (branches.Any(IsDelegateLiteral))
            {
                if (TargetShadow(owner).Kind != ShadowKind.Opaque)
                    return Shadow.Opaque;

                // The typed branch gives the conditional its delegate type, and the lambda converts to it.
                var typed = branches.Where(branch => !IsDelegateLiteral(branch)).ToList();
                if (typed.Count > 0 && type is { TypeKind: TypeKind.Delegate })
                    branches = typed;
            }

            var live = branches.Where(branch => !IsEmptyBranch(branch)).ToList();
            if (live.Count == 0)
                live = branches.ToList();

            var merged = InferredShadow(live[0]);
            for (var i = 1; i < live.Count; i++)
                merged = MergeBranches(merged, InferredShadow(live[i]), type);

            return merged;
        }

        private Shadow MergeBranches(Shadow first, Shadow second, ITypeSymbol? type)
        {
            if (first.Kind == ShadowKind.Opaque)
                return second;

            if (second.Kind == ShadowKind.Opaque)
                return first;

            // Two creations of one anonymous type merge member by member.
            if (first.Members is { } firstMembers && second.Members is { } secondMembers)
            {
                var merged = firstMembers;
                foreach (var pair in firstMembers)
                {
                    if (secondMembers.TryGetValue(pair.Key, out var other))
                        merged = merged.SetItem(pair.Key, MergeBranches(pair.Value, other, pair.Value.Type));
                }

                return first.WithMembers(merged);
            }

            if (first.Kind == ShadowKind.Leaf && second.Kind == ShadowKind.Leaf)
                return Shadow.Leaf(UnwrapNullable(type) ?? first.Type, Merge(first.Quantity, second.Quantity));

            if (first.Kind == second.Kind && first.Kind is ShadowKind.Array or ShadowKind.Named &&
                first.Children.Length == second.Children.Length &&
                (first.Kind == ShadowKind.Array ||
                 first.Type is not null && second.Type is not null && SameDefinition(first.Type, second.Type)))
            {
                var builder = ImmutableArray.CreateBuilder<Shadow>(first.Children.Length);
                for (var i = 0; i < first.Children.Length; i++)
                    builder.Add(MergeBranches(first.Children[i], second.Children[i], first.Children[i].Type));

                return first.WithChildren(builder.MoveToImmutable());
            }

            if (type is not null)
            {
                if (first.Type is { } firstType && SameDefinition(firstType, type))
                    return first;

                if (second.Type is { } secondType && SameDefinition(secondType, type))
                    return second;
            }

            return Shadow.Opaque;
        }

        // The explicit cast that a value is, ignoring parentheses and implicit conversions. A user-defined cast
        // computes a new value, so it is not a claim about the shape of its operand.
        private static IConversionOperation? FindExplicitCast(IOperation? operation)
        {
            while (true)
            {
                switch (operation)
                {
                    case IParenthesizedOperation parenthesized:
                        operation = parenthesized.Operand;
                        continue;
                    case IConversionOperation { IsImplicit: true } implicitConversion:
                        operation = implicitConversion.Operand;
                        continue;
                    case IConversionOperation { Syntax: CastExpressionSyntax, Conversion.IsUserDefined: false } conversion:
                        return conversion;
                    default:
                        return null;
                }
            }
        }

        private static bool IsAddressInteger(ITypeSymbol? type)
        {
            return type?.SpecialType is >= SpecialType.System_SByte and <= SpecialType.System_UInt64
                or SpecialType.System_IntPtr or SpecialType.System_UIntPtr;
        }

        // Keeps the shape of the cast type and takes the quantity of the operand where the cast writes none.
        private static Shadow FillUnknown(Shadow cast, Shadow operand)
        {
            switch (cast.Kind)
            {
                case ShadowKind.Leaf:
                    return !cast.Quantity.IsKnown && operand.Kind == ShadowKind.Leaf && operand.Quantity.IsKnown
                        ? cast.WithQuantity(operand.Quantity)
                        : cast;
                case ShadowKind.Array or ShadowKind.Named or ShadowKind.Pointer
                    when operand.Kind == cast.Kind && operand.Children.Length == cast.Children.Length:
                {
                    var builder = ImmutableArray.CreateBuilder<Shadow>(cast.Children.Length);
                    for (var i = 0; i < cast.Children.Length; i++)
                        builder.Add(FillUnknown(cast.Children[i], operand.Children[i]));

                    return cast.WithChildren(builder.MoveToImmutable());
                }
                default:
                    return cast;
            }
        }

        private static bool IsStackAllocSyntax(SyntaxNode syntax)
        {
            return syntax is StackAllocArrayCreationExpressionSyntax or ImplicitStackAllocArrayCreationExpressionSyntax;
        }

        // `new Metre[] { ... }` writes its type. `new[] { a, b }` has the element of its first element with a known
        // root. An initializer such as `Metre[] a = { ... }` takes the shadow of its target.
        private Shadow ArrayCreationShadow(IArrayCreationOperation array)
        {
            switch (array.Syntax)
            {
                case ArrayCreationExpressionSyntax { Type: { } arrayType }:
                    return ReadType(arrayType, array.Type);
                case ImplicitArrayCreationExpressionSyntax when array.Initializer is { } initializer &&
                                                                 array.Type is IArrayTypeSymbol arrayTypeSymbol:
                {
                    var elements = new List<IOperation>();
                    CollectArrayElements(initializer, elements);
                    var element = MergeElements(elements, arrayTypeSymbol.ElementType, null);
                    return Shadow.Array(arrayTypeSymbol, element ?? FromSymbol(arrayTypeSymbol.ElementType));
                }
                case InitializerExpressionSyntax when array.Initializer is not null:
                {
                    var target = TargetShadow(array);
                    return DeclaredOrStructure(target, array.Type);
                }
                default:
                    return FromSymbol(array.Type);
            }
        }

        /// <summary>
        ///     Merges the shadows of the elements of an implicit array into the shadow of one element.
        /// </summary>
        /// <param name="elements">The element expressions.</param>
        /// <param name="type">The element type of the array, or <see langword="null" />.</param>
        /// <param name="mismatch">
        ///     Receives the merged shadow of the earlier elements, the shadow of the next element, that element, and
        ///     the number of collection expressions between that element and the array, when both shadows carry
        ///     information. The default is <see langword="null" />.
        /// </param>
        /// <param name="read">
        ///     Reads the shadow of an element, or <see langword="null" /> for <see cref="ElementShadow" />. A caller
        ///     that merges the results of tasks passes the awaited shadow.
        /// </param>
        /// <param name="nested">
        ///     <see langword="true" /> when the elements are those of a collection expression that has a sibling. A
        ///     collection expression among them then joins the merge even when no other element carries information.
        /// </param>
        /// <param name="depth">The number of collection expressions that hold the elements.</param>
        /// <returns>
        ///     The merged shadow, or <see langword="null" /> when no element carries information.
        /// </returns>
        /// <remarks>
        ///     An element with no information and an element with no known quantity do not take part, because they
        ///     adopt the quantity of the others. Two elements merge with <see cref="MergeBranches" />, so
        ///     <c>new[] { length, 5f }</c> is a length and <c>new[] { length, time }</c> has no quantity.
        ///     A nested collection expression takes its type from the other elements. It joins the merge after them,
        ///     with the shadow of its own elements, so <c>new[] { new[] { length }, [time] }</c> mixes two quantities.
        ///     It is skipped when no other element carries information.
        ///     The elements of such a literal merge with <paramref name="nested" /> set. The literal already has a
        ///     sibling, so a collection expression in it needs none, as in the inner <c>[time]</c> of
        ///     <c>new[] { new[] { new[] { length } }, [[time]] }</c>.
        /// </remarks>
        private Shadow? MergeElements(
            IEnumerable<IOperation> elements, ITypeSymbol? type, Action<Shadow, Shadow, IOperation, int>? mismatch,
            Func<IOperation, Shadow>? read = null, bool nested = false, int depth = 0)
        {
            read ??= ElementShadow;
            Shadow? merged = null;
            List<IOperation>? literals = null;
            foreach (var value in elements)
            {
                if (IsTargetTypedLiteral(value) && !IsImplicitArray(value))
                {
                    (literals ??= new List<IOperation>()).Add(value);
                    continue;
                }

                Add(value, read(value));
            }

            // A collection expression takes its type from the siblings that have one, so it meets the merged shadow
            // of those siblings. Without a sibling, the target of the array decides and the literal checks itself.
            if (literals is not null && (merged is not null || nested))
            {
                foreach (var literal in literals)
                {
                    if (NaturalLiteralShadow(literal, mismatch, depth) is { } natural)
                        Add(literal, natural);
                }
            }

            return merged;

            void Add(IOperation value, Shadow candidate)
            {
                if (candidate.IsEmpty)
                    return;

                candidate = StripOrigins(candidate);
                if (merged is null)
                {
                    merged = candidate;
                    return;
                }

                mismatch?.Invoke(merged, candidate, value, depth);
                var combined = MergeBranches(merged, candidate, type);
                if (combined.Kind != ShadowKind.Opaque)
                    merged = combined;
            }
        }

        // The shadow that a collection expression has from its own elements, or null when no element carries
        // information. A spread contributes the element of its source. The type is an array or a collection with one
        // type argument that is its element, such as `List<Metre>`.
        private Shadow? NaturalLiteralShadow(
            IOperation value, Action<Shadow, Shadow, IOperation, int>? mismatch, int depth)
        {
            var literal = SkipImplicit(value);
            if (literal is null || (int)literal.Kind != CollectionExpressionKind || literal.Type is not { } type)
                return null;

            var shape = FromSymbol(type);
            ITypeSymbol? elementType = null;
            switch (shape.Kind)
            {
                case ShadowKind.Array when type is IArrayTypeSymbol array:
                    elementType = array.ElementType;
                    break;
                case ShadowKind.Named when shape.Children.Length == 1 &&
                                           SymbolEqualityComparer.Default.Equals(
                                               ElementOf(shape).Type, shape.Children[0].Type):
                    elementType = shape.Children[0].Type;
                    break;
            }

            if (elementType is null)
                return null;

            var element = MergeElements(
                literal.Children,
                elementType,
                mismatch,
                child => (int)child.Kind == SpreadKind && child.Children.FirstOrDefault() is { } source
                    ? ElementOf(ElementShadow(source))
                    : ElementShadow(child),
                true,
                depth + 1);

            return element is null ? null : shape.WithChildren(ImmutableArray.Create(element));
        }

        // `stackalloc Metre[n]` writes its element. An implicit `stackalloc[] { ... }` takes its target.
        private Shadow StackAllocShadow(IOperation stackAlloc)
        {
            if (stackAlloc.Syntax is StackAllocArrayCreationExpressionSyntax { Type: ArrayTypeSyntax written } &&
                GetStackAllocElementType(stackAlloc.Type) is { } elementType)
            {
                var element = ReadType(written.ElementType, elementType);
                return stackAlloc.Type switch
                {
                    INamedTypeSymbol named => Shadow.Named(named, ImmutableArray.Create(element)),
                    IPointerTypeSymbol pointer => Shadow.Pointer(pointer, element),
                    _ => FromSymbol(stackAlloc.Type)
                };
            }

            var target = TargetShadow(stackAlloc);
            return DeclaredOrStructure(target, stackAlloc.Type);
        }

        // A tuple of eight or more elements nests the rest as the eighth type argument of ValueTuple. The nested part
        // starts at element `start` and takes its symbol from the eighth type argument of the outer symbol.
        private static Shadow NestTuple(
            int count, Func<int, Shadow> element, INamedTypeSymbol? symbol, int start = 0)
        {
            var children = ImmutableArray.CreateBuilder<Shadow>();
            var own = Math.Min(7, count - start);
            for (var i = 0; i < own; i++)
                children.Add(element(start + i));

            if (count - start > 7)
            {
                var rest = symbol is { TypeArguments.Length: 8 } ? symbol.TypeArguments[7] as INamedTypeSymbol : null;
                children.Add(NestTuple(count, element, rest, start + 7));
            }

            return Shadow.Named(symbol, children.ToImmutable());
        }

        // An implicit array has a type of its own, from its elements. As an element of another implicit array it
        // takes part in the merge, so `new[] { new[] { length }, new[] { time } }` mixes two quantities.
        private static bool IsImplicitArray(IOperation value)
        {
            return SkipImplicit(value) is IArrayCreationOperation { Syntax: ImplicitArrayCreationExpressionSyntax };
        }

        // A tuple element reports at its own syntax, and Infer knows more than the declaration of a variable.
        private Shadow ElementShadow(IOperation element)
        {
            var shadow = ShadowOfCore(element, out var rootInferred);
            if (shadow.Kind == ShadowKind.Leaf && !rootInferred && Infer(element) is { IsKnown: true } inferred)
                shadow = shadow.WithQuantity(inferred);

            return shadow.WithOrigin(element);
        }

        /// <summary>
        ///     Returns the shadow of one element of a collection shadow.
        /// </summary>
        /// <param name="shadow">
        ///     The shadow of an array, span, memory, enumerable, <c>[InlineArray]</c> struct, or lane vector.
        /// </param>
        /// <remarks>
        ///     This is the structural element, so a dictionary gives its <c>KeyValuePair</c>. Use
        ///     <see cref="LegacyElementOf" /> for the element quantity that the collection rules compare.
        /// </remarks>
        internal Shadow ElementOf(Shadow shadow)
        {
            switch (shadow.Kind)
            {
                case ShadowKind.Array:
                    return shadow.Children[0];
                case ShadowKind.Leaf:
                    if (LaneVectors.TryGetLaneType(shadow.Type, out var lane))
                        return Shadow.Leaf(lane, shadow.Quantity);

                    if (InlineArrayField(shadow.Type) is { } inlineField)
                        return DeclaredMemberShadow(shadow, inlineField);

                    // A type with no type arguments can still enumerate, as in `class Lengths : List<Metre>`.
                    return shadow.Type is INamedTypeSymbol { SpecialType: SpecialType.None }
                        ? EnumerableElement(shadow)
                        : Shadow.Opaque;
                case ShadowKind.Named when shadow.Type is INamedTypeSymbol named:
                    return LaneVectors.IsSpanOrMemory(named)
                        ? shadow.Children.Length == 1 ? shadow.Children[0] : Shadow.Opaque
                        : EnumerableElement(shadow);
                default:
                    return Shadow.Opaque;
            }
        }

        // The type argument of the `IEnumerable<T>` that a shadow implements. A type that only has the pattern of a
        // `foreach`, a `GetEnumerator` method whose result has a `Current`, gives the shadow of that `Current`.
        private Shadow EnumerableElement(Shadow shadow)
        {
            var aligned = AsDefinition(
                shadow, _compilation.GetSpecialType(SpecialType.System_Collections_Generic_IEnumerable_T));

            if (aligned.Kind == ShadowKind.Named && aligned.Children.Length == 1)
                return aligned.Children[0];

            return shadow.Type is { } type && FindInstanceMember<IMethodSymbol>(
                       type, "GetEnumerator", static method => method.Parameters.Length == 0) is { } getEnumerator
                ? CurrentOf(MemberShadow(shadow, getEnumerator))
                : Shadow.Opaque;
        }

        /// <summary>
        ///     Returns the shadow of the <c>Current</c> property of an enumerator.
        /// </summary>
        /// <param name="enumerator">The shadow of the enumerator, such as the result of <c>GetEnumerator()</c>.</param>
        /// <returns>
        ///     The shadow of the property, seen through the type arguments of <paramref name="enumerator" />. The result
        ///     is <see cref="Shadow.Opaque" /> when the type has no <c>Current</c>.
        /// </returns>
        private Shadow CurrentOf(Shadow enumerator)
        {
            if (enumerator.Type is not { } type)
                return Shadow.Opaque;

            var current = FindInstanceMember<IPropertySymbol>(
                type, "Current", static property => property.Parameters.Length == 0);

            // An interface such as IEnumerator<T> lists Current on itself, and a type parameter lists it on its bounds.
            if (current is null)
            {
                foreach (var contract in type.AllInterfaces)
                {
                    current = FindInstanceMember<IPropertySymbol>(contract, "Current", static property => true);
                    if (current is not null)
                        break;
                }
            }

            return current is null ? Shadow.Opaque : MemberShadow(enumerator, current);
        }

        // The first public instance member with the name on the type or one of its bases. Only a named type lists
        // members here. A type parameter reaches its members through its interfaces instead.
        private static TMember? FindInstanceMember<TMember>(
            ITypeSymbol type, string name, Func<TMember, bool> accepts) where TMember : class, ISymbol
        {
            for (var current = type as INamedTypeSymbol; current is not null; current = current.BaseType)
            {
                foreach (var member in current.GetMembers(name))
                {
                    if (member is TMember { IsStatic: false, DeclaredAccessibility: Accessibility.Public } found &&
                        accepts(found))
                        return found;
                }
            }

            return null;
        }

        /// <summary>
        ///     Returns the shadow of the return value or of one parameter of a delegate's <c>Invoke</c> method.
        /// </summary>
        /// <param name="delegateShadow">The shadow of the delegate value, such as <c>Func&lt;Metre, Second&gt;</c>.</param>
        /// <param name="delegateType">The delegate type, or any constructed form of it.</param>
        /// <param name="returnPart"><see langword="true" /> for the return value.</param>
        /// <param name="parameterOrdinal">The zero-based parameter when <paramref name="returnPart" /> is false.</param>
        internal Shadow DelegateInvokeShadow(
            Shadow delegateShadow, INamedTypeSymbol delegateType, bool returnPart, int parameterOrdinal = 0)
        {
            if (delegateType.OriginalDefinition.DelegateInvokeMethod is not { } invoke)
                return Shadow.Opaque;

            if (returnPart)
                return MemberShadow(delegateShadow, invoke);

            return parameterOrdinal >= 0 && parameterOrdinal < invoke.Parameters.Length
                ? MemberShadow(delegateShadow, invoke.Parameters[parameterOrdinal])
                : Shadow.Opaque;
        }

        /// <summary>
        ///     Decides whether <see cref="MemberShadow" /> can read the receiver for a member.
        /// </summary>
        /// <remarks>
        ///     Only a type parameter of a containing type (an extension block included) reads the receiver. So does a
        ///     member of a synthesized delegate, which keeps its positions in <see cref="Shadow.Members" />. Callers
        ///     pass <see cref="Shadow.Opaque" /> for any other member, so the instance chain is not walked.
        /// </remarks>
        private static bool ReadsReceiver(ISymbol member)
        {
            for (var container = member.ContainingType; container is not null; container = container.ContainingType)
            {
                if (container.TypeParameters.Length > 0 || IsSynthesizedDelegate(container))
                    return true;
            }

            return false;
        }

        // The compiler gives a lambda with a default value, `ref`, or `params` parameter a delegate type of its own.
        // The type has no type parameters, so the shadow of the lambda keeps its positions as members.
        private static bool IsSynthesizedDelegate(INamedTypeSymbol type)
        {
            return type is { TypeKind: TypeKind.Delegate, IsImplicitlyDeclared: true, TypeParameters.Length: 0 };
        }

        private const string ReturnMemberKey = "return";

        // The key of a parameter of a synthesized delegate in `Shadow.Members`: its ordinal.
        private static string ParameterMemberKey(int ordinal)
        {
            return ordinal.ToString(CultureInfo.InvariantCulture);
        }

        // The key of a member of a synthesized delegate in `Shadow.Members`: the ordinal of a parameter or "return".
        private static string? SynthesizedDelegateKey(ISymbol member)
        {
            return member switch
            {
                IMethodSymbol { Name: "Invoke", ContainingType: { } owner } when IsSynthesizedDelegate(owner) => ReturnMemberKey,
                IParameterSymbol { ContainingSymbol: IMethodSymbol { Name: "Invoke", ContainingType: { } owner } } parameter
                    when IsSynthesizedDelegate(owner) => ParameterMemberKey(parameter.Ordinal),
                _ => null
            };
        }

        // A property of an anonymous object reads the member of the same name in `Shadow.Members`.
        private static Shadow AnonymousMember(Shadow instance, IPropertySymbol property)
        {
            return instance.Members is { } members && members.TryGetValue(property.Name, out var member)
                ? StripOrigins(member)
                : Shadow.Opaque;
        }

        // A reference inside a generic type reads the receiver. Any other reference uses its own declaration.
        private Shadow MemberReferenceShadow(ISymbol member, IOperation? instance, SyntaxNode? syntax)
        {
            if (!ReadsReceiver(member))
                return GetSyntaxShadow(member);

            var receiver = instance is null && member.IsStatic
                ? StaticReceiver(GetReceiverSyntax(syntax), member.ContainingType)
                : ShadowOf(instance);

            return MemberShadow(receiver, member);
        }

        // The `?.` that owns a placeholder: `values?[0]` indexes a placeholder for the receiver of the `?`.
        private static IConditionalAccessOperation? FindConditionalAccess(IOperation placeholder)
        {
            for (var parent = placeholder.Parent; parent is not null; parent = parent.Parent)
            {
                if (parent is IConditionalAccessOperation access)
                    return access;
            }

            return null;
        }

        private static IOperation? UnwrapShadowOperation(IOperation? operation)
        {
            while (true)
            {
                switch (operation)
                {
                    case IConversionOperation { Conversion.IsUserDefined: false } conversion:
                        operation = conversion.Operand;
                        continue;
                    case IParenthesizedOperation parenthesized:
                        operation = parenthesized.Operand;
                        continue;
                    case IConversionOperation:
                        return null;
                    default:
                        return operation;
                }
            }
        }

        // The type of `from Second s in xs` or `join Second y in ys`. The clause compiles to `xs.Cast<Second>()`, so
        // the written type is the type argument of that call and of no other call that the clause compiles to. The
        // call of a first clause has the clause as its syntax. In a later `from` clause the call has the source
        // expression as its syntax, because the clause itself belongs to the `SelectMany` call.
        internal static TypeSyntax? GetWrittenRangeType(SyntaxNode? syntax, IMethodSymbol? method)
        {
            if (method is not { Name: "Cast", TypeArguments.Length: 1 })
                return null;

            return syntax switch
            {
                FromClauseSyntax { Type: { } type } => type,
                JoinClauseSyntax { Type: { } type } => type,
                ExpressionSyntax { Parent: FromClauseSyntax { Type: { } type } clause } when clause.Expression == syntax &&
                                                                                           GetWrittenGenericName(syntax) is null => type,
                _ => null
            };
        }

        private static GenericNameSyntax? GetWrittenGenericName(SyntaxNode? syntax)
        {
            return syntax switch
            {
                InvocationExpressionSyntax invocation => GetWrittenGenericName(invocation.Expression),
                GenericNameSyntax generic => generic,
                MemberAccessExpressionSyntax { Name: GenericNameSyntax generic } => generic,
                MemberBindingExpressionSyntax { Name: GenericNameSyntax generic } => generic,
                _ => null
            };
        }

        // The expression before the dot of `Type.M()` or `x.M()`.
        internal static ExpressionSyntax? GetReceiverSyntax(SyntaxNode? syntax)
        {
            return syntax switch
            {
                InvocationExpressionSyntax invocation => GetReceiverSyntax(invocation.Expression),
                MemberAccessExpressionSyntax access => access.Expression,
                _ => null
            };
        }

        /// <summary>
        ///     Returns the shadow of the receiver of a call or method group: the instance, or the written type of a static
        ///     member.
        /// </summary>
        /// <remarks>
        ///     The result is <see cref="Shadow.Opaque" /> when the method has no generic containing type, because
        ///     <see cref="MemberShadow" /> would not read it.
        /// </remarks>
        private Shadow MethodReceiver(IOperation? instance, SyntaxNode? syntax, IMethodSymbol method)
        {
            if (!ReadsReceiver(method))
                return Shadow.Opaque;

            return instance is not null
                ? ShadowOf(instance)
                : StaticReceiver(GetReceiverSyntax(syntax), method.ContainingType);
        }

        /// <summary>
        ///     Reads a receiver that is written as a type, such as the <c>K&lt;int, Second&gt;</c> of a static call.
        /// </summary>
        /// <returns>
        ///     The shadow of the written type, or the structure of <paramref name="containing" /> when the
        ///     expression is not a type.
        /// </returns>
        internal Shadow StaticReceiver(SyntaxNode? expression, INamedTypeSymbol? containing)
        {
            if (expression is TypeSyntax type && _compilation.ContainsSyntaxTree(type.SyntaxTree) &&
                GetSemanticModel(type).GetSymbolInfo(type).Symbol is INamedTypeSymbol)
                return ReadType(type, containing);

            return FromSymbol(containing);
        }

        // An inline array converts to `Span<T>` and `ReadOnlySpan<T>` with the element of its field.
        private Shadow InlineArrayAsDefinition(Shadow value, IFieldSymbol field, INamedTypeSymbol definition)
        {
            if (definition.TypeParameters.Length != 1 || !LaneVectors.IsSpanOrMemory(definition))
                return Shadow.Opaque;

            try
            {
                return InlineArraySpan(value, field, definition.Construct(field.Type));
            }
            catch (ArgumentException)
            {
                return Shadow.Opaque;
            }
        }

        // `Span<T>` converts implicitly to `ReadOnlySpan<T>`, and `Memory<T>` to `ReadOnlyMemory<T>`. Neither type
        // derives from the other, so the base walk cannot align them.
        private static bool IsReadOnlyCounterpart(INamedTypeSymbol value, INamedTypeSymbol definition)
        {
            return value.TypeParameters.Length == 1 && definition.TypeParameters.Length == 1 &&
                   LaneVectors.IsSpanOrMemory(value) && LaneVectors.IsSpanOrMemory(definition) &&
                   (value.Name, definition.Name) is ("Span", "ReadOnlySpan") or ("Memory", "ReadOnlyMemory");
        }

        private static Shadow ReadOnlyCounterpart(Shadow value, INamedTypeSymbol named, INamedTypeSymbol definition)
        {
            INamedTypeSymbol? constructed = null;
            try
            {
                constructed = definition.Construct(named.TypeArguments[0]);
            }
            catch (ArgumentException)
            {
            }

            return Shadow.Named(constructed, value.Children);
        }

        private Shadow ArrayAsDefinition(Shadow value, INamedTypeSymbol definition)
        {
            if (value.Type is not IArrayTypeSymbol { Rank: 1 } array || definition.TypeParameters.Length != 1 ||
                !IsArrayCompatible(definition))
                return Shadow.Opaque;

            INamedTypeSymbol? constructed = null;
            try
            {
                constructed = definition.Construct(array.ElementType);
            }
            catch (ArgumentException)
            {
            }

            return Shadow.Named(constructed, ImmutableArray.Create(value.Children[0]));
        }

        private static bool IsArrayCompatible(INamedTypeSymbol definition)
        {
            switch (definition.SpecialType)
            {
                case SpecialType.System_Collections_Generic_IEnumerable_T:
                case SpecialType.System_Collections_Generic_ICollection_T:
                case SpecialType.System_Collections_Generic_IList_T:
                case SpecialType.System_Collections_Generic_IReadOnlyCollection_T:
                case SpecialType.System_Collections_Generic_IReadOnlyList_T:
                    return true;
            }

            return LaneVectors.IsSpanOrMemory(definition);
        }

        // Finds the base type or interface of `type` whose definition is `target`. A class has at most one match
        // in its base chain. An interface target with two constructions is ambiguous.
        private static INamedTypeSymbol? FindBase(INamedTypeSymbol type, INamedTypeSymbol target, out bool ambiguous)
        {
            FindBase(type, target, out ambiguous, out var found);
            return found;
        }

        private static void FindBase(
            INamedTypeSymbol type, INamedTypeSymbol target, out bool ambiguous, out INamedTypeSymbol? found)
        {
            ambiguous = false;
            found = null;
            for (var baseType = type.BaseType; baseType is not null; baseType = baseType.BaseType)
            {
                if (SymbolEqualityComparer.Default.Equals(baseType.OriginalDefinition, target))
                {
                    found = baseType;
                    return;
                }
            }

            foreach (var @interface in type.AllInterfaces)
            {
                if (!SymbolEqualityComparer.Default.Equals(@interface.OriginalDefinition, target))
                    continue;

                if (found is not null)
                {
                    ambiguous = true;
                    found = null;
                    return;
                }

                found = @interface;
            }
        }

        // The type parameters of a definition and its containing types, outermost type first.
        private static List<ITypeParameterSymbol> AllTypeParameters(INamedTypeSymbol definition)
        {
            var list = new List<ITypeParameterSymbol>();
            Collect(definition.OriginalDefinition);
            return list;

            void Collect(INamedTypeSymbol type)
            {
                if (type.ContainingType is { } container)
                    Collect(container);

                list.AddRange(type.TypeParameters);
            }
        }

        private static int IndexOf(List<ITypeParameterSymbol> parameters, ITypeParameterSymbol parameter)
        {
            for (var i = 0; i < parameters.Count; i++)
            {
                if (SymbolEqualityComparer.Default.Equals(parameters[i].OriginalDefinition, parameter.OriginalDefinition))
                    return i;
            }

            return -1;
        }
    }
}
