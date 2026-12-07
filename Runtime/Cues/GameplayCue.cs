using GameplayTags;
using System;

namespace ZFramework.GAS
{
    public enum GameplayCueEvent { Executed, OnActive, Removed }

    public readonly struct GameplayCueParameters
    {
        public readonly GameplayTag CueTag;
        public readonly GameplayCueEvent Event;
        public readonly object Target;
        public readonly object Source;
        public readonly int StackCount;

        public GameplayCueParameters(GameplayTag cueTag, GameplayCueEvent cueEvent, object target, object source, int stackCount)
        {
            CueTag = cueTag; Event = cueEvent; Target = target; Source = source; StackCount = stackCount;
        }
    }

    /// <summary>按标签层级与可选目标分桶索引的 Cue 路由器，O(depth) 零分配派发。</summary>
    public sealed class GameplayCueRouter
    {
        private readonly TaggedHandlers<GameplayCueParameters> _handlers = new();
        public int HandlerCount => _handlers.Count;

        public void Register(GameplayTag cueTag, Action<GameplayCueParameters> handler)
            => RegisterTo(cueTag, null, handler);

        public void Register(GameplayTag cueTag, object target, Action<GameplayCueParameters> handler)
            => RegisterTo(cueTag, target ?? throw new ArgumentNullException(nameof(target)), handler);

        public bool Unregister(GameplayTag cueTag, Action<GameplayCueParameters> handler)
            => cueTag.IsValid && _handlers.Remove(cueTag, null, handler);

        public bool Unregister(GameplayTag cueTag, object target, Action<GameplayCueParameters> handler)
            => target != null && cueTag.IsValid && _handlers.Remove(cueTag, target, handler);

        private void RegisterTo(GameplayTag cueTag, object target, Action<GameplayCueParameters> handler)
        {
            if (!cueTag.IsValid) throw new ArgumentException("Cue tag is not valid.", nameof(cueTag));
            _handlers.Add(cueTag, target, handler);
        }

        public int Dispatch(in GameplayCueParameters parameters)
        {
            GasDebugHooks.NotifyCue(parameters);
            return _handlers.Dispatch(parameters.CueTag, parameters.Target, in parameters);
        }

        public void Clear() => _handlers.Clear();
    }
}
