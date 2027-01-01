# 0001 音频系统（Audio）框架：计划（v1，待审核）

- 状态：**待审核**（2027-01-01；用户要求先把框架设计出来、代码等审核后再写；音频内容（素材）之后由用户补）
- 修订：**v1.1**（2027-01-01 用户补充：发动机这类噪音要能**程序化生成**，程序化音效是框架的一等公民，见 §3.10；其余章节同步改动）
- 范围：BGM / 音效（SFX）/ 环境（Ambience）/ 对话（Voice）四层软件混音框架 + **程序化合成（Synth）** + Viewer 接线 + 设置 + 资源约定 + 测试
- 关联：`AGENTS.md` §2（两层分界）、§3.4（模型资产规则）、§3.14（UI 资源 Release 规则）、§4（ESC 菜单 / 设置）、§5（开关与验证）
- 已核对的前提（写计划时实际查过，不是凭印象）：
  - NuGet 上存在 `Ahwoo.Brutal.OpenAl` 2026.10.3（依赖 `Ahwoo.Brutal.OpenAl.Native` 2026.10.3，内含 win-x64 `OpenAL32.dll`，openal-soft 1.25.2，EFX 也在）；`Ahwoo.Brutal.Sdl.Mixer` 2026.10.3（带 `Sdl.Mixer.Native` → `Sdl.Native`，内含 `SDL3_mixer.dll` + `SDL3`，封装里有 `MIX_CreateAudioDecoder` / `MIX_DecodeAudio` / `MIX_GetAudioDecoderFormat` / `MIX_DestroyAudioDecoder`）。
  - OpenAL 封装的 `AlFormat.StereoFloat32`、`AlBuffer.SetData`、`AlSource.QueueBuffers / UnqueueBuffers` 都在（`Engine/BRUTAL/Brutal.OpenAl/Manual`、`Generated`）。
  - 仓库里目前**没有任何音频代码**；`.gitignore` 已全局忽略 `*.wav / *.ogg / *.mp3`（没有 `*.flac`）；Viewer 目前没有设置存盘文件（ESC → SETTINGS 只有 3 项，状态在内存里）。

---

## 0. 一句话结论

新增独立工程 `src/TSP.Audio`：**自有软件混音器**（48 kHz 双声道 float32，固定声部池 + 4 条总线 + 主软限幅）在专用音频线程混音，经 **OpenAL Soft** 的**单条流式源**（环形缓冲队列）输出；素材解码用 **SDL3_mixer 的解码器**（WAV / OGG / MP3 / FLAC，WAV 另有纯托管解码器供无原生依赖的离线测试）。**声音来源有三类、同一套声部池统一混音**：① 解码片段（文件）；② **预烘程序化循环**（按配方在加载时合成成 PcmClip，如噪点/噼啪循环）；③ **实时程序化声部**（每个混音块在音频线程现算，参数随油门/气压连续变化，如火箭发动机噪音）。游戏侧 `TSP.Viewer/Audio/GameAudio` 只做两件事：**游戏事件 → 播哪条 cue**、**游戏状态 → 环境床权重 / 音乐上下文**。没有音频文件时整套系统仍能出声（引擎/风等走程序化兜底）；把文件按名字放进 `data/audio/<层>/` 即覆盖为素材，不改代码。

---

## 1. 四层与总线

| 层 | 总线 | 并发模型 | 播放方式 | 典型内容 |
| --- | --- | --- | --- | --- |
| BGM | `Music` | 2 声部（旧曲淡出 + 新曲淡入） | 流式、播放列表、等功率交叉淡化 | 飞行 / 地图、VAB |
| 音效 | `Sfx` | 声部池（全局上限 64，按优先级抢占） | 一次性 / 循环；可 3D 定位；来源可为文件或**程序化合成** | 发动机循环（程序化噪音）、点火、分离、碰撞、着陆、落水、UI |
| 环境 | `Ambience` | 命名床（每床 1 声部，可多床并存） | 循环；权重 → 目标增益平滑淡入淡出 | 风、再入轰鸣（可用程序化兜底）、海浪、VAB 室内 |
| 对话（人物语音） | `Voice` | 1 个活动行 + 顺序队列 | 队列播放、优先级打断；播放时压低其他层 | 角色台词 / 电台对白（带字幕文本） |

- 总线层级：`Master → { Music, Sfx, Ambience, Voice }`。每级 = 用户音量（0..1，映射成增益 `v²`）× 程序增益（淡入淡出）× duck 系数。
- 四层共用同一个混音器、同一采样格式、同一个真实时间时钟。
- 对话层是用户点的"人物对话的音效"：做成**语音/对白层**（队列 + 打断 + duck + 字幕钩子），不做剧情系统；台词内容留空。
- **程序化合成（§3.10）不另开总线、不另开线程**：它是"声部的来源"，路由、抢占、3D、duck、限幅全部复用四层既有规则。

---

## 2. 工程放置与依赖

| 工程 | 放什么 | 依赖 |
| --- | --- | --- |
| `src/TSP.Audio`（新增） | 音频引擎：格式、解码、重采样、声部池、总线、限幅、四层机（MusicPlayer / AmbienceRack / DialoguePlayer）、空间化、输出后端、音频线程 | `Ahwoo.Brutal.OpenAl` 2026.10.3、`Ahwoo.Brutal.Sdl.Mixer` 2026.10.3（自动带原生 dll）；**不引 TSP.Core / TSP.Render**（用 `System.Numerics.Vector3` 做相对坐标，保持独立可测） |
| `src/TSP.Viewer/Audio/`（新增） | 游戏胶水：`GameAudio`（事件 → cue）、`AmbienceDirector`（状态 → 权重）、`AudioSettingsStore`（`saves/settings.cfg`）、字幕状态 | `TSP.Audio` + `TSP.Core` + `TSP.Viewer` 现有类型 |
| `src/TSP.Viewer/Program.cs`（修改） | 开关解析、每帧 `gameAudio.Update`、事件钩子、ESC SETTINGS 的 AUDIO 分页、退出时 `Dispose` | — |
| `TSP.Core` / `TSP.Render` | **不动**（渲染器不认音频；Core 保持纯 headless） | — |

**为什么自己混音、OpenAL 只当输出插口**（而不是每条声音一个 OpenAL source 让它混）：
- 层语义（duck、交叉淡化、抢占、每 cue 上限制、权重床的平滑）必须在自己的采样级循环里才做得干净、可单测；
- 离线渲染测试（不需要声卡）只有在混音器是自己代码时才能做；
- 一个输出流 = 确定的延迟/CPU 上限，不依赖设备的混音实现和 EFX 扩展；
- 同样理由不用 SDL3_mixer 自带的 Mixer/Track（只借它的解码器），也不用 FMOD（NuGet 无原生包、授权与体积更重）。

---

## 3. 核心设计

### 3.1 数字口径与时间基准

- 内部统一 **48 000 Hz、双声道、float32 交错**（`AudioFormat` 常量，和输出格式一字不差，输出不再转换）。
- 素材在加载时重采样到 48 kHz；单声道素材复用到双声道（或按 pan 分配，见 §3.3），双声道保留立体声。
- 混音块 **512 帧（10.67 ms）**；输出环预排 **4 块**（≈43 ms 缓冲）。一次性音效从"游戏线程调用"到实际出声 ≤ 1 块 + 队列余量（设计目标 **≤ 60 ms**，实施后把实测值记到本文与 decision-log）。
- **时钟 = 真实时间**：音频线程按设备消费推进，与 `simTime` / 时间加速无关；高 warp 下发动机声不加速也不断续。
- 暂停（`/` 或菜单）只冻结仿真：音乐继续（菜单打开由 duck 压低），环境床 / 发动机循环由 `GameAudio` 按暂停状态决定（默认：仿真冻结时环境权重归零、发动机循环停在当前值不更新）。

### 3.2 线程与无锁通信（零分配热路径）

- **主线程（帧循环）** `AudioEngine.Update(dt)`：
  1. 对循环声部写**连续参数**（gain / pitch / 3D 相对位置 / 程序化声部的 throttle、pressure，见 §3.10）：写入每个声部的普通 float 字段（单写单读，音频线程每块取最新值，块内做一阶平滑防 zipper）；
  2. 往 **SPSC 固定容量命令环**（250 条左右 struct：`PlayOneShot` / `StartLoop` / `StopVoice` / `MusicPlaylist` / `DuckSet` / …）塞事件，满则丢弃并计数（日志告警）；
  3. 读统计（活跃声部数、总线峰值）供日志与调试。
- **音频线程**（`AudioThread`）：等设备释放缓冲 → `MixerCore.Render(block)`（**零分配**：全预分配数组 / struct 数组，无 LINQ、无闭包、无字符串）→ 把块交给输出后端入队。音频线程不取锁、不抛异常。
- **资源只增不减**：`PcmClip` 加载完只读，生命周期到引擎关闭；音频线程只在关闭时退出。
- **句柄**：`VoiceHandle = (index, generation)`（与 Core 的 SoA 句柄习惯一致）；过期/重复句柄操作是 no-op。循环声部按 `key`（如 `"tulsat-1:engine0"`）登记，同 key 再次 Start 复用旧声部（不叠两条）。
- **退出**：`AudioEngine.Dispose()` → 通知线程停 → `Join`（带超时，超时记 warn 不再等）→ 停/销毁 AL 源与缓冲 → 删 context → 关 device；在 `Program` 主循环结束后的收尾段调用（与现有 `bepuWorld.Dispose()` 同处）。
- **设备不可用**（无声卡 / 远程桌面 / 被占用）：打开失败**不崩**，记一条 warn `[audio] output device unavailable: …; audio disabled`，退回 `NullOutput`（主线程调用照常、只是不出声）；`--no-audio` 则一开始就不碰设备。

### 3.3 混音器、总线、限幅

- **声部（Voice）**：**来源**（`ClipRef` 不可变 PCM / `StreamClip` 流 / 实时合成器槽位，见 §3.10）、播放头（double 帧数，按 pitch 步进；合成声部无播放头，用相位/滤波器状态）、循环点（start/end 帧）、当前 & 目标增益 L/R、淡入淡出状态、优先级、`keyHash`、3D 参数、所属总线。并行数组 / struct 数组。
- **取样**：线性插值重采样（pitch 变调）。双声道素材直接按 L/R 累加（3D 时乘增益缩放，不再 pan）；单声道素材按 pan 做等功率分配：`gL = cos((pan+1)·π/4)`、`gR = sin((pan+1)·π/4)`。
- **总线**：每块算 `busGain = 用户音量² × 程序增益 × duck`（一阶平滑）。声部渲染直接累加到总线缓冲，最后按总线增益叠进主缓冲。
- **Duck 来源**（系数 = 各来源目标乘积，再有 attack/release 平滑）：
  - 对话行活动 → `Music −6 dB`、`Ambience −4 dB`、`Sfx −2 dB`（默认值，`audio.cfg` 可调；attack 80 ms / release 400 ms）；
  - 暂停菜单打开 → `Music −6 dB`、`Ambience −6 dB`（可调）。
- **主输出**：`Master` 增益后过**软限幅**（先留 6 dB 裕量，再做软膝 tanh），64 声部满载也不硬削；每总线保留峰值表（调试/日志用）。
- **缺失 cue**：`Play` 为 no-op，同一 cue 首次记一条 warn（日志带 cue 名），不影响其他层。

### 3.4 声部池、优先级与抢占（SFX 层核心）

- 固定声部池：全局 **64**（`audio.cfg` 可调 8..64）。其中 `Music` 2 槽、`Voice` 2 槽为保留槽，其余 `Sfx + Ambience` 共享（≤ 60）。
- **分配顺序**：空闲槽 → 否则若本 cue 的 `maxInstances` 已满 → **丢弃本次触发**；否则抢占"优先级最低、同优先级最旧"的声部（先 5 ms 线性淡出再换内容，防爆音）。
- **每 cue 参数**（`audio.cfg` 覆盖，未写用默认）：`bus`、`volume`(dB)、`pitchJitter`（pitch 在 `1 ± r` 均匀抖动）、`minInterval`（同 cue 冷却，防碰撞/UI 连点糊成一片）、`maxInstances`、`priority`、`loop`、`randomStart`（循环床随机起点）、`spatial`（`minDistance / maxDistance / rolloff`）、`fadeIn / fadeOut`（循环声部起停淡化）、`variants`（见 §3.9）。
- 随机数：自带种子化 xorshift（与 Core 同风格），种子写进启动日志；离线渲染可复现。

### 3.5 BGM 层（`MusicPlayer`）

- 数据：`PLAYLIST { id = flight; loop = true; crossfade = 2.5; tracks = bgm.flight_a, bgm.flight_b }`。
- 状态机：`Stopped → FadeIn → Playing → (FadeOut | Crossfade) → …`。
  - `SetPlaylist(id, fade)`：停止中 → 淡入第一首；播放中且换列表 → 等功率交叉淡化（旧曲淡出 + 新曲淡入，完成后释放旧声部）；同一 id 重复调用 = no-op。
  - 曲终：自动下一首；列表末尾 `loop = true` 回绕到第 1 首，`loop = false` 则淡出停止。
- **流式**：BGM 走 `StreamClip`（解码线程按约 1 s 块解码到双缓冲环，音频线程按块取帧；单个轨道循环回绕时重开解码器到 0 + 无缝补零前先读满下一块）；同屏最多 2 条流（淡出旧 + 淡入新）。
- **上下文映射**（Viewer）：飞行 / 地图 → `flight`；VAB → `vab`；暂停菜单不切歌（只 duck）。列表不存在 → 该上下文静音并记一次 info（不报错）。

### 3.6 Ambience 层（`AmbienceRack`）

- 命名床：`SetWeight(bedId, w ∈ [0,1])`。`w > 0` 起播（淡入默认 1.5 s），权重线性映射到目标增益；`w = 0` 淡出后释放声部。多个床同时存在（风 + 海浪）。
- `AmbienceDirector`（Viewer）每帧按游戏状态算权重（权重是纯函数、标量，不把玩法类型塞进 `TSP.Audio`）：

| 床 | 输入（已有量） | 权重草案（`audio.cfg` 可调） |
| --- | --- | --- |
| `wind` | 相机高度的大气密度比（`AtmosphereModel.DensityRatio(h)` / 天空同一口径）× 天体是否大气 | 地面 ≈1 → 60 km 线性渐 0；真空 0（无素材时走 `filtered_noise` 实时兜底） |
| `surf` | 母星海平面附近（相机相对海平面高度 + 离岸距离的粗判，或 `--seaside` 落点） | 近岸 & 低空 → 1；高度/离岸距离淡出 |
| `reentry` | 受控船/相机处 `vessel.Thermal.EntryStrength`（与 `SetReentryPlasma` 同源）或空气动压 | 0.05 以下 0，0.05..0.8 线性到 1 |
| `vab` | `vabActive` | 1 / 0 |

### 3.7 对话 / Voice 层（`DialoguePlayer`）

- 对象 = `voice` 总线上的 cue，可带 `speaker` 与 `text`（字幕用）。API：`Play(cueId, priority, interrupt)`：
  - 无活动行 → 立刻播；有活动行 → 仅当 `interrupt && priority > 当前` 才打断（旧行 80 ms 淡出）；否则入队（队列上限 8，满了丢最低优先级并记 warn）；同一 cue 正在播或已在队列里 → 忽略。
  - 活动行播完（或被打断）自动取队首；**voice 活动标志**驱动 duck（§3.3）。
- **字幕**：`CurrentLine { cueId, speaker, text, progress01 }` 暴露给 Viewer；HUD 底部一行字幕条（`speaker` 小号前缀 + 文本；无 `text` 不显示）。当前没有角色/剧情，框架而已，不放任何台词内容。
- **V1 不做**：电台带通/噪声处理、角色音色 DSP（预留 cue 上的处理链挂点，后续加）。

### 3.8 空间化（3D 音效）

- **监听者**：`Right / Forward` 朝向（相机基）+ **以相机为原点**的相对坐标（同渲染器 CameraRelative 思路，Viewer 把 `worldPos − camera.Eye` 的 double3 差窄化成 `Vector3` 再传，不把双精度世界坐标带进音频）。
- **衰减**：`d = |rel|`；`g = 1 / (1 + rolloff·(d − min)/min)`，`d ≥ max` 为 0，并在 `max` 前 80%→100% 做平滑收尾；`pan = clamp(dot(rel̂, Right), −1, 1)` 等功率声像（不做前后声道）。
- 每 cue 配 `minDistance / maxDistance / rolloff`；缺省 = 2D（无衰减，pan 由调用点给）。
- V1 **不做**：多普勒、HRTF、遮挡射线、混响区。

### 3.9 资源、解码与数据格式

目录（二进制被 `.gitignore` 摘掉；计划补 `*.flac`；`audio.cfg` 与 `README` 入库）：

```
data/audio/
  audio.cfg            可选：CUE / PLAYLIST / BED / DUCK 调参（入库）
  bgm/    *.ogg|wav|mp3|flac
  sfx/    *.…
  ambience/*.…
  voice/  *.…
```

- **零配置发现**（降低"把音频填过来"的门槛）：`<层目录>/<文件名>` 去掉扩展名 = cue id；`name_1` / `name_2` … 视为同一 cue 的多个**变体**（每次随机挑一个）；层目录名 = 总线名（`bgm→Music`、`sfx→Sfx`、`ambience→Ambience`、`voice→Voice`）。`audio.cfg` 里同 id 的 `CUE { … }` 块覆盖/补充参数（`source`、`synth`、`synthParams` 等，见 §3.10）。
- **格式**：
  - WAV：PCM 8/16/24/32 与 float32、单/双声道 —— **纯托管解码器**（无原生依赖，任何环境可单测）。
  - OGG Vorbis / MP3 / FLAC：走 SDL3_mixer 的 `MIX_CreateAudioDecoder` → `MIX_DecodeAudio` → `MIX_DestroyAudioDecoder`（首次使用前按需初始化 SDL）；文件损坏/解码失败 → 启动扫描阶段记 error 并跳过该文件（不静默、不崩）。
- **加载策略**：`Sfx` / `Voice` 预解码常驻（建议单条 ≤ 5 s）；`Ambience` 循环床预解码常驻（建议 20–60 s，单条 ≤ ~23 MB）；`BGM` 流式不常驻。启动日志一行 `[audio] cues=… clips=… pcm≈…MB device=…`。
- **路径**：`TSP_AUDIO_DIR` 环境变量优先（测试用）；否则按零件/数据的查找习惯从当前目录 / 程序目录向上找 `data/audio`。目录不存在 = 0 条 cue，info 日志，正常静音运行。
- 启动顺序：扫描 + 解析 cfg + 解码小素材（同步，很快）→ 打开输出设备 → 起音频线程；BGM 的解码线程在首次 `SetPlaylist` 时才启动。

### 3.10 程序化音效（Synth，用户 2027-01-01 补充）

发动机这种"宽带噪音为主、随工况连续变化"的声音不靠素材，由 DSP 合成。**程序化是声部的一种来源**，不是单独通道；同一 cue 可声明"素材优先、无素材时用配方"或"强制配方"。

**两种形态（都进同一混音器）**

| 形态 | 何时用 | 怎么做 |
| --- | --- | --- |
| **预烘循环**（baked loop） | 长时稳定、不需要逐帧变参数的循环（噪点/噼啪、基础风声） | 加载/首次使用时按配方合成 N 秒到 `PcmClip`（与解码出的 PCM 完全同形），**无缝**：合成时多算一段尾并把尾部等功率叠回头部，或配方本身保证周期连续；之后按普通循环声部播 |
| **实时合成声部**（live synth voice） | 参数随工况连续变化（**火箭发动机**、随速度/气压变化的风/再入床） | 声部槽位里放生成器状态（噪声种子、滤波器状态、相位、包络）；音频线程每个混音块现算 512 帧，**块间状态连续**（滤波器/相位不重置，无接缝）；main 线程只写参数（throttle、pressure、pitch、size） |

**内置配方（V1 只有两类，注册表按名字登记，以后加配方只加一个 struct/static 函数）**

- `engine_rocket`（实时合成，乘法器思路的物理向配方）：三层叠加——
  1. **低频隆隆**：Brown 噪声 → 低通（截止 ≈ 60–160 Hz，随 size 缩放），带 ~10–25 Hz 慢随机幅度起伏（燃烧不稳定/湍流起伏）；
  2. **中频轰鸣**：Pink 噪声 → 带通（≈ 200–1200 Hz），通带与增益随 throttle；
  3. **高频嘶声/噼啪**：White 噪声 → 高通 + 快速衰减包络的随机脉冲（噼啪），**只在有大气时出现**，随 `pressure` 从 1（海平面）到 0（真空）淡出——真空中只剩低频隆隆，听感"闷"。
  - 输入参数：`throttle`（0..1，0 时输出静音并自然淡出，不硬切）、`pressure`（0..1，与尾焰同一套"海平面=1、真空=0"口径）、`pitchFactor`（喷管尺寸/燃料的缩放）。曲线、截止、层配比全部是常量并发在 `audio.cfg` 的 `SYNTH` 块里可调，不写死进调用点。
  - 每台发动机一个声部（key = `vesselId:engineIndex`，位置 = 喷管世界点 3D），最多 8 台并发，其余按优先级抢占。
- `filtered_noise`（预烘或实时皆可）：White/Pink/Brown 噪声 → 可配 LP/BP/HP（截止、Q）+ 可选 LFO 幅度起伏；给环境床当兜底：`wind`（随 `pressure` 与速度变亮暗）、`reentry`（宽带轰鸣，强度跟随 `EntryStrength`）、VAB 室内底噪。

**通用 DSP 积木（`Synth/`，只在音频线程用、零分配）**：`NoiseSource`（White / Pink / Brown，xorshift32 状态，≥ 1 个样本/块的周期防极端长周期）、`Biquad`（LP / BP / HP，系数每块按平滑后的参数重算）、`OnePole` 平滑、`Lfo`（正弦 / 随机步进）、`Envelope`（快起慢落）。数值上全部 float/double，输出过软限幅前的正常混音路径。

**规则与兜底**
- cue 的 `source = auto | file | synth`（默认 `auto`）：`auto` = 有文件就用文件（变体随机），**一个文件都没有且声明了 `synth` 就用配方**；`file` = 只用文件（缺失静音 + warn）；`synth` = 强制配方，文件忽略。
- 默认配置给 `engine_loop` 配 `synth = engine_rocket`、`wind`/`reentry` 配 `synth = filtered_noise`、`ui.click`/`touchdown` 等一次性音效**不配**兜底（一次性音效程序化很难听，等素材即可）。
- 种子：由 cue 名哈希 + 声部实例号派生并写进 `--audio-log`，同一场景两次运行的合成结果逐字节一致（离线渲染可回归）。
- 性能口径（设计目标，实施后实测记录）：实时发动机每声部约 3 路噪声 + 3 个双二阶 + 若干乘加，48 kHz 下每声部 ≪ 1% 单核；8 台并发仍可忽略。
- 与素材的关系：程序化合成只是"没有素材也能出声、且随工况连续变化"的兜底/首选；以后想要更真实，直接把文件放进 `data/audio/sfx/engine_loop_1.ogg` 就把 `auto` 的引擎换成素材（想强制保持程序化就写 `source = synth`）。

---

## 4. Viewer 接线

### 4.1 `TSP.Viewer/Audio/`（新增文件）

- `GameAudio.cs`：持有 `AudioEngine`；`Update(dt, frameState)`；一组命名事件（`PlayUiClick` / `PlayStage` / `PlayDecouple(pos)` / `UpdateEngines(...)` / `PlayImpact(...)` / `PlayTouchdown(...)` / `PlaySplash(...)` / `PlayDialogue(...)`）；`Dispose()`。
- `AmbienceDirector.cs`：算 §3.6 四个权重；`MusicDirector` 只需一个 `SetContext(flight|vab)`。
- `AudioSettingsStore.cs`：读写 `saves/settings.cfg` 的 `AUDIO` 节（`TSP.Core.Data.ConfigNode`；缺文件 = 默认值）。
- `SubtitleState`：给 HUD 读的当前对白行。
- `Update` 调用点：主循环帧内状态都算完之后（`extract` 提取之前），以及 VAB 整帧分支里（`vab` 床 + VAB 音乐）。

### 4.2 事件 → cue（初版映射；缺文件即静音，不改代码）

| 游戏事件 | 现有钩子位置（`Program.cs` 等） | cue id（总线） |
| --- | --- | --- |
| 按空格触发分级 | `stageRequested` 被消费、`vessel.ActivateNextStage()` 处 | `ui.stage`（Sfx）+ 分离环 `decouple`（Sfx, 3D） |
| 分离环触发 | `SeparateFiredDecouplers(fired, time)` | `decouple`（每次触发一条，位置 = 分离环世界位置）+ `decouple_blast`（一次性） |
| 点火 / 熄火 | 每帧逐台发动机 `EffectiveThrottle` 0↔>0 的边沿（与 `SetVesselPlume` 同一遍历，`Assembly.Engines[i]`） | `engine_ignite`（一次性, 3D）；循环 `engine_loop`（key = `vesselId:engineIndex`；**默认走 `engine_rocket` 实时合成**，有素材则用素材） |
| 发动机循环参数 | 每帧同一遍历 | 传给声部的参数：`throttle = Combustion × EffectiveThrottle`、`pitch = base × (0.85 + 0.3·Combustion)`、`pressure = 该船处大气压比`（与尾焰 `AtmosphericPressure` 同口径）；位置 = `EngineMount.NozzlePosition` 的世界点（3D） |
| 船-船碰撞 | `collisionWorld.ContactFrames > collisionSeenContactFrames` 处 | `impact`（3D；强度由接近速度 → 音量/音高，`minInterval` 防连响） |
| 着陆 / 触地 | `lastGroundState` 变化处 | `touchdown`（Sfx；强度按接触速度） |
| 落水 | `vessel` 入水状态变化处（`_inWater`） | `splash`（Sfx） |
| 再入 | `vessel.Thermal.EntryStrength` 同源 | 只走 Ambience 床 `reentry`（素材缺失时走 `filtered_noise` 实时合成兜底，强度 → 增益/亮度）；不另做一次性 |
| UI 点击 | 暂停菜单 / SETTINGS 按钮、VAB 顶栏按钮、SAS 按钮命中处 | `ui.click`（Sfx） |
| VAB 拾取 / 吸附确认 / 取消 / 保存 / 读取 / 发射 | `VabSession` 与 VAB 按钮命中处 | `vab.pick` / `vab.snap` / `vab.cancel` / `vab.save` / `vab.load` / `vab.launch` |
| 进 VAB / 从 VAB 回飞行 | `vabActive` 切换处 | 音乐上下文 `vab` ↔ `flight` |
| 暂停菜单开 / 关 | `menuOpen` 变化 | 只 duck（不播声） |
| 对话行 | 新 API `gameAudio.PlayDialogue(cueId, priority, interrupt)`（当前仅 `--audio-test` 调用） | 任意 `voice` 总线 cue |

### 4.3 设置与 UI

- `AudioSettings`：`Master, Music, Sfx, Ambience, Voice ∈ [0,1]` + `Muted`；改值即时写原子变量，不需重建引擎。
- ESC → SETTINGS 加分页：`GAMEPLAY | AUDIO`。现有三项（预测段数 / AN-DN / AA）留 GAMEPLAY 页；AUDIO 页 5 行 `- 值 +`（步进 10%，显示百分比）+ `MUTE` 开关。沿用 `PauseMenuButton` 风格、纯 ASCII 文案（ImGui 默认字体只有 ASCII），面板 380×520 尺寸不变。
- 存盘：`saves/settings.cfg` 的 `AUDIO` 节（`/saves/` 已 gitignore；缺省：Master 0.8、Music 0.6、Sfx 0.8、Ambience 0.7、Voice 0.9、Muted 0）；BACK / 退出时只在有变化时写回。

### 4.4 启动开关（加进 §5 开关表）

| 开关 | 作用 |
| --- | --- |
| `--no-audio` | 不打开设备（Null 输出，主线程调用照常、不出声）；截图 / CI / 无声卡环境 |
| `--mute` | 打开设备但主增益为 0（调试） |
| `--audio-log` | 每次触发 / 切歌 / 换床 / 抢占写 `[audio] …` info 日志 |
| `--audio-test` | 脚本化自检（§6），日志 `[audio-test] … PASS/FAIL` |
| `--audio-render <wav>` | 不依赖设备，用离线混音器把自检脚本渲染成 WAV（`--audio-render-seconds`，默认 8 s） |

---

## 5. 文件清单

**新增**
- `src/TSP.Audio/`（约 20 个文件）：
  - 数据与加载：`AudioFormat.cs`、`PcmClip.cs`、`StreamClip.cs`、`AudioCue.cs`、`SoundBank.cs`（扫描 + cfg + 解码编排）、`AudioSettings.cs`
  - 解码：`Decoders/WavDecoder.cs`、`Decoders/SdlDecoder.cs`、`Decoders/Resampler.cs`
  - **程序化合成**：`Synth/NoiseSource.cs`、`Synth/Biquad.cs`、`Synth/Lfo.cs`、`Synth/SynthRecipe.cs`（配方枚举/参数/种子）、`Synth/EngineRocketSynth.cs`、`Synth/FilteredNoiseSynth.cs`、`Synth/BakedSynthLoop.cs`（预烘循环生成 + 无缝叠头）
  - 混音：`Mixer/AudioEngine.cs`（门面 + Update + 开关）、`Mixer/MixerCore.cs`（块渲染 / 声部池 / 总线 / 限幅 / 合成声部分派）、`Mixer/Voice.cs`、`Mixer/MusicPlayer.cs`、`Mixer/AmbienceRack.cs`、`Mixer/DialoguePlayer.cs`、`Mixer/Ducker.cs`、`Mixer/Spatial.cs`、`Mixer/CommandRing.cs`
  - 输出：`Output/IAudioOutput.cs`、`Output/OpenAlOutput.cs`、`Output/NullOutput.cs`、`Output/AudioThread.cs`
- `src/TSP.Viewer/Audio/`：`GameAudio.cs`、`AmbienceDirector.cs`、`AudioSettingsStore.cs`、`SubtitleState.cs`
- `tests/TSP.Audio.Smoke/`：普通 Exe、退出码 0 = 全过（照 `tests/TSP.Render.Smoke` 的形状；无设备、无原生依赖，只用托管 WAV 解码 + 离线混音器）
- `data/audio/audio.cfg`（示例/默认值：`CUE`、`PLAYLIST`、`SYNTH` 块，不含二进制）
- `docs/audio/0001-audio-system-plan.md`（本文件）

**修改**
- `src/TSP.Viewer/Program.cs`（事件钩子、AUDIO 设置分页、开关解析、帧内 `Update`、收尾 `Dispose`）
- `src/TSP.Viewer/TSP.Viewer.csproj`（引用 `TSP.Audio`）
- `TSP.slnx`（加 `TSP.Audio` 与 `TSP.Audio.Smoke`）
- `.gitignore`（补 `*.flac` 等音频扩展名）
- `scripts/run-tests.cmd`（把 Audio.Smoke 并列跑）
- `AGENTS.md`（新 §3.16 音频系统、§4 SETTINGS 分页、§5 开关表）、`docs/decision-log.md`

---

## 6. 测试与验收

**`tests/TSP.Audio.Smoke`（离线、确定性；用代码生成临时 WAV：正弦 / 方波 / 静音，写到 `_scratch` 下可写目录）**
1. WAV 解码：16/24/float、单/双声道的采样值与长度正确；44.1k → 48k 重采样后过零点数 ≈ 频率。
2. 混音：单声部输出 = clip × gain；N 个声部叠加 = 线性和；播完自动释放；循环无缝回绕（跨界样本连续）。
3. 声部池：满槽抢最低优先级（旧声部有短淡出）；`maxInstances` / `minInterval` 生效；过期句柄 no-op。
4. 淡入淡出与平滑：起停无阶跃（相邻样本差 < 阈值）；权重 → 增益按时间常数收敛。
5. 总线 / duck：voice 活动后 music 增益在 attack 后乘 duck 系数，release 后恢复；菜单 duck 同理。
6. BGM：交叉淡化期间 A 减 B 增、总功率近似恒定；曲终自动下一首并回绕。
7. 限幅：过载混合输出有界且不硬削。
8. 缺失 / 损坏文件：扫描跳过并报错，不影响其他 cue；0 个音频文件时整条命令序列不崩（引擎等走 `synth` 兜底仍有输出）。
9. 离线渲染确定性：固定种子两次渲染字节一致。
10. **程序化合成**：同一配方 + 种子两次生成逐字节一致；`engine_rocket` 在 `throttle=0` 静音、`throttle>0` 有能量且 RMS 随 throttle 单调上升；`pressure` 从 1 → 0 时高频段（> 2 kHz）能量占比单调下降、低频段保持；跨块边界连续（连续 64 块拼接无一阶跳变超过正常噪声峰值）；`filtered_noise` 的 LP/BP/HP 截止频率与输出过零/能量分布符合一阶近似；预烘循环首尾相接处无阶跃；`source=auto` 的"有文件用文件、无文件用配方、缺文件无配方静音"三条规则。

**Viewer 侧（有素材后）**
- `scripts\run-viewer.cmd --audio-log` 核对点火 / 分级 / UI / 切歌 / 换床日志；
- `--audio-render artifacts\audio-test.wav` 离线渲染自检脚本并检查波形/包络（可听）；
- 设置页截图：`--settings --shot artifacts\screenshots\audio-settings.png`（加一个 `--settings-page audio` 调试开关切页）；
- `scripts\run-tests.cmd` 并列跑 Audio.Smoke + 既有 xunit/渲染冒烟。

**"框架做完"的验收定义（没有音频素材时）**：构建通过；Audio.Smoke 全过；Viewer 在 `--no-audio`、默认（无文件，**发动机/风/再入仍有程序化声音**）、放几条临时 WAV 的三种情况下都能正常运行并输出预期日志；`--audio-render` 的离线 WAV 里能看到发动机噪音随油门起落；`saves/settings.cfg` 往返一致。

---

## 7. 实施阶段（每阶段可单独构建 + 验证）

- **S1 内核**：`TSP.Audio` 工程 + 格式 + WAV 解码 + 重采样 + 混音器（声部 / 总线 / 限幅）+ Null/OpenAL 输出 + 音频线程 + 命令环；Smoke 1–4、7。
- **S2 四层**：`SoundBank`（扫描 / 变体 / cfg / 缺失策略）+ `MusicPlayer`（含流式）+ `AmbienceRack` + `DialoguePlayer` + `Ducker` + `Spatial` + SDL 解码（OGG/MP3/FLAC）；Smoke 5–9，**并加入 S2b：程序化合成（§3.10）**——DSP 积木、`engine_rocket`、`filtered_noise`、预烘循环、`source` 规则；Smoke 10。
- **S3 接线**：`GameAudio` + 事件映射 + `AmbienceDirector` + 音乐上下文 + SETTINGS 的 AUDIO 分页 + `settings.cfg` + 启动开关。
- **S4 验收与文档**：`--audio-test` / `--audio-render` / 日志核对 / 设置页截图；更新 `AGENTS.md`、`docs/decision-log.md`；把实测延迟与 CPU 记进文档。

---

## 8. 明确不做（留待以后）

OpenAL EFX / 混响区、HRTF、多普勒、遮挡射线、后置声道；电台/角色 DSP（带通、失真）；按张力的纵向动态配乐（stem 混合）；口型同步；录音/麦克风；字幕本地化；音频资产的 GitHub Releases 线（要发时照 `ui-vN` 的做法另开 `audio-vN` + `manifest` + `fetch-audio.cmd`）。**程序化合成**只做参数化 DSP 配方（噪声 + 滤波器 + 包络），不做物理采样级建模/流体声学仿真，也不做通用可视化节点图。

---

## 9. 要你拍板的点（不回复就按"默认"做）

1. **依赖与后端**：新增 `Ahwoo.Brutal.OpenAl` + `Ahwoo.Brutal.Sdl.Mixer` 两个包（各自动带入原生 dll：`OpenAL32.dll`、`SDL3.dll`、`SDL3_mixer.dll`）。默认接受。
2. **素材目录**：`data/audio/{bgm,sfx,ambience,voice}` 本地目录 + 可选 `audio.cfg`，二进制不入 git；暂不做 Releases 拉取（以后要做照 `ui-vN` 加 `fetch-audio.cmd`）。默认这样。
3. **设置存盘**：新增 `saves/settings.cfg`（`/saves/` 已 gitignore）；ESC SETTINGS 分 `GAMEPLAY | AUDIO` 两页。默认这样。
4. **对话层 V1 边界**：队列 + 优先级打断 + duck + 字幕回调；电台滤波 / 角色效果器 V1 不做。默认这样。
5. **环境床初版四个**（`wind` / `surf` / `reentry` / `vab`）；发动机"大气 / 真空两套采样"V1 不做（先用 pitch/volume 响应），需要的话加到 S2。
6. **程序化音效（§3.10）**：V1 内置两类配方 `engine_rocket`（实时，3 层噪声 + 气压控制高频噼啪）+ `filtered_noise`（噪声 + 滤波器，给风/再入床兜底）；`engine_loop`/`wind`/`reentry` 默认 `source = auto`（有素材用素材，没素材用配方），一次性音效不做程序化兜底。默认这样；想加更多配方（爆炸、分离、海浪合成等）说一声就加。

---

## 10. 落地记录（2027-01-01，按默认拍板实现）

已实现并验证：`src/TSP.Audio` 全部模块（四层混音、程序化合成 `engine_rocket` + `filtered_noise` + 预烘循环、WAV 托管解码、SDL 解码路径、OpenAL 单流输出、离线渲染）、`tests/TSP.Audio.Smoke`（18 项全过）、Viewer 接线（现有发动机循环声 + 点火/分离/碰撞/着陆/落水/UI 点击、风/再入环境床、音乐上下文、AUDIO 设置页 + `saves/settings.cfg`、`--no-audio/--mute/--audio-log/--audio-test/--audio-render/--settings-audio`）。

与计划的偏差 / 简化（均记在 `AGENTS.md` §3.16 的“已知限制”）：
- BGM 未做流式解码（`StreamClip` 未实现）：BGM 轨道和其余素材一样整段解码成 `PcmClip` 常驻；
- `surf` 床已注册但 Viewer 侧权重暂固定 0（缺离岸距离输入）；
- 对话层字幕只暴露 `DialogueActive / CurrentCue / StartFrame`，HUD 字幕条未画；
- 引擎声部用每帧 `EffectiveThrottle`（0..1）与局部气压比驱动合成器，没做单独的点火瞬态包络（`engine_ignite` 一次性音效等素材）；
- 文档 §3.10 中“`filtered_noise` 也可预烘”已实现（`synthBaked = true`），但默认床（wind/reentry）走实时合成。
