using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using ZFramework.GAS.Unity;

namespace ZFramework.GAS.Editor.Tests
{
    public sealed class CastInputPropertyTests
    {
        private sealed class Pair
        {
            public readonly int From, To;
            public Pair(int from, int to) { From = from; To = to; }
        }

        private sealed class Board : ISkillCastValidator, ISkillPointSource
        {
            public bool Locked;
            public readonly Vector3[] Scratch = new Vector3[3];
            public AbilityActivationCheck Check(GameplayAbilityAsset asset, GameplayAbilitySpec spec,
                in SkillCastTarget target, EffectEvaluationContext values)
                => !Locked && target.Input is Pair p && p.From != p.To && (uint)p.From < 3 && (uint)p.To < 3
                    ? default : new AbilityActivationCheck(AbilityActivationResult.Blocked, "非法交换");
            public ReadOnlyMemory<Vector3> GetPoints(string key, SkillExecutionContext cast)
            {
                if (key == "empty") return ReadOnlyMemory<Vector3>.Empty;
                // Reentrant queries overwrite the same storage on purpose.
                int n = key == "outer" ? 3 : 1;
                for (int i = 0; i < n; i++) Scratch[i] = new Vector3(key == "outer" ? (i % 2) : 9, 0, 0);
                return new ReadOnlyMemory<Vector3>(Scratch, 0, n);
            }
        }

        [Serializable] private sealed class Act : SkillAction
        {
            public Action<SkillExecutionContext> Run;
            public override SkillActionDefinition Build(SkillActionBuildContext b) => Define("test", Run);
        }

        private readonly List<ScriptableObject> _assets = new();
        private T New<T>() where T : ScriptableObject
        {
            var asset = ScriptableObject.CreateInstance<T>(); _assets.Add(asset); return asset;
        }

        [TearDown] public void TearDown() { foreach (var a in _assets) UnityEngine.Object.DestroyImmediate(a); _assets.Clear(); }

        [TestCase(true)] [TestCase(false)]
        public void TargetGatePrecedesEveryPaymentAndRechecksCurrentBoard(bool automatic)
        {
            var a = New<GameplayAbilityAsset>(); a.autoCommit = automatic;
            var cost = New<GameplayEffectAsset>();
            using (var data = new SerializedObject(cost))
            {
                var mods = data.FindProperty("modifiers"); mods.arraySize = 1;
                var m = mods.GetArrayElementAtIndex(0); m.FindPropertyRelative("targetAttributeId").intValue = 1;
                m.FindPropertyRelative("magnitude.constant").floatValue = -2; data.ApplyModifiedPropertiesWithoutUndo();
            }
            using (var data = new SerializedObject(a))
            { data.FindProperty("cost").objectReferenceValue = cost; data.ApplyModifiedPropertiesWithoutUndo(); }
            Pair observed = null;
            a.activationActions = new SkillAction[] { new CommitAbilityAction(), new Act { Run = c => observed = (Pair)c.Input } };
            var owner = new AbilitySystemComponent(); var mana = owner.Attributes.Add(new AttributeId(1), 100);
            var board = new Board(); var services = new SkillUnitServices(); services.Set<ISkillCastValidator>(board);
            var runner = new SkillRunner(owner, services); var spec = runner.Grant(a); int activated = 0, committed = 0;
            owner.OnAbilityActivated += _ => activated++; owner.OnAbilityCommitted += _ => committed++;
            for (int from = -1; from <= 3; from++)
            for (int to = -1; to <= 3; to++)
            foreach (bool lockAfterPreview in new[] { false, true })
            {
                board.Locked = false; var pair = new Pair(from, to); var input = default(SkillCastTarget).WithInput(pair);
                bool legal = from >= 0 && from < 3 && to >= 0 && to < 3 && from != to;
                float before = mana.BaseValue; int version = spec.ActivationVersion; observed = null;
                Assert.AreEqual(legal, runner.CanCastAt(a, input).Succeeded);
                board.Locked = lockAfterPreview;
                bool ok = legal && !lockAfterPreview;
                Assert.AreEqual(ok, runner.TryCast(a, input).Succeeded);
                Assert.AreSame(ok ? pair : null, observed); Assert.AreEqual(before - (ok ? 2 : 0), mana.BaseValue);
                Assert.AreEqual(version + (ok ? 1 : 0), spec.ActivationVersion);
                Assert.AreEqual(spec.ActivationVersion, activated); Assert.AreEqual(activated, committed);
                Assert.AreEqual(0, owner.ActiveTaskCount); Assert.AreEqual(0, owner.Effects.Count);
            }
        }

        [TestCase(0)] [TestCase(1)] [TestCase(2)] [TestCase(3)]
        public void OrderedPointBranchesSurviveNestedQueriesAndStopOnCancel(int limit)
        {
            var seen = new List<int>(); var a = New<GameplayAbilityAsset>(); var owner = new AbilitySystemComponent();
            var services = new SkillUnitServices(); services.Set<ISkillPointSource>(new Board());
            var input = new Pair(0, 2); var original = new AbilitySystemComponent(); int inner = 0, after = 0;
            var nested = new SelectPointsAction { sourceKey = "inner", actions = new SkillAction[] { new Act { Run = c =>
            { Assert.AreEqual(9, c.Services.RequireTargetPosition().x); inner++; } } } };
            var point = new Act { Run = c =>
            {
                Assert.IsNull(c.Target); Assert.AreSame(input, c.Input);
                seen.Add((int)c.Services.RequireTargetPosition().x);
                if (seen.Count == limit) c.Source.CancelAbility(c.Ability);
            } };
            a.activationActions = new SkillAction[] {
                new SelectPointsAction { sourceKey = "empty", actions = new SkillAction[] { new Act { Run = _ => Assert.Fail() } } },
                new SelectPointsAction { sourceKey = "outer", actions = new SkillAction[] { nested, point } },
                new Act { Run = c => { Assert.AreSame(original, c.Target); Assert.AreEqual(42, c.Services.RequireTargetPosition().x); after++; } } };
            var runner = new SkillRunner(owner, services); runner.Grant(a);
            runner.TryCast(a, new SkillCastTarget(original, point: Vector3.right * 42).WithInput(input));
            int length = limit == 0 ? 3 : limit;
            CollectionAssert.AreEqual(new ArraySegment<int>(new[] { 0, 1, 0 }, 0, length), seen);
            Assert.AreEqual(length, inner); Assert.AreEqual(limit == 0 ? 1 : 0, after);
        }

        [TestCase(false)] [TestCase(true)]
        public void RecycledTargetCannotBecomeNewOccupant(bool recycleDuringActivation)
        {
            var a = New<GameplayAbilityAsset>(); var owner = new AbilitySystemComponent(); var target = new AbilitySystemComponent();
            var input = new SkillCastTarget(target); var runner = new SkillRunner(owner);
            int actions = 0; a.activationActions = new SkillAction[] { new Act { Run = c => { Assert.IsNull(c.Target); actions++; } } };
            var spec = runner.Grant(a);
            if (recycleDuringActivation) owner.OnAbilityActivated += _ => target.Clear();
            else target.Clear();
            Assert.AreEqual(recycleDuringActivation, runner.CanCastAt(a, input).Succeeded);
            Assert.AreEqual(recycleDuringActivation, runner.TryCast(a, input.WithInput(null)).Succeeded);
            Assert.AreEqual(recycleDuringActivation ? 1 : 0, actions); Assert.AreEqual(actions, spec.ActivationVersion);
        }

        [Test] public void ServiceCopiesAreIsolatedRegardlessOfWriterOrder()
        {
            for (int order = 0; order < 64; order++)
            {
                var services = new SkillUnitServices(); var initial = new Pair(0, 0);
                services.Set(initial); var owner = new AbilitySystemComponent();
                var a = owner.GrantAbility(new GameplayAbilityDefinition()); owner.TryActivateAbility(a);
                var root = new SkillExecutionContext(null, a, default, a.EvaluationContext, services);
                var contexts = new SkillUnitServices[] { services, root.Services, root.WithPoint(Vector3.zero).Services, root.WithTarget(null).Services };
                var model = new[] { initial, initial, initial, initial };
                for (int step = 0; step < 3; step++)
                {
                    int writer = (order >> (2 * step)) & 3;
                    var value = step == 1 ? null : new Pair(step, writer);
                    model[writer] = value; contexts[writer].Set(value);
                    for (int i = 0; i < 4; i++) Assert.AreSame(model[i], contexts[i].Get<Pair>(), $"order={order}, step={step}, reader={i}");
                }
            }
        }

        [Test] public void BoundNumbersValidateEveryLevel()
        {
            var skill = New<GameplayAbilityAsset>();
            var p = new SkillParameter { kind = SkillParameterKind.Float, defaultValue = 2, levels = new float[3] };
            skill.parameters = new[] { p };
            var binding = new SkillNumber { parameterId = p.Id, coefficient = 2 };
            var builder = new SkillActionBuildContext(skill);
            var samples = new[] { 0f, 1.5f, 4f, -1f, float.NaN };
            foreach (float x in samples) foreach (float y in samples) foreach (float z in samples)
            {
                p.levels[0] = x; p.levels[1] = y; p.levels[2] = z;
                bool Valid(float v) => v >= 0f && v <= 2f && 2 * v == Mathf.Floor(2 * v);
                if (Valid(x) && Valid(y) && Valid(z)) Assert.DoesNotThrow(() => builder.Number(binding, 0, 4, true));
                else Assert.Throws<InvalidOperationException>(() => builder.Number(binding, 0, 4, true));
            }
        }

        [Test] public void TopKMatchesUniqueEligibleUnitsAndOnlyReportsRealOverflow()
        {
            var owner = new AbilitySystemComponent(); var a = owner.GrantAbility(new GameplayAbilityDefinition());
            owner.TryActivateAbility(a);
            var c = new SkillExecutionContext(null, a, default, a.EvaluationContext, null);
            var units = Enumerable.Range(0, 5).Select(_ => new AbilitySystemComponent()).ToArray();
            for (int seed = 0; seed < 256; seed++)
            {
                var rng = new System.Random(seed); int capacity = rng.Next(5), k = rng.Next(1, 6);
                var buffer = new TargetQueryBuffer(capacity);
                var output = new SkillTargetResults(c, new TargetQuery { kind = TargetQueryKind.Project, maxTargets = k }.Build(), buffer);
                var best = new Dictionary<int, int>();
                for (int step = 0; step < 24; step++)
                {
                    int id = rng.Next(6), distance = rng.Next(5) * 8 + id; // no ties between distinct units
                    output.AddNearest(id == 5 ? owner : units[id], null, null, distance);
                    if (id != 5 && (!best.TryGetValue(id, out int prev) || distance < prev)) best[id] = distance;
                    var expected = best.OrderBy(pair => pair.Value).Take(Math.Min(k, capacity)).Select(pair => units[pair.Key]).ToArray();
                    Assert.AreEqual(expected.Length, buffer.Count, $"seed={seed}, step={step}");
                    for (int i = 0; i < expected.Length; i++) Assert.AreSame(expected[i], buffer.Units[i]);
                    Assert.AreEqual(capacity <= k && best.Count > capacity, buffer.Saturated, $"seed={seed}, step={step}");
                }
            }
        }
    }
}
