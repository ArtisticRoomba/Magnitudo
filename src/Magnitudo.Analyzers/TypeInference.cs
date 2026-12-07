using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Magnitudo.Analyzers;

public sealed partial class DimensionalAnalysisAnalyzer
{
    internal sealed partial class QuantityAnalysis
    {
        // Unification walks the parameter template and the argument shadow together. Real types are shallow, and the
        // limit stops a recursive generic type.
        private const int MaxUnifyDepth = 16;

        // Asks for the answer after every delegate, as the result of the call uses it.
        private const int AllDelegates = -1;

        // Roslyn 4.0.1 has neither property. Roslyn 5 has both on INamedTypeSymbol, so the analyzer reads them by name.
        private static readonly PropertyInfo? s_isExtensionProperty = typeof(INamedTypeSymbol).GetProperty("IsExtension");

        private static readonly PropertyInfo? s_extensionParameterProperty =
            typeof(INamedTypeSymbol).GetProperty("ExtensionParameter");

        // The type arguments of a call, after the non-delegate arguments and after each leading run of its lambdas and
        // method groups. The key is the syntax node, which compares by reference, and the length of the run. Two
        // threads can compute the same entry, and both get the same answer.
        private readonly ConcurrentDictionary<(SyntaxNode Syntax, int DelegateCount), TypeArgumentBindings?> _callBindings =
            new();

        [ThreadStatic] private static HashSet<(SyntaxNode Syntax, int DelegateCount)>? t_inferenceGuard;

        /// <summary>
        ///     The shadows that unification bound to the type parameters of one generic method or extension block.
        /// </summary>
        /// <remarks>
        ///     A parameter has no entry when no argument gave a known quantity. A parameter in conflict has no entry
        ///     either, and nothing can bind it later.
        /// </remarks>
        private sealed class TypeArgumentBindings
        {
            internal TypeArgumentBindings(ISymbol owner, int count)
            {
                Owner = owner;
                Values = new Shadow?[count];
                Conflicts = new bool[count];
            }

            internal ISymbol Owner { get; }

            internal Shadow?[] Values { get; }

            internal bool[] Conflicts { get; }

            /// <summary>
            ///     Gets or sets a value that tells whether a conflicting binding is dropped. The bindings that a lambda
            ///     parameter reads set it, so a later delegate cannot unbind a type argument that an earlier one gave.
            /// </summary>
            internal bool KeepsEarlier { get; set; }

            internal TypeArgumentBindings Copy()
            {
                var copy = new TypeArgumentBindings(Owner, Values.Length);
                Array.Copy(Values, copy.Values, Values.Length);
                Array.Copy(Conflicts, copy.Conflicts, Conflicts.Length);
                return copy;
            }

            internal bool Owns(ITypeParameterSymbol parameter)
            {
                return parameter.Ordinal < Values.Length &&
                       SymbolEqualityComparer.Default.Equals(parameter.OriginalDefinition.ContainingSymbol, Owner);
            }

            internal Shadow Get(int ordinal)
            {
                return ordinal >= 0 && ordinal < Values.Length ? Values[ordinal] ?? Shadow.Opaque : Shadow.Opaque;
            }

            internal ImmutableArray<Shadow> ToArray()
            {
                var builder = ImmutableArray.CreateBuilder<Shadow>(Values.Length);
                foreach (var value in Values)
                    builder.Add(value ?? Shadow.Opaque);

                return builder.MoveToImmutable();
            }
        }

        /// <summary>
        ///     Infers the type arguments of a generic call that writes none.
        /// </summary>
        /// <param name="invocation">The call, such as <c>lengths.Select(x =&gt; x * 2f)</c>.</param>
        /// <returns>
        ///     One shadow per type parameter, with <see cref="Shadow.Opaque" /> for a parameter that no argument binds
        ///     or that two arguments bind to different quantities. The default array when the method is not generic
        ///     or the call writes its type arguments.
        /// </returns>
        /// <remarks>
        ///     Pass 1 unifies the parameter shadow of each argument that is not a lambda or method group with the
        ///     shadow of the argument. A classic extension method takes its receiver as argument 0, so
        ///     <c>lengths.First()</c> binds <c>TSource</c> to a length. Pass 2 binds the return of each lambda or
        ///     method group to the return of its delegate parameter, in argument order. The parameters of a lambda
        ///     read the bindings of pass 1 and of the delegates before it. In
        ///     <c>lengths.SelectMany(x =&gt; times, (x, y) =&gt; y)</c> the second lambda gets <c>y</c> from the
        ///     return of the first. A delegate that conflicts with an earlier binding does not change what a lambda
        ///     reads. The first known quantity wins. A later quantity that conflicts leaves the parameter without an
        ///     answer in the result, so a call such as <c>Pick(length, time)</c> gives an unknown result. A literal or
        ///     an unknown leaf never binds. The result feeds the return shadow of the call. It does not feed argument
        ///     checks, because an inferred parameter would otherwise reject <c>Pick(length, raw)</c>.
        /// </remarks>
        internal ImmutableArray<Shadow> InferMethodTypeArguments(IInvocationOperation invocation)
        {
            return InferBindings(invocation, AllDelegates)?.ToArray() ?? default;
        }

        // The lambdas and method groups that bind type arguments. An async lambda is skipped, because its return is a
        // task of the value.
        private static List<(IArgumentOperation Argument, IOperation Creation)> DelegateArguments(
            IInvocationOperation invocation)
        {
            var delegates = new List<(IArgumentOperation, IOperation)>();
            foreach (var argument in invocation.Arguments)
            {
                if (IsBindingDelegate(argument, out var creation))
                    delegates.Add((argument, creation));
            }

            return delegates;
        }

        private static bool IsBindingDelegate(IArgumentOperation argument, out IOperation creation)
        {
            creation = null!;
            if (argument.Parameter is null || FindDelegateConversion(argument.Value) is not { } found ||
                ConvertedFunction(found) is IAnonymousFunctionOperation { Symbol.IsAsync: true })
                return false;

            creation = found;
            return true;
        }

        // Same answer as `!WrittenMethodTypeArguments(syntax, method).IsDefault`, without reading the types.
        private static bool WritesTypeArguments(SyntaxNode syntax, IMethodSymbol method)
        {
            return GetWrittenRangeType(syntax, method) is not null ||
                   GetWrittenGenericName(syntax) is { } generic &&
                   generic.TypeArgumentList.Arguments.Count == method.TypeArguments.Length;
        }

        /// <summary>
        ///     Infers the type arguments from the arguments without lambdas, and from the delegates before a lambda.
        /// </summary>
        /// <param name="invocation">The generic call.</param>
        /// <param name="delegateCount">
        ///     The number of delegates before the lambda, in argument order, or <see cref="AllDelegates" />.
        /// </param>
        /// <param name="delegates">
        ///     The result of <see cref="DelegateArguments" />, or <see langword="null" /> to read it.
        /// </param>
        /// <remarks>
        ///     A lambda parameter depends on earlier delegates only, so the lambda return can depend on its
        ///     parameters without a cycle. The count never exceeds the number of listed delegates.
        /// </remarks>
        private TypeArgumentBindings? InferBindings(
            IInvocationOperation invocation, int delegateCount,
            List<(IArgumentOperation Argument, IOperation Creation)>? delegates = null)
        {
            var method = invocation.TargetMethod;
            if (!method.IsGenericMethod || method.TypeParameters.Length == 0 || invocation.Syntax is not { } syntax ||
                !_compilation.ContainsSyntaxTree(syntax.SyntaxTree) ||
                WritesTypeArguments(syntax, method))
                return null;

            var key = (syntax, delegateCount);
            if (_callBindings.TryGetValue(key, out var cached))
                return cached;

            var guard = t_inferenceGuard ??= new HashSet<(SyntaxNode Syntax, int DelegateCount)>();

            // A cycle means that the inference needs its own answer. The inner request gets no answer.
            if (!guard.Add(key))
                return null;

            try
            {
                var original = method.OriginalDefinition;
                TypeArgumentBindings result;
                if (delegateCount == AllDelegates)
                {
                    delegates ??= DelegateArguments(invocation);
                    result = (InferBindings(invocation, 0, delegates) ??
                              new TypeArgumentBindings(original, method.TypeParameters.Length)).Copy();

                    if (delegates.Count > 0)
                    {
                        var receiver = CallReceiver(invocation);
                        foreach (var (argument, creation) in delegates)
                            UnifyDelegateArgument(result, receiver, argument.Parameter!, creation);
                    }
                }
                else if (delegateCount > 0)
                {
                    delegates ??= DelegateArguments(invocation);
                    result = (InferBindings(invocation, delegateCount - 1, delegates) ??
                              new TypeArgumentBindings(original, method.TypeParameters.Length)).Copy();

                    // A lambda reads this stage. A delegate that conflicts with an earlier binding must not unbind it.
                    result.KeepsEarlier = true;
                    var (argument, creation) = delegates[delegateCount - 1];
                    UnifyDelegateArgument(result, CallReceiver(invocation), argument.Parameter!, creation);
                }
                else
                {
                    result = new TypeArgumentBindings(original, method.TypeParameters.Length);
                    UnifyArguments(invocation, result);
                }

                _callBindings[key] = result;
                return result;
            }
            finally
            {
                guard.Remove(key);
            }
        }

        private void UnifyArguments(IInvocationOperation invocation, TypeArgumentBindings bindings)
        {
            var receiver = CallReceiver(invocation);
            foreach (var argument in invocation.Arguments)
            {
                if (argument.Parameter is not { } parameter || parameter.RefKind == RefKind.Out ||
                    IsDelegateLiteral(argument.Value))
                    continue;

                var template = MemberShadow(receiver, parameter);
                if (argument.ArgumentKind == ArgumentKind.ParamArray &&
                    argument.Value is IArrayCreationOperation { Initializer: { } initializer } &&
                    template.Kind == ShadowKind.Array)
                {
                    foreach (var element in initializer.ElementValues)
                        Unify(bindings, template.Children[0], NaturalValueShadow(element), 0);

                    continue;
                }

                // The expanded form of `params ReadOnlySpan<Task<T>>` lists the values in a collection expression.
                if ((int)argument.ArgumentKind == ParamCollectionArgumentKind &&
                    (int)argument.Value.Kind == CollectionExpressionKind && ElementOf(template) is var item &&
                    item.Kind != ShadowKind.Opaque)
                {
                    foreach (var element in argument.Value.Children)
                    {
                        if ((int)element.Kind != SpreadKind)
                            Unify(bindings, item, NaturalValueShadow(element), 0);
                    }

                    continue;
                }

                Unify(bindings, template, NaturalValueShadow(argument.Value), 0);
            }
        }

        // An implicit array has a natural type, so it can bind a type parameter as `new[] { length }.Max()` does or
        // be the return of a lambda. Other target-typed literals have no shadow of their own.
        private Shadow NaturalValueShadow(IOperation value)
        {
            return IsImplicitArray(value)
                ? InferredShadow(value)
                : ValueShadow(value);
        }

        private void UnifyDelegateArgument(
            TypeArgumentBindings bindings, Shadow receiver, IParameterSymbol parameter,
            IOperation creation)
        {
            // The natural shadow lists the parameters and the return of the lambda or method group in the order of
            // the type arguments of the delegate.
            var natural = NaturalDelegateShadow(creation);
            if (natural.Kind != ShadowKind.Opaque)
                Unify(bindings, UnwrapExpressionTree(MemberShadow(receiver, parameter)), natural, 0);
        }

        private Shadow CallReceiver(IInvocationOperation invocation)
        {
            return MethodReceiver(invocation.Instance, invocation.Syntax, invocation.TargetMethod);
        }

        // The delegate creation of a lambda or method group, or the conversion of a lambda to an expression tree.
        private static IOperation? FindDelegateConversion(IOperation? operation)
        {
            return SkipImplicit(operation) switch
            {
                IDelegateCreationOperation creation => creation,
                IAnonymousFunctionOperation { Parent: IConversionOperation tree }
                    when ExpressionTreeDelegate(tree.Type) is not null => tree,
                _ => null
            };
        }

        // Walks the template and the value together. A type parameter of the owner takes the value at its position.
        private void Unify(TypeArgumentBindings bindings, Shadow template, Shadow value, int depth)
        {
            if (depth > MaxUnifyDepth)
                return;

            switch (template.Kind)
            {
                case ShadowKind.TypeParameter:
                    if (template.Type is ITypeParameterSymbol parameter && bindings.Owns(parameter))
                        Bind(bindings, parameter.Ordinal, value);

                    return;
                case ShadowKind.Array:
                    if (value.Kind == ShadowKind.Array && value.Children.Length == 1)
                        Unify(bindings, template.Children[0], value.Children[0], depth + 1);

                    return;
                case ShadowKind.Pointer:
                    if (value.Kind == ShadowKind.Pointer && value.Children.Length == 1)
                        Unify(bindings, template.Children[0], value.Children[0], depth + 1);

                    return;
                case ShadowKind.Named when template.Type is INamedTypeSymbol definition && !template.Children.IsEmpty:
                    // A `Metre[]` meets `IEnumerable<TSource>` at the element, as in a comparison.
                    if (!(template.IsTuple && value.IsTuple))
                        value = AsDefinition(value, definition);

                    if (value.Kind != ShadowKind.Named || value.Children.Length != template.Children.Length)
                        return;

                    for (var i = 0; i < template.Children.Length; i++)
                        Unify(bindings, template.Children[i], value.Children[i], depth + 1);

                    return;
            }
        }

        private void Bind(TypeArgumentBindings bindings, int ordinal, Shadow value)
        {
            if (bindings.Conflicts[ordinal])
                return;

            // A position with no quantity says nothing about the type argument. An anonymous type has no quantity of
            // its own, but its members do.
            if (value.Kind == ShadowKind.TypeParameter || value.IsEmpty)
                return;

            value = StripOrigins(value);
            var existing = bindings.Values[ordinal];
            if (existing is null)
            {
                bindings.Values[ordinal] = value;
                return;
            }

            var merged = MergeBinding(existing, value, 0);
            if (merged is null && bindings.KeepsEarlier)
                return;

            bindings.Values[ordinal] = merged;
            bindings.Conflicts[ordinal] = merged is null;
        }

        // The first known quantity wins. Later structure fills positions that the first binding left open.
        // Returns null when two known quantities of one position differ.
        private Shadow? MergeBinding(Shadow existing, Shadow incoming, int depth)
        {
            if (depth > MaxUnifyDepth || incoming.Kind is ShadowKind.Opaque or ShadowKind.TypeParameter)
                return existing;

            if (existing.Kind is ShadowKind.Opaque or ShadowKind.TypeParameter)
                return incoming;

            if (existing.Members is { } members && incoming.Members is { } incomingMembers)
                return MergeMemberBindings(existing, members, incomingMembers, depth);

            if (existing.Kind == ShadowKind.Leaf && incoming.Kind == ShadowKind.Leaf)
            {
                if (!existing.Quantity.IsKnown)
                    return incoming.Quantity.IsKnown ? incoming : existing;

                return AreIncompatible(existing.Quantity, incoming.Quantity) ? null : existing;
            }

            if (existing.Kind != incoming.Kind || existing.Children.Length != incoming.Children.Length ||
                existing.Children.IsEmpty ||
                !SymbolEqualityComparer.Default.Equals(
                    existing.Type?.OriginalDefinition, incoming.Type?.OriginalDefinition) &&
                existing.Kind != ShadowKind.Array)
                return existing;

            var children = ImmutableArray.CreateBuilder<Shadow>(existing.Children.Length);
            var changed = false;
            for (var i = 0; i < existing.Children.Length; i++)
            {
                var child = MergeBinding(existing.Children[i], incoming.Children[i], depth + 1);
                if (child is null)
                    return null;

                changed |= !ReferenceEquals(child, existing.Children[i]);
                children.Add(child);
            }

            return changed ? existing.WithChildren(children.MoveToImmutable()) : existing;
        }

        // Two creations of one anonymous type agree member by member. A member in conflict leaves the type unbound.
        private Shadow? MergeMemberBindings(
            Shadow existing, ImmutableDictionary<string, Shadow> members, ImmutableDictionary<string, Shadow> incoming,
            int depth)
        {
            var merged = members;
            foreach (var pair in incoming)
            {
                if (!members.TryGetValue(pair.Key, out var current))
                    continue;

                var combined = MergeBinding(current, pair.Value, depth + 1);
                if (combined is null)
                    return null;

                merged = merged.SetItem(pair.Key, combined);
            }

            return existing.WithMembers(merged);
        }

        private Shadow SubstituteInferred(Shadow shadow, IMethodSymbol method, ImmutableArray<Shadow> inferred)
        {
            var original = method.OriginalDefinition;
            return Substitute(
                shadow,
                parameter => parameter.TypeParameterKind == TypeParameterKind.Method &&
                             parameter.Ordinal < inferred.Length &&
                             SymbolEqualityComparer.Default.Equals(parameter.ContainingSymbol, original) &&
                             inferred[parameter.Ordinal] is { Kind: not ShadowKind.Opaque } answer
                    ? answer
                    : null);
        }

        /// <summary>
        ///     Finds the shadow of the delegate that a lambda or method group gets from a generic call, with the type
        ///     arguments that the other arguments infer.
        /// </summary>
        /// <param name="creation">The delegate conversion of the lambda or method group, or the tree conversion.</param>
        /// <param name="readsParameters">
        ///     <see langword="true" /> to include the type arguments that the delegates before this one bind. A
        ///     parameter of the lambda reads them. The return check does not.
        /// </param>
        /// <returns>
        ///     The projected parameter, or <see cref="Shadow.Opaque" /> when the delegate is not an argument of a
        ///     generic call without written type arguments.
        /// </returns>
        /// <remarks>
        ///     This is not an argument check. <see cref="ParameterTarget" /> keeps the written type arguments only.
        /// </remarks>
        private Shadow InferredDelegateTarget(IOperation creation, bool readsParameters)
        {
            var parent = creation.Parent;
            while (parent is IParenthesizedOperation or IConversionOperation { IsImplicit: true })
                parent = parent.Parent;

            if (parent is not IArgumentOperation { Parameter: not null, Parent: IInvocationOperation invocation } argument ||
                !invocation.TargetMethod.IsGenericMethod)
                return Shadow.Opaque;

            var before = 0;
            if (readsParameters)
            {
                foreach (var candidate in invocation.Arguments)
                {
                    if (ReferenceEquals(candidate, argument))
                        break;

                    if (IsBindingDelegate(candidate, out _))
                        before++;
                }
            }

            var inferred = InferBindings(invocation, before)?.ToArray() ?? default;
            return inferred.IsDefault
                ? Shadow.Opaque
                : UnwrapExpressionTree(SubstituteInferred(ParameterTarget(argument), invocation.TargetMethod, inferred));
        }

        // Reads a property that Roslyn 4.0.1 lacks. Any failure means that the symbol lacks the property.
        private static object? ReadOptionalProperty(PropertyInfo? property, object instance)
        {
            try
            {
                return property?.GetValue(instance);
            }
            catch (Exception exception) when (exception is TargetException or TargetInvocationException or
                                                  MethodAccessException or InvalidCastException)
            {
                return null;
            }
        }

        /// <summary>
        ///     Decides whether a type is a C# 14 extension block.
        /// </summary>
        /// <remarks>
        ///     Roslyn 4.0.1 has no such type, so the answer comes from reflection. It is <see langword="false" /> when the
        ///     host runs an older Roslyn. A block is always nested in a static class, so any other type skips the
        ///     reflection call.
        /// </remarks>
        private static bool IsExtensionBlock(INamedTypeSymbol type)
        {
            return s_isExtensionProperty is not null && type.ContainingType is { IsStatic: true } &&
                   ReadOptionalProperty(s_isExtensionProperty, type) is true;
        }

        private static IParameterSymbol? ExtensionParameterOf(INamedTypeSymbol type)
        {
            return ReadOptionalProperty(s_extensionParameterProperty, type) as IParameterSymbol;
        }

        /// <summary>
        ///     Binds the type parameters of an extension block to the shadow of the receiver.
        /// </summary>
        /// <param name="block">The extension block that declares the member.</param>
        /// <param name="receiver">The shadow of the value that the member is called on.</param>
        /// <remarks>
        ///     The receiver is not an instance of the block type. The block writes the receiver as its extension
        ///     parameter, so <c>extension&lt;T&gt;(IEnumerable&lt;T&gt; xs)</c> meets a <c>Metre[]</c> at <c>T</c>.
        /// </remarks>
        private TypeArgumentBindings BindExtensionBlock(INamedTypeSymbol block, Shadow receiver)
        {
            block = block.OriginalDefinition;
            var bindings = new TypeArgumentBindings(block, block.TypeParameters.Length);
            if (ExtensionParameterOf(block) is { } extensionParameter)
            {
                var template = DeclaredOrStructure(
                    GetSyntaxShadow(extensionParameter.OriginalDefinition),
                    extensionParameter.OriginalDefinition.Type);

                Unify(bindings, template, receiver, 0);
            }

            return bindings;
        }
    }
}
