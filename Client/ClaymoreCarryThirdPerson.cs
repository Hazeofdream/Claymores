using System;
using System.Reflection;
using System.Collections.Generic;
using EFT;
using EFT.CameraControl;
using HarmonyLib;
using SPTushonka.Reflection.Patching;
using RootMotion.FinalIK;
using UnityEngine;

namespace Claymores.Client
{
    /// <summary>
    /// The two-handed carry as other players see it (and as you see yourself in third person). The body plays the
    /// F-1's animations, holding the claymore in the right hand like a grenade, so for as long as it is in hand the
    /// held model is moved to the front of the chest, upright and facing where the body faces, and both arms are
    /// solved onto its sides, as in first person. Drawing brings it up from the vanilla pose; placing lowers it
    /// towards the ground in front of the feet; putting it away lets the vanilla pose take over again.
    /// Runs after the body's own IK for the frame: <see cref="Player.VisualPass"/> for local players (bots, your
    /// own body), Fika's own pass in ObservedPlayer.LateUpdate for other players' copies.
    /// </summary>
    internal static class ClaymoreCarryThirdPerson
    {
        // Where the claymore's centre is carried, from the middle of the shoulders: forward, and down.
        private const float CarryForward = 0.34f;
        private const float CarryDown = 0.16f;
        // Top tipped towards the body, as in first person.
        private const float CarryTilt = -8f;

        private const float DrawBlendTime = 0.45f;
        private const float LowerBlendTime = 0.3f;

        // Placement: lowered to the ground this far in front of the feet, over this long, as far as the arms reach.
        private const float PlaceTime = 0.7f;
        private const float PlaceForward = 0.45f;
        private const float ArmReach = 0.62f;

        // Beyond this the body is too small on screen for the hands to matter.
        private const float MaxDistance = 60f;

        private class State
        {
            public Player.GrenadeHandsController Controller;
            public Transform Mesh;
            public float Weight;
            public float PlaceTime = -1f;
        }

        // Keyed by the player's instance id: a game object's managed wrapper is not always the same object.
        private static readonly Dictionary<int, State> States = new Dictionary<int, State>();
        private static bool _failed;

        public static void Apply()
        {
            // Fika runs other players' copies through its own visual pass, not Player.VisualPass.
            MethodInfo lateUpdate = AccessTools.DeclaredMethod(AccessTools.TypeByName("Fika.Core.Main.Players.ObservedPlayer"), "LateUpdate");
            if (lateUpdate != null)
            {
                Patching.Enable(new ObservedLateUpdatePostfixPatch(lateUpdate));
            }
        }

        private sealed class ObservedLateUpdatePostfixPatch : TargetPatch
        {
            public ObservedLateUpdatePostfixPatch(MethodBase target) : base(target) { }

            [PatchPostfix]
            private static void ObservedLateUpdatePostfix(Player __instance)
            {
                Update(__instance);
            }
        }

        public static void Update(Player player)
        {
            if (_failed || player == null) return;
            try
            {
                Carry(player);
            }
            catch (Exception ex)
            {
                _failed = true;
                Plugin.Log.LogError("Third-person claymore carry disabled after an error: " + ex);
            }
        }

        private static void Carry(Player player)
        {
            var hands = player.HandsController.As<Player.GrenadeHandsController>();
            bool holding = hands != null && Plugin.CarryEnabled.Value && ClaymoreIds.IsClaymore(hands.Item) &&
                           player.HealthController != null && player.HealthController.IsAlive;
            if (!States.TryGetValue(player.GetInstanceID(), out State state))
            {
                States[player.GetInstanceID()] = state = new State();
            }
            if (!holding || hands != state.Controller)
            {
                if (state.Mesh != null) HandsPose.ResetToBase(state.Mesh);
                state.Controller = null;
                state.Mesh = null;
                state.Weight = 0f;
                state.PlaceTime = -1f;
                if (!holding) return;
                state.Controller = hands;
                state.Mesh = HandsPose.FindMesh(hands.ControllerGameObject);
            }

            Transform mesh = state.Mesh;
            if (mesh == null || !player.IsVisible) return;
            if (CameraManager.Instance != null && CameraManager.Instance.Distance(player.Transform.position) > MaxDistance) return;

            LimbIK[] limbs = player._limbs;
            if (limbs == null || limbs.Length < 2 || limbs[0] == null || limbs[1] == null) return;

            float dt = Time.deltaTime;
            ClaymoreCarry.Phase phase = ClaymoreCarry.PhaseOf(hands);
            float target = phase == ClaymoreCarry.Phase.None || phase == ClaymoreCarry.Phase.Lower ? 0f : 1f;
            float speed = 1f / (target > state.Weight ? DrawBlendTime : LowerBlendTime);
            state.Weight = Mathf.MoveTowards(state.Weight, target, speed * dt);
            state.PlaceTime = phase == ClaymoreCarry.Phase.Place ? Mathf.Max(state.PlaceTime, 0f) + dt : -1f;

            HandsPose.ResetToBase(mesh);
            if (state.Weight <= 0f) return;
            float w = Mathf.SmoothStep(0f, 1f, state.Weight);

            // The body's frame: between the shoulders, facing the way the chest does.
            Vector3 leftShoulder = limbs[0].solver.bone1.transform.position;
            Vector3 rightShoulder = limbs[1].solver.bone1.transform.position;
            Vector3 shoulders = (leftShoulder + rightShoulder) / 2f;
            Vector3 across = rightShoulder - leftShoulder;
            across.y = 0f;
            if (across.sqrMagnitude < 1e-6f) return;
            Vector3 forward = Vector3.Cross(across.normalized, Vector3.up).normalized;

            Vector3 center = shoulders + forward * CarryForward + Vector3.down * CarryDown;
            Quaternion tilt = Quaternion.Euler(CarryTilt, 0f, 0f);
            if (state.PlaceTime >= 0f)
            {
                // Down to the ground in front of the feet, as far as the arms reach; levelled on the way.
                float t = Mathf.SmoothStep(0f, 1f, state.PlaceTime / PlaceTime);
                float scaleZ = Mathf.Abs(mesh.lossyScale.z);
                Vector3 ground = player.Transform.position + forward * PlaceForward + Vector3.up * (ClaymoreCarry.MeshCenterZ * scaleZ);
                Vector3 reach = ground - shoulders;
                if (reach.magnitude > ArmReach) ground = shoulders + reach.normalized * ArmReach;
                center = Vector3.Lerp(center, ground, t);
                tilt = Quaternion.Slerp(tilt, Quaternion.identity, t);
            }

            Quaternion frame = Quaternion.LookRotation(forward, Vector3.up) * tilt;
            Quaternion carryRotation = frame * ClaymoreCarry.Upright;
            float scale = Mathf.Abs(mesh.lossyScale.z);
            Vector3 carryPosition = center - carryRotation * new Vector3(0f, 0f, ClaymoreCarry.MeshCenterZ * scale);
            mesh.SetPositionAndRotation(Vector3.Lerp(mesh.position, carryPosition, w), Quaternion.Slerp(mesh.rotation, carryRotation, w));

            // Hands on the sides of where the model is this frame (mesh -Y right, -X forward, +Z up).
            Quaternion meshRotation = mesh.rotation;
            Vector3 right = meshRotation * Vector3.down;
            Vector3 front = meshRotation * Vector3.left;
            Vector3 up = meshRotation * Vector3.forward;
            Vector3 leftGrip = mesh.TransformPoint(new Vector3(ClaymoreCarry.GripBack, ClaymoreCarry.MeshHalfWidth, ClaymoreCarry.MeshCenterZ));
            Vector3 rightGrip = mesh.TransformPoint(new Vector3(ClaymoreCarry.GripBack, -ClaymoreCarry.MeshHalfWidth, ClaymoreCarry.MeshCenterZ));

            Solve(limbs[0], true, leftGrip, right, front, up, frame, w);
            Solve(limbs[1], false, rightGrip, -right, front, up, frame, w);
            ClaymoreCarry.MirrorFingers(limbs[1].solver.bone3.transform, limbs[0].solver.bone3.transform, right, w);
        }

        /// <param name="inward">From this hand towards the claymore: the way the palm faces.</param>
        private static void Solve(LimbIK limb, bool left, Vector3 grip, Vector3 inward, Vector3 forward, Vector3 up, Quaternion frame, float weight)
        {
            IKSolverLimb solver = limb.solver;
            Transform palm = solver.bone3.transform;
            if (palm == null || !ClaymoreCarry.TryGetAxes(palm, left, out ClaymoreCarry.HandAxes axes)) return;

            // Same grip as in first person: fingers tipped up-forward, wrist just outside and behind the side.
            Vector3 euler = Plugin.HandRotation.Value + new Vector3(ClaymoreCarry.HandPitch, 0f, 0f);
            if (left) euler = new Vector3(euler.x, -euler.y, -euler.z);
            Quaternion tweak = frame * Quaternion.Euler(euler) * Quaternion.Inverse(frame);
            Vector3 fingers = tweak * forward;
            Vector3 offset = Plugin.GripOffset.Value;
            Vector3 wrist = grip - inward * offset.x + up * offset.y - fingers * offset.z;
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
        }
    }
}
