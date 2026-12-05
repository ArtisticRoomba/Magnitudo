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
                    return ElementTarget(parent, out position, out parameterName, out allowPlain);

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
        /// <remarks>
        ///     A literal that writes its element type, such as <c>new Metre[] { ... }</c> or
        ///     <c>stackalloc Metre[] { ... }</c>, uses the written type. Any other literal uses the element of its own
        ///     target. The position comes from the target in both cases.
        /// </remarks>
        internal Shadow ElementTarget(
            IOperation literal, out FlowPosition position, out string? parameterName, out bool allowPlain)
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
                    return ElementOf(target);
            }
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
