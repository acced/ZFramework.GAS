using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;
using ZFramework.GAS.Unity;
using Object = UnityEngine.Object;

namespace ZFramework.GAS.Editor
{
    [CustomPropertyDrawer(typeof(SkillNumber))]
    public sealed class SkillNumberDrawer : PropertyDrawer
    {
        public override VisualElement CreatePropertyGUI(SerializedProperty property)
        {
            var root = new VisualElement();
            var all = Parameters(property).Where(p => p != null).ToArray();
            var id = property.FindPropertyRelative("parameterId");
            var constant = new PropertyField(property.FindPropertyRelative("value"), "固定值");
            var scale = new PropertyField(property.FindPropertyRelative("coefficient"), "参数系数");
            void Refresh() { bool bound = !string.IsNullOrEmpty(id.stringValue); constant.style.display = bound ? DisplayStyle.None : DisplayStyle.Flex; scale.style.display = bound ? DisplayStyle.Flex : DisplayStyle.None; }
            var menu = SkillParameterReferenceDrawer.Picker(id, all, property.displayName, "固定值", "缺失参数 · " + id.stringValue, Refresh);
            root.Add(menu); root.Add(constant); root.Add(scale);
            bool CanDrop() => DragAndDrop.GetGenericData("GAS.SkillParameter") is string pid && all.Any(p => p.Id == pid && p.kind != SkillParameterKind.Bool);
            root.RegisterCallback<DragUpdatedEvent>(e => { if (CanDrop()) { DragAndDrop.visualMode = DragAndDropVisualMode.Link; e.StopPropagation(); } });
            root.RegisterCallback<DragPerformEvent>(e =>
            {
                if (!CanDrop()) return;
                DragAndDrop.AcceptDrag();
                string pid = (string)DragAndDrop.GetGenericData("GAS.SkillParameter");
                menu.index = 1 + Array.FindIndex(all, p => p.Id == pid);
                e.StopPropagation();
            });
            Refresh();
            return root;
        }
        internal static IEnumerable<SkillParameter> Parameters(SerializedProperty property)
            => Parameters(property.serializedObject.targetObject);
        public static IEnumerable<SkillParameter> Parameters(Object asset)
            => (asset as GameplayAbilityAsset ?? AssetDatabase.LoadMainAssetAtPath(AssetDatabase.GetAssetPath(asset)) as GameplayAbilityAsset)?.parameters ?? Array.Empty<SkillParameter>();
    }

    [CustomPropertyDrawer(typeof(SkillParameterReferenceAttribute))]
    public sealed class SkillParameterReferenceDrawer : PropertyDrawer
    {
        public override VisualElement CreatePropertyGUI(SerializedProperty property)
            => Picker(property, SkillNumberDrawer.Parameters(property), property.displayName);

        internal static PopupField<string> Picker(SerializedProperty property, IEnumerable<SkillParameter> parameters, string label,
            string emptyLabel = "未绑定", string missingLabel = "引用的参数已不存在", Action onChanged = null)
        {
            var all = parameters.Where(p => p != null).ToArray();
            var names = new List<string> { emptyLabel };
            names.AddRange(all.Select((p, i) => p.displayName + " · " + p.kind + " #" + (i + 1)));
            int index = Array.FindIndex(all, p => p.Id == property.stringValue) + 1;
            if (index == 0 && !string.IsNullOrEmpty(property.stringValue)) { names.Add(missingLabel); index = names.Count - 1; }
            var popup = new PopupField<string>(label, names, index) { tooltip = property.stringValue };
            popup.RegisterValueChangedCallback(e =>
            {
                int selected = names.IndexOf(e.newValue);
                if (selected < 0 || selected > all.Length) return;
                property.serializedObject.Update();
                property.stringValue = selected == 0 ? "" : all[selected - 1].Id;
                property.serializedObject.ApplyModifiedProperties();
                popup.tooltip = property.stringValue;
                onChanged?.Invoke();
            });
            popup.TrackPropertyValue(property, p =>
            {
                int current = Array.FindIndex(all, item => item.Id == p.stringValue) + 1;
                if (current >= 0 && current < names.Count) popup.SetValueWithoutNotify(names[current]);
                popup.tooltip = p.stringValue;
                onChanged?.Invoke();
            });
            return popup;
        }
    }
}
