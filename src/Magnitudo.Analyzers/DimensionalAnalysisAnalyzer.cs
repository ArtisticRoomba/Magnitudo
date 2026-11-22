using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Magnitudo.Analyzers;

/// <summary>
///     Reports QNT001 to QNT004 and QNT006 where two known quantities disagree or a known quantity loses its dimension.
///     Reports the opt-in QNT007 where a known operand meets an unannotated one. Reports QNT009 where public API
///     takes its quantity from an alias alone.
/// </summary>
/// <remarks>
///     The analyzer does nothing when the compilation has no catalog quantities. It reads quantities from
///     <c>[Quantity]</c> attributes and from alias names in the declaring syntax, because the compiler erases aliases
///     from symbols.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed partial class DimensionalAnalysisAnalyzer : DiagnosticAnalyzer
{
    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(
            Diagnostics.InvalidCatalog,
            Diagnostics.IncompatibleOperands,
            Diagnostics.IncompatibleAssignment,
            Diagnostics.IncompatibleArgument,
            Diagnostics.IncompatibleReturn,
            Diagnostics.IncompatibleMethodGroupArgument,
            Diagnostics.IncompatibleMethodGroupReturn,
            Diagnostics.NonDimensionlessArgument,
            Diagnostics.UncheckedQuantity,
            Diagnostics.IncompatibleCast,
            Diagnostics.PublicQuantityNeedsAttribute,
            Diagnostics.ConflictingBaseQuantity);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(startContext =>
        {
            var catalog = UnitCatalog.Parse(
                startContext.Options.AdditionalFiles,
                startContext.CancellationToken);

            if (catalog.Definitions.Length == 0)
                return;

            var analysis = new QuantityAnalysis(startContext.Compilation, catalog);
            startContext.RegisterOperationAction(analysis.AnalyzeBinary, OperationKind.Binary);
            startContext.RegisterOperationAction(analysis.AnalyzeAssignment, OperationKind.SimpleAssignment);
            startContext.RegisterOperationAction(
                analysis.AnalyzeCompoundAssignment,
                OperationKind.CompoundAssignment);

            startContext.RegisterOperationAction(analysis.AnalyzeVariable, OperationKind.VariableDeclarator);
            startContext.RegisterOperationAction(analysis.AnalyzeFieldInitializer, OperationKind.FieldInitializer);
            startContext.RegisterOperationAction(
                analysis.AnalyzePropertyInitializer,
                OperationKind.PropertyInitializer);

            startContext.RegisterOperationAction(analysis.AnalyzeArgument, OperationKind.Argument);
            startContext.RegisterOperationAction(analysis.AnalyzeReturn, OperationKind.Return);
            startContext.RegisterOperationAction(analysis.AnalyzeInvocation, OperationKind.Invocation);
            startContext.RegisterOperationAction(analysis.AnalyzeCast, OperationKind.Conversion);
            startContext.RegisterOperationAction(analysis.AnalyzeConditional, OperationKind.Conditional);
            startContext.RegisterOperationAction(analysis.AnalyzeCoalesce, OperationKind.Coalesce);
            startContext.RegisterOperationAction(analysis.AnalyzeSwitchExpression, OperationKind.SwitchExpression);
            startContext.RegisterOperationAction(analysis.AnalyzeForEach, OperationKind.Loop);
            startContext.RegisterOperationAction(analysis.AnalyzeDeconstruction, OperationKind.DeconstructionAssignment);
            startContext.RegisterOperationAction(analysis.AnalyzeDeclarationPattern, OperationKind.DeclarationPattern);
            startContext.RegisterOperationAction(analysis.AnalyzeYieldReturn, OperationKind.YieldReturn);
            startContext.RegisterOperationAction(analysis.AnalyzeArrayInitializer, OperationKind.ArrayInitializer);
            startContext.RegisterOperationAction(analysis.AnalyzeDelegateCreation, OperationKind.DelegateCreation);

            // Collection expressions need Roslyn 4.8. The analyzer compiles against an older Roslyn, so it
            // registers the numeric kind only when the loaded compiler defines it.
            if (Enum.IsDefined(typeof(OperationKind), QuantityAnalysis.CollectionExpressionKind))
            {
                startContext.RegisterOperationAction(
                    analysis.AnalyzeCollectionExpression,
                    (OperationKind)QuantityAnalysis.CollectionExpressionKind);
            }

            startContext.RegisterSymbolAction(
                analysis.AnalyzeExposedSymbol,
                SymbolKind.Field,
                SymbolKind.Property,
                SymbolKind.Method,
                SymbolKind.NamedType);

            startContext.RegisterSymbolAction(analysis.AnalyzeBaseMember, SymbolKind.Property, SymbolKind.Method);
        });
    }

    /// <summary>
    ///     Holds the per-compilation catalog and the inference rules for all registered operation actions.
    /// </summary>
    internal sealed partial class QuantityAnalysis
    {
        // `OperationKind.CollectionExpression`, `OperationKind.Spread`, and `ArgumentKind.ParamCollection` appeared in
        // Roslyn 4.8 and 4.10. The numeric values let the analyzer read C# 12 and C# 13 code without referencing them.
        internal const int CollectionExpressionKind = 127;
        private const int SpreadKind = 128;
        private const int ParamCollectionArgumentKind = 4;

        private const string QuantityAttributeName = "Magnitudo.QuantityAttribute";
        private const string ElementQuantityAttributeName = "Magnitudo.ElementQuantityAttribute";
        private readonly UnitCatalog _catalog;

        private readonly Compilation _compilation;

        // The analyzer runs with concurrent execution, so several threads can look up the same tree.
        private readonly ConcurrentDictionary<SyntaxTree, SemanticModel> _semanticModels = new();

        internal QuantityAnalysis(Compilation compilation, UnitCatalog catalog)
        {
            _compilation = compilation;
            _catalog = catalog;

            // Built once per compilation. A diagnostic only reads these tables.
            var byKind = new Dictionary<(DimensionVector, string?), List<string>>();
            var byDimension = new Dictionary<DimensionVector, List<string>>();
            foreach (var definition in catalog.Definitions)
            {
                if (!byKind.TryGetValue((definition.Dimensions, definition.Kind), out var kindAliases))
                    byKind[(definition.Dimensions, definition.Kind)] = kindAliases = new List<string>();

                kindAliases.Add(definition.Alias);
                if (!byDimension.TryGetValue(definition.Dimensions, out var aliases))
                    byDimension[definition.Dimensions] = aliases = new List<string>();

                aliases.Add(definition.Alias);
            }

            _aliasesByKind = byKind;
            _aliasesByDimension = byDimension;
        }

        // Each value lists the catalog aliases in catalog order. A message shortens the list, a code fix does not.
        private readonly Dictionary<(DimensionVector, string?), List<string>> _aliasesByKind;
        private readonly Dictionary<DimensionVector, List<string>> _aliasesByDimension;

        private static string FormatAliases(List<string> aliases)
        {
            return aliases.Count <= MaxListedAliases
                ? string.Join(", ", aliases)
                : string.Join(", ", aliases.Take(MaxListedAliases)) + ", ...";
        }

        /// <summary>
        ///     Writes a quantity for a message: the quoted quantity, then the catalog aliases that match it.
        /// </summary>
        /// <remarks>
        ///     An alias matches when it has the same dimension and kind. A kindless value falls back to the aliases of
        ///     any kind when no kindless alias exists. A literal, an unknown value, and a quantity without a matching
        ///     alias have no alias list.
        /// </remarks>
        private string Text(QuantityValue quantity)
        {
            return Quote(quantity.ToString(), quantity);
        }

        /// <summary>
        ///     Writes a quantity as the quantity of the elements of a collection, for use in a message.
        /// </summary>
        private string ElementsText(QuantityValue quantity)
        {
            return Quote("elements of " + quantity, quantity);
        }

        private string Quote(string text, QuantityValue quantity)
        {
            var quoted = "'" + text + "'";
            if (!quantity.IsKnown)
                return quoted;

            var aliases = GetAliases(quantity);
            return aliases is null ? quoted : quoted + " (" + FormatAliases(aliases) + ")";
        }

        /// <summary>
        ///     Returns the catalog aliases that match a quantity, or <see langword="null" /> when none match.
        /// </summary>
        /// <remarks>
        ///     The matching rule is the one in <see cref="Text" />: same dimension and kind, with a kindless value
        ///     falling back to the aliases of any kind.
        /// </remarks>
        private List<string>? GetAliases(QuantityValue quantity)
        {
            if (!quantity.IsKnown)
                return null;

            if (!_aliasesByKind.TryGetValue((quantity.Dimensions!, quantity.Kind), out var aliases) &&
                (quantity.Kind is not null || !_aliasesByDimension.TryGetValue(quantity.Dimensions!, out aliases)))
                return null;

            return aliases;
        }

        /// <summary>
        ///     Builds the diagnostic properties that carry the matching aliases of a quantity to a code fix.
        /// </summary>
        /// <param name="key">The property name, such as <c>ValueAliases</c>.</param>
        /// <param name="quantity">The quantity whose aliases to list.</param>
        /// <returns>The properties, or <see langword="null" /> when no alias matches.</returns>
        private ImmutableDictionary<string, string?>? AliasProperties(string key, QuantityValue quantity)
        {
            var aliases = GetAliases(quantity);
            return aliases is null
                ? null
                : ImmutableDictionary<string, string?>.Empty.Add(key, string.Join(",", aliases));
        }

        /// <summary>
        ///     Returns the sentence that names the dimension factor between two quantities, or an empty string.
        /// </summary>
        /// <param name="left">The quantity the factor divides by.</param>
        /// <param name="right">The quantity the factor multiplies.</param>
        /// <param name="template">The sentence, with <c>{0}</c> for the factor.</param>
        /// <remarks>
        ///     The result is empty unless both quantities are known and their dimensions differ. It is also empty
        ///     when the dimensions share no base dimension, such as time and length, because a factor between
        ///     unrelated quantities does not help. A kind conflict between equal dimensions has no factor. A
        ///     sentence starts with a period, so it follows a message without a final period.
        /// </remarks>
        private static string Difference(QuantityValue left, QuantityValue right, string template)
        {
            if (!left.IsKnown || !right.IsKnown || left.Dimensions!.Equals(right.Dimensions) ||
                !left.Dimensions!.SharesBaseDimension(right.Dimensions!))
                return string.Empty;

            return ". " + string.Format(
                CultureInfo.InvariantCulture,
                template,
                right.Dimensions!.Divide(left.Dimensions!));
        }

        // A code fix reads this property and offers nothing, because it cannot retype a collection from one alias.
        private readonly static ImmutableDictionary<string, string?> CollectionProperties =
            ImmutableDictionary<string, string?>.Empty.Add("Collection", "true");

        private const string ValueFactor = "The value has an extra factor of '{0}'.";
        private const string OperandFactor = "The right operand differs by a factor of '{0}'.";
        private const int MaxListedAliases = 3;

        internal void AnalyzeBinary(OperationAnalysisContext context)
        {
            var operation = (IBinaryOperation)context.Operation;
            var checksOperands = RequiresEqualOperands(operation.OperatorKind);
            var isScaling = operation.OperatorKind is BinaryOperatorKind.Multiply or BinaryOperatorKind.Divide;
            if (!(checksOperands || isScaling) || IsStringConcatenation(operation))
                return;

            var left = Infer(operation.LeftOperand);
            var right = Infer(operation.RightOperand);
            ReportUnchecked(
                context,
                GetOperatorText(operation),
                new[]
                {
                    new VectorOperand(operation.LeftOperand, "left", left),
                    new VectorOperand(operation.RightOperand, "right", right)
                });

            if (checksOperands && (AreIncompatible(left, right) ||
                                   IsAffineSumError(operation.OperatorKind, left, right)))
            {
                context.ReportDiagnostic(
                    Diagnostic.Create(
                        Diagnostics.IncompatibleOperands,
                        operation.Syntax.GetLocation(),
                        GetOperatorText(operation),
                        Text(left),
                        Text(right),
                        Difference(left, right, OperandFactor)));
            }
        }

        internal void AnalyzeConditional(OperationAnalysisContext context)
        {
            var operation = (IConditionalOperation)context.Operation;
            if (operation.WhenFalse is null)
                return;

            ReportBranchMismatch(
                context,
                operation.Syntax,
                "?:",
                Infer(operation.WhenTrue),
                Infer(operation.WhenFalse));
        }

        internal void AnalyzeCoalesce(OperationAnalysisContext context)
        {
            var operation = (ICoalesceOperation)context.Operation;
            ReportBranchMismatch(context, operation.Syntax, "??", Infer(operation.Value), Infer(operation.WhenNull));
        }

        internal void AnalyzeSwitchExpression(OperationAnalysisContext context)
        {
            var operation = (ISwitchExpressionOperation)context.Operation;
            QuantityValue first = default;
            foreach (var arm in operation.Arms)
            {
                if (IsThrow(arm.Value))
                    continue;

                var quantity = Infer(arm.Value);
                if (!quantity.IsKnown)
                    continue;

                if (!first.IsKnown)
                {
                    first = quantity;
                    continue;
                }

                if (AreIncompatible(first, quantity))
                {
                    ReportBranchMismatch(context, operation.Syntax, "switch", first, quantity);
                    return;
                }
            }
        }

        private void ReportBranchMismatch(
            OperationAnalysisContext context,
            SyntaxNode syntax,
            string operatorText,
            QuantityValue first,
            QuantityValue second)
        {
            if (!AreIncompatible(first, second))
                return;

            context.ReportDiagnostic(
                Diagnostic.Create(
                    Diagnostics.IncompatibleOperands,
                    syntax.GetLocation(),
                    operatorText,
                    Text(first),
                    Text(second),
                    Difference(first, second, OperandFactor)));
        }

        /// <summary>
        ///     Reports QNT008 when a cast to a catalog alias changes the quantity of a known operand.
        /// </summary>
        /// <remarks>
        ///     An unknown or literal operand is not an error. The cast claims the alias quantity for it. A cast
        ///     through a user-defined conversion operator checks the operator's return quantity instead of the operand,
        ///     because the operator computes a new value. The cast target is still the claim for the expression, so
        ///     later checks do not report the same mistake a second time.
        /// </remarks>
        internal void AnalyzeCast(OperationAnalysisContext context)
        {
            var operation = (IConversionOperation)context.Operation;
            var target = GetCastTarget(operation);
            if (operation.OperatorMethod is { Parameters.Length: 1 } conversionMethod && IsQuantityConversion(conversionMethod))
            {
                ReportConversionOperand(context, operation, conversionMethod.Parameters[0]);
                ReportCastIncompatibility(context, operation, target, GetMethodReturnQuantity(conversionMethod));
                return;
            }

            if (!target.IsKnown)
                return;

            ReportCastIncompatibility(context, operation, target, Infer(operation.Operand));
        }

        private void ReportCastIncompatibility(
            OperationAnalysisContext context, IConversionOperation operation, QuantityValue target, QuantityValue value)
        {
            if (!AreIncompatible(target, value))
                return;

            context.ReportDiagnostic(
                Diagnostic.Create(
                    Diagnostics.IncompatibleCast,
                    operation.Syntax.GetLocation(),
                    Text(value),
                    Text(target),
                    Difference(target, value, ValueFactor)));
        }

        /// <summary>
        ///     Decides whether a conversion operator follows the quantity rules of a user-defined conversion.
        /// </summary>
        /// <remarks>
        ///     An operator from this compilation, or one that carries a quantity attribute, is a function with its own
        ///     signature. Its result is its declared return, or unknown. Any other operator, such as the conversions
        ///     of <c>Half</c>, <c>Int128</c>, and <c>BigInteger</c>, only change the representation. Those operators
        ///     keep the quantity of the operand, like a cast to <c>float</c>.
        /// </remarks>
        private bool IsQuantityConversion(IMethodSymbol method)
        {
            foreach (var reference in method.DeclaringSyntaxReferences)
            {
                if (_compilation.ContainsSyntaxTree(reference.SyntaxTree))
                    return true;
            }

            return GetMethodReturnQuantity(method).IsKnown ||
                   (method.Parameters.Length == 1 && GetSymbolQuantity(method.Parameters[0]).IsKnown);
        }

        /// <summary>
        ///     Reports QNT003 when the operand of a user-defined conversion does not match the quantity that the
        ///     operator declares for its parameter.
        /// </summary>
        /// <remarks>
        ///     The operator is a function with its own signature, so QNT008 does not apply. An unknown operand is a
        ///     claim, as for a method argument.
        /// </remarks>
        private void ReportConversionOperand(
            OperationAnalysisContext context, IConversionOperation operation, IParameterSymbol parameter)
        {
            var declared = GetSymbolQuantity(parameter);
            var actual = Infer(operation.Operand);
            if (!IsIncompatibleArgument(declared, actual))
                return;

            context.ReportDiagnostic(
                Diagnostic.Create(
                    Diagnostics.IncompatibleArgument,
                    operation.Operand.Syntax.GetLocation(),
                    actual.IsKnown ? null : AliasProperties("ParameterAliases", declared),
                    Text(actual),
                    parameter.Name,
                    Text(declared),
                    Difference(declared, actual, ValueFactor)));
        }

        /// <summary>
        ///     Returns the quantity of the alias that an explicit cast names, or <see cref="QuantityValue.Unknown" />.
        /// </summary>
        /// <remarks>
        ///     The alias is erased in the symbol model, so this reads the written type of the cast. An implicit
        ///     conversion shares the syntax node of its operand and must not count, so only an explicit one does.
        ///     <c>Kelvin?</c> has the quantity of <c>Kelvin</c>. <c>Vector&lt;Pascal&gt;</c> has the lane quantity.
        /// </remarks>
        private QuantityValue GetCastTarget(IConversionOperation operation)
        {
            if (operation.IsImplicit || operation.Syntax is not CastExpressionSyntax cast)
                return QuantityValue.Unknown;

            return GetTypeSyntaxQuantity(cast.Type);
        }

        private static bool IsThrow(IOperation? operation)
        {
            while (operation is IConversionOperation or IParenthesizedOperation)
            {
                operation = operation is IConversionOperation conversion
                    ? conversion.Operand
                    : ((IParenthesizedOperation)operation).Operand;
            }

            return operation is IThrowOperation;
        }

        internal void AnalyzeAssignment(OperationAnalysisContext context)
        {
            var operation = (ISimpleAssignmentOperation)context.Operation;
            if (operation.Target is IDiscardOperation)
                return;

            ReportAssignmentIfNeeded(context, operation.Target, operation.Value, operation.Syntax.GetLocation());
        }

        internal void AnalyzeCompoundAssignment(OperationAnalysisContext context)
        {
            var operation = (ICompoundAssignmentOperation)context.Operation;
            var target = Infer(operation.Target);
            var value = Infer(operation.Value);
            if (operation.OperatorKind is BinaryOperatorKind.Add or BinaryOperatorKind.Subtract
                    or BinaryOperatorKind.Multiply or BinaryOperatorKind.Divide &&
                target.IsKnown)
            {
                // An unannotated target is QNT002 territory, so only a known target counts here.
                ReportUnchecked(
                    context,
                    operation.Syntax is AssignmentExpressionSyntax assignment
                        ? assignment.OperatorToken.Text
                        : operation.OperatorKind.ToString(),
                    new[]
                    {
                        new VectorOperand(operation.Target, "target", target),
                        new VectorOperand(operation.Value, "value", value)
                    });
            }

            if (IsAffineSumError(operation.OperatorKind, target, value))
            {
                context.ReportDiagnostic(
                    Diagnostic.Create(
                        Diagnostics.IncompatibleOperands,
                        operation.Syntax.GetLocation(),
                        operation.Syntax is AssignmentExpressionSyntax compound
                            ? compound.OperatorToken.Text
                            : operation.OperatorKind.ToString(),
                        Text(target),
                        Text(value),
                        Difference(target, value, OperandFactor)));
            }

            // A literal or unannotated value takes the target's quantity, like a plain assignment.
            if (!value.IsKnown)
                return;

            // An unannotated target stands for a dimensionless scalar. `total += pressure` would store a
            // dimensioned value in it, which loses the unit. Only numeric targets count, so string
            // concatenation and user-defined operators on other types stay quiet.
            if (!target.IsKnown && !IsNumeric(operation.Target.Type))
                return;

            var left = target.IsKnown ? target : QuantityValue.LiteralScalar;
            var result = operation.OperatorKind switch
            {
                BinaryOperatorKind.Add or BinaryOperatorKind.Subtract => value,
                BinaryOperatorKind.Multiply => left.Multiply(value),
                BinaryOperatorKind.Divide => left.Divide(value),
                _ => QuantityValue.Unknown
            };

            if (IsIncompatibleAssignment(target, result))
            {
                context.ReportDiagnostic(
                    Diagnostic.Create(
                        Diagnostics.IncompatibleAssignment,
                        operation.Syntax.GetLocation(),
                        Text(result),
                        Text(target),
                        Difference(target, result, ValueFactor)));
            }
        }

        /// <summary>
        ///     Reports QNT007 on each unknown operand when another operand has a known quantity.
        /// </summary>
        /// <param name="context">The analysis context.</param>
        /// <param name="operatorText">The operator or method name for the message.</param>
        /// <param name="operands">The operands that must share a quantity or combine into one.</param>
        /// <remarks>
        ///     A literal or a compile-time constant is not unknown, because it adopts the other operand's quantity.
        ///     The rule is silent when no operand is known.
        /// </remarks>
        private void ReportUnchecked(
            OperationAnalysisContext context, string operatorText, IReadOnlyList<VectorOperand> operands)
        {
            var known = QuantityValue.Unknown;
            foreach (var operand in operands)
            {
                if (operand.Quantity.IsKnown)
                {
                    known = operand.Quantity;
                    break;
                }
            }

            if (!known.IsKnown)
                return;

            foreach (var operand in operands)
            {
                if (operand.Quantity.IsKnown || operand.Quantity.IsLiteralScalar ||
                    operand.Value.ConstantValue.HasValue)
                    continue;

                context.ReportDiagnostic(
                    Diagnostic.Create(
                        Diagnostics.UncheckedQuantity,
                        operand.Value.Syntax.GetLocation(),
                        operatorText,
                        Text(known)));
            }
        }

        private static bool IsNumeric(ITypeSymbol? type)
        {
            type = UnwrapNullable(type);
            return type is not null &&
                   (type.SpecialType is >= SpecialType.System_SByte and <= SpecialType.System_Double ||
                    type.SpecialType is SpecialType.System_IntPtr or SpecialType.System_UIntPtr ||
                    LaneVectors.IsLaneVector(type));
        }

        private static ITypeSymbol? UnwrapNullable(ITypeSymbol? type)
        {
            return type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
                ? nullable.TypeArguments[0]
                : type;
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
            if (IsCollectionFlow(GetSymbolType(symbol), initializer))
            {
                ReportElementAssignment(
                    context,
                    initializer.Syntax.GetLocation(),
                    GetSymbolElementQuantity(symbol),
                    GetElementQuantity(initializer, null));

                return;
            }

            if (ReportTupleLiteral(
                    context,
                    GetDeclaredTupleSyntax(symbol),
                    initializer,
                    Diagnostics.IncompatibleAssignment))
                return;

            var target = GetSymbolQuantity(symbol);
            var value = Infer(initializer);
            if (IsIncompatibleAssignment(target, value))
            {
                context.ReportDiagnostic(
                    Diagnostic.Create(
                        Diagnostics.IncompatibleAssignment,
                        initializer.Syntax.GetLocation(),
                        AliasProperties("ValueAliases", value),
                        Text(value),
                        Text(target),
                        Difference(target, value, ValueFactor)));
            }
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
                AnalyzeParamsValues(context, operation.Parameter, initializer.ElementValues);
                return;
            }

            // A C# 13 `params ReadOnlySpan<Metre>` or `params List<Metre>` wraps the values in an implicit
            // collection expression. Its children are the values.
            if ((int)operation.ArgumentKind == ParamCollectionArgumentKind &&
                (int)operation.Value.Kind == CollectionExpressionKind)
            {
                AnalyzeParamsValues(context, operation.Parameter, operation.Value.Children);
                return;
            }

            if (IsCollectionFlow(operation.Parameter.Type, operation.Value))
            {
                AnalyzeCollectionArgument(context, operation);
                return;
            }

            if (operation.Parameter.RefKind == RefKind.None && ReportTupleLiteral(
                    context,
                    GetDeclaredTupleSyntax(operation.Parameter),
                    operation.Value,
                    Diagnostics.IncompatibleArgument,
                    operation.Parameter.Name))
                return;

            var declared = GetSymbolQuantity(operation.Parameter);
            if (!declared.IsKnown)
                declared = GetDelegateParameterQuantity(operation);

            switch (operation.Parameter.RefKind)
            {
                case RefKind.Out:
                {
                    if (operation.Value is IDiscardOperation)
                        return;

                    // Data flows from the parameter to the argument, so the caller's variable is the target
                    // and the parameter's quantity is the value.
                    var target = Infer(operation.Value);
                    if (IsIncompatibleAssignment(target, declared))
                    {
                        context.ReportDiagnostic(
                            Diagnostic.Create(
                                Diagnostics.IncompatibleArgument,
                                operation.Value.Syntax.GetLocation(),
                                Text(target),
                                operation.Parameter.Name,
                                Text(declared),
                                Difference(declared, target, ValueFactor)));
                    }

                    return;
                }
                case RefKind.Ref:
                {
                    // An unannotated ref parameter accepts anything, so Swap<T>(ref T, ref T) works.
                    // A declared ref parameter needs a matching quantity.
                    var target = Infer(operation.Value);
                    if (IsIncompatibleArgument(declared, target))
                    {
                        context.ReportDiagnostic(
                            Diagnostic.Create(
                                Diagnostics.IncompatibleArgument,
                                operation.Value.Syntax.GetLocation(),
                                Text(target),
                                operation.Parameter.Name,
                                Text(declared),
                                Difference(declared, target, ValueFactor)));
                    }

                    return;
                }
                default:
                {
                    var actual = Infer(operation.Value);
                    if (IsIncompatibleArgument(declared, actual))
                    {
                        context.ReportDiagnostic(
                            Diagnostic.Create(
                                Diagnostics.IncompatibleArgument,
                                operation.Value.Syntax.GetLocation(),
                                actual.IsKnown ? null : AliasProperties("ParameterAliases", declared),
                                Text(actual),
                                operation.Parameter.Name,
                                Text(declared),
                                Difference(declared, actual, ValueFactor)));
                    }

                    return;
                }
            }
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
            OperationAnalysisContext context, IParameterSymbol parameter, IEnumerable<IOperation> values)
        {
            var declared = GetSymbolElementQuantity(parameter);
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
        ///     Decides whether a value of a collection type flows into a target of a collection type.
        /// </summary>
        /// <remarks>
        ///     The check looks through conversions, so a <c>Metre[]</c> passed to a <c>ReadOnlySpan&lt;Metre&gt;</c>
        ///     parameter counts.
        /// </remarks>
        private static bool IsCollectionFlow(ITypeSymbol? targetType, IOperation value)
        {
            return IsCollectionType(targetType) && IsCollectionType(Unwrap(value)?.Type);
        }

        /// <summary>
        ///     Decides whether a type holds elements that carry a quantity: an array, a span, a memory, or an
        ///     <c>IEnumerable&lt;T&gt;</c>.
        /// </summary>
        /// <remarks>
        ///     A lane vector and <c>Nullable&lt;T&gt;</c> are scalars with one quantity, so they do not count.
        /// </remarks>
        private static bool IsCollectionType(ITypeSymbol? type)
        {
            type = UnwrapNullable(type);
            if (type is IArrayTypeSymbol)
                return true;

            if (type is not INamedTypeSymbol { IsGenericType: true } named || LaneVectors.IsLaneVector(type))
                return false;

            if (named.OriginalDefinition.ContainingNamespace?.ToDisplayString() == "System" &&
                named.OriginalDefinition.Name is "Span" or "ReadOnlySpan" or "Memory" or "ReadOnlyMemory")
                return true;

            return named.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T ||
                   named.AllInterfaces.Any(
                       @interface => @interface.OriginalDefinition.SpecialType ==
                                     SpecialType.System_Collections_Generic_IEnumerable_T);
        }

        /// <summary>
        ///     Decides whether <c>[ElementQuantity]</c> means something on a declaration of this type: a collection, or
        ///     an iterator interface such as <c>IEnumerator&lt;T&gt;</c> or <c>IAsyncEnumerable&lt;T&gt;</c>.
        /// </summary>
        /// <remarks>
        ///     <c>Func&lt;Metre&gt;</c>, <c>Lazy&lt;Metre&gt;</c>, and <c>Task&lt;Metre&gt;</c> have a type argument but
        ///     no elements, so the analyzer never reads an element quantity from them.
        /// </remarks>
        private static bool HoldsElements(ITypeSymbol? type)
        {
            if (IsCollectionType(type))
                return true;

            return UnwrapNullable(type) is INamedTypeSymbol { IsGenericType: true } named &&
                   (named.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerator_T ||
                    named.OriginalDefinition.ToDisplayString() is "System.Collections.Generic.IAsyncEnumerable<T>"
                        or "System.Collections.Generic.IAsyncEnumerator<T>");
        }

        private static ITypeSymbol? GetSymbolType(ISymbol symbol)
        {
            return symbol switch
            {
                ILocalSymbol local => local.Type,
                IFieldSymbol field => field.Type,
                IPropertySymbol property => property.Type,
                IParameterSymbol parameter => parameter.Type,
                _ => null
            };
        }

        private QuantityValue GetSymbolElementQuantity(ISymbol symbol)
        {
            return GetDeclaredQuantity(symbol, ElementQuantityAttributeName, true);
        }

        /// <summary>
        ///     Reports QNT002 when two collections hold different known element quantities.
        /// </summary>
        /// <remarks>
        ///     A collection without a known element quantity, such as a plain <c>float[]</c>, stays silent.
        /// </remarks>
        private void ReportElementAssignment(
            OperationAnalysisContext context, Location location, QuantityValue target, QuantityValue value)
        {
            if (!AreIncompatible(target, value))
                return;

            context.ReportDiagnostic(
                Diagnostic.Create(
                    Diagnostics.IncompatibleAssignment,
                    location,
                    CollectionProperties,
                    ElementsText(value),
                    ElementsText(target),
                    Difference(target, value, ValueFactor)));
        }

        private void AnalyzeCollectionArgument(OperationAnalysisContext context, IArgumentOperation operation)
        {
            if (operation.Value is IDiscardOperation)
                return;

            var parameter = operation.Parameter!;
            var declared = GetSymbolElementQuantity(parameter);
            var actual = GetElementQuantity(operation.Value, null);
            if (!AreIncompatible(declared, actual))
                return;

            // The comparison is symmetric, so `out` and `ref` arguments need no separate case.
            context.ReportDiagnostic(
                Diagnostic.Create(
                    Diagnostics.IncompatibleArgument,
                    operation.Value.Syntax.GetLocation(),
                    ElementsText(actual),
                    parameter.Name,
                    ElementsText(declared),
                    Difference(declared, actual, ValueFactor)));
        }

        /// <summary>
        ///     Reports each element of a collection expression whose quantity differs from the element quantity of
        ///     the target, such as <c>Metre[] a = [length, time];</c>.
        /// </summary>
        /// <remarks>
        ///     The target comes from the position of the expression, see <see cref="GetCollectionPosition" />. The
        ///     expanded form of a <c>params</c> parameter is not checked here, because
        ///     <see cref="AnalyzeArgument" /> reports it with the argument rule.
        /// </remarks>
        internal void AnalyzeCollectionExpression(OperationAnalysisContext context)
        {
            var operation = context.Operation;
            if (operation.Parent is IArgumentOperation argument &&
                (int)argument.ArgumentKind == ParamCollectionArgumentKind)
                return;

            var position = GetCollectionPosition(operation, context.ContainingSymbol);
            position.Plain &= !position.Element.IsKnown && IsNumeric(GetCollectionElementType(operation.Type));
            ReportCollectionElements(context, operation.Children, position);
        }

        /// <summary>
        ///     Reports each element of an array initializer whose quantity differs from the element quantity of the
        ///     array, such as <c>new Metre[] { length, time }</c> or <c>Metre[] a = { length, time };</c>.
        /// </summary>
        /// <remarks>
        ///     The element quantity comes from the type that the creation writes. An implicit array, as in
        ///     <c>new[] { length, time }</c>, writes none and is skipped. So is the array of a <c>params</c> call,
        ///     which <see cref="AnalyzeArgument" /> checks, and an array with more than one dimension.
        /// </remarks>
        internal void AnalyzeArrayInitializer(OperationAnalysisContext context)
        {
            if (context.Operation.Parent is not IArrayCreationOperation creation)
                return;

            var position = GetCollectionPosition(creation, context.ContainingSymbol);
            switch (creation.Syntax)
            {
                case ArrayCreationExpressionSyntax
                {
                    Type: { RankSpecifiers: { Count: 1 } ranks } arrayType
                } when ranks[0].Rank == 1:
                    position.Element = GetTypeSyntaxQuantity(
                        arrayType.ElementType, (creation.Type as IArrayTypeSymbol)?.ElementType);

                    break;
                case InitializerExpressionSyntax when creation.Type is IArrayTypeSymbol { Rank: 1 }:
                    break;
                default:
                    return;
            }

            position.Plain &= !position.Element.IsKnown && IsNumeric((creation.Type as IArrayTypeSymbol)?.ElementType);
            ReportCollectionElements(context, context.Operation.Children, position);
        }

        /// <summary>
        ///     Returns the element type of an array or collection target, or <see langword="null" /> when the type
        ///     has no single element type.
        /// </summary>
        private static ITypeSymbol? GetCollectionElementType(ITypeSymbol? type)
        {
            type = UnwrapNullable(type);
            if (type is IArrayTypeSymbol array)
                return array.ElementType;

            if (type is not INamedTypeSymbol { IsGenericType: true } named)
                return null;

            return GetEnumerableElementIndex(named) switch
            {
                -1 => named.TypeArguments[named.TypeArguments.Length - 1],
                var index and >= 0 => named.TypeArguments[index],
                _ => null
            };
        }

        /// <summary>
        ///     Describes the target that receives a collection expression or an array initializer.
        /// </summary>
        private struct CollectionPosition
        {
            /// <summary>
            ///     The element quantity that the position expects, or unknown.
            /// </summary>
            internal QuantityValue Element;

            /// <summary>
            ///     QNT002, QNT003, or QNT004, depending on how the collection flows.
            /// </summary>
            internal DiagnosticDescriptor Descriptor;

            /// <summary>
            ///     The parameter name for QNT003, or <see langword="null" />.
            /// </summary>
            internal string? ParameterName;

            /// <summary>
            ///     <see langword="true" /> when an element without a known target quantity follows the scalar rule of
            ///     this position. An argument position is never plain, because a plain parameter accepts any quantity.
            /// </summary>
            internal bool Plain;
        }

        /// <summary>
        ///     Finds the declaration, parameter, return type, or assignment target that receives a collection.
        /// </summary>
        /// <param name="collection">A collection expression or an array creation.</param>
        /// <param name="containingSymbol">The member that contains the expression, which gives the return type.</param>
        /// <remarks>
        ///     Conversions and parentheses are skipped. A cast such as <c>(Metre[])[a, b]</c> is the claim, so it
        ///     takes precedence over the position. The element quantity is unknown for any other parent, for a
        ///     lambda, and for an async method, which wraps the collection in a task.
        /// </remarks>
        private CollectionPosition GetCollectionPosition(IOperation collection, ISymbol? containingSymbol)
        {
            var position = new CollectionPosition
            {
                Element = QuantityValue.Unknown,
                Descriptor = Diagnostics.IncompatibleAssignment
            };

            var current = collection.Parent;
            while (current is IConversionOperation or IParenthesizedOperation)
            {
                if (current is IConversionOperation { Syntax: CastExpressionSyntax cast } castOperation)
                {
                    position.Element = GetCastElementQuantity(cast, castOperation.Type);
                    return position;
                }

                current = current.Parent;
            }

            switch (current)
            {
                case IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator }:
                    position.Element = GetSymbolElementQuantity(declarator.Symbol);
                    position.Plain = true;
                    break;
                case IFieldInitializerOperation { InitializedFields.Length: 1 } field:
                    position.Element = GetSymbolElementQuantity(field.InitializedFields[0]);
                    position.Plain = true;
                    break;
                case IPropertyInitializerOperation { InitializedProperties.Length: 1 } property:
                    position.Element = GetSymbolElementQuantity(property.InitializedProperties[0]);
                    position.Plain = true;
                    break;
                case IArgumentOperation { Parameter: { } parameter }:
                    position.Descriptor = Diagnostics.IncompatibleArgument;
                    position.ParameterName = parameter.Name;
                    position.Element = GetSymbolElementQuantity(parameter);
                    break;
                case IReturnOperation returned:
                {
                    position.Descriptor = Diagnostics.IncompatibleReturn;
                    var function = GetEnclosingFunction(returned, out var isLambda) ??
                                   containingSymbol as IMethodSymbol;

                    if (function is not null && !isLambda && !function.IsAsync)
                    {
                        position.Element = GetMethodElementQuantity(function);
                        position.Plain = true;
                    }

                    break;
                }
                case ISimpleAssignmentOperation assignment:
                    position.Element = GetElementQuantity(assignment.Target, null);
                    position.Plain = true;
                    break;
            }

            return position;
        }

        /// <summary>
        ///     Reads the element quantity that a cast to a collection type writes, such as the <c>Metre</c> of
        ///     <c>(Metre[])[a, b]</c>.
        /// </summary>
        private QuantityValue GetCastElementQuantity(CastExpressionSyntax cast, ITypeSymbol? castType)
        {
            var type = StripNullableAndRef(cast.Type);
            var element = type is null ? null : StripNullableAndRef(GetElementType(type, UnwrapNullable(castType)));
            return GetTypeSyntaxQuantity(element);
        }

        /// <summary>
        ///     Reports each element that conflicts with the expected element quantity of a collection.
        /// </summary>
        /// <remarks>
        ///     A spread element compares the element quantity of its source. An unknown element is a claim, as in
        ///     an assignment. An element of a plain numeric target follows the scalar rule, so
        ///     <c>float[] a = [length];</c> is QNT002 like <c>float x = length;</c>. A spread into a plain target is a
        ///     whole-collection flow and stays silent.
        /// </remarks>
        private void ReportCollectionElements(
            OperationAnalysisContext context, IEnumerable<IOperation> elements, CollectionPosition position)
        {
            if (!position.Element.IsKnown && !position.Plain)
                return;

            foreach (var element in elements)
            {
                if ((int)element.Kind == SpreadKind)
                {
                    if (!position.Element.IsKnown)
                        continue;

                    var source = element.Children.FirstOrDefault();
                    var spread = GetElementQuantity(source, null);
                    if (source is null || !AreIncompatible(position.Element, spread))
                        continue;

                    ReportCollectionElement(
                        context, position, source.Syntax.GetLocation(), ElementsText(spread), position.Element, spread);

                    continue;
                }

                var actual = Infer(element);
                if (IsIncompatibleAssignment(position.Element, actual))
                    ReportCollectionElement(context, position, element.Syntax.GetLocation(), Text(actual), position.Element, actual);
            }
        }

        private void ReportCollectionElement(
            OperationAnalysisContext context, CollectionPosition position, Location location, string actualText,
            QuantityValue expected, QuantityValue actual)
        {
            var difference = Difference(expected, actual, ValueFactor);
            var arguments = position.ParameterName is null
                ? new object?[] { actualText, Text(expected), difference }
                : new object?[] { actualText, position.ParameterName, Text(expected), difference };

            context.ReportDiagnostic(Diagnostic.Create(position.Descriptor, location, arguments));
        }

        /// <summary>
        ///     Reports a method group whose return or parameter quantities conflict with the delegate it converts to,
        ///     such as <c>Measure m = GetTime;</c> for <c>delegate Metre Measure();</c>.
        /// </summary>
        /// <remarks>
        ///     The delegate side comes from a source delegate declaration or from the aliases that a generic delegate
        ///     type writes, as for a lambda. A return conflict is QNT004 and a parameter conflict is QNT003, both on the
        ///     method group. A lambda reports QNT004 on its returned expression, and a method group has no such
        ///     expression. The delegate return is the value that the method returns, and the delegate parameter is
        ///     the argument that the method receives. Both sides must have a known quantity, because a plain
        ///     <c>float</c> on either side is not a claim.
        /// </remarks>
        internal void AnalyzeDelegateCreation(OperationAnalysisContext context)
        {
            var creation = (IDelegateCreationOperation)context.Operation;
            if (creation.Target is not IMethodReferenceOperation reference ||
                creation.Type is not INamedTypeSymbol { DelegateInvokeMethod: { } invoke } delegateType)
                return;

            var method = reference.Method;
            var written = GetDelegateTargetType(creation);
            var location = reference.Syntax.GetLocation();

            var expectedReturn = GetMethodReturnQuantity(invoke);
            if (!expectedReturn.IsKnown)
                expectedReturn = GetDelegateReturnQuantity(written, delegateType);

            var actualReturn = GetMethodReturnQuantity(method);
            if (!actualReturn.IsKnown && method.OriginalDefinition.ReturnType is ITypeParameterSymbol returnParameter)
                actualReturn = GetMethodGroupTypeArgumentQuantity(reference, returnParameter);

            if (AreIncompatible(expectedReturn, actualReturn))
            {
                context.ReportDiagnostic(
                    Diagnostic.Create(
                        Diagnostics.IncompatibleMethodGroupReturn,
                        location,
                        Text(actualReturn),
                        Text(expectedReturn),
                        Difference(expectedReturn, actualReturn, ValueFactor)));
            }

            if (method.Parameters.Length != invoke.Parameters.Length)
                return;

            for (var i = 0; i < method.Parameters.Length; i++)
            {
                var parameter = method.Parameters[i];
                if (parameter.RefKind != RefKind.None || invoke.Parameters[i].RefKind != RefKind.None)
                    continue;

                var expected = GetSymbolQuantity(parameter);
                if (!expected.IsKnown &&
                    method.OriginalDefinition.Parameters[i].Type is ITypeParameterSymbol parameterType)
                    expected = GetMethodGroupTypeArgumentQuantity(reference, parameterType);

                if (!expected.IsKnown)
                    continue;

                var supplied = GetSymbolQuantity(invoke.Parameters[i]);
                if (!supplied.IsKnown &&
                    invoke.OriginalDefinition.Parameters[i].Type is ITypeParameterSymbol typeParameter)
                    supplied = GetDelegateTypeArgumentQuantity(written, delegateType, typeParameter);

                if (!AreIncompatible(expected, supplied))
                    continue;

                context.ReportDiagnostic(
                    Diagnostic.Create(
                        Diagnostics.IncompatibleMethodGroupArgument,
                        location,
                        Text(supplied),
                        parameter.Name,
                        Text(expected),
                        Difference(expected, supplied, ValueFactor)));
            }
        }

        /// <summary>
        ///     Reads the alias that was written for a type parameter of the method behind a method group.
        /// </summary>
        /// <param name="reference">The method group, such as <c>Gen&lt;Second&gt;</c> or <c>gs.Get</c>.</param>
        /// <param name="typeParameter">A type parameter in the signature of the method.</param>
        /// <remarks>
        ///     Symbols erase the alias, so the quantity comes from syntax. A parameter of the method reads the explicit
        ///     type argument list of the method group. A parameter of the containing type reads the declared type of
        ///     the receiver, or the type that a static call writes. An inferred argument writes no alias, so the
        ///     result is unknown.
        /// </remarks>
        private QuantityValue GetMethodGroupTypeArgumentQuantity(
            IMethodReferenceOperation reference, ITypeParameterSymbol typeParameter)
        {
            if (typeParameter.TypeParameterKind == TypeParameterKind.Method)
            {
                var name = reference.Syntax switch
                {
                    GenericNameSyntax generic => generic,
                    MemberAccessExpressionSyntax { Name: GenericNameSyntax generic } => generic,
                    _ => null
                };

                return name is not null &&
                       name.TypeArgumentList.Arguments.Count == reference.Method.OriginalDefinition.TypeParameters.Length &&
                       typeParameter.Ordinal < name.TypeArgumentList.Arguments.Count
                    ? GetTypeSyntaxQuantity(name.TypeArgumentList.Arguments[typeParameter.Ordinal])
                    : QuantityValue.Unknown;
            }

            if (reference.Method.ContainingType is not { } owner)
                return QuantityValue.Unknown;

            TypeSyntax? written = null;
            if (reference.Instance is { } instance)
            {
                if (GetReferencedSymbol(instance) is { } symbol)
                    written = GetSymbolTypeSyntax(symbol);
            }
            else if (reference.Syntax is MemberAccessExpressionSyntax { Expression: TypeSyntax type })
            {
                written = type;
            }

            return GetDelegateTypeArgumentQuantity(written, owner, typeParameter);
        }

        internal void AnalyzeReturn(OperationAnalysisContext context)
        {
            var operation = (IReturnOperation)context.Operation;
            if (operation.ReturnedValue is null)
                return;

            // ContainingSymbol is the enclosing member. A return inside a lambda or local function belongs
            // to that inner function, so the code looks for it first.
            var function = GetEnclosingFunction(operation, out bool isLambda) ??
                           context.ContainingSymbol as IMethodSymbol;

            if (function is null)
                return;

            if (!function.IsAsync && IsCollectionFlow(function.ReturnType, operation.ReturnedValue))
            {
                var expectedElements = GetMethodElementQuantity(function);
                var actualElements = GetElementQuantity(operation.ReturnedValue, null);
                if (AreIncompatible(expectedElements, actualElements))
                {
                    context.ReportDiagnostic(
                        Diagnostic.Create(
                            Diagnostics.IncompatibleReturn,
                            operation.ReturnedValue.Syntax.GetLocation(),
                            CollectionProperties,
                            ElementsText(actualElements),
                            ElementsText(expectedElements),
                            Difference(expectedElements, actualElements, ValueFactor)));
                }

                return;
            }

            if (!function.IsAsync && ReportTupleLiteral(
                    context,
                    GetReturnTupleSyntax(function),
                    operation.ReturnedValue,
                    Diagnostics.IncompatibleReturn))
                return;

            var expected = GetReturnStatementQuantity(function);

            // A lambda that declares no quantity takes its return type from its delegate type. A source delegate
            // keeps the alias in its declaration. A generic delegate such as `Func<Metre>` keeps it in the type
            // argument that the target wrote.
            if (isLambda && !expected.IsKnown)
                expected = GetLambdaDelegateReturnQuantity(operation);

            if (isLambda && !expected.IsKnown)
                return;

            var actual = Infer(operation.ReturnedValue);
            if (IsIncompatibleAssignment(expected, actual))
            {
                context.ReportDiagnostic(
                    Diagnostic.Create(
                        Diagnostics.IncompatibleReturn,
                        operation.ReturnedValue.Syntax.GetLocation(),
                        AliasProperties("ValueAliases", actual),
                        Text(actual),
                        Text(expected),
                        Difference(expected, actual, ValueFactor)));
            }
        }

        internal void AnalyzeInvocation(OperationAnalysisContext context)
        {
            var operation = (IInvocationOperation)context.Operation;
            if (LaneVectors.IsVectorMethod(operation.TargetMethod))
            {
                AnalyzeVectorInvocation(context, operation);
                return;
            }

            if (IsTranscendental(operation.TargetMethod))
            {
                ReportNonDimensionless(context, operation, operation.Arguments);
                return;
            }

            if (IsMathMethod(operation.TargetMethod) && AnalyzeMath(context, operation))
                return;

            // CopySign(x, y) uses only the sign of y, so y can have any quantity.
            if (!IsQuantityPreservingMath(operation.TargetMethod) || IsCopySign(operation.TargetMethod))
                return;

            ReportArgumentMismatches(context, operation.TargetMethod, InferArguments(operation.Arguments));
        }

        /// <summary>
        ///     Reports every known argument whose quantity differs from the first known argument, as QNT003.
        /// </summary>
        /// <remarks>
        ///     The caller infers the arguments once with <see cref="InferArguments" />. This method reuses the
        ///     result for the QNT007 check too.
        /// </remarks>
        private void ReportArgumentMismatches(
            OperationAnalysisContext context, IMethodSymbol method, IReadOnlyList<VectorOperand> arguments)
        {
            ReportUncheckedArguments(context, method, arguments);
            var expected = QuantityValue.Unknown;
            foreach (var argument in arguments)
            {
                var actual = argument.Quantity;
                if (!actual.IsKnown)
                    continue;

                if (!expected.IsKnown)
                {
                    expected = actual;
                    continue;
                }

                if (AreIncompatible(expected, actual))
                {
                    context.ReportDiagnostic(
                        Diagnostic.Create(
                            Diagnostics.IncompatibleArgument,
                            argument.Value.Syntax.GetLocation(),
                            Text(actual),
                            argument.Name,
                            Text(expected),
                            Difference(expected, actual, ValueFactor)));
                }
            }
        }

        /// <summary>
        ///     Infers the quantity of each argument once, so that several checks can share the result.
        /// </summary>
        private List<VectorOperand> InferArguments(IEnumerable<IArgumentOperation> arguments)
        {
            return arguments
                .Select(argument => new VectorOperand(argument.Value, argument.Parameter?.Name ?? "value", Infer(argument.Value)))
                .ToList();
        }

        private void ReportUncheckedArguments(
            OperationAnalysisContext context, IMethodSymbol method, IReadOnlyList<VectorOperand> arguments)
        {
            ReportUnchecked(context, $"{method.ContainingType.Name}.{method.Name}", arguments);
        }

        /// <summary>
        ///     Applies the checks of <c>Pow</c>, <c>Atan2</c>, <c>Lerp</c>, and the fused multiply-add functions.
        /// </summary>
        /// <returns>
        ///     <see langword="true" /> when the method has its own rule, so the caller skips the other checks.
        /// </returns>
        private bool AnalyzeMath(OperationAnalysisContext context, IInvocationOperation operation)
        {
            var arguments = operation.Arguments.OrderBy(argument => argument.Parameter?.Ordinal ?? int.MaxValue)
                .ToList();
            switch (operation.TargetMethod.Name)
            {
                case "Pow" when arguments.Count == 2:
                    // A constant exponent gives the base a dimension or an unknown one. A variable exponent
                    // needs a pure number on both sides. A constant with no fraction gives a dimensioned base no
                    // unit, so the base must be dimensionless.
                    // An exponent beyond the range of the dimension model is silent, because the call is valid.
                    if (!TryGetConstant(arguments[1].Value, out double power))
                        ReportNonDimensionless(context, operation, arguments);
                    else if (ClassifyExponent(power, out _, out _) == ExponentShape.NotAFraction)
                        ReportNonDimensionless(context, operation, arguments.Take(1));

                    return true;
                case "Atan2" or "Atan2Pi" when arguments.Count == 2:
                    // Atan2(dy, dx) is an angle for two lengths, so the arguments need only match each other.
                    ReportArgumentMismatches(context, operation.TargetMethod, InferArguments(arguments));
                    return true;
                case "Lerp" when arguments.Count == 3:
                    ReportArgumentMismatches(context, operation.TargetMethod, InferArguments(arguments.Take(2)));
                    ReportNonDimensionless(context, operation, arguments.Skip(2));
                    return true;
                case "FusedMultiplyAdd" or "MultiplyAddEstimate" when arguments.Count == 3:
                {
                    var inferred = InferArguments(arguments);
                    ReportUncheckedArguments(context, operation.TargetMethod, inferred);
                    var product = inferred[0].Quantity.Multiply(inferred[1].Quantity);
                    var addend = inferred[2].Quantity;
                    if (AreIncompatible(product, addend))
                    {
                        context.ReportDiagnostic(
                            Diagnostic.Create(
                                Diagnostics.IncompatibleArgument,
                                arguments[2].Value.Syntax.GetLocation(),
                                Text(addend),
                                arguments[2].Parameter?.Name ?? "value",
                                Text(product),
                                Difference(product, addend, ValueFactor)));
                    }

                    return true;
                }
                default:
                    return false;
            }
        }

        private void ReportNonDimensionless(
            OperationAnalysisContext context, IInvocationOperation operation,
            IEnumerable<IArgumentOperation> arguments)
        {
            foreach (var argument in arguments)
            {
                var actual = Infer(argument.Value);
                if (!actual.IsKnown || actual.Dimensions!.IsScalar())
                    continue;

                context.ReportDiagnostic(
                    Diagnostic.Create(
                        Diagnostics.NonDimensionlessArgument,
                        argument.Value.Syntax.GetLocation(),
                        $"{operation.TargetMethod.ContainingType.Name}.{operation.TargetMethod.Name}",
                        Text(actual)));
            }
        }

        private void ReportAssignmentIfNeeded(
            OperationAnalysisContext context, IOperation targetOperation,
            IOperation valueOperation, Location location)
        {
            if (IsCollectionFlow(targetOperation.Type, valueOperation))
            {
                ReportElementAssignment(
                    context,
                    location,
                    GetElementQuantity(targetOperation, null),
                    GetElementQuantity(valueOperation, null));

                return;
            }

            if (ReportTupleLiteral(
                    context,
                    GetTupleSyntax(targetOperation),
                    valueOperation,
                    Diagnostics.IncompatibleAssignment))
                return;

            var target = Infer(targetOperation);
            var value = Infer(valueOperation);
            if (IsIncompatibleAssignment(target, value))
            {
                context.ReportDiagnostic(
                    Diagnostic.Create(
                        Diagnostics.IncompatibleAssignment,
                        location,
                        AliasProperties("ValueAliases", value),
                        Text(value),
                        Text(target),
                        Difference(target, value, ValueFactor)));
            }
        }

        /// <summary>
        ///     Computes the quantity state of an expression.
        /// </summary>
        /// <remarks>
        ///     Anything the analyzer cannot follow is <see cref="QuantityValue.Unknown" />. Inference never reports
        ///     errors itself.
        /// </remarks>
        private QuantityValue Infer(IOperation? operation)
        {
            if (operation is null)
                return QuantityValue.Unknown;

            switch (operation)
            {
                case IConversionOperation conversion:
                    // An alias cast is a claim, also through a user-defined conversion. QNT008 reports a target that
                    // disagrees with the operator return, so the cast is the only report. Without an alias target,
                    // the operator's declared return is the quantity.
                    if (GetCastTarget(conversion) is { IsKnown: true } claimed)
                        return claimed;

                    if (conversion.OperatorMethod is { } conversionMethod && IsQuantityConversion(conversionMethod))
                    {
                        var returned = GetMethodReturnQuantity(conversionMethod);
                        if (returned.IsKnown)
                            return returned;
                    }

                    return conversion.OperatorMethod is { } unitless && IsQuantityConversion(unitless)
                        ? QuantityValue.Unknown
                        : Infer(conversion.Operand);
                case IParenthesizedOperation parenthesized:
                    return Infer(parenthesized.Operand);
                case IUnaryOperation unary when unary.OperatorKind is UnaryOperatorKind.Plus or UnaryOperatorKind.Minus:
                    return Infer(unary.Operand);
                case ILocalReferenceOperation local:
                    return GetSymbolQuantity(local.Local);
                case IParameterReferenceOperation parameter:
                    return GetSymbolQuantity(parameter.Parameter);
                case IFieldReferenceOperation { Field.ContainingType.IsTupleType: true } tupleField:
                    return InferTupleField(tupleField);
                case IFieldReferenceOperation field:
                    return GetSymbolQuantity(field.Field);
                case IPropertyReferenceOperation property when property.Property.IsIndexer &&
                                                               LaneVectors.IsLaneVector(property.Instance?.Type):
                    // Every lane of a vector has the vector's quantity, so `v[i]` is the quantity of `v`.
                    return Infer(property.Instance);
                case IPropertyReferenceOperation property when property.Property.IsStatic &&
                                                               LaneVectors.IsLaneVector(property.Property.ContainingType) &&
                                                               property.Property.Name is "Zero" or "One":
                    // `Vector<float>.Zero` and `.One` are broadcast literals, like `0f` and `1f`.
                    return QuantityValue.LiteralScalar;
                case IObjectCreationOperation creation when LaneVectors.IsLaneVector(creation.Type):
                    return InferVectorCreation(creation);
                case IPropertyReferenceOperation property when property.Property.IsIndexer:
                {
                    // An indexer that declares its own quantity takes precedence over the element type.
                    var declared = GetSymbolQuantity(property.Property);
                    return declared.IsKnown ? declared : GetElementQuantity(property.Instance, property.Type);
                }
                case IPropertyReferenceOperation property:
                    return GetSymbolQuantity(property.Property);
                case IArrayElementReferenceOperation arrayElement:
                    return GetElementQuantity(arrayElement.ArrayReference, arrayElement.Type);
                case IInvocationOperation invocation:
                {
                    var declared = GetMethodReturnQuantity(invocation.TargetMethod);
                    if (declared.IsKnown)
                        return declared;

                    if (InferDelegateInvocation(invocation) is { IsKnown: true } delegateResult)
                        return delegateResult;

                    if (LaneVectors.IsVectorMethod(invocation.TargetMethod))
                        return InferVectorInvocation(invocation);

                    if (LaneVectors.IsElementReference(invocation.TargetMethod))
                    {
                        // `ref MemoryMarshal.GetArrayDataReference(values)` refers to an element of `values`.
                        var source = GetArgument(invocation, 0);
                        return invocation.TargetMethod.Name == "Add"
                            ? Infer(source)
                            : GetElementQuantity(source, invocation.Type);
                    }

                    if (IsMathMethod(invocation.TargetMethod) && InferMath(invocation) is { } math)
                        return math;

                    if (IsCopySign(invocation.TargetMethod))
                        return Infer(GetArgument(invocation, 0)).WithoutAffine();

                    if (IsTranscendental(invocation.TargetMethod))
                        return InferTranscendental(invocation);

                    if (IsQuantityPreservingMath(invocation.TargetMethod))
                    {
                        return PreserveQuantity(
                            invocation.Arguments.Select(argument => Infer(argument.Value)),
                            invocation.TargetMethod.Name != "Hypot");
                    }

                    return QuantityValue.Unknown;
                }
                case IAwaitOperation { Operation: IInvocationOperation awaited }:
                    return GetAwaitedQuantity(awaited.TargetMethod);
                case IBinaryOperation binary:
                    return InferBinary(binary);
                case IConditionalOperation conditional:
                    return Merge(Infer(conditional.WhenTrue), Infer(conditional.WhenFalse));
                case ISwitchExpressionOperation switchExpression:
                    return InferSwitchExpression(switchExpression);
                case IConditionalAccessOperation conditionalAccess:
                    return Infer(conditionalAccess.WhenNotNull);
                case ICoalesceOperation coalesce:
                    return Merge(Infer(coalesce.Value), Infer(coalesce.WhenNull));
                case IObjectOrCollectionInitializerOperation:
                case ILiteralOperation:
                case IDefaultValueOperation:
                    return QuantityValue.LiteralScalar;
                case IDeclarationExpressionOperation declaration:
                    return Infer(declaration.Expression);
                case IDiscardOperation:
                    return QuantityValue.LiteralScalar;
                default:
                    return QuantityValue.Unknown;
            }
        }

        /// <summary>
        ///     Merges the arms of a switch expression, skipping arms that throw.
        /// </summary>
        /// <remarks>
        ///     An unknown arm or a mismatch makes the result unknown, like <see cref="Merge" /> does for a conditional.
        /// </remarks>
        private QuantityValue InferSwitchExpression(ISwitchExpressionOperation operation)
        {
            QuantityValue result = default;
            var hasValue = false;
            foreach (var arm in operation.Arms)
            {
                if (IsThrow(arm.Value))
                    continue;

                var quantity = Infer(arm.Value);
                result = hasValue ? Merge(result, quantity) : quantity;
                hasValue = true;
            }

            return result;
        }

        private QuantityValue InferBinary(IBinaryOperation binary)
        {
            if (IsStringConcatenation(binary))
                return QuantityValue.Unknown;

            var left = Infer(binary.LeftOperand);
            var right = Infer(binary.RightOperand);
            return binary.OperatorKind switch
            {
                BinaryOperatorKind.Add => MergeSum(left, right, false),
                BinaryOperatorKind.Subtract => MergeSum(left, right, true),
                BinaryOperatorKind.Multiply => left.Multiply(right),
                BinaryOperatorKind.Divide => left.Divide(right),
                BinaryOperatorKind.And when LaneVectors.IsLaneVector(binary.Type) => MaskMerge(left, right),
                _ => QuantityValue.Unknown
            };
        }

        /// <summary>
        ///     Combines the operands of a bitwise AND on vectors.
        /// </summary>
        /// <remarks>
        ///     Vector code clears lanes with <c>value &amp; mask</c>. Each lane is then the value or zero, so the result
        ///     keeps the value's quantity. A mask is unknown, so the known operand wins. Two different known
        ///     quantities give unknown.
        /// </remarks>
        private static QuantityValue MaskMerge(QuantityValue left, QuantityValue right)
        {
            if (!left.IsKnown)
                return right.IsKnown ? right : QuantityValue.Unknown;

            if (!right.IsKnown)
                return left;

            return QuantityValue.AreCompatible(left, right) ? QuantityValue.Combine(left, right) : QuantityValue.Unknown;
        }

        /// <summary>
        ///     Infers <c>new Vector&lt;T&gt;(...)</c> and the same constructors on <c>Vector128&lt;T&gt;</c> and its
        ///     siblings.
        /// </summary>
        /// <remarks>
        ///     A scalar argument broadcasts, so the vector has the scalar's quantity and a literal stays a literal. An
        ///     array or span argument loads lanes, so the vector has the element quantity.
        /// </remarks>
        private QuantityValue InferVectorCreation(IObjectCreationOperation creation)
        {
            if (creation.Arguments.IsDefaultOrEmpty)
                return QuantityValue.LiteralScalar;

            if (creation.Constructor is not { } constructor)
                return QuantityValue.Unknown;

            var operands = GetVectorOperands(constructor, null, creation.Arguments);
            return operands.Count == 0 ? QuantityValue.Unknown : operands[0].Quantity;
        }

        private QuantityValue InferVectorInvocation(IInvocationOperation invocation)
        {
            var rule = LaneVectors.GetRule(invocation.TargetMethod);
            if (rule.Rule == VectorRule.Unknown)
                return QuantityValue.Unknown;

            var operands = GetVectorOperands(invocation.TargetMethod, invocation.Instance, invocation.Arguments);
            switch (rule.Rule)
            {
                case VectorRule.Same:
                    return PreserveQuantity(
                        operands.Select(operand => operand.Quantity), rule.KeepsAffine);
                case VectorRule.Mask when operands.Count == 2:
                    return MaskMerge(operands[0].Quantity, operands[1].Quantity);
                case VectorRule.First:
                    return operands.Count > 0 ? operands[0].Quantity.WithoutAffine() : QuantityValue.Unknown;
                case VectorRule.Multiply when operands.Count == 2:
                    return operands[0].Quantity.Multiply(operands[1].Quantity);
                case VectorRule.Divide when operands.Count == 2:
                    return operands[0].Quantity.Divide(operands[1].Quantity);
                case VectorRule.FusedMultiplyAdd when operands.Count == 3:
                    return MergeSum(
                        operands[0].Quantity.Multiply(operands[1].Quantity), operands[2].Quantity, false);
                case VectorRule.SquareRoot when operands.Count == 1:
                    return operands[0].Quantity.Root(2);
                default:
                    return QuantityValue.Unknown;
            }
        }

        /// <summary>
        ///     Lists the arguments of a vector call that carry lane values, with their quantities.
        /// </summary>
        /// <param name="method">The called method or constructor.</param>
        /// <param name="instance">The receiver of an instance method such as <c>Vector&lt;T&gt;.CopyTo</c>.</param>
        /// <param name="arguments">The call's arguments.</param>
        /// <remarks>
        ///     <see cref="LaneVectors.IsOperand" /> decides which parameters count. An array or span operand
        ///     contributes its element quantity. The list is in parameter order, after the receiver.
        /// </remarks>
        private List<VectorOperand> GetVectorOperands(
            IMethodSymbol method, IOperation? instance,
            ImmutableArray<IArgumentOperation> arguments)
        {
            var rule = LaneVectors.GetRule(method);
            var operands = new List<VectorOperand>();
            if (instance is not null && LaneVectors.IsLaneVector(instance.Type))
                operands.Add(new VectorOperand(instance, "this", Infer(instance)));

            foreach (var argument in arguments.OrderBy(item => item.Parameter?.Ordinal ?? int.MaxValue))
            {
                if (argument.Parameter is not { } parameter || !LaneVectors.IsOperand(method, parameter, rule))
                    continue;

                var quantity = LaneVectors.TryGetBufferElement(parameter.Type, out var elementType)
                    ? GetElementQuantity(argument.Value, elementType)
                    : Infer(argument.Value);

                operands.Add(new VectorOperand(argument.Value, parameter.Name, quantity));
            }

            return operands;
        }

        private void AnalyzeVectorInvocation(OperationAnalysisContext context, IInvocationOperation operation)
        {
            var rule = LaneVectors.GetRule(operation.TargetMethod);
            if (rule.Rule == VectorRule.Unknown)
                return;

            var operands = GetVectorOperands(operation.TargetMethod, operation.Instance, operation.Arguments);
            if (rule.Rule is VectorRule.Same or VectorRule.Compare or VectorRule.Multiply or VectorRule.Divide
                    or VectorRule.FusedMultiplyAdd)
            {
                ReportUnchecked(
                    context,
                    $"{operation.TargetMethod.ContainingType.Name}.{operation.TargetMethod.Name}",
                    operands);
            }

            switch (rule.Rule)
            {
                case VectorRule.Same:
                case VectorRule.Compare:
                    ReportOperandMismatches(context, operands);
                    return;
                case VectorRule.FusedMultiplyAdd when operands.Count == 3:
                {
                    var product = operands[0].Quantity.Multiply(operands[1].Quantity);
                    var addend = operands[2];
                    if (AreIncompatible(product, addend.Quantity))
                    {
                        context.ReportDiagnostic(
                            Diagnostic.Create(
                                Diagnostics.IncompatibleArgument,
                                addend.Value.Syntax.GetLocation(),
                                Text(addend.Quantity),
                                addend.Name,
                                Text(product),
                                Difference(product, addend.Quantity, ValueFactor)));
                    }

                    return;
                }
                case VectorRule.Store when operands.Count == 2:
                {
                    // A store is an assignment of every lane to an element of the destination.
                    var source = operands[0].Quantity;
                    var destination = operands[1].Quantity;
                    if (IsIncompatibleAssignment(destination, source))
                    {
                        context.ReportDiagnostic(
                            Diagnostic.Create(
                                Diagnostics.IncompatibleAssignment,
                                operation.Syntax.GetLocation(),
                                Text(source),
                                Text(destination),
                                Difference(destination, source, ValueFactor)));
                    }

                    return;
                }
                case VectorRule.Widen when operands.Count > 1:
                {
                    // Widen(source, out low, out high) assigns the source's lanes to both halves. Without this check
                    // the out variables would be unchecked claims, like an assignment from a raw value.
                    var source = operands[0].Quantity;
                    foreach (var destination in operands.Skip(1))
                    {
                        if (destination.Value is IDiscardOperation ||
                            !IsIncompatibleAssignment(destination.Quantity, source))
                            continue;

                        context.ReportDiagnostic(
                            Diagnostic.Create(
                                Diagnostics.IncompatibleAssignment,
                                destination.Value.Syntax.GetLocation(),
                                Text(source),
                                Text(destination.Quantity),
                                Difference(destination.Quantity, source, ValueFactor)));
                    }

                    return;
                }
            }
        }

        private void ReportOperandMismatches(OperationAnalysisContext context, List<VectorOperand> operands)
        {
            var expected = QuantityValue.Unknown;
            foreach (var operand in operands)
            {
                if (!operand.Quantity.IsKnown)
                    continue;

                if (!expected.IsKnown)
                {
                    expected = operand.Quantity;
                    continue;
                }

                if (AreIncompatible(expected, operand.Quantity))
                {
                    context.ReportDiagnostic(
                        Diagnostic.Create(
                            Diagnostics.IncompatibleArgument,
                            operand.Value.Syntax.GetLocation(),
                            Text(operand.Quantity),
                            operand.Name,
                            Text(expected),
                            Difference(expected, operand.Quantity, ValueFactor)));
                }
            }
        }

        /// <summary>
        ///     Reads the element quantity of an indexed or enumerated expression.
        /// </summary>
        /// <param name="operation">The array or collection that the code indexes.</param>
        /// <param name="resultType">
        ///     The type of the indexing expression. The syntax-derived quantity applies only when this type is the
        ///     alias target. Without the check, <c>ILookup&lt;string, Metre&gt;</c> would give its
        ///     <c>IEnumerable&lt;Metre&gt;</c> results a length.
        /// </param>
        private QuantityValue GetElementQuantity(IOperation? operation, ITypeSymbol? resultType)
        {
            operation = Unwrap(operation);

            // In `values?[0]` the indexed expression is a placeholder for the receiver of the `?`.
            if (operation is IConditionalAccessInstanceOperation)
            {
                var access = operation.Parent;
                while (access is not null and not IConditionalAccessOperation)
                    access = access.Parent;

                operation = Unwrap((access as IConditionalAccessOperation)?.Operation);
            }

            // `MemoryMarshal.Cast<Pascal, Vector<Pascal>>(pressures)` reinterprets elements without changing lanes.
            if (operation is IInvocationOperation cast && LaneVectors.IsLaneCast(cast.TargetMethod))
                return GetElementQuantity(GetArgument(cast, 0), cast.TargetMethod.TypeArguments[0]);

            if (operation is IInvocationOperation invocation)
            {
                return GetDeclaredQuantity(invocation.TargetMethod, ElementQuantityAttributeName, true, resultType);
            }

            // `[a, b]` holds the elements of the type that it converts to. The position or cast that gives the
            // target also names its alias.
            if (operation is not null && (int)operation.Kind == CollectionExpressionKind)
                return GetCollectionPosition(operation, null).Element;

            // `new Metre[3]` and `new List<Metre>()` hold the elements that the written type names.
            if (operation is IArrayCreationOperation or IObjectCreationOperation)
            {
                var created = operation.Syntax switch
                {
                    ArrayCreationExpressionSyntax array => array.Type.ElementType,
                    ObjectCreationExpressionSyntax { Type: { } type } => GetElementType(type, operation.Type),
                    _ => null
                };

                return GetTypeSyntaxQuantity(created, resultType);
            }

            ISymbol? symbol = operation switch
            {
                IFieldReferenceOperation field => field.Field,
                IPropertyReferenceOperation property => property.Property,
                IParameterReferenceOperation parameter => parameter.Parameter,
                ILocalReferenceOperation local => local.Local,
                _ => null
            };

            if (symbol is null)
                return QuantityValue.Unknown;

            var declared = GetDeclaredQuantity(symbol, ElementQuantityAttributeName, true, resultType);
            if (declared.IsKnown || symbol is not ILocalSymbol inferredLocal)
                return declared;

            return GetInferredLocalElementQuantity(inferredLocal, resultType);
        }

        private QuantityValue GetSymbolQuantity(ISymbol symbol)
        {
            var declared = GetDeclaredQuantity(symbol, QuantityAttributeName, false);
            if (declared.IsKnown)
                return declared;

            return symbol switch
            {
                ILocalSymbol local => GetInferredLocalQuantity(local),
                IParameterSymbol { ContainingSymbol: IMethodSymbol { MethodKind: MethodKind.AnonymousFunction } } lambdaParameter =>
                    GetLambdaParameterQuantity(lambdaParameter),
                _ => declared
            };
        }

        // Holds the locals being inferred on the current thread. Inference can recurse through other `var`
        // locals, and the analyzer runs on several threads, so the guard cannot be shared.
        [ThreadStatic] private static HashSet<ILocalSymbol>? t_inferring;

        // Caches finished inferences. Two threads can compute the same entry, and both get the same answer.
        private readonly ConcurrentDictionary<ILocalSymbol, QuantityValue> _inferredLocals =
            new(SymbolEqualityComparer.Default);

        /// <summary>
        ///     Reads the quantity of a <c>var</c> local from its initializer, or from the parameter for
        ///     <c>out var</c>.
        /// </summary>
        /// <param name="local">The local symbol.</param>
        /// <returns>
        ///     A known quantity when the initializer has one. A literal, an unknown value, or a local that is not
        ///     declared with <c>var</c> gives <see cref="QuantityValue.Unknown" />.
        /// </returns>
        /// <remarks>
        ///     The first initializer fixes the quantity. A cycle, which only invalid code can form, gives unknown.
        ///     A result computed inside a cycle is cached too, which is harmless because the code does not compile.
        /// </remarks>
        private QuantityValue GetInferredLocalQuantity(ILocalSymbol local)
        {
            if (_inferredLocals.TryGetValue(local, out var cached))
                return cached;

            var inferring = t_inferring ??= new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
            if (!inferring.Add(local))
                return QuantityValue.Unknown;

            try
            {
                var result = QuantityValue.Unknown;
                foreach (var syntaxReference in local.DeclaringSyntaxReferences)
                {
                    if (!_compilation.ContainsSyntaxTree(syntaxReference.SyntaxTree))
                        continue;

                    var semanticModel = _semanticModels.GetOrAdd(
                        syntaxReference.SyntaxTree, tree => _compilation.GetSemanticModel(tree));

                    var inferred = InferVarDeclaration(syntaxReference.GetSyntax(), semanticModel);
                    if (!inferred.IsKnown)
                        continue;

                    result = inferred;
                    break;
                }

                _inferredLocals[local] = result;
                return result;
            }
            finally
            {
                inferring.Remove(local);
            }
        }

        // Holds the locals whose element quantity is being inferred on the current thread. It is separate from
        // `t_inferring` because a local can be in the middle of both lookups at once.
        [ThreadStatic] private static HashSet<ILocalSymbol>? t_inferringElements;

        // Caches finished element inferences that have no expected type. A lookup with an expected type bypasses
        // the cache, because the same local can give a different answer for a different result type.
        private readonly ConcurrentDictionary<ILocalSymbol, QuantityValue> _inferredLocalElements =
            new(SymbolEqualityComparer.Default);

        /// <summary>
        ///     Reads the element quantity of a <c>var</c> local from the element quantity of its initializer.
        /// </summary>
        /// <param name="local">The local symbol.</param>
        /// <param name="resultType">See <see cref="GetElementQuantity" />.</param>
        /// <returns>
        ///     A known quantity when the initializer is a collection with an element quantity. A local that is not
        ///     declared with <c>var</c> gives <see cref="QuantityValue.Unknown" />.
        /// </returns>
        /// <remarks>
        ///     <c>var xs = metres;</c> makes <c>xs</c> a collection of lengths, like the scalar rule for
        ///     <c>var x = length;</c>. A cycle, which only invalid code can form, gives unknown.
        /// </remarks>
        private QuantityValue GetInferredLocalElementQuantity(ILocalSymbol local, ITypeSymbol? resultType)
        {
            if (resultType is null && _inferredLocalElements.TryGetValue(local, out var cached))
                return cached;

            var inferring = t_inferringElements ??= new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
            if (!inferring.Add(local))
                return QuantityValue.Unknown;

            try
            {
                var result = QuantityValue.Unknown;
                foreach (var syntaxReference in local.DeclaringSyntaxReferences)
                {
                    if (!_compilation.ContainsSyntaxTree(syntaxReference.SyntaxTree))
                        continue;

                    if (syntaxReference.GetSyntax() is not VariableDeclaratorSyntax
                        {
                            Parent: VariableDeclarationSyntax declaration, Initializer: { } initializer
                        } || !IsVarType(declaration.Type))
                        continue;

                    var semanticModel = _semanticModels.GetOrAdd(
                        syntaxReference.SyntaxTree, tree => _compilation.GetSemanticModel(tree));

                    var expression = initializer.Value is RefExpressionSyntax reference
                        ? reference.Expression
                        : initializer.Value;

                    var inferred = GetElementQuantity(semanticModel.GetOperation(expression), resultType);
                    if (!inferred.IsKnown)
                        continue;

                    result = inferred;
                    break;
                }

                if (resultType is null)
                    _inferredLocalElements[local] = result;

                return result;
            }
            finally
            {
                inferring.Remove(local);
            }
        }

        private QuantityValue InferVarDeclaration(SyntaxNode syntax, SemanticModel semanticModel)
        {
            switch (syntax)
            {
                case VariableDeclaratorSyntax
                {
                    Parent: VariableDeclarationSyntax declaration, Initializer: { } initializer
                } when IsVarType(declaration.Type):
                {
                    // `ref var r = ref x;` has the quantity of `x`.
                    var expression = initializer.Value is RefExpressionSyntax reference
                        ? reference.Expression
                        : initializer.Value;

                    var value = Infer(semanticModel.GetOperation(expression));
                    return value.IsKnown ? value : QuantityValue.Unknown;
                }
                case SingleVariableDesignationSyntax
                {
                    Parent: DeclarationExpressionSyntax
                    {
                        Parent: ArgumentSyntax { Parent: ArgumentListSyntax { Parent: { } call } }
                    } expression
                } when IsVarType(expression.Type):
                {
                    var arguments = semanticModel.GetOperation(call) switch
                    {
                        IInvocationOperation invocation => invocation.Arguments,
                        IObjectCreationOperation creation => creation.Arguments,
                        _ => default
                    };

                    if (arguments.IsDefault)
                        return QuantityValue.Unknown;

                    foreach (var argument in arguments)
                    {
                        if (argument.Parameter is { RefKind: RefKind.Out } parameter &&
                            argument.Value.Syntax == expression)
                            return GetSymbolQuantity(parameter);
                    }

                    return QuantityValue.Unknown;
                }
                case ForEachStatementSyntax forEach when IsVarType(forEach.Type):
                {
                    // The loop variable has the quantity of the elements. The element type keeps a `KeyValuePair`
                    // of a dictionary from taking the quantity of its values.
                    var info = semanticModel.GetForEachStatementInfo(forEach);
                    var value = GetElementQuantity(semanticModel.GetOperation(forEach.Expression), info.ElementType);
                    return value.IsKnown ? value : QuantityValue.Unknown;
                }
                case SingleVariableDesignationSyntax { Parent: VarPatternSyntax pattern }:
                {
                    var value = semanticModel.GetOperation(pattern) is { } operation
                        ? GetPatternInputQuantity(operation)
                        : QuantityValue.Unknown;
                    return value.IsKnown ? value : QuantityValue.Unknown;
                }
                case SingleVariableDesignationSyntax designation when
                    TryGetDeconstructionPath(designation, out var source, out var path):
                {
                    var value = source switch
                    {
                        AssignmentExpressionSyntax assignment when
                            semanticModel.GetOperation(assignment) is IDeconstructionAssignmentOperation operation =>
                            InferTupleElement(operation.Value, path),
                        ForEachVariableStatementSyntax forEach => GetTupleTypeQuantity(
                            GetForEachElementTuple(forEach, semanticModel), path, 0),
                        _ => QuantityValue.Unknown
                    };

                    return value.IsKnown ? value : QuantityValue.Unknown;
                }
                default:
                    return QuantityValue.Unknown;
            }
        }

        /// <summary>
        ///     Finds the deconstruction that declares a <c>var</c> variable, and the position of the variable in it.
        /// </summary>
        /// <param name="designation">The variable, such as <c>d</c> in <c>var (d, t) = pair;</c>.</param>
        /// <param name="source">The deconstruction assignment, or the <c>foreach</c> that deconstructs its element.</param>
        /// <param name="path">The tuple element indexes from the outside in. <c>var (a, (b, c))</c> gives 1, 0 for b.</param>
        /// <returns>
        ///     <see langword="false" /> when the variable is not <c>var</c>, so an explicit alias type applies, or
        ///     when it is not part of a deconstruction.
        /// </returns>
        private static bool TryGetDeconstructionPath(
            SingleVariableDesignationSyntax designation, out SyntaxNode source,
            out List<int> path)
        {
            source = null!;
            path = new List<int>();
            SyntaxNode child = designation;
            var declared = false;
            while (child.Parent is { } parent)
            {
                switch (parent)
                {
                    case ParenthesizedVariableDesignationSyntax parenthesized:
                        path.Add(parenthesized.Variables.IndexOf((VariableDesignationSyntax)child));
                        break;
                    case DeclarationExpressionSyntax declaration when !declared:
                        if (!IsVarType(declaration.Type))
                            return false;

                        declared = true;
                        break;
                    case ArgumentSyntax { Parent: TupleExpressionSyntax tuple } argument when declared:
                        path.Add(tuple.Arguments.IndexOf(argument));
                        child = tuple;
                        continue;
                    case AssignmentExpressionSyntax { Left: var left } found when declared && left == child:
                        source = found;
                        path.Reverse();
                        return true;
                    case ForEachVariableStatementSyntax { Variable: var variable } loop when declared && variable == child:
                        source = loop;
                        path.Reverse();
                        return true;
                    default:
                        return false;
                }

                child = parent;
            }

            return false;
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
            if (context.Operation is IForEachLoopOperation { Syntax: ForEachVariableStatementSyntax variableSyntax } deconstructing)
            {
                AnalyzeDeconstructingForEach(context, deconstructing, variableSyntax);
                return;
            }

            if (context.Operation is not IForEachLoopOperation { Syntax: ForEachStatementSyntax syntax } loop ||
                IsVarType(syntax.Type))
                return;

            var target = GetTypeSyntaxQuantity(syntax.Type);

            // A `float` loop variable drops the unit. Other types, such as `object`, are not a quantity claim.
            if (!target.IsKnown && !IsNumeric(loop.Locals.FirstOrDefault()?.Type))
                return;

            var semanticModel = _semanticModels.GetOrAdd(syntax.SyntaxTree, tree => _compilation.GetSemanticModel(tree));
            var elementType = semanticModel.GetForEachStatementInfo(syntax).ElementType;
            var value = GetElementQuantity(loop.Collection, elementType);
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
        ///     Finds the element tuple type of the collection that a deconstructing <c>foreach</c> loops over.
        /// </summary>
        /// <returns>
        ///     The tuple type as written, or <see langword="null" /> when the elements are not tuples, as in a
        ///     dictionary of <c>KeyValuePair</c> entries.
        /// </returns>
        private TupleTypeSyntax? GetForEachElementTuple(ForEachVariableStatementSyntax syntax, SemanticModel semanticModel)
        {
            if (semanticModel.GetForEachStatementInfo(syntax).ElementType is not { IsTupleType: true })
                return null;

            return GetElementTupleSyntax(semanticModel.GetOperation(syntax.Expression));
        }

        /// <summary>
        ///     Reports QNT002 for each explicitly typed variable of a deconstructing <c>foreach</c> whose
        ///     quantity differs from the matching element of the collection.
        /// </summary>
        private void AnalyzeDeconstructingForEach(
            OperationAnalysisContext context, IForEachLoopOperation loop, ForEachVariableStatementSyntax syntax)
        {
            var semanticModel = _semanticModels.GetOrAdd(syntax.SyntaxTree, tree => _compilation.GetSemanticModel(tree));
            var elementTuple = GetForEachElementTuple(syntax, semanticModel);
            if (elementTuple is null)
                return;

            CheckDeconstructionTarget(
                context, loop.LoopControlVariable, path => GetTupleTypeQuantity(elementTuple, path, 0), new List<int>());
        }

        /// <summary>
        ///     Reports QNT002 when <c>x is Metre m</c> names an alias that differs from the known quantity of
        ///     <c>x</c>.
        /// </summary>
        /// <remarks>
        ///     An unknown input is a claim, like a cast. A pattern nested in a property or positional pattern takes
        ///     the quantity of the matched member, <c>Deconstruct</c> parameter, or tuple element.
        /// </remarks>
        internal void AnalyzeDeclarationPattern(OperationAnalysisContext context)
        {
            var pattern = (IDeclarationPatternOperation)context.Operation;
            if (pattern.Syntax is not DeclarationPatternSyntax syntax)
                return;

            var target = GetTypeSyntaxQuantity(syntax.Type);
            if (!target.IsKnown)
                return;

            var value = GetPatternInputQuantity(pattern);
            if (!AreIncompatible(target, value))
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
        ///     Returns the quantity of the value that a pattern matches.
        /// </summary>
        /// <param name="pattern">A declaration pattern, a <c>var</c> pattern, or any pattern that can nest one.</param>
        /// <returns>
        ///     The quantity of the input value, of the matched member in a property pattern, of the
        ///     <c>Deconstruct</c> parameter or tuple element in a positional pattern, or
        ///     <see cref="QuantityValue.Unknown" />.
        /// </returns>
        /// <remarks>
        ///     The pattern can be the right side of <c>is</c>, a <c>case</c> label, or a switch expression arm.
        ///     An <c>and</c> pattern, an <c>or</c> pattern, and <c>not</c> pass the input to the pattern inside.
        ///     Parentheses leave no operation. C# allows a declaration under <c>and</c> and under a top-level
        ///     <c>not</c>, as in <c>nullableLength is not Metre m</c>.
        /// </remarks>
        private QuantityValue GetPatternInputQuantity(IOperation pattern)
        {
            var parent = SkipTransparentPatterns(pattern, out var child);
            if (GetPatternValue(parent) is { } value)
                return Infer(value);

            if (parent is not IRecursivePatternOperation recursive ||
                child is not IPatternOperation childPattern ||
                recursive.DeconstructionSubpatterns.IndexOf(childPattern) is not (var index and >= 0))
                return QuantityValue.Unknown;

            if (recursive.DeconstructSymbol is IMethodSymbol deconstruct)
            {
                // An extension `Deconstruct` lists the receiver as its first parameter.
                var offset = deconstruct.IsExtensionMethod ? 1 : 0;
                return index + offset < deconstruct.Parameters.Length
                    ? GetSymbolQuantity(deconstruct.Parameters[index + offset])
                    : QuantityValue.Unknown;
            }

            // A tuple pattern reads the element of the matched tuple. A nested one adds an index to the path.
            var path = new List<int> { index };
            var holder = (IOperation)recursive;
            while (true)
            {
                parent = SkipTransparentPatterns(holder, out child);
                if (parent is IRecursivePatternOperation { DeconstructSymbol: null } outer &&
                    child is IPatternOperation outerChild &&
                    outer.DeconstructionSubpatterns.IndexOf(outerChild) is var outerIndex and >= 0)
                {
                    path.Insert(0, outerIndex);
                    holder = outer;
                    continue;
                }

                return GetPatternValue(parent) is { } root ? InferTupleElement(root, path) : QuantityValue.Unknown;
            }
        }

        private static IOperation? SkipTransparentPatterns(IOperation pattern, out IOperation child)
        {
            child = pattern;
            var parent = pattern.Parent;
            while (parent is IBinaryPatternOperation or INegatedPatternOperation)
            {
                child = parent;
                parent = parent.Parent;
            }

            return parent;
        }

        private static IOperation? GetPatternValue(IOperation? parent)
        {
            return parent switch
            {
                IIsPatternOperation isPattern => isPattern.Value,
                IPatternCaseClauseOperation { Parent: ISwitchCaseOperation { Parent: ISwitchOperation switchOperation } } =>
                    switchOperation.Value,
                ISwitchExpressionArmOperation { Parent: ISwitchExpressionOperation switchExpression } =>
                    switchExpression.Value,
                IPropertySubpatternOperation subpattern => subpattern.Member,
                _ => null
            };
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
            var function = GetEnclosingFunction(operation, out _) ?? context.ContainingSymbol as IMethodSymbol;
            if (function is null || operation.ReturnedValue is null)
                return;

            var expected = function.MethodKind == MethodKind.PropertyGet && function.AssociatedSymbol is { } property
                ? GetSymbolElementQuantity(property)
                : GetMethodElementQuantity(function);

            var actual = Infer(operation.ReturnedValue);
            if (!IsIncompatibleAssignment(expected, actual) || !expected.IsKnown)
                return;

            context.ReportDiagnostic(
                Diagnostic.Create(
                    Diagnostics.IncompatibleReturn,
                    operation.ReturnedValue.Syntax.GetLocation(),
                    Text(actual),
                    Text(expected),
                    Difference(expected, actual, ValueFactor)));
        }

        private QuantityValue GetMethodElementQuantity(IMethodSymbol method)
        {
            return GetDeclaredQuantity(method, ElementQuantityAttributeName, true);
        }

        /// <summary>
        ///     Reports QNT002 for each variable of a deconstruction whose quantity differs from the tuple element.
        /// </summary>
        /// <remarks>
        ///     The right side is a tuple literal or an expression with a declared alias tuple type, such as a call.
        ///     A <c>var</c> variable takes the element quantity, so it never reports.
        /// </remarks>
        internal void AnalyzeDeconstruction(OperationAnalysisContext context)
        {
            var operation = (IDeconstructionAssignmentOperation)context.Operation;
            CheckDeconstructionTarget(
                context, operation.Target, path => InferTupleElement(operation.Value, path), new List<int>());
        }

        private void CheckDeconstructionTarget(
            OperationAnalysisContext context, IOperation target, Func<List<int>, QuantityValue> valueAt,
            List<int> path)
        {
            switch (target)
            {
                case IDeclarationExpressionOperation { Expression: ITupleOperation inner }:
                    CheckDeconstructionTarget(context, inner, valueAt, path);
                    return;
                case ITupleOperation tuple:
                    for (var i = 0; i < tuple.Elements.Length; i++)
                    {
                        path.Add(i);
                        CheckDeconstructionTarget(context, tuple.Elements[i], valueAt, path);
                        path.RemoveAt(path.Count - 1);
                    }

                    return;
                case IDiscardOperation:
                    return;
            }

            var expected = Infer(target);
            if (!expected.IsKnown && !IsNumeric(target.Type))
                return;

            var actual = valueAt(path);
            if (!IsIncompatibleAssignment(expected, actual))
                return;

            context.ReportDiagnostic(
                Diagnostic.Create(
                    Diagnostics.IncompatibleAssignment,
                    target.Syntax.GetLocation(),
                    Text(actual),
                    Text(expected),
                    Difference(expected, actual, ValueFactor)));
        }

        /// <summary>
        ///     Reports each element of a tuple value whose quantity differs from the element of the target tuple
        ///     type.
        /// </summary>
        /// <param name="context">The analysis context.</param>
        /// <param name="type">The target type as written, or <see langword="null" /> when it is not a tuple.</param>
        /// <param name="value">The assigned, passed, or returned expression.</param>
        /// <param name="descriptor">QNT002 for an assignment or initializer, QNT003 for an argument, QNT004 for a return.</param>
        /// <param name="parameterName">The parameter name for QNT003, or <see langword="null" /> for the others.</param>
        /// <returns>
        ///     <see langword="true" /> when the value is a tuple that this method checked, so the caller skips the
        ///     scalar check.
        /// </returns>
        /// <remarks>
        ///     An element that names an alias is checked against the value. A plain numeric element follows the scalar
        ///     rule, see <see cref="IsIncompatibleTupleElement" />. A literal reports on the element. A variable or a call has no syntax for one element, so it reports
        ///     once per mismatched position on the whole value. The reports have no code fix, because the fix would
        ///     have to retype one tuple element.
        /// </remarks>
        private bool ReportTupleLiteral(
            OperationAnalysisContext context, TupleTypeSyntax? type, IOperation value, DiagnosticDescriptor descriptor,
            string? parameterName = null)
        {
            if (type is null)
                return false;

            if (Unwrap(value) is not ITupleOperation tuple)
            {
                if (Unwrap(value)?.Type is not INamedTypeSymbol { IsTupleType: true })
                    return false;

                ReportTupleValue(context, type, value, descriptor, parameterName, new List<int>());
                return true;
            }

            for (var i = 0; i < tuple.Elements.Length && i < type.Elements.Count; i++)
            {
                var elementType = StripNullableAndRef(type.Elements[i].Type);
                var element = tuple.Elements[i];
                if (elementType is TupleTypeSyntax nested)
                {
                    ReportTupleLiteral(context, nested, element, descriptor, parameterName);
                    continue;
                }

                var expected = GetTypeSyntaxQuantity(elementType);
                var actual = Infer(element);
                if (!IsIncompatibleTupleElement(expected, actual, elementType, descriptor))
                    continue;

                ReportTupleElement(context, descriptor, parameterName, element.Syntax.GetLocation(), expected, actual);
            }

            return true;
        }

        /// <summary>
        ///     Reports each position of a tuple that is not a literal, such as a variable or a call, whose quantity
        ///     differs from the target tuple type.
        /// </summary>
        /// <param name="context">The analysis context.</param>
        /// <param name="expected">The target tuple type as written.</param>
        /// <param name="value">The value expression, which locates the report.</param>
        /// <param name="descriptor">See <see cref="ReportTupleLiteral" />.</param>
        /// <param name="parameterName">See <see cref="ReportTupleLiteral" />.</param>
        /// <param name="path">The element indexes of <paramref name="expected" /> inside the whole value.</param>
        /// <remarks>
        ///     The value side comes from <see cref="InferTupleElement" />, so it covers declared tuple types and
        ///     <c>var</c> tuple locals. A position is checked only when the target names an alias. An unknown value
        ///     is a claim.
        /// </remarks>
        private void ReportTupleValue(
            OperationAnalysisContext context, TupleTypeSyntax expected, IOperation value,
            DiagnosticDescriptor descriptor, string? parameterName, List<int> path)
        {
            for (var i = 0; i < expected.Elements.Count; i++)
            {
                path.Add(i);
                var expectedType = StripNullableAndRef(expected.Elements[i].Type);
                if (expectedType is TupleTypeSyntax expectedNested)
                {
                    ReportTupleValue(context, expectedNested, value, descriptor, parameterName, path);
                }
                else
                {
                    var target = GetTypeSyntaxQuantity(expectedType);
                    var actual = InferTupleElement(value, path);
                    if (IsIncompatibleTupleElement(target, actual, expectedType, descriptor))
                        ReportTupleElement(context, descriptor, parameterName, value.Syntax.GetLocation(), target, actual);
                }

                path.RemoveAt(path.Count - 1);
            }
        }

        /// <summary>
        ///     Decides whether a value conflicts with one element of a target tuple type.
        /// </summary>
        /// <param name="expected">The quantity of the alias that the element names, or unknown.</param>
        /// <param name="actual">The quantity of the value at that position.</param>
        /// <param name="elementType">The element type as written.</param>
        /// <param name="descriptor">QNT002, QNT003, or QNT004, which tells the position.</param>
        /// <remarks>
        ///     A plain numeric element follows the scalar rule. <c>(Metre, float) t = (d, time);</c> is QNT002 for
        ///     the same reason that <c>float x = time;</c> is, because the element drops the unit. An argument
        ///     position is silent, because a plain <c>float</c> parameter accepts any quantity.
        /// </remarks>
        private bool IsIncompatibleTupleElement(
            QuantityValue expected, QuantityValue actual, TypeSyntax? elementType, DiagnosticDescriptor descriptor)
        {
            if (expected.IsKnown)
                return IsIncompatibleAssignment(expected, actual);

            return descriptor != Diagnostics.IncompatibleArgument &&
                   IsIncompatibleAssignment(expected, actual) &&
                   IsNumericTypeSyntax(elementType);
        }

        private bool IsNumericTypeSyntax(TypeSyntax? type)
        {
            if (type is null || !_compilation.ContainsSyntaxTree(type.SyntaxTree))
                return false;

            var semanticModel = _semanticModels.GetOrAdd(type.SyntaxTree, tree => _compilation.GetSemanticModel(tree));
            return IsNumeric(semanticModel.GetTypeInfo(type).Type);
        }

        private void ReportTupleElement(
            OperationAnalysisContext context, DiagnosticDescriptor descriptor, string? parameterName, Location location,
            QuantityValue expected, QuantityValue actual)
        {
            var arguments = parameterName is null
                ? new object?[] { Text(actual), Text(expected), Difference(expected, actual, ValueFactor) }
                : new object?[] { Text(actual), parameterName, Text(expected), Difference(expected, actual, ValueFactor) };

            context.ReportDiagnostic(Diagnostic.Create(descriptor, location, arguments));
        }

        /// <summary>
        ///     Reads the quantity of <c>t.Item1</c> or <c>t.Distance</c> from the tuple type that <c>t</c> declares.
        /// </summary>
        private QuantityValue InferTupleField(IFieldReferenceOperation operation)
        {
            if (GetTupleElementIndex(operation.Field) is not { } index)
                return QuantityValue.Unknown;

            return InferTupleElement(operation.Instance, new[] { index });
        }

        /// <summary>
        ///     Reads the quantity of one element of a tuple expression.
        /// </summary>
        /// <param name="value">
        ///     A tuple literal, a <c>var</c> tuple local, or an expression whose declared type is a tuple of aliases.
        /// </param>
        /// <param name="path">The element indexes from the outside in, one per nesting level.</param>
        /// <returns>The quantity, or <see cref="QuantityValue.Unknown" /> when the tuple has no declared aliases.</returns>
        /// <remarks>
        ///     A <c>var</c> tuple local has no written type. The method reads its initializer instead, so
        ///     <c>var t = (distance, time);</c> gives <c>t.Item1</c> the quantity of <c>distance</c>.
        /// </remarks>
        private QuantityValue InferTupleElement(IOperation? value, IReadOnlyList<int> path)
        {
            if (path.Count == 0)
                return QuantityValue.Unknown;

            // `t.Item2.Item1` reads the first element of the second element of `t`.
            value = UnwrapParentheses(value);
            if (value is IFieldReferenceOperation { Field.ContainingType.IsTupleType: true } tupleField &&
                GetTupleElementIndex(tupleField.Field) is { } outer)
                return InferTupleElement(tupleField.Instance, new[] { outer }.Concat(path).ToList());

            var depth = 0;
            for (var guard = 0; guard < MaxTupleResolveDepth; guard++)
            {
                value = ResolveVarTuple(value);
                if (value is not ITupleOperation tuple)
                    break;

                if (path[depth] >= tuple.Elements.Length)
                    return QuantityValue.Unknown;

                var element = tuple.Elements[path[depth]];
                if (depth == path.Count - 1)
                    return Infer(element);

                value = element;
                depth++;
            }

            return GetTupleTypeQuantity(GetTupleSyntax(value), path, depth);
        }

        private const int MaxTupleResolveDepth = 16;

        /// <summary>
        ///     Reads the quantity at a position of a written tuple type.
        /// </summary>
        /// <param name="type">The tuple type as written, or <see langword="null" />.</param>
        /// <param name="path">The element indexes from the outside in.</param>
        /// <param name="depth">The index in <paramref name="path" /> that applies to <paramref name="type" />.</param>
        private QuantityValue GetTupleTypeQuantity(TupleTypeSyntax? type, IReadOnlyList<int> path, int depth)
        {
            for (; type is not null && depth < path.Count; depth++)
            {
                if (path[depth] >= type.Elements.Count)
                    return QuantityValue.Unknown;

                var elementType = StripNullableAndRef(type.Elements[path[depth]].Type);
                if (depth == path.Count - 1)
                    return GetTypeSyntaxQuantity(elementType);

                type = elementType as TupleTypeSyntax;
            }

            return QuantityValue.Unknown;
        }

        /// <summary>
        ///     Replaces a reference to a <c>var</c> tuple local with the initializer of the local.
        /// </summary>
        /// <remarks>
        ///     A <c>var</c> local that was assigned after its declaration keeps the quantities of the initializer,
        ///     like the scalar rule for <c>var x = length;</c>. Any other operation comes back unchanged.
        /// </remarks>
        private IOperation? ResolveVarTuple(IOperation? value)
        {
            for (var guard = 0; guard < MaxTupleResolveDepth; guard++)
            {
                value = UnwrapParentheses(value);
                if (value is not ILocalReferenceOperation { Local: { Type.IsTupleType: true } local })
                    return value;

                var initializer = GetVarInitializer(local);
                if (initializer is null)
                    return value;

                value = initializer;
            }

            return value;
        }

        /// <summary>
        ///     Returns the initializer of a <c>var</c> local, or <see langword="null" /> for any other local.
        /// </summary>
        private IOperation? GetVarInitializer(ILocalSymbol local)
        {
            foreach (var syntaxReference in local.DeclaringSyntaxReferences)
            {
                if (!_compilation.ContainsSyntaxTree(syntaxReference.SyntaxTree))
                    continue;

                if (syntaxReference.GetSyntax() is not VariableDeclaratorSyntax
                    {
                        Parent: VariableDeclarationSyntax declaration, Initializer: { } initializer
                    } || !IsVarType(declaration.Type))
                    continue;

                var semanticModel = _semanticModels.GetOrAdd(
                    syntaxReference.SyntaxTree, tree => _compilation.GetSemanticModel(tree));

                var expression = initializer.Value is RefExpressionSyntax reference
                    ? reference.Expression
                    : initializer.Value;

                return semanticModel.GetOperation(expression);
            }

            return null;
        }

        /// <summary>
        ///     Finds the element tuple type, as written, of a collection expression.
        /// </summary>
        /// <param name="collection">An array or generic collection whose elements are tuples.</param>
        /// <returns>
        ///     The tuple type of the elements, or <see langword="null" /> when the collection does not write one.
        /// </returns>
        /// <remarks>
        ///     A <c>var</c> local follows its initializer. A call to a method gives the element type that the
        ///     return type writes.
        /// </remarks>
        private TupleTypeSyntax? GetElementTupleSyntax(IOperation? collection)
        {
            for (var guard = 0; guard < MaxTupleResolveDepth; guard++)
            {
                collection = Unwrap(collection);
                switch (collection)
                {
                    case IArrayCreationOperation or IObjectCreationOperation:
                    {
                        var created = collection.Syntax switch
                        {
                            ArrayCreationExpressionSyntax array => array.Type.ElementType,
                            ObjectCreationExpressionSyntax { Type: { } type } => GetElementType(type, collection.Type),
                            _ => null
                        };

                        return StripNullableAndRef(created) as TupleTypeSyntax;
                    }
                    case ILocalReferenceOperation local when GetVarInitializer(local.Local) is { } initializer:
                        collection = initializer;
                        continue;
                }

                ISymbol? symbol = collection switch
                {
                    ILocalReferenceOperation local => local.Local,
                    IParameterReferenceOperation parameter => parameter.Parameter,
                    IFieldReferenceOperation field => field.Field,
                    IPropertyReferenceOperation { Property.IsIndexer: false } property => property.Property,
                    IInvocationOperation invocation => invocation.TargetMethod,
                    _ => null
                };

                if (symbol is null)
                    return null;

                foreach (var reference in symbol.DeclaringSyntaxReferences)
                {
                    if (!_compilation.ContainsSyntaxTree(reference.SyntaxTree))
                        continue;

                    var declared = StripNullableAndRef(GetDeclaredType(reference.GetSyntax()));
                    var element = declared is null
                        ? null
                        : StripNullableAndRef(GetElementType(declared, GetDeclaredSymbolType(symbol)));
                    if (element is TupleTypeSyntax tuple)
                        return tuple;
                }

                return null;
            }

            return null;
        }

        private static IOperation? UnwrapParentheses(IOperation? operation)
        {
            operation = Unwrap(operation);
            while (operation is IParenthesizedOperation parenthesized)
                operation = Unwrap(parenthesized.Operand);

            return operation;
        }

        /// <summary>
        ///     Returns the zero-based index of a field of a tuple type, or <see langword="null" /> beyond
        ///     <c>Item7</c>.
        /// </summary>
        private static int? GetTupleElementIndex(IFieldSymbol field)
        {
            var name = (field.CorrespondingTupleField ?? field).Name;
            return name.Length == 5 && name.StartsWith("Item", StringComparison.Ordinal) && name[4] is >= '1' and <= '7'
                ? name[4] - '1'
                : null;
        }

        /// <summary>
        ///     Finds the tuple type that a symbol declares, as written.
        /// </summary>
        /// <remarks>
        ///     The aliases are erased in the symbol, so only the syntax of a local, parameter, field, property, or
        ///     method return shows them. A tuple element of a tuple is followed too. A <c>var</c> local has no
        ///     written type, so it gives <see langword="null" />.
        /// </remarks>
        private TupleTypeSyntax? GetTupleSyntax(IOperation? operation)
        {
            operation = UnwrapParentheses(operation);
            switch (operation)
            {
                case ILocalReferenceOperation local:
                    return GetDeclaredTupleSyntax(local.Local);
                case IParameterReferenceOperation parameter:
                    return GetDeclaredTupleSyntax(parameter.Parameter);
                case IFieldReferenceOperation { Field.ContainingType.IsTupleType: true } tupleField:
                {
                    var outer = GetTupleSyntax(tupleField.Instance);
                    return GetTupleElementIndex(tupleField.Field) is { } index && outer is not null &&
                           index < outer.Elements.Count
                        ? StripNullableAndRef(outer.Elements[index].Type) as TupleTypeSyntax
                        : null;
                }
                case IFieldReferenceOperation field:
                    return GetDeclaredTupleSyntax(field.Field);
                case IPropertyReferenceOperation { Property.IsIndexer: false } property:
                    return GetDeclaredTupleSyntax(property.Property);
                case IInvocationOperation invocation:
                    return GetReturnTupleSyntax(invocation.TargetMethod);
                default:
                    return null;
            }
        }

        private TupleTypeSyntax? GetReturnTupleSyntax(IMethodSymbol method)
        {
            return GetDeclaredTupleSyntax(
                method.MethodKind == MethodKind.PropertyGet && method.AssociatedSymbol is { } property
                    ? property
                    : method);
        }

        private TupleTypeSyntax? GetDeclaredTupleSyntax(ISymbol symbol)
        {
            foreach (var reference in symbol.DeclaringSyntaxReferences)
            {
                if (!_compilation.ContainsSyntaxTree(reference.SyntaxTree))
                    continue;

                if (StripNullableAndRef(GetDeclaredType(reference.GetSyntax())) is TupleTypeSyntax tuple)
                    return tuple;
            }

            return null;
        }

        /// <summary>
        ///     Reports QNT009 for a field, property, method, constructor, indexer, or delegate whose declared type
        ///     names an alias and whose API other assemblies can see.
        /// </summary>
        internal void AnalyzeExposedSymbol(SymbolAnalysisContext context)
        {
            switch (context.Symbol)
            {
                case IFieldSymbol field:
                    if (IsExposed(field))
                        ReportExposed(context, field, field.Name, "member", field.GetAttributes());

                    break;
                case IPropertySymbol property:
                    if (!IsExposed(property) || property.IsOverride || !property.ExplicitInterfaceImplementations.IsEmpty)
                        break;

                    // A record's primary constructor parameter also declares a property. The parameter reports for both.
                    if (!property.DeclaringSyntaxReferences.Any(reference => reference.GetSyntax() is ParameterSyntax))
                    {
                        ReportExposed(
                            context,
                            property,
                            property.IsIndexer ? "this[]" : property.Name,
                            "member",
                            property.GetAttributes());
                    }

                    if (property.IsIndexer)
                        ReportParameters(context, property.Parameters);

                    break;
                case IMethodSymbol method:
                    if (!IsExposed(method) || method.IsOverride || !method.ExplicitInterfaceImplementations.IsEmpty)
                        break;

                    if (method.MethodKind is not (MethodKind.Ordinary or MethodKind.Constructor
                        or MethodKind.UserDefinedOperator or MethodKind.Conversion))
                        break;

                    if (method.MethodKind != MethodKind.Constructor)
                    {
                        ReportExposed(
                            context,
                            method,
                            method.Name,
                            "return",
                            method.GetReturnTypeAttributes());
                    }

                    ReportParameters(context, method.Parameters);
                    break;
                case INamedTypeSymbol { TypeKind: TypeKind.Delegate, DelegateInvokeMethod: { } invoke } delegateType:
                    if (!IsExposed(delegateType))
                        break;

                    ReportExposed(context, invoke, delegateType.Name, "return", invoke.GetReturnTypeAttributes());
                    ReportParameters(context, invoke.Parameters);

                    break;
            }
        }

        private void ReportParameters(SymbolAnalysisContext context, ImmutableArray<IParameterSymbol> parameters)
        {
            foreach (var parameter in parameters)
            {
                ReportExposed(
                    context,
                    parameter,
                    parameter.Name,
                    "parameter",
                    parameter.GetAttributes(),
                    GetRecordProperty(parameter));
            }
        }

        /// <summary>
        ///     Returns the property that the compiler generates for a parameter of a record's primary constructor.
        /// </summary>
        /// <returns>
        ///     The property, or <see langword="null" /> when the parameter is not a primary constructor parameter of a
        ///     record, the body declares the property itself, or other assemblies cannot see the property. An explicit
        ///     property is a normal member and has its own check.
        /// </returns>
        /// <remarks>
        ///     An unqualified attribute on such a parameter applies only to the parameter. The generated property
        ///     needs <c>[property: Quantity("id")]</c> to carry the quantity into metadata.
        /// </remarks>
        private static IPropertySymbol? GetRecordProperty(IParameterSymbol parameter)
        {
            if (parameter.ContainingSymbol is not IMethodSymbol { MethodKind: MethodKind.Constructor } constructor ||
                !parameter.DeclaringSyntaxReferences.Any(
                    reference => reference.GetSyntax() is ParameterSyntax
                    {
                        Parent: ParameterListSyntax { Parent: RecordDeclarationSyntax }
                    }))
                return null;

            foreach (var member in constructor.ContainingType.GetMembers(parameter.Name))
            {
                if (member is IPropertySymbol { IsStatic: false, IsIndexer: false } property &&
                    property.DeclaringSyntaxReferences.Any(reference => reference.GetSyntax() is ParameterSyntax) &&
                    IsExposed(property))
                    return property;
            }

            return null;
        }

        /// <summary>
        ///     Returns <see langword="true" /> when code in another assembly can see the symbol, which needs the
        ///     symbol and every containing type to be public or protected.
        /// </summary>
        /// <remarks>
        ///     <c>private protected</c> is visible only to derived types of the same assembly, so it does not count.
        /// </remarks>
        private static bool IsExposed(ISymbol symbol)
        {
            for (var current = symbol; current is not null; current = current.ContainingType)
            {
                if (current.DeclaredAccessibility is not
                    (Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal))
                    return false;
            }

            return true;
        }

        private static bool IsTaskType(ITypeSymbol type)
        {
            return type is INamedTypeSymbol { Name: "Task" or "ValueTask", ContainingNamespace: { } ns } &&
                   ns.ToDisplayString() == "System.Threading.Tasks";
        }

        private void ReportExposed(
            SymbolAnalysisContext context, ISymbol symbol, string name, string target,
            ImmutableArray<AttributeData> attributes, IPropertySymbol? recordProperty = null)
        {
            TypeSyntax? typeSyntax = null;
            foreach (var reference in symbol.DeclaringSyntaxReferences)
            {
                if (!_compilation.ContainsSyntaxTree(reference.SyntaxTree))
                    continue;

                typeSyntax = GetDeclaredType(reference.GetSyntax(context.CancellationToken));
                if (typeSyntax is not null)
                    break;
            }

            if (typeSyntax is null)
                return;

            // A scalar alias or a lane vector needs [Quantity]. A collection of aliases needs [ElementQuantity].
            // `Task<Metre>` reads the alias in the type argument. Its `[return: Quantity]` describes the awaited value.
            var awaits = symbol is IMethodSymbol { ReturnType: { } returnType } && IsTaskType(returnType);
            var quantity = GetSyntaxQuantity(symbol, awaits);
            var attributeName = "Quantity";
            if (!quantity.IsKnown &&
                HoldsElements(symbol is IMethodSymbol method ? method.ReturnType : GetSymbolType(symbol)))
            {
                quantity = GetSyntaxQuantity(symbol, true);
                attributeName = "ElementQuantity";
            }

            if (!quantity.IsKnown || quantity.Id is not { } id)
                return;

            var attributeType = "Magnitudo." + attributeName + "Attribute";
            var parameterMissing = !attributes.Any(attribute => attribute.AttributeClass?.ToDisplayString() == attributeType);
            var propertyMissing = recordProperty is not null &&
                                  !recordProperty.GetAttributes()
                                      .Any(attribute => attribute.AttributeClass?.ToDisplayString() == attributeType);

            if (!parameterMissing && !propertyMissing)
                return;

            var properties = ImmutableDictionary<string, string?>.Empty
                .Add("Attribute", attributeName)
                .Add("QuantityId", id)
                .Add("Target", target);

            var add = "[" + attributeName + "(\"" + id + "\")]";
            if (recordProperty is not null)
            {
                var propertyAttribute = "[property: " + attributeName + "(\"" + id + "\")]";
                properties = properties
                    .Add("RecordProperty", propertyMissing ? "true" : "false")
                    .Add("ParameterMissing", parameterMissing ? "true" : "false");

                name = recordProperty.Name;
                add = parameterMissing && propertyMissing
                    ? add + " and " + propertyAttribute
                    : parameterMissing ? add : propertyAttribute;
            }

            context.ReportDiagnostic(
                Diagnostic.Create(
                    Diagnostics.PublicQuantityNeedsAttribute,
                    typeSyntax.GetLocation(),
                    properties,
                    name,
                    Text(quantity),
                    add));
        }

        private static bool IsVarType(TypeSyntax? type)
        {
            return StripNullableAndRef(type) is IdentifierNameSyntax { IsVar: true };
        }

        private QuantityValue GetMethodReturnQuantity(IMethodSymbol method)
        {
            if (method.MethodKind == MethodKind.PropertyGet && method.AssociatedSymbol is IPropertySymbol property)
                return GetSymbolQuantity(property);

            return GetDeclaredQuantity(method, QuantityAttributeName, false);
        }

        private QuantityValue GetReturnStatementQuantity(IMethodSymbol method)
        {
            // In an async method, `return x;` produces the T of Task<T>, not the task itself.
            return method.IsAsync ? GetAwaitedQuantity(method) : GetMethodReturnQuantity(method);
        }

        private QuantityValue GetAwaitedQuantity(IMethodSymbol method)
        {
            return GetDeclaredQuantity(method, QuantityAttributeName, true);
        }

        /// <summary>
        ///     Reads the quantity a symbol declares itself, or else the quantity it inherits.
        /// </summary>
        /// <param name="symbol">A property, parameter, method (for its return), field, or local.</param>
        /// <param name="attributeName">The attribute that declares the quantity.</param>
        /// <param name="element">Reads the element type of a collection or <c>Task&lt;T&gt;</c> instead.</param>
        /// <param name="expectedType">See <see cref="GetSyntaxQuantity" />.</param>
        private QuantityValue GetDeclaredQuantity(
            ISymbol symbol, string attributeName, bool element, ITypeSymbol? expectedType = null)
        {
            var own = GetOwnQuantity(symbol, attributeName, element, expectedType);
            return own.IsKnown ? own : GetInheritedQuantity(symbol, attributeName, element, expectedType);
        }

        /// <summary>
        ///     Reads the quantity from the attributes and the declared type of the symbol, without inheritance.
        /// </summary>
        /// <remarks>
        ///     For a method the attributes are the ones on the return value.
        /// </remarks>
        private QuantityValue GetOwnQuantity(
            ISymbol symbol, string attributeName, bool element, ITypeSymbol? expectedType = null)
        {
            var attributes = symbol is IMethodSymbol method ? method.GetReturnTypeAttributes() : symbol.GetAttributes();
            var attributed = GetAttributeQuantity(attributes, attributeName);
            return attributed.IsKnown ? attributed : GetSyntaxQuantity(symbol, element, expectedType);
        }

        // Caches the inherited quantity per kind of lookup: scalar, element, and awaited. A lookup with an
        // expected type bypasses the cache. Two threads can compute the same entry and get the same answer.
        private readonly ConcurrentDictionary<ISymbol, QuantityValue>[] _inherited =
        {
            new(SymbolEqualityComparer.Default),
            new(SymbolEqualityComparer.Default),
            new(SymbolEqualityComparer.Default)
        };

        /// <summary>
        ///     Reads the quantity of the first base member that has one.
        /// </summary>
        /// <remarks>
        ///     The base members are the overridden member, then the interface members the symbol implements.
        ///     The walk goes only upward through base members, so it cannot loop.
        /// </remarks>
        private QuantityValue GetInheritedQuantity(
            ISymbol symbol, string attributeName, bool element, ITypeSymbol? expectedType)
        {
            if (symbol is not (IPropertySymbol or IMethodSymbol or IParameterSymbol))
                return QuantityValue.Unknown;

            var cache = _inherited[attributeName == ElementQuantityAttributeName ? 1 : element ? 2 : 0];
            if (expectedType is null && cache.TryGetValue(symbol, out var cached))
                return cached;

            var result = QuantityValue.Unknown;
            foreach (var baseSymbol in GetBaseSymbols(symbol))
            {
                result = GetDeclaredQuantity(baseSymbol, attributeName, element, expectedType);
                if (result.IsKnown)
                    break;
            }

            if (expectedType is null)
                cache[symbol] = result;

            return result;
        }

        /// <summary>
        ///     Lists the members that <paramref name="symbol" /> overrides or implements, or the matching
        ///     parameters of those members.
        /// </summary>
        /// <remarks>
        ///     The overridden member comes first. Interface members follow in the order of
        ///     <see cref="ITypeSymbol.AllInterfaces" />. Only direct bases appear, because each base resolves its own.
        ///     A parameter maps to the base parameter with the same ordinal.
        /// </remarks>
        private static List<ISymbol> GetBaseSymbols(ISymbol symbol)
        {
            var result = new List<ISymbol>();
            if (symbol is not IParameterSymbol parameter)
            {
                AddBaseMembers(symbol, result);
                return result;
            }

            // The parameters of an indexer accessor stand for the parameters of the indexer.
            var container = parameter.ContainingSymbol;
            if (container is IMethodSymbol { AssociatedSymbol: IPropertySymbol { IsIndexer: true } indexer })
                container = indexer;

            var members = new List<ISymbol>();
            AddBaseMembers(container, members);
            foreach (var member in members)
            {
                var parameters = member switch
                {
                    IMethodSymbol method => method.Parameters,
                    IPropertySymbol property => property.Parameters,
                    _ => default
                };

                if (!parameters.IsDefault && parameter.Ordinal < parameters.Length)
                    result.Add(parameters[parameter.Ordinal]);
            }

            return result;
        }

        private static void AddBaseMembers(ISymbol member, List<ISymbol> result)
        {
            if (member is IMethodSymbol { MethodKind: not (MethodKind.Ordinary or MethodKind.UserDefinedOperator or
                    MethodKind.Conversion or MethodKind.ExplicitInterfaceImplementation) })
                return;

            switch (member)
            {
                case IMethodSymbol method:
                    if (method.OverriddenMethod is { } overriddenMethod)
                        result.Add(overriddenMethod);

                    result.AddRange(method.ExplicitInterfaceImplementations);
                    break;
                case IPropertySymbol property:
                    if (property.OverriddenProperty is { } overriddenProperty)
                        result.Add(overriddenProperty);

                    result.AddRange(property.ExplicitInterfaceImplementations);
                    break;
                default:
                    return;
            }

            if (member.ContainingType is not { } type)
                return;

            foreach (var @interface in type.AllInterfaces)
            {
                foreach (var candidate in @interface.GetMembers(member.Name))
                {
                    if (candidate.Kind != member.Kind || result.Contains(candidate, SymbolEqualityComparer.Default))
                        continue;

                    if (SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(candidate), member))
                        result.Add(candidate);
                }
            }
        }

        /// <summary>
        ///     Reports QNT010 for a property, indexer, or method whose own quantity differs from the quantity of a
        ///     member it overrides or implements.
        /// </summary>
        /// <remarks>
        ///     A member without its own quantity inherits, so it never reports. When several interface members
        ///     disagree with each other, the first one in <see cref="GetBaseSymbols" /> order wins and nothing is
        ///     reported.
        /// </remarks>
        internal void AnalyzeBaseMember(SymbolAnalysisContext context)
        {
            var symbol = context.Symbol;
            if (symbol.IsImplicitlyDeclared)
                return;

            switch (symbol)
            {
                case IPropertySymbol property:
                    CheckAgainstBases(context, property);
                    foreach (var parameter in property.Parameters)
                        CheckAgainstBases(context, parameter);

                    break;
                case IMethodSymbol method when method.MethodKind is MethodKind.Ordinary or MethodKind.UserDefinedOperator
                    or MethodKind.Conversion or MethodKind.ExplicitInterfaceImplementation:
                    CheckAgainstBases(context, method);
                    foreach (var parameter in method.Parameters)
                        CheckAgainstBases(context, parameter);

                    break;
            }
        }

        private void CheckAgainstBases(SymbolAnalysisContext context, ISymbol symbol)
        {
            var bases = GetBaseSymbols(symbol);
            if (bases.Count == 0)
                return;

            // `Task<Metre>` has the awaited quantity. Reading it as elements too would report twice.
            var lookups = symbol is IMethodSymbol method && IsTaskType(method.ReturnType)
                ? new[] { (QuantityAttributeName, true) }
                : new[] { (QuantityAttributeName, false), (ElementQuantityAttributeName, true) };

            foreach (var (attributeName, element) in lookups)
            {
                var own = GetOwnQuantity(symbol, attributeName, element);
                if (!own.IsKnown)
                    continue;

                var isElements = attributeName == ElementQuantityAttributeName;
                foreach (var baseSymbol in bases)
                {
                    var inherited = GetDeclaredQuantity(baseSymbol, attributeName, element);
                    if (!AreIncompatible(own, inherited))
                        continue;

                    context.ReportDiagnostic(
                        Diagnostic.Create(
                            Diagnostics.ConflictingBaseQuantity,
                            GetTypeLocation(symbol),
                            Describe(symbol),
                            isElements ? ElementsText(own) : Text(own),
                            Describe(baseSymbol),
                            isElements ? ElementsText(inherited) : Text(inherited)));
                }
            }
        }

        private static string Describe(ISymbol symbol)
        {
            return symbol is IParameterSymbol parameter
                ? Describe(parameter.ContainingSymbol is IMethodSymbol { AssociatedSymbol: { } associated }
                    ? associated
                    : parameter.ContainingSymbol) + "." + parameter.Name
                : symbol.ContainingType.Name + "." + (symbol is IPropertySymbol { IsIndexer: true } ? "this[]" : symbol.Name);
        }

        private Location GetTypeLocation(ISymbol symbol)
        {
            foreach (var reference in symbol.DeclaringSyntaxReferences)
            {
                if (!_compilation.ContainsSyntaxTree(reference.SyntaxTree))
                    continue;

                if (GetDeclaredType(reference.GetSyntax()) is { } type)
                    return type.GetLocation();
            }

            return symbol.Locations.FirstOrDefault() ?? Location.None;
        }

        /// <summary>
        ///     Returns the quantity that the delegate type of the enclosing lambda declares for its return value.
        /// </summary>
        /// <remarks>
        ///     A lambda converted to a delegate type has an <see cref="IDelegateCreationOperation" /> parent. A
        ///     source delegate declaration can carry the alias in its return type. A generic delegate such as
        ///     <c>Func&lt;Kelvin&gt;</c> carries it in the type argument that the target wrote, see
        ///     <see cref="GetLambdaTargetType" />. A method group is not checked.
        /// </remarks>
        private QuantityValue GetLambdaDelegateReturnQuantity(IOperation operation)
        {
            for (var parent = operation.Parent; parent is not null; parent = parent.Parent)
            {
                if (parent is not IAnonymousFunctionOperation lambda)
                    continue;

                if (parent.Parent is not IDelegateCreationOperation { Type: INamedTypeSymbol { DelegateInvokeMethod: { } invoke } delegateType })
                    return QuantityValue.Unknown;

                var declared = GetMethodReturnQuantity(invoke);
                return declared.IsKnown
                    ? declared
                    : GetDelegateReturnQuantity(GetLambdaTargetType(lambda), delegateType);
            }

            return QuantityValue.Unknown;
        }

        /// <summary>
        ///     Reads the alias that a written generic delegate type puts in its return type argument.
        /// </summary>
        /// <param name="type">The written type, such as <c>Func&lt;Metre, Second&gt;</c>.</param>
        /// <param name="delegateType">The delegate type that the value converts to.</param>
        /// <returns>
        ///     The quantity of the alias, or <see cref="QuantityValue.Unknown" /> when the delegate return type is not
        ///     a type parameter or the written type is another delegate.
        /// </returns>
        private QuantityValue GetDelegateReturnQuantity(TypeSyntax? type, INamedTypeSymbol delegateType)
        {
            var returnType = delegateType.OriginalDefinition.DelegateInvokeMethod?.ReturnType;
            return returnType is ITypeParameterSymbol parameter
                ? GetDelegateTypeArgumentQuantity(type, delegateType, parameter)
                : QuantityValue.Unknown;
        }

        /// <summary>
        ///     Reads the alias that a written delegate type puts in the type argument for
        ///     <paramref name="typeParameter" />.
        /// </summary>
        /// <param name="type">The written type, such as <c>Func&lt;Metre, Second&gt;</c>.</param>
        /// <param name="delegateType">The delegate type that the value converts to.</param>
        /// <param name="typeParameter">
        ///     A type parameter in the signature of the delegate. It belongs either to the delegate or to a type
        ///     that contains the delegate.
        /// </param>
        /// <remarks>
        ///     <c>Outer&lt;Second&gt;.D&lt;Metre&gt;</c> has two argument lists. A type parameter of
        ///     <c>Outer</c> takes its argument from the first list, so the ordinal alone does not identify an
        ///     argument. The result is unknown when the written name does not spell out the owner's arguments, for
        ///     example behind a <c>using</c> alias.
        /// </remarks>
        private QuantityValue GetDelegateTypeArgumentQuantity(
            TypeSyntax? type, INamedTypeSymbol delegateType, ITypeParameterSymbol typeParameter)
        {
            type = StripNullableAndRef(type);
            if (type is null ||
                typeParameter.TypeParameterKind != TypeParameterKind.Type ||
                typeParameter.ContainingSymbol is not INamedTypeSymbol owner ||
                !_compilation.ContainsSyntaxTree(type.SyntaxTree))
                return QuantityValue.Unknown;

            var semanticModel = _semanticModels.GetOrAdd(type.SyntaxTree, tree => _compilation.GetSemanticModel(tree));
            if (semanticModel.GetSymbolInfo(type).Symbol is not INamedTypeSymbol written ||
                !SymbolEqualityComparer.Default.Equals(written.OriginalDefinition, delegateType.OriginalDefinition))
                return QuantityValue.Unknown;

            // Walk the written name and the containing types of the delegate from the inside out.
            var level = delegateType.OriginalDefinition;
            TypeSyntax? syntax = type;
            while (level is not null && syntax is not null)
            {
                SimpleNameSyntax? name;
                TypeSyntax? left = null;
                switch (syntax)
                {
                    case QualifiedNameSyntax qualified:
                        name = qualified.Right;
                        left = qualified.Left;
                        break;
                    case AliasQualifiedNameSyntax aliasQualified:
                        name = aliasQualified.Name;
                        break;
                    default:
                        name = syntax as SimpleNameSyntax;
                        break;
                }

                if (SymbolEqualityComparer.Default.Equals(level, owner))
                {
                    return name is GenericNameSyntax generic &&
                           generic.TypeArgumentList.Arguments.Count == owner.TypeParameters.Length &&
                           typeParameter.Ordinal < generic.TypeArgumentList.Arguments.Count
                        ? GetTypeSyntaxQuantity(generic.TypeArgumentList.Arguments[typeParameter.Ordinal])
                        : QuantityValue.Unknown;
                }

                level = level.ContainingType;
                syntax = left;
            }

            return QuantityValue.Unknown;
        }

        /// <summary>
        ///     Finds the written delegate type that a lambda converts to.
        /// </summary>
        /// <returns>
        ///     The type syntax of the variable, field, property, or parameter that receives the lambda. It is
        ///     <see langword="null" /> for any other target, such as a return value or a <c>var</c> declaration.
        /// </returns>
        private TypeSyntax? GetLambdaTargetType(IAnonymousFunctionOperation lambda)
        {
            return lambda.Parent is IDelegateCreationOperation creation ? GetDelegateTargetType(creation) : null;
        }

        /// <summary>
        ///     Finds the written delegate type that a lambda or method group converts to.
        /// </summary>
        /// <returns>
        ///     The type of <c>new Func&lt;Metre&gt;(Method)</c>, or the type syntax of the variable, field, property, or
        ///     parameter that receives the delegate. It is <see langword="null" /> for any other target, such as a
        ///     return value or a <c>var</c> declaration.
        /// </returns>
        private TypeSyntax? GetDelegateTargetType(IDelegateCreationOperation creation)
        {
            if (creation.Syntax is ObjectCreationExpressionSyntax { Type: { } written })
                return written;

            IOperation? current = creation.Parent;
            while (current is IParenthesizedOperation)
                current = current.Parent;

            ISymbol? target = current switch
            {
                IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator } => declarator.Symbol,
                IFieldInitializerOperation { InitializedFields.Length: 1 } field => field.InitializedFields[0],
                IPropertyInitializerOperation { InitializedProperties.Length: 1 } property =>
                    property.InitializedProperties[0],
                ISimpleAssignmentOperation { Target: { } assigned } => GetReferencedSymbol(assigned),
                IArgumentOperation { Parameter: { } parameter } => parameter.OriginalDefinition,
                _ => null
            };

            return target is null ? null : GetSymbolTypeSyntax(target);
        }

        private static ISymbol? GetReferencedSymbol(IOperation operation)
        {
            return operation switch
            {
                IFieldReferenceOperation field => field.Field,
                IPropertyReferenceOperation { Property.IsIndexer: false } property => property.Property,
                ILocalReferenceOperation local => local.Local,
                IParameterReferenceOperation parameter => parameter.Parameter,
                _ => null
            };
        }

        private TypeSyntax? GetSymbolTypeSyntax(ISymbol symbol)
        {
            foreach (var reference in symbol.DeclaringSyntaxReferences)
            {
                if (_compilation.ContainsSyntaxTree(reference.SyntaxTree) && GetDeclaredType(reference.GetSyntax()) is { } type)
                    return type;
            }

            return null;
        }

        /// <summary>
        ///     Reads the quantity that a call through a delegate variable returns, such as <c>f()</c> for
        ///     <c>Func&lt;Kelvin&gt; f</c>.
        /// </summary>
        private QuantityValue InferDelegateInvocation(IInvocationOperation invocation)
        {
            if (invocation.TargetMethod.MethodKind != MethodKind.DelegateInvoke ||
                invocation.Instance is not { } instance ||
                GetReferencedSymbol(instance) is not { } symbol ||
                invocation.TargetMethod.ContainingType is not { } delegateType)
                return QuantityValue.Unknown;

            return GetDelegateReturnQuantity(GetSymbolTypeSyntax(symbol), delegateType);
        }

        /// <summary>
        ///     Reads the quantity that a generic delegate type writes for the parameter of a call through it, such as
        ///     the <c>Metre</c> of <c>f(h)</c> for <c>Func&lt;Metre, Second&gt; f</c>.
        /// </summary>
        /// <remarks>
        ///     A source delegate declares its parameter quantities itself, so this applies only when the declaration
        ///     gives none. The delegate parameter must be a type parameter, and the invoked value must be a local,
        ///     field, property, or parameter with a written type.
        /// </remarks>
        private QuantityValue GetDelegateParameterQuantity(IArgumentOperation argument)
        {
            if (argument.Parameter is not
                {
                    ContainingSymbol: IMethodSymbol { MethodKind: MethodKind.DelegateInvoke, ContainingType: { } delegateType }
                } parameter ||
                argument.Parent is not IInvocationOperation { Instance: { } instance } ||
                parameter.OriginalDefinition.Type is not ITypeParameterSymbol typeParameter ||
                GetReferencedSymbol(instance) is not { } symbol)
                return QuantityValue.Unknown;

            return GetDelegateTypeArgumentQuantity(GetSymbolTypeSyntax(symbol), delegateType, typeParameter);
        }

        /// <summary>
        ///     Reads the quantity of an untyped lambda parameter from the delegate type that the lambda converts to.
        /// </summary>
        /// <remarks>
        ///     <c>Func&lt;Metre, Second&gt; f = m =&gt; ...</c> gives <c>m</c> the quantity of <c>Metre</c>. The
        ///     parameter type of the delegate must be a type parameter.
        /// </remarks>
        private QuantityValue GetLambdaParameterQuantity(IParameterSymbol parameter)
        {
            if (_lambdaParameters.TryGetValue(parameter, out var cached))
                return cached;

            var result = ReadLambdaParameterQuantity(parameter);
            _lambdaParameters[parameter] = result;
            return result;
        }

        // Caches the quantity of each untyped lambda parameter, including the common unknown answer. Each
        // reference to the parameter would otherwise repeat the syntax walk and the semantic queries. Two threads
        // can compute the same entry, and both get the same answer.
        private readonly ConcurrentDictionary<IParameterSymbol, QuantityValue> _lambdaParameters =
            new(SymbolEqualityComparer.Default);

        private QuantityValue ReadLambdaParameterQuantity(IParameterSymbol parameter)
        {
            foreach (var reference in parameter.DeclaringSyntaxReferences)
            {
                if (!_compilation.ContainsSyntaxTree(reference.SyntaxTree) ||
                    reference.GetSyntax() is not ParameterSyntax { Type: null } syntax ||
                    syntax.Ancestors().OfType<LambdaExpressionSyntax>().FirstOrDefault() is not { } lambdaSyntax)
                    continue;

                var semanticModel = _semanticModels.GetOrAdd(
                    reference.SyntaxTree, tree => _compilation.GetSemanticModel(tree));

                if (semanticModel.GetOperation(lambdaSyntax) is not IAnonymousFunctionOperation
                    {
                        Parent: IDelegateCreationOperation { Type: INamedTypeSymbol { DelegateInvokeMethod: { } invoke } delegateType }
                    } lambda ||
                    parameter.Ordinal >= invoke.OriginalDefinition.Parameters.Length)
                    continue;

                if (invoke.OriginalDefinition.Parameters[parameter.Ordinal].Type is not ITypeParameterSymbol typeParameter)
                    continue;

                var quantity = GetDelegateTypeArgumentQuantity(GetLambdaTargetType(lambda), delegateType, typeParameter);
                if (quantity.IsKnown)
                    return quantity;
            }

            return QuantityValue.Unknown;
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

        private QuantityValue GetAttributeQuantity(ImmutableArray<AttributeData> attributes, string attributeName)
        {
            foreach (var attribute in attributes)
            {
                if (attribute.AttributeClass?.ToDisplayString() != attributeName ||
                    attribute.ConstructorArguments.Length != 1 ||
                    attribute.ConstructorArguments[0].Value is not string id ||
                    !_catalog.TryGetId(id, out var definition))
                    continue;

                return QuantityValue.From(definition);
            }

            return QuantityValue.Unknown;
        }

        /// <summary>
        ///     Reads a quantity from the alias in the declared type of <paramref name="symbol" />.
        /// </summary>
        /// <param name="symbol">The declared symbol.</param>
        /// <param name="element">Reads the element type of an array or generic type instead.</param>
        /// <param name="expectedType">
        ///     When not <see langword="null" />, the alias must erase to this type, ignoring <c>Nullable&lt;T&gt;</c>.
        /// </param>
        /// <remarks>
        ///     Only a real alias resolves. A user type that shares a name with a catalog alias is not a quantity.
        ///     Declarations in another compilation have no syntax tree here, so they count as unannotated. That
        ///     matches the rule that aliases do not cross assemblies.
        /// </remarks>
        private QuantityValue GetSyntaxQuantity(ISymbol symbol, bool element, ITypeSymbol? expectedType = null)
        {
            foreach (var syntaxReference in symbol.DeclaringSyntaxReferences)
            {
                // A CompilationReference from an IDE project reference exposes syntax of another compilation.
                // GetSemanticModel throws for such a tree.
                if (!_compilation.ContainsSyntaxTree(syntaxReference.SyntaxTree))
                    continue;

                var syntax = syntaxReference.GetSyntax();
                var type = GetDeclaredType(syntax);
                if (type is null)
                    continue;

                // `Mole[]?` and `ref Mole[]` hold the same elements as `Mole[]`.
                type = StripNullableAndRef(type);
                if (element && type is not null)
                    type = GetElementType(type, GetDeclaredSymbolType(symbol));

                // `Metre?` and `ref Metre` have the same quantity as `Metre`.
                type = StripNullableAndRef(type);

                var quantity = GetTypeSyntaxQuantity(type, expectedType);
                if (quantity.IsKnown)
                    return quantity;
            }

            return QuantityValue.Unknown;
        }

        /// <summary>
        ///     Reads the quantity of the alias that a written type names.
        /// </summary>
        /// <param name="type">The type syntax, such as the <c>Metre</c> of <c>Metre h</c>.</param>
        /// <param name="expectedType">
        ///     When not <see langword="null" />, the alias must erase to this type, ignoring <c>Nullable&lt;T&gt;</c>.
        /// </param>
        /// <returns>The quantity, or <see cref="QuantityValue.Unknown" /> when the type is not a catalog alias.</returns>
        /// <remarks>
        ///     <c>Metre?</c> and <c>Vector&lt;Metre&gt;</c> have the quantity of <c>Metre</c>.
        /// </remarks>
        private QuantityValue GetTypeSyntaxQuantity(TypeSyntax? type, ITypeSymbol? expectedType = null)
        {
            type = StripNullableAndRef(type);
            if (type is null || !_compilation.ContainsSyntaxTree(type.SyntaxTree))
                return QuantityValue.Unknown;

            var semanticModel = _semanticModels.GetOrAdd(type.SyntaxTree, tree => _compilation.GetSemanticModel(tree));

            // A vector has the quantity of its lanes: `Vector<Pascal>` is a pressure, and so is an element of
            // `Vector<Pascal>[]`.
            type = GetLaneTypeArgument(type, semanticModel) ?? type;

            var alias = semanticModel.GetAliasInfo(type);
            if (alias is null || !_catalog.TryGetAlias(alias.Name, out var definition))
                return QuantityValue.Unknown;

            if (expectedType is not null)
            {
                // An element of `Vector<Pascal>[]` has type `Vector<float>` and resolves to the lane alias.
                var expected = UnwrapNullable(expectedType);
                bool matches = SymbolEqualityComparer.Default.Equals(alias.Target, expected) ||
                               (LaneVectors.TryGetLaneType(expected, out var lane) &&
                                SymbolEqualityComparer.Default.Equals(alias.Target, lane));

                if (!matches)
                    return QuantityValue.Unknown;
            }

            return QuantityValue.From(definition);
        }

        /// <summary>
        ///     Returns the type argument of a vector type such as <c>Vector&lt;Pascal&gt;</c>, or <see langword="null" />
        ///     for any other type.
        /// </summary>
        private static TypeSyntax? GetLaneTypeArgument(TypeSyntax type, SemanticModel semanticModel)
        {
            var generic = type switch
            {
                GenericNameSyntax name => name,
                QualifiedNameSyntax { Right: GenericNameSyntax name } => name,
                AliasQualifiedNameSyntax { Name: GenericNameSyntax name } => name,
                _ => null
            };

            if (generic is not { TypeArgumentList.Arguments.Count: 1 })
                return null;

            var symbol = semanticModel.GetSymbolInfo(type).Symbol as ITypeSymbol;
            return LaneVectors.IsLaneVector(symbol)
                ? StripNullableAndRef(generic.TypeArgumentList.Arguments[0])
                : null;
        }

        private static TypeSyntax? GetDeclaredType(SyntaxNode syntax)
        {
            return syntax switch
            {
                ParameterSyntax parameter => parameter.Type,
                VariableDeclaratorSyntax variable => (variable.Parent as VariableDeclarationSyntax)?.Type,
                SingleVariableDesignationSyntax { Parent: DeclarationExpressionSyntax declaration } => declaration.Type,
                SingleVariableDesignationSyntax { Parent: DeclarationPatternSyntax pattern } => pattern.Type,
                ForEachStatementSyntax forEach => forEach.Type,
                PropertyDeclarationSyntax property => property.Type,
                IndexerDeclarationSyntax indexer => indexer.Type,
                MethodDeclarationSyntax method => method.ReturnType,
                LocalFunctionStatementSyntax localFunction => localFunction.ReturnType,
                ParenthesizedLambdaExpressionSyntax lambda => lambda.ReturnType,
                DelegateDeclarationSyntax @delegate => @delegate.ReturnType,
                OperatorDeclarationSyntax @operator => @operator.ReturnType,
                ConversionOperatorDeclarationSyntax conversion => conversion.Type,
                _ => null
            };
        }

        private static TypeSyntax? StripNullableAndRef(TypeSyntax? type)
        {
            while (type is NullableTypeSyntax or RefTypeSyntax)
                type = type is NullableTypeSyntax nullable ? nullable.ElementType : ((RefTypeSyntax)type).Type;

            return type;
        }

        /// <summary>
        ///     Returns the type that a declaration of <paramref name="symbol" /> has, including the return type of a
        ///     method.
        /// </summary>
        private static ITypeSymbol? GetDeclaredSymbolType(ISymbol symbol)
        {
            return symbol is IMethodSymbol method ? method.ReturnType : GetSymbolType(symbol);
        }

        /// <summary>
        ///     Returns the written element type of an array or a generic collection type.
        /// </summary>
        /// <param name="type">The type as written, such as <c>List&lt;Metre&gt;</c>.</param>
        /// <param name="symbol">
        ///     The type that <paramref name="type" /> names, or <see langword="null" /> when it is not available. The
        ///     symbol picks the type argument. Without it the last argument counts.
        /// </param>
        /// <remarks>
        ///     A type that implements <c>IEnumerable&lt;T&gt;</c> has the elements that <c>T</c> names. In
        ///     <c>class Table&lt;TKey, TValue&gt; : IEnumerable&lt;TValue&gt;</c> the element is the second argument,
        ///     and in <c>class Bag&lt;TA, TB&gt; : IEnumerable&lt;TA&gt;</c> it is the first. A dictionary entry is a
        ///     <c>KeyValuePair</c> and a group is an <c>IGrouping</c>, and both keep their value in the last
        ///     argument, so <c>Dictionary&lt;int, Metre&gt;</c> holds lengths. A type whose enumerable element is
        ///     anything else, such as a fixed <c>Row</c>, writes no alias at the use site, so the result is
        ///     <see langword="null" />. A type that is not enumerable, such as <c>Span&lt;T&gt;</c> or
        ///     <c>Task&lt;T&gt;</c>, uses its last argument.
        /// </remarks>
        private static TypeSyntax? GetElementType(TypeSyntax type, ITypeSymbol? symbol)
        {
            if (type is ArrayTypeSyntax array)
                return array.ElementType;

            var generic = type switch
            {
                GenericNameSyntax name => name,
                QualifiedNameSyntax { Right: GenericNameSyntax name } => name,
                _ => null
            };

            if (generic is null || generic.TypeArgumentList.Arguments.Count == 0)
                return null;

            var arguments = generic.TypeArgumentList.Arguments;
            if (UnwrapNullable(symbol) is not INamedTypeSymbol named ||
                named.TypeArguments.Length != arguments.Count)
                return arguments[arguments.Count - 1];

            return GetEnumerableElementIndex(named) switch
            {
                -1 => arguments[arguments.Count - 1],
                var index and >= 0 => arguments[index],
                _ => null
            };
        }

        /// <summary>
        ///     Finds which type argument of a generic type is the element of its <c>IEnumerable&lt;T&gt;</c>.
        /// </summary>
        /// <returns>
        ///     The index of the argument. <c>-1</c> when the type is not enumerable. <c>-2</c> when the enumerable
        ///     element is not one of the type's own arguments, or when the type enumerates two element types.
        /// </returns>
        private static int GetEnumerableElementIndex(INamedTypeSymbol type)
        {
            var definition = type.OriginalDefinition;
            INamedTypeSymbol? enumerable = null;
            var count = 0;
            if (definition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T)
            {
                enumerable = definition;
                count = 1;
            }
            else
            {
                foreach (var @interface in definition.AllInterfaces)
                {
                    if (@interface.OriginalDefinition.SpecialType != SpecialType.System_Collections_Generic_IEnumerable_T)
                        continue;

                    enumerable = @interface;
                    count++;
                }
            }

            if (enumerable is null)
                return -1;

            if (count > 1)
                return -2;

            var element = enumerable.TypeArguments[0];

            // A dictionary entry and a group keep the value in the last argument.
            if (element is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 2 } pair &&
                pair.OriginalDefinition.Name is "KeyValuePair" or "IGrouping" &&
                pair.ContainingNamespace?.ToDisplayString() is "System.Collections.Generic" or "System.Linq")
                element = pair.TypeArguments[1];

            return element is ITypeParameterSymbol parameter &&
                   SymbolEqualityComparer.Default.Equals(parameter.ContainingSymbol, definition)
                ? parameter.Ordinal
                : -2;
        }

        private static IOperation? Unwrap(IOperation? operation)
        {
            while (operation is IConversionOperation conversion)
                operation = conversion.Operand;

            return operation;
        }

        private static bool RequiresEqualOperands(BinaryOperatorKind kind)
        {
            return kind is
                BinaryOperatorKind.Add
                or BinaryOperatorKind.Subtract
                or BinaryOperatorKind.Equals
                or BinaryOperatorKind.NotEquals
                or BinaryOperatorKind.LessThan
                or BinaryOperatorKind.LessThanOrEqual
                or BinaryOperatorKind.GreaterThan
                or BinaryOperatorKind.GreaterThanOrEqual;
        }

        /// <summary>
        ///     Returns <see langword="true" /> for a static method of <c>Math</c>, <c>MathF</c>, <c>float</c>, or
        ///     <c>double</c>.
        /// </summary>
        private static bool IsMathMethod(IMethodSymbol method)
        {
            if (!method.IsStatic)
                return false;

            // Every invocation passes through here, so the check compares names instead of building a display string.
            var containingType = method.ContainingType;
            return containingType.SpecialType is SpecialType.System_Single or SpecialType.System_Double ||
                   containingType is
                   {
                       Name: "Math" or "MathF",
                       ContainingType: null,
                       ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true }
                   };
        }

        /// <summary>
        ///     Infers the result of <c>Sqrt</c>, <c>Cbrt</c>, <c>RootN</c>, <c>Pow</c>, <c>Atan2</c>, <c>Lerp</c>, and
        ///     the fused multiply-add functions.
        /// </summary>
        /// <returns>
        ///     The result quantity, or <see langword="null" /> when the method has no rule of its own.
        /// </returns>
        private QuantityValue? InferMath(IInvocationOperation invocation)
        {
            var first = Infer(GetArgument(invocation, 0));
            switch (invocation.TargetMethod.Name)
            {
                case "Sqrt":
                    return first.Root(2);
                case "Cbrt":
                    return first.Root(3);
                case "RootN":
                    return TryGetInteger(GetArgument(invocation, 1), out int degree) && degree != 0
                        ? first.Root(degree)
                        : QuantityValue.Unknown;
                case "Pow":
                {
                    var exponent = GetArgument(invocation, 1);
                    if (TryGetConstant(exponent, out double power))
                    {
                        if (ClassifyExponent(power, out int numerator, out int denominator) == ExponentShape.Fraction)
                            return first.Power(numerator).Root(denominator);

                        // QNT006 covers a dimensioned base, and an exponent out of range gives it an unknown
                        // result. Otherwise this is a literal, an unknown, or a dimensionless base.
                        if (first.IsKnown && first.Dimensions!.IsScalar())
                            return QuantityValue.Dimensionless;

                        return first.IsLiteralScalar ? first : QuantityValue.Unknown;
                    }

                    // An unannotated base stays unknown, as for a constant exponent. A known or literal base is
                    // a pure number here, because QNT006 reports a base with a dimension.
                    if (!first.IsKnown && !first.IsLiteralScalar)
                        return QuantityValue.Unknown;

                    return first.IsLiteralScalar && Infer(exponent).IsLiteralScalar
                        ? QuantityValue.LiteralScalar
                        : QuantityValue.Dimensionless;
                }
                case "Atan2" or "Atan2Pi":
                    return invocation.Arguments.All(argument => Infer(argument.Value).IsLiteralScalar)
                        ? QuantityValue.LiteralScalar
                        : QuantityValue.Dimensionless;
                case "Lerp":
                    // A weighted mean of two absolute values is absolute, so the flag follows the Max rule. A literal
                    // endpoint takes the other side.
                    return PreserveQuantity(new[] { first, Infer(GetArgument(invocation, 1)) }, true);
                case "FusedMultiplyAdd" or "MultiplyAddEstimate":
                    return MergeSum(
                        first.Multiply(Infer(GetArgument(invocation, 1))),
                        Infer(GetArgument(invocation, 2)),
                        false);
                default:
                    return null;
            }
        }

        /// <summary>
        ///     Reads a numeric constant from an argument, looking through conversions.
        /// </summary>
        private static bool TryGetConstant(IOperation? operation, out double value)
        {
            value = 0;
            if (operation is null)
                return false;

            var constant = operation.ConstantValue;
            if (!constant.HasValue && Unwrap(operation) is { } inner)
                constant = inner.ConstantValue;

            if (constant is not { HasValue: true, Value: { } raw } || raw is string or bool or char ||
                raw is not IConvertible convertible)
                return false;

            value = convertible.ToDouble(CultureInfo.InvariantCulture);
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        private static bool TryGetInteger(IOperation? operation, out int value)
        {
            value = 0;
            if (!TryGetConstant(operation, out double constant) || constant != Math.Floor(constant) ||
                Math.Abs(constant) > 1024)
                return false;

            value = (int)constant;
            return true;
        }

        /// <summary>
        ///     The largest numerator that a constant exponent can have. Exponents of a dimension are 32-bit
        ///     integers, and this limit keeps the product with a catalog exponent in range.
        /// </summary>
        private const int MaxExponentNumerator = 1 << 16;

        private enum ExponentShape
        {
            Fraction,
            OutOfRange,
            NotAFraction
        }

        /// <summary>
        ///     Writes a constant exponent as a fraction with the smallest denominator from 1 to 12.
        /// </summary>
        /// <param name="value">The constant exponent.</param>
        /// <param name="numerator">The numerator when the result is <see cref="ExponentShape.Fraction" />.</param>
        /// <param name="denominator">The denominator when the result is <see cref="ExponentShape.Fraction" />.</param>
        /// <returns>
        ///     <see cref="ExponentShape.Fraction" /> when the constant is k/n with n up to 12 and k up to
        ///     <see cref="MaxExponentNumerator" />. <see cref="ExponentShape.OutOfRange" /> is such a fraction with a
        ///     larger numerator. <see cref="ExponentShape.NotAFraction" /> is any other constant.
        /// </returns>
        /// <remarks>
        ///     The match tolerates the rounding of a <c>float</c> constant, so <c>1f / 3f</c> is 1/3.
        /// </remarks>
        private static ExponentShape ClassifyExponent(double value, out int numerator, out int denominator)
        {
            numerator = 0;
            denominator = 1;
            for (int n = 1; n <= 12; n++)
            {
                double scaled = value * n;
                double rounded = Math.Round(scaled);
                if (Math.Abs(scaled - rounded) > 1e-6 * n)
                    continue;

                if (Math.Abs(rounded) > MaxExponentNumerator)
                    return ExponentShape.OutOfRange;

                numerator = (int)rounded;
                denominator = n;
                return ExponentShape.Fraction;
            }

            return ExponentShape.NotAFraction;
        }

        /// <summary>
        ///     Returns <see langword="true" /> for the exponential, logarithmic, trigonometric, and hyperbolic
        ///     functions of <c>Math</c>, <c>MathF</c>, <c>float</c>, and <c>double</c>.
        /// </summary>
        /// <remarks>
        ///     The match uses the containing type and the name, so every overload is covered. <c>Atan2</c> and <c>Pow</c>
        ///     are not in the set.
        /// </remarks>
        private static bool IsTranscendental(IMethodSymbol method)
        {
            return TranscendentalNames.Contains(method.Name) && IsMathMethod(method);
        }

        private readonly static HashSet<string> TranscendentalNames = new(StringComparer.Ordinal)
        {
            "Exp", "Exp2", "Exp10", "ExpM1", "Exp2M1", "Exp10M1",
            "Log", "Log2", "Log10", "LogP1", "Log2P1", "Log10P1",
            "Sin", "Cos", "Tan", "Asin", "Acos", "Atan",
            "Sinh", "Cosh", "Tanh", "Asinh", "Acosh", "Atanh",
            "SinPi", "CosPi", "TanPi", "AsinPi", "AcosPi", "AtanPi",
            "SinCos", "SinCosPi"
        };

        /// <summary>
        ///     The result of a transcendental function is a pure number, so it is dimensionless even when an
        ///     argument is unknown or wrong. Literal arguments give a literal result.
        /// </summary>
        private QuantityValue InferTranscendental(IInvocationOperation invocation)
        {
            if (invocation.TargetMethod.ReturnType is INamedTypeSymbol { IsTupleType: true })
                return QuantityValue.Unknown;

            return invocation.Arguments.All(argument => Infer(argument.Value).IsLiteralScalar)
                ? QuantityValue.LiteralScalar
                : QuantityValue.Dimensionless;
        }

        private static bool IsCopySign(IMethodSymbol method)
        {
            return method.Name == "CopySign" && IsQuantityPreservingMath(method);
        }

        private static IOperation? GetArgument(IInvocationOperation invocation, int ordinal)
        {
            return invocation.Arguments.FirstOrDefault(argument => argument.Parameter?.Ordinal == ordinal)?.Value;
        }

        private static bool IsStringConcatenation(IBinaryOperation operation)
        {
            return operation.OperatorKind == BinaryOperatorKind.Add &&
                   operation.Type?.SpecialType == SpecialType.System_String;
        }

        private static bool IsQuantityPreservingMath(IMethodSymbol method)
        {
            if (!IsMathMethod(method))
                return false;

            return method.Name is "Abs" or "Clamp" or "CopySign" or "Hypot" or "Max" or "MaxMagnitude"
                or "MaxMagnitudeNumber" or "MaxNumber" or "Min" or "MinMagnitude" or "MinMagnitudeNumber"
                or "MinNumber";
        }

        private static string GetOperatorText(IBinaryOperation operation)
        {
            if (operation.Syntax is BinaryExpressionSyntax binary)
                return binary.OperatorToken.Text;

            return operation.OperatorKind.ToString();
        }

        private static bool AreIncompatible(QuantityValue left, QuantityValue right)
        {
            return left.IsKnown && right.IsKnown && !QuantityValue.AreCompatible(left, right);
        }

        /// <summary>
        ///     Decides whether a sum or difference of compatible operands adds two absolute values or subtracts an
        ///     absolute value from a relative one.
        /// </summary>
        /// <remarks>
        ///     A literal or unknown operand is never an error, because it adopts the other side.
        /// </remarks>
        private static bool IsAffineSumError(BinaryOperatorKind kind, QuantityValue left, QuantityValue right)
        {
            if (!left.IsKnown || !right.IsKnown || !QuantityValue.AreCompatible(left, right))
                return false;

            return kind switch
            {
                BinaryOperatorKind.Add => left.IsAffine && right.IsAffine,
                BinaryOperatorKind.Subtract => !left.IsAffine && right.IsAffine,
                _ => false
            };
        }

        /// <summary>
        ///     Decides whether <paramref name="value" /> can flow into <paramref name="target" /> by assignment,
        ///     initializer, or return.
        /// </summary>
        private static bool IsIncompatibleAssignment(QuantityValue target, QuantityValue value)
        {
            if (target.IsKnown && value.IsKnown)
                return !QuantityValue.AreCompatible(target, value);

            // A literal or unannotated value can claim a unit: `Kelvin t = raw;`.
            if (target.IsKnown)
                return false;

            // An unannotated target would drop the unit of a dimensioned value. A dimensionless value has
            // no unit to lose, so `float aspect = width / height;` is allowed.
            return value.IsKnown && !value.Dimensions!.IsScalar();
        }

        /// <summary>
        ///     Decides whether <paramref name="actual" /> can be passed to a parameter declared as
        ///     <paramref name="expected" />.
        /// </summary>
        /// <remarks>
        ///     This is stricter than <see cref="IsIncompatibleAssignment" />. An unannotated argument is an error
        ///     here, because a raw value at a call site is more likely a missing annotation than a deliberate claim.
        /// </remarks>
        private static bool IsIncompatibleArgument(QuantityValue expected, QuantityValue actual)
        {
            // An unannotated parameter accepts anything, so a Metre can go into MathF.Max(float, float).
            if (!expected.IsKnown)
                return false;

            // A literal such as `0f` has no dimension of its own. A dimensionless alias or a computed
            // dimensionless value is a known quantity, so it is checked like any other.
            if (actual.IsLiteralScalar)
                return false;

            return !actual.IsKnown || !QuantityValue.AreCompatible(expected, actual);
        }

        /// <summary>
        ///     Picks the quantity of a function that returns one of its arguments, such as <c>Max</c> or <c>Abs</c>.
        /// </summary>
        /// <param name="arguments">The quantities of the arguments.</param>
        /// <param name="keepsAffine">
        ///     <see langword="true" /> when the result is one of the arguments, so it can stay absolute.
        /// </param>
        /// <returns>
        ///     The first known quantity. The result is absolute only when every known argument is absolute.
        /// </returns>
        private static QuantityValue PreserveQuantity(IEnumerable<QuantityValue> arguments, bool keepsAffine)
        {
            var known = arguments.Where(quantity => quantity.IsKnown).ToList();
            if (known.Count == 0)
                return QuantityValue.Unknown;

            return keepsAffine && known.All(quantity => quantity.IsAffine) ? known[0] : known[0].WithoutAffine();
        }

        /// <summary>
        ///     Combines the branches of a sum, difference, conditional, or coalesce.
        /// </summary>
        /// <remarks>
        ///     A literal adopts the quantity of the other side. Unknown or mismatched sides give unknown.
        /// </remarks>
        private static QuantityValue Merge(QuantityValue left, QuantityValue right)
        {
            if (left.IsLiteralScalar)
                return right;

            if (right.IsLiteralScalar)
                return left;

            if (!left.IsKnown || !right.IsKnown)
                return QuantityValue.Unknown;

            return QuantityValue.AreCompatible(left, right) ? QuantityValue.Combine(left, right) : QuantityValue.Unknown;
        }

        /// <summary>
        ///     Combines the operands of <c>+</c> or <c>-</c>, applying the affine rules.
        /// </summary>
        /// <remarks>
        ///     An absolute value minus an absolute value is a difference: same dimension, no kind, not absolute. An
        ///     absolute value plus or minus a relative one stays absolute with the absolute side's kind. The error
        ///     cases (absolute plus absolute, relative minus absolute) still return an absolute value so that one
        ///     mistake does not cascade.
        /// </remarks>
        private static QuantityValue MergeSum(QuantityValue left, QuantityValue right, bool isSubtract)
        {
            if (left.IsLiteralScalar)
                return right;

            if (right.IsLiteralScalar)
                return left;

            if (!left.IsKnown || !right.IsKnown || !QuantityValue.AreCompatible(left, right))
                return QuantityValue.Unknown;

            if (left.IsAffine && right.IsAffine)
                return isSubtract ? QuantityValue.Difference(left) : QuantityValue.Combine(left, right);

            if (left.IsAffine)
                return left;

            return right.IsAffine ? right : QuantityValue.Combine(left, right);
        }
    }

    /// <summary>
    ///     The state of an expression: known (has a dimension), literal, or unknown (unannotated).
    /// </summary>
    /// <remarks>
    ///     The default value is unknown. A literal has no dimension and adopts the dimension of whatever it meets.
    ///     A known value can also carry a kind name and an absolute (affine) flag from the catalog. Neither one
    ///     changes dimension math. <see cref="AreCompatible" /> compares kinds, and the sum rules compare the flag.
    /// </remarks>
    private readonly struct QuantityValue
    {
        private QuantityValue(
            DimensionVector? dimensions, bool isLiteralScalar = false, string? kind = null, bool isAffine = false,
            string? id = null)
        {
            Id = dimensions is null ? null : id;
            Dimensions = dimensions;
            IsLiteralScalar = dimensions is null && isLiteralScalar;
            Kind = dimensions is null ? null : kind;
            IsAffine = dimensions is not null && isAffine;
        }

        internal static QuantityValue Unknown => default;
        internal static QuantityValue LiteralScalar => new(null, true);
        internal static QuantityValue Dimensionless => new(DimensionVector.Dimensionless);
        internal DimensionVector? Dimensions { get; }
        internal bool IsKnown => Dimensions is not null;
        internal bool IsLiteralScalar { get; }

        /// <summary>
        ///     The kind name, or <see langword="null" /> when the value has none.
        /// </summary>
        internal string? Kind { get; }

        /// <summary>
        ///     Whether the value is an absolute quantity, such as a temperature, instead of a difference.
        /// </summary>
        internal bool IsAffine { get; }

        /// <summary>
        ///     The catalog ID of the quantity line this value came from, or <see langword="null" /> for a computed
        ///     value.
        /// </summary>
        internal string? Id { get; }

        internal static QuantityValue From(QuantityDefinition definition)
        {
            return new QuantityValue(definition.Dimensions, false, definition.Kind, definition.IsAffine, definition.Id);
        }

        /// <summary>
        ///     Returns <see langword="true" /> when both values are known, their dimensions are equal, and their
        ///     kinds do not conflict. Kinds conflict only when both values have a kind and the names differ.
        /// </summary>
        internal static bool AreCompatible(QuantityValue left, QuantityValue right)
        {
            return left.Dimensions!.Equals(right.Dimensions) &&
                   (left.Kind is null || right.Kind is null || left.Kind == right.Kind);
        }

        /// <summary>
        ///     Merges two compatible values. The result keeps the kind only when both sides have the same kind, and
        ///     is absolute only when both sides are absolute.
        /// </summary>
        internal static QuantityValue Combine(QuantityValue left, QuantityValue right)
        {
            return new QuantityValue(
                left.Dimensions,
                false,
                left.Kind == right.Kind ? left.Kind : null,
                left.IsAffine && right.IsAffine);
        }

        /// <summary>
        ///     The difference of two absolute values: the same dimension, with no kind and not absolute.
        /// </summary>
        internal static QuantityValue Difference(QuantityValue absolute)
        {
            return new QuantityValue(absolute.Dimensions);
        }

        /// <summary>
        ///     Returns the value as a relative one. The kind stays.
        /// </summary>
        internal QuantityValue WithoutAffine()
        {
            return IsAffine ? new QuantityValue(Dimensions, false, Kind) : this;
        }

        /// <summary>
        ///     Adds the exponents of both operands. A literal or a kindless dimensionless operand keeps the kind
        ///     of the other operand. The result is never absolute.
        /// </summary>
        internal QuantityValue Multiply(QuantityValue other)
        {
            if (IsLiteralScalar)
                return other.WithoutAffine();

            if (other.IsLiteralScalar)
                return WithoutAffine();

            if (!IsKnown || !other.IsKnown)
                return Unknown;

            string? kind = null;
            if (other.Dimensions!.IsScalar() && other.Kind is null)
                kind = Kind;
            else if (Dimensions!.IsScalar() && Kind is null)
                kind = other.Kind;

            return new QuantityValue(Dimensions!.Multiply(other.Dimensions!), false, kind);
        }

        /// <summary>
        ///     Subtracts the exponents of <paramref name="other" />. A literal numerator inverts the denominator.
        ///     A literal or kindless dimensionless divisor keeps the kind. The result is never absolute.
        /// </summary>
        internal QuantityValue Divide(QuantityValue other)
        {
            if (IsLiteralScalar)
                return other.IsKnown ? new QuantityValue(other.Dimensions!.Invert()) : other;

            if (other.IsLiteralScalar)
                return WithoutAffine();

            if (!IsKnown || !other.IsKnown)
                return Unknown;

            string? kind = other.Dimensions!.IsScalar() && other.Kind is null ? Kind : null;
            return new QuantityValue(Dimensions!.Divide(other.Dimensions!), false, kind);
        }

        /// <summary>
        ///     Divides the exponents by <paramref name="n" />. An exponent that does not divide gives unknown, and a
        ///     literal stays a literal. The result has no kind.
        /// </summary>
        internal QuantityValue Root(int n)
        {
            if (!IsKnown)
                return this;

            return Dimensions!.TryRoot(n, out var root) ? new QuantityValue(root) : Unknown;
        }

        /// <summary>
        ///     Multiplies the exponents by <paramref name="n" />. A literal stays a literal, and an unknown stays
        ///     unknown. A zero power is dimensionless. The result has no kind.
        /// </summary>
        internal QuantityValue Power(int n)
        {
            return IsKnown ? new QuantityValue(Dimensions!.Power(n)) : this;
        }

        /// <summary>
        ///     Writes the dimension, then the kind and the absolute flag: <c>length^2 mass^1 time^-2 (torque)</c>
        ///     or <c>temperature (absolute, thermal)</c>.
        /// </summary>
        public override string ToString()
        {
            if (Dimensions is null)
                return IsLiteralScalar ? "numeric literal" : "unannotated scalar";

            if (Kind is null && !IsAffine)
                return Dimensions.ToString();

            string marker = IsAffine
                ? Kind is null ? "absolute" : "absolute, " + Kind
                : Kind!;

            return Dimensions + " (" + marker + ")";
        }
    }

    /// <summary>
    ///     An argument of a vector call that carries lane values, with its parameter name and quantity.
    /// </summary>
    private readonly struct VectorOperand
    {
        internal VectorOperand(IOperation value, string name, QuantityValue quantity)
        {
            Value = value;
            Name = name;
            Quantity = quantity;
        }

        internal IOperation Value { get; }
        internal string Name { get; }
        internal QuantityValue Quantity { get; }
    }
}