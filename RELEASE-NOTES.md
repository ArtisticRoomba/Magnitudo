<!--
Add an entry under "## Master" in the same pull request as the change.
`python3 eng/version.py set|bump|promote` moves the Master entries into a new version section.
Do not edit released sections by hand pretty please.
-->

## Master

### Breaking changes

- The default `UnitConversions` class is generated for every catalog, including catalogs without conversion lines.
  A project that grants `InternalsVisibleTo` to another catalog project can now hit CS0436. Mark a class
  `[UnitConversions]` to avoid it.
- Implementations and overrides now inherit quantities. An implementation that returns or passes a value of the wrong
  quantity now reports QNT002, QNT003, or QNT004 through the inherited quantity.
- The new warning QNT010 reports a member whose quantity conflicts with its base member. A project that builds with
  `-warnaserror` fails until it fixes the declaration.
- A `var` local initialized from a dimensionless expression, such as `var r = a / b;`, is now dimensionless instead
  of unknown. Passing it to a parameter with a dimension reports QNT003.
- The result of `Exp`, `Log`, `Sin`, `Cos`, and the other transcendental functions is now dimensionless. Assigning it
  to a non-dimensionless quantity, such as `Kelvin t = MathF.Exp(raw);`, reports QNT002.
- `Pow` with a non-constant exponent now reports QNT006 for a base or exponent with a dimension.
  `MathF.Pow(length, n)` with a variable `n` compiled before. A constant exponent that is not a fraction, such as
  `MathF.Pow(pressure, 0.37f)`, reports QNT006 on a base with a dimension. Divide the base by a reference value first.
- `Math.Pow` and `Math.Cbrt` of a quantity now have a quantity. Assigning the result to a target of another dimension
  reports QNT002.
- A conditional or coalesce with branches of different known dimensions now reports QNT001.
  `Metre m = flag ? length : time;` compiled before.
- Whole arrays and collections are now checked by element quantity. `Metre[] xs = pascals;` compiled before and now
  reports QNT002.
- A cast to a catalog alias is now checked. `(Kelvin)pressure` compiled before and now reports QNT008.
- A `var` collection local now has the element quantity of its initializer. `var xs = lengths; Second[] s = xs;`
  compiled before and now reports QNT002.
- The new warning QNT009 reports public API that uses an alias without `[Quantity]` or `[ElementQuantity]`. A project
  that builds with `-warnaserror` and exposes alias-typed public API fails until it adds the attributes.
- A `foreach` loop variable is now checked. `foreach (Metre h in pressures)` and `foreach (float h in heights)` compiled
  before and now report QNT002.
- The values of a `params` argument list are now checked. `Sum(distance, time)` for `params Metre[]` compiled before and
  now reports QNT003, as does an unannotated value such as `Sum(raw)`.
- A `yield return` value is now checked against the element quantity of the iterator and reports QNT004.
- Tuple literals and deconstructions are now checked against written alias types. `(Metre d, Second t) = (time, distance);`
  compiled before and now reports QNT002. A declaration pattern such as `pressure is Metre m` reports QNT002 too.
- A nested tuple variable in a tuple literal now has its element quantities checked. `((Metre, Second), Metre) t = (pair, m);`
  compiled before when `pair` was a `(Second, Metre)`, and now reports QNT002.
- A public record with alias-typed parameters that carry only the parameter attribute now reports QNT009 for the
  missing `[property: Quantity("id")]`. A project that builds with `-warnaserror` fails until it adds the attribute.
- `Max`, `Min`, `Clamp`, `Abs`, and `FusedMultiplyAdd` now keep the absolute flag of an `affine` quantity. `Lerp` keeps it
  when both endpoints are absolute. `MathF.Max(a, b) + c` with three absolute temperatures compiled before and now
  reports QNT001. `Lerp(a, b, t) - c` with three absolute temperatures is a relative temperature.
- The vector forms of `Max`, `Min`, `Clamp`, `Abs`, and `ConditionalSelect` keep the absolute flag too. So do the
  vector helpers that return an operand value. These are `Create`, `CreateScalar`, the `Load` forms, `GetElement`,
  `ToScalar`, `WithElement`, `GetLower`, `GetUpper`, `WithLower`, `WithUpper`, and `AsVector`.
  `Vector128.Create(a) + Vector128.Create(b)` with two absolute temperatures compiled before and now reports QNT001.
- QNT009 now reports a public delegate that returns an alias and a public conversion operator that uses an alias in its
  return or parameter. A project that builds with `-warnaserror` fails until it adds the attributes.
- A cast through a user-defined conversion operator checks the operator's declared return quantity instead of the
  operand. `(Second)span` reports QNT008 when the operator returns `Metre`. The operator's parameter checks the operand
  with QNT003. An alias cast claims its target, as a plain cast does, so QNT008 is the only report. Without an alias
  cast, such as `Second t = span;`, the expression has the quantity of the operator's return. This applies to
  operators declared in the project and to operators with a quantity attribute. Framework operators, such as the
  conversions of `Half` and `Int128`, keep the quantity of the operand.
- A lambda converted to a delegate that you declare with an alias return, such as `delegate Metre Measure();`, is now
  checked. `Measure m = () => time;` compiled before and now reports QNT004. Calls to such a delegate and to a
  conversion operator return a quantity now, so assignments from them can report QNT002.
- A call through a generic delegate now checks its arguments against the aliases in the written type. `f(time)` for
  `Func<Metre, Second> f` compiled before and now reports QNT003, as does an unannotated argument such as `f(raw)`.
- A whole tuple is now checked element by element. `F(pair)` for `void F((Metre, Second) p)` with a
  `(Second, Metre)` pair compiled before and now reports QNT003 per element. `(Metre, Second) a = b;`, `a = b;`, and
  `return b;` report QNT002 or QNT004 the same way.
- A `var` tuple local and a deconstructing `foreach` now have element quantities. `var t = (distance, time); Second s = t.Item1;`
  compiled before and now reports QNT002, as does a mismatch in `foreach ((Second a, Metre b) in pairs)`.
- A declaration pattern nested in a property or positional pattern is now checked against the matched member,
  `Deconstruct` parameter, or tuple element. `x is { Length: Second s }` compiled before when `Length` is a `Metre` and
  now reports QNT002. `{ Length: var m }` gives `m` the quantity of `Length`.
- A lambda converted to a generic delegate is now checked against the alias in the written type argument.
  `Func<Kelvin> f = () => pressure;` compiled before and now reports QNT004. This covers locals, fields, properties,
  assignments, and source parameters. `f()` has the quantity of the argument. A lambda parameter takes the alias of the
  matching argument, so `Func<Metre, Second> g = m => ...` makes `m` a length. A delegate nested in a generic type, such
  as `Outer<Second>.D<Metre>`, reads the arguments of both type names.
- A cast to a vector of an alias is now a quantity claim. `(Vector<Kelvin>)pressures` compiled before when
  `pressures` is a `Vector<Pascal>` and now reports QNT008.
- A method group converted to a delegate with aliases is now checked. `Measure m = GetTime;` reports QNT004 when
  `GetTime` returns `Second`. A conflict between a delegate parameter and a method parameter reports QNT003. Aliases
  written as generic arguments count too, so `Func<Metre> f = Gen<Second>;` and `gs.Get` for a `G<Second> gs` report
  QNT004. An inferred type argument is not checked.
- A `float` element of a tuple type now follows the scalar rule. `(Metre, float) t = (length, time);` reports QNT002,
  and a `return` of such a tuple reports QNT004.
- The elements of collection expressions and array initializers are now checked. `Metre[] a = [length, time];` and
  `new Metre[] { length, time }` compiled before and now report QNT002. An argument reports QNT003, and a `return`
  reports QNT004. An element aimed at a plain `float` follows the scalar rule, so `float[] g = [length];` reports
  QNT002. Arguments, spreads, and whole collections such as `float[] xs = lengths;` still pass.
- A custom generic collection takes its element quantity from its `IEnumerable<T>` implementation. Before, it took
  the last type argument. A `Bag<A, B>` that implements `IEnumerable<A>` now holds the quantity of `A`.

### New features

- A delegate declaration gives a quantity to its return value and parameters. `delegate Metre Scale(Second t);` makes
  `scale(t)` a length and checks the argument against `Second`. `[return: Quantity]` on a delegate works too.
- A user-defined `implicit` or `explicit` conversion operator has the quantity of its return type, and its operand is
  checked against the parameter quantity.
- Every conversion host has a nested `Units` class with one constant per numeric quantity, such as `Units.Pascal`.
  The constant is 1 with the quantity attached. Write `Math.Log(pressure / Units.Pascal)` or
  `Math.Exp(logN) * Units.Mole` instead of a `#pragma` for QNT006 and QNT004. The constants are exact, so results are
  bit-identical to unannotated code. The default `UnitConversions` class now exists for every catalog, not only
  catalogs with conversion lines, and a `[UnitConversions]` class receives `Units` without conversion lines.
- A quantity line can derive its dimension from other quantities, as in `pressure | Pascal | float | force / area`.
  The expression supports `*`, `/`, parentheses, and integer powers such as `length^2`. References resolve after the
  parser reads every file, so order does not matter. A derived line does not inherit `kind` or `affine`.
- `Magnitudo.Analyzers` bundles an SI catalog with the base quantities, the named derived units, common compounds, and
  conversions for `Celsius`, `Kilometre`, `Hour`, `Bar`, and others. Set `<MagnitudoIncludeSICatalog>true</MagnitudoIncludeSICatalog>`
  to include it. The default is off.
- Quantities are inherited. A property, indexer, method return, or parameter without a quantity takes the quantity of
  the member it overrides or the interface member it implements. This applies to scalar, element, and `Task<T>`
  quantities, and to base members in other assemblies that carry `[Quantity]` or `[ElementQuantity]`.
- QNT010 warns when a member declares a quantity that differs from the member it overrides or implements.
- `Magnitudo.Analyzers` ships code fixes. QNT002 and QNT004 change the declared type to a matching alias. The fix offers
  only aliases with the same storage type as the code it changes, and has a Fix All action.
- The QNT003 code fix casts an unannotated argument to the parameter alias, as in `SetTarget((Kelvin)raw)`. It offers
  only aliases with the same storage type as the argument, and nothing for an argument written with `in` or `ref`.
- The QNT009 code fix adds the attribute that the message names: `[Quantity]`, `[ElementQuantity]`, or
  `[return: Quantity]`. It writes the short name when the file has `using Magnitudo;`.
- The QNT009 code fix puts each parameter of a positional record on its own line when the changed line is wider than
  120 columns. Fix All adds the attributes of a record and reflows its list once.
- QNT009 warns about public and protected fields, properties, indexers, method returns, and parameters that name an
  alias or a lane vector without an attribute. Other assemblies see only the erased primitive type. The message names
  the attribute and the catalog ID to add. Turn the rule off with `.editorconfig` for an application.
  A `Task<Alias>` or `ValueTask<Alias>` return needs `[return: Quantity]`, which describes the awaited value.
- A cast to a catalog alias claims that quantity. `(Kelvin)raw` and `(Kelvin)293f` are known, so `SetTarget((Kelvin)raw)`
  no longer reports QNT003. A cast can attach a kind, as in `(NewtonMetre)(force * distance)`. Casting a known value of
  another quantity or kind reports the new error QNT008. Casts to `float`, `double`, and non-alias types stay
  transparent.
- A `var` local takes the quantity of its initializer, so `var x = pressure;` no longer reports QNT002. Later writes to
  `x` are checked against that quantity. A literal or unknown initializer leaves the local unknown. `out var` takes the
  quantity of the parameter.
- Messages name the catalog aliases of a quantity, as in `'temperature' (Kelvin, Kelvin64)`. A message lists up to three
  aliases that match the dimension and kind. A quantity with no matching alias prints as before.
- QNT001 to QNT004 and QNT008 add a second sentence when both quantities are known and share a base dimension, such
  as `The value has an extra factor of 'time'.`. Unrelated dimensions, such as time and length, get no sentence.
  QNT001 gives the factor of the right operand.
- A quantity line takes an optional fifth field of options. `kind=name` separates quantities that share a dimension,
  so `Joule e = torque;` reports QNT002. `affine` marks an absolute quantity, so adding two absolute temperatures
  reports QNT001. The options are opt-in, and catalogs without them behave as before. Write the mean of two absolute
  temperatures as `a + (b - a) / 2f`.
- QNT007 is a new warning that is off by default. It reports an unannotated operand that meets a known one, such as
  `length + raw`, `length *= raw`, or `Math.Max(length, raw)`. Enable it in `.editorconfig` to audit code.
- Switch expressions have a quantity. It is the common quantity of the arms, and a literal arm adopts it. Two known
  arms of different dimensions report QNT001 once. Arms that throw are skipped.
- QNT006 reports a known argument with a dimension passed to `Exp`, `Log`, `Sin`, `Cos`, `Tanh`, and the other
  transcendental functions of `Math`, `MathF`, `float`, and `double`. A literal or unknown argument passes.
- The result of these functions is dimensionless, so `amplitude * MathF.Sin(omega * t)` is a length. A result
  computed from literals only is a literal.
- `Pow` with a constant exponent multiplies the exponents. A fraction such as `1.5` or `0.5` also divides them, so
  `Pow(area, 1.5f)` is a volume. A result that is not an integer power is unknown.
- `Pow` with a dimensionless base gives a dimensionless result. A variable exponent with an unannotated base gives an
  unknown result, so `Metre y = MathF.Pow(raw, n);` is silent.
- `Cbrt` and `float.RootN` or `double.RootN` with a constant degree divide them.
- `Atan2` and `Atan2Pi` need arguments of the same dimension and give a dimensionless result. Two lengths are correct.
- `Hypot` gives the common quantity of its arguments. `Lerp` needs endpoints of one dimension and a dimensionless `t`.
- Scalar `FusedMultiplyAdd` and `MultiplyAddEstimate` give the product's quantity and check the addend.
- `Sqrt`, `Abs`, `Clamp`, `Max`, `Min`, `CopySign`, and their siblings now cover the static methods of `float` and
  `double`, so `float.Sqrt(area)` is a length.
- A whole array, span, or collection has the quantity of its elements. Assignment, initializers, arguments, and
  `return` compare element quantities when both sides are known. A plain `float[]` stays silent.
- A `foreach` variable has the quantity of its alias type. A `var` loop variable takes the element quantity of the
  collection.
- A `var` tuple local takes the element quantities of its initializer. `var t = (distance, time);` makes `t.Item1` and
  `var (a, b) = t;` a length and a time. `foreach (var (a, b) in pairs)` takes the element tuple of the collection.
- The expanded form of a `params` call checks each value as an argument. This covers `params Metre[]`,
  `params ReadOnlySpan<Metre>`, `params IEnumerable<Metre>`, and `params List<Metre>`. Passing a whole array keeps the
  collection rule.
- A `yield return` in an iterator that returns `IEnumerable<Metre>`, `IEnumerator<Metre>`, or `IAsyncEnumerable<Metre>`
  is checked with the `return` rules. `[return: ElementQuantity]` also sets the element quantity.
- A tuple type written with aliases gives `t.Distance` and `t.Item1` a quantity, including the fields of a tuple that a
  method returns. A tuple literal is checked per element when it is assigned or returned.
- Deconstruction gives each variable a quantity. `var (d, t) = Pair();` takes the element quantities, and an explicit
  alias such as `(Metre d, Second t)` must agree with them.
- A nested tuple variable in a tuple literal is checked against the target. `((Metre, Second), Metre) t = (pair, m);`
  now reports QNT002 or QNT004 when `pair` is a `(Second, Metre)`.
- A declaration pattern such as `x is Metre m` or `case Metre m:` gives `m` the alias quantity. `x is var m` takes the
  quantity of `x`. A declaration under `not`, as in `value is not Metre m`, is checked against the quantity of `value`.

### Bugfixes

- QNT009 and its code fix now cover the property of a positional record parameter. An unqualified attribute reaches
  only the parameter, so other assemblies saw a plain `float` on `op.Temperature`. The rule now asks for
  `[property: Quantity("id")]` as well, and the fix adds both lists.
- A `var` local keeps the element quantity of its initializer. `var xs = lengths; Second[] s = xs;` and
  `foreach (var x in xs) { Second t = x; }` compiled before and now report QNT002.
- QNT000 for a conversion with an unknown quantity now reports the file and line of the `convert` line. The generator
  no longer emits that conversion.

### Other

*None yet*

### Internal

*None yet*

## 0.4.0-beta.1

### Breaking changes

- A declaration such as `Vector<Pascal>` now carries the quantity of its lanes. Vector code that mixed quantities or
  dropped one into a plain `Vector<float>` built before and can now fail with QNT001 to QNT004.
- A quantity vector stored into a plain `float[]` or span, or widened into a plain `Vector<double>`, reports QNT002.
- `Math.Sqrt` and `MathF.Sqrt` have a quantity when every exponent of the operand is even. A square root assigned to a
  typed target of another dimension, or to a plain `float`, now reports QNT002.

### New features

- SIMD vectors are checked. `Vector<T>` and `Vector64<T>` to `Vector512<T>` with an alias type argument have the
  alias's quantity, and `[Quantity]` on a vector declaration carries it across assemblies.
- Loads from typed arrays and spans keep the element quantity: vector constructors, `Create`, `LoadUnsafe` with
  `MemoryMarshal.GetArrayDataReference`, and `MemoryMarshal.Cast`. Broadcast literals and `Vector<T>.Zero` and `One`
  adopt the quantity they meet.
- The helpers of `Vector` and `Vector64` to `Vector512` propagate and check lane quantities. `Min`, `Max`,
  `ConditionalSelect`, comparisons, and the `FusedMultiplyAdd` addend report QNT003 on a mismatch. Stores and the
  `out` arguments of `Widen` report QNT002.
- `Math.Sqrt`, `MathF.Sqrt`, `Vector.SquareRoot`, and `Vector128.Sqrt` and its siblings halve the exponents of their
  operand, so `MathF.Sqrt(gamma * pressure / density)` is a velocity. An odd exponent gives an unknown result.

## 0.3.0-beta.4

### Internal

- A conversion test no longer depends on diagnostic order, which failed on macOS.

## 0.3.0-beta.3

### New features

- `[UnitConversions]` on a `static partial` class makes the generator put catalog conversions there, with the class's
  own name and accessibility. A library can expose conversions publicly, and the `InternalsVisibleTo` clash with the
  default class goes away.
- QNT005 reports a `[UnitConversions]` class that is not static, not partial, generic, or nested.

### Bugfixes

- Arrays and collections declared nullable, such as `Mole[]?` or `List<Metre>?`, keep their element quantity. Null-conditional indexing (`values?[0]`) keeps it too.

## 0.3.0-beta.2

### Other

- The package metadata lists ArtisticRoomba and Magnitudo contributors as authors.

## 0.3.0-beta.1

### Breaking changes

- The analyzer checks field and property initializers (QNT002). Code that built before can now fail.
- Compound assignment into an unannotated target reports QNT002. `total += pressure` on a plain `float` is an error.
- `UnitConversions` is internal. It was public.
- QNT000 rejects `nint` and `nuint` storage, conversions on non-floating storage, keyword alias names, and conversion
  scales or offsets that are zero or out of range.

### New features

- Magnitudo targets netstandard2.0 as well as net10.0.
- The analyzer builds against Roslyn 4.0, so it loads in the .NET 6 SDK and Visual Studio 2022 17.0 and later.

### Bugfixes

- Generated aliases for keyword, `string`, `object`, and nullable storage types compile on C# 10 and 11.
- The analyzer no longer fails with AD0001 on declarations from a project reference in the IDE.
- A user type named like an alias no longer gets the alias's quantity.
- Generic types such as `ILookup<K, Metre>` no longer cause false QNT002 reports.
- Messages use the invariant culture.
- A catalog with only conversion lines reports the missing quantity.
- README links work on nuget.org.

### Other

- The docs cover params arrays and alias fields from referenced assemblies.
- The docs have an install requirements section.
- The docs cover switch expressions, pattern variables, and quantities that interfaces and overrides do not inherit.

### Internal

- The test suite is much larger.
- `eng/version.py` keeps `docs/install.md` in sync with `Version.props`.
- `RELEASE-NOTES.md` and the version script track release notes.

## 0.2.0-alpha.1

### New features

- First public prerelease with the catalog format, generated quantity aliases, and diagnostics QNT000 to QNT004.
