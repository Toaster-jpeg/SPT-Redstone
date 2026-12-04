// RtFrameExt: the 1.4 frame extension block (ToastRT.h RtFrameExt, export 52 RtSubmitFrameExt,
// feature "frame-ext"; native copies it to cb b0 944..1007 = Bindings.hlsli gCloud, gCloudU, gCloudV, gExtFlags).
// Calls from other features: Set (each feature's own RT_EXT_* bits), SpecStrength (material spec table), Cloud / CloudOff (cloud shadows).
// Submit: RtCamera.PreRender, right after a successful RtSubmitFrame of the same ring slot.
// Native reads the slot at its FRAME_BEGIN, which is always later. Bits set in Update, OnPreCull or Fill reach this frame's block.
// RT_EXT_SUN_HISTORY_RESET (0x20): RequestSunReset marks it for the next submitted
// block only; native resets the sun-shadow denoiser history alone for that frame (GI history kept). Used only when the DLL
// announces the word "sun-history-reset" (FeatureSunHistoryReset; a DLL without it ignores the bit, so RtSunSteps falls back).
// Main thread only. The block is all zero by default = every 1.4 feature off (bit-identical to 1.3).
//
// Cloud cookie rows (RtClouds): Unity 2022.3's light matrix for a directional light with a cookie is
//   T(0.5, 0.5, 0) * S(1/cookieSize, 1/cookieSize, 0) * worldToLight
// (UnityPlayer.dll CalculateLightMatrix, directional branch; worldToLight = the light's world-to-local matrix without scale), and
// the deferred pass samples the cookie at its xy. With R = the light's right axis, U = its up axis, L = its position:
//   uv = float2(dot(P, gCloudU.xyz), dot(P, gCloudV.xyz)) * gCloud.y + gCloud.zw         (P = absolute world position)
//   gCloudU = R, gCloudV = U, gCloud.y = 1 / cookieSize, gCloud.zw = frac(0.5 - float2(dot(R, L), dot(U, L)) / cookieSize)
// sampled wrap + bilinear from t25 (R8: 1 = lit, 0 = full cloud shadow), applied as lerp(1, cookie, gCloud.x).
using UnityEngine;

namespace ToastRT
{
    internal static class RtFrameExt
    {
        private static RtFrameExtParams _p;
        private static RtFrameExtSunPbrParams _ps;   // the block + tail, used on frames with RtSunPbr.ExtSunPbr
        private static RtUInt4 _sunPbr;              // the tail words of this frame (RtSunPbr.Frame)

        /// RT_EXT_SUN_HISTORY_RESET (RtNative.ExtSunHistoryReset).
        internal const uint ExtSunHistoryReset = RtNative.ExtSunHistoryReset;
        /// The feature word of the sun-only reset (a DLL that honours the bit announces it).
        internal const string FeatureSunHistoryReset = RtNative.FeatureSunHistoryReset;
        private static bool _sunResetPending;
        internal static long SunResetsSent;
        /// The DLL resets the sun-shadow history alone on RT_EXT_SUN_HISTORY_RESET.
        internal static bool SunResetAvailable => RtHost.HasNativeFeature(RtNative.FeatureFrameExt) && RtHost.HasNativeFeature(FeatureSunHistoryReset);
        /// Marks the sun-only history reset for the next submitted block (main thread: RtSunSteps postfix).
        internal static void RequestSunReset() { _sunResetPending = true; }
        internal static bool SunResetPending => _sunResetPending;

        /// The RT_EXT_* bits set now (RtNative.Ext*).
        internal static uint Flags => _p.extFlags.x;

        /// Diagnostics: the last Submit's return (0 ok, 1 = not sent: no "frame-ext" word, -22, RtNative.ExportMissing; int.MinValue
        /// = never), how many blocks were sent, and the slot of the last one.
        internal static int LastRc = int.MinValue, LastSlot = -1;
        internal static long Sent;
        private static bool _toldRc;

        /// Sets or clears one RT_EXT_* bit (RtNative.ExtCloudSunAtHit, ExtCloudShafts, ExtSpecTable, ExtStencilFpMotion, ExtSkinMotion).
        /// Each feature sets only its own bits, from its own setting and feature word.
        internal static void Set(uint bit, bool on)
        {
            if (on) _p.extFlags.x |= bit;
            else _p.extFlags.x &= ~bit;
        }

        /// Material spec table: the reflection specular strength 0..1 of the spec table (gExtFlags.y = asuint(strength)).
        internal static float SpecStrength
        {
            get { return AsFloat(_p.extFlags.y); }
            set { _p.extFlags.y = AsUInt(Mathf.Clamp01(value)); }
        }

        /// The TOD fog words of RT_EXT_REFL_FOG (gExtFlags.z = asuint(GlobalDensity), .w = f16 HeightFalloff |
        /// f16 ZeroLevel << 16; RtReflRough). Native keeps them only with the bit (a DLL without "refl-rough" zeroes them).
        internal static void FogWords(uint z, uint w) { _p.extFlags.z = z; _p.extFlags.w = w; }

        /// Cloud shadows: the sun's cloud cookie rows (formula in the file header). strength 0..1 (0 = off), invCookieSize = 1 / cookieSize
        /// (1/m), uvOffset = the cookie's uv offset (wrapped to 0..1), uRow / vRow = the light's right / up axis.
        internal static void Cloud(float strength, float invCookieSize, Vector2 uvOffset, Vector3 uRow, Vector3 vRow)
        {
            _p.cloud = new Vector4(Mathf.Clamp01(strength), invCookieSize, uvOffset.x, uvOffset.y);
            _p.cloudU = new Vector4(uRow.x, uRow.y, uRow.z, 0f);
            _p.cloudV = new Vector4(vRow.x, vRow.y, vRow.z, 0f);
        }

        /// Cloud shadows: no cloud cookie this frame (strength 0, rows 0, both CLOUD bits clear).
        internal static void CloudOff()
        {
            _p.cloud = Vector4.zero; _p.cloudU = Vector4.zero; _p.cloudV = Vector4.zero;
            _p.extFlags.x &= ~(RtNative.ExtCloudSunAtHit | RtNative.ExtCloudShafts);
        }

        /// The tail words (word = UNORM8 strengths, lightColor = the game's _LightColor rgb) and the two bits.
        /// word 0 clears both bits (the frame then sends the plain 64-byte block).
        internal static void SunPbr(uint word, Vector3 lightColor, bool rimOff)
        {
            _sunPbr.x = word; _sunPbr.y = AsUInt(lightColor.x); _sunPbr.z = AsUInt(lightColor.y); _sunPbr.w = AsUInt(lightColor.z);
            Set(RtSunPbr.ExtSunPbr, word != 0u);
            Set(RtSunPbr.ExtSunPbrFd, word != 0u && rimOff);
            if (word == 0u) _sunPbr = default(RtUInt4);
        }
        internal static uint SunPbrWord => _sunPbr.x;

        /// The cloud rows now (diagnostics and the offline test).
        internal static Vector4 CloudRow => _p.cloud;
        internal static Vector4 CloudURow => _p.cloudU;
        internal static Vector4 CloudVRow => _p.cloudV;

        /// Sends the block for ring slot (0..3). Only with the "frame-ext" word; returns 0, -22, RtNative.ExportMissing, or 1 = not
        /// sent (no word). A rejection is logged once.
        internal static int Submit(int slot)
        {
            if (!RtHost.HasNativeFeature(RtNative.FeatureFrameExt)) return LastRc = 1;
            bool sunReset = _sunResetPending;
            if (sunReset) _p.extFlags.x |= ExtSunHistoryReset;   // this block only
            int rc;
            if ((_p.extFlags.x & RtSunPbr.ExtSunPbr) != 0u && RtHost.HasNativeFeature(RtSunPbr.Feature))   // + the tail
            {
                _ps.ext = _p; _ps.sunPbr = _sunPbr;
                rc = RtNative.SubmitFrameExtSunPbr(slot & 3, ref _ps);
            }
            else
            {
                if ((_p.extFlags.x & RtSunPbr.ExtSunPbrMask) != 0u) _p.extFlags.x &= ~RtSunPbr.ExtSunPbrMask;   // never the bit without the tail
                rc = RtNative.SubmitFrameExt(slot & 3, ref _p);
            }
            _p.extFlags.x &= ~ExtSunHistoryReset;
            LastRc = rc; LastSlot = slot & 3;
            if (rc == 0) { Sent++; if (sunReset) { _sunResetPending = false; SunResetsSent++; } }
            else if (!_toldRc)
            {
                _toldRc = true;
                RtModule.Log("[frame] RtSubmitFrameExt(slot " + (slot & 3) + ") returned " + rc + (rc == RtNative.ExportMissing ? " (export missing: " + RtNative.Missing14 + ")" : "")
                             + ": the 1.4 frame extension is not used");
            }
            return rc;
        }

        /// Back to all zero (every feature's bits too). Not called on a pause: each feature owns its own bits.
        internal static void Reset() { _p = default(RtFrameExtParams); _sunPbr = default(RtUInt4); }   // + tail

        // float <-> uint bits without unsafe code or allocation (asuint / asfloat)
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)]
        private struct Bits
        {
            [System.Runtime.InteropServices.FieldOffset(0)] public float F;
            [System.Runtime.InteropServices.FieldOffset(0)] public uint U;
        }
        private static uint AsUInt(float f) { var b = new Bits(); b.F = f; return b.U; }
        private static float AsFloat(uint u) { var b = new Bits(); b.U = u; return b.F; }
    }
}
