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

        /// <summary>Makes the next vanilla UpdateMeshIfNeeded rebuild the mesh, whatever its length.</summary>
        public static void Invalidate(TripwireProceduralMesh line)
        {
            if (line != null) PreviousLength(line) = -1f;
        }
    }
}
