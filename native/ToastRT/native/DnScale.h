// DnScale.h - runs FSR Ray Regeneration context A (indirect diffuse + AO + indirect specular) at a reduced resolution to
// lower the denoiser cost. Guides and noisy inputs are point-sampled to Wl x Hl by CSDnDown (shaders/dn_scale.hlsl), RR
// denoises Wl x Hl into the top-left corner of the full-size output textures, the composite upsamples them
// (shaders/DnScale.hlsli, gPass.w = Wl | Hl << 16). Context B (sun) stays at full resolution.
// Scale: RtFrameConstants.dyn.w (set by the host; 0 = full resolution), else rt\debug-rr-scale.txt (first line, e.g. 0.75).
// Off for scales >= 0.99. Works with checkerboarded GI too: CSDnDown takes each low-res pixel's GI / AO from a pixel
// traced this frame, so context A gets a complete low-res input and is created without the checkerboard
// flag (Denoiser.cpp: cbA = 0 while the low-res set is active). Render thread only.
#pragma once
#include "RtInternal.h"

namespace rt {

struct DnSources { ID3D12Resource* linDepth; ID3D12Resource* motion; ID3D12Resource* normals; ID3D12Resource* diffAlb;
                   ID3D12Resource* specAlb; ID3D12Resource* gi; ID3D12Resource* ao; ID3D12Resource* refl;
                   // further views only (GI traced at Wl x Hl): the full-res shared Depth, GBuffer2 and Indoor
                   ID3D12Resource* rawDepth = nullptr; ID3D12Resource* rawGb2 = nullptr; ID3D12Resource* rawIndoor = nullptr; };

float DnScaleWanted(const RtFrameParams* p);             // the scale asked for (1 = full); null = the file only (PREWARM)
// The low-res size for a frame of w x h with (ctx) flags and scale s; false = full resolution.
bool  DnScaleLoFor(uint32_t w, uint32_t h, uint32_t ctx, float s, uint32_t& wl, uint32_t& hl);
// Live frames keep one low-res set per view (RT_VIEW_*; view 0 = the main camera); the replay has its own.
bool  DnScaleChanged(uint32_t w, uint32_t h, uint32_t ctx, float s, int view = RT_VIEW_MAIN);   // differs from what DnScaleEnsure built
// FrameEnsureSize (GPU idle): (re)create the view's low-res set + descriptors for these full-res sources; release when off.
bool  DnScaleEnsure(uint32_t w, uint32_t h, uint32_t ctx, float s, const DnSources& src, int view = RT_VIEW_MAIN);
bool  DnScaleActive(uint32_t& wl, uint32_t& hl, int view = RT_VIEW_MAIN);   // the low-res set exists (context A is created at Wl x Hl)
uint32_t DnScalePassW(int view = RT_VIEW_MAIN);           // gPass.w for the composite kernels (0 = full)
// List B, before RR_GI: sources in NON_PIXEL_SHADER_RESOURCE; leaves the low-res set in NON_PIXEL_SHADER_RESOURCE.
// Changes the descriptor heap and root signature: the caller re-binds its own.
// cbOrigin: -1 = full-width GI / AO noisy inputs; 0 / 1 = checkerboard packed inputs with this origin (gMode.z).
void  DnScaleRecord(ID3D12GraphicsCommandList* cl, bool refl, int cbOrigin, int view = RT_VIEW_MAIN);
void  DnScaleIo(DenoiserIo& io, int view = RT_VIEW_MAIN); // guides + noisy inputs -> the low-res set (outputs unchanged)
// Further views (scope): their GI is traced at Wl x Hl. CSDnRaw writes the trace's raw inputs (device depth with the near
// plane as sky, GBuffer2, indoor) at Wl x Hl; record it after DnScaleRecord (sources in NON_PIXEL_SHADER_RESOURCE). The set
// of such a view has no noisy low-res copies: DnScaleIo replaces only the guides.
bool  DnScaleRawReady(int view);
void  DnScaleRawTex(int view, ID3D12Resource*& depth, ID3D12Resource*& gb2, ID3D12Resource*& indoor);
void  DnScaleRawRecord(ID3D12GraphicsCommandList* cl, int view);
// CSDepthMask of a further view: its shared depth (UAV-capable, COMMON between lists) gets sky (0) where it is on the near
// plane (the optic culling mask outside the lens). Bind after the view's resources are (re)created (GPU idle); record first in
// its list A, before anything reads the depth. Returns / does nothing without the kernel.
bool  DnScaleDepthMaskBind(int view, ID3D12Resource* depth, uint32_t w, uint32_t h);
void  DnScaleDepthMaskRecord(ID3D12GraphicsCommandList* cl, int view);
int64_t DnScaleBytes();
void  DnScaleRelease(int view = RT_VIEW_MAIN);
void  DnScaleShutdown();                                  // SHUTDOWN (FramePipelinesRelease): every set + PSO, root signature, heap

// Replay (Capture.cpp): own low-res set + descriptor set 1 for the replay's full-res textures (w x h).
bool  DnScaleReplayEnsure(uint32_t w, uint32_t h, float s, const DnSources& src, uint32_t& wl, uint32_t& hl);
void  DnScaleReplayRecord(ID3D12GraphicsCommandList* cl, bool refl, int cbOrigin);
void  DnScaleReplayIo(DenoiserIo& io);
void  DnScaleReplayRelease();

// Frame.cpp: the compiled kernel blob by exact name (null when absent).
const void* FrameShaderBlob(const char* name, size_t* size);

} // namespace rt
