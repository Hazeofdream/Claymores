using System;
using System.Collections.Generic;
using System.Reflection;
using SPTushonka.Reflection.Patching;

namespace Claymores.Client
{
    /// <summary>
    /// A SPT module patch whose target is given when it is created, so one patch method can be put on several
    /// targets (one instance each) and optional targets (Fika's types, other mods) can be looked up first.
    /// </summary>
    internal abstract class TargetPatch : ModulePatch
    {
        private readonly MethodBase _target;

        protected TargetPatch(MethodBase target)
        {
            _target = target;
        }

        protected override MethodBase GetTargetMethod() => _target;
    }

    internal static class Patching
    {
        /// <summary>Enables a patch; a patch that cannot be applied is logged and skipped, and the rest still go on.</summary>
        public static bool Enable(ModulePatch patch, List<ModulePatch> enabled = null)
        {
            try
            {
                patch.Enable();
                enabled?.Add(patch);
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"Claymores: {patch.GetType().Name} could not be applied: {ex.InnerException?.Message ?? ex.Message}");
                return false;
            }
        }
    }
}
