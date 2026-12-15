using System;

namespace ProjectTurtle.Render;

/// <summary>
///     Identifies a plume ladder: the engine and nozzle that produced it, the solver grid it was sampled on and the
///     reference-density set it was built from. The offline tool and the runtime compute the same value from the same
///     data, so a cached ladder can never be applied to a different engine without being rejected.
/// </summary>
public static class PlumeLadderKey
{
    /// <summary>The reference densities every ladder is built from, ascending. Both the tool and the runtime use it.</summary>
    public static readonly float[] DefaultRungs = [0.0f, 0.25f, 0.5f, 0.75f, 1.0f];

    /// <summary>FNV-1a over everything that changes the solved field.</summary>
    public static ulong Compute(
        in PlumeInstance plume,
        int gridLateral,
        int gridAxial,
        ReadOnlySpan<float> rungs
    )
    {
        var hash = 14695981039346656037UL;
        hash = Mix(hash, (int)plume.Fuel);
        hash = Mix(hash, BitConverter.SingleToInt32Bits(plume.ExitRadius));
        hash = Mix(hash, BitConverter.SingleToInt32Bits(plume.Nozzle.ChamberPressure));
        hash = Mix(hash, BitConverter.SingleToInt32Bits(plume.Nozzle.ChamberTemperature));
        hash = Mix(hash, BitConverter.SingleToInt32Bits(plume.Nozzle.AreaRatio));
        hash = Mix(hash, BitConverter.SingleToInt32Bits(plume.Nozzle.Gamma));
        hash = Mix(hash, BitConverter.SingleToInt32Bits(plume.Nozzle.GasConstant));
        hash = Mix(hash, gridLateral);
        hash = Mix(hash, gridAxial);
        for (var i = 0; i < rungs.Length; i++)
            hash = Mix(hash, BitConverter.SingleToInt32Bits(rungs[i]));

        return hash;
    }

    private static ulong Mix(ulong hash, int value)
    {
        hash ^= (uint)value;
        return hash * 1099511628211UL;
    }
}
