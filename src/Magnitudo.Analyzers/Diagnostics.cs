using Microsoft.CodeAnalysis;

namespace Magnitudo.Analyzers;

/// <summary>
///     The descriptors for QNT000 to QNT010. Each new descriptor needs an entry in
///     <c>AnalyzerReleases.Unshipped.md</c>.
/// </summary>
/// <remarks>
///     A quantity argument arrives already quoted, with its catalog aliases. The last argument of QNT001 to QNT004 and of QNT008 is
///     empty, or it is a period followed by a sentence that names the dimension factor.
/// </remarks>
internal static class Diagnostics
{
    private const string Category = "DimensionalAnalysis";

    internal readonly static DiagnosticDescriptor InvalidCatalog = new(
        "QNT000",
        "Invalid units catalog",
        "Invalid units catalog: {0}",
        Category,
        DiagnosticSeverity.Error,
        true);

    internal readonly static DiagnosticDescriptor IncompatibleOperands = new(
        "QNT001",
        "Incompatible quantities",
        "Operator '{0}' cannot combine {1} and {2}{3}",
        Category,
        DiagnosticSeverity.Error,
        true);

    internal readonly static DiagnosticDescriptor IncompatibleAssignment = new(
        "QNT002",
        "Incompatible quantity assignment",
        "Cannot assign {0} to {1}{2}",
        Category,
        DiagnosticSeverity.Error,
        true);

    internal readonly static DiagnosticDescriptor IncompatibleArgument = new(
        "QNT003",
        "Incompatible argument quantity",
        "Argument has quantity {0}, but parameter '{1}' requires {2}{3}",
        Category,
        DiagnosticSeverity.Error,
        true);

    internal readonly static DiagnosticDescriptor IncompatibleReturn = new(
        "QNT004",
        "Incompatible return quantity",
        "Returned expression has quantity {0}, but the method returns {1}{2}",
        Category,
        DiagnosticSeverity.Error,
        true);

    /// <summary>
    ///     QNT003 for a method group, where the delegate supplies the argument and the method receives it.
    /// </summary>
    /// <remarks>
    ///     Shares the ID and title of <see cref="IncompatibleArgument" />. Only the message differs.
    /// </remarks>
    internal readonly static DiagnosticDescriptor IncompatibleMethodGroupArgument = new(
        "QNT003",
        "Incompatible argument quantity",
        "Delegate argument has quantity {0}, but method parameter '{1}' requires {2}{3}",
        Category,
        DiagnosticSeverity.Error,
        true);

    /// <summary>
    ///     QNT004 for a method group, which has no returned expression.
    /// </summary>
    /// <remarks>
    ///     Shares the ID and title of <see cref="IncompatibleReturn" />. Only the message differs.
    /// </remarks>
    internal readonly static DiagnosticDescriptor IncompatibleMethodGroupReturn = new(
        "QNT004",
        "Incompatible return quantity",
        "Method returns {0}, but the delegate returns {1}{2}",
        Category,
        DiagnosticSeverity.Error,
        true);

    internal readonly static DiagnosticDescriptor InvalidConversionClass = new(
        "QNT005",
        "Invalid conversion class",
        "Class '{0}' marked [UnitConversions] must be a static partial, non-generic, top-level class",
        Category,
        DiagnosticSeverity.Error,
        true);

    internal readonly static DiagnosticDescriptor NonDimensionlessArgument = new(
        "QNT006",
        "Argument must be dimensionless",
        "Argument of '{0}' has quantity {1}, but it must be dimensionless",
        Category,
        DiagnosticSeverity.Error,
        true);

    internal readonly static DiagnosticDescriptor UncheckedQuantity = new(
        "QNT007",
        "Unchecked quantity",
        "Operator '{0}' combines {1} with an unannotated value, so the result is not checked",
        Category,
        DiagnosticSeverity.Warning,
        false);

    internal readonly static DiagnosticDescriptor IncompatibleCast = new(
        "QNT008",
        "Incompatible quantity cast",
        "Cannot cast {0} to {1}{2}",
        Category,
        DiagnosticSeverity.Error,
        true);

    internal readonly static DiagnosticDescriptor PublicQuantityNeedsAttribute = new(
        "QNT009",
        "Public quantity needs an attribute",
        "'{0}' has quantity {1} from an alias, which other assemblies cannot see. Add {2}.",
        Category,
        DiagnosticSeverity.Warning,
        true);

    internal readonly static DiagnosticDescriptor ConflictingBaseQuantity = new(
        "QNT010",
        "Quantity differs from base member",
        "'{0}' has quantity {1}, but '{2}' declares {3}",
        Category,
        DiagnosticSeverity.Warning,
        true);
}
