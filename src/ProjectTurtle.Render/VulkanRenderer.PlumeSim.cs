using System;
using System.IO;
using Brutal;
using Brutal.Numerics;
using Brutal.ShaderCApi;
using Brutal.Strings;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;

namespace ProjectTurtle.Render;

/// <summary>
///     Runtime plume solver wiring: a compute pipeline that relaxes a three dimensional compressible flow field per
///     engine, and the three dimensional texture the volume shader then integrates.
///     <para>
///         The field is stored in one device-local buffer holding both halves of a ping-pong pair (the shader reads
///         <c>readBase</c> and writes <c>writeBase</c> in the same allocation, so a step never needs a descriptor
///         rewrite). A resolve pass packs the conserved state into an RGBA16F volume that the plume pass samples
///         with one trilinear fetch, which is why the solved plume has no seams: there is no window, no layer blend
///         and no envelope to cut against.
///     </para>
/// </summary>
public sealed partial class VulkanRenderer
{
    /// <summary>Compute workgroup of the solver stages; the dispatch rounds up.</summary>
    private const int SimWorkgroupX = 8;
    private const int SimWorkgroupY = 8;
    private const int SimWorkgroupZ = 4;

    /// <summary>
    ///     Solver steps per frame for the whole scene, shared between the live engines. The solver marches physical
    ///     time, so this is the knob that sets how much simulated time each frame buys: one step advances the jet by
    ///     <c>TimeStep</c> seconds (well under a microsecond), which is a small fraction of a cell, so the substeps
    ///     are what make the flow move at all.
    ///     <para>
    ///         It cannot be raised enough to match reality. A kerosene plume leaves the nozzle at 2.6 km/s and crosses
    ///         its own box in about 3 ms, so a 60 Hz frame covers forty metres of travel: at one-to-one time the gas
    ///         would jump past every cell it just entered and the solve would be pure noise. Real footage of a rocket
    ///         looks like a steady flame for exactly that reason. The plume is therefore simulated in slow motion -
    ///         but simulated, in time, with the CFL bound respected, rather than relaxed to a fixed point. With the
    ///         default budget a jet crosses its own box in a few seconds.
    ///     </para>
    /// </summary>
    private const int SimSubstepBudget = 16;

    /// <summary>Fewest steps an engine gets when the scene has more engines than the budget can feed.</summary>
    private const int SimMinSubsteps = 2;

    /// <summary>
    ///     Coarse solve used as the state target while the ambient pressure moves. Its cells are about three times
    ///     the fine grid's, so its CFL step is that much larger and it reaches a new boundary in a fraction of a
    ///     second, where the fine physical march would take tens of seconds. It is not displayed; it only tells the
    ///     fine field what the current pressure's density and temperature look like.
    /// </summary>
    private const int SimCoarseGridLateral = 32;

    private const int SimCoarseGridAxial = 40;

    private const int SimCoarseCellCount = SimCoarseGridLateral * SimCoarseGridLateral * SimCoarseGridAxial;

    /// <summary>Physical steps the coarse solve takes per frame, per engine.</summary>
    private const int SimCoarseSteps = 48;

    /// <summary>Time constant the solver box follows a pressure step with, seconds.</summary>
    private const float SimPressureSmoothingSeconds = 0.10f;

    /// <summary>Relative box change that triggers a physical remap of the stored field; below it the misalignment is invisible.</summary>
    private const float SimRemapFraction = 0.03f;

    /// <summary>Fine-field relaxation rate per decade of un-converged pressure change, per frame.</summary>
    private const float SimRelaxPerDecade = 8.0f;

    /// <summary>Largest relaxation rate one frame may use, so the fine detail is not erased in a single frame.</summary>
    private const float SimRelaxMaxRate = 0.25f;

    /// <summary>Reference pressures the ladder is solved at, atmospheres. The display interpolates between them.</summary>
    private static readonly float[] RungPressures = [1.0f, 0.1f, 0.0f];

    /// <summary>Steps each reference field is marched for before it is frozen; matches a 300-frame bench run.</summary>
    private const int RungWarmupSteps = 9600;

    /// <summary>Steps per frame each warming reference field takes (all rungs and engines share the frame).</summary>
    private const int RungStepsPerFrame = 24;

    /// <summary>Waterfall's density exponent: the ladder is interpolated in this normalized density, not in pressure.</summary>
    private const float RungDensityExponent = 0.5128f;

    /// <summary>Fixed display grid the blend target is allocated at; matches the solver's default grid.</summary>
    private const int DisplayGridLateral = PlumeSimDomain.DefaultGridLateral;
    private const int DisplayGridAxial = PlumeSimDomain.DefaultGridAxial;

    /// <summary>
    ///     How long a freshly seeded field takes to fade its emission in, seconds. The seed is already shaped like a
    ///     jet, so this exists to keep the box from flashing on, not to wait for the solve; it is deliberately well
    ///     inside the one second a start sequence is allowed to take.
    /// </summary>
    private const float SimWarmupSeconds = 0.20f;

    private DescriptorSetLayoutEx _simComputeSetLayout = null!;
    private DescriptorSetLayoutEx _simDisplaySetLayout = null!;
    private DescriptorSetLayoutEx _simRelaxSetLayout = null!;
    private DescriptorSetLayoutEx _simBlendSetLayout = null!;
    private VkPipelineLayout _simPipelineLayout;
    private VkPipelineLayout _simRelaxPipelineLayout;
    private VkPipelineLayout _simBlendPipelineLayout;
    private VkPipelineLayout _plumePipelineLayout;
    private DescriptorPoolEx _simDescriptorPool = null!;
    private VkPipeline _simClearPipeline;
    private VkPipeline _simStepPipeline;
    private VkPipeline _simRemapPipeline;
    private VkPipeline _simRelaxPipeline;
    private VkPipeline _simBlendPipeline;
    private VkPipeline _simResolvePipeline;
    private VkSampler _simSampler;
    private VkFormat _simVolumeFormat;
    private readonly PlumeSimSlot?[] _simSlots = new PlumeSimSlot?[Scene.MaxPlumes];
    private readonly PlumeSimSlot?[] _coarseSlots = new PlumeSimSlot?[Scene.MaxPlumes];
    private readonly PlumeSimSlot?[,] _rungSlots = new PlumeSimSlot?[Scene.MaxPlumes, 3];
    private readonly PlumeDisplaySlot?[] _displaySlots = new PlumeDisplaySlot?[Scene.MaxPlumes];
    private readonly PlumeLadderGpu?[] _ladderGpu = new PlumeLadderGpu?[Scene.MaxPlumes];
    private readonly bool[] _ladderTried = new bool[Scene.MaxPlumes];
    private readonly PlumeSimSlot?[] _bakeSlots = new PlumeSimSlot?[Scene.MaxPlumes];

    /// <summary>
    ///     Bake mode: solve one field at the live pressure each frame and expose it to <c>--plume-dump</c>, instead of
    ///     blending a ladder. The ladder generator drives this, so every rung is a pure solve and never a blended one.
    /// </summary>
    public bool PlumeBakeMode { get; set; }

    /// <summary>Directory holding the baked <c>*.plumeladder</c> files; the host resolves <c>assets/plumes</c> for it.</summary>
    public string? PlumeLadderDirectory { get; set; }

    /// <summary>
    ///     Loads every engine's baked ladder before the first frame. The decompression and upload cost a second or two;
    ///     paying it here makes start-up a load instead of a first-frame stutter.
    /// </summary>
    public void PrewarmPlumeLadders(Scene scene)
    {
        var limit = Math.Min(scene.PlumeCount, Scene.MaxPlumes);
        for (var i = 0; i < limit; i++)
        {
            var plume = scene.Plumes[i];
            if (plume.EffectiveThrottle <= 0.001f)
                continue;

            LoadLadder(i, plume);
        }
    }


    /// <summary>
    ///     Simulated seconds owed to each engine, carried between frames so the plume advances in proportion to the
    ///     wall clock instead of in proportion to the frame count.
    /// </summary>
    private readonly double[] _simOwed = new double[Scene.MaxPlumes];

    /// <summary>Length of the frame being recorded, seconds; the plume solver advances by it.</summary>
    public float FrameDeltaSeconds { get; set; } = 1.0f / 60.0f;

    /// <summary>Prints the solver box once per boundary-condition change; a one line answer to 'why is it shaped like that'.</summary>
    public bool PlumeSimDebug { get; set; }

    /// <summary>Steps the solver runs per frame, for profiling; null uses the automatic budget.</summary>
    public int? PlumeSolverStepsOverride { get; set; }

    /// <summary>
    ///     Debug (S0 calibration): local pseudo-time steps run once on a freshly seeded field, so the steady shape
    ///     the pressure servo converges to can be compared with the field a physical march reaches.
    /// </summary>
    public int PlumeLocalSettleSteps { get; set; }

    /// <summary>
    ///     Debug (S0 calibration): grow/shrink remap round trips run once on a freshly seeded field, without
    ///     stepping, to measure how much the trilinear transport itself blurs the field.
    /// </summary>
    public int PlumeRemapTestCount { get; set; }

    /// <summary>
    ///     Debug (S0 calibration): local CFL the settle steps use. The physical march always uses
    ///     <see cref="PlumeSimDomain.Cfl" />; this only exists to probe the pseudo-time scheme's stability.
    /// </summary>
    public float PlumeLocalCfl { get; set; } = PlumeSimDomain.Cfl;

    /// <summary>
    ///     Debug (S0 calibration): relative box change each remap round trip uses. 1.0 makes a round trip the
    ///     identity, which is the control that tells a real interpolation loss from a bug in the mapping.
    /// </summary>
    public float PlumeRemapTestScale { get; set; } = 1.01f;

    private unsafe void CreatePlumeSolver()
    {
        // RGBA16F is the display volume: half the bandwidth of 32F and precision is irrelevant for a glow that lands
        // in an HDR target with an exposure on top. R32G32B32A32F is the fallback for devices without storage
        // support for the half format.
        ReadOnlySpan<VkFormat> candidates = [VkFormat.R16G16B16A16SFloat, VkFormat.R32G32B32A32SFloat];
        var format = VkFormat.Undefined;
        foreach (var candidate in candidates)
        {
            var properties = new VkFormatProperties();
            _physicalDevice.GetFormatProperties(candidate, ref properties);
            if ((properties.OptimalTilingFeatures & VkFormatFeatureFlags.StorageImageBit) != 0 &&
                (properties.OptimalTilingFeatures & VkFormatFeatureFlags.SampledImageFilterLinearBit) != 0)
            {
                format = candidate;
                break;
            }
        }

        if (format == VkFormat.Undefined)
            throw new InvalidOperationException(
                "This device cannot store and linearly filter a 3D floating point volume, which the plume solver needs"
            );

        _simVolumeFormat = format;

        Span<VkDescriptorSetLayoutBinding> computeBindings =
        [
            new()
            {
                Binding = 0,
                DescriptorType = VkDescriptorType.StorageBuffer,
                DescriptorCount = 1,
                StageFlags = VkShaderStageFlags.ComputeBit,
            },
            new()
            {
                Binding = 1,
                DescriptorType = VkDescriptorType.StorageImage,
                DescriptorCount = 1,
                StageFlags = VkShaderStageFlags.ComputeBit,
            },
        ];

        _simComputeSetLayout = _device.CreateDescriptorSetLayout(
            new DescriptorSetLayoutEx.CreateInfo { Bindings = computeBindings },
            null
        );

        Span<VkDescriptorSetLayoutBinding> displayBindings =
        [
            new()
            {
                Binding = 0,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                DescriptorCount = 1,
                StageFlags = VkShaderStageFlags.FragmentBit,
            },
        ];

        _simDisplaySetLayout = _device.CreateDescriptorSetLayout(
            new DescriptorSetLayoutEx.CreateInfo { Bindings = displayBindings },
            null
        );

        Span<VkDescriptorSetLayoutBinding> relaxBindings =
        [
            new()
            {
                Binding = 0,
                DescriptorType = VkDescriptorType.StorageBuffer,
                DescriptorCount = 1,
                StageFlags = VkShaderStageFlags.ComputeBit,
            },
            new()
            {
                Binding = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                DescriptorCount = 1,
                StageFlags = VkShaderStageFlags.ComputeBit,
            },
        ];

        _simRelaxSetLayout = _device.CreateDescriptorSetLayout(
            new DescriptorSetLayoutEx.CreateInfo { Bindings = relaxBindings },
            null
        );

        Span<VkDescriptorSetLayoutBinding> blendBindings =
        [
            new()
            {
                Binding = 0,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                DescriptorCount = 1,
                StageFlags = VkShaderStageFlags.ComputeBit,
            },
            new()
            {
                Binding = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                DescriptorCount = 1,
                StageFlags = VkShaderStageFlags.ComputeBit,
            },
            new()
            {
                Binding = 2,
                DescriptorType = VkDescriptorType.StorageImage,
                DescriptorCount = 1,
                StageFlags = VkShaderStageFlags.ComputeBit,
            },
        ];

        _simBlendSetLayout = _device.CreateDescriptorSetLayout(
            new DescriptorSetLayoutEx.CreateInfo { Bindings = blendBindings },
            null
        );

        Span<VkDescriptorPoolSize> poolSizes =
        [
            new() { Type = VkDescriptorType.StorageBuffer, DescriptorCount = Scene.MaxPlumes * 4 },
            new() { Type = VkDescriptorType.StorageImage, DescriptorCount = Scene.MaxPlumes * 4 },
            new() { Type = VkDescriptorType.CombinedImageSampler, DescriptorCount = Scene.MaxPlumes * 6 },
        ];

        _simDescriptorPool = _device.CreateDescriptorPool(
            new DescriptorPoolEx.CreateInfo { MaxSets = Scene.MaxPlumes * 8, PoolSizes = poolSizes },
            null
        );

        Span<VkPushConstantRange> computePush =
        [
            new()
            {
                StageFlags = VkShaderStageFlags.ComputeBit,
                Offset = new ByteSize32(0),
                Size = new ByteSize32((uint)ByteSize.Of<PlumeSimConstants>().Bytes),
            },
        ];

        _simPipelineLayout = _device.CreatePipelineLayout([_simComputeSetLayout.Handle], computePush, null);
        _simRelaxPipelineLayout = _device.CreatePipelineLayout([_simRelaxSetLayout.Handle], computePush, null);
        _simBlendPipelineLayout = _device.CreatePipelineLayout([_simBlendSetLayout.Handle], computePush, null);

        // The plume pass keeps the scene set at 0 and takes the solved volume at 1, so one draw per engine can
        // pick its own field without a descriptor array or a dynamic sampler index.
        Span<VkPushConstantRange> plumePush =
        [
            new()
            {
                StageFlags = VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                Offset = new ByteSize32(0),
                Size = new ByteSize32((uint)ByteSize.Of<PlumeConstants>().Bytes),
            },
        ];

        _plumePipelineLayout = _device.CreatePipelineLayout([_setLayout, _simDisplaySetLayout.Handle], plumePush, null);

        // The plume push block grew by two vec4s for the pressure morph. Every desktop implementation provides at
        // least 128 bytes; 160 is in practice universal, but the spec does not guarantee it, so fail loudly rather
        // than silently drop the morph parameters if this device cannot carry them.
        var pushLimit = _physicalDevice.GetProperties().Limits.MaxPushConstantsSize;
        var plumePushBytes = (int)ByteSize.Of<PlumeConstants>().Bytes;
        if (pushLimit < plumePushBytes)
            throw new InvalidOperationException(
                $"This device allows {pushLimit} bytes of push constants but the plume pass needs {plumePushBytes} "
                + "(the pressure morph adds two vec4s); packing them into a uniform buffer is the fallback"
            );

        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();

        VkPipeline CompileCompute(string glsl, VkPipelineLayout layout)
        {
            using var spirv = compiler.Compile(
                Utf8.GetBytes(glsl),
                ShaderKind.ComputeShader,
                "sim"u8,
                "main"u8,
                options
            );

            var module = ShaderModuleExtensions.FromSpirv(
                _device,
                new ReadOnlySpan<byte>(spirv.GetBytes(), (int)spirv.GetLength()),
                null
            );

            var info = new VkComputePipelineCreateInfo
            {
                Stage = Presets.ShaderStage.Compute(module),
                Layout = layout,
            };

            var pipeline = _device.CreateComputePipeline(VkPipelineCache.NullHandle, info, null);
            _device.DestroyShaderModule(module, null);
            return pipeline;
        }

        _simClearPipeline = CompileCompute(ShaderSources.PlumeSimClear, _simPipelineLayout);
        _simStepPipeline = CompileCompute(ShaderSources.PlumeSimStep, _simPipelineLayout);
        _simRemapPipeline = CompileCompute(ShaderSources.PlumeSimRemap, _simPipelineLayout);
        _simRelaxPipeline = CompileCompute(ShaderSources.PlumeSimRelax, _simRelaxPipelineLayout);
        _simBlendPipeline = CompileCompute(ShaderSources.PlumeSimBlend, _simBlendPipelineLayout);
        _simResolvePipeline = CompileCompute(
            ShaderSources.PlumeSimResolve(SimVolumeFormatName(_simVolumeFormat)),
            _simPipelineLayout
        );

        _simSampler = _device.CreateSampler(
            new VkSamplerCreateInfo
            {
                MagFilter = VkFilter.Linear,
                MinFilter = VkFilter.Linear,
                MipmapMode = VkSamplerMipmapMode.Nearest,
                AddressModeU = VkSamplerAddressMode.ClampToEdge,
                AddressModeV = VkSamplerAddressMode.ClampToEdge,
                AddressModeW = VkSamplerAddressMode.ClampToEdge,
                MaxLod = 0.0f,
            },
            null
        );

    }

    private static string SimVolumeFormatName(VkFormat format) =>
        format == VkFormat.R32G32B32A32SFloat ? "rgba32f" : "rgba16f";

    /// <summary>
    ///     Runs the solver for every live engine, then publishes each field into its display volume. Recorded at the
    ///     top of the frame so the plume pass reads a field that is already up to date.
    ///     <para>
    ///         Ambient pressure moves in two layers. The box follows a smoothed pressure and the stored gas is
    ///         physically remapped whenever the box moved far enough to matter, so the texture is never stretched.
    ///         The gas's state follows a much cheaper coarse solve of the same pressure: its cells are larger, so its
    ///         CFL step is larger and it reaches the new boundary in a fraction of a second, where the fine physical
    ///         march would take tens of seconds. The fine field is relaxed towards it at a rate driven by how much
    ///         pressure actually moved, so a static pressure leaves the settled field - and the current look - alone.
    ///     </para>
    /// </summary>
    private unsafe void RecordPlumeSimulation(Scene scene)
    {
        if (scene.PlumeCount <= 0)
            return;

        var limit = Math.Min(scene.PlumeCount, Scene.MaxPlumes);

        // The budget is for the whole scene, not per engine: nine engines should not cost nine times a plume.
        var live = 0;
        for (var i = 0; i < limit; i++)
        {
            if (scene.Plumes[i].EffectiveThrottle > 0.001f)
                live++;
        }

        var budget = live <= 1 ? SimSubstepBudget : Math.Max(SimMinSubsteps, SimSubstepBudget / live);
        var delta = MathF.Max(FrameDeltaSeconds, 1.0e-4f);
        var pressureBlend = 1.0f - MathF.Exp(-delta / SimPressureSmoothingSeconds);

        for (var i = 0; i < limit; i++)
        {
            var plume = scene.Plumes[i];
            if (plume.EffectiveThrottle <= 0.001f)
                continue;

            var terrain = RocketPlume.ComputeTerrain(plume, scene.GroundPlaneHeight, scene.GroundPlaneEnabled);
            var targetLog = MathF.Log(MathF.Max(plume.AtmosphericPressure, 1.0e-5f));

            var slot = _simSlots[i];
            var fresh = false;
            if (slot is null)
            {
                slot = CreateSimSlot(PlumeSimDomain.Create(plume, terrain));
                slot.LogPressure = targetLog;
                slot.LastTargetLog = targetLog;
                _simSlots[i] = slot;
                fresh = true;
                slot.Age = 0.0f;
            }
            else
            {
                slot.LogPressure += (targetLog - slot.LogPressure) * pressureBlend;
            }

            var effective = plume;
            effective.AtmosphericPressure = MathF.Exp(slot.LogPressure);
            slot.FieldPressure = effective.AtmosphericPressure;

            var desired = PlumeSimDomain.Create(effective, terrain);
            if (fresh || slot.Domain.CellCount != desired.CellCount || SimNeedsRemap(slot.Domain, desired))
            {
                if (!fresh && slot.Domain.CellCount == desired.CellCount)
                    RemapSimSlot(slot, desired);

                slot.Domain = desired;
                fresh = true;

                if (PlumeSimDebug)
                {
                    Console.WriteLine(
                        $"plume {i}: L={slot.Domain.Length:F2}m R={slot.Domain.HalfWidth:F2}m "
                        + $"pA={slot.Domain.AmbientPressure:F0}Pa p={effective.AtmosphericPressure:F5}atm remap"
                    );
                }
            }

            // Coarse state target: same box, much larger cells. It is not displayed; it only says what the current
            // pressure's density and temperature look like, and it catches up far faster than the fine march.
            var coarse = _coarseSlots[i];
            if (coarse is null || coarse.Domain.CellCount != SimCoarseCellCount)
            {
                coarse?.Dispose(_allocator);
                coarse = CreateSimSlot(
                    PlumeSimDomain.Create(effective, terrain, SimCoarseGridLateral, SimCoarseGridAxial)
                );
                _coarseSlots[i] = coarse;
            }

            var coarseDesired = PlumeSimDomain.Create(
                effective,
                terrain,
                SimCoarseGridLateral,
                SimCoarseGridAxial
            );
            if (coarse.Domain.CellCount != coarseDesired.CellCount || SimNeedsRemap(coarse.Domain, coarseDesired))
            {
                if (coarse.Domain.CellCount == coarseDesired.CellCount)
                    RemapSimSlot(coarse, coarseDesired);

                coarse.Domain = coarseDesired;
            }

            var coarseStep = coarse.Domain.TimeStep;
            for (var step = 0; step < SimCoarseSteps; step++)
            {
                var constants = coarse.Domain.Constants(
                    coarse.ReadBase,
                    coarse.WriteBase,
                    coarseStep,
                    coarse.Iterations
                );
                StepSim(constants, coarse, coarse.Domain);
                (coarse.ReadBase, coarse.WriteBase) = (coarse.WriteBase, coarse.ReadBase);
                coarse.Iterations++;
            }

            ResolveSim(coarse, false);

            // Fine field: the physical march. Its rate is the slow-motion factor the plume has always had; the
            // pressure response comes from the coarse relaxation below, not from making this march faster.
            var timeStep = slot.Domain.TimeStep;
            var rate = budget * timeStep * 60.0f;
            var owed = _simOwed[i] + (delta * rate);
            var steps = PlumeSolverStepsOverride
                ?? Math.Clamp((int)(owed / timeStep), 0, budget);
            _simOwed[i] = Math.Min(owed - (steps * timeStep), timeStep * budget);
            slot.Age += delta;

            for (var step = 0; step < steps; step++)
            {
                var constants = slot.Domain.Constants(slot.ReadBase, slot.WriteBase, timeStep, slot.Iterations);
                StepSim(constants, slot, slot.Domain);
                (slot.ReadBase, slot.WriteBase) = (slot.WriteBase, slot.ReadBase);
                slot.Iterations++;
            }

            // Pressure servo. The tokens are the pressure change that has not been handed to the coarse relaxation
            // yet; a static pressure keeps them at zero, which is what leaves the settled look byte-identical.
            var deltaLog = MathF.Abs(targetLog - slot.LastTargetLog);
            slot.LastTargetLog = targetLog;
            slot.PressureTokens = MathF.Min(slot.PressureTokens + deltaLog, 2.0f);

            var relaxRate = MathF.Min(slot.PressureTokens * SimRelaxPerDecade, SimRelaxMaxRate);
            if (relaxRate > 0.005f)
            {
                EnsureRelaxSet(slot, coarse);
                RunRelax(slot, coarse.Domain, relaxRate);
                slot.PressureTokens = MathF.Max(0.0f, slot.PressureTokens - (relaxRate / SimRelaxPerDecade));
                fresh = true;
            }

            if (steps == 0 && !fresh)
                continue;

            ResolveSim(slot, true);
        }
    }

    /// <summary>
    ///     Pressure response by interpolation over reference solves. Three fields are marched once at fixed ambient
    ///     pressures (1 / 0.1 / 0 atm) and then frozen; each frame the display volume is a blend of the two neighbours
    ///     of the current normalized density, sampled in the current pressure's box. This is the Waterfall/RealPlume
    ///     shape of the solution - a steady parameterization - except the samples are solved fields rather than
    ///     authored curves, so the settled look at a reference pressure is exactly the solver's.
    /// </summary>
    private unsafe void RecordPlumeLadderSolved(Scene scene)
    {
        if (scene.PlumeCount <= 0)
            return;

        var limit = Math.Min(scene.PlumeCount, Scene.MaxPlumes);
        var delta = MathF.Max(FrameDeltaSeconds, 1.0e-4f);
        var pressureBlend = 1.0f - MathF.Exp(-delta / SimPressureSmoothingSeconds);

        for (var i = 0; i < limit; i++)
        {
            var plume = scene.Plumes[i];
            if (plume.EffectiveThrottle <= 0.001f)
                continue;

            var terrain = RocketPlume.ComputeTerrain(plume, scene.GroundPlaneHeight, scene.GroundPlaneEnabled);
            var targetLog = MathF.Log(MathF.Max(plume.AtmosphericPressure, 1.0e-5f));

            var display = _displaySlots[i];
            if (display is null)
            {
                display = CreateDisplaySlot();
                display.LogPressure = targetLog;
                _displaySlots[i] = display;
            }
            else
            {
                display.LogPressure += (targetLog - display.LogPressure) * pressureBlend;
            }

            display.FieldPressure = MathF.Exp(display.LogPressure);
            var displayPlume = plume;
            displayPlume.AtmosphericPressure = display.FieldPressure;
            display.Domain = PlumeSimDomain.Create(displayPlume, terrain);
            display.Age += delta;

            // Reference fields. Each is marched for a fixed number of steps and then frozen: the blend is the
            // pressure response, so the rungs must not keep drifting away from the state they were solved at.
            for (var rung = 0; rung < RungPressures.Length; rung++)
            {
                var slot = _rungSlots[i, rung];
                if (slot is null)
                {
                    var rungPlume = plume;
                    rungPlume.AtmosphericPressure = RungPressures[rung];
                    slot = CreateSimSlot(PlumeSimDomain.Create(rungPlume, terrain));
                    slot.WarmupRemaining = RungWarmupSteps;
                    _rungSlots[i, rung] = slot;
                }

                if (slot.WarmupRemaining <= 0)
                    continue;

                var steps = Math.Min(RungStepsPerFrame, slot.WarmupRemaining);
                var timeStep = slot.Domain.TimeStep;
                for (var step = 0; step < steps; step++)
                {
                    var constants = slot.Domain.Constants(
                        slot.ReadBase,
                        slot.WriteBase,
                        timeStep,
                        slot.Iterations
                    );
                    StepSim(constants, slot, slot.Domain);
                    (slot.ReadBase, slot.WriteBase) = (slot.WriteBase, slot.ReadBase);
                    slot.Iterations++;
                }

                slot.WarmupRemaining -= steps;
                ResolveSim(slot, false);
            }

            var density = MathF.Pow(MathF.Max(plume.AtmosphericPressure, 0.0f), RungDensityExponent);
            PickRungs(density, out var lower, out var upper, out var weight);

            var lowerSlot = _rungSlots[i, lower];
            var upperSlot = _rungSlots[i, upper];
            if (lowerSlot is null || upperSlot is null)
                continue;

            EnsureBlendSet(display, lowerSlot, upperSlot);
            RunBlend(display, lowerSlot, upperSlot, weight);
        }
    }

    /// <summary>Bracketing reference fields for a normalized density, and the blend weight towards the upper one.</summary>
    private static void PickRungs(float density, out int lower, out int upper, out float weight)
    {
        var middle = MathF.Pow(RungPressures[1], RungDensityExponent);
        if (density >= middle)
        {
            lower = 0;
            upper = 1;
            // 0 at the sea-level rung, 1 at the 0.1 atm rung.
            weight = (1.0f - density) / MathF.Max(1.0f - middle, 1.0e-4f);
        }
        else
        {
            lower = 1;
            upper = 2;
            // 0 at the 0.1 atm rung, 1 at the vacuum rung.
            weight = 1.0f - (density / MathF.Max(middle, 1.0e-4f));
        }

        weight = Math.Clamp(weight, 0.0f, 1.0f);
    }

    /// <summary>Allocates the blend target: one display volume the plume pass samples, no solver state.</summary>
    private unsafe PlumeDisplaySlot CreateDisplaySlot()
    {
        var image = _device.CreateImage(
            new ImageEx.CreateInfo
            {
                Name = "plume-display",
                ImageType = VkImageType._3D,
                ImageFormat = _simVolumeFormat,
                ImageExtent = new VkExtent3D(DisplayGridLateral, DisplayGridLateral, DisplayGridAxial),
                ImageMipLevels = 1,
                ImageArrayLayers = 1,
                ImageSamples = VkSampleCountFlags._1Bit,
                ImageTiling = VkImageTiling.Optimal,
                ImageUsage = VkImageUsageFlags.StorageBit | VkImageUsageFlags.SampledBit,
                ImageSharingMode = VkSharingMode.Exclusive,
                ImageInitialLayout = VkImageLayout.Undefined,
            }
        );

        var view = image.CreateImageView(
            VkImageViewType._3D,
            image.GetFullRange(VkImageAspectFlags.ColorBit),
            null
        );

        TransitionVolume(image, VkAccessFlags.ShaderReadBit | VkAccessFlags.ShaderWriteBit);

        var set = _device.AllocateDescriptorSet(_simDescriptorPool, _simDisplaySetLayout);
        var sampled = new VkDescriptorImageInfo
        {
            Sampler = _simSampler,
            ImageView = view.VkImageView,
            ImageLayout = VkImageLayout.General,
        };

        Span<VkWriteDescriptorSet> writes =
        [
            new()
            {
                DstSet = set,
                DstBinding = 0,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = &sampled,
            },
        ];

        _device.UpdateDescriptorSets(writes, []);

        return new PlumeDisplaySlot
        {
            Volume = image,
            VolumeView = view,
            DisplaySet = set,
        };
    }

    /// <summary>Points the blend set at the two reference fields and the display target.</summary>
    private unsafe void EnsureBlendSet(PlumeDisplaySlot display, PlumeSimSlot lower, PlumeSimSlot upper)
    {
        var lowerHandle = lower.VolumeView.VkImageView.VkHandle;
        var upperHandle = upper.VolumeView.VkImageView.VkHandle;
        if (display.BlendSetReady && display.BlendLower == lowerHandle && display.BlendUpper == upperHandle)
            return;

        if (!display.BlendSetReady)
        {
            display.BlendSet = _device.AllocateDescriptorSet(_simDescriptorPool, _simBlendSetLayout);
            display.BlendSetReady = true;
        }

        var lowerInfo = new VkDescriptorImageInfo
        {
            Sampler = _simSampler,
            ImageView = lower.VolumeView.VkImageView,
            ImageLayout = VkImageLayout.General,
        };
        var upperInfo = new VkDescriptorImageInfo
        {
            Sampler = _simSampler,
            ImageView = upper.VolumeView.VkImageView,
            ImageLayout = VkImageLayout.General,
        };
        var targetInfo = new VkDescriptorImageInfo
        {
            Sampler = VkSampler.NullHandle,
            ImageView = display.VolumeView.VkImageView,
            ImageLayout = VkImageLayout.General,
        };

        Span<VkWriteDescriptorSet> writes =
        [
            new()
            {
                DstSet = display.BlendSet,
                DstBinding = 0,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = &lowerInfo,
            },
            new()
            {
                DstSet = display.BlendSet,
                DstBinding = 1,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = &upperInfo,
            },
            new()
            {
                DstSet = display.BlendSet,
                DstBinding = 2,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.StorageImage,
                ImageInfo = &targetInfo,
            },
        ];

        _device.UpdateDescriptorSets(writes, []);
        display.BlendLower = lowerHandle;
        display.BlendUpper = upperHandle;
    }

    /// <summary>Runs the blend pass and hands the display volume to the fragment stage.</summary>
    private unsafe void RunBlend(PlumeDisplaySlot display, PlumeSimSlot lower, PlumeSimSlot upper, float weight)
    {
        var constants = display.Domain.Constants(0, 0, 0.0f, 0);
        constants.Live = new float4(0.0f, weight, 0.0f, 0.0f);
        constants.Ambient = new float4(
            lower.Domain.AmbientDensity,
            upper.Domain.AmbientDensity,
            display.Domain.AmbientDensity,
            0.0f
        );

        _commandBuffer.BindPipeline(VkPipelineBindPoint.Compute, _simBlendPipeline);
        _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Compute, _simBlendPipelineLayout, 0, display.BlendSet, []);
        _commandBuffer.PushConstants(
            _simBlendPipelineLayout,
            VkShaderStageFlags.ComputeBit,
            new ByteSize(0),
            constants
        );
        DispatchSim(display.Domain);

        _commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.ComputeShaderBit,
            VkPipelineStageFlags.FragmentShaderBit,
            VkDependencyFlags.None,
            [],
            [],
            [
                new VkImageMemoryBarrier
                {
                    SrcAccessMask = VkAccessFlags.ShaderWriteBit,
                    DstAccessMask = VkAccessFlags.ShaderReadBit,
                    OldLayout = VkImageLayout.General,
                    NewLayout = VkImageLayout.General,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Image = display.Volume.VkImage,
                    SubresourceRange = display.Volume.GetFullRange(VkImageAspectFlags.ColorBit),
                },
            ]
        );
    }

    /// <summary>
    ///     Runtime pressure response: loads the baked ladder for each engine and blends the two reference densities
    ///     neighbouring the current atmosphere into the display volume. No solver runs here - the whole point of the
    ///     baked ladder is that the start-up cost and the frame-time cost of the solve are paid once, offline.
    /// </summary>
    private unsafe void RecordPlumeLadder(Scene scene)
    {
        if (PlumeBakeMode)
        {
            RecordPlumeBake(scene);
            return;
        }

        if (scene.PlumeCount <= 0)
            return;

        var limit = Math.Min(scene.PlumeCount, Scene.MaxPlumes);
        var delta = MathF.Max(FrameDeltaSeconds, 1.0e-4f);
        var pressureBlend = 1.0f - MathF.Exp(-delta / SimPressureSmoothingSeconds);

        for (var i = 0; i < limit; i++)
        {
            var plume = scene.Plumes[i];
            if (plume.EffectiveThrottle <= 0.001f)
                continue;

            var ladder = LoadLadder(i, plume);
            if (ladder is null)
                continue;

            var terrain = RocketPlume.ComputeTerrain(plume, scene.GroundPlaneHeight, scene.GroundPlaneEnabled);
            var targetLog = MathF.Log(MathF.Max(plume.AtmosphericPressure, 1.0e-5f));

            var display = _displaySlots[i];
            if (display is null)
            {
                display = CreateDisplaySlot();
                display.LogPressure = targetLog;
                _displaySlots[i] = display;
            }
            else
            {
                display.LogPressure += (targetLog - display.LogPressure) * pressureBlend;
            }

            display.FieldPressure = MathF.Exp(display.LogPressure);
            var displayPlume = plume;
            displayPlume.AtmosphericPressure = display.FieldPressure;
            display.Domain = PlumeSimDomain.Create(displayPlume, terrain);
            display.Age += delta;

            var density = MathF.Pow(MathF.Max(plume.AtmosphericPressure, 0.0f), RungDensityExponent);
            PickLadderRungs(ladder, density, out var lower, out var upper, out var weight);
            EnsureLadderBlendSet(display, ladder, lower, upper);
            RunLadderBlend(display, ladder.AmbientDensity[lower], ladder.AmbientDensity[upper], weight);
        }
    }

    /// <summary>Bake mode: one pure solve per engine at the live pressure, published for <c>--plume-dump</c>.</summary>
    private unsafe void RecordPlumeBake(Scene scene)
    {
        var limit = Math.Min(scene.PlumeCount, Scene.MaxPlumes);
        for (var i = 0; i < limit; i++)
        {
            var plume = scene.Plumes[i];
            if (plume.EffectiveThrottle <= 0.001f)
                continue;

            var terrain = RocketPlume.ComputeTerrain(plume, scene.GroundPlaneHeight, scene.GroundPlaneEnabled);
            var domain = PlumeSimDomain.Create(plume, terrain);
            var slot = _bakeSlots[i];
            if (slot is null || slot.Domain.CellCount != domain.CellCount)
            {
                slot?.Dispose(_allocator);
                slot = CreateSimSlot(domain);
                _bakeSlots[i] = slot;
            }

            var steps = PlumeSolverStepsOverride ?? 24;
            var timeStep = slot.Domain.TimeStep;
            for (var step = 0; step < steps; step++)
            {
                StepSim(
                    slot.Domain.Constants(slot.ReadBase, slot.WriteBase, timeStep, slot.Iterations),
                    slot,
                    slot.Domain
                );
                (slot.ReadBase, slot.WriteBase) = (slot.WriteBase, slot.ReadBase);
                slot.Iterations++;
            }

            ResolveSim(slot, false);
        }
    }

    /// <summary>Two bracketing reference densities and the weight towards the upper one.</summary>
    private static void PickLadderRungs(
        PlumeLadderGpu ladder,
        float density,
        out int lower,
        out int upper,
        out float weight
    )
    {
        if (ladder.Count <= 1)
        {
            lower = 0;
            upper = 0;
            weight = 0.0f;
            return;
        }

        for (var i = 0; i < ladder.Count - 1; i++)
        {
            if (density > ladder.Density[i + 1])
                continue;

            lower = i;
            upper = i + 1;
            var span = MathF.Max(ladder.Density[i + 1] - ladder.Density[i], 1.0e-5f);
            weight = Math.Clamp((density - ladder.Density[i]) / span, 0.0f, 1.0f);
            return;
        }

        lower = ladder.Count - 1;
        upper = lower;
        weight = 0.0f;
    }

    /// <summary>Finds and uploads the ladder whose engine key matches this plume; null when there is none.</summary>
    private PlumeLadderGpu? LoadLadder(int index, in PlumeInstance plume)
    {
        if (_ladderGpu[index] is not null)
            return _ladderGpu[index];

        if (_ladderTried[index])
            return null;

        _ladderTried[index] = true;

        var directory = PlumeLadderDirectory;
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            Console.WriteLine($"plume ladder: no directory at '{directory}'");
            return null;
        }

        var expected = PlumeLadderKey.Compute(
            plume,
            PlumeSimDomain.DefaultGridLateral,
            PlumeSimDomain.DefaultGridAxial,
            PlumeLadderKey.DefaultRungs
        );

        foreach (var path in Directory.GetFiles(directory, "*.plumeladder"))
        {
            if (!PlumeLadder.TryReadKey(path, out var key) || key != expected)
                continue;

            var file = PlumeLadder.TryRead(path);
            if (file is null)
                continue;

            var gpu = UploadLadder(file);
            _ladderGpu[index] = gpu;
            Console.WriteLine(
                $"plume ladder: {Path.GetFileName(path)} ({file.Rungs.Count} rungs, {file.Steps} steps)"
            );
            return gpu;
        }

        Console.WriteLine($"plume ladder: no file matches engine {index} (key {expected:X16})");
        return null;
    }

    /// <summary>Uploads every rung of one ladder into its own 3D texture.</summary>
    private unsafe PlumeLadderGpu UploadLadder(PlumeLadder file)
    {
        var gpu = new PlumeLadderGpu
        {
            Count = file.Rungs.Count,
            Density = new float[file.Rungs.Count],
            AmbientDensity = new float[file.Rungs.Count],
            Images = new ImageEx[file.Rungs.Count],
            Views = new ImageViewEx[file.Rungs.Count],
        };

        for (var r = 0; r < gpu.Count; r++)
        {
            var rung = file.Rungs[r];
            gpu.Density[r] = rung.Density;
            gpu.AmbientDensity[r] = rung.AmbientDensity;

            var image = _device.CreateImage(
                new ImageEx.CreateInfo
                {
                    Name = "plume-ladder-rung",
                    ImageType = VkImageType._3D,
                    ImageFormat = _simVolumeFormat,
                    ImageExtent = new VkExtent3D(rung.GridX, rung.GridY, rung.GridZ),
                    ImageMipLevels = 1,
                    ImageArrayLayers = 1,
                    ImageSamples = VkSampleCountFlags._1Bit,
                    ImageTiling = VkImageTiling.Optimal,
                    ImageUsage = VkImageUsageFlags.StorageBit | VkImageUsageFlags.SampledBit,
                    ImageSharingMode = VkSharingMode.Exclusive,
                    ImageInitialLayout = VkImageLayout.Undefined,
                }
            );

            gpu.Images[r] = image;
            gpu.Views[r] = image.CreateImageView(
                VkImageViewType._3D,
                image.GetFullRange(VkImageAspectFlags.ColorBit),
                null
            );

            UploadVolume(image, rung.Volume, rung.GridX, rung.GridY, rung.GridZ);
        }

        return gpu;
    }

    /// <summary>Uploads one tightly packed RGBA16F volume and leaves the image in <c>General</c>.</summary>
    private unsafe void UploadVolume(ImageEx image, byte[] bytes, int gridX, int gridY, int gridZ)
    {
        var byteSize = ByteSize.Of((long)bytes.Length);
        _allocator.CreateBuffer(
            new VkBufferCreateInfo { Size = byteSize, Usage = VkBufferUsageFlags.TransferSrcBit },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags = VmaAllocationCreateFlags.HostAccessRandomBit | VmaAllocationCreateFlags.MappedBit,
            },
            out var buffer,
            out var allocation,
            out var allocationInfo
        );

        new ReadOnlySpan<byte>(bytes).CopyTo(new Span<byte>((void*)allocationInfo.PMappedData, bytes.Length));
        _allocator.FlushAllocation(allocation, ByteSize.Zero, byteSize);

        var region = new VkBufferImageCopy
        {
            ImageSubresource = new VkImageSubresourceLayers
            {
                AspectMask = VkImageAspectFlags.ColorBit,
                MipLevel = 0,
                BaseArrayLayer = 0,
                LayerCount = 1,
            },
            ImageExtent = new VkExtent3D(gridX, gridY, gridZ),
        };

        RunOneTimeCommands(commands =>
        {
            var range = image.GetFullRange(VkImageAspectFlags.ColorBit);
            commands.PipelineBarrier(
                VkPipelineStageFlags.TopOfPipeBit,
                VkPipelineStageFlags.TransferBit,
                VkDependencyFlags.None,
                [],
                [],
                [
                    new VkImageMemoryBarrier
                    {
                        SrcAccessMask = VkAccessFlags.None,
                        DstAccessMask = VkAccessFlags.TransferWriteBit,
                        OldLayout = VkImageLayout.Undefined,
                        NewLayout = VkImageLayout.TransferDstOptimal,
                        SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                        DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                        Image = image.VkImage,
                        SubresourceRange = range,
                    },
                ]
            );

            commands.CopyBufferToImage(buffer, image.VkImage, VkImageLayout.TransferDstOptimal, [region]);

            commands.PipelineBarrier(
                VkPipelineStageFlags.TransferBit,
                VkPipelineStageFlags.ComputeShaderBit | VkPipelineStageFlags.FragmentShaderBit,
                VkDependencyFlags.None,
                [],
                [],
                [
                    new VkImageMemoryBarrier
                    {
                        SrcAccessMask = VkAccessFlags.TransferWriteBit,
                        DstAccessMask = VkAccessFlags.ShaderReadBit,
                        OldLayout = VkImageLayout.TransferDstOptimal,
                        NewLayout = VkImageLayout.General,
                        SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                        DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                        Image = image.VkImage,
                        SubresourceRange = range,
                    },
                ]
            );
        });

        _allocator.DestroyBuffer(buffer, allocation);
    }

    /// <summary>Points the blend set at the two ladder rungs and the display target.</summary>
    private unsafe void EnsureLadderBlendSet(PlumeDisplaySlot display, PlumeLadderGpu ladder, int lower, int upper)
    {
        var lowerHandle = ladder.Views[lower].VkImageView.VkHandle;
        var upperHandle = ladder.Views[upper].VkImageView.VkHandle;
        if (display.BlendSetReady && display.BlendLower == lowerHandle && display.BlendUpper == upperHandle)
            return;

        if (!display.BlendSetReady)
        {
            display.BlendSet = _device.AllocateDescriptorSet(_simDescriptorPool, _simBlendSetLayout);
            display.BlendSetReady = true;
        }

        var lowerInfo = new VkDescriptorImageInfo
        {
            Sampler = _simSampler,
            ImageView = ladder.Views[lower].VkImageView,
            ImageLayout = VkImageLayout.General,
        };
        var upperInfo = new VkDescriptorImageInfo
        {
            Sampler = _simSampler,
            ImageView = ladder.Views[upper].VkImageView,
            ImageLayout = VkImageLayout.General,
        };
        var targetInfo = new VkDescriptorImageInfo
        {
            Sampler = VkSampler.NullHandle,
            ImageView = display.VolumeView.VkImageView,
            ImageLayout = VkImageLayout.General,
        };

        Span<VkWriteDescriptorSet> writes =
        [
            new()
            {
                DstSet = display.BlendSet,
                DstBinding = 0,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = &lowerInfo,
            },
            new()
            {
                DstSet = display.BlendSet,
                DstBinding = 1,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = &upperInfo,
            },
            new()
            {
                DstSet = display.BlendSet,
                DstBinding = 2,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.StorageImage,
                ImageInfo = &targetInfo,
            },
        ];

        _device.UpdateDescriptorSets(writes, []);
        display.BlendLower = lowerHandle;
        display.BlendUpper = upperHandle;
    }

    /// <summary>Runs the blend pass and hands the display volume to the fragment stage.</summary>
    private unsafe void RunLadderBlend(PlumeDisplaySlot display, float lowerAmbient, float upperAmbient, float weight)
    {
        var constants = display.Domain.Constants(0, 0, 0.0f, 0);
        constants.Live = new float4(0.0f, weight, 0.0f, 0.0f);
        constants.Ambient = new float4(lowerAmbient, upperAmbient, display.Domain.AmbientDensity, 0.0f);

        _commandBuffer.BindPipeline(VkPipelineBindPoint.Compute, _simBlendPipeline);
        _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Compute, _simBlendPipelineLayout, 0, display.BlendSet, []);
        _commandBuffer.PushConstants(
            _simBlendPipelineLayout,
            VkShaderStageFlags.ComputeBit,
            new ByteSize(0),
            constants
        );
        DispatchSim(display.Domain);

        _commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.ComputeShaderBit,
            VkPipelineStageFlags.FragmentShaderBit,
            VkDependencyFlags.None,
            [],
            [],
            [
                new VkImageMemoryBarrier
                {
                    SrcAccessMask = VkAccessFlags.ShaderWriteBit,
                    DstAccessMask = VkAccessFlags.ShaderReadBit,
                    OldLayout = VkImageLayout.General,
                    NewLayout = VkImageLayout.General,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Image = display.Volume.VkImage,
                    SubresourceRange = display.Volume.GetFullRange(VkImageAspectFlags.ColorBit),
                },
            ]
        );
    }

    /// <summary>Publishes a field into its display volume and orders the image write before its consumer.</summary>
    private unsafe void ResolveSim(PlumeSimSlot slot, bool toFragment)
    {
        var constants = slot.Domain.Constants(
            slot.ReadBase,
            slot.WriteBase,
            slot.Domain.TimeStep,
            slot.Iterations
        );

        _commandBuffer.BindPipeline(VkPipelineBindPoint.Compute, _simResolvePipeline);
        _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Compute, _simPipelineLayout, 0, slot.ComputeSet, []);
        _commandBuffer.PushConstants(
            _simPipelineLayout,
            VkShaderStageFlags.ComputeBit,
            new ByteSize(0),
            constants
        );
        DispatchSim(slot.Domain);

        _commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.ComputeShaderBit,
            toFragment ? VkPipelineStageFlags.FragmentShaderBit : VkPipelineStageFlags.ComputeShaderBit,
            VkDependencyFlags.None,
            [],
            [],
            [
                new VkImageMemoryBarrier
                {
                    SrcAccessMask = VkAccessFlags.ShaderWriteBit,
                    DstAccessMask = VkAccessFlags.ShaderReadBit,
                    OldLayout = VkImageLayout.General,
                    NewLayout = VkImageLayout.General,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Image = slot.Volume.VkImage,
                    SubresourceRange = slot.Volume.GetFullRange(VkImageAspectFlags.ColorBit),
                },
            ]
        );
    }

    /// <summary>
    ///     True when the stored field was built in a box that differs from <paramref name="next" /> by enough to
    ///     notice. Below the threshold the misalignment is a fraction of a percent of the visible gas and letting the
    ///     box stay where it is avoids needless remaps (and their interpolation loss).
    /// </summary>
    private static bool SimNeedsRemap(in PlumeSimDomain current, in PlumeSimDomain next)
    {
        var length = MathF.Max(MathF.Max(current.Length, next.Length), 1.0e-3f);
        if (MathF.Abs(next.Length - current.Length) > SimRemapFraction * length)
            return true;

        var halfWidth = MathF.Max(MathF.Max(current.HalfWidth, next.HalfWidth), 1.0e-3f);
        if (MathF.Abs(next.HalfWidth - current.HalfWidth) > SimRemapFraction * halfWidth)
            return true;

        return MathF.Abs(next.AxialClustering - current.AxialClustering) > 0.05f;
    }

    /// <summary>
    ///     Moves the stored conserved state from the box it was built in into <paramref name="next" /> by sampling it
    ///     at physical positions, then swaps the ping-pong halves. Without this a box change would reinterpret the
    ///     same cell values in a new geometry - a stretch, not a transport.
    /// </summary>
    private void RemapSimSlot(PlumeSimSlot slot, in PlumeSimDomain next)
    {
        var constants = next.Constants(slot.ReadBase, slot.WriteBase, next.TimeStep, slot.Iterations);
        constants.Extra = new float4(
            slot.Domain.Length,
            slot.Domain.HalfWidth,
            slot.Domain.AxialClustering,
            PlumeSimDomain.LateralClustering
        );

        _commandBuffer.BindPipeline(VkPipelineBindPoint.Compute, _simRemapPipeline);
        _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Compute, _simPipelineLayout, 0, slot.ComputeSet, []);
        _commandBuffer.PushConstants(
            _simPipelineLayout,
            VkShaderStageFlags.ComputeBit,
            new ByteSize(0),
            constants
        );
        DispatchSim(next);
        SimBarrier();
        (slot.ReadBase, slot.WriteBase) = (slot.WriteBase, slot.ReadBase);
    }

    /// <summary>Blends the fine field's density, pressure and fuel fraction towards the coarse solve.</summary>
    private void RunRelax(PlumeSimSlot slot, in PlumeSimDomain coarseDomain, float rate)
    {
        var constants = slot.Domain.Constants(slot.ReadBase, slot.WriteBase, 0.0f, slot.Iterations);
        constants.Live = new float4(slot.WriteBase, rate, 0.0f, 0.0f);
        constants.Inflow = new float4(
            coarseDomain.Length,
            coarseDomain.HalfWidth,
            coarseDomain.AxialClustering,
            PlumeSimDomain.LateralClustering
        );
        constants.Ambient = new float4(coarseDomain.AmbientDensity, 0.0f, 0.0f, slot.Domain.Gamma);

        _commandBuffer.BindPipeline(VkPipelineBindPoint.Compute, _simRelaxPipeline);
        _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Compute, _simRelaxPipelineLayout, 0, slot.RelaxSet, []);
        _commandBuffer.PushConstants(
            _simRelaxPipelineLayout,
            VkShaderStageFlags.ComputeBit,
            new ByteSize(0),
            constants
        );
        DispatchSim(slot.Domain);
        SimBarrier();
        (slot.ReadBase, slot.WriteBase) = (slot.WriteBase, slot.ReadBase);
    }

    /// <summary>Creates the relax set (fine state buffer + coarse display volume) once per fine slot.</summary>
    private unsafe void EnsureRelaxSet(PlumeSimSlot slot, PlumeSimSlot coarse)
    {
        var handle = coarse.VolumeView.VkImageView.VkHandle;
        if (slot.RelaxSetReady && slot.RelaxVolumeHandle == handle)
            return;

        if (!slot.RelaxSetReady)
        {
            slot.RelaxSet = _device.AllocateDescriptorSet(_simDescriptorPool, _simRelaxSetLayout);
            slot.RelaxSetReady = true;
        }

        var byteSize = ByteSize.Of(2L * slot.Domain.CellCount * 6L * sizeof(float));
        var bufferInfo = new VkDescriptorBufferInfo
        {
            Buffer = slot.Buffer,
            Offset = new ByteSize64(0),
            Range = byteSize,
        };
        var imageInfo = new VkDescriptorImageInfo
        {
            Sampler = _simSampler,
            ImageView = coarse.VolumeView.VkImageView,
            ImageLayout = VkImageLayout.General,
        };

        Span<VkWriteDescriptorSet> writes =
        [
            new()
            {
                DstSet = slot.RelaxSet,
                DstBinding = 0,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.StorageBuffer,
                BufferInfo = &bufferInfo,
            },
            new()
            {
                DstSet = slot.RelaxSet,
                DstBinding = 1,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = &imageInfo,
            },
        ];

        _device.UpdateDescriptorSets(writes, []);
        slot.RelaxVolumeHandle = handle;
    }

    private void DispatchSim(in PlumeSimDomain domain)
    {
        _commandBuffer.Dispatch(
            (domain.GridX + SimWorkgroupX - 1) / SimWorkgroupX,
            (domain.GridY + SimWorkgroupY - 1) / SimWorkgroupY,
            (domain.GridZ + SimWorkgroupZ - 1) / SimWorkgroupZ
        );
    }

    /// <summary>Compute-to-compute barrier between two ping-pong steps.</summary>
    private unsafe void SimBarrier()
    {
        Span<VkMemoryBarrier> barriers =
        [
            new()
            {
                SrcAccessMask = VkAccessFlags.ShaderWriteBit,
                DstAccessMask = VkAccessFlags.ShaderReadBit | VkAccessFlags.ShaderWriteBit,
            },
        ];

        _commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.ComputeShaderBit,
            VkPipelineStageFlags.ComputeShaderBit,
            VkDependencyFlags.None,
            barriers,
            [],
            []
        );
    }

    /// <summary>Descriptor set holding one engine's blended display volume.</summary>
    private VkDescriptorSet SimDisplaySet(int plumeIndex) =>
        _displaySlots[plumeIndex]?.DisplaySet
        ?? throw new InvalidOperationException($"plume {plumeIndex} has no display slot");

    /// <summary>Records one solver step and the compute barrier that orders it before the next dispatch.</summary>
    private void StepSim(in PlumeSimConstants constants, PlumeSimSlot slot, in PlumeSimDomain domain)
    {
        _commandBuffer.BindPipeline(VkPipelineBindPoint.Compute, _simStepPipeline);
        _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Compute, _simPipelineLayout, 0, slot.ComputeSet, []);
        _commandBuffer.PushConstants(
            _simPipelineLayout,
            VkShaderStageFlags.ComputeBit,
            new ByteSize(0),
            constants
        );
        DispatchSim(domain);
        SimBarrier();
    }

    private unsafe PlumeSimSlot CreateSimSlot(in PlumeSimDomain domain)
    {
        var cells = domain.CellCount;
        var byteSize = ByteSize.Of(2L * cells * 6L * sizeof(float));

        _allocator.CreateBuffer(
            new VkBufferCreateInfo { Size = byteSize, Usage = VkBufferUsageFlags.StorageBufferBit },
            new VmaAllocationCreateInfo { Usage = VmaMemoryUsage.Auto },
            out var buffer,
            out var allocation,
            out _
        );

        var volume = _device.CreateImage(
            new ImageEx.CreateInfo
            {
                Name = "plume-sim-volume",
                ImageType = VkImageType._3D,
                ImageFormat = _simVolumeFormat,
                ImageExtent = new VkExtent3D(domain.GridX, domain.GridY, domain.GridZ),
                ImageMipLevels = 1,
                ImageArrayLayers = 1,
                ImageSamples = VkSampleCountFlags._1Bit,
                ImageTiling = VkImageTiling.Optimal,
                ImageUsage = VkImageUsageFlags.StorageBit | VkImageUsageFlags.SampledBit,
                ImageSharingMode = VkSharingMode.Exclusive,
                ImageInitialLayout = VkImageLayout.Undefined,
            }
        );

        var view = volume.CreateImageView(
            VkImageViewType._3D,
            volume.GetFullRange(VkImageAspectFlags.ColorBit),
            null
        );

        TransitionVolume(volume, VkAccessFlags.ShaderReadBit | VkAccessFlags.ShaderWriteBit);

        var computeSet = _device.AllocateDescriptorSet(_simDescriptorPool, _simComputeSetLayout);
        var displaySet = _device.AllocateDescriptorSet(_simDescriptorPool, _simDisplaySetLayout);

        var bufferInfo = new VkDescriptorBufferInfo
        {
            Buffer = buffer,
            Offset = new ByteSize64(0),
            Range = byteSize,
        };

        var storageInfo = new VkDescriptorImageInfo
        {
            Sampler = VkSampler.NullHandle,
            ImageView = view.VkImageView,
            ImageLayout = VkImageLayout.General,
        };

        var sampledInfo = new VkDescriptorImageInfo
        {
            Sampler = _simSampler,
            ImageView = view.VkImageView,
            ImageLayout = VkImageLayout.General,
        };

        Span<VkWriteDescriptorSet> writes =
        [
            new()
            {
                DstSet = computeSet,
                DstBinding = 0,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.StorageBuffer,
                BufferInfo = &bufferInfo,
            },
            new()
            {
                DstSet = computeSet,
                DstBinding = 1,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.StorageImage,
                ImageInfo = &storageInfo,
            },
            new()
            {
                DstSet = displaySet,
                DstBinding = 0,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = &sampledInfo,
            },
        ];

        _device.UpdateDescriptorSets(writes, []);

        if (PlumeSimDebug)
        {
            Console.WriteLine(
                $"solver box: {domain.GridX}x{domain.GridY}x{domain.GridZ} cells={domain.CellCount} "
                + $"L={domain.Length:F2}m R={domain.HalfWidth:F2}m de={domain.ExitRadius:F3}m "
                + $"axialCluster={domain.AxialClustering:F3} lateralCluster={PlumeSimDomain.LateralClustering:F3} "
                + $"rhoE={domain.InflowDensity:F4} pE={domain.InflowPressure:F0} uE={domain.InflowVelocity:F0} TE={domain.InflowTemperature:F0} "
                + $"rhoA={domain.AmbientDensity:F6} pA={domain.AmbientPressure:F0} gamma={domain.Gamma:F2} "
                + $"limits T={domain.MinTemperature:F0}..{domain.MaxTemperature:F0}K p={domain.MinPressure:F2}..{domain.MaxPressure:F0}Pa"
            );
        }

        var slot = new PlumeSimSlot
        {
            Buffer = buffer,
            Allocation = allocation,
            Volume = volume,
            VolumeView = view,
            ComputeSet = computeSet,
            DisplaySet = displaySet,
            Domain = domain,
            Key = domain.Key,
            ReadBase = 0,
            WriteBase = domain.StateFloats,
            Iterations = 0,
        };

        // Seed both halves with the ambient state so the very first step is well defined.
        var clear = domain.Constants(0, domain.StateFloats, domain.TimeStep, 0);
        _commandBuffer.BindPipeline(VkPipelineBindPoint.Compute, _simClearPipeline);
        _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Compute, _simPipelineLayout, 0, computeSet, []);
        _commandBuffer.PushConstants(_simPipelineLayout, VkShaderStageFlags.ComputeBit, new ByteSize(0), clear);
        DispatchSim(domain);
        SimBarrier();

        return slot;
    }

    /// <summary>Moves a freshly created volume from <c>Undefined</c> to <c>General</c>, where it stays.</summary>
    private void TransitionVolume(ImageEx image, VkAccessFlags access)
    {
        var range = image.GetFullRange(VkImageAspectFlags.ColorBit);
        RunOneTimeCommands(
            commands => commands.PipelineBarrier(
                VkPipelineStageFlags.TopOfPipeBit,
                VkPipelineStageFlags.ComputeShaderBit,
                VkDependencyFlags.None,
                [],
                [],
                [
                    new VkImageMemoryBarrier
                    {
                        SrcAccessMask = VkAccessFlags.None,
                        DstAccessMask = access,
                        OldLayout = VkImageLayout.Undefined,
                        NewLayout = VkImageLayout.General,
                        SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                        DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                        Image = image.VkImage,
                        SubresourceRange = range,
                    },
                ]
            )
        );
    }

    /// <summary>
    ///     Writes the solved field of the first live slot as raw <c>RGBA16F</c> (from <c>--plume-dump</c>). Reading the
    ///     solve back is the only way to tell a numerical problem apart from a shading one without a graphics
    ///     debugger, and a raw dump keeps the renderer free of an image encoder.
    /// </summary>
    public unsafe void DumpPlumeField(string path)
    {
        var bake = _bakeSlots[0];
        var volume = bake?.Volume ?? _displaySlots[0]?.Volume ?? throw new InvalidOperationException("no plume volume is live");
        var domain = bake?.Domain ?? _displaySlots[0]?.Domain ?? throw new InvalidOperationException("no plume domain is live");
        var byteSize = ByteSize.Of((long)domain.CellCount * 8L);

        _allocator.CreateBuffer(
            new VkBufferCreateInfo { Size = byteSize, Usage = VkBufferUsageFlags.TransferDstBit },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags = VmaAllocationCreateFlags.HostAccessRandomBit | VmaAllocationCreateFlags.MappedBit,
            },
            out var buffer,
            out var allocation,
            out var allocationInfo
        );

        var region = new VkBufferImageCopy
        {
            ImageSubresource = new VkImageSubresourceLayers
            {
                AspectMask = VkImageAspectFlags.ColorBit,
                MipLevel = 0,
                BaseArrayLayer = 0,
                LayerCount = 1,
            },
            ImageExtent = new VkExtent3D(domain.GridX, domain.GridY, domain.GridZ),
        };

        RunOneTimeCommands(commands =>
        {
            Span<VkMemoryBarrier> barriers =
            [
                new() { SrcAccessMask = VkAccessFlags.ShaderWriteBit, DstAccessMask = VkAccessFlags.TransferReadBit },
            ];

            commands.PipelineBarrier(
                VkPipelineStageFlags.ComputeShaderBit,
                VkPipelineStageFlags.TransferBit,
                VkDependencyFlags.None,
                barriers,
                [],
                []
            );

            commands.CopyImageToBuffer(volume.VkImage, VkImageLayout.General, buffer, [region]);
        });

        _allocator.InvalidateAllocation(allocation, ByteSize.Zero, byteSize);

        using (var stream = File.Create(path))
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write(domain.GridX);
            writer.Write(domain.GridY);
            writer.Write(domain.GridZ);
            writer.Write(0);
            writer.Write(new ReadOnlySpan<byte>((void*)allocationInfo.PMappedData, (int)byteSize.Bytes));
        }

        _allocator.DestroyBuffer(buffer, allocation);
    }

    private void RunOneTimeCommands(Action<CommandBuffer> record)
    {
        var pool = _device.CreateCommandPool(
            new VkCommandPoolCreateInfo
            {
                QueueFamilyIndex = _queueFamily,
                Flags = VkCommandPoolCreateFlags.TransientBit,
            },
            null
        );

        var commands = _device.AllocateCommandBuffer(
            new VkCommandBufferAllocateInfo { CommandPool = pool, Level = VkCommandBufferLevel.Primary }
        );

        commands.Begin(VkCommandBufferUsageFlags.OneTimeSubmitBit);
        record(commands);
        commands.End();

        _queue.Submit([], [], [commands], [], VkFence.NullHandle);
        _device.WaitIdle();
        _device.DestroyCommandPool(pool, null);
    }

    private void DisposePlumeSolver()
    {
        foreach (var display in _displaySlots)
            display?.Dispose(_allocator);

        foreach (var ladder in _ladderGpu)
            ladder?.Dispose();

        foreach (var bake in _bakeSlots)
            bake?.Dispose(_allocator);

        for (var i = 0; i < Scene.MaxPlumes; i++)
        {
            for (var rung = 0; rung < 3; rung++)
                _rungSlots[i, rung]?.Dispose(_allocator);
        }

        _device.DestroySampler(_simSampler, null);
        _device.DestroyPipeline(_simClearPipeline, null);
        _device.DestroyPipeline(_simStepPipeline, null);
        _device.DestroyPipeline(_simRemapPipeline, null);
        _device.DestroyPipeline(_simRelaxPipeline, null);
        _device.DestroyPipeline(_simBlendPipeline, null);
        _device.DestroyPipeline(_simResolvePipeline, null);
        _device.DestroyPipelineLayout(_simPipelineLayout, null);
        _device.DestroyPipelineLayout(_simRelaxPipelineLayout, null);
        _device.DestroyPipelineLayout(_simBlendPipelineLayout, null);
        _device.DestroyPipelineLayout(_plumePipelineLayout, null);
        _simDescriptorPool.Dispose();
    }

    /// <summary>The baked ladder for one engine, uploaded once at first use.</summary>
    private sealed class PlumeLadderGpu
    {
        public int Count;
        public float[] Density = [];
        public float[] AmbientDensity = [];
        public ImageEx[] Images = [];
        public ImageViewEx[] Views = [];

        public void Dispose()
        {
            for (var i = 0; i < Views.Length; i++)
                Views[i].Dispose();

            for (var i = 0; i < Images.Length; i++)
                Images[i].Dispose();
        }
    }

    /// <summary>The blended display volume the plume pass samples; no solver state of its own.</summary>
    private sealed class PlumeDisplaySlot
    {
        public ImageEx Volume;
        public ImageViewEx VolumeView;
        public VkDescriptorSet DisplaySet;
        public PlumeSimDomain Domain;
        public float FieldPressure;
        public float LogPressure;
        public float Age;

        public VkDescriptorSet BlendSet;
        public bool BlendSetReady;
        public nint BlendLower;
        public nint BlendUpper;

        public void Dispose(VmaAllocator allocator)
        {
            VolumeView.Dispose();
            Volume.Dispose();
        }
    }

    /// <summary>One engine's solver resources: the ping-pong state, the display volume and its two descriptor sets.</summary>
    private sealed class PlumeSimSlot
    {
        public VkBuffer Buffer;
        public VmaAllocation Allocation;
        public ImageEx Volume;
        public ImageViewEx VolumeView;
        public VkDescriptorSet ComputeSet;
        public VkDescriptorSet DisplaySet;
        public PlumeSimDomain Domain;
        public ulong Key;
        public int ReadBase;
        public int WriteBase;
        public int Iterations;
        public float Age;

        /// <summary>Ambient pressure the field currently represents, atmospheres. The display morphs from this.</summary>
        public float FieldPressure;

        /// <summary>Natural log of the smoothed ambient pressure driving the box, atmospheres.</summary>
        public float LogPressure;

        /// <summary>Previous frame's target pressure, so the per-frame change can be charged to the servo.</summary>
        public float LastTargetLog;

        /// <summary>Pressure change (decades) not yet spent on coarse relaxation.</summary>
        public float PressureTokens;

        /// <summary>Physical steps this reference field still has to march before it is frozen.</summary>
        public int WarmupRemaining;

        /// <summary>Relax set (fine state buffer + coarse display volume) and the view it was written for.</summary>
        public VkDescriptorSet RelaxSet;

        public bool RelaxSetReady;
        public nint RelaxVolumeHandle;

        public void Dispose(VmaAllocator allocator)
        {
            VolumeView.Dispose();
            Volume.Dispose();
            allocator.DestroyBuffer(Buffer, Allocation);
        }
    }
}
