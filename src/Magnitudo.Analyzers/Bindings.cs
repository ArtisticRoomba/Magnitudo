using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Magnitudo.Analyzers;

public sealed partial class DimensionalAnalysisAnalyzer
{
    internal sealed partial class QuantityAnalysis
    {
        // The symbols whose shadow is being computed on this thread. A binding can follow other bindings, and a
        // lambda parameter can follow the target of its lambda, so one guard covers both.
        [ThreadStatic] private static HashSet<ISymbol>? t_bindingGuard;

        // Caches finished bindings. Two threads can compute the same entry, and both get the same answer.
        private readonly ConcurrentDictionary<ILocalSymbol, Shadow> _bindings = new(SymbolEqualityComparer.Default);

        /// <summary>
        ///     Returns the shadow of a local, read from the place that declares it.
        /// </summary>
        /// <param name="local">The local symbol.</param>
        /// <returns>
        ///     The written type of the local, or the shadow that its binding site gives. The site is the initializer
        ///     of <c>var x = value</c>, the projected parameter of <c>out var x</c>, the element of
        ///     <c>foreach (var x in values)</c>, the matching element of a deconstruction, or the input of a
        ///     <c>var</c> pattern or of a property pattern such as <c>{ } x</c>. The result is
        ///     <see cref="Shadow.Opaque" /> when the site gives no information, or when the local depends on itself.
        /// </returns>
        /// <remarks>
        ///     The first declaration with a shadow fixes the result. A literal or unknown initializer leaves a leaf with
        ///     no quantity, which the callers read as unknown. The result keeps no <see cref="Shadow.Origin" />,
        ///     because a later report must point at the use of the local and not at its initializer. A <c>var</c>
        ///     dictionary entry has no root quantity. The <c>KeyValuePair</c> children carry the key and the value.
        /// </remarks>
        internal Shadow BindingShadow(ILocalSymbol local)
        {
            var declared = GetSyntaxShadow(local);
            if (declared.Kind != ShadowKind.Opaque)
                return declared;

            return ReadGuarded(_bindings, local, static (analysis, symbol) => analysis.ReadBindingShadow(symbol));
        }

        private Shadow ReadBindingShadow(ILocalSymbol local)
        {
            foreach (var declaration in SourceDeclarations(local))
            {
                var shadow = StripOrigins(ReadBinding(local, declaration));
                if (shadow.Kind != ShadowKind.Opaque)
                    return shadow;
            }

            return Shadow.Opaque;
        }

        // Caches the shadow of a symbol that reads other symbols. A symbol that needs its own shadow gets no
        // information from the inner request. The inner answer is not cached. The outer answer is cached, even when a
        // cycle shaped it.
        private Shadow ReadGuarded<TSymbol>(
            ConcurrentDictionary<TSymbol, Shadow> cache, TSymbol symbol, Func<QuantityAnalysis, TSymbol, Shadow> read)
            where TSymbol : class, ISymbol
        {
            if (cache.TryGetValue(symbol, out var cached))
                return cached;

            var guard = t_bindingGuard ??= new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            if (!guard.Add(symbol))
                return Shadow.Opaque;

            try
            {
                var result = read(this, symbol);
                cache[symbol] = result;
                return result;
            }
            finally
            {
                guard.Remove(symbol);
            }
        }

        private Shadow ReadBinding(ILocalSymbol local, SyntaxNode syntax)
        {
            var model = GetSemanticModel(syntax);
            switch (syntax)
            {
                case VariableDeclaratorSyntax
                {
                    Parent: VariableDeclarationSyntax declaration, Initializer: { } initializer
                } when IsVarType(declaration.Type):
                {
                    // `ref var r = ref x;` has the shadow of `x`. The compiler binds no operation for `x!`.
                    var expression = SkipSuppressions(
                        initializer.Value is RefExpressionSyntax reference ? reference.Expression : initializer.Value);

                    return model.GetOperation(expression) is { } value ? InferredShadow(value) : Shadow.Opaque;
                }
                case ForEachStatementSyntax forEach when IsVarType(forEach.Type):
                    return model.GetOperation(forEach) is IForEachLoopOperation loop
                        ? ForEachElementShadow(loop)
                        : Shadow.Opaque;
                case SingleVariableDesignationSyntax { Parent: VarPatternSyntax pattern }:
                    return model.GetOperation(pattern) is { } operation ? PatternInputShadow(operation) : Shadow.Opaque;
                case SingleVariableDesignationSyntax { Parent: RecursivePatternSyntax recursive }:
                    // `n is { } q` binds `q` to the matched input, typed by the pattern when it writes a type.
                    return model.GetOperation(recursive) is IRecursivePatternOperation recursivePattern
                        ? RecursiveReceiver(recursivePattern)
                        : Shadow.Opaque;
                case SingleVariableDesignationSyntax
                {
                    Parent: DeclarationExpressionSyntax
                    {
                        Parent: ArgumentSyntax { Parent: ArgumentListSyntax { Parent: { } call } }
                    } expression
                } when IsVarType(expression.Type):
                    return OutVariableShadow(model.GetOperation(call), expression);
                case SingleVariableDesignationSyntax designation:
                    return DeconstructionBinding(local, designation, model);
                default:
                    return Shadow.Opaque;
            }
        }

        private static ExpressionSyntax SkipSuppressions(ExpressionSyntax expression)
        {
            while (true)
            {
                switch (expression)
                {
                    case ParenthesizedExpressionSyntax parenthesized:
                        expression = parenthesized.Expression;
                        continue;
                    case PostfixUnaryExpressionSyntax forgiven
                        when forgiven.IsKind(SyntaxKind.SuppressNullableWarningExpression):
                        expression = forgiven.Operand;
                        continue;
                    default:
                        return expression;
                }
            }
        }

        // `out var x` takes the out parameter as seen through the receiver, so `dict.TryGetValue(k, out var v)` on a
        // `Dictionary<int, Metre>` makes `v` a length.
        private Shadow OutVariableShadow(IOperation? call, DeclarationExpressionSyntax expression)
        {
            var arguments = call switch
            {
                IInvocationOperation invocation => invocation.Arguments,
                IObjectCreationOperation creation => creation.Arguments,
                _ => default
            };

            if (arguments.IsDefault)
                return Shadow.Opaque;

            foreach (var argument in arguments)
            {
                if (argument.Parameter is { RefKind: RefKind.Out } && argument.Value.Syntax == expression)
                    return ParameterTarget(argument);
            }

            return Shadow.Opaque;
        }

        /// <summary>
        ///     Returns the shadow of the element that a <c>foreach</c> loop gives to its loop variable.
        /// </summary>
        /// <param name="loop">The loop, which may be asynchronous.</param>
        /// <remarks>
        ///     The element comes from the enumerable interface or from a <c>GetEnumerator</c> method of the collection
        ///     type, see <see cref="ElementOf" />. A <c>GetEnumerator</c> extension method and the async pattern have
        ///     no member of the collection type, so the compiler's choice gives them. The method projects through the
        ///     collection, and its enumerator projects to <c>Current</c>. A collection with no such member uses the
        ///     element that <see cref="LegacyElementOf" /> picks.
        /// </remarks>
        private Shadow ForEachElementShadow(IForEachLoopOperation loop)
        {
            var source = InferredShadow(loop.Collection);
            var element = ElementOf(source);
            if (element.Kind != ShadowKind.Opaque)
                return element;

            if (source.Kind != ShadowKind.Opaque && loop.Syntax is CommonForEachStatementSyntax syntax)
            {
                var info = GetSemanticModel(syntax).GetForEachStatementInfo(syntax);
                if (info.GetEnumeratorMethod is { } getEnumerator && info.CurrentProperty is { } current)
                {
                    element = MemberShadow(MemberShadow(source, getEnumerator), current);
                    if (element.Kind != ShadowKind.Opaque)
                        return element;
                }
            }

            return LegacyElementOf(source);
        }

        // The deconstruction that declares the variable, as its assignment or its `foreach` statement.
        private static SyntaxNode? FindDeconstructionRoot(SyntaxNode designation)
        {
            SyntaxNode child = designation;
            while (child.Parent is { } parent)
            {
                switch (parent)
                {
                    case ParenthesizedVariableDesignationSyntax:
                    case DeclarationExpressionSyntax:
                    case ArgumentSyntax { Parent: TupleExpressionSyntax }:
                    case TupleExpressionSyntax:
                        break;
                    case AssignmentExpressionSyntax assignment when assignment.Left == child:
                        return assignment;
                    case ForEachVariableStatementSyntax loop when loop.Variable == child:
                        return loop;
                    default:
                        return null;
                }

                child = parent;
            }

            return null;
        }

        private Shadow DeconstructionBinding(ILocalSymbol local, SyntaxNode designation, SemanticModel model)
        {
            if (FindDeconstructionRoot(designation) is not { } root ||
                !TryGetDeconstruction(root, model, out var target, out var value, out var info))
                return Shadow.Opaque;

            var result = Shadow.Opaque;
            ZipDeconstruction(
                target,
                value,
                info,
                false,
                (leaf, element, _) =>
                {
                    if ((leaf is IDeclarationExpressionOperation declaration ? declaration.Expression : leaf) is not
                        ILocalReferenceOperation { IsDeclaration: true } reference)
                        return;

                    if (SymbolEqualityComparer.Default.Equals(reference.Local, local))
                        result = element;
                    else if (GetSyntaxShadow(reference.Local).Kind == ShadowKind.Opaque)
                        _bindings.TryAdd(reference.Local, StripOrigins(element));
                });

            return result;
        }
    }
}
