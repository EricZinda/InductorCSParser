# TokenSet.Category allocates a string for every code point above U+FFFF

`TokenSet.BuildCategories` (src/InductorParser/TokenSet.cs, line 1910) scans 0..0x10FFFF and looks up each code point's category. For the 1,048,576 code points above U+FFFF it does this:

```csharp
category = CharUnicodeInfo.GetUnicodeCategory(char.ConvertFromUtf32(codepoint), 0);
```

That's a new two-char string per code point, about a million strings per scan, just to read a category. On desktop .NET it's only slow, since the GC cleans up as it goes. Under Unity WebGL it's a real problem: the garbage collector can't scan the WebAssembly stack, so it only collects between frames, and everything a scan allocates stays alive until the frame ends. A WebAssembly heap also never shrinks once it grows.

## How it showed up

GuitarTabFlow (the UnityTabs repo) builds the set of characters its song search ignores by joining 15 `TokenSet.Category` calls in one static initializer. That's 15 scans and about 15.7 million strings in a single frame. Measured in a WebGL development build in Edge, every heap growth from 192 MB to 673 MB has this stack:

```
SongListView constructor
  SimplifiedSearchText static constructor
    TokenSet.Category
      TokenSet.BuildCategories
        char.ConvertFromUtf32
          String.CreateString -> GC_malloc_atomic -> GC_expand_hp_inner -> sbrk
```

The app's heap went from 32 MB to 641 MB on every launch, which most likely got the tab killed on an iPad when it went to the background (a user's "Hang" bug report). The app works around it for now with its own single scan (UnityTabs src/TabFlow/Library/UnicodeCategorySet.cs).

## Fix

`CharUnicodeInfo.GetUnicodeCategory(int)` is in netstandard2.1 and takes the code point directly, with no string. Use it for the whole range and drop the BMP/supplementary split:

```csharp
UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(codepoint);
```

The compatibility `Rune.GetUnicodeCategory` (src/InductorParser/Compatibility/Rune.cs, line 115) has the same `ConvertFromUtf32` pattern and should get the same change. It's called once per rune rather than in a whole-Unicode scan, so it matters less, but every lexed supplementary character that asks for its category pays for a string today.

While there, it's worth considering a public batched call (something like `TokenSet.Categories(params UnicodeCategory[])`). `BuildCategories` can already scan for several categories in one pass, but only `Letters` uses that, so a caller that wants 15 categories pays for 15 full scans of Unicode even after the string is gone.

## Verify

- A test that `Category(c)` is unchanged for every `UnicodeCategory` value (compare against a set built from `GetUnicodeCategory(int)`, or against the current output saved before the change).
- Measure in a Unity WebGL build: an app that calls `TokenSet.Category` for a few categories at startup shouldn't grow the heap by more than the size of the resulting interval arrays.
- Then UnityTabs can bump its InductorParser package and decide whether to keep UnicodeCategorySet (it still saves 14 scans unless the batched call exists).
