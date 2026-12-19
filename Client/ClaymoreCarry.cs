using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using EFT;
using HarmonyLib;
using RootMotion.FinalIK;
using UnityEngine;
using HandsIdling = EFT.Player.GrenadeHandsController.Idling;
using HandsPlantOperation = EFT.Player.GrenadeHandsController.PlantTripwireOperation;

namespace Claymores.Client
{
    /// <summary>
    /// First-person two-handed carry. The grenade animations hold the item in the right hand and include the
    /// F-1's pin and tripwire-kit handling, so for as long as the claymore is in hand it is moved to a fixed spot
    /// in front of the camera and both hands are solved onto its sides, palms in, fingers forward, with view bob
    /// and look sway. It rises into view on draw and drops out of view when put away. Placing it holds it up to
    /// the centre of the screen and then lowers it out of view; the vanilla drop event (which spawns the placed
    /// mine) is held back until then. The vanilla animations keep running underneath but are never seen.
    /// Runs after <see cref="Player.VisualPass"/>, once the vanilla IK has finished for the frame.
    /// </summary>
    public static class ClaymoreCarry
    {
        // MON-50 model, in mesh units: Z up with the pivot on the ground, front towards -X, width along Y.
        internal const float MeshCenterZ = 0.1344f;
        internal const float MeshHalfWidth = 0.2236f / 2f;
        // Grips sit this far behind the middle of each side (towards the player), so the hands stay clear of the body.
        internal const float GripBack = 0.015f;

        // Turns the model upright, its front facing forward: mesh +Z -> up, mesh -X -> forward, mesh -Y -> right.
        internal static readonly Quaternion Upright = Quaternion.LookRotation(Vector3.up, Vector3.left);

        private const float BlendInSpeed = 3f;
        private const float BlendOutSpeed = 6f;
        private const float RaiseSpeed = 1f / 0.4f;
        private const float LowerSpeed = 1f / 0.35f;
        // How far the claymore drops, in view space, when it is out of sight: down and slightly back.
        private static readonly Vector3 LoweredOffset = new Vector3(0f, -0.34f, -0.06f);

        // Draw: pulled up one-handed from the bottom right of the screen, the left hand joining at the end.
        internal const float DrawTime = 0.6f;
        private const float LeftHandJoinsAt = 0.55f; // fraction of the draw
        private static readonly Vector3 DrawStartOffset = new Vector3(0.3f, -0.36f, -0.06f);
        private static readonly Vector3 DrawStartEuler = new Vector3(20f, -30f, 30f);
        // Where the left hand waits, out of view at the bottom left, until it reaches for the claymore.
        private static readonly Vector3 LeftHandStowed = new Vector3(-0.22f, -0.42f, 0.12f);

        // Placement: up to the centre of the screen, a short hold, then down out of view.
        private const float PlaceRaiseTime = 0.3f;
        private const float PlaceHoldTime = 0.12f;
        private const float PlaceLowerTime = 0.38f;
        private const float PlaceTotalTime = PlaceRaiseTime + PlaceHoldTime + PlaceLowerTime;
        private static readonly Vector3 PlaceLoweredOffset = new Vector3(0f, -0.42f, -0.02f);

        private static Player.GrenadeHandsController _controller;
        private static Transform _mesh;
        private static float _weight;
        private static float _lowered;
        private static float _drawTime;
        private static float _placeTime = -1f;
        private static Vector3 _placeFrom;
        private static Vector3 _lastOffset;
        private static HandsPlantOperation _pendingDrop;
        private static bool _releasingDrop;

        // View bob and look sway.
        private static float _bobPhase;
        private static float _bobAmount;
        private static Vector3 _sway;
        private static Vector3 _swayVelocity;
        private static Quaternion _lastCameraRotation;
        private static bool _hasLastCamera;
        private static bool _failed;

        internal static readonly AccessTools.FieldRef<Player, LimbIK[]> LimbsRef =
            AccessTools.FieldRefAccess<Player, LimbIK[]>("_limbs");

        private static readonly Dictionary<Transform, HandAxes> Axes = new Dictionary<Transform, HandAxes>();

        internal struct HandAxes
        {
            public Quaternion Basis;   // frame in the palm's rotation space: z = fingers, y = out of the palm
            public Transform[] Thumb;  // Digit11, Digit12, Digit13 (later ones may be null)
        }

        // Thumbs rest on the back face (mesh +X), a little in from each side and above the middle.
        private const float BackFaceX = 0.0302f + 0.015f;
        private const float ThumbInset = 0.04f;
        private const float ThumbRaise = 0.03f;

        // Hands tilt up within the palm's plane, fingers up-forward: puts the thumbs behind, by the back face.
        internal const float HandPitch = -40f;
        // Most each thumb joint (root, middle) may swing towards the back face, in degrees; past this the
        // skinned glove tears.
        private static readonly float[] ThumbSwingLimits = { 20f, 45f };

        // The thumbs' settled pose (joint local rotations, left then right), taken while idling with the claymore.
        // The draw animation curls the thumb differently, too far for the limited swing to bring it back, so
        // during the draw the thumbs take this pose instead. The palm's rotation on the claymore is the same in
        // both, so the same local rotations put the thumb in the same place.
        // It is kept in a file, so the first draw after starting the game has it too.
        private static readonly Quaternion[][] SettledThumbs = LoadThumbs();
        private static bool _thumbsSaved;
        // How long the carry has been settled (idling, in place); the pose is only taken once the animation
        // has finished blending out of the draw.
        private static float _settledFor;
        private const float StoreThumbsAfter = 0.5f;
        private const float SaveThumbsAfter = 1f;

        public static void Apply(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(Player), nameof(Player.VisualPass)),
                postfix: new HarmonyMethod(typeof(ClaymoreCarry), nameof(VisualPassPostfix)));
            ClaymoreCarryThirdPerson.Apply(harmony);
        }

        private static void VisualPassPostfix(Player __instance)
        {
            if (__instance == null) return;
            // Everyone else, and yourself when not in first person: the body-anchored third-person carry.
            if (!__instance.IsYourPlayer || !__instance.FirstPersonPointOfView)
            {
                ClaymoreCarryThirdPerson.Update(__instance);
            }

            if (_failed || !__instance.IsYourPlayer) return;
            try
            {
                Update(__instance);
            }
            catch (Exception ex)
            {
                _failed = true;
                Plugin.Log.LogError("Two-handed claymore carry disabled after an error: " + ex);
            }
        }

        private static void Update(Player player)
        {
            var hands = player.HandsController as Player.GrenadeHandsController;
            bool active = hands != null && Plugin.CarryEnabled.Value && player.FirstPersonPointOfView &&
                          ClaymoreIds.IsClaymore(hands.Item);

            if (!active || hands != _controller)
            {
                Release();
                if (!active) return;
                _controller = hands;
                _mesh = HandsPose.FindMesh(hands.ControllerGameObject);
                // Just drawn: play the draw move.
                _weight = 1f;
                _lowered = 0f;
                _drawTime = 0f;
            }
            if (_mesh == null) return;

            float dt = Time.deltaTime;
            Phase phase = PhaseOf(hands);
            float target = phase == Phase.None ? 0f : 1f;
            _weight = Mathf.MoveTowards(_weight, target, (target > _weight ? BlendInSpeed : BlendOutSpeed) * dt);
            float lowered = phase == Phase.Lower ? 1f : 0f;
            _lowered = Mathf.MoveTowards(_lowered, lowered, (lowered > _lowered ? LowerSpeed : RaiseSpeed) * dt);

            if (phase == Phase.Place)
            {
                if (_placeTime < 0f)
                {
                    _placeTime = 0f;
                    _placeFrom = _lastOffset;
                }
                else
                {
                    _placeTime += dt;
                }
            }
            else
            {
                _placeTime = -1f;
            }

            // View-space offset of the claymore's centre from the camera.
            Vector3 carryOffset;
            Quaternion carryTilt = Quaternion.Euler(Plugin.CarryRotation.Value);
            float bobScale = 1f;
            float leftReach = 1f;
            if (_placeTime >= 0f)
            {
                _drawTime = DrawTime;
                carryOffset = PlacementOffset(_placeTime, out float centred);
                carryTilt = Quaternion.Slerp(carryTilt, Quaternion.identity, centred);
                bobScale = 1f - 0.7f * centred;
            }
            else
            {
                carryOffset = Plugin.CarryPosition.Value + LoweredOffset * Mathf.SmoothStep(0f, 1f, _lowered);
                if (_drawTime < DrawTime)
                {
                    _drawTime += dt;
                    float d = Mathf.Clamp01(_drawTime / DrawTime);
                    float eased = 1f - (1f - d) * (1f - d) * (1f - d);
                    carryOffset += DrawStartOffset * (1f - eased);
                    carryTilt = Quaternion.Slerp(Quaternion.Euler(Plugin.CarryRotation.Value + DrawStartEuler), carryTilt, eased);
                    leftReach = Mathf.SmoothStep(0f, 1f, (d - LeftHandJoinsAt) / (1f - LeftHandJoinsAt));
                    bobScale = eased;
                }
            }
            _lastOffset = carryOffset;

            // Once it is out of view, let the held-back vanilla drop place the mine.
            if (_pendingDrop != null && (_placeTime < 0f || _placeTime >= PlaceTotalTime))
            {
                ReleaseDrop();
            }

            Transform cam = player.CameraPosition;
            Bob(player, cam, dt, out Vector3 bobOffset, out Vector3 bobEuler);

            // Start from the animated pose every frame so the blend (and the vanilla placement) stay intact.
            HandsPose.ResetToBase(_mesh);
            if (_weight <= 0f) return;
            float w = Mathf.SmoothStep(0f, 1f, _weight);

            // Where the claymore is carried: in front of the camera, upright, front facing away.
            Quaternion frame = cam.rotation * carryTilt * Quaternion.Euler(bobEuler * bobScale);
            Vector3 center = cam.position + cam.rotation * (carryOffset + bobOffset * bobScale);
            Quaternion carryRotation = frame * Upright;
            float scale = Mathf.Abs(_mesh.lossyScale.z);
            Vector3 carryPosition = center - carryRotation * new Vector3(0f, 0f, MeshCenterZ * scale);

            _mesh.SetPositionAndRotation(Vector3.Lerp(_mesh.position, carryPosition, w),
                Quaternion.Slerp(_mesh.rotation, carryRotation, w));

            // Hands on the sides of where the model actually is this frame.
            Quaternion meshRotation = _mesh.rotation;
            Vector3 right = meshRotation * Vector3.down;   // mesh -Y
            Vector3 forward = meshRotation * Vector3.left; // mesh -X
            Vector3 up = meshRotation * Vector3.forward;   // mesh +Z
            Vector3 leftGrip = _mesh.TransformPoint(new Vector3(GripBack, MeshHalfWidth, MeshCenterZ));
            Vector3 rightGrip = _mesh.TransformPoint(new Vector3(GripBack, -MeshHalfWidth, MeshCenterZ));
            Vector3 leftThumb = _mesh.TransformPoint(new Vector3(BackFaceX, MeshHalfWidth - ThumbInset, MeshCenterZ + ThumbRaise));
            Vector3 rightThumb = _mesh.TransformPoint(new Vector3(BackFaceX, -MeshHalfWidth + ThumbInset, MeshCenterZ + ThumbRaise));

            LimbIK[] limbs = LimbsRef(player);
            if (limbs == null || limbs.Length < 2) return;
            Vector3 leftStowed = cam.position + cam.rotation * LeftHandStowed;
            ThumbMode thumbs = hands.CurrentOperation is Player.GrenadeHandsController.SpawnOperation ? ThumbMode.Settled
                : hands.CurrentOperation is HandsIdling && _placeTime < 0f && _lowered <= 0f && _drawTime >= DrawTime && w >= 1f
                    ? ThumbMode.AimAndStore
                    : ThumbMode.Aim;
            _settledFor = thumbs == ThumbMode.AimAndStore ? _settledFor + dt : 0f;
            if (thumbs == ThumbMode.AimAndStore && _settledFor < StoreThumbsAfter) thumbs = ThumbMode.Aim;
            Solve(limbs[0], true, leftGrip, leftThumb, right, forward, up, frame, w, leftStowed, leftReach, thumbs);
            Solve(limbs[1], false, rightGrip, rightThumb, -right, forward, up, frame, w, Vector3.zero, 1f, thumbs);

            // The grenade animations only curl the right hand's fingers; give the left hand the mirror image.
            MirrorFingers(limbs[1].solver.bone3.transform, limbs[0].solver.bone3.transform, right, w * leftReach);
        }

        /// <summary>
        /// Bends each finger joint (index to little finger) of one hand so it points the way the other hand's
        /// matching joint does, reflected across the claymore's centre plane. Works on joint directions, not local
        /// rotations, because the two arms are mirrored copies whose bone axes do not match.
        /// </summary>
        internal static void MirrorFingers(Transform fromPalm, Transform toPalm, Vector3 planeNormal, float weight)
        {
            if (weight <= 0f || fromPalm == null || toPalm == null) return;
            Transform[][] source = FingerChains(fromPalm);
            Transform[][] target = FingerChains(toPalm);
            planeNormal.Normalize();

            for (int f = 0; f < source.Length; f++)
            {
                Transform[] from = source[f], to = target[f];
                for (int j = 0; j < from.Length && j < to.Length; j++)
                {
                    Transform fromJoint = from[j], toJoint = to[j];
                    Transform fromNext = NextJoint(from, j), toNext = NextJoint(to, j);
                    if (fromJoint == null || toJoint == null || fromNext == null || toNext == null) break;

                    Vector3 want = Vector3.Reflect(fromNext.position - fromJoint.position, planeNormal);
                    Vector3 have = toNext.position - toJoint.position;
                    if (want.sqrMagnitude < 1e-10f || have.sqrMagnitude < 1e-10f) continue;
                    Quaternion swing = Quaternion.FromToRotation(have, want);
                    toJoint.rotation = Quaternion.Slerp(Quaternion.identity, swing, weight) * toJoint.rotation;
                }
            }
        }

        /// <summary>The next joint along a finger, or the joint's first child (the finger tip) after the last one.</summary>
        private static Transform NextJoint(Transform[] chain, int index)
        {
            if (index + 1 < chain.Length && chain[index + 1] != null) return chain[index + 1];
            Transform joint = chain[index];
            return joint != null && joint.childCount > 0 ? joint.GetChild(0) : null;
        }

        private static readonly Dictionary<Transform, Transform[][]> Fingers = new Dictionary<Transform, Transform[][]>();

        /// <summary>Index, middle, ring and little finger joint chains (Digit2x..Digit5x) under a palm.</summary>
        private static Transform[][] FingerChains(Transform palm)
        {
            if (Fingers.TryGetValue(palm, out var chains)) return chains;
            chains = new Transform[4][];
            for (int f = 0; f < chains.Length; f++)
            {
                char digit = (char)('2' + f);
                Transform root = null;
                for (int c = 0; c < palm.childCount && root == null; c++)
                {
                    if (DigitOf(palm.GetChild(c)) == digit) root = palm.GetChild(c);
                }
                chains[f] = DigitChain(root, digit);
            }
            Fingers[palm] = chains;
            return chains;
        }

        /// <summary>The placement move: from where it was up to the centre of the screen, then down out of view.</summary>
        /// <param name="centred">How far towards the centred placement pose it is, 0 to 1.</param>
        private static Vector3 PlacementOffset(float t, out float centred)
        {
            Vector3 middle = Plugin.PlacePosition.Value;
            Vector3 bottom = middle + PlaceLoweredOffset;
            if (t < PlaceRaiseTime)
            {
                centred = Mathf.SmoothStep(0f, 1f, t / PlaceRaiseTime);
                return Vector3.Lerp(_placeFrom, middle, centred);
            }
            centred = 1f;
            t -= PlaceRaiseTime + PlaceHoldTime;
            if (t <= 0f) return middle;
            float down = Mathf.Clamp01(t / PlaceLowerTime);
            return Vector3.Lerp(middle, bottom, down * down * (3f - 2f * down));
        }

        /// <summary>
        /// Walking bob (a figure of eight per two steps, scaled with speed), a slow breathing drift, and look sway:
        /// the claymore trails a little behind fast camera turns.
        /// </summary>
        private static void Bob(Player player, Transform cam, float dt, out Vector3 offset, out Vector3 euler)
        {
            float strength = Plugin.CarryBobbing.Value;
            Vector3 velocity = player.Velocity;
            float speed = new Vector2(velocity.x, velocity.z).magnitude;

            _bobAmount = Mathf.MoveTowards(_bobAmount, Mathf.Clamp(speed / 4f, 0f, 1.6f), 3f * dt);
            float stepsPerSecond = Mathf.Clamp(speed / 0.75f, 0f, 3.5f);
            _bobPhase = (_bobPhase + Mathf.PI * stepsPerSecond * dt) % (2f * Mathf.PI);

            float a = _bobAmount * strength;
            float time = Time.time;
            offset = new Vector3(
                Mathf.Sin(_bobPhase) * 0.014f * a + Mathf.Sin(time * 0.7f) * 0.0015f * strength,
                Mathf.Cos(2f * _bobPhase) * 0.009f * a + Mathf.Sin(time * 1.4f) * 0.0025f * strength,
                0f);
            euler = new Vector3(Mathf.Cos(2f * _bobPhase) * 1.2f * a, 0f, Mathf.Sin(_bobPhase) * 2.5f * a);

            Vector3 swayTarget = Vector3.zero;
            if (_hasLastCamera && dt > 0f)
            {
                // Where last frame's view direction is now, in view space: the claymore lags towards it.
                Vector3 previous = Quaternion.Inverse(cam.rotation) * (_lastCameraRotation * Vector3.forward);
                swayTarget = Vector3.ClampMagnitude(new Vector3(previous.x, previous.y, 0f) / dt * 0.006f, 0.035f) * strength;
            }
            _lastCameraRotation = cam.rotation;
            _hasLastCamera = true;
            _sway = Vector3.SmoothDamp(_sway, swayTarget, ref _swayVelocity, 0.09f);

            offset += _sway;
            euler += new Vector3(-_sway.y * 120f, 0f, -_sway.x * 160f);
        }

        /// <summary>
        /// Called from the vanilla drop event of a claymore placement. Holds the drop back while the placement move
        /// is still on screen; it is replayed once the claymore is out of view.
        /// </summary>
        internal static bool DeferDrop(HandsPlantOperation operation)
        {
            if (_releasingDrop || _mesh == null || _controller == null || operation.Controller != _controller ||
                _placeTime < 0f || _placeTime >= PlaceTotalTime)
            {
                return false;
            }
            _pendingDrop = operation;
            return true;
        }

        internal static bool IsDropPending(HandsPlantOperation operation) =>
            operation != null && _pendingDrop == operation;

        private static void ReleaseDrop()
        {
            HandsPlantOperation operation = _pendingDrop;
            _pendingDrop = null;
            if (operation == null || operation.PlantOperationState != HandsPlantOperation.EPlantOperationState.Planting)
            {
                return;
            }
            _releasingDrop = true;
            try
            {
                operation.OnDropFinishedAction();
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError("Claymore placement failed: " + ex);
            }
            finally
            {
                _releasingDrop = false;
            }
        }

        internal enum Phase { None, Hold, Place, Lower }

        /// <summary>Held from the draw on; placed with the scripted move; lowered out of view when put away.</summary>
        internal static Phase PhaseOf(Player.GrenadeHandsController hands)
        {
            switch (hands.CurrentOperation)
            {
                case Player.GrenadeHandsController.SpawnOperation _:
                case HandsIdling _:
                    return Phase.Hold;
                case HandsPlantOperation plant:
                    return plant.PlantOperationState == HandsPlantOperation.EPlantOperationState.Planting ||
                           plant.PlantOperationState == HandsPlantOperation.EPlantOperationState.Planted
                        ? Phase.Place
                        : Phase.Hold;
                case Player.GrenadeHandsController.Remove _:
                    return Phase.Lower;
                default:
                    return Phase.None;
            }
        }

        /// <param name="inward">From this hand towards the claymore: the direction the palm faces.</param>
        private static void Solve(LimbIK limb, bool left, Vector3 grip, Vector3 thumbTarget, Vector3 inward, Vector3 forward, Vector3 up,
            Quaternion frame, float weight, Vector3 stowed, float reach, ThumbMode thumbs)
        {
            if (limb == null) return;
            IKSolverLimb solver = limb.solver;
            Transform palm = solver.bone3.transform;
            if (palm == null || !TryGetAxes(palm, left, out HandAxes axes)) return;

            Vector3 euler = Plugin.HandRotation.Value + new Vector3(HandPitch, 0f, 0f);
            if (left) euler = new Vector3(euler.x, -euler.y, -euler.z);
            Quaternion tweak = frame * Quaternion.Euler(euler) * Quaternion.Inverse(frame);
            Vector3 fingers = tweak * forward;

            // The palm bone sits at the wrist: keep it outside the side and back along the fingers from the grip.
            Vector3 offset = Plugin.GripOffset.Value; // x outward, y up, z back along the fingers
            Vector3 wrist = grip - inward * offset.x + up * offset.y - fingers * offset.z;
            // Not holding it yet (left hand during the draw): wait out of view, then reach in.
            if (reach < 1f) wrist = Vector3.Lerp(stowed, wrist, reach);

            Quaternion rotation = tweak * Quaternion.LookRotation(forward, inward) * Quaternion.Inverse(axes.Basis);

            float positionWeight = solver.IKPositionWeight;
            float rotationWeight = solver.IKRotationWeight;
            float maintainWeight = solver.maintainRotationWeight;
            solver.maintainRotationWeight = 0f;
            solver.IKPosition = wrist;
            solver.IKRotation = rotation;
            solver.IKPositionWeight = weight;
            solver.IKRotationWeight = weight;
            solver.Update();
            solver.IKPositionWeight = positionWeight;
            solver.IKRotationWeight = rotationWeight;
            solver.maintainRotationWeight = maintainWeight;

            int side = left ? 0 : 1;
            Quaternion[] settled = SettledThumbs[side];
            if (thumbs == ThumbMode.Settled && settled != null && settled.Length == axes.Thumb.Length)
            {
                // Drawing: the settled pose (before the first idle there is none, so it is aimed as usual).
                for (int i = 0; i < settled.Length; i++)
                {
                    Transform joint = axes.Thumb[i];
                    if (joint != null) joint.localRotation = Quaternion.Slerp(joint.localRotation, settled[i], weight * reach);
                }
                return;
            }

            AimThumb(axes, thumbTarget, weight * reach);
            if (thumbs == ThumbMode.AimAndStore && reach >= 1f && axes.Thumb != null)
            {
                if (settled == null || settled.Length != axes.Thumb.Length)
                {
                    settled = SettledThumbs[side] = new Quaternion[axes.Thumb.Length];
                }
                for (int i = 0; i < settled.Length; i++)
                {
                    settled[i] = axes.Thumb[i] != null ? axes.Thumb[i].localRotation : Quaternion.identity;
                }
                // Once per game, when both hands have one: the right hand is solved second.
                if (!left && !_thumbsSaved && _settledFor >= SaveThumbsAfter && SettledThumbs[0] != null)
                {
                    _thumbsSaved = true;
                    SaveThumbs();
                }
            }
        }

        private static string ThumbsFile => Path.Combine(BepInEx.Paths.ConfigPath, "Claymores.thumbs.txt");

        /// <summary>The settled thumb pose saved by an earlier game: one line per joint, "side x y z w".</summary>
        private static Quaternion[][] LoadThumbs()
        {
            var result = new Quaternion[2][];
            try
            {
                if (!File.Exists(ThumbsFile)) return result;
                var sides = new[] { new List<Quaternion>(), new List<Quaternion>() };
                foreach (string line in File.ReadAllLines(ThumbsFile))
                {
                    string[] parts = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length != 5 || !int.TryParse(parts[0], out int side) || side < 0 || side > 1) continue;
                    var values = new float[4];
                    bool ok = true;
                    for (int i = 0; i < 4 && ok; i++)
                    {
                        ok = float.TryParse(parts[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]);
                    }
                    if (ok) sides[side].Add(new Quaternion(values[0], values[1], values[2], values[3]).normalized);
                }
                for (int side = 0; side < 2; side++)
                {
                    if (sides[side].Count > 0) result[side] = sides[side].ToArray();
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Could not read the saved thumb pose: " + ex.Message);
            }
            return result;
        }

        private static void SaveThumbs()
        {
            try
            {
                var text = new StringBuilder();
                for (int side = 0; side < 2; side++)
                {
                    if (SettledThumbs[side] == null) continue;
                    foreach (Quaternion q in SettledThumbs[side])
                    {
                        text.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0} {1:R} {2:R} {3:R} {4:R}", side, q.x, q.y, q.z, q.w));
                    }
                }
                File.WriteAllText(ThumbsFile, text.ToString());
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Could not save the thumb pose: " + ex.Message);
            }
        }

        private enum ThumbMode
        {
            /// <summary>Aim the thumb at the back face.</summary>
            Aim,
            /// <summary>Aim it, and keep the result as the settled pose.</summary>
            AimAndStore,
            /// <summary>Take the settled pose (drawing).</summary>
            Settled,
        }

        /// <summary>Swings the thumb, root joint then middle joint, towards the target, each within its limit.</summary>
        private static void AimThumb(HandAxes axes, Vector3 target, float weight)
        {
            if (axes.Thumb == null || axes.Thumb.Length == 0) return;
            for (int i = 0; i < 2; i++)
            {
                Transform joint = axes.Thumb[i];
                if (joint == null) return;
                Vector3 from = ThumbTip(axes.Thumb) - joint.position;
                Vector3 to = target - joint.position;
                if (from.sqrMagnitude < 1e-8f || to.sqrMagnitude < 1e-8f) continue;
                Quaternion swing = Quaternion.RotateTowards(Quaternion.identity, Quaternion.FromToRotation(from, to), ThumbSwingLimits[i]);
                joint.rotation = Quaternion.Slerp(Quaternion.identity, swing, weight) * joint.rotation;
            }
        }

        private static Vector3 ThumbTip(Transform[] thumb)
        {
            Transform last = thumb[0], previous = null;
            for (int i = 1; i < thumb.Length && thumb[i] != null; i++)
            {
                previous = last;
                last = thumb[i];
            }
            if (last.childCount > 0) return last.GetChild(0).position;
            if (previous == null) return last.position;
            return last.position + (last.position - previous.position) * 0.8f;
        }

        /// <summary>
        /// The palm bone's anatomical axes, from where its finger bones sit (fingers Digit2x..Digit5x, thumb Digit1x).
        /// Worked out from world positions and mapped back through the palm's rotation, so it also holds for the
        /// mirrored (negatively scaled) arm. The palm normal comes from the fingers and the index-to-pinky line,
        /// which lie in the palm's plane; the thumb sticks out of it and would tilt the result.
        /// </summary>
        internal static bool TryGetAxes(Transform palm, bool left, out HandAxes axes)
        {
            if (Axes.TryGetValue(palm, out axes)) return true;

            Vector3 fingers = Vector3.zero;
            Transform index = null, pinky = null, ring = null, thumb = null;
            var names = new List<string>();
            for (int i = 0; i < palm.childCount; i++)
            {
                Transform child = palm.GetChild(i);
                names.Add(child.name);
                char finger = DigitOf(child);
                Vector3 direction = child.position - palm.position;
                if (finger == '\0' || direction.sqrMagnitude < 1e-8f) continue;

                switch (finger)
                {
                    case '1': thumb = child; continue;
                    case '2': index = child; break;
                    case '4': ring = child; break;
                    case '5': pinky = child; break;
                }
                if (finger >= '2' && finger <= '5') fingers += direction.normalized;
            }
            if (pinky == null) pinky = ring;

            if (fingers.sqrMagnitude < 1e-6f || index == null || pinky == null)
            {
                Plugin.Log.LogWarning($"Two-handed carry: no finger bones under {palm.name} ({string.Join(", ", names)})");
                return false;
            }

            fingers.Normalize();
            Vector3 across = index.position - pinky.position; // towards the thumb side
            Vector3 palmNormal = Vector3.Cross(fingers, across).normalized;
            if (left) palmNormal = -palmNormal;

            Quaternion toRotationSpace = Quaternion.Inverse(palm.rotation);
            Vector3 localFingers = toRotationSpace * fingers;
            Vector3 localPalm = toRotationSpace * palmNormal;
            axes = new HandAxes
            {
                Basis = Quaternion.LookRotation(localFingers, localPalm),
                Thumb = ThumbChain(thumb),
            };
            Axes[palm] = axes;
            Plugin.LogDebug($"Two-handed carry: {palm.name} fingers {localFingers:F2}, palm {localPalm:F2}, " +
                               $"scale {palm.lossyScale:F2}, thumb joints {axes.Thumb?.Length ?? 0}");
            return true;
        }

        /// <summary>The digit number in a finger bone's name ("Base HumanRDigit21" is '2'), or '\0'.</summary>
        private static char DigitOf(Transform bone)
        {
            string name = bone.name;
            int at = name.IndexOf("Digit", StringComparison.Ordinal);
            return at < 0 || at + 5 >= name.Length ? '\0' : name[at + 5];
        }

        private static Transform[] ThumbChain(Transform root) => DigitChain(root, '1');

        /// <summary>Up to three joints of one finger, following children with the same digit number.</summary>
        private static Transform[] DigitChain(Transform root, char digit)
        {
            if (root == null) return new Transform[0];
            var chain = new Transform[3];
            chain[0] = root;
            for (int i = 1; i < chain.Length; i++)
            {
                Transform parent = chain[i - 1];
                for (int c = 0; c < parent.childCount; c++)
                {
                    if (DigitOf(parent.GetChild(c)) == digit)
                    {
                        chain[i] = parent.GetChild(c);
                        break;
                    }
                }
                if (chain[i] == null) break;
            }
            return chain;
        }

        private static void Release()
        {
            // Never lose a placement that is waiting on the move.
            if (_pendingDrop != null) ReleaseDrop();
            _placeTime = -1f;
            _hasLastCamera = false;
            _sway = Vector3.zero;
            _swayVelocity = Vector3.zero;
            if (_mesh != null) HandsPose.ResetToBase(_mesh);
            _mesh = null;
            _controller = null;
            _weight = 0f;
            _lowered = 0f;
            _settledFor = 0f;
        }
    }
}
