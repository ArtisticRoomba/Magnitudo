using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;

namespace Magnitudo.Analyzers;

public sealed partial class DimensionalAnalysisAnalyzer
{
    internal sealed partial class QuantityAnalysis
    {
        // The answer reads declarations only, so it is fixed for a symbol. Two threads can compute the same entry,
        // and both get the same answer.
        private readonly ConcurrentDictionary<IMethodSymbol, bool> _quantityFunctions =
            new(SymbolEqualityComparer.Default);

        /// <summary>
        ///     Decides whether a user-defined operator or conversion follows the quantity rules of a method call.
        /// </summary>
        /// <remarks>
        ///     The method is a function with its own signature when this compilation declares it or when a quantity
        ///     attribute marks its return or a parameter. A conversion that is not a function, such as those of
        ///     <c>Half</c>, <c>Int128</c>, and <c>BigInteger</c>, only changes the representation. It keeps the
        ///     quantity of the operand, like a cast to <c>float</c>.
        /// </remarks>
        private bool IsQuantityFunction(IMethodSymbol method)
        {
            if (_quantityFunctions.TryGetValue(method, out var cached))
                return cached;

            var result = ComputeIsQuantityFunction(method);
            _quantityFunctions[method] = result;
            return result;
        }

        private bool ComputeIsQuantityFunction(IMethodSymbol method)
        {
            if (IsDeclaredInSource(method) || GetMethodReturnQuantity(method).IsKnown)
                return true;

            foreach (var parameter in method.Parameters)
            {
                if (GetSymbolQuantity(parameter).IsKnown)
                    return true;
            }

            return false;
        }
    }
}
