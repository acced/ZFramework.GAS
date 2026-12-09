using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using ZFramework.GAS.Unity;

namespace ZFramework.GAS.Editor
{
    public sealed class SkillConfigurationRule : ISkillValidationRule
    {
        public string Id => "GAS_ACTION";
        public void Validate(ValidationContext context, ScriptableObject asset, List<Issue> issues)
        {
            var serialized = context.Document.Serialized(asset);
            void Check(string id, Action build)
            {
                try { build(); }
                catch (Exception error)
                {
                    string path = SkillActionNavigation.FindActionPath(serialized, (error as SkillActionException)?.ActionId) ?? "";
                    context.Add(issues, id, asset, path, error.Message, track: path.Length > 0 ? "@field" : null, elementId: path);
                }
            }
            if (asset is GameplayAbilityAsset skill)
            {
                Check("GAS_DEFINITION", () => _ = skill.Definition);
                Check(Id, () => { skill.ResolveParameters(1); skill.BuildActions(); });
            }
            else if (asset is GameplayEffectAsset definitionEffect) Check("GAS_DEFINITION", () => _ = definitionEffect.Definition);
            else if (SkillEditorExtensions.Supports(asset)) Check(Id, () =>
            {
                SkillEditorExtensions.Timeline.BuildDefinition(asset);
                if (context.Document.Root == null) return;
                var builder = new SkillActionBuildContext(context.Document.Root, new HashSet<string>());
                foreach (var entry in SkillEditorExtensions.Entries(serialized))
                {
                    var actions = new SkillAction[entry.Actions.arraySize];
                    for (int i = 0; i < actions.Length; i++) actions[i] = entry.Actions.GetArrayElementAtIndex(i).managedReferenceValue as SkillAction;
                    builder.Build(actions);
                }
            });
            // Reusable presentation assets acquire their parameter scope at the ability use site.
            if (asset is not GameplayAbilityAsset && context.Document.Root == null) return;
            var known = new Dictionary<string, SkillParameter>();
            foreach (var p in SkillNumberDrawer.Parameters(context.Document.Root ?? asset)) if (p != null) known[p.Id] = p;
            var field = serialized.GetIterator();
            while (field.Next(true))
            {
                // Resolve every effect reference at its use site (cost, cooldown or action). The ability supplies the parameter scope.
                if(asset is not GameplayEffectAsset && field.propertyType==SerializedPropertyType.ObjectReference && field.objectReferenceValue is GameplayEffectAsset effect){
                    foreach(string id in SkillFlowCommands.RequiredEffectParameters(effect))
                        if(!known.ContainsKey(id))context.Add(issues,Id,asset,field.propertyPath,"引用的效果需要参数 "+id+"，当前作用域没有声明。",track:"@field",elementId:field.propertyPath);
                }
                if(asset is GameplayEffectAsset)continue;
                if (field.propertyType != SerializedPropertyType.String || string.IsNullOrEmpty(field.stringValue)) continue;
                if (field.name == "sourceKey" && SkillSourcePicker.Unknown(field))
                    context.Add(issues, "GAS_SOURCE", asset, field.propertyPath, "项目来源未登记：" + field.stringValue + "。请核对来源键。",
                        IssueSeverity.Warning, track: "@field", elementId: field.propertyPath);
                if (field.name != "parameterId" && field.name != "booleanParameterId") continue;
                int dot = field.propertyPath.LastIndexOf('.');
                var parent = dot >= 0 ? serialized.FindProperty(field.propertyPath.Substring(0, dot)) : null;
                var kind = parent?.FindPropertyRelative("kind");
                // Magnitude fields are inactive for fixed/source-only values.
                if (parent?.FindPropertyRelative("captureAttributeId") != null && kind != null && (MagnitudeKind)kind.intValue != MagnitudeKind.Parameter) continue;
                known.TryGetValue(field.stringValue, out var declared);
                var required = field.name == "booleanParameterId" ? SkillParameterKind.Bool : (SkillParameterKind?)null;
                if (declared != null && required.HasValue && declared.kind != required)
                    context.Add(issues, Id, asset, field.propertyPath, "此处需要 " + required + " 参数。", track:"@field", elementId:field.propertyPath);
                if (declared == null) context.Add(issues, Id, asset, field.propertyPath, "引用的技能参数未声明。请重新绑定。", track:"@field", elementId:field.propertyPath);
            }
        }
    }
}
