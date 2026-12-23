using System;
using System.Reflection;
using System.Collections.Generic;
using HarmonyLib;
using SPTushonka.Reflection.Patching;

namespace Claymores.Client.Patches
{
    /// <summary>
    /// The claymore's hands prefab is built from the F-1's, so its animations still fire the F-1's sound events:
    /// the pin and ring jingle on draw and holster, the pin, lever and safety clicks, and the tripwire pin.
    /// For a claymore the pin sounds are dropped and the draw/holster sounds are replaced with the hand-handling
    /// foley that the same prefab carries. Applies to every player's claymore, since every player's hands
    /// prefab plays its own sounds.
    /// </summary>
    public static class SoundPatches
    {
        private static readonly HashSet<string> Silenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Pin", "Lever", "Safety", "TripwirePin",
        };

        private static readonly Dictionary<string, string> Replaced = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "Draw", "SndHands1" },
            { "Holster", "SndHands2" },
        };

        // The claymore's container prefab (root of its hands model) carries the sound player.
        private const string ContainerName = "claymore_mon50_container";

        // Sound players are pooled with their prefab, so whether one is a claymore's never changes.
        private static readonly Dictionary<int, bool> IsClaymorePlayer = new Dictionary<int, bool>();

        public static void Apply()
        {
            Patching.Enable(new SoundPrefixPatch(AccessTools.Method(typeof(BaseSoundPlayer), nameof(BaseSoundPlayer.SoundEventHandler))));
            Patching.Enable(new SoundPrefixPatch(AccessTools.Method(typeof(BaseSoundPlayer), nameof(BaseSoundPlayer.SoundAtPointEventHandler))));
            Patching.Enable(new SoundPrefixPatch(AccessTools.Method(typeof(BaseSoundPlayer), nameof(BaseSoundPlayer.EventReceiver))));
        }

        private sealed class SoundPrefixPatch : TargetPatch
        {
            public SoundPrefixPatch(MethodBase target) : base(target) { }

            /// <param name="__0">The event name, with or without the "Snd" prefix.</param>
            [PatchPrefix]
            private static bool SoundPrefix(BaseSoundPlayer __instance, ref string __0)
            {
                if (__instance == null || string.IsNullOrEmpty(__0) || !IsClaymore(__instance)) return true;

                string name = __0.StartsWith("Snd", StringComparison.Ordinal) ? __0.Substring(3) : __0;
                if (Silenced.Contains(name)) return false;
                if (Replaced.TryGetValue(name, out string replacement)) __0 = replacement;
                return true;
            }
        }

        private static bool IsClaymore(BaseSoundPlayer player)
        {
            int id = player.GetInstanceID();
            if (!IsClaymorePlayer.TryGetValue(id, out bool claymore))
            {
                claymore = player.gameObject.name.IndexOf(ContainerName, StringComparison.OrdinalIgnoreCase) >= 0 ||
                           HandsPose.FindMesh(player.gameObject) != null;
                IsClaymorePlayer[id] = claymore;
            }
            return claymore;
        }
    }
}
