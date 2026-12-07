using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Magnitudo.Analyzers;

public sealed partial class DimensionalAnalysisAnalyzer
{
    internal sealed partial class QuantityAnalysis
    {
        // `OperationKind.ListPattern` and `SlicePattern` appeared in Roslyn 4.4. The numeric values let the analyzer
        // read C# 11 patterns without referencing them.
        private const int ListPatternKind = 121;
        private const int SlicePatternKind = 122;

        /// <summary>
        ///     Reports QNT002 when <c>x is Metre m</c> names an alias that differs from the known quantity of
        ///     <c>x</c>.
        /// </summary>
        /// <remarks>
        ///     An unknown input is not a claim here. A pattern nested in a property, positional, or list pattern takes
        ///     the shadow of the matched member, <c>Deconstruct</c> parameter, tuple element, or collection element.
        /// </remarks>
        internal void AnalyzeDeclarationPattern(OperationAnalysisContext context)
        {
            var pattern = (IDeclarationPatternOperation)context.Operation;
            if (pattern.Syntax is not DeclarationPatternSyntax syntax)
                return;

            if (GetTypeSyntaxQuantity(syntax.Type) is { IsKnown: true } target)
                ReportPatternType(context, syntax.Type, target, PatternInputShadow(pattern));
        }

        /// <summary>
        ///     Reports QNT002 when a type check such as <c>x is Metre</c> or <c>case Metre:</c> names an alias that
        ///     differs from the known quantity of the input.
        /// </summary>
        /// <remarks>
        ///     The check applies only when the written type is a catalog alias. The report has the message of a
        ///     declaration pattern.
        /// </remarks>
        internal void AnalyzeTypePattern(OperationAnalysisContext context)
        {
            switch (context.Operation)
            {
                case IIsTypeOperation { Syntax: BinaryExpressionSyntax { Right: TypeSyntax type } } isType:
                    if (GetTypeSyntaxQuantity(type) is { IsKnown: true } isTarget)
                        ReportPatternType(context, type, isTarget, ValueShadow(isType.ValueOperand));

                    break;
                case ITypePatternOperation pattern:
                {
                    var type = pattern.Syntax switch
                    {
                        TypePatternSyntax typePattern => typePattern.Type,
                        ConstantPatternSyntax { Expression: TypeSyntax constant } => constant,
                        TypeSyntax label => label,
                        _ => null
                    };

                    if (type is not null && GetTypeSyntaxQuantity(type) is { IsKnown: true } target)
                        ReportPatternType(context, type, target, PatternInputShadow(pattern));

                    break;
                }
            }
        }

        /// <summary>
        ///     Reports QNT001 when a constant or relational pattern names a constant of a different quantity than the
        ///     input, as in <c>length is Limit</c> or <c>length is &gt; Limit</c>.
        /// </summary>
        /// <remarks>
        ///     A pattern compares like <c>==</c> or the relational operator it writes. A literal and a plain
        ///     <c>const</c> have no quantity, so they never conflict. A constant <c>case</c> label of a switch
        ///     statement is the same check.
        /// </remarks>
        internal void AnalyzeConstantPattern(OperationAnalysisContext context)
        {
            switch (context.Operation)
            {
                case IConstantPatternOperation constant:
                    CompareConstantWithInput(context, constant, constant.Value, "==");
                    break;
                case IRelationalPatternOperation relational:
                    var text = relational.Syntax is RelationalPatternSyntax syntax
                        ? syntax.OperatorToken.Text
                        : relational.OperatorKind.ToString();

                    CompareConstantWithInput(context, relational, relational.Value, text);
                    break;
                case ISingleValueCaseClauseOperation { Parent: ISwitchCaseOperation { Parent: ISwitchOperation owner } } label:
                    CompareConstantWithInput(context, label, label.Value, "==", owner.Value);
                    break;
            }
        }

        // The input is built only for a constant that names a quantity. A case label has no pattern, so the caller
        // passes the switch value.
        private void CompareConstantWithInput(
            OperationAnalysisContext context, IOperation site, IOperation constant, string operatorText,
            IOperation? switchValue = null)
        {
            if (Infer(constant) is not { IsKnown: true } value)
                return;

            var input = switchValue is null ? PatternInputShadow(site) : ValueShadow(switchValue);
            ReportBranchMismatch(context, site.Syntax, operatorText, LeafQuantity(input, null), value);
        }

        // The caller reads the target first, so an input is built only for a pattern that names a quantity.
        private void ReportPatternType(
            OperationAnalysisContext context, TypeSyntax typeSyntax, QuantityValue target, Shadow input)
        {
            var value = LeafQuantity(input, null);
            if (!AreIncompatible(target, value))
                return;

            context.ReportDiagnostic(
                Diagnostic.Create(
                    Diagnostics.IncompatibleAssignment,
                    typeSyntax.GetLocation(),
                    Text(value),
                    Text(target),
                    Difference(target, value, ValueFactor)));
        }

        /// <summary>
        ///     Returns the shadow of the value that a pattern matches.
        /// </summary>
        /// <param name="pattern">A declaration, type, <c>var</c>, or other pattern, possibly nested.</param>
        /// <returns>
        ///     The shadow of the value of an <c>is</c> expression, a <c>switch</c> statement, or a switch expression.
        ///     In a property pattern it is the matched member. In a positional pattern it is the tuple element or the
        ///     <c>Deconstruct</c> parameter. In a list pattern it is the element. A slice matches the whole input. The
        ///     result is <see cref="Shadow.Opaque" /> when the analyzer cannot name the input.
        /// </returns>
        /// <remarks>
        ///     An <c>and</c> pattern, an <c>or</c> pattern, and <c>not</c> pass the input to the pattern inside.
        ///     Parentheses leave no operation. C# allows a declaration under <c>and</c> and under a top-level
        ///     <c>not</c>, as in <c>nullableLength is not Metre m</c>. A property pattern projects the member through
        ///     the input, so <c>box is { Item: Second s }</c> on a <c>Box&lt;Metre&gt;</c> sees a length.
        /// </remarks>
        internal Shadow PatternInputShadow(IOperation pattern)
        {
            var parent = SkipTransparentPatterns(pattern, out var child);
            switch (parent)
            {
                case IIsPatternOperation isPattern:
                    return ValueShadow(isPattern.Value);
                case IPatternCaseClauseOperation { Parent: ISwitchCaseOperation { Parent: ISwitchOperation switchOperation } }:
                    return ValueShadow(switchOperation.Value);
                case ISwitchExpressionArmOperation { Parent: ISwitchExpressionOperation switchExpression }:
                    return ValueShadow(switchExpression.Value);
                case IPropertySubpatternOperation { Parent: IRecursivePatternOperation owner } subpattern:
                    return PropertySubpatternShadow(owner, subpattern);
                case IRecursivePatternOperation recursive when child is IPatternOperation childPattern:
                    return PositionalSubpatternShadow(recursive, childPattern);
                case { } list when (int)list.Kind == ListPatternKind:
                {
                    var input = PatternInputShadow(list);
                    return (int)child.Kind == SlicePatternKind ? input : ListElementShadow(input);
                }
                case { } slice when (int)slice.Kind == SlicePatternKind:
                    return PatternInputShadow(slice);
                default:
                    return Shadow.Opaque;
            }
        }

        // The input of a recursive pattern, typed by the type that the pattern writes. `obj is Box<Metre> { ... }`
        // reads the members of `Box<Metre>`, not of `object`.
        private Shadow RecursiveReceiver(IRecursivePatternOperation recursive)
        {
            var input = PatternInputShadow(recursive);
            if (recursive.Syntax is RecursivePatternSyntax { Type: { } written } &&
                recursive.MatchedType is { } matched &&
                (input.Type is null || !SameDefinition(input.Type, matched)))
                return ReadType(written, matched);

            return input;
        }

        private Shadow PropertySubpatternShadow(IRecursivePatternOperation owner, IPropertySubpatternOperation subpattern)
        {
            var shadow = MemberChainShadow(subpattern.Member, RecursiveReceiver(owner));
            if (shadow.Kind is ShadowKind.Opaque or ShadowKind.Leaf && !shadow.Quantity.IsKnown &&
                Infer(subpattern.Member) is { IsKnown: true } inferred)
                return WithLeafQuantity(shadow, inferred);

            return shadow;
        }

        // `{ Core.Value: ... }` chains two members, and the first one reads the pattern input. A member of an anonymous
        // object lives in `Shadow.Members`, as in `ShadowOf`.
        private Shadow MemberChainShadow(IOperation? member, Shadow input)
        {
            switch (member)
            {
                case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.PatternInput }:
                    return input;
                case IFieldReferenceOperation field:
                    return DeclaredMemberShadow(MemberChainShadow(field.Instance, input), field.Field);
                case IPropertyReferenceOperation { Property.ContainingType.IsAnonymousType: true } anonymous:
                    return AnonymousMember(MemberChainShadow(anonymous.Instance, input), anonymous.Property);
                case IPropertyReferenceOperation { Property.IsIndexer: false } property:
                    return DeclaredMemberShadow(MemberChainShadow(property.Instance, input), property.Property);
                default:
                    return Shadow.Opaque;
            }
        }

        private Shadow PositionalSubpatternShadow(IRecursivePatternOperation recursive, IPatternOperation child)
        {
            var index = recursive.DeconstructionSubpatterns.IndexOf(child);
            if (index < 0)
                return Shadow.Opaque;

            return DeconstructElement(RecursiveReceiver(recursive), recursive.DeconstructSymbol as IMethodSymbol, index);
        }

        // The element of the input of a list pattern. A type that is not enumerable, such as a custom list, gives the
        // element through its `int` indexer.
        private Shadow ListElementShadow(Shadow input)
        {
            var element = ElementOf(input);
            if (element.Kind != ShadowKind.Opaque)
                return element;

            for (var type = input.Type; type is not null; type = type.BaseType)
            {
                foreach (var member in type.GetMembers())
                {
                    if (member is IPropertySymbol { IsIndexer: true, Parameters.Length: 1 } indexer &&
                        indexer.Parameters[0].Type.SpecialType == SpecialType.System_Int32)
                        return DeclaredMemberShadow(input, indexer);
                }
            }

            return Shadow.Opaque;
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
    }
}
