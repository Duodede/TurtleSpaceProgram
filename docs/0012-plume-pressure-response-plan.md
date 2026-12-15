# 0012 尾焰随环境气压动态变化：根因与整改计划（v3，保留现效果的连续响应）

> 状态（2026-12-15）：本计划的“快速定常解/重采样/伺服”路线已被 docs/0013 取代，改为 Waterfall 式分层参数化；保留仅作历史记录。

- 状态：**待确认的方案**（不是 ADR）
- 版本：**v3**。v1（等 0.12 s 重播）被“无缝无极”否决；v2（固定盒）被“尽可能保持当前效果”否决，理由见 §1.4
- 日期：2026-12-13
- 关联：`docs/adr/0008-runtime-gpu-plume-solver.md`、`0009-plume-ignition-shape-colour.md`、`0010-plume-spectrum-and-afterburning.md`、`docs/0011-plume-motion-plan.md`、`AGENTS.md`「火箭尾焰」「尾焰试验台」
- 用户要求：① 气压怎么变，尾焰就怎么**无缝、无极**地连续跟着变；② 要**迅速**；③ **尽可能保持当前的效果**。

---

## 0. 一句话结论

根因是：**求解盒的几何（盒长、半宽、聚类）是气压的函数，而场按固定细胞下标存储**；气压一变，每个细胞的世界坐标就变了，场被无插值地拉伸/压缩。现有代码用“等气压稳定 0.12 s 后清场重播”掩盖它，连续变化时永远等不到重播，松手后又跳一下。

v3 不换网格、不换显示参数——**今天的盒子公式、聚类、可见长度、渐隐位置全部原样保留**，因此任意固定气压下的稳态观感与今天逐位一致。新增的只有两件事：

1. **连续物理重采样（ALE）**：盒子每变一点，就把场按**物理位置**三线性重采样到新网格。场不再被拉伸/压缩，反复扫也不累积扭曲。
2. **连续伪时间伺服**：按气压的连续变化量，用局部 CFL 步把场连续推向当前气压的定常解。没有阈值、没有重播、没有交叉淡入。

显示包络直接沿用今天的盒长（盒子被一个平滑后的有效气压驱动），所以显示侧也没有台阶。**稳态效果不变、没有重播、响应连续且快**，这是三者同时成立的唯一组合。

---

## 1. 现状与两个被否决的版本

### 1.1 网格是气压的函数

`Plumes/PlumeSim.cs` 的 `PlumeSimDomain.Create`（:339）每帧按当前气压重算盒长（`12+5.5√(p_e/p_a)`，夹 16–34d，:377-385）、半宽（:401-404）、轴向聚类（:286-293）和入口/环境状态。试验台煤油机（出口直径 0.52 m）：1 atm `L=11.44 m/R=1.63 m`，0 atm `L=17.68 m/R=4.68 m`（ADR 0009 §11.21 实测）。

细胞数不变 → 气压变化 = **无插值、不守恒的几何拉伸**；反复扫反复拉/压，数值扩散累积。

### 1.2 重播只在气压停下后触发

`SimFieldNeedsReseed`（`VulkanRenderer.PlumeSim.cs:598`）过了阈值置 `PendingReseed`，但 `SettleSeconds` 在每帧域变化时被清零（:324-327）。按住箭头时域每帧都在动 → **永不重播**：场被拉伸、形状错、无响应；松手 0.12 s 后才 `ReseedSimSlot`（:632）清场 → **跳变**。

### 1.3 为什么 v1（离散预算）也被否决

“等输入稳定 → 跑一段瞬态 → 回落”仍是离散事件：输入停下时有“开始/结束”时刻，预算耗尽那一帧场还没完全收敛，观感是“先不动、再猛动、最后停住”，不满足“无极”。

### 1.4 为什么 v2（固定盒）被“保持现效果”否决

固定盒要把半宽从 1.63 m 扩到 4.68 m（2.9×），格数仍是 96×96×112。同样 48 个横向格要覆盖 2.9 倍的宽度，海平面近场/中场格距必然变粗（最佳两段映射也约 1.2–2×）。今天海平面的激波串、剪切层细结构、尾部渐隐都是按 `L=11.44 m` 的盒和它的聚类调出来的；换盒就是换观感。用户要求“尽可能保持”，固定盒不满足。

**结论：盒子不能换，必须保留今天的动态盒；要让场不被拉伸，就必须做物理重采样。**

---

## 2. 目标与不变量

| 编号 | 不变量 | 验收方式 |
| --- | --- | --- |
| **I0** | **保持当前效果**：任意固定气压下，网格、聚类、盒长、可见长度、渐隐位置、着色器常量与今天**逐位一致**；同一 `--frames` 的截图应与改动前逐像素相同 | 1/0.1/0 atm 三档截图与基线做逐像素比较（目标 0 差异） |
| I1 | **连续无台阶**：任意气压曲线下，可见长度是时间的连续函数，逐帧变化 ≤5%，没有重播/跳变时刻 | `--bench-sweep` 逐帧截图 + 长度曲线 |
| I2 | **迅速**：单帧变化 ≤1 decade 时形态 90% 到位 ≤0.15 s；1 atm↔0 整段 ≤0.4 s | 阶跃工况截图序列 |
| I3 | **稳态是求解器真解**：气压稳定后伺服步归零，场由全局时间推进决定 | 代码路径 + `--plume-sim-debug` |
| I4 | **反复扫不累积**：1→0→1→0… 每一轮的稳态与直接启动的稳态一致 | 截图/场回读 |
| I5 | **成本有界**：连续扫程额外成本 ≤0.05× 全局步成本；阶跃时 P95 ≤33 ms | `--bench-sweep` + 帧时间 |

---

## 3. 方案

### 3.1 P1：保留动态盒，盒子由平滑气压驱动

格子、聚类、显示全部沿用今天的 `PlumeSimDomain.Create`，只把**驱动它的气压**换成一个平滑状态：

```
p_eff  ：求解器边界（环境 rho/p/T、入口、上下限）和伺服目标，τ ≈ 0.06 s（≈ 盒长 / 环境声速）
p_domain：盒子几何（L、R、聚类）和显示包络，τ ≈ 0.12 s
```

- `p_eff` 的 60 ms 有物理出处：环境压力扰动穿过求解盒的声学时间；“背压重新平衡”本来就是这个尺度。
- `p_domain` 比 `p_eff` 慢，保证**盒子/显示包络永远不领先气体**：收缩时不会把还长的尾巴切掉、扩张时不会先画出一段空管。
- **资产不换**：`PlumeSimDomain.Create(plume with p_domain)` 的公式一字不改，所以固定气压下的盒子与今天完全相同（I0）。盒子只在 `p_domain` 变化时连续变化。

### 3.2 P2：连续物理重采样（让“盒子变了”不再等于“场被拉伸”）

新增一个 compute pass（与 step 共用 ping-pong 缓冲）：

**触发**：盒子相对变化超过 `RemapThreshold = 1%` 时，在下一帧的全局步之前跑一次重采样。1% 以内的轻微错位不可见，且不会累积（下一次重采样会拉回）。

**算法**（ALE 风格，读旧域、写新域）：

1. 对每个新网格细胞求其物理位置 `(x, y, z)`（新域映射）。
2. 用**旧域**的反映射把它换成旧网格的分数坐标（`SimStretchInverse` + 新增 `SimLateralUnmap`）。
3. 在旧域（读半）里做三线性采样，得到 6 个守恒量（ρ、ρu、ρv、ρw、E、ρY）。守恒量都是“每单位体积”的量，直接插值就是对的。
4. 旧域之外的新区域填**当前环境状态**（新的 ambient，静止、无燃料）。
5. 写入新域（写半），交换 ping-pong。

**关键性质**：

- 它保持的是**场的物理形状**，不是“旧形状”。盒子变大时，气体留在原地，新区域是环境气；盒子变小时，边界外的冷尾气被丢掉，但今天可见长度就在 `0.86×盒长`，边界外本来就在渐隐区，看不见。
- 因为保留今天的盒子公式和 `0.86` 位置，**可见长度/渐隐位置与今天完全一致**（I0）。
- 每次重采样只引入与 `Δ盒/盒` 同阶的插值误差（1% 的网格变化 ≈ 二阶小量）；配合下面的伺服，反复扫不会累积扭曲（I4）。
- push 常量不需要扩块：`PlumeSimConstants.Extra` 是空闲的 vec4，正好放旧域的 `(L, R, axialCluster, lateralCluster)`；新域在 `Domain` 里。旧网格分辨率与格子数不变（只是物理尺寸变），采样坐标可算。

**成本**：1.03M 细胞 × 6 通道 × 8 角 ≈ 0.3–0.5 ms/台（待实测）。1% 触发下，一次 1 atm→0 的整段变形约 40 次重采样，摊在 0.2–6 s 里，几乎不可见。

### 3.3 P3：连续伪时间伺服（无缝、无极、迅速）

#### 3.3.1 计费式连续调度

不设阈值、不设状态机。每个槽位维护一个连续累计量：

```
tokens += |Δln p_eff|                       // 本帧气压变化，单位 decade
steps   = min(localBudget, round(tokens * StepsPerDecade))
tokens -= steps / StepsPerDecade
```

- 气压静止 → `tokens` 不增长 → **伺服自动关闭**，场回到 100% 全局时间推进（I3）。
- 气压连续变化 → 按变化率花步数：0.8 decade/s 的扫程每台机 **≈2 步/帧**（五台机约 10 步/帧），几乎免费（I5），滞后 1–2 帧，肉眼不可见。
- 阶跃变化 → tokens 一次积起，按预算连续花完：1 decade 约 0.07 s，1 atm↔0 约 0.3 s，全程连续。
- 多台机同时变化时按场景预算切片（同今天 `SimSubstepBudget` 的思路）。

#### 3.3.2 局部伪时间步

`PlumeSimStep` 加一个分支（复用同一套 MUSCL + HLLC + 投影）：

```
dt = sp.live.y;                                  // 全局物理步（今天的行为）
if (sp.live.w > 0.0) {                           // 伺服步：局部 CFL
    float wave = length(state.a.yzw) + PrimSoundSpeed(state) + 1e-3;
    dt = sp.live.w * min(min(dx, dy), dz) / wave;
}
```

- `Live.w` 今天没人读，作为局部 CFL（0 = 全局步）。
- **物理时钟不跟伺服步走**：入口扰动相位用 `Live.z * Live.y`，`Live.z` 只统计全局步，`_simOwed` 也只在全局模式记账。
- 伺服步是**额外**跑的：每帧先跑正常全局步（保持非定常细节），再跑 `steps` 个局部步（把形状连续推向当前气压的定常解）。共用同一个场/缓冲/管线。
- 局部步会阻尼非定常结构：只在 `tokens > 0` 时跑；气压稳定后自动回到 100% 全局步进，入口扰动重新激励。

#### 3.3.3 成本

| 输入 | 伺服步 | 摊到每帧 | 观感 |
| --- | --- | --- | --- |
| 连续扫程 0.8 decade/s（6 s 走完 5 decade） | 750 步/台 | ≈2 步/帧/台 | 滞后 1–2 帧，不可见 |
| 阶跃 1 decade | 150 步/台 | 40 步/帧 → 4 帧 | 0.07 s，连续 |
| 阶跃 1 atm↔0 | 750 步/台 | 40 步/帧 → 19 帧 | 0.3 s，连续 |

`StepsPerDecade` 初值 150，由 S0 实测标定。

---

## 4. 文件级改动清单

### 新增

| 文件 | 内容 | 规模 |
| --- | --- | --- |
| `src/ProjectTurtle.Render/Plumes/PlumePressureServo.cs` | `p_eff`/`p_domain` 一阶跟随、tokens 累计/消费的纯函数（headless 可测） | ~90 行 |
| `docs/adr/0011-plume-pressure-response.md` | 决策记录：动态盒保留、ALE 重采样、连续伪时间伺服、显示滞后 | ~130 行 |

### 修改

| 文件 | 改动 |
| --- | --- |
| `Plumes/PlumeSim.cs` | 删 `ReseedGeometryFraction`/`ReseedAmbientDecades`；`Create` 公式**不动**（I0）；新增 `RemapThreshold`、`DomainChanged` 判据；`Constants` 把旧域打进 `Extra` |
| `ShaderSources.PlumeSim.cs` | 新增 `PlumeSimRemap` compute 着色器（三线性物理重采样 + `SimLateralUnmap`）；`PlumeSimStep` 增加局部 CFL 分支（`sp.live.w`） |
| `VulkanRenderer.PlumeSim.cs` | 新增 remap 管线；槽位维护 `p_eff`/`p_domain`/`tokens`/`RemappedDomain`；盒变 >1% 时先 remap 再步进；全局步 + 伺服步混合；**删除** `SimDomainMoved`/`SimFieldNeedsReseed`/`ReseedSimSlot`/`SettleSeconds`/`PendingReseed`/`SimReseedSettleSeconds`；调试打印 `p_eff p_domain tokens steps remaps` |
| `RocketPlume.cs` | `BuildSolvedConstants` 用 `p_eff` 复制出的 `PlumeInstance` 算 `ComputeShape`/发射（盒子仍来自 `slot.Domain`，可见长度不变）；其余不动 |
| `PlumeBench.cs` | 新增 `--bench-sweep <目标 atm> <秒>`（对数斜坡，可重复按序执行，无输入复现） |
| `LaunchOptions.cs` / `Program.cs` | `--bench-sweep`；`--plume-servo-steps`（预算）、`--plume-servo-decade-steps`（K）、`--plume-local-settle <n>`（S0 标定）、`--plume-sim-debug` HUD |
| `tests/ProjectTurtle.Smoke/Program.cs` | 删重播阈值检查；新增：伺服纯函数连续性、`p_eff`/`p_domain` 单调、盒判据、重采样坐标互逆 |
| `AGENTS.md` | 「火箭尾焰」「尾焰试验台」两段：动态盒保留、ALE 重采采样、连续伺服、删除 11.21 的重播描述 |
| `docs/adr/0009-…` | 追加 §11.22，把 11.21 标为已被取代 |

### 不动

`Engine/BRUTAL/`、`ProjectTurtle.Sim`、着色器管线/描述符布局、3D 存储图格式、96 步体积积分、**显示侧的可见长度/渐隐/裁剪公式**。

---

## 5. 备选方案与取舍

| 方案 | 优点 | 为什么不是首选 |
| --- | --- | --- |
| **A. 动态盒 + 连续重采样 + 连续伺服（推荐）** | 任意气压的盒子/聚类/显示与今天逐位一致；无重播、无台阶、无极；反复扫不累积 | 多一个 remap pass；重采样有微小插值扩散（需实测） |
| B. 固定盒 + 连续伺服（v2） | 无重采样 | 海平面中场格距变粗 1.2–2×，破坏当前观感 |
| C. 运行时定常解阶梯 + 连续插值 | 零延迟 | 内存/启动成本；两个激波位置不同的定常解插值会“双影”；丢掉时间推进 |
| D. 向新种子混合 | 实现最小 | 种子不是解，会抹平激波串 |
| E. 只做重采样，不做伺服 | 改动最小 | 只能保住旧形状，变不成新气压的真空锥（ADR 0009 §11.21 已写） |

**推荐 A。** C 留作退路：若 S0 实测 `StepsPerDecade` 大到 0.3 s 完不成 5 decade，再评估。

---

## 6. 验收

### 6.1 I0：保持当前效果（最高优先级）

```powershell
# 改动前后各跑一次，逐像素比较；期望 0 差异（固定气压下没有重采样、没有伺服步）
dotnet run --project src/ProjectTurtle -- --plume-test --plume-focus 3 --bench-pressure 1  --frames 300 --screenshot _scratch/pressure/base-1atm.png
dotnet run --project src/ProjectTurtle -- --plume-test --plume-focus 3 --bench-pressure 0.1 --frames 300 --screenshot _scratch/pressure/base-0p1atm.png
dotnet run --project src/ProjectTurtle -- --plume-test --plume-focus 3 --bench-pressure 0  --frames 300 --screenshot _scratch/pressure/base-vac.png
```

判定：三档都与改动前逐像素相同（同一帧数、同一机位；场是确定性的）。若出现差异，先查是否误触发了 remap/伺服（固定气压下两者都必须为 0 次）。

### 6.2 连续与速度

```powershell
# 连续扫程：2/4/6 s
dotnet run --project src/ProjectTurtle -- --plume-test --plume-focus 3 --bench-sweep 0 6 --frames 120 --screenshot _scratch/pressure/sweep-t2.png
dotnet run --project src/ProjectTurtle -- --plume-test --plume-focus 3 --bench-sweep 0 6 --frames 240 --screenshot _scratch/pressure/sweep-t4.png
dotnet run --project src/ProjectTurtle -- --plume-test --plume-focus 3 --bench-sweep 0 6 --frames 360 --screenshot _scratch/pressure/sweep-t6.png

# 阶跃：0.02 s 内 1 atm → 0，抓 1/4/8/16 帧
dotnet run --project src/ProjectTurtle -- --plume-test --plume-focus 3 --bench-sweep 0 0.02 --frames 1  --screenshot _scratch/pressure/step-f1.png
dotnet run --project src/ProjectTurtle -- --plume-test --plume-focus 3 --bench-sweep 0 0.02 --frames 4  --screenshot _scratch/pressure/step-f4.png
dotnet run --project src/ProjectTurtle -- --plume-test --plume-focus 3 --bench-sweep 0 0.02 --frames 8  --screenshot _scratch/pressure/step-f8.png
dotnet run --project src/ProjectTurtle -- --plume-test --plume-focus 3 --bench-sweep 0 0.02 --frames 16 --screenshot _scratch/pressure/step-f16.png

# 反复扫：0→1→0→1→0，验证不累积
dotnet run --project src/ProjectTurtle -- --plume-test --plume-focus 3 --bench-pressure 0 --bench-sweep 1 6 --bench-sweep 0 6 --bench-sweep 1 6 --bench-sweep 0 6 --frames 1440 --screenshot _scratch/pressure/cycle.png
```

| 指标 | 要求 |
| --- | --- |
| 连续扫程逐帧可见长度 | 相邻帧变化 ≤5%；t=6 s 与直接 0 atm 稳态差 ≤10% |
| 阶跃 1 decade | 90% 到位 ≤0.15 s |
| 阶跃 1→0 | 90% 到位 ≤0.4 s；无单帧跳变 >5% |
| 回程 0→1 | 与直接 1 atm 稳态差 ≤10% |
| 反复扫第四段回 0 | 与第一段 0 的截图差 ≤5%（无累积） |
| 帧时 | 连续扫程 P95 ≤17 ms；阶跃 P95 ≤33 ms；稳态 P50 不变 |
| 场回读 | `--plume-dump`：扫程末 vs 直接 0 atm，前 5 倍直径轴线 `ρY`/T/Mach 差 ≤10%，无 NaN |

### 6.3 S0 标定（先做）

1. **重采样扩散**：加隐藏开关 `--plume-remap-test <n>`（连续做 n 次“放大 1% 再缩回”的重采样，不步进），量同一稳态场的剖面差随 n 的增长。要求 n=200 次后轴线剖面差 ≤2%。
2. **伺服收敛率**：`--plume-local-settle <n>` 固定气压一次性跑 n 个局部步后 `--plume-dump`，与全局推进 5 s 的参照解比较，找“差 ≤5%”的最小 n，换算 `StepsPerDecade`。

这两项决定 §3.3 的预算和“0.3 s 完 5 decade”是否成立；先做，再动正式代码。

---

## 7. 分阶段

| 阶段 | 内容 | 工期 | 退出条件 |
| --- | --- | --- | --- |
| **S0** | remap 测试开关 + 局部步开关 + 两项标定 | 0.5 天 | 给出重采样扩散率和 `StepsPerDecade`；若扩散/收敛任一不达标，转方案 C |
| **S1** | 平滑气压（`p_eff`/`p_domain`）+ 删重播 + 连续 remap 接入 | 1 天 | I0 逐像素一致；扫程无扭曲 |
| **S2** | 连续伺服 + `--bench-sweep` + 阶跃工况 | 1 天 | I1/I2/I4/I5 达标 |
| **S3** | 文档、冒烟、清理 | 0.5 天 | 全量验收 + `build/verify.ps1` VERIFY PASS |

总计约 **3 天**。

---

## 8. 风险与回退

| 风险 | 概率 | 影响 | 回退 |
| --- | --- | --- | --- |
| 重采样扩散在长扫程后可见 | 中 | 高 | 提高触发阈值到 2–3%（盒错位仍不可见，重采样次数减半）；或改用二次（三线性→三三次）重采样；极端情况转方案 C |
| 局部步收敛太慢（`StepsPerDecade` 大） | 中 | 高 | 转方案 C（定常解阶梯 + 连续插值，零延迟） |
| 重采样时盒子收缩，边界外冷尾气被丢 | 低 | 低 | 可见长度在 `0.86×盒长`，边界外本就在渐隐区；必要时把 `p_domain` 的收缩再放慢 |
| 局部步阻尼非定常结构 | 中 | 中 | 只在 tokens 累积时跑；扫程中伺服步只占全局步的 1/8，观感影响小 |
| 五台机同时阶跃时帧时超标 | 中 | 中 | 场景级预算切片；按变化幅度排序；降 `--plume-servo-steps` |
| 固定气压下意外触发 remap/伺服，破坏 I0 | 低 | 高 | 冒烟断言：`--bench-pressure` 固定时 remap 次数 = 0、伺服步 = 0 |

---

## 9. 需要确认的决策

1. **方案 A（动态盒 + 连续重采样 + 连续伺服，推荐）** 还是 **C（定常解阶梯 + 连续插值）**？建议先做 S0，用实测扩散率/收敛率定。
2. 阶跃目标：1 decade ≤0.15 s、1 atm↔0 ≤0.4 s，可以接受吗？还是要更激进（允许掉到 15 fps 换 0.1 s）？
3. 重采样触发阈值 1% 可以接受吗？（更大阈值 = 重采样更少、扩散更小，但盒错位最多 3%，肉眼不可见）
4. 是否现在补“高度 → 气压”模型（等温大气，H≈8.5 km）？不在根因链上，但“外界气压”最终要有来源。

---

## 10. S0 实测结果与结论（2026-12-13）

这一节记录 S0 真实跑出来的数，结论是：**重采样成立；局部伪时间伺服不成立，P3 需要改。**

### 10.1 做了什么

- 新增 `PlumeSimRemap` compute 着色器：按物理位置把守恒量（ρ、ρu、ρv、ρw、E、ρY）三线性重采样到新盒，盒外填环境气；旧域参数走 `PlumeSimConstants.Extra`。
- `PlumeSimStep` 增加局部 CFL 分支（`Live.w`）；初版用 `min(dx,dy,dz)`，实测比全局 CFL 宽约 2 倍（全局把横向两项都算进 CFL），已改为与全局同形的三方向求和。
- 海绵层在伪时间步下按 `dt / 全局dt` 缩放，保证定常解不随局部时钟漂移（全局模式仍是 1.0，`I0` 不变）。
- 调试开关：`--plume-remap-test`、`--plume-remap-scale`、`--plume-local-settle`、`--plume-local-cfl`；`--plume-sim-steps 0` 让场停在种子/标定结果上。

### 10.2 重采样：成立

度量口径：`_scratch/s0/compare.py`，轴线 `ρY` 剖面相对 L2、全字段 `ρY` 相对 L2、总排气质量相对差。

| 工况 | 轴线 ρY | 全字段 ρY | 质量 |
| --- | --- | --- | --- |
| **identity 对照**（scale=1.0，200 个往返） | **0.0000** | **0.0004** | **0.0000** |
| 1.01 往返 ×50（100 次重采样） | 0.147 | 0.300 | 0.052 |
| 1.01 往返 ×200 | 0.222 | 0.434 | 0.097 |
| 1.01 往返 ×800 | 0.337 | 0.614 | 0.158 |

- **identity 逐位复现**，说明映射/反反映射/三线性采样本身没有 bug。
- 1% 盒变化每次重采样约损失 0.15% 的轴线剖面；1% 阈值下一次完整扫程要重采样约 55 次，累计约 8%，偏大。**阈值应取 5–10%**：一次扫程只重采样 6–11 次，累计损失 <1.5%，而盒错位 5–10% 期间由伺服/形状本身覆盖。
- 平均耗时：约 **0.34 ms / 次重采样**（96×96×112）。

### 10.3 局部伪时间伺服：不成立

度量口径：固定 1 atm，从同一种子出发，跑 n 个局部 CFL 步后 dump，与“物理推进 600 帧 ×32 步 = 19 200 步”的参考场比较。

| n（局部步） | 轴线 ρY | 全字段 ρY | 质量 |
| --- | --- | --- | --- |
| 512 | 0.546 | 1.062 | 0.228 |
| 1024 | 0.614 | 0.947 | 0.094 |
| 2048 | 0.257 | 0.938 | 0.459 |
| 4096 | 0.314 | 0.987 | 1.064 |
| 8192 | 0.270 | 1.024 | 1.044 |
| 16384 | 0.313 | 0.953 | 0.882 |

- **8k → 16k 仍在变**：两者的全字段 `ρY` 相对 L2 = **0.508**，变化集中在中远场（轴线 z=48 处 0.035→0.060，z=64 处 0.059→0.0135），近场（z=8–24）已经稳定。
- 局部 CFL 降到 0.35 也不改善（2048 步轴线 0.543，4096 步 0.209）。
- 平均耗时：**≈1.0 ms / 步**（4096 步 4.1 s），比计划假设的 0.2 ms 高 5 倍。

**两个根因：**

1. **近轴慢不是伪时间能解决的**：全局 `dt` 由近轴最小横向格（0.0117 m）钉死，局部步在近轴也只能取同样的 `dt`；沿轴线的前进速度没有任何提升。远场靠大 `dt` 跑得很快，于是近场/远场伪时间进度不一致，中远场一直在“追”近场，表现为长期振荡。
2. **聚类网格 + 局部步不稳定**：MUSCL 重构按等距单元写（不除格距），远场大 `dt` 放大了这种不一致；加上逐格海绵缩放，定常解对局部时钟敏感。

**结论：不能用局部伪时间步做气压伺服的“快速定常解”。** 继续沿这条线调参没有意义。

### 10.4 现在的岔路

| 路线 | 做法 | 代价 | 观感/物理 |
| --- | --- | --- | --- |
| **A. 显示空间气压形变** | 保持求解场不动，在体采样时按“当前气压包络 / 场所在气压包络”做连续的径向+尾部坐标变形，同时用现有气压门控改颜色 | 1 天，无新求解器 | 瞬时、无缝、无极；物理上是自相似变形，不是新解（用户曾否决过隐式拉伸，必须用解析包络校准并证明不是“只扩一点”） |
| **B. 快速定常求解器** | 新增抛物化（空间推进）/隐式定常求解器，每帧或按变化率解出当前气压的定常场，再混入时间推进场 | 2–3 天，新求解器 | 瞬时且是物理解；风险最高，但根治 |
| C. 运行时定常阶梯 | 先有 B 才有意义（阶梯本身要靠快速定常解算出来） | 依赖 B | 零延迟，但内存/插值双影 |
| D. 接受慢 | 物理上 20–60 ms 的背压平衡，在慢放下就是 20–60 s | 0 | 不满足“迅速” |

**建议：先做 A 做视觉验证（一天内能判断“形变是否被接受”），同时评估 B 的空间推进求解器。** 如果 A 的形变在 1 atm↔0 的 A/B 里读起来仍然像“拉伸”，就直接上 B。

### 10.5 工作区状态

- S0 的代码（remap 着色器、局部步长的调试分支、`--plume-*` 标定开关、海绵伪时间缩放）都在工作区，未提交；全局推进路径与 `I0` 不变（海绵缩放在 `live.w=0` 时恒为 1）。
- `dotnet build` 0 警告 0 错误；`SMOKE PASS`。
- 检查点标签 `checkpoint/pre-pressure-response` 仍是开工前的版本，随时可回。

---

## 11. 参考实现调研（2026-12-13）

用户要求看 GitHub 上同类项目怎么做。`web_search` 工具因余额不足（HTTP 402）不可用，改用 `Invoke-WebRequest` 直接抓 GitHub（本机 Watt Toolkit 的 hosts 加速可用）。

### 11.1 Waterfall（KSP 尾焰渲染的事实标准）

- 仓库：<https://github.com/post-kerbin-mining-corporation/Waterfall>
- `Source/Waterfall/EffectControllers/AtmosphereDensityController.cs`：

  ```csharp
  protected override float UpdateSingleValue()
  {
      //(float)parentModule.vessel.mainBody.GetPressureAtm(...)
      return (float)Math.Pow(parentModule.part.atmDensity, Settings.AtmosphereDensityExponent);
  }
  ```

  `Settings.AtmosphereDensityExponent = 0.5128`（`Source/Waterfall/Settings.cs`）。
  **整条尾焰只读一个标量 `d = ρ_atm^0.5128`**（真空 0 → 海平面 1）。

- 模板（`GameData/Waterfall/Templates/waterfall-kerolox-lower-1.cfg`）把 `d` 经配置曲线映射到每一层网格的参数，例如煤油机：
  - 真空层 `_ExpandLinear`：`d=0 → 28`、`d=0.2 → 15`、`d=0.5 → 6`、`d=1 → 0`（真空锥猛烈张开，海平面收成柱）；
  - 层网格 Y 轴缩放：真空 2×、海平面 1×；
  - 亮度：蓝色真空层 `d=0 → 20×`、`d=0.2 → 12×`、`d=0.7 → 0.5×`；红色中层 `d=0.2 → 2×`、`d=0.3 → 8×`、`d=0.5 → 12×`、`d=1 → 0`；烟灰色海平面层与真空层各自淡入淡出；
  - 激波（`shock1`）、尾焰（`plume`）、絮流（`wisp`）、油门闪光、扰动、点光各是一个独立 `EFFECT`，各自一条曲线。
- 形态不是体积解算：每个 `EFFECT` 是一个 `fx-cylinder` 网格 + 加性噪声着色器（`Additive (Dynamic)`），叠加成整条焰。

### 11.2 RealPlume（KSP，SmokeScreen 粒子/激波模型）

- 仓库：<https://github.com/KSP-RO/RealPlume>
- `GameData/RealPlume/000_Generic_Plumes/Deprecated/Kerolox-Lower.cfg`：`MODEL_MULTI_SHURIKEN_PERSIST` 的每条参数都是**环境密度曲线**：

  ```
  linGrow   { density = 1.0 -0.2; 0.25 0; 0.07 4; 0.035 12; 0.0 25 }
  logGrow   { density = 1.0 1; 0.2 1; 0.1 7; 0.0 2 }
  emission  { density = 1.0 10; 0.2 12; 0.1 9; 0.035 15; 0.0 13 }
  speed / energy / alphaMult / xyForce ... 同理
  ```

  激波锥是独立子模型，用密度阈值硬切（`density = 0.52 1; density = 0.50 0`），即“密度低于某值时激波消失”。

### 11.3 结论：行业里没有人对气压响应做瞬态解算

| | Waterfall / RealPlume | 本项目当前 |
| --- | --- | --- |
| 形态来源 | 作者参数化的网格/粒子 + 曲线 | 运行期 3D 有限体积解 |
| 气压响应 | 每帧读一个密度标量 → 曲线，**瞬时、连续、无极** | 时间推进，慢放 30–170 s |
| 状态正确性 | 作者调到“看起来对” | 物理正确但慢 |
| 成本 | 极低 | 每秒 16 步 × 1 ms |

这解释了为什么我们的 A（几何形变）和 B-lite（粗网格目标）都不顺：它们都在试图保留“解”，而气压响应在工业实现里根本不是一个解的问题，而是一个**稳态参数化**问题。

### 11.4 对方案的影响

1. **不要再追求“快速定常解”**（局部伪时间、粗网格目标都已实测失败）。
2. **最贴合现有代码的做法：参考状态阶梯 + 连续混合**。在 1 atm / 0.1 atm / 0 三个参考气压下各保留一份已收敛的求解场（当前代码在固定气压下本来就能给出这些场，启动时惰性准备），显示时按 `d = p_a^0.5128` 在相邻两份之间连续混合。保留了解算出来的形态与细节，气压响应是瞬时的、连续的；代价是 2–3 份体积（每份 ~8 MB）和中间气压下“两份场叠加”的双影。
3. **Waterfall 式分层参数化**是更彻底的路线：把尾焰拆成真空蓝锥 / 中层红鞘 / 海平面烟柱 / 激波串几层，每层一条密度曲线。代码量与美术调参都大，但最接近工业做法。
4. 若坚持单一解场：只能在**小气压差**（±0.3 decade）内用形变抹平，大幅变化仍要靠慢放推进——不满足“迅速”。

**建议下一步：先做 2（参考状态阶梯 + 连续混合），它是唯一能同时满足“保持现效果、无缝无极、迅速”且不需要新求解器的方案。**

### 11.5 落地：开发期生成 + 运行期查表（2026-12-13 决定）

用户拍板：**5 档、全分辨率、做成一套可重跑的工具，预计算成数据文件，运行期不做交互预热**。

- 工具：`tools/PlumeLadder`（已加入解决方案）。它不新建 Vulkan 工程，而是驱动已构建的游戏可执行文件：
  `--plume-test --plume-focus <engine> --bench-pressure <p> --plume-sim-steps 24 --frames 400 --plume-dump <tmp>`，
  每档 9 600 步，跑完读取 dump、ZLib 压缩、打包。
- 档位按归一化密度 `d = p^0.5128` 均匀：`d = 0, 0.25, 0.5, 0.75, 1` → `p ≈ 0, 0.067, 0.259, 0.571, 1 atm`。
- 数据文件：`assets/plumes/bench-<engine>-<fuel>.plumeladder`，头部含 magic、格式版本、引擎 key
  （`PlumeLadderKey`，燃料/喷口/室压/面积比/gamma/R/网格/档位）、网格、步数、档数，随后每档一条记录：
  `d`、环境密度、盒长/半宽/聚类、未压缩/压缩字节数、ZLib 压缩的 RGBA16F 体积。
- 重跑：`powershell -NoProfile -ExecutionPolicy Bypass -File build\plume-ladder.ps1`；改引擎参数或求解器后
  必须重跑，key 不匹配时运行期拒绝加载而不是静默用错。
- 体积：全分辨率 5 档压缩后约 6–7 MB/台，5 台约 30–35 MB；单文件低于 10 MB 的入库上限。
- 运行期（待接）：按引擎 key 找到文件 → 解压上传 5 张 3D 纹理 → 每帧按 `d` 取相邻两档做归一化混合；
  **运行期零求解**，启动无预热掉帧。
- 文档：ADR 0009 当年删除烘焙场，这次以“求解器产物 + 版本校验的数据文件”形式恢复，需在 ADR 里补记这一反转。
