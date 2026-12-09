using System;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine.UIElements;
using ZFramework.GAS.Unity;

namespace ZFramework.GAS.Editor
{
    public enum SkillSourceKind { Target, Point }

    /// <summary>Declare a suggestion on an editor class. A prefix opts just that family into typo warnings.</summary>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
    public sealed class SkillSourceAttribute : Attribute
    {
        public SkillSourceKind Kind { get; }
        public string Key { get; }
        public string Label { get; }
        public string ValidatePrefix { get; set; }

        public SkillSourceAttribute(SkillSourceKind kind, string key, string label)
        { Kind = kind; Key = key; Label = label; }
    }

    internal static class SkillSourcePicker
    {
        static readonly SkillSourceAttribute[] Entries = TypeCache.GetTypesWithAttribute<SkillSourceAttribute>()
            .SelectMany(t => t.GetCustomAttributes<SkillSourceAttribute>(false))
            .Where(e => !string.IsNullOrWhiteSpace(e.Key) && !string.IsNullOrWhiteSpace(e.Label))
            .OrderBy(e => e.Label, StringComparer.Ordinal).ThenBy(e => e.Key, StringComparer.Ordinal).ToArray();

        internal static bool Unknown(SerializedProperty field)
        {
            if (Entries.Length == 0 || string.IsNullOrWhiteSpace(field.stringValue)) return false;
            int dot = field.propertyPath.LastIndexOf('.');
            if (dot < 0) return false;
            var owner = field.serializedObject.FindProperty(field.propertyPath.Substring(0, dot));
            SkillSourceKind kind;
            if (owner?.propertyType == SerializedPropertyType.ManagedReference && owner.managedReferenceValue is SelectPointsAction)
                kind = SkillSourceKind.Point;
            else if (owner?.type == nameof(TargetQuery) &&
                     owner.FindPropertyRelative("kind").intValue == (int)TargetQueryKind.Project)
                kind = SkillSourceKind.Target;
            else return false;
            string key = field.stringValue;
            bool check = false;
            foreach (var entry in Entries)
            {
                if (entry.Kind != kind) continue;
                if (entry.Key == key) return false;
                if (!string.IsNullOrEmpty(entry.ValidatePrefix) && key.StartsWith(entry.ValidatePrefix, StringComparison.Ordinal))
                    check = true;
            }
            return check;
        }

        internal static VisualElement Create(SerializedProperty key, SkillSourceKind kind, string label)
        {
            var root = new VisualElement();
            var text = new TextField(label);
            text.BindProperty(key);
            var choices = Entries.Where(e => e.Kind == kind).ToArray();
            if (choices.Length != 0)
            {
                var picker = new ToolbarMenu();
                foreach (var option in choices)
                    picker.menu.AppendAction(option.Label + " · " + option.Key, _ => text.value = option.Key,
                        _ => text.value == option.Key ? DropdownMenuAction.Status.Checked : DropdownMenuAction.Status.Normal);
                void Refresh(string value) => picker.text = choices.FirstOrDefault(e => e.Key == value)?.Label ?? "选择项目来源";
                Refresh(key.stringValue);
                text.RegisterValueChangedCallback(e => Refresh(e.newValue));
                picker.TrackPropertyValue(key, p => Refresh(p.stringValue));
                root.Add(picker);
            }
            root.Add(text); // Unlisted and dynamically generated keys stay editable.
            return root;
        }
    }

    [CustomPropertyDrawer(typeof(SkillPointKeyAttribute))]
    public sealed class SkillPointKeyDrawer : PropertyDrawer
    {
        public override VisualElement CreatePropertyGUI(SerializedProperty property)
            => SkillSourcePicker.Create(property, SkillSourceKind.Point, "位置来源");
    }
}
