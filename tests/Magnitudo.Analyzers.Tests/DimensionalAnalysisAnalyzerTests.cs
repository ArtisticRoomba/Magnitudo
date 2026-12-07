using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Magnitudo.Analyzers.Tests;

[TestFixture]
public sealed class DimensionalAnalysisAnalyzerTests
{
    private const string Catalog = """
                                   amount | Mole | global::System.Single | amount=1
                                   length | Metre | global::System.Single | length=1
                                   time | Second | global::System.Single | time=1
                                   ratio | Ratio | global::System.Single | 1
                                   temperature | Kelvin | global::System.Single | temperature=1
                                   pressure | Pascal | global::System.Single | mass=1,length=-1,time=-2
                                   pressurePerMoleKelvin | PascalPerMoleKelvin | global::System.Single | mass=1,length=-1,time=-2,temperature=-1,amount=-1
                                   """;

    [Test]
    public async Task CompatibleDerivedExpressionHasNoDiagnostics()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static Pascal Pressure(Mole moles, Kelvin temperature,
                                      PascalPerMoleKelvin factor)
                                  {
                                      Pascal result = moles * temperature * factor;
                                      return result;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task IncompatibleAssignmentIsAnError()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Invalid(Pascal pressure)
                                  {
                                      Kelvin temperature = pressure;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single(item => item.Id == "QNT002");
        Assert.That(
            diagnostic.GetMessage(),
            Is.EqualTo("Cannot assign 'length^-1 mass^1 time^-2' (Pascal) to 'temperature' (Kelvin)"));
    }

    [Test]
    public async Task IncompatibleArgumentAndAdditionAreErrors()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void AcceptTemperature(Kelvin value) { }

                                  internal static void Invalid(Pascal pressure, Kelvin temperature)
                                  {
                                      AcceptTemperature(pressure);
                                      _ = pressure + temperature;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.Multiple(() =>
        {
            Assert.That(
                diagnostics.Select(diagnostic => diagnostic.Id),
                Does.Contain("QNT001"));

            Assert.That(
                diagnostics.Select(diagnostic => diagnostic.Id),
                Does.Contain("QNT003"));
        });
    }

    [Test]
    public async Task CatalogCanAddAnIndependentBaseDimension()
    {
        const string source = """
                              internal static class Simulation
                              {
                                  internal static PerTick Scale(PerTick value, float ratio) => value * ratio;
                              }
                              """;

        const string catalog = "perTick | PerTick | global::System.Single | tick=-1";

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task GeneratedConversionCarriesItsCanonicalQuantity()
    {
        const string source = """
                              using Magnitudo.Generated;

                              internal static class Inputs
                              {
                                  internal static Kelvin Valid() => UnitConversions.FromCelsius(20f);
                                  internal static Pascal Invalid() => UnitConversions.FromCelsius(20f);
                              }
                              """;

        string catalog = Catalog +
                         Environment.NewLine +
                         "convert | temperature | Celsius | global::System.Single | 1 | 273.15";

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.Id),
            Is.EquivalentTo(new[] { "QNT004" }));
    }

    [Test]
    public void GeneratedAliasRetainsPrimitiveClrType()
    {
        const string source = """
                              internal static class Storage
                              {
                                  internal static Kelvin Value;
                                  internal static Mole[] Values = new Mole[4];
                              }
                              """;

        var compilation = GenerateAliases(CreateCompilation(source), Catalog, out _);
        var storage = compilation.GetTypeByMetadataName("Storage")!;

        Assert.Multiple(() =>
        {
            Assert.That(
                ((IFieldSymbol)storage.GetMembers("Value").Single()).Type.SpecialType,
                Is.EqualTo(SpecialType.System_Single));

            var array = (IArrayTypeSymbol)((IFieldSymbol)storage.GetMembers("Values").Single()).Type;
            Assert.That(array.ElementType.SpecialType, Is.EqualTo(SpecialType.System_Single));
        });
    }

    [Test]
    public async Task LambdaReturnIsNotCheckedAgainstEnclosingMethod()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(Pascal pressure)
                                  {
                                      Func<Pascal> read = () => pressure;
                                  }

                                  internal static Pascal Pick(Pascal pressure, Kelvin temperature)
                                  {
                                      Func<Kelvin> read = () => temperature;
                                      return pressure;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task LambdaWithDeclaredReturnTypeIsChecked()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(Pascal pressure)
                                  {
                                      Func<Kelvin> read = Kelvin () => pressure;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Single().GetMessage(),
            Is.EqualTo(
                "Returned expression has quantity 'length^-1 mass^1 time^-2' (Pascal), but the method returns 'temperature' (Kelvin)"));
    }

    [Test]
    public async Task LocalFunctionReturnIsCheckedAgainstLocalFunction()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static Pascal Run(Pascal pressure)
                                  {
                                      Kelvin Read() => pressure;
                                      Pascal Echo() => pressure;
                                      return pressure;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Single().GetMessage(),
            Is.EqualTo(
                "Returned expression has quantity 'length^-1 mass^1 time^-2' (Pascal), but the method returns 'temperature' (Kelvin)"));
    }

    [Test]
    public async Task AsyncMethodReturnsTaskResultQuantity()
    {
        const string source = """
                              using System.Threading.Tasks;

                              internal static class Physics
                              {
                                  private static void Accept(Metre value) { }

                                  internal static async Task<Metre> Valid(Metre distance)
                                  {
                                      await Task.Yield();
                                      return distance;
                                  }

                                  internal static async Task<Metre> Invalid(Second time)
                                  {
                                      await Task.Yield();
                                      return time;
                                  }

                                  internal static async Task Caller() => Accept(await Valid(1f));
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Single().GetMessage(),
            Is.EqualTo("Returned expression has quantity 'time' (Second), but the method returns 'length' (Metre)"));
    }

    [Test]
    public async Task DimensionlessValueIsNotTreatedAsLiteral()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void AcceptTemperature(Kelvin value) { }

                                  internal static void Invalid(Ratio ratio, Metre distance)
                                  {
                                      AcceptTemperature(ratio);
                                      AcceptTemperature(distance / distance);
                                  }

                                  internal static void Valid(Ratio ratio, Metre width, Metre height)
                                  {
                                      float raw = ratio;
                                      float aspect = width / height;
                                      AcceptTemperature(0f);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.GetMessage()),
            Is.EqualTo(
                Enumerable.Repeat(
                    "Argument has quantity 'dimensionless' (Ratio), but parameter 'value' requires 'temperature' (Kelvin)",
                    2)));
    }

    [Test]
    public async Task StringConcatenationIsNotChecked()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static string Describe(Pascal pressure, Kelvin temperature) =>
                                      "p=" + pressure + " T=" + temperature;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task OutArgumentMessageNamesArgumentThenParameter()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void Read(out Kelvin value) => value = 0f;

                                  internal static void Run()
                                  {
                                      Pascal pressure;
                                      Read(out pressure);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Single().GetMessage(),
            Is.EqualTo(
                "Argument has quantity 'length^-1 mass^1 time^-2' (Pascal), but parameter 'value' requires 'temperature' (Kelvin)"));
    }

    [Test]
    public async Task RefArgumentToUnannotatedParameterIsAccepted()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void Swap<T>(ref T a, ref T b) => (a, b) = (b, a);
                                  private static void Scale(ref Metre value) => value *= 2f;

                                  internal static void Run(Metre first, Metre second, Second time, float raw)
                                  {
                                      Swap(ref first, ref second);
                                      Scale(ref first);
                                      Scale(ref time);
                                      Scale(ref raw);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.GetMessage()),
            Is.EqualTo(new[]
            {
                "Argument has quantity 'time' (Second), but parameter 'value' requires 'length' (Metre)",
                "Argument has quantity 'unannotated scalar', but parameter 'value' requires 'length' (Metre)"
            }));
    }

    [Test]
    public async Task DiscardAcceptsAnyQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static Pascal Read() => 0f;

                                  internal static void Run(Kelvin temperature)
                                  {
                                      _ = Read();
                                      _ = temperature;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task ElementQuantityComesFromIndexersAndMethodReturns()
    {
        const string source = """
                              using System.Collections.Generic;
                              using Magnitudo;

                              internal sealed class Path
                              {
                                  public Metre this[int index] => 0f;
                              }

                              internal static class Physics
                              {
                                  [return: ElementQuantity("length")]
                                  private static float[] Heights() => new float[1];

                                  private static List<Metre> Points() => new();

                                  internal static void Run(Path path, Second time)
                                  {
                                      Second a = path[0] + time;
                                      Second b = Heights()[0] + time;
                                      Second c = Points()[0] + time;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.GetMessage()),
            Is.EqualTo(Enumerable.Repeat("Operator '+' cannot combine 'length' (Metre) and 'time' (Second)", 3)));
    }

    [Test]
    public async Task NullableCollectionKeepsItsElementQuantity()
    {
        const string source = """
                              #nullable enable
                              using System.Collections.Generic;

                              internal static class Physics
                              {
                                  private static Mole[]? Moles;

                                  internal static void Run(Mole[]? values, List<Metre>? points, ref Mole[] moles)
                                  {
                                      Mole ok = values![0];
                                      Metre okMetre = points![0];
                                      Second a = values![0];
                                      Second b = Moles![0];
                                      Second c = points![0];
                                      Second d = moles[0];
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.Id),
            Is.EqualTo(Enumerable.Repeat("QNT002", 4)));
    }

    [Test]
    public async Task NullConditionalElementAccessKeepsItsElementQuantity()
    {
        const string source = """
                              #nullable enable
                              internal static class Physics
                              {
                                  internal static void Run(Mole[]? values)
                                  {
                                      Mole ok = values?[0] ?? 0;
                                      Mole? okNullable = values?[0];
                                      Second a = values?[0] ?? 0;
                                      Second? b = values?[0];
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.Id),
            Is.EqualTo(Enumerable.Repeat("QNT002", 2)));
    }

    [Test]
    public async Task NullableAliasKeepsItsQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static Second? Invalid(Metre? distance, Second time) => distance + time;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Single().GetMessage(),
            Is.EqualTo("Operator '+' cannot combine 'length' (Metre) and 'time' (Second)"));
    }

    [Test]
    public async Task CopySignTakesQuantityOfFirstArgument()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static Metre Valid(Metre distance, Second time) =>
                                      MathF.CopySign(distance, time);

                                  internal static Second Invalid(Metre distance, Second time) =>
                                      MathF.CopySign(distance, time);
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Single().GetMessage(),
            Is.EqualTo("Returned expression has quantity 'length' (Metre), but the method returns 'time' (Second)"));
    }

    [Test]
    public async Task ConversionWithKeywordStorageTypeCompiles()
    {
        const string source = """
                              using Magnitudo.Generated;

                              internal static class Inputs
                              {
                                  internal static Kelvin Read() => UnitConversions.FromCelsius(20f);
                              }
                              """;

        const string catalog = """
                               temperature | Kelvin | float | temperature=1
                               convert | temperature | Celsius | float | 1 | 273.15
                               """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public void GeneratedAliasesCompileWithCSharp10()
    {
        const string source = """
                              using Magnitudo.Generated;

                              internal static class Inputs
                              {
                                  internal static Kelvin Read(Metre length) => UnitConversions.FromCelsius(20f);
                                  internal static MaybeMetre Maybe = null;
                                  internal static MaybeCount Count = null;
                                  internal static Label Name = "";
                                  internal static Thing Anything = new object();
                                  internal static MaybeLabel Optional = null;
                              }
                              """;

        const string catalog = """
                               length | Metre | global::System.Single | length=1
                               temperature | Kelvin | float | temperature=1
                               maybeLength | MaybeMetre | float? | length=1
                               maybeCount | MaybeCount | System.Int32? | count=1
                               label | Label | string | label=1
                               optionalLabel | MaybeLabel | string? | label=1
                               thing | Thing | object | thing=1
                               convert | temperature | Celsius | float | 1 | 273.15
                               """;

        var compilation = GenerateAliases(
            CreateCompilation(source, languageVersion: LanguageVersion.CSharp10),
            catalog,
            out ImmutableArray<Diagnostic> generatorDiagnostics);

        Assert.That(generatorDiagnostics, Is.Empty);
        Assert.That(
            compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity != DiagnosticSeverity.Hidden),
            Is.Empty);

        string generated = GeneratedSource(compilation);
        Assert.Multiple(() =>
        {
            Assert.That(generated, Does.Contain("global using MaybeMetre = global::System.Nullable<global::System.Single>;"));
            Assert.That(generated, Does.Contain("global using MaybeCount = global::System.Nullable<global::System.Int32>;"));
            Assert.That(generated, Does.Contain("global using Label = global::System.String;"));
            Assert.That(generated, Does.Contain("global using MaybeLabel = global::System.String;"));
            Assert.That(generated, Does.Contain("global using Thing = global::System.Object;"));
        });
    }

    [TestCase("handle | Handle | nint | length=1", "nint")]
    [TestCase("handle | Handle | nuint | length=1", "nuint")]
    [TestCase("handle | Handle | nint? | length=1", "nint?")]
    [TestCase("handle | Handle | System.IntPtr | length=1", "System.IntPtr")]
    [TestCase("handle | Handle | global::System.UIntPtr | length=1", "global::System.UIntPtr")]
    public void NativeIntegerStorageIsRejected(string line, string storage)
    {
        var compilation = GenerateAliases(
            CreateCompilation("internal static class C { }"),
            line,
            out ImmutableArray<Diagnostic> diagnostics);

        Assert.Multiple(() =>
        {
            Assert.That(
                diagnostics.Select(diagnostic => diagnostic.GetMessage()),
                Is.EqualTo(new[]
                {
                    $"Invalid units catalog: Storage type '{storage}' is not supported. Use 'int' or 'long'."
                }));
            Assert.That(GeneratedSource(compilation), Is.Empty);
        });
    }

    [Test]
    public void QuantityIdMayStartWithConvert()
    {
        GenerateAliases(
            CreateCompilation("internal static class C { internal static Converter Value; }"),
            "converter | Converter | global::System.Single | length=1",
            out ImmutableArray<Diagnostic> diagnostics);

        Assert.That(diagnostics, Is.Empty);
    }

    [TestCase(
        "length | Metre | global::System.Single | length=1\nlength | Metre64 | global::System.Double | length=1",
        "Invalid units catalog: Quantity ID 'length' is declared more than once.")]
    [TestCase(
        "length | Metre | global::System.Single | length=1,length=2",
        "Invalid units catalog: Dimension 'length' is listed more than once.")]
    public void CatalogRejectsDuplicates(string catalog, string message)
    {
        GenerateAliases(
            CreateCompilation("internal static class C { }"),
            catalog,
            out ImmutableArray<Diagnostic> diagnostics);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.GetMessage()), Is.EqualTo(new[] { message }));
    }

    private const string MechanicsCatalog = """
                                            mass | Kilogram | global::System.Single | mass=1
                                            length | Metre | global::System.Single | length=1
                                            time | Second | global::System.Single | time=1
                                            velocity | MetrePerSecond | global::System.Single | length=1,time=-1
                                            frequency | Hertz | global::System.Single | time=-1
                                            force | Newton | global::System.Single | mass=1,length=1,time=-2
                                            energy | Joule | global::System.Single | mass=1,length=2,time=-2
                                            torque | NewtonMetre | global::System.Single | mass=1,length=2,time=-2
                                            """;

    private const string IntegerCatalog = """
                                          count | Count | global::System.Int32 | count=1
                                          bytes | Bytes | global::System.Int32 | bytes=1
                                          """;

    [Test]
    public async Task PlainFloatMethodResultHasNoQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static float Raw() => 1f;
                                  private static float Scale(float value) => value * 2f;

                                  internal static void Run(Metre distance)
                                  {
                                      Second a = Raw();
                                      Second b = Scale(distance);
                                      Second c = distance + Raw();
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [TestCase("MathF.Sqrt(distance)")]
    [TestCase("MathF.Floor(distance)")]
    [TestCase("(float)Math.Sqrt(distance)")]
    [TestCase("(float)Math.Cbrt(distance)")]
    public async Task MathMethodsOutsideTheQuantityPreservingListHaveNoQuantity(string expression)
    {
        string source = $$"""
                          using System;

                          internal static class Physics
                          {
                              internal static void Run(Metre distance)
                              {
                                  Second result = {{expression}};
                              }
                          }
                          """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task MismatchedConditionalAssignedToTypedLocalIsReportedOncePerExpression()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(bool flag, Metre length, Second time)
                                  {
                                      Metre m = flag ? length : time;
                                      Kelvin k = flag ? length : time;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.Id),
            Is.EqualTo(new[] { "QNT001", "QNT001" }));
    }

    [Test]
    public async Task MismatchedConditionalPassedToTypedParameterIsReportedAndUnannotated()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void Accept(Metre value) { }

                                  internal static void Run(bool flag, Metre length, Second time)
                                  {
                                      Accept(flag ? length : time);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.Id),
            Is.EquivalentTo(new[] { "QNT001", "QNT003" }));
    }

    [Test]
    public async Task ConditionalWithMatchingBranchesKeepsItsQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(bool flag, Metre a, Metre b)
                                  {
                                      Metre valid = flag ? a : b;
                                      Metre literal = flag ? a : 0f;
                                      Second invalid = flag ? a : b;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Single().GetMessage(),
            Is.EqualTo("Cannot assign 'length' (Metre) to 'time' (Second)"));
    }

    [TestCase("count & bytes")]
    [TestCase("count | bytes")]
    [TestCase("count ^ bytes")]
    [TestCase("count << bytes")]
    [TestCase("count >> bytes")]
    public async Task BitwiseAndShiftOperatorsProduceUnknown(string expression)
    {
        string source = $$"""
                          internal static class Physics
                          {
                              private static void Accept(Count value) { }

                              internal static void Run(Count count, Bytes bytes)
                              {
                                  Bytes result = {{expression}};
                              }
                          }
                          """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, IntegerCatalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task RemainderOfMismatchedQuantitiesIsReported()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre distance, Second time)
                                  {
                                      Kelvin result = distance % time;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT001 distance % time" }));
    }

    [Test]
    public async Task IncrementAndDecrementKeepTheQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Count count)
                                  {
                                      Bytes a = count++;
                                      Bytes b = --count;
                                      Count ok = count--;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, IntegerCatalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 count++", "QNT002 --count" }));
    }

    [Test]
    public async Task IncrementedValueHasNoFalseArgumentReport()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void TakeMetre(Metre value) { }

                                  private static void TakeSecond(Second value) { }

                                  internal static void Run(Metre length, Metre[] lengths)
                                  {
                                      TakeMetre(length++);
                                      TakeMetre(--length);
                                      TakeMetre(lengths[0]++);
                                      TakeSecond(length++);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT003 length++" }));
    }

    [Test]
    public async Task IncrementOfAnAbsoluteQuantityStaysAbsolute()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Kelvin t, Kelvin other)
                                  {
                                      var next = t++;
                                      var sum = next + other;
                                      var delta = next - other;
                                      KelvinDelta ok = delta;
                                      KelvinDelta bad = t++;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, TemperatureCatalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT001 next + other" }));
    }

    [Test]
    public async Task RemainderChecksTheOperandsLikeASum()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre length, Metre width, Second time)
                                  {
                                      Second a = length % width;
                                      Metre b = length % width;
                                      Metre c = length % time;
                                      Metre d = time % length;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 length % width", "QNT001 length % time", "QNT001 time % length" }));

        Assert.That(diagnostics[1].GetMessage(), Does.Contain("'%'"));
    }

    [Test]
    public async Task RemainderWithALiteralTakesTheOtherQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre length)
                                  {
                                      Metre a = length % 2f;
                                      Metre b = 10f % length;
                                      Second c = length % 2f;
                                      Second d = 10f % length;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 length % 2f", "QNT002 10f % length" }));
    }

    [Test]
    public async Task RemainderOfAnAbsoluteQuantityIsADifference()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Kelvin t, KelvinDelta period)
                                  {
                                      KelvinDelta a = t % period;
                                      KelvinDelta b = t % t;
                                      Kelvin c = t % period;
                                      var sum = (t % period) + t;
                                      var twice = (t % t) + (t % t);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, TemperatureCatalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task RemainderKeepsTheKindWhenBothSidesAgree()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(NewtonMetre torque, NewtonMetre other, Joule energy)
                                  {
                                      var kept = torque % other;
                                      Joule bad = kept;
                                      var mixed = torque % 2f;
                                      Joule alsoBad = mixed;
                                      var clash = torque % energy;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, KindCatalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 kept", "QNT002 mixed", "QNT001 torque % energy" }));
    }

    [Test]
    public async Task RemainderAssignmentChecksTheValueLikeSubtractionAssignment()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre length, Metre width, Second time)
                                  {
                                      length %= width;
                                      length %= time;
                                      length %= 2f;
                                      Second s = length %= width;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 length %= time", "QNT002 length %= width" }));
    }

    [TestCase("MathF.IEEERemainder(length, width)")]
    [TestCase("(float)Math.IEEERemainder(length, width)")]
    [TestCase("float.Ieee754Remainder(length, width)")]
    public async Task IeeeRemainderHasTheQuantityOfTheDividend(string expression)
    {
        string source = $$"""
                          using System;

                          internal static class Physics
                          {
                              internal static void Run(Metre length, Metre width, Second time)
                              {
                                  Metre ok = {{expression}};
                                  Second bad = {{expression}};
                                  Metre mismatch = MathF.IEEERemainder(length, time);
                              }
                          }
                          """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EquivalentTo(new[] { "QNT002 " + expression, "QNT003 time" }));
    }

    [Test]
    public async Task RemainderReportsAnUncheckedOperand()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre length, float raw)
                                  {
                                      Metre a = length % raw;
                                      Metre b = raw % length;
                                      Metre c = length % 2f;
                                      length %= raw;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeWithUnchecked(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EquivalentTo(new[] { "QNT007 raw", "QNT007 raw", "QNT007 raw" }));
    }

    [Test]
    public async Task UserDefinedIncrementResultsAndOperandsAreChecked()
    {
        const string source = """
                              internal readonly struct Vec<T>
                              {
                                  public static Vec<T> operator ++(Vec<T> a) => a;

                                  public static Vec<T> operator --(Vec<T> a) => a;
                              }

                              internal static class Physics
                              {
                                  private static void TakeMetres(Vec<Metre> value) { }

                                  internal static void Run(Vec<Metre> lengths, Vec<Second> times)
                                  {
                                      Vec<Second> bad = lengths++;
                                      Vec<Metre> ok = --lengths;
                                      TakeMetres(times++);
                                      TakeMetres(lengths++);
                                      var next = ++times;
                                      Vec<Metre> wrong = next;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EquivalentTo(
                new[] { "QNT002 lengths++", "QNT003 times++", "QNT002 next" }));
    }

    [Test]
    public async Task InstanceIncrementOperatorsKeepTheShadowOfTheOperand()
    {
        const string source = """
                              internal struct Acc<T>
                              {
                                  public void operator ++() { }

                                  public void operator --() { }
                              }

                              internal static class Physics
                              {
                                  private static void TakeMetres(Acc<Metre> value) { }

                                  internal static void Run(Acc<Metre> lengths)
                                  {
                                      Acc<Second> bad = ++lengths;
                                      Acc<Metre> ok = --lengths;
                                      TakeMetres(++lengths);
                                      Acc<Second> alsoBad = --lengths;
                                      lengths++;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 ++lengths", "QNT002 --lengths" }));
    }

    [Test]
    public async Task InterlockedIncrementAndDecrementKeepTheQuantityOfTheLocation()
    {
        const string source = """
                              using System.Threading;

                              internal static class Physics
                              {
                                  private static void TakeCount(Count value) { }

                                  internal static void Run(ref Count count, Count[] counts)
                                  {
                                      Count ok = Interlocked.Increment(ref count);
                                      Bytes bad = Interlocked.Decrement(ref count);
                                      TakeCount(Interlocked.Increment(ref counts[0]));
                                      Bytes alsoBad = Interlocked.Increment(ref counts[0]);
                                      Interlocked.Increment(ref count);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, IntegerCatalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT002 Interlocked.Decrement(ref count)", "QNT002 Interlocked.Increment(ref counts[0])"
                }));
    }

    [Test]
    public async Task InterlockedAndAndOrProduceUnknown()
    {
        const string source = """
                              using System.Threading;

                              internal static class Physics
                              {
                                  internal static void Run(ref Count count)
                                  {
                                      Bytes a = Interlocked.And(ref count, 3);
                                      Bytes b = Interlocked.Or(ref count, 3);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, IntegerCatalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task VarInitializedFromUnknownCarriesNoQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static float Raw() => 1f;

                                  internal static void Run(bool flag, Metre length, Second time)
                                  {
                                      var fromCall = Raw();
                                      var fromConditional = flag ? length : Raw();
                                      Metre a = fromCall;
                                      Second b = fromCall;
                                      Metre c = fromConditional;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task SwappedTuplesAndDeconstructionAreErrors()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre distance, Second time)
                                  {
                                      (Metre a, Second b) = (time, distance);
                                      (Metre, Second) pair = (time, distance);
                                      Metre x;
                                      Second y;
                                      (x, y) = (time, distance);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "QNT002", "QNT002", "QNT002", "QNT002", "QNT002", "QNT002" }));
    }

    [Test]
    public async Task ForeachVariableIsComparedWithTheElementType()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Second[] times)
                                  {
                                      foreach (Metre m in times) { }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Single().Id, Is.EqualTo("QNT002"));
    }

    [Test]
    public async Task YieldReturnIsCheckedAgainstTheIteratorElement()
    {
        const string source = """
                              using System.Collections.Generic;

                              internal static class Physics
                              {
                                  internal static IEnumerable<Metre> Generate(Second time)
                                  {
                                      yield return time;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Single().Id, Is.EqualTo("QNT004"));
    }

    [Test]
    public async Task LambdaReturnIsCheckedAgainstTheDelegateTypeArgument()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  private static void Use(Func<Kelvin> read) { }

                                  internal static void Run(Pascal pressure)
                                  {
                                      Func<Kelvin> read = () => pressure;
                                      Use(() => pressure);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT004 pressure", "QNT004 pressure" }));
    }

    [Test]
    public async Task GeneratedCodeIsSkipped()
    {
        const string body = """
                            internal static class Physics
                            {
                                private static void Accept(Kelvin value) { }

                                internal static Kelvin Run(Pascal pressure, Kelvin temperature)
                                {
                                    Accept(pressure);
                                    _ = pressure + temperature;
                                    Kelvin t = pressure;
                                    return pressure;
                                }
                            }
                            """;

        ImmutableArray<Diagnostic> generated = await Analyze("// <auto-generated/>\n" + body, Catalog);
        ImmutableArray<Diagnostic> handWritten = await Analyze(body, Catalog);

        Assert.Multiple(() =>
        {
            Assert.That(generated, Is.Empty);
            Assert.That(
                handWritten.Select(diagnostic => diagnostic.Id),
                Is.EquivalentTo(new[] { "QNT001", "QNT002", "QNT003", "QNT004" }));
        });
    }

    [TestCase("Math", "Abs(a)")]
    [TestCase("Math", "Min(a, b)")]
    [TestCase("Math", "Max(a, b)")]
    [TestCase("Math", "Clamp(a, b, b)")]
    [TestCase("MathF", "Abs(a)")]
    [TestCase("MathF", "Min(a, b)")]
    [TestCase("MathF", "Max(a, b)")]
    [TestCase("MathF", "MaxMagnitude(a, b)")]
    [TestCase("MathF", "MinMagnitude(a, b)")]
    public async Task QuantityPreservingMathAcceptsMatchingQuantities(string type, string call)
    {
        string source = $$"""
                          using System;

                          internal static class Physics
                          {
                              internal static Metre Run(Metre a, Metre b) => {{type}}.{{call}};
                          }
                          """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [TestCase("Math", "Abs(a)")]
    [TestCase("Math", "Min(a, b)")]
    [TestCase("Math", "Max(a, b)")]
    [TestCase("Math", "Clamp(a, b, b)")]
    [TestCase("MathF", "Abs(a)")]
    [TestCase("MathF", "Max(a, b)")]
    [TestCase("MathF", "MinMagnitude(a, b)")]
    public async Task QuantityPreservingMathResultIsCheckedAgainstTheTarget(string type, string call)
    {
        string source = $$"""
                          using System;

                          internal static class Physics
                          {
                              internal static void Run(Metre a, Metre b)
                              {
                                  Second result = {{type}}.{{call}};
                              }
                          }
                          """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Single().GetMessage(), Is.EqualTo("Cannot assign 'length' (Metre) to 'time' (Second)"));
    }

    [TestCase("Math", "Min")]
    [TestCase("Math", "Max")]
    [TestCase("Math", "MaxMagnitude")]
    [TestCase("Math", "MinMagnitude")]
    [TestCase("MathF", "Min")]
    [TestCase("MathF", "Max")]
    [TestCase("MathF", "MaxMagnitude")]
    [TestCase("MathF", "MinMagnitude")]
    public async Task QuantityPreservingMathReportsMismatchedArguments(string type, string method)
    {
        string source = $$"""
                          using System;

                          internal static class Physics
                          {
                              internal static void Run(Metre distance, Second time)
                              {
                                  _ = {{type}}.{{method}}(distance, time);
                              }
                          }
                          """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT003"));
            Assert.That(diagnostic.GetMessage(), Does.StartWith("Argument has quantity 'time' (Second), but parameter '"));
            Assert.That(diagnostic.GetMessage(), Does.EndWith("' requires 'length' (Metre)"));
            Assert.That(SpanText(diagnostic), Is.EqualTo("time"));
        });
    }

    [Test]
    public async Task ClampReportsTheArgumentThatDiffersFromTheFirstKnownOne()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(Metre value, Metre low, Second high)
                                  {
                                      _ = Math.Clamp(value, low, high);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT003"));
            Assert.That(SpanText(diagnostic), Is.EqualTo("high"));
        });
    }

    [Test]
    public async Task QuantityPreservingMathIgnoresLiteralsAndUnknownArguments()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static Metre Run(Metre distance, float raw)
                                  {
                                      _ = Math.Max(distance, 0f);
                                      _ = Math.Max(raw, distance);
                                      return Math.Min(distance, raw);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task QuantityPreservingMathNestsThroughOtherCalls()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(Metre distance, Second time)
                                  {
                                      _ = Math.Max(Math.Abs(distance), time);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.Id),
            Is.EqualTo(new[] { "QNT003" }));
    }

    [Test]
    public async Task MatchingConditionalIsAQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(bool flag, Metre a, Metre b)
                                  {
                                      Metre ok = flag ? a : b;
                                      Second bad = flag ? a : b;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT002"));
            Assert.That(diagnostic.GetMessage(), Is.EqualTo("Cannot assign 'length' (Metre) to 'time' (Second)"));
        });
    }

    [Test]
    public async Task MismatchedConditionalIsReportedOnTheExpression()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(bool flag, Metre length, Second time)
                                  {
                                      Metre m = flag ? length : time;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT001"));
            Assert.That(diagnostic.GetMessage(), Is.EqualTo("Operator '?:' cannot combine 'length' (Metre) and 'time' (Second)"));
            Assert.That(SpanText(diagnostic), Is.EqualTo("flag ? length : time"));
        });
    }

    [Test]
    public async Task MismatchedCoalesceIsReported()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre? length, Metre other, Second time)
                                  {
                                      _ = length ?? other;
                                      _ = length ?? time;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT001"));
            Assert.That(diagnostic.GetMessage(), Is.EqualTo("Operator '??' cannot combine 'length' (Metre) and 'time' (Second)"));
            Assert.That(SpanText(diagnostic), Is.EqualTo("length ?? time"));
        });
    }

    [Test]
    public async Task SwitchWithMatchingArmsIsAQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(int n, Metre a, Metre b)
                                  {
                                      Metre ok = n switch { 0 => a, _ => b };
                                      Second bad = n switch { 0 => a, _ => b };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(d => d.Id), Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task SwitchWithMismatchedArmsIsReportedOnce()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(int n, Metre a, Second t, Kelvin k)
                                  {
                                      var x = n switch { 0 => a, 1 => t, _ => k };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT001"));
            Assert.That(diagnostic.GetMessage(), Is.EqualTo("Operator 'switch' cannot combine 'length' (Metre) and 'time' (Second)"));
        });
    }

    [Test]
    public async Task SwitchThrowArmIsSkipped()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(int n, Metre a, Metre b)
                                  {
                                      Metre ok = n switch { 0 => a, 1 => b, _ => throw new System.ArgumentException() };
                                      Second bad = n switch { 0 => a, _ => throw new System.ArgumentException() };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(d => d.Id), Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task SwitchLiteralArmAdoptsTheQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(int n, Metre a)
                                  {
                                      Second bad = n switch { 0 => a, _ => 0f };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(d => d.Id), Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task NestedConditionalReportsOnlyTheInnerMismatch()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(bool f, bool g, Metre length, Second time)
                                  {
                                      Metre m = f ? (g ? length : time) : length;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT001"));
            Assert.That(SpanText(diagnostic), Is.EqualTo("g ? length : time"));
        });
    }

    [Test]
    public async Task SumOfMismatchedQuantitiesIsReportedOnTheExpression()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre distance, Second time)
                                  {
                                      _ = distance + time;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT001"));
            Assert.That(diagnostic.GetMessage(), Is.EqualTo("Operator '+' cannot combine 'length' (Metre) and 'time' (Second)"));
            Assert.That(SpanText(diagnostic), Is.EqualTo("distance + time"));
        });
    }

    [Test]
    public async Task DifferenceOfMismatchedQuantitiesIsReported()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre distance, Second time)
                                  {
                                      _ = distance - time;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Single().GetMessage(),
            Is.EqualTo("Operator '-' cannot combine 'length' (Metre) and 'time' (Second)"));
    }

    [Test]
    public async Task SumWithLiteralOrUnannotatedOperandHasNoDiagnostic()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static Metre Run(Metre distance, float raw)
                                  {
                                      _ = distance + 1f;
                                      _ = distance - raw;
                                      return distance * 2f + 1f;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [TestCase("==")]
    [TestCase("!=")]
    [TestCase("<")]
    [TestCase("<=")]
    [TestCase(">")]
    [TestCase(">=")]
    public async Task ComparisonOfMismatchedQuantitiesIsReported(string op)
    {
        string source = $$"""
                          internal static class Physics
                          {
                              internal static bool Run(Metre distance, Second time) => distance {{op}} time;
                          }
                          """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT001"));
            Assert.That(
                diagnostic.GetMessage(),
                Is.EqualTo($"Operator '{op}' cannot combine 'length' (Metre) and 'time' (Second)"));
        });
    }

    [Test]
    public async Task ComparisonResultIsNotAQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void Accept(Metre value) { }

                                  internal static void Run(Metre a, Metre b)
                                  {
                                      bool less = a < b;
                                      bool positive = a > 0f;
                                      bool same = a == b;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task DimensionlessAliasCannotBeAddedToOrComparedWithLength()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre distance, Ratio ratio)
                                  {
                                      _ = distance + ratio;
                                      _ = distance > ratio;
                                      _ = distance * ratio;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.GetMessage()),
            Is.EquivalentTo(new[]
            {
                "Operator '+' cannot combine 'length' (Metre) and 'dimensionless' (Ratio)",
                "Operator '>' cannot combine 'length' (Metre) and 'dimensionless' (Ratio)"
            }));
    }

    [Test]
    public async Task ProductAndQuotientMatchingTheTypedTargetHaveNoDiagnostics()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Pascal pressure, Mole moles, Kelvin temperature)
                                  {
                                      PascalPerMoleKelvin factor = pressure / (moles * temperature);
                                      Pascal back = factor * moles * temperature;
                                      Ratio unit = pressure / pressure;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task ProductAssignedToTheWrongTargetReportsDerivedExponents()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Mole moles, Kelvin temperature)
                                  {
                                      Pascal p = moles * temperature;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT002"));
            Assert.That(
                diagnostic.GetMessage(),
                Is.EqualTo("Cannot assign 'amount^1 temperature^1' to 'length^-1 mass^1 time^-2' (Pascal)"));
        });
    }

    [Test]
    public async Task QuotientAssignedToTheWrongTargetReportsDerivedExponents()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre d, Second t)
                                  {
                                      Metre v = d / t;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Single().GetMessage(),
            Is.EqualTo("Cannot assign 'length^1 time^-1' to 'length' (Metre). The value has an extra factor of 'time^-1'."));
    }

    [Test]
    public async Task LiteralNumeratorInvertsTheDenominator()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Second time)
                                  {
                                      Hertz valid = 1f / time;
                                      Second invalid = 1f / time;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, MechanicsCatalog);

        Assert.That(
            diagnostics.Single().GetMessage(),
            Is.EqualTo("Cannot assign 'time^-1' (Hertz) to 'time' (Second). The value has an extra factor of 'time^-2'."));
    }

    [Test]
    public async Task UnaryMinusAndPlusKeepTheOperandQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre distance)
                                  {
                                      Metre a = -distance;
                                      Metre b = +distance;
                                      Second c = -distance;
                                      Second d = +distance;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.GetMessage()),
            Is.EqualTo(Enumerable.Repeat("Cannot assign 'length' (Metre) to 'time' (Second)", 2)));
    }

    [Test]
    public async Task CoalesceOfMismatchedQuantitiesIsReportedAndUnknown()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void Accept(Metre value) { }

                                  internal static void Run(Metre? distance, Second? time)
                                  {
                                      Metre assigned = distance ?? time ?? 0f;
                                      Accept(distance ?? time ?? 0f);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.Id),
            Is.EquivalentTo(new[] { "QNT001", "QNT001", "QNT003" }));
    }

    [Test]
    public async Task CoalesceOfMatchingQuantitiesKeepsTheQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre? a, Metre b)
                                  {
                                      Metre valid = a ?? b;
                                      Second invalid = a ?? b;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Single().GetMessage(),
            Is.EqualTo("Cannot assign 'length' (Metre) to 'time' (Second)"));
    }

    [Test]
    public async Task CompoundAdditionAndSubtractionOfMatchingQuantitiesHaveNoDiagnostics()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre total, Metre step)
                                  {
                                      total += step;
                                      total -= step;
                                      total += 1f;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [TestCase("+=")]
    [TestCase("-=")]
    public async Task CompoundAdditionAndSubtractionOfMismatchedQuantitiesAreQnt002(string op)
    {
        string source = $$"""
                          internal static class Physics
                          {
                              internal static void Run(Metre total, Second time)
                              {
                                  total {{op}} time;
                              }
                          }
                          """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT002"));
            Assert.That(diagnostic.GetMessage(), Is.EqualTo("Cannot assign 'time' (Second) to 'length' (Metre)"));
        });
    }

    [Test]
    public async Task CompoundMultiplyAndDivideByDimensionlessValuesHaveNoDiagnostics()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre distance, Ratio ratio, Metre a, Metre b)
                                  {
                                      distance *= 2f;
                                      distance /= 2f;
                                      distance *= ratio;
                                      distance /= ratio;
                                      distance *= a / b;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task CompoundMultiplyAndDivideByDimensionedValuesAreQnt002()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre distance, Second time)
                                  {
                                      distance *= time;
                                      distance /= time;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.GetMessage()),
            Is.EquivalentTo(new[]
            {
                "Cannot assign 'length^1 time^1' to 'length' (Metre). The value has an extra factor of 'time'.",
                "Cannot assign 'length^1 time^-1' to 'length' (Metre). The value has an extra factor of 'time^-1'."
            }));
    }

    [Test]
    public async Task CompoundAssignmentWithUnannotatedValueIsAccepted()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre distance, float raw)
                                  {
                                      distance += raw;
                                      distance *= raw;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task FieldAssignmentIsQnt002()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static Kelvin _target;

                                  internal static void Run(Pascal pressure)
                                  {
                                      _target = pressure;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT002"));
            Assert.That(
                diagnostic.GetMessage(),
                Is.EqualTo("Cannot assign 'length^-1 mass^1 time^-2' (Pascal) to 'temperature' (Kelvin)"));
        });
    }

    [Test]
    public async Task PropertyAssignmentIsQnt002()
    {
        const string source = """
                              internal sealed class Sensor
                              {
                                  internal Kelvin Target { get; set; }

                                  internal void Run(Pascal pressure)
                                  {
                                      Target = pressure;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT002"));
            Assert.That(
                diagnostic.GetMessage(),
                Is.EqualTo("Cannot assign 'length^-1 mass^1 time^-2' (Pascal) to 'temperature' (Kelvin)"));
        });
    }

    [Test]
    public async Task LocalAssignmentIsReportedOnTheWholeAssignment()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Pascal pressure)
                                  {
                                      Kelvin t;
                                      t = pressure;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT002"));
            Assert.That(SpanText(diagnostic), Is.EqualTo("t = pressure"));
        });
    }

    [Test]
    public async Task InitializerIsReportedOnTheValue()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Pascal pressure)
                                  {
                                      Kelvin t = pressure;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT002"));
            Assert.That(SpanText(diagnostic), Is.EqualTo("pressure"));
        });
    }

    [Test]
    public async Task FieldInitializerIsQnt002()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static readonly Pascal Ambient = 101325f;
                                  private static readonly Kelvin Target = Ambient;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Single().GetMessage(),
            Is.EqualTo("Cannot assign 'length^-1 mass^1 time^-2' (Pascal) to 'temperature' (Kelvin)"));
    }

    [Test]
    public async Task PropertyInitializerIsQnt002()
    {
        const string source = """
                              internal sealed class Gas
                              {
                                  private static Pascal Ambient => 101325f;
                                  internal Kelvin Target { get; } = Ambient;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT002"));
            Assert.That(SpanText(diagnostic), Is.EqualTo("Ambient"));
        });
    }

    [Test]
    public async Task MatchingAndLiteralFieldAndPropertyInitializersHaveNoDiagnostics()
    {
        const string source = """
                              internal sealed class Gas
                              {
                                  private static readonly Pascal Ambient = 101325f;
                                  private static readonly Pascal Copy = Ambient;
                                  private readonly Kelvin _temperature = 300f;
                                  internal Pascal Pressure { get; } = Ambient;
                                  internal Kelvin Start { get; set; } = 273.15f;
                                  private const float Raw = 1f;
                                  private readonly float _plain = 2f;
                                  private readonly Kelvin _claimed = Raw;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task MultiFieldDeclarationReportsOnlyTheBadInitializer()
    {
        const string source = """
                              internal sealed class Gas
                              {
                                  private static readonly Kelvin X = 1f;
                                  private static readonly Pascal Y = 2f;
                                  private readonly Kelvin _a = X, _b = Y, _c = X;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT002"));
            Assert.That(SpanText(diagnostic), Is.EqualTo("Y"));
        });
    }

    [Test]
    public async Task QuantityAttributedFieldInitializerIsChecked()
    {
        const string source = """
                              using Magnitudo;

                              internal sealed class Gas
                              {
                                  private static readonly Pascal Ambient = 101325f;
                                  [Quantity("temperature")] private readonly float _target = Ambient;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT002"));
            Assert.That(SpanText(diagnostic), Is.EqualTo("Ambient"));
        });
    }

    [Test]
    public async Task ConstAndEnumInitializersHaveNoDiagnostics()
    {
        const string source = """
                              internal enum Mode
                              {
                                  A = 1,
                                  B = A + 1
                              }

                              internal sealed class Gas
                              {
                                  private const Kelvin Zero = 0f;
                                  private const int Count = 3;
                                  internal event System.Action? Changed = null;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task PrimaryConstructorParameterInFieldInitializerIsChecked()
    {
        const string source = """
                              internal sealed class Gas(Pascal pressure)
                              {
                                  private readonly Kelvin _t = pressure;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT002"));
            Assert.That(SpanText(diagnostic), Is.EqualTo("pressure"));
        });
    }

    [Test]
    public async Task MatchingPrimaryConstructorParameterInFieldInitializerHasNoDiagnostics()
    {
        const string source = """
                              internal sealed class Gas(Pascal pressure)
                              {
                                  private readonly Pascal _p = pressure;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task PrimaryConstructorParameterInPropertyInitializerIsChecked()
    {
        const string source = """
                              internal sealed class Gas(Pascal pressure)
                              {
                                  internal Kelvin T { get; } = pressure;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT002"));
            Assert.That(SpanText(diagnostic), Is.EqualTo("pressure"));
        });
    }

    [Test]
    public async Task PositionalRecordParameterCarriesQuantityIntoPropertyInitializer()
    {
        // The generated property's only declaring syntax is the ParameterSyntax, so GetSyntaxQuantity
        // reads the alias from the parameter type and the property keeps its quantity.
        const string source = """
                              internal sealed record Reading(Pascal Pressure)
                              {
                                  internal Kelvin T { get; } = Pressure;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT002"));
            Assert.That(SpanText(diagnostic), Is.EqualTo("Pressure"));
        });
    }

    [Test]
    public async Task ConstInitializerWithQuantityMismatchIsQnt002()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private const Pascal P = 1f;
                                  private const Kelvin K = P;
                                  private const Kelvin K2 = K;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT002"));
            Assert.That(SpanText(diagnostic), Is.EqualTo("P"));
        });
    }

    [Test]
    public async Task ArrayElementAssignmentIsChecked()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre[] heights, Second time)
                                  {
                                      heights[0] = time;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Single().GetMessage(),
            Is.EqualTo("Cannot assign 'time' (Second) to 'length' (Metre)"));
    }

    [Test]
    public async Task QuantityAttributeOnPlainFloatMembersDeclaresTheQuantity()
    {
        const string source = """
                              using Magnitudo;

                              internal sealed class Sensor
                              {
                                  [Quantity("temperature")] private float _field;
                                  [Quantity("temperature")] internal float Property { get; set; }

                                  [return: Quantity("temperature")]
                                  private float Read() => 0f;

                                  private void Accept([Quantity("temperature")] float value) { }

                                  internal void Run(Pascal pressure, Kelvin temperature)
                                  {
                                      _field = pressure;
                                      Property = pressure;
                                      Pascal p = Read();
                                      Accept(pressure);
                                      _field = temperature;
                                      Property = temperature;
                                      Kelvin t = Read();
                                      Accept(temperature);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.Id),
            Is.EquivalentTo(new[] { "QNT002", "QNT002", "QNT002", "QNT003" }));
    }

    [Test]
    public async Task QuantityAttributeWinsOverAnAliasType()
    {
        const string source = """
                              using Magnitudo;

                              internal static class Physics
                              {
                                  [Quantity("pressure")] private static Kelvin _mixed;

                                  internal static void Run(Pascal pressure, Kelvin temperature)
                                  {
                                      _mixed = pressure;
                                      _mixed = temperature;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Single().GetMessage(),
            Is.EqualTo("Cannot assign 'temperature' (Kelvin) to 'length^-1 mass^1 time^-2' (Pascal)"));
    }

    [Test]
    public async Task UnknownQuantityIdInAttributeDeclaresNothing()
    {
        const string source = """
                              using Magnitudo;

                              internal static class Physics
                              {
                                  [Quantity("nonsense")] private static float _value;

                                  internal static void Run(Pascal pressure)
                                  {
                                      _value = pressure;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Single().GetMessage(),
            Is.EqualTo("Cannot assign 'length^-1 mass^1 time^-2' (Pascal) to 'unannotated scalar'"));
    }

    [Test]
    public async Task ReturnStatementIsQnt004OnTheReturnedExpression()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static Kelvin Read(Pascal pressure)
                                  {
                                      return pressure;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT004"));
            Assert.That(
                diagnostic.GetMessage(),
                Is.EqualTo(
                    "Returned expression has quantity 'length^-1 mass^1 time^-2' (Pascal), but the method returns 'temperature' (Kelvin)"));
            Assert.That(SpanText(diagnostic), Is.EqualTo("pressure"));
        });
    }

    [Test]
    public async Task ExpressionBodiedMethodIsQnt004()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static Kelvin Read(Pascal pressure) => pressure;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Single().Id, Is.EqualTo("QNT004"));
    }

    [Test]
    public async Task PropertyGettersAreCheckedAgainstTheProperty()
    {
        const string source = """
                              internal sealed class Sensor
                              {
                                  private readonly Pascal _pressure = 0f;

                                  internal Kelvin Block
                                  {
                                      get { return _pressure; }
                                  }

                                  internal Kelvin Expression => _pressure;
                                  internal Pascal Valid => _pressure;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.Id),
            Is.EqualTo(Enumerable.Repeat("QNT004", 2)));
    }

    [Test]
    public async Task PlainFloatReturnTypeCannotReturnAQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static float Raw(Pascal pressure) => pressure;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Single().GetMessage(),
            Is.EqualTo(
                "Returned expression has quantity 'length^-1 mass^1 time^-2' (Pascal), but the method returns 'unannotated scalar'"));
    }

    [Test]
    public async Task QuantityReturnTypeAcceptsRawFloatAndLiteral()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static Kelvin FromRaw(float raw) => raw;
                                  internal static Kelvin Zero() => 0f;
                                  internal static Kelvin Default() => default;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task NamedArgumentsAreMatchedToTheirParameters()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void Set(Kelvin first, Pascal second) { }

                                  internal static void Run(Pascal pressure, Kelvin temperature)
                                  {
                                      Set(second: pressure, first: temperature);
                                      Set(second: temperature, first: pressure);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.GetMessage()),
            Is.EquivalentTo(new[]
            {
                "Argument has quantity 'temperature' (Kelvin), but parameter 'second' requires 'length^-1 mass^1 time^-2' (Pascal)",
                "Argument has quantity 'length^-1 mass^1 time^-2' (Pascal), but parameter 'first' requires 'temperature' (Kelvin)"
            }));
    }

    [Test]
    public async Task ArgumentIsReportedOnTheArgumentExpression()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void Set(Kelvin value) { }

                                  internal static void Run(Pascal pressure)
                                  {
                                      Set(value: pressure * 2f);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(SpanText(diagnostics.Single()), Is.EqualTo("pressure * 2f"));
    }

    [Test]
    public async Task ParamsArrayElementsAreChecked()
    {
        // The expanded form passes each value as an element of the array.
        const string source = """
                              internal static class Physics
                              {
                                  private static void Many(params Metre[] values) { }

                                  internal static void Run(Metre distance, Second time)
                                  {
                                      Many(distance, time);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Single().Id, Is.EqualTo("QNT003"));
    }

    [Test]
    public async Task ConstructorArgumentsAreChecked()
    {
        const string source = """
                              internal sealed class Sensor
                              {
                                  internal Sensor(Kelvin initial) { }
                                  internal Sensor(Kelvin initial, Pascal ambient) : this(ambient) { }
                              }

                              internal static class Physics
                              {
                                  internal static void Run(Pascal pressure, Kelvin temperature)
                                  {
                                      _ = new Sensor(temperature);
                                      _ = new Sensor(pressure);
                                      Sensor typed = new(pressure);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.Id),
            Is.EqualTo(Enumerable.Repeat("QNT003", 3)));
    }

    [Test]
    public async Task VarTakesTheQuantityOfItsInitializer()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Pascal pressure)
                                  {
                                      var x = pressure;
                                      Pascal ok = x;
                                      Kelvin k = x;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT002"));
            Assert.That(diagnostic.Location.GetLineSpan().StartLinePosition.Line, Is.EqualTo(6));
            Assert.That(diagnostic.GetMessage(), Does.StartWith("Cannot assign 'length^-1 mass^1 time^-2' (Pascal) to 'temperature' (Kelvin)"));
        });
    }

    [Test]
    public async Task VarChainsThroughOtherVarLocals()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Pascal p)
                                  {
                                      var a = p;
                                      var b = a * 2f;
                                      var c = b + a;
                                      Pascal ok = c;
                                      Kelvin k = b;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(d => d.Id), Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task VarLocalIsCheckedOnLaterWrites()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Pascal pressure, Second time)
                                  {
                                      var x = pressure;
                                      x = pressure;
                                      x *= 2f;
                                      x += pressure;
                                      x = time;
                                      x += time;
                                      x *= time;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(d => d.Location.GetLineSpan().StartLinePosition.Line + 1),
            Is.EqualTo(new[] { 9, 10, 11 }));
        Assert.That(diagnostics.Select(d => d.Id), Is.All.EqualTo("QNT002"));
    }

    [Test]
    public async Task VarInitializedFromALiteralStaysUnknown()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Pascal pressure, float raw)
                                  {
                                      var y = 2f;
                                      Kelvin k = y;
                                      var z = raw;
                                      Kelvin j = z;
                                      y = pressure;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        // An unannotated target rejects a dimensioned value, as for `float y`.
        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT002"));
            Assert.That(diagnostic.Location.GetLineSpan().StartLinePosition.Line, Is.EqualTo(8));
        });
    }

    [Test]
    public async Task ExplicitFloatStillReportsAKnownInitializer()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Pascal pressure)
                                  {
                                      float x = pressure;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(d => d.Id), Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task VarInUsingAndForInitializersTakesTheQuantity()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(Pascal pressure)
                                  {
                                      for (var i = pressure; ; )
                                      {
                                          Kelvin k = i;
                                          break;
                                      }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(d => d.Id), Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task OutVarTakesTheParameterQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void Read(out Pascal p) => p = default;
                                  private static void ReadRaw(out float p) => p = default;

                                  internal static void Run()
                                  {
                                      Read(out var p);
                                      Pascal ok = p;
                                      Kelvin bad = p;
                                      ReadRaw(out var raw);
                                      Kelvin fine = raw;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT002"));
            Assert.That(diagnostic.Location.GetLineSpan().StartLinePosition.Line, Is.EqualTo(9));
        });
    }

    [Test]
    public async Task OutVarTakesTheQuantityOfAnAttributedParameter()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void Read([Magnitudo.Quantity("pressure")] out float p) => p = default;

                                  internal static void Run()
                                  {
                                      Read(out var p);
                                      Kelvin bad = p;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(d => d.Id), Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task VarCarriesKindAndAffineFlag()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(NewtonMetre torque, Kelvin t1, Kelvin t2)
                                  {
                                      var tau = torque;
                                      Joule e = tau;
                                      var absolute = t1;
                                      var sum = absolute + t2;
                                      var delta = t1 - t2;
                                      KelvinDelta ok = delta;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, KindCatalog);

        Assert.That(diagnostics.Select(d => d.Id), Is.EqualTo(new[] { "QNT002", "QNT001" }).Or.EqualTo(new[] { "QNT001", "QNT002" }));
    }

    [Test]
    public async Task VarChainsAndLambdasTerminate()
    {
        var chain = string.Join(
            "\n", Enumerable.Range(1, 40).Select(i => $"        var v{i} = v{i - 1} + v{i - 1};"));
        var source = $$"""
                       using System;

                       internal static class Physics
                       {
                           internal static void Run(Pascal p)
                           {
                               var v0 = p;
                       {{chain}}
                               Func<Pascal> f = () => v40;
                               var g = f;
                               var h = g() * 2f;
                               Pascal ok = h;
                               Kelvin bad = v40;
                           }
                       }
                       """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(d => d.Id), Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task FloatLocalCannotHoldAQuantityEvenThroughACast()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Pascal pressure)
                                  {
                                      float a = pressure;
                                      float b = (float)pressure;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.Id),
            Is.EqualTo(Enumerable.Repeat("QNT002", 2)));
    }

    [Test]
    public async Task RawFloatAssignsToATypedLocalButDoesNotPassToATypedParameter()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void SetTarget(Kelvin value) { }

                                  internal static void Run(float raw)
                                  {
                                      Kelvin t = raw;
                                      SetTarget(t);
                                      SetTarget(raw);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT003"));
            Assert.That(
                diagnostic.GetMessage(),
                Is.EqualTo("Argument has quantity 'unannotated scalar', but parameter 'value' requires 'temperature' (Kelvin)"));
        });
    }

    [Test]
    public async Task LiteralsAndDefaultPassToATypedParameter()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void SetTarget(Kelvin value) { }

                                  internal static void Run()
                                  {
                                      SetTarget(0f);
                                      SetTarget(default);
                                      SetTarget(1f + 2f);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task DimensionlessQuantityPassesToAnUnannotatedParameter()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void Log(float value) { }

                                  internal static void Run(Metre a, Metre b, Pascal pressure)
                                  {
                                      Log(a / b);
                                      Log(pressure);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task ElementQuantityAttributeOnParametersAndFieldsDeclaresElements()
    {
        const string source = """
                              using Magnitudo;

                              internal static class Physics
                              {
                                  [ElementQuantity("length")] private static float[] _heights = new float[1];

                                  internal static void Run([ElementQuantity("time")] float[] times)
                                  {
                                      Metre a = times[0];
                                      Second b = _heights[0];
                                      Metre c = _heights[0];
                                      Second d = times[0];
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.GetMessage()),
            Is.EquivalentTo(new[]
            {
                "Cannot assign 'time' (Second) to 'length' (Metre)",
                "Cannot assign 'length' (Metre) to 'time' (Second)"
            }));
    }

    [Test]
    public async Task WholeCollectionAssignmentAndInitializerAreChecked()
    {
        const string source = """
                              using System;
                              using System.Collections.Generic;

                              internal static class Physics
                              {
                                  private static Metre[] _field = new Metre[1];

                                  internal static void Run(Pascal[] pascals, List<Pascal> list, Metre[] metres)
                                  {
                                      Metre[] a = pascals;
                                      Metre[] b = metres;
                                      Span<Metre> c = pascals;
                                      List<Metre> d = list;
                                      _field = pascals;
                                      metres = pascals;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.GetMessage()),
            Is.EqualTo(Enumerable.Repeat(
                "Cannot assign 'elements of length^-1 mass^1 time^-2' (Pascal) to 'elements of length' (Metre). The value has an extra factor of 'length^-2 mass^1 time^-2'.",
                5)));
    }

    [Test]
    public async Task WholeCollectionArgumentIsChecked()
    {
        const string source = """
                              using System;
                              using System.Collections.Generic;

                              internal static class Physics
                              {
                                  private static void Array(Metre[] values) { }
                                  private static void Span(ReadOnlySpan<Metre> values) { }
                                  private static void Many(List<Metre> values) { }
                                  private static void Fill(out Metre[] values) => values = new Metre[1];

                                  internal static void Run(Pascal[] pascals, Metre[] metres, List<Pascal> list)
                                  {
                                      Array(pascals);
                                      Span(pascals);
                                      Many(list);
                                      Array(metres);
                                      Span(metres);
                                      Fill(out pascals);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.GetMessage()),
            Is.EqualTo(new[]
            {
                "Argument has quantity 'elements of length^-1 mass^1 time^-2' (Pascal), but parameter 'values' requires 'elements of length' (Metre). The value has an extra factor of 'length^-2 mass^1 time^-2'.",
                "Argument has quantity 'elements of length^-1 mass^1 time^-2' (Pascal), but parameter 'values' requires 'elements of length' (Metre). The value has an extra factor of 'length^-2 mass^1 time^-2'.",
                "Argument has quantity 'elements of length^-1 mass^1 time^-2' (Pascal), but parameter 'values' requires 'elements of length' (Metre). The value has an extra factor of 'length^-2 mass^1 time^-2'.",
                "Argument has quantity 'elements of length^-1 mass^1 time^-2' (Pascal), but parameter 'values' requires 'elements of length' (Metre). The value has an extra factor of 'length^-2 mass^1 time^-2'."
            }));
    }

    [Test]
    public async Task WholeCollectionReturnIsChecked()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static Metre[] Bad(Pascal[] pascals) => pascals;
                                  internal static Metre[] AlsoBad(Pascal[] pascals) { return pascals; }
                                  internal static Metre[] Good(Metre[] metres) => metres;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.Id),
            Is.EqualTo(new[] { "QNT004", "QNT004" }));
    }

    [Test]
    public async Task WholeCollectionWithUnknownElementQuantityIsSilent()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  private static void Typed(Metre[] values) { }
                                  private static void Plain(float[] values) { }

                                  internal static void Run(Pascal[] pascals, float[] raw, Metre[] metres)
                                  {
                                      Metre[] a = raw;
                                      float[] b = pascals;
                                      Metre[] c = new float[3];
                                      Metre[] d = { 1f, 2f };
                                      Metre[] e = [1f, 2f];
                                      Typed(raw);
                                      Plain(pascals);
                                      Plain(metres);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task WholeCollectionHandlesNullableAndElementQuantityParameters()
    {
        const string source = """
                              #nullable enable
                              using Magnitudo;

                              internal static class Physics
                              {
                                  private static void Typed([ElementQuantity("length")] float[] values) { }

                                  internal static void Run(Pascal[]? pascals, Metre[]? metres, float[] raw)
                                  {
                                      Metre[]? a = pascals;
                                      Metre[]? b = metres;
                                      Typed(pascals!);
                                      Typed(metres!);
                                      Typed(raw);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.Id),
            Is.EqualTo(new[] { "QNT002", "QNT003" }));
    }

    [Test]
    public async Task WholeVectorCollectionIsCheckedByLaneQuantity()
    {
        const string source = """
                              using System;
                              using System.Numerics;

                              internal static class Physics
                              {
                                  private static void Run(Span<Vector<Metre>> values) { }

                                  internal static void Test(Vector<Pascal>[] pascals, Vector<Metre>[] metres)
                                  {
                                      Vector<Metre>[] a = pascals;
                                      Vector<Metre>[] b = metres;
                                      Run(pascals);
                                      Run(metres);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.Id),
            Is.EqualTo(new[] { "QNT002", "QNT003" }));
    }

    [Test]
    public async Task VarCollectionLocalKeepsTheElementQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre[] metres, float[] rawFloats)
                                  {
                                      var xs = metres;
                                      Second[] s = xs;
                                      Metre[] ok = xs;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task VarCollectionLocalGivesTheLoopVariableAQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre[] metres, float[] rawFloats)
                                  {
                                      var xs = metres;
                                      foreach (var x in xs)
                                      {
                                          Second t = x;
                                          Metre ok = x;
                                      }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task VarCollectionLocalElementHasAQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre[] metres, float[] rawFloats)
                                  {
                                      var xs = metres;
                                      Second t = xs[0];
                                      Metre ok = xs[0];
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task VarArrayCreationKeepsTheElementQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run()
                                  {
                                      var xs = new Metre[3];
                                      Second[] s = xs;
                                      Second t = xs[0];
                                      var list = new global::System.Collections.Generic.List<Metre>();
                                      Second u = list[0];
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT002", "QNT002", "QNT002" }));
    }

    [Test]
    public async Task VarCollectionLocalChainKeepsTheElementQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre[] metres, float[] rawFloats)
                                  {
                                      var a = metres;
                                      var b = a;
                                      Second[] s = b;
                                      Second t = b[0];
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT002", "QNT002" }));
    }

    [Test]
    public async Task VarCollectionLocalFromRawFloatsStaysUnknown()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre[] metres, float[] rawFloats)
                                  {
                                      var xs = rawFloats;
                                      Second[] s = xs;
                                      foreach (var x in xs)
                                      {
                                          Second t = x;
                                      }
                                      float[] dropped = rawFloats;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.Empty);
    }

    [Test]
    public async Task VarLaneVectorLocalKeepsItsQuantity()
    {
        const string source = """
                              using System.Numerics;

                              internal static class Physics
                              {
                                  internal static void Run(Pascal[] pressures)
                                  {
                                      var v = new Vector<float>(pressures);
                                      Vector<Metre> wrong = v;
                                      Vector<Pascal> ok = v;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task NestedTupleVariableWithSwappedQuantitiesIsReported()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run((Second, Metre) pair, Metre m)
                                  {
                                      ((Metre, Second), Metre) t = (pair, m);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT002", "QNT002" }));
    }

    [Test]
    public async Task NestedTupleVariableWithMatchingQuantitiesPasses()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run((Metre, Second) pair, Metre m)
                                  {
                                      ((Metre, Second), Metre) t = (pair, m);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.Empty);
    }

    [Test]
    public async Task NestedTupleFromMethodReturnIsChecked()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static (Second, Metre) Pair() => default;
                                  
                                  internal static void Run(Metre m)
                                  {
                                      ((Metre, Second), Metre) t = (Pair(), m);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT002", "QNT002" }));
    }

    [Test]
    public async Task NestedTupleVariableInReturnIsQnt004()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static ((Metre, Second), Metre) Run((Second, Metre) pair, Metre m)
                                  {
                                      return (pair, m);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT004", "QNT004" }));
    }

    [Test]
    public async Task NestedTupleVariableWithUnknownPositionsIsSilent()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run((float, Metre) pair, (Second, float) other, Metre m)
                                  {
                                      ((Metre, Metre), Metre) a = (pair, m);
                                      ((Second, Metre), Metre) b = (other, m);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.Empty);
    }

    [Test]
    public async Task VarTupleLiteralGivesItemQuantities()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre distance, Second time)
                                  {
                                      var t = (distance, time);
                                      Second s = t.Item1;
                                      Metre m = t.Item2;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT002", "QNT002" }));
    }

    [Test]
    public async Task VarTupleLiteralGivesNamedElementQuantities()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre distance, Second time)
                                  {
                                      var t = (distance, time);
                                      Second s = t.distance;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task VarTupleWithMatchingUsesPasses()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre distance, Second time)
                                  {
                                      var t = (distance, time);
                                      Metre m = t.Item1;
                                      Second s = t.Item2;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.Empty);
    }

    [Test]
    public async Task VarTupleDeconstructionGivesQuantities()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre distance, Second time)
                                  {
                                      var t = (distance, time);
                                      var (a, b) = t;
                                      Second s = a;
                                      Metre m = b;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT002", "QNT002" }));
    }

    [Test]
    public async Task VarTupleCopiedFromVarTupleKeepsQuantities()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre distance, Second time)
                                  {
                                      var t = (distance, time);
                                      var u = t;
                                      Second s = u.Item1;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task NestedVarTupleGivesInnerQuantities()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre distance, Second time, Kelvin k)
                                  {
                                      var t = (distance, (time, k));
                                      Metre m = t.Item2.Item1;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task VarTupleFromCallUsesDeclaredTuple()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static (Metre, Second) Pair() => default;

                                  internal static void Run()
                                  {
                                      var t = Pair();
                                      Second s = t.Item1;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task VarTupleWithUnknownElementIsSilent()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre distance, float raw)
                                  {
                                      var t = (distance, raw);
                                      Second s = t.Item2;
                                      Second u = t.Item1;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task ForEachDeconstructWithVarTakesElementQuantities()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run((Metre, Second)[] pairs)
                                  {
                                      foreach (var (a, b) in pairs)
                                      {
                                          Second s = a;
                                          Metre m = b;
                                      }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT002", "QNT002" }));
    }

    [Test]
    public async Task ForEachDeconstructOverListTakesElementQuantities()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(System.Collections.Generic.List<(Metre, Second)> pairs)
                                  {
                                      foreach (var (a, b) in pairs)
                                      {
                                          Second s = a;
                                      }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task ForEachDeconstructOverVarLocalTakesElementQuantities()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run()
                                  {
                                      var pairs = new System.Collections.Generic.List<(Metre, Second)>();
                                      foreach (var (a, b) in pairs)
                                      {
                                          Second s = a;
                                      }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task ForEachDeconstructWithMatchingUsesPasses()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run((Metre, Second)[] pairs)
                                  {
                                      foreach (var (a, b) in pairs)
                                      {
                                          Metre m = a;
                                          Second s = b;
                                      }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.Empty);
    }

    [Test]
    public async Task ForEachDeconstructWithConflictingAliasesIsReported()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run((Metre, Second)[] pairs)
                                  {
                                      foreach ((Second a, Metre b) in pairs)
                                      {
                                      }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT002", "QNT002" }));
    }

    [Test]
    public async Task ForEachDeconstructWithMatchingAliasesPasses()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run((Metre, Second)[] pairs)
                                  {
                                      foreach ((Metre a, Second b) in pairs)
                                      {
                                      }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.Empty);
    }

    [Test]
    public async Task ForEachDeconstructOfDictionaryEntryTakesTheValueQuantities()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(System.Collections.Generic.Dictionary<string, (Metre, Second)> pairs)
                                  {
                                      foreach (var (key, value) in pairs)
                                      {
                                          Second s = value.Item1;
                                          Metre m = value.Item1;
                                      }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(SpanTextAndLine), Is.EqualTo(new[] { "QNT002 value.Item1 6" }));
    }

    [Test]
    public async Task TupleArgumentWithSwappedQuantitiesIsQnt003()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void F((Metre, Second) p) { }

                                  internal static void Run((Second, Metre) pair)
                                  {
                                      F(pair);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT003", "QNT003" }));
    }

    [Test]
    public async Task TupleArgumentWithMatchingQuantitiesPasses()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void F((Metre, Second) p) { }

                                  internal static void Run((Metre, Second) pair)
                                  {
                                      F(pair);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.Empty);
    }

    [Test]
    public async Task VarTupleArgumentIsChecked()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void F((Metre, Second) p) { }

                                  internal static void Run(Metre distance, Second time)
                                  {
                                      var t = (time, distance);
                                      F(t);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT003", "QNT003" }));
    }

    [Test]
    public async Task TupleLiteralArgumentIsChecked()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void F((Metre, Second) p) { }

                                  internal static void Run(Metre distance, Second time)
                                  {
                                      F((time, distance));
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT003", "QNT003" }));
    }

    [Test]
    public async Task TupleArgumentWithUnknownElementsIsSilent()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void F((Metre, Second) p) { }

                                  internal static void Run((float, Second) pair, (Metre, float) other)
                                  {
                                      F(pair);
                                      F(other);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.Empty);
    }

    [Test]
    public async Task TupleInitializerFromTupleVariableIsQnt002()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run((Second, Metre) b)
                                  {
                                      (Metre, Second) a = b;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT002", "QNT002" }));
    }

    [Test]
    public async Task TupleAssignmentFromTupleVariableIsQnt002()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static (Second, Metre) Pair() => default;

                                  internal static void Run((Metre, Second) a)
                                  {
                                      a = Pair();
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT002", "QNT002" }));
    }

    [Test]
    public async Task TupleAssignmentFromMatchingTuplePasses()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run((Metre, Second) a, (Metre, Second) b)
                                  {
                                      a = b;
                                      (Metre, Second) c = b;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.Empty);
    }

    [Test]
    public async Task TupleAssignmentToTupleFieldIsChecked()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static (Metre, Second) _field;

                                  internal static void Run((Second, Metre) b)
                                  {
                                      _field = b;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT002", "QNT002" }));
    }

    [Test]
    public async Task WholeTupleReturnIsQnt004()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static (Metre, Second) Run((Second, Metre) pair)
                                  {
                                      return pair;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT004", "QNT004" }));
    }

    [Test]
    public async Task WholeTupleExpressionBodyReturnIsQnt004()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static (Metre, Second) Run((Second, Metre) pair) => pair;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT004", "QNT004" }));
    }

    [Test]
    public async Task WholeTupleReturnWithMatchingQuantitiesPasses()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static (Metre, Second) Run((Metre, Second) pair)
                                  {
                                      return pair;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.Empty);
    }

    [Test]
    public async Task PlainTupleElementDropsTheUnitLikeAScalar()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void Plain((float, float) value) { }

                                  internal static void Run(Pascal pressure, Metre length, float raw)
                                  {
                                      (float, Metre) t = (pressure, length);
                                      (Metre, float) ok = (length, raw);
                                      (Metre, float) ratio = (length, length / length);
                                      (Metre, object) boxed = (length, length);
                                      Plain((pressure, length));
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 pressure" }));
    }

    [Test]
    public async Task EmptyCatalogDisablesTheAnalyzer()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static float Run(float a, float b) => a + b;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, string.Empty);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task CommentsAndBlankLinesInTheCatalogAreIgnored()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre distance)
                                  {
                                      Second time = distance;
                                  }
                              }
                              """;

        const string catalog = """
                               # Base quantities

                               length | Metre | global::System.Single | length=1
                                   # indented comment
                               # time | Hidden | global::System.Single | time=1

                               time | Second | global::System.Single | time=1
                               """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, catalog);

        Assert.That(diagnostics.Single().GetMessage(), Is.EqualTo("Cannot assign 'length' (Metre) to 'time' (Second)"));
    }

    [Test]
    public async Task CatalogToleratesTabsExtraSpacesAndCrLf()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre distance)
                                  {
                                      Second time = distance;
                                  }
                              }
                              """;

        const string catalog = "\t length \t|  Metre|global::System.Single  |length = 1\r\n" +
                               "   # comment\r\n" +
                               "\r\n" +
                               "time|Second|global::System.Single|time=1  \r\n";

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, catalog);

        Assert.That(diagnostics.Single().GetMessage(), Is.EqualTo("Cannot assign 'length' (Metre) to 'time' (Second)"));
    }

    [TestCase("1")]
    [TestCase("")]
    [TestCase("length=0,time=0")]
    public async Task DimensionlessCatalogFormsAreScalar(string dimensions)
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Ratio a, Ratio b)
                                  {
                                      Ratio product = a * b;
                                      float raw = a / b;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(
            source,
            $"ratio | Ratio | global::System.Single | {dimensions}");

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task ZeroExponentIsDroppedSoAliasesWithTheSameNonzeroExponentsMatch()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre a, Padded b)
                                  {
                                      Metre x = b;
                                      Padded y = a;
                                  }
                              }
                              """;

        const string catalog = """
                               length | Metre | global::System.Single | length=1
                               padded | Padded | global::System.Single | length=1,time=0
                               """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task AnyBaseDimensionNameIsAcceptedWithoutDeclaration()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static Money Run(Money a, Tick t) => a * t;
                              }
                              """;

        const string catalog = """
                               currency | Money | global::System.Single | currency=1
                               tick | Tick | global::System.Single | tick=1
                               """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, catalog);

        Assert.That(
            diagnostics.Single().GetMessage(),
            Is.EqualTo("Returned expression has quantity 'currency^1 tick^1', but the method returns 'currency' (Money). The value has an extra factor of 'tick'."));
    }

    [Test]
    public async Task SameDimensionWithDifferentMeaningProducesNoDiagnostic()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(NewtonMetre torque, Joule energy)
                                  {
                                      Joule a = torque;
                                      NewtonMetre b = energy;
                                      Joule c = torque + energy;
                                      _ = torque < energy;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, MechanicsCatalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [TestCase("mass", "'mass' (Kilogram)")]
    [TestCase("distance * distance", "'length^2'")]
    [TestCase("1f / time", "'time^-1' (Hertz)")]
    [TestCase("mass * distance", "'length^1 mass^1'")]
    [TestCase("distance / time", "'length^1 time^-1' (MetrePerSecond)")]
    [TestCase("mass * distance / (time * time)", "'length^1 mass^1 time^-2' (Newton)")]
    [TestCase("mass * distance * distance / (time * time)", "'length^2 mass^1 time^-2' (Joule, NewtonMetre)")]
    [TestCase("distance / distance", "'dimensionless'")]
    public async Task MessagesPrintSortedExponentVectors(string expression, string printed)
    {
        string source = $$"""
                          internal static class Physics
                          {
                              internal static void Run(Kilogram mass, Metre distance, Second time)
                              {
                                  MetrePerSecond target = {{expression}};
                                  Second wrong = {{expression}};
                              }
                          }
                          """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, MechanicsCatalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.GetMessage()),
            Has.Some.StartsWith($"Cannot assign {printed} to 'time' (Second)"));
    }

    [Test]
    public async Task QuantityAttributesOnReferencedAssemblyApiAreHonored()
    {
        const string library = """
                               using Magnitudo;

                               public static class Lib
                               {
                                   [Quantity("temperature")] public static float Ambient;

                                   [return: Quantity("length")]
                                   public static float Reach() => 1f;

                                   public static void Set([Quantity("temperature")] float value) { }
                               }
                               """;

        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Pascal pressure, Kelvin temperature)
                                  {
                                      Lib.Set(temperature);
                                      Lib.Set(Lib.Ambient);
                                      Lib.Set(pressure);
                                      Second wrong = Lib.Reach();
                                      Metre valid = Lib.Reach();
                                      Lib.Ambient = pressure;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(
            source,
            Catalog,
            CompileLibrary(library, Catalog));

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.Id),
            Is.EquivalentTo(new[] { "QNT003", "QNT002", "QNT002" }));
    }

    [Test]
    public async Task ElementQuantityOnReferencedAssemblyApiIsHonored()
    {
        const string library = """
                               using Magnitudo;

                               public static class Lib
                               {
                                   [ElementQuantity("length")] public static float[] Heights = new float[1];

                                   [return: ElementQuantity("length")]
                                   public static float[] Read() => new float[1];
                               }
                               """;

        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run()
                                  {
                                      Second a = Lib.Heights[0];
                                      Second b = Lib.Read()[0];
                                      Metre c = Lib.Heights[0];
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(
            source,
            Catalog,
            CompileLibrary(library, Catalog));

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.GetMessage()),
            Is.EqualTo(Enumerable.Repeat("Cannot assign 'length' (Metre) to 'time' (Second)", 2)));
    }

    [Test]
    public async Task AliasTypedParameterInReferencedAssemblyAcceptsAnything()
    {
        const string library = """
                               public static class Lib
                               {
                                   public static void Set(Kelvin value) { }
                                   public static Kelvin Read() => 0f;
                                   public static Kelvin Ambient;
                               }
                               """;

        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Pascal pressure, float raw)
                                  {
                                      Lib.Set(pressure);
                                      Lib.Set(raw);
                                      Pascal p = Lib.Read();
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(
            source,
            Catalog,
            CompileLibrary(library, Catalog));

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task AssigningAQuantityToAnAliasFieldInAReferencedAssemblyIsUnannotated()
    {
        const string library = """
                               public static class Lib
                               {
                                   public static Kelvin Ambient;
                               }
                               """;

        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Pascal pressure)
                                  {
                                      Lib.Ambient = pressure;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(
            source,
            Catalog,
            CompileLibrary(library, Catalog));

        Assert.That(
            diagnostics.Single().GetMessage(),
            Is.EqualTo("Cannot assign 'length^-1 mass^1 time^-2' (Pascal) to 'unannotated scalar'"));
    }

    [TestCase("pressure | Pascal")]
    [TestCase("pressure | Pascal | global::System.Single")]
    [TestCase("pressure | Pascal | global::System.Single | mass=1 | kind=a | extra")]
    [TestCase("Convert | length | Metre | global::System.Single | length=1 | 0")]
    public void CatalogRejectsQuantityLinesWithTheWrongColumnCount(string line)
    {
        ImmutableArray<Diagnostic> diagnostics = ParseCatalog(line);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.GetMessage()),
            Is.EqualTo(new[] { "Invalid units catalog: Expected 'id | alias | storage type | dimensions [| options]'." }));
    }

    [TestCase("9pressure | Pascal | global::System.Single | mass=1")]
    [TestCase("pressure | 9Pascal | global::System.Single | mass=1")]
    [TestCase("pressure | Pas-cal | global::System.Single | mass=1")]
    [TestCase(" | Pascal | global::System.Single | mass=1")]
    [TestCase("pressure |  | global::System.Single | mass=1")]
    [TestCase("pressure | Pascal |  | mass=1")]
    public void CatalogRejectsInvalidIdentifiersAndMissingStorageType(string line)
    {
        ImmutableArray<Diagnostic> diagnostics = ParseCatalog(line);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.GetMessage()),
            Is.EqualTo(new[]
            {
                "Invalid units catalog: Quantity IDs and aliases must be identifiers and a storage type is required."
            }));
    }

    [TestCase("mass=", "mass=")]
    [TestCase("=1", "=1")]
    [TestCase("mass=abc", "mass=abc")]
    [TestCase("mass=1=2", "mass=1=2")]
    [TestCase("1mass=1", "1mass=1")]
    [TestCase("mass=1,", "")]
    [TestCase("mass=1,,time=1", "")]
    [TestCase("length=-1.5", "length=-1.5")]
    [TestCase("length=0.5", "length=0.5")]
    [TestCase("length=1/2", "length=1/2")]
    public void CatalogRejectsInvalidDimensionEntries(string dimensions, string entry)
    {
        ImmutableArray<Diagnostic> diagnostics = ParseCatalog($"pressure | Pascal | global::System.Single | {dimensions}");

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.GetMessage()),
            Is.EqualTo(new[] { $"Invalid units catalog: Invalid dimension entry '{entry}'." }));
    }

    [Test]
    public void CatalogAcceptsSignedAndLargeIntegerExponents()
    {
        ImmutableArray<Diagnostic> diagnostics = ParseCatalog(
            "a | A | global::System.Single | length=+2,time=-3,mass=10");

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public void CatalogRejectsDuplicateAliasWithADifferentId()
    {
        ImmutableArray<Diagnostic> diagnostics = ParseCatalog(
            "length | Metre | global::System.Single | length=1\n" +
            "distance | Metre | global::System.Single | length=1");

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.GetMessage()),
            Is.EqualTo(new[] { "Invalid units catalog: Alias 'Metre' is declared more than once." }));
    }

    [Test]
    public void CatalogDoesNotCheckTheStorageType()
    {
        var compilation = GenerateAliases(
            CreateCompilation("internal static class C { internal static Metre Value; }"),
            "length | Metre | global::System.Singel | length=1",
            out ImmutableArray<Diagnostic> diagnostics);

        var errors = compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(diagnostics, Is.Empty);
            Assert.That(errors, Is.Not.Empty);
            Assert.That(errors.Select(error => error.Id), Has.None.EqualTo("QNT000"));
        });
    }

    [Test]
    public void CatalogWithOnlyInvalidLinesGeneratesNothing()
    {
        var compilation = GenerateAliases(
            CreateCompilation("internal static class C { }"),
            "broken\nalso | broken",
            out ImmutableArray<Diagnostic> diagnostics);

        Assert.Multiple(() =>
        {
            Assert.That(diagnostics, Has.Length.EqualTo(2));
            Assert.That(
                compilation.SyntaxTrees.Select(tree => tree.FilePath),
                Has.None.Contain("QuantityAliases"));
        });
    }

    [Test]
    public void EmptyCatalogGeneratesNothingAndReportsNothing()
    {
        var compilation = GenerateAliases(
            CreateCompilation("internal static class C { }"),
            string.Empty,
            out ImmutableArray<Diagnostic> diagnostics);

        Assert.Multiple(() =>
        {
            Assert.That(diagnostics, Is.Empty);
            Assert.That(compilation.SyntaxTrees, Has.Exactly(1).Items);
        });
    }

    [Test]
    public void CatalogErrorIsReportedOnTheLineThatCausedIt()
    {
        ImmutableArray<Diagnostic> diagnostics = ParseCatalog(
            "# header\n\nlength | Metre | global::System.Single | length=1\nbad line");

        var diagnostic = diagnostics.Single();
        var span = diagnostic.Location.GetLineSpan();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT000"));
            Assert.That(span.Path, Is.EqualTo("Test.magnitudo"));
            Assert.That(span.StartLinePosition, Is.EqualTo(new LinePosition(3, 0)));
            Assert.That(span.EndLinePosition, Is.EqualTo(new LinePosition(3, "bad line".Length)));
        });
    }

    [Test]
    public void SkippedCatalogLineRemovesItsAliasAndLeavesTheRest()
    {
        var compilation = GenerateAliases(
            CreateCompilation("""
                              internal static class C
                              {
                                  internal static Pascal Pressure;
                                  internal static Metre Distance;
                              }
                              """),
            "pressure | Pascal | global::System.Single | length=-1.5\n" +
            "length | Metre | global::System.Single | length=1",
            out ImmutableArray<Diagnostic> diagnostics);

        var errors = compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT000" }));
            Assert.That(errors.Select(error => error.Id), Is.EqualTo(new[] { "CS0246" }));
            Assert.That(errors.Single().GetMessage(), Does.Contain("Pascal"));
        });
    }

    [TestCase("convert | length | Inch | global::System.Single | 0 | 0",
        "Conversion scale must be a finite, nonzero number.")]
    [TestCase("convert | length | Inch | global::System.Single | abc | 0",
        "Conversion scale must be a finite, nonzero number.")]
    [TestCase("convert | length | Inch | global::System.Single | NaN | 0",
        "Conversion scale must be a finite, nonzero number.")]
    [TestCase("convert | length | Inch | global::System.Single | Infinity | 0",
        "Conversion scale must be a finite, nonzero number.")]
    [TestCase("convert | length | Inch | global::System.Single | 1 | abc",
        "Conversion offset must be a finite number.")]
    [TestCase("convert | length | Inch | global::System.Single | 1 | NaN",
        "Conversion offset must be a finite number.")]
    [TestCase("convert | length | Inch | global::System.Single | 1",
        "Expected 'convert | quantity id | unit name | storage type | scale | offset'.")]
    [TestCase("convert | length | 9Inch | global::System.Single | 1 | 0",
        "Conversion quantity IDs and unit names must be identifiers.")]
    [TestCase("convert | length | Inch |  | 1 | 0",
        "Conversion quantity IDs and unit names must be identifiers.")]
    public void CatalogRejectsInvalidConversionLines(string line, string message)
    {
        ImmutableArray<Diagnostic> diagnostics = ParseCatalog(
            "length | Metre | global::System.Single | length=1\n" + line);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.GetMessage()),
            Is.EqualTo(new[] { "Invalid units catalog: " + message }));
    }

    [Test]
    public void CatalogRejectsDuplicateConversionUnit()
    {
        ImmutableArray<Diagnostic> diagnostics = ParseCatalog(
            "length | Metre | global::System.Single | length=1\n" +
            "convert | length | Inch | global::System.Single | 0.0254 | 0\n" +
            "convert | length | Inch | global::System.Single | 0.0254 | 0");

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.GetMessage()),
            Is.EqualTo(new[] { "Invalid units catalog: Conversion unit 'Inch' is declared more than once." }));
    }

    [Test]
    public void ConversionToAnUnknownQuantityIsReportedOnItsLine()
    {
        ImmutableArray<Diagnostic> diagnostics = ParseCatalog(
            "length | Metre | global::System.Single | length=1\n" +
            "convert | nope | Inch | global::System.Single | 1 | 0");

        var diagnostic = diagnostics.Single();
        var span = diagnostic.Location.GetLineSpan();
        Assert.Multiple(() =>
        {
            Assert.That(
                diagnostic.GetMessage(),
                Is.EqualTo("Invalid units catalog: Conversion 'Inch' references unknown quantity 'nope'."));
            Assert.That(span.Path, Is.EqualTo("Test.magnitudo"));
            Assert.That(span.StartLinePosition.Line, Is.EqualTo(1));
        });
    }

    [Test]
    public void ConversionToAnUnknownQuantityIsNotGenerated()
    {
        var compilation = GenerateAliases(
            CreateCompilation("internal static class C { }"),
            "length | Metre | float | length=1\n" +
            "convert | nope | Inch | float | 0.0254 | 0\n" +
            "convert | length | Foot | float | 0.3048 | 0",
            out _);

        var source = GeneratedSource(compilation);
        Assert.Multiple(() =>
        {
            Assert.That(source, Does.Not.Contain("\"nope\""));
            Assert.That(source, Does.Not.Contain("Inch"));
            Assert.That(source, Does.Contain("Foot"));
        });
    }

    [Test]
    public void ConversionToASkippedQuantityPointsAtTheSkippedLine()
    {
        Assert.That(
            CatalogMessages("bad | Bad | float | length=1.5\nconvert | bad | Inch | float | 1 | 0"),
            Is.EqualTo(new[]
            {
                "Invalid units catalog: Invalid dimension entry 'length=1.5'.",
                "Invalid units catalog: Conversion 'Inch' references quantity 'bad', which is skipped because its line has an error."
            }));
    }

    [Test]
    public void DimensionTokenThatStartsWithADigitIsShownWhole()
    {
        Assert.That(
            CatalogMessages(DerivedBase + "\nx | X | float | 10"),
            Is.EqualTo(new[]
            {
                "Invalid units catalog: Invalid dimension expression '10': expected a quantity ID, '1', or '(' but found '10'."
            }));
    }

    [Test]
    public void ValidConversionLineProducesBothDirections()
    {
        var compilation = GenerateAliases(
            CreateCompilation("""
                              internal static class C
                              {
                                  internal static float Run() =>
                                      Magnitudo.Generated.UnitConversions.ToInch(
                                          Magnitudo.Generated.UnitConversions.FromInch(1f));
                              }
                              """),
            "length | Metre | float | length=1\nconvert | length | Inch | float | 0.0254 | 0",
            out ImmutableArray<Diagnostic> diagnostics);

        Assert.Multiple(() =>
        {
            Assert.That(diagnostics, Is.Empty);
            Assert.That(
                compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error),
                Is.Empty);
        });
    }

    [Test]
    public async Task DeclarationFromAProjectReferenceDoesNotCrashTheAnalyzer()
    {
        const string library = """
                               public static class Lib
                               {
                                   public static Kelvin Ambient;
                                   public static Kelvin[] History = new Kelvin[1];
                               }
                               """;

        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Pascal pressure)
                                  {
                                      Lib.Ambient = pressure;
                                      Pascal fromArray = Lib.History[0];
                                  }
                              }
                              """;

        var libraryCompilation = GenerateAliases(CreateCompilation(library, "Library"), Catalog, out _);

        // A compilation reference keeps the library's syntax trees, which the app compilation does not contain.
        ImmutableArray<Diagnostic> diagnostics = await Analyze(
            source,
            Catalog,
            libraryCompilation.ToMetadataReference());

        Assert.Multiple(() =>
        {
            Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Has.None.StartWith("AD"));
            Assert.That(
                diagnostics.Select(diagnostic => diagnostic.GetMessage()),
                Is.EqualTo(new[] { "Cannot assign 'length^-1 mass^1 time^-2' (Pascal) to 'unannotated scalar'" }));
        });
    }

    [Test]
    public async Task UserTypeNamedLikeAnAliasHasNoQuantity()
    {
        const string source = """
                              namespace App
                              {
                                  internal readonly struct Metre
                                  {
                                      public readonly float Value;
                                      public Metre(float value) => Value = value;
                                      public static Metre operator *(Metre a, Metre b) => new(a.Value * b.Value);
                                  }

                                  internal static class Geometry
                                  {
                                      internal static Metre Square(Metre side)
                                      {
                                          Metre area = side * side;
                                          return area;
                                      }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task IndexerResultThatIsNotTheAliasTypeHasNoQuantity()
    {
        const string source = """
                              using System.Collections.Generic;
                              using System.Linq;

                              internal static class Physics
                              {
                                  internal static void Run(ILookup<string, Metre> lookup, Dictionary<string, Metre> map)
                                  {
                                      var group = lookup["a"];
                                      IEnumerable<Metre> typed = lookup["a"];
                                      Metre valid = map["a"];
                                      Second wrong = map["a"];
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.GetMessage()),
            Is.EqualTo(new[] { "Cannot assign 'length' (Metre) to 'time' (Second)" }));
    }

    [Test]
    public async Task CompoundAssignmentIntoAnUnannotatedTargetIsQnt002()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Pascal pressure)
                                  {
                                      float total = 0f;
                                      total += pressure;
                                      total -= pressure;
                                      total *= pressure;
                                      total /= pressure;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.GetMessage()),
            Is.EqualTo(new[]
            {
                "Cannot assign 'length^-1 mass^1 time^-2' (Pascal) to 'unannotated scalar'",
                "Cannot assign 'length^-1 mass^1 time^-2' (Pascal) to 'unannotated scalar'",
                "Cannot assign 'length^-1 mass^1 time^-2' (Pascal) to 'unannotated scalar'",
                "Cannot assign 'length^1 mass^-1 time^2' to 'unannotated scalar'"
            }));
    }

    [Test]
    public async Task CompoundAssignmentIntoAnUnannotatedTargetAcceptsScalarsAndStrings()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Pascal pressure, Ratio ratio, float raw, Metre a, Metre b)
                                  {
                                      float total = 0f;
                                      total += 1f;
                                      total += raw;
                                      total *= ratio;
                                      total /= a / b;
                                      total *= 2f;
                                      string text = "";
                                      text += pressure;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task MessagesUseTheInvariantCulture()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static Kelvin Run(Pascal pressure) => pressure;
                              }
                              """;

        CultureInfo culture = CultureInfo.CurrentCulture;
        CultureInfo uiCulture = CultureInfo.CurrentUICulture;
        try
        {
            // sv-SE writes the minus sign as U+2212.
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = new CultureInfo("sv-SE");

            ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

            Assert.That(
                diagnostics.Single().GetMessage(),
                Is.EqualTo("Returned expression has quantity 'length^-1 mass^1 time^-2' (Pascal), but the method returns 'temperature' (Kelvin)"));
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = uiCulture;
        }
    }

    [Test]
    public void GeneratedConversionsCompileWithDocumentationChecks()
    {
        var compilation = GenerateAliases(
            CreateCompilation(
                "/// <summary>Documented.</summary>\npublic static class C { }",
                documentationMode: DocumentationMode.Diagnose),
            "temperature | Kelvin | float | temperature=1\nconvert | temperature | Celsius | float | 1 | 273.15",
            out ImmutableArray<Diagnostic> generatorDiagnostics);

        Assert.That(generatorDiagnostics, Is.Empty);
        Assert.That(
            compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning),
            Is.Empty);
    }

    [Test]
    public void ConversionsInTwoReferencedProjectsDoNotConflict()
    {
        const string catalog =
            "temperature | Kelvin | float | temperature=1\nconvert | temperature | Celsius | float | 1 | 273.15";

        var library = GenerateAliases(CreateCompilation("public static class Lib { }", "Library"), catalog, out _);
        var app = GenerateAliases(
            CreateCompilation(
                "internal static class C { internal static Kelvin Run() => Magnitudo.Generated.UnitConversions.FromCelsius(1f); }",
                "App",
                [library.ToMetadataReference()]),
            catalog,
            out _);

        Assert.That(
            app.GetDiagnostics().Where(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning),
            Is.Empty);
    }

    [Test]
    public void GeneratedSourceUsesLineFeedsAndNeutralWording()
    {
        var compilation = GenerateAliases(
            CreateCompilation("internal static class C { }"),
            "length | Metre | float | length=1\nconvert | length | Inch | float | 0.0254 | 0",
            out _);

        string generated = GeneratedSource(compilation);
        Assert.Multiple(() =>
        {
            Assert.That(generated, Does.Not.Contain("\r"));
            Assert.That(generated, Does.Contain("the catalog's canonical units"));
            Assert.That(generated, Does.Not.Contain("solver"));
        });
    }

    [TestCase("count | Count | int | count=1\nconvert | count | Dozen | int | 12 | 0",
        "Conversion 'Dozen' needs a float, double, or decimal storage type, not 'int'.")]
    [TestCase("count | Count | int | count=1\nconvert | count | Dozen | float? | 12 | 0",
        "Conversion 'Dozen' needs a float, double, or decimal storage type, not 'float?'.")]
    [TestCase("length | Metre | float | length=1\nconvert | length | Big | float | 1e39 | 0",
        "Conversion scale is outside the range of 'float'.")]
    [TestCase("length | Metre | float | length=1\nconvert | length | Tiny | float | 1e-50 | 0",
        "Conversion scale rounds to zero in 'float'.")]
    [TestCase("length | Metre | float | length=1\nconvert | length | Far | float | 1 | 1e39",
        "Conversion offset is outside the range of 'float'.")]
    [TestCase("length | Metre | decimal | length=1\nconvert | length | Big | decimal | 1e30 | 0",
        "Conversion scale is outside the range of 'decimal'.")]
    [TestCase("length | Metre | decimal | length=1\nconvert | length | Tiny | decimal | 1e-30 | 0",
        "Conversion scale rounds to zero in 'decimal'.")]
    [TestCase("length | Metre | decimal | length=1\nconvert | length | Far | System.Decimal | 1 | -1e30",
        "Conversion offset is outside the range of 'System.Decimal'.")]
    public void CatalogRejectsConversionsThatDoNotFitTheirStorage(string catalog, string message)
    {
        ImmutableArray<Diagnostic> diagnostics = ParseCatalog(catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.GetMessage()),
            Is.EqualTo(new[] { "Invalid units catalog: " + message }));
    }

    [Test]
    public void ConversionsInDoubleAndDecimalStorageCompile()
    {
        var compilation = GenerateAliases(
            CreateCompilation("internal static class C { }"),
            "length | Metre | double | length=1\n" +
            "convert | length | Inch | double | 0.0254 | 0\n" +
            "convert | length | Mile | System.Decimal | 1609.344 | 0\n" +
            "convert | length | Micro | decimal | 1e-6 | 1e-3\n" +
            "convert | length | Parsec | System.Single | 3.0857e16 | 0",
            out ImmutableArray<Diagnostic> diagnostics);

        Assert.Multiple(() =>
        {
            Assert.That(diagnostics, Is.Empty);
            Assert.That(
                compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error),
                Is.Empty);
        });
    }

    [TestCase("var")]
    [TestCase("dynamic")]
    [TestCase("nint")]
    [TestCase("nuint")]
    [TestCase("_")]
    [TestCase("class")]
    [TestCase("float")]
    public void CatalogRejectsKeywordAliasNames(string alias)
    {
        ImmutableArray<Diagnostic> diagnostics = ParseCatalog($"length | {alias} | float | length=1");

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.GetMessage()),
            Is.EqualTo(new[] { $"Invalid units catalog: Alias '{alias}' is a C# keyword." }));
    }

    [Test]
    public void CatalogWithOnlyConversionsReportsTheUnknownQuantity()
    {
        var compilation = GenerateAliases(
            CreateCompilation("internal static class C { }"),
            "convert | length | Inch | float | 0.0254 | 0",
            out ImmutableArray<Diagnostic> diagnostics);

        Assert.Multiple(() =>
        {
            Assert.That(
                diagnostics.Select(diagnostic => diagnostic.GetMessage()),
                Is.EqualTo(new[]
                {
                    "Invalid units catalog: Conversion 'Inch' references unknown quantity 'length'."
                }));
            Assert.That(GeneratedSource(compilation), Is.Empty);
        });
    }

    private const string ConversionCatalog =
        "temperature | Kelvin | float | temperature=1\n" +
        "pressure | Pascal | float | mass=1,length=-1,time=-2\n" +
        "convert | temperature | Celsius | float | 1 | 273.15";

    private static IEnumerable<Diagnostic> WarningsAndErrors(Compilation compilation)
    {
        return compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning);
    }

    [Test]
    public async Task PublicHostInANamespaceIsCheckedByTheAnalyzer()
    {
        const string source = """
                              namespace Numos.Units;

                              [Magnitudo.UnitConversions]
                              public static partial class Temperatures;

                              internal static class Use
                              {
                                  internal static Kelvin Good() => Temperatures.FromCelsius(20f);
                                  internal static Pascal Bad() => Temperatures.FromCelsius(20f);
                                  internal static float BadArgument(Pascal pressure) => Temperatures.ToCelsius(pressure);
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, ConversionCatalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.Id),
            Is.EquivalentTo(new[] { "QNT004", "QNT003" }));
    }

    [Test]
    public void PublicHostBuildsCleanWithDocumentationChecks()
    {
        var compilation = GenerateAliases(
            CreateCompilation(
                """
                namespace Numos.Units;

                /// <summary>Host.</summary>
                [Magnitudo.UnitConversions]
                public static partial class Temperatures;
                """,
                documentationMode: DocumentationMode.Diagnose),
            ConversionCatalog,
            out ImmutableArray<Diagnostic> generatorDiagnostics);

        Assert.Multiple(() =>
        {
            Assert.That(generatorDiagnostics, Is.Empty);
            Assert.That(WarningsAndErrors(compilation), Is.Empty);
            Assert.That(
                compilation.GetTypeByMetadataName("Numos.Units.Temperatures")!.DeclaredAccessibility,
                Is.EqualTo(Accessibility.Public));
        });
    }

    [Test]
    public void HostWithoutAModifierIsInternal()
    {
        var compilation = GenerateAliases(
            CreateCompilation("[Magnitudo.UnitConversions]\nstatic partial class Temperatures;"),
            ConversionCatalog,
            out ImmutableArray<Diagnostic> generatorDiagnostics);

        Assert.Multiple(() =>
        {
            Assert.That(generatorDiagnostics, Is.Empty);
            Assert.That(WarningsAndErrors(compilation), Is.Empty);
            Assert.That(
                compilation.GetTypeByMetadataName("Temperatures")!.DeclaredAccessibility,
                Is.EqualTo(Accessibility.Internal));
        });
    }

    [Test]
    public void HostInTheGlobalNamespaceReceivesConversions()
    {
        var compilation = GenerateAliases(
            CreateCompilation("""
                              [Magnitudo.UnitConversions]
                              public static partial class Temperatures;

                              internal static class Use
                              {
                                  internal static Kelvin Run() => Temperatures.FromCelsius(1f);
                              }
                              """),
            ConversionCatalog,
            out ImmutableArray<Diagnostic> generatorDiagnostics);

        Assert.Multiple(() =>
        {
            Assert.That(generatorDiagnostics, Is.Empty);
            Assert.That(WarningsAndErrors(compilation), Is.Empty);
            Assert.That(
                compilation.SyntaxTrees.Single(tree => tree.FilePath.Contains("Magnitudo.UnitConversions.Temperatures"))
                    .ToString(),
                Does.Not.Contain("namespace"));
        });
    }

    [Test]
    public void DefaultClassIsSkippedWhenAHostExists()
    {
        var withHost = GenerateAliases(
            CreateCompilation("[Magnitudo.UnitConversions]\nstatic partial class Temperatures;"),
            ConversionCatalog,
            out _);
        var withoutHost = GenerateAliases(CreateCompilation("static class C { }"), ConversionCatalog, out _);

        Assert.Multiple(() =>
        {
            Assert.That(withHost.GetTypeByMetadataName("Magnitudo.Generated.UnitConversions"), Is.Null);
            Assert.That(withoutHost.GetTypeByMetadataName("Magnitudo.Generated.UnitConversions"), Is.Not.Null);
        });
    }

    [TestCase("[Magnitudo.UnitConversions]\npartial class Temperatures { }", "Temperatures")]
    [TestCase("[Magnitudo.UnitConversions]\nstatic class Temperatures { }", "Temperatures")]
    [TestCase("[Magnitudo.UnitConversions]\nstatic partial class Temperatures<T> { }", "Temperatures")]
    [TestCase("static partial class Outer\n{\n    [Magnitudo.UnitConversions]\n    static partial class Temperatures { }\n}",
        "Temperatures")]
    public void InvalidHostReportsQnt005(string source, string identifier)
    {
        var compilation = GenerateAliases(
            CreateCompilation(source),
            ConversionCatalog,
            out ImmutableArray<Diagnostic> diagnostics);

        Assert.Multiple(() =>
        {
            Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT005" }));
            Assert.That(SpanText(diagnostics.Single()), Is.EqualTo(identifier));
            Assert.That(diagnostics.Single().Severity, Is.EqualTo(DiagnosticSeverity.Error));
            Assert.That(
                compilation.SyntaxTrees.Where(tree => tree.FilePath.Contains("Magnitudo.UnitConversions.")),
                Is.Empty);
            Assert.That(compilation.GetTypeByMetadataName("Magnitudo.Generated.UnitConversions"), Is.Null);
        });
    }

    [Test]
    public void LibraryHostWithInternalsVisibleToDoesNotClashWithTheApp()
    {
        const string library = """
                               [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("App")]

                               [Magnitudo.UnitConversions]
                               public static partial class Temperatures;
                               """;

        var libraryCompilation = GenerateAliases(CreateCompilation(library, "Library"), ConversionCatalog, out _);
        var app = GenerateAliases(
            CreateCompilation(
                "internal static class C { internal static Kelvin Run() => Temperatures.FromCelsius(1f); }",
                "App",
                [libraryCompilation.ToMetadataReference()]),
            ConversionCatalog,
            out ImmutableArray<Diagnostic> diagnostics);

        Assert.Multiple(() =>
        {
            Assert.That(diagnostics, Is.Empty);
            Assert.That(WarningsAndErrors(app), Is.Empty);
        });
    }

    [Test]
    public async Task AppChecksQuantitiesOfALibraryHostFromMetadata()
    {
        MetadataReference library = CompileLibrary(
            "[Magnitudo.UnitConversions]\npublic static partial class Temperatures;",
            ConversionCatalog);

        ImmutableArray<Diagnostic> diagnostics = await Analyze(
            "internal static class C { internal static Pascal Run() => Temperatures.FromCelsius(1f); }",
            ConversionCatalog,
            library);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT004" }));
    }

    [Test]
    public void PartialHostWithTwoDeclarationsIsGeneratedOnce()
    {
        var compilation = GenerateAliases(
            CreateCompilation("""
                              [Magnitudo.UnitConversions]
                              public static partial class Temperatures;

                              public static partial class Temperatures
                              {
                                  public static float Extra() => 1f;
                              }
                              """),
            ConversionCatalog,
            out ImmutableArray<Diagnostic> diagnostics);

        Assert.Multiple(() =>
        {
            Assert.That(diagnostics, Is.Empty);
            Assert.That(WarningsAndErrors(compilation), Is.Empty);
            Assert.That(
                compilation.SyntaxTrees.Count(tree => tree.FilePath.Contains("Magnitudo.UnitConversions.")),
                Is.EqualTo(1));
        });
    }

    [Test]
    public async Task VectorTypeArgumentCarriesTheLaneQuantity()
    {
        const string source = """
                              using System.Numerics;
                              using System.Runtime.Intrinsics;

                              internal static class Lanes
                              {
                                  internal static Vector<float> Sum(Vector<Pascal> p, Vector<Kelvin> t) => p + t;

                                  internal static Vector128<Pascal> Sum128(Vector128<Pascal> p, Vector128<Kelvin> t) => p - t;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.Multiple(() =>
        {
            Assert.That(
                diagnostics.Select(diagnostic => diagnostic.Id),
                Is.EquivalentTo(new[] { "QNT001", "QNT001" }));
            Assert.That(
                diagnostics.Select(diagnostic => diagnostic.GetMessage()),
                Does.Contain("Operator '+' cannot combine 'length^-1 mass^1 time^-2' (Pascal) and 'temperature' (Kelvin)"));
        });
    }

    [Test]
    public async Task VectorArithmeticDerivesLaneQuantities()
    {
        const string source = """
                              using System.Numerics;

                              internal static class Lanes
                              {
                                  internal static Vector<Pascal> Pressure(
                                      Vector<Mole> moles, Vector<Kelvin> temperature, PascalPerMoleKelvin factor)
                                  {
                                      Vector<Pascal> valid = moles * temperature * new Vector<float>(factor);
                                      Vector<Pascal> wrong = moles * temperature;
                                      return valid;
                                  }

                                  internal static Vector<Metre> Negated(Vector<Metre> d) => -d;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single();
        Assert.That(
            diagnostic.GetMessage(),
            Is.EqualTo("Cannot assign 'amount^1 temperature^1' to 'length^-1 mass^1 time^-2' (Pascal)"));
    }

    [Test]
    public async Task TypedArrayAndSpanLoadsKeepTheElementQuantity()
    {
        const string source = """
                              using System;
                              using System.Numerics;
                              using System.Runtime.InteropServices;
                              using System.Runtime.Intrinsics;

                              internal static class Lanes
                              {
                                  internal static void Load(Pascal[] p, Kelvin[] t, ReadOnlySpan<Kelvin> span, int i)
                                  {
                                      _ = new Vector<float>(p) + new Vector<float>(t);
                                      Vector<Kelvin> fromIndex = new Vector<float>(p, i);
                                      Vector<Pascal> fromSpan = new Vector<float>(span);
                                      Vector<Kelvin> fromRef = Vector.LoadUnsafe(ref p[i]);
                                      Vector<Kelvin> fromBase =
                                          Vector.LoadUnsafe(ref MemoryMarshal.GetArrayDataReference(p), (nuint)i);
                                      Vector128<Pascal> fromCreate = Vector128.Create(span);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.Id),
            Is.EquivalentTo(new[] { "QNT001", "QNT002", "QNT002", "QNT002", "QNT002", "QNT002" }));
    }

    [Test]
    public async Task TypedArrayLoadsWithMatchingQuantitiesPass()
    {
        const string source = """
                              using System.Numerics;
                              using System.Runtime.InteropServices;

                              internal static class Lanes
                              {
                                  internal static Vector<Pascal> Load(Pascal[] a, Pascal[] b, int i)
                                  {
                                      Vector<Pascal> fromRef = Vector.LoadUnsafe(ref a[i]);
                                      Vector<Pascal> fromBase =
                                          Vector.LoadUnsafe(ref MemoryMarshal.GetArrayDataReference(b), (nuint)i);
                                      Vector<Pascal> fromCast = MemoryMarshal.Cast<Pascal, Vector<Pascal>>(a)[0];
                                      return new Vector<float>(a, i) + new Vector<float>(b, i) + fromRef + fromBase + fromCast;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task BroadcastLiteralsAdoptTheLaneQuantity()
    {
        const string source = """
                              using System.Numerics;

                              internal static class Lanes
                              {
                                  internal static Vector<Pascal> Clamp(Vector<Pascal> p)
                                  {
                                      Vector<float> zero = Vector<float>.Zero;
                                      Vector<float> half = new Vector<float>(0.5f);
                                      Vector<Pascal> scaled = p * new Vector<float>(0.5f) + Vector<float>.One;
                                      Vector<Pascal> shifted = Vector<float>.Zero + p - new Vector<float>(1f);
                                      Vector<Pascal> floor = Vector.Max(p, Vector<float>.Zero);
                                      Vector<int> positive = Vector.GreaterThan(p, zero) & Vector.LessThan(p, half);
                                      Vector<Pascal> selected = Vector.ConditionalSelect(positive, zero, p);
                                      Vector<Pascal> inverse = Vector<float>.One / (Vector<float>.One / p);
                                      return scaled + shifted + floor + selected + inverse;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task BroadcastOfAScalarQuantityKeepsIt()
    {
        const string source = """
                              using System.Numerics;

                              internal static class Lanes
                              {
                                  internal static void Broadcast(Pascal pressure, float raw)
                                  {
                                      Vector<Pascal> valid = new Vector<float>(pressure);
                                      Vector<Kelvin> wrong = new Vector<float>(pressure);
                                      Vector<Kelvin> claimed = new Vector<float>(raw);
                                      var inferred = new Vector<float>(pressure);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(SpanText),
            Is.EquivalentTo(new[] { "new Vector<float>(pressure)" }));
    }

    [Test]
    public async Task VectorHelpersCheckTheirOperands()
    {
        const string source = """
                              using System.Numerics;

                              internal static class Lanes
                              {
                                  internal static void Helpers(
                                      Vector<Pascal> p, Vector<Kelvin> t, Vector<Metre> d, Vector<Second> s, Vector<int> mask)
                                  {
                                      _ = Vector.Min(p, t);
                                      _ = Vector.ConditionalSelect(mask, p, t);
                                      _ = Vector.LessThan(p, t);
                                      _ = Vector.FusedMultiplyAdd(d, d, s);
                                      Vector<Metre> fma = Vector.FusedMultiplyAdd(d, new Vector<float>(2f), d);
                                      Vector<Metre> abs = Vector.Abs(d);
                                      Vector<Second> wrongAbs = Vector.Abs(d);
                                      Vector<Metre> copied = Vector.CopySign(d, s);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.Multiple(() =>
        {
            Assert.That(
                diagnostics.Select(diagnostic => diagnostic.Id),
                Is.EquivalentTo(new[] { "QNT003", "QNT003", "QNT003", "QNT003", "QNT002" }));
            Assert.That(
                diagnostics.Select(diagnostic => diagnostic.GetMessage()),
                Does.Contain(
                    "Argument has quantity 'temperature' (Kelvin), but parameter 'right' requires 'length^-1 mass^1 time^-2' (Pascal)"));
        });
    }

    [Test]
    public async Task ReductionsAndLaneAccessUseTheLaneQuantity()
    {
        const string source = """
                              using System.Numerics;

                              internal static class Lanes
                              {
                                  internal static void Reduce(Vector<Metre> d, Vector<Second> s, Vector<Metre>[] batches)
                                  {
                                      Metre total = Vector.Sum(d);
                                      Metre first = d[0];
                                      Metre combined = (d + d)[1];
                                      Second wrong = d[0];
                                      Second dot = Vector.Dot(d, s);
                                      Vector<Second> element = batches[0];
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(SpanText),
            Is.EquivalentTo(new[] { "d[0]", "Vector.Dot(d, s)", "batches[0]" }));
    }

    [Test]
    public async Task MaskingKeepsTheValueQuantity()
    {
        const string source = """
                              using System.Numerics;

                              internal static class Lanes
                              {
                                  internal static void Mask(Vector<Pascal> p, Vector<int> keep)
                                  {
                                      Vector<float> bits = Vector.AsVectorSingle(keep);
                                      Vector<Pascal> masked = Vector.BitwiseAnd(p, bits);
                                      Vector<Pascal> cleared = Vector.AndNot(p, bits);
                                      Vector<Pascal> operatorMasked = p & bits;
                                      Vector<Kelvin> wrong = Vector.BitwiseAnd(p, bits);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(SpanText),
            Is.EquivalentTo(new[] { "Vector.BitwiseAnd(p, bits)" }));
    }

    [Test]
    public async Task StoresCheckTheDestinationElementQuantity()
    {
        const string source = """
                              using System;
                              using System.Numerics;

                              internal static class Lanes
                              {
                                  internal static void Store(
                                      Vector<Pascal> p, Pascal[] pressures, Kelvin[] temperatures, float[] raw, Span<Kelvin> span)
                                  {
                                      p.CopyTo(pressures, 0);
                                      Vector.StoreUnsafe(p, ref pressures[0]);
                                      p.CopyTo(temperatures);
                                      p.CopyTo(span);
                                      p.StoreUnsafe(ref temperatures[0], 4);
                                      p.CopyTo(raw);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.Multiple(() =>
        {
            Assert.That(
                diagnostics.Select(SpanText),
                Is.EquivalentTo(new[]
                {
                    "p.CopyTo(temperatures)", "p.CopyTo(span)", "p.StoreUnsafe(ref temperatures[0], 4)", "p.CopyTo(raw)"
                }));
            Assert.That(
                diagnostics.Single(diagnostic => SpanText(diagnostic) == "p.CopyTo(raw)").GetMessage(),
                Is.EqualTo("Cannot assign 'length^-1 mass^1 time^-2' (Pascal) to 'unannotated scalar'"));
        });
    }

    [Test]
    public async Task UnannotatedVectorTargetsCannotHoldAQuantity()
    {
        const string source = """
                              using System.Numerics;

                              internal static class Lanes
                              {
                                  internal static void Drop(Vector<Pascal> p, Vector<Pascal> q)
                                  {
                                      Vector<float> raw = p;
                                      Vector<float> ratio = p / q;
                                      Vector<float> total = Vector<float>.Zero;
                                      total += p;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(SpanText),
            Is.EquivalentTo(new[] { "p", "total += p" }));
    }

    [Test]
    public async Task UnannotatedVectorCodeHasNoDiagnostics()
    {
        const string source = """
                              using System.Numerics;

                              internal static class Lanes
                              {
                                  internal static Vector<float> Kernel(float[] a, float[] b, float scale, int i)
                                  {
                                      var x = new Vector<float>(a, i);
                                      Vector<float> y = new Vector<float>(b, i) * new Vector<float>(scale);
                                      Vector<int> mask = Vector.GreaterThan(x, y);
                                      Vector<float> z = Vector.ConditionalSelect(mask, x, y) + Vector<float>.One;
                                      z.CopyTo(a, i);
                                      return Vector.SquareRoot(z * z) - Vector.Min(x, y);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task CatalogAliasForAVectorTypeKeepsWorking()
    {
        const string source = """
                              using System.Numerics;

                              internal static class Lanes
                              {
                                  internal static void Read(PascalVector[] batches, Kelvin[] temperatures)
                                  {
                                      PascalVector valid = batches[0];
                                      Vector<Kelvin> wrong = batches[0];
                                      PascalVector loaded = new Vector<float>(temperatures);
                                  }
                              }
                              """;

        string catalog = Catalog +
                         Environment.NewLine +
                         "pressureVector | PascalVector | global::System.Numerics.Vector<float> | mass=1,length=-1,time=-2";

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, catalog);

        Assert.That(
            diagnostics.Select(SpanText),
            Is.EquivalentTo(new[] { "batches[0]", "new Vector<float>(temperatures)" }));
    }

    [Test]
    public async Task QuantityAttributeOnVectorApiCrossesAssemblies()
    {
        const string library = """
                               using System.Numerics;
                               using Magnitudo;

                               public static class Lib
                               {
                                   [return: Quantity("pressure")]
                                   public static Vector<float> Read() => default;

                                   public static void Write([Quantity("temperature")] Vector<float> value) { }
                               }
                               """;

        const string source = """
                              using System.Numerics;

                              internal static class Physics
                              {
                                  internal static void Run(Vector<Pascal> pressure, Vector<Kelvin> temperature)
                                  {
                                      Lib.Write(temperature);
                                      Lib.Write(pressure);
                                      _ = Lib.Read() + temperature;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(
            source,
            Catalog,
            CompileLibrary(library, Catalog));

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.Id),
            Is.EquivalentTo(new[] { "QNT003", "QNT001" }));
    }

    [Test]
    public async Task WidenChecksItsOutTargetsAgainstTheSource()
    {
        const string source = """
                              using System.Numerics;

                              internal static class Lanes
                              {
                                  internal static void Widen(Vector<Pascal> p, Vector<float> raw)
                                  {
                                      Vector.Widen(p, out Vector<Pascal64> low, out Vector<Pascal64> high);
                                      Vector.Widen(p, out Vector<Kelvin64> wrongLow, out Vector<Pascal64> rightHigh);
                                      Vector.Widen(p, out Vector<double> rawLow, out _);
                                      Vector.Widen(raw, out Vector<Kelvin64> claimedLow, out Vector<Kelvin64> claimedHigh);
                                  }
                              }
                              """;

        string catalog = Catalog +
                         Environment.NewLine +
                         "pressure64 | Pascal64 | global::System.Double | mass=1,length=-1,time=-2" +
                         Environment.NewLine +
                         "temperature64 | Kelvin64 | global::System.Double | temperature=1";

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, catalog);

        Assert.Multiple(() =>
        {
            Assert.That(
                diagnostics.Select(SpanText),
                Is.EquivalentTo(new[] { "Vector<Kelvin64> wrongLow", "Vector<double> rawLow" }));
            Assert.That(
                diagnostics.Select(diagnostic => diagnostic.GetMessage()),
                Is.EquivalentTo(new[]
                {
                    "Cannot assign 'length^-1 mass^1 time^-2' (Pascal, Pascal64) to 'temperature' (Kelvin, Kelvin64)",
                    "Cannot assign 'length^-1 mass^1 time^-2' (Pascal, Pascal64) to 'unannotated scalar'"
                }));
        });
    }

    [Test]
    public async Task VectorOperandsDoNotDependOnParameterNames()
    {
        // A local copy of Vector128 with renamed parameters takes the place of the BCL class (CS0436). The rules must
        // still find the condition, the sign source, the index, and the offset by position and type.
        const string source = """
                              using System.Runtime.Intrinsics;

                              namespace System.Runtime.Intrinsics
                              {
                                  internal static class Vector128
                                  {
                                      public static Vector128<T> ConditionalSelect<T>(
                                          Vector128<T> selector, Vector128<T> whenTrue, Vector128<T> whenFalse) => whenTrue;

                                      public static Vector128<T> CopySign<T>(Vector128<T> magnitude, Vector128<T> signSource) =>
                                          magnitude;

                                      public static T GetElement<T>(Vector128<T> lanes, int position) => default!;

                                      public static Vector128<T> LoadUnsafe<T>(ref T origin, nuint at) => default;

                                      public static Vector128<T> Min<T>(Vector128<T> first, Vector128<T> second) => first;

                                      public static int OnlyInTheLocalCopy() => 0;
                                  }
                              }

                              internal static class Lanes
                              {
                                  internal static void Run(Vector128<Pascal> p, Vector128<Kelvin> t, Pascal[] pressures)
                                  {
                                      _ = Vector128.OnlyInTheLocalCopy();
                                      Vector128<Pascal> selected = Vector128.ConditionalSelect(t, p, p);
                                      _ = Vector128.ConditionalSelect(t, p, t);
                                      Vector128<Pascal> signed = Vector128.CopySign(p, t);
                                      Pascal element = Vector128.GetElement(p, 3);
                                      Kelvin wrongElement = Vector128.GetElement(p, 3);
                                      Vector128<Kelvin> wrongLoad = Vector128.LoadUnsafe(ref pressures[0], 4);
                                      _ = Vector128.Min(p, t);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.Id + " " + SpanText(diagnostic)),
            Is.EquivalentTo(new[]
            {
                "QNT003 t",
                "QNT002 Vector128.GetElement(p, 3)",
                "QNT002 Vector128.LoadUnsafe(ref pressures[0], 4)",
                "QNT003 t"
            }));
    }

    [Test]
    public async Task IntegerLaneIndexesAreNotOperands()
    {
        const string source = """
                              using System.Numerics;
                              using System.Runtime.Intrinsics;

                              internal static class Lanes
                              {
                                  internal static void Run(Vector128<Cells> cells, Ticks[] ticks, Cells[] counts, Ticks at)
                                  {
                                      Cells element = Vector128.GetElement(cells, at);
                                      Vector<Cells> loaded = new Vector<int>(counts, at);
                                      Vector<Ticks> wrongLoad = new Vector<int>(counts, at);
                                      _ = Vector128.Create(element, element, element, ticks[0]);
                                  }
                              }
                              """;

        const string catalog = """
                               cells | Cells | global::System.Int32 | cell=1
                               ticks | Ticks | global::System.Int32 | tick=1
                               """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, catalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.Id + " " + SpanText(diagnostic)),
            Is.EquivalentTo(new[] { "QNT002 new Vector<int>(counts, at)", "QNT003 ticks[0]" }));
    }

    [Test]
    public async Task HardwareIntrinsicsAreUnknown()
    {
        const string source = """
                              using System.Runtime.Intrinsics;
                              using System.Runtime.Intrinsics.X86;

                              internal static class Lanes
                              {
                                  internal static void Run(Vector256<Pascal> p, Vector256<Kelvin> t)
                                  {
                                      Vector256<Kelvin> sum = Avx.Add(p, t);
                                      Vector256<Pascal> product = Avx.Multiply(p, t);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task SquareRootHalvesEvenExponents()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(Metre d, Second t, Ratio r)
                                  {
                                      Metre side = MathF.Sqrt(d * d);
                                      Metre side64 = (float)Math.Sqrt(d * d);
                                      Second wrong = MathF.Sqrt(d * d);
                                      float raw = MathF.Sqrt(d * d);
                                      Metre perSecond = MathF.Sqrt(d * d / (t * t)) * t;
                                      Ratio ratio = MathF.Sqrt(r);
                                      float aspect = MathF.Sqrt(r);
                                      Metre diagonal = d * MathF.Sqrt(2f);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.Multiple(() =>
        {
            Assert.That(
                diagnostics.Select(SpanText),
                Is.EquivalentTo(new[] { "MathF.Sqrt(d * d)", "MathF.Sqrt(d * d)" }));
            Assert.That(
                diagnostics.Select(diagnostic => diagnostic.GetMessage()),
                Is.EquivalentTo(new[]
                {
                    "Cannot assign 'length' (Metre) to 'time' (Second)",
                    "Cannot assign 'length' (Metre) to 'unannotated scalar'"
                }));
        });
    }

    [Test]
    public async Task SquareRootOfAnOddExponentIsUnknown()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(Metre d)
                                  {
                                      Second claimed = MathF.Sqrt(d);
                                      float raw = MathF.Sqrt(d * d * d);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [TestCase("MathF.Cbrt(d * d)")]
    [TestCase("float.RootN(d * d, 3)")]
    [TestCase("float.RootN(d * d * d, 0)")]
    [TestCase("MathF.ReciprocalSqrtEstimate(d * d)")]
    public async Task OtherRootsStayUnknown(string expression)
    {
        string source = $$"""
                          using System;

                          internal static class Physics
                          {
                              internal static void Run(Metre d)
                              {
                                  Second claimed = {{expression}};
                                  float raw = {{expression}};
                              }
                          }
                          """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task VectorSquareRootHalvesEvenExponents()
    {
        const string source = """
                              using System.Numerics;
                              using System.Runtime.Intrinsics;

                              internal static class Lanes
                              {
                                  internal static void Run(Vector<Metre> d, Vector128<Metre> d128)
                                  {
                                      Vector<Metre> side = Vector.SquareRoot(d * d);
                                      Vector<Second> wrong = Vector.SquareRoot(d * d);
                                      Vector128<Metre> side128 = Vector128.Sqrt(d128 * d128);
                                      Vector128<Second> wrong128 = Vector128.Sqrt(d128 * d128);
                                      Vector<Second> odd = Vector.SquareRoot(d);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(SpanText),
            Is.EquivalentTo(new[] { "Vector.SquareRoot(d * d)", "Vector128.Sqrt(d128 * d128)" }));
    }

    [Test]
    public async Task TranscendentalOfDimensionlessRatioPasses()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(Metre d, Ratio r)
                                  {
                                      Ratio a = MathF.Exp(d / d);
                                      Ratio b = MathF.Log(r);
                                      Ratio c = (float)Math.Cos(r);
                                      Ratio e = MathF.Exp(-r * 2f);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task TranscendentalOfALengthReportsQnt006()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(Metre d)
                                  {
                                      Ratio a = MathF.Exp(d);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Has.Length.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(diagnostics[0].Id, Is.EqualTo("QNT006"));
            Assert.That(SpanText(diagnostics[0]), Is.EqualTo("d"));
            Assert.That(
                diagnostics[0].GetMessage(),
                Is.EqualTo("Argument of 'MathF.Exp' has quantity 'length' (Metre), but it must be dimensionless"));
        });
    }

    [Test]
    public async Task ArrheniusFactorWithoutTheGasConstantReportsQnt006()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(Pascal activation, PascalPerMoleKelvin gasConstant, Kelvin t, Mole n)
                                  {
                                      Ratio ok = MathF.Exp(-activation / (gasConstant * t * n));
                                      Ratio bad = MathF.Exp(-activation / (gasConstant * t));
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EquivalentTo(new[] { "QNT006" }));
    }

    [Test]
    public async Task TwoArgumentLogChecksBothArguments()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(Metre d, Second t, Ratio r)
                                  {
                                      Ratio fine = (float)Math.Log(r, 2.0);
                                      Ratio both = (float)Math.Log(d, t);
                                      Ratio literal = (float)Math.Log(r, 10.0);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.Multiple(() =>
        {
            Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.All.EqualTo("QNT006"));
            Assert.That(diagnostics.Select(SpanText), Is.EquivalentTo(new[] { "d", "t" }));
        });
    }

    [Test]
    public async Task TranscendentalOfALiteralIsALiteral()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run()
                                  {
                                      Metre m = 2f * MathF.Cos(0.5f);
                                      Metre n = MathF.Cos(0.5f);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task TranscendentalOfAnUnknownIsDimensionless()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(Metre length, float raw)
                                  {
                                      Metre bad = MathF.Sin(raw);
                                      Metre good = length * MathF.Sin(raw);
                                      Metre wrong = length * MathF.Sin(length);
                                      Kelvin t = MathF.Exp(raw);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.Multiple(() =>
        {
            Assert.That(
                diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
                Is.EquivalentTo(new[]
                {
                    "QNT002 MathF.Sin(raw)",
                    "QNT006 length",
                    "QNT002 MathF.Exp(raw)"
                }));
            Assert.That(
                diagnostics.Single(diagnostic => SpanText(diagnostic) == "MathF.Sin(raw)").GetMessage(),
                Is.EqualTo("Cannot assign 'dimensionless' (Ratio) to 'length' (Metre)"));
        });
    }

    [Test]
    public async Task GenericMathStaticsOnFloatAndDoubleAreChecked()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(Metre d, Ratio r)
                                  {
                                      Ratio a = float.Exp(d);
                                      Ratio b = double.Log10(d) > 0 ? r : r;
                                      Ratio c = float.Sin(r);
                                      var pair = Math.SinCos(d);
                                      Ratio e = MathF.Exp(r);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.Multiple(() =>
        {
            Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.All.EqualTo("QNT006"));
            Assert.That(diagnostics.Select(SpanText), Is.EquivalentTo(new[] { "d", "d", "d" }));
            Assert.That(diagnostics.Select(diagnostic => diagnostic.GetMessage()), Does.Contain(
                "Argument of 'Single.Exp' has quantity 'length' (Metre), but it must be dimensionless"));
        });
    }

    private const string MathCatalog = """
                                       length | Metre | global::System.Single | length=1
                                       time | Second | global::System.Single | time=1
                                       area | SquareMetre | global::System.Single | length=2
                                       volume | CubicMetre | global::System.Single | length=3
                                       ratio | Ratio | global::System.Single | 1
                                       """;

    private static string[] Described(ImmutableArray<Diagnostic> diagnostics)
    {
        return diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}").ToArray();
    }

    [Test]
    public async Task PowWithAnIntegerConstantMultipliesTheExponents()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(Metre d, SquareMetre a)
                                  {
                                      SquareMetre ok = MathF.Pow(d, 2f);
                                      SquareMetre ok64 = (float)Math.Pow(d, 2);
                                      SquareMetre okFloat = float.Pow(d, 2.0f);
                                      Metre inverse = 1f / MathF.Pow(d, -1f);
                                      Ratio none = MathF.Pow(d, 0f);
                                      Metre wrong = MathF.Pow(d, 2f);
                                      CubicMetre cube = MathF.Pow(d, 3f);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, MathCatalog);

        Assert.That(Described(diagnostics), Is.EquivalentTo(new[] { "QNT002 MathF.Pow(d, 2f)" }));
    }

    [Test]
    public async Task PowWithAHalfExponentIsASquareRoot()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(SquareMetre a, Metre d)
                                  {
                                      Metre ok = (float)Math.Pow(a, 0.5);
                                      Metre okF = MathF.Pow(a, 0.5f);
                                      Second wrong = MathF.Pow(a, 0.5f);
                                      Second odd = MathF.Pow(d, 0.5f);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, MathCatalog);

        Assert.That(Described(diagnostics), Is.EquivalentTo(new[] { "QNT002 MathF.Pow(a, 0.5f)" }));
    }

    [Test]
    public async Task PowWithAVariableExponentReportsQnt006()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(Metre d, Ratio r, Second t, float n, float raw)
                                  {
                                      Ratio a = MathF.Pow(d, n);
                                      Ratio b = MathF.Pow(r, n);
                                      Ratio c = MathF.Pow(raw, n);
                                      Ratio e = MathF.Pow(2f, t);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, MathCatalog);

        Assert.Multiple(() =>
        {
            Assert.That(Described(diagnostics), Is.EquivalentTo(new[] { "QNT006 d", "QNT006 t" }));
            Assert.That(
                diagnostics[0].GetMessage(),
                Is.EqualTo("Argument of 'MathF.Pow' has quantity 'length' (Metre), but it must be dimensionless"));
        });
    }

    [Test]
    public async Task PowWithAFractionalConstantUsesTheFraction()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(SquareMetre a, CubicMetre v, Metre d)
                                  {
                                      CubicMetre ok = MathF.Pow(a, 1.5f);
                                      CubicMetre ok64 = (float)Math.Pow(a, 1.5);
                                      SquareMetre twoThirds = MathF.Pow(v, 2f / 3f);
                                      Metre third = MathF.Pow(v, 1f / 3f);
                                      Second silent = MathF.Pow(d, 1.5f);
                                      Second oddThird = MathF.Pow(a, 1f / 3f);
                                      Second irrational = MathF.Pow(d, 0.123457f);
                                      Second wrong = MathF.Pow(a, 1.5f);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, MathCatalog);

        Assert.That(Described(diagnostics), Is.EquivalentTo(new[] { "QNT002 MathF.Pow(a, 1.5f)", "QNT006 d" }));
    }

    [Test]
    public async Task PowWithANonFractionConstantNeedsADimensionlessBase()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(Metre d, Ratio r, float raw)
                                  {
                                      float bad = MathF.Pow(d, 0.37f);
                                      float bad64 = (float)Math.Pow(d, 0.37);
                                      float scaled = MathF.Pow(d / d, 0.37f);
                                      float ok = MathF.Pow(r, 0.37f);
                                      float literal = MathF.Pow(2f, 0.37f);
                                      float unknown = MathF.Pow(raw, 0.37f);
                                      float fraction = MathF.Pow(d, 1.5f);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, MathCatalog);

        Assert.That(
            Described(diagnostics),
            Is.EquivalentTo(new[] { "QNT006 d", "QNT006 d" }));
        Assert.That(
            diagnostics.First().GetMessage(),
            Is.EqualTo("Argument of 'MathF.Pow' has quantity 'length' (Metre), but it must be dimensionless"));
    }

    [Test]
    public async Task PowWithALargeIntegerConstantFollowsTheNormalRule()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(Metre d)
                                  {
                                      _ = MathF.Pow(d, 2000f);
                                      _ = (float)Math.Pow(d, 2000);
                                      Metre wrong = MathF.Pow(d, 2000f);
                                      Metre outOfRange = MathF.Pow(d, 3e9f);
                                      _ = MathF.Pow(d, 1e30f);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, MathCatalog);

        Assert.That(Described(diagnostics), Is.EquivalentTo(new[] { "QNT002 MathF.Pow(d, 2000f)" }));
    }

    [Test]
    public async Task PowOfADimensionlessBaseIsDimensionlessForAnyConstant()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(Metre d, Ratio r)
                                  {
                                      Metre ok = d * MathF.Pow(r, 0.37f);
                                      float wrong = d * MathF.Pow(r, 0.37f);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, MathCatalog);

        Assert.That(Described(diagnostics), Is.EquivalentTo(new[] { "QNT002 d * MathF.Pow(r, 0.37f)" }));
    }

    [Test]
    public async Task PowOfLiteralsIsALiteralAndOfUnknownsIsUnknown()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(Metre d, float raw, float n)
                                  {
                                      Metre a = MathF.Pow(2f, 3f) * d;
                                      Metre b = MathF.Pow(2f, 0.3f);
                                      Metre c = MathF.Pow(2f, 2f);
                                      Metre e = MathF.Pow(raw, 2f);
                                      Metre f = d * MathF.Pow(raw, n);
                                  }
                              }
                              """;

        Assert.That(await Analyze(source, MathCatalog), Is.Empty);
    }

    [Test]
    public async Task CbrtAndRootNDivideTheExponents()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(CubicMetre v, SquareMetre a, Metre d)
                                  {
                                      Metre ok = MathF.Cbrt(v);
                                      Metre ok64 = (float)Math.Cbrt(v);
                                      Metre okFloat = float.Cbrt(v);
                                      Metre root = float.RootN(v, 3);
                                      Metre root2 = double.RootN(a, 2) is var x ? d : d;
                                      Metre fromArea = float.RootN(a, 2);
                                      Second wrong = MathF.Cbrt(v);
                                      Second unknown = MathF.Cbrt(a);
                                      Second odd = float.RootN(a, 3);
                                      Second zero = float.RootN(a, 0);
                                      Metre literal = 2f * MathF.Cbrt(8f);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, MathCatalog);

        Assert.That(Described(diagnostics), Is.EquivalentTo(new[] { "QNT002 MathF.Cbrt(v)" }));
    }

    [Test]
    public async Task RootNWithAVariableDegreeIsUnknown()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(CubicMetre v, int n)
                                  {
                                      Second any = float.RootN(v, n);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, MathCatalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task Atan2OfTwoLengthsIsDimensionless()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(Metre dy, Metre dx, float raw)
                                  {
                                      Ratio a = MathF.Atan2(dy, dx);
                                      Ratio b = (float)Math.Atan2(dy, dx);
                                      Ratio c = float.Atan2(dy, dx);
                                      Ratio e = float.Atan2Pi(dy, dx);
                                      Ratio f = MathF.Atan2(dy, raw);
                                      Metre wrong = MathF.Atan2(dy, dx);
                                      Metre literal = 2f * MathF.Atan2(1f, 1f);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, MathCatalog);

        Assert.That(Described(diagnostics), Is.EquivalentTo(new[] { "QNT002 MathF.Atan2(dy, dx)" }));
    }

    [Test]
    public async Task Atan2OfALengthAndATimeReportsQnt003()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(Metre d, Second t)
                                  {
                                      Ratio a = MathF.Atan2(d, t);
                                      Ratio b = float.Atan2Pi(t, d);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, MathCatalog);

        Assert.Multiple(() =>
        {
            Assert.That(Described(diagnostics), Is.EquivalentTo(new[] { "QNT003 t", "QNT003 d" }));
            Assert.That(
                diagnostics[0].GetMessage(),
                Is.EqualTo("Argument has quantity 'time' (Second), but parameter 'x' requires 'length' (Metre)"));
        });
    }

    [Test]
    public async Task HypotKeepsTheCommonQuantity()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(Metre x, Metre y, Second t)
                                  {
                                      Metre ok = float.Hypot(x, y);
                                      Metre ok64 = (float)double.Hypot(x, y);
                                      Metre bad = float.Hypot(x, t);
                                      Second wrong = float.Hypot(x, y);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, MathCatalog);

        Assert.That(Described(diagnostics), Is.EquivalentTo(new[] { "QNT003 t", "QNT002 float.Hypot(x, y)" }));
    }

    [Test]
    public async Task ScalarFusedMultiplyAddChecksTheAddend()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(Metre d, Metre e, SquareMetre a, Second t, float raw)
                                  {
                                      SquareMetre ok = MathF.FusedMultiplyAdd(d, e, a);
                                      SquareMetre ok64 = (float)Math.FusedMultiplyAdd(d, e, a);
                                      SquareMetre okFloat = float.FusedMultiplyAdd(d, e, a);
                                      SquareMetre estimate = float.MultiplyAddEstimate(d, e, a);
                                      SquareMetre unknown = float.FusedMultiplyAdd(d, e, raw);
                                      SquareMetre literal = float.FusedMultiplyAdd(d, e, 0f);
                                      SquareMetre bad = MathF.FusedMultiplyAdd(d, e, t);
                                      SquareMetre bad64 = double.MultiplyAddEstimate(d, e, d) is var z ? a : a;
                                      Second wrong = MathF.FusedMultiplyAdd(d, e, a);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, MathCatalog);

        Assert.That(
            Described(diagnostics),
            Is.EquivalentTo(new[] { "QNT003 t", "QNT003 d", "QNT002 MathF.FusedMultiplyAdd(d, e, a)" }));
    }

    [Test]
    public async Task LerpChecksTheEndpointsAndRequiresADimensionlessT()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(Metre a, Metre b, Second t, Ratio r, float raw)
                                  {
                                      Metre ok = float.Lerp(a, b, r);
                                      Metre okRaw = float.Lerp(a, b, raw);
                                      Metre okLiteral = double.Lerp(a, b, 0.5) is var x ? a : a;
                                      Metre badT = float.Lerp(a, b, a);
                                      Metre badEnds = float.Lerp(a, t, r);
                                      Second wrong = float.Lerp(a, b, r);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, MathCatalog);

        Assert.That(
            Described(diagnostics),
            Is.EquivalentTo(new[] { "QNT006 a", "QNT003 t", "QNT002 float.Lerp(a, b, r)" }));
    }

    [Test]
    public async Task PowWithAVariableExponentOfAnUnknownBaseIsUnknown()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(float n, float raw)
                                  {
                                      Metre y = MathF.Pow(raw, n);
                                      Metre z = (Metre)MathF.Pow(raw, n);
                                  }
                              }
                              """;

        Assert.That(await Analyze(source, MathCatalog), Is.Empty);
    }

    [Test]
    public async Task PowWithAVariableExponentOfAKnownBaseStaysDimensionless()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(Metre d, Ratio r, float n)
                                  {
                                      Ratio ok = MathF.Pow(r, n);
                                      Metre bad = MathF.Pow(r, n);
                                      Ratio dimensioned = MathF.Pow(d, n);
                                  }
                              }
                              """;

        var diagnostics = await Analyze(source, MathCatalog);

        Assert.That(
            Described(diagnostics),
            Is.EquivalentTo(new[] { "QNT002 MathF.Pow(r, n)", "QNT006 d" }));
    }

    private const string TemperatureCatalog = """
                                              temperature | Kelvin | float | temperature=1 | affine
                                              temperatureDelta | KelvinDelta | float | temperature=1
                                              ratio | Ratio | float | 1
                                              """;

    [Test]
    public async Task LerpOfAbsoluteEndpointsIsAbsolute()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Kelvin a, Kelvin b, Kelvin c, Ratio t)
                                  {
                                      KelvinDelta diff = float.Lerp(a, b, t) - c;
                                      Kelvin shifted = float.Lerp(a, b, t) + new KelvinDelta();
                                      Kelvin literalEnd = float.Lerp(a, 0f, t);
                                      Kelvin bad = float.Lerp(a, b, t) + c;
                                  }
                              }
                              """;

        var diagnostics = await Analyze(source, TemperatureCatalog);

        Assert.That(Described(diagnostics), Is.EquivalentTo(new[] { "QNT001 float.Lerp(a, b, t) + c" }));
    }

    [Test]
    public async Task LerpWithARelativeEndpointIsRelative()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Kelvin a, KelvinDelta b, Kelvin c, Ratio t)
                                  {
                                      KelvinDelta ok = float.Lerp(a, b, t) + b;
                                      KelvinDelta bad = float.Lerp(a, b, t) - c;
                                  }
                              }
                              """;

        var diagnostics = await Analyze(source, TemperatureCatalog);

        Assert.That(Described(diagnostics).Select(text => text.Split(' ')[0]), Is.EqualTo(new[] { "QNT001" }));
    }

    [Test]
    public async Task SquareRootAndQuantityPreservingFunctionsCoverFloatAndDoubleStatics()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(SquareMetre a, Metre d, Second t)
                                  {
                                      Metre side = float.Sqrt(a);
                                      Metre side64 = (float)double.Sqrt(a);
                                      Second wrong = float.Sqrt(a);
                                      Metre abs = float.Abs(d);
                                      Metre max = float.Max(d, d);
                                      Metre clamp = float.Clamp(d, d, d);
                                      Metre copy = float.CopySign(d, t);
                                      Metre mismatch = double.Min(d, t) is var m ? d : d;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, MathCatalog);

        Assert.That(
            Described(diagnostics),
            Is.EquivalentTo(new[] { "QNT002 float.Sqrt(a)", "QNT003 t" }));
    }

    [Test]
    public async Task UncheckedQuantityIsOffByDefault()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static float Run(Metre length, float raw) => length + raw;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [TestCase("length + raw", "+")]
    [TestCase("raw + length", "+")]
    [TestCase("length - raw", "-")]
    [TestCase("length * raw", "*")]
    [TestCase("raw / length", "/")]
    [TestCase("length < raw", "<")]
    [TestCase("length == raw", "==")]
    public async Task UncheckedQuantityReportsKnownWithUnknown(string expression, string op)
    {
        string source = $$"""
                          internal static class C
                          {
                              internal static void Run(Metre length, float raw) { _ = {{expression}}; }
                          }
                          """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeWithUnchecked(source, Catalog);

        Assert.That(diagnostics, Has.Length.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(diagnostics[0].Id, Is.EqualTo("QNT007"));
            Assert.That(diagnostics[0].Severity, Is.EqualTo(DiagnosticSeverity.Warning));
            Assert.That(SpanText(diagnostics[0]), Is.EqualTo("raw"));
            Assert.That(
                diagnostics[0].GetMessage(),
                Is.EqualTo(
                    $"Operator '{op}' combines 'length' (Metre) with an unannotated value, so the result is not checked"));
        });
    }

    [TestCase("length + 2f")]
    [TestCase("2f * length")]
    [TestCase("length * 2")]
    [TestCase("length + length")]
    [TestCase("raw + raw2")]
    [TestCase("raw * raw2")]
    [TestCase("raw * 2f")]
    public async Task UncheckedQuantityIgnoresLiteralsAndMatchingOperands(string expression)
    {
        string source = $$"""
                          internal static class C
                          {
                              internal static void Run(Metre length, float raw, float raw2) { _ = {{expression}}; }
                          }
                          """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeWithUnchecked(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task UncheckedQuantityReportsCompoundAssignment()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static void Run(Metre length, float raw, float total)
                                  {
                                      length += raw;
                                      length *= raw;
                                      length += 1f;
                                      total += raw;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeWithUnchecked(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EquivalentTo(new[] { "QNT007 raw", "QNT007 raw" }));
        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.GetMessage()),
            Has.Some.Contain("Operator '+='").And.Some.Contain("Operator '*='"));
    }

    [Test]
    public async Task UncheckedQuantityIgnoresStringConcatenation()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static string Run(Metre length, string label) => label + length;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeWithUnchecked(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task UncheckedQuantityReportsHoistedVectorConstant()
    {
        const string source = """
                              using System.Numerics;

                              internal static class C
                              {
                                  internal static Vector<Pascal> Mean(Vector<Pascal> a, Vector<Pascal> b)
                                  {
                                      Vector<float> half = new Vector<float>(0.5f);
                                      return half * (a + b);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeWithUnchecked(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EquivalentTo(new[] { "QNT007 half" }));
    }

    [Test]
    public async Task UncheckedQuantityReportsMathAndVectorHelpers()
    {
        const string source = """
                              using System;
                              using System.Numerics;

                              internal static class C
                              {
                                  internal static void Run(Metre length, float raw, Vector<Pascal> p, Vector<float> v)
                                  {
                                      Math.Max(length, raw);
                                      MathF.Min(raw, length);
                                      MathF.Min(raw, 1f);
                                      MathF.FusedMultiplyAdd(length, 2f, raw);
                                      Vector.Min(p, v);
                                      Vector.Multiply(p, v);
                                      Vector.Min(p, p);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeWithUnchecked(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EquivalentTo(
                new[] { "QNT007 raw", "QNT007 raw", "QNT007 raw", "QNT007 v", "QNT007 v" }));
    }

    [Test]
    public async Task PublicParameterWithAliasNeedsQuantity()
    {
        const string source = """
                              public static class Physics
                              {
                                  public static void Set(Pascal pressure) { }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single(item => item.Id == "QNT009");
        Assert.Multiple(() =>
        {
            Assert.That(
                diagnostic.GetMessage(),
                Is.EqualTo(
                    "'pressure' has quantity 'length^-1 mass^1 time^-2' (Pascal) from an alias, which other assemblies cannot see. Add [Quantity(\"pressure\")]."));

            Assert.That(diagnostic.Severity, Is.EqualTo(DiagnosticSeverity.Warning));
            Assert.That(SpanText(diagnostic), Is.EqualTo("Pascal"));
        });
    }

    [Test]
    public async Task PublicReturnWithAliasNeedsQuantityAndAttributeSilencesIt()
    {
        const string source = """
                              using Magnitudo;

                              public static class Physics
                              {
                                  public static Pascal Reported() => 0f;

                                  [return: Quantity("pressure")]
                                  public static Pascal Annotated() => 0f;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single(item => item.Id == "QNT009");
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.GetMessage(), Does.StartWith("'Reported' has quantity"));
            Assert.That(diagnostic.Properties["Target"], Is.EqualTo("return"));
        });
    }

    [Test]
    public async Task PublicPropertyAndFieldWithAliasNeedQuantity()
    {
        const string source = """
                              using Magnitudo;

                              public sealed class Gauge
                              {
                                  public Pascal Reading { get; set; }
                                  public Kelvin? Ambient;
                                  [Quantity("pressure")] public Pascal Annotated { get; set; }
                                  [Quantity("temperature")] public Kelvin AnnotatedField;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Where(item => item.Id == "QNT009").Select(item => SpanText(item)),
            Is.EquivalentTo(new[] { "Pascal", "Kelvin?" }));
    }

    [Test]
    public async Task PublicCollectionOfAliasesNeedsElementQuantity()
    {
        const string source = """
                              using System.Collections.Generic;
                              using Magnitudo;

                              public sealed class Path
                              {
                                  public Metre[] Points { get; set; } = [];
                                  public List<Metre> List { get; set; } = new();
                                  [ElementQuantity("length")] public Metre[] Annotated { get; set; } = [];
                                  [Quantity("length")] public Metre[] WrongAttribute { get; set; } = [];
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var reported = diagnostics.Where(item => item.Id == "QNT009").ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(reported.Select(item => item.GetMessage().Split('\'')[1]), Is.EquivalentTo(new[] { "Points", "List", "WrongAttribute" }));
            Assert.That(reported.Select(item => item.Properties["Attribute"]), Is.All.EqualTo("ElementQuantity"));
        });
    }

    [Test]
    public async Task PublicGenericWithoutElementsNeedsNoElementQuantity()
    {
        const string source = """
                              using System;
                              using System.Collections.Generic;

                              public static class Physics
                              {
                                  public static void Take(Func<Metre> f, Lazy<Metre> lazy) { }
                                  public static IEnumerator<Metre> Walk() { yield break; }
                                  public static async IAsyncEnumerable<Metre> Stream() { await System.Threading.Tasks.Task.Yield(); yield break; }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var reported = diagnostics.Where(item => item.Id == "QNT009").ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(reported.Select(item => item.GetMessage().Split('\'')[1]), Is.EquivalentTo(new[] { "Walk", "Stream" }));
            Assert.That(reported.Select(item => item.Properties["Attribute"]), Is.All.EqualTo("ElementQuantity"));
        });
    }

    [Test]
    public async Task PublicLaneVectorParameterNeedsQuantity()
    {
        const string source = """
                              using System.Numerics;

                              public static class Physics
                              {
                                  public static void Set(Vector<Pascal> pressures) { }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single(item => item.Id == "QNT009");
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Properties["Attribute"], Is.EqualTo("Quantity"));
            Assert.That(diagnostic.Properties["QuantityId"], Is.EqualTo("pressure"));
            Assert.That(diagnostic.Properties["Target"], Is.EqualTo("parameter"));
        });
    }

    [Test]
    public async Task ConstructorIndexerAndDelegateParametersAreReported()
    {
        const string source = """
                              public sealed class Gauge
                              {
                                  public Gauge(Kelvin start) { }
                                  public float this[Metre index] => 0f;
                                  public Metre this[int index, int other] => 0f;
                              }

                              public delegate void Handler(Second elapsed);
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Where(item => item.Id == "QNT009").Select(item => SpanText(item)),
            Is.EquivalentTo(new[] { "Kelvin", "Metre", "Metre", "Second" }));
    }

    [Test]
    public async Task InternalTypesAndPrivateMembersAreNotReportedForPublicAlias()
    {
        const string source = """
                              internal sealed class Hidden
                              {
                                  public Pascal Reading { get; set; }
                                  public void Set(Pascal pressure) { }
                              }

                              public sealed class Visible
                              {
                                  private Pascal _reading;
                                  internal Pascal Reading { get; set; }
                                  private protected Pascal Shared;
                                  private void Set(Pascal pressure) { }
                                  internal void Reset(Kelvin t) { }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task ProtectedMembersAreReportedAndMembersOfInternalNestedTypesAreNot()
    {
        const string source = """
                              public class Outer
                              {
                                  protected Pascal Reading;
                                  protected internal Pascal Other;

                                  internal class Nested
                                  {
                                      public Pascal Hidden;
                                  }

                                  public class Open
                                  {
                                      public Pascal Visible;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => item.GetMessage().Split('\'')[1]),
            Is.EquivalentTo(new[] { "Reading", "Other", "Visible" }));
    }

    [Test]
    public async Task OverridesAndExplicitInterfaceImplementationsAreNotReported()
    {
        const string source = """
                              using Magnitudo;

                              public interface IGauge
                              {
                                  [return: Quantity("pressure")]
                                  float Read([Quantity("temperature")] float t);
                              }

                              public abstract class Base
                              {
                                  [Quantity("pressure")] public abstract float Value { get; }
                                  [return: Quantity("pressure")]
                                  public abstract float Read([Quantity("temperature")] float t);
                              }

                              public sealed class Derived : Base, IGauge
                              {
                                  public override Pascal Value => 0f;
                                  public override Pascal Read(Kelvin t) => 0f;
                                  Pascal IGauge.Read(Kelvin t) => 0f;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Where(item => item.Id == "QNT009"), Is.Empty);
    }

    [Test]
    public async Task ForEachWithAliasTypeTakesTheAlias()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static Metre Total(Metre[] heights)
                                  {
                                      Metre sum = 0f;
                                      foreach (Metre h in heights)
                                          sum += h;

                                      return sum;
                                  }

                                  internal static void Invalid(Metre[] heights)
                                  {
                                      foreach (Metre h in heights)
                                      {
                                          Second t = h;
                                      }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Count(item => item.Id == "QNT002"), Is.EqualTo(1));
        Assert.That(diagnostics.Select(item => item.Id).Distinct(), Is.EquivalentTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task ForEachVarTakesTheElementQuantity()
    {
        const string source = """
                              using System.Collections.Generic;

                              internal static class Physics
                              {
                                  internal static void Valid(List<Metre> heights, Dictionary<int, Metre> byIndex)
                                  {
                                      foreach (var h in heights)
                                      {
                                          Metre m = h;
                                      }

                                      foreach (var pair in byIndex)
                                      {
                                          float key = pair.Key;
                                      }
                                  }

                                  internal static void Invalid(Pascal[] pressures, List<Metre> heights)
                                  {
                                      foreach (var p in pressures)
                                      {
                                          Metre m = p;
                                      }

                                      foreach (var h in heights)
                                      {
                                          Second t = h;
                                      }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Count(item => item.Id == "QNT002"), Is.EqualTo(2));
        Assert.That(diagnostics.Select(item => item.Id).Distinct(), Is.EquivalentTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task ForEachWithConflictingAliasIsAnError()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Invalid(Pascal[] pressures)
                                  {
                                      foreach (Metre h in pressures)
                                      {
                                      }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Count(item => item.Id == "QNT002"), Is.EqualTo(1));
        Assert.That(diagnostics.Select(item => item.Id).Distinct(), Is.EquivalentTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task ForEachWithPlainFloatDropsTheUnit()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Valid(float[] raw, Metre[] heights)
                                  {
                                      foreach (float r in raw)
                                      {
                                      }

                                      foreach (Metre h in raw)
                                      {
                                      }

                                      foreach (object o in raw)
                                      {
                                      }
                                  }

                                  internal static void Invalid(Metre[] heights)
                                  {
                                      foreach (float h in heights)
                                      {
                                      }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Count(item => item.Id == "QNT002"), Is.EqualTo(1));
        Assert.That(diagnostics.Select(item => item.Id).Distinct(), Is.EquivalentTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task ForEachOverLaneVectorsFollowsLaneRules()
    {
        const string source = """
                              using System.Numerics;

                              internal static class Physics
                              {
                                  internal static void Valid(Vector<Pascal>[] vectors)
                                  {
                                      foreach (Vector<Pascal> v in vectors)
                                      {
                                      }
                                  }

                                  internal static void Invalid(Vector<Pascal>[] vectors)
                                  {
                                      foreach (Vector<Metre> v in vectors)
                                      {
                                      }

                                      foreach (Vector<float> v in vectors)
                                      {
                                      }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Count(item => item.Id == "QNT002"), Is.EqualTo(2));
        Assert.That(diagnostics.Select(item => item.Id).Distinct(), Is.EquivalentTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task TupleFieldsTakeTheDeclaredAliases()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Valid((Metre Distance, Second Time) t)
                                  {
                                      Metre d = t.Distance;
                                      Second s = t.Item2;
                                      Metre sum = t.Item1 + d;
                                  }

                                  internal static void Invalid((Metre Distance, Second Time) t)
                                  {
                                      Second s = t.Distance;
                                      Metre d = t.Item2;
                                      _ = t.Distance + t.Time;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Count(item => item.Id == "QNT002"), Is.EqualTo(2));
        Assert.That(diagnostics.Count(item => item.Id == "QNT001"), Is.EqualTo(1));
        Assert.That(diagnostics.Select(item => item.Id).Distinct(), Is.EquivalentTo(new[] { "QNT002", "QNT001" }));
    }

    [Test]
    public async Task TupleFieldOfMethodReturnAndMemberTakesTheAlias()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static (Metre Distance, Second Time) field;

                                  internal static (Metre Distance, Second Time) Pair() => (1f, 2f);

                                  internal static (Metre, (Second, Pascal) Inner) Nested() => (1f, (2f, 3f));

                                  internal static void Valid()
                                  {
                                      Metre d = Pair().Distance;
                                      Second s = Nested().Inner.Item1;
                                      Second t = field.Time;
                                  }

                                  internal static void Invalid()
                                  {
                                      Second s = Pair().Distance;
                                      Metre m = Nested().Inner.Item2;
                                      Metre f = field.Time;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Count(item => item.Id == "QNT002"), Is.EqualTo(3));
        Assert.That(diagnostics.Select(item => item.Id).Distinct(), Is.EquivalentTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task TupleLiteralIsCheckedElementByElement()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static (Metre Distance, Second Time) field = (1f, 2f);

                                  internal static (Metre Distance, Second Time) Valid(Metre d, Second t)
                                  {
                                      (Metre, Second) local = (d, t);
                                      field = (d, 3f);
                                      (float, float) plain = (1f, 2f);
                                      return (d, t);
                                  }

                                  internal static (Metre Distance, Second Time) Invalid(Metre d, Second t)
                                  {
                                      (Metre, Second) local = (t, d);
                                      field = (d, d);
                                      return (t, t);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Count(item => item.Id == "QNT002"), Is.EqualTo(3));
        Assert.That(diagnostics.Count(item => item.Id == "QNT004"), Is.EqualTo(1));
        Assert.That(diagnostics.Select(item => item.Id).Distinct(), Is.EquivalentTo(new[] { "QNT002", "QNT004" }));
    }

    [Test]
    public async Task DeconstructionDeclarationGivesVariablesTheirQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static (Metre Distance, Second Time) Pair() => (1f, 2f);

                                  internal static void Valid(Metre x, Second y)
                                  {
                                      (Metre d, Second t) = (x, y);
                                      var (a, b) = (x, y);
                                      var (c, e) = Pair();
                                      Metre m = a + c;
                                      Second s = b + e;
                                      (var f, Second g) = (x, y);
                                      Metre n = f;
                                  }

                                  internal static void Invalid(Metre x, Second y)
                                  {
                                      (Metre d, Second t) = (y, x);
                                      var (a, b) = (x, y);
                                      Second s = a;
                                      var (c, e) = Pair();
                                      Metre m = e;
                                      (Metre p, Second q) = Pair();
                                      (Second r, Metre u) = Pair();
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Count(item => item.Id == "QNT002"), Is.EqualTo(6));
        Assert.That(diagnostics.Select(item => item.Id).Distinct(), Is.EquivalentTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task NestedDeconstructionUsesTheMatchingElement()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Valid(Metre x, Second y, Pascal z)
                                  {
                                      var (a, (b, c)) = (x, (y, z));
                                      Metre m = a;
                                      Second s = b;
                                      Pascal p = c;
                                  }

                                  internal static void Invalid(Metre x, Second y, Pascal z)
                                  {
                                      var (a, (b, c)) = (x, (y, z));
                                      Metre m = c;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Count(item => item.Id == "QNT002"), Is.EqualTo(1));
        Assert.That(diagnostics.Select(item => item.Id).Distinct(), Is.EquivalentTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task DeconstructionAssignmentToExistingLocalsIsChecked()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Invalid(Metre x, Second y)
                                  {
                                      Metre d;
                                      Second t;
                                      (d, t) = (x, y);
                                      (d, t) = (y, x);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Count(item => item.Id == "QNT002"), Is.EqualTo(2));
        Assert.That(diagnostics.Select(item => item.Id).Distinct(), Is.EquivalentTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task PatternVariableTakesTheAlias()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static Metre Valid(object o, float raw)
                                  {
                                      if (o is Metre m)
                                          return m;

                                      switch (o)
                                      {
                                          case Metre h:
                                              return h;
                                      }

                                      return o switch { Metre k => k, _ => 0f };
                                  }

                                  internal static void Invalid(object o)
                                  {
                                      if (o is Metre m)
                                      {
                                          Second s = m;
                                      }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Count(item => item.Id == "QNT002"), Is.EqualTo(1));
        Assert.That(diagnostics.Select(item => item.Id).Distinct(), Is.EquivalentTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task PatternWithConflictingAliasIsAnError()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Invalid(Pascal p)
                                  {
                                      if (p is Metre m)
                                      {
                                      }

                                      switch (p)
                                      {
                                          case Second s:
                                              break;
                                      }
                                  }

                                  internal static void Valid(Pascal p, Pascal q)
                                  {
                                      if (p is Pascal r && r > q)
                                      {
                                      }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Count(item => item.Id == "QNT002"), Is.EqualTo(2));
        Assert.That(diagnostics.Select(item => item.Id).Distinct(), Is.EquivalentTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task IsVarPatternTakesTheInputQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Valid(Metre x)
                                  {
                                      if (x is var m)
                                      {
                                          Metre n = m;
                                      }
                                  }

                                  internal static void Invalid(Metre x)
                                  {
                                      if (x is var m)
                                      {
                                          Second s = m;
                                      }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Count(item => item.Id == "QNT002"), Is.EqualTo(1));
        Assert.That(diagnostics.Select(item => item.Id).Distinct(), Is.EquivalentTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task PropertyPatternDeclarationTakesTheMemberQuantity()
    {
        const string source = """
                              internal sealed class Box
                              {
                                  internal Metre Length { get; init; }
                                  internal float Raw { get; init; }
                                  internal Inner Core { get; init; } = new Inner();
                              }

                              internal sealed class Inner
                              {
                                  internal Second Value { get; init; }
                              }

                              internal static class Physics
                              {
                                  internal static void Run(Box x)
                                  {
                                      if (x is { Length: Metre ok }) { }
                                      if (x is { Length: Second bad }) { }
                                      if (x is { Raw: Second claim }) { }
                                      if (x is { Core: { Value: Metre deep } }) { }
                                      if (x is { Core.Value: Metre dotted }) { }
                                      if (x is { Length: Metre and var both }) { }
                                      if (x is { Length: var m })
                                      {
                                          Second s = m;
                                      }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 Second", "QNT002 Metre", "QNT002 Metre", "QNT002 m" }));
    }

    [Test]
    public async Task PropertyPatternOnAnAnonymousObjectTakesTheMemberQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre length)
                                  {
                                      var a = new { V = length, Raw = 1f };
                                      if (a is { V: var v }) { Second s = v; }
                                      if (a is { V: Second w }) { }
                                      if (a is { V: Metre ok }) { Metre same = ok; }
                                      if (a is { V: var fine }) { Metre same = fine; }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 v", "QNT002 Second" }));

        Assert.That(
            diagnostics[0].GetMessage(),
            Is.EqualTo("Cannot assign 'length' (Metre) to 'time' (Second)"));
    }

    [Test]
    public async Task PropertyPatternInSwitchCasesIsChecked()
    {
        const string source = """
                              internal sealed class Segment
                              {
                                  internal Second Start { get; init; }
                              }

                              internal static class Physics
                              {
                                  internal static float Run(object obj, Segment seg)
                                  {
                                      switch (seg)
                                      {
                                          case { Start: Metre bad }:
                                              break;
                                      }

                                      if (obj is Segment { Start: Metre alsoBad }) { }
                                      return seg switch { { Start: Metre worse } => 0f, _ => 1f };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 Metre", "QNT002 Metre", "QNT002 Metre" }));
    }

    [Test]
    public async Task PositionalPatternTakesTheDeconstructAndTupleQuantities()
    {
        const string source = """
                              internal readonly struct Pair
                              {
                                  internal void Deconstruct(out Metre length, out Second time)
                                  {
                                      length = default;
                                      time = default;
                                  }
                              }

                              internal static class Physics
                              {
                                  internal static void Run(Pair pair, (Metre, Second) tuple, (float, float) raw)
                                  {
                                      if (pair is (Metre a, Second b)) { }
                                      if (pair is (Second c, Metre d)) { }
                                      if (tuple is (Metre e, Second f)) { }
                                      if (tuple is (Second g, Metre h)) { }
                                      if (raw is (Metre i, Second j)) { }
                                      if (tuple is (var k, var l))
                                      {
                                          Second wrong = k;
                                      }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[]
            {
                "QNT002 Second", "QNT002 Metre", "QNT002 Second", "QNT002 Metre", "QNT002 k"
            }));
    }

    [Test]
    public async Task NestedPositionalPatternIsChecked()
    {
        const string source = """
                              internal sealed class Holder
                              {
                                  internal (Metre, (Second, Kelvin)) Data { get; init; }
                              }

                              internal static class Physics
                              {
                                  internal static void Run(Holder holder, (Metre, (Second, Kelvin)) t)
                                  {
                                      if (t is (Metre a, (Second b, Kelvin c))) { }
                                      if (t is (Metre d, (Kelvin e, Second f))) { }
                                      if (holder is { Data: (Metre g, (Kelvin h, Second i)) }) { }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 Kelvin", "QNT002 Second", "QNT002 Kelvin", "QNT002 Second" }));
    }

    [Test]
    public async Task CastToLaneVectorAliasIsAQuantityClaim()
    {
        const string source = """
                              using System.Numerics;
                              using System.Runtime.Intrinsics;

                              internal static class Physics
                              {
                                  internal static void Run(Vector<float> raw, Vector<Pascal> pressure, Vector128<Metre> length)
                                  {
                                      Vector<Pascal> claimed = (Vector<Pascal>)raw;
                                      Vector<Pascal> same = (Vector<Pascal>)pressure;
                                      Vector<Kelvin> bad = (Vector<Kelvin>)pressure;
                                      Vector128<Second> bad128 = (Vector128<Second>)length;
                                      Vector<Metre> wrongTarget = (Vector<Pascal>)raw;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[]
            {
                "QNT008 (Vector<Kelvin>)pressure", "QNT008 (Vector128<Second>)length", "QNT002 (Vector<Pascal>)raw"
            }));
    }

    [Test]
    public async Task LambdaReturnIsCheckedAgainstTheWrittenDelegateAlias()
    {
        const string source = """
                              using System;

                              internal sealed class Holder
                              {
                                  internal static Pascal Pressure;
                                  internal Func<Kelvin> Field = () => Pressure;
                                  internal Func<Kelvin> Prop { get; set; } = () => Pressure;
                              }

                              internal static class Physics
                              {
                                  private static void Use(Func<Metre, Kelvin> read) { }
                                  private static void Plain(Func<float> read) { }

                                  internal static void Run(Holder holder, Pascal pressure, Kelvin temperature)
                                  {
                                      Func<Kelvin> ok = () => temperature;
                                      Func<Kelvin> bad = () => pressure;
                                      Func<Kelvin> block = () => { return pressure; };
                                      Func<Kelvin> literal = () => 0f;
                                      Func<float> plain = () => pressure;
                                      Use(m => pressure);
                                      Plain(() => pressure);
                                      holder.Field = () => pressure;
                                      holder.Prop = () => temperature;
                                      Action act = () => { };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[]
            {
                "QNT004 Pressure", "QNT004 Pressure", "QNT004 pressure", "QNT004 pressure",
                "QNT004 pressure", "QNT004 pressure"
            }));
    }

    [Test]
    public async Task InvokingADelegateVariableHasTheWrittenAlias()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(Func<Kelvin> read, Func<float> raw)
                                  {
                                      Kelvin ok = read();
                                      Kelvin okInvoke = read.Invoke();
                                      Metre bad = read();
                                      Metre fine = raw();
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 read()" }));
    }

    [Test]
    public async Task LambdaParameterTakesTheWrittenDelegateAlias()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run()
                                  {
                                      Func<Metre, Second> good = m => 0f;
                                      Func<Metre, float> bad = m =>
                                      {
                                          Second s = m;
                                          Metre fine = m;
                                          return 0f;
                                      };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 m" }));
    }

    [Test]
    public async Task LambdaParameterHasTheSameQuantityAtEveryUse()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(Metre zero, Speed speed)
                                  {
                                      Func<Metre, Second> same = x => x > zero ? x / speed : x / speed;
                                      Func<Metre, Metre> wrong = x => x > zero ? x / speed : x / speed;
                                      Func<Metre, Metre> bad = x =>
                                      {
                                          Second a = x;
                                          Second b = x;
                                          Metre c = x;
                                          return c;
                                      };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog + "\nspeed | Speed | global::System.Single | length=1,time=-1");

        Assert.That(
            diagnostics.Select(SpanTextAndLine),
            Is.EquivalentTo(new[] { "QNT004 x > zero ? x / speed : x / speed 7", "QNT002 x 10", "QNT002 x 11" }));
    }

    [Test]
    public async Task UnknownLambdaParameterDoesNotLeakIntoAnotherLambda()
    {
        const string source = """
                              using System;
                              using System.Linq;

                              internal static class Physics
                              {
                                  internal static void Run(float[] xs)
                                  {
                                      var plain = xs.Where(x => x > 0).ToArray();
                                      Func<Metre, Metre> typed = x =>
                                      {
                                          Second leaked = x;
                                          return x;
                                      };
                                      var again = xs.Where(x =>
                                      {
                                          Second fine = x;
                                          Metre alsoFine = x;
                                          return true;
                                      }).ToArray();
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(SpanTextAndLine),
            Is.EquivalentTo(new[] { "QNT002 x 10" }));
    }

    [Test]
    public async Task LambdaParametersWithOneNameKeepTheirOwnWrittenAlias()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void First()
                                  {
                                      Func<Metre, Metre> f = x => { Second bad = x; return x; };
                                  }

                                  internal static void Second2()
                                  {
                                      Func<Second, Second> g = x => { Metre bad = x; return x; };
                                  }

                                  internal static void Both()
                                  {
                                      Func<Metre, Metre> f = x => { Metre ok = x; return x; };
                                      Func<Second, Second> g = x => { Second ok = x; return x; };
                                      Func<Metre, Second> h = x => { Second bad = x; return 0f; };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(SpanTextAndLine),
            Is.EquivalentTo(new[] { "QNT002 x 6", "QNT002 x 11", "QNT002 x 18" }));
    }

    [Test]
    public async Task NestedLambdaParametersShadowTheOuterName()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run()
                                  {
                                      Func<Metre, Func<Second, Second>> f = x =>
                                      {
                                          Second outerBefore = x;
                                          Func<Second, Second> g = x =>
                                          {
                                              Metre inner = x;
                                              Second innerOk = x;
                                              return x;
                                          };
                                          Second outerAfter = x;
                                          Metre outerOk = x;
                                          return g;
                                      };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(SpanTextAndLine),
            Is.EquivalentTo(new[] { "QNT002 x 8", "QNT002 x 11", "QNT002 x 15" }));
    }

    [Test]
    public async Task LambdaParametersInSeparateTreesKeepTheirOwnQuantities()
    {
        const int count = 24;
        var sources = new List<string>();
        for (var index = 0; index < count; index++)
        {
            var body = (index % 3) switch
            {
                0 => "Func<Metre, Metre> f = x => { Second bad = x; Metre ok = x; return x; };",
                1 => "Func<Second, Second> f = x => { Metre bad = x; Second ok = x; return x; };",
                _ => "var f = new[] { 1f }.Where(x => { Second ok = x; Metre alsoOk = x; return x > 0; });"
            };

            sources.Add(
                $$"""
                  using System;
                  using System.Linq;

                  internal static class Physics{{index}}
                  {
                      internal static void Run() { {{body}} }
                  }
                  """);
        }

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeTrees(sources, Catalog);

        var expected = Enumerable.Range(0, count).Where(index => index % 3 != 2).Select(index => $"T{index}.cs QNT002 x");
        Assert.That(
            diagnostics.Select(diagnostic => $"{Path.GetFileName(diagnostic.Location.SourceTree!.FilePath)} {diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EquivalentTo(expected));
    }

    [Test]
    public async Task PatternsReadQuantityAttributesAndExtensionDeconstruct()
    {
        const string source = """
                              using Magnitudo;

                              internal sealed class Reading
                              {
                                  [Quantity("temperature")] internal float Temp { get; init; }
                                  internal Second Start { get; init; }
                              }

                              internal sealed class Plain
                              {
                                  internal void Deconstruct(out float a, out float b)
                                  {
                                      a = 0f;
                                      b = 0f;
                                  }
                              }

                              internal sealed class Ext { }

                              internal static class ExtensionMethods
                              {
                                  internal static void Deconstruct(this Ext ext, out Metre length, out Second time)
                                  {
                                      length = default;
                                      time = default;
                                  }
                              }

                              internal static class Physics
                              {
                                  internal static void Run(Reading r, Plain plain, Ext ext, object obj)
                                  {
                                      if (r is { Temp: Kelvin ok }) { }
                                      if (r is { Temp: Metre bad }) { }
                                      if (r is { Start: Second fine }) { }
                                      if (plain is (Metre a, Second b)) { }
                                      if (ext is (Metre c, Second d)) { }
                                      if (ext is (Second e, Metre f)) { }
                                      if (obj is Reading { Start: Second g }) { }
                                      switch (ext)
                                      {
                                          case (Second h, Second i):
                                              break;
                                      }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 Metre", "QNT002 Second", "QNT002 Metre", "QNT002 Second" }));
    }

    [Test]
    public async Task DelegateTargetsCoverFieldsAssignmentsAndInvocations()
    {
        const string source = """
                              using System;

                              internal sealed class Holder
                              {
                                  internal Func<Kelvin> Read = () => default(Kelvin);
                                  internal Func<Metre, Second> Convert { get; set; } = m => 0f;
                              }

                              internal static class Physics
                              {
                                  internal static void Run(Holder holder, Pascal pressure)
                                  {
                                      Kelvin ok = holder.Read();
                                      Pascal bad = holder.Read();
                                      Func<Metre, Second> local;
                                      local = m =>
                                      {
                                          Second s = m;
                                          return pressure;
                                      };
                                      var inferred = () => pressure;
                                      Func<Kelvin> viaCast = (Func<Kelvin>)(() => pressure);
                                      Func<Kelvin> viaTernary = pressure > 0f ? () => pressure : () => pressure;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[]
            {
                "QNT002 holder.Read()", "QNT002 m", "QNT004 pressure", "QNT004 pressure", "QNT004 pressure",
                "QNT004 pressure"
            }));
    }

    [Test]
    public async Task ParamsArgumentsAreCheckedAgainstTheElementQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static Metre Sum(params Metre[] values) => 0f;

                                  internal static void Valid(Metre a, Metre b, Metre[] all)
                                  {
                                      Sum(a, b);
                                      Sum();
                                      Sum(all);
                                      Sum(a, 1f);
                                  }

                                  internal static void Invalid(Metre a, Second t, float raw)
                                  {
                                      Sum(a, t);
                                      Sum(raw);
                                  }

                                  internal static void Collections(Pascal[] pressures)
                                  {
                                      Sum(pressures);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Count(item => item.Id == "QNT003"), Is.EqualTo(3));
        Assert.That(diagnostics.Select(item => item.Id).Distinct(), Is.EquivalentTo(new[] { "QNT003" }));
    }

    [Test]
    public async Task YieldReturnIsCheckedAgainstTheElementQuantity()
    {
        const string source = """
                              using System.Collections.Generic;

                              internal static class Physics
                              {
                                  internal static IEnumerable<Metre> Valid(Metre a)
                                  {
                                      yield return a;
                                      yield return 1f;
                                  }

                                  internal static IEnumerable<Metre> Invalid(Second t, float raw)
                                  {
                                      yield return t;
                                      yield return raw;
                                  }

                                  internal static IEnumerator<Metre> Enumerator(Second t)
                                  {
                                      yield return t;
                                  }

                                  [return: Magnitudo.ElementQuantity("length")]
                                  internal static IEnumerable<float> Attributed(Second t)
                                  {
                                      yield return t;
                                  }

                                  internal static IEnumerable<float> Plain(Second t)
                                  {
                                      yield return t;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Count(item => item.Id == "QNT004"), Is.EqualTo(4));
        Assert.That(diagnostics.Select(item => item.Id).Distinct(), Is.EquivalentTo(new[] { "QNT004" }));
    }

    [Test]
    public async Task YieldReturnInAsyncEnumerableAndLocalFunctionIsChecked()
    {
        const string source = """
                              using System.Collections.Generic;

                              internal static class Physics
                              {
                                  internal static async IAsyncEnumerable<Metre> Stream(Second t)
                                  {
                                      yield return t;
                                      await System.Threading.Tasks.Task.CompletedTask;
                                  }

                                  internal static void Local(Second t)
                                  {
                                      IEnumerable<Metre> Inner()
                                      {
                                          yield return t;
                                      }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Count(item => item.Id == "QNT004"), Is.EqualTo(2));
        Assert.That(diagnostics.Select(item => item.Id).Distinct(), Is.EquivalentTo(new[] { "QNT004" }));
    }

    [Test]
    public async Task InterfacePropertyQuantityAppliesToImplementingProperty()
    {
        const string source = """
                              using Magnitudo;

                              internal interface IShape
                              {
                                  [Quantity("length")] float Width { get; }
                              }

                              internal sealed class Box : IShape
                              {
                                  public float Width => 1f;
                              }

                              internal static class C
                              {
                                  internal static Second Run(Box box)
                                  {
                                      return box.Width;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "QNT004" }));
    }

    [Test]
    public async Task ImplicitInterfaceMethodReturnIsInherited()
    {
        const string source = """
                              internal interface IClock
                              {
                                  Second Now();
                              }

                              internal sealed class Clock : IClock
                              {
                                  public float Now() => 1f;
                              }

                              internal static class C
                              {
                                  internal static Metre Run(Clock clock)
                                  {
                                      return clock.Now();
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "QNT004" }));
    }

    [Test]
    public async Task ExplicitInterfaceImplementationInheritsReturnAndParameter()
    {
        const string source = """
                              internal interface IMover
                              {
                                  Second Move(Metre distance);
                              }

                              internal sealed class Mover : IMover
                              {
                                  float IMover.Move(float distance)
                                  {
                                      Second t = distance;
                                      return distance;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 distance", "QNT004 distance" }));
    }

    [Test]
    public async Task OverrideChecksReturnStatementsAgainstTheVirtualMethod()
    {
        const string source = """
                              internal class Base
                              {
                                  public virtual Metre Size() => 1f;
                              }

                              internal sealed class Derived : Base
                              {
                                  public override float Size()
                                  {
                                      Second t = default;
                                      return t;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "QNT004" }));
    }

    [Test]
    public async Task OverrideInheritsParameterQuantity()
    {
        const string source = """
                              internal class Base
                              {
                                  public virtual void Move(Metre distance) { }
                              }

                              internal sealed class Derived : Base
                              {
                                  public override void Move(float distance)
                                  {
                                      Second t = distance;
                                  }
                              }

                              internal static class C
                              {
                                  internal static void Run(Derived d, Second time, Metre length)
                                  {
                                      d.Move(time);
                                      d.Move(length);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EquivalentTo(new[] { "QNT002 distance", "QNT003 time" }));
    }

    [Test]
    public async Task QuantityIsInheritedThroughAMultiLevelOverrideChain()
    {
        const string source = """
                              internal class A
                              {
                                  public virtual Metre Size(Metre x) => x;
                              }

                              internal class B : A
                              {
                                  public override Metre Size(Metre x) => x;
                              }

                              internal sealed class C : B
                              {
                                  public override float Size(float x) => x;
                              }

                              internal static class Use
                              {
                                  internal static Second Run(C c, Second t)
                                  {
                                      c.Size(t);
                                      return c.Size(default);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(item => item.Id), Is.EquivalentTo(new[] { "QNT003", "QNT004" }));
    }

    [Test]
    public async Task OverrideInheritsAsyncAndElementQuantities()
    {
        const string source = """
                              using System.Threading.Tasks;
                              using Magnitudo;

                              internal class Base
                              {
                                  public virtual Task<Metre> Load() => Task.FromResult<Metre>(1f);

                                  [return: ElementQuantity("length")]
                                  public virtual float[] Samples() => new float[1];
                              }

                              internal sealed class Derived : Base
                              {
                                  public override async Task<float> Load()
                                  {
                                      Second t = default;
                                      return t;
                                  }

                                  public override float[] Samples()
                                  {
                                      Second[] times = new Second[1];
                                      return times;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "QNT004", "QNT004" }));
    }

    [Test]
    public async Task ConflictingOverrideReportsQnt010()
    {
        const string source = """
                              internal class Base
                              {
                                  public virtual Metre Size(Metre x) => x;
                              }

                              internal sealed class Derived : Base
                              {
                                  public override Second Size(Second x) => x;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var reported = diagnostics.Where(item => item.Id == "QNT010").ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(
                reported.Select(item => $"{SpanText(item)} {item.GetMessage()}"),
                Is.EqualTo(new[]
                {
                    "Second 'Derived.Size' has quantity 'time' (Second), but 'Base.Size' declares 'length' (Metre)",
                    "Second 'Derived.Size.x' has quantity 'time' (Second), but 'Base.Size.x' declares 'length' (Metre)"
                }));
            Assert.That(reported.All(item => item.Severity == DiagnosticSeverity.Warning), Is.True);
        });
    }

    [Test]
    public async Task ConflictingInterfaceImplementationReportsQnt010()
    {
        const string source = """
                              using Magnitudo;

                              internal interface IShape
                              {
                                  [Quantity("length")] float Width { get; }
                              }

                              internal sealed class Box : IShape
                              {
                                  public Second Width => 1f;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Where(item => item.Id == "QNT010").Select(item => SpanText(item)),
            Is.EqualTo(new[] { "Second" }));
    }

    [Test]
    public async Task MatchingQuantitiesDoNotReportQnt010()
    {
        const string source = """
                              internal interface IShape
                              {
                                  Metre Width(Metre x);
                              }

                              internal class Base : IShape
                              {
                                  public virtual Metre Width(Metre x) => x;
                              }

                              internal sealed class Derived : Base
                              {
                                  public override Metre Width(Metre x) => x;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task GenericInterfaceImplementationInheritsTheWrittenArgument()
    {
        const string source = """
                              internal interface IShape<T>
                              {
                                  T Width { get; }
                              }

                              internal sealed class Box : IShape<Metre>
                              {
                                  public float Width => 1f;
                              }

                              internal static class Use
                              {
                                  internal static void Run(Box box)
                                  {
                                      Second s = box.Width;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task GenericBaseOverrideInheritsTheWrittenArgument()
    {
        const string source = """
                              internal class B<T>
                              {
                                  public virtual T Get() => default!;
                              }

                              internal sealed class D : B<Metre>
                              {
                                  public override float Get()
                                  {
                                      Second t = default;
                                      return t;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "QNT004" }));
    }

    [Test]
    public async Task GenericBaseThroughAnIntermediateTypeIsProjected()
    {
        const string source = """
                              internal class B<T>
                              {
                                  public virtual T Get() => default!;
                              }

                              internal class Mid<U> : B<U>
                              {
                              }

                              internal sealed class D : Mid<Metre>
                              {
                                  public override Second Get() => default;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Where(item => item.Id == "QNT010").Select(item => SpanText(item)), Is.EqualTo(new[] { "Second" }));
    }

    [Test]
    public async Task OverrideOfGenericBaseWithAnotherQuantityReportsQnt010()
    {
        const string source = """
                              internal class B<T>
                              {
                                  public virtual T Get() => default!;
                              }

                              internal sealed class D : B<Metre>
                              {
                                  public override Second Get() => default;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var reported = diagnostics.Where(item => item.Id == "QNT010").ToArray();
        Assert.That(
            reported.Select(item => $"{SpanText(item)} {item.GetMessage()}"),
            Is.EqualTo(new[]
            {
                "Second 'D.Get' has quantity 'time' (Second), but 'B.Get' declares 'length' (Metre)"
            }));
    }

    [Test]
    public async Task OverrideOfGenericBaseWithTheSameQuantityDoesNotReportQnt010()
    {
        const string source = """
                              internal class B<T>
                              {
                                  public virtual T Get() => default!;
                              }

                              internal sealed class D : B<Metre>
                              {
                                  public override Metre Get() => default;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task OverrideOfTupleReturnReportsQnt010AtTheElement()
    {
        const string source = """
                              internal class B
                              {
                                  public virtual (Metre, Metre) Pair() => default;
                              }

                              internal sealed class D : B
                              {
                                  public override (Metre, Second) Pair() => default;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var reported = diagnostics.Where(item => item.Id == "QNT010").ToArray();
        Assert.That(
            reported.Select(item => item.GetMessage()),
            Is.EqualTo(new[]
            {
                "'D.Pair' has quantity 'time' (Second), but 'B.Pair' declares 'length' (Metre)"
            }));
    }

    [Test]
    public async Task CovariantReturnComparesLikeAnOverride()
    {
        const string source = """
                              internal class B
                              {
                                  public virtual Metre[] Get() => default!;
                              }

                              internal sealed class D : B
                              {
                                  public override Second[] Get() => default!;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Where(item => item.Id == "QNT010").Select(item => item.GetMessage()),
            Is.EqualTo(new[]
            {
                "'D.Get' has quantity 'elements of time' (Second), but 'B.Get' declares 'elements of length' (Metre)"
            }));
    }

    [Test]
    public async Task PartialPropertyReadsTheQuantityOfItsDefinition()
    {
        const string source = """
                              internal partial class Box
                              {
                                  public partial Metre Width { get; }
                              }

                              internal partial class Box
                              {
                                  public partial float Width => 1f;
                              }

                              internal static class Use
                              {
                                  internal static void Run(Box box)
                                  {
                                      Second s = box.Width;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task PartialPropertyReadsTheQuantityWhenBothPartsWriteIt()
    {
        const string source = """
                              internal partial class Box
                              {
                                  public partial Metre Width => 1f;
                              }

                              internal partial class Box
                              {
                                  public partial Metre Width { get; }
                              }

                              internal static class Use
                              {
                                  internal static void Run(Box box)
                                  {
                                      Second s = box.Width;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task PartialPropertyReadsTheDefinitionWhenTheImplementationComesFirst()
    {
        const string source = """
                              internal partial class Box
                              {
                                  public partial float Width => 1f;
                              }

                              internal partial class Box
                              {
                                  public partial Metre Width { get; }
                              }

                              internal static class Use
                              {
                                  internal static void Run(Box box)
                                  {
                                      Second s = box.Width;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task DisagreeingInterfacesGiveTheFirstQuantityWithoutQnt010()
    {
        const string source = """
                              internal interface IA
                              {
                                  Metre Get();
                              }

                              internal interface IB
                              {
                                  Second Get();
                              }

                              internal sealed class Both : IA, IB
                              {
                                  public float Get() => 1f;
                              }

                              internal static class C
                              {
                                  internal static Second Run(Both both)
                                  {
                                      return both.Get();
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "QNT004" }));
    }

    [Test]
    public async Task BaseQuantityFromMetadataAttributesIsInherited()
    {
        MetadataReference library = CompileLibrary(
            """
            using Magnitudo;

            public class Base
            {
                [Quantity("length")] public virtual float Width => 1f;

                [return: Quantity("length")]
                public virtual float Size([Quantity("length")] float x) => x;
            }
            """,
            Catalog);

        const string source = """
                              internal sealed class Derived : Base
                              {
                                  public override float Width => 2f;

                                  public override float Size(float x)
                                  {
                                      Second t = x;
                                      return t;
                                  }
                              }

                              internal static class C
                              {
                                  internal static Second Run(Derived d)
                                  {
                                      return d.Width;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog, library);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EquivalentTo(new[] { "QNT002 x", "QNT004 t", "QNT004 d.Width" }));
    }

    [Test]
    public async Task ParamsCollectionArgumentsAreCheckedAgainstTheElementQuantity()
    {
        const string source = """
                              using System;
                              using System.Collections.Generic;

                              internal static class Physics
                              {
                                  private static void Span(params ReadOnlySpan<Metre> values) { }
                                  private static void Sequence(params IEnumerable<Metre> values) { }
                                  private static void Many(params List<Metre> values) { }

                                  internal static void Valid(Metre a, Metre b, Metre[] all)
                                  {
                                      Span(a, b);
                                      Span();
                                      Span(all);
                                      Span(a, 1f);
                                      Sequence(a, b);
                                      Many(a, b);
                                  }

                                  internal static void Invalid(Metre a, Second t, float raw)
                                  {
                                      Span(a, t);
                                      Span(raw);
                                      Sequence(a, t);
                                      Many(t, a);
                                  }

                                  internal static void Collections(Pascal[] pressures)
                                  {
                                      Span(pressures);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EquivalentTo(new[] { "QNT003 t", "QNT003 raw", "QNT003 t", "QNT003 t", "QNT003 pressures" }));
    }

    [Test]
    public async Task CollectionExpressionElementsAreCheckedAgainstTheTarget()
    {
        const string source = """
                              using System;
                              using System.Collections.Generic;

                              internal static class Physics
                              {
                                  private static void Take(Metre[] values) { }
                                  private static void TakeSpan(ReadOnlySpan<Metre> values) { }
                                  private static Metre[] Wrong(Second t) => [t];
                                  private static List<Metre> WrongBlock(Second t) { return [t]; }
                                  private static Metre[] Right(Metre l) => [l, 1f];

                                  internal static void Valid(Metre l, float raw, Metre[] metres, float[] plain)
                                  {
                                      Metre[] a = [l, raw, 0f];
                                      List<Metre> b = [l];
                                      ReadOnlySpan<Metre> c = [..metres, l];
                                      Metre[] empty = [];
                                      Take([l, l]);
                                      TakeSpan([..plain]);
                                  }

                                  internal static void Invalid(Metre l, Second t, Second[] others)
                                  {
                                      Metre[] a = [l, t];
                                      List<Metre> b = [t];
                                      ReadOnlySpan<Metre> c = [..others, l];
                                      Metre[] d;
                                      d = [t];
                                      Take([t]);
                                      TakeSpan([l, t]);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT004 t", "QNT004 t", "QNT002 t", "QNT002 t", "QNT002 others", "QNT002 t", "QNT003 t",
                    "QNT003 t"
                }));
    }

    [Test]
    public async Task CollectionExpressionTakesTheElementQuantityOfItsCast()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre a, Metre b)
                                  {
                                      foreach (var x in (Metre[])[a, b])
                                      {
                                          Second t = x;
                                      }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 x" }));
    }

    [Test]
    public async Task ArrayInitializerElementsAreCheckedAgainstTheArrayType()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Valid(Metre l, float raw)
                                  {
                                      Metre[] a = new Metre[] { l, raw, 1f };
                                      Metre[] b = { l };
                                      var c = new[] { l, raw };
                                  }

                                  internal static Metre[] Invalid(Metre l, Second t)
                                  {
                                      Metre[] a = new Metre[] { l, t };
                                      Metre[] b = { t };
                                      return new Metre[] { t };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 t", "QNT002 t", "QNT004 t" }));
    }

    [Test]
    public async Task PlainTupleElementFollowsTheScalarRule()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void Take((Metre, float) value) { }

                                  private static (Metre, float) Wrong(Metre d, Second t) => (d, t);
                                  private static (Metre, float) Right(Metre d, float raw) => (d, raw);

                                  internal static void Valid(Metre d, Second t, float raw)
                                  {
                                      (Metre, float) a = (d, raw);
                                      (Metre, float) b = (d, 1f);
                                      (Metre, float) c = (d, d / d);
                                      Take((d, t));
                                      float scalarArgument = raw;
                                  }

                                  internal static void Invalid(Metre d, Second t)
                                  {
                                      (Metre Distance, float Raw) a = (d, t);
                                      (Metre, Second) pair = (d, t);
                                      (Metre, float) b = pair;
                                      (Metre, float) c;
                                      c = (d, d);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EquivalentTo(new[] { "QNT004 t", "QNT002 t", "QNT002 pair", "QNT002 d" }));
    }

    [Test]
    public async Task DeclarationUnderNotAndAndPatternsKeepsTheInputQuantity()
    {
        const string source = """
                              internal sealed class Box
                              {
                                  public Metre Length;
                                  public Second Width;
                              }

                              internal static class Physics
                              {
                                  internal static void Valid(Metre? l, Box box)
                                  {
                                      if (l is not Metre a) { return; }
                                      if (l is (Metre b and > 0)) { }
                                      if (box is { Length: Metre c } and { Width: > 0 }) { }
                                      if (box is { Width: Second d and > 0 }) { }
                                  }

                                  internal static void Invalid(Second? t, Box box)
                                  {
                                      if (t is not Metre a) { return; }
                                      if (t is (Metre b and > 0)) { }
                                      if (box is { Length: Second c } and { Width: > 0 }) { }
                                      if (box is { Length: (Second d and > 0) }) { }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 Metre", "QNT002 Metre", "QNT002 Second", "QNT002 Second" }));
    }

    [Test]
    public async Task ArgumentLambdaIsCheckedAgainstTheWrittenDelegateType()
    {
        const string source = """
                              using System;

                              internal delegate Metre Measure();

                              internal static class Physics
                              {
                                  private static void Run(Func<Metre> f) { }
                                  private static void Convert(Func<Metre, Second> f) { }
                                  private static void Declared<T>(Func<T, Metre> f) { }
                                  private static void Named(Measure m) { }
                                  private static T Apply<T>(Func<T> f) => f();

                                  internal static void Valid(Metre d, Second t)
                                  {
                                      Run(() => d);
                                      Convert(m => t);
                                      Declared((float x) => d);
                                      Named(() => d);
                                      Second derived = Apply(() => t);
                                      Metre viaInference = Apply(() => d);
                                  }

                                  internal static void Invalid(Metre d, Second t)
                                  {
                                      Run(() => t);
                                      Convert(m => { Second s = m; return t; });
                                      Declared((float x) => t);
                                      Named(() => t);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT004 t", "QNT002 m", "QNT004 t", "QNT004 t" }));
    }

    [Test]
    public async Task NestedCollectionLiteralsAreCheckedAtEveryLevel()
    {
        const string source = """
                              using System.Collections.Generic;

                              internal static class Physics
                              {
                                  private static void Take(Metre[][] values) { }

                                  internal static void Valid(Metre length, float raw)
                                  {
                                      Metre[][] a = [[length]];
                                      Metre[][] b = [[length, raw], []];
                                      float[][] c = [[raw]];
                                      Take([[length]]);
                                      Metre[,] m = { { length } };
                                  }

                                  internal static void Invalid(Metre length, Second time)
                                  {
                                      Metre[][] n = [[time]];
                                      float[][] g = [[length]];
                                      Take([[time]]);
                                      Metre[,] m = { { time } };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}").ToArray(),
            Is.EqualTo(new[] { "QNT002 time", "QNT002 length", "QNT003 time", "QNT002 time" }));
    }

    [Test]
    public async Task ImplicitArraysAndStackallocTakeTheirElementFromTheTarget()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Valid(Metre length, float raw)
                                  {
                                      var a = new[] { length };
                                      Metre[] b = new[] { length, raw };
                                      Span<Metre> c = stackalloc Metre[] { length };
                                      Span<Metre> d = stackalloc[] { length };
                                      Second[] e = [];
                                  }

                                  internal static void Invalid(Metre length, Second time)
                                  {
                                      var a = new[] { length };
                                      Second[] s = a;
                                      Metre[] b = new[] { time };
                                      Span<Metre> c = stackalloc Metre[] { time };
                                      Span<Metre> d = stackalloc[] { time };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}").ToArray(),
            Is.EqualTo(new[] { "QNT002 a", "QNT002 time", "QNT002 time", "QNT002 time" }));
    }

    [Test]
    public async Task CollectionLiteralsInConditionalsAndIteratorsAreChecked()
    {
        const string source = """
                              using System.Collections.Generic;

                              internal static class Physics
                              {
                                  private static IEnumerable<Metre[]> Valid(Metre length)
                                  {
                                      yield return [length];
                                  }

                                  private static IEnumerable<Metre[]> Invalid(Second time)
                                  {
                                      yield return [time];
                                  }

                                  internal static void Run(bool flag, Metre length, Second time)
                                  {
                                      List<Metre> good = flag ? [length] : [length];
                                      List<Metre> xs = flag ? [time] : [length];
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}").ToArray(),
            Is.EqualTo(new[] { "QNT004 time", "QNT002 time" }));
    }

    [Test]
    public async Task MethodGroupReturnFollowsThePlainRuleAndComparesTuplesByPosition()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  private static Metre GetMetre() => 0f;
                                  private static (Metre, Second) GetMetreSecond() => (0f, 0f);
                                  private static (Second, Metre) GetSecondMetre() => (0f, 0f);

                                  internal static void Valid()
                                  {
                                      Func<Metre> a = GetMetre;
                                      Func<(Metre, Second)> b = GetMetreSecond;
                                      var d = GetMetre;
                                  }

                                  internal static void Invalid()
                                  {
                                      Func<float> f = GetMetre;
                                      Func<(float, float)> c = GetMetreSecond;
                                      Func<(Metre, Second)> g = GetSecondMetre;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}").ToArray(),
            Is.EqualTo(
                new[]
                {
                    "QNT004 GetMetre", "QNT004 GetMetreSecond", "QNT004 GetMetreSecond", "QNT004 GetSecondMetre",
                    "QNT004 GetSecondMetre"
                }));
    }

    [Test]
    public async Task MethodGroupConvertsToFunctionPointerWithTheDeclaredSignature()
    {
        const string source = """
                              internal static unsafe class Physics
                              {
                                  private static Metre GetMetre() => 0f;

                                  internal static void Valid()
                                  {
                                      delegate*<Metre> p = &GetMetre;
                                  }

                                  internal static void Invalid()
                                  {
                                      delegate*<Second> p = &GetMetre;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}").ToArray(),
            Is.EqualTo(new[] { "QNT004 GetMetre" }));
    }

    [Test]
    public async Task CallThroughAFunctionPointerChecksTheParameters()
    {
        const string source = """
                              internal static unsafe class Physics
                              {
                                  private static Second Measure(Metre length) => 0f;
                                  private static Metre Combine(Second time, Metre length) => length;

                                  internal static void Use(
                                      delegate*<Metre, Second> p, delegate*<float, float> plain,
                                      delegate*<Second, Metre, Metre> pair, Metre h, Second t, float raw)
                                  {
                                      p(h);
                                      p(t);
                                      p(raw);
                                      plain(t);
                                      pair(t, h);
                                      pair(h, t);
                                      delegate*<Metre, Second> local = &Measure;
                                      local(t);
                                      delegate*<Second, Metre, Metre> combine = &Combine;
                                      combine(t, h);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT003 t", "QNT003 raw", "QNT003 h", "QNT003 t", "QNT003 t" }));

        Assert.That(
            diagnostics[0].GetMessage(),
            Is.EqualTo("Argument has quantity 'time' (Second), but parameter '#1' requires 'length' (Metre)"));
    }

    [Test]
    public async Task CallThroughAFunctionPointerReturnsTheDeclaredQuantity()
    {
        const string source = """
                              internal static unsafe class Physics
                              {
                                  private static void TakeMetre(Metre length) { }
                                  private static void TakeSecond(Second time) { }

                                  internal static void Valid(
                                      delegate*<Metre, Second> p, delegate*<Metre, float> plain, Metre h)
                                  {
                                      Second a = p(h);
                                      var b = p(h);
                                      Second c = b;
                                      Second d = p(h) * 2f;
                                      TakeSecond(p(h));
                                      float e = plain(h);
                                  }

                                  internal static void Invalid(delegate*<Metre, Second> p, Metre h)
                                  {
                                      Metre a = p(h);
                                      var b = p(h);
                                      Metre c = b;
                                      Metre d = p(h) * 2f;
                                      TakeMetre(p(h));
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 p(h)", "QNT002 b", "QNT002 p(h) * 2f", "QNT003 p(h)" }));
    }

    [Test]
    public async Task FunctionPointerAssignmentComparesThePositions()
    {
        const string source = """
                              internal static unsafe class Physics
                              {
                                  internal static void Use(
                                      delegate*<Metre, Second> a, delegate*<Metre, Second> same,
                                      delegate*<Second, Second> otherParameter, delegate*<Metre, Metre> otherReturn,
                                      delegate*<float, float> plain)
                                  {
                                      a = same;
                                      a = plain;
                                      plain = a;
                                      a = otherParameter;
                                      a = otherReturn;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 a = otherParameter", "QNT002 a = otherReturn" }));
    }

    [Test]
    public async Task FunctionPointerMismatchNamesThePosition()
    {
        const string source = """
                              internal static unsafe class Physics
                              {
                                  internal static void Use(
                                      delegate*<Metre, Second> p, delegate*<Second, Second> parameterTarget,
                                      delegate*<Metre, Metre> returnTarget)
                                  {
                                      parameterTarget = p;
                                      returnTarget = p;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => item.GetMessage()),
            Is.EqualTo(
                new[]
                {
                    "Cannot assign 'parameter #1 of length' (Metre) to 'parameter #1 of time' (Second)",
                    "Cannot assign 'return of time' (Second) to 'return of length' (Metre)"
                }));
    }

    [Test]
    public async Task GenericTypeMismatchNamesTheTypeArgumentUnlessItIsAnElement()
    {
        const string source = """
                              using System.Collections.Generic;
                              using System.Threading.Tasks;

                              internal sealed class Vec<T> { }

                              internal static class Physics
                              {
                                  internal static void Use(
                                      Vec<Metre> vec, Task<Metre> task, KeyValuePair<Metre, Second> pair,
                                      Dictionary<Metre, Second> map, List<Metre> list, Metre[] array,
                                      (Metre, Second) tuple)
                                  {
                                      Vec<Second> a = vec;
                                      Task<Second> b = task;
                                      KeyValuePair<Second, Second> c = pair;
                                      Dictionary<Second, Second> d = map;
                                      Dictionary<Metre, Metre> e = map;
                                      List<Second> f = list;
                                      Second[] g = array;
                                      (Second, Second) h = tuple;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => item.GetMessage()),
            Is.EqualTo(
                new[]
                {
                    "Cannot assign 'type argument T of length' (Metre) to 'type argument T of time' (Second)",
                    "Cannot assign 'type argument TResult of length' (Metre) " +
                    "to 'type argument TResult of time' (Second)",
                    "Cannot assign 'type argument TKey of length' (Metre) to 'type argument TKey of time' (Second)",
                    "Cannot assign 'type argument TKey of length' (Metre) to 'type argument TKey of time' (Second)",
                    "Cannot assign 'type argument TValue of time' (Second) " +
                    "to 'type argument TValue of length' (Metre)",
                    "Cannot assign 'elements of length' (Metre) to 'elements of time' (Second)",
                    "Cannot assign 'elements of length' (Metre) to 'elements of time' (Second)",
                    "Cannot assign 'length' (Metre) to 'time' (Second)"
                }));
    }

    [Test]
    public async Task DelegateMismatchNamesTheParameterOrTheReturn()
    {
        const string source = """
                              using System;

                              internal delegate T Twice<T>(T value);

                              internal static class Physics
                              {
                                  internal static void Use(
                                      Func<Metre> func, Action<Metre> action, Func<Metre, Second> pair,
                                      Predicate<Metre> predicate, Twice<Metre> twice)
                                  {
                                      Func<Second> a = func;
                                      Action<Second> b = action;
                                      Func<Second, Second> c = pair;
                                      Func<Metre, Metre> d = pair;
                                      Predicate<Second> e = predicate;
                                      Twice<Second> f = twice;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => item.GetMessage()),
            Is.EqualTo(
                new[]
                {
                    "Cannot assign 'return of length' (Metre) to 'return of time' (Second)",
                    "Cannot assign 'parameter #1 of length' (Metre) to 'parameter #1 of time' (Second)",
                    "Cannot assign 'parameter #1 of length' (Metre) to 'parameter #1 of time' (Second)",
                    "Cannot assign 'return of time' (Second) to 'return of length' (Metre)",
                    "Cannot assign 'parameter #1 of length' (Metre) to 'parameter #1 of time' (Second)",
                    "Cannot assign 'return of length' (Metre) to 'return of time' (Second)"
                }));
    }

    [Test]
    public async Task BaseConflictMessageNamesThePosition()
    {
        const string source = """
                              using System;
                              using System.Collections.Generic;

                              internal class B
                              {
                                  public virtual Func<Metre> Get() => default!;
                                  public virtual Dictionary<Metre, int> Map() => default!;
                                  public virtual (Metre, Metre) Pair() => default;
                                  public virtual Metre[] Many() => default!;
                              }

                              internal sealed class D : B
                              {
                                  public override Func<Second> Get() => default!;
                                  public override Dictionary<Second, int> Map() => default!;
                                  public override (Metre, Second) Pair() => default;
                                  public override Second[] Many() => default!;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Where(item => item.Id == "QNT010").Select(item => item.GetMessage()),
            Is.EqualTo(
                new[]
                {
                    "'D.Get' has quantity 'return of time' (Second), but 'B.Get' declares 'return of length' (Metre)",
                    "'D.Map' has quantity 'type argument TKey of time' (Second), " +
                    "but 'B.Map' declares 'type argument TKey of length' (Metre)",
                    "'D.Pair' has quantity 'time' (Second), but 'B.Pair' declares 'length' (Metre)",
                    "'D.Many' has quantity 'elements of time' (Second), " +
                    "but 'B.Many' declares 'elements of length' (Metre)"
                }));
    }

    [Test]
    public async Task FixedStatementPointsAtTheElementsOfItsSource()
    {
        const string source = """
                              using System;

                              internal struct Holder
                              {
                                  internal Metre Length;
                              }

                              internal static unsafe class Physics
                              {
                                  internal static void Valid(
                                      Metre[] lengths, Span<Metre> span, float[] raws, ref Holder holder, string text)
                                  {
                                      fixed (Metre* p = lengths) { Metre a = *p; }
                                      fixed (Metre* p = span) { Metre a = p[1]; }
                                      fixed (Metre* p = &holder.Length) { Metre a = *p; }
                                      fixed (Metre* p = &lengths[0], q = &lengths[1]) { Metre a = *q; }
                                      fixed (Metre* p = raws) { }
                                      fixed (float* p = lengths) { Second a = *p; }
                                      fixed (char* p = text) { }
                                  }

                                  internal static void Invalid(
                                      Metre[] lengths, Second[] times, Span<Metre> span, ref Holder holder)
                                  {
                                      fixed (Metre* p = lengths) { Second a = *p; }
                                      fixed (Metre* p = span) { Second a = p[1]; }
                                      fixed (Metre* p = &holder.Length) { Second a = *p; }
                                      fixed (Metre* p = times) { }
                                      fixed (Metre* p = &times[0]) { }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 *p", "QNT002 p[1]", "QNT002 *p", "QNT002 times", "QNT002 &times[0]" }));

        Assert.That(
            diagnostics[3].GetMessage(),
            Is.EqualTo("Cannot assign 'pointee of time' (Second) to 'pointee of length' (Metre)"));
    }

    [Test]
    public async Task PointerAssignmentComparesThePointee()
    {
        const string source = """
                              internal static unsafe class Physics
                              {
                                  internal static void Use(Metre* lengths, Second* times, float* raws)
                                  {
                                      Metre* a = lengths;
                                      Metre* b = times;
                                      Metre* c = raws;
                                      float* d = lengths;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(item => $"{item.Id} {SpanText(item)}"), Is.EqualTo(new[] { "QNT002 times" }));
    }

    [Test]
    public async Task PointerCastComparesThePointee()
    {
        const string source = """
                              internal static unsafe class Physics
                              {
                                  internal static void Use(Metre* lengths, Second* times, float* raws)
                                  {
                                      var a = (Metre*)lengths;
                                      var b = (Second*)lengths;
                                      var c = (Metre*)raws;
                                      var d = (Metre*)(void*)times;
                                      void* stored = times;
                                      var e = (Metre*)stored;
                                      var f = (Metre*)(nint)times;
                                      var g = (Metre*)(long)times;
                                      var h = (Metre*)(byte*)times;
                                  }

                                  internal static void Functions(
                                      delegate*<Second, Second> seconds, delegate*<Metre, Metre> lengths)
                                  {
                                      var i = (delegate*<Metre, Metre>)(nint)seconds;
                                      var j = (delegate*<Metre, Metre>)lengths;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT008 (Second*)lengths",
                    "QNT008 (Metre*)(void*)times",
                    "QNT008 (Metre*)(byte*)times"
                }));
    }

    [Test]
    public async Task LaterLambdaKeepsTheTypeArgumentThatAnArgumentBound()
    {
        const string source = """
                              using System;
                              using System.Linq;

                              internal static class Physics
                              {
                                  private static void Take(Metre length) { }

                                  private static void Fold<T>(T seed, Func<T, T> step, Action<T> sink) { }

                                  internal static void Invalid(Metre length, Metre[] lengths)
                                  {
                                      Fold(length, s => s * s, s => Take(s));
                                      lengths.Aggregate((Metre)0, (acc, x) => acc * x, acc => { Take(acc); return 0; });
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT004 s * s", "QNT004 acc * x" }));
    }

    [Test]
    public async Task ImplicitArraySiblingOfAnyCollectionTypeIsCompared()
    {
        const string source = """
                              using System.Collections.Generic;

                              internal static class Physics
                              {
                                  internal static void Use(
                                      Metre length, Second time, List<Metre> list, Second[] times, Metre[] lengths)
                                  {
                                      var a = new[] { list, [length] };
                                      var b = new[] { list, [time] };
                                      var c = new[] { new[] { length }, [.. lengths] };
                                      var d = new[] { new[] { length }, [.. times] };
                                      var e = new[] { new[] { length }, [length, .. times] };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT001 new[] { list, [time] }", "QNT001 new[] { new[] { length }, [.. times] }",
                    "QNT001 new[] { new[] { length }, [length, .. times] }"
                }));
    }

    [Test]
    public async Task QueryWithTwoFromClausesKeepsTheQuantityOfEachVariable()
    {
        const string source = """
                              using System.Linq;

                              internal static class Physics
                              {
                                  private static void TakeMetre(Metre length) { }

                                  internal static void Valid(Metre[] lengths, Second[] times)
                                  {
                                      Metre a = (from x in lengths from y in times select x).First();
                                      Second b = (from x in lengths from y in times select y).First();
                                      TakeMetre((from x in lengths from y in lengths select y).First());
                                      Second c = (from x in lengths from y in times from z in lengths select y).First();
                                      Metre d = (from x in lengths where x > x from y in times select x).First();
                                  }

                                  internal static void Invalid(Metre[] lengths, Second[] times)
                                  {
                                      Metre a = (from x in lengths from y in times select y).First();
                                      Second b = (from x in lengths from y in times select x).First();
                                      TakeMetre((from x in lengths from y in times select y).First());
                                      Metre c = (from x in lengths from y in times from z in lengths select y).First();
                                      Second d = (from x in lengths from y in times from z in lengths select z).First();
                                      Second e = (from x in lengths let t = x from y in times select t).First();
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT002 (from x in lengths from y in times select y).First()",
                    "QNT002 (from x in lengths from y in times select x).First()",
                    "QNT003 (from x in lengths from y in times select y).First()",
                    "QNT002 (from x in lengths from y in times from z in lengths select y).First()",
                    "QNT002 (from x in lengths from y in times from z in lengths select z).First()",
                    "QNT002 (from x in lengths let t = x from y in times select t).First()"
                }));
    }

    [Test]
    public async Task SecondFromClauseTakesItsWrittenType()
    {
        const string source = """
                              using System.Linq;

                              internal static class Physics
                              {
                                  internal static void Valid(Metre[] lengths, float[] raws)
                                  {
                                      Second a = (from x in lengths from Second y in raws select y).First();
                                      Metre b = (from x in lengths from Second y in raws select x).First();
                                      Metre c = (from x in lengths from Metre y in raws.Cast<float>() select y).First();
                                  }

                                  internal static void Invalid(Metre[] lengths, float[] raws)
                                  {
                                      Metre a = (from x in lengths from Second y in raws select y).First();
                                      Metre b = (from Second y in raws from Second z in raws select z).First();
                                      Metre c = lengths.SelectMany(x => raws.Cast<Second>(), (x, y) => y).First();
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT002 (from x in lengths from Second y in raws select y).First()",
                    "QNT002 (from Second y in raws from Second z in raws select z).First()",
                    "QNT002 lengths.SelectMany(x => raws.Cast<Second>(), (x, y) => y).First()"
                }));
    }

    [Test]
    public async Task SelectManyResultSelectorTakesTheElementOfTheCollectionSelector()
    {
        const string source = """
                              using System.Linq;

                              internal static class Physics
                              {
                                  internal static void Valid(Metre[] lengths, Second[] times)
                                  {
                                      Second a = lengths.SelectMany(x => times, (x, y) => y).First();
                                      Metre b = lengths.SelectMany(x => times, (x, y) => x).First();
                                      Second c = lengths.SelectMany(x => times).First();
                                      Area d = lengths.SelectMany(x => times, (x, y) => x * y).First();
                                      Metre e = lengths.SelectMany(x => times, (x, y) => new { x, y }).First().x;
                                  }

                                  internal static void Invalid(Metre[] lengths, Second[] times)
                                  {
                                      Metre a = lengths.SelectMany(x => times, (x, y) => y).First();
                                      Second b = lengths.SelectMany(x => times, (x, y) => x).First();
                                      Metre c = lengths.SelectMany(x => times).First();
                                      Second d = lengths.SelectMany(x => times, (x, y) => x * y).First();
                                      Second e = lengths.SelectMany(x => times, (x, y) => new { x, y }).First().x;
                                  }
                              }
                              """;

        const string catalog = Catalog + "\narea | Area | global::System.Single | length=1,time=1";

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT002 lengths.SelectMany(x => times, (x, y) => y).First()",
                    "QNT002 lengths.SelectMany(x => times, (x, y) => x).First()",
                    "QNT002 lengths.SelectMany(x => times).First()",
                    "QNT002 lengths.SelectMany(x => times, (x, y) => x * y).First()",
                    "QNT002 lengths.SelectMany(x => times, (x, y) => new { x, y }).First().x"
                }));
    }

    [Test]
    public async Task LaterLambdaReturnIsNotCheckedAgainstAnEarlierLambdaReturn()
    {
        const string source = """
                              using System.Linq;

                              internal static class Physics
                              {
                                  internal static void Valid(Metre[] lengths, Second[] times)
                                  {
                                      var a = lengths.SelectMany(x => times, (x, y) => y);
                                      var b = lengths.Join(times, x => x, y => y, (x, y) => y);
                                      var c = lengths.GroupBy(x => times[0], x => x, (k, g) => k);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT001 lengths.Join(times, x => x, y => y, (x, y) => y)" }));
    }

    [Test]
    public async Task AsSpanAsMemoryAndSlicesKeepTheElementQuantity()
    {
        const string source = """
                              using System;
                              using System.Collections.Generic;
                              using System.Runtime.InteropServices;
                              using Magnitudo;

                              internal static class Physics
                              {
                                  private static void TakeMetre(Metre length) { }

                                  internal static void Valid(
                                      Metre[] lengths, List<Metre> list, [ElementQuantity("length")] float[] raws)
                                  {
                                      TakeMetre(lengths.AsSpan()[0]);
                                      TakeMetre(lengths.AsSpan(1)[0]);
                                      TakeMetre(lengths.AsSpan(1, 2)[0]);
                                      TakeMetre(lengths.AsSpan().Slice(1)[0]);
                                      TakeMetre(lengths.AsMemory().Span[0]);
                                      TakeMetre(CollectionsMarshal.AsSpan(list)[0]);
                                      TakeMetre(raws.AsSpan(1)[0]);
                                      Span<Metre> span = lengths.AsSpan()[1..];
                                      ReadOnlySpan<Metre> readOnly = lengths.AsSpan();
                                      Metre last = readOnly.Slice(1)[^1];
                                  }

                                  internal static void Invalid(
                                      Metre[] lengths, Second[] times, List<Metre> list,
                                      [ElementQuantity("length")] float[] raws)
                                  {
                                      Second a = lengths.AsSpan()[0];
                                      Second b = lengths.AsSpan(1)[0];
                                      Second c = lengths.AsSpan(1, 2)[0];
                                      Second d = lengths.AsSpan().Slice(1)[0];
                                      Second e = lengths.AsMemory().Span[0];
                                      Second f = CollectionsMarshal.AsSpan(list)[0];
                                      Second g = raws.AsSpan(1)[0];
                                      TakeMetre(times.AsSpan()[0]);
                                      Span<Second> h = lengths.AsSpan();
                                      var span = lengths.AsSpan();
                                      Second i = span[0];
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT002 lengths.AsSpan()[0]", "QNT002 lengths.AsSpan(1)[0]", "QNT002 lengths.AsSpan(1, 2)[0]",
                    "QNT002 lengths.AsSpan().Slice(1)[0]", "QNT002 lengths.AsMemory().Span[0]",
                    "QNT002 CollectionsMarshal.AsSpan(list)[0]", "QNT002 raws.AsSpan(1)[0]",
                    "QNT003 times.AsSpan()[0]", "QNT002 lengths.AsSpan()", "QNT002 span[0]"
                }));
    }

    [Test]
    public async Task VectorLoadFromASpanKeepsTheElementQuantity()
    {
        const string source = """
                              using System;
                              using System.Numerics;
                              using Magnitudo;

                              internal static class Lanes
                              {
                                  internal static void Valid(
                                      Pascal[] pressures, Span<Pascal> span,
                                      [ElementQuantity("pressure")] float[] raws, int i)
                                  {
                                      Vector<Pascal> a = new Vector<float>(pressures.AsSpan(i));
                                      Vector<Pascal> b = new Vector<float>(pressures.AsSpan());
                                      Vector<Pascal> c = new Vector<float>(pressures.AsSpan().Slice(i));
                                      Vector<Pascal> d = new Vector<float>(span[i..]);
                                      Vector<Pascal> e = new Vector<float>(pressures[i..]);
                                      Vector<Pascal> f = new Vector<float>(raws.AsSpan(i, 4));
                                      Vector<Pascal> g = new Vector<float>(span.Slice(i));
                                      a.CopyTo(pressures.AsSpan(i));
                                  }

                                  internal static void Invalid(
                                      Pascal[] pressures, Span<Pascal> span, Kelvin[] temperatures,
                                      [ElementQuantity("pressure")] float[] raws, int i)
                                  {
                                      Vector<Kelvin> a = new Vector<float>(pressures.AsSpan(i));
                                      Vector<Kelvin> b = new Vector<float>(pressures.AsSpan().Slice(i));
                                      Vector<Kelvin> c = new Vector<float>(span[i..]);
                                      Vector<Kelvin> d = new Vector<float>(pressures[i..]);
                                      Vector<Kelvin> e = new Vector<float>(raws.AsSpan(i));
                                      Vector<Pascal> f = new Vector<float>(temperatures.AsSpan(i));
                                      Vector<Pascal> g = default;
                                      g.CopyTo(temperatures.AsSpan(i));
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT002 new Vector<float>(pressures.AsSpan(i))",
                    "QNT002 new Vector<float>(pressures.AsSpan().Slice(i))", "QNT002 new Vector<float>(span[i..])",
                    "QNT002 new Vector<float>(pressures[i..])", "QNT002 new Vector<float>(raws.AsSpan(i))",
                    "QNT002 new Vector<float>(temperatures.AsSpan(i))", "QNT002 g.CopyTo(temperatures.AsSpan(i))"
                }));
    }

    [Test]
    public async Task CastToAStructuredTypeComparesEveryPosition()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Valid(Metre[] lengths, (Metre, Second) pair)
                                  {
                                      var a = (Metre[])lengths;
                                      var b = ((Metre, Second))pair;
                                      Second[] c = (Second[])[];
                                  }

                                  internal static void Invalid(Second[] seconds, (Second, Metre) swapped)
                                  {
                                      var a = (Metre[])seconds;
                                      var b = ((Metre, Second))swapped;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}").ToArray(),
            Is.EqualTo(new[] { "QNT008 (Metre[])seconds", "QNT008 ((Metre, Second))swapped", "QNT008 ((Metre, Second))swapped" }));
    }

    [Test]
    public async Task PlainCollectionElementFollowsTheScalarRule()
    {
        const string source = """
                              using System;
                              using System.Collections.Generic;

                              internal static class Physics
                              {
                                  private static float[] _field = [1f];
                                  private static void Plain(float[] values) { }
                                  private static float[] ReturnsLoose(Metre l) => [l];
                                  private static List<float> ReturnsList(Metre l) { return [l]; }

                                  internal static void Valid(Metre l, float raw, Metre[] metres, float[] floats)
                                  {
                                      float[] a = [raw, 1f, l / l];
                                      float[] b = { raw };
                                      float[] c = new float[] { raw, 2f };
                                      float[] d = [..metres];
                                      float[] e = metres;
                                      Plain(metres);
                                      Plain([l]);
                                      Plain(new float[] { l });
                                      Func<float[]> f = () => [l];
                                      object[] o = [l];
                                  }

                                  internal static void Invalid(Metre l, Second t, float[] floats)
                                  {
                                      float[] g = [l, t];
                                      float[] xs = { l };
                                      float[] ys = new float[] { l };
                                      List<float> list = [l];
                                      floats = [t];
                                      _field = new float[] { t };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT004 l", "QNT004 l", "QNT002 l", "QNT002 t", "QNT002 l", "QNT002 l", "QNT002 l", "QNT002 t",
                    "QNT002 t"
                }));
    }

    [Test]
    public async Task MethodGroupThroughGenericArgumentsIsCheckedFromWrittenAliases()
    {
        const string source = """
                              using System;
                              using System.Collections.Generic;
                              using System.Linq;

                              internal sealed class G<T>
                              {
                                  public T Get() => default!;
                                  public void Put(T value) { }
                              }

                              internal static class Physics
                              {
                                  private static T Gen<T>() => default!;
                                  private static T Id<T>(T x) => x;
                                  private static Metre IdMetre(Metre m) => m;
                                  private static void Ap3(Func<Metre, Second> f) { }
                                  private static void Ap4(Func<Metre, Metre> f) { }

                                  internal static void Valid(G<Metre> gm, List<float> list)
                                  {
                                      Func<Metre> a = gm.Get;
                                      Func<Metre> b = Gen<Metre>;
                                      Func<Metre, Metre> c = Id<Metre>;
                                      Action<Metre> d = Console.WriteLine;
                                      Func<float, float> e = MathF.Sqrt;
                                      var s = list.Select(Id);
                                      Ap4(IdMetre);
                                      Func<float> f = Gen<float>;
                                      Func<Metre> g = Gen<Metre>;
                                  }

                                  internal static void Invalid(G<Second> gs)
                                  {
                                      Func<Metre> a = gs.Get;
                                      Func<Metre> b = Gen<Second>;
                                      Func<Metre, Metre> c = Id<Second>;
                                      Ap3(IdMetre);
                                      Action<Metre> d = gs.Put;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT004 gs.Get", "QNT004 Gen<Second>", "QNT003 Id<Second>", "QNT004 Id<Second>",
                    "QNT004 IdMetre", "QNT003 gs.Put"
                }));
    }

    [Test]
    public async Task MethodGroupReadsTheReceiverThroughAGenericBase()
    {
        const string source = """
                              using System;

                              internal class G<T> { public T Get() => default!; }
                              internal class K<A, B> : G<B> { }

                              internal sealed class Physics
                              {
                                  private K<int, Metre> _metres = new();
                                  private K<int, Second> _seconds = new();

                                  internal void Valid()
                                  {
                                      Func<Metre> a = _metres.Get;
                                  }

                                  internal void Invalid()
                                  {
                                      Func<Second> b = _metres.Get;
                                      Func<Metre> c = _seconds.Get;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT004 _metres.Get", "QNT004 _seconds.Get" }));
    }

    [Test]
    public async Task CollectionInitializerChecksEachElementAgainstTheTypeArgument()
    {
        const string source = """
                              using System.Collections.Generic;

                              internal sealed class Physics
                              {
                                  internal void Run(Metre length, Second time)
                                  {
                                      var valid = new List<Metre> { length, length };
                                      var invalid = new List<Metre> { length, time };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT003 time" }));
    }

    [Test]
    public async Task AddOnATypedListChecksTheArgument()
    {
        const string source = """
                              using System.Collections.Generic;

                              internal sealed class Physics
                              {
                                  internal void Run(List<Metre> xs, Metre length, Second time)
                                  {
                                      xs.Add(length);
                                      xs.Add(time);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT003 time" }));
    }

    [Test]
    public async Task RawArgumentToATypedListIsAnError()
    {
        const string source = """
                              using System.Collections.Generic;

                              internal sealed class Physics
                              {
                                  internal void Run(List<Metre> xs, float raw)
                                  {
                                      xs.Add((Metre)raw);
                                      xs.Add(raw);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT003 raw" }));
    }

    [Test]
    public async Task ConstructorChecksTheArgumentAgainstTheTypeArgument()
    {
        const string source = """
                              internal sealed class Box<T>
                              {
                                  public Box(T item) { Item = item; }
                                  public T Item { get; set; }
                              }

                              internal sealed class Physics
                              {
                                  internal void Run(Metre length, Second time)
                                  {
                                      var valid = new Box<Metre>(length);
                                      var invalid = new Box<Metre>(time);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT003 time" }));
    }

    [Test]
    public async Task PropertyOfAGenericTypeTakesTheTypeArgument()
    {
        const string source = """
                              internal sealed class Box<T>
                              {
                                  public T Item { get; set; } = default!;
                              }

                              internal sealed class Physics
                              {
                                  internal void Run(Box<Metre> box)
                                  {
                                      Metre valid = box.Item;
                                      Second invalid = box.Item;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 box.Item" }));
    }

    [Test]
    public async Task ObjectInitializerChecksTheMemberAgainstTheTypeArgument()
    {
        const string source = """
                              internal sealed class Box<T>
                              {
                                  public T Item { get; set; } = default!;
                              }

                              internal sealed class Physics
                              {
                                  internal void Run(Metre length, Second time)
                                  {
                                      var valid = new Box<Metre> { Item = length };
                                      var invalid = new Box<Metre> { Item = time };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 Item = time" }));
    }

    [Test]
    public async Task MethodThroughAGenericBaseTakesTheTypeArgument()
    {
        const string source = """
                              internal class G<T> { public T Get() => default!; }
                              internal class K<A, B> : G<B> { }

                              internal sealed class Physics
                              {
                                  internal void Run(K<int, Metre> k)
                                  {
                                      Metre valid = k.Get();
                                      Second invalid = k.Get();
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 k.Get()" }));
    }

    [Test]
    public async Task GenericMethodTakesTheWrittenTypeArgument()
    {
        const string source = """
                              internal sealed class Physics
                              {
                                  private static T Apply<T>(T x) => x;

                                  internal void Run(Metre length, Second time)
                                  {
                                      Apply<Metre>(length);
                                      Apply<Metre>(time);
                                      Metre valid = Apply<Metre>(length);
                                      Second invalid = Apply<Metre>(length);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT003 time", "QNT002 Apply<Metre>(length)" }));
    }

    [Test]
    public async Task ForEachVarOverADictionaryProjectsTheEntry()
    {
        const string source = """
                              using System.Collections.Generic;

                              internal sealed class Physics
                              {
                                  internal void Run(Dictionary<int, Metre> dict)
                                  {
                                      foreach (var kv in dict)
                                      {
                                          Metre valid = kv.Value;
                                          Second invalid = kv.Value;
                                      }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 kv.Value" }));
    }

    [Test]
    public async Task TupleLocalFieldKeepsItsElementQuantity()
    {
        const string source = """
                              internal sealed class Physics
                              {
                                  internal void Run(Metre length, Second time)
                                  {
                                      (Metre, Second) t = (length, time);
                                      Metre valid = t.Item1;
                                      Second invalid = t.Item1;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 t.Item1" }));
    }

    [Test]
    public async Task ConditionalInvokeOfAnEventChecksTheArgument()
    {
        const string source = """
                              using System;

                              internal sealed class Physics
                              {
                                  internal event Action<Metre>? Changed;

                                  internal void Raise(Metre length, Second time)
                                  {
                                      Changed?.Invoke(length);
                                      Changed?.Invoke(time);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT003 time" }));
    }

    [Test]
    public async Task InvokingAFactoryResultChecksTheArgument()
    {
        const string source = """
                              using System;

                              internal sealed class Physics
                              {
                                  private static Action<Metre> Make() => _ => { };

                                  internal void Run(Metre length, Second time)
                                  {
                                      Make()(length);
                                      Make()(time);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT003 time" }));
    }

    [Test]
    public async Task MethodGroupMessagesNameTheMethodAndTheDelegate()
    {
        const string source = """
                              internal delegate Metre Measure();
                              internal delegate void Take(Metre m);

                              internal static class Physics
                              {
                                  private static Second GetTime() => 0f;
                                  private static void UseTime(Second s) { }

                                  internal static void Invalid()
                                  {
                                      Measure a = GetTime;
                                      Take b = UseTime;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => item.GetMessage()),
            Is.EqualTo(
                new[]
                {
                    "Method returns 'time' (Second), but the delegate returns 'length' (Metre)",
                    "Delegate argument has quantity 'length' (Metre), but method parameter 's' requires 'time' (Second)"
                }));
    }

    [Test]
    public async Task MethodGroupIsCheckedAgainstTheDelegateSignature()
    {
        const string source = """
                              using System;

                              internal delegate Metre Measure();
                              internal delegate void Take(Metre m);

                              internal static class Physics
                              {
                                  private static Second GetTime() => 0f;
                                  private static Metre GetLength() => 0f;
                                  private static float GetRaw() => 0f;
                                  private static void UseTime(Second s) { }
                                  private static void UseLength(Metre m) { }
                                  private static void UseRaw(float f) { }
                                  private static void Run(Func<Metre> f) { }
                                  private static void Receive(Take t) { }

                                  internal static void Valid()
                                  {
                                      Measure a = GetLength;
                                      Measure b = GetRaw;
                                      Run(GetLength);
                                      Take d = UseLength;
                                      Take e = UseRaw;
                                      Action<float> f = UseTime;
                                      Receive(UseLength);
                                  }

                                  internal static void Invalid()
                                  {
                                      Measure a = GetTime;
                                      Func<Metre> b = new Func<Metre>(GetTime);
                                      Run(GetTime);
                                      Func<float> plain = GetTime;
                                      Take c = UseTime;
                                      Action<Metre> d = UseTime;
                                      Receive(UseTime);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT004 GetTime", "QNT004 GetTime", "QNT004 GetTime", "QNT004 GetTime", "QNT003 UseTime",
                    "QNT003 UseTime", "QNT003 UseTime"
                }));
    }

    [Test]
    public async Task CustomCollectionTakesItsElementFromTheEnumerableInterface()
    {
        const string source = """
                              using System.Collections;
                              using System.Collections.Generic;
                              using System.Linq;

                              internal sealed class Row { }

                              internal sealed class Table<TKey, TValue> : IEnumerable<Row>
                              {
                                  public IEnumerator<Row> GetEnumerator() => throw null!;
                                  IEnumerator IEnumerable.GetEnumerator() => throw null!;
                              }

                              internal sealed class Bag<TFirst, TSecond> : IEnumerable<TFirst>
                              {
                                  public IEnumerator<TFirst> GetEnumerator() => throw null!;
                                  IEnumerator IEnumerable.GetEnumerator() => throw null!;
                              }

                              internal static class Physics
                              {
                                  private static void Times(IEnumerable<Second> values) { }

                                  internal static void Valid(
                                      Table<int, Metre> table, Bag<Second, Metre> bag, Dictionary<int, Second> byIndex)
                                  {
                                      Times(bag);
                                      Times(byIndex.Values);
                                      Second a = byIndex[1];
                                      foreach (var row in table) { Second t = row.GetHashCode(); }
                                      foreach (var item in bag) { Second t = item; }
                                  }

                                  internal static void Invalid(Bag<Metre, Second> bag, Dictionary<int, Metre> byIndex)
                                  {
                                      Times(bag);
                                      Second a = byIndex[1];
                                      foreach (var item in bag) { Second t = item; }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT003 bag", "QNT002 byIndex[1]", "QNT002 item" }));
    }

    [Test]
    public async Task DelegateReturnTupleIsComparedThroughASharedEdge()
    {
        const string source = """
                              using System;

                              internal sealed class Physics
                              {
                                  private readonly Func<(Second, Metre)> _swapped = () => default;
                                  private readonly Func<(Metre, Second)> _same = () => default;
                                  private readonly Func<(Metre, Second)> _wrong;
                                  private readonly Func<(Metre, Second)> _right;

                                  internal Physics()
                                  {
                                      _wrong = _swapped;
                                      _right = _same;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 _wrong = _swapped", "QNT002 _wrong = _swapped" }));
    }

    [Test]
    public async Task NestedCollectionElementsAreComparedAtEveryLevel()
    {
        const string source = """
                              using System.Collections.Generic;

                              internal sealed class Physics
                              {
                                  internal void Run(List<Second[]> times, List<Metre[]> lengths)
                                  {
                                      List<Metre[]> invalid = times;
                                      List<Metre[]> valid = lengths;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 times" }));
    }

    [Test]
    public async Task NestedTupleLiteralReportsOnTheMismatchedElement()
    {
        const string source = """
                              internal sealed class Physics
                              {
                                  internal void Run(Metre length, Second time)
                                  {
                                      (Metre, (Second, Metre)) t = (length, (time, time));
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 time" }));

        Assert.That(diagnostics[0].Location.SourceSpan.Start, Is.GreaterThan(source.IndexOf("(time, time)", StringComparison.Ordinal) + 5));
    }

    [Test]
    public async Task AsyncCollectionReturnIsCheckedAgainstTheAwaitedElement()
    {
        const string source = """
                              using System.Threading.Tasks;

                              internal sealed class Physics
                              {
                                  internal async Task<Metre[]> Invalid(Second[] s)
                                  {
                                      await Task.Yield();
                                      return s;
                                  }

                                  internal async Task<Metre[]> Valid(Metre[] m)
                                  {
                                      await Task.Yield();
                                      return m;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT004 s" }));
    }

    [Test]
    public async Task YieldReturnIntoAPlainEnumerableDropsTheUnit()
    {
        const string source = """
                              using System.Collections.Generic;

                              internal sealed class Physics
                              {
                                  internal IEnumerable<float> Gen(Metre m)
                                  {
                                      yield return m;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT004 m" }));
    }

    [Test]
    public async Task DictionaryArgumentIsComparedAtKeyAndValue()
    {
        const string source = """
                              using System.Collections.Generic;

                              internal sealed class Physics
                              {
                                  internal static void Take(Dictionary<Second, Metre> map) { }

                                  internal static void Run(Dictionary<Metre, Second> swapped, Dictionary<Second, Metre> same)
                                  {
                                      Take(swapped);
                                      Take(same);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT003 swapped", "QNT003 swapped" }));
    }

    private static Task<ImmutableArray<Diagnostic>> Analyze(
        string source, string catalog,
        params MetadataReference[] references)
    {
        return AnalyzeCore(source, catalog, false, references);
    }

    /// <summary>
    ///     Runs the generator and the analyzer over several syntax trees of one compilation.
    /// </summary>
    /// <remarks>
    ///     The trees are named <c>T0.cs</c>, <c>T1.cs</c>, and so on, in the order of <paramref name="sources" />.
    /// </remarks>
    private static async Task<ImmutableArray<Diagnostic>> AnalyzeTrees(IReadOnlyList<string> sources, string catalog)
    {
        var additionalText = new InMemoryAdditionalText("Test.magnitudo", catalog);
        var options = new CSharpParseOptions(LanguageVersion.Latest);
        var trees = sources.Select((text, index) => CSharpSyntaxTree.ParseText(text, options, $"T{index}.cs"));
        var compilation = CreateCompilation(string.Empty).RemoveAllSyntaxTrees().AddSyntaxTrees(trees);

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new QuantityAliasGenerator().AsSourceGenerator()],
            [additionalText],
            options);

        driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var generatorDiagnostics);
        Assert.That(generatorDiagnostics, Is.Empty);
        Assert.That(
            output.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error),
            Is.Empty);

        InferenceSnapshot.Record(output, catalog);
        var analyzers = ImmutableArray.Create<DiagnosticAnalyzer>(new DimensionalAnalysisAnalyzer());
        return Sort(await output
            .WithAnalyzers(analyzers, new AnalyzerOptions(ImmutableArray.Create<AdditionalText>(additionalText)))
            .GetAnalyzerDiagnosticsAsync());
    }

    /// <summary>
    ///     Runs <see cref="Analyze" /> with QNT007 set to warning, because the rule is off by default.
    /// </summary>
    private static Task<ImmutableArray<Diagnostic>> AnalyzeWithUnchecked(string source, string catalog)
    {
        return AnalyzeCore(source, catalog, true);
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeCore(
        string source, string catalog, bool enableUnchecked,
        params MetadataReference[] references)
    {
        var additionalText = new InMemoryAdditionalText("Test.magnitudo", catalog);
        var compilation = GenerateAliases(
            CreateCompilation(source, "AnalyzerTest", references),
            catalog,
            out ImmutableArray<Diagnostic> generatorDiagnostics);

        Assert.That(generatorDiagnostics, Is.Empty);
        Assert.That(
            compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error),
            Is.Empty);

        if (enableUnchecked)
        {
            compilation = compilation.WithOptions(
                compilation.Options.WithSpecificDiagnosticOptions(
                    ImmutableDictionary<string, ReportDiagnostic>.Empty.Add("QNT007", ReportDiagnostic.Warn)));
        }

        InferenceSnapshot.Record(compilation, catalog);
        var options = new AnalyzerOptions(ImmutableArray.Create<AdditionalText>(additionalText));
        var analyzers = ImmutableArray.Create<DiagnosticAnalyzer>(new DimensionalAnalysisAnalyzer());
        return Sort(await compilation.WithAnalyzers(analyzers, options).GetAnalyzerDiagnosticsAsync());
    }

    /// <summary>
    ///     Orders diagnostics by file, position, ID, and message.
    /// </summary>
    /// <remarks>
    ///     The analyzer runs concurrently, so the driver returns diagnostics in no fixed order. Two reports on one
    ///     span, such as two tuple positions of one value, need the ID and message to break the tie.
    /// </remarks>
    private static ImmutableArray<Diagnostic> Sort(ImmutableArray<Diagnostic> diagnostics)
    {
        return diagnostics
            .OrderBy(diagnostic => diagnostic.Location.SourceTree?.FilePath, StringComparer.Ordinal)
            .ThenBy(diagnostic => diagnostic.Location.SourceSpan.Start)
            .ThenBy(diagnostic => diagnostic.Location.SourceSpan.End)
            .ThenBy(diagnostic => diagnostic.Id, StringComparer.Ordinal)
            .ThenBy(diagnostic => diagnostic.GetMessage(CultureInfo.InvariantCulture), StringComparer.Ordinal)
            .ToImmutableArray();
    }

    internal static Compilation GenerateAliases(
        CSharpCompilation compilation, string catalog,
        out ImmutableArray<Diagnostic> diagnostics)
    {
        return GenerateAliases(compilation, [new InMemoryAdditionalText("Test.magnitudo", catalog)], out diagnostics);
    }

    internal static Compilation GenerateAliases(
        CSharpCompilation compilation, AdditionalText[] additionalTexts,
        out ImmutableArray<Diagnostic> diagnostics)
    {
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new QuantityAliasGenerator().AsSourceGenerator()],
            additionalTexts,
            (CSharpParseOptions)compilation.SyntaxTrees.Single().Options);

        driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out diagnostics);
        return output;
    }

    private static string GeneratedSource(Compilation compilation)
    {
        return string.Concat(
            compilation.SyntaxTrees
                .Where(tree => tree.FilePath.Contains("QuantityAliases"))
                .Select(tree => tree.ToString()));
    }

    private const string KindCatalog = """
                                       length | Metre | float | length=1
                                       mass | Kilogram | float | mass=1
                                       time | Second | float | time=1
                                       amount | Mole | float | amount=1
                                       volume | CubicMetre | float | length=3
                                       ratio | Ratio | float | 1
                                       pressure | Pascal | float | mass=1,length=-1,time=-2
                                       gasConstant | GasConstant | float | mass=1,length=2,time=-2,temperature=-1,amount=-1
                                       force | Newton | float | mass=1,length=1,time=-2
                                       energy | Joule | float | mass=1,length=2,time=-2 | kind=energy
                                       torque | NewtonMetre | float | mass=1,length=2,time=-2 | kind=torque
                                       work | Work | float | mass=1,length=2,time=-2
                                       temperature | Kelvin | float | temperature=1 | affine
                                       temperatureDelta | KelvinDelta | float | temperature=1
                                       convert | temperature | Celsius | float | 1 | 273.15
                                       """;

    [TestCase("pressure | Pascal | float | mass=1 | kind=a | extra", "Expected 'id | alias | storage type | dimensions [| options]'.")]
    [TestCase("pressure | Pascal | float | mass=1 | colour=red", "Unknown option 'colour=red'. Use 'kind=<name>' or 'affine'.")]
    [TestCase("pressure | Pascal | float | mass=1 | kindly", "Unknown option 'kindly'. Use 'kind=<name>' or 'affine'.")]
    [TestCase("pressure | Pascal | float | mass=1 | kind", "Unknown option 'kind'. Use 'kind=<name>' or 'affine'.")]
    [TestCase("pressure | Pascal | float | mass=1 | kind=a,kind=b", "Option 'kind' is listed more than once.")]
    [TestCase("pressure | Pascal | float | mass=1 | kind=", "Option 'kind' needs a name, as in 'kind=torque'.")]
    [TestCase("pressure | Pascal | float | mass=1 | kind=9a", "Kind name '9a' must be an identifier.")]
    [TestCase("pressure | Pascal | float | mass=1 | affine,affine", "Option 'affine' is listed more than once.")]
    [TestCase("pressure | Pascal | float | mass=1 | ", "The options field is empty. Use 'kind=<name>' or 'affine'.")]
    [TestCase("pressure | Pascal | float | mass=1 | affine,", "Unknown option ''. Use 'kind=<name>' or 'affine'.")]
    public void CatalogRejectsInvalidOptions(string line, string message)
    {
        ImmutableArray<Diagnostic> diagnostics = ParseCatalog(line);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.GetMessage()),
            Is.EqualTo(new[] { "Invalid units catalog: " + message }));
    }

    [Test]
    public void CatalogSkipsALineWithInvalidOptions()
    {
        var compilation = GenerateAliases(
            CreateCompilation("internal static class C { }"),
            "length | Metre | float | length=1\nbad | Bad | float | length=1 | colour=red",
            out ImmutableArray<Diagnostic> diagnostics);

        Assert.Multiple(() =>
        {
            Assert.That(diagnostics, Has.Length.EqualTo(1));
            Assert.That(GeneratedSource(compilation), Does.Contain("Metre").And.Not.Contain("Bad"));
        });
    }

    [Test]
    public void CatalogAcceptsKindAndAffineOptions()
    {
        ImmutableArray<Diagnostic> diagnostics = ParseCatalog(KindCatalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task KindConflictIsAnAssignmentError()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Use(NewtonMetre torque) { Joule e = torque; }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, KindCatalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT002"));
            Assert.That(
                diagnostic.GetMessage(),
                Is.EqualTo(
                    "Cannot assign 'length^2 mass^1 time^-2 (torque)' (NewtonMetre) " +
                    "to 'length^2 mass^1 time^-2 (energy)' (Joule)"));
        });
    }

    private const string AliasCatalog = """
                                       length | Metre | float | length=1
                                       time | Second | float | time=1
                                       temperature | Kelvin | float | temperature=1
                                       temperature64 | Kelvin64 | double | temperature=1
                                       massA | MassA | float | mass=1
                                       massB | MassB | float | mass=1
                                       massC | MassC | float | mass=1
                                       massD | MassD | float | mass=1
                                       energy | Joule | float | mass=1,length=2,time=-2 | kind=energy
                                       torque | NewtonMetre | float | mass=1,length=2,time=-2 | kind=torque
                                       """;

    private static async Task<string[]> Messages(string members, string catalog = AliasCatalog)
    {
        string source = $$"""
                          internal static class Physics
                          {
                              {{members}}
                          }
                          """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, catalog);
        return diagnostics.Select(diagnostic => diagnostic.GetMessage()).ToArray();
    }

    private static async Task<string[]> Ids(string members, string catalog = Catalog)
    {
        string source = $$"""
                          internal static class Physics
                          {
                              {{members}}
                          }
                          """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, catalog);
        return diagnostics.Select(diagnostic => diagnostic.Id).ToArray();
    }

    [Test]
    public async Task CastToAliasLetsRawValuePassAsArgument()
    {
        string[] ids = await Ids("""
                                 internal static void Accept(Kelvin t) { }
                                 internal static void Run(float raw) { Accept((Kelvin)raw); Accept(raw); }
                                 """);

        Assert.That(ids, Is.EqualTo(new[] { "QNT003" }));
    }

    [Test]
    public async Task CastOfLiteralIsKnown()
    {
        string[] ids = await Ids("""
                                 internal static void Run()
                                 {
                                     Metre m = (Kelvin)293f;
                                     Ratio r = (Ratio)0.5f;
                                     Kelvin t = (Kelvin)293f;
                                 }
                                 """);

        Assert.That(ids, Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task CastOfKnownValueWithOtherDimensionIsQnt008()
    {
        string[] messages = await Messages(
            "internal static void Run(Pascal pressure) { Kelvin t = (Kelvin)pressure; }",
            Catalog);

        Assert.That(
            messages,
            Is.EqualTo(new[]
            {
                "Cannot cast 'length^-1 mass^1 time^-2' (Pascal) to 'temperature' (Kelvin)"
            }));
    }

    [Test]
    public async Task CastOfSameQuantityPasses()
    {
        string[] ids = await Ids("internal static void Run(Kelvin temperature) { Kelvin t = (Kelvin)temperature; }");

        Assert.That(ids, Is.Empty);
    }

    [Test]
    public async Task CastToFloatStaysTransparent()
    {
        string[] ids = await Ids("internal static void Run(Pascal pressure) { float x = (float)pressure; }");

        Assert.That(ids, Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task CastToNullableAliasClaimsTheQuantity()
    {
        string[] ids = await Ids("""
                                 internal static void Accept(Kelvin? t) { }
                                 internal static void Run(float raw, Pascal pressure)
                                 {
                                     Accept((Kelvin?)raw);
                                     Kelvin? bad = (Kelvin?)pressure;
                                 }
                                 """);

        Assert.That(ids, Is.EqualTo(new[] { "QNT008" }));
    }

    [Test]
    public async Task CastCanAttachAKind()
    {
        string[] ids = await Ids(
            """
            internal static void Run(Newton force, Metre distance)
            {
                var t = (NewtonMetre)(force * distance);
                Joule bad = t;
                Joule e = force * distance;
            }
            """,
            KindCatalog);

        Assert.That(ids, Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task CastToAnotherKindIsQnt008()
    {
        string[] messages = await Messages(
            "internal static void Run(Joule energy) { _ = (NewtonMetre)energy; }",
            KindCatalog);

        Assert.That(messages.Single(), Does.StartWith("Cannot cast "));
        Assert.That(messages.Single(), Does.Not.Contain("extra factor"));
    }

    [Test]
    public async Task CastInsideExpressionHasTheAliasQuantity()
    {
        string[] ids = await Ids("""
                                 internal static void Run(Metre length, float raw)
                                 {
                                     Metre bad = length / (Second)raw;
                                 }
                                 """);

        Assert.That(ids, Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task MessageNamesTheOnlyMatchingAlias()
    {
        string[] messages = await Messages("internal static void Run(Metre d) { Second t = d; }");

        Assert.That(
            messages,
            Is.EqualTo(new[]
            {
                "Cannot assign 'length' (Metre) to 'time' (Second)"
            }));
    }

    [Test]
    public async Task MessageNamesTwoMatchingAliases()
    {
        string[] messages = await Messages("internal static void Run(Kelvin k) { Metre d = k; }");

        Assert.That(messages.Single(), Does.StartWith("Cannot assign 'temperature' (Kelvin, Kelvin64) to 'length' (Metre)"));
    }

    [Test]
    public async Task MessageListsThreeAliasesThenAnEllipsis()
    {
        string[] messages = await Messages("internal static void Run(MassA m) { Metre d = m; }");

        Assert.That(messages.Single(), Does.StartWith("Cannot assign 'mass' (MassA, MassB, MassC, ...) to 'length' (Metre)"));
    }

    [Test]
    public async Task MessageOmitsTheAliasListWhenNoAliasMatches()
    {
        string[] messages = await Messages("internal static void Run(Metre d, Second t) { Metre x = d * t; }");

        Assert.That(
            messages,
            Is.EqualTo(new[] { "Cannot assign 'length^1 time^1' to 'length' (Metre). The value has an extra factor of 'time'." }));
    }

    [Test]
    public async Task MessageMatchesAliasesByKind()
    {
        string[] messages = await Messages("internal static void Run(NewtonMetre n) { Metre d = n; }");

        Assert.That(
            messages.Single(),
            Does.StartWith("Cannot assign 'length^2 mass^1 time^-2 (torque)' (NewtonMetre) to 'length' (Metre)."));
    }

    [Test]
    public async Task KindlessDimensionWithOnlyKindedAliasesListsThemAll()
    {
        // MassA * Metre * Metre / (Second * Second) has the dimension of Joule and NewtonMetre, but no kind.
        string[] messages = await Messages(
            "internal static void Run(MassA m, Metre d, Second t) { Metre x = m * d * d / (t * t); }");

        Assert.That(
            messages.Single(),
            Does.StartWith("Cannot assign 'length^2 mass^1 time^-2' (Joule, NewtonMetre) to 'length' (Metre)."));
    }

    [Test]
    public async Task ArgumentMessageNamesAliasesAndTheDifference()
    {
        string[] messages = await Messages(
            "internal static void Take(Second t) { }\ninternal static void Run(Metre d) { Take(d); }");

        Assert.That(
            messages,
            Is.EqualTo(new[]
            {
                "Argument has quantity 'length' (Metre), but parameter 't' requires 'time' (Second)"
            }));
    }

    [Test]
    public async Task ReturnMessageNamesAliasesAndTheDifference()
    {
        string[] messages = await Messages("internal static Second Run(Metre d) => d;");

        Assert.That(
            messages,
            Is.EqualTo(new[]
            {
                "Returned expression has quantity 'length' (Metre), but the method returns 'time' (Second)"
            }));
    }

    [Test]
    public async Task OperatorMessageNamesTheRightOperandFactor()
    {
        string[] messages = await Messages("internal static void Run(Metre d, Second t) { _ = d + t; }");

        Assert.That(
            messages,
            Is.EqualTo(new[]
            {
                "Operator '+' cannot combine 'length' (Metre) and 'time' (Second)"
            }));
    }

    [Test]
    public async Task NoDifferenceSentenceWhenAnOperandIsUnannotated()
    {
        string[] messages = await Messages(
            "internal static void Take(Metre d) { }\ninternal static void Run(float raw) { Take(raw); }");

        Assert.That(
            messages,
            Is.EqualTo(new[]
            {
                "Argument has quantity 'unannotated scalar', but parameter 'd' requires 'length' (Metre)"
            }));
    }

    [Test]
    public async Task NoDifferenceSentenceWhenOnlyKindsDiffer()
    {
        string[] messages = await Messages("internal static void Run(NewtonMetre n) { Joule e = n; }");

        Assert.That(
            messages,
            Is.EqualTo(new[]
            {
                "Cannot assign 'length^2 mass^1 time^-2 (torque)' (NewtonMetre) " +
                "to 'length^2 mass^1 time^-2 (energy)' (Joule)"
            }));
    }

    [Test]
    public async Task AliasesOfDimensionlessAreListed()
    {
        string[] messages = await Messages(
            "internal static void Run(Metre d, Ratio r) { _ = d + r; }",
            AliasCatalog + Environment.NewLine + "ratio | Ratio | float | 1");

        Assert.That(messages.Single(), Does.Contain("'dimensionless' (Ratio)"));
    }

    [Test]
    public async Task KindlessValuesAreCompatibleWithKindedTargets()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Use(Newton force, Metre distance, Work work, Joule energy)
                                  {
                                      NewtonMetre t = force * distance;
                                      Joule e = force * distance;
                                      NewtonMetre fromWork = work;
                                      Work w = energy;
                                      _ = energy + work;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, KindCatalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task ScalingKeepsTheKindButOtherProductsDropIt()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Use(Joule energy, NewtonMetre torque, Ratio ratio, Metre distance)
                                  {
                                      Joule kept = 2f * energy;
                                      Joule keptRight = energy * 2f;
                                      Joule keptDivided = energy / 2f;
                                      Joule keptByRatio = energy * ratio;
                                      Joule keptNegated = -energy;
                                      Joule keptByMax = System.MathF.Max(energy, energy);
                                      Joule fromTorque = torque * ratio;
                                      NewtonMetre torqueFromEnergy = 2f * energy;
                                      Joule alsoEnergy = torque * distance / distance;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, KindCatalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 torque * ratio", "QNT002 2f * energy" }));
    }

    [Test]
    public async Task KindConflictsAreCheckedInOperandsArgumentsAndReturns()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void Accept(Joule value) { }

                                  private static Joule Convert(NewtonMetre torque) => torque;

                                  internal static void Use(Joule energy, NewtonMetre torque)
                                  {
                                      _ = energy + torque;
                                      _ = energy < torque;
                                      Accept(torque);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, KindCatalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.Id),
            Is.EquivalentTo(new[] { "QNT004", "QNT001", "QNT001", "QNT003" }));
    }

    [Test]
    public async Task MaxMinClampAndAbsKeepTheAbsoluteFlag()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Use(Kelvin a, Kelvin b, KelvinDelta d)
                                  {
                                      _ = MathF.Max(a, b) + a;
                                      _ = Math.Min(a, b) + a;
                                      _ = MathF.Abs(a) + b;
                                      _ = Math.Clamp(a, 0f, b) + b;
                                      _ = MathF.Max(a, b) - d;
                                      _ = MathF.Max(a, d) + a;
                                      _ = MathF.Max(d, d) + a;
                                      Kelvin ok = MathF.Max(a, b) + d;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, KindCatalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT001 MathF.Max(a, b) + a", "QNT001 Math.Min(a, b) + a", "QNT001 MathF.Abs(a) + b",
                    "QNT001 Math.Clamp(a, 0f, b) + b"
                }));

        Assert.That(
            diagnostics[0].GetMessage(),
            Is.EqualTo(
                "Operator '+' cannot combine 'temperature (absolute)' (Kelvin, KelvinDelta) " +
                "and 'temperature (absolute)' (Kelvin, KelvinDelta)"));
    }

    [Test]
    public async Task VectorMaxMinClampAndAbsKeepTheAbsoluteFlag()
    {
        const string source = """
                              using System.Numerics;

                              internal static class Lanes
                              {
                                  internal static void Use(Vector<Kelvin> a, Vector<Kelvin> b, Vector<KelvinDelta> d)
                                  {
                                      _ = Vector.Max(a, b) + a;
                                      _ = Vector.Min(a, b) + a;
                                      _ = Vector.Abs(a) + b;
                                      _ = Vector.Max(a, b) - d;
                                      _ = Vector.Add(a, d) + a;
                                      Vector<Kelvin> ok = Vector.Max(a, b) + d;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, KindCatalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT001 Vector.Max(a, b) + a", "QNT001 Vector.Min(a, b) + a", "QNT001 Vector.Abs(a) + b"
                }));
    }

    [Test]
    public async Task VectorMethodsThatReturnAnOperandKeepTheAbsoluteFlag()
    {
        const string source = """
                              using System.Runtime.Intrinsics;

                              internal static class Lanes
                              {
                                  internal static void Use(
                                      Vector128<Kelvin> a, Vector128<Kelvin> b, Vector128<KelvinDelta> d,
                                      Kelvin x, Kelvin y, KelvinDelta dx, Kelvin[] xs, Vector256<Kelvin> wide)
                                  {
                                      _ = Vector128.Create(x) + Vector128.Create(y);
                                      _ = Vector128.CreateScalar(x) + Vector128.CreateScalar(y);
                                      _ = Vector128.GetElement(a, 0) + Vector128.GetElement(b, 0);
                                      _ = Vector128.ToScalar(a) + x;
                                      _ = Vector128.WithElement(a, 0, x) + b;
                                      _ = Vector256.GetLower(wide) + a;
                                      _ = Vector128.LoadUnsafe(ref xs[0]) + a;
                                      _ = Vector128.Create(x) + Vector128.Create(dx);
                                      _ = Vector128.Add(a, d) + a;
                                      _ = Vector128.Sum(a) + x;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, KindCatalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT001 Vector128.Create(x) + Vector128.Create(y)",
                    "QNT001 Vector128.CreateScalar(x) + Vector128.CreateScalar(y)",
                    "QNT001 Vector128.GetElement(a, 0) + Vector128.GetElement(b, 0)",
                    "QNT001 Vector128.ToScalar(a) + x",
                    "QNT001 Vector128.WithElement(a, 0, x) + b",
                    "QNT001 Vector256.GetLower(wide) + a",
                    "QNT001 Vector128.LoadUnsafe(ref xs[0]) + a"
                }));
    }

    [Test]
    public async Task DelegateReturnAndParametersAreQuantities()
    {
        const string source = """
                              internal delegate Metre Measure();
                              internal delegate Metre Scale(Second t);
                              internal delegate float Raw();

                              internal static class Physics
                              {
                                  internal static void Use(Measure m, Scale scale, Raw raw, Second t, Metre h)
                                  {
                                      Metre ok = m();
                                      Metre viaInvoke = m.Invoke();
                                      Second bad = m();
                                      Second badInvoke = m.Invoke();
                                      Metre scaled = scale(t);
                                      Metre wrong = scale(h);
                                      Second unknown = raw();
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 m()", "QNT002 m.Invoke()", "QNT003 h" }));
    }

    [Test]
    public async Task DelegateReturnAttributeIsAQuantity()
    {
        const string source = """
                              using Magnitudo;

                              internal delegate float Measure();

                              [return: Quantity("length")]
                              internal delegate float Tagged();

                              internal static class Physics
                              {
                                  internal static void Use(Measure m, Tagged tagged)
                                  {
                                      Second fine = m();
                                      Second bad = tagged();
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 tagged()" }));
    }

    [Test]
    public async Task LambdaIsCheckedAgainstTheDelegateReturn()
    {
        const string source = """
                              using System;

                              internal delegate Metre Measure();

                              internal static class Physics
                              {
                                  internal static void Use(Second t, Metre h)
                                  {
                                      Measure ok = () => h;
                                      Measure bad = () => t;
                                      Measure block = () => { return t; };
                                      Func<Metre> func = () => t;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT004 t", "QNT004 t", "QNT004 t" }));
    }

    [Test]
    public async Task DelegateNestedInAGenericTypeReadsTheOuterTypeArguments()
    {
        const string source = """
                              internal class Outer<A>
                              {
                                  internal delegate R D<R>(A a);
                                  internal delegate A E();
                              }

                              internal static class Physics
                              {
                                  internal static void Use(Metre h, Second t)
                                  {
                                      Outer<Second>.D<Metre> ok = a => h;
                                      Outer<Second>.D<Metre> badReturn = a => a;
                                      Outer<Second>.D<Metre> badParameter = a => h + a;
                                      Outer<Metre>.E okOuter = () => h;
                                      Outer<Metre>.E badOuter = () => t;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT004 a", "QNT001 h + a", "QNT004 t" }));
    }

    [Test]
    public async Task CallThroughAGenericDelegateChecksTheWrittenParameterAliases()
    {
        const string source = """
                              using System;

                              internal class Outer<A>
                              {
                                  internal delegate R D<R>(A a);
                              }

                              internal static class Physics
                              {
                                  internal static void Use(
                                      Func<Metre, Second> f, Action<Pascal> act, Func<float, float> plain,
                                      Outer<Second>.D<Metre> nested, Metre h, Second t, float raw)
                                  {
                                      Second ok = f(h);
                                      Second okInvoke = f.Invoke(h);
                                      act(default(Pascal));
                                      Second bad = f(t);
                                      act.Invoke(t);
                                      f(raw);
                                      plain(t);
                                      Metre okNested = nested(t);
                                      Metre badNested = nested(h);

                                      Func<Metre, Second> local = m => t;
                                      local(t);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT003 t", "QNT003 t", "QNT003 raw", "QNT003 h", "QNT003 t" }));
    }

    [Test]
    public async Task ConversionOperatorReturnIsAQuantity()
    {
        const string source = """
                              internal readonly struct Span
                              {
                                  internal readonly float Value;
                                  internal Span(float value) { Value = value; }

                                  public static implicit operator Metre(Span s) => s.Value;
                                  public static implicit operator Span(Metre m) => new Span(m);
                              }

                              internal readonly struct Lapse
                              {
                                  internal readonly float Value;

                                  public static explicit operator Second(Lapse l) => l.Value;
                              }

                              internal static class Physics
                              {
                                  internal static void Use(Span s, Lapse l, Metre h, Second t)
                                  {
                                      Metre implicitOk = s;
                                      Second explicitOk = (Second)l;
                                      Second bad = s;
                                      Metre explicitBad = (Metre)s + t;
                                      Span fromMetre = h;
                                      Span fromSecond = t;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 s", "QNT001 (Metre)s + t", "QNT003 t" }));
    }

    [Test]
    public async Task CastThroughConversionOperatorIsCheckedAgainstTheOperatorReturn()
    {
        const string source = """
                              internal readonly struct Span
                              {
                                  internal readonly float Value;

                                  public static implicit operator Metre(Span s) => s.Value;
                              }

                              internal static class Physics
                              {
                                  internal static void Use(Span s, Metre h)
                                  {
                                      Metre ok = (Metre)s;
                                      Metre okImplicit = s;
                                      _ = (Second)s;
                                      _ = (Metre)s + h;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT008 (Second)s" }));
    }

    [Test]
    public async Task AliasCastThroughConversionOperatorClaimsItsTarget()
    {
        const string source = """
                              internal readonly struct Span
                              {
                                  internal readonly float Value;

                                  public static implicit operator Metre(Span s) => s.Value;
                              }

                              internal static class Physics
                              {
                                  internal static void Use(Span s, Metre h, Second w)
                                  {
                                      Second t = (Second)s;
                                      Second sum = t + w;
                                      Metre bad = t;
                                      _ = (Second)s + h;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EquivalentTo(new[]
            {
                "QNT008 (Second)s", "QNT002 t", "QNT008 (Second)s", "QNT001 (Second)s + h",
            }));
    }

    [Test]
    public async Task ImplicitConversionOperatorToTheWrongAliasReportsTheAssignment()
    {
        const string source = """
                              internal readonly struct Span
                              {
                                  internal readonly float Value;

                                  public static implicit operator Metre(Span s) => s.Value;
                              }

                              internal static class Physics
                              {
                                  internal static void Use(Span s)
                                  {
                                      Second t = s;
                                      Second viaFloat = (float)s;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 s", "QNT002 (float)s" }));
    }

    [Test]
    public async Task LiteralArgumentThroughAGenericDelegatePasses()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Use(Func<Metre, Second> f, float raw)
                                  {
                                      f(2f);
                                      f(raw);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT003 raw" }));
    }

    [Test]
    public async Task FrameworkConversionOperatorsKeepTheQuantityOfTheOperand()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Use(Metre distance, Second time)
                                  {
                                      Second viaHalf = (float)(Half)distance;
                                      Second viaInt128 = (float)(Int128)distance;
                                      Metre ok = (float)(Half)distance;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 (float)(Half)distance", "QNT002 (float)(Int128)distance" }));
    }

    [Test]
    public async Task CastToAnAliasWithHalfStorageIsAClaim()
    {
        const string halfCatalog = """
                                   length | Metre | float | length=1
                                   time | Second | float | time=1
                                   height | Metre16 | global::System.Half | length=1
                                   """;

        const string source = """
                              internal static class Physics
                              {
                                  internal static void Use(float raw, Second time)
                                  {
                                      Metre16 claimed = (Metre16)raw;
                                      Metre16 bad = (Metre16)time;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, halfCatalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT008 (Metre16)time" }));
    }

    [Test]
    public async Task ConversionOperatorBodyIsCheckedAsAMethod()
    {
        const string source = """
                              internal readonly struct Span
                              {
                                  internal readonly Second Elapsed;

                                  public static implicit operator Metre(Span s) => s.Elapsed;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT004 s.Elapsed" }));
    }

    [Test]
    public async Task PublicDelegateReturnAndConversionOperatorsAreReported()
    {
        const string source = """
                              public delegate Metre Measure();
                              public delegate void Handler(Second t);

                              public readonly struct Span
                              {
                                  public static implicit operator Metre(Span s) => 0f;
                                  public static explicit operator Span(Kelvin k) => default;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Where(item => item.Id == "QNT009").Select(item => SpanText(item)),
            Is.EquivalentTo(new[] { "Metre", "Second", "Metre", "Kelvin" }));
    }

    [Test]
    public async Task FusedMultiplyAddKeepsTheAbsoluteFlagOfTheAddend()
    {
        const string source = """
                              using System;
                              using System.Numerics;

                              internal static class Physics
                              {
                                  internal static void Use(Kelvin a, KelvinDelta d, Ratio r, Vector<Kelvin> va, Vector<KelvinDelta> vd)
                                  {
                                      _ = MathF.FusedMultiplyAdd(d, r, a) + a;
                                      _ = MathF.FusedMultiplyAdd(d, r, d) + a;
                                      Kelvin ok = MathF.FusedMultiplyAdd(d, r, a) + d;
                                      _ = Vector.FusedMultiplyAdd(vd, new Vector<float>(2f), va) + va;
                                      _ = Vector.FusedMultiplyAdd(vd, new Vector<float>(2f), vd) + va;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, KindCatalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT001 MathF.FusedMultiplyAdd(d, r, a) + a",
                    "QNT001 Vector.FusedMultiplyAdd(vd, new Vector<float>(2f), va) + va"
                }));
    }

    [Test]
    public async Task FactorSentenceNeedsASharedBaseDimension()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Use(Newton f, Metre d, Second t, Pascal p)
                                  {
                                      Pascal related = f;
                                      Metre unrelated = t;
                                      _ = d + t;
                                      _ = p + f;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, KindCatalog);

        Assert.That(
            diagnostics.Select(diagnostic => diagnostic.GetMessage()),
            Is.EqualTo(
                new[]
                {
                    "Cannot assign 'length^1 mass^1 time^-2' (Newton) to 'length^-1 mass^1 time^-2' (Pascal). " +
                    "The value has an extra factor of 'length^2'.",
                    "Cannot assign 'time' (Second) to 'length' (Metre)",
                    "Operator '+' cannot combine 'length' (Metre) and 'time' (Second)",
                    "Operator '+' cannot combine 'length^-1 mass^1 time^-2' (Pascal) and " +
                    "'length^1 mass^1 time^-2' (Newton). The right operand differs by a factor of 'length^2'."
                }));
    }

    [Test]
    public async Task PublicAsyncMethodReturningAnAliasNeedsReturnQuantity()
    {
        const string source = """
                              using System.Threading.Tasks;
                              using Magnitudo;

                              public static class Physics
                              {
                                  public static Task<Pascal> Task1() => Task.FromResult<Pascal>(1f);
                                  public static ValueTask<Pascal> Task2() => new(1f);
                                  [return: Quantity("pressure")]
                                  public static Task<Pascal> Task3() => Task.FromResult<Pascal>(1f);
                                  public static Task Plain() => Task.CompletedTask;
                                  public static Task<float> Raw() => Task.FromResult(1f);
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var reported = diagnostics.Where(item => item.Id == "QNT009").ToArray();
        Assert.That(reported.Select(item => SpanText(item)), Is.EquivalentTo(new[] { "Task<Pascal>", "ValueTask<Pascal>" }));
        Assert.That(
            reported.Single(item => SpanText(item) == "Task<Pascal>").GetMessage(),
            Is.EqualTo(
                "'Task1' has quantity 'length^-1 mass^1 time^-2' (Pascal) from an alias, which other assemblies cannot see. Add [Quantity(\"pressure\")]."));
        Assert.That(reported[0].Properties["Target"], Is.EqualTo("return"));
    }

    [Test]
    public async Task AddingTwoAbsoluteValuesIsAnError()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Use(Kelvin a, Kelvin b, KelvinDelta d)
                                  {
                                      _ = a + b;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, KindCatalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT001"));
            Assert.That(
                diagnostic.GetMessage(),
                Is.EqualTo(
                    "Operator '+' cannot combine 'temperature (absolute)' (Kelvin, KelvinDelta) " +
                    "and 'temperature (absolute)' (Kelvin, KelvinDelta)"));
        });
    }

    [Test]
    public async Task SubtractingAbsoluteValuesGivesARelativeValue()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Use(Kelvin a, Kelvin b, KelvinDelta d)
                                  {
                                      KelvinDelta difference = a - b;
                                      Kelvin asKelvin = a - b;
                                      _ = (a - b) + a;
                                      _ = (a - b) + (a - b);
                                      _ = (a - b) - a;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, KindCatalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT001 (a - b) - a" }));
    }

    [Test]
    public async Task AbsolutePlusRelativeStaysAbsolute()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Use(Kelvin t, KelvinDelta d)
                                  {
                                      Kelvin sum = t + d;
                                      Kelvin sumLeft = d + t;
                                      Kelvin lower = t - d;
                                      _ = (t + d) + t;
                                      _ = (t - d) + t;
                                      _ = (d + t) + t;
                                      _ = (t + d) + d;
                                      _ = d - t;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, KindCatalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT001 (t + d) + t", "QNT001 (t - d) + t", "QNT001 (d + t) + t", "QNT001 d - t"
                }));
    }

    [Test]
    public async Task LiteralsAdoptTheAbsoluteSide()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Use(Kelvin t)
                                  {
                                      _ = (t + 1f) + t;
                                      _ = (t - 1f) + t;
                                      _ = (1f + t) + t;
                                      _ = (t + 1f) - t;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, KindCatalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT001 (t + 1f) + t", "QNT001 (t - 1f) + t", "QNT001 (1f + t) + t" }));
    }

    [Test]
    public async Task CompoundAssignmentFollowsTheAffineRules()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Use(Kelvin t, Kelvin other, KelvinDelta d)
                                  {
                                      t += d;
                                      t -= d;
                                      t += other;
                                      d -= other;
                                      d += other;
                                      t -= other;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, KindCatalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT001 t += other", "QNT001 d -= other" }));
    }

    [Test]
    public async Task GeneratedConversionsReturnAbsoluteValues()
    {
        const string source = """
                              namespace Numos.Units;

                              [Magnitudo.UnitConversions]
                              public static partial class Temperatures;

                              internal static class Use
                              {
                                  internal static void Run(float a, float b)
                                  {
                                      _ = Temperatures.FromCelsius(a) - Temperatures.FromCelsius(b);
                                      _ = Temperatures.FromCelsius(a) + Temperatures.FromCelsius(b);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, KindCatalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT001 Temperatures.FromCelsius(a) + Temperatures.FromCelsius(b)" }));
    }

    [Test]
    public async Task ProductsAndQuotientsDropTheAbsoluteFlag()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Use(Pascal p, CubicMetre v, Mole n, GasConstant r, Kelvin t)
                                  {
                                      Kelvin temperature = p * v / (n * r);
                                      _ = temperature + (p * v / (n * r));
                                      _ = t * 2f + t;
                                      _ = System.MathF.Max(t, t) - t;
                                      _ = (p * v / (n * r)) - t;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, KindCatalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT001" }));
        Assert.That(SpanText(diagnostics.Single()), Is.EqualTo("(p * v / (n * r)) - t"));
    }

    [Test]
    public async Task ComparisonsAndAssignmentsIgnoreTheAbsoluteFlag()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void Accept(Kelvin value) { }

                                  private static KelvinDelta Pass(Kelvin value) => value;

                                  internal static void Use(Kelvin t, Kelvin other, KelvinDelta d)
                                  {
                                      _ = t < other;
                                      _ = t >= d;
                                      _ = t == d;
                                      _ = d != t;
                                      Accept(d);
                                      Kelvin fromDelta = d;
                                      KelvinDelta fromAbsolute = t;
                                      _ = t > 0f ? t : d;
                                      _ = (t > 0f ? t : d) + t;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, KindCatalog);

        Assert.That(diagnostics, Is.Empty);
    }

    private static ImmutableArray<Diagnostic> ParseCatalog(string catalog)
    {
        GenerateAliases(CreateCompilation("internal static class C { }"), catalog, out var diagnostics);
        return diagnostics;
    }

    private const string DerivedBase = """
                                       length | Metre | float | length=1
                                       time | Second | float | time=1
                                       mass | Kilogram | float | mass=1
                                       """;

    private static string[] CatalogMessages(string catalog)
    {
        return ParseCatalog(catalog).Select(diagnostic => diagnostic.GetMessage()).ToArray();
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeDerived(string body, string catalog)
    {
        return await Analyze("internal static class C { " + body + " }", DerivedBase + "\n" + catalog);
    }

    [Test]
    public async Task DerivedLineQuotientResolvesToTheCombinedDimension()
    {
        const string catalog = """
                               force | Newton | float | mass * length / time^2
                               area | SquareMetre | float | length^2
                               pressure | Pascal | float | force / area
                               """;

        var diagnostics = await AnalyzeDerived(
            "static Pascal F(Kilogram m, Metre l, Second t) => m / l / (t * t);", catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task DerivedLineWithPowerHasTheScaledExponent()
    {
        var diagnostics = await AnalyzeDerived(
            "static SquareMetre F(Metre a, Metre b) => a * b;\n" +
            "static Metre G(Metre a, Metre b) => a * b;",
            "area | SquareMetre | float | length^2");

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT004" }));
    }

    [Test]
    public async Task DerivedLineAppliesAPowerToAParenthesizedExpression()
    {
        var diagnostics = await AnalyzeDerived(
            "static Q F(Metre l, Second t, Kilogram m) => (l / t) * (l / t) * m;",
            "energy | Q | float | (length / time)^2 * mass");

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task DerivedLineAcceptsOneWhitespaceAndSignedPowers()
    {
        var diagnostics = await AnalyzeDerived(
            "static F A(Second t) => 1f / t;\nstatic F2 B(Second t) => 1f / (t * t);\nstatic U D(Metre a, Metre b) => a / b;",
            "frequency | F | float | 1/time\nfrequency2 | F2 | float | time ^ -2\nunit | U | float | length^+0 / length^0");

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task DerivedLineMayReferenceALaterLine()
    {
        var diagnostics = await AnalyzeDerived(
            "static Pascal F(Newton f, SquareMetre a) => f / a;",
            "pressure | Pascal | float | force / area\n" +
            "force | Newton | float | mass * length / time^2\n" +
            "area | SquareMetre | float | length^2");

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public void DerivedLineMayReferenceALineInAnotherFile()
    {
        var compilation = GenerateAliases(
            CreateCompilation("internal static class C { internal static Hertz H; }"),
            [
                new InMemoryAdditionalText("A.magnitudo", "frequency | Hertz | float | 1 / time"),
                new InMemoryAdditionalText("B.magnitudo", "time | Second | float | time=1")
            ],
            out ImmutableArray<Diagnostic> diagnostics);

        Assert.Multiple(() =>
        {
            Assert.That(diagnostics, Is.Empty);
            Assert.That(
                compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error),
                Is.Empty);
        });
    }

    [Test]
    public void DerivedLineReportsAnUnknownReferenceOnItsLine()
    {
        var diagnostic = ParseCatalog(DerivedBase + "\nspeed | Speed | float | length / duration").Single();
        var span = diagnostic.Location.GetLineSpan();

        Assert.Multiple(() =>
        {
            Assert.That(
                diagnostic.GetMessage(),
                Is.EqualTo("Invalid units catalog: Dimensions reference unknown quantity 'duration'."));
            Assert.That(span.StartLinePosition.Line, Is.EqualTo(3));
        });
    }

    [Test]
    public void ColonInsteadOfEqualsIsASyntaxError()
    {
        Assert.That(
            CatalogMessages("pressure | Pascal | float | mass:1"),
            Is.EqualTo(new[] { "Invalid units catalog: Invalid dimension expression 'mass:1': unexpected ':'." }));
    }

    [Test]
    public void BareIdentifierWithoutAQuantityIsAnUnknownReference()
    {
        Assert.That(
            CatalogMessages("pressure | Pascal | float | mass"),
            Is.EqualTo(new[] { "Invalid units catalog: Dimensions reference unknown quantity 'mass'." }));
    }

    [Test]
    public void BareIdentifierIsAReferenceNotAPair()
    {
        Assert.That(CatalogMessages(DerivedBase + "\nl2 | L2 | float | length"), Is.Empty);
    }

    [Test]
    public void DerivedLinesThatFormACycleAreBothSkipped()
    {
        var diagnostics = ParseCatalog(
            DerivedBase + "\na | A | float | b\nb | B | float | a\nc | C | float | a * length");

        Assert.Multiple(() =>
        {
            Assert.That(diagnostics, Has.Length.EqualTo(3));
            Assert.That(diagnostics[0].GetMessage(), Does.Contain("depends on itself").And.Contain("a -> b -> a"));
            Assert.That(diagnostics[1].GetMessage(), Does.Contain("depends on itself"));
            Assert.That(diagnostics[2].GetMessage(), Does.Contain("reference quantity 'a'"));
            Assert.That(diagnostics.Select(diagnostic => diagnostic.Location.GetLineSpan().StartLinePosition.Line),
                Is.EqualTo(new[] { 3, 4, 5 }));
        });
    }

    [Test]
    public void DerivedLineMayReferenceItself()
    {
        Assert.That(
            CatalogMessages("a | A | float | a"),
            Is.EqualTo(new[] { "Invalid units catalog: Quantity 'a' depends on itself: a -> a." }));
    }

    [TestCase("length /", "Invalid dimension expression 'length /': expected a quantity ID, '1', or '('.")]
    [TestCase("length * * time", "Invalid dimension expression 'length * * time': expected a quantity ID, '1', or '(' but found '*'.")]
    [TestCase("(length", "Invalid dimension expression '(length': expected ')'.")]
    [TestCase("length)", "Invalid dimension expression 'length)': unexpected ')'.")]
    [TestCase("length^", "Invalid dimension expression 'length^': expected an integer after '^'.")]
    [TestCase("length^x", "Invalid dimension expression 'length^x': expected an integer after '^'.")]
    [TestCase("length^1.5", "Invalid dimension expression 'length^1.5': unexpected '.'.")]
    [TestCase("2 * length", "Invalid dimension expression '2 * length': expected a quantity ID, '1', or '(' but found '2'.")]
    [TestCase("length time", "Invalid dimension expression 'length time': unexpected 't'.")]
    [TestCase("length^99999999999", "Invalid dimension expression 'length^99999999999': a dimension exponent is outside the range of an integer.")]
    public void DerivedLineRejectsBadSyntax(string expression, string message)
    {
        Assert.That(
            CatalogMessages(DerivedBase + "\nx | X | float | " + expression),
            Is.EqualTo(new[] { "Invalid units catalog: " + message }));
    }

    [Test]
    public void DerivedLineReportsAnExponentOverflow()
    {
        Assert.That(
            CatalogMessages(DerivedBase + "\nx | X | float | (length^2000000000)^2\ny | Y | float | x^2"),
            Is.EqualTo(new[]
            {
                "Invalid units catalog: A dimension exponent is outside the range of an integer.",
                "Invalid units catalog: Dimensions reference quantity 'x', which is skipped because its line has an error."
            }));
    }

    [Test]
    public void DerivedLineReferencingASkippedLineIsSkippedWithItsOwnError()
    {
        var compilation = GenerateAliases(
            CreateCompilation("internal static class C { internal static Speed S; internal static Metre M; }"),
            DerivedBase + "\nbad | Bad | float | length=1.5\nspeed | Speed | float | bad / time",
            out ImmutableArray<Diagnostic> diagnostics);

        Assert.Multiple(() =>
        {
            Assert.That(diagnostics, Has.Length.EqualTo(2));
            Assert.That(
                diagnostics[1].GetMessage(),
                Does.Contain("quantity 'bad', which is skipped because its line has an error"));
            Assert.That(
                compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                    .Select(diagnostic => diagnostic.GetMessage()),
                Has.Some.Contain("Speed"));
        });
    }

    [Test]
    public void DerivedLineSkippedByItsOwnErrorDoesNotBlockTheOthers()
    {
        var compilation = GenerateAliases(
            CreateCompilation("internal static class C { internal static Y V; }"),
            DerivedBase + "\nx | X | float | nope\ny | Y | float | length",
            out ImmutableArray<Diagnostic> diagnostics);

        Assert.Multiple(() =>
        {
            Assert.That(diagnostics, Has.Length.EqualTo(1));
            Assert.That(
                compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error),
                Is.Empty);
        });
    }

    [Test]
    public async Task DerivedLineDeclaresItsOwnKindAndDoesNotInheritOne()
    {
        const string catalog = """
                               energy | Joule | float | mass * length^2 / time^2 | kind=energy
                               work | Work | float | energy
                               torque | NewtonMetre | float | energy | kind=torque
                               """;

        var diagnostics = await AnalyzeDerived(
            "static Joule A(NewtonMetre t) => t;\n" +
            "static Work B(Joule e) => e;\n" +
            "static Joule D(Work w) => w;",
            catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT004" }));
    }

    [Test]
    public async Task DerivedLineDoesNotInheritTheAffineFlag()
    {
        const string catalog = """
                               temperature | Kelvin | float | temperature=1 | affine
                               temperatureDelta | KelvinDelta | float | temperature
                               """;

        var diagnostics = await AnalyzeDerived(
            "static KelvinDelta Sum(KelvinDelta a, KelvinDelta b) => a + b;\n" +
            "static Kelvin Bad(Kelvin a, Kelvin b) => a + b;",
            catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT001" }));
    }

    private static string SiCatalog =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Catalogs", "SI.magnitudo"));

    [Test]
    public void BundledSiCatalogParsesWithoutErrors()
    {
        Assert.That(ParseCatalog(SiCatalog), Is.Empty);
    }

    [Test]
    public async Task BundledSiCatalogHasTheExpectedDimensions()
    {
        const string source = """
                              internal static class C
                              {
                                  static Pascal Pressure(Kilogram m, Metre l, Second t) => m / l / (t * t);
                                  static Ohm Resistance(Kilogram m, Metre l, Second t, Ampere i) => m * l * l / (t * t * t * i * i);
                                  static Tesla Flux(Kilogram m, Second t, Ampere i) => m / (t * t * i);
                                  static Henry Inductance(Kilogram m, Metre l, Second t, Ampere i) => m * l * l / (t * t * i * i);
                                  static Siemens Conductance(Ohm r) => 1f / r;
                                  static Joule Energy(Newton f, Metre l) => f * l;
                                  static Watt Power(Joule e, Second t) => e / t;
                                  static Volt Voltage(Watt w, Ampere i) => w / i;
                                  static Hertz Frequency(Second t) => 1f / t;
                                  static JoulePerKelvin Capacity(Joule e, Kelvin k) => e / k;
                                  static MetrePerSecondSquared Acceleration(Metre l, Second t) => l / (t * t);
                                  static Radian Angle(Metre a, Metre b) => a / b;
                              }
                              """;

        Assert.That(await Analyze(source, SiCatalog), Is.Empty);
    }

    [Test]
    public async Task BundledSiCatalogDistinguishesTorqueFromEnergy()
    {
        var diagnostics = await Analyze(
            "internal static class C { static Joule F(NewtonMetre t) => t; }", SiCatalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT004" }));
    }

    [Test]
    public void BundledSiCatalogGeneratesConversions()
    {
        var compilation = GenerateAliases(
            CreateCompilation("internal static class C { internal static float K = Magnitudo.Generated.UnitConversions.FromCelsius(20f); internal static float P = Magnitudo.Generated.UnitConversions.FromKilopascal(101f); }"),
            SiCatalog,
            out ImmutableArray<Diagnostic> diagnostics);

        Assert.Multiple(() =>
        {
            Assert.That(diagnostics, Is.Empty);
            Assert.That(
                compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error),
                Is.Empty);
        });
    }

    [Test]
    public async Task ProjectCatalogCanDeriveFromSiIds()
    {
        var diagnostics = await Analyze(
            "internal static class C { static Wavenumber F(Metre l) => 1f / l; }",
            SiCatalog + "\nwavenumber | Wavenumber | float | 1 / length");

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task RecordParameterWithoutAttributesReportsParameterAndProperty()
    {
        const string source = """
                              public sealed record Op(Pascal Pressure, Kelvin Temperature);
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var reported = diagnostics.Where(item => item.Id == "QNT009").ToArray();
        Assert.That(reported, Has.Length.EqualTo(2));
        var diagnostic = reported[1];
        Assert.Multiple(() =>
        {
            Assert.That(
                diagnostic.GetMessage(),
                Is.EqualTo(
                    "'Temperature' has quantity 'temperature' (Kelvin) from an alias, which other assemblies cannot see. Add [Quantity(\"temperature\")] and [property: Quantity(\"temperature\")]."));

            Assert.That(SpanText(diagnostic), Is.EqualTo("Kelvin"));
            Assert.That(diagnostic.Properties["Target"], Is.EqualTo("parameter"));
            Assert.That(diagnostic.Properties["RecordProperty"], Is.EqualTo("true"));
            Assert.That(diagnostic.Properties["ParameterMissing"], Is.EqualTo("true"));
        });
    }

    [Test]
    public async Task RecordParameterWithOnlyQuantityStillNeedsTheProperty()
    {
        const string source = """
                              using Magnitudo;

                              public sealed record Op([Quantity("temperature")] Kelvin Temperature);
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single(item => item.Id == "QNT009");
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.GetMessage(), Does.EndWith("Add [property: Quantity(\"temperature\")]."));
            Assert.That(diagnostic.Properties["RecordProperty"], Is.EqualTo("true"));
            Assert.That(diagnostic.Properties["ParameterMissing"], Is.EqualTo("false"));
        });
    }

    [Test]
    public async Task RecordParameterWithOnlyPropertyAttributeStillNeedsTheParameter()
    {
        const string source = """
                              using Magnitudo;

                              public sealed record Op([property: Quantity("temperature")] Kelvin Temperature);
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single(item => item.Id == "QNT009");
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.GetMessage(), Does.EndWith("Add [Quantity(\"temperature\")]."));
            Assert.That(diagnostic.Properties["RecordProperty"], Is.EqualTo("false"));
            Assert.That(diagnostic.Properties["ParameterMissing"], Is.EqualTo("true"));
        });
    }

    [Test]
    public async Task RecordParameterWithBothAttributesIsSilent()
    {
        const string source = """
                              using Magnitudo;

                              public sealed record Op(
                                  [Quantity("temperature")] [property: Quantity("temperature")] Kelvin Temperature,
                                  [ElementQuantity("length")] [property: ElementQuantity("length")] Metre[] Path);
                              public readonly record struct Pt(
                                  [Quantity("length")] [property: Quantity("length")] Metre X);
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Where(item => item.Id == "QNT009"), Is.Empty);
    }

    [Test]
    public async Task RecordWithExplicitBodyPropertyNeedsOnlyTheParameterAttribute()
    {
        const string source = """
                              using Magnitudo;

                              public sealed record Op([Quantity("temperature")] Kelvin Temperature)
                              {
                                  [Quantity("temperature")] public Kelvin Temperature { get; init; } = Temperature;
                              }
                              public sealed record Bare(Kelvin Temperature)
                              {
                                  [Quantity("temperature")] public Kelvin Temperature { get; init; } = Temperature;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single(item => item.Id == "QNT009");
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.GetMessage(), Does.EndWith("Add [Quantity(\"temperature\")]."));
            Assert.That(diagnostic.Properties.ContainsKey("RecordProperty"), Is.False);
        });
    }

    [Test]
    public async Task InternalRecordParameterIsNotReported()
    {
        const string source = "internal sealed record Op(Kelvin Temperature);";

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Where(item => item.Id == "QNT009"), Is.Empty);
    }

    [Test]
    public async Task RecordPropertyKeepsItsQuantityInTheSameCompilation()
    {
        const string source = """
                              internal sealed record Op(Kelvin Temperature);

                              internal static class Physics
                              {
                                  internal static void Run(Op op)
                                  {
                                      Pascal wrong = op.Temperature;
                                      Kelvin right = op.Temperature;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT002"));
            Assert.That(SpanText(diagnostic), Is.EqualTo("op.Temperature"));
        });
    }

    [Test]
    public async Task RecordPropertyAttributeIsHonoredOnReferencedAssembly()
    {
        const string library = """
                               using Magnitudo;

                               public sealed record Op(
                                   [Quantity("temperature")] [property: Quantity("temperature")] Kelvin Temperature,
                                   [Quantity("length")] Metre Reach);
                               """;

        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Op op)
                                  {
                                      Pascal wrong = op.Temperature;
                                      Kelvin right = op.Temperature;
                                      Pascal plain = op.Reach;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(
            source,
            Catalog,
            CompileLibrary(library, Catalog));

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT002"));
            Assert.That(SpanText(diagnostic), Is.EqualTo("op.Temperature"));
        });
    }

    private const string UnitsCatalog =
        "temperature | Kelvin | float | temperature=1\n" +
        "pressure | Pascal | float | mass=1,length=-1,time=-2";

    [Test]
    public void DefaultHostHasUnitConstants()
    {
        var compilation = GenerateAliases(
            CreateCompilation("static class C { }"), UnitsCatalog, out var generatorDiagnostics);

        var units = compilation.GetTypeByMetadataName("Magnitudo.Generated.UnitConversions+Units");
        Assert.Multiple(() =>
        {
            Assert.That(generatorDiagnostics, Is.Empty);
            Assert.That(WarningsAndErrors(compilation), Is.Empty);
            Assert.That(units, Is.Not.Null);
            Assert.That(units!.DeclaredAccessibility, Is.EqualTo(Accessibility.Public));
            Assert.That(
                units.GetMembers().OfType<IFieldSymbol>().Select(field => field.Name),
                Is.EqualTo(new[] { "Kelvin", "Pascal" }));
            Assert.That(GeneratedSource(compilation), Does.Contain("[global::Magnitudo.QuantityAttribute(\"pressure\")]"));
            Assert.That(GeneratedSource(compilation), Does.Contain("public const global::System.Single Pascal = 1.0f;"));
        });
    }

    [Test]
    public void ConversionHostHasUnitConstantsWithoutConversionLines()
    {
        var compilation = GenerateAliases(
            CreateCompilation("[Magnitudo.UnitConversions]\npublic static partial class Hosts;"),
            UnitsCatalog,
            out var generatorDiagnostics);

        Assert.Multiple(() =>
        {
            Assert.That(generatorDiagnostics, Is.Empty);
            Assert.That(WarningsAndErrors(compilation), Is.Empty);
            Assert.That(compilation.GetTypeByMetadataName("Hosts+Units"), Is.Not.Null);
            Assert.That(compilation.GetTypeByMetadataName("Magnitudo.Generated.UnitConversions"), Is.Null);
        });
    }

    [TestCase("[Magnitudo.UnitConversions]\npublic static partial class Units;")]
    [TestCase("[Magnitudo.UnitConversions]\npublic static partial class Hosts { public const int Units = 1; }")]
    public void HostThatCannotHoldUnitsStillCompiles(string source)
    {
        var compilation = GenerateAliases(CreateCompilation(source), UnitsCatalog, out var generatorDiagnostics);

        Assert.Multiple(() =>
        {
            Assert.That(generatorDiagnostics, Is.Empty);
            Assert.That(WarningsAndErrors(compilation), Is.Empty);
        });
    }

    [Test]
    public void DefaultHostWithoutConversionLinesStillHasUnits()
    {
        var compilation = GenerateAliases(CreateCompilation("static class C { }"), UnitsCatalog, out _);

        Assert.That(compilation.GetTypeByMetadataName("Magnitudo.Generated.UnitConversions+Units"), Is.Not.Null);
    }

    [Test]
    public void UnitConstantsUseTheLiteralOfTheStorageType()
    {
        const string catalog = """
                               length | Metre | double | length=1
                               mass | Gram | decimal | mass=1
                               count | Count | int | count=1
                               big | Big | ulong | bytes=1
                               opt | Maybe | float? | time=1
                               name | Label | string | 1
                               flag | Flag | System.Boolean | 1
                               """;

        var compilation = GenerateAliases(CreateCompilation("static class C { }"), catalog, out _);
        var units = compilation.GetTypeByMetadataName("Magnitudo.Generated.UnitConversions+Units")!;
        string generated = GeneratedSource(compilation);

        Assert.Multiple(() =>
        {
            Assert.That(WarningsAndErrors(compilation), Is.Empty);
            Assert.That(generated, Does.Contain("public const global::System.Double Metre = 1.0d;"));
            Assert.That(generated, Does.Contain("public const global::System.Decimal Gram = 1.0m;"));
            Assert.That(generated, Does.Contain("public const global::System.Int32 Count = 1;"));
            Assert.That(generated, Does.Contain("public const global::System.UInt64 Big = 1UL;"));
            Assert.That(generated, Does.Contain("public const global::System.Single Maybe = 1.0f;"));
            Assert.That(
                units.GetMembers().OfType<IFieldSymbol>().Select(field => field.Name),
                Is.EquivalentTo(new[] { "Big", "Count", "Gram", "Maybe", "Metre" }));
        });
    }

    [Test]
    public async Task LogOfAValueInAUnitHasNoDiagnostic()
    {
        const string source = """
                              using System;

                              internal static class C
                              {
                                  internal static Ratio Run(Pascal pressure)
                                  {
                                      return (float)Math.Log(pressure / Magnitudo.Generated.UnitConversions.Units.Pascal);
                                  }
                              }
                              """;

        var diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task LogOfAnUnscaledQuantityStillReportsQnt006()
    {
        const string source = """
                              using System;

                              internal static class C
                              {
                                  internal static Ratio Run(Pascal pressure) => (float)Math.Log(pressure);
                              }
                              """;

        var diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT006" }));
    }

    [Test]
    public async Task VariablePowerOfAValueInAUnitHasNoDiagnostic()
    {
        const string source = """
                              using System;

                              internal static class C
                              {
                                  internal static Ratio Run(Mole concentration, float order)
                                  {
                                      return (float)Math.Pow(concentration / Magnitudo.Generated.UnitConversions.Units.Mole, order);
                                  }
                              }
                              """;

        var diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task ExpTimesAUnitRebuildsAQuantityWithoutQnt004()
    {
        const string source = """
                              using System;

                              internal static class C
                              {
                                  internal static Mole Run(float logN) =>
                                      (float)Math.Exp(logN) * Magnitudo.Generated.UnitConversions.Units.Mole;
                              }
                              """;

        var diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task ExpWithoutAUnitStillReportsQnt004()
    {
        const string source = """
                              using System;

                              internal static class C
                              {
                                  internal static Mole Run(float logN) => (float)Math.Exp(logN);
                              }
                              """;

        var diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT004" }));
    }

    [Test]
    public async Task UnitConstantIsAQuantityNotALiteral()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static void Run() { Kelvin k = Magnitudo.Generated.UnitConversions.Units.Pascal; }
                              }
                              """;

        var diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task UnitConstantAddedToAnotherQuantityReportsQnt001()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static float Run(Kelvin t) => t + Magnitudo.Generated.UnitConversions.Units.Pascal;
                              }
                              """;

        var diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT001" }));
    }

    [Test]
    public async Task UnitConstantIsNotALiteralForTheUncheckedRule()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static void Run(Kelvin t, float raw)
                                  {
                                      _ = raw + Magnitudo.Generated.UnitConversions.Units.Pascal;
                                      _ = t + Magnitudo.Generated.UnitConversions.Units.Kelvin;
                                  }
                              }
                              """;

        var diagnostics = await AnalyzeWithUnchecked(source, Catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT007" }));
        Assert.That(SpanText(diagnostics[0]), Is.EqualTo("raw"));
    }

    [Test]
    public async Task UnitConstantKeepsTheKindOfItsQuantity()
    {
        const string catalog = """
                               energy | Joule | float | mass=1,length=2,time=-2 | kind=energy
                               torque | NewtonMetre | float | mass=1,length=2,time=-2 | kind=torque
                               """;

        const string source = """
                              internal static class C
                              {
                                  internal static void Run() { NewtonMetre n = Magnitudo.Generated.UnitConversions.Units.Joule; }
                              }
                              """;

        var diagnostics = await Analyze(source, catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task UnitConstantKeepsTheAffineFlagOfItsQuantity()
    {
        const string catalog = """
                               temperature | Kelvin | float | temperature=1 | affine
                               """;

        const string source = """
                              internal static class C
                              {
                                  internal static Kelvin Run() =>
                                      Magnitudo.Generated.UnitConversions.Units.Kelvin + Magnitudo.Generated.UnitConversions.Units.Kelvin;
                              }
                              """;

        var diagnostics = await Analyze(source, catalog);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT001" }));
    }

    [Test]
    public async Task UnitConstantOfAReferencedLibraryHostCarriesItsQuantity()
    {
        MetadataReference library = CompileLibrary(
            "[Magnitudo.UnitConversions]\npublic static partial class Hosts;",
            Catalog);

        const string source = """
                              using System;

                              internal static class C
                              {
                                  internal static void Wrong() { Kelvin k = Hosts.Units.Pascal; }

                                  internal static Ratio Fine(Pascal p) => (float)Math.Log(p / Hosts.Units.Pascal);
                              }
                              """;

        var diagnostics = await Analyze(source, Catalog, library);

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task VarDeconstructionOfADeconstructMethodTakesTheOutParameterQuantities()
    {
        const string source = """
                              internal sealed class Rec
                              {
                                  internal void Deconstruct(out Metre a, out Second b)
                                  {
                                      a = default;
                                      b = default;
                                  }
                              }

                              internal static class Physics
                              {
                                  internal static void Run(Rec rec)
                                  {
                                      var (d, t) = rec;
                                      Second wrong = d;
                                      Metre ok = d;
                                      Second fine = t;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 d" }));
    }

    [Test]
    public async Task TypedDeconstructionOfADeconstructMethodIsChecked()
    {
        const string source = """
                              internal sealed class Rec
                              {
                                  internal void Deconstruct(out Metre a, out Second b)
                                  {
                                      a = default;
                                      b = default;
                                  }
                              }

                              internal static class Physics
                              {
                                  internal static void Run(Rec rec)
                                  {
                                      (Second s, Metre m) = rec;
                                      (Metre ok, Second fine) = rec;
                                      Metre x;
                                      Second y;
                                      (x, y) = rec;
                                      Second z;
                                      Metre w;
                                      (z, w) = rec;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 Second s", "QNT002 Metre m", "QNT002 z", "QNT002 w" }));
    }

    [Test]
    public async Task NestedDeconstructMethodInATupleIsChecked()
    {
        const string source = """
                              internal sealed class Rec
                              {
                                  internal void Deconstruct(out Metre a, out Second b)
                                  {
                                      a = default;
                                      b = default;
                                  }
                              }

                              internal static class Physics
                              {
                                  internal static void Run((Rec, Kelvin) pair)
                                  {
                                      var ((d, t), k) = pair;
                                      Second wrong = d;
                                      Metre ok = d;
                                      Kelvin fine = k;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 d" }));
    }

    [Test]
    public async Task ForEachDeconstructOfADeconstructMethodIsChecked()
    {
        const string source = """
                              internal sealed class Rec
                              {
                                  internal void Deconstruct(out Metre a, out Second b)
                                  {
                                      a = default;
                                      b = default;
                                  }
                              }

                              internal static class Physics
                              {
                                  internal static void Run(Rec[] recs)
                                  {
                                      foreach (var (a, b) in recs)
                                      {
                                          Second wrong = a;
                                          Metre ok = a;
                                      }

                                      foreach ((Second c, Metre d) in recs) { }
                                      foreach ((Metre e, Second f) in recs) { }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 a", "QNT002 Second c", "QNT002 Metre d" }));
    }

    [Test]
    public async Task PropertyPatternOnAGenericInputProjectsTheMember()
    {
        const string source = """
                              internal sealed class Box<T>
                              {
                                  internal T Item { get; init; } = default!;
                              }

                              internal static class Physics
                              {
                                  internal static void Run(Box<Metre> box, object obj)
                                  {
                                      if (box is { Item: Second bad }) { }
                                      if (box is { Item: Metre ok }) { }
                                      if (box is { Item: var item })
                                      {
                                          Second wrong = item;
                                      }

                                      if (obj is Box<Metre> { Item: Second alsoBad }) { }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 Second", "QNT002 item", "QNT002 Second" }));
    }

    [Test]
    public async Task ListPatternElementsTakeTheElementQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre[] xs)
                                  {
                                      if (xs is [Second first, ..]) { }
                                      if (xs is [Metre ok, ..]) { }
                                      if (xs is [var head, ..])
                                      {
                                          Second wrong = head;
                                      }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 Second", "QNT002 head" }));
    }

    [Test]
    public async Task SlicePatternBindsTheCollection()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre[] xs)
                                  {
                                      if (xs is [_, .. var rest])
                                      {
                                          Second[] wrong = rest;
                                          Metre[] ok = rest;
                                      }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 rest" }));
    }

    [Test]
    public async Task TypePatternsAreCheckedLikeDeclarationPatterns()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre x, object o)
                                  {
                                      if (x is Second) { }
                                      if (x is Metre) { }
                                      if (o is Second) { }
                                      switch (x)
                                      {
                                          case Second:
                                              break;
                                      }

                                      _ = x switch { Second => 1 };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 Second", "QNT002 Second", "QNT002 Second" }));
    }

    [Test]
    public async Task EventHandlerLambdaTakesTheDelegateParameterQuantity()
    {
        const string source = """
                              using System;

                              internal sealed class Source
                              {
                                  internal event Action<Metre> Changed;

                                  internal void Wire()
                                  {
                                      Changed += v => { Second s = v; };
                                      Changed += v => { Metre ok = v; };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 v" }));
    }

    [Test]
    public async Task ArgumentLambdaTakesTheDelegateParameterQuantity()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(Action<Metre> action) { }

                                  internal static void Use()
                                  {
                                      Run(m => { Second s = m; });
                                      Run(m => { Metre ok = m; });
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 m" }));
    }

    [Test]
    public async Task NestedLambdaTakesTheParameterOfTheReturnedDelegate()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Use()
                                  {
                                      Func<Action<Metre>> f = () => m => { Second s = m; };
                                      Func<Action<Metre>> g = () => m => { Metre ok = m; };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 m" }));
    }

    [Test]
    public async Task ReturnedLambdaTakesTheParameterOfTheReturnType()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static Func<Metre, Second> Make() => m => m;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT004 m" }));
    }

    [Test]
    public async Task NaturalTypeLambdaCarriesItsSignature()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre length, Second time)
                                  {
                                      var f = (Metre m) => m * 2f;
                                      f(time);
                                      Second s = f(length);
                                      Metre ok = f(length);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT003 time", "QNT002 f(length)" }));
    }

    [Test]
    public async Task NaturalTypeMethodGroupCarriesItsSignature()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static Metre Twice(Metre m) => m;

                                  internal static void Run(Metre length, Second time)
                                  {
                                      var g = Twice;
                                      g(time);
                                      Second s = g(length);
                                      Metre ok = g(length);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT003 time", "QNT002 g(length)" }));
    }

    [Test]
    public async Task TupleFieldsBeyondItem7ReadTheirElement()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run((Metre, Metre, Metre, Metre, Metre, Metre, Metre, Metre, Second) t)
                                  {
                                      Metre bad = t.Item9;
                                      Second ok = t.Item9;
                                      Second alsoBad = t.Item8;
                                      Second viaRest = t.Rest.Item2;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 t.Item9", "QNT002 t.Item8" }));
    }

    [Test]
    public async Task CoalesceAssignmentChecksTheValueAgainstTheTarget()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre length, Second time)
                                  {
                                      Metre? m = null;
                                      m ??= time;
                                      m ??= length;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 m ??= time" }));
    }

    [Test]
    public async Task CoalesceAssignmentResultHasTheMergedQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre? m, Metre length)
                                  {
                                      Second bad = m ??= length;
                                      Metre ok = m ??= length;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 m ??= length" }));
    }

    [Test]
    public async Task EventSubscriptionChecksAMethodGroup()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static event Action<Metre>? Changed;

                                  private static void HandleSecond(Second s) { }

                                  private static void HandleMetre(Metre m) { }

                                  internal static void Run()
                                  {
                                      Changed += HandleSecond;
                                      Changed += HandleMetre;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT003 HandleSecond" }));
    }

    [Test]
    public async Task PropertyAccessorsTakeThePropertyShadow()
    {
        const string source = """
                              internal sealed class Box
                              {
                                  private static Second s_time;

                                  public Metre Good { get; set => field = value * 2f; }

                                  public Metre BadField { get; set => field = s_time; }

                                  public Metre BadValue
                                  {
                                      get;
                                      set
                                      {
                                          Second s = value;
                                          field = value;
                                      }
                                  }

                                  public Metre InitOnly { get; init { Second s = value; field = value; } }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EquivalentTo(new[] { "QNT002 field = s_time", "QNT002 value", "QNT002 value" }));
    }

    [Test]
    public async Task UserDefinedOperatorsCheckOperandsAgainstProjectedParameters()
    {
        const string source = """
                              internal readonly struct Vec<T>
                              {
                                  public static Vec<T> operator +(Vec<T> a, Vec<T> b) => a;

                                  public static Vec<T> operator -(Vec<T> a) => a;
                              }

                              internal readonly struct Money
                              {
                                  public static Money operator *(Money m, Ratio r) => m;
                              }

                              internal static class Physics
                              {
                                  internal static void Run(
                                      Vec<Metre> lengths, Vec<Second> times, Money money, Metre length, Ratio ratio)
                                  {
                                      var bad = lengths + times;
                                      var ok = lengths + lengths;
                                      Vec<Second> wrongSum = ok;
                                      var negated = -lengths;
                                      Vec<Second> wrongNegation = negated;
                                      Vec<Metre> fine = negated;
                                      Money badMoney = money * length;
                                      Money okMoney = money * ratio;
                                      Money literal = money * 2f;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT003 times", "QNT002 ok", "QNT002 negated", "QNT003 length" }));
    }

    [Test]
    public async Task UserDefinedCompoundOperatorsCheckTheValue()
    {
        const string source = """
                              internal struct Acc<T>
                              {
                                  public void operator +=(Acc<T> o) { }

                                  public void operator -=(Acc<T> o) { }

                                  public void operator checked -=(Acc<T> o) { }
                              }

                              internal readonly struct Vec<T>
                              {
                                  public static Vec<T> operator +(Vec<T> a, Vec<T> b) => a;
                              }

                              internal static class Physics
                              {
                                  internal static void Run(Acc<Metre> a, Acc<Second> b, Vec<Metre> v, Vec<Second> w)
                                  {
                                      a += b;
                                      a += a;
                                      a -= b;
                                      v += w;
                                      v += v;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT003 b", "QNT003 b", "QNT003 w" }));
    }

    [Test]
    public async Task TupleEqualityComparesEachPosition()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre length, Second time, (Metre, Second) t, (Second, Metre) u)
                                  {
                                      bool literal = (length, time) == (time, length);
                                      bool same = (length, time) == (length, time);
                                      bool values = t != u;
                                      bool ok = t == (length, time);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT001 (length, time) == (time, length)",
                    "QNT001 (length, time) == (time, length)",
                    "QNT001 t != u",
                    "QNT001 t != u"
                }));
    }

    [Test]
    public async Task RangesKeepTheShadowOfTheReceiver()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  internal static void Run(Metre[] lengths, Span<Metre> span)
                                  {
                                      Second[] bad = lengths[1..3];
                                      Metre[] ok = lengths[1..3];
                                      Span<Second> badSpan = span[1..];
                                      Span<Metre> okSpan = span[1..];
                                      Second element = lengths[^1];
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 lengths[1..3]", "QNT002 span[1..]", "QNT002 lengths[^1]" }));
    }

    [Test]
    public async Task InlineArraysHaveTheShadowOfTheirField()
    {
        const string source = """
                              using System.Runtime.CompilerServices;

                              [InlineArray(4)]
                              internal struct Buf
                              {
                                  private Metre _element;
                              }

                              internal static class Physics
                              {
                                  internal static void Run(Buf buf, Second time, Metre length)
                                  {
                                      Second bad = buf[0];
                                      Metre ok = buf[0];
                                      buf[0] = time;
                                      buf[1] = length;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 buf[0]", "QNT002 buf[0] = time" }));
    }

    [Test]
    public async Task AnonymousObjectMembersKeepTheirQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre length, Second time)
                                  {
                                      var a = new { D = length, T = time };
                                      Second bad = a.D;
                                      Metre ok = a.D;
                                      Metre alsoBad = a.T;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 a.D", "QNT002 a.T" }));
    }

    [Test]
    public async Task WithExpressionKeepsTheShadowOfItsOperand()
    {
        const string source = """
                              internal sealed record Rec<T>(T Value);

                              internal static class Physics
                              {
                                  internal static void Run(Rec<Metre> r)
                                  {
                                      var r2 = r with { };
                                      Second bad = r2.Value;
                                      Metre ok = r2.Value;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 r2.Value" }));
    }

    [Test]
    public async Task AwaitProjectsAnyAwaitable()
    {
        const string source = """
                              using System;
                              using System.Threading.Tasks;

                              internal sealed class Wait<T>
                              {
                                  public Awaiter<T> GetAwaiter() => default;
                              }

                              internal struct Awaiter<T> : System.Runtime.CompilerServices.INotifyCompletion
                              {
                                  public bool IsCompleted => true;

                                  public T GetResult() => default!;

                                  public void OnCompleted(Action continuation) { }
                              }

                              internal static class Physics
                              {
                                  internal static async Task Run(Task<Metre> t, ValueTask<Metre> vt, Wait<Metre> w)
                                  {
                                      Second fromTask = await t;
                                      Second fromValueTask = await vt;
                                      Second fromCustom = await w;
                                      Second configured = await t.ConfigureAwait(false);
                                      Metre ok = await t;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT002 await t",
                    "QNT002 await vt",
                    "QNT002 await w",
                    "QNT002 await t.ConfigureAwait(false)"
                }));
    }

    [Test]
    public async Task PositionalRecordDeconstructionReadsTheProperties()
    {
        const string source = """
                              internal sealed record Rec(Metre A, Second B);

                              internal static class Physics
                              {
                                  internal static void Run(Rec rec)
                                  {
                                      var (a, b) = rec;
                                      Second bad = a;
                                      Metre ok = a;
                                      if (rec is (Second x, _)) { }
                                      if (rec is (Metre y, Second z)) { }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 a", "QNT002 Second" }));
    }

    [Test]
    public async Task EventWithAccessorsReadsItsDeclaredType()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  private static Action<Metre>? s_handler;

                                  internal static event Action<Metre> E { add { s_handler += value; } remove { s_handler -= value; } }

                                  internal static void Run()
                                  {
                                      E += v => { Second s = v; };
                                      E += v => { Metre m = v; };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 v" }));
    }

    [Test]
    public async Task InferredTypeArgumentGivesTheResultOfAnExtensionCall()
    {
        const string source = """
                              using System.Linq;

                              internal static class Physics
                              {
                                  internal static void Valid(Metre[] lengths)
                                  {
                                      Metre m = lengths.First();
                                      Metre n = lengths.Where(x => x > 0f).First();
                                  }

                                  internal static void Invalid(Metre[] lengths)
                                  {
                                      Second s = lengths.First();
                                      Second t = lengths.Where(x => x > 0f).First();
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EquivalentTo(new[] { "QNT002 lengths.First()", "QNT002 lengths.Where(x => x > 0f).First()" }));
    }

    [Test]
    public async Task LambdaParameterAndReturnTakeTheInferredTypeArguments()
    {
        const string source = """
                              using System.Linq;

                              internal static class Physics
                              {
                                  internal static void Valid(Metre[] lengths)
                                  {
                                      Metre[] m = lengths.Select(x => x * 2f).ToArray();
                                      _ = lengths.Select(x => { Metre t = x; return t; });
                                  }

                                  internal static void Invalid(Metre[] lengths)
                                  {
                                      Second[] s = lengths.Select(x => x * 2f).ToArray();
                                      _ = lengths.Select(x => { Second t = x; return t; });
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EquivalentTo(new[] { "QNT002 lengths.Select(x => x * 2f).ToArray()", "QNT002 x" }));
    }

    [Test]
    public async Task InferredLambdaReturnGivesTheResultOfAGenericCall()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  private static T Apply<T>(Func<T> f) => f();

                                  internal static void Valid(Metre length)
                                  {
                                      Metre m = Apply(() => length);
                                  }

                                  internal static void Invalid(Metre length)
                                  {
                                      Second t = Apply(() => length);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 Apply(() => length)" }));
    }

    [Test]
    public async Task ConflictingTypeArgumentsGiveAnUnknownResultAndNoArgumentChecks()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static T Pick<T>(T a, T b) => a;

                                  internal static void Valid(Metre length, Second time, float raw)
                                  {
                                      Metre m = Pick(length, length);
                                      Second s = Pick(length, time);
                                      Second t = Pick(time, length);
                                      Metre u = Pick(length, raw);
                                      Metre v = Pick(raw, length);
                                  }

                                  internal static void Invalid(Metre length)
                                  {
                                      Second s = Pick(length, length);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 Pick(length, length)" }));
    }

    [Test]
    public async Task QueryExpressionBindsTheRangeVariable()
    {
        const string source = """
                              using System.Linq;

                              internal static class Physics
                              {
                                  internal static void Valid(Metre[] lengths)
                                  {
                                      var q = from x in lengths select x;
                                      Metre[] m = q.ToArray();
                                      Metre[] n = (from x in lengths where x > 0f select x * 2f).ToArray();
                                  }

                                  internal static void Invalid(Metre[] lengths)
                                  {
                                      var q = from x in lengths select x;
                                      Second[] s = q.ToArray();
                                      Second[] t = (from x in lengths select x * 2f).ToArray();
                                      var r = from x in lengths select x;
                                      foreach (var y in r) { Second u = y; }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EquivalentTo(new[] { "QNT002 q.ToArray()", "QNT002 (from x in lengths select x * 2f).ToArray()", "QNT002 y" }));
    }

    [Test]
    public async Task ConstantsOfPrimitiveNumericTypesAreLiterals()
    {
        const string source = """
                              using System.Collections.Generic;

                              internal static class Physics
                              {
                                  private static void Accept(Metre m) { }

                                  internal static void Run(Metre length, List<Metre> xs)
                                  {
                                      Accept(float.NaN);
                                      xs.Add(float.PositiveInfinity);
                                      Metre m = length + float.Epsilon;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task LiteralConstantFactorKeepsTheDimension()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre length)
                                  {
                                      Second s = length * float.MaxValue;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(item => item.Id), Is.EqualTo(new[] { "QNT002" }));
    }

    [Test]
    public async Task ExtensionBlockMembersBindTheirTypeParametersToTheReceiver()
    {
        const string source = """
                              using System.Collections.Generic;
                              using System.Linq;

                              internal static class Extensions
                              {
                                  extension<T>(IEnumerable<T> xs)
                                  {
                                      public T Head => xs.First();
                                      public T Second() => xs.First();
                                  }

                                  extension(List<Metre> xs)
                                  {
                                      public Metre First2 => xs[0];
                                      public Second Wrong => xs[0];
                                  }
                              }

                              internal static class Physics
                              {
                                  internal static void Valid(Metre[] lengths, List<Metre> list)
                                  {
                                      Metre m = lengths.Head;
                                      Metre n = lengths.Second();
                                      Metre o = list.First2;
                                  }

                                  internal static void Invalid(Metre[] lengths, List<Metre> list)
                                  {
                                      Second s = lengths.Head;
                                      Second t = lengths.Second();
                                      Second u = list.First2;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EquivalentTo(new[] { "QNT004 xs[0]", "QNT002 lengths.Head", "QNT002 lengths.Second()", "QNT002 list.First2" }));
    }

    [Test]
    public async Task MembersOfAClosedGenericBaseTakeTheAliasFromTheBaseList()
    {
        const string source = """
                              using System.Collections.Generic;

                              internal class Holder<T>
                              {
                                  public T Field = default!;
                                  public T Property { get; set; } = default!;
                                  public T this[int index] => default!;
                                  public T Get() => default!;
                                  public void Put(T value) { }
                              }

                              internal class LengthHolder : Holder<Metre>
                              {
                                  internal void Inside(Second time)
                                  {
                                      Second a = Field;
                                      Second b = base.Property;
                                      Put(time);
                                  }
                              }

                              internal class Generic<T> : Holder<Metre>
                              {
                                  internal void Inside(Second time)
                                  {
                                      Second a = Field;
                                      base.Put(time);
                                  }
                              }

                              internal static class Physics
                              {
                                  private static void TakeLength(Metre length) { }

                                  internal static void Invalid(LengthHolder holder, Generic<Second> generic, Second time)
                                  {
                                      Second a = holder.Field;
                                      Second b = holder.Property;
                                      Second c = holder.Get();
                                      Second d = holder[0];
                                      holder.Put(time);
                                      Second e = generic.Field;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT002 Field", "QNT002 base.Property", "QNT003 time", "QNT002 Field", "QNT003 time",
                    "QNT002 holder.Field", "QNT002 holder.Property", "QNT002 holder.Get()", "QNT002 holder[0]",
                    "QNT003 time", "QNT002 generic.Field"
                }));
    }

    [Test]
    public async Task MembersOfAClosedGenericBaseMatchTheirQuantityInTheDerivedType()
    {
        const string source = """
                              using System.Collections.Generic;

                              internal class Holder<T>
                              {
                                  public T Field = default!;
                                  public T Property { get; set; } = default!;
                                  public T this[int index] => default!;
                                  public T Get() => default!;
                                  public void Put(T value) { }
                              }

                              internal class LengthHolder : Holder<Metre>
                              {
                                  internal void Inside(Metre length)
                                  {
                                      Metre a = Field;
                                      Metre b = base.Property;
                                      Put(length);
                                  }
                              }

                              internal class Generic<T> : Holder<Metre>
                              {
                                  internal void Inside(Metre length)
                                  {
                                      Metre a = Field;
                                      base.Put(length);
                                  }
                              }

                              internal static class Physics
                              {
                                  private static void TakeLength(Metre length) { }

                                  internal static void Valid(LengthHolder holder, Generic<Second> generic, Metre length)
                                  {
                                      TakeLength(holder.Field);
                                      TakeLength(holder.Property);
                                      TakeLength(holder.Get());
                                      TakeLength(holder[0]);
                                      holder.Put(length);
                                      Metre a = generic.Field;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task BaseTypesOfFrameworkGenericsKeepTheirAliasesThroughASubclass()
    {
        const string source = """
                              using System.Collections.Generic;

                              internal class Lengths : List<Metre> { }
                              internal class Table : Dictionary<int, Metre> { }
                              internal interface IHolder<T> { T Value { get; } }
                              internal interface ILengthHolder : IHolder<Metre> { }
                              internal record Wrapper<T>(T Value);
                              internal record LengthWrapper(Metre Value) : Wrapper<Metre>(Value);

                              internal static class Physics
                              {
                                  private static void TakeLength(Metre length) { }

                                  internal static void Invalid(Lengths lengths, Table table, ILengthHolder holder, LengthWrapper wrapper, Second time)
                                  {
                                      Second a = lengths[0];
                                      lengths.Add(time);
                                      Second b = table[0];
                                      Second c = holder.Value;
                                      Second d = wrapper.Value;
                                      foreach (var item in lengths)
                                      {
                                          Second e = item;
                                      }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT002 lengths[0]", "QNT003 time", "QNT002 table[0]", "QNT002 holder.Value",
                    "QNT002 wrapper.Value", "QNT002 item"
                }));
    }

    [Test]
    public async Task FrameworkSubclassesAndInterfaceInheritanceMatchTheirQuantity()
    {
        const string source = """
                              using System.Collections.Generic;

                              internal class Lengths : List<Metre> { }
                              internal class Table : Dictionary<int, Metre> { }
                              internal interface IHolder<T> { T Value { get; } }
                              internal interface ILengthHolder : IHolder<Metre> { }
                              internal record Wrapper<T>(T Value);
                              internal record LengthWrapper(Metre Value) : Wrapper<Metre>(Value);

                              internal static class Physics
                              {
                                  private static void TakeLength(Metre length) { }

                                  internal static void Valid(Lengths lengths, Table table, ILengthHolder holder, LengthWrapper wrapper, Metre length)
                                  {
                                      TakeLength(lengths[0]);
                                      lengths.Add(length);
                                      TakeLength(table[0]);
                                      TakeLength(holder.Value);
                                      TakeLength(wrapper.Value);
                                      foreach (var item in lengths)
                                          TakeLength(item);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task ElementAccessIntoACompositeElementKeepsItsInnerShape()
    {
        const string source = """
                              using System;
                              using System.Collections.Generic;
                              using System.Linq;

                              internal class Box<T> { public T Item = default!; }

                              internal static class Physics
                              {
                                  private static void TakeLength(Metre length) { }

                                  internal static void Invalid(
                                      Metre[][] jagged, List<List<Metre>> nested, (Metre, Second)[] pairs,
                                      Dictionary<int, (Metre, Second)> table, Box<Metre>[] boxes,
                                      Dictionary<string, Func<Metre, Metre>> handlers, Metre[,] grid, Second time)
                                  {
                                      Second a = jagged[0][1];
                                      Second[] b = jagged[0];
                                      Second c = nested[0][0];
                                      Second d = pairs[0].Item1;
                                      pairs[0].Item1 = time;
                                      Second e = table[0].Item1;
                                      Second f = boxes[0].Item;
                                      handlers["a"](time);
                                      Second g = jagged.First()[0];
                                      Second h = grid[0, 1];
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT002 jagged[0][1]", "QNT002 jagged[0]", "QNT002 nested[0][0]", "QNT002 pairs[0].Item1",
                    "QNT002 pairs[0].Item1 = time", "QNT002 table[0].Item1", "QNT002 boxes[0].Item",
                    "QNT003 time", "QNT002 jagged.First()[0]", "QNT002 grid[0, 1]"
                }));
    }

    [Test]
    public async Task ElementAccessIntoACompositeElementMatchesItsQuantity()
    {
        const string source = """
                              using System;
                              using System.Collections.Generic;
                              using System.Linq;

                              internal class Box<T> { public T Item = default!; }

                              internal static class Physics
                              {
                                  private static void TakeLength(Metre length) { }

                                  internal static void Valid(
                                      Metre[][] jagged, List<List<Metre>> nested, (Metre, Second)[] pairs,
                                      Dictionary<int, (Metre, Second)> table, Box<Metre>[] boxes,
                                      Dictionary<string, Func<Metre, Metre>> handlers, Metre[,] grid, Metre length, Second time)
                                  {
                                      TakeLength(jagged[0][1]);
                                      Metre[] a = jagged[0];
                                      TakeLength(nested[0][0]);
                                      TakeLength(pairs[0].Item1);
                                      Second b = pairs[0].Item2;
                                      TakeLength(table[0].Item1);
                                      TakeLength(boxes[0].Item);
                                      handlers["a"](length);
                                      TakeLength(jagged.First()[0]);
                                      TakeLength(grid[0, 1]);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task HatIndexAndCallResultIndexReadTheElementQuantity()
    {
        const string source = """
                              using System;
                              using System.Collections.Generic;

                              internal class Grid
                              {
                                  public int Length => 0;
                                  public Metre this[int index] => default;
                              }

                              internal static class Physics
                              {
                                  private static void TakeLength(Metre length) { }

                                  internal static void Invalid(List<Metre> list, Grid grid, Span<Metre> span, Metre[] array, Func<Metre[]> make)
                                  {
                                      Second a = list[^1];
                                      Second b = grid[^1];
                                      Second c = span[^1];
                                      Second d = array[^1];
                                      Second e = Array.Empty<Metre>()[0];
                                      Second f = make()[0];
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT002 list[^1]", "QNT002 grid[^1]", "QNT002 span[^1]", "QNT002 array[^1]",
                    "QNT002 Array.Empty<Metre>()[0]", "QNT002 make()[0]"
                }));
    }

    [Test]
    public async Task HatIndexAndCallResultIndexMatchTheElementQuantity()
    {
        const string source = """
                              using System;
                              using System.Collections.Generic;

                              internal class Grid
                              {
                                  public int Length => 0;
                                  public Metre this[int index] => default;
                              }

                              internal static class Physics
                              {
                                  private static void TakeLength(Metre length) { }

                                  internal static void Valid(List<Metre> list, Grid grid, Span<Metre> span, Metre[] array, Func<Metre[]> make)
                                  {
                                      TakeLength(list[^1]);
                                      TakeLength(grid[^1]);
                                      TakeLength(span[^1]);
                                      TakeLength(array[^1]);
                                      TakeLength(Array.Empty<Metre>()[0]);
                                      TakeLength(make()[0]);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task TargetTypedNewTakesTheShadowOfItsTarget()
    {
        const string source = """
                              using System;
                              using System.Collections.Generic;

                              internal class Box<T>
                              {
                                  public Box(T item) { }
                              }

                              internal static class Physics
                              {
                                  private static void TakeBox(Box<Metre> box) { }

                                  internal static Box<Metre> Invalid(Second time, Second[] times)
                                  {
                                      Box<Metre> a = new(time);
                                      KeyValuePair<int, Metre> b = new(0, time);
                                      List<Metre> c = new(times);
                                      Lazy<Metre> d = new(() => time);
                                      TakeBox(new(time));
                                      Box<Metre>[] e = [new(time)];
                                      return new(time);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT003 time", "QNT003 time", "QNT003 times", "QNT004 time", "QNT003 time", "QNT003 time",
                    "QNT003 time"
                }));
    }

    [Test]
    public async Task TargetTypedNewMatchesTheQuantityOfItsTarget()
    {
        const string source = """
                              using System;
                              using System.Collections.Generic;

                              internal class Box<T>
                              {
                                  public Box(T item) { }
                              }

                              internal static class Physics
                              {
                                  private static void TakeBox(Box<Metre> box) { }

                                  internal static Box<Metre> Valid(Metre length, Metre[] lengths)
                                  {
                                      Box<Metre> a = new(length);
                                      KeyValuePair<int, Metre> b = new(0, length);
                                      List<Metre> c = new(lengths);
                                      Lazy<Metre> d = new(() => length);
                                      TakeBox(new(length));
                                      Box<Metre>[] e = [new(length)];
                                      return new(length);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task AssignmentUsedAsAValueHasTheShadowOfItsTarget()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void TakeLength(Metre length) { }

                                  private static Second Return(Metre length)
                                  {
                                      return length = 5f;
                                  }

                                  internal static void Invalid(Metre length, Second time, Second other)
                                  {
                                      Second a = (length = 5f);
                                      Metre b = other = time;
                                      Second c = (length += 5f);
                                      var d = (length = 5f) + time;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT004 length = 5f", "QNT002 length = 5f", "QNT002 other = time", "QNT002 length += 5f",
                    "QNT001 (length = 5f) + time"
                }));
    }

    [Test]
    public async Task AssignmentUsedAsAValueHasNoDiagnosticForItsOwnQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void TakeLength(Metre length) { }

                                  internal static void Valid(Metre length, Metre other)
                                  {
                                      TakeLength(length = 5f);
                                      TakeLength(length += 5f);
                                      TakeLength(length = other = 5f);
                                      Metre a = (length = 5f);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task ThrowBranchesLeaveTheOtherBranchOfAConditionalOrCoalesce()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  private static void TakeLength(Metre length) { }

                                  internal static void Invalid(Metre length, Metre? maybe, bool flag)
                                  {
                                      Second a = flag ? length : throw new Exception();
                                      Second b = maybe ?? throw new Exception();
                                      var c = flag ? length : throw new Exception();
                                      Second d = c;
                                      Second e = flag ? throw new Exception() : length;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT002 flag ? length : throw new Exception()", "QNT002 maybe ?? throw new Exception()",
                    "QNT002 c", "QNT002 flag ? throw new Exception() : length"
                }));
    }

    [Test]
    public async Task ThrowBranchesOfAConditionalOrCoalesceHaveNoDiagnostics()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  private static void TakeLength(Metre length) { }

                                  internal static void Valid(Metre length, Metre? maybe, bool flag)
                                  {
                                      TakeLength(flag ? length : throw new Exception());
                                      TakeLength(maybe ?? throw new Exception());
                                      TakeLength(flag ? throw new Exception() : length);
                                      var c = flag ? length : throw new Exception();
                                      TakeLength(c);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task NullableMembersProjectTheShadowOfTheUnderlyingValue()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  private static void TakeLength(Metre length) { }

                                  internal static void Invalid(Metre length, Metre? maybe, (Metre, Second)? pair, Second time)
                                  {
                                      Second a = maybe.Value;
                                      Second b = maybe.GetValueOrDefault();
                                      _ = maybe.GetValueOrDefault(time);
                                      if (maybe is { } present)
                                      {
                                          Second c = present;
                                      }

                                      var made = new Nullable<Metre>(time);
                                      Metre d = pair.Value.Item2;
                                      var e = maybe.Value + time;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT002 maybe.Value", "QNT002 maybe.GetValueOrDefault()", "QNT003 time", "QNT002 present",
                    "QNT003 time", "QNT002 pair.Value.Item2", "QNT001 maybe.Value + time"
                }));
    }

    [Test]
    public async Task NullableMembersOfTheSameQuantityHaveNoDiagnostics()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  private static void TakeLength(Metre length) { }

                                  internal static void Valid(Metre length, Metre? maybe, Nullable<Metre> wrapped, (Metre, Second)? pair)
                                  {
                                      TakeLength(maybe.Value);
                                      TakeLength(maybe.GetValueOrDefault());
                                      TakeLength(maybe.GetValueOrDefault(length));
                                      if (maybe is { } present)
                                          TakeLength(present);

                                      TakeLength(wrapped.Value);
                                      var made = new Nullable<Metre>(length);
                                      Second a = pair.Value.Item2;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task DefaultOfAWrittenAliasHasThatQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void TakeLength(Metre length) { }

                                  internal static void Invalid(Metre length)
                                  {
                                      Metre a = default(Second);
                                      Second b = default(Metre);
                                      TakeLength(default(Second));
                                      Metre[] c = default(Second[]);
                                      var d = length + default(Second);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT002 default(Second)", "QNT002 default(Metre)", "QNT003 default(Second)",
                    "QNT002 default(Second[])", "QNT001 length + default(Second)"
                }));
    }

    [Test]
    public async Task DefaultOfTheMatchingAliasOrNoAliasHasNoDiagnostics()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void TakeLength(Metre length) { }

                                  internal static void Valid(Metre length)
                                  {
                                      Metre a = default;
                                      Metre b = default(Metre);
                                      Metre c = default(float);
                                      TakeLength(default(Metre));
                                      TakeLength(default);
                                      var d = length + default(Metre);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task LambdaWithADefaultParameterKeepsItsNaturalDelegateShadow()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Invalid(Metre length, Second time)
                                  {
                                      var f = (Metre x = 5f) => x;
                                      Second a = f();
                                      f(time);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT002 f()", "QNT003 time"
                }));
    }

    [Test]
    public async Task LambdaWithADefaultParameterOfTheMatchingQuantityHasNoDiagnostics()
    {
        const string source = """
                              internal static class Physics
                              {

                                  internal static void Valid(Metre length)
                                  {
                                      var f = (Metre x = 5f) => x;
                                      Metre a = f();
                                      Metre b = f(length);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task ConditionalAndCoalesceCompareCollectionsAndTuples()
    {
        const string source = """
                              using System.Collections.Generic;

                              internal static class Physics
                              {
                                  private static void TakeLengths(Metre[] lengths) { }

                                  internal static void Invalid(Metre length, Second time, Metre[] lengths, Second[] times, bool flag)
                                  {
                                      Metre[] a = flag ? lengths : times;
                                      var b = flag ? lengths : times;
                                      var c = lengths ?? times;
                                      (Metre, Second) d = flag ? (length, length) : (length, time);
                                      TakeLengths(flag ? lengths : times);
                                      Second e = (flag ? lengths : lengths)[0];
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT001 flag ? lengths : times", "QNT001 flag ? lengths : times", "QNT001 lengths ?? times",
                    "QNT001 flag ? (length, length) : (length, time)", "QNT001 flag ? lengths : times",
                    "QNT002 (flag ? lengths : lengths)[0]"
                }));
    }

    [Test]
    public async Task ConditionalAndCoalesceOfAgreeingCollectionsAndTuplesHaveNoDiagnostics()
    {
        const string source = """
                              using System.Collections.Generic;

                              internal static class Physics
                              {
                                  private static void TakeLengths(Metre[] lengths) { }

                                  internal static void Valid(
                                      Metre length, Second time, Metre[] lengths, List<Metre> list, IEnumerable<Metre> sequence, bool flag)
                                  {
                                      Metre[] a = flag ? lengths : null;
                                      Metre[] b = lengths ?? new Metre[0];
                                      Metre[] c = flag ? [] : lengths;
                                      (Metre, Second) d = flag ? (length, time) : (length, time);
                                      (Metre, Second) e = flag ? (length, 0f) : (length, time);
                                      TakeLengths(flag ? lengths : lengths);
                                      IEnumerable<Metre> f = flag ? list : sequence;
                                      var g = flag ? (length, time) : (length, time);
                                      Second h = g.Item2;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task OutAndRefArgumentsBelowTheRootAreChecked()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void OutPair(out (Metre, Second) pair) { pair = default; }
                                  private static void RefPair(ref (Metre, Second) pair) { }
                                  private static void OutLengths(out Metre[] lengths) { lengths = null!; }
                                  private static void RefLengths(ref Metre[] lengths) { }

                                  internal static void Invalid(Second[] times)
                                  {
                                      OutPair(out (Second, Second) a);
                                      (Second, Second) b;
                                      OutPair(out b);
                                      (Second, Second) c = default;
                                      RefPair(ref c);
                                      OutLengths(out Second[] d);
                                      OutLengths(out times);
                                      RefLengths(ref times);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT003 (Second, Second) a", "QNT003 b", "QNT003 c", "QNT003 Second[] d", "QNT003 times",
                    "QNT003 times"
                }));

        Assert.That(
            diagnostics[0].GetMessage(),
            Is.EqualTo("Argument has quantity 'time' (Second), but parameter 'pair' requires 'length' (Metre)"));

        Assert.That(
            diagnostics[3].GetMessage(),
            Is.EqualTo(
                "Argument has quantity 'elements of time' (Second), but parameter 'lengths' requires 'elements of length' (Metre)"));
    }

    [Test]
    public async Task OutAndRefArgumentsBelowTheRootOfTheMatchingQuantityHaveNoDiagnostics()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void OutPair(out (Metre, Second) pair) { pair = default; }
                                  private static void RefPair(ref (Metre, Second) pair) { }
                                  private static void OutLengths(out Metre[] lengths) { lengths = null!; }
                                  private static void OutRaw(out (float, float) pair) { pair = default; }
                                  private static void OutTime(out Second time) { time = default; }

                                  internal static void Valid()
                                  {
                                      OutPair(out (Metre, Second) a);
                                      OutPair(out var b);
                                      Second t = b.Item2;
                                      (Metre, Second) c = default;
                                      RefPair(ref c);
                                      OutLengths(out Metre[] d);
                                      OutLengths(out var e);
                                      OutPair(out _);
                                      OutLengths(out _);
                                      OutTime(out Second _);
                                      OutTime(out _);
                                      OutRaw(out (Metre, Second) f);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task RefTupleWithAPlainElementDropsTheUnit()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void RefPair(ref (Metre, Second) pair) { }

                                  internal static void Invalid()
                                  {
                                      (float, Second) pair = default;
                                      RefPair(ref pair);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(item => $"{item.Id} {SpanText(item)}"), Is.EqualTo(new[] { "QNT003 pair" }));
    }

    [Test]
    public async Task OutAndRefArgumentsReportEachMismatchedPosition()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void OutPair(out (Metre, Second) pair) { pair = default; }
                                  private static void RefPair(ref (Metre, Second) pair) { }
                                  private static void TakePair((Metre, Second) pair) { }

                                  internal static void Invalid((Second, Metre) swapped)
                                  {
                                      OutPair(out swapped);
                                      RefPair(ref swapped);
                                      TakePair(swapped);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(Enumerable.Repeat("QNT003 swapped", 6)));
    }

    [Test]
    public async Task ParamsValuesBelowTheRootAreChecked()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  private static void Pairs(params (Metre, Second)[] pairs) { }
                                  private static void PairSpan(params ReadOnlySpan<(Metre, Second)> pairs) { }
                                  private static void Rows(params Metre[][] rows) { }

                                  internal static void Invalid(Metre length, Second time, Second[] times)
                                  {
                                      Pairs((time, time));
                                      PairSpan((length, length));
                                      Pairs((length, time), (time, length));
                                      Rows(times);
                                  }

                                  internal static void Valid(Metre length, Second time, Metre[] lengths)
                                  {
                                      Pairs((length, time));
                                      Pairs((length, time), (length, time));
                                      PairSpan((length, time));
                                      Pairs();
                                      Rows(lengths);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT003 time", "QNT003 length", "QNT003 time", "QNT003 length", "QNT003 times" }));
    }

    [Test]
    public async Task ExtensionBlockReceiversAreCheckedAgainstTheBlockParameter()
    {
        const string source = """
                              using System.Collections.Generic;
                              using System.Linq;

                              internal static class Extensions
                              {
                                  extension(Metre x)
                                  {
                                      public Metre Plus(Metre y) => x + y;
                                      public Metre Doubled => x * 2f;
                                      public static Metre Zero => 0f;
                                  }

                                  extension(List<Metre> list)
                                  {
                                      public Metre Head => list[0];
                                  }

                                  extension<T>(IEnumerable<T> xs)
                                  {
                                      public T First2 => xs.First();
                                  }
                              }

                              internal static class Physics
                              {
                                  internal static void Invalid(Metre length, Second time, List<Second> times)
                                  {
                                      var a = time.Plus(length);
                                      var b = time.Doubled;
                                      var c = times.Head;
                                  }

                                  internal static void Valid(Metre length, List<Metre> lengths, Second[] times)
                                  {
                                      Metre a = length.Plus(length);
                                      Metre b = length.Doubled;
                                      Metre c = lengths.Head;
                                      Metre d = lengths.First2;
                                      Second e = times.First2;
                                      Metre f = 5f.Plus(length);
                                      Metre g = Metre.Zero;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT003 time", "QNT003 time", "QNT003 times" }));

        Assert.That(
            diagnostics[0].GetMessage(),
            Is.EqualTo("Argument has quantity 'time' (Second), but parameter 'x' requires 'length' (Metre)"));
    }

    [Test]
    public async Task CollectionExpressionTakesItsElementFromTheAddMethodAndTheBuilder()
    {
        const string source = """
                              using System;
                              using System.Collections;
                              using System.Collections.Generic;
                              using System.Runtime.CompilerServices;

                              internal class Bag : IEnumerable
                              {
                                  public void Add(Metre item) { }
                                  IEnumerator IEnumerable.GetEnumerator() => null!;
                              }

                              [CollectionBuilder(typeof(Builders), nameof(Builders.Create))]
                              internal class Built : IEnumerable<float>
                              {
                                  public IEnumerator<float> GetEnumerator() => null!;
                                  IEnumerator IEnumerable.GetEnumerator() => null!;
                              }

                              internal static class Builders
                              {
                                  public static Built Create(ReadOnlySpan<Metre> items) => null!;
                              }

                              internal static class Physics
                              {
                                  private static void TakeBuilt(Built built) { }

                                  internal static void Invalid(Second time)
                                  {
                                      Bag a = [time];
                                      Built b = [time];
                                      TakeBuilt([time]);
                                  }

                                  internal static void Valid(Metre length)
                                  {
                                      Bag a = [length];
                                      Built b = [length];
                                      TakeBuilt([length]);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 time", "QNT002 time", "QNT003 time" }));
    }

    [Test]
    public async Task CollectionExpressionForAGenericBuilderKeepsThePlainElementRule()
    {
        const string source = """
                              using System.Collections.Immutable;

                              internal static class Physics
                              {
                                  internal static void Invalid(Metre length)
                                  {
                                      ImmutableArray<float> values = [length];
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(item => $"{item.Id} {SpanText(item)}"), Is.EqualTo(new[] { "QNT002 length" }));
    }

    [Test]
    public async Task ForEachOverAPatternEnumeratorTakesTheCurrentQuantity()
    {
        const string source = """
                              using System.Collections.Generic;

                              internal class Strip { public IEnumerator<Metre> GetEnumerator() => null!; }
                              internal struct Cursor { public Metre Current => default; public bool MoveNext() => false; }
                              internal class Reel { public Cursor GetEnumerator() => default; }
                              internal class Tape<T> { public Walker<T> GetEnumerator() => default!; }
                              internal class Walker<T> { public T Current => default!; public bool MoveNext() => false; }
                              internal class Plain { }
                              internal static class PlainExtensions
                              {
                                  public static IEnumerator<Metre> GetEnumerator(this Plain plain) => null!;
                              }

                              internal static class Physics
                              {
                                  private static void TakeLength(Metre length) { }

                                  internal static void Invalid(Strip strip, Reel reel, Tape<Metre> tape, Plain plain)
                                  {
                                      foreach (var a in strip) { Second z = a; }
                                      foreach (var b in reel) { Second z = b; }
                                      foreach (var c in tape) { Second z = c; }
                                      foreach (var d in plain) { Second z = d; }
                                      foreach (Second e in strip) { }
                                  }

                                  internal static void Valid(Strip strip, Reel reel, Tape<Metre> tape, Plain plain)
                                  {
                                      foreach (var a in strip) { TakeLength(a); }
                                      foreach (var b in reel) { TakeLength(b); }
                                      foreach (var c in tape) { TakeLength(c); }
                                      foreach (var d in plain) { TakeLength(d); }
                                      foreach (Metre e in strip) { TakeLength(e); }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 a", "QNT002 b", "QNT002 c", "QNT002 d", "QNT002 Second" }));
    }

    [Test]
    public async Task MixedElementsOfAnImplicitArrayAreReported()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void TakeRaw(float[] values) { }

                                  internal static void Invalid(Metre length, Second time)
                                  {
                                      var a = new[] { length, time };
                                      var b = new[] { (length, time), (time, time) };
                                      var c = new[] { length, time, length };
                                      TakeRaw(new[] { length, time });
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT001 new[] { length, time }", "QNT001 new[] { (length, time), (time, time) }",
                    "QNT001 new[] { length, time, length }", "QNT001 new[] { length, time }"
                }));

        Assert.That(
            diagnostics[0].GetMessage(),
            Is.EqualTo("Operator 'new[]' cannot combine 'length' (Metre) and 'time' (Second)"));
    }

    [Test]
    public async Task ImplicitArrayOfAgreeingElementsTakesTheirQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Valid(Metre length, Second time, float raw)
                                  {
                                      var a = new[] { length, length };
                                      var b = new[] { length, 5f };
                                      var c = new[] { 5f, length };
                                      var d = new[] { length, raw };
                                      Metre x = a[0];
                                      Metre y = b[0];
                                      Metre z = c[0];
                                      Metre[] e = new[] { length, 5f };
                                  }

                                  internal static void Invalid(Metre length, Second time)
                                  {
                                      var a = new[] { length, length };
                                      Second t = a[0];
                                      Metre[] e = new[] { length, time };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 a[0]", "QNT002 time" }));
    }

    [Test]
    public async Task PointerAccessTakesTheQuantityOfThePointedAtType()
    {
        const string source = """
                              internal static unsafe class Physics
                              {
                                  internal static void Invalid(Metre length, Second time, Metre* lengths, float* raw)
                                  {
                                      Second a = lengths[0];
                                      Second b = *lengths;
                                      *lengths = time;
                                      lengths[0] = time;
                                      *(lengths + 1) = time;
                                      *raw = length;
                                      raw[0] = length;
                                  }

                                  internal static void Valid(Metre length, Metre* lengths, float* raw, Metre** table)
                                  {
                                      *lengths = length;
                                      lengths[1] = length;
                                      *(lengths + 1) = length;
                                      *lengths++ = length;
                                      Metre a = *lengths;
                                      Metre b = lengths[0];
                                      Metre c = *table[0];
                                      float d = *raw;
                                      *raw = 5f;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT002 lengths[0]", "QNT002 *lengths", "QNT002 *lengths = time", "QNT002 lengths[0] = time",
                    "QNT002 *(lengths + 1) = time", "QNT002 *raw = length", "QNT002 raw[0] = length"
                }));
    }

    [Test]
    public async Task PointerReadsPassToAParameterOfTheSameQuantity()
    {
        const string source = """
                              internal static unsafe class Physics
                              {
                                  private static void TakeMetre(Metre value) { }

                                  internal static void Valid(Metre* lengths)
                                  {
                                      TakeMetre(*lengths);
                                      TakeMetre(lengths[2]);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task LinqAggregatesTakeTheElementQuantity()
    {
        const string source = """
                              using System.Collections.Generic;
                              using System.Linq;

                              internal static class Physics
                              {
                                  internal static void Invalid(Metre[] lengths, List<Metre> list)
                                  {
                                      Second a = lengths.Sum();
                                      Second b = lengths.Max();
                                      Second c = list.Min();
                                      Second d = lengths.Average();
                                      Second e = lengths.Sum(x => x);
                                      Second f = lengths.Max(x => x * 1f);
                                      Second g = new[] { 1f, 2f }.Select(x => x * 2f).Sum(x => lengths[0]);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT002 lengths.Sum()", "QNT002 lengths.Max()", "QNT002 list.Min()", "QNT002 lengths.Average()",
                    "QNT002 lengths.Sum(x => x)", "QNT002 lengths.Max(x => x * 1f)",
                    "QNT002 new[] { 1f, 2f }.Select(x => x * 2f).Sum(x => lengths[0])"
                }));
    }

    [Test]
    public async Task LinqAggregatesOfTheMatchingQuantityHaveNoDiagnostics()
    {
        const string source = """
                              using System.Collections.Generic;
                              using System.Linq;

                              internal static class Physics
                              {
                                  private static void TakeMetre(Metre value) { }

                                  internal static void Valid(Metre[] lengths, List<Metre> list, Second[] times)
                                  {
                                      TakeMetre(lengths.Sum());
                                      TakeMetre(list.Max(x => x));
                                      TakeMetre(lengths.Average());
                                      Metre a = list.Min();
                                      Second b = lengths.Count();
                                      long c = lengths.LongCount();
                                      Second d = times.Sum();
                                      Ratio e = lengths.Sum() / lengths.Max();
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task LinqSumDropsTheAffineFlagAndMaxKeepsIt()
    {
        const string source = """
                              using System.Linq;

                              internal static class Physics
                              {
                                  internal static void Run(Kelvin[] readings)
                                  {
                                      KelvinDelta span = readings.Max() - readings.Min();
                                      Kelvin shifted = readings.Sum() + readings.Max();
                                      Kelvin bad = readings.Max() + readings.Average();
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, TemperatureCatalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT001 readings.Max() + readings.Average()" }));
    }

    [Test]
    public async Task InterlockedAndVolatileCheckTheValueAgainstTheLocation()
    {
        const string source = """
                              using System.Threading;

                              internal static class Physics
                              {
                                  private static Metre s_length;

                                  internal static void Invalid(ref Metre length, Metre[] lengths, Second time)
                                  {
                                      Interlocked.Exchange(ref length, time);
                                      Interlocked.CompareExchange(ref length, time, 0f);
                                      Interlocked.CompareExchange(ref length, 1f, time);
                                      Volatile.Write(ref s_length, time);
                                      Interlocked.Exchange(ref lengths[0], time);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT003 time", "QNT003 time", "QNT001 time", "QNT003 time", "QNT003 time" }));
    }

    [Test]
    public async Task InterlockedAndVolatileResultsHaveTheQuantityOfTheLocation()
    {
        const string source = """
                              using System.Threading;

                              internal static class Physics
                              {
                                  private static Metre s_length;

                                  internal static void Invalid(Metre[] lengths)
                                  {
                                      Second a = Volatile.Read(ref s_length);
                                      Second b = Interlocked.Exchange(ref s_length, 1f);
                                      Second c = Interlocked.CompareExchange(ref lengths[0], 1f, 0f);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT002 Volatile.Read(ref s_length)", "QNT002 Interlocked.Exchange(ref s_length, 1f)",
                    "QNT002 Interlocked.CompareExchange(ref lengths[0], 1f, 0f)"
                }));
    }

    [Test]
    public async Task InterlockedAndVolatileOfTheMatchingQuantityHaveNoDiagnostics()
    {
        const string source = """
                              using System.Threading;

                              internal static class Physics
                              {
                                  private static Metre s_length;
                                  private static float s_raw;

                                  private static void TakeMetre(Metre value) { }

                                  internal static void Valid(Metre length, Metre[] lengths)
                                  {
                                      TakeMetre(Volatile.Read(ref s_length));
                                      TakeMetre(Interlocked.Exchange(ref s_length, length));
                                      Interlocked.CompareExchange(ref lengths[0], length, 0f);
                                      Volatile.Write(ref s_length, 5f);
                                      Interlocked.Exchange(ref s_raw, 3f);
                                      Metre old = Volatile.Read(ref s_length);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task InterlockedAddChecksTheValueLikeCompoundAssignment()
    {
        const string source = """
                              using System.Threading;

                              internal static class Physics
                              {
                                  internal static void Run(ref Count count, Count more, Bytes bytes, int raw, int[] buffer)
                                  {
                                      Interlocked.Add(ref count, bytes);
                                      Interlocked.Add(ref count, raw);
                                      Interlocked.Add(ref count, buffer.Length);
                                      Interlocked.Add(ref count, 1);
                                      Interlocked.Add(ref count, more);
                                      Bytes total = Interlocked.Add(ref count, more);
                                      Count ok = Interlocked.Add(ref count, 2);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, IntegerCatalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 Interlocked.Add(ref count, bytes)", "QNT002 Interlocked.Add(ref count, more)" }));

        Assert.That(
            diagnostics[0].GetMessage(),
            Is.EqualTo("Cannot assign 'bytes' (Bytes) to 'count' (Count)"));
    }

    [Test]
    public async Task InterlockedAddOfTwoAbsoluteQuantitiesIsReported()
    {
        const string catalog = """
                               time | Duration | global::System.Int64 | time=1
                               timePoint | Stamp | global::System.Int64 | time=1 | affine
                               """;

        const string source = """
                              using System.Threading;

                              internal static class Physics
                              {
                                  internal static void Run(ref Stamp stamp, Stamp other, Duration step)
                                  {
                                      Interlocked.Add(ref stamp, other);
                                      Interlocked.Add(ref stamp, step);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT001 Interlocked.Add(ref stamp, other)" }));
    }

    [Test]
    public async Task InterlockedStoresFollowTheAssignmentRule()
    {
        const string source = """
                              using System.Threading;

                              internal static class Physics
                              {
                                  internal static void Run(ref Metre length, ref float raw, float plain, Second time)
                                  {
                                      Interlocked.Exchange(ref length, plain);
                                      Interlocked.CompareExchange(ref length, plain, plain);
                                      Volatile.Write(ref length, plain);
                                      Interlocked.Exchange(ref length, time);
                                      Interlocked.Exchange(ref raw, length);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT003 time", "QNT003 length" }));
    }

    [Test]
    public async Task InterlockedComparandFollowsTheRuleOfEquality()
    {
        const string source = """
                              using System.Threading;

                              internal static class Physics
                              {
                                  internal static void Run(ref Metre length, Metre other, Second time, float plain)
                                  {
                                      Interlocked.CompareExchange(ref length, other, time);
                                      Interlocked.CompareExchange(ref length, other, other);
                                      Interlocked.CompareExchange(ref length, other, plain);
                                      Interlocked.CompareExchange(ref length, other, 0f);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT001 time" }));

        Assert.That(
            diagnostics[0].GetMessage(),
            Is.EqualTo("Operator 'CompareExchange' cannot combine 'length' (Metre) and 'time' (Second)"));
    }

    [Test]
    public async Task JoinKeysOfDifferentQuantitiesAreReported()
    {
        const string source = """
                              using System.Linq;

                              internal sealed class Row
                              {
                                  internal Metre X;
                                  internal Second Y;
                                  internal int Id;
                              }

                              internal static class Physics
                              {
                                  internal static void Invalid(Metre[] lengths, Second[] times, Row[] rows)
                                  {
                                      var a = from x in lengths join y in times on x equals y select x;
                                      var b = lengths.Join(times, x => x, y => y, (x, y) => x);
                                      var c = lengths.GroupJoin(times, x => x, y => y, (x, g) => x);
                                      var d = from r in rows join q in rows on r.X equals q.Y into g select r;
                                      var e = from r in rows join q in rows
                                          on new { r.X, r.Id } equals new { X = q.Y, q.Id } select r;
                                      var f = Enumerable.Join(lengths, times, x => x, y => y, (x, y) => x);
                                      var left = lengths.LeftJoin(times, x => x, y => y, (x, y) => x);
                                      var right = lengths.RightJoin(times, x => x, y => y, (x, y) => x);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT001 x equals y",
                    "QNT001 lengths.Join(times, x => x, y => y, (x, y) => x)",
                    "QNT001 lengths.GroupJoin(times, x => x, y => y, (x, g) => x)",
                    "QNT001 r.X equals q.Y",
                    "QNT001 new { r.X, r.Id } equals new { X = q.Y, q.Id }",
                    "QNT001 Enumerable.Join(lengths, times, x => x, y => y, (x, y) => x)",
                    "QNT001 lengths.LeftJoin(times, x => x, y => y, (x, y) => x)",
                    "QNT001 lengths.RightJoin(times, x => x, y => y, (x, y) => x)"
                }));

        Assert.That(
            diagnostics[0].GetMessage(),
            Is.EqualTo("Operator 'equals' cannot combine 'length' (Metre) and 'time' (Second)"));

        Assert.That(
            diagnostics[1].GetMessage(),
            Is.EqualTo("Operator 'Join' cannot combine 'length' (Metre) and 'time' (Second)"));
    }

    [Test]
    public async Task QueryableSelectorsTakeTheQuantityOfTheirReturn()
    {
        const string source = """
                              using System.Linq;

                              internal sealed class Row
                              {
                                  internal Metre X;
                              }

                              internal static class Physics
                              {
                                  internal static void Run(Row[] rows)
                                  {
                                      Second a = rows.AsQueryable().Sum(r => r.X);
                                      Metre b = rows.AsQueryable().Sum(r => r.X);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 rows.AsQueryable().Sum(r => r.X)" }));
    }

    [Test]
    public async Task JoinKeysOfMatchingOrUnknownQuantitiesHaveNoDiagnostics()
    {
        const string source = """
                              using System.Linq;

                              internal sealed class Row
                              {
                                  internal Metre X;
                                  internal Second Y;
                                  internal float Raw;
                                  internal int Id;
                              }

                              internal static class Physics
                              {
                                  internal static void Valid(Metre[] lengths, Second[] times, float[] raws, Row[] rows)
                                  {
                                      var a = from x in lengths join y in lengths on x equals y select x;
                                      var b = lengths.Join(times, x => x, y => 1f, (x, y) => x);
                                      var c = from x in raws join y in times on x equals y select x;
                                      var d = from r in rows join q in rows on r.Id equals q.Id select r;
                                      var e = from r in rows join q in rows
                                          on new { r.X, r.Id } equals new { X = q.X, q.Id } select r;
                                      var f = from r in rows join q in rows on r.Raw equals q.Y select r;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task EqualsAndCompareToBetweenQuantitiesAreReported()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Invalid(Metre length, Second time, Metre[] lengths, Second[] times)
                                  {
                                      bool a = length.Equals(time);
                                      int b = length.CompareTo(time);
                                      bool c = object.Equals(length, time);
                                      bool d = lengths[0].Equals(times[0]);
                                      bool e = float.Equals(length, time);
                                      bool f = length.Equals((object)time);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.Multiple(() =>
        {
            Assert.That(
                diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
                Is.EqualTo(
                    new[]
                    {
                        "QNT001 length.Equals(time)", "QNT001 length.CompareTo(time)",
                        "QNT001 object.Equals(length, time)", "QNT001 lengths[0].Equals(times[0])",
                        "QNT001 float.Equals(length, time)", "QNT001 length.Equals((object)time)"
                    }));

            Assert.That(
                diagnostics[0].GetMessage(),
                Is.EqualTo("Operator 'Equals' cannot combine 'length' (Metre) and 'time' (Second)"));
        });
    }

    [Test]
    public async Task EqualsAndCompareToWithAMatchingLiteralOrUnknownSideHaveNoDiagnostics()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Valid(Metre length, Metre other, float raw, string text, object box)
                                  {
                                      bool a = length.Equals(other);
                                      int b = length.CompareTo(other);
                                      bool c = length.Equals(0f);
                                      bool d = length.Equals(raw);
                                      bool e = raw.Equals(length);
                                      bool f = object.Equals(length, box);
                                      bool g = text.Equals("x");
                                      bool h = object.Equals(length, other);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task WhenAllOfTasksHasTheElementQuantityOfItsTasks()
    {
        const string source = """
                              using System.Collections.Generic;
                              using System.Threading.Tasks;

                              internal static class Physics
                              {
                                  internal static async Task Invalid(Task<Metre> one, Task<Metre> two, List<Task<Metre>> many)
                                  {
                                      Second[] a = await Task.WhenAll(one, two);
                                      Second[] b = await Task.WhenAll(many);
                                      Second[] c = await Task.WhenAll(new[] { one, two });
                                      Second d = (await Task.WhenAll(one, two))[0];
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT002 await Task.WhenAll(one, two)", "QNT002 await Task.WhenAll(many)",
                    "QNT002 await Task.WhenAll(new[] { one, two })", "QNT002 (await Task.WhenAll(one, two))[0]"
                }));
    }

    [Test]
    public async Task WhenAllOfTasksWithDifferentQuantitiesIsReported()
    {
        const string source = """
                              using System.Threading.Tasks;

                              internal static class Physics
                              {
                                  internal static async Task Invalid(Task<Metre> length, Task<Second> time)
                                  {
                                      var mixed = await Task.WhenAll(length, time);
                                      Metre ok = mixed[0];
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Id, Is.EqualTo("QNT001"));
            Assert.That(SpanText(diagnostic), Is.EqualTo("Task.WhenAll(length, time)"));
            Assert.That(
                diagnostic.GetMessage(),
                Is.EqualTo("Operator 'Task.WhenAll' cannot combine 'length' (Metre) and 'time' (Second)"));
        });
    }

    [Test]
    public async Task WhenAllOfTasksWithTheSameQuantityHasNoDiagnostics()
    {
        const string source = """
                              using System.Collections.Generic;
                              using System.Threading.Tasks;

                              internal static class Physics
                              {
                                  private static void TakeMetre(Metre value) { }

                                  internal static async Task Valid(Task<Metre> one, Task<Metre> two, Task<float> raw, List<Task<Metre>> many)
                                  {
                                      TakeMetre((await Task.WhenAll(one, two))[0]);
                                      TakeMetre((await Task.WhenAll(many))[1]);
                                      Metre[] a = await Task.WhenAll(one, two);
                                      var b = await Task.WhenAll(one, raw);
                                      foreach (var item in await Task.WhenAll(one, two))
                                          TakeMetre(item);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task AnonymousTypesKeepTheirMembersThroughLinq()
    {
        const string source = """
                              using System.Linq;

                              internal static class Physics
                              {
                                  internal static void Invalid(Metre[] lengths, Second[] times)
                                  {
                                      Second a = lengths.Select(x => new { V = x }).First().V;
                                      Second b = (from x in lengths select new { V = x }).First().V;
                                      Second c = new[] { lengths }.SelectMany(row => row).First();
                                      Second d = (from x in lengths join y in times on x equals y select x).First();
                                      Second e = lengths.SelectMany(x => new[] { new { V = x } }).First().V;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT002 lengths.Select(x => new { V = x }).First().V",
                    "QNT002 (from x in lengths select new { V = x }).First().V",
                    "QNT002 new[] { lengths }.SelectMany(row => row).First()",
                    "QNT002 (from x in lengths join y in times on x equals y select x).First()",
                    "QNT001 x equals y",
                    "QNT002 lengths.SelectMany(x => new[] { new { V = x } }).First().V"
                }));
    }

    [Test]
    public async Task AnonymousTypesThroughLinqOfTheMatchingQuantityHaveNoDiagnostics()
    {
        const string source = """
                              using System.Linq;

                              internal static class Physics
                              {
                                  private static void TakeMetre(Metre value) { }

                                  internal static void Valid(Metre[] lengths, Second[] times)
                                  {
                                      TakeMetre(lengths.Select(x => new { V = x }).First().V);
                                      TakeMetre((from x in lengths select new { V = x }).First().V);
                                      TakeMetre(new[] { lengths }.SelectMany(row => row).First());
                                      TakeMetre(lengths.SelectMany(x => new[] { new { V = x } }).First().V);
                                      var pairs = lengths.Zip(times, (l, t) => new { L = l, T = t }).First();
                                      TakeMetre(pairs.L);
                                      Second t2 = pairs.T;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task BranchesOfAnonymousObjectsCompareMembersByName()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Invalid(Metre length, Second time, bool flag)
                                  {
                                      var a = flag ? new { V = length } : new { V = time };
                                      var b = new { V = length } ?? new { V = time };
                                      var c = flag ? new { V = length, W = time } : new { V = time, W = length };
                                      var d = flag ? new { P = new { V = length } } : new { P = new { V = time } };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT001 flag ? new { V = length } : new { V = time }",
                    "QNT001 new { V = length } ?? new { V = time }",
                    "QNT001 flag ? new { V = length, W = time } : new { V = time, W = length }",
                    "QNT001 flag ? new { V = length, W = time } : new { V = time, W = length }",
                    "QNT001 flag ? new { P = new { V = length } } : new { P = new { V = time } }"
                }));

        Assert.That(
            diagnostics[0].GetMessage(),
            Is.EqualTo("Operator '?:' cannot combine 'length' (Metre) and 'time' (Second)"));
    }

    [Test]
    public async Task ImplicitArrayOfAnonymousObjectsComparesMembersByName()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Invalid(Metre length, Second time)
                                  {
                                      var a = new[] { new { V = length }, new { V = time } };
                                      var b = new[] { new { V = length, W = time }, new { V = time, W = length } };
                                      var c = new[] { new { V = length }, new { V = time }, new { V = time } };
                                      var d = new[] { new { P = new { V = length } }, new { P = new { V = time } } };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT001 new[] { new { V = length }, new { V = time } }",
                    "QNT001 new[] { new { V = length, W = time }, new { V = time, W = length } }",
                    "QNT001 new[] { new { V = length, W = time }, new { V = time, W = length } }",
                    "QNT001 new[] { new { V = length }, new { V = time }, new { V = time } }",
                    "QNT001 new[] { new { P = new { V = length } }, new { P = new { V = time } } }"
                }));
    }

    [Test]
    public async Task NestedImplicitArraysOfMixedQuantitiesAreReportedOnce()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre length, Second time)
                                  {
                                      var a = new[] { new[] { length }, new[] { time } };
                                      var b = new[] { new[] { new { V = length } }, new[] { new { V = time } } };
                                      var c = new[] { new[] { length, time }, new[] { length } };
                                      var d = new[] { new[] { length }, new[] { length, 1f } };
                                      var e = new[] { new[] { length }, new[] { length } };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT001 new[] { new[] { length }, new[] { time } }",
                    "QNT001 new[] { new[] { new { V = length } }, new[] { new { V = time } } }",
                    "QNT001 new[] { length, time }"
                }));

        Assert.That(
            diagnostics[0].GetMessage(),
            Is.EqualTo("Operator 'new[]' cannot combine 'elements of length' (Metre) and 'elements of time' (Second)"));
    }

    [Test]
    public async Task CollectionExpressionSiblingsOfAnImplicitArrayMeetTheMergedElement()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre length, Second time, Second[] times)
                                  {
                                      var a = new[] { new[] { length }, [time] };
                                      var b = new[] { new[] { length }, [length], [time] };
                                      var c = new[] { new[] { length }, [..times] };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT001 new[] { new[] { length }, [time] }",
                    "QNT001 new[] { new[] { length }, [length], [time] }",
                    "QNT001 new[] { new[] { length }, [..times] }"
                }));

        Assert.That(
            diagnostics[0].GetMessage(),
            Is.EqualTo("Operator 'new[]' cannot combine 'elements of length' (Metre) and 'elements of time' (Second)"));
    }

    [Test]
    public async Task CollectionExpressionSiblingsOfAKnownImplicitArrayReportAtTheElement()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void UseLengths(Metre[][] rows) { }

                                  internal static void Run(Metre length, Second time)
                                  {
                                      Metre[][] known = new[] { new[] { length }, [time] };
                                      UseLengths(new[] { new[] { length }, [time] });
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 time", "QNT003 time" }));
    }

    [Test]
    public async Task ConsistentCollectionExpressionSiblingsOfAnImplicitArrayHaveNoDiagnostics()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre length, Second[] times)
                                  {
                                      var a = new[] { new[] { length }, [length] };
                                      var b = new[] { new[] { length }, [1f] };
                                      var c = new[] { new[] { length }, [] };
                                      var d = new[] { new[] { length }, [..new Metre[0]] };
                                      var e = new[] { new[] { 1f }, [length] };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task DoublyNestedCollectionExpressionSiblingMeetsTheMergedElement()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre length, Second time, Second[] times)
                                  {
                                      var a = new[] { new[] { new[] { length } }, [[time]] };
                                      var b = new[] { new[] { new[] { length } }, [[length]] };
                                      var c = new[] { new[] { new[] { length } }, [[1f]] };
                                      var d = new[] { new[] { new[] { length } }, [[..times]] };
                                      var e = new[] { new[] { new[] { length } }, [[length, time]] };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT001 new[] { new[] { new[] { length } }, [[time]] }",
                    "QNT001 new[] { new[] { new[] { length } }, [[..times]] }",
                    "QNT001 new[] { new[] { new[] { length } }, [[length, time]] }"
                }));

        Assert.That(
            diagnostics[0].GetMessage(),
            Is.EqualTo("Operator 'new[]' cannot combine 'elements of length' (Metre) and 'elements of time' (Second)"));
    }

    [Test]
    public async Task DoublyNestedCollectionExpressionSiblingOfAKnownImplicitArrayReportsAtTheElement()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre length, Second time)
                                  {
                                      Metre[][][] known = new[] { new[] { new[] { length } }, [[time]] };
                                      Metre[][][] same = new[] { new[] { new[] { length } }, [[length]] };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 time" }));
    }

    [Test]
    public async Task MixedLiteralInsideANestedCollectionExpressionReportsOnceUnderAKnownTarget()
    {
        const string source = """
                              using System.Collections.Generic;

                              internal static class Physics
                              {
                                  internal static void Run(Metre length, Second time)
                                  {
                                      Metre[][][] a = new[] { new[] { new[] { length } }, [[length, time]] };
                                      Metre[][][] b = new[] { new[] { new[] { length } }, [[length], [time]] };
                                      Metre[][] c = new[] { new[] { length }, [length, time] };
                                      List<Metre>[] d = new[] { new List<Metre> { length }, [length, time] };
                                      var e = new[] { new[] { new[] { length } }, [[length, time]] };
                                      var f = new[] { new[] { new[] { length } }, [[length], [time]] };
                                      var g = new[] { new[] { length }, [length, time] };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT002 time",
                    "QNT002 time",
                    "QNT002 time",
                    "QNT002 time",
                    "QNT001 new[] { new[] { new[] { length } }, [[length, time]] }",
                    "QNT001 new[] { new[] { new[] { length } }, [[length], [time]] }",
                    "QNT001 new[] { new[] { length }, [length, time] }"
                }));
    }

    [Test]
    public async Task TypedRangeVariablesTakeTheQuantityOfTheirWrittenType()
    {
        const string source = """
                              using System.Linq;

                              internal static class Physics
                              {
                                  internal static void Invalid(Metre[] lengths, float[] raws)
                                  {
                                      var a = from x in lengths join Second y in raws on x equals y select x;
                                      Metre b = (from Second s in raws select s).First();
                                      Metre c = (from Second s in lengths select s).First();
                                      Metre d = lengths.Cast<Second>().First();
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT001 x equals y",
                    "QNT002 (from Second s in raws select s).First()",
                    "QNT002 (from Second s in lengths select s).First()",
                    "QNT002 lengths.Cast<Second>().First()"
                }));

        Assert.That(
            diagnostics[0].GetMessage(),
            Is.EqualTo("Operator 'equals' cannot combine 'length' (Metre) and 'time' (Second)"));
    }

    [Test]
    public async Task TypedRangeVariablesOfMatchingQuantitiesHaveNoDiagnostics()
    {
        const string source = """
                              using System.Linq;

                              internal static class Physics
                              {
                                  internal static void Valid(Metre[] lengths, Second[] times, float[] raws)
                                  {
                                      var a = from x in lengths join Metre y in raws on x equals y select x;
                                      var b = from Metre s in raws select s;
                                      Metre c = (from Metre s in raws select s).First();
                                      Second d = (from Second s in lengths select s).First();
                                      var e = from Second s in times join y in times on s equals y select s;
                                      var f = lengths.Cast<Second>();
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task AssigningAnImplicitArrayOfAnonymousObjectsComparesMembersWithTheTarget()
    {
        const string source = """
                              using System.Linq;

                              internal static class Physics
                              {
                                  internal static void Run(Metre length, Second time)
                                  {
                                      var arr = new[] { new { V = length } };
                                      arr = new[] { new { V = time } };
                                      arr = new[] { new { V = length } };
                                      var list = new[] { new { V = length } }.ToList();
                                      list = new[] { new { V = time } }.ToList();
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 time", "QNT002 list = new[] { new { V = time } }.ToList()" }));

        Assert.That(
            diagnostics[0].GetMessage(),
            Is.EqualTo("Cannot assign 'time' (Second) to 'length' (Metre)"));
    }

    [Test]
    public async Task ImplicitArrayMismatchIsReportedWhenTheSlotCannotReportIt()
    {
        const string source = """
                              using System.Linq;

                              internal static class Physics
                              {
                                  private static void UseRows(float[][] rows) { }

                                  private static void UseRaw(float[] values) { }

                                  private static void UseLengths(Metre[][] rows) { }

                                  internal static void Run(float[] raws, Metre length, Second time)
                                  {
                                      var list = raws.Select(x => new { V = x }).ToList();
                                      list.AddRange(new[] { new { V = length }, new { V = time } });
                                      UseRows(new[] { new[] { length }, new[] { time } });
                                      UseRaw(new[] { length, time });
                                      Metre[][] known = new[] { new[] { length }, new[] { time } };
                                      UseLengths(new[] { new[] { length }, new[] { time } });
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT001 new[] { new { V = length }, new { V = time } }",
                    "QNT001 new[] { new[] { length }, new[] { time } }",
                    "QNT001 new[] { length, time }",
                    "QNT002 time",
                    "QNT003 time"
                }));
    }

    [Test]
    public async Task WhenAllOfAnonymousObjectsComparesMembersByName()
    {
        const string source = """
                              using System.Threading.Tasks;

                              internal static class Physics
                              {
                                  private static Task<T> Wrap<T>(T value) => Task.FromResult(value);

                                  internal static async Task Invalid(Metre length, Second time)
                                  {
                                      var mixed = await Task.WhenAll(Wrap(new { V = length }), Wrap(new { V = time }));
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT001 Task.WhenAll(Wrap(new { V = length }), Wrap(new { V = time }))" }));
    }

    [Test]
    public async Task MatchingAnonymousObjectBranchesKeepTheirMemberQuantity()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre length, Second time, float raw, bool flag)
                                  {
                                      var a = flag ? new { V = length } : new { V = length };
                                      var b = new[] { new { V = length }, new { V = length } };
                                      var c = flag ? new { V = length } : new { V = raw };
                                      var d = flag ? new { V = length } : null;
                                      var e = flag ? new { P = new { V = length } } : new { P = new { V = length } };
                                      Metre ok1 = a.V;
                                      Metre ok2 = b[0].V;
                                      Metre ok3 = c.V;
                                      Metre ok4 = d.V;
                                      Metre ok5 = e.P.V;
                                      Second bad1 = a.V;
                                      Second bad2 = b[0].V;
                                      Second bad3 = e.P.V;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 a.V", "QNT002 b[0].V", "QNT002 e.P.V" }));
    }

    [Test]
    public async Task AssigningAnAnonymousObjectToAVarLocalComparesMembersByName()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Invalid(Metre length, Second time)
                                  {
                                      var a = new { V = length, W = time };
                                      a = new { V = time, W = time };
                                      var b = new { V = time, W = time };
                                      a = b;
                                      var c = new { P = new { V = length } };
                                      c = new { P = new { V = time } };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 time", "QNT002 b", "QNT002 time" }));

        Assert.That(
            diagnostics[0].GetMessage(),
            Is.EqualTo("Cannot assign 'time' (Second) to 'length' (Metre)"));
    }

    [Test]
    public async Task ReadingAnAnonymousMemberReportsOnTheWholeRead()
    {
        const string source = """
                              internal static class Physics
                              {
                                  private static void TakeK(Kelvin value) { }

                                  internal static void Invalid(Metre length, float raw, bool flag)
                                  {
                                      Second a = new { V = length }.V;
                                      TakeK(new { V = raw }.V);
                                      Second b = new { P = new { V = length } }.P.V;
                                      Second c = (flag ? new { V = length } : null).V;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT002 new { V = length }.V", "QNT003 new { V = raw }.V",
                    "QNT002 new { P = new { V = length } }.P.V", "QNT002 (flag ? new { V = length } : null).V"
                }));
    }

    [Test]
    public async Task SynthesizedDelegatesAreNotComparedMemberByMember()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Valid(bool flag)
                                  {
                                      var f = (Metre x, int k = 1) => x;
                                      var g = (Second y, int k = 1) => y;
                                      f = g;
                                      var h = flag ? f : g;
                                      var xs = new[] { f, g };
                                      var p = (float x, int k = 1) => x;
                                      var q = (Metre y, int k = 1) => y;
                                      p = q;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task AnonymousObjectsInSlotsWithoutShadowHaveNoDiagnostics()
    {
        const string source = """
                              using System;
                              using System.Collections.Generic;
                              using System.Linq;

                              internal static class Physics
                              {
                                  private static T Id<T>(T value) => value;
                                  private static T Pick<T>(T first, T second) => first;
                                  private static T Make<T>(Func<T> make) => make();

                                  internal static void Valid(Metre length, Second time, Metre[] lengths, bool flag)
                                  {
                                      var a = new { V = length };
                                      a = new { V = length };
                                      object o = new { V = length };
                                      o = new { V = time };
                                      var b = Id(new { V = length });
                                      var c = Pick(new { V = length }, new { V = time });
                                      var d = Make(() => new { V = length });
                                      var e = lengths.Select(x => new { V = x }).ToList();
                                      e.Add(new { V = time });
                                      var f = new List<object> { new { V = length }, new { V = time } };
                                      Func<object> g = () => flag ? new { V = length } : new { V = length };
                                      var h = lengths.Select(x => flag ? new { V = x } : new { V = x }).First();
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(item => $"{item.Id} {SpanText(item)}"), Is.Empty);
    }

    [Test]
    public async Task CollectionExpressionChecksTheElementAgainstTheBoundAddOverload()
    {
        const string catalog = """
                               count | Count | global::System.Int32 | count=1
                               mass | Kilogram | global::System.Single | mass=1
                               length | Metre | global::System.Single | length=1
                               time | Second | global::System.Single | time=1
                               """;

        const string source = """
                              using System.Collections;

                              internal sealed class Recipe : IEnumerable
                              {
                                  public void Add(Count eggs) { }
                                  public void Add(Kilogram flour) { }
                                  public IEnumerator GetEnumerator() { yield break; }
                              }

                              internal sealed class Labels : IEnumerable
                              {
                                  public void Add(string label) { }
                                  public void Add(Metre length) { }
                                  public IEnumerator GetEnumerator() { yield break; }
                              }

                              internal sealed class Ruler : IEnumerable
                              {
                                  public void Add(Metre length) { }
                                  public IEnumerator GetEnumerator() { yield break; }
                              }

                              internal static class Physics
                              {
                                  internal static void Valid(Count eggs, Kilogram flour, Metre length)
                                  {
                                      Recipe a = [eggs, flour];
                                      Recipe b = new Recipe { eggs, flour };
                                      Labels c = [length, "name"];
                                      Ruler d = [length];
                                  }

                                  internal static void Invalid(Kilogram flour, Second time)
                                  {
                                      Recipe a = new Recipe { flour, time };
                                      Ruler b = [time];
                                  }

                                  internal static void Refined(Count eggs, Kilogram flour, Second time)
                                  {
                                      Recipe a = [eggs, 3];
                                      Labels b = [time];
                                      Labels c = ["name", time];
                                      Labels d = [flour, "name"];
                                      Recipe e = [time];
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[] { "QNT003 time", "QNT002 time", "QNT002 time", "QNT002 time", "QNT002 flour", "QNT002 time" }));
    }

    [Test]
    public async Task SwitchExpressionReportsStructuredArmsThatDiffer()
    {
        const string source = """
                              using System.Collections.Generic;

                              internal static class Physics
                              {
                                  private static void Take(Metre[] values) { }

                                  private static Metre[] R(float raw, Metre[] ls, Second[] ts) =>
                                      raw switch { 1f => ls, _ => ts };

                                  internal static void Invalid(
                                      float raw, Metre length, Second time, Metre[] ls, Second[] ts, List<Metre> lm,
                                      List<Second> lt)
                                  {
                                      (Metre, Second) a = raw switch { 1f => (time, time), _ => (length, time) };
                                      Metre[] b = raw switch { 1f => ls, _ => ts };
                                      Take(raw switch { 1f => ls, _ => ts });
                                      var c = raw switch { 1f => lm, _ => lt };
                                      var x = raw switch { 1f => new { V = length }, _ => new { V = time } };
                                      var y = raw switch { 1f => ls, 2f => ls, _ => ts };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT001 raw switch { 1f => ls, _ => ts }",
                    "QNT001 raw switch { 1f => (time, time), _ => (length, time) }",
                    "QNT001 raw switch { 1f => ls, _ => ts }",
                    "QNT001 raw switch { 1f => ls, _ => ts }",
                    "QNT001 raw switch { 1f => lm, _ => lt }",
                    "QNT001 raw switch { 1f => new { V = length }, _ => new { V = time } }",
                    "QNT001 raw switch { 1f => ls, 2f => ls, _ => ts }"
                }));
    }

    [Test]
    public async Task SwitchExpressionAcceptsStructuredArmsThatAgree()
    {
        const string source = """
                              using System;
                              using System.Collections.Generic;

                              internal static class Physics
                              {
                                  private static void TakeM(Metre value) { }

                                  internal static void Valid(
                                      float raw, Metre length, Second time, Metre[] ls, Metre[] more, List<Metre> list)
                                  {
                                      (Metre, Second) a = raw switch { 1f => (length, time), _ => (length, time) };
                                      Metre[] b = raw switch { 1f => ls, _ => more };
                                      var c = raw switch { 1f => new { V = length }, _ => new { V = length } };
                                      var d = raw switch { 1f => ls, _ => throw new InvalidOperationException() };
                                      var e = raw switch { 1f => list, _ => new() };
                                      TakeM(e[0]);
                                      var f = raw switch { 1f => ls, 2f => [], _ => more };
                                      TakeM(f[0]);
                                      var g = raw switch { 1f => ls, _ => default };
                                      TakeM(g[0]);
                                      var h = raw switch { 1f => new(), _ => list };
                                      TakeM(h[0]);
                                      var i = raw switch { 1f => ls, _ => [] };
                                      TakeM(i[0]);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(item => $"{item.Id} {SpanText(item)}"), Is.Empty);
    }

    [Test]
    public async Task TargetTypedSwitchArmsKeepTheShapeOfTheOtherArms()
    {
        const string source = """
                              using System.Collections.Generic;

                              internal static class Physics
                              {
                                  private static void TakeS(Second value) { }

                                  internal static void Invalid(float raw, Metre[] ls, List<Metre> list)
                                  {
                                      var v = raw switch { 1f => list, _ => new() };
                                      TakeS(v[0]);
                                      var w = raw switch { 1f => ls, 2f => [] };
                                      TakeS(w[0]);
                                      var x = raw switch { 1f => new(), _ => list };
                                      TakeS(x[0]);
                                      var y = raw switch { 1f => [], _ => ls };
                                      TakeS(y[0]);
                                      var z = raw switch { 1f => ls, _ => [] };
                                      TakeS(z[0]);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT003 v[0]", "QNT003 w[0]", "QNT003 x[0]", "QNT003 y[0]", "QNT003 z[0]" }));
    }

    [Test]
    public async Task TargetTypedCollectionBranchesMeetTheElementOfTheOtherBranch()
    {
        const string source = """
                              using System.Collections.Generic;

                              internal static class Physics
                              {
                                  private static void Take(List<Metre> values) { }

                                  internal static void Invalid(
                                      float raw, bool flag, Metre length, Second time, List<Metre> lm, List<Metre>? maybe)
                                  {
                                      var a = raw switch { 1f => lm, _ => [time] };
                                      var b = flag ? lm : [time];
                                      var c = flag ? [time] : lm;
                                      var d = flag ? lm : new() { time };
                                      var e = maybe ?? [time];
                                      var f = raw switch { 1f => [time], 2f => throw new System.Exception(), _ => lm };
                                      Take(flag ? lm : [time]);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[]
            {
                "QNT002 time", "QNT002 time", "QNT002 time", "QNT003 time", "QNT002 time", "QNT002 time", "QNT003 time"
            }));
    }

    [Test]
    public async Task TargetTypedCollectionBranchesAcceptElementsOfTheOtherBranch()
    {
        const string source = """
                              using System.Collections.Generic;

                              internal static class Physics
                              {
                                  private static void Take(List<Metre> values) { }

                                  internal static void Valid(
                                      float raw, bool flag, Metre length, Second time, List<Metre> lm, List<Metre>? maybe)
                                  {
                                      var a = raw switch { 1f => lm, _ => [length] };
                                      var b = flag ? lm : [length];
                                      var c = flag ? lm : new() { length };
                                      var d = maybe ?? [length];
                                      var f = flag ? lm : [];
                                      var g = raw switch { 1f => [length], 2f => [], _ => lm };
                                      Take(flag ? lm : [length]);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics.Select(item => $"{item.Id} {SpanText(item)}"), Is.Empty);
    }

    private const string AddCatalog = """
                                      count | Count | global::System.Int32 | count=1
                                      length | Metre | global::System.Single | length=1
                                      length64 | Metre64 | global::System.Double | length=1
                                      time | Second | global::System.Single | time=1
                                      time64 | Second64 | global::System.Double | time=1
                                      """;

    /// <summary>
    ///     Splits the reports of a source that checks collection expressions in a method named <c>Literals</c> and
    ///     the same elements as <c>Add</c> calls in a method named <c>Calls</c>.
    /// </summary>
    /// <returns>The reports of each method as the id and the text of the span.</returns>
    private static (string[] Literals, string[] Calls) SplitAtCalls(ImmutableArray<Diagnostic> diagnostics)
    {
        var text = diagnostics.First().Location.SourceTree!.GetText().ToString();
        var split = text.IndexOf(" Calls(", StringComparison.Ordinal);
        return (
            diagnostics.Where(item => item.Location.SourceSpan.Start < split)
                .Select(item => $"{item.Id} {SpanText(item)}").ToArray(),
            diagnostics.Where(item => item.Location.SourceSpan.Start >= split)
                .Select(item => $"{item.Id} {SpanText(item)}").ToArray());
    }

    // An `Add` call reports an unequal argument as QNT003 where a collection expression reports QNT002.
    private static string[] AsCallReports(string[] literalReports)
    {
        return literalReports.Select(item => item.Replace("QNT002", "QNT003")).ToArray();
    }

    [Test]
    public async Task CollectionExpressionBindsTheAddOverloadThatTheCompilerPicks()
    {
        const string source = """
                              using System.Collections;

                              internal sealed class Numbers : IEnumerable
                              {
                                  public void Add(Count count) { }
                                  public void Add(Metre length) { }
                                  public void Add(Metre64 length) { }
                                  public IEnumerator GetEnumerator() { yield break; }
                              }

                              internal sealed class Mixed : IEnumerable
                              {
                                  public void Add(Metre64 length) { }
                                  public void Add(Second time) { }
                                  public IEnumerator GetEnumerator() { yield break; }
                              }

                              internal static class Physics
                              {
                                  internal static void Literals(
                                      Count count, Metre length, Metre64 length64, Second time, Second64 time64)
                                  {
                                      Numbers a = [count];
                                      Numbers b = [length];
                                      Numbers c = [length64];
                                      Numbers d = [time];
                                      Numbers e = [time64];
                                      Numbers f = [1];
                                      Numbers g = [1f];
                                      Numbers h = [1.0];
                                      Mixed i = [time];
                                      Mixed j = [length];
                                      Mixed k = [length64];
                                      Mixed l = [time64];
                                      Mixed m = [1];
                                      Mixed n = [length64, time, length];
                                  }

                                  internal static void Calls(
                                      Count count, Metre length, Metre64 length64, Second time, Second64 time64)
                                  {
                                      var a = new Numbers();
                                      a.Add(count);
                                      a.Add(length);
                                      a.Add(length64);
                                      a.Add(time);
                                      a.Add(time64);
                                      a.Add(1);
                                      a.Add(1f);
                                      a.Add(1.0);
                                      var b = new Mixed();
                                      b.Add(time);
                                      b.Add(length);
                                      b.Add(length64);
                                      b.Add(time64);
                                      b.Add(1);
                                      b.Add(length64);
                                      b.Add(time);
                                      b.Add(length);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, AddCatalog);

        var (literals, calls) = SplitAtCalls(diagnostics);
        var expected = new[]
        {
            "QNT002 time", "QNT002 time64", "QNT002 length", "QNT002 time64", "QNT002 length"
        };

        Assert.That(literals, Is.EqualTo(expected));
        Assert.That(calls, Is.EqualTo(AsCallReports(expected)));
    }

    [Test]
    public async Task CollectionExpressionLeavesAGenericAddOpenOnlyWhenItWins()
    {
        const string source = """
                              using System.Collections;

                              internal sealed class Generic : IEnumerable
                              {
                                  public void Add<T>(T item) { }
                                  public void Add(Metre64 length) { }
                                  public IEnumerator GetEnumerator() { yield break; }
                              }

                              internal sealed class OnlyGeneric : IEnumerable
                              {
                                  public void Add<T>(T item) { }
                                  public IEnumerator GetEnumerator() { yield break; }
                              }

                              internal static class Physics
                              {
                                  internal static void Literals(
                                      Metre length, Metre64 length64, Second time, Second64 time64)
                                  {
                                      Generic a = [time];
                                      Generic b = [length64];
                                      Generic c = [time64];
                                      Generic d = [1];
                                      OnlyGeneric e = [time, length64, 1];
                                  }

                                  internal static void Calls(
                                      Metre length, Metre64 length64, Second time, Second64 time64)
                                  {
                                      var a = new Generic();
                                      a.Add(time);
                                      a.Add(length64);
                                      a.Add(time64);
                                      a.Add(1);
                                      var b = new OnlyGeneric();
                                      b.Add(time);
                                      b.Add(length64);
                                      b.Add(1);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, AddCatalog);

        var (literals, calls) = SplitAtCalls(diagnostics);
        Assert.That(literals, Is.EqualTo(new[] { "QNT002 time64" }));
        Assert.That(calls, Is.EqualTo(new[] { "QNT003 time64" }));
    }

    [Test]
    public async Task CollectionExpressionTakesTheParamsElementOfAnExpandedAdd()
    {
        const string source = """
                              using System.Collections;

                              internal sealed class Seconds : IEnumerable
                              {
                                  public void Add(params Second[] times) { }
                                  public IEnumerator GetEnumerator() { yield break; }
                              }

                              internal sealed class SecondsOrLength : IEnumerable
                              {
                                  public void Add(params Second[] times) { }
                                  public void Add(Metre64 length) { }
                                  public IEnumerator GetEnumerator() { yield break; }
                              }

                              internal static class Physics
                              {
                                  internal static void Literals(
                                      Second time, Metre length, Metre64 length64, Second64 time64, Second[] times,
                                      Metre[] lengths)
                                  {
                                      Seconds a = [time];
                                      Seconds b = [length];
                                      Seconds c = [times];
                                      Seconds d = [lengths];
                                      Seconds e = [1f];
                                      SecondsOrLength f = [time];
                                      SecondsOrLength g = [length];
                                      SecondsOrLength h = [length64];
                                      SecondsOrLength i = [time64];
                                      SecondsOrLength j = [times];
                                      SecondsOrLength k = [lengths];
                                  }

                                  internal static void Calls(
                                      Second time, Metre length, Metre64 length64, Second64 time64, Second[] times,
                                      Metre[] lengths)
                                  {
                                      var a = new Seconds();
                                      a.Add(time);
                                      a.Add(length);
                                      a.Add(times);
                                      a.Add(lengths);
                                      a.Add(1f);
                                      var b = new SecondsOrLength();
                                      b.Add(time);
                                      b.Add(length);
                                      b.Add(length64);
                                      b.Add(time64);
                                      b.Add(times);
                                      b.Add(lengths);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, AddCatalog);

        var (literals, calls) = SplitAtCalls(diagnostics);
        var expected = new[]
        {
            "QNT002 length", "QNT002 lengths", "QNT002 length", "QNT002 time64", "QNT002 lengths"
        };

        Assert.That(literals, Is.EqualTo(expected));
        Assert.That(calls, Is.EqualTo(AsCallReports(expected)));
    }

    [Test]
    public async Task CollectionExpressionHonoursTheAccessAndBaseOfEachAddOverload()
    {
        const string source = """
                              using System.Collections;

                              internal sealed class Mixed : IEnumerable
                              {
                                  public void Add(Metre length) { }
                                  internal void Add(Count count) { }
                                  public IEnumerator GetEnumerator() { yield break; }
                              }

                              internal sealed class Hidden : IEnumerable
                              {
                                  public void Add(Metre length) { }
                                  private void Add(Count count) { }
                                  public IEnumerator GetEnumerator() { yield break; }

                                  internal static Hidden Make(Count count) => [count];
                              }

                              internal class Base : IEnumerable
                              {
                                  public void Add(Metre length) { }
                                  public IEnumerator GetEnumerator() { yield break; }
                              }

                              internal sealed class Narrow : Base
                              {
                                  public void Add(Count count) { }
                              }

                              internal sealed class Shadowing : Base
                              {
                                  public void Add(Second time) { }
                              }

                              internal static class Physics
                              {
                                  private static readonly Mixed Field = [Time];
                                  private static readonly Second Time = default;

                                  internal static void Literals(Count count, Metre length, Second time)
                                  {
                                      Mixed a = [count];
                                      Mixed b = [time];
                                      Hidden c = [count];
                                      Hidden d = [time];
                                      Narrow e = [count];
                                      Narrow f = [length];
                                      Narrow g = [time];
                                      Shadowing h = [time];
                                      Shadowing i = [length];
                                  }

                                  internal static void Calls(Count count, Metre length, Second time)
                                  {
                                      var a = new Mixed();
                                      a.Add(count);
                                      a.Add(time);
                                      var c = new Hidden();
                                      c.Add(count);
                                      c.Add(time);
                                      var e = new Narrow();
                                      e.Add(count);
                                      e.Add(length);
                                      e.Add(time);
                                      var h = new Shadowing();
                                      h.Add(time);
                                      h.Add(length);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, AddCatalog);

        var (literals, calls) = SplitAtCalls(diagnostics);
        Assert.That(
            literals,
            Is.EqualTo(
                new[] { "QNT002 Time", "QNT002 time", "QNT002 count", "QNT002 time", "QNT002 time", "QNT002 length" }));

        Assert.That(
            calls,
            Is.EqualTo(new[] { "QNT003 time", "QNT003 count", "QNT003 time", "QNT003 time", "QNT003 length" }));
    }

    [Test]
    public async Task SpreadBindsTheAddOverloadForItsItems()
    {
        const string source = """
                              using System.Collections;

                              internal sealed class Numbers : IEnumerable
                              {
                                  public void Add(Count count) { }
                                  public void Add(Metre length) { }
                                  public void Add(Metre64 length) { }
                                  public IEnumerator GetEnumerator() { yield break; }
                              }

                              internal sealed class Seconds : IEnumerable
                              {
                                  public void Add(params Second[] times) { }
                                  public IEnumerator GetEnumerator() { yield break; }
                              }

                              internal sealed class Generic : IEnumerable
                              {
                                  public void Add<T>(T item) { }
                                  public void Add(Metre64 length) { }
                                  public IEnumerator GetEnumerator() { yield break; }
                              }

                              internal static class Physics
                              {
                                  internal static void Invalid(
                                      Count[] counts, Metre[] lengths, Metre64[] lengths64, Second[] times,
                                      Second64[] times64, Second[][] rows)
                                  {
                                      Numbers a = [.. counts, .. lengths, .. lengths64];
                                      Numbers b = [.. times];
                                      Numbers c = [.. times64];
                                      Seconds d = [.. times];
                                      Seconds e = [.. lengths];
                                      Seconds f = [.. rows];
                                      Generic g = [.. times, .. lengths64];
                                      Generic h = [.. times64];
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, AddCatalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 times", "QNT002 times64", "QNT002 lengths", "QNT002 times64" }));
    }

    [Test]
    public async Task SpreadIntoATypeWithSeveralAddOverloadsChecksTheElement()
    {
        const string source = """
                              using System.Collections;

                              internal sealed class Labels : IEnumerable
                              {
                                  public void Add(string label) { }
                                  public void Add(Metre length) { }
                                  public IEnumerator GetEnumerator() { yield break; }
                              }

                              internal sealed class Both : IEnumerable
                              {
                                  public void Add(int count) { }
                                  public void Add(float value) { }
                                  public IEnumerator GetEnumerator() { yield break; }
                              }

                              internal static class Physics
                              {
                                  internal static void Valid(Metre[] ls, string[] names, int[] counts)
                                  {
                                      Labels a = [.. ls];
                                      Labels b = [.. names];
                                      Both c = [.. counts];
                                  }

                                  internal static void Invalid(Second[] ts, Metre[] ls)
                                  {
                                      Labels a = [.. ts];
                                      Labels b = [.. ls, .. ts];
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 ts", "QNT002 ts" }));
    }

    [Test]
    public async Task ConditionalLambdaBranchMeetsTheDelegateOfTheTypedBranch()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  private static Second GetT() => default;
                                  private static Metre GetL() => default;

                                  internal static void Invalid(bool flag, Func<Metre> fl, Metre length, Second time)
                                  {
                                      var a = flag ? fl : () => time;
                                      var b = flag ? fl : GetT;
                                      var c = flag ? () => time : fl;
                                      var d = flag ? fl : () => length;
                                      Second s = d();
                                      var e = flag ? fl : () => time;
                                      Second t = e();
                                  }

                                  internal static void Valid(bool flag, Func<Metre> fl, Metre length)
                                  {
                                      var a = flag ? fl : () => length;
                                      var b = flag ? fl : GetL;
                                      Metre m = a();
                                      Metre n = b();
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT004 time", "QNT004 GetT", "QNT004 time", "QNT002 d()", "QNT004 time", "QNT002 e()" }));
    }

    [Test]
    public async Task NullConditionalAccessKeepsTheShapeOfItsMember()
    {
        const string source = """
                              #nullable enable
                              internal sealed class Holder
                              {
                                  public Metre[] Arr = null!;
                                  public (Metre, Second)[] Pairs = null!;
                                  public Inner? Next = null;
                                  public Metre[] Make() => Arr;
                              }

                              internal sealed class Inner { public Metre[] Items = null!; }

                              internal static class Physics
                              {
                                  private static void TakeLength(Metre value) { }

                                  internal static void Valid(Holder? holder)
                                  {
                                      var a = holder?.Arr;
                                      if (a is null) return;
                                      TakeLength(a[0]);

                                      var pairs = holder?.Pairs;
                                      if (pairs != null)
                                          foreach (var pair in pairs) TakeLength(pair.Item1);

                                      TakeLength((holder?.Arr)![0]);
                                      var made = holder?.Make();
                                      TakeLength(made![0]);
                                      var deep = holder?.Next?.Items;
                                      TakeLength(deep![0]);
                                      Metre[]? same = holder?.Arr;
                                  }

                                  internal static void Invalid(Holder? holder)
                                  {
                                      Second[]? bad = holder?.Arr;
                                      var a = holder?.Arr;
                                      Second t = a![0];
                                      Second[]? deep = holder?.Next?.Items;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 holder?.Arr", "QNT002 a![0]", "QNT002 holder?.Next?.Items" }));
    }

    [Test]
    public async Task SwitchExpressionAndCoalesceAssignmentMergeTheShapeOfTheirArms()
    {
        const string source = """
                              using System.Collections.Generic;

                              internal static class Physics
                              {
                                  private static Metre[]? s_cache;
                                  private static void TakeLength(Metre value) { }

                                  internal static void Valid(bool flag, Metre[] first, Metre[] second, List<Metre> list)
                                  {
                                      var a = flag switch { true => first, _ => second };
                                      TakeLength(a[0]);

                                      var b = flag switch { true => (m: first[0], n: 1), _ => (m: 0f, n: 2) };
                                      TakeLength(b.m);

                                      var c = (s_cache ??= first);
                                      TakeLength(c[0]);

                                      var d = flag switch { true => first, false => throw new System.Exception() };
                                      TakeLength(d[0]);

                                      var e = flag switch { true => list, _ => new List<Metre>() };
                                      TakeLength(e[0]);
                                  }

                                  internal static void Invalid(bool flag, Metre[] first, Second[] seconds)
                                  {
                                      Second[] a = flag switch { true => first, _ => first };
                                      var b = flag switch { true => first, _ => seconds };
                                      TakeLength(b[0]);
                                      Second t = (s_cache ??= first)[0];
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT002 flag switch { true => first, _ => first }",
                    "QNT001 flag switch { true => first, _ => seconds }",
                    "QNT003 b[0]",
                    "QNT002 (s_cache ??= first)[0]"
                }));
    }

    [Test]
    public async Task LambdaBranchesWithoutATargetMergeTheirNaturalDelegates()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  private static void TakeLength(Metre value) { }

                                  internal static void Valid(bool flag)
                                  {
                                      var f = (Metre x = 5f) => x * 2f;
                                      var pick = flag ? f : (Metre x = 1f) => x;
                                      TakeLength(pick());

                                      var g = (Metre x) => x;
                                      var other = flag ? g : (Metre x) => x;
                                      TakeLength(other(1f));
                                  }

                                  internal static void Invalid(bool flag)
                                  {
                                      var f = (Metre x = 5f) => x * 2f;
                                      var pick = flag ? f : (Metre x = 1f) => x;
                                      Second t = pick();

                                      var g = (Metre x) => x;
                                      var other = flag ? g : (Metre x) => x;
                                      Second u = other(1f);

                                      Func<Second> typed = flag ? () => (Metre)1f : () => 2f;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 pick()", "QNT002 other(1f)", "QNT004 (Metre)1f" }));
    }

    [Test]
    public async Task VarKeepsTheShapeOfAnInitializerWithTheNullForgivingOperator()
    {
        const string source = """
                              #nullable enable
                              using System.Linq;
                              using System.Collections.Generic;

                              internal static class Physics
                              {
                                  private static void TakeLength(Metre value) { }

                                  internal static void Valid(List<Metre> lengths, Metre length, Metre[]? array)
                                  {
                                      var a = lengths.First()!;
                                      TakeLength(a);
                                      var b = length!;
                                      TakeLength(b);
                                      var c = array!;
                                      TakeLength(c[0]);
                                      var d = (length + length)!;
                                      TakeLength(d);
                                      var e = ((array))!;
                                      TakeLength(e[0]);
                                  }

                                  internal static void Invalid(List<Metre> lengths, Metre length, Metre[]? array)
                                  {
                                      var a = lengths.First()!;
                                      Second t = a;
                                      var b = length!;
                                      Second u = b;
                                      var c = array!;
                                      Second v = c[0];
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 a", "QNT002 b", "QNT002 c[0]" }));
    }

    [Test]
    public async Task IndexerOfAGenericTypeTakesTheTypeArgumentOnlyWhereItReturnsOne()
    {
        const string source = """
                              using System.Collections;
                              using System.Collections.Generic;

                              internal sealed class Grid<TCell>
                              {
                                  public float this[int x, int y] => 0f;
                              }

                              internal sealed class Cells<TCell>
                              {
                                  public TCell this[int x, int y] => default!;
                                  public (TCell, float) this[int x] => default;
                              }

                              internal sealed class Lengths : List<Metre>
                              {
                                  public float this[string name] => 0f;
                              }

                              internal static class Physics
                              {
                                  private static Grid<Metre> MakeGrid() => new();

                                  internal static void Valid(Grid<Metre> grid, Cells<Metre> cells, Lengths lengths)
                                  {
                                      float a = grid[0, 0];
                                      float b = MakeGrid()[0, 0];
                                      Metre c = cells[0, 0];
                                      Metre d = cells[0].Item1;
                                      float e = cells[0].Item2;
                                      float f = lengths["a"];
                                      Metre g = lengths[0];
                                  }

                                  internal static void Invalid(Cells<Metre> cells, Lengths lengths)
                                  {
                                      Second a = cells[0, 0];
                                      Second b = cells[0].Item1;
                                      Second c = lengths[0];
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 cells[0, 0]", "QNT002 cells[0].Item1", "QNT002 lengths[0]" }));
    }

    [Test]
    public async Task ElementQuantityStillFillsTheIndexerOfACollection()
    {
        const string source = """
                              using System.Collections.Generic;
                              using Magnitudo;

                              internal static class Physics
                              {
                                  [ElementQuantity("length")]
                                  private static readonly List<float> s_values = new();

                                  internal static void Invalid()
                                  {
                                      Second t = s_values[0];
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 s_values[0]" }));
    }

    [Test]
    public async Task ImplicitArrayInAnAnonymousMemberIsReportedOnceAtMost()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Valid(Metre length)
                                  {
                                      var a = new { P = new[] { length, length } };
                                      var b = new { P = new[] { length, 1f } };
                                      var c = new { P = new { Q = new[] { length } } };
                                      var d = new { P = new[] { new[] { length } } };
                                      var e = new { P = (new[] { length }, 1) };
                                      var f = (new[] { length, length }, 1);
                                      Metre[] g = a.P;
                                      Metre h = c.P.Q[0];
                                  }

                                  internal static void Invalid(Metre length, Second time)
                                  {
                                      var a = new { P = new[] { length, 1f } };
                                      Second[] b = a.P;
                                      var c = new { P = new { Q = new[] { length } } };
                                      Second d = c.P.Q[0];
                                      var e = new { P = new[] { length, time } };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[] { "QNT002 a.P", "QNT002 c.P.Q[0]", "QNT001 new[] { length, time }" }));
    }

    [Test]
    public async Task InlineArrayIsACollectionOfItsFieldForSlicesLoopsAndSpans()
    {
        const string source = """
                              using System;
                              using System.Runtime.CompilerServices;

                              [InlineArray(4)]
                              internal struct Buf
                              {
                                  private Metre _element;
                              }

                              internal static class Physics
                              {
                                  private static void TakeSeconds(Span<Second> values) { }
                                  private static void TakeLengths(Span<Metre> values) { }

                                  internal static void Valid(Buf buf)
                                  {
                                      ReadOnlySpan<Metre> a = buf[1..3];
                                      Span<Metre> b = buf;
                                      ReadOnlySpan<Metre> c = buf;
                                      foreach (var x in buf) { Metre m = x; }
                                      foreach (Metre y in buf) { }
                                      TakeLengths(buf);
                                      TakeLengths(buf[..2]);
                                      float[] copy = buf[..2].ToArray();
                                  }

                                  internal static void Invalid(Buf buf)
                                  {
                                      Span<Second> a = buf[1..3];
                                      Span<Second> b = buf;
                                      ReadOnlySpan<Second> c = buf;
                                      foreach (var x in buf) { Second t = x; }
                                      foreach (Second y in buf) { }
                                      TakeSeconds(buf);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[] { "QNT002 buf[1..3]", "QNT002 buf", "QNT002 buf", "QNT002 x", "QNT002 Second", "QNT003 buf" }));
    }

    [Test]
    public async Task NestedMemberInitializersCheckTheMemberAsTheCollection()
    {
        const string source = """
                              using System.Collections.Generic;

                              internal sealed class Outer
                              {
                                  public Metre[] Arr = new Metre[3];
                                  public Metre[][] Jag = new Metre[1][];
                                  public List<Metre> List = new();
                                  public Dictionary<int, Metre> Map = new();
                                  public Outer? Child;
                              }

                              internal static class Physics
                              {
                                  internal static void Valid(Metre length)
                                  {
                                      var a = new Outer { Arr = { [0] = length } };
                                      var b = new Outer { Arr = { [^1] = length } };
                                      var c = new Outer { List = { length } };
                                      var c2 = new Outer { List = { [0] = length } };
                                      var d = new Outer { Map = { [1] = length } };
                                      var d2 = new Outer { Map = { { 2, length } } };
                                      var e = new Outer { Jag = { [0] = new[] { length } } };
                                      var f = new Outer { Child = { Arr = { [0] = length } } };
                                      var g = new Dictionary<int, Metre> { [1] = length };
                                  }

                                  internal static void Invalid(Second time)
                                  {
                                      var a = new Outer { Arr = { [0] = time } };
                                      var b = new Outer { List = { time } };
                                      var c = new Outer { List = { [0] = time } };
                                      var d = new Outer { Map = { [1] = time } };
                                      var e = new Outer { Map = { { 1, time } } };
                                      var f = new Outer { Jag = { [0] = new[] { time } } };
                                      var g = new Outer { Child = { List = { time } } };
                                      var h = new Dictionary<int, Metre> { [1] = time };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT002 [0] = time", "QNT003 time", "QNT002 [0] = time", "QNT002 [1] = time", "QNT003 time",
                    "QNT002 time", "QNT003 time", "QNT002 [1] = time"
                }));
    }

    [Test]
    public async Task BoxingAKnownQuantityDropsNoUnit()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  private static object s_field = default(Metre);
                                  private static void Take(object value) { }
                                  private static void TakeNumber(double value) { }

                                  private static object Boxed(Metre length) => length;
                                  private static object BoxedBlock(Metre length) { return length; }
                                  private static IComparable BoxedInterface(Metre length) => length;
                                  private static IComparable<float> BoxedGeneric(Metre length) => length;

                                  internal static void Valid(Metre length, Second time)
                                  {
                                      object a = length;
                                      IComparable b = length;
                                      dynamic c = length;
                                      ValueType d = length;
                                      IFormattable e = length;
                                      IComparable<float> f = length;
                                      a = time;
                                      s_field = length;
                                      Take(length);
                                      object[] g = [length];
                                      (Metre, object) h = (length, length);
                                  }

                                  internal static void Invalid(Metre length)
                                  {
                                      float a = length;
                                      double b = length;
                                      TakeNumber(length);
                                  }

                                  private static float ReturnsPlain(Metre length) => length;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 length", "QNT002 length", "QNT004 length" }));
    }

    [Test]
    public async Task LinqAggregatesOfAConstrainedTypeParameterHideTheirElements()
    {
        const string source = """
                              using System.Collections.Generic;
                              using System.Linq;

                              internal static class Physics
                              {
                                  private static void TakeLength(Metre value) { }

                                  internal static void Valid<TList>(TList list) where TList : IList<Metre>
                                  {
                                      TakeLength(list.Sum());
                                      TakeLength(list.Max());
                                      TakeLength(list.Average());
                                      TakeLength(list[0]);
                                      TakeLength(list.First());
                                      TakeLength(list.Sum(x => x));
                                  }

                                  internal static void Invalid(Metre[] lengths, float[] raws, Second time)
                                  {
                                      TakeLength(raws.Sum());
                                      Second a = lengths.Sum();
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT003 raws.Sum()", "QNT002 lengths.Sum()" }));
    }

    [Test]
    public async Task MergedImplicitArrayElementsKeepNoOriginOfTheirFirstElement()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Invalid(Metre length)
                                  {
                                      (Second, int) a = new[] { (length, 1), default }[1];
                                      var members = new[] { new { V = length }, null };
                                      Second b = members[1].V;
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 new[] { (length, 1), default }[1]", "QNT002 members[1].V" }));
    }

    [Test]
    public async Task ConstantAndRelationalPatternsCompareTheirConstant()
    {
        const string source = """
                              internal sealed class Box
                              {
                                  internal Metre X { get; init; }
                              }

                              internal static class Physics
                              {
                                  private const Second Limit = 5f;
                                  private const Second Max = 9f;

                                  internal static int Run(Metre length, Second time, Box box)
                                  {
                                      if (length is Limit) { }
                                      if (length is > Limit) { }
                                      if (length is not Limit) { }
                                      if (length is > 1f and < Limit) { }
                                      if ((length, time) is (Limit, Max)) { }
                                      if (box is { X: > Limit }) { }
                                      switch (length)
                                      {
                                          case Limit:
                                              break;
                                          case > Max:
                                              break;
                                      }

                                      return length switch { < Limit => 1, _ => 0 };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT001 Limit", "QNT001 > Limit", "QNT001 Limit", "QNT001 < Limit", "QNT001 Limit",
                    "QNT001 > Limit", "QNT001 Limit", "QNT001 > Max", "QNT001 < Limit"
                }));
    }

    [Test]
    public async Task ConstantPatternsOfTheSameQuantityOrNoQuantityAreSilent()
    {
        const string source = """
                              internal sealed class Box
                              {
                                  internal Metre X { get; init; }
                              }

                              internal static class Physics
                              {
                                  private const Metre Near = 1f;
                                  private const float Plain = 5f;

                                  internal static int Run(Metre length, Second time, Box box)
                                  {
                                      if (length is Near) { }
                                      if (length is > Near) { }
                                      if (length is > 5f) { }
                                      if (length is Plain) { }
                                      if (length is > Plain) { }
                                      if (time is > Plain) { }
                                      if ((length, time) is (Near, 3f)) { }
                                      if (box is { X: > Near }) { }
                                      switch (length)
                                      {
                                          case Near:
                                              break;
                                          case 2f:
                                              break;
                                      }

                                      return length switch { < Near => 1, _ => 0 };
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task LambdaConvertedToAnExpressionTreeIsCheckedLikeItsDelegate()
    {
        const string source = """
                              using System;
                              using System.Linq.Expressions;

                              internal static class Physics
                              {
                                  private static void Take(Expression<Func<Metre>> f) { }
                                  private static void TakeBoth(Expression<Func<Metre, Metre>> f) { }

                                  internal static void Run(Metre length, Second time)
                                  {
                                      Expression<Func<Metre>> bad = () => time;
                                      Expression<Func<Metre, Second>> swapped = x => x;
                                      Take(() => time);
                                      TakeBoth(x => time);
                                      Expression<Func<Metre>> ok = () => length;
                                      Expression<Func<Metre, Metre>> okBoth = x => x;
                                      Take(() => length);
                                      TakeBoth(x => x + length);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT004 time", "QNT004 x", "QNT004 time", "QNT004 time" }));
    }

    [Test]
    public async Task QueryableCallsInferTheQuantityThroughExpressionTrees()
    {
        const string source = """
                              using System.Linq;

                              internal sealed class Row
                              {
                                  internal Metre X { get; init; }
                              }

                              internal static class Physics
                              {
                                  internal static void Run(Row[] rows)
                                  {
                                      var q = rows.AsQueryable();
                                      Second a = q.Max(r => r.X);
                                      Second b = q.Min(r => r.X);
                                      Second c = q.Sum(r => r.X);
                                      Second d = q.Average(r => r.X);
                                      Second e = q.Select(r => r.X).First();
                                      Second f = (from r in q select r.X).First();
                                      Metre ok1 = q.Max(r => r.X);
                                      Metre ok2 = q.Sum(r => r.X);
                                      Metre ok3 = q.Select(r => r.X).First();
                                      Metre ok4 = (from r in q select r.X).First();
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT002 q.Max(r => r.X)", "QNT002 q.Min(r => r.X)", "QNT002 q.Sum(r => r.X)",
                    "QNT002 q.Average(r => r.X)", "QNT002 q.Select(r => r.X).First()",
                    "QNT002 (from r in q select r.X).First()"
                }));
    }

    [Test]
    public async Task OptionalParameterDefaultIsCheckedAgainstTheParameter()
    {
        const string source = """
                              using System;

                              internal sealed class Device
                              {
                                  private const Second Start = 1f;

                                  internal Device(Metre offset = Start) { }

                                  internal void Move(Metre step = Start) { }

                                  internal Metre this[Metre index = Start] => index;

                                  internal void Run()
                                  {
                                      Func<Metre, Metre> lambda = (Metre x = Start) => x;
                                      void Local(Metre x = Start) { }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(new[] { "QNT002 Start", "QNT002 Start", "QNT002 Start", "QNT002 Start", "QNT002 Start" }));
    }

    [Test]
    public async Task OptionalParameterDefaultOfTheSameQuantityOrALiteralIsSilent()
    {
        const string source = """
                              using System;

                              internal sealed class Device
                              {
                                  private const Metre Near = 1f;
                                  private const float Plain = 1f;

                                  internal Device(Metre offset = Near, Metre other = 2f, Second time = default) { }

                                  internal void Move(Metre step = Plain, float raw = 3f) { }

                                  internal void Run()
                                  {
                                      Func<Metre, Metre> lambda = (Metre x = Near) => x;
                                      void Local(Metre x = 2f, Metre y = Plain) { }
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task SpanAndMemoryAlignToTheirReadOnlyCounterparts()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  private static void Take(ReadOnlySpan<Second> values) { }

                                  internal static void Run(Span<Metre> metres, Memory<Metre> memory, Metre[] array)
                                  {
                                      ReadOnlySpan<Second> a = metres;
                                      ReadOnlyMemory<Second> b = memory;
                                      ReadOnlySpan<Second> c = array;
                                      Span<Second> d = array;
                                      Take(metres);
                                      ReadOnlySpan<Second> e = array.AsSpan();
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(diagnostic => $"{diagnostic.Id} {SpanText(diagnostic)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT002 metres", "QNT002 memory", "QNT002 array", "QNT002 array", "QNT003 metres",
                    "QNT002 array.AsSpan()"
                }));
    }

    [Test]
    public async Task SpanAndMemoryOfTheSameOrNoQuantityAreSilentAgainstReadOnlyCounterparts()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  private static void Take(ReadOnlySpan<Metre> values) { }

                                  internal static void Run(Span<Metre> metres, Memory<Metre> memory, Metre[] array, float[] raw)
                                  {
                                      ReadOnlySpan<Metre> a = metres;
                                      ReadOnlyMemory<Metre> b = memory;
                                      ReadOnlySpan<float> c = metres;
                                      ReadOnlySpan<float> d = array.AsSpan();
                                      ReadOnlySpan<Metre> e = raw;
                                      Take(metres);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task AnonymousObjectsWrittenToAnElementOrTuplePositionAreChecked()
    {
        const string source = """
                              internal static class Physics
                              {
                                  internal static void Run(Metre length, Second time)
                                  {
                                      var array = new[] { new { V = length } };
                                      array[0] = new { V = time };
                                      array[0] = new { V = length };

                                      var tuple = (new { V = length }, 2);
                                      tuple.Item1 = new { V = time };
                                      tuple.Item1 = new { V = length };
                                      tuple = (new { V = time }, 2);
                                      tuple = (new { V = length }, 2);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT002 time", "QNT002 time", "QNT002 time" }));
    }

    [Test]
    public async Task PlainFloatInAnArgumentPositionIsReported()
    {
        const string source = """
                              using System;

                              internal static class Physics
                              {
                                  private static void Take(Metre value) { }

                                  internal static void Run(Metre length, bool flag, float raw, float[][] jagged, float? maybe)
                                  {
                                      Take(raw = 5f);
                                      Take(raw += 5f);
                                      Take(flag ? raw : throw new Exception());
                                      Take(jagged[0][1]);
                                      Take(maybe.Value);
                                      Take(maybe ?? 1f);
                                      Take(flag ? length : throw new Exception());
                                      Take(length += 5f);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(
                new[]
                {
                    "QNT003 raw = 5f", "QNT003 raw += 5f", "QNT003 flag ? raw : throw new Exception()",
                    "QNT003 jagged[0][1]", "QNT003 maybe.Value", "QNT003 maybe ?? 1f"
                }));
    }

    [Test]
    public async Task BaseConflictMessageNamesDelegateAndPointerPositions()
    {
        const string source = """
                              using System;

                              internal unsafe class B
                              {
                                  public virtual Action<Metre> Act() => default!;
                                  public virtual delegate*<Metre, Metre> Pointer() => default;
                                  public virtual delegate*<Metre, Metre> Returning() => default;
                                  public virtual Metre* Pointee() => default;
                              }

                              internal unsafe sealed class D : B
                              {
                                  public override Action<Second> Act() => default!;
                                  public override delegate*<Second, Metre> Pointer() => default;
                                  public override delegate*<Metre, Second> Returning() => default;
                                  public override Second* Pointee() => default;
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Where(item => item.Id == "QNT010").Select(item => item.GetMessage()),
            Is.EqualTo(
                new[]
                {
                    "'D.Act' has quantity 'parameter #1 of time' (Second), " +
                    "but 'B.Act' declares 'parameter #1 of length' (Metre)",
                    "'D.Pointer' has quantity 'parameter #1 of time' (Second), " +
                    "but 'B.Pointer' declares 'parameter #1 of length' (Metre)",
                    "'D.Returning' has quantity 'return of time' (Second), " +
                    "but 'B.Returning' declares 'return of length' (Metre)",
                    "'D.Pointee' has quantity 'pointee of time' (Second), " +
                    "but 'B.Pointee' declares 'pointee of length' (Metre)"
                }));
    }

    [Test]
    public async Task BaseConflictMessageNamesAnExplicitImplementationAsWritten()
    {
        const string source = """
                              internal interface IG<T>
                              {
                                  T Get();
                                  T Value { get; }
                                  T this[int index] { get; }
                                  void Set(T value);
                              }

                              internal sealed class Xeb : IG<Metre>
                              {
                                  Second IG<Metre>.Get() => default;
                                  Second IG<Metre>.Value => default;
                                  Second IG<Metre>.this[int index] => default;
                                  void IG<Metre>.Set(Second value) { }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Where(item => item.Id == "QNT010").Select(item => item.GetMessage()),
            Is.EqualTo(
                new[]
                {
                    "'Xeb.IG<Metre>.Get' has quantity 'time' (Second), but 'IG.Get' declares 'length' (Metre)",
                    "'Xeb.IG<Metre>.Value' has quantity 'time' (Second), but 'IG.Value' declares 'length' (Metre)",
                    "'Xeb.IG<Metre>.this[]' has quantity 'time' (Second), but 'IG.this[]' declares 'length' (Metre)",
                    "'Xeb.IG<Metre>.Set.value' has quantity 'time' (Second), " +
                    "but 'IG.Set.value' declares 'length' (Metre)"
                }));
    }

    [Test]
    public async Task LinqMinKeepsTheAffineFlag()
    {
        const string source = """
                              using System.Linq;

                              internal static class Physics
                              {
                                  internal static void Run(Kelvin[] readings, Kelvin t, KelvinDelta delta)
                                  {
                                      Kelvin bad = readings.Min() + t;
                                      Kelvin alsoBad = readings.Min() + readings.Max();
                                      Kelvin ok = readings.Min() + delta;
                                      KelvinDelta span = readings.Max() - readings.Min();
                                      Kelvin shifted = readings.Sum() + readings.Min();
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, TemperatureCatalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT001 readings.Min() + t", "QNT001 readings.Min() + readings.Max()" }));
    }

    [Test]
    public async Task JoinsOfMatchingKeyQuantitiesAreSilent()
    {
        const string source = """
                              using System.Linq;

                              internal static class Physics
                              {
                                  internal static void Valid(Metre[] lengths, Metre[] others)
                                  {
                                      var left = lengths.LeftJoin(others, x => x, y => y, (x, y) => x);
                                      var right = lengths.RightJoin(others, x => x, y => y, (x, y) => x);
                                      var inner = lengths.Join(others, x => x, y => y, (x, y) => x);
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task FunctionPointerCallResultPassesAsAnArgument()
    {
        const string source = """
                              internal static unsafe class Physics
                              {
                                  private static void Take(Metre value) { }

                                  internal static void Run(Metre length, delegate*<Metre, Metre> p, delegate*<Metre, Second> q)
                                  {
                                      Take(p(length));
                                      Take(q(length));
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = await Analyze(source, Catalog);

        Assert.That(
            diagnostics.Select(item => $"{item.Id} {SpanText(item)}"),
            Is.EqualTo(new[] { "QNT003 q(length)" }));
    }

    [Test]
    public void AnalyzerReferencesRoslynFourZero()
    {
        var floor = new Version(4, 0, 0, 0);
        var references = typeof(DimensionalAnalysisAnalyzer).Assembly.GetReferencedAssemblies()
            .Where(name => name.Name is "Microsoft.CodeAnalysis" or "Microsoft.CodeAnalysis.CSharp")
            .ToList();

        Assert.That(references, Is.Not.Empty);
        Assert.That(references.Where(name => name.Version > floor).Select(name => $"{name.Name} {name.Version}"), Is.Empty);
    }

    private static string SpanTextAndLine(Diagnostic diagnostic)
    {
        return $"{diagnostic.Id} {SpanText(diagnostic)} {diagnostic.Location.GetLineSpan().StartLinePosition.Line}";
    }

    private static string SpanText(Diagnostic diagnostic)
    {
        return diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan);
    }

    private static MetadataReference CompileLibrary(string source, string catalog)
    {
        var compilation = GenerateAliases(CreateCompilation(source, "Library"), catalog, out _);
        using var stream = new MemoryStream();
        var result = compilation.Emit(stream);
        Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Diagnostics));
        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    internal static CSharpCompilation CreateCompilation(
        string source, string assemblyName = "AnalyzerTest",
        IEnumerable<MetadataReference>? additionalReferences = null,
        LanguageVersion languageVersion = LanguageVersion.Latest,
        DocumentationMode documentationMode = DocumentationMode.Parse)
    {
        string[] trustedAssemblies = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator);

        IEnumerable<MetadataReference> references = trustedAssemblies
            .Append(typeof(QuantityAttribute).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .Concat(additionalReferences ?? []);

        return CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(languageVersion, documentationMode))],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
    }

    internal sealed class InMemoryAdditionalText : AdditionalText
    {
        private readonly SourceText _text;

        internal InMemoryAdditionalText(string path, string text)
        {
            Path = path;
            _text = SourceText.From(text);
        }

        public override string Path { get; }

        public override SourceText GetText(CancellationToken cancellationToken = default)
        {
            return _text;
        }
    }
}