using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Magnitudo.Analyzers;

public sealed partial class DimensionalAnalysisAnalyzer
{
    internal sealed partial class QuantityAnalysis
    {
        internal void AnalyzeAssignment(OperationAnalysisContext context)
        {
            var operation = (IAssignmentOperation)context.Operation;
            if (operation.Target is IDiscardOperation)
                return;

            Compare(
                context,
                ValueShadow(operation.Target),
                ValueShadow(operation.Value),
                FlowPosition.Assignment,
                operation.Value,
                operation.Syntax);
        }

        internal void AnalyzeVariable(OperationAnalysisContext context)
        {
            var operation = (IVariableDeclaratorOperation)context.Operation;
            if (operation.Initializer is null)
                return;

            ReportInitializerIfNeeded(context, operation.Symbol, operation.Initializer.Value);
        }

        internal void AnalyzeFieldInitializer(OperationAnalysisContext context)
        {
            var operation = (IFieldInitializerOperation)context.Operation;
            foreach (var field in operation.InitializedFields)
                ReportInitializerIfNeeded(context, field, operation.Value);
        }

        internal void AnalyzePropertyInitializer(OperationAnalysisContext context)
        {
            var operation = (IPropertyInitializerOperation)context.Operation;
            foreach (var property in operation.InitializedProperties)
                ReportInitializerIfNeeded(context, property, operation.Value);
        }

        private void ReportInitializerIfNeeded(OperationAnalysisContext context, ISymbol symbol, IOperation initializer)
        {
            Compare(
                context,
                DeclaredShadow(symbol),
                ValueShadow(initializer),
                FlowPosition.Assignment,
                initializer,
                initializer.Syntax);
        }

        internal void AnalyzeArgument(OperationAnalysisContext context)
        {
            var operation = (IArgumentOperation)context.Operation;
            if (operation.Parameter is null)
                return;

            // In the expanded form `Sum(a, b)` of a `params Metre[]` parameter, the compiler wraps the arguments in an
            // implicit array. Each value is checked like a scalar argument.
            if (operation.ArgumentKind == ArgumentKind.ParamArray &&
                operation.Value is IArrayCreationOperation { Initializer: { } initializer })
            {
                AnalyzeParamsValues(context, operation, initializer.ElementValues);
                return;
            }

            // A C# 13 `params ReadOnlySpan<Metre>` or `params List<Metre>` wraps the values in an implicit
            // collection expression. Its children are the values.
            if ((int)operation.ArgumentKind == ParamCollectionArgumentKind &&
                (int)operation.Value.Kind == CollectionExpressionKind)
            {
                AnalyzeParamsValues(context, operation, operation.Value.Children);
                return;
            }

            var target = ParameterTarget(operation);
            var parameter = operation.Parameter;
            if (parameter.RefKind is RefKind.Out or RefKind.Ref &&
                !(target.Kind == ShadowKind.Array || target.Kind == ShadowKind.Named && !target.IsTuple))
            {
                AnalyzeReferenceArgument(context, operation);
                return;
            }

            // A plain or unknown parameter accepts any quantity, and a structured one needs a value to compare.
            if (parameter.RefKind is not (RefKind.Out or RefKind.Ref) && target.IsUnconstrained)
                return;

            // The comparison is symmetric below the root, so `out` and `ref` collections need no separate case.
            if (operation.Value is IDiscardOperation)
                return;

            Compare(
                context,
                target,
                ValueShadow(operation.Value),
                FlowPosition.Argument,
                operation.Value,
                operation.Value.Syntax,
                parameter.Name);
        }

        /// <summary>
        ///     Checks an <c>out</c> or <c>ref</c> argument whose parameter is not a structured type.
        /// </summary>
        /// <remarks>
        ///     Data flows from an <c>out</c> parameter to the argument, so the caller's variable is the target and
        ///     the quantity of the parameter is the value. A <c>ref</c> argument follows the argument rule. An
        ///     unannotated <c>ref</c> parameter accepts anything, so <c>Swap&lt;T&gt;(ref T, ref T)</c> works.
        /// </remarks>
        private void AnalyzeReferenceArgument(OperationAnalysisContext context, IArgumentOperation operation)
        {
            var parameter = operation.Parameter!;
            var declared = GetSymbolQuantity(parameter);
            if (!declared.IsKnown)
                declared = LeafQuantity(GetProjectedParameterShadow(operation), null);

            var isOut = parameter.RefKind == RefKind.Out;
            if (isOut && operation.Value is IDiscardOperation)
                return;

            var actual = Infer(operation.Value);
            if (isOut ? !IsIncompatibleAssignment(actual, declared) : !IsIncompatibleArgument(declared, actual))
                return;

            context.ReportDiagnostic(
                Diagnostic.Create(
                    Diagnostics.IncompatibleArgument,
                    operation.Value.Syntax.GetLocation(),
                    Text(actual),
                    parameter.Name,
                    Text(declared),
                    Difference(declared, actual, ValueFactor)));
        }

        /// <summary>
        ///     Checks each value of the expanded form of a <c>params</c> parameter against its element quantity.
        /// </summary>
        /// <remarks>
        ///     An unknown value is QNT003, as for a scalar parameter. Passing a whole array or collection uses the
        ///     collection rule instead, because the compiler then builds nothing implicit. The values come from the
        ///     implicit array or the implicit collection expression of the call.
        /// </remarks>
        private void AnalyzeParamsValues(
            OperationAnalysisContext context, IArgumentOperation argument, IEnumerable<IOperation> values)
        {
            var parameter = argument.Parameter!;
            var declared = GetParameterElementQuantity(argument);
            if (!declared.IsKnown)
                return;

            foreach (var value in values)
            {
                if ((int)value.Kind == SpreadKind)
                    continue;

                var actual = Infer(value);
                if (!IsIncompatibleArgument(declared, actual))
                    continue;

                context.ReportDiagnostic(
                    Diagnostic.Create(
                        Diagnostics.IncompatibleArgument,
                        value.Syntax.GetLocation(),
                        actual.IsKnown ? null : AliasProperties("ParameterAliases", declared),
                        Text(actual),
                        parameter.Name,
                        Text(declared),
                        Difference(declared, actual, ValueFactor)));
            }
        }

        /// <summary>
        ///     Reads the element quantity of the parameter that an argument binds to, projecting through the receiver
        ///     when the parameter declares none.
        /// </summary>
        private QuantityValue GetParameterElementQuantity(IArgumentOperation argument)
        {
            var declared = GetSymbolElementQuantity(argument.Parameter!);
            return declared.IsKnown
                ? declared
                : LeafQuantity(LegacyElementOf(GetProjectedParameterShadow(argument)), null);
        }

        /// <summary>
        ///     Reports QNT003 when the receiver of a C# 14 extension block member differs from the block parameter.
        /// </summary>
        /// <remarks>
        ///     <c>extension(Metre x) { public Metre Plus(Metre y) =&gt; x + y; }</c> called as <c>time.Plus(length)</c>
        ///     has no argument for <c>x</c>, so the receiver is the instance of the call. The receiver follows the
        ///     argument rule against the parameter of the block, projected through the receiver. A generic block binds
        ///     its type parameters from the receiver, so it never conflicts with it.
        /// </remarks>
        internal void AnalyzeExtensionReceiver(OperationAnalysisContext context)
        {
            var (instance, member) = context.Operation switch
            {
                IInvocationOperation invocation => (invocation.Instance, (ISymbol)invocation.TargetMethod),
                IPropertyReferenceOperation property => (property.Instance, property.Property),
                _ => (null, null!)
            };

            if (instance is null || member.IsStatic || member.ContainingType is not { } block ||
                !IsExtensionBlock(block) || ExtensionParameterOf(block.OriginalDefinition) is not { } parameter)
                return;

            var definition = parameter.OriginalDefinition;
            var value = ValueShadow(instance);
            var target = OverlayDeclared(DeclaredOrStructure(MemberShadow(value, definition), definition.Type), definition);

            if (target.IsUnconstrained)
                return;

            Compare(
                context,
                target,
                value,
                FlowPosition.Argument,
                instance,
                instance.Syntax,
                definition.Name);
        }

        /// <summary>
        ///     Returns the shadow of the parameter that an argument binds to, as seen through the receiver of the call.
        /// </summary>
        /// <remarks>
        ///     A call on <c>List&lt;Metre&gt;</c> gives <c>Add(T item)</c> the shadow <c>Metre</c>. A constructor
        ///     reads the type of the object creation. A method type parameter reads the type arguments that the call
        ///     writes. The result is <see cref="Shadow.Opaque" /> for any other owner.
        /// </remarks>
        private Shadow GetProjectedParameterShadow(IArgumentOperation argument)
        {
            if (argument.Parameter is not { } parameter)
                return Shadow.Opaque;

            switch (argument.Parent)
            {
                case IInvocationOperation invocation:
                {
                    return MemberShadow(
                        CallReceiver(invocation),
                        parameter,
                        WrittenMethodTypeArguments(invocation.Syntax, invocation.TargetMethod));
                }
                case IObjectCreationOperation creation:
                    return MemberShadow(ReadsReceiver(parameter) ? ShadowOf(creation) : Shadow.Opaque, parameter);
                case IPropertyReferenceOperation { Property.IsIndexer: true } indexer:
                    return MemberShadow(
                        ReadsReceiver(parameter) ? ShadowOf(indexer.Instance) : Shadow.Opaque, parameter);
                default:
                    return Shadow.Opaque;
            }
        }

        internal void AnalyzeReturn(OperationAnalysisContext context)
        {
            var operation = (IReturnOperation)context.Operation;
            if (operation.ReturnedValue is null)
                return;

            Compare(
                context,
                ReturnTarget(operation, context.ContainingSymbol as IMethodSymbol),
                ValueShadow(operation.ReturnedValue),
                FlowPosition.Return,
                operation.ReturnedValue,
                operation.ReturnedValue.Syntax);
        }

        /// <summary>
        ///     Returns the shadow of the value that a <c>return</c> statement sends to its caller.
        /// </summary>
        /// <param name="operation">The <c>return</c> statement.</param>
        /// <param name="fallback">The member that contains the statement, when no inner function does.</param>
        /// <returns>
        ///     The shadow, or <see cref="Shadow.Opaque" /> when there is no function or a lambda has no known root.
        /// </returns>
        private Shadow ReturnTarget(IReturnOperation operation, IMethodSymbol? fallback)
        {
            // ContainingSymbol is the enclosing member. A return inside a lambda or local function belongs
            // to that inner function, so the code looks for it first.
            var function = GetEnclosingFunction(operation, out bool isLambda) ?? fallback;
            if (function is null)
                return Shadow.Opaque;

            if (isLambda)
            {
                // A lambda that declares no quantity takes its return type from its delegate type. A source delegate
                // keeps the alias in its declaration. A generic delegate such as `Func<Metre>` keeps it in the type
                // argument of the shadow that the target gives.
                var declared = GetReturnStatementQuantity(function);
                var target = LambdaReturnTarget(operation, function);
                if (function.IsAsync)
                    target = AwaitedShadow(target);

                if (target.Kind == ShadowKind.Leaf && !declared.IsKnown && !target.Quantity.IsKnown)
                    return Shadow.Opaque;

                return Overlay(
                    target,
                    declared,
                    IsCollectionType(target.Type) ? GetSymbolElementQuantity(function) : QuantityValue.Unknown);
            }

            // In an async method, `return x;` produces the T of Task<T>, not the task itself.
            return function.IsAsync
                ? Overlay(AwaitedShadow(DeclaredShadow(function)), GetAwaitedQuantity(function), QuantityValue.Unknown)
                : DeclaredShadow(function);
        }

        /// <summary>
        ///     Returns the shadow of the return value of the delegate that a lambda converts to.
        /// </summary>
        /// <remarks>
        ///     An explicit return type of the lambda wins. Otherwise the delegate comes from the slot that receives the
        ///     lambda, see <see cref="TargetShadow(IOperation)" />. A slot that the
        ///     analyzer cannot name gives the structure of the delegate type without tuples. The quantity that a source
        ///     delegate declares for its return is added to the root. A lambda that is not converted to a delegate, such
        ///     as an expression tree, gives <see cref="Shadow.Opaque" />.
        /// </remarks>
        private Shadow LambdaReturnTarget(IOperation operation, IMethodSymbol function)
        {
            var written = GetSyntaxShadow(function);
            if (written.Kind != ShadowKind.Opaque)
                return written;

            for (var parent = operation.Parent; parent is not null; parent = parent.Parent)
            {
                if (parent is not IAnonymousFunctionOperation)
                    continue;

                if (parent.Parent is not { } creation || ConvertedDelegate(creation) is not { } delegateType ||
                    delegateType.DelegateInvokeMethod is not { } invoke)
                    return Shadow.Opaque;

                var target = DelegateTargetShadow(creation);
                var delegateShadow = target.Kind == ShadowKind.Opaque ? SkipTuples(FromSymbol(delegateType)) : target;
                var returnShadow = DelegateInvokeShadow(delegateShadow, delegateType, true);
                return OverlayDeclared(returnShadow, invoke, invoke.ReturnType);
            }

            return Shadow.Opaque;
        }

        /// <summary>
        ///     Projects a task-like shadow through <c>GetAwaiter()</c> and <c>GetResult()</c> to the awaited result.
        /// </summary>
        /// <returns>The shadow of the result, or <see cref="Shadow.Opaque" /> when the type has no such methods.</returns>
        private Shadow AwaitedShadow(Shadow awaitable)
        {
            if (awaitable.Type is not { } type || FindAwaitMethod(type, "GetAwaiter") is not { } getAwaiter)
                return Shadow.Opaque;

            var awaiter = MemberShadow(awaitable, getAwaiter);
            if (awaiter.Type is not { } awaiterType || FindAwaitMethod(awaiterType, "GetResult") is not { } getResult)
                return Shadow.Opaque;

            return MemberShadow(awaiter, getResult);
        }

        private static IMethodSymbol? FindAwaitMethod(ITypeSymbol type, string name)
        {
            for (ITypeSymbol? current = type; current is not null; current = current.BaseType)
            {
                foreach (var member in current.GetMembers(name))
                {
                    if (member is IMethodSymbol { IsStatic: false, Parameters.Length: 0 } method)
                        return method;
                }
            }

            return null;
        }

        /// <summary>
        ///     Reports QNT002 for the loop variable of a <c>foreach</c> that names a type.
        /// </summary>
        /// <remarks>
        ///     A <c>var</c> loop variable takes the element quantity and is never wrong. A loop variable of a
        ///     deconstructing <c>foreach</c> has no quantity.
        /// </remarks>
        internal void AnalyzeForEach(OperationAnalysisContext context)
        {
            if (context.Operation is IForEachLoopOperation { Syntax: ForEachVariableStatementSyntax variableSyntax })
            {
                AnalyzeDeconstruction(context, variableSyntax);
                return;
            }

            if (context.Operation is not IForEachLoopOperation { Syntax: ForEachStatementSyntax syntax } loop ||
                IsVarType(syntax.Type))
                return;

            var target = GetTypeSyntaxQuantity(syntax.Type);

            // A `float` loop variable drops the unit. Other types, such as `object`, are not a quantity claim.
            if (!target.IsKnown && !IsNumeric(loop.Locals.FirstOrDefault()?.Type))
                return;

            var elementType = GetSemanticModel(syntax).GetForEachStatementInfo(syntax).ElementType;
            var value = LeafQuantity(ForEachElementShadow(loop.Collection), elementType);
            if (!IsIncompatibleAssignment(target, value))
                return;

            context.ReportDiagnostic(
                Diagnostic.Create(
                    Diagnostics.IncompatibleAssignment,
                    syntax.Type.GetLocation(),
                    Text(value),
                    Text(target),
                    Difference(target, value, ValueFactor)));
        }

        /// <summary>
        ///     Reports QNT004 when a <c>yield return</c> value differs from the element quantity of the iterator.
        /// </summary>
        /// <remarks>
        ///     The element quantity comes from the alias in <c>IEnumerable&lt;Metre&gt;</c>,
        ///     <c>IEnumerator&lt;Metre&gt;</c>, or <c>IAsyncEnumerable&lt;Metre&gt;</c>, or from
        ///     <c>[return: ElementQuantity]</c>. The report has no code fix, because changing the return type would
        ///     not fix the value.
        /// </remarks>
        internal void AnalyzeYieldReturn(OperationAnalysisContext context)
        {
            var operation = (IReturnOperation)context.Operation;
            if (operation.ReturnedValue is null)
                return;

            Compare(
                context,
                YieldTarget(operation, context.ContainingSymbol as IMethodSymbol),
                ValueShadow(operation.ReturnedValue),
                FlowPosition.Return,
                operation.ReturnedValue,
                operation.ReturnedValue.Syntax,
                fixable: false);
        }

        /// <summary>
        ///     Returns the shadow of one element of the iterator that a <c>yield return</c> statement feeds.
        /// </summary>
        private Shadow YieldTarget(IReturnOperation operation, IMethodSymbol? fallback)
        {
            var function = GetEnclosingFunction(operation, out _) ?? fallback;
            if (function is null)
                return Shadow.Opaque;

            // A getter reads the element quantity of its property. Any iterator type but IEnumerable<T> falls back to
            // the element that LegacyElementOf picks, such as the T of IEnumerator<T>.
            var iterator = DeclaredShadow(function);
            var target = ElementOf(iterator);
            if (target.Kind == ShadowKind.Opaque)
                target = LegacyElementOf(iterator);

            var expected = function.MethodKind == MethodKind.PropertyGet && function.AssociatedSymbol is { } property
                ? GetSymbolElementQuantity(property)
                : GetSymbolElementQuantity(function);

            return Overlay(target, expected, QuantityValue.Unknown);
        }

        private static IMethodSymbol? GetEnclosingFunction(IOperation operation, out bool isLambda)
        {
            for (var parent = operation.Parent; parent is not null; parent = parent.Parent)
            {
                switch (parent)
                {
                    case IAnonymousFunctionOperation lambda:
                        isLambda = true;
                        return lambda.Symbol;
                    case ILocalFunctionOperation localFunction:
                        isLambda = false;
                        return localFunction.Symbol;
                }
            }

            isLambda = false;
            return null;
        }
    }
}
