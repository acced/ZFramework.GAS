using System;
using System.Collections.Generic;
using System.Globalization;

namespace ZFramework.GAS
{
    public readonly struct AttributeId : IEquatable<AttributeId>
    {
        public readonly int Value;
        public AttributeId(int value) => Value = value;
        public bool Equals(AttributeId other) => Value == other.Value;
        public override bool Equals(object obj) => obj is AttributeId other && Value == other.Value;
        public override int GetHashCode() => Value;
        public override string ToString() => Value.ToString(CultureInfo.InvariantCulture);
        public static bool operator ==(AttributeId left, AttributeId right) => left.Value == right.Value;
        public static bool operator !=(AttributeId left, AttributeId right) => left.Value != right.Value;
    }

    public enum ModifierOperation { Add, Multiply, Divide, Override }

    /// <summary>权威值 BaseValue 与聚合派生值 CurrentValue = (Base + ΣAdd) * ΠMul / ΠDiv（Override 直接覆盖）。</summary>
    public sealed class GameplayAttribute
    {
        private struct ActiveModifier
        {
            public ModifierOperation Operation;
            public float Magnitude;
            public object Source;
            public int StackCount;
        }

        private List<ActiveModifier> _modifiers;
        private float _baseValue, _currentValue;
        private int _version;

        public AttributeId Id { get; }
        public Func<float, float> PreBaseValueChange { get; set; }
        public event Action<GameplayAttribute, float, float> OnBaseValueChanged;
        public event Action<GameplayAttribute, float, float> OnCurrentValueChanged;

        public GameplayAttribute(AttributeId id, float baseValue = 0f)
        {
            if (!float.IsFinite(baseValue))
                throw new ArgumentOutOfRangeException(nameof(baseValue), baseValue, $"Attribute {id} initial base value must be finite.");
            Id = id;
            _baseValue = _currentValue = baseValue;
        }

        public float BaseValue
        {
            get => _baseValue;
            set
            {
                if (!float.IsFinite(value))
                    throw new InvalidOperationException($"Attribute {Id} received a non-finite base value ({value}).");
                if (PreBaseValueChange != null)
                {
                    value = PreBaseValueChange(value);
                    if (!float.IsFinite(value))
                        throw new InvalidOperationException($"Attribute {Id} PreBaseValueChange returned a non-finite value ({value}).");
                }
                if (_baseValue == value) return;

                float prevBase = _baseValue;
                bool hasMods = _modifiers != null && _modifiers.Count > 0;
                float nextCurrent = hasMods ? ComputeCurrentValue(value) : value;
                _baseValue = value;
                if (!hasMods)
                {
                    float prevCurrent = _currentValue;
                    _currentValue = value;
                    int v = ++_version;
                    OnBaseValueChanged?.Invoke(this, prevBase, value);
                    if (_version == v && prevCurrent != value) OnCurrentValueChanged?.Invoke(this, prevCurrent, value);
                    return;
                }
                int version = ++_version;
                OnBaseValueChanged?.Invoke(this, prevBase, value);
                if (_version == version) CommitCurrentValue(nextCurrent);
            }
        }

        public float CurrentValue => _currentValue;

        internal void AddModifier(ModifierOperation operation, float magnitude, object source, int stackCount = 1)
        {
            if (!float.IsFinite(magnitude))
                throw new InvalidOperationException($"Attribute {Id} received a non-finite modifier magnitude ({magnitude}).");
            (_modifiers ??= new List<ActiveModifier>(2)).Add(new ActiveModifier
            {
                Operation = operation, Magnitude = magnitude, Source = source, StackCount = stackCount
            });
            float next;
            try { next = ComputeCurrentValue(_baseValue); }
            catch { _modifiers.RemoveAt(_modifiers.Count - 1); throw; }
            _version++;
            CommitCurrentValue(next);
        }

        internal void RemoveModifiersFromSource(object source)
        {
            if (_modifiers == null || _modifiers.Count == 0) return;
            int write = 0;
            for (int i = 0; i < _modifiers.Count; i++)
                if (!ReferenceEquals(_modifiers[i].Source, source))
                {
                    if (write != i) _modifiers[write] = _modifiers[i];
                    write++;
                }
            if (write == _modifiers.Count) return;
            _modifiers.RemoveRange(write, _modifiers.Count - write);
            _version++;
            CommitCurrentValue(ComputeCurrentValue(_baseValue));
        }

        internal void ValidateStackCount(object source, int stackCount)
        {
            if (_modifiers != null && _modifiers.Count > 0) ComputeCurrentValue(_baseValue, source, stackCount);
        }

        internal void SetSourceStackCount(object source, int stackCount)
        {
            if (_modifiers == null || _modifiers.Count == 0) return;
            float next = ComputeCurrentValue(_baseValue, source, stackCount);
            bool changed = false;
            for (int i = 0; i < _modifiers.Count; i++)
            {
                ActiveModifier m = _modifiers[i];
                if (!ReferenceEquals(m.Source, source) || m.StackCount == stackCount) continue;
                m.StackCount = stackCount;
                _modifiers[i] = m;
                changed = true;
            }
            if (!changed) return;
            _version++;
            CommitCurrentValue(next);
        }

        internal bool TryPreviewCurrentValue(float baseValue, out float value, out float badValue, out bool hasOverride)
            => TryComputeCurrentValue(baseValue, null, 0, out value, out badValue, out hasOverride);

        private float ComputeCurrentValue(float baseValue, object stackSource = null, int stackOverride = 0)
        {
            if (!TryComputeCurrentValue(baseValue, stackSource, stackOverride, out float value, out float bad, out _))
                throw new InvalidOperationException($"Attribute {Id} computed a non-finite value ({bad}).");
            return value;
        }

        private bool TryComputeCurrentValue(float baseValue, object stackSource, int stackOverride,
            out float value, out float badValue, out bool hasOver)
        {
            hasOver = false;
            badValue = 0f;
            if (!float.IsFinite(baseValue)) { value = 0f; badValue = baseValue; return false; }
            if (_modifiers == null || _modifiers.Count == 0) { value = baseValue; return true; }
            float add = 0f, mul = 1f, div = 1f, over = 0f;
            for (int i = 0; i < _modifiers.Count; i++)
            {
                ActiveModifier m = _modifiers[i];
                int stacks = stackSource != null && ReferenceEquals(m.Source, stackSource) ? stackOverride : m.StackCount;
                switch (m.Operation)
                {
                    case ModifierOperation.Add: add += m.Magnitude * stacks; break;
                    case ModifierOperation.Multiply: mul *= stacks == 1 ? m.Magnitude : 1f + (m.Magnitude - 1f) * stacks; break;
                    case ModifierOperation.Divide: div *= stacks == 1 ? m.Magnitude : 1f + (m.Magnitude - 1f) * stacks; break;
                    case ModifierOperation.Override: hasOver = true; over = m.Magnitude; break;
                }
            }
            // Validate underlying formula even under Override so removing Override never poisons cleanup.
            float underlying = (baseValue + add) * mul / div;
            value = hasOver ? over : underlying;
            if (!float.IsFinite(value) || !float.IsFinite(underlying))
            {
                badValue = float.IsFinite(value) ? underlying : value;
                return false;
            }
            return true;
        }

        private void CommitCurrentValue(float value)
        {
            if (value == _currentValue) return;
            float prev = _currentValue;
            _currentValue = value;
            OnCurrentValueChanged?.Invoke(this, prev, value);
        }
    }
}
