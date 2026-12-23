using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Chneau.OpenHours;

[InlineArray(158)]
public struct Bitmask158
{
    private ulong _element0;
}

/// <summary>
/// A high-performance, zero-allocation parser and interval-math evaluator for OpenStreetMap opening_hours.
/// </summary>
[JsonConverter(typeof(OpenHoursJsonConverter))]
public sealed class OpenHours
{
    private static readonly Lock _poolLock = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, OpenHours> _internPool = new(System.Environment.ProcessorCount * 4, 256, StringComparer.Ordinal);
    private const int MinutesPerWeek = 10080;

    private static readonly OpenHours _empty = new("", [], default);
    private static readonly OpenHours _alwaysOpen = CreateAlwaysOpen();

    private static OpenHours CreateAlwaysOpen()
    {
        var oh = new OpenHours("24/7", [new TimeWindow(0, MinutesPerWeek)], default);
        for (int i = 0; i < 158; i++)
        {
            oh._bitmask[i] = ~0UL;
        }
        return oh;
    }

    private readonly string _expression;
    private readonly TimeWindow[] _windows;
    private Bitmask158 _bitmask;
    // 0 = empty, 1 = always open (single 0..10080 window), 2 = normal.
    // Caching this classification avoids reloading the windows array and its
    // length (plus two window bounds) on every query.
    private readonly byte _kind;

    public string Raw => _expression;
    public TimeWindow[] Windows => (TimeWindow[])_windows.Clone();

    private OpenHours(string expression, TimeWindow[] windows, Bitmask158 bitmask)
    {
        _expression = expression;
        _windows = windows;
        _bitmask = bitmask;
        _kind = windows.Length == 0 ? (byte)0
            : (windows.Length == 1 && windows[0].Start == 0 && windows[0].End == MinutesPerWeek) ? (byte)1
            : (byte)2;
    }

    // The string-keyed parse memo. Bundling the key and value into one
    // thread-local struct keeps the hot lookup down to a single ThreadStatic
    // read (one TLS access, then register compares).
    private struct FastEntry
    {
        public string? Key;
        public OpenHours? Val;
    }

    // Thread-local 2-way set-associative second-level cache for the interning
    // path. The single-slot _fastEntry above handles repeated identical
    // expressions; when several expressions alternate (e.g. parsing one
    // location per iteration), this table avoids hashing the full key and
    // probing the shared ConcurrentDictionary on every call. Every hit is
    // verified by content equality against the stored key, so hash collisions
    // only cause an extra miss and never a wrong result.
    private const int FastMapSets = 256;
    private const int FastMapSetMask = FastMapSets - 1;
    private const int FastMapWays = 2;
    private const int FastMapSize = FastMapSets * FastMapWays;

    [ThreadStatic]
    private static FastEntry _fastEntry;
    [ThreadStatic]
    private static FastEntry[]? _fastMap;
    [ThreadStatic]
    private static byte[]? _fastJsonBytes;
    [ThreadStatic]
    private static OpenHours? _fastJsonVal;

    // Exact ordinal UTF-16 equality without the non-inlined string.Equals
    // machinery: the hashed keys are typically short, so compare them a
    // Vector128 (8 code units) at a time and finish the tail one char at a
    // time. Callers have already ruled out reference equality and null.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool KeysEqualContent(string a, string b)
    {
        int len = b.Length;
        if (a.Length != len)
        {
            return false;
        }
        ref char ar = ref MemoryMarshal.GetReference(a.AsSpan());
        ref char br = ref MemoryMarshal.GetReference(b.AsSpan());
        // Compare from the end first: scheduling expressions usually share a
        // weekday prefix and differ in the trailing times, so mismatches are
        // rejected by the final character or vector.
        int i = len;
        while (i > 0 && (i & 7) != 0)
        {
            i--;
            if (Unsafe.Add(ref ar, i) != Unsafe.Add(ref br, i))
            {
                return false;
            }
        }
        for (; i >= 8; i -= 8)
        {
            var va = Vector128.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref ar, i - 8)));
            var vb = Vector128.LoadUnsafe(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref br, i - 8)));
            if ((va ^ vb) != Vector128<ushort>.Zero)
            {
                return false;
            }
        }
        return true;
    }

    // Vectorised exact byte equality (32-byte AVX2 chunks when available,
    // 16-byte otherwise) for the JSON payload memo. Avoids the call into the
    // general span SequenceEqual helper on the repeated-payload hot path.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool BytesEqual(ReadOnlySpan<byte> a, byte[] b)
    {
        int len = a.Length;
        if (len != b.Length)
        {
            return false;
        }
        if (len == 0)
        {
            return true;
        }
        ref byte ar = ref MemoryMarshal.GetReference(a);
        ref byte br = ref MemoryMarshal.GetArrayDataReference(b);
        int i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            for (; i + 32 <= len; i += 32)
            {
                if ((Vector256.LoadUnsafe(ref ar, (nuint)i) ^ Vector256.LoadUnsafe(ref br, (nuint)i)) != Vector256<byte>.Zero)
                {
                    return false;
                }
            }
        }
        for (; i + 16 <= len; i += 16)
        {
            if ((Vector128.LoadUnsafe(ref ar, (nuint)i) ^ Vector128.LoadUnsafe(ref br, (nuint)i)) != Vector128<byte>.Zero)
            {
                return false;
            }
        }
        for (; i < len; i++)
        {
            if (Unsafe.Add(ref ar, i) != Unsafe.Add(ref br, i))
            {
                return false;
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FastHash(string s)
    {
        // Sample the first, middle and last 4 UTF-16 code units with three
        // unaligned 64-bit loads instead of scanning the whole string. The
        // slot only needs to spread distinct keys: every hit is verified by
        // content equality, so collisions are merely an extra miss.
        int len = s.Length;
        if (len >= 8)
        {
            ref char baseRef = ref MemoryMarshal.GetReference(s.AsSpan());
            ulong a = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<char, byte>(ref baseRef));
            ulong b = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<char, byte>(ref Unsafe.Add(ref baseRef, len - 4)));
            ulong m = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<char, byte>(ref Unsafe.Add(ref baseRef, (len >> 1) - 2)));
            ulong h = (a ^ (b * 0x9E3779B97F4A7C15UL) ^ m ^ (ulong)len) * 0xFF51AFD7ED558CCDUL;
            return (int)(h >> 56) & FastMapSetMask;
        }
        uint hash = (uint)len * 0x9E3779B1u;
        for (int i = 0; i < len; i++)
        {
            hash = (hash ^ s[i]) * 16777619u;
        }
        return (int)((hash ^ (hash >> 16)) & FastMapSetMask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static OpenHours From(string? expression) => Parse(expression);

    // Fast path kept deliberately tiny so the JIT can inline the common
    // "same expression as last time" case straight into callers (e.g. a tight
    // parse loop). All of the cold work lives in ParseStringSlow, which the JIT
    // is told not to inline.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static OpenHours Parse(string? expression)
    {
        if (expression is null)
        {
            return _empty;
        }

        var e = _fastEntry;
        if (ReferenceEquals(e.Key, expression))
        {
            return e.Val!;
        }

        if (expression.Length == 0)
        {
            return _empty;
        }

        if (e.Key is not null && KeysEqualContent(e.Key, expression))
        {
            return e.Val!;
        }

        return ParseStringSlow(expression);
    }

    /// <summary>Parses an expression without consulting or populating the intern cache.</summary>
    public static OpenHours ParseUncached(string? expression)
    {
        if (expression is null || expression.Length == 0)
        {
            return _empty;
        }
        var trimmed = expression.Trim();
        if (trimmed.Length == 0)
        {
            return _empty;
        }
        if (trimmed.Length == 4 && (ReferenceEquals(trimmed, "24/7") || trimmed == "24/7"))
        {
            return _alwaysOpen;
        }
        return ParseUncached(expression, trimmed);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static OpenHours ParseStringSlow(string expression)
    {
        if (expression.Length == 4 && (ReferenceEquals(expression, "24/7") || expression == "24/7"))
        {
            return _alwaysOpen;
        }

        var map = _fastMap;
        if (map is not null)
        {
            int baseIdx = FastHash(expression) << 1;
            ref var first = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(map), baseIdx);
            if (first.Val is { } hit && (ReferenceEquals(first.Key, expression) || KeysEqualContent(first.Key!, expression)))
            {
                return hit;
            }
            ref var second = ref Unsafe.Add(ref first, 1);
            if (second.Val is { } hit2 && (ReferenceEquals(second.Key, expression) || KeysEqualContent(second.Key!, expression)))
            {
                return hit2;
            }
        }

        if (_internPool.TryGetValue(expression, out var cached))
        {
            Remember(expression, cached);
            return cached;
        }

        var trimmed = expression.Trim();
        if (trimmed.Length == 0)
        {
            return _empty;
        }

        OpenHours result;
        if (trimmed == "24/7")
        {
            result = _alwaysOpen;
        }
        else
        {
            result = ParseUncached(expression, trimmed);
        }

        lock (_poolLock)
        {
            if (_internPool.TryGetValue(expression, out var existing))
            {
                result = existing;
            }
            else
            {
                _internPool.TryAdd(expression, result);
            }
        }
        Remember(expression, result);
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Remember(string key, OpenHours value)
    {
        _fastEntry = new FastEntry { Key = key, Val = value };
        var map = _fastMap ??= new FastEntry[FastMapSize];
        int baseIdx = FastHash(key) << 1;
        ref var first = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(map), baseIdx);
        if (first.Val is null || ReferenceEquals(first.Key, key) || KeysEqualContent(first.Key!, key))
        {
            first = new FastEntry { Key = key, Val = value };
            return;
        }
        ref var second = ref Unsafe.Add(ref first, 1);
        if (second.Val is null || ReferenceEquals(second.Key, key) || KeysEqualContent(second.Key!, key))
        {
            second = new FastEntry { Key = key, Val = value };
            return;
        }
        second = first;
        first = new FastEntry { Key = key, Val = value };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static OpenHours Parse(ReadOnlySpan<char> expressionSpan)
    {
        if (expressionSpan.IsEmpty)
        {
            return _empty;
        }

        if (expressionSpan.Equals("24/7", StringComparison.Ordinal))
        {
            return _alwaysOpen;
        }

        if (_internPool.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(expressionSpan, out var cached))
        {
            return cached;
        }

        var trimmed = expressionSpan.Trim();
        if (trimmed.IsEmpty)
        {
            return _empty;
        }

        if (trimmed.Equals("24/7", StringComparison.Ordinal))
        {
            return _alwaysOpen;
        }

        if (_internPool.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(trimmed, out var cachedTrimmed))
        {
            return cachedTrimmed;
        }

        string rawString = expressionSpan.ToString();
        var result = ParseUncached(rawString, rawString.Trim());
        // Publish under _poolLock and re-check: if another thread interned the
        // same expression concurrently, return the canonical instance rather
        // than our own (a TryAdd outside the lock can lose the race and leak a
        // non-canonical duplicate, defeating ReferenceEquals fast paths).
        lock (_poolLock)
        {
            if (_internPool.TryGetValue(rawString, out var existing))
            {
                return existing;
            }
            _internPool.TryAdd(rawString, result);
            return result;
        }
    }

    // The UTF-8 decode memo (last payload bytes + decoded instance) is kept in
    // two flat ThreadStatic fields, so a repeated payload costs no extra heap
    // indirection: one byte-array load plus one vectorised span compare skips
    // the quote checks, escape scan, UTF-8 -> UTF-16 transcode and intern-pool
    // lookup.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static OpenHours? DecodeJson(ReadOnlySpan<byte> utf8Json)
    {
        // Fast path: exact match against the last decoded payload (quotes
        // included), so a hit needs no quote checks, slicing or length test.
        var bytes = _fastJsonBytes;
        if (bytes is not null && BytesEqual(utf8Json, bytes))
        {
            return _fastJsonVal!;
        }
        return DecodeJsonMiss(utf8Json);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [SkipLocalsInit]
    private static OpenHours? DecodeJsonMiss(ReadOnlySpan<byte> utf8Json)
    {
        if (utf8Json.Length >= 2 && utf8Json[0] == (byte)'"' && utf8Json[^1] == (byte)'"')
        {
            var inner = utf8Json[1..^1];
            int len = inner.Length;
            if (len == 0)
            {
                return _empty;
            }

            if (!HasJsonEscape(inner))
            {
                Span<char> chars = stackalloc char[len];
                for (int i = 0; i < len; i++)
                {
                    chars[i] = (char)inner[i];
                }
                var parsed = Parse(chars);
                _fastEntry = new FastEntry { Key = parsed.Raw, Val = parsed };
                _fastJsonBytes = utf8Json.ToArray();
                _fastJsonVal = parsed;
                return parsed;
            }
        }

        return DecodeJsonSlow(utf8Json);
    }

    private static bool HasJsonEscape(ReadOnlySpan<byte> bytes)
    {
        for (int i = 0; i < bytes.Length; i++)
        {
            byte b = bytes[i];
            if (b == (byte)'\\' || b < 0x20)
            {
                return true;
            }
        }
        return false;
    }

    private static OpenHours? DecodeJsonSlow(ReadOnlySpan<byte> utf8Json)
    {
        var reader = new Utf8JsonReader(utf8Json);
        if (!reader.Read()) return null;
        if (reader.TokenType == JsonTokenType.Null) return null;
        if (reader.TokenType != JsonTokenType.String) return null;
        var s = reader.GetString();
        return s is not null ? Parse(s) : null;
    }

    // [SkipLocalsInit] is sound here: every stackalloc slot in this method and
    // the callees it feeds (Bake/SubtractInPlace write each entry before it is
    // read) is fully initialised before use, so the JIT's zero-init is wasted.
    [SkipLocalsInit]
    private static OpenHours ParseUncached(string rawExpression, string trimmed)
    {
        Span<OpeningRule> rules = stackalloc OpeningRule[8];
        int ruleCount = 0;

        var remaining = trimmed.AsSpan();
        while (remaining.Length > 0)
        {
            int idx = remaining.IndexOf(';');
            ReadOnlySpan<char> part;
            if (idx >= 0)
            {
                part = remaining[..idx].Trim();
                remaining = remaining[(idx + 1)..];
            }
            else
            {
                part = remaining.Trim();
                remaining = default;
            }

            if (part.Length > 0)
            {
                var rule = ParseRule(part);
                if (rule.DayMask > 0 && (rule.IsAllDay || rule.NumRanges > 0))
                {
                    if (ruleCount < rules.Length)
                    {
                        rules[ruleCount++] = rule;
                    }
                }
            }
        }

        var baked = Bake(rules[..ruleCount]);
        var oh = new OpenHours(rawExpression, baked, default);
        BakeBitmask(baked, ref oh._bitmask);
        return oh;
    }

    private static void BakeBitmask(TimeWindow[] windows, ref Bitmask158 bm)
    {
        foreach (var w in windows)
        {
            int start = w.Start < 0 ? 0 : w.Start;
            int end = w.End > MinutesPerWeek ? MinutesPerWeek : w.End;
            if (start >= end) continue;

            int startWord = start >> 6;
            int endWord = (end - 1) >> 6;
            int startBit = start & 63;
            int endBit = (end - 1) & 63;

            if (startWord == endWord)
            {
                ulong mask = ((1UL << (endBit - startBit + 1)) - 1UL) << startBit;
                bm[startWord] |= mask;
            }
            else
            {
                bm[startWord] |= (~0UL) << startBit;
                for (int i = startWord + 1; i < endWord; i++)
                {
                    bm[i] = ~0UL;
                }
                bm[endWord] |= (~0UL) >> (63 - endBit);
            }
        }
    }

    private static OpeningRule ParseRule(ReadOnlySpan<char> ruleSpan)
    {
        var rule = new OpeningRule();
        var span = ruleSpan.Trim();

        bool isOff = false;
        if (span.EndsWith("off", StringComparison.OrdinalIgnoreCase))
        {
            isOff = true;
            span = span[..^3].Trim();
        }
        else if (span.EndsWith("closed", StringComparison.OrdinalIgnoreCase))
        {
            isOff = true;
            span = span[..^6].Trim();
        }
        else if (span.EndsWith("open", StringComparison.OrdinalIgnoreCase))
        {
            span = span[..^4].Trim();
        }

        rule.IsOff = isOff;

        if (span.IsEmpty)
        {
            if (!isOff)
            {
                rule.DayMask = 0b1111111;
                rule.IsAllDay = true;
            }
            return rule;
        }

        int firstDigitOrPlus = -1;
        for (int i = 0; i < span.Length; i++)
        {
            if (char.IsAsciiDigit(span[i]) || span[i] == ':')
            {
                firstDigitOrPlus = i;
                break;
            }
        }

        ReadOnlySpan<char> dayPart;
        ReadOnlySpan<char> timePart;

        if (firstDigitOrPlus == -1)
        {
            dayPart = span;
            timePart = default;
        }
        else if (firstDigitOrPlus == 0)
        {
            dayPart = default;
            timePart = span;
        }
        else
        {
            dayPart = span[..firstDigitOrPlus].Trim();
            timePart = span[firstDigitOrPlus..].Trim();
        }

        if (dayPart.Length > 0)
        {
            rule.DayMask = ParseDayMask(dayPart);
        }
        else
        {
            rule.DayMask = 0b1111111;
        }

        if (timePart.Length > 0)
        {
            ParseTimes(timePart, ref rule);
            rule.IsAllDay = false;
        }
        else
        {
            rule.IsAllDay = true;
        }

        return rule;
    }

    private static int ParseDayMask(ReadOnlySpan<char> dayPart)
    {
        int mask = 0;
        var remaining = dayPart;
        while (remaining.Length > 0)
        {
            int idx = remaining.IndexOf(',');
            ReadOnlySpan<char> group;
            if (idx >= 0)
            {
                group = remaining[..idx].Trim();
                remaining = remaining[(idx + 1)..];
            }
            else
            {
                group = remaining.Trim();
                remaining = default;
            }

            if (group.Length == 0)
            {
                continue;
            }

            int dashIdx = group.IndexOf('-');
            if (dashIdx >= 0)
            {
                var p1 = group[..dashIdx].Trim();
                var p2 = group[(dashIdx + 1)..].Trim();
                int start = DayToIndex(p1);
                int end = DayToIndex(p2);
                if (start != -1 && end != -1)
                {
                    for (int curr = start; ; curr = (curr + 1) % 7)
                    {
                        mask |= (1 << curr);
                        if (curr == end)
                        {
                            break;
                        }
                    }
                }
                else
                {
                    return 0;
                }
            }
            else
            {
                int dayIdx = DayToIndex(group);
                if (dayIdx != -1)
                {
                    mask |= (1 << dayIdx);
                }
                else
                {
                    return 0;
                }
            }
        }
        return mask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int DayToIndex(ReadOnlySpan<char> s)
    {
        s = s.Trim();
        if (s.Length < 2)
        {
            return -1;
        }
        char c0 = (char)(s[0] | 0x20);
        char c1 = (char)(s[1] | 0x20);
        int pair = (c0 << 8) | c1;

        switch (pair)
        {
            case ('m' << 8) | 'o':
                if (s.Length == 2 || s.Equals("mon", StringComparison.OrdinalIgnoreCase) || s.Equals("monday", StringComparison.OrdinalIgnoreCase)) return 0;
                break;
            case ('t' << 8) | 'u':
                if (s.Length == 2 || s.Equals("tue", StringComparison.OrdinalIgnoreCase) || s.Equals("tues", StringComparison.OrdinalIgnoreCase) || s.Equals("tuesday", StringComparison.OrdinalIgnoreCase)) return 1;
                break;
            case ('w' << 8) | 'e':
                if (s.Length == 2 || s.Equals("wed", StringComparison.OrdinalIgnoreCase) || s.Equals("wednesday", StringComparison.OrdinalIgnoreCase)) return 2;
                break;
            case ('t' << 8) | 'h':
                if (s.Length == 2 || s.Equals("thu", StringComparison.OrdinalIgnoreCase) || s.Equals("thur", StringComparison.OrdinalIgnoreCase) || s.Equals("thurs", StringComparison.OrdinalIgnoreCase) || s.Equals("thursday", StringComparison.OrdinalIgnoreCase)) return 3;
                break;
            case ('f' << 8) | 'r':
                if (s.Length == 2 || s.Equals("fri", StringComparison.OrdinalIgnoreCase) || s.Equals("friday", StringComparison.OrdinalIgnoreCase)) return 4;
                break;
            case ('s' << 8) | 'a':
                if (s.Length == 2 || s.Equals("sat", StringComparison.OrdinalIgnoreCase) || s.Equals("saturday", StringComparison.OrdinalIgnoreCase)) return 5;
                break;
            case ('s' << 8) | 'u':
                if (s.Length == 2 || s.Equals("sun", StringComparison.OrdinalIgnoreCase) || s.Equals("sunday", StringComparison.OrdinalIgnoreCase)) return 6;
                break;
        }
        return -1;
    }

    private static void ParseTimes(ReadOnlySpan<char> timePart, ref OpeningRule rule)
    {
        var remaining = timePart;
        while (remaining.Length > 0)
        {
            int idx = remaining.IndexOf(',');
            ReadOnlySpan<char> group;
            if (idx >= 0)
            {
                group = remaining[..idx].Trim();
                remaining = remaining[(idx + 1)..];
            }
            else
            {
                group = remaining.Trim();
                remaining = default;
            }

            if (group.Length == 0)
            {
                continue;
            }

            if (group.Equals("24/7", StringComparison.Ordinal) || group.Equals("00:00-24:00", StringComparison.Ordinal) || group.Equals("00:00-00:00", StringComparison.Ordinal))
            {
                rule.AddRange(new TimeRange(0, 1440, 0));
            }
            else
            {
                int dashIdx = group.IndexOf('-');
                if (dashIdx >= 0)
                {
                    var p1 = group[..dashIdx].Trim();
                    var p2 = group[(dashIdx + 1)..].Trim();
                    if (TryParseTimeMin(p1, out int s) && TryParseTimeMin(p2, out int e))
                    {
                        if (s == 0 && e == 0)
                        {
                            rule.AddRange(new TimeRange(0, 1440, 0));
                        }
                        else if (s < e)
                        {
                            rule.AddRange(new TimeRange(s, e, 0));
                        }
                        else if (s > e)
                        {
                            rule.AddRange(new TimeRange(s, 1440, 0));
                            rule.AddRange(new TimeRange(0, e, 1));
                        }
                    }
                }
                else if (group.EndsWith('+') && TryParseTimeMin(group[..^1].Trim(), out int sOnly))
                {
                    rule.AddRange(new TimeRange(sOnly, 1440, 0));
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryParseTimeMin(ReadOnlySpan<char> s, out int minutes)
    {
        s = s.Trim();
        if (s.Equals("24:00", StringComparison.Ordinal))
        {
            minutes = 1440;
            return true;
        }

        // Fast path for HH:MM (5 chars)
        if (s.Length == 5 && s[2] == ':')
        {
            uint h0 = (uint)(s[0] - '0');
            uint h1 = (uint)(s[1] - '0');
            uint m0 = (uint)(s[3] - '0');
            uint m1 = (uint)(s[4] - '0');
            if ((h0 | h1 | m0 | m1) < 10)
            {
                int h = (int)(h0 * 10 + h1);
                int m = (int)(m0 * 10 + m1);
                if ((uint)h < 24 && (uint)m < 60)
                {
                    minutes = h * 60 + m;
                    return true;
                }
            }
            minutes = 0;
            return false;
        }

        // Fast path for H:MM (4 chars)
        if (s.Length == 4 && s[1] == ':')
        {
            uint h0 = (uint)(s[0] - '0');
            uint m0 = (uint)(s[2] - '0');
            uint m1 = (uint)(s[3] - '0');
            if ((h0 | m0 | m1) < 10)
            {
                int m = (int)(m0 * 10 + m1);
                if ((uint)m < 60)
                {
                    minutes = (int)h0 * 60 + m;
                    return true;
                }
            }
            minutes = 0;
            return false;
        }

        int colonIdx = s.IndexOf(':');
        if (colonIdx >= 1 && colonIdx < s.Length - 1)
        {
            if (ParseDigits(s[..colonIdx], out int h) && ParseDigits(s[(colonIdx + 1)..], out int m) && h is >= 0 and < 24 && m is >= 0 and < 60)
            {
                minutes = h * 60 + m;
                return true;
            }
        }

        minutes = 0;
        return false;
    }

    private static bool ParseDigits(ReadOnlySpan<char> s, out int val)
    {
        s = s.Trim();
        if (s.Length == 1 && char.IsAsciiDigit(s[0]))
        {
            val = s[0] - '0';
            return true;
        }
        if (s.Length == 2 && char.IsAsciiDigit(s[0]) && char.IsAsciiDigit(s[1]))
        {
            val = (s[0] - '0') * 10 + (s[1] - '0');
            return true;
        }
        val = 0;
        return false;
    }

    [SkipLocalsInit]
    private static TimeWindow[] Bake(ReadOnlySpan<OpeningRule> rules)
    {
        Span<TimeWindow> openBuf = stackalloc TimeWindow[32];
        int openCount = 0;

        Span<TimeWindow> ruleBuf = stackalloc TimeWindow[16];

        foreach (ref readonly var rule in rules)
        {
            int ruleCount = 0;
            for (int day = 0; day < 7; day++)
            {
                if ((rule.DayMask & (1 << day)) == 0)
                {
                    continue;
                }

                if (rule.IsAllDay)
                {
                    int dayOffset = day * 1440;
                    ruleBuf[ruleCount++] = new TimeWindow(dayOffset, dayOffset + 1440);
                }
                else
                {
                    for (int k = 0; k < rule.NumRanges; k++)
                    {
                        var r = rule.GetRange(k);
                        int start = (day + r.DayOffset) * 1440 + r.StartMin;
                        int end = (day + r.DayOffset) * 1440 + r.EndMin;

                        if (start < MinutesPerWeek && end <= MinutesPerWeek)
                        {
                            ruleBuf[ruleCount++] = new TimeWindow(start, end);
                        }
                        else if (start < MinutesPerWeek && end > MinutesPerWeek)
                        {
                            ruleBuf[ruleCount++] = new TimeWindow(start, MinutesPerWeek);
                            ruleBuf[ruleCount++] = new TimeWindow(0, end - MinutesPerWeek);
                        }
                        else
                        {
                            ruleBuf[ruleCount++] = new TimeWindow(start - MinutesPerWeek, end - MinutesPerWeek);
                        }
                    }
                }
            }

            if (!rule.IsOff)
            {
                for (int i = 0; i < ruleCount; i++)
                {
                    openBuf[openCount++] = ruleBuf[i];
                }
                openCount = MergeInPlace(openBuf[..openCount]);
            }
            else
            {
                openCount = SubtractInPlace(openBuf, openCount, ruleBuf[..ruleCount]);
            }
        }

        var result = new TimeWindow[openCount];
        openBuf[..openCount].CopyTo(result);
        return result;
    }

    private static int MergeInPlace(Span<TimeWindow> windows)
    {
        if (windows.Length <= 1)
        {
            return windows.Length;
        }

        SortWindows(windows);

        int writeIdx = 0;
        for (int i = 1; i < windows.Length; i++)
        {
            if (windows[i].Start <= windows[writeIdx].End)
            {
                if (windows[i].End > windows[writeIdx].End)
                {
                    windows[writeIdx] = new TimeWindow(windows[writeIdx].Start, windows[i].End);
                }
            }
            else
            {
                writeIdx++;
                windows[writeIdx] = windows[i];
            }
        }
        return writeIdx + 1;
    }

    private static void SortWindows(Span<TimeWindow> windows)
    {
        for (int i = 1; i < windows.Length; i++)
        {
            var key = windows[i];
            int j = i - 1;
            while (j >= 0 && windows[j].Start > key.Start)
            {
                windows[j + 1] = windows[j];
                j--;
            }
            windows[j + 1] = key;
        }
    }

    [SkipLocalsInit]
    private static int SubtractInPlace(Span<TimeWindow> source, int sourceCount, Span<TimeWindow> subtrahends)
    {
        int subCount = MergeInPlace(subtrahends);
        var subs = subtrahends[..subCount];

        Span<TimeWindow> nextBuf = stackalloc TimeWindow[32];

        for (int i = 0; i < subs.Length; i++)
        {
            ref readonly var sub = ref subs[i];
            int nextCount = 0;

            for (int j = 0; j < sourceCount; j++)
            {
                ref readonly var s = ref source[j];
                if (sub.Start >= s.End || sub.End <= s.Start)
                {
                    nextBuf[nextCount++] = s;
                }
                else
                {
                    if (sub.Start > s.Start)
                    {
                        nextBuf[nextCount++] = new TimeWindow(s.Start, sub.Start);
                    }
                    if (sub.End < s.End)
                    {
                        nextBuf[nextCount++] = new TimeWindow(sub.End, s.End);
                    }
                }
            }

            for (int k = 0; k < nextCount; k++)
            {
                source[k] = nextBuf[k];
            }
            sourceCount = nextCount;
        }
        return sourceCount;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsOpen(DateTime dateTime)
    {
        // The bitmask and the window array are built together, so the mask is
        // all-zero exactly when there are no windows. Testing the bit alone is
        // therefore equivalent to the previous explicit "_windows.Length == 0"
        // guard and avoids touching the (array-typed) windows field here.
        ulong totalMinutes = (ulong)dateTime.Ticks / (ulong)TimeSpan.TicksPerMinute;
        int weekMinute = (int)(totalMinutes % (ulong)MinutesPerWeek);
        return (_bitmask[weekMinute >> 6] & (1UL << (weekMinute & 63))) != 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Match(DateTime dateTime) => IsOpen(dateTime);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public DateTime? GetCurrentShiftEnd(DateTime dt)
    {
        if (_kind != 2) return null;

        long ticks = dt.Ticks;
        var (min, totalMinutes) = GetWeekMinute(ticks);
        int n = _windows.Length;
        int idx = FindFirstWindowStartingAtOrAfter(min);
        if (idx >= n || _windows[idx].Start > min)
        {
            return null;
        }

        ref readonly var window = ref _windows[idx];
        int diffMin = window.End - min;

        if (idx == n - 1 && window.End == MinutesPerWeek && _windows[0].Start == 0)
        {
            diffMin = (MinutesPerWeek - min) + _windows[0].End;
        }

        return dt.AddTicks((totalMinutes + diffMin) * TimeSpan.TicksPerMinute - ticks);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TimeSpan? GetTimeToOpen(DateTime from)
    {
        if (_kind != 2) return _kind == 0 ? null : TimeSpan.Zero;

        long ticks = from.Ticks;
        var (t, totalMinutes) = GetWeekMinute(ticks);
        int e = TblRef(EnsureTbl(), t);
        if ((e & TblOpenBit) != 0)
        {
            return TimeSpan.Zero;
        }
        return new TimeSpan((totalMinutes + (e & (TblOpenBit - 1))) * TimeSpan.TicksPerMinute - ticks);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TimeSpan? GetTimeToOpenForDuration(DateTime from, TimeSpan duration)
    {
        long waitTicks = GetWaitTicksForDuration(from, duration);
        return waitTicks < 0 ? null : new TimeSpan(waitTicks);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public DateTime? When(DateTime from, TimeSpan duration)
    {
        long waitTicks = GetWaitTicksForDuration(from, duration);
        if (waitTicks < 0) return null;
        return waitTicks == 0 ? from : from.AddTicks(waitTicks);
    }

    // Searches the per-minute transition table for the first open block long
    // enough to hold the requested duration. Each iteration jumps directly to
    // the next open block via two table loads (current block length + following
    // gap), so the cost is O(number of too-short blocks) instead of scanning
    // the whole window array twice. Returns -1 when no block qualifies and 0
    // when "from" is already inside a long-enough block.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long GetWaitTicksForDuration(DateTime from, TimeSpan duration)
    {
        if (_kind == 0) return -1;
        long durTicks = duration.Ticks;
        if (durTicks <= 0) return 0;
        if (durTicks > (long)MinutesPerWeek * TimeSpan.TicksPerMinute) return -1;
        if (_kind == 1) return 0;

        long ticks = from.Ticks;
        var (t, totalMinutes) = GetWeekMinute(ticks);
        long subMinuteTicks = ticks - totalMinutes * TimeSpan.TicksPerMinute;
        var tbl = EnsureTbl();
        int e = TblRef(tbl, t);
        int totalDelta;
        int nextStart;
        if ((e & TblOpenBit) != 0)
        {
            int remMin = e & (TblOpenBit - 1);
            long remTicks = (long)remMin * TimeSpan.TicksPerMinute - subMinuteTicks;
            if (remTicks >= durTicks) return 0;

            int closedAt = t + remMin;
            if (closedAt >= MinutesPerWeek) closedAt -= MinutesPerWeek;
            int gap = TblRef(tbl, closedAt) & (TblOpenBit - 1);
            totalDelta = remMin + gap;
            nextStart = closedAt + gap;
            if (nextStart >= MinutesPerWeek) nextStart -= MinutesPerWeek;
        }
        else
        {
            int gap = e & (TblOpenBit - 1);
            totalDelta = gap;
            nextStart = t + gap;
            if (nextStart >= MinutesPerWeek) nextStart -= MinutesPerWeek;
        }

        while (totalDelta <= MinutesPerWeek)
        {
            int blockLen = TblRef(tbl, nextStart) & (TblOpenBit - 1);
            if ((long)blockLen * TimeSpan.TicksPerMinute >= durTicks)
            {
                return (long)totalDelta * TimeSpan.TicksPerMinute - subMinuteTicks;
            }

            int blockEnd = nextStart + blockLen;
            if (blockEnd >= MinutesPerWeek) blockEnd -= MinutesPerWeek;
            int nextGap = TblRef(tbl, blockEnd) & (TblOpenBit - 1);
            totalDelta += blockLen + nextGap;
            nextStart = blockEnd + nextGap;
            if (nextStart >= MinutesPerWeek) nextStart -= MinutesPerWeek;
        }

        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public (bool IsOpen, TimeSpan Duration) NextDur(DateTime dt)
    {
        if (_kind != 2)
        {
            return _kind == 0
                ? (false, TimeSpan.Zero)
                : (true, new TimeSpan((long)MinutesPerWeek * TimeSpan.TicksPerMinute));
        }

        long ticks = dt.Ticks;
        var (t, totalMinutes) = GetWeekMinute(ticks);
        int e = TblRef(EnsureTbl(), t);
        bool open = (e & TblOpenBit) != 0;
        return (open, new TimeSpan((totalMinutes + (e & (TblOpenBit - 1))) * TimeSpan.TicksPerMinute - ticks));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public (bool IsOpen, DateTime NextDate) NextDate(DateTime dt)
    {
        if (_kind != 2)
        {
            return _kind == 0
                ? (false, dt)
                : (true, dt.AddTicks((long)MinutesPerWeek * TimeSpan.TicksPerMinute));
        }

        long ticks = dt.Ticks;
        var (t, totalMinutes) = GetWeekMinute(ticks);
        int e = TblRef(EnsureTbl(), t);
        bool open = (e & TblOpenBit) != 0;
        long durTicks = (totalMinutes + (e & (TblOpenBit - 1))) * TimeSpan.TicksPerMinute - ticks;
        return (open, dt.AddTicks(durTicks));
    }

    // Lazily built per-minute transition table, packed to ushort so the old
    // int[10080] footprint (40 KB/instance) drops to 20 KB, and published with
    // Volatile.Write. tbl[m] = (open << 15) | minutes-to-next-transition, so a
    // single 16-bit load answers both the open flag and the distance (the value
    // is always 1..10080 < 2^15). That removes the extra bitmask load the old
    // code needed alongside the table, and the Volatile fence removes the
    // weak-memory publication hazard of the former plain _tbl field on interned,
    // thread-shared instances.
    private const int TblOpenBit = 0x8000;
    private ushort[]? _tbl;

    // Hot accessor kept tiny so the JIT inlines the common "table already
    // built" case straight into the query methods: one acquire-load plus a
    // null test, with the (rare, large) construction body pushed out to a
    // non-inlined builder. Previously every query paid a call to EnsureTbl.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ushort[] EnsureTbl()
    {
        var cached = Volatile.Read(ref _tbl);
        return cached ?? BuildTbl();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref ushort TblRef(ushort[] tbl, int minute) =>
        ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(tbl), minute);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ushort[] BuildTbl()
    {
        var cached = Volatile.Read(ref _tbl);
        if (cached is not null) return cached;

        int n = _windows.Length;
        var tbl = new ushort[MinutesPerWeek];
        for (int i = 0; i < n; i++)
        {
            int s0 = _windows[i].Start, e0 = _windows[i].End;
            int blockEnd = e0;
            if (i == n - 1 && e0 == MinutesPerWeek && _windows[0].Start == 0)
            {
                blockEnd = MinutesPerWeek + _windows[0].End;
            }
            for (int m = s0; m < e0; m++) tbl[m] = (ushort)(TblOpenBit | (blockEnd - m));
        }
        for (int i = 0; i + 1 < n; i++)
        {
            int a = _windows[i].End, b = _windows[i + 1].Start;
            for (int m = a; m < b; m++) tbl[m] = (ushort)(b - m);
        }
        if (n > 0)
        {
            int a = _windows[n - 1].End, b = _windows[0].Start;
            for (int m = a; m < MinutesPerWeek; m++) tbl[m] = (ushort)((MinutesPerWeek - m) + b);
            for (int m = 0; m < b; m++) tbl[m] = (ushort)(b - m);
        }

        // Idempotent publish with release semantics: concurrent builders compute
        // identical contents, so whichever store wins is correct.
        Volatile.Write(ref _tbl, tbl);
        return tbl;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int FindFirstWindowStartingAtOrAfter(int t)
    {
        int n = _windows.Length;
        if (n <= 16)
        {
            for (int i = 0; i < n; i++)
            {
                if (_windows[i].End > t) return i;
            }
            return n;
        }

        int low = 0;
        int high = n - 1;
        int result = n;
        while (low <= high)
        {
            int mid = (low + high) >>> 1;
            if (_windows[mid].End > t)
            {
                result = mid;
                if (mid == 0) break;
                high = mid - 1;
            }
            else
            {
                low = mid + 1;
            }
        }
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (int WeekMinute, long TotalMinutes) GetWeekMinute(long ticks)
    {
        // Unsigned division: DateTime.Ticks is always >= 0, so this is exact and
        // lets the JIT use a single multiply-shift rather than sign-corrected ones.
        long totalMinutes = (long)((ulong)ticks / (ulong)TimeSpan.TicksPerMinute);
        int weekMinute = (int)((ulong)totalMinutes % (ulong)MinutesPerWeek);
        return (weekMinute, totalMinutes);
    }

    public override string ToString() => _expression;
}

public sealed class OpenHoursJsonConverter : JsonConverter<OpenHours>
{
    // Thread-local fast path for the common case of deserializing the same
    // expression repeatedly (e.g. bulk JSON loads). Bytes of the last decoded
    // UTF-8 JSON string value are cached so a repeated value skips both the
    // UTF-8 -> UTF-16 decode and the intern-pool dictionary lookup.
    [ThreadStatic]
    private static byte[]? _fastJsonBytes;
    [ThreadStatic]
    private static int _fastJsonLen;
    [ThreadStatic]
    private static OpenHours? _fastJsonVal;

    [SkipLocalsInit]
    public override OpenHours? Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options
    )
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.HasValueSequence)
        {
            // Fallback for multi-segment input: use the string-based path.
            return reader.GetString() is { } expr ? OpenHours.Parse(expr) : null;
        }

        var span = reader.ValueSpan;

        // Fast path: same UTF-8 bytes as the previous value.
        int len = span.Length;
        if (len == _fastJsonLen && _fastJsonVal is { } cached && _fastJsonBytes is { } buf && span.SequenceEqual(buf.AsSpan(0, len)))
        {
            return cached;
        }

        if (span.IsEmpty)
        {
            return OpenHours.Parse("");
        }

        Span<char> chars = stackalloc char[span.Length];
        int written = System.Text.Encoding.UTF8.GetChars(span, chars);
        var result = OpenHours.Parse(chars[..written]);

        // Remember this value for the next read for an O(1) hit.
        byte[] buf2 = span.ToArray();
        _fastJsonBytes = buf2;
        _fastJsonLen = len;
        _fastJsonVal = result;
        return result;
    }

    public override void Write(
        Utf8JsonWriter writer,
        OpenHours value,
        JsonSerializerOptions options
    ) => writer.WriteStringValue(value.ToString());
}

[JsonSourceGenerationOptions(WriteIndented = false)]
[JsonSerializable(typeof(OpenHours))]
public partial class OpenHoursJsonContext : JsonSerializerContext
{
}

internal struct OpeningRule
{
    public int DayMask;
    public bool IsOff;
    public bool IsAllDay;
    public byte NumRanges;
    public TimeRange R0;
    public TimeRange R1;
    public TimeRange R2;
    public TimeRange R3;

    public void AddRange(TimeRange tr)
    {
        switch (NumRanges)
        {
            case 0: R0 = tr; NumRanges = 1; break;
            case 1: R1 = tr; NumRanges = 2; break;
            case 2: R2 = tr; NumRanges = 3; break;
            case 3: R3 = tr; NumRanges = 4; break;
        }
    }

    public readonly TimeRange GetRange(int idx) =>
        idx switch
        {
            0 => R0,
            1 => R1,
            2 => R2,
            3 => R3,
            _ => R0,
        };
}

public readonly record struct TimeWindow(int Start, int End);

internal readonly record struct TimeRange(int StartMin, int EndMin, int DayOffset = 0);
