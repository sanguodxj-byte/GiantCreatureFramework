using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace GiantCreatureFramework
{
    /// <summary>
    /// Per-giant configurable stat multipliers stored strictly in local ModSettings (never in .rws save files).
    /// All fields default to 1.0f so unmodified giants preserve 100% of their original XML Def values.
    /// </summary>
    public sealed class GiantStatOverrideEntry : IExposable
    {
        public float healthScaleMultiplier = 1f;
        public float meleeDamageMultiplier = 1f;
        public float rangedDamageMultiplier = 1f;
        public float cooldownMultiplier = 1f;
        public float armorMultiplier = 1f;
        public float moveSpeedMultiplier = 1f;
        public float combatPowerMultiplier = 1f;

        public bool IsDefault =>
            Mathf.Abs(healthScaleMultiplier - 1f) <= 0.001f &&
            Mathf.Abs(meleeDamageMultiplier - 1f) <= 0.001f &&
            Mathf.Abs(rangedDamageMultiplier - 1f) <= 0.001f &&
            Mathf.Abs(cooldownMultiplier - 1f) <= 0.001f &&
            Mathf.Abs(armorMultiplier - 1f) <= 0.001f &&
            Mathf.Abs(moveSpeedMultiplier - 1f) <= 0.001f &&
            Mathf.Abs(combatPowerMultiplier - 1f) <= 0.001f;

        public void ClampInPlace()
        {
            healthScaleMultiplier = Mathf.Clamp(healthScaleMultiplier, 0.05f, 20f);
            meleeDamageMultiplier = Mathf.Clamp(meleeDamageMultiplier, 0.05f, 20f);
            rangedDamageMultiplier = Mathf.Clamp(rangedDamageMultiplier, 0.05f, 20f);
            cooldownMultiplier = Mathf.Clamp(cooldownMultiplier, 0.10f, 10f);
            armorMultiplier = Mathf.Clamp(armorMultiplier, 0f, 10f);
            moveSpeedMultiplier = Mathf.Clamp(moveSpeedMultiplier, 0.10f, 10f);
            combatPowerMultiplier = Mathf.Clamp(combatPowerMultiplier, 0.05f, 20f);
        }

        public void ResetToDefault()
        {
            healthScaleMultiplier = 1f;
            meleeDamageMultiplier = 1f;
            rangedDamageMultiplier = 1f;
            cooldownMultiplier = 1f;
            armorMultiplier = 1f;
            moveSpeedMultiplier = 1f;
            combatPowerMultiplier = 1f;
        }

        public GiantStatOverrideEntry Clone()
        {
            return new GiantStatOverrideEntry
            {
                healthScaleMultiplier = healthScaleMultiplier,
                meleeDamageMultiplier = meleeDamageMultiplier,
                rangedDamageMultiplier = rangedDamageMultiplier,
                cooldownMultiplier = cooldownMultiplier,
                armorMultiplier = armorMultiplier,
                moveSpeedMultiplier = moveSpeedMultiplier,
                combatPowerMultiplier = combatPowerMultiplier
            };
        }

        public void CopyFrom(GiantStatOverrideEntry other)
        {
            if (other == null)
            {
                ResetToDefault();
                return;
            }
            healthScaleMultiplier = other.healthScaleMultiplier;
            meleeDamageMultiplier = other.meleeDamageMultiplier;
            rangedDamageMultiplier = other.rangedDamageMultiplier;
            cooldownMultiplier = other.cooldownMultiplier;
            armorMultiplier = other.armorMultiplier;
            moveSpeedMultiplier = other.moveSpeedMultiplier;
            combatPowerMultiplier = other.combatPowerMultiplier;
            ClampInPlace();
        }

        public void ExposeData()
        {
            Scribe_Values.Look(ref healthScaleMultiplier, "healthScaleMultiplier", 1f);
            Scribe_Values.Look(ref meleeDamageMultiplier, "meleeDamageMultiplier", 1f);
            Scribe_Values.Look(ref rangedDamageMultiplier, "rangedDamageMultiplier", 1f);
            Scribe_Values.Look(ref cooldownMultiplier, "cooldownMultiplier", 1f);
            Scribe_Values.Look(ref armorMultiplier, "armorMultiplier", 1f);
            Scribe_Values.Look(ref moveSpeedMultiplier, "moveSpeedMultiplier", 1f);
            Scribe_Values.Look(ref combatPowerMultiplier, "combatPowerMultiplier", 1f);
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                ClampInPlace();
            }
        }
    }

    public sealed class GiantStatBaseline
    {
        public ThingDef RaceDef;
        public float BaseHealthScale = 1f;
        public bool HasMoveSpeed;
        public float BaseMoveSpeed;
        public bool HasArmorSharp;
        public float BaseArmorSharp;
        public bool HasArmorBlunt;
        public float BaseArmorBlunt;
        public bool HasArmorHeat;
        public float BaseArmorHeat;
        public float PrimaryCombatPower;
        public readonly List<(PawnKindDef Kind, float BaseCombatPower)> LinkedKinds = new List<(PawnKindDef, float)>(2);
        public readonly List<GiantRigDef> LinkedRigs = new List<GiantRigDef>(2);
    }

    /// <summary>
    /// Captures immutable startup XML baselines for every giant ThingDef/PawnKindDef and applies
    /// live ModSettings multipliers in memory without touching disk XMLs or save files, including proportional
    /// Hediff_Injury scaling on wounded giants so lowering max HP never causes accidental limb severing or death.
    /// </summary>
    public static class GiantStatOverrideManager
    {
        private readonly struct AppliedOverrideSnapshot : IEquatable<AppliedOverrideSnapshot>
        {
            public readonly float Health;
            public readonly float Melee;
            public readonly float Ranged;
            public readonly float Cooldown;
            public readonly float Armor;
            public readonly float MoveSpeed;
            public readonly float CombatPower;

            public AppliedOverrideSnapshot(float hp, float melee, float ranged, float cd, float armor, float spd, float cp)
            {
                Health = hp;
                Melee = melee;
                Ranged = ranged;
                Cooldown = cd;
                Armor = armor;
                MoveSpeed = spd;
                CombatPower = cp;
            }

            public bool Equals(AppliedOverrideSnapshot other)
            {
                return Mathf.Abs(Health - other.Health) <= 1e-4f &&
                       Mathf.Abs(Melee - other.Melee) <= 1e-4f &&
                       Mathf.Abs(Ranged - other.Ranged) <= 1e-4f &&
                       Mathf.Abs(Cooldown - other.Cooldown) <= 1e-4f &&
                       Mathf.Abs(Armor - other.Armor) <= 1e-4f &&
                       Mathf.Abs(MoveSpeed - other.MoveSpeed) <= 1e-4f &&
                       Mathf.Abs(CombatPower - other.CombatPower) <= 1e-4f;
            }
        }

        private static readonly Dictionary<ThingDef, GiantStatBaseline> BaselinesByDef =
            new Dictionary<ThingDef, GiantStatBaseline>();
        private static readonly Dictionary<ThingDef, float> AppliedHealthScaleMultByDef =
            new Dictionary<ThingDef, float>();
        private static readonly Dictionary<ThingDef, AppliedOverrideSnapshot> AppliedSnapshotsByDef =
            new Dictionary<ThingDef, AppliedOverrideSnapshot>();
        private static readonly Dictionary<ThingDef, (float MeleeMult, float RangedMult)> ActiveDamageMultipliersByDef =
            new Dictionary<ThingDef, (float, float)>();

        private static volatile bool hasAnyDamageOverrides;

        [ThreadStatic]
        private static int partMeleeDamageDepth;

        private static bool statCacheReflectResolved;
        private static MethodInfo statWorkerSetDirtyMethod;
        private static MethodInfo statWorkerClearCacheForThingMethod;
        private static readonly FieldInfo HediffSeverityIntField = AccessTools.Field(typeof(Hediff), "severityInt");

        public static bool HasAnyDamageOverrides => hasAnyDamageOverrides;

        public static void PushPartMeleeDamageScope()
        {
            partMeleeDamageDepth++;
        }

        public static void PopPartMeleeDamageScope()
        {
            if (partMeleeDamageDepth > 0)
            {
                partMeleeDamageDepth--;
            }
        }

        public static float GetEffectiveHealthScaleMultiplier(ThingDef raceDef)
        {
            if (raceDef != null && AppliedHealthScaleMultByDef.TryGetValue(raceDef, out float mult) && mult > 0.01f)
            {
                return mult;
            }
            if (raceDef != null &&
                !string.IsNullOrEmpty(raceDef.defName) &&
                GiantCreatureFrameworkMod.Settings != null &&
                GiantCreatureFrameworkMod.Settings.TryGetStatOverride(raceDef.defName, out GiantStatOverrideEntry ov) &&
                ov != null &&
                !ov.IsDefault)
            {
                return Mathf.Clamp(ov.healthScaleMultiplier, 0.05f, 20f);
            }
            return 1f;
        }

        public static bool HasNonDefaultOverride(GiantCreatureFrameworkSettings settings, string defName)
        {
            return settings != null
                && !string.IsNullOrEmpty(defName)
                && settings.TryGetStatOverride(defName, out GiantStatOverrideEntry entry)
                && entry != null
                && !entry.IsDefault;
        }

        public static GiantStatBaseline EnsureBaselineCaptured(ThingDef raceDef)
        {
            if (raceDef == null)
            {
                return null;
            }

            if (BaselinesByDef.TryGetValue(raceDef, out GiantStatBaseline existing))
            {
                RefreshLinkedKindsAndRigsIfNeeded(existing);
                return existing;
            }

            var baseline = new GiantStatBaseline
            {
                RaceDef = raceDef,
                BaseHealthScale = raceDef.race?.baseHealthScale ?? 1f
            };

            if (raceDef.statBases != null)
            {
                baseline.HasMoveSpeed = TryReadStatBaseExact(raceDef.statBases, StatDefOf.MoveSpeed, out baseline.BaseMoveSpeed);
                baseline.HasArmorSharp = TryReadStatBaseExact(raceDef.statBases, StatDefOf.ArmorRating_Sharp, out baseline.BaseArmorSharp);
                baseline.HasArmorBlunt = TryReadStatBaseExact(raceDef.statBases, StatDefOf.ArmorRating_Blunt, out baseline.BaseArmorBlunt);
                baseline.HasArmorHeat = TryReadStatBaseExact(raceDef.statBases, StatDefOf.ArmorRating_Heat, out baseline.BaseArmorHeat);
            }

            RefreshLinkedKindsAndRigsIfNeeded(baseline);
            BaselinesByDef[raceDef] = baseline;
            if (!AppliedHealthScaleMultByDef.ContainsKey(raceDef))
            {
                AppliedHealthScaleMultByDef[raceDef] = 1f;
            }
            return baseline;
        }

        private static void RefreshLinkedKindsAndRigsIfNeeded(GiantStatBaseline baseline)
        {
            ThingDef raceDef = baseline.RaceDef;
            List<PawnKindDef> allKinds = DefDatabase<PawnKindDef>.AllDefsListForReading;
            if (allKinds != null)
            {
                for (int i = 0; i < allKinds.Count; i++)
                {
                    PawnKindDef k = allKinds[i];
                    if (k == null || !ReferenceEquals(k.race, raceDef))
                    {
                        continue;
                    }
                    bool already = false;
                    for (int j = 0; j < baseline.LinkedKinds.Count; j++)
                    {
                        if (ReferenceEquals(baseline.LinkedKinds[j].Kind, k))
                        {
                            already = true;
                            break;
                        }
                    }
                    if (!already)
                    {
                        baseline.LinkedKinds.Add((k, k.combatPower));
                        if (baseline.PrimaryCombatPower <= 0f)
                        {
                            baseline.PrimaryCombatPower = k.combatPower;
                        }
                    }
                }
            }

            if (raceDef.comps != null)
            {
                for (int c = 0; c < raceDef.comps.Count; c++)
                {
                    CompProperties cp = raceDef.comps[c];
                    if (cp is CompProperties_GiantRig rigProps && rigProps.rigDef != null)
                    {
                        CaptureRigBaseline(baseline, rigProps.rigDef);
                    }
                    else if (cp is CompProperties_GiantPhaseTransform phaseProps && phaseProps.stages != null)
                    {
                        for (int s = 0; s < phaseProps.stages.Count; s++)
                        {
                            GiantRigDef stageRig = phaseProps.stages[s]?.rigDef;
                            if (stageRig != null)
                            {
                                CaptureRigBaseline(baseline, stageRig);
                            }
                        }
                    }
                }
            }
        }

        private static void CaptureRigBaseline(GiantStatBaseline baseline, GiantRigDef rig)
        {
            if (rig == null)
            {
                return;
            }
            if (!baseline.LinkedRigs.Contains(rig))
            {
                baseline.LinkedRigs.Add(rig);
            }
        }

        internal static float MeleeMultiplier(ThingDef race) =>
            race != null && AppliedSnapshotsByDef.TryGetValue(race, out var snapshot) ? snapshot.Melee : 1f;

        internal static float RangedMultiplier(ThingDef race) =>
            race != null && AppliedSnapshotsByDef.TryGetValue(race, out var snapshot) ? snapshot.Ranged : 1f;

        internal static float CooldownMultiplier(ThingDef race) =>
            race != null && AppliedSnapshotsByDef.TryGetValue(race, out var snapshot) ? snapshot.Cooldown : 1f;

        public static void ApplyAllFromSettings(GiantCreatureFrameworkSettings settings)
        {
            List<ThingDef> allDefs = DefDatabase<ThingDef>.AllDefsListForReading;
            if (allDefs == null)
            {
                RebuildActiveDamageMap();
                return;
            }

            bool anyChanged = false;

            // Pass 1: Restore any previously modified defs whose override was cleared/reset to 1.0x
            for (int i = 0; i < allDefs.Count; i++)
            {
                ThingDef def = allDefs[i];
                if (!BaselinesByDef.ContainsKey(def) || !IsGiantRaceThingDef(def))
                {
                    continue;
                }
                GiantStatOverrideEntry ov = null;
                if (settings != null && !string.IsNullOrEmpty(def.defName))
                {
                    settings.TryGetStatOverride(def.defName, out ov);
                }
                if (ov == null || ov.IsDefault)
                {
                    anyChanged |= ApplySingleDefOverrideInternal(def, null, refreshCaches: false);
                }
            }

            // Pass 2: Apply active non-default overrides
            for (int i = 0; i < allDefs.Count; i++)
            {
                ThingDef def = allDefs[i];
                if (!IsGiantRaceThingDef(def))
                {
                    continue;
                }
                if (settings != null && !string.IsNullOrEmpty(def.defName) &&
                    settings.TryGetStatOverride(def.defName, out GiantStatOverrideEntry ov) &&
                    ov != null && !ov.IsDefault)
                {
                    anyChanged |= ApplySingleDefOverrideInternal(def, ov, refreshCaches: false);
                }
            }

            RebuildActiveDamageMap();
            if (anyChanged)
            {
                InvalidateAllModifiedStatCaches();
            }
        }

        public static void ApplySingleDefOverride(ThingDef raceDef, GiantStatOverrideEntry ov)
        {
            if (raceDef == null)
            {
                return;
            }
            ApplySingleDefOverrideInternal(raceDef, ov, refreshCaches: true);
            RebuildActiveDamageMap();
        }

        private static bool ApplySingleDefOverrideInternal(ThingDef raceDef, GiantStatOverrideEntry ov, bool refreshCaches)
        {
            GiantStatBaseline baseline = EnsureBaselineCaptured(raceDef);
            if (baseline == null)
            {
                return false;
            }

            float healthMult = 1f;
            float meleeMult = 1f;
            float rangedMult = 1f;
            float cdMult = 1f;
            float armorMult = 1f;
            float speedMult = 1f;
            float cpMult = 1f;

            if (ov != null && !ov.IsDefault)
            {
                ov.ClampInPlace();
                healthMult = ov.healthScaleMultiplier;
                meleeMult = ov.meleeDamageMultiplier;
                rangedMult = ov.rangedDamageMultiplier;
                cdMult = ov.cooldownMultiplier;
                armorMult = ov.armorMultiplier;
                speedMult = ov.moveSpeedMultiplier;
                cpMult = ov.combatPowerMultiplier;
            }

            var targetSnap = new AppliedOverrideSnapshot(healthMult, meleeMult, rangedMult, cdMult, armorMult, speedMult, cpMult);
            if (AppliedSnapshotsByDef.TryGetValue(raceDef, out AppliedOverrideSnapshot prevSnap) && prevSnap.Equals(targetSnap))
            {
                return false;
            }
            AppliedSnapshotsByDef[raceDef] = targetSnap;

            float oldHealthMult = AppliedHealthScaleMultByDef.TryGetValue(raceDef, out float prevHm) ? prevHm : 1f;
            AppliedHealthScaleMultByDef[raceDef] = healthMult;

            if (raceDef.race != null)
            {
                raceDef.race.baseHealthScale = Mathf.Max(0.05f, baseline.BaseHealthScale * healthMult);
            }

            if (raceDef.statBases != null)
            {
                if (baseline.HasMoveSpeed && StatDefOf.MoveSpeed != null)
                {
                    WriteStatBaseExact(raceDef.statBases, StatDefOf.MoveSpeed, Mathf.Max(0.10f, baseline.BaseMoveSpeed * speedMult));
                }
                if (baseline.HasArmorSharp && StatDefOf.ArmorRating_Sharp != null)
                {
                    WriteStatBaseExact(raceDef.statBases, StatDefOf.ArmorRating_Sharp, Mathf.Clamp(baseline.BaseArmorSharp * armorMult, 0f, 2.0f));
                }
                if (baseline.HasArmorBlunt && StatDefOf.ArmorRating_Blunt != null)
                {
                    WriteStatBaseExact(raceDef.statBases, StatDefOf.ArmorRating_Blunt, Mathf.Clamp(baseline.BaseArmorBlunt * armorMult, 0f, 2.0f));
                }
                if (baseline.HasArmorHeat && StatDefOf.ArmorRating_Heat != null)
                {
                    WriteStatBaseExact(raceDef.statBases, StatDefOf.ArmorRating_Heat, Mathf.Clamp(baseline.BaseArmorHeat * armorMult, 0f, 2.0f));
                }
            }

            for (int i = 0; i < baseline.LinkedKinds.Count; i++)
            {
                var (kind, baseCp) = baseline.LinkedKinds[i];
                if (kind != null)
                {
                    kind.combatPower = Mathf.Max(1f, baseCp * cpMult);
                }
            }

            bool hasDamageOverride = Mathf.Abs(meleeMult - 1f) > 0.001f || Mathf.Abs(rangedMult - 1f) > 0.001f;
            if (hasDamageOverride)
            {
                ActiveDamageMultipliersByDef[raceDef] = (meleeMult, rangedMult);
            }
            else
            {
                ActiveDamageMultipliersByDef.Remove(raceDef);
            }

            // Proportionally scale existing Hediff_Injury severities on live/world giants so current HP % stays constant
            if (Mathf.Abs(healthMult - oldHealthMult) > 1e-4f && oldHealthMult > 1e-4f)
            {
                float hpRatio = healthMult / oldHealthMult;
                RescaleLiveGiantInjuries(raceDef, hpRatio, healthMult);
            }

            if (refreshCaches)
            {
                InvalidateAllModifiedStatCaches();
                RefreshLiveGiantRigProfilesAndHealth(raceDef, healthMult);
            }
            return true;
        }

        private static void RebuildActiveDamageMap()
        {
            hasAnyDamageOverrides = ActiveDamageMultipliersByDef.Count > 0;
        }

        /// <summary>
        /// Scales outgoing non-part-melee DamageInfo (ranged projectiles, breath/magma explosions, carrier interceptors,
        /// and melee slam abilities) when instigated by a giant with an active damage override.
        /// Part melee attacks already apply the race multiplier inside PushPartMeleeDamageScope.
        /// </summary>
        public static void ApplyInstigatorDamageMultiplierIfNeeded(Thing target, ref DamageInfo dinfo)
        {
            if (!hasAnyDamageOverrides || partMeleeDamageDepth > 0 || dinfo.Amount <= 0f)
            {
                return;
            }

            Thing rawInstigator = dinfo.Instigator;
            if (rawInstigator == null || ReferenceEquals(rawInstigator, target))
            {
                return;
            }

            ThingDef instigatorRaceDef = null;
            if (rawInstigator is Pawn instPawn)
            {
                instigatorRaceDef = instPawn.def;
            }
            else if (rawInstigator is CarrierInterceptor interceptor && interceptor.carrierPawn != null)
            {
                instigatorRaceDef = interceptor.carrierPawn.def;
            }

            if (instigatorRaceDef == null || !ActiveDamageMultipliersByDef.TryGetValue(instigatorRaceDef, out var mults))
            {
                return;
            }

            if (dinfo.Def != null && !dinfo.Def.harmsHealth && dinfo.Def != DamageDefOf.EMP)
            {
                return;
            }

            bool isRangedOrBlast = rawInstigator is CarrierInterceptor
                || (dinfo.Weapon != null && (dinfo.Weapon.IsRangedWeapon || dinfo.Weapon.projectile != null))
                || (dinfo.Def != null && (
                    dinfo.Def.isRanged ||
                    dinfo.Def.isExplosive ||
                    dinfo.Def == DamageDefOf.Flame ||
                    dinfo.Def == DamageDefOf.Burn ||
                    dinfo.Def == DamageDefOf.Frostbite ||
                    dinfo.Def == DamageDefOf.AcidBurn ||
                    dinfo.Def == DamageDefOf.Bomb ||
                    dinfo.Def == DamageDefOf.EMP ||
                    dinfo.Def == DamageDefOf.ToxGas));
            float mult = isRangedOrBlast ? mults.RangedMult : mults.MeleeMult;
            if (Mathf.Abs(mult - 1f) > 0.001f)
            {
                dinfo.SetAmount(Mathf.Max(1f, dinfo.Amount * mult));
            }
        }

        public static void RescaleLiveGiantInjuries(ThingDef raceDef, float hpRatio, float newHealthMult = 1f)
        {
            if (raceDef == null || Mathf.Abs(hpRatio - 1f) <= 1e-4f || hpRatio <= 0f)
            {
                return;
            }

            if (Current.ProgramState == ProgramState.Playing && Find.Maps != null)
            {
                List<Map> maps = Find.Maps;
                for (int m = 0; m < maps.Count; m++)
                {
                    Map map = maps[m];
                    IReadOnlyList<Pawn> mapPawns = map?.mapPawns?.AllPawnsSpawned;
                    if (mapPawns == null)
                    {
                        continue;
                    }
                    for (int i = 0; i < mapPawns.Count; i++)
                    {
                        Pawn p = mapPawns[i];
                        if (p != null && ReferenceEquals(p.def, raceDef) && !p.Dead)
                        {
                            RescaleSinglePawnInjuries(p, hpRatio, newHealthMult);
                        }
                    }
                }
            }

            WorldPawns worldPawns = Current.Game?.World?.worldPawns;
            if (worldPawns != null)
            {
                foreach (Pawn wp in worldPawns.AllPawnsAlive)
                {
                    if (wp != null && ReferenceEquals(wp.def, raceDef) && !wp.Dead)
                    {
                        RescaleSinglePawnInjuries(wp, hpRatio, newHealthMult);
                    }
                }
            }
        }

        public static void RescaleSinglePawnInjuries(Pawn pawn, float hpRatio, float? appliedHealthMult = null)
        {
            List<Hediff> hediffs = pawn?.health?.hediffSet?.hediffs;
            if (hediffs == null || Mathf.Abs(hpRatio - 1f) <= 1e-4f || hpRatio <= 0f)
            {
                return;
            }

            bool modified = false;
            for (int i = 0; i < hediffs.Count; i++)
            {
                if (hediffs[i] is Hediff_Injury injury)
                {
                    float curSev = HediffSeverityIntField != null
                        ? (float)HediffSeverityIntField.GetValue(injury)
                        : injury.Severity;
                    float minSev = Mathf.Max(0.01f, injury.def != null ? injury.def.minSeverity : 0f);
                    float maxSev = (injury.def != null && injury.def.maxSeverity > 0f) ? injury.def.maxSeverity : float.MaxValue;
                    float newSev = Mathf.Clamp(curSev * hpRatio, minSev, maxSev);
                    if (HediffSeverityIntField != null)
                    {
                        HediffSeverityIntField.SetValue(injury, newSev);
                    }
                    else
                    {
                        injury.Severity = newSev;
                    }
                    modified = true;
                }
            }

            if (modified && pawn.RaceProps?.body != null && DefDatabase<PawnCapacityDef>.DefCount > 0)
            {
                pawn.health.hediffSet.DirtyCache();
                if (Scribe.mode == LoadSaveMode.Inactive && Current.ProgramState == ProgramState.Playing)
                {
                    pawn.health.summaryHealth?.Notify_HealthChanged();
                    pawn.Drawer?.renderer?.WoundOverlays?.ClearCache();
                }
            }
            CompGiantRig rig = GiantFastLookup.TryGetRig(pawn);
            if (rig != null)
            {
                if (appliedHealthMult.HasValue)
                {
                    rig.SyncAppliedHealthScaleMultiplier(appliedHealthMult.Value);
                }
                rig.InvalidateHealthScaleAndWoundCaches();
            }
        }

        private static void RefreshLiveGiantRigProfilesAndHealth(ThingDef raceDef, float activeHealthMult)
        {
            if (Current.ProgramState != ProgramState.Playing || Find.Maps == null)
            {
                return;
            }

            List<Map> maps = Find.Maps;
            for (int m = 0; m < maps.Count; m++)
            {
                IReadOnlyList<Pawn> mapPawns = maps[m]?.mapPawns?.AllPawnsSpawned;
                if (mapPawns == null)
                {
                    continue;
                }
                for (int i = 0; i < mapPawns.Count; i++)
                {
                    Pawn p = mapPawns[i];
                    if (p != null && ReferenceEquals(p.def, raceDef) && !p.Dead)
                    {
                        if (p.RaceProps?.body != null)
                        {
                            p.health?.summaryHealth?.Notify_HealthChanged();
                        }
                        CompGiantRig rig = GiantFastLookup.TryGetRig(p);
                        if (rig != null)
                        {
                            rig.SyncAppliedHealthScaleMultiplier(activeHealthMult);
                            rig.InvalidateHealthScaleAndWoundCaches();
                            IReadOnlyList<BonePartWeaponGroup> grps = rig.PartCombat?.Groups;
                            if (grps != null)
                            {
                                for (int g = 0; g < grps.Count; g++)
                                {
                                    BonePartWeaponGroup grp = grps[g];
                                    if (grp?.Attacks == null || grp.Attacks.Length == 0 || grp.CooldownTicksLeft <= 12)
                                    {
                                        continue;
                                    }
                                    float maxCdSec = 0.2f;
                                    for (int a = 0; a < grp.Attacks.Length; a++)
                                    {
                                        if (grp.Attacks[a] != null)
                                        {
                                            maxCdSec = Mathf.Max(maxCdSec, grp.Attacks[a].CooldownFor(raceDef));
                                        }
                                    }
                                    int capTicks = Mathf.Max(12, Mathf.CeilToInt(maxCdSec * 60f));
                                    if (grp.CooldownTicksLeft > capTicks)
                                    {
                                        grp.CooldownTicksLeft = capTicks;
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        private static void InvalidateAllModifiedStatCaches()
        {
            if (Current.ProgramState != ProgramState.Playing || Find.Maps == null)
            {
                return;
            }

            if (!statCacheReflectResolved)
            {
                statCacheReflectResolved = true;
                statWorkerSetDirtyMethod = AccessTools.Method(typeof(StatWorker), "SetDirty", Type.EmptyTypes);
                statWorkerClearCacheForThingMethod = AccessTools.Method(typeof(StatWorker), "ClearCacheForThing", new[] { typeof(Thing) });
            }

            StatDef[] targetStats =
            {
                StatDefOf.MoveSpeed,
                StatDefOf.ArmorRating_Sharp,
                StatDefOf.ArmorRating_Blunt,
                StatDefOf.ArmorRating_Heat
            };

            for (int s = 0; s < targetStats.Length; s++)
            {
                StatWorker worker = targetStats[s]?.Worker;
                if (worker == null)
                {
                    continue;
                }
                if (statWorkerSetDirtyMethod != null)
                {
                    try
                    {
                        statWorkerSetDirtyMethod.Invoke(worker, null);
                        continue;
                    }
                    catch
                    {
                    }
                }
                if (statWorkerClearCacheForThingMethod != null)
                {
                    List<Map> maps = Find.Maps;
                    for (int m = 0; m < maps.Count; m++)
                    {
                        IReadOnlyList<Pawn> mapPawns = maps[m]?.mapPawns?.AllPawnsSpawned;
                        if (mapPawns == null) continue;
                        for (int i = 0; i < mapPawns.Count; i++)
                        {
                            Pawn p = mapPawns[i];
                            if (p != null && GiantFastLookup.MightBeGiant(p))
                            {
                                try { statWorkerClearCacheForThingMethod.Invoke(worker, new object[] { p }); } catch { }
                            }
                        }
                    }
                }
            }
        }

        public static bool IsGiantRaceThingDef(ThingDef def)
        {
            if (def?.race == null || def.IsCorpse || def.comps == null)
            {
                return false;
            }
            for (int c = 0; c < def.comps.Count; c++)
            {
                CompProperties cp = def.comps[c];
                if (cp is CompProperties_GiantRig || (cp?.compClass != null && typeof(CompGiantRig).IsAssignableFrom(cp.compClass)))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool TryReadStatBaseExact(List<StatModifier> list, StatDef stat, out float val)
        {
            val = 0f;
            if (list == null || stat == null)
            {
                return false;
            }
            for (int i = 0; i < list.Count; i++)
            {
                StatModifier sm = list[i];
                if (sm != null && ReferenceEquals(sm.stat, stat))
                {
                    val = sm.value;
                    return true;
                }
            }
            return false;
        }

        private static void WriteStatBaseExact(List<StatModifier> list, StatDef stat, float newValue)
        {
            if (list == null || stat == null)
            {
                return;
            }
            for (int i = 0; i < list.Count; i++)
            {
                StatModifier sm = list[i];
                if (sm != null && ReferenceEquals(sm.stat, stat))
                {
                    sm.value = newValue;
                    return;
                }
            }
        }
    }

    /// <summary>
    /// Standalone popup dialog opened when left-clicking a giant creature row in Mod Settings.
    /// Allows fine-grained slider & numeric adjustment of all 7 core stat multipliers with live preview and reset.
    /// </summary>
    public sealed class Dialog_GiantStatOverride : Window
    {
        private readonly ThingDef raceDef;
        private readonly string displayName;
        private readonly string sourceLabel;
        private readonly GiantStatBaseline baseline;
        private readonly GiantStatOverrideEntry working;
        private readonly string[] textBuffers = new string[7];
        private int focusedBufferIndex = -1;
        private Vector2 rowsScrollPos = Vector2.zero;

        public override Vector2 InitialSize => new Vector2(
            Mathf.Min(640f, UI.screenWidth - 40f),
            Mathf.Min(488f, UI.screenHeight - 40f));

        public Dialog_GiantStatOverride(ThingDef raceDef, string displayName, string sourceLabel)
        {
            this.raceDef = raceDef;
            this.displayName = displayName ?? raceDef?.label ?? raceDef?.defName ?? string.Empty;
            this.sourceLabel = sourceLabel ?? string.Empty;
            baseline = GiantStatOverrideManager.EnsureBaselineCaptured(raceDef);

            if (raceDef != null &&
                GiantCreatureFrameworkMod.Settings.TryGetStatOverride(raceDef.defName, out GiantStatOverrideEntry saved) &&
                saved != null)
            {
                working = saved.Clone();
            }
            else
            {
                working = new GiantStatOverrideEntry();
            }
            SyncAllTextBuffers();

            doCloseX = true;
            doCloseButton = false;
            draggable = true;
            absorbInputAroundWindow = true;
            closeOnClickedOutside = false;
            closeOnCancel = true;
            onlyOneOfTypeAllowed = true;
        }

        private void SyncAllTextBuffers()
        {
            textBuffers[0] = working.healthScaleMultiplier.ToString("0.00", CultureInfo.InvariantCulture);
            textBuffers[1] = working.meleeDamageMultiplier.ToString("0.00", CultureInfo.InvariantCulture);
            textBuffers[2] = working.rangedDamageMultiplier.ToString("0.00", CultureInfo.InvariantCulture);
            textBuffers[3] = working.cooldownMultiplier.ToString("0.00", CultureInfo.InvariantCulture);
            textBuffers[4] = working.armorMultiplier.ToString("0.00", CultureInfo.InvariantCulture);
            textBuffers[5] = working.moveSpeedMultiplier.ToString("0.00", CultureInfo.InvariantCulture);
            textBuffers[6] = working.combatPowerMultiplier.ToString("0.00", CultureInfo.InvariantCulture);
        }

        private void CommitWorkingToSettings()
        {
            if (raceDef == null || string.IsNullOrEmpty(raceDef.defName))
            {
                return;
            }

            working.ClampInPlace();
            GiantCreatureFrameworkSettings settings = GiantCreatureFrameworkMod.Settings;
            if (working.IsDefault)
            {
                settings.RemoveStatOverride(raceDef.defName);
                GiantStatOverrideManager.ApplySingleDefOverride(raceDef, null);
            }
            else
            {
                GiantStatOverrideEntry target = settings.GetOrCreateStatOverride(raceDef.defName);
                target.CopyFrom(working);
                GiantStatOverrideManager.ApplySingleDefOverride(raceDef, target);
            }
        }

        public override void PreClose()
        {
            base.PreClose();
            CommitWorkingToSettings();
            GiantCreatureFrameworkMod.Instance?.WriteSettings();
        }

        public override void DoWindowContents(Rect inRect)
        {
            if (raceDef == null)
            {
                Close(doCloseSound: false);
                return;
            }

            float y = inRect.y;
            TextAnchor prevAnchor = Text.Anchor;
            GameFont prevFont = Text.Font;
            Color prevColor = GUI.color;

            try
            {
                // Header: Giant Name + Source Badge
                Text.Font = GameFont.Medium;
                Text.Anchor = TextAnchor.MiddleLeft;
                Widgets.Label(new Rect(inRect.x, y, inRect.width - 170f, 30f), "GCF_StatOverride_WindowTitle".Translate(displayName));

                Text.Font = GameFont.Small;
                Text.Anchor = TextAnchor.MiddleRight;
                GUI.color = new Color(0.68f, 0.86f, 0.96f);
                Widgets.Label(new Rect(inRect.xMax - 166f, y + 2f, 134f, 26f), sourceLabel);
                GUI.color = Color.white;
                y += 32f;

                // Live Baseline -> Effective Stat Summary Strip
                if (baseline != null)
                {
                    float effHp = Mathf.Max(0.05f, baseline.BaseHealthScale * working.healthScaleMultiplier);
                    float effSpd = baseline.HasMoveSpeed ? Mathf.Max(0.10f, baseline.BaseMoveSpeed * working.moveSpeedMultiplier) : 0f;
                    int effSharp = Mathf.RoundToInt(Mathf.Clamp(baseline.BaseArmorSharp * working.armorMultiplier, 0f, 2f) * 100f);
                    int effBlunt = Mathf.RoundToInt(Mathf.Clamp(baseline.BaseArmorBlunt * working.armorMultiplier, 0f, 2f) * 100f);
                    int effHeat = Mathf.RoundToInt(Mathf.Clamp(baseline.BaseArmorHeat * working.armorMultiplier, 0f, 2f) * 100f);

                    Rect summaryBox = new Rect(inRect.x, y, inRect.width, 30f);
                    Widgets.DrawMenuSection(summaryBox);
                    Text.Font = GameFont.Tiny;
                    Text.Anchor = TextAnchor.MiddleLeft;
                    GUI.color = new Color(0.84f, 0.88f, 0.94f);
                    string summaryText = "GCF_StatOverride_LiveSummary".Translate(
                        baseline.BaseHealthScale.ToString("0.00"),
                        effHp.ToString("0.00"),
                        effSpd.ToString("0.00"),
                        $"{effSharp}%/{effBlunt}%/{effHeat}%");
                    Widgets.Label(new Rect(summaryBox.x + 8f, summaryBox.y, summaryBox.width - 16f, summaryBox.height), summaryText);
                    GUI.color = Color.white;
                    Text.Font = GameFont.Small;
                    y += 38f;
                }
                else
                {
                    Widgets.DrawLineHorizontal(inRect.x, y, inRect.width);
                    y += 10f;
                }

                // 7 Multiplier Rows (scrollable when UI scale or low screen resolution shrinks window height)
                float footerY = inRect.yMax - 34f;
                float listOutH = Mathf.Max(80f, footerY - 10f - y);
                const float contentH = 7f * 44f;
                bool hasScroll = contentH > listOutH + 0.5f;
                Rect listOutRect = new Rect(inRect.x, y, inRect.width, listOutH);
                Rect listViewRect = new Rect(0f, 0f, inRect.width - (hasScroll ? 16f : 0f), contentH);

                bool changed = false;
                Widgets.BeginScrollView(listOutRect, ref rowsScrollPos, listViewRect);
                try
                {
                    float ry = 0f;
                    changed |= DrawMultiplierRow(
                        0,
                        ref ry,
                        listViewRect,
                        "GCF_StatOverride_HealthScale".Translate(),
                        "GCF_StatOverride_HealthScale_Desc".Translate(),
                        ref working.healthScaleMultiplier,
                        sliderMin: 0.10f,
                        sliderMax: 5.00f,
                        hardMin: 0.05f,
                        hardMax: 20.00f);

                    changed |= DrawMultiplierRow(
                        1,
                        ref ry,
                        listViewRect,
                        "GCF_StatOverride_MeleeDamage".Translate(),
                        "GCF_StatOverride_MeleeDamage_Desc".Translate(),
                        ref working.meleeDamageMultiplier,
                        sliderMin: 0.10f,
                        sliderMax: 5.00f,
                        hardMin: 0.05f,
                        hardMax: 20.00f);

                    changed |= DrawMultiplierRow(
                        2,
                        ref ry,
                        listViewRect,
                        "GCF_StatOverride_RangedDamage".Translate(),
                        "GCF_StatOverride_RangedDamage_Desc".Translate(),
                        ref working.rangedDamageMultiplier,
                        sliderMin: 0.10f,
                        sliderMax: 5.00f,
                        hardMin: 0.05f,
                        hardMax: 20.00f);

                    changed |= DrawMultiplierRow(
                        3,
                        ref ry,
                        listViewRect,
                        "GCF_StatOverride_Cooldown".Translate(),
                        "GCF_StatOverride_Cooldown_Desc".Translate(),
                        ref working.cooldownMultiplier,
                        sliderMin: 0.20f,
                        sliderMax: 3.00f,
                        hardMin: 0.10f,
                        hardMax: 10.00f);

                    changed |= DrawMultiplierRow(
                        4,
                        ref ry,
                        listViewRect,
                        "GCF_StatOverride_Armor".Translate(),
                        "GCF_StatOverride_Armor_Desc".Translate(),
                        ref working.armorMultiplier,
                        sliderMin: 0.00f,
                        sliderMax: 3.00f,
                        hardMin: 0.00f,
                        hardMax: 10.00f);

                    changed |= DrawMultiplierRow(
                        5,
                        ref ry,
                        listViewRect,
                        "GCF_StatOverride_MoveSpeed".Translate(),
                        "GCF_StatOverride_MoveSpeed_Desc".Translate(),
                        ref working.moveSpeedMultiplier,
                        sliderMin: 0.20f,
                        sliderMax: 3.00f,
                        hardMin: 0.10f,
                        hardMax: 10.00f);

                    changed |= DrawMultiplierRow(
                        6,
                        ref ry,
                        listViewRect,
                        "GCF_StatOverride_CombatPower".Translate(),
                        "GCF_StatOverride_CombatPower_Desc".Translate(),
                        ref working.combatPowerMultiplier,
                        sliderMin: 0.10f,
                        sliderMax: 5.00f,
                        hardMin: 0.05f,
                        hardMax: 20.00f);
                }
                finally
                {
                    Widgets.EndScrollView();
                }

                if (changed)
                {
                    CommitWorkingToSettings();
                }

                // Footer Buttons
                Widgets.DrawLineHorizontal(inRect.x, footerY - 8f, inRect.width);

                bool isDefault = working.IsDefault;
                Color btnPrev = GUI.color;
                if (isDefault)
                {
                    GUI.color = new Color(0.65f, 0.65f, 0.65f, 0.75f);
                }
                if (Widgets.ButtonText(new Rect(inRect.x, footerY, 190f, 32f), "GCF_StatOverride_ResetSingleBtn".Translate(), active: !isDefault))
                {
                    working.ResetToDefault();
                    SyncAllTextBuffers();
                    focusedBufferIndex = -1;
                    CommitWorkingToSettings();
                    SoundDefOf.Checkbox_TurnedOff.PlayOneShotOnCamera();
                }
                GUI.color = btnPrev;

                if (Widgets.ButtonText(new Rect(inRect.xMax - 150f, footerY, 150f, 32f), "GCF_StatOverride_ConfirmBtn".Translate()))
                {
                    SoundDefOf.Click.PlayOneShotOnCamera();
                    Close(doCloseSound: false);
                }
            }
            finally
            {
                Text.Anchor = prevAnchor;
                Text.Font = prevFont;
                GUI.color = prevColor;
            }
        }

        private bool DrawMultiplierRow(
            int rowIdx,
            ref float y,
            Rect inRect,
            string label,
            string tooltip,
            ref float value,
            float sliderMin,
            float sliderMax,
            float hardMin,
            float hardMax)
        {
            const float rowH = 44f;
            Rect rowRect = new Rect(inRect.x, y, inRect.width, rowH);
            if (rowIdx % 2 == 1)
            {
                Widgets.DrawLightHighlight(rowRect);
            }
            if (Mouse.IsOver(rowRect))
            {
                Widgets.DrawHighlight(rowRect);
                TooltipHandler.TipRegion(rowRect, tooltip);
            }

            bool modified = false;
            bool isNonDefault = Mathf.Abs(value - 1f) > 0.001f;

            // Left label
            Rect labelRect = new Rect(rowRect.x + 6f, rowRect.y, 168f, rowH);
            Text.Anchor = TextAnchor.MiddleLeft;
            GUI.color = isNonDefault ? new Color(1.0f, 0.88f, 0.45f) : Color.white;
            Widgets.Label(labelRect, label);
            GUI.color = Color.white;

            // Slider (roundTo = -1f prevents passive IMGUI frames from rounding & overwriting custom typed decimals!)
            float sliderX = labelRect.xMax + 8f;
            float rightControlsW = 196f;
            float sliderW = Mathf.Max(80f, rowRect.width - (sliderX - rowRect.x) - rightControlsW - 6f);
            Rect sliderRect = new Rect(sliderX, rowRect.y + 13f, sliderW, 22f);
            float sliderIn = Mathf.Clamp(value, sliderMin, sliderMax);
            float sliderOut = Widgets.HorizontalSlider(sliderRect, sliderIn, sliderMin, sliderMax, middleAlignment: false, label: null, leftAlignedLabel: null, rightAlignedLabel: null, roundTo: -1f);
            if (Mathf.Abs(sliderOut - sliderIn) > 1e-4f)
            {
                float snapped = Mathf.Round(sliderOut * 20f) * 0.05f;
                value = Mathf.Clamp((float)Math.Round(snapped, 2), hardMin, hardMax);
                textBuffers[rowIdx] = value.ToString("0.00", CultureInfo.InvariantCulture);
                focusedBufferIndex = -1;
                modified = true;
            }

            // -0.1 / Numeric Box / +0.1 / 1x Reset
            float cx = sliderRect.xMax + 8f;
            float btnY = rowRect.y + 8f;
            if (Widgets.ButtonText(new Rect(cx, btnY, 34f, 28f), "-"))
            {
                value = Mathf.Clamp((float)Math.Round(value - 0.10f, 2), hardMin, hardMax);
                textBuffers[rowIdx] = value.ToString("0.00", CultureInfo.InvariantCulture);
                focusedBufferIndex = -1;
                modified = true;
            }
            cx += 38f;

            string ctrlName = "GCF_StatMultBuf_" + rowIdx;
            GUI.SetNextControlName(ctrlName);
            Rect boxRect = new Rect(cx, btnY + 1f, 64f, 26f);
            string newBuf = Widgets.TextField(boxRect, textBuffers[rowIdx] ?? "1.00");
            if (!string.Equals(newBuf, textBuffers[rowIdx], StringComparison.Ordinal))
            {
                textBuffers[rowIdx] = newBuf;
                focusedBufferIndex = rowIdx;
                if (float.TryParse(newBuf.Trim().TrimEnd('x', 'X'), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed))
                {
                    float clamped = Mathf.Clamp(parsed, hardMin, hardMax);
                    if (Mathf.Abs(clamped - value) > 1e-4f)
                    {
                        value = clamped;
                        modified = true;
                    }
                }
            }
            else if (focusedBufferIndex == rowIdx && GUI.GetNameOfFocusedControl() != ctrlName)
            {
                textBuffers[rowIdx] = value.ToString("0.00", CultureInfo.InvariantCulture);
                focusedBufferIndex = -1;
            }
            cx += 68f;

            if (Widgets.ButtonText(new Rect(cx, btnY, 34f, 28f), "+"))
            {
                value = Mathf.Clamp((float)Math.Round(value + 0.10f, 2), hardMin, hardMax);
                textBuffers[rowIdx] = value.ToString("0.00", CultureInfo.InvariantCulture);
                focusedBufferIndex = -1;
                modified = true;
            }
            cx += 38f;

            Color rstPrev = GUI.color;
            if (!isNonDefault)
            {
                GUI.color = new Color(0.6f, 0.6f, 0.6f, 0.65f);
            }
            if (Widgets.ButtonText(new Rect(cx, btnY, 42f, 28f), "1x", active: isNonDefault))
            {
                value = 1f;
                textBuffers[rowIdx] = "1.00";
                focusedBufferIndex = -1;
                modified = true;
            }
            GUI.color = rstPrev;

            y += rowH;
            return modified;
        }
    }
}
