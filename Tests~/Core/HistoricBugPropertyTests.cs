using System;
using System.Collections.Generic;
using System.Linq;
using GameplayTags;
using ZFramework.GAS;

/// <summary>
/// Seeded & exhaustive property tests turning Core historic bug fixes (#1-#30)
/// and newly discovered invariant fixes / counterexamples into automated checks.
/// </summary>
internal static class HistoricBugPropertyTests
{
    private static readonly GameplayTag[] AllTags =
    {
        "Ability.Attack", "Ability.Attack.Melee", "Ability.AttackSpeed",
        "Buff", "Buff.Rage", "Cooldown", "Cooldown.Attack",
        "Debuff", "Debuff.Poison", "DebuffSlow",
        "Cue.Hit", "Cue.Hit.Fire", "Cue.HitSpeed"
    };

    private static void Check(bool cond, string msg) { if (!cond) throw new Exception(msg); }

    private static void ExpectThrows<T>(Action action, string msg) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new Exception(msg);
    }

    private sealed class ProbeTask : GameplayAbilityTask
    {
        public Action Step;
        public Action<bool> EndCb;
        public void Done() => Complete();
        protected override void OnTick(float dt) => Step?.Invoke();
        protected override void OnEnd(bool cancelled) => EndCb?.Invoke(cancelled);
    }

    private sealed class CountingCalc : IEffectCalculation
    {
        private readonly float _value;
        public int Calls;
        public CountingCalc(float value) => _value = value;
        public float Evaluate(in GameplayEffectSpec spec, AttributeSet target) { Calls++; return _value; }
    }

    public static void Run()
    {
        InstantSnapshotAndReentrantPoolPath();          // #1
        SpecAliasingAndImmutableParamsAndChainDepth();  // #2, #3, #20
        LevelFreezeAndClamping();                       // #4
        StrictTypedParameterMatrix();                   // #5
        DynamicTimerValidationAndMissingCostAttr();     // #6, #21
        IllegalStartTaskGuards();                       // #7
        SourceIdentityNormalizationAndPoolCycles();     // #8, #9
        ReentrantTickRejectionAndUnwind();              // #10
        ReentrantCancelMatchingSnapshot();              // #11
        LiveVsSnapshotSourceEvaluation();               // #12
        SinglePassCostCooldownResolution();             // #13
        PaymentGatesWithCooldownsAndEffectTags();       // #14
        ExhaustiveCommitCallbackReentry();              // #15
        EffectRemovalAtEveryPublicationStep();          // #16
        ReplacementNeverSelfRemoves();                  // #17
        IndexerSkipsPendingRemoveDuringCallbacks();     // #18
        InstantDivisionNoEpsilonAndZeroThrow();         // #19
        AttributeRollbackReentrancyAndMaskedDivide();   // #22 + new counterexamples
        MultiModifierNetCostPermutationInvariance();    // #23
        StackingPoliciesAndTimerMutationsMatrix();      // #24
        OngoingRequiredAndBlockedMaintenance();         // #25
        SharedCooldownLongestAndHotReload();            // #26
        ClearPassLimitAndPostThrowRecovery();           // #27
        TargetScopedCueHierarchyReentry();              // #28
        TagSetConstructorAndPredicateParity();          // #29
        AttributeSetFastVsFallbackParity();             // #30
        LargeIndexedEffectContainerMatchesNaiveModel(); // O(1) index parity + RemoveEffectsFrom
        MultiTaskAbilityDllReentrantCancel();           // Intrusive DLL cancel with 2+ tasks
        NonFiniteTickAndModifyRemainingRejected();      // NaN/Inf immortal-effect fix
        PartialMultiModApplyRollback();                 // Partial modifier install rollback
        ImpureCallbackAndBuffDebtCounterexamples();     // Documented SAT witnesses
        ForeignSpecRejectedAndClearAlwaysTerminates();  // Review #1: foreign spec vs Clear()
        CrossAbilityTaskTransferAndDirectCancelAutoEnd(); // Review #3 + Cancel(task) order
        ReentrantSetStacksKeepsAllAttributesCoherent(); // Review #4: multi-attribute stack version
        NestedMultiTagModifyRemainingParity();          // Review #5 + #6 cutoff on ModifyRemaining
        IndexedRemoveEffectsWithAnyTagCutoffParity();   // Review #6: callback-applied effects skipped
        TickableOrderPreservesFifoAcrossRemovals();     // Review #7: stable amortized _tickable order
        ReentrantResolveRejectedAndClearTerminates();   // Follow-up P1: cost/cooldown resolve reentry
        IndexedVsUnindexedFullStateParity();            // Follow-up P1+P2: dup stack key & callback order
        FloatCostCheckMatchesActualSequentialDebit();   // Follow-up P2: CheckCost matches Float32 debit
    }

    private static void InstantSnapshotAndReentrantPoolPath()
    {
        for (int seed = 0; seed < 32; seed++)
        {
            var rng = new Random(seed);
            int n = seed % 2 == 0 ? rng.Next(1, 20) : rng.Next(129, 160); // cross 128 stackalloc threshold
            var asc = new AbilitySystemComponent();
            var attrs = new GameplayAttribute[4];
            for (int i = 0; i < 4; i++) attrs[i] = asc.Attributes.Add(new AttributeId(i), 100 + i * 10);
            var mods = new EffectModifier[n];
            var expectedResolved = new float[n];
            for (int i = 0; i < n; i++)
            {
                int target = rng.Next(4);
                int cap = rng.Next(4);
                float coeff = rng.Next(-2, 3);
                float k = rng.Next(-3, 4);
                mods[i] = new EffectModifier(new AttributeId(target), ModifierOperation.Add,
                    rng.Next(2) == 0 ? EffectMagnitude.Fixed(k) : EffectMagnitude.FromAttribute(new AttributeId(cap), coeff, MagnitudeCapture.Target, k));
                expectedResolved[i] = mods[i].Magnitude.Kind == MagnitudeKind.Fixed ? k : k + coeff * attrs[cap].CurrentValue;
            }
            var outer = new GameplayEffectDefinition(EffectDurationPolicy.Instant, modifiers: mods);
            var inner = new GameplayEffectDefinition(EffectDurationPolicy.Instant,
                modifiers: new[] { new EffectModifier(new AttributeId(1), ModifierOperation.Add, EffectMagnitude.Fixed(-7)) });
            bool fired = false;
            attrs[0].OnCurrentValueChanged += (_, _, _) => { if (!fired) { fired = true; asc.Effects.Apply(new GameplayEffectSpec(inner)); } };
            asc.Effects.Apply(new GameplayEffectSpec(outer));
            var want = new float[] { 100, 110 + (fired ? -7 : 0), 120, 130 };
            for (int i = 0; i < n; i++) want[mods[i].Target.Value] += expectedResolved[i];
            for (int i = 0; i < 4; i++)
                Check(Math.Abs(attrs[i].BaseValue - want[i]) < 1e-2f, $"instant snapshot seed={seed} attr={i}: {attrs[i].BaseValue} vs {want[i]}");
        }
        Console.WriteLine("PASS InstantSnapshotAndReentrantPoolPath (#1, 32 seeds incl. >128 pool)");
    }

    private static void SpecAliasingAndImmutableParamsAndChainDepth()
    {
        var hpId = new AttributeId(1);
        for (int seed = 0; seed < 48; seed++)
        {
            var rng = new Random(seed);
            var router = new GameplayCueRouter();
            var asc = new AbilitySystemComponent(cueRouter: router);
            var hp = asc.Attributes.Add(hpId, 1000);
            float pVal = -rng.Next(1, 9);
            var dict = new Dictionary<string, SkillParameterValue> { ["d"] = new SkillParameterValue(pVal) };
            var paramValues = new SkillParameterValues(dict);
            var ctx = new EffectEvaluationContext(1, paramValues);
            dict["d"] = new SkillParameterValue(-9999f);

            var childMods = new[] { new EffectModifier(hpId, ModifierOperation.Add, EffectMagnitude.FromParameter("d")) };
            var child = new GameplayEffectDefinition(EffectDurationPolicy.Instant, modifiers: childMods);
            childMods[0] = new EffectModifier(hpId, ModifierOperation.Add, EffectMagnitude.Fixed(-9999f));

            var parentChildren = new[] { new ConditionalEffect(child, EffectTrigger.Applied) };
            var parent = new GameplayEffectDefinition(seed % 2 == 0 ? EffectDurationPolicy.Instant : EffectDurationPolicy.Duration,
                duration: 1f,
                modifiers: new[] { new EffectModifier(hpId, ModifierOperation.Add, EffectMagnitude.Fixed(-1)) },
                cueTags: new GameplayTagSet("Cue.Hit.Fire"),
                conditionalEffects: parentChildren);
            parentChildren[0] = new ConditionalEffect(new GameplayEffectDefinition(EffectDurationPolicy.Instant,
                modifiers: new[] { new EffectModifier(hpId, ModifierOperation.Add, EffectMagnitude.Fixed(-8888)) }), EffectTrigger.Applied);

            var decoy = new GameplayEffectDefinition(EffectDurationPolicy.Instant,
                modifiers: new[] { new EffectModifier(hpId, ModifierOperation.Add, EffectMagnitude.Fixed(-7777)) });
            var spec = new GameplayEffectSpec(parent, source: "orig", context: ctx);
            int cues = 0;
            router.Register("Cue.Hit.Fire", _ => { cues++; spec = new GameplayEffectSpec(decoy, source: "decoy"); });
            hp.OnCurrentValueChanged += (_, _, _) => spec = new GameplayEffectSpec(decoy, source: "decoy");

            asc.Effects.Apply(in spec, out var handle);
            Check(cues == 1, $"cue seed={seed}");
            float wantBase = seed % 2 == 0 ? 1000 - 1 + pVal : 1000 + pVal;
            Check(hp.BaseValue == wantBase, $"aliasing/param freeze seed={seed}: {hp.BaseValue} vs {wantBase}");
            if (seed % 2 == 1)
            {
                Check(asc.Effects.TryGetInfo(handle, out var info) && Equals(info.Source, "orig") && ReferenceEquals(info.Definition, parent),
                    $"persistent spec aliased seed={seed}");
            }
        }
        // Conditional effect chain depth limit = 8
        for (int depth = 1; depth <= 10; depth++)
        {
            var node = new GameplayEffectDefinition(EffectDurationPolicy.Instant,
                modifiers: new[] { new EffectModifier(hpId, ModifierOperation.Add, EffectMagnitude.Fixed(-1)) });
            for (int d = 1; d < depth; d++)
                node = new GameplayEffectDefinition(EffectDurationPolicy.Instant,
                    conditionalEffects: new[] { new ConditionalEffect(node, EffectTrigger.Applied) });
            var asc = new AbilitySystemComponent();
            var hp = asc.Attributes.Add(hpId, 10);
            if (depth <= 9) { asc.ApplyEffectToSelf(node); Check(hp.BaseValue == 9, $"depth={depth}"); }
            else ExpectThrows<InvalidOperationException>(() => asc.ApplyEffectToSelf(node), $"depth={depth} must throw");
        }
        Console.WriteLine("PASS SpecAliasingAndImmutableParamsAndChainDepth (#2,#3,#20, 48 seeds + depth 1..10)");
    }

    private static void LevelFreezeAndClamping()
    {
        var rng = new Random(104);
        var asc = new AbilitySystemComponent();
        var spec = asc.GrantAbility(new GameplayAbilityDefinition());
        var dummy = new GameplayEffectDefinition(EffectDurationPolicy.Instant);
        for (int i = 0; i < 128; i++)
        {
            int init = rng.Next(-5, 20), mid = rng.Next(-5, 20), len = rng.Next(1, 9);
            var table = Enumerable.Range(1, len).Select(v => (float)v * 10).ToArray();
            var mag = EffectMagnitude.ByLevel(table);
            spec.Level = init;
            asc.TryActivateAbility(spec);
            spec.Level = mid;
            int expected = Math.Max(1, init);
            Check(spec.EvaluationContext.Level == expected, $"frozen level i={i}");
            float resolved = new GameplayEffectSpec(dummy, context: spec.EvaluationContext).Resolve(mag, null);
            Check(resolved == table[Math.Clamp(expected, 1, len) - 1], $"table clamp i={i}");
            asc.EndAbility(spec);
            asc.TryActivateAbility(spec);
            Check(spec.EvaluationContext.Level == Math.Max(1, mid), $"next cast level i={i}");
            asc.EndAbility(spec);
        }
        Console.WriteLine("PASS LevelFreezeAndClamping (#4, 128 random casts)");
    }

    private static void StrictTypedParameterMatrix()
    {
        float[] samples = { float.NaN, float.NegativeInfinity, float.PositiveInfinity, -2147483904f, -100f, -1.5f, -0f, 0f, 0.5f, 1f, 2f, 42f, 2147483648f };
        foreach (SkillParameterKind kind in Enum.GetValues(typeof(SkillParameterKind)))
        foreach (float x in samples)
        {
            bool ok = float.IsFinite(x) && (kind == SkillParameterKind.Float
                || (kind == SkillParameterKind.Int && x == Math.Floor(x) && (double)x >= int.MinValue && (double)x <= int.MaxValue)
                || (kind == SkillParameterKind.Bool && (x == 0f || x == 1f)));
            if (!ok) { ExpectThrows<InvalidOperationException>(() => SkillParameterValue.FromNumber(kind, x), $"{kind}({x})"); continue; }
            var v = SkillParameterValue.FromNumber(kind, x);
            if (kind == SkillParameterKind.Int) Check(v.Integer == (int)x, "int");
            else ExpectThrows<InvalidOperationException>(() => _ = v.Integer, "wrong int getter");
            if (kind == SkillParameterKind.Bool) Check(v.Boolean == (x == 1f), "bool");
            else ExpectThrows<InvalidOperationException>(() => _ = v.Boolean, "wrong bool getter");
        }
        Console.WriteLine("PASS StrictTypedParameterMatrix (#5, 39 kind x float combos)");
    }

    private static void DynamicTimerValidationAndMissingCostAttr()
    {
        float[] grid = { float.NaN, float.NegativeInfinity, float.PositiveInfinity, -10f, -0.25f, 0f, 0.25f, 2f };
        var hpId = new AttributeId(1);
        foreach (float dur in grid)
        foreach (float per in grid)
        {
            var asc = new AbilitySystemComponent();
            var hp = asc.Attributes.Add(hpId, 100);
            var def = new GameplayEffectDefinition(EffectDurationPolicy.Duration, duration: 99f, period: 99f,
                modifiers: new[] { new EffectModifier(hpId, ModifierOperation.Add, EffectMagnitude.Fixed(-1)) },
                tags: new EffectTags(granted: new GameplayTagSet("Buff.Rage")),
                durationMagnitude: EffectMagnitude.FromParameter("d"),
                periodMagnitude: EffectMagnitude.FromParameter("p"));
            var ctx = new EffectEvaluationContext(1, new SkillParameterValues(new Dictionary<string, SkillParameterValue>
            {
                ["d"] = new SkillParameterValue(dur),
                ["p"] = new SkillParameterValue(per),
            }));
            bool valid = float.IsFinite(dur) && float.IsFinite(per) && per >= 0f;
            if (!valid)
            {
                ExpectThrows<InvalidOperationException>(() => asc.Effects.Apply(new GameplayEffectSpec(def, context: ctx)), $"d={dur} p={per}");
                Check(asc.Effects.Count == 0 && asc.OwnedTags.IsEmpty, "no partial mutation on invalid timer");
                continue;
            }
            asc.Effects.Apply(new GameplayEffectSpec(def, context: ctx), out var h);
            float wantDur = Math.Max(0f, dur);
            Check(asc.Effects.TryGetInfo(h, out var info) && info.Duration == wantDur && info.Period == per, $"timer no fallback d={dur} p={per}");
            asc.Tick(10f);
            int wantTicks = wantDur > 0f && per > 0f ? (int)(Math.Round(wantDur * 4) / Math.Round(per * 4)) : 0;
            Check(asc.Effects.Count == 0 && hp.BaseValue == 100 - wantTicks, $"ticks d={dur} p={per}: {hp.BaseValue}");
        }
        // Missing cost attribute reports InvalidConfiguration with exact AttributeId
        for (int id = -3; id <= 5; id++)
        {
            var asc = new AbilitySystemComponent();
            var missing = new AttributeId(id);
            var spec = asc.GrantAbility(new GameplayAbilityDefinition(cost: new GameplayEffectDefinition(EffectDurationPolicy.Instant,
                modifiers: new[] { new EffectModifier(missing, ModifierOperation.Add, EffectMagnitude.Fixed(-1)) })));
            var chk = asc.CheckActivation(spec);
            Check(chk.Result == AbilityActivationResult.InvalidConfiguration && chk.Attribute == missing, $"missing attr {id}");
        }
        Console.WriteLine("PASS DynamicTimerValidationAndMissingCostAttr (#6,#21, 64 timer combos)");
    }

    private static void IllegalStartTaskGuards()
    {
        var asc = new AbilitySystemComponent();
        var spec = asc.GrantAbility(new GameplayAbilityDefinition());
        var t = new ProbeTask();
        ExpectThrows<InvalidOperationException>(() => asc.StartTask(spec, t), "inactive spec");
        asc.TryActivateAbility(spec);
        ExpectThrows<ArgumentNullException>(() => asc.StartTask(spec, null), "null task");
        asc.StartTask(spec, t);
        ExpectThrows<InvalidOperationException>(() => asc.StartTask(spec, t), "already active");
        var host = new GameplayTaskHost();
        ExpectThrows<InvalidOperationException>(() => host.Start(spec, t), "already active cross-host");
        bool threwInClear = false;
        asc.OnAbilityEnded += (s, _) => { try { asc.StartTask(s, new ProbeTask()); } catch (InvalidOperationException) { threwInClear = true; } };
        asc.Clear();
        Check(threwInClear && asc.ActiveTaskCount == 0 && spec.ActiveOwnedTasks == 0 && spec.RegisteredTasks == 0, "clear guard");
        ExpectThrows<InvalidOperationException>(() => asc.StartTask(spec, new ProbeTask()), "revoked spec");
        Console.WriteLine("PASS IllegalStartTaskGuards (#7)");
    }

    private static void SourceIdentityNormalizationAndPoolCycles()
    {
        var rng = new Random(108);
        var target = new AbilitySystemComponent();
        var pool = Enumerable.Range(0, 4).Select(_ => new AbilitySystemComponent()).ToArray();
        var custom = new[] { new object(), new object() };
        var defs = Enumerable.Range(0, 3).Select(_ => new GameplayEffectDefinition(EffectDurationPolicy.Infinite,
            stacking: new EffectStackingRule(EffectStacking.AggregateBySource))).ToArray();
        var seenIds = new HashSet<AbilitySourceIdentity>();
        var model = new Dictionary<(int def, object id), int>();
        var gens = new int[4];
        foreach (var u in pool) seenIds.Add(u.SourceIdentity);

        for (int step = 0; step < 200; step++)
        {
            if (rng.Next(6) == 0)
            {
                int u = rng.Next(4);
                var old = pool[u].SourceIdentity;
                pool[u].Clear();
                Check(pool[u].Generation == ++gens[u], "gen monotonic");
                Check(old.Owner == null && ReferenceEquals(pool[u].SourceIdentity.Owner, pool[u]), "identity recycle");
                Check(seenIds.Add(pool[u].SourceIdentity), "pairwise distinct identity");
                continue;
            }
            int di = rng.Next(3);
            object raw, norm;
            if (rng.Next(3) < 2)
            {
                var u = pool[rng.Next(4)];
                norm = u.SourceIdentity;
                raw = rng.Next(2) == 0 ? (object)u : norm;
            }
            else raw = norm = custom[rng.Next(2)];
            target.Effects.Apply(new GameplayEffectSpec(defs[di], source: raw), out var h);
            model[(di, norm)] = model.TryGetValue((di, norm), out int c) ? c + 1 : 1;
            var found = target.Effects.FindFrom(defs[di], rng.Next(2) == 0 ? raw : norm);
            Check(found == h && target.Effects.TryGetInfo(h, out var info) && info.StackCount == model[(di, norm)], $"step={step}");
        }
        Console.WriteLine("PASS SourceIdentityNormalizationAndPoolCycles (#8,#9, 200 steps)");
    }

    private static void ReentrantTickRejectionAndUnwind()
    {
        foreach (bool throwOuter in new[] { false, true })
        {
            var asc = new AbilitySystemComponent();
            var hp = asc.Attributes.Add(new AttributeId(1), 100);
            int innerBlocked = 0;
            var dot = new GameplayEffectDefinition(EffectDurationPolicy.Duration, 2f, period: 0.5f,
                modifiers: new[] { new EffectModifier(hp.Id, ModifierOperation.Add, EffectMagnitude.Fixed(-1)) });
            hp.OnCurrentValueChanged += (_, _, _) =>
            {
                ExpectThrows<InvalidOperationException>(() => asc.Tick(0.5f), "nested ASC.Tick");
                ExpectThrows<InvalidOperationException>(() => asc.Effects.Tick(0.5f), "nested Effects.Tick");
                innerBlocked++;
                if (throwOuter) throw new ApplicationException("boom");
            };
            asc.ApplyEffectToSelf(dot);
            if (throwOuter) ExpectThrows<ApplicationException>(() => asc.Tick(0.5f), "outer throw");
            else asc.Tick(0.5f);
            Check(innerBlocked == 1 && hp.BaseValue == 99, "no extra dt elapsed");

            var host = new GameplayTaskHost();
            var task = new ProbeTask { Step = () => { ExpectThrows<InvalidOperationException>(() => host.Tick(1f), "nested host.Tick"); if (throwOuter) throw new ApplicationException("t"); } };
            host.Start(null, task);
            if (throwOuter) ExpectThrows<ApplicationException>(() => host.Tick(1f), "host outer throw");
            else host.Tick(1f);
            task.Step = null;
            host.Tick(1f); // _ticking must have unwound cleanly
        }
        Console.WriteLine("PASS ReentrantTickRejectionAndUnwind (#10)");
    }

    private static void ReentrantCancelMatchingSnapshot()
    {
        GameplayTag[] pool = { "Ability.Attack", "Ability.Attack.Melee", "Ability.AttackSpeed", "Buff.Rage" };
        for (int seed = 0; seed < 128; seed++)
        {
            var rng = new Random(seed);
            var asc = new AbilitySystemComponent();
            int n = rng.Next(1, 7);
            var specs = new GameplayAbilitySpec[n];
            for (int i = 0; i < n; i++)
            {
                specs[i] = asc.GrantAbility(new GameplayAbilityDefinition(abilityTags: new GameplayTagSet(pool[rng.Next(pool.Length)])));
                if (rng.Next(2) == 0) asc.TryActivateAbility(specs[i]);
            }
            bool all = rng.Next(3) == 0;
            var query = new GameplayTagSet(pool[rng.Next(pool.Length)]);
            var preActive = specs.Where(s => s.IsActive && (all || s.Definition.AbilityTags.HasAnyMatching(query)))
                .Select(s => (s, s.ActivationVersion)).ToHashSet();
            var ended = new HashSet<(GameplayAbilitySpec, int)>();
            int op = rng.Next(5);
            bool mutated = false;
            asc.OnAbilityEnded += (s, _) =>
            {
                ended.Add((s, s.ActivationVersion));
                if (mutated) return;
                mutated = true;
                var peer = specs[rng.Next(n)];
                if (op == 1) asc.EndAbility(peer);
                else if (op == 2) asc.TryActivateAbility(s); // reactivate self -> version bumps, must NOT be cancelled
                else if (op == 3) { asc.EndAbility(peer); asc.TryActivateAbility(peer); }
                else if (op == 4) { var extra = asc.GrantAbility(new GameplayAbilityDefinition(abilityTags: query)); asc.TryActivateAbility(extra); }
            };
            int reported = all ? asc.CancelAllAbilities() : asc.CancelAbilitiesWithTags(query);
            foreach (var pair in preActive) Check(ended.Contains(pair), $"missed pre-active seed={seed}");
            Check(reported <= preActive.Count, $"over-reported seed={seed}");
            if (op == 2 && mutated) Check(specs.Any(s => s.IsActive && !preActive.Contains((s, s.ActivationVersion))), "reactivated must survive");
        }
        Console.WriteLine("PASS ReentrantCancelMatchingSnapshot (#11, 128 seeds)");
    }

    private static void LiveVsSnapshotSourceEvaluation()
    {
        var rng = new Random(112);
        var atkId = new AttributeId(1);
        var hpId = new AttributeId(2);
        var dmg = new GameplayEffectDefinition(EffectDurationPolicy.Instant,
            modifiers: new[] { new EffectModifier(hpId, ModifierOperation.Add, EffectMagnitude.FromAttribute(atkId, -1f, MagnitudeCapture.Source)) });
        for (int i = 0; i < 64; i++)
        {
            var src = new AbilitySystemComponent();
            var dst = new AbilitySystemComponent();
            float t0 = rng.Next(1, 50);
            var atk = src.Attributes.Add(atkId, t0);
            var hp = dst.Attributes.Add(hpId, 1000);
            var snap = new EffectEvaluationContext(1, source: src.Attributes);
            var live = EffectEvaluationContext.Live(1, src.Attributes);
            float t1 = rng.Next(1, 50);
            atk.BaseValue = t1;
            dst.Effects.Apply(new GameplayEffectSpec(dmg, src.Attributes, src, snap));
            Check(hp.BaseValue == 1000 - t0, "snapshot keeps t0");
            dst.Effects.Apply(new GameplayEffectSpec(dmg, src.Attributes, src, live));
            Check(hp.BaseValue == 1000 - t0 - t1, "live reads t1");
        }
        Console.WriteLine("PASS LiveVsSnapshotSourceEvaluation (#12, 64 seeds)");
    }

    private static void SinglePassCostCooldownResolution()
    {
        for (int seed = 0; seed < 24; seed++)
        {
            var rng = new Random(seed);
            int cm = seed % 3 == 0 ? rng.Next(129, 140) : rng.Next(0, 6);
            int dm = rng.Next(0, 6);
            bool afford = seed % 2 == 0;
            var asc = new AbilitySystemComponent();
            var mana = asc.Attributes.Add(new AttributeId(1), afford ? 1000 : 0);
            var costCalcs = Enumerable.Range(0, cm).Select(_ => new CountingCalc(-1)).ToArray();
            var cdCalcs = Enumerable.Range(0, dm).Select(_ => new CountingCalc(1)).ToArray();
            var durCalc = new CountingCalc(2f);
            var perCalc = new CountingCalc(0.5f);
            var cost = cm > 0 ? new GameplayEffectDefinition(EffectDurationPolicy.Instant,
                modifiers: costCalcs.Select(c => new EffectModifier(mana.Id, ModifierOperation.Add, EffectMagnitude.FromCalculation(c))).ToArray()) : null;
            var cd = new GameplayEffectDefinition(EffectDurationPolicy.Duration, duration: 9,
                modifiers: cdCalcs.Select(c => new EffectModifier(mana.Id, ModifierOperation.Add, EffectMagnitude.FromCalculation(c))).ToArray(),
                tags: new EffectTags(granted: new GameplayTagSet("Cooldown.Attack")),
                durationMagnitude: EffectMagnitude.FromCalculation(durCalc),
                periodMagnitude: EffectMagnitude.FromCalculation(perCalc));
            var spec = asc.GrantAbility(new GameplayAbilityDefinition(cost: cost, cooldown: cd));
            var r = asc.TryActivateAbility(spec);
            bool shouldPass = afford || cm == 0;
            Check(r.Succeeded == shouldPass, $"single pass seed={seed}");
            Check(costCalcs.All(c => c.Calls == 1), $"cost eval count seed={seed}");
            int wantCdCalls = shouldPass ? 1 : 0;
            Check(cdCalcs.All(c => c.Calls == wantCdCalls) && durCalc.Calls == wantCdCalls && perCalc.Calls == wantCdCalls, $"cd eval count seed={seed}");
        }
        Console.WriteLine("PASS SinglePassCostCooldownResolution (#13, 24 seeds incl. >128 pool)");
    }

    private static void PaymentGatesWithCooldownsAndEffectTags()
    {
        var manaId = new AttributeId(1);
        for (int seed = 0; seed < 128; seed++)
        {
            var rng = new Random(seed);
            var asc = new AbilitySystemComponent();
            var mana = asc.Attributes.Add(manaId, 20);
            var costDef = new GameplayEffectDefinition(EffectDurationPolicy.Instant,
                modifiers: new[] { new EffectModifier(manaId, ModifierOperation.Add, EffectMagnitude.Fixed(-5)) },
                tags: new EffectTags(applicationBlocked: new GameplayTagSet("Debuff.Poison")));
            var cdDef = new GameplayEffectDefinition(EffectDurationPolicy.Duration, 2f,
                tags: new EffectTags(granted: new GameplayTagSet("Cooldown.Attack"), applicationBlocked: new GameplayTagSet("DebuffSlow")));
            var a = asc.GrantAbility(new GameplayAbilityDefinition(cost: costDef, cooldown: cdDef));
            var b = asc.GrantAbility(new GameplayAbilityDefinition(cooldown: cdDef));
            for (int step = 0; step < 32; step++)
            {
                bool poison = asc.OwnedTags.HasTag("Debuff.Poison");
                bool slow = asc.OwnedTags.HasTag("DebuffSlow");
                bool onCd = asc.OwnedTags.HasTag("Cooldown.Attack");
                float before = mana.BaseValue;
                switch (rng.Next(6))
                {
                    case 0:
                        if (!poison) asc.OwnedTags.AddTag("Debuff.Poison"); else asc.OwnedTags.RemoveTag("Debuff.Poison");
                        break;
                    case 1:
                        if (!slow) asc.OwnedTags.AddTag("DebuffSlow"); else asc.OwnedTags.RemoveTag("DebuffSlow");
                        break;
                    case 2:
                        if (!a.IsActive)
                        {
                            var want = onCd ? AbilityActivationResult.OnCooldown : (poison || slow) ? AbilityActivationResult.Blocked
                                : before < 5 ? AbilityActivationResult.CannotAfford : AbilityActivationResult.Activated;
                            Check(asc.CheckActivation(a).Result == want, $"chkA seed={seed} step={step}");
                            Check(asc.TryActivateAbility(a, autoCommit: false).Result == want, $"actA seed={seed} step={step}");
                            Check(mana.BaseValue == before, "manual activation free");
                        }
                        break;
                    case 3:
                        if (a.IsActive && !a.IsCommitted)
                        {
                            var want = onCd ? AbilityActivationResult.OnCooldown : (poison || slow) ? AbilityActivationResult.Blocked
                                : before < 5 ? AbilityActivationResult.CannotAfford : AbilityActivationResult.Activated;
                            Check(asc.CheckCommit(a).Result == want, $"chkCommit seed={seed} step={step}");
                            Check(asc.CommitAbility(a, a.ActivationVersion).Result == want, $"commit seed={seed} step={step}");
                            Check(mana.BaseValue == (want == AbilityActivationResult.Activated ? before - 5 : before), "charge exact");
                        }
                        break;
                    case 4:
                        asc.TryActivateAbility(b); asc.EndAbility(b); break;
                    case 5:
                        asc.EndAbility(a); asc.Tick(2f); mana.BaseValue = rng.Next(0, 15); break;
                }
            }
        }
        Console.WriteLine("PASS PaymentGatesWithCooldownsAndEffectTags (#14, 128 seeds x 32 steps)");
    }

    private static void ExhaustiveCommitCallbackReentry()
    {
        // stage: 0=Tag0, 1=OnActivated, 2=CostMod, 3=CooldownCue, 4=OnCommitted
        // action: 0=reentrantCommit, 1=endSelf, 2=removeSelf, 3=clearAsc, 4=endAndReactivate
        for (int stage = 0; stage < 5; stage++)
        for (int action = 0; action < 5; action++)
        foreach (bool auto in new[] { false, true })
        {
            var router = new GameplayCueRouter();
            var asc = new AbilitySystemComponent(cueRouter: router);
            var mana = asc.Attributes.Add(new AttributeId(1), 100);
            asc.OwnedTags.AddTag("Buff.Rage"); // external baseline count 1
            var cost = new GameplayEffectDefinition(EffectDurationPolicy.Instant,
                modifiers: new[] { new EffectModifier(mana.Id, ModifierOperation.Add, EffectMagnitude.Fixed(-10)) });
            var cd = new GameplayEffectDefinition(EffectDurationPolicy.Duration, 5f,
                tags: new EffectTags(granted: new GameplayTagSet("Cooldown.Attack")),
                cueTags: new GameplayTagSet("Cue.Hit.Fire"));
            var spec = asc.GrantAbility(new GameplayAbilityDefinition(
                activationOwnedTags: new GameplayTagSet("Buff.Rage", "Ability.Attack.Melee"),
                cost: cost, cooldown: cd));
            bool triggered = false;
            int committedEvents = 0;
            void Inject()
            {
                if (triggered) return;
                triggered = true;
                if (action == 0) asc.CommitAbility(spec, spec.ActivationVersion);
                else if (action == 1) asc.EndAbility(spec);
                else if (action == 2) asc.RemoveAbility(spec);
                else if (action == 3) asc.Clear();
                else if (action == 4) { asc.EndAbility(spec); asc.TryActivateAbility(spec, autoCommit: false); }
            }
            if (stage == 0) asc.OwnedTags.RegisterTagEventCallback("Buff.Rage", GameplayTagEventType.AnyCountChange, (_, c) => { if (c == 2) Inject(); });
            if (stage == 1) asc.OnAbilityActivated += _ => Inject();
            if (stage == 2) mana.OnCurrentValueChanged += (_, _, _) => Inject();
            if (stage == 3) router.Register("Cue.Hit.Fire", p => { if (p.Event == GameplayCueEvent.OnActive) Inject(); });
            asc.OnAbilityCommitted += _ => { committedEvents++; if (stage == 4) Inject(); };

            AbilityActivationCheck res;
            if (auto) res = asc.TryActivateAbility(spec);
            else
            {
                var aRes = asc.TryActivateAbility(spec, autoCommit: false);
                res = aRes.Succeeded ? asc.CommitAbility(spec, spec.ActivationVersion) : aRes;
            }
            Check(mana.BaseValue >= 90, $"paid at most once s={stage} a={action} auto={auto}");
            if (action == 0) Check(res.Succeeded, $"reentrant commit ok s={stage} auto={auto}");
            else if (action == 3) Check(!res.Succeeded && asc.Effects.Count == 0 && asc.OwnedTags.IsEmpty, $"clear clean s={stage} auto={auto}");
            else Check(!res.Succeeded, $"interrupted must return Inactive s={stage} a={action} auto={auto}");
            if (action == 1 || action == 2)
                Check(asc.OwnedTags.GetExplicitTagCount("Buff.Rage") == 1 && !asc.OwnedTags.HasTag("Ability.Attack.Melee"),
                    $"tags balanced s={stage} a={action} auto={auto}");
            if (action != 0 && stage < 4) Check(committedEvents == 0, $"suppressed commit event s={stage} a={action}");
        }
        Console.WriteLine("PASS ExhaustiveCommitCallbackReentry (#15, 50 stage x action x mode cases)");
    }

    private static void EffectRemovalAtEveryPublicationStep()
    {
        for (int removeAt = 0; removeAt < 8; removeAt++)
        {
            var router = new GameplayCueRouter();
            var asc = new AbilitySystemComponent(cueRouter: router);
            var a0 = asc.Attributes.Add(new AttributeId(1), 10);
            var a1 = asc.Attributes.Add(new AttributeId(2), 20);
            asc.OwnedTags.AddTag("Buff.Rage");
            int childApplied = 0, periodicRuns = 0;
            var child = new GameplayEffectDefinition(EffectDurationPolicy.Instant,
                modifiers: new[] { new EffectModifier(a0.Id, ModifierOperation.Add, EffectMagnitude.Fixed(0)) });
            var effect = new GameplayEffectDefinition(EffectDurationPolicy.Infinite,
                period: removeAt == 7 ? 1f : 0f,
                executePeriodicOnApplication: removeAt == 7,
                modifiers: new[]
                {
                    new EffectModifier(a0.Id, ModifierOperation.Add, EffectMagnitude.Fixed(5)),
                    new EffectModifier(a1.Id, ModifierOperation.Add, EffectMagnitude.Fixed(6)),
                },
                tags: new EffectTags(granted: new GameplayTagSet("Buff.Rage", "Debuff.Poison")),
                cueTags: new GameplayTagSet("Cue.Hit.Fire"),
                conditionalEffects: new[] { new ConditionalEffect(child, EffectTrigger.Applied) });
            void Kill() => asc.Effects.Remove(asc.Effects.Find(effect));
            if (removeAt == 0) a0.OnCurrentValueChanged += (_, _, cur) => { if (cur == 15) Kill(); };
            if (removeAt == 1) a1.OnCurrentValueChanged += (_, _, cur) => { if (cur == 26) Kill(); };
            if (removeAt == 2) asc.OwnedTags.RegisterTagEventCallback("Buff.Rage", GameplayTagEventType.AnyCountChange, (_, c) => { if (c == 2) Kill(); });
            if (removeAt == 3) asc.OwnedTags.RegisterTagEventCallback("Debuff.Poison", GameplayTagEventType.NewOrRemoved, (_, c) => { if (c == 1) Kill(); });
            if (removeAt == 4) asc.Effects.OnEffectAdded += _ => Kill();
            if (removeAt == 5) router.Register("Cue.Hit.Fire", p => { if (p.Event == GameplayCueEvent.OnActive) Kill(); });
            if (removeAt == 6) asc.Effects.OnEffectAdded += _ => asc.Effects.Clear();
            if (removeAt == 7)
            {
                router.Register("Cue.Hit.Fire", p =>
                {
                    if (p.Event == GameplayCueEvent.OnActive) Kill();
                    if (p.Event == GameplayCueEvent.Executed) periodicRuns++;
                });
            }
            asc.Effects.Apply(new GameplayEffectSpec(effect));
            Check(asc.Effects.Count == 0 && a0.CurrentValue == 10 && a1.CurrentValue == 20 && periodicRuns == 0 && childApplied == 0,
                $"pub step={removeAt}");
            Check(asc.OwnedTags.GetExplicitTagCount("Buff.Rage") == 1 && !asc.OwnedTags.HasTag("Debuff.Poison"), $"pub tags step={removeAt}");
        }
        Console.WriteLine("PASS EffectRemovalAtEveryPublicationStep (#16, 8 publication stages)");
    }

    private static void ReplacementNeverSelfRemoves()
    {
        var rng = new Random(117);
        var asc = new AbilitySystemComponent();
        var live = new List<(ActiveGameplayEffectHandle h, GameplayTagSet granted)>();
        for (int step = 0; step < 120; step++)
        {
            var g = new GameplayTagSet(AllTags[rng.Next(AllTags.Length)]);
            var r = rng.Next(2) == 0 ? default : new GameplayTagSet(AllTags[rng.Next(AllTags.Length)]);
            bool instant = rng.Next(4) == 0;
            var def = new GameplayEffectDefinition(instant ? EffectDurationPolicy.Instant : EffectDurationPolicy.Infinite,
                tags: new EffectTags(granted: g, removeEffectsWith: r));
            asc.Effects.Apply(new GameplayEffectSpec(def), out var h);
            if (!r.IsEmpty) live.RemoveAll(x => x.granted.HasAnyMatching(r));
            if (!instant) live.Add((h, g));
            Check(asc.Effects.Count == live.Count, $"replace count step={step}");
            foreach (var item in live) Check(asc.Effects.TryGetInfo(item.h, out _), $"replace survivor step={step}");
        }
        Console.WriteLine("PASS ReplacementNeverSelfRemoves (#17, 120 steps)");
    }

    private static void IndexerSkipsPendingRemoveDuringCallbacks()
    {
        var rng = new Random(118);
        var asc = new AbilitySystemComponent();
        var def = new GameplayEffectDefinition(EffectDurationPolicy.Infinite);
        var handles = new List<ActiveGameplayEffectHandle>();
        var liveSet = new HashSet<ActiveGameplayEffectHandle>();
        asc.Effects.OnEffectRemoved += info =>
        {
            liveSet.Remove(info.Handle);
            Check(asc.Effects.Count == liveSet.Count, "count in callback");
            var seen = new HashSet<ActiveGameplayEffectHandle>();
            for (int i = 0; i < asc.Effects.Count; i++) seen.Add(asc.Effects[i].Handle);
            Check(seen.SetEquals(liveSet), "indexer matches live set during PendingRemove");
            ExpectThrows<ArgumentOutOfRangeException>(() => _ = asc.Effects[asc.Effects.Count], "indexer OOB");
        };
        for (int i = 0; i < 12; i++) { asc.Effects.Apply(new GameplayEffectSpec(def), out var h); handles.Add(h); liveSet.Add(h); }
        while (handles.Count > 0)
        {
            int idx = rng.Next(handles.Count);
            var h = handles[idx]; handles.RemoveAt(idx);
            asc.Effects.Remove(h);
        }
        Console.WriteLine("PASS IndexerSkipsPendingRemoveDuringCallbacks (#18)");
    }

    private static void InstantDivisionNoEpsilonAndZeroThrow()
    {
        float[] divisors = { 1e-12f, 1e-7f, -1e-6f, 0.5f, 2f, 0f };
        var id = new AttributeId(1);
        foreach (float baseVal in new[] { 1f, -3f, 0f })
        foreach (float div in divisors)
        {
            var asc = new AbilitySystemComponent();
            var attr = asc.Attributes.Add(id, baseVal);
            var eff = new GameplayEffectDefinition(EffectDurationPolicy.Instant,
                modifiers: new[] { new EffectModifier(id, ModifierOperation.Divide, EffectMagnitude.Fixed(div)) });
            float expected = baseVal / div;
            if (float.IsFinite(expected)) { asc.ApplyEffectToSelf(eff); Check(attr.BaseValue == expected, $"div {baseVal}/{div}"); }
            else { ExpectThrows<InvalidOperationException>(() => asc.ApplyEffectToSelf(eff), $"non-finite {baseVal}/{div}"); Check(attr.BaseValue == baseVal, "unchanged"); }
        }
        Console.WriteLine("PASS InstantDivisionNoEpsilonAndZeroThrow (#19, 18 combos)");
    }

    private static void AttributeRollbackReentrancyAndMaskedDivide()
    {
        // Counterexample 1: reentrant BaseValue edit inside OnBaseValueChanged must NOT be overwritten by stale outer nextCurrent.
        foreach (bool withMod in new[] { false, true })
        {
            var a = new GameplayAttribute(new AttributeId(1), 10f);
            if (withMod) a.AddModifier(ModifierOperation.Add, 5f, new object());
            var events = new List<(float prev, float cur)>();
            bool reentered = false;
            a.OnBaseValueChanged += (_, _, _) => { if (!reentered) { reentered = true; a.BaseValue = 50f; } };
            a.OnCurrentValueChanged += (_, p, c) => events.Add((p, c));
            a.BaseValue = 20f;
            float want = withMod ? 55f : 50f;
            Check(a.BaseValue == 50f && a.CurrentValue == want, $"reentrant BaseValue withMod={withMod}: cur={a.CurrentValue}");
            Check(events.Count > 0 && events[events.Count - 1].cur == want, $"last event matches final value withMod={withMod}");
        }

        // Counterexample 2: SetSourceStackCount atomic rollback on Divide(0.5) stacked to 2 (divisor = 0) across multiple attributes.
        {
            var asc = new AbilitySystemComponent();
            var a0 = asc.Attributes.Add(new AttributeId(1), 100f);
            var a1 = asc.Attributes.Add(new AttributeId(2), 100f);
            int a0Events = 0;
            a0.OnCurrentValueChanged += (_, _, _) => a0Events++;
            var badStack = new GameplayEffectDefinition(EffectDurationPolicy.Infinite,
                stacking: new EffectStackingRule(EffectStacking.AggregateByTarget, limit: 4),
                modifiers: new[]
                {
                    new EffectModifier(a0.Id, ModifierOperation.Add, EffectMagnitude.Fixed(10f)),
                    new EffectModifier(a1.Id, ModifierOperation.Divide, EffectMagnitude.Fixed(0.5f)),
                });
            asc.Effects.Apply(new GameplayEffectSpec(badStack), out var h);
            Check(a0.CurrentValue == 110f && a1.CurrentValue == 200f && a0Events == 1, "stack 1 ok");
            ExpectThrows<InvalidOperationException>(() => asc.Effects.Apply(new GameplayEffectSpec(badStack)), "stack 2 div0 throws");
            Check(asc.Effects.TryGetInfo(h, out var info) && info.StackCount == 1, "effect stack rolled back to 1");
            Check(a0.CurrentValue == 110f && a1.CurrentValue == 200f && a0Events == 1, "no partial attr0 mutation or event");
            asc.Effects.Remove(h);
            Check(a0.CurrentValue == 100f && a1.CurrentValue == 100f, "clean removal after failed stack");
        }

        // Counterexample 3: Override cannot mask Divide(0) to poison later Override removal.
        {
            var a = new GameplayAttribute(new AttributeId(1), 10f);
            var ov = new object();
            a.AddModifier(ModifierOperation.Override, 42f, ov);
            ExpectThrows<InvalidOperationException>(() => a.AddModifier(ModifierOperation.Divide, 0f, new object()), "masked div0 rejected");
            a.RemoveModifiersFromSource(ov);
            Check(a.CurrentValue == 10f, "removing Override stays healthy");
        }

        // Seeded attribute oracle (#22)
        var rng = new Random(122);
        var attr = new GameplayAttribute(new AttributeId(9), 50f) { PreBaseValueChange = v => Math.Clamp(v, -1000f, 1000f) };
        var oracleMods = new List<(ModifierOperation op, float mag, object src, int sc)>();
        float oracleBase = 50f;
        var sources = Enumerable.Range(0, 4).Select(_ => new object()).ToArray();
        for (int step = 0; step < 200; step++)
        {
            int op = rng.Next(4);
            if (op == 0)
            {
                float v = rng.Next(8) == 0 ? float.NaN : rng.Next(-1500, 1500);
                if (!float.IsFinite(v)) ExpectThrows<InvalidOperationException>(() => attr.BaseValue = v, "nan base");
                else { attr.BaseValue = v; oracleBase = Math.Clamp(v, -1000f, 1000f); }
            }
            else if (op == 1)
            {
                var mop = (ModifierOperation)rng.Next(4);
                float mag = rng.Next(6) == 0 ? 0f : rng.Next(1, 5) * 0.5f;
                var src = sources[rng.Next(4)];
                oracleMods.Add((mop, mag, src, 1));
                bool ok = TryEval(oracleBase, oracleMods, out _);
                if (ok) attr.AddModifier(mop, mag, src);
                else { oracleMods.RemoveAt(oracleMods.Count - 1); ExpectThrows<InvalidOperationException>(() => attr.AddModifier(mop, mag, src), "bad mod"); }
            }
            else if (op == 2)
            {
                var src = sources[rng.Next(4)];
                int sc = rng.Next(1, 4);
                var copy = oracleMods.Select(m => ReferenceEquals(m.src, src) ? (m.op, m.mag, m.src, sc) : m).ToList();
                if (TryEval(oracleBase, copy, out _)) { oracleMods = copy; attr.SetSourceStackCount(src, sc); }
                else ExpectThrows<InvalidOperationException>(() => attr.SetSourceStackCount(src, sc), "bad stack");
            }
            else
            {
                var src = sources[rng.Next(4)];
                oracleMods.RemoveAll(m => ReferenceEquals(m.src, src));
                attr.RemoveModifiersFromSource(src);
            }
            Check(TryEval(oracleBase, oracleMods, out float wantCur) && Math.Abs(attr.CurrentValue - wantCur) < 1e-3f && attr.BaseValue == oracleBase,
                $"attr oracle step={step}: {attr.CurrentValue} vs {wantCur}");
        }
        Console.WriteLine("PASS AttributeRollbackReentrancyAndMaskedDivide (#22 + 3 counterexamples, 200 steps)");
    }

    private static bool TryEval(float baseVal, List<(ModifierOperation op, float mag, object src, int sc)> mods, out float result)
    {
        float add = 0f, mul = 1f, div = 1f, over = 0f;
        bool hasOver = false;
        foreach (var m in mods)
        {
            if (m.op == ModifierOperation.Add) add += m.mag * m.sc;
            else if (m.op == ModifierOperation.Multiply) mul *= 1f + (m.mag - 1f) * m.sc;
            else if (m.op == ModifierOperation.Divide) div *= 1f + (m.mag - 1f) * m.sc;
            else { hasOver = true; over = m.mag; }
        }
        float underlying = (baseVal + add) * mul / div;
        result = hasOver ? over : underlying;
        return float.IsFinite(result) && float.IsFinite(underlying);
    }

    private static void MultiModifierNetCostPermutationInvariance()
    {
        var rng = new Random(123);
        for (int seed = 0; seed < 128; seed++)
        {
            var asc = new AbilitySystemComponent();
            var balances = new int[3];
            for (int a = 0; a < 3; a++) asc.Attributes.Add(new AttributeId(a), balances[a] = rng.Next(0, 20));
            int n = rng.Next(1, 12);
            var mods = new EffectModifier[n];
            var net = new int[3];
            for (int i = 0; i < n; i++)
            {
                int a = rng.Next(3);
                int delta = rng.Next(-15, 12);
                mods[i] = new EffectModifier(new AttributeId(a), ModifierOperation.Add, EffectMagnitude.Fixed(delta));
                net[a] += delta;
            }
            bool wantOk = balances[0] + net[0] >= 0 && balances[1] + net[1] >= 0 && balances[2] + net[2] >= 0;
            for (int perm = 0; perm < 4; perm++)
            {
                var shuffled = mods.OrderBy(_ => rng.Next()).ToArray();
                var spec = asc.GrantAbility(new GameplayAbilityDefinition(cost: new GameplayEffectDefinition(EffectDurationPolicy.Instant, modifiers: shuffled)));
                var chk = asc.CheckActivation(spec);
                Check(chk.Succeeded == wantOk, $"net cost seed={seed} perm={perm}");
                if (!wantOk) Check(chk.Result == AbilityActivationResult.CannotAfford && chk.Amount == -(balances[chk.Attribute.Value] + net[chk.Attribute.Value]), "exact deficit");
            }
        }
        Console.WriteLine("PASS MultiModifierNetCostPermutationInvariance (#23, 128 x 4 perms)");
    }

    private static void StackingPoliciesAndTimerMutationsMatrix()
    {
        var hpId = new AttributeId(1);
        var atkId = new AttributeId(2);
        var modes = new[] { EffectStacking.AggregateByTarget, EffectStacking.AggregateBySource };
        var dPols = new[] { StackDurationRefreshPolicy.RefreshOnApply, StackDurationRefreshPolicy.NeverRefresh };
        var pPols = new[] { StackPeriodResetPolicy.KeepProgress, StackPeriodResetPolicy.ResetOnApply };
        var oPols = new[] { StackOverflowPolicy.Deny, StackOverflowPolicy.RemoveExisting };
        int combos = 0;
        foreach (var mode in modes)
        foreach (var dp in dPols)
        foreach (var pp in pPols)
        foreach (var op in oPols)
        {
            combos++;
            var rng = new Random(200 + combos);
            var asc = new AbilitySystemComponent();
            var hp = asc.Attributes.Add(hpId, 10000);
            var atk = asc.Attributes.Add(atkId, 10);
            int limit = 3;
            int durQ = 8, perQ = 4; // quarter-seconds: 2.0s duration, 1.0s period
            var dot = new GameplayEffectDefinition(EffectDurationPolicy.Duration, durQ / 4f, period: perQ / 4f,
                modifiers: new[] { new EffectModifier(hpId, ModifierOperation.Add, EffectMagnitude.Fixed(-1)) },
                tags: new EffectTags(granted: new GameplayTagSet("Debuff.Poison")),
                stacking: new EffectStackingRule(mode, limit, op, dp, pp));
            var buff = new GameplayEffectDefinition(EffectDurationPolicy.Duration, durQ / 4f,
                modifiers: new[] { new EffectModifier(atkId, ModifierOperation.Add, EffectMagnitude.Fixed(2)) },
                stacking: new EffectStackingRule(mode, limit, op, dp, pp));

            bool alive = false;
            int stacks = 0, elapsed = 0, remDur = durQ, pTimer = 0, totalDmg = 0;
            ActiveGameplayEffectHandle h = default;
            for (int step = 0; step < 32; step++)
            {
                int act = rng.Next(4);
                if (act == 0)
                {
                    var r = asc.Effects.Apply(new GameplayEffectSpec(dot, source: "s1"), out var got);
                    if (!alive) { Check(r == EffectApplicationResult.Applied, "applied"); alive = true; stacks = 1; elapsed = 0; remDur = durQ; pTimer = 0; h = got; }
                    else if (stacks >= limit)
                    {
                        if (op == StackOverflowPolicy.RemoveExisting) { Check(r == EffectApplicationResult.Overflowed && !got.IsValid, "overflowed"); alive = false; stacks = 0; }
                        else
                        {
                            Check(r == EffectApplicationResult.Refreshed, "refreshed");
                            if (dp == StackDurationRefreshPolicy.RefreshOnApply) elapsed = 0;
                            if (pp == StackPeriodResetPolicy.ResetOnApply) pTimer = 0;
                        }
                    }
                    else
                    {
                        Check(r == EffectApplicationResult.Stacked, "stacked");
                        stacks++;
                        if (dp == StackDurationRefreshPolicy.RefreshOnApply) elapsed = 0;
                        if (pp == StackPeriodResetPolicy.ResetOnApply) pTimer = 0;
                    }
                }
                else if (act == 1 && alive)
                {
                    int rm = rng.Next(1, 4);
                    asc.Effects.RemoveStacks(h, rm);
                    if (rm >= stacks) { alive = false; stacks = 0; } else stacks -= rm;
                }
                else if (act == 2 && alive)
                {
                    int delta = rng.Next(-6, 6);
                    asc.Effects.ModifyRemainingTime(h, delta / 4f);
                    int next = (remDur - elapsed) + delta;
                    if (next <= 0) { alive = false; stacks = 0; }
                    else if (next > remDur) { remDur = next; elapsed = 0; }
                    else elapsed = remDur - next;
                }
                else
                {
                    int dt = rng.Next(1, 6);
                    asc.Tick(dt / 4f);
                    if (alive)
                    {
                        int stepDt = Math.Min(dt, Math.Max(0, remDur - elapsed));
                        elapsed += stepDt; pTimer += stepDt;
                        while (pTimer >= perQ) { pTimer -= perQ; totalDmg += stacks; }
                        if (elapsed >= remDur) { alive = false; stacks = 0; }
                    }
                }
                Check(asc.Effects.Count == (alive ? 1 : 0) && hp.BaseValue == 10000 - totalDmg, $"stack matrix c={combos} step={step}");
            }
            // Quick ongoing modifier stack check
            asc.Effects.Clear();
            asc.Effects.Apply(new GameplayEffectSpec(buff, source: "a"));
            asc.Effects.Apply(new GameplayEffectSpec(buff, source: "b"));
            Check(atk.CurrentValue == 14f, "both sources add +2");
            Check(asc.Effects.Count == (mode == EffectStacking.AggregateByTarget ? 1 : 2), "mode grouping");
        }
        Console.WriteLine("PASS StackingPoliciesAndTimerMutationsMatrix (#24, all 16 policy combos x 32 steps)");
    }

    private static void OngoingRequiredAndBlockedMaintenance()
    {
        var rng = new Random(125);
        var hpId = new AttributeId(1);
        for (int seed = 0; seed < 64; seed++)
        {
            var asc = new AbilitySystemComponent();
            var hp = asc.Attributes.Add(hpId, 100);
            var req = rng.Next(2) == 0 ? default : new GameplayTagSet(AllTags[rng.Next(6)]);
            var blk = rng.Next(2) == 0 ? default : new GameplayTagSet(AllTags[rng.Next(6)]);
            var eff = new GameplayEffectDefinition(EffectDurationPolicy.Infinite, period: 0.5f,
                modifiers: new[] { new EffectModifier(hpId, ModifierOperation.Add, EffectMagnitude.Fixed(-1)) },
                tags: new EffectTags(granted: new GameplayTagSet("Cue.Hit.Fire"), ongoingRequired: req, ongoingBlocked: blk));
            asc.ApplyEffectToSelf(eff);
            for (int t = 0; t < 3; t++) if (rng.Next(2) == 0) asc.OwnedTags.AddTag(AllTags[rng.Next(6)]);
            bool keep = eff.OngoingRequirements.Matches(asc.OwnedTags);
            asc.Tick(0.5f);
            Check(asc.Effects.Count == (keep ? 1 : 0) && asc.OwnedTags.HasTag("Cue.Hit.Fire") == keep && hp.BaseValue == (keep ? 99 : 100),
                $"ongoing seed={seed}");
        }
        Console.WriteLine("PASS OngoingRequiredAndBlockedMaintenance (#25, 64 seeds)");
    }

    private static void SharedCooldownLongestAndHotReload()
    {
        var rng = new Random(126);
        for (int seed = 0; seed < 48; seed++)
        {
            var asc = new AbilitySystemComponent();
            var cdA = new GameplayEffectDefinition(EffectDurationPolicy.Duration, rng.Next(2, 10) / 2f,
                tags: new EffectTags(granted: new GameplayTagSet("Cooldown.Attack")));
            var cdB = new GameplayEffectDefinition(EffectDurationPolicy.Duration, rng.Next(2, 10) / 2f,
                tags: new EffectTags(granted: new GameplayTagSet("Cooldown.Attack")));
            var sA = asc.GrantAbility(new GameplayAbilityDefinition(cooldown: cdA));
            var sB = asc.GrantAbility(new GameplayAbilityDefinition(cooldown: cdB));
            asc.TryActivateAbility(sA); asc.EndAbility(sA);
            asc.ApplyEffectToSelf(cdB); // apply second cooldown with possibly equal remaining, different duration
            float wantRem = Math.Max(cdA.Duration, cdB.Duration);
            float wantDur = cdA.Duration == cdB.Duration ? cdA.Duration : Math.Max(cdA.Duration, cdB.Duration);
            Check(sB.CooldownRemaining == wantRem && sB.CooldownDuration == wantDur, $"tie/longest seed={seed}");
            // Tie on remaining after ticking longer one down via ModifyRemainingTime
            if (cdA.Duration != cdB.Duration)
            {
                var longer = cdA.Duration > cdB.Duration ? cdA : cdB;
                var shorter = cdA.Duration > cdB.Duration ? cdB : cdA;
                asc.Effects.ModifyRemainingTime(asc.Effects.Find(longer), shorter.Duration - longer.Duration);
                Check(asc.Effects.TryGetLongestRemainingWithAnyTag(new GameplayTagSet("Cooldown"), out float r, out float d)
                    && Math.Abs(r - shorter.Duration) < 1e-4f && Math.Abs(d - longer.Duration) < 1e-4f,
                    $"duration tie-break seed={seed}");
            }
            asc.UpdateAbilityDefinition(sA, new GameplayAbilityDefinition());
            Check(sA.IsOnCooldown, "hot reload retains committed cd");
            asc.Tick(20f);
            Check(!sA.IsOnCooldown, "expired committed cd clears");
        }
        Console.WriteLine("PASS SharedCooldownLongestAndHotReload (#26, 48 seeds)");
    }

    private static void ClearPassLimitAndPostThrowRecovery()
    {
        var def = new GameplayEffectDefinition(EffectDurationPolicy.Infinite);
        for (int k = 0; k <= 36; k++)
        {
            var asc = new AbilitySystemComponent();
            int remaining = k;
            asc.Effects.OnEffectRemoved += _ => { if (remaining-- > 0) asc.ApplyEffectToSelf(def); };
            asc.ApplyEffectToSelf(def);
            if (k < 32) { asc.Effects.Clear(); Check(asc.Effects.Count == 0, $"clear k={k}"); }
            else
            {
                ExpectThrows<InvalidOperationException>(() => asc.Effects.Clear(), $"clear overflow k={k}");
                remaining = 0;
                asc.Effects.Clear();
                Check(asc.Effects.Count == 0, $"recovered after overflow k={k}");
            }
        }
        Console.WriteLine("PASS ClearPassLimitAndPostThrowRecovery (#27, k=0..36)");
    }

    private static void TargetScopedCueHierarchyReentry()
    {
        GameplayTag[] cueTags = { "Cue.Hit", "Cue.Hit.Fire", "Cue.HitSpeed" };
        var targets = new object[] { null, new object(), new object(), new object() };
        for (int seed = 0; seed < 64; seed++)
        {
            var rng = new Random(seed);
            var router = new GameplayCueRouter();
            var live = new List<(GameplayTag tag, object target, Action<GameplayCueParameters> fn, int id)>();
            var fired = new List<int>();
            for (int step = 0; step < 32; step++)
            {
                int op = rng.Next(4);
                if (op <= 1)
                {
                    var tag = cueTags[rng.Next(cueTags.Length)];
                    var tgt = targets[rng.Next(targets.Length)];
                    int id = step;
                    Action<GameplayCueParameters> fn = _ => fired.Add(id);
                    if (tgt == null) router.Register(tag, fn); else router.Register(tag, tgt, fn);
                    live.Add((tag, tgt, fn, id));
                }
                else if (op == 2 && live.Count > 0)
                {
                    int idx = rng.Next(live.Count);
                    var item = live[idx]; live.RemoveAt(idx);
                    bool ok = item.target == null ? router.Unregister(item.tag, item.fn) : router.Unregister(item.tag, item.target, item.fn);
                    Check(ok, "unregister");
                }
                else
                {
                    var tag = cueTags[rng.Next(cueTags.Length)];
                    var tgt = targets[rng.Next(targets.Length)];
                    fired.Clear();
                    router.Dispatch(new GameplayCueParameters(tag, GameplayCueEvent.Executed, tgt, null, 1));
                    var want = live.Where(x => (x.target == null || ReferenceEquals(x.target, tgt)) && (x.tag == tag || x.tag.IsParentOf(tag)))
                        .Select(x => x.id).OrderBy(x => x).ToArray();
                    Check(fired.OrderBy(x => x).SequenceEqual(want), $"cue dispatch seed={seed} step={step}");
                }
                Check(router.HandlerCount == live.Count, $"handler count seed={seed} step={step}");
            }
        }
        Console.WriteLine("PASS TargetScopedCueHierarchyReentry (#28, 64 seeds x 32 steps)");
    }

    private static void TagSetConstructorAndPredicateParity()
    {
        var rng = new Random(129);
        for (int i = 0; i < 128; i++)
        {
            int len = rng.Next(0, 6);
            var arr = Enumerable.Range(0, len).Select(_ => AllTags[rng.Next(AllTags.Length)]).ToArray();
            var a = new GameplayTagSet(arr);
            var b = new GameplayTagSet((IReadOnlyList<GameplayTag>)arr);
            var c = new GameplayTagSet((ReadOnlySpan<GameplayTag>)arr);
            Check(a.IsEmpty == (len == 0) && b.IsEmpty == (len == 0) && c.IsEmpty == (len == 0), "IsEmpty");
            var holder = new GameplayTagCountContainer();
            for (int t = 0; t < 3; t++) if (rng.Next(2) == 0) holder.AddTag(AllTags[rng.Next(AllTags.Length)]);
            bool any = arr.Any(holder.HasTag);
            bool all = arr.All(holder.HasTag);
            var q = AllTags[rng.Next(AllTags.Length)];
            bool match = arr.Any(t => q == t || q.IsParentOf(t));
            Check(a.HasAny(holder) == any && b.HasAny(holder) == any && c.HasAny(holder) == any, "HasAny");
            Check(a.HasAll(holder) == all && b.HasAll(holder) == all && c.HasAll(holder) == all, "HasAll");
            Check(a.MatchesTag(q) == match && b.MatchesTag(q) == match && c.MatchesTag(q) == match, "MatchesTag");
        }
        Console.WriteLine("PASS TagSetConstructorAndPredicateParity (#29, 128 trials)");
    }

    private static void AttributeSetFastVsFallbackParity()
    {
        var rng = new Random(130);
        int[] edgeIds = { int.MinValue, -500, -1, 0, 1, 63, 127, 128, 129, 500, int.MaxValue };
        var set = new AttributeSet();
        var model = new Dictionary<int, float>();
        foreach (int id in edgeIds.Concat(Enumerable.Range(0, 60).Select(_ => rng.Next(-200, 300))))
        {
            if (model.ContainsKey(id)) continue;
            float val = rng.Next(-100, 100);
            set.Add(new AttributeId(id), val);
            model[id] = val;
        }
        for (int step = 0; step < 200; step++)
        {
            int id = step < edgeIds.Length ? edgeIds[step] : rng.Next(-250, 350);
            bool has = model.TryGetValue(id, out float val);
            Check(set.TryGet(new AttributeId(id), out var attr) == has, $"TryGet {id}");
            Check(set.GetBase(new AttributeId(id), -999f) == (has ? val : -999f), $"GetBase {id}");
            if (has) { float nv = rng.Next(-50, 50); Check(set.SetBase(new AttributeId(id), nv), "SetBase"); model[id] = nv; }
            else Check(!set.SetBase(new AttributeId(id), 1f), "SetBase missing");
        }
        var snap = set.CaptureValues();
        Check(snap.Count == model.Count && model.All(p => snap[new AttributeId(p.Key)] == p.Value), "CaptureValues parity");
        Console.WriteLine("PASS AttributeSetFastVsFallbackParity (#30, 200 checks)");
    }

    private sealed class ModelEffect
    {
        public ActiveGameplayEffectHandle Handle;
        public GameplayEffectDefinition Def;
        public object Source;
        public int Stacks;
        public float Remaining, Duration;
    }

    private static void LargeIndexedEffectContainerMatchesNaiveModel()
    {
        for (int seed = 0; seed < 16; seed++)
        {
            var rng = new Random(500 + seed);
            var asc = new AbilitySystemComponent();
            var sources = new object[] { "s0", "s1", new AbilitySystemComponent() };
            var defs = Enumerable.Range(0, 12).Select(i => new GameplayEffectDefinition(
                i % 3 == 0 ? EffectDurationPolicy.Infinite : EffectDurationPolicy.Duration,
                duration: i % 3 == 0 ? 0f : (rng.Next(2, 16) / 4f),
                tags: new EffectTags(granted: i % 4 == 0
                    ? new GameplayTagSet(AllTags[rng.Next(AllTags.Length)], AllTags[rng.Next(AllTags.Length)])
                    : new GameplayTagSet(AllTags[rng.Next(AllTags.Length)])),
                stacking: new EffectStackingRule((EffectStacking)(i % 3), limit: i % 3 == 0 ? 0 : 4))).ToArray();
            var model = new List<ModelEffect>();
            for (int step = 0; step < 120; step++)
            {
                int op = step < 30 ? 0 : rng.Next(7); // force > IndexThreshold (16) quickly
                if (op <= 1)
                {
                    var d = defs[rng.Next(defs.Length)];
                    var rawSrc = sources[rng.Next(sources.Length)];
                    var normSrc = rawSrc is AbilitySystemComponent u ? (object)u.SourceIdentity : rawSrc;
                    var existing = d.Stacking.Mode == EffectStacking.None ? null : model.FirstOrDefault(m =>
                        ReferenceEquals(m.Def, d) && (d.Stacking.Mode == EffectStacking.AggregateByTarget || ReferenceEquals(m.Source, normSrc)));
                    asc.Effects.Apply(new GameplayEffectSpec(d, source: rawSrc), out var h);
                    if (existing != null)
                    {
                        if (existing.Stacks < d.Stacking.Limit) existing.Stacks++;
                        if (d.DurationPolicy == EffectDurationPolicy.Duration) existing.Remaining = existing.Duration;
                    }
                    else model.Add(new ModelEffect { Handle = h, Def = d, Source = normSrc, Stacks = 1, Remaining = d.Duration, Duration = d.Duration });
                }
                else if (op == 2 && model.Count > 0)
                {
                    int idx = rng.Next(model.Count);
                    Check(asc.Effects.Remove(model[idx].Handle), "remove by handle");
                    model.RemoveAt(idx);
                }
                else if (op == 3)
                {
                    var q = new GameplayTagSet(AllTags[rng.Next(AllTags.Length)], AllTags[rng.Next(AllTags.Length)]);
                    int removed = asc.Effects.RemoveEffectsWithAnyTag(q);
                    int want = model.RemoveAll(m => m.Def.Tags.Granted.HasAnyMatching(q));
                    Check(removed == want, $"remove by tag seed={seed} step={step}: {removed} vs {want}");
                }
                else if (op == 4)
                {
                    var q = new GameplayTagSet(AllTags[rng.Next(AllTags.Length)], AllTags[rng.Next(AllTags.Length)]);
                    float delta = rng.Next(-4, 5) / 4f;
                    int mod = asc.Effects.ModifyRemainingTimeWithAnyTag(q, delta);
                    int want = 0;
                    for (int i = model.Count - 1; i >= 0; i--)
                    {
                        var m = model[i];
                        if (m.Def.DurationPolicy != EffectDurationPolicy.Duration || !m.Def.Tags.Granted.HasAnyMatching(q)) continue;
                        want++;
                        float next = m.Remaining + delta;
                        if (next <= 0f) model.RemoveAt(i);
                        else { m.Remaining = next; if (next > m.Duration) m.Duration = next; }
                    }
                    Check(mod == want, $"modify rem tag seed={seed} step={step}: {mod} vs {want}");
                }
                else if (op == 5)
                {
                    var rawSrc = sources[rng.Next(sources.Length)];
                    var normSrc = rawSrc is AbilitySystemComponent u ? (object)u.SourceIdentity : rawSrc;
                    int rm = asc.Effects.RemoveEffectsFrom(rawSrc);
                    int want = model.RemoveAll(m => ReferenceEquals(m.Source, normSrc));
                    Check(rm == want, $"RemoveEffectsFrom seed={seed} step={step}");
                }
                else
                {
                    float dt = rng.Next(1, 5) / 4f;
                    asc.Tick(dt);
                    for (int i = model.Count - 1; i >= 0; i--)
                    {
                        if (model[i].Def.DurationPolicy != EffectDurationPolicy.Duration) continue;
                        model[i].Remaining -= dt;
                        if (model[i].Remaining <= 0f) model.RemoveAt(i);
                    }
                }
                Check(asc.Effects.Count == model.Count, $"indexed count seed={seed} step={step}");
                foreach (var m in model)
                {
                    Check(asc.Effects.TryGetInfo(m.Handle, out var info) && info.StackCount == m.Stacks, $"info seed={seed} step={step}");
                    if (m.Def.DurationPolicy == EffectDurationPolicy.Duration)
                        Check(Math.Abs(info.RemainingTime - m.Remaining) < 1e-4f && Math.Abs(info.Duration - m.Duration) < 1e-4f, $"rem seed={seed} step={step}");
                }
            }
        }
        Console.WriteLine("PASS LargeIndexedEffectContainerMatchesNaiveModel (16 seeds x 120 ops, >16 indexed + RemoveEffectsFrom)");
    }

    private static void MultiTaskAbilityDllReentrantCancel()
    {
        for (int seed = 0; seed < 64; seed++)
        {
            var rng = new Random(700 + seed);
            var asc = new AbilitySystemComponent();
            var scene = new GameplayTaskHost();
            var specs = Enumerable.Range(0, 4).Select(_ => asc.GrantAbility(new GameplayAbilityDefinition())).ToArray();
            foreach (var s in specs) asc.TryActivateAbility(s);
            var tasks = new List<ProbeTask>();
            for (int i = 0; i < 16; i++)
            {
                var s = specs[rng.Next(specs.Length)];
                var t = new ProbeTask();
                tasks.Add(t);
                asc.StartTask(s, t);
            }
            // Inject reentrant callbacks on End: move a peer to scene or reactivate cancelled spec with a new task.
            int pick = rng.Next(tasks.Count);
            var targetSpec = tasks[pick].Ability;
            var peer = tasks.FirstOrDefault(x => x != tasks[pick] && x.Ability == targetSpec);
            tasks[pick].EndCb = _ =>
            {
                if (peer != null && !peer.IsActive) scene.Start(null, peer);
                if (rng.Next(2) == 0 && !targetSpec.IsActive)
                {
                    asc.TryActivateAbility(targetSpec);
                    asc.StartTask(targetSpec, new ProbeTask());
                }
            };
            int oldVer = targetSpec.ActivationVersion;
            asc.CancelAbility(targetSpec);
            foreach (var t in tasks)
                if (t.Ability == targetSpec && t.ActivationVersion == oldVer) Check(!t.IsActive, $"stale task alive seed={seed}");
            // Verify DLL integrity across all specs
            foreach (var s in specs)
            {
                int n = 0; GameplayAbilityTask prev = null;
                for (var c = s.TaskHead; c != null; prev = c, c = c.NextInAbility) { Check(c.PrevInAbility == prev, "dll prev"); n++; Check(n <= 32, "dll cycle"); }
                Check(prev == s.TaskTail && n == s.RegisteredTasks, "dll tail/count");
            }
        }
        Console.WriteLine("PASS MultiTaskAbilityDllReentrantCancel (64 seeds)");
    }

    private static void NonFiniteTickAndModifyRemainingRejected()
    {
        var asc = new AbilitySystemComponent();
        var cd = new GameplayEffectDefinition(EffectDurationPolicy.Duration, 5f, tags: new EffectTags(granted: new GameplayTagSet("Cooldown.Attack")));
        asc.Effects.Apply(new GameplayEffectSpec(cd), out var h);
        foreach (float bad in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity, -0.01f })
            ExpectThrows<ArgumentOutOfRangeException>(() => asc.Tick(bad), $"Tick({bad})");
        foreach (float bad in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
        {
            ExpectThrows<ArgumentOutOfRangeException>(() => asc.Effects.ModifyRemainingTime(h, bad), $"Modify({bad})");
            ExpectThrows<ArgumentOutOfRangeException>(() => asc.Effects.ModifyRemainingTimeWithAnyTag(new GameplayTagSet("Cooldown"), bad), $"ModifyTag({bad})");
        }
        var huge = new GameplayEffectDefinition(EffectDurationPolicy.Duration, float.MaxValue * 0.75f);
        asc.Effects.Apply(new GameplayEffectSpec(huge), out var hh);
        ExpectThrows<ArgumentOutOfRangeException>(() => asc.Effects.ModifyRemainingTime(hh, float.MaxValue * 0.75f), "overflow to +Inf");
        asc.Effects.Remove(hh);
        Check(asc.Effects.TryGetInfo(h, out var info) && info.RemainingTime == 5f, "effect untouched");
        Console.WriteLine("PASS NonFiniteTickAndModifyRemainingRejected (NaN/Inf immortal-effect fix)");
    }

    private static void PartialMultiModApplyRollback()
    {
        var asc = new AbilitySystemComponent();
        var a0 = asc.Attributes.Add(new AttributeId(1), 50f);
        var a1 = asc.Attributes.Add(new AttributeId(2), 50f);
        int removedEvents = 0;
        asc.Effects.OnEffectRemoved += _ => removedEvents++;
        var broken = new GameplayEffectDefinition(EffectDurationPolicy.Infinite,
            modifiers: new[]
            {
                new EffectModifier(a0.Id, ModifierOperation.Add, EffectMagnitude.Fixed(25f)),
                new EffectModifier(a1.Id, ModifierOperation.Divide, EffectMagnitude.Fixed(0f)),
            },
            tags: new EffectTags(granted: new GameplayTagSet("Buff.Rage")));
        ExpectThrows<InvalidOperationException>(() => asc.ApplyEffectToSelf(broken), "broken mod 1 throws");
        Check(asc.Effects.Count == 0 && a0.CurrentValue == 50f && a1.CurrentValue == 50f && asc.OwnedTags.IsEmpty && removedEvents == 0,
            "partial apply rolled back cleanly without orphan or OnEffectRemoved");
        Console.WriteLine("PASS PartialMultiModApplyRollback");
    }

    private static void ImpureCallbackAndBuffDebtCounterexamples()
    {
        // Witness A: impure OnAbilityActivated spends mana after pre-resolved cost check -> negative BaseValue.
        var asc = new AbilitySystemComponent();
        var mana = asc.Attributes.Add(new AttributeId(1), 10f);
        var cost = new GameplayEffectDefinition(EffectDurationPolicy.Instant,
            modifiers: new[] { new EffectModifier(mana.Id, ModifierOperation.Add, EffectMagnitude.Fixed(-10f)) });
        var spec = asc.GrantAbility(new GameplayAbilityDefinition(cost: cost));
        asc.OnAbilityActivated += _ => mana.BaseValue = 0f;
        Check(asc.TryActivateAbility(spec).Succeeded && mana.BaseValue == -10f, "impure activation callback witness");

        // Witness B: temporary +10 buff lets CurrentValue afford -10 cost; removing buff leaves BaseValue = -10.
        var asc2 = new AbilitySystemComponent();
        var mana2 = asc2.Attributes.Add(new AttributeId(1), 0f);
        var buff = new GameplayEffectDefinition(EffectDurationPolicy.Infinite,
            modifiers: new[] { new EffectModifier(mana2.Id, ModifierOperation.Add, EffectMagnitude.Fixed(10f)) });
        asc2.Effects.Apply(new GameplayEffectSpec(buff), out var bh);
        var spec2 = asc2.GrantAbility(new GameplayAbilityDefinition(cost: cost));
        Check(asc2.TryActivateAbility(spec2).Succeeded && mana2.BaseValue == -10f && mana2.CurrentValue == 0f, "buff-debt cast witness");
        asc2.Effects.Remove(bh);
        Check(mana2.CurrentValue == -10f, "post-buff debt witness");
        Console.WriteLine("PASS Counterexamples: impure OnAbilityActivated & buffed CurrentValue debt reproduced");
    }

    private static void ForeignSpecRejectedAndClearAlwaysTerminates()
    {
        var def = new GameplayAbilityDefinition();
        for (int trial = 0; trial < 32; trial++)
        {
            var ascA = new AbilitySystemComponent();
            var ascB = new AbilitySystemComponent();
            var specA = ascA.GrantAbility(def);
            var specB = ascB.GrantAbility(def);
            if (trial % 2 == 0) ascA.TryActivateAbility(specA);
            ExpectThrows<ArgumentException>(() => ascB.TryActivateAbility(specA), "foreign TryActivateAbility");
            ExpectThrows<ArgumentException>(() => ascB.TryActivateAbility(specA, autoCommit: false), "foreign manual TryActivateAbility");
            ExpectThrows<ArgumentException>(() => ascB.CheckActivation(specA), "foreign CheckActivation");
            ExpectThrows<ArgumentException>(() => ascB.CommitAbility(specA, specA.ActivationVersion), "foreign CommitAbility");
            ExpectThrows<ArgumentException>(() => ascB.CommitAbility(specA, specA.ActivationVersion + 99), "foreign stale CommitAbility");
            ExpectThrows<ArgumentException>(() => ascB.CheckCommit(specA), "foreign CheckCommit");
            ExpectThrows<ArgumentException>(() => ascB.StartTask(specA, new ProbeTask()), "foreign StartTask");
            ExpectThrows<ArgumentException>(() => ascB.UpdateAbilityDefinition(specA, def), "foreign UpdateAbilityDefinition");
            ExpectThrows<ArgumentException>(() => ascB.TryActivateAbility(null), "null TryActivateAbility");
            ExpectThrows<ArgumentException>(() => ascB.CommitAbility(null, 0), "null CommitAbility");
            ExpectThrows<ArgumentException>(() => ascB.StartTask(null, new ProbeTask()), "null StartTask");
            Check(!ascB.EndAbility(specA) && !ascB.RemoveAbility(specA), "foreign End/Remove return false");
            ascB.TryActivateAbility(specB);
            ascB.Clear();
            ascA.Clear();
            Check(!specA.IsActive && !specB.IsActive && ascA.GrantedAbilityCount == 0 && ascB.GrantedAbilityCount == 0, "Clear terminated cleanly");
        }
        Console.WriteLine("PASS ForeignSpecRejectedAndClearAlwaysTerminates (review #1, 32 trials)");
    }

    private static void CrossAbilityTaskTransferAndDirectCancelAutoEnd()
    {
        var def = new GameplayAbilityDefinition();
        var otherHost = new GameplayTaskHost();
        for (int scenario = 0; scenario < 6; scenario++)
        {
            var asc = new AbilitySystemComponent();
            var specA = asc.GrantAbility(def);
            var specB = asc.GrantAbility(def);
            asc.TryActivateAbility(specA);
            asc.TryActivateAbility(specB);
            specA.AutoEndWhenIdle = true;
            specB.AutoEndWhenIdle = true;
            var taskA = new ProbeTask();
            var taskB = new ProbeTask();
            if (scenario == 0)
            {
                // taskA < taskB in _slots; taskB ticks first, completes taskA and transfers taskA to otherHost (_visits == 1)
                asc.StartTask(specA, taskA);
                asc.StartTask(specB, taskB);
                taskB.Step = () => { taskA.Done(); otherHost.Start(specA, taskA); taskB.Done(); };
                asc.Tick(0.1f);
                Check(!specA.IsActive && !specB.IsActive, "scenario 0: low-slot taskA unlinked during taskB tick");
            }
            else if (scenario == 1)
            {
                // taskB < taskA in _slots; taskA already ticked this frame, then taskB completes & transfers taskA
                asc.StartTask(specB, taskB);
                asc.StartTask(specA, taskA);
                taskB.Step = () => { taskA.Done(); otherHost.Start(specA, taskA); };
                asc.Tick(0.1f);
                Check(!specA.IsActive && specB.IsActive, "scenario 1: high-slot taskA unlinked during taskB tick");
                taskB.Done();
                asc.Tick(0.1f);
                Check(!specB.IsActive, "scenario 1: specB ends after taskB done");
            }
            else if (scenario == 2)
            {
                // taskA transferred onto same ASC under specB during taskB tick
                asc.StartTask(specA, taskA);
                asc.StartTask(specB, taskB);
                taskB.Step = () => { taskA.Done(); asc.StartTask(specB, taskA); };
                asc.Tick(0.1f);
                Check(!specA.IsActive && specB.IsActive && specB.ActiveOwnedTasks == 2, "scenario 2: same-ASC cross-ability restart");
                asc.CancelAbility(specB);
            }
            else if (scenario == 3)
            {
                // taskA unlinked inside Cancel(specB) callback (_visits == 1 outside Tick)
                asc.StartTask(specA, taskA);
                asc.StartTask(specB, taskB);
                taskB.EndCb = _ => { taskA.Done(); otherHost.Start(specA, taskA); };
                asc.CancelAbility(specB);
                asc.Tick(0.1f);
                Check(!specA.IsActive && !specB.IsActive, "scenario 3: taskA unlinked inside Cancel(specB)");
            }
            else if (scenario == 4)
            {
                // taskB transfers taskA then throws; next Tick must still sweep specA
                asc.StartTask(specA, taskA);
                asc.StartTask(specB, taskB);
                bool boom = true;
                taskB.Step = () => { if (boom) { boom = false; taskA.Done(); otherHost.Start(specA, taskA); throw new InvalidOperationException("tick boom"); } };
                ExpectThrows<InvalidOperationException>(() => asc.Tick(0.1f), "scenario 4 throw");
                asc.Tick(0.1f);
                Check(!specA.IsActive, "scenario 4: specA swept on next Tick after throw");
                asc.CancelAbility(specB);
            }
            else
            {
                // Direct GameplayTaskHost.Cancel(task) on an owning host while task.IsActive == true
                var ownedHost = new GameplayTaskHost(ownsAbilityTasks: true);
                var specC = asc.GrantAbility(def);
                asc.TryActivateAbility(specC);
                specC.AutoEndWhenIdle = true;
                var taskC = new ProbeTask();
                ownedHost.Start(specC, taskC);
                Check(ownedHost.Cancel(taskC) && ownedHost.NeedsIdleSweep && specC.ActiveOwnedTasks == 0,
                    "scenario 5: direct Cancel(task) marks NeedsIdleSweep after CancelInternal");
                asc.Clear();
            }
            otherHost.Clear();
        }
        Console.WriteLine("PASS CrossAbilityTaskTransferAndDirectCancelAutoEnd (review #3 + Cancel order, 6 scenarios)");
    }

    private static void ReentrantSetStacksKeepsAllAttributesCoherent()
    {
        for (int seed = 0; seed < 64; seed++)
        {
            var rng = new Random(700 + seed);
            var asc = new AbilitySystemComponent();
            int attrCount = rng.Next(2, 5);
            var attrs = new GameplayAttribute[attrCount];
            var mods = new EffectModifier[attrCount];
            for (int i = 0; i < attrCount; i++)
            {
                attrs[i] = asc.Attributes.Add(new AttributeId(i + 1), 100f);
                mods[i] = new EffectModifier(attrs[i].Id, ModifierOperation.Add, EffectMagnitude.Fixed(i + 1));
            }
            var def = new GameplayEffectDefinition(EffectDurationPolicy.Infinite,
                modifiers: mods,
                stacking: new EffectStackingRule(EffectStacking.AggregateByTarget, limit: 10));
            asc.Effects.Apply(new GameplayEffectSpec(def), out var handle);
            int reenterBudget = rng.Next(1, 5);
            int mode = seed % 4;
            attrs[0].OnCurrentValueChanged += (_, __, ___) =>
            {
                if (reenterBudget-- <= 0) return;
                if (mode == 0) asc.ApplyEffectToSelf(def); // stack up inside Attr0 callback
                else if (mode == 1) asc.Effects.RemoveStacks(handle, 1); // stack down inside Attr0 callback
                else if (mode == 2)
                {
                    // ABA: 2 -> 3 -> 2
                    asc.ApplyEffectToSelf(def);
                    asc.Effects.RemoveStacks(handle, 1);
                }
                else
                {
                    if (rng.Next(2) == 0) asc.ApplyEffectToSelf(def);
                    else asc.Effects.RemoveStacks(handle, 1);
                }
            };
            for (int step = 0; step < 6; step++)
            {
                if (rng.Next(3) == 0) asc.Effects.RemoveStacks(handle, 1);
                else asc.Effects.Apply(new GameplayEffectSpec(def), out handle);
                var cur = asc.Effects.Find(def);
                bool alive = asc.Effects.TryGetInfo(cur, out var info);
                if (alive) handle = cur;
                int expectedStacks = alive ? info.StackCount : 0;
                for (int i = 0; i < attrCount; i++)
                {
                    float expectedVal = 100f + expectedStacks * (i + 1);
                    Check(Math.Abs(attrs[i].CurrentValue - expectedVal) < 1e-4f,
                        $"seed={seed} step={step} attr={i}: got {attrs[i].CurrentValue}, expected {expectedVal} (stacks={expectedStacks})");
                }
                if (!alive) asc.Effects.Apply(new GameplayEffectSpec(def), out handle);
            }
        }
        Console.WriteLine("PASS ReentrantSetStacksKeepsAllAttributesCoherent (review #4, 64 seeds incl. ABA)");
    }

    private static void NestedMultiTagModifyRemainingParity()
    {
        var tagA = new GameplayTagSet("Buff.Rage");
        var tagB = new GameplayTagSet("Debuff.Poison");
        var tagC = new GameplayTagSet("Cooldown.Attack");
        var tagAB = new GameplayTagSet("Buff.Rage", "Debuff.Poison");
        var tagAC = new GameplayTagSet("Buff.Rage", "Cooldown.Attack");
        var tagBC = new GameplayTagSet("Debuff.Poison", "Cooldown.Attack");
        var padDef = new GameplayEffectDefinition(EffectDurationPolicy.Infinite);
        var sharedDef = new GameplayEffectDefinition(EffectDurationPolicy.Duration, duration: 20f,
            tags: new EffectTags(granted: tagAB));
        var triggerADef = new GameplayEffectDefinition(EffectDurationPolicy.Duration, duration: 2f,
            tags: new EffectTags(granted: tagA));
        var triggerCDef = new GameplayEffectDefinition(EffectDurationPolicy.Duration, duration: 1f,
            tags: new EffectTags(granted: tagC));
        var freshBDef = new GameplayEffectDefinition(EffectDurationPolicy.Duration, duration: 15f,
            tags: new EffectTags(granted: tagB));
        for (int seed = 0; seed < 32; seed++)
        {
            var asc = new AbilitySystemComponent();
            for (int p = 0; p < 18; p++) asc.ApplyEffectToSelf(padDef); // force _indexed == true
            asc.Effects.Apply(new GameplayEffectSpec(sharedDef), out var hShared);
            asc.Effects.Apply(new GameplayEffectSpec(triggerADef), out var hTrigA);
            asc.Effects.Apply(new GameplayEffectSpec(triggerCDef), out var hTrigC);
            ActiveGameplayEffectHandle hFresh = default;
            int depth = 0;
            asc.Effects.OnEffectRemoved += info =>
            {
                if (info.Handle == hTrigA && depth == 0)
                {
                    depth = 1;
                    // Apply fresh B-tagged effect during bucket A expiry; outer must NOT adjust hFresh!
                    asc.Effects.Apply(new GameplayEffectSpec(freshBDef), out hFresh);
                    // Nested multi-tag query hits hShared and expires hTrigC (3rd-level nested query)
                    asc.Effects.ModifyRemainingTimeWithAnyTag(tagAC, -3f);
                }
                else if (info.Handle == hTrigC && depth == 1)
                {
                    depth = 2;
                    asc.Effects.ModifyRemainingTimeWithAnyTag(tagBC, +1f);
                }
            };
            int modified = asc.Effects.ModifyRemainingTimeWithAnyTag(tagAB, -5f);
            // Outer should adjust hShared (-5) and hTrigA (expire) = 2 (NOT hShared twice, NOT hFresh!)
            Check(modified == 2, $"seed={seed} outer modified={modified}, expected 2");
            Check(asc.Effects.TryGetInfo(hShared, out var sInfo), "hShared alive");
            // 20 - 5 (outer) - 3 (nested depth 1) + 1 (nested depth 2) = 13
            Check(Math.Abs(sInfo.RemainingTime - 13f) < 1e-4f, $"seed={seed} shared rem={sInfo.RemainingTime}, expected 13");
            Check(asc.Effects.TryGetInfo(hFresh, out var fInfo), "hFresh alive");
            // hFresh started at 15, was adjusted +1 by depth 2 (tagBC), NOT -5 by outer (tagAB) -> 16
            Check(Math.Abs(fInfo.RemainingTime - 16f) < 1e-4f, $"seed={seed} fresh rem={fInfo.RemainingTime}, expected 16");
        }
        Console.WriteLine("PASS NestedMultiTagModifyRemainingParity (review #5 + #6 cutoff, 32 seeds x 3-level nesting)");
    }

    private static void IndexedRemoveEffectsWithAnyTagCutoffParity()
    {
        var tagA = new GameplayTagSet("Buff.Rage");
        var tagB = new GameplayTagSet("Debuff.Poison");
        var tagC = new GameplayTagSet("Cooldown.Attack");
        var query = new GameplayTagSet("Buff.Rage", "Debuff.Poison", "Cooldown.Attack");
        var padDef = new GameplayEffectDefinition(EffectDurationPolicy.Infinite);
        var freshB = new GameplayEffectDefinition(EffectDurationPolicy.Infinite, tags: new EffectTags(granted: tagB));
        var freshC = new GameplayEffectDefinition(EffectDurationPolicy.Infinite, tags: new EffectTags(granted: tagC));
        var aWithChild = new GameplayEffectDefinition(EffectDurationPolicy.Infinite,
            tags: new EffectTags(granted: tagA),
            conditionalEffects: new[] { new ConditionalEffect(freshC, EffectTrigger.Removed) });
        for (int seed = 0; seed < 32; seed++)
        {
            var asc = new AbilitySystemComponent();
            for (int p = 0; p < 18; p++) asc.ApplyEffectToSelf(padDef); // force _indexed == true
            if (seed % 2 == 0) asc.ApplyEffectToSelf(freshB); // existing bucket B vs brand-new bucket B
            asc.ApplyEffectToSelf(aWithChild);
            var spawned = new List<ActiveGameplayEffectHandle>();
            asc.Effects.OnEffectRemoved += info =>
            {
                if (ReferenceEquals(info.Definition, aWithChild))
                {
                    asc.Effects.Apply(new GameplayEffectSpec(freshB), out var hb);
                    spawned.Add(hb);
                }
            };
            int removed = asc.Effects.RemoveEffectsWithAnyTag(query);
            int expectedRemoved = seed % 2 == 0 ? 2 : 1;
            Check(removed == expectedRemoved, $"seed={seed} removed={removed}, expected {expectedRemoved}");
            Check(spawned.Count == 1 && asc.Effects.TryGetInfo(spawned[0], out _), $"seed={seed} callback-spawned B must survive");
            Check(asc.Effects.Find(freshC).IsValid, $"seed={seed} EffectTrigger.Removed child C in new bucket must survive");
        }
        Console.WriteLine("PASS IndexedRemoveEffectsWithAnyTagCutoffParity (review #6, 32 seeds existing & new buckets)");
    }

    private static void TickableOrderPreservesFifoAcrossRemovals()
    {
        var passiveDef = new GameplayEffectDefinition(EffectDurationPolicy.Infinite);
        var hpId = new AttributeId(1);
        for (int seed = 0; seed < 64; seed++)
        {
            var rng = new Random(900 + seed);
            var asc = new AbilitySystemComponent();
            asc.Attributes.Add(hpId, 0f);
            var fired = new List<int>();
            var expectedOrder = new List<(ActiveGameplayEffectHandle h, int id)>();
            var passives = new List<ActiveGameplayEffectHandle>();
            int nextId = 1;
            asc.Attributes.Get(hpId).OnBaseValueChanged += (_, __, n) => fired.Add((int)Math.Round(n));
            for (int round = 0; round < 12; round++)
            {
                int adds = rng.Next(1, 5);
                for (int k = 0; k < adds; k++)
                {
                    if (rng.Next(3) == 0)
                    {
                        asc.Effects.Apply(new GameplayEffectSpec(passiveDef), out var ph);
                        passives.Add(ph);
                    }
                    else
                    {
                        int id = nextId++;
                        var pDef = new GameplayEffectDefinition(EffectDurationPolicy.Infinite,
                            period: 1f,
                            modifiers: new[] { new EffectModifier(hpId, ModifierOperation.Override, EffectMagnitude.Fixed(id)) });
                        asc.Effects.Apply(new GameplayEffectSpec(pDef), out var h);
                        expectedOrder.Add((h, id));
                    }
                }
                // Remove single or batch tickables/passives
                int rms = rng.Next(0, Math.Min(3, expectedOrder.Count + 1));
                for (int r = 0; r < rms; r++)
                {
                    int idx = rng.Next(expectedOrder.Count);
                    asc.Effects.Remove(expectedOrder[idx].h);
                    expectedOrder.RemoveAt(idx);
                }
                if (passives.Count > 0 && rng.Next(2) == 0)
                {
                    int idx = rng.Next(passives.Count);
                    asc.Effects.Remove(passives[idx]);
                    passives.RemoveAt(idx);
                }
                // Reset base to -1 so Override id always changes BaseValue even if same id repeated
                asc.Attributes.Get(hpId).BaseValue = -1f;
                fired.Clear();
                asc.Tick(1f);
                Check(fired.Count == expectedOrder.Count, $"seed={seed} round={round} count {fired.Count} != {expectedOrder.Count}");
                for (int i = 0; i < expectedOrder.Count; i++)
                    Check(fired[i] == expectedOrder[i].id, $"seed={seed} round={round} pos={i}: got {fired[i]}, expected {expectedOrder[i].id}");
            }
        }
        Console.WriteLine("PASS TickableOrderPreservesFifoAcrossRemovals (review #7, 64 seeds incl. passive interleaving)");
    }

    private sealed class ActionCalc : IEffectCalculation
    {
        public Action Body;
        public float Value = -1f;
        public float Evaluate(in GameplayEffectSpec spec, AttributeSet target)
        {
            var f = Body; Body = null; f?.Invoke();
            return Value;
        }
    }

    private static void ReentrantResolveRejectedAndClearTerminates()
    {
        var hpId = new AttributeId(1);
        // 1. Exact follow-up counterexample: cost calc reenters TryActivateAbility (both autoCommit true & false)
        foreach (bool autoCommit in new[] { true, false })
        {
            var asc = new AbilitySystemComponent();
            var hp = asc.Attributes.Add(hpId, 10f);
            var calc = new ActionCalc();
            var cost = new GameplayEffectDefinition(EffectDurationPolicy.Instant,
                modifiers: new[] { new EffectModifier(hpId, ModifierOperation.Add, EffectMagnitude.FromCalculation(calc)) });
            var spec = asc.GrantAbility(new GameplayAbilityDefinition(cost: cost));
            int starts = 0;
            AbilityActivationCheck inner = default;
            asc.OnAbilityActivated += _ => starts++;
            calc.Body = () => inner = asc.TryActivateAbility(spec, autoCommit: autoCommit);
            var outer = asc.TryActivateAbility(spec, autoCommit: autoCommit);
            Check(outer.Succeeded && !inner.Succeeded && inner.Result == AbilityActivationResult.AlreadyActive,
                $"autoCommit={autoCommit}: reentrant activate must be rejected as AlreadyActive");
            Check(starts == 1, $"autoCommit={autoCommit}: expected 1 start, got {starts}");
            Check(hp.BaseValue == (autoCommit ? 9f : 10f), $"autoCommit={autoCommit}: unexpected balance {hp.BaseValue}");
            asc.Clear();
            Check(!spec.IsActive && asc.GrantedAbilityCount == 0, "Clear terminated with no duplicate active slot");
        }

        // 2. Cooldown modifier / duration / period calc reentering TryActivateAbility or CommitAbility
        var cdTags = new EffectTags(granted: new GameplayTagSet("Cooldown.Attack"));
        for (int mode = 0; mode < 3; mode++)
        {
            var asc = new AbilitySystemComponent();
            asc.Attributes.Add(hpId, 10f);
            var calc = new ActionCalc { Value = 2f };
            var cd = mode == 0
                ? new GameplayEffectDefinition(EffectDurationPolicy.Duration, duration: 2f, tags: cdTags,
                    modifiers: new[] { new EffectModifier(hpId, ModifierOperation.Add, EffectMagnitude.FromCalculation(calc)) })
                : mode == 1
                    ? new GameplayEffectDefinition(EffectDurationPolicy.Duration, durationMagnitude: EffectMagnitude.FromCalculation(calc), tags: cdTags)
                    : new GameplayEffectDefinition(EffectDurationPolicy.Duration, duration: 4f, periodMagnitude: EffectMagnitude.FromCalculation(calc), tags: cdTags);
            var spec = asc.GrantAbility(new GameplayAbilityDefinition(cooldown: cd));
            AbilityActivationCheck inner = default;
            calc.Body = () => inner = asc.TryActivateAbility(spec);
            var outer = asc.TryActivateAbility(spec);
            Check(outer.Succeeded && inner.Result == AbilityActivationResult.AlreadyActive, $"cd mode={mode} rejected");
            asc.Clear();
        }

        // 3. Cost calc calling Clear() or RemoveAbility(spec) mid-resolve
        foreach (bool doClear in new[] { true, false })
        foreach (bool autoCommit in new[] { true, false })
        {
            var asc = new AbilitySystemComponent();
            asc.Attributes.Add(hpId, 10f);
            var calc = new ActionCalc();
            var cost = new GameplayEffectDefinition(EffectDurationPolicy.Instant,
                modifiers: new[] { new EffectModifier(hpId, ModifierOperation.Add, EffectMagnitude.FromCalculation(calc)) });
            var spec = asc.GrantAbility(new GameplayAbilityDefinition(cost: cost));
            calc.Body = () => { if (doClear) asc.Clear(); else asc.RemoveAbility(spec); };
            var r = asc.TryActivateAbility(spec, autoCommit: autoCommit);
            Check(!r.Succeeded && !spec.IsActive, $"doClear={doClear} auto={autoCommit}: must not activate revoked spec");
            asc.Clear();
        }

        // 4. Manual CommitAbility whose cost calc calls EndAbility(spec)
        {
            var asc = new AbilitySystemComponent();
            var hp = asc.Attributes.Add(hpId, 10f);
            var calc = new ActionCalc();
            var cost = new GameplayEffectDefinition(EffectDurationPolicy.Instant,
                modifiers: new[] { new EffectModifier(hpId, ModifierOperation.Add, EffectMagnitude.FromCalculation(calc)) });
            var spec = asc.GrantAbility(new GameplayAbilityDefinition(cost: cost));
            Check(asc.TryActivateAbility(spec, autoCommit: false).Succeeded, "manual activate");
            calc.Body = () => asc.EndAbility(spec);
            var c = asc.CommitAbility(spec, spec.ActivationVersion);
            Check(!c.Succeeded && hp.BaseValue == 10f, "manual commit ended during resolve must not charge");
            asc.Clear();
        }
        Console.WriteLine("PASS ReentrantResolveRejectedAndClearTerminates (follow-up P1: cost/cd/manual/clear)");
    }

    private static void IndexedVsUnindexedFullStateParity()
    {
        var padDef = new GameplayEffectDefinition(EffectDurationPolicy.Infinite);
        var hpId = new AttributeId(1);
        var qAB = new GameplayTagSet("Buff.Rage", "Debuff.Poison");
        var tagA = new GameplayTagSet("Buff.Rage");
        var tagB = new GameplayTagSet("Debuff.Poison");
        var tagC = new GameplayTagSet("Cooldown.Attack");

        // 1. Exact Order(0) vs Order(16) counterexample: HP + callback order + count must match
        (int dispelled, float hp, string order) RunOrder(int pad)
        {
            var asc = new AbilitySystemComponent();
            for (int i = 0; i < pad; i++) asc.ApplyEffectToSelf(padDef);
            var hpAttr = asc.Attributes.Add(hpId, 10f);
            var a1 = new GameplayEffectDefinition(EffectDurationPolicy.Infinite, tags: new EffectTags(granted: tagA));
            var b = new GameplayEffectDefinition(EffectDurationPolicy.Infinite, tags: new EffectTags(granted: tagB));
            asc.ApplyEffectToSelf(a1);
            asc.ApplyEffectToSelf(b);
            var log = new List<string>();
            asc.Effects.OnEffectRemoved += x =>
            {
                log.Add(ReferenceEquals(x.Definition, a1) ? "A" : "B");
                if (ReferenceEquals(x.Definition, a1) && asc.Effects.Find(b).IsValid) hpAttr.BaseValue -= 5f;
            };
            int d = asc.Effects.RemoveEffectsWithAnyTag(qAB);
            return (d, hpAttr.BaseValue, string.Join(",", log));
        }
        var ord0 = RunOrder(0);
        var ord16 = RunOrder(16);
        Check(ord0 == ord16 && ord16.hp == 10f && ord16.order == "B,A",
            $"Order parity failed: pad0={ord0} pad16={ord16}");

        // 2. Exact Duplicate(0) vs Duplicate(16) counterexample (remove outer first, remove child first, + swap-remove slot flip)
        (bool innerAlive, bool found, EffectApplicationResult reapply, bool same) RunDup(int pad, bool removeChildFirst, bool swapSlots)
        {
            var asc = new AbilitySystemComponent();
            var pads = new List<ActiveGameplayEffectHandle>();
            for (int i = 0; i < pad; i++) { asc.Effects.Apply(new GameplayEffectSpec(padDef), out var ph); pads.Add(ph); }
            var poison = new GameplayEffectDefinition(EffectDurationPolicy.Infinite, tags: new EffectTags(granted: tagA));
            var ward = new GameplayEffectDefinition(EffectDurationPolicy.Infinite,
                tags: new EffectTags(removeEffectsWith: tagA),
                stacking: new EffectStackingRule(EffectStacking.AggregateByTarget, limit: 5));
            asc.Effects.Apply(new GameplayEffectSpec(poison), out _);
            ActiveGameplayEffectHandle child = default;
            asc.Effects.OnEffectRemoved += x => { if (ReferenceEquals(x.Definition, poison)) asc.Effects.Apply(new GameplayEffectSpec(ward), out child); };
            asc.Effects.Apply(new GameplayEffectSpec(ward), out var outer);
            if (swapSlots && pads.Count > 0) asc.Effects.Remove(pads[0]); // swaps outer into slot 0 (< child.Slot)
            var keep = removeChildFirst ? outer : child;
            var drop = removeChildFirst ? child : outer;
            asc.Effects.Remove(drop);
            bool alive = asc.Effects.TryGetInfo(keep, out _);
            bool found = asc.Effects.Find(ward).IsValid;
            var re = asc.Effects.Apply(new GameplayEffectSpec(ward), out var next);
            return (alive, found, re, next == keep);
        }
        foreach (bool rmChild in new[] { false, true })
        {
            var d0 = RunDup(0, rmChild, false);
            var d16 = RunDup(16, rmChild, false);
            Check(d0 == d16 && d16.innerAlive && d16.found && d16.reapply == EffectApplicationResult.Stacked && d16.same,
                $"Duplicate parity failed rmChild={rmChild}: pad0={d0} pad16={d16}");
        }
        var dSwap = RunDup(16, false, true);
        Check(dSwap.innerAlive && dSwap.found && dSwap.reapply == EffectApplicationResult.Stacked && dSwap.same,
            $"Duplicate swap-remove parity failed: {dSwap}");

        // 3. 64 seeded full combat scenarios: lockstep pad=0 vs pad=16 comparing HP, Find, stacks, remaining, callback log
        var defs = new[]
        {
            new GameplayEffectDefinition(EffectDurationPolicy.Duration, duration: 10f, tags: new EffectTags(granted: tagA)),
            new GameplayEffectDefinition(EffectDurationPolicy.Duration, duration: 12f, tags: new EffectTags(granted: tagB)),
            new GameplayEffectDefinition(EffectDurationPolicy.Duration, duration: 8f, tags: new EffectTags(granted: qAB)),
            new GameplayEffectDefinition(EffectDurationPolicy.Duration, duration: 15f, tags: new EffectTags(granted: tagC)),
            new GameplayEffectDefinition(EffectDurationPolicy.Duration, duration: 10f,
                tags: new EffectTags(granted: tagB, removeEffectsWith: tagA),
                stacking: new EffectStackingRule(EffectStacking.AggregateByTarget, limit: 5)),
        };
        var queries = new[] { tagA, tagB, qAB, new GameplayTagSet("Buff.Rage", "Cooldown.Attack"), new GameplayTagSet("Buff.Rage", "Debuff.Poison", "Cooldown.Attack") };
        string RunScenario(int seed, int pad)
        {
            var rng = new Random(1200 + seed);
            var asc = new AbilitySystemComponent();
            var hpAttr = asc.Attributes.Add(hpId, 100f);
            for (int i = 0; i < pad; i++) asc.ApplyEffectToSelf(padDef);
            var log = new List<string>();
            int reenter = 2;
            asc.Effects.OnEffectRemoved += info =>
            {
                int idx = Array.IndexOf(defs, info.Definition);
                if (idx < 0) return;
                log.Add("R" + idx);
                if (idx == 0 && asc.Effects.Find(defs[1]).IsValid) hpAttr.BaseValue -= 3f;
                if (idx == 0 && reenter-- > 0) asc.ApplyEffectToSelf(defs[4]);
                if (idx == 2 && reenter-- > 0) asc.Effects.ModifyRemainingTimeWithAnyTag(queries[3], -2f);
            };
            var live = new List<ActiveGameplayEffectHandle>();
            for (int step = 0; step < 12; step++)
            {
                int op = rng.Next(4);
                if (op == 0 || live.Count == 0)
                {
                    int d = rng.Next(defs.Length);
                    var res = asc.Effects.Apply(new GameplayEffectSpec(defs[d]), out var h);
                    log.Add($"A{d}:{res}");
                    if (h.IsValid) live.Add(h);
                }
                else if (op == 1)
                {
                    int q = rng.Next(queries.Length);
                    log.Add($"D{q}:{asc.Effects.RemoveEffectsWithAnyTag(queries[q])}");
                }
                else if (op == 2)
                {
                    int q = rng.Next(queries.Length);
                    float delta = rng.Next(2) == 0 ? -6f : 3f;
                    log.Add($"M{q}:{asc.Effects.ModifyRemainingTimeWithAnyTag(queries[q], delta)}");
                }
                else
                {
                    int pick = rng.Next(live.Count);
                    bool ok = asc.Effects.Remove(live[pick]);
                    live.RemoveAt(pick);
                    log.Add($"X:{ok}");
                }
            }
            var findSig = string.Join(",", defs.Select(d =>
            {
                var h = asc.Effects.Find(d);
                return asc.Effects.TryGetInfo(h, out var info) ? $"{info.StackCount}:{info.RemainingTime:F1}" : "-";
            }));
            return $"HP={hpAttr.BaseValue:F1}|C={asc.Effects.Count - pad}|F={findSig}|L={string.Join(";", log)}";
        }
        for (int seed = 0; seed < 64; seed++)
        {
            string s0 = RunScenario(seed, 0);
            string s16 = RunScenario(seed, 16);
            Check(s0 == s16, $"seed={seed} indexed/unindexed mismatch:\n  pad0 ={s0}\n  pad16={s16}");
        }
        Console.WriteLine("PASS IndexedVsUnindexedFullStateParity (follow-up P1+P2: Order, Duplicate, 64 lockstep combat seeds)");
    }

    private static void FloatCostCheckMatchesActualSequentialDebit()
    {
        var id = new AttributeId(1);
        void AssertCase(float initial, float[] mods, bool expectPass, float expectFinal, string label)
        {
            var asc = new AbilitySystemComponent();
            var attr = asc.Attributes.Add(id, initial);
            var cost = new GameplayEffectDefinition(EffectDurationPolicy.Instant,
                modifiers: mods.Select(v => new EffectModifier(id, ModifierOperation.Add, EffectMagnitude.Fixed(v))).ToArray());
            var spec = asc.GrantAbility(new GameplayAbilityDefinition(cost: cost));
            var preview = asc.CheckActivation(spec);
            var actual = asc.TryActivateAbility(spec);
            Check(preview.Succeeded == expectPass && actual.Succeeded == expectPass,
                $"{label}: preview={preview.Succeeded}, actual={actual.Succeeded}, expected={expectPass}");
            if (expectPass)
                Check(attr.BaseValue >= 0f && attr.BaseValue == expectFinal, $"{label}: final={attr.BaseValue}, expected={expectFinal}");
            else
                Check(attr.BaseValue == initial && preview.Result == AbilityActivationResult.CannotAfford && preview.Amount > 0f,
                    $"{label}: rejected balance={attr.BaseValue}, amount={preview.Amount}");
        }

        // Regression caught by follow-up review (double CheckCost wrongly passed -> actual -1f):
        AssertCase(0f, new[] { 1e8f, 1f, -1e8f, -1f }, false, 0f, "[1e8,+1,-1e8,-1] at 0");
        // Also catches c2c0455's own cur + floatSum mismatch:
        AssertCase(1f, new[] { 1e8f, -1e8f, -1f }, false, 1f, "[1e8,-1e8,-1] at 1");
        AssertCase(100f, new[] { -33.3f, -33.3f, -33.4f }, false, 100f, "[-33.3,-33.3,-33.4] at 100");
        AssertCase(1f, new[] { -0.3f, -0.3f, -0.4f }, false, 1f, "[-0.3,-0.3,-0.4] at 1");
        // Cases where actual sequential Float32 lands >= 0f must pass without false rejection:
        AssertCase(0f, new[] { 0.1f, 0.2f, -0.3f }, true, 0f, "[0.1,0.2,-0.3] at 0");
        AssertCase(0f, new[] { 1e8f, -1e8f, -1f }, false, 0f, "[1e8,-1e8,-1] at 0");
        AssertCase(0f, new[] { 1e8f, -1f, -1e8f }, true, 0f, "[1e8,-1,-1e8] at 0 (Float32 absorbs -1 -> actual 0)");

        // 256 seeded random Float32 multi-modifier costs (incl. ongoing Add/Mul/Div/Override buffs & overflow):
        // CheckCost passes iff actual TryActivateAbility succeeds cleanly without throw or negative CurrentValue!
        void AssertBuffed(float baseVal, ModifierOperation? buffOp, float buffMag, float[] mods,
            bool expectPass, AbilityActivationResult? expectResult, float expectCur, string label)
        {
            var asc = new AbilitySystemComponent();
            var guardId = new AttributeId(2);
            var guard = asc.Attributes.Add(guardId, 100f);
            var attr = asc.Attributes.Add(id, baseVal);
            if (buffOp.HasValue)
            {
                var bDef = new GameplayEffectDefinition(EffectDurationPolicy.Infinite,
                    modifiers: new[] { new EffectModifier(id, buffOp.Value, EffectMagnitude.Fixed(buffMag)) });
                asc.ApplyEffectToSelf(bDef);
            }
            var costMods = new List<EffectModifier> { new EffectModifier(guardId, ModifierOperation.Add, EffectMagnitude.Fixed(-10f)) };
            costMods.AddRange(mods.Select(v => new EffectModifier(id, ModifierOperation.Add, EffectMagnitude.Fixed(v))));
            var cost = new GameplayEffectDefinition(EffectDurationPolicy.Instant, modifiers: costMods.ToArray());
            var spec = asc.GrantAbility(new GameplayAbilityDefinition(cost: cost));
            var preview = asc.CheckActivation(spec);
            var actual = asc.TryActivateAbility(spec);
            Check(preview.Succeeded == expectPass && actual.Succeeded == expectPass,
                $"{label}: preview={preview.Result}, actual={actual.Result}, expectPass={expectPass}");
            if (expectPass)
            {
                Check(attr.CurrentValue >= 0f && attr.CurrentValue == expectCur && guard.BaseValue == 90f,
                    $"{label}: cur={attr.CurrentValue} (want {expectCur}), guard={guard.BaseValue}");
            }
            else
            {
                if (expectResult.HasValue) Check(preview.Result == expectResult.Value, $"{label}: got {preview.Result}, want {expectResult}");
                Check(attr.BaseValue == baseVal && guard.BaseValue == 100f && !spec.IsActive,
                    $"{label}: no partial deduction allowed (base={attr.BaseValue}, guard={guard.BaseValue}, active={spec.IsActive})");
            }
        }

        // Ongoing-modifier starting-point mismatches:
        AssertBuffed(0f, ModifierOperation.Add, 1e8f, new[] { -1f, -1f, -1f, -1f, -1f, -1f, -1f, -1f, -1e8f },
            false, AbilityActivationResult.CannotAfford, 0f, "buff +1e8 with [-1x8,-1e8]");
        AssertBuffed(0f, ModifierOperation.Add, 1f, new[] { 1e8f, -1e8f, -1f },
            true, null, 0f, "buff +1 with [1e8,-1e8,-1]");
        AssertBuffed(10f, ModifierOperation.Add, -10f, new[] { -1e8f, -1f, 1e8f },
            false, AbilityActivationResult.CannotAfford, 0f, "debuff -10 with [-1e8,-1,1e8]");
        AssertBuffed(10f, ModifierOperation.Multiply, 2f, new[] { -15f },
            false, AbilityActivationResult.CannotAfford, 0f, "mul 2 with -15");
        AssertBuffed(10f, ModifierOperation.Override, 5f, new[] { -10f },
            false, AbilityActivationResult.CannotAfford, 0f, "override 5 with -10");
        AssertBuffed(10f, ModifierOperation.Override, 5f, new[] { -3f },
            true, null, 5f, "override 5 with -3");

        // Intermediate overflow / NaN must be rejected before ANY attribute (incl. guardId) is deducted:
        AssertBuffed(3e38f, null, 0f, new[] { 3e38f, -3e38f, -3e38f, -3e38f },
            false, AbilityActivationResult.InvalidConfiguration, 0f, "mid +Inf overflow from 3e38");
        AssertBuffed(0f, null, 0f, new[] { 3.4e38f, 3.4e38f, -3.4e38f },
            false, AbilityActivationResult.InvalidConfiguration, 0f, "mid +Inf at step 1 (no half-debit)");
        AssertBuffed(0f, null, 0f, new[] { -3e38f, -3e38f, 3e38f },
            false, AbilityActivationResult.CannotAfford, 0f, "mid -Inf at step 1");
        AssertBuffed(0f, ModifierOperation.Add, 3e38f, new[] { 3e38f, -3e38f },
            false, AbilityActivationResult.InvalidConfiguration, 0f, "mid CurrentValue +Inf under Add buff");
        AssertBuffed(0f, ModifierOperation.Multiply, 2f, new[] { 2e38f, -2e38f },
            false, AbilityActivationResult.InvalidConfiguration, 0f, "mid CurrentValue +Inf under Mul buff");
        // Dynamic NaN from IEffectCalculation must also be rejected before any partial deduction:
        {
            var asc = new AbilitySystemComponent();
            var guard = asc.Attributes.Add(new AttributeId(2), 100f);
            var attr = asc.Attributes.Add(id, 10f);
            var cost = new GameplayEffectDefinition(EffectDurationPolicy.Instant, modifiers: new[]
            {
                new EffectModifier(guard.Id, ModifierOperation.Add, EffectMagnitude.Fixed(-10f)),
                new EffectModifier(id, ModifierOperation.Add, EffectMagnitude.FromCalculation(new ActionCalc { Value = float.NaN })),
            });
            var spec = asc.GrantAbility(new GameplayAbilityDefinition(cost: cost));
            var p = asc.CheckActivation(spec);
            var a = asc.TryActivateAbility(spec);
            Check(p.Result == AbilityActivationResult.InvalidConfiguration && a.Result == AbilityActivationResult.InvalidConfiguration &&
                guard.BaseValue == 100f && attr.BaseValue == 10f && !spec.IsActive, "dynamic NaN cost rejected cleanly");
        }

        // Mixed Multiply / Divide / Override + Add costs (overdraft, false-reject, and non-Add overflow half-debit):
        void AssertMixed(float baseVal, (ModifierOperation op, float mag)[] ops, bool expectPass,
            AbilityActivationResult? expectResult, float expectFinal, string label, ModifierOperation? buffOp = null, float buffMag = 0f)
        {
            var asc = new AbilitySystemComponent();
            var guard = asc.Attributes.Add(new AttributeId(2), 10f);
            var attr = asc.Attributes.Add(id, baseVal);
            if (buffOp.HasValue)
                asc.ApplyEffectToSelf(new GameplayEffectDefinition(EffectDurationPolicy.Infinite,
                    modifiers: new[] { new EffectModifier(id, buffOp.Value, EffectMagnitude.Fixed(buffMag)) }));
            var costMods = new EffectModifier[ops.Length + 1];
            costMods[0] = new EffectModifier(guard.Id, ModifierOperation.Add, EffectMagnitude.Fixed(-1f));
            for (int i = 0; i < ops.Length; i++)
                costMods[i + 1] = new EffectModifier(id, ops[i].op, EffectMagnitude.Fixed(ops[i].mag));
            var spec = asc.GrantAbility(new GameplayAbilityDefinition(cost: new GameplayEffectDefinition(EffectDurationPolicy.Instant, modifiers: costMods)));
            var p = asc.CheckActivation(spec);
            var a = asc.TryActivateAbility(spec);
            Check(p.Succeeded == expectPass && a.Succeeded == expectPass, $"{label}: preview={p.Result} actual={a.Result} wantPass={expectPass}");
            if (expectPass)
                Check(attr.CurrentValue >= 0f && attr.CurrentValue == expectFinal && guard.BaseValue == 9f && spec.IsCommitted,
                    $"{label}: cur={attr.CurrentValue} want={expectFinal} guard={guard.BaseValue}");
            else
            {
                if (expectResult.HasValue) Check(p.Result == expectResult.Value, $"{label}: got {p.Result} want {expectResult}");
                Check(attr.BaseValue == baseVal && guard.BaseValue == 10f && !spec.IsActive && !spec.IsCommitted,
                    $"{label}: no partial debit/commit allowed (base={attr.BaseValue}, guard={guard.BaseValue}, committed={spec.IsCommitted})");
            }
        }
        AssertMixed(10f, new[] { (ModifierOperation.Multiply, 0.5f), (ModifierOperation.Add, -8f) }, false, AbilityActivationResult.CannotAfford, 0f, "mixed overdraft [Mul 0.5, Add -8]");
        AssertMixed(10f, new[] { (ModifierOperation.Multiply, 2f), (ModifierOperation.Add, -15f) }, true, null, 5f, "mixed affordable [Mul 2, Add -15]");
        AssertMixed(10f, new[] { (ModifierOperation.Add, -15f), (ModifierOperation.Multiply, -1f) }, true, null, 5f, "mixed [Add -15, Mul -1] -> +5");
        AssertMixed(10f, new[] { (ModifierOperation.Add, -5f), (ModifierOperation.Multiply, -1f) }, false, AbilityActivationResult.CannotAfford, 0f, "mixed [Add -5, Mul -1] -> -5");
        AssertMixed(10f, new[] { (ModifierOperation.Divide, 2f), (ModifierOperation.Add, -8f) }, false, AbilityActivationResult.CannotAfford, 0f, "mixed [Div 2, Add -8] -> -3");
        AssertMixed(10f, new[] { (ModifierOperation.Divide, 0.5f), (ModifierOperation.Add, -15f) }, true, null, 5f, "mixed [Div 0.5, Add -15] -> +5");
        AssertMixed(10f, new[] { (ModifierOperation.Override, 20f), (ModifierOperation.Add, -15f) }, true, null, 5f, "mixed [Over 20, Add -15] -> +5");
        AssertMixed(10f, new[] { (ModifierOperation.Override, 5f), (ModifierOperation.Add, -8f) }, false, AbilityActivationResult.CannotAfford, 0f, "mixed [Over 5, Add -8] -> -3");
        AssertMixed(10f, new[] { (ModifierOperation.Override, -1f) }, false, AbilityActivationResult.CannotAfford, 0f, "override negative -1");
        AssertMixed(float.MaxValue, new[] { (ModifierOperation.Multiply, 2f) }, false, AbilityActivationResult.InvalidConfiguration, 0f, "Attr1 -1 + Attr2 MaxValue*2 no half-debit");
        AssertMixed(10f, new[] { (ModifierOperation.Add, -10f), (ModifierOperation.Divide, 0f) }, false, AbilityActivationResult.InvalidConfiguration, 0f, "mixed Div(0) no half-debit");
        AssertMixed(10f, new[] { (ModifierOperation.Divide, 1e-38f) }, false, AbilityActivationResult.InvalidConfiguration, 0f, "Div tiny -> +Inf no half-debit");
        AssertMixed(10f, new[] { (ModifierOperation.Multiply, 0.5f), (ModifierOperation.Add, -8f) }, false, AbilityActivationResult.CannotAfford, 0f, "ongoing Override(5) + mixed", ModifierOperation.Override, 5f);

        float[] pool = { 1e8f, -1e8f, 1e7f, -1e7f, 1f, -1f, 0.1f, -0.1f, 0.2f, -0.2f, 0.3f, -0.3f, 33.3f, -33.3f, 33.4f, -33.4f, 100f, -100f, 3e38f, -3e38f };
        float[] factorPool = { -2f, -1f, 0f, 0.5f, 1f, 2f, 10f, 1e-38f };
        var rng = new Random(2026);
        for (int s = 0; s < 256; s++)
        {
            float initial = rng.Next(4) switch { 0 => 0f, 1 => 1f, 2 => 100f, _ => (float)rng.NextDouble() * 10f };
            int bMode = rng.Next(4);
            ModifierOperation? bOp = bMode == 0 ? null : bMode == 1 ? ModifierOperation.Add : bMode == 2 ? ModifierOperation.Multiply : ModifierOperation.Divide;
            float bMag = bMode == 1 ? (rng.Next(3) == 0 ? 1e8f : rng.Next(-10, 20)) : bMode == 0 ? 0f : (rng.Next(2) == 0 ? 2f : 0.5f);
            int len = rng.Next(1, 7);
            var asc = new AbilitySystemComponent();
            var guard = asc.Attributes.Add(new AttributeId(2), 50f);
            var attr = asc.Attributes.Add(id, initial);
            if (bOp.HasValue)
                asc.ApplyEffectToSelf(new GameplayEffectDefinition(EffectDurationPolicy.Infinite,
                    modifiers: new[] { new EffectModifier(id, bOp.Value, EffectMagnitude.Fixed(bMag)) }));
            var costMods = new EffectModifier[len + 1];
            costMods[0] = new EffectModifier(guard.Id, ModifierOperation.Add, EffectMagnitude.Fixed(-5f));
            for (int i = 0; i < len; i++)
            {
                int kind = rng.Next(10);
                ModifierOperation op = kind < 6 ? ModifierOperation.Add : kind == 6 ? ModifierOperation.Multiply : kind == 7 ? ModifierOperation.Divide : ModifierOperation.Override;
                float val = op == ModifierOperation.Add ? pool[rng.Next(pool.Length)]
                    : op == ModifierOperation.Override ? rng.Next(-20, 30)
                    : factorPool[rng.Next(factorPool.Length)];
                costMods[i + 1] = new EffectModifier(id, op, EffectMagnitude.Fixed(val));
            }
            var spec = asc.GrantAbility(new GameplayAbilityDefinition(cost: new GameplayEffectDefinition(EffectDurationPolicy.Instant, modifiers: costMods)));
            var preview = asc.CheckActivation(spec);
            var actual = asc.TryActivateAbility(spec);
            Check(preview.Succeeded == actual.Succeeded, $"seed={s}: preview/actual disagree ({preview.Result} vs {actual.Result})");
            if (actual.Succeeded) Check(attr.CurrentValue >= 0f && float.IsFinite(attr.BaseValue) && guard.BaseValue == 45f && spec.IsCommitted, $"seed={s}: slipped negative {attr.CurrentValue}");
            else Check(attr.BaseValue == initial && guard.BaseValue == 50f && !spec.IsActive && !spec.IsCommitted, $"seed={s}: partial debit on failure");
        }
        Console.WriteLine("PASS FloatCostCheckMatchesActualSequentialDebit (follow-up P2: mixed ops, buffed, overflow, 256 random seeds)");
    }
}
