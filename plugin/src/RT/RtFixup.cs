// RtFixup.cs - G-buffer fix-up (SPT-Redstone 1.5): the G-buffer fix-up in
// E1 (the FPS camera's BeforeLighting buffer, RtCamera.RecordIn), before the game's lights and before our own G-buffer copies, so
// every reader sees the fixed material: the game's sun and lamp highlights, its ambient / cube reflections, SSR and our ray
// tracing (reflections, the denoiser's roughness guide).
//
// Path: CopyTexture GBuffer2 -> RtFrame.Gb2RT (the copy RT already makes, moved before the fix-up);
// CopyTexture GBuffer1 -> our "in" texture; plug-in event RT_EVENT_D3D11P_FIXUP through the D3D11 pass's own callback (ToastRT
// D3D11Pass.cpp + Fixup.cpp: our compute shader on Unity's D3D11 device, Unity's state saved and restored) writes the fixed
// GBuffer1 into our "out" texture; CopyTexture out -> GBuffer1. Inputs of the shader also include RtFrame.DepthRT (raw device
// depth, blitted at the top of E1) and this frame's jittered clip-to-view and world-to-view matrices (RtFrameConstants).
//
// What it does (settings in "RT: 10. Camera and light", default on):
//   - "Specular anti-aliasing": bumpy gloss (wet asphalt, corrugated metal, gravel, bolts) stops sparkling and shimmering under
//     FSR 4. Where the normals change from pixel to pixel, the surface is made as rough as the spread of normals inside the pixel
//     (Tokuyoshi & Kaplanyan 2019), and its specular colour is scaled so the highlight keeps its brightness on average (the
//     game's gamma-space light pass would otherwise brighten widened highlights). Strength scales the effect.
//   - "Reflection horizon fade": where a bumpy normal mirrors the view into the surface itself, its specular fades out (no glints
//     from below the horizon).
// Off (either setting off -> its bit off; both off -> nothing recorded): the frame is exactly what it was before 1.5.
// Needs the DLL word "gbuffer-fixup" (exports 57-59 + 62). Skipped while thermal vision is on (GBuffer0 holds heat there; the fix-up
// keeps to GBuffer1, but the thermal look is the game's). Not in scopes yet (their E1 has its own size; possible later: the 4-slot parameter ring of the D3D11 pass is shared with the main camera).
// Safety: the first VerifyEvents events compare Unity's whole D3D11 state before and after (RT_D3D11P_VERIFY, +~30 us); a
// difference, a refused texture, a D3D error or a crash turns the pass off for the session (the DLL passes GBuffer1 through on a
// refusal). Once the DLL reports KILLED / OFF_FILE, nothing is recorded any more (one log line with the reason).
// Main thread (OnPreRender) only; no allocation on a steady frame.
using System;
using System.Runtime.InteropServices;
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.Rendering;

namespace ToastRT
{
    internal static class RtFixup
    {
        internal const string Section = Redstone.Sections.Rt + "10. Camera and light";
        internal const string Feature = "gbuffer-fixup";   // ToastRT.h RT_FEATURE_FIXUP

        // ToastRT.h
        internal const int EventFixup = 0x7431, EventRelease = 0x7432;          // RT_EVENT_D3D11P_FIXUP / _RELEASE
        internal const int PassFixup = 1;                                       // RT_D3D11P_PASS_FIXUP
        internal const uint PEnable = 0x01, PDraw = 0x02, PVerify = 0x04, PSwap = 0x08;   // RT_D3D11P_*
        internal const uint OpFixup = 3;                                        // RT_D3D11P_OP_FIXUP (2 = the camera stage)
        internal const uint FSpecAa = 0x01, FHorizon = 0x02;                    // RT_FIXUP_*
        internal const int StatusOk = 1, StatusKilled = 2, StatusOffFile = 3;   // RT_D3D11P_STATUS_*

        // Fixed knobs (RtFixupParams.specAA / horizon, tuned offline on a specular-aliasing test scene)
        internal const float Kappa = 0.18f;          // largest kernel roughness^2 (Tokuyoshi & Kaplanyan 2019)
        internal const float EnergyExp = 0.75f;      // F0 x (alpha / alpha')^e: e 0.75 keeps the scene's highlight energy at 1.01 (1 -> 0.91)
        internal const float F0Floor = 0.25f;        // ... never below 0.25 x (a bumpy mirror keeps a reflection)
        internal const float HorizonK = 1.3f;        // saturate(1 + k R.Ng)^2
        internal const float PlaneTol = 0.25f;       // neighbours further than ~14 deg off the pixel's plane are other surfaces
        internal const float NoiseFloor = 1.5e-5f;   // |dn|^2 of two 10-bit encodings of one flat normal
        internal const float StepRatio = 2f;         // a tap further than 2 x the other side's step is another surface (grazing views)
        internal const float NormalGuard = 0.5f;     // shading normals more than 60 deg off the depth plane: another surface (creases)
        internal const int VerifyEvents = 300;       // state comparison on the first events of a session

        internal static ConfigEntry<bool> SpecAa, Horizon;
        internal static ConfigEntry<float> Strength;

        /// <summary>Section "RT: 10. Camera and light" (from RtConfig.Bind).</summary>
        internal static void Bind(ConfigFile c)
        {
            SpecAa = c.Bind(Section, "Specular anti-aliasing", true, new ConfigDescription(
                "Bumpy shiny surfaces (wet asphalt, corrugated metal, gravel, bolts) stop sparkling and shimmering. Where the surface " +
                "detail is finer than a pixel, the gloss is softened to what that detail would really look like from this distance, " +
                "keeping its average brightness. Costs about 0.1 ms. Off = the game's look. Set by the Quality preset: off at Low, on " +
                "from Medium up.", null,
                new Redstone.ConfigurationManagerAttributes { Order = 40 }));
            Strength = c.Bind(Section, "Specular anti-aliasing strength", 1f, new ConfigDescription(
                "How much the gloss is softened where the detail is finer than a pixel. 1 = the physically based amount; lower keeps " +
                "more sparkle, higher calms it more.", new AcceptableValueRange<float>(0.25f, 2f),
                new Redstone.ConfigurationManagerAttributes { Order = 39 }));
            Horizon = c.Bind(Section, "Reflection horizon fade", true, new ConfigDescription(
                "Shiny bumps that would reflect the inside of the surface itself (seen at a flat angle) stop glinting. Off = the game's look.", null,
                new Redstone.ConfigurationManagerAttributes { Order = 38 }));
        }

        // ---- P/Invoke (exports 57, 58, 59, 62; only called with the "gbuffer-fixup" word) ------------------------------------------
        [StructLayout(LayoutKind.Sequential)]
        internal struct PassParams   // RtD3D11PassParams, 72 bytes
        {
            public uint structSize, flags;
            public IntPtr texSrc, texDst;
            public int x, y, w, h;
            public float k0, k1, k2, k3;
            public uint op, r0, r1, r2;
        }
        [StructLayout(LayoutKind.Sequential)]
        internal struct FixParams    // RtFixupParams, 256 bytes
        {
            public uint structSize, features;
            public IntPtr texGb2, texDepth, aux0, aux1, aux2;
            public Matrix4x4 clipToViewT;              // the TRANSPOSE: Unity stores columns, the DLL reads rows
            public Vector4 w2v0, w2v1, w2v2;           // world-to-view rows 0..2
            public Vector4 specAA, horizon, f0, wet, guard;
            public uint r0, r1, r2, r3;
        }
        [StructLayout(LayoutKind.Sequential)]
        internal struct PassStats    // RtD3D11PassStats, 232 bytes (read on a status change only: the text array allocates)
        {
            public uint structSize; public int status;
            public uint runs0, runs1, skipped0, skipped1, verifyRuns, verifyMismatches;
            public float gpuMs0, gpuMs1, gpuMsAvg0, gpuMsAvg1, cpuUs0, cpuUs1, cpuUsAvg0, cpuUsAvg1, guardUs0, guardUs1;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 160)] public byte[] text;
        }
        [DllImport("ToastRT", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr RtD3D11PassGetEventFunc();
        [DllImport("ToastRT", CallingConvention = CallingConvention.Cdecl)] private static extern int RtD3D11PassSubmit(int pass, int slot, ref PassParams p);
        [DllImport("ToastRT", CallingConvention = CallingConvention.Cdecl)] private static extern int RtD3D11PassGetStats(ref PassStats s);
        [DllImport("ToastRT", CallingConvention = CallingConvention.Cdecl)] private static extern int RtFixupSubmit(int slot, ref FixParams p);

        // ---- state ------------------------------------------------------------------------------------------------------------
        private static IntPtr _ev;
        private static bool _off;            // the DLL lacks the word, an export is missing, or the pass is off for the session
        private static string _offWhy;
        private static RenderTexture _in, _out;
        private static IntPtr _inPtr, _outPtr, _gb2Seen, _depthSeen;
        private static bool _draw;           // "out" could not be made with random write: full-screen draw instead of compute
        private static int _events, _logAt = 600;
        private static PassParams _pp;
        private static FixParams _fp;
        private static Camera _thermalCam;
        private static ThermalVision _thermal;

        /// <summary>Bits of RtFixupParams.features from the settings (pure).</summary>
        internal static uint Features(bool specAa, bool horizon) => (specAa ? FSpecAa : 0u) | (horizon ? FHorizon : 0u);

        /// <summary>RtFixupParams.worldToView rows from a world-to-view matrix, and the clip-to-view as stored (transposed).</summary>
        internal static void FillMatrices(ref FixParams f, Matrix4x4 clipToView, Matrix4x4 worldToView)
        {
            Matrix4x4 t;   // the transpose by hand (Matrix4x4.transpose is a native call; this stays testable without Unity)
            t.m00 = clipToView.m00; t.m10 = clipToView.m01; t.m20 = clipToView.m02; t.m30 = clipToView.m03;
            t.m01 = clipToView.m10; t.m11 = clipToView.m11; t.m21 = clipToView.m12; t.m31 = clipToView.m13;
            t.m02 = clipToView.m20; t.m12 = clipToView.m21; t.m22 = clipToView.m22; t.m32 = clipToView.m23;
            t.m03 = clipToView.m30; t.m13 = clipToView.m31; t.m23 = clipToView.m32; t.m33 = clipToView.m33;
            f.clipToViewT = t;
            f.w2v0 = new Vector4(worldToView.m00, worldToView.m01, worldToView.m02, worldToView.m03);
            f.w2v1 = new Vector4(worldToView.m10, worldToView.m11, worldToView.m12, worldToView.m13);
            f.w2v2 = new Vector4(worldToView.m20, worldToView.m21, worldToView.m22, worldToView.m23);
        }

        /// <summary>E1 (RtCamera.RecordIn, right after the depth blit): records GBuffer2 -> RtFrame.Gb2RT, then the fix-up of
        /// GBuffer1. Returns true when it recorded (GBuffer2 is copied then: RecordIn skips its own copy); false = nothing recorded,
        /// the frame is the game's. Never throws.</summary>
        internal static bool Record(CommandBuffer b, int slot, Camera cam, Matrix4x4 clipToViewJittered, Matrix4x4 worldToView)
        {
            try
            {
                if (_off) return false;
                uint feat = Features(RtFrame.B(SpecAa, true), RtFrame.B(Horizon, true));
                if (feat == 0u || RtFrame.Gb2RT == null || RtFrame.DepthRT == null || RtFrame.Gb2Ptr == IntPtr.Zero || RtFrame.DepthPtr == IntPtr.Zero) return false;
                if (ThermalOn(cam)) return false;
                if (_ev == IntPtr.Zero)
                {
                    if (!RtHost.HasNativeFeature(Feature)) { Off("this ToastRT.dll has no G-buffer fix-up (word \"" + Feature + "\")"); return false; }
                    _ev = RtD3D11PassGetEventFunc();
                    if (_ev == IntPtr.Zero) { Off("RtD3D11PassGetEventFunc returned NULL"); return false; }
                }
                int w = RtFrame.W, h = RtFrame.H;
                bool changed = false;
                if (!Make(ref _in, ref _inPtr, w, h, false, "SPT-Redstone RT GBuffer1 fix-up in", ref changed)) return false;
                if (!Make(ref _out, ref _outPtr, w, h, true, "SPT-Redstone RT GBuffer1 fix-up out", ref changed)) return false;
                if (RtFrame.Gb2Ptr != _gb2Seen || RtFrame.DepthPtr != _depthSeen) { changed = true; _gb2Seen = RtFrame.Gb2Ptr; _depthSeen = RtFrame.DepthPtr; }

                _fp.structSize = 256;
                _fp.features = feat;
                _fp.texGb2 = RtFrame.Gb2Ptr; _fp.texDepth = RtFrame.DepthPtr;
                FillMatrices(ref _fp, clipToViewJittered, worldToView);
                _fp.specAA = new Vector4(Mathf.Clamp(RtFrame.F(Strength, 1f), 0.25f, 2f), Kappa, EnergyExp, F0Floor);
                _fp.horizon = new Vector4(HorizonK, PlaneTol, NoiseFloor, StepRatio);
                _fp.guard = new Vector4(NormalGuard, 0f, 0f, 0f);
                if (RtFixupSubmit(slot, ref _fp) != 0) { Off("RtFixupSubmit refused the parameters (structSize 256)"); return false; }

                _pp.structSize = 72;
                _pp.flags = PEnable | PSwap | (_draw ? PDraw : 0u) | (_events < VerifyEvents ? PVerify : 0u);
                _pp.texSrc = _inPtr; _pp.texDst = _outPtr;
                _pp.op = OpFixup;
                int rc = RtD3D11PassSubmit(PassFixup, slot, ref _pp);
                if (rc != 0) { Off(rc == StatusKilled || rc == StatusOffFile ? "the D3D11 pass is off for this session: " + StatsText() : "RtD3D11PassSubmit " + rc); return false; }

                // new textures (resize): the DLL's cached views of the old ones go first
                if (changed) b.IssuePluginEventAndData(_ev, EventRelease, IntPtr.Zero);
                b.CopyTexture(BuiltinRenderTextureType.GBuffer2, RtFrame.Gb2RT);
                b.CopyTexture(BuiltinRenderTextureType.GBuffer1, _in);
                b.IssuePluginEventAndData(_ev, EventFixup, (IntPtr)slot);
                b.CopyTexture(_out, BuiltinRenderTextureType.GBuffer1);
                _events++;
                if (_events == _logAt) { _logAt *= 8; RtModule.Log("[fixup] " + _events + " frames: " + StatsText()); }
                return true;
            }
            catch (Exception e) { Off("exception " + e.GetType().Name + ": " + e.Message); return false; }
        }

        private static bool ThermalOn(Camera cam)
        {
            if (!ReferenceEquals(cam, _thermalCam)) { _thermalCam = cam; _thermal = cam != null ? cam.GetComponent<ThermalVision>() : null; }
            return _thermal != null && _thermal.On && _thermal.isActiveAndEnabled;
        }

        private static bool Make(ref RenderTexture rt, ref IntPtr ptr, int w, int h, bool randomWrite, string name, ref bool changed)
        {
            if (rt != null && ptr != IntPtr.Zero && rt.width == w && rt.height == h && rt.IsCreated()) return true;
            Free(ref rt, ref ptr);
            changed = true;
            var desc = new RenderTextureDescriptor(w, h, RenderTextureFormat.ARGB32, 0, 1, RenderTextureReadWrite.Linear)
            { autoGenerateMips = false, useMipMap = false, enableRandomWrite = randomWrite };
            RenderTexture made = null;
            try { made = new RenderTexture(desc) { name = name, filterMode = FilterMode.Point, anisoLevel = 0 }; }
            catch (Exception) { made = null; }
            if (made != null && !made.Create()) { UnityEngine.Object.Destroy(made); made = null; }
            if (made == null && randomWrite)   // no random write: the pass draws a full-screen triangle into an RTV instead
            {
                desc.enableRandomWrite = false;
                try { made = new RenderTexture(desc) { name = name, filterMode = FilterMode.Point, anisoLevel = 0 }; } catch (Exception) { made = null; }
                if (made != null && !made.Create()) { UnityEngine.Object.Destroy(made); made = null; }
                if (made != null) { _draw = true; RtModule.Log("[fixup] " + name + " without random write: full-screen draw mode"); }
            }
            else if (randomWrite) _draw = false;
            if (made == null) { Off("could not create " + name + " " + w + "x" + h); return false; }
            rt = made;
            ptr = made.GetNativeTexturePtr();   // once per creation (waits for the render thread)
            if (ptr == IntPtr.Zero) { Free(ref rt, ref ptr); Off("no native pointer for " + name); return false; }
            return true;
        }

        private static void Free(ref RenderTexture rt, ref IntPtr ptr)
        {
            if (rt != null) { try { rt.Release(); UnityEngine.Object.Destroy(rt); } catch (Exception) { } }
            rt = null; ptr = IntPtr.Zero;
        }

        private static string StatsText()
        {
            try
            {
                var s = new PassStats { structSize = 232 };
                if (RtD3D11PassGetStats(ref s) != 0) return "no stats";
                string text = s.text != null ? System.Text.Encoding.UTF8.GetString(s.text).TrimEnd('\0') : "";
                return "status " + s.status + ", " + s.runs1 + " runs, GPU " + s.gpuMsAvg1.ToString("F3") + " ms, CPU " + s.cpuUsAvg1.ToString("F0") +
                       " us, state checks " + s.verifyRuns + " (" + s.verifyMismatches + " differ)" + (text.Length > 0 ? ", " + text : "");
            }
            catch (Exception e) { return "stats: " + e.GetType().Name; }
        }

        private static void Off(string why)
        {
            if (_off) return;
            _off = true; _offWhy = why;
            RtModule.Log("[fixup] G-buffer fix-up off for this session: " + why + " (the game's materials are used; ray tracing is not affected)");
        }

        /// <summary>RtCamera.OnDestroy: the DLL drops its D3D11 views and shaders (render thread, in order, before Unity's
        /// device goes) and our two textures are freed. The next Record makes everything again. Never throws.</summary>
        internal static void Release()
        {
            try
            {
                if (_ev != IntPtr.Zero && !_off)
                {
                    using (var cb = new CommandBuffer { name = "SPT-Redstone RT fix-up release" })
                    {
                        cb.IssuePluginEventAndData(_ev, EventRelease, IntPtr.Zero);
                        Graphics.ExecuteCommandBuffer(cb);
                    }
                }
                Free(ref _in, ref _inPtr); Free(ref _out, ref _outPtr);
                _gb2Seen = _depthSeen = IntPtr.Zero;
            }
            catch (Exception) { }
        }

        /// <summary>Why the fix-up is off this session (null = available). RtDiag / overlay.</summary>
        internal static string WhyOff => _off ? _offWhy : null;
    }
}
