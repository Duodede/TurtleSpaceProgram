using System;
using System.Collections.Generic;
using TSP.Core.Numerics;

namespace TSP.Core.Rendering;

/// <summary>
/// 程序化几何。零件、天体、星空全部在这里生成。
///
/// 为什么不用模型文件：现阶段零件就是圆柱、锥体、扁柱，
/// 用参数生成比做 3D 模型快两个数量级，而且改了尺寸不用重新导出。
/// 等美术风格定型、零件真的需要倒角与细节时，再换成 glTF。
///
/// 坐标约定：所有几何沿 +Y 轴，底面在 y = 0，顶面在 y = length。
/// 装配体从下往上堆零件，正好对上。
/// </summary>
public static class ProceduralMesh
{
    /// <summary>
    /// 圆柱 / 截头锥。bottomRadius == topRadius 就是圆柱，topRadius == 0 就是尖锥。
    /// </summary>
    public static MeshData Cylinder(
        float bottomRadius,
        float topRadius,
        float length,
        int segments,
        Float3 color,
        bool caps = true)
    {
        if (segments < 3) throw new ArgumentOutOfRangeException(nameof(segments));
        if (length <= 0f) throw new ArgumentOutOfRangeException(nameof(length));

        var vertices = new List<MeshVertex>();
        var indices = new List<int>();

        // 侧面法线要沿母线倾斜，否则圆锥看起来像被压扁的圆柱。
        // 母线从 (rBottom, 0) 到 (rTop, L)，切线 (Δr, L)，
        // 法线取垂直方向：(L, −Δr) —— 径向分量 L，轴向分量 rBottom − rTop。
        float radialPart = length;
        float axialPart = bottomRadius - topRadius;

        for (int i = 0; i <= segments; i++)
        {
            float angle = MathF.Tau * i / segments;
            float cos = MathF.Cos(angle);
            float sin = MathF.Sin(angle);

            var outward = new Float3(cos * radialPart, axialPart, sin * radialPart).Normalized;

            vertices.Add(new MeshVertex(
                new Float3(cos * bottomRadius, 0f, sin * bottomRadius),
                outward,
                color));

            vertices.Add(new MeshVertex(
                new Float3(cos * topRadius, length, sin * topRadius),
                outward,
                color));
        }

        for (int i = 0; i < segments; i++)
        {
            int b0 = i * 2;
            int t0 = b0 + 1;
            int b1 = (i + 1) * 2;
            int t1 = b1 + 1;

            indices.Add(b0); indices.Add(t0); indices.Add(t1);
            indices.Add(b0); indices.Add(t1); indices.Add(b1);
        }

        if (caps)
        {
            AddCap(vertices, indices, bottomRadius, 0f, -1f, segments, color, flip: true);
            AddCap(vertices, indices, topRadius, length, 1f, segments, color, flip: false);
        }

        return new MeshData(vertices.ToArray(), indices.ToArray());
    }

    /// <summary>圆形端盖。半径为零（尖锥）时跳过。</summary>
    private static void AddCap(
        List<MeshVertex> vertices,
        List<int> indices,
        float radius,
        float height,
        float normalSign,
        int segments,
        Float3 color,
        bool flip)
    {
        if (radius <= 1e-6f) return;

        var normal = new Float3(0f, normalSign, 0f);
        int center = vertices.Count;
        vertices.Add(new MeshVertex(new Float3(0f, height, 0f), normal, color));

        for (int i = 0; i <= segments; i++)
        {
            float angle = MathF.Tau * i / segments;
            vertices.Add(new MeshVertex(
                new Float3(MathF.Cos(angle) * radius, height, MathF.Sin(angle) * radius),
                normal,
                color));
        }

        for (int i = 0; i < segments; i++)
        {
            int a = center + 1 + i;
            int b = center + 2 + i;

            indices.Add(center);
            if (flip)
            {
                indices.Add(b);
                indices.Add(a);
            }
            else
            {
                indices.Add(a);
                indices.Add(b);
            }
        }
    }

    /// <summary>
    /// 内部空心的薄壁圆柱（级间段罩）：外壁朝外、内壁朝内，上下各一个圆环端面。
    /// 外径/内径同轴，沿 +Y，底面在 y = 0。
    /// </summary>
    public static MeshData HollowCylinder(
        float outerRadius,
        float innerRadius,
        float length,
        int segments,
        Float3 color)
    {
        if (segments < 3) throw new ArgumentOutOfRangeException(nameof(segments));
        if (length <= 0f) throw new ArgumentOutOfRangeException(nameof(length));
        if (outerRadius <= 0f) throw new ArgumentOutOfRangeException(nameof(outerRadius));
        if (innerRadius <= 1e-5f)
            return Cylinder(outerRadius, outerRadius, length, segments, color);
        if (innerRadius >= outerRadius)
            throw new ArgumentOutOfRangeException(nameof(innerRadius));

        var vertices = new List<MeshVertex>();
        var indices = new List<int>();

        // 外壁：法线朝外（与 Cylinder 的侧面同绕序）。
        int outerStart = vertices.Count;
        for (int i = 0; i <= segments; i++)
        {
            float angle = MathF.Tau * i / segments;
            float cos = MathF.Cos(angle);
            float sin = MathF.Sin(angle);
            var outward = new Float3(cos, 0f, sin);
            vertices.Add(new MeshVertex(new Float3(cos * outerRadius, 0f, sin * outerRadius), outward, color));
            vertices.Add(new MeshVertex(new Float3(cos * outerRadius, length, sin * outerRadius), outward, color));
        }

        for (int i = 0; i < segments; i++)
        {
            int b0 = outerStart + (i * 2);
            int t0 = b0 + 1;
            int b1 = b0 + 2;
            int t1 = b1 + 1;
            indices.Add(b0); indices.Add(t0); indices.Add(t1);
            indices.Add(b0); indices.Add(t1); indices.Add(b1);
        }

        // 内壁：法线朝内（指向轴线），绕序与外面相反，从罩内看才是正面。
        int innerStart = vertices.Count;
        for (int i = 0; i <= segments; i++)
        {
            float angle = MathF.Tau * i / segments;
            float cos = MathF.Cos(angle);
            float sin = MathF.Sin(angle);
            var inward = new Float3(-cos, 0f, -sin);
            vertices.Add(new MeshVertex(new Float3(cos * innerRadius, 0f, sin * innerRadius), inward, color));
            vertices.Add(new MeshVertex(new Float3(cos * innerRadius, length, sin * innerRadius), inward, color));
        }

        for (int i = 0; i < segments; i++)
        {
            int b0 = innerStart + (i * 2);
            int t0 = b0 + 1;
            int b1 = b0 + 2;
            int t1 = b1 + 1;
            indices.Add(b0); indices.Add(t1); indices.Add(t0);
            indices.Add(b0); indices.Add(b1); indices.Add(t1);
        }

        // 上下圆环端面：每个扇区是两个四边形（内环点 + 外环点）。
        int bottomOuter = vertices.Count;
        for (int i = 0; i <= segments; i++)
        {
            float angle = MathF.Tau * i / segments;
            float cos = MathF.Cos(angle);
            float sin = MathF.Sin(angle);
            vertices.Add(new MeshVertex(new Float3(cos * outerRadius, 0f, sin * outerRadius), new Float3(0f, -1f, 0f), color));
            vertices.Add(new MeshVertex(new Float3(cos * innerRadius, 0f, sin * innerRadius), new Float3(0f, -1f, 0f), color));
        }

        for (int i = 0; i < segments; i++)
        {
            int oa = bottomOuter + (i * 2);
            int ia = oa + 1;
            int ob = oa + 2;
            int ib = oa + 3;
            indices.Add(oa); indices.Add(ib); indices.Add(ia);
            indices.Add(oa); indices.Add(ob); indices.Add(ib);
        }

        int topOuter = vertices.Count;
        for (int i = 0; i <= segments; i++)
        {
            float angle = MathF.Tau * i / segments;
            float cos = MathF.Cos(angle);
            float sin = MathF.Sin(angle);
            vertices.Add(new MeshVertex(new Float3(cos * outerRadius, length, sin * outerRadius), new Float3(0f, 1f, 0f), color));
            vertices.Add(new MeshVertex(new Float3(cos * innerRadius, length, sin * innerRadius), new Float3(0f, 1f, 0f), color));
        }

        for (int i = 0; i < segments; i++)
        {
            int oa = topOuter + (i * 2);
            int ia = oa + 1;
            int ob = oa + 2;
            int ib = oa + 3;
            indices.Add(oa); indices.Add(ia); indices.Add(ib);
            indices.Add(oa); indices.Add(ib); indices.Add(ob);
        }

        return new MeshData(vertices.ToArray(), indices.ToArray());
    }

    /// <summary>
    /// UV 球。法线就是归一化后的位置，所以顶点可以共享——
    /// 一个 32×64 的球只要 2145 个顶点，独立顶点版本会到一万六千多。
    /// </summary>
    public static MeshData Sphere(float radius, int rings, int segments, Float3 color)
        => Sphere(radius, rings, segments, _ => color);

    /// <summary>
    /// 按方向取色的球。用于地图视图的星球贴图：把等距圆柱彩色图按顶点方向
    /// 采样后烘进顶点色，不需要给顶点格式加 UV、也不需要额外纹理绑定。
    ///
    /// 为什么采样在 CPU 而不是着色器：顶点格式只有 position/normal/color，
    /// 加 UV 与 sampler 要动管线、绑定与描述符；而地图视图看的是整颗球，
    /// 几万顶点的分辨率足够了。近地面的细节交给 LOD 地形（它有自己的着色器）。
    /// </summary>
    /// <param name="shade">方向 → 颜色。方向是单位向量（球面坐标）。</param>
    public static MeshData Sphere(float radius, int rings, int segments, Func<Double3, Float3> shade)
    {
        ArgumentNullException.ThrowIfNull(shade);

        if (rings < 2) throw new ArgumentOutOfRangeException(nameof(rings));
        if (segments < 3) throw new ArgumentOutOfRangeException(nameof(segments));

        var vertices = new MeshVertex[(rings + 1) * (segments + 1)];

        for (int r = 0; r <= rings; r++)
        {
            float v = (float)r / rings;
            float latitude = -MathF.PI * 0.5f + MathF.PI * v;
            float cosLat = MathF.Cos(latitude);
            float sinLat = MathF.Sin(latitude);

            for (int s = 0; s <= segments; s++)
            {
                float u = (float)s / segments;
                float longitude = MathF.Tau * u;

                var unit = new Float3(cosLat * MathF.Cos(longitude), sinLat, cosLat * MathF.Sin(longitude));

                Float3 tint = shade(new Double3(unit.X, unit.Y, unit.Z));

                vertices[r * (segments + 1) + s] = new MeshVertex(unit * radius, unit, tint);
            }
        }

        var indices = new int[rings * segments * 6];
        int cursor = 0;

        for (int r = 0; r < rings; r++)
        {
            for (int s = 0; s < segments; s++)
            {
                int a = r * (segments + 1) + s;
                int b = a + 1;
                int c = (r + 1) * (segments + 1) + s;
                int d = c + 1;

                indices[cursor++] = a; indices[cursor++] = c; indices[cursor++] = d;
                indices[cursor++] = a; indices[cursor++] = d; indices[cursor++] = b;
            }
        }

        return new MeshData(vertices, indices);
    }
}
