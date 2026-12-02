using System;
using System.Globalization;

namespace InductorParser;

// What this file is for: matching programming-language identifiers, names
// like variables, functions, and keywords, across all of Unicode rather than
// just ASCII.
//
// In ASCII an identifier is "a letter or underscore, then any sequence of letters,
// digits, or underscores" (foo, _count, Bar2). Unicode generalizes that to
// every script (Greek, Cyrillic, Han, Devanagari, and so on) in UAX #31,
// which defines two character sets:
//   XID_Start    - characters allowed as the first character (letters and a
//                  few letter-like things)
//   XID_Continue - characters allowed after it (XID_Start plus digits,
//                  combining marks, and underscore-like connectors)
// Rules.Identifier() matches one XID_Start character followed by zero or more
// XID_Continue characters, so this file builds TokenSet.XidStart and
// TokenSet.XidContinue from the Unicode data to back it.
//
// Why "XID" and not plain "ID": Unicode often encodes the same-looking text
// more than one way (the single character ﬁ ligature versus the two character "fi", fullwidth Ａ
// versus plain A). Normalization rewrites text into one canonical form so
// those match. NFKC and NFKD are the two forms that expand such
// look-alikes, and "NFKx" means either of them. Plain ID_Start / ID_Continue
// aren't stable under that rewrite: a character can be a valid identifier
// until normalization turns it into something that isn't. XID_Start and
// XID_Continue drop those characters, so normalizing a valid identifier
// always leaves a valid one (this is UAX #31 R1). The rest of this header
// explains how the two sets are derived from the Unicode data files.
//
// Sources:
//   UAX #31 §2:             https://www.unicode.org/reports/tr31/#Default_Identifier_Syntax
//   UnicodeData:            https://www.unicode.org/Public/17.0.0/ucd/UnicodeData.txt
//   PropList:               https://www.unicode.org/Public/17.0.0/ucd/PropList.txt
//   DerivedCoreProperties:  https://www.unicode.org/Public/17.0.0/ucd/DerivedCoreProperties.txt
//   DerivedGeneralCategory: https://www.unicode.org/Public/17.0.0/ucd/extracted/DerivedGeneralCategory.txt
//
// The ranges below are transcribed from those files. The data is copyright
// Unicode, Inc. and used under the Unicode License v3, the same terms as the
// generated tables in Lexing/Unicode (see Lexing/Unicode/LICENSE-UNICODE.txt).
//
// Here are the definitions from the DerivedCoreProperties.txt header (they are described next).
//
//   ID_Start     = Lu + Ll + Lt + Lm + Lo + Nl
//                + Other_ID_Start
//                - Pattern_Syntax - Pattern_White_Space
//   ID_Continue  = ID_Start + Mn + Mc + Nd + Pc
//                + Other_ID_Continue
//                - Pattern_Syntax - Pattern_White_Space
//   XID_Start    = ID_Start, closed under NFKx
//   XID_Continue = ID_Continue, closed under NFKx
//
// The cryptic names in the formulas are Unicode's shorthand for lists
// of characters. Each one comes from one of the data files linked above:
//  - Lu, Ll, Lt, Lm, Lo, Nl, Mn, Mc, Nd, Pc are "General_Category"
//    labels: Unicode's classification of every character (Lu =
//    uppercase letter, Ll = lowercase letter, Nd = decimal digit, Pc =
//    underscore-like connector punctuation, and so on). The full
//    character-to-category assignment is in UnicodeData.txt.
//  - Other_ID_Start, Other_ID_Continue, Pattern_Syntax,
//    Pattern_White_Space are "properties": additional named character
//    lists Unicode maintains for specific purposes (Pattern_Syntax,
//    for example, is the set of characters used as syntax: brackets,
//    operators, etc.). They live in PropList.txt.
//  - ID_Start, ID_Continue, XID_Start, XID_Continue are "derived
//    properties": lists computed from the others using the formulas
//    above. DerivedCoreProperties.txt publishes the computed lists,
//    and matching them is what this file is for.
//
// An example of a character the closure drops: U+309B (a Japanese voicing
// mark) is a Modifier Symbol (Sk), not a letter, and reaches ID_Start
// through Other_ID_Start (the OtherIdStart table below lists it with that
// category). But it decomposes to "space + combining mark", and an
// identifier can't start with a space, so XID_Start excludes 309B. The same
// filter on the continue side gives XID_Continue.
//
// UAX #15 (https://www.unicode.org/reports/tr15/) defines NFKC and NFKD.
// UAX #31 (cited below) defines XID.
//
public readonly partial struct TokenSet
{
    // ============================================================
    // Build methods: combine the spec constants with the BCL's
    // category data (through Categories) to produce the final XID sets.
    // ============================================================

    // Each Build method below is a direct translation of one line from
    // the formula at the top of this file. The "|" operator is "+", and
    // "-" is set difference. The General_Category operands (Lu..Nl, Mn, Mc,
    // Nd, Pc) come through Categories, which reads the BCL's category
    // data, so they track whatever Unicode version the BCL ships. Every other
    // operand is a hand-typed constant below, transcribed from the
    // Unicode 17.0 UCD.

    // ID_Start = Lu + Ll + Lt + Lm + Lo + Nl + Other_ID_Start
    //          - Pattern_Syntax - Pattern_White_Space
    private static TokenSet BuildIdStart()
    {
        TokenSet lettersAndLetterNumber = Categories(
            UnicodeCategory.UppercaseLetter,
            UnicodeCategory.LowercaseLetter,
            UnicodeCategory.TitlecaseLetter,
            UnicodeCategory.ModifierLetter,
            UnicodeCategory.OtherLetter,
            UnicodeCategory.LetterNumber);
        return (lettersAndLetterNumber | FromRanges(OtherIdStart))
            - FromRanges(IdCategoriesInPatternSyntax)
            - FromRanges(IdCategoriesInPatternWhiteSpace);
    }

    // ID_Continue = ID_Start + Mn + Mc + Nd + Pc + Other_ID_Continue
    //             - Pattern_Syntax - Pattern_White_Space
    private static TokenSet BuildIdContinue()
    {
        TokenSet continueExtraCategories = Categories(
            UnicodeCategory.NonSpacingMark,
            UnicodeCategory.SpacingCombiningMark,
            UnicodeCategory.DecimalDigitNumber,
            UnicodeCategory.ConnectorPunctuation);
        return (BuildIdStart() | continueExtraCategories | FromRanges(OtherIdContinue))
            - FromRanges(IdCategoriesInPatternSyntax)
            - FromRanges(IdCategoriesInPatternWhiteSpace);
    }

    // XID_Start = ID_Start, closed under NFKx
    private static TokenSet BuildXidStart() =>
        BuildIdStart() - FromRanges(NfkxClosureRemovedFromXidStart);

    // XID_Continue = ID_Continue, closed under NFKx
    private static TokenSet BuildXidContinue() =>
        BuildIdContinue() - FromRanges(NfkxClosureRemovedFromXidContinue);

    // ============================================================
    // Spec-named source constants
    // ============================================================

    // PropList.txt's Other_ID_Start property at Unicode 17.0.
    //
    // Recipe to regenerate: copy every "; Other_ID_Start" range from
    // PropList.txt verbatim.
    //
    // Verified by XidIdentifierTests.OtherIdStart_matches_UCD_test.
    private static readonly (int Low, int High)[] OtherIdStart =
    {
        (0x1885, 0x1886),   // MONGOLIAN LETTER ALI GALI BALUDA..THREE BALUDA (Mn)
        (0x2118, 0x2118),   // SCRIPT CAPITAL P (Sm)
        (0x212E, 0x212E),   // ESTIMATED SYMBOL (So)
        (0x309B, 0x309C),   // KATAKANA-HIRAGANA VOICED / SEMI-VOICED SOUND MARK (Sk)
    };

    // PropList.txt's Other_ID_Continue property at Unicode 17.0.
    //
    // Recipe to regenerate: copy every "; Other_ID_Continue" range from
    // PropList.txt verbatim.
    //
    // Verified by XidIdentifierTests.OtherIdContinue_matches_UCD_test.
    private static readonly (int Low, int High)[] OtherIdContinue =
    {
        (0x00B7, 0x00B7),   // MIDDLE DOT (Po)
        (0x0387, 0x0387),   // GREEK ANO TELEIA (Po)
        (0x1369, 0x1371),   // ETHIOPIC DIGIT ONE..NINE (No)
        (0x19DA, 0x19DA),   // NEW TAI LUE THAM DIGIT ONE (No)
        (0x200C, 0x200D),   // ZERO WIDTH NON-JOINER, ZERO WIDTH JOINER (Cf), added to Other_ID_Continue in Unicode 15.1
        (0x30FB, 0x30FB),   // KATAKANA MIDDLE DOT (Po), added in Unicode 15.1
        (0xFF65, 0xFF65),   // HALFWIDTH KATAKANA MIDDLE DOT (Po), added in Unicode 15.1
    };

    // Code points that NFKx closure drops on the way from ID_Start to
    // XID_Start, at Unicode 17.0 (the closure rule is explained at the top of
    // this file). We don't run NFKx to find these: Unicode publishes ID_Start
    // and XID_Start as separate lists, so they're just ID_Start minus
    // XID_Start, per the recipe below.
    //
    // Recipe to regenerate: take every "; ID_Start" range from
    // DerivedCoreProperties.txt and every "; XID_Start" range, and
    // subtract the latter from the former. Each entry that survives is
    // one tuple here.
    //
    // Verified by XidIdentifierTests.NfkxClosureRemovedFromXidStart_matches_UCD_test.
    private static readonly (int Low, int High)[] NfkxClosureRemovedFromXidStart =
    {
        (0x037A, 0x037A),   // GREEK YPOGEGRAMMENI (NFKx: SPACE + IOTA)
        (0x0E33, 0x0E33),   // THAI CHARACTER SARA AM (NFKx: NIKHAHIT + SARA AA)
        (0x0EB3, 0x0EB3),   // LAO VOWEL SIGN AM (NFKx: NIGGAHITA + AA)
        (0x309B, 0x309C),   // KATAKANA-HIRAGANA (SEMI-)VOICED SOUND MARK (NFKx: SPACE + combining mark)
        (0xFC5E, 0xFC63),   // ARABIC LIGATURE SHADDA WITH HARAKAT ISOLATED FORM (6)
        (0xFDFA, 0xFDFB),   // ARABIC LIGATURE SALLALLAHOU / JALLAJALALOUHOU
        (0xFE70, 0xFE70),   // ARABIC FATHATAN ISOLATED FORM
        (0xFE72, 0xFE72),   // ARABIC DAMMATAN ISOLATED FORM
        (0xFE74, 0xFE74),   // ARABIC KASRATAN ISOLATED FORM
        (0xFE76, 0xFE76),   // ARABIC FATHA ISOLATED FORM
        (0xFE78, 0xFE78),   // ARABIC DAMMA ISOLATED FORM
        (0xFE7A, 0xFE7A),   // ARABIC KASRA ISOLATED FORM
        (0xFE7C, 0xFE7C),   // ARABIC SHADDA ISOLATED FORM
        (0xFE7E, 0xFE7E),   // ARABIC SUKUN ISOLATED FORM
        (0xFF9E, 0xFF9F),   // HALFWIDTH KATAKANA VOICED / SEMI-VOICED SOUND MARK
    };

    // Same idea on the continue side.  
    //
    // Recipe to regenerate: take every "; ID_Continue" range from
    // DerivedCoreProperties.txt and every "; XID_Continue" range, and
    // subtract the latter from the former.
    //
    // Verified by XidIdentifierTests.NfkxClosureRemovedFromXidContinue_matches_UCD_test.
    private static readonly (int Low, int High)[] NfkxClosureRemovedFromXidContinue =
    {
        (0x037A, 0x037A),   // GREEK YPOGEGRAMMENI
        (0x309B, 0x309C),   // KATAKANA-HIRAGANA (SEMI-)VOICED SOUND MARK
        (0xFC5E, 0xFC63),   // ARABIC LIGATURE SHADDA WITH HARAKAT ISOLATED FORM
        (0xFDFA, 0xFDFB),   // ARABIC LIGATURE SALLALLAHOU / JALLAJALALOUHOU
        (0xFE70, 0xFE70),   // ARABIC FATHATAN ISOLATED FORM
        (0xFE72, 0xFE72),   // ARABIC DAMMATAN ISOLATED FORM
        (0xFE74, 0xFE74),   // ARABIC KASRATAN ISOLATED FORM
        (0xFE76, 0xFE76),   // ARABIC FATHA ISOLATED FORM
        (0xFE78, 0xFE78),   // ARABIC DAMMA ISOLATED FORM
        (0xFE7A, 0xFE7A),   // ARABIC KASRA ISOLATED FORM
        (0xFE7C, 0xFE7C),   // ARABIC SHADDA ISOLATED FORM
        (0xFE7E, 0xFE7E),   // ARABIC SUKUN ISOLATED FORM
    };

    // Identifier-base category members (L+Nl+Mn+Mc+Nd+Pc) that
    // "- Pattern_Syntax" filters out from XID_Start and
    // XID_Continue.
    //
    // Recipe to regenerate: intersect
    // (Lu+Ll+Lt+Lm+Lo+Nl+Mn+Mc+Nd+Pc per DerivedGeneralCategory.txt)
    // with (Pattern_Syntax per PropList.txt).
    //
    // Verified by XidIdentifierTests.IdCategoriesInPatternSyntax_matches_UCD_test.
    private static readonly (int Low, int High)[] IdCategoriesInPatternSyntax =
    {
        (0x2E2F, 0x2E2F),   // VERTICAL TILDE (Lm by category, Pattern_Syntax-excluded)
    };

    // Identifier-base category members (L+Nl+Mn+Mc+Nd+Pc) that
    // "- Pattern_White_Space" filters out from XID_Start and
    // XID_Continue. At Unicode 17.0 the intersection is empty. The empty
    // table is kept so the formula's "- Pattern_White_Space" step is
    // realized in code, and so a future Unicode release that grew the
    // intersection would surface as a test failure.
    //
    // Recipe to regenerate: intersect
    // (Lu+Ll+Lt+Lm+Lo+Nl+Mn+Mc+Nd+Pc per DerivedGeneralCategory.txt)
    // with (Pattern_White_Space per PropList.txt).
    //
    // Verified by XidIdentifierTests.IdCategoriesInPatternWhiteSpace_matches_UCD_test.
    private static readonly (int Low, int High)[] IdCategoriesInPatternWhiteSpace =
    {
    };

    // ============================================================
    // Public lazy accessors
    // ============================================================

    private static readonly Lazy<TokenSet> _xidStart = new Lazy<TokenSet>(BuildXidStart);
    private static readonly Lazy<TokenSet> _xidContinue = new Lazy<TokenSet>(BuildXidContinue);

    // The XidStart and XidContinue remarks below say "the underscore" in
    // prose and keep the literal "_" inside a <code> block on purpose. DocFX
    // runs a Markdown pass over doc comments, and two bare underscores in
    // one paragraph pair up as emphasis and vanish from the rendered page
    // (the old XidStart text lost both of its quoted underscores that way).
    // Inside a <code> block they're left alone.
    /// <summary>
    /// The set of Unicode scalar values that may begin an identifier per
    /// <a href="https://www.unicode.org/reports/tr31/">UAX #31</a> R1 (XID_Start). Use together with <see cref="XidContinue">TokenSet.XidContinue</see> and
    /// <see cref="Rules.Identifier">Rules.Identifier(TokenSet, TokenSet)</see> for spec-compliant identifier matching.
    /// </summary>
    /// <remarks>
    /// Doesn't include the underscore. For the programming-language profile
    /// that allows a leading underscore, add it as an extra start rune:
    /// <code>
    /// Rules.Identifier(extraStartRunes: TokenSet.Runes("_"))
    /// </code>
    /// </remarks>
    public static TokenSet XidStart => _xidStart.Value;

    /// <summary>
    /// The set of Unicode scalar values that may continue an identifier per
    /// <a href="https://www.unicode.org/reports/tr31/">UAX #31</a> R1 (XID_Continue). Intended for the tail of an identifier match.
    /// </summary>
    /// <remarks>
    /// Includes everything in <see cref="XidStart">TokenSet.XidStart</see> plus combining marks,
    /// decimal digits, and connector punctuation such as the underscore.
    /// </remarks>
    public static TokenSet XidContinue => _xidContinue.Value;
}
