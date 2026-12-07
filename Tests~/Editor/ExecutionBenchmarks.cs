using System;
using System.Diagnostics;
using UnityEngine;
using ZFramework.GAS.Unity;
using Debug = UnityEngine.Debug;

namespace ZFramework.GAS.Editor.Tests
{
    // Batch entry point, not a pass/fail timing threshold. Compiles against the pre-refactor API too.
    public static class ExecutionBenchmarks
    {
        public static void Run()
        {
            TestTags.Initialize();
            foreach (int count in new[] { 1, 64, 512, 2048 })
                foreach (bool wait in new[] { false, true }) Measure(count, wait);
        }

        private static void Measure(int count, bool wait)
        {
            var owner = new AbilitySystemComponent();
            var runner = new SkillRunner(owner);
            var skills = new GameplayAbilityAsset[count];
            int starts = 0, ends = 0;
            runner.CastStarted += _ => starts++;
            owner.OnAbilityEnded += (_, __) => ends++;
            int batches = Math.Max(1, 512 / count);
            try
            {
                for (int i = 0; i < count; i++)
                {
                    var a = skills[i] = ScriptableObject.CreateInstance<GameplayAbilityAsset>();
                    if (wait) a.activationActions = new SkillAction[] { new WaitSkillAction { timeout = new SkillNumber(1f) } };
                    runner.Grant(a);
                }
                var us = new double[9];
                for (int sample = -2; sample < us.Length; sample++)
                {
                    var then = Stopwatch.GetTimestamp();
                    for (int batch = 0; batch < batches; batch++)
                    {
                        foreach (var a in skills)
                            if (!runner.TryCast(a).Succeeded) throw new Exception("Cast refused");
                        if (wait) for (int t = 0; t < 8; t++) owner.Tick(.125f);
                    }
                    double elapsed = (Stopwatch.GetTimestamp() - then) * 1e6 / Stopwatch.Frequency / batches;
                    if (sample >= 0) us[sample] = elapsed;
                    if (starts != (sample + 3) * batches * count || ends != starts || owner.ActiveTaskCount != 0)
                        throw new Exception("Benchmark failed to execute complete casts");
                }
                Array.Sort(us);
                Debug.Log($"GAS-BENCH {count} {(wait ? "wait8" : "instant")} {us[us.Length / 2]:F3} us/batch");
            }
            finally
            {
                owner.Clear();
                foreach (var a in skills) if (a != null) UnityEngine.Object.DestroyImmediate(a);
            }
        }
    }
}
