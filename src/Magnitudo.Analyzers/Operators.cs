using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Magnitudo.Analyzers;

public sealed partial class DimensionalAnalysisAnalyzer
{
    internal sealed partial class QuantityAnalysis
    {
        // The answer reads declarations only, so it is fixed for a symbol. Two threads can compute the same entry,
        // and both get the same answer.
        private readonly ConcurrentDictionary<IMethodSymbol, bool> _quantityFunctions =
            new(SymbolEqualityComparer.Default);

        /// <summary>
        ///     Decides whether a user-defined operator follows the quantity rules of a method call.
        /// </summary>
        /// <remarks>
        ///     An operator from this compilation, or one that carries a quantity attribute, is a function with its own
        ///     signature. The operators of <c>decimal</c> and of <c>Vector&lt;T&gt;</c> are not, so the scalar rules
        ///     keep reading them.
        /// </remarks>
        private bool IsQuantityOperator(IMethodSymbol? method)
        {
            return method is { MethodKind: MethodKind.UserDefinedOperator } && IsQuantityFunction(method);
        }

        /// <summary>
        ///     Decides whether a user-defined operator or conversion follows the quantity rules of a method call.
        /// </summary>
        /// <remarks>
        ///     The method is a function with its own signature when this compilation declares it or when a quantity
        ///     attribute marks its return or a parameter. A conversion that is not a function, such as those of
        ///     <c>Half</c>, <c>Int128</c>, and <c>BigInteger</c>, only changes the representation. It keeps the
        ///     quantity of the operand, like a cast to <c>float</c>.
        /// </remarks>
        private bool IsQuantityFunction(IMethodSymbol method)
        {
            if (_quantityFunctions.TryGetValue(method, out var cached))
                return cached;

            var result = ComputeIsQuantityFunction(method);
            _quantityFunctions[method] = result;
            return result;
        }

        private bool ComputeIsQuantityFunction(IMethodSymbol method)
        {
            if (IsDeclaredInSource(method) || GetMethodReturnQuantity(method).IsKnown)
                return true;

            foreach (var parameter in method.Parameters)
            {
                if (GetSymbolQuantity(parameter).IsKnown)
                    return true;
            }

            return false;
        }

        /// <summary>
        ///     Returns the shadow of the type that declares an operator, aligned from the first operand that has it.
        /// </summary>
        /// <param name="method">The operator.</param>
        /// <param name="operands">The operands that the call passes, in parameter order.</param>
        /// <remarks>
        ///     <c>Vec&lt;Metre&gt; + Vec&lt;Second&gt;</c> calls <c>operator +(Vec&lt;T&gt;, Vec&lt;T&gt;)</c>. The
        ///     left operand fixes <c>T</c> as a length, and the right operand then fails the parameter check. The
        ///     result is <see cref="Shadow.Opaque" /> when the declaring type is not generic or no operand has it.
        /// </remarks>
        private Shadow OperatorReceiver(IMethodSymbol method, IReadOnlyList<IOperation> operands)
        {
            if (method.ContainingType is not { } container || !ReadsReceiver(method))
                return Shadow.Opaque;

            foreach (var operand in operands)
            {
                var shadow = ShadowOf(operand);
                if (shadow.Kind != ShadowKind.Named)
                    continue;

                var aligned = AsDefinition(shadow, container.OriginalDefinition);
                if (aligned.Kind == ShadowKind.Named)
                    return aligned;
            }

            return Shadow.Opaque;
        }

        // The result of a user-defined binary or unary operator: its return, as seen through the receiver.
        private Shadow OperatorResultShadow(IMethodSymbol method, IReadOnlyList<IOperation> operands)
        {
            return DeclaredMemberShadow(OperatorReceiver(method, operands), method);
        }

        /// <summary>
        ///     Reports QNT003 for each operand that does not match the shadow of its operator parameter.
        /// </summary>
        /// <param name="context">The analysis context.</param>
        /// <param name="method">The operator.</param>
        /// <param name="operands">The operands that the call passes, in parameter order.</param>
        /// <remarks>
        ///     The call follows the argument rule, so an operand with no quantity fails a parameter with one. A parameter
        ///     with no quantity accepts anything.
        /// </remarks>
        private void CheckOperatorOperands(
            OperationAnalysisContext context, IMethodSymbol method, IReadOnlyList<IOperation> operands)
        {
            var receiver = OperatorReceiver(method, operands);
            var count = Math.Min(method.Parameters.Length, operands.Count);
            for (var i = 0; i < count; i++)
                CheckOperatorOperand(context, receiver, method.Parameters[i], operands[i]);
        }

        private void CheckOperatorOperand(
            OperationAnalysisContext context, Shadow receiver, IParameterSymbol parameter, IOperation operand)
        {
            var target = DeclaredMemberShadow(receiver, parameter);
            if (target.IsUnconstrained)
                return;

            Compare(
                context,
                target,
                ValueShadow(operand),
                FlowPosition.Argument,
                operand,
                operand.Syntax,
                parameter.Name);
        }

        internal void AnalyzeUnary(OperationAnalysisContext context)
        {
            var operation = (IUnaryOperation)context.Operation;
            if (IsQuantityOperator(operation.OperatorMethod))
                CheckOperatorOperands(context, operation.OperatorMethod!, new[] { operation.Operand });
        }

        /// <summary>
        ///     Checks the operands of a compound assignment that calls a user-defined operator.
        /// </summary>
        /// <returns><see langword="true" /> when the assignment calls such an operator.</returns>
        /// <remarks>
        ///     <c>v += w</c> through a static <c>operator +</c> passes both sides as arguments. A C# 14 instance
        ///     operator <c>void operator +=(V other)</c> receives the target as <c>this</c>, so only the value is an
        ///     argument and the target aligns the receiver.
        /// </remarks>
        private bool AnalyzeOperatorAssignment(OperationAnalysisContext context, ICompoundAssignmentOperation operation)
        {
            if (!IsQuantityOperator(operation.OperatorMethod))
                return false;

            var method = operation.OperatorMethod!;
            if (method.IsStatic)
            {
                CheckOperatorOperands(context, method, new[] { operation.Target, operation.Value });
                return true;
            }

            var receiver = OperatorReceiver(method, new[] { operation.Target });
            if (method.Parameters.Length == 1)
                CheckOperatorOperand(context, receiver, method.Parameters[0], operation.Value);

            return true;
        }

        /// <summary>
        ///     Reports QNT001 for each position of a tuple comparison whose two quantities differ.
        /// </summary>
        /// <remarks>
        ///     <c>(length, time) == (time, length)</c> compares the elements pairwise, so a tuple literal and a
        ///     tuple value take the same path. The report points at the whole comparison, because the two elements are
        ///     not one syntax node. Each mismatched position reports once. A pair with an unknown quantity passes.
        /// </remarks>
        internal void AnalyzeTupleBinary(OperationAnalysisContext context)
        {
            var operation = (ITupleBinaryOperation)context.Operation;
            var text = operation.OperatorKind == BinaryOperatorKind.NotEquals ? "!=" : "==";
            CompareTuplePositions(
                context, operation, text, InferredShadow(operation.LeftOperand), InferredShadow(operation.RightOperand));
        }

        private void CompareTuplePositions(
            OperationAnalysisContext context, ITupleBinaryOperation operation, string text, Shadow left, Shadow right)
        {
            if (left.IsTuple && right.IsTuple)
            {
                if (left.Children.Length != right.Children.Length)
                    return;

                for (var i = 0; i < left.Children.Length; i++)
                    CompareTuplePositions(context, operation, text, left.Children[i], right.Children[i]);

                return;
            }

            if (left.Kind != ShadowKind.Leaf || right.Kind != ShadowKind.Leaf ||
                !AreIncompatible(left.Quantity, right.Quantity))
                return;

            context.ReportDiagnostic(
                Diagnostic.Create(
                    Diagnostics.IncompatibleOperands,
                    operation.Syntax.GetLocation(),
                    text,
                    Text(left.Quantity),
                    Text(right.Quantity),
                    Difference(left.Quantity, right.Quantity, OperandFactor)));
        }
    }
}
