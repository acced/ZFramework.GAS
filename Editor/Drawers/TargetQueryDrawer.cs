using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine.UIElements;
using ZFramework.GAS.Unity;

namespace ZFramework.GAS.Editor
{
    [CustomPropertyDrawer(typeof(TargetQuery))]
    public sealed class TargetQueryDrawer : PropertyDrawer
    {
        public override VisualElement CreatePropertyGUI(SerializedProperty property)
        {
            var root = new Foldout { text = property.displayName, value = true };
            PropertyField Field(string name, string label)
            {
                var field = new PropertyField(property.FindPropertyRelative(name), label);
                root.Add(field); return field;
            }
            var kind = property.FindPropertyRelative("kind");
            Field("kind", "命中来源");
            var key = SkillSourcePicker.Create(property.FindPropertyRelative("sourceKey"), SkillSourceKind.Target, "项目来源键");
            var menu = key.Q<ToolbarMenu>();
            var input = key.Q<TextField>();
            root.Add(key);
            var hint = new HelpBox("", HelpBoxMessageType.Info); root.Add(hint);
            var origin = Field("origin", "查询原点"); var radius = Field("radius", "半径 / 长度");
            var angle = Field("angle", "扇形角度"); var width = Field("width", "宽"); var height = Field("height", "高");
            var layer = Field("layerMask", "目标碰撞层");
            Field("relation", "目标关系"); var self = Field("excludeSelf", "排除自身"); var limit = Field("maxTargets", "最大目标数");
            Field("requiredTags", "必需标签"); Field("anyTags", "任一标签"); Field("blockedTags", "排除标签");
            void Refresh(SerializedProperty p)
            {
                var mode = (TargetQueryKind)p.intValue;
                bool volume = TargetQuery.IsVolume(mode);
                void Show(VisualElement e, bool show) => e.style.display = show ? DisplayStyle.Flex : DisplayStyle.None;
                Show(key, mode is TargetQueryKind.Hitbox or TargetQueryKind.Project);
                if (menu != null) Show(menu, mode == TargetQueryKind.Project);
                input.label = mode == TargetQueryKind.Hitbox ? "碰撞体槽位" : "项目来源键";
                hint.text = mode switch {
                    TargetQueryKind.Hitbox => "在单位的 Skill Hitboxes 组件绑定武器 Collider，填写相同的槽位名。",
                    TargetQueryKind.Project => "由单位接入的 ISkillTargetSource 提供对象；几何预演不执行项目逻辑。",
                    TargetQueryKind.FixedTarget => "使用施放或当前分支指定的单位，不需要 Collider。", _ => "" };
                Show(hint, hint.text.Length > 0);
                Show(origin, volume && mode != TargetQueryKind.TargetPoint); Show(radius, volume);
                Show(width, volume && mode == TargetQueryKind.Line); Show(height, volume && mode == TargetQueryKind.Line);
                Show(angle, volume && mode == TargetQueryKind.Sector);
                Show(layer, volume || mode == TargetQueryKind.Hitbox);
                Show(self, mode != TargetQueryKind.Self);
                Show(limit, mode is not (TargetQueryKind.FixedTarget or TargetQueryKind.Self));
            }
            Refresh(kind); root.TrackPropertyValue(kind, Refresh);
            return root;
        }
    }
}
