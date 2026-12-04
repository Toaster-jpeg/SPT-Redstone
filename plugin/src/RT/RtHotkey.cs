// RtHotkey.cs - the one hotkey test every ray-tracing hotkey uses (A/B toggle, debug view, capture, timeline).
// Why not KeyboardShortcut.IsDown(): it is false while any other key is held, so a hotkey would not work while the player
// walks (W held). Here only the shortcut's own keys count: its main key goes down this frame while its modifiers are held.
// No allocation: the main key is tested first, and each entry's modifiers are kept as an array (refreshed when the setting
// changes), so even the press frame allocates nothing after the first press.
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;

namespace ToastRT
{
    internal static class RtHotkey
    {
        private static readonly Dictionary<ConfigEntry<KeyboardShortcut>, KeyCode[]> _heldKeys =
            new Dictionary<ConfigEntry<KeyboardShortcut>, KeyCode[]>();
        private static readonly HashSet<ConfigEntry<KeyboardShortcut>> _watched = new HashSet<ConfigEntry<KeyboardShortcut>>();

        /// <summary>True on the frame the shortcut's main key goes down while all of its modifiers are held; other held keys do
        /// not matter. False for a null entry or an empty shortcut. Main thread (Update) only.</summary>
        internal static bool Pressed(ConfigEntry<KeyboardShortcut> entry)
        {
            if (entry == null) return false;
            KeyCode main = entry.Value.MainKey;
            if (main == KeyCode.None || !UnityInput.Current.GetKeyDown(main)) return false;
            KeyCode[] mods = ModifiersOf(entry);
            for (int i = 0; i < mods.Length; i++)
                if (!UnityInput.Current.GetKey(mods[i])) return false;
            return true;
        }

        private static KeyCode[] ModifiersOf(ConfigEntry<KeyboardShortcut> entry)
        {
            if (_heldKeys.TryGetValue(entry, out KeyCode[] mods)) return mods;
            var list = new List<KeyCode>();
            foreach (KeyCode k in entry.Value.Modifiers) list.Add(k);
            mods = list.ToArray();
            _heldKeys[entry] = mods;
            if (_watched.Add(entry)) entry.SettingChanged += (s, e) => _heldKeys.Remove(entry);   // rebinding: read them again
            return mods;
        }
    }
}
