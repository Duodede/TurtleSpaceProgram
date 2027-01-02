namespace TSP.Render;

/// <summary>
///     Per-frame verification gate computed once from <see cref="Scene.VerificationMask" />. Every pass asks this plan
///     instead of testing layer bits in isolation, and every support pass uses the same object filter so hidden layers
///     cannot leak through shadows, probes or reflections.
/// </summary>
public readonly struct LayerFramePlan
{
    private LayerFramePlan(VerificationLayer mask, bool uiPresent)
    {
        Mask = mask;
        UiPresent = uiPresent;
    }

    public VerificationLayer Mask { get; }

    private bool UiPresent { get; }

    public bool DrawSky => Has(VerificationLayer.Sky);

    public bool DrawOcean => Has(VerificationLayer.Ocean);

    public bool DrawClouds => Has(VerificationLayer.Clouds);

    public bool DrawAurora => Has(VerificationLayer.Aurora);

    public bool DrawTransparent => Has(VerificationLayer.Transparent);

    public bool DrawPlume => Has(VerificationLayer.Plume);

    public bool DrawPlasma => Has(VerificationLayer.Plasma);

    public bool DrawParticles => Has(VerificationLayer.Particles);

    public bool DrawLines => Has(VerificationLayer.Lines);

    public bool DrawAtmosphere => Has(VerificationLayer.Atmosphere);

    public bool DrawBloom => Has(VerificationLayer.Bloom);

    public bool DrawUi => UiPresent && Has(VerificationLayer.Ui);

    /// <summary>One of the passes in the particle stage (particles, plasma, plume) is visible.</summary>
    public bool DrawParticleStage => DrawParticles || DrawPlasma || DrawPlume;

    /// <summary>Opaque PBR geometry that reads sun shadows.</summary>
    public bool HasShadedGeometry => Has(VerificationLayer.Terrain | VerificationLayer.Vessel | VerificationLayer.Plume);

    /// <summary>Geometry that may sample planar/probe reflections.</summary>
    public bool HasReflectiveGeometry => Has(
        VerificationLayer.Terrain | VerificationLayer.Vessel | VerificationLayer.Transparent | VerificationLayer.Plume
    );

    public bool NeedsShadows => HasShadedGeometry;

    public bool NeedsPointShadows => HasShadedGeometry;

    public bool NeedsAirstream => DrawPlasma;

    public bool NeedsProbeCapture => HasReflectiveGeometry;

    public bool NeedsPlanarReflection => HasReflectiveGeometry;

    public static LayerFramePlan Build(Scene scene, bool uiPresent)
    {
        ArgumentNullException.ThrowIfNull(scene);
        return new LayerFramePlan(scene.VerificationMask, uiPresent);
    }

    public bool Has(VerificationLayer layers) => (Mask & layers) != 0;

    /// <summary>
    ///     Whether an object contributes to a pass filtered by visible layers. Untagged host objects (Layer == 0) keep
    ///     the historical behaviour and belong to <see cref="VerificationLayer.Vessel" />.
    /// </summary>
    public static bool ObjectVisible(Scene scene, in SceneObject sceneObject)
    {
        VerificationLayer layer = sceneObject.Layer == VerificationLayer.None
            ? VerificationLayer.Vessel
            : sceneObject.Layer;
        return (scene.VerificationMask & layer) != 0;
    }

    public static bool ObjectVisible(VerificationLayer mask, in SceneObject sceneObject)
    {
        VerificationLayer layer = sceneObject.Layer == VerificationLayer.None
            ? VerificationLayer.Vessel
            : sceneObject.Layer;
        return (mask & layer) != 0;
    }

    /// <summary>Non-fatal warnings shown in the manifest and terminal output.</summary>
    public static string[] Warnings(VerificationLayer mask, bool uiPresent)
    {
        var warnings = new System.Collections.Generic.List<string>();
        if ((mask & VerificationLayer.Bloom) != 0
            && (mask & ~(VerificationLayer.Bloom | VerificationLayer.Atmosphere)) == 0)
        {
            warnings.Add("bloom has no visible source layer in this selection; the image may be almost entirely black");
        }

        if ((mask & VerificationLayer.Ui) != 0 && !uiPresent)
        {
            warnings.Add("ui was requested but this frame has no UI draw data");
        }

        return warnings.ToArray();
    }
}
