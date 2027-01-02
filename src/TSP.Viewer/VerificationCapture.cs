using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using TSP.Render;

namespace TSP.Viewer;

/// <summary>
///     Executes an explicitly requested verification capture set in one frozen frame and writes the PNGs plus
///     manifest.json. It never adds an implicit <c>all</c> shot: the layer expressions are exactly what the caller
///     asked for.
/// </summary>
internal static class VerificationCapture
{
    internal sealed record ShotRecord(
        int Index,
        string Expression,
        VerificationLayer Mask,
        string File,
        string[] Layers,
        string[] Warnings,
        string[] RenderedPasses
    );

    public static string[] Capture(
        RenderHost host,
        Scene scene,
        IReadOnlyList<string> expressions,
        IReadOnlyList<VerificationLayer> masks,
        string outDir,
        bool temporary,
        string viewMode,
        string? sceneLabel,
        long captureFrame,
        double simTime,
        in ViewerCamera camera,
        double near,
        double far,
        double fovY,
        string[] commandLineArgs)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(expressions);
        ArgumentNullException.ThrowIfNull(masks);
        if (expressions.Count != masks.Count)
            throw new ArgumentException("layer expressions and masks differ in length");

        Directory.CreateDirectory(outDir);
        var records = new List<ShotRecord>(expressions.Count);
        var files = new List<string>(expressions.Count);

        for (int i = 0; i < expressions.Count; i++)
        {
            string expression = expressions[i];
            VerificationLayer mask = masks[i];
            scene.VerificationMask = mask;

            host.Draw(scene);
            string slug = FileSlug(expression);
            string file = Path.Combine(outDir, $"{i:00}-{slug}.png");
            string written = host.SaveLastFrame(file);
            files.Add(written);

            LayerFramePlan plan = LayerFramePlan.Build(scene, uiPresent: true);
            string[] warnings = LayerFramePlan.Warnings(mask, uiPresent: true);
            string[] passes = RenderedPasses(scene, plan);
            records.Add(new ShotRecord(i, expression, mask, written, VerificationLayers.Ids(mask), warnings, passes));

            Log.Info(
                $"[verify] shot {i}: layer='{expression}' ({VerificationLayers.FormatMask(mask)}) "
                + $"-> {written} ({host.Width}x{host.Height})"
            );
            Console.WriteLine($"SHOT={written}");
            foreach (string warning in warnings)
                Console.WriteLine($"WARN={warning}");
        }

        string manifest = Path.Combine(outDir, "manifest.json");
        WriteManifest(
            manifest,
            temporary,
            viewMode,
            sceneLabel,
            captureFrame,
            simTime,
            host.Width,
            host.Height,
            camera,
            near,
            far,
            fovY,
            expressions.Count,
            records,
            commandLineArgs
        );
        Console.WriteLine($"MANIFEST={manifest}");
        return files.ToArray();
    }

    private static void WriteManifest(
        string path,
        bool temporary,
        string viewMode,
        string? sceneLabel,
        long captureFrame,
        double simTime,
        int width,
        int height,
        in ViewerCamera camera,
        double near,
        double far,
        double fovY,
        int requestedCount,
        IReadOnlyList<ShotRecord> shots,
        string[] commandLineArgs)
    {
        string temp = path + ".tmp";
        using (var stream = File.Create(temp))
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", 1);
            writer.WriteString("catalogVersion", VerificationLayers.CatalogVersion);
            writer.WriteString("generatedAtUtc", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteBoolean("temporary", temporary);
            writer.WriteString("view", viewMode);
            if (sceneLabel is null)
                writer.WriteNull("scene");
            else
                writer.WriteString("scene", sceneLabel);

            writer.WriteStartArray("commandLine");
            foreach (string arg in commandLineArgs)
                writer.WriteStringValue(arg);
            writer.WriteEndArray();

            writer.WriteNumber("frame", captureFrame);
            writer.WriteNumber("simTime", simTime);
            writer.WriteNumber("width", width);
            writer.WriteNumber("height", height);
            writer.WriteBoolean("sameFrame", requestedCount > 1);

            writer.WriteStartObject("camera");
            writer.WriteNumber("fovDeg", fovY * 180.0 / Math.PI);
            writer.WriteNumber("near", near);
            writer.WriteNumber("far", far);
            WriteVector(writer, "eye", camera.Eye);
            WriteVector(writer, "forward", camera.Forward);
            WriteVector(writer, "up", camera.Up);
            WriteVector(writer, "right", camera.Right);
            writer.WriteEndObject();

            writer.WriteStartArray("shots");
            foreach (ShotRecord shot in shots)
            {
                writer.WriteStartObject();
                writer.WriteNumber("index", shot.Index);
                writer.WriteString("expression", shot.Expression);
                writer.WriteString("mask", "0x" + ((ulong)shot.Mask).ToString("X", CultureInfo.InvariantCulture));
                writer.WriteString("file", shot.File);
                writer.WriteStartArray("layers");
                foreach (string layer in shot.Layers)
                    writer.WriteStringValue(layer);
                writer.WriteEndArray();
                writer.WriteStartArray("warnings");
                foreach (string warning in shot.Warnings)
                    writer.WriteStringValue(warning);
                writer.WriteEndArray();
                writer.WriteStartArray("renderedPasses");
                foreach (string pass in shot.RenderedPasses)
                    writer.WriteStringValue(pass);
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        File.Move(temp, path, overwrite: true);
    }

    private static void WriteVector(Utf8JsonWriter writer, string name, TSP.Core.Numerics.Double3 value)
    {
        writer.WriteStartObject(name);
        writer.WriteNumber("x", value.X);
        writer.WriteNumber("y", value.Y);
        writer.WriteNumber("z", value.Z);
        writer.WriteEndObject();
    }

    private static string[] RenderedPasses(Scene scene, LayerFramePlan plan)
    {
        var passes = new List<string>();
        if (plan.DrawSky) passes.Add("sky");
        if (plan.Has(VerificationLayer.Terrain | VerificationLayer.Vessel | VerificationLayer.Plume)) passes.Add("scene-objects");
        if (plan.DrawOcean) passes.Add("ocean");
        if (plan.DrawClouds) passes.Add("clouds");
        if (plan.DrawAurora) passes.Add("aurora");
        if (plan.DrawTransparent) passes.Add("transparent");
        if (plan.DrawPlume) passes.Add("plume");
        if (plan.DrawPlasma) passes.Add("plasma");
        if (plan.DrawParticles) passes.Add("particles");
        if (plan.DrawLines) passes.Add("lines");
        if (plan.DrawAtmosphere) passes.Add("atmosphere");
        if (plan.DrawBloom) passes.Add("bloom");
        if (plan.DrawUi) passes.Add("ui");
        if (plan.NeedsShadows && scene.ShadowCaster is not null) passes.Add("support:sun-shadow");
        if (plan.NeedsPointShadows && scene.PointShadowEnabled) passes.Add("support:point-shadow");
        if (plan.NeedsAirstream) passes.Add("support:airstream");
        if (plan.NeedsProbeCapture && scene.ReflectionProbeEnabled) passes.Add("support:probe");
        if (plan.NeedsPlanarReflection && scene.PlanarReflectionEnabled) passes.Add("support:planar-reflection");
        if (plan.DrawPlume && scene.Plume == PlumeStyle.Solver) passes.Add("support:plume-solver");
        return passes.ToArray();
    }

    private static string FileSlug(string expression)
    {
        string value = expression.Trim();
        foreach (char invalid in Path.GetInvalidFileNameChars())
            value = value.Replace(invalid, '_');
        value = value.Replace('/', '_').Replace('\\', '_').Replace(' ', '_');
        return value.Length <= 64 ? value : value[..64];
    }
}
