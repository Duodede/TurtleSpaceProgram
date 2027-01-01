namespace TSP.Audio.Synth;

/// <summary>Deterministic xorshift32 PRNG. Every procedural voice gets its own seeded instance.</summary>
public struct Rng32
{
    public uint State;

    public Rng32(uint seed)
    {
        State = seed == 0 ? 0x9E3779B9u : seed;
    }

    public uint NextUInt()
    {
        uint x = State;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        State = x;
        return x;
    }

    /// <summary>Uniform float in [-1, 1).</summary>
    public float NextBipolar() => (NextUInt() * (2.0f / 4294967296.0f)) - 1.0f;

    /// <summary>Uniform float in [0, 1).</summary>
    public float NextUnit() => NextUInt() * (1.0f / 4294967296.0f);
}

/// <summary>White / pink / brown noise generator with its own filter memory.</summary>
public struct NoiseGenerator
{
    public Rng32 Rng;
    public NoiseColour Colour;

    // Paul Kellet's 7-pole pink filter state.
    private float _b0, _b1, _b2, _b3, _b4, _b5, _b6;
    private float _brown;

    public void Init(NoiseColour colour, uint seed)
    {
        Colour = colour;
        Rng = new Rng32(seed);
        _b0 = _b1 = _b2 = _b3 = _b4 = _b5 = _b6 = 0f;
        _brown = 0f;
    }

    public float Next()
    {
        float white = Rng.NextBipolar();
        switch (Colour)
        {
            case NoiseColour.White:
                return white;
            case NoiseColour.Brown:
                // Leaky integrator keeps the brown walk bounded.
                _brown = (_brown + (0.02f * white)) * 0.998f;
                return _brown * 8.5f;
            default:
                _b0 = (0.99886f * _b0) + (white * 0.0555179f);
                _b1 = (0.99332f * _b1) + (white * 0.0750759f);
                _b2 = (0.96900f * _b2) + (white * 0.1538520f);
                _b3 = (0.86650f * _b3) + (white * 0.3104856f);
                _b4 = (0.55000f * _b4) + (white * 0.5329522f);
                _b5 = (-0.7616f * _b5) - (white * 0.0168980f);
                float pink = (_b0 + _b1 + _b2 + _b3 + _b4 + _b5 + _b6 + (white * 0.5362f)) * 0.11f;
                _b6 = white * 0.115926f;
                return pink;
        }
    }
}

/// <summary>Direct-form II transposed biquad (RBJ cookbook coefficients).</summary>
public struct Biquad
{
    public float B0, B1, B2, A1, A2;
    public float Z1, Z2;

    public void Clear()
    {
        Z1 = 0f;
        Z2 = 0f;
    }

    public float Process(float x)
    {
        float y = (B0 * x) + Z1;
        Z1 = (B1 * x) + Z2 - (A1 * y);
        Z2 = (B2 * x) - (A2 * y);
        return y;
    }

    public void SetLowPass(float freq, float q, float sampleRate = AudioFormat.SampleRate) => Set(freq, q, 0, sampleRate);

    public void SetBandPass(float freq, float q, float sampleRate = AudioFormat.SampleRate) => Set(freq, q, 1, sampleRate);

    public void SetHighPass(float freq, float q, float sampleRate = AudioFormat.SampleRate) => Set(freq, q, 2, sampleRate);

    private void Set(float freq, float q, int kind, float sampleRate)
    {
        freq = Math.Clamp(freq, 10f, (sampleRate * 0.45f));
        if (q < 0.05f)
            q = 0.707f;

        float w0 = 2f * MathF.PI * freq / sampleRate;
        float cos = MathF.Cos(w0);
        float alpha = MathF.Sin(w0) / (2f * q);
        float a0 = 1f + alpha;

        float b0, b1, b2;
        switch (kind)
        {
            case 1: // band-pass (constant 0 dB peak gain)
                b0 = alpha;
                b1 = 0f;
                b2 = -alpha;
                break;
            case 2: // high-pass
                b0 = (1f + cos) * 0.5f;
                b1 = -(1f + cos);
                b2 = (1f + cos) * 0.5f;
                break;
            default: // low-pass
                b0 = (1f - cos) * 0.5f;
                b1 = 1f - cos;
                b2 = (1f - cos) * 0.5f;
                break;
        }

        B0 = b0 / a0;
        B1 = b1 / a0;
        B2 = b2 / a0;
        A1 = -2f * cos / a0;
        A2 = (1f - alpha) / a0;
    }
}
