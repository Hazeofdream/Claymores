using System.Collections.Generic;
using System.Runtime.CompilerServices;
using EFT;
using EFT.InventoryLogic;
using EFT.SynchronizableObjects;
using System.Reflection;
using HarmonyLib;
using SPTushonka.Reflection.Patching;
using UnityEngine;

namespace Claymores.Client.Patches
{
    /// <summary>Planted claymores ride on the vanilla tripwire object (synced, bot-aware, disarmable).</summary>
    public static class TripwirePatches
    {

        /// <summary>Where and which way each claymore grenade fires, keyed by the grenade the tripwire spawned.</summary>
        // Keyed by the grenade's instance id: a game object's managed wrapper is not always the same object.
        public static readonly Dictionary<int, FireSolution> Solutions = new Dictionary<int, FireSolution>();

        public class FireSolution
        {
            public Vector3 Origin;
            public Vector3 Facing;
        }

        public static void Apply()
        {
            var type = typeof(TripwireSynchronizableObject);
            Patching.Enable(new SetupStakesPostfixPatch(AccessTools.Method(type, nameof(TripwireSynchronizableObject.SetupStakes))));
            Patching.Enable(new HideContentPostfixPatch(AccessTools.Method(type, nameof(TripwireSynchronizableObject.HideContent))));
            Patching.Enable(new ResetPostfixPatch(AccessTools.Method(type, nameof(TripwireSynchronizableObject.Reset))));
            Patching.Enable(new ActivateGrenadePrefixPatch(AccessTools.Method(type, nameof(TripwireSynchronizableObject.ActivateGrenade))));
            var sounds = typeof(EFT.Tripwire.TripwireSoundController);
            Patching.Enable(new ArmingSoundPrefixPatch(AccessTools.Method(sounds, nameof(EFT.Tripwire.TripwireSoundController.PlayPinSound))));
            Patching.Enable(new ArmingSoundPrefixPatch(AccessTools.Method(sounds, nameof(EFT.Tripwire.TripwireSoundController.PlayFuzeSound))));
            Patching.Enable(new LineShotPrefixPatch(AccessTools.Method(type, nameof(TripwireSynchronizableObject.OnBallisticHit))));
            Patching.Enable(new CollisionEnterPrefixPatch(AccessTools.Method(typeof(BaseTripwire), nameof(BaseTripwire.CollisionEnter))));
            Patching.Enable(new ExplosionPostfixPatch(AccessTools.Method(typeof(ExplosionSharedMethods), nameof(ExplosionSharedMethods.Explosion))));
        }

        private sealed class SetupStakesPostfixPatch : TargetPatch
        {
            public SetupStakesPostfixPatch(MethodBase target) : base(target) { }

            [PatchPostfix]
            [HarmonyPriority(Priority.Last)]
            private static void SetupStakesPostfix(TripwireSynchronizableObject __instance)
            {
                if (!ClaymoreIds.IsClaymore(__instance._originalGrenade))
                {
                    return;
                }

                var rig = __instance.GetComponent<ClaymoreRig>() ?? __instance.gameObject.AddComponent<ClaymoreRig>();
                try
                {
                    rig.Setup(__instance);
                }
                catch (System.Exception ex)
                {
                    // A broken rig must not break the planted tripwire itself: it still works as one line.
                    Plugin.Log.LogError($"Claymore trip lines could not be built: {ex}");
                }
            }
        }

        private sealed class HideContentPostfixPatch : TargetPatch
        {
            public HideContentPostfixPatch(MethodBase target) : base(target) { }

            [PatchPostfix]
            private static void HideContentPostfix(TripwireSynchronizableObject __instance)
            {
                ClaymoreRig.ActiveOn(__instance)?.HideExtras();
            }
        }

        private sealed class ResetPostfixPatch : TargetPatch
        {
            public ResetPostfixPatch(MethodBase target) : base(target) { }

            [PatchPostfix]
            private static void ResetPostfix(TripwireSynchronizableObject __instance)
            {
                var rig = __instance.GetComponent<ClaymoreRig>();
                if (rig != null && rig.Active)
                {
                    rig.Cleanup();
                }
            }
        }

        // Set while a claymore is being set off with TripSound off: its pin and fuse sounds are skipped.
        private static bool _silenceArming;

        private sealed class ActivateGrenadePrefixPatch : TargetPatch
        {
            public ActivateGrenadePrefixPatch(MethodBase target) : base(target) { }

            [PatchPrefix]
            private static void ActivateGrenadePrefix(TripwireSynchronizableObject __instance)
            {
                _silenceArming = !ClaymoreSettings.Current.Trigger.TripSound && ClaymoreIds.IsClaymore(__instance._originalGrenade);
            }

            [PatchPostfix]
            private static void ActivateGrenadePostfix(TripwireSynchronizableObject __instance)
            {
                var rig = ClaymoreRig.ActiveOn(__instance);
                Grenade grenade = __instance._grenadeInWorld;
                if (grenade == null)
                {
                    return;
                }

                if (rig != null)
                {
                    Solutions[grenade.GetInstanceID()] = new FireSolution
                    {
                        // The charge sits in the upper body, about 12 cm above the feet.
                        Origin = rig.ClaymorePosition + Vector3.up * 0.13f + rig.Facing * 0.04f,
                        Facing = rig.Facing
                    };
                }

                if (!ClaymoreIds.IsClaymore(__instance._originalGrenade))
                {
                    return;
                }

                // The local blast uses the fire solution above.
                if (grenade.As<ObservedGrenade>() is { } observed)
                {
                    ExplodeLocalCopy(observed);
                }
                else
                {
                    RunOwnFuse(grenade);
                }
            }

            [PatchFinalizer]
            private static void ActivateGrenadeFinalizer()
            {
                _silenceArming = false;
            }
        }


        private sealed class ArmingSoundPrefixPatch : TargetPatch
        {
            public ArmingSoundPrefixPatch(MethodBase target) : base(target) { }

            [PatchPrefix]
            private static bool ArmingSoundPrefix()
            {
                return !_silenceArming;
            }
        }


        /// <summary>
        /// With Fika, a client's copy of the claymore's grenade explodes only when the host reports it done, and
        /// silently expires after three times its fuse. A claymore's fuse is so short that the host's report
        /// arrives with (or before) the trigger itself and is dropped, and the copy expires: no blast, no sound,
        /// no fragments, though the host's blast still does the damage. Blow the copy up on its own fuse instead,
        /// as the host's report would have. Whichever comes first wins; the other finds it gone.
        /// </summary>
        private static void ExplodeLocalCopy(ObservedGrenade grenade)
        {
            grenade.StopTimer();
            Plugin.StartCoroutine(BlowUpAfterFuse(grenade, Fuse()));
        }

        private static float Fuse() => Mathf.Max(0f, ClaymoreSettings.Current.Trigger.FuseTimeSeconds);

        /// <summary>
        /// The game's own timer runs the F-1's fuse (3 s) for a planted claymore, whatever the item's fuse says,
        /// so the claymore runs its own from the server config.
        /// </summary>
        private static void RunOwnFuse(Grenade grenade)
        {
            Plugin.LogDebug($"Claymore fuse: game timer would use {grenade.WeaponSource?.GetExplDelay} s " +
                            $"(item template {grenade.WeaponSource?.Template?.TryCast<ThrowWeapTemplate>()?.ExplDelay} s), " +
                            $"claymore uses {Fuse()} s");
            grenade.StopTimer();
            Plugin.StartCoroutine(ExplodeAfterFuse(grenade, Fuse()));
        }

        private static System.Collections.IEnumerator ExplodeAfterFuse(Grenade grenade, float fuse)
        {
            float blowAt = Time.time + fuse;
            yield return null;
            while (grenade != null && Time.time < blowAt)
            {
                yield return null;
            }

            if (grenade != null && grenade.gameObject.activeInHierarchy)
            {
                // As the game's timer does (InvokeBlowUpEvent): the blast (the claymore's, through ExplosionPrefix),
                // then OnExplosion, which removes the grenade. Called one by one so the blast goes through the patch.
                try
                {
                    grenade.Explosion();
                }
                catch (System.Exception ex)
                {
                    Plugin.Log.LogError("Claymore detonation failed: " + ex);
                }
                grenade.OnExplosion();
            }
        }

        private static System.Collections.IEnumerator BlowUpAfterFuse(ObservedGrenade grenade, float fuse)
        {
            // At least a frame: the tripwire and Fika finish setting the grenade up after this patch.
            float blowAt = Time.time + fuse;
            yield return null;
            while (grenade != null && Time.time < blowAt)
            {
                yield return null;
            }

            if (grenade != null)
            {
                grenade.OnDoneFromNet();
            }
        }

        private sealed class LineShotPrefixPatch : TargetPatch
        {
            public LineShotPrefixPatch(MethodBase target) : base(target) { }

            /// <summary>A shot on the tripwire's line: sets off a vanilla tripwire, never a claymore (only its body).</summary>
            [PatchPrefix]
            private static bool LineShotPrefix(TripwireSynchronizableObject __instance)
            {
                return ClaymoreRig.ActiveOn(__instance) == null;
            }
        }

        private static readonly List<ClaymoreRig> NearbyBuffer = new List<ClaymoreRig>();

        private sealed class ExplosionPostfixPatch : TargetPatch
        {
            public ExplosionPostfixPatch(MethodBase target) : base(target) { }

            /// <summary>
            /// Any explosion (grenade, rocket, another claymore) sets off armed claymores within ExplosionTriggerRadius
            /// that it has a clear line to. Vanilla blasts only look for players, so nothing else would.
            /// </summary>
            [PatchPostfix]
            private static void ExplosionPostfix(IExplosiveItem grenadeItem, Vector3 explosionPosition)
            {
                float radius = ClaymoreSettings.Current.Trigger.ExplosionTriggerRadius;
                if (radius <= 0f || grenadeItem == null || grenadeItem.IsDummy || ClaymoreRig.All.Count == 0 || !ClaymoreRig.IsHost()) return;

                try
                {
                    NearbyBuffer.Clear();
                    foreach (var rig in ClaymoreRig.All)
                    {
                        if (rig == null || !rig.Armed) continue;
                        Vector3 toBody = rig.BodyCenter - explosionPosition;
                        float distance = toBody.magnitude;
                        if (distance > radius) continue;
                        // Stop short of the body, so the claymore's own collider does not count as cover.
                        if (distance > 0.2f && Physics.Linecast(explosionPosition, rig.BodyCenter - toBody / distance * 0.15f,
                                LayersMaskController.HighPolyWithTerrainMask))
                        {
                            continue;
                        }
                        NearbyBuffer.Add(rig);
                    }

                    // Triggering changes the set (the claymore starts exploding), so trigger after the scan.
                    foreach (var rig in NearbyBuffer)
                    {
                        if (rig.TryTrigger())
                        {
                            Plugin.LogDebug($"Claymore set off by an explosion {Vector3.Distance(explosionPosition, rig.BodyCenter):0.0} m away");
                        }
                    }
                }
                catch (System.Exception ex)
                {
                    Plugin.Log.LogError("Claymore explosion check failed: " + ex);
                }
                finally
                {
                    NearbyBuffer.Clear();
                }
            }
        }

        private sealed class CollisionEnterPrefixPatch : TargetPatch
        {
            public CollisionEnterPrefixPatch(MethodBase target) : base(target) { }

            /// <summary>
            /// A collider entering a trip line. The vanilla check counts any solid collider on the world layers, but a
            /// claymore's wires end in the ground or a wall and its main line touches its own body, and with no arming
            /// delay those overlaps would set it off as it is placed: only people trip a claymore.
            /// </summary>
            [PatchPrefix]
            private static bool CollisionEnterPrefix(BaseTripwire __instance, Collider colliderComponent)
            {
                var rig = ClaymoreRig.ActiveOn(__instance._tripwireSyncObject);
                if (rig == null) return true;
                if (!rig.Armed || colliderComponent == null || !Comfort.Common.Singleton<GameWorld>.Instantiated) return false;
                return Comfort.Common.Singleton<GameWorld>.Instance.GetPlayerByCollider(colliderComponent) != null;
            }
        }
    }
}
