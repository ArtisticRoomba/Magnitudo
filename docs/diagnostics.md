# Diagnostics

Magnitudo reports eleven diagnostics in the `DimensionalAnalysis` category. QNT000 to QNT006 and QNT008 are errors, and
their default setting is on. [QNT009](#qnt009) and [QNT010](#qnt010) are warnings, and their default setting is on.
[QNT007](#qnt007) is a warning, and its default setting is off.

Each message shows a quantity as its exponent vector, because the analyzer compares exponents and the vector is what
it calculated. After a known quantity, the message gives the catalog aliases that agree with it, such as
`'temperature' (Kelvin, Kelvin64)`. A message shows not more than three aliases and then `...`. A literal, an unknown
value, and a quantity that no alias agrees with have no list.

QNT001 to QNT004 and QNT008 add a second sentence when the two quantities are known and have one or more of the same
base dimensions. The sentence gives the factor between them, so you can find the missing dimension or the dimension
that is not necessary. Pressure and force each have mass, length, and time, so they get the sentence. Time and length
have no base dimension that is the same, so a factor between them does not help you, and they get no sentence. Equal
dimensions with different kinds get no sentence. Refer to
[Messages show both exponents and alias names](gotchas.md#messages-show-both-exponents-and-alias-names).

| ID                | Title                              | Reported when                                                                                                                                                                                                                   |
|-------------------|------------------------------------|---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| [QNT000](#qnt000) | Invalid units catalog              | The parser cannot parse a `.magnitudo` line, or the line is incorrect.                                                                                                                                                          |
| [QNT001](#qnt001) | Incompatible quantities            | `+`, `-`, `%`, a comparison, a constant or relational pattern, `?:`, `??`, `switch`, an implicit array, `Equals`, `CompareTo`, `Task.WhenAll`, or a join key puts together different dimensions.                                |
| [QNT002](#qnt002) | Incompatible quantity assignment   | An assigned value does not agree with the target's quantity.                                                                                                                                                                    |
| [QNT003](#qnt003) | Incompatible argument quantity     | An argument does not agree with the parameter's quantity.                                                                                                                                                                       |
| [QNT004](#qnt004) | Incompatible return quantity       | A returned value does not agree with the declared return quantity.                                                                                                                                                              |
| [QNT005](#qnt005) | Invalid conversion class           | A `[UnitConversions]` class is not static partial, or is generic or nested.                                                                                                                                                     |
| [QNT006](#qnt006) | Argument must be dimensionless     | An argument that must be dimensionless has a dimension: an argument of `Math.Exp` or another transcendental function, the base or the exponent of a `Pow` with an exponent that is not a constant fraction, or a `Lerp` weight. |
| [QNT007](#qnt007) | Unchecked quantity                 | A known operand and an unannotated operand are in one operation. The default setting of the rule is off.                                                                                                                        |
| [QNT008](#qnt008) | Incompatible quantity cast         | A cast to an alias changes the quantity of a known value.                                                                                                                                                                       |
| [QNT009](#qnt009) | Public quantity needs an attribute | Public API gets its quantity from an alias, and other assemblies cannot read the alias.                                                                                                                                         |
| [QNT010](#qnt010) | Quantity differs from base member  | A member declares a quantity that is different from the quantity of the member that it overrides or implements.                                                                                                                 |

[Code fixes](#code-fixes) shows the diagnostics that have a code fix in the editor.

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

QNT000 is a parse error for the catalog. The generator reports it on the line with the error in a `.magnitudo` file.
The generator then ignores the line and reads the remaining lines. The analyzer reads the catalog but does not report
errors, so QNT000 shows only when the generator runs.
[Catalog errors](catalog.md#catalog-errors) shows all the messages.

```text
Units.magnitudo(4,1): error QNT000: Invalid units catalog: Invalid dimension entry 'length=-1.5'.
```

Exponents are integers. The ignored line declares no alias, so C# errors also occur at each position that uses that
alias.

QNT000 has these other causes:

- An unknown or empty `kind` or `affine` option, or one that occurs more than one time.
- A storage type that is a native integer.
- An alias that is a C# keyword.
- A conversion on a storage type that is not floating-point.
- A conversion scale that is zero, or a scale or offset that is out of the range of its storage type.

## QNT001

`Operator '{0}' cannot combine {1} and {2}`

QNT001 is the error for a sum or a comparison of two different dimensions. The analyzer reports it on `+`, `-`, `%`,
`==`, `!=`, `<`, `<=`, `>`, or `>=` when the two operands are known and have different dimensions. It also reports
operands with equal dimensions and different kinds, such as `torque + energy`.

The sum of two absolute quantities (`affine`) is also QNT001, and so is an absolute quantity subtracted from a relative
one. The message identifies absolute quantities, as in `temperature (absolute)`. Refer to
[Kinds and absolute quantities](catalog.md#kinds-and-absolute-quantities).

```csharp
internal static float Total(Pascal pressure, Kelvin temperature) => pressure + temperature;
```

```text
error QNT001: Operator '+' cannot combine 'length^-1 mass^1 time^-2' (Pascal) and 'temperature' (Kelvin)
```

There is no automatic correction, because the expression is incorrect. A sum of pressure and temperature is usually the
result of a missing term or of two variables in incorrect positions.

The analyzer uses the same message for the branches of `c ? a : b`, `a ?? b`, and a switch expression. The operator
text is `?:`, `??`, or `switch`. For a switch expression, the analyzer reports the error one time. The message gives the
first known arm and the first arm that is different.

```csharp
Metre m = flag ? length : time;
```

```text
error QNT001: Operator '?:' cannot combine 'length' (Metre) and 'time' (Second)
```

The result of an expression with this error is unknown, so the assignment does not add a second diagnostic. A literal
or unknown branch does not cause this diagnostic. An arm that throws has no value, so the analyzer ignores it.

For branches that are arrays, collections, or tuples, the analyzer compares each position. Thus,
`flag ? lengths : times` is QNT001 for a `Metre[]` and a `Second[]`.

The elements of an implicit array such as `new[] { length, time }` use the same rule, with the operator text `new[]`.
When the target has a known quantity, the analyzer reports QNT002, QNT003, or QNT004 on the element. When the target
cannot get an error, as for a `float[]` parameter, the analyzer reports QNT001. The same rules are applicable to an
implicit array of implicit arrays, and to a collection expression in it, as in `new[] { new[] { length }, [time] }`.
They are also applicable at deeper levels, as in `new[] { new[] { new[] { length } }, [[time]] }`.

`Equals` and `CompareTo` on a number use the rule of `==`. `length.Equals(time)`, `length.CompareTo(time)`, and
`object.Equals(length, time)` are QNT001, and the operator text is the method name. A call to `Task.WhenAll` with tasks
of different quantities is QNT001 with the operator text `Task.WhenAll`. The two key selectors of a LINQ join also use
the rule of `==`. The operator text is `equals` for `join ... on a equals b`, and the method name for a call.

A dimensionless `Ratio` is a quantity, so `d + r` gives the error
`cannot combine 'length' (Metre) and 'dimensionless' (Ratio)`. Use `d * r`. A literal gets the other side's quantity,
so `distance > 0f` gives no diagnostic.

## QNT002

`Cannot assign {0} to {1}`

QNT002 is the check that the value agrees with the target that it goes into. The analyzer reports it on an assignment,
an initializer, a compound assignment, or a vector store. The message gives the value first and the target second.

```csharp
Kelvin temperature = pressure;
// error QNT002: Cannot assign 'length^-1 mass^1 time^-2' (Pascal) to 'temperature' (Kelvin)

Metre v = d / t;
// error QNT002: Cannot assign 'length^1 time^-1' (MetrePerSecond) to 'length' (Metre). The value has an extra factor of 'time^-1'.
```

In the second example, the formula gives a velocity, so change the target to `MetrePerSecond`.

The code fix changes the declared type to an alias that agrees with the value.

The analyzer also reports QNT002 for a declaration pattern. This includes a declaration pattern in a property pattern
or a positional pattern, as in `x is { Length: Second s }`, where the input is the quantity of `Length`. It also
reports a declaration in `and`, in parentheses, or in `not`.

For `*=` and `/=`, the right operand must be dimensionless, because a different value changes the target's dimension:

```csharp
distance *= time;    // Cannot assign 'length^1 time^1' to 'length' (Metre). The value has an extra factor of 'time'.
distance *= 2f;      // fine
```

A known quantity cannot go into an unannotated target:

```csharp
float raw = pressure;
// error QNT002: Cannot assign 'length^-1 mass^1 time^-2' (Pascal) to 'unannotated scalar'
```

Declare the alias type, as in `Pascal raw = pressure;`. A `var` local is not an unannotated target, because it gets
the quantity of its initializer. This rule is not applicable to dimensionless values and discards.

A vector store is an assignment of each lane, and so is each `out` argument of `Vector.Widen`:

```csharp
Vector<Pascal> p = new Vector<float>(pressures);
p.CopyTo(temperatures);
// error QNT002: Cannot assign 'length^-1 mass^1 time^-2' (Pascal) to 'temperature' (Kelvin)

Vector.Widen(p, out Vector<double> low, out Vector<double> high);
// error QNT002 on each out argument: Cannot assign 'length^-1 mass^1 time^-2' (Pascal) to 'unannotated scalar'
```

Here `pressures` is a `Pascal[]` and `temperatures` is a `Kelvin[]`. Declare the halves as
`Vector<Pascal64>`.

A full array or collection has the quantity of its elements. The message shows this:

```csharp
Metre[] heights = pressures;
// error QNT002: Cannot assign 'elements of length^-1 mass^1 time^-2' (Pascal) to 'elements of length' (Metre).
// The value has an extra factor of 'length^-2 mass^1 time^-2'.
```

The analyzer reports this error only when the two element quantities are known, so a plain `float[]` on one side
gives no diagnostic.

The message gives the innermost position that does not agree. For a collection, the message says `elements of`, and
for a pointer, it says `pointee of`. For a function pointer or a delegate, it says `return of` or `parameter #1 of`.
For all other generic types, it says `type argument` and the name of the type parameter. A dictionary uses this form
too, because its entry has a key and a value:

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

A tuple element and the root use the plain form, as in `Cannot assign 'length' (Metre) to 'time' (Second)`.
[QNT010](#qnt010) gives positions in the same way.

For a collection expression, an array initializer, and a spread, the analyzer compares each element with the target,
so the diagnostic goes on the element:

```csharp
Metre[] heights = [length, time];
// error QNT002: Cannot assign 'time' (Second) to 'length' (Metre)
```

The scalar rule is applicable to a plain element of a tuple type. `(Metre, float) t = (length, time);` is QNT002 on
`time`, as `float raw = time;` is.

## QNT003

`Argument has quantity {0}, but parameter '{1}' requires {2}`

The analyzer reports QNT003 when a parameter has a quantity and the argument does not agree with it. QNT003 is QNT002
for the value that you give to a call.

```csharp
internal static void SetTarget(Kelvin value) { }

SetTarget(pressure);
// error QNT003: Argument has quantity 'length^-1 mass^1 time^-2' (Pascal), but parameter 'value' requires 'temperature' (Kelvin)

SetTarget(raw);
// error QNT003: Argument has quantity 'unannotated scalar', but parameter 'value' requires 'temperature' (Kelvin)
```

An unannotated argument causes an error here, but an assignment accepts it.
[How Magnitudo works](how-it-works.md#what-each-position-accepts) gives the cause. Annotate `raw` at its source, or
cast it at the call, as in `SetTarget((Kelvin)raw)`. The code fix adds that cast. Literals such as `SetTarget(0f)` give
no diagnostic.

For a call through a generic delegate, the analyzer compares the arguments with the written type arguments. With
`Func<Metre, Second> f`, `f(time)` is QNT003, as for a delegate that you declare.

For the expanded form of a `params` array or `params` collection, the analyzer examines each value. This includes
`params ReadOnlySpan<Metre>`, `params IEnumerable<Metre>`, and `params List<Metre>`. For a collection expression
argument such as `Take([time])`, the diagnostic goes on the element.

A method group that converts to a delegate gets QNT003 when a parameter of the method does not agree with the delegate
parameter. With `delegate void Take(Metre m);` and `void F(Second s)`, `Take t = F;` is QNT003 on `F`. The message for
a method group is `Delegate argument has quantity {0}, but method parameter '{1}' requires {2}`.

For a collection argument, the analyzer compares element quantities. If you give a `Pascal[]` to a `Metre[]` or
`ReadOnlySpan<Metre>` parameter, the message is
`Argument has quantity 'elements of length^-1 mass^1 time^-2' (Pascal), but parameter 'values'
requires 'elements of length' (Metre)`, and then the factor sentence. A `float[]` argument gives no diagnostic.

For `out`, the caller's variable must accept the parameter's quantity, so `Read(out p)` with `Pascal p` and an
`out Kelvin` parameter is an error. The message gives the argument first. The analyzer compares each position of a
tuple or collection, so `out (Second, Second) p` is an error for an `out (Metre, Second)` parameter. The analyzer
examines a `ref` argument in the two directions. A discard always agrees.

A member of a C# 14 extension block compares its receiver with the parameter of the block. With `extension(Metre x)`,
the call `time.Plus(length)` is QNT003, and the message gives `time` as the argument for the parameter `x`.

`Abs`, `Clamp`, `Max`, `MaxMagnitude`, `Min`, and `MinMagnitude` on `Math` and `MathF` must have arguments that agree.
The first known argument sets the quantity that the other arguments must have:

```csharp
Math.Max(pressure, temperature);
// error QNT003: Argument has quantity 'temperature' (Kelvin), but parameter 'val2' requires
// 'length^-1 mass^1 time^-2' (Pascal)
```

Generated conversions also have quantities, so `UnitConversions.ToCelsius(pressure)` gives the same error.

The same rule is applicable to vector helpers such as `Vector.Min`, `Vector.ConditionalSelect`, and `Vector.LessThan`.
The [helper table](how-it-works.md#vector-helper-methods) shows them. For `FusedMultiplyAdd(a, b, c)`, the addend `c`
must agree with the product $[a][b]$.

## QNT004

`Returned expression has quantity {0}, but the method returns {1}`

QNT004 is QNT002 for the value that a method returns. The analyzer reports it on a `return` statement or an expression
body. It compares these with the declared return quantity, with these rules:

- The analyzer compares a property getter with the property.
- It compares an async method with the `T` of `Task<T>`.
- For a local function or a lambda with a declared return quantity, it uses that quantity and not the quantity of the
  outer method.
- For a lambda that converts to a delegate that you declare with an alias return, as in `delegate Metre Measure();`, it
  uses that return.
- For a lambda that converts to a generic delegate, it uses the alias that the type argument writes, as in
  `Func<Kelvin> f = () => pressure;`.
- For a lambda that you give to a source method, it uses the parameter type, so `Run(() => time)` is an error for
  `void Run(Func<Metre> f)`.
- It examines the body of a conversion operator as a method body.

A method group has no returned expression. Thus, when the return quantity of a method group does not agree with the
delegate return, the diagnostic goes on the method group. With `delegate Metre Measure();` and `Second GetTime()`,
`Measure m = GetTime;` is QNT004. The message is `Method returns {0}, but the delegate returns {1}`. For a generic
method group such as `Func<Metre> f = Gen<Second>;` or `gs.Get` for a `G<Second> gs`, the analyzer uses the aliases
written in the source. For a collection expression in a `return`, the diagnostic goes on the element.

Newton's second law gives $[F] = M\,L\,T^{-2}$. In this formula, one factor of time is missing:

```csharp
internal static Newton Force(Kilogram mass, Metre distance, Second time) => mass * distance / time;
```

```text
error QNT004: Returned expression has quantity 'length^1 mass^1 time^-1', but the method returns 'length^1 mass^1 time^-2' (Newton). The value has an extra factor of 'time'.
```

The sentence gives the missing divisor, so divide by `time * time` to correct the formula.

A method that returns a plain `float` cannot return a quantity, because of the rule that is also applicable to
`float x = pressure;`:

```csharp
internal static float Raw(Pascal pressure) => pressure;
// error QNT004: Returned expression has quantity 'length^-1 mass^1 time^-2' (Pascal), but the method returns 'unannotated scalar'
```

A method declared to return `Kelvin` can return a raw `float`. The code fix changes the return type to an alias that
agrees with the value.

To change a plain number, such as `Math.Exp(logN)`, back into a quantity, multiply it by a unit constant:
`Math.Exp(logN) * Units.Mole`. Refer to [Unit constants](catalog.md#unit-constants).

## QNT005

`Class '{0}' marked [UnitConversions] must be a static partial, non-generic, top-level class`

The generator reports QNT005 at the class name when a `[UnitConversions]` class cannot get conversions, and it ignores
that class. The check runs only when the catalog has a minimum of one quantity.

```csharp
[Magnitudo.UnitConversions]
public static class Temperatures { }
// error QNT005: Class 'Temperatures' marked [UnitConversions] must be a static partial, non-generic, top-level class
```

Add `partial`, or else the generator cannot add the methods:

```csharp
[Magnitudo.UnitConversions]
public static partial class Temperatures { }
```

For a generic class, remove the type parameters. For a nested class, move it to the top level.

## QNT006

`Argument of '{0}' has quantity {1}, but it must be dimensionless`

QNT006 is the unit check for functions that are correct only for a number without a unit. The analyzer reports it on
an argument of an exponential, logarithmic, trigonometric, or hyperbolic function.

The functions are `Exp`, `Log`,
`Sin`, `Cos`, `Tan`, `Asin`, `Acos`, `Atan`, `Sinh`, `Cosh`, `Tanh`, `Asinh`, `Acosh`, `Atanh`, and their variants.
These functions are on `Math`, `MathF`, `float`, and `double`. Examples of the variants are `Exp2`, `ExpM1`, `Log10`,
`LogP1`, `SinPi`, and `SinCos`. The analyzer examines all arguments. This includes the base in `Math.Log(a, newBase)`.
Literal and unknown arguments give no diagnostic.

The analyzer examines `Pow` in two conditions. With a variable exponent, the base and the exponent must be
dimensionless. With a constant exponent that is not a fraction with a denominator of 12 or less, such as `0.37`, the
base must be dimensionless. The analyzer then reports the base. A literal, unknown, or dimensionless base gives no
diagnostic. A fraction such as `1.5` gives no diagnostic for all bases, because the analyzer has a dimension rule for
it.

A power such as `0.37` of a base with a dimension has no unit. Empirical correlations do not show this,
because their constants contain the unit. First, divide the base by a reference value:

```csharp
MathF.Pow(pressure / referencePressure, 0.37f)
```

For `Lerp(a, b, t)`, QNT006 examines only `t`. QNT006 does not examine `Atan2`. For `Atan2`, [QNT003](#qnt003) makes
sure that its two arguments agree.

These functions are power series, so they add terms of all powers of the argument. Terms of different powers have
different units, so the sum is correct only when the argument has no dimension. For an Arrhenius factor, the argument
must be the activation energy divided by the thermal energy:

```csharp
internal static Ratio Arrhenius(Pascal activation, PascalPerMoleKelvin gasConstant, Kelvin t, Mole n) =>
    MathF.Exp(-activation / (gasConstant * t));
```

```text
error QNT006: Argument of 'MathF.Exp' has quantity 'amount^-1', but it must be dimensionless
```

The amount of substance is missing from the denominator, so divide by `gasConstant * t * n` to correct it.

To calculate a log or a variable power of a quantity on purpose, first divide the quantity by a unit constant, as in
`Math.Log(pressure / Units.Pascal)`. The value of the constant is 1, so the value does not change. Refer to
[Take logs and variable powers of a value in a unit](gotchas.md#take-logs-and-variable-powers-of-a-value-in-a-unit).

The result of these functions is dimensionless, so `Metre m = MathF.Exp(raw);` is
[QNT002](diagnostics.md#qnt002).

## QNT007

`Operator '{0}' combines {1} with an unannotated value, so the result is not checked`

You can think of QNT007 as an audit that shows where the analyzer stops its checks. Its default setting is off. An
unannotated value is unknown, and an unknown value does not cause an error in an expression. The result of
`length + raw` is unknown, so the analyzer also does no checks on the code that uses this result. QNT007 shows those
positions.

The analyzer reports at the unknown operand when the other operand is known. A literal or a compile-time constant is
not unknown, because it gets the other operand's quantity. Two unknown operands give no diagnostic.

```csharp
Metre Shift(Metre length, float raw) => length + raw;
// warning QNT007: Operator '+' combines 'length' (Metre) with an unannotated value, so the result is not checked
```

The rule is applicable to these constructs:

- The operators `+`, `-`, `%`, `*`, `/`, `==`, `!=`, `<`, `<=`, `>`, and `>=`. The rule is not applicable to string
  concatenation.
- The compound assignments `+=`, `-=`, `%=`, `*=`, and `/=` with a known target.
- `Max`, `Min`, `Clamp`, `Hypot`, `IEEERemainder`, `Atan2`, `Lerp` endpoints, and scalar `FusedMultiplyAdd`.
- The vector helpers that must have operands that agree, such as `Vector.Min`, `Vector.Multiply`, and
  `Vector.LessThan`.

To correct the code, give the unknown value a quantity. Declare a typed local, such as `Metre shift = raw;`, or
annotate the source. A `Vector<float> half` local becomes `Vector<Ratio> half`.

Use QNT007 for an audit of code, not as a rule that is always on. Raw values are usual at the boundaries of a program,
so a project that starts to use quantities step by step gets many warnings. Enable the rule for an audit. Then disable
it:

```ini
[*.cs]
dotnet_diagnostic.QNT007.severity = warning
```

## QNT008

`Cannot cast {0} to {1}`

You can think of a cast to a catalog alias as a message to the analyzer: "trust me, this is that quantity". The
analyzer accepts the claim for an unknown value, a literal, or a known value with the same dimension and a compatible
kind. It reports a known value that is different. The two dimensions can have one or more of the same base dimensions.
Then the last sentence of the message is the same factor sentence as for QNT002.

```csharp
Kelvin t = (Kelvin)pressure;
// error QNT008: Cannot cast 'length^-1 mass^1 time^-2' (Pascal) to 'temperature' (Kelvin)
```

The cast gives the alias's quantity to the expression also after the error, so one mistake gives only one diagnostic.
These casts give no diagnostic: `(Kelvin)raw`, `(Kelvin)293f`, `(Kelvin?)raw`, and `(Kelvin)temperature`. A cast can
also attach a kind to a value without a kind, as in `(NewtonMetre)(force * distance)`. A cast to an alias with a kind,
from a value with a different kind, such as `(NewtonMetre)energy`, is QNT008.

A cast to a vector of an alias, such as `(Vector<Pascal>)v`, is a claim about the lane quantity. A known lane quantity
that is different is QNT008.

A cast to a pointer type compares the pointee. `(Second*)lengths` for a `Metre*` is QNT008. `(Metre*)(void*)times` for
a `Second*` is also QNT008, because the cast keeps the pointee of its operand. A `void*` local that contains the pointer
has no pointee, so `void* v = times; var p = (Metre*)v;` gives no diagnostic. A cast to a plain `float*` also gives no
diagnostic. An integer removes the pointee in the same way, so `(Metre*)(nint)times` and `(Metre*)(long)times` give no
diagnostic.

A cast through a user-defined conversion operator compares the cast target with the operator's return quantity, and
the operand is not part of that check. `(Second)span` is QNT008 when the operator returns `Metre`. The cast target is
the claim for the expression, so `Second t = (Second)span;` gives only QNT008.

QNT008 is applicable only to a cast to an alias. A cast to `float` or `double` keeps the quantity, so
`float x = (float)pressure;` is [QNT002](#qnt002). The analyzer does not examine the `as` operator and pattern casts.

To correct the error, correct the value, or convert it with a catalog conversion. Do not use a cast to change the
unit, because a cast changes the label and does not change the number.

## QNT009

`'{0}' has quantity {1} from an alias, which other assemblies cannot see. Add {2}.`

An alias erases to its primitive type in the compiled assembly. Code that refers to the library gets `float`, so the
analyzer cannot examine calls into the library. The attribute keeps the quantity in metadata, so the rule reports a
declaration that other assemblies can use and that has no attribute. This is a public or protected member, a protected
internal member, or a member of a public type. The rule is not applicable to a `private protected` member.

```csharp
public static void Set(Pascal pressure) { }
// warning QNT009: 'pressure' has quantity 'length^-1 mass^1 time^-2' (Pascal) from an alias, which other assemblies
// cannot see. Add [Quantity("pressure")].
```

A method that returns `Task<Alias>` or `ValueTask<Alias>` must also have `[return: Quantity("id")]`. The attribute
gives the quantity of the awaited value. This is the same quantity that the analyzer reads for `await` in the library.

The rule is applicable to fields, properties, indexers, method return types, and the parameters of methods,
constructors, indexers, and delegates. It is also applicable to the return type of a delegate and the return and
parameter of a public conversion operator.

The diagnostic goes on the type in the declaration. A scalar alias, `Alias?`, and a lane vector such as
`Vector<Pascal>` must have `[Quantity]`. A collection of aliases, such as `Metre[]` or `List<Metre>`, must have
`[ElementQuantity]`. A method return gets `[return: Quantity("pressure")]`. The rule does not report a generic type
without elements, such as `Func<Metre>` or `Lazy<Metre>`, because no attribute can give its type argument a quantity.

To correct it, add the attribute that the message gives. The code fix does this.

```csharp
public static void Set([Quantity("pressure")] Pascal pressure) { }
```

A positional record parameter also declares a property. C# puts an unqualified attribute only on the parameter, so
the generated property stays a plain `float` for other assemblies. The property must have its own
`[property: Quantity("id")]`. The rule reports one QNT009 on the parameter type until the two attributes are on the
parameter.

```csharp
public sealed record Op(Kelvin Temperature);
// warning QNT009: 'Temperature' has quantity 'temperature' (Kelvin) from an alias, which other assemblies cannot
// see. Add [Quantity("temperature")] and [property: Quantity("temperature")].

public sealed record Op([Quantity("temperature")] [property: Quantity("temperature")] Kelvin Temperature);
```

If the record body declares the property, it is a usual property. It has its own `[Quantity]`, and for the parameter,
only the parameter attribute is necessary.

The rule ignores overrides and explicit interface implementations, because the base declaration has the contract. It
ignores generated code. It does not examine events. The diagnostic has the properties `Attribute`, `QuantityId`, and
`Target` (`return`, `parameter`, or `member`) for the code fix. A record parameter adds `RecordProperty` (`true` when
the property attribute is missing) and `ParameterMissing` (`true` when the parameter attribute is missing).

An application that no other assembly refers to has no consumers, so disable the rule for it with
`dotnet_diagnostic.QNT009.severity = none` in `.editorconfig`.

## QNT010

`'{0}' has quantity {1}, but '{2}' declares {3}`

A member without a quantity gets the quantity of the member that it overrides or implements. A member that declares
its own quantity must agree with that base member in dimension and kind. Or else, code that calls the base member and
code that calls the override get different quantities for the same value.

```csharp
class Base { public virtual Metre Size() => 1f; }
class Derived : Base { public override Second Size() => 1f; }
// warning QNT010: 'Derived.Size' has quantity 'time' (Second), but 'Base.Size' declares 'length' (Metre)
```

The rule is applicable to properties, indexers, method returns, parameters, and element quantities. The analyzer
compares each position of the written type, including tuple elements and the type arguments of a generic base. In
`class D : B<Metre>`, an override of `T Get()` that returns `Second` gets QNT010. The diagnostic goes on the type of
the member or parameter. A member that does not agree with more than one base member gets one diagnostic for each base
member. To correct it, change the quantity of the member or of the base member.

If a member has no quantity of its own and implements interfaces with different quantities, it gets the first
quantity, and the analyzer reports nothing. Refer to
[Quantities from several interfaces](missing.md#quantities-from-several-interfaces).

## Code fixes

`Magnitudo.Analyzers` contains a code fix assembly together with the analyzer. The code fixes are in a different
assembly because an analyzer assembly must not refer to the Roslyn workspace libraries. Each code fix has a Fix All
action for a document, a project, or a solution.

| Diagnostic        | Fix                                                                                                                                           |
|-------------------|-----------------------------------------------------------------------------------------------------------------------------------------------|
| [QNT002](#qnt002) | Changes the declared type of a local, field, or property to an alias that agrees with the value.                                              |
| [QNT003](#qnt003) | Casts an unannotated argument to an alias that agrees with the parameter.                                                                     |
| [QNT004](#qnt004) | Changes the return type of the method, local function, property, or indexer to an alias that agrees with the value.                           |
| [QNT009](#qnt009) | Adds `[Quantity("id")]`, `[ElementQuantity("id")]`, or `[return: Quantity("id")]`. A record parameter also gets `[property: Quantity("id")]`. |

A code fix gives one action for each alias that agrees and that has the same storage type as the code that it
changes. A `float` value gets `Kelvin` and a `double` value gets `Kelvin64`, because the other alias changes the value
type. The QNT002 code fix keeps a `?` on a nullable type and the trivia around the type. For an assignment
`x = value;`, it changes the declaration of `x` when `x` is a local in the same document.

A code fix gives no action in these conditions, because it cannot know the correct change:

- No alias agrees with the value.
- The mismatch is between collections, or between two known quantities in an argument (QNT003).
- The declaration is `var`, declares more than one variable with one type, or has a generic, array, or `ref` type.
- The method is `async`, or the return is in a lambda.
- The QNT003 argument has `in` or `ref`, because C# cannot give a cast as a reference argument.

The QNT003 code fix adds parentheses when the argument is not a primary expression, as in `(Kelvin)(a + b)`. The QNT009
code fix adds a new attribute list and does not put the attribute into an attribute list that the code has. It writes
`Quantity` when the file has `using Magnitudo;`. If the file does not have this directive, it writes
`Magnitudo.Quantity`. It does not add a using directive.

Two attributes on a record parameter make the line long. Thus, the QNT009 code fix can put each parameter of the
positional record on its own line. It does this when the list has two or more parameters and the changed line is wider
than 120 columns. The new lines are one level deeper than the declaration.

The code fix keeps the line endings and tabs of the document. A
list that is on more than one line keeps its layout.

Fix All first adds all attributes of a document. Then it changes the layout of each list one time, so the code fixes
for different parameters of one record agree.

The analyzer gives the aliases to the code fix as diagnostic properties. QNT002 and QNT004 have `ValueAliases`. QNT003
has `ParameterAliases` when the argument is unannotated. QNT002 and QNT004 have `Collection` for a collection mismatch.

## Severity and suppression

These are usual Roslyn diagnostics, and Magnitudo adds no controls of its own. Use `.editorconfig` to change a
rule's severity for a project or folder:

```ini
[*.cs]
dotnet_diagnostic.QNT003.severity = warning
dotnet_diagnostic.QNT001.severity = none
```

Use a pragma for one statement:

```csharp
#pragma warning disable QNT001
return pressure + temperature;
#pragma warning restore QNT001
```

Where you suppress a rule, you get no diagnostics from that rule. If you suppress a rule in many positions, the cause is
usually a missing catalog quantity or a missing annotation.
