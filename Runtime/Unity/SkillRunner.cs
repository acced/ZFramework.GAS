using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace ZFramework.GAS.Unity
{
    /// <summary>显式授予与唯一施放入口；宿主控制 Tick 与取消。</summary>
    public sealed class SkillRunner
    {
        private readonly AbilitySystemComponent _owner;
        private readonly SkillUnitServices _services;
        private readonly Dictionary<GameplayAbilityAsset, Entry> _skills = new();

        private sealed class Prepared
        {
            public EffectEvaluationContext Values;
            public SkillExecutionContext Context;
            public ConditionalWeakTable<EffectEvaluationContext, Prepared> Casts;
        }

        private sealed class Entry
        {
            public GameplayAbilitySpec Spec;
            public SkillActionDefinition[] Actions;
            public bool AutoCommit;
            public Prepared Default;
        }

        public AbilitySystemComponent Owner => _owner;
        public SkillUnitServices Services => _services;
        public event Action<SkillExecutionContext> CastStarted;
        public event Action<GameplayAbilityAsset> Revoked;

        public SkillRunner(AbilitySystemComponent owner, SkillUnitServices services = null)
        {
            _owner = owner ?? throw new ArgumentNullException(nameof(owner));
            _services = services;
        }

        public GameplayAbilitySpec Grant(GameplayAbilityAsset asset, int level = 1)
        {
            if (asset == null) throw new ArgumentNullException(nameof(asset));
            if (!_skills.TryGetValue(asset, out Entry entry)) _skills.Add(asset, entry = new Entry());
            Refresh(asset, entry);
            entry.Spec.Level = level;
            entry.Default = null;
            Prepare(asset, entry, null);
            return entry.Spec;
        }

        private void Refresh(GameplayAbilityAsset asset, Entry entry)
        {
            GameplayAbilityDefinition def = asset.Definition;
            SkillActionDefinition[] actions = asset.BuildActions();
            if (entry.Spec?.IsGranted != true) entry.Spec = _owner.GrantAbility(def);
            else if (!ReferenceEquals(entry.Spec.Definition, def)) _owner.UpdateAbilityDefinition(entry.Spec, def);
            if (!ReferenceEquals(entry.Actions, actions)) entry.Default = null;
            entry.Actions = actions;
            entry.AutoCommit = asset.autoCommit;
        }

        private static Prepared Prepare(GameplayAbilityAsset asset, Entry entry, EffectEvaluationContext values)
        {
            int level = Math.Max(1, entry.Spec.Level);
            if (entry.Default == null || entry.Default.Values.Level != level)
            {
                var def = new EffectEvaluationContext(level, asset.ResolveParameters(level));
                entry.Default = new Prepared { Values = def };
                entry.Spec.PreparedDefaultContext = def;
            }
            if (values == null) return entry.Default;
            var casts = entry.Default.Casts ??= new ConditionalWeakTable<EffectEvaluationContext, Prepared>();
            if (!casts.TryGetValue(values, out Prepared prepared)) casts.Add(values, prepared = new Prepared { Values = values });
            return prepared;
        }

        public AbilityActivationCheck CanCast(GameplayAbilityAsset asset, EffectEvaluationContext values = null)
            => Preview(asset, default, values, checkTarget: false);

        /// <summary>Preview the same project input gate used by TryCast, without activating or committing.</summary>
        public AbilityActivationCheck CanCastAt(GameplayAbilityAsset asset, SkillCastTarget target, EffectEvaluationContext values = null)
            => Preview(asset, in target, values, checkTarget: true);

        private AbilityActivationCheck Preview(GameplayAbilityAsset asset, in SkillCastTarget target, EffectEvaluationContext values, bool checkTarget)
            => asset != null && _skills.TryGetValue(asset, out Entry entry)
                ? Evaluate(asset, entry, in target, values, checkTarget, false, out _)
                : new AbilityActivationCheck(AbilityActivationResult.Inactive, "技能未授予");

        private AbilityActivationCheck Evaluate(GameplayAbilityAsset asset, Entry entry, in SkillCastTarget target,
            EffectEvaluationContext values, bool checkTarget, bool activate, out Prepared prepared)
        {
            prepared = null;
            if (entry.Spec.IsActive || !entry.Spec.IsGranted) return _owner.CheckActivation(entry.Spec);
#if UNITY_EDITOR
            Refresh(asset, entry);
#endif
            prepared = Prepare(asset, entry, values);
            if (checkTarget)
            {
                if (!target.IsCurrent) return new AbilityActivationCheck(AbilityActivationResult.Blocked, "目标单位已回收");
                if (_services?.Get<ISkillCastValidator>() is { } rule)
                {
                    var check = rule.Check(asset, entry.Spec, in target, prepared.Values);
                    if (!check.Succeeded) return check;
                }
            }
            return activate ? _owner.TryActivateAbility(entry.Spec, prepared.Values, entry.AutoCommit)
                : _owner.CheckActivation(entry.Spec, prepared.Values);
        }

        public AbilityActivationCheck TryCast(GameplayAbilityAsset asset, SkillCastTarget target = default, EffectEvaluationContext values = null)
        {
            Entry entry = _skills[asset];
            AbilityActivationCheck result = Evaluate(asset, entry, in target, values, true, true, out Prepared prepared);
            if (!result.Succeeded) return result;
            GameplayAbilitySpec spec = entry.Spec;

            SkillExecutionContext execution = prepared.Context;
            if (execution == null || !execution.Reusable)
                prepared.Context = execution = new SkillExecutionContext(asset, spec, target, prepared.Values, _services);
            else execution.Reset(target, _services);

            execution.BindActivation();
            execution.Retain();
            try
            {
                try
                {
                    execution.Execute(entry.Actions);
                    if (execution.IsCastActive) CastStarted?.Invoke(execution);
                    if (execution.IsCastActive)
                    {
                        if (spec.ActiveOwnedTasks == 0) { execution.Status = "完成"; _owner.EndAbility(spec); }
                        else spec.AutoEndWhenIdle = true;
                    }
                    return result;
                }
                catch (Exception primary)
                {
                    if (execution.IsCastActive)
                    {
                        if (spec.ActiveOwnedTasks == 0)
                        {
                            execution.Status = "已取消";
                            try { _owner.EndAbility(spec, cancelled: true); }
                            catch (Exception cleanup)
                            {
                                if (!primary.Data.IsReadOnly) primary.Data["SkillCleanupException"] = cleanup;
                            }
                        }
                        else spec.AutoEndWhenIdle = true;
                    }
                    throw;
                }
            }
            finally { execution.Release(); }
        }

        public GameplayAbilitySpec GetSpec(GameplayAbilityAsset asset)
            => asset != null && _skills.TryGetValue(asset, out Entry entry) && entry.Spec.IsGranted ? entry.Spec : null;

        public bool Revoke(GameplayAbilityAsset asset)
        {
            if (asset == null || !_skills.Remove(asset, out Entry entry)) return false;
            _owner.RemoveAbility(entry.Spec);
            Revoked?.Invoke(asset);
            return true;
        }
    }
}
