using System;
using System.Buffers;
using System.Collections.Generic;
using System.ComponentModel;
using GameplayTags;
using UnityEngine;

namespace ZFramework.GAS.Unity
{
    [AttributeUsage(AttributeTargets.Field)]
    public sealed class FlowFieldAttribute : Attribute
    {
        public string Label { get; }
        public string Child { get; }
        public FlowFieldAttribute(string label, string child = null) { Label = label; Child = child; }
    }

    [AttributeUsage(AttributeTargets.Field)]
    public sealed class FlowBranchAttribute : Attribute
    {
        public string Label { get; }
        public FlowBranchAttribute(string label) => Label = label;
    }

    [Serializable]
    public abstract class SkillAction
    {
        [SerializeField, HideInInspector] private string id = Guid.NewGuid().ToString("N");
        public string Id => id;
        public string displayName;

        public abstract SkillActionDefinition Build(SkillActionBuildContext builder);
        public virtual bool IsDetachedBranch(string field) => false;

        protected SkillActionDefinition[] BuildBranch(SkillActionBuildContext builder, string field, SkillAction[] children)
            => IsDetachedBranch(field) ? builder.BuildDetached(children) : builder.Build(children);

        protected SkillActionDefinition Define(string label, Action<SkillExecutionContext> execute)
            => new DelegateSkillAction(id, string.IsNullOrEmpty(displayName) ? label : displayName, execute);
    }

    public abstract class SkillActionDefinition
    {
        public string Id { get; }
        public string Label { get; }
        protected SkillActionDefinition(string id, string label) { Id = id; Label = label; }
        public abstract void Execute(SkillExecutionContext context);
    }

    internal sealed class DelegateSkillAction : SkillActionDefinition
    {
        private readonly Action<SkillExecutionContext> _execute;
        public DelegateSkillAction(string id, string label, Action<SkillExecutionContext> execute) : base(id, label) => _execute = execute;
        public override void Execute(SkillExecutionContext context) => _execute(context);
    }

    public class SkillActionException : InvalidOperationException
    {
        public string ActionId { get; }
        public SkillActionException(string id, string message, Exception inner = null) : base(message, inner) => ActionId = id;
    }

    public sealed class SkillOwnershipException : SkillActionException
    {
        public SkillOwnershipException(string id)
            : base(id, "独立任务回调或取消分支不能启动技能所属任务；请选择 Scene 归属或同步动作。") { }
    }

    public sealed class SkillActionBuildContext
    {
        private readonly ScriptableObject _owner;
        private readonly HashSet<string> _ids;
        private bool _allowsAbilityTasks = true;

        public SkillActionBuildContext(ScriptableObject owner = null, HashSet<string> entryIds = null)
        {
            _owner = owner; _ids = entryIds ?? new HashSet<string>();
        }

        private SkillParameter Parameter(string id)
        {
            SkillParameter[] list = ((GameplayAbilityAsset)_owner).parameters;
            if (list != null)
                for (int i = 0; i < list.Length; i++)
                    if (list[i] != null && list[i].Id == id) return list[i];
            throw new InvalidOperationException("缺少参数: " + id);
        }

        public void Number(SkillNumber number, float min = float.MinValue, float max = float.MaxValue, bool integer = false)
        {
            if (!string.IsNullOrEmpty(number.parameterId))
            {
                if (_owner is not GameplayAbilityAsset) return;
                SkillParameter p = Parameter(number.parameterId);
                if (p.kind == SkillParameterKind.Bool) throw new InvalidOperationException("数值绑定不能使用 Bool。");
                if (p.levels == null || p.levels.Length == 0) Number(new SkillNumber(p.defaultValue * number.coefficient), min, max, integer);
                else for (int i = 0; i < p.levels.Length; i++) Number(new SkillNumber(p.levels[i] * number.coefficient), min, max, integer);
                return;
            }
            float v = number.value;
            if (!float.IsFinite(v) || v < min || v > max || (integer && v != Mathf.Floor(v)))
                throw new InvalidOperationException("动作数值超出允许范围。");
        }

        internal void RequireKind(string id, SkillParameterKind kind)
        {
            if (!string.IsNullOrEmpty(id) && _owner is GameplayAbilityAsset && Parameter(id).kind != kind)
                throw new InvalidOperationException($"参数 {id} 必须是 {kind}。");
        }

        public void Query(TargetQuery query)
        {
            if (query == null || query.maxTargets < 1 || query.maxTargets > 256)
                throw new InvalidOperationException("目标查询容量必须为 1–256。");
            if (query.kind is TargetQueryKind.Hitbox or TargetQueryKind.Project && string.IsNullOrWhiteSpace(query.sourceKey))
                throw new InvalidOperationException("请选择碰撞体槽位或填写项目目标来源键。");
            if (TargetQuery.IsVolume(query.kind)) Number(query.radius, 0f);
            if (query.kind == TargetQueryKind.Line) { Number(query.width, 0f); Number(query.height, 0f); }
            if (query.kind == TargetQueryKind.Sector) Number(query.angle, 0f, 360f);
        }

        public void DependsOn(ScriptableObject asset) => DefinitionSource.DependsOn(_owner, asset);
        public void RequireAbilityTask(string id) { if (!_allowsAbilityTasks) throw new SkillOwnershipException(id); }

        public SkillActionDefinition[] BuildDetached(SkillAction[] actions)
        {
            bool prev = _allowsAbilityTasks; _allowsAbilityTasks = false;
            try { return Build(actions); } finally { _allowsAbilityTasks = prev; }
        }

        public SkillActionDefinition[] Build(SkillAction[] actions)
        {
            if (actions == null || actions.Length == 0) return Array.Empty<SkillActionDefinition>();
            var built = new SkillActionDefinition[actions.Length];
            for (int i = 0; i < actions.Length; i++)
            {
                SkillAction action = actions[i] ?? throw new InvalidOperationException("动作列表包含空项。");
                if (string.IsNullOrEmpty(action.Id) || !_ids.Add(action.Id))
                    throw new SkillActionException(action.Id, "动作 ID 缺失或重复。");
                try { built[i] = action.Build(this); }
                catch (SkillActionException) { throw; }
                catch (Exception ex) { throw new SkillActionException(action.Id, ex.Message, ex); }
            }
            return built;
        }
    }

    [Serializable, DisplayName("提交消耗与冷却")]
    public sealed class CommitAbilityAction : SkillAction
    {
        public override SkillActionDefinition Build(SkillActionBuildContext builder)
        {
            builder.RequireAbilityTask(Id);
            return Define("提交消耗与冷却", ctx =>
            {
                if (!ctx.Ability.Owner.CommitAbility(ctx.Ability, ctx.Version).Succeeded && ctx.IsCastActive)
                    ctx.Ability.Owner.EndAbility(ctx.Ability, true);
            });
        }
    }

    [Serializable, DisplayName("施加效果")]
    public sealed class ApplyEffectAction : SkillAction
    {
        [FlowField("效果")] public GameplayEffectAsset effect;
        [FlowField("选敌", nameof(TargetQuery.kind))] public TargetQuery targets = new();

        public override SkillActionDefinition Build(SkillActionBuildContext builder)
        {
            if (effect == null) throw new InvalidOperationException("缺少效果资产。");
            builder.Query(targets);
            builder.DependsOn(effect);
            return FromDefinition(Id, effect.Definition, targets.Build());
        }

        public static SkillActionDefinition FromDefinition(string id, GameplayEffectDefinition effect, TargetQueryDefinition query)
            => new DelegateSkillAction(id, "施加效果", ctx =>
            {
                if (ctx.TryResolveSingleTarget(query, out var single)) { single?.Effects.Apply(ctx.Effect(effect)); return; }
                using var hits = ctx.QueryTargets(query);
                for (int i = 0; i < hits.Count && ctx.CanContinue; i++)
                    if (hits.IsCurrent(i)) hits.Units[i].Effects.Apply(ctx.Effect(effect));
            });
    }

    public enum SkillComparison { GreaterOrEqual, Greater, LessOrEqual, Less, Equal, NotEqual }

    [Serializable, DisplayName("条件分支")]
    public sealed class ConditionalAction : SkillAction
    {
        public static bool Compare(SkillComparison op, float a, float b) => op switch
        {
            SkillComparison.Greater => a > b,
            SkillComparison.GreaterOrEqual => a >= b,
            SkillComparison.Less => a < b,
            SkillComparison.LessOrEqual => a <= b,
            SkillComparison.Equal => a == b,
            _ => a != b,
        };

        [FlowField("需要目标")] public bool requireTarget;
        [SkillParameterReference] public string booleanParameterId;
        public bool testTarget;
        [FlowField("必需标签")] public GameplayTag[] requiredTags = Array.Empty<GameplayTag>();
        public GameplayTag[] blockedTags = Array.Empty<GameplayTag>();
        public bool compareAttribute;
        [AttributeIdField] public int attribute;
        public SkillComparison comparison;
        public SkillNumber value = new(0f);
        [SerializeReference, FlowBranch("满足")] public SkillAction[] whenTrue = Array.Empty<SkillAction>();
        [SerializeReference, FlowBranch("不满足")] public SkillAction[] whenFalse = Array.Empty<SkillAction>();

        public GameplayTagRequirements BuildTagRequirements()
            => GameplayTagRequirements.Create(TagAssetUtility.ToSet(blockedTags).AsSpan(), TagAssetUtility.ToSet(requiredTags).AsSpan());

        public override SkillActionDefinition Build(SkillActionBuildContext builder)
        {
            builder.RequireKind(booleanParameterId, SkillParameterKind.Bool);
            if (compareAttribute) builder.Number(value);

            GameplayTagRequirements req = BuildTagRequirements();
            bool needTarget = requireTarget, target = testTarget, compare = compareAttribute;
            var id = new AttributeId(attribute);
            SkillComparison op = comparison;
            SkillNumber number = value;
            string boolId = booleanParameterId, branchId = Id;
            SkillActionDefinition[] yes = builder.Build(whenTrue), no = builder.Build(whenFalse);

            return Define("条件分支", ctx =>
            {
                AbilitySystemComponent unit = target ? ctx.Target : ctx.Source;
                bool taken = (string.IsNullOrEmpty(boolId) || ctx.Values.Parameters.Get(boolId).Boolean)
                    && (!needTarget || ctx.Target != null)
                    && unit != null && req.Matches(unit.OwnedTags)
                    && (!compare || Compare(op, unit.Attributes.GetCurrent(id), number.Resolve(ctx.Values)));
                SkillActionDebug.Branch(ctx, branchId, taken);
                ctx.Execute(taken ? yes : no);
            });
        }
    }

    [Serializable, DisplayName("发送玩法事件")]
    public sealed class SendGameplayEventAction : SkillAction
    {
        [FlowField("事件")] public GameplayTag tag;
        public TargetQuery targets = new() { kind = TargetQueryKind.Self };
        public bool includePosition;
        public SkillOrigin position;
        public SkillParameterKind payloadKind;
        public SkillNumber payload = new(0f);

        public override SkillActionDefinition Build(SkillActionBuildContext builder)
        {
            builder.Query(targets); builder.Number(payload);
            GameplayTag eventTag = tag.Resolve();
            if (!eventTag.IsValid) throw new InvalidOperationException("缺少有效的 Gameplay 事件标签。");
            TargetQueryDefinition query = targets.Build();
            SkillNumber number = payload; SkillParameterKind kind = payloadKind;
            bool located = includePosition; SkillOrigin origin = position;

            return Define("发送 Gameplay 事件", ctx =>
            {
                System.Numerics.Vector3? pos = null;
                if (located) { Vector3 p = ctx.OriginAt(origin); pos = new System.Numerics.Vector3(p.x, p.y, p.z); }
                var msg = new GameplayEvent(eventTag, ctx.SourceIdentity, SkillParameterValue.FromNumber(kind, number.Resolve(ctx.Values)), ctx.Values, pos);
                if (ctx.TryResolveSingleTarget(query, out var single)) { single?.Events.Send(in msg); return; }
                using var hits = ctx.QueryTargets(query, saturatedMessage: "事件目标查询缓冲已满，请收窄范围或碰撞层。");
                for (int i = 0; i < hits.Count && ctx.CanContinue; i++)
                    if (hits.IsCurrent(i)) hits.Units[i].Events.Send(in msg);
            });
        }
    }

    /// <summary>Return ordered world points. The provider may reuse its memory on the next call.</summary>
    public interface ISkillPointSource
    {
        ReadOnlyMemory<Vector3> GetPoints(string key, SkillExecutionContext cast);
    }

    public sealed class SkillPointKeyAttribute : PropertyAttribute { }

    [Serializable, DisplayName("遍历项目位置")]
    public sealed class SelectPointsAction : SkillAction
    {
        [SkillPointKey, FlowField("位置来源")] public string sourceKey;
        [SerializeReference, FlowBranch("每个位置")] public SkillAction[] actions = Array.Empty<SkillAction>();

        public override SkillActionDefinition Build(SkillActionBuildContext builder)
        {
            string key = sourceKey;
            if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("请填写项目位置来源键。");
            var branch = builder.Build(actions);
            return Define("遍历项目位置", ctx =>
            {
                var source = ctx.Services.Get<ISkillPointSource>() ?? throw new InvalidOperationException("没有接入项目位置来源：" + key);
                var points = source.GetPoints(key, ctx);
                if (points.IsEmpty) return;
                // A child can move an occupant, change the map, or query the same provider recursively.
                var snapshot = ArrayPool<Vector3>.Shared.Rent(points.Length);
                try
                {
                    points.Span.CopyTo(snapshot);
                    for (int i = 0; i < points.Length && ctx.CanContinue; i++)
                        ctx.WithPoint(snapshot[i]).Execute(branch);
                }
                finally { ArrayPool<Vector3>.Shared.Return(snapshot); }
            });
        }
    }

    [Serializable, DisplayName("选择目标")]
    public sealed class SelectTargetsAction : SkillAction
    {
        [FlowField("目标", nameof(TargetQuery.kind))] public TargetQuery targets = new();
        [SerializeReference, FlowBranch("每个目标")] public SkillAction[] actions = Array.Empty<SkillAction>();
        [SerializeReference, FlowBranch("无目标")] public SkillAction[] onEmpty = Array.Empty<SkillAction>();

        public override SkillActionDefinition Build(SkillActionBuildContext builder)
        {
            builder.Query(targets);
            TargetQueryDefinition query = targets.Build();
            SkillActionDefinition[] branch = builder.Build(actions);
            SkillActionDefinition[] empty = builder.Build(onEmpty);

            return Define("选择目标", ctx =>
            {
                using var hits = ctx.QueryTargets(query, saturatedMessage: "目标查询缓冲区已满。");
                // A filtered miss belongs to the parent. Cancellation or stale hits are not misses.
                if (hits.Count == 0 && !hits.Saturated && ctx.CanContinue) ctx.Execute(empty);
                for (int i = 0; i < hits.Count && ctx.CanContinue; i++)
                    if (hits.IsCurrent(i)) ctx.Selected(hits.Units[i], hits.Transforms[i], hits.PointAt(i)).Execute(branch);
            });
        }
    }
}
