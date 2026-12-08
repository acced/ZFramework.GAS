using GameplayTags;
using System;
using System.Buffers;
using System.Collections.Generic;

namespace ZFramework.GAS
{
    /// <summary>实体的 GAS 门面：属性、标签、生效效果、已授予能力与任务的统一入口。</summary>
    public sealed class AbilitySystemComponent
    {
        private readonly List<GameplayAbilitySpec> _abilities = new();
        private readonly List<GameplayAbilitySpec> _activeAbilities = new();
        private readonly GameplayTaskHost _tasks = new(ownsAbilityTasks: true);
        private bool _clearing, _ticking;

        public AttributeSet Attributes { get; }
        public GameplayTagCountContainer OwnedTags { get; }
        public GameplayEffectContainer Effects { get; }
        public GameplayEventChannel Events { get; } = new();
        public int Generation { get; private set; }
        public AbilitySourceIdentity SourceIdentity { get; private set; }
        public GameplayCueRouter CueRouter { get; }

        public event Action<GameplayAbilitySpec> OnAbilityActivated;
        public event Action<GameplayAbilitySpec> OnAbilityCommitted;
        public event Action<GameplayAbilitySpec, bool> OnAbilityEnded;

        public AbilitySystemComponent(int attributeCapacity = 0, GameplayCueRouter cueRouter = null)
        {
            SourceIdentity = new AbilitySourceIdentity(this);
            Attributes = new AttributeSet(attributeCapacity);
            OwnedTags = new GameplayTagCountContainer();
            CueRouter = cueRouter;
            Effects = new GameplayEffectContainer(Attributes, OwnedTags, cueRouter, this);
        }

        public void Tick(float deltaTime)
        {
            if (_ticking) throw new InvalidOperationException("ASC.Tick cannot be called reentrantly.");
            _ticking = true;
            try
            {
                _tasks.CurrentTask = null;
                Effects.Tick(deltaTime);
                _tasks.Tick(deltaTime);
                if (_tasks.NeedsIdleSweep) SweepIdleAbilities();
            }
            finally { _ticking = false; }
        }

        private void SweepIdleAbilities()
        {
            while (_tasks.NeedsIdleSweep)
            {
                _tasks.NeedsIdleSweep = false;
                for (int i = _activeAbilities.Count - 1; i >= 0; i--)
                {
                    if (i >= _activeAbilities.Count) { i = _activeAbilities.Count; continue; }
                    if (_activeAbilities[i] is { AutoEndWhenIdle: true, IsActive: true, ActiveOwnedTasks: 0 } s)
                        EndAbility(s);
                }
            }
        }

        private void EnsureOwned(GameplayAbilitySpec spec)
        {
            if (spec == null || !ReferenceEquals(spec.Owner, this))
                throw new ArgumentException("Unknown grant.", nameof(spec));
        }

        public GameplayAbilityTask CurrentTask => _tasks.CurrentTask;
        public int ActiveTaskCount => _tasks.Count;
        public GameplayAbilityTask GetActiveTask(int index) => _tasks[index];
        public int GrantedAbilityCount => _abilities.Count;
        public GameplayAbilitySpec GetGrantedAbility(int index) => _abilities[index];

        public void StartTask(GameplayAbilitySpec spec, GameplayAbilityTask task)
        {
            EnsureOwned(spec);
            if (_clearing || !spec.IsGranted || !spec.IsActive) throw new InvalidOperationException("Cannot start a task outside an active ability.");
            _tasks.Start(spec, task);
        }

        public GameplayAbilitySpec GrantAbility(GameplayAbilityDefinition definition, int level = 1)
        {
            var spec = new GameplayAbilitySpec(definition ?? throw new ArgumentNullException(nameof(definition)), this, level, _abilities.Count);
            _abilities.Add(spec);
            return spec;
        }

        public bool RemoveAbility(GameplayAbilitySpec spec)
        {
            if (spec == null || !ReferenceEquals(spec.Owner, this) || !spec.IsGranted) return false;
            int slot = spec.GrantSlot, last = _abilities.Count - 1;
            if (slot != last) { var moved = _abilities[last]; _abilities[slot] = moved; moved.GrantSlot = slot; }
            _abilities.RemoveAt(last);
            spec.GrantSlot = -1;
            spec.IsGranted = false;
            DeactivateInternal(spec, cancelled: true);
            return true;
        }

        public void UpdateAbilityDefinition(GameplayAbilitySpec spec, GameplayAbilityDefinition definition)
        {
            if (spec == null || !ReferenceEquals(spec.Owner, this) || !spec.IsGranted)
                throw new ArgumentException("Unknown grant.", nameof(spec));
            if (spec.IsActive) throw new InvalidOperationException("Cannot replace an executing definition.");
            spec.Definition = definition ?? throw new ArgumentNullException(nameof(definition));
            if (spec.CommittedCooldown != null && !ReferenceEquals(spec.CommittedCooldown, spec.Definition.Cooldown) && !Effects.Find(spec.CommittedCooldown).IsValid)
                spec.CommittedCooldown = null;
        }

        public EffectApplicationResult ApplyEffectToSelf(GameplayEffectDefinition definition, EffectEvaluationContext context = null)
            => Effects.Apply(new GameplayEffectSpec(definition, Attributes, this, context));

        public EffectApplicationResult ApplyEffectToTarget(AbilitySystemComponent target, GameplayEffectDefinition definition, EffectEvaluationContext context = null)
            => target.Effects.Apply(new GameplayEffectSpec(definition, Attributes, this, context));

        public AbilityActivationCheck TryActivateAbility(GameplayAbilitySpec spec, EffectEvaluationContext context = null, bool autoCommit = true)
        {
            EnsureOwned(spec);
            context ??= spec.DefaultContext;
            if (autoCommit) return Commit(spec, context, activate: true);

            AbilityActivationCheck check = CheckGates(spec);
            if (!check.Succeeded) return check;
            int generation = Generation;
            spec.Committing = true;
            try
            {
                check = CheckCost(spec.Definition.Cost, context);
                if (!check.Succeeded) return check;
                if (generation != Generation || _clearing || !spec.IsGranted || spec.IsActive)
                    return new AbilityActivationCheck(AbilityActivationResult.Inactive, "技能在激活期间结束");
                return Activate(spec, context) ? default : new AbilityActivationCheck(AbilityActivationResult.Inactive, "技能在激活期间结束");
            }
            finally { spec.Committing = false; }
        }

        public AbilityActivationCheck CommitAbility(GameplayAbilitySpec spec, int activationVersion)
        {
            EnsureOwned(spec);
            return spec.ActivationVersion == activationVersion
                ? Commit(spec, spec.EvaluationContext, activate: false)
                : new AbilityActivationCheck(AbilityActivationResult.Inactive, "施放版本已结束");
        }

        public AbilityActivationCheck CheckActivation(GameplayAbilitySpec spec, EffectEvaluationContext context = null)
        {
            AbilityActivationCheck check = CheckGates(spec);
            return check.Succeeded ? CheckCost(spec.Definition.Cost, context ?? spec.DefaultContext) : check;
        }

        public AbilityActivationCheck CheckCommit(GameplayAbilitySpec spec)
        {
            AbilityActivationCheck check = CheckCommitGates(spec);
            return check.Succeeded && !spec.IsCommitted ? CheckCost(spec.Definition.Cost, spec.EvaluationContext) : check;
        }

        private AbilityActivationCheck Commit(GameplayAbilitySpec spec, EffectEvaluationContext context, bool activate)
        {
            AbilityActivationCheck check = activate ? CheckGates(spec) : CheckCommitGates(spec);
            if (!check.Succeeded || (!activate && spec.IsCommitted)) return check;

            int generation = Generation, initialVersion = spec.ActivationVersion;
            spec.Committing = true;
            try
            {
                GameplayEffectDefinition cost = spec.Definition.Cost, cooldown = spec.Definition.Cooldown;
                if (cost == null && cooldown == null)
                {
                    if (activate && !Activate(spec, context)) return CompleteCommit(spec, spec.ActivationVersion);
                    spec.IsCommitted = true;
                    int version = spec.ActivationVersion;
                    OnAbilityCommitted?.Invoke(spec);
                    return CompleteCommit(spec, version);
                }
                int costCount = cost?.Modifiers.Length ?? 0, cdCount = cooldown?.Modifiers.Length ?? 0, total = costCount + cdCount;
                if (total == 0)
                {
                    GameplayEffectSpec costSpec = cost == null ? default : new GameplayEffectSpec(cost, Attributes, this, context: context);
                    GameplayEffectSpec cdSpec = cooldown == null ? default : new GameplayEffectSpec(cooldown, Attributes, this, context: context);
                    float duration = cooldown != null ? cdSpec.ResolveDuration(Attributes) : 0f;
                    float period = cooldown != null ? cdSpec.ResolvePeriod(Attributes) : 0f;
                    return FinalizeCommit(spec, context, activate, generation, initialVersion, cost, costSpec, default, cooldown, cdSpec, default, duration, period);
                }

                float[] rented = null;
                Span<float> values = total <= 128 ? stackalloc float[total] : (rented = ArrayPool<float>.Shared.Rent(total));
                try
                {
                    GameplayEffectSpec costSpec = cost == null ? default : new GameplayEffectSpec(cost, Attributes, this, context: context);
                    GameplayEffectSpec cdSpec = cooldown == null ? default : new GameplayEffectSpec(cooldown, Attributes, this, context: context);
                    Span<float> costValues = values.Slice(0, costCount), cdValues = values.Slice(costCount, cdCount);

                    for (int i = 0; i < costCount; i++) costValues[i] = costSpec.Resolve(cost.Modifiers[i].Magnitude, Attributes);
                    check = CheckCost(cost, costValues);
                    if (!check.Succeeded) return check;

                    for (int i = 0; i < cdCount; i++) cdValues[i] = cdSpec.Resolve(cooldown.Modifiers[i].Magnitude, Attributes);
                    float duration = cooldown != null ? cdSpec.ResolveDuration(Attributes) : 0f;
                    float period = cooldown != null ? cdSpec.ResolvePeriod(Attributes) : 0f;
                    return FinalizeCommit(spec, context, activate, generation, initialVersion, cost, costSpec, costValues, cooldown, cdSpec, cdValues, duration, period);
                }
                finally { if (rented != null) ArrayPool<float>.Shared.Return(rented); }
            }
            finally { spec.Committing = false; }
        }

        private AbilityActivationCheck FinalizeCommit(GameplayAbilitySpec spec, EffectEvaluationContext context, bool activate,
            int generation, int initialVersion,
            GameplayEffectDefinition cost, in GameplayEffectSpec costSpec, ReadOnlySpan<float> costValues,
            GameplayEffectDefinition cooldown, in GameplayEffectSpec cdSpec, ReadOnlySpan<float> cdValues,
            float duration, float period)
        {
            if (generation != Generation || _clearing || !spec.IsGranted)
                return new AbilityActivationCheck(AbilityActivationResult.Inactive, "技能在提交期间结束");
            if (activate)
            {
                if (spec.IsActive || !Activate(spec, context)) return CompleteCommit(spec, spec.ActivationVersion);
            }
            else if (!spec.IsActive || spec.IsCommitted || spec.ActivationVersion != initialVersion)
            {
                return CompleteCommit(spec, initialVersion);
            }
            spec.IsCommitted = true;
            int version = spec.ActivationVersion;
            if (cost != null) Effects.ApplyResolved(costSpec, costValues, 0f, 0f);
            if (generation != Generation) return CompleteCommit(spec, version);
            if (cooldown != null) { spec.CommittedCooldown = cooldown; Effects.ApplyResolved(cdSpec, cdValues, duration, period); }
            if (generation == Generation && spec.ActivationVersion == version && spec.IsActive && spec.IsGranted)
                OnAbilityCommitted?.Invoke(spec);
            return CompleteCommit(spec, version);
        }

        private static AbilityActivationCheck CompleteCommit(GameplayAbilitySpec spec, int version)
            => spec.ActivationVersion == version && spec.IsActive && spec.IsGranted
                ? default : new AbilityActivationCheck(AbilityActivationResult.Inactive, "技能在提交期间结束");

        private bool Activate(GameplayAbilitySpec spec, EffectEvaluationContext context)
        {
            CancelAbilitiesWithTags(spec.Definition.CancelAbilitiesWithTags);
            if (_clearing || !spec.IsGranted || spec.IsActive) return false;
            spec.EvaluationContext = context;
            spec.ActivationVersion++;
            spec.ActiveOwnedTasks = 0;
            spec.AutoEndWhenIdle = false;
            spec.IsActive = true;
            spec.IsCommitted = false;
            spec.ActiveSlot = _activeAbilities.Count;
            _activeAbilities.Add(spec);
            GameplayTagSet tags = spec.Definition.ActivationOwnedTags;
            for (int i = 0; i < tags.Count && spec.IsActive; i++) { spec.OwnedTagCount++; OwnedTags.AddTag(tags[i]); }
            if (spec.IsActive) OnAbilityActivated?.Invoke(spec);
            return spec.IsActive;
        }

        private AbilityActivationCheck CheckCost(GameplayEffectDefinition cost, EffectEvaluationContext context)
        {
            int count = cost?.Modifiers.Length ?? 0;
            if (count == 0) return default;
            var effect = new GameplayEffectSpec(cost, Attributes, this, context: context);
            float[] rented = null;
            Span<float> values = count <= 128 ? stackalloc float[count] : (rented = ArrayPool<float>.Shared.Rent(count));
            try
            {
                for (int i = 0; i < count; i++) values[i] = effect.Resolve(cost.Modifiers[i].Magnitude, Attributes);
                return CheckCost(cost, values);
            }
            finally { if (rented != null) ArrayPool<float>.Shared.Return(rented); }
        }

        private AbilityActivationCheck CheckGates(GameplayAbilitySpec spec)
        {
            EnsureOwned(spec);
            if (_clearing || !spec.IsGranted) return new AbilityActivationCheck(AbilityActivationResult.Inactive, "技能已被撤销");
            if (spec.IsActive || spec.Committing) return new AbilityActivationCheck(AbilityActivationResult.AlreadyActive, "技能正在执行");

            GameplayAbilityDefinition d = spec.Definition;
            if (!d.ActivationRequirements.Matches(OwnedTags))
            {
                for (int i = 0; i < d.ActivationRequiredTags.Count; i++)
                    if (!OwnedTags.HasTag(d.ActivationRequiredTags[i]))
                        return new AbilityActivationCheck(AbilityActivationResult.Blocked, "缺少必需标签", d.ActivationRequiredTags[i]);
                for (int i = 0; i < d.ActivationBlockedTags.Count; i++)
                    if (OwnedTags.HasTag(d.ActivationBlockedTags[i]))
                        return new AbilityActivationCheck(AbilityActivationResult.Blocked, "被标签阻止", d.ActivationBlockedTags[i]);
            }
            return CheckPaymentGates(spec);
        }

        private AbilityActivationCheck CheckCommitGates(GameplayAbilitySpec spec)
        {
            EnsureOwned(spec);
            if (_clearing || !spec.IsActive) return new AbilityActivationCheck(AbilityActivationResult.Inactive, "技能未激活");
            if (spec.IsCommitted) return default;
            if (spec.Committing) return new AbilityActivationCheck(AbilityActivationResult.AlreadyActive, "技能正在提交");
            return CheckPaymentGates(spec);
        }

        private AbilityActivationCheck CheckPaymentGates(GameplayAbilitySpec spec)
        {
            if (spec.IsOnCooldown) return new AbilityActivationCheck(AbilityActivationResult.OnCooldown, "技能冷却中", amount: spec.CooldownRemaining);
            GameplayEffectDefinition cost = spec.Definition.Cost, cd = spec.Definition.Cooldown;
            return (cost != null && !cost.ApplicationRequirements.Matches(OwnedTags)) ||
                   (cd != null && !cd.ApplicationRequirements.Matches(OwnedTags))
                ? new AbilityActivationCheck(AbilityActivationResult.Blocked, "消耗或冷却效果被标签阻止") : default;
        }

        public bool EndAbility(GameplayAbilitySpec spec, bool cancelled = false)
        {
            if (spec == null || !ReferenceEquals(spec.Owner, this) || !spec.IsActive) return false;
            DeactivateInternal(spec, cancelled);
            return true;
        }

        public bool CancelAbility(GameplayAbilitySpec spec) => EndAbility(spec, cancelled: true);

        public int CancelAbilitiesWithTags(in GameplayTagSet tags) => tags.IsEmpty ? 0 : CancelMatching(tags, all: false);

        public int CancelAllAbilities() => CancelMatching(default, all: true);

        private int CancelMatching(in GameplayTagSet tags, bool all)
        {
            int count = _activeAbilities.Count;
            if (count == 0) return 0;
            if (count == 1)
            {
                GameplayAbilitySpec s = _activeAbilities[0];
                return (all || s.Definition.AbilityTags.HasAnyMatching(tags)) && EndAbility(s, true) ? 1 : 0;
            }
            int cancelled = 0;
            var snapshot = ArrayPool<(GameplayAbilitySpec spec, int version)>.Shared.Rent(count);
            for (int i = 0; i < count; i++) { var s = _activeAbilities[i]; snapshot[i] = (s, s.ActivationVersion); }
            try
            {
                for (int i = count - 1; i >= 0; i--)
                {
                    var (s, v) = snapshot[i];
                    if (s.ActivationVersion == v && s.IsActive && (all || s.Definition.AbilityTags.HasAnyMatching(tags)) && EndAbility(s, true))
                        cancelled++;
                }
            }
            finally { ArrayPool<(GameplayAbilitySpec, int)>.Shared.Return(snapshot, clearArray: true); }
            return cancelled;
        }

        public void Clear()
        {
            if (_clearing) return;
            _clearing = true;
            try
            {
                Generation++;
                SourceIdentity = new AbilitySourceIdentity(this);
                while (_activeAbilities.Count > 0) EndAbility(_activeAbilities[_activeAbilities.Count - 1], true);
                for (int i = 0; i < _abilities.Count; i++) { _abilities[i].IsGranted = false; _abilities[i].GrantSlot = -1; }
                _abilities.Clear();
                _tasks.Clear();
                Effects.Clear();
                OwnedTags.Clear();
                Events.Clear();
            }
            finally { _clearing = false; }
        }

        private AbilityActivationCheck CheckCost(GameplayEffectDefinition cost, ReadOnlySpan<float> values)
        {
            if (cost == null) return default;
            ReadOnlySpan<EffectModifier> mods = cost.Modifiers;
            for (int i = 0; i < mods.Length; i++)
            {
                AttributeId target = mods[i].Target;
                if (!Attributes.TryGet(target, out GameplayAttribute attr))
                    return new AbilityActivationCheck(AbilityActivationResult.InvalidConfiguration, "缺少消耗属性", attribute: target);

                bool seen = false;
                for (int prev = 0; prev < i; prev++)
                    if (mods[prev].Target == target) { seen = true; break; }
                if (seen) continue;

                float nextBase = attr.BaseValue, nextCurrent = attr.CurrentValue;
                bool hasOverride = false;
                for (int k = i; k < mods.Length; k++)
                {
                    if (mods[k].Target != target) continue;
                    ModifierOperation op = mods[k].Operation;
                    float v = values[k];
                    if (!float.IsFinite(v) || (op == ModifierOperation.Divide && v == 0f))
                        return new AbilityActivationCheck(AbilityActivationResult.InvalidConfiguration, "消耗数值无效或除零", attribute: target);
                    float candidate = GameplayEffectContainer.StepBase(nextBase, op, v, 1);
                    if (k > i && candidate == nextBase) continue;
                    if (!attr.TryPreviewCurrentValue(candidate, out nextCurrent, out float bad, out hasOverride))
                        return bad < 0f
                            ? new AbilityActivationCheck(AbilityActivationResult.CannotAfford, "资源不足", attribute: target, amount: float.PositiveInfinity)
                            : new AbilityActivationCheck(AbilityActivationResult.InvalidConfiguration, "消耗计算溢出或为非有限值", attribute: target);
                    nextBase = candidate;
                }
                if (hasOverride)
                {
                    float overCur = attr.CurrentValue;
                    for (int k = i; k < mods.Length; k++)
                    {
                        if (mods[k].Target != target) continue;
                        overCur = GameplayEffectContainer.StepBase(overCur, mods[k].Operation, values[k], 1);
                        if (!float.IsFinite(overCur))
                            return overCur < 0f
                                ? new AbilityActivationCheck(AbilityActivationResult.CannotAfford, "资源不足", attribute: target, amount: float.PositiveInfinity)
                                : new AbilityActivationCheck(AbilityActivationResult.InvalidConfiguration, "消耗计算溢出或为非有限值", attribute: target);
                    }
                    if (overCur < 0f)
                        return new AbilityActivationCheck(AbilityActivationResult.CannotAfford, "资源不足", attribute: target, amount: -overCur);
                }
                if (nextCurrent < 0f)
                    return new AbilityActivationCheck(AbilityActivationResult.CannotAfford, "资源不足", attribute: target, amount: -nextCurrent);
            }
            return default;
        }

        private void DeactivateInternal(GameplayAbilitySpec spec, bool cancelled)
        {
            if (!spec.IsActive) return;
            int version = spec.ActivationVersion;
            spec.IsActive = false;
            spec.AutoEndWhenIdle = false;
            int slot = spec.ActiveSlot, last = _activeAbilities.Count - 1;
            if (slot != last) { var moved = _activeAbilities[last]; _activeAbilities[slot] = moved; moved.ActiveSlot = slot; }
            _activeAbilities.RemoveAt(last);
            spec.ActiveSlot = -1;
            GameplayTagSet tags = spec.Definition.ActivationOwnedTags;
            int count = spec.OwnedTagCount;
            spec.OwnedTagCount = 0;
            for (int i = 0; i < count; i++) OwnedTags.RemoveTag(tags[i]);
            _tasks.Cancel(spec, version);
            OnAbilityEnded?.Invoke(spec, cancelled);
        }
    }
}
