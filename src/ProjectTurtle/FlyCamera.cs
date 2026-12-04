using Brutal.GlfwApi;
using Brutal.Numerics;
using ProjectTurtle.Render;

namespace ProjectTurtle.App;

/// <summary>
///     Mouse-look fly camera: WASD moves, Space/Control raises and lowers, Shift goes fast, right mouse button
///     looks around. Keeps the pitch clamped so the camera cannot flip over.
/// </summary>
internal sealed class FlyCamera
{
    private const float LookSpeed = 0.0032f;
    private const float WalkSpeed = 6.0f;
    private const float RunSpeed = 24.0f;
    private const float PitchLimit = 1.55f;

    private readonly float3 _homePosition;
    private readonly float _homeYaw;
    private readonly float _homePitch;

    private bool _looking;
    private double _lastCursorX;
    private double _lastCursorY;
    private float _pitch;
    private float3 _position;
    private float _yaw;

    public FlyCamera(float3 position, float yaw, float pitch)
    {
        _homePosition = position;
        _homeYaw = yaw;
        _homePitch = pitch;
        Reset();
    }

    /// <summary>The camera to hand to the renderer; rebuilt from position and angles every frame.</summary>
    public Camera Camera { get; private set; }

    public void Reset()
    {
        _position = _homePosition;
        _yaw = _homeYaw;
        _pitch = _homePitch;
        Camera = Build();
    }

    public void Update(GlfwWindow window, float deltaSeconds)
    {
        var looking = Glfw.PInvoke.GetMouseButton(window, (int)GlfwMouseButton.Right) == (int)GlfwKeyAction.Press;
        Glfw.PInvoke.GetCursorPos(window, out var cursorX, out var cursorY);

        if (looking && _looking)
        {
            _yaw -= (float)(cursorX - _lastCursorX) * LookSpeed;
            _pitch -= (float)(cursorY - _lastCursorY) * LookSpeed;
            _pitch = Math.Clamp(_pitch, -PitchLimit, PitchLimit);
        }

        _lastCursorX = cursorX;
        _lastCursorY = cursorY;
        _looking = looking;

        if (Glfw.PInvoke.GetKey(window, (int)GlfwKey.R) == (int)GlfwKeyAction.Press)
            Reset();

        var forward = Forward();
        var right = float3.Normalize(float3.Cross(forward, new float3(0, 1, 0)));

        var move = default(float3);
        if (Held(window, GlfwKey.W))
            move += forward;
        if (Held(window, GlfwKey.S))
            move -= forward;
        if (Held(window, GlfwKey.D))
            move += right;
        if (Held(window, GlfwKey.A))
            move -= right;
        if (Held(window, GlfwKey.Space))
            move += new float3(0, 1, 0);
        if (Held(window, GlfwKey.LeftControl))
            move -= new float3(0, 1, 0);

        if (move.X != 0 || move.Y != 0 || move.Z != 0)
        {
            var speed = Held(window, GlfwKey.LeftShift) ? RunSpeed : WalkSpeed;
            _position += float3.Normalize(move) * (speed * deltaSeconds);
        }

        Camera = Build();
    }

    private float3 Forward()
    {
        var cosPitch = MathF.Cos(_pitch);
        return new float3(MathF.Sin(_yaw) * cosPitch, MathF.Sin(_pitch), MathF.Cos(_yaw) * cosPitch);
    }

    private Camera Build()
    {
        var camera = Camera.LookAt(_position, _position + Forward(), 1.15f);
        camera.Near = 0.1f;
        camera.Far = 500.0f;
        return camera;
    }

    private static bool Held(GlfwWindow window, GlfwKey key) =>
        Glfw.PInvoke.GetKey(window, (int)key) == (int)GlfwKeyAction.Press;
}