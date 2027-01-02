using System;
using System.Globalization;
using TSP.Core.Numerics;
using TSP.Core.World;

namespace TSP.Viewer;

/// <summary>
///     Free verification camera parsed from <c>--cam-*</c>. It is deliberately independent of the gameplay camera:
///     world and body frames never read the vessel, and the vessel frame only does so when explicitly requested.
///     Coordinates are resolved in double precision and handed to the existing camera-relative extraction path.
/// </summary>
internal sealed class CameraShot
{
    private enum FrameKind
    {
        World,
        Body,
        Vessel,
    }

    private readonly record struct LocalPoint(bool IsGeographic, double A, double B, double C);

    private FrameKind _kind;

    private string _frameToken = "world";

    private string? _bodyId;

    private LocalPoint _target;

    private LocalPoint? _eye;

    private bool _orbit;

    private double _azimuthDeg;

    private double _elevationDeg;

    private double _orbitDistance;

    private double _rollDeg;

    private double? _fovDeg;

    private double? _near;

    private double? _far;

    public double? NearMeters => _near;

    public double? FarMeters => _far;

    public string FrameToken => _frameToken;

    public string? BodyId => _bodyId;

    public bool IsFreeCamera => true;

    /// <summary>Parses camera flags. Returns false with a user-facing error when the flags are malformed.</summary>
    public static bool TryParse(string[] args, out CameraShot? shot, out string error)
    {
        shot = null;
        error = "";

        string? frame = GetValue(args, "--cam-frame");
        string? eyeText = GetValue(args, "--cam-eye");
        string? targetText = GetValue(args, "--cam-target");
        string? orbitText = GetValue(args, "--cam-orbit");
        string? rollText = GetValue(args, "--cam-roll");
        string? fovText = GetValue(args, "--cam-fov");
        string? nearText = GetValue(args, "--cam-near");
        string? farText = GetValue(args, "--cam-far");

        bool any = frame is not null || eyeText is not null || targetText is not null || orbitText is not null
            || rollText is not null || fovText is not null || nearText is not null || farText is not null;
        if (!any)
            return true;

        var parsed = new CameraShot();
        parsed._frameToken = (frame ?? "world").Trim();
        if (parsed._frameToken.Equals("world", StringComparison.OrdinalIgnoreCase))
        {
            parsed._kind = FrameKind.World;
            parsed._frameToken = "world";
        }
        else if (parsed._frameToken.StartsWith("body:", StringComparison.OrdinalIgnoreCase))
        {
            parsed._kind = FrameKind.Body;
            parsed._bodyId = parsed._frameToken[5..].Trim();
            parsed._frameToken = "body:" + parsed._bodyId;
            if (parsed._bodyId.Length == 0)
            {
                error = "--cam-frame body:<id> needs a celestial body id";
                return false;
            }
        }
        else if (parsed._frameToken.Equals("vessel", StringComparison.OrdinalIgnoreCase))
        {
            parsed._kind = FrameKind.Vessel;
            parsed._frameToken = "vessel";
        }
        else
        {
            error = $"unknown camera frame '{parsed._frameToken}' (use world, body:<id> or vessel)";
            return false;
        }

        if (targetText is null)
        {
            error = "free camera needs --cam-target";
            return false;
        }

        if (!TryParsePoint(targetText, parsed._kind == FrameKind.Body, out LocalPoint target, out error))
            return false;
        parsed._target = target;

        if (eyeText is not null && orbitText is not null)
        {
            error = "use either --cam-eye or --cam-orbit, not both";
            return false;
        }

        if (eyeText is not null)
        {
            if (!TryParsePoint(eyeText, parsed._kind == FrameKind.Body, out LocalPoint eye, out error))
                return false;
            parsed._eye = eye;
        }
        else if (orbitText is not null)
        {
            string[] parts = orbitText.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length != 3
                || !TryDouble(parts[0], out parsed._azimuthDeg)
                || !TryDouble(parts[1], out parsed._elevationDeg)
                || !TryDouble(parts[2], out parsed._orbitDistance))
            {
                error = "--cam-orbit expects azimuth,elevation,distance (degrees, degrees, metres)";
                return false;
            }
            if (parsed._orbitDistance <= 0.0)
            {
                error = "--cam-orbit distance must be greater than zero";
                return false;
            }
            if (parsed._elevationDeg < -90.0 || parsed._elevationDeg > 90.0)
            {
                error = "--cam-orbit elevation must be within -90..90 degrees";
                return false;
            }
            parsed._orbit = true;
        }
        else
        {
            error = "free camera needs --cam-eye or --cam-orbit";
            return false;
        }

        if (rollText is not null && !TryDouble(rollText, out parsed._rollDeg))
        {
            error = "--cam-roll expects degrees";
            return false;
        }

        if (fovText is not null)
        {
            if (!TryDouble(fovText, out double fov) || fov < 5.0 || fov > 120.0)
            {
                error = "--cam-fov must be within 5..120 degrees";
                return false;
            }
            parsed._fovDeg = fov;
        }

        if (nearText is not null)
        {
            if (!TryDouble(nearText, out double near) || near <= 0.0)
            {
                error = "--cam-near must be greater than zero";
                return false;
            }
            parsed._near = near;
        }

        if (farText is not null)
        {
            if (!TryDouble(farText, out double far) || far <= 0.0)
            {
                error = "--cam-far must be greater than zero";
                return false;
            }
            parsed._far = far;
        }

        if (parsed._near is { } nearValue && parsed._far is { } farValue && farValue <= nearValue)
        {
            error = "--cam-far must be greater than --cam-near";
            return false;
        }

        shot = parsed;
        return true;
    }

    public ViewerCamera Resolve(
        StarSystem system,
        double simTime,
        Quat vesselOrientation,
        Double3 vesselWorld,
        double defaultFovY,
        out double fovY,
        out Double3 targetWorld,
        out string frameToken)
    {
        fovY = _fovDeg is { } fovDeg ? fovDeg * Math.PI / 180.0 : defaultFovY;
        frameToken = _frameToken;

        CelestialBody? body = null;
        Double3 origin = Double3.Zero;
        double bodyRotation = 0.0;
        switch (_kind)
        {
            case FrameKind.Body:
                body = system.Require(_bodyId!);
                origin = body.AbsolutePositionAt(simTime);
                bodyRotation = body.RotationAngleAt(simTime);
                break;
            case FrameKind.Vessel:
                origin = vesselWorld;
                break;
        }

        Double3 targetLocal = ToLocal(_target, body);
        Double3 eyeLocal;
        if (_orbit)
        {
            double az = _azimuthDeg * Math.PI / 180.0;
            double el = _elevationDeg * Math.PI / 180.0;
            double ce = Math.Cos(el);
            var offset = new Double3(
                _orbitDistance * ce * Math.Cos(az),
                _orbitDistance * Math.Sin(el),
                _orbitDistance * ce * Math.Sin(az)
            );
            eyeLocal = targetLocal + offset;
        }
        else
        {
            eyeLocal = ToLocal(_eye!.Value, body);
        }

        Double3 eyeWorld = FrameToWorldPoint(eyeLocal, origin, bodyRotation, vesselOrientation, vesselWorld, _kind);
        targetWorld = FrameToWorldPoint(targetLocal, origin, bodyRotation, vesselOrientation, vesselWorld, _kind);

        Double3 upHint = _kind switch
        {
            FrameKind.Body => targetWorld - origin,
            FrameKind.Vessel => vesselOrientation.Rotate(Double3.UnitY),
            _ => Double3.UnitY,
        };
        if (upHint.LengthSquared < 1e-12)
            upHint = _kind == FrameKind.Body
                ? RotateY(Double3.UnitY, bodyRotation)
                : _kind == FrameKind.Vessel
                    ? vesselOrientation.Rotate(Double3.UnitZ)
                    : Double3.UnitY;

        ViewerCamera camera = ViewerCamera.LookAt(eyeWorld, targetWorld - eyeWorld, upHint, fovY, 0.01);
        if (Math.Abs(_rollDeg) > 1e-9)
        {
            double roll = _rollDeg * Math.PI / 180.0;
            Double3 rolledUp = (camera.Up * Math.Cos(roll)) - (camera.Right * Math.Sin(roll));
            camera = ViewerCamera.LookAt(eyeWorld, camera.Forward, rolledUp, fovY, 0.01);
        }

        return camera;
    }

    private static Double3 ToLocal(LocalPoint point, CelestialBody? body)
    {
        if (!point.IsGeographic)
            return new Double3(point.A, point.B, point.C);

        double lat = point.A * Math.PI / 180.0;
        double lon = point.B * Math.PI / 180.0;
        double radius = (body?.Radius ?? 0.0) + point.C;
        double cosLat = Math.Cos(lat);
        return new Double3(radius * cosLat * Math.Cos(lon), radius * Math.Sin(lat), radius * cosLat * Math.Sin(lon));
    }

    private static Double3 FrameToWorldPoint(
        Double3 local,
        Double3 origin,
        double bodyRotation,
        Quat vesselOrientation,
        Double3 vesselWorld,
        FrameKind kind)
    {
        return kind switch
        {
            FrameKind.World => local,
            FrameKind.Body => origin + RotateY(local, bodyRotation),
            FrameKind.Vessel => vesselWorld + vesselOrientation.Rotate(local),
            _ => local,
        };
    }

    private static Double3 RotateY(Double3 v, double angle)
    {
        double c = Math.Cos(angle);
        double s = Math.Sin(angle);
        return new Double3((c * v.X) + (s * v.Z), v.Y, (-s * v.X) + (c * v.Z));
    }

    private static bool TryParsePoint(string text, bool allowGeographic, out LocalPoint point, out string error)
    {
        point = default;
        error = "";
        string value = text.Trim();
        bool geographic = value.StartsWith("geo:", StringComparison.OrdinalIgnoreCase);
        if (geographic)
        {
            if (!allowGeographic)
            {
                error = "geo: coordinates are only valid with --cam-frame body:<id>";
                return false;
            }
            value = value[4..];
        }

        string[] parts = value.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 3
            || !TryDouble(parts[0], out double a)
            || !TryDouble(parts[1], out double b)
            || !TryDouble(parts[2], out double c))
        {
            error = geographic
                ? "geo point expects geo:latitude,longitude,altitude"
                : "camera point expects x,y,z in frame coordinates";
            return false;
        }

        if (geographic && (a < -90.0 || a > 90.0 || b < -360.0 || b > 360.0))
        {
            error = "geo latitude must be -90..90 and longitude -360..360 degrees";
            return false;
        }

        point = new LocalPoint(geographic, a, b, c);
        return true;
    }

    private static bool TryDouble(string text, out double value) =>
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private static string? GetValue(string[] args, string flag)
    {
        int index = Array.LastIndexOf(args, flag);
        if (index < 0)
            return null;
        return index + 1 < args.Length ? args[index + 1] : "";
    }
}
