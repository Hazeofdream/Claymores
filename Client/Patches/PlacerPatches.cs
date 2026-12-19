using System.Collections.Generic;
using System.Reflection;
using Comfort.Common;
using EFT;
using EFT.Communications;
using EFT.InventoryLogic;
using EFT.PrefabSettings;
using EFT.SynchronizableObjects;
using HarmonyLib;
using UnityEngine;

namespace Claymores.Client.Patches
{
    /// <summary>
    /// Claymore placement on top of the vanilla tripwire planner.
    /// Stage 1 (FirstPlant): the claymore ghost follows the aim point and faces away from the player,
    /// with its trip lines already drawn. Fire locks the claymore in place.
    /// Stage 2 (SecondPlant): aiming swings the trip lines around the locked claymore.
    /// Fire confirms (vanilla plant animation and inventory operation), alt-fire goes back to stage 1.
    /// At the end FirstPlantPosition holds the main line's anchor and SecondPlantPosition the claymore,
    /// which is the vanilla layout: the grenade sits at the second point facing the first.
    /// </summary>
    public class ClaymorePlacerState : MonoBehaviour
    {
        public bool Active;
        public Vector3 LockedClaymore;
        public Vector3 Facing = Vector3.forward;
        public bool HeightValid = true;
        public bool LengthValid = true;
        /// <summary>Why the current spot is refused, in words; null when it is allowed.</summary>
        public string Reason;
        public readonly List<GameObject> ExtraPegs = new List<GameObject>();
        public readonly List<TripwireProceduralMesh> ExtraLines = new List<TripwireProceduralMesh>();
        /// <summary>The preview line's own shape, for when the shared preview is used for a vanilla grenade again.</summary>
        internal LineMeshes.Shape VanillaLine = new LineMeshes.Shape { Width = 1f, SegmentLength = 1f };

        /// <summary>Wire thickness of the preview lines: the configured one for a claymore, the original otherwise.</summary>
        public void SetLineWidth(TripwireVisualPlacer placer, bool claymore)
        {
            if (claymore) LineMeshes.SetWidth(placer._line, LineMeshes.ClaymoreWidthScale);
            else VanillaLine.Restore(placer._line);
            // The extra lines only ever draw a claymore's wires.
            foreach (var line in ExtraLines)
            {
                LineMeshes.SetWidth(line, LineMeshes.ClaymoreWidthScale);
            }
        }
        public readonly List<PreviewMaterialSetter> ExtraSetters = new List<PreviewMaterialSetter>();
        public readonly List<Transform> ExtraPivots = new List<Transform>();

        public static ClaymorePlacerState Of(TripwireVisualPlacer placer)
        {
            var state = placer.GetComponent<ClaymorePlacerState>();
            return state != null && state.Active ? state : null;
        }

        public void SetExtrasActive(bool active)
        {
            foreach (var peg in ExtraPegs)
            {
                if (peg != null) peg.SetActive(active && !ClaymoreSettings.Current.Trigger.IsLaser);
            }

            foreach (var line in ExtraLines)
            {
                if (line != null) line.gameObject.SetActive(active);
            }
        }

        public void EnsureExtras(TripwireVisualPlacer placer, int count)
        {
            while (ExtraLines.Count < count)
            {
                GameObject peg = Instantiate(placer._firstTripwire, placer._firstTripwire.transform.parent);
                peg.name = "ClaymoreExtraPeg";
                Stakes.SetHidden(peg, true);
                ExtraPegs.Add(peg);
                ExtraSetters.Add(peg.GetComponentInChildren<PreviewMaterialSetter>(true));
                ExtraPivots.Add(PlacerPatches.FindCounterpart(placer._firstTripwire.transform, placer._firstTripwirePivot, peg.transform));

                GameObject lineObject = Instantiate(placer._line.gameObject, placer._line.transform.parent);
                lineObject.name = "ClaymoreExtraLine";
                var line = lineObject.GetComponent<TripwireProceduralMesh>();
                line.Initialize(isVisualPlacer: true);
                ExtraLines.Add(line);
            }
        }
    }

    public static class PlacerPatches
    {
        private static readonly AccessTools.FieldRef<TripwireVisualPlacer, GameObject> CurrentPoint =
            AccessTools.FieldRefAccess<TripwireVisualPlacer, GameObject>("_currentPoint");
        private static readonly AccessTools.FieldRef<TripwireVisualPlacer, Vector3> RootPosition =
            AccessTools.FieldRefAccess<TripwireVisualPlacer, Vector3>("_rootPosition");
        private static readonly AccessTools.FieldRef<TripwireVisualPlacer, bool> HitValid =
            AccessTools.FieldRefAccess<TripwireVisualPlacer, bool>("_hitValid");
        private static readonly AccessTools.FieldRef<TripwireVisualPlacer, bool> SizeValid =
            AccessTools.FieldRefAccess<TripwireVisualPlacer, bool>("_sizeValid");
        private static readonly AccessTools.FieldRef<TripwireVisualPlacer, int> MinValidFrames =
            AccessTools.FieldRefAccess<TripwireVisualPlacer, int>("_minValidFrames");
        private static readonly AccessTools.FieldRef<TripwireVisualPlacer, Transform> SecondPivot =
            AccessTools.FieldRefAccess<TripwireVisualPlacer, Transform>("_secondTripwirePivot");
        private static readonly AccessTools.FieldRef<TripwireVisualPlacer, PreviewMaterialSetter> SecondSetter =
            AccessTools.FieldRefAccess<TripwireVisualPlacer, PreviewMaterialSetter>("_secondMaterialSetter");

        public static void Apply(Harmony harmony)
        {
            var type = typeof(TripwireVisualPlacer);
            harmony.Patch(AccessTools.Method(type, nameof(TripwireVisualPlacer.Init)), postfix: new HarmonyMethod(typeof(PlacerPatches), nameof(InitPostfix)));
            harmony.Patch(AccessTools.Method(type, nameof(TripwireVisualPlacer.InitFirstPoint)), prefix: new HarmonyMethod(typeof(PlacerPatches), nameof(InitFirstPointPrefix)));
            harmony.Patch(AccessTools.Method(type, nameof(TripwireVisualPlacer.InitSecondPoint)), prefix: new HarmonyMethod(typeof(PlacerPatches), nameof(InitSecondPointPrefix)));
            harmony.Patch(AccessTools.Method(type, nameof(TripwireVisualPlacer.ProcessPlacement)), prefix: new HarmonyMethod(typeof(PlacerPatches), nameof(ProcessPlacementPrefix)));
            harmony.Patch(AccessTools.Method(type, nameof(TripwireVisualPlacer.CanStartPlanting)), prefix: new HarmonyMethod(typeof(PlacerPatches), nameof(CanStartPlantingPrefix)));
            harmony.Patch(AccessTools.Method(type, nameof(TripwireVisualPlacer.ClearPlanting)), postfix: new HarmonyMethod(typeof(PlacerPatches), nameof(ClearPlantingPostfix)));

            // Hold to place: the fire press locks the spot (vanilla), the release places it.
            harmony.Patch(AccessTools.Method(typeof(GrenadeInputTranslator), nameof(GrenadeInputTranslator.TranslateCommand)),
                prefix: new HarmonyMethod(typeof(PlacerPatches), nameof(FireReleasePrefix)));
            harmony.Patch(AccessTools.Method(typeof(Player.GrenadeHandsController.PlantTripwireOperation),
                    nameof(Player.GrenadeHandsController.PlantTripwireOperation.HandleFireInput)),
                prefix: new HarmonyMethod(typeof(PlacerPatches), nameof(PlantFirePrefix)));
        }

        // ---- Hold to place -------------------------------------------------------------------------

        private static bool _placingOnRelease;

        /// <summary>Your own claymore, aimed and locked (stage 2), with Hold to place on.</summary>
        private static Player.GrenadeHandsController.PlantTripwireOperation HeldPlacement(IGrenadeController controller)
        {
            if (!Plugin.HoldToPlace.Value || !(controller is Player.GrenadeHandsController hands) ||
                !ClaymoreIds.IsClaymore(hands.Item) || hands._player == null || !hands._player.IsYourPlayer)
            {
                return null;
            }

            var plant = hands.CurrentOperation as Player.GrenadeHandsController.PlantTripwireOperation;
            TripwireVisualPlacer planner = hands._player.TripwirePlanner;
            return plant != null && planner != null && planner.TripwirePlanState == ETripwirePlanState.SecondPlant &&
                   plant.PlantOperationState == Player.GrenadeHandsController.PlantTripwireOperation.EPlantOperationState.Idling
                ? plant
                : null;
        }

        /// <summary>Releasing fire places the locked claymore, as a second press would.</summary>
        private static void FireReleasePrefix(GrenadeInputTranslator __instance, EFT.InputSystem.ECommand command)
        {
            if (command != EFT.InputSystem.ECommand.FinishHighThrow || __instance._controller == null || !__instance._controller.CanThrow())
            {
                return;
            }

            var plant = HeldPlacement(__instance._controller);
            if (plant == null) return;

            _placingOnRelease = true;
            try
            {
                plant.HandleFireInput();
            }
            finally
            {
                _placingOnRelease = false;
            }
        }

        /// <summary>With Hold to place, a press on a locked claymore does nothing: its release places it.</summary>
        private static bool PlantFirePrefix(Player.GrenadeHandsController.PlantTripwireOperation __instance)
        {
            return _placingOnRelease || HeldPlacement(__instance.Controller) == null;
        }

        /// <summary>The transform in a clone that sits where <paramref name="target"/> sits under <paramref name="root"/>.</summary>
        public static Transform FindCounterpart(Transform root, Transform target, Transform cloneRoot)
        {
            if (target == null || root == null || !target.IsChildOf(root))
            {
                return cloneRoot;
            }

            var path = new List<int>();
            for (Transform t = target; t != null && t != root; t = t.parent)
            {
                path.Add(t.GetSiblingIndex());
            }

            Transform result = cloneRoot;
            for (int i = path.Count - 1; i >= 0 && result != null; i--)
            {
                result = path[i] < result.childCount ? result.GetChild(path[i]) : null;
            }

            return result ?? cloneRoot;
        }

        private static void InitPostfix(TripwireVisualPlacer __instance, ThrowWeap grenade)
        {
            var state = __instance.GetComponent<ClaymorePlacerState>();
            bool claymore = ClaymoreIds.IsClaymore(grenade);
            if (state == null)
            {
                if (!claymore) return;
                state = __instance.gameObject.AddComponent<ClaymorePlacerState>();
                state.VanillaLine = LineMeshes.Shape.Of(__instance._line);
            }

            state.Active = claymore;
            state.SetExtrasActive(false);

            // The preview is shared with vanilla grenades: hide the stakes for a claymore, show them otherwise.
            Stakes.SetHidden(__instance._firstTripwire, claymore);
            Stakes.SetHidden(__instance._secondTripwire, claymore);
            if (claymore)
            {
                state.EnsureExtras(__instance, TripLineFan.Angles(ClaymoreSettings.Current).Count - 1);
            }
            state.SetLineWidth(__instance, claymore);
        }

        private static bool InitFirstPointPrefix(TripwireVisualPlacer __instance)
        {
            var state = ClaymorePlacerState.Of(__instance);
            if (state == null) return true;

            bool laser = ClaymoreSettings.Current.Trigger.IsLaser;
            __instance.TripwirePlanState = ETripwirePlanState.FirstPlant;
            __instance.PlantEnabled = true;
            __instance.AllowToPlantTripwire = false;
            CurrentPoint(__instance) = __instance._secondTripwire;
            MinValidFrames(__instance) = 0;
            __instance._secondTripwire.SetActive(true);
            __instance._firstTripwire.SetActive(!laser && TripLineFan.MainLineVisible(ClaymoreSettings.Current));
            __instance._line.gameObject.SetActive(TripLineFan.MainLineVisible(ClaymoreSettings.Current));
            state.SetExtrasActive(true);
            return false;
        }

        private static bool InitSecondPointPrefix(TripwireVisualPlacer __instance)
        {
            var state = ClaymorePlacerState.Of(__instance);
            if (state == null) return true;

            if (__instance.AllowToPlantTripwire)
            {
                state.LockedClaymore = __instance._secondTripwire.transform.position;
                __instance.TripwirePlanState = ETripwirePlanState.SecondPlant;
            }
            else
            {
                NotifyRefused(state);
            }

            return false;
        }

        /// <summary>A click on a red spot: say why it is refused.</summary>
        private static void NotifyRefused(ClaymorePlacerState state)
        {
            string text = state.Reason != null
                ? "Cannot place the claymore here: " + state.Reason
                : "Tripwire/PlantUnavailable".Localized();
            NotificationManager.DisplaySingletonWarningNotification(text);
        }

        private static bool _placementErrorLogged;

        private static bool ProcessPlacementPrefix(TripwireVisualPlacer __instance, Ray interactionOrigin, Vector3 rootPosition)
        {
            var state = ClaymorePlacerState.Of(__instance);
            if (state == null) return true;

            try
            {
                ProcessClaymorePlacement(__instance, state, interactionOrigin, rootPosition);
            }
            catch (System.Exception ex)
            {
                __instance.AllowToPlantTripwire = false;
                if (!_placementErrorLogged)
                {
                    _placementErrorLogged = true;
                    Plugin.Log.LogError($"Claymore placement preview failed: {ex}");
                }
            }

            return false;
        }

        private static void ProcessClaymorePlacement(TripwireVisualPlacer __instance, ClaymorePlacerState state, Ray interactionOrigin, Vector3 rootPosition)
        {

            var planState = __instance.TripwirePlanState;
            if (!__instance.PlantEnabled || CurrentPoint(__instance) == null ||
                planState == ETripwirePlanState.Planned || planState == ETripwirePlanState.None)
            {
                return;
            }

            RootPosition(__instance) = rootPosition;
            var settings = ClaymoreSettings.Current;
            Vector3 lookFlat = TripLineFan.Horizontal(interactionOrigin.direction, state.Facing);
            Vector3 claymore;
            bool spotValid;
            if (planState == ETripwirePlanState.FirstPlant)
            {
                claymore = __instance.SphereCastPosition(interactionOrigin);
                spotValid = HitValid(__instance) && SizeValid(__instance);
                state.Facing = lookFlat;
            }
            else
            {
                claymore = state.LockedClaymore;
                Vector3 aim = __instance.SphereCastPosition(interactionOrigin);
                spotValid = true;
                Vector3 toAim = aim - claymore;
                toAim.y = 0f;
                state.Facing = toAim.sqrMagnitude > 0.09f ? toAim.normalized : lookFlat;
            }

            List<TripLineFan.Line> lines = TripLineFan.Compute(claymore, state.Facing, settings);
            Vector3 main = lines[0].Anchor;
            state.HeightValid = TripLineFan.HeightAllowed(main, claymore);
            // Too close to something in front only matters for the final placement: a spot locked facing a wall
            // can still be turned away from it.
            Vector3 flat = main - claymore;
            flat.y = 0f;
            state.LengthValid = planState == ETripwirePlanState.FirstPlant || flat.magnitude >= TripLineFan.MinLineLength;
            bool valid = spotValid && state.HeightValid && state.LengthValid && TripLineFan.LineBlocker(main, claymore) == null;
            string reason = valid ? null : Explain(__instance, state, planState, claymore, main);
            if (reason != state.Reason)
            {
                state.Reason = reason;
                Plugin.LogDebug(reason == null ? "Claymore placement: spot allowed" : "Claymore placement refused: " + reason);
            }

            if (MinValidFrames(__instance) < 5)
            {
                MinValidFrames(__instance) = valid ? MinValidFrames(__instance) + 1 : 0;
            }

            bool allow = valid && MinValidFrames(__instance) >= 5;

            Transform claymoreGhost = __instance._secondTripwire.transform;
            claymoreGhost.position = claymore;
            claymoreGhost.rotation = Quaternion.LookRotation(state.Facing);
            Transform mainPeg = __instance._firstTripwire.transform;
            mainPeg.position = main;
            mainPeg.rotation = Quaternion.LookRotation(state.Facing);

            Transform claymorePivot = SecondPivot(__instance) != null ? SecondPivot(__instance) : claymoreGhost;
            bool laser = settings.Trigger.IsLaser;
            // Same geometry as the placed claymore: wires from peg to fuse, lasers level from the front face.
            Vector3 lineStart = laser ? TripLineFan.LaserOrigin(claymore, state.Facing) : claymorePivot.position;
            LineMeshes.Rebuild(__instance._line, laser ? TripLineFan.LaserEnd(main) : TripLineFan.WireEnd(lineStart, main, settings.Trigger.TriggerRange),
                lineStart, forceRotate: false);

            for (int i = 1; i < lines.Count && i - 1 < state.ExtraLines.Count; i++)
            {
                int extra = i - 1;
                Vector3 direction = Quaternion.AngleAxis(lines[i].Angle, Vector3.up) * state.Facing;
                Transform peg = state.ExtraPegs[extra].transform;
                peg.position = lines[i].Anchor;
                peg.rotation = Quaternion.LookRotation(direction);
                LineMeshes.Rebuild(state.ExtraLines[extra], laser ? TripLineFan.LaserEnd(lines[i].Anchor) : TripLineFan.WireEnd(lineStart, lines[i].Anchor, settings.Trigger.TriggerRange),
                    lineStart, forceRotate: false);
            }

            // The placement itself first: a problem colouring the preview must never block placing.
            __instance.AllowToPlantTripwire = allow;
            __instance.FirstPlantPosition = main;
            __instance.SecondPlantPosition = claymore;
            SetAvailable(__instance, state, allow);
        }

        private static readonly AccessTools.FieldRef<TripwireVisualPlacer, RaycastHit> LastHit =
            AccessTools.FieldRefAccess<TripwireVisualPlacer, RaycastHit>("_lastHit");

        /// <summary>The first check a refused spot fails, in words, naming what is in the way.</summary>
        private static string Explain(TripwireVisualPlacer placer, ClaymorePlacerState state, ETripwirePlanState planState,
            Vector3 claymore, Vector3 main)
        {
            if (planState == ETripwirePlanState.FirstPlant)
            {
                RaycastHit hit = LastHit(placer);
                Collider surface = hit.collider;
                if (!HitValid(placer))
                {
                    if (surface == null || Vector3.Distance(hit.point, claymore) > 0.3f)
                        return "no ground within reach";
                    if (surface.isTrigger)
                        return $"cannot stand on {surface.name}";
                    float slope = Vector3.Angle(hit.normal, Vector3.up);
                    if (Vector3.Dot(hit.normal, Vector3.up) <= Singleton<GlobalConfiguration>.Instance.TripwiresSettings.GroundDotProductTolerance)
                        return $"the ground is too steep ({slope:0}°) at {surface.name}";
                    return $"{surface.name} (layer {LayerMask.LayerToName(surface.gameObject.layer)}) is not ground a claymore can stand on";
                }
                if (!SizeValid(placer))
                    return $"{(surface != null ? surface.name : "the surface")} is too small to stand on";
            }

            if (!state.HeightValid)
                return $"the ground in front is {Mathf.Abs(main.y - claymore.y):0.00} m {(main.y > claymore.y ? "higher" : "lower")} " +
                       $"than the claymore (at most {TripLineFan.MaxHeightDifference:0.0} m)";
            if (!state.LengthValid)
                return $"too close to something in front (needs {TripLineFan.MinLineLength:0.0} m of room; turn it away)";

            string blocker = TripLineFan.LineBlocker(main, claymore);
            return blocker != null ? $"the trip line is blocked by {blocker}" : "the trip line is blocked";
        }

        private static void SetAvailable(TripwireVisualPlacer placer, ClaymorePlacerState state, bool available)
        {
            Color color = available ? placer._validPlaceColor : placer._invalidPlaceColor;
            Tint(placer._firstMaterialSetter, available);
            Tint(SecondSetter(placer), available);
            placer._line.SetColor(color);
            for (int i = 0; i < state.ExtraLines.Count; i++)
            {
                Tint(state.ExtraSetters[i], available);
                if (state.ExtraLines[i] != null && state.ExtraLines[i].gameObject.activeSelf)
                {
                    state.ExtraLines[i].SetColor(color);
                }
            }
        }

        private static readonly AccessTools.FieldRef<PreviewMaterialSetter, Material> PreviewMaterial =
            AccessTools.FieldRefAccess<PreviewMaterialSetter, Material>("_previewMaterial");

        /// <summary>
        /// Colours a stake's preview. A setter only builds its material in Awake, the first time its object is
        /// switched on; in Laser mode the stakes never are, and there is nothing to colour anyway.
        /// </summary>
        private static void Tint(PreviewMaterialSetter setter, bool available)
        {
            if (setter == null || PreviewMaterial(setter) == null) return;
            setter.SetAvailable(available);
        }

        private static bool CanStartPlantingPrefix(TripwireVisualPlacer __instance, ref bool __result)
        {
            var state = ClaymorePlacerState.Of(__instance);
            if (state == null) return true;

            __result = false;
            if (__instance.TripwirePlanState != ETripwirePlanState.SecondPlant)
            {
                return false;
            }

            if (!TripwireAssets.Ready)
            {
                TripwireAssets.Preload();
                NotificationManager.DisplaySingletonWarningNotification("Tripwire/PlantUnavailable".Localized());
                return false;
            }

            if (!__instance.AllowToPlantTripwire)
            {
                NotifyRefused(state);
                return false;
            }

            // The host checks the line again with the same rule (HandsPatches.HostLineValid).
            string blocker = TripLineFan.LineBlocker(__instance.FirstPlantPosition, __instance.SecondPlantPosition);
            if (blocker != null)
            {
                NotificationManager.DisplaySingletonWarningNotification("Cannot place the claymore here: the trip line is blocked by " + blocker);
                return false;
            }

            __instance.TripwirePlanState = ETripwirePlanState.Planned;
            __result = true;
            return false;
        }

        private static void ClearPlantingPostfix(TripwireVisualPlacer __instance)
        {
            var state = __instance.GetComponent<ClaymorePlacerState>();
            state?.SetExtrasActive(false);
        }
    }
}
