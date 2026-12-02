# The netstandard2.1 runtime segmenter copies the rest of the input for every grapheme

`GraphemeSegmentation.GetRuntimeLengthOfFirstExtendedGraphemeCluster` (src/InductorParser/Lexing/Unicode/GraphemeSegmentation.cs, line 131) has two versions. The net8.0 build uses the span overload of `StringInfo.GetNextTextElementLength`, which doesn't allocate. The netstandard2.1 build has no span overload, so it does this:

```csharp
return StringInfo.GetNextTextElement(input.ToString(), 0).Length;
```

`input` is whatever the caller passed, and the callers pass everything from the current position to the end of the string. `GraphemeClusterIndex.EnsureWalkedTo` (src/InductorParser/Lexing/GraphemeClusterIndex.cs, line 236) calls it with `_input.AsSpan(idx)` once per grapheme as the lexer walks the input. So each grapheme copies the rest of the input into a new string, and lexing an n-char input allocates about n²/2 chars. `GraphemeHelpers.Count` and `GraphemeHelpers.FirstClusterLength` (public, src/InductorParser/Lexing/GraphemeHelpers.cs lines 22 and 41) and `TokenSet.Runes(string)` take the same path.

This only runs on the netstandard2.1 build with `UnicodeEnvironment.Implementation = UnicodeImplementation.Runtime`. The netstandard2.1 build defaults to the built-in segmenter, so Unity apps don't hit it unless they opt in. The docs offer Runtime as a supported choice, though, and a Unity user who picks it to match the platform's own segmentation gets a parser whose memory use grows with the square of the input.

The PotentialBugSources pattern doc opty (per-call StringInfo.GetNextTextElement segmentation) says routing a walk through `GraphemeClusterIndex` removes the per-cluster cost. On this path it doesn't, because building the index is itself the quadratic walk.

## How big it is

Measured on 2026-12-02 with a scratch net8.0 console app that references the netstandard2.1 build (`SetTargetFramework="TargetFramework=netstandard2.1"` on the ProjectReference) and parses plain ASCII with `Rules.ZeroOrMore(Rules.OneOf(TokenSet.Runes("abcdefghij "))).Compile(null)`, so there's no normalization involved:

```
UnicodeImplementation.Runtime, 2000 chars:  4.1 MB allocated, 1 gen0 GC
UnicodeImplementation.Runtime, 8000 chars: 62.1 MB allocated, 15 gen0 GCs
built-in segmenter,            8000 chars:  0.7 MB allocated, 0 gen0 GCs
```

Four times the input is fifteen times the allocation. At 100,000 chars that's on the order of 10 GB. Under Unity WebGL the garbage collector only runs between frames, so a single parse of a large document keeps all of it live.

## Verify the Bug (Write Test First)

The `#else` branch only compiles into the netstandard2.1 build, and the main test project runs on net8.0 and net10.0, so it can't call the broken line directly. Move the logic into an internal helper that compiles on every target and takes the string-based call as a parameter:

```csharp
// In GraphemeSegmentation
internal static int GetLengthThroughStringWindow(
    ReadOnlySpan<char> input, Func<string, int> firstElementLengthOfString)
```

Then the netstandard2.1 branch calls `GetLengthThroughStringWindow(input, text => StringInfo.GetNextTextElement(text, 0).Length)`, and tests on net8.0 call the same helper with the same delegate.

Add to src/InductorParser.Tests/Lexing/Unicode/GraphemeSegmentationTests.cs:

```csharp
[Test]
public void String_window_segmentation_copies_a_bounded_amount_of_text_per_call()
{
    string input = new string('a', 100_000);
    int longestStringSeen = 0;
    int length = GraphemeSegmentation.GetLengthThroughStringWindow(input.AsSpan(), text =>
    {
        longestStringSeen = Math.Max(longestStringSeen, text.Length);
        return StringInfo.GetNextTextElement(text, 0).Length;
    });

    Assert.That(length, Is.EqualTo(1));
    // Today the helper would hand over all 100,000 chars.
    Assert.That(longestStringSeen, Is.LessThan(100));
}
```

And an equivalence test that sweeps the UAX #29 GraphemeBreakTest cases (and the existing UnicodeExamples clusters) through `GetLengthThroughStringWindow` with the `StringInfo.GetNextTextElement` delegate and compares against `GetRuntimeLengthOfFirstExtendedGraphemeCluster`, plus clusters longer than the window: `"e"` followed by 100 U+0301 combining acutes, a family emoji built from several ZWJ sequences, and a series of 40 regional indicators.

Run `dotnet test src/InductorParser.Tests/InductorParser.Tests.csproj --filter "FullyQualifiedName~GraphemeSegmentationTests"`. The bounded-window test fails until the helper copies a window instead of the whole span.

## Fix

Copy a small window instead of the whole span, and only grow it when the cluster might not fit:

1. Start with a window of 32 chars (or the whole input if it's shorter).
2. If the window's last char is a high surrogate and the next char exists, extend the window by one. Cutting a surrogate pair in half matters: the lone high surrogate reads as a different character, so `"e"` + U+1F3FB (an emoji modifier, which is Extend and extends the cluster) would get a break before the modifier if the window ended between its two halves.
3. Call `GetNextTextElement` on the window string. If the cluster length is less than the window length, the cluster ended inside the window and the answer is right. UAX #29 decides each break from the text before it and the one character after it, and that character was in the window, so the cut-off text past the window couldn't have changed the decision.
4. If the cluster filled the whole window and there's more input, double the window and try again.

Ordinary text takes one 32-char copy per grapheme, which is a constant. Only clusters longer than 32 chars (long combining sequences, long ZWJ or regional-indicator series) need a second try.

## Verify the Fix

- The new tests pass, and the rest of GraphemeSegmentationTests and GraphemeClusterIndexTests stay green on net8.0 and net10.0.
- Run the Unity PlayMode suite (src/InductorParser.Tests/Unity), which loads the netstandard2.1 build, with `UnicodeImplementation.Runtime` set for at least the segmentation tests.
- Re-run the measurement above: 8000 chars under Runtime on the netstandard2.1 build should drop from 62.1 MB to about the built-in figure, and doubling the input should roughly double the allocation.
