using EFT.SynchronizableObjects;
using HarmonyLib;
using UnityEngine;

namespace Claymores.Client
{
    /// <summary>
    /// <see cref="TripwireProceduralMesh"/> bakes the wire's world direction into its vertices but only
    /// rebuilds them when the wire's length changes. A claymore's lines keep the same length while they
    /// swing around the mine (and pooled tripwires keep the length of their previous use), so every
    /// update here forces a rebuild.
    /// </summary>
    internal static class LineMeshes
    {
        private static readonly AccessTools.FieldRef<TripwireProceduralMesh, float> PreviousLength =
            AccessTools.FieldRefAccess<TripwireProceduralMesh, float>("_previousTotalLength");

        public static void Rebuild(TripwireProceduralMesh line, Vector3 from, Vector3 to, bool forceRotate)
        {
            if (line == null) return;
            line.SetPosition(from, to);
            PreviousLength(line) = -1f;
            line.UpdateMeshIfNeeded(forceRotate);
        }

        /// <summary>
        /// Thickness of the vanilla wire mesh at Width 1 (the tripwire kit's wire), in metres. Its cross-section is a
        /// triangle 5 mm across at its widest (3.75 mm the other way), drawn opaque.
        /// </summary>
        public const float VanillaWireWidth = 0.005f;

        /// <summary>The mesh's Width multiplier for the configured wire thickness.</summary>
        public static float ClaymoreWidthScale => ClaymoreSettings.Current.Trigger.WireWidth / VanillaWireWidth;

        /// <summary>
        /// Sets a wire's thickness multiplier. The mesh also scales its segment length by Width (1 cm at Width 1),
        /// so a thin wire would be cut into thousands of segments: below Width 1 the segments are kept at 1 cm.
        /// </summary>
        public static void SetWidth(TripwireProceduralMesh line, float width)
        {
            if (line == null) return;
            line.Width = width;
            line.SegmentLength = width < 1f ? 1f / width : 1f;
            Invalidate(line);
        }

        /// <summary>The mesh's own Width and SegmentLength, to put back on meshes shared with vanilla tripwires.</summary>
        public struct Shape
        {
            public float Width;
            public float SegmentLength;

            public static Shape Of(TripwireProceduralMesh line) =>
                line != null ? new Shape { Width = line.Width, SegmentLength = line.SegmentLength } : new Shape { Width = 1f, SegmentLength = 1f };

            public void Restore(TripwireProceduralMesh line)
            {
                if (line == null) return;
                line.Width = Width;
                line.SegmentLength = SegmentLength;
                Invalidate(line);
            }
        }

        /// <summary>Makes the next vanilla UpdateMeshIfNeeded rebuild the mesh, whatever its length.</summary>
        public static void Invalidate(TripwireProceduralMesh line)
        {
            if (line != null) PreviousLength(line) = -1f;
        }
    }
}
