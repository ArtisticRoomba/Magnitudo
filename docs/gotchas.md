# Gotchas

Magnitudo has these behaviors on purpose, but users frequently do not know about them. The analyzer ignores some
constructs fully, and [What the analyzer does not check](missing.md) shows them.

## Same dimension, different meaning

The analyzer compares only exponent vectors, so for the analyzer, two quantities with the same vector are the same.
Torque and energy have the same dimension, $M\,L^2\,T^{-2}$. Frequency and radioactivity have the same dimension,
$T^{-1}$. Without a kind, `Joule e = someTorque;` has no diagnostic.

To make a difference between them, add `kind=` to the catalog lines, because two quantities with different kinds are
not compatible. Refer to [Kinds and absolute quantities](catalog.md#kinds-and-absolute-quantities).

## Messages show both exponents and alias names

The analyzer compares dimensions, so a message shows the exponent vector that it calculated. It then gives the catalog
aliases with that dimension and kind. `Pascal` shows as `'length^-1 mass^1 time^-2' (Pascal)`. The base names are in
alphabetical order. The message does not show `^1` when there is only one base dimension, so `temperature` has no
`^1`, but `length^1 time^-1` has it.

A calculated quantity, such as `length^1 time^1`, can agree with no alias, and the message then shows only the vector.
When more than one alias has that dimension, the message shows all of them, to a maximum of three, so `Kelvin` shows as
`(Kelvin, Kelvin64)`. The kind must also agree, so for a torque the message shows `NewtonMetre` and not `Joule`.

Two known quantities can have different dimensions and also have one or more of the same base dimensions. The message
then adds a second sentence that gives the factor between them. For `Pascal p = force;`, the sentence is
`The value has an extra factor of 'length^2'`. A negative exponent is a factor that is missing from the value.
Quantities that are not related, such as time and length, get no sentence, because a factor between them does not help.

If a vector in a message does not look correct, calculate it on paper.
$[\text{Pascal}] = M\,L^{-1}\,T^{-2}$ shows as `length^-1 mass^1 time^-2`.

## A wrong formula fails at the declaration

A multiplication or a division does not cause an error, because `d * d` is a correct `length^2`. The error shows
where the result goes into a typed target, and this position can be far from the incorrect term. To find the error, read
the calculated exponents in the message and compare them with the formula, one term at a time.

## Raw values assign freely but do not pass

The analyzer accepts `Kelvin t = raw;`, but `SetTarget(raw)` with a `Kelvin` parameter is
[QNT003](diagnostics.md#qnt003). An assignment gives the unit on purpose. At a call site, the cause is more frequently
a missing annotation. To give a raw value as an argument, cast it to the alias: `SetTarget((Kelvin)raw)`. The cast is
the claim, so the unit is your decision. A cast of a value that has a different quantity, such as `(Kelvin)pressure`, is
[QNT008](diagnostics.md#qnt008).

## Take logs and variable powers of a value in a unit

`Math.Log(pressure)` is [QNT006](diagnostics.md#qnt006), because a logarithm must have a plain number. The number
that has a meaning is the pressure in a unit that you select, ln(p / 1 Pa). A unit constant writes that unit in the
code:

```csharp
Scalar64 logP = Math.Log(pressure / Units.Pascal);
```

A rate law with a variable order uses the same procedure. Before `Pow`, divide the concentration by its unit:

```csharp
Math.Pow(concentration / Units.MolePerCubicMetre, order)
```

The opposite direction uses the same procedure. `Math.Exp(...)` is a plain number, so multiply it by the unit to get
the quantity back. Without the unit, you get [QNT004](diagnostics.md#qnt004):

```csharp
Mole64 n = Math.Exp(logN) * Units.Mole;
```

A `#pragma` also suppresses the rule, but then the code does not show the unit of the number. The constant gives the
unit in the expression, so a later change to the unit is a change that you can see in the code. The constants are in
the nested `Units` class of the conversion host. Refer to [Unit constants](catalog.md#unit-constants).

The value of the constant is 1. In IEEE 754, a multiplication or a division by 1 gives an accurate result. Thus, the
result is bit-identical to the unannotated code, and deterministic golden tests stay correct.

## Conversions are affine

`FromCelsius(a) - FromCelsius(b)` is a difference in kelvin, which is correct. `FromCelsius(a) + FromCelsius(b)` adds
two absolute temperatures, which has no physical meaning. The analyzer reports the sum only when the catalog line has
the `affine` option. Without the option, you must convert at the boundaries and do arithmetic on canonical values.

With `affine`, the mean `(a + b) / 2f` of two absolute temperatures is also QNT001. The correct expression is
`a + (b - a) / 2f`. Refer to [Kinds and absolute quantities](catalog.md#kinds-and-absolute-quantities).

## One catalog error causes many C# errors

An ignored catalog line removes its alias, so each position that uses that alias causes an error for an undefined type.
Correct the [QNT000](diagnostics.md#qnt000) error first, because then the other errors usually stop.

## Aliases do not cross assemblies

You can think of an alias as a name that is only in the project that declares it. For its callers, a `Pascal`
parameter in a library is a plain `float`. The analyzer of the calling project gets an unannotated parameter, which
accepts all values. A field with an alias type causes the opposite problem. If you assign a `Pascal` to a `Kelvin`
field of a library, the result is [QNT002](diagnostics.md#qnt002) with `unannotated scalar`.

Thus, public API must have `[Quantity]` or `[ElementQuantity]`, or else callers get no checks. The analyzer reports
public and protected declarations that use an alias without one of these attributes. That warning is
[QNT009](diagnostics.md#qnt009), and its message gives the attribute to add. A positional record must have two
attributes for each parameter, `[Quantity("id")]` and `[property: Quantity("id")]`, because the generated property
does not get the parameter attribute. An application that no other assembly refers to can disable the rule.

## A hoisted vector constant is not a literal

`new Vector<float>(0.5f)` is a literal, but a local that contains it is not:

```csharp
Vector<float> half = new Vector<float>(0.5f);
Vector<Pascal> mean = half * (a + b);   // half is unknown, so the product is unknown and unchecked
```

The assignment to `mean` gives no diagnostic, because the analyzer accepts an unknown value as a claim for the unit.
The analyzer does no checks on that expression and does not tell you. The rule [QNT007](diagnostics.md#qnt007), which is
off in the default setting, reports `half` here. Declare the factor with a dimensionless alias, `Vector<Ratio> half`, or
write the broadcast inline. A `Vector<float> zero` local causes no problems in comparisons and in `ConditionalSelect`,
because those get their quantity from the other operand.

## Shared scratch buffers reject quantity vectors

A store into a plain `float[]` or `Span<float>` is [QNT002](diagnostics.md#qnt002), as `raw[i] = pressure` is. Vector
kernels frequently write more than one quantity to one scratch span, and that causes the same error. Give each quantity
its own typed span, such as `Span<Pascal>`. Or suppress QNT002 around these writes.

## `Widen` checks both halves

`Vector.Widen(p, out low, out high)` assigns the lanes of `p` to `low` and `high`, so the two must accept the quantity
of `p`. Thus, `out Vector<Pascal64> low` gives no diagnostic and `out Vector<double> low` is QNT002. `Vector.Narrow`
does the narrowing, and it keeps the quantity.

## Downgraded rules fail again under `-warnaserror`

If you set a rule to `warning` in `.editorconfig`, this does not help a build that uses `-warnaserror`. The warning
causes a build failure again. Set the rule to `none` or `suggestion` as an alternative. Or, better, correct the code.
