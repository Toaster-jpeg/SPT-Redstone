// Scope picture motion (since 1.4): the scope lens mesh moves
// with the weapon, so the game's motion vectors on the lens are the mesh's, while the picture inside sways with the optic camera. The
// game redraws the lens after the upscaler at display size, so FSR's lens pixels are mostly overdrawn; the value is for FRAME
// GENERATION, which interpolates the final image (lens included) with our motion texture. FSR gets the same texture (harmless).
//
// Per FSR frame with an optic lens (FsrFrame.Frame, recorded path only), after the game's motion vectors are copied into the owned
// motion texture: one uniform motion value (FsrFrameMath.LensMotion) is drawn over the lens. Coverage = the game's _ScopeMask R
// channel by construction: ScopeMaskRenderer.DrawOptic draws OpticSight.LensRenderer into R with no depth test at BeforeGBuffer; we
// draw the same renderer's mesh with no depth test. The global _ScopeMask must not be the black default (the game's mask is live).
//   material  Hidden/Internal-Colored, Blend One Zero, ZTest Always, ZWrite off, Cull off; colour = vertex colour x _Color, so a
//             lens mesh WITH a vertex-colour stream is skipped (logged once). _Color goes in through a MaterialPropertyBlock with
//             SetVector (SetColor would convert gamma -> linear and corrupt the value); the block is copied when recorded.
//   no motion the first frame after the optic turns on, a sight change or a frame gap (FSR / FG treat it as new content).
// Thermal goggles on the FPS camera: the game skips its post-upscale lens redraw (SSAAPropagator._thermalVisionIsOn); logged once,
// the motion is still written (then FSR's own lens pixels are what the player sees, and they gain from it too).
// Setting: FSR: 3. Advanced > Scope picture motion (FG) (FsrSettings.ScopeMotionFgOn; default on).
using System;
using EFT.CameraControl;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace Redstone.Fsr
{
    internal static class LensMotion
    {
        // ------------------------------------------------------------------ read by Status / FsrFrame
        internal static bool DrawnThisFrame { get; private set; }
        internal static int LastDrawnFrame { get; private set; } = -1;
        internal static float LastMvPxX, LastMvPxY;                 // the last value drawn, in render pixels (FSR convention: prev - cur)
        internal static string WhyNot = "no optic";

        // ------------------------------------------------------------------ previous frame
        private static readonly float[] _scopeVP = new float[16], _prevScopeVP = new float[16], _lensToClip = new float[16];
        private static bool _havePrev;
        private static int _prevFrame = -10;
        private static Renderer _prevLens;
        private static Camera _prevOptic;
        private static float _prevCx, _prevCy, _prevHx, _prevHy;

        // ------------------------------------------------------------------ drawing
        private static Material _mat;
        private static bool _matFailed;
        private static readonly MaterialPropertyBlock _mpb = new MaterialPropertyBlock();
        private static readonly int ColorId = Shader.PropertyToID("_Color");
        private static readonly int ScopeMaskId = Shader.PropertyToID("_ScopeMask");
        private static Renderer _checkedLens;
        private static Mesh _lensMesh;
        private static string _lensProblem;
        private static bool _loggedOn, _loggedThermal;
        private static string _loggedWhy;

        private static AccessTools.FieldRef<SSAAPropagator, bool> _thermalRef;
        private static bool _thermalRefTried;

        /// FsrFrame (recorded path): draws this frame's lens content motion into `motion` (render size, RGHalf). True when drawn.
        internal static bool Record(CommandBuffer cb, Camera main, Renderer lens, RenderTexture motion, int rw, int rh, int frame,
                                    SSAAPropagator propagator)
        {
            DrawnThisFrame = false;
            string why = Prepare(main, lens, motion, frame, propagator, out bool haveMotion, out float mvx, out float mvy);
            if (why != null) { NoteWhy(why); return false; }
            if (!haveMotion) { NoteWhy("first frame of this optic"); return false; }

            _mpb.Clear();
            _mpb.SetVector(ColorId, new Vector4(mvx, mvy, 0f, 1f));
            cb.SetRenderTarget(motion);
            // the camera's own matrices for this frame (jittered projection: the lens lands on the same pixels as in the scene raster)
            cb.SetViewProjectionMatrices(main.worldToCameraMatrix, main.projectionMatrix);
            Matrix4x4 l2w = lens.localToWorldMatrix;
            for (int s = 0; s < _lensMesh.subMeshCount; s++) cb.DrawMesh(_lensMesh, l2w, _mat, s, 0, _mpb);

            DrawnThisFrame = true;
            LastDrawnFrame = frame;
            LastMvPxX = -mvx * rw; LastMvPxY = -mvy * rh;
            WhyNot = "";
            if (!_loggedOn)
            {
                _loggedOn = true;
                Plugin.Log.LogInfo("[fsr] scope picture motion: on (lens '" + lens.name + "', first value " + LastMvPxX.ToString("F2") + ", " +
                                   LastMvPxY.ToString("F2") + " px); frame generation and FSR get it");
            }
            return true;
        }

        /// Everything up to the value; null = go on. Keeps the previous-frame state in step whatever happens.
        private static string Prepare(Camera main, Renderer lens, RenderTexture motion, int frame, SSAAPropagator propagator,
                                      out bool haveMotion, out float mvx, out float mvy)
        {
            haveMotion = false; mvx = mvy = 0f;
            if (!FsrSettings.ScopeMotionFgOn) { _havePrev = false; return "off in the settings"; }
            if (lens == null || main == null || motion == null) { _havePrev = false; return "no optic"; }
            if (!LensUsable(lens)) { _havePrev = false; return _lensProblem; }
            if (!MaskMaterialReady()) { _havePrev = false; return "shader Hidden/Internal-Colored not found"; }
            Texture mask = Shader.GetGlobalTexture(ScopeMaskId);
            if (mask == null || ReferenceEquals(mask, Texture2D.blackTexture)) { _havePrev = false; return "the game's scope mask is not active"; }

            OpticCameraManager ocm = CameraManager.Exist ? CameraManager.Instance.OpticCameraManager : null;
            Camera optic = ocm != null ? ocm.Camera : null;
            OpticSight sight = ocm != null ? ocm.CurrentOpticSight : null;
            if (optic == null || !optic.isActiveAndEnabled || sight == null) { _havePrev = false; return "no optic camera"; }
            if (!ReferenceEquals(sight.LensRenderer, lens)) { _havePrev = false; return "the lens is not the active optic's"; }
            NoteThermal(propagator);

            // this frame: scope view-projection (non-jittered), its forward, the lens on screen (main camera, non-jittered)
            FsrFrameMath.RowMajor(optic.nonJitteredProjectionMatrix * optic.worldToCameraMatrix, _scopeVP);
            Vector3 f = optic.transform.forward;
            FsrFrameMath.RowMajor(main.nonJitteredProjectionMatrix * main.worldToCameraMatrix * lens.localToWorldMatrix, _lensToClip);
            Bounds b = _lensMesh.bounds;
            bool onScreen = FsrFrameMath.LensOnScreen(_lensToClip, b.center.x, b.center.y, b.center.z, b.extents.x, b.extents.y, b.extents.z,
                                                      out float cx, out float cy, out float hx, out float hy);
            bool continuous = _havePrev && frame == _prevFrame + 1 && ReferenceEquals(_prevLens, lens) && ReferenceEquals(_prevOptic, optic);
            if (onScreen && continuous)
                haveMotion = FsrFrameMath.LensMotion(_prevScopeVP, f.x, f.y, f.z, cx, cy, _prevCx, _prevCy, _prevHx, _prevHy, out mvx, out mvy);

            Array.Copy(_scopeVP, _prevScopeVP, 16);
            _prevCx = cx; _prevCy = cy; _prevHx = hx; _prevHy = hy;
            _prevFrame = frame; _prevLens = lens; _prevOptic = optic;
            _havePrev = onScreen;
            return onScreen ? null : "the lens is off screen";
        }

        private static bool LensUsable(Renderer lens)
        {
            if (ReferenceEquals(lens, _checkedLens) && _lensMesh != null) return _lensProblem == null;
            _checkedLens = lens;
            _lensMesh = null;
            _lensProblem = null;
            MeshFilter mf = lens is MeshRenderer ? lens.GetComponent<MeshFilter>() : null;
            Mesh m = mf != null ? mf.sharedMesh : null;
            if (m == null) _lensProblem = "the lens is not a mesh renderer";
            else if (m.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.Color)) _lensProblem = "the lens mesh has vertex colours";
            _lensMesh = m;
            if (_lensProblem != null) Plugin.Log.LogInfo("[fsr] scope picture motion: skipped for lens '" + lens.name + "': " + _lensProblem);
            return _lensProblem == null;
        }

        /// The lens material, created on first use; false once the shader was not found (not retried).
        private static bool MaskMaterialReady() => _mat != null || (!_matFailed && CreateMaskMaterial());

        private static bool CreateMaskMaterial()
        {
            Shader sh = Shader.Find("Hidden/Internal-Colored");
            if (sh == null) { _matFailed = true; Plugin.Log.LogWarning("[fsr] scope picture motion: shader Hidden/Internal-Colored not found, off"); return false; }
            _mat = new Material(sh) { name = "SPT-Redstone FSR lens motion", hideFlags = HideFlags.HideAndDontSave };
            _mat.SetInt("_SrcBlend", (int)BlendMode.One);
            _mat.SetInt("_DstBlend", (int)BlendMode.Zero);
            _mat.SetInt("_ZWrite", 0);
            _mat.SetInt("_ZTest", (int)CompareFunction.Always);
            _mat.SetInt("_Cull", (int)CullMode.Off);
            return true;
        }

        private static void NoteThermal(SSAAPropagator propagator)
        {
            if (_loggedThermal || propagator == null) return;
            if (!_thermalRefTried)
            {
                _thermalRefTried = true;
                try { _thermalRef = AccessTools.FieldRefAccess<SSAAPropagator, bool>("_thermalVisionIsOn"); } catch (Exception) { _thermalRef = null; }
            }
            if (_thermalRef == null) return;
            bool on;
            try { on = _thermalRef(propagator); } catch (Exception) { return; }
            if (!on) return;
            _loggedThermal = true;
            Plugin.Log.LogInfo("[fsr] scope picture motion: thermal goggles on - the game does not redraw the lens after the upscaler then; " +
                               "FSR's lens pixels are shown and get the motion too (logged once)");
        }

        private static void NoteWhy(string why)
        {
            WhyNot = why;
            if (why == _loggedWhy || why == "no optic" || why == "first frame of this optic" || why == "the lens is off screen") return;
            _loggedWhy = why;
            if (FsrSettings.DebugLog.Value) Plugin.Log.LogInfo("[fsr] scope picture motion not drawn: " + why);
        }

        /// The context was released or FSR stopped: the next frame starts without motion.
        internal static void Reset() { _havePrev = false; DrawnThisFrame = false; }
    }
}
