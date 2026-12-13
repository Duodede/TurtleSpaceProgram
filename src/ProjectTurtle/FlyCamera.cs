using Brutal.GlfwApi;
using Brutal.Numerics;
using ProjectTurtle.Render;

namespace ProjectTurtle.App;

/// <summary>
///     Mouse-look fly camera: WASD moves, Space/Control raises and lowers, Shift goes fast, R resets. The view is
///     driven either by holding the right mouse button or, when pointer capture is on, by the bare mouse, which is
///     what a bench you are meant to walk around wants. Keeps the pitch clamped so the camera cannot flip over.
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

    /// <summary>Whether the camera takes the pointer for free look instead of waiting for the right button.</summary>
    private readonly bool _captureAllowed;

    private bool _captureInitialized;
    private bool _captured;
    private bool _looking;
    private bool _toggleKeyWasDown;
    private double _lastCursorX;
    private double _lastCursorY;
    private float _pitch;
    private float3 _position;
    private float _yaw;

    public FlyCamera(float3 position, float yaw, float pitch, bool capturePointer = false)
    {
        _homePosition = position;
        _homeYaw = yaw;
        _homePitch = pitch;
        _captureAllowed = capturePointer;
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
        if (_captureAllowed)
            UpdatePointerCapture(window);
        else if (_captured)
            SetCapture(window, false);

        var holdingLook = Glfw.PInvoke.GetMouseButton(window, (int)GlfwMouseButton.Right) == (int)GlfwKeyAction.Press;
        var looking = _captured || holdingLook;

        Glfw.PInvoke.GetCursorPos(window, out var cursorX, out var cursorY);

        // Only the frame after a look frame contributes: the first frame of a capture would otherwise fold in
        // whatever the cursor did while it was free, which reads as the view snapping.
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

    /// <summary>
    ///     Toggles the pointer capture, so the cursor can be handed back to the desktop without closing the window.
    ///     Released, the camera falls back to the right-button drag every other scene uses.
    /// </summary>
    private void UpdatePointerCapture(GlfwWindow window)
    {
        if (!_captureInitialized)
        {
            // Start captured: this camera exists to be walked around, and asking for a click first only makes the
            // first mouse movement do nothing (which reads as the camera being broken).
            _captureInitialized = true;
            SetCapture(window, true);
        }

        var down = Glfw.PInvoke.GetKey(window, (int)GlfwKey.M) == (int)GlfwKeyAction.Press;
        if (down && !_toggleKeyWasDown)
            SetCapture(window, !_captured);

        _toggleKeyWasDown = down;
    }

    private void SetCapture(GlfwWindow window, bool captured)
    {
        _captured = captured;
        window.SetInputMode(
            GlfwInputMode.Cursor,
            (int)(captured ? GlfwCursorMode.Disabled : GlfwCursorMode.Normal)
        );

        // The look state has to be cleared with the mode: the next look frame must not compare a virtual capture
        // position against a desktop one, or the view jumps by half the screen the moment the pointer comes back.
        _looking = false;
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
