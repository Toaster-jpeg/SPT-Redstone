// LookDebug.cs - look test tools. Test tools only:
// nothing here is on by default and nothing changes the picture unless a test setting asks for it.
//   Capture extras (with RtCapture): every frame capture also writes final.png (the finished picture as on screen: after the
//      game's post effects, FSR 4 and the HUD, frame generation's generated frames excluded) and state.json (LookState.Collect +
//      Prism's adapted exposure + the sun cookie statistics) into the capture folder; capture.json gets the state at arm time under
//      "look". "Capture preset" = Compact records 2 frames instead of "Capture frames".
//   Test pins ("RT: Test", "Test: condition" ...): hour (WeatherController.WeatherDebug.Date + SetDebugDate, re-applied every
//      frame; the raid clock resumes as if never pinned; the sky (TOD_Sky.Cycle) on the game's own sky date
//      TOD_Time.GetTaxonomyTodSkyDate, not the game's calendar date, so a pinned hour has the natural sun), weather (WeatherDebug
//      clouds / fog / rain / wind (raid wind direction kept), re-applied every frame;
//      fog "the raid's" keeps the map's own haze on TOD maps: the game's debug branch would otherwise write the weather fog into
//      TOD_Scattering.GlobalDensity, LookState header), exposure (EnvironmentManager.PrismExposureSpeed 0 = Prism's 1x1
//      adaptation frozen, PrismExposureOffset held: written in Camera.onPreRender, after EnvironmentManager.Update, before Prism
//      reads them). Six standard conditions (D1, D2, N1, F1; plus P1 / B1 for the cloud cookie) or Custom.
//      Refused while another human player is in the raid (Fika): the weather and the clock feed the host's bots; a solo raid or
//      a solo raid on a headless host is fine. Client-side visuals otherwise. Humans = IsHuman (bots on a Fika client
//      have no AIData, so IsAI alone counted them).
//   Blind A/B ("A/B: key", unbound by default): applies "A/B: set A" / "A/B: set B" (Section/Key=Value; ...) as label 1 / 2 in a
//      random hidden order, shows 1, 2, 1, 2 for "A/B: seconds per view" each with Prism exposure pinned (unless "A/B: pin exposure"
//      is off), grabs 1.png / 2.png, then takes the vote: 1 / 2 = "this one looked more real", 0 = "something broke", nothing =
//      "same" (number row or keypad; the keypad avoids the game's weapon keys). Writes BepInEx/SPT-Redstone-captures/ab-<stamp>-<map>/
//      {1.png, 2.png, state.json, vote.json} and one line in ab-votes.jsonl; restores every setting it touched (and the quality preset
//      if a set row made it Custom). The label-to-set map is only in the files.
//   S4 diagnostics: once per raid, 5 s after the raid starts, "[look] S4 <map> <topic>: {json}" lines (tod, weather, fog,
//      clouds, post, wet + sky SH, season) and the async ones (cookie statistics, sky cube faces). Kill switch "Look diagnostics".
// Called from RtCapture.Bind (Bind) and RtCapture.Tick (Tick, every frame, before the capture trigger). Never throws into RtModule:
// an error logs once and stops these tools only. Idle cost: a few config reads and one key test per frame, no allocation.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using BepInEx;
using BepInEx.Configuration;
using Comfort.Common;
using EFT;
using EFT.EnvironmentEffect;
using EFT.Weather;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

namespace ToastRT
{
    internal enum CapturePreset { Full, Compact }

    internal static class LookDebug
    {
        internal const string Sec = Redstone.Sections.Rt + "Test";   // "RT: Test" (F12 group: ray tracing debug)
        internal const string KCondition = "Test: condition", KHour = "Test: hour", KClouds = "Test: clouds", KFog = "Test: fog",
                              KRain = "Test: rain", KWind = "Test: wind", KPinExposure = "Test: pin exposure", KAbKey = "A/B: key", KSetA = "A/B: set A", KSetB = "A/B: set B",
                              KAbSeconds = "A/B: seconds per view", KAbPin = "A/B: pin exposure", KAbPictures = "A/B: pictures", KDiag = "Look diagnostics";
        internal const int CompactFrames = 2;
        private const float VoteSeconds = 8f, DiagDelay = 5f, SettledDelay = 8f, GateEvery = 1f, StateTimeout = 10f, NoticeWait = 5f;

        internal static ConfigEntry<TestCondition> Condition;
        internal static ConfigEntry<float> Hour, Clouds, Fog, Rain, Wind, AbSeconds;
        internal static ConfigEntry<bool> PinExposureCfg, AbPin, AbPictures, Diag;
        internal static ConfigEntry<KeyboardShortcut> AbKey;
        internal static ConfigEntry<string> SetA, SetB;

        /// <summary>Prism's exposure is held by a pin this frame (for other packages that rewrite Prism's speed: keep it 0 then).</summary>
        internal static bool ExposurePinned => _expOn;

        private static bool _dead;
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private static ConfigDescription D(string text, int order, AcceptableValueBase range = null) =>
            new ConfigDescription(text, range, new Redstone.ConfigurationManagerAttributes { Order = order, IsAdvanced = true });

        /// <summary>Called by RtCapture.Bind. Idempotent. Every row is a test setting: advanced, off / empty by default.</summary>
        internal static void Bind(ConfigFile c)
        {
            Condition = c.Bind(Sec, KCondition, TestCondition.Off, D(
                "For picture tests on your screen only: holds a standard time and weather (D1 10:00 clear, D2 18:30 low sun, N1 23:30 night, " +
                "F1 fog, P1 partly cloudy, B1 broken clouds) or the Custom values below. Off = the raid's own time and weather. Only works " +
                "while you are the only player in the raid.", 301));
            Hour = c.Bind(Sec, KHour, -1f, D("Custom condition: the hour to hold (0-24). Below 0 = the raid's own clock.", 300, new AcceptableValueRange<float>(-1f, 24f)));
            Clouds = c.Bind(Sec, KClouds, -2f, D("Custom condition: clouds from -1 (clear) to 1 (overcast). Below -1 = the raid's clouds.", 299, new AcceptableValueRange<float>(-2f, 1f)));
            Fog = c.Bind(Sec, KFog, -1f, D("Custom condition: weather fog (0.004 none, 0.015 faint, 0.035 fog, 0.075 heavy). Below 0 = the raid's fog with the " +
                                           "map's own haze kept as the game shows it.", 298, new AcceptableValueRange<float>(-1f, 0.255f)));
            Rain = c.Bind(Sec, KRain, -1f, D("Custom condition: rain from 0 to 1. Below 0 = the raid's rain.", 297, new AcceptableValueRange<float>(-1f, 1f)));
            Wind = c.Bind(Sec, KWind, -1f, D("Custom condition: wind strength in the game's units (raids use about 0-10; foliage, rain and clouds follow it), " +
                                             "from the raid's direction. Below 0 = the raid's wind.", 296, new AcceptableValueRange<float>(-1f, 20f)));
            PinExposureCfg = c.Bind(Sec, KPinExposure, false, D(
                "For picture tests: holds the game's eye adaptation (exposure) at its current value, so a change of lighting is seen " +
                "without the picture brightening or darkening in reply. Only works while you are the only player in the raid.", 295));
            AbKey = c.Bind(Sec, KAbKey, KeyboardShortcut.Empty, D(
                "For picture tests: a key for the blind comparison. Press it standing still: the picture switches between set A and set B " +
                "shown as '1' and '2' (which is which stays hidden), then press 1 or 2 (keypad) for the one that looked more real, 0 if " +
                "something looked broken, nothing if they looked the same. Not set by default.", 294));
            SetA = c.Bind(Sec, KSetA, "", D("Blind comparison: the settings of set A, e.g. 'Game match=1; RT: 6. Lamps/Lamp strength=1.2'. Settings that apply " +
                                            "only at the next raid are not suitable. Empty = your current settings.", 293));
            SetB = c.Bind(Sec, KSetB, "", D("Blind comparison: the settings of set B, written like set A.", 292));
            AbSeconds = c.Bind(Sec, KAbSeconds, 2f, D("Blind comparison: how long each picture is shown (1, 2, 1, 2).", 291, new AcceptableValueRange<float>(0.5f, 10f)));
            AbPin = c.Bind(Sec, KAbPin, true, D("Blind comparison: hold the exposure while the two sets are shown (off = the eye adaptation reacts as in play).", 290));
            AbPictures = c.Bind(Sec, KAbPictures, true, D("Blind comparison: save a picture of each set next to the vote.", 289));
            Diag = c.Bind(Sec, KDiag, true, D("Writes a few lines about the game's sky, fog, clouds and camera effects to the log once per raid, " +
                                               "for picture tuning. No effect on the picture.", 288));
        }

        // ------------------------------------------------------------------ per frame (RtCapture.Tick)
        internal static void Tick()
        {
            if (_dead || Condition == null) return;
            try { TickInner(); }
            catch (Exception e)
            {
                _dead = true;
                try { StopAllPins(); AbAbort("error"); } catch (Exception) { }
                RtModule.Log("[look] test tools stopped after an error (ray tracing is not affected): " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static string _map = "";
        private static float _raidSeenAt = -1f;
        private static bool _diagDone;

        private static void TickInner()
        {
            string map = RtScene.Map ?? "";
            if (map != _map)
            {
                StopAllPins();
                if (_ab != null) AbAbort("the raid ended or the map changed");
                _map = map; _diagDone = false; _raidSeenAt = -1f; _gateAt = -100f; _gateWhy = null; _gateTold = false;
            }
            PinsTick();
            AbTick();
            JobsTick();
            if (map.Length > 0 && !_diagDone && Diag.Value)
            {
                if (_raidSeenAt < 0f) { if (RtScene.RaidStarted()) _raidSeenAt = Time.unscaledTime; }
                else if (Time.unscaledTime - _raidSeenAt >= DiagDelay) { _diagDone = true; S4Lines("raid start"); }
            }
            if (_settledAt > 0f && Time.unscaledTime >= _settledAt) { _settledAt = -1f; S4Lines("test condition " + _condName + " held for " + SettledDelay.ToString("0", Inv) + " s"); }
        }

        // ------------------------------------------------------------------ test pins
        private static bool _hourOn, _wxOn, _expOn, _keepHaze, _hooked, _gateTold;
        private static float _gateAt = -100f, _settledAt = -1f;
        private static string _gateWhy, _condName = "";
        private static bool _haveLast; private static TestCondition _lastCond; private static float _lastH, _lastC, _lastF, _lastR, _lastW; private static bool _lastE;
        private static DateTime _gameAtPin, _skyDay; private static float _realAtPin; private static double _factorAtPin;
        private static float _fog0, _clouds0, _rain0, _wind0, _haze0 = -1f, _grey0;
        private static WeatherDebug.Direction _windDir0 = WeatherDebug.Direction.North;
        private static int _expFrame = -1;
        private static float _wantHour, _wantClouds, _wantFog, _wantRain, _wantWind = -1f;
        private static int _abExposureHold;   // > 0 while an A/B holds the exposure
        private static readonly Camera.CameraCallback PreRender = OnPreRender;

        /// <summary>null = pins may act now; else why not (cached for a second).</summary>
        private static string Gate()
        {
            float now = Time.unscaledTime;
            if (now - _gateAt < GateEvery) return _gateWhy;
            _gateAt = now;
            _gateWhy = GateNow();
            return _gateWhy;
        }

        private static string GateNow()
        {
            if (string.IsNullOrEmpty(RtScene.Map)) return "not in a raid";
            if (!Singleton<GameWorld>.Instantiated || Singleton<GameWorld>.Instance == null) return "no game world";
            int humans = 0;
            foreach (IPlayer p in Singleton<GameWorld>.Instance.RegisteredPlayers)
                if (IsHuman(p)) humans++;   // not !p.IsAI: on a Fika client every bot would count
            if (humans > 1) return humans + " human players are in the raid: the test pins work only when you are alone in the raid (Fika)";
            return null;
        }

        /// <summary>A real person's player. IsAI alone is wrong on a Fika client: Player.IsAI = AIData?.IsAI, and a
        /// bot has AIData only where its brain runs (the host), so every bot there reads IsAI false. Game / server facts instead:
        /// our own player (IsYourPlayer); a host-side bot (IsAI); otherwise the profile: SPT gives every account profile (PMC and
        /// scav) an account id (aid > 0) and a registration date, every bot aid 0 and RegistrationDate 0 (BotGenerator.AddIdsToBot,
        /// bots/base.json); both travel in the game's profile descriptor. A headless host's own profile (member category UnitTest)
        /// is not a person. Unknown (no profile yet) counts as not human.</summary>
        internal static bool IsHuman(IPlayer p)
        {
            if (p == null) return false;
            try
            {
                if (p.IsYourPlayer) return true;
                if (p.IsAI) return false;
                Profile pr = p.Profile;
                ProfileInfo info = pr?.Info;
                return info != null && HumanProfile((int)info.MemberCategory, info.RegistrationDate, pr.AccountId);
            }
            catch (Exception) { return false; }
        }
        /// <summary>The profile half of IsHuman (pure).</summary>
        internal static bool HumanProfile(int memberCategory, int registrationDate, string accountId)
        {
            if ((memberCategory & (int)EMemberCategory.UnitTest) != 0) return false;   // a Fika headless host's profile
            return registrationDate > 0 || (!string.IsNullOrEmpty(accountId) && accountId != "0");
        }

        private static void PinsTick()
        {
            TestCondition cond = Condition.Value;
            bool any = cond != TestCondition.Off || PinExposureCfg.Value || _abExposureHold > 0;
            if (!any) { if (_hourOn || _wxOn || _expOn) StopAllPins(); _haveLast = false; return; }
            string why = Gate();
            if (why != null)
            {
                if (_hourOn || _wxOn || _expOn) StopAllPins();
                if (!_gateTold) { _gateTold = true; RtModule.Log("[look] test pins not applied: " + why); Redstone.Notices.Once("rt.look.gate." + _map + "." + Time.frameCount, "SPT-Redstone: test pins off: " + why); }
                return;
            }
            _gateTold = false;
            float hour = -1f, clouds = -2f, fog = -1f, rain = -1f, wind = -1f;
            if (cond == TestCondition.Custom) { hour = Hour.Value; clouds = Clouds.Value; fog = Fog.Value; rain = Rain.Value; wind = Wind.Value; }
            else if (cond != TestCondition.Off) LookMath.Condition(cond, out hour, out clouds, out fog, out rain);
            bool wantHour = hour >= 0f, wantWx = clouds >= -1f || fog >= 0f || rain >= 0f || wind >= 0f, wantExp = PinExposureCfg.Value || _abExposureHold > 0;
            WeatherController wc = WeatherController.Instance;
            if (wantHour) HourOn(wc, hour); else if (_hourOn) HourOff(wc);
            if (wantWx) WeatherOn(wc, clouds, fog, rain, wind); else if (_wxOn) WeatherOff(wc);
            if (wantExp) { if (!_expOn) ExposureOn(); } else if (_expOn) ExposureOff();
            HookPreRender(_expOn || (_wxOn && _keepHaze));
            if (!_haveLast || cond != _lastCond || hour != _lastH || clouds != _lastC || fog != _lastF || rain != _lastR || wind != _lastW || wantExp != _lastE)   // no allocation on a steady frame
            {
                _haveLast = true; _lastCond = cond; _lastH = hour; _lastC = clouds; _lastF = fog; _lastR = rain; _lastW = wind; _lastE = wantExp;
                _condName = cond.ToString();
                string line = "[look] test pins: condition " + cond + ", hour " + (wantHour ? hour.ToString("0.00", Inv) : "raid") +
                              ", clouds " + (clouds >= -1f ? clouds.ToString("0.00", Inv) : "raid") + ", fog " + (fog >= 0f ? fog.ToString("0.0000", Inv) : "raid (map haze kept)") +
                              ", rain " + (rain >= 0f ? rain.ToString("0.00", Inv) : "raid") + ", exposure " + (wantExp ? "held" + (_abExposureHold > 0 && !PinExposureCfg.Value ? " (blind comparison)" : "") : "free") +
                              ", wind " + (wind >= 0f ? wind.ToString("0.00", Inv) + " m/s" : "raid") +   // after exposure: lab.py's PINS pattern reads up to it
                              (RtConfig.TestClearWeather != null && (RtConfig.TestClearWeather.Value || (RtConfig.TestForceRain != null && RtConfig.TestForceRain.Value)) ? "; NOTE: 'Test: clear weather' / 'Test: force rain' are on and override the weather pin" : "");
                RtModule.Log(line);
                if (cond != TestCondition.Off) { Redstone.Notices.Once("rt.look.cond." + cond + "." + Time.frameCount, "SPT-Redstone test condition: " + cond + " held (your screen only)"); _settledAt = Time.unscaledTime + SettledDelay; }
            }
        }

        private static void HourOn(WeatherController wc, float hour)
        {
            ITODSky sky = TODSkyProvider.IsAvailable ? TODSkyProvider.Instance : null;
            GameDateTime gdt = sky != null && sky.CurrentTime != null ? sky.CurrentTime.GameDateTime : null;
            if (wc == null || wc.WeatherDebug == null || sky == null) return;
            DateTime now = gdt != null ? gdt.Calculate() : sky.Cycle.DateTime;
            if (!_hourOn)
            {
                _hourOn = true;
                _gameAtPin = now; _realAtPin = Time.realtimeSinceStartup;
                _factorAtPin = gdt != null ? gdt.TimeFactor * gdt.TimeFactorMod : 0.0;
                _skyDay = SkyDay(sky);
                RtModule.Log("[look] hour pin on: raid clock " + now.ToString("HH:mm:ss", Inv) + " (factor " + _factorAtPin.ToString("0.###", Inv) + (gdt != null && gdt.Locked ? ", clock LOCKED: the pin may not hold" : "") +
                             "), sky date " + _skyDay.ToString("yyyy-MM-dd", Inv) + " (game date " + now.ToString("yyyy-MM-dd", Inv) + ")");
            }
            _wantHour = hour;
            if (wc.WeatherDebug.Date == null) wc.WeatherDebug.Date = new TOD_CycleParameters();
            wc.WeatherDebug.Date.DateTime = LookMath.PinnedDate(now, hour);   // the raid clock (GameDateTime) keeps the game date
            wc.SetDebugDate();
            sky.Cycle.DateTime = LookMath.PinnedDate(_skyDay, hour);           // the sky on its own date, as TOD_Time does
        }

        /// <summary>The date the natural sky runs on. TOD_Time.Start caches GetTaxonomyTodSkyDate() (GlobalConfiguration
        /// .TODSkyDate, "08-01-2018" in SPT's globals) and every FixedUpdate writes Cycle.DateTime = GameDateTime.CalculateTaxonomyDate
        /// (that date + the game's hour), so the sun never follows the game's calendar date. SetDebugDate alone puts the sky on the
        /// game date (December: a winter sun). Same game method, same parse; without a TOD_Time the sky's own current date.</summary>
        private static DateTime SkyDay(ITODSky sky)
        {
            try { if (sky.CurrentTime != null) return sky.CurrentTime.GetTaxonomyTodSkyDate().Date; }
            catch (Exception) { }
            return sky.Cycle.DateTime.Date;
        }

        private static void HourOff(WeatherController wc)
        {
            _hourOn = false;
            try
            {
                if (wc == null || wc.WeatherDebug == null) return;
                DateTime back = LookMath.ResumeDate(_gameAtPin, Time.realtimeSinceStartup - _realAtPin, _factorAtPin);
                wc.WeatherDebug.Date.DateTime = back;
                wc.SetDebugDate();
                ITODSky sky = TODSkyProvider.IsAvailable ? TODSkyProvider.Instance : null;
                if (sky != null && sky.Cycle != null) sky.Cycle.DateTime = LookMath.PinnedDate(_skyDay, (float)back.TimeOfDay.TotalHours);   // no frame on the game date
                RtModule.Log("[look] hour pin off: raid clock back to " + back.ToString("HH:mm:ss", Inv));
            }
            catch (Exception e) { RtModule.Log("[look] hour pin off: clock not restored: " + e.Message); }
        }

        private static void WeatherOn(WeatherController wc, float clouds, float fog, float rain, float wind)
        {
            if (wc == null || wc.WeatherDebug == null) return;
            WeatherDebug d = wc.WeatherDebug;
            if (!_wxOn)
            {
                _wxOn = true;
                IWeatherCurve c = wc.WeatherCurve;   // the raid's curve while the override is off
                _fog0 = c.Fog; _clouds0 = c.Cloudiness; _rain0 = c.Rain;
                Vector2 w0 = c.Wind; _wind0 = w0.magnitude; _windDir0 = (WeatherDebug.Direction)LookMath.WindDirection(w0.x, w0.y);
                TOD_Scattering ts = MainScattering();
                _haze0 = ts != null ? ts.GlobalDensity : -1f;
                if (!d.Enabled) d.CopyParams(c);
                RtModule.Log("[look] weather pin on: raid clouds " + F(_clouds0) + ", fog " + F(_fog0) + ", rain " + F(_rain0) + ", wind " + F(_wind0) + " " + _windDir0 + ", map haze (TOD GlobalDensity) " + (_haze0 < 0f ? "none" : F(_haze0)));
            }
            _keepHaze = fog < 0f;
            _wantClouds = clouds; _wantFog = fog; _wantRain = rain; _wantWind = wind;
            d.Enabled = true;
            d.CloudDensity = clouds >= -1f ? clouds : _clouds0;
            d.Fog = fog >= 0f ? fog : _fog0;
            d.Rain = rain >= 0f ? rain : _rain0;
            d.WindMagnitude = wind >= 0f ? wind : _wind0;   // the raid's direction kept (CopyParams would turn it North)
            d.WindDirection = _windDir0;
            d.LightningThunderProbability = 0f;
        }

        private static void WeatherOff(WeatherController wc)
        {
            _wxOn = false; _keepHaze = false;
            try
            {
                if (wc != null && wc.WeatherDebug != null) wc.WeatherDebug.Enabled = false;
                TOD_Scattering ts = MainScattering();
                if (ts != null && _haze0 >= 0f) ts.GlobalDensity = _haze0;   // the game writes it only in its debug branch: put the map's value back
                RtModule.Log("[look] weather pin off: the raid's weather is back");
            }
            catch (Exception e) { RtModule.Log("[look] weather pin off: " + e.Message); }
        }

        private static void ExposureOn()
        {
            EnvironmentManager em = EnvironmentManager.Instance;
            if (em == null) return;
            _expOn = true;
            _grey0 = em.PrismExposureOffset;
            RtModule.Log("[look] exposure pin on: Prism adaptation frozen, middle grey held at " + F(_grey0) + " (" + em.Environment + ")");
        }

        private static void ExposureOff()
        {
            _expOn = false;
            RtModule.Log("[look] exposure pin off: the eye adaptation follows the picture again");
        }

        private static void StopAllPins()
        {
            WeatherController wc = null;
            try { wc = WeatherController.Instance; } catch (Exception) { }
            if (_hourOn) HourOff(wc);
            if (_wxOn) WeatherOff(wc);
            if (_expOn) ExposureOff();
            HookPreRender(false);
            _haveLast = false;
        }

        private static void HookPreRender(bool on)
        {
            if (on == _hooked) return;
            _hooked = on;
            if (on) Camera.onPreRender += PreRender; else Camera.onPreRender -= PreRender;
        }

        /// <summary>After every Update / LateUpdate of the frame (EnvironmentManager.Update, WeatherController.LateUpdate), before
        /// the camera's image effects read the values.</summary>
        private static void OnPreRender(Camera cam)
        {
            try
            {
                int f = Time.frameCount;
                if (_expOn && _expFrame != f)
                {
                    _expFrame = f;
                    EnvironmentManager em = EnvironmentManager.Instance;
                    if (em != null) { em.PrismExposureSpeed = 0f; em.PrismExposureOffset = _grey0; }
                }
                if (_wxOn && _keepHaze && _haze0 >= 0f && cam != null)
                {
                    TOD_Scattering ts = cam.GetComponent<TOD_Scattering>();   // the FPS camera and the optic camera each have one
                    if (ts != null) ts.GlobalDensity = _haze0;
                }
            }
            catch (Exception) { }
        }

        private static TOD_Scattering MainScattering()
        {
            Camera cam = LookState.MainCam();
            return cam != null ? cam.GetComponent<TOD_Scattering>() : null;
        }

        /// <summary>"pins" object of state.json.</summary>
        internal static void PinsJson(Jw w)
        {
            w.S("condition", Condition != null ? Condition.Value.ToString() : "");
            w.B("hour_pinned", _hourOn); if (_hourOn) w.N("hour", _wantHour);
            w.B("weather_pinned", _wxOn);
            if (_wxOn)
            {
                w.N("clouds", _wantClouds >= -1f ? _wantClouds : _clouds0); w.N("fog", _wantFog >= 0f ? _wantFog : _fog0); w.N("rain", _wantRain >= 0f ? _wantRain : _rain0); w.N("wind", _wantWind >= 0f ? _wantWind : _wind0);
                w.B("map_haze_kept", _keepHaze); if (_keepHaze) w.N("map_haze", _haze0);
            }
            w.B("exposure_pinned", _expOn); if (_expOn) w.N("held_middle_grey", _grey0);
            w.S("gate", _gateWhy ?? "");
        }

        private static string F(float v) => v.ToString("0.####", Inv);

        // ------------------------------------------------------------------ S4 diagnostic lines
        private static void S4Lines(string why)
        {
            string map = string.IsNullOrEmpty(RtScene.Map) ? "menu" : RtScene.Map;
            string head = "[look] S4 " + map + " ";
            RtModule.Log(head + "(" + why + "): one-time lines of the game's sky, fog, clouds and camera effects for picture tuning (log only)");
            Line(head + "tod: ", LookState.Tod);
            Line(head + "weather: ", LookState.Weather);
            Camera cam = LookState.MainCam();
            Line(head + "fog: ", w => LookState.Fog(w, cam));
            Line(head + "clouds: ", LookState.Clouds);
            Line(head + "prism: ", w => LookState.Prism(w, cam));
            Line(head + "post: ", w => { LookState.Post(w, cam); w.Obj("game_settings"); LookState.GameSettings(w); w.End(); });
            Line(head + "wet: ", LookState.Wet);
            Line(head + "sky_sh: ", LookState.Sh);
            Line(head + "season: ", w => { LookState.Season(w); w.Obj("pins"); PinsJson(w); w.End(); });
            LookState.ReadCookie(js => RtModule.Log(head + "cookie: " + js));
            LookState.ReadCube(js => RtModule.Log(head + "sky_cube: " + js));
            LookState.ReadAdaptation((a, k, err) => RtModule.Log(head + "exposure: {\"adapted\":" + LookMath.Num(a) + ",\"factor\":" + LookMath.Num(k) + (err.Length > 0 ? ",\"error\":" + RtCapture.Js(err) : "") + "}"));
        }

        private static void Line(string head, Action<Jw> f)
        {
            var w = new Jw(new StringBuilder(1024));
            w.Begin();
            LookState.Guard(w, () => f(w));
            w.End();
            RtModule.Log(head + w);
        }

        // ------------------------------------------------------------------ capture extras (RtCapture)
        /// <summary>RtCapture.Arm: the frames to record (Compact preset = 2).</summary>
        internal static int CaptureFrames(int configured) => RtCapture.Preset != null && RtCapture.Preset.Value == CapturePreset.Compact ? CompactFrames : configured;

        /// <summary>RtCapture.HostJson: the "look" object of capture.json (preset + the whole state at arm time). Never throws.</summary>
        internal static string ArmJson()
        {
            try
            {
                string preset = RtCapture.Preset != null ? RtCapture.Preset.Value.ToString() : "Full";
                return "{\"capture_preset\":" + RtCapture.Js(preset) + ",\"side_files\":[\"state.json\",\"final.png\"],\"state_at_arm\":" + LookState.Collect("capture armed") + "}";
            }
            catch (Exception e) { return "{\"error\":" + RtCapture.Js(e.GetType().Name + ": " + e.Message) + "}"; }
        }

        /// <summary>RtCapture.Poll, first time the native side records (or is past recording): final.png of this frame + state.json.</summary>
        internal static void CaptureRecording(string folder, int framesRecorded, int nativeState)
        {
            try
            {
                if (_dead || string.IsNullOrEmpty(folder)) return;
                var job = new StateJob(Path.Combine(folder, "state.json"), "capture recording (native state " + nativeState + ", " + framesRecorded + " frame(s) recorded)");
                job.Png = Path.Combine(folder, "final.png");
                Start(job);
            }
            catch (Exception e) { RtModule.Log("[look] capture extras not written: " + e.GetType().Name + ": " + e.Message); }
        }

        // ------------------------------------------------------------------ state jobs (sync state + picture + readbacks -> file)
        private sealed class StateJob
        {
            internal readonly string Path, Why;
            internal string Png, Sync, PngInfo, Cookie;
            internal float Adapted = -2f, Factor = -2f; internal string AdaptErr = "";
            internal bool PngDone = true, CookieDone;
            internal float Started;
            internal int Frame;
            internal StateJob(string path, string why) { Path = path; Why = why; }
            internal bool Complete => PngDone && CookieDone && Adapted > -2f;
        }

        private static readonly List<StateJob> _jobs = new List<StateJob>();

        private static void Start(StateJob job)
        {
            job.Started = Time.unscaledTime;
            job.Frame = Time.frameCount;
            job.Sync = LookState.Collect(job.Why);
            _jobs.Add(job);
            if (job.Png != null) { job.PngDone = false; LookRunner.Grab(job.Png, info => { job.PngInfo = info; job.PngDone = true; }); }
            LookState.ReadAdaptation((a, k, err) => { job.Adapted = a; job.Factor = k; job.AdaptErr = err ?? ""; });
            LookState.ReadCookie(js => { job.Cookie = js; job.CookieDone = true; });
        }

        private static void JobsTick()
        {
            if (_jobs.Count == 0) return;
            float now = Time.unscaledTime;
            for (int i = _jobs.Count - 1; i >= 0; i--)
            {
                StateJob j = _jobs[i];
                bool late = now - j.Started > StateTimeout;
                if (!j.Complete && !late) continue;
                _jobs.RemoveAt(i);
                WriteJob(j, late && !j.Complete);
            }
        }

        private static void WriteJob(StateJob j, bool timedOut)
        {
            try
            {
                var sb = new StringBuilder(j.Sync.Length + 1024);
                sb.Append(j.Sync, 0, j.Sync.Length - 1);   // the state object without its closing brace
                // root scalars: Prism's adapted value (also inside "prism" {...})
                sb.Append(",\"adapted\":").Append(j.Adapted > -1f ? LookMath.Num(j.Adapted) : "null");
                sb.Append(",\"readbacks\":{\"prism_adapted\":").Append(j.Adapted > -2f ? LookMath.Num(j.Adapted) : "null")
                  .Append(",\"prism_exposure_factor\":").Append(j.Factor > -2f ? LookMath.Num(j.Factor) : "null")
                  .Append(",\"prism_note\":").Append(RtCapture.Js(j.Adapted > -2f ? (j.AdaptErr.Length > 0 ? j.AdaptErr : "8-bit value of Prism's 1x1 adaptation texture, read at unity_frame") : "no result in time"))
                  .Append(",\"sun_cookie\":").Append(j.Cookie ?? "null").Append('}');
                sb.Append(",\"final_png\":").Append(j.Png == null ? "null" : j.PngInfo ?? "{\"file\":null,\"error\":\"no picture in time\"}");
                sb.Append(",\"timed_out\":").Append(timedOut ? "true" : "false").Append('}');
                File.WriteAllText(j.Path, sb.ToString(), new UTF8Encoding(false));
                RtModule.Log("[look] " + System.IO.Path.GetFileName(j.Path) + " written: " + j.Path + (j.Png != null ? " (picture " + (j.PngInfo != null && !j.PngInfo.Contains("\"error\"") ? "ok" : "MISSING") + ")" : "") + (timedOut ? " (some parts timed out)" : ""));
            }
            catch (Exception e) { RtModule.Log("[look] " + j.Path + " not written: " + e.GetType().Name + ": " + e.Message); }
        }

        // ------------------------------------------------------------------ blind A/B
        private sealed class AbTrial
        {
            internal int N; internal string Folder, Map, Stamp;
            internal List<string[]> A, B;
            internal readonly List<ConfigEntryBase> Touched = new List<ConfigEntryBase>();
            internal readonly Dictionary<ConfigEntryBase, string> Original = new Dictionary<ConfigEntryBase, string>();
            internal bool OneIsA, SaveWas, Pictures, PinHeld, WaitingNotices;
            internal int View = -1, Vote = -1; internal float ViewAt, VoteAt = -1f, StartedAt, WaitFrom;
            internal readonly bool[] Grabbed = new bool[3];
            internal readonly string[] Png = new string[3];
            internal readonly float[] Adapted = { -2f, -2f, -2f };
            internal readonly int[] GrabFrame = new int[3];
            internal bool NoticeInPicture;
            internal bool Voting;
        }

        private static AbTrial _ab;
        private static int _abN;
        private static string _label;   // drawn by the runner's OnGUI while an A/B runs

        private static void AbTick()
        {
            if (_ab == null)
            {
                if (RtHotkey.Pressed(AbKey)) AbStart();
                return;
            }
            AbTrial t = _ab;
            int v = VoteKey();
            if (v >= 0) { t.Vote = v; t.VoteAt = Time.unscaledTime - t.StartedAt; if (t.Voting) { AbFinish(); return; } }
            float now = Time.unscaledTime, secs = Mathf.Clamp(AbSeconds.Value, 0.5f, 10f);
            if (t.WaitingNotices)
            {
                if (Redstone.Notices.Queue.HasWork && now - t.WaitFrom < NoticeWait) return;   // let other notices fade out of the pictures
                t.WaitingNotices = false; ShowView(t, 0);
                return;
            }
            if (t.Voting)
            {
                if (now - t.ViewAt >= VoteSeconds) AbFinish();
                return;
            }
            int label = LookMath.LabelOfView(t.View);
            if (t.Pictures && t.View < 2 && !t.Grabbed[label] && now - t.ViewAt >= secs * 0.85f)
            {
                t.Grabbed[label] = true;
                t.GrabFrame[label] = Time.frameCount;
                t.NoticeInPicture |= Redstone.Notices.Queue.HasWork;
                int lb = label;
                LookRunner.Grab(Path.Combine(t.Folder, lb + ".png"), info => t.Png[lb] = info);
                LookState.ReadAdaptation((a, k, err) => t.Adapted[lb] = a);
            }
            if (now - t.ViewAt < secs) return;
            if (t.View < 3) { ShowView(t, t.View + 1); return; }
            // the four views are over: back to the player's settings, then the vote window
            Restore(t);
            t.Voting = true; t.ViewAt = now;
            _label = "Vote: 1 or 2 = more real, 0 = something broke (keypad)";
            if (t.Vote >= 0) AbFinish();
        }

        private static int VoteKey()
        {
            var inp = UnityInput.Current;
            if (inp.GetKeyDown(KeyCode.Keypad1) || inp.GetKeyDown(KeyCode.Alpha1)) return 1;
            if (inp.GetKeyDown(KeyCode.Keypad2) || inp.GetKeyDown(KeyCode.Alpha2)) return 2;
            if (inp.GetKeyDown(KeyCode.Keypad0) || inp.GetKeyDown(KeyCode.Alpha0)) return 0;
            return -1;
        }

        private static void AbStart()
        {
            int n = ++_abN;
            string map = RtScene.Map ?? "";
            if (map.Length == 0) { Tell(n, "not started: not in a raid"); return; }
            ConfigFile cfg = Redstone.Plugin.SharedConfig;
            if (cfg == null) { Tell(n, "not started: no settings file"); return; }
            var known = new List<string[]>();
            foreach (ConfigDefinition d in cfg.Keys)
                if (d.Section.StartsWith(Redstone.Sections.Rt, StringComparison.Ordinal) || d.Section.StartsWith(Redstone.Sections.Fsr, StringComparison.Ordinal))
                    if (d.Section != Sec) known.Add(new[] { d.Section, d.Key });   // never the test rows themselves
            List<string[]> a = LookMath.ParseSet(SetA.Value, known, out string ea);
            if (a == null) { Tell(n, "not started: set A: " + ea); return; }
            List<string[]> b = LookMath.ParseSet(SetB.Value, known, out string eb);
            if (b == null) { Tell(n, "not started: set B: " + eb); return; }
            if (a.Count == 0 && b.Count == 0) { Tell(n, "not started: set A and set B are both empty"); return; }
            var t = new AbTrial { N = n, Map = map, A = a, B = b, StartedAt = Time.unscaledTime, Pictures = AbPictures.Value };
            t.Stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", Inv);
            t.OneIsA = new System.Random(Environment.TickCount ^ (n * 7919)).Next(2) == 0;
            t.Folder = Path.Combine(Path.Combine(BepInEx.Paths.BepInExRootPath, "SPT-Redstone-captures"), "ab-" + RtCapture.FolderName(DateTime.UtcNow, map).Substring(0, 15) + "-" + Safe(map) + "-" + n);
            Directory.CreateDirectory(t.Folder);
            // the settings this A/B may change: the quality preset first, then both sets, then the preset's rows (a set row can switch
            // the preset to Custom; putting the preset back rewrites its rows, so it is restored before them)
            if (RtPresets.Preset != null) TrackEntry(t, RtPresets.Preset);
            foreach (string[] r in a) Track(t, cfg, r[0], r[1]);
            foreach (string[] r in b) Track(t, cfg, r[0], r[1]);
            foreach (RtPresets.Row row in RtPresets.Rows) if (row.Entry != null) TrackEntry(t, row.Entry);
            t.SaveWas = cfg.SaveOnConfigSet;
            cfg.SaveOnConfigSet = false;   // the file keeps the player's values even if the game stops mid-comparison
            if (AbPin.Value) { _abExposureHold++; t.PinHeld = true; }
            _ab = t;
            var st = new StateJob(Path.Combine(t.Folder, "state.json"), "blind comparison " + n + " start (the player's own settings on screen)");
            Start(st);
            RtModule.Log("[ab] blind comparison " + n + " on " + map + ": set A " + a.Count + " setting(s), set B " + b.Count + ", " + t.Touched.Count + " tracked, " +
                         AbSeconds.Value.ToString("0.#", Inv) + " s per view, exposure " + (t.PinHeld ? "held" : "free") + "; the labels are in " + t.Folder + "/vote.json");
            t.WaitingNotices = true; t.WaitFrom = Time.unscaledTime;
            LookRunner.Ensure();
        }

        private static string Safe(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (char ch in s) sb.Append(char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' ? ch : '_');
            return sb.ToString();
        }

        private static void Track(AbTrial t, ConfigFile cfg, string sec, string key)
        {
            var d = new ConfigDefinition(sec, key);
            if (cfg.ContainsKey(d)) TrackEntry(t, cfg[d]);
        }

        private static void TrackEntry(AbTrial t, ConfigEntryBase e)
        {
            if (e == null || t.Original.ContainsKey(e)) return;
            t.Original[e] = e.GetSerializedValue();
            t.Touched.Add(e);
        }

        private static void ShowView(AbTrial t, int view)
        {
            t.View = view; t.ViewAt = Time.unscaledTime;
            int label = LookMath.LabelOfView(view);
            List<string[]> set = LookMath.SetOfLabel(t.OneIsA, label) == 'A' ? t.A : t.B;
            Apply(t, set);
            _label = label.ToString(Inv);
        }

        /// <summary>Every tracked setting that is not in the set back to the player's value first (the quality preset before its
        /// rows: putting a Custom preset back rewrites the rows), then the set's rows (a preset row of the set may make the preset
        /// Custom again for this view; the next view or the restore puts it back).</summary>
        private static void Apply(AbTrial t, List<string[]> set)
        {
            foreach (ConfigEntryBase e in t.Touched)
            {
                if (InSet(set, e) != null) continue;
                string o = t.Original[e];
                if (e.GetSerializedValue() != o) e.SetSerializedValue(o);
            }
            foreach (ConfigEntryBase e in t.Touched)
            {
                string want = InSet(set, e);
                if (want != null && e.GetSerializedValue() != want) e.SetSerializedValue(want);
            }
        }

        private static string InSet(List<string[]> set, ConfigEntryBase e)
        {
            foreach (string[] r in set) if (r[0] == e.Definition.Section && r[1] == e.Definition.Key) return r[2];
            return null;
        }

        private static void Restore(AbTrial t)
        {
            if (t == null) return;
            for (int pass = 0; pass < 3; pass++)   // restoring the preset can rewrite its rows: repeat until nothing differs
            {
                int changed = 0;
                foreach (ConfigEntryBase e in t.Touched)
                {
                    try { string o = t.Original[e]; if (e.GetSerializedValue() != o) { e.SetSerializedValue(o); changed++; } } catch (Exception) { }
                }
                if (changed == 0) break;
            }
            ConfigFile cfg = Redstone.Plugin.SharedConfig;
            if (cfg != null) { cfg.SaveOnConfigSet = t.SaveWas; try { cfg.Save(); } catch (Exception) { } }
            if (t.PinHeld) { t.PinHeld = false; if (_abExposureHold > 0) _abExposureHold--; }
            _label = null;
        }

        private static void AbFinish()
        {
            AbTrial t = _ab;
            if (t == null) return;
            _ab = null;
            Restore(t);
            _label = null;
            WriteVote(t, "");
            string vw = LookMath.VoteWord(t.Vote);
            RtModule.Log("[ab] blind comparison " + t.N + ": vote " + vw + " (" + (t.Vote < 0 ? "no key" : "key") + "), settings restored; " + t.Folder);
            Redstone.Notices.Once("rt.ab.vote." + t.N, "SPT-Redstone: comparison " + t.N + " saved (vote " + vw + ")");
        }

        private static void AbAbort(string why)
        {
            AbTrial t = _ab;
            if (t == null) return;
            _ab = null;
            Restore(t);
            _label = null;
            WriteVote(t, why);
            RtModule.Log("[ab] blind comparison " + t.N + " stopped: " + why + "; settings restored");
        }

        private static void WriteVote(AbTrial t, string aborted)
        {
            try
            {
                var w = new Jw(new StringBuilder(2048));
                w.Begin();
                w.S("format", "redstone-ab/1"); w.I("trial", t.N); w.S("utc_start", t.Stamp); w.S("map", t.Map);
                w.S("aborted", aborted ?? "");
                w.S("vote", aborted != null && aborted.Length > 0 ? "aborted" : LookMath.VoteWord(t.Vote));
                w.S("vote_set", t.Vote == 1 || t.Vote == 2 ? LookMath.SetOfLabel(t.OneIsA, t.Vote).ToString() : "");
                w.N("vote_after_s", t.VoteAt);
                w.Obj("labels"); w.S("1", LookMath.SetOfLabel(t.OneIsA, 1).ToString()); w.S("2", LookMath.SetOfLabel(t.OneIsA, 2).ToString()); w.End();
                w.Arr("order"); w.AS("1"); w.AS("2"); w.AS("1"); w.AS("2"); w.EndArr();
                w.N("seconds_per_view", AbSeconds.Value);
                w.B("exposure_held", AbPin.Value && _gateWhy == null);
                if (_gateWhy != null) w.S("exposure_gate", _gateWhy);
                Rows(w, "set_A", t.A); Rows(w, "set_B", t.B);
                w.Obj("pictures");
                for (int lb = 1; lb <= 2; lb++)
                {
                    w.Obj(lb.ToString(Inv));
                    w.Raw("png", t.Png[lb]); w.I("unity_frame", t.GrabFrame[lb]); w.N("prism_adapted", t.Adapted[lb] > -2f ? t.Adapted[lb] : double.NaN);
                    w.End();
                }
                w.B("a_notice_was_on_screen", t.NoticeInPicture);
                w.End();
                w.Obj("player_settings"); foreach (ConfigEntryBase e in t.Touched) w.S(e.Definition.Section + "/" + e.Definition.Key, t.Original[e]); w.End();
                w.End();
                string js = w.ToString();
                File.WriteAllText(Path.Combine(t.Folder, "vote.json"), js, new UTF8Encoding(false));
                string log = Path.Combine(Path.Combine(BepInEx.Paths.BepInExRootPath, "SPT-Redstone-captures"), "ab-votes.jsonl");
                File.AppendAllText(log, js.Replace('\n', ' ') + "\n", new UTF8Encoding(false));
            }
            catch (Exception e) { RtModule.Log("[ab] vote.json not written: " + e.GetType().Name + ": " + e.Message); }
        }

        private static void Rows(Jw w, string key, List<string[]> rows)
        {
            w.Obj(key);
            foreach (string[] r in rows) w.S(r[0] + "/" + r[1], r[2]);
            w.End();
        }

        private static void Tell(int n, string why)
        {
            RtModule.Log("[ab] blind comparison " + n + " " + why);
            Redstone.Notices.Once("rt.ab.cmp." + n, "SPT-Redstone: comparison " + why);
        }

        /// <summary>The label the runner draws while an A/B runs (null = none).</summary>
        internal static string Label => _label;
    }

    /// <summary>A hidden GameObject (made on first use) for the look test tools: WaitForEndOfFrame for the pictures,
    /// OnGUI for the blind comparison's label. Its Update hands finished picture writes back to the main thread.</summary>
    internal sealed class LookRunner : MonoBehaviour
    {
        private static LookRunner _it;
        private static int _hideFrame = -1;
        private GUIStyle _style;
        private static readonly List<Action> Main = new List<Action>();

        internal static void Ensure()
        {
            if (_it != null) return;
            var go = new GameObject("SPT-Redstone look test tools");
            go.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(go);
            _it = go.AddComponent<LookRunner>();
        }

        /// <summary>Saves the finished picture of this frame (end of frame) as PNG; done(json describing the file) later, on the main
        /// thread. Never throws.</summary>
        internal static void Grab(string path, Action<string> done)
        {
            try
            {
                Ensure();
                _hideFrame = Time.frameCount;   // no label in this frame's picture
                _it.StartCoroutine(_it.GrabAtEnd(path, done));
            }
            catch (Exception e) { done("{\"file\":null,\"error\":" + RtCapture.Js(e.GetType().Name + ": " + e.Message) + "}"); }
        }

        private IEnumerator GrabAtEnd(string path, Action<string> done)
        {
            yield return new WaitForEndOfFrame();
            GrabNow(path, done);
        }

        private static void GrabNow(string path, Action<string> done)
        {
            int frame = Time.frameCount;
            Texture2D tex = null;
            try
            {
                tex = ScreenCapture.CaptureScreenshotAsTexture();
                int w = tex.width, h = tex.height;
                TextureFormat fmt = tex.format;
                string head = "{\"file\":" + RtCapture.Js(Path.GetFileName(path)) + ",\"unity_frame\":" + frame + ",\"size\":[" + w + "," + h + "],\"texture_format\":\"" + fmt +
                              "\",\"what\":\"Unity back buffer at the end of the frame: after the game's post effects, FSR 4 and the HUD; frame generation's generated frames are not in it\"";
                GraphicsFormat gf = fmt == TextureFormat.RGBA32 ? GraphicsFormat.R8G8B8A8_UNorm : fmt == TextureFormat.RGB24 ? GraphicsFormat.R8G8B8_UNorm : GraphicsFormat.None;
                if (gf == GraphicsFormat.None)
                {
                    File.WriteAllBytes(path, tex.EncodeToPNG());   // any other format: encode here (main thread)
                    Destroy(tex); tex = null;
                    done(head + ",\"encoded\":\"main thread\"}");
                    return;
                }
                byte[] raw = tex.GetRawTextureData();
                Destroy(tex); tex = null;
                if (gf == GraphicsFormat.R8G8B8A8_UNorm) for (int i = 3; i < raw.Length; i += 4) raw[i] = 255;   // the back buffer's alpha is not coverage
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    string res = null;
                    try { File.WriteAllBytes(path, ImageConversion.EncodeArrayToPNG(raw, gf, (uint)w, (uint)h)); res = head + ",\"encoded\":\"worker thread\"}"; }
                    catch (Exception) { }
                    lock (Main)
                    {
                        if (res != null) { string r = res; Main.Add(() => done(r)); }
                        else Main.Add(() =>   // the encoder refused this thread: encode on the main thread instead
                        {
                            string r2;
                            try { File.WriteAllBytes(path, ImageConversion.EncodeArrayToPNG(raw, gf, (uint)w, (uint)h)); r2 = head + ",\"encoded\":\"main thread (fallback)\"}"; }
                            catch (Exception e) { r2 = head + ",\"error\":" + RtCapture.Js(e.GetType().Name + ": " + e.Message) + "}"; }
                            done(r2);
                        });
                    }
                });
            }
            catch (Exception e)
            {
                if (tex != null) Destroy(tex);
                try { done("{\"file\":null,\"error\":" + RtCapture.Js(e.GetType().Name + ": " + e.Message) + "}"); } catch (Exception) { }
            }
        }

        private void Update()
        {
            if (Main.Count == 0) return;
            Action[] d;
            lock (Main) { d = Main.ToArray(); Main.Clear(); }
            foreach (Action a in d) { try { a(); } catch (Exception) { } }
        }

        private void OnGUI()
        {
            string s = LookDebug.Label;
            if (s == null || Time.frameCount == _hideFrame || Event.current.type != EventType.Repaint) return;
            if (_style == null) _style = new GUIStyle(GUI.skin.label) { fontStyle = FontStyle.Bold };
            _style.fontSize = s.Length <= 2 ? 72 : 28;
            var r = new Rect(40f, 40f, Screen.width * 0.8f, 120f);
            GUI.color = Color.black; GUI.Label(new Rect(r.x + 3f, r.y + 3f, r.width, r.height), s, _style);
            GUI.color = Color.white; GUI.Label(r, s, _style);
        }
    }
}
