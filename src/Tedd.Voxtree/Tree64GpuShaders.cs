using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Tedd.Voxtree;

/// <summary>
/// Zero-dependency GLSL 4.60 compute shader sources and std430 SSBO layout constants for executing
/// Binary Format v2 <see cref="Tree64"/> (<see cref="uint"/> voxel) decode, dense build, procedural build,
/// and hierarchical DDA raycast kernels directly on GPU storage buffers (Vulkan / OpenGL / WebGPU).
/// </summary>
/// <remarks>
/// <para>
/// Every Format v2 packet produced by the build shaders uses the exact canonical 32-byte header,
/// 32-byte <see cref="Tree64InternalNodeV2"/>, 16-byte <see cref="Tree64LeafNodeV2"/>, and 16-byte-aligned
/// value table layout, passes <see cref="Tree64Span{T}.IsWellFormed"/> on the CPU (including the fast
/// zero-allocation monotonic validator), and decodes bit-for-bit identically to <see cref="Tree64"/>.
/// </para>
/// </remarks>
public static class Tree64GpuShaders
{
    /// <summary>Size of the Binary Format v2 packet header in 32-bit <see cref="uint"/> words (32 bytes).</summary>
    public const int FormatV2HeaderWordCount = 8;

    /// <summary>Size of one <see cref="Tree64InternalNodeV2"/> in 32-bit <see cref="uint"/> words (32 bytes).</summary>
    public const int FormatV2InternalNodeWordCount = Tree64InternalNodeV2.WordCount;

    /// <summary>Size of one <see cref="Tree64LeafNodeV2"/> in 32-bit <see cref="uint"/> words (16 bytes).</summary>
    public const int FormatV2LeafNodeWordCount = Tree64LeafNodeV2.WordCount;

    /// <summary>Number of <c>uvec4</c> entries (16 bytes each) required in the brick metadata scratch SSBO per 64^3 chunk.</summary>
    public const int Build64BrickMetaCountPerChunk = 4096;

    /// <summary>Size in bytes of the brick metadata scratch SSBO per 64^3 chunk (64 KiB).</summary>
    public const int Build64BrickMetaBytesPerChunk = Build64BrickMetaCountPerChunk * 16;

    /// <summary>Size in bytes of the brick value-offset scratch SSBO per 64^3 chunk (16 KiB).</summary>
    public const int Build64BrickValOffsetBytesPerChunk = Build64BrickMetaCountPerChunk * 4;

    /// <summary>Size in bytes of one std430 ray record (<c>vec4 originAndMaxDist; vec4 dirAndPad;</c>).</summary>
    public const int RayRecordByteSize = 32;

    /// <summary>Size in bytes of one std430 ray hit output record.</summary>
    public const int RayHitRecordByteSize = 32;

    /// <summary>
    /// Computes the exact encoded byte length of a Binary Format v2 <see cref="uint"/> packet stored at the
    /// start of <paramref name="v2Words"/> (for example, inside a fixed-stride GPU SSBO slot).
    /// </summary>
    /// <param name="v2Words">Word slice beginning at the 32-byte Format v2 packet header.</param>
    /// <returns>Exact byte length of the packet, or <c>0</c> if the header is invalid or not Format v2.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetEncodedByteLengthV2UInt32(ReadOnlySpan<uint> v2Words)
    {
        if (v2Words.Length < FormatV2HeaderWordCount)
            return 0;

        uint w0 = v2Words[0];
        if ((w0 & 0xFFu) != Tree64Codec.Magic)
            return 0;

        uint verAndSize = (w0 >> 8) & 0xFFu;
        if ((verAndSize & 0x0Fu) != Tree64Codec.FormatVersionV2 || (verAndSize >> 4) != 2u)
            return 0;

        var kind = (Tree64StorageKind)(w0 >> 24);
        return kind switch
        {
            Tree64StorageKind.Empty => Tree64Codec.HeaderSizeV2,
            Tree64StorageKind.Uniform => Tree64Codec.HeaderSizeV2 + 4,
            Tree64StorageKind.Tree or Tree64StorageKind.Dense => checked((int)(v2Words[3] + v2Words[2] * 4u)),
            _ => 0
        };
    }

    /// <summary>
    /// Computes the exact encoded 32-bit word count of a Binary Format v2 <see cref="uint"/> packet stored at the
    /// start of <paramref name="v2Words"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetEncodedWordCountV2UInt32(ReadOnlySpan<uint> v2Words) =>
        GetEncodedByteLengthV2UInt32(v2Words) >> 2;

    /// <summary>
    /// GLSL 4.60 compute shader decoding one or more Binary Format v2 <see cref="uint"/> trees into dense
    /// <see cref="DenseVoxelLayout.Linear"/> (XYZ) storage buffers.
    /// </summary>
    /// <remarks>
    /// Bindings: <c>binding=0</c> readonly <c>uint treeWords[]</c>, <c>binding=1</c> writeonly <c>uint dense[]</c>.
    /// Push constants: <c>uvec4(treeChunkStrideWords, denseChunkStrideVoxels, levels, chunkCount)</c>.
    /// Dispatch: <c>(brickSide, brickSide, brickSide * chunkCount)</c> where <c>brickSide = max(1, (1 &lt;&lt; levels) &gt;&gt; 2)</c>.
    /// </remarks>
    public const string DecodeV2ToDenseLinearGlsl = """
#version 460
layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;

layout(std430, set = 0, binding = 0) readonly buffer TreeBuffer {
    uint treeWords[];
};

layout(std430, set = 0, binding = 1) writeonly buffer DenseBuffer {
    uint dense[];
};

layout(push_constant) uniform PushConstants {
    uint treeChunkStrideWords;
    uint denseChunkStrideVoxels;
    uint levels;
    uint chunkCount;
} pc;

shared uint sKind;
shared uint sLeafLo;
shared uint sLeafHi;
shared uint sFirstVal;
shared uint sUniformVal;
shared uint sValWordBase;

uint popCountPrefix64(uint lo, uint hi, uint bit) {
    if (bit < 32u) {
        return bitCount(lo & ((1u << bit) - 1u));
    }
    return bitCount(lo) + bitCount(hi & ((1u << (bit - 32u)) - 1u));
}

bool testBit64(uint lo, uint hi, uint bit) {
    if (bit < 32u) {
        return (lo & (1u << bit)) != 0u;
    }
    return (hi & (1u << (bit - 32u))) != 0u;
}

void main() {
    uint side = 1u << pc.levels;
    uint brickSide = max(1u, side >> 2u);
    uint chunkIdx = gl_WorkGroupID.z / brickSide;
    if (chunkIdx >= pc.chunkCount) return;

    uint gx = gl_WorkGroupID.x;
    uint gy = gl_WorkGroupID.y;
    uint gz = gl_WorkGroupID.z - chunkIdx * brickSide;
    uint bx = gx << 2u;
    uint by = gy << 2u;
    uint bz = gz << 2u;
    uint lid = gl_LocalInvocationID.x;
    uint treeBase = chunkIdx * pc.treeChunkStrideWords;

    if (lid == 0u) {
        uint w0 = treeWords[treeBase];
        uint kind = (w0 >> 24u) & 0xFFu;
        uint valWordBase = treeWords[treeBase + 3u] >> 2u;
        uint leafWordBase = treeWords[treeBase + 5u] >> 2u;
        sValWordBase = valWordBase;

        if (kind == 0u) {
            sKind = 0u;
            sUniformVal = 0u;
        } else if (kind == 1u) {
            sKind = 1u;
            sUniformVal = treeWords[treeBase + valWordBase];
        } else if (kind == 3u) {
            sKind = 3u;
        } else {
            uint rootShift = pc.levels <= 2u ? 0u : ((pc.levels - 1u) & ~1u);
            if (rootShift == 0u) {
                uint loff = treeBase + leafWordBase;
                sKind = 2u;
                sLeafLo = treeWords[loff];
                sLeafHi = treeWords[loff + 1u];
                sFirstVal = treeWords[loff + 2u];
            } else {
                uint nodeIdx = 0u;
                uint s = rootShift;
                sKind = 0u;
                sUniformVal = 0u;
                for (;;) {
                    uint noff = treeBase + 8u + (nodeIdx << 3u);
                    uint cmLo = treeWords[noff];
                    uint cmHi = treeWords[noff + 1u];
                    uint b = (((bx >> s) & 3u) << 4u) | (((by >> s) & 3u) << 2u) | ((bz >> s) & 3u);
                    if (testBit64(cmLo, cmHi, b)) {
                        uint fc = treeWords[noff + 4u];
                        uint childIdx = fc + popCountPrefix64(cmLo, cmHi, b);
                        if (s == 2u) {
                            uint loff = treeBase + leafWordBase + (childIdx << 2u);
                            sKind = 2u;
                            sLeafLo = treeWords[loff];
                            sLeafHi = treeWords[loff + 1u];
                            sFirstVal = treeWords[loff + 2u];
                            break;
                        }
                        nodeIdx = childIdx;
                        s -= 2u;
                        continue;
                    }
                    uint lmLo = treeWords[noff + 2u];
                    uint lmHi = treeWords[noff + 3u];
                    if (testBit64(lmLo, lmHi, b)) {
                        uint fv = treeWords[noff + 5u];
                        uint vIdx = fv + popCountPrefix64(lmLo, lmHi, b);
                        sKind = 1u;
                        sUniformVal = treeWords[treeBase + valWordBase + vIdx];
                    } else {
                        sKind = 0u;
                        sUniformVal = 0u;
                    }
                    break;
                }
            }
        }
    }

    barrier();

    uint lx = lid >> 4u;
    uint ly = (lid >> 2u) & 3u;
    uint lz = lid & 3u;
    uint x = bx + lx;
    uint y = by + ly;
    uint z = bz + lz;
    if (x >= side || y >= side || z >= side) return;

    uint denseIdx = (x * side + y) * side + z;
    uint outVal = 0u;
    if (sKind == 1u) {
        outVal = sUniformVal;
    } else if (sKind == 2u) {
        if (testBit64(sLeafLo, sLeafHi, lid)) {
            uint rank = popCountPrefix64(sLeafLo, sLeafHi, lid);
            outVal = treeWords[treeBase + sValWordBase + sFirstVal + rank];
        }
    } else if (sKind == 3u) {
        outVal = treeWords[treeBase + sValWordBase + denseIdx];
    }

    dense[chunkIdx * pc.denseChunkStrideVoxels + denseIdx] = outVal;
}
""";

    /// <summary>
    /// GLSL 4.60 compute shader decoding one or more Binary Format v2 <see cref="uint"/> trees into dense
    /// <see cref="DenseVoxelLayout.Brick4x4x4"/> storage buffers with 256-byte coalesced workgroup writes.
    /// </summary>
    /// <remarks>
    /// Bindings: <c>binding=0</c> readonly <c>uint treeWords[]</c>, <c>binding=1</c> writeonly <c>uint dense[]</c>.
    /// Push constants: <c>uvec4(treeChunkStrideWords, denseChunkStrideVoxels, levels, chunkCount)</c> (<c>levels &gt;= 2</c>).
    /// Dispatch: <c>(brickSide, brickSide, brickSide * chunkCount)</c> where <c>brickSide = (1 &lt;&lt; levels) &gt;&gt; 2</c>.
    /// </remarks>
    public const string DecodeV2ToBrick4x4x4Glsl = """
#version 460
layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;

layout(std430, set = 0, binding = 0) readonly buffer TreeBuffer {
    uint treeWords[];
};

layout(std430, set = 0, binding = 1) writeonly buffer DenseBuffer {
    uint dense[];
};

layout(push_constant) uniform PushConstants {
    uint treeChunkStrideWords;
    uint denseChunkStrideVoxels;
    uint levels;
    uint chunkCount;
} pc;

shared uint sKind;
shared uint sLeafLo;
shared uint sLeafHi;
shared uint sFirstVal;
shared uint sUniformVal;
shared uint sValWordBase;

uint popCountPrefix64(uint lo, uint hi, uint bit) {
    if (bit < 32u) {
        return bitCount(lo & ((1u << bit) - 1u));
    }
    return bitCount(lo) + bitCount(hi & ((1u << (bit - 32u)) - 1u));
}

bool testBit64(uint lo, uint hi, uint bit) {
    if (bit < 32u) {
        return (lo & (1u << bit)) != 0u;
    }
    return (hi & (1u << (bit - 32u))) != 0u;
}

void main() {
    uint side = 1u << pc.levels;
    uint brickSide = side >> 2u;
    uint chunkIdx = gl_WorkGroupID.z / brickSide;
    if (chunkIdx >= pc.chunkCount) return;

    uint gx = gl_WorkGroupID.x;
    uint gy = gl_WorkGroupID.y;
    uint gz = gl_WorkGroupID.z - chunkIdx * brickSide;
    uint bx = gx << 2u;
    uint by = gy << 2u;
    uint bz = gz << 2u;
    uint lid = gl_LocalInvocationID.x;
    uint treeBase = chunkIdx * pc.treeChunkStrideWords;

    if (lid == 0u) {
        uint w0 = treeWords[treeBase];
        uint kind = (w0 >> 24u) & 0xFFu;
        uint valWordBase = treeWords[treeBase + 3u] >> 2u;
        uint leafWordBase = treeWords[treeBase + 5u] >> 2u;
        sValWordBase = valWordBase;

        if (kind == 0u) {
            sKind = 0u;
            sUniformVal = 0u;
        } else if (kind == 1u) {
            sKind = 1u;
            sUniformVal = treeWords[treeBase + valWordBase];
        } else if (kind == 3u) {
            sKind = 3u;
        } else {
            uint rootShift = pc.levels <= 2u ? 0u : ((pc.levels - 1u) & ~1u);
            if (rootShift == 0u) {
                uint loff = treeBase + leafWordBase;
                sKind = 2u;
                sLeafLo = treeWords[loff];
                sLeafHi = treeWords[loff + 1u];
                sFirstVal = treeWords[loff + 2u];
            } else {
                uint nodeIdx = 0u;
                uint s = rootShift;
                sKind = 0u;
                sUniformVal = 0u;
                for (;;) {
                    uint noff = treeBase + 8u + (nodeIdx << 3u);
                    uint cmLo = treeWords[noff];
                    uint cmHi = treeWords[noff + 1u];
                    uint b = (((bx >> s) & 3u) << 4u) | (((by >> s) & 3u) << 2u) | ((bz >> s) & 3u);
                    if (testBit64(cmLo, cmHi, b)) {
                        uint fc = treeWords[noff + 4u];
                        uint childIdx = fc + popCountPrefix64(cmLo, cmHi, b);
                        if (s == 2u) {
                            uint loff = treeBase + leafWordBase + (childIdx << 2u);
                            sKind = 2u;
                            sLeafLo = treeWords[loff];
                            sLeafHi = treeWords[loff + 1u];
                            sFirstVal = treeWords[loff + 2u];
                            break;
                        }
                        nodeIdx = childIdx;
                        s -= 2u;
                        continue;
                    }
                    uint lmLo = treeWords[noff + 2u];
                    uint lmHi = treeWords[noff + 3u];
                    if (testBit64(lmLo, lmHi, b)) {
                        uint fv = treeWords[noff + 5u];
                        uint vIdx = fv + popCountPrefix64(lmLo, lmHi, b);
                        sKind = 1u;
                        sUniformVal = treeWords[treeBase + valWordBase + vIdx];
                    } else {
                        sKind = 0u;
                        sUniformVal = 0u;
                    }
                    break;
                }
            }
        }
    }

    barrier();

    uint brickFlatIdx = (gx * brickSide + gy) * brickSide + gz;
    uint outVal = 0u;
    if (sKind == 1u) {
        outVal = sUniformVal;
    } else if (sKind == 2u) {
        if (testBit64(sLeafLo, sLeafHi, lid)) {
            uint rank = popCountPrefix64(sLeafLo, sLeafHi, lid);
            outVal = treeWords[treeBase + sValWordBase + sFirstVal + rank];
        }
    } else if (sKind == 3u) {
        uint lx = lid >> 4u;
        uint ly = (lid >> 2u) & 3u;
        uint lz = lid & 3u;
        uint linIdx = ((bx + lx) * side + (by + ly)) * side + (bz + lz);
        outVal = treeWords[treeBase + sValWordBase + linIdx];
    }

    dense[chunkIdx * pc.denseChunkStrideVoxels + (brickFlatIdx << 6u) + lid] = outVal;
}
""";

    /// <summary>
    /// GLSL 4.60 compute shader (Pass 1 of 3) classifying all 4,096 <c>4x4x4</c> bricks of one or more
    /// dense <c>64^3</c> <see cref="uint"/> volumes (<see cref="DenseVoxelLayout.Linear"/> or
    /// <see cref="DenseVoxelLayout.Brick4x4x4"/>) into a 64 KiB/chunk <c>uvec4</c> metadata buffer.
    /// </summary>
    /// <remarks>
    /// Bindings: <c>binding=0</c> readonly <c>uint dense[]</c>, <c>binding=1</c> writeonly <c>uvec4 brickMeta[]</c>.
    /// Push constants: <c>uvec4(denseChunkStrideVoxels, layoutMode [0=Linear, 1=Brick4x4x4], chunkCount, 0)</c>.
    /// Dispatch: <c>(16, 16, 16 * chunkCount)</c>.
    /// </remarks>
    public const string BuildV2Dense64Pass1BricksGlsl = """
#version 460
#extension GL_KHR_shader_subgroup_basic : enable
#extension GL_KHR_shader_subgroup_ballot : enable
#extension GL_KHR_shader_subgroup_vote : enable
layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;

layout(std430, set = 0, binding = 0) readonly buffer DenseBuffer {
    uint dense[];
};

layout(std430, set = 0, binding = 1) writeonly buffer BrickMetaBuffer {
    uvec4 brickMeta[];
};

layout(push_constant) uniform PushConstants {
    uint denseChunkStrideVoxels;
    uint layoutMode;
    uint chunkCount;
    uint reserved;
} pc;

shared uint sMaskLo;
shared uint sMaskHi;
shared uint sFirst0;
shared uint sFirst1;
shared uint sSame0;
shared uint sSame1;
shared uint sDiff;

void main() {
    uint chunkIdx = gl_WorkGroupID.z >> 4u;
    if (chunkIdx >= pc.chunkCount) return;

    uint gx = gl_WorkGroupID.x;
    uint gy = gl_WorkGroupID.y;
    uint gz = gl_WorkGroupID.z & 15u;
    uint lid = gl_LocalInvocationID.x;

    uint v;
    uint denseBase = chunkIdx * pc.denseChunkStrideVoxels;
    if (pc.layoutMode == 0u) {
        uint x = (gx << 2u) | (lid >> 4u);
        uint y = (gy << 2u) | ((lid >> 2u) & 3u);
        uint z = (gz << 2u) | (lid & 3u);
        v = dense[denseBase + (x << 12u) + (y << 6u) + z];
    } else {
        uint brickFlat = (gx << 8u) | (gy << 4u) | gz;
        v = dense[denseBase + (brickFlat << 6u) + lid];
    }

    if (gl_SubgroupSize == 64u) {
        uvec4 nz = subgroupBallot(v != 0u);
        uint firstVal = subgroupBroadcastFirst(v);
        bool allSame = subgroupAll(v == firstVal);
        if (lid == 0u) {
            uint l1 = ((gx >> 2u) << 4u) | ((gy >> 2u) << 2u) | (gz >> 2u);
            uint l0 = ((gx & 3u) << 4u) | ((gy & 3u) << 2u) | (gz & 3u);
            uint outIdx = (chunkIdx << 12u) + ((l1 << 6u) | l0);
            if ((nz.x | nz.y) == 0u) brickMeta[outIdx] = uvec4(0u, 0u, 0u, 0u);
            else if (allSame) brickMeta[outIdx] = uvec4(1u, firstVal, 0u, 0u);
            else brickMeta[outIdx] = uvec4(2u, nz.x, nz.y, bitCount(nz.x) + bitCount(nz.y));
        }
        return;
    }

    if (gl_SubgroupSize == 32u) {
        uvec4 nz = subgroupBallot(v != 0u);
        uint firstVal = subgroupBroadcastFirst(v);
        uint sgSame = subgroupAll(v == firstVal) ? 1u : 0u;
        if (gl_SubgroupInvocationID == 0u) {
            if (gl_SubgroupID == 0u) {
                sMaskLo = nz.x;
                sFirst0 = firstVal;
                sSame0 = sgSame;
            } else {
                sMaskHi = nz.x;
                sFirst1 = firstVal;
                sSame1 = sgSame;
            }
        }
        barrier();
        if (lid == 0u) {
            uint l1 = ((gx >> 2u) << 4u) | ((gy >> 2u) << 2u) | (gz >> 2u);
            uint l0 = ((gx & 3u) << 4u) | ((gy & 3u) << 2u) | (gz & 3u);
            uint outIdx = (chunkIdx << 12u) + ((l1 << 6u) | l0);
            uint mLo = sMaskLo;
            uint mHi = sMaskHi;
            if ((mLo | mHi) == 0u) {
                brickMeta[outIdx] = uvec4(0u, 0u, 0u, 0u);
            } else if (sSame0 != 0u && sSame1 != 0u && sFirst0 == sFirst1) {
                brickMeta[outIdx] = uvec4(1u, sFirst0, 0u, 0u);
            } else {
                brickMeta[outIdx] = uvec4(2u, mLo, mHi, bitCount(mLo) + bitCount(mHi));
            }
        }
        return;
    }

    if (lid == 0u) {
        sMaskLo = 0u;
        sMaskHi = 0u;
        sFirst0 = v;
        sDiff = 0u;
    }
    barrier();
    if (v != 0u) {
        if (lid < 32u) atomicOr(sMaskLo, 1u << lid);
        else atomicOr(sMaskHi, 1u << (lid - 32u));
    }
    if (v != sFirst0) sDiff = 1u;
    barrier();
    if (lid == 0u) {
        uint l1 = ((gx >> 2u) << 4u) | ((gy >> 2u) << 2u) | (gz >> 2u);
        uint l0 = ((gx & 3u) << 4u) | ((gy & 3u) << 2u) | (gz & 3u);
        uint outIdx = (chunkIdx << 12u) + ((l1 << 6u) | l0);
        uint mLo = sMaskLo;
        uint mHi = sMaskHi;
        if ((mLo | mHi) == 0u) brickMeta[outIdx] = uvec4(0u, 0u, 0u, 0u);
        else if (sDiff == 0u) brickMeta[outIdx] = uvec4(1u, sFirst0, 0u, 0u);
        else brickMeta[outIdx] = uvec4(2u, mLo, mHi, bitCount(mLo) + bitCount(mHi));
    }
}
""";

    /// <summary>
    /// GLSL 4.60 compute shader (Pass 1 of 3) evaluating a procedural <c>64^3</c> 3D sphere with O(1) per-brick
    /// bounding-sphere pruning directly into the brick metadata buffer (zero dense VRAM required).
    /// </summary>
    /// <remarks>
    /// Bindings: <c>binding=0</c> writeonly <c>uvec4 brickMeta[]</c>.
    /// Push constants (32 bytes): <c>vec4(centerX, centerY, centerZ, radius)</c>, <c>uvec4(insideMaterial, surfaceMask, chunkCount, 0)</c>.
    /// Dispatch: <c>(16, 16, 16 * chunkCount)</c>.
    /// </remarks>
    public const string BuildV2ProceduralSphere64Pass1Glsl = """
#version 460
#extension GL_KHR_shader_subgroup_basic : enable
#extension GL_KHR_shader_subgroup_ballot : enable
#extension GL_KHR_shader_subgroup_vote : enable
layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;

layout(std430, set = 0, binding = 0) writeonly buffer BrickMetaBuffer {
    uvec4 brickMeta[];
};

layout(push_constant) uniform PushConstants {
    float centerX;
    float centerY;
    float centerZ;
    float radius;
    uint insideMaterial;
    uint surfaceMask;
    uint chunkCount;
    uint reserved;
} pc;

shared uint sMaskLo;
shared uint sMaskHi;
shared uint sFirst0;
shared uint sFirst1;
shared uint sSame0;
shared uint sSame1;
shared uint sDiff;

void main() {
    uint chunkIdx = gl_WorkGroupID.z >> 4u;
    if (chunkIdx >= pc.chunkCount) return;

    uint gx = gl_WorkGroupID.x;
    uint gy = gl_WorkGroupID.y;
    uint gz = gl_WorkGroupID.z & 15u;
    uint lid = gl_LocalInvocationID.x;
    uint bx = gx << 2u;
    uint by = gy << 2u;
    uint bz = gz << 2u;
    uint l1 = ((gx >> 2u) << 4u) | ((gy >> 2u) << 2u) | (gz >> 2u);
    uint l0 = ((gx & 3u) << 4u) | ((gy & 3u) << 2u) | (gz & 3u);
    uint outIdx = (chunkIdx << 12u) + ((l1 << 6u) | l0);

    // Uniform workgroup-wide brick-level AABB-sphere pruning (zero barrier needed for early-out!)
    float bdx = (float(bx) + 2.0) - pc.centerX;
    float bdy = (float(by) + 2.0) - pc.centerY;
    float bdz = (float(bz) + 2.0) - pc.centerZ;
    float bDistSq = bdx * bdx + bdy * bdy + bdz * bdz;
    float outR = pc.radius + 3.4641016; // 2.0 * sqrt(3)
    if (bDistSq > outR * outR) {
        if (lid == 0u) brickMeta[outIdx] = uvec4(0u, 0u, 0u, 0u);
        return;
    }
    float strictInR = pc.radius - 4.3301270; // 2.5 * sqrt(3)
    if (strictInR > 0.0 && bDistSq <= strictInR * strictInR) {
        if (lid == 0u) brickMeta[outIdx] = uvec4(1u, pc.insideMaterial, 0u, 0u);
        return;
    }

    uint lx = lid >> 4u;
    uint ly = (lid >> 2u) & 3u;
    uint lz = lid & 3u;
    float dx = float(bx + lx) + 0.5 - pc.centerX;
    float dy = float(by + ly) + 0.5 - pc.centerY;
    float dz = float(bz + lz) + 0.5 - pc.centerZ;
    float distSq = dx * dx + dy * dy + dz * dz;

    float rSq = pc.radius * pc.radius;
    float inR = pc.radius - 0.8660254;
    float inRSq = inR > 0.0 ? inR * inR : -1.0;

    uint v = 0u;
    if (distSq <= inRSq) {
        v = pc.insideMaterial;
    } else if (distSq <= rSq) {
        v = pc.insideMaterial + ((bx + by + bz + lid) & pc.surfaceMask);
    }

    if (gl_SubgroupSize == 64u) {
        uvec4 nz = subgroupBallot(v != 0u);
        uint firstVal = subgroupBroadcastFirst(v);
        bool allSame = subgroupAll(v == firstVal);
        if (lid == 0u) {
            if ((nz.x | nz.y) == 0u) brickMeta[outIdx] = uvec4(0u, 0u, 0u, 0u);
            else if (allSame) brickMeta[outIdx] = uvec4(1u, firstVal, 0u, 0u);
            else brickMeta[outIdx] = uvec4(2u, nz.x, nz.y, bitCount(nz.x) + bitCount(nz.y));
        }
        return;
    }

    if (gl_SubgroupSize == 32u) {
        uvec4 nz = subgroupBallot(v != 0u);
        uint firstVal = subgroupBroadcastFirst(v);
        uint sgSame = subgroupAll(v == firstVal) ? 1u : 0u;
        if (gl_SubgroupInvocationID == 0u) {
            if (gl_SubgroupID == 0u) {
                sMaskLo = nz.x;
                sFirst0 = firstVal;
                sSame0 = sgSame;
            } else {
                sMaskHi = nz.x;
                sFirst1 = firstVal;
                sSame1 = sgSame;
            }
        }
        barrier();
        if (lid == 0u) {
            uint mLo = sMaskLo;
            uint mHi = sMaskHi;
            if ((mLo | mHi) == 0u) {
                brickMeta[outIdx] = uvec4(0u, 0u, 0u, 0u);
            } else if (sSame0 != 0u && sSame1 != 0u && sFirst0 == sFirst1) {
                brickMeta[outIdx] = uvec4(1u, sFirst0, 0u, 0u);
            } else {
                brickMeta[outIdx] = uvec4(2u, mLo, mHi, bitCount(mLo) + bitCount(mHi));
            }
        }
        return;
    }

    if (lid == 0u) {
        sMaskLo = 0u;
        sMaskHi = 0u;
        sFirst0 = v;
        sDiff = 0u;
    }
    barrier();
    if (v != 0u) {
        if (lid < 32u) atomicOr(sMaskLo, 1u << lid);
        else atomicOr(sMaskHi, 1u << (lid - 32u));
    }
    if (v != sFirst0) sDiff = 1u;
    barrier();
    if (lid == 0u) {
        uint mLo = sMaskLo;
        uint mHi = sMaskHi;
        if ((mLo | mHi) == 0u) brickMeta[outIdx] = uvec4(0u, 0u, 0u, 0u);
        else if (sDiff == 0u) brickMeta[outIdx] = uvec4(1u, sFirst0, 0u, 0u);
        else brickMeta[outIdx] = uvec4(2u, mLo, mHi, bitCount(mLo) + bitCount(mHi));
    }
}
""";

    /// <summary>
    /// GLSL 4.60 compute shader (Pass 2 of 3) assembling the complete monotonic Binary Format v2 header,
    /// internal nodes, leaf nodes, coarse values, and per-brick scatter offsets for each <c>64^3</c> chunk
    /// in one 64-thread workgroup per chunk.
    /// </summary>
    /// <remarks>
    /// Bindings: <c>binding=0</c> readonly <c>uvec4 brickMeta[]</c>, <c>binding=1</c> writeonly <c>uint treeWords[]</c>,
    /// <c>binding=2</c> writeonly <c>uint brickValOff[]</c>.
    /// Push constants: <c>uvec4(treeChunkStrideWords, chunkCount, 0, 0)</c>.
    /// Dispatch: <c>(chunkCount, 1, 1)</c>.
    /// </remarks>
    public const string BuildV2FromBricks64Pass2PackGlsl = """
#version 460
layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;

layout(std430, set = 0, binding = 0) readonly buffer BrickMetaBuffer {
    uvec4 brickMeta[];
};

layout(std430, set = 0, binding = 1) writeonly buffer TreeBuffer {
    uint treeWords[];
};

layout(std430, set = 0, binding = 2) writeonly buffer BrickValOffBuffer {
    uint brickValOff[];
};

layout(push_constant) uniform PushConstants {
    uint treeChunkStrideWords;
    uint chunkCount;
    uint reserved0;
    uint reserved1;
} pc;

shared uint sL1Kind[64];
shared uint sL1Unif[64];
shared uint sL1LeafNodes[64];
shared uint sL1ValTotal[64];
shared uint sIntIdx[64];
shared uint sFirstLeaf[64];
shared uint sFirstVal[64];
shared uint sRootKind;
shared uint sLeafWordBase;
shared uint sValWordBase;

void main() {
    uint chunkIdx = gl_WorkGroupID.x;
    if (chunkIdx >= pc.chunkCount) return;

    uint l1 = gl_LocalInvocationID.x;
    uint metaBase = (chunkIdx << 12u) + (l1 << 6u);
    uint outBase = chunkIdx * pc.treeChunkStrideWords;

    uint subLo = 0u, subHi = 0u;
    uint leafLo = 0u, leafHi = 0u;
    uint leafNodeCnt = 0u;
    uint coarseCnt = 0u;
    uint leafValSum = 0u;
    uint firstUnif = 0u;
    bool allUnifSame = true;

    for (uint b = 0u; b < 64u; b++) {
        uvec4 m = brickMeta[metaBase + b];
        if (m.x == 0u) {
            allUnifSame = false;
        } else if (m.x == 1u) {
            if (b < 32u) leafLo |= (1u << b); else leafHi |= (1u << (b - 32u));
            if (coarseCnt == 0u) firstUnif = m.y;
            else if (m.y != firstUnif) allUnifSame = false;
            coarseCnt++;
        } else {
            allUnifSame = false;
            if (b < 32u) subLo |= (1u << b); else subHi |= (1u << (b - 32u));
            leafNodeCnt++;
            leafValSum += m.w;
        }
    }

    uint l1Kind;
    if ((subLo | subHi | leafLo | leafHi) == 0u) {
        l1Kind = 0u;
        sL1Unif[l1] = 0u;
        sL1LeafNodes[l1] = 0u;
        sL1ValTotal[l1] = 0u;
    } else if (coarseCnt == 64u && allUnifSame) {
        l1Kind = 1u;
        sL1Unif[l1] = firstUnif;
        sL1LeafNodes[l1] = 0u;
        sL1ValTotal[l1] = 0u;
    } else {
        l1Kind = 2u;
        sL1Unif[l1] = 0u;
        sL1LeafNodes[l1] = leafNodeCnt;
        sL1ValTotal[l1] = coarseCnt + leafValSum;
    }
    sL1Kind[l1] = l1Kind;
    barrier();

    if (l1 == 0u) {
        uint rSubLo = 0u, rSubHi = 0u;
        uint rLeafLo = 0u, rLeafHi = 0u;
        uint rIntCnt = 1u;
        uint rLeafCnt = 0u;
        uint totalLeaves = 0u;
        uint rFirstUnif = 0u;
        bool rAllUnifSame = true;

        for (uint i = 0u; i < 64u; i++) {
            uint k = sL1Kind[i];
            if (k == 0u) {
                rAllUnifSame = false;
            } else if (k == 1u) {
                if (i < 32u) rLeafLo |= (1u << i); else rLeafHi |= (1u << (i - 32u));
                if (rLeafCnt == 0u) rFirstUnif = sL1Unif[i];
                else if (sL1Unif[i] != rFirstUnif) rAllUnifSame = false;
                rLeafCnt++;
            } else {
                rAllUnifSame = false;
                if (i < 32u) rSubLo |= (1u << i); else rSubHi |= (1u << (i - 32u));
                sIntIdx[i] = rIntCnt++;
                sFirstLeaf[i] = totalLeaves;
                totalLeaves += sL1LeafNodes[i];
            }
        }

        // Word0 base: Magic=0x56, FormatV2=2 | (UInt32 SizeCode=2 << 4) = 0x22, Levels=6
        const uint kHeaderBase = 0x00062256u;
        if ((rSubLo | rSubHi | rLeafLo | rLeafHi) == 0u) {
            sRootKind = 0u;
            treeWords[outBase + 0u] = kHeaderBase; // Empty (kind=0)
            treeWords[outBase + 1u] = 0u;
            treeWords[outBase + 2u] = 0u;
            treeWords[outBase + 3u] = 32u;
            treeWords[outBase + 4u] = 0u;
            treeWords[outBase + 5u] = 32u;
            treeWords[outBase + 6u] = 0u;
            treeWords[outBase + 7u] = 0u;
        } else if (rLeafCnt == 64u && rAllUnifSame) {
            sRootKind = 1u;
            treeWords[outBase + 0u] = kHeaderBase | (1u << 24u); // Uniform (kind=1)
            treeWords[outBase + 1u] = 0u;
            treeWords[outBase + 2u] = 1u;
            treeWords[outBase + 3u] = 32u;
            treeWords[outBase + 4u] = 0u;
            treeWords[outBase + 5u] = 32u;
            treeWords[outBase + 6u] = 0u;
            treeWords[outBase + 7u] = 0u;
            treeWords[outBase + 8u] = rFirstUnif;
        } else {
            sRootKind = 2u;
            uint runningVals = rLeafCnt;
            for (uint i = 0u; i < 64u; i++) {
                if (sL1Kind[i] == 2u) {
                    sFirstVal[i] = runningVals;
                    runningVals += sL1ValTotal[i];
                }
            }

            uint leafWordBase = 8u + (rIntCnt << 3u);
            uint valWordBase = leafWordBase + (totalLeaves << 2u);
            sLeafWordBase = leafWordBase;
            sValWordBase = valWordBase;

            treeWords[outBase + 0u] = kHeaderBase | (2u << 24u); // Tree (kind=2)
            treeWords[outBase + 1u] = rIntCnt;
            treeWords[outBase + 2u] = runningVals;
            treeWords[outBase + 3u] = valWordBase << 2u;
            treeWords[outBase + 4u] = totalLeaves;
            treeWords[outBase + 5u] = leafWordBase << 2u;
            treeWords[outBase + 6u] = 0u;
            treeWords[outBase + 7u] = 0u;

            // Root InternalNodeV2 at outBase + 8
            treeWords[outBase + 8u]  = rSubLo;
            treeWords[outBase + 9u]  = rSubHi;
            treeWords[outBase + 10u] = rLeafLo;
            treeWords[outBase + 11u] = rLeafHi;
            treeWords[outBase + 12u] = rIntCnt > 1u ? 1u : 0u;
            treeWords[outBase + 13u] = 0u;
            treeWords[outBase + 14u] = 0u;
            treeWords[outBase + 15u] = 0u;

            uint rootCoarseCursor = 0u;
            for (uint i = 0u; i < 64u; i++) {
                if (sL1Kind[i] == 1u) {
                    treeWords[outBase + valWordBase + rootCoarseCursor++] = sL1Unif[i];
                }
            }
        }
    }
    barrier();

    if (sRootKind != 2u || l1Kind != 2u) {
        for (uint b = 0u; b < 64u; b++) {
            brickValOff[metaBase + b] = 0xFFFFFFFFu;
        }
        return;
    }

    uint intOff = outBase + 8u + (sIntIdx[l1] << 3u);
    uint myFirstLeaf = sFirstLeaf[l1];
    uint myFirstVal = sFirstVal[l1];

    treeWords[intOff + 0u] = subLo;
    treeWords[intOff + 1u] = subHi;
    treeWords[intOff + 2u] = leafLo;
    treeWords[intOff + 3u] = leafHi;
    treeWords[intOff + 4u] = leafNodeCnt > 0u ? myFirstLeaf : 0u;
    treeWords[intOff + 5u] = coarseCnt > 0u ? myFirstVal : 0u;
    treeWords[intOff + 6u] = 0u;
    treeWords[intOff + 7u] = 0u;

    uint coarseCursor = myFirstVal;
    uint leafNodeCursor = myFirstLeaf;
    uint leafValCursor = myFirstVal + coarseCnt;
    uint leafBase = outBase + sLeafWordBase;
    uint valBase = outBase + sValWordBase;

    for (uint b = 0u; b < 64u; b++) {
        uvec4 m = brickMeta[metaBase + b];
        if (m.x == 1u) {
            treeWords[valBase + coarseCursor++] = m.y;
            brickValOff[metaBase + b] = 0xFFFFFFFFu;
        } else if (m.x == 2u) {
            uint lOff = leafBase + (leafNodeCursor << 2u);
            treeWords[lOff + 0u] = m.y;
            treeWords[lOff + 1u] = m.z;
            treeWords[lOff + 2u] = leafValCursor;
            treeWords[lOff + 3u] = m.w;
            brickValOff[metaBase + b] = leafValCursor;
            leafNodeCursor++;
            leafValCursor += m.w;
        } else {
            brickValOff[metaBase + b] = 0xFFFFFFFFu;
        }
    }
}
""";

    /// <summary>
    /// GLSL 4.60 compute shader (Pass 3 of 3 for dense inputs) compacting non-zero voxels from mixed
    /// <c>4x4x4</c> bricks directly into the output Binary Format v2 value table.
    /// </summary>
    /// <remarks>
    /// Bindings: <c>binding=0</c> readonly <c>uint dense[]</c>, <c>binding=1</c> readonly <c>uvec4 brickMeta[]</c>,
    /// <c>binding=2</c> readonly <c>uint brickValOff[]</c>, <c>binding=3</c> <c>uint treeWords[]</c>.
    /// Push constants: <c>uvec4(denseChunkStrideVoxels, treeChunkStrideWords, layoutMode [0=Linear, 1=Brick4x4x4], chunkCount)</c>.
    /// Dispatch: <c>(16, 16, 16 * chunkCount)</c>.
    /// </remarks>
    public const string BuildV2Dense64Pass3ScatterValuesGlsl = """
#version 460
layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;

layout(std430, set = 0, binding = 0) readonly buffer DenseBuffer {
    uint dense[];
};

layout(std430, set = 0, binding = 1) readonly buffer BrickMetaBuffer {
    uvec4 brickMeta[];
};

layout(std430, set = 0, binding = 2) readonly buffer BrickValOffBuffer {
    uint brickValOff[];
};

layout(std430, set = 0, binding = 3) buffer TreeBuffer {
    uint treeWords[];
};

layout(push_constant) uniform PushConstants {
    uint denseChunkStrideVoxels;
    uint treeChunkStrideWords;
    uint layoutMode;
    uint chunkCount;
} pc;

uint popCountPrefix64(uint lo, uint hi, uint bit) {
    if (bit < 32u) {
        return bitCount(lo & ((1u << bit) - 1u));
    }
    return bitCount(lo) + bitCount(hi & ((1u << (bit - 32u)) - 1u));
}

bool testBit64(uint lo, uint hi, uint bit) {
    if (bit < 32u) {
        return (lo & (1u << bit)) != 0u;
    }
    return (hi & (1u << (bit - 32u))) != 0u;
}

void main() {
    uint chunkIdx = gl_WorkGroupID.z >> 4u;
    if (chunkIdx >= pc.chunkCount) return;

    uint gx = gl_WorkGroupID.x;
    uint gy = gl_WorkGroupID.y;
    uint gz = gl_WorkGroupID.z & 15u;
    uint l1 = ((gx >> 2u) << 4u) | ((gy >> 2u) << 2u) | (gz >> 2u);
    uint l0 = ((gx & 3u) << 4u) | ((gy & 3u) << 2u) | (gz & 3u);
    uint metaIdx = (chunkIdx << 12u) + ((l1 << 6u) | l0);

    uint dstOff = brickValOff[metaIdx];
    if (dstOff == 0xFFFFFFFFu) return;

    uvec4 m = brickMeta[metaIdx];
    uint lid = gl_LocalInvocationID.x;
    if (!testBit64(m.y, m.z, lid)) return;

    uint denseBase = chunkIdx * pc.denseChunkStrideVoxels;
    uint v;
    if (pc.layoutMode == 0u) {
        uint x = (gx << 2u) | (lid >> 4u);
        uint y = (gy << 2u) | ((lid >> 2u) & 3u);
        uint z = (gz << 2u) | (lid & 3u);
        v = dense[denseBase + (x << 12u) + (y << 6u) + z];
    } else {
        uint brickFlat = (gx << 8u) | (gy << 4u) | gz;
        v = dense[denseBase + (brickFlat << 6u) + lid];
    }

    uint treeBase = chunkIdx * pc.treeChunkStrideWords;
    uint valWordBase = treeWords[treeBase + 3u] >> 2u;
    uint rank = popCountPrefix64(m.y, m.z, lid);
    treeWords[treeBase + valWordBase + dstOff + rank] = v;
}
""";

    /// <summary>
    /// GLSL 4.60 compute shader (Pass 3 of 3 for procedural sphere) writing only non-zero surface voxels
    /// directly into the output Binary Format v2 value table (zero dense VRAM required).
    /// </summary>
    /// <remarks>
    /// Bindings: <c>binding=0</c> readonly <c>uvec4 brickMeta[]</c>, <c>binding=1</c> readonly <c>uint brickValOff[]</c>,
    /// <c>binding=2</c> <c>uint treeWords[]</c>.
    /// Push constants (32 bytes): <c>vec4(centerX, centerY, centerZ, radius)</c>,
    /// <c>uvec4(insideMaterial, surfaceMask, treeChunkStrideWords, chunkCount)</c>.
    /// Dispatch: <c>(16, 16, 16 * chunkCount)</c>.
    /// </remarks>
    public const string BuildV2ProceduralSphere64Pass3ScatterValuesGlsl = """
#version 460
layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;

layout(std430, set = 0, binding = 0) readonly buffer BrickMetaBuffer {
    uvec4 brickMeta[];
};

layout(std430, set = 0, binding = 1) readonly buffer BrickValOffBuffer {
    uint brickValOff[];
};

layout(std430, set = 0, binding = 2) buffer TreeBuffer {
    uint treeWords[];
};

layout(push_constant) uniform PushConstants {
    float centerX;
    float centerY;
    float centerZ;
    float radius;
    uint insideMaterial;
    uint surfaceMask;
    uint treeChunkStrideWords;
    uint chunkCount;
} pc;

uint popCountPrefix64(uint lo, uint hi, uint bit) {
    if (bit < 32u) {
        return bitCount(lo & ((1u << bit) - 1u));
    }
    return bitCount(lo) + bitCount(hi & ((1u << (bit - 32u)) - 1u));
}

bool testBit64(uint lo, uint hi, uint bit) {
    if (bit < 32u) {
        return (lo & (1u << bit)) != 0u;
    }
    return (hi & (1u << (bit - 32u))) != 0u;
}

void main() {
    uint chunkIdx = gl_WorkGroupID.z >> 4u;
    if (chunkIdx >= pc.chunkCount) return;

    uint gx = gl_WorkGroupID.x;
    uint gy = gl_WorkGroupID.y;
    uint gz = gl_WorkGroupID.z & 15u;
    uint l1 = ((gx >> 2u) << 4u) | ((gy >> 2u) << 2u) | (gz >> 2u);
    uint l0 = ((gx & 3u) << 4u) | ((gy & 3u) << 2u) | (gz & 3u);
    uint metaIdx = (chunkIdx << 12u) + ((l1 << 6u) | l0);

    uint dstOff = brickValOff[metaIdx];
    if (dstOff == 0xFFFFFFFFu) return;

    uvec4 m = brickMeta[metaIdx];
    uint lid = gl_LocalInvocationID.x;
    if (!testBit64(m.y, m.z, lid)) return;

    uint bx = gx << 2u;
    uint by = gy << 2u;
    uint bz = gz << 2u;
    uint lx = lid >> 4u;
    uint ly = (lid >> 2u) & 3u;
    uint lz = lid & 3u;
    float dx = float(bx + lx) + 0.5 - pc.centerX;
    float dy = float(by + ly) + 0.5 - pc.centerY;
    float dz = float(bz + lz) + 0.5 - pc.centerZ;
    float distSq = dx * dx + dy * dy + dz * dz;

    float inR = pc.radius - 0.8660254;
    float inRSq = inR > 0.0 ? inR * inR : -1.0;
    uint v = (distSq <= inRSq)
        ? pc.insideMaterial
        : (pc.insideMaterial + ((bx + by + bz + lid) & pc.surfaceMask));

    uint treeBase = chunkIdx * pc.treeChunkStrideWords;
    uint valWordBase = treeWords[treeBase + 3u] >> 2u;
    uint rank = popCountPrefix64(m.y, m.z, lid);
    treeWords[treeBase + valWordBase + dstOff + rank] = v;
}
""";

    /// <summary>
    /// GLSL 4.60 compute shader executing batched hierarchical 64-tree DDA raycasts directly against a
    /// Binary Format v2 <see cref="uint"/> SSBO with exact bit-mirrored CPU <see cref="Tree64.Raycast"/> parity.
    /// </summary>
    /// <remarks>
    /// Bindings: <c>binding=0</c> readonly <c>uint treeWords[]</c>,
    /// <c>binding=1</c> readonly <c>vec4 rays[]</c> (2 <c>vec4</c>s per ray: <c>origin.xyz, maxDist</c> and <c>dir.xyz, 0</c>),
    /// <c>binding=2</c> writeonly <c>Tree64GpuHit hits[]</c> (32 bytes/ray).
    /// Push constants: <c>uvec4(rayCount, treeWordOffset, 0, 0)</c>.
    /// Dispatch: <c>((rayCount + 63) / 64, 1, 1)</c>.
    /// </remarks>
    public const string RaycastV2BatchGlsl = """
#version 460
layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;

struct Tree64GpuHit {
    float distance;
    uint value;
    int x;
    int y;
    int z;
    int lodLevel;
    int normalPacked; // byte0=nx (signed), byte1=ny, byte2=nz
    uint hitAndSteps; // bit31=hit, bits0..30=steps
};

layout(std430, set = 0, binding = 0) readonly buffer TreeBuffer {
    uint treeWords[];
};

layout(std430, set = 0, binding = 1) readonly buffer RayBuffer {
    vec4 rays[];
};

layout(std430, set = 0, binding = 2) writeonly buffer HitBuffer {
    Tree64GpuHit hits[];
};

layout(push_constant) uniform PushConstants {
    uint rayCount;
    uint treeWordOffset;
    uint reserved0;
    uint reserved1;
} pc;

uint popCountPrefix64(uint lo, uint hi, uint bit) {
    if (bit < 32u) {
        return bitCount(lo & ((1u << bit) - 1u));
    }
    return bitCount(lo) + bitCount(hi & ((1u << (bit - 32u)) - 1u));
}

bool testBit64(uint lo, uint hi, uint bit) {
    if (bit < 32u) {
        return (lo & (1u << bit)) != 0u;
    }
    return (hi & (1u << (bit - 32u))) != 0u;
}

int clampFloorNonNeg(float val, int lower, int hi) {
    float clamped = min(max(val, float(lower)), float(hi));
    return int(clamped);
}

int reconcilePos(int lower, int hi, float origin, float dir, float invDir, float t) {
    int c = clampFloorNonNeg(origin + dir * t, lower, hi);
    while (c < hi && (float(c + 1) - origin) * invDir <= t) c++;
    while (c > lower && (float(c) - origin) * invDir > t) c--;
    return c;
}

int packNormal(int hitAxis, int flipX, int flipY, int flipZ) {
    int nx = hitAxis == 1 ? (flipX != 0 ? 1 : -1) : 0;
    int ny = hitAxis == 2 ? (flipY != 0 ? 1 : -1) : 0;
    int nz = hitAxis == 3 ? (flipZ != 0 ? 1 : -1) : 0;
    return (nx & 0xFF) | ((ny & 0xFF) << 8) | ((nz & 0xFF) << 16);
}

void writeMiss(uint rayIdx) {
    Tree64GpuHit h;
    h.distance = 0.0;
    h.value = 0u;
    h.x = 0;
    h.y = 0;
    h.z = 0;
    h.lodLevel = 0;
    h.normalPacked = 0;
    h.hitAndSteps = 0u;
    hits[rayIdx] = h;
}

void writeHit(uint rayIdx, float t, uint val, int x, int y, int z, int lod, int hitAxis, int flipX, int flipY, int flipZ, uint steps) {
    Tree64GpuHit h;
    h.distance = t;
    h.value = val;
    h.x = x;
    h.y = y;
    h.z = z;
    h.lodLevel = lod;
    h.normalPacked = packNormal(hitAxis, flipX, flipY, flipZ);
    h.hitAndSteps = 0x80000000u | (steps & 0x7FFFFFFFu);
    hits[rayIdx] = h;
}

void main() {
    uint rayIdx = gl_GlobalInvocationID.x;
    if (rayIdx >= pc.rayCount) return;

    uint treeBase = pc.treeWordOffset;
    uint w0 = treeWords[treeBase];
    uint kind = (w0 >> 24u) & 0xFFu;
    if (kind == 0u) {
        writeMiss(rayIdx);
        return;
    }

    vec4 oAndMax = rays[rayIdx << 1u];
    vec4 dAndPad = rays[(rayIdx << 1u) | 1u];
    float ox = oAndMax.x, oy = oAndMax.y, oz = oAndMax.z, maxDistance = oAndMax.w;
    float dx = dAndPad.x, dy = dAndPad.y, dz = dAndPad.z;

    if (maxDistance <= 0.0 || !(dx * dx + dy * dy + dz * dz > 0.0)) {
        writeMiss(rayIdx);
        return;
    }

    int levels = int((w0 >> 16u) & 0xFFu);
    int side = 1 << levels;
    int sideM1 = side - 1;
    float sideF = float(side);

    int flipX = 0, flipY = 0, flipZ = 0;
    if (dx < -1e-20) { dx = -dx; ox = sideF - ox; flipX = sideM1; }
    else if (dx < 1e-20) { dx = 0.0; if (!(ox >= 0.0 && ox < sideF)) { writeMiss(rayIdx); return; } }

    if (dy < -1e-20) { dy = -dy; oy = sideF - oy; flipY = sideM1; }
    else if (dy < 1e-20) { dy = 0.0; if (!(oy >= 0.0 && oy < sideF)) { writeMiss(rayIdx); return; } }

    if (dz < -1e-20) { dz = -dz; oz = sideF - oz; flipZ = sideM1; }
    else if (dz < 1e-20) { dz = 0.0; if (!(oz >= 0.0 && oz < sideF)) { writeMiss(rayIdx); return; } }

    float posInf = uintBitsToFloat(0x7F800000u);
    float invX = dx > 0.0 ? (1.0 / dx) : posInf;
    float invY = dy > 0.0 ? (1.0 / dy) : posInf;
    float invZ = dz > 0.0 ? (1.0 / dz) : posInf;

    float tEnter = -1e30;
    float tExit = maxDistance;
    int hitAxis = 0;

    if (dx > 0.0) { float nearT = -ox * invX, farT = (sideF - ox) * invX; if (nearT > tEnter) { tEnter = nearT; hitAxis = 1; } tExit = min(tExit, farT); }
    if (dy > 0.0) { float nearT = -oy * invY, farT = (sideF - oy) * invY; if (nearT > tEnter) { tEnter = nearT; hitAxis = 2; } tExit = min(tExit, farT); }
    if (dz > 0.0) { float nearT = -oz * invZ, farT = (sideF - oz) * invZ; if (nearT > tEnter) { tEnter = nearT; hitAxis = 3; } tExit = min(tExit, farT); }

    float t = max(tEnter, 0.0);
    if (!(tExit > t)) { writeMiss(rayIdx); return; }
    if (tEnter < 0.0) hitAxis = 0;

    uint valWordBase = treeWords[treeBase + 3u] >> 2u;
    uint leafWordBase = treeWords[treeBase + 5u] >> 2u;

    if (kind == 1u) {
        writeHit(rayIdx, t, treeWords[treeBase + valWordBase], 0, 0, 0, levels, hitAxis, flipX, flipY, flipZ, 1u);
        return;
    }

    int cx = hitAxis == 1 ? 0 : (dx > 0.0 ? reconcilePos(0, sideM1, ox, dx, invX, t) : clampFloorNonNeg(ox, 0, sideM1));
    int cy = hitAxis == 2 ? 0 : (dy > 0.0 ? reconcilePos(0, sideM1, oy, dy, invY, t) : clampFloorNonNeg(oy, 0, sideM1));
    int cz = hitAxis == 3 ? 0 : (dz > 0.0 ? reconcilePos(0, sideM1, oz, dz, invZ, t) : clampFloorNonNeg(oz, 0, sideM1));

    if (kind == 3u) {
        float tMaxX = (float(cx + 1) - ox) * invX;
        float tMaxY = (float(cy + 1) - oy) * invY;
        float tMaxZ = (float(cz + 1) - oz) * invZ;
        uint uSideD = uint(side);
        int maxStepsD = 3 * side + 8;
        for (int sc = 1; sc <= maxStepsD; sc++) {
            int wx = cx ^ flipX, wy = cy ^ flipY, wz = cz ^ flipZ;
            uint v = treeWords[treeBase + valWordBase + uint((wx * side + wy) * side + wz)];
            if (v != 0u) {
                writeHit(rayIdx, t, v, wx, wy, wz, 0, hitAxis, flipX, flipY, flipZ, uint(sc));
                return;
            }
            float tNext = min(tMaxX, min(tMaxY, tMaxZ));
            if (tNext >= tExit) { writeMiss(rayIdx); return; }
            t = max(t, tNext);
            if (tMaxZ <= tNext) { cz++; tMaxZ += invZ; hitAxis = 3; }
            if (tMaxY <= tNext) { cy++; tMaxY += invY; hitAxis = 2; }
            if (tMaxX <= tNext) { cx++; tMaxX += invX; hitAxis = 1; }
            if (uint(cx | cy | cz) >= uSideD) { writeMiss(rayIdx); return; }
        }
        writeMiss(rayIdx);
        return;
    }

    uint uSide = uint(side);
    uint leafLimit = min(uSide, 4u);
    int flipLeafSlot = ((flipX & 3) << 4) | ((flipY & 3) << 2) | (flipZ & 3);
    int curShift = levels <= 2 ? 0 : ((levels - 1) & ~1);
    uint curNodeIdx = 0u;
    uint stackNodes[4];
    int depth = 0;
    int stepCount = 0;
    int stepBudget = 3 * side + 8;

    uint curCmLo = 0u, curCmHi = 0u;
    uint curLmLo = 0u, curLmHi = 0u;
    uint curFC = 0u, curFV = 0u;

    if (curShift == 0) {
        uint loff = treeBase + leafWordBase;
        curLmLo = treeWords[loff];
        curLmHi = treeWords[loff + 1u];
        curFV = treeWords[loff + 2u];
    } else {
        uint noff = treeBase + 8u;
        curCmLo = treeWords[noff];
        curCmHi = treeWords[noff + 1u];
        curLmLo = treeWords[noff + 2u];
        curLmHi = treeWords[noff + 3u];
        curFC = treeWords[noff + 4u];
        curFV = treeWords[noff + 5u];
    }

    while (stepCount < stepBudget) {
        if (curShift == 0) {
            int lx = cx & 3, ly = cy & 3, lz = cz & 3;
            float tMaxX = (float(cx + 1) - ox) * invX;
            float tMaxY = (float(cy + 1) - oy) * invY;
            float tMaxZ = (float(cz + 1) - oz) * invZ;

            while (stepCount < stepBudget) {
                uint b = uint(((lx << 4) | (ly << 2) | lz) ^ flipLeafSlot);
                stepCount++;

                if (testBit64(curLmLo, curLmHi, b)) {
                    uint valIdx = curFV + popCountPrefix64(curLmLo, curLmHi, b);
                    writeHit(rayIdx, t, treeWords[treeBase + valWordBase + valIdx],
                        cx ^ flipX, cy ^ flipY, cz ^ flipZ, 0,
                        hitAxis, flipX, flipY, flipZ, uint(stepCount));
                    return;
                }

                float tNext = min(tMaxX, min(tMaxY, tMaxZ));
                if (tNext >= tExit) { writeMiss(rayIdx); return; }
                t = max(t, tNext);

                if (tMaxZ <= tNext) { cz++; lz++; tMaxZ += invZ; hitAxis = 3; }
                if (tMaxY <= tNext) { cy++; ly++; tMaxY += invY; hitAxis = 2; }
                if (tMaxX <= tNext) { cx++; lx++; tMaxX += invX; hitAxis = 1; }

                if (uint(lx | ly | lz) >= leafLimit) {
                    if (uint(cx | cy | cz) >= uSide) { writeMiss(rayIdx); return; }
                    uint diff = uint(((cx - (lx >> 2)) ^ cx) | ((cy - (ly >> 2)) ^ cy) | ((cz - (lz >> 2)) ^ cz));
                    int ascend = findMSB(diff) >> 1;
                    depth -= ascend;
                    curShift = ascend << 1;
                    curNodeIdx = stackNodes[depth];
                    uint noff = treeBase + 8u + (curNodeIdx << 3u);
                    curCmLo = treeWords[noff];
                    curCmHi = treeWords[noff + 1u];
                    curLmLo = treeWords[noff + 2u];
                    curLmHi = treeWords[noff + 3u];
                    curFC = treeWords[noff + 4u];
                    curFV = treeWords[noff + 5u];
                    break;
                }
            }
            continue;
        }

        uint cb = uint(((((cx ^ flipX) >> curShift) & 3) << 4) | ((((cy ^ flipY) >> curShift) & 3) << 2) | (((cz ^ flipZ) >> curShift) & 3));
        if (testBit64(curCmLo, curCmHi, cb)) {
            stackNodes[depth] = curNodeIdx;
            depth++;
            curNodeIdx = curFC + popCountPrefix64(curCmLo, curCmHi, cb);
            curShift -= 2;
            if (curShift == 0) {
                uint loff = treeBase + leafWordBase + (curNodeIdx << 2u);
                curLmLo = treeWords[loff];
                curLmHi = treeWords[loff + 1u];
                curFV = treeWords[loff + 2u];
            } else {
                uint noff = treeBase + 8u + (curNodeIdx << 3u);
                curCmLo = treeWords[noff];
                curCmHi = treeWords[noff + 1u];
                curLmLo = treeWords[noff + 2u];
                curLmHi = treeWords[noff + 3u];
                curFC = treeWords[noff + 4u];
                curFV = treeWords[noff + 5u];
            }
            continue;
        }

        stepCount++;
        int blockSize = 1 << curShift;
        int alignMask = ~(blockSize - 1);
        int bx = cx & alignMask, by = cy & alignMask, bz = cz & alignMask;

        if (testBit64(curLmLo, curLmHi, cb)) {
            uint valIdx = curFV + popCountPrefix64(curLmLo, curLmHi, cb);
            writeHit(rayIdx, t, treeWords[treeBase + valWordBase + valIdx],
                (cx ^ flipX) & alignMask, (cy ^ flipY) & alignMask, (cz ^ flipZ) & alignMask,
                curShift, hitAxis, flipX, flipY, flipZ, uint(stepCount));
            return;
        }

        int nextX = bx + blockSize, nextY = by + blockSize, nextZ = bz + blockSize;
        float tx = (float(nextX) - ox) * invX;
        float ty = (float(nextY) - oy) * invY;
        float tz = (float(nextZ) - oz) * invZ;
        float tNextC = min(tx, min(ty, tz));
        if (tNextC >= tExit) { writeMiss(rayIdx); return; }
        t = max(t, tNextC);

        int oldX = cx, oldY = cy, oldZ = cz;
        if (tz <= tNextC) { cz = nextZ; hitAxis = 3; }
        else if (dz > 0.0) cz = reconcilePos(bz, nextZ - 1, oz, dz, invZ, t);
        if (ty <= tNextC) { cy = nextY; hitAxis = 2; }
        else if (dy > 0.0) cy = reconcilePos(by, nextY - 1, oy, dy, invY, t);
        if (tx <= tNextC) { cx = nextX; hitAxis = 1; }
        else if (dx > 0.0) cx = reconcilePos(bx, nextX - 1, ox, dx, invX, t);

        if (uint(cx | cy | cz) >= uSide) { writeMiss(rayIdx); return; }

        uint cDiff = uint((oldX ^ cx) | (oldY ^ cy) | (oldZ ^ cz));
        if ((cDiff >> uint(curShift + 2)) != 0u) {
            int ascend = (findMSB(cDiff) - curShift) >> 1;
            depth -= ascend;
            curShift += ascend << 1;
            curNodeIdx = stackNodes[depth];
            uint noff = treeBase + 8u + (curNodeIdx << 3u);
            curCmLo = treeWords[noff];
            curCmHi = treeWords[noff + 1u];
            curLmLo = treeWords[noff + 2u];
            curLmHi = treeWords[noff + 3u];
            curFC = treeWords[noff + 4u];
            curFV = treeWords[noff + 5u];
        }
    }

    writeMiss(rayIdx);
}
""";
}
