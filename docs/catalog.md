# The catalog format

A catalog contains the quantities that a project uses and the external units that it converts to and from. The
generator reads each `.magnitudo` file that you give as an `AdditionalFiles` item, and it puts the files together into
one catalog. Without a correct quantity line, the generator emits nothing and the analyzer reports nothing.

```xml
<ItemGroup>
    <AdditionalFiles Include="MyProject.magnitudo"/>
</ItemGroup>
```

Lines are pipe-separated. The parser ignores lines that start with `#` and blank lines.

## Quantity lines

```text
stableId | Alias | global::System.Single | baseDimension=exponent,... | options
```

| Field        | Rule                                                                                                                                                                                                   |
|--------------|--------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `stableId`   | An identifier. `[Quantity("...")]` refers to the quantity by this name.                                                                                                                                |
| `Alias`      | An identifier that is not a C# keyword. Two lines cannot have the same alias. Code uses it as a type name.                                                                                             |
| Storage type | A type name. The generator uses it as a `global using` target and does not make sure that the type is available. The generator rejects native integers.                                                |
| Dimensions   | Comma-separated `name=exponent` pairs with integer exponents, or an expression of other quantity IDs (refer to [Derived lines](#derived-lines)). `1` or an empty field gives a dimensionless quantity. |
| Options      | Optional. A comma-separated list of `kind=name` and `affine`. Refer to [Kinds and absolute quantities](#kinds-and-absolute-quantities).                                                                |

An identifier starts with a letter or `_`, and its other characters are letters, digits, or `_`. The parser removes
zero exponents, so `length=1,time=0` is equal to `length=1`.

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

The generator writes one line for each quantity to `Magnitudo.QuantityAliases.g.cs`:

```csharp
global using Kelvin = global::System.Single;
global using Kelvin64 = global::System.Double;
```

Keywords such as `float`, `string`, and `object` become their `global::System` types, and `float?` becomes
`global::System.Nullable<global::System.Single>`. Before C# 12, a `using` alias cannot be an alias for a keyword or
`T?`, so this change keeps the aliases correct on C# 10 and 11. An alias cannot have a nullable annotation, so `string?`
becomes `global::System.String`. The generator does not change other names, and `T?` of such a name is correct only on
C# 12 and later.

The generator rejects `nint`, `nuint`, `System.IntPtr`, and `System.UIntPtr` as storage types, with or without `?`.
`global using X = nint;` does not compile on Roslyn 4.0, which is the minimum version. Use `long` or `int` as an
alternative.

The generator also rejects an alias name that is a C# keyword. This includes reserved words such as `class` and the
contextual names `var`, `dynamic`, `nint`, `nuint`, and `_`. An alias with the name `var` changes the meaning of
`var x = 1;`.

Two aliases with the same exponents are compatible, so the analyzer accepts `Kelvin` and `Kelvin64` together. The
analyzer does not examine the narrowing from `double` to `float`. The C# compiler does its usual checks for it.

## Derived lines

It is slow work to write `mass=1,length=-1,time=-2` for each derived quantity, and errors are easy to make. Thus, a
dimensions field can also use the names of other quantities and put them together. Pressure is force divided by area,
and the line shows this:

```text
length   | Metre       | float | length=1
time     | Second      | float | time=1
mass     | Kilogram    | float | mass=1
area     | SquareMetre | float | length^2
force    | Newton      | float | mass * length / time^2
pressure | Pascal      | float | force / area
```

The parser finds the syntax of a field from its contents. A field with `=` is a list of pairs. An empty field or `1` is
dimensionless. All other fields are expressions, so a field that is only `length` refers to the quantity with ID
`length`.

An expression is one or more terms with `*` and `/` between them. The two operators are left-associative, so
`a / b * c` is `(a / b) * c`. A term is one of these:

- A quantity ID, such as `force`.
- The number `1`, as in `1 / time`.
- An expression in parentheses.

Each term can have `^` and a signed integer at its end, as in `length^2`, `time^-1`, or `(length / time)^2`. The
power has a higher precedence than `*` and `/`. You can put whitespace between all tokens.

The parser resolves references after it reads all `.magnitudo` files. A line can refer to a quantity that a later line
or a different file declares. The result is the same dimension that the pair syntax gives, so the generated aliases and
the analysis do not change.

A derived line gets only the dimension of the quantities that it refers to. It does not get their `kind` or `affine`
option. Declare these options on the derived line, in the fifth field:

```text
energy | Joule       | float | force * length | kind=energy
torque | NewtonMetre | float | force * length | kind=torque
```

The parser ignores a derived line that has an error, as it ignores all other incorrect lines. Unknown IDs, cycles,
syntax errors, and exponents out of the range of an integer cause [QNT000](diagnostics.md#qnt000) on the line. The
parser also ignores a line that refers to an ignored line. That line gets its own error, which gives the name of the
missing ID. [Catalog errors](#catalog-errors) shows the messages.

## Kinds and absolute quantities

With only dimensions, the analyzer cannot find a difference between torque and energy, because the two are
$M\,L^2\,T^{-2}$. It also cannot find a difference between a temperature of 300 K and a temperature difference of
300 K. Two options in the fifth field of a quantity line add that meaning. The two options are opt-in, so they have no
effect on a line without options.

```text
energy      | Joule       | global::System.Single | mass=1,length=2,time=-2 | kind=energy
torque      | NewtonMetre | global::System.Single | mass=1,length=2,time=-2 | kind=torque
temperature | Kelvin      | global::System.Single | temperature=1           | affine
```

The analyzer gets the options from the alias, from `[Quantity("id")]`, and from `[ElementQuantity("id")]`. Generated
conversion methods use `[Quantity("id")]`, so `FromCelsius` returns an absolute temperature without more work.

### Kinds

`kind=name` gives a quantity a label. The name is an identifier, and a line can have only one `kind`. Two quantities
are compatible when their dimensions are equal and their kinds agree. Kinds do not agree only when the two quantities
have a kind and the names are different.

```csharp
Joule e = someTorque;                // QNT002: (torque) does not match (energy)
NewtonMetre t = force * distance;    // passes
```

A value with no kind is compatible with all kinds, so `force * distance` can be a torque or an energy. Most values
have no kind, because a product or a quotient removes it. These operations keep it:

- Unary `+` and `-`, casts to `float`, `double`, or a non-alias type, and parentheses. A cast to an alias gets the
  alias's kind.
- `Abs`, `Min`, `Max`, `Clamp`, and the other helpers that return one of their arguments.
- `+` and `-` of two values with the same kind.
- A product or quotient with a literal or a dimensionless value that has no kind, so `2f * torque` is a torque.
- A conditional expression or a switch expression with branches that have the same kind.

A sum of values with different kinds, such as `torque + energy`, is [QNT001](diagnostics.md#qnt001).

### Absolute quantities

`affine` identifies a quantity as an absolute value, which is a point on a scale. A temperature of 20 degrees Celsius
is a point. If a temperature increases by 20 degrees, those 20 degrees are a difference. The two have the same
dimension, but you can add a difference to a point and you cannot add two points. The option changes only `+` and `-`.
It has no effect on assignments, arguments, or return values.

| Expression                                                          | Result                                                  |
|---------------------------------------------------------------------|---------------------------------------------------------|
| absolute + absolute                                                 | [QNT001](diagnostics.md#qnt001)                         |
| absolute - absolute                                                 | A difference: the same dimension, not absolute, no kind |
| absolute + difference, absolute - difference, difference + absolute | Absolute, with the kind of the absolute side            |
| difference - absolute                                               | [QNT001](diagnostics.md#qnt001)                         |
| `==`, `<`, and the other comparisons                                | Permitted                                               |

A literal agrees with the other side, so `t + 1f` and `t - 1f` are absolute. `Max`, `Min`, `Clamp`, `Abs`, and `Lerp`
keep the flag when all known arguments are absolute. `FusedMultiplyAdd(a, b, c)` uses the sum rules with `a * b` as the
other summand. All other operations remove the flag. These include products, quotients, and the remaining math
functions. `Kelvin t = p * v / (n * r);` gives no diagnostic.

For a difference, a declared type is necessary. Add a second line with the same dimension and no `affine` option, such
as `temperatureDelta | KelvinDelta | ... | temperature=1`. The two aliases are compatible, because the flag has no
effect on assignments.

The mean of two absolute temperatures is a sum of two points, so `(a + b) / 2f` is QNT001. Write the midpoint as an
offset from one of them:

```csharp
Kelvin mean = a + (b - a) / 2f;
```

The message identifies these quantities. A kind shows after the exponents, as in `length^2 mass^1 time^-2 (torque)`.
An absolute quantity shows as `temperature (absolute)`, or as `temperature (absolute, thermal)` with a kind.

The alias list after a quantity gives the aliases with the same dimension and kind. For a value without a kind, the
list gives the aliases without a kind. If the dimension has no such aliases, the list gives the aliases of all kinds.
The list is in catalog order. For example, `'length^2 mass^1 time^-2 (torque)' (NewtonMetre)` is a torque. For a
product without a kind and with the same dimension, the message shows `(Joule, NewtonMetre)`.

## Conversion lines

You can think of a conversion as the door between an external unit and the canonical quantity. A conversion can refer
to an `affine` quantity. Use conversions at the boundaries of a program: sensor input, user input, and printed output.
Use canonical units in all other code.

```text
convert | stableId | ExternalUnitName | global::System.Single | scale | offset
```

| Field              | Rule                                                                                                                                                     |
|--------------------|----------------------------------------------------------------------------------------------------------------------------------------------------------|
| `stableId`         | The ID of a quantity line in the catalog.                                                                                                                |
| `ExternalUnitName` | An identifier. Two conversions in the catalog cannot have the same name.                                                                                 |
| Storage type       | The type of the external value: `float`, `double`, `decimal`, or the `System` type of one.                                                               |
| `scale`            | A finite, nonzero number. The parser uses the invariant culture. The number must stay nonzero and in the range of the storage type after the conversion. |
| `offset`           | A finite number in the range of the storage type.                                                                                                        |

The equation $c = x \cdot s + b$ gives the canonical value $c$ from the external value $x$, where $s$ is `scale` and $b$
is `offset`. The generator emits the two directions as `From<Unit>` and `To<Unit>` methods:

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

By default, the methods are in `internal static class Magnitudo.Generated.UnitConversions`. The class is internal
because the generator makes a copy in each project that uses the catalog. A public copy has the same name as the copy in
a referenced project (CS0436). An internal copy also has this problem when a library gives `InternalsVisibleTo` to a
different project that uses the catalog.

### Putting conversions in your own class

Put `[UnitConversions]` on a class to put the methods in that class. Use this attribute to make conversions public in
a library, or to prevent the `InternalsVisibleTo` problem.

```csharp
namespace Numos.Units;

[Magnitudo.UnitConversions]
public static partial class Temperatures { }
```

Then `Temperatures.FromCelsius(20f)` is available, with the quantity attributes shown above and XML docs on each method.

- The class must be `static partial`, non-generic, and not nested. If it is not, the generator reports
  [QNT005](diagnostics.md#qnt005) and ignores the class.
- The generated part has no accessibility modifier, so the class uses the modifier on your declaration. Without a
  modifier, the class is internal.
- When a class has the attribute, the generator does not make the default class.
- Each class with the attribute gets all conversions in the catalog.

The attributes let the analyzer examine the two sides. `FromCelsius(20f)` is a temperature, and `ToCelsius(pressure)`
is [QNT003](diagnostics.md#qnt003). The `Magnitudo` package is necessary for the attribute type.

Conversions must have floating-point storage because the generated expression multiplies by a fractional literal. With
`int` storage, that expression causes CS0266. The generator gives number literals an `f` suffix for `float`, `m` for
`decimal`, and `d` for `double`.

A zero scale is not permitted because `To<Unit>` divides by it. The parser examines the scale after it converts the
number to the storage type. `1e-50` becomes `0f` in `float`, so the parser rejects it. It also rejects a value out of
the range of the type, such as `1e30` for `decimal`.

## Unit constants

For some math, a plain number is necessary, such as for the log of a pressure. A unit constant changes a quantity into
that number on purpose. Each conversion host has a nested `public static class Units`. The host is the default
`Magnitudo.Generated.UnitConversions` class or a class with `[UnitConversions]`. The generator emits `Units` also when
the catalog has no conversion lines. It also emits the default class for such a catalog, with the same CS0436 problems
as above.

Each numeric quantity gets one constant. The constant has the name of the alias, and its value is 1:

```csharp
/// <summary>
/// One <c>Pascal</c> (pressure), the value 1 with the quantity attached.
/// </summary>
[global::Magnitudo.QuantityAttribute("pressure")]
public const global::System.Single Pascal = 1.0f;
```

Divide a quantity by the constant to get its value in that unit. Multiply a plain number by the constant to attach the
unit. Refer to
[Take logs and variable powers of a value in a unit](gotchas.md#take-logs-and-variable-powers-of-a-value-in-a-unit).

- A quantity gets a constant when its storage type is `float`, `double`, `decimal`, or an integer type. The `System`
  names of these types are also correct. A nullable type such as `float?` uses its underlying type, because a constant
  cannot be nullable.
- A quantity with a different storage type, such as `string`, gets no constant.
- The constant has `[Quantity]`, so the analyzer reads it as the quantity and not as a literal.
  `Kelvin k = Units.Pascal;` is [QNT002](diagnostics.md#qnt002). The analyzer also gets the kind and the `affine` option
  through the attribute, because it reads the two from the catalog line of the ID.
- A consumer of a library reads the quantity of `Host.Units.Pascal` through the attribute.
- The generator does not make a constant for a quantity with the alias `Units`, because a member cannot have the same
  name as its class.
- A host class with the name `Units`, or a host class that declares its own `Units` member, gets no nested `Units`
  class. The nested class does not compile there (CS0542 or CS0102).

In IEEE 754, a multiplication or a division by 1 gives an accurate result. `x / Units.Pascal` and `x * Units.Pascal`
are bit-identical to `x`. Code that adds a unit constant gives the same results as the unannotated code, so golden tests
stay correct. The same rule is applicable to `decimal` and integer storage.

## SI catalog

In most projects, the first quantities that you type are the same SI quantities. The `Magnitudo.Analyzers` package
contains them in [`SI.magnitudo`](../src/Magnitudo.Analyzers/Catalogs/SI.magnitudo). The file has these lines:

- The seven base quantities.
- `Ratio` and `Radian`.
- The SI derived units with special names, from `Hertz` to `Henry`.
- Usual compounds such as `Pascal`, `MetrePerSecond`, and `NewtonMetre`.
- Conversions for `Celsius`, `Kilometre`, `Gram`, `Hour`, `Bar`, and some more.

The SI catalog is off as the default setting, because with it, a project that declares its own `Metre` gets
duplicate-alias errors. Enable it with an MSBuild property:

```xml
<PropertyGroup>
    <MagnitudoIncludeSICatalog>true</MagnitudoIncludeSICatalog>
</PropertyGroup>
```

The package adds the file as an `AdditionalFiles` item through `build/Magnitudo.Analyzers.props`. The generator
also reads your own `.magnitudo` files, and they can refer to SI IDs in derived lines:

```text
wavenumber | Wavenumber | float | 1 / length
```

The SI catalog is all-or-nothing. Do not declare its aliases or IDs again, because that causes a duplicate error. Keep
a project-specific variant with a different alias and ID. Or keep the property off and copy the lines that you want.

SI IDs use lowerCamel names such as `length`, `temperature`, and `luminousIntensity`. `Kelvin` is a plain quantity,
because thermodynamic formulas multiply and add kelvins, and `affine` is opt-in. To prevent code that adds two
absolute temperatures, declare your own affine quantity together with the SI quantity:

```text
absoluteTemperature | AbsoluteKelvin | float | temperature | affine
```

`Joule` has `kind=energy` and `NewtonMetre` has `kind=torque`, so the two are not compatible.

## Catalog errors

The generator reports an incorrect line as [QNT000](diagnostics.md#qnt000) and ignores it, and it continues to read the
remaining lines of the catalog. The analyzer reads the same catalog but does not report errors, so each error shows one
time. Each message starts with `Invalid units catalog: `.

| Line                                                           | Message                                                                                     |
|----------------------------------------------------------------|---------------------------------------------------------------------------------------------|
| `pressure \| Pascal \| global::System.Single`                  | `Expected 'id \| alias \| storage type \| dimensions [\| options]'.`                        |
| `pressure \| 9Pascal \| global::System.Single \| mass=1`       | `Quantity IDs and aliases must be identifiers and a storage type is required.`              |
| `pressure \| Pascal \| global::System.Single \| mass:1`        | `Invalid dimension entry 'mass:1'.`                                                         |
| `pressure \| Pascal \| global::System.Single \| length=-1.5`   | `Invalid dimension entry 'length=-1.5'.`                                                    |
| `pressure \| Pascal \| global::System.Single \| mass=1,mass=2` | `Dimension 'mass' is listed more than once.`                                                |
| `pressure \| Pascal \| float \| mass=1 \| colour=red`          | `Unknown option 'colour=red'. Use 'kind=<name>' or 'affine'.`                               |
| `... \| kind=a,kind=b`                                         | `Option 'kind' is listed more than once.`                                                   |
| `... \| kind=`                                                 | `Option 'kind' needs a name, as in 'kind=torque'.`                                          |
| `... \| kind=9a`                                               | `Kind name '9a' must be an identifier.`                                                     |
| `... \| affine,affine`                                         | `Option 'affine' is listed more than once.`                                                 |
| `... \| ` (empty options)                                      | `The options field is empty. Use 'kind=<name>' or 'affine'.`                                |
| `x \| X \| float \| length /`                                  | `Invalid dimension expression 'length /': expected a quantity ID, '1', or '('.`             |
| `x \| X \| float \| length time`                               | `Invalid dimension expression 'length time': unexpected 't'.`                               |
| `x \| X \| float \| length^`                                   | `Invalid dimension expression 'length^': expected an integer after '^'.`                    |
| `x \| X \| float \| duration` (no such ID)                     | `Dimensions reference unknown quantity 'duration'.`                                         |
| `a \| A \| float \| b` and `b \| B \| float \| a`              | `Quantity 'a' depends on itself: a -> b -> a.` on the two lines                             |
| `x \| X \| float \| (length^2000000000)^2`                     | `A dimension exponent is outside the range of an integer.`                                  |
| A line that refers to an ignored line `bad`                    | `Dimensions reference quantity 'bad', which is skipped because its line has an error.`      |
| A second line with alias `Pascal`                              | `Alias 'Pascal' is declared more than once.`                                                |
| A second line with ID `pressure`                               | `Quantity ID 'pressure' is declared more than once.`                                        |
| `pressure \| Pascal \| nint \| mass=1`                         | `Storage type 'nint' is not supported. Use 'int' or 'long'.`                                |
| `pressure \| var \| global::System.Single \| mass=1`           | `Alias 'var' is a C# keyword.`                                                              |
| `convert \| a \| C \| global::System.Single \| 0 \| 0`         | `Conversion scale must be a finite, nonzero number.`                                        |
| `convert \| a \| C \| int \| 12 \| 0`                          | `Conversion 'C' needs a float, double, or decimal storage type, not 'int'.`                 |
| `convert \| a \| C \| decimal \| 1e-30 \| 0`                   | `Conversion scale rounds to zero in 'decimal'.`                                             |
| `convert \| a \| C \| float \| 1e39 \| 0`                      | `Conversion scale is outside the range of 'float'.`                                         |
| `convert \| a \| C \| float \| 1 \| 1e39`                      | `Conversion offset is outside the range of 'float'.`                                        |
| `convert \| a \| C \| global::System.Single \| 1`              | `Expected 'convert \| quantity id \| unit name \| storage type \| scale \| offset'.`        |
| `convert \| nope \| C \| global::System.Single \| 1 \| 0`      | `Conversion 'C' references unknown quantity 'nope'.`                                        |
| A `convert` line for an ignored quantity `bad`                 | `Conversion 'C' references quantity 'bad', which is skipped because its line has an error.` |
| A second `convert` line for `C`                                | `Conversion unit 'C' is declared more than once.`                                           |

The errors of derived lines and conversions point to the line with the error. The generator ignores a conversion that
refers to an unknown quantity. For a catalog with only `convert` lines, the generator reports this error for each
conversion.

The parser does not make sure that a storage type is available. Thus, a spelling error such as
`global::System.Singel` shows as a usual C# error in the generated file.
