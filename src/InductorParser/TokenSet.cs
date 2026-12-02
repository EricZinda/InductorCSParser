using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using InductorParser.Lexing;
using InductorParser.Lexing.Unicode;
using InductorParser.Tracing;

namespace InductorParser;

/// <summary>
/// A set of tokens, used to describe character classes for
/// <see cref="Rules.OneOf(TokenSet)">Rules.OneOf</see> and <see cref="Rules.NoneOf(TokenSet)">Rules.NoneOf</see>.
/// A token is either a single Unicode scalar value (rune) or a multi-rune
/// grapheme cluster (skin-toned emoji, a joined family emoji, regional-indicator pair,
/// base+combining-mark grapheme).
/// </summary>
/// <remarks>
/// Build one with the factory methods on this class (e.g. <see cref="Single(int)">TokenSet.Single(int)</see>,
/// <see cref="Range(int, int)">TokenSet.Range(int, int)</see>) or one of the built-ins (<see cref="Letters">TokenSet.Letters</see>,
/// <see cref="Digits">TokenSet.Digits</see>),
/// then compose larger classes with the set operators:
/// <code>
///     |   union           a | b           tokens in a or b
///     &amp;   intersection    a &amp; b           tokens in a and b
///     -   difference      a - b           tokens in a but not in b
/// </code>
/// The operators return a new TokenSet. The struct is immutable.
/// <code>
///     var asciiConsonants   = TokenSet.Ascii.Letters - TokenSet.Runes("aeiouAEIOU");
///     var cyrillicLetters   = TokenSet.Letters &amp; TokenSet.Range(0x0400, 0x04FF);
///     var emojiOrLetters    = TokenSet.Letters | TokenSet.Graphemes(USFlagGrapheme);
/// </code>
/// <para>
/// Internally a <see cref="InductorParser.TokenSet">TokenSet</see> keeps two pieces. _ranges is a sorted, non-overlapping,
/// non-adjacent array of code-point runs that holds every single-rune member.
/// _multiRuneGraphemes is a sorted ordinal, deduped array of grapheme strings
/// that holds every member that occupies two or more runes. Single-rune
/// graphemes always go in _ranges, never in _multiRuneGraphemes. So a
/// single-rune lookup is a binary search over the intervals, and a set with
/// no multi-rune entries never consults the grapheme array. 
/// </para>
/// <para>
/// Difference (a - b) works on any pair, including sets with multi-rune
/// graphemes: it keeps every member of a that b doesn't contain, grapheme
/// members and surrogates included, and never throws.
/// </para>
/// </remarks>
public readonly partial struct TokenSet : IEquatable<TokenSet>
{
    // The closed interval [Low, High]: one contiguous range of Unicode code points,
    // inclusive on both ends.
    // A TokenSet's rune part is represented
    // as a sorted, non-overlapping, non-adjacent array of these runs. Named
    // Interval (not Range) to avoid colliding with the public Range(...)
    // factory method below.
    private readonly record struct Interval(int Low, int High);

    private readonly Interval[] _ranges;

    // Multi-rune grapheme members of the set. Sorted ordinal, deduped at
    // construction. Each entry is the UTF-16 string for one grapheme that
    // occupies two or more runes. Null is treated as the same as
    // Array.Empty<string>(). Rune-only sets never allocate one.
    private readonly string[] _multiRuneGraphemes;

    private TokenSet(Interval[] ranges) : this(ranges, null) { }

    private TokenSet(Interval[] ranges, string[]? multiRuneGraphemes)
    {
        _ranges = ranges;
        _multiRuneGraphemes = multiRuneGraphemes ?? Array.Empty<string>();
    }

    /// <summary>
    /// True when this set has any multi-rune grapheme members
    /// (e.g. CRLF, a skin-toned emoji, a joined family emoji).
    /// </summary>
    /// <remarks>
    /// Rules that need to choose between a rune-only fast path and a
    /// grapheme-aware path branch on this once at entry, not per-token.
    /// </remarks>
    public bool HasMultiRuneGraphemes =>
        _multiRuneGraphemes != null && _multiRuneGraphemes.Length > 0;

    // The rune-only portion of this set: drops any multi-rune grapheme
    // members and keeps the rune intervals. Returns this unchanged when
    // there are no multi-rune entries. Used by an alternative evaluator's
    // first-set analysis, which works on rune intervals only.
    internal TokenSet RunesOnlyPart =>
        HasMultiRuneGraphemes ? new TokenSet(_ranges) : this;

    // A rune-only set covering every possible first rune of any member
    // of this set. Single-rune members contribute themselves,
    // multi-rune members contribute their first rune. Returns "this"
    // unchanged when there are no multi-rune entries.
    internal TokenSet LookaheadFirstRunes
    {
        get
        {
            if (!HasMultiRuneGraphemes) return this;
            var firstRunes = RunesOnlyPart;
            foreach (string grapheme in MultiRuneGraphemes)
            {
                int firstRune;
                if (RuneHelpers.IsSurrogatePairAt(grapheme, 0))
                {
                    firstRune = char.ConvertToUtf32(grapheme[0], grapheme[1]);
                }
                else
                {
                    firstRune = grapheme[0];
                }
                firstRunes = firstRunes | Single(firstRune);
            }
            return firstRunes;
        }
    }

    /// <summary>
    /// Read-only view of the multi-rune grapheme entries, sorted ordinal.
    /// Empty when the set has no multi-rune content. Returns a
    /// <see cref="System.ReadOnlySpan{T}">ReadOnlySpan</see> so callers get foreach and indexing without
    /// allocation. For the iterator shape that composes with LINQ and
    /// can cross yield boundaries, use
    /// <see cref="EnumerateMultiRuneGraphemes">TokenSet.EnumerateMultiRuneGraphemes()</see> instead.
    /// </summary>
    public ReadOnlySpan<string> MultiRuneGraphemes =>
        _multiRuneGraphemes ?? Array.Empty<string>();

    /// <summary>
    /// Iterator-shaped companion to <see cref="MultiRuneGraphemes">TokenSet.MultiRuneGraphemes</see>.
    /// Yields the same entries in the same order, but as
    /// <see cref="System.Collections.Generic.IEnumerable{T}">IEnumerable&lt;string&gt;</see> so LINQ operators apply and the
    /// values can flow through a yield-returning method. The
    /// <see cref="System.ReadOnlySpan{T}">ReadOnlySpan</see> property is faster (no enumerator, supports
    /// indexing) and should be preferred when the caller doesn't need
    /// either of those features.
    /// </summary>
    public IEnumerable<string> EnumerateMultiRuneGraphemes()
    {
        // Yield the entries rather than returning _multiRuneGraphemes
        // itself. The set operators share grapheme arrays between sets on
        // their fast paths, so if the array got out here a caller could
        // cast the IEnumerable back to string[] and write through it,
        // corrupting every set that shares the array.
        var multiRuneGraphemes = _multiRuneGraphemes;
        if (multiRuneGraphemes == null) yield break;
        for (int index = 0; index < multiRuneGraphemes.Length; index++)
            yield return multiRuneGraphemes[index];
    }

    // Number of intervals ContainsRune scans linearly before switching to
    // binary search. The first few intervals of every built-in set hold the
    // low code points (ASCII, then Latin-1, then common Latin extensions),
    // which dominate real input even in international grammars. A short
    // linear probe with an early-out finds those (or rules them out) in one
    // or two comparisons, beating binary search's ~log(n) array loads for
    // the common case. Sets with no more intervals than this are pure
    // linear, so small hand-built classes and the Ascii.* sets pay nothing
    // for the binary-search machinery.
    private const int LinearScanPrefix = 8;

    /// <summary>
    /// True when <paramref name="codepoint"/> is a single-rune member of this
    /// set. Multi-rune grapheme members are matched by
    /// <see cref="ContainsToken(string)">TokenSet.ContainsToken(string)</see>, not this.
    /// </summary>
    public bool ContainsRune(int codepoint)
    {
        // Normalize guarantees _ranges is sorted ascending by Low,
        // non-overlapping, and non-adjacent, so a code point lands in at most
        // one interval. Scan a short prefix linearly, then binary-search the
        // tail. The built-in sets are large (TokenSet.Letters is ~660
        // intervals, XidContinue ~775) and this is the per-token membership
        // test on the OneOf / NoneOf / ScanWhile / ScanUntil hot path, so the
        // binary search keeps a high code point (CJK / Cyrillic / Hangul, or
        // any miss past the Latin block) at O(log ranges) instead of
        // O(ranges). The linear prefix keeps the common ASCII case at one or
        // two comparisons, where binary search's ~log(n) array loads would be
        // slower.
        var ranges = _ranges;
        if (ranges == null) return false;
        int length = ranges.Length;

        int prefixLimit = length < LinearScanPrefix ? length : LinearScanPrefix;
        int index = 0;
        for (; index < prefixLimit; index++)
        {
            // Sorted intervals: a code point below this interval's Low is
            // below every later interval too, so it's not in the set.
            if (codepoint < ranges[index].Low) return false;
            if (codepoint <= ranges[index].High) return true;
        }
        if (index == length) return false;

        // codepoint is above ranges[prefixLimit - 1].High, so binary-search
        // the remaining intervals.
        int low = index;
        int high = length - 1;
        while (low <= high)
        {
            int mid = (int)((uint)(low + high) >> 1);
            var interval = ranges[mid];
            if (codepoint < interval.Low) high = mid - 1;
            else if (codepoint > interval.High) low = mid + 1;
            else return true;
        }
        return false;
    }

    /// <summary><see cref="ContainsRune(int)">TokenSet.ContainsRune(int)</see> for a <see cref="char"/>.</summary>
    public bool ContainsRune(char c) => ContainsRune((int)c);

    /// <summary><see cref="ContainsRune(int)">TokenSet.ContainsRune(int)</see> for a <see cref="Rune"/>.</summary>
    public bool ContainsRune(Rune r) => ContainsRune(r.Value);

    /// <summary>
    /// True when <paramref name="grapheme"/> (one whole token, rune or
    /// multi-rune grapheme) is a member of this set. See
    /// <see cref="ContainsToken(ReadOnlySpan{char})">TokenSet.ContainsToken(ReadOnlySpan&lt;char&gt;)</see> for the matching rules.
    /// </summary>
    public bool ContainsToken(string grapheme)
    {
        if (grapheme == null) throw new ArgumentNullException(nameof(grapheme));
        return ContainsToken(grapheme.AsSpan());
    }

    /// <summary>
    /// True when <paramref name="grapheme"/> (one whole token) is a member of
    /// this set, without building a string.
    /// </summary>
    public bool ContainsToken(ReadOnlySpan<char> grapheme)
    {
        // The grapheme could be in three different forms that are handled differently. 
        // A single-rune span (one char, or a surrogate pair)
        // hits the rune intervals. A lone-surrogate span (one high or low surrogate
        // without its pair) hits the rune intervals using the surrogate's UTF-16
        // code unit, so a user-typed Range covering the surrogate range under an
        // unnormalized Compile still matches it. A multi-rune span (2+ chars that
        // aren't a surrogate pair) binary-searches the multi-rune array, which
        // sets with no multi-rune entries skip entirely.
        if (grapheme.Length == 0) return false;
        if (grapheme.Length == 1 && char.IsSurrogate(grapheme[0]))
            return ContainsRune((int)grapheme[0]);
        if (RuneHelpers.TrySingleRune(grapheme, out int runeValue))
            return ContainsRune(runeValue);
        // Cache to local + null-check, matching the Contains(int) shape.
        // default(TokenSet) (= TokenSet.Empty) leaves _multiRuneGraphemes
        // null because the field-coalescing constructor never ran on it.
        var multi = _multiRuneGraphemes;
        return multi != null && multi.Length > 0 && BinarySearchMultiRuneGrapheme(grapheme) >= 0;
    }

    /// <summary>
    /// Enumerate every rune (Unicode scalar value) in this set's
    /// single-rune entries. Cost is O(total range size). For big sets like
    /// <see cref="Letters">TokenSet.Letters</see> that's ~130K iterations. Skips the surrogate
    /// gap (U+D800..U+DFFF) since surrogates aren't Unicode scalar values.
    /// Call <see cref="EnumerateSurrogates">TokenSet.EnumerateSurrogates()</see> for those. A rule that wants
    /// to walk every member of a set needs to iterate all three of
    /// <see cref="EnumerateRunes">TokenSet.EnumerateRunes()</see>, <see cref="EnumerateSurrogates">TokenSet.EnumerateSurrogates()</see>, and
    /// <see cref="EnumerateMultiRuneGraphemes">TokenSet.EnumerateMultiRuneGraphemes()</see>.
    /// </summary>
    public IEnumerable<int> EnumerateRunes()
    {
        var ranges = _ranges;
        if (ranges == null) yield break;
        for (int index = 0; index < ranges.Length; index++)
        {
            int low = ranges[index].Low;
            int high = ranges[index].High;
            for (int rune = low; rune <= high; rune++)
            {
                if (rune >= 0xD800 && rune <= 0xDFFF) continue;
                yield return rune;
            }
        }
    }

    /// <summary>
    /// Enumerate every surrogate code unit (U+D800..U+DFFF) in this set's
    /// single-rune entries. Surrogates aren't Unicode scalar values, so
    /// they're excluded from <see cref="EnumerateRunes">TokenSet.EnumerateRunes()</see>. This is the
    /// companion accessor for rules that want to walk them anyway. Empty
    /// for sets with no surrogate entries (the common case, including
    /// every built-in (<see cref="Letters">TokenSet.Letters</see>, <see cref="XidStart">TokenSet.XidStart</see>, etc.)
    /// since the spec subtracts the surrogate gap). Populated by
    /// <see cref="SurrogateRange(int, int)">TokenSet.SurrogateRange(int, int)</see>.
    /// </summary>
    public IEnumerable<int> EnumerateSurrogates()
    {
        var ranges = _ranges;
        if (ranges == null) yield break;
        for (int index = 0; index < ranges.Length; index++)
        {
            int low = ranges[index].Low;
            int high = ranges[index].High;
            if (high < 0xD800 || low > 0xDFFF) continue;
            int start = low < 0xD800 ? 0xD800 : low;
            int end = high > 0xDFFF ? 0xDFFF : high;
            for (int s = start; s <= end; s++)
                yield return s;
        }
    }

    /// <summary>
    /// Normalize every entry of this set to <paramref name="form"/>, so the
    /// set's entries are in the same form the lexer produces on match-time
    /// input. For example, under FormC the lexer emits FormC-normalized text,
    /// so the set must contain entries in that form. Used by OneOfRule /
    /// NoneOfRule's <see cref="InductorParser.Rule.Compile(System.Text.NormalizationForm?)">Rule.Compile</see>-time pipeline.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Ensures that every entry is exactly one grapheme. If an
    /// entry's normalized form is multi-grapheme (a compatibility conversion like the
    /// single grapheme fi-ligature to the two characters "fi" under FormKC), the entry is excluded from the result
    /// and recorded in <paramref name="multiGraphemeConversions"/> for the
    /// caller to surface as an offender. OneOfRule / NoneOfRule match one
    /// grapheme per token, so a multi-grapheme entry can never match in
    /// isolation, and dropping it with a reported offender gives the user a
    /// clear <see cref="InductorParser.Rule.Compile(System.Text.NormalizationForm?)">Rule.Compile</see>-time error.
    /// </para>
    /// <para>
    /// Surrogate runes (U+D800..U+DFFF) pass through unchanged: they aren't
    /// runes (<see cref="string.Normalize(System.Text.NormalizationForm)">string.Normalize</see> throws on them),
    /// and a normalized <see cref="InductorParser.Rule.Compile(System.Text.NormalizationForm?)">Rule.Compile</see> won't
    /// see them in input, so leaving them in is harmless and preserves the
    /// unnormalized-<see cref="InductorParser.Rule.Compile(System.Text.NormalizationForm?)">Rule.Compile</see> semantics some grammars rely on.
    /// </para>
    /// <para>
    /// An entry the active normalizer refuses is dropped. Surrogate runes
    /// never reach this point (they pass through, above), so in practice that
    /// means U+FFFE, the one well-formed scalar .NET's <see cref="string.Normalize(System.Text.NormalizationForm)">string.Normalize</see>
    /// rejects. The built-in normalizer refuses it too, on purpose (see
    /// UnicodeNormalization.FindFirstUnnormalizableIndex), so this is the same
    /// on every runtime. The drop is harmless: a normalizing Parse reports
    /// input containing U+FFFE as MalformedInput before any rule runs, so a
    /// <see cref="Rules.OneOf(TokenSet)">Rules.OneOf</see> could never have matched that entry anyway. Even a runtime whose
    /// normalizer accepts U+FFFE ends up in the same place, since that
    /// Parse-time scan rejects the input regardless.
    /// </para>
    /// </remarks>
    public TokenSet NormalizedFor(NormalizationForm form, List<(string original, string normalized)>? multiGraphemeConversions = null)
    {
        // The body calls SplitRunesByNormalization to find which runes
        // might change under the form, then normalizes each one that does.
        // That walk is expensive on a built-in the size of TokenSet.Letters
        // (about 136,000 code points across every letter category).
        // Without this cache, every Compile of a grammar with N
        // OneOf(TokenSet.Letters) leaves repeats the same walk N times for
        // the same (set, form) pair, even though TokenSet is immutable and
        // the projection is a pure function of its inputs.
        var key = (this, form);
        if (_normalizedCache.TryGetValue(key, out var hit))
        {
            if (multiGraphemeConversions != null && hit.Conversions.Count > 0)
                multiGraphemeConversions.AddRange(hit.Conversions);
            return hit.Result;
        }

        // Collect conversions into a local list (not the caller's,
        // possibly-null one) so the cache entry holds the conversions
        // alongside the projected set. A cache hit replays the
        // conversions into whatever list the caller passed.
        var localConversions = new List<(string original, string normalized)>();
        bool changed = false;
        var newGraphemes = new List<string>();
        (TokenSet unchanged, IReadOnlyList<int> runesThatMayChange) = SplitRunesByNormalization(form);
        List<Interval> newIntervals = new(unchanged._ranges ?? Array.Empty<Interval>());
        // Surrogates can't be normalized, so they stay as they are.
        AddSurrogateIntervals(newIntervals);

        foreach (int rune in runesThatMayChange)
        {
            string runeString = char.ConvertFromUtf32(rune);
            string normalized;
            try
            {
                if (UnicodeNormalization.IsNormalized(runeString, form))
                {
                    newIntervals.Add(new Interval(rune, rune));
                    continue;
                }
                normalized = UnicodeNormalization.Normalize(runeString, form);
            }
            catch (ArgumentException)
            {
                changed = true;
                continue;
            }
            changed = true;
            AddProjectedEntry(runeString, normalized, newIntervals, newGraphemes, localConversions);
        }

        var multiRune = _multiRuneGraphemes;
        if (multiRune != null)
        {
            foreach (var entry in multiRune)
            {
                string normalized;
                try
                {
                    if (UnicodeNormalization.IsNormalized(entry, form))
                    {
                        newGraphemes.Add(entry);
                        continue;
                    }
                    normalized = UnicodeNormalization.Normalize(entry, form);
                }
                catch (ArgumentException)
                {
                    changed = true;
                    continue;
                }
                changed = true;
                AddProjectedEntry(entry, normalized, newIntervals, newGraphemes, localConversions);
            }
        }

        TokenSet result;
        if (!changed)
        {
            result = this;
        }
        else
        {
            var graphemes = newGraphemes.Count == 0 ? null : NormalizeGraphemes(newGraphemes);
            result = new TokenSet(Normalize(newIntervals), graphemes);
        }

        IReadOnlyList<(string Original, string Normalized)> cachedConversions =
            localConversions.Count == 0
                ? Array.Empty<(string, string)>()
                : localConversions.ConvertAll(c => (c.original, c.normalized));
        _normalizedCache.TryAdd(key, new CachedProjection(result, cachedConversions));

        if (multiGraphemeConversions != null && localConversions.Count > 0)
            multiGraphemeConversions.AddRange(localConversions);

        return result;
    }

    // What NormalizedFor returns for one (set, form): the projected set and
    // the multi-grapheme conversions it dropped.
    private sealed record CachedProjection(
        TokenSet Result,
        IReadOnlyList<(string Original, string Normalized)> Conversions);

    // NormalizedFor's results, keyed by (set, form). The result depends
    // only on those two, so a cached entry is always right. Two sets with
    // the same members share an entry even if they were built separately,
    // because TokenSet compares by contents. It's a ConcurrentDictionary
    // because two threads can each compile a different grammar at the same
    // time, and both grammars can use the same set (TokenSet.Letters, say).
    // Compiling one grammar from two threads at once isn't supported (see
    // "Thread Safety" in docs/InductorParserReference.md).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<
        (TokenSet Source, NormalizationForm Form), CachedProjection> _normalizedCache = new();

    // Test-only, called by UnicodeEnvironment.ResetForTesting: the
    // cached projections were computed by whichever normalizer was
    // active, so switching implementations between tests has to drop
    // them or a set projected under the old implementation would
    // satisfy a lookup under the new one.
    internal static void ResetNormalizedCacheForTesting() => _normalizedCache.Clear();

    // Piece sizes for SplitRunesByNormalization. They only change how many
    // strings it builds, not its result.
    private const int NormalizationPieceSize = 256;
    private const int NormalizationSmallestSplit = 16;

    /// <summary>
    /// Splits this set's runes into the ones that are already in
    /// <paramref name="form"/> on their own, returned as a set, and the ones
    /// that might change, returned one at a time in ascending order. Use it
    /// to project a large set into a normalization form rune by rune without
    /// building a string for every rune: keep the <c>Unchanged</c> set as it
    /// is, and normalize only the runes that might change.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A rune in <c>RunesThatMayChange</c> isn't guaranteed to change. Some
    /// are already in the form and land there only because they were checked
    /// together with neighbors, so check each one yourself (for example with
    /// <see cref="NormalizationHelpers.IsNormalized(string, NormalizationForm)">NormalizationHelpers.IsNormalized</see>).
    /// Every rune in <c>Unchanged</c> is in the form on its own.
    /// </para>
    /// <para>
    /// Like <see cref="EnumerateRunes">TokenSet.EnumerateRunes()</see>, this
    /// covers only the set's single-rune members and skips surrogates. So
    /// <c>Unchanged</c> has no surrogates and no multi-rune graphemes. The
    /// multi-rune grapheme members are in
    /// <see cref="EnumerateMultiRuneGraphemes">TokenSet.EnumerateMultiRuneGraphemes()</see>.
    /// </para>
    /// </remarks>
    public (TokenSet Unchanged, IReadOnlyList<int> RunesThatMayChange) SplitRunesByNormalization(NormalizationForm form)
    {
        // Checking each rune separately takes a string per rune (about
        // 136,000 for TokenSet.Letters). Instead this checks up to 256 runes
        // with one IsNormalized call. If the whole piece is normalized, so is
        // every rune in it, because a rune that changes on its own (U+212A
        // KELVIN SIGN becomes K) can never appear in normalized text (UAX #15
        // section 9). A piece that isn't normalized is split in half and each
        // half is checked again, until it's 16 runes or fewer. Then its runes
        // go into the may-change list.
        List<Interval> unchangedIntervals = new();
        List<int> runesThatMayChange = new();
        var ranges = _ranges;
        if (ranges == null) return (Empty, runesThatMayChange);
        StringBuilder pieceText = new(NormalizationPieceSize * 2);
        foreach (Interval range in ranges)
        {
            int pieceLow = range.Low;
            while (pieceLow <= range.High)
            {
                // Skip the surrogate block.
                if (pieceLow >= SurrogateLow && pieceLow <= SurrogateHigh)
                {
                    pieceLow = Math.Min(range.High, SurrogateHigh) + 1;
                    continue;
                }
                int pieceHigh = Math.Min(range.High, pieceLow + NormalizationPieceSize - 1);
                // End the piece before the surrogate block so it holds
                // only scalars. The next pass through the loop skips the
                // block.
                if (pieceLow < SurrogateLow && pieceHigh >= SurrogateLow)
                    pieceHigh = SurrogateLow - 1;
                SplitPieceByNormalization(pieceLow, pieceHigh, form, pieceText, unchangedIntervals, runesThatMayChange);
                pieceLow = pieceHigh + 1;
            }
        }
        // Normalize merges neighboring pieces that both passed back into
        // one interval.
        return (new TokenSet(Normalize(unchangedIntervals)), runesThatMayChange);
    }

    private static void SplitPieceByNormalization(
        int low, int high, NormalizationForm form, StringBuilder pieceText,
        List<Interval> unchangedIntervals, List<int> runesThatMayChange)
    {
        if (RangeToTextIsNormalized(low, high, form, pieceText))
        {
            unchangedIntervals.Add(new Interval(low, high));
            return;
        }
        int runeCount = high - low + 1;
        if (runeCount <= NormalizationSmallestSplit)
        {
            for (int rune = low; rune <= high; rune++)
                runesThatMayChange.Add(rune);
            return;
        }
        // Left half first, so the may-change list stays in ascending order.
        int middle = low + runeCount / 2;
        SplitPieceByNormalization(low, middle - 1, form, pieceText, unchangedIntervals, runesThatMayChange);
        SplitPieceByNormalization(middle, high, form, pieceText, unchangedIntervals, runesThatMayChange);
    }

    // Adds the part of each of this set's ranges that falls in the
    // surrogate block (U+D800..U+DFFF) to `intervals`.
    private void AddSurrogateIntervals(List<Interval> intervals)
    {
        var ranges = _ranges;
        if (ranges == null) return;
        foreach (Interval range in ranges)
        {
            if (range.High < SurrogateLow || range.Low > SurrogateHigh) continue;
            intervals.Add(new Interval(
                Math.Max(range.Low, SurrogateLow), Math.Min(range.High, SurrogateHigh)));
        }
    }

    // Builds a new string from the runes low..high (reusing `pieceText` as
    // the buffer) and returns whether that string is in `form`. A piece
    // the normalizer refuses (one holding U+FFFE, see the
    // NormalizedFor remarks) counts as not normalized, so it gets split
    // and the refused rune reaches the caller's per-rune handling, which
    // drops it the same way it always has.
    private static bool RangeToTextIsNormalized(int low, int high, NormalizationForm form, StringBuilder pieceText)
    {
        pieceText.Clear();
        for (int rune = low; rune <= high; rune++)
        {
            if (rune < 0x10000)
            {
                pieceText.Append((char)rune);
            }
            else
            {
                int offset = rune - 0x10000;
                pieceText.Append((char)(0xD800 + (offset >> 10)));
                pieceText.Append((char)(0xDC00 + (offset & 0x3FF)));
            }
        }
        try
        {
            return UnicodeNormalization.IsNormalized(pieceText.ToString(), form);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    // Helper: place `normalized` into the right bucket (intervals for
    // single-rune, graphemes for multi-rune-but-single-grapheme), or report
    // it as a multi-grapheme conversion and skip it.
    private static void AddProjectedEntry(
        string original, string normalized,
        List<Interval> intervals, List<string> graphemes,
        List<(string original, string normalized)>? multiGraphemeConversions)
    {
        if (RuneHelpers.TrySingleRune(normalized, out int newRune))
        {
            intervals.Add(new Interval(newRune, newRune));
            return;
        }
        if (GraphemeHelpers.Count(normalized) <= 1)
        {
            graphemes.Add(normalized);
            return;
        }
        // Multi-grapheme conversion: drop from the projected set so the
        // single-grapheme invariant holds, and report so the caller can
        // surface a clear Compile-time error.
        multiGraphemeConversions?.Add((original, normalized));
    }

    /// <summary>
    /// Returns a copy of this set with every entry that isn't already in
    /// <paramref name="form"/> normalized to it. An entry whose normalized
    /// form is a single rune is replaced by that rune. An entry whose
    /// normalized form is a single grapheme spanning several runes (e.g.
    /// "e + combining acute" under FormD) is added as a multi-rune grapheme
    /// member. An entry whose normalized form is several graphemes (e.g. the
    /// single grapheme fi-ligature under FormKC becomes the two members 'f'
    /// and 'i') is split into one member per grapheme. Entries already in
    /// <paramref name="form"/> pass through unchanged.
    /// </summary>
    /// <remarks>
    /// <see cref="InductorParser.Rule.Compile(System.Text.NormalizationForm?)">Rule.Compile</see> already normalizes every set member to the grammar's
    /// form, so you don't need this for ordinary accents: a precomposed é and
    /// a decomposed e + U+0301 match either way. This method is for the
    /// compatibility forms, FormKC and FormKD, where one character can
    /// normalize into several. The ﬁ ligature (U+FB01) becomes the two
    /// letters "fi". A <see cref="InductorParser.Rules.OneOf(TokenSet)">Rules.OneOf</see> matches exactly one token, and a token is
    /// one grapheme, so a member that has become two graphemes no longer fits
    /// in the set, and <see cref="Rule.Compile(System.Text.NormalizationForm?)">Rule.Compile</see> throws rather than guess what you meant.
    /// <para>
    /// You have two ways to resolve that, and they match different things.
    /// To match the ligature as one unit, take it out of the set and match it
    /// with <see cref="Rules.Literal(string)">Rules.Literal(string)</see> instead. <c>Literal("ﬁ")</c>
    /// compiled under FormKC matches both "ﬁ" and "fi" in the input, because
    /// a Literal matches a sequence of tokens and <see cref="Rule.Compile(System.Text.NormalizationForm?)">Rule.Compile</see> normalizes its
    /// text. To match the letters individually, call this method on the set
    /// before building the rule. The ligature member is replaced by 'f' and
    /// 'i' as two separate members, so <c><see cref="Rules.OneOf(TokenSet)">Rules.OneOf</see>(set)</c> matches a lone "f"
    /// or a lone "i", one token at a time. Input containing the ligature
    /// arrives as two tokens under FormKC, so matching the whole thing that
    /// way takes two OneOfs in a row.
    /// </para>
    /// <para>
    /// Either way, compile the grammar with the same form, so the input is
    /// normalized the same way as the rule. Nothing in the parser calls this
    /// method for you. It's an explicit opt-in.
    /// </para>
    /// </remarks>
    public TokenSet WithCompatibilityEquivalents(NormalizationForm form)
    {
        bool changed = false;
        var newGraphemes = new List<string>();
        (TokenSet unchanged, IReadOnlyList<int> runesThatMayChange) = SplitRunesByNormalization(form);
        List<Interval> newIntervals = new(unchanged._ranges ?? Array.Empty<Interval>());
        // Surrogates can't be normalized, so they stay as they are.
        AddSurrogateIntervals(newIntervals);

        foreach (int rune in runesThatMayChange)
        {
            string entry = char.ConvertFromUtf32(rune);
            if (!TryGetNormalizedConversion(entry, form, out string? normalized))
            {
                newIntervals.Add(new Interval(rune, rune));
                continue;
            }
            AddProjectedConversion(normalized, newIntervals, newGraphemes);
            changed = true;
        }

        var multiRune = _multiRuneGraphemes;
        if (multiRune != null)
        {
            foreach (var entry in multiRune)
            {
                if (!TryGetNormalizedConversion(entry, form, out string? normalized))
                {
                    newGraphemes.Add(entry);
                    continue;
                }
                AddProjectedConversion(normalized, newIntervals, newGraphemes);
                changed = true;
            }
        }

        if (!changed) return this;
        var graphemes = newGraphemes.Count == 0 ? null : NormalizeGraphemes(newGraphemes);
        return new TokenSet(Normalize(newIntervals), graphemes);
    }

    // Normalizes `entry` to `form`. Returns true and sets `converted` when the
    // normalized string differs from `entry`. Returns false when `entry` is
    // already in `form`, or when Normalize throws (in practice, an unpaired
    // surrogate). It doesn't classify the result. The caller passes `converted`
    // to AddProjectedConversion, which counts its graphemes and files it into
    // the set's intervals or graphemes.
    private static bool TryGetNormalizedConversion(
        string entry, NormalizationForm form,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? converted)
    {
        converted = null;
        try
        {
            if (UnicodeNormalization.IsNormalized(entry, form)) return false;
            converted = UnicodeNormalization.Normalize(entry, form);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    // Place the projected (already-normalized) form into the result's
    // intervals / graphemes buckets. Multi-grapheme outputs route through
    // AddGraphemePieces to split into one member per grapheme. Single-grapheme
    // outputs are added verbatim: a single rune lands in intervals, and
    // anything else RuneHelpers.TrySingleRune rejects (a multi-rune grapheme like
    // "e + combining acute" under FormD, or a lone surrogate that isn't a
    // Unicode scalar) lands in graphemes.
    private static void AddProjectedConversion(
        string normalized,
        List<Interval> intervals, List<string> graphemes)
    {
        if (GraphemeHelpers.Count(normalized) > 1)
        {
            AddGraphemePieces(normalized, intervals, graphemes);
            return;
        }
        if (RuneHelpers.TrySingleRune(normalized, out int singleRune))
        {
            intervals.Add(new Interval(singleRune, singleRune));
            return;
        }
        graphemes.Add(normalized);
    }

    // Splits `text` into its graphemes and adds each as a set member
    // (via AddGraphemePiece). Used when a string spans more than one grapheme,
    // such as a ligature that normalizes to several letters.
    private static void AddGraphemePieces(string text, List<Interval> intervals, List<string> graphemes)
    {
        int position = 0;
        while (position < text.Length)
        {
            int clusterLength = GraphemeSegmentation
                .GetLengthOfFirstExtendedGraphemeCluster(text.AsSpan(position));
            AddGraphemePiece(text.Substring(position, clusterLength), intervals, graphemes);
            position += clusterLength;
        }
    }

    // Adds one grapheme as a set member: a single rune goes into
    // `intervals` as a one-rune interval, a multi-rune grapheme goes into
    // `graphemes`. This is the one place that routes a grapheme to the right
    // member kind.
    private static void AddGraphemePiece(string grapheme, List<Interval> intervals, List<string> graphemes)
    {
        if (RuneHelpers.TrySingleRune(grapheme, out int rune))
            intervals.Add(new Interval(rune, rune));
        else
            graphemes.Add(grapheme);
    }

    // Binary search the sorted multi-rune array for a span equal to
    // `target`. Returns the index on hit, or ~insertionPoint on miss
    // (the standard Array.BinarySearch convention). Each step compares with
    // SequenceCompareTo, which orders the two char spans by raw char value
    // (ordinal) the same way the array is sorted, and allocates nothing.
    private int BinarySearchMultiRuneGrapheme(ReadOnlySpan<char> target)
    {
        var array = _multiRuneGraphemes;
        if (array == null || array.Length == 0) return ~0;
        int low = 0;
        int high = array.Length - 1;
        while (low <= high)
        {
            int mid = (low + high) >> 1;
            int cmp = array[mid].AsSpan().SequenceCompareTo(target);
            if (cmp == 0) return mid;
            if (cmp < 0) low = mid + 1;
            else high = mid - 1;
        }
        return ~low;
    }

    /// <summary>
    /// True when this set has no members: its rune ranges and its multi-rune
    /// graphemes are both empty. A lone surrogate member, if any, lives in the
    /// rune ranges as a single-value interval, so this covers it too.
    /// Equivalent to <c><see cref="TokenSet.Empty">this == TokenSet.Empty</see></c>.
    /// </summary>
    public bool IsEmpty =>
        (_ranges == null || _ranges.Length == 0)
        && (_multiRuneGraphemes == null || _multiRuneGraphemes.Length == 0);

    internal bool TryGetBmpChars(int maxChars, out char[] chars)
    {
        var ranges = _ranges;
        if (ranges == null || ranges.Length == 0)
        {
            chars = Array.Empty<char>();
            return false;
        }

        int count = 0;
        for (int index = 0; index < ranges.Length; index++)
        {
            int low = ranges[index].Low;
            int high = ranges[index].High;
            if (high > char.MaxValue)
            {
                chars = Array.Empty<char>();
                return false;
            }
            if (low <= 0xDFFF && high >= 0xD800)
            {
                chars = Array.Empty<char>();
                return false;
            }
            count += high - low + 1;
            if (count > maxChars)
            {
                chars = Array.Empty<char>();
                return false;
            }
        }

        chars = new char[count];
        int output = 0;
        for (int rangeIndex = 0; rangeIndex < ranges.Length; rangeIndex++)
        {
            for (int codepoint = ranges[rangeIndex].Low; codepoint <= ranges[rangeIndex].High; codepoint++)
                chars[output++] = (char)codepoint;
        }
        return true;
    }

    /// <summary>
    /// Value equality: two TokenSets are equal when they contain the same
    /// tokens.
    /// </summary>
    /// <remarks>
    /// Construction canonicalizes both halves (the rune intervals are sorted,
    /// non-overlapping, and non-adjacent, and the multi-rune array is sorted
    /// ordinal and deduped), so equal sets have identical _ranges and identical
    /// _multiRuneGraphemes element-wise.
    /// </remarks>
    public bool Equals(TokenSet other)
    {
        var mine = _ranges;
        var theirs = other._ranges;
        int mineLength = mine?.Length ?? 0;
        int theirsLength = theirs?.Length ?? 0;
        if (mineLength != theirsLength) return false;
        for (int index = 0; index < mineLength; index++)
            if (mine![index] != theirs![index]) return false;

        var mineMulti = _multiRuneGraphemes;
        var theirsMulti = other._multiRuneGraphemes;
        int mineMultiLength = mineMulti?.Length ?? 0;
        int theirsMultiLength = theirsMulti?.Length ?? 0;
        if (mineMultiLength != theirsMultiLength) return false;
        for (int index = 0; index < mineMultiLength; index++)
            if (!string.Equals(mineMulti![index], theirsMulti![index], StringComparison.Ordinal))
                return false;
        return true;
    }

    /// <summary><see cref="Equals(TokenSet)">TokenSet.Equals(TokenSet)</see> for an arbitrary object, returning false for non-<see cref="InductorParser.TokenSet">TokenSet</see> values.</summary>
    public override bool Equals(object? obj) => obj is TokenSet other && Equals(other);

    /// <summary>
    /// Hash consistent with <see cref="Equals(TokenSet)">TokenSet.Equals(TokenSet)</see>: equal sets (including
    /// the empty set however it was built) hash equal.
    /// </summary>
    public override int GetHashCode()
    {
        var ranges = _ranges;
        var multi = _multiRuneGraphemes;
        int rangesLength = ranges?.Length ?? 0;
        int multiLength = multi?.Length ?? 0;
        // Equals treats null and an empty array as the same "empty" set
        // (both length 0) for both halves, so GetHashCode has to agree,
        // otherwise equal sets could hash differently and break
        // Dictionary / HashSet lookups. A factory like Runes("") returns a
        // TokenSet with empty arrays, which Equals reports as equal to
        // default(TokenSet) but would hash differently if we only
        // short-circuited on null.
        if (rangesLength == 0 && multiLength == 0) return 0;
        var hash = new HashCode();
        for (int index = 0; index < rangesLength; index++)
            hash.Add(ranges![index]);
        for (int index = 0; index < multiLength; index++)
            hash.Add(multi![index], StringComparer.Ordinal);
        return hash.ToHashCode();
    }

    /// <summary>Value equality, same as <see cref="Equals(TokenSet)">TokenSet.Equals(TokenSet)</see>.</summary>
    public static bool operator ==(TokenSet a, TokenSet b) => a.Equals(b);

    /// <summary>Value inequality, the negation of <see cref="Equals(TokenSet)">TokenSet.Equals(TokenSet)</see>.</summary>
    public static bool operator !=(TokenSet a, TokenSet b) => !a.Equals(b);

    // Maximum number of entries ToString renders before truncating.
    // Large TokenSets (Unicode-category-wide classes like Letters) can
    // hold hundreds of ranges, which would produce an unreadable trace
    // line. Capping at 8 keeps trace output legible while preserving
    // the useful information for small, hand-built classes. The
    // truncated tail shows "+N more" so a reader can tell output was
    // dropped. Multi-rune graphemes count as entries on equal footing
    // with rune ranges, so a mixed set with 6 ranges and 3 graphemes
    // shows the first 8 and "+1 more".
    private const int MaxRenderedEntries = 8;

    /// <summary>
    /// Human-readable rendering of the set, for trace output and debugger
    /// display. Produces "[a-z,A-Z,0-9]" style output.
    /// </summary>
    /// <remarks>
    /// Single-codepoint ranges collapse to one char and long ranges render as
    /// low-high. Printable ASCII renders as the literal character, everything
    /// else as U+XXXX. Multi-rune graphemes render as the user-perceived
    /// character itself, except that a control character or line/paragraph
    /// separator inside a grapheme renders as U+XXXX so something like the CRLF
    /// entry in <see cref="InductorParser.TokenSet.LineTerminators">TokenSet.LineTerminators</see> / <see cref="InductorParser.TokenSet.Ascii.AnyWhitespace">TokenSet.Ascii.AnyWhitespace</see> can't inject a raw newline
    /// into a one-line trace. Sets with more than MaxRenderedEntries entries are
    /// truncated with a "+N more" tail, keeping trace lines legible without
    /// dragging in the entire Unicode database.
    /// </remarks>
    public override string ToString()
    {
        var ranges = _ranges;
        var multi = _multiRuneGraphemes;
        int rangesLength = ranges?.Length ?? 0;
        int multiLength = multi?.Length ?? 0;
        if (rangesLength == 0 && multiLength == 0) return "[]";
        var sb = new StringBuilder();
        sb.Append('[');
        int totalEntries = rangesLength + multiLength;
        int rendered = totalEntries <= MaxRenderedEntries
            ? totalEntries
            : MaxRenderedEntries;
        int written = 0;
        for (int index = 0; index < rangesLength && written < rendered; index++)
        {
            if (written > 0) sb.Append(',');
            var interval = ranges![index];
            sb.Append(RenderCodepoint(interval.Low));
            if (interval.High != interval.Low)
            {
                sb.Append('-');
                sb.Append(RenderCodepoint(interval.High));
            }
            written++;
        }
        for (int index = 0; index < multiLength && written < rendered; index++)
        {
            if (written > 0) sb.Append(',');
            DisplayEscape.AppendEscaped(sb, multi![index]);
            written++;
        }
        if (totalEntries > MaxRenderedEntries)
        {
            sb.Append(",...+");
            sb.Append(totalEntries - MaxRenderedEntries);
            sb.Append(" more");
        }
        sb.Append(']');
        return sb.ToString();
    }

    private static string RenderCodepoint(int codepoint)
    {
        if (codepoint >= 0x20 && codepoint <= 0x7E)
            return ((char)codepoint).ToString();
        return $"U+{codepoint:X4}";
    }

    // The built-in sets are properties rather than public fields so their
    // storage can change later (an eager field today, a Lazy tomorrow)
    // without a binary-breaking change for callers compiled against the
    // old shape. Each cheap set keeps an eager private backing field in the
    // same textual position the public field had, so the static
    // initialization order is exactly what it was.

    /// <summary>
    /// The empty set, containing no tokens. Equivalent to default(<see cref="InductorParser.TokenSet">TokenSet</see>),
    /// exposed as a named constant so callers can write <see cref="InductorParser.TokenSet.Empty">TokenSet.Empty</see> instead
    /// of relying on "default happens to mean empty."
    /// </summary>
    public static TokenSet Empty => default;

    /// <summary>
    /// The scalar-value universe: every code point in 0..0x10FFFF except the
    /// surrogate block 0xD800..0xDFFF. Scalar values only, no multi-rune
    /// grapheme clusters (see remarks).
    /// </summary>
    /// <remarks>
    /// Handy as the base for "everything except X" sets: <c><see cref="TokenSet.ScalarUniverse">TokenSet.ScalarUniverse - someSet</see></c>
    /// is the composable <see cref="InductorParser.TokenSet">TokenSet</see> form of <c><see cref="Rules.NoneOf(TokenSet)">Rules.NoneOf(X)</see></c>, and you can keep
    /// combining it with <c>|</c>, <c>&amp;</c>, and <c>-</c>. Leaving the
    /// surrogate block out keeps that subtraction safe: a grammar that asks for
    /// "everything except space" won't quietly start admitting lone surrogates.
    /// <para>
    /// It holds single scalar values only, never a multi-rune grapheme cluster.
    /// You can enumerate every code point in a bounded range, but not the
    /// open-ended set of all clusters since it is effectively infinite, so a "universe" only makes sense at the
    /// scalar level. The consequence: <c><see cref="Rules.OneOf(TokenSet)">Rules.OneOf(ScalarUniverse)</see></c> matches a
    /// single-scalar token but never a multi-rune grapheme like CRLF or a
    /// skin-toned emoji, and <c><see cref="TokenSet.ScalarUniverse">TokenSet.ScalarUniverse - X</see></c> leaves those tokens out too
    /// (they were never in it). To match any token at all, use <see cref="Rules.AnyToken">Rules.AnyToken()</see>.
    /// To include specific clusters, add them with <c><see cref="TokenSet.Graphemes">TokenSet.Graphemes(...)</see></c>, like
    /// <c><see cref="TokenSet.Graphemes">TokenSet.ScalarUniverse | TokenSet.Graphemes("\r\n")</see></c>.
    /// </para>
    /// </remarks>
    public static TokenSet ScalarUniverse => _scalarUniverse;
    private static readonly TokenSet _scalarUniverse = Range(0, 0x10FFFF);

    /// <summary>
    /// All surrogate code units U+D800..U+DFFF as a TokenSet. Matchable only by
    /// grammars compiled with <see cref="Rule.Compile(System.Text.NormalizationForm?)">Rule.Compile</see>(null), where the lexer surfaces a lone
    /// surrogate as a one-char token. Under the default <see cref="Rule.Compile(System.Text.NormalizationForm?)">Rule.Compile</see>(FormC) the lexer
    /// pre-rejects lone surrogates from input, so this set has nothing to match.
    /// </summary>
    /// <remarks>
    /// Surrogates require an explicit choice to prevent bugs where a broad
    /// character range accidentally includes surrogate code units.
    /// <see cref="Range(int, int)">TokenSet.Range(int, int)</see> excludes the surrogate block even when
    /// the range spans it. Use this set or <see cref="SurrogateRange">TokenSet.SurrogateRange(int, int)</see>
    /// when you intend to match surrogates.
    /// <para>
    /// The two named entry points for putting surrogates into a <see cref="InductorParser.TokenSet">TokenSet</see> are
    /// this constant (the whole block) and <see cref="SurrogateRange">TokenSet.SurrogateRange(int, int)</see> (a
    /// sub-block). <see cref="Range(int, int)">TokenSet.Range</see>, <see cref="Single(int)">TokenSet.Single</see>, and <see cref="Runes(string)">TokenSet.Runes</see> reject surrogate endpoints /
    /// arguments. So <see cref="Surrogates">TokenSet.Surrogates</see> and <see cref="InductorParser.TokenSet.SurrogateRange(System.Int32,System.Int32)">TokenSet.SurrogateRange</see> are the only places fresh
    /// surrogates come from. From there union, intersection, and difference
    /// move them between sets. A grammar that doesn't name <see cref="Surrogates">TokenSet.Surrogates</see> or
    /// <see cref="InductorParser.TokenSet.SurrogateRange(System.Int32,System.Int32)">TokenSet.SurrogateRange</see> never gets one in any <see cref="InductorParser.TokenSet">TokenSet</see> it builds.
    /// </para>
    /// </remarks>
    public static TokenSet Surrogates => _surrogates;
    private static readonly TokenSet _surrogates =
        new TokenSet(new[] { new Interval(0xD800, 0xDFFF) });

    /// <summary><see cref="Single(int)">TokenSet.Single(int)</see> for a <see cref="char"/>.</summary>
    public static TokenSet Single(char c) => Single((int)c);

    /// <summary><see cref="Single(int)">TokenSet.Single(int)</see> for a <see cref="Rune"/>.</summary>
    public static TokenSet Single(Rune r) => Single(r.Value);

    /// <summary>
    /// A one-member set holding the single rune <paramref name="codepoint"/>.
    /// Throws if it isn't a valid Unicode scalar value (surrogate halves are
    /// rejected).
    /// </summary>
    public static TokenSet Single(int codepoint)
    {
        ValidateScalarValue(codepoint, nameof(codepoint));
        return new TokenSet(new[] { new Interval(codepoint, codepoint) });
    }

    /// <summary><see cref="Range(int, int)">TokenSet.Range(int, int)</see> for <see cref="char"/> endpoints.</summary>
    public static TokenSet Range(char low, char high) => Range((int)low, (int)high);

    /// <summary><see cref="Range(int, int)">TokenSet.Range(int, int)</see> for <see cref="Rune"/> endpoints.</summary>
    public static TokenSet Range(Rune low, Rune high) => Range(low.Value, high.Value);

    /// <summary>
    /// A set of the scalar values in [<paramref name="low"/>,
    /// <paramref name="high"/>]. Both endpoints must be valid Unicode scalar
    /// values (no surrogate halves).
    /// </summary>
    /// <remarks>
    /// A range that straddles the surrogate block is split into two intervals so
    /// the result contains no surrogate code units. So Range(0, 0x10FFFF) is
    /// every scalar value, with no surrogates, and that's the only thing it can
    /// mean. To get surrogates into a set, name them with
    /// <see cref="Surrogates">TokenSet.Surrogates</see> or <see cref="SurrogateRange">TokenSet.SurrogateRange(int, int)</see> and union them
    /// in.
    /// </remarks>
    public static TokenSet Range(int low, int high)
    {
        ValidateScalarValue(low, nameof(low));
        ValidateScalarValue(high, nameof(high));
        if (high < low) throw new ArgumentException("high must be >= low");
        if (low < SurrogateLow && high > SurrogateHigh)
            return new TokenSet(new[]
            {
                new Interval(low, SurrogateLow - 1),
                new Interval(SurrogateHigh + 1, high),
            });
        return new TokenSet(new[] { new Interval(low, high) });
    }

    /// <summary>
    /// A set covering [<paramref name="low"/>, <paramref name="high"/>] inside
    /// the surrogate block 0xD800..0xDFFF. Both endpoints must themselves be
    /// surrogate code units. For the whole block use the
    /// <see cref="Surrogates">TokenSet.Surrogates</see> constant.
    /// </summary>
    /// <remarks>
    /// Use this to select a specific sub-range of the surrogate block. The
    /// result is matchable only by grammars compiled with <see cref="Rule.Compile(System.Text.NormalizationForm?)">Rule.Compile</see>(null), where
    /// the lexer surfaces lone surrogates as one-char tokens. Under the default
    /// <see cref="Rule.Compile(System.Text.NormalizationForm?)">Rule.Compile</see>(FormC) the lexer pre-rejects lone surrogates from input, so the
    /// set has nothing to match.
    /// </remarks>
    public static TokenSet SurrogateRange(int low, int high)
    {
        if (low < SurrogateLow || low > SurrogateHigh)
            throw new ArgumentOutOfRangeException(nameof(low), low,
                "Must be a surrogate code unit (0xD800..0xDFFF). " +
                "Use Range for scalar-value ranges.");
        if (high < SurrogateLow || high > SurrogateHigh)
            throw new ArgumentOutOfRangeException(nameof(high), high,
                "Must be a surrogate code unit (0xD800..0xDFFF). " +
                "Use Range for scalar-value ranges.");
        if (high < low) throw new ArgumentException("high must be >= low");
        return new TokenSet(new[] { new Interval(low, high) });
    }

    /// <summary>
    /// Construct a <see cref="InductorParser.TokenSet">TokenSet</see> from a list of code-point intervals. Each element
    /// is a closed range [Low, High]. The input doesn't need to be sorted or
    /// non-overlapping. The constructor normalizes (sorts, merges adjacent,
    /// drops empties). Bulk factory for large generated tables that would be
    /// tedious to chain through the <see cref="op_BitwiseOr">TokenSet.operator |(TokenSet, TokenSet)</see> operator.
    /// </summary>
    /// <remarks>
    /// Like <see cref="Range(int, int)">TokenSet.Range(int, int)</see>, a tuple that straddles the surrogate
    /// block is split so the result contains no surrogate code units. Both
    /// endpoints must be valid scalars, but the interval between them can still
    /// cover 0xD800..0xDFFF, so <c><see cref="TokenSet.FromRanges">TokenSet.FromRanges((0, 0x10FFFF))</see></c> is every scalar
    /// value with no surrogates, the same set as <c><see cref="TokenSet.Range(int, int)">TokenSet.Range(0, 0x10FFFF)</see></c>. To
    /// put surrogates into a set, name them with <see cref="Surrogates">TokenSet.Surrogates</see> or
    /// <see cref="SurrogateRange">TokenSet.SurrogateRange(int, int)</see> and union them in.
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// Any range has <c>high &lt; low</c>, or contains a value outside the
    /// Unicode scalar range.
    /// </exception>
    public static TokenSet FromRanges(ReadOnlySpan<(int Low, int High)> ranges)
    {
        var list = new List<Interval>(ranges.Length);
        for (int index = 0; index < ranges.Length; index++)
        {
            var (low, high) = ranges[index];
            ValidateScalarValue(low, nameof(ranges));
            ValidateScalarValue(high, nameof(ranges));
            if (high < low)
                throw new ArgumentException(
                    $"Range at index {index} has high ({high:X}) < low ({low:X}).",
                    nameof(ranges));
            // Split a tuple that straddles the surrogate block so the result
            // stays surrogate-free, matching Range(int, int). Both endpoints
            // are valid scalars (checked above), but the closed interval
            // between them can still cover 0xD800..0xDFFF, e.g. (0, 0x10FFFF).
            // Surrogates enter a TokenSet only through Surrogates /
            // SurrogateRange, never through a scalar-range factory.
            EmitScalarInterval(list, low, high);
        }
        return new TokenSet(Normalize(list));
    }

    /// <summary>
    /// Build a set whose members are the runes (Unicode scalar values)
    /// in <paramref name="text"/>. Each rune of the input becomes one
    /// set element. The input is walked grapheme by grapheme, and a
    /// grapheme that spans more than one rune throws: the caller
    /// passing <c>"\r\n"</c> or the decomposed <c>"e + U+0301"</c> almost
    /// certainly wanted either the grapheme (use
    /// <see cref="Graphemes(string[])">TokenSet.Graphemes(string[])</see>) or the scalars built
    /// explicitly (<c><see cref="TokenSet.Single(char)">TokenSet.Single(c1) | TokenSet.Single(c2)</see></c>), not whatever a
    /// silent rune-walk would have produced. Use this when you want
    /// "the set of these N characters" from a string of ASCII or
    /// otherwise non-combining scalars.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// <paramref name="text"/> contains a multi-rune grapheme cluster
    /// (CRLF, a decomposed accent, a joined family emoji, a skin-toned
    /// face, a regional flag, or similar) or a lone surrogate half.
    /// </exception>
    public static TokenSet Runes(string text)
    {
        if (text == null) throw new ArgumentNullException(nameof(text));
        var intervals = new List<Interval>();
        int index = 0;
        while (index < text.Length)
        {
            int graphemeLength = GraphemeSegmentation
                .GetLengthOfFirstExtendedGraphemeCluster(text.AsSpan(index));
            int rune;
            int consumed;
            if (RuneHelpers.IsSurrogatePairAt(text, index))
            {
                rune = char.ConvertToUtf32(text[index], text[index + 1]);
                consumed = 2;
            }
            else
            {
                rune = text[index];
                consumed = 1;
            }
            if (!Rune.IsValid(rune))
                throw new ArgumentException(
                    $"Runes(string) encountered an invalid Rune (i.e. Unicode scalar value), 0x{rune:X4}, at UTF-16 offset {index}. " +
                    "Lone surrogate halves aren't valid Runes.",
                    nameof(text));
            if (graphemeLength != consumed)
                throw new ArgumentException(
                    $"Runes(string) input \"{text}\" contains a multi-rune grapheme cluster (\"{text.Substring(index, graphemeLength)}\") at UTF-16 offset {index}. " +
                    "Runes(string) makes one set member per code point, so when neighboring code points count as one character it can't tell whether you meant one member or one member per code point, and rejects rather than guess. " +
                    "To match the whole character as a single member, use Graphemes(string[]). " +
                    "To match each code point on its own, list them yourself: Single(c1) | Single(c2).",
                    nameof(text));
            intervals.Add(new Interval(rune, rune));
            index += consumed;
        }
        return new TokenSet(Normalize(intervals));
    }

    /// <summary>
    /// Build a set whose members are one or more grapheme clusters.
    /// Each array element must be exactly one grapheme (one full <a href="https://www.unicode.org/reports/tr29/">UAX #29</a>
    /// text element). Passing a string with multiple graphemes throws.
    /// Use this when the set members are graphemes, for example CRLF, a
    /// decomposed <c>a + U+0301</c>, a joined family emoji, a skin-toned
    /// face, or a regional-indicator flag. For sets of runes (the common
    /// ASCII case), use <see cref="Runes(string)">TokenSet.Runes(string)</see>.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// <paramref name="clusters"/> contains a null element, an empty
    /// element, an element that parses as more than one grapheme
    /// cluster, or an element containing a lone surrogate half.
    /// </exception>
    public static TokenSet Graphemes(params string[] clusters)
    {
        if (clusters == null) throw new ArgumentNullException(nameof(clusters));
        var intervals = new List<Interval>();
        List<string>? multiRuneGraphemes = null;
        for (int clusterIndex = 0; clusterIndex < clusters.Length; clusterIndex++)
        {
            string cluster = clusters[clusterIndex];
            if (cluster == null)
                throw new ArgumentException(
                    $"Graphemes element at index {clusterIndex} is null.",
                    nameof(clusters));
            if (cluster.Length == 0)
                throw new ArgumentException(
                    $"Graphemes element at index {clusterIndex} is empty. Each element must be exactly one grapheme cluster.",
                    nameof(clusters));
            ValidateGraphemeScalars(cluster, clusterIndex, nameof(clusters));
            int firstClusterLength = GraphemeSegmentation
                .GetLengthOfFirstExtendedGraphemeCluster(cluster.AsSpan());
            if (firstClusterLength != cluster.Length)
                throw new ArgumentException(
                    $"Graphemes element at index {clusterIndex} (\"{cluster}\") contains more than one grapheme cluster. " +
                    "Each element must be exactly one cluster. " +
                    "If you want a set of runes, use Runes(string).",
                    nameof(clusters));

            int firstRune;
            int firstRuneLength;
            if (RuneHelpers.IsSurrogatePairAt(cluster, 0))
            {
                firstRune = char.ConvertToUtf32(cluster[0], cluster[1]);
                firstRuneLength = 2;
            }
            else
            {
                firstRune = cluster[0];
                firstRuneLength = 1;
            }

            if (cluster.Length == firstRuneLength)
            {
                intervals.Add(new Interval(firstRune, firstRune));
            }
            else
            {
                multiRuneGraphemes ??= new List<string>();
                multiRuneGraphemes.Add(cluster);
            }
        }
        return new TokenSet(Normalize(intervals), NormalizeGraphemes(multiRuneGraphemes));
    }

    // Rejects any lone (unpaired) surrogate half in a Graphemes element by
    // walking the runes by hand. It runs before the one-grapheme check below
    // (GraphemeSegmentation reads a lone surrogate as one U+FFFD-shaped
    // cluster), which would otherwise accept a lone surrogate as a valid
    // single-grapheme element and let it into the set as a bogus rune.
    private static void ValidateGraphemeScalars(string grapheme, int clusterIndex, string parameterName)
    {
        for (int runeIndex = 0; runeIndex < grapheme.Length;)
        {
            int runeStart = runeIndex;
            int runeCodepoint;
            if (RuneHelpers.IsSurrogatePairAt(grapheme, runeIndex))
            {
                runeCodepoint = char.ConvertToUtf32(grapheme[runeIndex], grapheme[runeIndex + 1]);
                runeIndex += 2;
            }
            else
            {
                runeCodepoint = grapheme[runeIndex];
                runeIndex++;
            }
            if (!Rune.IsValid(runeCodepoint))
                throw new ArgumentException(
                    $"Graphemes element at index {clusterIndex} contains an invalid Rune (i.e. Unicode scalar value), 0x{runeCodepoint:X4}, at UTF-16 offset {runeStart}. " +
                    "Lone surrogate halves aren't valid Runes.",
                    parameterName);
        }
    }

    // Sort and dedupe the multi-rune grapheme list with ordinal
    // comparison so the canonical form matches what Equals and the
    // binary-search Contains expect.
    private static string[] NormalizeGraphemes(List<string>? graphemes)
    {
        if (graphemes == null || graphemes.Count == 0) return Array.Empty<string>();
        graphemes.Sort(StringComparer.Ordinal);
        int writeIndex = 1;
        for (int readIndex = 1; readIndex < graphemes.Count; readIndex++)
        {
            if (!string.Equals(graphemes[readIndex], graphemes[writeIndex - 1], StringComparison.Ordinal))
                graphemes[writeIndex++] = graphemes[readIndex];
        }
        if (writeIndex == graphemes.Count) return graphemes.ToArray();
        var result = new string[writeIndex];
        graphemes.CopyTo(0, result, 0, writeIndex);
        return result;
    }

    // Shared validator for the int factories. A rune is any code point in
    // 0..0x10FFFF except the surrogate halves 0xD800..0xDFFF. Rune.IsValid
    // enforces both constraints.
    private static void ValidateScalarValue(int codepoint, string parameterName)
    {
        if (!Rune.IsValid(codepoint))
            throw new ArgumentOutOfRangeException(parameterName, codepoint,
                "Must be a valid Rune (i.e. Unicode scalar value): 0..0x10FFFF, excluding surrogates 0xD800..0xDFFF.");
    }

    /// <summary>Union: a set whose members are in <paramref name="a"/> or <paramref name="b"/>.</summary>
    /// <remarks>
    /// Works on any pair, including sets with multi-rune grapheme members, and
    /// never throws. A member is in the result if either side has it, so every
    /// rune, surrogate, and multi-rune grapheme from a or b is kept (deduped).
    /// </remarks>
    public static TokenSet operator |(TokenSet a, TokenSet b)
    {
        var combined = new List<Interval>();
        if (a._ranges != null) combined.AddRange(a._ranges);
        if (b._ranges != null) combined.AddRange(b._ranges);
        var mergedGraphemes = MergeMultiRuneGraphemeUnion(a._multiRuneGraphemes, b._multiRuneGraphemes);
        return new TokenSet(Normalize(combined), mergedGraphemes);
    }

    /// <summary>Intersection: a set whose members are in both <paramref name="a"/> and <paramref name="b"/>.</summary>
    /// <remarks>
    /// Works on any pair, including sets with multi-rune grapheme members, and
    /// never throws. A member is in the result only if both sides have it, so a
    /// rune, surrogate, or multi-rune grapheme survives only when a and b both
    /// contain it.
    /// </remarks>
    public static TokenSet operator &(TokenSet a, TokenSet b)
    {
        // Sorted-range intersection: walk both sets once, picking
        // [max(low), min(high)] whenever the current intervals overlap and
        // advancing whichever interval ends first. Linear in the sum of the two
        // interval counts. The result is normalized like the inputs. Multi-rune
        // graphemes are intersected separately by sorted ordinal merge.
        var aRanges = a._ranges;
        var bRanges = b._ranges;
        var mergedGraphemes = MergeMultiRuneGraphemeIntersect(a._multiRuneGraphemes, b._multiRuneGraphemes);
        if (aRanges == null || bRanges == null || aRanges.Length == 0 || bRanges.Length == 0)
            return new TokenSet(Array.Empty<Interval>(), mergedGraphemes);

        var result = new List<Interval>();
        int aIndex = 0;
        int bIndex = 0;
        while (aIndex < aRanges.Length && bIndex < bRanges.Length)
        {
            int overlapLow = Math.Max(aRanges[aIndex].Low, bRanges[bIndex].Low);
            int overlapHigh = Math.Min(aRanges[aIndex].High, bRanges[bIndex].High);
            if (overlapLow <= overlapHigh)
                result.Add(new Interval(overlapLow, overlapHigh));
            // Advance past whichever interval ends first. The other may still
            // overlap with the next interval in the first set.
            if (aRanges[aIndex].High < bRanges[bIndex].High) aIndex++;
            else bIndex++;
        }
        return new TokenSet(result.ToArray(), mergedGraphemes);
    }

    /// <summary>Difference: a set of the members in <paramref name="a"/> that
    /// aren't in <paramref name="b"/>.</summary>
    /// <remarks>
    /// Works on any pair, including sets with multi-rune grapheme members, and
    /// never throws: the result is always a subset of <paramref name="a"/>
    /// (keep a's members, drop the ones b also has), so it's a finite set we
    /// can build. Surrogate and grapheme members of a survive unless b also has
    /// them.
    /// </remarks>
    public static TokenSet operator -(TokenSet a, TokenSet b)
    {
        // Rune part: a's runes minus b's runes, by direct interval
        // subtraction. Subtracting b's intervals from a's own intervals keeps
        // every code point of a that b doesn't cover, surrogates included.
        // Surrogates are first-class set members (TokenSet.Surrogates /
        // SurrogateRange), and keeping them is what "every member of a that
        // isn't a member of b" requires: it's why Surrogates - Single('a')
        // stays the surrogate block rather than emptying out.
        var runeDifference = SubtractRuneIntervals(a._ranges, b._ranges);
        var clusters = MergeMultiRuneGraphemeDifference(a._multiRuneGraphemes, b._multiRuneGraphemes);
        return new TokenSet(runeDifference, clusters);
    }

    // Interval difference of two normalized (sorted, non-overlapping,
    // non-adjacent) interval arrays: every code point in `a` that isn't
    // covered by any interval in `b`. Surrogate-preserving, since it
    // subtracts intervals directly rather than appealing to the scalar-only
    // universe. Linear in the sum of the two array lengths.
    private static Interval[] SubtractRuneIntervals(Interval[]? aRanges, Interval[]? bRanges)
    {
        if (aRanges == null || aRanges.Length == 0) return Array.Empty<Interval>();
        if (bRanges == null || bRanges.Length == 0) return aRanges;
        var result = new List<Interval>();
        int bIndex = 0;
        for (int aIndex = 0; aIndex < aRanges.Length; aIndex++)
        {
            int cursor = aRanges[aIndex].Low;
            int high = aRanges[aIndex].High;
            // b intervals that end before this a interval starts can never
            // overlap it or any later (higher) a interval, so retire them.
            while (bIndex < bRanges.Length && bRanges[bIndex].High < cursor) bIndex++;
            // Walk the b intervals overlapping [cursor, high]. Use a local
            // index: a b interval can also straddle the gap into the next a
            // interval, so it stays available to the next iteration.
            int localB = bIndex;
            while (localB < bRanges.Length && bRanges[localB].Low <= high)
            {
                var subtract = bRanges[localB];
                if (subtract.Low > cursor)
                    result.Add(new Interval(cursor, subtract.Low - 1));
                if (subtract.High >= cursor) cursor = subtract.High + 1;
                if (cursor > high) break;
                localB++;
            }
            if (cursor <= high)
                result.Add(new Interval(cursor, high));
        }
        return result.Count == 0 ? Array.Empty<Interval>() : result.ToArray();
    }

    // Sorted-merge difference of two sorted-ordinal grapheme arrays: every
    // entry in `a` that doesn't appear in `b`. Linear in the sum of the two
    // array lengths. Fast-paths when `a` is empty (nothing to keep) or `b`
    // is empty (keep all of a, sharing the already-canonical array).
    private static string[] MergeMultiRuneGraphemeDifference(string[]? a, string[]? b)
    {
        int aLength = a?.Length ?? 0;
        if (aLength == 0) return Array.Empty<string>();
        int bLength = b?.Length ?? 0;
        if (bLength == 0) return a!;
        var result = new List<string>(aLength);
        int aIndex = 0;
        int bIndex = 0;
        while (aIndex < aLength && bIndex < bLength)
        {
            int cmp = string.CompareOrdinal(a![aIndex], b![bIndex]);
            if (cmp == 0)
            {
                aIndex++;
                bIndex++;
            }
            else if (cmp < 0)
            {
                result.Add(a[aIndex++]);
            }
            else
            {
                bIndex++;
            }
        }
        while (aIndex < aLength) result.Add(a![aIndex++]);
        return result.Count == 0 ? Array.Empty<string>() : result.ToArray();
    }

    // Emit [low, high] into result, splitting around the surrogate block
    // if the interval straddles it so the result holds only scalar
    // values. Called from FromRanges to keep surrogates out of range-built
    // sets.
    private static void EmitScalarInterval(List<Interval> result, int low, int high)
    {
        if (high < SurrogateLow || low > SurrogateHigh)
        {
            result.Add(new Interval(low, high));
            return;
        }
        if (low < SurrogateLow)
            result.Add(new Interval(low, SurrogateLow - 1));
        if (high > SurrogateHigh)
            result.Add(new Interval(SurrogateHigh + 1, high));
    }

    // Sorted-merge union of two sorted-ordinal grapheme arrays. Linear
    // in the sum of the two array lengths. Skips duplicates so the
    // result stays canonical. Fast-paths when either side is empty so
    // rune-only sets pay no allocation past the shared empty array.
    private static string[] MergeMultiRuneGraphemeUnion(string[]? a, string[]? b)
    {
        int aLength = a?.Length ?? 0;
        int bLength = b?.Length ?? 0;
        if (aLength == 0 && bLength == 0) return Array.Empty<string>();
        if (aLength == 0) return b!;
        if (bLength == 0) return a!;
        var merged = new List<string>(aLength + bLength);
        int aIndex = 0;
        int bIndex = 0;
        while (aIndex < aLength && bIndex < bLength)
        {
            int cmp = string.CompareOrdinal(a![aIndex], b![bIndex]);
            if (cmp == 0)
            {
                merged.Add(a[aIndex]);
                aIndex++;
                bIndex++;
            }
            else if (cmp < 0)
            {
                merged.Add(a[aIndex++]);
            }
            else
            {
                merged.Add(b[bIndex++]);
            }
        }
        while (aIndex < aLength) merged.Add(a![aIndex++]);
        while (bIndex < bLength) merged.Add(b![bIndex++]);
        return merged.ToArray();
    }

    // Sorted-merge intersection of two sorted-ordinal grapheme arrays.
    // Returns the shared empty array when either side is empty so a
    // rune-only side erases the other's multi-rune content under &.
    private static string[] MergeMultiRuneGraphemeIntersect(string[]? a, string[]? b)
    {
        int aLength = a?.Length ?? 0;
        int bLength = b?.Length ?? 0;
        if (aLength == 0 || bLength == 0) return Array.Empty<string>();
        var merged = new List<string>(Math.Min(aLength, bLength));
        int aIndex = 0;
        int bIndex = 0;
        while (aIndex < aLength && bIndex < bLength)
        {
            int cmp = string.CompareOrdinal(a![aIndex], b![bIndex]);
            if (cmp == 0)
            {
                merged.Add(a[aIndex]);
                aIndex++;
                bIndex++;
            }
            else if (cmp < 0) aIndex++;
            else bIndex++;
        }
        return merged.Count == 0 ? Array.Empty<string>() : merged.ToArray();
    }

    // Boundary constants for the surrogate code-unit block (UTF-16
    // surrogate halves, not valid Unicode scalar values) and the closed
    // [0, 0x10FFFF] code-point universe. Used by Range, SurrogateRange,
    // and the per-rune walks in NormalizedFor /
    // WithCompatibilityEquivalents / BuildCategories /
    // BuildInlineWhitespace. internal (not private) so the test suite's
    // scalar-space sweeps reference the same bounds the set is built from
    // instead of re-spelling the magic numbers.
    internal const int SurrogateLow = 0xD800;
    internal const int SurrogateHigh = 0xDFFF;
    internal const int MinScalarValue = 0;
    internal const int MaxScalarValue = 0x10FFFF;

    // Canonicalize a rune-interval list into the sorted, non-overlapping,
    // non-adjacent form the rest of TokenSet relies on: sort by Low, then
    // merge intervals that overlap or just touch (the High + 1 check combines
    // [1,5] and [6,10] into [1,10]).
    private static Interval[] Normalize(List<Interval> ranges)
    {
        if (ranges.Count == 0) return Array.Empty<Interval>();
        ranges.Sort((first, second) => first.Low.CompareTo(second.Low));
        var merged = new List<Interval>();
        var current = ranges[0];
        for (int index = 1; index < ranges.Count; index++)
        {
            var next = ranges[index];
            if (next.Low <= current.High + 1)
            {
                if (next.High > current.High) current = new Interval(current.Low, next.High);
            }
            else
            {
                merged.Add(current);
                current = next;
            }
        }
        merged.Add(current);
        return merged.ToArray();
    }

    // Per-category cache. Each UnicodeCategory's set of scalar values is
    // expensive to compute (a full 0..0x10FFFF scan), so we cache the result
    // the first time anyone asks. Subsequent lookups are hash-table reads.
    // Concurrent because nothing else in TokenSet holds a lock. Multiple
    // threads resolving Letters on startup are fine.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<UnicodeCategory, TokenSet> _categoryCache
        = new System.Collections.Concurrent.ConcurrentDictionary<UnicodeCategory, TokenSet>();

    /// <summary>
    /// The set of every scalar value in the given <see cref="UnicodeCategory"/>.
    /// The result is cached, so repeated calls for the same category are
    /// hash-table lookups. To combine several categories, use
    /// <see cref="Categories(UnicodeCategory[])">TokenSet.Categories</see>,
    /// which builds them all in one pass over Unicode.
    /// </summary>
    public static TokenSet Category(UnicodeCategory category)
    {
        if (_categoryCache.TryGetValue(category, out var cached)) return cached;
        BuildCategories(new[] { category });
        return _categoryCache[category];
    }

    /// <summary>
    /// The set of every scalar value in any of the given
    /// <see cref="UnicodeCategory"/> values: the same set as joining
    /// <see cref="Category(UnicodeCategory)">TokenSet.Category</see> calls
    /// with <c>|</c>, but cheaper to build. Each category that isn't cached
    /// yet needs a scan of all 1.1 million code points, and this method does
    /// one scan for all of them instead of one scan per category. For example,
    /// <c>TokenSet.Categories(UnicodeCategory.NonSpacingMark, UnicodeCategory.SpacingCombiningMark, UnicodeCategory.EnclosingMark)</c>
    /// is every combining mark. Each category's set is cached the same way
    /// <see cref="Category(UnicodeCategory)">TokenSet.Category</see> caches
    /// it. No categories gives <see cref="Empty"/>, and a repeated category
    /// counts once.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="categories"/> is null.</exception>
    public static TokenSet Categories(params UnicodeCategory[] categories)
    {
        if (categories == null) throw new ArgumentNullException(nameof(categories));
        BuildCategories(categories);
        TokenSet result = Empty;
        foreach (UnicodeCategory category in categories)
            result = result | _categoryCache[category];
        return result;
    }

    // Composite built-ins. Letters is the union of the five "Letter"
    // UnicodeCategory values. Digits is one category. Wrapped in Lazy so
    // the union work happens once and is cached. Without it, every access
    // to TokenSet.Letters would redo the | merges.
    private static readonly Lazy<TokenSet> _letters = new Lazy<TokenSet>(() =>
        Categories(
            UnicodeCategory.UppercaseLetter,
            UnicodeCategory.LowercaseLetter,
            UnicodeCategory.TitlecaseLetter,
            UnicodeCategory.ModifierLetter,
            UnicodeCategory.OtherLetter));
    private static readonly Lazy<TokenSet> _digits = new Lazy<TokenSet>(() =>
        Category(UnicodeCategory.DecimalDigitNumber));

    // InlineWhitespace is "whitespace within a line": every rune that
    // char.IsWhiteSpace accepts minus the seven UTS #18 single-rune line
    // terminators (LF, VT, FF, CR, NEL, LS, PS). It doesn't decompose
    // cleanly into UnicodeCategory values, so it's built by a predicate
    // scan rather than Categories. For line terminators see
    // LineTerminators below and Rules.EndOfLine().
    private static readonly Lazy<TokenSet> _inlineWhitespace = new Lazy<TokenSet>(BuildInlineWhitespace);

    /// <summary>
    /// The letters: every character in Unicode's five Letter general
    /// categories, Uppercase_Letter (Lu), Lowercase_Letter (Ll),
    /// Titlecase_Letter (Lt), Modifier_Letter (Lm), and Other_Letter (Lo).
    /// That's the same characters <see cref="char.IsLetter(char)">char.IsLetter</see>
    /// and <a href="https://learn.microsoft.com/dotnet/api/system.text.rune.isletter">Rune.IsLetter</a>
    /// accept. See
    /// <a href="https://www.unicode.org/reports/tr44/#General_Category_Values">UAX #44, General Category Values</a>.
    /// </summary>
    /// <remarks>
    /// Use this for things that are literally letters: identifier characters in
    /// a name, keyword text inside an alphabetic token, a rule that accepts 'a'
    /// through 'z' plus a few accented letters.
    /// <para>
    /// Don't use this as a way to match "any character" or "any content." It
    /// rejects digits, whitespace, punctuation, symbols, and any multi-rune
    /// grapheme like emoji. A grammar that wants "match everything up to the next
    /// delimiter" or "match anything the other rules didn't claim" should use
    /// <see cref="Rules.NoneOf(TokenSet)">Rules.NoneOf</see>(stopSet) for delimiter-based stops, or Not(stopRule) + <see cref="Rules.AnyToken">Rules.AnyToken</see>()
    /// for rule-based stops.
    /// </para>
    /// </remarks>
    public static TokenSet Letters => _letters.Value;

    /// <summary>
    /// The decimal digits: every character in Unicode's Decimal_Number (Nd)
    /// general category, the same characters <see cref="char.IsDigit(char)">char.IsDigit(char)</see>
    /// and <a href="https://learn.microsoft.com/dotnet/api/system.text.rune.isdigit">Rune.IsDigit</a> accept.
    /// That's 0-9 plus the digit sets of other scripts (Arabic-Indic,
    /// Devanagari, fullwidth, and so on). Superscripts and Roman numerals
    /// aren't included, since Unicode files them under other Number
    /// categories. See
    /// <a href="https://www.unicode.org/reports/tr44/#General_Category_Values">UAX #44, General Category Values</a>.
    /// </summary>
    public static TokenSet Digits => _digits.Value;

    /// <summary>
    /// Whitespace within a line: Unicode's White_Space property (what
    /// char.IsWhiteSpace tests) minus the <a href="https://www.unicode.org/reports/tr18/#Line_Boundaries">UTS #18</a> line terminators. That
    /// leaves TAB plus every Space_Separator (Zs) character: SPACE, NO-BREAK
    /// SPACE, OGHAM SPACE MARK, EN QUAD through HAIR SPACE, NARROW NO-BREAK
    /// SPACE, MEDIUM MATHEMATICAL SPACE, and IDEOGRAPHIC SPACE. It's the class
    /// Perl, PCRE, and Java regexes call horizontal whitespace, <c>\h</c>.
    /// See <see cref="LineTerminators">TokenSet.LineTerminators</see> for the terminators.
    /// </summary>
    public static TokenSet InlineWhitespace => _inlineWhitespace.Value;

    // The seven single-rune line terminators (UTS #18 §1.6, RL1.6). The single
    // source of truth: IsLineTerminator and the LineTerminators set below both
    // derive from this list, so the two can't drift apart. A plain int[], not a
    // TokenSet, so IsLineTerminator stays usable from InlineWhitespace's lazy
    // build without depending on TokenSet field initialization order.
    private static readonly int[] LineTerminatorScalars =
    {
        0x000A, // LF
        0x000B, // VT
        0x000C, // FF
        0x000D, // CR
        0x0085, // NEL
        0x2028, // LS
        0x2029, // PS
    };

    /// <summary>
    /// The line terminators defined by <a href="https://www.unicode.org/reports/tr18/#Line_Boundaries">UTS #18</a> §1.6 (RL1.6): the seven single-rune
    /// terminators LF (U+000A), VT (U+000B), FF (U+000C), CR (U+000D), NEL
    /// (U+0085), LINE SEPARATOR (U+2028), PARAGRAPH SEPARATOR (U+2029), plus the
    /// two-rune CRLF. <a href="https://www.unicode.org/reports/tr29/">UAX #29</a> keeps CR and LF glued together as one
    /// grapheme, so the lexer hands a CRLF line break back as a single
    /// two-rune token, and a set holding only CR and LF would miss it.
    /// </summary>
    /// <remarks>
    /// Matches what Java's \R and most modern regex engines treat as a
    /// newline (ECMAScript's "line terminator" is the narrower LF / CR /
    /// LS / PS subset). VT (U+000B) and FF (U+000C) look like ordinary
    /// whitespace, but UTS #18 counts them as line terminators. That's why
    /// they're here, why <see cref="InductorParser.Rules.EndOfLine">Rules.EndOfLine()</see> consumes them, and why
    /// <see cref="InlineWhitespace">TokenSet.InlineWhitespace</see> and <see cref="Ascii.InlineWhitespace">TokenSet.Ascii.InlineWhitespace</see>
    /// leave them out. CRLF lives in the set as a
    /// multi-rune entry, so <see cref="InductorParser.Rules.OneOf(System.String)">Rules.OneOf</see> / <see cref="InductorParser.Rules.NoneOf(System.String)">Rules.NoneOf</see> / <see cref="InductorParser.Rules.ScanUntil(InductorParser.Rule,System.Boolean)">Rules.ScanUntil</see> / <see cref="InductorParser.Rules.ScanWhile(InductorParser.TokenSet,System.Int32)">Rules.ScanWhile</see> against this
    /// set all treat the CRLF grapheme as one terminator.
    /// </remarks>
    public static TokenSet LineTerminators => _lineTerminators;
    private static readonly TokenSet _lineTerminators = BuildLineTerminators();

    // Build LineTerminators from LineTerminatorScalars (the single source) plus
    // the CRLF grapheme, so adding or removing a terminator means editing one
    // list. Union is commutative, so the build order doesn't matter.
    private static TokenSet BuildLineTerminators()
    {
        var set = CrlfGraphemeSet();
        foreach (int terminator in LineTerminatorScalars)
            set |= Single(terminator);
        return set;
    }

    // The one-member set holding the CRLF grapheme, constructed directly
    // rather than through Graphemes("\r\n"). The result is structurally
    // identical (TokenSetTests asserts the equality), but Graphemes'
    // one-cluster validation asks the active segmentation implementation
    // about "\r\n", and this runs inside TokenSet's static initializer.
    // Building the entry directly keeps TokenSet able to initialize no
    // matter which segmenter the process-wide setting picks, even a
    // legacy pre-UAX-#29 StringInfo that reads CRLF as two clusters. It
    // also keeps TokenSet's static initializer from resolving and
    // freezing UnicodeEnvironment.Implementation before user code gets
    // a chance to set it. The entry itself is known good: CRLF is one
    // grapheme cluster under UAX #29 rule GB3.
    private static TokenSet CrlfGraphemeSet() =>
        new TokenSet(Array.Empty<Interval>(), new[] { "\r\n" });

    /// <summary>
    /// <see cref="InlineWhitespace">TokenSet.InlineWhitespace</see> | <see cref="LineTerminators">TokenSet.LineTerminators</see>: every
    /// whitespace rune within a line plus every line terminator, including
    /// the two-rune CRLF. Use this for grammars that treat any whitespace,
    /// newlines included, as an ordinary separator. For the ASCII-only
    /// version use <see cref="Ascii.AnyWhitespace">TokenSet.Ascii.AnyWhitespace</see>.
    /// </summary>
    public static TokenSet AnyWhitespace => _anyWhitespace.Value;
    private static readonly Lazy<TokenSet> _anyWhitespace =
        new Lazy<TokenSet>(() => InlineWhitespace | LineTerminators);

    /// <summary>
    /// The single-member set holding U+FFFD REPLACEMENT CHARACTER.
    /// </summary>
    /// <remarks>
    /// Unicode defines U+FFFD as the substitution character for data that
    /// can't be converted to Unicode. See
    /// <a href="https://www.unicode.org/versions/Unicode16.0.0/core-spec/chapter-5/">Unicode Standard, Section 5.22: U+FFFD Substitution in Conversion</a>.
    /// <para>
    /// .NET's Unicode decoders (<see cref="System.Text.Encoding.UTF8">Encoding.UTF8</see>, <see cref="System.Text.Encoding.Unicode">Encoding.Unicode</see>,
    /// <see cref="System.Text.Encoding.UTF32">Encoding.UTF32</see>) substitute U+FFFD for ill-formed byte sequences under the
    /// default <see cref="System.Text.DecoderReplacementFallback"/>, so a U+FFFD in your input can
    /// indicate that an upstream decoder replaced malformed data.
    /// Grammars that want to surface or reject those markers can use
    /// OneOf(<see cref="InductorParser.TokenSet.Replacement">TokenSet.Replacement</see>) or <see cref="Rules.NoneOf(TokenSet)">Rules.NoneOf</see>(<see cref="InductorParser.TokenSet.Replacement">TokenSet.Replacement</see> | ...).
    /// </para>
    /// </remarks>
    public static TokenSet Replacement => _replacement;
    private static readonly TokenSet _replacement = Single(0xFFFD);

    /// <summary>
    /// ASCII-restricted versions of the built-in sets, for grammars that want
    /// only the 0x00..0x7F range.
    /// </summary>
    public static class Ascii
    {
        /// <summary>The ASCII letters A-Z and a-z.</summary>
        public static TokenSet Letters => _letters;
        private static readonly TokenSet _letters = Range('A', 'Z') | Range('a', 'z');

        /// <summary>The ASCII digits 0-9.</summary>
        public static TokenSet Digits => _digits;
        private static readonly TokenSet _digits = Range('0', '9');

        /// <summary>
        /// ASCII intra-line whitespace: SPACE and TAB only. VT and FF look
        /// like whitespace but are line terminators per UTS #18, so they live
        /// in <see cref="TokenSet.LineTerminators">TokenSet.LineTerminators</see> instead. Mirrors the
        /// full-Unicode <see cref="TokenSet.InlineWhitespace">TokenSet.InlineWhitespace</see>.
        /// </summary>
        public static TokenSet InlineWhitespace => _inlineWhitespace;
        private static readonly TokenSet _inlineWhitespace = Runes(" \t");
        /// <summary>
        /// <see cref="InlineWhitespace">TokenSet.Ascii.InlineWhitespace</see> plus the ASCII
        /// members of <see cref="TokenSet.LineTerminators">TokenSet.LineTerminators</see>: SPACE, TAB, LF, VT,
        /// FF, CR, and the two-rune CRLF, which the lexer hands back as a
        /// single token, so a set holding only CR and LF would miss it. The
        /// full-Unicode <see cref="TokenSet.AnyWhitespace">TokenSet.AnyWhitespace</see>
        /// restricted to ASCII.
        /// </summary>
        /// <remarks>
        /// Use this set for grammars that treat newlines as ordinary
        /// whitespace. To keep line terminators separate from intra-line
        /// whitespace, use <see cref="InlineWhitespace">TokenSet.Ascii.InlineWhitespace</see> and
        /// <see cref="InductorParser.Rules.EndOfLine">Rules.EndOfLine()</see> instead.
        /// </remarks>
        public static TokenSet AnyWhitespace => _anyWhitespace;
        private static readonly TokenSet _anyWhitespace =
            _inlineWhitespace
            | Single('\n')       // LF
            | Single('\v')       // VT
            | Single('\f')       // FF
            | Single('\r')       // CR
            | CrlfGraphemeSet(); // CRLF grapheme, constructed directly so
                                 // static init skips the segmentation-based
                                 // validation (see CrlfGraphemeSet)
        /// <summary>The ASCII hex digits 0-9, a-f, and A-F.</summary>
        public static TokenSet HexDigits => _hexDigits;
        private static readonly TokenSet _hexDigits = _digits | Range('a', 'f') | Range('A', 'F');
    }

    // Builds InlineWhitespace: every code point char.IsWhiteSpace accepts,
    // minus the line terminators (IsLineTerminator filters those out, since
    // EndOfLine and LineTerminators own them). Scanning U+0000..U+FFFF covers
    // every whitespace character there is: the highest one Unicode defines is
    // U+3000 IDEOGRAPHIC SPACE, and nothing above U+FFFF has the property.
    private static TokenSet BuildInlineWhitespace()
    {
        var list = new List<Interval>();
        int? currentLow = null;
        int currentHigh = 0;
        for (int codepoint = 0; codepoint <= 0xFFFF; codepoint++)
        {
            // The surrogate block holds no valid Unicode scalar values, so
            // nothing in it can be a member. Close any open run and jump past
            // the whole block. Closing matters: a bare `continue` would leave
            // an open run spanning the gap, so a run with members just below
            // 0xD800 and just above 0xDFFF would merge into one interval that
            // swallowed the surrogate code units. No whitespace sits at that
            // boundary today, but the close keeps the result surrogate-free
            // regardless of the data, matching BuildCategories.
            if (codepoint >= 0xD800 && codepoint <= 0xDFFF)
            {
                if (currentLow != null)
                {
                    list.Add(new Interval(currentLow.Value, currentHigh));
                    currentLow = null;
                }
                codepoint = 0xDFFF; // the loop's ++ moves to 0xE000
                continue;
            }
            if (char.IsWhiteSpace((char)codepoint) && !IsLineTerminator(codepoint))
            {
                if (currentLow == null) { currentLow = codepoint; currentHigh = codepoint; }
                else currentHigh = codepoint;
            }
            else if (currentLow != null)
            {
                list.Add(new Interval(currentLow.Value, currentHigh));
                currentLow = null;
            }
        }
        if (currentLow != null) list.Add(new Interval(currentLow.Value, currentHigh));
        return new TokenSet(list.ToArray());
    }

    /// <summary>
    /// True when <paramref name="c"/> is one of the single-rune line terminators
    /// <a href="https://www.unicode.org/reports/tr18/#Line_Boundaries">UTS #18</a> §1.6 (RL1.6) defines: LF (U+000A), VT (U+000B), FF (U+000C),
    /// CR (U+000D), NEL (U+0085), LINE SEPARATOR (U+2028), or PARAGRAPH SEPARATOR
    /// (U+2029).
    /// </summary>
    /// <remarks>
    /// This is the same set <see cref="LineTerminators">TokenSet.LineTerminators</see> and <see cref="InductorParser.Rules.EndOfLine">Rules.EndOfLine()</see>
    /// recognize, so scanning raw input with it agrees with the line the parser
    /// reports (<see cref="InductorParser.ParseResult.ErrorLine">ParseResult.ErrorLine</see>, <see cref="InductorParser.SyntaxTree.SourcePosition.Line">SourcePosition.Line</see>). It tests one code
    /// point, so the two-rune CRLF grapheme isn't matched as a unit, but the CR
    /// of a CRLF is itself a terminator, so a char-by-char scan still stops a line
    /// at the right place.
    /// </remarks>
    public static bool IsLineTerminator(char c) => IsLineTerminator((int)c);

    /// <summary>
    /// True when <paramref name="codepoint"/> is one of the single-rune line
    /// terminators <a href="https://www.unicode.org/reports/tr18/#Line_Boundaries">UTS #18</a> §1.6 (RL1.6) defines. See <see cref="IsLineTerminator(char)">TokenSet.IsLineTerminator(char)</see>.
    /// </summary>
    public static bool IsLineTerminator(int codepoint)
    {
        // Reads the shared LineTerminatorScalars list (not the LineTerminators
        // TokenSet) so it stays usable from InlineWhitespace's lazy build without
        // depending on TokenSet field initialization order. LineTerminators is
        // built from the same list, so the predicate and the set can't disagree.
        foreach (int terminator in LineTerminatorScalars)
            if (terminator == codepoint) return true;
        return false;
    }

    // Scan 0..0x10FFFF once and populate the cache with a TokenSet for every
    // requested category that isn't already cached. Each code point's
    // UnicodeCategory is looked up exactly once and compared against every
    // target in the missing list. So asking for one category costs one
    // full scan with one compare per codepoint. Asking for five (the
    // Letters case) costs one full scan with five compares per codepoint,
    // not five full scans.
    //
    // The scan's expensive part is GetUnicodeCategory (internal table
    // lookup in the runtime). Comparing enum values is nearly free. Batching
    // saves (N - 1) * ~1M category lookups when bootstrapping a composite
    // like Letters.
    //
    // Safe under concurrent callers: TryAdd is atomic, and two threads
    // both computing the same category just mean the second result is
    // discarded.
    private static void BuildCategories(UnicodeCategory[] targets)
    {
        // Filter to just the categories that aren't already cached.
        // Nothing forces callers to check first, so this method does it.
        var missing = new List<UnicodeCategory>();
        foreach (var target in targets)
            if (!_categoryCache.ContainsKey(target) && !missing.Contains(target))
                missing.Add(target);
        if (missing.Count == 0) return;

        // Parallel state, one slot per missing target.
        var lists = new List<Interval>[missing.Count];
        var currentLows = new int?[missing.Count];
        var currentHighs = new int[missing.Count];
        for (int index = 0; index < missing.Count; index++)
            lists[index] = new List<Interval>();

        for (int codepoint = 0; codepoint <= 0x10FFFF; codepoint++)
        {
            // The surrogate block (U+D800..U+DFFF) holds UTF-16 code units used
            // to encode supplementary-plane code points as pairs. They aren't
            // valid Unicode scalar values (runes) on their own and belong to no
            // scalar-category set. Close every open run and jump past the whole
            // block. Closing matters: a bare `continue` would leave a run open
            // across the gap, so a category with members just below 0xD800 and
            // just above 0xDFFF (0xD7FF and 0xE000) would merge into one
            // interval that swallowed the surrogate code units. No category
            // straddles the gap in the Unicode the runtime ships today (0xD7FF
            // is unassigned, 0xE000 is private-use), but the close keeps the
            // result surrogate-free
            // for any category and any future Unicode version, instead of
            // silently relying on that adjacency never happening.
            if (codepoint >= 0xD800 && codepoint <= 0xDFFF)
            {
                for (int index = 0; index < missing.Count; index++)
                {
                    if (currentLows[index] != null)
                    {
                        lists[index].Add(new Interval(currentLows[index]!.Value, currentHighs[index]));
                        currentLows[index] = null;
                    }
                }
                codepoint = 0xDFFF; // the loop's ++ moves to 0xE000
                continue;
            }

            UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(codepoint);

            for (int index = 0; index < missing.Count; index++)
            {
                if (category == missing[index])
                {
                    if (currentLows[index] == null) { currentLows[index] = codepoint; currentHighs[index] = codepoint; }
                    else currentHighs[index] = codepoint;
                }
                else if (currentLows[index] != null)
                {
                    lists[index].Add(new Interval(currentLows[index]!.Value, currentHighs[index]));
                    currentLows[index] = null;
                }
            }
        }

        // Close any still-open intervals, materialize TokenSets, publish to cache.
        for (int index = 0; index < missing.Count; index++)
        {
            if (currentLows[index] != null)
                lists[index].Add(new Interval(currentLows[index]!.Value, currentHighs[index]));
            _categoryCache.TryAdd(missing[index], new TokenSet(lists[index].ToArray()));
        }
    }
}
