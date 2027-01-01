using System.Diagnostics;
using System.Globalization;
using System.Runtime;

namespace HeroParser.Comparisons;

/// <summary>Times the libraries of one comparison in turns, so a change in the machine's speed affects all of them alike.</summary>
internal static class Measurement
{
    private const int ROUNDS = 15;
    private static readonly TimeSpan slice = TimeSpan.FromMilliseconds(20);

    // The JIT replaces slow first versions of the code in the background, some of them more than once. With few cores
    // that takes seconds, so a contender is warm only when several bursts in a row have compiled nothing new.
    private static readonly TimeSpan burst = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan tierUpPause = TimeSpan.FromMilliseconds(120);
    private const int MIN_CALLS_PER_BURST = 30;
    private const int QUIET_BURSTS = 3;
    private static readonly TimeSpan warmupLimit = TimeSpan.FromSeconds(15);

    // Some libraries take 0.2 s for one call.
    private static readonly TimeSpan burstLimit = TimeSpan.FromSeconds(1);

    public static void Run(string format, string record, Comparison comparison)
    {
        // The mixed record shows how results change with size; the others only look for weak spots.
        int[] sizes = record == "mixed" ? [100, 1_000, 10_000] : [1_000];
        foreach (int rows in sizes)
        {
            var contenders = comparison.Prepare(rows);
            int[] repeats = [.. contenders.Select(WarmUp)];
            var times = contenders.Select(_ => new double[ROUNDS]).ToArray();
            long[] allocated = new long[contenders.Count];

            // The garbage collector adapts to what ran before, and with large outputs that made the next library up to 60%
            // slower. So reads and writes don't alternate, every library follows different ones, and each first runs
            // as long as it will be timed.
            foreach (var operation in Enumerable.Range(0, contenders.Count).GroupBy(i => contenders[i].Operation))
            {
                int[] group = [.. operation];
                for (int round = 0; round < ROUNDS; round++)
                    for (int turn = 0; turn < group.Length; turn++)
                    {
                        int step = round % 2 == 0 ? turn : group.Length - 1 - turn;
                        int i = group[(round + step) % group.Length];
                        var run = contenders[i].Run;
                        // Nobody pays for collecting the previous library's garbage.
                        GC.Collect();
                        for (int n = 0; n < repeats[i]; n++)
                            run();

                        long before = GC.GetTotalAllocatedBytes(precise: true);
                        long start = Stopwatch.GetTimestamp();
                        for (int n = 0; n < repeats[i]; n++)
                            run();
                        times[i][round] = Stopwatch.GetElapsedTime(start).TotalMicroseconds / repeats[i];
                        allocated[i] = (GC.GetTotalAllocatedBytes(precise: true) - before) / repeats[i];
                    }
            }

            for (int i = 0; i < contenders.Count; i++)
            {
                string rounds = string.Join(' ', times[i].Select(time => time.ToString("F1", CultureInfo.InvariantCulture)));
                Array.Sort(times[i]);
                Console.WriteLine(new Result(format, record, rows, contenders[i].Operation, contenders[i].Library, times[i][ROUNDS / 2], times[i][ROUNDS / 4], times[i][ROUNDS * 3 / 4], allocated[i], rounds));
            }
        }
    }

    private static int WarmUp(Contender contender)
    {
        var total = Stopwatch.StartNew();
        var watch = new Stopwatch();
        long compiled = -1;
        for (int quiet = 0; quiet < QUIET_BURSTS && total.Elapsed < warmupLimit;)
        {
            watch.Restart();
            for (int calls = 0; (watch.Elapsed < burst || calls < MIN_CALLS_PER_BURST) && watch.Elapsed < burstLimit; calls++)
                contender.Run();
            Thread.Sleep(tierUpPause);

            long now = JitInfo.GetCompiledMethodCount();
            quiet = now == compiled ? quiet + 1 : 0;
            compiled = now;
        }

        int repeats = 0;
        watch.Restart();
        do
        {
            contender.Run();
            repeats++;
        }
        while (watch.Elapsed < slice);
        return repeats;
    }
}
