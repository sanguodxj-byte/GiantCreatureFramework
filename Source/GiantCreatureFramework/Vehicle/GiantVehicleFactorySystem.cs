using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using HarmonyLib;
using RimWorld;
using Unity.Collections;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.Sound;

namespace GiantCreatureFramework
{
    [DefOf]
    public static class GCF_VehicleFactoryDefOf
    {
        public static ShaderTypeDef GCF_VehicleHologram;
        public static ThingDef GCF_UnfinishedGiantVehicle;
        public static JobDef GCF_RepairGiantVehicleAtFactory;

        static GCF_VehicleFactoryDefOf()
        {
            DefOfHelper.EnsureInitializedInCtor(typeof(GCF_VehicleFactoryDefOf));
        }
    }

    /// <summary>
    /// Attach to any RecipeDef on Building_GiantVehicleFactory to fabricate a GCF vehicle Pawn.
    /// </summary>
    public class GiantVehicleProductionExtension : DefModExtension
    {
        public PawnKindDef vehiclePawnKind;
        public float previewScale = 1.0f;
        public bool spawnDormant = true;
    }

    public class CompProperties_GiantVehicleFactory : CompProperties
    {
        /// <summary>
        /// Work ticks required per missing HP when repairing a docked vehicle.
        /// </summary>
        public float repairWorkPerHp = 6.0f;

        /// <summary>
        /// Steel consumed per missing HP repaired (0 = free repair).
        /// </summary>
        public float repairSteelPerHp = 0.025f;

        /// <summary>
        /// Extra cell margin around the 7x7 factory footprint when detecting a docked vehicle.
        /// </summary>
        public int dockSearchMarginCells = 1;

        /// <summary>
        /// Whether docking repair is enabled by default.
        /// </summary>
        public bool allowDockingRepair = true;

        public CompProperties_GiantVehicleFactory()
        {
            compClass = typeof(CompGiantVehicleFactory);
        }
    }

    public class CompGiantVehicleFactory : ThingComp
    {
        public CompProperties_GiantVehicleFactory Props => (CompProperties_GiantVehicleFactory)props;
    }

    public readonly struct GiantVehiclePartSlot
    {
        public readonly int boneIndex;
        public readonly string displayLabel;
        public readonly float weightHp;
        public readonly float start01;
        public readonly float end01;
        public readonly BodyPartRecord linkedBodyPart;

        public GiantVehiclePartSlot(
            int boneIndex,
            string displayLabel,
            float weightHp,
            float start01,
            float end01,
            BodyPartRecord linkedBodyPart)
        {
            this.boneIndex = boneIndex;
            this.displayLabel = displayLabel;
            this.weightHp = weightHp;
            this.start01 = start01;
            this.end01 = end01;
            this.linkedBodyPart = linkedBodyPart;
        }
    }

    /// <summary>
    /// Deterministic HP-weighted strict single-part assembly schedule derived from GiantRigDef topology.
    /// </summary>
    public sealed class GiantVehicleAssemblySchedule
    {
        private static readonly Dictionary<(ThingDef raceDef, GiantRigDef rigDef), GiantVehicleAssemblySchedule> Cache = new();

        public readonly GiantRigDef rigDef;
        public readonly GiantVehiclePartSlot[] slots;
        public readonly int[] boneToSlotIndex;
        public readonly float totalWeightHp;

        private GiantVehicleAssemblySchedule(
            GiantRigDef rigDef,
            GiantVehiclePartSlot[] slots,
            int[] boneToSlotIndex,
            float totalWeightHp)
        {
            this.rigDef = rigDef;
            this.slots = slots;
            this.boneToSlotIndex = boneToSlotIndex;
            this.totalWeightHp = totalWeightHp;
        }

        public static void ClearCache()
        {
            Cache.Clear();
        }

        public static GiantVehicleAssemblySchedule GetOrBuild(ThingDef raceDef, GiantRigDef rigDef)
        {
            if (raceDef == null || rigDef == null)
            {
                return null;
            }
            var key = (raceDef, rigDef);
            if (Cache.TryGetValue(key, out GiantVehicleAssemblySchedule existing))
            {
                return existing;
            }

            rigDef.EnsureTopologyBuilt();
            BoneNodeDef[] nodes = rigDef.SortedNodes;
            int count = nodes?.Length ?? 0;
            int[] boneToSlot = new int[count];
            for (int i = 0; i < count; i++)
            {
                boneToSlot[i] = -1;
            }

            if (count == 0)
            {
                var empty = new GiantVehicleAssemblySchedule(rigDef, Array.Empty<GiantVehiclePartSlot>(), boneToSlot, 1f);
                Cache[key] = empty;
                return empty;
            }

            BodyDef body = raceDef.race?.body;
            float healthScale = Mathf.Max(0.1f, raceDef.race?.baseHealthScale ?? 1f);

            var visualIndices = new List<int>(count);
            var resolvedParts = new BodyPartRecord[count];
            var sharedAreaByPart = new Dictionary<BodyPartRecord, float>();
            float linkedHpSum = 0f;
            int linkedCount = 0;

            for (int i = 0; i < count; i++)
            {
                BoneNodeDef node = nodes[i];
                if (node == null)
                {
                    continue;
                }
                bool hasTex = !string.IsNullOrEmpty(node.GetTexPath(GiantBoneViewSector.Dorsal))
                    || !string.IsNullOrEmpty(node.GetTexPath(GiantBoneViewSector.East))
                    || !string.IsNullOrEmpty(node.GetTexPath(GiantBoneViewSector.West));
                if (!hasTex)
                {
                    continue;
                }

                visualIndices.Add(i);
                BodyPartRecord part = null;
                if (body != null && node.linkedBodyPart != null)
                {
                    part = GiantRigDef.ResolveLinkedBodyPartRecord(
                        body,
                        node.linkedBodyPart,
                        node.linkedBodyPartCustomLabel,
                        node.linkedBodyPartIndex);
                }
                resolvedParts[i] = part;
                if (part != null)
                {
                    float area = Mathf.Max(0.05f, node.drawSize.x * node.drawSize.y);
                    if (sharedAreaByPart.TryGetValue(part, out float acc))
                    {
                        sharedAreaByPart[part] = acc + area;
                    }
                    else
                    {
                        sharedAreaByPart[part] = area;
                        linkedHpSum += Mathf.Max(5f, part.def.hitPoints * healthScale);
                        linkedCount++;
                    }
                }
            }

            // Strictly sort assembly order from lowest render layer to highest render layer (bottom-to-top)
            visualIndices.Sort((a, b) =>
            {
                int cmp = nodes[a].layerOffset.CompareTo(nodes[b].layerOffset);
                return cmp != 0 ? cmp : a.CompareTo(b);
            });

            float fallbackWeight = linkedCount > 0
                ? Mathf.Max(10f, (linkedHpSum / linkedCount) * 0.18f)
                : 25f;

            int slotCount = visualIndices.Count;
            var rawWeights = new float[slotCount];
            float totalWeight = 0f;
            for (int s = 0; s < slotCount; s++)
            {
                int boneIdx = visualIndices[s];
                BoneNodeDef node = nodes[boneIdx];
                BodyPartRecord part = resolvedParts[boneIdx];
                float w;
                if (part != null)
                {
                    float partMaxHp = Mathf.Max(5f, part.def.hitPoints * healthScale);
                    float area = Mathf.Max(0.05f, node.drawSize.x * node.drawSize.y);
                    float totalArea = sharedAreaByPart.TryGetValue(part, out float ta) ? Mathf.Max(0.05f, ta) : area;
                    w = Mathf.Max(4f, partMaxHp * (area / totalArea));
                }
                else
                {
                    w = fallbackWeight;
                }
                rawWeights[s] = w;
                totalWeight += w;
            }

            if (totalWeight <= 1e-4f)
            {
                totalWeight = 1f;
            }

            var builtSlots = new GiantVehiclePartSlot[slotCount];
            float cursor = 0f;
            for (int s = 0; s < slotCount; s++)
            {
                int boneIdx = visualIndices[s];
                BoneNodeDef node = nodes[boneIdx];
                BodyPartRecord part = resolvedParts[boneIdx];
                float start01 = cursor / totalWeight;
                cursor += rawWeights[s];
                float end01 = s == slotCount - 1 ? 1f : cursor / totalWeight;

                string label = !string.IsNullOrEmpty(node.label)
                    ? node.label
                    : (part != null ? part.LabelCap : node.nodeId);

                builtSlots[s] = new GiantVehiclePartSlot(
                    boneIdx,
                    label,
                    rawWeights[s],
                    start01,
                    end01,
                    part);
                boneToSlot[boneIdx] = s;
            }

            var schedule = new GiantVehicleAssemblySchedule(rigDef, builtSlots, boneToSlot, totalWeight);
            Cache[key] = schedule;
            return schedule;
        }

        public int ResolveActiveSlot(float globalProgress01, out float localProgress01)
        {
            if (slots.Length == 0)
            {
                localProgress01 = 1f;
                return -1;
            }

            float p = Mathf.Clamp01(globalProgress01);
            if (p >= 0.9999f)
            {
                localProgress01 = 1f;
                return slots.Length;
            }

            for (int i = 0; i < slots.Length; i++)
            {
                GiantVehiclePartSlot slot = slots[i];
                if (p < slot.end01 || i == slots.Length - 1)
                {
                    float span = Mathf.Max(1e-5f, slot.end01 - slot.start01);
                    localProgress01 = Mathf.Clamp01((p - slot.start01) / span);
                    return i;
                }
            }

            localProgress01 = 1f;
            return slots.Length;
        }
    }

    /// <summary>
    /// Shared unfinished vehicle frame on Building_GiantVehicleFactory:
    /// - Clears Creator lock so any workshop colonist can take shifts.
    /// - Suppresses default box graphic so Building_GiantVehicleFactory renders the full skeletal hologram/solid preview.
    /// </summary>
    public class UnfinishedGiantVehicle : UnfinishedThing
    {
        public override void SpawnSetup(Map map, bool respawningAfterLoad)
        {
            base.SpawnSetup(map, respawningAfterLoad);
            Creator = null;
        }

        public override void TickRare()
        {
            base.TickRare();
            if (Creator != null)
            {
                Creator = null;
            }
        }

        protected override void DrawAt(Vector3 drawLoc, bool flip = false)
        {
            // Rendered by Building_GiantVehicleFactory with full HP-weighted skeletal hologram progression.
        }
    }

    /// <summary>
    /// 7x7 standable Vehicle Fabrication &amp; Repair Bay.
    /// Supports WorkTable-driven strict single-part HP-weighted fabrication with hologram-to-solid transition,
    /// and docked vehicle single-part repair when idle.
    /// </summary>
    public class Building_GiantVehicleFactory : Building_WorkTable
    {
        private static readonly int PropColorId = Shader.PropertyToID("_Color");
        private static readonly int PropHoloParamsId = Shader.PropertyToID("_HoloParams");
        private static readonly int PropTexelSizeId = Shader.PropertyToID("_TexelSize");
        private static readonly int PropTileRectId = Shader.PropertyToID("_TileRect");
        private static readonly Color BuildWorkingHoloColor = new Color(0.20f, 0.88f, 1.00f, 0.88f);
        private static readonly Color BuildIdleHoloColor = new Color(1.00f, 0.72f, 0.22f, 0.78f);
        private static readonly Color RepairHoloColor = new Color(0.22f, 0.96f, 0.56f, 0.88f);
        private static readonly Color RepairIdleHoloColor = new Color(0.85f, 0.75f, 0.28f, 0.74f);

        /// <summary>
        /// Optional renderer extension hook (e.g. GCF.IronTide Oblique45VehicleRenderer) so oblique-45 vehicles
        /// render build previews using their exact atlas meshes and 3D-to-2D projection with zero transition shift.
        /// Signature: (factory, uft, rigDef, schedule, activeSlot, localProg, holoColor, isWorking) -> handled.
        /// </summary>
        public static Func<Building_GiantVehicleFactory, UnfinishedGiantVehicle, GiantRigDef, GiantVehicleAssemblySchedule, int, float, Color, bool, bool> CustomBuildPreviewDrawer;

        /// <summary>
        /// Optional renderer extension hook for docked vehicle repair hologram overlays.
        /// Signature: (factory, vehicle, targetPart, isMissing, progress01, holoColor, isWorking) -> handled.
        /// </summary>
        public static Func<Building_GiantVehicleFactory, Pawn, BodyPartRecord, bool, float, Color, bool, bool> CustomRepairOverlayDrawer;

        /// <summary>
        /// Optional renderer extension hook returning the world-space XZ/Y position of a bone during fabrication
        /// so welding sparks spawn on the exact rendered bone location.
        /// </summary>
        public static Func<Building_GiantVehicleFactory, GiantRigDef, int, float, Vector3?> CustomPreviewBoneWorldPosResolver;

        private static MaterialPropertyBlock sharedHoloBlock;

        private bool repairBayEnabled = true;

        // Docked repair runtime state
        private Pawn activeRepairVehicle;
        private int activeRepairPartIndex = -1;
        private float repairWorkDone;
        private float repairWorkRequired;
        private int lastRepairWorkTick = -999;
        private int lastBuildWorkTick = -999;
        private int lastSparkTick = -999;
        private float lastObservedUftWorkLeft = -1f;
        private int lastObservedUftId = -1;

        // Cached static skeletal pose for fabrication preview
        private GiantRigDef cachedPreviewRig;
        private IntVec3 cachedPreviewPos = IntVec3.Invalid;
        private Rot4 cachedPreviewRot = Rot4.Invalid;
        private float cachedPreviewScale = -1f;
        private BoneWorldPose[] cachedPreviewPoses = Array.Empty<BoneWorldPose>();
        private int[] cachedDrawOrder = Array.Empty<int>();

        // Scratch buffers for docked repair missing-part hologram rendering
        private BoneWorldPose[] repairPoseScratch = Array.Empty<BoneWorldPose>();
        private BoneLocalPose[] repairLocalScratch = Array.Empty<BoneLocalPose>();
        private bool[] repairMissingScratch = Array.Empty<bool>();

        private CompGiantVehicleFactory cachedFactoryComp;
        public CompGiantVehicleFactory FactoryComp => cachedFactoryComp ??= GetComp<CompGiantVehicleFactory>();

        // Per-map thread-safe registry of impassable perimeter wall cells (3 closed sides + 2 exit corner pillars).
        // Only the open exit mouth along factory.Rotation.FacingCell and the interior bay remain passable.
        private sealed class FactoryWallMapCache
        {
            public readonly object SyncRoot = new object();
            public readonly List<Building_GiantVehicleFactory> Factories = new List<Building_GiantVehicleFactory>();
            public volatile int[] BlockedCellIndices = Array.Empty<int>();
            public volatile HashSet<int> BlockedCellSet = new HashSet<int>();
        }

        private static readonly ConcurrentDictionary<int, FactoryWallMapCache> WallCacheByMapId = new();

        public static bool HasAnyBlockedFactoryWalls => !WallCacheByMapId.IsEmpty;

        /// <summary>
        /// Returns true if <paramref name="cell"/> lies on one of the 3 closed perimeter walls (back, left, right,
        /// including the 2 flank corner pillars on the exit side). Only the interior bay and the open exit mouth
        /// facing <paramref name="rot"/> return false (passable).
        /// </summary>
        public static bool IsBlockedWallCellForRect(CellRect rect, Rot4 rot, IntVec3 cell)
        {
            if (!rect.Contains(cell))
            {
                return false;
            }
            bool onNorth = cell.z == rect.maxZ;
            bool onSouth = cell.z == rect.minZ;
            bool onEast = cell.x == rect.maxX;
            bool onWest = cell.x == rect.minX;

            if (rot == Rot4.North)
            {
                return onSouth || onEast || onWest;
            }
            if (rot == Rot4.South)
            {
                return onNorth || onEast || onWest;
            }
            if (rot == Rot4.East)
            {
                return onWest || onNorth || onSouth;
            }
            // Rot4.West
            return onEast || onNorth || onSouth;
        }

        public static bool IsExitMouthCellForRect(CellRect rect, Rot4 rot, IntVec3 cell)
        {
            if (!rect.Contains(cell) || IsBlockedWallCellForRect(rect, rot, cell))
            {
                return false;
            }
            if (rot == Rot4.North) return cell.z == rect.maxZ;
            if (rot == Rot4.South) return cell.z == rect.minZ;
            if (rot == Rot4.East) return cell.x == rect.maxX;
            return cell.x == rect.minX;
        }

        public bool IsBlockedWallCell(IntVec3 cell)
        {
            return IsBlockedWallCellForRect(this.OccupiedRect(), Rotation, cell);
        }

        public static bool IsBlockedWallCellAt(Map map, IntVec3 cell)
        {
            if (map == null || WallCacheByMapId.IsEmpty || !cell.InBounds(map))
            {
                return false;
            }
            if (!WallCacheByMapId.TryGetValue(map.uniqueID, out FactoryWallMapCache cache))
            {
                return false;
            }
            HashSet<int> set = cache.BlockedCellSet;
            return set.Count > 0 && set.Contains(map.cellIndices.CellToIndex(cell));
        }

        /// <summary>
        /// Worker-thread-safe injector called from PathGridDoorsBlockedJob.Execute to hard-block
        /// the 3 closed perimeter walls of every Building_GiantVehicleFactory on the map.
        /// </summary>
        public static void ApplyBlockedWallCostsToProviderGrid(Map map, NativeArray<ushort> providerCost)
        {
            if (map == null || WallCacheByMapId.IsEmpty || !providerCost.IsCreated)
            {
                return;
            }
            if (!WallCacheByMapId.TryGetValue(map.uniqueID, out FactoryWallMapCache cache))
            {
                return;
            }
            int[] indices = cache.BlockedCellIndices;
            int len = providerCost.Length;
            for (int i = 0; i < indices.Length; i++)
            {
                int idx = indices[i];
                if ((uint)idx < (uint)len)
                {
                    providerCost[idx] = (ushort)GiantDestructionUtility.ImpassablePathCost;
                }
            }
        }

        private static void RebuildWallCacheForMap(Map map, Building_GiantVehicleFactory add, Building_GiantVehicleFactory remove)
        {
            if (map == null)
            {
                return;
            }
            FactoryWallMapCache cache = WallCacheByMapId.GetOrAdd(map.uniqueID, _ => new FactoryWallMapCache());
            lock (cache.SyncRoot)
            {
                if (remove != null)
                {
                    cache.Factories.Remove(remove);
                }
                if (add != null && !cache.Factories.Contains(add))
                {
                    cache.Factories.Add(add);
                }

                for (int i = cache.Factories.Count - 1; i >= 0; i--)
                {
                    Building_GiantVehicleFactory f = cache.Factories[i];
                    if (f == null || f.Destroyed || !f.Spawned || f.Map != map)
                    {
                        cache.Factories.RemoveAt(i);
                    }
                }

                if (cache.Factories.Count == 0)
                {
                    cache.BlockedCellIndices = Array.Empty<int>();
                    cache.BlockedCellSet = new HashSet<int>();
                    WallCacheByMapId.TryRemove(map.uniqueID, out _);
                }
                else
                {
                    var newSet = new HashSet<int>();
                    CellIndices ci = map.cellIndices;
                    for (int i = 0; i < cache.Factories.Count; i++)
                    {
                        Building_GiantVehicleFactory f = cache.Factories[i];
                        CellRect rect = f.OccupiedRect();
                        Rot4 rot = f.Rotation;
                        foreach (IntVec3 c in rect)
                        {
                            if (c.InBounds(map) && IsBlockedWallCellForRect(rect, rot, c))
                            {
                                newSet.Add(ci.CellToIndex(c));
                            }
                        }
                    }
                    var newArr = new int[newSet.Count];
                    newSet.CopyTo(newArr);
                    cache.BlockedCellSet = newSet;
                    cache.BlockedCellIndices = newArr;
                }
            }
            GiantFootprintMapComponent.MarkActiveMapsPathGridsDirty();
        }

        public override void SpawnSetup(Map map, bool respawningAfterLoad)
        {
            base.SpawnSetup(map, respawningAfterLoad);
            RebuildWallCacheForMap(map, add: this, remove: null);
        }

        public override void DeSpawn(DestroyMode mode = DestroyMode.Vanish)
        {
            Map prevMap = Map;
            base.DeSpawn(mode);
            if (prevMap != null)
            {
                RebuildWallCacheForMap(prevMap, add: null, remove: this);
            }
        }

        public override void DrawExtraSelectionOverlays()
        {
            base.DrawExtraSelectionOverlays();
            if (!Spawned || Map == null)
            {
                return;
            }
            PlaceWorker_VehicleFactoryExit.DrawDirectionalOverlay(this.OccupiedRect(), Rotation);
        }

        public bool RepairBayEnabled
        {
            get => repairBayEnabled;
            set => repairBayEnabled = value;
        }

        public bool IsPoweredOn
        {
            get
            {
                CompPowerTrader power = GetComp<CompPowerTrader>();
                return power == null || power.PowerOn;
            }
        }

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Values.Look(ref repairBayEnabled, "repairBayEnabled", true);
            Scribe_References.Look(ref activeRepairVehicle, "activeRepairVehicle");
            Scribe_Values.Look(ref activeRepairPartIndex, "activeRepairPartIndex", -1);
            Scribe_Values.Look(ref repairWorkDone, "repairWorkDone", 0f);
            Scribe_Values.Look(ref repairWorkRequired, "repairWorkRequired", 0f);
        }

        public UnfinishedGiantVehicle FindActiveUnfinishedVehicle(out Bill_ProductionWithUft owningBill)
        {
            owningBill = null;
            if (!Spawned || Map == null)
            {
                return null;
            }

            if (BillStack != null)
            {
                List<Bill> bills = BillStack.Bills;
                for (int i = 0; i < bills.Count; i++)
                {
                    if (bills[i] is Bill_ProductionWithUft uftBill
                        && uftBill.BoundUft is UnfinishedGiantVehicle boundUft
                        && !boundUft.Destroyed
                        && boundUft.Recipe?.GetModExtension<GiantVehicleProductionExtension>()?.vehiclePawnKind != null)
                    {
                        owningBill = uftBill;
                        return boundUft;
                    }
                }
            }

            CellRect rect = this.OccupiedRect().ExpandedBy(1);
            foreach (IntVec3 cell in rect)
            {
                if (!cell.InBounds(Map))
                {
                    continue;
                }
                List<Thing> things = cell.GetThingList(Map);
                for (int i = 0; i < things.Count; i++)
                {
                    if (things[i] is UnfinishedGiantVehicle uft
                        && !uft.Destroyed
                        && uft.Recipe?.GetModExtension<GiantVehicleProductionExtension>()?.vehiclePawnKind != null)
                    {
                        return uft;
                    }
                }
            }

            return null;
        }

        public bool HasActiveBuildProject => FindActiveUnfinishedVehicle(out _) != null;

        public Pawn FindDockedVehicleNeedingRepair()
        {
            if (!Spawned || Map == null || !repairBayEnabled || HasActiveBuildProject)
            {
                return null;
            }

            CompGiantVehicleFactory fComp = FactoryComp;
            if (fComp != null && !fComp.Props.allowDockingRepair)
            {
                return null;
            }

            if (IsValidRepairCandidate(activeRepairVehicle))
            {
                return activeRepairVehicle;
            }

            int margin = fComp != null ? Mathf.Clamp(fComp.Props.dockSearchMarginCells, 0, 3) : 1;
            CellRect rect = this.OccupiedRect().ExpandedBy(margin);
            IReadOnlyList<Pawn> pawns = Map.mapPawns.SpawnedPawnsInFaction(Faction);
            if (pawns == null)
            {
                return null;
            }

            Pawn best = null;
            float bestDistSq = float.MaxValue;
            Vector3 center = this.TrueCenter();
            for (int i = 0; i < pawns.Count; i++)
            {
                Pawn p = pawns[i];
                if (!IsValidRepairCandidate(p, rect))
                {
                    continue;
                }
                float dSq = (p.DrawPos - center).sqrMagnitude;
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    best = p;
                }
            }
            return best;
        }

        public bool IsValidRepairCandidate(Pawn pawn)
        {
            int margin = FactoryComp != null ? Mathf.Clamp(FactoryComp.Props.dockSearchMarginCells, 0, 3) : 1;
            return IsValidRepairCandidate(pawn, this.OccupiedRect().ExpandedBy(margin));
        }

        private bool IsValidRepairCandidate(Pawn pawn, CellRect dockRect)
        {
            if (pawn == null || !pawn.Spawned || pawn.Dead || pawn.Map != Map || pawn.Faction != Faction)
            {
                return false;
            }
            if (!GiantVehicleBehaviorGuard.IsVehiclePawn(pawn, out CompGiantRig rig, out _))
            {
                return false;
            }
            if (rig == null || rig.RigDef == null || rig.IsCurrentlyAirborne)
            {
                return false;
            }
            if (!dockRect.Contains(pawn.Position))
            {
                return false;
            }
            if (pawn.pather != null && pawn.pather.MovingNow)
            {
                return false;
            }
            return TryFindNextRepairTargetPart(pawn, out _, out _, out _);
        }

        /// <summary>
        /// Finds the highest-priority single damaged or missing BodyPartRecord in parent-first topological order
        /// so parent parts (e.g., Turret) are always restored before child parts (e.g., Cannon Barrel).
        /// </summary>
        public static bool TryFindNextRepairTargetPart(
            Pawn vehicle,
            out BodyPartRecord targetPart,
            out bool isMissingPart,
            out float missingHp)
        {
            targetPart = null;
            isMissingPart = false;
            missingHp = 0f;

            if (vehicle?.health?.hediffSet == null || vehicle.RaceProps?.body == null)
            {
                return false;
            }

            HediffSet hediffSet = vehicle.health.hediffSet;
            List<BodyPartRecord> allParts = vehicle.RaceProps.body.AllParts;
            if (allParts == null || allParts.Count == 0)
            {
                return false;
            }

            // Pass 1: Missing parts (parent-first order in BodyDef.AllParts)
            for (int i = 0; i < allParts.Count; i++)
            {
                BodyPartRecord part = allParts[i];
                if (part == null || !hediffSet.PartIsMissing(part))
                {
                    continue;
                }
                if (part.parent != null && hediffSet.PartIsMissing(part.parent))
                {
                    continue;
                }
                targetPart = part;
                isMissingPart = true;
                missingHp = Mathf.Max(5f, part.def.GetMaxHealth(vehicle));
                return true;
            }

            // Pass 2: Damaged (injured) intact parts in parent-first order
            for (int i = 0; i < allParts.Count; i++)
            {
                BodyPartRecord part = allParts[i];
                if (part == null || hediffSet.PartIsMissing(part))
                {
                    continue;
                }
                float maxHp = part.def.GetMaxHealth(vehicle);
                float curHp = hediffSet.GetPartHealth(part);
                float deficit = maxHp - curHp;
                if (deficit > 0.05f && HasRepairableInjuryOnPart(hediffSet, part))
                {
                    targetPart = part;
                    isMissingPart = false;
                    missingHp = Mathf.Max(1f, deficit);
                    return true;
                }
            }

            return false;
        }

        private static bool HasRepairableInjuryOnPart(HediffSet hediffSet, BodyPartRecord part)
        {
            List<Hediff> hediffs = hediffSet.hediffs;
            for (int i = 0; i < hediffs.Count; i++)
            {
                if (hediffs[i] is Hediff_Injury inj && inj.Part == part && inj.Severity > 0.001f)
                {
                    return true;
                }
            }
            return false;
        }

        public static int CountDamagedOrMissingParts(Pawn vehicle)
        {
            if (vehicle?.health?.hediffSet == null || vehicle.RaceProps?.body == null)
            {
                return 0;
            }
            HediffSet hediffSet = vehicle.health.hediffSet;
            List<BodyPartRecord> allParts = vehicle.RaceProps.body.AllParts;
            int count = 0;
            for (int i = 0; i < allParts.Count; i++)
            {
                BodyPartRecord part = allParts[i];
                if (part == null)
                {
                    continue;
                }
                if (hediffSet.PartIsMissing(part))
                {
                    count++;
                }
                else if (HasRepairableInjuryOnPart(hediffSet, part))
                {
                    count++;
                }
            }
            return count;
        }

        public BodyPartRecord ResolveActiveRepairPart()
        {
            if (activeRepairVehicle == null || activeRepairPartIndex < 0)
            {
                return null;
            }
            List<BodyPartRecord> allParts = activeRepairVehicle.RaceProps?.body?.AllParts;
            if (allParts == null || activeRepairPartIndex >= allParts.Count)
            {
                return null;
            }
            return allParts[activeRepairPartIndex];
        }

        public float ActiveRepairProgress01 =>
            repairWorkRequired > 1e-4f ? Mathf.Clamp01(repairWorkDone / repairWorkRequired) : 0f;

        public void ResetRepairState()
        {
            activeRepairVehicle = null;
            activeRepairPartIndex = -1;
            repairWorkDone = 0f;
            repairWorkRequired = 0f;
        }

        public int ComputeSteelCostForPart(float missingHp)
        {
            float perHp = FactoryComp != null ? FactoryComp.Props.repairSteelPerHp : 0.025f;
            if (perHp <= 0f)
            {
                return 0;
            }
            return Mathf.Max(1, Mathf.CeilToInt(missingHp * perHp));
        }

        public bool EnsureRepairTargetLocked(Pawn vehicle, out BodyPartRecord part, out bool isMissing, out float missingHp)
        {
            part = null;
            isMissing = false;
            missingHp = 0f;

            if (!IsValidRepairCandidate(vehicle))
            {
                ResetRepairState();
                return false;
            }

            if (activeRepairVehicle == vehicle)
            {
                BodyPartRecord locked = ResolveActiveRepairPart();
                if (locked != null)
                {
                    HediffSet hs = vehicle.health.hediffSet;
                    bool lockedMissing = hs.PartIsMissing(locked);
                    bool parentMissing = locked.parent != null && hs.PartIsMissing(locked.parent);
                    if (lockedMissing && !parentMissing)
                    {
                        part = locked;
                        isMissing = true;
                        missingHp = Mathf.Max(5f, locked.def.GetMaxHealth(vehicle));
                        if (repairWorkRequired <= 1e-4f)
                        {
                            float workPerHp = FactoryComp != null ? Mathf.Max(0.5f, FactoryComp.Props.repairWorkPerHp) : 6.0f;
                            repairWorkRequired = missingHp * workPerHp;
                        }
                        return true;
                    }
                    if (!lockedMissing && HasRepairableInjuryOnPart(hs, locked))
                    {
                        part = locked;
                        isMissing = false;
                        missingHp = Mathf.Max(1f, locked.def.GetMaxHealth(vehicle) - hs.GetPartHealth(locked));
                        if (repairWorkRequired <= 1e-4f)
                        {
                            float workPerHp = FactoryComp != null ? Mathf.Max(0.5f, FactoryComp.Props.repairWorkPerHp) : 6.0f;
                            repairWorkRequired = missingHp * workPerHp;
                        }
                        return true;
                    }
                }
            }

            if (!TryFindNextRepairTargetPart(vehicle, out part, out isMissing, out missingHp))
            {
                ResetRepairState();
                return false;
            }

            activeRepairVehicle = vehicle;
            activeRepairPartIndex = vehicle.RaceProps.body.AllParts.IndexOf(part);
            repairWorkDone = 0f;
            float rate = FactoryComp != null ? Mathf.Max(0.5f, FactoryComp.Props.repairWorkPerHp) : 6.0f;
            repairWorkRequired = Mathf.Max(30f, missingHp * rate);
            return true;
        }

        /// <summary>
        /// Advances single-part repair by workAmount (scaled by worker speed). Returns true when the current part finishes.
        /// </summary>
        public bool ApplyRepairWorkTick(Pawn worker, Pawn vehicle, float workAmount)
        {
            if (!EnsureRepairTargetLocked(vehicle, out BodyPartRecord part, out bool isMissing, out _))
            {
                return true;
            }

            int nowTick = Find.TickManager?.TicksGame ?? 0;
            lastRepairWorkTick = nowTick;

            float prevDone = repairWorkDone;
            repairWorkDone = Mathf.Min(repairWorkRequired, repairWorkDone + Mathf.Max(0.1f, workAmount));

            if (!isMissing)
            {
                // Heal intact injured part smoothly proportional to work progress
                float workPerHp = FactoryComp != null ? Mathf.Max(0.5f, FactoryComp.Props.repairWorkPerHp) : 6.0f;
                float healBudget = (repairWorkDone - prevDone) / workPerHp;
                HealInjuriesOnPart(vehicle, part, healBudget);
            }

            if (nowTick - lastSparkTick >= 26)
            {
                lastSparkTick = nowTick;
                SpawnRepairWeldSpark(vehicle, part);
            }

            if (repairWorkDone >= repairWorkRequired - 1e-3f)
            {
                if (isMissing)
                {
                    vehicle.health.RestorePart(part);
                }
                else
                {
                    HealInjuriesOnPart(vehicle, part, 99999f);
                }

                GiantVfxSystem.SpawnSoftGlowBurst(
                    Map,
                    ResolvePartWorldPos(vehicle, part),
                    1.15f,
                    RepairHoloColor,
                    0.35f);
                SoundDefOf.Designate_Claim?.PlayOneShot(new TargetInfo(Position, Map));

                ResetRepairState();
                return true;
            }

            return false;
        }

        private static void HealInjuriesOnPart(Pawn vehicle, BodyPartRecord part, float healBudget)
        {
            if (vehicle?.health?.hediffSet == null || part == null || healBudget <= 0f)
            {
                return;
            }
            List<Hediff> hediffs = vehicle.health.hediffSet.hediffs;
            for (int i = hediffs.Count - 1; i >= 0 && healBudget > 0.0001f; i--)
            {
                if (hediffs[i] is Hediff_Injury inj && inj.Part == part && inj.Severity > 0f)
                {
                    float delta = Mathf.Min(inj.Severity, healBudget);
                    inj.Heal(delta);
                    healBudget -= delta;
                }
            }
        }

        protected override void Tick()
        {
            base.Tick();
            if (!Spawned || Map == null)
            {
                return;
            }

            int nowTick = Find.TickManager?.TicksGame ?? 0;

            // Detect active build work by observing UnfinishedGiantVehicle.workLeft decrements
            UnfinishedGiantVehicle uft = FindActiveUnfinishedVehicle(out _);
            if (uft != null)
            {
                if (activeRepairVehicle != null)
                {
                    ResetRepairState();
                }

                if (lastObservedUftId != uft.thingIDNumber)
                {
                    lastObservedUftId = uft.thingIDNumber;
                    lastObservedUftWorkLeft = uft.workLeft;
                }
                else if (uft.workLeft < lastObservedUftWorkLeft - 1e-4f)
                {
                    lastObservedUftWorkLeft = uft.workLeft;
                    lastBuildWorkTick = nowTick;

                    if (nowTick - lastSparkTick >= 26)
                    {
                        lastSparkTick = nowTick;
                        SpawnBuildWeldSpark(uft);
                    }
                }
            }
            else
            {
                lastObservedUftId = -1;
                lastObservedUftWorkLeft = -1f;

                if (activeRepairVehicle != null && !IsValidRepairCandidate(activeRepairVehicle))
                {
                    ResetRepairState();
                }
            }
        }

        private void SpawnBuildWeldSpark(UnfinishedGiantVehicle uft)
        {
            GiantVehicleProductionExtension ext = uft?.Recipe?.GetModExtension<GiantVehicleProductionExtension>();
            ThingDef raceDef = ext?.vehiclePawnKind?.race;
            GiantRigDef rigDef = raceDef?.GetCompProperties<CompProperties_GiantRig>()?.rigDef;
            if (raceDef == null || rigDef == null)
            {
                return;
            }

            EnsurePreviewPosesCached(rigDef, ext.previewScale);
            GiantVehicleAssemblySchedule schedule = GiantVehicleAssemblySchedule.GetOrBuild(raceDef, rigDef);
            float totalWork = Mathf.Max(1f, uft.Recipe.WorkAmountTotal(uft));
            float globalProg = Mathf.Clamp01(1f - (uft.workLeft / totalWork));
            int activeSlot = schedule.ResolveActiveSlot(globalProg, out _);
            if (activeSlot < 0 || activeSlot >= schedule.slots.Length)
            {
                return;
            }

            int boneIdx = schedule.slots[activeSlot].boneIndex;
            Vector3? customPos = CustomPreviewBoneWorldPosResolver?.Invoke(this, rigDef, boneIdx, ext.previewScale);
            Vector3 pos;
            if (customPos.HasValue)
            {
                pos = customPos.Value;
            }
            else
            {
                if ((uint)boneIdx >= (uint)cachedPreviewPoses.Length)
                {
                    return;
                }
                Vector2 xz = cachedPreviewPoses[boneIdx].quadCenterWorldXZ;
                pos = new Vector3(xz.x, AltitudeLayer.Pawn.AltitudeFor() + 0.1f, xz.y);
            }
            GiantVfxSystem.SpawnImpactSparkFan(Map, pos, Rand.Range(0f, 360f), 0.72f, 18, BuildWorkingHoloColor, deflected: false);
        }

        private void SpawnRepairWeldSpark(Pawn vehicle, BodyPartRecord part)
        {
            Vector3 pos = ResolvePartWorldPos(vehicle, part);
            GiantVfxSystem.SpawnImpactSparkFan(Map, pos, Rand.Range(0f, 360f), 0.72f, 18, RepairHoloColor, deflected: false);
        }

        private Vector3 ResolvePartWorldPos(Pawn vehicle, BodyPartRecord part)
        {
            if (vehicle != null && GiantFastLookup.TryGetRig(vehicle) is CompGiantRig rig && rig.RigDef != null)
            {
                BoneNodeDef[] nodes = rig.RigDef.SortedNodes;
                if (nodes != null && nodes.Length > 0)
                {
                    EnsureRepairScratchCapacity(nodes.Length);
                    if (rig.SolveLiveWorldPoses(repairPoseScratch.AsSpan(0, nodes.Length)))
                    {
                        for (int i = 0; i < nodes.Length; i++)
                        {
                            BodyPartRecord linked = GiantRigDef.ResolveLinkedBodyPartRecord(
                                vehicle.RaceProps?.body,
                                nodes[i].linkedBodyPart,
                                nodes[i].linkedBodyPartCustomLabel,
                                nodes[i].linkedBodyPartIndex);
                            if (linked == part)
                            {
                                Vector2 xz = repairPoseScratch[i].quadCenterWorldXZ;
                                return new Vector3(xz.x, AltitudeLayer.Pawn.AltitudeFor() + 0.1f, xz.y);
                            }
                        }
                    }
                }
            }
            return vehicle != null ? vehicle.DrawPos : this.TrueCenter();
        }

        private void EnsureRepairScratchCapacity(int nodeCount)
        {
            if (repairPoseScratch.Length < nodeCount)
            {
                repairPoseScratch = new BoneWorldPose[nodeCount];
                repairLocalScratch = new BoneLocalPose[nodeCount];
                repairMissingScratch = new bool[nodeCount];
            }
        }

        private void EnsurePreviewPosesCached(GiantRigDef rigDef, float previewScale)
        {
            rigDef.EnsureTopologyBuilt();
            BoneNodeDef[] nodes = rigDef.SortedNodes;
            int count = nodes?.Length ?? 0;

            if (cachedPreviewRig == rigDef
                && cachedPreviewPos == Position
                && cachedPreviewRot == Rotation
                && Mathf.Abs(cachedPreviewScale - previewScale) < 1e-4f
                && cachedPreviewPoses.Length == count)
            {
                return;
            }

            cachedPreviewRig = rigDef;
            cachedPreviewPos = Position;
            cachedPreviewRot = Rotation;
            cachedPreviewScale = previewScale;
            if (cachedPreviewPoses.Length != count)
            {
                cachedPreviewPoses = new BoneWorldPose[count];
                cachedDrawOrder = new int[count];
            }

            Vector3 center = this.TrueCenter();
            Vector2 rootXZ = new Vector2(center.x, center.z);
            float headingDeg = Rotation.AsAngle;

            var localPoses = new BoneLocalPose[count];
            for (int i = 0; i < count; i++)
            {
                localPoses[i] = BoneLocalPose.Identity;
            }
            var missingMask = new bool[count];

            SkeletalKinematics.SolveWorldPoses(
                rigDef,
                rootXZ,
                headingDeg,
                localPoses,
                missingMask,
                cachedPreviewPoses,
                Mathf.Max(0.1f, previewScale));

            for (int i = 0; i < count; i++)
            {
                cachedDrawOrder[i] = i;
            }
            Array.Sort(cachedDrawOrder, (a, b) =>
            {
                int cmp = cachedPreviewPoses[a].layerOffset.CompareTo(cachedPreviewPoses[b].layerOffset);
                return cmp != 0 ? cmp : a.CompareTo(b);
            });
        }

        public override void DynamicDrawPhaseAt(DrawPhase phase, Vector3 drawLoc, bool flip = false)
        {
            base.DynamicDrawPhaseAt(phase, drawLoc, flip);
            if (phase != DrawPhase.Draw || !Spawned || Map == null)
            {
                return;
            }

            UnfinishedGiantVehicle uft = FindActiveUnfinishedVehicle(out _);
            if (uft != null)
            {
                DrawBuildPreview(uft);
                return;
            }

            if (activeRepairVehicle != null && IsValidRepairCandidate(activeRepairVehicle))
            {
                DrawDockedRepairOverlay(activeRepairVehicle);
            }
        }

        private void DrawBuildPreview(UnfinishedGiantVehicle uft)
        {
            GiantVehicleProductionExtension ext = uft.Recipe?.GetModExtension<GiantVehicleProductionExtension>();
            ThingDef raceDef = ext?.vehiclePawnKind?.race;
            GiantRigDef rigDef = raceDef?.GetCompProperties<CompProperties_GiantRig>()?.rigDef;
            if (raceDef == null || rigDef == null)
            {
                return;
            }

            EnsurePreviewPosesCached(rigDef, ext.previewScale);
            GiantVehicleAssemblySchedule schedule = GiantVehicleAssemblySchedule.GetOrBuild(raceDef, rigDef);
            if (schedule == null || schedule.slots.Length == 0)
            {
                return;
            }

            float totalWork = Mathf.Max(1f, uft.Recipe.WorkAmountTotal(uft));
            float globalProg = Mathf.Clamp01(1f - (uft.workLeft / totalWork));
            int activeSlot = schedule.ResolveActiveSlot(globalProg, out float localProg);

            int nowTick = Find.TickManager?.TicksGame ?? 0;
            bool isWorking = IsPoweredOn && (nowTick - lastBuildWorkTick <= 45);
            Color holoCol = isWorking ? BuildWorkingHoloColor : BuildIdleHoloColor;

            if (CustomBuildPreviewDrawer != null
                && CustomBuildPreviewDrawer(this, uft, rigDef, schedule, activeSlot, localProg, holoCol, isWorking))
            {
                return;
            }

            BoneNodeDef[] nodes = rigDef.SortedNodes;
            float baseAltY = AltitudeLayer.Pawn.AltitudeFor() + 0.02f;
            Shader holoShader = GCF_VehicleFactoryDefOf.GCF_VehicleHologram?.Shader
                ?? DefDatabase<ShaderTypeDef>.GetNamedSilentFail("GCF_VehicleHologram")?.Shader
                ?? ShaderDatabase.TransparentPostLight;

            for (int d = 0; d < cachedDrawOrder.Length; d++)
            {
                int boneIdx = cachedDrawOrder[d];
                int slotIdx = (uint)boneIdx < (uint)schedule.boneToSlotIndex.Length
                    ? schedule.boneToSlotIndex[boneIdx]
                    : -1;
                if (slotIdx < 0)
                {
                    continue;
                }

                // Strictly empty for parts not yet started
                if (slotIdx > activeSlot)
                {
                    continue;
                }

                BoneNodeDef node = nodes[boneIdx];
                ref readonly BoneWorldPose pose = ref cachedPreviewPoses[boneIdx];
                if (!pose.visible)
                {
                    continue;
                }

                string texPath = node.GetTexPath(pose.activeSector);
                if (string.IsNullOrEmpty(texPath))
                {
                    continue;
                }

                float altY = baseAltY + pose.layerOffset * 0.004f + d * 0.0001f;
                Matrix4x4 matrix = pose.BuildRenderMatrix(altY);

                if (slotIdx < activeSlot)
                {
                    // Completed part: solid physical sprite
                    Shader solidShader = node.shaderTypeDef?.Shader ?? ShaderDatabase.Cutout;
                    Material solidMat = GiantMaterialCache.Resolve(texPath, Color.white, solidShader);
                    if (solidMat != null)
                    {
                        Graphics.DrawMesh(MeshPool.plane10, matrix, solidMat, 0);
                    }
                }
                else
                {
                    // Active single part: hologram-to-solid laser transition shader
                    Material holoMat = GiantMaterialCache.Resolve(texPath, Color.white, holoShader);
                    if (holoMat != null)
                    {
                        DrawHologramMesh(holoMat, matrix, holoCol, localProg, mode: 0f, isWorking);
                    }
                }
            }
        }

        private void DrawDockedRepairOverlay(Pawn vehicle)
        {
            BodyPartRecord targetPart = ResolveActiveRepairPart();
            if (targetPart == null || !(GiantFastLookup.TryGetRig(vehicle) is CompGiantRig rig) || rig.RigDef == null)
            {
                return;
            }

            GiantRigDef rigDef = rig.RigDef;
            rigDef.EnsureTopologyBuilt();
            BoneNodeDef[] nodes = rigDef.SortedNodes;
            if (nodes == null || nodes.Length == 0)
            {
                return;
            }

            EnsureRepairScratchCapacity(nodes.Length);
            bool isMissing = vehicle.health.hediffSet.PartIsMissing(targetPart);
            int nowTick = Find.TickManager?.TicksGame ?? 0;
            bool isWorking = IsPoweredOn && (nowTick - lastRepairWorkTick <= 45);
            Color holoCol = isWorking ? RepairHoloColor : RepairIdleHoloColor;
            float prog = ActiveRepairProgress01;

            if (CustomRepairOverlayDrawer != null
                && CustomRepairOverlayDrawer(this, vehicle, targetPart, isMissing, prog, holoCol, isWorking))
            {
                return;
            }

            // Evaluate poses with the currently repaired missing part temporarily unmasked so we get exact bone transforms
            Vector3 drawPos = vehicle.DrawPos;
            Vector2 rootXZ = new Vector2(drawPos.x, drawPos.z);
            for (int i = 0; i < nodes.Length; i++)
            {
                repairLocalScratch[i] = BoneLocalPose.Identity;
                BodyPartRecord linked = GiantRigDef.ResolveLinkedBodyPartRecord(
                    vehicle.RaceProps?.body,
                    nodes[i].linkedBodyPart,
                    nodes[i].linkedBodyPartCustomLabel,
                    nodes[i].linkedBodyPartIndex);
                bool partMissing = linked != null && vehicle.health.hediffSet.PartIsMissing(linked);
                repairMissingScratch[i] = partMissing && linked != targetPart;
            }

            SkeletalKinematics.SolveWorldPoses(
                rigDef,
                rootXZ,
                rig.CurrentHeadingDeg,
                repairLocalScratch.AsSpan(0, nodes.Length),
                repairMissingScratch.AsSpan(0, nodes.Length),
                repairPoseScratch.AsSpan(0, nodes.Length),
                1f);

            Shader holoShader = GCF_VehicleFactoryDefOf.GCF_VehicleHologram?.Shader
                ?? DefDatabase<ShaderTypeDef>.GetNamedSilentFail("GCF_VehicleHologram")?.Shader
                ?? ShaderDatabase.TransparentPostLight;

            float baseAltY = AltitudeLayer.Pawn.AltitudeFor() + 0.045f;

            for (int i = 0; i < nodes.Length; i++)
            {
                BoneNodeDef node = nodes[i];
                BodyPartRecord linked = GiantRigDef.ResolveLinkedBodyPartRecord(
                    vehicle.RaceProps?.body,
                    node.linkedBodyPart,
                    node.linkedBodyPartCustomLabel,
                    node.linkedBodyPartIndex);
                if (linked != targetPart)
                {
                    continue;
                }

                ref readonly BoneWorldPose pose = ref repairPoseScratch[i];
                if (!pose.visible)
                {
                    continue;
                }

                string texPath = node.GetTexPath(pose.activeSector);
                if (string.IsNullOrEmpty(texPath))
                {
                    continue;
                }

                Material holoMat = GiantMaterialCache.Resolve(texPath, Color.white, holoShader);
                if (holoMat == null)
                {
                    continue;
                }

                float altY = baseAltY + pose.layerOffset * 0.004f + i * 0.0001f;
                Matrix4x4 matrix = pose.BuildRenderMatrix(altY);
                DrawHologramMesh(holoMat, matrix, holoCol, prog, mode: isMissing ? 0f : 1f, isWorking);
            }
        }

        public static void DrawHologramMesh(
            Material holoMat,
            Matrix4x4 matrix,
            Color holoColor,
            float localProgress,
            float mode,
            bool isWorking,
            Vector4? tileRect = null,
            Mesh customMesh = null)
        {
            sharedHoloBlock ??= new MaterialPropertyBlock();
            sharedHoloBlock.Clear();
            sharedHoloBlock.SetColor(PropColorId, holoColor);
            sharedHoloBlock.SetVector(
                PropHoloParamsId,
                new Vector4(Mathf.Clamp01(localProgress), Time.realtimeSinceStartup, mode, isWorking ? 1f : 0f));

            Texture mainTex = holoMat.mainTexture;
            float texW = mainTex != null && mainTex.width > 0 ? mainTex.width : 512f;
            float texH = mainTex != null && mainTex.height > 0 ? mainTex.height : 512f;
            sharedHoloBlock.SetVector(PropTexelSizeId, new Vector4(1f / texW, 1f / texH, texW, texH));
            sharedHoloBlock.SetVector(PropTileRectId, tileRect ?? new Vector4(0f, 0f, 1f, 1f));

            Graphics.DrawMesh(customMesh ?? MeshPool.plane10, matrix, holoMat, 0, null, 0, sharedHoloBlock);
        }

        public override IEnumerable<Gizmo> GetGizmos()
        {
            foreach (Gizmo g in base.GetGizmos())
            {
                yield return g;
            }

            if (Faction == Faction.OfPlayer)
            {
                yield return new Command_Toggle
                {
                    defaultLabel = "GCF_Factory_ToggleRepairLabel".Translate(),
                    defaultDesc = "GCF_Factory_ToggleRepairDesc".Translate(),
                    icon = GiantCockpitGizmoAssets.AutonomousIcon,
                    isActive = () => repairBayEnabled,
                    toggleAction = () =>
                    {
                        repairBayEnabled = !repairBayEnabled;
                        if (!repairBayEnabled)
                        {
                            ResetRepairState();
                        }
                    }
                };
            }
        }

        public override string GetInspectString()
        {
            var sb = new StringBuilder(base.GetInspectString());

            UnfinishedGiantVehicle uft = FindActiveUnfinishedVehicle(out _);
            if (uft != null)
            {
                GiantVehicleProductionExtension ext = uft.Recipe?.GetModExtension<GiantVehicleProductionExtension>();
                ThingDef raceDef = ext?.vehiclePawnKind?.race;
                GiantRigDef rigDef = raceDef?.GetCompProperties<CompProperties_GiantRig>()?.rigDef;
                float totalWork = Mathf.Max(1f, uft.Recipe.WorkAmountTotal(uft));
                float globalProg = Mathf.Clamp01(1f - (uft.workLeft / totalWork));

                if (sb.Length > 0) sb.AppendLine();
                sb.Append("GCF_Factory_InspectBuilding".Translate(
                    ext?.vehiclePawnKind?.LabelCap ?? uft.Recipe.LabelCap,
                    Mathf.RoundToInt(globalProg * 100f)));

                if (raceDef != null && rigDef != null)
                {
                    GiantVehicleAssemblySchedule schedule = GiantVehicleAssemblySchedule.GetOrBuild(raceDef, rigDef);
                    int activeSlot = schedule.ResolveActiveSlot(globalProg, out float localProg);
                    if (activeSlot >= 0 && activeSlot < schedule.slots.Length)
                    {
                        GiantVehiclePartSlot slot = schedule.slots[activeSlot];
                        sb.AppendLine();
                        sb.Append("GCF_Factory_InspectActivePart".Translate(
                            slot.displayLabel,
                            activeSlot + 1,
                            schedule.slots.Length,
                            Mathf.RoundToInt(localProg * 100f)));
                    }
                }
                return sb.ToString();
            }

            Pawn docked = FindDockedVehicleNeedingRepair();
            if (docked != null)
            {
                if (sb.Length > 0) sb.AppendLine();
                int remainingParts = CountDamagedOrMissingParts(docked);
                BodyPartRecord activePart = activeRepairVehicle == docked ? ResolveActiveRepairPart() : null;
                if (activePart != null)
                {
                    sb.Append("GCF_Factory_InspectRepairing".Translate(
                        docked.LabelShortCap,
                        activePart.LabelCap,
                        Mathf.RoundToInt(ActiveRepairProgress01 * 100f),
                        remainingParts));
                }
                else
                {
                    sb.Append("GCF_Factory_InspectRepairReady".Translate(
                        docked.LabelShortCap,
                        remainingParts));
                }
            }

            return sb.ToString();
        }
    }

    public class WorkGiver_RepairGiantVehicleAtFactory : WorkGiver_Scanner
    {
        public override ThingRequest PotentialWorkThingRequest => ThingRequest.ForGroup(ThingRequestGroup.BuildingArtificial);

        public override PathEndMode PathEndMode => PathEndMode.InteractionCell;

        public override IEnumerable<Thing> PotentialWorkThingsGlobal(Pawn pawn)
        {
            if (pawn?.Map == null)
            {
                yield break;
            }
            List<Building> buildings = pawn.Map.listerBuildings.allBuildingsColonist;
            for (int i = 0; i < buildings.Count; i++)
            {
                if (buildings[i] is Building_GiantVehicleFactory)
                {
                    yield return buildings[i];
                }
            }
        }

        public override bool HasJobOnThing(Pawn pawn, Thing t, bool forced = false)
        {
            if (!(t is Building_GiantVehicleFactory factory) || !factory.Spawned || factory.IsForbidden(pawn))
            {
                return false;
            }
            if (!factory.RepairBayEnabled || !factory.IsPoweredOn || factory.HasActiveBuildProject)
            {
                return false;
            }
            Pawn docked = factory.FindDockedVehicleNeedingRepair();
            if (docked == null)
            {
                return false;
            }
            if (!pawn.CanReserve(factory, ignoreOtherReservations: forced))
            {
                return false;
            }

            if (!Building_GiantVehicleFactory.TryFindNextRepairTargetPart(docked, out _, out _, out float missingHp))
            {
                return false;
            }

            int steelCost = factory.ComputeSteelCostForPart(missingHp);
            if (steelCost > 0 && FindRepairSteel(pawn, steelCost) == null)
            {
                JobFailReason.Is("GCF_Factory_NoRepairSteel".Translate(steelCost));
                return false;
            }

            return true;
        }

        public override Job JobOnThing(Pawn pawn, Thing t, bool forced = false)
        {
            if (!(t is Building_GiantVehicleFactory factory))
            {
                return null;
            }
            Pawn docked = factory.FindDockedVehicleNeedingRepair();
            if (docked == null)
            {
                return null;
            }
            if (!Building_GiantVehicleFactory.TryFindNextRepairTargetPart(docked, out _, out _, out float missingHp))
            {
                return null;
            }

            JobDef jobDef = GCF_VehicleFactoryDefOf.GCF_RepairGiantVehicleAtFactory
                ?? DefDatabase<JobDef>.GetNamedSilentFail("GCF_RepairGiantVehicleAtFactory");
            if (jobDef == null)
            {
                return null;
            }

            int steelCost = factory.ComputeSteelCostForPart(missingHp);
            Thing steel = steelCost > 0 ? FindRepairSteel(pawn, steelCost) : null;
            if (steelCost > 0 && steel == null)
            {
                return null;
            }

            Job job = JobMaker.MakeJob(jobDef, factory, docked, steel);
            job.count = steelCost;
            return job;
        }

        private static Thing FindRepairSteel(Pawn pawn, int requiredCount)
        {
            if (pawn?.Map == null || requiredCount <= 0)
            {
                return null;
            }
            return GenClosest.ClosestThingReachable(
                pawn.Position,
                pawn.Map,
                ThingRequest.ForDef(ThingDefOf.Steel),
                PathEndMode.ClosestTouch,
                TraverseParms.For(pawn),
                validator: th => !th.IsForbidden(pawn) && th.stackCount >= requiredCount && pawn.CanReserve(th, stackCount: requiredCount));
        }
    }

    public class JobDriver_RepairGiantVehicleAtFactory : JobDriver
    {
        private const TargetIndex FactoryInd = TargetIndex.A;
        private const TargetIndex VehicleInd = TargetIndex.B;
        private const TargetIndex SteelInd = TargetIndex.C;

        private Building_GiantVehicleFactory Factory => job.GetTarget(FactoryInd).Thing as Building_GiantVehicleFactory;
        private Pawn Vehicle => job.GetTarget(VehicleInd).Thing as Pawn;

        public override bool TryMakePreToilReservations(bool errorOnFailed)
        {
            if (!pawn.Reserve(job.targetA, job, errorOnFailed: errorOnFailed))
            {
                return false;
            }
            if (job.targetC.HasThing && job.count > 0)
            {
                if (!pawn.Reserve(job.targetC, job, stackCount: job.count, errorOnFailed: errorOnFailed))
                {
                    return false;
                }
            }
            return true;
        }

        protected override IEnumerable<Toil> MakeNewToils()
        {
            this.FailOnDespawnedNullOrForbidden(FactoryInd);
            this.FailOn(() =>
            {
                Building_GiantVehicleFactory f = Factory;
                Pawn v = Vehicle;
                return f == null || !f.IsPoweredOn || !f.RepairBayEnabled || f.HasActiveBuildProject || !f.IsValidRepairCandidate(v);
            });

            if (job.targetC.HasThing && job.count > 0)
            {
                yield return Toils_Goto.GotoThing(SteelInd, PathEndMode.ClosestTouch)
                    .FailOnDespawnedNullOrForbidden(SteelInd);
                yield return Toils_Haul.StartCarryThing(SteelInd, putRemainderInQueue: false, subtractNumTakenFromJobCount: false);
            }

            yield return Toils_Goto.GotoThing(FactoryInd, PathEndMode.InteractionCell);

            Toil consumeSteel = ToilMaker.MakeToil("ConsumeRepairSteel");
            consumeSteel.initAction = () =>
            {
                if (job.count > 0 && pawn.carryTracker?.CarriedThing != null)
                {
                    Thing carried = pawn.carryTracker.CarriedThing;
                    int take = Mathf.Min(job.count, carried.stackCount);
                    if (take > 0)
                    {
                        Thing spent = carried.SplitOff(take);
                        spent.Destroy();
                    }
                }
            };
            consumeSteel.defaultCompleteMode = ToilCompleteMode.Instant;
            yield return consumeSteel;

            Toil repairToil = ToilMaker.MakeToil("RepairGiantVehicleSinglePart");
            repairToil.tickAction = () =>
            {
                Building_GiantVehicleFactory f = Factory;
                Pawn v = Vehicle;
                if (f == null || v == null)
                {
                    EndJobWith(JobCondition.Incompletable);
                    return;
                }

                pawn.rotationTracker.FaceTarget(v);
                float speed = Mathf.Max(0.25f, pawn.GetStatValue(StatDefOf.GeneralLaborSpeed));
                pawn.skills?.Learn(SkillDefOf.Crafting, 0.085f);

                bool partFinished = f.ApplyRepairWorkTick(pawn, v, speed);
                if (partFinished)
                {
                    ReadyForNextToil();
                }
            };
            repairToil.defaultCompleteMode = ToilCompleteMode.Never;
            repairToil.WithEffect(EffecterDefOf.ConstructMetal, VehicleInd);
            repairToil.WithProgressBar(FactoryInd, () => Factory?.ActiveRepairProgress01 ?? 0f);
            repairToil.PlaySustainerOrSound(() => DefDatabase<SoundDef>.GetNamedSilentFail("Recipe_Machining"));
            yield return repairToil;
        }
    }

    /// <summary>
    /// Displays the directional vehicle exit mouth (green/cyan) and the 3 impassable perimeter walls (red/amber)
    /// when placing, rotating, or selecting a Building_GiantVehicleFactory.
    /// </summary>
    public class PlaceWorker_VehicleFactoryExit : PlaceWorker
    {
        private static readonly Color ExitColor = new Color(0.22f, 0.92f, 0.65f, 0.85f);
        private static readonly Color WallColor = new Color(0.95f, 0.36f, 0.24f, 0.72f);

        public override void DrawGhost(ThingDef def, IntVec3 center, Rot4 rot, Color ghostCol, Thing thing = null)
        {
            if (def == null)
            {
                return;
            }
            CellRect rect = GenAdj.OccupiedRect(center, rot, def.size);
            DrawDirectionalOverlay(rect, rot);
        }

        public static void DrawDirectionalOverlay(CellRect rect, Rot4 rot)
        {
            var wallCells = new List<IntVec3>(36);
            var exitCells = new List<IntVec3>(12);

            foreach (IntVec3 c in rect)
            {
                if (Building_GiantVehicleFactory.IsBlockedWallCellForRect(rect, rot, c))
                {
                    wallCells.Add(c);
                }
                else if (Building_GiantVehicleFactory.IsExitMouthCellForRect(rect, rot, c))
                {
                    exitCells.Add(c);
                }
            }

            if (wallCells.Count > 0)
            {
                GenDraw.DrawFieldEdges(wallCells, WallColor);
            }
            if (exitCells.Count > 0)
            {
                GenDraw.DrawFieldEdges(exitCells, ExitColor);
            }

            // Draw a bold directional arrow pointing straight out the open exit mouth
            Vector3 centerPos = rect.CenterVector3;
            Vector3 dir = rot.FacingCell.ToVector3();
            Vector3 right = new Vector3(dir.z, 0f, -dir.x);
            float halfSpan = (rot.IsHorizontal ? rect.Width : rect.Height) * 0.5f;
            float alt = AltitudeLayer.MetaOverlays.AltitudeFor();

            Vector3 tail = new Vector3(centerPos.x + dir.x * (halfSpan - 2.0f), alt, centerPos.z + dir.z * (halfSpan - 2.0f));
            Vector3 tip = new Vector3(centerPos.x + dir.x * (halfSpan + 1.6f), alt, centerPos.z + dir.z * (halfSpan + 1.6f));
            Vector3 headL = tip - dir * 1.15f + right * 0.85f;
            Vector3 headR = tip - dir * 1.15f - right * 0.85f;

            GenDraw.DrawLineBetween(tail, tip, SimpleColor.Green, 0.25f);
            GenDraw.DrawLineBetween(tip, headL, SimpleColor.Green, 0.25f);
            GenDraw.DrawLineBetween(tip, headR, SimpleColor.Green, 0.25f);
        }
    }

    [HarmonyPatch]
    public static class HarmonyPatches_GiantVehicleFactory
    {
        [HarmonyPostfix]
        [HarmonyPatch(typeof(GenRecipe), nameof(GenRecipe.MakeRecipeProducts))]
        public static void GenRecipe_MakeRecipeProducts_Postfix(
            RecipeDef recipeDef,
            Pawn worker,
            IBillGiver billGiver,
            ref IEnumerable<Thing> __result)
        {
            GiantVehicleProductionExtension ext = recipeDef?.GetModExtension<GiantVehicleProductionExtension>();
            if (ext?.vehiclePawnKind == null)
            {
                return;
            }

            if (!(billGiver is Thing factoryThing) || !factoryThing.Spawned || factoryThing.Map == null)
            {
                return;
            }

            Map map = factoryThing.Map;
            Faction faction = factoryThing.Faction ?? worker?.Faction ?? Faction.OfPlayer;
            PawnGenerationRequest req = new PawnGenerationRequest(
                ext.vehiclePawnKind,
                faction,
                PawnGenerationContext.NonPlayer,
                forceGenerateNewPawn: true,
                allowDead: false,
                allowDowned: false,
                canGeneratePawnRelations: false,
                mustBeCapableOfViolence: false,
                fixedBiologicalAge: 0f,
                fixedChronologicalAge: 0f);

            Pawn vehicle = PawnGenerator.GeneratePawn(req);
            if (vehicle == null)
            {
                return;
            }

            GenSpawn.Spawn(vehicle, factoryThing.Position, map, factoryThing.Rotation, WipeMode.Vanish);

            if (GiantFastLookup.TryGetRig(vehicle) is CompGiantRig rig)
            {
                rig.ForceSetHeadingImmediate(factoryThing.Rotation.AsAngle);
            }
            if (ext.spawnDormant && GiantFastLookup.TryGetCockpit(vehicle) is CompGiantCockpit cockpit)
            {
                cockpit.SetParkedWhenEmpty(true);
            }

            GiantVfxSystem.SpawnSoftGlowBurst(
                map,
                factoryThing.TrueCenter(),
                2.4f,
                new Color(0.24f, 0.90f, 1.0f, 0.9f),
                0.55f);

            Messages.Message(
                "GCF_Factory_VehicleCompleted".Translate(vehicle.LabelCap, factoryThing.LabelCap),
                vehicle,
                MessageTypeDefOf.PositiveEvent);

            __result = Enumerable.Empty<Thing>();
        }
    }
}
