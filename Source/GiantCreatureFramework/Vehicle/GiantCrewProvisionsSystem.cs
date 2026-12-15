using System;
using System.Collections.Generic;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.Sound;

namespace GiantCreatureFramework
{
    public static class GiantCrewProvisionsUtility
    {
        public const int ProvisionCheckIntervalTicks = 120;
        internal const float CargoMassToleranceKg = 0.01f;
        private const float DefaultMassPerBodySize = 35f;
        private const float MinCargoCapacityKg = 35f;

        private static readonly List<Thing> tmpProvisionItems = new List<Thing>(32);
        private static readonly List<Hediff> tmpCrewHediffs = new List<Hediff>(16);
        private static readonly HashSet<int> notifiedStarvingHostIds = new HashSet<int>();
        private static readonly Dictionary<Pawn, Pawn> breastfeedingBabyToFeeder = new Dictionary<Pawn, Pawn>(4);

        public static void ClearStaticState()
        {
            tmpProvisionItems.Clear();
            tmpCrewHediffs.Clear();
            notifiedStarvingHostIds.Clear();
            breastfeedingBabyToFeeder.Clear();
        }

        public static float GetGiantCargoCapacityKg(Pawn host)
        {
            if (host == null)
            {
                return 0f;
            }
            CompGiantCockpit cockpit = GiantFastLookup.TryGetCockpit(host);
            if (cockpit?.Props != null && cockpit.Props.cargoMassCapacityKg >= 0f)
            {
                return cockpit.Props.cargoMassCapacityKg;
            }
            return Mathf.Max(MinCargoCapacityKg, host.BodySize * DefaultMassPerBodySize);
        }

        public static float GetGiantInventoryMassKg(Pawn host) => (float)GetGiantInventoryMassPreciseKg(host);

        internal static double GetGiantInventoryMassPreciseKg(Pawn host)
        {
            if (host?.inventory?.innerContainer == null)
            {
                return 0f;
            }
            ThingOwner<Thing> container = host.inventory.innerContainer;
            double total = 0;
            for (int i = 0; i < container.Count; i++)
            {
                Thing item = container[i];
                if (item != null && !item.Destroyed)
                {
                    total += (double)item.stackCount * item.GetStatValue(StatDefOf.Mass);
                }
            }
            return total;
        }

        public static float GetGiantFreeSpaceKg(Pawn host)
        {
            return Mathf.Max(0f, GetGiantCargoCapacityKg(host) - GetGiantInventoryMassKg(host));
        }

        public static int CountToLoadUntilFull(Pawn host, Thing item)
        {
            if (host == null || item == null || item.Destroyed)
            {
                return 0;
            }
            float unitMass = item.GetStatValue(StatDefOf.Mass);
            if (unitMass <= 0.0001f)
            {
                return item.stackCount;
            }
            float freeKg = GetGiantFreeSpaceKg(host);
            if (freeKg <= 0.0001f)
            {
                return 0;
            }
            return Mathf.Clamp(Mathf.FloorToInt((freeKg + 0.0001f) / unitMass), 0, item.stackCount);
        }

        public static bool CanAcceptCargoItem(Pawn host, Thing item, out string failReason)
        {
            failReason = null;
            if (host == null || host.Dead || host.Destroyed || host.inventory?.innerContainer == null)
            {
                failReason = GiantFlightUtility.SafeTranslate("GCF_CockpitFail_HostUnavailable", "Host unit unavailable");
                return false;
            }
            CompGiantCockpit cockpit = GiantFastLookup.TryGetCockpit(host);
            if (cockpit == null)
            {
                return false;
            }
            if (host.Faction != Faction.OfPlayerSilentFail)
            {
                failReason = GiantFlightUtility.SafeTranslate("GCF_CockpitFail_WrongFaction", "Not player controlled");
                return false;
            }
            if (cockpit.IsFlightStateBlockingBoardingOrDisembark(out string flightReason))
            {
                failReason = flightReason;
                return false;
            }
            if (item == null || item.Destroyed || !item.def.EverHaulable || item is Pawn || item is Corpse)
            {
                return false;
            }
            if (CountToLoadUntilFull(host, item) <= 0)
            {
                failReason = "TooHeavy".CanTranslate()
                    ? "TooHeavy".Translate().ToString()
                    : GiantFlightUtility.SafeTranslate("GCF_Provisions_TooHeavy", "Too heavy");
                return false;
            }
            return true;
        }

        public static void CollectProvisionPool(CompGiantCockpit cockpit, List<Thing> outItems)
        {
            outItems.Clear();
            if (cockpit == null)
            {
                return;
            }

            IReadOnlyList<Pawn> crew = cockpit.BoardedCrew;
            for (int c = 0; c < crew.Count; c++)
            {
                Pawn member = crew[c];
                if (member == null || member.Dead || member.Destroyed || member.inventory?.innerContainer == null)
                {
                    continue;
                }
                ThingOwner<Thing> inv = member.inventory.innerContainer;
                for (int i = inv.Count - 1; i >= 0; i--)
                {
                    Thing item = inv[i];
                    if (item != null && !item.Destroyed && item.stackCount > 0)
                    {
                        outItems.Add(item);
                    }
                }
            }

            Pawn host = cockpit.HostPawn;
            if (host?.inventory?.innerContainer != null)
            {
                ThingOwner<Thing> hostInv = host.inventory.innerContainer;
                for (int i = hostInv.Count - 1; i >= 0; i--)
                {
                    Thing item = hostInv[i];
                    if (item != null && !item.Destroyed && item.stackCount > 0)
                    {
                        outItems.Add(item);
                    }
                }
            }
        }

        public static void Notify_ItemLoadedIntoGiant(Pawn host)
        {
            if (host != null && host.thingIDNumber != 0)
            {
                notifiedStarvingHostIds.Remove(host.thingIDNumber);
            }
        }

        public static void TickBoardedCrewProvisions(CompGiantCockpit cockpit, int deltaTicks)
        {
            if (cockpit == null || cockpit.CrewCount <= 0)
            {
                return;
            }

            IReadOnlyList<Pawn> crew = cockpit.BoardedCrew;
            bool anyHungryWithoutFood = false;
            bool anyCanEatFound = false;

            for (int i = 0; i < crew.Count; i++)
            {
                Pawn pawn = crew[i];
                if (pawn == null || pawn.Dead || pawn.Destroyed || pawn.needs == null)
                {
                    continue;
                }

                List<Need> allNeeds = pawn.needs.AllNeeds;
                for (int n = 0; n < allNeeds.Count; n++)
                {
                    Need need = allNeeds[n];
                    if (need is Need_Food foodNeed)
                    {
                        TrySatisfyFoodNeed(cockpit, pawn, foodNeed, deltaTicks, ref anyHungryWithoutFood, ref anyCanEatFound);
                    }
                    else if (need is Need_Chemical chemicalNeed)
                    {
                        TrySatisfyChemicalNeed(cockpit, pawn, chemicalNeed);
                    }
                }

                if (ModsConfig.BiotechActive && pawn.genes != null)
                {
                    Gene_Hemogen hemogenGene = pawn.genes.GetFirstGeneOfType<Gene_Hemogen>();
                    if (hemogenGene != null)
                    {
                        TrySatisfyHemogenNeed(cockpit, pawn, hemogenGene);
                    }
                }

                TrySatisfyChemicalDependencies(cockpit, pawn);
            }

            Pawn host = cockpit.HostPawn;
            if (host != null && host.thingIDNumber != 0)
            {
                if (anyCanEatFound || !anyHungryWithoutFood)
                {
                    notifiedStarvingHostIds.Remove(host.thingIDNumber);
                }
                else if (host.Faction == Faction.OfPlayerSilentFail && notifiedStarvingHostIds.Add(host.thingIDNumber))
                {
                    GlobalTargetInfo lookTarget = host.Spawned
                        ? new GlobalTargetInfo(host)
                        : ResolveWorldLookTarget(host);
                    string msg = "MessageCaravanRanOutOfFood".CanTranslate()
                        ? "MessageCaravanRanOutOfFood".Translate(host.LabelShortCap).ToString()
                        : $"{host.LabelShortCap} has run out of food for boarded crew.";
                    Messages.Message(msg, lookTarget, MessageTypeDefOf.ThreatSmall, historical: false);
                }
            }
        }

        private static GlobalTargetInfo ResolveWorldLookTarget(Pawn host)
        {
            IThingHolder holder = host?.ParentHolder;
            for (int depth = 0; holder != null && depth < 8; depth++, holder = holder.ParentHolder)
            {
                if (holder is WorldObject worldObj && worldObj.Spawned)
                {
                    return new GlobalTargetInfo(worldObj);
                }
            }
            return GlobalTargetInfo.Invalid;
        }

        private static void TrySatisfyFoodNeed(
            CompGiantCockpit cockpit,
            Pawn pawn,
            Need_Food food,
            int deltaTicks,
            ref bool anyHungryWithoutFood,
            ref bool anyCanEatFound)
        {
            if (!pawn.RaceProps.EatsFood)
            {
                return;
            }

            if (!ChildcareUtility.CanSuckle(pawn, out _))
            {
                breastfeedingBabyToFeeder.Remove(pawn);
            }
            else
            {
                IReadOnlyList<Pawn> crew = cockpit.BoardedCrew;
                if (breastfeedingBabyToFeeder.TryGetValue(pawn, out Pawn feeder))
                {
                    bool feederPresent = false;
                    for (int i = 0; i < crew.Count; i++)
                    {
                        if (crew[i] == feeder && !feeder.Dead && !feeder.Destroyed)
                        {
                            feederPresent = true;
                            break;
                        }
                    }
                    if (!feederPresent || !ChildcareUtility.CanBreastfeed(feeder, out _))
                    {
                        breastfeedingBabyToFeeder.Remove(pawn);
                    }
                    else if (ChildcareUtility.SuckleFromLactatingPawn(pawn, feeder, deltaTicks))
                    {
                        anyCanEatFound = true;
                        return;
                    }
                    else
                    {
                        breastfeedingBabyToFeeder.Remove(pawn);
                    }
                }

                if (!ChildcareUtility.WantsSuckle(pawn, out _))
                {
                    return;
                }

                for (int i = 0; i < crew.Count; i++)
                {
                    Pawn candidate = crew[i];
                    if (candidate == null || candidate == pawn || candidate.Dead || breastfeedingBabyToFeeder.ContainsValue(candidate))
                    {
                        continue;
                    }
                    if (ChildcareUtility.CanMomBreastfeedBabyNow(candidate, pawn, out _)
                        && ChildcareUtility.CanAutoBreastfeed(candidate, pawn, forced: false, out _))
                    {
                        breastfeedingBabyToFeeder[pawn] = candidate;
                        if (ChildcareUtility.SuckleFromLactatingPawn(pawn, candidate, deltaTicks))
                        {
                            anyCanEatFound = true;
                            return;
                        }
                    }
                }
            }

            if (!food.Starving && Find.TickManager != null)
            {
                food.lastNonStarvingTick = Find.TickManager.TicksGame;
            }

            if ((int)food.CurCategory < (int)HungerCategory.Hungry)
            {
                return;
            }

            if (TryGetBestFoodForCrew(cockpit, pawn, out Thing bestFood))
            {
                anyCanEatFound = true;
                ConsumeThingSafe(pawn, bestFood, food.NutritionWanted, isDrugDose: false);
            }
            else if (food.Starving)
            {
                anyHungryWithoutFood = true;
            }
        }

        public static bool TryGetBestFoodForCrew(CompGiantCockpit cockpit, Pawn eater, out Thing bestFood)
        {
            bestFood = null;
            if (cockpit == null || eater == null)
            {
                return false;
            }

            CollectProvisionPool(cockpit, tmpProvisionItems);
            float bestScore = float.MinValue;
            ThingOwner ownInventory = eater.inventory?.innerContainer;

            for (int i = 0; i < tmpProvisionItems.Count; i++)
            {
                Thing cand = tmpProvisionItems[i];
                if (cand == null || cand.Destroyed || !CaravanPawnsNeedsUtility.CanEatForNutritionNow(cand, eater))
                {
                    continue;
                }
                float score = CaravanPawnsNeedsUtility.GetFoodScore(cand, eater);
                if (ownInventory != null && cand.holdingOwner == ownInventory)
                {
                    score += 0.0005f;
                }
                if (bestFood == null || score > bestScore)
                {
                    bestFood = cand;
                    bestScore = score;
                }
            }

            tmpProvisionItems.Clear();
            return bestFood != null;
        }

        private static void TrySatisfyHemogenNeed(CompGiantCockpit cockpit, Pawn pawn, Gene_Hemogen hemogenGene)
        {
            if (hemogenGene == null || !hemogenGene.ShouldConsumeHemogenNow())
            {
                return;
            }

            CollectProvisionPool(cockpit, tmpProvisionItems);
            Thing pack = null;
            for (int i = 0; i < tmpProvisionItems.Count; i++)
            {
                Thing item = tmpProvisionItems[i];
                if (item != null && !item.Destroyed && item.def == ThingDefOf.HemogenPack && item.IngestibleNow)
                {
                    pack = item;
                    break;
                }
            }
            tmpProvisionItems.Clear();

            if (pack != null)
            {
                ConsumeThingSafe(pawn, pack, pack.GetStatValue(StatDefOf.Nutrition), isDrugDose: false);
            }
        }

        private static void TrySatisfyChemicalNeed(CompGiantCockpit cockpit, Pawn pawn, Need_Chemical chemical)
        {
            if (chemical == null || (int)chemical.CurCategory >= 2)
            {
                return;
            }
            if (TryGetDrugForChemicalHediff(cockpit, pawn, chemical.AddictionHediff, out Thing drug))
            {
                ConsumeThingSafe(pawn, drug, 0f, isDrugDose: true);
            }
        }

        private static void TrySatisfyChemicalDependencies(CompGiantCockpit cockpit, Pawn pawn)
        {
            if (pawn?.health?.hediffSet?.hediffs == null)
            {
                return;
            }
            tmpCrewHediffs.Clear();
            tmpCrewHediffs.AddRange(pawn.health.hediffSet.hediffs);
            for (int i = 0; i < tmpCrewHediffs.Count; i++)
            {
                if (tmpCrewHediffs[i] is Hediff_ChemicalDependency dep
                    && dep.ShouldSatify
                    && TryGetDrugForChemicalHediff(cockpit, pawn, dep, out Thing drug))
                {
                    ConsumeThingSafe(pawn, drug, 0f, isDrugDose: true);
                }
            }
            tmpCrewHediffs.Clear();
        }

        public static bool TryGetDrugForChemicalHediff(CompGiantCockpit cockpit, Pawn forPawn, Hediff hediff, out Thing matchedDrug)
        {
            matchedDrug = null;
            if (cockpit == null || forPawn == null || hediff == null)
            {
                return false;
            }

            CollectProvisionPool(cockpit, tmpProvisionItems);
            for (int i = 0; i < tmpProvisionItems.Count; i++)
            {
                Thing item = tmpProvisionItems[i];
                if (item == null || item.Destroyed || !item.IngestibleNow || !item.def.IsDrug)
                {
                    continue;
                }
                CompDrug compDrug = item.TryGetComp<CompDrug>();
                if (compDrug?.Props?.chemical == null)
                {
                    continue;
                }
                if (hediff is Hediff_ChemicalDependency dep && compDrug.Props.chemical != dep.chemical)
                {
                    continue;
                }
                if (hediff is Hediff_Addiction add && compDrug.Props.chemical.addictionHediff != add.def)
                {
                    continue;
                }
                DrugPolicy policy = forPawn.drugs?.CurrentPolicy;
                bool allowed = policy == null
                    || policy[item.def].allowedForAddiction
                    || forPawn.story == null
                    || forPawn.story.traits.DegreeOfTrait(TraitDefOf.DrugDesire) > 0;
                if (allowed)
                {
                    matchedDrug = item;
                    break;
                }
            }
            tmpProvisionItems.Clear();
            return matchedDrug != null;
        }

        public static bool CanPawnManuallyConsume(Pawn pawn, Thing item, out string failReason)
        {
            failReason = null;
            if (pawn == null || pawn.Dead || pawn.Destroyed || item == null || item.Destroyed || !item.IngestibleNow)
            {
                return false;
            }
            if (ModsConfig.BiotechActive && item.def == ThingDefOf.HemogenPack)
            {
                if (pawn.genes == null || pawn.genes.GetFirstGeneOfType<Gene_Hemogen>() == null)
                {
                    if (!pawn.WillEat(item, null, careIfNotAcceptableForTitle: false, allowVenerated: true))
                    {
                        failReason = "CannotEat".CanTranslate()
                            ? "CannotEat".Translate().ToString()
                            : GiantFlightUtility.SafeTranslate("GCF_Provisions_CannotConsume", "Cannot consume");
                        return false;
                    }
                }
                return true;
            }
            if (item.def.IsDrug)
            {
                if (pawn.IsTeetotaler() && item.def.IsNonMedicalDrug)
                {
                    Trait teetotaler = pawn.story?.traits?.GetTrait(TraitDefOf.DrugDesire);
                    failReason = teetotaler != null
                        ? teetotaler.LabelCap.ToString()
                        : GiantFlightUtility.SafeTranslate("GCF_Provisions_CannotConsumeTeetotaler", "Teetotaler");
                    return false;
                }
                return true;
            }
            if (pawn.RaceProps == null || !pawn.RaceProps.CanEverEat(item))
            {
                failReason = "CannotEat".CanTranslate()
                    ? "CannotEat".Translate().ToString()
                    : GiantFlightUtility.SafeTranslate("GCF_Provisions_CannotConsume", "Cannot consume");
                return false;
            }
            return true;
        }

        public static bool TryManualConsume(Pawn pawn, Thing item)
        {
            if (!CanPawnManuallyConsume(pawn, item, out _))
            {
                return false;
            }
            bool treatAsSingleDose = item.def.IsDrug || FoodUtility.NutritionForEater(pawn, item) <= 0.0001f;
            float wanted = treatAsSingleDose
                ? 0f
                : Mathf.Max(0.01f, pawn.needs?.food?.NutritionWanted ?? FoodUtility.NutritionForEater(pawn, item));
            ConsumeThingSafe(pawn, item, wanted, isDrugDose: treatAsSingleDose);
            return true;
        }

        public static float ConsumeThingSafe(Pawn ingester, Thing item, float nutritionWanted, bool isDrugDose)
        {
            if (ingester == null || ingester.Dead || ingester.Destroyed || item == null || item.Destroyed || !item.IngestibleNow)
            {
                return 0f;
            }

            ThingOwner owner = item.holdingOwner;
            float singleNut = FoodUtility.NutritionForEater(ingester, item);
            float effectiveWanted = (isDrugDose || singleNut <= 0.0001f) ? 0f : Mathf.Max(0f, nutritionWanted);

            float gainedNutrition = item.Ingested(ingester, effectiveWanted);
            if (!ingester.Dead && ingester.needs?.food != null && gainedNutrition > 0f)
            {
                ingester.needs.food.CurLevel += gainedNutrition;
            }

            if (item.Destroyed && owner != null && owner.Contains(item))
            {
                owner.Remove(item);
            }

            return gainedNutrition;
        }

        public static bool TryDropProvisionOnMap(Pawn host, Thing item, int count, out Thing dropped)
        {
            dropped = null;
            if (host == null || !host.Spawned || host.Map == null || item == null || item.Destroyed || count <= 0)
            {
                return false;
            }
            ThingOwner owner = item.holdingOwner;
            if (owner == null || !owner.Contains(item))
            {
                return false;
            }

            Map map = host.Map;
            IntVec3 dropCell = CompGiantCockpit.FindSafeEjectionCell(host, map);
            if (!dropCell.IsValid || !dropCell.InBounds(map))
            {
                dropCell = host.Position;
            }

            int actualCount = Mathf.Clamp(count, 1, item.stackCount);
            if (owner.TryDrop(item, dropCell, map, ThingPlaceMode.Near, actualCount, out dropped) && dropped != null)
            {
                dropped.SetForbidden(value: false, warnOnFail: false);
                return true;
            }
            return false;
        }

        public static int DropAllGiantCargoOnMap(Pawn host)
        {
            if (host == null || !host.Spawned || host.Map == null || host.inventory?.innerContainer == null)
            {
                return 0;
            }
            ThingOwner<Thing> inv = host.inventory.innerContainer;
            int droppedStacks = 0;
            for (int i = inv.Count - 1; i >= 0; i--)
            {
                Thing item = inv[i];
                if (item != null && !item.Destroyed && TryDropProvisionOnMap(host, item, item.stackCount, out _))
                {
                    droppedStacks++;
                }
            }
            return droppedStacks;
        }
    }

    public class JobDriver_LoadGiantInventory : JobDriver
    {
        private const TargetIndex ItemInd = TargetIndex.A;
        private const TargetIndex GiantInd = TargetIndex.B;

        private Thing TargetItem => job.GetTarget(ItemInd).Thing;
        private Pawn TargetGiant => job.GetTarget(GiantInd).Thing as Pawn;

        public static bool TryGiveLoadJob(Pawn hauler, Thing item, Pawn giant, int count, bool enqueueIfBusy = false)
        {
            if (hauler?.jobs == null || item == null || item.Destroyed || giant == null || GCF_CockpitJobDefOf.GCF_LoadGiantInventory == null)
            {
                return false;
            }
            int maxLoadable = GiantCrewProvisionsUtility.CountToLoadUntilFull(giant, item);
            int finalCount = Mathf.Clamp(count, 1, Mathf.Min(item.stackCount, maxLoadable));
            if (finalCount <= 0)
            {
                return false;
            }

            Job loadJob = JobMaker.MakeJob(GCF_CockpitJobDefOf.GCF_LoadGiantInventory, item, giant);
            loadJob.count = finalCount;
            if (enqueueIfBusy && hauler.CurJob != null)
            {
                hauler.jobs.jobQueue.EnqueueLast(loadJob, JobTag.Misc);
                return true;
            }
            return hauler.jobs.TryTakeOrderedJob(loadJob, JobTag.Misc);
        }

        public override bool TryMakePreToilReservations(bool errorOnFailed)
        {
            Thing item = TargetItem;
            if (item == null)
            {
                return false;
            }
            int toReserve = Mathf.Clamp(job.count > 0 ? job.count : item.stackCount, 1, item.stackCount);
            return pawn.Reserve(item, job, 10, toReserve, null, errorOnFailed);
        }

        protected override IEnumerable<Toil> MakeNewToils()
        {
            this.FailOnDestroyedNullOrForbidden(ItemInd);
            this.FailOnDespawnedNullOrForbidden(GiantInd);
            this.FailOn(() =>
            {
                Pawn giant = TargetGiant;
                if (giant == null || giant.Dead || giant.Faction != Faction.OfPlayerSilentFail)
                {
                    return true;
                }
                CompGiantCockpit cockpit = GiantFastLookup.TryGetCockpit(giant);
                return cockpit == null || cockpit.IsFlightStateBlockingBoardingOrDisembark(out _);
            });

            yield return Toils_Goto.GotoThing(ItemInd, PathEndMode.ClosestTouch)
                .FailOnSomeonePhysicallyInteracting(ItemInd);

            Toil clampCarryCount = ToilMaker.MakeToil("ClampGiantCargoLoadCount");
            clampCarryCount.initAction = delegate
            {
                Thing item = TargetItem;
                Pawn giant = TargetGiant;
                if (item == null || giant == null)
                {
                    EndJobWith(JobCondition.Incompletable);
                    return;
                }
                int maxFit = GiantCrewProvisionsUtility.CountToLoadUntilFull(giant, item);
                if (maxFit <= 0)
                {
                    EndJobWith(JobCondition.Incompletable);
                    return;
                }
                job.count = Mathf.Clamp(job.count > 0 ? job.count : maxFit, 1, Mathf.Min(item.stackCount, maxFit));
            };
            clampCarryCount.defaultCompleteMode = ToilCompleteMode.Instant;
            yield return clampCarryCount;

            yield return Toils_Haul.StartCarryThing(ItemInd, putRemainderInQueue: false, subtractNumTakenFromJobCount: true);

            Toil approachGiant = ToilMaker.MakeToil("ApproachGiantForCargoLoad");
            approachGiant.initAction = delegate
            {
                Pawn giant = TargetGiant;
                if (giant == null || pawn.carryTracker?.CarriedThing == null)
                {
                    EndJobWith(JobCondition.Incompletable);
                    return;
                }
                if (GiantHullInteractionUtility.IsPawnTouchingGiantHull(pawn, giant))
                {
                    pawn.pather?.StopDead();
                    ReadyForNextToil();
                    return;
                }
                if (GiantHullInteractionUtility.TryFindBestHullInteractionCell(pawn, giant, out IntVec3 hullCell))
                {
                    pawn.pather?.StartPath(hullCell, PathEndMode.OnCell);
                }
                else
                {
                    EndJobWith(JobCondition.Incompletable);
                }
            };
            approachGiant.tickAction = delegate
            {
                Pawn giant = TargetGiant;
                if (giant == null || pawn.carryTracker?.CarriedThing == null)
                {
                    EndJobWith(JobCondition.Incompletable);
                    return;
                }
                if (GiantHullInteractionUtility.IsPawnTouchingGiantHull(pawn, giant))
                {
                    pawn.pather?.StopDead();
                    ReadyForNextToil();
                    return;
                }
                if (pawn.pather == null || !pawn.pather.Moving ||
                    (pawn.IsHashIntervalTick(20) && !GiantHullInteractionUtility.IsCellTouchingGiantHull(pawn.pather.Destination.Cell, giant)))
                {
                    if (GiantHullInteractionUtility.TryFindBestHullInteractionCell(pawn, giant, out IntVec3 hullCell))
                    {
                        pawn.pather?.StartPath(hullCell, PathEndMode.OnCell);
                    }
                    else
                    {
                        EndJobWith(JobCondition.Incompletable);
                    }
                }
            };
            approachGiant.defaultCompleteMode = ToilCompleteMode.Never;
            yield return approachGiant;

            Toil transferToil = ToilMaker.MakeToil("TransferItemToGiantInventory");
            transferToil.initAction = delegate
            {
                Pawn giant = TargetGiant;
                Thing carried = pawn.carryTracker?.CarriedThing;
                if (giant?.inventory?.innerContainer == null || carried == null)
                {
                    EndJobWith(JobCondition.Incompletable);
                    return;
                }
                int fitCount = GiantCrewProvisionsUtility.CountToLoadUntilFull(giant, carried);
                if (fitCount <= 0)
                {
                    pawn.carryTracker.TryDropCarriedThing(pawn.Position, ThingPlaceMode.Near, out _);
                    EndJobWith(JobCondition.Incompletable);
                    return;
                }
                int transferred = pawn.carryTracker.innerContainer.TryTransferToContainer(
                    carried,
                    giant.inventory.innerContainer,
                    Mathf.Min(carried.stackCount, fitCount),
                    out Thing resultingItem);
                if (transferred > 0)
                {
                    CompForbiddable forbiddable = resultingItem?.TryGetComp<CompForbiddable>();
                    if (forbiddable != null)
                    {
                        forbiddable.Forbidden = false;
                    }
                    GiantCrewProvisionsUtility.Notify_ItemLoadedIntoGiant(giant);
                    SoundDefOf.Standard_Drop?.PlayOneShot(new TargetInfo(giant.Position, giant.Map));
                }
                if (pawn.carryTracker.CarriedThing != null && pawn.Spawned)
                {
                    pawn.carryTracker.TryDropCarriedThing(pawn.Position, ThingPlaceMode.Near, out _);
                }
            };
            transferToil.defaultCompleteMode = ToilCompleteMode.Instant;
            yield return transferToil;
        }
    }

    public class FloatMenuOptionProvider_LoadGiantInventory : FloatMenuOptionProvider
    {
        protected override bool Drafted => true;
        protected override bool Undrafted => true;
        protected override bool Multiselect => false;
        protected override bool MechanoidCanDo => true;

        public override bool SelectedPawnValid(Pawn pawn, FloatMenuContext context)
        {
            if (!base.SelectedPawnValid(pawn, context))
            {
                return false;
            }
            return pawn != null
                && pawn.Faction == Faction.OfPlayerSilentFail
                && pawn.carryTracker != null
                && !pawn.Downed
                && GiantFastLookup.TryGetRig(pawn) == null
                && (pawn.RaceProps.Humanlike || pawn.IsColonyMechPlayerControlled)
                && !pawn.WorkTagIsDisabled(WorkTags.ManualDumb | WorkTags.Hauling);
        }

        public override bool TargetThingValid(Thing clickedThing, FloatMenuContext context)
        {
            if (!base.TargetThingValid(clickedThing, context))
            {
                return false;
            }
            return clickedThing != null
                && clickedThing.Spawned
                && !clickedThing.Destroyed
                && clickedThing.def.EverHaulable
                && !(clickedThing is Pawn)
                && !(clickedThing is Corpse);
        }

        public override IEnumerable<FloatMenuOption> GetOptionsFor(Thing clickedThing, FloatMenuContext context)
        {
            Pawn actor = context?.FirstSelectedPawn;
            Map map = actor?.Map;
            if (actor == null || map == null || clickedThing == null || clickedThing.Map != map)
            {
                yield break;
            }

            GiantFootprintMapComponent mapComp = GiantFootprintMapComponent.GetFast(map);
            IReadOnlyList<CompGiantRig> giants = mapComp?.ActiveGiants;
            if (giants == null || giants.Count == 0)
            {
                yield break;
            }

            bool canReachItem = actor.CanReach(clickedThing, PathEndMode.ClosestTouch, Danger.Deadly)
                && actor.CanReserve(clickedThing);

            for (int i = 0; i < giants.Count; i++)
            {
                Pawn giant = giants[i]?.Pawn;
                if (giant == null || !giant.Spawned || giant.Dead || giant.Faction != Faction.OfPlayerSilentFail)
                {
                    continue;
                }
                if (GiantDormantLockRegistry.IsLocked(giant) || GiantFastLookup.TryGetCockpit(giant) == null)
                {
                    continue;
                }

                if (!canReachItem || !GiantHullInteractionUtility.CanPawnReachGiantHull(actor, giant))
                {
                    continue;
                }

                if (!GiantCrewProvisionsUtility.CanAcceptCargoItem(giant, clickedThing, out string failReason))
                {
                    if (!string.IsNullOrEmpty(failReason))
                    {
                        string disabledLabel = "GCF_FloatMenu_LoadIntoGiantDisabled".CanTranslate()
                            ? string.Format("GCF_FloatMenu_LoadIntoGiantDisabled".Translate(), clickedThing.LabelNoCount, giant.LabelShort, failReason)
                            : $"Cannot load {clickedThing.LabelNoCount} into {giant.LabelShort}: {failReason}";
                        yield return new FloatMenuOption(disabledLabel, null);
                    }
                    continue;
                }

                int maxCount = GiantCrewProvisionsUtility.CountToLoadUntilFull(giant, clickedThing);
                if (maxCount <= 0)
                {
                    continue;
                }

                Pawn capturedGiant = giant;
                int capturedMax = maxCount;
                string fullLabel = "GCF_FloatMenu_LoadIntoGiantCount".CanTranslate()
                    ? string.Format("GCF_FloatMenu_LoadIntoGiantCount".Translate(), clickedThing.LabelNoCount, capturedGiant.LabelShort, capturedMax)
                    : $"Load {clickedThing.LabelNoCount} into {capturedGiant.LabelShort} ({capturedMax})";

                yield return new FloatMenuOption(fullLabel, delegate
                {
                    clickedThing.SetForbidden(value: false, warnOnFail: false);
                    JobDriver_LoadGiantInventory.TryGiveLoadJob(actor, clickedThing, capturedGiant, capturedMax);
                });

                if (capturedMax > 1)
                {
                    string sliderOptionLabel = "GCF_FloatMenu_LoadIntoGiantSlider".CanTranslate()
                        ? string.Format("GCF_FloatMenu_LoadIntoGiantSlider".Translate(), clickedThing.LabelNoCount, capturedGiant.LabelShort)
                        : $"Load {clickedThing.LabelNoCount} into {capturedGiant.LabelShort}...";

                    yield return new FloatMenuOption(sliderOptionLabel, delegate
                    {
                        int currentMax = GiantCrewProvisionsUtility.CountToLoadUntilFull(capturedGiant, clickedThing);
                        if (currentMax <= 0)
                        {
                            return;
                        }
                        Find.WindowStack?.Add(new Dialog_Slider(
                            val => "GCF_FloatMenu_LoadIntoGiantCount".CanTranslate()
                                ? string.Format("GCF_FloatMenu_LoadIntoGiantCount".Translate(), clickedThing.LabelNoCount, capturedGiant.LabelShort, val)
                                : $"Load {clickedThing.LabelNoCount} into {capturedGiant.LabelShort} ({val})",
                            1,
                            currentMax,
                            count =>
                            {
                                clickedThing.SetForbidden(value: false, warnOnFail: false);
                                JobDriver_LoadGiantInventory.TryGiveLoadJob(actor, clickedThing, capturedGiant, count);
                            },
                            currentMax));
                    });
                }
            }
        }
    }
}
