"""Compare public-API Core algorithmic benchmarks against any git revision (e.g. c2c0455, 596d653)."""
import argparse
import os
from pathlib import Path
import subprocess
import tempfile
from xml.etree import ElementTree as ET
from zipfile import ZipFile

BENCH_CS = r"""
using System;
using System.Diagnostics;
using GameplayTags;
using ZFramework.GAS;

internal static class RuntimeBench
{
    private sealed class DummyTask : GameplayAbilityTask { protected override void OnTick(float dt) { } }

    private static double MedianUs(int warmup, int samples, Action action)
    {
        for (int i = 0; i < warmup; i++) action();
        var times = new double[samples];
        for (int i = 0; i < samples; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            action();
            times[i] = (Stopwatch.GetTimestamp() - t0) * 1e6 / Stopwatch.Frequency;
        }
        Array.Sort(times);
        return times[samples / 2];
    }

    public static void Main()
    {
        GameplayTagManager.Initialize(
            new GameplayTagRegistration("Ability.Attack.Melee"),
            new GameplayTagRegistration("Buff.Rage"),
            new GameplayTagRegistration("Debuff.Poison"),
            new GameplayTagRegistration("Cooldown.Attack"),
            new GameplayTagRegistration("Cue.Hit.Fire"));
        const int N = 4096;

        // 1. Remove N active effects one-by-one by handle (was O(N^2), now O(N))
        var infDef = new GameplayEffectDefinition(EffectDurationPolicy.Infinite);
        var handles = new ActiveGameplayEffectHandle[N];
        var asc1 = new AbilitySystemComponent();
        double rmUs = MedianUs(1, 5, () =>
        {
            for (int i = 0; i < N; i++) asc1.Effects.Apply(new GameplayEffectSpec(infDef), out handles[i]);
            long s = Stopwatch.GetTimestamp();
            for (int i = 0; i < N; i++) asc1.Effects.Remove(handles[i]);
            _ = s;
        });
        // Isolate remove timing alone:
        double rmOnlyUs = 0;
        {
            var times = new double[7];
            for (int s = -1; s < times.Length; s++)
            {
                for (int i = 0; i < N; i++) asc1.Effects.Apply(new GameplayEffectSpec(infDef), out handles[i]);
                long t0 = Stopwatch.GetTimestamp();
                for (int i = 0; i < N; i++) if (!asc1.Effects.Remove(handles[i])) throw new Exception("rm");
                double us = (Stopwatch.GetTimestamp() - t0) * 1e6 / Stopwatch.Frequency;
                if (s >= 0) times[s] = us;
            }
            Array.Sort(times);
            rmOnlyUs = times[times.Length / 2];
        }
        _ = rmUs;

        // 2. Tick with N=8192 passive Infinite effects (was O(N), now O(1))
        var asc2 = new AbilitySystemComponent();
        for (int i = 0; i < 8192; i++) asc2.ApplyEffectToSelf(infDef);
        double passiveTickUs = MedianUs(2, 9, () => { for (int t = 0; t < 1000; t++) asc2.Tick(0.016f); }) / 1000.0;

        // 3. Apply+stack into N=2048 distinct stackable definitions (was O(N^2), now O(N))
        var asc3 = new AbilitySystemComponent();
        var stackDefs = new GameplayEffectDefinition[2048];
        for (int i = 0; i < stackDefs.Length; i++)
            stackDefs[i] = new GameplayEffectDefinition(EffectDurationPolicy.Infinite,
                stacking: new EffectStackingRule(EffectStacking.AggregateByTarget, limit: 10));
        for (int i = 0; i < stackDefs.Length; i++) asc3.ApplyEffectToSelf(stackDefs[i]);
        double stackUs = MedianUs(1, 7, () =>
        {
            for (int i = 0; i < stackDefs.Length; i++) asc3.ApplyEffectToSelf(stackDefs[i]);
        });

        // 4. RemoveEffectsWithAnyTag hitting 1 target among 8192 untagged effects (was O(N), now O(1))
        var poisonDef = new GameplayEffectDefinition(EffectDurationPolicy.Infinite,
            tags: new EffectTags(granted: new GameplayTagSet("Debuff.Poison")));
        var debuffQuery = new GameplayTagSet("Debuff");
        double tagRemoveUs = MedianUs(2, 9, () =>
        {
            for (int r = 0; r < 100; r++)
            {
                asc2.ApplyEffectToSelf(poisonDef);
                if (asc2.Effects.RemoveEffectsWithAnyTag(debuffQuery) != 1) throw new Exception("tagrm");
            }
        }) / 100.0;

        // 5. Cancel N=2048 abilities each owning 2 tasks (was O(N^2), now O(N))
        var asc5 = new AbilitySystemComponent();
        var abDef = new GameplayAbilityDefinition();
        var specs5 = new GameplayAbilitySpec[2048];
        var tasksA = new DummyTask[2048];
        var tasksB = new DummyTask[2048];
        for (int i = 0; i < 2048; i++) { specs5[i] = asc5.GrantAbility(abDef); tasksA[i] = new DummyTask(); tasksB[i] = new DummyTask(); }
        double cancel2TaskUs;
        {
            var times = new double[7];
            for (int s = -1; s < times.Length; s++)
            {
                for (int i = 0; i < 2048; i++)
                {
                    asc5.TryActivateAbility(specs5[i]);
                    asc5.StartTask(specs5[i], tasksA[i]);
                    asc5.StartTask(specs5[i], tasksB[i]);
                }
                long t0 = Stopwatch.GetTimestamp();
                for (int i = 0; i < 2048; i++) asc5.CancelAbility(specs5[i]);
                double us = (Stopwatch.GetTimestamp() - t0) * 1e6 / Stopwatch.Frequency;
                if (s >= 0) times[s] = us;
            }
            Array.Sort(times);
            cancel2TaskUs = times[times.Length / 2];
        }

        // 6. CancelAbilitiesWithTags with 4096 granted abilities and 1 active (was O(N), now O(1))
        var asc6 = new AbilitySystemComponent();
        var atkDef = new GameplayAbilityDefinition(abilityTags: new GameplayTagSet("Ability.Attack.Melee"));
        var atkQuery = new GameplayTagSet("Ability.Attack");
        var specs6 = new GameplayAbilitySpec[4096];
        for (int i = 0; i < 4096; i++) specs6[i] = asc6.GrantAbility(atkDef);
        double cancel1Of4096Us = MedianUs(2, 9, () =>
        {
            for (int r = 0; r < 200; r++)
            {
                asc6.TryActivateAbility(specs6[0]);
                if (asc6.CancelAbilitiesWithTags(atkQuery) != 1) throw new Exception("c1");
            }
        }) / 200.0;

        Console.WriteLine($"remove_by_handle_4096   {rmOnlyUs:F3} us");
        Console.WriteLine($"passive_tick_8192       {passiveTickUs:F4} us/tick");
        Console.WriteLine($"stack_lookup_2048       {stackUs:F3} us");
        Console.WriteLine($"tag_remove_1_of_8192    {tagRemoveUs:F3} us");
        Console.WriteLine($"cancel_2048x2_tasks     {cancel2TaskUs:F3} us");
        Console.WriteLine($"cancel_1_of_4096_grants {cancel1Of4096Us:F3} us");
    }
}
"""


def run(*args, **kwargs):
    return subprocess.run(args, check=True, text=True, capture_output=True, **kwargs).stdout


def measure_rev(work: Path, root: Path, tags: Path, label: str, rev: str | None) -> dict[str, float]:
    if rev:
        base_dir = work / f"src-{label}"
        archive = work / f"{label}.zip"
        subprocess.run(["git", "archive", "--format=zip", "-o", str(archive), rev, "--", "Runtime", "ZFramework.GAS.Core.csproj"],
                       cwd=root, check=True)
        with ZipFile(archive) as z:
            z.extractall(base_dir)
        core = base_dir / "ZFramework.GAS.Core.csproj"
        proj = ET.parse(core)
        proj.find(".//ProjectReference").set("Include", str(tags))
        proj.write(core, encoding="utf-8")
    else:
        core = root / "ZFramework.GAS.Core.csproj"
    runner = work / f"run-{label}"
    runner.mkdir()
    (runner / "Program.cs").write_text(BENCH_CS, encoding="utf-8")
    exe = ET.fromstring('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType>'
                        '<TargetFramework>net8.0</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup><ItemGroup/></Project>')
    ET.SubElement(exe.find("ItemGroup"), "ProjectReference", Include=str(core))
    csproj = runner / "Bench.csproj"
    ET.ElementTree(exe).write(csproj, encoding="utf-8")
    subprocess.run(["dotnet", "build", str(csproj), "-c", "Release", "--disable-build-servers", "-v:q"], check=True)
    out = run("dotnet", str(runner / "bin/Release/net8.0/Bench.dll"), env={**os.environ, "DOTNET_TieredCompilation": "0"})
    res = {}
    for line in out.strip().splitlines():
        parts = line.split()
        res[parts[0]] = float(parts[1])
    return res


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--base", default="c2c0455")
    args = p.parse_args()
    root = Path(__file__).resolve().parents[1]
    tags = root.parent / "ZFramework.GameplayTags/GameplayTags.Runtime.csproj"
    with tempfile.TemporaryDirectory(prefix="gas-rtbench-") as tmp:
        work = Path(tmp)
        before = measure_rev(work, root, tags, "base", args.base)
        after = measure_rev(work, root, tags, "working", None)
    print(f"{'benchmark':26s} {args.base:>12s} {'working':>12s} {'speedup':>10s}")
    for k in before:
        b, a = before[k], after[k]
        print(f"{k:26s} {b:12.4f} {a:12.4f} {(b / a if a > 0 else float('inf')):9.2f}x")


if __name__ == "__main__":
    main()
