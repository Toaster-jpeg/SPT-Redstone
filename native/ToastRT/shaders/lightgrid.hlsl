// lightgrid.hlsl - builds the world-space light grid (Lights.hlsli "light grid") from this frame's light rows.
// @entry CSLightGrid
// Dispatch: RT_LG_CELLS groups of 32 threads, one group (one wave) per cell, in list B before the trace kernels, only on
// frames that dispatch a many-lights kernel (> 8 lights). Per cell:
//   1. the bound of every light over the cell (RtLgBound), 32 lights per step; the RT_LG_ENTRIES largest are kept
//      (lanes 0..15, merged with each new step by rank);
//   2. visibility: a kept light that was in this slot's table at the previous build (same world cell = same tag, same
//      light = same RtLgKey of its previous row) carries its estimate, updated with the ray outcomes counted since;
//      others start at RT_LG_VPRIOR;
//   3. the cumulative distribution over bound x max(v, RT_LG_VFLOOR), quantised to 16 bits with every entry at least one
//      step wide (so p > 0 exactly where the table has a light), the tail share eps, the 256-bit membership mask, and the
//      record shift that keeps the counted outcomes near 1000 per cell and frame;
//   4. the reach set: every row with a bound > 0 (for culling by other passes; the tail branch also rejects rows outside it);
//   5. an empty cell writes only its tag and header (readers never look past an empty header).
// Word 0 of the buffer = gSize.w: the trace kernels use the grid only when it was built for their frame.
#include "Bindings.hlsli"
#include "Rays.hlsli"
#include "Lights.hlsli"

groupshared uint2 gsTop[RT_LG_ENTRIES];   // (light row, asuint(bound)) by rank

[RootSignature(RT_ROOTSIG)]
[numthreads(32, 1, 1)]
void CSLightGrid(uint3 gid : SV_GroupID, uint lane : SV_GroupIndex)
{
    const uint cellIdx = gid.x;
    if (cellIdx >= RT_LG_CELLS) return;                                // whole group
    const uint level = cellIdx / RT_LG_PER_LEVEL, r = cellIdx % RT_LG_PER_LEVEL;
    const int3 w = int3(int(r % RT_LG_DIM), int((r / RT_LG_DIM) % RT_LG_DIM), int(r / (RT_LG_DIM * RT_LG_DIM)));
    const float s = RtLgCellSize(level);
    const int3 lo = RtLgCell(gCameraPos.xyz, level) - RT_LG_HALF;
    const int3 c = lo + int3(uint3(w - lo) & (RT_LG_DIM - 1u));                       // the world cell this slot holds now
    const float pad = 0.01 + 0.001 * s;
    const float3 bmin = float3(c) * s - pad, bmax = float3(c + 1) * s + pad;
    const uint cell = RT_LG_HEADER + cellIdx * RT_LG_STRIDE;
    const uint tag = RtLgTag(c);
    if (cellIdx == 0u && lane == 0u) RtLightGrid.Store(0u, gSize.w);

    // ---- the previous table of this slot (same world cell only)
    const uint oldTag = RtLightGrid.Load(cell + RT_LGW_TAG * 4u);
    const uint oldHdr = RtLightGrid.Load(cell + RT_LGW_HDR * 4u);
    const bool oldValid = oldTag == tag;
    const uint oldCnt = oldValid ? min(oldHdr & 0x1Fu, RT_LG_ENTRIES) : 0u;
    uint oldWord = 0u, oldStat = 0u, oldKey = 0u;
    if (oldCnt > 0u)
    {
        const uint oldBase = RtLightGrid.Load(cell + RT_LGW_BASE * 4u);
        if (lane < oldCnt)
        {
            oldWord = RtLightGrid.Load(cell + (RT_LGW_ENTRY + lane) * 4u);
            oldStat = RtLightGrid.Load(cell + (RT_LGW_STAT + lane) * 4u);
            oldKey  = RtLgKey(Lights[min(oldBase, 3u * RT_MAX_LIGHTS) + (oldWord & 0xFFu)]);   // previous rows (ring of 4)
        }
    }

    // ---- 1. the RT_LG_ENTRIES largest bounds
    const uint n = min(gLights.x, RT_MAX_LIGHTS), base = gLights.z;
    uint  keepJ = 0u;
    float keepB = 0.0;                                                 // lanes 0..15: the table so far (0 = empty)
    float total = 0.0;
    uint  nReach = 0u, reachWord = 0u;                                 // lanes 0..7: word `lane` of the reach set
    for (uint j0 = 0u; j0 < n; j0 += 32u)
    {
        const uint j = j0 + lane;
        const float b = j < n ? RtLgBound(Lights[base + j], bmin, bmax) : 0.0;
        total  += WaveActiveSum(b);
        nReach += WaveActiveCountBits(b > 0.0);
        const uint ball = WaveActiveBallot(b > 0.0).x;                // lanes 0..31 = rows j0..j0+31
        if (lane == (j0 >> 5)) reachWord = ball;
        if (ball == 0u) continue;
        // rank in (kept U new), larger first; ties: kept before new, then by lane
        uint rankNew = 0u, rankKeep = 0u;
        for (uint i = 0u; i < 32u; ++i)
        {
            const float nb = WaveReadLaneAt(b, i), kb = WaveReadLaneAt(keepB, i);
            rankNew  += (nb > b || (nb == b && i < lane)) ? 1u : 0u;
            rankNew  += kb >= b ? 1u : 0u;
            rankKeep += (kb > keepB || (kb == keepB && i < lane)) ? 1u : 0u;
            rankKeep += nb > keepB ? 1u : 0u;
        }
        GroupMemoryBarrierWithGroupSync();
        if (lane < RT_LG_ENTRIES) gsTop[lane] = uint2(0u, 0u);
        GroupMemoryBarrierWithGroupSync();
        if (b > 0.0 && rankNew < RT_LG_ENTRIES) gsTop[rankNew] = uint2(j, asuint(b));
        if (keepB > 0.0 && rankKeep < RT_LG_ENTRIES) gsTop[rankKeep] = uint2(keepJ, asuint(keepB));
        GroupMemoryBarrierWithGroupSync();
        if (lane < RT_LG_ENTRIES) { keepJ = gsTop[lane].x; keepB = asfloat(gsTop[lane].y); }
    }
    const bool has = lane < RT_LG_ENTRIES && keepB > 0.0;
    const uint cnt = WaveActiveCountBits(has);                         // the kept lights are in lanes 0..cnt-1

    // ---- 2. visibility estimates
    const uint key = has ? RtLgKey(Lights[base + keepJ]) : 0u;
    bool  found = false;
    float vOld = 0.0;
    uint  stat = 0u;
    for (uint i = 0u; i < RT_LG_ENTRIES; ++i)
    {
        const uint ok = WaveReadLaneAt(oldKey, i), ow = WaveReadLaneAt(oldWord, i), os = WaveReadLaneAt(oldStat, i);
        if (has && !found && i < oldCnt && ok == key) { found = true; vOld = float((ow >> 8) & 0xFFu) * (1.0 / 255.0); stat = os; }
    }
    float v = RT_LG_VPRIOR;
    if (found)
    {
        const float tot = float(stat & 0xFFFFu), vis = min(float(stat >> 16), tot);
        v = tot > 0.0 ? lerp(vOld, vis / tot, min(tot / (tot + 4.0), 0.75)) : vOld;
    }
    const uint v8 = has ? (uint)round(saturate(v) * 255.0) : 0u;

    // ---- 3. distribution, tail, mask, record shift
    const float wgt = has ? keepB * max(float(v8) * (1.0 / 255.0), RT_LG_VFLOOR) : 0.0;
    const float W = WaveActiveSum(wgt);
    const float cum = WavePrefixSum(wgt) + wgt;
    const float cf = lane + 1u == cnt ? 1.0 : saturate(cum / max(W, 1.0e-30));
    const uint q = has ? min((uint)floor(cf * float(65535u - cnt)) + lane + 1u, 65535u) : 65535u;
    const float tableB = WaveActiveSum(has ? keepB : 0.0);
    const uint eps16 = nReach > cnt ? (uint)round(clamp((total - tableB) / max(total, 1.0e-30), 0.03, 1.0) * 65535.0) : 0u;
    const uint recorded = WaveActiveSum(lane < oldCnt ? (oldStat & 0xFFFFu) : 0u);
    uint shift = 4u;                                                   // a new cell: count 1 in 16 until its rate is known
    if (oldValid)
    {
        const float rays = float(recorded) * exp2(float((oldHdr >> 5) & 0xFu));
        shift = rays > 1024.0 ? min((uint)ceil(log2(rays * (1.0 / 1024.0))), 15u) : 0u;
    }
    if (lane == 0u)
    {
        RtLightGrid.Store(cell + RT_LGW_TAG * 4u, tag);
        RtLightGrid.Store(cell + RT_LGW_HDR * 4u, cnt | (shift << 5) | (eps16 << 16));
        RtLightGrid.Store(cell + RT_LGW_BASE * 4u, base);
    }
    if (cnt == 0u) return;                                             // empty: readers stop at the header
    if (lane < RT_MAX_LIGHTS / 32u) RtLightGrid.Store(cell + (RT_LGW_REACH + lane) * 4u, reachWord);
    if (lane < RT_LG_ENTRIES)
    {
        RtLightGrid.Store(cell + (RT_LGW_ENTRY + lane) * 4u, has ? (keepJ | (v8 << 8) | (q << 16)) : (65535u << 16));
        RtLightGrid.Store(cell + (RT_LGW_STAT + lane) * 4u, 0u);
    }
    uint mk = 0u;
    for (uint e = 0u; e < RT_LG_ENTRIES; ++e)
    {
        const uint je = WaveReadLaneAt(keepJ, e);
        if (e < cnt && (je >> 5) == lane) mk |= 1u << (je & 31u);
    }
    if (lane < RT_MAX_LIGHTS / 32u) RtLightGrid.Store(cell + (RT_LGW_MASK + lane) * 4u, mk);
}
