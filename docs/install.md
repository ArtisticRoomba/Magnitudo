# Getting started

This page gives the steps from a project without Magnitudo to its first build error.

## Add the packages

```xml
<ItemGroup>
    <PackageReference Include="Magnitudo" Version="0.5.0-beta.1"/>
    <PackageReference Include="Magnitudo.Analyzers" Version="0.5.0-beta.1" PrivateAssets="all"/>
</ItemGroup>
```

`Magnitudo` contains the `[Quantity]` and `[ElementQuantity]` attributes. Your compiled code refers to them, so it is a
usual dependency. `Magnitudo.Analyzers` contains the generator, the analyzer, and the code fixes. It runs only in the
compiler, so `PrivateAssets="all"` keeps it out of the dependency graph of your consumers.

The two packages always have the same version, so use the same version for the two packages.

## Requirements

The target frameworks of the `Magnitudo` package are `netstandard2.0` and `net10.0`, so the package operates on .NET
Framework 4.6.1 and later.

The generated aliases are `global using` directives, and these directives are available only in C# 10 or later. The
default language version of a project with a .NET Framework or `netstandard` target is C# 7.3, so set the language
version:

```xml
<PropertyGroup>
    <LangVersion>10</LangVersion>
</PropertyGroup>
```

For the analyzer, a compiler with Roslyn 4.0 or later is necessary. Use one of these tools or a later release:

| Tool | Minimum version |
| --- | --- |
| .NET SDK | 6.0 |
| Visual Studio | 2022 17.0 |

A compiler with a Roslyn version before 4.0 gives warning CS8032 and does not run the analyzer. The generator then
makes no aliases, so each alias in your code is an unknown type.

## Write a catalog

Make a file with the `.magnitudo` extension. Then give the file to the compiler:

```xml
<ItemGroup>
    <AdditionalFiles Include="MyProject.magnitudo"/>
</ItemGroup>
```

```text
length         | Metre               | global::System.Single | length=1
amount         | Mole                | global::System.Single | amount=1
temperature    | Kelvin              | global::System.Single | temperature=1
pressure       | Pascal              | global::System.Single | mass=1,length=-1,time=-2
gasCoefficient | PascalPerMoleKelvin | global::System.Single | mass=1,length=-1,time=-2,amount=-1,temperature=-1
```

Each line is a quantity: a stable ID, the alias name, the storage type, and the dimension. The dimension is a list of
exponents or an expression of other quantities, such as `force / area`. The [catalog format](catalog.md) page gives
all the fields.

### Start from the SI catalog

The package contains the SI quantities, so a project can use them as its base and derived lines. Set this
property to get the aliases `Metre`, `Second`, `Pascal`, `Newton`, and the remaining SI aliases:

```xml
<PropertyGroup>
    <MagnitudoIncludeSICatalog>true</MagnitudoIncludeSICatalog>
</PropertyGroup>
```

Do not declare those aliases again in your own catalog. Your catalog can add lines that refer to SI IDs, as in
`wavenumber | Wavenumber | float | 1 / length`. The [SI catalog](catalog.md#si-catalog) section shows what the SI
catalog contains.

## Use the aliases

The generator emits one `global using` for each line, so `Metre`, `Kelvin`, `Pascal`, and the other aliases are types
in all files:

```csharp
internal static Pascal IdealGasPressure(Mole amount, Kelvin temperature, PascalPerMoleKelvin coefficient)
{
    return amount * temperature * coefficient;
}
```

This code compiles because the product of the three factors has the dimension of a pressure. If you change one `*` to
`+`, the build gives error [QNT001](diagnostics.md#qnt001).

## Annotate public API

Aliases are not in compiled metadata, so a different assembly that calls a `Pascal` method gets a plain `float`. Put the
quantity in an attribute on each public declaration that other assemblies call:

```csharp
[return: Quantity("pressure")]
public static float Pressure([Quantity("amount")] float amount, [Quantity("temperature")] float temperature) { ... }

public static void Fill([ElementQuantity("length")] float[] heights) { ... }
```

In one assembly, the alias is sufficient.

## Migrate existing code

A large codebase usually has errors on the first build. Thus, decrease the severity of the rule that gives the most
errors while you add annotations:

```ini
[*.cs]
dotnet_diagnostic.QNT003.severity = warning
```

Plain `float` code compiles without errors until you use it with a quantity. If you give it to a quantity parameter,
the result is [QNT003](diagnostics.md#qnt003). If you write a quantity to it, the result is
[QNT002](diagnostics.md#qnt002), and this includes `total +=
pressure`. Start at storage boundaries such as fields, arrays, and public methods. Then continue to the code in
these boundaries. [How Magnitudo works](how-it-works.md) shows which positions accept unannotated values.
