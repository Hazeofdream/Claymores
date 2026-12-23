using System;
using System.Threading.Tasks;
using Comfort.Common;
using SPTushonka.Reflection.Il2Cpp;
using Diz.Jobs;
using EFT;
using EFT.SynchronizableObjects;

namespace Claymores.Client
{
    /// <summary>
    /// A placed claymore is a vanilla tripwire object, taken from the tripwire pool. Raids create that pool
    /// up front, the hideout does not, and the game's "create without a pool" fallback cannot build
    /// synchronizable objects. So the pool is created on demand, the same way a raid does it, when a
    /// claymore is drawn.
    /// </summary>
    internal static class TripwireAssets
    {
        private static Task _loading;

        private static ResourceKey Key => InGameBundles.SynchronizableObjectPath[SynchronizableObjectType.Tripwire];

        private static ObjectsFactory.Pools Pools =>
            Singleton<ObjectsFactory>.Instantiated ? Singleton<ObjectsFactory>.Instance.GetPools(ObjectsFactory.PoolsCategory.Raid) : null;

        /// <summary>True when a tripwire can be taken from the pool right now.</summary>
        public static bool Ready
        {
            get
            {
                try
                {
                    var pools = Pools;
                    if (pools == null || !pools.PoolsDictionary.TryGetValue(Key, out var data) || data.Source == null)
                    {
                        return false;
                    }

                    var task = data.Source.Task;
                    return task != null && task.IsCompleted && !task.IsFaulted && !task.IsCanceled;
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>
        /// GameWorld.PlantTripwire registers the new tripwire with the world's TripwireManager, which only
        /// raid level settings create. Create one if this world (the hideout) has none.
        /// </summary>
        public static void EnsureTripwireManager()
        {
            if (!Singleton<GameWorld>.Instantiated) return;
            GameWorld world = Singleton<GameWorld>.Instance;
            var processor = world.SynchronizableObjectLogicProcessor;
            if (processor != null && processor.TripwireManager == null)
            {
                processor.TripwireManager = new TripwireManager(world);
                Plugin.LogDebug("Claymores: created a tripwire manager for this world");
            }
        }

        public static bool Loading => _loading != null && !_loading.IsCompleted;

        /// <summary>Creates the tripwire pool if it is missing. Safe to call every time a claymore is drawn.</summary>
        public static void Preload()
        {
            if (Ready || Loading)
            {
                return;
            }

            if (Pools == null)
            {
                Plugin.Log.LogWarning("Claymores: no object pools to create the tripwire pool in yet");
                return;
            }

            try
            {
                var keys = new[] { Key }.ToIl2CppList();
                var job = Singleton<ObjectsFactory>.Instance.LoadBundlesAndCreatePools(ObjectsFactory.PoolsCategory.Raid,
                    ObjectsFactory.AssemblyType.Local, keys.Cast<Il2CppSystem.Collections.Generic.ICollection<ResourceKey>>(),
                    JobYieldPriority.General, null, new Il2CppSystem.Threading.CancellationToken());
                _loading = Watch(job.AsManaged());
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError("Could not create the tripwire pool: " + ex);
            }
        }

        private static async Task Watch(Task job)
        {
            try
            {
                await job;
                Plugin.LogDebug(Ready ? "Tripwire pool ready for claymores" : "Tripwire pool was not created");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError("Creating the tripwire pool failed: " + ex);
            }
        }
    }
}
