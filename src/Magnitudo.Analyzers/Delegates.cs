using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Magnitudo.Analyzers;

public sealed partial class DimensionalAnalysisAnalyzer
{
    internal sealed partial class QuantityAnalysis
    {
        // Caches the shadow of each untyped lambda parameter, including the common opaque answer. Each reference to
        // the parameter would otherwise repeat the syntax walk and the semantic queries. Two threads can compute the
        // same entry, and both get the same answer.
        private readonly ConcurrentDictionary<IParameterSymbol, Shadow> _lambdaParameters =
            new(SymbolEqualityComparer.Default);

        /// <summary>
        ///     Returns the shadow of a parameter reference: the written type, or the type that the target delegate
        ///     gives an untyped lambda parameter.
        /// </summary>
        private Shadow ParameterShadow(IParameterSymbol parameter)
        {
            var declared = GetSyntaxShadow(parameter);
            if (declared.Kind != ShadowKind.Opaque)
                return declared;

            return parameter.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction }
                ? LambdaParameterShadow(parameter)
                : Shadow.Opaque;
        }

        /// <summary>
        ///     Returns the shadow of an untyped lambda parameter, read from the delegate that the lambda converts to.
        /// </summary>
        /// <param name="parameter">A parameter of an anonymous function.</param>
        /// <returns>
        ///     The matching parameter of the <c>Invoke</c> method of the target delegate, as seen through the target
        ///     shadow. <c>Func&lt;Metre, Second&gt; f = m =&gt; ...</c> gives <c>m</c> the shadow of
        ///     <c>Metre</c>. The result is <see cref="Shadow.Opaque" /> when the lambda has no target that the
        ///     analyzer can name, such as a <c>var</c> declaration.
        /// </returns>
        /// <remarks>
        ///     The target comes from <see cref="TargetShadow(IOperation)" />, so a lambda
        ///     in an argument, a return, an event handler, a conditional branch, or another lambda gets its parameters.
        /// </remarks>
        private Shadow LambdaParameterShadow(IParameterSymbol parameter)
        {
            return ReadGuarded(
                _lambdaParameters, parameter, static (analysis, symbol) => analysis.ReadLambdaParameter(symbol));
        }

        private Shadow ReadLambdaParameter(IParameterSymbol parameter)
        {
            foreach (var lambda in FindParameterLambdas(parameter))
            {
                if (lambda.Parent is not { } creation || ConvertedDelegate(creation) is not { } delegateType ||
                    delegateType.DelegateInvokeMethod is not { } invoke ||
                    parameter.Ordinal >= invoke.OriginalDefinition.Parameters.Length)
                    continue;

                var target = DelegateTargetShadow(creation);
                if (target.Kind == ShadowKind.Opaque)
                    continue;

                var shadow = DelegateInvokeShadow(target, delegateType, false, parameter.Ordinal);
                var invokeParameter = invoke.OriginalDefinition.Parameters[parameter.Ordinal];
                shadow = OverlayDeclared(shadow, invokeParameter);

                if (shadow.Kind is not (ShadowKind.Opaque or ShadowKind.TypeParameter))
                    return shadow;
            }

            return Shadow.Opaque;
        }

        // The lambda that declares a parameter. An untyped parameter names its lambda in syntax.
        private IEnumerable<IAnonymousFunctionOperation> FindParameterLambdas(IParameterSymbol parameter)
        {
            foreach (var declaration in SourceDeclarations(parameter))
            {
                if (declaration is not ParameterSyntax { Type: null } syntax ||
                    syntax.Ancestors().OfType<LambdaExpressionSyntax>().FirstOrDefault() is not { } lambdaSyntax)
                    continue;

                if (GetSemanticModel(syntax).GetOperation(lambdaSyntax) is IAnonymousFunctionOperation lambda)
                    yield return lambda;
            }
        }

        /// <summary>
        ///     Finds the shadow of the delegate that a lambda or method group converts to.
        /// </summary>
        /// <param name="creation">The delegate conversion of the lambda or method group.</param>
        /// <returns>
        ///     The type of <c>new Func&lt;Metre&gt;(Method)</c> as written, or the shadow of the slot that receives
        ///     the delegate. A slot that the analyzer cannot name gives <see cref="Shadow.Opaque" />.
        /// </returns>
        private Shadow DelegateTargetShadow(IOperation creation)
        {
            return creation.Syntax is ObjectCreationExpressionSyntax { Type: { } written }
                ? ReadType(written, creation.Type)
                : TargetShadow(creation);
        }

        /// <summary>
        ///     Returns the delegate type that a lambda or method group converts to.
        /// </summary>
        /// <param name="conversion">The delegate creation of a lambda or method group.</param>
        /// <returns>
        ///     The delegate type, or <see langword="null" /> when the operation is not a delegate creation.
        /// </returns>
        private static INamedTypeSymbol? ConvertedDelegate(IOperation conversion)
        {
            return conversion is IDelegateCreationOperation
            {
                Type: INamedTypeSymbol { DelegateInvokeMethod: not null } delegateType
            }
                ? delegateType
                : null;
        }

        /// <summary>
        ///     Decides whether the declaration of the slot that receives a delegate writes a type.
        /// </summary>
        /// <remarks>
        ///     A written delegate type keeps its plain leaves, because they claim that a unit is dropped. A slot that
        ///     the analyzer derived from a type it did not read, such as a return value or a metadata parameter, gives
        ///     no such claim.
        /// </remarks>
        private bool IsWrittenDelegateSlot(IDelegateCreationOperation creation)
        {
            if (creation.Syntax is ObjectCreationExpressionSyntax { Type: not null })
                return true;

            IOperation? current = creation.Parent;
            while (current is IParenthesizedOperation)
                current = current.Parent;

            ISymbol? symbol = current switch
            {
                IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator } => declarator.Symbol,
                IFieldInitializerOperation { InitializedFields.Length: 1 } field => field.InitializedFields[0],
                IPropertyInitializerOperation { InitializedProperties.Length: 1 } property =>
                    property.InitializedProperties[0],
                ISimpleAssignmentOperation { Target: { } assigned } => assigned switch
                {
                    IFieldReferenceOperation field => field.Field,
                    IPropertyReferenceOperation { Property.IsIndexer: false } property => property.Property,
                    ILocalReferenceOperation local => local.Local,
                    IParameterReferenceOperation parameter => parameter.Parameter,
                    _ => null
                },
                IArgumentOperation { Parameter: { } parameter } => parameter.OriginalDefinition,
                _ => null
            };

            if (symbol is null)
                return false;

            return GetWrittenType(symbol) is not null;
        }

        // A lambda or method group fills a slot with its own checks, so the whole delegate is not a value to compare.
        private static bool IsDelegateLiteral(IOperation? operation)
        {
            return SkipImplicit(operation) is IDelegateCreationOperation or IAnonymousFunctionOperation
                or IMethodReferenceOperation;
        }
    }
}
