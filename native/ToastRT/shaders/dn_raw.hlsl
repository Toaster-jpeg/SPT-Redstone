// dn_raw.hlsl - the raw G-buffer inputs of a view whose GI is traced at a reduced resolution (the scope view).
// CSDnRaw (the view's list B, before its GI trace): device depth, GBuffer2 normals and the indoor mask at full resolution ->
// the low-resolution copies the GI trace reads through the view's low-resolution descriptor table (as InDepth, InGBuffer2,
// InIndoor). Low-res pixel q takes full-res pixel RtDnSrcOf(q) = floor((q + 0.5) * full / lo), the same pixel CSDnDown takes
// the guides from and the composite's upsample compares against.
// CSDepthMask (the view's list A, first): device depth on the near plane (>= 0.99999, reversed Z) is where the game's optic
// culling mask covers the pixels outside the lens circle; the view's shared depth copy gets 0 (sky) there, in place, so every
// later kernel of the view (prepare, sun trace, GI, sun apply, composite) treats those pixels as sky: no rays, colour kept.
// Same root signature as dn_scale.hlsl: gDn = (W | H << 16, Wl | Hl << 16, 0, 0).
// @entry CSDnRaw
// @entry CSDepthMask
#define RT_ROOTSIG_DN "RootConstants(num32BitConstants=4, b0, space=3), " \
                      "DescriptorTable(SRV(t0, numDescriptors=8, space=3), UAV(u0, numDescriptors=8, space=3))"

cbuffer DnC : register(b0, space3) { uint4 gDn; };
Texture2D<float>  RDepth  : register(t0, space3);   // shared Depth (R32_FLOAT device depth, reversed Z)
Texture2D<float4> RGb2    : register(t1, space3);   // shared GBuffer2 (world normal * 0.5 + 0.5)
Texture2D<float4> RIndoor : register(t2, space3);   // shared Indoor (a = indoor factor)
RWTexture2D<float>        ODepth  : register(u0, space3);
RWTexture2D<unorm float4> OGb2    : register(u1, space3);
RWTexture2D<float4>       OIndoor : register(u2, space3);
RWTexture2D<float>        MDepth  : register(u3, space3);   // CSDepthMask: the view's shared depth (W x H), in place

#define RT_NEAR_PLANE_DEPTH 0.99999

[RootSignature(RT_ROOTSIG_DN)]
[numthreads(8, 8, 1)]
void CSDnRaw(uint3 id : SV_DispatchThreadID)
{
    const uint2 full = uint2(gDn.x & 0xFFFFu, gDn.x >> 16), lo = uint2(gDn.y & 0xFFFFu, gDn.y >> 16);
    const uint2 q = id.xy;
    if (any(q >= lo)) return;
    const uint2 s = min((2u * q + 1u) * full / (2u * lo), full - 1u);   // = RtDnSrcOf / DnSrcOf
    ODepth[q]  = RDepth[s];
    OGb2[q]    = RGb2[s];
    OIndoor[q] = RIndoor[s];
}

[RootSignature(RT_ROOTSIG_DN)]
[numthreads(8, 8, 1)]
void CSDepthMask(uint3 id : SV_DispatchThreadID)
{
    const uint2 full = uint2(gDn.x & 0xFFFFu, gDn.x >> 16);
    if (any(id.xy >= full)) return;
    if (MDepth[id.xy] >= RT_NEAR_PLANE_DEPTH) MDepth[id.xy] = 0.0;
}
