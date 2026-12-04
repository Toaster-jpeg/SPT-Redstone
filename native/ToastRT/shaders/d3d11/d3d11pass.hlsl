// d3d11pass.hlsl - shader model 5 (DXBC) kernels of the D3D11 pass (native/D3D11Pass.cpp), run on Unity's own D3D11 device
// inside a plug-in render event. The work is deliberately trivial so a test can check every
// pixel exactly; camera.hlsl / fixup.hlsl replace the operation, the executor (state guard, views, timing, kill switch) stays.
// Built by build/build.sh with vkd3d-compiler: one blob per "// @d3d11 PROFILE ENTRY" line.
//
// Operation (mode = gMode.x):
//   0 "camera" stand-in : dst.rgb = saturate(src.rgb * k), dst.a = 1   (HDR ARGBHalf in -> ARGB32 out, Prism's slot)
//   1 "fix-up" stand-in : dst.rgb = src.rgb,             dst.a = src.a * k   (GB1 copy in -> fixed GB1 out, E1)
// k = gKnobs.x. Pixels outside gRect (x, y, w, h in texels) are never written.
//
// @d3d11 cs_5_0 CSMain
// @d3d11 vs_5_0 VSMain
// @d3d11 ps_5_0 PSMain

cbuffer PassCB : register(b0)
{
    int4   gRect;    // x, y, width, height of the processed region (texels)
    float4 gKnobs;   // x = k
    uint4  gMode;    // x = operation
};

Texture2D<float4> gSrc : register(t0);
RWTexture2D<unorm float4> gDst : register(u0);

float4 Op(float4 c)
{
    if (gMode.x == 0u) return float4(saturate(c.rgb * gKnobs.x), 1.0);
    return float4(c.rgb, c.a * gKnobs.x);
}

[numthreads(8, 8, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)gRect.z || id.y >= (uint)gRect.w) return;
    int2 p = gRect.xy + int2(id.xy);
    gDst[p] = Op(gSrc.Load(int3(p, 0)));
}

// One full-screen triangle (no vertex buffer, no input layout); the viewport is gRect, so it covers exactly the region.
float4 VSMain(uint vid : SV_VertexID) : SV_Position
{
    float2 uv = float2((vid << 1) & 2, vid & 2);
    return float4(uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
}

float4 PSMain(float4 pos : SV_Position) : SV_Target0
{
    return Op(gSrc.Load(int3(int2(pos.xy), 0)));
}
