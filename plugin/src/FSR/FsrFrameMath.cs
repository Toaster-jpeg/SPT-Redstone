// Numbers FsrFrame sends to the native FSR path each frame, kept free of Unity calls so test/FsrFrameMathTest.cs can check them
// by reflection on the built DLL (no game, no GPU). Parameters are plain int / float / bool / uint.
//   jitter            the game's TAA offset in pixels, negated (the game's FSR 3 does the same); FsrFrame always passes scale 1 and
//                     no flip (the game's convention); the parameters stay for the offline test
//   motion scale      the game's motion vectors are in UV space with the opposite sign: (-renderWidth, -renderHeight)
//   flags word        RT_FSRF_* bits of ToastRT.h (RtNative.Fsrf*)
//   HDR test          the source format, as the RenderTextureFormat value
//   vertical FOV      from element [1,1] of the projection matrix (TAA jitter does not touch it)
//   frame time        Time.deltaTime, clamped like the game's FSR 3, in milliseconds
//   ring slot         Time.frameCount modulo the native ring depth
//   1.4               context bits of the 1.4 feature words, RtFsrStats.optionalInputs, the scope picture motion (LensMotion,
//                     LensOnScreen, ToViewport; matrices as 16 floats, row-major, so the offline test needs no Unity call)
using System;
using UnityEngine;
using static ToastRT.RtNative;

namespace Redstone.Fsr
{
    internal static class FsrFrameMath
    {
        /// Offset for one axis. Measured on the GPU: do not change this sign without an on/off flicker measurement.
        internal static float Jitter(float unityJitterPx, float scale, bool flip)
        {
            float v = -unityJitterPx * scale;
            return flip ? -v : v;
        }

        /// Motion-vector scale for one axis: UV-space vectors become pixels of the render size, with the game's sign.
        internal static float MotionScale(int renderSizePx) => -(float)renderSizePx;

        /// The flags word of one frame. Depth is always reversed (D3D11 reversed Z) and exposure is always automatic; the motion
        /// vectors never carry the jitter (the game's convention). Debug checking is a native config flag, not a frame bit.
        internal static uint Flags(bool hdr, bool depthInfinite, bool preferFsr4, bool reactive, bool optic, bool reset)
        {
            uint word = FsrfDepthInverted | FsrfAutoExposure;
            if (hdr) word |= FsrfHdr;
            if (depthInfinite) word |= FsrfDepthInfinite;
            if (preferFsr4) word |= FsrfPreferFsr4;
            if (reactive) word |= FsrfReactive;
            if (optic) word |= FsrfOptic;
            if (reset) word |= FsrfReset;
            return word;
        }

        /// True for the floating-point colour formats (the enum values compile to constants: no Unity call at run time).
        internal static bool IsHdr(int renderTextureFormat)
        {
            switch (renderTextureFormat)
            {
                case (int)RenderTextureFormat.ARGBHalf:
                case (int)RenderTextureFormat.ARGBFloat:
                case (int)RenderTextureFormat.RGB111110Float:
                case (int)RenderTextureFormat.DefaultHDR:
                    return true;
                default:
                    return false;
            }
        }

        /// Vertical field of view in radians: P11 = 1 / tan(fov / 2). A degenerate matrix is treated as 90 degrees.
        internal static float VerticalFov(float p11)
        {
            double cot = System.Math.Abs(p11) < 1e-6 ? 1.0 : p11;
            return (float)(2.0 * System.Math.Atan(1.0 / cot));
        }

        /// Frame time in milliseconds; NaN and negative values give 0, long hitches stop at 1 s.
        internal static float FrameTimeMs(float deltaSeconds)
        {
            if (!(deltaSeconds > 0f)) return 0f;
            return (deltaSeconds < 1f ? deltaSeconds : 1f) * 1000f;
        }

        /// Ring slot of a frame: always 0 .. FsrRingSlots - 1, negative frame numbers included.
        internal static int RingSlot(int frame)
        {
            int r = frame % FsrRingSlots;
            return r < 0 ? r + FsrRingSlots : r;
        }

        // ------------------------------------------------------------------ 1.4
        /// The 1.4 context bits FsrFrame adds to every frame and prewarm, each only when the loaded ToastRT.dll names its feature word:
        /// AMD's DYNAMIC_RESOLUTION ("fsr-dynres": one context for every render size up to the prewarmed one) and
        /// DEBUG_VISUALIZATION ("fsr-debug-view": kept from the first use of the debug-view key until the context is released).
        internal static uint ContextBits14(bool dynamicRes, bool debugVis)
        {
            uint word = 0;
            if (dynamicRes) word |= FsrfDynamicRes;
            if (debugVis) word |= FsrfDebugVis;
            return word;
        }

        /// RtFsrStats.optionalInputs (offset 124, 1.4): bit 31 = native asked AMD's GET_RESOURCE_REQUIREMENTS on the live context, the low
        /// bits = AMD's FFX_API_QUERY_RESOURCE_INPUT_* optional set (REACTIVEMASK = 1 << 4). True / false once asked; null while not known
        /// (an older ToastRT.dll leaves the field 0): the caller keeps its own rule then.
        internal const uint OptionalInputsKnown = 0x80000000u, OptionalInputReactive = 1u << 4;
        internal static bool? ReactiveConsumed(uint optionalInputs)
        {
            if ((optionalInputs & OptionalInputsKnown) == 0) return null;
            return (optionalInputs & OptionalInputReactive) != 0;
        }

        /// A world point or direction (w = 0) through a 4x4 matrix given row-major (m[row * 4 + col], Unity's mRC order), to a
        /// viewport point (0..1, y up, as Camera.WorldToViewportPoint). False when it is behind the camera (clip w <= 0).
        internal static bool ToViewport(float[] m, float x, float y, float z, float w, out float u, out float v)
        {
            u = v = 0f;
            if (m == null || m.Length < 16) return false;
            double cx = m[0] * x + m[1] * y + m[2] * z + m[3] * w;
            double cy = m[4] * x + m[5] * y + m[6] * z + m[7] * w;
            double cw = m[12] * x + m[13] * y + m[14] * z + m[15] * w;
            if (!(cw > 1e-9)) return false;
            u = (float)(cx / cw * 0.5 + 0.5);
            v = (float)(cy / cw * 0.5 + 0.5);
            return true;
        }

        /// Scope picture motion (used for frame generation).
        /// The content at the lens centre now is the scope's forward direction f (world). In the previous frame the scope saw f at
        /// u' = P_prev(f) (scope NDC, -1..1; prevScopeViewProj = previous non-jittered projection x view, row-major). The lens maps
        /// the scope picture onto the screen around its centre with half-size s (viewport units per axis), so that content was at
        /// prevCentre + prevHalf * u'. Result in the game's motion-vector texture convention: UV, current - previous, v pointing
        /// down the screen (FsrFrame sends the texture with scale (-W, -H) = FSR's "previous - current, pixels, y down"):
        ///   mv.x = cur.x - prev.x,  mv.y = -(cur.y - prev.y)   (viewport y up -> texture v down).
        /// One value for the whole lens: exact at the centre and for distant content; the edge error is below 1.5 % of the motion
        /// at a scope FOV of 10 degrees or less [I]. False (no motion) when f is behind the previous scope view or an input is bad.
        internal static bool LensMotion(float[] prevScopeViewProj, float fx, float fy, float fz,
                                        float curCentreX, float curCentreY, float prevCentreX, float prevCentreY,
                                        float prevHalfX, float prevHalfY, out float mvx, out float mvy)
        {
            mvx = mvy = 0f;
            if (!ToViewport(prevScopeViewProj, fx, fy, fz, 0f, out float pu, out float pv)) return false;
            float ux = pu * 2f - 1f, uy = pv * 2f - 1f;                       // scope NDC of the content in the previous frame
            if (Math.Abs(ux) > 4f || Math.Abs(uy) > 4f) return false;           // a jump (sight switch, teleport): no motion
            if (!(prevHalfX > 0f) || !(prevHalfY > 0f)) return false;
            float prevX = prevCentreX + prevHalfX * ux, prevY = prevCentreY + prevHalfY * uy;
            mvx = curCentreX - prevX;
            mvy = -(curCentreY - prevY);
            return !(float.IsNaN(mvx) || float.IsNaN(mvy) || float.IsInfinity(mvx) || float.IsInfinity(mvy));
        }

        /// The lens on screen from its mesh bounds: centre and half-size in viewport units. lensToClip = main view-projection x the
        /// lens renderer's local-to-world (row-major); (bx, by, bz) / (ex, ey, ez) = the mesh's local bounds centre / extents. The two
        /// largest extents are the lens disc's own axes; the half-size per screen axis is the larger projection of the two.
        internal static bool LensOnScreen(float[] lensToClip, float bx, float by, float bz, float ex, float ey, float ez,
                                          out float cx, out float cy, out float hx, out float hy)
        {
            hx = hy = 0f;
            if (!ToViewport(lensToClip, bx, by, bz, 1f, out cx, out cy)) return false;
            // the two largest local axes (a disc: the smallest extent is its thickness)
            int skip = ex <= ey && ex <= ez ? 0 : ey <= ex && ey <= ez ? 1 : 2;
            for (int a = 0; a < 3; a++)
            {
                if (a == skip) continue;
                float dx = a == 0 ? ex : 0f, dy = a == 1 ? ey : 0f, dz = a == 2 ? ez : 0f;
                if (!ToViewport(lensToClip, bx + dx, by + dy, bz + dz, 1f, out float u, out float v)) return false;
                hx = Math.Max(hx, Math.Abs(u - cx));
                hy = Math.Max(hy, Math.Abs(v - cy));
            }
            return hx > 0f && hy > 0f;
        }

        /// Row-major copy of a 4x4 (m00 m01 m02 m03 m10 ...) into dst (16 floats).
        internal static void RowMajor(Matrix4x4 m, float[] dst)
        {
            dst[0] = m.m00; dst[1] = m.m01; dst[2] = m.m02; dst[3] = m.m03;
            dst[4] = m.m10; dst[5] = m.m11; dst[6] = m.m12; dst[7] = m.m13;
            dst[8] = m.m20; dst[9] = m.m21; dst[10] = m.m22; dst[11] = m.m23;
            dst[12] = m.m30; dst[13] = m.m31; dst[14] = m.m32; dst[15] = m.m33;
        }
    }
}
