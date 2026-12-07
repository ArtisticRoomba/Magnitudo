# Diagnostics

Magnitudo reports eleven diagnostics in the `DimensionalAnalysis` category. QNT000 to QNT006 and QNT008 are errors and
are on by default. [QNT009](#qnt009) and [QNT010](#qnt010) are warnings and are on by default. [QNT007](#qnt007) is a warning and is off by
default.

Each message prints a quantity as its exponent vector. The analyzer compares exponents, so the vector is what it
computed. A known quantity is followed by the catalog aliases that match it, such as `'temperature' (Kelvin, Kelvin64)`.
A message lists at most three aliases and then `...`. A literal, an unknown value, and a quantity that no alias matches
have no list.

QNT001 to QNT004 and QNT008 add a second sentence when both quantities are known and share a base dimension. The
sentence gives the factor between them, so a reader sees which dimension is missing or extra. Pressure and force share
mass, length, and time, so they get the sentence. Time and length share nothing, and a factor between them does not
help, so they get none. Equal dimensions with different kinds get no sentence. See
[Messages show both exponents and alias names](gotchas.md#messages-show-both-exponents-and-alias-names).

| ID | Title | Reported when |
| --- | --- | --- |
| [QNT000](#qnt000) | Invalid units catalog | A `.magnitudo` line cannot be parsed or is invalid. |
| [QNT001](#qnt001) | Incompatible quantities | `+`, `-`, `%`, a comparison, a constant or relational pattern, `?:`, `??`, `switch`, an implicit array, `Equals`, `CompareTo`, `Task.WhenAll`, or a join key combines different dimensions. |
| [QNT002](#qnt002) | Incompatible quantity assignment | An assigned value does not match the target's quantity. |
| [QNT003](#qnt003) | Incompatible argument quantity | An argument does not match the parameter's quantity. |
| [QNT004](#qnt004) | Incompatible return quantity | A returned value does not match the declared return quantity. |
| [QNT005](#qnt005) | Invalid conversion class | A `[UnitConversions]` class is not static partial, or is generic or nested. |
| [QNT006](#qnt006) | Argument must be dimensionless | A transcendental function such as `Math.Exp`, a `Pow` with a non-constant exponent or a non-fraction constant exponent, or a `Lerp` weight has a dimension. |
| [QNT007](#qnt007) | Unchecked quantity | A known operand meets an unannotated one. Off by default. |
| [QNT008](#qnt008) | Incompatible quantity cast | A cast to an alias changes the quantity of a known value. |
| [QNT009](#qnt009) | Public quantity needs an attribute | Public API takes its quantity from an alias, which other assemblies cannot see. |
| [QNT010](#qnt010) | Quantity differs from base member | A member declares a quantity that differs from the member it overrides or implements. |

[Code fixes](#code-fixes) covers the diagnostics that have an editor fix.

The examples use this catalog:

```text
length      | Metre          | global::System.Single | length=1
time        | Second         | global::System.Single | time=1
mass        | Kilogram       | global::System.Single | mass=1
velocity    | MetrePerSecond | global::System.Single | length=1,time=-1
force       | Newton         | global::System.Single | mass=1,length=1,time=-2
temperature | Kelvin         | global::System.Single | temperature=1
pressure    | Pascal         | global::System.Single | mass=1,length=-1,time=-2
ratio       | Ratio          | global::System.Single | 1
```

## QNT000

`Invalid units catalog: {0}`

The generator reports this on the offending line of a `.magnitudo` file. It skips the line and loads the rest. The
analyzer reads the catalog silently, so the error needs the generator to run.
[Catalog errors](catalog.md#catalog-errors) lists every message.

```text
Units.magnitudo(4,1): error QNT000: Invalid units catalog: Invalid dimension entry 'length=-1.5'.
```

Exponents are integers. Expect follow-on C# errors wherever the skipped alias appears.

Other causes are an unknown, repeated, or empty `kind` or `affine` option, a native integer storage type, an alias that is a C# keyword, a conversion on a non-floating storage
type, and a conversion scale or offset that is zero or out of range for its storage type.

## QNT001

`Operator '{0}' cannot combine {1} and {2}`

The analyzer reports this on `+`, `-`, `%`, `==`, `!=`, `<`, `<=`, `>`, or `>=` when both operands are known and their
dimensions differ. It also reports operands with equal dimensions and conflicting kinds, such as `torque + energy`.
Two absolute quantities (`affine`) added together, or an absolute quantity subtracted from a relative one, are also
QNT001. The message marks absolute quantities as in `temperature (absolute)`. See
[Kinds and absolute quantities](catalog.md#kinds-and-absolute-quantities).

```csharp
internal static float Total(Pascal pressure, Kelvin temperature) => pressure + temperature;
```

```text
error QNT001: Operator '+' cannot combine 'length^-1 mass^1 time^-2' (Pascal) and 'temperature' (Kelvin)
```

No mechanical fix exists, because the expression is wrong. A sum of pressure and temperature usually means a missing
term or two swapped variables.

The same message covers the branches of `c ? a : b`, `a ?? b`, and a switch expression. The operator text is `?:`,
`??`, or `switch`. A switch expression reports once, naming its first known arm and the first arm that differs.

```csharp
Metre m = flag ? length : time;
```

```text
error QNT001: Operator '?:' cannot combine 'length' (Metre) and 'time' (Second)
```

The result of a mismatched expression is unknown, so the assignment adds no second diagnostic. A literal or unknown
branch does not trigger the check. An arm that throws has no value and is skipped. A conditional or coalesce of
arrays, collections, or tuples compares every position, so `flag ? lengths : times` reports for `Metre[]` and
`Second[]`. The elements of an implicit array such as `new[] { length, time }` are one more case. The operator text is
`new[]`. A target with a known quantity reports QNT002, QNT003, or QNT004 at the element instead. A target that cannot
report, such as a `float[]` parameter, leaves the QNT001 report. An implicit array of implicit arrays follows the same
rule. A collection expression among its elements, as in `new[] { new[] { length }, [time] }`, follows it too. So does
one nested deeper, as in `new[] { new[] { new[] { length } }, [[time]] }`.

`Equals` and `CompareTo` on a number follow the rule of `==`. `length.Equals(time)`, `length.CompareTo(time)`, and
`object.Equals(length, time)` report with the method name as the operator text. A call to `Task.WhenAll` with tasks
of different quantities reports with the operator text `Task.WhenAll`. The two key selectors of a LINQ join follow the
rule of `==` too. The operator text is `equals` for `join ... on a equals b` and the method name for a call.

A dimensionless `Ratio` is a quantity, so `d + r` fails with `cannot combine 'length' (Metre) and 'dimensionless' (Ratio)`. Use
`d * r`. A literal takes the other side's quantity, so `distance > 0f` passes.

## QNT002

`Cannot assign {0} to {1}`

The analyzer reports this on an assignment, an initializer, a compound assignment, or a vector store. The message
names the value first and the target second.

```csharp
Kelvin temperature = pressure;
// error QNT002: Cannot assign 'length^-1 mass^1 time^-2' (Pascal) to 'temperature' (Kelvin)

Metre v = d / t;
// error QNT002: Cannot assign 'length^1 time^-1' (MetrePerSecond) to 'length' (Metre). The value has an extra factor of 'time^-1'.
```

The second case is a formula that produced a velocity. Change the target to `MetrePerSecond`.

The code fix changes the declared type to a matching alias.

A declaration pattern reports this too. That includes one nested in a property or positional pattern, as in
`x is { Length: Second s }`, where the input is the quantity of `Length`. A declaration under `and`, parentheses, or
`not` reports as well.

`*=` and `/=` need a dimensionless right side, because anything else changes the target's dimension:

```csharp
distance *= time;    // Cannot assign 'length^1 time^1' to 'length' (Metre). The value has an extra factor of 'time'.
distance *= 2f;      // fine
```

A known quantity cannot go into an unannotated target:

```csharp
float raw = pressure;
// error QNT002: Cannot assign 'length^-1 mass^1 time^-2' (Pascal) to 'unannotated scalar'
```

Declare the alias type: `Pascal raw = pressure;`. A `var` local is not an unannotated target, because it takes the
quantity of its initializer. Dimensionless values and discards are exempt.

A vector store is an assignment of each lane, and so is each `out` argument of `Vector.Widen`:

```csharp
Vector<Pascal> p = new Vector<float>(pressures);
p.CopyTo(temperatures);
// error QNT002: Cannot assign 'length^-1 mass^1 time^-2' (Pascal) to 'temperature' (Kelvin)

Vector.Widen(p, out Vector<double> low, out Vector<double> high);
// error QNT002 on each out argument: Cannot assign 'length^-1 mass^1 time^-2' (Pascal) to 'unannotated scalar'
```

Here `pressures` is a `Pascal[]` and `temperatures` is a `Kelvin[]`. Declare the halves as `Vector<Pascal64>`.

A whole array or collection carries the quantity of its elements. The message says so:

```csharp
Metre[] heights = pressures;
// error QNT002: Cannot assign 'elements of length^-1 mass^1 time^-2' (Pascal) to 'elements of length' (Metre).
// The value has an extra factor of 'length^-2 mass^1 time^-2'.
```

The analyzer reports this only when both element quantities are known. A plain `float[]` on either side is silent.

The message names the innermost position of the mismatch. A collection reads `elements of`, a pointer reads
`pointee of`, and a function pointer or delegate reads `return of` or `parameter #1 of`. Any other generic type reads
`type argument` with the name of the type parameter. So does a dictionary, because its entry has a key beside the value:

```csharp
delegate*<Second, Second> w = p;   // p is a delegate*<Metre, Second>
// error QNT002: Cannot assign 'parameter #1 of length' (Metre) to 'parameter #1 of time' (Second).

Func<Second> f = getLength;        // getLength is a Func<Metre>
// error QNT002: Cannot assign 'return of length' (Metre) to 'return of time' (Second).

Vec<Second> v = lengths;           // lengths is a Vec<Metre>
// error QNT002: Cannot assign 'type argument T of length' (Metre) to 'type argument T of time' (Second).

Dictionary<int, Second> d = byIndex;   // byIndex is a Dictionary<int, Metre>
// error QNT002: Cannot assign 'type argument TValue of length' (Metre) to 'type argument TValue of time' (Second).
```

A tuple element and the root keep the plain form, as in `Cannot assign 'length' (Metre) to 'time' (Second)`.
[QNT010](#qnt010) names positions the same way.

A collection expression, an array initializer, and a spread check each element against the target. The report goes on
the element:

```csharp
Metre[] heights = [length, time];
// error QNT002: Cannot assign 'time' (Second) to 'length' (Metre)
```

A plain element of a tuple type follows the scalar rule. `(Metre, float) t = (length, time);` is QNT002 on `time`,
like `float raw = time;`.

## QNT003

`Argument has quantity {0}, but parameter '{1}' requires {2}`

The analyzer reports this when a parameter has a quantity and the argument does not satisfy it.

```csharp
internal static void SetTarget(Kelvin value) { }

SetTarget(pressure);
// error QNT003: Argument has quantity 'length^-1 mass^1 time^-2' (Pascal), but parameter 'value' requires 'temperature' (Kelvin)

SetTarget(raw);
// error QNT003: Argument has quantity 'unannotated scalar', but parameter 'value' requires 'temperature' (Kelvin)
```

An unannotated argument fails here even though assignment accepts it.
[How Magnitudo works](how-it-works.md#what-each-position-accepts) gives the reason. Annotate `raw` at its source, or
cast it at the call, as in `SetTarget((Kelvin)raw)`. The code fix adds that cast. Literals such as `SetTarget(0f)` pass.

A call through a generic delegate checks its arguments against the written type arguments. With
`Func<Metre, Second> f`, `f(time)` is QNT003, as for a delegate that you declare.

The expanded form of a `params` array or `params` collection checks each value. That covers `params ReadOnlySpan<Metre>`,
`params IEnumerable<Metre>`, and `params List<Metre>`. A collection expression argument such as `Take([time])` reports on
the element. A method group converted to a delegate reports here when a parameter of the method conflicts with the
delegate parameter. With `delegate void Take(Metre m);` and `void F(Second s)`, `Take t = F;` is QNT003 on `F`.
The message for a method group reads `Delegate argument has quantity {0}, but method parameter '{1}' requires {2}`.

A collection argument compares element quantities. Passing a `Pascal[]` to a `Metre[]` or `ReadOnlySpan<Metre>`
parameter reports `Argument has quantity 'elements of length^-1 mass^1 time^-2' (Pascal), but parameter 'values'
requires 'elements of length' (Metre)`, followed by the factor sentence. A `float[]` argument is silent.

For `out`, the caller's variable must accept the parameter's quantity. `Read(out p)` with `Pascal p` and an
`out Kelvin` parameter fails. The message still names the argument first. The check reaches every position of a tuple
or collection, so `out (Second, Second) p` fails for an `out (Metre, Second)` parameter. A `ref` argument is checked in
both directions. A discard is never wrong.

A member of a C# 14 extension block checks its receiver against the parameter of the block. With
`extension(Metre x)`, the call `time.Plus(length)` reports `time` as an argument for the parameter `x`.

`Abs`, `Clamp`, `Max`, `MaxMagnitude`, `Min`, and `MinMagnitude` on `Math` and `MathF` need matching arguments. The
first known argument sets the expected quantity:

```csharp
Math.Max(pressure, temperature);
// error QNT003: Argument has quantity 'temperature' (Kelvin), but parameter 'val2' requires
// 'length^-1 mass^1 time^-2' (Pascal)
```

Generated conversions carry quantities too, so `UnitConversions.ToCelsius(pressure)` fails the same way.

Vector helpers such as `Vector.Min`, `Vector.ConditionalSelect`, and `Vector.LessThan` follow the same rule. The
[helper table](how-it-works.md#vector-helper-methods) lists them. For `FusedMultiplyAdd(a, b, c)`, the addend `c` must
match the product $[a][b]$.

## QNT004

`Returned expression has quantity {0}, but the method returns {1}`

The analyzer reports this on a `return` statement or an expression body. Property getters are checked against the
property. Async methods are checked against the `T` of `Task<T>`. Local functions and lambdas with a declared return
quantity are checked against themselves, not the enclosing method. A lambda converted to a delegate that you declare
with an alias return, as in `delegate Metre Measure();`, is checked against that return. A lambda converted to a generic
delegate is checked against the alias that the type argument writes, as in `Func<Kelvin> f = () => pressure;`. A lambda
passed to a source method follows the parameter type, so `Run(() => time)` fails for `void Run(Func<Metre> f)`. Conversion
operator bodies are checked like methods.

A method group reports this when its return quantity conflicts with the delegate return. The report goes on the method
group, because it has no returned expression. With `delegate Metre Measure();` and `Second GetTime()`, `Measure m = GetTime;`
is QNT004. The message reads `Method returns {0}, but the delegate returns {1}`. A generic method group such as
`Func<Metre> f = Gen<Second>;` or `gs.Get` for a `G<Second> gs` is checked from the aliases written in the source. A
collection expression in a `return` reports on the element.

Newton's second law gives $[F] = M\,L\,T^{-2}$. Dropping one factor of time:

```csharp
internal static Newton Force(Kilogram mass, Metre distance, Second time) => mass * distance / time;
```

```text
error QNT004: Returned expression has quantity 'length^1 mass^1 time^-1', but the method returns 'length^1 mass^1 time^-2' (Newton). The value has an extra factor of 'time'.
```

The sentence names the missing divisor. Divide by `time * time` to fix it.

A method that returns a plain `float` cannot return a quantity, for the same reason as `float x = pressure;`:

```csharp
internal static float Raw(Pascal pressure) => pressure;
// error QNT004: Returned expression has quantity 'length^-1 mass^1 time^-2' (Pascal), but the method returns 'unannotated scalar'
```

A method declared to return `Kelvin` can return a raw `float`. The code fix changes the return type to a matching alias.

To rebuild a quantity from a plain number, such as `Math.Exp(logN)`, multiply it by a unit constant: `Math.Exp(logN) * Units.Mole`.
See [Unit constants](catalog.md#unit-constants).

## QNT005

`Class '{0}' marked [UnitConversions] must be a static partial, non-generic, top-level class`

The generator reports this at the class name when a `[UnitConversions]` class cannot receive conversions. It skips
that class. The check runs only when the catalog has at least one quantity.

```csharp
[Magnitudo.UnitConversions]
public static class Temperatures { }
// error QNT005: Class 'Temperatures' marked [UnitConversions] must be a static partial, non-generic, top-level class
```

Add `partial` so the generator can add the methods:

```csharp
[Magnitudo.UnitConversions]
public static partial class Temperatures { }
```

A generic class needs its type parameters removed. A nested class needs to move to the top level.

## QNT006

`Argument of '{0}' has quantity {1}, but it must be dimensionless`

The analyzer reports this on an argument of an exponential, logarithmic, trigonometric, or hyperbolic function. The
functions are `Exp`, `Log`, `Sin`, `Cos`, `Tan`, `Asin`, `Acos`, `Atan`, `Sinh`, `Cosh`, `Tanh`, `Asinh`, `Acosh`,
`Atanh`, and their variants (`Exp2`, `ExpM1`, `Log10`, `LogP1`, `SinPi`, `SinCos`, and so on) on `Math`, `MathF`,
`float`, and `double`. Every argument is checked, including the base in `Math.Log(a, newBase)`. Literal and unknown
arguments pass.

`Pow` is checked in two cases. A variable exponent needs a dimensionless base and a dimensionless exponent. A
constant exponent that is not a fraction with a denominator up to 12, such as `0.37`, needs a dimensionless base.
The analyzer reports the base. A literal, unknown, or dimensionless base passes. A fraction such as `1.5` passes
for any base, because it has a dimension rule.

A dimensioned base raised to a power like `0.37` has no unit. Empirical correlations hide this, because their
constants absorb the unit. Divide the base by a reference value first:

```csharp
MathF.Pow(pressure / referencePressure, 0.37f)
```
`Lerp(a, b, t)` checks `t` only. QNT006 does not check `Atan2`. [QNT003](#qnt003) requires its two arguments to match.

These functions are power series, so they add terms of every power of the argument. That is meaningful only when the
argument has no dimension. An Arrhenius factor needs the activation energy divided by the thermal energy:

```csharp
internal static Ratio Arrhenius(Pascal activation, PascalPerMoleKelvin gasConstant, Kelvin t, Mole n) =>
    MathF.Exp(-activation / (gasConstant * t));
```

```text
error QNT006: Argument of 'MathF.Exp' has quantity 'amount^-1', but it must be dimensionless
```

The amount of substance is missing from the denominator. Divide by `gasConstant * t * n` to fix it.

To take a log or a variable power of a quantity on purpose, divide it by a unit constant first, as in
`Math.Log(pressure / Units.Pascal)`. The constant is exactly 1, so the value does not change. See
[Take logs and variable powers of a value in a unit](gotchas.md#take-logs-and-variable-powers-of-a-value-in-a-unit).

The result of these functions is dimensionless, so `Metre m = MathF.Exp(raw);` is
[QNT002](diagnostics.md#qnt002).

## QNT007

`Operator '{0}' combines {1} with an unannotated value, so the result is not checked`

This rule is off by default. An unannotated value is unknown, and an unknown value never causes an error inside an
expression. The result of `length + raw` is unknown, so every check downstream of it is also skipped. QNT007 lists
those places.

The analyzer reports at the unknown operand when the other operand is known. A literal or a compile-time constant
does not count as unknown, because it adopts the other operand's quantity. Two unknown operands are silent.

```csharp
Metre Shift(Metre length, float raw) => length + raw;
// warning QNT007: Operator '+' combines 'length' (Metre) with an unannotated value, so the result is not checked
```

The rule covers these constructs:

- The operators `+`, `-`, `%`, `*`, `/`, `==`, `!=`, `<`, `<=`, `>`, and `>=`. String concatenation is excluded.
- The compound assignments `+=`, `-=`, `%=`, `*=`, and `/=` with a known target.
- `Max`, `Min`, `Clamp`, `Hypot`, `IEEERemainder`, `Atan2`, `Lerp` endpoints, and scalar `FusedMultiplyAdd`.
- The vector helpers that need matching operands, such as `Vector.Min`, `Vector.Multiply`, and `Vector.LessThan`.

The fix is to give the unknown value a quantity. Declare a typed local, such as `Metre shift = raw;`, or annotate the
source. A hoisted `Vector<float> half` becomes `Vector<Ratio> half`.

QNT007 is meant for auditing code, not for always-on use. Raw values are normal at the edges of a program, so a
project that adopts quantities step by step reports many warnings. Turn the rule on for a review, then turn it off:

```ini
[*.cs]
dotnet_diagnostic.QNT007.severity = warning
```

## QNT008

`Cannot cast {0} to {1}`

A cast to a catalog alias claims that quantity for the value. The claim is accepted for an unknown value, a literal, or
a known value with the same dimension and a compatible kind. The analyzer reports a known value that differs. The
message ends with the same factor sentence as QNT002 when the dimensions share a base dimension.

```csharp
Kelvin t = (Kelvin)pressure;
// error QNT008: Cannot cast 'length^-1 mass^1 time^-2' (Pascal) to 'temperature' (Kelvin)
```

The cast gives the alias's quantity to the expression even after the error, so one mistake reports once. These forms
pass: `(Kelvin)raw`, `(Kelvin)293f`, `(Kelvin?)raw`, and `(Kelvin)temperature`. A cast can also attach a kind to a
kindless value, as in `(NewtonMetre)(force * distance)`. A cast to a kinded alias of another kind, such as
`(NewtonMetre)energy`, is QNT008.

A cast to a vector of an alias, such as `(Vector<Pascal>)v`, is a claim about the lane quantity. A known lane quantity
that differs is QNT008.

A cast to a pointer type compares the pointee. `(Second*)lengths` for a `Metre*` is QNT008, and so is
`(Metre*)(void*)times` for a `Second*`, because the cast keeps the pointee of its operand. A `void*` local that stores
the pointer has no pointee, so `void* v = times; var p = (Metre*)v;` passes. A cast to a plain `float*` passes too.
An integer drops the pointee in the same way. `(Metre*)(nint)times` and `(Metre*)(long)times` pass.

A cast through a user-defined conversion operator compares the cast target with the operator's return quantity. The
operand is not part of that check. `(Second)span` is QNT008 when the operator returns `Metre`. The cast target is the
claim for the expression, so `Second t = (Second)span;` reports only QNT008.

Only a cast to an alias counts. A cast to `float` or `double` is transparent, so `float x = (float)pressure;` is still
[QNT002](#qnt002). The `as` operator and pattern casts are not checked.

The fix is to correct the value, or to convert it with a catalog conversion. Do not cast to change the unit.

## QNT009

`'{0}' has quantity {1} from an alias, which other assemblies cannot see. Add {2}.`

An alias erases to its primitive type in the compiled assembly. Code that references the library sees `float`, so the
analyzer cannot check calls into it. The attribute carries the quantity in metadata. The rule reports a declaration that
other assemblies can see and that has no attribute. That means a public or protected member, a protected internal
member, or a member of a public type. A `private protected` member does not count.

```csharp
public static void Set(Pascal pressure) { }
// warning QNT009: 'pressure' has quantity 'length^-1 mass^1 time^-2' (Pascal) from an alias, which other assemblies
// cannot see. Add [Quantity("pressure")].
```

A method that returns `Task<Alias>` or `ValueTask<Alias>` needs `[return: Quantity("id")]` too. The attribute
describes the awaited value, which is the same quantity the analyzer reads for `await` inside the library.

The rule covers fields, properties, indexers, method return types, and the parameters of methods, constructors,
indexers, and delegates. It also covers the return type of a delegate and the return and parameter of a public
conversion operator. It reports at the type in the declaration. A scalar alias, `Alias?`, and a lane vector such as
`Vector<Pascal>` need `[Quantity]`. A collection of aliases, such as `Metre[]` or `List<Metre>`, needs
`[ElementQuantity]`. A method return takes `[return: Quantity("pressure")]`. A generic type that holds no elements,
such as `Func<Metre>` or `Lazy<Metre>`, is not reported, because no attribute can describe its type argument.

The fix is to add the attribute that the message names. The code fix does this.

```csharp
public static void Set([Quantity("pressure")] Pascal pressure) { }
```

A positional record parameter also declares a property. C# puts an unqualified attribute only on the parameter, so
the generated property stays a plain `float` for other assemblies. The property needs its own
`[property: Quantity("id")]`. The rule reports one QNT009 on the parameter type until both attributes exist.

```csharp
public sealed record Op(Kelvin Temperature);
// warning QNT009: 'Temperature' has quantity 'temperature' (Kelvin) from an alias, which other assemblies cannot
// see. Add [Quantity("temperature")] and [property: Quantity("temperature")].

public sealed record Op([Quantity("temperature")] [property: Quantity("temperature")] Kelvin Temperature);
```

A property that the record body declares itself is an ordinary property. It carries its own `[Quantity]`, and the
parameter needs only the parameter attribute.

The rule skips overrides and explicit interface implementations, because the base declaration holds the contract. It
skips generated code. Events are not checked. The diagnostic
carries the properties `Attribute`, `QuantityId`, and `Target` (`return`, `parameter`, or `member`) for the code fix.
A record parameter adds `RecordProperty` (`true` when the property attribute is missing) and `ParameterMissing`
(`true` when the parameter attribute is missing).

An application that no other assembly references has no consumers. Turn the rule off for it with
`dotnet_diagnostic.QNT009.severity = none` in `.editorconfig`.

## QNT010

`'{0}' has quantity {1}, but '{2}' declares {3}`

A member without a quantity inherits the quantity of the member it overrides or implements. A member that declares its
own quantity must agree with that base member in dimension and kind. Otherwise code that calls the base member and code
that calls the override would see different quantities for the same value.

```csharp
class Base { public virtual Metre Size() => 1f; }
class Derived : Base { public override Second Size() => 1f; }
// warning QNT010: 'Derived.Size' has quantity 'time' (Second), but 'Base.Size' declares 'length' (Metre)
```

The rule covers properties, indexers, method returns, parameters, and element quantities. It compares every position of
the written type, including tuple elements and the type arguments of a generic base. In `class D : B<Metre>`, an
override of `T Get()` that returns `Second` reports. It reports at the type of the member or parameter. A member that conflicts with several base members gets one report for each. The fix is to change
the quantity of the member or of the base member.

A member with no quantity of its own that implements interfaces with different quantities takes the first one and
reports nothing. See [Quantities from several interfaces](missing.md#quantities-from-several-interfaces).

## Code fixes

`Magnitudo.Analyzers` ships a code fix assembly next to the analyzer. It lives in a separate assembly because an
analyzer assembly must not reference the Roslyn workspace libraries. Each fix has a Fix All action for a document, a
project, or a solution.

| Diagnostic | Fix |
| --- | --- |
| [QNT002](#qnt002) | Changes the declared type of a local, field, or property to an alias that matches the value. |
| [QNT003](#qnt003) | Casts an unannotated argument to an alias that matches the parameter. |
| [QNT004](#qnt004) | Changes the return type of the method, local function, property, or indexer to an alias that matches the value. |
| [QNT009](#qnt009) | Adds `[Quantity("id")]`, `[ElementQuantity("id")]`, or `[return: Quantity("id")]`. A record parameter also gets `[property: Quantity("id")]`. |

A fix offers one action per matching alias that has the same storage type as the code it changes. A `float` value gets
`Kelvin` and a `double` value gets `Kelvin64`, because the other alias would change the value type. The QNT002 fix
keeps a `?` on a nullable type and the trivia around the type. For an assignment `x = value;` it changes the
declaration of `x` when `x` is a local in the same document.

A fix offers nothing in these cases, because the change would be a guess:

- No alias matches the value.
- The mismatch is between collections, or between two known quantities in an argument (QNT003).
- The declaration is `var`, shares one type with other variables, or has a generic, array, or `ref` type.
- The method is `async`, or the return is inside a lambda.
- The QNT003 argument is written with `in` or `ref`, because a cast cannot be passed by reference.

The QNT003 cast adds parentheses when the argument is not a primary expression, as in `(Kelvin)(a + b)`. The QNT009 fix
adds a new attribute list and never merges into an existing one. It writes `Quantity` when the file has
`using Magnitudo;`, and `Magnitudo.Quantity` otherwise. It never adds a using directive.

Two attributes on a record parameter make the line long. The QNT009 fix reflows a positional record when the list has
two or more parameters and the changed line is wider than 120 columns. Each parameter moves to its own line, one level
deeper than the declaration. The fix keeps the line endings and tabs of the document. A list that already spans several
lines keeps its layout.

Fix All adds every attribute of a document first. It then reflows each list once, so the fixes for separate parameters
of one record do not conflict.

The analyzer passes the aliases to the fix as diagnostic properties. QNT002 and QNT004 carry `ValueAliases`. QNT003
carries `ParameterAliases` when the argument is unannotated. QNT002 and QNT004 carry `Collection` for a collection
mismatch.

## Severity and suppression

These are ordinary Roslyn diagnostics. Magnitudo adds no controls of its own. Use `.editorconfig` to change a rule's
severity for a project or folder:

```ini
[*.cs]
dotnet_diagnostic.QNT003.severity = warning
dotnet_diagnostic.QNT001.severity = none
```

Use a pragma for a single statement:

```csharp
#pragma warning disable QNT001
return pressure + temperature;
#pragma warning restore QNT001
```

Each suppression is a hole in the analysis. A rule that needs suppressing in many places usually points to a missing
catalog quantity or a missing annotation.
