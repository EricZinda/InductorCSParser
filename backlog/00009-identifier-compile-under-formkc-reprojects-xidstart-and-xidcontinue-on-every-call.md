# Identifier compile under FormKC/FormKD reprojects XidStart and XidContinue on every call

`IdentifierRule.ValidateNormalization` (src/InductorParser/IdentifierRule.cs, lines 210 and 280) rebuilds the start and body sets whenever the grammar is compiled under a compatibility form. It calls `ProjectByRunes` (line 322) on `TokenSet.XidContinue | extraBodyRunes` and on `TokenSet.XidStart | extraStartRunes`, and `ProjectByRunes` does this for every rune in the set:

```csharp
foreach (int rune in source.EnumerateRunes())
{
    AddProjectedRunes(char.ConvertFromUtf32(rune), form, headOnly, runes);
}
```

That's a new string per rune (BMP runes included, since `ConvertFromUtf32` always allocates), an `IsNormalized` call on it, and one `(rune, rune)` tuple per rune in a list that then gets copied with `ToArray()`. XidStart and XidContinue each have around 140,000 runes. Nothing caches the result, unlike `TokenSet.NormalizedFor`, which keeps a `(set, form)` cache. So every `Compile(FormKC)` or `Compile(FormKD)` of a grammar that contains an `Identifier()` pays the full cost again, even when the extras are empty and the projected sets come out identical every time.

## How big it is

Measured on 2026-12-02 with a scratch console app against the net8.0 build, with `TokenSet.XidStart` and `TokenSet.XidContinue` built before measuring so their own category scans aren't counted:

```
Identifier().Compile(FormKC):       42.2 MB allocated, 12 gen0 GCs, 148 ms
Identifier().Compile(FormKC) again: 26.7 MB allocated, 8 gen0 GCs, 129 ms
Identifier().Compile() FormC:       15.9 MB allocated, 2 gen0 GCs, 117 ms
Identifier().Compile() FormC again:  0.1 MB allocated, 0 gen0 GCs, 0 ms
```

The FormC numbers are there for comparison. Under a canonical form with no extras, `ValidateNormalization` returns early (line 207) and the inner OneOfs go through the cached `NormalizedFor`, so the second compile is free. Under FormKC the second compile costs 26.7 MB. Under Unity WebGL the garbage collector only runs between frames, so all of that stays live until the frame ends, and a WebAssembly heap never shrinks once it grows. An app that compiles a few FormKC grammars with identifiers at startup pays it once per grammar.

## Verify the Bug (Write Test First)

Add to src/InductorParser.Tests/Core/XidIdentifierTests.cs (the same `GC.GetAllocatedBytesForCurrentThread` approach NormalizationTests.cs uses around line 1484):

```csharp
[Test]
public void Identifier_compiled_a_second_time_under_FormKC_reuses_the_projected_spec_sets()
{
    // The first compile builds whatever is cached. Measure the second one.
    Rules.Identifier().Compile(NormalizationForm.FormKC);

    long before = GC.GetAllocatedBytesForCurrentThread();
    Rules.Identifier().Compile(NormalizationForm.FormKC);
    long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

    // Today this is about 26.7 MB: one string per rune of XidStart and
    // XidContinue. Once the projection is cached, a second compile only
    // builds the rule objects.
    Assert.That(allocated, Is.LessThan(1_000_000));
}
```

Run it with `dotnet test src/InductorParser.Tests/InductorParser.Tests.csproj --filter "FullyQualifiedName~Identifier_compiled_a_second_time_under_FormKC"`. It fails today.

## Fix

Cache the projection the way `TokenSet.NormalizedFor` does. Add a `ConcurrentDictionary<(TokenSet Source, NormalizationForm Form, bool HeadOnly), TokenSet>` in IdentifierRule and look it up at the top of `ProjectByRunes`. `TokenSet` has value equality, so `XidStart | extraStartRunes` built fresh on each compile still hits the entry. The cache depends on which normalizer was active, so clear it from `UnicodeEnvironment.ResetForTesting` (src/InductorParser/Lexing/UnicodeEnvironment.cs, line 340) next to `TokenSet.ResetNormalizedCacheForTesting()`.

The per-rune string itself is the same problem as `TokenSet.NormalizedFor` (TokenSet.cs line 386) and `TokenSet.WithCompatibilityEquivalents` (line 560). If that gets fixed with a shared helper that skips runes already normalized without building a string for each, `ProjectByRunes` should use the same helper, which makes the first compile cheap too. The cache is still worth having on its own: it turns every compile after the first into a lookup.

## Verify the Fix

- The new test passes.
- XidIdentifierTests and the normalization tests stay green: `dotnet test src/InductorParser.Tests/InductorParser.Tests.csproj`.
- Add a test that a FormKC compile with non-empty extras still reports the same offenders and builds the same sets as before (the cache key includes the extras, through the unioned set, so a different extras list gets its own entry).
