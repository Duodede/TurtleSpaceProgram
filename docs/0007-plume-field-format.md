# 0007. 尾焰场资产格式（`.plumefield`）

- 状态：**已废弃（历史记录，2026-12-13）**。烘焙场分支已随求解器成为唯一路径而删除，`tools/PlumeBake` 与 `assets/textures/plumes/*.plumefield` 均不再存在，本文只描述曾经用过的格式，不是任何一侧的契约。
- 日期：2026-12-10
- 关联：ADR-0006（尾焰重构）、ADR-0009 §11.10（删除记录）

历史上由 `tools/PlumeBake` 写、`ProjectTurtle.Render` 读，两侧改动需同步改本文件；该管线已删除，以下内容仅供追溯。

## 1. 用途

一张**轴对称**尾焰场切片：给定环境气压，描述喷流在 `(轴向 x, 径向 r)` 平面上的密度比、温度与马赫数。运行期把它当作纹理采样，替代现在逐像素解算的解析场。

之所以按**环境气压**切片、而不是把气压当连续参数：射流形态由 `Π = p_e/p_a` 决定，它对 `p_a` 是强非线性的（超压膨胀 ↔ 过压收缩），线性插值只在相邻切片间成立，所以切片按 `log10(p_a)` 等间隔铺开。

## 2. 字节布局（全部小端，无对齐填充）

### 2.1 文件头（32 B）

| 偏移 | 类型 | 字段 | 说明 |
| --- | --- | --- | --- |
| 0 | `char[4]` | magic | 固定 `PTFL` |
| 4 | `uint16` | version | 当前 `1` |
| 6 | `uint16` | layerCount | 切片数，`1..32` |
| 8 | `uint16` | width | 轴向采样数（≥2） |
| 10 | `uint16` | height | 径向采样数（≥2） |
| 12 | `uint32` | reserved | 0 |
| 16 | `float32` | axialExtentRef | 参考轴向长度（米），仅用于校验 |
| 20 | `float32` | radialExtentRef | 参考径向长度（米） |
| 24 | `float32` | reserved | 0 |
| 28 | `uint32` | reserved | 0 |

### 2.2 切片头（每层 48 B，紧随文件头连续排列）

| 类型 | 字段 | 说明 |
| --- | --- | --- |
| `float32` | ambientPressure | 该切片的环境气压，Pa（真空切片用 1.0） |
| `float32` | ambientDensity | 该切片的环境密度，kg/m³ |
| `float32` | exitPressure | 喷口静压，Pa |
| `float32` | exitRadius | 喷口半径，m |
| `float32` | exitVelocity | 喷口速度，m/s |
| `float32` | exitTemperature | 喷口静温，K |
| `float32` | lengthScale | 轴向采样窗口长度，m |
| `float32` | radiusScale | 径向采样窗口半径，m |
| `float32` | machDiskPosition | 马赫盘站位（距喷口），m；无则 0 |
| `float32` | machDiskRadius | 马赫盘半径，m；无则 0 |
| `float32` | gamma | 比热比 |
| `float32` | reserved | 0 |

**切片按 `ambientPressure` 降序排列**（海平面在前、真空在后），运行期据此二分查找。

### 2.3 体数据

紧跟全部切片头之后，按切片顺序连续存放：

```
for layer in 0..layerCount-1:
    for y in 0..height-1:          # 径向
        for x in 0..width-1:       # 轴向
            texel: 4 × float32 = 16 B
```

`texel = ( densityRatio, temperatureK, mach, reserved )`

- `densityRatio` = 局部密度 / 喷口密度，**含环境气体**（远场是 `ρ_a/ρ_e`，不是 0）。着色器靠温度通道压掉环境（`T<800 K` 几乎不发光），所以不需要在烘焙时扣背景。
- `temperatureK` = 静温，开尔文。
- `mach` = 马赫数，用于诊断与可选的激波高亮。
- `reserved` = 0。

采样点映射：

```
x_m = (x + 0.5) / width  * lengthScale
r_m = (y + 0.5) / height * radiusScale
```

第 0 行是**轴线**（`r = 0`），第 `height-1` 行是最外层。轴向 `x_m = 0` 是喷口出口平面。

单层大小：`width * height * 16` B。`256 × 128` → 512 KB/层；8 层 ≈ 4 MB，符合 AGENTS「单个二进制资产 ≤ 10 MB」。

## 3. 运行期约定

- 上传为 `R16G16B16A16_SFLOAT` 的 **2D array 纹理**（宽 = width，高 = height，层 = layerCount），`ClampToEdge`，线性过滤。
- **2D array 不做层间插值**：按 `log10(p_a)` 定位相邻两层，各采一次再手工 `mix`，权重夹在 `[0,1]`。
- 超出 `radiusScale` 或 `lengthScale` 的采样点返回 0（采样前判边界，不依赖 clamp 的拉伸）。
- 字段单位是**米**，但渲染坐标是**相机相对**；世界→相机相对的换算仍然只在 `RenderExtract` 一处做。

## 4. 不变量（冒烟要测）

1. magic/version/尺寸自洽，`layerCount` 与文件长度匹配；
2. 每层 `lengthScale > 0`、`radiusScale > 0`、`exitRadius > 0`；
3. `ambientPressure` 严格降序；
4. 所有 texel 有限（无 NaN/Inf），`densityRatio ≥ 0`，`temperatureK ≥ 0`；
5. 同一输入两次烘焙字节一致（确定性）。
