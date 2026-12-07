using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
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
            startContext.RegisterOperationAction(
                analysis.AnalyzeAssignment,
                OperationKind.SimpleAssignment,
                OperationKind.CoalesceAssignment);

            startContext.RegisterOperationAction(analysis.AnalyzeUnary, OperationKind.Unary);
            startContext.RegisterOperationAction(analysis.AnalyzeTupleBinary, OperationKind.TupleBinary);
            startContext.RegisterOperationAction(
                analysis.AnalyzeCompoundAssignment,
                OperationKind.CompoundAssignment);

            startContext.RegisterOperationAction(analysis.AnalyzeVariable, OperationKind.VariableDeclarator);
            startContext.RegisterOperationAction(analysis.AnalyzeFieldInitializer, OperationKind.FieldInitializer);
            startContext.RegisterOperationAction(
                analysis.AnalyzePropertyInitializer,
                OperationKind.PropertyInitializer);

            startContext.RegisterOperationAction(
                analysis.AnalyzeParameterInitializer,
                OperationKind.ParameterInitializer);

            startContext.RegisterOperationAction(
                analysis.AnalyzeFunctionDefaults,
                OperationKind.AnonymousFunction,
                OperationKind.LocalFunction);

            startContext.RegisterOperationAction(analysis.AnalyzeArgument, OperationKind.Argument);
            startContext.RegisterOperationAction(analysis.AnalyzeReturn, OperationKind.Return);
            startContext.RegisterOperationAction(analysis.AnalyzeInvocation, OperationKind.Invocation);
            startContext.RegisterOperationAction(
                analysis.AnalyzeExtensionReceiver,
                OperationKind.Invocation,
                OperationKind.PropertyReference);
            startContext.RegisterOperationAction(analysis.AnalyzeCast, OperationKind.Conversion);
            startContext.RegisterOperationAction(analysis.AnalyzeConditional, OperationKind.Conditional);
            startContext.RegisterOperationAction(analysis.AnalyzeCoalesce, OperationKind.Coalesce);
            startContext.RegisterOperationAction(analysis.AnalyzeSwitchExpression, OperationKind.SwitchExpression);
            startContext.RegisterOperationAction(analysis.AnalyzeForEach, OperationKind.Loop);
            startContext.RegisterOperationAction(analysis.AnalyzeDeconstruction, OperationKind.DeconstructionAssignment);
            startContext.RegisterOperationAction(analysis.AnalyzeDeclarationPattern, OperationKind.DeclarationPattern);
            startContext.RegisterOperationAction(analysis.AnalyzeTypePattern, OperationKind.TypePattern, OperationKind.IsType);
            startContext.RegisterOperationAction(
                analysis.AnalyzeConstantPattern,
                OperationKind.ConstantPattern,
                OperationKind.RelationalPattern,
                OperationKind.CaseClause);
            startContext.RegisterOperationAction(analysis.AnalyzeYieldReturn, OperationKind.YieldReturn);
            startContext.RegisterOperationAction(analysis.AnalyzeArrayCreation, OperationKind.ArrayCreation);
            startContext.RegisterOperationAction(analysis.AnalyzeStackAlloc, OperationKind.None);
            startContext.RegisterOperationAction(analysis.AnalyzeDelegateCreation, OperationKind.DelegateCreation);
            startContext.RegisterOperationAction(analysis.AnalyzeAddressOf, OperationKind.AddressOf);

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

        // Roslyn 4.0 has no interface for these two kinds, and `OperationKind.InlineArrayAccess` appeared in Roslyn 5.
        // Both read their children by position: the instance first, then the index.
        private const int ImplicitIndexerReferenceKind = 123;
        private const int InlineArrayAccessKind = 126;

        // Roslyn 4.0 has no interface for a call through a function pointer. Its first child is the pointer value,
        // and the arguments follow.
        private const int FunctionPointerInvocationKind = 120;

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
            if (IsQuantityOperator(operation.OperatorMethod))
            {
                CheckOperatorOperands(
                    context, operation.OperatorMethod!, new[] { operation.LeftOperand, operation.RightOperand });

                return;
            }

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
            if (operation.WhenFalse is null || operation.Type is null)
                return;

            CompareBranches(context, operation, "?:", operation.WhenTrue, operation.WhenFalse);
        }

        internal void AnalyzeCoalesce(OperationAnalysisContext context)
        {
            var operation = (ICoalesceOperation)context.Operation;
            CompareBranches(context, operation, "??", operation.Value, operation.WhenNull);
        }

        /// <summary>
        ///     Reports QNT001 for each position where the two branches of a conditional or coalesce differ.
        /// </summary>
        /// <remarks>
        ///     A branch that throws, or is a bare <c>null</c> or <c>default</c>, has no quantity to compare. A scalar
        ///     branch pair is the root position. An array, a collection, or a tuple compares its elements too.
        /// </remarks>
        private void CompareBranches(
            OperationAnalysisContext context, IOperation operation, string operatorText, IOperation first,
            IOperation second)
        {
            if (IsEmptyBranch(first) || IsEmptyBranch(second) || IsDelegateLiteral(first) || IsDelegateLiteral(second))
                return;

            Compare(
                context,
                InferredShadow(first),
                InferredShadow(second),
                FlowPosition.Branch,
                second,
                operation.Syntax,
                operatorText);
        }

        internal void AnalyzeSwitchExpression(OperationAnalysisContext context)
        {
            var operation = (ISwitchExpressionOperation)context.Operation;
            if (operation.Type is { } type && HasArmShape(type))
            {
                CompareArms(context, operation);
                return;
            }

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

        /// <summary>
        ///     Reports QNT001 when an arm of a switch expression with a structured type differs from the first arm.
        /// </summary>
        /// <remarks>
        ///     An arm that throws, takes its type from the others, or is a lambda or method group has nothing to
        ///     compare. The first mismatch ends the walk, like the scalar rule.
        /// </remarks>
        private void CompareArms(OperationAnalysisContext context, ISwitchExpressionOperation operation)
        {
            IOperation? first = null;
            foreach (var arm in operation.Arms)
            {
                var value = arm.Value;
                if (IsEmptyBranch(value) || IsDelegateLiteral(value))
                    continue;

                if (first is null)
                {
                    first = value;
                    continue;
                }

                if (Compare(
                        context, InferredShadow(first), InferredShadow(value), FlowPosition.Branch, value,
                        operation.Syntax, "switch"))
                    return;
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
            if (operation.OperatorMethod is { Parameters.Length: 1 } conversionMethod && IsQuantityFunction(conversionMethod))
            {
                ReportConversionOperand(context, operation, conversionMethod.Parameters[0]);
                ReportCastIncompatibility(context, operation, target, GetMethodReturnQuantity(conversionMethod));
                return;
            }

            // A cast to a structured type claims a quantity at every position, so the whole shape is compared.
            if (operation is { IsImplicit: false, OperatorMethod: null, Syntax: CastExpressionSyntax cast } &&
                ReadType(cast.Type, operation.Type) is { Kind: not (ShadowKind.Leaf or ShadowKind.Opaque or ShadowKind.TypeParameter) } castShadow)
            {
                Compare(context, castShadow, ValueShadow(operation.Operand), FlowPosition.Cast, operation, operation.Syntax);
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

        internal void AnalyzeCompoundAssignment(OperationAnalysisContext context)
        {
            var operation = (ICompoundAssignmentOperation)context.Operation;
            if (AnalyzeOperatorAssignment(context, operation))
                return;

            CheckCompound(
                context,
                operation.Target,
                operation.Value,
                operation.OperatorKind,
                operation.Syntax,
                operation.Syntax is AssignmentExpressionSyntax assignment
                    ? assignment.OperatorToken.Text
                    : operation.OperatorKind.ToString());
        }

        /// <summary>
        ///     Checks <c>target op= value</c> for a numeric target.
        /// </summary>
        /// <param name="context">The analysis context that receives the reports.</param>
        /// <param name="targetOperation">The location that receives the result.</param>
        /// <param name="valueOperation">The right operand.</param>
        /// <param name="kind">The operator of the compound assignment.</param>
        /// <param name="syntax">The syntax that the reports point at.</param>
        /// <param name="operatorText">The operator text for the messages.</param>
        /// <remarks>
        ///     <c>Interlocked.Add</c> uses this rule too, because it is <c>+=</c> in a thread-safe form.
        /// </remarks>
        private void CheckCompound(
            OperationAnalysisContext context, IOperation targetOperation, IOperation valueOperation,
            BinaryOperatorKind kind, SyntaxNode syntax, string operatorText)
        {
            var target = Infer(targetOperation);
            var value = Infer(valueOperation);
            if (kind is BinaryOperatorKind.Add or BinaryOperatorKind.Subtract
                    or BinaryOperatorKind.Multiply or BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder &&
                target.IsKnown)
            {
                // An unannotated target is QNT002 territory, so only a known target counts here.
                ReportUnchecked(
                    context,
                    operatorText,
                    new[]
                    {
                        new VectorOperand(targetOperation, "target", target),
                        new VectorOperand(valueOperation, "value", value)
                    });
            }

            if (IsAffineSumError(kind, target, value))
            {
                context.ReportDiagnostic(
                    Diagnostic.Create(
                        Diagnostics.IncompatibleOperands,
                        syntax.GetLocation(),
                        operatorText,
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
            if (!target.IsKnown && !IsNumeric(targetOperation.Type))
                return;

            var left = target.IsKnown ? target : QuantityValue.LiteralScalar;
            var result = kind switch
            {
                BinaryOperatorKind.Add or BinaryOperatorKind.Subtract or BinaryOperatorKind.Remainder => value,
                BinaryOperatorKind.Multiply => left.Multiply(value),
                BinaryOperatorKind.Divide => left.Divide(value),
                _ => QuantityValue.Unknown
            };

            if (IsIncompatibleAssignment(target, result))
            {
                context.ReportDiagnostic(
                    Diagnostic.Create(
                        Diagnostics.IncompatibleAssignment,
                        syntax.GetLocation(),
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

        internal static bool IsNumeric(ITypeSymbol? type)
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

            if (operation.TargetMethod.Name is "Equals" or "CompareTo")
                AnalyzeEqualityCall(context, operation);
            else if (IsWhenAll(operation.TargetMethod))
                AnalyzeWhenAll(context, operation);
            else if (IsLinqJoin(operation.TargetMethod))
                AnalyzeJoinKeys(context, operation);
            else if (operation.TargetMethod.Name == "Add" && IsLocationMethod(operation.TargetMethod))
                AnalyzeInterlockedAdd(context, operation);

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

        /// <summary>
        ///     Tells whether a type is a primitive numeric type that declares constants such as <c>NaN</c>.
        /// </summary>
        /// <remarks>
        ///     <c>System.Half</c> has no special type, so it is matched by name and namespace.
        /// </remarks>
        private static bool IsPrimitiveNumericType(INamedTypeSymbol type)
        {
            return type.SpecialType is >= SpecialType.System_SByte and <= SpecialType.System_Double ||
                   type is { Name: "Half", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } };
        }

        /// <summary>
        ///     Returns the quantity that <paramref name="symbol" /> declares, or else the one that the shadow of
        ///     <paramref name="operation" /> projects through its receiver.
        /// </summary>
        private QuantityValue DeclaredOrProjected(ISymbol symbol, IOperation operation)
        {
            var declared = GetSymbolQuantity(symbol);
            return declared.IsKnown ? declared : LeafQuantity(ShadowOf(operation), null);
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

                    if (conversion.OperatorMethod is { } conversionMethod && IsQuantityFunction(conversionMethod))
                    {
                        var returned = GetMethodReturnQuantity(conversionMethod);
                        if (returned.IsKnown)
                            return returned;
                    }

                    return conversion.OperatorMethod is { } unitless && IsQuantityFunction(unitless)
                        ? QuantityValue.Unknown
                        : Infer(conversion.Operand);
                case IParenthesizedOperation parenthesized:
                    return Infer(parenthesized.Operand);
                case IUnaryOperation { OperatorMethod: { } unaryMethod } userUnary when IsQuantityOperator(unaryMethod):
                    return LeafQuantity(ShadowOf(userUnary), null);
                case IBinaryOperation { OperatorMethod: { } binaryMethod } userBinary when IsQuantityOperator(binaryMethod):
                    return LeafQuantity(ShadowOf(userBinary), null);
                case IUnaryOperation unary when unary.OperatorKind is UnaryOperatorKind.Plus or UnaryOperatorKind.Minus:
                    return Infer(unary.Operand);
                case IIncrementOrDecrementOperation { OperatorMethod: { } stepMethod } userStep
                    when IsQuantityOperator(stepMethod):
                    return LeafQuantity(ShadowOf(userStep), null);
                case IIncrementOrDecrementOperation { Type: not IPointerTypeSymbol } step:
                    // `x++` adds a literal 1, so the value has the quantity of `x`, also absolute.
                    return Infer(step.Target);
                case ILocalReferenceOperation local:
                    return GetSymbolQuantity(local.Local);
                case IParameterReferenceOperation parameter:
                    return GetSymbolQuantity(parameter.Parameter);
                case IFieldReferenceOperation { Field.ContainingType.IsTupleType: true } tupleField:
                    return LeafQuantity(ShadowOf(tupleField), null);
                case IFieldReferenceOperation { Field.IsConst: true } constant when IsPrimitiveNumericType(constant.Field.ContainingType):
                    // `float.NaN` and `int.MaxValue` are literal values spelled as names. They have no dimension,
                    // so they must not take the declared or projected path below.
                    return QuantityValue.LiteralScalar;
                case IFieldReferenceOperation field:
                    return DeclaredOrProjected(field.Field, field);
                case IEventReferenceOperation @event:
                    return LeafQuantity(ShadowOf(@event), null);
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
                case IPropertyReferenceOperation { Property.IsIndexer: true } indexer:
                    // The shadow reads the quantity that the indexer declares, then the one it projects through its
                    // receiver, then the element quantity of the indexed symbol.
                    return LeafQuantity(ShadowOf(indexer), null);
                case IPropertyReferenceOperation property:
                    return DeclaredOrProjected(property.Property, property);
                case IArrayElementReferenceOperation { Indices.Length: 1 } slice when IsRangeOperand(slice.Indices[0]):
                    // `values[1..3]` is a new array, so it has no element quantity of its own.
                    return QuantityValue.Unknown;
                case IArrayElementReferenceOperation:
                case { } when (int)operation.Kind == ImplicitIndexerReferenceKind:
                case IAssignmentOperation { Target: not IDiscardOperation }
                    when operation is ISimpleAssignmentOperation or ICompoundAssignmentOperation:
                case { Kind: OperationKind.None } when IsPointerAccess(operation):
                case { } when (int)operation.Kind == FunctionPointerInvocationKind:
                    return LeafQuantity(ShadowOf(operation), null);
                case IInvocationOperation invocation:
                {
                    var declared = GetMethodReturnQuantity(invocation.TargetMethod);
                    if (declared.IsKnown)
                        return declared;

                    var isVector = LaneVectors.IsVectorMethod(invocation.TargetMethod);
                    var isElementReference = !isVector && LaneVectors.IsElementReference(invocation.TargetMethod);
                    if (!isVector && !isElementReference &&
                        !IsMathMethod(invocation.TargetMethod) &&
                        LeafQuantity(ShadowOf(invocation), null) is { IsKnown: true } projectedReturn)
                        return projectedReturn;

                    if (isVector)
                        return InferVectorInvocation(invocation);

                    if (isElementReference)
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
                            invocation.TargetMethod.Name is not ("Hypot" or "IEEERemainder" or "Ieee754Remainder"));
                    }

                    if (IsLinqAggregate(invocation.TargetMethod))
                        return InferLinqAggregate(invocation);

                    if (IsLocationMethod(invocation.TargetMethod))
                        return InferLocationResult(invocation);

                    return QuantityValue.Unknown;
                }
                case IAwaitOperation awaitOperation:
                {
                    if (awaitOperation.Operation is IInvocationOperation awaited &&
                        GetAwaitedQuantity(awaited.TargetMethod) is { IsKnown: true } awaitedQuantity)
                        return awaitedQuantity;

                    return LeafQuantity(ShadowOf(awaitOperation), null);
                }
                case ICoalesceAssignmentOperation coalesceAssignment:
                    return Merge(Infer(coalesceAssignment.Target), Infer(coalesceAssignment.Value));
                case { } inlineAccess when (int)inlineAccess.Kind == InlineArrayAccessKind:
                    return GetInlineArrayField(inlineAccess) is { } inlineField
                        ? DeclaredOrProjected(inlineField, inlineAccess)
                        : QuantityValue.Unknown;
                case IBinaryOperation binary:
                    return InferBinary(binary);
                case IConditionalOperation { WhenFalse: not null, Type: not null } conditional:
                    return LeafQuantity(ShadowOf(conditional), null);
                case ISwitchExpressionOperation switchExpression:
                    return InferSwitchExpression(switchExpression);
                case IConditionalAccessOperation conditionalAccess:
                    return Infer(conditionalAccess.WhenNotNull);
                case ICoalesceOperation coalesce:
                    return LeafQuantity(ShadowOf(coalesce), null);
                case IDefaultValueOperation { Syntax: DefaultExpressionSyntax } writtenDefault:
                    // `default(Second)` is a zero of a written quantity. `default(float)` stays a literal.
                    return LeafQuantity(ShadowOf(writtenDefault), null) is { IsKnown: true } defaulted
                        ? defaulted
                        : QuantityValue.LiteralScalar;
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
                BinaryOperatorKind.Remainder => MergeRemainder(left, right),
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
        /// <param name="structure">
        ///     The shadow of <paramref name="operation" /> when the caller has it, so the structural reads below skip
        ///     <see cref="ShadowOf" />. It applies only while <paramref name="operation" /> is not wrapped in a
        ///     conversion or a placeholder.
        /// </param>
        private QuantityValue GetElementQuantity(
            IOperation? operation, ITypeSymbol? resultType, Shadow? structure = null)
        {
            var written = operation;
            operation = Unwrap(operation);

            // In `values?[0]` the indexed expression is a placeholder for the receiver of the `?`.
            if (operation is IConditionalAccessInstanceOperation)
                operation = Unwrap(FindConditionalAccess(operation)?.Operation);

            if (!ReferenceEquals(operation, written))
                structure = null;

            // `MemoryMarshal.Cast<Pascal, Vector<Pascal>>(pressures)` reinterprets elements without changing lanes.
            if (operation is IInvocationOperation cast && LaneVectors.IsLaneCast(cast.TargetMethod))
                return GetElementQuantity(GetArgument(cast, 0), cast.TargetMethod.TypeArguments[0]);

            if (operation is IInvocationOperation invocation)
            {
                var returned = GetDeclaredQuantity(invocation.TargetMethod, ElementQuantityAttributeName, true, resultType);
                if (returned.IsKnown)
                    return returned;

                // `values.AsSpan(i)` returns a span with the elements of `values`, through the inferred type argument.
                return StructuredElementQuantity(structure ?? ShadowOf(invocation), resultType);
            }

            // `[a, b]` holds the elements of the type that it converts to. The position or cast that gives the
            // target also names its alias.
            if (operation is not null && (int)operation.Kind == CollectionExpressionKind)
                return LeafQuantity(LegacyElementOf(TargetShadow(operation)), null);

            // `new Metre[3]` and `new List<Metre>()` hold the elements that the written type names.
            if (operation is IArrayCreationOperation or IObjectCreationOperation)
            {
                return operation.Syntax switch
                {
                    ArrayCreationExpressionSyntax array => GetTypeSyntaxQuantity(array.Type.ElementType, resultType),
                    ObjectCreationExpressionSyntax { Type: { } type } =>
                        LeafQuantity(LegacyElementOf(ReadType(type, operation.Type)), resultType),
                    _ => QuantityValue.Unknown
                };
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
            {
                // `values[i..]` holds the elements of `values`.
                return IsSlice(operation)
                    ? StructuredElementQuantity(structure ?? ShadowOf(operation), resultType)
                    : QuantityValue.Unknown;
            }

            var declared = GetDeclaredQuantity(symbol, ElementQuantityAttributeName, true, resultType);
            if (declared.IsKnown)
                return declared;

            return StructuredElementQuantity(structure ?? ShadowOf(operation), resultType);
        }

        // A leaf has no structure to project. A lane vector keeps its declared element quantity before this point.
        private QuantityValue StructuredElementQuantity(Shadow shadow, ITypeSymbol? resultType)
        {
            return shadow.Kind == ShadowKind.Leaf
                ? QuantityValue.Unknown
                : LeafQuantity(LegacyElementOf(shadow), resultType);
        }

        private static bool IsSlice(IOperation? operation)
        {
            return operation switch
            {
                IArrayElementReferenceOperation { Indices.Length: 1 } array => IsRangeOperand(array.Indices[0]),
                { } indexer when (int)indexer.Kind == ImplicitIndexerReferenceKind =>
                    GetLastChild(indexer) is { } index && IsRangeOperand(index),
                _ => false
            };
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
                or BinaryOperatorKind.Remainder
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
                or "MinNumber" or "IEEERemainder" or "Ieee754Remainder";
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
        ///     Combines the operands of <c>%</c>.
        /// </summary>
        /// <remarks>
        ///     A remainder has the quantity of the dividend, and the divisor must match it, so the rule is that of
        ///     <c>-</c> without the point arithmetic. A literal takes the quantity of the other side. The kind stays
        ///     when both sides agree. The result is never absolute, because the remainder of a point is a step
        ///     within a period, not a point. The analyzer does not report an absolute dividend.
        /// </remarks>
        private static QuantityValue MergeRemainder(QuantityValue left, QuantityValue right)
        {
            if (left.IsLiteralScalar)
                return right.WithoutAffine();

            if (right.IsLiteralScalar)
                return left.WithoutAffine();

            if (!left.IsKnown || !right.IsKnown || !QuantityValue.AreCompatible(left, right))
                return QuantityValue.Unknown;

            return QuantityValue.Combine(left, right).WithoutAffine();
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
    internal readonly struct QuantityValue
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