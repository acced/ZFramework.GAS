using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEngine;
using ZFramework.GAS.Unity;
using Object = UnityEngine.Object;

namespace ZFramework.GAS.Editor.Tests
{
    // A deliberately tiny project-side board, not rules added to the GAS runtime.
    public sealed class WeaponMechanismAuditTests
    {
        private static readonly AttributeId Hp = new(1);
        private static GameplayEffectDefinition Delta(int value) => new(EffectDurationPolicy.Instant,
            modifiers: new[] { new EffectModifier(Hp, ModifierOperation.Add, EffectMagnitude.Fixed(value)) });
        private static AbilitySystemComponent Unit(int hp)
        {
            var u = new AbilitySystemComponent(); u.Attributes.Add(Hp, hp); return u;
        }
        private static float HP(AbilitySystemComponent u) => u.Attributes.GetCurrent(Hp);
        private sealed class Board : ISkillTargetSource
        {
            public readonly Dictionary<int, AbilitySystemComponent> Cells = new();
            public readonly HashSet<int> Smoke = new();
            public void Collect(string key, SkillExecutionContext c, SkillTargetResults r)
            {
                if (key != "east2") throw new ArgumentException(key);
                for (int cell = 1; cell <= 2; cell++)
                    if (Cells.TryGetValue(cell, out var u)) r.Add(u);
            }
            public void Hit(SkillExecutionContext c, int cell, int delta)
            {
                if (!Cells.TryGetValue(cell, out var u)) return;
                u.Effects.Apply(c.Effect(Delta(delta)));
                if (HP(u) <= 0) Cells.Remove(cell);
            }
        }
        [Serializable] private sealed class Act : SkillAction
        {
            public Action<SkillExecutionContext> Run;
            public override SkillActionDefinition Build(SkillActionBuildContext b) => Define("audit", Run);
        }
        [Serializable] private sealed class DirectHit : SkillAction
        {
            public int Amount;
            public override SkillActionDefinition Build(SkillActionBuildContext b)
                => ApplyEffectAction.FromDefinition(Id, Delta(Amount), new TargetQuery { kind = TargetQueryKind.FixedTarget }.Build());
        }
        private readonly List<GameplayAbilityAsset> _assets = new();
        private GameplayAbilityAsset Asset(params SkillAction[] actions)
        {
            var a = ScriptableObject.CreateInstance<GameplayAbilityAsset>(); _assets.Add(a); a.activationActions = actions; return a;
        }
        [TearDown] public void TearDown() { foreach (var a in _assets) Object.DestroyImmediate(a); _assets.Clear(); }
        private static SkillRunner Runner(AbilitySystemComponent caster, Board board)
        {
            var s = new SkillUnitServices(); s.Set<ISkillTargetSource>(board); s.Set(board); return new SkillRunner(caster, s);
        }
        private static SelectTargetsAction Two(params SkillAction[] actions) => new()
        { targets = new TargetQuery { kind = TargetQueryKind.Project, sourceKey = "east2" }, actions = actions };

        [TestCase(5,5,2,2,1)] [TestCase(5,2,3,0,2)] [TestCase(5,0,3,-1,2)] [TestCase(0,5,-1,3,0)]
        public void BeamThenPush(int aHP, int bHP, int wantA, int wantB, int finalA)
        {
            var board = new Board(); var caster = Unit(5); var runner = Runner(caster, board);
            var a = aHP == 0 ? null : Unit(aHP); var b = bHP == 0 ? null : Unit(bHP);
            if (a != null) board.Cells[1] = a;
            if (b != null) board.Cells[2] = b;
            // The game, not GAS, makes a dead tile vacant synchronously.
            if (b != null) b.Attributes.Get(Hp).OnCurrentValueChanged += (_, _, now) => { if (now <= 0) board.Cells.Remove(2); };
            var laser = Asset(Two(new DirectHit { Amount = -2 }), new Act { Run = c =>
            {
                var grid = c.Services.Get<Board>();
                if (c.Target == null || !grid.Cells.TryGetValue(1, out var first) || first != c.Target || HP(first) <= 0) return;
                if (grid.Cells.ContainsKey(2)) { grid.Hit(c, 1, -1); grid.Hit(c, 2, -1); }
                else { grid.Cells.Remove(1); grid.Cells.Add(2, first); }
            }});
            runner.Grant(laser); Assert.IsTrue(runner.TryCast(laser, new SkillCastTarget(a, direction:Vector3.right)).Succeeded);
            Assert.AreEqual(wantA, a == null ? -1 : HP(a)); Assert.AreEqual(wantB, b == null ? -1 : HP(b));
            if (finalA != 0) Assert.AreSame(a, board.Cells[finalA]);
            else Assert.AreSame(b, board.Cells[2]);
        }
        [Test] public void EmptyCellNeedsCellActionAndGroundInput()
        {
            var board = new Board(); var caster = Unit(5); var runner = Runner(caster, board); int perUnit = 0;
            var smoke = Asset(Two(new Act { Run = _ => perUnit++ }), new Act { Run = c =>
              c.Services.Get<Board>().Smoke.Add(Mathf.RoundToInt(c.Services.RequireTargetPosition().x)) });
            runner.Grant(smoke); runner.TryCast(smoke, SkillCastTarget.Ground(Vector3.right * 2));
            Assert.AreEqual(0, perUnit); CollectionAssert.AreEquivalent(new[] {2}, board.Smoke);
        }
        [TestCase(1,1,2,1)] [TestCase(2,1,2,2)]
        public void KillPierceOnlyContinuesOnActualKill(int firstHp, int shot, int secondHp, int expectedSecond)
        {
            var board = new Board(); var first = Unit(firstHp); var second = Unit(secondHp);
            board.Cells[1] = first; board.Cells[2] = second;
            var runner = Runner(Unit(8), board);
            var gun = Asset(new Act { Run = c => {
                for (int i = 1; i <= 2; i++) { if (!board.Cells.ContainsKey(i)) continue;
                    board.Hit(c, i, -shot); if (board.Cells.ContainsKey(i)) break; }
            } });
            runner.Grant(gun); runner.TryCast(gun); Assert.AreEqual(expectedSecond, HP(second));
            Assert.AreEqual(firstHp - shot, HP(first));
        }
        [Test] public void WhipCycleWithNonDamageableConductor()
        {
            var board = new Board(); foreach (int cell in new[]{0,1,3}) board.Cells[cell] = Unit(3);
            // 2x2 ring: cell 2 is an upgraded, conductive, damage-immune building.
            var graph = new[]{new[]{1,2},new[]{0,3},new[]{0,3},new[]{1,2}};
            var runner = Runner(Unit(5), board); var order = new List<int>();
            var whip = Asset(new Act { Run = c => {
                var seen = new HashSet<int>{0}; var q = new Queue<int>(); q.Enqueue(0);
                while(q.Count > 0) { int cell=q.Dequeue(); order.Add(cell); if(cell!=2) board.Hit(c,cell,-1);
                    foreach(int next in graph[cell]) if(seen.Add(next)) q.Enqueue(next); }
            } });
            runner.Grant(whip); runner.TryCast(whip); CollectionAssert.AreEqual(new[]{0,1,2,3},order);
            Assert.IsTrue(board.Cells.Values.All(u=>HP(u)==2));
        }
        [Test] public void DamagePreviewOnIsolatedStateLeavesLiveUnitsUntouched()
        {
            var source = Unit(4);
            Action<SkillExecutionContext> fire = c => c.Services.Get<Board>().Hit(c, 1, -2);
            var skill = Asset(new Act { Run=fire });
            var live = new Board(); live.Cells[1] = Unit(4);
            var scratch = new Board(); scratch.Cells[1] = Unit((int)HP(live.Cells[1]));
            var preview = Runner(Unit((int)HP(source)),scratch); var actual = Runner(source,live);
            preview.Grant(skill); actual.Grant(skill); preview.TryCast(skill);
            Assert.AreEqual(4,HP(live.Cells[1])); actual.TryCast(skill);
            Assert.AreEqual(2,HP(scratch.Cells[1])); Assert.AreEqual(HP(scratch.Cells[1]),HP(live.Cells[1]));
        }
        private sealed class SwapInput { public int First, Second; }
        [Test] public void TwoCellsValidatedBeforeCastingAndSlotsAreSwappedTogether()
        {
            // The project gathers/validates clicks before TryCast: the engine does not author this input.
            var board = new Board(); var a = Unit(2); var b = Unit(4); board.Cells[1]=a; board.Cells[2]=b;
            var caster=Unit(8); var svc=new SkillUnitServices(); var input=new SwapInput{First=1,Second=1};
            svc.Set(input); svc.Set(board); var runner=new SkillRunner(caster,svc); int executions=0;
            var skill=Asset(new Act{Run=c=>{
                var selection=c.Services.Get<SwapInput>(); var slots=c.Services.Get<Board>().Cells;
                (slots[selection.First],slots[selection.Second])=(slots[selection.Second],slots[selection.First]);
                executions++;
            }});
            runner.Grant(skill);
            bool Confirm() => input.First != input.Second && board.Cells.ContainsKey(input.First) &&
                board.Cells.ContainsKey(input.Second) && runner.TryCast(skill).Succeeded;
            Assert.IsTrue(runner.CanCast(skill).Succeeded); Assert.IsFalse(Confirm()); Assert.AreEqual(0,executions);
            input.Second=2; Assert.IsTrue(Confirm()); Assert.AreEqual(1,executions);
            Assert.AreSame(b,board.Cells[1]); Assert.AreSame(a,board.Cells[2]);
        }
        [Test] public void KillCreditHealsOnlyTheCreditedLivingMech()
        {
            var board=new Board(); var shooter=Unit(3); var bystander=Unit(3); var victim=Unit(2);
            board.Cells[1]=victim; var runner=Runner(shooter,board); int triggers=0;
            void ReportDamage(AbilitySourceIdentity source, bool wasAlive, bool nowAlive)
            {
                if (!wasAlive || nowAlive || source.Owner == null || HP(source.Owner) <= 0) return;
                source.Owner.ApplyEffectToSelf(Delta(1)); triggers++;
            }
            var weapon=Asset(new Act { Run=c=>{
                bool before=HP(victim)>0; board.Hit(c,1,-1);
                ReportDamage((AbilitySourceIdentity)c.SourceIdentity,before,HP(victim)>0);
            }});
            runner.Grant(weapon);
            runner.TryCast(weapon); Assert.AreEqual(3,HP(shooter)); Assert.AreEqual(0,triggers);
            runner.TryCast(weapon); runner.TryCast(weapon);
            Assert.AreEqual(1,triggers); Assert.AreEqual(4,HP(shooter)); Assert.AreEqual(3,HP(bystander));
        }
        [Test] public void CascadeEachDeathOnceButSurvivorCanTakeTwoExplosions()
        {
            // A diamond: the first explosion kills two neighbours; both blasts reach the survivor.
            var board = new Board();
            for(int i=0;i<4;i++) board.Cells[i]=Unit(i==3?3:1);
            var survivor=board.Cells[3]; var explosions=new List<int>();
            var graph=new[]{new[]{1,2},new[]{0,3},new[]{0,3},new[]{1,2}};
            var runner=Runner(Unit(4),board);
            var skill=Asset(new Act{Run=c=>{
                var q=new Queue<int>();
                void Hit(int cell) {
                    if(!board.Cells.ContainsKey(cell)) return;
                    board.Hit(c,cell,-1);
                    if(!board.Cells.ContainsKey(cell)) q.Enqueue(cell);
                }
                Hit(0);
                while(q.Count>0) {
                    int center=q.Dequeue(); explosions.Add(center);
                    foreach(int neighbour in graph[center]) Hit(neighbour);
                }
            }});
            runner.Grant(skill); runner.TryCast(skill);
            CollectionAssert.AreEqual(new[]{0,1,2},explosions); Assert.AreEqual(1,HP(survivor));
        }
        [TestCase(false,3)] [TestCase(true,4)]
        public void MissPassiveLooksAtActualDamageForWholeAttack(bool secondHit, int expected)
        {
            var vek=Unit(4); var protectedUnit=Unit(3); var other=Unit(3); var runner=Runner(vek,new Board());
            var skill=Asset(new Act{Run=c=>{
                int total=0;
                void Resolve(AbilitySystemComponent target, bool hasShield) {
                    float before=HP(target);
                    if(!hasShield) target.Effects.Apply(c.Effect(Delta(-1)));
                    total+=(int)(before-HP(target));
                }
                Resolve(protectedUnit,true); if(secondHit) Resolve(other,false);
                if(total==0) vek.Effects.Apply(c.Effect(Delta(-1)));
            }});
            runner.Grant(skill); runner.TryCast(skill); Assert.AreEqual(expected,HP(vek));
            Assert.AreEqual(3,HP(protectedUnit)); Assert.AreEqual(secondHit?2:3,HP(other));
        }
        [Test] public void SpawnedActorKeepsItsOwnAbilityAfterDeployerCastEnds()
        {
            var board=new Board(); var owner=Unit(5); var runner=Runner(owner,board);
            var enemy=Unit(3); var gun=Asset(new DirectHit{Amount=-1}); SkillRunner tank=null;
            var deploy=Asset(new Act{Run=c=>{
                var unit=Unit(1); board.Cells.Add(1,unit); tank=Runner(unit,board); tank.Grant(gun);
            }});
            runner.Grant(deploy); runner.TryCast(deploy); Assert.IsFalse(runner.GetSpec(deploy).IsActive);
            Assert.IsNotNull(tank); Assert.IsTrue(tank.TryCast(gun,new SkillCastTarget(enemy)).Succeeded);
            Assert.AreEqual(2,HP(enemy)); Assert.AreEqual(1,HP(board.Cells[1]));
        }

        private sealed class Arena
        {
            public readonly Dictionary<Vector2Int, AbilitySystemComponent> Units = new();
            public Vector2Int CasterCell;
        }
        // One shared weapon action. Only origin and damage parameters vary between the three cases.
        [Serializable] private sealed class CrossImpact : SkillAction
        {
            public bool CenterOnCaster;
            public int CenterDamage, NeighbourDamage;
            private static readonly Vector2Int[] Dirs={Vector2Int.up,Vector2Int.right,Vector2Int.down,Vector2Int.left};
            public override SkillActionDefinition Build(SkillActionBuildContext builder)
            {
                bool self=CenterOnCaster;
                var direct=CenterDamage>0 ? Delta(-CenterDamage) : null;
                var splash=NeighbourDamage>0 ? Delta(-NeighbourDamage) : null;
                return Define("cross impact",c=>{
                    var board=c.Services.Get<Arena>(); var center=board.CasterCell;
                    if(!self) { var p=c.Services.RequireTargetPosition(); center=new Vector2Int(Mathf.RoundToInt(p.x),Mathf.RoundToInt(p.z)); }
                    if(direct!=null && board.Units.TryGetValue(center,out var primary)) primary.Effects.Apply(c.Effect(direct));
                    foreach(var dir in Dirs)
                    {
                        var near=center+dir; if(!board.Units.TryGetValue(near,out var u)) continue;
                        if(splash!=null) u.Effects.Apply(c.Effect(splash));
                        var far=near+dir;
                        if(HP(u)>0 && !board.Units.ContainsKey(far)) {board.Units.Remove(near);board.Units.Add(far,u);}
                    }
                });
            }
        }
        [TestCase(false,1,0,TestName="Artemis_CorePattern")]
        [TestCase(false,0,1,TestName="Cluster_CorePattern")]
        [TestCase(true,0,1,TestName="Vents_CorePattern")]
        public void SharedCrossPattern(bool self, int centerDamage,int neighbourDamage)
        {
            var caster=Unit(5); var arena=new Arena{CasterCell=new Vector2Int(-4,0)};
            var center=self?arena.CasterCell:new Vector2Int(0,0);
            var cUnit=self?caster:Unit(5); arena.Units[center]=cUnit;
            var dirs=new[]{Vector2Int.up,Vector2Int.right,Vector2Int.down,Vector2Int.left};
            var neighbours=dirs.Select(_=>Unit(5)).ToArray();
            for(int i=0;i<dirs.Length;i++) arena.Units[center+dirs[i]]=neighbours[i];
            var diagonal=Unit(5); arena.Units[center+Vector2Int.one]=diagonal;
            var services=new SkillUnitServices(); services.Set(arena); var runner=new SkillRunner(caster,services);
            var asset=Asset(new CrossImpact{CenterOnCaster=self,CenterDamage=centerDamage,NeighbourDamage=neighbourDamage});
            runner.Grant(asset); Assert.IsTrue(runner.TryCast(asset,SkillCastTarget.Ground(Vector3.zero)).Succeeded);
            Assert.AreEqual(5-centerDamage,HP(cUnit)); Assert.AreEqual(5,HP(diagonal));
            for(int i=0;i<dirs.Length;i++) {
                Assert.AreEqual(5-neighbourDamage,HP(neighbours[i])); Assert.IsFalse(arena.Units.ContainsKey(center+dirs[i]));
                Assert.AreSame(neighbours[i],arena.Units[center+dirs[i]*2]);
            }
        }
    }
}
