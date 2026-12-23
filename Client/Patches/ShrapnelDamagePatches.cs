using System;
using System.Reflection;
using Comfort.Common;
using EFT;
using EFT.Ballistics;
using HarmonyLib;
using SPTushonka.Reflection.Patching;

namespace Claymores.Client.Patches
{
    /// <summary>
    /// Claymore shrapnel in a Fika raid, dealt like a landmine's: every game fires the shrapnel, and each game
    /// applies the hits only to the players it runs: the host its bots (and its own player), each client its
    /// own player. Everyone else it hits only reacts.
    /// <para>
    /// Fika would count a pellet only on the game of the player who placed the claymore, which then sends the
    /// damage to everyone: placed by someone who has left the raid, the shrapnel did nothing at all. The blast
    /// already works this way (Fika treats it as environmental damage).
    /// </para>
    /// <para>
    /// The hit itself stays a bullet hit from the placer, so armor, bleeding and kill credit are unchanged.
    /// Offline (no Fika world) nothing changes.
    /// </para>
    /// </summary>
    public static class ShrapnelDamagePatches
    {
        private delegate PlayerHitInfo SimulatedShot(Player player, DamageInfo damageInfo, EBodyPart bodyPart,
            EBodyPartColliderType colliderType, EArmorPlateCollider armorPlateCollider);

        // Fika's own-player hit for landmines: armor, damage and reactions, applied here and synced from here.
        private static SimulatedShot _simulatedApplyShot;

        public static void Apply()
        {
            Type fikaPlayer = AccessTools.TypeByName("Fika.Core.Main.Players.FikaPlayer");
            if (fikaPlayer == null)
            {
                return;
            }

            var simulated = AccessTools.Method(fikaPlayer, "SimulatedApplyShot",
                new[] { typeof(DamageInfo), typeof(EBodyPart), typeof(EBodyPartColliderType), typeof(EArmorPlateCollider) });
            if (simulated == null || simulated.ReturnType != typeof(PlayerHitInfo))
            {
                Plugin.Log.LogWarning("Fika's landmine hit was not found: claymore shrapnel keeps Fika's usual damage rules");
                return;
            }

            var invoker = HarmonyLib.MethodInvoker.GetHandler(simulated);
            _simulatedApplyShot = (player, info, part, collider, plate) =>
                (PlayerHitInfo)invoker(player, new object[] { info, part, collider, plate });

            Patching.Enable(new ApplyHitPrefixPatch(AccessTools.DeclaredMethod(typeof(BodyPartCollider), nameof(BodyPartCollider.ApplyHit))));
            Patching.Enable(new ApplyHitPrefixPatch(AccessTools.DeclaredMethod(typeof(ArmorPlateCollider), nameof(ArmorPlateCollider.ApplyHit))));
        }

        private static bool InFikaRaid()
        {
            if (!Singleton<GameWorld>.Instantiated) return false;
            string world = Singleton<GameWorld>.Instance.TypeName();
            return world == "FikaHostGameWorld" || world == "FikaClientGameWorld";
        }

        /// <summary>
        /// Whether this game applies claymore shrapnel to the player: offline everyone; in a Fika raid the players
        /// it runs (its own player, and on the host the bots), never another game's player seen here.
        /// </summary>
        public static bool AppliesDamageTo(Player player)
        {
            if (player == null) return false;
            if (_simulatedApplyShot == null || !InFikaRaid()) return true;
            return player.IsYourPlayer || (player.IsAI && player.TypeName() == "FikaBot");
        }

        private sealed class ApplyHitPrefixPatch : TargetPatch
        {
            public ApplyHitPrefixPatch(MethodBase target) : base(target) { }

            [PatchPrefix]
            private static bool ApplyHitPrefix(BodyPartCollider __instance, DamageInfo damageInfo, ShotId shotID, ref PlayerHitInfo __result)
            {
                if (_simulatedApplyShot == null || !ClaymoreIds.IsClaymore(damageInfo.Weapon) || !InFikaRaid())
                {
                    return true;
                }

                Player victim = __instance.playerBridge?.iPlayer.As<Player>();
                if (victim == null || !damageInfo.IsForwardHit)
                {
                    return true;
                }

                try
                {
                    EArmorPlateCollider plate = __instance.As<ArmorPlateCollider>() is { } plateCollider ? plateCollider.ArmorPlateColliderType : 0;
                    if (!AppliesDamageTo(victim))
                    {
                        // Another game applies this hit to its own player: only react here.
                        victim.ShotReactions(damageInfo, __instance.BodyPartType);
                        __result = new PlayerHitInfo
                        {
                            PoV = EPointOfView.ThirdPerson,
                            Penetrated = damageInfo.Penetrated,
                            Material = MaterialType.Body
                        };
                    }
                    else if (victim.IsYourPlayer)
                    {
                        __result = _simulatedApplyShot(victim, damageInfo, __instance.BodyPartType, __instance.BodyPartColliderType, plate);
                    }
                    else
                    {
                        // A bot on the host: its own hit applies the damage directly.
                        __result = victim.ApplyShot(damageInfo, __instance.BodyPartType, __instance.BodyPartColliderType, plate, shotID);
                    }
                    return false;
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogError("Claymore shrapnel hit failed, falling back to Fika's: " + ex);
                    return true;
                }
            }
        }
    }
}
