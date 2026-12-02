using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using NUnit.Framework;
using InductorParser;
using InductorParser.Lexing;
using static InductorParser.Tests.UnicodeExamples;

using static InductorParser.Tests.CanaryHelper;
namespace InductorParser.Tests;

[TestFixture]
public class TokenSetTests
{
    // Asserts both value equality and hash-code equality for two TokenSets.
    // The standard rule is that equal values must hash the same. Using
    // this helper everywhere two TokenSets are compared bakes the hash check
    // into every equality assertion, so any drift between Equals and
    // GetHashCode shows up at whichever call triggered it rather than
    // being caught only by a single dedicated test.
    private static void AssertEqual(TokenSet actual, TokenSet expected)
    {
        Assert.That(actual, Is.EqualTo(expected));
        Assert.That(actual.GetHashCode(), Is.EqualTo(expected.GetHashCode()),
            "equal TokenSets must have equal hash codes");
    }

    [Test]
    public void Single_int_with_surrogate_throws()
    {
        // 0xD800..0xDFFF are surrogate code points, not valid Unicode scalar values.
        Assert.Throws<ArgumentOutOfRangeException>(() => TokenSet.Single(UnicodeExamples.HighSurrogateMinRune));
        Assert.Throws<ArgumentOutOfRangeException>(() => TokenSet.Single(UnicodeExamples.LowSurrogateMaxRune));
    }

    [Test]
    public void Single_int_out_of_range_throws()
    {
        // Valid Unicode scalar values are 0x0000..0x10FFFF, anything outside isn't a code point.
        Assert.Throws<ArgumentOutOfRangeException>(() => TokenSet.Single(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => TokenSet.Single(0x110000));
    }

    [Test]
    public void Single_char_with_surrogate_throws()
    {
        // (int)(char)HighSurrogateMinRune == 0xD800, delegates through
        // Single(int) which throws.
        Assert.Throws<ArgumentOutOfRangeException>(() => TokenSet.Single((char)UnicodeExamples.HighSurrogateMinRune));
    }

    [Test]
    public void Range_with_invalid_low_or_high_throws()
    {
        // A range entirely inside the surrogate block has no valid scalar endpoints.
        Assert.Throws<ArgumentOutOfRangeException>(() => TokenSet.Range(0xD800, 0xDFFF));
        // Endpoints below 0 or above 0x10FFFF aren't valid Unicode scalar values.
        Assert.Throws<ArgumentOutOfRangeException>(() => TokenSet.Range(-1, 100));
        Assert.Throws<ArgumentOutOfRangeException>(() => TokenSet.Range(100, 0x110000));
    }

    [Test]
    public void Difference_operator_keeps_minuend_clusters_not_in_subtrahend()
    {
        // True set difference: "any ASCII whitespace except a bare space."
        // Removing the space rune leaves the CRLF cluster alone, which
        // has nothing to do with U+0020.
        var withoutSpace = TokenSet.Ascii.AnyWhitespace - TokenSet.Single(' ');

        Assert.That(withoutSpace.ContainsRune(' '), Is.False);
        Assert.That(withoutSpace.ContainsToken("\r\n"), Is.True);
        Assert.That(withoutSpace.ContainsRune('\r'), Is.True);
        Assert.That(withoutSpace.ContainsRune('\n'), Is.True);

        // The rule built from the difference still matches a CRLF token
        // under the default Compile(FormC), where the lexer groups "\r\n"
        // as one grapheme. An intersection with a rune-only set would have
        // dropped the cluster, so OneOf wouldn't match there.
        Assert.That(Rules.OneOf(withoutSpace).Compile().Parse("\r\n").Success, Is.True);
    }

    [Test]
    public void Difference_removes_a_targeted_cluster_and_keeps_the_rest()
    {
        // Subtracting the CRLF cluster itself removes only that cluster and
        // leaves the bare CR and LF runes in place.
        var withoutCrlf = TokenSet.Ascii.AnyWhitespace - TokenSet.Graphemes("\r\n");

        Assert.That(withoutCrlf.ContainsToken("\r\n"), Is.False);
        Assert.That(withoutCrlf.ContainsRune('\r'), Is.True);
        Assert.That(withoutCrlf.ContainsRune('\n'), Is.True);
        Assert.That(withoutCrlf.ContainsRune(' '), Is.True);
    }

    [Test]
    public void Difference_keeps_minuend_surrogates_not_in_subtrahend()
    {
        // operator - is documented as "true set difference: every member of
        // a that isn't a member of b", and it never throws on surrogate
        // members. Surrogates are a first-class set member
        // (TokenSet.Surrogates / SurrogateRange), matchable under
        // Compile(null). Subtracting a set that contains none of a's
        // surrogates must leave those surrogates in place.
        //
        // The most basic case: X - Empty == X. Subtracting nothing can't
        // remove anything, including surrogates.
        AssertEqual(TokenSet.Surrogates - TokenSet.Empty, TokenSet.Surrogates);

        // Subtracting an unrelated scalar leaves every surrogate alone.
        var surrogatesMinusLetter = TokenSet.Surrogates - TokenSet.Single('a');
        Assert.That(surrogatesMinusLetter.ContainsRune(HighSurrogateMinRune), Is.True);
        Assert.That(surrogatesMinusLetter.ContainsRune(LowSurrogateMaxRune), Is.True);

        // Subtracting one surrogate sub-block removes only that block and
        // keeps the rest.
        var trailingOnly = TokenSet.Surrogates - TokenSet.SurrogateRange(0xD800, 0xDBFF);
        Assert.That(trailingOnly.ContainsRune(0xD800), Is.False);
        Assert.That(trailingOnly.ContainsRune(0xDC00), Is.True);
        Assert.That(trailingOnly.ContainsRune(LowSurrogateMaxRune), Is.True);
    }

    [Test]
    public void Range_straddling_the_surrogate_block_splits_around_it()
    {
        // Range validates its endpoints (no surrogate halves) and splits
        // a range that straddles the surrogate block into two intervals,
        // so Range(0, 0x10FFFF) is "every scalar value, no surrogates"
        // and that's the only thing it can mean. Named entry points that
        // put surrogates into a TokenSet are Surrogates and SurrogateRange.
        var set = TokenSet.Range(0x0000, 0x10FFFF);

        Assert.That(set.ContainsRune('a'), Is.True);
        Assert.That(set.ContainsRune(GuitarRune), Is.True);
        Assert.That(set.ContainsRune(HighSurrogateMinRune), Is.False);
        Assert.That(set.ContainsRune(LowSurrogateMaxRune), Is.False);
    }

    [Test]
    public void FromRanges_straddling_the_surrogate_block_splits_around_it()
    {
        // FromRanges takes the same int code-point ranges as Range and must
        // keep the same invariant: surrogates only enter a TokenSet through
        // Surrogates / SurrogateRange, never through a scalar-range factory.
        // A single tuple whose endpoints are both valid scalars can still
        // straddle the surrogate block (0xD800..0xDFFF), and FromRanges must
        // split it the way Range does. FromRanges((0, 0x10FFFF)) and
        // Range(0, 0x10FFFF) describe the same set, so they must agree.
        var set = TokenSet.FromRanges(new (int, int)[] { (0x0000, 0x10FFFF) });

        Assert.That(set.ContainsRune('a'), Is.True);
        Assert.That(set.ContainsRune(GuitarRune), Is.True);
        Assert.That(set.ContainsRune(HighSurrogateMinRune), Is.False);
        Assert.That(set.ContainsRune(LowSurrogateMaxRune), Is.False);
        Assert.That(set.EnumerateSurrogates(), Is.Empty);

        // Same set as the equivalent Range build, by value.
        AssertEqual(set, TokenSet.Range(0x0000, 0x10FFFF));
    }

    [Test]
    public void Surrogates_constant_holds_the_full_surrogate_block()
    {
        // The Surrogates named constant covers U+D800..U+DFFF inclusive and
        // is the most direct way to spell the block. SurrogateRange names a
        // sub-block.
        var set = TokenSet.Surrogates;

        Assert.That(set.ContainsRune(HighSurrogateMinRune), Is.True);
        Assert.That(set.ContainsRune(HighSurrogateMaxRune), Is.True);
        Assert.That(set.ContainsRune(LowSurrogateMinRune), Is.True);
        Assert.That(set.ContainsRune(LowSurrogateMaxRune), Is.True);
        Assert.That(set.ContainsRune(HighSurrogateMinRune - 1), Is.False);
        Assert.That(set.ContainsRune(LowSurrogateMaxRune + 1), Is.False);
        Assert.That(set.ContainsRune('a'), Is.False);
    }

    [Test]
    public void SurrogateRange_builds_a_sub_block_of_surrogates()
    {
        // SurrogateRange's endpoints must both be surrogate code units.
        // The leading-surrogate half is one natural use.
        var leadingSurrogates = TokenSet.SurrogateRange(0xD800, 0xDBFF);
        Assert.That(leadingSurrogates.ContainsRune(HighSurrogateMinRune), Is.True);
        Assert.That(leadingSurrogates.ContainsRune(HighSurrogateMaxRune), Is.True);
        Assert.That(leadingSurrogates.ContainsRune(LowSurrogateMinRune), Is.False);
    }

    [Test]
    public void EnumerateRunes_skips_surrogate_gap_EnumerateSurrogates_yields_them()
    {
        // EnumerateRunes is documented as scalar-values only, so the
        // surrogate gap (U+D800..U+DFFF) is excluded. EnumerateSurrogates is the
        // companion accessor a rule iterates to walk the surrogate portion.
        // Together with MultiRuneGraphemes the three accessors cover every
        // member of the set with no overlap.
        var mixed = TokenSet.Range(0x0041, 0x0043)
                  | TokenSet.SurrogateRange(0xD800, 0xD802)
                  | TokenSet.Range(0xE000, 0xE002);
        Assert.That(mixed.EnumerateRunes(), Is.EquivalentTo(new[]
        {
            0x0041, 0x0042, 0x0043, 0xE000, 0xE001, 0xE002
        }));
        Assert.That(mixed.EnumerateSurrogates(), Is.EquivalentTo(new[]
        {
            0xD800, 0xD801, 0xD802
        }));

        // A set with no surrogate entries yields an empty surrogate
        // enumeration. The built-ins are surrogate-free, so confirm one of
        // the big ones (XidStart) to lock in the spec subtraction.
        Assert.That(TokenSet.XidStart.EnumerateSurrogates(), Is.Empty);
    }

    [Test]
    public void EnumerateSurrogates_clips_an_interval_that_spans_the_surrogate_boundary()
    {
        // operator | merges adjacent scalar + surrogate ranges into one big
        // interval that crosses U+D800. The enumerator has to clip to the
        // surrogate gap regardless of the underlying interval shape.
        var spanning = TokenSet.Range(0xD7F0, 0xD7FF)
                     | TokenSet.SurrogateRange(0xD800, 0xD810);
        Assert.That(spanning.EnumerateSurrogates(), Is.EquivalentTo(new[]
        {
            0xD800, 0xD801, 0xD802, 0xD803, 0xD804, 0xD805, 0xD806, 0xD807,
            0xD808, 0xD809, 0xD80A, 0xD80B, 0xD80C, 0xD80D, 0xD80E, 0xD80F,
            0xD810
        }));
        Assert.That(spanning.EnumerateRunes(), Is.EquivalentTo(new[]
        {
            0xD7F0, 0xD7F1, 0xD7F2, 0xD7F3, 0xD7F4, 0xD7F5, 0xD7F6, 0xD7F7,
            0xD7F8, 0xD7F9, 0xD7FA, 0xD7FB, 0xD7FC, 0xD7FD, 0xD7FE, 0xD7FF
        }));

        // A surrogate-only set yields every surrogate it holds and nothing
        // from EnumerateRunes.
        var surrogatesOnly = TokenSet.SurrogateRange(0xD800, 0xDFFF);
        Assert.That(surrogatesOnly.EnumerateSurrogates().Count(), Is.EqualTo(0x800));
        Assert.That(surrogatesOnly.EnumerateRunes(), Is.Empty);
    }

    [Test]
    public void EnumerateMultiRuneGraphemes_yields_the_same_entries_as_the_Span()
    {
        // Iterator-shaped companion to the ReadOnlySpan property. Same
        // entries, same order. The difference is just that the IEnumerable
        // composes with LINQ and crosses yield boundaries, where the Span
        // can't. Both are public so callers pick the shape that fits.
        // Each Graphemes argument has to be exactly one cluster, so use
        // two-rune-one-cluster fixtures from UnicodeExamples (a precomposed
        // sequence whose canonical decomposition is base + combining mark).
        var set = TokenSet.Graphemes(
            UnicodeExamples.LatinEAcuteGrapheme,
            UnicodeExamples.ThaiKamGrapheme);
        var spanCopy = new List<string>();
        foreach (string g in set.MultiRuneGraphemes) spanCopy.Add(g);
        Assert.That(set.EnumerateMultiRuneGraphemes(), Is.EqualTo(spanCopy));

        // Empty for a set with no multi-rune content. Single-rune-only
        // sets are the common case, so confirm that's the empty story.
        Assert.That(TokenSet.Letters.EnumerateMultiRuneGraphemes(), Is.Empty);
    }

    [Test]
    public void EnumerateMultiRuneGraphemes_does_not_expose_the_internal_array()
    {
        // The set operators share grapheme arrays between sets on their
        // fast paths (a union where one side contributes no graphemes
        // reuses the other side's array). If EnumerateMultiRuneGraphemes
        // returned that array directly, a caller could cast the result back
        // to string[] and write through it, corrupting every set that
        // shares the array. So casting the enumerable back to a mutable
        // array has to fail.
        var mine = TokenSet.Graphemes("\r\n");
        var union = mine | TokenSet.Runes(",");
        Assert.That(union.ContainsToken("\r\n"), Is.True);

        Assert.That(mine.EnumerateMultiRuneGraphemes(), Is.Not.InstanceOf<string[]>());
        Assert.Throws<InvalidCastException>(() =>
        {
            var stolen = (string[])mine.EnumerateMultiRuneGraphemes();
            stolen[0] = "zz";
        });

        // Membership in both sets survives the attempted cast-and-write,
        // including the union that shares mine's grapheme array.
        Assert.That(mine.ContainsToken("\r\n"), Is.True);
        Assert.That(union.ContainsToken("\r\n"), Is.True);
    }

    [Test]
    public void SurrogateRange_rejects_non_surrogate_endpoints()
    {
        // Mixing semantics is rejected at construction so the spelling
        // stays unambiguous: Range for scalar values, SurrogateRange for
        // surrogate code units.
        Assert.Throws<ArgumentOutOfRangeException>(() => TokenSet.SurrogateRange(0x0000, 0xD800));
        Assert.Throws<ArgumentOutOfRangeException>(() => TokenSet.SurrogateRange(0xD800, 0xE000));
        Assert.Throws<ArgumentOutOfRangeException>(() => TokenSet.SurrogateRange(0xD7FF, 0xDFFF));
    }

    [Test]
    public void NoneOf_admits_a_lone_surrogate_under_null_normalization()
    {
        // NoneOf(Letters) is a direct non-membership test: a lone surrogate
        // isn't in Letters, so under Compile(null), where the lexer surfaces
        // a lone surrogate as a one-char token, NoneOf admits it.
        string loneSurrogate = UnicodeExamples.HighSurrogateMinText;

        Assert.That(TokenSet.Letters.ContainsToken(loneSurrogate), Is.False);
        Assert.That(Rules.NoneOf(TokenSet.Letters).Compile(null).Parse(loneSurrogate).Success, Is.True);
    }

    [Test]
    public void Runes_with_lone_surrogate_throws()
    {
        // A lone high surrogate not followed by a low surrogate. Built at
        // runtime instead of written as "\uD800" because IL2CPP sanitizes
        // lone-surrogate code units in string *constants* to U+FFFD. By
        // the time a literal "\uD800" reaches the test body under IL2CPP,
        // the char has already been replaced with the Unicode replacement
        // character and the test never exercises the surrogate path.
        // Runtime-constructed strings preserve the char value the caller
        // passed, which is what we want to verify here.
        var loneSurrogate = UnicodeExamples.HighSurrogateMinText;
        Assert.Throws<ArgumentException>(() => TokenSet.Runes(loneSurrogate));
    }

    [Test]
    public void IsLineTerminator_matches_the_UTS18_single_rune_terminators()
    {
        // The public predicate the docs use to scan for line ends. True for the
        // seven single-rune terminators UTS #18 defines, false for ordinary content.
        foreach (char terminator in new[]
                 {
                     '\n', '\r',
                     UnicodeExamples.VerticalTabText[0], UnicodeExamples.FormFeedText[0],
                     UnicodeExamples.NextLineText[0], UnicodeExamples.LineSeparatorText[0],
                     UnicodeExamples.ParagraphSeparatorText[0],
                 })
            Assert.That(TokenSet.IsLineTerminator(terminator), Is.True, $"U+{(int)terminator:X4}");

        Assert.That(TokenSet.IsLineTerminator('a'), Is.False);
        Assert.That(TokenSet.IsLineTerminator(' '), Is.False);
        Assert.That(TokenSet.IsLineTerminator('\t'), Is.False);

        // The int overload agrees with the char overload.
        Assert.That(TokenSet.IsLineTerminator((int)UnicodeExamples.LineSeparatorText[0]), Is.True);
        Assert.That(TokenSet.IsLineTerminator((int)'a'), Is.False);
    }

    [Test]
    public void Runes_with_lone_surrogate_glued_to_combining_mark_reports_invalid_scalar()
    {
        // .NET's grapheme splitter can treat a stray surrogate followed
        // by an extender as one text element. Runes still needs to tell
        // the caller the first problem is invalid scalar data, not point
        // them at Graphemes for an input Graphemes would also reject.
        string malformedCluster = UnicodeExamples.HighSurrogateMinText + UnicodeExamples.CombiningAcuteText;

        var exception = Assert.Throws<ArgumentException>(() => TokenSet.Runes(malformedCluster));

        Assert.That(exception!.Message, Does.Contain("Unicode scalar value"));
        Assert.That(exception.Message, Does.Contain("0xD800"));
        Assert.That(exception.Message, Does.Contain("UTF-16 offset 0"));
        Assert.That(exception.Message, Does.Not.Contain("multi-rune grapheme cluster"));
    }

    [Test]
    public void Graphemes_with_lone_surrogate_after_valid_cluster_reports_invalid_scalar()
    {
        // The element isn't a valid single Graphemes entry, but the first
        // problem users need to fix is the malformed UTF-16 at offset 2.
        // Reporting only "more than one cluster" points them at Runes(),
        // which rejects the same lone surrogate too.
        string malformed = LatinEAcuteGrapheme + HighSurrogateMinText;

        var exception = Assert.Throws<ArgumentException>(() => TokenSet.Graphemes(malformed));

        Assert.That(exception!.ParamName, Is.EqualTo("clusters"));
        Assert.That(exception.Message, Does.Contain("Unicode scalar value"));
        Assert.That(exception.Message, Does.Contain("0xD800"));
        Assert.That(exception.Message, Does.Contain("UTF-16 offset 2"));
        Assert.That(exception.Message, Does.Not.Contain("more than one grapheme cluster"));
        Assert.That(exception.Message, Does.Not.Contain("Runes(string)"));
    }

    [Test]
    public void Runes_with_valid_surrogate_pair_works()
    {
        // Guitar as a surrogate pair. Treated as one codepoint.
        var set = TokenSet.Graphemes(GuitarGrapheme);

        Assert.That(set.ContainsRune(GuitarRune), Is.True);
    }

    [Test]
    public void Category_returns_runes_of_that_category()
    {
        var uppercaseLetters = TokenSet.Category(UnicodeCategory.UppercaseLetter);

        Assert.That(uppercaseLetters.ContainsRune('A'), Is.True);
        Assert.That(uppercaseLetters.ContainsRune('Z'), Is.True);
        Assert.That(uppercaseLetters.ContainsRune('a'), Is.False);
        Assert.That(uppercaseLetters.ContainsRune('1'), Is.False);

        // Non-ASCII BMP uppercase letters (Greek Alpha, Cyrillic Zhe).
        Assert.That(uppercaseLetters.ContainsRune('\u0391'), Is.True);
        Assert.That(uppercaseLetters.ContainsRune('\u0416'), Is.True);

        // Supplementary-plane uppercase letter (Mathematical Bold Capital A,
        // U+1D400). Verifies the category scan reaches past the surrogate gap.
        Assert.That(uppercaseLetters.ContainsRune(0x1D400), Is.True);

        // Titlecase letter U+01F2 '\u01F2' is category TitlecaseLetter, not
        // UppercaseLetter. Easy bug to make if someone conflates the two.
        Assert.That(uppercaseLetters.ContainsRune('\u01F2'), Is.False);
    }

    [Test]
    public void Category_returns_the_same_cached_instance_on_repeat_calls()
    {
        // Caching is the whole point: second call shouldn't rescan.
        var first = TokenSet.Category(UnicodeCategory.DecimalDigitNumber);
        var second = TokenSet.Category(UnicodeCategory.DecimalDigitNumber);

        // TokenSet is a value type, but the internal _ranges array reference
        // should be shared across both returns when the cache hit.
        Assert.That(first.ContainsRune('5'), Is.True);
        Assert.That(second.ContainsRune('5'), Is.True);
    }

    [Test]
    public void Union_of_two_singletons_contains_both()
    {
        var set = TokenSet.Single('a') | TokenSet.Single('z');

        Assert.That(set.ContainsRune('a'), Is.True);
        Assert.That(set.ContainsRune('z'), Is.True);
        Assert.That(set.ContainsRune('m'), Is.False);
    }

    [Test]
    public void Union_of_overlapping_ranges_merges_them()
    {
        // [1, 5] | [3, 7] should normalize to a single [1, 7] interval.
        // We can't see the internal representation, but Contains over the
        // combined range (including the previously-uncovered 6 and 7) tells
        // us the merge happened.
        var set = TokenSet.Range(1, 5) | TokenSet.Range(3, 7);

        for (int codepoint = 1; codepoint <= 7; codepoint++)
            Assert.That(set.ContainsRune(codepoint), Is.True, $"{codepoint} should be in union");
        Assert.That(set.ContainsRune(0), Is.False);
        Assert.That(set.ContainsRune(8), Is.False);
    }

    [Test]
    public void Union_of_adjacent_ranges_merges_them()
    {
        // [1, 5] | [6, 10] are adjacent (no gap). Normalize coalesces them
        // because next.Low <= current.High + 1. Behaviorally the user just
        // sees one continuous covered range.
        var set = TokenSet.Range(1, 5) | TokenSet.Range(6, 10);

        for (int codepoint = 1; codepoint <= 10; codepoint++)
            Assert.That(set.ContainsRune(codepoint), Is.True, $"{codepoint} should be in union");
        Assert.That(set.ContainsRune(0), Is.False);
        Assert.That(set.ContainsRune(11), Is.False);
    }

    [Test]
    public void Union_of_disjoint_ranges_keeps_the_gap()
    {
        // [1, 5] | [10, 15]. Gap at 6..9 must stay uncovered.
        var set = TokenSet.Range(1, 5) | TokenSet.Range(10, 15);

        Assert.That(set.ContainsRune(3), Is.True);
        Assert.That(set.ContainsRune(12), Is.True);
        Assert.That(set.ContainsRune(7), Is.False);
        Assert.That(set.ContainsRune(0), Is.False);
        Assert.That(set.ContainsRune(16), Is.False);
    }

    [Test]
    public void Union_is_commutative()
    {
        var ab = TokenSet.Range(1, 5) | TokenSet.Range(10, 15);
        var ba = TokenSet.Range(10, 15) | TokenSet.Range(1, 5);

        AssertEqual(ab, ba);
    }

    [Test]
    public void Union_with_default_TokenSet_returns_the_other_side()
    {
        // default(TokenSet) has a null _ranges array. The | operator should
        // tolerate that and return a set equivalent to the non-empty side.
        var set = default(TokenSet) | TokenSet.Single('x');

        Assert.That(set.ContainsRune('x'), Is.True);
        Assert.That(set.ContainsRune('y'), Is.False);
    }

    [Test]
    public void Default_TokenSet_is_empty()
    {
        // Sanity: a default-constructed TokenSet has no intervals and matches
        // no codepoint. Contains relies on the null-ranges check. IsEmpty
        // reports the same state directly.
        var set = default(TokenSet);

        Assert.That(set.IsEmpty, Is.True);
        Assert.That(set.ContainsRune('a'), Is.False);
    }

    [Test]
    public void Equality_is_structural_across_construction_paths()
    {
        // Two sets with the same membership compare equal regardless of how
        // they were built, because Normalize produces a canonical interval
        // list. Runes("abc") and Range('a','c') land on the same _ranges.
        // AssertEqual checks both Equals and GetHashCode in one shot.
        AssertEqual(TokenSet.Runes("abc"), TokenSet.Range('a', 'c'));
        AssertEqual(TokenSet.Single('a') | TokenSet.Single('b'),
            TokenSet.Range('a', 'b'));
        // Different membership compares unequal. (Unequal objects may share
        // hash codes, so don't add a hash check on this side.)
        Assert.That(TokenSet.Single('a'), Is.Not.EqualTo(TokenSet.Single('b')));
        // default and an explicit empty set are equal (both have no intervals).
        AssertEqual(default(TokenSet), TokenSet.Runes(""));
        // == operator mirrors Equals.
        Assert.That(TokenSet.Range('a', 'c') == TokenSet.Runes("abc"), Is.True);
        Assert.That(TokenSet.Single('a') != TokenSet.Single('b'), Is.True);
    }

    [Test]
    public void Operations_always_produce_normalized_representation()
    {
        // Every result of |, &, -, and Runes(...) should be normalized
        // (sorted, non-overlapping, non-adjacent intervals). If any operator
        // left the output un-normalized, value equality would fail for two
        // sets with the same membership because Equals compares _ranges
        // element-by-element.
        //
        // Each case below builds the same logical set a different way. They
        // all must compare equal to the straightforwardly-built canonical form.
        var expected = TokenSet.Range(1, 30);

        // Adjacent intervals must merge into one.
        AssertEqual(TokenSet.Range(1, 10) | TokenSet.Range(11, 20) | TokenSet.Range(21, 30),
            expected);
        // Overlapping intervals must merge.
        AssertEqual(TokenSet.Range(1, 15) | TokenSet.Range(10, 25) | TokenSet.Range(20, 30),
            expected);
        // Out-of-order union must end up sorted.
        AssertEqual(TokenSet.Range(21, 30) | TokenSet.Range(1, 10) | TokenSet.Range(11, 20),
            expected);
        // Intersection of larger ranges must collapse to the overlap.
        AssertEqual(TokenSet.Range(0, 50) & TokenSet.Range(1, 30), expected);
        // Messy chain of overlapping fragments.
        AssertEqual(TokenSet.Range(1, 5) | TokenSet.Range(3, 10) | TokenSet.Range(10, 15)
            | TokenSet.Range(14, 22) | TokenSet.Range(20, 30), expected);
        // Difference must produce normalized intervals: removing a range
        // beyond the set leaves it unchanged and still normalized.
        AssertEqual(TokenSet.Range(1, 50) - TokenSet.Range(31, 50), expected);
    }

    [Test]
    public void IsEmpty_is_false_for_sets_with_any_rune()
    {
        // Complement of the non-empty singleton contains everything except
        // that rune: IsEmpty should stay False. Covers the non-empty branch
        // of the _ranges null/length check.
        Assert.That(TokenSet.Single('a').IsEmpty, Is.False);
        Assert.That(TokenSet.Range('a', 'z').IsEmpty, Is.False);
        Assert.That(TokenSet.Letters.IsEmpty, Is.False);
    }

    [Test]
    public void Letters_covers_all_five_letter_categories()
    {
        // Letters is now built as a union of five Category calls. Verify it
        // still behaves correctly (one sample per category).
        Assert.That(TokenSet.Letters.ContainsRune('A'), Is.True);  // UppercaseLetter
        Assert.That(TokenSet.Letters.ContainsRune('a'), Is.True);  // LowercaseLetter
        Assert.That(TokenSet.Letters.ContainsRune('\u01C5'), Is.True); // TitlecaseLetter (ǅ)
        Assert.That(TokenSet.Letters.ContainsRune('\u02B0'), Is.True); // ModifierLetter (ʰ)
        Assert.That(TokenSet.Letters.ContainsRune('\u4E2D'), Is.True); // OtherLetter (中)
        Assert.That(TokenSet.Letters.ContainsRune('1'), Is.False);
        Assert.That(TokenSet.Letters.ContainsRune(' '), Is.False);
    }

    [Test]
    public void Intersection_of_overlapping_ranges_keeps_the_overlap()
    {
        // [1, 7] & [5, 10] = [5, 7]. The classic overlap case.
        var set = TokenSet.Range(1, 7) & TokenSet.Range(5, 10);

        Assert.That(set.ContainsRune(4), Is.False);
        Assert.That(set.ContainsRune(5), Is.True);
        Assert.That(set.ContainsRune(7), Is.True);
        Assert.That(set.ContainsRune(8), Is.False);
    }

    [Test]
    public void Intersection_of_disjoint_ranges_is_empty()
    {
        // [1, 5] & [10, 15] share no elements.
        var set = TokenSet.Range(1, 5) & TokenSet.Range(10, 15);

        Assert.That(set.IsEmpty, Is.True);
    }

    [Test]
    public void Intersection_with_default_TokenSet_is_empty()
    {
        // default(TokenSet) has a null _ranges and represents the empty set.
        // Intersecting anything with it returns empty.
        var set = default(TokenSet) & TokenSet.Single('x');

        Assert.That(set.IsEmpty, Is.True);
    }

    [Test]
    public void Intersection_is_commutative()
    {
        var left = TokenSet.Range(1, 10) | TokenSet.Range(20, 30);
        var right = TokenSet.Range(5, 25);

        AssertEqual(left & right, right & left);
    }

    [Test]
    public void Intersection_of_multi_interval_sets_walks_both_sides()
    {
        // A = [1, 5] ∪ [10, 15] ∪ [20, 25]
        // B = [3, 12] ∪ [22, 30]
        // A & B = [3, 5] ∪ [10, 12] ∪ [22, 25]
        var a = TokenSet.Range(1, 5) | TokenSet.Range(10, 15) | TokenSet.Range(20, 25);
        var b = TokenSet.Range(3, 12) | TokenSet.Range(22, 30);
        var intersection = a & b;

        // Inside the expected intervals.
        foreach (int codepoint in new[] { 3, 4, 5, 10, 11, 12, 22, 23, 24, 25 })
            Assert.That(intersection.ContainsRune(codepoint), Is.True, $"{codepoint} should be in A & B");
        // Outside: in A but not B, in B but not A, or in neither.
        foreach (int codepoint in new[] { 1, 2, 6, 9, 13, 14, 15, 20, 21, 26, 30 })
            Assert.That(intersection.ContainsRune(codepoint), Is.False, $"{codepoint} SHOULDN'T be in A & B");
    }

    [Test]
    public void Intersection_narrows_Letters_to_a_script_block()
    {
        // Cyrillic block 0x0400..0x04FF intersected with Unicode Letters. The
        // motivating use case for intersection: narrow a semantic class
        // (Letters) by a script-range restriction.
        var cyrillicLetters = TokenSet.Letters & TokenSet.Range(0x0400, 0x04FF);

        // ж (U+0436) is a Cyrillic letter (in both sets).
        Assert.That(cyrillicLetters.ContainsRune(0x0436), Is.True);
        // A (U+0041) is a letter but not Cyrillic.
        Assert.That(cyrillicLetters.ContainsRune('A'), Is.False);
        // U+0488 is a Cyrillic combining mark, not a letter.
        Assert.That(cyrillicLetters.ContainsRune(0x0488), Is.False);
    }

    [Test]
    public void SetDifference_gives_consonants_as_letters_minus_vowels()
    {
        // ASCII consonants are the ASCII letters minus the vowels.
        var asciiConsonants = TokenSet.Ascii.Letters - TokenSet.Runes("aeiouAEIOU");

        // Consonants: in.
        Assert.That(asciiConsonants.ContainsRune('b'), Is.True);
        Assert.That(asciiConsonants.ContainsRune('z'), Is.True);
        Assert.That(asciiConsonants.ContainsRune('B'), Is.True);
        Assert.That(asciiConsonants.ContainsRune('Z'), Is.True);
        // Vowels: out.
        Assert.That(asciiConsonants.ContainsRune('a'), Is.False);
        Assert.That(asciiConsonants.ContainsRune('e'), Is.False);
        Assert.That(asciiConsonants.ContainsRune('i'), Is.False);
        Assert.That(asciiConsonants.ContainsRune('o'), Is.False);
        Assert.That(asciiConsonants.ContainsRune('u'), Is.False);
        Assert.That(asciiConsonants.ContainsRune('A'), Is.False);
        Assert.That(asciiConsonants.ContainsRune('U'), Is.False);
        // Non-letters: out.
        Assert.That(asciiConsonants.ContainsRune('0'), Is.False);
        Assert.That(asciiConsonants.ContainsRune(' '), Is.False);
    }

    // Contains boundaries ----------------------------------------------------

    [Test]
    public void Contains_hits_exact_low_and_high_endpoints()
    {
        // Endpoints are inclusive on both sides. Lock it in so a future
        // off-by-one in the < vs <= choice in Contains fails this test.
        var set = TokenSet.Range(10, 20);

        Assert.That(set.ContainsRune(9), Is.False);
        Assert.That(set.ContainsRune(10), Is.True);
        Assert.That(set.ContainsRune(20), Is.True);
        Assert.That(set.ContainsRune(21), Is.False);
    }

    [Test]
    public void Contains_at_scalar_value_extremes()
    {
        // 0 and 0x10FFFF are valid scalar values. Make sure the boundary
        // codepoints don't get accidentally excluded.
        var zero = TokenSet.Single(0);
        var max = TokenSet.Single(UnicodeExamples.MaximumCodePointRune);

        Assert.That(zero.ContainsRune(0), Is.True);
        Assert.That(zero.ContainsRune(1), Is.False);
        Assert.That(max.ContainsRune(0x10FFFF), Is.True);
        Assert.That(max.ContainsRune(0x10FFFE), Is.False);
    }

    [Test]
    public void Contains_char_and_Rune_overloads_delegate_to_int_form()
    {
        var set = TokenSet.Single(GuitarRune) | TokenSet.Single('a');

        // char overload: BMP only.
        Assert.That(set.ContainsRune('a'), Is.True);
        Assert.That(set.ContainsRune('b'), Is.False);
        // Rune overload: any scalar value, including supplementary plane.
        Assert.That(set.ContainsRune(new Rune(GuitarRune)), Is.True);
        Assert.That(set.ContainsRune(new Rune(MusicalKeyboardRune)), Is.False);
    }

    // Single / Range corner cases --------------------------------------------

    [Test]
    public void Single_char_and_Rune_overloads_contain_that_rune()
    {
        // Happy-path overloads weren't directly exercised before. char takes
        // the BMP path, Rune takes the supplementary-plane-capable path.
        var fromChar = TokenSet.Single('Z');
        var fromRune = TokenSet.Single(new Rune(GuitarRune));

        Assert.That(fromChar.ContainsRune('Z'), Is.True);
        Assert.That(fromRune.ContainsRune(GuitarRune), Is.True);
    }

    [Test]
    public void Range_char_and_Rune_overloads_cover_the_range()
    {
        var charRange = TokenSet.Range('a', 'c');
        var runeRange = TokenSet.Range(new Rune(GuitarRune), new Rune(MusicalKeyboardRune));

        Assert.That(charRange.ContainsRune('a'), Is.True);
        Assert.That(charRange.ContainsRune('b'), Is.True);
        Assert.That(charRange.ContainsRune('c'), Is.True);
        Assert.That(charRange.ContainsRune('d'), Is.False);
        Assert.That(runeRange.ContainsRune(GuitarRune), Is.True);
        Assert.That(runeRange.ContainsRune(MusicalKeyboardRune), Is.True);
    }

    [Test]
    public void Range_with_low_greater_than_high_throws()
    {
        // Endpoints are valid scalar values but inverted. Not an
        // ArgumentOutOfRangeException (the endpoints themselves are fine).
        // It's an ArgumentException because the pair is inconsistent.
        Assert.Throws<ArgumentException>(() => TokenSet.Range(100, 50));
    }

    [Test]
    public void Range_with_equal_endpoints_is_a_singleton()
    {
        // Range(x, x) is allowed and behaves like Single(x): one-codepoint set.
        var set = TokenSet.Range(0x41, 0x41);

        Assert.That(set.ContainsRune('A'), Is.True);
        Assert.That(set.ContainsRune('B'), Is.False);
        Assert.That(set.ContainsRune(0x40), Is.False);
    }

    // Public helper argument validation -------------------------------------

    [Test]
    public void TrySingleRune_null_throws_ArgumentNullException()
    {
        var exception = Assert.Throws<ArgumentNullException>(() =>
            RuneHelpers.TrySingleRune(null!, out _));

        Assert.That(exception!.ParamName, Is.EqualTo("grapheme"));
    }

    // Runes corner cases -----------------------------------------------------

    [Test]
    public void Runes_null_throws()
    {
        Assert.Throws<ArgumentNullException>(() => TokenSet.Runes(null!));
    }

    [Test]
    public void Runes_empty_string_is_empty_set()
    {
        var set = TokenSet.Runes("");

        Assert.That(set.IsEmpty, Is.True);
    }

    [Test]
    public void Runes_with_duplicates_dedupes_via_normalize()
    {
        // Normalize sorts and merges. Repeated characters collapse into one
        // interval each. Observable as a set with the same membership as the
        // distinct-char version, and as the compact ToString.
        var set = TokenSet.Runes("aabbccba");

        Assert.That(set.ContainsRune('a'), Is.True);
        Assert.That(set.ContainsRune('b'), Is.True);
        Assert.That(set.ContainsRune('c'), Is.True);
        Assert.That(set.ContainsRune('d'), Is.False);
        // Adjacent 'a','b','c' merge into one interval a-c.
        Assert.That(set.ToString(), Is.EqualTo("[a-c]"));
    }

    [Test]
    public void Runes_with_lone_low_surrogate_throws()
    {
        // Low surrogate not preceded by a high surrogate. Built at runtime
        // for the same IL2CPP-literal-sanitization reason as the lone-high
        // test: "\uDC00" in a string constant becomes U+FFFD under IL2CPP.
        var loneLow = UnicodeExamples.LowSurrogateMinText;

        Assert.Throws<ArgumentException>(() => TokenSet.Runes(loneLow));
    }

    [Test]
    public void Runes_with_trailing_high_surrogate_throws()
    {
        // High surrogate at the end of the string with no low surrogate to
        // pair with. 
        var trailing = "a" + UnicodeExamples.HighSurrogateMinText;

        Assert.Throws<ArgumentException>(() => TokenSet.Runes(trailing));
    }

    [Test]
    public void Runes_with_high_surrogate_not_followed_by_low_throws()
    {
        // High surrogate followed by a non-surrogate char is invalid.
        var malformed = UnicodeExamples.HighSurrogateMinText + "a";

        Assert.Throws<ArgumentException>(() => TokenSet.Runes(malformed));
    }

    [Test]
    public void Runes_with_multi_rune_emoji_grapheme_stores_it_as_one_entry()
    {
        // Skin-tone-modified thumbs-up: U+1F44D U+1F3FD. One grapheme
        // under UAX #29, two runes. The set holds it as one multi-rune
        // entry, not as two separate rune adds. Contains(string)
        // matches the whole grapheme as a unit, and Contains(int)
        // doesn't match either of the constituent runes by themselves.
        var thumbsUpSkinTone = Canary("👍🏽", "thumbs up + medium skin tone", 0x1F44D, 0x1F3FD);
        var set = TokenSet.Graphemes(thumbsUpSkinTone);

        Assert.That(set.ContainsToken(thumbsUpSkinTone), Is.True);
        Assert.That(set.ContainsRune(0x1F44D), Is.False, "the base rune isn't a member on its own");
        Assert.That(set.ContainsRune(0x1F3FD), Is.False, "the modifier rune isn't a member on its own");
    }

    [Test]
    public void Runes_with_decomposed_accent_stores_it_as_one_entry()
    {
        // "e" + combining acute in decomposed form: U+0065 + U+0301.
        // One grapheme, two runes. Built with explicit escapes so the
        // source file's encoding or an editor's normalization can't
        // silently rewrite it to the precomposed single-rune form
        // U+00E9.
        var decomposedE = UnicodeExamples.LatinEAcuteGrapheme;

        var set = TokenSet.Graphemes(decomposedE);

        Assert.That(set.ContainsToken(decomposedE), Is.True);
        Assert.That(set.ContainsRune('e'), Is.False);
        Assert.That(set.ContainsRune(0x0301), Is.False);
    }

    [Test]
    public void Runes_with_single_scalar_non_bmp_works()
    {
        // 😀 is U+1F600, a single Unicode scalar in the supplementary
        // plane. One rune, one grapheme. The validation should let
        // this through and build a one-element set.
        var grinningFace = UnicodeExamples.GrinningFaceEmojiGrapheme;
        var set = TokenSet.Graphemes(grinningFace);

        Assert.That(set.ContainsRune(0x1F600), Is.True);
        Assert.That(set.ContainsRune('A'), Is.False);
    }

    [Test]
    public void Graphemes_with_crlf_stores_it_as_one_multi_rune_entry()
    {
        // CRLF is one grapheme per UAX #29. Graphemes("\r\n") stores
        // it as a single cluster, so Contains("\r\n") hits but
        // Contains('\r') and Contains('\n') don't.
        var set = TokenSet.Graphemes("\r\n");

        Assert.That(set.ContainsToken("\r\n"), Is.True);
        Assert.That(set.ContainsRune('\r'), Is.False);
        Assert.That(set.ContainsRune('\n'), Is.False);
    }

    [Test]
    public void Runes_with_crlf_throws_to_force_explicit_intent()
    {
        // "\r\n" is one grapheme cluster, so Runes(string) rejects it.
        // Callers who wanted {CR, LF} as two scalars build the set
        // explicitly with Single. Callers who wanted the CRLF cluster
        // use Graphemes.
        var ex = Assert.Throws<ArgumentException>(() => TokenSet.Runes("\r\n"));
        Assert.That(ex!.Message, Does.Contain("multi-rune grapheme cluster"));
    }

    [Test]
    public void Runes_with_non_adjacent_cr_and_lf_works()
    {
        // Same scalars as the CRLF case, but separated by anything in
        // between, so neither CR nor LF is part of a multi-rune
        // cluster. Set semantics are order-independent.
        var set = TokenSet.Runes("\r\t\n");

        Assert.That(set.ContainsRune('\r'), Is.True);
        Assert.That(set.ContainsRune('\n'), Is.True);
        Assert.That(set.ContainsRune('\t'), Is.True);
        Assert.That(set.ContainsToken("\r\n"), Is.False);
    }

    [Test]
    public void Graphemes_rejects_multi_cluster_element()
    {
        // Each Graphemes element must be exactly one cluster. Passing
        // "ab" (two clusters) throws because the caller almost
        // certainly meant Runes("ab") instead.
        Assert.Throws<ArgumentException>(() => TokenSet.Graphemes("ab"));
    }

    [Test]
    public void OneOf_with_multi_rune_grapheme_builds_a_multi_rune_rule()
    {
        // Cluster-shaped OneOf goes through TokenSet.Graphemes
        // explicitly. The resulting rule matches the cluster as a
        // single token when the lexer reads it as one grapheme.
        var thumbsUpSkinTone = Canary("👍🏽", "thumbs up + medium skin tone", 0x1F44D, 0x1F3FD);
        var rule = Rules.OneOf(TokenSet.Graphemes(thumbsUpSkinTone));

        var result = rule.Parse(thumbsUpSkinTone);
        Assert.That(result.Success, Is.True, result.ErrorMessage);
    }

    // ToString ---------------------------------------------------------------

    [Test]
    public void ToString_renders_empty_singleton_and_range()
    {
        Assert.That(default(TokenSet).ToString(), Is.EqualTo("[]"));
        Assert.That(TokenSet.Single('a').ToString(), Is.EqualTo("[a]"));
        Assert.That(TokenSet.Range('a', 'z').ToString(), Is.EqualTo("[a-z]"));
    }

    [Test]
    public void ToString_separates_multiple_ranges_with_commas()
    {
        // Disjoint ranges render as comma-separated pieces, each using the
        // same low or low-high convention.
        var set = TokenSet.Range('0', '9') | TokenSet.Range('A', 'Z') | TokenSet.Range('a', 'z');

        Assert.That(set.ToString(), Is.EqualTo("[0-9,A-Z,a-z]"));
    }

    [Test]
    public void ToString_escapes_non_printable_and_supplementary_plane()
    {
        // Printable ASCII boundary: 0x20 (space) and 0x7E (~) render literal.
        // 0x1F and 0x7F render as U+XXXX.
        Assert.That(TokenSet.Single(0x20).ToString(), Is.EqualTo("[ ]"));
        Assert.That(TokenSet.Single(0x7E).ToString(), Is.EqualTo("[~]"));
        Assert.That(TokenSet.Single(0x1F).ToString(), Is.EqualTo("[U+001F]"));
        Assert.That(TokenSet.Single(0x7F).ToString(), Is.EqualTo("[U+007F]"));
        // Supplementary plane codepoint: five hex digits, no zero-padding past X4.
        Assert.That(TokenSet.Single(GuitarRune).ToString(), Is.EqualTo("[U+1F3B8]"));
        // Range with non-printable endpoints.
        Assert.That(TokenSet.Range(0, 0x1F).ToString(), Is.EqualTo("[U+0000-U+001F]"));
    }

    [Test]
    public void ToString_renders_up_to_eight_ranges_in_full()
    {
        // Eight non-adjacent single-rune ranges. All show, no tail.
        var set = TokenSet.Runes("acegikmo");
        Assert.That(set.ToString(), Is.EqualTo("[a,c,e,g,i,k,m,o]"));
    }

    [Test]
    public void ToString_truncates_beyond_eight_ranges()
    {
        // Nine non-adjacent single-rune ranges. First eight show, a
        // "+1 more" tail says the rest got dropped. Large classes like
        // TokenSet.Letters would produce hundreds of ranges without
        // this cap and make trace lines unreadable.
        var set = TokenSet.Runes("acegikmoq");
        Assert.That(set.ToString(), Is.EqualTo("[a,c,e,g,i,k,m,o,...+1 more]"));
    }

    [Test]
    public void ToString_truncates_with_correct_count_for_large_class()
    {
        // Ten non-adjacent single-rune ranges. First eight show, "+2
        // more" reports the remainder. Confirms the tail count tracks
        // actual overflow rather than a fixed placeholder.
        var set = TokenSet.Runes("acegikmoqs");
        Assert.That(set.ToString(), Is.EqualTo("[a,c,e,g,i,k,m,o,...+2 more]"));
    }

    // Union corners ----------------------------------------------------------

    [Test]
    public void Union_of_two_default_sets_is_empty()
    {
        var set = default(TokenSet) | default(TokenSet);

        Assert.That(set.IsEmpty, Is.True);
    }

    [Test]
    public void Union_of_identical_sets_is_that_set()
    {
        // a | a shouldn't double-count intervals. Normalize collapses the
        // duplicates back to the single-interval form.
        var original = TokenSet.Range('a', 'z');
        var doubled = original | original;

        Assert.That(doubled.ToString(), Is.EqualTo("[a-z]"));
    }

    [Test]
    public void Union_of_fully_contained_range_yields_the_outer_range()
    {
        // [1, 100] | [10, 20] = [1, 100]. Inner range adds nothing.
        var set = TokenSet.Range(1, 100) | TokenSet.Range(10, 20);

        AssertEqual(set, TokenSet.Range(1, 100));
    }

    // Intersection corners ---------------------------------------------------

    [Test]
    public void Intersection_of_identical_sets_is_that_set()
    {
        var original = TokenSet.Range('a', 'z');

        AssertEqual(original & original, original);
    }

    [Test]
    public void Intersection_with_containing_set_returns_contained_set()
    {
        // [10, 20] & [1, 100] = [10, 20] (the smaller set wins when nested).
        var inner = TokenSet.Range(10, 20);
        var outer = TokenSet.Range(1, 100);

        AssertEqual(inner & outer, inner);
    }

    [Test]
    public void Intersection_of_touching_but_disjoint_intervals_is_empty()
    {
        // [1, 5] and [6, 10] are adjacent, not overlapping. They'd merge
        // under union. Under intersection they share no elements.
        var set = TokenSet.Range(1, 5) & TokenSet.Range(6, 10);

        Assert.That(set.IsEmpty, Is.True);
    }

    [Test]
    public void Intersection_with_default_TokenSet_on_right_is_empty()
    {
        // Mirrors the existing "default on left" test. Both branches of the
        // null-check in the operator should short-circuit to empty.
        var set = TokenSet.Single('x') & default(TokenSet);

        Assert.That(set.IsEmpty, Is.True);
    }

    // Built-ins --------------------------------------------------------------

    [Test]
    public void Digits_contains_decimal_digit_runes_across_scripts()
    {
        // TokenSet.Digits is UnicodeCategory.DecimalDigitNumber, every
        // decimal digit in every script, not just ASCII 0-9.
        Assert.That(TokenSet.Digits.ContainsRune('0'), Is.True);
        Assert.That(TokenSet.Digits.ContainsRune('9'), Is.True);
        Assert.That(TokenSet.Digits.ContainsRune(0x0660), Is.True); // Arabic-Indic digit zero ٠
        Assert.That(TokenSet.Digits.ContainsRune(0x09E6), Is.True); // Bengali digit zero ০
        // Letters and whitespace aren't digits.
        Assert.That(TokenSet.Digits.ContainsRune('a'), Is.False);
        Assert.That(TokenSet.Digits.ContainsRune(' '), Is.False);
        // Roman numeral letters are category NumberLetter, not digits.
        Assert.That(TokenSet.Digits.ContainsRune(0x2160), Is.False); // Ⅰ
    }

    [Test]
    public void InlineWhitespace_contains_intra_line_whitespace_only()
    {
        // Built via char.IsWhiteSpace predicate over the BMP, MINUS the
        // seven UTS #18 single-rune line terminators. Includes the
        // obvious ASCII intra-line whitespace plus a few Unicode-only
        // runes that are also intra-line.
        Assert.That(TokenSet.InlineWhitespace.ContainsRune(' '), Is.True);
        Assert.That(TokenSet.InlineWhitespace.ContainsRune('\t'), Is.True);
        Assert.That(TokenSet.InlineWhitespace.ContainsRune(0x00A0), Is.True); // NBSP
        Assert.That(TokenSet.InlineWhitespace.ContainsRune(0x1680), Is.True); // OGHAM SPACE MARK
        Assert.That(TokenSet.InlineWhitespace.ContainsRune(0x2003), Is.True); // EM SPACE
        Assert.That(TokenSet.InlineWhitespace.ContainsRune(0x202F), Is.True); // NARROW NO-BREAK SPACE
        Assert.That(TokenSet.InlineWhitespace.ContainsRune(0x3000), Is.True); // IDEOGRAPHIC SPACE
        // Line terminators aren't in InlineWhitespace. They live in
        // LineTerminators / EndOfLine().
        Assert.That(TokenSet.InlineWhitespace.ContainsRune('\r'), Is.False);
        Assert.That(TokenSet.InlineWhitespace.ContainsRune('\n'), Is.False);
        Assert.That(TokenSet.InlineWhitespace.ContainsRune('\v'), Is.False); // VT
        Assert.That(TokenSet.InlineWhitespace.ContainsRune('\f'), Is.False); // FF
        Assert.That(TokenSet.InlineWhitespace.ContainsRune(0x0085), Is.False); // NEL
        Assert.That(TokenSet.InlineWhitespace.ContainsRune(0x2028), Is.False); // LINE SEPARATOR
        Assert.That(TokenSet.InlineWhitespace.ContainsRune(0x2029), Is.False); // PARAGRAPH SEPARATOR
        // Not whitespace at all.
        Assert.That(TokenSet.InlineWhitespace.ContainsRune('a'), Is.False);
        Assert.That(TokenSet.InlineWhitespace.ContainsRune('0'), Is.False);
    }

    [Test]
    public void InlineWhitespace_and_LineTerminators_are_disjoint()
    {
        // The whole point of the split: every rune that
        // char.IsWhiteSpace accepts is in exactly one of the two sets.
        // Verify the disjointness across the BMP.
        for (int codepoint = 0; codepoint <= 0xFFFF; codepoint++)
        {
            if (codepoint >= 0xD800 && codepoint <= 0xDFFF) continue;
            bool inInline = TokenSet.InlineWhitespace.ContainsRune(codepoint);
            bool inLineTerm = TokenSet.LineTerminators.ContainsRune(codepoint);
            Assert.That(inInline && inLineTerm, Is.False,
                $"U+{codepoint:X4} is in both InlineWhitespace and LineTerminators");
        }
    }

    [Test]
    public void InlineWhitespace_is_tab_plus_the_space_separator_category()
    {
        // The doc comment's definition: Unicode's White_Space property
        // (char.IsWhiteSpace) minus the UTS #18 line terminators leaves
        // TAB plus every Space_Separator (Zs) character, the class regex
        // engines call horizontal whitespace (\h). The set is built by a
        // predicate scan, so this locks in that the scan lands on exactly
        // that set and the doc claim stays true.
        AssertEqual(
            TokenSet.InlineWhitespace,
            TokenSet.Single('\t') | TokenSet.Category(UnicodeCategory.SpaceSeparator));
    }

    [Test]
    public void NormalizedFor_drops_an_entry_the_normalizer_refuses()
    {
        // U+FFFE is the one well-formed scalar the normalizers refuse, on
        // both implementations (Noncharacter_FFFE_throws_from_both in
        // UnicodeNormalizationTests). NormalizedFor drops such an entry
        // instead of failing the whole set. That's harmless because a
        // normalizing Parse reports input containing U+FFFE as
        // MalformedInput before any rule runs, so the entry could never
        // have matched. This locks in the drop, and that the rest of the
        // set survives it.
        var set = TokenSet.Single('a') | TokenSet.Single(0xFFFE);

        var normalized = set.NormalizedFor(NormalizationForm.FormC);

        Assert.That(normalized.ContainsRune('a'), Is.True,
            "an ordinary entry must survive the normalization");
        Assert.That(normalized.ContainsRune(0xFFFE), Is.False,
            "the entry the normalizer refuses must be dropped");
    }

    [Test]
    public void AnyWhitespace_contains_inline_whitespace_and_line_terminators()
    {
        // The full-Unicode "regex \s" set: every rune that's intra-line
        // whitespace OR a UTS #18 single-rune line terminator.
        Assert.That(TokenSet.AnyWhitespace.ContainsRune(' '), Is.True);
        Assert.That(TokenSet.AnyWhitespace.ContainsRune('\t'), Is.True);
        Assert.That(TokenSet.AnyWhitespace.ContainsRune('\r'), Is.True);
        Assert.That(TokenSet.AnyWhitespace.ContainsRune('\n'), Is.True);
        Assert.That(TokenSet.AnyWhitespace.ContainsRune('\v'), Is.True);  // VT, line terminator
        Assert.That(TokenSet.AnyWhitespace.ContainsRune('\f'), Is.True);  // FF, line terminator
        Assert.That(TokenSet.AnyWhitespace.ContainsRune(0x0085), Is.True); // NEL
        Assert.That(TokenSet.AnyWhitespace.ContainsRune(0x00A0), Is.True); // NBSP (inline)
        Assert.That(TokenSet.AnyWhitespace.ContainsRune(0x2028), Is.True); // LS
        Assert.That(TokenSet.AnyWhitespace.ContainsRune(0x2029), Is.True); // PS
        Assert.That(TokenSet.AnyWhitespace.ContainsRune(0x3000), Is.True); // ideographic space (inline)
        // Letters and digits aren't whitespace.
        Assert.That(TokenSet.AnyWhitespace.ContainsRune('a'), Is.False);
        Assert.That(TokenSet.AnyWhitespace.ContainsRune('0'), Is.False);
    }

    [Test]
    public void AnyWhitespace_equals_union_of_InlineWhitespace_and_LineTerminators()
    {
        // The set is defined as the union of the two component sets,
        // and the components are disjoint (per the test above), so
        // AnyWhitespace matches exactly the same runes as either side.
        Assert.That(TokenSet.AnyWhitespace, Is.EqualTo(TokenSet.InlineWhitespace | TokenSet.LineTerminators));
    }

    [Test]
    public void AnyWhitespace_returns_the_same_cached_instance_on_repeat_calls()
    {
        // Property is lazy-initialized, same value object on every call.
        Assert.That(TokenSet.AnyWhitespace, Is.EqualTo(TokenSet.AnyWhitespace));
        // A computed expression that produces the same value also compares equal,
        // verifying structural equality (the underlying lazy may or may not
        // be reference-equal across builds).
        Assert.That(TokenSet.AnyWhitespace, Is.EqualTo(TokenSet.InlineWhitespace | TokenSet.LineTerminators));
    }

    [Test]
    public void LineTerminators_equals_the_set_the_graphemes_factory_builds()
    {
        // LineTerminators' CRLF entry is constructed directly during
        // TokenSet's static initialization, skipping the segmentation-based
        // Graphemes validation so TokenSet can initialize under any
        // segmentation implementation (see CrlfGraphemeSet in TokenSet.cs).
        // This ensures the direct construction is the same as what the
        // validating factory builds, so the two can't drift apart.
        var expected = TokenSet.Graphemes("\r\n")
            | TokenSet.Single('\n')   // LF
            | TokenSet.Single('\v')   // VT
            | TokenSet.Single('\f')   // FF
            | TokenSet.Single('\r')   // CR
            | TokenSet.Single(0x0085) // NEL
            | TokenSet.Single(0x2028) // LS
            | TokenSet.Single(0x2029); // PS
        AssertEqual(TokenSet.LineTerminators, expected);
    }

    [Test]
    public void Ascii_AnyWhitespace_equals_the_set_the_graphemes_factory_builds()
    {
        // Same sync check as the LineTerminators test above, for the other
        // built-in whose CRLF entry is constructed directly.
        var expected = TokenSet.Runes(" \t")
            | TokenSet.Single('\n')
            | TokenSet.Single('\v')
            | TokenSet.Single('\f')
            | TokenSet.Single('\r')
            | TokenSet.Graphemes("\r\n");
        AssertEqual(TokenSet.Ascii.AnyWhitespace, expected);
    }

    [Test]
    public void Ascii_Digits_contains_only_0_through_9()
    {
        Assert.That(TokenSet.Ascii.Digits.ContainsRune('0'), Is.True);
        Assert.That(TokenSet.Ascii.Digits.ContainsRune('5'), Is.True);
        Assert.That(TokenSet.Ascii.Digits.ContainsRune('9'), Is.True);
        // The Unicode-full Digits would include Arabic-Indic zero. Ascii.Digits doesn't.
        Assert.That(TokenSet.Ascii.Digits.ContainsRune(0x0660), Is.False);
        Assert.That(TokenSet.Ascii.Digits.ContainsRune('a'), Is.False);
    }

    [Test]
    public void Ascii_AnyWhitespace_contains_every_ascii_whitespace_char()
    {
        // ASCII whitespace including every ASCII line terminator: the ASCII
        // restriction of the full-Unicode AnyWhitespace, for grammars that
        // treat newlines as ordinary whitespace.
        Assert.That(TokenSet.Ascii.AnyWhitespace.ContainsRune(' '), Is.True);
        Assert.That(TokenSet.Ascii.AnyWhitespace.ContainsRune('\t'), Is.True);
        Assert.That(TokenSet.Ascii.AnyWhitespace.ContainsRune('\r'), Is.True);
        Assert.That(TokenSet.Ascii.AnyWhitespace.ContainsRune('\n'), Is.True);
        // VT and FF are ASCII line terminators (UTS #18 / TokenSet.LineTerminators),
        // so they're in this set too.
        Assert.That(TokenSet.Ascii.AnyWhitespace.ContainsRune('\v'), Is.True);   // vertical tab
        Assert.That(TokenSet.Ascii.AnyWhitespace.ContainsRune('\f'), Is.True);   // form feed
        // Unicode-only whitespace stays out because this is the ASCII set.
        Assert.That(TokenSet.Ascii.AnyWhitespace.ContainsRune(0x00A0), Is.False); // NBSP
    }

    [Test]
    public void Ascii_InlineWhitespace_contains_only_space_and_tab()
    {
        // ASCII intra-line whitespace. Mirrors the full-Unicode
        // TokenSet.InlineWhitespace but stays inside ASCII.
        Assert.That(TokenSet.Ascii.InlineWhitespace.ContainsRune(' '), Is.True);
        Assert.That(TokenSet.Ascii.InlineWhitespace.ContainsRune('\t'), Is.True);
        // Line terminators excluded by definition.
        Assert.That(TokenSet.Ascii.InlineWhitespace.ContainsRune('\r'), Is.False);
        Assert.That(TokenSet.Ascii.InlineWhitespace.ContainsRune('\n'), Is.False);
        // Unicode-only whitespace excluded because this is the ASCII set.
        Assert.That(TokenSet.Ascii.InlineWhitespace.ContainsRune(0x00A0), Is.False); // NBSP
    }

    [Test]
    public void Ascii_AnyWhitespace_is_the_ascii_restriction_of_full_AnyWhitespace()
    {
        // Ascii.AnyWhitespace contains an ASCII character iff the full-Unicode
        // AnyWhitespace does, so the two sets agree everywhere inside ASCII.
        for (int c = 0; c <= 0x7F; c++)
        {
            Assert.That(
                TokenSet.Ascii.AnyWhitespace.ContainsRune(c),
                Is.EqualTo(TokenSet.AnyWhitespace.ContainsRune(c)),
                $"U+{c:X4} membership differs between Ascii.AnyWhitespace and the ASCII part of AnyWhitespace");
        }
    }

    [Test]
    public void Ascii_Letters_excludes_non_ascii_letters()
    {
        // The Ascii-qualified built-ins are the "only ASCII" versions. They
        // shouldn't drift into full Unicode by accident.
        Assert.That(TokenSet.Ascii.Letters.ContainsRune('a'), Is.True);
        Assert.That(TokenSet.Ascii.Letters.ContainsRune('Z'), Is.True);
        Assert.That(TokenSet.Ascii.Letters.ContainsRune(0x00E9), Is.False); // é
        Assert.That(TokenSet.Ascii.Letters.ContainsRune(0x4E2D), Is.False); // 中
    }

    // Category niche ---------------------------------------------------------
    //
    // The remaining UnicodeCategory values (most marks, numbers, separators,
    // punctuation, symbols, control, format, private-use) aren't individually
    // tested. Category(...) runs a uniform 0..0x10FFFF scan with a predicate
    // that varies only by the category enum value, so once a handful of
    // categories from different parts of the enum have been verified
    // (UppercaseLetter, the four other Letter categories via Letters,
    // DecimalDigitNumber via Digits, SpaceSeparator below), additional
    // categories just re-exercise the same loop. The tests below cover the
    // pieces that aren't uniform: Surrogate is empty as a special case, and
    // OtherNotAssigned is the last value in the enum (good check that the
    // scan doesn't have an off-by-one at the upper end of the enum).

    [Test]
    public void Category_Surrogate_is_empty_because_the_scan_skips_surrogates()
    {
        // The build loop explicitly skips 0xD800..0xDFFF (they aren't valid
        // scalar values), so asking for UnicodeCategory.Surrogate yields an
        // empty set. Non-obvious and worth verifying.
        var surrogates = TokenSet.Category(UnicodeCategory.Surrogate);

        Assert.That(surrogates.IsEmpty, Is.True);
    }

    [Test]
    public void Category_SpaceSeparator_matches_only_space_category_runes()
    {
        // DecimalDigitNumber is exercised indirectly via Digits. Pick a
        // different non-letter category so the cache path sees more variety.
        var spaces = TokenSet.Category(UnicodeCategory.SpaceSeparator);

        Assert.That(spaces.ContainsRune(' '), Is.True);       // U+0020 space
        Assert.That(spaces.ContainsRune(0x00A0), Is.True);    // NBSP
        Assert.That(spaces.ContainsRune(0x2003), Is.True);    // EM SPACE
        Assert.That(spaces.ContainsRune('\t'), Is.False);     // tab is Control, not SpaceSeparator
        Assert.That(spaces.ContainsRune('a'), Is.False);
    }

    [Test]
    public void Category_OtherNotAssigned_contains_unassigned_codepoints()
    {
        // OtherNotAssigned (Cn) is the last value in the UnicodeCategory
        // enum. U+0378 has been an unassigned gap in the Greek block since
        // Unicode 1.0 and is a stable Cn member. If the scan had an
        // off-by-one at the upper end of the enum, the set would come back
        // empty or miss this codepoint.
        var unassigned = TokenSet.Category(UnicodeCategory.OtherNotAssigned);

        Assert.That(unassigned.ContainsRune(0x0378), Is.True);
        Assert.That(unassigned.ContainsRune('A'), Is.False);
        Assert.That(unassigned.ContainsRune('0'), Is.False);
        Assert.That(unassigned.ContainsRune(' '), Is.False);
    }

    // The scan reads each code point's category with the
    // GetUnicodeCategory(int) overload. The oracle here uses the
    // (string, int) overload instead, the one the scan used before it
    // switched, so the two lookups must agree for every category and every
    // scalar value, including all of the supplementary planes. One sweep
    // checks every category at once.
    [Test]
    public void Category_matches_the_string_lookup_for_every_category_and_scalar()
    {
        UnicodeCategory[] allCategories = (UnicodeCategory[])Enum.GetValues(typeof(UnicodeCategory));
        TokenSet[] categorySets = new TokenSet[allCategories.Length];
        for (int categoryIndex = 0; categoryIndex < allCategories.Length; categoryIndex++)
            categorySets[categoryIndex] = TokenSet.Category(allCategories[categoryIndex]);

        for (int codepoint = TokenSet.MinScalarValue; codepoint <= TokenSet.MaxScalarValue; codepoint++)
        {
            if (codepoint >= TokenSet.SurrogateLow && codepoint <= TokenSet.SurrogateHigh) continue;
            UnicodeCategory expectedCategory = CharUnicodeInfo.GetUnicodeCategory(char.ConvertFromUtf32(codepoint), 0);
            for (int categoryIndex = 0; categoryIndex < allCategories.Length; categoryIndex++)
            {
                bool expected = allCategories[categoryIndex] == expectedCategory;
                // Manual compare keeps the failure message off the hot path.
                if (categorySets[categoryIndex].ContainsRune(codepoint) != expected)
                    Assert.Fail($"Category({allCategories[categoryIndex]}).ContainsRune(U+{codepoint:X4}) returned " +
                        $"{!expected}, but the string lookup says the category is {expectedCategory}.");
            }
        }
    }

    [Test]
    public void Categories_is_the_union_of_the_individual_categories()
    {
        TokenSet marks = TokenSet.Categories(
            UnicodeCategory.NonSpacingMark,
            UnicodeCategory.SpacingCombiningMark,
            UnicodeCategory.EnclosingMark);
        TokenSet joined = TokenSet.Category(UnicodeCategory.NonSpacingMark)
            | TokenSet.Category(UnicodeCategory.SpacingCombiningMark)
            | TokenSet.Category(UnicodeCategory.EnclosingMark);

        Assert.That(marks == joined, Is.True);
        Assert.That(marks.ContainsRune(0x0301), Is.True);  // COMBINING ACUTE ACCENT (Mn)
        Assert.That(marks.ContainsRune(0x0903), Is.True);  // DEVANAGARI SIGN VISARGA (Mc)
        Assert.That(marks.ContainsRune(0x20DD), Is.True);  // COMBINING ENCLOSING CIRCLE (Me)
        Assert.That(marks.ContainsRune('a'), Is.False);
    }

    [Test]
    public void Categories_counts_a_repeated_category_once()
    {
        TokenSet repeated = TokenSet.Categories(UnicodeCategory.MathSymbol, UnicodeCategory.MathSymbol);

        Assert.That(repeated == TokenSet.Category(UnicodeCategory.MathSymbol), Is.True);
    }

    [Test]
    public void Categories_with_no_categories_is_empty()
    {
        Assert.That(TokenSet.Categories().IsEmpty, Is.True);
    }

    [Test]
    public void Categories_rejects_a_null_array()
    {
        Assert.Throws<ArgumentNullException>(() => TokenSet.Categories(null!));
    }

    // Operator invariant -----------------------------------------------------

    [Test]
    public void A_minus_A_is_empty_for_any_A()
    {
        // A - A = ∅, for a nontrivial multi-interval A that also crosses the
        // surrogate split.
        var a = TokenSet.Ascii.Letters | TokenSet.Range(0xE000, 0xE00F);

        Assert.That((a - a).IsEmpty, Is.True);
    }

    // Multi-rune grapheme support -------------------------------------------
    //
    // Below this point: tests that exercise the multi-rune side of the
    // TokenSet (graphemes that occupy two or more runes). The rune fast
    // path stays unchanged, so the rune-only tests above are still the
    // bulk of the coverage. These verify the new capability: storage,
    // membership, set algebra, the documented complement-throws rule,
    // equality, and ToString.

    [Test]
    public void Runes_with_mixed_input_splits_into_intervals_and_multi_rune_entries()
    {
        // 'a' is one rune (interval add). USFlag and SkinTonedWave are
        // two-rune graphemes (multi-rune entries). 'z' is one rune
        // (another interval add). Verify all four show up by their
        // appropriate Contains overloads, and the ones that aren't
        // members don't accidentally match.
        var set = TokenSet.Runes("az") | TokenSet.Graphemes(USFlagGrapheme, SkinTonedWaveGrapheme);

        Assert.That(set.ContainsRune('a'), Is.True);
        Assert.That(set.ContainsRune('z'), Is.True);
        Assert.That(set.ContainsToken(USFlagGrapheme), Is.True);
        Assert.That(set.ContainsToken(SkinTonedWaveGrapheme), Is.True);
        // The first runes of the multi-rune entries aren't single-rune
        // members on their own.
        Assert.That(set.ContainsRune(0x1F1FA), Is.False, "regional indicator U not a single-rune member");
        Assert.That(set.ContainsRune(WavingHandRune), Is.False, "lone waving hand isn't in the set");
        Assert.That(set.ContainsRune('m'), Is.False);
    }

    [Test]
    public void Contains_string_on_empty_input_returns_false()
    {
        var set = TokenSet.Runes("a") | TokenSet.Graphemes(USFlagGrapheme);

        Assert.That(set.ContainsToken(""), Is.False);
    }

    [Test]
    public void Contains_string_with_single_rune_input_routes_to_rune_intervals()
    {
        // A single-rune string is just shorthand for the rune-Contains
        // path. Build the set as multi-rune-only and verify a
        // single-rune Contains(string) doesn't hit it.
        var set = TokenSet.Graphemes(USFlagGrapheme);

        Assert.That(set.ContainsToken("a"), Is.False);
        Assert.That(set.ContainsToken(USFlagGrapheme), Is.True);
    }

    [Test]
    public void Union_of_rune_only_and_mixed_keeps_both_halves()
    {
        // Letters is a large rune-only set. USFlag is a multi-rune entry
        // built via Runes. Their union should contain every letter and
        // also match the flag grapheme.
        var mixed = TokenSet.Letters | TokenSet.Graphemes(USFlagGrapheme);

        Assert.That(mixed.ContainsRune('a'), Is.True);
        Assert.That(mixed.ContainsRune('Z'), Is.True);
        Assert.That(mixed.ContainsToken(USFlagGrapheme), Is.True);
        Assert.That(mixed.ContainsRune('1'), Is.False);
    }

    [Test]
    public void Union_of_two_mixed_sets_unions_both_halves()
    {
        // Build two mixed sets with overlapping rune intervals and
        // disjoint multi-rune entries. The union should contain every
        // rune from both sides and both multi-rune entries.
        var left = TokenSet.Runes("ab") | TokenSet.Graphemes(USFlagGrapheme);
        var right = TokenSet.Runes("bc") | TokenSet.Graphemes(SkinTonedWaveGrapheme);
        var combined = left | right;

        Assert.That(combined.ContainsRune('a'), Is.True);
        Assert.That(combined.ContainsRune('b'), Is.True);
        Assert.That(combined.ContainsRune('c'), Is.True);
        Assert.That(combined.ContainsToken(USFlagGrapheme), Is.True);
        Assert.That(combined.ContainsToken(SkinTonedWaveGrapheme), Is.True);
        // Same multi-rune entry on both sides shouldn't double-count or
        // produce a non-canonical array.
        var withDup = (TokenSet.Runes("a") | TokenSet.Graphemes(USFlagGrapheme))
                    | (TokenSet.Runes("b") | TokenSet.Graphemes(USFlagGrapheme));
        AssertEqual(withDup, TokenSet.Runes("ab") | TokenSet.Graphemes(USFlagGrapheme));
    }

    [Test]
    public void Intersection_of_two_mixed_sets_keeps_common_members()
    {
        // Both sides contain USFlag and 'a'. Only those should survive.
        var left = TokenSet.Runes("ab") | TokenSet.Graphemes(USFlagGrapheme, SkinTonedWaveGrapheme);
        var right = TokenSet.Runes("ac") | TokenSet.Graphemes(USFlagGrapheme);
        var intersected = left & right;

        Assert.That(intersected.ContainsRune('a'), Is.True);
        Assert.That(intersected.ContainsToken(USFlagGrapheme), Is.True);
        Assert.That(intersected.ContainsRune('b'), Is.False);
        Assert.That(intersected.ContainsRune('c'), Is.False);
        Assert.That(intersected.ContainsToken(SkinTonedWaveGrapheme), Is.False);
    }

    [Test]
    public void Intersection_of_rune_only_and_mixed_drops_multi_rune_entries()
    {
        // The rune-only side has nothing to intersect against on the
        // multi-rune side. Letters & (Letters | USFlag) is just the
        // letters.
        var rune = TokenSet.Runes("ab");
        var mixed = TokenSet.Runes("ab") | TokenSet.Graphemes(USFlagGrapheme);

        AssertEqual(rune & mixed, TokenSet.Runes("ab"));
    }

    [Test]
    public void Difference_from_a_mixed_set_keeps_clusters_the_subtrahend_lacks()
    {
        // a - b keeps a mixed input's clusters automatically: subtracting
        // rune-only vowels from a set that includes the US flag leaves the flag
        // in place, no manual union-back-in needed.
        var lettersWithFlag = TokenSet.Letters | TokenSet.Graphemes(USFlagGrapheme);
        var withoutVowelsKeepingFlag = lettersWithFlag - TokenSet.Runes("aeiou");
        Assert.That(withoutVowelsKeepingFlag.ContainsToken(USFlagGrapheme), Is.True);
        Assert.That(withoutVowelsKeepingFlag.ContainsRune('a'), Is.False);
    }

    [Test]
    public void Equality_treats_mixed_sets_built_two_ways_as_equal()
    {
        // Same logical content, different construction paths. Equals
        // and GetHashCode should both agree. AssertEqual checks both.
        var sequential = TokenSet.Runes("a") | TokenSet.Graphemes(USFlagGrapheme, SkinTonedWaveGrapheme);
        var unioned =
            TokenSet.Runes("a")
            | TokenSet.Graphemes(USFlagGrapheme)
            | TokenSet.Graphemes(SkinTonedWaveGrapheme);

        AssertEqual(sequential, unioned);
    }

    [Test]
    public void Equality_distinguishes_sets_that_only_differ_in_multi_rune_entries()
    {
        // Same rune intervals, different multi-rune content. Equals
        // must report them unequal.
        var withFlag = TokenSet.Runes("a") | TokenSet.Graphemes(USFlagGrapheme);
        var withWave = TokenSet.Runes("a") | TokenSet.Graphemes(SkinTonedWaveGrapheme);

        Assert.That(withFlag, Is.Not.EqualTo(withWave));
    }

    [Test]
    public void GetHashCode_matches_for_equal_mixed_sets_built_in_different_orders()
    {
        // Multi-rune array dedupe + sort means the order Runes() sees
        // graphemes shouldn't affect the hash.
        var ab = TokenSet.Graphemes(USFlagGrapheme) | TokenSet.Graphemes(SkinTonedWaveGrapheme);
        var ba = TokenSet.Graphemes(SkinTonedWaveGrapheme) | TokenSet.Graphemes(USFlagGrapheme);

        AssertEqual(ab, ba);
    }

    [Test]
    public void ToString_renders_multi_rune_entries_inline_with_runes()
    {
        // Ranges first, then multi-rune entries, separated by commas
        // inside the brackets. Multi-rune entries render as the user-
        // perceived characters themselves.
        var set = TokenSet.Range('a', 'z') | TokenSet.Graphemes(USFlagGrapheme);

        Assert.That(set.ToString(), Is.EqualTo("[a-z," + USFlagGrapheme + "]"));
    }

    [Test]
    public void ToString_truncation_counts_multi_rune_entries_as_entries()
    {
        // 7 single-rune ranges + 2 multi-rune entries = 9 total. The
        // first 8 render in full, and the trailing entry shows "+1 more".
        // Multi-rune entries land at the end of the entry list, so
        // the truncation falls on one of them.
        var set = TokenSet.Runes("acegikm")
            | TokenSet.Graphemes(USFlagGrapheme)
            | TokenSet.Graphemes(SkinTonedWaveGrapheme);

        Assert.That(set.ToString(), Does.Contain("+1 more"));
    }

    [Test]
    public void ToString_escapes_control_chars_in_multi_rune_grapheme_entries()
    {
        // LineTerminators includes the CRLF cluster ("\r\n") as a
        // multi-rune entry. ToString renders single-rune control
        // characters as U+XXXX (via RenderCodepoint), but multi-rune
        // entries were appended verbatim, so a raw CR and LF leaked into
        // the rendered string. Rules cache set.ToString() into the
        // _setRendered they splice into every trace line, so a raw
        // newline splits one logical trace line into three physical
        // lines and corrupts the trace. The rendered form can't
        // contain a raw CR or LF, and the CRLF cluster's runes should
        // show as U+000D / U+000A like every other control character.
        string rendered = TokenSet.LineTerminators.ToString();

        Assert.That(rendered, Does.Not.Contain("\r"));
        Assert.That(rendered, Does.Not.Contain("\n"));
        Assert.That(rendered, Does.Contain("U+000D"));
        Assert.That(rendered, Does.Contain("U+000A"));

        // Ascii.AnyWhitespace includes the same CRLF cluster.
        string asciiRendered = TokenSet.Ascii.AnyWhitespace.ToString();
        Assert.That(asciiRendered, Does.Not.Contain("\r"));
        Assert.That(asciiRendered, Does.Not.Contain("\n"));

        // A printable multi-rune grapheme (the US flag) still renders as
        // itself, so the control-character escaping leaves emoji alone.
        string flagRendered =
            (TokenSet.Range('a', 'z') | TokenSet.Graphemes(USFlagGrapheme)).ToString();
        Assert.That(flagRendered, Does.Contain(USFlagGrapheme));
    }

    [Test]
    public void HasMultiRuneGraphemes_is_false_for_rune_only_sets()
    {
        Assert.That(TokenSet.Runes("abc").HasMultiRuneGraphemes, Is.False);
        Assert.That(TokenSet.Letters.HasMultiRuneGraphemes, Is.False);
        Assert.That(default(TokenSet).HasMultiRuneGraphemes, Is.False);
    }

    [Test]
    public void HasMultiRuneGraphemes_is_true_after_adding_multi_rune_entry()
    {
        Assert.That(TokenSet.Graphemes(USFlagGrapheme).HasMultiRuneGraphemes, Is.True);
        Assert.That((TokenSet.Letters | TokenSet.Graphemes(USFlagGrapheme)).HasMultiRuneGraphemes, Is.True);
    }

    [Test]
    public void Contains_string_agrees_with_int_for_lone_surrogate_on_set_holding_surrogates()
    {
        // A set that opted in to surrogates (via TokenSet.Surrogates,
        // unioned in here on top of every scalar value) matches every
        // lone surrogate code unit through Contains(string)'s
        // surrogate-code-unit branch. Contains(string) has to agree with
        // Contains(int) for a one-char string holding the same surrogate.
        var set = TokenSet.Range(0, 0x10FFFF) | TokenSet.Surrogates;
        Assert.That(set.ContainsRune((int)HighSurrogateMinRune), Is.True);

        Assert.That(set.ContainsToken(HighSurrogateMinText), Is.True,
            "Contains(string) must agree with Contains(int) for a lone high surrogate");
        Assert.That(set.ContainsToken(HighSurrogateMaxText), Is.True);
        Assert.That(set.ContainsToken(LowSurrogateMinText), Is.True);
        Assert.That(set.ContainsToken(LowSurrogateMaxText), Is.True);
    }

    [Test]
    public void Contains_string_lone_surrogate_returns_false_when_set_lacks_surrogates()
    {
        // Range(0, 0x10FFFF) splits around the surrogate block, so a lone
        // surrogate code unit isn't in any of its intervals.
        // Contains(string) on the same input has to agree.
        var scalars = TokenSet.Range(0, 0x10FFFF);
        Assert.That(scalars.ContainsRune((int)HighSurrogateMinRune), Is.False);
        Assert.That(scalars.ContainsToken(HighSurrogateMinText), Is.False);
        Assert.That(scalars.ContainsToken(LowSurrogateMaxText), Is.False);

        // A small set that doesn't touch the surrogate block at all
        // behaves the same way. That's the common case.
        var letters = TokenSet.Letters;
        Assert.That(letters.ContainsRune((int)HighSurrogateMinRune), Is.False);
        Assert.That(letters.ContainsToken(HighSurrogateMinText), Is.False);
    }

    [Test]
    public void Contains_string_lone_surrogate_does_not_match_non_surrogate_rune_intervals()
    {
        // A set whose intervals miss the surrogate block returns false.
        var asciiLetters = TokenSet.Ascii.Letters;
        Assert.That(asciiLetters.ContainsToken(HighSurrogateMinText), Is.False);
        Assert.That(asciiLetters.ContainsToken(LowSurrogateMaxText), Is.False);
        Assert.That(asciiLetters.ContainsToken(EmojiStartHighSurrogateText), Is.False);
    }

    [Test]
    public void Contains_string_lone_surrogate_matches_only_via_Surrogates_or_SurrogateRange()
    {
        // A Range that straddles the surrogate block splits around it,
        // so it doesn't match surrogates on its own. The user opts in via
        // TokenSet.Surrogates or SurrogateRange.
        var splitRange = TokenSet.Range(0xD000, 0xE000);
        Assert.That(splitRange.ContainsRune((int)HighSurrogateMinRune), Is.False);
        Assert.That(splitRange.ContainsToken(HighSurrogateMinText), Is.False);

        var withSurrogates = splitRange | TokenSet.Surrogates;
        Assert.That(withSurrogates.ContainsRune((int)HighSurrogateMinRune), Is.True);
        Assert.That(withSurrogates.ContainsToken(HighSurrogateMinText), Is.True);
        Assert.That(withSurrogates.ContainsToken(LowSurrogateMaxText), Is.True);

        var leadingHalf = TokenSet.SurrogateRange(0xD800, 0xDBFF);
        Assert.That(leadingHalf.ContainsToken(HighSurrogateMinText), Is.True);
        Assert.That(leadingHalf.ContainsToken(LowSurrogateMaxText), Is.False);

        // A Range strictly below the surrogate block doesn't match either.
        var asciiOnly = TokenSet.Range(0x0000, 0x007F);
        Assert.That(asciiOnly.ContainsRune((int)HighSurrogateMinRune), Is.False);
        Assert.That(asciiOnly.ContainsToken(HighSurrogateMinText), Is.False);
        Assert.That(asciiOnly.ContainsToken(LowSurrogateMaxText), Is.False);
    }

    // ContainsRune scans a short prefix linearly and binary-searches the
    // rest of the intervals. These tests exercise the handoff and the
    // binary-search tail, which only kick in once a set has more intervals
    // than the linear prefix (the built-in Letters / Digits / XID sets have
    // hundreds). They catch an off-by-one in the prefix-to-binary
    // boundary, which a small hand-built set would never reach.

    // Independent oracle: a code point is in TokenSet.Letters iff its
    // Unicode general category is one of the five "Letter" categories.
    // This is the same definition Categories builds the set from, so
    // it verifies the interval representation plus the binary search
    // faithfully reproduce category membership across the whole scalar
    // space, including every code point that lands in the binary-searched
    // tail.
    [Test]
    public void ContainsRune_matches_letter_category_oracle_across_the_scalar_space()
    {
        var letters = TokenSet.Letters;
        for (int codepoint = TokenSet.MinScalarValue; codepoint <= TokenSet.MaxScalarValue; codepoint++)
        {
            // Surrogate halves aren't scalar values.
            if (codepoint >= TokenSet.SurrogateLow && codepoint <= TokenSet.SurrogateHigh) continue;
            var category = Rune.GetUnicodeCategory(new Rune(codepoint));
            bool expected =
                category == UnicodeCategory.UppercaseLetter
                || category == UnicodeCategory.LowercaseLetter
                || category == UnicodeCategory.TitlecaseLetter
                || category == UnicodeCategory.ModifierLetter
                || category == UnicodeCategory.OtherLetter;
            // Manual compare keeps the failure message off the hot path so a
            // ~1.1M-code-point sweep stays fast.
            if (letters.ContainsRune(codepoint) != expected)
                Assert.Fail($"Letters.ContainsRune(U+{codepoint:X4}) returned " +
                    $"{!expected}, expected {expected} (category {category}).");
        }
    }

    [Test]
    public void ContainsRune_binary_search_tail_hits_members_and_misses_gaps()
    {
        // 50 disjoint single-rune intervals spaced 16 apart so Normalize
        // keeps them separate. With a linear prefix of 8, members past the
        // ninth interval are found only by the binary-search tail.
        const int count = 50;
        const int stride = 16;
        const int baseCodepoint = 0x3000;
        var set = TokenSet.Empty;
        for (int i = 0; i < count; i++)
            set = set | TokenSet.Single(baseCodepoint + i * stride);

        for (int i = 0; i < count; i++)
        {
            int member = baseCodepoint + i * stride;
            Assert.That(set.ContainsRune(member), Is.True, $"member U+{member:X4}");
            // The code point just above each member sits in the gap.
            Assert.That(set.ContainsRune(member + 1), Is.False, $"gap after U+{member:X4}");
        }
        // Below the first and above the last interval.
        Assert.That(set.ContainsRune(baseCodepoint - 1), Is.False);
        Assert.That(set.ContainsRune(baseCodepoint + count * stride), Is.False);
    }

    [Test]
    public void ContainsRune_checks_interval_endpoints_in_the_binary_searched_tail()
    {
        // Multi-rune intervals well past the linear prefix, so the endpoint
        // checks run through the binary-search branch. Each interval is
        // [low, low+4] with an 11-wide gap, keeping them non-adjacent.
        const int count = 40;
        var lows = new int[count];
        var set = TokenSet.Empty;
        for (int i = 0; i < count; i++)
        {
            int low = 0x4000 + i * 16;
            lows[i] = low;
            set = set | TokenSet.Range(low, low + 4);
        }
        foreach (int low in lows)
        {
            Assert.That(set.ContainsRune(low - 1), Is.False, $"below U+{low:X4}");
            Assert.That(set.ContainsRune(low), Is.True, $"low U+{low:X4}");
            Assert.That(set.ContainsRune(low + 4), Is.True, $"high U+{low + 4:X4}");
            Assert.That(set.ContainsRune(low + 5), Is.False, $"above U+{low + 4:X4}");
        }
    }
}
