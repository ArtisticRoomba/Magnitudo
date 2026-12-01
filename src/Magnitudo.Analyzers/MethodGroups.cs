using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Magnitudo.Analyzers;

public sealed partial class DimensionalAnalysisAnalyzer
{
    internal sealed partial class QuantityAnalysis
    {
        /// <summary>
        ///     Checks a method group that converts to a delegate, such as <c>Measure m = GetTime;</c> for
        ///     <c>delegate Metre Measure();</c>.
        /// </summary>
        /// <remarks>
        ///     The delegate side comes from the written target type, or from the slot that receives the delegate.
        ///     A slot the analyzer derived from a type it did not read, such as a <c>var</c> local, gives no plain
        ///     leaves, because they are no claim. The return is a value edge. A known method return that conflicts
        ///     with a known delegate return, or with a plain numeric one, reports the method-group form of QNT004
        ///     on the method group. A parameter needs both sides known and reports the method-group form of QNT003.
        ///     A lambda reports QNT004 on its returned expression, and a method group has no such expression.
        /// </remarks>
        internal void AnalyzeDelegateCreation(OperationAnalysisContext context)
        {
            var creation = (IDelegateCreationOperation)context.Operation;
            if (creation.Target is not IMethodReferenceOperation reference ||
                creation.Type is not INamedTypeSymbol { DelegateInvokeMethod: { } invoke } delegateType)
                return;

            // A written delegate type keeps its plain leaves. Any other slot gives no claim about a dropped unit.
            var target = DelegateTargetShadow(creation, false);
            if (!IsWrittenDelegateSlot(creation))
                target = DropPlain(DeclaredOrStructure(target, delegateType));

            var returnTarget = OverlayDeclared(
                DelegateInvokeShadow(target, delegateType, true), invoke, invoke.ReturnType);

            var parameterTargets = ImmutableArray.CreateBuilder<Shadow>(invoke.Parameters.Length);
            for (var i = 0; i < invoke.Parameters.Length; i++)
            {
                var parameter = invoke.Parameters[i];
                parameterTargets.Add(
                    OverlayDeclared(DelegateInvokeShadow(target, delegateType, false, i), parameter, parameter.Type));
            }

            CheckMethodGroup(context, reference, returnTarget, parameterTargets.MoveToImmutable(), invoke.Parameters);
        }

        private void CheckMethodGroup(
            OperationAnalysisContext context, IMethodReferenceOperation reference, Shadow returnTarget,
            ImmutableArray<Shadow> parameterTargets, ImmutableArray<IParameterSymbol> targetParameters)
        {
            var method = reference.Method;
            var receiver = MethodReceiver(reference.Instance, reference.Syntax, method);

            var typeArguments = WrittenMethodTypeArguments(reference.Syntax, method);
            var actualReturn = OverlayDeclared(
                MemberShadow(receiver, method, typeArguments), method, method.ReturnType);

            Compare(
                context,
                returnTarget,
                actualReturn,
                FlowPosition.MethodGroupReturn,
                reference,
                reference.Syntax);

            if (method.Parameters.Length != parameterTargets.Length)
                return;

            for (var i = 0; i < method.Parameters.Length; i++)
            {
                var parameter = method.Parameters[i];
                if (parameter.RefKind != RefKind.None ||
                    !targetParameters.IsDefaultOrEmpty && targetParameters[i].RefKind != RefKind.None)
                    continue;

                // The delegate supplies the argument, so the method parameter is the target.
                var expected = OverlayDeclared(
                    MemberShadow(receiver, parameter, typeArguments), parameter, parameter.Type);

                Compare(
                    context,
                    expected,
                    parameterTargets[i],
                    FlowPosition.MethodGroupArgument,
                    reference,
                    reference.Syntax,
                    parameter.Name);
            }
        }
    }
}
