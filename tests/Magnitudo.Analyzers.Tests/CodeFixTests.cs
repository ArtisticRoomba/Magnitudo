using Magnitudo.CodeFixes;
using Microsoft.CodeAnalysis.CodeFixes;

namespace Magnitudo.Analyzers.Tests;

[TestFixture]
public sealed class CodeFixTests
{
    private readonly static DeclaredTypeCodeFixProvider DeclaredType = new();
    private readonly static ArgumentCastCodeFixProvider ArgumentCast = new();
    private readonly static QuantityAttributeCodeFixProvider QuantityAttribute = new();

    [Test]
    public async Task LocalTypeChangesToTheMatchingAlias()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static void M(Pascal pressure)
                                  {
                                      float x = pressure;
                                  }
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(DeclaredType, source, "QNT002");

        Assert.That(fixedSource, Is.EqualTo(source.Replace("float x", "Pascal x")));
    }

    [Test]
    public async Task LocalTypeChangesForAnAnonymousMemberRead()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static void M(Pascal pressure)
                                  {
                                      float x = new { V = pressure }.V;
                                  }
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(DeclaredType, source, "QNT002");

        Assert.That(fixedSource, Is.EqualTo(source.Replace("float x", "Pascal x")));
    }

    [Test]
    public async Task OnlyAliasesWithTheSameStorageAreOffered()
    {
        const string mismatch = """
                                internal static class C
                                {
                                    internal static void M(Kelvin t)
                                    {
                                        Metre x = t;
                                    }
                                }
                                """;

        var titles = await CodeFixTestHelper.GetTitles(DeclaredType, mismatch, "QNT002");

        Assert.That(titles, Is.EqualTo(new[] { "Change type to 'Kelvin'" }));
    }

    [Test]
    public async Task FieldTypeChangesToTheMatchingAlias()
    {
        const string source = """
                              internal static class C
                              {
                                  private static Pascal _source;
                                  private static float _copy = _source;
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(DeclaredType, source, "QNT002");

        Assert.That(fixedSource, Is.EqualTo(source.Replace("float _copy", "Pascal _copy")));
    }

    [Test]
    public async Task PropertyTypeChangesToTheMatchingAlias()
    {
        const string source = """
                              internal static class C
                              {
                                  private static Pascal _source;
                                  internal static float Copy { get; } = _source;
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(DeclaredType, source, "QNT002");

        Assert.That(fixedSource, Is.EqualTo(source.Replace("float Copy", "Pascal Copy")));
    }

    [Test]
    public async Task NullableTypeKeepsItsQuestionMark()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static void M(Pascal pressure)
                                  {
                                      float? x = pressure;
                                  }
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(DeclaredType, source, "QNT002");

        Assert.That(fixedSource, Is.EqualTo(source.Replace("float? x", "Pascal? x")));
    }

    [Test]
    public async Task TriviaAroundTheTypeIsKept()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static void M(Pascal pressure)
                                  {
                                      /* a */ float /* b */ x = pressure;
                                  }
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(DeclaredType, source, "QNT002");

        Assert.That(fixedSource, Is.EqualTo(source.Replace("float /* b */", "Pascal /* b */")));
    }

    [Test]
    public async Task AssignmentChangesTheDeclarationOfTheLocal()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static void M(Pascal pressure)
                                  {
                                      float x = 0f;
                                      x = pressure;
                                  }
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(DeclaredType, source, "QNT002");

        Assert.That(fixedSource, Is.EqualTo(source.Replace("float x", "Pascal x")));
    }

    [Test]
    public async Task AssignmentToAFieldHasNoFix()
    {
        const string source = """
                              internal static class C
                              {
                                  private static float _x;

                                  internal static void M(Pascal pressure)
                                  {
                                      _x = pressure;
                                  }
                              }
                              """;

        var titles = await CodeFixTestHelper.GetTitles(DeclaredType, source, "QNT002");

        Assert.That(titles, Is.Empty);
    }

    [Test]
    public async Task ValueWithoutAMatchingAliasHasNoFix()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static void M(Metre length)
                                  {
                                      float x = length * length;
                                  }
                              }
                              """;

        var titles = await CodeFixTestHelper.GetTitles(DeclaredType, source, "QNT002");

        Assert.That(titles, Is.Empty);
    }

    [Test]
    public async Task CollectionMismatchHasNoFix()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static void M(Pascal[] pressures)
                                  {
                                      Metre[] x = pressures;
                                  }
                              }
                              """;

        var titles = await CodeFixTestHelper.GetTitles(DeclaredType, source, "QNT002");

        Assert.That(titles, Is.Empty);
    }

    [Test]
    public async Task SharedDeclarationHasNoFix()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static void M(Pascal pressure)
                                  {
                                      float x = pressure, y = 0f;
                                  }
                              }
                              """;

        var titles = await CodeFixTestHelper.GetTitles(DeclaredType, source, "QNT002");

        Assert.That(titles, Is.Empty);
    }

    [Test]
    public async Task ReturnTypeChangesToTheMatchingAlias()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static float Get(Pascal pressure)
                                  {
                                      return pressure;
                                  }
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(DeclaredType, source, "QNT004");

        Assert.That(fixedSource, Is.EqualTo(source.Replace("float Get", "Pascal Get")));
    }

    [Test]
    public async Task ExpressionBodiedReturnTypeChanges()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static float? Get(Pascal pressure) => pressure;
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(DeclaredType, source, "QNT004");

        Assert.That(fixedSource, Is.EqualTo(source.Replace("float? Get", "Pascal? Get")));
    }

    [Test]
    public async Task LocalFunctionReturnTypeChangesNotTheOuterMethod()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static float Outer(Pascal pressure)
                                  {
                                      float Inner() => pressure;
                                      return 0f;
                                  }
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(DeclaredType, source, "QNT004");

        Assert.That(fixedSource, Is.EqualTo(source.Replace("float Inner", "Pascal Inner")));
    }

    [Test]
    public async Task AsyncMethodHasNoReturnFix()
    {
        const string source = """
                              using System.Threading.Tasks;

                              internal static class C
                              {
                                  internal static async Task<float> Get(Pascal pressure)
                                  {
                                      await Task.Yield();
                                      return pressure;
                                  }
                              }
                              """;

        var titles = await CodeFixTestHelper.GetTitles(DeclaredType, source, "QNT004");

        Assert.That(titles, Is.Empty);
    }

    [Test]
    public async Task ArgumentIsCastToTheParameterAlias()
    {
        const string code = """
                            internal static class C
                            {
                                internal static void Set(Pascal value) { }

                                internal static void M(float raw)
                                {
                                    Set(raw);
                                }
                            }
                            """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(ArgumentCast, code, "QNT003");

        Assert.That(fixedSource, Is.EqualTo(code.Replace("Set(raw)", "Set((Pascal)raw)")));
    }

    [Test]
    public async Task ArgumentExpressionGetsParentheses()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static void Set(Pascal value) { }

                                  internal static void M(float a, float b)
                                  {
                                      Set(a + b);
                                  }
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(ArgumentCast, source, "QNT003");

        Assert.That(fixedSource, Is.EqualTo(source.Replace("Set(a + b)", "Set((Pascal)(a + b))")));
    }

    [Test]
    public async Task NegatedArgumentGetsParentheses()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static void Set(Pascal value) { }

                                  internal static void M(float a)
                                  {
                                      Set(-a);
                                  }
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(ArgumentCast, source, "QNT003");

        Assert.That(fixedSource, Is.EqualTo(source.Replace("Set(-a)", "Set((Pascal)(-a))")));
    }

    [Test]
    public async Task ArgumentCastOffersOnlyAliasesWithTheParameterStorage()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static void Set(Kelvin value) { }

                                  internal static void M(float raw)
                                  {
                                      Set(raw);
                                  }
                              }
                              """;

        var titles = await CodeFixTestHelper.GetTitles(ArgumentCast, source, "QNT003");

        Assert.That(titles, Is.EqualTo(new[] { "Cast to 'Kelvin'" }));
    }

    [Test]
    public async Task ArgumentCastForADoubleParameterOffersOnlyTheDoubleAlias()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static void Set(Kelvin64 value) { }

                                  internal static void M(float raw)
                                  {
                                      Set(raw);
                                  }
                              }
                              """;

        var titles = await CodeFixTestHelper.GetTitles(ArgumentCast, source, "QNT003");

        Assert.That(titles, Is.EqualTo(new[] { "Cast to 'Kelvin64'" }));
    }

    [Test]
    public async Task DoubleDeclarationOffersOnlyTheDoubleAlias()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static void M(Kelvin64 t)
                                  {
                                      double x = t;
                                  }
                              }
                              """;

        var titles = await CodeFixTestHelper.GetTitles(DeclaredType, source, "QNT002");

        Assert.That(titles, Is.EqualTo(new[] { "Change type to 'Kelvin64'" }));
    }

    [Test]
    public async Task FloatDeclarationOffersOnlyTheFloatAlias()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static void M(Kelvin t)
                                  {
                                      float? x = t;
                                  }
                              }
                              """;

        var titles = await CodeFixTestHelper.GetTitles(DeclaredType, source, "QNT002");

        Assert.That(titles, Is.EqualTo(new[] { "Change type to 'Kelvin'" }));
    }

    [Test]
    public async Task ReturnTypeOffersOnlyAliasesWithTheSameStorage()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static double G(Kelvin64 t) => t;
                              }
                              """;

        var titles = await CodeFixTestHelper.GetTitles(DeclaredType, source, "QNT004");

        Assert.That(titles, Is.EqualTo(new[] { "Change type to 'Kelvin64'" }));
    }

    [Test]
    public async Task ArrayDeclarationOffersNoFix()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static void M(Kelvin t)
                                  {
                                      float[] xs = t;
                                  }
                              }
                              """;

        var titles = await CodeFixTestHelper.GetTitles(DeclaredType, source, "QNT002");

        Assert.That(titles, Is.Empty);
    }

    [Test]
    public async Task NoFixIsOfferedWhenNoAliasHasTheSameStorage()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static void M(Kelvin t)
                                  {
                                      decimal x = t;
                                  }
                              }
                              """;

        var titles = await CodeFixTestHelper.GetTitles(DeclaredType, source, "QNT002");

        Assert.That(titles, Is.Empty);
    }

    [Test]
    public async Task InArgumentHasNoCastFix()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static void Set(in Kelvin value) { }

                                  internal static void M(float raw)
                                  {
                                      Set(in raw);
                                  }
                              }
                              """;

        var titles = await CodeFixTestHelper.GetTitles(ArgumentCast, source, "QNT003");

        Assert.That(titles, Is.Empty);
    }

    [Test]
    public async Task KnownArgumentMismatchHasNoCastFix()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static void Set(Kelvin value) { }

                                  internal static void M(Pascal pressure)
                                  {
                                      Set(pressure);
                                  }
                              }
                              """;

        var titles = await CodeFixTestHelper.GetTitles(ArgumentCast, source, "QNT003");

        Assert.That(titles, Is.Empty);
    }

    [Test]
    public async Task ParameterGetsAnInlineAttribute()
    {
        const string source = """
                              public static class C
                              {
                                  public static void Set(Pascal pressure) { }
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(QuantityAttribute, source, "QNT009");

        Assert.That(
            fixedSource,
            Is.EqualTo(source.Replace("(Pascal pressure)", "([Magnitudo.Quantity(\"pressure\")] Pascal pressure)")));
    }

    [Test]
    public async Task ShortNameIsUsedWhenTheFileImportsMagnitudo()
    {
        const string source = """
                              using Magnitudo;

                              public static class C
                              {
                                  public static void Set(Pascal pressure) { }
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(QuantityAttribute, source, "QNT009");

        Assert.That(
            fixedSource,
            Is.EqualTo(source.Replace("(Pascal pressure)", "([Quantity(\"pressure\")] Pascal pressure)")));
    }

    [Test]
    public async Task FieldGetsAttributeOnItsOwnLine()
    {
        const string source = """
                              using Magnitudo;

                              public static class C
                              {
                                  /// <summary>Docs.</summary>
                                  public static Pascal Value;
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(QuantityAttribute, source, "QNT009");

        Assert.That(
            fixedSource.Replace("\r\n", "\n"),
            Is.EqualTo(source.Replace("\r\n", "\n").Replace(
                "    public static Pascal Value;",
                "    [Quantity(\"pressure\")]\n    public static Pascal Value;")));
    }

    [Test]
    public async Task PropertyGetsAnAttributeListBesideAnExistingOne()
    {
        const string source = """
                              using Magnitudo;

                              public static class C
                              {
                                  [System.Obsolete]
                                  public static Pascal? Value { get; set; }
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(QuantityAttribute, source, "QNT009");

        Assert.That(
            fixedSource.Replace("\r\n", "\n"),
            Is.EqualTo(source.Replace("\r\n", "\n").Replace(
                "    [System.Obsolete]\n",
                "    [System.Obsolete]\n    [Quantity(\"pressure\")]\n")));
    }

    [Test]
    public async Task ReturnGetsAReturnTargetedAttribute()
    {
        const string source = """
                              using Magnitudo;

                              public static class C
                              {
                                  public static Pascal Get() => default;
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(QuantityAttribute, source, "QNT009");

        Assert.That(
            fixedSource.Replace("\r\n", "\n"),
            Is.EqualTo(source.Replace("\r\n", "\n").Replace(
                "    public static Pascal Get",
                "    [return: Quantity(\"pressure\")]\n    public static Pascal Get")));
    }

    [Test]
    public async Task DelegateReturnGetsAReturnTargetedAttribute()
    {
        const string source = """
                              using Magnitudo;

                              public delegate Pascal Reading();
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(QuantityAttribute, source, "QNT009");

        Assert.That(
            fixedSource.Replace("\r\n", "\n"),
            Is.EqualTo(source.Replace("\r\n", "\n").Replace(
                "public delegate Pascal",
                "[return: Quantity(\"pressure\")]\npublic delegate Pascal")));
    }

    [Test]
    public async Task ConversionOperatorReturnGetsAReturnTargetedAttribute()
    {
        const string source = """
                              using Magnitudo;

                              public readonly struct Wrapper
                              {
                                  public static implicit operator Pascal(Wrapper w) => default;
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(QuantityAttribute, source, "QNT009");

        Assert.That(
            fixedSource.Replace("\r\n", "\n"),
            Is.EqualTo(source.Replace("\r\n", "\n").Replace(
                "    public static implicit operator Pascal",
                "    [return: Quantity(\"pressure\")]\n    public static implicit operator Pascal")));
    }

    [Test]
    public async Task TaskOfAliasGetsAReturnTargetedAttribute()
    {
        const string source = """
                              using System.Threading.Tasks;
                              using Magnitudo;

                              public static class C
                              {
                                  public static Task<Pascal> Get() => default;
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(QuantityAttribute, source, "QNT009");

        Assert.That(
            fixedSource.Replace("\r\n", "\n"),
            Is.EqualTo(source.Replace("\r\n", "\n").Replace(
                "    public static Task<Pascal> Get",
                "    [return: Quantity(\"pressure\")]\n    public static Task<Pascal> Get")));
    }

    [Test]
    public async Task CollectionGetsAnElementQuantityAttribute()
    {
        const string source = """
                              using Magnitudo;

                              public static class C
                              {
                                  public static Metre[] Values;
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(QuantityAttribute, source, "QNT009");

        Assert.That(
            fixedSource.Replace("\r\n", "\n"),
            Is.EqualTo(source.Replace("\r\n", "\n").Replace(
                "    public static Metre[] Values;",
                "    [ElementQuantity(\"length\")]\n    public static Metre[] Values;")));
    }

    [Test]
    public async Task IndexerGetsAnAttribute()
    {
        const string source = """
                              using Magnitudo;

                              public sealed class C
                              {
                                  public Metre this[int index] => default;
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(QuantityAttribute, source, "QNT009");

        Assert.That(
            fixedSource.Replace("\r\n", "\n"),
            Is.EqualTo(source.Replace("\r\n", "\n").Replace(
                "    public Metre this",
                "    [Quantity(\"length\")]\n    public Metre this")));
    }

    [Test]
    public async Task RecordParameterGetsParameterAndPropertyLists()
    {
        const string source = """
                              public sealed record Op(Kelvin Temperature);
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(QuantityAttribute, source, "QNT009");

        Assert.That(
            fixedSource,
            Is.EqualTo(
                """
                public sealed record Op([Magnitudo.Quantity("temperature")] [property: Magnitudo.Quantity("temperature")] Kelvin Temperature);
                """));
    }

    [Test]
    public async Task RecordParameterWithQuantityGetsOnlyThePropertyList()
    {
        const string source = """
                              using Magnitudo;

                              public sealed record Op([Quantity("temperature")] Kelvin Temperature);
                              """;

        var titles = await CodeFixTestHelper.GetTitles(QuantityAttribute, source, "QNT009");
        var fixedSource = await CodeFixTestHelper.ApplyFix(QuantityAttribute, source, "QNT009");

        Assert.Multiple(() =>
        {
            Assert.That(titles, Is.EqualTo(new[] { "Add [property: Quantity(\"temperature\")]" }));
            Assert.That(
                fixedSource,
                Is.EqualTo(
                    source.Replace(
                        "([Quantity(\"temperature\")] Kelvin",
                        "([Quantity(\"temperature\")] [property: Quantity(\"temperature\")] Kelvin")));
        });
    }

    [Test]
    public async Task RecordParameterWithPropertyListGetsOnlyTheParameterList()
    {
        const string source = """
                              using Magnitudo;

                              public sealed record Op([property: Quantity("temperature")] Kelvin Temperature);
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(QuantityAttribute, source, "QNT009");

        Assert.That(
            fixedSource,
            Is.EqualTo(
                source.Replace(
                    "([property: Quantity(\"temperature\")] Kelvin",
                    "([property: Quantity(\"temperature\")] [Quantity(\"temperature\")] Kelvin")));
    }

    [Test]
    public async Task MemberWithAnInlineAttributeGetsTheNewOneInline()
    {
        const string source = """
                              using Magnitudo;

                              public static class C
                              {
                                  [System.Obsolete] public static Pascal G;
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(QuantityAttribute, source, "QNT009");

        Assert.That(
            fixedSource,
            Is.EqualTo(source.Replace(
                "    [System.Obsolete] public",
                "    [System.Obsolete] [Quantity(\"pressure\")] public")));
    }

    [Test]
    public async Task MemberWithSeveralInlineAttributesGetsTheNewOneAfterThem()
    {
        const string source = """
                              using Magnitudo;

                              public static class C
                              {
                                  [System.Obsolete] [System.CLSCompliant(true)] public static Pascal G;
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(QuantityAttribute, source, "QNT009");

        Assert.That(
            fixedSource,
            Is.EqualTo(source.Replace(
                "[System.CLSCompliant(true)] public",
                "[System.CLSCompliant(true)] [Quantity(\"pressure\")] public")));
    }

    [Test]
    public async Task MemberWithSeveralAttributeLinesGetsTheNewOneOnItsOwnLine()
    {
        const string source = """
                              using Magnitudo;

                              public static class C
                              {
                                  [System.Obsolete]
                                  [System.CLSCompliant(true)]
                                  public static Pascal G;
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(QuantityAttribute, source, "QNT009");

        Assert.That(
            fixedSource.Replace("\r\n", "\n"),
            Is.EqualTo(source.Replace("\r\n", "\n").Replace(
                "[System.CLSCompliant(true)]\n",
                "[System.CLSCompliant(true)]\n    [Quantity(\"pressure\")]\n")));
    }

    [Test]
    public async Task AttributeLineWithATrailingCommentKeepsTheNewAttributeOnItsOwnLine()
    {
        const string source = """
                              using Magnitudo;

                              public static class C
                              {
                                  [System.Obsolete] // old
                                  public static Pascal G;
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(QuantityAttribute, source, "QNT009");

        Assert.That(
            fixedSource.Replace("\r\n", "\n"),
            Is.EqualTo(source.Replace("\r\n", "\n").Replace(
                "// old\n",
                "// old\n    [Quantity(\"pressure\")]\n")));
    }

    [Test]
    public async Task MemberBesideABraceWithAnAttributeKeepsTheNewOneInline()
    {
        const string source = """
                              using Magnitudo;

                              public class C { [System.Obsolete] public Pascal G; }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(QuantityAttribute, source, "QNT009");

        Assert.That(
            fixedSource,
            Is.EqualTo(source.Replace(
                "[System.Obsolete] public",
                "[System.Obsolete] [Quantity(\"pressure\")] public")));
    }

    [Test]
    public async Task FixAllKeepsEachExistingAttributeLayout()
    {
        const string source = """
                              using Magnitudo;

                              public static class C
                              {
                                  [System.Obsolete] public static Pascal A;

                                  [System.Obsolete]
                                  public static Pascal B;

                                  [System.Obsolete]
                                  [System.CLSCompliant(true)]
                                  public static Pascal D;

                                  [System.Obsolete] // old
                                  public static Pascal E;
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFixAll(QuantityAttribute, source, "QNT009");

        Assert.That(
            fixedSource,
            Is.EqualTo(
                """
                using Magnitudo;

                public static class C
                {
                    [System.Obsolete] [Quantity("pressure")] public static Pascal A;

                    [System.Obsolete]
                    [Quantity("pressure")]
                    public static Pascal B;

                    [System.Obsolete]
                    [System.CLSCompliant(true)]
                    [Quantity("pressure")]
                    public static Pascal D;

                    [System.Obsolete] // old
                    [Quantity("pressure")]
                    public static Pascal E;
                }
                """));
    }

    [Test]
    public async Task FixAllOnARecordFixesEveryParameter()
    {
        const string source = """
                              using Magnitudo;

                              public sealed record Op(
                                  Kelvin Temperature,
                                  [Quantity("length")] Metre Reach,
                                  [Quantity("pressure")] [property: Quantity("pressure")] Pascal Pressure,
                                  Metre[] Path);
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFixAll(QuantityAttribute, source, "QNT009");

        Assert.That(
            fixedSource,
            Is.EqualTo(
                """
                using Magnitudo;

                public sealed record Op(
                    [Quantity("temperature")] [property: Quantity("temperature")] Kelvin Temperature,
                    [Quantity("length")] [property: Quantity("length")] Metre Reach,
                    [Quantity("pressure")] [property: Quantity("pressure")] Pascal Pressure,
                    [ElementQuantity("length")] [property: ElementQuantity("length")] Metre[] Path);
                """));
    }

    [Test]
    public async Task ShortRecordStaysOnOneLine()
    {
        const string source = """
                              using Magnitudo;

                              public record Segment(Metre Start, Metre End);
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(QuantityAttribute, source, "QNT009");

        Assert.That(
            fixedSource,
            Is.EqualTo(
                """
                using Magnitudo;

                public record Segment([Quantity("length")] [property: Quantity("length")] Metre Start, Metre End);
                """));
    }

    [Test]
    public async Task LongRecordFixPutsEachParameterOnItsOwnLine()
    {
        const string source = """
                              public record Segment(Metre Start, Metre End, Second Duration);
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(QuantityAttribute, source, "QNT009");

        Assert.That(
            fixedSource.Replace("\r\n", "\n"),
            Is.EqualTo(
                """
                public record Segment(
                    [Magnitudo.Quantity("length")] [property: Magnitudo.Quantity("length")] Metre Start,
                    Metre End,
                    Second Duration);
                """.Replace("\r\n", "\n")));
    }

    [Test]
    public async Task ReflowIndentsOneLevelBeyondTheDeclaration()
    {
        const string source = """
                              namespace N
                              {
                                  public record Segment(Metre Start, Metre End, Second Duration);
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(QuantityAttribute, source, "QNT009");

        Assert.That(
            fixedSource,
            Is.EqualTo(
                """
                namespace N
                {
                    public record Segment(
                        [Magnitudo.Quantity("length")] [property: Magnitudo.Quantity("length")] Metre Start,
                        Metre End,
                        Second Duration);
                }
                """));
    }

    [Test]
    public async Task ReflowKeepsTheLineEndingsAndTabsOfTheDocument()
    {
        const string source = "namespace N\r\n{\r\n\tpublic record Segment(Metre Start, Metre End, Second Duration);\r\n}";

        var fixedSource = await CodeFixTestHelper.ApplyFix(QuantityAttribute, source, "QNT009");

        Assert.That(
            fixedSource,
            Is.EqualTo(
                "namespace N\r\n{\r\n\tpublic record Segment(\r\n" +
                "\t\t[Magnitudo.Quantity(\"length\")] [property: Magnitudo.Quantity(\"length\")] Metre Start,\r\n" +
                "\t\tMetre End,\r\n\t\tSecond Duration);\r\n}"));
    }

    [Test]
    public async Task FixAllHonorsTheCancellationTokenOfTheContext()
    {
        const string source = """
                              using Magnitudo;

                              public record Segment(Metre Start, Metre End);
                              """;

        var completed = await CodeFixTestHelper.FixAllDocument(
            QuantityAttribute, source, "QNT009", "QNT009.AddAttribute", CancellationToken.None);

        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        Assert.That(completed, Is.Not.Null);
        Assert.CatchAsync<OperationCanceledException>(
            () => CodeFixTestHelper.FixAllDocument(
                QuantityAttribute, source, "QNT009", "QNT009.AddAttribute", cancellation.Token));
    }

    [Test]
    public async Task ReflowKeepsSpacesInAFileWithoutTabs()
    {
        const string source = "namespace N\n{\n  public record Segment(Metre Start, Metre End, Second Duration);\n}";

        var fixedSource = await CodeFixTestHelper.ApplyFix(QuantityAttribute, source, "QNT009");

        Assert.Multiple(() =>
        {
            Assert.That(fixedSource, Does.Not.Contain('\t'));
            Assert.That(
                fixedSource,
                Is.EqualTo(
                    "namespace N\n{\n  public record Segment(\n" +
                    "      [Magnitudo.Quantity(\"length\")] [property: Magnitudo.Quantity(\"length\")] Metre Start,\n" +
                    "      Metre End,\n      Second Duration);\n}"));
        });
    }

    [Test]
    public async Task ReflowUsesTabsWhenOnlyADistantLineIsTabIndented()
    {
        var filler = string.Concat(Enumerable.Repeat("// filler\n", 40));
        var source = "internal class A\n{\n\tinternal void M() { }\n}\n\n" + filler +
                     "public record Segment(Metre Start, Metre End, Second Duration);";

        var fixedSource = await CodeFixTestHelper.ApplyFix(QuantityAttribute, source, "QNT009");

        Assert.That(
            fixedSource,
            Does.EndWith(
                "public record Segment(\n" +
                "\t[Magnitudo.Quantity(\"length\")] [property: Magnitudo.Quantity(\"length\")] Metre Start,\n" +
                "\tMetre End,\n\tSecond Duration);"));
    }

    [Test]
    public async Task FixAllReflowsTwoRecordsWithOneIndentUnit()
    {
        const string source =
            "public record First(Metre Start, Metre End, Second Duration);\n" +
            "namespace N\n{\n" +
            "\tpublic record Second2(Metre Start, Metre End, Second Duration);\n" +
            "}";

        var fixedSource = await CodeFixTestHelper.ApplyFixAll(QuantityAttribute, source, "QNT009");

        const string start = "[Magnitudo.Quantity(\"length\")] [property: Magnitudo.Quantity(\"length\")] Metre Start,";
        const string end = "[Magnitudo.Quantity(\"length\")] [property: Magnitudo.Quantity(\"length\")] Metre End,";
        const string duration = "[Magnitudo.Quantity(\"time\")] [property: Magnitudo.Quantity(\"time\")] Second Duration);";
        Assert.That(
            fixedSource,
            Is.EqualTo(
                "public record First(\n" +
                $"\t{start}\n\t{end}\n\t{duration}\n" +
                "namespace N\n{\n" +
                "\tpublic record Second2(\n" +
                $"\t\t{start}\n\t\t{end}\n\t\t{duration}\n" +
                "}"));
    }

    [Test]
    public async Task FixAllReflowsTwoRecordsInASpaceFileWithFourSpaces()
    {
        const string source =
            "public record First(Metre Start, Metre End, Second Duration);\n" +
            "namespace N\n{\n" +
            "    public record Second2(Metre Start, Metre End, Second Duration);\n" +
            "}";

        var fixedSource = await CodeFixTestHelper.ApplyFixAll(QuantityAttribute, source, "QNT009");

        Assert.Multiple(() =>
        {
            Assert.That(fixedSource, Does.Not.Contain('\t'));
            Assert.That(fixedSource, Does.Contain("public record First(\n    [Magnitudo.Quantity"));
            Assert.That(fixedSource, Does.Contain("    public record Second2(\n        [Magnitudo.Quantity"));
        });
    }

    [TestCase("public const string S = @\"first\n\tsecond\";\n", TestName = "VerbatimString")]
    [TestCase("public const string S = \"\"\"\n\tsecond\n\t\"\"\";\n", TestName = "RawString")]
    public async Task TabAtTheStartOfAStringLiteralLineSwitchesTheFileToTabs(string literal)
    {
        var source = "public static class Text\n{\n    " + literal + "}\n\n" +
                     "public record Segment(Metre Start, Metre End, Second Duration);";

        var fixedSource = await CodeFixTestHelper.ApplyFix(QuantityAttribute, source, "QNT009");

        Assert.That(
            fixedSource,
            Does.EndWith(
                "public record Segment(\n" +
                "\t[Magnitudo.Quantity(\"length\")] [property: Magnitudo.Quantity(\"length\")] Metre Start,\n" +
                "\tMetre End,\n\tSecond Duration);"));
    }

    [Test]
    public async Task FixAllOnALongRecordReflowsOnceAndAddsEveryAttribute()
    {
        const string source = """
                              using Magnitudo;

                              public record Segment(Metre Start, Metre End, Second Duration);
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFixAll(QuantityAttribute, source, "QNT009");

        Assert.That(
            fixedSource,
            Is.EqualTo(
                """
                using Magnitudo;

                public record Segment(
                    [Quantity("length")] [property: Quantity("length")] Metre Start,
                    [Quantity("length")] [property: Quantity("length")] Metre End,
                    [Quantity("time")] [property: Quantity("time")] Second Duration);
                """));
    }

    [Test]
    public async Task FixAllAcrossRecordsAndMethodsFixesEachDeclaration()
    {
        const string source = """
                              using Magnitudo;

                              public record Segment(Metre Start, Metre End, Second Duration);

                              public record Mark(Kelvin Temperature);

                              public record Pair(Metre A, Second B);

                              public static class C
                              {
                                  public static Metre Scale(Metre length, Second time) => length;
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFixAll(QuantityAttribute, source, "QNT009");

        Assert.That(
            fixedSource,
            Is.EqualTo(
                """
                using Magnitudo;

                public record Segment(
                    [Quantity("length")] [property: Quantity("length")] Metre Start,
                    [Quantity("length")] [property: Quantity("length")] Metre End,
                    [Quantity("time")] [property: Quantity("time")] Second Duration);

                public record Mark([Quantity("temperature")] [property: Quantity("temperature")] Kelvin Temperature);

                public record Pair(
                    [Quantity("length")] [property: Quantity("length")] Metre A,
                    [Quantity("time")] [property: Quantity("time")] Second B);

                public static class C
                {
                    [return: Quantity("length")]
                    public static Metre Scale([Quantity("length")] Metre length, [Quantity("time")] Second time) => length;
                }
                """));
    }

    [Test]
    public async Task MultilineRecordListKeepsItsLayout()
    {
        const string source = """
                              using Magnitudo;

                              public record Segment(Metre Start,
                                                    Metre End, Second Duration);
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFixAll(QuantityAttribute, source, "QNT009");

        Assert.That(
            fixedSource,
            Is.EqualTo(
                """
                using Magnitudo;

                public record Segment([Quantity("length")] [property: Quantity("length")] Metre Start,
                                      [Quantity("length")] [property: Quantity("length")] Metre End, [Quantity("time")] [property: Quantity("time")] Second Duration);
                """));
    }

    [Test]
    public async Task FixAllInAProjectReflowsTheRecord()
    {
        const string source = """
                              using Magnitudo;

                              public record Segment(Metre Start, Metre End, Second Duration);
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFixAll(
            QuantityAttribute, source, "QNT009", "QNT009.AddAttribute", FixAllScope.Project);

        Assert.That(fixedSource, Does.Contain("    [Quantity(\"time\")] [property: Quantity(\"time\")] Second Duration);"));
    }

    [Test]
    public async Task FixAllChangesEveryDeclaredTypeOfAnAlias()
    {
        const string source = """
                              internal sealed class C
                              {
                                  private float _field = Get();

                                  internal float Prop { get; } = Get();

                                  private static Pascal Get() => default;

                                  internal void M(Pascal pressure)
                                  {
                                      float a = pressure;
                                      float b = pressure;
                                      float d;
                                      d = pressure;
                                      d = Get();
                                  }
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFixAll(DeclaredType, source, "QNT002", "QNT002.ChangeType.Pascal");

        Assert.That(
            fixedSource,
            Is.EqualTo(
                source
                    .Replace("float _field", "Pascal _field")
                    .Replace("float Prop", "Pascal Prop")
                    .Replace("float a", "Pascal a")
                    .Replace("float b", "Pascal b")
                    .Replace("float d", "Pascal d")));
    }

    [Test]
    public async Task FixAllChangesEveryReturnType()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static float Choose(Pascal a, Pascal b, bool flag)
                                  {
                                      if (flag)
                                          return a;

                                      return b;
                                  }

                                  internal static float? Get(Pascal pressure) => pressure;

                                  internal static float Outer(Pascal pressure)
                                  {
                                      float Local() => pressure;
                                      return Local();
                                  }

                                  internal static float Value { get; }
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFixAll(DeclaredType, source, "QNT004", "QNT004.ChangeType.Pascal");

        Assert.That(
            fixedSource,
            Is.EqualTo(
                source
                    .Replace("float Choose", "Pascal Choose")
                    .Replace("float? Get", "Pascal? Get")
                    .Replace("float Local", "Pascal Local")));
    }

    [Test]
    public async Task FixAllCastsEveryUnannotatedArgument()
    {
        const string source = """
                              internal static class C
                              {
                                  internal static void Set(Pascal value) { }

                                  internal static void Both(Pascal first, Pascal second) { }

                                  internal static float Id(float value) => value;

                                  internal static void M(float raw, float other)
                                  {
                                      Set(raw);
                                      Set(raw + other);
                                      Both(raw, -other);
                                      Set(Id(raw));
                                      Set(Id(raw + other));
                                  }
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFixAll(ArgumentCast, source, "QNT003", "QNT003.Cast.Pascal");

        Assert.That(
            fixedSource,
            Is.EqualTo(
                """
                internal static class C
                {
                    internal static void Set(Pascal value) { }

                    internal static void Both(Pascal first, Pascal second) { }

                    internal static float Id(float value) => value;

                    internal static void M(float raw, float other)
                    {
                        Set((Pascal)raw);
                        Set((Pascal)(raw + other));
                        Both((Pascal)raw, (Pascal)(-other));
                        Set((Pascal)Id(raw));
                        Set((Pascal)Id(raw + other));
                    }
                }
                """));
    }

    [Test]
    public async Task RecordParameterKeepsTheSpaceAfterALeadingBlockComment()
    {
        const string source = """
                              using Magnitudo;

                              public record Segment(/* start */ Metre StartPositionAlongTheRoad, Metre EndPositionAlongTheRoad, Second Duration);
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFixAll(QuantityAttribute, source, "QNT009");

        Assert.That(
            fixedSource,
            Does.Contain("/* start */ [Quantity(\"length\")] [property: Quantity(\"length\")] Metre StartPositionAlongTheRoad,"));
    }

    [Test]
    public async Task MemberOnTheLineOfABraceGetsAnInlineAttribute()
    {
        const string source = "public class C { public Pascal P; }";

        var fixedSource = await CodeFixTestHelper.ApplyFix(QuantityAttribute, source, "QNT009");

        Assert.That(fixedSource, Is.EqualTo("public class C { [Magnitudo.Quantity(\"pressure\")] public Pascal P; }"));
    }

    [Test]
    public async Task MemberAfterABlockCommentOnItsLineGetsAnInlineAttribute()
    {
        const string source = """
                              public class C
                              {
                                  /* c */ public Pascal P;
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(QuantityAttribute, source, "QNT009");

        Assert.That(fixedSource, Does.Contain("    /* c */ [Magnitudo.Quantity(\"pressure\")] public Pascal P;"));
    }

    [Test]
    public async Task FixAllOverManyDiagnosticsFixesEveryDeclaration()
    {
        const int count = 60;
        var methods = string.Join("\n", Enumerable.Range(0, count).Select(i => $"    public static Pascal M{i}(Metre a{i}) => default;"));
        var source = "public static class C\n{\n" + methods + "\n}";
        var expected = "public static class C\n{\n" + string.Join(
            "\n",
            Enumerable.Range(0, count).Select(
                i => $"    [return: Magnitudo.Quantity(\"pressure\")]\n    public static Pascal M{i}([Magnitudo.Quantity(\"length\")] Metre a{i}) => default;")) +
            "\n}";

        var fixedSource = await CodeFixTestHelper.ApplyFixAll(QuantityAttribute, source, "QNT009");

        Assert.That(fixedSource.Replace("\r\n", "\n"), Is.EqualTo(expected.Replace("\r\n", "\n")));
    }

    [Test]
    public async Task OperatorReturnTypeChangesNotTheOuterMethod()
    {
        const string source = """
                              internal struct S
                              {
                                  internal static float operator +(S a, Pascal pressure)
                                  {
                                      return pressure;
                                  }
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(DeclaredType, source, "QNT004");

        Assert.That(fixedSource, Is.EqualTo(source.Replace("float operator", "Pascal operator")));
    }

    [Test]
    public async Task ConversionOperatorReturnTypeChanges()
    {
        const string source = """
                              internal struct S
                              {
                                  internal Pascal Pressure;

                                  public static implicit operator float(S value)
                                  {
                                      return value.Pressure;
                                  }
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(DeclaredType, source, "QNT004");

        Assert.That(fixedSource, Is.EqualTo(source.Replace("operator float", "operator Pascal")));
    }

    [Test]
    public async Task PropertyAccessorReturnChangesThePropertyType()
    {
        const string source = """
                              internal class C
                              {
                                  internal Pascal Source;

                                  internal float P
                                  {
                                      get { return Source; }
                                  }
                              }
                              """;

        var fixedSource = await CodeFixTestHelper.ApplyFix(DeclaredType, source, "QNT004");

        Assert.That(fixedSource, Is.EqualTo(source.Replace("float P", "Pascal P")));
    }
}
