using System;

namespace ZFramework.GAS
{
    /// <summary>Explicit owner for detached work. The origin spec is provenance, not lifetime ownership.</summary>
    public sealed class GameplayTaskHost
    {
        // During a traversal slots never move or get reused. New runs append past its initial boundary.
        private GameplayAbilityTask[] _slots = Array.Empty<GameplayAbilityTask>();
        private int _slotCount, _visits;
        internal readonly bool OwnsAbilityTasks;
        internal bool NeedsIdleSweep;
        private bool _clearing, _ticking;

        public GameplayTaskHost() { }
        internal GameplayTaskHost(bool ownsAbilityTasks) => OwnsAbilityTasks = ownsAbilityTasks;
        public GameplayAbilityTask CurrentTask { get; internal set; }
        public int Count { get; private set; }

        public GameplayAbilityTask this[int index]
        {
            get
            {
                if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
                if (Count == _slotCount) return _slots[index];
                for (int i = 0; i < _slotCount; i++)
                    if (_slots[i] is { } task && index-- == 0) return task;
                throw new InvalidOperationException("Inconsistent task count.");
            }
        }

        public void Start(GameplayAbilitySpec origin, GameplayAbilityTask task)
            => Start(origin, task, origin?.ActivationVersion ?? 0);

        public void Start(GameplayAbilitySpec origin, GameplayAbilityTask task, int activationVersion)
        {
            if (task == null) throw new ArgumentNullException(nameof(task));
            if (_clearing) throw new InvalidOperationException("Task host is shutting down.");
            if (task.IsActive) throw new InvalidOperationException("Task already has a host.");
            task.Host?.Unlink(task); // Completed during a callback; its old slot may still be pending cleanup.
            task.Host = this;
            if (_slotCount == _slots.Length)
            {
                if (_visits == 0 && _slotCount > 0 && Count * 4 <= _slotCount * 3) Compact();
                else Array.Resize(ref _slots, _slotCount == 0 ? 4 : _slotCount * 2);
            }
            task.Slot = _slotCount;
            _slots[_slotCount++] = task;
            Count++;
            if (OwnsAbilityTasks)
            {
                var tail = origin.TaskTail;
                task.PrevInAbility = tail;
                task.NextInAbility = null;
                if (tail != null) tail.NextInAbility = task; else origin.TaskHead = task;
                origin.TaskTail = task;
                origin.RegisteredTasks++;
            }
            CurrentTask = task;
            task.Begin(origin, activationVersion);
        }

        public void Tick(float deltaTime)
        {
            if (_ticking) throw new InvalidOperationException("GameplayTaskHost.Tick cannot be called reentrantly.");
            if (Count == 0) { CurrentTask = null; return; }
            _ticking = true;
            _visits++;
            try
            {
                if (OwnsAbilityTasks)
                {
                    for (int i = _slotCount - 1; i >= 0; i--)
                    {
                        var task = _slots[i];
                        if (task == null) continue;
                        GameplayAbilitySpec ability = task.Ability;
                        int version = task.ActivationVersion;
                        CurrentTask = task;
                        task.Advance(deltaTime);
                        if (!task.IsActive && _slots[i] != null) Unlink(task);
                        if (ability.AutoEndWhenIdle && ability.IsActive &&
                            ability.ActiveOwnedTasks == 0 && ability.ActivationVersion == version)
                            ability.Owner.EndAbility(ability);
                    }
                }
                else
                {
                    for (int i = _slotCount - 1; i >= 0; i--)
                    {
                        var task = _slots[i];
                        if (task == null) continue;
                        CurrentTask = task;
                        task.Advance(deltaTime);
                        if (!task.IsActive && _slots[i] != null) { task.Host = null; Count--; _slots[i] = null; }
                    }
                }
                CurrentTask = null;
            }
            finally { _ticking = false; EndVisit(); }
        }

        private void Unlink(GameplayAbilityTask task)
        {
            if (OwnsAbilityTasks)
            {
                var origin = task.Ability;
                var prev = task.PrevInAbility;
                var next = task.NextInAbility;
                if (prev != null) prev.NextInAbility = next; else origin.TaskHead = next;
                if (next != null) next.PrevInAbility = prev; else origin.TaskTail = prev;
                task.PrevInAbility = task.NextInAbility = null;
                origin.RegisteredTasks--;
                MarkIdleIfNeeded(origin);
            }
            task.Host = null;
            Count--;
            int slot = task.Slot;
            _slots[slot] = null;
            if (_visits == 0) TrimOrCompact();
        }

        private void EndVisit() { if (--_visits == 0 && Count != _slotCount) TrimOrCompact(); }

        private void TrimOrCompact()
        {
            if (Count == 0) { _slotCount = 0; return; }
            while (_slots[_slotCount - 1] == null) _slotCount--;
            if (Count * 2 <= _slotCount) Compact();
        }

        private void Compact()
        {
            if (Count == 0) { _slotCount = 0; return; }
            int write = 0;
            for (int i = 0; i < _slotCount; i++)
                if (_slots[i] is { } t)
                {
                    if (write != i) _slots[write] = t;
                    t.Slot = write++;
                }
            Array.Clear(_slots, write, _slotCount - write);
            _slotCount = write;
        }

        private void MarkIdleIfNeeded(GameplayAbilitySpec origin)
        {
            if (origin.AutoEndWhenIdle && origin.IsActive && origin.ActiveOwnedTasks == 0)
                NeedsIdleSweep = true;
        }

        public bool Cancel(GameplayAbilityTask task)
        {
            if (task?.Host != this) return false;
            GameplayAbilitySpec origin = OwnsAbilityTasks ? task.Ability : null;
            Unlink(task);
            task.CancelInternal();
            if (origin != null) MarkIdleIfNeeded(origin);
            return true;
        }

        internal void Cancel(GameplayAbilitySpec ability, int activationVersion)
        {
            if (ability != null && OwnsAbilityTasks)
            {
                if (ability.RegisteredTasks == 0) return;
                _visits++;
                try
                {
                    for (var t = ability.TaskTail; t != null;)
                    {
                        var prev = t.PrevInAbility;
                        if (t.ActivationVersion == activationVersion)
                        {
                            Cancel(t);
                            if (prev != null && (prev.Host != this || !ReferenceEquals(prev.Ability, ability)))
                            { t = ability.TaskTail; continue; }
                        }
                        t = prev;
                    }
                }
                finally { EndVisit(); }
                return;
            }
            _visits++;
            try
            {
                for (int i = _slotCount - 1; i >= 0; i--)
                    if (_slots[i] is { } t && (ability == null ||
                        (ReferenceEquals(t.Ability, ability) && t.ActivationVersion == activationVersion))) Cancel(t);
            }
            finally { EndVisit(); }
        }

        public void Clear()
        {
            if (_clearing) return;
            _clearing = true;
            try { Cancel(null, 0); CurrentTask = null; NeedsIdleSweep = false; }
            finally { _clearing = false; }
        }
    }
}
