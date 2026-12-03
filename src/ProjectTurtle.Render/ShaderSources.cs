namespace ProjectTurtle.Render;

/// <summary>
///     GLSL for the bootstrap pipeline. Compiled at startup by shaderc; there is no shader build step yet.
///     Positions are already in clip space, so the vertex stage is a pass-through.
/// </summary>
internal static class ShaderSources
{
    public const string TriangleVertex = """
        #version 450

        layout(location = 0) in vec2 position;
        layout(location = 1) in vec3 inColor;

        layout(location = 0) out vec3 color;

        void main()
        {
            gl_Position = vec4(position, 0.0, 1.0);
            color = inColor;
        }
        """;

    public const string TriangleFragment = """
        #version 450

        layout(location = 0) in vec3 color;
        layout(location = 0) out vec4 outColor;

        void main()
        {
            outColor = vec4(color, 1.0);
        }
        """;
}
