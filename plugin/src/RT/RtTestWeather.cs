// Test switches in "RT: 5. Debug": "Test: clear weather" and "Test: force rain" use the game's own client-side weather debug
// override (EFT.Weather.WeatherController.WeatherDebug), which is visual only and affects only this client; switching them off
// returns to the raid's weather curve. "Test: pause ray tracing" toggles ray tracing for A/B comparisons.
// Force rain: when the override is switched on, it first copies the raid's current weather (clouds, fog, wind,
// temperature), so only the rain changes; then Rain = 1 every frame. The game's wetness builds up over about 60 s
// (RainController: rain x dt / 60). With both switches on, clear weather is applied and the rain is forced on top.
using System;
using EFT.Weather;

namespace ToastRT
{
    internal static class RtTestWeather
    {
        private static bool _applied, _paused, _clearLogged, _rainLogged;

        internal static void Tick()
        {
            try
            {
                // "Test: pause ray tracing" drives the A/B state; the hotkey still works while the setting is off.
                if (RtConfig.TestPause != null)
                {
                    bool pause = RtConfig.TestPause.Value || (RtConfig.Paused != null && RtConfig.Paused.Value);   // "Paused" acts like TestPause
                    if (pause != _paused) { _paused = pause; RtModule.SetActiveFromTest(!pause); }
                }
                bool clear = RtConfig.TestClearWeather != null && RtConfig.TestClearWeather.Value;
                bool rain = RtConfig.TestForceRain != null && RtConfig.TestForceRain.Value;   // rain
                bool want = clear || rain;
                if (!want && !_applied) return;
                WeatherController wc = WeatherController.Instance;
                if (wc == null || wc.WeatherDebug == null) { _applied = _clearLogged = _rainLogged = false; return; }
                WeatherDebug d = wc.WeatherDebug;
                if (want)
                {
                    if (!d.Enabled) { d.CopyParams(wc.WeatherCurve); d.Enabled = true; }   // start from the raid's current weather
                    if (clear) { d.CloudDensity = -1f; d.Fog = 0.002f; d.Rain = 0f; d.LightningThunderProbability = 0f; }
                    if (rain) d.Rain = 1f;
                    _applied = true;
                    if (clear && !_clearLogged) { _clearLogged = true; RtModule.Log("[test] clear weather forced on this client (WeatherDebug: clouds -1, fog 0.002, rain 0)"); }
                    if (rain && !_rainLogged) { _rainLogged = true; RtModule.Log("[test] rain forced on this client (WeatherDebug: rain 1, the rest of the weather frozen at the raid's current values); surfaces are fully wet after about 60 s"); }
                    if (!clear) _clearLogged = false;
                    if (!rain) _rainLogged = false;
                }
                else
                {
                    d.Enabled = false;
                    _applied = _clearLogged = _rainLogged = false;
                    RtModule.Log("[test] weather override off: the raid's own weather is back");
                }
            }
            catch (Exception) { }
        }
    }
}
