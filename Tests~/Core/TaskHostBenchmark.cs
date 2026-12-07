using System;
using System.Diagnostics;
using ZFramework.GAS;

// Measures the tick itself. Reuse tasks and host capacity; setup and correctness checks are untimed.
internal static class TaskHostBenchmark
{
    private sealed class Probe : GameplayAbilityTask
    {
        public bool Finish;
        public int Ticks;
        protected override void OnTick(float dt) { Ticks++; if (Finish) Complete(); }
    }

    public static void Run()
    {
        Console.WriteLine($"Runtime {Environment.Version}, {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}");
        Console.WriteLine("tasks mode median-us/frame ns/task bytes/timed-frame");
        foreach (int n in new[] { 1, 64, 1024, 8192, 32768 })
            foreach (string mode in new[] { "stay", "half", "finish" }) Measure(n, mode);
    }

    private static void Measure(int n, string mode)
    {
        var host = new GameplayTaskHost();
        var tasks = new Probe[n];
        int completed = 0;
        for (int i = 0; i < n; i++)
        {
            tasks[i] = new Probe { Finish = mode == "finish" || (mode == "half" && i % 2 == 0) };
            if (tasks[i].Finish) completed++;
        }
        const int samples = 9;
        var times = new double[samples];
        int frames = Math.Max(1, 8192 / n);
        long bytes = 0;
        for (int sample = -2; sample < samples; sample++)
        {
            long ticks = 0;
            for (int frame = 0; frame < frames; frame++)
            {
                foreach (var t in tasks) host.Start(null, t);
                long startBytes = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                host.Tick(1);
                ticks += Stopwatch.GetTimestamp() - start;
                if (sample >= 0) bytes += GC.GetAllocatedBytesForCurrentThread() - startBytes;
                if (host.Count != n - completed) throw new Exception("Incorrect survivor count");
                host.Clear();
            }
            if (sample >= 0) times[sample] = ticks * 1e6 / (frames * Stopwatch.Frequency);
        }
        foreach (var t in tasks) if (t.Ticks != frames * (samples + 2)) throw new Exception("Lost task tick");
        Array.Sort(times);
        Console.WriteLine($"{n,5} {mode,6} {times[samples / 2],10:F3} {times[samples / 2] * 1000 / n,8:F2} {(double)bytes / (samples * frames):F1}");
    }
}
