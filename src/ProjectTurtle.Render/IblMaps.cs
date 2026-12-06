using Brutal.Numerics;

namespace ProjectTurtle.Render;

/// <summary>The three maps image based lighting needs, all generated at startup.</summary>
public readonly struct IblTextureSet(
    TextureSource sky,
    TextureSource irradiance,
    TextureSource prefiltered,
    TextureSource brdfLut
)
{
    /// <summary>The equirectangular sky itself, drawn as the background so the mapping is visible.</summary>
    public readonly TextureSource Sky = sky;

    public readonly TextureSource Irradiance = irradiance;
    public readonly TextureSource Prefiltered = prefiltered;
    public readonly TextureSource BrdfLut = brdfLut;
}

/// <summary>
///     Generates a procedural sky and derives the diffuse irradiance map, the roughness-prefiltered specular
///     chain and the split-sum BRDF LUT from it. Everything here is CPU work at startup: a real pipeline would
///     bake these offline or on the GPU, but for a project this size the determinism and simplicity win.
///     <para>
///         The sky, irradiance and prefiltered maps are linear floating point, not 8-bit sRGB: the sun disc and
///         the bright horizon are far above 1, and a metal surface must be able to reflect that. Only the BRDF
///         LUT is 8-bit, and it is a data texture, not a colour one.
///     </para>
/// </summary>
public static class IblMaps
{
    private const float Pi = MathF.PI;

    // Direction towards the sun used by the generated sky; set from the scene's key light so the bright spot
    // in the sky lines up with the shading.
    private static float3 _sunDirection = float3.Normalize(new float3(0.35f, 0.75f, 0.55f));

    /// <summary>Builds the sky and the derived maps, placing the sky's sun opposite the light's travel direction.</summary>
    public static IblTextureSet Create(float3 lightDirection)
    {
        // lightDirection points the way the light travels, so the sun sits on the opposite side.
        _sunDirection = float3.Normalize(-lightDirection);

        var sky = BuildSky(512, 256);
        var irradiance = BuildIrradiance(32, 16, 256);
        var prefiltered = BuildPrefiltered(256, 128, 7, 64);
        var brdfLut = BuildBrdfLut(64, 64, 128);
        return new IblTextureSet(sky, irradiance, prefiltered, brdfLut);
    }

    /// <summary>The raw equirectangular sky, used both for the background and as the source of the convolutions.</summary>
    private static TextureSource BuildSky(int width, int height)
    {
        var pixels = new float[width * height * 4];

        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var direction = DirectionFromUv((x + 0.5f) / width, (y + 0.5f) / height);
            WriteLinear(pixels, ((y * width) + x) * 4, SkyRadiance(direction));
        }

        return new TextureSource("ibl-sky", width, height, pixels, TextureSampler.Equirectangular);
    }

    /// <summary>Equirectangular sky: horizon haze, blue zenith, dark ground bounce, one sun disc.</summary>
    private static float3 SkyRadiance(float3 direction)
    {
        var zenith = new float3(0.16f, 0.34f, 0.68f);
        var horizon = new float3(0.62f, 0.78f, 0.98f);
        var ground = new float3(0.32f, 0.28f, 0.24f); // sunlit planet surface, not black space

        float3 color;
        if (direction.Y >= 0)
        {
            var t = MathF.Pow(direction.Y, 0.65f);
            color = new float3(
                horizon.X + ((zenith.X - horizon.X) * t),
                horizon.Y + ((zenith.Y - horizon.Y) * t),
                horizon.Z + ((zenith.Z - horizon.Z) * t)
            );
        }
        else
        {
            var t = MathF.Pow(-direction.Y, 0.5f);
            color = new float3(
                horizon.X + ((ground.X - horizon.X) * t),
                horizon.Y + ((ground.Y - horizon.Y) * t),
                horizon.Z + ((ground.Z - horizon.Z) * t)
            );
        }

        var alignment = MathF.Max(0, float3.Dot(direction, _sunDirection));
        var disc = MathF.Pow(alignment, 300f) * 60f;
        var glow = MathF.Pow(alignment, 12f) * 1.2f;
        return color + (new float3(1.0f, 0.93f, 0.82f) * (disc + glow));
    }

    private static TextureSource BuildIrradiance(int width, int height, int sampleCount)
    {
        var pixels = new float[width * height * 4];

        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var normal = DirectionFromUv((x + 0.5f) / width, (y + 0.5f) / height);

            var sum = default(float3);
            for (var i = 0; i < sampleCount; i++)
            {
                var xi = Hammersley(i, sampleCount);
                var local = CosineSampleHemisphere(xi);
                var direction = TangentToWorld(normal, local);
                sum += SkyRadiance(direction);
            }

            WriteLinear(pixels, ((y * width) + x) * 4, sum * (1.0f / sampleCount));
        }

        return new TextureSource("ibl-irradiance", width, height, pixels, TextureSampler.Equirectangular);
    }

    private static TextureSource BuildPrefiltered(int width, int height, int mipCount, int sampleCount)
    {
        var mips = new TextureMipFloat[mipCount];

        for (var level = 0; level < mipCount; level++)
        {
            var levelWidth = Math.Max(1, width >> level);
            var levelHeight = Math.Max(1, height >> level);
            var roughness = mipCount == 1 ? 0.0f : (float)level / (mipCount - 1);
            var pixels = new float[levelWidth * levelHeight * 4];

            for (var y = 0; y < levelHeight; y++)
            for (var x = 0; x < levelWidth; x++)
            {
                var normal = DirectionFromUv((x + 0.5f) / levelWidth, (y + 0.5f) / levelHeight);

                var sum = default(float3);
                var weight = 0.0f;

                for (var i = 0; i < sampleCount; i++)
                {
                    var xi = Hammersley(i, sampleCount);
                    var half = ImportanceSampleGgx(xi, normal, roughness);
                    var direction = float3.Normalize((half * (2.0f * float3.Dot(normal, half))) - normal);

                    var nDotL = float3.Dot(normal, direction);
                    if (nDotL <= 0)
                        continue;

                    sum += SkyRadiance(direction) * nDotL;
                    weight += nDotL;
                }

                if (weight > 0)
                    sum *= 1.0f / weight;

                WriteLinear(pixels, ((y * levelWidth) + x) * 4, sum);
            }

            mips[level] = new TextureMipFloat(levelWidth, levelHeight, pixels);
        }

        return new TextureSource(
            "ibl-prefiltered",
            width,
            height,
            mips[0].Rgba,
            TextureSampler.Equirectangular,
            mips[1..]
        );
    }

    private static TextureSource BuildBrdfLut(int width, int height, int sampleCount)
    {
        var pixels = new byte[width * height * 4];

        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var nDotV = MathF.Max((x + 0.5f) / width, 1e-3f);
            var roughness = MathF.Max((y + 0.5f) / height, 1e-3f);
            var integrated = IntegrateBrdf(nDotV, roughness, sampleCount);

            var offset = ((y * width) + x) * 4;
            pixels[offset + 0] = EncodeLinear(integrated.X);
            pixels[offset + 1] = EncodeLinear(integrated.Y);
            pixels[offset + 2] = 0;
            pixels[offset + 3] = 255;
        }

        // Data, not colour: no sRGB conversion on sample.
        return new TextureSource("ibl-brdf-lut", width, height, pixels, TextureSampler.Clamped, false);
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

    /// <summary>Equirectangular mapping, matching the sampling in the fragment shader (v = 0 at the bottom).</summary>
    private static float3 DirectionFromUv(float u, float v)
    {
        var phi = (u - 0.5f) * 2.0f * Pi;
        var theta = (1.0f - v) * Pi;
        var sinTheta = MathF.Sin(theta);

        return new float3(sinTheta * MathF.Cos(phi), MathF.Cos(theta), sinTheta * MathF.Sin(phi));
    }

    private static float3 ImportanceSampleGgx(float2 xi, float3 normal, float roughness)
    {
        var a = roughness * roughness;
        var phi = 2.0f * Pi * xi.X;
        var cosTheta = MathF.Sqrt((1.0f - xi.Y) / (1.0f + (((a * a) - 1.0f) * xi.Y)));
        var sinTheta = MathF.Sqrt(MathF.Max(0, 1.0f - (cosTheta * cosTheta)));

        var local = new float3(sinTheta * MathF.Cos(phi), sinTheta * MathF.Sin(phi), cosTheta);
        return TangentToWorld(normal, local);
    }

    private static float3 CosineSampleHemisphere(float2 xi)
    {
        var phi = 2.0f * Pi * xi.X;
        var radius = MathF.Sqrt(xi.Y);
        return new float3(radius * MathF.Cos(phi), radius * MathF.Sin(phi), MathF.Sqrt(MathF.Max(0, 1.0f - xi.Y)));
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

    private static void WriteLinear(float[] pixels, int offset, float3 color)
    {
        pixels[offset + 0] = color.X;
        pixels[offset + 1] = color.Y;
        pixels[offset + 2] = color.Z;
        pixels[offset + 3] = 1.0f;
    }

    private static byte EncodeLinear(float value) =>
        (byte)Math.Clamp((int)(Math.Clamp(value, 0, 1) * 255.0f + 0.5f), 0, 255);
}
