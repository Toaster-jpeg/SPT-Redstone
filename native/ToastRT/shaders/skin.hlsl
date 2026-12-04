// skin.hlsl - skinned characters (native/Skin.cpp): skins one composition (a character, its weapon, or the player's own view
// model / body) into root-space positions for its bottom-level acceleration structure, and writes its triangle normals into
// the scene's TriNormals rows reserved for its slot. Dispatched in list A before the slot BLAS refits / builds.
//   CSSkin        one thread per composition vertex: Unity's linear blend skinning
//                 p_root = sum_k w_k (M[palette[bone_k]] x bindpose[bone_k] x p_mesh)
//                 (M = root-from-bone matrices of this frame, the strongest gSkA.z weights renormalised; rigid parts: M of their
//                 palette entry 0). A vertex weighted to a dropped bone (palette value 0xFFFF) gets x = NaN: its triangles
//                 are inactive in the BLAS (DXR), as Scene.cpp does for non-finite vertices.
//   CSSkinNormals one thread per composition triangle: the object-space (root-space) face normal, packed exactly as Scene.cpp
//                 PackTriNormal / Bindings.hlsli RtPackSnorm16x2(RtOctEncodeSigned(n)).
// Own root signature (space 4, root descriptors only, no descriptor heap); it does not include Bindings.hlsli.
// @entry CSSkin
// @entry CSSkinNormals
#define RT_ROOTSIG_SKIN "RootConstants(num32BitConstants=8, b0, space=4), " \
                        "SRV(t0, space=4), SRV(t1, space=4), SRV(t2, space=4), UAV(u0, space=4), UAV(u1, space=4)"

cbuffer SkinC : register(b0, space4) { uint4 gSkA; uint4 gSkB; };
// gSkA: x = vertex count, y = part count, z = weights per vertex (1, 2 or 4), w = byte offset of the part records in Static
// gSkB: x = triangle count, y = first TriNormals row of the slot, z = byte offset of the palette in Static, w = matrix count
ByteAddressBuffer   Pool   : register(t0, space4);   // mesh vertex records (32 B, below) and bind poses (48 B), byte addressed
ByteAddressBuffer   Static : register(t1, space4);   // the composition: indices (3 x uint per triangle) | part records | palette
ByteAddressBuffer   Mats   : register(t2, space4);   // this frame's root-from-bone matrices (48 B each: rows 0..2)
RWByteAddressBuffer Pos    : register(u0, space4);   // skinned positions in root space (12 B per vertex)
RWByteAddressBuffer TriN   : register(u1, space4);   // the scene's TriNormals (one uint per triangle)

// Mesh vertex record (Skin.cpp kVtxBytes = 32): float3 position | uint16 x 4 bone indices | unorm16 x 4 weights | 4 bytes 0.
// Part record (Skin.cpp kPartBytes = 32): first composition vertex, vertex count, byte offset of its vertices in Pool, byte
// offset of its bind poses in Pool, first palette entry, palette entries, flags, mesh bone count.
#define SK_PART_RIGID    0x1u   // every vertex follows palette entry 0 of the part
#define SK_PART_BIND     0x2u   // the mesh has bind poses (else identity)
#define SK_DROP          0xFFFFu

float3x4 SkLoadM(ByteAddressBuffer b, uint off)
{
    return float3x4(asfloat(b.Load4(off)), asfloat(b.Load4(off + 16u)), asfloat(b.Load4(off + 32u)));
}
float3 SkAffine(float3x4 m, float3 p) { return mul(m, float4(p, 1.0)); }

[RootSignature(RT_ROOTSIG_SKIN)]
[numthreads(64, 1, 1)]
void CSSkin(uint3 id : SV_DispatchThreadID)
{
    const uint v = id.x;
    if (v >= gSkA.x) return;
    // the part: the last one whose first vertex is <= v (part records are in vertex order)
    uint lo = 0u, hi = gSkA.y;
    [loop] while (hi - lo > 1u)
    {
        const uint mid = (lo + hi) >> 1;
        if (Static.Load(gSkA.w + mid * 32u) <= v) lo = mid; else hi = mid;
    }
    const uint4 pa = Static.Load4(gSkA.w + lo * 32u);
    const uint4 pb = Static.Load4(gSkA.w + lo * 32u + 16u);
    const uint vtxBase = pa.x, meshOff = pa.z, bindOff = pa.w, palFirst = pb.x, palCount = pb.y, flags = pb.z, meshBones = pb.w;
    const uint vo = meshOff + (v - vtxBase) * 32u;
    const float3 p = asfloat(Pool.Load3(vo));
    float3 o = 0.0;
    bool drop = false;
    if ((flags & SK_PART_RIGID) != 0u)
    {
        const uint e = Static.Load(gSkB.z + palFirst * 4u);
        if (e >= gSkB.w) drop = true;
        else o = SkAffine(SkLoadM(Mats, e * 48u), p);
    }
    else
    {
        const uint2 bi = Pool.Load2(vo + 12u);
        const uint2 wi = Pool.Load2(vo + 20u);
        const uint  bone[4] = { bi.x & 0xFFFFu, bi.x >> 16, bi.y & 0xFFFFu, bi.y >> 16 };
        const float w[4] = { float(wi.x & 0xFFFFu), float(wi.x >> 16), float(wi.y & 0xFFFFu), float(wi.y >> 16) };
        const uint n = gSkA.z;
        float sum = 0.0;
        [unroll] for (uint k = 0u; k < 4u; ++k) if (k < n) sum += w[k];
        const float inv = sum > 0.0 ? 1.0 / sum : 0.0;
        [unroll] for (uint j = 0u; j < 4u; ++j)
        {
            if (j >= n || !(w[j] > 0.0)) continue;
            if (bone[j] >= palCount || bone[j] >= meshBones) { drop = true; continue; }
            const uint e = Static.Load(gSkB.z + (palFirst + bone[j]) * 4u);
            if (e >= gSkB.w) { drop = true; continue; }          // also SK_DROP (gSkB.w <= RT_SKIN_MAX_PALETTE < 0xFFFF)
            const float3 q = (flags & SK_PART_BIND) != 0u ? SkAffine(SkLoadM(Pool, bindOff + bone[j] * 48u), p) : p;
            o += (w[j] * inv) * SkAffine(SkLoadM(Mats, e * 48u), q);
        }
    }
    if (drop) o = float3(asfloat(0x7FC00000u), 0.0, 0.0);
    Pos.Store3(v * 12u, asuint(o));
}

// = Scene.cpp PackTriNormal: octahedral (signed), snorm16 x 2 with round(v x 32767), low 16 bits = x
uint SkPackNormal(float3 n)
{
    n /= abs(n.x) + abs(n.y) + abs(n.z);
    float2 e = n.xy;
    if (n.z < 0.0) e = (1.0 - abs(n.yx)) * float2(n.x >= 0.0 ? 1.0 : -1.0, n.y >= 0.0 ? 1.0 : -1.0);
    const int2 q = int2(round(clamp(e, -1.0, 1.0) * 32767.0));
    return (uint(q.x) & 0xFFFFu) | ((uint(q.y) & 0xFFFFu) << 16);
}

[RootSignature(RT_ROOTSIG_SKIN)]
[numthreads(64, 1, 1)]
void CSSkinNormals(uint3 id : SV_DispatchThreadID)
{
    const uint t = id.x;
    if (t >= gSkB.x) return;
    const uint3 i = Static.Load3(t * 12u);
    const float3 a = asfloat(Pos.Load3(i.x * 12u)), b = asfloat(Pos.Load3(i.y * 12u)), c = asfloat(Pos.Load3(i.z * 12u));
    float3 n = cross(b - a, c - a);
    const float l = length(n);
    n = (l > 1.0e-20 && all(isfinite(n))) ? n / l : float3(0.0, 0.0, 1.0);
    TriN.Store((gSkB.y + t) * 4u, SkPackNormal(n));
}
