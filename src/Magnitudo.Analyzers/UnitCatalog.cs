using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Magnitudo.Analyzers;

/// <summary>
///     The parsed contents of all <c>*.magnitudo</c> files: quantity definitions and unit conversions.
/// </summary>
internal sealed class UnitCatalog
{
    private readonly ImmutableDictionary<string, QuantityDefinition> _byAlias;
    private readonly ImmutableDictionary<string, QuantityDefinition> _byId;

    private UnitCatalog(
        IEnumerable<QuantityDefinition> definitions,
        IEnumerable<UnitConversionDefinition>? conversions = null)
    {
        QuantityDefinition[] materialized = definitions.ToArray();
        _byAlias = materialized.ToImmutableDictionary(
            definition => definition.Alias,
            StringComparer.Ordinal);

        // The first definition wins if an ID repeats. Parse rejects duplicates before it builds a catalog.
        _byId = materialized.GroupBy(definition => definition.Id, StringComparer.Ordinal)
            .ToImmutableDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        Definitions = materialized.ToImmutableArray();
        Conversions = (conversions ?? Array.Empty<UnitConversionDefinition>()).ToImmutableArray();
    }

    internal ImmutableArray<QuantityDefinition> Definitions { get; }
    internal ImmutableArray<UnitConversionDefinition> Conversions { get; }

    internal static UnitCatalog Empty { get; } = new(Array.Empty<QuantityDefinition>());

    internal bool TryGetAlias(string alias, out QuantityDefinition definition)
    {
        return _byAlias.TryGetValue(alias, out definition!);
    }

    internal bool TryGetId(string id, out QuantityDefinition definition)
    {
        return _byId.TryGetValue(id, out definition!);
    }

    /// <summary>
    ///     Parses every <c>*.magnitudo</c> file in <paramref name="files" />.
    /// </summary>
    /// <param name="files">The additional files of the compilation. Other extensions are ignored.</param>
    /// <param name="cancellationToken">Cancels reading the file text.</param>
    /// <param name="reportDiagnostic">
    ///     Receives QNT000 for each invalid line. When <see langword="null" />, the parser skips invalid lines silently.
    /// </param>
    /// <returns>
    ///     The catalog, or <see cref="Empty" /> when no line defines a quantity. A catalog with only conversion
    ///     lines is empty, but it still reports each conversion as an unknown quantity. The generator and the analyzer both call
    ///     this method, but only the generator passes <paramref name="reportDiagnostic" />. That way each error is
    ///     reported once.
    /// </returns>
    internal static UnitCatalog Parse(
        IEnumerable<AdditionalText> files, CancellationToken cancellationToken,
        Action<Diagnostic>? reportDiagnostic = null)
    {
        var pending = new List<PendingDefinition>();
        var conversions = new List<UnitConversionDefinition>();
        var conversionNames = new HashSet<string>(StringComparer.Ordinal);
        var aliases = new HashSet<string>(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var failedIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var file in files.Where(file =>
                     file.Path.EndsWith(".magnitudo", StringComparison.OrdinalIgnoreCase)))
        {
            var text = file.GetText(cancellationToken);
            if (text is null)
                continue;

            for (int lineIndex = 0; lineIndex < text.Lines.Count; lineIndex++)
            {
                string line = text.Lines[lineIndex].ToString().Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                    continue;

                try
                {
                    if (IsConversionLine(line))
                    {
                        var conversion = ParseConversionLine(line);
                        if (!conversionNames.Add(conversion.UnitName))
                            throw new FormatException($"Conversion unit '{conversion.UnitName}' is declared more than once.");

                        conversion.Source = new LineSource(file.Path, text, lineIndex);
                        conversions.Add(conversion);
                    }
                    else
                    {
                        var definition = ParseQuantityLine(line);
                        if (aliases.Contains(definition.Alias))
                            throw new FormatException($"Alias '{definition.Alias}' is declared more than once.");

                        if (ids.Contains(definition.Id))
                            throw new FormatException($"Quantity ID '{definition.Id}' is declared more than once.");

                        aliases.Add(definition.Alias);
                        ids.Add(definition.Id);

                        definition.Source = new LineSource(file.Path, text, lineIndex);
                        pending.Add(definition);
                    }
                }
                catch (FormatException exception)
                {
                    // A derived line that references this ID reports a skipped line, not an unknown ID.
                    if (!IsConversionLine(line) && line.Split('|')[0].Trim() is { } failedId &&
                        IsIdentifier(failedId) && !ids.Contains(failedId))
                        failedIds.Add(failedId);

                    reportDiagnostic?.Invoke(CreateDiagnostic(new LineSource(file.Path, text, lineIndex), exception.Message));
                }
            }
        }

        var definitions = ResolveDefinitions(pending, failedIds, reportDiagnostic);
        if (definitions.Count == 0 && conversions.Count == 0)
            return Empty;

        // A conversion needs a resolved quantity. The generator reads only the valid conversions, so an invalid one
        // never reaches generated code.
        var known = new HashSet<string>(definitions.Select(definition => definition.Id), StringComparer.Ordinal);
        var valid = new List<UnitConversionDefinition>();
        foreach (var conversion in conversions)
        {
            if (known.Contains(conversion.QuantityId))
            {
                valid.Add(conversion);
                continue;
            }

            var reason = ids.Contains(conversion.QuantityId) || failedIds.Contains(conversion.QuantityId)
                ? $"references quantity '{conversion.QuantityId}', which is skipped because its line has an error."
                : $"references unknown quantity '{conversion.QuantityId}'.";
            reportDiagnostic?.Invoke(CreateDiagnostic(conversion.Source!, $"Conversion '{conversion.UnitName}' {reason}"));
        }

        return definitions.Count == 0 ? Empty : new UnitCatalog(definitions, valid);
    }

    private static Diagnostic CreateDiagnostic(LineSource source, string message)
    {
        var textLine = source.Text.Lines[source.LineIndex];
        var location = Location.Create(
            source.Path,
            textLine.Span,
            new LinePositionSpan(
                new LinePosition(source.LineIndex, 0),
                new LinePosition(source.LineIndex, textLine.Span.Length)));

        return Diagnostic.Create(Diagnostics.InvalidCatalog, location, message);
    }

    /// <summary>
    ///     Resolves the derived lines once the parser has read every file, so a line can reference a quantity
    ///     that a later line or file declares.
    /// </summary>
    /// <param name="pending">The lines that passed the per-line checks, in catalog order.</param>
    /// <param name="failedIds">The IDs of lines that failed the per-line checks.</param>
    /// <param name="reportDiagnostic">Receives QNT000 on each line that fails to resolve.</param>
    /// <returns>
    ///     The definitions in catalog order. A line that references an unknown ID, a cycle, an overflowing exponent, or
    ///     a skipped line is left out.
    /// </returns>
    private static List<QuantityDefinition> ResolveDefinitions(
        List<PendingDefinition> pending, HashSet<string> failedIds, Action<Diagnostic>? reportDiagnostic)
    {
        var byId = pending.ToDictionary(definition => definition.Id, StringComparer.Ordinal);
        var results = new Dictionary<string, Resolution>(StringComparer.Ordinal);
        var stack = new List<string>();
        var definitions = new List<QuantityDefinition>();

        foreach (var definition in pending)
        {
            var resolution = Resolve(definition.Id, byId, failedIds, results, stack);
            if (resolution.Dimensions is null)
            {
                reportDiagnostic?.Invoke(CreateDiagnostic(definition.Source!, resolution.Message!));
                continue;
            }

            definitions.Add(
                new QuantityDefinition(
                    definition.Id, definition.Alias, definition.StorageType, resolution.Dimensions,
                    definition.Kind, definition.IsAffine));
        }

        return definitions;
    }

    /// <summary>
    ///     Resolves one line. The result is cached, so each line is evaluated once.
    /// </summary>
    /// <remarks>
    ///     <paramref name="stack" /> holds the IDs being resolved. A reference to an ID on the stack is a cycle. Every line
    ///     in the cycle reports the cycle. A line outside the cycle that references it reports the missing ID.
    /// </remarks>
    private static Resolution Resolve(
        string id, Dictionary<string, PendingDefinition> byId, HashSet<string> failedIds,
        Dictionary<string, Resolution> results, List<string> stack)
    {
        if (results.TryGetValue(id, out var cached))
            return cached;

        var definition = byId[id];
        if (definition.Expression is null)
            return results[id] = new Resolution(definition.Dimensions!, null, null);

        stack.Add(id);
        Resolution resolution;
        try
        {
            var exponents = Evaluate(definition.Expression, id, byId, failedIds, results, stack);
            resolution = new Resolution(new DimensionVector(exponents.ToImmutableSortedDictionary(StringComparer.Ordinal)), null, null);
        }
        catch (ResolveException exception)
        {
            resolution = new Resolution(null, exception.Message, exception.CycleMembers);
        }
        finally
        {
            stack.RemoveAt(stack.Count - 1);
        }

        return results[id] = resolution;
    }

    private static Dictionary<string, int> Evaluate(
        DimensionExpression expression, string owner, Dictionary<string, PendingDefinition> byId,
        HashSet<string> failedIds, Dictionary<string, Resolution> results, List<string> stack)
    {
        try
        {
            switch (expression.Operator)
            {
                case ExpressionOperator.One:
                    return new Dictionary<string, int>(StringComparer.Ordinal);
                case ExpressionOperator.Reference:
                    return EvaluateReference(expression.Id!, owner, byId, failedIds, results, stack);
                case ExpressionOperator.Power:
                {
                    var operand = Evaluate(expression.Left!, owner, byId, failedIds, results, stack);
                    var powered = new Dictionary<string, int>(StringComparer.Ordinal);
                    foreach (var pair in operand)
                    {
                        int exponent = checked(pair.Value * expression.Exponent);
                        if (exponent != 0)
                            powered[pair.Key] = exponent;
                    }

                    return powered;
                }
                default:
                {
                    var left = Evaluate(expression.Left!, owner, byId, failedIds, results, stack);
                    var right = Evaluate(expression.Right!, owner, byId, failedIds, results, stack);
                    int sign = expression.Operator == ExpressionOperator.Multiply ? 1 : -1;
                    foreach (var pair in right)
                    {
                        left.TryGetValue(pair.Key, out int current);
                        int exponent = checked(current + sign * pair.Value);
                        if (exponent == 0)
                            left.Remove(pair.Key);
                        else
                            left[pair.Key] = exponent;
                    }

                    return left;
                }
            }
        }
        catch (OverflowException)
        {
            throw new ResolveException("A dimension exponent is outside the range of an integer.", null);
        }
    }

    private static Dictionary<string, int> EvaluateReference(
        string referenced, string owner, Dictionary<string, PendingDefinition> byId,
        HashSet<string> failedIds, Dictionary<string, Resolution> results, List<string> stack)
    {
        if (failedIds.Contains(referenced) && !byId.ContainsKey(referenced))
            throw new ResolveException(
                $"Dimensions reference quantity '{referenced}', which is skipped because its line has an error.", null);

        if (!byId.ContainsKey(referenced))
            throw new ResolveException($"Dimensions reference unknown quantity '{referenced}'.", null);

        int index = stack.IndexOf(referenced);
        if (index >= 0)
        {
            var members = stack.Skip(index).ToArray();
            throw new ResolveException(
                $"Quantity '{referenced}' depends on itself: {string.Join(" -> ", members.Append(referenced))}.",
                members);
        }

        var resolution = Resolve(referenced, byId, failedIds, results, stack);
        if (resolution.Dimensions is not null)
            return resolution.Dimensions.ToExponentDictionary();

        if (resolution.CycleMembers is not null && resolution.CycleMembers.Contains(owner))
            throw new ResolveException(resolution.Message!, resolution.CycleMembers);

        throw new ResolveException(
            $"Dimensions reference quantity '{referenced}', which is skipped because its line has an error.", null);
    }

    private static PendingDefinition ParseQuantityLine(string line)
    {
        string[] parts = line.Split('|');
        if (parts.Length is not (4 or 5))
            throw new FormatException("Expected 'id | alias | storage type | dimensions [| options]'.");

        string id = parts[0].Trim();
        string alias = parts[1].Trim();
        string storageType = parts[2].Trim();
        if (!IsIdentifier(id) || !IsIdentifier(alias) || storageType.Length == 0)
            throw new FormatException("Quantity IDs and aliases must be identifiers and a storage type is required.");

        if (IsReservedAliasName(alias))
            throw new FormatException($"Alias '{alias}' is a C# keyword.");

        if (StorageTypes.IsNativeInteger(storageType))
            throw new FormatException(
                $"Storage type '{storageType}' is not supported. Use 'int' or 'long'.");

        string dimensionText = parts[3].Trim();
        DimensionVector? vector = null;
        DimensionExpression? expression = null;
        if (dimensionText.Contains('='))
            vector = ParseDimensionPairs(dimensionText);
        else if (dimensionText.Length == 0 || dimensionText == "1")
            vector = DimensionVector.Dimensionless;
        else
            expression = DimensionExpressionParser.Parse(dimensionText);

        string? kind = null;
        var isAffine = false;
        if (parts.Length == 5)
            ParseOptions(parts[4], out kind, out isAffine);

        return new PendingDefinition(id, alias, storageType, vector, expression, kind, isAffine);
    }

    private static DimensionVector ParseDimensionPairs(string dimensionText)
    {
        var dimensions = ImmutableSortedDictionary.CreateBuilder<string, int>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (string dimensionEntry in dimensionText.Split(','))
        {
            string[] pair = dimensionEntry.Split('=');
            if (pair.Length != 2 ||
                !IsIdentifier(pair[0].Trim()) ||
                !int.TryParse(
                    pair[1].Trim(),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out int exponent))
                throw new FormatException($"Invalid dimension entry '{dimensionEntry.Trim()}'.");

            string name = pair[0].Trim();
            if (!names.Add(name))
                throw new FormatException($"Dimension '{name}' is listed more than once.");

            if (exponent != 0)
                dimensions[name] = exponent;
        }

        return new DimensionVector(dimensions.ToImmutable());
    }

    /// <summary>
    ///     Parses the fifth field of a quantity line: a comma-separated list of <c>kind=name</c> and <c>affine</c>.
    /// </summary>
    /// <param name="text">The field text.</param>
    /// <param name="kind">The kind name, or <see langword="null" /> when the field has no <c>kind</c> option.</param>
    /// <param name="isAffine">Whether the field has the <c>affine</c> option.</param>
    /// <exception cref="FormatException">
    ///     The field is empty, has an unknown option, or repeats an option. The kind name must be an identifier.
    /// </exception>
    private static void ParseOptions(string text, out string? kind, out bool isAffine)
    {
        kind = null;
        isAffine = false;
        if (text.Trim().Length == 0)
            throw new FormatException("The options field is empty. Use 'kind=<name>' or 'affine'.");

        foreach (string entry in text.Split(','))
        {
            string option = entry.Trim();
            if (option == "affine")
            {
                if (isAffine)
                    throw new FormatException("Option 'affine' is listed more than once.");

                isAffine = true;
                continue;
            }

            if (option.StartsWith("kind", StringComparison.Ordinal) &&
                option.Substring(4).TrimStart().StartsWith("=", StringComparison.Ordinal))
            {
                if (kind is not null)
                    throw new FormatException("Option 'kind' is listed more than once.");

                string name = option.Substring(option.IndexOf('=') + 1).Trim();
                if (name.Length == 0)
                    throw new FormatException("Option 'kind' needs a name, as in 'kind=torque'.");

                if (!IsIdentifier(name))
                    throw new FormatException($"Kind name '{name}' must be an identifier.");

                kind = name;
                continue;
            }

            throw new FormatException($"Unknown option '{option}'. Use 'kind=<name>' or 'affine'.");
        }
    }

    private static UnitConversionDefinition ParseConversionLine(string line)
    {
        string[] parts = line.Split('|');
        if (parts.Length != 6 || parts[0].Trim() != "convert")
            throw new FormatException("Expected 'convert | quantity id | unit name | storage type | scale | offset'.");

        string quantityId = parts[1].Trim();
        string unitName = parts[2].Trim();
        string storageType = parts[3].Trim();
        if (!IsIdentifier(quantityId) || !IsIdentifier(unitName) || storageType.Length == 0)
            throw new FormatException("Conversion quantity IDs and unit names must be identifiers.");

        if (!StorageTypes.IsFloatingPoint(storageType))
            throw new FormatException(
                $"Conversion '{unitName}' needs a float, double, or decimal storage type, not '{storageType}'.");

        if (!double.TryParse(
                parts[4].Trim(),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out double scale) ||
            scale == 0d ||
            double.IsNaN(scale) ||
            double.IsInfinity(scale))
            throw new FormatException("Conversion scale must be a finite, nonzero number.");

        if (!double.TryParse(
                parts[5].Trim(),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out double offset) ||
            double.IsNaN(offset) ||
            double.IsInfinity(offset))
            throw new FormatException("Conversion offset must be a finite number.");

        if (!StorageTypes.Fits(scale, storageType, out bool isZero))
            throw new FormatException($"Conversion scale is outside the range of '{storageType}'.");

        if (isZero)
            throw new FormatException($"Conversion scale rounds to zero in '{storageType}'.");

        if (!StorageTypes.Fits(offset, storageType, out _))
            throw new FormatException($"Conversion offset is outside the range of '{storageType}'.");

        return new UnitConversionDefinition(quantityId, unitName, storageType, scale, offset);
    }

    /// <summary>
    ///     Returns <see langword="true" /> when <paramref name="alias" /> cannot be a type name.
    /// </summary>
    /// <remarks>
    ///     Reserved keywords cannot name a type. The contextual names below are legal identifiers, but an alias
    ///     with that name would change what the same word means elsewhere: <c>var x = 1;</c> would declare a
    ///     <c>float</c>-typed local.
    /// </remarks>
    private static bool IsReservedAliasName(string alias)
    {
        return SyntaxFacts.GetKeywordKind(alias) != SyntaxKind.None ||
               alias is "var" or "dynamic" or "nint" or "nuint" or "_";
    }

    private static bool IsConversionLine(string line)
    {
        int separator = line.IndexOf('|');
        string first = separator < 0 ? line : line.Substring(0, separator);
        return first.Trim() == "convert";
    }

    internal static bool IsIdentifier(string value)
    {
        if (value.Length == 0 || !(char.IsLetter(value[0]) || value[0] == '_'))
            return false;

        return value.Skip(1).All(character => char.IsLetterOrDigit(character) || character == '_');
    }
}

/// <summary>
///     Where a catalog line came from, so a late error can point at it.
/// </summary>
internal sealed class LineSource
{
    internal LineSource(string path, SourceText text, int lineIndex)
    {
        Path = path;
        Text = text;
        LineIndex = lineIndex;
    }

    internal string Path { get; }
    internal SourceText Text { get; }
    internal int LineIndex { get; }
}

/// <summary>
///     A quantity line that passed the per-line checks. A derived line holds an expression until the parser has read the
///     whole catalog.
/// </summary>
internal sealed class PendingDefinition
{
    internal PendingDefinition(
        string id, string alias, string storageType, DimensionVector? dimensions,
        DimensionExpression? expression, string? kind, bool isAffine)
    {
        Id = id;
        Alias = alias;
        StorageType = storageType;
        Dimensions = dimensions;
        Expression = expression;
        Kind = kind;
        IsAffine = isAffine;
    }

    internal string Id { get; }
    internal string Alias { get; }
    internal string StorageType { get; }

    /// <summary>
    ///     The dimension of a line that uses <c>name=exponent</c> pairs, or <see langword="null" /> for a derived line.
    /// </summary>
    internal DimensionVector? Dimensions { get; }

    /// <summary>
    ///     The parsed expression of a derived line, or <see langword="null" /> for a pair line.
    /// </summary>
    internal DimensionExpression? Expression { get; }

    internal string? Kind { get; }
    internal bool IsAffine { get; }
    internal LineSource? Source { get; set; }
}

/// <summary>
///     The outcome of resolving one line: a dimension, or a message and the IDs of the cycle that caused it.
/// </summary>
internal sealed class Resolution
{
    internal Resolution(DimensionVector? dimensions, string? message, IReadOnlyCollection<string>? cycleMembers)
    {
        Dimensions = dimensions;
        Message = message;
        CycleMembers = cycleMembers;
    }

    internal DimensionVector? Dimensions { get; }
    internal string? Message { get; }
    internal IReadOnlyCollection<string>? CycleMembers { get; }
}

/// <summary>
///     Signals that a derived line cannot resolve. <see cref="CycleMembers" /> is set when the cause is a cycle.
/// </summary>
internal sealed class ResolveException : Exception
{
    internal ResolveException(string message, IReadOnlyCollection<string>? cycleMembers) : base(message)
    {
        CycleMembers = cycleMembers;
    }

    internal IReadOnlyCollection<string>? CycleMembers { get; }
}

internal enum ExpressionOperator
{
    One,
    Reference,
    Multiply,
    Divide,
    Power
}

/// <summary>
///     A node of a dimension expression such as <c>force / area</c>.
/// </summary>
internal sealed class DimensionExpression
{
    internal DimensionExpression(
        ExpressionOperator op, string? id = null, DimensionExpression? left = null,
        DimensionExpression? right = null, int exponent = 0)
    {
        Operator = op;
        Id = id;
        Left = left;
        Right = right;
        Exponent = exponent;
    }

    internal ExpressionOperator Operator { get; }

    /// <summary>
    ///     The referenced quantity ID of a <see cref="ExpressionOperator.Reference" /> node.
    /// </summary>
    internal string? Id { get; }

    internal DimensionExpression? Left { get; }
    internal DimensionExpression? Right { get; }

    /// <summary>
    ///     The exponent of a <see cref="ExpressionOperator.Power" /> node.
    /// </summary>
    internal int Exponent { get; }
}

/// <summary>
///     Parses <c>term (('*' | '/') term)*</c>, where a term is an ID, <c>1</c>, or a parenthesized expression, with an
///     optional <c>^</c> and a signed integer.
/// </summary>
/// <remarks>
///     Operators are left-associative, so <c>a / b * c</c> is <c>(a / b) * c</c>. The power binds tighter than
///     <c>*</c> and <c>/</c>.
/// </remarks>
internal sealed class DimensionExpressionParser
{
    private readonly string _text;
    private int _position;

    private DimensionExpressionParser(string text)
    {
        _text = text;
    }

    /// <exception cref="FormatException">The text is not a valid expression.</exception>
    internal static DimensionExpression Parse(string text)
    {
        var parser = new DimensionExpressionParser(text);
        var expression = parser.ParseExpression();
        parser.SkipWhitespace();
        if (parser._position < text.Length)
            throw parser.Error($"unexpected '{text[parser._position]}'");

        return expression;
    }

    private FormatException Error(string detail)
    {
        return new FormatException($"Invalid dimension expression '{_text}': {detail}.");
    }

    private void SkipWhitespace()
    {
        while (_position < _text.Length && char.IsWhiteSpace(_text[_position]))
            _position++;
    }

    private DimensionExpression ParseExpression()
    {
        var left = ParseTerm();
        while (true)
        {
            SkipWhitespace();
            if (_position >= _text.Length || _text[_position] is not ('*' or '/'))
                return left;

            var op = _text[_position] == '*' ? ExpressionOperator.Multiply : ExpressionOperator.Divide;
            _position++;
            left = new DimensionExpression(op, left: left, right: ParseTerm());
        }
    }

    private DimensionExpression ParseTerm()
    {
        SkipWhitespace();
        if (_position >= _text.Length)
            throw Error("expected a quantity ID, '1', or '('");

        DimensionExpression term;
        char current = _text[_position];
        if (current == '(')
        {
            _position++;
            term = ParseExpression();
            SkipWhitespace();
            if (_position >= _text.Length || _text[_position] != ')')
                throw Error("expected ')'");

            _position++;
        }
        else if (char.IsLetter(current) || current == '_')
        {
            int start = _position;
            while (_position < _text.Length && (char.IsLetterOrDigit(_text[_position]) || _text[_position] == '_'))
                _position++;

            term = new DimensionExpression(ExpressionOperator.Reference, _text.Substring(start, _position - start));
        }
        else if (current == '1' && !(_position + 1 < _text.Length && char.IsLetterOrDigit(_text[_position + 1])))
        {
            _position++;
            term = new DimensionExpression(ExpressionOperator.One);
        }
        else
        {
            // Show the whole token, so `10` reads as '10' and not as the '1' that the parser stopped after.
            int end = _position + 1;
            if (char.IsLetterOrDigit(current))
            {
                while (end < _text.Length && (char.IsLetterOrDigit(_text[end]) || _text[end] == '_'))
                    end++;
            }

            throw Error($"expected a quantity ID, '1', or '(' but found '{_text.Substring(_position, end - _position)}'");
        }

        SkipWhitespace();
        if (_position >= _text.Length || _text[_position] != '^')
            return term;

        _position++;
        SkipWhitespace();
        int numberStart = _position;
        if (_position < _text.Length && _text[_position] is '+' or '-')
            _position++;

        int digitsStart = _position;
        while (_position < _text.Length && _text[_position] is >= '0' and <= '9')
            _position++;

        if (digitsStart == _position)
            throw Error("expected an integer after '^'");

        if (!int.TryParse(
                _text.Substring(numberStart, _position - numberStart),
                NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture,
                out int exponent))
            throw Error("a dimension exponent is outside the range of an integer");

        return new DimensionExpression(ExpressionOperator.Power, left: term, exponent: exponent);
    }
}

/// <summary>
///     One <c>convert</c> line: a unit of a quantity, defined as <c>value * scale + offset</c> in the quantity's
///     canonical unit.
/// </summary>
internal sealed class UnitConversionDefinition
{
    internal UnitConversionDefinition(
        string quantityId, string unitName, string storageType,
        double scale, double offset)
    {
        QuantityId = quantityId;
        UnitName = unitName;
        StorageType = storageType;
        Scale = scale;
        Offset = offset;
    }

    internal string QuantityId { get; }
    internal string UnitName { get; }
    internal string StorageType { get; }
    internal double Scale { get; }
    internal double Offset { get; }

    /// <summary>
    ///     The catalog line of the conversion, so a late error can point at it.
    /// </summary>
    internal LineSource? Source { get; set; }
}

/// <summary>
///     One quantity line: a stable ID, the alias, the storage type behind the alias, the dimension, and the optional
///     kind and affine options.
/// </summary>
internal sealed class QuantityDefinition
{
    internal QuantityDefinition(
        string id, string alias, string storageType, DimensionVector dimensions,
        string? kind = null, bool isAffine = false)
    {
        Id = id;
        Alias = alias;
        StorageType = storageType;
        Dimensions = dimensions;
        Kind = kind;
        IsAffine = isAffine;
    }

    /// <summary>
    ///     The kind name from <c>kind=...</c>, or <see langword="null" />. Two quantities with the same dimension
    ///     and different kinds are incompatible.
    /// </summary>
    internal string? Kind { get; }

    /// <summary>
    ///     Whether the line has the <c>affine</c> option: the quantity is an absolute value, such as a temperature.
    /// </summary>
    internal bool IsAffine { get; }

    internal string Id { get; }
    internal string Alias { get; }
    internal string StorageType { get; }
    internal DimensionVector Dimensions { get; }
}

/// <summary>
///     A dimension as an exponent vector over named base dimensions.
/// </summary>
/// <remarks>
///     The vector never stores a zero exponent, so two vectors are equal when their nonzero exponents match.
///     Dimensionless is the empty vector. Equality ignores quantity names and IDs.
/// </remarks>
internal sealed class DimensionVector : IEquatable<DimensionVector>
{
    private readonly ImmutableSortedDictionary<string, int> _exponents;

    /// <summary>
    ///     The dimension with no exponents.
    /// </summary>
    internal static DimensionVector Dimensionless { get; } =
        new(ImmutableSortedDictionary.Create<string, int>(StringComparer.Ordinal));

    internal DimensionVector(ImmutableSortedDictionary<string, int> exponents)
    {
        _exponents = exponents;
    }

    public bool Equals(DimensionVector? other)
    {
        return other is not null && _exponents.SequenceEqual(other._exponents);
    }

    /// <summary>
    ///     Returns <see langword="true" /> when the dimension is dimensionless.
    /// </summary>
    public bool IsScalar()
    {
        return _exponents.All(e => e.Value == 0);
    }

    /// <summary>
    ///     Returns <see langword="true" /> when both dimensions have a nonzero exponent for at least one base
    ///     dimension.
    /// </summary>
    /// <param name="other">The dimension to compare with.</param>
    internal bool SharesBaseDimension(DimensionVector other)
    {
        return _exponents.Any(pair => pair.Value != 0 && other._exponents.TryGetValue(pair.Key, out int value) && value != 0);
    }

    /// <summary>
    ///     Copies the nonzero exponents into a mutable dictionary.
    /// </summary>
    internal Dictionary<string, int> ToExponentDictionary()
    {
        return _exponents.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
    }

    internal DimensionVector Multiply(DimensionVector other)
    {
        return Combine(other, 1);
    }

    internal DimensionVector Divide(DimensionVector other)
    {
        return Combine(other, -1);
    }

    internal DimensionVector Invert()
    {
        return new DimensionVector(
            _exponents.ToImmutableSortedDictionary(pair => pair.Key, pair => -pair.Value, StringComparer.Ordinal));
    }

    /// <summary>
    ///     Multiplies every exponent by <paramref name="power" />, which is the dimension of an integer power.
    /// </summary>
    /// <param name="power">The exponent of the power. Zero gives <see cref="Dimensionless" />.</param>
    internal DimensionVector Power(int power)
    {
        if (power == 0)
            return Dimensionless;

        return new DimensionVector(
            _exponents.ToImmutableSortedDictionary(
                pair => pair.Key, pair => pair.Value * power, StringComparer.Ordinal));
    }

    /// <summary>
    ///     Divides every exponent by <paramref name="n" />, which is the dimension of an n-th root.
    /// </summary>
    /// <param name="n">The degree of the root. It must not be zero. A negative degree inverts the result.</param>
    /// <param name="root">The root dimension, or <see langword="null" /> when the method returns false.</param>
    /// <returns>
    ///     <see langword="false" /> when an exponent is not divisible by <paramref name="n" />. Exponents are
    ///     integers, so <c>length^1</c> has no square root in the model.
    /// </returns>
    internal bool TryRoot(int n, out DimensionVector? root)
    {
        if (n == 0 || _exponents.Any(pair => pair.Value % n != 0))
        {
            root = null;
            return false;
        }

        root = new DimensionVector(
            _exponents.ToImmutableSortedDictionary(pair => pair.Key, pair => pair.Value / n, StringComparer.Ordinal));
        return true;
    }

    private DimensionVector Combine(DimensionVector other, int sign)
    {
        var result = _exponents.ToBuilder();
        foreach (KeyValuePair<string, int> pair in other._exponents)
        {
            result.TryGetValue(pair.Key, out int current);
            int exponent = current + sign * pair.Value;
            if (exponent == 0)
                result.Remove(pair.Key);
            else
                result[pair.Key] = exponent;
        }

        return new DimensionVector(result.ToImmutable());
    }

    public override bool Equals(object? obj)
    {
        return Equals(obj as DimensionVector);
    }

    public override int GetHashCode()
    {
        int hash = 17;
        foreach (KeyValuePair<string, int> pair in _exponents)
            hash = unchecked(hash * 31 + pair.Key.GetHashCode() * 397 ^ pair.Value);

        return hash;
    }

    public override string ToString()
    {
        return _exponents.Count == 0
            ? "dimensionless"
            : string.Join(
                " ",
                _exponents.Select(pair => _exponents.Count == 1 && pair.Value == 1
                    ? pair.Key
                    : pair.Key + "^" + pair.Value.ToString(CultureInfo.InvariantCulture)));
    }
}

/// <summary>
///     Recognizes the storage type names that the generator maps, in keyword and <c>System</c> forms.
/// </summary>
internal static class StorageTypes
{
    /// <summary>
    ///     Returns the C# keyword for a primitive type written as a keyword, <c>System.X</c>, or
    ///     <c>global::System.X</c>. Returns <see langword="null" /> for any other name.
    /// </summary>
    internal static string? GetKeyword(string type)
    {
        type = type.Trim();
        if (type.StartsWith("global::", StringComparison.Ordinal))
            type = type.Substring("global::".Length);

        if (type.StartsWith("System.", StringComparison.Ordinal))
        {
            return type.Substring("System.".Length) switch
            {
                "Boolean" => "bool",
                "Byte" => "byte",
                "SByte" => "sbyte",
                "Int16" => "short",
                "UInt16" => "ushort",
                "Int32" => "int",
                "UInt32" => "uint",
                "Int64" => "long",
                "UInt64" => "ulong",
                "Single" => "float",
                "Double" => "double",
                "Decimal" => "decimal",
                "Char" => "char",
                "String" => "string",
                "Object" => "object",
                "IntPtr" => "nint",
                "UIntPtr" => "nuint",
                _ => null
            };
        }

        return type switch
        {
            "bool" or "byte" or "sbyte" or "short" or "ushort" or "int" or "uint" or "long" or "ulong"
                or "float" or "double" or "decimal" or "char" or "string" or "object" or "nint" or "nuint" => type,
            _ => null
        };
    }

    /// <summary>
    ///     Returns <see langword="true" /> for <c>float</c>, <c>double</c>, <c>decimal</c>, and their <c>System</c>
    ///     forms. A nullable type is not floating-point storage for a conversion.
    /// </summary>
    internal static bool IsFloatingPoint(string type)
    {
        return GetKeyword(type) is "float" or "double" or "decimal";
    }

    /// <summary>
    ///     Returns <see langword="true" /> for <c>nint</c>, <c>nuint</c>, <c>IntPtr</c>, <c>UIntPtr</c>, and their
    ///     nullable forms.
    /// </summary>
    internal static bool IsNativeInteger(string type)
    {
        type = type.Trim();
        if (type.EndsWith("?", StringComparison.Ordinal))
            type = type.Substring(0, type.Length - 1);

        return GetKeyword(type) is "nint" or "nuint";
    }

    /// <summary>
    ///     Formats <paramref name="value" /> with the invariant culture so that it reads as a floating-point literal.
    /// </summary>
    internal static string FormatNumber(double value)
    {
        string text = value.ToString("R", CultureInfo.InvariantCulture);
        if (!text.Contains('.') && !text.Contains('E') && !text.Contains('e'))
            text += ".0";

        return text;
    }

    /// <summary>
    ///     Checks that the generated literal for <paramref name="value" /> compiles in <paramref name="type" />.
    /// </summary>
    /// <param name="value">A finite number.</param>
    /// <param name="type">A floating-point storage type.</param>
    /// <param name="isZero">
    ///     Set when a nonzero <paramref name="value" /> becomes zero in <paramref name="type" />. Dividing by such
    ///     a scale fails at run time.
    /// </param>
    /// <returns><see langword="false" /> when the literal is outside the range of the type.</returns>
    internal static bool Fits(double value, string type, out bool isZero)
    {
        isZero = false;
        switch (GetKeyword(type))
        {
            case "float":
                float single = (float)value;
                isZero = value != 0d && single == 0f;
                return !float.IsInfinity(single);
            case "decimal":
                // The compiler parses the literal text as a decimal, so the check does the same.
                if (!decimal.TryParse(
                        FormatNumber(value),
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out decimal number))
                    return false;

                isZero = value != 0d && number == 0m;
                return true;
            default:
                return true;
        }
    }
}
