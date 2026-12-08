using GameplayTags;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

namespace ZFramework.GAS
{
    public enum EffectApplicationResult { Completed, Applied, Stacked, Refreshed, Overflowed, Blocked }

    /// <summary>目标身上的持续效果容器；外部只持 <see cref="ActiveGameplayEffectHandle"/>，内部对象延迟回收复用。</summary>
    public sealed class GameplayEffectContainer
    {
        private const int MaxChainDepth = 8;
        private const int MaxClearPasses = MaxChainDepth * 4;
        private const int IndexThreshold = 16;
        private static long s_nextHandle;

        private readonly struct StackKey : IEquatable<StackKey>
        {
            public readonly GameplayEffectDefinition Def;
            public readonly object Source;
            public StackKey(GameplayEffectDefinition def, object source) { Def = def; Source = source; }
            public bool Equals(StackKey other) => ReferenceEquals(Def, other.Def) && ReferenceEquals(Source, other.Source);
            public override bool Equals(object obj) => obj is StackKey other && Equals(other);
            public override int GetHashCode() => (RuntimeHelpers.GetHashCode(Def) * 397) ^ RuntimeHelpers.GetHashCode(Source);
        }

        private sealed class SlotDescComparer : IComparer<ActiveGameplayEffect>
        {
            public int Compare(ActiveGameplayEffect x, ActiveGameplayEffect y) => y.Slot.CompareTo(x.Slot);
        }

        private static readonly IComparer<ActiveGameplayEffect> s_slotDesc = new SlotDescComparer();

        private readonly AttributeSet _attributes;
        private readonly GameplayTagCountContainer _ownedTags;
        private readonly GameplayCueRouter _cueRouter;
        private readonly object _owner;
        private readonly List<ActiveGameplayEffect> _active = new();
        private ActiveGameplayEffect[] _tickable = Array.Empty<ActiveGameplayEffect>();
        private readonly List<ActiveGameplayEffect> _removed = new();
        private readonly Stack<ActiveGameplayEffect> _pool = new();
        private Dictionary<long, ActiveGameplayEffect> _byHandle;
        private Dictionary<StackKey, ActiveGameplayEffect> _byStack;
        private Dictionary<int, List<ActiveGameplayEffect>> _byTag;
        private int _opDepth, _chainDepth, _queryStamp, _duplicateStackCount, _tickSlotCount, _tickLiveCount;
        private bool _ticking, _clearing, _indexed;

        public event Action<ActiveGameplayEffectInfo> OnEffectAdded;
        public event Action<ActiveGameplayEffectInfo> OnEffectRemoved;
        public event Action<ActiveGameplayEffectInfo> OnEffectStackChanged;

        public GameplayEffectContainer(AttributeSet attributes, GameplayTagCountContainer ownedTags,
            GameplayCueRouter cueRouter = null, object owner = null)
        {
            _attributes = attributes ?? throw new ArgumentNullException(nameof(attributes));
            _ownedTags = ownedTags ?? throw new ArgumentNullException(nameof(ownedTags));
            _cueRouter = cueRouter; _owner = owner;
        }

        public int Count => _active.Count - _removed.Count;

        public ActiveGameplayEffectInfo this[int index]
        {
            get
            {
                if (_removed.Count == 0) return CreateInfo(_active[index]);
                for (int i = 0; i < _active.Count; i++)
                    if (!_active[i].PendingRemove && index-- == 0) return CreateInfo(_active[i]);
                throw new ArgumentOutOfRangeException(nameof(index));
            }
        }

        public EffectApplicationResult Apply(in GameplayEffectSpec spec) => Apply(spec, out _);

        public EffectApplicationResult Apply(in GameplayEffectSpec spec, out ActiveGameplayEffectHandle handle)
        {
            _opDepth++;
            try { return ApplyCore(spec, out handle, default, false, 0f, 0f); }
            finally { EndOp(); }
        }

        internal EffectApplicationResult ApplyResolved(in GameplayEffectSpec spec, ReadOnlySpan<float> magnitudes, float duration, float period)
        {
            _opDepth++;
            try { return ApplyCore(spec, out _, magnitudes, true, duration, period); }
            finally { EndOp(); }
        }

        private EffectApplicationResult ApplyCore(GameplayEffectSpec spec, out ActiveGameplayEffectHandle handle,
            ReadOnlySpan<float> magnitudes, bool resolved, float duration, float period)
        {
            handle = default;
            GameplayEffectDefinition def = spec.Definition;
            EffectTags tags = def.Tags;
            if (!resolved && !def.ApplicationRequirements.Matches(_ownedTags)) return EffectApplicationResult.Blocked;

            if (def.DurationPolicy == EffectDurationPolicy.Instant)
            {
                if (resolved) ApplyMagnitudes(def.Modifiers, magnitudes, 1);
                else ApplyInstant(spec, 1);
                GasDebugHooks.Apply(_owner, def, spec.Source, 1);
                RemoveEffectsWithAnyTag(tags.RemoveEffectsWith);
                DispatchCues(def, GameplayCueEvent.Executed, spec.Source, 1);
                ApplyConditional(spec, EffectTrigger.Applied);
                return EffectApplicationResult.Completed;
            }

            if (!resolved) { period = spec.ResolvePeriod(_attributes); duration = spec.ResolveDuration(_attributes); }
            if (!float.IsFinite(duration)) throw new InvalidOperationException($"Effect resolved to non-finite duration ({duration}).");
            if (duration < 0f) duration = 0f;
            if (!float.IsFinite(period) || period < 0f) throw new InvalidOperationException($"Effect resolved to invalid period ({period}).");

            ActiveGameplayEffect existing = FindStackable(spec);
            if (existing != null)
            {
                handle = existing.Handle;
                int limit = def.Stacking.Limit;
                if (limit > 0 && existing.StackCount >= limit)
                {
                    if (def.Stacking.Overflow == StackOverflowPolicy.RemoveExisting)
                    {
                        MarkForRemoval(existing); handle = default;
                        return EffectApplicationResult.Overflowed;
                    }
                    RefreshTimers(existing);
                    GasDebugHooks.Refresh(_owner, def, spec.Source, existing.StackCount);
                    return EffectApplicationResult.Refreshed;
                }
                SetStacks(existing, existing.StackCount + 1);
                if (!existing.PendingRemove)
                {
                    RefreshTimers(existing);
                    GasDebugHooks.Stack(_owner, def, spec.Source, existing.StackCount);
                    OnEffectStackChanged?.Invoke(CreateInfo(existing));
                }
                return EffectApplicationResult.Stacked;
            }

            ActiveGameplayEffect active = _pool.Count > 0 ? _pool.Pop() : new ActiveGameplayEffect();
            active.Initialize(NextHandle(), def, spec.Source, period, duration);
            active.Spec = spec;
            handle = active.Handle;

            ReadOnlySpan<EffectModifier> mods = def.Modifiers;
            if (mods.Length > 0)
            {
                if (active.ResolvedMagnitudes == null || active.ResolvedMagnitudes.Length < mods.Length)
                    active.ResolvedMagnitudes = new float[mods.Length];
                if (resolved) magnitudes.CopyTo(active.ResolvedMagnitudes);
                else for (int i = 0; i < mods.Length; i++) active.ResolvedMagnitudes[i] = spec.Resolve(mods[i].Magnitude, _attributes);
            }

            RemoveEffectsWithAnyTag(tags.RemoveEffectsWith);
            active.Slot = _active.Count;
            _active.Add(active);
            if (def.DurationPolicy == EffectDurationPolicy.Duration || period > 0f || !def.OngoingRequirements.IsEmpty)
            {
                if (_tickSlotCount == _tickable.Length)
                {
                    if (!_ticking && _removed.Count == 0 && _tickSlotCount > 0 && _tickLiveCount * 4 <= _tickSlotCount * 3) CompactTickable();
                    else Array.Resize(ref _tickable, _tickSlotCount == 0 ? 4 : _tickSlotCount * 2);
                }
                active.TickSlot = _tickSlotCount;
                _tickable[_tickSlotCount++] = active;
                _tickLiveCount++;
            }
            if (_indexed) IndexAdd(active);
            else if (_active.Count >= IndexThreshold) EnableIndices();

            if (mods.Length > 0)
            {
                if (active.ModifierAttributes == null || active.ModifierAttributes.Length < mods.Length)
                    active.ModifierAttributes = new GameplayAttribute[mods.Length];
                active.ModifierAttributeCount = mods.Length;
                for (int i = 0; i < mods.Length; i++) _attributes.TryGet(mods[i].Target, out active.ModifierAttributes[i]);
                if (active.ResolvedPeriod <= 0f)
                {
                    active.HasOngoingModifiers = true;
                    for (int i = 0; i < mods.Length && !active.PendingRemove; i++)
                    {
                        try { active.ModifierAttributes[i]?.AddModifier(mods[i].Operation, active.ResolvedMagnitudes[i], active, active.StackCount); }
                        catch
                        {
                            if (!active.PendingRemove)
                            {
                                active.PendingRemove = active.FullyDetached = true;
                                _removed.Add(active);
                                if (_indexed) IndexRemoveLive(active);
                                for (int r = i; r >= 0; r--) active.ModifierAttributes[r]?.RemoveModifiersFromSource(active);
                            }
                            throw;
                        }
                    }
                }
            }

            for (int i = 0; i < tags.Granted.Count && !active.PendingRemove; i++)
            {
                active.GrantedTagCount++;
                _ownedTags.AddTag(tags.Granted[i]);
            }
            if (active.PendingRemove) return EffectApplicationResult.Applied;

            GasDebugHooks.Apply(_owner, def, spec.Source, active.StackCount);
            OnEffectAdded?.Invoke(CreateInfo(active));
            if (active.PendingRemove) return EffectApplicationResult.Applied;

            DispatchCues(def, GameplayCueEvent.OnActive, spec.Source, active.StackCount);
            ApplyConditional(spec, EffectTrigger.Applied);
            if (def.ExecutePeriodicOnApplication && active.ResolvedPeriod > 0f && !active.PendingRemove) ApplyPeriodic(active);
            return EffectApplicationResult.Applied;
        }

        public bool Remove(ActiveGameplayEffectHandle handle)
        {
            if (!handle.IsValid) return false;
            _opDepth++;
            try { var e = FindByHandle(handle); return e != null && MarkForRemoval(e); }
            finally { EndOp(); }
        }

        public bool RemoveStacks(ActiveGameplayEffectHandle handle, int count = 1)
        {
            if (count <= 0) throw new ArgumentOutOfRangeException(nameof(count));
            if (!handle.IsValid) return false;
            _opDepth++;
            try
            {
                ActiveGameplayEffect e = FindByHandle(handle);
                if (e == null) return false;
                if (e.StackCount <= count) return MarkForRemoval(e);
                SetStacks(e, e.StackCount - count);
                if (!e.PendingRemove)
                {
                    GasDebugHooks.Stack(_owner, e.Definition, e.Source, e.StackCount);
                    OnEffectStackChanged?.Invoke(CreateInfo(e));
                }
                return true;
            }
            finally { EndOp(); }
        }

        public bool ModifyRemainingTime(ActiveGameplayEffectHandle handle, float deltaSeconds)
        {
            if (!float.IsFinite(deltaSeconds)) throw new ArgumentOutOfRangeException(nameof(deltaSeconds));
            if (!handle.IsValid) return false;
            _opDepth++;
            try { var e = FindByHandle(handle); return e != null && AdjustRemainingTime(e, deltaSeconds); }
            finally { EndOp(); }
        }

        public int ModifyRemainingTimeWithAnyTag(in GameplayTagSet tags, float deltaSeconds)
        {
            if (!float.IsFinite(deltaSeconds)) throw new ArgumentOutOfRangeException(nameof(deltaSeconds));
            if (tags.IsEmpty) return 0;
            _opDepth++;
            try
            {
                int modified = 0;
                if (_indexed)
                {
                    int matched = CollectByTags(tags, durationOnly: true, out var single, out var rented);
                    if (matched == 0) return 0;
                    if (matched == 1) return AdjustRemainingTime(single, deltaSeconds) ? 1 : 0;
                    try
                    {
                        for (int i = 0; i < matched; i++)
                            if (!rented[i].PendingRemove && AdjustRemainingTime(rented[i], deltaSeconds)) modified++;
                        return modified;
                    }
                    finally { ArrayPool<ActiveGameplayEffect>.Shared.Return(rented, clearArray: true); }
                }
                for (int i = _active.Count - 1; i >= 0; i--)
                {
                    ActiveGameplayEffect e = _active[i];
                    if (!e.PendingRemove && e.Definition.DurationPolicy == EffectDurationPolicy.Duration &&
                        e.Definition.Tags.Granted.HasAnyMatching(tags) && AdjustRemainingTime(e, deltaSeconds))
                        modified++;
                }
                return modified;
            }
            finally { EndOp(); }
        }

        public int RemoveEffectsWithAnyTag(in GameplayTagSet tags)
        {
            if (tags.IsEmpty) return 0;
            _opDepth++;
            try
            {
                int removed = 0;
                if (_indexed)
                {
                    int matched = CollectByTags(tags, durationOnly: false, out var single, out var rented);
                    if (matched == 0) return 0;
                    if (matched == 1) return MarkForRemoval(single) ? 1 : 0;
                    try
                    {
                        for (int i = 0; i < matched; i++)
                            if (!rented[i].PendingRemove && MarkForRemoval(rented[i])) removed++;
                        return removed;
                    }
                    finally { ArrayPool<ActiveGameplayEffect>.Shared.Return(rented, clearArray: true); }
                }
                for (int i = _active.Count - 1; i >= 0; i--)
                {
                    ActiveGameplayEffect e = _active[i];
                    if (!e.PendingRemove && e.Definition.Tags.Granted.HasAnyMatching(tags) && MarkForRemoval(e)) removed++;
                }
                return removed;
            }
            finally { EndOp(); }
        }

        /// <summary>移除指定来源（ASC、AbilitySourceIdentity 或自定义对象）施加的全部持续效果。</summary>
        public int RemoveEffectsFrom(object source)
        {
            if (source is AbilitySystemComponent owner) source = owner.SourceIdentity;
            _opDepth++;
            try
            {
                int removed = 0;
                for (int i = _active.Count - 1; i >= 0; i--)
                {
                    ActiveGameplayEffect e = _active[i];
                    if (!e.PendingRemove && ReferenceEquals(e.Source, source) && MarkForRemoval(e)) removed++;
                }
                return removed;
            }
            finally { EndOp(); }
        }

        public bool TryGetLongestRemainingWithAnyTag(in GameplayTagSet tags, out float remaining, out float duration)
        {
            remaining = duration = 0f;
            if (tags.IsEmpty) return false;
            bool found = false;
            if (_indexed)
            {
                for (int t = 0; t < tags.Count; t++)
                {
                    if (!_byTag.TryGetValue(tags[t].RuntimeIndex, out var bucket)) continue;
                    for (int i = 0; i < bucket.Count; i++) AccumulateLongest(bucket[i], ref found, ref remaining, ref duration);
                }
                return found;
            }
            for (int i = 0; i < _active.Count; i++)
                if (!_active[i].PendingRemove && _active[i].Definition.Tags.Granted.HasAnyMatching(tags))
                    AccumulateLongest(_active[i], ref found, ref remaining, ref duration);
            return found;
        }

        private static void AccumulateLongest(ActiveGameplayEffect e, ref bool found, ref float remaining, ref float duration)
        {
            if (e.PendingRemove) return;
            float r = e.Definition.DurationPolicy == EffectDurationPolicy.Duration ? e.RemainingTime : 0f;
            if (!found || r > remaining || (r == remaining && e.ResolvedDuration > duration))
            {
                found = true; remaining = r; duration = e.ResolvedDuration;
            }
        }

        public ActiveGameplayEffectHandle Find(GameplayEffectDefinition definition)
        {
            if (_indexed && definition != null && definition.Stacking.Mode == EffectStacking.AggregateByTarget)
                return _byStack.TryGetValue(new StackKey(definition, null), out var s) ? s.Handle : default;
            for (int i = 0; i < _active.Count; i++)
                if (!_active[i].PendingRemove && ReferenceEquals(_active[i].Definition, definition)) return _active[i].Handle;
            return default;
        }

        public ActiveGameplayEffectHandle FindFrom(GameplayEffectDefinition definition, object source)
        {
            if (source is AbilitySystemComponent owner) source = owner.SourceIdentity;
            if (_indexed && definition != null && definition.Stacking.Mode == EffectStacking.AggregateBySource)
                return _byStack.TryGetValue(new StackKey(definition, source), out var s) ? s.Handle : default;
            for (int i = 0; i < _active.Count; i++)
                if (!_active[i].PendingRemove && ReferenceEquals(_active[i].Definition, definition) && ReferenceEquals(_active[i].Source, source))
                    return _active[i].Handle;
            return default;
        }

        public bool TryGetInfo(ActiveGameplayEffectHandle handle, out ActiveGameplayEffectInfo info)
        {
            ActiveGameplayEffect e = FindByHandle(handle);
            if (e == null) { info = default; return false; }
            info = CreateInfo(e);
            return true;
        }

        public void Tick(float deltaTime)
        {
            if (!float.IsFinite(deltaTime) || deltaTime < 0f) throw new ArgumentOutOfRangeException(nameof(deltaTime));
            if (_ticking) throw new InvalidOperationException("GameplayEffectContainer.Tick cannot be called recursively.");
            if (_tickLiveCount == 0) return;

            _ticking = true;
            _opDepth++;
            try
            {
                int count = _tickSlotCount;
                for (int i = 0; i < count; i++)
                {
                    ActiveGameplayEffect e = _tickable[i];
                    if (e == null || e.PendingRemove) continue;
                    GameplayEffectDefinition def = e.Definition;
                    if (!def.OngoingRequirements.Matches(_ownedTags)) { MarkForRemoval(e); continue; }

                    float dt = def.DurationPolicy == EffectDurationPolicy.Duration
                        ? Math.Min(deltaTime, Math.Max(0f, e.ResolvedDuration - e.ElapsedTime)) : deltaTime;
                    e.ElapsedTime += dt;
                    if (e.ResolvedPeriod > 0f)
                    {
                        e.PeriodTimer += dt;
                        while (!e.PendingRemove && e.PeriodTimer >= e.ResolvedPeriod)
                        {
                            e.PeriodTimer -= e.ResolvedPeriod;
                            ApplyPeriodic(e);
                        }
                    }
                    if (!e.PendingRemove && def.DurationPolicy == EffectDurationPolicy.Duration && e.ElapsedTime >= e.ResolvedDuration)
                        MarkForRemoval(e);
                }
            }
            finally { try { EndOp(); } finally { _ticking = false; } }
        }

        public void Clear()
        {
            if (_clearing) return;
            _clearing = true;
            _opDepth++;
            try
            {
                int passes = 0;
                while (Count > 0)
                {
                    if (++passes > MaxClearPasses)
                        throw new InvalidOperationException("GameplayEffectContainer.Clear exceeded maximum passes.");
                    for (int i = _active.Count - 1; i >= 0; i--)
                        if (!_active[i].PendingRemove) MarkForRemoval(_active[i]);
                }
            }
            finally { try { EndOp(); } finally { _clearing = false; } }
        }

        private bool AdjustRemainingTime(ActiveGameplayEffect e, float delta)
        {
            if (e.Definition.DurationPolicy != EffectDurationPolicy.Duration) return false;
            float next = e.RemainingTime + delta;
            if (!float.IsFinite(next)) throw new ArgumentOutOfRangeException(nameof(delta));
            if (next <= 0f) { MarkForRemoval(e); return true; }
            if (next > e.ResolvedDuration) { e.ResolvedDuration = next; e.ElapsedTime = 0f; }
            else e.ElapsedTime = e.ResolvedDuration - next;
            return true;
        }

        private void EndOp()
        {
            if (--_opDepth != 0 || _removed.Count == 0) return;
            bool removedTickable = false;
            for (int i = 0; i < _removed.Count; i++)
            {
                ActiveGameplayEffect e = _removed[i];
                int slot = e.Slot, last = _active.Count - 1;
                if (slot != last)
                {
                    var moved = _active[last];
                    _active[slot] = moved;
                    moved.Slot = slot;
                    if (_duplicateStackCount > 0 && !moved.PendingRemove)
                    {
                        EffectStacking mode = moved.Definition.Stacking.Mode;
                        if (mode != EffectStacking.None)
                        {
                            var key = new StackKey(moved.Definition, mode == EffectStacking.AggregateByTarget ? null : moved.Source);
                            if (_byStack.TryGetValue(key, out var cur) && moved.Slot < cur.Slot) _byStack[key] = moved;
                        }
                    }
                }
                _active.RemoveAt(last);
                if (e.TickSlot >= 0)
                {
                    _tickable[e.TickSlot] = null;
                    e.TickSlot = -1;
                    _tickLiveCount--;
                    removedTickable = true;
                }
                if (e.TagBucketCount > 0) IndexRemoveTags(e);
                if (e.FullyDetached) { e.PrepareForPool(); _pool.Push(e); }
            }
            _removed.Clear();
            if (removedTickable) TrimOrCompactTickable();
        }

        private void TrimOrCompactTickable()
        {
            if (_tickLiveCount == 0) { _tickSlotCount = 0; return; }
            while (_tickable[_tickSlotCount - 1] == null) _tickSlotCount--;
            if (_tickLiveCount * 2 <= _tickSlotCount) CompactTickable();
        }

        private void CompactTickable()
        {
            int write = 0;
            for (int i = 0; i < _tickSlotCount; i++)
                if (_tickable[i] is { } t)
                {
                    if (write != i) _tickable[write] = t;
                    t.TickSlot = write++;
                }
            Array.Clear(_tickable, write, _tickSlotCount - write);
            _tickSlotCount = write;
        }

        private bool MarkForRemoval(ActiveGameplayEffect e)
        {
            if (e.PendingRemove) return false;
            e.PendingRemove = true;
            _removed.Add(e);
            if (_indexed) IndexRemoveLive(e);
            if (e.HasOngoingModifiers)
                for (int i = 0; i < e.ModifierAttributeCount; i++) e.ModifierAttributes[i]?.RemoveModifiersFromSource(e);
            for (int i = 0; i < e.GrantedTagCount; i++) _ownedTags.RemoveTag(e.Definition.Tags.Granted[i]);
            GasDebugHooks.Remove(_owner, e.Definition, e.Source, e.StackCount);
            OnEffectRemoved?.Invoke(CreateInfo(e));
            DispatchCues(e.Definition, GameplayCueEvent.Removed, e.Source, e.StackCount);
            ApplyConditional(e.Spec, EffectTrigger.Removed);
            e.FullyDetached = true;
            return true;
        }

        private int CollectByTags(in GameplayTagSet tags, bool durationOnly, out ActiveGameplayEffect single, out ActiveGameplayEffect[] rented)
        {
            single = null;
            rented = null;
            int count = 0, stamp = 0;
            if (tags.Count > 1)
            {
                if (++_queryStamp == 0) { for (int i = 0; i < _active.Count; i++) _active[i].LastStamp = 0; _queryStamp = 1; }
                stamp = _queryStamp;
            }
            for (int t = 0; t < tags.Count; t++)
            {
                if (!_byTag.TryGetValue(tags[t].RuntimeIndex, out var bucket)) continue;
                for (int i = 0; i < bucket.Count; i++)
                {
                    ActiveGameplayEffect e = bucket[i];
                    if (e.PendingRemove || (durationOnly && e.Definition.DurationPolicy != EffectDurationPolicy.Duration)) continue;
                    if (stamp != 0)
                    {
                        if (e.LastStamp == stamp) continue;
                        e.LastStamp = stamp;
                    }
                    if (count == 0) { single = e; count = 1; }
                    else
                    {
                        if (rented == null) { rented = ArrayPool<ActiveGameplayEffect>.Shared.Rent(8); rented[0] = single; }
                        else if (count == rented.Length)
                        {
                            var grown = ArrayPool<ActiveGameplayEffect>.Shared.Rent(count * 2);
                            Array.Copy(rented, grown, count);
                            ArrayPool<ActiveGameplayEffect>.Shared.Return(rented, clearArray: true);
                            rented = grown;
                        }
                        rented[count++] = e;
                    }
                }
            }
            if (count > 1) Array.Sort(rented, 0, count, s_slotDesc);
            return count;
        }

        private void EnableIndices()
        {
            _indexed = true;
            _duplicateStackCount = 0;
            _byHandle = new Dictionary<long, ActiveGameplayEffect>(_active.Count * 2);
            _byStack = new Dictionary<StackKey, ActiveGameplayEffect>();
            _byTag = new Dictionary<int, List<ActiveGameplayEffect>>();
            for (int i = 0; i < _active.Count; i++)
                if (!_active[i].PendingRemove) IndexAdd(_active[i]);
        }

        private void IndexAdd(ActiveGameplayEffect e)
        {
            _byHandle[e.Handle.Value] = e;
            EffectStacking mode = e.Definition.Stacking.Mode;
            if (mode != EffectStacking.None &&
                !_byStack.TryAdd(new StackKey(e.Definition, mode == EffectStacking.AggregateByTarget ? null : e.Source), e))
                _duplicateStackCount++;
            GameplayTagSet granted = e.Definition.Tags.Granted;
            if (granted.IsEmpty) return;
            int count = 0;
            for (int g = 0; g < granted.Count; g++)
            {
                ReadOnlySpan<GameplayTag> path = granted[g].HierarchyTags;
                for (int h = 0; h < path.Length; h++)
                {
                    int tagIdx = path[h].RuntimeIndex;
                    bool dup = false;
                    for (int k = 0; k < count; k++) if (e.TagBucketKeys[k] == tagIdx) { dup = true; break; }
                    if (dup) continue;
                    if (e.TagBucketKeys == null || count == e.TagBucketKeys.Length)
                    {
                        int cap = count == 0 ? 4 : count * 2;
                        Array.Resize(ref e.TagBucketKeys, cap);
                        Array.Resize(ref e.TagBucketSlots, cap);
                    }
                    if (!_byTag.TryGetValue(tagIdx, out var bucket)) _byTag.Add(tagIdx, bucket = new List<ActiveGameplayEffect>(2));
                    e.TagBucketKeys[count] = tagIdx;
                    e.TagBucketSlots[count] = bucket.Count;
                    bucket.Add(e);
                    count++;
                }
            }
            e.TagBucketCount = count;
        }

        private void IndexRemoveLive(ActiveGameplayEffect e)
        {
            _byHandle.Remove(e.Handle.Value);
            EffectStacking mode = e.Definition.Stacking.Mode;
            if (mode == EffectStacking.None) return;
            var key = new StackKey(e.Definition, mode == EffectStacking.AggregateByTarget ? null : e.Source);
            if (!_byStack.TryGetValue(key, out var cur)) return;
            if (ReferenceEquals(cur, e))
            {
                _byStack.Remove(key);
                if (_duplicateStackCount > 0)
                {
                    for (int i = 0; i < _active.Count; i++)
                    {
                        ActiveGameplayEffect alt = _active[i];
                        if (!alt.PendingRemove && ReferenceEquals(alt.Definition, e.Definition) &&
                            (mode == EffectStacking.AggregateByTarget || ReferenceEquals(alt.Source, e.Source)))
                        {
                            _byStack[key] = alt;
                            _duplicateStackCount--;
                            break;
                        }
                    }
                }
            }
            else if (_duplicateStackCount > 0)
            {
                _duplicateStackCount--;
            }
        }

        private void IndexRemoveTags(ActiveGameplayEffect e)
        {
            for (int k = 0; k < e.TagBucketCount; k++)
            {
                int tagIdx = e.TagBucketKeys[k], slot = e.TagBucketSlots[k];
                var bucket = _byTag[tagIdx];
                int last = bucket.Count - 1;
                if (slot != last)
                {
                    ActiveGameplayEffect moved = bucket[last];
                    bucket[slot] = moved;
                    for (int m = 0; m < moved.TagBucketCount; m++)
                        if (moved.TagBucketKeys[m] == tagIdx) { moved.TagBucketSlots[m] = slot; break; }
                }
                bucket.RemoveAt(last);
            }
            e.TagBucketCount = 0;
        }

        private static ActiveGameplayEffectHandle NextHandle()
        {
            long v; do { v = Interlocked.Increment(ref s_nextHandle); } while (v == 0);
            return new ActiveGameplayEffectHandle(v);
        }

        private ActiveGameplayEffect FindByHandle(ActiveGameplayEffectHandle handle)
        {
            if (!handle.IsValid) return null;
            if (_indexed) return _byHandle.TryGetValue(handle.Value, out var e) ? e : null;
            for (int i = 0; i < _active.Count; i++)
                if (!_active[i].PendingRemove && _active[i].Handle == handle) return _active[i];
            return null;
        }

        private static ActiveGameplayEffectInfo CreateInfo(ActiveGameplayEffect e)
            => new(e.Handle, e.Definition, e.Source, e.StackCount, e.RemainingTime, e.ResolvedDuration, e.ResolvedPeriod);

        private void DispatchCues(GameplayEffectDefinition def, GameplayCueEvent evt, object source, int stacks)
        {
            if (_cueRouter == null) return;
            GameplayTagSet cues = def.CueTags;
            for (int i = 0; i < cues.Count; i++) _cueRouter.Dispatch(new GameplayCueParameters(cues[i], evt, _owner, source, stacks));
        }

        private void ApplyConditional(in GameplayEffectSpec spec, EffectTrigger trigger)
        {
            ReadOnlySpan<ConditionalEffect> children = spec.Definition.ConditionalEffects;
            if (children.Length == 0) return;
            if (_chainDepth >= MaxChainDepth) throw new InvalidOperationException($"Conditional effect chain exceeded depth {MaxChainDepth}.");
            _chainDepth++;
            try
            {
                for (int i = 0; i < children.Length; i++)
                    if (children[i].Trigger == trigger) Apply(spec.ForChild(children[i].Effect));
            }
            finally { _chainDepth--; }
        }

        private ActiveGameplayEffect FindStackable(in GameplayEffectSpec spec)
        {
            EffectStacking mode = spec.Definition.Stacking.Mode;
            if (mode == EffectStacking.None) return null;
            if (_indexed)
                return _byStack.TryGetValue(new StackKey(spec.Definition, mode == EffectStacking.AggregateByTarget ? null : spec.Source), out var s) ? s : null;
            for (int i = 0; i < _active.Count; i++)
            {
                ActiveGameplayEffect e = _active[i];
                if (!e.PendingRemove && ReferenceEquals(e.Definition, spec.Definition) &&
                    (mode == EffectStacking.AggregateByTarget || ReferenceEquals(e.Source, spec.Source)))
                    return e;
            }
            return null;
        }

        private static void SetStacks(ActiveGameplayEffect e, int nextStacks)
        {
            if (e.HasOngoingModifiers)
            {
                for (int i = 0; i < e.ModifierAttributeCount; i++) e.ModifierAttributes[i]?.ValidateStackCount(e, nextStacks);
                int version = ++e.StackVersion;
                e.StackCount = nextStacks;
                for (int i = 0; i < e.ModifierAttributeCount && !e.PendingRemove && e.StackVersion == version; i++)
                    e.ModifierAttributes[i]?.SetSourceStackCount(e, nextStacks);
                return;
            }
            e.StackVersion++;
            e.StackCount = nextStacks;
        }

        private static void RefreshTimers(ActiveGameplayEffect e)
        {
            EffectStackingRule rule = e.Definition.Stacking;
            if (rule.DurationRefresh == StackDurationRefreshPolicy.RefreshOnApply) e.ElapsedTime = 0f;
            if (rule.PeriodReset == StackPeriodResetPolicy.ResetOnApply) e.PeriodTimer = 0f;
        }

        private void ApplyPeriodic(ActiveGameplayEffect e)
        {
            if (e.ResolvedMagnitudes != null && e.ModifierAttributeCount > 0)
            {
                ReadOnlySpan<EffectModifier> mods = e.Definition.Modifiers;
                for (int i = 0; i < e.ModifierAttributeCount; i++)
                    if (e.ModifierAttributes[i] != null) ApplyToBase(e.ModifierAttributes[i], mods[i].Operation, e.ResolvedMagnitudes[i], e.StackCount);
            }
            GasDebugHooks.Period(_owner, e.Definition, e.Source, e.StackCount);
            DispatchCues(e.Definition, GameplayCueEvent.Executed, e.Source, e.StackCount);
            ApplyConditional(e.Spec, EffectTrigger.Periodic);
        }

        private void ApplyInstant(in GameplayEffectSpec spec, int stacks)
        {
            ReadOnlySpan<EffectModifier> mods = spec.Definition.Modifiers;
            if (mods.Length == 0) return;
            float[] rented = null;
            Span<float> resolved = mods.Length <= 128 ? stackalloc float[mods.Length] : (rented = ArrayPool<float>.Shared.Rent(mods.Length));
            try
            {
                for (int i = 0; i < mods.Length; i++) resolved[i] = spec.Resolve(mods[i].Magnitude, _attributes);
                ApplyMagnitudes(mods, resolved, stacks);
            }
            finally { if (rented != null) ArrayPool<float>.Shared.Return(rented); }
        }

        private void ApplyMagnitudes(ReadOnlySpan<EffectModifier> mods, ReadOnlySpan<float> values, int stacks)
        {
            for (int i = 0; i < mods.Length; i++)
                if (_attributes.TryGet(mods[i].Target, out GameplayAttribute attr)) ApplyToBase(attr, mods[i].Operation, values[i], stacks);
        }

        internal static float StepBase(float baseValue, ModifierOperation op, float mag, int stacks) => op switch
        {
            ModifierOperation.Add => baseValue + mag * stacks,
            ModifierOperation.Multiply => baseValue * (stacks == 1 ? mag : 1f + (mag - 1f) * stacks),
            ModifierOperation.Divide => baseValue / (stacks == 1 ? mag : 1f + (mag - 1f) * stacks),
            ModifierOperation.Override => mag,
            _ => baseValue
        };

        private static void ApplyToBase(GameplayAttribute attr, ModifierOperation op, float mag, int stacks)
            => attr.BaseValue = StepBase(attr.BaseValue, op, mag, stacks);
    }
}
