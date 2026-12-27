using System.Globalization;

namespace TSP.Render;

/// <summary>
///     One-dimensional parameter curve in Waterfall's format: a list of keys
///     <c>(time, value, inTangent, outTangent)</c> sorted by time, evaluated as a cubic Hermite spline between
///     consecutive keys and clamped outside the first/last key. This matches Waterfall's <c>FastFloatCurve</c>
///     (the same interpolation as Unity's <c>AnimationCurve</c>), so a cfg key such as
///     <c>key = 0 28 0 0</c> carries the same flat-tangent ease as it does in the mod rather than a straight line.
///     <para>
///         The curve is immutable. Evaluation is pure and allocation free, and an empty curve evaluates to zero,
///         which is what Waterfall's modifiers with empty curve blocks do (an empty <c>xCurve</c> on a position
///         modifier means x = 0).
///     </para>
/// </summary>
public readonly struct WaterfallCurve
{
    /// <summary>One control point: value at <see cref="Time" /> with the incoming/outgoing slopes dy/dt.</summary>
    public readonly struct Key
    {
        /// <summary>Curve abscissa (atmosphere density <c>d</c> or throttle, 0..1).</summary>
        public readonly float Time;

        /// <summary>Curve value at <see cref="Time" />.</summary>
        public readonly float Value;

        /// <summary>Slope arriving at this key (dy/dt), used by the Hermite segment to the previous key.</summary>
        public readonly float InTangent;

        /// <summary>Slope leaving this key (dy/dt), used by the Hermite segment to the next key.</summary>
        public readonly float OutTangent;

        public Key(float time, float value, float inTangent = 0.0f, float outTangent = 0.0f)
        {
            Time = time;
            Value = value;
            InTangent = inTangent;
            OutTangent = outTangent;
        }
    }

    // Null for the default (zero-key) curve. The arrays are built once inside the static template data and
    // never mutated afterwards.
    private readonly Key[]? _keys;

    /// <summary>
    ///     Builds a curve from keys sorted by time (ascending). The array is stored as given rather than copied:
    ///     the keys live in the static templates and are never mutated afterwards.
    /// </summary>
    public WaterfallCurve(params Key[] keys)
    {
        ArgumentNullException.ThrowIfNull(keys);

        for (var i = 1; i < keys.Length; i++)
        {
            if (keys[i].Time < keys[i - 1].Time)
                throw new ArgumentException("WaterfallCurve keys must be sorted by time.", nameof(keys));
        }

        _keys = keys.Length == 0 ? null : keys;
    }

    /// <summary>A curve with no keys, which evaluates to zero everywhere.</summary>
    public static WaterfallCurve Zero => default;

    /// <summary>A curve that returns <paramref name="value" /> for every input.</summary>
    public static WaterfallCurve Constant(float value) => new(new Key(0.0f, value));

    /// <summary>
    ///     Parses Waterfall's canonical key string: keys separated by <c>;</c>, four comma-separated numbers per
    ///     key (<c>time,value,inTangent,outTangent</c>). Empty/whitespace text is the zero curve. Only used while
    ///     the static template data initialises, so the string splitting never touches the frame path.
    /// </summary>
    public static WaterfallCurve Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Zero;

        var parts = text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var keys = new List<Key>(parts.Length);
        foreach (var part in parts)
        {
            var numbers = part.Split(',', StringSplitOptions.TrimEntries);
            if (numbers.Length < 2)
                throw new FormatException($"WaterfallCurve key '{part}' needs at least time,value.");

            var time = float.Parse(numbers[0], CultureInfo.InvariantCulture);
            var value = float.Parse(numbers[1], CultureInfo.InvariantCulture);
            var inTangent = numbers.Length > 2 ? float.Parse(numbers[2], CultureInfo.InvariantCulture) : 0.0f;
            var outTangent = numbers.Length > 3 ? float.Parse(numbers[3], CultureInfo.InvariantCulture) : 0.0f;
            keys.Add(new Key(time, value, inTangent, outTangent));
        }

        return new WaterfallCurve([.. keys]);
    }

    /// <summary>Number of keys; zero for the zero curve.</summary>
    public int KeyCount => _keys?.Length ?? 0;

    /// <summary>True when every key exists and is finite (used by the template integrity checks).</summary>
    public bool IsFinite
    {
        get
        {
            if (_keys is null)
                return true;

            foreach (var key in _keys)
            {
                if (!float.IsFinite(key.Time) || !float.IsFinite(key.Value)
                    || !float.IsFinite(key.InTangent) || !float.IsFinite(key.OutTangent))
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>
    ///     Largest and smallest value the curve takes, found from its keys and the interior extrema of every
    ///     Hermite segment. Used by the smoke tests to prove all template curves stay in a usable range.
    /// </summary>
    public (float Min, float Max) Range()
    {
        var keys = _keys;
        if (keys is null || keys.Length == 0)
            return (0.0f, 0.0f);

        var min = keys[0].Value;
        var max = keys[0].Value;
        for (var i = 0; i < keys.Length; i++)
        {
            min = MathF.Min(min, keys[i].Value);
            max = MathF.Max(max, keys[i].Value);
        }

        for (var i = 1; i < keys.Length; i++)
        {
            var a = keys[i - 1];
            var b = keys[i];
            var dt = b.Time - a.Time;
            if (dt <= 1.0e-6f)
                continue;

            // value(u) = A u^3 + B u^2 + m0 u + p0 on u in [0, 1], with per-time slopes scaled by the segment dt:
            //     A = 2 p0 + m0 - 2 p1 + m1,  B = -3 p0 - 2 m0 + 3 p1 - m1,  m0 = a.OutTangent * dt,  m1 = b.InTangent * dt.
            // Interior extrema solve 3 A u^2 + 2 B u + m0 = 0.
            var p0 = a.Value;
            var p1 = b.Value;
            var m0 = a.OutTangent * dt;
            var m1 = b.InTangent * dt;
            var cubic = (2.0f * p0) + m0 - (2.0f * p1) + m1;
            var square = (-3.0f * p0) - (2.0f * m0) + (3.0f * p1) - m1;

            var qa = 3.0f * cubic;
            var qb = 2.0f * square;
            var qc = m0;
            if (MathF.Abs(qa) > 1.0e-7f)
            {
                var disc = (qb * qb) - (4.0f * qa * qc);
                if (disc >= 0.0f)
                {
                    var root = MathF.Sqrt(disc);
                    Consider(((-qb) + root) / (2.0f * qa), a, dt, ref min, ref max);
                    Consider(((-qb) - root) / (2.0f * qa), a, dt, ref min, ref max);
                }
            }
            else if (MathF.Abs(qb) > 1.0e-7f)
            {
                Consider(-qc / qb, a, dt, ref min, ref max);
            }
        }

        return (min, max);
    }

    private void Consider(float u, in Key start, float dt, ref float min, ref float max)
    {
        if (u <= 0.0f || u >= 1.0f)
            return;

        var value = Evaluate(start.Time + (u * dt));
        min = MathF.Min(min, value);
        max = MathF.Max(max, value);
    }

    /// <summary>Evaluates the curve with Hermite interpolation; values outside the key range clamp to the ends.</summary>
    public float Evaluate(float time)
    {
        var keys = _keys;
        if (keys is null || keys.Length == 0)
            return 0.0f;

        if (keys.Length == 1 || time <= keys[0].Time)
            return keys[0].Value;

        var last = keys.Length - 1;
        if (time >= keys[last].Time)
            return keys[last].Value;

        // Linear scan: template curves have 2..5 keys, so a binary search would cost more than it saves.
        for (var i = 1; i <= last; i++)
        {
            var upper = keys[i];
            if (time > upper.Time)
                continue;

            var lower = keys[i - 1];
            var dt = upper.Time - lower.Time;
            if (dt <= 1.0e-6f)
                return upper.Value;

            var u = (time - lower.Time) / dt;
            var u2 = u * u;
            var u3 = u2 * u;
            var h00 = (2.0f * u3) - (3.0f * u2) + 1.0f;
            var h10 = u3 - (2.0f * u2) + u;
            var h01 = (-2.0f * u3) + (3.0f * u2);
            var h11 = u3 - u2;
            return (h00 * lower.Value)
                + (h10 * dt * lower.OutTangent)
                + (h01 * upper.Value)
                + (h11 * dt * upper.InTangent);
        }

        return keys[last].Value;
    }
}