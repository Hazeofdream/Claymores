using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Comfort.Common;
using EFT;
using EFT.InventoryLogic;
using HarmonyLib;
using SPTushonka.Reflection.Il2Cpp;
using SPTushonka.Reflection.Patching;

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

        private static List<ModulePatch> _patches;

        /// <summary>Patches the trace in or out to match the verbose logging setting.</summary>
        public static void Refresh()
        {
            if (On && _patches == null)
            {
                _patches = new List<ModulePatch>();
                Apply();
            }
            else if (!On && _patches != null)
            {
                foreach (ModulePatch patch in _patches)
                {
                    try
                    {
                        patch.Disable();
                    }
                    catch (Exception ex)
                    {
                        Plugin.Log.LogWarning($"Claymore trace: could not take out {patch.GetType().Name}: {ex.Message}");
                    }
                }
                _patches = null;
            }
        }

        private static void Apply()
        {
            Type hands = typeof(Player.GrenadeHandsController);

            void Steps(Type type, params string[] names)
            {
                if (type == null) return;
                foreach (string name in names)
                {
                    foreach (MethodInfo method in AccessTools.GetDeclaredMethods(type).Where(m => m.Name == name && !m.IsAbstract))
                    {
                        Patching.Enable(new StepPrefixPatch(method), _patches);
                    }
                }
            }

            Steps(hands, "ChangeFireMode", "PlantTripwire", "Execute");
            // Not SpawnOperation.FastForward or Idling.OnIdleStartAction: the game shares their code with unrelated methods.
            Steps(typeof(Player.GrenadeHandsController.SpawnOperation), "Start", "OnDrawCompleteAction", "HideGrenade");
            Steps(typeof(Player.GrenadeHandsController.Idling), "Start", "ChangeFireMode", "HideGrenade", "Execute");
            Steps(typeof(Player.GrenadeHandsController.PlantTripwireOperation), "Start", "OnIdleStartAction", "PlantTripwire",
                "OnDropFinishedAction", "HideGrenade", "FastForward", "OnEnd", "ChangeFireMode", "Execute", "PutGrenadeBack");
            Steps(typeof(Player.GrenadeHandsController.Remove), "Start", "OnHideCompleteActionAction", "FastForward");
            // Fika's copy of another player's plant mode, on a host or on other clients.
            Steps(AccessTools.TypeByName("Fika.Core.Main.ObservedClasses.HandsControllers.ObservedTripwireState"),
                "Start", "OnIdleStartAction", "PlantTripwire", "Execute");
            // The quick grenade key.
            Steps(typeof(PlayerInputTranslator), nameof(PlayerInputTranslator.SetRandomGrenadeInHands));

            Patching.Enable(new TryProceedPrefixPatch(AccessTools.Method(typeof(Player), nameof(Player.TryProceed), new[] { typeof(Item), typeof(Callback<IHandsController>), typeof(bool) })), _patches);

            // How another player's copy switches its hands (on a Fika host, every client's).
            Type observed = AccessTools.TypeByName("Fika.Core.Main.Players.ObservedPlayer");
            if (observed != null)
            {
                foreach (MethodInfo method in AccessTools.GetDeclaredMethods(observed).Where(m => m.Name == "Proceed" &&
                             m.GetParameters().Length > 0 && typeof(Item).IsAssignableFrom(m.GetParameters()[0].ParameterType)))
                {
                    Patching.Enable(new RemoteProceedPrefixPatch(method), _patches);
                }
            }

            // Looking at a claymore: whether the aim reaches its interaction sphere (logged on change).
            Patching.Enable(new TripwireRaycastPrefixPatch(AccessTools.Method(typeof(Player), nameof(Player.TripwireInteractionRaycast))), _patches);

            // The grenade menu (hold the grenade key and scroll): what it lists, what was chosen, and the draw.
            Patching.Enable(new MenuShownPostfixPatch(AccessTools.Method(typeof(EFT.UI.GrenadeSelector), nameof(EFT.UI.GrenadeSelector.ShowGrenades))), _patches);
            Patching.Enable(new MenuResultPrefixPatch(AccessTools.Method(typeof(EFT.UI.GrenadeSelector), nameof(EFT.UI.GrenadeSelector.SetResult))), _patches);
            Patching.Enable(new SetGrenadeInHandsPrefixPatch(AccessTools.Method(typeof(Player), nameof(Player.SetInHands), new[] { typeof(ThrowWeap), typeof(Callback<IGrenadeController>) })), _patches);

            Patching.Enable(new ActivityPostfixPatch(AccessTools.Method(typeof(ItemController), nameof(ItemController.ProcessActivity))), _patches);

            // The two-handed carry's traced frames: the game's steps after VisualPass that may move the arms or
            // the claymore (the carry's own passes around the FOV step log themselves).
            foreach (string step in new[] { nameof(Player.ExecuteLocalSceneIkBatch), nameof(Player.ApplyLocalSceneIkPostBatch) })
            {
                Patching.Enable(new CarryStepPrefixPatch(AccessTools.Method(typeof(Player), step)), _patches);
                Patching.Enable(new CarryStepPostfixPatch(AccessTools.Method(typeof(Player), step)), _patches);
            }
            Patching.Enable(new CarryEndPrefixPatch(AccessTools.Method(typeof(Player), nameof(Player.EndLocalSceneIkLateUpdate))), _patches);
            MethodInfo kinematics = AccessTools.Method(typeof(PlayerBones), nameof(PlayerBones.Kinematics));
            Patching.Enable(new KinematicsPrefixPatch(kinematics), _patches);
            Patching.Enable(new KinematicsPostfixPatch(kinematics), _patches);
        }

        private sealed class CarryStepPrefixPatch : TargetPatch
        {
            public CarryStepPrefixPatch(MethodBase target) : base(target) { }

            [PatchPrefix]
            private static void CarryStepPrefix(MethodBase __originalMethod)
            {
                if (ClaymoreCarry.Tracing) ClaymoreCarry.Checkpoint("before " + __originalMethod.Name);
            }
        }

        private sealed class CarryStepPostfixPatch : TargetPatch
        {
            public CarryStepPostfixPatch(MethodBase target) : base(target) { }

            [PatchPostfix]
            private static void CarryStepPostfix(MethodBase __originalMethod)
            {
                if (ClaymoreCarry.Tracing) ClaymoreCarry.Checkpoint("after " + __originalMethod.Name);
            }
        }

        private sealed class CarryEndPrefixPatch : TargetPatch
        {
            public CarryEndPrefixPatch(MethodBase target) : base(target) { }

            [PatchPrefix]
            private static void CarryEndPrefix(Player player)
            {
                if (ClaymoreCarry.Tracing && player != null && player.IsYourPlayer) ClaymoreCarry.Checkpoint("before our player's EndLocalSceneIkLateUpdate");
            }
        }

        private sealed class KinematicsPrefixPatch : TargetPatch
        {
            public KinematicsPrefixPatch(MethodBase target) : base(target) { }

            [PatchPrefix]
            private static void KinematicsPrefix(PlayerBones __instance)
            {
                if (ClaymoreCarry.Tracing && ClaymoreCarry.IsCarrier(__instance)) ClaymoreCarry.Checkpoint("before PlayerBones.Kinematics");
            }
        }

        private sealed class KinematicsPostfixPatch : TargetPatch
        {
            public KinematicsPostfixPatch(MethodBase target) : base(target) { }

            [PatchPostfix]
            private static void KinematicsPostfix(PlayerBones __instance)
            {
                if (ClaymoreCarry.Tracing && ClaymoreCarry.IsCarrier(__instance)) ClaymoreCarry.Checkpoint("after PlayerBones.Kinematics");
            }
        }

        private sealed class StepPrefixPatch : TargetPatch
        {
            public StepPrefixPatch(MethodBase target) : base(target) { }

            [PatchPrefix]
            private static void StepPrefix(object __instance, MethodBase __originalMethod)
            {
                if (!On) return;
                try
                {
                    string step = __originalMethod.DeclaringType?.Name + "." + __originalMethod.Name;
                    var native = __instance as Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase;
                    if (native == null) return;

                    PlayerInputTranslator input = native.TryCast<PlayerInputTranslator>();
                    if (input != null)
                    {
                        Player owner = input._player;
                        ThrowWeap top = owner?.InventoryController?.Inventory?.Equipment?.TopPriorityGrenade;
                        if (owner != null && (ClaymoreIds.IsClaymore(top) || IsClaymore(owner.HandsController?.Item) ||
                                              (owner.InventoryController?.GetThrowablePriorityGrenadesList()?.ToManagedList().Any(IsClaymore) ?? false)))
                        {
                            Write(owner, $"quick grenade key: top-priority grenade {Name(top)}, hands {Describe(owner.HandsController)}");
                        }
                        return;
                    }

                    Player.GrenadeHandsController controller = native.TryCast<Player.GrenadeHandsController>() ??
                        native.TryCast<Player.GrenadeHandsController.GrenadeHandsOperation>()?.Controller;
                    if (controller == null || !ClaymoreIds.IsClaymore(controller.Item)) return;

                    Write(controller._player, $"{step}; {Describe(controller)}");
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning("Claymore trace failed: " + ex.Message);
                }
            }
        }

        private static string _lastRaycast;

        private sealed class TripwireRaycastPrefixPatch : TargetPatch
        {
            public TripwireRaycastPrefixPatch(MethodBase target) : base(target) { }

            [PatchPrefix]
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
        }

        private sealed class MenuShownPostfixPatch : TargetPatch
        {
            public MenuShownPostfixPatch(MethodBase target) : base(target) { }

            [PatchPostfix]
            private static void MenuShownPostfix(EFT.UI.GrenadeSelector __instance, ThrowWeap priorityGrenade, InventoryController inventoryController)
            {
                if (!On) return;
                try
                {
                    var listed = inventoryController?.GetThrowablePriorityGrenadesList()?.ToManagedList() ?? new List<ThrowWeap>();
                    Plugin.Log.LogInfo($"[Claymore trace] grenade menu opened: slot shows {Name(priorityGrenade)}, " +
                                       $"lists {listed.Count}: [{string.Join(", ", listed.Select(g => Name(g)))}]");
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning("Claymore trace failed: " + ex.Message);
                }
            }
        }

        private sealed class MenuResultPrefixPatch : TargetPatch
        {
            public MenuResultPrefixPatch(MethodBase target) : base(target) { }

            [PatchPrefix]
            private static void MenuResultPrefix(EFT.UI.GrenadeSelector __instance, ThrowWeap result)
            {
                if (!On || !__instance.IsShown) return;
                Plugin.Log.LogInfo($"[Claymore trace] grenade menu closed: chose {Name(result)}");
            }
        }

        private sealed class SetGrenadeInHandsPrefixPatch : TargetPatch
        {
            public SetGrenadeInHandsPrefixPatch(MethodBase target) : base(target) { }

            [PatchPrefix]
            private static void SetGrenadeInHandsPrefix(Player __instance, ThrowWeap throwWeap, ref Callback<IGrenadeController> callback)
            {
                if (!On) return;
                try
                {
                    Player player = __instance;
                    string what = $"{Name(player.HandsController?.Item)} -> {Name(throwWeap)}";
                    Write(player, $"grenade drawn by the menu, {what}; {Describe(player.HandsController)}");
                    Callback<IGrenadeController> original = callback;
                    callback = (Action<Result<IGrenadeController>>)(result =>
                    {
                        Write(player, result.Failed ? $"menu draw {what} failed: {result.Error}" : $"menu draw {what} done");
                        original?.Invoke(result);
                    });
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning("Claymore trace failed: " + ex.Message);
                }
            }
        }

        private sealed class TryProceedPrefixPatch : TargetPatch
        {
            public TryProceedPrefixPatch(MethodBase target) : base(target) { }

            [PatchPrefix]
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
                    completeCallback = (Action<Result<IHandsController>>)(result =>
                    {
                        Write(player, result.Failed ? $"hands switch {what} failed: {result.Error}" : $"hands switch {what} done");
                        original?.Invoke(result);
                    });
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning("Claymore trace failed: " + ex.Message);
                }
            }
        }

        private sealed class RemoteProceedPrefixPatch : TargetPatch
        {
            public RemoteProceedPrefixPatch(MethodBase target) : base(target) { }

            [PatchPrefix]
            private static void RemoteProceedPrefix(Player __instance, Item __0)
            {
                if (!On) return;
                try
                {
                    Item item = __0;
                    Item current = __instance.HandsController?.Item;
                    if (!IsClaymore(item) && !IsClaymore(current)) return;
                    Write(__instance, $"copy switches hands {Name(current)} -> {Name(item)}; {Describe(__instance.HandsController)}");
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning("Claymore trace failed: " + ex.Message);
                }
            }
        }

        private sealed class ActivityPostfixPatch : TargetPatch
        {
            public ActivityPostfixPatch(MethodBase target) : base(target) { }

            [PatchPostfix]
            private static void ActivityPostfix(ItemController __instance, ItemEventArgs args)
            {
                if (!On || !__instance.Is<InventoryController>() || args == null) return;
                try
                {
                    // Players only: bots move loot about all the time.
                    Player owner = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance.GetAlivePlayerByProfileID(__instance.ID) : null;
                    if (owner != null && owner.IsAI) return;

                    Plugin.Log.LogInfo($"[Claymore trace] {__instance.Name}: {args.TypeName()} {args.Status} {Name(args.Item)}; " +
                                       $"open activities: {__instance.ActiveEvents.Count}" +
                                       (__instance.ActiveEvents.Count > 0
                                           ? " [" + string.Join(", ", __instance.ActiveEvents.Select(e => e.TypeName() + " " + Name(e.Item))) + "]"
                                           : ""));
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning("Claymore trace failed: " + ex.Message);
                }
            }
        }

        private static bool IsClaymore(Item item) => ClaymoreIds.IsClaymore(item.As<ThrowWeap>());

        private static string Name(Item item) => item == null ? "nothing" : item.ShortName.Localized() + " " + ShortId(item.Id);

        private static string ShortId(string id) => string.IsNullOrEmpty(id) || id.Length < 6 ? id : id.Substring(id.Length - 6);

        private static string Describe(Player.AbstractHandsController hands)
        {
            if (hands == null) return "no hands controller";
            string text = hands.TypeName() + " holding " + Name(hands.Item);
            var grenade = hands.As<Player.GrenadeHandsController>();
            if (grenade != null)
            {
                var operation = grenade.CurrentHandsOperation;
                text += ", operation " + (operation == null ? "none" : operation.TypeName() + " " + operation.State);
                var plant = operation.As<Player.GrenadeHandsController.PlantTripwireOperation>();
                if (plant != null)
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
            string world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance.TypeName() : "no world";
            Plugin.Log.LogInfo($"[Claymore trace] [{world}] [{who}] {message}");
        }
    }
}
