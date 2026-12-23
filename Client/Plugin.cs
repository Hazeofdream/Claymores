using System;
using System.Collections;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using Claymores.Client.Patches;
using SPTushonka.Reflection.Il2Cpp;
using SPTushonka.Reflection.Patching;
using UnityEngine;

namespace Claymores.Client
{
    [BepInPlugin("com.hazeofdream.claymores", "Claymores", "1.0.7")]
    [BepInDependency("com.sptushonka.core", BepInDependency.DependencyFlags.HardDependency)]
    // Loaded first when present, so its grenade pick can be patched (see HandsPatches).
    [BepInDependency("com.vultify.fastgrenadethrow", BepInDependency.DependencyFlags.SoftDependency)]
    public class Plugin : BasePlugin
    {
        internal static new ManualLogSource Log;
        internal static Plugin Instance;
        private static CoroutineHost _host;
        internal static ConfigEntry<Vector3> HandsOffset;
        internal static ConfigEntry<Vector3> HandsRotation;
        internal static ConfigEntry<float> HandsScale;
        internal static ConfigEntry<bool> CarryEnabled;
        internal static ConfigEntry<Vector3> CarryPosition;
        internal static ConfigEntry<Vector3> CarryRotation;
        internal static ConfigEntry<Vector3> GripOffset;
        internal static ConfigEntry<Vector3> HandRotation;
        internal static ConfigEntry<Vector3> PlacePosition;
        internal static ConfigEntry<float> CarryBobbing;
        internal static ConfigEntry<bool> HoldToPlace;
        internal static ConfigEntry<bool> DebugLogging;

        /// <summary>Informational log line, written only with Debug > Verbose logging on. Warnings and errors always are.</summary>
        internal static void LogDebug(string message)
        {
            if (DebugLogging != null && DebugLogging.Value) Log.LogInfo(message);
        }

        /// <summary>Runs a coroutine on the plugin's own object, which lives for the whole session.</summary>
        internal static Coroutine StartCoroutine(IEnumerator routine) => _host.StartCoroutine(routine.ToIl2Cpp());

        internal static void StopCoroutine(Coroutine routine)
        {
            if (routine != null && _host != null) _host.StopCoroutine(routine);
        }

        public override void Load()
        {
            Log = base.Log;
            Instance = this;

            // The plugin's own MonoBehaviours (the claymore rig, the coroutine host) must be known to the game first.
            Il2CppInjection.RegisterAll(typeof(Plugin).Assembly, Log);
            _host = AddComponent<CoroutineHost>();

            HandsOffset = Config.Bind("First person", "Position offset", Vector3.zero,
                "Extra offset of the claymore in your hands, in metres (applied live).");
            HandsRotation = Config.Bind("First person", "Rotation offset", Vector3.zero,
                "Extra rotation of the claymore in your hands, in degrees (applied live).");
            HandsScale = Config.Bind("First person", "Scale", 1f,
                new ConfigDescription("Scale of the claymore in your hands.", new AcceptableValueRange<float>(0.5f, 1.5f)));
            HandsOffset.SettingChanged += (_, __) => HandsPose.ApplyToLocalPlayer();
            HandsRotation.SettingChanged += (_, __) => HandsPose.ApplyToLocalPlayer();
            HandsScale.SettingChanged += (_, __) => HandsPose.ApplyToLocalPlayer();

            CarryEnabled = Config.Bind("Two-handed carry", "Enabled", true,
                "Carry the claymore in both hands, one on each side, while it is held (applied live).");
            CarryPosition = Config.Bind("Two-handed carry", "Position", new Vector3(0f, -0.18f, 0.36f),
                "Centre of the carried claymore from the camera, in metres: x right, y up, z forward.");
            CarryRotation = Config.Bind("Two-handed carry", "Rotation", new Vector3(-8f, 0f, 0f),
                "Rotation of the carried claymore, in degrees, relative to the view (negative x tips the top towards you).");
            GripOffset = Config.Bind("Two-handed carry", "Wrist offset", new Vector3(0.03f, 0f, 0.06f),
                "Where each wrist sits from the middle of the claymore's side, in metres: x outward, y up, z back along the fingers.");
            HandRotation = Config.Bind("Two-handed carry", "Hand rotation", Vector3.zero,
                "Extra rotation of the hands, in degrees, on top of the built-in 40° upward tilt (x tilts the fingers; mirrored for the left hand).");

            PlacePosition = Config.Bind("Two-handed carry", "Placement position", new Vector3(0f, -0.05f, 0.42f),
                "Where the claymore is held up to while placing it, before it is lowered: x right, y up, z forward, in metres.");
            CarryBobbing = Config.Bind("Two-handed carry", "View bob", 1f,
                new ConfigDescription("Strength of the walking bob and look sway while carrying (0 turns it off).",
                    new AcceptableValueRange<float>(0f, 2f)));

            HoldToPlace = Config.Bind("Placement", "Hold to place", false,
                "On: press and hold fire to lock the claymore's spot, aim to turn it while holding, release fire to place it. " +
                "Off: fire to lock the spot, aim to turn it, fire again to place it. Alt-fire unlocks the spot either way (applied live).");

            DebugLogging = Config.Bind("Debug", "Verbose logging", false,
                "Write informational messages to the log: settings received, tripwire pool set up, what set a claymore off, " +
                "and a step-by-step trace of a claymore's hands (draw, placement mode, placing, putting away, hand switches) " +
                "with the inventory activities around them. Turn it on on the headless client too when reporting a Fika problem.");

            ClaymoreSettings.Load();

            Apply("hands", HandsPatches.Apply);
            Apply("placement", PlacerPatches.Apply);
            Apply("tripwire", TripwirePatches.Apply);
            Apply("tripwire sync", NetworkTripwirePatches.Apply);
            Apply("shrapnel damage", ShrapnelDamagePatches.Apply);
            Apply("item", ItemPatches.Apply);
            Apply("two-handed carry", ClaymoreCarry.Apply);
            Apply("sound", SoundPatches.Apply);
            Apply("interaction", InteractionPatches.Apply);

            // The trace's hooks are only in place while verbose logging is on.
            Apply("debug trace", ClaymoreTrace.Refresh);
            DebugLogging.SettingChanged += (_, __) => Apply("debug trace", ClaymoreTrace.Refresh);
            ModulePatch.Summarise("Claymores");
        }

        private static void Apply(string what, Action patch)
        {
            try
            {
                patch();
            }
            catch (Exception ex)
            {
                Log.LogError($"Claymores: could not apply the {what} patches: {ex}");
            }
        }
    }

    /// <summary>The plugin's own object in the game, for its coroutines (a BepInEx 6 plugin is no MonoBehaviour).</summary>
    public class CoroutineHost : MonoBehaviour
    {
        public CoroutineHost(IntPtr pointer) : base(pointer)
        {
        }
    }
}
