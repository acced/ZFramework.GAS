using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;
using ZFramework.GAS.Unity;

namespace ZFramework.GAS.Editor
{
    [CustomPropertyDrawer(typeof(SkillParameter))]
    public sealed class SkillParameterDrawer : PropertyDrawer
    {
        private static readonly (string path, string label)[] Fields = {
            ("displayName", "显示名称"), ("description", "说明"), ("kind", "类型"),
            ("defaultValue", "默认值"), ("levels", "等级数值")
        };
        private static string Title(SerializedProperty property)
        {
            string name = property.FindPropertyRelative("displayName").stringValue;
            return string.IsNullOrWhiteSpace(name) ? "未命名参数" : name;
        }
        public override VisualElement CreatePropertyGUI(SerializedProperty property)
        {
            // Bind expansion once; a click changes only isExpanded, never the asset or Undo.
            var fold = new Foldout { text = Title(property), value = property.isExpanded, bindingPath = property.propertyPath,
                tooltip = "参数 ID：" + property.FindPropertyRelative("id").stringValue };
            fold.AddToClassList("skill-parameter");
            foreach (var field in Fields) fold.Add(new PropertyField(property.FindPropertyRelative(field.path), field.label));
            var displayName = property.FindPropertyRelative("displayName");
            fold.TrackPropertyValue(displayName, p => fold.text = string.IsNullOrWhiteSpace(p.stringValue) ? "未命名参数" : p.stringValue);
            return fold;
        }
    }
}
