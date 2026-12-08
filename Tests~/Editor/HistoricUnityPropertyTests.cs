using System;
using System.Collections.Generic;
using System.Linq;
using GameplayTags;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using ZFramework.GAS.Unity;
using Object = UnityEngine.Object;

namespace ZFramework.GAS.Editor.Tests
{
    /// <summary>
    /// Seeded & matrix property tests for Unity, Realtime, and Combat3D historic bug fixes (#31-#49, #51-#53),
    /// CastInputPropertyTests edge gaps, CueVfxPlayer single-burst fix, and new execution-layer capabilities.
    /// </summary>
    public sealed class HistoricUnityPropertyTests
    {
        private readonly List<Object> _objects = new();
        private T Keep<T>(T obj) where T : Object { _objects.Add(obj); return obj; }
        private T NewAsset<T>() where T : ScriptableObject => Keep(ScriptableObject.CreateInstance<T>());

        [SetUp] public void SetUp() => TestTags.Initialize();
        [TearDown]
        public void TearDown()
        {
            for (int i = _objects.Count - 1; i >= 0; i--) if (_objects[i] != null) Object.DestroyImmediate(_objects[i]);
            _objects.Clear();
            foreach (var t in Resources.FindObjectsOfTypeAll<Transform>())
                if (t != null && t.name.StartsWith("CueVFX · ") && !EditorUtility.IsPersistent(t)) Object.DestroyImmediate(t.gameObject);
        }

        [Serializable] private sealed class Act : SkillAction
        {
            public Action<SkillExecutionContext> Run;
            public override SkillActionDefinition Build(SkillActionBuildContext b) => Define("prop", Run);
        }

        private sealed class ListSource : ISkillTargetSource
        {
            public AbilitySystemComponent[] Units;
            public void Collect(string key, SkillExecutionContext cast, SkillTargetResults results)
            {
                foreach (var u in Units) results.Add(u);
            }
        }

        private sealed class FakeDriver : IAnimationDriver
        {
            public int Plays, Stops;
            public float LastBlendOut;
            public bool ThrowOnStop;
            public void Play(Object clip, float blendIn) => Plays++;
            public void Advance(float normalizedTime) { }
            public void Stop(float blendOut) { Stops++; LastBlendOut = blendOut; if (ThrowOnStop) throw new InvalidOperationException("stop boom"); }
            public void Dispose() { }
        }

        private sealed class RecordingTrack : RuntimeTrackDefinition
        {
            public readonly List<string> Log;
            public readonly string Name;
            public bool ThrowOnEnd;
            public RecordingTrack(string id, float start, float end, string name, List<string> log) : base(id, start, end)
            { Name = name; Log = log; }
            public override IRuntimeTrackHandler Create(SkillExecutionContext context) => new H(this);
            private sealed class H : IRuntimeTrackHandler
            {
                private readonly RecordingTrack _t;
                public H(RecordingTrack t) => _t = t;
                public void Enter() => _t.Log.Add("Enter:" + _t.Name);
                public void Sample(float localTime, float normalizedTime) => _t.Log.Add("Sample:" + _t.Name);
                public void Exit() { _t.Log.Add("Exit:" + _t.Name); if (_t.ThrowOnEnd) throw new InvalidOperationException("exit boom"); }
                public void Cancel() { _t.Log.Add("Cancel:" + _t.Name); if (_t.ThrowOnEnd) throw new InvalidOperationException("cancel boom"); }
            }
        }

        private sealed class ScriptedAudio : ISkillAudioService, IDisposable
        {
            public Action OnPlay;
            public bool ReturnNull;
            public int Plays, Disposals;
            public IDisposable Play(AudioClip clip, Vector3 position, float volume, bool spatial, bool loop, Scene scene)
            {
                Plays++;
                OnPlay?.Invoke();
                return ReturnNull ? null : this;
            }
            public void Dispose() => Disposals++;
        }

        private sealed class ScriptedSelection : ISkillTargetSelection, IDisposable
        {
            public Action<SkillExecutionContext, Action<AbilitySystemComponent, Transform>> OnRequest;
            public int Disposals;
            public IDisposable Request(SkillExecutionContext context, Action<AbilitySystemComponent, Transform> selected)
            { OnRequest?.Invoke(context, selected); return this; }
            public void Dispose() => Disposals++;
        }

        private sealed class AltBuffer : TargetQueryBuffer { public AltBuffer(int cap) : base(cap) { } }
        private sealed class AltSearcher : TargetSearcher { public override TargetQueryBuffer CreateBuffer(int capacity = 256) => new AltBuffer(capacity); }

        private sealed class NodeAsset : ScriptableObject, IDefinitionAsset
        {
            public int Invalidations;
            public void InvalidateDefinition() { Invalidations++; DefinitionSource.InvalidateDependents(this); }
        }

        private GameplayEffectAsset InstantDamage(float amount = -1f)
        {
            var e = NewAsset<GameplayEffectAsset>();
            using var so = new SerializedObject(e);
            var mods = so.FindProperty("modifiers"); mods.arraySize = 1;
            var m = mods.GetArrayElementAtIndex(0);
            m.FindPropertyRelative("targetAttributeId").intValue = 1;
            m.FindPropertyRelative("magnitude.constant").floatValue = amount;
            so.ApplyModifiedPropertiesWithoutUndo();
            return e;
        }

        // #31: Mid-loop cancellation across ApplyEffectAction, SendGameplayEventAction, SelectTargetsAction
        [Test]
        public void MidLoopCancellationStopsRemainingTargetsAcrossAllActions()
        {
            var hpId = new AttributeId(1);
            var dmg = InstantDamage(-1f);
            for (int mode = 0; mode < 3; mode++)
            for (int n = 1; n <= 5; n++)
            for (int cancelAt = 0; cancelAt <= n; cancelAt++)
            {
                var owner = new AbilitySystemComponent();
                var targets = Enumerable.Range(0, n).Select(_ => { var u = new AbilitySystemComponent(); u.Attributes.Add(hpId, 10); return u; }).ToArray();
                var svc = new SkillUnitServices(); svc.Set<ISkillTargetSource>(new ListSource { Units = targets });
                var runner = new SkillRunner(owner, svc);
                var skill = NewAsset<GameplayAbilityAsset>();
                int visited = 0;
                GameplayAbilitySpec spec = null;
                void Visit() { if (visited++ == cancelAt) owner.CancelAbility(spec); }
                var q = new TargetQuery { kind = TargetQueryKind.Project, sourceKey = "all" };
                if (mode == 0)
                {
                    foreach (var t in targets) t.Attributes.Get(hpId).OnCurrentValueChanged += (_, _, _) => Visit();
                    skill.activationActions = new SkillAction[] { new ApplyEffectAction { effect = dmg, targets = q } };
                }
                else if (mode == 1)
                {
                    foreach (var t in targets) t.Events.Received += _ => Visit();
                    skill.activationActions = new SkillAction[] { new SendGameplayEventAction { tag = "Test.Other", targets = q } };
                }
                else
                {
                    skill.activationActions = new SkillAction[] { new SelectTargetsAction { targets = q, actions = new SkillAction[] { new Act { Run = _ => Visit() } } } };
                }
                spec = runner.Grant(skill);
                runner.TryCast(skill);
                Assert.AreEqual(cancelAt < n ? cancelAt + 1 : n, visited, $"mode={mode} n={n} cancelAt={cancelAt}");
            }
        }

        // #32 & #46 + indefinite wait (timeout == 0)
        [Test]
        public void WaitTaskDisposesSelectionOnceLatchesFirstEventAndSupportsIndefiniteWait()
        {
            // Selection disposal matrix
            for (int scenario = 0; scenario < 4; scenario++)
            {
                var owner = new AbilitySystemComponent();
                var targetA = new AbilitySystemComponent();
                var targetB = new AbilitySystemComponent();
                Action<AbilitySystemComponent, Transform> cb = null;
                var sel = new ScriptedSelection
                {
                    OnRequest = (ctx, selected) =>
                    {
                        cb = selected;
                        if (scenario == 0) owner.CancelAbility(ctx.Ability);
                        else if (scenario == 1) { selected(null, null); selected(targetA, null); selected(targetB, null); }
                    }
                };
                int ok = 0, to = 0, cancel = 0;
                AbilitySystemComponent picked = null;
                var skill = NewAsset<GameplayAbilityAsset>();
                skill.activationActions = new SkillAction[]
                {
                    new WaitSkillAction
                    {
                        kind = SkillWaitKind.Target,
                        timeout = new SkillNumber(scenario == 3 ? 0f : 1f), // scenario 3 tests indefinite wait!
                        onSuccess = new SkillAction[] { new Act { Run = c => { ok++; picked = c.Target; } } },
                        onTimeout = new SkillAction[] { new Act { Run = _ => to++ } },
                        onCancel = new SkillAction[] { new Act { Run = _ => cancel++ } },
                    }
                };
                var runner = new SkillRunner(owner, new SkillUnitServices { TargetSelection = sel });
                var spec = runner.Grant(skill);
                runner.TryCast(skill);
                if (scenario == 2) owner.Tick(2f); // timeout
                else if (scenario == 3)
                {
                    owner.Tick(1000f); // indefinite wait must NOT time out!
                    Assert.IsTrue(spec.IsActive && ok == 0 && to == 0 && cancel == 0);
                    cb(targetA, null); cb(targetB, null);
                    owner.Tick(0.1f);
                }
                else owner.Tick(0.1f);
                Assert.AreEqual(1, sel.Disposals, $"scenario={scenario}");
                Assert.AreEqual(1, ok + to + cancel, $"exactly one branch scenario={scenario}");
                if (scenario is 1 or 3) Assert.AreSame(targetA, picked, "latches first non-null target");
                Assert.IsFalse(spec.IsActive, $"ended scenario={scenario}");
            }

            // Missing TargetSelection throws
            var bare = new AbilitySystemComponent();
            var s = NewAsset<GameplayAbilityAsset>();
            s.activationActions = new SkillAction[] { new WaitSkillAction { kind = SkillWaitKind.Target, timeout = new SkillNumber(0f) } };
            var r = new SkillRunner(bare); r.Grant(s);
            Assert.Throws<InvalidOperationException>(() => r.TryCast(s));
            bare.Clear();

            // Event wait latches first matching hierarchical event, ignores siblings, supports timeout == 0
            var u = new AbilitySystemComponent();
            float seenPayload = -1f;
            var es = NewAsset<GameplayAbilityAsset>();
            es.activationActions = new SkillAction[]
            {
                new WaitSkillAction
                {
                    kind = SkillWaitKind.GameplayEvent,
                    eventTag = "Test.VFX",
                    timeout = new SkillNumber(0f),
                    onSuccess = new SkillAction[] { new Act { Run = c => seenPayload = c.Event.Value.Payload.Number } }
                }
            };
            var er = new SkillRunner(u); var espec = er.Grant(es);
            er.TryCast(es);
            u.Events.Send(new GameplayEvent("Test.Other", null, new SkillParameterValue(99f)));
            u.Tick(500f);
            Assert.IsTrue(espec.IsActive, "sibling ignored & timeout=0 waits indefinitely");
            u.Events.Send(new GameplayEvent("Test.VFX.Ground", null, new SkillParameterValue(7f)));
            u.Events.Send(new GameplayEvent("Test.VFX.Ground", null, new SkillParameterValue(8f)));
            u.Tick(0.1f);
            Assert.AreEqual(7f, seenPayload);
            Assert.IsFalse(espec.IsActive);

            // Delay with timeout == 0 must still fail build validation
            var badDelay = NewAsset<GameplayAbilityAsset>();
            badDelay.activationActions = new SkillAction[] { new WaitSkillAction { kind = SkillWaitKind.Delay, timeout = new SkillNumber(0f) } };
            Assert.Throws<SkillActionException>(() => badDelay.BuildActions());
        }

        // #33 & #35: TargetShape sector/zero-offset + TargetQueryDefinition.Allows + build validation
        [Test]
        public void TargetShapeSectorAndQueryValidationMatchFormulas()
        {
            var rng = new System.Random(33);
            var vals = new EffectEvaluationContext(1);
            for (int i = 0; i < 64; i++)
            {
                float angle = rng.Next(0, 361);
                var shape = new TargetQuery { kind = TargetQueryKind.Sector, angle = new SkillNumber(angle) }.Build().ResolveShape(vals);
                float rad = (float)(rng.NextDouble() * Math.PI * 2);
                var facing = new Vector2(Mathf.Cos(rad), Mathf.Sin(rad));
                Assert.IsTrue(shape.IncludesDirection(facing, new Vector3(0, rng.Next(-10, 10), 0)), "zero XZ offset included");
                var offset = new Vector3((float)(rng.NextDouble() * 4 - 2), rng.Next(-10, 10), (float)(rng.NextDouble() * 4 - 2));
                var flat = new Vector2(offset.x, offset.z);
                bool expected = flat.sqrMagnitude <= 1e-8f || Vector2.Dot(flat.normalized, facing) >= Mathf.Cos(angle * 0.5f * Mathf.Deg2Rad);
                Assert.AreEqual(expected, shape.IncludesDirection(facing, offset));
            }
            var builder = new SkillActionBuildContext();
            foreach (int max in new[] { -1, 0, 1, 256, 257 })
            {
                var q = new TargetQuery { kind = TargetQueryKind.Self, maxTargets = max };
                if (max is >= 1 and <= 256) Assert.DoesNotThrow(() => builder.Query(q));
                else Assert.Throws<InvalidOperationException>(() => builder.Query(q));
            }
            Assert.Throws<InvalidOperationException>(() => builder.Query(new TargetQuery { kind = TargetQueryKind.Project, sourceKey = " " }));
            Assert.Throws<InvalidOperationException>(() => builder.Query(new TargetQuery { kind = TargetQueryKind.Sector, angle = new SkillNumber(361f) }));
        }

        // #34, #44, #45: AnimationTask exception unwind, blendOut parity, unified boundary order & anti-tunneling
        [Test]
        public void AnimationTaskUnwindsOnEndThrowAndPreservesUnifiedBoundaryOrder()
        {
            var win = GameplayTagManager.RequestTag("Test.Window");
            var cue = GameplayTagManager.RequestTag("Test.Cue");
            var clip = Keep(new AnimationClip());

            foreach (bool cancel in new[] { false, true })
            {
                var owner = new AbilitySystemComponent();
                var runner = new SkillRunner(owner);
                var anim = NewAsset<SkillAnimationAsset>();
                var so = new SerializedObject(anim);
                so.FindProperty("clip").objectReferenceValue = clip;
                so.FindProperty("duration").floatValue = 1f;
                so.FindProperty("blendOut").floatValue = 0.35f;
                so.ApplyModifiedPropertiesWithoutUndo();
                var skill = NewAsset<GameplayAbilityAsset>();
                skill.Presentation = anim;
                SkillExecutionContext firstExec = null, secondExec = null;
                runner.CastStarted += c => { if (firstExec == null) firstExec = c; else secondExec = c; };
                var driver = new FakeDriver { ThrowOnStop = true };
                using var player = new SkillTimelinePlayer(runner, driver);
                var spec = runner.Grant(skill);
                Assert.IsTrue(runner.TryCast(skill).Succeeded);
                var firstTask = player.ActiveTask;
                owner.Tick(0.25f);
                Assert.Throws<InvalidOperationException>(() => { if (cancel) owner.EndAbility(spec); else owner.Tick(1f); });
                Assert.AreEqual(0.35f, driver.LastBlendOut);
                driver.ThrowOnStop = false;
                if (spec.IsActive) owner.EndAbility(spec);
                Assert.IsTrue(runner.TryCast(skill).Succeeded);
                Assert.AreSame(firstExec, secondExec, "OnEnd finally must release execution lease on throw so context is reused");
                Assert.AreSame(firstTask, player.ActiveTask, "OnEnd finally must clear _ending on throw so timeline task replays");
                owner.EndAbility(spec);
            }

            // Same-timestamp full boundary order: TagOpen < CueOpen < TrackEnter < Marker < TrackExit < TagClose < CueClose
            for (int seed = 0; seed < 32; seed++)
            {
                var rng = new System.Random(450 + seed);
                var order = new List<string>();
                var router = new GameplayCueRouter();
                router.Register(cue, p => order.Add(p.Event == GameplayCueEvent.OnActive ? "CueOpen" : "CueClose"));
                var owner = new AbilitySystemComponent(cueRouter: router);
                owner.OwnedTags.RegisterTagEventCallback(win, GameplayTagEventType.AnyCountChange, (_, c) => order.Add(c > 0 ? "TagOpen" : "TagClose"));
                var spec = owner.GrantAbility(new GameplayAbilityDefinition()); owner.TryActivateAbility(spec);
                var exec = new SkillExecutionContext(null, spec, default, spec.EvaluationContext, null);
                float t = rng.Next(0, 5) / 4f;
                var def = new SkillAnimationDefinition(null, 1f, loop: false,
                    markers: new[] { new AnimationMarker(t, "M") },
                    cueRegions: new[] { new AnimationCueRegion(t, t, cue) },
                    tagWindows: new[] { new AnimationTagWindow(t, t, new GameplayTagSet(win)) },
                    runtimeTracks: new RuntimeTrackDefinition[] { new RecordingTrack("r", t, t, "T", order) });
                var task = new AnimationTask(def, null, exec, (_, __) => order.Add("Marker"));
                owner.StartTask(spec, task);
                task.TimeScale = float.NaN; owner.Tick(0.5f); Assert.IsEmpty(order, "NaN TimeScale freezes");
                task.TimeScale = -1f; owner.Tick(0.5f); Assert.IsEmpty(order, "negative TimeScale freezes");
                task.TimeScale = 1f; owner.Tick(1f);
                CollectionAssert.AreEqual(new[] { "TagOpen", "CueOpen", "Enter:T", "Marker", "Exit:T", "TagClose", "CueClose" }, order, $"seed={seed} t={t}");
                Assert.IsFalse(owner.OwnedTags.HasTag(win));
            }
        }

        // #36: Transitive & cyclic DefinitionSource.InvalidateDependents
        [Test]
        public void DefinitionSourceInvalidatesTransitiveReachableNodesWithCycles()
        {
            var rng = new System.Random(36);
            for (int seed = 0; seed < 32; seed++)
            {
                var nodes = Enumerable.Range(0, 6).Select(_ => NewAsset<NodeAsset>()).ToArray();
                var adj = Enumerable.Range(0, 6).Select(_ => new HashSet<int>()).ToArray();
                for (int e = 0; e < 12; e++)
                {
                    int parent = rng.Next(6), child = rng.Next(6);
                    DefinitionSource.DependsOn(nodes[parent], nodes[child]);
                    if (parent != child) adj[child].Add(parent);
                }
                int start = rng.Next(6);
                DefinitionSource.InvalidateDependents(nodes[start]);
                var reachable = new HashSet<int>();
                var q = new Queue<int>(); q.Enqueue(start);
                while (q.Count > 0)
                    foreach (int p in adj[q.Dequeue()]) if (p != start && reachable.Add(p)) q.Enqueue(p);
                for (int i = 0; i < 6; i++)
                    Assert.AreEqual(reachable.Contains(i) ? 1 : 0, nodes[i].Invalidations, $"seed={seed} node={i}");
            }
        }

        // #38, #42, #51 + new WithDirection / WithInput / Detached execution-layer APIs
        [Test]
        public void ExecutionContextSwapsSearchersIsolatesBranchesAndSupportsDirectionInputDetach()
        {
            var owner = new AbilitySystemComponent();
            var target = new AbilitySystemComponent();
            var spec = owner.GrantAbility(new GameplayAbilityDefinition());
            owner.TryActivateAbility(spec);
            var s1 = new TargetSearcher();
            var s2 = new AltSearcher();
            var svc = new SkillUnitServices { Searcher = s1 };
            var runner = new SkillRunner(owner, svc);
            var skill = NewAsset<GameplayAbilityAsset>();
            SkillExecutionContext firstCtx = null;
            int step = 0;
            skill.activationActions = new SkillAction[]
            {
                new Act
                {
                    Run = c =>
                    {
                        firstCtx ??= c;
                        Assert.AreSame(firstCtx, c, "warm SkillRunner cast reuses root context");
                        var buf = c.RentBuffer();
                        Assert.AreEqual(step % 2 == 1, buf is AltBuffer, "buffer matches current Searcher");
                        c.ReturnBuffer(buf);
                        Assert.AreEqual(step % 3 == 0 ? (object)step : null, c.Input, "no Input leak across warm reset");
                    }
                }
            };
            runner.Grant(skill);
            for (step = 0; step < 16; step++)
            {
                svc.Searcher = step % 2 == 0 ? s1 : s2;
                var castTarget = step % 3 == 0 ? SkillCastTarget.Directional(new Vector3(0, 0, 2)).WithInput(step) : default;
                Assert.IsTrue(runner.TryCast(skill, castTarget).Succeeded);
            }
            var ctx = new SkillExecutionContext(null, spec, new SkillCastTarget(target, point: Vector3.one, direction: Vector3.forward), spec.EvaluationContext, svc);
            var rotated = ctx.WithDirection(Vector3.left * 5f);
            Assert.AreEqual(Vector3.left, rotated.Forward);
            Assert.AreEqual(Vector3.forward, ctx.Forward, "parent forward unchanged");
            var refined = ctx.WithInput("step2");
            Assert.AreEqual("step2", refined.Input);
            Assert.IsNull(ctx.Input, "parent input unchanged");
            var detached = ctx.Detached();
            owner.CancelAbility(spec);
            Assert.IsFalse(ctx.CanContinue);
            Assert.IsTrue(detached.CanContinue, "detached branch survives caster cancel (e.g. Self-Destruct)");
        }

        // #41: AudioSkillTrack disposes non-null handle and survives null handle on sync cancel/recast
        [Test]
        public void AudioTrackHandlesSyncCancelRecastAndNullHandle()
        {
            var clip = Keep(AudioClip.Create("PropAudio", 64, 1, 1000, false));
            foreach (bool returnNull in new[] { false, true })
            foreach (bool recast in new[] { false, true })
            {
                var owner = new AbilitySystemComponent();
                var spec = owner.GrantAbility(new GameplayAbilityDefinition()); owner.TryActivateAbility(spec);
                var exec = new SkillExecutionContext(null, spec, default, spec.EvaluationContext, null);
                var audio = new ScriptedAudio
                {
                    ReturnNull = returnNull,
                    OnPlay = () => { owner.EndAbility(spec); if (recast) owner.TryActivateAbility(spec); }
                };
                exec.Services.Set<ISkillAudioService>(audio);
                var def = new SkillAnimationDefinition(null, 1f, runtimeTracks: new[] { new AudioSkillTrack { clip = clip, end = 1f }.Build() });
                owner.StartTask(spec, new AnimationTask(def, null, exec));
                Assert.DoesNotThrow(() => owner.Tick(0.1f));
                Assert.AreEqual(returnNull ? 0 : 1, audio.Disposals);
            }
        }

        // #47: SkillHitWindow hitInterval per-identity multi-hit throttling
        [Test]
        public void HitWindowRespectsHitIntervalPerSourceIdentityAcrossCycles()
        {
            var hpId = new AttributeId(1);
            var dmg = InstantDamage(-1f);
            var owner = new AbilitySystemComponent();
            var target = new AbilitySystemComponent();
            var hp = target.Attributes.Add(hpId, 100f);
            var svc = new SkillUnitServices(); svc.Set<ISkillTargetSource>(new ListSource { Units = new[] { target } });
            var spec = owner.GrantAbility(new GameplayAbilityDefinition()); owner.TryActivateAbility(spec);
            var exec = new SkillExecutionContext(null, spec, default, spec.EvaluationContext, svc);
            var w = new SkillHitWindow { start = 0f, end = 1f, effect = dmg, hitInterval = 0.25f, targets = new TargetQuery { kind = TargetQueryKind.Project, sourceKey = "t" } };
            var animAsset = NewAsset<SkillAnimationAsset>();
            animAsset.hitWindows = new[] { w };
            var track = animAsset.Definition.RuntimeTracks[0];
            var handler = track.Create(exec);
            handler.Enter();
            float[] times = { 0f, 0.1f, 0.24f, 0.25f, 0.4f, 0.5f, 0.75f };
            foreach (float t in times) handler.Sample(t, t);
            Assert.AreEqual(96f, hp.BaseValue, "hits at 0, 0.25, 0.5, 0.75 = 4 hits");
            target.Clear(); // new incarnation must hit immediately
            handler.Sample(0.76f, 0.76f);
            Assert.AreEqual(95f, hp.BaseValue);
            handler.Exit();
        }

        // #49 + CueVfxPlayer parent+child double-dispatch fix!
        [Test]
        public void CueVfxPlayerParentAndChildMappingFiresExecutedBurstExactlyOnce()
        {
            var parentTag = GameplayTagManager.RequestTag("Test.VFX");
            var childTag = GameplayTagManager.RequestTag("Test.VFX.Ground");
            var hero = Keep(new GameObject("Hero"));
            var prefab = Keep(new GameObject("Fx")); prefab.SetActive(false);
            var lib = NewAsset<CueVfxLibrary>();
            lib.bindings = new[]
            {
                new CueVfxBinding { cueTag = parentTag, prefab = prefab, stopMode = CueVfxStopMode.Immediate },
                new CueVfxBinding { cueTag = childTag, prefab = prefab, stopMode = CueVfxStopMode.Immediate },
            };
            var router = new GameplayCueRouter();
            var owner = new AbilitySystemComponent(cueRouter: router);
            var player = hero.AddComponent<CueVfxPlayer>();
            player.SetLibrary(lib); player.Bind(owner);
            Assert.AreEqual(2, router.HandlerCount);

            router.Dispatch(new GameplayCueParameters(childTag, GameplayCueEvent.Executed, owner, owner, 1));
            var live = Resources.FindObjectsOfTypeAll<Transform>().Count(t => t != null && t.name.StartsWith("CueVFX · ") && !EditorUtility.IsPersistent(t));
            Assert.AreEqual(1, live, "Executed on child tag with mapped parent must spawn 1 burst, not 2");
            player.Bind(null);
        }

        // #52: ResolveParameters validation & #48 SkillHitboxes null/empty guards
        [Test]
        public void ResolveParametersRejectsInvalidOverridesAndHitboxesHandlesEmpty()
        {
            var skill = NewAsset<GameplayAbilityAsset>();
            var p = new SkillParameter { kind = SkillParameterKind.Int, defaultValue = 3f };
            skill.parameters = new[] { p };
            Assert.Throws<InvalidOperationException>(() => skill.ResolveParameters(1, new[] { new SkillParameterOverride { parameterId = "unknown", kind = SkillParameterKind.Int, value = 1 } }));
            Assert.Throws<InvalidOperationException>(() => skill.ResolveParameters(1, new[] { new SkillParameterOverride { parameterId = p.Id, kind = SkillParameterKind.Bool, value = 1 } }));
            Assert.AreEqual(5, skill.ResolveParameters(1, new[] { new SkillParameterOverride { parameterId = p.Id, kind = SkillParameterKind.Int, value = 5 } }).Get(p.Id).Integer);
            skill.parameters = new[] { p, p };
            Assert.Throws<InvalidOperationException>(() => skill.ResolveParameters(1));

            var go = Keep(new GameObject("HB"));
            var hb = go.AddComponent<SkillHitboxes>();
            hb.slots = null;
            Assert.IsNull(hb.Find("sword"));
            Assert.IsNull(hb.Find(""));
            Assert.IsNull(hb.Find(null));
        }

        // #40 & #53: Multi-skill warm replay zero-GC & exact asset closure
        [Test]
        public void MultiSkillWarmTimelineReplayReportsExactAssetWithZeroAllocations()
        {
            var owner = new AbilitySystemComponent();
            var driver = new FakeDriver();
            var runner = new SkillRunner(owner);
            using var player = new SkillTimelinePlayer(runner, driver);
            var clip = Keep(new AnimationClip());
            var skills = Enumerable.Range(0, 3).Select(i =>
            {
                var anim = NewAsset<SkillAnimationAsset>();
                SkillTimelineAuthoring.Edit(anim, w => { w.Clip(clip, 1f); w.Marker("m" + i, 0.5f, "Hit" + i); });
                var a = NewAsset<GameplayAbilityAsset>(); a.Presentation = anim; runner.Grant(a); return a;
            }).ToArray();
            GameplayAbilityAsset last = null;
            int mismatched = 0;
            player.MarkerReached += (a, _) => last = a;
            void RunOne(int idx) { runner.TryCast(skills[idx]); owner.Tick(0.6f); if (!ReferenceEquals(skills[idx], last)) mismatched++; owner.Tick(0.5f); }
            for (int i = 0; i < 6; i++) RunOne(i % 3);
            Assert.AreEqual(0, mismatched);
            Assert.IsTrue(AllocationMeter.Works());
            using var meter = new AllocationMeter();
            for (int i = 0; i < 300; i++) RunOne(i % 3);
            long allocs = meter.Stop();
            Assert.AreEqual(0, mismatched);
            Assert.AreEqual(0, allocs);
        }

        // CastInputPropertyTests gap: equal-distance tie-breaking preserves first-seen order
        [Test]
        public void TopKPreservesFirstSeenOrderOnTiedDistances()
        {
            var owner = new AbilitySystemComponent();
            var spec = owner.GrantAbility(new GameplayAbilityDefinition()); owner.TryActivateAbility(spec);
            var ctx = new SkillExecutionContext(null, spec, default, spec.EvaluationContext, null);
            var units = Enumerable.Range(0, 6).Select(_ => new AbilitySystemComponent()).ToArray();
            var buf = new TargetQueryBuffer(4);
            var res = new SkillTargetResults(ctx, new TargetQuery { kind = TargetQueryKind.Project, maxTargets = 4 }.Build(), buf);
            res.Add(units[3]); res.Add(units[1]); res.Add(units[4]); res.Add(units[1]); res.Add(units[0]);
            Assert.AreEqual(4, buf.Count);
            CollectionAssert.AreEqual(new[] { units[3], units[1], units[4], units[0] }, buf.Units.Take(4));
            Assert.IsFalse(buf.Saturated);
            res.Add(units[5]);
            Assert.IsTrue(buf.Saturated);
        }

        // #43: SkillRunner state machine + explicit Point preserved when Aim recycled during activation
        [Test]
        public void ExplicitPointSurvivesTargetRecycleDuringActivation()
        {
            var owner = new AbilitySystemComponent();
            var target = new AbilitySystemComponent();
            var aim = Keep(new GameObject("Aim")).transform; aim.position = new Vector3(1, 2, 3);
            Vector3? seenPoint = null; Transform seenAim = null;
            var skill = NewAsset<GameplayAbilityAsset>();
            skill.activationActions = new SkillAction[] { new Act { Run = c => { seenAim = c.Services.Target; seenPoint = c.Services.HasTargetPosition ? c.Services.TargetPosition : (Vector3?)null; } } };
            var runner = new SkillRunner(owner); runner.Grant(skill);
            owner.OnAbilityActivated += _ => target.Clear();
            Assert.IsTrue(runner.TryCast(skill, new SkillCastTarget(target, aim, point: new Vector3(9, 8, 7))).Succeeded);
            Assert.IsNull(seenAim);
            Assert.AreEqual(new Vector3(9, 8, 7), seenPoint);
        }

        // Review #2: sync action or CastStarted throwing must never leave ability stuck active
        [Test]
        public void SyncActionOrCastStartedThrowNeverLeavesSkillStuckActive()
        {
            var tag = GameplayTagManager.RequestTag("Test.Window");
            foreach (bool throwInEvent in new[] { false, true })
            {
                var owner = new AbilitySystemComponent();
                int endedCount = 0; bool lastCancelled = false; bool sawOwnedTag = false;
                owner.OnAbilityEnded += (_, c) => { endedCount++; lastCancelled = c; };
                var skill = NewAsset<GameplayAbilityAsset>();
                using (var so = new SerializedObject(skill))
                {
                    var owned = so.FindProperty("activationOwnedTags");
                    owned.arraySize = 1;
                    owned.GetArrayElementAtIndex(0).boxedValue = tag;
                    so.ApplyModifiedPropertiesWithoutUndo();
                }
                bool shouldThrow = true;
                skill.activationActions = new SkillAction[]
                {
                    new Act
                    {
                        Run = _ =>
                        {
                            sawOwnedTag = owner.OwnedTags.HasTag(tag);
                            if (!throwInEvent && shouldThrow) throw new InvalidOperationException("sync boom");
                        }
                    }
                };
                var runner = new SkillRunner(owner);
                if (throwInEvent) runner.CastStarted += _ => { if (shouldThrow) throw new InvalidOperationException("event boom"); };
                var spec = runner.Grant(skill);
                Assert.Throws<InvalidOperationException>(() => runner.TryCast(skill));
                Assert.IsTrue(sawOwnedTag, "sanity check: activationOwnedTags was granted before throw");
                Assert.IsFalse(spec.IsActive, $"throwInEvent={throwInEvent}: ability must not stay stuck active");
                Assert.AreEqual(1, endedCount);
                Assert.IsTrue(lastCancelled);
                Assert.IsFalse(owner.OwnedTags.HasTag(tag), "activationOwnedTags must be cleaned up");
                shouldThrow = false;
                Assert.IsTrue(runner.TryCast(skill).Succeeded, "skill must remain recastable after throw");
                Assert.IsFalse(spec.IsActive);
            }

            // Async task already started before throw -> AutoEndWhenIdle still ends ability when task finishes
            {
                var owner = new AbilitySystemComponent();
                var skill = NewAsset<GameplayAbilityAsset>();
                skill.activationActions = new SkillAction[]
                {
                    new WaitSkillAction { kind = SkillWaitKind.Delay, timeout = new SkillNumber(0.5f) },
                    new Act { Run = _ => throw new InvalidOperationException("after wait boom") }
                };
                var runner = new SkillRunner(owner);
                var spec = runner.Grant(skill);
                Assert.Throws<InvalidOperationException>(() => runner.TryCast(skill));
                Assert.IsTrue(spec.IsActive);
                owner.Tick(0.6f);
                Assert.IsFalse(spec.IsActive, "AutoEndWhenIdle must end ability once started task finishes");
            }
        }

        // Follow-up P2: cleanup EndAbility throwing during cast exception preserves primary exception & releases context
        [Test]
        public void DoubleFaultCleanupPreservesOriginalExceptionAndReleasesContext()
        {
            var tag = GameplayTagManager.RequestTag("Test.Window");
            var owner = new AbilitySystemComponent();
            var skill = NewAsset<GameplayAbilityAsset>();
            using (var so = new SerializedObject(skill))
            {
                var owned = so.FindProperty("activationOwnedTags");
                owned.arraySize = 1;
                owned.GetArrayElementAtIndex(0).boxedValue = tag;
                so.ApplyModifiedPropertiesWithoutUndo();
            }
            bool failAction = true, failEnd = true;
            SkillExecutionContext firstCtx = null, secondCtx = null;
            skill.activationActions = new SkillAction[]
            {
                new Act
                {
                    Run = c =>
                    {
                        if (firstCtx == null) firstCtx = c; else secondCtx = c;
                        if (failAction) throw new ApplicationException("primary cast failure");
                    }
                }
            };
            owner.OnAbilityEnded += (_, __) => { if (failEnd) throw new InvalidOperationException("cleanup failed"); };
            var runner = new SkillRunner(owner);
            var spec = runner.Grant(skill);

            var primary = Assert.Throws<ApplicationException>(() => runner.TryCast(skill));
            Assert.AreEqual("primary cast failure", primary.Message);
            Assert.IsInstanceOf<InvalidOperationException>(primary.Data["SkillCleanupException"]);
            Assert.IsFalse(spec.IsActive, "ability must still be deactivated when OnAbilityEnded throws");
            Assert.IsFalse(owner.OwnedTags.HasTag(tag), "activationOwnedTags must still be cleaned up");

            // Normal cast whose OnAbilityEnded throws still propagates cleanup error and releases context lease
            failAction = false;
            Assert.Throws<InvalidOperationException>(() => runner.TryCast(skill));
            Assert.AreSame(firstCtx, secondCtx, "execution.Release() must run after double-fault so context is reused");
            Assert.IsFalse(spec.IsActive);

            failEnd = false;
            secondCtx = null;
            Assert.IsTrue(runner.TryCast(skill).Succeeded);
            Assert.AreSame(firstCtx, secondCtx, "execution.Release() must run after OnAbilityEnded throw");
        }
    }
}
