using EFT.PrefabSettings;
using UnityEngine;

namespace Claymores.Client
{
    /// <summary>
    /// A claymore shows only its trip wires: the vanilla tripwire stakes (the peg at the far end of each
    /// line and the stake the grenade sits on) are not drawn. forceRenderingOff is used rather than
    /// Renderer.enabled because vanilla code toggles enabled on these objects, and the stakes are shared
    /// with vanilla tripwires (pooled objects, the reused placement preview), so it is always undone.
    /// </summary>
    internal static class Stakes
    {
        /// <summary>Hides (or shows again) every renderer under <paramref name="root"/> except the claymore model itself.</summary>
        public static void SetHidden(GameObject root, bool hidden)
        {
            if (root == null) return;
            foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
            {
                if (renderer.Is<LineRenderer>()) continue;
                if (renderer.GetComponentInParent<TripwireVisual>(true) != null) continue;
                renderer.forceRenderingOff = hidden;
            }
        }
    }
}
