# 动画系统接入计划：基础平移/旋转动画与骨骼蒙皮动画

> 状态：待评审（未经审核确认前不动实现代码、不改 `.blend`、不发 GitHub Release）
> 日期：2027-01-02
> 范围：`TSP.Render` 动画运行时与导入扩展、`VulkanRenderer` 动态顶点缓冲通道、`TSP.Viewer` 角色资产目录与实例生命周期、`turman` 角色 LOD 与 Release 资产管线、测试与分层验证。
> 非范围（本阶段不做）：玩家角色控制器与物理碰撞行走、IK（脚部贴地 / 视线 IK 留作后续）、形态键（Morph Target）与面部 BlendShape、动画编辑器 UI、GPU 实时光追专用骨骼管线。

## 0. 结论与推荐方案（TL;DR）

1. **用一棵统一的 glTF 节点树同时支撑两类需求**：
   - **基础平移/旋转动画**：既支持代码侧曲线/补间（从 A 到 B 平移、绕轴旋转、往复摆动、循环/单次/往返、缓动函数，面向舱门、太阳能翼、天线、平台及任意对象根变换），也支持 glTF 自带的 `translation` / `rotation` / `scale` 节点轨道（面向美术在 Blender 里做的开合、旋转动作）。骨骼关节本质上也是 glTF 节点，因此两条能力共用同一套采样、时间轴、循环和交叉淡入淡出（crossfade）逻辑。
   - **人物骨骼蒙皮动画**：标准 glTF 2.0 `skins`（`joints`、`inverseBindMatrices`、`JOINTS_0`、`WEIGHTS_0`）+ 线性混合蒙皮（Linear Blend Skinning, LBS），支持按骨骼关节索引查找、姿态插值、多动作交叉淡入淡出与原地根位移控制。
2. **渲染接入首选：CPU 预蒙皮（CPU LBS）写入“持久映射动态顶点缓冲”，直接复用现有全部绘制 pass 与管线。**
   - 不把关节矩阵塞进 `_setLayout`、不改 `MeshVertex`（保持 72 B / location 0..5）、不改 `ObjectConstants`/Push（保持 212 B，远离 256 B 上限）、不新增任何图形管线或 GLSL 着色器。
   - 主场景、太阳阴影、点光源阴影、镜面/探针反射、SSR 反射、透明面罩玻璃、再入等离子等所有遍历 `Scene` 网格句柄的 pass **自动拿到变形后的网格**，不存在漏改某一个 pass 导致“本体动了影子没动 / 反射里是 T-pose”的问题。
   - 渲染器只需新增 `AddDynamicMesh` / `UpdateDynamicMesh` 两个资源 API 和一个在 `WaitForFence` **之后**执行的统一 flush 步骤（严禁用现有 `UpdateMesh` 逐帧更新蒙皮网格——它会每帧销毁并重建 VMA 缓冲）。
   - 运行时在接口上把“姿态计算”与“顶点变形”分开，后续角色数量上来后可把 CPU LBS 替换为 Compute 预蒙皮，而上层 `CharacterInstance` 与 `RenderExtract` 接口不变。
3. **角色资产复用现有零件 LOD + Releases 机制，不改贴图表架构**：
   - `GLTF_SEPARATE` 导出外部纹理版本：`<stem>.gltf`（LOD0，带动画）+ `<stem>_lod1.gltf` + `<stem>_lod2.gltf`（LOD1/2 不带重复动画），三者共享同名 PNG 外部 URI；用现成的 `GltfImporter.LoadShared` 复用纹理槽。
   - 打包成 `turman.zip` 发布到 GitHub Releases（建议 tag `characters-v1`），仓库只跟踪 `data/characters/manifest.json`；新增 `scripts/fetch-characters.cmd`（内部直接调用已支持 `--manifest` 的 `TSP.Assets`，无需改工具代码）。
   - 贴图必须在 `VulkanRenderer` 构造前进入全局 `textureSources` 表（固定上限 `MaxTextures = 128`），与零件/VAB 共用同一张贴图表。
4. **必须经过外部发布确认的步骤**：推 GitHub Release 属于外部副作用，实施时须先征得用户确认；本地开发和验证可先用本地压缩包/本地 manifest 跑通。

---

## 1. 项目现状核对（基于当前代码与实测）

> 以下行号基于 2027-01-02 `main` 工作区当前状态（工作区存在其他在途未提交修改，实现前需复核行号漂移）。

### 1.1 渲染器与资产现状

| 事实 | 位置 / 证据 | 对动画接入的影响 |
|---|---|---|
| `GltfImporter` 明确只支持静态网格，皮肤和动画目前**没有被读取**，文档注释称会拒绝（旧设计约束） | `src/TSP.Render/GltfImporter.cs:7-16`；网格分支只处理 `primitives` | 需要扩展导入器解析 `skins` / `animations` / `JOINTS_0` / `WEIGHTS_0`，并更新这段过时注释 |
| 场景是扁平的 `SceneObject` 数组，模型变换直接存矩阵 `SceneObject.Model`，不存层级父子关系 | `src/TSP.Render/Scene.cs`；`RenderExtract.cs:2793-2815` `AddObject` | 层级与骨骼树应由动画运行时维护，渲染器继续只消费每帧算好的 `Model` 矩阵和网格句柄 |
| `MeshVertex` 为 72 B：`Position/Normal/Uv/Tangent/Color/LocalPosition`（location 0..5）；`MeshIndex` 引用渲染器 `_meshes` 网格句柄 | `src/TSP.Render/MeshVertex.cs`；`VulkanRenderer.cs` / `VulkanRenderer.Resources.cs` 管线 `VertexInput` | 若改 `MeshVertex` 会波及时地形与所有管线；采用外部并行的蒙皮权重数据，避免改顶点结构 |
| `ObjectConstants`（push constant）为 **212 B**，`heat.yzw` 标为保留未用；距离 256 B 上限余量很小 | `VulkanRenderer.Resources.cs:1529` 起；`ShaderSources.cs` 顶部 `Push` | 采用 CPU 预蒙皮则 push 完全不用动；未来若改 GPU 蒙皮，关节基址也必须从保留字段挤出，不能超 256 B |
| 矩阵以**行主序**从 `float4x4` 上传，GLSL 按列主序读出即转置，故着色器里直接写 `pc.model * vec4(pos, 1)`（不要手动 transpose） | `ShaderSources.cs` PBR 顶点段注释 | CPU 行向量公式与 GLSL 写法要严格对应，见 §4 |
| 法线变换假设 `pc.model` 为**均匀缩放**（`vNormal = mat3(pc.model) * normal`，片元端 `normalize(vNormal)`） | `ShaderSources.cs:101`、`1106` | 角色缩放可安全放在 `SceneObject.Model` 的均匀缩放分量上，法线仍为单位向量 |
| `_setLayout` 的 binding 0..24 已占满规划槽（23/24 为极光 SSBO/sampler），每套描述符集都要在 **4 处**同步写（frame set 写入、mirror copy、probe copy、resize 的 `UpdateHdrSceneDescriptor`）；descriptor pool 的 StorageBuffer 计数也需要同步调 | `VulkanRenderer.cs`（`DescriptorSetLayoutBinding` 循环与 copy 段） | 这是不在第一阶段走“SSBO 关节矩阵表 + 顶点着色器蒙皮”的直接原因：要动所有绘制管线与 4 处描述符集维护点 |
| 阴影、点阴影、镜面、探针、反射、透明 pass 各自遍历场景对象与网格缓冲绘制 | `VulkanRenderer.Passes.cs` 多处 `IndexBuffer` / `VertexBuffer` 绑定循环 | CPU 预蒙皮只更新网格顶点缓冲内容，所有 pass 自然一致，零 pass 修改 |
| 现有 `UpdateMesh(handle, mesh)` 每次把旧缓冲丢进 `_pendingMeshFree` 并调用 `CreateMesh` **新建 VMA 顶点和索引缓冲** | `VulkanRenderer.Resources.cs:568-579`、`611-646` | **绝不能用 `UpdateMesh` 做每帧蒙皮更新**；必须新建持久分配、原位覆写的动态网格 API |
| `CreateMesh` 的顶点缓冲本身就是 `HostAccessSequentialWriteBit | MappedBit` 持久映射 + `FlushAllocation` | `VulkanRenderer.Resources.cs:611-645` | 动态网格可以直接复用这套 VMA 创建参数，只把“覆写映射内存”的时机放到 fence 之后 |
| `DrawFrame` 中先 `WaitForFence`（约 3446 行），随后 `FlushPendingMeshFree()`（3452 行），再上传每帧 UBO 等持久映射资源 | `VulkanRenderer.cs:3446-3458` | 动态蒙皮顶点 flush 就插在 `FlushPendingMeshFree()` 旁边，天然满足“上一帧 GPU 不再读该缓冲”的同步约束 |
| 纹理槽固定 `MaxTextures = 128`，构造 `VulkanRenderer` 时一次性上传 `textures` 表 | `VulkanRenderer.cs:35`、`588-598`；`RenderHost.cs:84` | 角色纹理必须在渲染器创建前加入 `textureSources`（`Program.cs:575` 加载 `PartModelCatalog` 的同一阶段），运行中不能临时加槽 |
| `GltfImporter.LoadShared(path, textureTable, slotsByImageKey)` 已实现按解析后图片路径复用全局槽位，按 `<stem>_lod1.gltf` / `<stem>_lod2.gltf` 命名链加载 | `GltfImporter.cs:61-94`；`PartModelCatalog.cs:16-21, 76-99` | 角色 LOD 链直接照抄 `PartModelCatalog` 模式；关键是外部 PNG URI 在各 LOD 间指向同一文件 |
| `PartLodPolicy` 距离阈值为 36 m / 120 m、滞回 0.12，面向火箭零件尺寸 | `src/TSP.Render/PartLodPolicy.cs` | 对约 1.5 m 的角色偏宽，建议给 `Select` 增加带阈值参数的重载，角色用 15 m / 45 m（保持原重载行为不变） |
| `TSP.Assets` 已支持 `--manifest` 参数、`models` 与 `packages` 两种清单结构、zip 下载和逐文件 SHA-256 校验 | `tools/TSP.Assets/Program.cs:8-18, 255-287` | 只需新增 `scripts/fetch-characters.cmd` 和角色 manifest，不用改 C# 下载工具 |
| 当前 `.gitignore` 第 107 行整目录忽略 `/data/characters/`，而 `tools/character/` 未被忽略 | `.gitignore:106-107`；`git check-ignore` 实测 | 改为忽略 `/data/characters/*` 并加 `!/data/characters/manifest.json` 否定规则，即可跟踪清单而不入库 `.blend`/`.gltf`/贴图 |

### 1.2 `turman` 角色实测结果（只读探测，未改动仓库）

对 `data/characters/turman.blend`（本机 Blender `D:\Blender\blender.exe`）做了只读场景检查与临时目录导出测试（导出文件放系统 `%TEMP%` 并已删除，未保存 `.blend`）：

- **结构**：单个网格 `mesh_0` 挂在骨骼对象 `Turman_Rig` 下，1 个 Armature 修改器；Blender 内 `23,904` 顶点 / `43,570` 三角面，`16` 个顶点组，共 `17` 根骨（`root` 为非形变骨 + `hips/spine/chest/head`、双臂 `upper_arm/forearm/hand`、双腿 `thigh/shin/foot`）。
- **材质与贴图**：4 个材质 `Material_0`（身体）、`Helmet_Material`（头盔）、`Helmet_Glass`（面罩玻璃）、`Helmet_BottomCap`；4 张贴图（`textures/` 下的 BaseColor / Normal）。面罩玻璃若导出为 alpha 混合，将走现有透明 pass（见 §8 验证层要求）。
- **尺寸与朝向**：原始高度约 **59.64 m**（Blender Z 轴向上时脚底在 z≈0.015，原点在脚底附近，方便落地摆放）。默认 `export_yup=True` 后 Blender `-Y` 正前方映射为 glTF `+Z` 正前方，与 `RenderExtract.ModelMatrix` 的 `up=+Y, forward=+Z` 约定一致。
- **导出后真实规模**（法线硬边与 UV 岛接缝会拆分顶点）：

| 导出档位 | 实测三角面 | 实测 glTF 顶点数 | 实测 skin 数 / 关节数 | 备注 |
|---|---:|---:|---|---|
| LOD0（原网格） | 43,570 | 47,317 | 1 / 17 | 4 个 primitive；每个 primitive 带 `POSITION/NORMAL/TEXCOORD_0/JOINTS_0/WEIGHTS_0` |
| LOD1（Decimate ratio=0.45） | 19,605 | 25,179 | 1 / 17 | `export_apply=True` 下 skin 与动画完整保留 |
| LOD2（Decimate ratio=0.20） | 8,713 | 13,379 | 1 / 17 | 同左 |

  注意：上面 glTF 顶点数是**跨 4 个 primitive 求和**的拆分后顶点总数（LOD1 为 25,179，LOD2 为 13,379），后续每帧带宽预算应按 glTF 顶点数而非 Blender 顶点数估算。

- **导出参数关键实测结论（必须写进导出脚本）**：
  1. 默认 `export_anim_slide_to_zero=False` 时，`Walk` 采样器最大时间实测为 **1.041667 s**（25/24），直接按 `time % duration` 循环会在接缝处多停一帧。
  2. 设置 `export_anim_slide_to_zero=True` + `export_animation_mode='ACTIONS'` + `export_frame_range=False` + `export_force_sampling=True` 后：实测 `t_min = 0.0`、`t_max = 1.0`，`hips` 旋转通道 25 个采样，首四元数与末四元数完全一致（无缝循环）。时间平移功能由 `export_anim_slide_to_zero` 控制。
  3. `export_apply=True` **不会**把 Armature 修改器烘进静态网格（Blender glTF 导出器排除骨架修改器），蒙皮与 `Walk` 完整保留；但导出前不要在代码里把 Armature 手动 apply 掉。
  4. 实测 `Walk` 含 `17 × 3 = 51` 条通道（`translation/rotation/scale` 各 17 条），插值混合为 `LINEAR` 和 `STEP`（因为 `export_optimize_animation_size=True` 默认把不变量压成常量段，sampler 必须逐通道读取插值类型，不能全局假设 LINEAR）。
  5. **Blender 导出的 `nodes` 数组顺序不是父先子后**：实测 `nodes[0]` 是 `head`，而它的父链 `chest/spine/hips` 排在后面的下标里！绝不能写 `for (i = 0; i < nodes.Length; i++) global[i] = local[i] * global[parent[i]]` 这种单遍正序循环，必须先拓扑排序（见 §4.1）。
  6. `ibm` 为 `MAT4`（`componentType=5126` float32，count=17，`byteStride` 为空）。当前 `GltfImporter.ReadFloats` 的分支只支持 `Scalar/Vec2/Vec3/Vec4`，遇到 `Mat4` 会抛 `NotSupportedException`——必须补 `Mat4 => 16`。
  7. `ReadIndices` 用来读索引时会校验“值小于 vertexCount”，**不能**拿它去读 `JOINTS_0`（关节索引经常大于某 primitive 内顶点计数语义的误用，而且它可能含 `UnsignedByte`）；要写专用的无符号整数读取函数并校验值小于 `skin.joints.Length`。
  8. 默认 `export_tangents=False`，glTF 里只有 `POSITION/NORMAL/TEXCOORD_0`；现有导入器本身会补齐缺失切线，CPU 蒙皮时把切线 xyz 一并变换即可。
  9. 当前 `.blend` 只有 `Walk` 一个动作；以后加 `Idle/Jump` 等多动作时要注意 Blender 5.x 的 slotted action 机制：导出脚本在导出前检查 `bpy.data.actions` 数量，并把全部目标动作通过 NLA track 或 action 用户关系暴露给 `export_animation_mode='ACTIONS'`，导出后断言 glTF `animations` 包含所有预期名字，缺动作直接报错而不是静默少导。

---

## 2. GitHub 可行方案调研与取舍

以下仓库均在本次调研中核实了仓库地址、许可证与维护状态（star 数为 2027-01-02 查询值，仅供参考）。

| 方案 / 仓库 | 许可证 / 热度 | 核心做法 | 本项目借鉴什么 | 为什么不直接整套引入 |
|---|---|---|---|---|
| **SaschaWillems/Vulkan**（`examples/gltfskinning`）<br>https://github.com/SaschaWillems/Vulkan | MIT，约 12.3k star | 从 glTF 读取 `skins` / `inverseBindMatrices` 与动画通道；CPU 每帧更新每个 skin 的 `jointMatrices` 到 **SSBO**；顶点着色器读 `JOINTS_0/WEIGHTS_0` 混合矩阵后再乘模型矩阵。关节矩阵公式为 `inverse(meshNodeGlobal) * jointGlobal * IBM`（见其 `updateJoints`） | 标准 glTF 蒙皮数据流、IBM 与关节全局矩阵的配对关系、SSBO 存关节调色板的工程参数 | 示例自带独立管线与每 skin 一个描述符集；TSP 有 10+ 条共用顶点的图形管线和 4 处共享描述符集写入点，照搬会大面积改动渲染器。留作 P4 GPU 顶点蒙皮备选参考 |
| **KhronosGroup/glTF** 规范 + **glTF-Tutorials**（Skins 教程）<br>https://github.com/KhronosGroup/glTF<br>https://github.khronos.org/glTF-Tutorials/gltfTutorial/gltfTutorial_020_Skins.html | Khronos 官方规范/教程 | 规定 LBS 权重合成公式；`joints` 数组定义局部关节序号到 glTF 节点索引的映射；`inverseBindMatrices` 缺省为恒等；**蒙皮 primitive 不使用其挂载节点的全局变换** | 蒙皮矩阵合成与层级根变换的唯一权威定义；用 Khronos `glTF-Validator` 验证导出的角色 glTF（只作外部校验工具，不入库运行时） | 规范本身不是代码库；按规范实现即可 |
| **Khronos Vulkan 教程：Skeletal Compute Skinning / Vulkan-Tutorial**<br>https://docs.vulkan.org/tutorial/latest/Advanced_glTF/Skeletal_Compute_Skinning/<br>https://github.com/KhronosGroup/Vulkan-Tutorial | 教程 CC BY-SA 4.0（只参考算法，不复制代码/文字） | 用 Compute shader 把蒙皮结果预写到顶点缓冲，再做一次 compute→vertex input 内存屏障，后续图形 pass 按普通静态网格绘制；讲解 IBM 绑定矩阵空间关系 | **P4 升级路径的首选形态**：保留“所有 pass 读同一变形网格”的优点，同时把 CPU 逐顶点工作卸到 GPU | Compute 管线和 barrier 增加首期复杂度，P1 不需要；留作扩容方案 |
| **guillaumeblanc/ozz-animation**<br>https://github.com/guillaumeblanc/ozz-animation | MIT（`LICENSE.md` 核实），约 3.6k star | 工业级运行时骨骼动画库：SoA 采样输出、关键帧插值/最短路径四元数插值、线性/加法混合、权重归一化、crossfade、时间 wrap、动画事件与两骨骼 IK | **纯运行时设计范式**：采样层（曲线求值）→ 局部姿态层（local TRS）→ 层级合成层（world/local pose）→ 混合层（crossfade 权重与阶段分离），以及循环播放首尾处理、根位移提取接口 | C++ 原生库，引入 native DLL 跨平台构建、`ozz` 自有二进制格式和 `gltf2ozz` 离线转换链，与项目“glTF + Blender 直接导出 + 纯托管渲染”的现状不符；借鉴架构，不引 native 依赖 |
| **vpenades/SharpGLTF**（含 `MonoScene` 示例）<br>https://github.com/vpenades/SharpGLTF<br>https://github.com/vpenades/MonoScene | MIT，约 610 star | 纯 C# glTF 读写与 Toolkit 场景/动画构建；支持骨骼动画播放（SkinnedEffect / PBR 效果骨骼数上限 72/128）；`Core` 有曲线解码插值与模型求值工具 | 纯 C# 侧节点局部 TRS 分解（节点同时带 `matrix` 与动画通道时的基姿态处理）、曲线插值测试用例设计 | 再引入一套完整 glTF 对象模型会把 `System.Numerics` 与 `Brutal.Numerics` 两种矩阵/四元数类型混在一起，还要适配既有 `Brutal.GltfApi` 的贴图槽逻辑；没有必要 |
| **stride3d/stride**（`AnimationClip` / `AnimationProcessor` / Procedural animation）<br>https://github.com/stride3d/stride<br>https://github.com/stride3d/stride-docs/blob/master/en/manual/animation/procedural-animation.md | MIT，约 8.0k star | 曲线插值（constant/linear/cubic）绑定到可动画属性（Transform 平移旋转缩放、骨骼、灯光强度等）；运行时脚本可直接驱动属性曲线；新版也采用 Compute 蒙皮与动画重定向 | **代码驱动平移/旋转轨道的数据形态**：把“对象 TRS 曲线”和“骨骼 TRS 轨道”统一看成目标属性上的时间曲线，支持 constant/linear 两种核心插值起步，再加 ease 曲线 | 完整引擎资产编译与 ECS 组件耦合太重；只借鉴“属性轨道抽象” |
| **godotengine/godot**（`AnimationMixer` / `AnimationTree` 文档）<br>https://github.com/godotengine/godot<br>https://github.com/godotengine/godot-docs/blob/master/tutorials/animation/animation_tree.rst | MIT，约 123k star | 轨道缓存与基姿态重置：当前片段没覆盖的轨道回落到 rest 姿态；状态机 crossfade 带 `xfade_time`；循环片段间可同步归一化相位（`Sync Mode`） | 未覆盖轨道回落 rest 姿态（避免两个动作切换时肢体停留在上一动作姿势）；Walk↔Run 循环相位同步的可选策略 | 节点式 AnimationTree 编辑器生态超出本项目当前需求；P1 只做线性 crossfade 播放列表即可 |

### 渲染蒙皮三种路线对比与选型

| 路线 | 渲染器改动量 | 每帧数据流与 CPU 开销（单 LOD0 角色：47,317 顶点） | 多 pass 一致性 | 结论 |
|---|---|---|---|---|
| **A. 顶点着色器 + 关节矩阵 SSBO（Sascha 式）** | **大**：新增带 `JOINTS_0/WEIGHTS_0` 的顶点格式（约 104 B），改 `_setLayout`（如 binding 25 SSBO）与全部 4 处描述符写入，补 `opaque/noCull/blend/shadow/pointShadow` 等十余个蒙皮变体管线与 GLSL 重编译 | 只上传 17×64 B 关节矩阵（极小）；GPU 每 pass 重复算蒙皮 | 必须逐个 pass 配蒙皮管线，漏配即穿帮 | 性能最好，但不符合当前阶段“最小侵入先跑通”的原则；留作远期备选 |
| **B. Compute 预蒙皮写入顶点缓冲** | 中：新增 compute 管线与自有描述符集（不动 `_setLayout`），写顶点缓冲并加一次内存屏障 | GPU 每实例算一次蒙皮；CPU 零逐顶点循环 | 很好，所有 pass 读同一变形结果 | **P4 扩容首选升级路线**，接口与 CPU 预蒙皮一致 |
| **C. CPU LBS 预蒙皮写入持久映射动态顶点缓冲（推荐 P1/P2）** | **极小**：只加动态网格分配与 fence 后 flush 两个方法；0 改动 shader、push constant、描述符布局、现有 pass | 输出约 `47,317 × 72 B ≈ 3.41 MB`（实际显存写入按不重叠 primitive 求和，约 3.4 MB/帧；30 fps 约 102 MB/s，PCIe 映射内存完全可承受）；CPU 侧 17 个关节矩阵乘法可忽略，顶点变形预计约 0.5–1.5 ms（Release，纯 4 权重展开循环 + 刚性顶点快速路径） | **天然最好**（阴影、玻璃面罩、镜面/探针反射全一致） | **第一阶段首选**，风险最低、可纯 CPU 无窗口单元测试 |

CPU 预蒙皮的内存与带宽量级核算（写入计划作为预算基线，P2 实测校准）：

- 单角色 3 级 LOD 的持久动态顶点缓冲合计约 `(47317 + 25179 + 13379) × 72 B ≈ 5.9 MiB`；索引缓冲每实例只上传一次（各级合计约 0.56 MB）。若一屏同时出现 N 个角色实例，总显存/映射内存占用约 `6.5 MiB × N`，32 个实例约 208 MiB，完全可控。
- 每帧只对**当前选中的那一级 LOD** 做 CPU 变形和上传：远处角色切到 LOD1/LOD2 后，CPU 变形量与上传带宽同时下降约 47% / 72%，正好与已有的 LOD 策略联动。

---

## 3. 总体架构与模块分层

### 3.1 分层原则

- **`TSP.Core` 保持零改动**：核心模拟层仍只管刚体、轨道与纯状态，不引用 Vulkan、glTF 或 `Brutal.Numerics` 动画类型。未来若要把门开度、角色位置作为模拟状态，只在 Core 里存纯数值参数，由 Viewer 适配层传给动画播放器。
- **动画核心放在 `src/TSP.Render/Animation/`（命名空间 `TSP.Render.Animation`）**：
  - 只使用 `System` 与 `Brutal.Numerics`（`float3`、`floatQuat`、`float4x4`），**禁止**在目录内引用 `VulkanRenderer`、`Vk*`、交换链或窗口类型。
  - 与 `PartLodPolicy.cs` 放在 `TSP.Render` 内同层，可以直接被 `GltfImporter`、`RenderExtract` 使用，并直接在 `tests/TSP.Render.Smoke`（无窗口、无 GPU 的 `Check(...)` 框架）里做单元测试，不需要新建 csproj/slnx 条目。
  - 若未来 Core 或非渲染工具也要调用动画，再把它平移成独立 `src/TSP.Animation` 程序集（本计划目录约束使这一步只是移动文件）。

### 3.2 数据流总览

```text
[Blender 骨骼/动作/LOD 制作与导出]  (改模与骨骼权重经 Blender MCP；导出用非破坏参数脚本)
            │
            ▼
data/characters/turman/  (<stem>.gltf + _lod1 + _lod2 + 共享外部 PNG)
            │  打包 zip 发布到 GitHub Release (tag characters-v1，发布前需确认)
            ▼
scripts/fetch-characters.cmd ──► tools/TSP.Assets (--manifest data/characters/manifest.json)
            │  下载并逐文件 SHA-256 校验
            ▼
CharacterModelCatalog (src/TSP.Viewer)
   ├─ 构造 VulkanRenderer 之前：用 GltfImporter.LoadShared 把贴图并入全局 textureSources (上限 128)
   ├─ GltfImporter 解析节点树、skins、animations → GltfContent.Rig
   └─ 产出 CharacterModelAsset：SkeletonHierarchy + Clips + 各级 LOD 静态蒙皮模板
            │
            ▼ (运行时每帧，Viewer/RenderExtract)
CharacterVisualSystem.Update(dtReal, cameraPos)
   ├─ AnimationPlayer 推进当前动作/crossfade/补间轨道 → 节点局部 TRS
   ├─ 根位移模式处理（原地锁定 XZ 或根运动）→ 拓扑序求 global[node]（行向量 local*parent）
   ├─ LinearBlendSkinning：palette[j] = IBM[j] * global[jointNode[j]]（资产局部空间）
   ├─ 选中 LOD → CPU LBS 变形到复用的 MeshVertex[] 缓冲 → renderer.UpdateDynamicMesh(...)
   └─ 往场景对象列表追加 N 个 SceneObject（每 primitive 一个，Model=角色世界/相机相对矩阵）
            │
            ▼
VulkanRenderer.DrawFrame
   ├─ WaitForFence 后：先 FlushDynamicMeshUploads() 覆写 VMA 映射顶点并 FlushAllocation
   └─ 现有主 pass / 阴影 / 透明 / 镜面 / 探针 / 反射全部按普通网格句柄绘制
```

---

## 4. 数学与坐标约定（必须按此实现并写测试）

### 4.1 行向量约定与拓扑求值顺序

- `float4x4` 内部行向量存于 `X/Y/Z/W` 四个 `float4` 字段中，平移在第 4 行 `m.W.X/Y/Z`。局部矩阵：
  `local = S * R * T`，即 `float4x4.CreateScale(scale) * float4x4.CreateFromQuaternion(rotation) * float4x4.CreateTranslation(translation)`（缩放先作用、再旋转、最后平移，与 `GltfImporter.NodeTransform` 完全一致）；若节点带显式非单位 `node.Matrix` 则直接沿用该矩阵。建议把这套规则抽成 `internal static float4x4 NodeLocalMatrix(...)` 供导入器和测试共用。
- 行向量层级组合：`global[node] = local[node] * global[parent[node]]`（与 `GltfImporter` 中 `world = local * parent` 一致）。
- **父索引与拓扑序**：导入时为每个节点建立 `int Parent`（根为 `-1`），DFS/拓扑排序生成 `int[] TopologicalOrder`（保证父节点下标先于子节点出现在遍历序列中，与 `nodes` 原始索引解耦）。每帧先按节点号写入局部 `Translation/Rotation/Scale`，再按 `TopologicalOrder` 顺序计算 `global`。
- **节点基础 TRS 提取**：若 `Node` 有 TRS 字段（Blender 导出默认就是 TRS），直接读 `Translation/Rotation/Scale`；若节点只有 `Matrix`，用已核实的签名 `float4x4.Decompose(m, out scale, out rotation, out translation)` 分解（注意 out 参数顺序是 scale、rotation、translation）。这样即使某节点没在某条轨道里做动画，其它分量也回落到正确的 rest TRS。
- **四元数**：`floatQuat` 字段为 `X/Y/Z/W`，与 glTF `rotation: [x, y, z, w]` 顺序一致，直接 `new floatQuat(x, y, z, w)` 后归一化。插值用 `floatQuat.Slerp(a, b, t)`：已核实其源码对 `cosOmega < 0` 会翻转符号走最短路径（`floatQuat.math.gen.cs:148-154`）。导入时把每条 rotation 轨道的相邻关键帧也检查一遍负点积方向（相邻帧若 `dot<0` 则取反当前帧所有分量），避免相邻帧符号跳变。

### 4.2 IBM 矩阵读取与关节调色板公式（极易出错处）

glTF 规范规定（`Specification.adoc` Skinned Mesh Primitives）：

- 蒙皮网格顶点在模型绑定空间中的合成变换为：
  列向量约定下 `v_out = (Σ_i w_i · M_{J_i} · B_i) · v_in`，其中 `M_{J_i}` 是关节节点相对 glTF 场景根的全局变换，`B_i` 是该关节的 `inverseBindMatrix`。
- **蒙皮 primitive 不乘挂载它的 mesh 节点全局变换**（规范原文要求忽略实例化网格节点的全局变换）。

转换到本项目行向量约定（对矩阵和向量同时转置，乘法顺序反转）：

1. **读取 IBM**：glTF 的 16 个 float 按列主序排列（下标 0..3 是第 1 列，下标 12..14 是平移）。`new float4x4(ReadOnlySpan<float>)` 构造函数按**行顺序**把 16 个 float 填进 `X,Y,Z,W`（已核实 `float4x4.gen.cs:68`），恰好把列主序数组变成了它的转置，也就是行向量下正确的矩阵，且平移落在 `m.W.X/Y/Z`。**因此直接把 16 个 float 顺序传进 `new float4x4(span)` 即可，绝不能再手动 transpose。**
2. **关节调色板（相对 glTF 场景根、以资产单位为尺度）**：

   ```text
   palette[j] = IBM_row[j] * GlobalNode_row[jointNodeIndex[j]]
   ```

   即对列向量公式 `M_j · B_i` 左右转置得到的 `B_row · M_row`。
3. **CPU LBS 逐顶点变形**（仍在资产局部空间，单位是导出时的原单位）：

   ```text
   p_skinned = Σ_{k=0..3, w_k > 0}  w_k · TransformPointAffine(p_rest, palette[jointIndex_k])
   n_lbs     = Σ_{k=0..3, w_k > 0}  w_k · TransformDirection(n_rest, palette[jointIndex_k])   → 最后 Normalize
   t_lbs.xyz = Σ_{k=0..3, w_k>0}   w_k · TransformDirection(t_rest, palette[jointIndex_k])   → 保留 t.w，并对 n_lbs 正交化
   ```

   `TransformPointAffine` 的内联展开（行向量）：设 `m.X/m.Y/m.Z/m.W` 为四行：

   ```csharp
   // x' = p.X*m.X.X + p.Y*m.Y.X + p.Z*m.Z.X + m.W.X（y/z 同理）
   ```

   若四个权重之和 `< 1e-6`（异常脏数据），退化为原位置（并在导入期统计告警）。
4. **场景中的最终模型矩阵**：变形后顶点交给原有管线，由 `SceneObject.Model` 完成从资产局部空间到渲染空间的变换：
   - `SceneObject.Model = LocalPlacement * CharacterToRenderWorld`（均匀缩放 `s` 放进 `LocalPlacement` 或最外层角色根矩阵，**只放一次**）。
   - **禁止双重缩放**：CPU 蒙皮输出顶点是资产单位（约 60 m 高），`Model` 矩阵带均匀缩放 `s = TargetHeight / 59.643`；绝不能在 CPU 蒙皮时把顶点乘一遍 `s`、又在 `Model` 里乘一遍 `s`。
   - 地形/星球的表面放置位置与载具偏移先用 `double3` 算好相对相机/焦点的偏移（floating origin 规则），再转成 `float3` 填进 `Model` 第 4 行，严禁把百万米级世界坐标直接放进 float 矩阵再叠骨骼局部位移。
   - **关于规范中 mesh 节点变换被忽略的落地核查**：本次实测 `turman` 的 `mesh_0` 节点 `rotation/scale` 为缺省（单位变换），因此直接满足。为防未来某个导出模型带非单位 `mesh_0` 变换，导入器在 `node` 为 skinned 时对比其 `local` 与 Identity：若非单位变换则按规范忽略并写一条警告日志，同时用 §9 的“绑定姿态恒等测试”守住正确性。
   - 非均匀或负缩放骨骼限制：v1 默认约束角色骨骼缩放接近 1（只含平移/旋转）。导入时若发现关节 rest scale 偏离 `[1,1,1]` 超过 1%，仅打警告（均匀缩放仍正常；非均匀缩放引起剪切变形时 LBS 法线仍按线性矩阵近似）。负行列式缩放不支持，明确抛错。

### 4.3 导入器 Accessor 规则清单

| 数据 | glTF 允许类型 | 本计划处理 |
|---|---|---|
| `JOINTS_0` | `VEC4` + `UNSIGNED_BYTE (5121)` / `UNSIGNED_SHORT (5123)`，无归一化标志 | 新增 `ReadJointIndices`：兼容交错 `byteStride` 与 `byteOffset`，返回每顶点 4 个 `ushort/byte`，校验每个 `< skin.joints.Length`；遇到浮点或其他类型抛明确异常 |
| `WEIGHTS_0` | `VEC4` + `FLOAT` / 归一化 `UNSIGNED_BYTE` / 归一化 `UNSIGNED_SHORT` | 复用 `ReadFloats(..., 4)`（已处理 UByte/UShort 归一化与 `byteStride`），导入时逐顶点把 4 个权重归一到总和 1（总和 0 抛错并给出顶点号） |
| `inverseBindMatrices` | `MAT4` + `FLOAT`，可缺省 | `ReadFloats` 增加 `Mat4 => 16`；缓冲视图 `byteStride` 兼容读取（规范要求不设 stride，但有些导出器会设，顺手支持不吃亏）；缺省时全部填 `float4x4.Identity` |
| 动画 `input`（时间） | `SCALAR` + `FLOAT` | `ReadFloats(..., 1)`；校验严格非递减（重复时间去重合并或拒绝） |
| 动画 `output`（TRS 值） | `VEC3`（T/S）或 `VEC4`（R）+ `FLOAT` | `ReadFloats`；`STEP`/`LINEAR` 要求输出数 `= 输入数`；**`CUBICSPLINE` 输出数是输入数的 3 倍**（inTangent, value, outTangent），若直接按普通 VEC3 读会整段错位——v1 明确抛 `NotSupportedException` 并提示导出为 LINEAR（Blender 默认导出即 LINEAR/STEP，已满足） |

### 4.4 动画采样规则

- 对每个通道预先计算/排序 `float[] InputTimes`，采样时在数组内二分查找（`Array.BinarySearch`）区间 `[i, i+1]`，同时缓存每通道上一次命中的区间下标 `cursor`，顺序播放时先试 `InputTimes[cursor] <= t <= InputTimes[cursor+1]`，命中即 O(1)，随机拖动进度条时回退二分 O(log n)。**不要假设固定 1/24 s 间隔**（导出器开了 `optimize_animation_size` 会删重复关键帧）。
- 时间超出首末键：夹紧到首键或末键（区间外的 `t` 取端点值，保证不会 NaN）。
- `STEP`：取左端点关键帧值（`t` 恰好等于最后一帧时间时取最后一帧）。
- `LINEAR`：`Translation/Scale` 用线性插值；`Rotation` 用 `floatQuat.Slerp(a, b, u)`。
- 时长：`Duration = max(all samplers maxInputTime)`。Loop 模式下用 `t - floor(t / Duration) * Duration` 处理正余量（避免负数取模得负时间；静止片段 `Duration <= 1e-6` 时固定采样 `t=0`）。非 Loop 模式夹紧到 `[0, Duration]` 并触发 `Completed` 回调/标记。

---

## 5. 基础平移与旋转动画设计

用户要求的“平移、旋转基本动画”拆成两个互补入口，共用同一个播放与混合底座。

### 5.1 入口 A：代码驱动的通用变换轨道（面向任意对象 / 部件 / 角色实例根）

适合没有美术关键帧资产、由玩法参数直接驱动的场景（舱门打开、平台升降、太阳能板展开旋转、雷达扫描摆动、道具悬浮旋转，或角色整体局部偏移）。

数据结构（纯 C#，位于 `Animation/TransformTracks.cs`）：

```csharp
public enum AnimationLoopMode { Once, Loop, PingPong }
public enum EasingKind { Linear, EaseInOutSine, EaseInOutCubic, SmoothStep, BackOut }

public readonly record struct KeyframeVector(float Time, float3 Value);
public readonly record struct KeyframeAngleAxis(float Time, float3 AxisRadiansEulerOrAngle); // 内部统一转四元数
```

更简洁、可测试的最小公共 API 建议如下（不必过早引入复杂类型层次）：

```csharp
public sealed class TransformTrack
{
    public string Name { get; }
    public float Duration { get; init; }               // 秒，必须 > 0
    public AnimationLoopMode Loop { get; init; }       // Once / Loop / PingPong（PingPong 周期 = 2*Duration）
    public KeyframeVector[]? PositionKeys { get; init; }   // 可选；null 表示不动位置
    public KeyframeVectorRotation[]? RotationKeys { get; init; } // 存局部旋转四元数关键帧
    public EasingKind Easing { get; init; }            // 默认 Linear；在两关键帧间做 smooth 映射

    public void Sample(float timeSeconds, out float3 translation, out floatQuat rotation);
}
```

- 作用目标支持两种：
  1. **场景节点索引**（glTF 节点 / 骨骼节点）：在节点局部姿态上叠加或覆盖 `Translation` / `Rotation`。例如给 `SolarPanel_Hinge` 节点加一条旋转轨道，直接让模型里的部件转起来。
  2. **独立对象变换句柄**：Viewer 侧一个普通 `SceneObject`（如自定义小道具或炮塔子部件）的局部偏移 `LocalOffset` / `LocalRotation`。组合顺序固定为“**局部轨道变换先作用于对象，再进入父级放置矩阵**”（行向量：先绕对象局部轴旋转、再叠加局部位移、最后进入父级放置，`M_final = R_track * T_track * M_base`），防止绕自身轴旋转时把全局位移方向也带偏。
- **加法叠加 vs 绝对替换**：明确区分 `Override`（直接设置局部 TRS，适合舱门角度）与 `AdditiveOffset`（在原有 rest 旋转上右乘增量四元数、平移上加偏移，适合呼吸晃动、鼠标瞄准微调），避免默认叠加导致 rest 偏移重复累加。

### 5.2 入口 B：glTF 节点 TRS 动画轨道

- `GltfImporter` 把 `animations[]` 解析为 `AnimationClip`：`Name`、`Duration`、`Channels[]`。
- 每条 `AnimationChannel` 记录 `TargetNode`（glTF 节点下标）、`TargetPath`（`Translation` / `Rotation` / `Scale`）、`Interpolation`（`Step` / `Linear`）、`InputTimes`、`OutputValues`（平铺 float 数组）。
- 采样时未在某 clip 中被任何通道命中的节点，从 `RestPose` 取局部 TRS（借鉴 Godot `TrackCache` 的 rest 回落规则）。**这条规则保证从 Walk 切到一个只动画手臂的挥手指令时，腿部不会卡在上一个动作的最后一帧。**
- 目标节点匹配使用**节点名映射到 index 的字典**（大小写精确匹配、找不到返回 -1 不抛），便于代码里直接 `Play("Walk")` 或 `AddBoneOffset("head", ...)`。重名节点在导入时记录警告并保留第一个，或直接拒绝（建议遇到重名直接抛异常，Blender 的骨骼名本身唯一）。

### 5.3 播放控制、交叉淡入淡出与时间源

`AnimationPlayer`（每个角色/可动画实例一个实例，持有自己的 `NodePose` 缓冲区与播放状态）：

- `Play(string clipName, float crossfadeSeconds = 0.2f, float speed = 1f, bool? loop = null)`
  - 内部保留 `Previous`（旧 clip 及其旧局部时间）和 `Current`（新 clip）两个播放头。
  - 在 `crossfadeSeconds` 内，`w` 从 0 线性升到 1（外部曲线可做 SmoothStep）；对两路采样结果做逐节点混合：
    - `T = lerp(T_prev, T_curr, w)`
    - `R = Slerp(R_prev, R_curr, w)`（自动最短路径）
    - `S = lerp(S_prev, S_curr, w)`
  - crossfade 结束后清空 `Previous`，释放引用（引用用预分配对象复用，不在帧循环里 new 数组——局部姿态缓冲区按节点数一次性分配并长期持有）。
  - 可选开关 `SyncNormalizedPhase`（默认关；Walk↔Run 这类步态切换可开启，把旧播放头的归一化相位映射到新播放头，避免双脚逆步相位打架——参考 Godot AnimationTree 的 Sync Mode）。
- **根位移 / 原地播放策略 `RootMotionPolicy`**：
  - `InPlace`（**默认**）：保留配置根节点（默认名 `"root"`，找不到则尝试 `"hips"`）局部平移的 Y（竖直起伏/呼吸），把局部 X/Z 锁定为 rest 值（即 取该节点相对 rest 平移的局部偏移 `d = T(t) - T_rest`，将 `d` 经父节点全局旋转变换到模型空间后去掉水平分量（只保留竖直起伏），再变换回局部坐标加回 `T_rest`。这样不依赖根骨骼局部轴朝向即可消除横向滑步、只保留起伏，角色位置完全由外部移动代码控制。
  - `RootMotion`：不锁 X/Z，另外暴露 `RootDeltaThisFrame`（本帧根位移差值），供以后接角色控制器位移使用；当前 P1/P2 只实现接口占位和测试。
- **时间源与防跳变**：
  - 动画推进使用**真实帧时间 `dtReal`**（受 `timeScale` 与 `speed` 控制），不受星体物理倍率（time warp）直接放大——避免 1000× 加速时角色手臂扇成残影。需要快进预览时再手动给 `speed`。
  - `dt` 负值视为 0，超过 `0.1 s` 的卡顿（窗口拖动、切后台、swapchain 重建）夹紧到 `0.1 s`，防止“切回来角色瞬移、动画相位突跳”。

---

## 6. 渲染与蒙皮对接细节（CPU 预蒙皮路线）

### 6.1 数据模型与 `GltfContent` 扩展

现有 `GltfContent` 是 `record`-风格的主构造类（`MeshData[] meshes, Scene[] objects, TextureSource[] textures`）：

- 给它加**带默认值的可选第四参数** `RiggedAsset? Rig = null`（保留现有三参构造全部源码兼容）：
  - `RiggedAsset` 内含：`NodeHierarchy Hierarchy`、`AnimationClip[] Clips`、`Dictionary<string,int> ClipIndexByName`、`SkinData[] Skins`、`SkinnedPrimitive[] Primitives`。
  - `SkinData` 包含：`int[] JointNodeIndices`（指向 `Hierarchy` 的全局节点下标）、`string[] JointNames`、`float4x4[] InverseBindMatrices`。
  - `SkinnedPrimitive` 包含：`int MeshIndex`（索引 `GltfContent.Meshes`）、`Material Material`、`int SkinIndex`、`int MeshNodeIndex`、`SkinnedWeights Weights`（该 primitive 每个顶点的 4 个关节序号和 4 个权重，与 `MeshData.Vertices` 一一对应）。
- **防双画关键规则**：带 `skin` 的 primitive **不再放进 `GltfContent.Objects`**（`Objects` 只保留非蒙皮的静态刚体节点 primitive，它们照常享受节点 TRS 动画！）。这样调用方不会把未变形的绑定姿态网格画在动画角色身上、也不会画两遍。
- **非蒙皮节点动画与蒙皮同场景共存**：`RiggedAsset` 同时记录 `StaticPrimitive` 的节点索引映射（或扩展 `SceneObject` 的放置更新表 `StaticPrimitiveBinding { SceneObject Template; int TargetNodeIndex; }`）。对于挂靠在非关节节点上的普通网格（如角色手里拎的工具），每帧只需把它的 `SceneObject.Model` 更新为 `NodeTransform * CharacterPlacement`——CPU 开销仅几行矩阵乘法。`StaticPrimitive` 放进 `RiggedAsset.StaticPrimitives`，不要放进固定不变的模板 `Objects`，避免每帧覆盖模板状态。

### 6.2 渲染器动态网格资源 API（`VulkanRenderer.Resources.cs`）

扩展内部 `GpuMesh`（`VulkanRenderer.Resources.cs:1640`），增加可选的动态字段（静态网格默认 false/null，不影响现有逻辑）：

- `nint VertexMappedPointer`（分配时的 `PMappedData`）、`MeshVertex[]? DynamicStaging`（与顶点数等长的托管数组）、`int VertexCapacity`、`bool DynamicDirty`。

公开 API：

```csharp
/// <summary>创建持久顶点/索引缓冲的动态网格（索引固定，顶点每帧原位更新，绝不重建 VMA 分配）。</summary>
public int AddDynamicMesh(MeshData template);

/// <summary>提交本帧变形后的顶点数据；长度必须与 AddDynamicMesh 时一致。只写 CPU 暂存数组并置脏标记，不碰 GPU 同步原语。</summary>
public void UpdateDynamicMesh(int handle, ReadOnlySpan<MeshVertex> vertices);

private void UploadDirtyDynamicMeshes() // 在 DrawFrame 的 WaitForFence 之后、FlushPendingMeshFree() 之后或旁边调用
{
    // 对每个 dirty 槽：staging.AsSpan().CopyTo(new Span<MeshVertex>((void*)mapped, capacity));
    // _allocator.FlushAllocation(vertexAllocation, ByteOffset.Zero, byteSize); dirty = false;
}
```

同步与生命周期保证：

- 写入时机：`DrawFrame` 在 `VulkanRenderer.cs:3446` 的 `_device.WaitForFence(_frameFence, -1)` 与 `_frameInFlight` 检查通过后才调用 `UploadDirtyDynamicMeshes()`。这保证上一帧（包括 mirror/probe、shadow 等所有 pass）已经提交执行完毕，覆写映射内存不存在 CPU/GPU 竞争。
- 项目只有 **1 帧在飞**（`_frameInFlight` + 单帧 fence），因此每个动态网格只需一份顶点缓冲和一份 CPU 暂存数组，不需要做多缓冲环形队列。若未来改成多帧在飞，再扩成 `MaxFramesInFlight` 份缓冲。
- 每帧调用 `UpdateDynamicMesh` 的频率低（每角色每级 LOD 只有 4 个 primitive），`ReadOnlySpan` 参数校验长度相等（`ArgumentException.ThrowIf...` 或返回 `InvalidOperationException` 带 handle 信息），开发期早暴露“LOD 切了但句柄配错模板”的错误。
- 释放：复用现有 `RemoveMesh(handle)` 走 `_pendingMeshFree` 延迟到帧边界释放；`GpuMesh` 新增的托管 `DynamicStaging` 引用随 `_meshes` 条目移除由 GC 正常回收，无额外 native 资源泄漏；`Dispose` 原本就遍历 `_meshes` 释放全部缓冲，同样覆盖动态网格。
- 材质与 pass 分类：动态网格只是顶点缓冲内容变了，`Material`（含 `AlphaMode`、`DoubleSided`、纹理、PBR 参数）仍用 `GltfImporter.LoadMaterials` 的结果，所以透明面罩玻璃、背面剔除、阴影投射等分类沿用原逻辑，无需特判。

### 6.3 蒙皮与 LOD 的关节映射（名字映射兜底）

Blender 导出时不同 LOD 的 skin `joints` 数组通常一致（实测 LOD0/1/2 都是 17 个关节且顺序一致），但不能依赖它永远成立：高比例 Decimate 可能让某根细小骨骼失去全部带权重顶点，导出器便会精简该 LOD 的 joints 数组。

- 共享骨架只建一份（来自 LOD0 的 `RiggedAsset.Hierarchy` 与 `AnimationClip[]`）。
- 每个 LOD 导入后，对各自的 `skin.JointNodeIndices` 取出**节点名字**，到 LOD0 共享骨架的 `jointName -> paletteIndex` 字典中查出映射表 `int[] lodJointToSharedJoint`。
- 每帧只算一次共享关节矩阵表 `sharedPalette[17]`，给当前 LOD 的 skin 生成该 LOD 顺序的调色板视图（或变形时通过 `palette[lodJointToSharedJoint[j]]` 索引）。查找只在建表时做一次字符串字典查找，每帧零字符串操作。
- `mesh_0` 的各 primitive 共享同一个 skin；顶点属性里的 `JOINTS_0` 数值是相对 `skin.Joints` 下标的，因此按 primitive 关联的 `SkinData` 建映射即可，无需改动原始权重数据。

---

## 7. 角色 LOD、导出、分发与加载规范

### 7.1 Blender 导出规范（符合用户建模硬性规范）

- 骨骼调整、蒙皮权重修整、需要落盘的 `.blend` 修改：**一律在运行中的本机 Blender 里通过 Blender MCP（`bpy`/`bmesh`）完成**，不在纯 Python 脚本里凭空拼几何体或覆盖主 `.blend`。
- 批量导出与 Decimate LOD：用非破坏性修改器做临时评估（脚本只在导出进程/内存中临时加 `DECIMATE` 修改器、导出完立即 `modifiers.remove`，**绝不 `bpy.ops.wm.save_as_mainfile` 覆盖 `turman.blend`**）。若需固化为正式 LOD 资产或改主文件，通过 Blender MCP 操作执行。
- 源文件主场景只选 `mesh_0` 和 `Turman_Rig`，排除多余调试物。
- 输出目录与命名（严格对齐 `PartModelCatalog` 的 LOD 查找规则）：

  ```text
  data/characters/turman/
    turman.gltf          # LOD0 entry，含 skin + 全部 animations
    turman.bin
    turman_lod1.gltf     # LOD1，含 skin，不含重复 animations（导出不带动画文件以缩小体积与加载时间）
    turman_lod1.bin
    turman_lod2.gltf     # LOD2，同上
    turman_lod2.bin
    Turman_Body_BaseColor.png       # 外部贴图，三个 gltf 的 images[].uri 必须指向完全相同的相对文件名
    Turman_Body_Normal.png
    Turman_Helmet_BaseColor.png
    Turman_Helmet_Normal.png
  ```

  （贴图具体文件名以 Blender 导出器写出的 `images[].uri` 为准，只要三个文件引用同一目录下的同一文件名，`LoadShared` 就能自动命中同一张贴图。）

- 精确导出参数（已在 Blender 5.3 实测可用）：

  | 参数 | LOD0 | LOD1 / LOD2 |
  |---|---|---|
  | `export_format` | `'GLTF_SEPARATE'` | `'GLTF_SEPARATE'` |
  | `use_selection` | `True`（选中 `mesh_0` 与 `Turman_Rig`） | 同左 |
  | `export_yup` | `True` | `True` |
  | `export_skins` | `True` | `True` |
  | `export_apply` | `True`（排除 Armature，应用其它静态修改器） | `True` |
  | `export_materials` | `'EXPORT'` | `'EXPORT'` |
  | `export_animations` | `True` | **`False`**（避免三个 gltf 各带一份动作和采样 `.bin`） |
  | `export_animation_mode` | `'ACTIONS'` | 忽略 |
  | `export_frame_range` | `False`（不被 scene 帧范围截断其它长度动作） | 忽略 |
  | `export_force_sampling` | `True` | 忽略 |
  | `export_anim_slide_to_zero` | `True`（消除首帧时间偏移） | 忽略 |
  | `export_optimize_animation_size` | `True`（默认） | 忽略 |
  | Decimate 修改器（导出前临时加在 `mesh_0` 上，Armature 之后） | 不加 | `decimate_type='COLLAPSE'`, `use_collapse_triangulate=True`，ratio：`0.45`（LOD1）/ `0.20`（LOD2） |

- 导出脚本自检断言（失败直接非零退出，绝不产出半成品）：
  1. 三个 `.gltf` 都存在且各自引用 `.bin`、4 张外部 PNG URI 完全一致（无绝对盘符路径）。
  2. LOD1/2 的 `skins.length >= 1`，且 `skins[0].joints` 指向的节点名字是 LOD0 关节名字集合的子集（不要求下标相同）。
  3. LOD1/LOD2 三角面单调递减且包络一致：计算顶点位置 AABB，与 LOD0 对比最大偏差 < 包络尺寸的 3%（细触角类极小组件允许低模退化，但主体包络不得缩水/放大超过容差，遵循用户 LOD 规范中的“保持包络”要求）。
  4. LOD0 `animations` 的名称列表与 `bpy.data.actions` 期望的角色动作集合一致（至少包含 `"Walk"`），每段 `Duration > 0.05 s`。
  5. 跑 `KhronosGroup/glTF-Validator`（本地工具如已安装则跑，不强制下载到仓库）确认无 error 级问题。

### 7.2 LOD 切换策略

- 复用 `PartLodPolicy` 的滞回思想，给 `PartLodPolicy` 增加一个带参数的重载：
  `Select(int currentLevel, float distance, int availableLevels, float lod1Distance, float lod2Distance, float hysteresis)`；原三参签名直接转发 `36f / 120f / 0.12f`，不改变火箭零件既有行为。
- 角色默认阈值：`Lod1Distance = 15f`、`Lod2Distance = 45f`、`Hysteresis = 0.12f`（15 m 外换成约一半面的 LOD1，45 m 外换成 20% 面的 LOD2）。距离以角色 pelvis/包围盒中心（世界位置）到相机的距离计算；切 LOD 不重置动画播放头，姿态保持连续（因为 joint palette 只按共享骨架算一份）。

### 7.3 贴图预注册（`VulkanRenderer.MaxTextures = 128` 约束）

- 当前 AGENTS 记录纹理表已用约 98/128 槽（零件、地形、VAB 室内与航天中心等共享）。`turman` 占用 4 个槽（若其贴图不与现有贴图重名），完全装得下，但必须提前规划：
- `CharacterModelCatalog.Load(manifestPath, repositoryRoot, List<TextureSource> textureSources, Dictionary<string,int>? sharedSlotsByImageKey = null)` 参照 `PartModelCatalog.Load`（`PartModelCatalog.cs:31-115`）实现：
  - 用 `GltfImporter.LoadShared` 导入 3 级 LOD；把 `slotsByImageKey` 与 `PartModelCatalog` 共用同一个 `Dictionary<string,int>`（在 `Program.cs` 575 行附近把零件与角色放进同一个 dictionary，跨目录也能去重，只需对 `PartModelCatalog.Load` 加一个可选参数 `Dictionary<string,int>? textureSlots = null`，默认自创建以保持兼容）。
  - 每次导入后检查 `textureSources.Count <= VulkanRenderer.MaxTextures`，超限给出清晰报错（指明是哪个角色的哪张图让槽位超了 128）。
  - 所有角色纹理都在构造 `RenderHost`（`RenderHost.cs:84` `new VulkanRenderer(..., textures, ...)`）之前并入 `textureSources`，不触碰运行期纹理表。
- 角色模型缺失或不想加载角色时：角色功能通过开关启用（见 §8.3），未启用时**完全不加载角色 glTF、不占任何纹理槽、不往场景塞任何角色对象**，对现有飞行任务零影响。

### 7.4 GitHub Releases 分发与 `.gitignore`

1. 打 zip：把 `data/characters/turman/` 下的 3 个 `.gltf`、3 个 `.bin`、PNG 打包为 `turman.zip`（zip 内目录为 `turman/...`），计算 zip 的 SHA-256 与字节数，以及解压后每个文件的相对路径（相对 `data/characters`）、SHA-256、字节数。
2. 上传 Release：仓库远程为 `github.com/Duodede/TurtleSpaceProgram`（参照现有 `data/models/manifest.json` 中的 URL 域名/仓库名），建议 tag `characters-v1`、资源名 `turman.zip`。**这一步是外部发布操作，实施前需用户确认，并检查 `gh` CLI 是否已登录。**
3. `data/characters/manifest.json`（入库，使用 `TSP.Assets` 支持的 `packages` 数组格式；`partId` 或 `name` 均可，按 `Program.cs:255-260` 会优先取 `partId` 再取 `name`）：

   ```json
   {
     "schema": 1,
     "release": "characters-v1",
     "dest": "data/characters",
     "packages": [
       {
         "name": "turman",
         "entry": "turman/turman.gltf",
         "archive": "turman.zip",
         "url": "https://github.com/Duodede/TurtleSpaceProgram/releases/download/characters-v1/turman.zip",
         "sha256": "<zip sha256>",
         "bytes": 0,
         "files": []
       }
     ]
   }
   ```

   注意：`TSP.Assets` 解析 `files` 时会枚举文件列表，`files` 数组在打包完成后由生成 manifest 的脚本自动填实（`files` 不能为空，`Program.cs:266-282` 会校验非空）。

4. 新增 `scripts/fetch-characters.cmd`：完全模仿 `scripts/fetch-models.cmd`，复用同一 `tools\TSP.Assets\bin\Release\net10.0\TSP.Assets.exe`，传入 `--manifest data/characters/manifest.json`，支持 `verify` 透传和 `--force` 透传。
5. `.gitignore` 精确改动：把 `/data/characters/` 一行替换为：

   ```gitignore
   /data/characters/*
   !/data/characters/manifest.json
   ```

   这样 `data/characters/turman/`、`data/characters/textures/`、`*.blend`、`*.glb` 仍然全部被忽略（包括原有的 `mesh/`、`textures/` 目录），而根目录下的 `manifest.json` 可以被 git 跟踪。改完后用 `git status --ignored --short data/characters` 验证。

---

## 8. 运行时接入与代码 API 设计

### 8.1 文件清单规划（实现阶段预计新增/修改）

**新增（纯动画运行时，`TSP.Render.Animation`，不含 Vulkan 类型）**

| 文件 | 职责 |
|---|---|
| `src/TSP.Render/Animation/NodePose.cs` | `struct NodePose { float3 Translation; floatQuat Rotation; float3 Scale; }`、`NodeHierarchy`（`Names`、`Parents`、`TopologicalOrder`、Rest Pose 数组、按名字查下标字典）、`ComputeLocalMatrices` 与 `ComputeGlobalMatrices`（按拓扑序 `local * parent`） |
| `src/TSP.Render/Animation/AnimationClip.cs` | `AnimationClip`、`AnimationChannel`、`AnimationTargetPath`、`AnimationInterpolation`、`SampleChannel`（缓存二分游标、STEP/LINEAR、四元数插值） |
| `src/TSP.Render/Animation/TransformTrack.cs` | 代码驱动的平移/旋转关键帧轨道与 `Easing` 曲线（支持 `Override` 与 `Add` 叠加方式） |
| `src/TSP.Render/Animation/AnimationPlayer.cs` | `AnimationPlayer`（`Play` crossfade、`Stop`、归一化相位 root motion 锁定、`SamplePose` 输出局部 TRS、再算 global 矩阵） |
| `src/TSP.Render/Animation/LinearBlendSkinning.cs` | `SkinData` 数据结构与 `LinearBlendSkinning.ComputeJointPalette` / `Deform`（纯静态/纯函数，无 GPU 依赖） |
| `src/TSP.Render/Animation/RiggedAsset.cs` | `RiggedAsset`、`SkinData`、`SkinnedPrimitiveBinding`、`StaticPrimitiveBinding` |


**修改现有文件**

| 文件 | 改动点 | 是否与他人改动重叠 |
|---|---|---|
| `src/TSP.Render/GltfImporter.cs` | 放开 `skins`/`animations` 支持：识别节点上的 `Skin`、`Node` 上的 `Mesh+Skin`；导入 skinned 时算 `Joints`/`Weights` 并放入 `RiggedAsset.SkinnedPrimitives`（不放进 `Objects`）；解析 `animations`；`Skin` 相关导入共用一套 `LoadShared`/`Load`；`ReadFloats` 支持 `Mat4`；新增 `ReadJointIndices`；更新文件头注释 | `GltfImporter.cs` 当前干净（未在 dirty 列表中） |
| `src/TSP.Render/GltfContent.cs` | 加可选第四参数 `RiggedAsset? Rig = null` | 干净 |
| `src/TSP.Render/PartLodPolicy.cs` | 加带距离与滞回参数的 `Select` 重载 | 干净 |
| `src/TSP.Render/VulkanRenderer.Resources.cs` | `GpuMesh` 扩展动态字段、`AddDynamicMesh`、`UpdateDynamicMesh`、内部 `UploadDirtyDynamicMeshes` | 干净 |
| `src/TSP.Render/VulkanRenderer.cs` | 在 `WaitForFence` 之后的 `FlushPendingMeshFree()` 附近调用一次 `UploadDirtyDynamicMeshes()`（1 行调用） | **有未提交修改**，需小心只插入 1 行 |
| `src/TSP.Viewer/CharacterModelCatalog.cs`（新增） | 参照 `PartModelCatalog` 加载角色 3 级 LOD、预分配共享纹理槽、组装 `CharacterModelAsset`（共享骨架、clips、各级 LOD 的 `MeshData`/`Rig` 模板、按名字构建跨 LOD 关节重映射） | 新文件无冲突 |
| `src/TSP.Viewer/CharacterVisualSystem.cs`（新增） | 管理多个 `CharacterInstance`（各自的 `AnimationPlayer`、复用的 `MeshVertex[]` 输出缓冲、各级 LOD 的 `int[] DynamicMeshHandles`、当前 LOD 档位）；每帧推进动画 → 求关节矩阵 → CPU 蒙皮当前 LOD → `UpdateDynamicMesh` → 生成绘制条目 | 新文件无冲突 |
| `src/TSP.Viewer/PartModelCatalog.cs` | `Load` 增加可选共享 `slotsByImageKey` 参数（默认 null 时自建） | 干净 |
| `src/TSP.Viewer/RenderExtract.cs` | 给 `CharacterVisualSystem` 提供一个往内部 `_objects` 数组安全追加 `SceneObject` 的入口（直接调用内部已有的 `EnsureObjectCapacity` / `AddObject` 逻辑），以及角色材质纹理槽在 `PartSubmesh` 同路径上传的入口 | **有未提交修改**，只加小方法与扩展钩子，不改现有方法签名 |
| `src/TSP.Viewer/Program.cs` | 在 `PartModelCatalog.Load` 之后、`RenderHost` 构造之前加载 `CharacterModelCatalog`；每帧在主循环里调用 `characterVisuals.Update(...)` 并把结果喂进渲染对象列表；新增 CLI 参数 `--character-demo`、`--anim-clip`、`--anim-time`（冻结在精确时间用于截图） | **有未提交修改**，增量小改 |
| `.gitignore` | `/data/characters/*` + `!/data/characters/manifest.json` | 干净 |
| `scripts/fetch-characters.cmd` | 新增下载脚本 | 新文件 |

### 8.2 运行实例 API 草图

```csharp
namespace TSP.Viewer;

internal sealed class CharacterInstance : IDisposable
{
    public required int Id { get; init; }
    public string ActiveClip { get; }
    public int CurrentLodLevel { get; }

    // placementInLocalWorld: 相对渲染焦点的 double3 位置 + up/forward 朝向 + 均匀缩放
    public void SetPlacement(double3 localOffsetFromFocus, float3 up, float3 forward, float uniformScale);

    public void Play(string clip, float crossfade = 0.2f, float speed = 1f);
    public void Update(float dtRealSeconds);
}
```

- `Update` 每帧流程（无 GC 分配）：
  1. `dt = Math.Clamp(dtRealSeconds * TimeScale, 0f, 0.1f)`，`Player.Advance(dt)` 采样局部 TRS，按 `RootMotionPolicy` 处理根平移，算 `Hierarchy.ComputeGlobalMatrices(...)`。
  2. `LinearBlendSkinning.ComputeJointPalette` 算出共享 `float4x4[] _sharedJointPalette`。
  3. 用角色中心到相机距离（相机位置由 `RenderExtract` 传进 `Update`）调 `PartLodPolicy.Select(current, distance, availableLevels, 15f, 45f, 0.12f)` 选 LOD。
  4. 若 LOD 改变，把该实例的各 primitive 绘制 `MeshIndex` 切到对应 LOD 的动态网格句柄；若某 LOD 是第一次被该实例使用且采用懒分配，则在该处创建该 LOD 的 `AddDynamicMesh`（P1 角色少，直接在注册实例时预建 3 级 LOD 的动态句柄更简单，切 LOD 零创建卡顿）。
  5. 对当前 LOD 的每个 `SkinnedPrimitive` 调用 `LinearBlendSkinning.Deform(...)` 写入预分配的 `MeshVertex[]`（`MeshVertex` 的 Uv/Color 在初始化时从模板顶点拷入常驻输出缓冲，之后每帧只写 `Position`、`Normal`、`Tangent`，并把变形后的位置同步写进 `LocalPosition`——避免着色器读取 location 5 的模型空间坐标时拿到未变形的坐标），再 `renderer.UpdateDynamicMesh(handle, span)`。
  6. 每个 primitive 生成一条绘制对象记录：`Model = CharacterPlacementMatrix`、`MeshIndex = 该实例该 LOD 的动态网格句柄`、`Material = primitive.Material`、`Layer = VerificationLayer.Vessel`（非蒙皮的刚体子部件对象则 `Model = NodeGlobal[targetNode] * CharacterPlacementMatrix`）。
  7. 用 LBS 常量优化：若某顶点 `w0 >= 0.9995f`（头盔、硬壳护甲板等大量刚性顶点），走单矩阵变换快速分支（1 次矩阵点变换而不是 4 次加权累加），预计能砍掉约 40% 以上变形指令数。

### 8.3 演示场景、默认开关与确定性截图参数

- 默认行为：**在现有所有任务/场景中默认不生成角色**（零侵入），用 CLI 开关显式开启：
  - `--character-demo`：开启角色演示，在指定地点（如 Tulth 海边场景或飞船旁固定地面坐标，沿用现有表面高度与姿态计算函数）生成一只乌龟宇航员，默认循环播放 `"Walk"`。
  - 可配合在固定地面点放 `N` 只用于压力测试（参数如 `--character-count 4`，P1 默认 1）。
- 为可重复截图验证，新增确定性参数（仿照决策日志里 `--plume-anim-time` 冻结参数相位的方式）：
  - `--anim-clip <name>`：启动时播放指定动作（如 `Walk`）。
  - `--anim-time <seconds>`：把动画播放头冻结在指定秒数（内部直接 `Player.Seek(seconds)` 并且 `dt=0` 不再推进；如需测试 crossfade 则允许内部先执行一次交叉淡入再到目标时间，或提供 `--anim-time` 的精确采样 `SampleAt(time)` 方法）。
  - 把 `--anim-clip` / `--anim-time` 也接到角色实例上，并在打印日志里输出当前 clip、时间、LOD 档位、动态上传字节数和 CPU 蒙皮耗时 ms，方便排查。

---

## 9. 测试与验证计划

### 9.1 纯 CPU 单元 / 冒烟测试（`tests/TSP.Render.Smoke/Program.cs` 的 `Check(...)`）

现有 Smoke runner 注释明确“runs without a window, a GPU, or the simulation layer”（`tests/TSP.Render.Smoke/Program.cs:1-3`），且已在 `scripts\run-tests.cmd` 第 [2/3] 步自动执行，无需新建测试项目。计划新增以下用例：

1. **绑定姿态恒等测试（黄金准则）**：对两骨骼测试骨架（直接构造 `SkinData` + `Hierarchy`，以及从测试 glTF 导入），取 rest pose 时计算 `palette[j]`，对每个顶点执行 `Σ w_k * TransformPoint(p, palette[j_k])`，断言结果与原始位置误差 `< 1e-4`；随机改几根骨的旋转后再断言骨骼末端点落在解析位置（手算或半角公式独立验证，不拿待测函数验证自己）。
2. **乱序节点拓扑测试**：构造 `nodes[0]` 是子节点、`parent = 1` 的父子数组（模拟真实 Blender 输出），验证 `TopologicalOrder` 下父先子后、`Global = Local * ParentGlobal` 数值正确。
3. **四元数符号与插值**：两条相差很小但四元数符号相反（`q` 与 `-q`）的关键帧在 `t=0.5` 处 Slerp 结果接近 `q` 而不是转到 180° 另一侧；四元数输出模长为 1（误差 `< 1e-5`）。
4. **时间轴循环与 `STEP`/`LINEAR`**：验证 `t=0` 与 `t=Duration` 值一致（对闭合 `Walk`）、`t=-0.01` 不 NaN、非均匀时间戳（如 `[0, 0.13, 0.29, 1.0]`）在 `0.15` 处精确落在正确区间、`STEP` 在关键帧左极限不串值；静态零长度片段（`Duration=0`）不除零。
5. **CUBICS / 非法数据拒绝**：`CUBICSPLINE` 采样器抛出带清晰信息的 `NotSupportedException`；`JOINTS_0` 出现超出 `skin.joints.Length` 的关节号抛异常；权重全零抛异常并给出顶点序号。
6. **LOD 跨文件映射**：构造两个 LOD 的 `skin.Joints` 顺序故意打乱（甚至 LOD2 少了某根关节），验证按名字重映射后两 LOD 同一骨骼节点的全局变换一致。
7. **交叉淡入淡出与根运动锁定**：在 crossfade 中点断言两个 clip 权重为 0.5；`InPlace` 策略下根节点 X/Z 平移被锁定、Y 起伏保留；未在新 clip 中的骨骼平滑回到 rest 姿态。
8. **动态网格接口契约（纯缓冲层）**：`UpdateDynamicMesh` 对不匹配顶点数长度抛异常；暂存数组写满后数据与输入一致（把 `FlushDynamicMeshes` 抽成内部 `static void WriteMeshVertices(nint mapped, int capacity, MeshVertex[] staging)` 也可直接用 `Marshal.AllocHGlobal` 在单元测试里做无 Vulkan 验证）。
9. **真实 `turman` 集成测试（文件存在时执行，不存在时给出明确 skip 日志而不是假通过）**：读取本地导出的 `data/characters/turman/turman.gltf`，验证 `Walk` 时长 `1.0 ± 1e-4 s`、17 个关节、4 个蒙皮 primitive，并在 `t=0, 0.25, 0.5, 0.75, 1.0` 下计算所有顶点位置，确认**无 NaN、所有蒙皮顶点最大位移有限、包围盒高度随动作合理变化且不会散架**（对 bind-pose 最大位移不超过某个宽松界，如身高 1.5 倍）。

### 9.2 截图与渲染分层验证（使用现有 `scripts\verify.cmd`）

现有 `verify.cmd` 已支持 `--cam-frame world`（或 `body:tulth`）自由相机（`--cam-eye` / `--cam-target` 或 `--cam-orbit az,el,dist`）以及显式 `--layer` 表达式（逗号分隔拍多张；`+` 合并到一张）。

> 下面的 `--character-demo`、`--anim-clip`、`--anim-time` 为本计划 P2 **新增**的参数，其余均为当前脚本已有参数。

1. **静态绑定姿态检查**（排查矩阵转置/IBM/关节顺序错误最直观的一招）：
   - `scripts\verify.cmd --character-demo --anim-clip Walk --anim-time 0 --shot-frame 30 --cam-frame body:tulth --cam-eye <eye> --cam-target <target> --layer vessel+terrain`
   - 先用 bind pose（可额外加 `--anim-clip ""` 或内部 rest 测试开关）拍一张，确认乌龟站立在地面、朝向预期、比例正常（约 `TargetHeight`），和 Blender 里的绑定姿态一致。
2. **动作关键帧连拍（验证变形、关节扭曲与循环接缝）**：
   - 在 `t = 0, 0.25, 0.5, 0.75`（`Walk` 四分之一周期步态：左右脚交替迈步、抬腿与摆臂对应）各拍一张：`--layer vessel`（字符串 ID 见 `VerificationLayers.cs:87`）。
   - 面罩玻璃单独检查：再跑一条 `--layer transparent` 以及合成 `--all`（或 `vessel+transparent+terrain+sky`），确认透明面罩在角色走动时**跟着头部移动且透明混合正常**，不出现透明罩留在原地的现象（这是检验“反射/透明 pass 与本体一致”的直接证据）。
3. **层排除测试**：临时用排除式表达式（例如 `--layer all-vessel`，层表达式 `-` 减法是 `verify.ps1` 已支持的语法）确认角色属于 `vessel` 层、排除后角色与它的贡献一并消失（同时确认角色投影在主层逻辑里合理存在）。**本方案不新增任何 pass**，因此**不需要**在 `VerificationLayers.Catalog` 登记新层 ID（遵循 `AGENTS.md` 关于新可见 pass 才需登记层 ID 的规则；角色直接复用 `vessel` / `transparent` 现有层标签）。
4. **阴影验证**：调整 `--sun-direction`（如果现有场景有对应 CLI 或选太阳角度合适的场景 `--time` 参数，用现有 `--time`）确认地面阴影跟着角色走路摆腿，而不是静止的绑定姿态剪影。
5. **LOD 切换验证**：用 `--cam-orbit az,el,dist` 的 `dist` 分别取 `5 m`（LOD0）、`25 m`（LOD1）、`70 m`（LOD2），拍同一 `--anim-time` 的三组截图对比包络与姿态一致、无明显崩面；并用 `verify.cmd` 自带的多层冻结帧保证对比的是同一动作瞬间。
6. **收尾清理**：所有 `verify.cmd` 验证完成后执行 `scripts\verify.cmd --done` 清理临时会话目录（AGENTS 验证工具要求）；需要留档的证据截图才用 `--save` 输出到指定目录。
7. **全套无窗口回归**：执行 `scripts\run-tests.cmd`（它会跑 `dotnet test TSP.slnx -c Release` + `TSP.Render.Smoke` + `TSP.Audio.Smoke`）与 `dotnet build TSP.slnx -c Release --nologo`，并确认 `test-window.cmd`（仓库若已纳入）不被破坏。

---

## 10. 分阶段实施计划与工作量估算

> 按阶段提交评审点推进，每阶段完成后跑测试；未经用户允许不执行 `git commit` / `git push`（AGENTS §3.9 规定）。下表“人日”为单人专注实施的参考量，非承诺工期。

| 阶段 | 目标与交付物 | 关键验收标准 | 预计工作量 |
|---|---|---|---|
| **P0：资产导出与发布链路准备** | 1) 用导出自检脚本生成 `turman.gltf` + `turman_lod1.gltf` + `turman_lod2.gltf` 的 `GLTF_SEPARATE` 外部纹理集（3 级 LOD）<br>2) 验证 LOD1/2 关闭动画后 skin 与节点名仍完整（未验证项，P0 首查）<br>3) 生成 `turman.zip`、本地测试 manifest 与生成脚本（脚本放在 `tools/character/` 下跟踪）<br>4) 外部步骤（需确认）：上传 GitHub Release `characters-v1`，填实正式 manifest | 3 级 LOD 外部 URI 一致、validator 无 error、glTF 时间 `[0,1]` 首尾闭合；本地 manifest 用 `TSP.Assets verify` 校验通过（本地文件 URL 或本地 HTTP 测一次 fetch 路径亦可） | 0.5–1 天 |
| **P1：动画数学核心与 glTF 导入（纯 CPU）** | 1) `src/TSP.Render/Animation/` 全套类型：拓扑层级、TRS 采样器、crossfade 播放器、`TransformTrack` 补间轨道、根位移模式、`LinearBlendSkinning`、glTF `RiggedAsset` 数据模型<br>2) `GltfImporter` 扩展（skin / JOINTS / WEIGHTS / IBM / animations），`GltfContent.Rig` 可选参数；skinned primitive 从 `Objects` 分离到 `Rig`<br>3) `tests/TSP.Render.Smoke` 补齐 §9.1 全部用例 | 全套 Smoke 测试绿；绑定姿态最大误差 `< 1e-4`；乱序父节点、负时间、非均匀时间戳、权重归一化用例通过 | 1.5–2 天 |
| **P2：动态网格通道与主画面跑通 Turman** | 1) 动态网格缓冲 API（`AddDynamicMesh` / `UpdateDynamicMesh`）+ fence 后统一 flush<br>2) `CharacterModelCatalog` + `CharacterVisualSystem` + `RenderExtract` 最小挂接、LOD 切换（15/45 m）<br>3) 共享贴图预加载到 `textureSources` 与跨目录共享 `slotsByImageKey`<br>4) `--character-demo` / `--anim-clip` / `--anim-time` CLI 参数与场景放置 | `scripts\run-tests.cmd` 全绿（含原有全部回归）；`verify.cmd` 拍出 t=0/0.25/0.5/0.75 步态、阴影随动、面罩透明随动、三档 LOD 包络一致；单人眼高正常视角下 CPU 蒙皮耗时 P95 `< 2 ms/帧`、无逐帧 GC Alloc | 2–3 天 |
| **P3：基础平移/旋转动画实战与调试 UI** | 1) 非骨骼节点的 glTF TRS 轨道驱动静态子网格（`StaticPrimitive` 挂节点变换）验证<br>2) `TransformTrack` 平移/旋转曲线叠加 API 实战示例（如给演示道具/角色根加旋转摆动、升降平台循环轨道）<br>3) ImGui 调试面板（仅在 `--character-demo` 开启）：动作下拉切换、进度条 seek、播放速度、crossfade 时长滑条、LOD 档位与三角面显示、CPU 蒙皮 ms 与上传 KB/帧显示<br>4) 可选（若用户确认）：通过 Blender MCP 给 `turman` 补做简短 `Idle` 呼吸站立动作，验证 `Walk ↔ Idle` 的 crossfade | 代码控制的平移/旋转补间（包含 `Once/Loop/PingPong`、暂停恢复）与 glTF 轨道各自及叠加运行正确；crossfade 过程中无跳帧、无关节突变 | 1.5–2 天（含可选 Idle 制作约 +0.5 天） |
| **P4：规模化性能优化（触发式，不提前做）** | 触发条件（满足任一才立项）：同时活跃的 LOD0 角色 > 8 个，或实测角色蒙皮 CPU 总耗时 > 3 ms/帧，或动态顶点上传带宽成为瓶颈。方案二选一：<br>- 优先：**Compute 预蒙皮**（参考 Khronos Vulkan Tutorial / Stride compute skinning），把 LBS 写进 `MeshVertex` 顶点缓冲，加一次 compute→vertex input 屏障，保留全部现有图形管线不变；<br>- 备选：**GPU 顶点调色板 SSBO**（参考 Sascha），按 §1.1 补齐 binding 25 与 4 处描述符写入及蒙皮管线变体 | 与 P1 CPU 参考结果做顶点级误差对比（位置 `< 1e-3`）；GPU 蒙皮耗时显著低于 CPU 路线且跨 pass 无影子不一致 | 2–4 天（届时单独立项评审） |
| **P5：收尾与规则同步** | 1) 更新 `AGENTS.md`（§3.4 补充角色 LOD 导出约束、`fetch-characters.cmd` 与 `data/characters/manifest.json` 资产规范、动画系统架构说明；仅在实现变更落地后同步）<br>2) `docs/decision-log.md` 记录选型决策（CPU 预蒙皮 vs 顶点 SSBO、外部纹理 `GLTF_SEPARATE` 复用纹理槽）<br>3) 更新 `tools/blender/README.md` 中的角色导出说明（如导出器脚本归口位置变化） | 文档与实际参数、路径、CLI 一致；`git status` 干净度检查无漏加文件 | 0.5 天 |

合计（P0–P3 + P5，不含 P4 触发扩容）：约 **6.5–9.5 个工作日**。

---

## 11. 风险登记与应对

| 风险 | 影响 | 概率 | 对策 |
|---|---|---|---|
| 矩阵顺序 / IBM 未转置 / 层级单遍顺序错（Blender 子节点排在父节点前） | 角色散架、肢体飞到十万八千里、T-pose 错位 | 高（不做约束几乎必踩） | §4.2 写死公式与 `new float4x4(span)` 规则；`TopologicalOrder` 求全局矩阵；P1 强制通过“绑定姿态恒等测试”和末端骨骼解析测试 |
| LOD 切换时 `skin.joints` 数量或顺序与 LOD0 不同 | 某 LOD 骨骼错位 | 中 | 一律按**关节节点名字**映射到共享骨架 palette，不按 `joints[j]` 原始序号硬套 |
| 代码旋转/平移动画与角色根矩阵组合顺序错误（先旋转后位移 vs 先位移后旋转） | 旋转门轴时门飞出去、角色自转时绕地球转圈 | 中 | 统一矩阵辅助函数 `ComposeLocalPlacement(...)` 并注释明确行向量乘积顺序；写局部轴自转不漂移的单元测试 |
| 每帧调用现有 `UpdateMesh` 更新蒙皮网格 | 每帧创建/销毁 VMA buffer，显存碎片、卡顿、性能塌方 | 高（若不加审查提示） | 明确新增专用 `AddDynamicMesh`/`UpdateDynamicMesh` API；Code Review 检查点禁止蒙皮路径调用 `UpdateMesh` |
| CPU 蒙皮在 `DrawFrame` 的 `WaitForFence` **之前**写映射缓冲 | GPU 正在读时被 CPU 改写 → 画面撕裂、偶发闪面 | 中 | 只在 `UpdateDynamicMesh` 写托管 staging；真正写 `PMappedData` 的 `UploadDirtyDynamicMeshes` 只挂在 `DrawFrame` fence 之后 |
| 贴图槽超 128 或忘记走 `LoadShared` 导致 LOD 各占一套贴图 | 渲染器初始化失败或运行期贴图错槽 | 中 | 全部走 `LoadShared`；跨零件/角色共享 `slotsByImageKey`；导入后立即校验 `textureSources.Count <= MaxTextures` |
| 大时间步（time warp、切后台、swapchain resize）造成动画相位跳变或数值溢出 | 动作瞬移或卡死 | 中 | `dt` 夹紧 `[0, 0.1]` 秒，使用未缩放的真实时间（受手动 speed 控制），loop 用浮点安全 wrap |
| `CUBICSPLINE` 输出 3 倍长度被当普通数据读 | 动画姿态完全错误且不报错 | 中（外部 FBX 转换模型可能带 cubic） | 导入显式检测 `interpolation == "CUBICSPLINE"` 直接抛错并提示导出 LINEAR；后续确有需求再实现 Hermite 插值（8 行公式） |
| LBS 线性蒙皮固有缺陷（手腕大角度扭转“糖纸效应”、腋下折叠） | 极端姿势皮肤轻微塌陷 | 中 | 低模风格化角色可接受；规范骨骼权重（单顶点最多 4 主关节平滑过渡），P4+ 再评估 quaternion skinning 或 corrective pose |
| 与当前工作区未提交改动冲突（`Program.cs`、`RenderExtract.cs`、`VulkanRenderer.cs`、`Smoke/Program.cs`、`AGENTS.md` 等均 dirty） | 覆盖别人未提交代码或合入冲突 | **高（当前已发生重叠）** | 实施 P1 前请用户先把现有在途工作 commit（或切独立 branch/worktree 后合入）；本阶段实现严格使用局部增量 `Edit`，绝不格式化整文件、绝不 `git checkout/reset` 回滚已有改动 |
| GitHub Release 上传失败或网络受限导致其他开发者拉不到角色模型 | 开启 `--character-demo` 时报缺文件 | 低–中 | 默认关闭角色加载（不开关零影响）；报错文案明确提示执行 `scripts\fetch-characters.cmd`；Release 上传前确认 `gh auth` 状态并人工确认 |

---

## 12. 待用户拍板的决策点（审核本计划时请一并确认）

1. **角色标准身高**：`turman` 原始模型高 59.64 单位（约 60 m）。计划默认运行时均匀缩放 `s` 使其身高为 **1.5 m**（保持脚底在原点 y≈0、不破坏关节比例与动作幅度）。是否符合你对乌龟宇航员体型的设想（还是 1.2 m / 1.8 m）？
2. **蒙皮渲染路线**：是否同意第一阶段采用推荐的 **CPU LBS 预蒙皮 + 持久映射动态顶点缓冲**（零改 shader/pass/描述符布局，换最快最稳落地；达到 §10 P4 触发阈值后再上 Compute 蒙皮）？如果你希望一步到位直接上 GPU 顶点着色器 SSBO 蒙皮，也可以把 P4 的 GPU 方案提前到 P2，但工作量与测试面会明显增加（约 +2 天）。
3. **角色默认出现位置**：同意做成默认关闭、通过 `--character-demo`（以及未来在海边基地/飞船场景配置 spawn 点）启用吗？还是希望 P3 完成后直接在某个默认场景（例如海边基地）常驻一只播放 `Walk` 的乌龟？
4. **GitHub 外部发布**：允许在资产打包验证并经你确认后，通过 `gh` CLI 上传 `turman.zip` 到 `Duodede/TurtleSpaceProgram` 的 Releases（tag `characters-v1`）吗？正式 manifest 的下载 URL 前缀直接沿用 `data/models/manifest.json` 中已核实的发布地址格式。
5. **工作区在途改动处理**：当前 `main` 有较多未提交修改（音频、地形贴图、分层验证工具等），与 P2/P3 需要改动的 `Program.cs`、`RenderExtract.cs`、`VulkanRenderer.cs`重叠。实施前建议由你先确认并提交这批现有改动（或授权我们把动画工作放到新分支/独立 worktree 中隔离进行）。你希望怎么处理？
