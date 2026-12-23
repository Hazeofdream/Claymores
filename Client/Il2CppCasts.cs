using Il2CppInterop.Runtime.InteropTypes;

namespace Claymores.Client
{
    /// <summary>
    /// Type checks on game objects. A game object reaches managed code wrapped as the type it was declared as, not as
    /// what it is, so C#'s is/as would miss a subclass: these ask the game's runtime instead.
    /// </summary>
    internal static class Il2CppCasts
    {
        /// <summary>The object as a T, or null when it is not one.</summary>
        public static T As<T>(this object value) where T : Il2CppObjectBase
        {
            return value is Il2CppObjectBase native && native.Pointer != System.IntPtr.Zero ? native.TryCast<T>() : null;
        }

        /// <summary>Whether the object is a T.</summary>
        public static bool Is<T>(this object value) where T : Il2CppObjectBase
        {
            return value.As<T>() != null;
        }

        /// <summary>The game's own type name of the object, for logs.</summary>
        public static string TypeName(this object value)
        {
            return value is Il2CppObjectBase native && native.Pointer != System.IntPtr.Zero
                ? native.TryCast<Il2CppSystem.Object>()?.GetIl2CppType().Name ?? native.GetType().Name
                : value?.GetType().Name ?? "null";
        }
    }
}
