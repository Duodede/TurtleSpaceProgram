using Brutal.Numerics;

namespace ProjectTurtle.Render;

/// <summary>Clip-space position plus colour, matching the vertex layout the pipeline expects.</summary>
public struct Vertex2D(float2 position, float3 color)
{
    public float2 Position = position;

    public float3 Color = color;
}
