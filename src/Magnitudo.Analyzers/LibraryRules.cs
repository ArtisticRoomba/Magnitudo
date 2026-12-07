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
        private static readonly string[] ThreadingNamespace = { "System", "Threading" };
        private static readonly string[] TasksNamespace = { "System", "Threading", "Tasks" };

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

        /// <summary>
        ///     Decides whether a method reads or writes a numeric location through <c>ref</c> in
        ///     <see cref="System.Threading.Interlocked" /> or <see cref="System.Threading.Volatile" />.
        /// </summary>
        /// <remarks>
        ///     Only the non-generic overloads match, because the generic ones need a reference type. The first
        ///     parameter is the location. Every other parameter of the same type is a value or a comparand. <c>Add</c>
        ///     has integer overloads only, so it applies to quantities with integer storage. It returns the new value,
        ///     which has the quantity of the location like the old value of <c>Exchange</c>. <c>Increment</c> and
        ///     <c>Decrement</c> return the new value with the same quantity, like <c>++</c> and <c>--</c>. <c>And</c>
        ///     and <c>Or</c> are left out, because they follow the bitwise rules.
        /// </remarks>
        private static bool IsLocationMethod(IMethodSymbol method)
        {
            return method.Name is "Exchange" or "CompareExchange" or "Add" or "Increment" or "Decrement" or "Read"
                       or "Write" &&
                   method.IsStatic && method.Parameters.Length > 0 && method.Parameters[0].RefKind != RefKind.None &&
                   !method.IsGenericMethod &&
                   method.ContainingType is { Name: "Interlocked" or "Volatile" } owner &&
                   LaneVectors.IsInNamespace(owner.ContainingNamespace, ThreadingNamespace) &&
                   IsNumeric(method.Parameters[0].Type);
        }

        // The quantity of the location. The result is the old value for Exchange, CompareExchange, and Read.
        // For Add, Increment, and Decrement it is the new value.
        private QuantityValue InferLocationResult(IInvocationOperation invocation)
        {
            return invocation.TargetMethod.ReturnsVoid || GetArgument(invocation, 0) is not { } location
                ? QuantityValue.Unknown
                : Infer(location);
        }

        /// <summary>
        ///     Checks a value or comparand argument of <c>Interlocked</c> or <c>Volatile</c> against the location.
        /// </summary>
        /// <param name="context">The analysis context that receives the reports.</param>
        /// <param name="argument">The argument.</param>
        /// <returns>
        ///     <see langword="false" /> when <paramref name="argument" /> is not a value of such a call, and the caller
        ///     checks it as an ordinary argument.
        /// </returns>
        /// <remarks>
        ///     A stored value follows the assignment rule, so an unknown value is a claim. A plain location rejects a
        ///     known quantity. The report is QNT003 with the parameter name. A comparand follows the rule of
        ///     <c>==</c>. <c>Add</c> adds the argument to the location like <c>+=</c>. It has its own check, see
        ///     <see cref="AnalyzeInterlockedAdd" />, so this method only claims the argument.
        /// </remarks>
        private bool AnalyzeLocationValue(OperationAnalysisContext context, IArgumentOperation argument)
        {
            if (argument.Parent is not IInvocationOperation invocation || argument.Parameter is not { Ordinal: > 0 } parameter ||
                parameter.RefKind != RefKind.None || !IsLocationMethod(invocation.TargetMethod) ||
                !SymbolEqualityComparer.Default.Equals(parameter.Type, invocation.TargetMethod.Parameters[0].Type) ||
                GetArgument(invocation, 0) is not { } locationArgument)
                return false;

            if (invocation.TargetMethod.Name == "Add")
                return true;

            var comparand = parameter.Name == "comparand";
            Compare(
                context,
                ValueShadow(locationArgument),
                ValueShadow(argument.Value),
                comparand ? FlowPosition.Branch : FlowPosition.Argument,
                argument.Value,
                argument.Value.Syntax,
                comparand ? invocation.TargetMethod.Name : parameter.Name,
                stores: !comparand);

            return true;
        }

        /// <summary>
        ///     Checks <c>Interlocked.Add(ref location, value)</c> like <c>location += value</c>.
        /// </summary>
        /// <remarks>
        ///     <see cref="CheckCompound" /> holds the rule, so a plain value passes, a mismatched quantity is QNT002,
        ///     and two absolute quantities are QNT001. The reports point at the call.
        /// </remarks>
        private void AnalyzeInterlockedAdd(OperationAnalysisContext context, IInvocationOperation invocation)
        {
            if (GetArgument(invocation, 0) is { } location && GetArgument(invocation, 1) is { } value)
                CheckCompound(
                    context, location, value, BinaryOperatorKind.Add, invocation.Syntax, "Interlocked.Add");
        }

        /// <summary>
        ///     Reports QNT001 when <c>Equals</c> or <c>CompareTo</c> compares two numbers of different quantities.
        /// </summary>
        /// <remarks>
        ///     The rule matches <c>==</c>. It covers an instance call on a number, as in <c>length.Equals(time)</c>, and
        ///     <c>object.Equals(a, b)</c>. A boxed operand counts as its number. A literal or an unknown side stays
        ///     silent. QNT007 applies to the unknown side as for <c>==</c>.
        /// </remarks>
        private void AnalyzeEqualityCall(OperationAnalysisContext context, IInvocationOperation invocation)
        {
            var method = invocation.TargetMethod;
            IOperation? first;
            IOperation? second;
            if (method.Name == "Equals" && method.IsStatic && method.ContainingType.SpecialType == SpecialType.System_Object &&
                method.Parameters.Length == 2)
            {
                first = GetArgument(invocation, 0);
                second = GetArgument(invocation, 1);
            }
            else if (method.Name is "Equals" or "CompareTo" && !method.IsStatic && method.Parameters.Length == 1 &&
                     invocation.Instance is { } instance && IsNumeric(instance.Type))
            {
                first = instance;
                second = GetArgument(invocation, 0);
            }
            else
            {
                return;
            }

            first = Unbox(first);
            second = Unbox(second);
            if (first is null || second is null || !IsNumeric(first.Type) || !IsNumeric(second.Type))
                return;

            var left = Infer(first);
            var right = Infer(second);
            ReportUnchecked(
                context,
                method.Name,
                new[] { new VectorOperand(first, "left", left), new VectorOperand(second, "right", right) });

            Compare(
                context,
                Shadow.Leaf(first.Type, left),
                Shadow.Leaf(second.Type, right),
                FlowPosition.Branch,
                invocation,
                invocation.Syntax,
                method.Name);
        }

        // `object.Equals(length, time)` boxes both operands. The box is a conversion to `object`, written or implicit.
        private static IOperation? Unbox(IOperation? operation)
        {
            while (operation is IConversionOperation { Type.SpecialType: SpecialType.System_Object } boxing &&
                   boxing.Operand.Type is { IsValueType: true })
                operation = boxing.Operand;

            return operation;
        }

        /// <summary>
        ///     Decides whether a method is a <c>Join</c>, <c>GroupJoin</c>, <c>LeftJoin</c>, or <c>RightJoin</c>
        ///     overload of <c>System.Linq</c>.
        /// </summary>
        private static bool IsLinqJoin(IMethodSymbol method)
        {
            return method.Name is "Join" or "GroupJoin" or "LeftJoin" or "RightJoin" && method.IsStatic &&
                   IsLinqType(method.ContainingType);
        }

        /// <summary>
        ///     Reports QNT001 when the two key selectors of a join return different quantities.
        /// </summary>
        /// <remarks>
        ///     A join matches keys with <c>==</c>, so the keys follow the rule of <c>==</c>. The check compares the
        ///     returns of the selectors, because the key type is one inferred type argument and the analyzer does not
        ///     compare inferred type arguments with each other. An anonymous key compares by member. An unknown or
        ///     literal key stays silent. A query clause reports on the span from the left key to the right key, as
        ///     in <c>x equals y</c>. A call reports on the invocation.
        /// </remarks>
        private void AnalyzeJoinKeys(OperationAnalysisContext context, IInvocationOperation invocation)
        {
            IOperation? outerSelector = null;
            IOperation? innerSelector = null;
            foreach (var argument in invocation.Arguments)
            {
                switch (argument.Parameter?.Name)
                {
                    case "outerKeySelector":
                        outerSelector = argument.Value;
                        break;
                    case "innerKeySelector":
                        innerSelector = argument.Value;
                        break;
                }
            }

            if (outerSelector is null || innerSelector is null)
                return;

            var outerKey = SelectorReturn(outerSelector);
            var innerKey = SelectorReturn(innerSelector);
            var operatorText = invocation.TargetMethod.Name;
            var syntax = invocation.Syntax;
            Location? location = null;
            if (syntax is JoinClauseSyntax clause)
            {
                operatorText = "equals";
                location = Location.Create(
                    clause.SyntaxTree,
                    TextSpan.FromBounds(clause.LeftExpression.SpanStart, clause.RightExpression.Span.End));
            }

            Compare(
                context, outerKey, innerKey, FlowPosition.Branch, invocation, syntax, operatorText,
                reportLocation: location);
        }

        /// <summary>
        ///     Decides whether a method is a generic overload of <c>Task.WhenAll</c>.
        /// </summary>
        private static bool IsWhenAll(IMethodSymbol method)
        {
            return method is { Name: "WhenAll", IsGenericMethod: true, IsStatic: true } &&
                   method.ContainingType is { Name: "Task" } owner &&
                   LaneVectors.IsInNamespace(owner.ContainingNamespace, TasksNamespace);
        }

        /// <summary>
        ///     Reports QNT001 when the tasks listed in a call of <c>Task.WhenAll</c> hold different quantities.
        /// </summary>
        /// <remarks>
        ///     The result is an array of one element type, like an implicit array, so the tasks must agree like the
        ///     elements of <c>new[] { a, b }</c>. Only the expanded <c>params</c> form lists the tasks. A collection
        ///     argument is a single value.
        /// </remarks>
        private void AnalyzeWhenAll(OperationAnalysisContext context, IInvocationOperation invocation)
        {
            if (invocation.Arguments.Length != 1)
                return;

            var argument = invocation.Arguments[0];
            IEnumerable<IOperation> tasks;
            if (argument.ArgumentKind == ArgumentKind.ParamArray &&
                argument.Value is IArrayCreationOperation { Initializer: { } initializer })
                tasks = initializer.ElementValues;
            else if ((int)argument.ArgumentKind == ParamCollectionArgumentKind &&
                     (int)argument.Value.Kind == CollectionExpressionKind)
                tasks = argument.Value.Children;
            else
                return;

            MergeElements(
                tasks,
                null,
                (known, next, task, _) => Compare(
                    context, known, next, FlowPosition.Branch, task, invocation.Syntax, "Task.WhenAll"),
                task => AwaitedShadow(ElementShadow(task)));
        }
    }
}
