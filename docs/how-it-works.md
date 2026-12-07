# How Magnitudo works

Magnitudo attaches a physical dimension to values that are plain primitives at runtime. The analyzer monitors those
dimensions through expressions and reports a build error where two of them do not agree. This page gives the model
and the rules, and [Diagnostics](diagnostics.md) shows each error and how to correct it.

## Dimensions are exponent vectors

Each quantity has a dimension: a vector of integer exponents for base dimensions that have names. With $L$, $M$, and
$T$ for length, mass, and time:

$$
[\text{velocity}] = L\,T^{-1}, \qquad [\text{force}] = M\,L\,T^{-2}
$$

The catalog writes these as `length=1,time=-1` and `mass=1,length=1,time=-2`. Magnitudo has no list of permitted base
names, so a project can add `tick` or `currency` without a change to Magnitudo.

The analyzer compares exponent vectors and not names, so `Kelvin` and `Kelvin64` agree because the two are
`temperature=1`. Torque and energy also agree unless the catalog gives them different kinds. A kind or the `affine`
option adds rules for compatibility, but it does not change the dimension math. Refer to
[Kinds and absolute quantities](catalog.md#kinds-and-absolute-quantities).

Two known quantities are compatible when their dimensions are equal and they do not have two different kinds. A
product or a quotient has no kind, unless one factor is a literal or a dimensionless value.

## Why aliases erase to primitives

Each catalog line becomes a `global using` alias:

```csharp
global using Kelvin = global::System.Single;
```

You can think of `Kelvin` as a label that only the analyzer reads. In the compiled assembly, `Kelvin` is
`System.Single`. A `Kelvin[]` is a `float[]`, arithmetic is float arithmetic, and the code does not box a value or
put it in a wrapper. There is no Magnitudo type at runtime, so Native AOT, trimming, and vectorization operate as they
do on a usual `float`.

With a wrapper struct, the C# compiler can do the checks. But a wrapper struct also has a cost: a type for each
quantity, operator overloads for each correct product, and problems with each API that has a `float` parameter.
Magnitudo selects the other alternative, so the C# compiler cannot find a difference between `Kelvin` and `Pascal`.
Only the analyzer can find it, and only where the code has annotations.

## Three states

The analyzer puts each expression in one of three states:

| State   | Source                                                                                                                   | Shown in messages as                                                                                            |
|---------|--------------------------------------------------------------------------------------------------------------------------|-----------------------------------------------------------------------------------------------------------------|
| Known   | A declared quantity, or one that the analyzer calculates from known operands                                             | The exponents (for example, `length^1 time^-1`) or `dimensionless`, then the aliases that agree, in parentheses |
| Literal | A numeric literal, a constant of a primitive numeric type such as `float.NaN` or `int.MaxValue`, `default`, or a discard | `numeric literal`                                                                                               |
| Unknown | Plain `float`, a `var` local with an unknown initializer, and all other values that the analyzer cannot monitor          | `unannotated scalar`                                                                                            |

A literal gets the quantity of the other operand, so `distance * 2f + 1f` is a length. An unknown value does not
cause an error in an expression, so `length + someFloat` gives no diagnostic. The analyzer reports errors for two known
quantities that do not agree, or for unknown values at some declaration boundaries. The analyzer cannot examine an
unknown value and does not tell you about it, so enable the opt-in warning [QNT007](diagnostics.md#qnt007) to find those
expressions.

## Where quantities come from

A declaration gets a quantity from its alias type or from an attribute. When a declaration has the two, the analyzer
uses the attribute.

```csharp
Pascal pressure;
static Kelvin Mean(Kelvin a, Kelvin b) => (a + b) / 2f;

[Quantity("pressure")] public float Pressure { get; }
[return: Quantity("temperature")] public static float Read();
```

A `var` local gets the quantity of its initializer, so `var x = pressure;` is a pressure. The first initializer sets
the quantity, and the analyzer compares later assignments with it, as for a `Pascal` local. `x = time;` is
[QNT002](diagnostics.md#qnt002) and `x *= 2f;` is correct. If the initializer is a literal or unknown, the local stays
unknown, so `var y = 2f;` is not a claim. A `!` at the end, as in `var x = pressure!;`, has no effect. `out var p` gets
the quantity of the `out` parameter.

In a property accessor, `value` and the C# 14 `field` keyword get the quantity of the property. Thus,
`Second s = value;` in a `Metre` setter is [QNT002](diagnostics.md#qnt002). [Loops, tuples, and
patterns](#loops-tuples-and-patterns) shows the other positions that declare a variable.

A `var` collection keeps the element quantity of its initializer. After `var xs = lengths;`, the array `xs` contains
lengths, `xs[0]` is a length, and `Second[] s = xs;` is [QNT002](diagnostics.md#qnt002). The same rule is applicable to
`var xs = new Metre[3];` and to a chain such as `var b = xs;`. An initializer with no element quantity, such as a
`float[]`, makes the local unknown.

A property, indexer, method return, or parameter that declares no quantity gets one from its base member. It gets the
quantity of the member that it overrides. If there is no such member, it gets the quantity of the interface member that
it implements, with an explicit or implicit implementation. A parameter gets the quantity of the parameter at the same
position. The rule is applicable to scalar, element, and `Task<T>` quantities.

The analyzer also uses a base member in a
different assembly when it has `[Quantity]` or `[ElementQuantity]`. With this interface, `Box.Width` is a length, but it
is a plain `float`:

```csharp
interface IShape { [Quantity("length")] float Width { get; } }
class Box : IShape { public float Width => 1f; }
```

The same rule is applicable to a generic base. The analyzer reads the type arguments from the base list of the derived
type. In `class Box : IShape<Metre>`, the member `T Width { get; }` of `IShape<T>` is a length. Thus, a plain
`float Width` in `Box` gets that quantity. The analyzer also finds a member through more than one generic base, as in
`Mid<U> : B<U>`.

A member that declares a quantity different from the quantity of its base member gets
[QNT010](diagnostics.md#qnt010). The analyzer compares each position, so `(Metre, Second)` and `(Metre, Metre)` do not
agree.

A delegate declaration operates as a method signature. After `delegate Metre Scale(Second t);`, the call `scale(t)` or
`scale.Invoke(t)` is a length, and `scale(distance)` is [QNT003](diagnostics.md#qnt003). `[return: Quantity("length")]`
on the delegate has the same effect. A generic delegate such as `Func<Metre>` erases its alias in the symbol model, so
the analyzer reads the alias from the written type.

A user-defined conversion has the quantity of the operator's return type. After
`public static implicit operator Metre(Span s) => s.Value;`, `Metre m = span;` and `(Metre)span` are lengths. The
analyzer compares the operand with the operator's parameter, so an operator with a `Metre` parameter rejects a `Second`
with [QNT003](diagnostics.md#qnt003). A conversion operator without a quantity gives an unknown result.

For a cast through a conversion operator, the analyzer examines the operator's return quantity, because the operator
calculates a new value. With the operator above, `(Second)span` is [QNT008](diagnostics.md#qnt008). The cast target is
the claim, so `Second t = (Second)span;` gives only QNT008. Without a cast, `Second t = span;` is
[QNT002](diagnostics.md#qnt002). These rules are applicable only to operators that the project declares or that have a
quantity attribute. Framework operators such as the conversions of `Half` and `Int128` keep the quantity of the operand,
as a cast to `float` does.

`Metre?` has the same quantity as `Metre`. A method declared as `Task<Metre>` returns a length. The analyzer compares
its `return` statements with `length`, and `await` on a call to the method is a length.

For arrays and collections, the elements have the quantity. The analyzer reads the array element type, or the type
argument that the collection enumerates:

```csharp
Metre[] heights;                   // heights[0] is a length
List<Metre> path;                  // path[3] is a length
Dictionary<int, Metre> byIndex;    // byIndex[7] is a length
```

The analyzer reads the type argument from the `IEnumerable<T>` that the type implements. In
`class Bag<TFirst, TSecond> : IEnumerable<TFirst>`, a `Bag<Metre, Second>` contains lengths.

A dictionary entry is a `KeyValuePair` and a group is an `IGrouping`, and the two keep their value in the last
argument. A type that always enumerates the same type, as in `class Table<TKey, TValue> : IEnumerable<Row>`, writes no
alias, so its elements have no quantity. A type that is not enumerable, such as `Span<T>` or `Task<T>`, uses its last
argument.

If an indexer declares its own quantity, such as `public Metre this[int i]`, the analyzer uses it and not the element
type. Across assemblies, use `[ElementQuantity("length")]` because the compiler erases the element alias.

An indexer gets the element quantity only when it returns a type parameter. A `float this[int x, int y]` of a
`Grid<TCell>` is plain for all types of `TCell`.

SIMD vectors use a different rule. A `Vector<Metre>` is a length, as
[SIMD vectors](#simd-vectors-carry-the-quantity-of-their-lanes) shows.

The generated conversion methods, such as `FromCelsius`, have `[Quantity]` attributes. Thus, their results and
parameters are known.

## Quantities sit at positions

A written type has a quantity at each position. For example, `Func<Metre, (Second, float[])> f` has these positions:

| Position                                | Quantity |
|-----------------------------------------|----------|
| The parameter of `f`                    | length   |
| The first element of the returned tuple | time     |
| The returned array and its elements     | none     |

The compiler erases the aliases, so the analyzer reads them from the written type.

A generic type gives the alias of each type argument to its members. With `Box<Metre> box`, the property `T Item` is a
length, so `Second s = box.Item;` is [QNT002](diagnostics.md#qnt002). With `List<Metre> xs`, the parameter of `Add` is
a length, so `xs.Add(time)` is [QNT003](diagnostics.md#qnt003). The same rule is applicable to explicit method type
arguments, as in `Apply<Metre>(time)`. It is also applicable to members that a type gets from a generic base or
interface.

A derived type gives the aliases of its base list to its members in the same way. After
`class Lengths : List<Metre>`, a `Lengths` contains lengths. After `class B : A<Metre>` and `interface J : I<Metre>`,
the members `b.V` and `j.V` are lengths. The erased base type is `A<float>`, so the analyzer first aligns the receiver
with the base list of the derived type.

This rule is applicable to fields, properties, indexers, method returns, and parameters, also in the derived type. It
is also applicable to records, as in `record R(Metre V) : Wrapper<Metre>(V)`.

For each flow of a value, the analyzer compares the positions of the target with the positions of the value. The flows
are assignments, initializers, arguments, returns, casts, and conversions between delegates. A `Func<(Second, Metre)>`
that you assign to a `Func<(Metre, Second)>` gives one diagnostic for each position that does not agree.
[What each position accepts](#what-each-position-accepts) gives the rule for each type of position.

## How quantities combine

You can think of it this way: the analyzer does the algebra that you do on paper. Products and quotients add and
subtract exponents. For sums, differences, and comparisons, equal dimensions are necessary:

$$
[a \cdot b] = [a]\,[b], \qquad [a \,/\, b] = [a]\,[b]^{-1}, \qquad [a \pm b] = [a] = [b]
$$

| Expression                                                                                                                                                                                                                                                 | Result                                                                                                                                       | Check                                                                                                                                                                                                                                                           |
|------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|----------------------------------------------------------------------------------------------------------------------------------------------|-----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `a * b`, `a / b`                                                                                                                                                                                                                                           | Exponents added or subtracted                                                                                                                | None                                                                                                                                                                                                                                                            |
| `a + b`, `a - b`                                                                                                                                                                                                                                           | The dimension of the two operands                                                                                                            | [QNT001](diagnostics.md#qnt001) if they are different                                                                                                                                                                                                           |
| `a % b`                                                                                                                                                                                                                                                    | The dimension of `a`. It is not absolute.                                                                                                    | QNT001 if they are different                                                                                                                                                                                                                                    |
| `++a`, `a++`, `--a`, `a--`                                                                                                                                                                                                                                 | The operand's quantity. An absolute operand stays absolute.                                                                                  | None                                                                                                                                                                                                                                                            |
| `==`, `!=`, `<`, `<=`, `>`, `>=`                                                                                                                                                                                                                           | Not a quantity                                                                                                                               | QNT001 if they are different                                                                                                                                                                                                                                    |
| `-a`, `+a`, `(a)`, casts to `float`, `double`, or a non-alias type                                                                                                                                                                                         | The operand's quantity                                                                                                                       | None                                                                                                                                                                                                                                                            |
| `(Kelvin)a`, a cast to a catalog alias or a vector of one such as `(Vector<Pascal>)a`                                                                                                                                                                      | The alias's quantity                                                                                                                         | [QNT008](diagnostics.md#qnt008) if `a` is known and different                                                                                                                                                                                                   |
| `c ? a : b`, `a ?? b`                                                                                                                                                                                                                                      | The dimension of the two branches. Unknown if they do not have the same dimension. The analyzer ignores a branch that throws.                | QNT001 if the two branches are known and different                                                                                                                                                                                                              |
| `x switch { ... }`                                                                                                                                                                                                                                         | The dimension of the arms. Unknown if they do not have the same dimension.                                                                   | QNT001 if two known arms are different. The analyzer ignores arms that throw.                                                                                                                                                                                   |
| `Abs`, `Clamp`, `Max`, `MaxMagnitude`, `Min`, `MinMagnitude`, `Hypot`, `IEEERemainder`, `Ieee754Remainder` on `Math`, `MathF`, `float`, or `double`. `MaxNumber`, `MinNumber`, `MaxMagnitudeNumber`, and `MinMagnitudeNumber` on `float` or `double` only. | The dimension of the arguments. `Hypot` and the remainders are not absolute. The others stay absolute when all known arguments are absolute. | [QNT003](diagnostics.md#qnt003) if arguments are different                                                                                                                                                                                                      |
| `CopySign(x, y)` on `Math`, `MathF`, `float`, or `double`                                                                                                                                                                                                  | $[x]$                                                                                                                                        | None, because `y` only supplies a sign                                                                                                                                                                                                                          |
| `Sqrt(x)` on `Math`, `MathF`, `float`, or `double`                                                                                                                                                                                                         | $[x]^{1/2}$ when each exponent of $[x]$ is even. Unknown for an odd exponent.                                                                | None                                                                                                                                                                                                                                                            |
| `Cbrt(x)`                                                                                                                                                                                                                                                  | $[x]^{1/3}$ when each exponent is divisible by 3. Unknown for other exponents.                                                               | None                                                                                                                                                                                                                                                            |
| `RootN(x, n)` on `float` or `double`, constant integer `n` other than 0                                                                                                                                                                                    | $[x]^{1/n}$ when each exponent is divisible by `n`. Unknown for other exponents. A variable `n` gives unknown.                               | None                                                                                                                                                                                                                                                            |
| `Pow(x, y)`, constant integer `y`                                                                                                                                                                                                                          | $[x]^{y}$. A zero `y` is dimensionless. A literal `x` gives a literal.                                                                       | None                                                                                                                                                                                                                                                            |
| `Pow(x, k/n)`, constant `y` equal to a fraction with `n` from 2 to 12                                                                                                                                                                                      | $[x]^{k/n}$ when each exponent times `k` is divisible by `n`. Unknown for other exponents. `0.5` is `Sqrt(x)`.                               | None                                                                                                                                                                                                                                                            |
| `Pow(x, y)`, constant `y` that is not such a fraction                                                                                                                                                                                                      | Dimensionless for a dimensionless `x`. Unknown for other values of `x`.                                                                      | [QNT006](diagnostics.md#qnt006) if `x` is known and not dimensionless                                                                                                                                                                                           |
| `Pow(x, y)`, variable `y`                                                                                                                                                                                                                                  | Unknown for an unknown `x`. Dimensionless for other values of `x`, and two literals give a literal.                                          | [QNT006](diagnostics.md#qnt006) if `x` or `y` is known and not dimensionless                                                                                                                                                                                    |
| `Atan2(y, x)`, `Atan2Pi(y, x)`                                                                                                                                                                                                                             | Dimensionless. Two literals give a literal.                                                                                                  | QNT003 if `y` and `x` are different. Two lengths are correct.                                                                                                                                                                                                   |
| `FusedMultiplyAdd(a, b, c)` on `Math`, `MathF`, `float`, or `double`, and `MultiplyAddEstimate` on `float` or `double`                                                                                                                                     | $[a][b]$. An absolute `c` makes the result absolute.                                                                                         | QNT003 if $[c]$ is different from $[a][b]$                                                                                                                                                                                                                      |
| `Lerp(a, b, t)` on `float` or `double`                                                                                                                                                                                                                     | The dimension of `a` and `b`. Absolute when all known endpoints are absolute.                                                                | QNT003 if `a` and `b` are different. QNT006 if `t` is known and not dimensionless.                                                                                                                                                                              |
| `Exp`, `Log`, `Sin`, `Cos`, `Tanh`, and the other transcendental functions on `Math`, `MathF`, `float`, or `double`                                                                                                                                        | Dimensionless. A literal argument gives a literal.                                                                                           | [QNT006](diagnostics.md#qnt006) if an argument is known and not dimensionless                                                                                                                                                                                   |
| `Sum`, `Min`, `Max`, `Average` of `System.Linq` on a sequence, with or without a selector                                                                                                                                                                  | The element quantity, or the return quantity of the selector. `Sum` is not absolute. The others stay absolute when the element is absolute.  | None                                                                                                                                                                                                                                                            |
| `Exchange`, `CompareExchange`, `Add`, `Increment`, `Decrement`, `Read` of `Interlocked` or `Volatile` on a numeric `ref`                                                                                                                                   | The quantity of the location                                                                                                                 | QNT003 if a stored value is different from the location, as for an assignment. QNT001 if a `CompareExchange` comparand is different. `Add` uses the rule of `+=`. `Increment` and `Decrement` use the rule of `++` and `--`. `Write` stores as `Exchange` does. |
| `x.Equals(y)`, `x.CompareTo(y)` on a number, `object.Equals(x, y)`                                                                                                                                                                                         | Not a quantity                                                                                                                               | QNT001 if the two sides are known and different                                                                                                                                                                                                                 |
| `Join`, `GroupJoin`, `LeftJoin`, `RightJoin` of `System.Linq`, and `join ... on a equals b`                                                                                                                                                                | Not a quantity                                                                                                                               | QNT001 if the two key selectors return known quantities that are different                                                                                                                                                                                      |
| A call with a declared return quantity                                                                                                                                                                                                                     | That quantity                                                                                                                                | None                                                                                                                                                                                                                                                            |
| All other expressions                                                                                                                                                                                                                                      | Unknown                                                                                                                                      | None                                                                                                                                                                                                                                                            |

A product is not an error. An incorrect formula causes an error where its result goes into a declaration:

```csharp
internal static Newton Force(Kilogram m, Metre d, Second t) => m * d / t;
// QNT004: Returned expression has quantity 'length^1 mass^1 time^-1',
//         but the method returns 'length^1 mass^1 time^-2' (Newton). The value has an extra factor of 'time'.
```

A dimensionless alias such as `Ratio` is a known quantity, not a literal. A product with it keeps the other operand's
dimension. If you add it to a length, the result is an error. If you give it where a length is necessary, the result
is also an error. A calculated value such as `d / d` has the same rules.

A square root divides each exponent by 2, so a sound speed is a velocity:

$$
\left[\sqrt{\gamma p / \rho}\right] = \left(M\,L^{-1}\,T^{-2} \cdot M^{-1}\,L^{3}\right)^{1/2} = L\,T^{-1}
$$

Exponents are integers, so `MathF.Sqrt(distance)` has no dimension in the model. Its result is unknown, not an error.
A square root of a literal is a literal. `Cbrt` and `RootN` use the same rule with a divisor of 3 or `n`.

`Pow` with a constant integer exponent multiplies the exponents, so `MathF.Pow(length, 2f)` is an area. A constant
fraction such as `1.5` is $3/2$. The analyzer multiplies the exponents by 3 and divides by 2, so `Pow(area, 1.5f)` is a
volume. `Pow(length, 1.5f)` is unknown because the exponent 3/2 is not an integer.

The analyzer cannot know the power that a variable exponent gives, so then the base and the exponent of `Pow` must be
dimensionless. `MathF.Pow(length, n)` is QNT006. An unannotated base stays unknown, so `Metre y = MathF.Pow(raw, n);`
gives no diagnostic.

A constant such as `0.37` has no fraction, so for a base with a dimension, the result cannot have a unit.
`MathF.Pow(pressure, 0.37f)` is QNT006 on the base. The correct expression is
`MathF.Pow(pressure / referencePressure, 0.37f)`. A fraction with a numerator of more than 65536 is correct, but it is
out of the range of the model, so the analyzer stops. Its result is unknown and the analyzer reports nothing.

`Atan2(dy, dx)` divides two values and calculates an angle, so the arguments must have the same dimension and the
result is dimensionless. QNT006 is not applicable, because two lengths are correct.

An exponential, logarithm, or trigonometric function cannot return a dimension, because its Taylor series adds terms of
all powers of the argument. Such a series is correct only when the argument is dimensionless. The analyzer reports a
known argument with a dimension, and the result is a dimensionless number:

```csharp
Metre y = amplitude * MathF.Sin(omega * t);   // length * dimensionless
```

The result is dimensionless also when the argument is unknown, so `Metre m = MathF.Sin(raw);` is
[QNT002](diagnostics.md#qnt002). If all arguments are literals, the result is a literal. `SinCos` returns a tuple, so
its result is unknown, but the analyzer examines its argument. `Atan2` has two arguments of one dimension, so it is not
in this group.

### Library calls that return a plain number

The LINQ aggregates return a plain `float` or `double`, so the inferred type arguments cannot keep a quantity in the
result. Without a special rule, `lengths.Sum()` would lose the unit and cause an incorrect
[QNT003](diagnostics.md#qnt003) at a `Metre` parameter. Thus, the analyzer has a rule for `Sum`, `Min`, `Max`, and
`Average`. The result is the element quantity of the sequence, or the return quantity of the selector in
`lengths.Sum(x => x * 2f)`.

`Count` and `LongCount` count items, so their results stay plain. The analyzer cannot see the elements of a sequence
with a type-parameter type, as in `TList : IList<Metre>`. The result then has no quantity, and no check is applicable,
as for `list.First()`.

`Sum` is not absolute. A sum of absolute values is not an absolute value, and that is why `+` rejects it. `Min`, `Max`,
and `Average` of absolute values are absolute, so `readings.Max() - readings.Min()` is a difference.

`Interlocked.Exchange(ref length, value)`, `CompareExchange`, and `Volatile.Write` store a value in the location of the
`ref` argument. Their parameters are plain `float`, so the declared quantity of the location is the target. The store
uses the rule of an assignment. `Interlocked.Exchange(ref length, time)` is QNT003 on `time`. A plain `float` gives no
diagnostic, as in `length = raw;`.

The comparand of `CompareExchange` uses the rule of `==`, so a comparand with a different quantity is
[QNT001](diagnostics.md#qnt001). `Exchange`, `CompareExchange`, and `Volatile.Read` return the old value, so
`Second s = Volatile.Read(ref length);` is [QNT002](diagnostics.md#qnt002). The generic overloads must have a reference
type, so they never contain a quantity.

`Interlocked.Add(ref count, value)` has only integer overloads, so it is applicable to quantities with integer storage.
It is a thread-safe `count += value`, and it uses the rule of `+=`. A plain value gives no diagnostic, as in
`count += raw;`. A quantity that does not agree is QNT002, and two absolute quantities are QNT001. The result is the new
value, with the quantity of the location.

`Interlocked.Increment` and `Decrement` have only the location as a parameter. They return the new value with the
quantity of the location, as `++` and `--` do. Thus, `Bytes b = Interlocked.Increment(ref count);` is QNT002 for a
`Count`. `And` and `Or` use the bitwise rule, so their results are unknown.

`length.Equals(time)` and `length.CompareTo(time)` are comparisons in the form of a method, and `==` rejects the same
pair. The analyzer reports them as [QNT001](diagnostics.md#qnt001), and the operator text is the method name. A boxed
operand counts as its number, so the analyzer also reports `object.Equals(length, time)`. A literal or unknown side
gives no diagnostic.

A join compares its keys with `==`, so the two key selectors must return the same quantity. The query clause
`join y in times on x equals y` over a `Metre` sequence `x` is [QNT001](diagnostics.md#qnt001). So is
`lengths.Join(times, x => x, y => y, ...)`. The rule is also applicable to `GroupJoin`, `LeftJoin`, and `RightJoin`. The
operator text is `equals` for the query clause, and the method name for a call. The diagnostic goes on the `x equals y`
part of a clause, or on the full call.

The key type is an inferred type argument, and the analyzer does not compare inferred type arguments. Thus, a special
rule compares the return quantities of the selectors. The analyzer compares an anonymous key member by member. An
unknown or literal key gives no diagnostic. An untyped lambda parameter of a `Queryable` call has no quantity, so only
a typed member can cause the error there.

A range variable with a written type, as in `join Second y in raws on x equals y`, compiles to `raws.Cast<Second>()`.
The analyzer reads the type as the type argument of that call, so `y` is a time for all contents of `raws`. The key
comparison is then QNT001 for a `Metre` key `x`. `(from Second s in raws select s).First()` is a time, so if you assign
it to a `Metre`, the result is [QNT002](diagnostics.md#qnt002). The `Cast` call is a claim and does not get its own
diagnostic, in query syntax or in method syntax.

## What each position accepts

Unknown values are important at declarations, and the rules are different for each position on purpose. An assignment
is the author's claim, and an argument is a requirement of the callee. Two facts select the rule. One is the place
where the value goes. The other is the path from the root of the written type to the position.

For the root of a type, the place selects the rule:

| Position                                                               | Target is known                                                                                | Target is unknown                         |
|------------------------------------------------------------------------|------------------------------------------------------------------------------------------------|-------------------------------------------|
| Assignment, initializer, optional parameter default, `+=`, `-=`, `??=` | Same dimension, a literal, or unknown                                                          | Literal, unknown, or dimensionless        |
| `*=`, `/=`                                                             | The result must keep the target's dimension. The analyzer accepts a literal or unknown factor. | Literal, unknown, or dimensionless factor |
| Argument                                                               | Same dimension or a literal. Unknown is an error.                                              | All values                                |
| `params` argument                                                      | The analyzer compares each value with the element quantity, as an argument                     | All values                                |
| `return`                                                               | Same dimension, a literal, or unknown                                                          | Literal, unknown, or dimensionless        |
| `yield return`                                                         | As for `return`, with the element quantity of the iterator                                     | Literal, unknown, or dimensionless        |

You can assign an unknown value to a quantity, but you cannot give it as a quantity argument. `Kelvin t = raw;` is how
raw data gets its unit, so the analyzer reads it as the author's claim. At a call site, a raw `float` is more
frequently a missing annotation, so `Accept(raw)` is [QNT003](diagnostics.md#qnt003). A cast gives the claim at the
call site, so `Accept((Kelvin)raw)` gives no diagnostic.

A cast to an alias is a claim. It gives an unknown value or a literal the alias's quantity. A known value must have the
same dimension and a compatible kind, or else the cast is [QNT008](diagnostics.md#qnt008). The cast can add a kind to a
value without a kind, as in `(NewtonMetre)(force * distance)`. The compiler erases the alias, so the analyzer reads the
type as the cast writes it. A cast to a vector of an alias, such as `(Vector<Pascal>)v`, gives a claim for the lane
quantity with the same rule.

A cast to a pointer type compares the pointee, so `(Second*)lengths` for a `Metre*` is QNT008. A cast through an
integer, as in `(Metre*)(nint)times`, removes the pointee, so it gives no diagnostic.

A known quantity cannot become unknown. `float x = pressure;` does not keep the unit, so it is
[QNT002](diagnostics.md#qnt002). `var x = pressure;` keeps the unit. A cast to `float` or `double` keeps the quantity,
so the analyzer also reports `float x = (float)pressure;`. This rule is not applicable to discards.

### Positions below the root

A path from the root to a position has edges of two types. A value edge copies the value into a slot of the declared
type. Tuple elements and the return of a delegate are value edges. A shared edge gives access to storage of a different
type. Array elements, collection elements, and other type arguments are shared edges.

A copy can lose a unit, so the root rules are applicable through a value edge. A shared edge is a view of the same
storage, and plain `float[]` APIs are frequent. Thus, the analyzer reports a shared edge only when the two sides have a
known quantity.

| Path to the position                                    | Assignment, initializer, return                                           | Argument                                                                                            |
|---------------------------------------------------------|---------------------------------------------------------------------------|-----------------------------------------------------------------------------------------------------|
| The root                                                | The assignment rule. A known value in a plain numeric target is an error. | The argument rule. Unknown is an error.                                                             |
| Value edges only, or an element of a collection literal | The assignment rule. A known value in a plain numeric target is an error. | The target must be known. An unknown value gives no diagnostic. A plain target gives no diagnostic. |
| One or more shared edges                                | The two sides must be known                                               | The two sides must be known                                                                         |

```csharp
(Metre, float) t = (length, time);   // QNT002 on time: the plain element drops the unit
float[] g = [length];                // QNT002: an element of a literal uses the value rule
float[] xs = lengths;                // no diagnostic: a shared edge with a plain side
Metre[] ys = pascals;                // QNT002: the two element quantities are known
Func<float> f = GetLength;           // QNT004: the delegate return is a value edge
```

A target that is not a number accepts a known value. `object o = length;`, `IComparable c = length;`,
`dynamic d = length;`, and `return length;` from an `object` method give no diagnostic. The code boxes the number and
does not convert it, so no unit is lost. `double d = length;` is still [QNT002](diagnostics.md#qnt002), because a
numeric target is a plain number.

The position selects the diagnostic. An assignment or initializer gets [QNT002](diagnostics.md#qnt002), an argument
gets [QNT003](diagnostics.md#qnt003), and a return gets [QNT004](diagnostics.md#qnt004). Thus,
`Metre[] a = [length, time];` is QNT002, `Take([time])` is QNT003, and `return [time];` is QNT004. The same rules are
applicable to `new Metre[] { length, time }` and `Metre[] a = { time };`. A cast gets [QNT008](diagnostics.md#qnt008)
at all positions, so `(Metre[])seconds` is an error.

The diagnostic for a literal element or a tuple literal element goes on the element. A spread uses the shared rule, and
the diagnostic goes on the spread, as in `[..seconds, length]`. For all other values, the diagnostic goes on the full
value, one time for each position that does not agree.

A method group has no returned expression, so the diagnostic goes on the method group. A return quantity that does not
agree is QNT004. A parameter quantity that does not agree is QNT003, and the two sides must have a known quantity. The
delegate parameter is the argument, so the analyzer uses the method parameter as the target. With
`delegate void Take(Metre m);` and `void F(Second s)`, `Take t = F;` is QNT003.

Full collections include arrays, `Span<T>`, `Memory<T>`, and types that implement `IEnumerable<T>`. A
`Vector<Pascal>[]` has the element quantity of its lanes. A collection expression gets the element quantity of its
target, so `x` in `foreach (var x in (Metre[])[a, b])` is a length. The same rules are applicable at each level of
`new[] { length }` and `stackalloc Metre[] { time }`, as in `Metre[][] n = [[time]];`.

A collection type that does not implement `IEnumerable<T>` has no element in its interface. A collection expression
then gets the element from the method that the compiler uses to make the collection. A type with `[CollectionBuilder]`
uses the span parameter of the builder method. All other types use the parameter of their public `Add` method. With a
`Create` method that has a `ReadOnlySpan<Metre>` parameter, `Built b = [time];` is [QNT002](diagnostics.md#qnt002). A
plain `IEnumerable<float>` on the same type does not hide the builder.

The compiler selects an `Add` overload for each element, and Roslyn does not tell which one. Thus, Magnitudo binds the
same call itself, as `default(Labels).Add(time)` at the position of the literal. The compiler then uses its own rules
for accessibility, base types, conversions, and generic or `params` overloads. A type with one plain `Add` method does
not need the binding.

The overload that the binding selects gives the quantity of the element. With `Add(string)` and `Add(Metre)`,
`Labels l = [time];` is [QNT002](diagnostics.md#qnt002). The same rule is applicable to `[.. times]`, which binds with
an item of `times`. With `Add(Metre64)` and `Add(Second)`, a `Metre` element goes to `Add(Second)`, because the
conversion from `float` to `float` is better than the conversion to `double`. Thus, `[length]` is QNT002 and `[time]` is
not.

A generic `Add<T>(T)` that the binding selects accepts all elements, so the analyzer does not examine the element. A
non-generic overload with an equal conversion has priority over it. A `params` overload binds in its normal form when
the element converts to the array. If not, it binds in its expanded form, and the analyzer compares the element with
the item type. With `Add(params Second[] times)`, `[time]` and `[.. times]` are compared with `Second`, and `[times]` is
compared with `Second[]`.

The analyzer does not examine the element when the `Add` call fails or is ambiguous, or when the `Add` method is an
extension. For the collection initializer `new Recipe { eggs, flour }`, the analyzer binds the call itself and examines
each argument.

### Other expressions that carry a shape

- An element access gives the element of its receiver, and the element can have a structure. For a `Metre[][]`,
  `jagged[0][1]` is a length and `jagged[0]` is a `Metre[]`. For a `(Metre, Second)[]`, `pairs[0].Item2` is the second
  element. The same rule is applicable to an indexer of a type and to a delegate in a collection. Thus, the analyzer
  compares `time` in `handlers["a"](time)` with the parameter of a `Dictionary<string, Func<Metre, Metre>>`.
- An index on a call result reads the element of the call. `Array.Empty<Metre>()[0]` is a length.
- A `^1` index on a type with a `Length` or `Count` and an `int` indexer reads that indexer. `list[^1]` is the element
  of a `List<Metre>`.
- A null-conditional access has the shape of its member. With `Metre[] Arr`, `holder?.Arr` is a `Metre[]`, and so are
  `var a = holder?.Arr;` and `(holder?.Arr)![0]`.
- A target-typed `new(...)` gets the shape of the slot that receives it. `Box<Metre> b = new(time);` is
  [QNT003](diagnostics.md#qnt003) on `time`.
- An assignment that the code uses as a value has the shape of its target. `Second s = (length = 5f);` is
  [QNT002](diagnostics.md#qnt002), and `Take(length += 5f)` gives a length. `??=` keeps the rule of `??`.
- `default(Second)` has the quantity of the written type. A `default` without a type is a literal, and so is
  `default(float)`.
- The analyzer examines a nested member initializer as a collection. In `new Outer { Arr = { [0] = length } }`, the
  target is the `Metre[]` of `Arr`. The analyzer examines `List = { time }`, `Map = { [1] = time }`, and
  `Map = { { 1, time } }` as the same calls on a `List<Metre>` and a `Dictionary<int, Metre>`.
- A nullable value and its members have the shape of the underlying value. With `Metre? n`, `n.Value`,
  `n.GetValueOrDefault()`, and the variable `q` of `n is { } q` are lengths. `Nullable<Metre>` is the same as `Metre?`.
- A lambda with a default value, such as `(Metre x = 5f) => x`, has its own delegate type. The analyzer keeps its
  parameters and its return, so the call `f()` gives a length.
- A slice has the shape of its receiver, so `Second[] s = lengths[1..3];` is QNT002.
- A span or memory made from a collection keeps the element quantity. For a `Metre[]`, `lengths.AsSpan()`,
  `lengths.AsSpan(1, 2)`, `lengths.AsMemory()`, and `span.Slice(1)` contain lengths. So does
  `CollectionsMarshal.AsSpan(list)` for a `List<Metre>`. Thus, `Second s = lengths.AsSpan()[0];` is
  [QNT002](diagnostics.md#qnt002). `AsSpan<T>` is a generic method, and its `T` comes from the array. Refer to
  [Inferred type arguments](#inferred-type-arguments).
- An `[InlineArray]` struct is a collection of its field. An element, a loop variable, and a slice have the quantity of
  the field. A slice is a span, so `Span<Second> s = buf[1..3];` is QNT002 for a `Buf` of lengths. The struct converts
  to `Span<T>` and `ReadOnlySpan<T>` with the same element.
- The analyzer compares a `Span<T>` with a `ReadOnlySpan<T>`, and a `Memory<T>` with a `ReadOnlyMemory<T>`, at the
  element. Thus, `ReadOnlySpan<Second> r = lengthSpan;` is QNT002, and `ReadOnlySpan<float> r = lengthSpan;` gives no
  diagnostic.
- A member of an anonymous object keeps the quantity of its initializer. The member writes no type, so an implicit
  array in it has no slot for the analyzer to compare with.
- A pointer has the shape of the type that it points to. With `Metre* p`, `*p` and `p[i]` are lengths on the two sides
  of an assignment. `*p = time` is [QNT002](diagnostics.md#qnt002), and `Second s = *p;` is also QNT002. A `float*` is a
  plain target, so `*raw = length` is QNT002 because the unit is lost.
- `&length` points to a length, also in a `var` declaration. Two pointers give access to the same storage, so
  `Metre* p = times;` for a `Second*` is QNT002. A pointer to a plain `float` on one of the two sides gives no
  diagnostic.
- A `fixed` statement points to the elements of its source. `fixed (Metre* p = lengths)`, `fixed (Metre* p = span)`,
  and `fixed (Metre* p = &length)` give lengths. `fixed (Metre* p = times)` is QNT002 on `times`, because the pointer
  would read seconds as lengths. A string and a type with its own `GetPinnableReference` give no quantity.
- A call through a function pointer uses the rules of a delegate call. With `delegate*<Metre, Second> p`, the call
  `p(time)` is [QNT003](diagnostics.md#qnt003) and `Metre m = p(length);` is QNT002. A function pointer type has no
  parameter names, so QNT003 gives the position, as in `'#1'`. If you assign a pointer with a different signature, such
  as a `delegate*<Second, Second>`, the result is QNT002. A plain `delegate*<float, float>` gives no diagnostic.
- A `with` expression has the shape of its operand.
- `await` reads the result of all awaitables, including custom ones. `Second s = await t;` is QNT002 for a
  `Task<Metre>`.

### Conditionals and coalesce

A conditional, a coalesce, a switch expression, or a `??=` assignment has the shape of its branches. Two scalar
branches merge with the rule of the table above. The analyzer compares two arrays, collections, or tuples at each
position, with the rule of a shared edge for elements. `Metre[] a = flag ? lengths : times;` is
[QNT001](diagnostics.md#qnt001) when `times` contains `Second` values. A position that does not agree is unknown in the
result, as a scalar is.

A switch expression merges all of its arms in sequence, and it ignores the arms that throw. An arm written as `new()`
or `[]` gets its type from the other arms, so the analyzer also ignores it. The analyzer compares the arms of a switch
expression as the branches of a conditional. `Metre[] b = raw switch { 1f => lengths, _ => times };` is QNT001 when
`times` contains `Second` values.

When no slot gives a type, the analyzer compares the elements of the `[...]` branch with the shape of the other
branches. In `var a = flag ? lm : [time];` for a `List<Metre> lm`, `time` is [QNT002](diagnostics.md#qnt002). The same
rule is applicable to `new() { time }` and `maybe ?? [time]`.

The analyzer compares a lambda or method group in a branch with the slot that receives the expression. When no slot
gives a type, as in `var pick = flag ? f : (Metre x = 1f) => x;`, the natural delegates of the branches merge. Then
`pick()` is a length. When one branch has a delegate type, the conditional has that type, and the analyzer compares the
lambda with it. In `var c = flag ? fl : () => time;` for a `Func<Metre> fl`, the lambda is
[QNT004](diagnostics.md#qnt004), and `c()` is a length.

The analyzer compares two anonymous objects member by member, with the member names. Thus,
`flag ? new { V = length } : new { V = time }` is [QNT001](diagnostics.md#qnt001) one time, for `V`. The same rule is
applicable to an implicit array, and to an assignment to a variable, an element, or a tuple position. After
`var a = new { V = length };`, the assignment `a = new { V = time };` is [QNT002](diagnostics.md#qnt002) on `time`. For
a value that is not a creation, such as `a = b;`, the diagnostic goes on the full value.

### Implicit arrays

The elements of `new[] { a, b }` merge with the rule of a conditional. `new[] { length, 5f }` is a `Metre[]` because the
literal gets the quantity of `length`. `new[] { length, time }` is [QNT001](diagnostics.md#qnt001) with the operator
text `new[]`, and its element has no quantity. The analyzer compares the members of anonymous objects by name, so
`new[] { new { V = length }, new { V = time } }` is also QNT001. An element with an unknown quantity has no effect.

A nested implicit array is an element with its own shape, so `new[] { new[] { length }, new[] { time } }` is also
QNT001. When an inner array has different quantities in it, the diagnostic goes on its own `new[]`. The outer array
then sees no quantity at that element. For an array with a target, as in `Metre[] a = new[] { length, time };`, the
analyzer compares each element with the target and reports [QNT002](diagnostics.md#qnt002).

A collection expression has no type of its own. In an implicit array, it gets the type of the elements that have one.
`new[] { new[] { length }, [time] }` contains a `Metre[]` and a `Second[]`, so it is QNT001 at the outer `new[]`. The
typed element can be any collection type with one element type, as in `new[] { list, [time] }` for a
`List<Metre>`. A spread counts with the quantity of its source.

A literal that has different quantities in its own elements, such as `[length, .. times]`, is also QNT001. With a known
target, as in `Metre[][] a = new[] { new[] { length }, [time] };`, the diagnostic is QNT002 on `time`. An element with
no elements, a literal element, or an element with the same quantity gives no diagnostic.

A collection expression in another literal element does not need its own typed element.
`new[] { new[] { new[] { length } }, [[time]] }` is QNT001, because the analyzer compares the inner `[time]` with the
nested lengths. A collection expression with no other typed element is compared only with the target.

### Operators and compound assignment

`*=` and `/=` calculate the new dimension and compare it with the target. Only a dimensionless factor or a literal
keeps the target's dimension, so `distance *= time` is an error and `distance *= 2f` is not.

Compound assignment uses the same rule for an unannotated numeric target. `float total = 0f; total += pressure;` is
[QNT002](diagnostics.md#qnt002) because `total` does not keep the unit. `total *= pressure` and `total /= pressure` are
also errors, and `total *= ratio` is not. The analyzer does not examine string concatenation with `+=`.

A user-defined operator is a call. The analyzer compares each operand with the parameter, through the type arguments
of the generic type. With `operator +(Vec<T>, Vec<T>)`, `Vec<Metre> + Vec<Second>` is QNT003 on the right operand. The
analyzer compares the value of a C# 14 `operator +=` in the same way. The result has the return quantity of the
operator.

`++` and `--` add a literal 1, so the value has the quantity of the operand. `Second s = length++;` is
[QNT002](diagnostics.md#qnt002), and `Take(length++)` gives a length. An absolute operand stays absolute, because a
point that moves by a step is still a point.

A static `operator ++(Vec<T> v)` is a call, and the result has the declared return quantity of the operator. The
operand always has the type of the operator, so the analyzer does not compare it with the parameter. A C# 14 instance
operator `void operator ++()` has no parameter and changes the operand in place. The value keeps the quantity of the
operand.

`%` is a subtraction for dimensions. A remainder has a meaning only for a divisor of the same quantity, so
`length % time` is [QNT001](diagnostics.md#qnt001) and `length %= time` is QNT002. A literal gets the quantity of the
other operand. The result has the quantity of the dividend, and it keeps the kind when the two sides agree.

The result of `%` is not absolute. The remainder of a point such as a `Kelvin` by a period is a step in the period, so
`t % period` is a difference. The analyzer does not report an absolute dividend. `IEEERemainder` and
`Ieee754Remainder` use the same rule as `Min` and `Max`, so arguments that do not agree are
[QNT003](diagnostics.md#qnt003).

The analyzer compares a tuple comparison at each position. `(length, time) == (time, length)` is QNT001 one time for
each position that does not agree.

### Returns, lambdas, and method groups

The analyzer compares a `return` with the function that contains it. It examines a local function as a method. It
compares an `async` method with the awaited type, so `async Task<Metre[]> M() => seconds` gives the same diagnostic as a
synchronous method.

The analyzer uses the `return` rule for a `yield return`, with the element quantity of the iterator. The analyzer reads
the element quantity from `IEnumerable<Metre>`, `IEnumerator<Metre>`, `IAsyncEnumerable<Metre>`, or
`[return: ElementQuantity]`. The plain rule is applicable, so `yield return length;` in an `IEnumerable<float>`
iterator is QNT004. An unknown value is a claim here, as in `return`, so `yield return raw;` gives no diagnostic.

The analyzer examines a lambda that declares a return quantity, as in `Kelvin () => t`. It also examines a lambda that
converts to a delegate with aliases. The delegate can be a declared type, such as `delegate Metre Measure();`. It can
also be a generic delegate with type arguments that write the aliases. Thus, `Func<Kelvin> f = () => pressure;` is
QNT004.

The written type can be a local, a field, a property, an assignment target, a parameter, a return type, an event, or a
conditional branch.

An untyped lambda parameter gets the alias of the delegate parameter at the same position. In
`Func<Metre, Second> f = m => ...`, `m` is a length. In `Changed += v => ...` on an `event Action<Metre>`, `v` is a
length. The same rule is applicable to a lambda inside another lambda. A call through the delegate examines its
arguments, so `f(time)` is [QNT003](diagnostics.md#qnt003), and an unannotated `f(raw)` is also QNT003.

A lambda or method group with no target keeps its own signature. `var f = (Metre m) => m * 2f;` is a delegate from a
length to a length, so `f(time)` is QNT003 and `Second s = f(length);` is [QNT002](diagnostics.md#qnt002).
`var g = GetLength;` uses the same rule.

For a lambda that you give as an argument, the analyzer uses the parameter of the method in source. With
`void Run(Func<Metre> f)`, the call `Run(() => time)` is QNT004 on `time`. The analyzer uses an alias that the method
signature writes, as in `void Declared<T>(Func<T, Metre> f)`.

A lambda that converts to `Expression<TDelegate>` reads the signature of `TDelegate`.
`Expression<Func<Metre>> e = () => time;` is QNT004, as the `Func<Metre>` form is. The same rule is applicable to the
`Queryable` methods. `Second s = q.Max(r => r.X);` is [QNT002](diagnostics.md#qnt002) when `X` is a length.

A default value of a parameter is an initializer. `void Move(Metre step = Start)` is QNT002 when `Start` is a
`const Second`. A literal default gives no diagnostic. The rule is applicable to a method, a lambda, and a local
function.

A method group gets the alias from the type as the code writes it. `Func<Metre> f = Gen<Second>;` is QNT004 because the
method group writes `Second` as the type argument. For `Func<Metre> f = gs.Get;`, the analyzer reads `G<Second>` from
the declaration of `gs`. An inferred type argument writes no alias, so the analyzer does not examine
`list.Select(Id)`.

### Inferred type arguments

A generic call that writes no type arguments gets them from its arguments. In `Second s = lengths.First();`, the
receiver is a `Metre[]`, so `TSource` is a length and the assignment is [QNT002](diagnostics.md#qnt002). A lambda reads
the same result. In `lengths.Select(x => x * 2f)`, the parameter `x` is a length, and the lambda return gives
`TResult`.

A query expression is a call to the same methods, so the same rule is applicable to `from x in lengths select x * 2f`.
For `T Apply<T>(Func<T> f)`, the call `Apply(() => time)` returns a time, so `float f = Apply(() => time);` is
QNT002.

A lambda reads the type arguments that the other arguments bind. It also reads the type arguments that the lambdas
before it bind. In `lengths.SelectMany(x => times, (x, y) => y)`, the second lambda gets `y` from the return of the
first lambda. Without this sequence, `TCollection` would have no value when the second lambda needs it.

A query with two `from` clauses compiles to this call, so `from x in lengths from y in times select y` contains times.
A written type in the second clause is also applicable. `from x in lengths from Second y in raws select y` contains
times for all contents of `raws`. The analyzer does not compare the return of a lambda with the type arguments that an
earlier lambda binds. `Join` has its own rule for the two key selectors.

The first argument with a known quantity sets the type argument. A later argument with a different quantity removes
the value of the type argument. Thus, `Pick(length, time)` for `T Pick<T>(T a, T b)` has an unknown result and gives no
diagnostic. A literal or a plain `float` never binds. Inferred type arguments give the result of the call and the
lambda parameters. They do not examine arguments, so `Pick(length, raw)` gives no diagnostic.

A type parameter can bind to an anonymous type. The members of the type keep their quantities, so
`lengths.Select(x => new { V = x }).First().V` is a length. The same rule is applicable to a query with
`select new { ... }`, to `SelectMany`, and to an implicit array of anonymous objects. A join returns the shape of its
`select`, and a different rule compares its key selectors.

`Task.WhenAll(one, two)` for two `Task<Metre>` values has a `Metre[]` result. The type argument comes from the awaited
tasks in the `params` form, the collection form, and an array. The tasks in the `params` form must agree, as the
elements of an implicit array must. `Task.WhenAll(length, time)` for a `Task<Metre>` and a `Task<Second>` is
[QNT001](diagnostics.md#qnt001) with the operator text `Task.WhenAll`.

A member of a C# 14 extension block gets the type parameters of the block from the receiver. With
`extension<T>(IEnumerable<T> xs)` and a `T Head` property, `lengths.Head` on a `Metre[]` is a length.

The analyzer also compares the receiver with the parameter of the block. A usual extension method such as
`Plus(this Metre x, Metre y)` gets the receiver as its first argument. A block member has no such argument, so the
analyzer compares the receiver with the block parameter itself. With `extension(Metre x)`, the call
`time.Plus(length)` and the property `time.Doubled` are [QNT003](diagnostics.md#qnt003) on `time`. A generic block
binds its type parameters from the receiver, so it always agrees with the receiver.

### Params, out, and ref arguments

For a `params Metre[]` parameter, the analyzer examines each value of the expanded call. `Sum(a, time)` is QNT003 for
`time`, and `Sum(raw)` is also QNT003, as for a scalar parameter. The element can be a tuple. With
`params (Metre, Second)[]`, the call `Pairs((time, time))` is QNT003 on the first `time`. If you give a full array, as
in `Sum(heights)`, the analyzer uses the collection rule. The analyzer uses the same rules for the expanded form of a
C# 13 `params` collection. This includes `params ReadOnlySpan<Metre>`, `params IEnumerable<Metre>`, and
`params List<Metre>`.

The analyzer examines an `out` argument in the opposite direction. The parameter gives its value to the caller's
variable, so the variable is the target. With `void Read(out (Metre, Second) pair)`, the call
`Read(out (Second, Second) p)` is QNT003. The same rule is applicable to an `out Metre[]` parameter and a `Second[]`
variable. A discard such as `out _` and an `out var` declaration always agree, so the analyzer ignores them.

The analyzer examines a `ref` argument in the two directions. The value that goes in uses the argument rule. The value
that comes out uses the assignment rule. Thus, a `(float, Second)` variable for a `ref (Metre, Second)` parameter is
QNT003, because the unit is lost. An unannotated `ref float` or generic `ref T` accepts all values, so
`Swap(ref a, ref b)` operates on two `Metre` locals.

## Loops, tuples, and patterns

Some declarations have a variable that the analyzer cannot read from an initializer. The analyzer reads the quantity of
the variable from the alias written in the declaration, or from the value that the construct reads.

A `foreach` variable with an alias type has that quantity. A `var` loop variable gets the element quantity of the
collection:

```csharp
foreach (var h in heights) { Second t = h; }   // QNT002: h is a length
foreach (Metre h in pressures) { }             // QNT002 on the type: the elements are pressures
foreach (float h in heights) { }               // QNT002: the loop variable drops the unit
```

The analyzer compares the explicit type with the element quantity, as for an initializer. The lane rules are applicable
to a `Vector<Pascal>` loop variable. A `var` dictionary entry is a `KeyValuePair`, so `kv.Value` has the value quantity.

A loop source does not need `IEnumerable<T>`. The compiler also accepts a type with a `GetEnumerator` method that
returns a type with a `MoveNext` method and a `Current` property. The analyzer reads `GetEnumerator()` through the
collection, and `Current` through the enumerator. These all give a length:

- A class that returns `IEnumerator<Metre>`.
- A struct enumerator with a `Metre Current`.
- A `Walker<T>` of a `Tape<Metre>`.
- An extension `GetEnumerator`.

`await foreach` reads `GetAsyncEnumerator` with the same rule.

A tuple type written with aliases gives each element a quantity. `t.Distance`, `t.Item1`, and a field of a tuple that a
method returns all read the declared tuple type of their symbol. A `var` tuple has no written type, so its fields get
the quantities of its initializer. `var t = (distance, time);` makes `t.Item1` a length.
[Positions below the root](#positions-below-the-root) tells which tuple elements that do not agree cause a diagnostic,
and where the diagnostic goes.

```csharp
static (Metre Distance, Second Time) Pair(Metre d, Second t) => (t, d);   // QNT004 twice
```

A deconstruction gives each variable the quantity of the element at the same position. An explicit alias must agree
with the element (QNT002). A `var` variable gets the element quantity. The value can be a tuple
literal or a call with an alias tuple type:

```csharp
var (d, t) = Pair(x, y);        // d is a length, t is a time
(Second s, Metre m) = Pair(x, y);   // QNT002 twice
```

A type with a `Deconstruct` method operates as a tuple. The variables get the quantities of the out parameters, and a
nested deconstruction uses the nested `Deconstruct`. The generated `Deconstruct` of a positional record gives each
variable the quantity of its property.

The same rules are applicable to a `foreach` that deconstructs its element. The variables get their quantities from the
element of the collection, as in `(Metre, Second)[] pairs`. An explicit alias that does not agree is QNT002:

```csharp
foreach (var (d, t) in pairs) { }              // d is a length, t is a time
foreach ((Second s, Metre m) in pairs) { }     // QNT002 twice
```

A declaration pattern gets the quantity of its alias, so `x is Metre m` makes `m` a length. If `x` has a known quantity
that is different, the type in the pattern is QNT002. An unknown input, such as `object`, is a claim. `x is var m` gets
the quantity of `x`. The same rules are applicable to `case Metre m:` and to the arms of a switch expression.

C# lets you put a declaration in `and`, in parentheses, and in a top-level `not`. All of these patterns give the input
to the declaration, so `nullableTime is not Metre m` and `x is (Metre m and > 0)` compare `Metre` with the quantity of
`x`. In `or` and in a nested `not`, C# rejects the declaration.

A nested pattern gets its input from the part of the value that it examines. In a property pattern, the input is the
property or field, so `x is { Length: Metre m }` compares `Metre` with the quantity of `Length`.
`{ Core.Value: Metre v }` and `{ Core: { Value: Metre v } }` use the same rule.

In a positional pattern, the input is the `Deconstruct` out parameter or the tuple element, so
`p is (Metre a, Second b)` compares `a` and `b` with `p`. A `var` pattern such as `{ Length: var m }` gives `m` the
quantity of the member. A member without a quantity is a claim, as an `object` input is. An anonymous object keeps the
quantity of each member. For `var a = new { V = length };`, `a is { V: var v }` gives `v` the quantity of `V`.

A property pattern on a generic input reads the member through the type arguments. With a `Box<Metre>`, the pattern
`box is { Item: Second s }` is QNT002. In a list pattern, an element gets the element quantity of the input, so
`xs is [Second first, ..]` on a `Metre[]` is QNT002. A slice pattern captures part of the collection, so
`xs is [_, .. var rest]` makes `rest` a `Metre[]`.

A constant or relational pattern compares as `==` or as the operator that it writes. With `const Second Limit = 5f;`,
the patterns `length is Limit`, `length is > Limit`, and `case Limit:` are [QNT001](diagnostics.md#qnt001). The same
rule is applicable to these patterns in a switch expression, in a property pattern, and in each element of a positional
pattern. A literal and a plain `const float` have no quantity, so they give no diagnostic.

A type pattern compares its alias in the same way. `x is Second` and `case Second:` are QNT002 when `x` is a length. A
type that is not a catalog alias, such as `object`, gives no diagnostic.

## SIMD vectors carry the quantity of their lanes

You can think of a `Vector<Pascal>` as one pressure in many lanes. Vector arithmetic operates on each lane
independently, so `a + b` on two `Vector<float>` values adds each pair of lanes, and the full vector is the operand.
Thus, the analyzer uses the scalar rules for a vector. A `Vector<Pascal>` is a pressure, and the rules above are
applicable to it with no change.

```csharp
static Vector<Pascal> Sum(Vector<Pascal> p, Vector<Kelvin> t) => p + t;
// error QNT001: Operator '+' cannot combine 'length^-1 mass^1 time^-2' (Pascal) and 'temperature' (Kelvin)
```

This page calls the quantity of a vector the lane quantity. Write the alias as the type argument of
`System.Numerics.Vector<T>`, or of `Vector64<T>`, `Vector128<T>`, `Vector256<T>`, or `Vector512<T>` in
`System.Runtime.Intrinsics`. You can do this for locals, fields, parameters, properties, and return types. An element of
`Vector<Pascal>[]` or `Span<Vector<Pascal>>` is a pressure vector. Across assemblies, put `[Quantity("pressure")]` on
the `Vector<float>` declaration, and `[ElementQuantity("pressure")]` on a `Vector<float>[]`.

A lane has the vector's quantity, so `p[0]` is a pressure. `Vector<float> raw = p;` is
[QNT002](diagnostics.md#qnt002), as `float raw = pressure;` is.

### Broadcasts, loads, and stores

A broadcast literal is a literal. `new Vector<float>(0.5f)`, `Vector<float>.Zero`, `Vector<float>.One`, and
`new Vector<float>()` get the quantity of the other operand, so `p * new Vector<float>(0.5f) + Vector<float>.One`
is a pressure. A broadcast of a quantity keeps it: `new Vector<float>(pressure)` is a pressure vector.

A load gets the element quantity of its source. These loads keep it:

- `new Vector<float>(values)`, `new Vector<float>(values, index)`, and `Vector128.Create(values)` with a typed array or
  span. A span made with `AsSpan` or a slice keeps the quantity. `new Vector<float>(values.AsSpan(i))` and
  `new Vector<float>(span[i..])` load the elements of `values` and `span`.
- `Vector.LoadUnsafe(ref values[i])` and `Vector.LoadUnsafe(ref MemoryMarshal.GetArrayDataReference(values), offset)`.
  The analyzer monitors the quantity through `MemoryMarshal.GetArrayDataReference`, `MemoryMarshal.GetReference`, and
  `Unsafe.Add`.
- `MemoryMarshal.Cast<Pascal, Vector<Pascal>>(values)[i]`.

The alias in `new Vector<Pascal>(values)` has no effect. The analyzer gets the quantity from `values`.

A store assigns each lane to an element. The assignment rules are applicable to `p.CopyTo(destination)`,
`Vector.StoreUnsafe(p, ref destination[i])`, and the other stores. A `Kelvin[]` destination for a pressure vector is
QNT002. A plain `float[]` is also QNT002, because `raw[i] = pressure` is QNT002.

### Vector helper methods

Operators on vectors use the rules for scalars. The methods of `System.Numerics.Vector` and of the `Vector64` to
`Vector512` classes use the rules in this table:

| Methods                                                                                                                                                        | Result                                                                                                                                          | Check                                                                      |
|----------------------------------------------------------------------------------------------------------------------------------------------------------------|-------------------------------------------------------------------------------------------------------------------------------------------------|----------------------------------------------------------------------------|
| `Abs`, `Negate`, `Add`, `Subtract`, `Min`, `Max` and the `Number`, `Native`, and `Magnitude` methods of each, `Clamp`, `Round`, `Floor`, `Ceiling`, `Truncate` | The quantity of the operands. `Abs`, `Min`, `Max`, and `Clamp` stay absolute when all known operands are absolute. The others are not absolute. | [QNT003](diagnostics.md#qnt003) if operands are different                  |
| `ConditionalSelect(condition, left, right)`                                                                                                                    | The quantity of `left` and `right`. It stays absolute when the two are absolute.                                                                | QNT003 if they are different. The analyzer does not examine the condition. |
| `Create`, `CreateScalar`, `Load`, `LoadUnsafe`, `LoadAligned`                                                                                                  | The scalar or element quantity. It stays absolute when all known operands are absolute.                                                         | QNT003 if `Create` arguments are different                                 |
| `GetElement`, `ToScalar`, `WithElement`, `GetLower`, `GetUpper`, `WithLower`, `WithUpper`                                                                      | The lane quantity. It stays absolute when all known operands are absolute.                                                                      | None                                                                       |
| `Sum`                                                                                                                                                          | The lane quantity, not absolute                                                                                                                 | None                                                                       |
| The same-lane `AsVector`, `AsVector64` to `AsVector512`                                                                                                        | The lane quantity. It stays absolute when all known operands are absolute.                                                                      | None, because these change the vector type as a cast does                  |
| `Narrow`, `WidenLower`, `WidenUpper`, `ConvertToSingle`, `ConvertToDouble`, `ConvertToInt32`, `ConvertToInt64`                                                 | The lane quantity, not absolute                                                                                                                 | None, because these change width or storage type as a cast does            |
| `Widen(source, out low, out high)`                                                                                                                             | None                                                                                                                                            | QNT002 if `low` or `high` does not accept the quantity of `source`         |
| `Multiply`, `Dot`                                                                                                                                              | The product                                                                                                                                     | None                                                                       |
| `Divide`                                                                                                                                                       | The quotient                                                                                                                                    | None                                                                       |
| `FusedMultiplyAdd(a, b, c)`, `MultiplyAddEstimate`                                                                                                             | $[a][b]$                                                                                                                                        | QNT003 if $[c] \ne [a][b]$                                                 |
| `CopySign(value, sign)`                                                                                                                                        | $[\text{value}]$                                                                                                                                | None, because `sign` only supplies a sign                                  |
| `Equals`, `LessThan`, `LessThanOrEqual`, `GreaterThan`, `GreaterThanOrEqual`, and the `All` and `Any` methods of each                                          | Unknown                                                                                                                                         | QNT003 if operands are different                                           |
| `BitwiseAnd`, and the `&` operator                                                                                                                             | The quantity of the known operand                                                                                                               | None                                                                       |
| `AndNot(value, mask)`                                                                                                                                          | $[\text{value}]$                                                                                                                                | None                                                                       |
| `Store`, `StoreUnsafe`, `StoreAligned`, `StoreAlignedNonTemporal`, `CopyTo`, `TryCopyTo`                                                                       | None                                                                                                                                            | QNT002 if the destination does not accept the vector                       |
| `SquareRoot` on `Vector`, `Sqrt` on `Vector64` to `Vector512`                                                                                                  | Exponents divided by 2, as for `Math.Sqrt`                                                                                                      | None                                                                       |
| All other methods. They include bit casts such as `AsVectorSingle`, `BitwiseOr`, `Xor`, and shifts.                                                            | Unknown                                                                                                                                         | None                                                                       |

The first known operand sets the quantity that the other operands must have, as for `Math.Max`. The analyzer finds
operands from the parameter type and position, not from the name. An `int` index or an offset is not an operand.

Masks have no quantity, because a comparison returns lanes with all bits set or all bits clear, and these bits have no
dimension. `value & mask` is the only bitwise operation that keeps a quantity. Each lane is then the value or zero, so
the result has the value's quantity. Kernels use it to clear lanes before a store:

```csharp
Vector<float> keep = Vector.AsVectorSingle(~bothVacuum);
Vector<KilogramPerSquareMetreSecond> cleared = Vector.BitwiseAnd(mass, keep);
```

`Vector2`, `Vector3`, and `Vector4` have no type argument, so they are not lane vectors. A `[Quantity]` attribute or a
catalog line with `Vector3` storage gives the full value a quantity, but `.X` has no quantity. The rules do not include
hardware intrinsic classes such as `Avx`, `Sse`, `AdvSimd`, and `Fma`, so their results are unknown.
