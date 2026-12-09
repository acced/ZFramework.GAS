using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;
using ZFramework.GAS.Unity;

namespace ZFramework.GAS.Editor.Tests
{
    public sealed class FlowCommandTests
    {
        [SkillSource(SkillSourceKind.Target, "testlane.unit", "测试目标", ValidatePrefix = "testlane.")]
        [SkillSource(SkillSourceKind.Point, "testlane.cell", "测试位置", ValidatePrefix = "testlane.")]
        sealed class TestCatalog { }

        [Test]
        public void SourcePickerWritesTheBoundKeySupportsUndoAndLeavesOtherProvidersAlone()
        {
            var asset = ScriptableObject.CreateInstance<GameplayAbilityAsset>();
            var host = ScriptableObject.CreateInstance<EditorWindow>();
            try
            {
                asset.activationActions = new SkillAction[] {
                    new SelectTargetsAction { targets = new TargetQuery { kind = TargetQueryKind.Project, sourceKey = "testlane.typo" } },
                    new SelectPointsAction { sourceKey = "testlane.unit" }
                };
                using var so = new SerializedObject(asset);
                var query = so.FindProperty("activationActions.Array.data[0].targets");
                var key = query.FindPropertyRelative("sourceKey");
                var point = so.FindProperty("activationActions.Array.data[1].sourceKey");
                Assert.IsTrue(SkillSourcePicker.Unknown(key));
                Assert.IsTrue(SkillSourcePicker.Unknown(point));
                host.Show();
                var field = new TargetQueryDrawer().CreatePropertyGUI(query);
                host.rootVisualElement.Add(field);
                field.Bind(so);
                var menu = field.Q<ToolbarMenu>().menu;
                var actions = menu.MenuItems().OfType<DropdownMenuAction>();
                Assert.IsFalse(actions.Any(a => a.name.EndsWith("testlane.cell")));
                actions.Single(a => a.name.EndsWith("testlane.unit")).Execute();
                Assert.AreEqual("testlane.unit", ((SelectTargetsAction)asset.activationActions[0]).targets.sourceKey);
                Assert.IsFalse(SkillSourcePicker.Unknown(key));
                Undo.PerformUndo();
                so.Update();
                Assert.AreEqual("testlane.typo", key.stringValue);
                var points = new SkillPointKeyDrawer().CreatePropertyGUI(point);
                host.rootVisualElement.Add(points);
                points.Bind(so);
                points.Q<ToolbarMenu>().menu.MenuItems().OfType<DropdownMenuAction>()
                    .Single(a => a.name.EndsWith("testlane.cell")).Execute();
                Assert.AreEqual("testlane.cell", ((SelectPointsAction)asset.activationActions[1]).sourceKey);
                query.FindPropertyRelative("kind").intValue = (int)TargetQueryKind.Hitbox;
                Assert.IsFalse(SkillSourcePicker.Unknown(key));
                point.stringValue = "other.dynamic";
                Assert.IsFalse(SkillSourcePicker.Unknown(point));
            }
            finally { host.Close(); UnityEngine.Object.DestroyImmediate(asset); }
        }

        [Test] public void MovingAcrossBranchesKeepsIdsAndUndoRestoresOriginalOrder()
        {
            var root=ScriptableObject.CreateInstance<GameplayAbilityAsset>();
            try
            {
                var first=new ConditionalAction();var second=new ApplyEffectAction();
                root.activationActions=new SkillAction[]{first,second};
                string prefix="activationActions.Array.data[0]";
                SkillFlowCommands.Move(null,root,"activationActions.Array.data[1]",prefix+".whenFalse",-1);
                Assert.AreEqual(1,root.activationActions.Length);
                Assert.AreEqual(second.Id,((ConditionalAction)root.activationActions[0]).whenFalse[0].Id);
                Undo.PerformUndo(); Assert.AreEqual(2,root.activationActions.Length);Assert.AreEqual(second.Id,root.activationActions[1].Id);
                Undo.PerformRedo(); Assert.AreEqual(1,root.activationActions.Length);
                using var so=new SerializedObject(root);SkillActionClipboard.Copy(root.activationActions[0]);
                SkillActionClipboard.Paste(so.FindProperty("activationActions"),1);so.ApplyModifiedProperties();
                var copy=(ConditionalAction)root.activationActions[1]; Assert.AreNotEqual(first.Id,copy.Id); Assert.AreNotEqual(second.Id,copy.whenFalse[0].Id);
            }
            finally{UnityEngine.Object.DestroyImmediate(root);}
        }

        [Test] public void DuplicatingAnActionPreservesThePreviousClipboard(){
            var m=ScriptableObject.CreateInstance<GameplayAbilityAsset>();
            try{
                SkillActionClipboard.Copy(new ConditionalAction());
                using var so=new SerializedObject(m);var list=so.FindProperty("activationActions");
                SkillActionClipboard.Duplicate(list,0,new SendGameplayEventAction());
                SkillActionClipboard.Paste(list,1);so.ApplyModifiedProperties();
                Assert.IsInstanceOf<SendGameplayEventAction>(m.activationActions[0]);Assert.IsInstanceOf<ConditionalAction>(m.activationActions[1]);
                Assert.AreNotEqual(m.activationActions[0].Id,m.activationActions[1].Id);
            }finally{UnityEngine.Object.DestroyImmediate(m);}
        }

        [Test] public void RingRetainsLatest4096InOrder()
        {
            var history=new SkillHistory();
            for(int i=0;i<4107;i++) history.Add(new SkillTrace(TraceKind.动作开始,"记录",cast:i));
            Assert.AreEqual(4096,history.Count);Assert.AreEqual(11,history[0].Cast); Assert.AreEqual(4106,history[4095].Cast);
        }
    }
}
