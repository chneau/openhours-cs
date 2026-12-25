using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Chneau.OpenHours;

public static class OpenHoursBenchmarks
{
    private const double TargetMs = 500.0;

    // Runs op(0..baseCount-1) repeatedly until the block runs for at least
    // TargetMs, then takes one measured pass. Returns the measured ms, the
    // bytes allocated during that pass, and the total op count, so per-op
    // numbers are not dominated by clock granularity.
    private interface IBenchOp
    {
        void Run(int i);
    }

    private readonly struct IsOpenRollingOp(OpenHours oh, DateTime[] timeline) : IBenchOp
    {
        private readonly OpenHours _oh = oh;
        private readonly DateTime[] _timeline = timeline;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Run(int i) => _ = _oh.IsOpen(_timeline[i]);
    }

    private readonly struct IsOpenFixedOp(OpenHours oh, DateTime at) : IBenchOp
    {
        private readonly OpenHours _oh = oh;
        private readonly DateTime _at = at;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Run(int i) => _ = _oh.IsOpen(_at);
    }

    private struct OwnedTimelineOp(OpenHours oh, DateTime[] timeline, TimeSpan fourHours) : IBenchOp
    {
        private readonly OpenHours _oh = oh;
        private readonly DateTime[] _timeline = timeline;
        private readonly TimeSpan _fourHours = fourHours;
        private int _idx;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Run(int i)
        {
            int idx = _idx;
            var t = _timeline[idx];
            idx++;
            _idx = idx == 168 ? 0 : idx;
            _ = _oh.GetTimeToOpen(t);
        }
    }

    private struct OwnedTimelineDurationOp(OpenHours oh, DateTime[] timeline, TimeSpan fourHours) : IBenchOp
    {
        private readonly OpenHours _oh = oh;
        private readonly DateTime[] _timeline = timeline;
        private readonly TimeSpan _fourHours = fourHours;
        private int _idx;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Run(int i)
        {
            int idx = _idx;
            var t = _timeline[idx];
            idx++;
            _idx = idx == 168 ? 0 : idx;
            _ = _oh.GetTimeToOpenForDuration(t, _fourHours);
        }
    }

    private struct OwnedTimelineWhenOp(OpenHours oh, DateTime[] timeline, TimeSpan fourHours) : IBenchOp
    {
        private readonly OpenHours _oh = oh;
        private readonly DateTime[] _timeline = timeline;
        private readonly TimeSpan _fourHours = fourHours;
        private int _idx;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Run(int i)
        {
            int idx = _idx;
            var t = _timeline[idx];
            idx++;
            _idx = idx == 168 ? 0 : idx;
            _ = _oh.When(t, _fourHours);
        }
    }

    private struct OwnedTimelineNextDurOp(OpenHours oh, DateTime[] timeline) : IBenchOp
    {
        private readonly OpenHours _oh = oh;
        private readonly DateTime[] _timeline = timeline;
        private int _idx;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Run(int i)
        {
            int idx = _idx;
            var t = _timeline[idx];
            idx++;
            _idx = idx == 168 ? 0 : idx;
            _ = _oh.NextDur(t);
        }
    }

    private struct OwnedTimelineNextDateOp(OpenHours oh, DateTime[] timeline) : IBenchOp
    {
        private readonly OpenHours _oh = oh;
        private readonly DateTime[] _timeline = timeline;
        private int _idx;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Run(int i)
        {
            int idx = _idx;
            var t = _timeline[idx];
            idx++;
            _idx = idx == 168 ? 0 : idx;
            _ = _oh.NextDate(t);
        }
    }

    private readonly struct ParseOp(string expression) : IBenchOp
    {
        private readonly string _expression = expression;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Run(int i) => _ = OpenHours.Parse(_expression);
    }

    private readonly struct DecodeJsonOp(byte[] json) : IBenchOp
    {
        private readonly byte[] _json = json;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Run(int i) => _ = OpenHours.DecodeJson(_json);
    }

    private readonly struct StressOp(string[] pool, DateTime at, long[] sink) : IBenchOp
    {
        private readonly string[] _pool = pool;
        private readonly DateTime _at = at;
        private readonly long[] _sink = sink;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Run(int i)
        {
            if (OpenHours.ParseUncached(_pool[i]).IsOpen(_at))
            {
                _sink[0]++;
            }
        }
    }

    private static (double ms, long alloc, long total) Measure<TOp>(int baseCount, TOp op)
        where TOp : struct, IBenchOp
    {
        long reps = 1;
        while (true)
        {
            var sw0 = Stopwatch.StartNew();
            for (long r = 0; r < reps; r++)
            {
                for (int i = 0; i < baseCount; i++)
                {
                    op.Run(i);
                }
            }
            sw0.Stop();
            double el = sw0.Elapsed.TotalMilliseconds;
            if (el >= TargetMs || reps > (1L << 34) / baseCount)
            {
                break;
            }
            long next = (long)(reps * TargetMs / el) + 1;
            if (next <= reps)
            {
                next = reps + 1;
            }
            reps = next;
        }

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        long total = 0;
        while (true)
        {
            for (long r = 0; r < reps; r++)
            {
                for (int i = 0; i < baseCount; i++)
                {
                    op.Run(i);
                }
            }
            total += reps * baseCount;
            if (sw.Elapsed.TotalMilliseconds >= TargetMs)
            {
                break;
            }
        }
        sw.Stop();
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        return (sw.Elapsed.TotalMilliseconds, allocAfter - allocBefore, total);
    }

    public static void RunBenchmarks(TextWriter? writer = null)
    {
        writer ??= Console.Out;
        writer.WriteLine("========================================================");
        writer.WriteLine("Running OpenHours Benchmarks (Full Standard Suite)");
        writer.WriteLine("========================================================");

        string complexExpr = "Mo-Fr 08:00-12:00, 13:00-17:00; Sa 08:00-12:00";
        var oh = OpenHours.Parse(complexExpr);
        var start = new DateTime(2026, 5, 18, 0, 0, 0, DateTimeKind.Utc); // Monday midnight
        var fixedTime = new DateTime(2026, 5, 18, 10, 0, 0, DateTimeKind.Utc);
        var fourHours = TimeSpan.FromHours(4);

        // Warm-up JIT Tier 0 / Tier 1 compilation
        byte[] warmupJson = System.Text.Encoding.UTF8.GetBytes($"\"{complexExpr}\"");
        for (int i = 0; i < 10000; i++)
        {
            oh.IsOpen(start.AddTicks(TimeSpan.TicksPerMinute * (i % 168)));
            oh.GetTimeToOpen(start.AddTicks(TimeSpan.TicksPerHour * (i % 168)));
            OpenHours.Parse(complexExpr);
            OpenHours.DecodeJson(warmupJson);
            JsonSerializer.Deserialize(warmupJson, OpenHoursJsonContext.Default.OpenHours);
        }

        // Precompute the rolling and hourly timelines outside the measured region,
        // matching the other ports so timestamp construction is not charged to the library.
        var minuteTimeline = new DateTime[100_000];
        for (int i = 0; i < minuteTimeline.Length; i++)
        {
            minuteTimeline[i] = start.AddMinutes(i);
        }
        var hourTimeline = new DateTime[168];
        for (int i = 0; i < hourTimeline.Length; i++)
        {
            hourTimeline[i] = start.AddHours(i);
        }

        // 1. Benchmark IsOpen (Rolling 100k calls)
        var (ms1, alloc1, total1) = Measure(100_000,
            new IsOpenRollingOp(oh, minuteTimeline));
        writer.WriteLine(
            $"1. IsOpen (100k rolling calls):            {ms1,4:F0} ms ({ms1 * 1000.0 / total1:F5} us/op, {(double)alloc1 / total1:F1} B/op)"
        );

        // 2. Benchmark IsOpen (Pure 1M calls with fixed timestamp)
        var (ms2, alloc2, total2) = Measure(1_000_000,
            new IsOpenFixedOp(oh, fixedTime));
        writer.WriteLine(
            $"2. IsOpen (1M pure calls):                 {ms2,4:F0} ms ({ms2 * 1000.0 / total2:F5} us/op, {(double)alloc2 / total2:F1} B/op)"
        );

        // 3. Benchmark GetTimeToOpen (10k calls)
        var (ms3, alloc3, total3) = Measure(10000,
            new OwnedTimelineOp(oh, hourTimeline, fourHours));
        writer.WriteLine(
            $"3. GetTimeToOpen (10k calls):              {ms3,4:F0} ms ({ms3 * 1000.0 / total3:F5} us/op, {(double)alloc3 / total3:F1} B/op)"
        );

        // 4. Benchmark GetTimeToOpenForDuration 4h (10k calls)
        var (ms4, alloc4, total4) = Measure(10000,
            new OwnedTimelineDurationOp(oh, hourTimeline, fourHours));
        writer.WriteLine(
            $"4. GetTimeToOpenForDuration 4h (10k calls):{ms4,4:F0} ms ({ms4 * 1000.0 / total4:F5} us/op, {(double)alloc4 / total4:F1} B/op)"
        );

        // 5. Benchmark When 4h (10k calls)
        var (ms5, alloc5, total5) = Measure(10000,
            new OwnedTimelineWhenOp(oh, hourTimeline, fourHours));
        writer.WriteLine(
            $"5. When 4h (10k calls):                    {ms5,4:F0} ms ({ms5 * 1000.0 / total5:F5} us/op, {(double)alloc5 / total5:F1} B/op)"
        );

        // 6. Benchmark NextDur (10k calls)
        var (ms6, alloc6, total6) = Measure(10000,
            new OwnedTimelineNextDurOp(oh, hourTimeline));
        writer.WriteLine(
            $"6. NextDur (10k calls):                    {ms6,4:F0} ms ({ms6 * 1000.0 / total6:F5} us/op, {(double)alloc6 / total6:F1} B/op)"
        );

        // 7. Benchmark NextDate (10k calls)
        var (ms7, alloc7, total7) = Measure(10000,
            new OwnedTimelineNextDateOp(oh, hourTimeline));
        writer.WriteLine(
            $"7. NextDate (10k calls):                   {ms7,4:F0} ms ({ms7 * 1000.0 / total7:F5} us/op, {(double)alloc7 / total7:F1} B/op)"
        );

        // 8. Benchmark Parse (Cached 1k calls)
        var (ms8, alloc8, total8) = Measure(10000,
            new ParseOp(complexExpr));
        writer.WriteLine(
            $"8. Parse Cached (1k calls):                {ms8,4:F0} ms ({ms8 * 1000.0 / total8:F5} us/op, {(double)alloc8 / total8:F1} B/op)"
        );

        // 9. Benchmark JSON Deserialization (1k calls)
        byte[] jsonBytes = System.Text.Encoding.UTF8.GetBytes($"\"{complexExpr}\"");
        var (ms9, alloc9, total9) = Measure(10000,
            new DecodeJsonOp(jsonBytes));
        writer.WriteLine(
            $"9. JSON Deserialize (1k calls):            {ms9,4:F0} ms ({ms9 * 1000.0 / total9:F5} us/op, {(double)alloc9 / total9:F1} B/op)"
        );

        // 10. Simulation Stress Test (5,000 unique objects): precomputed distinct
        // expressions parsed through the uncached parser.
        var stressPool = new string[5000];
        for (int i = 0; i < stressPool.Length; i++)
        {
            int hStart = 6 + (i % 12);
            int mStart = (i / 12) % 60;
            int hEnd = 18 + (i / 720) % 5;
            int mEnd = (i / 3600) % 60;
            stressPool[i] = $"Mo-Fr {hStart:00}:{mStart:00}-{hEnd:00}:{mEnd:00}";
        }
        var stressSink = new long[1];
        var (ms10, alloc10, total10) = Measure(5000,
            new StressOp(stressPool, fixedTime, stressSink));
        if (stressSink[0] == long.MinValue)
        {
            writer.WriteLine(stressSink[0]);
        }
        writer.WriteLine(
            $"10. Stress Test (5,000 unique objects):    {ms10,4:F0} ms ({ms10 * 1000.0 / total10:F3} us/obj, {(double)alloc10 / total10:F1} B/obj)"
        );
        writer.WriteLine("========================================================");
    }
}
