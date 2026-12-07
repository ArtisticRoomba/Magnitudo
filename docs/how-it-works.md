# How Magnitudo works

Magnitudo attaches a physical dimension to values that are plain primitives at runtime. The analyzer tracks those
dimensions through expressions and reports a build error where two of them disagree. This page explains the model and
the rules. [Diagnostics](diagnostics.md) shows each error with a fix.

## Dimensions are exponent vectors

Every quantity has a dimension: a vector of integer exponents over named base dimensions. With $L$, $M$, and $T$ for
length, mass, and time:

$$
[\text{velocity}] = L\,T^{-1}, \qquad [\text{force}] = M\,L\,T^{-2}
$$

The catalog writes these as `length=1,time=-1` and `mass=1,length=1,time=-2`. Base names are free text, so a project can
add `tick` or `currency` without changing Magnitudo.

The analyzer compares exponent vectors, never names. `Kelvin` and `Kelvin64` match because both are `temperature=1`.
Torque and energy also match unless the catalog gives them different kinds. A kind or the `affine` option refines
compatibility without changing the dimension math. See
[Kinds and absolute quantities](catalog.md#kinds-and-absolute-quantities). Two known quantities are compatible when
their dimensions are equal and their kinds do not conflict. A product or a quotient drops the kind, except with a
literal or a dimensionless factor.

## Why aliases erase to primitives

Each catalog line becomes a `global using` alias:

```csharp
global using Kelvin = global::System.Single;
```

In the compiled assembly, `Kelvin` is `System.Single`. A `Kelvin[]` is a `float[]`, arithmetic is float arithmetic, and
nothing is boxed or wrapped. No Magnitudo type exists at runtime, so Native AOT, trimming, and vectorization behave as
they do on any `float`.

A wrapper struct would give the C# compiler the information instead. It would also cost a type per quantity, operator
overloads for every valid product, and friction with every API that takes a `float`. Magnitudo takes the other side of
that trade. The C# compiler cannot tell `Kelvin` from `Pascal`. Only the analyzer can, and only where the code is
annotated.

## Three states

The analyzer gives every expression one of three states:

| State | Source | Shown in messages as |
| --- | --- | --- |
| Known | A declared quantity, or one derived from known operands | The exponents, e.g. `length^1 time^-1`, or `dimensionless`, then the matching aliases in parentheses |
| Literal | A numeric literal, a constant of a primitive numeric type such as `float.NaN` or `int.MaxValue`, `default`, or a discard | `numeric literal` |
| Unknown | Plain `float`, a `var` local with an unknown initializer, and anything the analyzer cannot follow | `unannotated scalar` |

A literal adopts the quantity of whatever it meets, so `distance * 2f + 1f` is a length. An unknown value never causes
an error inside an expression: `length + someFloat` passes. Errors come from two known quantities that disagree, or from
unknown values at certain declaration boundaries. To find the expressions that silently lose checking, enable the
opt-in warning [QNT007](diagnostics.md#qnt007).

## Where quantities come from

A declaration gets a quantity from its alias type or from an attribute. When both are present, the attribute wins.

```csharp
Pascal pressure;
static Kelvin Mean(Kelvin a, Kelvin b) => (a + b) / 2f;

[Quantity("pressure")] public float Pressure { get; }
[return: Quantity("temperature")] public static float Read();
```

A `var` local takes the quantity of its initializer, so `var x = pressure;` is a pressure. The first initializer fixes
the quantity, and later writes are checked against it like writes to a `Pascal` local. `x = time;` is
[QNT002](diagnostics.md#qnt002) and `x *= 2f;` is fine. An initializer that is a literal or unknown leaves the local
unknown, so `var y = 2f;` is not a claim. A trailing `!`, as in `var x = pressure!;`, changes nothing. `out var p` takes
the quantity of the `out` parameter. Inside a property accessor, `value` and the C# 14 `field` keyword take the quantity
of the property. `Second s = value;` in a `Metre` setter is [QNT002](diagnostics.md#qnt002).
[Loops, tuples, and patterns](#loops-tuples-and-patterns) covers the other places that declare a variable.

A `var` collection keeps the element quantity of its initializer. After `var xs = lengths;`, the array `xs` holds
lengths, `xs[0]` is a length, and `Second[] s = xs;` is [QNT002](diagnostics.md#qnt002). The same holds for
`var xs = new Metre[3];` and for a chain such as `var b = xs;`. An initializer with no element quantity, such as a
`float[]`, leaves the local unknown.

A property, indexer, method return, or parameter that declares no quantity inherits one. It takes the quantity of the
member it overrides, or else of the interface member it implements, explicitly or implicitly. A parameter takes the
quantity of the parameter at the same position. The rule applies to scalar, element, and `Task<T>` quantities. A base
member in another assembly counts when it has `[Quantity]` or `[ElementQuantity]`. With this interface, `Box.Width`
is a length even though it is a plain `float`:

```csharp
interface IShape { [Quantity("length")] float Width { get; } }
class Box : IShape { public float Width => 1f; }
```

A generic base works the same way. The analyzer reads the type arguments from the base list of the derived type. In
`class Box : IShape<Metre>`, the member `T Width { get; }` of `IShape<T>` is a length, so a plain `float Width` in
`Box` inherits it. A base that reaches the member through another generic base, such as `Mid<U> : B<U>`, also resolves.

A member that declares a different quantity than its base member gets [QNT010](diagnostics.md#qnt010). The check
compares every position, so `(Metre, Second)` against `(Metre, Metre)` reports.

A delegate declaration works like a method signature. After `delegate Metre Scale(Second t);`, the call `scale(t)` or
`scale.Invoke(t)` is a length, and `scale(distance)` is [QNT003](diagnostics.md#qnt003). `[return: Quantity("length")]`
on the delegate does the same. A generic delegate such as `Func<Metre>` erases its alias in the symbol model, so the
analyzer reads the alias from the type as written.

A user-defined conversion has the quantity of the operator's return type. After
`public static implicit operator Metre(Span s) => s.Value;`, both `Metre m = span;` and `(Metre)span` are lengths.
The operand is checked against the operator's parameter, so an operator that takes a `Metre` rejects a `Second`
with [QNT003](diagnostics.md#qnt003). A conversion operator without a quantity gives an unknown result. A cast through
a conversion operator checks the operator's return quantity, because the operator computes a new value. With the
operator above, `(Second)span` is [QNT008](diagnostics.md#qnt008). The cast target is still the claim, so
`Second t = (Second)span;` reports only QNT008. Without a cast, `Second t = span;` is [QNT002](diagnostics.md#qnt002).
Only operators declared in the project, or with a quantity attribute, follow these rules. Framework operators such as
the conversions of `Half` and `Int128` keep the quantity of the operand, like a cast to `float`.

`Metre?` carries the same quantity as `Metre`. A method declared as `Task<Metre>` returns a length. Its `return`
statements are checked against `length`, and `await` on a call to it is a length.

For arrays and collections the quantity belongs to the elements. The analyzer reads the array element type, or the
type argument that the collection enumerates:

```csharp
Metre[] heights;                   // heights[0] is a length
List<Metre> path;                  // path[3] is a length
Dictionary<int, Metre> byIndex;    // byIndex[7] is a length
```

The type argument comes from the `IEnumerable<T>` that the type implements. In
`class Bag<TFirst, TSecond> : IEnumerable<TFirst>`, a `Bag<Metre, Second>` holds lengths. A dictionary entry is a
`KeyValuePair` and a group is an `IGrouping`, and both keep their value in the last argument. A type that enumerates a
fixed type, as in `class Table<TKey, TValue> : IEnumerable<Row>`, writes no alias, so its elements have no quantity.
A type that is not enumerable, such as `Span<T>` or `Task<T>`, uses its last argument.

An indexer that declares its own quantity, such as `public Metre this[int i]`, takes precedence over the element type.
Across assemblies, use `[ElementQuantity("length")]` because the element alias is erased.

An indexer takes the element only when it returns a type parameter. A `float this[int x, int y]` of a `Grid<TCell>` is
plain, whatever `TCell` is.

SIMD vectors are the exception. A `Vector<Metre>` is itself a length, as
[SIMD vectors](#simd-vectors-carry-the-quantity-of-their-lanes) explains.

The generated conversion methods, such as `FromCelsius`, carry `[Quantity]` attributes. Their results and parameters
are therefore known.

## Quantities sit at positions

A written type has a quantity at each position. Take `Func<Metre, (Second, float[])> f`:

| Position | Quantity |
| --- | --- |
| The parameter of `f` | length |
| The first element of the returned tuple | time |
| The returned array and its elements | none |

The compiler erases the aliases, so the analyzer reads them from the type as written.

A generic type passes the alias of each type argument to its members. With `Box<Metre> box`, the property `T Item` is a
length, so `Second s = box.Item;` is [QNT002](diagnostics.md#qnt002). With `List<Metre> xs`, the parameter of `Add` is a
length, so `xs.Add(time)` is [QNT003](diagnostics.md#qnt003). The same holds for explicit method type arguments, as in
`Apply<Metre>(time)`, and for members that a type inherits from a generic base or interface.

A derived type passes the aliases of its base list the same way. After `class Lengths : List<Metre>`, a `Lengths` holds
lengths. After `class B : A<Metre>` and `interface J : I<Metre>`, the members `b.V` and `j.V` are lengths. The erased
base type is `A<float>`, so the analyzer aligns the receiver to the base list of the derived type first. The rule covers
fields, properties, indexers, method returns, and parameters, also inside the derived type. It covers records too, as in
`record R(Metre V) : Wrapper<Metre>(V)`.

Every flow compares the positions of the target with the positions of the value. The flows are assignments,
initializers, arguments, returns, casts, and conversions between delegates. A `Func<(Second, Metre)>` assigned to a
`Func<(Metre, Second)>` reports once for each mismatched position.
[What each position accepts](#what-each-position-accepts) gives the rule for each kind of position.

## How quantities combine

Products and quotients add and subtract exponents. Sums, differences, and comparisons require equal dimensions:

$$
[a \cdot b] = [a]\,[b], \qquad [a \,/\, b] = [a]\,[b]^{-1}, \qquad [a \pm b] = [a] = [b]
$$

| Expression | Result | Check |
| --- | --- | --- |
| `a * b`, `a / b` | Exponents added or subtracted | None |
| `a + b`, `a - b` | The common dimension | [QNT001](diagnostics.md#qnt001) if they differ |
| `a % b` | The dimension of `a`. Never absolute. | QNT001 if they differ |
| `++a`, `a++`, `--a`, `a--` | The operand's quantity. Absolute stays absolute. | None |
| `==`, `!=`, `<`, `<=`, `>`, `>=` | Not a quantity | QNT001 if they differ |
| `-a`, `+a`, `(a)`, casts to `float`, `double`, or a non-alias type | The operand's quantity | None |
| `(Kelvin)a`, a cast to a catalog alias or a vector of one such as `(Vector<Pascal>)a` | The alias's quantity | [QNT008](diagnostics.md#qnt008) if `a` is known and differs |
| `c ? a : b`, `a ?? b` | The common dimension, otherwise unknown. A branch that throws is skipped. | QNT001 if both branches are known and differ |
| `x switch { ... }` | The common dimension of the arms, otherwise unknown | QNT001 if two known arms differ. Arms that throw are skipped. |
| `Abs`, `Clamp`, `Max`, `MaxMagnitude`, `Min`, `MinMagnitude`, `Hypot`, `IEEERemainder`, `Ieee754Remainder` on `Math`, `MathF`, `float`, or `double`. `MaxNumber`, `MinNumber`, `MaxMagnitudeNumber`, and `MinMagnitudeNumber` on `float` or `double` only. | The common dimension. `Hypot` and the remainders are never absolute. The others stay absolute when every known argument is absolute. | [QNT003](diagnostics.md#qnt003) if arguments differ |
| `CopySign(x, y)` on `Math`, `MathF`, `float`, or `double` | $[x]$ | None, because `y` only supplies a sign |
| `Sqrt(x)` on `Math`, `MathF`, `float`, or `double` | $[x]^{1/2}$ when every exponent of $[x]$ is even, otherwise unknown | None |
| `Cbrt(x)` | $[x]^{1/3}$ when every exponent is divisible by 3, otherwise unknown | None |
| `RootN(x, n)` on `float` or `double`, constant integer `n` other than 0 | $[x]^{1/n}$ when every exponent is divisible by `n`, otherwise unknown. A variable `n` gives unknown. | None |
| `Pow(x, y)`, constant integer `y` | $[x]^{y}$. A zero `y` is dimensionless. A literal `x` gives a literal. | None |
| `Pow(x, k/n)`, constant `y` equal to a fraction with `n` from 2 to 12 | $[x]^{k/n}$ when every exponent times `k` is divisible by `n`, otherwise unknown. `0.5` is `Sqrt(x)`. | None |
| `Pow(x, y)`, constant `y` that is not such a fraction | Dimensionless for a dimensionless `x`, otherwise unknown | [QNT006](diagnostics.md#qnt006) if `x` is known and not dimensionless |
| `Pow(x, y)`, variable `y` | Unknown for an unknown `x`. Otherwise dimensionless, and two literals give a literal. | [QNT006](diagnostics.md#qnt006) if `x` or `y` is known and not dimensionless |
| `Atan2(y, x)`, `Atan2Pi(y, x)` | Dimensionless. Two literals give a literal. | QNT003 if `y` and `x` differ. Two lengths are correct. |
| `FusedMultiplyAdd(a, b, c)` on `Math`, `MathF`, `float`, or `double`, and `MultiplyAddEstimate` on `float` or `double` | $[a][b]$. An absolute `c` makes the result absolute. | QNT003 if $[c]$ differs from $[a][b]$ |
| `Lerp(a, b, t)` on `float` or `double` | The common dimension of `a` and `b`. Absolute when every known endpoint is absolute. | QNT003 if `a` and `b` differ. QNT006 if `t` is known and not dimensionless. |
| `Exp`, `Log`, `Sin`, `Cos`, `Tanh`, and the other transcendental functions on `Math`, `MathF`, `float`, or `double` | Dimensionless. A literal argument gives a literal. | [QNT006](diagnostics.md#qnt006) if an argument is known and not dimensionless |
| `Sum`, `Min`, `Max`, `Average` of `System.Linq` on a sequence, with or without a selector | The element quantity, or the return of the selector. `Sum` is never absolute. The others stay absolute when the element is. | None |
| `Exchange`, `CompareExchange`, `Add`, `Increment`, `Decrement`, `Read` of `Interlocked` or `Volatile` on a numeric `ref` | The quantity of the location | QNT003 if a stored value differs from the location, like an assignment. QNT001 if a `CompareExchange` comparand differs. `Add` follows `+=`. `Increment` and `Decrement` follow `++` and `--`. `Write` stores like `Exchange`. |
| `x.Equals(y)`, `x.CompareTo(y)` on a number, `object.Equals(x, y)` | Not a quantity | QNT001 if both sides are known and differ |
| `Join`, `GroupJoin`, `LeftJoin`, `RightJoin` of `System.Linq`, and `join ... on a equals b` | Not a quantity | QNT001 if the two key selectors return known, different quantities |
| A call with a declared return quantity | That quantity | None |
| Anything else | Unknown | None |

A product is never an error. A wrong formula shows up where its result meets a declaration:

```csharp
internal static Newton Force(Kilogram m, Metre d, Second t) => m * d / t;
// QNT004: Returned expression has quantity 'length^1 mass^1 time^-1',
//         but the method returns 'length^1 mass^1 time^-2' (Newton). The value has an extra factor of 'time'.
```

A dimensionless alias such as `Ratio` is a known quantity, not a literal. Multiplying by it keeps the other operand's
dimension. Adding it to a length is an error, as is passing it where a length is required. A computed value such as
`d / d` behaves the same way.

A square root halves each exponent, so a sound speed comes out as a velocity:

$$
\left[\sqrt{\gamma p / \rho}\right] = \left(M\,L^{-1}\,T^{-2} \cdot M^{-1}\,L^{3}\right)^{1/2} = L\,T^{-1}
$$

Exponents are integers, so `MathF.Sqrt(distance)` has no dimension in the model. Its result is unknown, not an error.
A square root of a literal is a literal. `Cbrt` and `RootN` follow the same rule with a divisor of 3 or `n`.

`Pow` with a constant integer exponent multiplies the exponents, so `MathF.Pow(length, 2f)` is an area. A constant
fraction such as `1.5` is $3/2$. The analyzer multiplies the exponents by 3 and divides by 2, so `Pow(area, 1.5f)` is a
volume. `Pow(length, 1.5f)` is unknown, because the exponent 3/2 is not an integer. A variable exponent could give any
power, so `Pow` then needs a dimensionless base and exponent. `MathF.Pow(length, n)` reports QNT006. An unannotated
base stays unknown, so `Metre y = MathF.Pow(raw, n);` passes. A constant such as `0.37` has no fraction, so a base with
a dimension would get no unit. `MathF.Pow(pressure, 0.37f)` reports QNT006 on the base. Write
`MathF.Pow(pressure / referencePressure, 0.37f)` instead. A fraction with a numerator above 65536 is valid but outside
the range of the model, so its result is unknown and nothing is reported.

`Atan2(dy, dx)` divides two values and takes an angle, so the arguments need the same dimension and the result is
dimensionless. QNT006 does not apply, because two lengths are correct.

An exponential, logarithm, or trigonometric function has no dimension to give back, because its Taylor series adds
terms of every power of the argument. Such a series is valid only when the argument is dimensionless. The analyzer
reports a known argument with a dimension, and the result is a dimensionless number:

```csharp
Metre y = amplitude * MathF.Sin(omega * t);   // length * dimensionless
```

The result is dimensionless even when the argument is unknown, so `Metre m = MathF.Sin(raw);` is
[QNT002](diagnostics.md#qnt002). If every argument is a literal, the result is a literal. `SinCos` returns a tuple,
so its result is unknown, but its argument is still checked. `Atan2` takes two arguments of one dimension, so it is
not in this group.

### Library calls that return a plain number

The LINQ aggregates return a plain `float` or `double`, so the inferred type arguments cannot carry a quantity out of
them. `lengths.Sum()` would lose the unit and give a false [QNT003](diagnostics.md#qnt003) when it meets a `Metre`
parameter. The analyzer has a rule for `Sum`, `Min`, `Max`, and `Average` instead. The result is the element quantity of
the sequence, or the return of the selector in `lengths.Sum(x => x * 2f)`. `Count` and `LongCount` count items, so they
stay plain. The elements of a sequence with a type-parameter type, as in `TList : IList<Metre>`, are out of sight.
The result then has no quantity and no check applies, like `list.First()`.

`Sum` drops the absolute flag. A sum of absolute values is not an absolute value, which is why `+` rejects it. `Min`,
`Max`, and `Average` of absolute values are absolute, so `readings.Max() - readings.Min()` is a difference.

`Interlocked.Exchange(ref length, value)`, `CompareExchange`, and `Volatile.Write` store a value in the location of the
`ref` argument. Their parameters are plain `float`, so the declared quantity of the location gives the target. The
store follows the rule of an assignment. `Interlocked.Exchange(ref length, time)` is QNT003 on `time`, and a plain
`float` passes like in `length = raw;`. The comparand of `CompareExchange` follows the rule of `==`, so a comparand with
another quantity is [QNT001](diagnostics.md#qnt001). `Exchange`, `CompareExchange`, and `Volatile.Read` return the old
value, so `Second s = Volatile.Read(ref length);` is [QNT002](diagnostics.md#qnt002). The generic overloads need a
reference type, so they never hold a quantity.

`Interlocked.Add(ref count, value)` has integer overloads only, so it applies to quantities with integer storage. It is
`count += value` in a thread-safe form and follows the rule of `+=`. A plain value passes, as in `count += raw;`. A
mismatched quantity is QNT002, and two absolute quantities are QNT001. The result is the new value with the quantity of
the location. `Interlocked.Increment` and `Decrement` take only the location. They return the new value with the
quantity of the location, like `++` and `--`, so `Bytes b = Interlocked.Increment(ref count);` is QNT002 for a `Count`.
`And` and `Or` follow the bitwise rule, so their results are unknown.

`length.Equals(time)` and `length.CompareTo(time)` are comparisons in a method form, and `==` already rejects the same
pair. The analyzer reports them as [QNT001](diagnostics.md#qnt001) with the method name as the operator text. A boxed
operand counts as its number, so `object.Equals(length, time)` reports too. A literal or unknown side stays silent.

A join matches its keys with `==`, so the two key selectors must return the same quantity. The query clause
`join y in times on x equals y` over a `Metre` sequence `x` is [QNT001](diagnostics.md#qnt001). So is
`lengths.Join(times, x => x, y => y, ...)`. The rule also covers `GroupJoin`, `LeftJoin`, and `RightJoin`. The operator
text is `equals` for the query clause and the method name for a call. The report covers the `x equals y` part of a
clause and the whole call otherwise. The key type is an inferred type argument, and the analyzer does not compare those,
so a targeted rule compares the returns of the selectors. An anonymous key compares by member. An unknown or literal
key stays silent. An untyped lambda parameter of a `Queryable` call has no quantity, so only a typed member can
mismatch there.

A range variable with a written type, as in `join Second y in raws on x equals y`, compiles to `raws.Cast<Second>()`.
The analyzer reads the type like the type argument of that call, so `y` is a time whatever `raws` holds. The key
comparison then reports QNT001 for a `Metre` key `x`. `(from Second s in raws select s).First()` is a time, so
assigning it to a `Metre` is [QNT002](diagnostics.md#qnt002). The `Cast` call is a claim and gets no report of its own,
in query syntax and in method syntax.

## What each position accepts

Unknown values matter at declarations, so the rules differ by place on purpose. Two facts choose the rule. One is the
place where the value flows. The other is the path from the root of the written type to the position.

For the root of a type, the place decides:

| Position | Target is known | Target is unknown |
| --- | --- | --- |
| Assignment, initializer, optional parameter default, `+=`, `-=`, `??=` | Same dimension, a literal, or unknown | Literal, unknown, or dimensionless |
| `*=`, `/=` | The result must keep the target's dimension. A literal or unknown factor is accepted. | Literal, unknown, or dimensionless factor |
| Argument | Same dimension or a literal. Unknown is an error. | Anything |
| `params` argument | Each value is an argument checked against the element quantity | Anything |
| `return` | Same dimension, a literal, or unknown | Literal, unknown, or dimensionless |
| `yield return` | Like `return`, against the element quantity of the iterator | Literal, unknown, or dimensionless |

An unknown value can be assigned to a quantity, but not passed as one. `Kelvin t = raw;` is how raw data gets its unit,
so the analyzer reads it as a claim by the author. At a call site, a raw `float` is more often a missing annotation, so
`Accept(raw)` is [QNT003](diagnostics.md#qnt003). A cast states the claim at the call site, so `Accept((Kelvin)raw)`
passes.

A known quantity cannot become unknown. `float x = pressure;` would drop the unit, so it is
[QNT002](diagnostics.md#qnt002). `var x = pressure;` keeps the unit. A cast to `float` or `double` is transparent, so
`float x = (float)pressure;` is also reported. Discards are exempt.

A cast to an alias is a claim. It gives an unknown value or a literal the alias's quantity. A known value must already
have the same dimension and a compatible kind, or the cast is [QNT008](diagnostics.md#qnt008). The cast can add a kind
to a kindless value, as in `(NewtonMetre)(force * distance)`. The analyzer reads the cast type as written, so a cast to
`Vector<Pascal>` claims the lane quantity the same way. A cast to a pointer type compares the pointee, so
`(Second*)lengths` for a `Metre*` is QNT008. A cast through an integer, as in `(Metre*)(nint)times`, ends the shape of
the pointer and passes.

### Positions below the root

A path from the root to a position crosses edges of two kinds. A value edge copies the value into a slot of the
declared type. Tuple elements and the return of a delegate are value edges. A shared edge exposes storage of another
type. Array elements, collection elements, and other type arguments are shared edges.

A copy can drop a unit, so a value edge keeps the root rules. A shared edge is a view of the same storage, and plain
`float[]` APIs are common. A shared edge therefore reports only when both sides have a known quantity.

| Path to the position | Assignment, initializer, return | Argument |
| --- | --- | --- |
| The root | The assignment rule. A known value in a plain numeric target is an error. | The argument rule. Unknown is an error. |
| Value edges only, or an element of a collection literal | The assignment rule. A known value in a plain numeric target is an error. | The target must be known. An unknown value passes. A plain target is silent. |
| Any shared edge | Both sides must be known | Both sides must be known |

```csharp
(Metre, float) t = (length, time);   // QNT002 on time: the plain element drops the unit
float[] g = [length];                // QNT002: an element of a literal follows the value rule
float[] xs = lengths;                // passes: a shared edge with a plain side
Metre[] ys = pascals;                // QNT002: both element quantities are known
Func<float> f = GetLength;           // QNT004: the delegate return is a value edge
```

A target that is not a number accepts a known value. `object o = length;`, `IComparable c = length;`,
`dynamic d = length;`, and `return length;` from an `object` method are silent. The number is boxed and not converted,
so no unit is lost. `double d = length;` is still [QNT002](diagnostics.md#qnt002), because a numeric target is a plain
number.

The position chooses the diagnostic. [QNT002](diagnostics.md#qnt002) is an assignment or initializer,
[QNT003](diagnostics.md#qnt003) is an argument, and [QNT004](diagnostics.md#qnt004) is a return. A cast reports
[QNT008](diagnostics.md#qnt008) at every position, so `(Metre[])seconds` is an error. A literal element and a tuple
literal element report on the element. A spread follows the shared rule and reports on the spread, as in
`[..seconds, length]`. Any other value reports on the whole value, once for each mismatched position.

A method group has no returned expression, so it reports on the group. A return conflict is QNT004. A parameter
conflict is QNT003 and needs a known quantity on both sides. The delegate parameter plays the argument, so the check
swaps target and value there. With `delegate void Take(Metre m);` and `void F(Second s)`, `Take t = F;` is QNT003.

Whole collections cover arrays, `Span<T>`, `Memory<T>`, and types that implement `IEnumerable<T>`. A `Vector<Pascal>[]`
has the element quantity of its lanes. A collection expression takes the element quantity of its target, so
`foreach (var x in (Metre[])[a, b])` loops over lengths. `new[] { length }` and `stackalloc Metre[] { time }` follow the
same rules at every level, as in `Metre[][] n = [[time]];`.

A collection type that does not implement `IEnumerable<T>` has no element in its interface. A collection expression
then takes the element from the way the compiler builds the collection. A type with `[CollectionBuilder]` takes the span
parameter of the builder method. Any other type takes the parameter of its public `Add` method. Given a `Create` method
with `ReadOnlySpan<Metre>`, the line `Built b = [time];` is [QNT002](diagnostics.md#qnt002). A plain
`IEnumerable<float>` on the same type does not hide the builder.

The compiler picks an `Add` overload for each element, and Roslyn does not say which. Magnitudo binds the same call
itself, as `default(Labels).Add(time)` at the position of the literal. The compiler then applies its own rules for
accessibility, base types, conversions, and generic or `params` overloads. A type with one plain `Add` method skips the
binding. The bound overload gives the quantity of the element. With `Add(string)` next to `Add(Metre)`,
`Labels l = [time];` is [QNT002](diagnostics.md#qnt002). The same holds for `[.. times]`, which binds with an item of
`times`. `Add(Metre64)` next to `Add(Second)` takes a `Metre` element in `Add(Second)`, because `float` converts to
itself better than to `double`. So `[length]` is QNT002 and `[time]` is not.

A generic `Add<T>(T)` that wins the binding accepts any element, so the element is not checked. A non-generic overload
with an equal conversion wins over it. A `params` overload binds in its normal form when the element converts to the
array. Otherwise it binds in its expanded form, and the element meets the item type. Given `Add(params Second[] times)`,
`[time]` and `[.. times]` meet `Second`, and `[times]` meets `Second[]`. An `Add` call that fails or stays ambiguous
leaves the element unchecked, as does an extension `Add`. The collection initializer `new Recipe { eggs, flour }` binds
the call itself and checks each argument.

### Other expressions that carry a shape

- An element access gives the element of its receiver, and the element can be a structure. `jagged[0][1]` is a length
  for a `Metre[][]`, `jagged[0]` is a `Metre[]`, and `pairs[0].Item2` is the second element of a `(Metre, Second)[]`. An
  indexer of a type or a delegate in a collection works the same way, so `handlers["a"](time)` checks `time` against the
  parameter of a `Dictionary<string, Func<Metre, Metre>>`.
- An index on a call result reads the element of the call. `Array.Empty<Metre>()[0]` is a length.
- A `^1` index on a type with a `Length` or `Count` and an `int` indexer reads that indexer. `list[^1]` is the element
  of a `List<Metre>`.
- A null-conditional access has the shape of its member. With `Metre[] Arr`, `holder?.Arr` is a `Metre[]`, and so are
  `var a = holder?.Arr;` and `(holder?.Arr)![0]`.
- A target-typed `new(...)` takes the shape of the slot that receives it. `Box<Metre> b = new(time);` is
  [QNT003](diagnostics.md#qnt003) on `time`.
- An assignment used as a value has the shape of its target. `Second s = (length = 5f);` is
  [QNT002](diagnostics.md#qnt002), and `Take(length += 5f)` passes a length. `??=` keeps the rule of `??`.
- `default(Second)` has the quantity of the written type. A bare `default` is a literal, and so is `default(float)`.
- A nested member initializer checks the member as a collection. In `new Outer { Arr = { [0] = length } }`, the target
  is the `Metre[]` that `Arr` holds. `List = { time }`, `Map = { [1] = time }`, and `Map = { { 1, time } }` are checked
  like the same calls on a `List<Metre>` and a `Dictionary<int, Metre>`.
- A nullable value has the shape of its underlying value, and so do its members. With `Metre? n`, `n.Value`,
  `n.GetValueOrDefault()`, and the variable `q` of `n is { } q` are lengths. `Nullable<Metre>` reads like `Metre?`.
- A lambda with a default value, such as `(Metre x = 5f) => x`, has a delegate type of its own. The analyzer keeps its
  parameters and its return, so calling `f()` gives a length.
- A slice has the shape of its receiver, so `Second[] s = lengths[1..3];` is QNT002.
- A span or memory made from a collection keeps the element quantity. `lengths.AsSpan()`, `lengths.AsSpan(1, 2)`,
  `lengths.AsMemory()`, `CollectionsMarshal.AsSpan(list)`, and `span.Slice(1)` hold lengths for a `Metre[]`. So
  `Second s = lengths.AsSpan()[0];` is [QNT002](diagnostics.md#qnt002). `AsSpan<T>` is a generic method, and its `T`
  comes from the array, see [inferred type arguments](#inferred-type-arguments).
- An `[InlineArray]` struct is a collection of its field. An element, a loop variable, and a slice have the quantity of
  the field. A slice is a span, so `Span<Second> s = buf[1..3];` is QNT002 for a `Buf` of lengths. The struct converts
  to `Span<T>` and `ReadOnlySpan<T>` with the same element.
- A `Span<T>` meets a `ReadOnlySpan<T>`, and a `Memory<T>` meets a `ReadOnlyMemory<T>`, at the element. So
  `ReadOnlySpan<Second> r = lengthSpan;` is QNT002, and `ReadOnlySpan<float> r = lengthSpan;` passes.
- A member of an anonymous object keeps the quantity of its initializer. The member writes no type, so an implicit
  array in it has no slot to check against.
- A pointer has the shape of the type it points at. With `Metre* p`, `*p` and `p[i]` are lengths on both sides of an
  assignment. `*p = time` is [QNT002](diagnostics.md#qnt002), and `Second s = *p;` is too. A `float*` is a plain target,
  so `*raw = length` is QNT002 for the lost unit.
- `&length` points at a length, also in a `var` declaration. Two pointers view the same storage, so `Metre* p = times;`
  for a `Second*` is QNT002. A pointer to a plain `float` on either side passes.
- A `fixed` statement points at the elements of its source. `fixed (Metre* p = lengths)`, `fixed (Metre* p = span)`, and
  `fixed (Metre* p = &length)` give lengths. `fixed (Metre* p = times)` is QNT002 on `times`, because the pointer would
  read seconds as lengths. A string and a type with its own `GetPinnableReference` give no quantity.
- A call through a function pointer follows the rules of a delegate call. With `delegate*<Metre, Second> p`, the call
  `p(time)` is [QNT003](diagnostics.md#qnt003) and `Metre m = p(length);` is QNT002. A function pointer type names no
  parameters, so QNT003 names the position, as in `'#1'`. Assigning a pointer with another signature, such as a
  `delegate*<Second, Second>`, is QNT002. A plain `delegate*<float, float>` passes.
- A `with` expression has the shape of its operand.
- `await` reads the result of any awaitable, including a custom one. `Second s = await t;` is QNT002 for a
  `Task<Metre>`.

### Conditionals and coalesce

A conditional, a coalesce, a switch expression, or a `??=` assignment has the shape of its branches. Two scalar
branches merge under the rule of the table above. Two arrays, collections, or tuples compare position by position, with
the rule of a shared edge for elements. `Metre[] a = flag ? lengths : times;` is [QNT001](diagnostics.md#qnt001) when
`times` holds `Second` values. A mismatched position is unknown in the result, like a mismatched scalar. A switch
expression merges all of its arms in order and skips the arms that throw. An arm written as `new()` or `[]` takes its
type from the other arms, so it is skipped too. Arms of a switch expression compare like the branches of a conditional.
`Metre[] b = raw switch { 1f => lengths, _ => times };` is QNT001 when `times` holds `Second` values.
When no slot names a type, as in `var a = flag ? lm : [time];` for a `List<Metre> lm`, the elements of the `[...]`
branch meet the shape of the other branches. `time` is [QNT002](diagnostics.md#qnt002). `new() { time }` and
`maybe ?? [time]` work the same way.

A lambda or method group in a branch is checked against the slot that receives the expression. When no slot names a
type, as in `var pick = flag ? f : (Metre x = 1f) => x;`, the natural delegates of the branches merge. Then `pick()`
is a length. When one branch has a delegate type, as in `var c = flag ? fl : () => time;` for a `Func<Metre> fl`, the
conditional has that type and the lambda meets it. The lambda is [QNT004](diagnostics.md#qnt004), and `c()` is a length.

Two anonymous objects compare their members by name. `flag ? new { V = length } : new { V = time }` is
[QNT001](diagnostics.md#qnt001) once for `V`. The same holds for an implicit array and for a write to a variable, an
element, or a tuple position. After `var a = new { V = length };`, the write `a = new { V = time };` is
[QNT002](diagnostics.md#qnt002) on `time`. A value that is not a creation, such as `a = b;`, reports on the whole value.

### Implicit arrays

The elements of `new[] { a, b }` merge by the rule of a conditional. `new[] { length, 5f }` is a `Metre[]` because the
literal adopts the length. `new[] { length, time }` is [QNT001](diagnostics.md#qnt001) with the operator text `new[]`,
and its element has no quantity. The members of anonymous objects compare by name, so
`new[] { new { V = length }, new { V = time } }` is QNT001 too. An element with an unknown quantity takes no part. A
nested implicit array is an element with a shape of its own, so `new[] { new[] { length }, new[] { time } }` is QNT001
as well. An inner array that mixes quantities reports at its own `new[]`, and the outer array sees no quantity there. An
array with a target, as in `Metre[] a = new[] { length, time };`, checks each element against the target and reports
[QNT002](diagnostics.md#qnt002) instead.

A collection expression has no type of its own. In an implicit array it takes the type of the siblings that have one.
`new[] { new[] { length }, [time] }` holds a `Metre[]` and a `Second[]`, so it is QNT001 at the outer `new[]`. A
sibling can be any collection with one element type, as in `new[] { list, [time] }` for a `List<Metre>`. A spread counts
through its source. A literal that mixes quantities in its own elements, such as `[length, .. times]`, is QNT001 too.
With a known target, as in `Metre[][] a = new[] { new[] { length }, [time] };`, the report is QNT002 on `time`. A
sibling with no elements, a literal element, or the same quantity stays silent. A collection expression inside a
sibling literal needs no typed sibling of its own. `new[] { new[] { new[] { length } }, [[time]] }` is QNT001, because
the inner `[time]` meets the nested lengths. A collection expression with no sibling at all checks only against the
target.

### Operators and compound assignment

`*=` and `/=` compute the new dimension and compare it with the target. Only a dimensionless factor or a literal keeps
the target's dimension, so `distance *= time` is an error and `distance *= 2f` is not.

Compound assignment follows the same rule for an unannotated numeric target. `float total = 0f; total += pressure;`
is [QNT002](diagnostics.md#qnt002) because `total` would drop the unit. `total *= pressure` and `total /= pressure` are
errors for the same reason, and `total *= ratio` is not. String concatenation with `+=` is not checked.

A user-defined operator is a call. The analyzer checks each operand against the parameter, as seen through the generic
type. With `operator +(Vec<T>, Vec<T>)`, `Vec<Metre> + Vec<Second>` is QNT003 on the right operand. A C# 14
`operator +=` checks its value the same way. The result has the quantity of the operator return.

`++` and `--` add a literal 1, so the value has the quantity of the operand. `Second s = length++;` is
[QNT002](diagnostics.md#qnt002), and `Take(length++)` passes a length. The operand stays absolute, because a point moved
by a step is still a point. A static `operator ++(Vec<T> v)` is a call, and the result takes the declared return of
the operator. The operand always has the type of the operator, so the parameter needs no check. A C# 14 instance
operator `void operator ++()` has no parameter and changes the operand in place. The value keeps the quantity of the
operand.

`%` is a subtraction for dimensions. A remainder only makes sense for a divisor of the same quantity, so `length % time`
is [QNT001](diagnostics.md#qnt001) and `length %= time` is QNT002. A literal takes the quantity of the other operand.
The result has the quantity of the dividend, with the kind kept when both sides agree. The result is never absolute.
The remainder of a point such as a `Kelvin` by a period is a step inside the period, so `t % period` is a difference.
The analyzer does not report an absolute dividend. `IEEERemainder` and `Ieee754Remainder` follow the same rule as
`Min` and `Max`, so mismatched arguments are [QNT003](diagnostics.md#qnt003).

A tuple comparison checks each position. `(length, time) == (time, length)` is QNT001 once for each mismatched position.

### Returns, lambdas, and method groups

A `return` is checked against the function that contains it. A local function is checked like a method. An `async`
method is checked against the awaited type, so `async Task<Metre[]> M() => seconds` reports like a synchronous one.

A `yield return` follows the `return` rule against the element quantity of the iterator. That quantity comes from
`IEnumerable<Metre>`, `IEnumerator<Metre>`, `IAsyncEnumerable<Metre>`, or `[return: ElementQuantity]`. The plain rule
applies, so `yield return length;` in an `IEnumerable<float>` iterator is QNT004. An unknown value is a claim, so
`yield return raw;` passes.

A lambda is checked when it declares a return quantity, as in `Kelvin () => t`, or when it converts to a delegate with
aliases. The delegate can be a declared type such as `delegate Metre Measure();`. It can also be a generic delegate
whose type arguments write the aliases, as in `Func<Kelvin> f = () => pressure;`, which is QNT004. The written type can
be a local, a field, a property, an assignment target, a parameter, a return type, an event, or a conditional branch.

An untyped lambda parameter takes the alias of the matching delegate parameter. In `Func<Metre, Second> f = m => ...`,
`m` is a length. In `Changed += v => ...` on an `event Action<Metre>`, `v` is a length. The same holds for a lambda
inside another lambda. A call through the delegate checks its arguments, so `f(time)` is QNT003 and an unannotated
`f(raw)` is too.

A lambda or method group with no target keeps its own signature. `var f = (Metre m) => m * 2f;` is a delegate from a
length to a length, so `f(time)` is QNT003 and `Second s = f(length);` is QNT002. `var g = GetLength;` works the same
way.

A lambda passed as an argument follows the parameter of the method in source. With `void Run(Func<Metre> f)`, the call
`Run(() => time)` is QNT004 on `time`. An alias written in the method signature still counts, as in
`void Declared<T>(Func<T, Metre> f)`.

A lambda that converts to `Expression<TDelegate>` reads the signature of `TDelegate`.
`Expression<Func<Metre>> e = () => time;` is QNT004 like the `Func<Metre>` form. This also holds for the `Queryable`
methods. `Second s = q.Max(r => r.X);` is [QNT002](diagnostics.md#qnt002) when `X` is a length.

A default value of a parameter is an initializer. `void Move(Metre step = Start)` is QNT002 when `Start` is a
`const Second`. A literal default passes. The rule holds for a method, a lambda, and a local function.

A method group takes the alias from the type as written. `Func<Metre> f = Gen<Second>;` is QNT004 because the group
writes `Second` as the type argument. `Func<Metre> f = gs.Get;` reads `G<Second>` from the declaration of `gs`. An
inferred type argument writes no alias, so `list.Select(Id)` is not checked.

### Inferred type arguments

A generic call that writes no type arguments gets them from its arguments. In `Second s = lengths.First();` the receiver
is a `Metre[]`, so `TSource` is a length and the assignment is [QNT002](diagnostics.md#qnt002). A lambda reads the same
answer. In `lengths.Select(x => x * 2f)` the parameter `x` is a length, and the lambda return gives `TResult`. A query
expression is a call to the same methods, so `from x in lengths select x * 2f` works the same way. For
`T Apply<T>(Func<T> f)`, the call `Apply(() => time)` returns a time, so `float f = Apply(() => time);` is QNT002.

A lambda reads the type arguments that the other arguments bind. It also reads the ones that the lambdas before it bind.
In `lengths.SelectMany(x => times, (x, y) => y)` the second lambda gets `y` from the return of the first. Without this
order, `TCollection` would have no answer when the second lambda needs it. A query with two `from` clauses compiles to
this call, so `from x in lengths from y in times select y` has times. A written type works in the second clause too.
`from x in lengths from Second y in raws select y` has times, whatever `raws` holds. The return of a lambda is not
checked against what an earlier lambda bound. `Join` has its own rule for the two key selectors.

The first argument with a known quantity wins. A later argument with another quantity leaves the type argument without
an answer, so `Pick(length, time)` for `T Pick<T>(T a, T b)` has an unknown result and reports nothing. A literal or a
plain `float` never binds. Inferred type arguments feed the result of the call and the lambdas. They do not check
arguments, so `Pick(length, raw)` is silent.

A type parameter can bind to an anonymous type. The members of the type keep their quantities, so
`lengths.Select(x => new { V = x }).First().V` is a length. The same holds for a query with `select new { ... }`,
`SelectMany`, and an implicit array of anonymous objects. A join returns the shape of its `select`. A separate rule
compares its key selectors.

`Task.WhenAll(one, two)` for two `Task<Metre>` values has a `Metre[]` result. The type argument comes from the awaited
tasks, in the `params` form, the collection form, and an array. The listed tasks of the `params` form must agree like
the elements of an implicit array. `Task.WhenAll(length, time)` for a `Task<Metre>` and a `Task<Second>` is
[QNT001](diagnostics.md#qnt001) with the operator text `Task.WhenAll`.

A member of a C# 14 extension block takes the type parameters of the block from the receiver. With
`extension<T>(IEnumerable<T> xs)` and a `T Head` property, `lengths.Head` on a `Metre[]` is a length.

The receiver also meets the parameter of the block. A classic extension method such as `Plus(this Metre x, Metre y)`
receives the receiver as its first argument. A block member has no such argument, so the analyzer compares the receiver
with the block parameter itself. With `extension(Metre x)`, the call `time.Plus(length)` and the property `time.Doubled`
are [QNT003](diagnostics.md#qnt003) on `time`. A generic block binds its type parameters from the receiver, so it never
conflicts with it.

### Params, out, and ref arguments

A `params` parameter checks each value of the expanded call against its element. `Sum(a, time)` reports QNT003 for
`time`, and `Sum(raw)` reports it too, as for a scalar parameter. The element can be a tuple. With
`params (Metre, Second)[]`, the call `Pairs((time, time))` reports the first `time`. Passing a whole array, as in
`Sum(heights)`, uses the collection rule. The expanded form of a C# 13 `params` collection works the same way,
including `params ReadOnlySpan<Metre>`.

An `out` argument is checked in reverse. The parameter hands its value to the variable of the caller, so the variable
is the target. With `void Read(out (Metre, Second) pair)`, the call `Read(out (Second, Second) p)` reports QNT003. The
same holds for an `out Metre[]` parameter and a `Second[]` variable. A discard such as `out _` and an `out var`
declaration cannot disagree, so the analyzer skips them.

A `ref` argument flows in both directions. Going in, it follows the argument rule. Coming out, it follows the
assignment rule, so a `(float, Second)` variable for a `ref (Metre, Second)` parameter is QNT003 on the dropped unit. An
unannotated `ref float` or generic `ref T` accepts anything, so `Swap(ref a, ref b)` works on two `Metre` locals.

## Loops, tuples, and patterns

Some declarations have a variable that the analyzer cannot read from an initializer. It reads the variable from the
alias written in the declaration, or from the value that the construct unpacks.

A `foreach` variable with an alias type has that quantity. A `var` loop variable takes the element quantity of the
collection:

```csharp
foreach (var h in heights) { Second t = h; }   // QNT002: h is a length
foreach (Metre h in pressures) { }             // QNT002 on the type: the elements are pressures
foreach (float h in heights) { }               // QNT002: the loop variable drops the unit
```

The explicit type is compared with the element quantity like an initializer. A `Vector<Pascal>` loop variable follows
the lane rules. A `var` dictionary entry is a `KeyValuePair`, so `kv.Value` has the value quantity.

A type needs no `IEnumerable<T>` to be a loop source. The compiler also accepts a type with a `GetEnumerator` method
whose result has a `MoveNext` method and a `Current` property. The analyzer projects `GetEnumerator()` through the
collection and `Current` through the enumerator. A class that returns `IEnumerator<Metre>`, a struct enumerator with a
`Metre Current`, a `Walker<T>` of a `Tape<Metre>`, and an extension `GetEnumerator` all give a length. `await foreach`
reads `GetAsyncEnumerator` the same way.

A tuple type written with aliases gives each element a quantity. `t.Distance`, `t.Item1`, and a field of a tuple
returned by a method all read the declared tuple type of the symbol they come from. A `var` tuple has no written
type, so its fields take the quantities of its initializer. `var t = (distance, time);` makes `t.Item1` a length.
[What each position accepts](#positions-below-the-root) explains which mismatches report and where.

```csharp
static (Metre Distance, Second Time) Pair(Metre d, Second t) => (t, d);   // QNT004 twice
```

A deconstruction gives each variable the quantity of the matching element. An explicit alias must agree with the
element (QNT002). A `var` variable takes the element quantity, whether the right side is a tuple literal or a call
with an alias tuple type:

```csharp
var (d, t) = Pair(x, y);        // d is a length, t is a time
(Second s, Metre m) = Pair(x, y);   // QNT002 twice
```

A type with a `Deconstruct` method works like a tuple. The variables take the quantities of the out parameters, and a
nested deconstruction follows the nested `Deconstruct`. The generated `Deconstruct` of a positional record gives each
variable the quantity of its property. A `foreach` that deconstructs its element works the same way.
The variables take the element of the collection, as in `(Metre, Second)[] pairs`. An explicit alias that disagrees is
QNT002:

```csharp
foreach (var (d, t) in pairs) { }              // d is a length, t is a time
foreach ((Second s, Metre m) in pairs) { }     // QNT002 twice
```

A declaration pattern takes the quantity of its alias, so `x is Metre m` makes `m` a length. If `x` has a known
quantity that differs, the type in the pattern is QNT002. An unknown input, such as `object`, is a claim. `x is var m`
takes the quantity of `x`. The same holds for `case Metre m:` and for the arms of a switch expression.

C# allows a declaration under `and`, under parentheses, and under a top-level `not`. All of them pass the input to the
declaration, so `nullableTime is not Metre m` and `x is (Metre m and > 0)` compare `Metre` with the quantity of `x`.
Under `or` and a nested `not`, C# rejects the declaration.

A nested pattern takes its input from the matched part. In a property pattern, the input is the property or field, so
`x is { Length: Metre m }` compares `Metre` with the quantity of `Length`. `{ Core.Value: Metre v }` and
`{ Core: { Value: Metre v } }` work the same way. In a positional pattern, the input is the `Deconstruct` out parameter
or the tuple element, so `p is (Metre a, Second b)` checks `a` and `b` against `p`. A `var` pattern such as
`{ Length: var m }` gives `m` the quantity of the member. A member without a quantity is a claim, like an `object`
input. An anonymous object keeps the quantity of each member, so `a is { V: var v }` gives `v` the quantity of `V` for
`var a = new { V = length };`.

A property pattern on a generic input reads the member through the type arguments. With a `Box<Metre>`, the pattern
`box is { Item: Second s }` is QNT002. In a list pattern, an element takes the element quantity of the input, so
`xs is [Second first, ..]` on a `Metre[]` is QNT002. A slice matches the whole collection, so `xs is [_, .. var rest]`
makes `rest` a `Metre[]`.

A constant or relational pattern compares like `==` or the operator it writes. With `const Second Limit = 5f;`, the
patterns `length is Limit`, `length is > Limit`, and `case Limit:` are [QNT001](diagnostics.md#qnt001). So are the same
patterns in a switch expression, in a property pattern, and for each element of a positional pattern. A literal and
a plain `const float` have no quantity, so they pass.

A type pattern checks its alias the same way. `x is Second` and `case Second:` are QNT002 when `x` is a length. A type
that is not a catalog alias, such as `object`, is silent.

## SIMD vectors carry the quantity of their lanes

Vector arithmetic works lane by lane. `a + b` on two `Vector<float>` values is one addition per lane, so the whole
vector is the operand. The analyzer therefore treats a vector like a scalar: a `Vector<Pascal>` is a pressure, and the
rules above apply to it unchanged.

```csharp
static Vector<Pascal> Sum(Vector<Pascal> p, Vector<Kelvin> t) => p + t;
// error QNT001: Operator '+' cannot combine 'length^-1 mass^1 time^-2' (Pascal) and 'temperature' (Kelvin)
```

This page calls it the lane quantity. Write the alias as the type argument of `System.Numerics.Vector<T>`, or of
`Vector64<T>`, `Vector128<T>`, `Vector256<T>`, or `Vector512<T>` in `System.Runtime.Intrinsics`. It works for locals,
fields, parameters, properties, and return types. An element of `Vector<Pascal>[]` or `Span<Vector<Pascal>>` is a
pressure vector. Across assemblies, put `[Quantity("pressure")]` on the `Vector<float>` declaration, and
`[ElementQuantity("pressure")]` on a `Vector<float>[]`.

A lane has the vector's quantity, so `p[0]` is a pressure. `Vector<float> raw = p;` is
[QNT002](diagnostics.md#qnt002), as `float raw = pressure;` is.

### Broadcasts, loads, and stores

A broadcast literal is a literal. `new Vector<float>(0.5f)`, `Vector<float>.Zero`, `Vector<float>.One`, and
`new Vector<float>()` adopt the quantity they meet, so `p * new Vector<float>(0.5f) + Vector<float>.One` is a pressure.
A broadcast of a quantity keeps it: `new Vector<float>(pressure)` is a pressure vector.

A load takes the element quantity of its source. These forms keep it:

- `new Vector<float>(values)`, `new Vector<float>(values, index)`, and `Vector128.Create(values)` with a typed array or
  span. A span made with `AsSpan` or a slice keeps the quantity. `new Vector<float>(values.AsSpan(i))` and
  `new Vector<float>(span[i..])` load the elements of `values` and `span`.
- `Vector.LoadUnsafe(ref values[i])` and `Vector.LoadUnsafe(ref MemoryMarshal.GetArrayDataReference(values), offset)`.
  The analyzer follows `MemoryMarshal.GetArrayDataReference`, `MemoryMarshal.GetReference`, and `Unsafe.Add`.
- `MemoryMarshal.Cast<Pascal, Vector<Pascal>>(values)[i]`.

The alias in `new Vector<Pascal>(values)` has no effect. The quantity comes from `values`.

A store assigns each lane to an element. `p.CopyTo(destination)`, `Vector.StoreUnsafe(p, ref destination[i])`, and the
other stores follow the assignment rules. A `Kelvin[]` destination for a pressure vector is QNT002. So is a plain
`float[]`, because `raw[i] = pressure` is QNT002 too.

### Vector helper methods

Operators on vectors use the rules for scalars. The methods of `System.Numerics.Vector` and of the `Vector64` to
`Vector512` classes follow this table:

| Methods | Result | Check |
| --- | --- | --- |
| `Abs`, `Negate`, `Add`, `Subtract`, `Min`, `Max` and their `Number`, `Native`, and `Magnitude` forms, `Clamp`, `Round`, `Floor`, `Ceiling`, `Truncate` | The common quantity. `Abs`, `Min`, `Max`, and `Clamp` stay absolute when every known operand is absolute. The others are never absolute. | [QNT003](diagnostics.md#qnt003) if operands differ |
| `ConditionalSelect(condition, left, right)` | The common quantity of `left` and `right`. It stays absolute when both are absolute. | QNT003 if they differ. The condition is not checked. |
| `Create`, `CreateScalar`, `Load`, `LoadUnsafe`, `LoadAligned` | The scalar or element quantity. It stays absolute when every known operand is absolute. | QNT003 if `Create` arguments differ |
| `GetElement`, `ToScalar`, `WithElement`, `GetLower`, `GetUpper`, `WithLower`, `WithUpper` | The lane quantity. It stays absolute when every known operand is absolute. | None |
| `Sum` | The lane quantity, never absolute | None |
| The same-lane `AsVector`, `AsVector64` to `AsVector512` | The lane quantity. It stays absolute when every known operand is absolute. | None, because these change the vector type like a cast |
| `Narrow`, `WidenLower`, `WidenUpper`, `ConvertToSingle`, `ConvertToDouble`, `ConvertToInt32`, `ConvertToInt64` | The lane quantity, never absolute | None, because these change width or storage type like a cast |
| `Widen(source, out low, out high)` | None | QNT002 if `low` or `high` does not accept the quantity of `source` |
| `Multiply`, `Dot` | The product | None |
| `Divide` | The quotient | None |
| `FusedMultiplyAdd(a, b, c)`, `MultiplyAddEstimate` | $[a][b]$ | QNT003 if $[c] \ne [a][b]$ |
| `CopySign(value, sign)` | $[\text{value}]$ | None, because `sign` only supplies a sign |
| `Equals`, `LessThan`, `LessThanOrEqual`, `GreaterThan`, `GreaterThanOrEqual`, and their `All` and `Any` forms | Unknown | QNT003 if operands differ |
| `BitwiseAnd`, and the `&` operator | The quantity of the known operand | None |
| `AndNot(value, mask)` | $[\text{value}]$ | None |
| `Store`, `StoreUnsafe`, `StoreAligned`, `StoreAlignedNonTemporal`, `CopyTo`, `TryCopyTo` | None | QNT002 if the destination does not accept the vector |
| `SquareRoot` on `Vector`, `Sqrt` on `Vector64` to `Vector512` | Halved exponents, as for `Math.Sqrt` | None |
| Anything else, including bit casts such as `AsVectorSingle`, `BitwiseOr`, `Xor`, and shifts | Unknown | None |

The first known operand sets the expected quantity, as for `Math.Max`. The analyzer finds operands by parameter type
and position, not by name. An `int` index or an offset is never an operand.

Masks have no quantity. A comparison returns lanes with all bits set or clear, and nothing about that is dimensional.
`value & mask` is the one bitwise operation that keeps a quantity. Each lane is then the value or zero, so the result
has the value's quantity. Kernels use it to clear lanes before a store:

```csharp
Vector<float> keep = Vector.AsVectorSingle(~bothVacuum);
Vector<KilogramPerSquareMetreSecond> cleared = Vector.BitwiseAnd(mass, keep);
```

`Vector2`, `Vector3`, and `Vector4` have no type argument, so they are not lane vectors. A `[Quantity]` attribute or a
catalog line with `Vector3` storage gives the whole value a quantity, but `.X` has none. Hardware intrinsic classes
such as `Avx`, `Sse`, `AdvSimd`, and `Fma` are not covered. Their results are unknown.
