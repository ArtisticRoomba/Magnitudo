using Microsoft.CodeAnalysis;

namespace Magnitudo.Analyzers.Tests;

[TestFixture]
public sealed class ShadowProjectionTests
{
    private const string Catalog = """
                                   length | Metre | global::System.Single | length=1
                                   time | Second | global::System.Single | time=1
                                   """;

    private const string Source = """
                                  using System;
                                  using System.Collections;
                                  using System.Collections.Generic;
                                  public class G<T> { }
                                  public class K<A, B> : G<B> { }
                                  public class Bag<TA, TB> : IEnumerable<TA>
                                  {
                                      public IEnumerator<TA> GetEnumerator() => throw new NotImplementedException();
                                      IEnumerator IEnumerable.GetEnumerator() => throw new NotImplementedException();
                                  }
                                  public class Node<T> : IEnumerable<Node<T>>
                                  {
                                      public IEnumerator<Node<T>> GetEnumerator() => throw new NotImplementedException();
                                      IEnumerator IEnumerable.GetEnumerator() => throw new NotImplementedException();
                                  }
                                  public class Box<T> { public T Item = default!; }
                                  public class C
                                  {
                                      public K<int, Metre> Kay;
                                      public Bag<Metre, Second> Bag;
                                      public List<Metre> List;
                                      public Metre[] Array;
                                      public Node<Metre> Node;
                                      public Box<Metre> Box;
                                      public Dictionary<int, Metre> Dictionary;
                                      public KeyValuePair<int, Metre> Pair;
                                  }
                                  """;

    private static (DimensionalAnalysisAnalyzer.QuantityAnalysis Analysis, Compilation Compilation) Create()
    {
        var compilation = DimensionalAnalysisAnalyzerTests.GenerateAliases(
            DimensionalAnalysisAnalyzerTests.CreateCompilation(Source), Catalog, out _);

        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.That(errors, Is.Empty, string.Join(Environment.NewLine, errors));

        var analysis = new DimensionalAnalysisAnalyzer.QuantityAnalysis(
            compilation,
            UnitCatalog.Parse(
                [new DimensionalAnalysisAnalyzerTests.InMemoryAdditionalText("Test.magnitudo", Catalog)],
                CancellationToken.None));

        return (analysis, compilation);
    }

    private static INamedTypeSymbol Type(Compilation compilation, string name)
    {
        return compilation.GetTypeByMetadataName(name)!;
    }

    private static string Project(string field, string definitionName)
    {
        var (analysis, compilation) = Create();
        var member = Type(compilation, "C").GetMembers(field).Single();
        var shadow = analysis.GetSyntaxShadow(member);
        var definition = Type(compilation, definitionName);
        return analysis.AsDefinition(shadow, definition).ToString();
    }

    [Test]
    public void AlignsThroughABaseType()
    {
        Assert.That(Project("Kay", "G`1"), Is.EqualTo("G<length>"));
    }

    [Test]
    public void AlignsThroughAnInterfaceThatSkipsAParameter()
    {
        Assert.That(Project("Bag", "System.Collections.Generic.IEnumerable`1"), Is.EqualTo("IEnumerable<length>"));
    }

    [Test]
    public void AlignsAListToItsInterface()
    {
        Assert.That(Project("List", "System.Collections.Generic.IEnumerable`1"), Is.EqualTo("IEnumerable<length>"));
    }

    [Test]
    public void AlignsAnArrayToAReadOnlySpan()
    {
        Assert.That(Project("Array", "System.ReadOnlySpan`1"), Is.EqualTo("ReadOnlySpan<length>"));
    }

    [Test]
    public void RecursiveInterfaceTerminates()
    {
        Assert.That(Project("Node", "System.Collections.Generic.IEnumerable`1"), Is.EqualTo("IEnumerable<Node<length>>"));
    }

    [Test]
    public void UnrelatedDefinitionIsOpaque()
    {
        Assert.That(Project("Box", "System.Collections.Generic.IEnumerable`1"), Is.EqualTo("?"));
    }

    [Test]
    public void ProjectsAFieldOfAGenericType()
    {
        var (analysis, compilation) = Create();
        var receiver = analysis.GetSyntaxShadow(Type(compilation, "C").GetMembers("Box").Single());
        var item = Type(compilation, "Box`1").GetMembers("Item").Single();
        Assert.That(analysis.MemberShadow(receiver, item).ToString(), Is.EqualTo("length"));
    }

    [Test]
    public void ProjectsADictionaryIndexer()
    {
        var (analysis, compilation) = Create();
        var receiver = analysis.GetSyntaxShadow(Type(compilation, "C").GetMembers("Dictionary").Single());
        var indexer = Type(compilation, "System.Collections.Generic.Dictionary`2")
            .GetMembers().OfType<IPropertySymbol>().Single(p => p.IsIndexer);

        Assert.That(analysis.MemberShadow(receiver, indexer).ToString(), Is.EqualTo("length"));
    }

    [Test]
    public void ProjectsAKeyValuePairProperty()
    {
        var (analysis, compilation) = Create();
        var receiver = analysis.GetSyntaxShadow(Type(compilation, "C").GetMembers("Pair").Single());
        var value = Type(compilation, "System.Collections.Generic.KeyValuePair`2").GetMembers("Value").Single();
        Assert.That(analysis.MemberShadow(receiver, value).ToString(), Is.EqualTo("length"));
    }

    [Test]
    public void ProjectsAMemberDeclaredOnABaseType()
    {
        var (analysis, compilation) = Create();
        var receiver = analysis.GetSyntaxShadow(Type(compilation, "C").GetMembers("Kay").Single());
        var parameter = Type(compilation, "G`1").TypeParameters.Single();
        Assert.That(analysis.TypeArgument(receiver, parameter).ToString(), Is.EqualTo("length"));
    }
}
