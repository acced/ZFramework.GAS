# 《陷阵之志》武器逐项审计：ZFramework.GAS 技能层

审计日期：2026-12-01。代码基线：`596d653`。结论：**继续用 GAS 做技能施放和数值效果；另做一个可共享的战棋技能扩展。不能把“能执行 C# 回调”算作引擎原生支持某把武器。** 本次没有修改 Runtime，也没有实现整套商业游戏。

## 口径和证据

- 以社区 Wiki 的[武器表（版本 7472）](https://intothebreach.fandom.com/wiki/Weapons?oldid=7472)与[被动表（版本 7458）](https://intothebreach.fandom.com/wiki/Passives?oldid=7458)为主，包含 Advanced Edition、小队初始装备、商店/奖励装备、可部署武器和秘密小队的三把 Cyborg 武器。逐项核对表中 **105 件武器/部署装备 + 17 件被动 = 122 项**。基础属性、纯伤害/范围/次数升级可参数化；表中重点列改变执行语义的升级，并非完整数值攻略。
- [调试专表（版本 7437）](https://intothebreach.fandom.com/wiki/Debug_-_Only_Weapons?oldid=7437)的四件另列；[历史武器表快照](https://github.com/ancientastronauttheorist/into-the-breach-solver/blob/23690ece376be6bcdf174bda6d578807de0137b3/data/wiki_raw/Weapons.json)多列的一件另作待核。三份目录按名称/内部 ID 对过，未把调试项或存疑项算进 122。Rock Launcher 的武器单页说是 Prime、可以正常获取，而其初始机甲是调试机；这里按[单页](https://intothebreach.fandom.com/wiki/Rock_Launcher?oldid=7292)归入 Prime，不重复计数。
- 口径是**玩家装备条目**。不把每种 Vek 敌技、任务专用棋子动作、驾驶员天赋、部署物自己的武器和互相独立的升级排列另计一件。被动按其对战斗产生的输入/输出审计，不在此设计整个回合系统。
- 资料是社区记录而非原作源码或逐帧录像。下列“验收”是**应测的反例**，不是声称现场跑过原作。带【标记】的是本次 Unity 里做过的**局部机制**；完整测试范围见文末，没标的不冒充已运行武器。即使标记过，也不代表升级、建筑、地形及免疫组合全部通过。

## 怎样衡量“通用”

每项只按**主要难点**记一个标记，不是说它只依赖这一种能力：

| 主要难点 | 条目数 | GAS 已有 | 技能项目需要提供 |
|---|---:|---|---|
| 组：现有动作组合 | 1 | 授权/提交、遍历单位、固定目标效果 | 提供全盘敌人清单、任务次数重置；不需再写该武器专用动作 |
| 格：格子与空间规则 | 75 | 可选地面点、可注入来源、自定义动作、HP/标签效果 | 有序格路径、模板、弹道阻挡、移动/碰撞与地形写入，可供多把武器共用 |
| 选：分阶段选择或定向输入 | 12 | 初始目标/方向、异步任务与取消、显式提交 | 校验中间选项并保留完整指令；后续目标不能覆盖第一个 |
| 序：上一步结果决定下一步 | 11 | 对目标执行效果、参数、来源身份、分支 | 真实伤害/击杀结果、传播队列、归因和可复现的结算次序 |
| 生：跨施放或小队生命周期 | 23 | 单位 ASC、效果、事件、独立任务宿主 | 被动登记/撤销、阶段触发、部署物所有者、死亡及维修等领域事件 |

**这不是“只有一件可以用 GAS”。** 例如火焰喷射器能用同一个 HP Effect、同一个技能入口，但“空格上也能有火”不是一个单位属性。也不要把 122 项写成 122 个互不复用的动作。**可复用的是选格规则、命中/位移/地形命令和效果应用，不是一个包办所有武器的 SelectTargetsAction。**

## 按武器逐项

每类表中的第二列是上表的主要难点。武器名链接指向资料页；某些 Wiki 单页只是重定向，此时以相应总表条目为准。

### Prime / 主战（22）

| 装备 | 难点 | 规则 → 本项目的技能实现 | 一个容易做错的验收点 |
|---|---|---|---|
| [Titan Fist](https://intothebreach.fandom.com/wiki/Titan_Fist) | 格 | 前方相邻格命中 → HP Effect → 沿拳向推一步；冲刺升级先求停止格、移动施法者。 | 隔着空格时未升级不能隔空打；冲刺不能穿障碍。 |
| [Burst Beam](https://intothebreach.fandom.com/wiki/Burst_Beam) | 序 | 沿有向格线追踪到障碍；按射线位置算衰减和下限。友方免伤不等于整格不存在。 | 与 Prism Laser 对拍：插入空格会影响距离；友方免伤仍需处理护盾。 |
| [Electric Whip](https://intothebreach.fandom.com/wiki/Electric_Whip) | 序 | 从首目标按四邻接做去重遍历；导电与能否受伤是两个谓词。建筑导电升级只改前者。 | 环路不会重复扣血；升级后经过建筑能打到另一侧，建筑不掉血。【链】 |
| [Vice Fist](https://intothebreach.fandom.com/wiki/Vice_Fist) | 格 | 选邻格单位，验证身后落格；投掷后处理入格状态、撞击和伤害。 | 先落在酸格再结算伤害；友方免伤不应等于不能抛友方。 |
| [Flame Thrower](https://intothebreach.fandom.com/wiki/Flame_Thrower) | 格 | 沿射线记录原有燃烧状态；点燃覆盖格，对原本燃烧的目标结算额外伤害，并按武器模板推。 | 第一次点火和对已燃烧单位再喷，HP 结果不同。 |
| [Spartan Shield](https://intothebreach.fandom.com/wiki/Spartan_Shield) | 格 | 邻格受击并将可翻转的攻击意图转向；升级给使用者护盾。 | 全方向攻击不能被当成一个朝向反转。 |
| [Hydraulic Legs](https://intothebreach.fandom.com/wiki/Hydraulic_Legs) | 格 | 选择合法落格，跳跃、自己受伤、落点四邻冲击分别建动作。 | 自身伤害与邻格伤害分开升级；出发格和落点不可混用。 |
| [Explosive Vents](https://intothebreach.fandom.com/wiki/Explosive_Vents) | 格 | 取自身四邻格，分别伤害并沿各自径向外推。 | 相对两侧的目标向相反方向移动；邻格为空不能改变其他方向。【十字】 |
| [Mercury Fist](https://intothebreach.fandom.com/wiki/Mercury_Fist) | 格 | 邻近中心格重击，中心邻格执行推力；次数和中心伤害分别可升级。 | 周边不能误吃中心重击；撞伤是另外一笔。 |
| [Prime Spear](https://intothebreach.fandom.com/wiki/Prime_Spear) | 格 | 锁定刺击线段；逐格伤害，但只在末端执行推力和可选酸效果。 | 贯穿两格不等于推两次；末端不能用“命中数组的第一个”代替。 |
| [Sidewinder Fist](https://intothebreach.fandom.com/wiki/Sidewinder_Fist) | 格 | 命中邻格，推向相对攻击方向的左侧；两项升级同时启用时开放一步冲拳。 | 朝上、朝左分别验证“左推”；单项升级不能误开额外移动。 |
| [Rocket Fist](https://intothebreach.fandom.com/wiki/Rocket_Fist) | 格 | 基础近身拳；升级切换为直线弹道，非相邻命中额外处理射手后坐。 | 相邻和相隔一格时，射手位置结果不同。 |
| [Titanite Blade](https://intothebreach.fandom.com/wiki/Titanite_Blade) | 格 | 旋转三格刀面模板，分别伤害与推；战斗次数按装备实例扣。 | 不同朝向覆盖格完全旋转；一挥三格只耗一次。 |
| [Vortex Fist](https://intothebreach.fandom.com/wiki/Vortex_Fist) | 格 | 四邻受击，按每条径向旋转求侧推方向；单独算自伤。 | 四个目标不是全部向世界坐标左方移动。 |
| [Thermal Discharger](https://intothebreach.fandom.com/wiki/Thermal_Discharger) · AE | 格 | 主轴格负责伤害，两侧格负责横向推；升级延长主轴或给命中格加火。 | 只在侧方的单位可被推而不必吃主轴直伤。 |
| [Hydraulic Lifter](https://intothebreach.fandom.com/wiki/Hydraulic_Lifter) · AE | 选 | 阶段一选邻格可抛单位，阶段二选其合法落点；一次确认后执行抛掷与伤害。 | 选择落点取消不扣次数；不可把第二次输入覆盖为第一个单位。 |
| [Fissure Fist](https://intothebreach.fandom.com/wiki/Fissure_Fist) · AE | 序 | 重击后消费本击击杀结果；仅击杀时对目标后方模板写裂地。 | 相同落点，目标剩 1 HP 和刚好死亡，地形结果不同。 |
| [Prism Laser](https://intothebreach.fandom.com/wiki/Prism_Laser) · AE | 序 | 射线带一个已命中单位数，累计增强后段伤害；与按距离衰减的光束用不同计数器。 | 免伤友军仍能增加后段强度；空格不能充当单位。 |
| [Refractor Laser](https://intothebreach.fandom.com/wiki/Refractor_Laser) · AE | 选 | 收集折点和次段方向，展开两段射线，再用已走过的路径计算伤害。 | 拐弯点不要打两次；确认前可预览第二段。 |
| [Spring-Loaded Legs](https://intothebreach.fandom.com/wiki/Spring-Loaded_Legs) · AE | 选 | 先选跳跃落点，再从落点选相邻攻击格；确认后先跳再伤推。 | 第二次选择的邻接中心是落点，不是起跳格。 |
| [The Big One](https://intothebreach.fandom.com/wiki/The_Big_One) · AE | 格 | 以攻击方向生成 1/3/5 格扇形层，分别配置伤害、推向及施法者自伤。 | 边界裁剪不改变其他格的层级，自伤升级不削弱前方爆炸。 |
| [Rock Launcher](https://intothebreach.fandom.com/wiki/Rock_Launcher) | 格 | 对目标格投石；分别处理命中、可留石的格子和新障碍实体。 | 和 Rock Accelerator 区分：没有两侧推；留下的岩石参加下一次射线阻挡。 |

### Brute / 强攻（21）

| 装备 | 难点 | 规则 → 本项目的技能实现 | 一个容易做错的验收点 |
|---|---|---|---|
| [Taurus Cannon](https://intothebreach.fandom.com/wiki/Taurus_Cannon) | 格 | 四向直线取首个阻挡者，结算直接伤害和沿射线的推力。 | 前方有建筑时不能只查询敌人并命中建筑后的单位。 |
| [Aerial Bombs](https://intothebreach.fandom.com/wiki/Aerial_Bombs) | 格 | 校验跳跃路径和落点，给越过的格子投弹、加烟，再落实飞行移动。 | 落点与飞越格分开；延长航程后中间格不遗漏。 |
| [Ramming Engines](https://intothebreach.fandom.com/wiki/Ramming_Engines) | 格 | 沿线冲锋到接触点，目标受推；射手自伤也结算所在格的地形反应。 | 把自伤实现为裸减 HP 会漏掉脚下地形。 |
| [Grappling Hook](https://intothebreach.fandom.com/wiki/Grappling_Hook) | 格 | 找首个钩中物；可移动目标拉向自己，不可移动锚点则把自己拉过去。 | 同方向把小怪换成山，发生移动的主体应反过来。 |
| [Janus Cannon](https://intothebreach.fandom.com/wiki/Janus_Cannon) | 格 | 从同一射手位置取前后两条射线，各自遇阻即停、命中并推。 | 背后有友军也应进入后射线规则。 |
| [Unstable Cannon](https://intothebreach.fandom.com/wiki/Unstable_Cannon) | 格 | 首目标受到攻击及推动；射手受到反冲与自伤，两端分别结算。 | 射手背靠障碍，额外撞击与武器自伤不能互相覆盖。 |
| [Phase Cannon](https://intothebreach.fandom.com/wiki/Phase_Cannon) | 格 | 射线使用武器专属穿越表；升级可对穿过的建筑施盾。 | 可穿普通建筑不代表可穿山体、大坝；穿过与造成伤害分开。 |
| [Astra Bombs](https://intothebreach.fandom.com/wiki/Astra_Bombs) | 格 | 验证远端落点，逐个飞越格投弹；不要只取路径上的 ASC。 | 经过空地或可破坏地形也应产生正确的格事件。 |
| [Def. Shrapnel](https://intothebreach.fandom.com/wiki/Def._Shrapnel) | 格 | 射线确定爆点；对指定邻位推出，不给中心创建直接伤害。 | 对着友军或建筑开火能解围，不应因为瞄准它就扣血。 |
| [Heavy Rocket](https://intothebreach.fandom.com/wiki/Heavy_Rocket) | 格 | 首阻挡格重伤，爆点周边只推；一次发射消耗一次弹药。 | 邻居伤害不能复制中心直接伤害。 |
| [Hermes Engines](https://intothebreach.fandom.com/wiki/Hermes_Engines) | 格 | 沿选定走廊移动，自身路径两侧按各自法线推出。 | 侧推方向随行进方向旋转；落点与沿途必须区分。 |
| [Rail Cannon](https://intothebreach.fandom.com/wiki/Rail_Cannon) | 格 | 射线先找命中格，按棋盘距离和武器上限向 HP Effect 传数值。 | 近远两次命中同种敌人，伤害不同；不能使用世界坐标浮点距离。 |
| [Shock Cannon](https://intothebreach.fandom.com/wiki/Shock_Cannon) | 格 | 两格分别绑定方向相反的推力及受伤规则。 | 不要把一个固定的前推方向复用给两格。 |
| [Shrapnel Cannon](https://intothebreach.fandom.com/wiki/Shrapnel_Cannon) | 格 | 弹道命中后生成中心和左右横排，分别施伤推。 | 改变方向后横排旋转，不可写死世界横轴。 |
| [AP Cannon](https://intothebreach.fandom.com/wiki/AP_Cannon) · AE | 序 | 沿射线识别第一、第二个目标；第一只推，第二伤害并推。 | 相邻两单位的撞伤另算，不能把第一目标的撞伤当成激光直伤。 |
| [Ricochet Rocket](https://intothebreach.fandom.com/wiki/Ricochet_Rocket) · AE | 选 | 选第一反弹目标和合法第二段；按段记录击中格、伤害及推动。 | 两段推向按各自来向；友免只作用于相应伤害。 |
| [Reverse Thrusters](https://intothebreach.fandom.com/wiki/Reverse_Thrusters) · AE | 格 | 选后撤路线，记录实际位移长度；打击、烟和自伤分别结算。 | 后撤距离改变，目标伤害随之改变。 |
| [Quick-Fire Rockets](https://intothebreach.fandom.com/wiki/Quick-Fire_Rockets) · AE | 选 | 同一次施放收集两个射击方向，各自发射；推力是升级开关。 | 两个方向只耗一次行动；不要误当两次 TryCast。 |
| [EM Railgun](https://intothebreach.fandom.com/wiki/EM_Railgun) · AE | 序 | 一段命中后读实际击杀结果，只有击杀才继续穿透下一目标。 | 盾吸收、幸存都必须止弹；击杀才命中下一人。【穿】 |
| [Fracturing Shells](https://intothebreach.fandom.com/wiki/Fracturing_Shells) · AE | 格 | 首接触触发爆点邻格伤害及推力；建筑免伤只影响对应伤害。 | 确认中心与邻格的不同结算，免伤不可删除整段爆炸。 |
| [Guided Missile](https://intothebreach.fandom.com/wiki/Guided_Missile) · AE | 选 | 选转折点和后续方向，分段查首阻挡；升级只在转弯后路径写烟。 | 第一段被挡时不要穿过去；烟不能铺在整条弹道。 |

### Ranged / 远程（19）

| 装备 | 难点 | 规则 → 本项目的技能实现 | 一个容易做错的验收点 |
|---|---|---|---|
| [Artemis Artillery](https://intothebreach.fandom.com/wiki/Artemis_Artillery) | 格 | 从瞄准格生成中心伤害和周边外推；抛射不按直射首阻挡处理。 | 炮弹能越过中间障碍；建筑免伤与推撞需分别判定。【十字】 |
| [Rocket Artillery](https://intothebreach.fandom.com/wiki/Rocket_Artillery) | 格 | 对选定格伤推，另从射手位置求后方烟格。 | 弹着点离得再远，烟也在射手身后。 |
| [Rock Accelerator](https://intothebreach.fandom.com/wiki/Rock_Accelerator) | 格 | 目标格空时生成岩石、占用时造成命中；左右邻格受侧推。 | 同一坐标打空地和打单位，障碍数量不同。 |
| [Cluster Artillery](https://intothebreach.fandom.com/wiki/Cluster_Artillery) | 格 | 用空心十字模板：中心受保护，四邻受伤并外推。 | 中心放友军仍能攻击邻敌；不可套实心十字伤害。【十字】 |
| [Vulcan Artillery](https://intothebreach.fandom.com/wiki/Vulcan_Artillery) | 格 | 中心点火，邻位外推；升级可增加直接伤害或射手背后的火。 | 只有点火时不可凭空产生直接伤害。 |
| [Cryo-Launcher](https://intothebreach.fandom.com/wiki/Cryo-Launcher) | 格 | 同一发攻击对施法者和目标格分别结算冰冻。 | 只冰对手会漏掉武器代价；护盾、空水格走各自状态规则。 |
| [Aegon Mortar](https://intothebreach.fandom.com/wiki/Aegon_Mortar) | 格 | 选点后派生两个受击格，分别写前推与后推。 | 一个邻位空，不应取消另一格。 |
| [Burning Mortar](https://intothebreach.fandom.com/wiki/Burning_Mortar) | 格 | 五格火模板加自身代价；免自伤升级不关掉地形火。 | 空格也能被点燃；自伤升级与火覆盖分别验。 |
| [Gemini Missiles](https://intothebreach.fandom.com/wiki/Gemini_Missiles) | 格 | 按该武器的双落点模板生成两枚导弹，对两目标伤推。 | 同一次攻击共享次数；两个落点分别检查建筑与单位。 |
| [Heavy Artillery](https://intothebreach.fandom.com/wiki/Heavy_Artillery) | 格 | 选定落点形成实心十字五格伤害；次数做战斗资源。 | 中心、四邻命中；对角格不应受伤。 |
| [Micro-Artillery](https://intothebreach.fandom.com/wiki/Micro-Artillery) | 格 | 基础单落点炮击，升级拓宽命中格模板；伤推逐格处理。 | 扩面升级改变覆盖，不是对同一个格加伤。 |
| [Raining Death](https://intothebreach.fandom.com/wiki/Raining_Death) | 格 | 沿路径逐格应用伤害，并处理自伤；按武器升级筛建筑。 | 不能只对最终落点施加 Effect。 |
| [Smoke Mortar](https://intothebreach.fandom.com/wiki/Smoke_Mortar) | 格 | 烟格和两个受推邻格用不同模板。 | 烟能落在空格；不应要求存在单位才处理烟。 |
| [Bomb Dispenser](https://intothebreach.fandom.com/wiki/Bomb_Dispenser) · AE | 生 | 生成能移动、自爆的友方单位，自带 ASC/技能；敌方回合结束清理未用炸弹。升级可要求第二方向。 | 母技能结束不销毁炸弹；不同于等待若干秒。 |
| [Arachnoid Injector](https://intothebreach.fandom.com/wiki/Arachnoid_Injector) · AE | 序 | 伤害完成后仅在真实击杀落点生成友方蜘蛛；酸升级改蜘蛛的攻击。 | 未击杀不生成；不要把召唤物的酸错误施给第一目标。 |
| [Smoldering Shells](https://intothebreach.fandom.com/wiki/Smoldering_Shells) · AE | 格 | 落点受伤并点火，指定两侧加烟；升级成四向烟。 | 中心与邻位各自的地形和伤害独立。 |
| [Tri-Rocket](https://intothebreach.fandom.com/wiki/Tri-Rocket) · AE | 格 | 沿瞄准方向生成连续三格伤推模板，可近瞄。 | 调整首格时整条模板平移，不能选三个最近敌人。 |
| [Cascading Resonator](https://intothebreach.fandom.com/wiki/Cascading_Resonater) · AE | 序 | 中心攻击含自伤；每个被本击或后续爆炸击杀的敌人入队，在其原格引爆邻位，直至无新死亡。 | 同一目标能吃两次不同爆炸；同一死亡不可爆两次。【爆】 |
| [Rebounding Volley](https://intothebreach.fandom.com/wiki/Rebounding_Volley) · AE | 选 | 选反弹的两个落点，第一发拉、第二发推；免建筑升级只控制伤害。 | 两个单位都受击时不能都向外推。 |

### Science / 科学（20）

| 装备 | 难点 | 规则 → 本项目的技能实现 | 一个容易做错的验收点 |
|---|---|---|---|
| [Repulse](https://intothebreach.fandom.com/wiki/Repulse) | 格 | 以自身为中心四向外推；升级独立给自己或相邻友军/建筑上盾。 | 敌人被推不应顺带获得友方盾。 |
| [Attraction Pulse](https://intothebreach.fandom.com/wiki/Attraction_Pulse) | 格 | 直射取首个目标，向射手拉一格。 | 有阻挡物时不能拉到后排；不要实现成一直拉到身边。 |
| [Shield Projector](https://intothebreach.fandom.com/wiki/Shield_Projector) | 格 | 选格施盾，扩区升级改变格模板；每场次数按施放扣。 | 单位和建筑都能获盾；命中四格不扣四次。 |
| [Grav Well](https://intothebreach.fandom.com/wiki/Grav_Well) | 格 | 抛射选格拉一格，复用拉动命令但改用炮击选点。 | 同一障碍局面，和直射 Attraction Pulse 的可选目标不同。 |
| [Teleporter](https://intothebreach.fandom.com/wiki/Teleporter) | 格 | 选合法目的格，将自己与该格占用者交换；若无占用者则只移动自己。 | 两格同时改占用；交换后按新位置处理网缚等效果。 |
| [A.C.I.D. Projector](https://intothebreach.fandom.com/wiki/A.C.I.D._Projector) | 格 | 首碰格上酸及推动，格上的酸和单位身上的酸分别维护。 | 空格可留酸；单位被推后按规则处理入格状态。 |
| [Confuse Shot](https://intothebreach.fandom.com/wiki/Confuse_Shot) | 格 | 射线命中后请求翻转已亮出的可翻转攻击；保留攻击者身份。 | 各向攻击与普通定向攻击区别处理，不能靠旋转模型代替意图更新。 |
| [Fire Beam](https://intothebreach.fandom.com/wiki/Fire_Beam) | 格 | 沿束经过的格逐格点火；次数可升级。 | 没有 ASC 的可燃格也应产生火，不用临时造单位。 |
| [Frost Beam](https://intothebreach.fandom.com/wiki/Frost_Beam) | 格 | 沿束逐格冰冻；棋子冻结、地形结冰分开落规则。 | 穿过空水面时也须得到冰面。 |
| [Push Beam](https://intothebreach.fandom.com/wiki/Push_Beam) | 格 | 锁定线上对象与推向，确定先后次序再移动；升级可免次数限制。 | 相邻两个可推目标不能因第一次移动被命中两遍。 |
| [Shield Array](https://intothebreach.fandom.com/wiki/Shield_Array) | 格 | 对自身周围合法格的可盾对象施盾，尺寸和次数各自参数化。 | 边界只裁格；扩大区域不能增加单个对象的盾层数。 |
| [Smoke Pellets](https://intothebreach.fandom.com/wiki/Smoke_Pellets) | 格 | 以自身为原点铺烟；友方免烟升级按格内单位筛除，不屏蔽周围空格。 | 改装前后对自己和相邻友军分开验。 |
| [Force Swap](https://intothebreach.fandom.com/wiki/Force_Swap) · AE | 选 | 近端选第一单位，再选第二单位；一次验证、交换两占用，按友敌应用治疗/伤害升级。 | 两个对象选成同一人应在提交前拒绝；不消耗施放。【双】 |
| [Area Shift](https://intothebreach.fandom.com/wiki/Area_Shift) · AE | 格 | 把自身及四邻当作同一次定向平移，明确结算次序，升级按对象加盾。 | 自身也动；不能用从中心向外的 Repulse 代替。 |
| [Control Shot](https://intothebreach.fandom.com/wiki/Control_Shot) · AE | 选 | 选单位后，由该单位的通行规则计算可选目的格，提交一次强制移动。 | 输入第二格时应用该单位地形限制；不是给施法者改 Target 再瞬移。 |
| [Firestorm Generator](https://intothebreach.fandom.com/wiki/Firestorm_Generator) · AE | 格 | 炮弹沿射击路径点火，对目标再执行推；射程升级延展路径。 | 目标与沿途的处理不同；空格也留火。 |
| [Seismic Capacitor](https://intothebreach.fandom.com/wiki/Seismic_Capacitor) · AE | 序 | 直接伤害和翻向；仅当本次击杀，再对四邻施加裂地。 | 死亡格与邻格区分；受到伤害并不等于触发裂地。 |
| [Enrage Shot](https://intothebreach.fandom.com/wiki/Enrage_Shot) · AE | 选 | 先选被驱使单位，再选其相邻攻击格；借用其攻击规则，保存指令发起者与实际攻击者。 | 伤害升级归到借用的攻击；不能让本次施法人取代受控单位的攻击原点。 |
| [Explosive Warp](https://intothebreach.fandom.com/wiki/Explosive_Warp) · AE | 格 | 选空的合法目的格，传送并处理邻格推力；明确取样/位移顺序。 | 紧邻原格与远距离传送各测一次；不可用“先挪 Transform”推断推力。 |
| [Shield Placer](https://intothebreach.fandom.com/wiki/Shield_Placer) · AE | 格 | 先确定中心盾对象和周边受推格；射程升级改变可选点。 | 保护中心的同时，仍会把邻敌推开。 |

### Any Class / 通用主动装备（16）

| 装备 | 难点 | 规则 → 本项目的技能实现 | 一个容易做错的验收点 |
|---|---|---|---|
| [Boosters](https://intothebreach.fandom.com/wiki/Boosters) | 格 | 选合法落点、移动并推开周围单位；跳跃路径不走普通步行寻路。 | 越过阻挡与不合法落点分别处理。 |
| [Heat Converter](https://intothebreach.fandom.com/wiki/Heat_Converter) | 格 | 以射手朝向取前后两个格：前冻、后烧，二者分别判断地形。 | 选相反方向时两种效果交换位置。 |
| [Ice Generator](https://intothebreach.fandom.com/wiki/Ice_Generator) | 格 | 对自己及附近格执行冻结；范围升级增加格圈。 | 自己也会受影响，空水格仍应结冰。 |
| [Missile Barrage](https://intothebreach.fandom.com/wiki/Missile_Barrage) | 组 | Project 查询全盘敌人，逐个 FixedTarget 施瞬时伤害；用战斗资源扣一次使用次数。 | 不能误炸友军，打多个敌人只扣一次次数。 |
| [Repair Drop](https://intothebreach.fandom.com/wiki/Repair_Drop) | 生 | 按友方清单选可修复对象，包含失能机甲；恢复 HP 并由项目恢复失能状态。 | 不能只查活跃单位，也不能把修复等同于新建单位。 |
| [Self-Destruct](https://intothebreach.fandom.com/wiki/Self-Destruct) | 序 | 锁定自爆中心及受影响对象；爆炸由独立结算步骤完成，不依赖已死亡施法者继续执行兄弟分支。 | 先杀自己仍应结算邻位；要按原作验证即死与护盾等交互。 |
| [Smoke Bombs](https://intothebreach.fandom.com/wiki/Smoke_Bombs) | 格 | 飞过所选路径，给途经格铺烟，升级拓展可跨距离。 | 没有敌人的路径照样生成烟。 |
| [Smoke Drop](https://intothebreach.fandom.com/wiki/Smoke_Drop) | 格 | 对目标及周边的五格模板投烟，不依赖单位查询。 | 空中心仍能放；地图边界自然裁剪。【空】 |
| [Targeted Strike](https://intothebreach.fandom.com/wiki/Targeted_Strike) | 格 | 全盘合法格选一点，投射一次中心打击；每场限次。 | 不能因为没有可选敌方单位就拒绝指定空格或建筑。 |
| [Wind Torrent](https://intothebreach.fandom.com/wiki/Wind_Torrent) | 格 | 锁定全盘可推对象，沿选择方向按明示次序整体推；可改无限使用。 | 相邻单位、地图边缘和建筑混排时，结果不依赖对象注册顺序。 |
| [Mass Confusion](https://intothebreach.fandom.com/wiki/Mass_Confusion) · AE | 格 | 按范围遍历敌方已有意图，对可翻转者翻向。 | 不改变阵营，不应改写没有朝向的攻击。 |
| [Grid Repulse](https://intothebreach.fandom.com/wiki/Grid_Repulse) · AE | 格 | 要求选中建筑，以该建筑为原点推邻格；升级给它施盾。 | 射手相邻单位不应代替建筑相邻单位。 |
| [Grid Assault](https://intothebreach.fandom.com/wiki/Grid_Assault) · AE | 选 | 先选建筑，再选其相邻攻击格；实际攻击原点改成建筑，归因仍可追溯施放。 | 第二次可选范围须围绕建筑重算。 |
| [Bombing Run](https://intothebreach.fandom.com/wiki/Bombing_Run) · AE | 选 | 通过目标选择确定整行或整列；生成完整格线，逐格打击，升级保护建筑。 | 点在相同格，选横/竖会形成不同的命中集合。 |
| [Grid Charger](https://intothebreach.fandom.com/wiki/Grid_Charger) · AE | 序 | 命中结算后按本击击杀资格给公共电网加点；不要按 Apply 成功直接加。 | 满电网走电网自己的溢出规则；护盾吸收不算击杀。 |
| [Flood Drill](https://intothebreach.fandom.com/wiki/Flood_Drill) · AE | 格 | 选择液态格，记住原液体种类，中心变坑，按地形规则向四邻扩散原液。 | 变坑后若再读中心，就丢了液体类型；对不同液体和边界做测试。 |

### 可部署装备（4）

| 装备 | 难点 | 规则 → 本项目的技能实现 | 一个容易做错的验收点 |
|---|---|---|---|
| [Light Tank](https://intothebreach.fandom.com/wiki/Light_Tank) | 生 | 部署临时单位并授予炮击技能；单位模板决定 HP，子技能参数决定伤害。 | 坦克在下一行动仍可使用自己的技能；部署动作已结束。【召】 |
| [Shield-Tank](https://intothebreach.fandom.com/wiki/Shield-Tank) | 生 | 同一部署操作，子武器换成施盾；远射升级改变子技能的目标方式。 | 升级应作用于坦克的炮，不应延长母技能部署范围。 |
| [A.C.I.D. Tank](https://intothebreach.fandom.com/wiki/A.C.I.D._Tank) | 生 | 部署携带上酸攻击的单位；子武器可追加推，HP 是单位升级。 | 两辆坦克应有各自的 ASC 和生命。 |
| [Pull-Tank](https://intothebreach.fandom.com/wiki/Pull-Tank) | 生 | 部署带拉动弹道的单位；飞行升级修改移动能力。 | 可飞不等于拉力无视阻挡。 |

### Cyborg / 秘密小队（3）

| 装备 | 难点 | 规则 → 本项目的技能实现 | 一个容易做错的验收点 |
|---|---|---|---|
| [Ramming Speed](https://intothebreach.fandom.com/wiki/Ramming_Speed_(weapon)) | 格 | 赛博格冲锋至目标，碰撞打击并推；可在身后加烟。 | 烟放在武器规定的后方格，自身站位与命中格分别记录。 |
| [Needle Shot](https://intothebreach.fandom.com/wiki/Needle_Shot) | 格 | 多格刺击，最远命中格才推；两个升级同时影响射程和伤害。 | 两格都有单位也不能逐个推；与 Prime Spear 共用线段与末格选择。 |
| [Explosive Goo](https://intothebreach.fandom.com/wiki/Explosive_Goo) | 格 | 炮击中心造成伤害、邻格外推；升级拓展受击模板。 | 与 Artemis 共用模板执行器，不要求赛博格另写一套 GAS。 |

### 被动系统（17）

| 装备 | 难点 | 规则 → 本项目的技能实现 | 一个容易做错的验收点 |
|---|---|---|---|
| [Storm Generator](https://intothebreach.fandom.com/wiki/Storm_Generator) | 生 | 在规定回合阶段枚举烟格的敌单位施伤；装备挂在小队而非某次施放上。 | 帧数、动画倍速不影响伤害次数；烟以外敌人不受伤。 |
| [Vek Hormones](https://intothebreach.fandom.com/wiki/Vek_Hormones) | 生 | 在伤害计算前检查真实攻击者和受害者是否均为敌方阵营；加对应的伤害。 | 玩家射击敌人不能享受敌打敌加成。 |
| [Flame Shielding](https://intothebreach.fandom.com/wiki/Flame_Shielding) | 生 | 队伍装备向机甲发布火焰免疫；火焰规则读取免疫，地上火仍单独存在。 | 免火不应免受任意直接攻击。 |
| [Viscera Nanobots](https://intothebreach.fandom.com/wiki/Viscera_Nanobots) | 生 | 基于真实击杀记录找到致死机甲，给它治疗；以装备有效期管理规则。 | 擦伤不回血；同一死者不能重复领奖；旁观者不得回血。【归】 |
| [Auto-Shields](https://intothebreach.fandom.com/wiki/Auto-Shields) | 生 | 建筑实际受到伤害后，若仍是有效建筑，施盾；不要在伤害前施盾。 | 第一次伤害先生效，随后才出现盾。 |
| [Critical Shields](https://intothebreach.fandom.com/wiki/Critical_Shields) | 生 | 订阅电网值降到 1 的转变，枚举有效建筑施盾。 | 停留在 1 不应每次刷新 UI 都重新发盾。 |
| [Force Amp](https://intothebreach.fandom.com/wiki/Force_Amp) | 生 | 让伤害管线辨识撞击与堵出生点这两个原因，在受害者符合条件时加伤。 | 同一炮击同时有直伤和撞伤，只增加指定类别。 |
| [Kickoff Boosters](https://intothebreach.fandom.com/wiki/Kickoff_Boosters) | 生 | 回合开始取机甲邻接快照，为符合条件者施本回合移动增益。 | 回合途中走近不能追溯取得本回合的起手奖励。 |
| [Medical Supplies](https://intothebreach.fandom.com/wiki/Medical_Supplies) | 生 | 在单位死亡后的驾驶员生死结算里保住驾驶员，不干预机甲死亡本身。 | 机甲仍可被摧毁；没有驾驶员生涯服务时只能模拟战斗内一半语义。 |
| [Networked Armor](https://intothebreach.fandom.com/wiki/Networked_Armor) | 生 | 队伍装备给机甲最大生命加成；用持续 Effect 管理数值，项目处理入队/离队。 | 卸装或小队成员变化不应重复叠最大生命。 |
| [Psionic Receiver](https://intothebreach.fandom.com/wiki/Psionic_Receiver) | 生 | 监听当前有效的灵能增益来源，把适用增益映射到机甲；来源失效时撤回对应份额。 | 两个来源改变时不能把仍有效的增益一起清空。 |
| [Repair Field](https://intothebreach.fandom.com/wiki/Repair_Field) | 生 | 把一次主动维修扩展到全队可修复的机甲，包括失能者；标记派生维修防止再触发。 | 两个待修单位不产生互相无限触发。 |
| [Stabilizers](https://intothebreach.fandom.com/wiki/Stabilizers) | 生 | 给机甲免除堵住敌方出生点这一个伤害原因；仍正常处理阻止生成。 | 挡出生免伤不等于撞击也免伤。 |
| [Nanofilter Mending](https://intothebreach.fandom.com/wiki/Nanofilter_Mending) · AE | 生 | 由棋盘在满足站烟条件时触发修复并清除该格烟。 | 移烟和回血属于同一次触发；不能让每个 Tick 都回血。 |
| [Heat Engines](https://intothebreach.fandom.com/wiki/Heat_Engines) · AE | 生 | 站火满足触发条件时清火，并给机甲 Boost；格子规则和单位状态同时改。 | 同一片火只消费一次；清火不应错误清掉别处火。 |
| [Networked Shielding](https://intothebreach.fandom.com/wiki/Networked_Shielding) · AE | 生 | 伤害结算时检查当前是否玩家回合及受害者是否机甲，再决定免伤。 | 同样的自伤在玩家回合与敌方回合行为不同。 |
| [Void Shocker](https://intothebreach.fandom.com/wiki/Void_Shocker) · AE | 生 | 一次 Vek 攻击开始至结束，聚合对建筑/单位的实际伤害；为零才触发反伤，且按该反伤特例处理护甲/酸。 | 一击打掉盾但没造成有效血量伤害与实际打伤单位必须区分。【空击】 |

## 不混入正常清单的 5 个条目

| 来源 | 名称 | 如果要实现 | 验收边界 |
|---|---|---|---|
| 调试 | Gravity Mirror | 同时展开四条方向线，对每条线按模式拉或推。 | 相遇和阻挡用明确次序，不能随对象创建顺序漂移。 |
| 调试 | Support IceTank（DeploySkill_IceTank） | 复用坦克部署，替换为冻结子武器。调试表名称栏与上一行重复，按内部 ID 和历史表识别。 | 与自己的冻结攻击是两次施放，不共享施放版本。 |
| 调试 | Ammo Generator | 小队级增加限次武器的可用次数；区分每关重置与卸装。 | 不给无限使用武器凭空加一次限制。 |
| 调试 | Forestry Nano | 合格 Vek 死于普通地面时，把原死亡格改成森林。 | 记录发生死亡时的格和地形；不要用回收后单位的新位置。 |
| 旧表待核 | Quick-Fire Artillery（Ranged_TC_DoubleArt） | 两方向炮击，支持友免/增伤；按双目标指令 + 两次落点结算设计。 | 老快照列出；新版武器总表没有，而单页重定向回总表。**不据此认定正式版可获得**，也不与 Quick-Fire Rockets 合并。 |

## 哪些代码能接，哪些地方确实缺

| 代码位置 | 实际契约 | 对武器实现的影响 |
|---|---|---|
| [TargetSearcher.cs](../Runtime/Unity/TargetSearcher.cs) · `SkillTargetResults.AddNearest` | 忽略 null，按 ASC 去重，有目标数上限，按距离插入。 | 用它向单位施效果很好。穿过的空格、同一单位被不同爆炸各命中一次、作为导体但不受伤的建筑，不能都建模为一次返回的单位数组。空格也不需伪造 ASC。 |
| [SkillActions.cs](../Runtime/Unity/SkillActions.cs) · `SelectTargetsAction` | 先查询一次，再为每个当前仍有效的单位执行整段分支；每步检查能否继续。 | “所有格先受伤，再集体推”和“每个单位受伤后立刻推”是不同语义。武器要显式选定；施法者中途失效也要规定已发出的攻击是否完成。 |
| [SkillRunner.cs](../Runtime/Unity/SkillRunner.cs) · `CanCast / TryCast` | 前者不接收目标；默认激活和提交在激活动作前，后者才绑定本次目标。 | 法力足够 ≠ 有合法交换目标。先在项目输入层完整校验，或显式延后提交；否则可能选择失败却已付费。不要把 `IsOnCooldown` 当作“本关仅剩 1 发”。 |
| [WaitSkillActions.cs](../Runtime/Unity/WaitSkillActions.cs) · `SelectTarget` | 等目标的回调要有非空 ASC；[SkillCastTarget.Ground](../Runtime/Unity/SkillUnitServices.cs) 能承载**初始**地面点。 | 第一次可以瞄空地，但“异步等第二个空格”没有现成选点控件。由项目生成完整指令，或自建可取消的选格任务。 |
| [GameplayEffectContainer.cs](../Runtime/Effects/GameplayEffectContainer.cs) / [GameplayEffectSpec.cs](../Runtime/Effects/GameplayEffectSpec.cs) | Apply 的结果表示完成/被阻/堆叠等；EffectSpec 可携带来源和参数，但返回值不报告谁击杀谁、是否破盾。 | 伤害公式仍可用 Effect；由战斗规则记录实际伤害、破盾、死亡和原因。单纯看 `OnEffectRemoved` 或 `Apply == Completed` 都不等于击杀。 |
| [GameplayTaskHost.cs](../Runtime/Abilities/GameplayTaskHost.cs) / [GameplayEvents.cs](../Runtime/Abilities/GameplayEvents.cs) | 提供任务与单位事件，不规定“敌方回合结束”或“小队装备仍通电”的含义。 | 炸弹和坦克不应挂在本次施放的任务上；Void Shocker 应在整次攻击完成后判定，不能对每格“没掉血”都反击。 |

**最小扩展建议（以下是建议，不是已有 API）：**

1. **棋盘指令。** 一个值对象记录原点、方向、点 A/点 B 和选择时的单位身份；由棋盘校验。所有点可单独存在，跟随单位与固定地块用不同字段。
2. **共享棋盘操作。** 射线/形状选格返回有序格坐标；每格独立记录命中、伤害与推向。普通模板交给同一个动作执行。跳、推、拉、换位、改地形、生成单位是项目规则，HP/属性效果保留在 GAS。
3. **行动结果。** 记录每个事件的施放、实际攻击者、受害者、格、原因、实际 HP 变化、破盾及是否新死亡。连锁用队列，区分“同一死亡只传播一次”和“不同爆炸可击中同一单位”；攻击完成后再做整次攻击的被动结算。
4. **生命周期。** 每场次数/充能按装备实例存储，作用域结束再重置；召唤物拥有自己的 ASC/技能，队伍被动订阅战斗阶段并在卸装时解绑。升级尽量改模板、标志或参数，尤其要允许 A/B 独立启用，不能全用线性等级替代。
5. **预览。** 让规则读取隔离状态或产出无副作用的命令。在真实棋盘上试扣 HP 然后加回去，会触发死亡、召唤、归因等不可简单撤销的回调。此次仅跑过隔离 HP/棋盘的最小反例；未验证完整状态克隆、随机数、伤害修正顺序和整队被动的预览一致性。

## 实际运行的证据

Unity **6000.3.14f1**，隔离工程，以本地包路径引用当前 GAS 与 GameplayTags，未改 Runtime。运行 [WeaponMechanismAuditTests.cs](../Tests~/Editor/WeaponMechanismAuditTests.cs) **18/18** 和仓库原有 [SkillActionTests.cs](../Tests~/Editor/SkillActionTests.cs) **15/15**，合计 **33/33** EditMode 用例通过。新增测试的项目侧 Board、格坐标、选择、击杀与阶段策略只是测试替身；使用真实的 SkillRunner、目标分支、效果与属性。每个用例验证公开契约的一部分，不是原作对拍。

| 标记 / 新用例 | 数量 | 当前跑通的反例 | 未证明 |
|---|---:|---|---|
| 【十字】SharedCrossPattern | 3 | 真实 Runner 执行同一个 CrossImpact：Artemis 伤中心、推四邻；Cluster 伤推四邻保中心；Vents 以自己为中心伤推四邻。断言四个单位各自的 HP、位移与对角未命中 | 不含升级、被障碍挡住时的撞伤和原作预览 |
| BeamThenPush | 4 | 自定义教学激光：A/B 均存活时两份直击和两份撞伤；B 先死可以推入；第二格空可移动；第一格空不误推 B | 不是原作 Burst Beam 或 AP Cannon 的原样复刻 |
| 【空】EmptyCellNeedsCellActionAndGroundInput | 1 | 空格在单位分支里收不到，但同一施放的项目动作能从 Ground 输入给空格铺烟 | 不是 Smoke Drop 全部五格模板 |
| 【穿】KillPierceOnlyContinuesOnActualKill | 2 | 前敌存活则后敌不受伤；前敌死亡才穿透 | 未验证原作全部护盾、护甲、建筑规则 |
| 【链】WhipCycleWithNonDamageableConductor | 1 | 四节点环只遍历一次；非受伤建筑可导电 | 未验证所有导体、升级和地形 |
| DamagePreviewOnIsolatedStateLeavesLiveUnitsUntouched | 1 | 两套独立 ASC/棋盘跑同一技能，假算不动真 HP，实算值相同 | 不是通用模拟器或战斗回滚 |
| 【双】TwoCellsValidatedBeforeCastingAndSlotsAreSwappedTogether | 1 | CanCast 成功但同格选择非法；项目层拒绝，两个合法格才执行一次原子交换 | 未实现两次点击的 UI、换位后地形副作用 |
| 【归】KillCreditHealsOnlyTheCreditedLivingMech | 1 | 非致死不回血；一次真实击杀只给对应攻击者加一次血 | 非完整护甲/杀因系统，未实测尸体复活 |
| 【爆】CascadeEachDeathOnceButSurvivorCanTakeTwoExplosions | 1 | 菱形传播中三个死亡各爆一次；交叉位置的幸存者可受两次不同爆炸 | 未验证原作逐格优先级或本体自伤 |
| 【空击】MissPassiveLooksAtActualDamageForWholeAttack | 2 | 仅击中盾时反伤；同次攻击另有目标实际掉血时不反伤 | 盾为项目侧测试输入，不是完整护盾/酸/建筑系统 |
| 【召】SpawnedActorKeepsItsOwnAbilityAfterDeployerCastEnds | 1 | 部署技能已结束，生成单位还能以自己的 Runner 开火 | 未实现完整召唤物 AI、清场和升级 |

**如何复跑：** 按 [Tests~/README](../Tests~/README.md) 建立 Unity 测试工程，导入包和 Editor 测试目录，在 EditMode 选择这两个 fixture。最小独立目录只需要现有测试 asmdef、上述两个测试文件，以及同目录的 `AllocationMeter.cs` 和 `TestTags.cs`。测试结果 XML 存在运行工程处；架构检查 `python Tools~/verify_architecture.py` 也已通过。

**另一条验证未通过：** 按仓库原命令构建 `Tests~/Core/Core.csproj` 时，Core 库本身成功产出，而测试项目有 5 个 CS1061 编译错误，涉及测试访问 `GameplayAttribute.AddModifier/RemoveModifiersFromSource`、`GameplayAbilitySpec.PreparedDefaultContext` 等内部成员。因此不把独立 .NET Core 回归算为绿灯。未运行 PlayMode，也没有在原作内逐武器逐升级比对。

## 技术决策

普通炮击优先复用模板；多段瞄准、击杀传播、整场被动各保留明确的数据或规则接口。现在已有实验证据支持继续使用此 GAS 作为技能执行与数值层；**不支持声称现有编辑器可配齐 122 项，或从这一个游戏推断 GAS 对任意战斗类型都已验证。** 在决定是否改 Core 前，下一道门槛应是用同一规则分别跑“真实/预览”：实际两段输入的取消与付费、击杀爆炸牵动护盾/建筑、持续到敌方回合结束的独立召唤物三种完整武器。
