using System;
using Comfort.Common;
using EFT;
using EFT.InventoryLogic;
using EFT.SynchronizableObjects;
using HarmonyLib;

namespace Claymores.Client.Patches
{
    /// <summary>
    /// Keeps a planted claymore in step on Fika clients when it is picked up or disarmed.
    /// <para>
    /// Disarming drops the claymore as loot on every game, and a pick-up then moves that loot into the player's
    /// inventory. A client drops its copy when the host's tripwire state reaches it, but that state waits for
    /// the client's next frame, while the pick-up's inventory operation runs the moment it arrives: the
    /// operation finds no loot, fails, and the claymore stays on the client's ground. Fika also tells everyone
    /// about the disarm itself, ahead of the inventory operation, but a client cannot act on it: it never
    /// registers the tripwires it spawns, and its world ignores the disarm.
    /// </para>
    /// <para>
    /// So a client registers its claymores and disarms one as soon as it is told to. The host's state, arriving
    /// later, must then not drop the claymore a second time.
    /// </para>
    /// </summary>
    public static class NetworkTripwirePatches
    {
        private static readonly AccessTools.FieldRef<TripwireSynchronizableObject, ThrowWeap> OriginalGrenade =
            AccessTools.FieldRefAccess<TripwireSynchronizableObject, ThrowWeap>("_originalGrenade");

        public static void Apply(Harmony harmony)
        {
            var type = typeof(TripwireSynchronizableObject);
            harmony.Patch(AccessTools.Method(type, nameof(TripwireSynchronizableObject.SetupGrenade)),
                postfix: new HarmonyMethod(typeof(NetworkTripwirePatches), nameof(SetupGrenadePostfix)));
            harmony.Patch(AccessTools.Method(type, nameof(TripwireSynchronizableObject.SetGrenadeState)),
                prefix: new HarmonyMethod(typeof(NetworkTripwirePatches), nameof(SetGrenadeStatePrefix)));
            harmony.Patch(AccessTools.Method(type, nameof(TripwireSynchronizableObject.Reset)),
                prefix: new HarmonyMethod(typeof(NetworkTripwirePatches), nameof(ResetPrefix)));

            Type clientWorld = AccessTools.TypeByName("Fika.Core.Main.ClientClasses.FikaClientGameWorld");
            if (clientWorld != null)
            {
                harmony.Patch(AccessTools.DeclaredMethod(clientWorld, "DeActivateTripwire", new[] { type }),
                    prefix: new HarmonyMethod(typeof(NetworkTripwirePatches), nameof(ClientDeActivatePrefix)));
            }
        }

        private static bool IsClaymore(TripwireSynchronizableObject tripwire)
        {
            return tripwire != null && ClaymoreIds.IsClaymore(OriginalGrenade(tripwire));
        }

        private static TripwireManager Manager()
        {
            if (!Singleton<GameWorld>.Instantiated) return null;
            TripwireAssets.EnsureTripwireManager();
            return Singleton<GameWorld>.Instance.SynchronizableObjectLogicProcessor?.TripwireManager;
        }

        /// <summary>A client registers each claymore it spawns, so Fika's disarm message can find it.</summary>
        private static void SetupGrenadePostfix(TripwireSynchronizableObject __instance)
        {
            if (ClaymoreRig.IsHost() || !IsClaymore(__instance)) return;

            TripwireManager manager = Manager();
            if (manager != null && !manager._tripwires.Contains(__instance))
            {
                manager.AddTripwire(__instance);
            }
        }

        /// <summary>A client disarms a claymore it is told about at once, dropping its loot copy.</summary>
        private static bool ClientDeActivatePrefix(TripwireSynchronizableObject tripwire)
        {
            if (!IsClaymore(tripwire)) return true;

            Manager()?.RemoveTripwire(tripwire);
            if (tripwire.TripwireState == ETripwireState.Wait)
            {
                Plugin.LogDebug($"Claymore {tripwire.ObjectId} disarmed by the host's message");
                tripwire.DisableTripwire();
            }
            return false;
        }

        /// <summary>
        /// A claymore is set off or disarmed once, from waiting. Vanilla drops the grenade as loot again when
        /// told twice (the disarm and then the host's state; or a trigger after it already went off).
        /// </summary>
        private static bool SetGrenadeStatePrefix(TripwireSynchronizableObject __instance, bool activate)
        {
            if (!IsClaymore(__instance) || __instance.TripwireState == ETripwireState.Wait) return true;

            Plugin.LogDebug($"Claymore {__instance.ObjectId}: ignored a repeated {(activate ? "trigger" : "disarm")} " +
                            $"(already {__instance.TripwireState})");
            return false;
        }

        private static void ResetPrefix(TripwireSynchronizableObject __instance)
        {
            if (ClaymoreRig.IsHost() || !Singleton<GameWorld>.Instantiated) return;
            Singleton<GameWorld>.Instance.SynchronizableObjectLogicProcessor?.TripwireManager?.RemoveTripwire(__instance);
        }
    }
}
