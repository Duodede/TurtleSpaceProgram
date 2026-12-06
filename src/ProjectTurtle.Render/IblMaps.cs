using Brutal.Numerics;

namespace ProjectTurtle.Render;

/// <summary>
///     The split-sum BRDF LUT, integrated on the CPU at startup (64x64 with 128 samples: microseconds of work).
///     <para>
///         Everything else image based lighting needs — the procedural sky, the diffuse irradiance map and the
///         roughness-prefiltered specular chain — is baked on the GPU by <c>VulkanRenderer.BakeIbl</c>. The sky
///         function lives in <see cref="ShaderSources" /> so the bake and the background pass share it.
///     </para>
/// </summary>
public static class IblMaps
{
    private const float Pi = MathF.PI;

    private const int LutWidth = 64;
    private const int LutHeight = 64;
    private const int LutSamples = 128;

    /// <summary>Builds the split-sum environment BRDF lookup table, as an 8-bit linear data texture.</summary>
    public static TextureSource CreateBrdfLut()
    {
        var pixels = new byte[LutWidth * LutHeight * 4];

        for (var y = 0; y < LutHeight; y++)
        for (var x = 0; x < LutWidth; x++)
        {
            var nDotV = MathF.Max((x + 0.5f) / LutWidth, 1e-3f);
            var roughness = MathF.Max((y + 0.5f) / LutHeight, 1e-3f);
            var integrated = IntegrateBrdf(nDotV, roughness, LutSamples);

            var offset = ((y * LutWidth) + x) * 4;
            pixels[offset + 0] = EncodeLinear(integrated.X);
            pixels[offset + 1] = EncodeLinear(integrated.Y);
            pixels[offset + 2] = 0;
            pixels[offset + 3] = 255;
        }

        // Data, not colour: no sRGB conversion on sample.
        return new TextureSource("ibl-brdf-lut", LutWidth, LutHeight, pixels, TextureSampler.Clamped, false);
    }

    private static float2 IntegrateBrdf(float nDotV, float roughness, int sampleCount)
    {
        var view = new float3(MathF.Sqrt(1.0f - (nDotV * nDotV)), 0, nDotV);
        var normal = new float3(0, 0, 1);

        var scale = 0.0f;
        var bias = 0.0f;

        for (var i = 0; i < sampleCount; i++)
        {
            var xi = Hammersley(i, sampleCount);
            var half = ImportanceSampleGgx(xi, normal, roughness);
            var direction = float3.Normalize((half * (2.0f * float3.Dot(view, half))) - view);

            var nDotL = MathF.Max(direction.Z, 0);
            if (nDotL <= 0)
                continue;

            var nDotH = MathF.Max(half.Z, 0);
            var vDotH = MathF.Max(float3.Dot(view, half), 0);

            var geometry = GeometrySmith(nDotV, nDotL, roughness);
            var visibility = (geometry * vDotH) / MathF.Max(nDotH * nDotV, 1e-4f);
            var fresnel = MathF.Pow(1.0f - vDotH, 5.0f);

            scale += (1.0f - fresnel) * visibility;
            bias += fresnel * visibility;
        }

        return new float2(scale / sampleCount, bias / sampleCount);
    }

    /// <summary>
    ///     Smith visibility for the split-sum environment BRDF. This is the <b>image based</b> parameterisation
    ///     (k = roughness^2 / 2), not the analytic-light one (k = (roughness + 1)^2 / 8): the LUT is only ever
    ///     sampled for indirect specular. Using the analytic k made the LUT fall to almost zero at grazing
    ///     angles, which shaded the silhouette of every metal object as a black rim.
    /// </summary>
    private static float GeometrySchlickGgx(float nDotV, float roughness)
    {
        var k = roughness * roughness * 0.5f;
        return nDotV / ((nDotV * (1.0f - k)) + k);
    }

    private static float GeometrySmith(float nDotV, float nDotL, float roughness) =>
        GeometrySchlickGgx(nDotV, roughness) * GeometrySchlickGgx(nDotL, roughness);

    private static float3 ImportanceSampleGgx(float2 xi, float3 normal, float roughness)
    {
        var a = roughness * roughness;
        var phi = 2.0f * Pi * xi.X;
        var cosTheta = MathF.Sqrt((1.0f - xi.Y) / (1.0f + (((a * a) - 1.0f) * xi.Y)));
        var sinTheta = MathF.Sqrt(MathF.Max(0, 1.0f - (cosTheta * cosTheta)));

        var local = new float3(sinTheta * MathF.Cos(phi), sinTheta * MathF.Sin(phi), cosTheta);
        return TangentToWorld(normal, local);
    }

    /// <summary>Builds an orthonormal frame around <paramref name="normal" /> and maps a local direction into it.</summary>
    private static float3 TangentToWorld(float3 normal, float3 local)
    {
        var up = MathF.Abs(normal.Z) < 0.999f ? new float3(0, 0, 1) : new float3(1, 0, 0);
        var tangent = float3.Normalize(float3.Cross(up, normal));
        var bitangent = float3.Cross(normal, tangent);

        return float3.Normalize((tangent * local.X) + (bitangent * local.Y) + (normal * local.Z));
    }

    private static float2 Hammersley(int index, int count) => new((float)index / count, RadicalInverseVdC((uint)index));

    private static float RadicalInverseVdC(uint bits)
    {
        bits = (bits << 16) | (bits >> 16);
        bits = ((bits & 0x55555555u) << 1) | ((bits & 0xAAAAAAAAu) >> 1);
        bits = ((bits & 0x33333333u) << 2) | ((bits & 0xCCCCCCCCu) >> 2);
        bits = ((bits & 0x0F0F0F0Fu) << 4) | ((bits & 0xF0F0F0F0u) >> 4);
        bits = ((bits & 0x00FF00FFu) << 8) | ((bits & 0xFF00FF00u) >> 8);
        return bits * 2.3283064365386963e-10f;
    }

    private static byte EncodeLinear(float value) =>
        (byte)Math.Clamp((int)(Math.Clamp(value, 0, 1) * 255.0f + 0.5f), 0, 255);
}
