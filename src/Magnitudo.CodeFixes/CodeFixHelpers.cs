using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Magnitudo.CodeFixes;

/// <summary>
///     Shared helpers for the Magnitudo code fixes.
/// </summary>
/// <remarks>
///     The property names are the keys that <c>Magnitudo.Analyzers</c> writes into <see cref="Diagnostic.Properties" />.
///     The two assemblies do not reference each other, so the strings are repeated here. A change to a key must change
///     both sides.
/// </remarks>
internal static class CodeFixHelpers
{
    internal const string ValueAliases = "ValueAliases";
    internal const string ParameterAliases = "ParameterAliases";
    internal const string Collection = "Collection";
    internal const string Attribute = "Attribute";
    internal const string QuantityId = "QuantityId";
    internal const string Target = "Target";
    internal const string RecordProperty = "RecordProperty";
    internal const string ParameterMissing = "ParameterMissing";

    /// <summary>
    ///     Reads a comma-separated alias list from a diagnostic property.
    /// </summary>
    /// <param name="diagnostic">The diagnostic to read.</param>
    /// <param name="key">The property name.</param>
    /// <returns>The aliases in catalog order, or an empty array when the property is absent or empty.</returns>
    internal static ImmutableArray<string> GetAliases(Diagnostic diagnostic, string key)
    {
        if (!diagnostic.Properties.TryGetValue(key, out var value) || string.IsNullOrEmpty(value))
            return ImmutableArray<string>.Empty;

        return value!.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).ToImmutableArray();
    }

    /// <summary>
    ///     Keeps the aliases whose storage type is the given type.
    /// </summary>
    /// <param name="model">The semantic model of the document.</param>
    /// <param name="position">A position where the alias names are in scope.</param>
    /// <param name="aliases">The candidate alias names.</param>
    /// <param name="storage">The type that the fix replaces or converts to. A <c>Nullable&lt;T&gt;</c> counts as <c>T</c>.</param>
    /// <returns>The aliases that bind to <paramref name="storage" />, in their original order.</returns>
    /// <remarks>
    ///     The analyzer lists aliases by dimension and kind only. Another storage type would change the value type,
    ///     for example <c>float</c> to <c>double</c>, and break the code that uses it. The check runs in the fix
    ///     because a fix runs rarely and the analyzer runs on every keystroke. An alias that does not bind is dropped.
    /// </remarks>
    internal static ImmutableArray<string> FilterByStorage(
        SemanticModel model, int position, ImmutableArray<string> aliases, ITypeSymbol? storage)
    {
        storage = Unwrap(storage);
        if (storage is null)
            return ImmutableArray<string>.Empty;

        var builder = ImmutableArray.CreateBuilder<string>();
        foreach (var alias in aliases)
        {
            var bound = model.GetSpeculativeTypeInfo(
                position, SyntaxFactory.IdentifierName(alias), SpeculativeBindingOption.BindAsTypeOrNamespace).Type;

            if (SymbolEqualityComparer.Default.Equals(Unwrap(bound), storage))
                builder.Add(alias);
        }

        return builder.ToImmutable();
    }

    private static ITypeSymbol? Unwrap(ITypeSymbol? type)
    {
        return type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
            ? nullable.TypeArguments[0]
            : type;
    }

    /// <summary>
    ///     Builds the type syntax that replaces a declared type with an alias.
    /// </summary>
    /// <param name="original">The type written in the source.</param>
    /// <param name="alias">The alias name.</param>
    /// <returns>
    ///     The new type with the trivia of <paramref name="original" />, or <see langword="null" /> when the
    ///     original is not a plain or nullable named type. A <c>var</c>, an array, a generic type, a tuple, and a
    ///     <c>ref</c> type get no fix.
    /// </returns>
    /// <remarks>
    ///     A nullable type keeps its <c>?</c>, so <c>float?</c> becomes <c>Kelvin?</c>.
    /// </remarks>
    internal static TypeSyntax? ReplaceWithAlias(TypeSyntax original, string alias)
    {
        var name = SyntaxFactory.IdentifierName(alias);
        if (original is NullableTypeSyntax nullable && IsSimpleName(nullable.ElementType))
            return nullable.WithElementType(name.WithTriviaFrom(nullable.ElementType));

        return IsSimpleName(original) ? name.WithTriviaFrom(original) : null;
    }

    private static bool IsSimpleName(TypeSyntax type)
    {
        return type switch
        {
            PredefinedTypeSyntax => true,
            IdentifierNameSyntax { IsVar: false } => true,
            QualifiedNameSyntax or AliasQualifiedNameSyntax => true,
            _ => false
        };
    }

    /// <summary>
    ///     Returns the line ending that the document already uses.
    /// </summary>
    internal static string GetEndOfLine(SyntaxNode root)
    {
        return root.ToFullString().Contains("\r\n") ? "\r\n" : "\n";
    }
}
