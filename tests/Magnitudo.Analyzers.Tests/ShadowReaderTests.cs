using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Magnitudo.Analyzers.Tests;

[TestFixture]
public sealed class ShadowReaderTests
{
    private const string Catalog = """
                                   length | Metre | global::System.Single | length=1
                                   time | Second | global::System.Single | time=1
                                   pressure | Pascal | global::System.Single | mass=1,length=-1,time=-2
                                   """;

    private static string Describe(string members, string memberName = "F", string prefix = "")
    {
        var source = $$"""
                       using System;
                       using System.Collections.Generic;
                       using System.Numerics;
                       {{prefix}}
                       public class Outer<T>
                       {
                           public class Inner<U> { }
                       }
                       public class C
                       {
                           {{members}}
                       }
                       """;

        var compilation = DimensionalAnalysisAnalyzerTests.GenerateAliases(
            DimensionalAnalysisAnalyzerTests.CreateCompilation(source), Catalog, out _);

        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.That(errors, Is.Empty, string.Join(Environment.NewLine, errors));

        var analysis = new DimensionalAnalysisAnalyzer.QuantityAnalysis(
            compilation,
            UnitCatalog.Parse(
                [new DimensionalAnalysisAnalyzerTests.InMemoryAdditionalText("Test.magnitudo", Catalog)],
                CancellationToken.None));

        var type = compilation.GetTypeByMetadataName("C")!;
        var member = type.GetMembers(memberName).Single();
        return analysis.DescribeDeclaredShadow(member);
    }

    private static string DescribeField(string type, string prefix = "")
    {
        return Describe($"public {type} F;", "F", prefix);
    }

    [Test]
    public void ReadsNestedGenericAndTuple()
    {
        Assert.That(DescribeField("Func<Metre, (Second, float[])>"), Is.EqualTo("Func<length, (time, plain[])>"));
    }

    [Test]
    public void ReadsDictionary()
    {
        Assert.That(DescribeField("Dictionary<int, Metre>"), Is.EqualTo("Dictionary<plain, length>"));
    }

    [Test]
    public void NullableIsTransparent()
    {
        Assert.That(DescribeField("Metre?[]"), Is.EqualTo("length[]"));
        Assert.That(DescribeField("Metre?"), Is.EqualTo("length"));
    }

    [Test]
    public void ReadsJaggedAndMultiDimensionalArrays()
    {
        Assert.That(DescribeField("Metre[][]"), Is.EqualTo("length[][]"));
        Assert.That(DescribeField("Metre[,]"), Is.EqualTo("length[,]"));
        Assert.That(DescribeField("Metre[][,]"), Is.EqualTo("length[,][]"));
    }

    [Test]
    public void LaneVectorIsALeaf()
    {
        Assert.That(DescribeField("Vector<Pascal>[]"), Is.EqualTo("length^-1 mass^1 time^-2[]"));
    }

    [Test]
    public void TupleWithRestNestsTheEighthElement()
    {
        Assert.That(
            DescribeField("(Metre, Metre, Metre, Metre, Metre, Metre, Metre, Second)"),
            Is.EqualTo(
                "(length, length, length, length, length, length, length, time)"));
    }

    [Test]
    public void ContainingTypeArgumentsComeFirst()
    {
        Assert.That(DescribeField("Outer<Second>.Inner<Metre>"), Is.EqualTo("Inner<time, length>"));
    }

    [Test]
    public void ReturnTypeThroughRefReadonly()
    {
        const string members = "public static Metre value; public ref readonly Metre F() => ref value;";
        Assert.That(Describe(members), Is.EqualTo("length"));
    }

    [Test]
    public void TypeParameterInGenericClass()
    {
        var source = """
                     using System.Collections.Generic;
                     public class G<T> { public List<T> F; }
                     """;

        var compilation = DimensionalAnalysisAnalyzerTests.GenerateAliases(
            DimensionalAnalysisAnalyzerTests.CreateCompilation(source), Catalog, out _);

        var analysis = new DimensionalAnalysisAnalyzer.QuantityAnalysis(
            compilation,
            UnitCatalog.Parse(
                [new DimensionalAnalysisAnalyzerTests.InMemoryAdditionalText("Test.magnitudo", Catalog)],
                CancellationToken.None));

        var field = compilation.GetTypeByMetadataName("G`1")!.GetMembers("F").Single();
        Assert.That(analysis.DescribeDeclaredShadow(field), Is.EqualTo("List<T>"));
    }

    [Test]
    public void ReadsTupleAlias()
    {
        Assert.That(DescribeField("Pair", "using Pair = (float, float[]);"), Is.EqualTo("(plain, plain[])"));
    }
}
