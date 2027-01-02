using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
using BepuPhysics.Collidables;
using BepuUtilities.Memory;
using TSP.Core.Numerics;
using TSP.Core.Terrain;
using TSP.Core.World;

namespace TSP.Core.Physics;

/// <summary>
/// 航天中心建筑网格碰撞体（<c>data/models/space-center/colliders.bin</c>，由
/// <c>tools/blender/space_center.py</c> 的 <c>export_colliders()</c> 在导出 glTF 时一起写出）。
///
/// 每个建筑模块保存一份**模块本地**三角网格（Blender 轴：+X 东 / +Y 北 / +Z 天顶，米）。
/// <see cref="BepuContactWorld"/> 在重建地面碰撞网格时按 <see cref="SpaceCenterSite.Modules"/>
/// 把全部模块摆到场地坐标、再转进 Bepu 的求解器局部系，作为一张静态三角网格加入仿真。
///
/// 绕序：导出的是渲染网格（从外侧看逆时针，法线朝外）。Bepu 的三角形**正面在
/// (b−a)×(c−a) 的反方向**（见 <c>BepuContactWorld</c> 地形网格的注释），所以这里把每个三角形
/// 反转成 (a, c, b) 写入——这样碰撞面正好在“渲染能看到的那一侧”，从任何可见方向都撞得到，
/// 不会出现只看得见却穿过去的情况。roads 的贴地路面带与旗面（布）不导出。
/// </summary>
public sealed class SpaceCenterColliderSet
{
    private const int MaxVerticesPerModule = 4_000_000;
    private const int MaxTrianglesPerModule = 8_000_000;
    private const int TotalTriangleCeiling = 60_000_000;

    private sealed class ModuleMesh
    {
        public required float[] Positions;   // 3 floats per vertex, module-local axes (x east, y north, z up)
        public required int[] Indices;       // 3 ints per triangle
        public int TriangleCount => Indices.Length / 3;
    }

    private readonly Dictionary<string, ModuleMesh> _modules;
    private readonly Dictionary<string, (Vector3 Min, Vector3 Max)> _moduleBounds = new(StringComparer.Ordinal);

    private SpaceCenterColliderSet(Dictionary<string, ModuleMesh> modules)
    {
        _modules = modules;
        int localTris = 0;
        foreach (ModuleMesh m in modules.Values)
            localTris += m.TriangleCount;
        LocalTriangleCount = localTris;
    }

    /// <summary>已加载的模块数量。</summary>
    public int ModuleCount => _modules.Count;

    /// <summary>模块本地三角总数（不含摆位复用）。</summary>
    public int LocalTriangleCount { get; }

    /// <summary>按 <see cref="SpaceCenterSite.Modules"/> 摆位后的三角总数（写入 Bepu 静态网格的数量）。</summary>
    public int PlacedTriangleCount { get; private set; }

    /// <summary>
    /// 读取碰撞网格文件。文件缺失或损坏时返回 null 并（若给了 <paramref name="log"/>）记录原因，
    /// 调用方退回到“只有地形”的旧碰撞行为。
    /// </summary>
    public static SpaceCenterColliderSet? TryLoad(string path, Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            log?.Invoke($"[space-center] 未找到碰撞网格 '{path}'，建筑不参与碰撞（tools/blender/space_center.py 可重建）");
            return null;
        }

        try
        {
            using FileStream fs = File.OpenRead(path);
            using var reader = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false);
            byte[] magic = reader.ReadBytes(4);
            if (magic.Length != 4 || magic[0] != (byte)'T' || magic[1] != (byte)'S' || magic[2] != (byte)'P' || magic[3] != (byte)'C')
                throw new InvalidDataException("magic 不是 TSPC");
            uint version = reader.ReadUInt32();
            if (version != 1)
                throw new InvalidDataException($"不支持的版本 {version}");
            uint moduleCount = reader.ReadUInt32();
            if (moduleCount == 0 || moduleCount > 64)
                throw new InvalidDataException($"模块数量异常 {moduleCount}");

            var modules = new Dictionary<string, ModuleMesh>(StringComparer.Ordinal);
            for (uint mi = 0; mi < moduleCount; mi++)
            {
                ushort nameLen = reader.ReadUInt16();
                if (nameLen == 0 || nameLen > 64)
                    throw new InvalidDataException($"模块名长度异常 {nameLen}");
                string name = Encoding.UTF8.GetString(reader.ReadBytes(nameLen));
                uint vertexCount = reader.ReadUInt32();
                uint triCount = reader.ReadUInt32();
                if (vertexCount == 0 || vertexCount > MaxVerticesPerModule || triCount == 0 || triCount > MaxTrianglesPerModule)
                    throw new InvalidDataException($"模块 {name} 的顶点/三角数量异常 ({vertexCount}/{triCount})");

                int floatCount = checked((int)vertexCount * 3);
                byte[] rawVerts = reader.ReadBytes(checked(floatCount * 4));
                if (rawVerts.Length != floatCount * 4)
                    throw new EndOfStreamException($"模块 {name} 顶点数据不完整");
                float[] positions = new float[floatCount];
                Buffer.BlockCopy(rawVerts, 0, positions, 0, rawVerts.Length);

                int indexCount = checked((int)triCount * 3);
                byte[] rawIdx = reader.ReadBytes(checked(indexCount * 4));
                if (rawIdx.Length != indexCount * 4)
                    throw new EndOfStreamException($"模块 {name} 索引数据不完整");
                int[] indices = new int[indexCount];
                Buffer.BlockCopy(rawIdx, 0, indices, 0, rawIdx.Length);
                for (int i = 0; i < indices.Length; i++)
                {
                    if ((uint)indices[i] >= vertexCount)
                        throw new InvalidDataException($"模块 {name} 存在越界索引 {indices[i]}");
                }

                modules[name] = new ModuleMesh { Positions = positions, Indices = indices };
            }

            var set = new SpaceCenterColliderSet(modules);
            foreach (KeyValuePair<string, ModuleMesh> kv in modules)
            {
                float[] p = kv.Value.Positions;
                var min = new Vector3(float.PositiveInfinity);
                var max = new Vector3(float.NegativeInfinity);
                for (int i = 0; i + 2 < p.Length; i += 3)
                {
                    var v = new Vector3(p[i], p[i + 1], p[i + 2]);
                    min = Vector3.Min(min, v);
                    max = Vector3.Max(max, v);
                }
                if (min.X <= max.X)
                    set._moduleBounds[kv.Key] = (min, max);
            }
            long placed = 0;
            foreach (SpaceCenterSite.SiteModule placement in SpaceCenterSite.Modules)
            {
                if (modules.TryGetValue(placement.Module, out ModuleMesh? mesh))
                    placed += mesh.TriangleCount;
            }
            if (placed > TotalTriangleCeiling)
                throw new InvalidDataException($"摆位后的碰撞三角数过大 {placed}");
            set.PlacedTriangleCount = (int)placed;
            return set;
        }
        catch (Exception ex)
        {
            log?.Invoke($"[space-center] 碰撞网格读取失败：{ex.Message}（建筑不参与碰撞）");
            return null;
        }
    }

    /// <summary>取某模块的三角数量；模块不存在时返回 0。</summary>
    internal int GetModuleTriangleCount(string module)
        => _modules.TryGetValue(module, out ModuleMesh? mesh) ? mesh.TriangleCount : 0;

    /// <summary>取某模块在自身局部坐标里的轴对齐包围盒（裁剪与中距盒代理用）。</summary>
    internal bool TryGetModuleBounds(string module, out Vector3 min, out Vector3 max)
    {
        if (_moduleBounds.TryGetValue(module, out (Vector3 Min, Vector3 Max) bounds))
        {
            min = bounds.Min;
            max = bounds.Max;
            return true;
        }
        min = default;
        max = default;
        return false;
    }

    /// <summary>
    /// 把某模块的三角形写进 <paramref name="destination"/>（模块本地坐标、float32）。
    /// 绕序反转为 (a, c, b)：Bepu 的正面在 (b−a)×(c−a) 的反方向，反转后碰撞面落在渲染可见的一侧。
    /// 返回写入数量（等于该模块的三角形数）。
    /// </summary>
    internal int FillModuleTriangles(string module, Buffer<Triangle> destination)
    {
        if (!_modules.TryGetValue(module, out ModuleMesh? mesh) || destination.Length < mesh.TriangleCount)
            return 0;

        float[] pos = mesh.Positions;
        int[] idx = mesh.Indices;
        int written = 0;
        for (int t = 0; t < idx.Length; t += 3)
        {
            Vector3 a = Vertex(pos, idx[t]);
            Vector3 b = Vertex(pos, idx[t + 1]);
            Vector3 c = Vertex(pos, idx[t + 2]);
            destination[written++] = new Triangle(a, c, b);
        }
        return written;
    }

    private static Vector3 Vertex(float[] positions, int vertexIndex)
    {
        int o = vertexIndex * 3;
        return new Vector3(positions[o], positions[o + 1], positions[o + 2]);
    }
}
