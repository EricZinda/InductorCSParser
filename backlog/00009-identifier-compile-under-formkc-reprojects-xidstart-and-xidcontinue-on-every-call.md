# Identifier compile under FormKC/FormKD reprojects XidStart and XidContinue on every call

`IdentifierRule.ValidateNormalization` (src/InductorParser/IdentifierRule.cs, lines 210 and 280) rebuilds the start and body sets whenever the grammar is compiled under a compatibility form. It calls `ProjectByRunes` on `TokenSet.XidContinue | extraBodyRunes` and on `TokenSet.XidStart | extraStartRunes`, each around 140,000 runes. Nothing caches the result, unlike `TokenSet.NormalizedFor`, which keeps a `(set, form)` cache. So every `Compile(FormKC)` or `Compile(FormKD)` of a grammar that contains an `Identifier()` redoes the projection, even when the extras are empty and the projected sets come out identical every time.

This used to be much worse. `ProjectByRunes` built a string for every rune, and a second FormKC compile allocated 26.7 MB. The fix for backlog 00007 moved it onto `TokenSet.SplitRunesByNormalization`, which checks up to 256 runes with one `IsNormalized` call, and that took most of the cost away. What's left is the walk itself, repeated on every compile.

## How big it is

Measured on 2026-12-02 with a scratch console app against the net8.0 build, after the 00007 fix, with `TokenSet.XidStart` and `TokenSet.XidContinue` built before measuring so their own category scans aren't counted:

```
Identifier().Compile(FormKC):       3.5 MB allocated, 1 gen0 GC, 19 ms
Identifier().Compile(FormKC) again: 2.5 MB allocated, 0 gen0 GCs, 12 ms
Identifier().Compile() FormC:       1.5 MB allocated, 0 gen0 GCs, 19 ms
Identifier().Compile() FormC again: 0.1 MB allocated, 0 gen0 GCs, 0 ms
```

The FormC numbers are there for comparison. Under a canonical form with no extras, `ValidateNormalization` returns early (line 207) and the inner OneOfs go through the cached `NormalizedFor`, so the second compile is nearly free. Under FormKC the second compile still costs 2.5 MB. That's small, but under Unity WebGL it all stays live until the frame ends, so an app that compiles several FormKC grammars with identifiers at startup pays it once per grammar.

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

    // Today this is about 2.5 MB: the projection of XidStart and
    // XidContinue, redone on every compile. Once the projection is cached,
    // a second compile only builds the rule objects.
    Assert.That(allocated, Is.LessThan(500_000));
}
```

Run it with `dotnet test src/InductorParser.Tests/InductorParser.Tests.csproj --filter "FullyQualifiedName~Identifier_compiled_a_second_time_under_FormKC"`. It fails today. If 500 KB turns out to be too tight for the rule objects alone, measure what a cached compile allocates and set the bound a little above that, well under 2.5 MB.

## Fix

Cache the projection the way `TokenSet.NormalizedFor` does. Add a `ConcurrentDictionary<(TokenSet Source, NormalizationForm Form, bool HeadOnly), TokenSet>` in IdentifierRule and look it up at the top of `ProjectByRunes`. `TokenSet` has value equality, so `XidStart | extraStartRunes` built fresh on each compile still hits the entry. The cache depends on which normalizer was active, so clear it from `UnicodeEnvironment.ResetForTesting` (src/InductorParser/Lexing/UnicodeEnvironment.cs, line 340) next to `TokenSet.ResetNormalizedCacheForTesting()`.

IdentifierRule.cs is one of the built-in rule files src/InductorParser.ExternalContractTests recompiles against the public and protected surface only. A static field and an internal reset method on IdentifierRule itself are fine there, since they're declared in the same file.

## Verify the Fix

- The new test passes.
- `TokenSetProjectionTests.Identifier_rune_projection_matches_a_rune_by_rune_projection` and XidIdentifierTests stay green: `dotnet test src/InductorParser.Tests/InductorParser.Tests.csproj`.
- `dotnet test src/InductorParser.ExternalContractTests/InductorParser.ExternalContractTests.csproj` stays green.
- Add a test that a FormKC compile with non-empty extras still reports the same offenders and builds the same sets as before (the cache key includes the extras, through the unioned set, so a different extras list gets its own entry).
