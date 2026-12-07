using System;
using GameplayTags;

namespace ZFramework.GAS
{
    /// <summary>Logic messages are separate from presentation Cues.</summary>
    public readonly struct GameplayEvent
    {
        public readonly GameplayTag Tag;
        public readonly object Source;
        public readonly SkillParameterValue Payload;
        public readonly EffectEvaluationContext Context;
        public readonly System.Numerics.Vector3? Position;

        public GameplayEvent(GameplayTag tag, object source, SkillParameterValue payload,
            EffectEvaluationContext context = null, System.Numerics.Vector3? position = null)
        {
            Tag = tag; Source = source; Payload = payload; Context = context; Position = position;
        }
    }

    /// <summary>单位级玩法事件通道：支持全量 <see cref="Received"/> 与层级化 O(depth) 订阅。</summary>
    public sealed class GameplayEventChannel
    {
        private TaggedHandlers<GameplayEvent> _scoped;
        public event Action<GameplayEvent> Received;

        public void Subscribe(GameplayTag tag, Action<GameplayEvent> handler)
        {
            if (!tag.IsValid) throw new ArgumentException("Event tag is not valid.", nameof(tag));
            (_scoped ??= new TaggedHandlers<GameplayEvent>()).Add(tag, null, handler);
        }

        public bool Unsubscribe(GameplayTag tag, Action<GameplayEvent> handler)
            => tag.IsValid && _scoped != null && _scoped.Remove(tag, null, handler);

        public void Send(in GameplayEvent message)
        {
            Received?.Invoke(message);
            _scoped?.Dispatch(message.Tag, null, in message);
        }

        internal void Clear() { Received = null; _scoped?.Clear(); }
    }
}
