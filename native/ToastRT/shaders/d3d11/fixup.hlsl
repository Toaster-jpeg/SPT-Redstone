// fixup.hlsl - 1.5: the G-buffer fix-up, shader model 5 (DXBC via
// vkd3d, build/build.sh step), run by native/Fixup.cpp on Unity's D3D11 device in E1 (BeforeLighting), before the
// game's lights. In: a copy of GBuffer1 (F0 rgb, smoothness a; gamma values as the game stores them), GBuffer2 (world normal x 0.5 +
// 0.5), raw device depth. Out: the fixed GBuffer1 (C# copies it back into GBuffer1).
//
// Specular anti-aliasing (gFeat.x & 1): normal-mapped gloss whose normals change from pixel to pixel aliases (the G-buffer keeps one normal per
// pixel; under jitter that normal hops and the highlight sparkles). The screen-space variance of the normals over the pixel's
// neighbours estimates the normal spread inside the footprint (NDF filtering: Kaplanyan, Hill, Patney & Lefohn, HPG 2016;
// Tokuyoshi & Kaplanyan, I3D 2019): per axis the mean squared normal difference to the accepted neighbours, var = sigma^2 (gx + gy)
// with sigma^2 = 1/4. Same-surface guard (silhouettes and creases are never roughened): the geometric normal Ng comes from the
// nearer neighbour per axis; a tap is rejected when it is off that plane (angle > asin(tol)), further than `ratio` x the chosen
// step on its axis (grazing views put far surfaces near the extended plane), or when its shading normal faces away from Ng
// (cos < guard: a crease seen as a 1-pixel strip lies on both planes); the pixel is left alone when its own normal disagrees.
// var = sigma^2 (gx + gy) with sigma^2 = 1/4
// (pixel box filter), kernel roughness^2 = min(2 k var, kappa), alpha'^2 = alpha^2 + that, alpha = (1 - smoothness)^2 (Unity's
// BRDF). Written back as smoothness 1 - sqrt(alpha'). The game's light pass encodes the lobe as sqrt(V D pi) (gamma branch):
// widening a lobe there gains display energy (sqrt(1 + kr^2 / alpha^2)); F0 x max((alpha / alpha')^e, floor) keeps it (measured:
// e = 1 gives energy 0.91, e = 0.75 gives 1.01 on a test scene; the floor keeps a mirror's reflection from vanishing).
// Horizon fade (gFeat.x & 2): F0 x saturate(1 + k dot(R, Ng))^2 on pixels whose normals vary (var > 0: normal-mapped detail; a
// flat surface never fades through an uncertain depth-plane normal), R = the mirror direction of the view about the shading
// normal, Ng = the geometric normal from depth (Jimenez, Wu, Pesce & Jarabo, "Practical Real-Time Strategies for Accurate Indirect
// Occlusion", SIGGRAPH 2016 course: specular occlusion / horizon).
// Pixels the features leave alone are returned unchanged (bit-exact through the UNORM round trip): sky (depth 0), no-specular
// families (GB1 = 0: grass, cut-outs), pixels without a neighbour on each axis, variance under the 10-bit noise floor.
// FixupCS (the default) reads each texel's position and normal once into an 18 x 18 LDS tile per 16 x 16 group; FixupPS (draw
// mode, for targets without random write) loads the neighbours itself. Both run FixCore: the same result to the bit.
// Reserved for later in this pass (bits 4 / 8): dielectric F0 floor, porosity wetting.
//
// @d3d11 cs_5_0 FixupCS
// @d3d11 vs_5_0 FixupVS
// @d3d11 ps_5_0 FixupPS

cbuffer FixupCB : register(b0)
{
    int4   gRect;     // x, y, width, height of the processed region (texels); neighbours outside it are not read
    float4 gC2V[4];   // clip -> view, rows (inverse jittered GPU projection; Unity view space, z < 0 in front)
    float4 gW2V[3];   // world -> view, rows (xyz = rotation)
    float4 gAA;       // x strength k, y kappa, z energy exponent e (<= 0: no energy term), w F0 factor floor
    float4 gHz;       // x horizon fade k, y plane tolerance (sin), z normal-difference noise floor (|dn|^2), w step ratio (<= 0: off)
    float4 gGuard;    // x min cos(shading normal, geometric normal) for the pixel and its taps (<= -1: off), yzw 0
    float4 gSize;     // texture width, height, 1 / width, 1 / height
    uint4  gFeat;     // x RT_FIXUP_* bits
};

Texture2D<float4> gGb1   : register(t0);
Texture2D<float4> gGb2   : register(t1);
Texture2D<float>  gDepth : register(t2);
RWTexture2D<unorm float4> gOut : register(u0);

static const float kSigma2 = 0.25;   // variance of the pixel's box footprint in pixel units^2 (the reference model)

float3 ViewPos(int2 p, float d)
{
    const float2 uv = (float2(p) + 0.5) * gSize.zw;
    const float4 c = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, d, 1.0);   // D3D: row 0 = NDC y +1 (Bindings.hlsli RtPixelToNdc)
    const float4 v = float4(dot(gC2V[0], c), dot(gC2V[1], c), dot(gC2V[2], c), dot(gC2V[3], c));
    return v.xyz / v.w;
}
float3 ToView(float3 n) { return float3(dot(gW2V[0].xyz, n), dot(gW2V[1].xyz, n), dot(gW2V[2].xyz, n)); }
bool Inside(int2 q) { return q.x >= gRect.x && q.y >= gRect.y && q.x < gRect.x + gRect.z && q.y < gRect.y + gRect.w; }

// One texel: usable (inside, not sky, has specular), view position, VIEW-space normal.
bool Texel(int2 q, out float3 P, out float3 N)
{
    // the three loads first and unconditional (one latency, not a chain; D3D11 returns 0 outside the texture)
    const float d = gDepth.Load(int3(q, 0));
    const float4 g1 = gGb1.Load(int3(q, 0));
    const float3 g2 = gGb2.Load(int3(q, 0)).xyz;
    P = ViewPos(q, d);
    N = normalize(ToView(g2 * 2.0 - 1.0));
    return Inside(q) && d > 1.0e-7 && any(g1 != 0.0);
}

// The fix of one pixel from its own texel (ok0, P0, N0) and its four neighbours (+x, -x, +y, -y).
float4 FixCore(float4 g1, bool ok0, float3 P0, float3 N0, float3 P[4], float3 N[4], bool ok[4])
{
    const uint feat = gFeat.x & 3u;
    if (feat == 0u || !ok0) return g1;
    // geometric normal from the nearer side per axis (the smaller depth step: the side on this pixel's own surface)
    float3 tx = 0.0, ty = 0.0;
    if (ok[0] && (!ok[1] || abs(P[0].z - P0.z) <= abs(P[1].z - P0.z))) tx = P[0] - P0; else if (ok[1]) tx = P0 - P[1]; else return g1;
    if (ok[2] && (!ok[3] || abs(P[2].z - P0.z) <= abs(P[3].z - P0.z))) ty = P[2] - P0; else if (ok[3]) ty = P0 - P[3]; else return g1;
    float3 Ng = cross(tx, ty);
    const float ln = length(Ng);
    if (!(ln > 1.0e-20)) return g1;
    Ng /= ln;
    if (dot(Ng, P0) > 0.0) Ng = -Ng;                           // toward the camera (view space: the camera is at 0)
    if (dot(N0, Ng) < gGuard.x) return g1;                     // the depth plane is not this pixel's surface (thin strip, edge)
    const float lx = length(tx), ly = length(ty);

    // normal variance over the same-surface taps (both features need it: the horizon fade acts only where normals vary, so a
    // flat surface never fades through an uncertain depth-plane normal at a crease or at grazing view)
    float var = 0.0;
    {
        float sx = 0.0, cx = 0.0, sy = 0.0, cy = 0.0;
        [unroll] for (int k = 0; k < 4; ++k) {
            if (!ok[k]) continue;
            const float3 e = P[k] - P0;
            const float le = length(e);
            if (abs(dot(e, Ng)) > gHz.y * le) continue;        // off this pixel's plane: a crease or an occluding edge
            if (gHz.w > 0.0 && le > gHz.w * (k < 2 ? lx : ly)) continue;   // a far surface near the extended plane (grazing)
            if (dot(N[k], Ng) < gGuard.x) continue;            // a tap on a surface facing elsewhere (crease)
            const float3 dn = N[k] - N0;
            const float d2 = max(dot(dn, dn) - gHz.z, 0.0);    // 10-bit quantisation of flat normals is not variance
            if (k < 2) { sx += d2; cx += 1.0; } else { sy += d2; cy += 1.0; }
        }
        var = kSigma2 * ((cx > 0.0 ? sx / cx : 0.0) + (cy > 0.0 ? sy / cy : 0.0));
    }
    float fac = 1.0;
    float s = g1.a;
    if ((feat & 1u) != 0u) {
        const float kr2 = min(2.0 * gAA.x * var, gAA.y);
        if (kr2 > 0.0) {
            const float pr = 1.0 - g1.a;
            const float a = pr * pr;
            const float ap = sqrt(min(1.0, a * a + kr2));
            s = saturate(1.0 - sqrt(ap));
            if (gAA.z > 0.0) fac = max(pow(min(1.0, a / max(ap, 1.0e-4)), gAA.z), gAA.w);
        }
    }
    if ((feat & 2u) != 0u && gHz.x > 0.0 && var > 0.0) {
        const float3 V = normalize(-P0);
        const float3 R = reflect(-V, N0);
        const float h = saturate(1.0 + gHz.x * dot(R, Ng));
        fac *= h * h;
    }
    return float4(g1.rgb * fac, s);
}

// ---- compute: 16 x 16 pixels per group, an 18 x 18 tile of positions / normals in LDS ------------------------------------------
#define TILE 16
#define HALO (TILE + 2)
groupshared float4 gsP[HALO * HALO];   // xyz view position, w 1 = usable
groupshared float3 gsN[HALO * HALO];   // view-space normal

[numthreads(TILE, TILE, 1)]
void FixupCS(uint3 gid : SV_GroupID, uint3 tid : SV_GroupThreadID)
{
    const int2 base = gRect.xy + int2(gid.xy) * TILE - 1;   // tile texel (0, 0)
    const uint li = tid.y * TILE + tid.x;
    for (uint t = li; t < HALO * HALO; t += TILE * TILE) {
        const int2 q = base + int2(t % HALO, t / HALO);
        float3 P, N;
        const bool ok = Texel(q, P, N);
        gsP[t] = float4(P, ok ? 1.0 : 0.0);
        gsN[t] = N;
    }
    GroupMemoryBarrierWithGroupSync();
    const int2 l = int2(tid.xy) + 1;
    const int2 p = base + l;
    if (tid.x + gid.x * TILE >= (uint)gRect.z || tid.y + gid.y * TILE >= (uint)gRect.w) return;
    const int c = l.y * HALO + l.x;
    const int nb[4] = { c + 1, c - 1, c + HALO, c - HALO };
    float3 P[4], N[4];
    bool ok[4];
    [unroll] for (int i = 0; i < 4; ++i) { const float4 v = gsP[nb[i]]; P[i] = v.xyz; ok[i] = v.w > 0.5; N[i] = gsN[nb[i]]; }
    const float4 g1 = gGb1.Load(int3(p, 0));
    gOut[p] = FixCore(g1, gsP[c].w > 0.5, gsP[c].xyz, gsN[c], P, N, ok);
}

// ---- draw: one full-screen triangle; the viewport is gRect, so it covers exactly the region ----------------------------------------
float4 FixupVS(uint vid : SV_VertexID) : SV_Position
{
    const float2 uv = float2((vid << 1) & 2, vid & 2);
    return float4(uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
}

float4 FixupPS(float4 pos : SV_Position) : SV_Target0
{
    const int2 p = int2(pos.xy);
    const int2 off[4] = { int2(1, 0), int2(-1, 0), int2(0, 1), int2(0, -1) };
    float3 P[4], N[4], P0, N0;
    bool ok[4];
    [unroll] for (int i = 0; i < 4; ++i) { float3 Pi, Ni; ok[i] = Texel(p + off[i], Pi, Ni); P[i] = Pi; N[i] = Ni; }
    const bool ok0 = Texel(p, P0, N0);
    return FixCore(gGb1.Load(int3(p, 0)), ok0, P0, N0, P, N, ok);
}
