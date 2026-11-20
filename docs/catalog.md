# The catalog format

A catalog lists the quantities a project uses and the external units it converts to and from. The generator reads every
`.magnitudo` file passed as an `AdditionalFiles` item and merges them into one catalog. Without a valid quantity line,
the generator emits nothing and the analyzer reports nothing.

```xml
<ItemGroup>
    <AdditionalFiles Include="MyProject.magnitudo"/>
</ItemGroup>
```

Lines are pipe-separated. Lines that start with `#` and blank lines are ignored.

## Quantity lines

```text
stableId | Alias | global::System.Single | baseDimension=exponent,... | options
```

| Field | Rule |
| --- | --- |
| `stableId` | An identifier. `[Quantity("...")]` refers to the quantity by this name. |
| `Alias` | An identifier, unique across the catalog, and not a C# keyword. Code uses it as a type name. |
| Storage type | A type name. The generator maps it to a `global using` target and does not check that the type exists. Native integers are rejected. |
| Dimensions | Comma-separated `name=exponent` pairs with integer exponents, or an expression over other quantity IDs (see [Derived lines](#derived-lines)). `1` or an empty field means dimensionless. |
| Options | Optional. A comma-separated list of `kind=name` and `affine`. See [Kinds and absolute quantities](#kinds-and-absolute-quantities). |

An identifier starts with a letter or `_` and continues with letters, digits, or `_`. The parser drops zero exponents,
so `length=1,time=0` equals `length=1`.

```text
# Base quantities
length      | Metre          | global::System.Single | length=1
time        | Second         | global::System.Single | time=1
mass        | Kilogram       | global::System.Single | mass=1
temperature | Kelvin         | global::System.Single | temperature=1

# Derived
velocity    | MetrePerSecond | global::System.Single | length=1,time=-1
pressure    | Pascal         | global::System.Single | mass=1,length=-1,time=-2

# Same dimension, double storage
temperature64 | Kelvin64     | global::System.Double | temperature=1

# Dimensionless
ratio       | Ratio          | global::System.Single | 1
```

The generator writes one line per quantity to `Magnitudo.QuantityAliases.g.cs`:

```csharp
global using Kelvin = global::System.Single;
global using Kelvin64 = global::System.Double;
```

Keywords such as `float`, `string`, and `object` become their `global::System` types, and `float?` becomes
`global::System.Nullable<global::System.Single>`. Before C# 12 a `using` alias cannot name a keyword or `T?`, so the
mapping keeps the aliases valid on C# 10 and 11. An alias cannot carry a nullable annotation, so `string?` becomes
`global::System.String`. Any other name passes through unchanged, and a nullable form of it needs C# 12.

The generator rejects `nint`, `nuint`, `System.IntPtr`, and `System.UIntPtr` as storage types, with or without `?`.
`global using X = nint;` does not compile on Roslyn 4.0, the minimum version. Use `long` or `int` instead.

An alias name that is a C# keyword is also rejected. That covers reserved words such as `class` and the contextual
names `var`, `dynamic`, `nint`, `nuint`, and `_`. An alias named `var` would change the meaning of `var x = 1;`.

Two aliases with the same exponents are compatible, so `Kelvin` and `Kelvin64` mix freely. The analyzer does not check
the narrowing from `double` to `float`. The C# compiler handles that as usual.

## Derived lines

Writing `mass=1,length=-1,time=-2` for every derived quantity is tedious and easy to get wrong. A dimensions field can
instead name other quantities and combine them. Pressure is force per area, so the line says so:

```text
length   | Metre       | float | length=1
time     | Second      | float | time=1
mass     | Kilogram    | float | mass=1
area     | SquareMetre | float | length^2
force    | Newton      | float | mass * length / time^2
pressure | Pascal      | float | force / area
```

The parser picks the form from the field. A field with `=` is a list of pairs. An empty field or `1` is dimensionless.
Anything else is an expression, so a bare `length` is a reference to the quantity with ID `length`.

An expression is one or more terms joined by `*` and `/`. Both operators are left-associative, so `a / b * c` is
`(a / b) * c`. A term is one of these:

- A quantity ID, such as `force`.
- The number `1`, as in `1 / time`.
- An expression in parentheses.

Any term can end with `^` and a signed integer, as in `length^2`, `time^-1`, or `(length / time)^2`. The power binds
tighter than `*` and `/`. Whitespace is allowed anywhere between tokens.

The parser resolves references after it reads every `.magnitudo` file. A line can reference a quantity that a later
line or another file declares. The result is the same dimension as the pair form, so the generated aliases and the
analysis do not change.

A derived line takes only the dimension of the quantities it references. It does not take their `kind` or `affine`
option. Declare those on the derived line, in the fifth field:

```text
energy | Joule       | float | force * length | kind=energy
torque | NewtonMetre | float | force * length | kind=torque
```

A derived line that fails is skipped, like any other invalid line. Unknown IDs, cycles, syntax errors, and exponents
outside the range of an integer report [QNT000](diagnostics.md#qnt000) on the line. A line that references a skipped
line is skipped too, with its own error that names the missing ID. [Catalog errors](#catalog-errors) lists the messages.

## Kinds and absolute quantities

Dimensions alone cannot tell torque from energy, because both are $M\,L^2\,T^{-2}$. They also cannot tell a
temperature of 300 K from a temperature difference of 300 K. Two options on the fifth field of a quantity line add that
meaning. Both are opt-in. A line without options behaves as before.

```text
energy      | Joule       | global::System.Single | mass=1,length=2,time=-2 | kind=energy
torque      | NewtonMetre | global::System.Single | mass=1,length=2,time=-2 | kind=torque
temperature | Kelvin      | global::System.Single | temperature=1           | affine
```

The analyzer takes the options from the alias, from `[Quantity("id")]`, and from `[ElementQuantity("id")]`. Generated
conversion methods use `[Quantity("id")]`, so `FromCelsius` returns an absolute temperature without extra work.

### Kinds

`kind=name` labels a quantity. Name is an identifier, and a line can have it once. Two quantities are compatible when
their dimensions are equal and their kinds do not conflict. Kinds conflict only when both quantities have a kind and
the names differ.

```csharp
Joule e = someTorque;                // QNT002: (torque) does not match (energy)
NewtonMetre t = force * distance;    // passes
```

A value with no kind is compatible with every kind, so `force * distance` can be a torque or an energy. Most values
have no kind, because a product or a quotient drops it. These operations keep it:

- Unary `+` and `-`, casts to `float`, `double`, or a non-alias type, and parentheses. A cast to an alias takes the
  alias's kind.
- `Abs`, `Min`, `Max`, `Clamp`, and the other helpers that return one of their arguments.
- `+` and `-` of two values with the same kind.
- A product or quotient with a literal or a dimensionless value that has no kind, so `2f * torque` is a torque.
- A conditional or switch expression whose branches have the same kind.

A sum of values with different kinds, such as `torque + energy`, is [QNT001](diagnostics.md#qnt001).

### Absolute quantities

`affine` marks a quantity as an absolute value, a point on a scale. A temperature of 20 degrees Celsius is a point.
A rise of 20 degrees is a difference. The two have the same dimension, but you can add a difference to a point and
you cannot add two points. The option has no effect on assignment, arguments, and return values. It changes only `+`
and `-`.

| Expression | Result |
| --- | --- |
| absolute + absolute | [QNT001](diagnostics.md#qnt001) |
| absolute - absolute | A difference: the same dimension, not absolute, no kind |
| absolute + difference, absolute - difference, difference + absolute | Absolute, with the kind of the absolute side |
| difference - absolute | [QNT001](diagnostics.md#qnt001) |
| `==`, `<`, and the other comparisons | Allowed |

A literal takes the other side, so `t + 1f` and `t - 1f` are absolute. `Max`, `Min`, `Clamp`, `Abs`, and `Lerp` keep
the flag when every known argument is absolute. `FusedMultiplyAdd(a, b, c)` follows the sum rules with `a * b` as the
other summand. Every other operation drops the flag, including products, quotients, and the remaining math functions.
`Kelvin t = p * v / (n * r);` passes.

A difference needs a declared type to be useful. Add a second line with the same dimension and no `affine` option, such
as `temperatureDelta | KelvinDelta | ... | temperature=1`. Both aliases are compatible, because the flag does not affect
assignment.

The mean of two absolute temperatures is a sum of two points, so `(a + b) / 2f` is QNT001. Write the midpoint as an
offset from one of them:

```csharp
Kelvin mean = a + (b - a) / 2f;
```

The message marks the quantities. A kind appears after the exponents, as in `length^2 mass^1 time^-2 (torque)`. An
absolute quantity appears as `temperature (absolute)`, or `temperature (absolute, thermal)` with a kind.

The alias list after a quantity names the aliases with the same dimension and kind. A value without a kind matches the
aliases without a kind. If the dimension has none, it lists the aliases of every kind. The list follows catalog order.
So `'length^2 mass^1 time^-2 (torque)' (NewtonMetre)` is a torque, and a kindless product of the same dimension prints
`(Joule, NewtonMetre)`.

## Conversion lines

A conversion relates an external unit to the canonical quantity. A conversion can name an `affine` quantity. Use conversions at the edge of a program: sensor
input, user input, and printed output. Work in canonical units everywhere else.

```text
convert | stableId | ExternalUnitName | global::System.Single | scale | offset
```

| Field | Rule |
| --- | --- |
| `stableId` | The ID of an existing quantity line. |
| `ExternalUnitName` | An identifier, unique across all conversions in the catalog. |
| Storage type | The type of the external value: `float`, `double`, `decimal`, or the `System` form of one. |
| `scale` | A finite, nonzero number, parsed with the invariant culture. It must stay nonzero and in range after conversion to the storage type. |
| `offset` | A finite number that is in range for the storage type. |

The canonical value $c$ relates to the external value $x$ by $c = x \cdot s + b$, where $s$ is `scale` and $b$ is
`offset`. The generator emits both directions as `From<Unit>` and `To<Unit>` methods:

```text
temperature | Kelvin | global::System.Single | temperature=1
convert | temperature | Celsius | global::System.Single | 1 | 273.15
```

```csharp
[return: global::Magnitudo.QuantityAttribute("temperature")]
public static global::System.Single FromCelsius(global::System.Single value) => value * 1.0f + 273.15f;

public static global::System.Single ToCelsius(
    [global::Magnitudo.QuantityAttribute("temperature")] global::System.Single value) => (value - 273.15f) / 1.0f;
```

By default the methods live in `internal static class Magnitudo.Generated.UnitConversions`. The class is internal
because every project that uses the catalog generates its own copy. A public copy would clash with the one in a
referenced project (CS0436). An internal copy still clashes when a library grants `InternalsVisibleTo` to another
project that uses the catalog.

### Putting conversions in your own class

Mark a class with `[UnitConversions]` to receive the methods instead. Use it to expose conversions from a library or
to avoid the `InternalsVisibleTo` clash.

```csharp
namespace Numos.Units;

[Magnitudo.UnitConversions]
public static partial class Temperatures { }
```

`Temperatures.FromCelsius(20f)` now exists, with the quantity attributes shown above and XML docs on each method.

- The class must be `static partial`, non-generic, and not nested. Otherwise the generator reports
  [QNT005](diagnostics.md#qnt005) and skips the class.
- The generated part has no accessibility modifier, so the modifier on your declaration applies. Without one the class
  is internal.
- The generator skips the default class once any class has the attribute.
- Each marked class receives every conversion in the catalog.

The attributes let the analyzer check both sides. `FromCelsius(20f)` is a temperature, and `ToCelsius(pressure)` is
[QNT003](diagnostics.md#qnt003). The project needs the `Magnitudo` package for the attribute type.

Conversions need floating-point storage because the generated expression multiplies by a fractional literal. With `int`
storage that expression fails with CS0266. Number literals get an `f` suffix for `float`, `m` for `decimal`, and `d` for
`double`.

A zero scale is invalid because `To<Unit>` divides by it. The parser checks the scale after it converts the number to
the storage type. `1e-50` becomes `0f` in `float`, so the parser rejects it. It also rejects a value outside the range
of the type, such as `1e30` for `decimal`.

## Unit constants

Some math needs a plain number, such as the log of a pressure. A unit constant turns a quantity into that number on
purpose. Each conversion host has a nested `public static class Units`. The host is the default
`Magnitudo.Generated.UnitConversions` class or a class marked `[UnitConversions]`. The generator emits `Units` even
when the catalog has no conversion lines. It also emits the default class for such a catalog, with the same CS0436
caveats as above.

Each numeric quantity gets one constant. The constant is named after the alias and equals 1:

```csharp
/// <summary>
/// One <c>Pascal</c> (pressure), the value 1 with the quantity attached.
/// </summary>
[global::Magnitudo.QuantityAttribute("pressure")]
public const global::System.Single Pascal = 1.0f;
```

Divide a quantity by the constant to get its value in that unit. Multiply a plain number by the constant to attach the
unit. See [Take logs and variable powers of a value in a unit](gotchas.md#take-logs-and-variable-powers-of-a-value-in-a-unit).

- A quantity gets a constant when its storage type is `float`, `double`, `decimal`, or an integer type. The `System`
  forms count. A nullable type such as `float?` uses its underlying type, because a constant cannot be nullable.
- A quantity with any other storage type, such as `string`, gets no constant.
- The constant has `[Quantity]`, so the analyzer reads it as the quantity and never as a literal. `Kelvin k = Units.Pascal;`
  is [QNT002](diagnostics.md#qnt002). The attribute also carries the kind and the `affine` option, because both come from
  the catalog line.
- A consumer reads `Host.Units.Pascal` from a referenced library through the attribute.
- The generator skips a quantity whose alias is `Units`, because a member cannot share the name of its class.
- A host class named `Units`, or one that declares its own `Units` member, gets no nested `Units` class. The nested
  class would not compile there (CS0542 or CS0102).

Multiplying or dividing by exactly 1 is exact in IEEE 754. `x / Units.Pascal` and `x * Units.Pascal` are bit-identical to
`x`. Code that adds a unit constant gives the same results as the unannotated code, so golden tests stay valid. The same
holds for `decimal` and integer storage.

## SI catalog

Most projects start by typing the same SI quantities. The `Magnitudo.Analyzers` package ships them in
[`SI.magnitudo`](../src/Magnitudo.Analyzers/Catalogs/SI.magnitudo). The file has these lines:

- The seven base quantities.
- `Ratio` and `Radian`.
- The named derived units from `Hertz` to `Henry`.
- Common compounds such as `Pascal`, `MetrePerSecond`, and `NewtonMetre`.
- Conversions for `Celsius`, `Kilometre`, `Gram`, `Hour`, `Bar`, and a few more.

The catalog is off by default, because a project that declares its own `Metre` would get duplicate-alias errors. Turn it
on with an MSBuild property:

```xml
<PropertyGroup>
    <MagnitudoIncludeSICatalog>true</MagnitudoIncludeSICatalog>
</PropertyGroup>
```

The package adds the file as an `AdditionalFiles` item through `build/Magnitudo.Analyzers.props`. Your own `.magnitudo`
files still load, and they can reference SI IDs in derived lines:

```text
wavenumber | Wavenumber | float | 1 / length
```

The SI catalog is all-or-nothing. Do not redeclare its aliases or IDs, because that is a duplicate error. Keep a
project-specific variant under another alias and ID, or leave the property off and copy the lines you want.

SI IDs use lowerCamel names such as `length`, `temperature`, and `luminousIntensity`. `Kelvin` is a plain quantity.
Thermodynamic formulas multiply and add kelvins freely, and `affine` is opt-in. To forbid adding two absolute
temperatures, declare your own affine quantity next to the SI one:

```text
absoluteTemperature | AbsoluteKelvin | float | temperature | affine
```

`Joule` has `kind=energy` and `NewtonMetre` has `kind=torque`, so the two do not mix by accident.

## Catalog errors

The generator reports a malformed line as [QNT000](diagnostics.md#qnt000) and skips it. The rest of the catalog still
loads. The analyzer reads the same catalog but stays silent, so each error appears once. Each message starts with
`Invalid units catalog: `.

| Line | Message |
| --- | --- |
| `pressure \| Pascal \| global::System.Single` | `Expected 'id \| alias \| storage type \| dimensions [\| options]'.` |
| `pressure \| 9Pascal \| global::System.Single \| mass=1` | `Quantity IDs and aliases must be identifiers and a storage type is required.` |
| `pressure \| Pascal \| global::System.Single \| mass:1` | `Invalid dimension entry 'mass:1'.` |
| `pressure \| Pascal \| global::System.Single \| length=-1.5` | `Invalid dimension entry 'length=-1.5'.` |
| `pressure \| Pascal \| global::System.Single \| mass=1,mass=2` | `Dimension 'mass' is listed more than once.` |
| `pressure \| Pascal \| float \| mass=1 \| colour=red` | `Unknown option 'colour=red'. Use 'kind=<name>' or 'affine'.` |
| `... \| kind=a,kind=b` | `Option 'kind' is listed more than once.` |
| `... \| kind=` | `Option 'kind' needs a name, as in 'kind=torque'.` |
| `... \| kind=9a` | `Kind name '9a' must be an identifier.` |
| `... \| affine,affine` | `Option 'affine' is listed more than once.` |
| `... \| ` (empty options) | `The options field is empty. Use 'kind=<name>' or 'affine'.` |
| `x \| X \| float \| length /` | `Invalid dimension expression 'length /': expected a quantity ID, '1', or '('.` |
| `x \| X \| float \| length time` | `Invalid dimension expression 'length time': unexpected 't'.` |
| `x \| X \| float \| length^` | `Invalid dimension expression 'length^': expected an integer after '^'.` |
| `x \| X \| float \| duration` (no such ID) | `Dimensions reference unknown quantity 'duration'.` |
| `a \| A \| float \| b` and `b \| B \| float \| a` | `Quantity 'a' depends on itself: a -> b -> a.` on both lines |
| `x \| X \| float \| (length^2000000000)^2` | `A dimension exponent is outside the range of an integer.` |
| A line that references a skipped line `bad` | `Dimensions reference quantity 'bad', which is skipped because its line has an error.` |
| A second line with alias `Pascal` | `Alias 'Pascal' is declared more than once.` |
| A second line with ID `pressure` | `Quantity ID 'pressure' is declared more than once.` |
| `pressure \| Pascal \| nint \| mass=1` | `Storage type 'nint' is not supported. Use 'int' or 'long'.` |
| `pressure \| var \| global::System.Single \| mass=1` | `Alias 'var' is a C# keyword.` |
| `convert \| a \| C \| global::System.Single \| 0 \| 0` | `Conversion scale must be a finite, nonzero number.` |
| `convert \| a \| C \| int \| 12 \| 0` | `Conversion 'C' needs a float, double, or decimal storage type, not 'int'.` |
| `convert \| a \| C \| decimal \| 1e-30 \| 0` | `Conversion scale rounds to zero in 'decimal'.` |
| `convert \| a \| C \| float \| 1e39 \| 0` | `Conversion scale is outside the range of 'float'.` |
| `convert \| a \| C \| float \| 1 \| 1e39` | `Conversion offset is outside the range of 'float'.` |
| `convert \| a \| C \| global::System.Single \| 1` | `Expected 'convert \| quantity id \| unit name \| storage type \| scale \| offset'.` |
| `convert \| nope \| C \| global::System.Single \| 1 \| 0` | `Conversion 'C' references unknown quantity 'nope'.` |
| A `convert` line for a skipped quantity `bad` | `Conversion 'C' references quantity 'bad', which is skipped because its line has an error.` |
| A second `convert` line for `C` | `Conversion unit 'C' is declared more than once.` |

The errors of derived lines and conversions point at the offending line. The generator skips a conversion that
references an unknown quantity. A catalog with only `convert` lines reports it for every conversion.

The parser does not check that a storage type exists. A typo such as `global::System.Singel` appears as an ordinary C#
error in the generated file.
