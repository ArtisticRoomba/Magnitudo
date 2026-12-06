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

        private static readonly string[] ExpressionsNamespace = { "System", "Linq", "Expressions" };

        /// <summary>
        ///     Returns the shadow of a parameter reference: the written type, or the type that the target delegate
        ///     gives an untyped lambda parameter.
        /// </summary>
        private Shadow ParameterShadow(IParameterSymbol parameter)
        {
            var declared = GetSyntaxShadow(parameter);
            if (declared.Kind != ShadowKind.Opaque)
                return declared;

            if (AccessorProperty(parameter) is { } accessor)
                return GetSyntaxShadow(accessor);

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

                var target = DelegateTargetShadow(creation, readsParameters: true);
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

        // The lambda that declares a parameter. An untyped parameter names its lambda in syntax. The compiler declares
        // the parameter of a query clause, such as the `x` of `from x in xs select x`, so the search starts at the
        // outermost query that contains the lambda.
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

            if (!parameter.DeclaringSyntaxReferences.IsEmpty ||
                parameter.ContainingSymbol is not IMethodSymbol { MethodKind: MethodKind.AnonymousFunction } owner)
                yield break;

            foreach (var syntax in SourceDeclarations(owner))
            {
                var query = syntax.AncestorsAndSelf().OfType<QueryExpressionSyntax>().LastOrDefault();
                if (query is null || GetSemanticModel(syntax).GetOperation(query) is not { } root)
                    continue;

                var found = root.DescendantsAndSelf()
                    .OfType<IAnonymousFunctionOperation>()
                    .FirstOrDefault(function => SymbolEqualityComparer.Default.Equals(function.Symbol, owner));

                if (found is not null)
                    yield return found;
            }
        }

        /// <summary>
        ///     Finds the shadow of the delegate that a lambda or method group converts to.
        /// </summary>
        /// <param name="creation">The delegate conversion of the lambda or method group.</param>
        /// <param name="useInferred">
        ///     <see langword="true" /> to project the parameter of a generic call with the type arguments that the other
        ///     arguments infer. A check of a method group passes <see langword="false" />, because an inferred type
        ///     argument writes no alias.
        /// </param>
        /// <param name="readsParameters">
        ///     <see langword="true" /> when the caller reads a parameter of the lambda. The projection then also holds
        ///     what the delegates before the lambda bind. A caller that checks the return keeps this off, because the
        ///     return of an earlier delegate would otherwise become the expected return of this one.
        /// </param>
        /// <returns>
        ///     The type of <c>new Func&lt;Metre&gt;(Method)</c> as written, or the shadow of the slot that receives
        ///     the delegate. A slot that the analyzer cannot name gives <see cref="Shadow.Opaque" />.
        /// </returns>
        private Shadow DelegateTargetShadow(
            IOperation creation, bool useInferred = true, bool readsParameters = false)
        {
            if (creation.Syntax is ObjectCreationExpressionSyntax { Type: { } written })
                return ReadType(written, creation.Type);

            if (useInferred && InferredDelegateTarget(creation, readsParameters) is { Kind: not ShadowKind.Opaque } inferred)
                return inferred;

            return UnwrapExpressionTree(TargetShadow(creation));
        }

        /// <summary>
        ///     Returns the delegate type of an expression tree type, or <see langword="null" /> for any other type.
        /// </summary>
        /// <remarks>
        ///     A lambda converts to <c>Expression&lt;TDelegate&gt;</c> with the same parameters and return as
        ///     <c>TDelegate</c>, so the analyzer reads the tree as its delegate.
        /// </remarks>
        private static INamedTypeSymbol? ExpressionTreeDelegate(ITypeSymbol? type)
        {
            return type is INamedTypeSymbol { Name: "Expression", Arity: 1 } tree &&
                   tree.TypeArguments[0] is INamedTypeSymbol { TypeKind: TypeKind.Delegate } delegateType &&
                   LaneVectors.IsInNamespace(tree.ContainingNamespace, ExpressionsNamespace)
                ? delegateType
                : null;
        }

        // The shadow of the delegate that an `Expression<TDelegate>` slot holds. Any other shadow is unchanged.
        private static Shadow UnwrapExpressionTree(Shadow shadow)
        {
            return shadow is { Kind: ShadowKind.Named, Children.Length: 1 } && ExpressionTreeDelegate(shadow.Type) is not null
                ? shadow.Children[0]
                : shadow;
        }

        /// <summary>
        ///     Returns the delegate type that a lambda or method group converts to.
        /// </summary>
        /// <param name="conversion">
        ///     The delegate creation of a lambda or method group, or the conversion of a lambda to an expression tree.
        /// </param>
        /// <returns>
        ///     The delegate type, or <see langword="null" /> when the operation is neither conversion.
        /// </returns>
        private static INamedTypeSymbol? ConvertedDelegate(IOperation conversion)
        {
            return conversion switch
            {
                IDelegateCreationOperation { Type: INamedTypeSymbol { DelegateInvokeMethod: not null } delegateType } =>
                    delegateType,
                IConversionOperation { Operand: IAnonymousFunctionOperation } tree =>
                    ExpressionTreeDelegate(tree.Type) is { DelegateInvokeMethod: not null } treeDelegate
                        ? treeDelegate
                        : null,
                _ => null
            };
        }

        // The lambda or method group that a delegate creation or an expression tree conversion converts.
        private static IOperation? ConvertedFunction(IOperation conversion)
        {
            return conversion switch
            {
                IDelegateCreationOperation creation => creation.Target,
                IConversionOperation tree => tree.Operand,
                _ => null
            };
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

        /// <summary>
        ///     Builds the shadow of the natural delegate type of a lambda or method group that has no target, such as
        ///     <c>var f = (Metre m) =&gt; m * 2f;</c>.
        /// </summary>
        /// <remarks>
        ///     The natural type is a <c>Func</c> or <c>Action</c>. Its children are the parameters, then the return
        ///     when the delegate has one. A lambda parameter takes its declared shadow, and the return takes the first
        ///     returned value with a shadow. A method group reads the method through its receiver. A lambda with a
        ///     default value gets a synthesized delegate type, and the shadow keeps its positions as members. A delegate
        ///     type with another shape, such as a source delegate, gives <see cref="Shadow.Opaque" />.
        /// </remarks>
        private Shadow NaturalDelegateShadow(IOperation creation)
        {
            if (ConvertedDelegate(creation) is not { DelegateInvokeMethod: { } invoke } delegateType)
                return Shadow.Opaque;

            if (creation.Syntax is ObjectCreationExpressionSyntax { Type: { } written })
                return ReadType(written, delegateType);

            var children = ImmutableArray.CreateBuilder<Shadow>();
            switch (ConvertedFunction(creation))
            {
                case IAnonymousFunctionOperation lambda:
                    foreach (var parameter in lambda.Symbol.Parameters)
                    {
                        var shadow = ParameterShadow(parameter);
                        children.Add(DeclaredOrStructure(shadow, parameter.Type));
                    }

                    if (!invoke.ReturnsVoid)
                        children.Add(LambdaReturnShadow(lambda));

                    break;
                case IMethodReferenceOperation reference:
                {
                    var method = reference.Method;
                    var receiver = MethodReceiver(reference.Instance, reference.Syntax, method);

                    var typeArguments = WrittenMethodTypeArguments(reference.Syntax, method);
                    foreach (var parameter in method.Parameters)
                        children.Add(DeclaredMemberShadow(receiver, parameter, typeArguments));

                    if (!invoke.ReturnsVoid)
                        children.Add(DeclaredMemberShadow(receiver, method, typeArguments));

                    break;
                }
                default:
                    return Shadow.Opaque;
            }

            // A synthesized delegate has no type arguments to carry the positions, so they become members.
            if (IsSynthesizedDelegate(delegateType))
            {
                var members = ImmutableDictionary.CreateBuilder<string, Shadow>();
                for (var i = 0; i < invoke.Parameters.Length && i < children.Count; i++)
                    members[ParameterMemberKey(i)] = children[i];

                if (!invoke.ReturnsVoid && children.Count == invoke.Parameters.Length + 1)
                    members[ReturnMemberKey] = children[children.Count - 1];

                return Shadow.Leaf(delegateType, QuantityValue.Unknown).WithMembers(members.ToImmutable());
            }

            // The children must line up with the type arguments of the delegate for a projection to find them.
            return children.Count == delegateType.TypeArguments.Length
                ? Shadow.Named(delegateType, children.ToImmutable())
                : Shadow.Opaque;
        }

        // The written return type of the lambda, else the first returned value that has a shadow.
        private Shadow LambdaReturnShadow(IAnonymousFunctionOperation lambda)
        {
            var written = GetSyntaxShadow(lambda.Symbol);
            if (written.Kind != ShadowKind.Opaque)
                return written;

            if (!lambda.Symbol.IsAsync && lambda.Body is { } body)
            {
                var pending = new Stack<IOperation>();
                var children = new List<IOperation>();
                pending.Push(body);
                while (pending.Count > 0)
                {
                    var operation = pending.Pop();
                    if (operation is IReturnOperation { ReturnedValue: { } returned })
                    {
                        var candidate = NaturalValueShadow(returned);
                        if (!candidate.IsEmpty)
                            return StripOrigins(candidate);
                    }

                    // The first child must pop first, so the children go onto the stack in reverse order.
                    children.Clear();
                    children.AddRange(operation.Children);
                    for (var i = children.Count - 1; i >= 0; i--)
                    {
                        if (children[i] is not (IAnonymousFunctionOperation or ILocalFunctionOperation))
                            pending.Push(children[i]);
                    }
                }
            }

            return FromSymbol(lambda.Symbol.ReturnType);
        }

        // A lambda or method group fills a slot with its own checks, so the whole delegate is not a value to compare.
        private static bool IsDelegateLiteral(IOperation? operation)
        {
            return SkipImplicit(operation) is IDelegateCreationOperation or IAnonymousFunctionOperation
                or IMethodReferenceOperation;
        }
    }
}
