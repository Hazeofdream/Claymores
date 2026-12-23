using System;
using System.Reflection;
using System.Collections;
using System.Linq;
using Comfort.Common;
using EFT;
using EFT.InventoryLogic;
using EFT.SynchronizableObjects;
using EFT.UI;
using HarmonyLib;
using SPTushonka.Reflection.Il2Cpp;
using SPTushonka.Reflection.Patching;
using UnityEngine;

namespace Claymores.Client.Patches
{
    /// <summary>
    /// Actions on a planted claymore, offered through the tripwire's interaction sphere like a tripwire's
    /// "Disable".
    /// <list type="bullet">
    /// <item>Pick up: only the player who planted it. Instant: disarms it and takes it straight into the inventory
    /// (left on the ground if there is no room).</item>
    /// <item>Disarm: anyone. A timed action (faster with a multitool) that can be cancelled; it drops as loot,
    /// exactly like a disarmed tripwire.</item>
    /// </list>
    /// </summary>
    public static class InteractionPatches
    {
        private const string PickUpName = "Pick up claymore";
        private const string DisarmName = "Disarm claymore";
        private const float PickUpTimeout = 3f;


        public static void Apply()
        {
            Patching.Enable(new TripwireActionsPostfixPatch(AccessTools.Method(typeof(InteractionContextHelper), nameof(InteractionContextHelper.GetAvailableActions), new[] { typeof(GamePlayerOwner), typeof(TripwireInteractionTrigger) })));
            Patching.Enable(new HideoutInteractionsPostfixPatch(AccessTools.Method(typeof(HideoutPlayerOwner), nameof(HideoutPlayerOwner.InteractionsChangedHandler))));
        }

        private sealed class HideoutInteractionsPostfixPatch : TargetPatch
        {
            public HideoutInteractionsPostfixPatch(MethodBase target) : base(target) { }

            /// <summary>
            /// The hideout replaces the raid's interaction lookup with its own, which never considers tripwires, so a
            /// claymore (or any tripwire) there offers no actions. Offer the claymore's when it is what you look at.
            /// </summary>
            [PatchPostfix]
            private static void HideoutInteractionsPostfix(HideoutPlayerOwner __instance)
            {
                try
                {
                    Player player = __instance.Player;
                    if (player == null || player.InteractableObject != null || player.PlaceItemZone != null) return;

                    TripwireInteractionTrigger trigger = player.TripwireInteractionTrigger;
                    if (trigger == null || ClaymoreRig.ActiveOn(trigger.Tripwire) == null) return;

                    AvailableInteractionState state = InteractionContextHelper.GetAvailableActions(__instance, trigger);
                    if (state == null || state.Actions.Count == 0) return;
                    state.InitSelected();
                    __instance.AvailableInteractionState.Value = state;
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogError("Could not offer the claymore actions in the hideout: " + ex);
                }
            }
        }

        private sealed class TripwireActionsPostfixPatch : TargetPatch
        {
            public TripwireActionsPostfixPatch(MethodBase target) : base(target) { }

            [PatchPostfix]
            private static void TripwireActionsPostfix(GamePlayerOwner owner, TripwireInteractionTrigger tripwireInteraction,
                ref AvailableInteractionState __result)
            {
                TripwireSynchronizableObject tripwire = tripwireInteraction != null ? tripwireInteraction.Tripwire : null;
                if (owner == null || ClaymoreRig.ActiveOn(tripwire) == null)
                {
                    return;
                }

                var settings = ClaymoreSettings.Current.Trigger;
                var state = new AvailableInteractionState();
                if (tripwire.TripwireState == ETripwireState.Wait)
                {
                    bool own = tripwire.PlacerRaidId == owner.Player.RaidId;
                    if (own && settings.CanBePickedUp)
                    {
                        state.Actions.Add(new InteractionAction
                        {
                            Name = PickUpName,
                            Disabled = false,
                            Action = (System.Action)(() => PickUp(owner, tripwire)),
                        });
                    }
                    if (settings.CanBeDisarmed)
                    {
                        state.Actions.Add(TimedAction(owner, tripwire, DisarmName, "Tripwire/Interaction/DisablingText{0:F1}".Localized()));
                    }
                }
                Plugin.LogDebug($"Claymore {tripwire.ObjectId} actions offered: [{string.Join(", ", state.Actions.ToManagedList().Select(a => a.Name))}] " +
                                $"(state {tripwire.TripwireState}, placed by {tripwire.PlacerRaidId}, you are {owner.Player.RaidId})");
                __result = state;
            }
        }

        private static InteractionAction TimedAction(GamePlayerOwner owner, TripwireSynchronizableObject tripwire,
            string name, string progressText)
        {
            return new InteractionAction
            {
                Name = name,
                Disabled = tripwire.TripwireState != ETripwireState.Wait,
                Action = (System.Action)(() => Run(owner, tripwire, progressText)),
            };
        }

        /// <summary>Instant pick-up of one's own claymore: disarm it, then take the dropped item.</summary>
        private static void PickUp(GamePlayerOwner owner, TripwireSynchronizableObject tripwire)
        {
            owner.ClearInteractionState();
            if (tripwire.TripwireState != ETripwireState.Wait)
            {
                return;
            }

            Player player = owner.Player;
            ThrowWeap claymore = tripwire._originalGrenade;
            // Disarming makes it inert and drops it as loot (synced like a tripwire's grenade).
            player.TripwireInteraction(tripwire);
            if (claymore != null)
            {
                Plugin.StartCoroutine(TakeIntoInventory(player, claymore));
            }
        }

        private static void Run(GamePlayerOwner owner, TripwireSynchronizableObject tripwire, string progressText)
        {
            Player player = owner.Player;
            if (!player.CurrentState.Is<IdlePlayerState>())
            {
                owner.DisplayPreloaderUiNotification("Tripwire/Interaction/MustBeIdle".Localized());
                return;
            }

            bool hasMultiTool = player.Profile.Inventory.GetPlayerItems().OfType<MultiTool>().Any();
            var tripwireSettings = Singleton<GlobalConfiguration>.Instance.TripwiresSettings;
            float time = hasMultiTool ? tripwireSettings.MultitoolDefuseTimeSeconds : tripwireSettings.DefuseTimeSeconds;

            // Someone trips or shoots it meanwhile: stop.
            Il2CppSystem.Action<ETripwireState> onStateChanged = (Action<ETripwireState>)(_ =>
            {
                player.CurrentManagedState.Cancel();
                player.StopTripwireInteractionSound(isSuccess: false, hasMultiTool: false);
            });

            ShowProgress(owner, progressText, time);
            tripwire.add_OnStateChanged(onStateChanged);
            player.PlayTripwireInteractionSound(time, hasMultiTool);
            player.CurrentManagedState.Plant(enabled: true, multitool: true, time, successful =>
            {
                tripwire.remove_OnStateChanged(onStateChanged);
                CloseProgress(owner);
                owner.ClearInteractionState();
                player.StopTripwireInteractionSound(successful, hasMultiTool);
                if (!successful || tripwire.TripwireState != ETripwireState.Wait)
                {
                    return;
                }

                // Disarming makes it inert and drops it as loot (synced like a tripwire's grenade).
                player.TripwireInteraction(tripwire);
            });
        }

        // The raid's progress panel; the hideout has none, so it is skipped there.
        private static void ShowProgress(GamePlayerOwner owner, string text, float time)
        {
            try { owner.ShowObjectivesPanel(text, time); }
            catch (NullReferenceException) { }
        }

        private static void CloseProgress(GamePlayerOwner owner)
        {
            try { owner.CloseObjectivesPanel(); }
            catch (NullReferenceException) { }
        }

        /// <summary>
        /// Moves the dropped claymore into the inventory, as the loot "Take" action would. In multiplayer the loot
        /// can arrive a moment after the disarm, so this retries briefly; failing that, it stays on the ground.
        /// </summary>
        private static IEnumerator TakeIntoInventory(Player player, ThrowWeap claymore)
        {
            float giveUpAt = Time.time + PickUpTimeout;
            while (Time.time < giveUpAt)
            {
                if (player == null || !player.HealthController.IsAlive) yield break;

                InventoryController controller = player.InventoryController;
                if (IsLoot(claymore))
                {
                    var place = ItemManipulator.QuickFindAppropriatePlace(claymore, controller,
                        controller.Inventory.Equipment.Cast<CompoundItem>().AsIl2CppEnumerable(), ItemManipulator.EMoveItemOrder.PickUp, simulate: true);
                    if (place.Failed || !controller.CanExecute(place.Value))
                    {
                        NotificationManagerClassNotify("No room for the claymore: it was left on the ground");
                        yield break;
                    }

                    controller.RunNetworkTransaction(place.Value, (System.Action<IResult>)(result =>
                    {
                        if (result.Failed)
                        {
                            Plugin.Log.LogWarning("Could not pick up the claymore: " + result.Error);
                            NotificationManagerClassNotify("Could not pick up the claymore: it was left on the ground");
                        }
                        player.UpdateInteractionCast();
                    }));
                    yield break;
                }
                yield return null;
            }
            Plugin.Log.LogWarning("Claymore pick-up timed out; it was left on the ground");
        }

        /// <summary>Whether the item now lies in the world as loot (its own root, owned by a loot controller).</summary>
        private static bool IsLoot(Item item)
        {
            // Planted, it has no owner; dropped, it becomes the root of its own loot controller.
            ItemController owner = item.Owner.As<ItemController>();
            return owner != null && !owner.Is<InventoryController>() && owner.RootItem == item;
        }

        private static void NotificationManagerClassNotify(string message)
        {
            EFT.Communications.NotificationManager.DisplaySingletonWarningNotification(message);
        }
    }
}
