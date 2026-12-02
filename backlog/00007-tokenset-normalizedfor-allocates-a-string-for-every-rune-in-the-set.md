# TokenSet.NormalizedFor allocates a string for every rune in the set

This is the same kind of problem as 0000b (TokenSet.Category allocating a string for every code point above U+FFFF), in the code that runs when a grammar compiles.

`TokenSet.NormalizedFor` (src/InductorParser/TokenSet.cs, line 345) projects a set into the grammar's normalization form. It walks every rune in every range and does this for each one (line 386):

```csharp
string runeString = char.ConvertFromUtf32(rune);
...
if (UnicodeNormalization.IsNormalized(runeString, form))
{
    newIntervals.Add(new Interval(rune, rune));
    continue;
}
```

That's a new string for every rune (`ConvertFromUtf32` allocates for BMP runes too), plus a one-rune `Interval` per rune in a `List` that grows by doubling, even though almost every rune passes through unchanged and the original ranges could have been kept as they are.

`Rule.Compile()` normalizes to FormC by default, and OneOf, NoneOf, ScanWhile and ScanUntil all call `NormalizedFor` from `OneOfRule.NormalizeAndValidate`. So any grammar that uses a big built-in set pays this on its first compile. The result is cached per (set, form), so it happens once per set per process, but under Unity WebGL that once is all in one frame. The garbage collector only runs between frames there, so everything the walk allocates stays live until the frame ends, and a WebAssembly heap never shrinks once it grows.

`TokenSet.WithCompatibilityEquivalents` (line 540, the string is made at line 560) has the same loop and no cache, so it pays on every call. `IdentifierRule.ProjectByRunes` (src/InductorParser/IdentifierRule.cs, line 322) has the same per-rune string. Item 00009 caches its result, and it should use the helper below too.

## How it showed up

GuitarTabFlow (the UnityTabs repo) compiles MetadataLineGrammar, HtmlGrammar and BracketTagGrammar with `OneOf(TokenSet.Letters)` under the default FormC. All three share the one cached projection of Letters, so the walk runs once, in whichever frame first loads one of those grammars.

## How big it is

Measured on 2026-12-02 with a scratch console app against the net8.0 build, with `TokenSet.Letters` built before measuring so its category scan isn't counted. Letters has 136,104 runes.

```
                                         runtime normalizer   built-in (Unity default)
OneOf(Letters).Compile() FormC           7.8 MB, 54 ms        8.2 MB, 62 ms
OneOf(Letters).Compile() FormC again     0.0 MB (cached)      0.0 MB (cached)
ScanWhile(Letters).Compile(FormD)        6.5 MB, 42 ms        8.9 MB, 57 ms
Identifier().Compile() FormC             15.9 MB (XidStart and XidContinue through the inner OneOfs)
Letters.WithCompatibilityEquivalents(FormKC)   7.9 MB on every call
```

That's about a hundred times smaller than 0000b was for GuitarTabFlow (about 136,000 strings against about 15.7 million), so it isn't the main cause of that app's heap growth. It's still several MB in one frame for every distinct big set a grammar uses.

## Fix

Check a whole series of runes with one `IsNormalized` call, and only go rune by rune where that check fails.

This works because of how the quick-check properties are defined. If one rune on its own changes under a form, it has the quick-check property No for that form (NFC_QC, NFD_QC, NFKC_QC or NFKD_QC), and a rune with No can't appear anywhere in a normalized string. So if a string made of a series of runes is already normalized, every rune in it is normalized on its own. For FormD and FormKD that's direct: a normalized string has no rune with a decomposition. For FormC and FormKC, a rune whose own normalization differs from itself is a singleton or a composition exclusion, and both are No. The reverse doesn't hold (a series can fail because of a pair of neighbors even when each rune is fine alone), which is why a failed series gets split rather than rejected.

1. Add an internal helper in TokenSet that walks the ranges and splits them into pieces of at most 256 runes, breaking at the surrogate block the way the current loops do (surrogates still pass through as their own intervals, unchanged).
2. For each piece, build one string and call `UnicodeNormalization.IsNormalized`. If it returns true, add the whole piece as one interval. If it returns false, or throws `ArgumentException` (U+FFFE in the piece), split the piece in half and check each half the same way. A piece of 16 runes or fewer that fails goes straight to the per-rune path, so a range where every rune changes (Hangul syllables under FormD, say) doesn't build a string per level of splitting on top of a string per rune.
3. The per-rune path is today's loop body unchanged: `ConvertFromUtf32`, `IsNormalized`, `Normalize`, then `AddProjectedEntry` (or `TryGetNormalizedConversion` and `AddProjectedConversion` for `WithCompatibilityEquivalents`), including the existing `ArgumentException` handling.
4. Give the helper a callback for the per-rune path so `NormalizedFor`, `WithCompatibilityEquivalents` and `IdentifierRule.ProjectByRunes` can all use it with their own per-rune handling. `changed` becomes true only when a rune actually goes through the per-rune path and comes out different (or is dropped), same as today.

Pieces that pass stay as whole ranges, so the `Interval` list holds about one entry per piece instead of one per rune, and `Normalize(newIntervals)` merges neighbors as it does now.

For Letters under FormC almost every piece passes the first check, so the walk makes a few hundred strings instead of 136,000. The runes that do change under a form still go through the per-rune path and still need their strings, because their normalized text is the result. Under FormC that's mostly the CJK compatibility ideographs (U+F900 block and U+2F800 block, about a thousand runes, Lo and NFC_QC No), plus a few singletons like U+212A KELVIN SIGN. Under FormD every precomposed letter changes, including the 11,172 Hangul syllables, so FormD gains less, and its cost stays about what it is today for those ranges.

This works the same with the runtime normalizer and the built-in one, because it only calls `UnicodeNormalization.IsNormalized`. It doesn't need the built-in quick-check tables, which could disagree with a runtime on a different Unicode version.

It isn't very invasive. It's one helper of about 50 lines plus three loops changed to call it, all inside TokenSet.cs and IdentifierRule.cs, with no public API change. The output should be the same set and the same conversions list as today, for every set and form.

Wait for 0000b's TokenSet.cs and Rune.cs changes to land first. They're uncommitted in this worktree right now.

## Verify the Bug (Write Test First)

Add to src/InductorParser.Tests/Core/NormalizationTests.cs, next to the other `GC.GetAllocatedBytesForCurrentThread` test (around line 1484):

```csharp
[Test]
public void Projecting_Letters_into_FormC_doesnt_allocate_a_string_per_rune()
{
    TokenSet letters = TokenSet.Letters;
    // An earlier test may already have projected Letters into FormC, and a
    // cache hit would allocate nothing, so clear the cache to make sure the
    // walk actually runs.
    TokenSet.ResetNormalizedCacheForTesting();

    long before = GC.GetAllocatedBytesForCurrentThread();
    letters.NormalizedFor(NormalizationForm.FormC);
    long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

    // Today this is about 8 MB: one string and one interval per rune for
    // 136,104 runes.
    Assert.That(allocated, Is.LessThan(1_000_000));
}
```

Run `dotnet test src/InductorParser.Tests/InductorParser.Tests.csproj --filter "FullyQualifiedName~Projecting_Letters_into_FormC"`. It fails today.

## Verify the Fix

- The allocation test passes.
- Add an equivalence test that compares the new output against a per-rune oracle written in the test. For each rune `r` in the source set: if `NormalizationHelpers.IsNormalized(char.ConvertFromUtf32(r), form)` the expected set has `r`, otherwise it has the normalized text as a rune or a grapheme member, or neither if that text is several graphemes (and then the conversions list has it). Build the expected `TokenSet` and compare with `Equals`, and compare the conversions lists. Run it over `TokenSet.Letters`, `TokenSet.XidStart`, `TokenSet.XidContinue`, a full-range set (every rune from 0 to 0x10FFFF, which includes U+FFFE and the surrogate block), and a set holding a few multi-rune graphemes, under all four forms and with both the runtime and the built-in normalizer. This is what checks the "a normalized series means normalized runes" argument on real data.
- The same equivalence check for `WithCompatibilityEquivalents`, and for Identifier's start and body sets under FormKC and FormKD (compare against what `ProjectByRunes` builds today, saved before the change if that's easier).
- `dotnet test src/InductorParser.Tests/InductorParser.Tests.csproj` stays green.
- Re-run the measurement: `OneOf(Letters).Compile()` under FormC should drop from about 8 MB to well under 1 MB on both normalizers.
