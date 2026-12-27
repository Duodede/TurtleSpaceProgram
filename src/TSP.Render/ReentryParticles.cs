using System;
using Brutal.Numerics;

namespace TSP.Render;

/// <summary>One freshly shed ablation fragment, in the vessel's wind-aligned local frame.</summary>
public struct ReentryParticleSpawn
{
    /// <summary>Position along the wind axis relative to the vessel midpoint (+ = forward / windward).</summary>
    public float Along;

    /// <summary>Position in the two lateral axes (metres).</summary>
    public float LateralX;
    public float LateralY;

    /// <summary>Relative velocity (vessel frame) along the wind axis; negative = swept aft.</summary>
    public float AlongVelocity;
    public float LateralVelocityX;
    public float LateralVelocityY;

    /// <summary>Initial ember temperature (K); drives the blackbody colour and brightness.</summary>
    public float TemperatureK;

    /// <summary>Initial diameter (m).</summary>
    public float Size;

    /// <summary>Seconds until the ember burns out.</summary>
    public float Lifetime;
}

/// <summary>One live ember. Positions live in the vessel's wind frame so the trail stays anchored to the craft.</summary>
public struct ReentryParticle
{
    public float Along;
    public float LateralX;
    public float LateralY;
    public float AlongVelocity;
    public float LateralVelocityX;
    public float LateralVelocityY;
    public float TemperatureK;
    public float Size;
    public float Age;
    public float Lifetime;
}

/// <summary>
///     CPU pool for ablation embers shed by a hot heat shield. Pure maths (no GPU state), so the headless smoke
///     runner can drive it: embers are swept aft by the slipstream, cool by T⁴ radiation, shrink and fade; colour
///     comes from the same Planck×CIE table as surface incandescence.
/// </summary>
public sealed class ReentryParticlePool
{
    /// <summary>High-quality budget (RTX 2060S class): maximum live embers.</summary>
    public const int HighCapacity = 2200;

    /// <summary>Low-quality budget (GTX 1050 / Iris Xe class): maximum live embers.</summary>
    public const int LowCapacity = 800;

    /// <summary>How quickly a fresh fragment is entrained into the slipstream (1/s).</summary>
    public const float DragRate = 2.6f;

    /// <summary>Radiative cooling coefficient (1/(K³·s)): dT/dt = -C·(T⁴ - T_env⁴).</summary>
    public const float CoolingConstant = 3.0e-11f;

    /// <summary>HDR emission scale for an ember at the top of the temperature ramp.</summary>
    public const float EmissionGain = 26.0f;

    /// <summary>Below this temperature an ember does not emit visible light any more.</summary>
    public const float MinTemperatureK = 650.0f;

    /// <summary>Temperature at which the emission ramp reaches full strength.</summary>
    public const float MaxTemperatureK = 2600.0f;

    private readonly ReentryParticle[] _particles;
    private int _count;

    public ReentryParticlePool(int capacity)
    {
        if (capacity < 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        _particles = new ReentryParticle[capacity];
    }

    /// <summary>Maximum live embers.</summary>
    public int Capacity => _particles.Length;

    /// <summary>Live embers after the last emit/update.</summary>
    public int Count => _count;

    /// <summary>Advances the simulation (or resets to empty when zero).</summary>
    public void Clear() => _count = 0;

    /// <summary>Live ember by index (for read-only diagnostics in tests).</summary>
    public ref readonly ReentryParticle this[int index] => ref _particles[index];

    /// <summary>Adds one ember; returns false when the pool is full.</summary>
    public bool Emit(in ReentryParticleSpawn spawn)
    {
        if (_count >= _particles.Length)
            return false;

        _particles[_count++] = new ReentryParticle
        {
            Along = spawn.Along,
            LateralX = spawn.LateralX,
            LateralY = spawn.LateralY,
            AlongVelocity = spawn.AlongVelocity,
            LateralVelocityX = spawn.LateralVelocityX,
            LateralVelocityY = spawn.LateralVelocityY,
            TemperatureK = MathF.Max(spawn.TemperatureK, 0f),
            Size = MathF.Max(spawn.Size, 0f),
            Age = 0f,
            Lifetime = MathF.Max(spawn.Lifetime, 0.05f),
        };
        return true;
    }

    /// <summary>
    ///     Advances every ember by <paramref name="dt" /> seconds: lateral scatter damps out, the along-wind
    ///     velocity relaxes to <paramref name="slipSpeed" /> aft (negative), temperature radiates as T⁴ toward
    ///     ambient, size shrinks slowly. Expired embers are removed by swap-back (order is irrelevant for additive
    ///     sprites).
    /// </summary>
    public void Update(float dt, float slipSpeed, float ambientTemperatureK)
    {
        if (dt <= 0f || _count == 0)
            return;

        float ambient = MathF.Max(ambientTemperatureK, 3f);
        float ambient4 = ambient * ambient * ambient * ambient;
        float relax = 1f - MathF.Exp(-DragRate * dt);
        float targetAlong = -MathF.Abs(slipSpeed);

        for (var i = 0; i < _count;)
        {
            ref ReentryParticle p = ref _particles[i];
            p.Age += dt;
            if (p.Age >= p.Lifetime)
            {
                _particles[i] = _particles[--_count];
                continue;
            }

            p.AlongVelocity += (targetAlong - p.AlongVelocity) * relax;
            p.LateralVelocityX -= p.LateralVelocityX * relax;
            p.LateralVelocityY -= p.LateralVelocityY * relax;

            p.Along += p.AlongVelocity * dt;
            p.LateralX += p.LateralVelocityX * dt;
            p.LateralY += p.LateralVelocityY * dt;

            float t = p.TemperatureK;
            float t2 = t * t;
            float t4 = t2 * t2;
            if (t4 > ambient4)
                p.TemperatureK = MathF.Max(ambient, t - (CoolingConstant * (t4 - ambient4) * dt));

            p.Size *= 1f - (0.22f * dt / p.Lifetime);
            i++;
        }
    }

    /// <summary>
    ///     Appends the live embers as additive sprites into <paramref name="destination" /> (returning how many
    ///     entries were written). <paramref name="center" />, <paramref name="wind" />, <paramref name="lateralAxis" />
    ///     and <paramref name="binormalAxis" /> are in render space; the basis is orthonormal.
    /// </summary>
    public int WriteTo(
        Span<ParticleInstance> destination,
        float3 center,
        float3 wind,
        float3 lateralAxis,
        float3 binormalAxis)
    {
        int written = 0;
        int limit = Math.Min(_count, destination.Length);

        for (var i = 0; i < limit; i++)
        {
            ref readonly ReentryParticle p = ref _particles[i];
            float excitation = Math.Clamp(
                (p.TemperatureK - MinTemperatureK) / (MaxTemperatureK - MinTemperatureK),
                0f,
                1.15f);
            if (excitation <= 0.002f)
                continue;

            var (r, g, b) = PlumeSpectrum.LinearColor(p.TemperatureK);
            float brightness = excitation * excitation * EmissionGain;
            float fade = Math.Clamp((p.Lifetime - p.Age) / 0.28f, 0f, 1f);

            float3 position = center
                + (wind * p.Along)
                + (lateralAxis * p.LateralX)
                + (binormalAxis * p.LateralY);

            destination[written++] = new ParticleInstance
            {
                Position = position,
                Size = MathF.Max(p.Size, 0.01f),
                Color = new float3(r * brightness, g * brightness, b * brightness),
                Alpha = fade,
            };
        }

        return written;
    }
}
