using System;
using Brutal.Numerics;
using TSP.Core.Numerics;
using TSP.Core.Terrain;

namespace TSP.Viewer;

/// <summary>
///     Player-driven ground locomotion for the astronaut on a spherical body. All state is kept in the
///     body-fixed frame (metres from the planet centre, +Y = spin axis) so the character stays glued to the
///     same patch of ground while the planet rotates; the caller spins the outputs to world space each frame.
///     WASD moves relative to the orbit camera (projected on the local tangent plane), the character turns
///     towards the movement direction, Shift runs and Space jumps: a short crouch anticipation, a ballistic
///     arc whose air time matches the Jump clip, and a landing absorb. Pure logic, no rendering dependencies.
/// </summary>
internal sealed class CharacterController
{
    public const double WalkSpeed = 1.05;
    public const double RunSpeed = 1.9;

    /// <summary>Seconds between pressing jump and leaving the ground (crouch anticipation of the Jump clip).</summary>
    public const double JumpTakeoffDelay = 0.22;

    /// <summary>Seconds spent in the air; matches the Jump clip's landing-absorb key (frame 22 at 24 fps).</summary>
    public const double JumpAirTime = 0.66;

    /// <summary>Length of the authored Jump clip (27 frames at 24 fps); horizontal input stays damped until it ends.</summary>
    public const double JumpClipDuration = 1.125;

    public const double Gravity = 9.81;
    public const double JumpApexHeight = Gravity * JumpAirTime * JumpAirTime / 8.0;

    private const double TurnRateRadians = 11.0;
    private const double AirControl = 0.7;
    private const double JumpGroundControl = 0.35;
    private const double CameraOrbitSensitivity = 0.006;
    private const double MinCameraPitch = -0.25;
    private const double MaxCameraPitch = 1.25;
    private const double MinCameraDistance = 1.6;
    private const double MaxCameraDistance = 12.0;

    private Double3 _bodyUp;
    private Double3 _bodyFacing;
    private double _groundRadius;
    private double _jumpHeight;
    private double _verticalVelocity;
    private double _jumpTimer;
    private bool _jumpActive;
    private bool _airborne;

    public CharacterController(Double3 initialUp, Double3 initialFacing, TerrainSurface surface)
    {
        _bodyUp = initialUp.Normalized;
        _groundRadius = surface.RadiusAt(_bodyUp);
        BodyPosition = _bodyUp * _groundRadius;
        _bodyFacing = ProjectOnTangent(initialFacing, _bodyUp);
        if (_bodyFacing.LengthSquared < 1e-12)
            _bodyFacing = ProjectOnTangent(TerrainSurface.TangentBasis(_bodyUp).East, _bodyUp);

        // Start behind the character looking along its initial facing (yaw = pi puts the camera on -East).
        CameraYaw = Math.PI;
        CameraPitch = 0.24;
        CameraDistance = 4.2;
    }

    /// <summary>Feet position in body-fixed coordinates (planet centre at the origin), including jump height.</summary>
    public Double3 BodyPosition { get; private set; }

    /// <summary>Surface normal at the character's feet, body-fixed.</summary>
    public Double3 BodyUp => _bodyUp;

    /// <summary>Visual facing direction (unit tangent), body-fixed.</summary>
    public Double3 BodyFacing => _bodyFacing;

    public double CameraYaw { get; set; }

    public double CameraPitch { get; set; }

    public double CameraDistance { get; set; }

    public bool IsJumping => _jumpActive;

    public bool IsAirborne => _airborne;

    /// <summary>Current height of the feet above the ground (0 while grounded).</summary>
    public double JumpHeight => _jumpHeight;

    public void Orbit(double deltaX, double deltaY)
    {
        CameraYaw -= deltaX * CameraOrbitSensitivity;
        CameraPitch = Math.Clamp(CameraPitch + (deltaY * CameraOrbitSensitivity), MinCameraPitch, MaxCameraPitch);
    }

    public void Zoom(double scrollDelta)
    {
        if (Math.Abs(scrollDelta) < 1e-6)
            return;
        CameraDistance = Math.Clamp(
            CameraDistance * Math.Pow(1.15, -scrollDelta),
            MinCameraDistance,
            MaxCameraDistance
        );
    }

    /// <summary>
    ///     Advances locomotion one frame. <paramref name="forward" />/<paramref name="back" />/<paramref name="left" />/
    ///     <paramref name="right" /> are held-key states, <paramref name="jumpPressed" /> is edge-triggered.
    ///     Returns the motion snapshot for the animation clip state machine.
    /// </summary>
    public CharacterMotionState Update(
        float dtSeconds,
        bool forward,
        bool back,
        bool left,
        bool right,
        bool run,
        bool jumpPressed,
        TerrainSurface surface
    )
    {
        double dt = Math.Clamp(dtSeconds, 0.0, 0.05);
        bool triggered = false;

        if (jumpPressed && !_jumpActive)
        {
            _jumpActive = true;
            _airborne = false;
            _jumpTimer = 0.0;
            _jumpHeight = 0.0;
            _verticalVelocity = 0.0;
            triggered = true;
        }

        if (_jumpActive)
        {
            _jumpTimer += dt;
            if (!_airborne && _jumpTimer >= JumpTakeoffDelay)
            {
                _airborne = true;
                _verticalVelocity = Gravity * JumpAirTime * 0.5;
            }

            if (_airborne)
            {
                _verticalVelocity -= Gravity * dt;
                _jumpHeight += _verticalVelocity * dt;
                if (_jumpHeight <= 0.0 && _verticalVelocity < 0.0)
                {
                    _jumpHeight = 0.0;
                    _verticalVelocity = 0.0;
                    _airborne = false;
                }
            }

            if (!_airborne && _jumpTimer >= JumpClipDuration)
                _jumpActive = false;
        }

        double moveForward = (forward ? 1.0 : 0.0) - (back ? 1.0 : 0.0);
        double moveRight = (right ? 1.0 : 0.0) - (left ? 1.0 : 0.0);

        Double3 up = _bodyUp;
        (Double3 east, _) = TerrainSurface.TangentBasis(up);
        Double3 side = Double3.Cross(up, east).Normalized;
        double cosYaw = Math.Cos(CameraYaw);
        double sinYaw = Math.Sin(CameraYaw);

        // Horizontal direction the orbit camera is looking along; side = cross(up, east) matches FromOrbitAround.
        Double3 cameraForward = (-(east * cosYaw + side * sinYaw)).Normalized;
        Double3 cameraRight = Double3.Cross(cameraForward, up).Normalized;

        Double3 wish = cameraForward * moveForward + cameraRight * moveRight;
        double wishLength = wish.Length;
        bool moving = wishLength > 1e-6;
        if (moving)
            wish = wish / wishLength;

        double control = _airborne ? AirControl : (_jumpActive ? JumpGroundControl : 1.0);
        double baseSpeed = run ? RunSpeed : WalkSpeed;
        double planarSpeed = moving ? baseSpeed * control : 0.0;

        if (moving && dt > 0.0)
        {
            Double3 nextPosition = (_bodyUp * _groundRadius) + (wish * (planarSpeed * dt));
            Double3 nextUp = nextPosition.Normalized;
            double nextRadius = surface.RadiusAt(nextUp);
            _bodyUp = nextUp;
            _groundRadius = nextRadius;

            Double3 targetFacing = ProjectOnTangent(wish, nextUp);
            _bodyFacing = TurnTowards(_bodyFacing, targetFacing, nextUp, TurnRateRadians * dt);
        }

        _bodyFacing = ProjectOnTangent(_bodyFacing, _bodyUp);
        BodyPosition = _bodyUp * (_groundRadius + _jumpHeight);

        return new CharacterMotionState(true, moving && planarSpeed > 1e-4, (float)planarSpeed, triggered);
    }

    private static Double3 ProjectOnTangent(Double3 v, Double3 up)
    {
        Double3 tangent = v - (up * Double3.Dot(v, up));
        double length = tangent.Length;
        return length > 1e-9 ? tangent / length : Double3.Zero;
    }

    private static Double3 TurnTowards(Double3 current, Double3 target, Double3 up, double maxRadians)
    {
        Double3 from = ProjectOnTangent(current, up);
        Double3 to = ProjectOnTangent(target, up);
        if (from.LengthSquared < 1e-12 || to.LengthSquared < 1e-12)
            return to.LengthSquared > 1e-12 ? to : from;

        double angle = Math.Atan2(Double3.Dot(Double3.Cross(from, to), up), Math.Clamp(Double3.Dot(from, to), -1.0, 1.0));
        double step = Math.Clamp(angle, -maxRadians, maxRadians);

        // Rodrigues rotation of `from` around `up` by `step`.
        double c = Math.Cos(step);
        double s = Math.Sin(step);
        Double3 rotated = (from * c) + (Double3.Cross(up, from) * s) + (up * (Double3.Dot(up, from) * (1.0 - c)));
        return ProjectOnTangent(rotated, up);
    }
}
