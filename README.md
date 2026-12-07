# Magnitudo

Magnitudo is a C# library that performs dimensional analysis at compile time.

Magnitudo itself is simple:

- You write your quantities in a catalog file,
- A source generator changes each quantity into a `global using` alias, and
- An analyzer gives a build error when an expression puts together dimensions that do not agree.

```csharp
static float Total(Pascal pressure, Kelvin temperature) => pressure + temperature;
// error QNT001: Operator '+' cannot combine 'length^-1 mass^1 time^-2' (Pascal) and 'temperature' (Kelvin).
// The right operand differs by a factor of 'length^1 mass^-1 temperature^1 time^2'.
```

## Strengths

- A `Kelvin` is a `float` in the compiled assembly, so the aliases have no runtime cost.
- Arrays stay primitive arrays, so SIMD, spans, and interop operate as usual.
- The analyzer also examines SIMD code, because a `Vector<Pascal>` is a pressure in each lane.
- Magnitudo has no effect on Native AOT and trimming.
- One quantity can have more than one storage type (`Kelvin` and `Kelvin64`).
- A source generator writes conversions to and from external units such as Celsius, with quantity attributes, so the
  analyzer
  examines each call to them.
- `[Quantity]` and `[ElementQuantity]` keep quantities across assemblies.
- Code fixes can change a declared type, cast an argument, or add the missing attribute.

## Weaknesses

- The C# compiler cannot find a difference between `Kelvin` and `Pascal`, so the analyzer examines only annotated code.
- Quantities with the same exponents are compatible unless the catalog gives them different kinds.
  - The bundled SI catalog uses `kind` to separate torque and energy. In a catalog without kinds, the two are
    compatible.
- Three types of expression give an unknown quantity:
  - A function without a rule
  - `Math.Sqrt` of an odd exponent, and
  - `Math.Pow` with a constant exponent that is not a simple fraction.
- Dimensions cannot have fractional exponents.

## Installation

```bash
dotnet add package Magnitudo --prerelease
dotnet add package Magnitudo.Analyzers --prerelease
```

Then add a `.magnitudo` catalog as an `AdditionalFiles` item. You can also set
`<MagnitudoIncludeSICatalog>true</MagnitudoIncludeSICatalog>` to use the SI catalog in the package.
See [Getting started](https://github.com/ArtisticRoomba/Magnitudo/blob/master/docs/install.md) for more info.

## Recommended reading

- [Getting started](https://github.com/ArtisticRoomba/Magnitudo/blob/master/docs/install.md)
- [How Magnitudo works](https://github.com/ArtisticRoomba/Magnitudo/blob/master/docs/how-it-works.md)
- [The catalog format](https://github.com/ArtisticRoomba/Magnitudo/blob/master/docs/catalog.md)
- [Diagnostics](https://github.com/ArtisticRoomba/Magnitudo/blob/master/docs/diagnostics.md)
- [Gotchas](https://github.com/ArtisticRoomba/Magnitudo/blob/master/docs/gotchas.md)
- [What the analyzer does not check](https://github.com/ArtisticRoomba/Magnitudo/blob/master/docs/missing.md)
- [Versioning and releasing](https://github.com/ArtisticRoomba/Magnitudo/blob/master/docs/versioning.md)

## Bug reports and contributions

Contributions and bug reports on [GitHub](https://github.com/ArtisticRoomba/Magnitudo) are appreciated.

## Copyright, credits, and license

Magnitudo is licensed under the MIT license. See `LICENSE.TXT` for more info.

Magnitudo started as `Numos.Units`, the dimensional analysis layer of the
[Numos](https://github.com/ArtisticRoomba/Numos) atmospherics library.

Numos needed to track quantities through a solution without wrapper types or runtime cost. Other libraries either
weren't comprehensive enough or heavily penalized performance, so here we are.
