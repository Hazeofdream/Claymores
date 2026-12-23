using System;
using System.Reflection;
using System.Collections.Generic;
using System.IO;
using Comfort.Common;
using EFT;
using EFT.InventoryLogic;
using HarmonyLib;
using SPTushonka.Reflection.Il2Cpp;
using SPTushonka.Reflection.Patching;
using UnityEngine;

namespace Claymores.Client.Patches
{
    /// <summary>Ids for the claymore's extra inspection rows (no vanilla icon exists for these).</summary>
    public enum EClaymoreAttributeId
    {
        TriggerRange = 31000,
        TripLines,
        ShrapnelCone,
        ArmingDelay,
        Lifetime,
        Backblast
    }

    public static class ItemPatches
    {
        public static void Apply()
        {
            Patching.Enable(new ExplosionPrefixPatch(AccessTools.Method(typeof(Grenade), nameof(Grenade.Explosion), Type.EmptyTypes)));
            Patching.Enable(new ThrowWeapCtorPostfixPatch(AccessTools.Constructor(typeof(ThrowWeap), new[] { typeof(string), typeof(ThrowWeapTemplate) })));
            Patching.Enable(new GetItemIconPrefixPatch(AccessTools.Method(typeof(ItemIconCreator), nameof(ItemIconCreator.GetItemIcon))));
        }

        // ---- Explosion -------------------------------------------------------------------------

        private sealed class ExplosionPrefixPatch : TargetPatch
        {
            public ExplosionPrefixPatch(MethodBase target) : base(target) { }

            [PatchPrefix]
            private static bool ExplosionPrefix(Grenade __instance)
            {
                ThrowWeap item = __instance.WeaponSource;
                if (!ClaymoreIds.IsClaymore(item))
                {
                    return true;
                }

                try
                {
                    Vector3 origin;
                    Vector3 facing;
                    if (TripwirePatches.Solutions.TryGetValue(__instance.GetInstanceID(), out var solution))
                    {
                        origin = solution.Origin;
                        facing = solution.Facing;
                        TripwirePatches.Solutions.Remove(__instance.GetInstanceID());
                    }
                    else
                    {
                        // Not from a planted claymore (e.g. a bot threw one): fire along its flight direction.
                        origin = __instance.transform.position + Vector3.up * 0.08f;
                        facing = TripLineFan.Horizontal(__instance.transform.forward, Vector3.forward);
                    }

                    ClaymoreExplosion.Detonate(__instance, origin, facing);
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogError($"Claymore detonation failed, falling back to a grenade explosion: {ex}");
                    return true;
                }

                return false;
            }
        }

        // ---- Inspection attributes -------------------------------------------------------------

        private sealed class ThrowWeapCtorPostfixPatch : TargetPatch
        {
            public ThrowWeapCtorPostfixPatch(MethodBase target) : base(target) { }

            [PatchPostfix]
            private static void ThrowWeapCtorPostfix(ThrowWeap __instance)
            {
                if (!ClaymoreIds.IsClaymore(__instance))
                {
                    return;
                }

                var item = __instance;
                ClaymoreSettings S() => ClaymoreSettings.Current;
                string Meters(float value) => $"{value:0.#} {"meters".Localized()}";
                string Seconds(float value) => $"{value:0.##} {"sec".Localized()}";

                AmmoTemplate Fragment()
                {
                    var factory = Singleton<ItemFactory>.Instance;
                    return factory != null && factory.ItemTemplates.TryGetValue(item.FragmentType, out var template) ? template?.TryCast<AmmoTemplate>() : null;
                }

                var attributes = new List<ItemAttribute>
                {
                    Row(EItemAttributeId.ExplosionDistance, "Blast radius",
                        () => item.MaxExplosionDistance,
                        () => $"{Meters(item.MaxExplosionDistance)} (full damage within {item.MinExplosionDistance:0.#} m)"),
                    Row(EItemAttributeId.MaximumThrowDamage, "Blast damage",
                        () => item.GetStrength,
                        () => $"{item.GetStrength * S().Explosion.FrontBlastMultiplier:0} front / {item.GetStrength * S().Explosion.RearBlastMultiplier:0} rear",
                        () => "Peak blast damage per body part, in front of and behind the mine. It falls off to zero at the blast radius."),
                    Row(EItemAttributeId.FragmentsCount, "Shrapnel count",
                        () => item.FragmentsCount,
                        () => $"{item.FragmentsCount} steel balls"),
                    Row(EItemAttributeId.MaxAmmoDamage, "Shrapnel damage",
                        () => Fragment()?.Damage ?? S().Explosion.ShrapnelDamage,
                        () => $"{Fragment()?.Damage ?? S().Explosion.ShrapnelDamage:0} per ball"),
                    Row(EItemAttributeId.AmmoPenetrationPower, "Shrapnel penetration",
                        () => Fragment()?.PenetrationPower ?? S().Explosion.ShrapnelPenetration,
                        () => $"{Fragment()?.PenetrationPower ?? S().Explosion.ShrapnelPenetration} (armor damage {Fragment()?.ArmorDamage ?? S().Explosion.ShrapnelArmorDamage:0}%)"),
                    Row(EClaymoreAttributeId.ShrapnelCone, "Shrapnel cone",
                        () => S().Explosion.ConeAngleDegrees,
                        () => $"{S().Explosion.ConeAngleDegrees:0}° wide, {S().Explosion.ConeHeightDegrees:0}° high",
                        () => "Front toward enemy. The steel balls fly in this cone; a small share sprays backwards."),
                    Row(EClaymoreAttributeId.TriggerRange, "Prong range",
                        () => S().Trigger.TriggerRange,
                        () => Meters(S().Trigger.TriggerRange)),
                    Row(EClaymoreAttributeId.TripLines, "Trip lines",
                        () => TripLineFan.LineCount(S()),
                        () => TripLineFan.LineCount(S()) <= 1
                            ? $"1 {(S().Trigger.IsLaser ? "laser" : "wire")}"
                            : $"{TripLineFan.LineCount(S())} {(S().Trigger.IsLaser ? "lasers" : "wires")}, {S().Trigger.TripLineSpreadDegrees:0}° fan"),
                    Row(EClaymoreAttributeId.ArmingDelay, "Arming time",
                        () => ClaymoreRig.ArmingSeconds(S()),
                        () => Seconds(ClaymoreRig.ArmingSeconds(S()))),
                    Row(EItemAttributeId.ExplosionDelay, "Fuse time",
                        () => S().Trigger.FuseTimeSeconds,
                        () => Seconds(S().Trigger.FuseTimeSeconds)),
                    Row(EClaymoreAttributeId.Lifetime, "Stays armed",
                        () => S().Trigger.LifetimeSeconds,
                        () => S().Trigger.LifetimeSeconds > 0f ? Seconds(S().Trigger.LifetimeSeconds) : "until raid end"),
                };

                __instance.Attributes = attributes.ToIl2CppList();
            }
        }

        // The claymore's own rows use ids past the end of the game's list (no icon is found for them).
        private static ItemAttribute Row(EClaymoreAttributeId id, string name, Func<float> value, Func<string> text, Func<string> tooltip = null)
        {
            return Row((EItemAttributeId)(int)id, name, value, text, tooltip);
        }

        private static ItemAttribute Row(EItemAttributeId id, string name, Func<float> value, Func<string> text, Func<string> tooltip = null)
        {
            var attribute = new ItemAttribute(id.BoxIl2Cpp().Cast<Il2CppSystem.Enum>())
            {
                Name = name,
                DisplayNameFunc = (Func<string>)(() => name),
                Base = value,
                StringValue = text,
                FullStringValue = text,
                DisplayType = (Func<EItemAttributeDisplayType>)(() => EItemAttributeDisplayType.Compact),
            };
            if (tooltip != null)
            {
                attribute.Tooltip = tooltip;
            }

            return attribute;
        }

        // ---- Inventory icon --------------------------------------------------------------------

        private static Texture2D _iconSource;
        private static readonly Dictionary<long, ItemIcon> IconCache = new Dictionary<long, ItemIcon>();

        private sealed class GetItemIconPrefixPatch : TargetPatch
        {
            public GetItemIconPrefixPatch(MethodBase target) : base(target) { }

            [PatchPrefix]
            private static bool GetItemIconPrefix(Item item, ref IntVec2 size, ref ItemIcon __result)
            {
                if (!ClaymoreIds.IsClaymore(item))
                {
                    return true;
                }

                try
                {
                    Texture2D source = IconSource();
                    if (source == null)
                    {
                        return true;
                    }

                    long key = ((long)size.X << 32) | (uint)size.Y;
                    if (!IconCache.TryGetValue(key, out var icon) || icon.Sprite == null)
                    {
                        Texture2D texture = Fit(source, Mathf.Max(size.X, 8), Mathf.Max(size.Y, 8));
                        icon = new ItemIcon(IconsHash.GetItemHash(item))
                        {
                            Sprite = Sprite.Create(texture, new Rect(0, 0, texture.width, texture.height), Vector2.zero, 100f)
                        };
                        IconCache[key] = icon;
                    }

                    __result = icon;
                    return false;
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogError($"Claymore icon failed, using the rendered one: {ex.Message}");
                    return true;
                }
            }
        }

        private static Texture2D IconSource()
        {
            if (_iconSource != null) return _iconSource;
            using Stream stream = typeof(ItemPatches).Assembly.GetManifestResourceStream("Claymores.Client.claymore_icon.png");
            if (stream == null) return null;
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            if (!texture.LoadImage(memory.ToArray()))
            {
                return null;
            }

            texture.wrapMode = TextureWrapMode.Clamp;
            _iconSource = texture;
            return texture;
        }

        /// <summary>Scales the icon into the requested cell size, keeping its aspect and centering it.</summary>
        private static Texture2D Fit(Texture2D source, int width, int height)
        {
            float scale = Mathf.Min((float)width / source.width, (float)height / source.height);
            int w = Mathf.Max(1, Mathf.RoundToInt(source.width * scale));
            int h = Mathf.Max(1, Mathf.RoundToInt(source.height * scale));
            RenderTexture previous = RenderTexture.active;
            RenderTexture rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            source.filterMode = FilterMode.Bilinear;
            Graphics.Blit(source, rt);
            RenderTexture.active = rt;
            var result = new Texture2D(width, height, TextureFormat.RGBA32, false);
            var clear = new Color32[width * height];
            result.SetPixels32(clear);
            result.ReadPixels(new Rect(0, 0, w, h), (width - w) / 2, (height - h) / 2);
            result.Apply();
            RenderTexture.active = previous;
            RenderTexture.ReleaseTemporary(rt);
            result.wrapMode = TextureWrapMode.Clamp;
            return result;
        }
    }
}
