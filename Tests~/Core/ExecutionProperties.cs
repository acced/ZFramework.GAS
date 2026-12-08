using System;
using System.Collections.Generic;
using ZFramework.GAS;

internal static class ExecutionProperties
{
    private sealed class Probe : GameplayAbilityTask
    {
        public Action Step, End;
        public void Done() => Complete();
        protected override void OnTick(float dt) => Step?.Invoke();
        protected override void OnEnd(bool cancelled) => End?.Invoke();
    }

    public static void Run()
    {
        FrameMembership();
        RestartTransfersRegistration();
        PeriodicPartitions();
        PaymentSequences();
        OwnedTaskCounts();
        ReentrantSubscriptions();
        StatefulCalculationCounterexample();
    }

    // Independent oracle: frame-entry runs in reverse insertion order, minus removed runs.
    private static void FrameMembership()
    {
        for (int script = 0; script < 1024; script++) // 4 mutations for each of 5 peers
        {
            var host = new GameplayTaskHost();
            var tasks = new Probe[5];
            var want = new List<int>();
            var order = new List<int>();
            var seen = new List<int>();
            var driver = new Probe();
            for (int i = 0; i < tasks.Length; i++)
            {
                int id = i; tasks[i] = new Probe { Step = () => seen.Add(id) };
                host.Start(null, tasks[i]); order.Add(i);
            }
            driver.Step = () =>
            {
                for (int i = 0; i < tasks.Length; i++)
                {
                    int op = (script >> (i * 2)) & 3;
                    if (op == 0) continue;
                    if (op == 1) tasks[i].Done(); // registration stays visible until visited
                    else
                    {
                        host.Cancel(tasks[i]); order.Remove(i);
                        if (op == 3) { host.Start(null, tasks[i]); order.Add(i); }
                    }
                }
                var visible = new List<Probe>();
                for (int j = 0; j < 5; j++)
                    if (((script >> (2 * j)) & 3) < 2) visible.Add(tasks[j]);
                visible.Add(driver); // new runs were appended after the driver
                for (int j = 0; j < 5; j++)
                    if (((script >> (2 * j)) & 3) == 3) visible.Add(tasks[j]);
                if (host.Count != visible.Count) throw new Exception($"callback count: script={script}");
                for (int j = 0; j < visible.Count; j++)
                    if (host[j] != visible[j]) throw new Exception($"callback index: script={script}");
                driver.Done();
            };
            host.Start(null, driver); host.Tick(1);
            for (int i = 4; i >= 0; i--)
            {
                int op = (script >> (i * 2)) & 3;
                if (op == 0) want.Add(i);
                if (op == 1) order.Remove(i);
            }
            if (!System.Linq.Enumerable.SequenceEqual(want, seen) || host.Count != order.Count)
                throw new Exception($"frame script={script}, saw {string.Join(",", seen)}");
            for (int i = 0; i < order.Count; i++)
                if (host[i] != tasks[order[i]]) throw new Exception($"registration order: script={script}");
            seen.Clear(); host.Tick(1); order.Reverse();
            if (!System.Linq.Enumerable.SequenceEqual(order, seen)) throw new Exception($"next frame: script={script}");
        }
        Console.WriteLine("PASS FrameMembership (1024 exhaustive mutation scripts)");
    }

    private static void RestartTransfersRegistration()
    {
        foreach (bool sameHost in new[] { true, false })
        foreach (bool inTick in new[] { true, false })
        foreach (bool viaCancel in new[] { false, true })
        {
            var a = new GameplayTaskHost(); var b = sameHost ? a : new GameplayTaskHost();
            int ticks = 0;
            var task = new Probe(); task.Step = () => ticks++;
            task.End = () => { task.End = null; b.Start(null, task); };
            a.Start(null, task);
            void Finish() { if (viaCancel) a.Cancel(task); else task.Done(); }
            if (inTick) { task.Step = () => { task.Step = () => ticks++; Finish(); }; a.Tick(1); }
            else Finish();
            if (b.Count != 1 || (!sameHost && (a.Count != 0 || a.Cancel(task))))
                throw new Exception($"A completed run retained the new registration: sameHost={sameHost}, inTick={inTick}, viaCancel={viaCancel}");
            b.Tick(1);
            if (ticks != 1) throw new Exception("New run must advance exactly once");
        }
        Console.WriteLine("PASS RestartTransfersRegistration (8 combos: same/cross host, in/between tick, complete/cancel)");
    }

    // Integer quarter-seconds have exact binary representations. Compare every prefix to the integer model.
    private static void PeriodicPartitions()
    {
        var hp = new AttributeId(1);
        for (int seed = 0; seed < 512; seed++)
        {
            var rng = new Random(seed);
            int d = rng.Next(1, 49), p = rng.Next(1, 13), elapsed = 0;
            var asc = new AbilitySystemComponent();
            var value = asc.Attributes.Add(hp, 100);
            asc.Effects.Apply(new GameplayEffectSpec(new GameplayEffectDefinition(EffectDurationPolicy.Duration,
                duration: d / 4f, period: p / 4f, modifiers: new[] { new EffectModifier(hp, ModifierOperation.Add, EffectMagnitude.Fixed(-1)) })));
            while (elapsed < d)
            {
                int step = rng.Next(1, 22); elapsed += step; asc.Tick(step / 4f);
                if (value.BaseValue != 100 - Math.Min(d, elapsed) / p || asc.Effects.Count != (elapsed < d ? 1 : 0))
                    throw new Exception($"period boundary: seed={seed}, elapsed={elapsed}");
            }
        }
        Console.WriteLine("PASS PeriodicPartitions (512 seeds)");
    }

    private static void PaymentSequences()
    {
        var mana = new AttributeId(1);
        for (int seed = 0; seed < 256; seed++)
        {
            var rng = new Random(seed); int cost = rng.Next(1, 10), balance = 27, version = 0;
            var asc = new AbilitySystemComponent(); var value = asc.Attributes.Add(mana, balance);
            var spec = asc.GrantAbility(new GameplayAbilityDefinition(cost: new GameplayEffectDefinition(EffectDurationPolicy.Instant,
                modifiers: new[] { new EffectModifier(mana, ModifierOperation.Add, EffectMagnitude.Fixed(-cost)) })));
            bool active = false, paid = false;
            for (int step = 0; step < 64; step++)
            {
                int op = rng.Next(6);
                if (op <= 1)
                {
                    bool allowed = !active && balance >= cost;
                    if (asc.CheckActivation(spec).Succeeded != allowed || asc.TryActivateAbility(spec, autoCommit: op == 1).Succeeded != allowed)
                        throw new Exception($"activation: seed={seed}, step={step}");
                    if (allowed) { active = true; version++; paid = op == 1; if (paid) balance -= cost; }
                }
                else if (op <= 3)
                {
                    int requested = op == 2 ? version : version - 1;
                    bool allowed = requested == version && active && (paid || balance >= cost);
                    if (asc.CommitAbility(spec, requested).Succeeded != allowed) throw new Exception($"commit: seed={seed}, step={step}");
                    if (allowed && !paid) { paid = true; balance -= cost; }
                }
                else if (op == 4) { asc.EndAbility(spec); active = false; }
                else { balance = rng.Next(40); value.BaseValue = balance; }
                if (active != spec.IsActive || version != spec.ActivationVersion || balance != value.BaseValue || (active && paid != spec.IsCommitted))
                    throw new Exception($"payment state: seed={seed}, step={step}");
            }
        }
        Console.WriteLine("PASS PaymentSequences (256 seeds x 64 operations)");
    }

    // Compare the O(1) lifetime counter to the original slow definition after each mutation.
    private static void OwnedTaskCounts()
    {
        for (int seed = 0; seed < 128; seed++)
        {
            var rng = new Random(seed);
            var owner = new AbilitySystemComponent();
            var scene = new GameplayTaskHost();
            var abilities = new GameplayAbilitySpec[3];
            for (int i = 0; i < abilities.Length; i++) abilities[i] = owner.GrantAbility(new GameplayAbilityDefinition());
            var tasks = new Probe[8];
            for (int i = 0; i < tasks.Length; i++) tasks[i] = new Probe();
            for (int step = 0; step < 96; step++)
            {
                var a = abilities[rng.Next(3)]; var t = tasks[rng.Next(8)];
                switch (rng.Next(7))
                {
                    case 0: owner.TryActivateAbility(a); break;
                    case 1: owner.EndAbility(a); break;
                    case 2: if (a.IsActive && !t.IsActive) owner.StartTask(a, t); break;
                    case 3: if (!t.IsActive) scene.Start(a, t); break;
                    case 4: t.Done(); break;
                    case 5: scene.Clear(); break;
                    case 6: owner.Tick(0); scene.Tick(0); break;
                }
                foreach (var spec in abilities)
                {
                    int count = 0;
                    var expectedMembers = new List<GameplayAbilityTask>();
                    for (int i = 0; i < owner.ActiveTaskCount; i++)
                    {
                        var registered = owner.GetActiveTask(i);
                        if (registered.Ability == spec) expectedMembers.Add(registered);
                        if (registered.IsActive && registered.Ability == spec && registered.ActivationVersion == spec.ActivationVersion) count++;
                    }
                    var linked = new List<GameplayAbilityTask>();
                    GameplayAbilityTask prev = null;
                    for (var cur = spec.TaskHead; cur != null; prev = cur, cur = cur.NextInAbility)
                    {
                        if (cur.PrevInAbility != prev) throw new Exception($"dll prev link: seed={seed}, step={step}");
                        linked.Add(cur);
                        if (linked.Count > expectedMembers.Count) throw new Exception($"dll cycle: seed={seed}, step={step}");
                    }
                    if (prev != spec.TaskTail || count != spec.ActiveOwnedTasks || expectedMembers.Count != spec.RegisteredTasks ||
                        !System.Linq.Enumerable.SequenceEqual(expectedMembers, linked))
                        throw new Exception($"lifetime: seed={seed}, step={step}");
                }
            }
        }
        Console.WriteLine("PASS OwnedTaskCounts (128 seeds x 96 operations)");
    }

    private static void ReentrantSubscriptions()
    {
        // Every combination of remove/clear, add, nested publish and throw. Both channels share this contract.
        for (int script = 0; script < 16; script++)
        foreach (bool cue in new[] { false, true })
        {
            var owner = new AbilitySystemComponent(); var router = new GameplayCueRouter(); var channel = owner.Events;
            int victims = 0, added = 0; bool first = true;
            Action<GameplayCueParameters> cv = _ => victims++;
            Action<GameplayEvent> ev = _ => victims++;
            void Publish()
            {
                if (cue) router.Dispatch(new GameplayCueParameters("Cue.Hit.Fire", GameplayCueEvent.Executed, null, null, 1));
                else channel.Send(new GameplayEvent("Cue.Hit.Fire", null, default));
            }
            void Mutate()
            {
                if (!first) return;
                first = false;
                if ((script & 1) != 0) { if (cue) router.Clear(); else owner.Clear(); }
                else { if (cue) router.Unregister("Cue.Hit.Fire", cv); else channel.Unsubscribe("Cue.Hit.Fire", ev); }
                if ((script & 2) != 0)
                {
                    if (cue) router.Register("Cue.Hit", _ => added++); else channel.Subscribe("Cue.Hit", _ => added++);
                }
                if ((script & 4) != 0) Publish();
                if ((script & 8) != 0) throw new OperationCanceledException();
            }
            if (cue) { router.Register("Cue.Hit.Fire", _ => Mutate()); router.Register("Cue.Hit.Fire", cv); }
            else { channel.Subscribe("Cue.Hit.Fire", _ => Mutate()); channel.Subscribe("Cue.Hit.Fire", ev); }
            try { Publish(); } catch (OperationCanceledException) when ((script & 8) != 0) { }
            Publish();
            int expected = (script & 2) == 0 ? 0 : ((script & 4) == 0 ? 1 : 2);
            if (added != expected || victims != 0) throw new Exception($"publish: script={script}, cue={cue}");
        }
        // Received fires BEFORE the scoped snapshot is taken.
        var ch = new GameplayEventChannel();
        int lateScoped = 0, removedScoped = 0;
        Action<GameplayEvent> doomed = _ => removedScoped++;
        ch.Subscribe("Cue.Hit", doomed);
        ch.Received += _ => { ch.Unsubscribe("Cue.Hit", doomed); ch.Subscribe("Cue.Hit.Fire", _ => lateScoped++); };
        ch.Send(new GameplayEvent("Cue.Hit.Fire", null, default));
        if (lateScoped != 1 || removedScoped != 0) throw new Exception("Received must precede scoped snapshot");
        Console.WriteLine("PASS ReentrantSubscriptions (32 exhaustive dispatch scripts + Received-before-scoped)");
    }

    private sealed class AlternatingCost : IEffectCalculation
    {
        private int _calls;
        public float Evaluate(in GameplayEffectSpec spec, AttributeSet target) => ++_calls % 2 == 1 ? -1 : -3;
    }

    // Witness, not a promised outcome for arbitrary calculators: preview equality needs a pure calculation.
    private static void StatefulCalculationCounterexample()
    {
        var mana = new AttributeId(1); var owner = new AbilitySystemComponent(); var resource = owner.Attributes.Add(mana, 2);
        var spec = owner.GrantAbility(new GameplayAbilityDefinition(cost: new GameplayEffectDefinition(EffectDurationPolicy.Instant,
            modifiers: new[] { new EffectModifier(mana, ModifierOperation.Add, EffectMagnitude.FromCalculation(new AlternatingCost())) })));
        if (!owner.CheckActivation(spec).Succeeded || owner.TryActivateAbility(spec).Result != AbilityActivationResult.CannotAfford ||
            resource.BaseValue != 2 || spec.IsActive) throw new Exception("The counterexample no longer reproduces; reassess the contract.");
        Console.WriteLine("PASS Counterexample: an impure cost can make preview and activation disagree");
    }
}
