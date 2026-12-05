// RtSsao.cs - 1.5.3 (RAINSTAB) "Replace game SSAO": while ray-traced corner shading draws (RT GI + AO on, "AO strength" > 0),
// the game's own SSAO (the FPS camera's HBAO image effect and, at its two highest SSAO modes, the cinematic AmbientOcclusion)
// is switched off; the player's SSAO choice comes back when ray tracing stops (pause, raid end, setting off).
//
// Why (1.5.3 testing, Customs in overcast rain): the dark areas under vehicles and in corners grew and shrank while moving, and
// "AO strength" 0 did not change them. Causes:
//   - HBAO is screen-space: its radius is in world units (0.5 / 1 m at FastestPerformance / FastPerformance) but capped at
//     maxRadiusPixels 64 (HBAO_Core.ApplyPreset; the game's presets), so from about 14 m (1 m radius, 2293x960, ~56 deg vertical
//     FOV: focal ~900 px) inward its dark zone shrinks in world size as the camera comes closer (0.35 m at 5 m) and grows again
//     when it moves away, and it only sees what is on screen. Our AO is ray traced in world space and does not change with
//     the view. With no direct sun (overcast) the ambient term is the whole picture, so this is what stands out.
//   - With HBAO on, RT AO uses "AO strength with game SSAO" (0.5), not "AO strength", so AO strength 0 changed
//     nothing (log: "[frame] the game's SSAO (HBAO) is on: RT AO strength = 'AO strength with game SSAO' 0.5").
// With HBAO off (RtNotices.HbaoOn false) RtPresets.AoStrengthNow already picks "AO strength" (1 by default).
// CameraManager.SetSSAO(ESSAOMode) sets _hbao.enabled = mode > Off and _ambientOcclusion.enabled = mode > FastPerformance
// (decompiled); a postfix records the player's choice and keeps both off while we replace them.
// Main thread only; no allocation on a steady frame (log lines only on changes).
using System;
using BepInEx.Configuration;
using EFT.CameraControl;
using EFT.Settings.Graphics;
using HarmonyLib;
using UnityEngine;

namespace ToastRT
{
    internal static class RtSsao
    {
        internal static ConfigEntry<bool> Replace;
        private static HBAO _hbao;
        private static Behaviour _cine;   // UnityStandardAssets.CinematicEffects.AmbientOcclusion (firstpass assembly: looked up by name)
        private static Camera _cam;
        private static bool _suppressing, _userHbao, _userCine;

        internal static void Bind(ConfigFile c)
        {
            Replace = c.Bind(RtConfig.S1, "Replace game SSAO", true, new ConfigDescription(
                // RtSsao: HBAO (+ cinematic AO) off while RT GI + AO draws with AO strength > 0; the player's choice comes back after
                "Turns the game's own SSAO off while ray-traced corner shading is on. The game's SSAO is screen-based: its dark areas " +
                "under vehicles and in corners grow and shrink as you move. Ray-traced shading stays put. " +
                "Your SSAO setting comes back when ray tracing is off. Leave on.", null,
                new Redstone.ConfigurationManagerAttributes { Order = 949 }));
        }

        /// Pure (offline test): replace this frame? Setting on, RT GI (which carries the AO) drawing, RT AO strength above 0.
        internal static bool Wanted(bool setting, bool giDrawing, float aoStrength) => setting && giDrawing && aoStrength > 0f;

        /// CameraManager.SetSSAO postfix: the player's choice (also while we replace it).
        private static void SetSsaoPostfix(CameraManager __instance, ESSAOMode ssaoMode)
        {
            try
            {
                _userHbao = ssaoMode > ESSAOMode.Off; _userCine = ssaoMode > ESSAOMode.FastPerformance;
                if (!_suppressing) return;
                if (__instance != null && __instance._hbao != null) __instance._hbao.enabled = false;
                if (_cine != null) _cine.enabled = false;
            }
            catch (Exception) { }
        }

        internal static void Install(Harmony h, Action<string> warn)
        {
            try
            {
                var m = AccessTools.DeclaredMethod(typeof(CameraManager), nameof(CameraManager.SetSSAO), new[] { typeof(ESSAOMode) });
                if (m == null) throw new MissingMethodException("CameraManager.SetSSAO(ESSAOMode)");
                h.Patch(m, postfix: new HarmonyMethod(typeof(RtSsao), nameof(SetSsaoPostfix)));
            }
            catch (Exception e) { warn("[ssao] CameraManager.SetSSAO postfix not installed (" + e.Message + "): 'Replace game SSAO' still switches SSAO off, a change of the game's SSAO setting during a raid is not seen"); }
        }

        /// Every drawing frame (RtFrame, after the camera checks). want = RT GI + AO draws on this camera.
        internal static void Tick(Camera cam, bool giDrawing)
        {
            bool want = Wanted(Replace == null || Replace.Value, giDrawing, RtConfig.AoStrength != null ? RtConfig.AoStrength.Value : 1f);
            if (!ReferenceEquals(cam, _cam))
            {
                if (_suppressing) Restore("camera changed");
                _cam = cam;
                _hbao = cam != null ? cam.GetComponent<HBAO>() : null;
                _cine = cam != null ? cam.GetComponent("AmbientOcclusion") as Behaviour : null;
            }
            if (_hbao == null && _cine == null) return;
            if (want && !_suppressing)
            {
                _userHbao = _hbao != null && _hbao.enabled; _userCine = _cine != null && _cine.enabled;
                _suppressing = true;
                if (_hbao != null) _hbao.enabled = false;
                if (_cine != null) _cine.enabled = false;
                RtModule.Log("[ssao] game SSAO switched off while ray-traced corner shading draws (player's SSAO: " + (_userHbao ? "on" : "off")
                             + "); RT AO strength = 'AO strength' " + (RtConfig.AoStrength != null ? RtConfig.AoStrength.Value.ToString("0.##") : "1"));
            }
            else if (!want && _suppressing) Restore("not replaced now");
            else if (want)
            {
                if (_hbao != null && _hbao.enabled) _hbao.enabled = false;   // something else switched it on again
                if (_cine != null && _cine.enabled) _cine.enabled = false;
            }
        }

        /// The player's SSAO back (RtFrame.Off, setting off, AO strength 0). Never throws.
        internal static void Restore(string why)
        {
            if (!_suppressing) return;
            _suppressing = false;
            try
            {
                if (_hbao != null) _hbao.enabled = _userHbao;
                if (_cine != null) _cine.enabled = _userCine;
            }
            catch (Exception) { }
            RtModule.Log("[ssao] game SSAO back to the player's setting (" + (_userHbao ? "on" : "off") + "; " + why + ")");
        }
    }
}
