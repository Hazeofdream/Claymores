using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Comfort.Common;
using Diz.LanguageExtensions;
using EFT;
using EFT.Communications;
using EFT.InventoryLogic;
using EFT.InventoryLogic.Operations;
using EFT.SynchronizableObjects;
using EFT.UI;
using AnimationSystem;
using HarmonyLib;
using UnityEngine;
using HandsPlantOperation = EFT.Player.GrenadeHandsController.PlantTripwireOperation;
using HandsIdling = EFT.Player.GrenadeHandsController.Idling;
using InventoryPlantOperation = EFT.InventoryLogic.Operations.PlantTripwireOperation;

namespace Claymores.Client.Patches
{
    /// <summary>
    /// Hands side: a claymore is always placed, never thrown, and needs no planting kit.
    /// Taking it in hand switches straight to the vanilla planting mode, so the first-person
    /// model plays the vanilla ground-placement animation when the placement is confirmed.
    /// </summary>
    public static class HandsPatches
    {
        public static void Apply(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(Player.BaseGrenadeHandsController), nameof(Player.BaseGrenadeHandsController.GetPlantingKit)),
                prefix: new HarmonyMethod(typeof(HandsPatches), nameof(GetPlantingKitPrefix)));

            harmony.Patch(AccessTools.Method(typeof(Player.GrenadeHandsController.SpawnOperation),
                    nameof(Player.GrenadeHandsController.SpawnOperation.Start), new[] { typeof(Action) }),
                postfix: new HarmonyMethod(typeof(HandsPatches), nameof(SpawnStartPostfix)));
            harmony.Patch(AccessTools.Method(typeof(HandsIdling), nameof(HandsIdling.OnIdleStartAction)),
                postfix: new HarmonyMethod(typeof(HandsPatches), nameof(IdleStartPostfix)));
            harmony.Patch(AccessTools.Method(typeof(HandsIdling), nameof(HandsIdling.PullRingForHighThrow)),
                prefix: new HarmonyMethod(typeof(HandsPatches), nameof(PullRingPrefix)));
            harmony.Patch(AccessTools.Method(typeof(HandsIdling), nameof(HandsIdling.PullRingForLowThrow)),
                prefix: new HarmonyMethod(typeof(HandsPatches), nameof(PullRingPrefix)));

            harmony.Patch(AccessTools.Method(typeof(HandsPlantOperation), nameof(HandsPlantOperation.OnDropFinishedAction)),
                prefix: new HarmonyMethod(typeof(HandsPatches), nameof(DropFinishedPrefix)));
            harmony.Patch(AccessTools.Method(typeof(HandsPlantOperation), nameof(HandsPlantOperation.HideGrenade)),
                prefix: new HarmonyMethod(typeof(HandsPatches), nameof(RemoteHidePrefix)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(HandsPlantOperation), "Start", Type.EmptyTypes),
                postfix: new HarmonyMethod(typeof(HandsPatches), nameof(PlantStartPostfix)));
            harmony.Patch(AccessTools.Method(typeof(HandsPlantOperation), nameof(HandsPlantOperation.OnIdleStartAction)),
                prefix: new HarmonyMethod(typeof(HandsPatches), nameof(PlantIdleStartPrefix)));
            harmony.Patch(AccessTools.Method(typeof(HandsPlantOperation), nameof(HandsPlantOperation.ChangeFireMode)),
                prefix: new HarmonyMethod(typeof(HandsPatches), nameof(PlantChangeFireModePrefix)));
            harmony.Patch(AccessTools.Method(typeof(HandsPlantOperation), nameof(HandsPlantOperation.CanChangeFireMode)),
                prefix: new HarmonyMethod(typeof(HandsPatches), nameof(PlantCanChangeFireModePrefix)));
            harmony.Patch(AccessTools.Method(typeof(HandsIdling), nameof(HandsIdling.ChangeFireMode)),
                prefix: new HarmonyMethod(typeof(HandsPatches), nameof(IdleChangeFireModePrefix)));
            harmony.Patch(AccessTools.Method(typeof(AmmoCountPanel), nameof(AmmoCountPanel.ShowFireMode)),
                prefix: new HarmonyMethod(typeof(HandsPatches), nameof(ShowFireModePrefix)));

            harmony.Patch(AccessTools.Method(typeof(InventoryPlantOperation), "ExecuteInternal"),
                prefix: new HarmonyMethod(typeof(HandsPatches), nameof(ExecuteInternalPrefix)));
            harmony.Patch(AccessTools.Method(typeof(PlantTripwireOperationDescriptor), nameof(PlantTripwireOperationDescriptor.ToInventoryOperation)),
                prefix: new HarmonyMethod(typeof(HandsPatches), nameof(DescriptorPrefix)));
            harmony.Patch(AccessTools.Method(typeof(InventoryPlantOperation), nameof(InventoryPlantOperation.ToDescriptor)),
                prefix: new HarmonyMethod(typeof(HandsPatches), nameof(ToDescriptorPrefix)));
            harmony.Patch(AccessTools.PropertyGetter(typeof(EFT.InventoryLogic.Operations.AbstractOperation), nameof(EFT.InventoryLogic.Operations.AbstractOperation.Items)),
                postfix: new HarmonyMethod(typeof(HandsPatches), nameof(ItemsPostfix)));

            // The grenade key draws the grenade selected in the G slot (the grenade menu sets it), or else a random
            // reachable one; never let the random pick be a claymore.
            MethodInfo filter = AccessTools.GetDeclaredMethods(typeof(PlayerInputTranslator))
                .FirstOrDefault(m => m.ReturnType == typeof(bool) && m.GetParameters().Length == 1 &&
                                     m.GetParameters()[0].ParameterType == typeof(ThrowWeap));
            if (filter != null)
            {
                harmony.Patch(filter, postfix: new HarmonyMethod(typeof(HandsPatches), nameof(GrenadeHotkeyFilterPostfix)));
            }
            else
            {
                Plugin.Log.LogWarning("Grenade hotkey filter not found; the grenade key may draw a claymore");
            }

            // And refuse a quick throw of a claymore however it is asked for: it would go off in the thrower's hand.
            var quickThrow = new HarmonyMethod(typeof(HandsPatches), nameof(QuickThrowPrefix));
            var quickThrowArgs = new[] { typeof(ThrowWeap), typeof(Callback<IQuickGrenadeThrowController>), typeof(bool) };
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Player), nameof(Player.Proceed), quickThrowArgs), prefix: quickThrow);
            Type fikaPlayer = AccessTools.TypeByName("Fika.Core.Main.Players.FikaPlayer");
            MethodInfo fikaQuickThrow = fikaPlayer == null ? null : AccessTools.DeclaredMethod(fikaPlayer, nameof(Player.Proceed), quickThrowArgs);
            if (fikaQuickThrow != null)
            {
                harmony.Patch(fikaQuickThrow, prefix: quickThrow);
            }

            PatchFastGrenadeThrow(harmony);
        }

        /// <summary>
        /// Fast Grenade Throw quick-throws the first grenade of the quick-throw list. The list keeps claymores (the
        /// grenade wheel shows them), but its pick skips them for the next grenade.
        /// </summary>
        private static void PatchFastGrenadeThrow(Harmony harmony)
        {
            try
            {
                if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue("com.vultify.fastgrenadethrow", out var fastThrow) ||
                    fastThrow.Instance == null)
                {
                    return;
                }

                MethodInfo pick = AccessTools.Method(fastThrow.Instance.GetType(), "FindGrenade", new[] { typeof(Player) });
                if (pick == null || pick.ReturnType != typeof(ThrowWeap))
                {
                    Plugin.Log.LogWarning("Fast Grenade Throw's grenade pick was not found: it may pick a claymore (the throw itself is refused)");
                    return;
                }

                harmony.Patch(pick, postfix: new HarmonyMethod(typeof(HandsPatches), nameof(FastThrowPickPostfix)));
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Could not patch Fast Grenade Throw's grenade pick: " + ex.Message);
            }
        }

        private static void FastThrowPickPostfix(Player player, ref ThrowWeap __result)
        {
            if (!ClaymoreIds.IsClaymore(__result) || player?.InventoryController == null)
            {
                return;
            }

            // The same list Fast Grenade Throw picked from (its own search included), minus claymores.
            __result = player.InventoryController.GetThrowablePriorityGrenadesList()?
                .FirstOrDefault(grenade => !ClaymoreIds.IsClaymore(grenade));
            Plugin.LogDebug($"Fast Grenade Throw picked a claymore; throwing {(__result == null ? "nothing" : __result.ShortName.Localized())} instead");
        }

        private static bool QuickThrowPrefix(Player __instance, ThrowWeap throwWeap, Callback<IQuickGrenadeThrowController> callback)
        {
            if (!__instance.IsYourPlayer || !ClaymoreIds.IsClaymore(throwWeap))
            {
                return true;
            }

            Plugin.LogDebug("Refused a quick throw of a claymore");
            callback?.Invoke(new Result<IQuickGrenadeThrowController> { Error = "A claymore cannot be quick-thrown" });
            return false;
        }

        private static bool GetPlantingKitPrefix(Player.BaseGrenadeHandsController __instance, out PlantingKit plantingKit, ref bool __result)
        {
            plantingKit = null;
            if (!ClaymoreIds.IsClaymore(__instance.Item))
            {
                return true;
            }

            __result = true;
            return false;
        }

        /// <summary>Drawing a claymore (any player): hide the F-1's tripwire kit props before they show.</summary>
        private static void SpawnStartPostfix(Player.GrenadeHandsController.SpawnOperation __instance)
        {
            var controller = __instance.Controller;
            if (controller != null && ClaymoreIds.IsClaymore(controller.Item))
            {
                HandsPose.HideKit(controller.ControllerGameObject);
                if (controller._player != null && controller._player.IsYourPlayer)
                {
                    Plugin.Instance.StartCoroutine(HurryIntoPlacement(controller));
                }
            }
        }

        // Seconds after the draw starts by which each step towards placement must have happened. The vanilla
        // steps wait on the F-1's animation events (draw complete, idle reached), about 4 s in all; the carry's
        // own draw is over long before that, and the F-1 animations underneath are never seen. Placement opens
        // as the carry's draw move ends.
        private const float DrawDoneBy = ClaymoreCarry.DrawTime;
        private const float IdleBy = DrawDoneBy + 0.05f;
        private const float PlacementOpenBy = DrawDoneBy + 0.1f;

        /// <summary>Your own claymore: moves the draw on into placement mode as the carry's draw move ends.</summary>
        private static IEnumerator HurryIntoPlacement(Player.GrenadeHandsController controller)
        {
            float start = Time.time;
            bool Alive() => controller != null && !controller.Destroyed && controller._player != null &&
                            controller._player.HandsController == controller;

            while (Alive() && controller.CurrentOperation is Player.GrenadeHandsController.SpawnOperation && Time.time - start < DrawDoneBy)
                yield return null;
            if (!Alive()) yield break;
            if (controller.CurrentOperation is Player.GrenadeHandsController.SpawnOperation spawn)
            {
                spawn.FastForward();
            }

            // Idling switches to plant mode on its idle event (IdleStartPostfix).
            while (Alive() && controller.CurrentOperation is HandsIdling && Time.time - start < IdleBy)
                yield return null;
            if (!Alive()) yield break;
            if (controller.CurrentOperation is HandsIdling idling)
            {
                idling.OnIdleStartAction();
            }

            while (Alive() && controller.CurrentOperation is HandsPlantOperation entering &&
                   entering.PlantOperationState == HandsPlantOperation.EPlantOperationState.StateIn && Time.time - start < PlacementOpenBy)
                yield return null;
            if (!Alive()) yield break;
            if (controller.CurrentOperation is HandsPlantOperation plant && plant.PlantOperationState == HandsPlantOperation.EPlantOperationState.StateIn)
            {
                plant.OnIdleStartAction();
            }
        }

        /// <summary>The fire-mode popup (bottom right): "Claymore" instead of "Tripwire" while holding one.</summary>
        private static bool ShowFireModePrefix(AmmoCountPanel __instance, Weapon.EFireMode fireMode)
        {
            if (fireMode != Weapon.EFireMode.greanadePlanting || !Singleton<GameWorld>.Instantiated) return true;
            Player player = Singleton<GameWorld>.Instance.MainPlayer;
            if (player == null || !(player.HandsController is Player.GrenadeHandsController hands) || !ClaymoreIds.IsClaymore(hands.Item))
            {
                return true;
            }

            __instance.Show("Claymore");
            return false;
        }

        private static void IdleStartPostfix(HandsIdling __instance)
        {
            var controller = __instance.Controller;
            if (controller == null || !ClaymoreIds.IsClaymore(controller.Item))
            {
                return;
            }

            HandsPose.Apply(controller.ControllerGameObject);
            HandsPose.HideKit(controller.ControllerGameObject);
            TripwireAssets.Preload();
            if (controller._player != null && controller._player.IsYourPlayer)
            {
                // Through the hands controller, not the operation: with Fika, the controller is what tells the
                // host (and the other players) that the hands went into plant mode.
                controller.ChangeFireMode(Weapon.EFireMode.greanadePlanting);
            }
        }

        private static bool PullRingPrefix(HandsIdling __instance)
        {
            // Bots that picked one up may still throw it; only players are forced to place it.
            var controller = __instance.Controller;
            if (controller == null || !ClaymoreIds.IsClaymore(controller.Item) || controller._player == null || !controller._player.IsYourPlayer)
            {
                return true;
            }

            controller.ChangeFireMode(Weapon.EFireMode.greanadePlanting);
            return false;
        }

        private static bool DropFinishedPrefix(HandsPlantOperation __instance)
        {
            var controller = __instance.Controller;
            if (__instance.PlantOperationState != HandsPlantOperation.EPlantOperationState.Planting ||
                __instance._plantingKit != null || controller == null || !ClaymoreIds.IsClaymore(controller.Item))
            {
                return true;
            }

            if (controller._player == null || !controller._player.IsYourPlayer)
            {
                // Another player's copy (a Fika host or client): its owner places the claymore. Just let
                // the hands finish, without vanilla's "no kits" error.
                __instance.PlantOperationState = HandsPlantOperation.EPlantOperationState.Idling;
                return true;
            }

            // The first-person carry places it with its own move; it replays this event once that is done.
            if (ClaymoreCarry.DeferDrop(__instance))
            {
                return false;
            }

            Player player = controller._player;
            TripwireVisualPlacer planner = player.TripwirePlanner;
            if (!TripwireAssets.Ready)
            {
                // Placing now would consume the claymore without spawning it; keep it in hand instead.
                Plugin.Log.LogError("Claymore not placed: the tripwire pool is not ready yet");
                NotificationManager.DisplaySingletonWarningNotification("Tripwire/PlantUnavailable".Localized());
                TripwireAssets.Preload();
                player.ClearPlanting();
            }
            else
            {
                TripwireAssets.EnsureTripwireManager();
                try
                {
                    player.InventoryController.PlantTripwire(controller.Item, null, planner.FirstPlantPosition, planner.SecondPlantPosition, result =>
                    {
                        player.ClearPlanting();
                        if (result.Failed)
                        {
                            NotificationManager.DisplaySingletonWarningNotification("Tripwire/PlantUnavailable".Localized());
                            Plugin.Log.LogError("Failed to place claymore: " + result.Error);
                        }
                    });
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogError("Failed to place claymore: " + ex);
                    player.ClearPlanting();
                }

                // The inventory operation finishes asynchronously; if it throws, vanilla never clears the
                // placement preview. Clear it ourselves if it is still up a moment later.
                Plugin.Instance.StartCoroutine(ClearStalePlacement(player, planner));
            }

            // Let the vanilla body skip its kit-based planting and run its bookkeeping.
            __instance.PlantOperationState = HandsPlantOperation.EPlantOperationState.Idling;
            return true;
        }

        /// <summary>
        /// Another player's copy that is mid-placement waits for the drop animation before it can be put away.
        /// A headless host plays no animation, and a placement the host refused never gets one either, so that
        /// copy would hold the claymore forever ("being modified") the moment its owner switches hands.
        /// Its owner has already finished: put it away now.
        /// </summary>
        private static bool RemoteHidePrefix(HandsPlantOperation __instance, Action onHidden)
        {
            var controller = __instance.Controller;
            if (__instance.PlantOperationState != HandsPlantOperation.EPlantOperationState.Planting ||
                controller == null || !ClaymoreIds.IsClaymore(controller.Item) ||
                controller._player == null || controller._player.IsYourPlayer)
            {
                return true;
            }

            __instance.PlantOperationState = HandsPlantOperation.EPlantOperationState.Planted;
            onHidden?.Invoke();
            return false;
        }

        /// <summary>While a placement waits on the carry's move, an idle event must not reset the placement.</summary>
        private static bool PlantIdleStartPrefix(HandsPlantOperation __instance)
        {
            return !ClaymoreCarry.IsDropPending(__instance);
        }

        private static IEnumerator ClearStalePlacement(Player player, TripwireVisualPlacer planner)
        {
            yield return new WaitForSeconds(2f);
            if (player != null && planner != null && player.TripwirePlanner == planner &&
                planner.TripwirePlanState == ETripwirePlanState.Planned)
            {
                Plugin.Log.LogWarning("Claymore placement did not finish; clearing the placement preview");
                player.ClearPlanting();
            }
        }

        private static void PlantStartPostfix(HandsPlantOperation __instance)
        {
            var controller = __instance.Controller;
            if (controller == null || !ClaymoreIds.IsClaymore(controller.Item) || controller._player == null || !controller._player.IsYourPlayer)
            {
                return;
            }

            TripwireAssets.Preload();
            try
            {
                SkipGrenadeArming(controller);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Could not skip the grenade arming animation: " + ex.Message);
            }

            // If the jump skipped the animation event that opens the placement, open it ourselves.
            Plugin.Instance.StartCoroutine(EnsurePlacementOpens(controller, __instance));
        }

        /// <summary>
        /// The vanilla way into plant mode (IDLE TO PLANT, f1_idle_to_mine) is a 4.4 s sequence of the hands
        /// tying the wire to the grenade's pin ring, which makes no sense for a claymore. Blend straight into
        /// the plant idle pose instead; the placement animation itself (FIRE PLANT) is kept.
        /// </summary>
        private static void SkipGrenadeArming(Player.GrenadeHandsController controller)
        {
            IAnimator animator = controller.FirearmsAnimator?.Animator;
            if (animator == null) return;

            if (animator is UnityAnimatorWrapper wrapper && wrapper.Animator != null)
            {
                int layer = wrapper.Animator.GetLayerIndex("Hands");
                wrapper.Animator.CrossFadeInFixedTime(PlantIdleState, 0.3f, layer >= 0 ? layer : HandsLayer);
            }
            else
            {
                animator.Play(PlantIdleState, HandsLayer, 0f);
            }

            AnimationControllerParametersTable.ResetTriggerFiremodeSwitch(animator);
        }

        private const string PlantIdleState = "IDLE PLANT";
        private const int HandsLayer = 1;

        private static IEnumerator EnsurePlacementOpens(Player.GrenadeHandsController controller, HandsPlantOperation operation)
        {
            yield return new WaitForSeconds(0.8f);
            if (controller != null && !controller.Destroyed && controller.CurrentOperation == operation &&
                operation.PlantOperationState == HandsPlantOperation.EPlantOperationState.StateIn)
            {
                operation.OnIdleStartAction();
            }
        }

        /// <summary>
        /// A claymore never goes back to throw mode. Refused here, where the hands controller asks first, so that
        /// with Fika the switch is not announced to the host either.
        /// </summary>
        private static bool PlantCanChangeFireModePrefix(HandsPlantOperation __instance, Weapon.EFireMode fireMode, ref bool __result)
        {
            var controller = __instance.Controller;
            if (fireMode != Weapon.EFireMode.grenadeThrowing || controller == null || !ClaymoreIds.IsClaymore(controller.Item))
            {
                return true;
            }

            __result = false;
            return false;
        }

        private static readonly AccessTools.FieldRef<HandsIdling, bool> IdleAnimationComplete =
            AccessTools.FieldRefAccess<HandsIdling, bool>("_idleAnimationComplete");

        /// <summary>
        /// Another player's claymore going into plant mode (Fika: the host and the other clients replaying it). The
        /// switch waits for the idle animation's event, which this copy of the player may never play (a headless
        /// host draws nothing); its owner already waited for it, so it is not waited for again.
        /// </summary>
        private static void IdleChangeFireModePrefix(HandsIdling __instance, Weapon.EFireMode fireMode)
        {
            var controller = __instance.Controller;
            if (fireMode != Weapon.EFireMode.greanadePlanting || controller == null || controller._player == null ||
                controller._player.IsYourPlayer || !ClaymoreIds.IsClaymore(controller.Item))
            {
                return;
            }

            IdleAnimationComplete(__instance) = true;
        }

        private static bool PlantChangeFireModePrefix(HandsPlantOperation __instance, Weapon.EFireMode fireMode)
        {
            // A claymore has no throw mode: switching back would only play the grenade's pin-back animation
            // and then return to plant mode.
            var controller = __instance.Controller;
            return fireMode != Weapon.EFireMode.grenadeThrowing || controller == null || !ClaymoreIds.IsClaymore(controller.Item);
        }

        private static readonly Func<AbstractAsyncOperation<PlantTripwireResult>, IResult> ExecuteAndFinish =
            AccessTools.MethodDelegate<Func<AbstractAsyncOperation<PlantTripwireResult>, IResult>>(
                AccessTools.Method(typeof(AbstractAsyncOperation<PlantTripwireResult>), "ExecuteAndFinish"));

        private static bool ExecuteInternalPrefix(InventoryPlantOperation __instance, ref Task<IResult> __result)
        {
            if (__instance._plantingKit != null || !ClaymoreIds.IsClaymore(__instance.Tripwire))
            {
                return true;
            }

            __result = Task.FromResult(ExecuteAndFinish(__instance));
            return false;
        }

        private static bool DescriptorPrefix(PlantTripwireOperationDescriptor __instance, IPlayer player, ref OperationCreationResult<EFT.InventoryLogic.Operations.AbstractOperation> __result)
        {
            if (__instance.PlantingKitId.HasValue || player.IsAI)
            {
                return true;
            }

            Option<Item> found = player.FindItemById(__instance.TripwireId);
            if (found.Failed || !(found.Value is ThrowWeap claymore) || !ClaymoreIds.IsClaymore(claymore))
            {
                return true;
            }

            // Only the host judges the line. A Fika client receives plants the host already accepted (its own
            // and other players'); refusing one there would leave that client without the claymore.
            Vector3 from = __instance.FromPosition;
            Vector3 to = __instance.ToPosition;
            if (ClaymoreRig.IsHost() && !HostLineValid(from, to, out string reason))
            {
                Plugin.Log.LogWarning($"Refused a claymore placement from {player.ProfileId}: {reason} " +
                                      $"(line {from} -> {to}, player at {player.Transform.position})");
                __result = new StringError("Invalid claymore position from player " + player.ProfileId + ".");
                return false;
            }

            var simulated = ItemManipulator.SimulatePlantTripwire(player.InventoryController, claymore, null);
            if (simulated.Failed)
            {
                __result = simulated.Error;
                return false;
            }

            __result = new InventoryPlantOperation(__instance.OperationId, player.InventoryController, simulated.Value, from, to, player);
            return false;
        }

        /// <summary>
        /// The host's check of a claymore line: the same rule as the placing client's preview (see
        /// <see cref="TripLineFan.LineBlocker"/>), plus vanilla's 20 cm height limit if the server's HeightCheck is on.
        /// </summary>
        private static bool HostLineValid(Vector3 from, Vector3 to, out string reason)
        {
            if (!TripLineFan.HeightAllowed(from, to))
            {
                reason = $"height difference {Mathf.Abs(to.y - from.y):0.00} m";
                return false;
            }

            string blocker = TripLineFan.LineBlocker(from, to);
            reason = blocker == null ? null : "blocked by " + blocker;
            return blocker == null;
        }

        /// <summary>
        /// Vanilla turns the null planting-kit id into a MongoID, which throws on an empty id.
        /// Offline nothing serializes the operation; with Fika a client sends it to the host, so a
        /// claymore (planted without a kit) would never reach the host. Leave the kit id unset instead.
        /// </summary>
        private static bool ToDescriptorPrefix(InventoryPlantOperation __instance, ref InventoryOperationDescriptor __result)
        {
            if (__instance._plantingKit != null)
            {
                return true;
            }

            __result = new PlantTripwireOperationDescriptor
            {
                Operation = __instance,
                TripwireId = __instance.Tripwire.Id,
                PlantingKitId = null,
                FromPosition = __instance._fromPosition,
                ToPosition = __instance._toPosition
            };
            return false;
        }

        /// <summary>
        /// A claymore's plant operation has no planting kit, but the operation still lists the kit among its
        /// items, as null. A Fika client waits for each item's owner before running a received operation and
        /// throws on the null, every frame: the plant never runs there, and every later inventory operation
        /// queues behind it, so planted, picked-up and disarmed claymores (and any other item) fall out of sync.
        /// </summary>
        private static void ItemsPostfix(EFT.InventoryLogic.Operations.AbstractOperation __instance, ref System.Collections.Generic.IEnumerable<Item> __result)
        {
            if (__instance is InventoryPlantOperation plant && plant._plantingKit == null)
            {
                __result = __result.Where(item => item != null);
            }
        }

        private static readonly AccessTools.FieldRef<PlayerInputTranslator, Player> InputPlayerRef =
            AccessTools.FieldRefAccess<PlayerInputTranslator, Player>("_player");

        /// <summary>
        /// Which reachable grenades the grenade key counts. It stops at once when it counts none, before it even looks
        /// at the selected grenade, so a claymore chosen in the grenade menu still counts: otherwise, with no other
        /// grenade on you, the key would draw nothing. Any other claymore is left out, so the random pick (when no
        /// grenade is selected) is never one.
        /// </summary>
        private static void GrenadeHotkeyFilterPostfix(PlayerInputTranslator __instance, ThrowWeap __0, ref bool __result)
        {
            if (!__result || !ClaymoreIds.IsClaymore(__0))
            {
                return;
            }

            ThrowWeap selected = InputPlayerRef(__instance)?.InventoryController?.Inventory?.Equipment?.TopPriorityGrenade;
            __result = selected == __0;
        }
    }
}
