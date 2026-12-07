using System;
using System.Collections.Generic;

namespace ZFramework.GAS
{
    /// <summary>Explicit owner for detached work. The origin spec is provenance, not lifetime ownership.</summary>
    public sealed class GameplayTaskHost
    {
        // During a traversal slots never move or get reused. New runs append past its initial boundary.
        private readonly List<GameplayAbilityTask> _slots = new();
        internal readonly bool OwnsAbilityTasks;
        public GameplayTaskHost() { }
        internal GameplayTaskHost(bool ownsAbilityTasks) => OwnsAbilityTasks = ownsAbilityTasks;
        private int _visits;
        private bool _clearing, _ticking;
        public GameplayAbilityTask CurrentTask { get; internal set; }
        public int Count { get; private set; }
        public GameplayAbilityTask this[int index]
        {
            get
            {
                if (Count == _slots.Count) return _slots[index];
                if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
                foreach (var task in _slots) if (task != null && index-- == 0) return task;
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
            task.Slot = _slots.Count;
            _slots.Add(task);
            Count++;
            // A cast's lifetime task is normally registered first and is the last one to end.
            if (OwnsAbilityTasks && origin.RegisteredTasks++ == 0) origin.FirstRegisteredTask = task;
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
                for (int i = _slots.Count - 1; i >= 0; i--)
                {
                    var task = _slots[i];
                    if (task == null) continue;
                    CurrentTask = task;
                    task.Advance(deltaTime);
                    if (!task.IsActive && _slots[i] != null) Unlink(task);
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
                origin.RegisteredTasks--;
                if (ReferenceEquals(origin.FirstRegisteredTask, task)) origin.FirstRegisteredTask = null;
            }
            task.Host = null;
            Count--;
            if (_visits == 0 && task.Slot == _slots.Count - 1) _slots.RemoveAt(task.Slot);
            else
            {
                _slots[task.Slot] = null;
                if (_visits == 0) Compact();
            }
        }

        private void EndVisit() { if (--_visits == 0 && Count != _slots.Count) Compact(); }

        private void Compact()
        {
            if (Count == 0) { _slots.Clear(); return; }
            int write = 0;
            for (int i = 0; i < _slots.Count; i++)
                if (_slots[i] is { } t)
                {
                    if (write != i) _slots[write] = t;
                    t.Slot = write++;
                }
            _slots.RemoveRange(write, _slots.Count - write);
        }

        public bool Cancel(GameplayAbilityTask task)
        {
            if (task?.Host != this) return false;
            Unlink(task);
            task.CancelInternal();
            return true;
        }

        internal void Cancel(GameplayAbilitySpec ability, int activationVersion)
        {
            if (ability != null && OwnsAbilityTasks)
            {
                if (ability.RegisteredTasks == 0) return;
                if (ability.RegisteredTasks == 1 && ability.FirstRegisteredTask is { } only)
                {
                    if (only.ActivationVersion == activationVersion) Cancel(only);
                    return;
                }
            }
            _visits++;
            try
            {
                for (int i = _slots.Count - 1; i >= 0; i--)
                    if (_slots[i] is { } t && (ability == null ||
                        (ReferenceEquals(t.Ability, ability) && t.ActivationVersion == activationVersion))) Cancel(t);
            }
            finally { EndVisit(); }
        }

        public void Clear()
        {
            if (_clearing) return;
            _clearing = true;
            try { Cancel(null, 0); CurrentTask = null; }
            finally { _clearing = false; }
        }
    }
}
