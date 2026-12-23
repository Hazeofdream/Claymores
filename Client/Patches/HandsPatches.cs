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
using SPTushonka.Reflection.Il2Cpp;
using SPTushonka.Reflection.Patching;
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
        public static void Apply()
        {
            Patching.Enable(new GetPlantingKitPrefixPatch(AccessTools.Method(typeof(Player.BaseGrenadeHandsController), nameof(Player.BaseGrenadeHandsController.GetPlantingKit))));

            // SpawnOperation.Start is compiled into the controller's Spawn, so the draw is caught there.
            Patching.Enable(new SpawnStartPostfixPatch(AccessTools.Method(typeof(Player.GrenadeHandsController), nameof(Player.GrenadeHandsController.Spawn))));
            Patching.Enable(new PullRingPrefixPatch(AccessTools.Method(typeof(HandsIdling), nameof(HandsIdling.PullRingForHighThrow))));
            Patching.Enable(new PullRingPrefixPatch(AccessTools.Method(typeof(HandsIdling), nameof(HandsIdling.PullRingForLowThrow))));

            Patching.Enable(new DropFinishedPrefixPatch(AccessTools.Method(typeof(HandsPlantOperation), nameof(HandsPlantOperation.OnDropFinishedAction))));
            Patching.Enable(new RemoteHidePrefixPatch(AccessTools.Method(typeof(HandsPlantOperation), nameof(HandsPlantOperation.HideGrenade))));
            Patching.Enable(new PlantStartPostfixPatch(AccessTools.DeclaredMethod(typeof(HandsPlantOperation), "Start", Type.EmptyTypes)));
            Patching.Enable(new PlantIdleStartPrefixPatch(AccessTools.Method(typeof(HandsPlantOperation), nameof(HandsPlantOperation.OnIdleStartAction))));
            Patching.Enable(new PlantChangeFireModePrefixPatch(AccessTools.Method(typeof(HandsPlantOperation), nameof(HandsPlantOperation.ChangeFireMode))));
            Patching.Enable(new PlantCanChangeFireModePrefixPatch(AccessTools.Method(typeof(HandsPlantOperation), nameof(HandsPlantOperation.CanChangeFireMode))));
            Patching.Enable(new IdleChangeFireModePrefixPatch(AccessTools.Method(typeof(HandsIdling), nameof(HandsIdling.ChangeFireMode))));
            Patching.Enable(new ShowFireModePrefixPatch(AccessTools.Method(typeof(AmmoCountPanel), nameof(AmmoCountPanel.ShowFireMode))));

            Patching.Enable(new ExecuteInternalPrefixPatch(AccessTools.Method(typeof(InventoryPlantOperation), "ExecuteInternal")));
            Patching.Enable(new DescriptorPrefixPatch(AccessTools.Method(typeof(PlantTripwireOperationDescriptor), nameof(PlantTripwireOperationDescriptor.ToInventoryOperation))));
            Patching.Enable(new ToDescriptorPrefixPatch(AccessTools.Method(typeof(InventoryPlantOperation), nameof(InventoryPlantOperation.ToDescriptor))));
            Patching.Enable(new WaitingForForeignEventsPrefixPatch(AccessTools.Method(typeof(EFT.InventoryLogic.Operations.AbstractOperation), nameof(EFT.InventoryLogic.Operations.AbstractOperation.WaitingForForeignEvents))));

            // The grenade key draws the grenade selected in the G slot (the grenade menu sets it), or else a random
            // reachable one; never let the random pick be a claymore.
            MethodInfo filter = AccessTools.GetDeclaredMethods(typeof(PlayerInputTranslator))
                .FirstOrDefault(m => m.ReturnType == typeof(bool) && m.GetParameters().Length == 1 &&
                                     m.GetParameters()[0].ParameterType == typeof(ThrowWeap));
            if (filter != null)
            {
                Patching.Enable(new GrenadeHotkeyFilterPostfixPatch(filter));
            }
            else
            {
                Plugin.Log.LogWarning("Grenade hotkey filter not found; the grenade key may draw a claymore");
            }

            // And refuse a quick throw of a claymore however it is asked for: it would go off in the thrower's hand.
            var quickThrowArgs = new[] { typeof(ThrowWeap), typeof(Callback<IQuickGrenadeThrowController>), typeof(bool) };
            Patching.Enable(new QuickThrowPrefixPatch(AccessTools.DeclaredMethod(typeof(Player), nameof(Player.Proceed), quickThrowArgs)));
            Type fikaPlayer = AccessTools.TypeByName("Fika.Core.Main.Players.FikaPlayer");
            MethodInfo fikaQuickThrow = fikaPlayer == null ? null : AccessTools.DeclaredMethod(fikaPlayer, nameof(Player.Proceed), quickThrowArgs);
            if (fikaQuickThrow != null)
            {
                Patching.Enable(new QuickThrowPrefixPatch(fikaQuickThrow));
            }

            PatchFastGrenadeThrow();
        }

        /// <summary>
        /// Fast Grenade Throw quick-throws the first grenade of the quick-throw list. The list keeps claymores (the
        /// grenade wheel shows them), but its pick skips them for the next grenade.
        /// </summary>
        private static void PatchFastGrenadeThrow()
        {
            try
            {
                if (!BepInEx.Unity.IL2CPP.IL2CPPChainloader.Instance.Plugins.TryGetValue("com.vultify.fastgrenadethrow", out var fastThrow) ||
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

                Patching.Enable(new FastThrowPickPostfixPatch(pick));
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Could not patch Fast Grenade Throw's grenade pick: " + ex.Message);
            }
        }

        private sealed class FastThrowPickPostfixPatch : TargetPatch
        {
            public FastThrowPickPostfixPatch(MethodBase target) : base(target) { }

            [PatchPostfix]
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
        }

        private sealed class QuickThrowPrefixPatch : TargetPatch
        {
            public QuickThrowPrefixPatch(MethodBase target) : base(target) { }

            [PatchPrefix]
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
        }

        private sealed class GetPlantingKitPrefixPatch : TargetPatch
        {
            public GetPlantingKitPrefixPatch(MethodBase target) : base(target) { }

            [PatchPrefix]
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
        }

        private sealed class SpawnStartPostfixPatch : TargetPatch
        {
            public SpawnStartPostfixPatch(MethodBase target) : base(target) { }

            /// <summary>Drawing a claymore (any player): hide the F-1's tripwire kit props before they show.</summary>
            [PatchPostfix]
            private static void SpawnStartPostfix(Player.GrenadeHandsController __instance)
            {
                var controller = __instance;
                Seen("draw", controller);
                if (controller != null && ClaymoreIds.IsClaymore(controller.Item))
                {
                    HandsPose.Apply(controller.ControllerGameObject);
                    HandsPose.HideKit(controller.ControllerGameObject);
                    TripwireAssets.Preload();
                    if (controller._player != null && controller._player.IsYourPlayer)
                    {
                        Plugin.StartCoroutine(HurryIntoPlacement(controller));
                    }
                }
            }
        }

        /// <summary>Verbose log of a grenade hands step as the hooks see it: which item, whether it counts as a claymore, whose.</summary>
        private static void Seen(string step, Player.GrenadeHandsController controller)
        {
            if (Plugin.DebugLogging == null || !Plugin.DebugLogging.Value) return;
            try
            {
                Item item = controller?.Item;
                Player player = controller?._player;
                Plugin.Log.LogInfo($"[Claymore hands] {step}: {(controller == null ? "no controller" : controller.TypeName())}, " +
                                   $"item {(item == null ? "none" : item.TemplateId.ToString())} (claymore {ClaymoreIds.IsClaymore(item)}), " +
                                   $"player {(player == null ? "none" : player.TypeName() + (player.IsYourPlayer ? " (yours)" : ""))}, " +
                                   $"operation {controller?.CurrentOperation.TypeName()}");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[Claymore hands] {step}: could not describe: {ex.Message}");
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

            while (Alive() && controller.CurrentOperation.Is<Player.GrenadeHandsController.SpawnOperation>() && Time.time - start < DrawDoneBy)
                yield return null;
            if (!Alive()) yield break;
            var spawn = controller.CurrentOperation.As<Player.GrenadeHandsController.SpawnOperation>();
            if (spawn != null)
            {
                spawn.FastForward();
            }

            // Idle reached: into plant mode. Through the hands controller, not the operation: with Fika, the
            // controller is what tells the host (and the other players) that the hands went into plant mode.
            while (Alive() && controller.CurrentOperation.Is<HandsIdling>() && Time.time - start < IdleBy)
                yield return null;
            if (!Alive()) yield break;
            var idling = controller.CurrentOperation.As<HandsIdling>();
            if (idling != null)
            {
                idling.OnIdleStartAction();
                if (Alive() && controller.CurrentOperation.Is<HandsIdling>())
                {
                    controller.ChangeFireMode(Weapon.EFireMode.greanadePlanting);
                }
            }

            while (Alive() && controller.CurrentOperation.As<HandsPlantOperation>() is { } entering &&
                   entering.PlantOperationState == HandsPlantOperation.EPlantOperationState.StateIn && Time.time - start < PlacementOpenBy)
                yield return null;
            if (!Alive()) yield break;
            if (controller.CurrentOperation.As<HandsPlantOperation>() is { } plant && plant.PlantOperationState == HandsPlantOperation.EPlantOperationState.StateIn)
            {
                plant.OnIdleStartAction();
            }
        }

        private sealed class ShowFireModePrefixPatch : TargetPatch
        {
            public ShowFireModePrefixPatch(MethodBase target) : base(target) { }

            /// <summary>The fire-mode popup (bottom right): "Claymore" instead of "Tripwire" while holding one.</summary>
            [PatchPrefix]
            private static bool ShowFireModePrefix(AmmoCountPanel __instance, Weapon.EFireMode fireMode)
            {
                if (fireMode != Weapon.EFireMode.greanadePlanting || !Singleton<GameWorld>.Instantiated) return true;
                Player player = Singleton<GameWorld>.Instance.MainPlayer;
                var hands = player?.HandsController.As<Player.GrenadeHandsController>();
                if (hands == null || !ClaymoreIds.IsClaymore(hands.Item))
                {
                    return true;
                }

                __instance.Show("Claymore");
                return false;
            }
        }

        private sealed class PullRingPrefixPatch : TargetPatch
        {
            public PullRingPrefixPatch(MethodBase target) : base(target) { }

            [PatchPrefix]
            private static bool PullRingPrefix(HandsIdling __instance)
            {
                // Bots that picked one up may still throw it; only players are forced to place it.
                var controller = __instance.Controller;
                Seen("pull ring", controller);
                if (controller == null || !ClaymoreIds.IsClaymore(controller.Item) || controller._player == null || !controller._player.IsYourPlayer)
                {
                    return true;
                }

                controller.ChangeFireMode(Weapon.EFireMode.greanadePlanting);
                return false;
            }
        }

        private sealed class DropFinishedPrefixPatch : TargetPatch
        {
            public DropFinishedPrefixPatch(MethodBase target) : base(target) { }

            [PatchPrefix]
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
                    Plugin.StartCoroutine(ClearStalePlacement(player, planner));
                }

                // Let the vanilla body skip its kit-based planting and run its bookkeeping.
                __instance.PlantOperationState = HandsPlantOperation.EPlantOperationState.Idling;
                return true;
            }
        }

        private sealed class RemoteHidePrefixPatch : TargetPatch
        {
            public RemoteHidePrefixPatch(MethodBase target) : base(target) { }

            /// <summary>
            /// Another player's copy that is mid-placement waits for the drop animation before it can be put away.
            /// A headless host plays no animation, and a placement the host refused never gets one either, so that
            /// copy would hold the claymore forever ("being modified") the moment its owner switches hands.
            /// Its owner has already finished: put it away now.
            /// </summary>
            [PatchPrefix]
            private static bool RemoteHidePrefix(HandsPlantOperation __instance, Il2CppSystem.Action onHidden)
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
        }

        private sealed class PlantIdleStartPrefixPatch : TargetPatch
        {
            public PlantIdleStartPrefixPatch(MethodBase target) : base(target) { }

            /// <summary>While a placement waits on the carry's move, an idle event must not reset the placement.</summary>
            [PatchPrefix]
            private static bool PlantIdleStartPrefix(HandsPlantOperation __instance)
            {
                return !ClaymoreCarry.IsDropPending(__instance);
            }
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

        private sealed class PlantStartPostfixPatch : TargetPatch
        {
            public PlantStartPostfixPatch(MethodBase target) : base(target) { }

            [PatchPostfix]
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
                Plugin.StartCoroutine(EnsurePlacementOpens(controller, __instance));
            }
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

            if (animator.As<UnityAnimatorWrapper>() is { } wrapper && wrapper.Animator != null)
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

        private sealed class PlantCanChangeFireModePrefixPatch : TargetPatch
        {
            public PlantCanChangeFireModePrefixPatch(MethodBase target) : base(target) { }

            /// <summary>
            /// A claymore never goes back to throw mode. Refused here, where the hands controller asks first, so that
            /// with Fika the switch is not announced to the host either.
            /// </summary>
            [PatchPrefix]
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
        }


        private sealed class IdleChangeFireModePrefixPatch : TargetPatch
        {
            public IdleChangeFireModePrefixPatch(MethodBase target) : base(target) { }

            /// <summary>
            /// Another player's claymore going into plant mode (Fika: the host and the other clients replaying it). The
            /// switch waits for the idle animation's event, which this copy of the player may never play (a headless
            /// host draws nothing); its owner already waited for it, so it is not waited for again.
            /// </summary>
            [PatchPrefix]
            private static void IdleChangeFireModePrefix(HandsIdling __instance, Weapon.EFireMode fireMode)
            {
                var controller = __instance.Controller;
                if (fireMode != Weapon.EFireMode.greanadePlanting || controller == null || controller._player == null ||
                    controller._player.IsYourPlayer || !ClaymoreIds.IsClaymore(controller.Item))
                {
                    return;
                }

                __instance._idleAnimationComplete = true;
            }
        }

        private sealed class PlantChangeFireModePrefixPatch : TargetPatch
        {
            public PlantChangeFireModePrefixPatch(MethodBase target) : base(target) { }

            [PatchPrefix]
            private static bool PlantChangeFireModePrefix(HandsPlantOperation __instance, Weapon.EFireMode fireMode)
            {
                // A claymore has no throw mode: switching back would only play the grenade's pin-back animation
                // and then return to plant mode.
                var controller = __instance.Controller;
                return fireMode != Weapon.EFireMode.grenadeThrowing || controller == null || !ClaymoreIds.IsClaymore(controller.Item);
            }
        }

        private sealed class ExecuteInternalPrefixPatch : TargetPatch
        {
            public ExecuteInternalPrefixPatch(MethodBase target) : base(target) { }

            [PatchPrefix]
            private static bool ExecuteInternalPrefix(InventoryPlantOperation __instance, ref Il2CppSystem.Threading.Tasks.Task<IResult> __result)
            {
                if (__instance._plantingKit != null || !ClaymoreIds.IsClaymore(__instance.Tripwire))
                {
                    return true;
                }

                __result = Task.FromResult(__instance.ExecuteAndFinish()).ToIl2Cpp();
                return false;
            }
        }

        private sealed class DescriptorPrefixPatch : TargetPatch
        {
            public DescriptorPrefixPatch(MethodBase target) : base(target) { }

            [PatchPrefix]
            private static bool DescriptorPrefix(PlantTripwireOperationDescriptor __instance, IPlayer player, ref OperationCreationResult<EFT.InventoryLogic.Operations.AbstractOperation> __result)
            {
                if (__instance.PlantingKitId.HasValue || player.IsAI)
                {
                    return true;
                }

                Option<Item> found = player.FindItemById(__instance.TripwireId);
                ThrowWeap claymore = found.Failed ? null : found.Value.As<ThrowWeap>();
                if (claymore == null || !ClaymoreIds.IsClaymore(claymore))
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

        private sealed class ToDescriptorPrefixPatch : TargetPatch
        {
            public ToDescriptorPrefixPatch(MethodBase target) : base(target) { }

            /// <summary>
            /// Vanilla turns the null planting-kit id into a MongoID, which throws on an empty id.
            /// Offline nothing serializes the operation; with Fika a client sends it to the host, so a
            /// claymore (planted without a kit) would never reach the host. Leave the kit id unset instead.
            /// </summary>
            [PatchPrefix]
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
                    // PlantingKitId is left empty, as a new descriptor has it: assigning null to the game's
                    // nullable crashes under IL2CPP.
                    FromPosition = __instance._fromPosition,
                    ToPosition = __instance._toPosition
                };
                return false;
            }
        }

        private sealed class WaitingForForeignEventsPrefixPatch : TargetPatch
        {
            public WaitingForForeignEventsPrefixPatch(MethodBase target) : base(target) { }

            /// <summary>
            /// A claymore's plant operation has no planting kit, but the operation still lists the kit among its
            /// items, as null. A Fika client waits for each item's owner before running a received operation and
            /// throws on the null, every frame: the plant never runs there, and every later inventory operation
            /// queues behind it, so planted, picked-up and disarmed claymores (and any other item) fall out of sync.
            /// The claymore itself comes from the planting player's own inventory, which the operation's controller
            /// already holds, so there is nothing to wait for.
            /// </summary>
            [PatchPrefix]
            private static bool WaitingForForeignEventsPrefix(EFT.InventoryLogic.Operations.AbstractOperation __instance, ref bool __result)
            {
                var plant = __instance.TryCast<InventoryPlantOperation>();
                if (plant == null || plant._plantingKit != null)
                {
                    return true;
                }

                __result = false;
                return false;
            }
        }


        private sealed class GrenadeHotkeyFilterPostfixPatch : TargetPatch
        {
            public GrenadeHotkeyFilterPostfixPatch(MethodBase target) : base(target) { }

            /// <summary>
            /// Which reachable grenades the grenade key counts. It stops at once when it counts none, before it even looks
            /// at the selected grenade, so a claymore chosen in the grenade menu still counts: otherwise, with no other
            /// grenade on you, the key would draw nothing. Any other claymore is left out, so the random pick (when no
            /// grenade is selected) is never one.
            /// </summary>
            [PatchPostfix]
            private static void GrenadeHotkeyFilterPostfix(PlayerInputTranslator __instance, ThrowWeap __0, ref bool __result)
            {
                if (!__result || !ClaymoreIds.IsClaymore(__0))
                {
                    return;
                }

                ThrowWeap selected = __instance._player?.InventoryController?.Inventory?.Equipment?.TopPriorityGrenade;
                __result = selected == __0;
            }
        }
    }
}
