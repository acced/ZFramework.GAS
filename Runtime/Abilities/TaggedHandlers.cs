using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using GameplayTags;

namespace ZFramework.GAS
{
    // Shared dispatch contract: a nested publish sees new registrations, an outer publish does not.
    internal sealed class TaggedHandlers<T>
    {
        private struct Entry { public Action<T> Handler; public long Version; }

        private readonly struct Key : IEquatable<Key>
        {
            public readonly object Target;
            public readonly int TagIndex;
            public Key(object target, int tagIndex) { Target = target; TagIndex = tagIndex; }
            public bool Equals(Key other) => TagIndex == other.TagIndex && ReferenceEquals(Target, other.Target);
            public override bool Equals(object obj) => obj is Key other && Equals(other);
            public override int GetHashCode() => (RuntimeHelpers.GetHashCode(Target) * 397) ^ TagIndex;
        }

        private List<Entry>[] _globalBuckets = Array.Empty<List<Entry>>();
        private int[] _targetedTagCounts = Array.Empty<int>();
        private Dictionary<Key, List<Entry>> _targeted;
        private List<Key> _emptyKeys;
        private int _handlerCount, _globalCount, _dispatchDepth;
        private long _sequence;
        private bool _needsCompaction;

        public int Count => _handlerCount;

        public int Dispatch(GameplayTag tag, object target, in T parameters)
        {
            if (_handlerCount == 0 || !tag.IsValid) return 0;

            int dispatched = 0;
            long snapshot = ++_sequence;
            List<Entry>[] globals = _globalCount > 0 ? _globalBuckets : null;
            int[] targetedCounts = target != null && _handlerCount > _globalCount ? _targetedTagCounts : null;
            _dispatchDepth++;
            try
            {
                ReadOnlySpan<GameplayTag> hierarchy = tag.HierarchyTags;
                for (int h = 0; h < hierarchy.Length; h++)
                {
                    int idx = hierarchy[h].RuntimeIndex;
                    if (globals != null && (uint)idx < (uint)globals.Length && globals[idx] is { Count: > 0 } g)
                        dispatched += DispatchBucket(g, in parameters, snapshot);
                    if (targetedCounts != null && (uint)idx < (uint)targetedCounts.Length && targetedCounts[idx] > 0 &&
                        _targeted.TryGetValue(new Key(target, idx), out var t))
                        dispatched += DispatchBucket(t, in parameters, snapshot);
                }
            }
            finally
            {
                if (--_dispatchDepth == 0 && _needsCompaction) Compact();
            }
            return dispatched;
        }

        public void Clear()
        {
            _handlerCount = _globalCount = 0;
            if (_targetedTagCounts.Length > 0) Array.Clear(_targetedTagCounts, 0, _targetedTagCounts.Length);
            if (_dispatchDepth == 0)
            {
                for (int i = 0; i < _globalBuckets.Length; i++) _globalBuckets[i]?.Clear();
                _targeted?.Clear();
                _needsCompaction = false;
                return;
            }
            for (int i = 0; i < _globalBuckets.Length; i++) NullOut(_globalBuckets[i]);
            if (_targeted != null) foreach (var list in _targeted.Values) NullOut(list);
            _needsCompaction = true;
        }

        public void Add(GameplayTag cueTag, object target, Action<T> handler)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            int idx = cueTag.RuntimeIndex;
            List<Entry> list;
            if (target == null)
            {
                if (idx >= _globalBuckets.Length) Array.Resize(ref _globalBuckets, Math.Max(idx + 1, _globalBuckets.Length * 2));
                list = _globalBuckets[idx] ??= new List<Entry>(1);
                _globalCount++;
            }
            else
            {
                _targeted ??= new Dictionary<Key, List<Entry>>();
                var key = new Key(target, idx);
                if (!_targeted.TryGetValue(key, out list)) _targeted.Add(key, list = new List<Entry>(1));
                if (idx >= _targetedTagCounts.Length) Array.Resize(ref _targetedTagCounts, Math.Max(idx + 1, _targetedTagCounts.Length * 2));
                _targetedTagCounts[idx]++;
            }
            list.Add(new Entry { Handler = handler, Version = _sequence });
            _handlerCount++;
        }

        public bool Remove(GameplayTag cueTag, object target, Action<T> handler)
        {
            if (handler == null) return false;
            int idx = cueTag.RuntimeIndex;
            List<Entry> list;
            if (target == null)
            {
                if ((uint)idx >= (uint)_globalBuckets.Length || (list = _globalBuckets[idx]) == null) return false;
            }
            else if (_targeted == null || !_targeted.TryGetValue(new Key(target, idx), out list)) return false;

            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Handler != handler) continue;
                _handlerCount--;
                if (target == null) _globalCount--; else _targetedTagCounts[idx]--;
                if (_dispatchDepth > 0) { list[i] = default; _needsCompaction = true; }
                else { list.RemoveAt(i); if (target != null && list.Count == 0) _targeted.Remove(new Key(target, idx)); }
                return true;
            }
            return false;
        }

        private static void NullOut(List<Entry> list)
        {
            if (list == null) return;
            for (int i = 0; i < list.Count; i++) list[i] = default;
        }

        private static int DispatchBucket(List<Entry> list, in T parameters, long snapshot)
        {
            int dispatched = 0, count = list.Count;
            for (int i = 0; i < count; i++)
            {
                Entry e = list[i];
                if (e.Handler == null || e.Version >= snapshot) continue;
                e.Handler.Invoke(parameters);
                dispatched++;
            }
            return dispatched;
        }

        private void Compact()
        {
            _needsCompaction = false;
            for (int i = 0; i < _globalBuckets.Length; i++)
                _globalBuckets[i]?.RemoveAll(static e => e.Handler == null);
            if (_targeted == null) return;
            _emptyKeys?.Clear();
            foreach (var pair in _targeted)
            {
                pair.Value.RemoveAll(static e => e.Handler == null);
                if (pair.Value.Count == 0) (_emptyKeys ??= new List<Key>()).Add(pair.Key);
            }
            if (_emptyKeys == null) return;
            for (int i = 0; i < _emptyKeys.Count; i++) _targeted.Remove(_emptyKeys[i]);
            _emptyKeys.Clear();
        }
    }
}
