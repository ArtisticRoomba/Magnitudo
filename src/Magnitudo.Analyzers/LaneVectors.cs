using Microsoft.CodeAnalysis;

namespace Magnitudo.Analyzers;

/// <summary>
///     How a vector helper method combines the quantities of its operands.
/// </summary>
internal enum VectorRule
{
    /// <summary>
    ///     The result has no quantity the analyzer can follow.
    /// </summary>
    Unknown,

    /// <summary>
    ///     The operands must agree, and the result has their quantity: <c>Min</c>, <c>ConditionalSelect</c>,
    ///     <c>Create</c>, loads.
    /// </summary>
    Same,

    /// <summary>
    ///     The result has the first operand's quantity, and the others are not checked: <c>AndNot</c>.
    /// </summary>
    First,

    /// <summary>
    ///     The result is the product of two operands: <c>Multiply</c>, <c>Dot</c>.
    /// </summary>
    Multiply,

    /// <summary>
    ///     The result is the quotient of two operands.
    /// </summary>
    Divide,

    /// <summary>
    ///     <c>a * b + c</c>, where <c>c</c> must match the product.
    /// </summary>
    FusedMultiplyAdd,

    /// <summary>
    ///     The operands must agree, and the result is a mask or a <see cref="bool" /> with no quantity.
    /// </summary>
    Compare,

    /// <summary>
    ///     A bitwise AND, which keeps the quantity of the operand that is not a mask.
    /// </summary>
    Mask,

    /// <summary>
    ///     Writes the first operand's lanes to the destination that the second operand names.
    /// </summary>
    Store,

    /// <summary>
    ///     Writes the first operand's lanes, converted to a wider type, to the <see langword="out" /> arguments.
    /// </summary>
    Widen,

    /// <summary>
    ///     A square root, which halves the exponents of its operand.
    /// </summary>
    SquareRoot
}

/// <summary>
///     The rule of one vector helper method, with the parameters that hold no lane values.
/// </summary>
internal readonly struct VectorMethodRule
{
    private readonly int _skippedOrdinals;

    /// <param name="rule">How the operands combine.</param>
    /// <param name="skippedOrdinals">
    ///     Ordinals of parameters with the lane type that are still not operands, such as the condition of
    ///     <c>ConditionalSelect</c>. Ordinals count from zero in the static method, so an extension receiver is 0.
    /// </param>
    internal VectorMethodRule(VectorRule rule, params int[] skippedOrdinals)
        : this(rule, skippedOrdinals.Aggregate(0, (mask, ordinal) => mask | (1 << ordinal)), false)
    {
    }

    private VectorMethodRule(VectorRule rule, int skippedOrdinals, bool keepsAffine)
    {
        Rule = rule;
        _skippedOrdinals = skippedOrdinals;
        KeepsAffine = keepsAffine;
    }

    internal VectorRule Rule { get; }

    /// <summary>
    ///     Gets a value that tells whether the result is one of the operands, so it can stay an absolute quantity.
    /// </summary>
    /// <remarks>
    ///     <c>Min</c>, <c>Max</c>, <c>Create</c>, and <c>GetElement</c> return an operand value unchanged, as for the
    ///     scalar helpers of <c>Math</c>. <c>Add</c>, <c>Subtract</c>, and <c>CopySign</c> compute a new value, so
    ///     their result is never absolute. The flag matters only for <see cref="VectorRule.Same" />.
    /// </remarks>
    internal bool KeepsAffine { get; }

    /// <summary>
    ///     Returns a copy of this rule whose result keeps the absolute flag of its operands.
    /// </summary>
    internal VectorMethodRule WithKeepsAffine()
    {
        return new VectorMethodRule(Rule, _skippedOrdinals, true);
    }

    internal bool Skips(int ordinal)
    {
        return ordinal < 32 && (_skippedOrdinals & (1 << ordinal)) != 0;
    }
}

/// <summary>
///     Recognizes SIMD vector types and the helper methods that work on them.
/// </summary>
/// <remarks>
///     <para>
///         A lane vector is <see cref="System.Numerics.Vector{T}" /> or one of <c>Vector64&lt;T&gt;</c> to
///         <c>Vector512&lt;T&gt;</c>. Their arithmetic works lane by lane, so a vector has one quantity, the quantity
///         of each lane. The helper classes <see cref="System.Numerics.Vector" /> and <c>Vector64</c> to
///         <c>Vector512</c> share method names, so one table covers all of them.
///     </para>
///     <para>
///         Operands are found from parameter types, never from parameter names. A parameter of type <c>T</c>,
///         <c>ref T</c>, <c>T[]</c>, a span of <c>T</c>, or a lane vector holds lane values. An <see cref="int" />
///         index or an <see cref="UIntPtr" /> offset in a generic method does not. The few lane-typed parameters
///         that are not operands are listed by ordinal in the rule table.
///     </para>
///     <para>
///         Hardware intrinsic classes such as <c>Avx</c> and <c>AdvSimd</c> are not covered. Their results are
///         unknown.
///     </para>
/// </remarks>
internal static class LaneVectors
{
    private static readonly string[] NumericsNamespace = { "System", "Numerics" };
    private static readonly string[] IntrinsicsNamespace = { "System", "Runtime", "Intrinsics" };
    private static readonly string[] InteropServicesNamespace = { "System", "Runtime", "InteropServices" };
    private static readonly string[] CompilerServicesNamespace = { "System", "Runtime", "CompilerServices" };

    private static readonly Dictionary<string, VectorMethodRule> Rules = CreateRules();

    internal static bool IsLaneVector(ITypeSymbol? type)
    {
        return TryGetLaneType(type, out _);
    }

    /// <summary>
    ///     Returns <see langword="true" /> for a lane vector and gives its lane type, such as <see cref="float" />
    ///     for <c>Vector&lt;float&gt;</c>.
    /// </summary>
    internal static bool TryGetLaneType(ITypeSymbol? type, out ITypeSymbol lane)
    {
        lane = null!;
        if (type is not INamedTypeSymbol { TypeArguments.Length: 1 } named)
            return false;

        // Every operator and call passes through here. The check compares names, and the metadata name goes first
        // so that most types leave before the namespace walk.
        var definition = named.OriginalDefinition;
        bool isVector = definition.MetadataName switch
        {
            "Vector`1" => IsInNamespace(definition.ContainingNamespace, NumericsNamespace),
            "Vector64`1" or "Vector128`1" or "Vector256`1" or "Vector512`1" =>
                IsInNamespace(definition.ContainingNamespace, IntrinsicsNamespace),
            _ => false
        };

        if (!isVector)
            return false;

        lane = named.TypeArguments[0];
        return true;
    }

    /// <summary>
    ///     Returns <see langword="true" /> for a method on a vector helper class or on a lane vector type.
    /// </summary>
    internal static bool IsVectorMethod(IMethodSymbol method)
    {
        var type = method.ContainingType;
        return type is not null && (IsVectorHelper(type.OriginalDefinition) || IsLaneVector(type));
    }

    // The non-generic static classes `Vector`, `Vector64`, `Vector128`, `Vector256`, and `Vector512`.
    private static bool IsVectorHelper(INamedTypeSymbol definition)
    {
        if (definition.ContainingType is not null)
            return false;

        return definition.MetadataName switch
        {
            "Vector" => IsInNamespace(definition.ContainingNamespace, NumericsNamespace),
            "Vector64" or "Vector128" or "Vector256" or "Vector512" =>
                IsInNamespace(definition.ContainingNamespace, IntrinsicsNamespace),
            _ => false
        };
    }

    // Matches a namespace by its name chain, outermost name first, so no display string is built.
    internal static bool IsInNamespace(INamespaceSymbol? ns, string[] path)
    {
        for (int i = path.Length - 1; i >= 0; i--)
        {
            if (ns is null || ns.Name != path[i])
                return false;

            ns = ns.ContainingNamespace;
        }

        return ns is { IsGlobalNamespace: true };
    }

    // A non-generic type that is not nested.
    private static bool IsPlainType(INamedTypeSymbol? type, string name, string[] path)
    {
        return type is { ContainingType: null } && type.MetadataName == name &&
               IsInNamespace(type.ContainingNamespace, path);
    }

    /// <summary>
    ///     Returns the rule for a vector method, or an <see cref="VectorRule.Unknown" /> rule for a method not in
    ///     the table.
    /// </summary>
    internal static VectorMethodRule GetRule(IMethodSymbol method)
    {
        // A constructor of Vector<T> loads or broadcasts, like Create.
        string name = method.MethodKind == MethodKind.Constructor ? "Create" : method.Name;
        return Rules.TryGetValue(name, out var rule) ? rule : new VectorMethodRule(VectorRule.Unknown);
    }

    /// <summary>
    ///     Decides whether a parameter of a vector method takes lane values.
    /// </summary>
    /// <param name="method">The called method, constructed with its type arguments.</param>
    /// <param name="parameter">A parameter of <paramref name="method" />.</param>
    /// <param name="rule">The method's rule, which lists lane-typed parameters that are not operands.</param>
    internal static bool IsOperand(IMethodSymbol method, IParameterSymbol parameter, VectorMethodRule rule)
    {
        if (rule.Skips(parameter.Ordinal))
            return false;

        // The definition keeps T, so a Vector128<int> index (int) and its lanes (T) stay apart.
        var definitionType = parameter.OriginalDefinition.Type;
        if (definitionType is ITypeParameterSymbol || IsLaneVector(definitionType))
            return true;

        if (TryGetBufferElement(definitionType, out var element))
            return element is ITypeParameterSymbol || SymbolEqualityComparer.Default.Equals(element, GetLane(method));

        // A non-generic overload such as Vector128.Create(float, float, float, float) spells out the lane type.
        bool isGeneric = method.OriginalDefinition.IsGenericMethod ||
                         method.ContainingType.OriginalDefinition.IsGenericType;
        return !isGeneric && SymbolEqualityComparer.Default.Equals(definitionType, GetLane(method));
    }

    /// <summary>
    ///     Returns <see langword="true" /> for <see cref="Span{T}" />, <see cref="ReadOnlySpan{T}" />,
    ///     <see cref="Memory{T}" />, and <see cref="ReadOnlyMemory{T}" />.
    /// </summary>
    internal static bool IsSpanOrMemory(INamedTypeSymbol type)
    {
        return IsInSystem(type) && type.Name is "Span" or "ReadOnlySpan" or "Memory" or "ReadOnlyMemory";
    }

    private static bool IsSpan(INamedTypeSymbol type)
    {
        return IsInSystem(type) && type.Name is "Span" or "ReadOnlySpan";
    }

    private static bool IsInSystem(INamedTypeSymbol type)
    {
        return type.ContainingNamespace is { Name: "System", ContainingNamespace.IsGlobalNamespace: true };
    }

    /// <summary>
    ///     Returns <see langword="true" /> for an array, <see cref="Span{T}" />, or <see cref="ReadOnlySpan{T}" />,
    ///     and gives its element type.
    /// </summary>
    internal static bool TryGetBufferElement(ITypeSymbol type, out ITypeSymbol element)
    {
        switch (type)
        {
            case IArrayTypeSymbol array:
                element = array.ElementType;
                return true;
            case INamedTypeSymbol { TypeArguments.Length: 1 } named when IsSpan(named):
                element = named.TypeArguments[0];
                return true;
            default:
                element = null!;
                return false;
        }
    }

    /// <summary>
    ///     Returns <see langword="true" /> for methods that return a reference to an element of their first argument:
    ///     <c>MemoryMarshal.GetArrayDataReference</c>, <c>MemoryMarshal.GetReference</c>, and <c>Unsafe.Add</c>.
    /// </summary>
    /// <remarks>
    ///     These feed <c>Vector.LoadUnsafe</c> and <c>StoreUnsafe</c>. For <c>Unsafe.Add</c> the first argument is
    ///     already an element reference.
    /// </remarks>
    internal static bool IsElementReference(IMethodSymbol method)
    {
        var type = method.ContainingType;
        return method.Name switch
        {
            "GetArrayDataReference" or "GetReference" => IsPlainType(type, "MemoryMarshal", InteropServicesNamespace),
            "Add" => IsPlainType(type, "Unsafe", CompilerServicesNamespace),
            _ => false
        };
    }

    /// <summary>
    ///     Returns <see langword="true" /> for <c>MemoryMarshal.Cast&lt;T, Vector&lt;T&gt;&gt;</c> and the reverse
    ///     direction, which regroup elements into lanes without changing their values.
    /// </summary>
    internal static bool IsLaneCast(IMethodSymbol method)
    {
        if (method.Name != "Cast" ||
            !IsPlainType(method.ContainingType, "MemoryMarshal", InteropServicesNamespace) ||
            method.TypeArguments.Length != 2)
            return false;

        var from = method.TypeArguments[0];
        var to = method.TypeArguments[1];
        return SymbolEqualityComparer.Default.Equals(from, to) ||
               (TryGetLaneType(to, out var lane) && SymbolEqualityComparer.Default.Equals(lane, from)) ||
               (TryGetLaneType(from, out lane) && SymbolEqualityComparer.Default.Equals(lane, to));
    }

    /// <summary>
    ///     Returns the lane type of a call: that of its first vector parameter, otherwise that of its result.
    /// </summary>
    private static ITypeSymbol? GetLane(IMethodSymbol method)
    {
        foreach (var parameter in method.Parameters)
        {
            if (TryGetLaneType(parameter.Type, out var lane))
                return lane;
        }

        if (method.MethodKind == MethodKind.Constructor && TryGetLaneType(method.ContainingType, out var own))
            return own;

        return TryGetLaneType(method.ReturnType, out var result) ? result : null;
    }

    private static Dictionary<string, VectorMethodRule> CreateRules()
    {
        var rules = new Dictionary<string, VectorMethodRule>(StringComparer.Ordinal);

        void Add(VectorRule rule, params string[] names)
        {
            foreach (string name in names)
                rules[name] = new VectorMethodRule(rule);
        }

        Add(
            VectorRule.Same,
            "Abs", "Negate", "Add", "Subtract",
            "Min", "Max", "MinNumber", "MaxNumber", "MinNative", "MaxNative",
            "MinMagnitude", "MaxMagnitude", "MinMagnitudeNumber", "MaxMagnitudeNumber",
            "Clamp", "ClampNative", "Round", "Floor", "Ceiling", "Truncate",
            "Narrow", "WidenLower", "WidenUpper",
            "ConvertToSingle", "ConvertToDouble", "ConvertToInt32", "ConvertToInt64",
            "Create", "CreateScalar", "CreateScalarUnsafe",
            "Load", "LoadUnsafe", "LoadAligned", "LoadAlignedNonTemporal",
            "GetElement", "ToScalar", "WithElement", "GetLower", "GetUpper", "WithLower", "WithUpper", "Sum",
            "AsVector", "AsVector64", "AsVector128", "AsVector256", "AsVector512");

        Add(VectorRule.First, "AndNot");
        Add(VectorRule.Multiply, "Multiply", "Dot");
        Add(VectorRule.Divide, "Divide");
        Add(VectorRule.FusedMultiplyAdd, "FusedMultiplyAdd", "MultiplyAddEstimate");
        Add(
            VectorRule.Compare,
            "Equals", "EqualsAll", "EqualsAny",
            "LessThan", "LessThanAll", "LessThanAny",
            "LessThanOrEqual", "LessThanOrEqualAll", "LessThanOrEqualAny",
            "GreaterThan", "GreaterThanAll", "GreaterThanAny",
            "GreaterThanOrEqual", "GreaterThanOrEqualAll", "GreaterThanOrEqualAny");

        Add(VectorRule.Mask, "BitwiseAnd");
        Add(VectorRule.Store, "Store", "StoreUnsafe", "StoreAligned", "StoreAlignedNonTemporal", "CopyTo", "TryCopyTo");
        Add(VectorRule.Widen, "Widen");

        // System.Numerics.Vector calls it SquareRoot, and Vector64 to Vector512 call it Sqrt.
        Add(VectorRule.SquareRoot, "SquareRoot", "Sqrt");

        // ConditionalSelect(condition, left, right): the condition has the lane type but is a mask.
        rules["ConditionalSelect"] = new VectorMethodRule(VectorRule.Same, 0);

        // CopySign(value, sign): only the sign of the second operand is used.
        rules["CopySign"] = new VectorMethodRule(VectorRule.Same, 1);

        // These return an operand value unchanged, so an absolute quantity stays absolute. The conversions
        // (Narrow, Widen, ConvertTo) and the sums are left out, because they compute a new value.
        foreach (string name in new[]
                 {
                     "Abs", "Min", "Max", "MinNumber", "MaxNumber", "MinNative", "MaxNative",
                     "MinMagnitude", "MaxMagnitude", "MinMagnitudeNumber", "MaxMagnitudeNumber",
                     "Clamp", "ClampNative", "ConditionalSelect",
                     "Create", "CreateScalar", "CreateScalarUnsafe",
                     "Load", "LoadUnsafe", "LoadAligned", "LoadAlignedNonTemporal",
                     "GetElement", "ToScalar", "WithElement", "GetLower", "GetUpper", "WithLower", "WithUpper",
                     "AsVector", "AsVector64", "AsVector128", "AsVector256", "AsVector512"
                 })
        {
            rules[name] = rules[name].WithKeepsAffine();
        }

        return rules;
    }
}
