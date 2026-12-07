<!--
Add an entry under "## Master" in the same pull request as the change.
`python3 eng/version.py set|bump|promote` moves the Master entries into a new version section.
Do not edit released sections by hand pretty please.
-->

## Master

### Breaking changes

*None yet*

### New features

*None yet*

### Bugfixes

*None yet*

### Other

*None yet*

### Internal

*None yet*

## 0.5.0-beta.2

### Internal

- The code fix tests now pass on a Windows checkout with CRLF line endings.

## 0.5.0-beta.1

### Breaking changes

- The default `UnitConversions` class now exists for every catalog, including catalogs without conversion lines. A
  project that grants `InternalsVisibleTo` to another catalog project can hit CS0436. Mark a class `[UnitConversions]`
  to avoid it.
- Implementations and overrides now inherit quantities. An implementation that returns or passes a value of the wrong
  quantity now reports QNT002, QNT003, or QNT004.
- QNT009 is a new warning for public API that uses an alias without `[Quantity]` or `[ElementQuantity]`. A project that
  builds with `-warnaserror` fails until it adds the attributes.
- QNT010 is a new warning for a member whose quantity conflicts with its base member. A project that builds with
  `-warnaserror` fails until it fixes the declaration.
- QNT010 now compares every position of the written type and substitutes the type arguments of generic bases. An
  override of `T Get()` in `class D : B<Metre>` that returns `Second` now reports, and so does a `(Metre, Second)`
  override of a `(Metre, Metre)` member.
- A transcendental function such as `Exp`, `Log`, or `Sin` now needs a dimensionless argument and gives a dimensionless
  result. `MathF.Sin(length)` reports QNT006, and `Kelvin t = MathF.Exp(raw);` reports QNT002. Both compiled before.
- `Pow` with a variable exponent now reports QNT006 for a base or exponent with a dimension. `MathF.Pow(length, n)`
  compiled before. A constant exponent that is not a fraction, such as `MathF.Pow(pressure, 0.37f)`, reports QNT006 on a
  base with a dimension. Divide the base by a reference value first.
- `Math.Pow` and `Math.Cbrt` of a quantity now have a quantity. Assigning the result to a target of another dimension
  reports QNT002.
- A conditional or coalesce with branches of different known dimensions now reports QNT001.
  `Metre m = flag ? length : time;` compiled before.
- A switch expression with array, collection, tuple, or anonymous object arms of different quantities now reports
  QNT001. `Metre[] b = raw switch { 1f => ls, _ => ts };` compiled before.
- A lambda or method group next to a typed delegate in a conditional is checked against that delegate. For a
  `Func<Metre> fl`, `var c = flag ? fl : () => time;` compiled before and now reports QNT004.
- Anonymous objects now compare their members by name. This covers a conditional, a coalesce, an implicit array,
  `Task.WhenAll`, and a write to a variable, an element, or a tuple position.
  `flag ? new { V = length } : new { V = time }` compiled before and now reports QNT001. After
  `var a = new { V = length };`, `a = new { V = time };` now reports QNT002.
- A nested implicit array and a LINQ join key are now checked. So are an assigned implicit array of anonymous objects
  and a property pattern on an anonymous object. `new[] { new[] { length }, new[] { time } }` and
  `from x in lengths join y in times on x equals y select x` compiled before and now report QNT001. After
  `var a = new[] { new { V = length } };`, `a = new[] { new { V = time } };` now reports QNT002. After
  `var b = new { V = length };`, `Second s = v;` for `b is { V: var v }` reports QNT002.
- `Interlocked.Add(ref count, bytes)` is checked like `count += bytes`. A mismatched quantity reports QNT002, and two
  absolute quantities report QNT001. A plain value passes.
- A selector that is an expression tree is now read. `Second s = rows.AsQueryable().Sum(r => r.X);` compiled before and
  now reports QNT002 when `X` is a `Metre`.
- An implicit array now reports QNT001 for mixed elements when its slot cannot report them. Passing
  `new[] { new[] { length }, new[] { time } }` to a `float[][]` parameter compiled before and now reports.
- A collection expression in an implicit array and a typed range variable in a query are now checked.
  `new[] { new[] { length }, [time] }` and `from x in lengths join Second y in raws on x equals y select x` compiled
  before and now report QNT001. `from Second s in raws select s` now has `Second` elements, like
  `raws.Cast<Second>()`.
- A collection expression next to a `List<Metre>` or another collection in an implicit array is now checked.
  `new[] { list, [time] }` and `new[] { new[] { length }, [length, .. times] }` compiled before and now report QNT001.
- A collection expression nested two levels deep in an implicit array is now checked.
  `new[] { new[] { new[] { length } }, [[time]] }` compiled before and now reports QNT001.
- Whole arrays and collections are now checked by element quantity. `Metre[] xs = pascals;` compiled before and now
  reports QNT002.
- A cast to a catalog alias is now checked. `(Kelvin)pressure` compiled before and now reports QNT008. A cast to a
  vector of an alias is checked too, so `(Vector<Kelvin>)pressures` reports QNT008 when `pressures` is a
  `Vector<Pascal>`.
- A `var` local now carries the quantity of its initializer. Passing `var r = a / b;` to a parameter with a dimension
  reports QNT003. `var xs = lengths; Second[] s = xs;` and `var t = (distance, time); Second s = t.Item1;` report
  QNT002. All three compiled before.
- A `foreach` loop variable is now checked. `foreach (Metre h in pressures)` and `foreach (float h in heights)` compiled
  before and now report QNT002.
- The values of a `params` argument list are now checked. `Sum(distance, time)` for `params Metre[]` compiled before and
  now reports QNT003, as does an unannotated value such as `Sum(raw)`.
- A `yield return` value is now checked against the element quantity of the iterator and reports QNT004.
- Tuple literals and deconstructions are now checked against written alias types.
  `(Metre d, Second t) = (time, distance);` compiled before and now reports QNT002.
- A whole tuple is now checked element by element. `F(pair)` for `void F((Metre, Second) p)` with a `(Second, Metre)`
  pair compiled before and now reports QNT003 per element. `(Metre, Second) a = b;`, `a = b;`, and `return b;` report
  QNT002 or QNT004 the same way.
- A nested tuple variable in a tuple literal is now checked. `((Metre, Second), Metre) t = (pair, m);` compiled before
  when `pair` was a `(Second, Metre)`, and now reports QNT002.
- A declaration pattern is now checked. `pressure is Metre m` reports QNT002. `x is { Length: Second s }` reports QNT002
  when `Length` is a `Metre`.
- A lambda converted to a delegate with an alias return is now checked. `Measure m = () => time;` for
  `delegate Metre Measure();` compiled before and now reports QNT004, as does `Func<Kelvin> f = () => pressure;`.
- A call through a generic delegate now checks its arguments against the aliases in the written type. `f(time)` for
  `Func<Metre, Second> f` compiled before and now reports QNT003, as does an unannotated argument such as `f(raw)`.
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
- Members of generic types take the alias of the type argument. `Second s = box.Item;` for `Box<Metre> box`,
  `xs.Add(time)` for `List<Metre> xs`, `new List<Metre> { time }`, `new Box<Metre>(time)`, and `Apply<Metre>(time)` now
  report QNT002 or QNT003. A raw `float` passed to such a parameter, as in `xs.Add(raw)`, reports QNT003 like any other
  argument. A `var` loop variable over a dictionary is a `KeyValuePair`, so `kv.Value` has the value quantity.
- Assignments, initializers, arguments, and returns compare every position of the written type. A
  `Func<(Second, Metre)>` assigned to a `Func<(Metre, Second)>`, a `List<Second[]>` assigned to a `List<Metre[]>`, and
  a `Dictionary<Metre, Second>` passed as a `Dictionary<Second, Metre>` now report. An `async` method that returns a
  collection or a tuple is checked against the awaited type. A `yield return` of a length in an `IEnumerable<float>`
  iterator reports QNT004, like `return length;` from a `float` method.
- Collection literals are checked at every level and in every form. `Metre[][] n = [[time]];`, `new[] { time }` aimed
  at a `Metre[]`, `stackalloc Metre[] { time }`, `Metre[,] m = { { time } };`, `yield return [time];`, and the branches
  of `flag ? [time] : [length]` now report on the element. A `var` local from `new[] { length }` holds lengths.
- A method group whose method returns a quantity into a delegate that returns a plain `float` now reports QNT004, as
  `float x = length;` reports QNT002. `Func<float> f = GetLength;` compiled before. A tuple return is compared per
  element.
- A cast to an array, collection, or tuple type checks every position. `(Metre[])seconds` reports QNT008.
- A deconstruction reads the `Deconstruct` method of a type. `var (d, t) = rec;` gives `d` and `t` the quantities of the
  out parameters, and `(Second s, Metre m) = rec;` reports QNT002 for both. A deconstructing `foreach` over a dictionary
  takes the quantities of the value.
- A property pattern on a generic input projects the member, so `box is { Item: Second s }` on a `Box<Metre>` reports
  QNT002. A list pattern takes the element of the collection. A slice such as `.. var rest` is the collection.
- A type pattern such as `x is Second` or `case Second:` reports QNT002 when `x` is a length.
- An untyped lambda parameter takes its quantity from the delegate that receives the lambda. This covers arguments,
  returns, event handlers, conditional branches, and nested lambdas. The return of a lambda in those slots is checked
  too. `var f = (Metre m) => m * 2f;` and `var g = GetLength;` keep their signature, so `f(time)` reports QNT003.
- `??=` is now checked like `=`. `Metre? m = null; m ??= time;` compiled before and now reports QNT002.
- Inside a property accessor, `value` and the C# 14 `field` keyword take the quantity of the property.
  `Second s = value;` in a `Metre` setter and `field = time;` compiled before and now report QNT002.
- A user-defined operator is now a call. Each operand is checked against the parameter, as seen through the generic
  type. `Vec<Metre> + Vec<Second>` for `operator +(Vec<T>, Vec<T>)` compiled before and now reports QNT003 on the right
  operand. A C# 14 `operator +=` checks its value the same way. The result has the quantity of the operator return.
- A tuple comparison now checks each position. `(length, time) == (time, length)` compiled before and now reports
  QNT001 once per mismatched position, on the whole comparison.
- A slice has the shape of its receiver. `Second[] s = lengths[1..3];` and `Span<Second> t = span[1..];` compiled before
  and now report QNT002. An element of an `[InlineArray]` struct has the quantity of its field, so `Second s = buf[0];`
  reports QNT002.
- A member of an anonymous object keeps the quantity of its initializer. `var a = new { D = length }; Second s = a.D;`
  reports QNT002. A `with` expression has the shape of its operand, so `r with { }` on a `Rec<Metre>` keeps its lengths.
- `await` reads the result of any awaitable. `Second s = await t;` reports QNT002 for a `Task<Metre>` variable, a
  `ValueTask<Metre>`, or a custom awaitable.
- The generated `Deconstruct` of a positional record gives each variable the quantity of its property.
  `var (a, b) = rec;` and `rec is (Second x, _)` report QNT002 when the property is a `Metre`.
- An event that declares `add` and `remove` accessors reads its written type. `E += v => { Second s = v; };` for
  `event Action<Metre> E` reports QNT002.
- A generic call that writes no type arguments now infers them from its arguments. `Second s = lengths.First();` and
  `Second[] s = lengths.Select(x => x * 2f).ToArray();` compiled before and now report QNT002. An untyped lambda
  parameter takes the inferred quantity, so `x` in `lengths.Select(x => ...)` and in `from x in lengths select x` is a
  length. `Apply(() => time)` for `T Apply<T>(Func<T> f)` returns a `Second`, so `float f = Apply(() => time);` reports
  QNT002. Arguments that disagree, as in `Pick(length, time)`, give an unknown result. Inferred type arguments do not
  check arguments.
- A member of a C# 14 extension block takes the type parameters of the block from the receiver.
  `Second s = lengths.Head;` for `extension<T>(IEnumerable<T> xs) { public T Head => ...; }` compiled before and now
  reports QNT002.
- A member of a closed generic base takes the alias that the derived type writes in its base list. With
  `class B : A<Metre>`, `Second s = b.V;` and `b.Put(time)` compiled before and now report QNT002 and QNT003. The same
  holds for `class Lengths : List<Metre>`, a record with a generic base, and an interface that extends a generic
  interface. It also holds for reads of the member inside the derived type, and for `foreach` over the subclass.
- An element access into a structured element is now checked. `Second s = jagged[0][1];`, `pairs[0].Item1 = time`, and
  `table[0].Item1` for a `Dictionary<int, (Metre, Second)>` compiled before and now report QNT002. So does an index on a
  call result such as `Array.Empty<Metre>()[0]` or `make()[0]`, and a `^1` index such as `list[^1]`.
- A target-typed `new(...)` of a generic type now checks its arguments. `Box<Metre> b = new(time);` and
  `List<Metre> l = new(seconds);` compiled before and now report QNT003.
- An assignment used as a value has the quantity of its target. `Second s = (length = 5f);` and
  `(length = 5f) + time` compiled before and now report QNT002 and QNT001.
- A `throw` branch of a conditional or coalesce no longer hides the other branch.
  `Second s = flag ? length : throw ...;` and `Second s = maybe ?? throw ...;` compiled before and now report QNT002.
- The members of a nullable value have its quantity. `Second s = maybe.Value;`, `maybe.GetValueOrDefault(time)`,
  `new Nullable<Metre>(time)`, and `maybe is { } m` followed by `Second s = m;` compiled before and now report QNT002 or
  QNT003.
- `default(Second)` has the quantity of its written type. `Metre d = default(Second);` compiled before and now reports
  QNT002. A bare `default` and `default(float)` stay literals.
- A lambda with a default parameter keeps its signature. `var f = (Metre x = 5f) => x; Second s = f();` compiled before
  and now reports QNT002.
- The branches of a conditional or coalesce are compared as a whole. `Metre[] a = flag ? lengths : seconds;` and
  `(Metre, Second) t = flag ? (length, length) : (length, time);` compiled before and now report QNT001, as does
  `lengths ?? seconds`.
- `out`, `ref`, and `params` arguments are checked at every position of a tuple or collection. With
  `void Read(out (Metre, Second) pair)`, `Read(out (Second, Second) p)` compiled before and now reports QNT003. So do
  an `out Metre[]` parameter with a `Second[]` variable and `Pairs((time, time))` for `params (Metre, Second)[]`. A
  `ref (Metre, Second)` parameter also reports a `(float, Second)` variable, because the unit would be lost.
- The receiver of a C# 14 extension block member is checked against the block parameter. With
  `extension(Metre x) { public Metre Plus(Metre y) => x + y; }`, `time.Plus(length)` and `time.Doubled` compiled before
  and now report QNT003 on `time`. A generic block such as `extension<T>(IEnumerable<T> xs)` stays silent.
- A collection expression for a type with an `Add` method or `[CollectionBuilder]` takes its element from that method.
  `Bag b = [time];` for `Add(Metre)` and `Built b = [time];` for `Create(ReadOnlySpan<Metre>)` compiled before and now
  report QNT002. The same holds when the type is an argument.
- `foreach` over a type that has only a `GetEnumerator` pattern gives the loop variable the quantity of `Current`. This
  covers a struct enumerator, a generic enumerator, and an extension `GetEnumerator`. `Second s = x;` in the body of
  `foreach (var x in strip)` and the loop `foreach (Second x in strip)` compiled before and now report QNT002.
- The elements of an implicit array must agree. `var q = new[] { length, time };` compiled before and now reports
  QNT001 with the operator text `new[]`. `new[] { length, 5f }` is a `Metre[]`.
- The LINQ aggregates `Sum`, `Min`, `Max`, and `Average` return the quantity of the sequence.
  `Second s = lengths.Sum();` and `Second s = lengths.Max(x => x * 2f);` compiled before and now report QNT002. `Sum` is
  never absolute, and the others keep the absolute flag. `Count` and `LongCount` stay plain.
- `Interlocked` and `Volatile` check the location. `Interlocked.Exchange(ref length, time)`,
  `Interlocked.CompareExchange(ref length, time, 0f)`, and `Volatile.Write(ref length, time)` compiled before and now
  report QNT003 on `time`. A stored value follows the assignment rule, so a plain `float` passes like in
  `length = raw;`. The comparand of `CompareExchange` follows `==` and reports QNT001.
  `Second s = Volatile.Read(ref length);` reports QNT002.
- `Equals` and `CompareTo` on numbers follow the rule of `==`. `length.Equals(time)`, `length.CompareTo(time)`, and
  `object.Equals(length, time)` compiled before and now report QNT001.
- `Task.WhenAll` keeps the quantity of its tasks. `Second[] s = await Task.WhenAll(one, two);` for two `Task<Metre>`
  values compiled before and now reports QNT002. `Task.WhenAll(length, time)` for a `Task<Metre>` and a `Task<Second>`
  reports QNT001 with the operator text `Task.WhenAll`.
- An anonymous type keeps its member quantities through LINQ.
  `Second s = lengths.Select(x => new { V = x }).First().V;`, the same query written with `select new { ... }`, and
  `new[] { lengths }.SelectMany(row => row).First()` compiled before and now report QNT002.
- A pointer has the quantity of the type it points at. `Second s = *p;` and `*p = time` for a `Metre*` compiled before
  and now report QNT002. A write to a `float*` still reports the lost unit.
- `%` and `%=` now need operands of one quantity, like `-`. `length % time` compiled before and now reports QNT001, and
  `length %= time` reports QNT002. The result has the quantity of the dividend. `Math.IEEERemainder`,
  `MathF.IEEERemainder`, and `float.Ieee754Remainder` check their arguments like `Min` and `Max`.
- `++` and `--` now keep the quantity of the operand. `Second s = length++;` compiled before and now reports QNT002. A
  user-defined `operator ++` or `operator --` gives the declared return of the operator, and `Interlocked.Increment`
  and `Interlocked.Decrement` return the quantity of the location.
- A call through a function pointer is now checked. For a `delegate*<Metre, Second> p`, `p(time)` compiled before and
  now reports QNT003, and `Metre m = p(length);` reports QNT002. Assigning a pointer with another signature reports
  QNT002.
- A cast to a pointer type is now compared by pointee. `(Second*)lengths` for a `Metre*` and `(Metre*)(void*)times`
  for a `Second*` compiled before and now report QNT008. A cast of a stored `void*` local or of an integer, as in
  `(Metre*)(nint)times`, passes.
- A `fixed` statement and a pointer assignment are now checked against the pointee. `fixed (Metre* p = times)` and
  `Metre* p = secondsPointer;` compiled before and now report QNT002.
- A query with several `from` clauses and `SelectMany` with a result selector keep the quantities of their range
  variables. `Metre m = (from x in lengths from y in times select y).First();` compiled before and now reports QNT002.
  `from x in lengths from Second y in raws select y` has `Second` elements.
- A span from `AsSpan` or a slice now keeps its element quantity in a vector load.
  `Vector<Kelvin> v = new Vector<float>(pressures.AsSpan(i));` compiled before and now reports QNT002, and so does
  `new Vector<float>(span[i..])`.

### New features

- QNT009 warns about public and protected fields, properties, indexers, method returns, and parameters that name an
  alias or a lane vector without an attribute. Other assemblies see only the erased primitive type. The message names
  the attribute and the catalog ID to add. Turn the rule off with `.editorconfig` for an application.
- QNT009 also covers a public method that returns `Task<Alias>` or `ValueTask<Alias>` without
  `[return: Quantity("id")]`. It covers a public delegate that returns an alias and a public conversion operator that
  uses an alias.
- A public positional record needs `[property: Quantity("id")]` as well as the parameter attribute. An unqualified
  attribute reaches only the parameter, so other assemblies see a plain `float` on the property.
- A constant of a primitive numeric type, such as `float.NaN`, `float.PositiveInfinity`, or `int.MaxValue`, is a numeric
  literal. `span.Fill(float.NaN)` on a `Span<Density>` no longer reports QNT003.
- QNT010 warns when a member declares a quantity that differs from the member it overrides or implements.
- Quantities are inherited. A property, indexer, method return, or parameter without a quantity takes the quantity of
  the member it overrides or the interface member it implements. This applies to scalar, element, and `Task<T>`
  quantities, and to base members in other assemblies that carry `[Quantity]` or `[ElementQuantity]`.
- `Magnitudo.Analyzers` ships code fixes. QNT002 and QNT004 change the declared type to a matching alias. QNT003 casts
  an unannotated argument to the parameter alias. Both offer only aliases with the same storage type as the code they
  change. QNT009 adds the attribute that the message names. Each fix has a Fix All action.
- The QNT009 code fix puts each parameter of a positional record on its own line when the changed line is wider than
  120 columns. Fix All adds the attributes of a record and reflows its list once. For a record, the fix adds both the
  parameter and the property lists.
- Every conversion host has a nested `Units` class with one constant per numeric quantity, such as `Units.Pascal`.
  The constant is 1 with the quantity attached. Write `Math.Log(pressure / Units.Pascal)` or
  `Math.Exp(logN) * Units.Mole` instead of a `#pragma` for QNT006 and QNT004. The constants are exact, so results are
  bit-identical to unannotated code. A `[UnitConversions]` class receives `Units` without conversion lines.
- A quantity line can derive its dimension from other quantities, as in `pressure | Pascal | float | force / area`.
  The expression supports `*`, `/`, parentheses, and integer powers such as `length^2`. References resolve after the
  parser reads every file, so order does not matter. A derived line does not inherit `kind` or `affine`.
- `Magnitudo.Analyzers` bundles an SI catalog with the base quantities, the named derived units, common compounds, and
  conversions for `Celsius`, `Kilometre`, `Hour`, `Bar`, and others. Set
  `<MagnitudoIncludeSICatalog>true</MagnitudoIncludeSICatalog>` to include it. The default is off.
- A quantity line takes an optional fifth field of options. `kind=name` separates quantities that share a dimension,
  so `Joule e = torque;` reports QNT002. `affine` marks an absolute quantity, so adding two absolute temperatures
  reports QNT001. The options are opt-in, and catalogs without them behave as before. Write the mean of two absolute
  temperatures as `a + (b - a) / 2f`.
- `Max`, `Min`, `Clamp`, `Abs`, and `FusedMultiplyAdd` keep the absolute flag of an `affine` quantity. `Lerp` keeps it
  when both endpoints are absolute. `MathF.Max(a, b) + c` with three absolute temperatures reports QNT001.
  `Lerp(a, b, t) - c` with three absolute temperatures is a relative temperature.
- The vector forms of `Max`, `Min`, `Clamp`, `Abs`, and `ConditionalSelect` keep the absolute flag too. So do the
  vector helpers that return an operand value. These are `Create`, `CreateScalar`, the `Load` forms, `GetElement`,
  `ToScalar`, `WithElement`, `GetLower`, `GetUpper`, `WithLower`, `WithUpper`, and `AsVector`.
  `Vector128.Create(a) + Vector128.Create(b)` with two absolute temperatures reports QNT001.
- A delegate declaration gives a quantity to its return value and parameters. `delegate Metre Scale(Second t);` makes
  `scale(t)` a length and checks the argument against `Second`. `[return: Quantity]` on a delegate works too.
- A lambda converted to a generic delegate is checked against the alias in the written type argument. This covers
  locals, fields, properties, assignments, and source parameters. `f()` has the quantity of the argument.
- A lambda parameter takes the alias of the matching delegate argument, so `Func<Metre, Second> g = m => ...` makes `m`
  a length. A delegate nested in a generic type, such as `Outer<Second>.D<Metre>`, reads the arguments of both type
  names.
- A user-defined `implicit` or `explicit` conversion operator has the quantity of its return type. The operator's
  parameter checks the operand with QNT003. Calls to the operator and to a declared delegate return a quantity, so
  assignments from them can report QNT002.
- A cast through a conversion operator checks the operator's declared return quantity instead of the operand.
  `(Second)span` reports QNT008 when the operator returns `Metre`. An alias cast claims its target, so QNT008 is the
  only report.
- Without an alias cast, such as `Second t = span;`, the expression has the quantity of the operator's return. This
  applies to operators declared in the project and to operators with a quantity attribute. Framework operators, such as
  the conversions of `Half` and `Int128`, keep the quantity of the operand.
- A cast to a catalog alias claims that quantity. `(Kelvin)raw` and `(Kelvin)293f` are known, so
  `SetTarget((Kelvin)raw)` no longer reports QNT003. A cast can attach a kind, as in `(NewtonMetre)(force * distance)`.
  Casting a known value of another quantity or kind reports the new error QNT008. Casts to `float`, `double`, and
  non-alias types stay transparent.
- A `var` local takes the quantity of its initializer, so `var x = pressure;` no longer reports QNT002. Later writes to
  `x` are checked against that quantity. A literal or unknown initializer leaves the local unknown. `out var` takes the
  quantity of the parameter.
- A `var` local also takes the element quantities of its initializer. `var t = (distance, time);` makes `t.Item1` a
  length, and `var (a, b) = t;` makes `a` a length and `b` a time. `var xs = lengths;` has the element quantity of
  `lengths`.
- Messages name the catalog aliases of a quantity, as in `'temperature' (Kelvin, Kelvin64)`. A message lists up to three
  aliases that match the dimension and kind. A quantity with no matching alias prints as before.
- QNT001 to QNT004 and QNT008 add a second sentence when both quantities are known and share a base dimension, such
  as `The value has an extra factor of 'time'.`. Unrelated dimensions, such as time and length, get no sentence.
  QNT001 gives the factor of the right operand.
- QNT007 is a new warning that is off by default. It reports an unannotated operand that meets a known one, such as
  `length + raw`, `length *= raw`, or `Math.Max(length, raw)`. Enable it in `.editorconfig` to audit code.
- Switch expressions have a quantity. It is the common quantity of the arms, and a literal arm adopts it. Two known
  arms of different dimensions report QNT001 once. Arms that throw are skipped.
- QNT006 reports a known argument with a dimension. It applies to `Exp`, `Log`, `Sin`, `Cos`, `Tanh`, and the other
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
  collection, and `foreach (var (a, b) in pairs)` takes the element tuple.
- A tuple type written with aliases gives `t.Distance` and `t.Item1` a quantity, including the fields of a tuple that a
  method returns. A tuple literal is checked per element when it is assigned or returned.
- Deconstruction gives each variable a quantity. `var (d, t) = Pair();` takes the element quantities, and an explicit
  alias such as `(Metre d, Second t)` must agree with them.
- A declaration pattern such as `x is Metre m` or `case Metre m:` gives `m` the alias quantity. `x is var m` takes the
  quantity of `x`. A declaration under `not`, as in `value is not Metre m`, is checked against the quantity of `value`.
- A pattern nested in a property or positional pattern is checked against the matched member, `Deconstruct` parameter,
  or tuple element. `{ Length: var m }` gives `m` the quantity of `Length`.
- The expanded form of a `params` call checks each value as an argument. This covers `params Metre[]`,
  `params ReadOnlySpan<Metre>`, `params IEnumerable<Metre>`, and `params List<Metre>`. Passing a whole array keeps the
  collection rule.
- A `yield return` in an iterator that returns `IEnumerable<Metre>`, `IEnumerator<Metre>`, or `IAsyncEnumerable<Metre>`
  is checked with the `return` rules. `[return: ElementQuantity]` also sets the element quantity.

- A delegate call, a method group, or a member reached through a generic receiver takes the alias that the receiver
  type writes. `Changed?.Invoke(time)` on an `event Action<Metre>`, `Make()(time)`, and `Func<Second> f = k.Get;` for
  `K<int, Metre> k` with `class K<A, B> : G<B>` now report QNT003 or QNT004.
- A member that overrides or implements a member of a generic base now inherits the quantity that the derived type
  writes for the type argument. `class Box : IShape<Metre>` makes `float Width` a length.
- A partial property, indexer, or event reads the quantity from its defining declaration first.

### Bugfixes

- QNT000 for a conversion with an unknown quantity now reports the file and line of the `convert` line. The generator
  no longer emits that conversion.
- The analyzer no longer reports a false QNT003 for a value that it could not follow. `Take(length = 5f)`,
  `Take(length += 5f)`, `Take(flag ? length : throw ...)`, `Take(jagged[0][1])`, and `Take(maybe.Value)` for a
  `Take(Metre length)` parameter pass. A raw `float` in the same place still reports.
- A pattern-based `foreach` loop variable is a length where the enumerator says so. `Take(x)` for a `Take(Metre length)`
  parameter passes in `foreach (var x in strip)`. It reported QNT003 before.
- A collection expression for a `[CollectionBuilder]` type no longer takes a plain element from `IEnumerable<float>`.
  With `Create(ReadOnlySpan<Metre>)`, `Built b = [length];` reported QNT002 before and now passes.
- The analyzer no longer reports a false QNT003 for the results of the new rules. `Take(lengths.Sum())`,
  `Take(Volatile.Read(ref length))`, `Take((await Task.WhenAll(one, two))[0])`, and `Take(*p)` for a
  `Take(Metre length)` parameter pass.
- A write through a `Metre*` no longer reports a false QNT002. `*p = length` and `p[0] = length` pass.
- The analyzer no longer reports a false QNT003 for `++` and `--`. `Take(length++)`, `Take(--length)`, and
  `Take(Interlocked.Increment(ref count))` pass for a parameter of the same quantity.
- The analyzer no longer reports a false QNT003 for a call through a function pointer. `Take(p(length))` passes for a
  `delegate*<Metre, Metre>` and a `Take(Metre length)` parameter.
- A null-conditional access keeps the shape of its member. `var a = holder?.Arr; Take(a[0]);` and
  `foreach (var x in holder?.Pairs)` no longer report a false QNT003 for a `Metre[]` member.
  `Second[]? b = holder?.Arr;` now reports QNT002.
- A switch expression or a `??=` assignment with array, collection, or tuple arms keeps their shape. `Take(a[0])` for
  `var a = flag switch { true => lengths, _ => others };` no longer reports a false QNT003.
  An arm written as `new()` or `[]` takes its type from the other arms.
- A lambda in a conditional or coalesce with no typed target keeps its signature. `Take(pick())` for
  `var pick = flag ? f : (Metre x = 1f) => x;` no longer reports a false QNT003.
- A collection expression or `new()` in a conditional, coalesce, or switch expression with no typed target is checked
  against the other branches. For a `List<Metre> lm`, `var a = flag ? lm : [time];` compiled before and now reports
  QNT002.
- A `var` local keeps the quantity of an initializer that ends in `!`. `var f = lengths.First()!;` and `var c = m!;`
  no longer report a false QNT002 or QNT003.
- A `float` indexer of a generic type no longer takes the quantity of a type argument. `float f = grid[0, 0];` for a
  `Grid<Metre>` reported QNT002 before and now passes.
- An implicit array in a member of an anonymous object is reported once at most. `new { P = new[] { length, length } }`
  reported QNT002 twice before and now passes.
- An `[InlineArray]` struct is a collection of its field. `ReadOnlySpan<Metre> r = buf[1..3];` reported QNT002 before
  and now passes. `foreach (var x in buf) { Second t = x; }` and `Span<Second> s = buf;` compiled before and now report
  QNT002.
- A nested member initializer checks the member as a collection. `new Outer { Arr = { [0] = length } }` reported
  QNT002 before and now passes. `new Outer { List = { time } }`, `new Outer { Map = { [1] = time } }`, and
  `new Outer { Map = { { 1, time } } }` compiled before and now report.
- A known quantity can go into an `object`, an interface, or `dynamic`. `object o = length;` and
  `object M() => length;` reported QNT002 or QNT004 before and now pass. A numeric target still reports.
- A LINQ aggregate on a type parameter with an `IList<Metre>` constraint no longer reports a false QNT003.
  `Take(list.Sum())` passes.
- A mismatch in a merged implicit array element reports on the whole expression. It pointed into the first element
  before, as in `(Second, int) a = new[] { (length, 1), default }[1];`.
- A constant or relational pattern checks its constant. `length is Limit`, `length is > Limit`, and `case Limit:` for a
  `const Second Limit` compiled before and now report QNT001.
- A lambda that converts to `Expression<TDelegate>` is checked like the delegate.
  `Expression<Func<Metre>> e = () => time;` compiled before and now reports QNT004. `Second c = q.Max(r => r.X);` and
  `q.Select(r => r.X).First()` on an `IQueryable` now report QNT002.
- The default value of an optional parameter is checked. `void M(Metre x = T0)` for a `const Second T0` compiled before
  and now reports QNT002. The same holds for a lambda and a local function.
- A collection expression checks an element against the `Add` overload that the compiler binds for it. `Labels l =
  [time];` with `Add(string)` and `Add(Metre)` compiled before and now reports QNT002. So does `[.. times]`. A type with
  `Add(Metre64)` next to `Add(Second)` checks a `float` element against `Second`. An `Add(params Second[])` checks the
  element against `Second` in its expanded form. A generic `Add<T>` that wins the binding leaves the element unchecked.
- A `Span<Metre>` meets a `ReadOnlySpan<Second>`, and a `Memory<Metre>` meets a `ReadOnlyMemory<Second>`, at the
  element. Both compiled before and now report QNT002.
- QNT010 compares the parameters and return of a function pointer and the pointee of a pointer. An override of
  `Metre* Get()` that returns `Second*` compiled before and now reports.

### Other

- A mismatch below the root now names its position. A function pointer reads `'return of length'` or
  `'parameter #1 of length'`, a pointer reads `'pointee of length'`, and another generic type reads
  `'type argument T of length'`. A delegate reads like a function pointer. These positions read
  `'elements of length'` before, and QNT010 read them as `'length'`. The message of a collection element, a tuple
  element, and the root is the same. The value of a dictionary reads `'type argument TValue of length'`.
- The docs are rewritten and expanded. This covers the catalog, diagnostics, gotchas, how-it-works, missing, and install
  pages, and the README.
- A `&Method` conversion to a function pointer reports QNT004. The missing page no longer lists function pointers,
  `AsSpan`, or slices as unchecked.
- The missing page no longer lists pointer access as unchecked.

### Internal

- New tests cover the code fixes, Fix All cancellation, lambda parameter caching, and tab detection.
- The analyzer caches lambda parameter quantities and scans once for tab indentation.
- The analyzer reads written types into trees with one quantity per type position. Generic substitution through
  base types and interfaces replaces the separate readers for delegates and method groups.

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

- Arrays and collections declared nullable, such as `Mole[]?` or `List<Metre>?`, keep their element quantity.
  Null-conditional indexing (`values?[0]`) keeps it too.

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
