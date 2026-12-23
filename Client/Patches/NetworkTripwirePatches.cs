using System;
using System.Reflection;
using Comfort.Common;
using EFT;
using EFT.InventoryLogic;
using EFT.SynchronizableObjects;
using HarmonyLib;
using SPTushonka.Reflection.Patching;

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

        public static void Apply()
        {
            var type = typeof(TripwireSynchronizableObject);
            Patching.Enable(new SetupGrenadePostfixPatch(AccessTools.Method(type, nameof(TripwireSynchronizableObject.SetupGrenade))));
            Patching.Enable(new SetGrenadeStatePrefixPatch(AccessTools.Method(type, nameof(TripwireSynchronizableObject.SetGrenadeState))));
            Patching.Enable(new ResetPrefixPatch(AccessTools.Method(type, nameof(TripwireSynchronizableObject.Reset))));

            Type clientWorld = AccessTools.TypeByName("Fika.Core.Main.ClientClasses.FikaClientGameWorld");
            if (clientWorld != null)
            {
                Patching.Enable(new ClientDeActivatePrefixPatch(AccessTools.DeclaredMethod(clientWorld, "DeActivateTripwire", new[] { type })));
            }
        }

        private static bool IsClaymore(TripwireSynchronizableObject tripwire)
        {
            return tripwire != null && ClaymoreIds.IsClaymore(tripwire._originalGrenade);
        }

        private static TripwireManager Manager()
        {
            if (!Singleton<GameWorld>.Instantiated) return null;
            TripwireAssets.EnsureTripwireManager();
            return Singleton<GameWorld>.Instance.SynchronizableObjectLogicProcessor?.TripwireManager;
        }

        private sealed class SetupGrenadePostfixPatch : TargetPatch
        {
            public SetupGrenadePostfixPatch(MethodBase target) : base(target) { }

            /// <summary>A client registers each claymore it spawns, so Fika's disarm message can find it.</summary>
            [PatchPostfix]
            private static void SetupGrenadePostfix(TripwireSynchronizableObject __instance)
            {
                if (ClaymoreRig.IsHost() || !IsClaymore(__instance)) return;

                TripwireManager manager = Manager();
                if (manager != null && !manager._tripwires.Contains(__instance))
                {
                    manager.AddTripwire(__instance);
                }
            }
        }

        private sealed class ClientDeActivatePrefixPatch : TargetPatch
        {
            public ClientDeActivatePrefixPatch(MethodBase target) : base(target) { }

            /// <summary>A client disarms a claymore it is told about at once, dropping its loot copy.</summary>
            [PatchPrefix]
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
        }

        private sealed class SetGrenadeStatePrefixPatch : TargetPatch
        {
            public SetGrenadeStatePrefixPatch(MethodBase target) : base(target) { }

            /// <summary>
            /// A claymore is set off or disarmed once, from waiting. Vanilla drops the grenade as loot again when
            /// told twice (the disarm and then the host's state; or a trigger after it already went off).
            /// </summary>
            [PatchPrefix]
            private static bool SetGrenadeStatePrefix(TripwireSynchronizableObject __instance, bool activate)
            {
                if (!IsClaymore(__instance) || __instance.TripwireState == ETripwireState.Wait) return true;

                Plugin.LogDebug($"Claymore {__instance.ObjectId}: ignored a repeated {(activate ? "trigger" : "disarm")} " +
                                $"(already {__instance.TripwireState})");
                return false;
            }
        }

        private sealed class ResetPrefixPatch : TargetPatch
        {
            public ResetPrefixPatch(MethodBase target) : base(target) { }

            [PatchPrefix]
            private static void ResetPrefix(TripwireSynchronizableObject __instance)
            {
                if (ClaymoreRig.IsHost() || !Singleton<GameWorld>.Instantiated) return;
                Singleton<GameWorld>.Instance.SynchronizableObjectLogicProcessor?.TripwireManager?.RemoveTripwire(__instance);
            }
        }
    }
}
