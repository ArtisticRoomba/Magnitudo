using System.Collections.Immutable;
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
        // A chain of conditionals, tuples, and literals is shallow in real code. The limit stops a malformed tree.
        private const int MaxTargetDepth = 64;

        /// <summary>
        ///     Finds the shadow of the slot that receives an expression.
        /// </summary>
        /// <param name="value">The expression, such as a collection literal or a method group.</param>
        /// <returns>
        ///     The shadow of the slot, or <see cref="Shadow.Opaque" /> when the analyzer cannot name one.
        /// </returns>
        /// <remarks>
        ///     The walk goes up from the expression and skips parentheses and implicit conversions. The slot is a
        ///     variable, field, or property initializer, the value of an assignment, an argument, a return or
        ///     <c>yield return</c>, an event handler, or an explicit cast. A conditional arm, a switch arm, and a coalesce branch use the
        ///     target of the whole expression. An element of a collection literal or a tuple literal uses the matching
        ///     part of the target of the literal.
        /// </remarks>
        internal Shadow TargetShadow(IOperation value)
        {
            return TargetShadow(value, out _, out _, out _);
        }

        /// <summary>
        ///     Finds the shadow of the slot that receives an expression, and whether the scalar rule applies to a
        ///     plain numeric leaf below it.
        /// </summary>
        /// <param name="value">The expression.</param>
        /// <param name="position">The kind of flow that carries the value into the slot.</param>
        /// <param name="parameterName">The parameter name when the slot is a parameter, otherwise null.</param>
        /// <param name="allowPlain">
        ///     <see langword="true" /> for an initializer, an assignment, and a return. An argument, a cast, and an
        ///     unknown slot never use the plain rule, because they do not claim a quantity for the value.
        /// </param>
        internal Shadow TargetShadow(
            IOperation value, out FlowPosition position, out string? parameterName, out bool allowPlain)
        {
            position = FlowPosition.Assignment;
            parameterName = null;
            allowPlain = false;

            var current = value;
            for (var depth = 0; depth < MaxTargetDepth; depth++)
            {
                var parent = current.Parent;
                if (parent is null)
                    return Shadow.Opaque;

                if ((int)parent.Kind == CollectionExpressionKind || IsStackAlloc(parent) && !ReferenceEquals(parent.Children.FirstOrDefault(), current))
                    return ElementTarget(parent, out position, out parameterName, out allowPlain, current);

                switch (parent)
                {
                    case IParenthesizedOperation:
                        current = parent;
                        continue;
                    case IConversionOperation { IsImplicit: false, Syntax: CastExpressionSyntax cast } conversion:
                        return ReadType(cast.Type, conversion.Type);
                    case IConversionOperation { IsImplicit: true, Conversion.IsUserDefined: false }:
                        current = parent;
                        continue;
                    case IVariableInitializerOperation initializer:
                    {
                        allowPlain = true;
                        var symbol = initializer.Parent switch
                        {
                            IVariableDeclaratorOperation declarator => declarator.Symbol,
                            IVariableDeclarationOperation { Declarators.Length: 1 } declaration =>
                                declaration.Declarators[0].Symbol,
                            _ => null
                        };

                        // A `var` local takes its type from the initializer, so the initializer has no claim to meet.
                        return symbol is null || symbol is ILocalSymbol && GetSyntaxShadow(symbol).Kind == ShadowKind.Opaque
                            ? Shadow.Opaque
                            : DeclaredShadow(symbol);
                    }
                    case IFieldInitializerOperation { InitializedFields.Length: 1 } field:
                        allowPlain = true;
                        return DeclaredShadow(field.InitializedFields[0]);
                    case IPropertyInitializerOperation { InitializedProperties.Length: 1 } property:
                        allowPlain = true;
                        return DeclaredShadow(property.InitializedProperties[0]);
                    // An anonymous member writes no type. Its shadow comes from the initializer, so it is no slot.
                    case ISimpleAssignmentOperation
                    {
                        Target: IPropertyReferenceOperation { Property.ContainingType.IsAnonymousType: true }
                    } member when ReferenceEquals(member.Value, current):
                        return Shadow.Opaque;
                    case IAssignmentOperation assignment when assignment is ISimpleAssignmentOperation or ICoalesceAssignmentOperation &&
                                                              ReferenceEquals(assignment.Value, current):
                        allowPlain = true;
                        return ValueShadow(assignment.Target);
                    case IEventAssignmentOperation eventAssignment when ReferenceEquals(eventAssignment.HandlerValue, current):
                        return ValueShadow(eventAssignment.EventReference);
                    case IArgumentOperation { Parameter: { } parameter } argument:
                        position = FlowPosition.Argument;
                        parameterName = parameter.Name;
                        return ParameterTarget(argument);
                    case IReturnOperation returned:
                    {
                        position = FlowPosition.Return;

                        // A lambda return only claims a quantity when the delegate type writes one.
                        GetEnclosingFunction(returned, out var isLambda);
                        allowPlain = !isLambda;
                        var fallback = GetSemanticModel(returned.Syntax).GetEnclosingSymbol(returned.Syntax.SpanStart) as IMethodSymbol;
                        return returned.Kind == OperationKind.YieldReturn
                            ? YieldTarget(returned, fallback)
                            : ReturnTarget(returned, fallback);
                    }
                    case IArrayInitializerOperation:
                    {
                        // A multi-dimensional initializer nests one initializer per rank. Every level shares the
                        // element slot of the array.
                        var container = parent;
                        while (container.Parent is IArrayInitializerOperation)
                            container = container.Parent;

                        return container.Parent is IArrayCreationOperation creation
                            ? ElementTarget(creation, out position, out parameterName, out allowPlain)
                            : Shadow.Opaque;
                    }
                    case ITupleOperation tuple:
                    {
                        var index = tuple.Elements.IndexOf(current);
                        var tupleTarget = TargetShadow(tuple, out position, out parameterName, out allowPlain);
                        return index < 0 ? Shadow.Opaque : TupleElement(tupleTarget, index);
                    }
                    case IConditionalOperation conditional
                        when IsDelegateLiteral(current) &&
                             (ReferenceEquals(conditional.WhenTrue, current) ||
                              ReferenceEquals(conditional.WhenFalse, current)):
                        return ConditionalDelegateTarget(
                            conditional, current, out position, out parameterName, out allowPlain);
                    case IConditionalOperation { WhenFalse: { } whenFalse } conditional
                        when TakesTypeFromSiblings(current) &&
                             (ReferenceEquals(conditional.WhenTrue, current) || ReferenceEquals(whenFalse, current)):
                        return SiblingTarget(
                            conditional, new[] { conditional.WhenTrue, whenFalse }, current, out position,
                            out parameterName, out allowPlain);
                    case ICoalesceOperation coalesce
                        when ReferenceEquals(coalesce.WhenNull, current) && TakesTypeFromSiblings(current):
                        return SiblingTarget(
                            coalesce, new[] { coalesce.Value, coalesce.WhenNull }, current, out position,
                            out parameterName, out allowPlain);
                    case ISwitchExpressionArmOperation { Parent: ISwitchExpressionOperation owner } arm
                        when ReferenceEquals(arm.Value, current) && TakesTypeFromSiblings(current):
                        return SiblingTarget(
                            owner, owner.Arms.Select(item => item.Value).ToList(), current, out position,
                            out parameterName, out allowPlain);
                    case IConditionalOperation conditional
                        when ReferenceEquals(conditional.WhenTrue, current) || ReferenceEquals(conditional.WhenFalse, current):
                    case ICoalesceOperation:
                    case ISwitchExpressionArmOperation arm when ReferenceEquals(arm.Value, current):
                        current = parent;
                        continue;
                    case ISwitchExpressionOperation switchExpression when !ReferenceEquals(switchExpression.Value, current):
                        current = parent;
                        continue;
                    default:
                        return Shadow.Opaque;
                }
            }

            return Shadow.Opaque;
        }

        // A lambda or method group in a branch meets the slot of the conditional. A conditional with no slot, as under
        // `var`, has the delegate type of its other branch, and the lambda converts to that type.
        private Shadow ConditionalDelegateTarget(
            IConditionalOperation conditional, IOperation current, out FlowPosition position,
            out string? parameterName, out bool allowPlain)
        {
            var outer = TargetShadow(conditional, out position, out parameterName, out allowPlain);
            if (outer.Kind != ShadowKind.Opaque || conditional.Type is not { TypeKind: TypeKind.Delegate } type)
                return outer;

            var other = ReferenceEquals(conditional.WhenTrue, current) ? conditional.WhenFalse : conditional.WhenTrue;
            if (other is null || IsDelegateLiteral(other))
                return outer;

            var sibling = InferredShadow(other);
            return sibling.Kind == ShadowKind.Named && SymbolEqualityComparer.Default.Equals(sibling.Type, type)
                ? sibling
                : outer;
        }

        private static bool TakesTypeFromSiblings(IOperation? operation)
        {
            operation = SkipImplicit(operation);
            return operation is IObjectCreationOperation { Syntax: ImplicitObjectCreationExpressionSyntax } ||
                   operation is not null && (int)operation.Kind == CollectionExpressionKind;
        }

        // A branch that takes its type from the others, such as `[time]` or `new() { time }`, meets the slot of the
        // expression. An expression with no slot, as under `var`, has the type of its other branches, so the merged
        // shadow of those is the slot.
        private Shadow SiblingTarget(
            IOperation owner, IReadOnlyList<IOperation> branches, IOperation current, out FlowPosition position,
            out string? parameterName, out bool allowPlain)
        {
            var outer = TargetShadow(owner, out position, out parameterName, out allowPlain);
            if (outer.Kind != ShadowKind.Opaque)
                return outer;

            var others = branches
                .Where(branch => !ReferenceEquals(branch, current) && !IsEmptyBranch(branch) && !IsDelegateLiteral(branch))
                .ToList();
            return others.Count == 0 ? outer : BranchShadow(owner, others, owner.Type);
        }

        /// <summary>
        ///     Finds the shadow of the slot of one element of a collection literal.
        /// </summary>
        /// <param name="literal">A collection expression, an array creation, or a <c>stackalloc</c> expression.</param>
        /// <param name="position">The kind of flow that receives the literal.</param>
        /// <param name="parameterName">The parameter name when the literal is an argument.</param>
        /// <param name="allowPlain">Whether a plain numeric element follows the scalar rule.</param>
        /// <param name="element">
        ///     The element that the slot is for, or <see langword="null" /> for the slot of the whole literal. It picks
        ///     the <c>Add</c> overload of a type that has several.
        /// </param>
        /// <remarks>
        ///     A literal that writes its element type, such as <c>new Metre[] { ... }</c> or
        ///     <c>stackalloc Metre[] { ... }</c>, uses the written type. Any other literal uses the element of its own
        ///     target. The position comes from the target in both cases.
        /// </remarks>
        internal Shadow ElementTarget(
            IOperation literal, out FlowPosition position, out string? parameterName, out bool allowPlain,
            IOperation? element = null)
        {
            var target = TargetShadow(literal, out position, out parameterName, out allowPlain);
            switch (literal)
            {
                case IArrayCreationOperation { Syntax: ArrayCreationExpressionSyntax { Type: { } arrayType } } creation:
                {
                    var written = ReadType(arrayType, creation.Type);
                    return written.Kind == ShadowKind.Array ? written.Children[0] : Shadow.Opaque;
                }
                case { Syntax: StackAllocArrayCreationExpressionSyntax { Type: ArrayTypeSyntax stackType } }:
                    return ReadType(stackType.ElementType, GetStackAllocElementType(literal.Type));
                default:
                {
                    var slot = ElementOf(target);
                    return slot.IsUnconstrained ? ConstructedElement(literal, target, slot, element) : slot;
                }
            }
        }

        // Roslyn 4.0 has no interface for a collection expression, so the construct method is read by name. It exists
        // from Roslyn 4.8 on.
        private static readonly PropertyInfo? s_constructMethodProperty = typeof(IOperation).Assembly
            .GetType("Microsoft.CodeAnalysis.Operations.ICollectionExpressionOperation")
            ?.GetProperty("ConstructMethod");

        /// <summary>
        ///     Finds the element slot of a collection expression for a type that the enumerable interface does not
        ///     describe.
        /// </summary>
        /// <param name="literal">The collection expression.</param>
        /// <param name="target">The shadow of the type that receives the literal.</param>
        /// <param name="fallback">The element that <see cref="ElementOf" /> gave, which has no known quantity.</param>
        /// <param name="item">The element expression, or <see langword="null" /> when the slot is for all of them.</param>
        /// <remarks>
        ///     A type with <c>[CollectionBuilder]</c> receives its elements as the span parameter of the builder
        ///     method, so that parameter defines the element. Any other type receives them through its accessible
        ///     instance <c>Add</c> method with one parameter. The enumerable interface of such a type can say nothing,
        ///     as for <c>IEnumerable</c>, or say a plain number. The compiler binds <c>Add</c> once for each element
        ///     and Roslyn does not expose the choice. A type with one plain overload defines every element. A type
        ///     with several overloads, or with a generic or <c>params</c> overload, defines the element only when
        ///     <paramref name="item" /> is known, because <see cref="BindAdd" /> then binds the call itself. The result
        ///     is <paramref name="fallback" /> when neither source knows a quantity.
        /// </remarks>
        private Shadow ConstructedElement(IOperation literal, Shadow target, Shadow fallback, IOperation? item)
        {
            if ((int)literal.Kind != CollectionExpressionKind)
                return fallback;

            Shadow element = Shadow.Opaque;
            if (ReadOptionalProperty(s_constructMethodProperty, literal) is IMethodSymbol
                {
                    MethodKind: MethodKind.Ordinary, IsStatic: true, Parameters.Length: 1
                } builder)
                element = ElementOf(MemberShadow(Shadow.Opaque, builder.Parameters[0]));
            else if (target.Type is { } type)
                element = AddElement(type, target, literal, item);

            // A generic builder such as `ImmutableArray.Create<T>(ReadOnlySpan<T>)` leaves its parameter unbound. The
            // element of the target then still decides, so `ImmutableArray<float> xs = [length];` keeps QNT002.
            return element.IsUnconstrained || element.Kind == ShadowKind.TypeParameter ? fallback : element;
        }

        // The instance `Add` methods with a single parameter that the literal can call, in the order of the type and
        // its bases. An inaccessible overload never takes part in the binding.
        private List<IMethodSymbol> AddOverloads(ITypeSymbol type, IOperation literal)
        {
            var enclosing = GetSemanticModel(literal.Syntax).GetEnclosingSymbol(literal.Syntax.SpanStart);
            ISymbol within = enclosing as INamedTypeSymbol ?? enclosing?.ContainingType ??
                             (ISymbol)_compilation.Assembly;

            var overloads = new List<IMethodSymbol>();
            for (var current = type as INamedTypeSymbol; current is not null; current = current.BaseType)
            {
                foreach (var member in current.GetMembers("Add"))
                {
                    if (member is IMethodSymbol { IsStatic: false, IsOverride: false, Parameters.Length: 1 } method &&
                        _compilation.IsSymbolAccessibleWithin(method, within))
                        overloads.Add(method);
                }
            }

            return overloads;
        }

        // Whether the choice of `Add` depends on the element. A generic or `params` overload accepts a type that the
        // analyzer cannot compare, and several overloads need the conversion rules of the compiler.
        private static bool NeedsBinding(List<IMethodSymbol> overloads)
        {
            return overloads.Count > 1 || overloads.Count == 1 &&
                (overloads[0].IsGenericMethod || overloads[0].Parameters[0].IsParams);
        }

        // The shadow of the slot that an element meets in `Add`, or opaque when the slot is not known.
        private Shadow AddElement(ITypeSymbol type, Shadow target, IOperation literal, IOperation? item)
        {
            var overloads = AddOverloads(type, literal);
            if (overloads.Count == 0)
                return Shadow.Opaque;

            if (!NeedsBinding(overloads))
                return MemberShadow(target, overloads[0].Parameters[0]);

            if (item is null || BindAdd(type, literal, item) is not { } add)
                return Shadow.Opaque;

            var slot = MemberShadow(target, add.Parameters[0]);
            if (!add.Parameters[0].IsParams)
                return slot;

            // The call uses the normal form when the element converts to the parameter itself. Otherwise the
            // element is one item of the `params` collection.
            if (ItemType(item) is not { } itemType)
                return Shadow.Opaque;

            return _compilation.ClassifyCommonConversion(itemType, add.Parameters[0].Type).IsImplicit
                ? slot
                : ElementOf(slot);
        }

        // Binds `default(T).Add(element)` at the position of the literal, as the compiler does for each element. The
        // result is null when the binding fails, is ambiguous, or reaches an extension method.
        private IMethodSymbol? BindAdd(ITypeSymbol type, IOperation literal, IOperation item)
        {
            ExpressionSyntax argument;
            if ((int)item.Kind == SpreadKind)
            {
                if (ItemType(item) is not { } spreadType)
                    return null;

                argument = SyntaxFactory.DefaultExpression(ParseType(spreadType));
            }
            else if (item.Syntax is ExpressionSyntax written)
                argument = written;
            else
                return null;

            var call = SyntaxFactory.InvocationExpression(
                SyntaxFactory.MemberAccessExpression(
                    SyntaxKind.SimpleMemberAccessExpression,
                    SyntaxFactory.DefaultExpression(ParseType(type)),
                    SyntaxFactory.IdentifierName("Add")),
                SyntaxFactory.ArgumentList(SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Argument(argument))));

            var info = GetSemanticModel(literal.Syntax).GetSpeculativeSymbolInfo(
                literal.Syntax.SpanStart, call, SpeculativeBindingOption.BindAsExpression);

            return info.Symbol is IMethodSymbol { MethodKind: MethodKind.Ordinary, Parameters.Length: 1 } bound
                ? bound
                : null;
        }

        private static TypeSyntax ParseType(ITypeSymbol type)
        {
            return SyntaxFactory.ParseTypeName(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
        }

        // The type that `Add` receives for an element. A spread adds each item of its source.
        private ITypeSymbol? ItemType(IOperation? item)
        {
            if (item is null || (int)item.Kind != SpreadKind)
                return item?.Type;

            return item.Children.FirstOrDefault() is { } source ? ElementOf(ValueShadow(source)).Type : null;
        }

        /// <summary>
        ///     Decides whether an expression takes its type from the slot that receives it and checks its own elements.
        /// </summary>
        /// <remarks>
        ///     A collection expression, an implicit array such as <c>new[] { a }</c> or <c>Metre[] x = { a }</c>, and an
        ///     implicit <c>stackalloc</c> qualify. Parentheses and implicit conversions around the literal are skipped.
        ///     A cast is a slot of its own, so it ends the search.
        /// </remarks>
        internal static bool IsTargetTypedLiteral(IOperation? operation)
        {
            operation = SkipImplicit(operation);
            if (operation is null)
                return false;

            if ((int)operation.Kind == CollectionExpressionKind)
                return true;

            return operation switch
            {
                IArrayCreationOperation { Initializer: not null, Syntax: not ArrayCreationExpressionSyntax } => true,
                { Syntax: ImplicitStackAllocArrayCreationExpressionSyntax } => operation.Kind == OperationKind.None,
                _ => false
            };
        }

        /// <summary>
        ///     Walks down through parentheses and implicit conversions.
        /// </summary>
        /// <remarks>
        ///     An explicit cast ends the walk, because it is a slot of its own.
        /// </remarks>
        internal static IOperation? SkipImplicit(IOperation? operation)
        {
            while (operation is IParenthesizedOperation or IConversionOperation { IsImplicit: true })
            {
                operation = operation is IParenthesizedOperation parenthesized
                    ? parenthesized.Operand
                    : ((IConversionOperation)operation).Operand;
            }

            return operation;
        }

        /// <summary>
        ///     Decides whether an operation is a <c>stackalloc</c> expression with an initializer.
        /// </summary>
        internal static bool IsStackAlloc(IOperation operation)
        {
            return operation.Kind == OperationKind.None &&
                   operation.Syntax is StackAllocArrayCreationExpressionSyntax { Initializer: not null }
                       or ImplicitStackAllocArrayCreationExpressionSyntax;
        }

        private static ITypeSymbol? GetStackAllocElementType(ITypeSymbol? type)
        {
            return type switch
            {
                IPointerTypeSymbol pointer => pointer.PointedAtType,
                INamedTypeSymbol { TypeArguments.Length: 1 } named => named.TypeArguments[0],
                _ => null
            };
        }

        /// <summary>
        ///     Replaces each plain numeric leaf with <see cref="Shadow.Opaque" />.
        /// </summary>
        /// <remarks>
        ///     A shadow that the analyzer derives from a type it could not read has plain leaves everywhere. They are
        ///     no claim that the target drops a unit, so a check that must not guess drops them.
        /// </remarks>
        internal Shadow DropPlain(Shadow shadow)
        {
            if (shadow.IsPlain)
                return Shadow.Opaque;

            return shadow.Kind == ShadowKind.Leaf ? shadow : shadow.MapChildren(DropPlain);
        }
    }
}
