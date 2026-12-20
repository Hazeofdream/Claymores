using System.Collections.Generic;
using System.Runtime.CompilerServices;
using EFT;
using EFT.SynchronizableObjects;
using HarmonyLib;
using UnityEngine;

namespace Claymores.Client.Patches
{
    /// <summary>Planted claymores ride on the vanilla tripwire object (synced, bot-aware, disarmable).</summary>
    public static class TripwirePatches
    {
        private static readonly AccessTools.FieldRef<TripwireSynchronizableObject, Grenade> GrenadeInWorld =
            AccessTools.FieldRefAccess<TripwireSynchronizableObject, Grenade>("_grenadeInWorld");
        private static readonly AccessTools.FieldRef<TripwireSynchronizableObject, EFT.InventoryLogic.ThrowWeap> OriginalGrenade =
            AccessTools.FieldRefAccess<TripwireSynchronizableObject, EFT.InventoryLogic.ThrowWeap>("_originalGrenade");

        /// <summary>Where and which way each claymore grenade fires, keyed by the grenade the tripwire spawned.</summary>
        public static readonly ConditionalWeakTable<Grenade, FireSolution> Solutions = new ConditionalWeakTable<Grenade, FireSolution>();

        public class FireSolution
        {
            public Vector3 Origin;
            public Vector3 Facing;
        }

        public static void Apply(Harmony harmony)
        {
            var type = typeof(TripwireSynchronizableObject);
            harmony.Patch(AccessTools.Method(type, nameof(TripwireSynchronizableObject.SetupStakes)),
                postfix: new HarmonyMethod(typeof(TripwirePatches), nameof(SetupStakesPostfix)) { priority = Priority.Last });
            harmony.Patch(AccessTools.Method(type, nameof(TripwireSynchronizableObject.HideContent)),
                postfix: new HarmonyMethod(typeof(TripwirePatches), nameof(HideContentPostfix)));
            harmony.Patch(AccessTools.Method(type, nameof(TripwireSynchronizableObject.Reset)),
                postfix: new HarmonyMethod(typeof(TripwirePatches), nameof(ResetPostfix)));
            harmony.Patch(AccessTools.Method(type, nameof(TripwireSynchronizableObject.ActivateGrenade)),
                prefix: new HarmonyMethod(typeof(TripwirePatches), nameof(ActivateGrenadePrefix)),
                postfix: new HarmonyMethod(typeof(TripwirePatches), nameof(ActivateGrenadePostfix)),
                finalizer: new HarmonyMethod(typeof(TripwirePatches), nameof(ActivateGrenadeFinalizer)));
            var sounds = typeof(EFT.Tripwire.TripwireSoundController);
            harmony.Patch(AccessTools.Method(sounds, nameof(EFT.Tripwire.TripwireSoundController.PlayPinSound)),
                prefix: new HarmonyMethod(typeof(TripwirePatches), nameof(ArmingSoundPrefix)));
            harmony.Patch(AccessTools.Method(sounds, nameof(EFT.Tripwire.TripwireSoundController.PlayFuzeSound)),
                prefix: new HarmonyMethod(typeof(TripwirePatches), nameof(ArmingSoundPrefix)));
            harmony.Patch(AccessTools.Method(type, nameof(TripwireSynchronizableObject.OnBallisticHit)),
                prefix: new HarmonyMethod(typeof(TripwirePatches), nameof(LineShotPrefix)));
            harmony.Patch(AccessTools.Method(typeof(BaseTripwire), nameof(BaseTripwire.CollisionEnter)),
                prefix: new HarmonyMethod(typeof(TripwirePatches), nameof(CollisionEnterPrefix)));
            harmony.Patch(AccessTools.Method(typeof(ExplosionSharedMethods), nameof(ExplosionSharedMethods.Explosion)),
                postfix: new HarmonyMethod(typeof(TripwirePatches), nameof(ExplosionPostfix)));
        }

        private static void SetupStakesPostfix(TripwireSynchronizableObject __instance)
        {
            if (!ClaymoreIds.IsClaymore(OriginalGrenade(__instance)))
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

        private static void HideContentPostfix(TripwireSynchronizableObject __instance)
        {
            ClaymoreRig.ActiveOn(__instance)?.HideExtras();
        }

        private static void ResetPostfix(TripwireSynchronizableObject __instance)
        {
            var rig = __instance.GetComponent<ClaymoreRig>();
            if (rig != null && rig.Active)
            {
                rig.Cleanup();
            }
        }

        // Set while a claymore is being set off with TripSound off: its pin and fuse sounds are skipped.
        private static bool _silenceArming;

        private static void ActivateGrenadePrefix(TripwireSynchronizableObject __instance)
        {
            _silenceArming = !ClaymoreSettings.Current.Trigger.TripSound && ClaymoreIds.IsClaymore(OriginalGrenade(__instance));
        }

        private static void ActivateGrenadeFinalizer()
        {
            _silenceArming = false;
        }

        private static bool ArmingSoundPrefix()
        {
            return !_silenceArming;
        }

        private static void ActivateGrenadePostfix(TripwireSynchronizableObject __instance)
        {
            var rig = ClaymoreRig.ActiveOn(__instance);
            Grenade grenade = GrenadeInWorld(__instance);
            if (grenade == null)
            {
                return;
            }

            if (rig != null)
            {
                Solutions.Remove(grenade);
                Solutions.Add(grenade, new FireSolution
                {
                    // The charge sits in the upper body, about 12 cm above the feet.
                    Origin = rig.ClaymorePosition + Vector3.up * 0.13f + rig.Facing * 0.04f,
                    Facing = rig.Facing
                });
            }

            // The local blast uses the fire solution above.
            if (grenade is ObservedGrenade observed && ClaymoreIds.IsClaymore(OriginalGrenade(__instance)))
            {
                ExplodeLocalCopy(observed);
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
            Plugin.Instance.StartCoroutine(BlowUpAfterFuse(grenade, Mathf.Max(0f, grenade.WeaponSource.GetExplDelay)));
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

        /// <summary>A shot on the tripwire's line: sets off a vanilla tripwire, never a claymore (only its body).</summary>
        private static bool LineShotPrefix(TripwireSynchronizableObject __instance)
        {
            return ClaymoreRig.ActiveOn(__instance) == null;
        }

        private static readonly List<ClaymoreRig> NearbyBuffer = new List<ClaymoreRig>();

        /// <summary>
        /// Any explosion (grenade, rocket, another claymore) sets off armed claymores within ExplosionTriggerRadius
        /// that it has a clear line to. Vanilla blasts only look for players, so nothing else would.
        /// </summary>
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

        /// <summary>
        /// A collider entering a trip line. The vanilla check counts any solid collider on the world layers, but a
        /// claymore's wires end in the ground or a wall and its main line touches its own body, and with no arming
        /// delay those overlaps would set it off as it is placed: only people trip a claymore.
        /// </summary>
        private static bool CollisionEnterPrefix(BaseTripwire __instance, Collider colliderComponent)
        {
            var rig = ClaymoreRig.ActiveOn(__instance._tripwireSyncObject);
            if (rig == null) return true;
            if (!rig.Armed || colliderComponent == null || !Comfort.Common.Singleton<GameWorld>.Instantiated) return false;
            return Comfort.Common.Singleton<GameWorld>.Instance.GetPlayerByCollider(colliderComponent) != null;
        }
    }
}
