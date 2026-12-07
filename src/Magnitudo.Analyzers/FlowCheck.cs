using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Magnitudo.Analyzers;

public sealed partial class DimensionalAnalysisAnalyzer
{
    /// <summary>
    ///     The kind of flow that a check compares. The position picks the diagnostic and the leaf rule.
    /// </summary>
    internal enum FlowPosition
    {
        /// <summary>
        ///     An assignment or an initializer. A mismatch is QNT002.
        /// </summary>
        Assignment,

        /// <summary>
        ///     A value passed to a parameter. A mismatch is QNT003.
        /// </summary>
        Argument,

        /// <summary>
        ///     A returned value or a <c>yield return</c> value. A mismatch is QNT004.
        /// </summary>
        Return,

        /// <summary>
        ///     The return of a method group. A mismatch is the method-group form of QNT004. An unknown method
        ///     return is not a claim, so only a known return can conflict.
        /// </summary>
        MethodGroupReturn,

        /// <summary>
        ///     A parameter of a method group. A mismatch is the method-group form of QNT003 and needs both sides
        ///     known.
        /// </summary>
        MethodGroupArgument,

        /// <summary>
        ///     An explicit cast to a structured type. A mismatch is QNT008 and needs both sides known.
        /// </summary>
        Cast,

        /// <summary>
        ///     The two branches of a conditional or a coalesce. A mismatch is QNT001 and needs both sides known.
        ///     The parameter name of the site holds the operator text.
        /// </summary>
        Branch
    }

    internal sealed partial class QuantityAnalysis
    {
        /// <summary>
        ///     The edges that lead from the root of a shadow to a leaf.
        /// </summary>
        private enum FlowPath
        {
            /// <summary>
            ///     The leaf is the root. No edge was crossed.
            /// </summary>
            Root,

            /// <summary>
            ///     Only tuple edges were crossed. The tuple copies each value into its own slot.
            /// </summary>
            ValueOnly,

            /// <summary>
            ///     An array element or a generic type argument was crossed. Both sides view the same storage.
            /// </summary>
            Shared
        }

        /// <summary>
        ///     The way a value flows between an argument and its parameter.
        /// </summary>
        private enum ArgumentFlow
        {
            /// <summary>
            ///     The value flows from the argument into the parameter.
            /// </summary>
            In,

            /// <summary>
            ///     The value flows from the parameter into the argument, as for <c>out</c>. The target is then the
            ///     argument and the value is the parameter, and the leaf rule is the assignment rule.
            /// </summary>
            Out,

            /// <summary>
            ///     The value also flows back from the parameter into the argument, as for <c>ref</c>. A leaf is then
            ///     also checked by the assignment rule with the argument as the target.
            /// </summary>
            Ref,

            /// <summary>
            ///     The value is stored into the target, as for the value of <c>Interlocked.Exchange</c>. An argument
            ///     then reports QNT003 and follows the assignment rule. An unknown value is a claim.
            /// </summary>
            Store
        }

        /// <summary>
        ///     The last shared edge that a walk crossed: the parent shadow and the index of the child.
        /// </summary>
        /// <remarks>
        ///     A mismatch below the root names this position. The default value stands for a position with no edge,
        ///     which reads as the elements of a collection, as for a spread.
        /// </remarks>
        private readonly struct FlowEdge
        {
            internal FlowEdge(Shadow parent, int index)
            {
                Parent = parent;
                Index = index;
            }

            internal Shadow? Parent { get; }

            internal int Index { get; }
        }

        /// <summary>
        ///     Describes where a comparison reports.
        /// </summary>
        private sealed class FlowSite
        {
            internal FlowSite(
                OperationAnalysisContext context, FlowPosition position, IOperation valueOperation,
                SyntaxNode reportSyntax, string? parameterName, bool fixable, bool allowPlain,
                ArgumentFlow flow = ArgumentFlow.In, Location? reportLocation = null, bool probe = false)
            {
                Context = context;
                Position = position;
                ValueOperation = valueOperation;
                ReportSyntax = reportSyntax;
                ParameterName = parameterName;
                Fixable = fixable;
                AllowPlain = allowPlain;
                Flow = flow;
                ReportLocation = reportLocation;
                Probe = probe;
            }

            internal OperationAnalysisContext Context { get; }

            internal ArgumentFlow Flow { get; }

            /// <summary>
            ///     Whether the walk only records that it would report. A probe never reaches the context.
            /// </summary>
            internal bool Probe { get; }

            /// <summary>
            ///     Whether the walk found a mismatch.
            /// </summary>
            internal bool Reported { get; private set; }

            internal void Report(Diagnostic diagnostic)
            {
                Reported = true;
                if (!Probe)
                    Context.ReportDiagnostic(diagnostic);
            }

            internal FlowPosition Position { get; }

            internal IOperation ValueOperation { get; }

            internal SyntaxNode ReportSyntax { get; }

            /// <summary>
            ///     The location of a branch report when it is not the whole of <see cref="ReportSyntax" />.
            /// </summary>
            internal Location? ReportLocation { get; }

            internal string? ParameterName { get; }

            internal bool Fixable { get; }

            /// <summary>
            ///     Whether a plain numeric target behind a tuple edge or at an element follows the scalar rule.
            /// </summary>
            internal bool AllowPlain { get; }
        }

        /// <summary>
        ///     Returns the shadow of the value of an expression, with the quantities that the scalar rules infer.
        /// </summary>
        /// <remarks>
        ///     <see cref="ShadowOf" /> reads structure. The root leaf takes the quantity of <see cref="Infer" />, and
        ///     the element of a collection takes <see cref="GetElementQuantity" />, because both know about
        ///     attributes, inheritance, and <c>var</c> inference. An expression that <see cref="ShadowOf" /> does not
        ///     follow gets the structure of its type with unknown quantities.
        /// </remarks>
        internal Shadow ValueShadow(IOperation value)
        {
            // A literal that takes its type from its target checks its own elements, so a whole-value check
            // would report the same mistake twice. A lambda or method group checks its own returns and parameters.
            if (IsTargetTypedLiteral(value) || IsDelegateLiteral(value))
                return Shadow.Opaque;

            return InferredShadow(value);
        }

        /// <summary>
        ///     Returns the shadow of an expression with the quantities that the scalar rules infer, without the
        ///     target-typed literal rule of <see cref="ValueShadow" />.
        /// </summary>
        /// <remarks>
        ///     A binding such as <c>var xs = new[] { length };</c> uses this form, because the declaration has no target
        ///     that could check the literal.
        /// </remarks>
        private Shadow InferredShadow(IOperation value)
        {
            var shadow = DeclaredOrStructure(ShadowOfCore(value, out var rootInferred), value.Type);

            // A shadow that already holds its inferred quantities needs neither call. Only a leaf takes a root, so a
            // structured shadow skips the inference too.
            if (rootInferred)
                return shadow;

            var element = IsCollectionType(shadow.Type)
                ? GetElementQuantity(value, null, shadow)
                : QuantityValue.Unknown;
            var root = shadow.Kind is ShadowKind.Leaf or ShadowKind.Opaque or ShadowKind.TypeParameter
                ? Infer(value)
                : QuantityValue.Unknown;

            return Overlay(shadow, root, element);
        }

        /// <summary>
        ///     Returns the declared shadow of a symbol, with the quantities from its attributes, its bases, and
        ///     <c>var</c> inference.
        /// </summary>
        /// <param name="symbol">A local, field, property, parameter, event, or method (for its return).</param>
        /// <remarks>
        ///     A symbol with no written type gets the structure of its type, except for tuples. A tuple of an
        ///     unwritten type has no information, so a check must not treat its elements as plain.
        /// </remarks>
        internal Shadow DeclaredShadow(ISymbol symbol)
        {
            if (symbol is IMethodSymbol { MethodKind: MethodKind.PropertyGet, AssociatedSymbol: IPropertySymbol property })
                return DeclaredShadow(property);

            var shadow = GetSyntaxShadow(symbol);
            if (shadow.Kind == ShadowKind.Opaque)
                shadow = SkipTuples(FromSymbol(GetDeclaredSymbolType(symbol)));

            return OverlayDeclared(shadow, symbol);
        }

        /// <summary>
        ///     Sets the root and element quantities that <paramref name="symbol" /> declares (a method declares them for
        ///     its return).
        /// </summary>
        /// <param name="shadow">The shadow to start from.</param>
        /// <param name="symbol">The symbol that declares the quantities.</param>
        /// <param name="holder">
        ///     The type that decides whether the element quantity applies. The default is the type of
        ///     <paramref name="shadow" />.
        /// </param>
        private Shadow OverlayDeclared(Shadow shadow, ISymbol symbol, ITypeSymbol? holder = null)
        {
            var root = symbol is IMethodSymbol method ? GetMethodReturnQuantity(method) : GetSymbolQuantity(symbol);
            return Overlay(
                shadow,
                root,
                IsCollectionType(holder ?? shadow.Type) ? GetSymbolElementQuantity(symbol) : QuantityValue.Unknown);
        }

        /// <summary>
        ///     Returns the shadow of the parameter that an argument binds to, with the declared quantities.
        /// </summary>
        private Shadow ParameterTarget(IArgumentOperation argument)
        {
            var parameter = argument.Parameter!;
            return OverlayDeclared(DeclaredOrStructure(GetProjectedParameterShadow(argument), parameter.Type), parameter);
        }

        /// <summary>
        ///     Sets the known quantities of the root and of the element position of a collection.
        /// </summary>
        /// <param name="shadow">The shadow to start from.</param>
        /// <param name="root">The quantity of the root, or unknown to keep the shadow.</param>
        /// <param name="element">
        ///     The quantity of the element that <see cref="LegacyElementOf" /> picks, or unknown to keep the shadow.
        /// </param>
        /// <remarks>
        ///     Only a leaf, a position with no information, or a type parameter takes a quantity. A structured
        ///     position keeps its shape. The result is a new shadow.
        /// </remarks>
        private Shadow Overlay(Shadow shadow, QuantityValue root, QuantityValue element)
        {
            if (root.IsKnown)
                shadow = WithLeafQuantity(shadow, root);

            return element.IsKnown ? OverlayElement(shadow, element) : shadow;
        }

        private Shadow OverlayElement(Shadow shadow, QuantityValue element)
        {
            switch (shadow.Kind)
            {
                case ShadowKind.Array:
                {
                    var child = shadow.Children[0];
                    var updated = child.Kind == ShadowKind.Array
                        ? OverlayElement(child, element)
                        : WithLeafQuantity(child, element);

                    return ReferenceEquals(updated, child) ? shadow : shadow.WithChildren(ImmutableArray.Create(updated));
                }
                case ShadowKind.Named when !shadow.IsTuple:
                {
                    var index = LegacyElementIndex(shadow);
                    if (index < 0)
                        return shadow;

                    var updated = WithLeafQuantity(shadow.Children[index], element);
                    return ReferenceEquals(updated, shadow.Children[index])
                        ? shadow
                        : shadow.WithChildren(shadow.Children.SetItem(index, updated));
                }
                default:
                    return shadow;
            }
        }

        private static Shadow WithLeafQuantity(Shadow shadow, QuantityValue quantity)
        {
            return shadow.Kind switch
            {
                ShadowKind.Leaf => shadow.WithQuantity(quantity),
                ShadowKind.Opaque => Shadow.Leaf(null, quantity),
                ShadowKind.TypeParameter => Shadow.Leaf(shadow.Type, quantity),
                _ => shadow
            };
        }

        // A tuple of an unwritten type has no quantities to check, so it becomes a position with no information.
        private static Shadow SkipTuples(Shadow shadow)
        {
            switch (shadow.Kind)
            {
                case ShadowKind.Named when shadow.IsTuple:
                    return Shadow.Opaque;
                case ShadowKind.Named or ShadowKind.Array:
                    return shadow.MapChildren(SkipTuples);
                default:
                    return shadow;
            }
        }

        /// <summary>
        ///     Compares a target shadow with a value shadow, position by position, and reports each mismatch.
        /// </summary>
        /// <param name="context">The analysis context that receives the reports.</param>
        /// <param name="target">The shadow that receives the value.</param>
        /// <param name="value">The shadow of the value.</param>
        /// <param name="position">The kind of flow. It picks the diagnostic and the leaf rule.</param>
        /// <param name="valueOperation">The value expression. A tuple position with no origin reports on it.</param>
        /// <param name="reportSyntax">The syntax that a root or shared mismatch reports on.</param>
        /// <param name="parameterName">The parameter name for an argument.</param>
        /// <param name="fixable">
        ///     <see langword="false" /> to leave the aliases out of a root report, so no code fix applies.
        /// </param>
        /// <param name="reportLocation">
        ///     A location for a <see cref="FlowPosition.Branch" /> report, or <see langword="null" /> to report on
        ///     <paramref name="reportSyntax" />.
        /// </param>
        /// <param name="stores">
        ///     <see langword="true" /> when an argument is stored into the target. The report stays QNT003. The leaf
        ///     rule is the assignment rule.
        /// </param>
        /// <param name="probe">
        ///     <see langword="true" /> to only find out whether the comparison would report, without reporting it.
        /// </param>
        /// <returns>
        ///     <see langword="true" /> when the walk found a mismatch.
        /// </returns>
        /// <remarks>
        ///     The walk skips a position with no information. A named target aligns the value to its definition
        ///     first, so a <c>List&lt;Metre&gt;</c> meets <c>IEnumerable&lt;Second&gt;</c> at the type argument.
        ///     The leaf rule depends on the position and on the edges that lead to the leaf:
        ///     <list type="bullet">
        ///         <item>A root leaf follows the assignment rule, or the argument rule for an argument.</item>
        ///         <item>
        ///             A leaf behind tuple edges only follows the assignment rule when the target is known or a plain
        ///             number. An argument needs a known target.
        ///         </item>
        ///         <item>A leaf behind any other edge needs a known quantity on both sides.</item>
        ///     </list>
        ///     A tuple literal reports at the element. Any other value reports at <paramref name="valueOperation" />.
        /// </remarks>
        internal bool Compare(
            OperationAnalysisContext context, Shadow target, Shadow value, FlowPosition position,
            IOperation valueOperation, SyntaxNode reportSyntax, string? parameterName = null, bool fixable = true,
            Location? reportLocation = null, bool stores = false, bool probe = false)
        {
            var site = new FlowSite(
                context, position, valueOperation, reportSyntax, parameterName, fixable, true,
                flow: stores ? ArgumentFlow.Store : ArgumentFlow.In, reportLocation: reportLocation, probe: probe);
            CompareCore(site, target, value, FlowPath.Root, null);
            return site.Reported;
        }

        /// <summary>
        ///     Compares the target of one element of a collection literal with the element value.
        /// </summary>
        /// <param name="context">The analysis context that receives the reports.</param>
        /// <param name="target">The shadow of the element slot.</param>
        /// <param name="value">The shadow of the element value.</param>
        /// <param name="position">The kind of flow that receives the literal.</param>
        /// <param name="element">The element expression. A report points at it.</param>
        /// <param name="parameterName">The parameter name when the literal is an argument.</param>
        /// <param name="allowPlain">
        ///     <see langword="true" /> when a plain numeric element follows the scalar rule, as in an assignment.
        /// </param>
        /// <param name="shared">
        ///     <see langword="true" /> for a spread, which copies the elements of another collection. Both sides must
        ///     then be known.
        /// </param>
        /// <remarks>
        ///     An element is a copy of a value into a slot, like a tuple element. An unknown value is a claim, and the
        ///     plain rule applies when <paramref name="allowPlain" /> is set. An argument position never uses the
        ///     plain rule.
        /// </remarks>
        internal void CompareElement(
            OperationAnalysisContext context, Shadow target, Shadow value, FlowPosition position,
            IOperation element, string? parameterName, bool allowPlain, bool shared = false)
        {
            var site = new FlowSite(context, position, element, element.Syntax, parameterName, false, allowPlain);
            CompareCore(site, target, value, shared ? FlowPath.Shared : FlowPath.ValueOnly, null);
        }

        /// <summary>
        ///     Decides whether <see cref="CompareElement" /> would report a mismatch, without reporting it.
        /// </summary>
        /// <param name="context">The analysis context, which a probe never reports to.</param>
        /// <param name="target">The shadow of the element slot.</param>
        /// <param name="value">The shadow of the element value.</param>
        /// <param name="position">The kind of flow that receives the literal.</param>
        /// <param name="element">The element expression.</param>
        /// <param name="allowPlain">Whether a plain numeric element follows the scalar rule.</param>
        /// <param name="descend">
        ///     <see langword="true" /> when the element is a nested array literal. The literal checks its own elements
        ///     against the element of the slot, so the walk goes down one array level on both sides per level.
        /// </param>
        internal bool WouldReportElement(
            OperationAnalysisContext context, Shadow target, Shadow value, FlowPosition position,
            IOperation element, bool allowPlain, bool descend)
        {
            while (descend && target.Kind == ShadowKind.Array && value.Kind == ShadowKind.Array)
            {
                target = target.Children[0];
                value = value.Children[0];
            }

            var site = new FlowSite(
                context, position, element, element.Syntax, null, false, allowPlain, probe: true);

            CompareCore(site, target, value, FlowPath.ValueOnly, null);
            return site.Reported;
        }

        /// <summary>
        ///     Compares an <c>out</c> or <c>ref</c> argument with its parameter at every position.
        /// </summary>
        /// <param name="context">The analysis context that receives the reports.</param>
        /// <param name="argument">The argument. Its parameter has <see cref="RefKind.Out" /> or <see cref="RefKind.Ref" />.</param>
        /// <param name="parameter">The shadow of the parameter, see <see cref="ParameterTarget" />.</param>
        /// <remarks>
        ///     An <c>out</c> parameter hands its value to the variable of the caller, so the variable is the target and
        ///     the parameter is the value. A <c>ref</c> parameter flows both ways. Each of its positions follows the
        ///     argument rule, and also the assignment rule with the argument as the target, so a plain number cannot
        ///     receive a quantity. One walk checks both rules, so one position gives at most one diagnostic. The
        ///     message names the argument as the actual value in both cases. The reports carry no code fix.
        /// </remarks>
        internal void CompareReferenceArgument(
            OperationAnalysisContext context, IArgumentOperation argument, Shadow parameter)
        {
            var parameterSymbol = argument.Parameter!;
            var name = ParameterName(parameterSymbol);
            var value = ValueShadow(argument.Value);
            var syntax = argument.Value.Syntax;

            var flow = parameterSymbol.RefKind == RefKind.Ref ? ArgumentFlow.Ref : ArgumentFlow.Out;
            var site = new FlowSite(context, FlowPosition.Argument, argument.Value, syntax, name, false, true, flow);
            if (flow == ArgumentFlow.Out)
                CompareCore(site, value, parameter, FlowPath.Root, null);
            else
                CompareCore(site, parameter, value, FlowPath.Root, null);
        }

        private void CompareCore(
            FlowSite site, Shadow target, Shadow value, FlowPath path, SyntaxNode? origin, FlowEdge edge = default)
        {
            if (value.Origin is { } own)
                origin = own.Syntax;

            if (target.Kind is ShadowKind.Opaque or ShadowKind.TypeParameter ||
                value.Kind is ShadowKind.Opaque or ShadowKind.TypeParameter)
                return;

            if (target.Type is { IsAnonymousType: true, TypeKind: TypeKind.Class } && target.Members is { } targetMembers &&
                value.Members is { } valueMembers)
            {
                CompareMembers(site, targetMembers, valueMembers, path, origin, edge);
                return;
            }

            if (target.Kind == ShadowKind.Leaf && value.Kind == ShadowKind.Leaf)
            {
                CompareLeaves(site, target, value, path, origin, edge);
                return;
            }

            // A scalar into a structured target is invalid C#. The scalar rule still reports the lost unit. An inline
            // array is the exception, because it converts to a span.
            if (path == FlowPath.Root && value.Kind == ShadowKind.Leaf &&
                !(target.Kind == ShadowKind.Named && InlineArrayField(value.Type) is not null))
            {
                CompareLeaves(site, Shadow.Leaf(target.Type, QuantityValue.Unknown), value, path, origin, edge);
                return;
            }

            if (target.Kind == ShadowKind.Named)
            {
                if (!(target.IsTuple && value.IsTuple))
                {
                    if (target.Type is not INamedTypeSymbol definition)
                        return;

                    value = AsDefinition(value, definition);
                    if (value.Kind != ShadowKind.Named)
                        return;
                }
            }
            else if (target.Kind is not (ShadowKind.Array or ShadowKind.Pointer or ShadowKind.FunctionPointer) ||
                     value.Kind != target.Kind)
            {
                return;
            }

            if (target.Children.Length != value.Children.Length)
                return;

            // A tuple only groups positions, so a position inside a tuple keeps the edge that leads to the tuple.
            var childPath = target.IsTuple && path != FlowPath.Shared ? FlowPath.ValueOnly : FlowPath.Shared;
            for (var i = 0; i < target.Children.Length; i++)
            {
                var childEdge = target.IsTuple ? edge : new FlowEdge(target, i);
                CompareCore(site, target.Children[i], value.Children[i], childPath, origin, childEdge);
            }
        }

        // An anonymous object copies each property into its own slot, like a tuple. Roslyn also marks the synthesized
        // delegate of a lambda with a default value as anonymous, and the guard leaves it out by its type kind. Its
        // parameters flow the other way, and the delegate checks compare the positions of a lambda against its slot.
        private void CompareMembers(
            FlowSite site, ImmutableDictionary<string, Shadow> target, ImmutableDictionary<string, Shadow> value,
            FlowPath path, SyntaxNode? origin, FlowEdge edge)
        {
            var memberPath = path == FlowPath.Shared ? FlowPath.Shared : FlowPath.ValueOnly;
            foreach (var pair in target)
            {
                if (value.TryGetValue(pair.Key, out var other))
                    CompareCore(site, pair.Value, other, memberPath, origin, edge);
            }
        }

        private void CompareLeaves(
            FlowSite site, Shadow target, Shadow value, FlowPath path, SyntaxNode? origin, FlowEdge edge)
        {
            var targetQuantity = target.Quantity;
            var valueQuantity = value.Quantity;
            if (site.Position is FlowPosition.MethodGroupReturn or FlowPosition.MethodGroupArgument or FlowPosition.Cast
                or FlowPosition.Branch)
            {
                CompareFixedLeaves(site, target, value, path, edge);
                return;
            }

            bool incompatible;
            if (site.Position == FlowPosition.Argument && site.Flow is ArgumentFlow.In or ArgumentFlow.Ref)
            {
                incompatible = path switch
                {
                    FlowPath.Root => IsIncompatibleArgument(targetQuantity, valueQuantity),
                    FlowPath.ValueOnly => targetQuantity.IsKnown && IsIncompatibleAssignment(targetQuantity, valueQuantity),
                    _ => AreIncompatible(targetQuantity, valueQuantity)
                };

                // A `ref` argument also receives the parameter back, so the argument is a target too.
                if (!incompatible && site.Flow == ArgumentFlow.Ref)
                    incompatible = BreaksAssignmentRule(site, path, value, target);
            }
            else
            {
                incompatible = BreaksAssignmentRule(site, path, target, value);
            }

            if (!incompatible)
                return;

            var location = (origin ?? (path == FlowPath.ValueOnly ? site.ValueOperation.Syntax : site.ReportSyntax))
                .GetLocation();

            // In a backward pass the parameter is the value, and the message still names it as the requirement.
            var expected = site.Flow == ArgumentFlow.Out ? valueQuantity : targetQuantity;
            var actual = site.Flow == ArgumentFlow.Out ? targetQuantity : valueQuantity;
            var sharedEdge = path == FlowPath.Shared ? edge : (FlowEdge?)null;
            var actualText = QuantityAt(sharedEdge, actual);
            var expectedText = QuantityAt(sharedEdge, expected);
            var difference = Difference(expected, actual, ValueFactor);
            if (site.Position == FlowPosition.Argument)
            {
                ImmutableDictionary<string, string?>? argumentProperties =
                    path == FlowPath.Root && site.Fixable && !actual.IsKnown
                        ? AliasProperties("ParameterAliases", expected)
                        : null;

                site.Report(
                    Diagnostic.Create(
                        Diagnostics.IncompatibleArgument,
                        location,
                        argumentProperties,
                        actualText,
                        site.ParameterName,
                        expectedText,
                        difference));

                return;
            }

            ImmutableDictionary<string, string?>? properties = path switch
            {
                FlowPath.Root => site.Fixable ? AliasProperties("ValueAliases", actual) : null,
                FlowPath.Shared => CollectionProperties,
                _ => null
            };

            site.Report(
                Diagnostic.Create(
                    site.Position == FlowPosition.Return ? Diagnostics.IncompatibleReturn : Diagnostics.IncompatibleAssignment,
                    location,
                    properties,
                    actualText,
                    expectedText,
                    difference));
        }

        // A boxed number is not converted, so `object o = length;` drops no unit. A numeric target does.
        private static bool IsBoxingTarget(ITypeSymbol? type)
        {
            return type is { TypeKind: TypeKind.Dynamic or TypeKind.Interface } or
            {
                SpecialType: SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum
            };
        }

        private static bool BreaksAssignmentRule(FlowSite site, FlowPath path, Shadow target, Shadow value)
        {
            return path switch
            {
                FlowPath.Root => IsIncompatibleAssignment(target.Quantity, value.Quantity) &&
                                 (target.Quantity.IsKnown || !IsBoxingTarget(target.Type)),
                FlowPath.ValueOnly => IsIncompatibleAssignment(target.Quantity, value.Quantity) &&
                                      (target.Quantity.IsKnown || site.AllowPlain && target.IsPlain),
                _ => AreIncompatible(target.Quantity, value.Quantity)
            };
        }

        // A cast, a method group, and a branch pair have a fixed value. An unknown value is never a claim, and a
        // report always points at the cast, the method group, or the whole conditional.
        private void CompareFixedLeaves(FlowSite site, Shadow target, Shadow value, FlowPath path, FlowEdge edge)
        {
            var expected = target.Quantity;
            var actual = value.Quantity;
            var incompatible = site.Position == FlowPosition.MethodGroupReturn && path != FlowPath.Shared
                ? actual.IsKnown && IsIncompatibleAssignment(expected, actual) && (expected.IsKnown || target.IsPlain)
                : AreIncompatible(expected, actual);

            if (!incompatible)
                return;

            var sharedEdge = path == FlowPath.Shared ? edge : (FlowEdge?)null;
            var actualText = QuantityAt(sharedEdge, actual);
            var expectedText = QuantityAt(sharedEdge, expected);
            var difference = Difference(expected, actual, ValueFactor);
            var location = site.ReportLocation ?? site.ReportSyntax.GetLocation();
            Diagnostic diagnostic = site.Position switch
            {
                FlowPosition.MethodGroupArgument => Diagnostic.Create(
                    Diagnostics.IncompatibleMethodGroupArgument,
                    location,
                    actualText,
                    site.ParameterName,
                    expectedText,
                    difference),
                FlowPosition.MethodGroupReturn => Diagnostic.Create(
                    Diagnostics.IncompatibleMethodGroupReturn,
                    location,
                    actualText,
                    expectedText,
                    difference),
                FlowPosition.Branch => Diagnostic.Create(
                    Diagnostics.IncompatibleOperands,
                    location,
                    site.ParameterName,
                    expectedText,
                    actualText,
                    Difference(expected, actual, OperandFactor)),
                _ => Diagnostic.Create(Diagnostics.IncompatibleCast, location, actualText, expectedText, difference)
            };

            site.Report(diagnostic);
        }

        // Names the shared position that a mismatch is at. The text names the innermost position only. A collection
        // element, a spread, and a position with no edge read as elements.
        private string PositionText(FlowEdge edge, QuantityValue quantity)
        {
            return Quote(DescribePosition(edge) + " of " + quantity, quantity);
        }

        private string QuantityAt(FlowEdge? edge, QuantityValue quantity)
        {
            return edge is { } position ? PositionText(position, quantity) : Text(quantity);
        }

        private string DescribePosition(FlowEdge edge)
        {
            var parent = edge.Parent;
            switch (parent?.Kind)
            {
                case ShadowKind.Pointer:
                    return "pointee";
                case ShadowKind.FunctionPointer:
                    return edge.Index == parent.Children.Length - 1 ? "return" : ParameterPosition(edge.Index);
                case ShadowKind.Named when parent.Type is INamedTypeSymbol named &&
                                           !(IsCollectionType(named) && edge.Index == LegacyElementIndex(parent) &&
                                             !EnumeratesPairs(named)):
                {
                    var parameters = AllTypeParameters(named.OriginalDefinition);
                    if (edge.Index >= parameters.Count)
                        return "type argument";

                    var parameter = parameters[edge.Index];
                    return DescribeDelegatePosition(named.OriginalDefinition, parameter) ??
                           "type argument " + parameter.Name;
                }
                default:
                    return "elements";
            }
        }

        private static string ParameterPosition(int index)
        {
            return "parameter #" + (index + 1).ToString(CultureInfo.InvariantCulture);
        }

        // A delegate type reads like a function pointer: the type argument that is the return type of `Invoke` is the
        // return, and one that is the type of a parameter is that parameter. Any other type argument has no name here.
        private static string? DescribeDelegatePosition(INamedTypeSymbol definition, ITypeParameterSymbol parameter)
        {
            if (definition.DelegateInvokeMethod is not { } invoke)
                return null;

            if (SymbolEqualityComparer.Default.Equals(invoke.ReturnType, parameter))
                return "return";

            for (var i = 0; i < invoke.Parameters.Length; i++)
            {
                if (SymbolEqualityComparer.Default.Equals(invoke.Parameters[i].Type, parameter))
                    return ParameterPosition(i);
            }

            return null;
        }
    }
}
