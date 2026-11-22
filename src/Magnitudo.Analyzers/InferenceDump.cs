using System.Text;
using Microsoft.CodeAnalysis;

namespace Magnitudo.Analyzers;

public sealed partial class DimensionalAnalysisAnalyzer
{
    internal sealed partial class QuantityAnalysis
    {
        private const int MaxDumpTextLength = 80;

        /// <summary>
        ///     Lists the inferred quantity of every annotated operation in <paramref name="tree" />, one line each.
        /// </summary>
        /// <param name="tree">The syntax tree to walk. It must belong to the compilation of this analysis.</param>
        /// <param name="token">The cancellation token.</param>
        /// <returns>
        ///     Lines of <c>line:column</c>, kind, source text, root quantity, and element quantity, separated by tabs.
        ///     The order is by position, then kind, so the output is stable. Operations with no known quantity are
        ///     skipped. The output exists to diff inference before and after a refactor.
        /// </returns>
        internal IEnumerable<string> DumpInference(SyntaxTree tree, CancellationToken token)
        {
            var model = _semanticModels.GetOrAdd(tree, t => _compilation.GetSemanticModel(t));
            var seen = new HashSet<IOperation>();
            var rows = new List<(int Start, string Kind, string Line)>();

            foreach (var node in tree.GetRoot(token).DescendantNodesAndSelf())
            {
                token.ThrowIfCancellationRequested();
                var operation = model.GetOperation(node, token);
                if (operation is null || !seen.Add(operation))
                    continue;

                var root = Infer(operation);
                var element = GetElementQuantity(operation, null);
                if (!IsKnownOrLiteral(root) && !IsKnownOrLiteral(element))
                    continue;

                var span = operation.Syntax.Span;
                var start = tree.GetLineSpan(span).StartLinePosition;
                var position = $"{start.Line + 1}:{start.Character + 1}";
                var kind = operation.Kind.ToString();
                rows.Add((span.Start, kind,
                    $"{position}\t{kind}\t{NormalizeDumpText(operation.Syntax.ToString())}\troot={root}\telement={element}"));
            }

            return rows
                .OrderBy(row => row.Start)
                .ThenBy(row => row.Kind, StringComparer.Ordinal)
                .ThenBy(row => row.Line, StringComparer.Ordinal)
                .Select(row => row.Line)
                .ToList();
        }

        private static bool IsKnownOrLiteral(QuantityValue value)
        {
            return value.IsKnown || value.IsLiteralScalar;
        }

        private static string NormalizeDumpText(string text)
        {
            var builder = new StringBuilder();
            var pendingSpace = false;
            foreach (var c in text)
            {
                if (char.IsWhiteSpace(c))
                {
                    pendingSpace = builder.Length > 0;
                    continue;
                }

                if (pendingSpace)
                    builder.Append(' ');

                pendingSpace = false;
                builder.Append(c);
            }

            return builder.Length <= MaxDumpTextLength ? builder.ToString() : builder.ToString(0, MaxDumpTextLength);
        }
    }
}
