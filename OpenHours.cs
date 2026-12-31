using System.Diagnostics.CodeAnalysis;
using System.Numerics;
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
    private const int BitmaskWords = 158;
    // DateTime.MaxValue.Ticks as a compile-time constant, so the hot overflow
    // checks do not depend on a static-field read or init guard.
    private const long MaxTicks = 3155378975999999999L;

    private static readonly ulong[] _zeroMask = new ulong[BitmaskWords];
    private static readonly ulong[] _fullMask = CreateFullMask();
    private static readonly OpenHours _empty = new("", [], _zeroMask);
    private static readonly OpenHours _alwaysOpen = new("24/7", [Pack(0, MinutesPerWeek)], _fullMask);

    private static ulong[] CreateFullMask()
    {
        var mask = new ulong[BitmaskWords];
        Array.Fill(mask, ~0UL);
        return mask;
    }

    private readonly string _expression;
    // Windows packed as (start | end << 16); week-minute bounds are 0..10080,
    // so a uint per window halves the backing allocation vs TimeWindow (two
    // ints). The public Windows property unpacks a fresh TimeWindow[] clone.
    // May be null for simple schedules whose windows are described by
    // _simpleSpec; materialised lazily on the first query/property access.
    // Published with release/acquire semantics; concurrent builders produce
    // identical immutable arrays, so whichever store wins is correct.
    private uint[]? _windows;
    // Week bitmask, built lazily from `_windows` on the first IsOpen call for
    // general schedules. Simple schedules answer IsOpen directly from
    // _simpleSpec and never allocate the 1264-byte mask at all.
    // Published with release/acquire semantics; concurrent builders produce
    // identical immutable arrays, so whichever store wins is correct.
    private ulong[]? _bitmask;
    // 0 = empty, 1 = always open (single 0..10080 window), 2 = normal.
    // Caching this classification avoids reloading the windows array and its
    // length (plus two window bounds) on every query.
    private readonly byte _kind;
    // Packed descriptor for the TryParseSimple grammar: dayMask (bits 0..6),
    // start minute (bits 7..17), end minute (bits 18..28). Non-zero exactly
    // when the schedule came from TryParseSimple, in which case _windows stays
    // null until lazily materialised. Keeping this inline avoids allocating a
    // windows array for parse-only schedules (e.g. the stress workload).
    private readonly uint _simpleSpec;

    public string Raw => _expression;

    public TimeWindow[] Windows
    {
        get
        {
            var windows = EnsureWindows();
            var result = new TimeWindow[windows.Length];
            for (int i = 0; i < result.Length; i++)
            {
                result[i] = Unpack(windows[i]);
            }
            return result;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Pack(int start, int end) => (uint)start | ((uint)end << 16);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int StartOf(uint window) => (int)(window & 0xFFFF);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int EndOf(uint window) => (int)(window >> 16);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static TimeWindow Unpack(uint window) => new(StartOf(window), EndOf(window));

    private const int SimpleStartShift = 7;
    private const int SimpleEndShift = 18;
    private const int SimpleMinuteMask = 0x7FF;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint PackSimple(int dayMask, int start, int end) =>
        (uint)dayMask | ((uint)start << SimpleStartShift) | ((uint)end << SimpleEndShift);

    private const char DigitZero = '0';

    private OpenHours(string expression, uint[] windows, ulong[]? bitmask)
    {
        _expression = expression;
        _windows = windows;
        _bitmask = bitmask;
        _kind = windows.Length == 0 ? (byte)0
            : (windows.Length == 1 && StartOf(windows[0]) == 0 && EndOf(windows[0]) == MinutesPerWeek) ? (byte)1
            : (byte)2;
        _simpleSpec = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private OpenHours(string expression, uint simpleSpec, byte kind)
    {
        _expression = expression;
        _windows = null;
        _bitmask = null;
        _simpleSpec = simpleSpec;
        _kind = kind;
    }

    // Most expressions have no surrounding whitespace; checking the two end
    // code units avoids the (non-inlined) string.Trim() call in that case.
    // Every char in '!'..'~' is non-whitespace under Char.IsWhiteSpace.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string FastTrim(string s)
    {
        int len = s.Length;
        if (len != 0 && (uint)(s[0] - 0x21) < 0x5E && (uint)(s[len - 1] - 0x21) < 0x5E)
        {
            return s;
        }
        return s.Trim();
    }

    // Lazily materialises the packed window array for simple schedules. Simple
    // schedules are fully described by _simpleSpec, so parsing them allocates
    // no array at all; the (idempotent, immutable) array is built on the first
    // query or Windows access and published with release semantics.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint[] EnsureWindows()
    {
        var cached = Volatile.Read(ref _windows);
        if (cached is not null) return cached;
        return MaterializeWindows();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private uint[] MaterializeWindows()
    {
        var cached = Volatile.Read(ref _windows);
        if (cached is not null) return cached;

        uint spec = _simpleSpec;
        int dayMask = (int)(spec & 0x7F);
        int s = (int)((spec >> SimpleStartShift) & SimpleMinuteMask);
        int e = (int)((spec >> SimpleEndShift) & SimpleMinuteMask);

        uint[] windows;
        if (s != 0 || e != 1440)
        {
            // Non-full-day: day order is already sorted and disjoint.
            int count = BitOperations.PopCount((uint)dayMask);
            windows = new uint[count];
            int w = 0;
            for (int day = 0; day < 7; day++)
            {
                if ((dayMask & (1 << day)) == 0) continue;
                int baseMin = day * 1440;
                windows[w++] = Pack(baseMin + s, baseMin + e);
            }
        }
        else
        {
            // Full-day: merge runs of adjacent days into single windows.
            Span<uint> tmp = stackalloc uint[7];
            int n = 0;
            for (int day = 0; day < 7; day++)
            {
                if ((dayMask & (1 << day)) == 0) continue;
                int baseMin = day * 1440;
                tmp[n++] = Pack(baseMin, baseMin + 1440);
            }
            int write = 1;
            for (int i = 1; i < n; i++)
            {
                int ws = StartOf(tmp[write - 1]);
                int we = EndOf(tmp[write - 1]);
                if (StartOf(tmp[i]) <= we)
                {
                    int ie = EndOf(tmp[i]);
                    if (ie > we)
                    {
                        tmp[write - 1] = Pack(ws, ie);
                    }
                }
                else
                {
                    tmp[write++] = tmp[i];
                }
            }
            windows = new uint[write];
            for (int i = 0; i < write; i++)
            {
                windows[i] = tmp[i];
            }
        }
        Volatile.Write(ref _windows, windows);
        return windows;
    }

    // The string-keyed parse memo. Bundling the key and value into one
    // thread-local struct keeps the hot lookup down to a single ThreadStatic
    // read (one TLS access, then register compares).
    private struct FastEntry
    {
        public string? Key;
        public OpenHours? Val;
    }

    // Immutable snapshot for the last parsed expression. A single reference
    // read is faster than a [ThreadStatic] struct load, and publishing a fresh
    // immutable object keeps concurrent readers safe without locks.
    private sealed class FastSnapshot(string key, OpenHours val)
    {
        public readonly string Key = key;
        public readonly OpenHours Val = val;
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

    private sealed class JsonSnapshot
    {
        public readonly int Len;
        public readonly Vector256<byte> First32;
        public readonly Vector256<byte> Last32;
        public readonly byte[] Bytes;
        public readonly OpenHours Val;

        public JsonSnapshot(byte[] bytes, OpenHours val)
        {
            Bytes = bytes;
            Val = val;
            Len = bytes.Length;
            if (Len >= 32)
            {
                ref byte p = ref MemoryMarshal.GetArrayDataReference(bytes);
                First32 = Vector256.LoadUnsafe(ref p);
                Last32 = Vector256.LoadUnsafe(ref p, (nuint)(Len - 32));
            }
        }
    }

    private static FastSnapshot? _fastEntry;
    [ThreadStatic]
    private static FastEntry[]? _fastMap;
    private static JsonSnapshot? _fastJsonMemo;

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
        if (Vector256.IsHardwareAccelerated && len >= 32)
        {
            for (; i + 32 <= len; i += 32)
            {
                if ((Vector256.LoadUnsafe(ref ar, (nuint)i) ^ Vector256.LoadUnsafe(ref br, (nuint)i)) != Vector256<byte>.Zero)
                {
                    return false;
                }
            }
            if (i < len)
            {
                // Overlapping final 32-byte chunk covers every remaining byte
                // (33..63 total length) without skipping the middle.
                int tail = len - 32;
                return (Vector256.LoadUnsafe(ref ar, (nuint)tail) ^ Vector256.LoadUnsafe(ref br, (nuint)tail)) == Vector256<byte>.Zero;
            }
            return true;
        }
        if (len >= 16)
        {
            for (; i + 16 <= len; i += 16)
            {
                if ((Vector128.LoadUnsafe(ref ar, (nuint)i) ^ Vector128.LoadUnsafe(ref br, (nuint)i)) != Vector128<byte>.Zero)
                {
                    return false;
                }
            }
            if (i < len)
            {
                int tail = len - 16;
                return (Vector128.LoadUnsafe(ref ar, (nuint)tail) ^ Vector128.LoadUnsafe(ref br, (nuint)tail)) == Vector128<byte>.Zero;
            }
            return true;
        }
        if (len >= 8)
        {
            ulong x = Unsafe.ReadUnaligned<ulong>(ref ar);
            ulong y = Unsafe.ReadUnaligned<ulong>(ref br);
            if (len > 8)
            {
                x ^= Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref ar, len - 8));
                y ^= Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref br, len - 8));
            }
            return x == y;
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

        var e = Volatile.Read(ref _fastEntry);
        if (e is not null)
        {
            if (ReferenceEquals(e.Key, expression))
            {
                return e.Val;
            }
            if (KeysEqualContent(e.Key, expression))
            {
                return e.Val;
            }
        }

        if (expression.Length == 0)
        {
            return _empty;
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
        var trimmed = FastTrim(expression);
        if (trimmed.Length == 0)
        {
            return _empty;
        }
        if (trimmed.Length == 4 && (ReferenceEquals(trimmed, "24/7") || trimmed == "24/7"))
        {
            return _alwaysOpen;
        }
        var simple = TryParseSimple(trimmed, expression);
        if (simple is not null)
        {
            return simple;
        }
        return ParseUncachedGeneral(expression, trimmed);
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

        var trimmed = FastTrim(expression);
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
        Volatile.Write(ref _fastEntry, new FastSnapshot(key, value));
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
        var result = ParseUncached(rawString, FastTrim(rawString));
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
    // one ThreadStatic struct, so a repeated payload costs a single TLS load
    // plus one vectorised span compare and skips the quote checks, escape scan,
    // UTF-8 -> UTF-16 transcode and intern-pool lookup.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static OpenHours? DecodeJson(ReadOnlySpan<byte> utf8Json)
    {
        // Fast path: exact match against the last decoded payload (quotes
        // included), so a hit needs no quote checks, slicing or length test.
        var memo = Volatile.Read(ref _fastJsonMemo);
        if (memo is not null && utf8Json.Length == memo.Len)
        {
            if (Vector256.IsHardwareAccelerated && (uint)(memo.Len - 32) <= 32)
            {
                ref byte p = ref MemoryMarshal.GetReference(utf8Json);
                if ((Vector256.LoadUnsafe(ref p) ^ memo.First32) == Vector256<byte>.Zero &&
                    (Vector256.LoadUnsafe(ref p, (nuint)(memo.Len - 32)) ^ memo.Last32) == Vector256<byte>.Zero)
                {
                    return memo.Val;
                }
            }
            else if (BytesEqual(utf8Json, memo.Bytes))
            {
                return memo.Val;
            }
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
                Volatile.Write(ref _fastEntry, new FastSnapshot(parsed.Raw, parsed));
                Volatile.Write(ref _fastJsonMemo, new JsonSnapshot(utf8Json.ToArray(), parsed));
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

    // Fast path for the dominant simple expression shape
    // "Dd[-Dd] HH:MM-HH:MM" (e.g. "Mo-Fr 06:00-18:00"), which covers most
    // real-world and stress-benchmark inputs without allocating rule buffers
    // or running the general multi-rule/min-max baker. Any expression that
    // does not match this exact grammar (including overnight ranges, lists,
    // exclusions, full day names and alternative spacing) falls back to the
    // general parser below, so semantics are identical.
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static OpenHours? TryParseSimple(ReadOnlySpan<char> trimmed, string rawExpression)
    {
        // The time part is exactly 11 chars ("HH:MM-HH:MM"), so the total
        // length determines the single space position: 2 -> 14, 5 -> 17.
        int len = trimmed.Length;
        int space;
        if (len == 14) space = 2;
        else if (len == 17) space = 5;
        else return null;

        ref char p = ref MemoryMarshal.GetReference(trimmed);
        int timeStart = space + 1;
        if (Unsafe.Add(ref p, space) != ' ' ||
            Unsafe.Add(ref p, timeStart + 2) != ':' ||
            Unsafe.Add(ref p, timeStart + 5) != '-' ||
            Unsafe.Add(ref p, timeStart + 8) != ':')
        {
            return null;
        }

        int dayMask;
        if (space == 2)
        {
            int d = FastDay(Unsafe.Add(ref p, 0), Unsafe.Add(ref p, 1));
            if (d < 0) return null;
            dayMask = 1 << d;
        }
        else
        {
            if (Unsafe.Add(ref p, 2) != '-') return null;
            int d0 = FastDay(Unsafe.Add(ref p, 0), Unsafe.Add(ref p, 1));
            int d1 = FastDay(Unsafe.Add(ref p, 3), Unsafe.Add(ref p, 4));
            if (d0 < 0 || d1 < 0) return null;
            int span = d1 - d0;
            if (span < 0) span += 7;
            int mask = ((1 << (span + 1)) - 1) << d0;
            dayMask = (mask | (mask >> 7)) & 0x7F;
        }

        // Parse start HH:MM.
        uint h0 = (uint)(Unsafe.Add(ref p, timeStart) - DigitZero);
        uint h1 = (uint)(Unsafe.Add(ref p, timeStart + 1) - DigitZero);
        uint m0 = (uint)(Unsafe.Add(ref p, timeStart + 3) - DigitZero);
        uint m1 = (uint)(Unsafe.Add(ref p, timeStart + 4) - DigitZero);
        if (h0 > 9 || h1 > 9 || m0 > 9 || m1 > 9) return null;
        int sh = (int)(h0 * 10 + h1);
        int sm = (int)(m0 * 10 + m1);
        if (sh >= 24 || sm >= 60) return null;
        int s = sh * 60 + sm;

        // Parse end HH:MM, allowing 24:00.
        h0 = (uint)(Unsafe.Add(ref p, timeStart + 6) - DigitZero);
        h1 = (uint)(Unsafe.Add(ref p, timeStart + 7) - DigitZero);
        m0 = (uint)(Unsafe.Add(ref p, timeStart + 9) - DigitZero);
        m1 = (uint)(Unsafe.Add(ref p, timeStart + 10) - DigitZero);
        if (h0 > 9 || h1 > 9 || m0 > 9 || m1 > 9) return null;
        int eh = (int)(h0 * 10 + h1);
        int em = (int)(m0 * 10 + m1);
        int e;
        if (eh == 24 && em == 0)
        {
            e = 1440;
        }
        else
        {
            if (eh >= 24 || em >= 60) return null;
            e = eh * 60 + em;
        }
        if (s >= e) return null; // overnight / all-day / zero-length: general path

        // Keep only the compact descriptor: simple schedules are fully
        // determined by (dayMask, s, e), so no windows array is allocated until
        // a query actually needs it (see EnsureWindows).
        byte kind = (dayMask == 0x7F && s == 0 && e == 1440) ? (byte)1 : (byte)2;
        return new OpenHours(rawExpression, PackSimple(dayMask, s, e), kind);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FastDay(char c0, char c1)
    {
        char a = (char)(c0 | 0x20);
        char b = (char)(c1 | 0x20);
        return ((a << 8) | b) switch
        {
            ('m' << 8) | 'o' => 0,
            ('t' << 8) | 'u' => 1,
            ('w' << 8) | 'e' => 2,
            ('t' << 8) | 'h' => 3,
            ('f' << 8) | 'r' => 4,
            ('s' << 8) | 'a' => 5,
            ('s' << 8) | 'u' => 6,
            _ => -1,
        };
    }


    // [SkipLocalsInit] is sound here: every stackalloc slot in this method and
    // the callees it feeds (Bake/SubtractInPlace write each entry before it is
    // read) is fully initialised before use, so the JIT's zero-init is wasted.
    [SkipLocalsInit]
    private static OpenHours ParseUncached(string rawExpression, string trimmed)
    {
        var simple = TryParseSimple(trimmed, rawExpression);
        if (simple is not null)
        {
            return simple;
        }
        return ParseUncachedGeneral(rawExpression, trimmed);
    }

    [SkipLocalsInit]
    private static OpenHours ParseUncachedGeneral(string rawExpression, string trimmed)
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
        return new OpenHours(rawExpression, baked, null);
    }

    private static void BakeBitmask(uint[] windows, ulong[] bm)
    {
        foreach (uint w in windows)
        {
            int start = StartOf(w);
            int end = EndOf(w);
            if (start < 0) start = 0;
            if (end > MinutesPerWeek) end = MinutesPerWeek;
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
            if (h0 <= 9 && h1 <= 9 && m0 <= 9 && m1 <= 9)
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
            if (h0 <= 9 && m0 <= 9 && m1 <= 9)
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
    private static uint[] Bake(ReadOnlySpan<OpeningRule> rules)
    {
        Span<TimeWindow> openBuf = stackalloc TimeWindow[32];
        int openCount = 0;

        Span<TimeWindow> ruleBuf = stackalloc TimeWindow[32];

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

        var result = new uint[openCount];
        for (int i = 0; i < openCount; i++)
        {
            result[i] = Pack(openBuf[i].Start, openBuf[i].End);
        }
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
        var bm = Volatile.Read(ref _bitmask);
        if (bm is not null)
        {
            var (weekMinute, _) = GetWeekMinute(dateTime.Ticks);
            return (Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(bm), weekMinute >> 6) & (1UL << (weekMinute & 63))) != 0;
        }
        if (_simpleSpec != 0) return IsOpenSimple(dateTime, _simpleSpec);
        return IsOpenSlow(dateTime);
    }

    // Answers point queries for simple schedules (TryParseSimple) straight from
    // the inline descriptor, without materialising the 1.2 KiB week bitmask.
    // TryParseSimple only accepts start < end, so an overnight wrap can never
    // reach this path (it falls back to the general parser and its bitmask).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsOpenSimple(DateTime dateTime, uint spec)
    {
        var (weekMinute, _) = GetWeekMinute(dateTime.Ticks);
        int day = weekMinute / 1440;
        int minute = weekMinute - day * 1440;
        int dayMask = (int)(spec & 0x7F);
        int start = (int)((spec >> SimpleStartShift) & SimpleMinuteMask);
        int end = (int)((spec >> SimpleEndShift) & SimpleMinuteMask);
        return ((dayMask >> day) & 1) != 0 && (uint)(minute - start) < (uint)(end - start);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool IsOpenSlow(DateTime dateTime)
    {
        BuildMask();
        return IsOpen(dateTime);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ulong[] BuildMask()
    {
        var cached = Volatile.Read(ref _bitmask);
        if (cached is not null) return cached;

        var bm = new ulong[BitmaskWords];
        BakeBitmask(EnsureWindows(), bm);
        Volatile.Write(ref _bitmask, bm);
        return bm;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Match(DateTime dateTime) => IsOpen(dateTime);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public DateTime? GetCurrentShiftEnd(DateTime dt)
    {
        if (_kind != 2) return null;

        long ticks = dt.Ticks;
        var (min, totalMinutes) = GetWeekMinute(ticks);
        var windows = EnsureWindows();
        int n = windows.Length;
        int idx = FindFirstWindowStartingAtOrAfter(windows, min);
        if (idx >= n)
        {
            return null;
        }

        uint window = windows[idx];
        int windowStart = StartOf(window);
        int windowEnd = EndOf(window);
        if (windowStart > min)
        {
            return null;
        }
        int diffMin = windowEnd - min;

        if (idx == n - 1 && windowEnd == MinutesPerWeek && StartOf(windows[0]) == 0)
        {
            diffMin = (MinutesPerWeek - min) + EndOf(windows[0]);
        }

        return dt.AddTicks((totalMinutes + diffMin) * TimeSpan.TicksPerMinute - ticks);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TimeSpan? GetTimeToOpen(DateTime from)
    {
        var tbl = Volatile.Read(ref _tbl);
        if (tbl is null)
        {
            if (_kind == 0) return null;
            if (_kind == 1) return TimeSpan.Zero;
            tbl = BuildTbl();
        }

        long ticks = from.Ticks;
        var (t, totalMinutes) = GetWeekMinute(ticks);
        uint e = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(tbl), t);
        int gap = (int)(e & TblMinMask);
        if (gap == 0)
        {
            return TimeSpan.Zero;
        }
        return new TimeSpan((totalMinutes + gap) * TimeSpan.TicksPerMinute - ticks);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TimeSpan? GetTimeToOpenForDuration(DateTime from, TimeSpan duration)
    {
        long waitTicks = GetWaitTicksForDuration(from.Ticks, duration.Ticks);
        return waitTicks < 0 ? null : new TimeSpan(waitTicks);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public DateTime? When(DateTime from, TimeSpan duration)
    {
        long ticks = from.Ticks;
        long waitTicks = GetWaitTicksForDuration(ticks, duration.Ticks);
        if (waitTicks < 0) return null;
        long resultTicks = ticks + waitTicks;
        if ((ulong)resultTicks > (ulong)MaxTicks)
        {
            // Preserve the exact ArgumentOutOfRangeException from AddTicks.
            return from.AddTicks(waitTicks);
        }
        // AddTicks preserves the two Kind bits stored in the top of _dateData;
        // reuse the already-masked ticks instead of re-reading from.Ticks.
        ulong raw = Unsafe.As<DateTime, ulong>(ref from);
        return Unsafe.BitCast<ulong, DateTime>((raw & 0xC000000000000000UL) | (ulong)resultTicks);
    }

    // Searches the per-minute transition table for the first open block long
    // enough to hold the requested duration. Every entry packs the gap to the
    // next open block (low 14 bits, 0 for an open minute) and that block's
    // length (bits 14+; for an open minute, the remaining minutes in the
    // current block). That unifies open and closed minutes into one loop:
    // open minutes with too little remaining time simply fall through and jump
    // to the close boundary, while closed minutes jump straight to the next
    // block. Returns -1 when no block qualifies and 0 when "from" is already
    // inside a long-enough block.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long GetWaitTicksForDuration(long ticks, long durTicks)
    {
        // _tbl is only ever built for kind 2 (normal) schedules, so a non-null
        // table lets the hot path skip the kind dispatch entirely.
        var tbl = Volatile.Read(ref _tbl);
        if (tbl is null)
        {
            if (_kind == 0) return -1;
            if (_kind == 1) return 0;
            if ((ulong)durTicks > (ulong)((long)MinutesPerWeek * TimeSpan.TicksPerMinute))
            {
                return durTicks <= 0 ? 0 : -1;
            }
            return GetWaitTicksSlow(ticks, durTicks);
        }
        if ((ulong)durTicks > (ulong)((long)MinutesPerWeek * TimeSpan.TicksPerMinute))
        {
            return durTicks <= 0 ? 0 : -1;
        }

        var (t, totalMinutes) = GetWeekMinute(ticks);
        ref uint table = ref MemoryMarshal.GetArrayDataReference(tbl);
        uint e = Unsafe.Add(ref table, t);
        int delta = 0;
        while (true)
        {
            int gap = (int)(e & TblMinMask);
            int runLen = (int)(e >> TblRunShift);
            delta += gap;
            if ((long)runLen * TimeSpan.TicksPerMinute >= durTicks)
            {
                if (gap != 0)
                {
                    return (totalMinutes + delta) * TimeSpan.TicksPerMinute - ticks;
                }
                // Open minute: runLen is the remaining time in the current
                // block, so the exact sub-minute check decides whether it fits.
                if ((totalMinutes + runLen) * TimeSpan.TicksPerMinute >= ticks + durTicks)
                {
                    return 0;
                }
            }

            delta += runLen;
            // The gap+runLen segments partition the week, so a partial sum can
            // only exceed 10080 once every block has been rejected.
            if (delta > MinutesPerWeek) return -1;
            t += gap + runLen;
            if (t >= MinutesPerWeek) t -= MinutesPerWeek;
            e = Unsafe.Add(ref table, t);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public (bool IsOpen, TimeSpan Duration) NextDur(DateTime dt)
    {
        var tbl = Volatile.Read(ref _tbl);
        if (tbl is null)
        {
            if (_kind == 0) return (false, TimeSpan.Zero);
            if (_kind == 1) return (true, new TimeSpan((long)MinutesPerWeek * TimeSpan.TicksPerMinute));
            tbl = BuildTbl();
        }

        long ticks = dt.Ticks;
        var (t, totalMinutes) = GetWeekMinute(ticks);
        uint e = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(tbl), t);
        int gap = (int)(e & TblMinMask);
        bool open = gap == 0;
        int dist = open ? (int)(e >> TblRunShift) : gap;
        return (open, new TimeSpan((totalMinutes + dist) * TimeSpan.TicksPerMinute - ticks));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public (bool IsOpen, DateTime NextDate) NextDate(DateTime dt)
    {
        var tbl = Volatile.Read(ref _tbl);
        if (tbl is null)
        {
            if (_kind == 0) return (false, dt);
            if (_kind == 1) return (true, dt.AddTicks((long)MinutesPerWeek * TimeSpan.TicksPerMinute));
            tbl = BuildTbl();
        }

        long ticks = dt.Ticks;
        var (t, totalMinutes) = GetWeekMinute(ticks);
        uint e = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(tbl), t);
        int gap = (int)(e & TblMinMask);
        bool open = gap == 0;
        int dist = open ? (int)(e >> TblRunShift) : gap;
        // Assemble the result directly and validate against MaxTicks instead
        // of routing through AddTicks; keep its exact throw behaviour for
        // out-of-range results.
        long resultTicks = (totalMinutes + dist) * TimeSpan.TicksPerMinute;
        if ((ulong)resultTicks > (ulong)MaxTicks)
        {
            return (open, dt.AddTicks(resultTicks - ticks));
        }
        ulong raw = Unsafe.As<DateTime, ulong>(ref dt);
        return (open, Unsafe.BitCast<ulong, DateTime>((raw & 0xC000000000000000UL) | (ulong)resultTicks));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private long GetWaitTicksSlow(long ticks, long durTicks)
    {
        BuildTbl();
        return GetWaitTicksForDuration(ticks, durTicks);
    }

    // Lazily built per-minute transition table, published with Volatile.Write.
    // Every entry packs gap-to-next-open (low 14 bits; 0 marks an open minute)
    // and the next open block's length << 14 (for an open minute, the remaining
    // minutes in the current block). Both values are at most 10080 < 2^14, so
    // one 32-bit load answers the open flag / distance for point queries
    // (steps 3/6/7) and, for duration queries (steps 4/5), both the jump to the
    // next open block and that block's length. The Volatile fence removes the
    // weak-memory publication hazard of the former plain _tbl field on
    // interned, thread-shared instances.
    private const uint TblMinMask = 0x3FFF;
    private const int TblRunShift = 14;
    private uint[]? _tbl;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private uint[] BuildTbl()
    {
        var cached = Volatile.Read(ref _tbl);
        if (cached is not null) return cached;

        var windows = EnsureWindows();
        int n = windows.Length;
        uint first = windows[0];
        int firstStart = StartOf(first), firstEnd = EndOf(first);
        var tbl = new uint[MinutesPerWeek];
        for (int i = 0; i < n; i++)
        {
            uint wi = windows[i];
            int s0 = StartOf(wi), e0 = EndOf(wi);
            int blockEnd = e0;
            if (i == n - 1 && e0 == MinutesPerWeek && firstStart == 0)
            {
                blockEnd = MinutesPerWeek + firstEnd;
            }
            for (int m = s0; m < e0; m++)
            {
                // gap = 0 marks an open minute; runLen = minutes to close.
                tbl[m] = (uint)(blockEnd - m) << TblRunShift;
            }
        }
        for (int i = 0; i + 1 < n; i++)
        {
            int a = EndOf(windows[i]), b = StartOf(windows[i + 1]);
            int j = i + 1;
            uint wj = windows[j];
            int js = StartOf(wj);
            int blockEnd = EndOf(wj);
            if (j == n - 1 && blockEnd == MinutesPerWeek && firstStart == 0)
            {
                blockEnd = MinutesPerWeek + firstEnd;
            }
            uint run = (uint)(blockEnd - js) << TblRunShift;
            for (int m = a; m < b; m++) tbl[m] = run | (uint)(b - m);
        }
        {
            int a = EndOf(windows[n - 1]), b = firstStart;
            uint run0 = (uint)(firstEnd - b) << TblRunShift;
            for (int m = a; m < MinutesPerWeek; m++) tbl[m] = run0 | (uint)((MinutesPerWeek - m) + b);
            for (int m = 0; m < b; m++) tbl[m] = run0 | (uint)(b - m);
        }

        // Idempotent publish with release semantics: concurrent builders compute
        // identical contents, so whichever store wins is correct.
        Volatile.Write(ref _tbl, tbl);
        return tbl;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FindFirstWindowStartingAtOrAfter(uint[] windows, int t)
    {
        int n = windows.Length;
        if (n <= 16)
        {
            for (int i = 0; i < n; i++)
            {
                if (EndOf(windows[i]) > t) return i;
            }
            return n;
        }

        int low = 0;
        int high = n - 1;
        int result = n;
        while (low <= high)
        {
            int mid = (low + high) >>> 1;
            if (EndOf(windows[mid]) > t)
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
        // totalMinutes <= DateTime.MaxValue.Ticks / TicksPerMinute < 2^33, so
        // (totalMinutes >> 5) fits in 32 bits and the modulo by 10080 = 32*315
        // can use 32-bit magic-multiply arithmetic instead of a 64-bit mulx.
        uint q32 = (uint)(totalMinutes >> 5);
        int weekMinute = (int)((uint)totalMinutes - (q32 / 315u) * 10080u);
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
    private struct JsonMemo
    {
        public byte[]? Bytes;
        public int Len;
        public OpenHours? Val;
    }

    [ThreadStatic]
    private static JsonMemo _fastJsonMemo;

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
        var memo = _fastJsonMemo;
        if (len == memo.Len && memo.Val is { } cached && memo.Bytes is { } buf && span.SequenceEqual(buf.AsSpan(0, len)))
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
        _fastJsonMemo = new JsonMemo { Bytes = buf2, Len = len, Val = result };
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
