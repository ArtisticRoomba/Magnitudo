using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;

namespace Magnitudo.Analyzers;

public sealed partial class DimensionalAnalysisAnalyzer
{
    /// <summary>
    ///     The position of a <see cref="Shadow" /> in the shape of a type.
    /// </summary>
    internal enum ShadowKind
    {
        /// <summary>
        ///     No information. The check skips this position.
        /// </summary>
        Opaque,

        /// <summary>
        ///     A type with no inner structure, such as <c>Metre</c>, <c>float</c>, or a lane vector.
        /// </summary>
        Leaf,

        /// <summary>
        ///     An array. <see cref="Shadow.Children" /> holds the element.
        /// </summary>
        Array,

        /// <summary>
        ///     A constructed generic type or a tuple. <see cref="Shadow.Children" /> holds the type arguments.
        /// </summary>
        Named,

        /// <summary>
        ///     A pointer. <see cref="Shadow.Children" /> holds the pointee.
        /// </summary>
        Pointer,

        /// <summary>
        ///     A function pointer. <see cref="Shadow.Children" /> holds the parameters, then the return type.
        /// </summary>
        FunctionPointer,

        /// <summary>
        ///     A type parameter of a generic definition.
        /// </summary>
        TypeParameter
    }

    /// <summary>
    ///     A tree with the shape of an erased type that records the quantity written at each position.
    /// </summary>
    /// <remarks>
    ///     The compiler erases <c>Metre</c> to <c>float</c>, so a symbol has no quantity below its root. The
    ///     analyzer reads the written type once and keeps the quantities in a shadow. A shadow is immutable.
    /// </remarks>
    internal sealed class Shadow
    {
        /// <summary>
        ///     The shadow of a position that carries no information.
        /// </summary>
        internal static readonly Shadow Opaque = new(ShadowKind.Opaque, null, QuantityValue.Unknown, ImmutableArray<Shadow>.Empty, null, null);

        private Shadow(
            ShadowKind kind, ITypeSymbol? type, QuantityValue quantity, ImmutableArray<Shadow> children,
            ImmutableDictionary<string, Shadow>? members, IOperation? origin)
        {
            Kind = kind;
            Type = type;
            Quantity = quantity;
            Children = children;
            Members = members;
            Origin = origin;
        }

        internal ShadowKind Kind { get; }

        /// <summary>
        ///     The erased type. A nullable value type stores its underlying type.
        /// </summary>
        internal ITypeSymbol? Type { get; }

        /// <summary>
        ///     The quantity of a <see cref="ShadowKind.Leaf" />. Other kinds hold the unknown value.
        /// </summary>
        internal QuantityValue Quantity { get; }

        /// <summary>
        ///     The inner positions. A <see cref="ShadowKind.Named" /> shadow lists the type arguments of the
        ///     outermost containing type first and ends with the own arguments of the type.
        /// </summary>
        internal ImmutableArray<Shadow> Children { get; }

        /// <summary>
        ///     The members of an anonymous type, by property name. The creation expression is the only place that
        ///     writes their quantities. A synthesized delegate type, which the compiler gives a lambda with a default
        ///     value, has the keys "0", "1", and so on for its parameters and "return" for its return value.
        /// </summary>
        internal ImmutableDictionary<string, Shadow>? Members { get; }

        /// <summary>
        ///     The operation that this position came from. A tuple literal sets it on each element, and a check
        ///     reports a mismatch at its syntax.
        /// </summary>
        internal IOperation? Origin { get; }

        /// <summary>
        ///     Whether this is a leaf of a numeric type with no known quantity and no literal.
        /// </summary>
        /// <remarks>
        ///     A plain leaf is information. It says that a unit was dropped, unlike <see cref="ShadowKind.Opaque" />.
        /// </remarks>
        internal bool IsPlain =>
            Kind == ShadowKind.Leaf && !Quantity.IsKnown && !Quantity.IsLiteralScalar && QuantityAnalysis.IsNumeric(Type);

        /// <summary>
        ///     Whether this position gives a check nothing to compare: no information, or a leaf with no known quantity.
        /// </summary>
        internal bool IsUnconstrained => Kind == ShadowKind.Opaque || Kind == ShadowKind.Leaf && !Quantity.IsKnown;

        /// <summary>
        ///     Whether this position is <see cref="IsUnconstrained" /> and has no members either. An anonymous type has
        ///     no quantity of its own, but its members still give a check something to compare.
        /// </summary>
        internal bool IsEmpty => IsUnconstrained && Members is null;

        /// <summary>
        ///     Whether this is a tuple, including the nested rest of a tuple with more than seven elements.
        /// </summary>
        internal bool IsTuple => Kind == ShadowKind.Named && IsValueTuple(Type);

        /// <summary>
        ///     Returns a copy of this shadow that remembers the operation it came from, or this shadow when the origin
        ///     is the same.
        /// </summary>
        internal Shadow WithOrigin(IOperation? origin)
        {
            return ReferenceEquals(Origin, origin) ? this : new Shadow(Kind, Type, Quantity, Children, Members, origin);
        }

        /// <summary>
        ///     Returns a copy with another quantity. Only a <see cref="ShadowKind.Leaf" /> holds one.
        /// </summary>
        internal Shadow WithQuantity(QuantityValue quantity)
        {
            return new Shadow(Kind, Type, quantity, Children, Members, Origin);
        }

        /// <summary>
        ///     Returns a copy with the members of an anonymous type.
        /// </summary>
        internal Shadow WithMembers(ImmutableDictionary<string, Shadow>? members)
        {
            return new Shadow(Kind, Type, Quantity, Children, members, Origin);
        }

        /// <summary>
        ///     Returns a copy with other inner positions.
        /// </summary>
        internal Shadow WithChildren(ImmutableArray<Shadow> children)
        {
            return new Shadow(Kind, Type, Quantity, children, Members, Origin);
        }

        /// <summary>
        ///     Returns a copy with each inner position replaced by <paramref name="map" /> of it.
        /// </summary>
        /// <remarks>
        ///     The result is this shadow when no inner position changes. Every other field stays as it is.
        /// </remarks>
        internal Shadow MapChildren(Func<Shadow, Shadow> map)
        {
            if (Children.IsDefaultOrEmpty)
                return this;

            ImmutableArray<Shadow>.Builder? builder = null;
            for (var i = 0; i < Children.Length; i++)
            {
                var mapped = map(Children[i]);
                if (builder is null && !ReferenceEquals(mapped, Children[i]))
                {
                    builder = ImmutableArray.CreateBuilder<Shadow>(Children.Length);
                    for (var j = 0; j < i; j++)
                        builder.Add(Children[j]);
                }

                builder?.Add(mapped);
            }

            return builder is null ? this : WithChildren(builder.MoveToImmutable());
        }

        /// <summary>
        ///     Returns a copy with each member of an anonymous type replaced by <paramref name="map" /> of it.
        /// </summary>
        /// <remarks>
        ///     The result is this shadow when no member changes. Every other field stays as it is.
        /// </remarks>
        internal Shadow MapMembers(Func<Shadow, Shadow> map)
        {
            if (Members is not { } members)
                return this;

            var mapped = members;
            foreach (var pair in members)
            {
                var value = map(pair.Value);
                if (!ReferenceEquals(value, pair.Value))
                    mapped = mapped.SetItem(pair.Key, value);
            }

            return ReferenceEquals(mapped, members) ? this : WithMembers(mapped);
        }

        internal static Shadow Leaf(ITypeSymbol? type, QuantityValue quantity)
        {
            return new Shadow(ShadowKind.Leaf, type, quantity, ImmutableArray<Shadow>.Empty, null, null);
        }

        internal static Shadow Array(ITypeSymbol? type, Shadow element)
        {
            return new Shadow(ShadowKind.Array, type, QuantityValue.Unknown, ImmutableArray.Create(element), null, null);
        }

        internal static Shadow Named(ITypeSymbol? type, ImmutableArray<Shadow> children)
        {
            return new Shadow(ShadowKind.Named, type, QuantityValue.Unknown, children, null, null);
        }

        internal static Shadow Pointer(ITypeSymbol? type, Shadow pointee)
        {
            return new Shadow(ShadowKind.Pointer, type, QuantityValue.Unknown, ImmutableArray.Create(pointee), null, null);
        }

        /// <param name="type">The function pointer type.</param>
        /// <param name="children">The parameters in order, then the return type.</param>
        internal static Shadow FunctionPointer(ITypeSymbol? type, ImmutableArray<Shadow> children)
        {
            return new Shadow(ShadowKind.FunctionPointer, type, QuantityValue.Unknown, children, null, null);
        }

        internal static Shadow TypeParameter(ITypeSymbol? type)
        {
            return new Shadow(ShadowKind.TypeParameter, type, QuantityValue.Unknown, ImmutableArray<Shadow>.Empty, null, null);
        }

        /// <summary>
        ///     Writes the shadow as text for tests, such as <c>Func&lt;length, (time, plain[])&gt;</c>.
        /// </summary>
        public override string ToString()
        {
            var builder = new StringBuilder();
            Print(builder);
            return builder.ToString();
        }

        private void Print(StringBuilder builder)
        {
            switch (Kind)
            {
                case ShadowKind.Leaf:
                    if (Quantity.IsKnown)
                        builder.Append(Quantity.ToString());
                    else if (Quantity.IsLiteralScalar)
                        builder.Append("literal");
                    else
                        builder.Append(IsPlain ? "plain" : Type?.Name ?? "?");

                    break;
                case ShadowKind.Array:
                    Children[0].Print(builder);
                    builder.Append('[').Append(',', Type is IArrayTypeSymbol array ? array.Rank - 1 : 0).Append(']');
                    break;
                case ShadowKind.Named when IsValueTuple(Type):
                    var any = false;
                    builder.Append('(');
                    PrintTupleItems(builder, ref any);
                    builder.Append(')');
                    break;
                case ShadowKind.Named:
                    builder.Append(Type?.Name ?? "?").Append('<');
                    PrintList(builder, Children);
                    builder.Append('>');
                    break;
                case ShadowKind.Pointer:
                    Children[0].Print(builder);
                    builder.Append('*');
                    break;
                case ShadowKind.FunctionPointer:
                    builder.Append("delegate*<");
                    PrintList(builder, Children);
                    builder.Append('>');
                    break;
                case ShadowKind.TypeParameter:
                    builder.Append(Type?.Name ?? "?");
                    break;
                default:
                    builder.Append('?');
                    break;
            }
        }

        // A tuple of eight or more elements nests the rest in its last child. The printer flattens it.
        private void PrintTupleItems(StringBuilder builder, ref bool any)
        {
            for (var i = 0; i < Children.Length; i++)
            {
                if (i == 7 && Children[i] is { Kind: ShadowKind.Named } rest && IsValueTuple(rest.Type))
                {
                    rest.PrintTupleItems(builder, ref any);
                    continue;
                }

                if (any)
                    builder.Append(", ");

                Children[i].Print(builder);
                any = true;
            }
        }

        private static void PrintList(StringBuilder builder, ImmutableArray<Shadow> items)
        {
            for (var i = 0; i < items.Length; i++)
            {
                if (i > 0)
                    builder.Append(", ");

                items[i].Print(builder);
            }
        }

        private static bool IsValueTuple(ITypeSymbol? type)
        {
            return type is INamedTypeSymbol named &&
                   (named.IsTupleType ||
                    named.OriginalDefinition is { Name: "ValueTuple", ContainingNamespace: { Name: "System" } });
        }
    }
}
