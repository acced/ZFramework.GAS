using System;
using System.Globalization;

namespace ZFramework.GAS
{
    public readonly struct ActiveGameplayEffectHandle : IEquatable<ActiveGameplayEffectHandle>
    {
        internal readonly long Value;
        internal ActiveGameplayEffectHandle(long value) => Value = value;
        public bool IsValid => Value != 0;
        public bool Equals(ActiveGameplayEffectHandle other) => Value == other.Value;
        public override bool Equals(object obj) => obj is ActiveGameplayEffectHandle other && Value == other.Value;
        public override int GetHashCode() => Value.GetHashCode();
        public override string ToString() => Value.ToString(CultureInfo.InvariantCulture);
        public static bool operator ==(ActiveGameplayEffectHandle left, ActiveGameplayEffectHandle right) => left.Value == right.Value;
        public static bool operator !=(ActiveGameplayEffectHandle left, ActiveGameplayEffectHandle right) => left.Value != right.Value;
    }

    public readonly struct ActiveGameplayEffectInfo
    {
        public readonly ActiveGameplayEffectHandle Handle;
        public readonly GameplayEffectDefinition Definition;
        public readonly object Source;
        public readonly int StackCount;
        public readonly float RemainingTime, Duration, Period;

        internal ActiveGameplayEffectInfo(ActiveGameplayEffectHandle handle, GameplayEffectDefinition definition,
            object source, int stackCount, float remainingTime, float duration, float period)
        {
            Handle = handle; Definition = definition; Source = source; StackCount = stackCount;
            RemainingTime = remainingTime; Duration = duration; Period = period;
        }
    }

    internal sealed class ActiveGameplayEffect
    {
        internal ActiveGameplayEffectHandle Handle;
        internal GameplayEffectDefinition Definition;
        internal object Source;
        internal int Slot, TickSlot, StackCount, StackVersion, ModifierAttributeCount, GrantedTagCount, TagBucketCount, LastStamp;
        internal float ElapsedTime, PeriodTimer, ResolvedPeriod, ResolvedDuration;
        internal GameplayEffectSpec Spec;
        internal float[] ResolvedMagnitudes;
        internal GameplayAttribute[] ModifierAttributes;
        internal int[] TagBucketKeys, TagBucketSlots;
        internal bool HasOngoingModifiers, PendingRemove, FullyDetached;

        internal float RemainingTime => Definition.DurationPolicy == EffectDurationPolicy.Duration
            ? Math.Max(0f, ResolvedDuration - ElapsedTime) : -1f;

        internal void Initialize(ActiveGameplayEffectHandle handle, GameplayEffectDefinition definition,
            object source, float resolvedPeriod, float resolvedDuration)
        {
            Handle = handle; Definition = definition; Source = source;
            ResolvedPeriod = resolvedPeriod; ResolvedDuration = resolvedDuration;
            Slot = TickSlot = -1;
            StackCount = 1; StackVersion = 0; ElapsedTime = PeriodTimer = 0f;
            ModifierAttributeCount = GrantedTagCount = TagBucketCount = LastStamp = 0;
            HasOngoingModifiers = PendingRemove = FullyDetached = false;
        }

        internal void PrepareForPool()
        {
            Handle = default; Definition = null; Source = null; Spec = default;
            HasOngoingModifiers = false;
            Slot = TickSlot = -1;
            StackVersion = TagBucketCount = LastStamp = 0;
            if (ModifierAttributes != null && ModifierAttributeCount > 0)
                Array.Clear(ModifierAttributes, 0, ModifierAttributeCount);
            ModifierAttributeCount = 0;
        }
    }
}
