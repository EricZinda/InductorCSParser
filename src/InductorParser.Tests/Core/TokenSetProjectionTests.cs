using System;
using System.Collections.Generic;
using System.Text;
using NUnit.Framework;
using InductorParser;
using InductorParser.Lexing;

namespace InductorParser.Tests;

// Tests for TokenSet.SplitRunesByNormalization and the three projections
// that use it: TokenSet.NormalizedFor, TokenSet.WithCompatibilityEquivalents
// and IdentifierRule.ProjectByRunes. Each projection is compared against a
// version written out here that checks every rune on its own, for every
// form and both Unicode implementations. The split is checked to cover
// exactly the set's runes and to put only unchanged runes in its Unchanged
// set. And projecting TokenSet.Letters is checked to allocate well under
// one string per rune.
[TestFixture]
// NonParallelizable because the tests switch the process-wide
// UnicodeEnvironment.Implementation, which every other fixture shares (see
// UnicodeEnvironmentSettingTests for what goes wrong when two fixtures
// touch it at once). This file syncs into the IL2CPP pass, and Unity's
// included NUnit has no NonParallelizable attribute (it runs tests one at a
// time anyway), so Unity builds leave the attribute out.
#if !UNITY_5_3_OR_NEWER
[NonParallelizable]
#endif
public class TokenSetProjectionTests
{
    [SetUp]
    public void ResetBefore() => UnicodeEnvironment.ResetForTesting();

    [TearDown]
    public void ResetAfter() => UnicodeEnvironment.ResetForTesting();

    private static readonly NormalizationForm[] AllForms =
    {
        NormalizationForm.FormC, NormalizationForm.FormD,
        NormalizationForm.FormKC, NormalizationForm.FormKD,
    };

    // Under Unity only the built-in implementation is tested. Unity's runtime
    // has a legacy StringInfo that splits "\r\n" into two clusters (so the
    // Mixed set below can't even be built), which is why the library always
    // uses the built-in implementation there (see ParseSmokeTest).
    private static readonly UnicodeImplementation[] ImplementationsToTest =
    {
#if !UNITY_5_3_OR_NEWER
        UnicodeImplementation.Runtime,
#endif
        UnicodeImplementation.Bundled,
    };

    private static readonly string[] SetNames =
    {
        "Letters", "XidStart", "XidContinue", "AllScalars", "Mixed",
    };

    // Identifier projects XidStart or XidContinue joined with the caller's
    // extra runes, so those two sets plus the small mixed set cover what it
    // sees.
    private static readonly string[] IdentifierSetNames =
    {
        "XidStart", "XidContinue", "Mixed",
    };

    private static TokenSet SetNamed(string name) => name switch
    {
        "Letters" => TokenSet.Letters,
        "XidStart" => TokenSet.XidStart,
        "XidContinue" => TokenSet.XidContinue,
        // Every scalar value, so every rune that changes under any form is
        // in it, U+FFFE (which the normalizers refuse) included.
        "AllScalars" => TokenSet.FromRanges(new[] { (0, 0x10FFFF) }),
        // Scalar ranges right before and right after a few surrogates, so
        // the walk has to end a piece at the surrogate block and keep the
        // surrogates. Plus multi-rune graphemes and a few runes that change
        // on their own: U+212A KELVIN SIGN (a singleton), U+FB01 (a ligature
        // that becomes two graphemes under the K forms), and U+FFFE. The
        // non-ASCII members are built from code point numbers so this file
        // has no non-ASCII literals (UnicodeLiteralCanaryTests).
        "Mixed" => TokenSet.Range(0xD700, 0xD7FF)
            | TokenSet.SurrogateRange(0xD800, 0xD80F)
            | TokenSet.Range(0xE000, 0xE0FF)
            | TokenSet.Range(0x212A, 0x212A)
            | TokenSet.Range(0xFB01, 0xFB01)
            | TokenSet.Range(0xFFFE, 0xFFFE)
            | TokenSet.Graphemes(new string(new[] { 'e', (char)0x0301 }), "\r\n"),
        _ => throw new ArgumentException(name),
    };

    [Test]
    public void NormalizedFor_matches_a_rune_by_rune_projection(
        [ValueSource(nameof(ImplementationsToTest))] UnicodeImplementation implementation,
        [ValueSource(nameof(AllForms))] NormalizationForm form,
        [ValueSource(nameof(SetNames))] string setName)
    {
        UnicodeEnvironment.Implementation = implementation;
        TokenSet source = SetNamed(setName);

        List<(string original, string normalized)> conversions = new();
        TokenSet projected = source.NormalizedFor(form, conversions);
        (TokenSet expected, List<(string, string)> expectedConversions) =
            NormalizedForRuneByRune(source, form);

        Assert.That(projected, Is.EqualTo(expected));
        Assert.That(conversions, Is.EqualTo(expectedConversions));
    }

    [Test]
    public void WithCompatibilityEquivalents_matches_a_rune_by_rune_projection(
        [ValueSource(nameof(ImplementationsToTest))] UnicodeImplementation implementation,
        [ValueSource(nameof(AllForms))] NormalizationForm form,
        [ValueSource(nameof(SetNames))] string setName)
    {
        UnicodeEnvironment.Implementation = implementation;
        TokenSet source = SetNamed(setName);

        TokenSet projected = source.WithCompatibilityEquivalents(form);

        Assert.That(projected, Is.EqualTo(WithCompatibilityEquivalentsRuneByRune(source, form)));
    }

    [Test]
    public void SplitRunesByNormalization_puts_only_unchanged_runes_in_the_unchanged_set(
        [ValueSource(nameof(ImplementationsToTest))] UnicodeImplementation implementation,
        [ValueSource(nameof(AllForms))] NormalizationForm form,
        [ValueSource(nameof(SetNames))] string setName)
    {
        UnicodeEnvironment.Implementation = implementation;
        TokenSet source = SetNamed(setName);

        (TokenSet unchanged, IReadOnlyList<int> runesThatMayChange) =
            source.SplitRunesByNormalization(form);

        // Together the two hold exactly the set's runes (surrogates and
        // multi-rune graphemes aren't runes, so they're not in either).
        Assert.That(unchanged.HasMultiRuneGraphemes, Is.False);
        Assert.That(unchanged.EnumerateSurrogates(), Is.Empty);
        List<int> splitRunes = new(unchanged.EnumerateRunes());
        splitRunes.AddRange(runesThatMayChange);
        splitRunes.Sort();
        Assert.That(splitRunes, Is.EqualTo(new List<int>(source.EnumerateRunes())));

        // Every rune in the unchanged set is in the form on its own.
        foreach (int rune in unchanged.EnumerateRunes())
        {
            bool changes = TryConvert(char.ConvertFromUtf32(rune), form, out _, out bool refused) || refused;
            Assert.That(changes, Is.False, $"U+{rune:X4} changes under {form} but is in the unchanged set");
        }
        Assert.That(runesThatMayChange, Is.Ordered);
    }

    [Test]
    public void Identifier_rune_projection_matches_a_rune_by_rune_projection(
        [ValueSource(nameof(ImplementationsToTest))] UnicodeImplementation implementation,
        [ValueSource(nameof(AllForms))] NormalizationForm form,
        [ValueSource(nameof(IdentifierSetNames))] string setName,
        [Values(true, false)] bool headOnly)
    {
        UnicodeEnvironment.Implementation = implementation;
        TokenSet source = SetNamed(setName);

        TokenSet projected = IdentifierRule.ProjectByRunes(source, form, headOnly);

        Assert.That(projected, Is.EqualTo(ProjectByRunesRuneByRune(source, form, headOnly)));
    }

    [Test]
    public void Projecting_Letters_into_FormC_doesnt_allocate_a_string_per_rune(
        [ValueSource(nameof(ImplementationsToTest))] UnicodeImplementation implementation)
    {
        UnicodeEnvironment.Implementation = implementation;
        TokenSet letters = TokenSet.Letters;
        // The first normalization call resolves the implementation and runs
        // the host globalization check, so get that out of the way before
        // measuring.
        NormalizationHelpers.IsNormalized("a", NormalizationForm.FormC);
        // The SetUp reset already cleared the (set, form) cache, so this
        // call does the whole walk instead of returning a cached result.

        long before = GC.GetAllocatedBytesForCurrentThread();
        letters.NormalizedFor(NormalizationForm.FormC);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // One string and one Interval per rune, for Letters' 136,104 runes,
        // would be about 8 MB. The projection allocates about 0.6 MB with
        // the runtime normalizer and 0.9 MB with the built-in one.
        Assert.That(allocated, Is.LessThan(2_000_000));
    }

    // What NormalizedFor should return, computed one rune at a time from
    // the public helpers. A rune already in the form stays. A rune the normalizer refuses is dropped.
    // Anything else becomes its normalized text, as a rune or a one-grapheme
    // member, or is dropped and reported when that text is several graphemes.
    // Surrogates and multi-rune graphemes go through the same steps
    // NormalizedFor gives them.
    private static (TokenSet Set, List<(string, string)> Conversions) NormalizedForRuneByRune(
        TokenSet source, NormalizationForm form)
    {
        ProjectionBuilder builder = new(source);
        List<(string, string)> conversions = new();
        foreach (int rune in source.EnumerateRunes())
        {
            string runeText = char.ConvertFromUtf32(rune);
            if (TryConvert(runeText, form, out string converted, out bool refused))
                AddNormalizedForEntry(builder, conversions, runeText, converted);
            else if (!refused)
                builder.Runes.Add((rune, rune));
        }
        foreach (string grapheme in source.EnumerateMultiRuneGraphemes())
        {
            if (TryConvert(grapheme, form, out string converted, out bool refused))
                AddNormalizedForEntry(builder, conversions, grapheme, converted);
            else if (!refused)
                builder.Graphemes.Add(grapheme);
        }
        return (builder.Build(), conversions);
    }

    private static void AddNormalizedForEntry(
        ProjectionBuilder builder, List<(string, string)> conversions,
        string original, string converted)
    {
        if (RuneHelpers.TrySingleRune(converted, out int convertedRune))
            builder.Runes.Add((convertedRune, convertedRune));
        else if (GraphemeHelpers.Count(converted) <= 1)
            builder.Graphemes.Add(converted);
        else
            conversions.Add((original, converted));
    }

    // What WithCompatibilityEquivalents should return, computed one rune at
    // a time. The difference from NormalizedFor is that a conversion to
    // several graphemes is split into one member per grapheme, and an entry
    // the normalizer refuses is kept as it is.
    private static TokenSet WithCompatibilityEquivalentsRuneByRune(TokenSet source, NormalizationForm form)
    {
        ProjectionBuilder builder = new(source);
        foreach (int rune in source.EnumerateRunes())
        {
            if (TryConvert(char.ConvertFromUtf32(rune), form, out string converted, out _))
                AddConversionPieces(builder, converted);
            else
                builder.Runes.Add((rune, rune));
        }
        foreach (string grapheme in source.EnumerateMultiRuneGraphemes())
        {
            if (TryConvert(grapheme, form, out string converted, out _))
                AddConversionPieces(builder, converted);
            else
                builder.Graphemes.Add(grapheme);
        }
        return builder.Build();
    }

    private static void AddConversionPieces(ProjectionBuilder builder, string converted)
    {
        int position = 0;
        while (position < converted.Length)
        {
            int clusterLength = GraphemeHelpers.FirstClusterLength(converted.AsSpan(position));
            string piece = converted.Substring(position, clusterLength);
            if (RuneHelpers.TrySingleRune(piece, out int pieceRune))
                builder.Runes.Add((pieceRune, pieceRune));
            else
                builder.Graphemes.Add(piece);
            position += clusterLength;
        }
    }

    // What IdentifierRule.ProjectByRunes should return, computed one rune
    // at a time: every rune and multi-rune grapheme goes through the same
    // steps as IdentifierRule.AddProjectedRunes. An entry
    // already in the form is kept, an entry the normalizer refuses is
    // dropped, and otherwise its normalized text is used. Then either the
    // first rune of that text is kept (headOnly) or all its runes are.
    // Surrogates are dropped.
    private static TokenSet ProjectByRunesRuneByRune(TokenSet source, NormalizationForm form, bool headOnly)
    {
        List<(int Low, int High)> runes = new();
        List<string> entries = new();
        foreach (int rune in source.EnumerateRunes())
            entries.Add(char.ConvertFromUtf32(rune));
        entries.AddRange(source.EnumerateMultiRuneGraphemes());
        foreach (string entry in entries)
        {
            bool changes = TryConvert(entry, form, out string converted, out bool refused);
            if (refused) continue;
            string projected = changes ? converted : entry;
            if (projected.Length == 0) continue;
            foreach (int projectedRune in RuneHelpers.EnumerateRuneValues(projected))
            {
                runes.Add((projectedRune, projectedRune));
                if (headOnly) break;
            }
        }
        return TokenSet.FromRanges(runes.ToArray());
    }

    // Returns true with the converted text when `text` changes under the
    // form. Returns false when it's already in the form, or when the
    // normalizer refuses it, which sets `refused`.
    private static bool TryConvert(
        string text, NormalizationForm form, out string converted, out bool refused)
    {
        converted = "";
        refused = false;
        try
        {
            if (NormalizationHelpers.IsNormalized(text, form)) return false;
            converted = NormalizationHelpers.Normalize(text, form);
            return true;
        }
        catch (ArgumentException)
        {
            refused = true;
            return false;
        }
    }

    // Collects the expected members and builds the set once at the end,
    // because unioning a million one-rune sets into a TokenSet one at a
    // time (for the all-scalars set) would be slow. Surrogates in the
    // source pass through unchanged in both projections, so they're
    // copied over up front.
    private sealed class ProjectionBuilder
    {
        public readonly List<(int Low, int High)> Runes = new();
        public readonly List<string> Graphemes = new();
        private readonly TokenSet _surrogates = TokenSet.Empty;

        public ProjectionBuilder(TokenSet source)
        {
            foreach (int surrogate in source.EnumerateSurrogates())
                _surrogates = _surrogates | TokenSet.SurrogateRange(surrogate, surrogate);
        }

        public TokenSet Build()
        {
            TokenSet result = TokenSet.FromRanges(Runes.ToArray()) | _surrogates;
            if (Graphemes.Count > 0)
                result = result | TokenSet.Graphemes(Graphemes.ToArray());
            return result;
        }
    }
}
