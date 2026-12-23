using System.Collections;
using System.Collections.Generic;
using Comfort.Common;
using EFT;
using EFT.Ballistics;
using EFT.InventoryLogic;
using Il2CppInterop.Runtime.Injection;
using Il2CppSystems.Effects;
using UnityEngine;

namespace Claymores.Client
{
    /// <summary>
    /// A claymore detonation, built from the vanilla grenade pieces:
    /// the blast (damage, concussion, flash, windows and lamps, bots hearing it) goes through
    /// ExplosionSharedMethods with the vanilla directional-damage hook, and the steel balls are real
    /// ballistic fragments fired in a cone in front of the mine, like grenade shrapnel but aimed.
    /// </summary>
    public static class ClaymoreExplosion
    {
        private const int FragmentsPerFrame = 24;
        private const float BodyArea = 0.7f;

        private static int _fragmentIndex;

        public static void Detonate(Grenade grenade, Vector3 origin, Vector3 facing)
        {
            ThrowWeap item = grenade.WeaponSource;
            var settings = ClaymoreSettings.Current;
            int raidId = grenade.PlayerRaidId;
            IBallisticsCalculator calculator = grenade.Calculator;

            if (!string.IsNullOrEmpty(item.ExplosionEffectType))
            {
                Singleton<Effects>.Instance.EmitGrenade(item.ExplosionEffectType, origin, Vector3.up);
            }

            if (!Singleton<GlobalEventDispatcher>.Instantiated)
            {
                return;
            }

            Singleton<GlobalEventDispatcher>.Instance.GrenadeExplosion(origin, raidId, false, 0f, 0f, grenade.Id);

            // Blast: everything outside the front cone takes the rear share, the cone takes the front share.
            float rear = settings.Explosion.RearBlastMultiplier;
            float front = settings.Explosion.FrontBlastMultiplier;
            var blast = new BlastOnly(item, rear);
            blast.Explosion(origin, raidId, calculator, item,
                (System.Func<DamageInfo>)(() => Grenade.GetDamageInfo(item, raidId, origin, true)),
                front / rear, settings.Explosion.ConeAngleDegrees / 2f, new Il2CppSystem.Nullable<Vector3>(facing), false);

            if (calculator != null && item.FragmentsCount > 0)
            {
                Plugin.StartCoroutine(FireFragments(calculator, item, origin, facing, raidId, settings));
            }
        }

        private static IEnumerator FireFragments(IBallisticsCalculator calculator, ThrowWeap item, Vector3 origin, Vector3 facing,
            int raidId, ClaymoreSettings settings)
        {
            Ammo ammo = item.CreateFragment();
            if (ammo == null)
            {
                yield break;
            }

            var shots = new List<Vector3>();
            float halfWidth = settings.Explosion.ConeAngleDegrees / 2f;
            float halfHeight = settings.Explosion.ConeHeightDegrees / 2f;
            int total = item.FragmentsCount;
            int simulated = Mathf.Min(total, settings.Explosion.MaxSimulatedFragments);
            int backblast = Mathf.RoundToInt(simulated * settings.Explosion.BackblastShare);
            Vector3 right = Vector3.Cross(Vector3.up, facing).normalized;

            // Steel balls spread evenly over the cone, a little denser in the middle.
            for (int i = 0; i < simulated - backblast; i++)
            {
                float yaw = Gaussianish() * halfWidth;
                float pitch = Gaussianish() * halfHeight + halfHeight * 0.15f;
                shots.Add(Quaternion.AngleAxis(yaw, Vector3.up) * Quaternion.AngleAxis(-pitch, right) * facing);
            }

            for (int i = 0; i < backblast; i++)
            {
                Vector3 random = Random.onUnitSphere;
                if (Vector3.Dot(random, facing) > 0f) random = Vector3.Reflect(random, facing);
                if (random.y < -0.2f) random.y = -random.y;
                shots.Add(random.normalized);
            }

            // Fragments that are not simulated individually still hit what is in the cone:
            // each player in front gets the hits their body would catch from the full count.
            // In a Fika raid each game does this for the players it applies shrapnel to (see ShrapnelDamagePatches).
            int unsimulated = total - simulated;
            if (unsimulated > 0 && Singleton<GameWorld>.Instantiated)
            {
                float coneFactor = 4f * Mathf.Tan(halfWidth * Mathf.Deg2Rad) * Mathf.Tan(Mathf.Max(halfHeight, 5f) * Mathf.Deg2Rad);
                foreach (Player player in Singleton<GameWorld>.Instance.AllAlivePlayersList)
                {
                    if (!Patches.ShrapnelDamagePatches.AppliesDamageTo(player)) continue;
                    Vector3 chest = player.Position + Vector3.up * 1.1f;
                    Vector3 toPlayer = chest - origin;
                    float distance = toPlayer.magnitude;
                    if (distance < 0.3f || distance > settings.Explosion.Radius * 2f) continue;
                    if (Vector3.Angle(TripLineFan.Horizontal(toPlayer, facing), facing) > halfWidth) continue;

                    float coneArea = coneFactor * distance * distance;
                    float expected = unsimulated * Mathf.Clamp01(BodyArea / Mathf.Max(coneArea, BodyArea));
                    int hits = Mathf.Min(Mathf.FloorToInt(expected) + (Random.value < expected % 1f ? 1 : 0), 12);
                    for (int h = 0; h < hits; h++)
                    {
                        Vector3 target = player.Position + Vector3.up * Random.Range(0.25f, 1.6f) + right * Random.Range(-0.25f, 0.25f);
                        shots.Add((target - origin).normalized);
                    }
                }
            }

            for (int i = 0; i < shots.Count; i++)
            {
                _fragmentIndex = (_fragmentIndex + 1) & 0x3FFF;
                calculator.Shoot(ammo, origin + shots[i] * 0.05f, shots[i], 1, raidId, item, Random.Range(0.85f, 1f), _fragmentIndex);
                if (i % FragmentsPerFrame == FragmentsPerFrame - 1)
                {
                    yield return null;
                }
            }
        }

        /// <summary>A value in [-1, 1] weighted toward 0.</summary>
        private static float Gaussianish()
        {
            return (Random.value + Random.value + Random.value) / 1.5f - 1f;
        }

        /// <summary>The claymore seen as an explosive with no random shrapnel, scaled to the rear blast share.</summary>
        public sealed class BlastOnly : Il2CppSystem.Object, IExplosiveItem
        {
            private readonly ThrowWeap _item;
            private readonly float _scale;

            public BlastOnly(System.IntPtr pointer) : base(pointer)
            {
            }

            public BlastOnly(ThrowWeap item, float scale) : base(ClassInjector.DerivedConstructorPointer<BlastOnly>())
            {
                ClassInjector.DerivedConstructorBody(this);
                _item = item;
                _scale = scale;
            }

            public Vector3 Blindness => _item.Blindness;
            public Vector3 Contusion => _item.Contusion;
            public Vector3 ArmorDistanceDistanceDamage => _item.ArmorDistanceDistanceDamage;
            public float MinExplosionDistance => _item.MinExplosionDistance;
            public float MaxExplosionDistance => _item.MaxExplosionDistance;
            public int FragmentsCount => 0;
            public float GetStrength => _item.GetStrength * _scale;
            public bool IsDummy => false;
            public Ammo CreateFragment() => _item.CreateFragment();
        }
    }
}
