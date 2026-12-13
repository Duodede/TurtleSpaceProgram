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
    ///     How long a freshly seeded field takes to fade its emission in, seconds. The seed is already shaped like a
    ///     jet, so this exists to keep the box from flashing on, not to wait for the solve; it is deliberately well
    ///     inside the one second a start sequence is allowed to take.
    /// </summary>
    private const float SimWarmupSeconds = 0.20f;

    /// <summary>
    ///     How long the boundary conditions have to stop moving after a pressure sweep before the field is re-seeded,
    ///     seconds. Holding the arrows changes the box every frame; re-seeding mid-sweep would strobe the flame. The
    ///     field keeps marching with the new boundary conditions during the sweep, then snaps to the seed that
    ///     matches the settled pressure.
    /// </summary>
    private const float SimReseedSettleSeconds = 0.12f;

    private DescriptorSetLayoutEx _simComputeSetLayout = null!;
    private DescriptorSetLayoutEx _simDisplaySetLayout = null!;
    private VkPipelineLayout _simPipelineLayout;
    private VkPipelineLayout _plumePipelineLayout;
    private DescriptorPoolEx _simDescriptorPool = null!;
    private VkPipeline _simClearPipeline;
    private VkPipeline _simStepPipeline;
    private VkPipeline _simResolvePipeline;
    private VkSampler _simSampler;
    private VkFormat _simVolumeFormat;
    private readonly PlumeSimSlot?[] _simSlots = new PlumeSimSlot?[Scene.MaxPlumes];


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

        Span<VkDescriptorPoolSize> poolSizes =
        [
            new() { Type = VkDescriptorType.StorageBuffer, DescriptorCount = Scene.MaxPlumes },
            new() { Type = VkDescriptorType.StorageImage, DescriptorCount = Scene.MaxPlumes },
            new() { Type = VkDescriptorType.CombinedImageSampler, DescriptorCount = Scene.MaxPlumes },
        ];

        _simDescriptorPool = _device.CreateDescriptorPool(
            new DescriptorPoolEx.CreateInfo { MaxSets = Scene.MaxPlumes * 2, PoolSizes = poolSizes },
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

        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();

        VkPipeline CompileCompute(string glsl)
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
                Layout = _simPipelineLayout,
            };

            var pipeline = _device.CreateComputePipeline(VkPipelineCache.NullHandle, info, null);
            _device.DestroyShaderModule(module, null);
            return pipeline;
        }

        _simClearPipeline = CompileCompute(ShaderSources.PlumeSimClear);
        _simStepPipeline = CompileCompute(ShaderSources.PlumeSimStep);
        _simResolvePipeline = CompileCompute(ShaderSources.PlumeSimResolve(SimVolumeFormatName(_simVolumeFormat)));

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

        for (var i = 0; i < limit; i++)
        {
            var plume = scene.Plumes[i];
            if (plume.EffectiveThrottle <= 0.001f)
                continue;

            var terrain = RocketPlume.ComputeTerrain(plume, scene.GroundPlaneHeight, scene.GroundPlaneEnabled);
            var domain = PlumeSimDomain.Create(plume, terrain);

            var slot = _simSlots[i];
            var fresh = false;
            if (slot is null || slot.Domain.CellCount != domain.CellCount)
            {
                slot?.Dispose(_allocator);
                slot = CreateSimSlot(domain);
                _simSlots[i] = slot;
                fresh = true;
                slot.Age = 0.0f;
            }

            // Did the box move since the previous frame? A pressure sweep changes the length and the ambient state
            // every frame; this is the trigger for the per-frame re-seed below.
            var domainMoved = SimDomainMoved(slot.Domain, domain);

            // Boundary conditions moved: keep the field, because a throttle sweep should look continuous and the
            // gas that is already there does not go away. Critically, do not restart the warm-up clock here: the
            // chamber-pressure ring after light-up changes the key every frame for a while, and resetting the clock
            // on each change kept the emission faded to nearly zero for seconds after the engine had lit. The fade
            // is tied to the slot's age, not to how recently the boundary conditions were last touched.
            if (slot.Key != domain.Key)
            {
                slot.Domain = domain;
                slot.Key = domain.Key;
                fresh = true;

                if (PlumeSimDebug)
                {
                    Console.WriteLine(
                        $"plume {i}: L={domain.Length:F2}m R={domain.HalfWidth:F2}m de={domain.ExitRadius:F3}m "
                        + $"rhoE={domain.InflowDensity:F4} pE={domain.InflowPressure:F0} uE={domain.InflowVelocity:F0} "
                        + $"TE={domain.InflowTemperature:F0} rhoA={domain.AmbientDensity:F6} pA={domain.AmbientPressure:F0} "
                        + $"gamma={domain.Gamma:F2}"
                    );
                }
            }

            // A field is only a valid initial condition for a box of roughly its own size. Stretching a sea-level
            // field into the 34-diameter vacuum box (or squeezing a vacuum field back into the sea-level one)
            // conserves cell counts but not the flow: the jet gets thinner on the way back and repeated sweeps
            // accumulate the mismatch. Mark the field for a fresh seed once the geometry or the ambient state has
            // moved far enough, then wait for the sweep to settle so a held arrow does not strobe the flame.
            if (SimFieldNeedsReseed(slot, domain))
                slot.PendingReseed = true;

            if (domainMoved)
                slot.SettleSeconds = 0.0f;
            else
                slot.SettleSeconds += FrameDeltaSeconds;

            if (slot.PendingReseed && slot.SettleSeconds >= SimReseedSettleSeconds)
            {
                ReseedSimSlot(slot, domain);
                _simOwed[i] = 0.0;
                fresh = true;
            }

            // The solver marches physical time, so the number of steps this frame follows from the wall clock: the
            // box is owed `elapsed * rate` simulated seconds and each step pays off one TimeStep of them. The rate is
            // whatever the substep budget buys at 60 Hz, so the plume advances the same amount per second at any
            // frame rate, and degrades to slow motion (instead of spiralling) when the budget cannot keep up.
            var timeStep = slot.Domain.TimeStep;
            var rate = budget * timeStep * 60.0f;
            var owed = _simOwed[i] + (FrameDeltaSeconds * rate);
            var steps = PlumeSolverStepsOverride
                ?? Math.Clamp((int)(owed / timeStep), 0, budget);
            _simOwed[i] = Math.Min(owed - (steps * timeStep), timeStep * budget);
            slot.Age += FrameDeltaSeconds;

            for (var step = 0; step < steps; step++)
            {
                var constants = slot.Domain.Constants(slot.ReadBase, slot.WriteBase, timeStep, slot.Iterations);
                _commandBuffer.BindPipeline(VkPipelineBindPoint.Compute, _simStepPipeline);
                _commandBuffer.BindDescriptorSet(
                    VkPipelineBindPoint.Compute,
                    _simPipelineLayout,
                    0,
                    slot.ComputeSet,
                    []
                );
                _commandBuffer.PushConstants(
                    _simPipelineLayout,
                    VkShaderStageFlags.ComputeBit,
                    new ByteSize(0),
                    constants
                );
                DispatchSim(slot.Domain);
                SimBarrier();

                (slot.ReadBase, slot.WriteBase) = (slot.WriteBase, slot.ReadBase);
                slot.Iterations++;
            }

            // Republishing the volume is a full pass over the grid too, so it only happens when the field moved.
            if (steps == 0 && !fresh)
                continue;

            var resolve = slot.Domain.Constants(slot.ReadBase, slot.WriteBase, timeStep, slot.Iterations);
            _commandBuffer.BindPipeline(VkPipelineBindPoint.Compute, _simResolvePipeline);
            _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Compute, _simPipelineLayout, 0, slot.ComputeSet, []);
            _commandBuffer.PushConstants(
                _simPipelineLayout,
                VkShaderStageFlags.ComputeBit,
                new ByteSize(0),
                resolve
            );
            DispatchSim(slot.Domain);

            // The volume was just written as a storage image; hand it to the fragment stage in one barrier.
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
                        Image = slot.Volume.VkImage,
                        SubresourceRange = slot.Volume.GetFullRange(VkImageAspectFlags.ColorBit),
                    },
                ]
            );
        }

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

    /// <summary>Descriptor set holding one engine's solved volume.</summary>
    private VkDescriptorSet SimDisplaySet(int plumeIndex) =>
        _simSlots[plumeIndex]?.DisplaySet ?? throw new InvalidOperationException($"plume {plumeIndex} has no solver slot");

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
            FieldLength = domain.Length,
            FieldHalfWidth = domain.HalfWidth,
            FieldAxialClustering = domain.AxialClustering,
            FieldAmbientPressure = domain.AmbientPressure,
            SettleSeconds = 0.0f,
            PendingReseed = false,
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

    /// <summary>
    ///     True when the box moved since the previous frame. It gates the per-frame re-seed that keeps a held sweep
    ///     showing the cone belonging to the pressure currently on screen.
    /// </summary>
    private static bool SimDomainMoved(in PlumeSimDomain previous, in PlumeSimDomain current) =>
        !SimRelativelyEqual(previous.Length, current.Length)
        || !SimRelativelyEqual(previous.HalfWidth, current.HalfWidth)
        || !SimRelativelyEqual(previous.AxialClustering, current.AxialClustering)
        || !SimRelativelyEqual(previous.AmbientPressure, current.AmbientPressure);

    /// <summary>
    ///     True when the field currently in the slot was seeded for a materially different box or ambient state. The
    ///     geometry terms are the large change (16 vs 34 exit diameters); the ambient term catches the part of the
    ///     vacuum sweep where the box has already saturated but the density keeps falling.
    /// </summary>
    private static bool SimFieldNeedsReseed(in PlumeSimSlot slot, in PlumeSimDomain domain)
    {
        var length = MathF.Max(MathF.Max(slot.FieldLength, domain.Length), 1.0e-3f);
        if (MathF.Abs(domain.Length - slot.FieldLength) > PlumeSimDomain.ReseedGeometryFraction * length)
            return true;

        var halfWidth = MathF.Max(MathF.Max(slot.FieldHalfWidth, domain.HalfWidth), 1.0e-3f);
        if (MathF.Abs(domain.HalfWidth - slot.FieldHalfWidth) > PlumeSimDomain.ReseedGeometryFraction * halfWidth)
            return true;

        if (MathF.Abs(domain.AxialClustering - slot.FieldAxialClustering) > 0.05f)
            return true;

        var ambient = MathF.Abs(
            MathF.Log(
                MathF.Max(domain.AmbientPressure, 1.0e-6f)
                / MathF.Max(slot.FieldAmbientPressure, 1.0e-6f)
            )
        );

        return ambient > PlumeSimDomain.ReseedAmbientDecades;
    }

    private static bool SimRelativelyEqual(float a, float b)
    {
        var scale = MathF.Max(MathF.Max(MathF.Abs(a), MathF.Abs(b)), 1.0e-6f);
        return MathF.Abs(a - b) <= 1.0e-4f * scale;
    }

    /// <summary>
    ///     Rewrites both halves of the ping-pong state from the current domain's seed. This is what makes a pressure
    ///     sweep end in the shape that pressure actually has instead of the previous box stretched onto a new grid:
    ///     the seed cone, the exit state and the ambient reservoir all belong to the new domain.
    /// </summary>
    private unsafe void ReseedSimSlot(PlumeSimSlot slot, in PlumeSimDomain domain)
    {
        var clear = domain.Constants(0, domain.StateFloats, domain.TimeStep, 0);
        _commandBuffer.BindPipeline(VkPipelineBindPoint.Compute, _simClearPipeline);
        _commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Compute, _simPipelineLayout, 0, slot.ComputeSet, []);
        _commandBuffer.PushConstants(_simPipelineLayout, VkShaderStageFlags.ComputeBit, new ByteSize(0), clear);
        DispatchSim(domain);
        SimBarrier();

        slot.ReadBase = 0;
        slot.WriteBase = domain.StateFloats;
        slot.Iterations = 0;

        // The seed is already shaped like the new plume, so the fade is only there to keep the swap from flashing.
        slot.Age = 0.0f;
        slot.SettleSeconds = 0.0f;
        slot.PendingReseed = false;
        slot.FieldLength = domain.Length;
        slot.FieldHalfWidth = domain.HalfWidth;
        slot.FieldAxialClustering = domain.AxialClustering;
        slot.FieldAmbientPressure = domain.AmbientPressure;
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
        var slot = _simSlots[0] ?? throw new InvalidOperationException("no plume solver slot is live");
        var domain = slot.Domain;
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

            commands.CopyImageToBuffer(slot.Volume.VkImage, VkImageLayout.General, buffer, [region]);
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
        foreach (var slot in _simSlots)
            slot?.Dispose(_allocator);

        _device.DestroySampler(_simSampler, null);
        _device.DestroyPipeline(_simClearPipeline, null);
        _device.DestroyPipeline(_simStepPipeline, null);
        _device.DestroyPipeline(_simResolvePipeline, null);
        _device.DestroyPipelineLayout(_simPipelineLayout, null);
        _device.DestroyPipelineLayout(_plumePipelineLayout, null);
        _simDescriptorPool.Dispose();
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

        /// <summary>Geometry the current field was seeded for; used to decide when a pressure sweep invalidates it.</summary>
        public float FieldLength;
        public float FieldHalfWidth;
        public float FieldAxialClustering;
        public float FieldAmbientPressure;

        /// <summary>Wall seconds the domain has been stable; a reseed waits for this to clear the settle window.</summary>
        public float SettleSeconds;

        public bool PendingReseed;

        public void Dispose(VmaAllocator allocator)
        {
            VolumeView.Dispose();
            Volume.Dispose();
            allocator.DestroyBuffer(Buffer, Allocation);
        }
    }
}
