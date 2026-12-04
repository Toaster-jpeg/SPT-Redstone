// Fixup.h - the G-buffer fix-up body that the D3D11 pass executor (D3D11Pass.cpp) runs for pass
// RT_D3D11P_PASS_FIXUP with op RT_D3D11P_OP_FIXUP. Render thread only (inside the executor's saved state and SEH guard).
#pragma once
#include "RtInternal.h"

namespace rt {
namespace fixup {

// Records the fix-up of this slot into the context. The executor has saved Unity's state, unbound every output, and made the
// views of its own textures: gb1 = SRV of texSrc (the GBuffer1 copy), out = UAV (compute) or RTV (draw) of texDst; x, y, w, h =
// the checked region (inside both). src / dst = the two textures (for the pass-through copy on a refusal).
// Returns nullptr when the work was recorded; otherwise the reason, after copying src into dst over the region unchanged (so the
// C# copy-back puts the game's own GBuffer1 back). The executor then turns the pass off for the session after restoring.
const char* Run(ID3D11Device* dev, ID3D11DeviceContext1* c, int slot, ID3D11ShaderResourceView* gb1, ID3D11View* out, bool draw,
                int x, int y, int w, int h, ID3D11Resource* src, ID3D11Resource* dst);

// Drops every D3D11 object of the fix-up (the executor's RELEASE event and device change).
void Release();

} // namespace fixup
} // namespace rt
