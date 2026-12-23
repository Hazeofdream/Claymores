using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Comfort.Common;
using EFT;
using EFT.InventoryLogic;
using HarmonyLib;

namespace Claymores.Client
{
    /// <summary>
    /// With Debug > Verbose logging on, writes every step a claymore's hands go through (draw, idle, plant mode,
    /// placing, putting away), every hands switch to or from a claymore with its result, and every inventory
    /// activity that starts or ends (an activity that starts and never ends is what leaves an item "being
    /// modified"). On a Fika host this covers the other players' copies too. Its hooks are patched in only while
    /// verbose logging is on, and taken out again when it is turned off.
    /// </summary>
    internal static class ClaymoreTrace
    {
        private static bool On => Plugin.DebugLogging != null && Plugin.DebugLogging.Value;

        private static Harmony _harmony;

        /// <summary>Patches the trace in or out to match the verbose logging setting.</summary>
        public static void Refresh()
        {
            if (On && _harmony == null)
            {
                _harmony = new Harmony("com.claymores.mon50.client.trace");
                try
                {
                    Apply(_harmony);
                }
                catch
                {
                    _harmony.UnpatchSelf();
                    _harmony = null;
                    throw;
                }
            }
            else if (!On && _harmony != null)
            {
                _harmony.UnpatchSelf();
                _harmony = null;
            }
        }

        private static void Apply(Harmony harmony)
        {
            var step = new HarmonyMethod(typeof(ClaymoreTrace), nameof(StepPrefix));
            Type hands = typeof(Player.GrenadeHandsController);

            void Steps(Type type, params string[] names)
            {
                if (type == null) return;
                foreach (string name in names)
                {
                    foreach (MethodInfo method in AccessTools.GetDeclaredMethods(type).Where(m => m.Name == name && !m.IsAbstract))
                    {
                        harmony.Patch(method, prefix: step);
                    }
                }
            }

            Steps(hands, "ChangeFireMode", "PlantTripwire", "Execute");
            Steps(typeof(Player.GrenadeHandsController.SpawnOperation), "Start", "OnDrawCompleteAction", "HideGrenade", "FastForward");
            Steps(typeof(Player.GrenadeHandsController.Idling), "Start", "OnIdleStartAction", "ChangeFireMode", "HideGrenade", "Execute");
            Steps(typeof(Player.GrenadeHandsController.PlantTripwireOperation), "Start", "OnIdleStartAction", "PlantTripwire",
                "OnDropFinishedAction", "HideGrenade", "FastForward", "OnEnd", "ChangeFireMode", "Execute", "PutGrenadeBack");
            Steps(typeof(Player.GrenadeHandsController.Remove), "Start", "OnHideCompleteActionAction", "FastForward");
            // Fika's copy of another player's plant mode, on a host or on other clients.
            Steps(AccessTools.TypeByName("Fika.Core.Main.ObservedClasses.HandsControllers.ObservedTripwireState"),
                "Start", "OnIdleStartAction", "PlantTripwire", "Execute");
            // The quick grenade key.
            Steps(typeof(PlayerInputTranslator), "vmethod_1");

            harmony.Patch(AccessTools.Method(typeof(Player), nameof(Player.TryProceed), new[] { typeof(Item), typeof(Callback<IHandsController>), typeof(bool) }),
                prefix: new HarmonyMethod(typeof(ClaymoreTrace), nameof(TryProceedPrefix)));

            // How another player's copy switches its hands (on a Fika host, every client's).
            Type observed = AccessTools.TypeByName("Fika.Core.Main.Players.ObservedPlayer");
            if (observed != null)
            {
                foreach (MethodInfo method in AccessTools.GetDeclaredMethods(observed).Where(m => m.Name == "Proceed" &&
                             m.GetParameters().Length > 0 && typeof(Item).IsAssignableFrom(m.GetParameters()[0].ParameterType)))
                {
                    harmony.Patch(method, prefix: new HarmonyMethod(typeof(ClaymoreTrace), nameof(RemoteProceedPrefix)));
                }
            }

            // Looking at a claymore: whether the aim reaches its interaction sphere (logged on change).
            harmony.Patch(AccessTools.Method(typeof(Player), nameof(Player.TripwireInteractionRaycast)),
                prefix: new HarmonyMethod(typeof(ClaymoreTrace), nameof(TripwireRaycastPrefix)));

            // The grenade menu (hold the grenade key and scroll): what it lists, what was chosen, and the draw.
            harmony.Patch(AccessTools.Method(typeof(EFT.UI.GrenadeSelector), nameof(EFT.UI.GrenadeSelector.ShowGrenades)),
                postfix: new HarmonyMethod(typeof(ClaymoreTrace), nameof(MenuShownPostfix)));
            harmony.Patch(AccessTools.Method(typeof(EFT.UI.GrenadeSelector), nameof(EFT.UI.GrenadeSelector.SetResult)),
                prefix: new HarmonyMethod(typeof(ClaymoreTrace), nameof(MenuResultPrefix)));
            harmony.Patch(AccessTools.Method(typeof(Player), nameof(Player.SetInHands), new[] { typeof(ThrowWeap), typeof(Callback<IGrenadeController>) }),
                prefix: new HarmonyMethod(typeof(ClaymoreTrace), nameof(SetGrenadeInHandsPrefix)));

            harmony.Patch(AccessTools.Method(typeof(ItemController), nameof(ItemController.ProcessActivity)),
                postfix: new HarmonyMethod(typeof(ClaymoreTrace), nameof(ActivityPostfix)));
        }

        private static void StepPrefix(object __instance, MethodBase __originalMethod, object[] __args)
        {
            if (!On) return;
            try
            {
                string step = __originalMethod.DeclaringType?.Name + "." + __originalMethod.Name;
                if (__instance is PlayerInputTranslator input)
                {
                    Player owner = Traverse.Create(input).Field("_player").GetValue<Player>();
                    ThrowWeap top = owner?.InventoryController?.Inventory?.Equipment?.TopPriorityGrenade;
                    if (owner != null && (ClaymoreIds.IsClaymore(top) || IsClaymore(owner.HandsController?.Item) ||
                                          (owner.InventoryController?.GetThrowablePriorityGrenadesList()?.Any(IsClaymore) ?? false)))
                    {
                        Write(owner, $"quick grenade key: top-priority grenade {Name(top)}, hands {Describe(owner.HandsController)}");
                    }
                    return;
                }

                Player.GrenadeHandsController controller = __instance as Player.GrenadeHandsController ??
                    (__instance as Player.GrenadeHandsController.GrenadeHandsOperation)?.Controller;
                if (controller == null || !ClaymoreIds.IsClaymore(controller.Item)) return;

                string args = __args == null || __args.Length == 0 ? "" :
                    " (" + string.Join(", ", __args.Select(a => a is Delegate ? "callback" : a?.ToString() ?? "null")) + ")";
                Write(controller._player, $"{step}{args}; {Describe(controller)}");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Claymore trace failed: " + ex.Message);
            }
        }

        private static string _lastRaycast;

        private static void TripwireRaycastPrefix(Player __instance, UnityEngine.GameObject interactive)
        {
            if (!On || !__instance.IsYourPlayer) return;
            try
            {
                var trigger = interactive != null ? interactive.GetComponent<EFT.SynchronizableObjects.TripwireInteractionTrigger>() : null;
                string seen = trigger == null || ClaymoreRig.ActiveOn(trigger.Tripwire) == null
                    ? null
                    : $"aim on claymore {trigger.Tripwire.ObjectId}'s interaction sphere, " +
                      $"{(trigger.DistanceCheck(__instance.Position) ? "within reach" : "out of reach")}, state {trigger.Tripwire.TripwireState}";
                if (seen == _lastRaycast) return;
                _lastRaycast = seen;
                Write(__instance, seen ?? "aim off the claymore");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Claymore trace failed: " + ex.Message);
            }
        }

        private static void MenuShownPostfix(EFT.UI.GrenadeSelector __instance, ThrowWeap priorityGrenade, InventoryController inventoryController)
        {
            if (!On) return;
            try
            {
                var listed = inventoryController?.GetThrowablePriorityGrenadesList() ?? new List<ThrowWeap>();
                Plugin.Log.LogInfo($"[Claymore trace] grenade menu opened: slot shows {Name(priorityGrenade)}, " +
                                   $"lists {listed.Count}: [{string.Join(", ", listed.Select(g => Name(g)))}]");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Claymore trace failed: " + ex.Message);
            }
        }

        private static void MenuResultPrefix(EFT.UI.GrenadeSelector __instance, ThrowWeap result)
        {
            if (!On || !__instance.IsShown) return;
            Plugin.Log.LogInfo($"[Claymore trace] grenade menu closed: chose {Name(result)}");
        }

        private static void SetGrenadeInHandsPrefix(Player __instance, ThrowWeap throwWeap, ref Callback<IGrenadeController> callback)
        {
            if (!On) return;
            try
            {
                Player player = __instance;
                string what = $"{Name(player.HandsController?.Item)} -> {Name(throwWeap)}";
                Write(player, $"grenade drawn by the menu, {what}; {Describe(player.HandsController)}");
                Callback<IGrenadeController> original = callback;
                callback = result =>
                {
                    Write(player, result.Failed ? $"menu draw {what} failed: {result.Error}" : $"menu draw {what} done");
                    original?.Invoke(result);
                };
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Claymore trace failed: " + ex.Message);
            }
        }

        private static void TryProceedPrefix(Player __instance, Item item, ref Callback<IHandsController> completeCallback)
        {
            if (!On) return;
            try
            {
                Item current = __instance.HandsController?.Item;
                if (!IsClaymore(item) && !IsClaymore(current)) return;

                Player player = __instance;
                string what = $"{Name(current)} -> {Name(item)}";
                Write(player, $"hands switch {what} requested; {Describe(player.HandsController)}");
                Callback<IHandsController> original = completeCallback;
                completeCallback = result =>
                {
                    Write(player, result.Failed ? $"hands switch {what} failed: {result.Error}" : $"hands switch {what} done");
                    original?.Invoke(result);
                };
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Claymore trace failed: " + ex.Message);
            }
        }

        private static void RemoteProceedPrefix(Player __instance, object[] __args)
        {
            if (!On) return;
            try
            {
                Item item = __args.Length > 0 ? __args[0] as Item : null;
                Item current = __instance.HandsController?.Item;
                if (!IsClaymore(item) && !IsClaymore(current)) return;
                Write(__instance, $"copy switches hands {Name(current)} -> {Name(item)}; {Describe(__instance.HandsController)}");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Claymore trace failed: " + ex.Message);
            }
        }

        private static void ActivityPostfix(ItemController __instance, ItemEventArgs args)
        {
            if (!On || !(__instance is InventoryController) || args == null) return;
            try
            {
                // Players only: bots move loot about all the time.
                Player owner = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance.GetAlivePlayerByProfileID(__instance.ID) : null;
                if (owner != null && owner.IsAI) return;

                Plugin.Log.LogInfo($"[Claymore trace] {__instance.Name}: {args.GetType().Name} {args.Status} {Name(args.Item)}; " +
                                   $"open activities: {__instance.ActiveEvents.Count}" +
                                   (__instance.ActiveEvents.Count > 0
                                       ? " [" + string.Join(", ", __instance.ActiveEvents.Select(e => e.GetType().Name + " " + Name(e.Item))) + "]"
                                       : ""));
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Claymore trace failed: " + ex.Message);
            }
        }

        private static bool IsClaymore(Item item) => item is ThrowWeap weapon && ClaymoreIds.IsClaymore(weapon);

        private static string Name(Item item) => item == null ? "nothing" : item.ShortName.Localized() + " " + ShortId(item.Id);

        private static string ShortId(string id) => string.IsNullOrEmpty(id) || id.Length < 6 ? id : id.Substring(id.Length - 6);

        private static string Describe(Player.AbstractHandsController hands)
        {
            if (hands == null) return "no hands controller";
            string text = hands.GetType().Name + " holding " + Name(hands.Item);
            if (hands is Player.GrenadeHandsController grenade)
            {
                var operation = grenade.CurrentHandsOperation;
                text += ", operation " + (operation == null ? "none" : operation.GetType().Name + " " + operation.State);
                if (operation is Player.GrenadeHandsController.PlantTripwireOperation plant)
                {
                    text += " " + plant.PlantOperationState;
                }
            }
            return text;
        }

        private static void Write(Player player, string message)
        {
            string who = player == null ? "?" :
                (player.IsYourPlayer ? "you" : "copy of " + (player.Profile?.Nickname ?? player.ProfileId));
            string world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance.GetType().Name : "no world";
            Plugin.Log.LogInfo($"[Claymore trace] [{world}] [{who}] {message}");
        }
    }
}
