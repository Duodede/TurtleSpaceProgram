using Brutal;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;

namespace TSP.Render;

/// <summary>
///     Near-view mesh ocean: a static polar grid (ring parameter 0..1, angle) on the sea sphere; the vertex
///     shader places it around the camera and displaces it with Gerstner waves + noise. Buffers are tiny and
///     uploaded once at startup.
/// </summary>
public sealed partial class VulkanRenderer
{
    private const int OceanGridRings = 200;
    private const int OceanGridSegments = 320;

    private VkBuffer _oceanGridViewBuffer;
    private VmaAllocation _oceanGridViewAllocation;
    private VkBuffer _oceanGridIndexBuffer;
    private VmaAllocation _oceanGridIndexAllocation;
    private int _oceanGridIndexCount;

    /// <summary>Grid vertex: x = ring parameter (0..1, log-spaced in the vertex shader), y = angle (rad).</summary>
    private struct OceanGridVertex
    {
        public float T;
        public float Angle;
    }

    private unsafe void CreateOceanGrid()
    {
        int columns = OceanGridSegments + 1;
        int rows = OceanGridRings + 1;
        var vertices = new OceanGridVertex[rows * columns];
        for (int r = 0; r < rows; r++)
        {
            float t = (float)r / OceanGridRings;
            for (int c = 0; c < columns; c++)
            {
                vertices[(r * columns) + c] = new OceanGridVertex
                {
                    T = t,
                    Angle = (float)(c * 2.0 * Math.PI / OceanGridSegments),
                };
            }
        }

        var indices = new uint[OceanGridRings * OceanGridSegments * 6];
        int cursor = 0;
        for (int r = 0; r < OceanGridRings; r++)
        {
            for (int c = 0; c < OceanGridSegments; c++)
            {
                uint a = (uint)((r * columns) + c);
                uint b = a + 1;
                uint d = (uint)(((r + 1) * columns) + c);
                uint e = d + 1;
                indices[cursor++] = a;
                indices[cursor++] = d;
                indices[cursor++] = b;
                indices[cursor++] = b;
                indices[cursor++] = d;
                indices[cursor++] = e;
            }
        }

        _oceanGridIndexCount = indices.Length;

        _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = (ByteSize64)(ulong)(vertices.Length * sizeof(OceanGridVertex)),
                Usage = VkBufferUsageFlags.VertexBufferBit,
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit,
            },
            out _oceanGridViewBuffer,
            out _oceanGridViewAllocation,
            out var vertexInfo
        );
        vertices.AsSpan().CopyTo(new Span<OceanGridVertex>(vertexInfo.PMappedData, vertices.Length));
        _allocator.FlushAllocation(
            _oceanGridViewAllocation,
            ByteSize.Zero,
            ByteSize.Of<OceanGridVertex>() * vertices.Length
        );

        _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = (ByteSize64)(ulong)(indices.Length * sizeof(uint)),
                Usage = VkBufferUsageFlags.IndexBufferBit,
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit,
            },
            out _oceanGridIndexBuffer,
            out _oceanGridIndexAllocation,
            out var indexInfo
        );
        indices.AsSpan().CopyTo(new Span<uint>(indexInfo.PMappedData, indices.Length));
        _allocator.FlushAllocation(
            _oceanGridIndexAllocation,
            ByteSize.Zero,
            new ByteSize((nuint)(indices.Length * sizeof(uint)))
        );
    }

    private void DestroyOceanGrid()
    {
        _allocator.DestroyBuffer(_oceanGridViewBuffer, _oceanGridViewAllocation);
        _allocator.DestroyBuffer(_oceanGridIndexBuffer, _oceanGridIndexAllocation);
    }
}
