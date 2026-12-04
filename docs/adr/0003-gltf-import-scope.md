# 0003. glTF 导入只做静态子集

- 状态：已接受
- 日期：2026-12-04

## 背景

渲染器需要从文件读模型，而不是继续在代码里拼几何。glTF 2.0 是事实标准，BRUTAL 自带 `Brutal.Gltf`（`GltfLoader` + 生成的 schema 类型），没必要自己写解析器。

## 决策

用 `GltfLoader` 读文件，自己写一层 `GltfImporter` 做映射，**只支持静态子集**：

- 网格：索引三角网格，位置 / 法线 / UV0；一个 primitive 对应一个 `MeshData`
- 材质：金属度-粗糙度（baseColorFactor + baseColor 贴图、metallic/roughness 因子 + 贴图、emissiveFactor）
- 节点：层级遍历 + TRS 或矩阵，展开成扁平 `SceneObject` 数组（符合「无场景图」的约定）
- 贴图：bufferView 内嵌或相对 URI，解码走 Stb

**明确不支持**（遇到就跳过或忽略，不报错）：蒙皮、动画、morph target、Draco 压缩、稀疏 accessor、多 UV 通道、KHR 材质扩展、sampler 各自的过滤/包裹设置（全局共用一个采样器）。

## 理由

- 每加一个特性都要在渲染器侧有对应的消费方；现在没有蒙皮/动画系统，导入了也没人用。
- 支持范围写死成"静态子集"，比"尽力而为"更容易判断问题出在资产还是代码。
- 采样器共用是为了先不引入 per-texture sampler 的生命周期管理；采样参数对当前画面影响很小。

## 后果

- 遇到带蒙皮的资产，网格仍能导入，但会以静止姿态显示。
- 多套 UV 的资产只能用第一套。
- 贴图包裹模式与过滤（wrapS/wrapT/minFilter/magFilter）已按 glTF sampler 映射到每张贴图；各向异性是设备级开关，目前统一 8×。
- mip 链在 CPU 上用 2×2 盒式滤波生成（在编码值上滤波，是常见近似）；纹理再大就该换成 GPU blit 或离线烘焙。
- `assets/models/test_cube.gltf` 由 `tools/GltfFixture` 生成，是回归测试与画面演示共用的固定资产；改它要改生成器再重跑。
