// dn_scale.hlsl - downsampling for running the FSR Ray Regeneration GI / AO / reflection context at a reduced resolution
// (lower denoiser cost).
// CSDnDown (list B, after the traces, before the GI denoise; frame-capture replay: before the replayed denoise): the
// full-resolution RR guides and noisy inputs -> the low-resolution set RR denoises. Low-res pixel q takes the guides of ONE
// full-res pixel, RtDnSrcOf(q) = floor((q + 0.5) * full / lo) - the same pixel DnScale.hlsli's upsample reads its depth /
// normal guide from, so the composite compares like with like. Noisy signals: that pixel (mode 0), or the depth-matched
// mean of the low-res pixel's footprint (mode bit 1: more of the traced rays reach RR; 1.5.3: the default, native DnScale.cpp;
// its hit distance is the mean of the hits only, no longer a mean with the 65504 miss marker).
// Checkerboard GI (flags bit 2): the GI / AO noisy inputs are RR's half-width packed layout (traceW = gDn.w) and only the
// pixels with ((x ^ y) & 1) == origin (bit 3) were traced this frame. The low-res GI / AO then come from a traced pixel:
// s itself when traced, else the 4-neighbour of s on the same surface (2 % of depth), preferring one the neighbouring
// low-res pixel does not already take (no duplicate sample). So RR's low-res input is complete and the context runs
// without the checkerboard flag (e.g. at 0.75 scale, 0.75^2 = 56 % of the pixels come from the 50 % that were traced).
// Reflections are never checkerboarded. Guides always come from s (the upsample's guide pixel).
// 1.5.3 (RAINSTAB): the reflections always take the depth-matched mean of the low-res pixel's footprint (DnReflMean), not the
// one pixel s: at 0.75 scale a point sample kept 56 % of the traced reflection rays and its 4:3 pick pattern is fixed on the
// screen, so the high-frequency wet-ground reflection (ripple normals, glints) reached RR aliased, a different alias on every
// camera move; RR then rejected / re-converged its specular history after each move (seen in 1.5.3 testing, Medium = 0.75).
// Hit distance (a) = the mean of the footprint pixels whose rays hit (RT_FP16_MAX = all missed, as trace_refl writes it), never a
// mean of hits and the 65504 miss marker. Pixels without our reflection (rgb 0, a 65504: rough, beyond the cut-off) are left out,
// so a reflecting pixel's value is not pulled toward 0 at the cut-off edge. Sky / no same-surface pixel: s alone (as before).
// Own root signature (space 3), no frame constants: gDn = (W | H << 16, Wl | Hl << 16, flags, traceW).
//   flags bit 0: reflections present (t7 / u7), bit 1: footprint mean of the noisy signals, bit 2: checkerboard GI / AO,
//   bit 3: checkerboard origin.
// @entry CSDnDown
#define RT_ROOTSIG_DN "RootConstants(num32BitConstants=4, b0, space=3), " \
                      "DescriptorTable(SRV(t0, numDescriptors=8, space=3), UAV(u0, numDescriptors=8, space=3))"

cbuffer DnC : register(b0, space3) { uint4 gDn; };
Texture2D<float>  SLinDepth : register(t0, space3);   // full res guides (prepare.hlsl encodings)
Texture2D<float4> SMotion   : register(t1, space3);
Texture2D<float4> SNormals  : register(t2, space3);
Texture2D<float4> SDiffAlb  : register(t3, space3);
Texture2D<float4> SSpecAlb  : register(t4, space3);
Texture2D<float4> SGi       : register(t5, space3);   // traceW x H (checkerboard: packed half width)
Texture2D<float>  SAo       : register(t6, space3);   // traceW x H
Texture2D<float4> SRefl     : register(t7, space3);   // null without reflections
RWTexture2D<float>        DLinDepth : register(u0, space3);
RWTexture2D<float4>       DMotion   : register(u1, space3);
RWTexture2D<unorm float4> DNormals  : register(u2, space3);
RWTexture2D<unorm float4> DDiffAlb  : register(u3, space3);
RWTexture2D<unorm float4> DSpecAlb  : register(u4, space3);
RWTexture2D<float4>       DGi       : register(u5, space3);
RWTexture2D<unorm float>  DAo       : register(u6, space3);
RWTexture2D<float4>       DRefl     : register(u7, space3);

#define RT_DN_SKY_Z (-1.0e6)   // prepare writes -1e7 on sky (RT_SKY_LINEAR_DEPTH); anything below this is sky

uint2 DnFull() { return uint2(gDn.x & 0xFFFFu, gDn.x >> 16); }
uint2 DnLo()   { return uint2(gDn.y & 0xFFFFu, gDn.y >> 16); }
// Integer form, bit-identical to RtDnSrcOf in DnScale.hlsli.
uint2 DnSrcOf(uint2 q, uint2 lo, uint2 full) { return min((2u * q + 1u) * full / (2u * lo), full - 1u); }
// Checkerboard GI / AO input (Bindings.hlsli RtIsTraced / RtPackedOf with origin = flags bit 3).
bool  DnCb()            { return (gDn.z & 4u) != 0u; }
bool  DnTraced(uint2 p) { return !DnCb() || (((p.x ^ p.y) & 1u) == ((gDn.z >> 3) & 1u)); }
uint2 DnPk(uint2 p)     { return DnCb() ? uint2(p.x >> 1, p.y) : p; }
float DnSurf(float zp, float z) { return abs(zp - z) / (0.02 * abs(z) + 0.01); }   // <= 1: same surface

// 1.5.3: the reflection noisy input for low-res pixel q (see the header): footprint mean of the same-surface pixels with a
// reflection; rgb mean over them, a = mean hit distance over those whose a is a hit (< 65000), else 65504.
float4 DnReflMean(uint2 q, uint2 s, uint2 lo, uint2 full, float z)
{
    const float4 c = SRefl[s];
    if (z <= RT_DN_SKY_Z) return c;
    const uint2 a = q * full / lo, b = min(max((q + 1u) * full / lo, a + 1u), full);
    float3 sr = 0.0; float st = 0.0, n = 0.0, nh = 0.0;
    for (uint y = a.y; y < b.y; ++y)
        for (uint x = a.x; x < b.x; ++x)
        {
            const uint2 p = uint2(x, y);
            if (DnSurf(SLinDepth[p], z) > 1.0) continue;
            const float4 r = SRefl[p];
            const bool hit = r.a < 65000.0;
            if (!hit && all(r.rgb == 0.0)) continue;                    // no reflection traced at p
            sr += r.rgb; n += 1.0;
            if (hit) { st += r.a; nh += 1.0; }
        }
    if (n <= 0.0) return c;
    return float4(sr / n, nh > 0.0 ? st / nh : 65504.0);
}

// The traced full-res pixel whose GI / AO low-res pixel q takes (s = its guide pixel, z = its linear depth).
uint2 DnTracedSrc(uint2 q, uint2 s, uint2 lo, uint2 full, float z)
{
    if (DnTraced(s)) return s;   // also every pixel without checkerboard
    // s not traced -> all four neighbours were. Order rotates with q (no fixed one-pixel shift of the whole image).
    const int2 dirs[4] = { int2(-1, 0), int2(1, 0), int2(0, -1), int2(0, 1) };
    const uint r = (q.x + 2u * q.y) & 3u;
    float best = 1.0e30; uint2 bp = uint2(s.x > 0u ? s.x - 1u : s.x + 1u, s.y);
    [unroll] for (uint k = 0u; k < 4u; ++k)
    {
        const int2 d  = dirs[(k + r) & 3u];
        const int2 pi = int2(s) + d;
        if (any(pi < 0) || any(pi >= int2(full))) continue;
        const uint2 p = uint2(pi);
        const float ds = DnSurf(SLinDepth[p], z);
        float sc = ds <= 1.0 ? 0.0 : 4.0 + min(ds, 1.0e6);             // same surface first, else the nearest in depth
        const int2 qn = int2(q) + d;                                      // the low-res neighbour on that side takes p itself?
        if (all(qn >= 0) && all(qn < int2(lo)) && all(DnSrcOf(uint2(qn), lo, full) == p)) sc += 1.0;
        sc += 0.01 * float(k);
        if (sc < best) { best = sc; bp = p; }
    }
    return bp;
}

[RootSignature(RT_ROOTSIG_DN)]
[numthreads(8, 8, 1)]
void CSDnDown(uint3 id : SV_DispatchThreadID)
{
    const uint2 q = id.xy, lo = DnLo(), full = DnFull();
    if (any(q >= lo)) return;
    const uint2 s = DnSrcOf(q, lo, full);
    const float z = SLinDepth[s];
    DLinDepth[q] = z;
    DMotion[q]   = SMotion[s];
    DNormals[q]  = SNormals[s];
    DDiffAlb[q]  = SDiffAlb[s];
    DSpecAlb[q]  = SSpecAlb[s];
    const bool refl = (gDn.z & 1u) != 0u;
    const uint2 t = DnPk(DnTracedSrc(q, s, lo, full, z));                   // = s without checkerboard
    float4 gi = SGi[t]; float ao = SAo[t];
    float4 rf = float4(0.0, 0.0, 0.0, 65504.0);
    if (refl) rf = DnReflMean(q, s, lo, full, z);                          // 1.5.3: footprint mean (header)
    if ((gDn.z & 2u) != 0u && z > RT_DN_SKY_Z)
    {
        // footprint [floor(q * full / lo), floor((q + 1) * full / lo)) per axis, pixels on the same surface as s (2 % of depth)
        // checkerboard: GI / AO from the traced pixels of the footprint only (none: the single traced sample above)
        const uint2 a = q * full / lo, b = min(max((q + 1u) * full / lo, a + 1u), full);
        float3 sg = 0.0; float sa = 0.0, st = 0.0, n = 0.0, nh = 0.0;
        for (uint y = a.y; y < b.y; ++y)
            for (uint x = a.x; x < b.x; ++x)
            {
                const uint2 p = uint2(x, y);
                const float zp = SLinDepth[p];
                if (abs(zp - z) > 0.02 * abs(z) + 0.01) continue;
                if (!DnTraced(p)) continue;
                const float4 g = SGi[DnPk(p)];
                sg += g.rgb; sa += SAo[DnPk(p)]; n += 1.0;
                if (g.a < 65000.0) { st += g.a; nh += 1.0; }          // 1.5.3: hit distance = mean of the hits (65504 = all missed)
            }
        if (n > 0.0) { gi = float4(sg / n, nh > 0.0 ? st / nh : 65504.0); ao = sa / n; }
    }
    DGi[q] = gi;
    DAo[q] = ao;
    if (refl) DRefl[q] = rf;
}
