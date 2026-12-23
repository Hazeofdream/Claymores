using Comfort.Common;
using EFT;
using EFT.PrefabSettings;
using UnityEngine;

namespace Claymores.Client
{
    /// <summary>
    /// Fine-tunes where the claymore sits in the first-person hands. The bundle already places the
    /// MON-50 on the grenade bone; these offsets (BepInEx config, live) are applied on top of that.
    /// </summary>
    public static class HandsPose
    {
        private class BasePose : MonoBehaviour
        {
            public BasePose(System.IntPtr pointer) : base(pointer)
            {
            }

            public Vector3 Position;
            public Quaternion Rotation;
            public Vector3 Scale;
        }

        public static void Apply(GameObject controllerObject)
        {
            Transform mesh = FindMesh(controllerObject);
            if (mesh != null) ResetToBase(mesh);
        }

        /// <summary>The claymore model held in the hands (not the one inside the placement preview).</summary>
        public static Transform FindMesh(GameObject controllerObject)
        {
            if (controllerObject == null) return null;
            foreach (var filter in controllerObject.GetComponentsInChildren<MeshFilter>(true))
            {
                if (filter.sharedMesh == null || filter.sharedMesh.name != ClaymoreIds.MeshName) continue;
                if (filter.GetComponentInParent<TripwireVisual>(true) != null) continue;
                return filter.transform;
            }
            return null;
        }

        /// <summary>Puts the model back on its bone pose from the bundle, plus the configured offsets.</summary>
        public static void ResetToBase(Transform t)
        {
            var pose = t.GetComponent<BasePose>();
            if (pose == null)
            {
                pose = t.gameObject.AddComponent<BasePose>();
                pose.Position = t.localPosition;
                pose.Rotation = t.localRotation;
                pose.Scale = t.localScale;
            }

            t.localPosition = pose.Position + Plugin.HandsOffset.Value;
            t.localRotation = pose.Rotation * Quaternion.Euler(Plugin.HandsRotation.Value);
            t.localScale = pose.Scale * Plugin.HandsScale.Value;
        }

        /// <summary>
        /// The F-1 hands prefab carries the grenade's pin, ring and lever and the tripwire kit (peg, wire) for
        /// the vanilla animations, which switch them back on as they play. A claymore needs none of it: every
        /// renderer but the claymore itself is forced off, which holds whatever the animations enable.
        /// </summary>
        public static void HideKit(GameObject controllerObject)
        {
            if (controllerObject == null) return;
            foreach (var renderer in controllerObject.GetComponentsInChildren<Renderer>(true))
            {
                if (renderer.GetComponentInParent<TripwireVisual>(true) != null) continue;
                var filter = renderer.GetComponent<MeshFilter>();
                if (filter != null && filter.sharedMesh != null && filter.sharedMesh.name == ClaymoreIds.MeshName) continue;
                renderer.forceRenderingOff = true;
            }
        }

        /// <summary>Re-applies the pose to the local player's hands after a config change.</summary>
        public static void ApplyToLocalPlayer()
        {
            if (!Singleton<GameWorld>.Instantiated) return;
            Player player = Singleton<GameWorld>.Instance.MainPlayer;
            var hands = player?.HandsController.As<Player.GrenadeHandsController>();
            if (hands != null && ClaymoreIds.IsClaymore(hands.Item))
            {
                Apply(hands.ControllerGameObject);
            }
        }
    }
}
