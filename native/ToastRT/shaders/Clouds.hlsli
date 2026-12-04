// Clouds.hlsli - the sun's cloud cookie at a world position (1.4, feature "cloud-shadows").
// Include after Bindings.hlsli.
//
// The game's sun carries a cookie (CloudController "Cloud Shadows": R8, repeat, cookieSize 500 m, 128..512 px).
// Unity's deferred directional light applies it as (Unity 2022.3 built-in shader source, UnityDeferredLibrary.cginc,
// DIRECTIONAL_COOKIE):
//     float4 uvCookie = mul(unity_WorldToLight, float4(wpos, 1));
//     atten *= tex2Dbias(_LightTexture0, float4(uvCookie.xy, 0, -8)).w;
// i.e. the cookie is sampled at the first two rows of the light's world-to-light matrix (which already holds 1 / cookieSize),
// with the texture's own wrap mode (repeat) and bilinear filtering; the -8 bias = the top mip.
// The game's "Cloud Shadows" RT is single-channel (R); t25 holds that channel (C# copies it in), read here as .r.
//
// Our constants (C# RtClouds / RtFrameExt fill them from the same matrix; native copies them to cb 944..991):
//     uv = float2(dot(gCloudU.xyz, wpos), dot(gCloudV.xyz, wpos)) * gCloud.y + gCloud.zw
//   so with unity_WorldToLight rows r0 / r1: gCloudU = r0.xyz, gCloudV = r1.xyz, gCloud.y = 1, gCloud.zw = (r0.w, r1.w);
//   or unit rows + gCloud.y = 1 / cookieSize + offsets in uv units. Both give the same uv.
//   gCloud.x = strength 0..1 (0 = off): the factor is lerp(1, cookie, strength).
// t25 CloudCookie (RT_SHARED_CLOUD, R8_UNORM N x N) is sampled with s2 LinearWrap at mip 0. Native clears the RT_EXT_CLOUD_*
// bits whenever the texture is missing or the strength is 0, so a null t25 never darkens anything.
//
// Where it applies: the sun term at ray hits (HitShade.hlsli, trace_gi.hlsl; RT_EXT_CLOUD_SUN_AT_HIT) and the sun-shaft march
// (SunShafts.hlsli; RT_EXT_CLOUD_SHAFTS). NOT on our screen sun mask: Unity's deferred sun already multiplies the cookie there.
#ifndef TOASTRT_CLOUDS_HLSLI
#define TOASTRT_CLOUDS_HLSLI

float2 RtCloudUv(float3 wpos)
{
    return float2(dot(gCloudU.xyz, wpos), dot(gCloudV.xyz, wpos)) * gCloud.y + gCloud.zw;
}
// The raw cookie value (1 = lit, 0 = fully clouded) at a world position.
float RtCloudCookie(float3 wpos)
{
    return CloudCookie.SampleLevel(LinearWrap, RtCloudUv(wpos), 0.0);
}
// The factor on a sun term: 1 unless the bit is set (then lerp(1, cookie, strength)).
float RtCloud(float3 wpos, uint bit)
{
    if (!RtExt(bit)) return 1.0;
    return lerp(1.0, saturate(RtCloudCookie(wpos)), saturate(gCloud.x));
}

#endif // TOASTRT_CLOUDS_HLSLI
