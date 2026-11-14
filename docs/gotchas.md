# Gotchas

These behaviors are by design, but they surprise people. For constructs the analyzer skips entirely, see
[What the analyzer does not check](missing.md).

## Same dimension, different meaning

The analyzer compares exponent vectors only. Torque and energy are both $M\,L^2\,T^{-2}$. Frequency and radioactivity
are both $T^{-1}$. Without help, `Joule e = someTorque;` has no diagnostic.

Add `kind=` to the catalog lines to separate them. Two quantities with different kinds are incompatible. See
[Kinds and absolute quantities](catalog.md#kinds-and-absolute-quantities).

## Messages show both exponents and alias names

The analyzer compares dimensions, so a message prints the exponent vector it computed. It then lists the catalog aliases
with that dimension and kind. `Pascal` appears as `'length^-1 mass^1 time^-2' (Pascal)`. Base names are sorted
alphabetically. The `^1` is omitted only for a single base dimension, so `temperature` has none but `length^1 time^-1`
does.

A computed quantity can match no alias, such as `length^1 time^1`. The message then shows the vector alone. Aliases
that share a dimension are all listed, up to three, so `Kelvin` appears as `(Kelvin, Kelvin64)`. A kind decides the
match, so a torque lists `NewtonMetre` and not `Joule`.

For two known quantities of different dimensions that share a base dimension, a second sentence names the factor
between them. In `Pascal p = force;` it says `The value has an extra factor of 'length^2'`. A negative exponent is a
factor the value lacks. Unrelated quantities, such as time and length, get no sentence, because a factor between them
does not help. If a printed vector looks wrong, work it out by hand.
$[\text{Pascal}] = M\,L^{-1}\,T^{-2}$ prints as `length^-1 mass^1 time^-2`.

## A wrong formula fails at the declaration

Multiplication and division never fail on their own. `d * d` is a valid `length^2`. The error appears where the result
meets a typed target, which can be some distance from the real mistake. Read the computed exponents in the message
and compare them term by term with the formula.

## Raw values assign freely but do not pass

`Kelvin t = raw;` is accepted. `SetTarget(raw)` with a `Kelvin` parameter is [QNT003](diagnostics.md#qnt003). The
assignment states the unit on purpose. The call site more likely forgot an annotation. To pass a raw value, cast it to
the alias: `SetTarget((Kelvin)raw)`. The cast is the claim. Casting a value that already has a quantity, such as
`(Kelvin)pressure`, is [QNT008](diagnostics.md#qnt008).

## Take logs and variable powers of a value in a unit

`Math.Log(pressure)` reports [QNT006](diagnostics.md#qnt006), because a logarithm needs a number. The number that
makes sense is the pressure in a chosen unit, ln(p / 1 Pa). A unit constant writes that unit in the code:

```csharp
Scalar64 logP = Math.Log(pressure / Units.Pascal);
```

The same holds for a rate law with a variable order. The concentration is divided by its unit before `Pow`:

```csharp
Math.Pow(concentration / Units.MolePerCubicMetre, order)
```

Going back works the same way. `Math.Exp(...)` is a plain number, so multiply it by the unit to rebuild the quantity
and avoid [QNT004](diagnostics.md#qnt004):

```csharp
Mole64 n = Math.Exp(logN) * Units.Mole;
```

A `#pragma` also silences the rule, but it hides which unit the number is in. The constant states the unit in the
expression. Changing the unit later becomes a visible edit. The constants live in the nested `Units` class of the
conversion host. See [Unit constants](catalog.md#unit-constants).

The constant is exactly 1. Multiplying or dividing by 1 is exact in IEEE 754, so the result is bit-identical to the
unannotated code. Deterministic golden tests keep passing.

## Conversions are affine

`FromCelsius(a) - FromCelsius(b)` is a difference in kelvin, which is correct. `FromCelsius(a) + FromCelsius(b)` adds
two absolute temperatures, which has no physical meaning. The analyzer reports it only when the catalog line has the
`affine` option. Without the option, convert at the edges and do arithmetic on canonical values.

With `affine`, the mean `(a + b) / 2f` of two absolute temperatures is also QNT001. Write `a + (b - a) / 2f`.
See [Kinds and absolute quantities](catalog.md#kinds-and-absolute-quantities).

## One catalog error causes many C# errors

A skipped catalog line removes its alias. Every use of that alias then fails as an undefined type. Fix the
[QNT000](diagnostics.md#qnt000) first. The rest usually disappear.

## Aliases do not cross assemblies

A `Pascal` parameter in a library is a plain `float` to its callers. The calling project's analyzer sees an
unannotated parameter, which accepts anything. An alias-typed field fails the other way. Assigning a `Pascal` to a
library's `Kelvin` field reports [QNT002](diagnostics.md#qnt002) against `unannotated scalar`.

Public API therefore needs `[Quantity]` or `[ElementQuantity]`. The analyzer reports public and protected
declarations that use an alias without one. That warning is [QNT009](diagnostics.md#qnt009), and its message names the
attribute to add. A positional record needs two attributes per parameter, `[Quantity("id")]` and `[property: Quantity("id")]`, because
the generated property does not inherit the parameter attribute. An application that no other assembly references can
turn the rule off.

## A hoisted vector constant is not a literal

`new Vector<float>(0.5f)` is a literal, but a local that holds it is not:

```csharp
Vector<float> half = new Vector<float>(0.5f);
Vector<Pascal> mean = half * (a + b);   // half is unknown, so the product is unknown and unchecked
```

The assignment to `mean` passes because an unknown value can claim a unit. The analyzer has stopped checking that
expression without a message. The off-by-default rule [QNT007](diagnostics.md#qnt007) reports `half` here. Declare the factor with a dimensionless alias, `Vector<Ratio> half`, or write the
broadcast inline. A hoisted `Vector<float> zero` does no harm in comparisons and in `ConditionalSelect`, because those
take their quantity from the other operand.

## Shared scratch buffers reject quantity vectors

A store into a plain `float[]` or `Span<float>` is [QNT002](diagnostics.md#qnt002), as `raw[i] = pressure` is. Vector
kernels often spill several quantities through one scratch span. Give each quantity its own typed span, such as
`Span<Pascal>`, or suppress QNT002 around the spill.

## `Widen` checks both halves

`Vector.Widen(p, out low, out high)` assigns the lanes of `p` to `low` and `high`. Both must accept the quantity of
`p`, so `out Vector<Pascal64> low` passes and `out Vector<double> low` is QNT002. Narrowing goes through
`Vector.Narrow`, which keeps the quantity.

## Downgraded rules fail again under `-warnaserror`

Setting a rule to `warning` in `.editorconfig` does not help a build that uses `-warnaserror`. Set it to `none` or
`suggestion` instead. Better still, fix the code.
