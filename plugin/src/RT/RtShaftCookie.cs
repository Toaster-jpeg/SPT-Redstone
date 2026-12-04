// RtShaftCookie.cs - the game's default spot cookie for ToastRT.dll (feature "shaft-cookie"). ToastRT.dll ships no copy of it:
// once per session, before the first lamp-shaft row, this reads the texture the game's VolumetricLightRenderer gives every spot
// lamp without a cookie of its own (VolumetricLightRenderer.GetDefaultSpotCookie: Alpha8, 128 x 128, not CPU-readable) from the
// running game and hands mip 0 over with RtSetShaftCookie (RT_SHAFT_COOKIE_FMT_A8: one byte per texel, the alpha the game's shader
// samples, row y at byte y x width, row 0 = v 0 as Unity keeps texture memory).
//
// Source, in this order: VolumetricLightRenderer.GetDefaultSpotCookie(), else the renderer's own DefaultSpotCookie field.
// Path, in this order:
//   1. a CPU-readable Texture2D: Alpha8 -> its mip 0 bytes (GetPixelData); any other format -> the alpha of GetPixels32(0);
//   2. AsyncGPUReadback of mip 0 (Alpha8: the raw bytes; any other format: read as RGBA32, its alpha), polled by Ensure once per
//      frame until done; no answer within TimeoutSeconds (or an error) ->
//   3. the same copy without a GPU sync: Graphics.Blit into a temporary linear ARGB32 render texture of the
//      same size + AsyncGPUReadback of it as RGBA32 (its alpha), polled by Ensure once per frame; the bytes are those of path 4
//      (same Blit, same target). When path 4 ran here (an earlier 1.4 build): 40.3 ms in camera.precull of the first Customs raid frame;
//   4. a synchronous copy: Graphics.Blit into a temporary linear ARGB32 render texture of the same size + Texture2D.ReadPixels,
//      its alpha (everything temporary released again). Only where AsyncGPUReadback is not supported, or as the last resort when
//      the asynchronous copy failed too (one log line says so).
// Nothing readable, or the DLL refuses it: the ray-traced lamp shafts stay off for this session (one log line); the game's own light
// shafts and the sun shafts keep working. The log line gives the path, the sha256 of the bytes handed over and whether it is the
// reference hash (ReferenceSha256: the cookie of the game version SPT-Redstone 1.3.0 was made for).
// Pure helpers (argument check, alpha extraction, sha256 hex, the reference note, the time-out) are covered by test/ShaftsTest.cs.
using System;
using System.Security.Cryptography;
using UnityEngine;
using UnityEngine.Rendering;

namespace ToastRT
{
    internal static class RtShaftCookie
    {
        internal const int MaxSize = 2048;                         // RtSetShaftCookie accepts width and height 1..2048
        internal const float TimeoutSeconds = 5f;                  // GPU readback answer within this (unscaled), else the Blit copy
        internal const string ReferenceSha256 = "6c5d32ad4f58d3a0f58854666ee26c3b0b8abd614e9a10ea3a40476c3ca69c3b";

        /// <summary>The cookie was handed over (lamp-shaft rows may be sent).</summary>
        internal static bool Sent;
        /// <summary>It could not be read or was refused: ray-traced lamp shafts off for this session.</summary>
        internal static bool Failed;
        internal static string Sha256 = "";

        // the pending GPU readback (one per session)
        private static bool _pending;
        private static AsyncGPUReadbackRequest _req;
        private static Texture _tex;
        private static bool _a8;
        private static float _t0;
        private static string _source = "";
        // path 3 (the Blit copy read back asynchronously)
        private static RenderTexture _copyRt;
        private static bool _copyPending;
        private static string _rbWhy = "";
        private static int _frames;                 // Ensure calls until the cookie was handed over
        private static long _callT0;
        private static double ElapsedMs(long t) => (System.Diagnostics.Stopwatch.GetTimestamp() - t) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        private static double _mainMs;              // their main-thread time
        private static double _mainMaxMs;           // the largest of them
        // An earlier build logged "main thread 3.29 ms over 4 frames, at most 1.51 ms in one": the answer frame held the readback copy,
        // four sha256 runs over the 16 KB (each with a new SHA256.Create, i.e. the runtime's algorithm-name table) and the hand-over.
        // Now: one SHA256Managed kept, each buffer hashed once, the hand-over in the frame after the answer, every frame's ms logged.
        private static byte[] _ready; private static string _readyPath;   // bytes read, handed over next frame
        private static string _shaOfBytes; private static byte[] _shaBytes;           // the sha256 already computed for these bytes
        private static readonly System.Text.StringBuilder _frameMs = new System.Text.StringBuilder();
        // The bytes path 4 (Blit + ReadPixels) handed over in the game (Customs + Woods logs).
        // Path 3 must give the same bytes: when it gives them only with the rows flipped, they are flipped back (and logged).
        internal const string BlitCopySha256 = "4d50499fa7d4c06b1aa2452a55e7b01e2b73ce9c47b84fffd4454a8de27c3141";

        /// <summary>RtShafts.PreCull, before the lamp candidates: true once the DLL has the cookie. Tries once per session; false while
        /// a GPU readback is pending or after a failure (Failed).</summary>
        internal static bool Ensure(VolumetricLightRenderer r)
        {
            if (Sent) return true;
            if (Failed) return false;
            _callT0 = System.Diagnostics.Stopwatch.GetTimestamp();   // main-thread time until handed over (log line)
            _frames++;
            bool ok = EnsureInner(r);
            double ms = ElapsedMs(_callT0);
            _mainMs += ms;
            if (!Sent && _frameMs.Length < 200) _frameMs.Append(_frameMs.Length > 0 ? " " : "").Append(ms.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
            if (ms > _mainMaxMs) _mainMaxMs = ms;   // the largest frame (the hand-over frame is in the log line's own number)
            return ok;
        }

        private static bool EnsureInner(VolumetricLightRenderer r)
        {
            string why;
            try
            {
                byte[] a8 = null;
                string path = null;
                if (_ready != null)
                {   // the bytes read in the previous frame: hand them over now
                    a8 = _ready; path = _readyPath; _ready = null;
                }
                else if (!_pending)
                {
                    _tex = Find(r, out _source);
                    if (_tex == null) { Fail("no default spot cookie: VolumetricLightRenderer.GetDefaultSpotCookie() and the renderer's DefaultSpotCookie are empty"); return false; }
                    why = ArgsProblem(_tex.width, _tex.height, _tex.width * _tex.height);
                    if (why != null) { Fail(why); return false; }
                    var t2 = _tex as Texture2D;
                    _a8 = t2 != null && t2.format == TextureFormat.Alpha8;
                    if (t2 != null && t2.isReadable)
                    {
                        a8 = FromReadable(t2, out path);
                    }
                    else if (SystemInfo.supportsAsyncGPUReadback)
                    {
                        _req = _a8 ? AsyncGPUReadback.Request(_tex, 0) : AsyncGPUReadback.Request(_tex, 0, TextureFormat.RGBA32);
                        _t0 = Time.realtimeSinceStartup;
                        _pending = true;
                        return false;
                    }
                    else
                    {
                        a8 = FromBlit(_tex, out path);
                        path = "GPU readback not supported, " + path;
                    }
                }
                else if (!_copyPending)
                {
                    if (_tex == null) { _pending = false; Fail("the cookie texture was destroyed during the GPU readback"); return false; }
                    if (!_req.done && !TimedOut(_t0, Time.realtimeSinceStartup)) return false;   // still pending: no allocation
                    string rbWhy;
                    a8 = FromReadback(out rbWhy);
                    if (a8 != null) { _pending = false; path = "GPU readback" + (_a8 ? " (Alpha8, raw)" : " (RGBA32, alpha)"); }
                    else
                    {
                        // path 3, the Blit copy read back asynchronously (was: path 4 at once, a GPU sync)
                        _rbWhy = rbWhy;
                        string cwhy = StartCopyReadback(_tex);
                        if (cwhy == null) return false;   // pending (still _pending)
                        _pending = false;
                        a8 = FromBlit(_tex, out path);
                        path = "GPU readback " + rbWhy + ", Blit copy readback not started (" + cwhy + "), " + path;
                    }
                }
                else
                {
                    // path 3 answered (or timed out)
                    if (_tex == null) { _pending = false; ReleaseCopy(); Fail("the cookie texture was destroyed during the GPU readback"); return false; }
                    if (!_req.done && !TimedOut(_t0, Time.realtimeSinceStartup)) return false;   // still pending: no allocation
                    _pending = false;
                    string cwhy;
                    a8 = FromCopyReadback(out cwhy);
                    ReleaseCopy();
                    if (a8 != null)
                    {   // hand over in the next frame (this one holds the readback copy and its hash)
                        _ready = a8; _readyPath = "GPU readback " + _rbWhy + ", Blit copy + asynchronous GPU readback (ARGB32, alpha" + cwhy + ")";
                        return false;
                    }
                    else
                    {
                        a8 = FromBlit(_tex, out path);
                        path = "GPU readback " + _rbWhy + ", Blit copy readback " + cwhy + ", " + path;
                    }
                }
                if (a8 == null) { Fail("unreadable: " + path); return false; }
                int w = _tex.width, h = _tex.height;
                why = ArgsProblem(w, h, a8.Length);
                if (why == null)
                {
                    // Row order: the DLL samples row 0 as v 0 (Unity's texture memory order, which every read path above should
                    // return). If a path ever returns the rows top-down instead, the hash shows it: data that matches the
                    // reference only when flipped is flipped back, and the log says so.
                    string sha = ShaOnce(a8);   // each buffer hashed once
                    if (sha != ReferenceSha256)
                    {
                        byte[] f = FlipRows(a8, w, h);
                        if (f != null && Sha(f) == ReferenceSha256) { a8 = f; sha = ReferenceSha256; path += ", rows flipped to row 0 = v 0"; }
                    }
                    Sha256 = sha;
                    int rc = RtNative.RtSetShaftCookie(a8, (uint)w, (uint)h, RtNative.ShaftCookieFmtA8);
                    if (rc == 0)
                    {
                        Sent = true;
                        _tex = null;
                        RtModule.Log("[shafts] the game's spot-light cookie handed to ToastRT.dll (" + w + "x" + h + ", " + _source + ", " + path + ", " + a8.Length
                                     + " bytes): sha256 " + Sha256 + " " + RefNote(Sha256) + "; main thread " + (_mainMs + ElapsedMs(_callT0)).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
                                     + " ms over " + _frames + " frames, at most " + Math.Max(_mainMaxMs, ElapsedMs(_callT0)).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
                                     + " ms in one (frames: " + _frameMs + " " + ElapsedMs(_callT0).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + ")");   // + main-thread time, the largest frame and each frame
                        return true;
                    }
                    why = "RtSetShaftCookie returned " + rc;
                }
            }
            catch (Exception e) { why = e.GetType().Name + ": " + e.Message; }
            _pending = false;
            ReleaseCopy();
            Fail(why);
            return false;
        }

        // ---- path 3 --------------------------------------------------------------------------------------------------------
        /// <summary>Blit into a temporary linear ARGB32 target of the source's size (exactly as FromBlit) and request its asynchronous
        /// readback as RGBA32. null = pending (_req, _t0, _copyPending set), else why it could not start (nothing kept).</summary>
        private static string StartCopyReadback(Texture src)
        {
            if (!SystemInfo.supportsAsyncGPUReadback) return "no GPU readback on this device";
            RenderTexture rt = null;
            try
            {
                rt = RenderTexture.GetTemporary(src.width, src.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
                Graphics.Blit(src, rt);
                _req = AsyncGPUReadback.Request(rt, 0, TextureFormat.RGBA32);
                _copyRt = rt; rt = null;
                _t0 = Time.realtimeSinceStartup;
                _copyPending = true;
                return null;
            }
            catch (Exception e) { return e.GetType().Name + ": " + e.Message; }
            finally { if (rt != null) RenderTexture.ReleaseTemporary(rt); }
        }

        /// <summary>The answered copy readback: its alpha; null + why on error, time-out or a wrong size. why starts with ", " on
        /// success when the rows had to be flipped to give the bytes of path 4.</summary>
        private static byte[] FromCopyReadback(out string why)
        {
            if (!_req.done) { why = "no answer within " + TimeoutSeconds + " s"; return null; }
            if (_req.hasError) { why = "error"; return null; }
            int w = _tex.width, h = _tex.height;
            byte[] raw = _req.GetData<byte>(0).ToArray();
            byte[] o = AlphaOfRgba32(raw, w * h);
            if (o == null) { why = "returned " + raw.Length + " bytes"; return null; }
            why = "";
            string so = ShaOnce(o);
            if (so != BlitCopySha256)
            {
                byte[] f = FlipRows(o, w, h);
                if (f != null && ShaOnce(f) == BlitCopySha256) { o = f; why = ", rows flipped to the synchronous copy's order"; }
            }
            return o;
        }

        private static void ReleaseCopy()
        {
            _copyPending = false;
            if (_copyRt != null) { try { RenderTexture.ReleaseTemporary(_copyRt); } catch (Exception) { } _copyRt = null; }
        }

        /// <summary>The rows in reverse order (row y -> row h - 1 - y); null for a wrong size.</summary>
        internal static byte[] FlipRows(byte[] a8, int w, int h)
        {
            if (a8 == null || w <= 0 || h <= 0 || a8.Length != w * h) return null;
            var o = new byte[a8.Length];
            for (int y = 0; y < h; y++) Buffer.BlockCopy(a8, y * w, o, (h - 1 - y) * w, w);
            return o;
        }

        private static void Fail(string why)
        {
            Failed = true;
            _tex = null;
            RtModule.Log("[shafts] the game's spot-light cookie could not be read or handed over (" + why + "): ray-traced lamp shafts off for this "
                         + "session; the game's own light shafts and the sun shafts stay");
        }

        /// <summary>The game's default spot cookie: the static one, else the renderer's field.</summary>
        private static Texture Find(VolumetricLightRenderer r, out string source)
        {
            Texture t = VolumetricLightRenderer.GetDefaultSpotCookie();
            if (t != null) { source = "VolumetricLightRenderer.GetDefaultSpotCookie() " + Describe(t); return t; }
            t = r != null ? r.DefaultSpotCookie : null;
            source = t != null ? "VolumetricLightRenderer.DefaultSpotCookie " + Describe(t) : "";
            return t;
        }

        private static string Describe(Texture t)
        {
            var t2 = t as Texture2D;
            return t2 != null ? "\"" + t2.name + "\" " + t2.format + " " + t2.mipmapCount + " mips" : "\"" + t.name + "\" " + t.GetType().Name;
        }

        /// <summary>A CPU-readable Texture2D: Alpha8 -> mip 0 bytes; other formats -> the alpha of mip 0.</summary>
        private static byte[] FromReadable(Texture2D t, out string path)
        {
            int n = t.width * t.height;
            if (t.format == TextureFormat.Alpha8)
            {
                path = "readable texture (Alpha8, raw)";
                return FirstBytes(t.GetPixelData<byte>(0).ToArray(), n);
            }
            path = "readable texture (" + t.format + ", alpha)";
            return AlphaOfColor32(t.GetPixels32(0), n);
        }

        /// <summary>The answered GPU readback: Alpha8 bytes, or the alpha of RGBA32; null + why on error, time-out or a wrong size.</summary>
        private static byte[] FromReadback(out string why)
        {
            if (!_req.done) { why = "no answer within " + TimeoutSeconds + " s"; return null; }
            if (_req.hasError) { why = "error"; return null; }
            byte[] raw = _req.GetData<byte>(0).ToArray();
            int n = _tex.width * _tex.height;
            byte[] o = _a8 ? FirstBytes(raw, n) : AlphaOfRgba32(raw, n);
            why = o == null ? "returned " + raw.Length + " bytes" : "";
            return o;
        }

        /// <summary>Synchronous copy: Blit into a temporary linear ARGB32 render texture, ReadPixels, the alpha. Releases everything.</summary>
        private static byte[] FromBlit(Texture src, out string path)
        {
            int w = src.width, h = src.height;
            RenderTexture prev = RenderTexture.active, rt = null;
            Texture2D cpu = null;
            try
            {
                rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
                Graphics.Blit(src, rt);
                RenderTexture.active = rt;
                cpu = new Texture2D(w, h, TextureFormat.RGBA32, false, true);
                cpu.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
                byte[] o = AlphaOfRgba32(cpu.GetRawTextureData(), w * h);
                path = "Blit + ReadPixels copy (ARGB32, alpha)";
                return o;
            }
            catch (Exception e) { path = "Blit + ReadPixels copy failed (" + e.GetType().Name + ": " + e.Message + ")"; return null; }
            finally
            {
                RenderTexture.active = prev;
                if (rt != null) RenderTexture.ReleaseTemporary(rt);
                if (cpu != null) UnityEngine.Object.Destroy(cpu);
            }
        }

        // ============================================================================================ pure functions (tests)
        /// <summary>null when RtSetShaftCookie accepts width x height with `bytes` bytes of FMT_A8, else the reason.</summary>
        internal static string ArgsProblem(int width, int height, int bytes)
        {
            if (width < 1 || height < 1 || width > MaxSize || height > MaxSize) return "size " + width + "x" + height + " outside 1.." + MaxSize;
            if (bytes != width * height) return bytes + " bytes for " + width + "x" + height + ", expected " + (width * height);
            return null;
        }

        /// <summary>The first n bytes (mip 0 of raw texture data), null when there are fewer.</summary>
        internal static byte[] FirstBytes(byte[] raw, int n)
        {
            if (raw == null || n < 1 || raw.Length < n) return null;
            if (raw.Length == n) return raw;
            var o = new byte[n];
            Buffer.BlockCopy(raw, 0, o, 0, n);
            return o;
        }

        /// <summary>The alpha bytes (every 4th, offset 3) of the first n RGBA32 texels; null when there are fewer.</summary>
        internal static byte[] AlphaOfRgba32(byte[] rgba, int n)
        {
            if (rgba == null || n < 1 || rgba.Length < n * 4) return null;
            var o = new byte[n];
            for (int i = 0; i < n; i++) o[i] = rgba[i * 4 + 3];
            return o;
        }

        /// <summary>The alpha of the first n Color32 texels; null when there are fewer.</summary>
        internal static byte[] AlphaOfColor32(Color32[] px, int n)
        {
            if (px == null || n < 1 || px.Length < n) return null;
            var o = new byte[n];
            for (int i = 0; i < n; i++) o[i] = px[i].a;
            return o;
        }

        /// <summary>A pending readback is given up after TimeoutSeconds (unscaled).</summary>
        internal static bool TimedOut(float start, float now) => now - start >= TimeoutSeconds;

        /// <summary>"(= the reference cookie)" or "(NOT the reference cookie &lt;ref&gt;)".</summary>
        internal static string RefNote(string sha) =>
            sha == ReferenceSha256 ? "(= the reference cookie)" : "(NOT the reference cookie " + ReferenceSha256 + ")";

        /// <summary>sha256 of the bytes handed over, lower-case hex.</summary>
        internal static string Sha(byte[] data)
        {
            // one SHA256Managed kept (SHA256.Create looked the algorithm up by name every call); main thread only
            if (_sha == null) _sha = new SHA256Managed();
            byte[] d = _sha.ComputeHash(data ?? new byte[0]);
            var sb = new System.Text.StringBuilder(64);
            foreach (byte x in d) sb.Append(x.ToString("x2"));
            return sb.ToString();
        }
        private static SHA256 _sha;

        /// Sha, remembered for the last buffer hashed (the hand-over asks again for the bytes the readback step hashed).
        internal static string ShaOnce(byte[] data)
        {
            if (data != null && ReferenceEquals(data, _shaBytes)) return _shaOfBytes;
            string s = Sha(data);
            _shaBytes = data; _shaOfBytes = s;
            return s;
        }
    }
}
