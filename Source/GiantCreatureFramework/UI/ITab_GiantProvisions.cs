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
    public class ITab_GiantProvisions : ITab
    {
        private Vector2 scrollPos = Vector2.zero;
        private float lastViewHeight = 320f;

        public ITab_GiantProvisions()
        {
            size = new Vector2(540f, 390f);
            labelKey = "GCF_Tab_Provisions";
        }

        private Pawn SelGiant => SelPawn ?? (SelThing as Pawn);
        private CompGiantCockpit SelCockpit => GiantFastLookup.TryGetCockpit(SelGiant);

        public override bool IsVisible
        {
            get
            {
                Pawn p = SelGiant;
                return p != null
                    && p.Spawned
                    && !p.Dead
                    && (p.Faction == Faction.OfPlayer || DebugSettings.godMode)
                    && SelCockpit != null;
            }
        }

        protected override void FillTab()
        {
            Pawn host = SelGiant;
            CompGiantCockpit cockpit = SelCockpit;
            if (host == null || cockpit == null)
            {
                return;
            }
            GiantProvisionsTabDrawer.DrawProvisionsPanel(
                new Rect(0f, 0f, size.x, size.y),
                host,
                cockpit,
                isWorldTab: false,
                ref scrollPos,
                ref lastViewHeight);
        }
    }

    public class WITab_GiantProvisions : WITab
    {
        private Vector2 scrollPos = Vector2.zero;
        private float lastViewHeight = 320f;

        public WITab_GiantProvisions()
        {
            size = new Vector2(540f, 390f);
            labelKey = "GCF_Tab_Provisions";
        }

        private WorldObject_Giant SelWorldGiant => SelObject as WorldObject_Giant;
        private Pawn SelGiant => SelWorldGiant?.Pawn;
        private CompGiantCockpit SelCockpit => GiantFastLookup.TryGetCockpit(SelGiant);

        public override bool IsVisible
        {
            get
            {
                WorldObject_Giant wg = SelWorldGiant;
                Pawn p = SelGiant;
                return wg != null
                    && wg.Spawned
                    && p != null
                    && !p.Dead
                    && (wg.Faction == Faction.OfPlayer || DebugSettings.godMode)
                    && SelCockpit != null;
            }
        }

        protected override void FillTab()
        {
            Pawn host = SelGiant;
            CompGiantCockpit cockpit = SelCockpit;
            if (host == null || cockpit == null)
            {
                return;
            }
            GiantProvisionsTabDrawer.DrawProvisionsPanel(
                new Rect(0f, 0f, size.x, size.y),
                host,
                cockpit,
                isWorldTab: true,
                ref scrollPos,
                ref lastViewHeight);
        }
    }

    internal static class GiantProvisionsTabDrawer
    {
        private const float CrewRowHeight = 36f;
        private const float ItemRowHeight = 30f;

        public static void DrawProvisionsPanel(
            Rect tabRect,
            Pawn host,
            CompGiantCockpit cockpit,
            bool isWorldTab,
            ref Vector2 scrollPos,
            ref float lastViewHeight)
        {
            bool canManage = host.Faction == Faction.OfPlayer;
            Rect outer = tabRect.ContractedBy(12f);
            GUI.BeginGroup(outer);
            TextAnchor prevAnchor = Text.Anchor;
            GameFont prevFont = Text.Font;
            Color prevColor = GUI.color;
            bool prevWrap = Text.WordWrap;
            try
            {
                DrawCargoHeaderBar(new Rect(0f, 0f, outer.width, 46f), host, cockpit, isWorldTab, canManage);

                float scrollTop = 54f;
                Rect scrollOut = new Rect(0f, scrollTop, outer.width, outer.height - scrollTop);
                Rect viewRect = new Rect(0f, 0f, outer.width - 16f, Mathf.Max(scrollOut.height, lastViewHeight));

                Widgets.BeginScrollView(scrollOut, ref scrollPos, viewRect);
                try
                {
                    float curY = 0f;
                    DrawCrewPoliciesSection(ref curY, viewRect.width, cockpit, canManage);
                    curY += 8f;
                    DrawInventorySection(
                        ref curY,
                        viewRect.width,
                        SafeTranslate("GCF_Provisions_SectionCargo", "Inventory"),
                        host,
                        host.inventory?.innerContainer,
                        cockpit,
                        isWorldTab,
                        canManage);

                    IReadOnlyList<Pawn> crew = cockpit.BoardedCrew;
                    bool hasAnyCrewItems = false;
                    for (int i = 0; i < crew.Count; i++)
                    {
                        Pawn member = crew[i];
                        if (member?.inventory?.innerContainer != null && member.inventory.innerContainer.Count > 0)
                        {
                            hasAnyCrewItems = true;
                            break;
                        }
                    }

                    if (hasAnyCrewItems)
                    {
                        for (int i = 0; i < crew.Count; i++)
                        {
                            Pawn member = crew[i];
                            ThingOwner<Thing> inv = member?.inventory?.innerContainer;
                            if (member == null || inv == null || inv.Count == 0)
                            {
                                continue;
                            }
                            curY += 8f;
                            Widgets.ListSeparator(ref curY, viewRect.width, member.LabelShortCap);
                            for (int t = inv.Count - 1; t >= 0; t--)
                            {
                                Thing item = inv[t];
                                if (item == null || item.Destroyed)
                                {
                                    continue;
                                }
                                DrawItemRow(
                                    new Rect(0f, curY, viewRect.width, ItemRowHeight),
                                    host,
                                    cockpit,
                                    item,
                                    isWorldTab,
                                    canManage);
                                curY += ItemRowHeight + 2f;
                            }
                        }
                    }

                    if (Event.current.type == EventType.Layout)
                    {
                        lastViewHeight = curY + 12f;
                    }
                }
                finally
                {
                    Widgets.EndScrollView();
                }
            }
            finally
            {
                Text.Anchor = prevAnchor;
                Text.Font = prevFont;
                GUI.color = prevColor;
                Text.WordWrap = prevWrap;
                GUI.EndGroup();
            }
        }

        private static void DrawCargoHeaderBar(Rect rect, Pawn host, CompGiantCockpit cockpit, bool isWorldTab, bool canManage)
        {
            GUI.DrawTexture(rect, GiantCockpitGizmoAssets.CardBgTex);
            Widgets.DrawBox(rect, 1);

            float usedKg = GiantCrewProvisionsUtility.GetGiantInventoryMassKg(host);
            float maxKg = Mathf.Max(0.1f, GiantCrewProvisionsUtility.GetGiantCargoCapacityKg(host));
            float fillPct = Mathf.Clamp01(usedKg / maxKg);

            float rightButtonsWidth = (!isWorldTab && canManage) ? 196f : 0f;
            float leftWidth = rect.width - rightButtonsWidth - 20f;

            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.MiddleLeft;
            GUI.color = usedKg > maxKg + GiantCrewProvisionsUtility.CargoMassToleranceKg ? ColorLibrary.RedReadable : Color.white;
            string massLabel = $"{SafeTranslate("Mass", "Mass")}: {usedKg:0.#} / {maxKg:0.#} kg";
            Widgets.Label(new Rect(rect.x + 10f, rect.y + 4f, leftWidth, 20f), massLabel);
            GUI.color = Color.white;

            Rect barRect = new Rect(rect.x + 10f, rect.y + 27f, leftWidth, 11f);
            GUI.DrawTexture(barRect, GiantCockpitGizmoAssets.BarBgTex);
            if (fillPct > 0.001f)
            {
                Texture2D fillTex = fillPct >= 0.999f
                    ? GiantCockpitGizmoAssets.BarDamagedFillTex
                    : GiantCockpitGizmoAssets.BarHpFillTex;
                GUI.DrawTexture(new Rect(barRect.x, barRect.y, barRect.width * fillPct, barRect.height), fillTex);
            }
            Widgets.DrawBox(barRect, 1);

            if (!isWorldTab && canManage)
            {
                Rect loadBtn = new Rect(rect.xMax - 190f, rect.y + 8f, 88f, 30f);
                Rect unloadBtn = new Rect(rect.xMax - 96f, rect.y + 8f, 88f, 30f);

                bool flightBlocked = cockpit.IsFlightStateBlockingBoardingOrDisembark(out _);
                if (!flightBlocked && host.Map != null)
                {
                    if (Widgets.ButtonText(loadBtn, SafeTranslate("GCF_Provisions_LoadBtn", "Load...")))
                    {
                        Find.WindowStack?.Add(new Dialog_LoadGiantProvisions(host));
                    }
                }
                else
                {
                    GUI.color = new Color(1f, 1f, 1f, 0.45f);
                    Widgets.ButtonText(loadBtn, SafeTranslate("GCF_Provisions_LoadBtn", "Load..."), active: false);
                    GUI.color = Color.white;
                }

                bool hasCargo = host.inventory?.innerContainer != null && host.inventory.innerContainer.Count > 0;
                if (hasCargo && !flightBlocked && host.Map != null)
                {
                    if (Widgets.ButtonText(unloadBtn, SafeTranslate("GCF_Provisions_DropAllBtn", "Unload All")))
                    {
                        GiantCrewProvisionsUtility.DropAllGiantCargoOnMap(host);
                        SoundDefOf.Standard_Drop?.PlayOneShot(new TargetInfo(host.Position, host.Map));
                    }
                }
                else
                {
                    GUI.color = new Color(1f, 1f, 1f, 0.45f);
                    Widgets.ButtonText(unloadBtn, SafeTranslate("GCF_Provisions_DropAllBtn", "Unload All"), active: false);
                    GUI.color = Color.white;
                }
            }
        }

        private static void DrawCrewPoliciesSection(ref float curY, float width, CompGiantCockpit cockpit, bool canManage)
        {
            Widgets.ListSeparator(ref curY, width, SafeTranslate("GCF_Provisions_SectionCrewPolicies", "Crew Policies"));

            IReadOnlyList<Pawn> crew = cockpit.BoardedCrew;
            if (crew.Count == 0)
            {
                Widgets.NoneLabel(ref curY, width);
                return;
            }

            for (int i = 0; i < crew.Count; i++)
            {
                Pawn member = crew[i];
                if (member == null || member.Dead)
                {
                    continue;
                }
                DrawCrewPolicyRow(new Rect(0f, curY, width, CrewRowHeight), member, canManage);
                curY += CrewRowHeight + 4f;
            }
        }

        private static void DrawCrewPolicyRow(Rect rect, Pawn pawn, bool canManage)
        {
            if (Mouse.IsOver(rect))
            {
                Widgets.DrawHighlight(rect);
            }

            Rect iconRect = new Rect(rect.x + 2f, rect.y + (rect.height - 28f) * 0.5f, 28f, 28f);
            Widgets.ThingIcon(iconRect, pawn);

            float nameWidth = 96f;
            Rect nameRect = new Rect(iconRect.xMax + 6f, rect.y + 2f, nameWidth, 18f);
            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.MiddleLeft;
            Text.WordWrap = false;
            Widgets.Label(nameRect, pawn.LabelShortCap.Truncate(nameWidth));
            Text.WordWrap = true;

            Need_Food foodNeed = pawn.needs?.food;
            Rect foodBarRect = new Rect(iconRect.xMax + 6f, rect.y + 22f, nameWidth - 6f, 9f);
            if (foodNeed != null)
            {
                float pct = Mathf.Clamp01(foodNeed.CurLevelPercentage);
                GUI.DrawTexture(foodBarRect, GiantCockpitGizmoAssets.BarBgTex);
                Texture2D foodFill = foodNeed.Starving
                    ? GiantCockpitGizmoAssets.BarSeveredFillTex
                    : ((int)foodNeed.CurCategory >= (int)HungerCategory.Hungry
                        ? GiantCockpitGizmoAssets.BarDamagedFillTex
                        : GiantCockpitGizmoAssets.BarHpFillTex);
                GUI.DrawTexture(new Rect(foodBarRect.x, foodBarRect.y, foodBarRect.width * pct, foodBarRect.height), foodFill);
                Widgets.DrawBox(foodBarRect, 1);
                if (Mouse.IsOver(foodBarRect))
                {
                    TooltipHandler.TipRegion(foodBarRect, $"{foodNeed.LabelCap}: {pct.ToStringPercent()}");
                }
            }

            float rightStart = nameRect.xMax + 8f;
            float availPolicyWidth = Mathf.Max(120f, rect.xMax - rightStart - 28f);
            float colWidth = (availPolicyWidth - 8f) * 0.5f;

            Rect foodPolicyRect = new Rect(rightStart, rect.y + 4f, colWidth, rect.height - 8f);
            Rect drugPolicyRect = new Rect(foodPolicyRect.xMax + 8f, rect.y + 4f, colWidth, rect.height - 8f);

            if (canManage && pawn.foodRestriction?.CurrentFoodPolicy != null && Current.Game?.foodRestrictionDatabase != null)
            {
                DrawFoodPolicyDropdown(foodPolicyRect, pawn);
            }

            if (canManage && pawn.drugs?.CurrentPolicy != null && Current.Game?.drugPolicyDatabase != null)
            {
                DrugPolicyUIUtility.DoAssignDrugPolicyButtons(drugPolicyRect, pawn);
            }

            Widgets.InfoCardButton(rect.xMax - 24f, rect.y + (rect.height - 24f) * 0.5f, pawn);
        }

        private static void DrawFoodPolicyDropdown(Rect rect, Pawn pawn)
        {
            FoodPolicy cur = pawn.foodRestriction.CurrentFoodPolicy;
            string label = cur?.label ?? string.Empty;
            Widgets.Dropdown(
                rect,
                pawn,
                p => p.foodRestriction?.CurrentFoodPolicy,
                GenerateFoodPolicyMenu,
                label.Truncate(rect.width - 12f),
                null,
                label,
                null,
                null,
                paintable: true);
        }

        private static IEnumerable<Widgets.DropdownMenuElement<FoodPolicy>> GenerateFoodPolicyMenu(Pawn pawn)
        {
            if (Current.Game?.foodRestrictionDatabase?.AllFoodRestrictions != null)
            {
                List<FoodPolicy> list = Current.Game.foodRestrictionDatabase.AllFoodRestrictions;
                for (int i = 0; i < list.Count; i++)
                {
                    FoodPolicy policy = list[i];
                    if (policy == null)
                    {
                        continue;
                    }
                    FoodPolicy captured = policy;
                    yield return new Widgets.DropdownMenuElement<FoodPolicy>
                    {
                        option = new FloatMenuOption(captured.label, delegate
                        {
                            if (pawn?.foodRestriction != null)
                            {
                                pawn.foodRestriction.CurrentFoodPolicy = captured;
                            }
                        }),
                        payload = captured
                    };
                }
            }

            yield return new Widgets.DropdownMenuElement<FoodPolicy>
            {
                option = new FloatMenuOption($"{"AssignTabEdit".Translate()}...", delegate
                {
                    Find.WindowStack?.Add(new Dialog_ManageFoodPolicies(pawn?.foodRestriction?.CurrentFoodPolicy));
                })
            };
        }

        private static void DrawInventorySection(
            ref float curY,
            float width,
            string sectionTitle,
            Pawn host,
            ThingOwner<Thing> container,
            CompGiantCockpit cockpit,
            bool isWorldTab,
            bool canManage)
        {
            Widgets.ListSeparator(ref curY, width, sectionTitle);
            if (container == null || container.Count == 0)
            {
                Widgets.NoneLabel(ref curY, width);
                return;
            }

            for (int i = container.Count - 1; i >= 0; i--)
            {
                Thing item = container[i];
                if (item == null || item.Destroyed)
                {
                    continue;
                }
                DrawItemRow(new Rect(0f, curY, width, ItemRowHeight), host, cockpit, item, isWorldTab, canManage);
                curY += ItemRowHeight + 2f;
            }
        }

        private static void DrawItemRow(
            Rect rect,
            Pawn host,
            CompGiantCockpit cockpit,
            Thing item,
            bool isWorldTab,
            bool canManage)
        {
            if (Mouse.IsOver(rect))
            {
                Widgets.DrawHighlight(rect);
            }

            float rightCursor = rect.xMax;

            rightCursor -= 24f;
            Widgets.InfoCardButton(rightCursor, rect.y + (rect.height - 24f) * 0.5f, item);

            if (canManage)
            {
                rightCursor -= 26f;
                Rect actionIconRect = new Rect(rightCursor, rect.y + (rect.height - 24f) * 0.5f, 24f, 24f);
                if (!isWorldTab)
                {
                    bool blocked = cockpit.IsFlightStateBlockingBoardingOrDisembark(out _);
                    if (!blocked && Widgets.ButtonImage(actionIconRect, TexButton.Drop))
                    {
                        TryHandleMapDropClick(host, item);
                    }
                }
                else
                {
                    if (Widgets.ButtonImage(actionIconRect, CaravanThingsTabUtility.AbandonButtonTex))
                    {
                        ConfirmAbandonWorldItem(item);
                    }
                }

                if (item.IngestibleNow && cockpit.CrewCount > 0)
                {
                    rightCursor -= 68f;
                    Rect consumeBtn = new Rect(rightCursor, rect.y + 3f, 64f, rect.height - 6f);
                    if (Widgets.ButtonText(consumeBtn, SafeTranslate("GCF_Provisions_ConsumeBtn", "Consume")))
                    {
                        OpenCrewConsumeMenu(cockpit, item);
                    }
                }
            }

            rightCursor -= 62f;
            Rect massRect = new Rect(rightCursor, rect.y, 58f, rect.height);
            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.MiddleRight;
            GUI.color = TransferableOneWayWidget.ItemMassColor;
            float totalMass = item.stackCount * item.GetStatValue(StatDefOf.Mass);
            Widgets.Label(massRect, totalMass.ToStringMass());
            GUI.color = Color.white;

            Rect iconRect = new Rect(rect.x + 4f, rect.y + (rect.height - 26f) * 0.5f, 26f, 26f);
            Widgets.ThingIcon(iconRect, item);

            float labelWidth = Mathf.Max(60f, rightCursor - iconRect.xMax - 8f);
            Rect labelRect = new Rect(iconRect.xMax + 6f, rect.y, labelWidth, rect.height);
            Text.Anchor = TextAnchor.MiddleLeft;
            Text.WordWrap = false;
            Widgets.Label(labelRect, item.LabelCap.Truncate(labelWidth));
            Text.WordWrap = true;
            Text.Anchor = TextAnchor.UpperLeft;
        }

        private static void TryHandleMapDropClick(Pawn host, Thing item)
        {
            if (host == null || item == null || item.Destroyed)
            {
                return;
            }
            if (item.stackCount > 1 && (Event.current.shift || Event.current.button == 1))
            {
                Find.WindowStack?.Add(new Dialog_Slider(
                    val => $"{item.LabelNoCount} x{val}",
                    1,
                    item.stackCount,
                    count =>
                    {
                        if (GiantCrewProvisionsUtility.TryDropProvisionOnMap(host, item, count, out _))
                        {
                            SoundDefOf.Standard_Drop?.PlayOneShot(new TargetInfo(host.Position, host.Map));
                        }
                    },
                    item.stackCount));
                return;
            }
            if (GiantCrewProvisionsUtility.TryDropProvisionOnMap(host, item, item.stackCount, out _))
            {
                SoundDefOf.Standard_Drop?.PlayOneShot(new TargetInfo(host.Position, host.Map));
            }
        }

        private static void ConfirmAbandonWorldItem(Thing item)
        {
            if (item == null || item.Destroyed)
            {
                return;
            }
            ThingOwner owner = item.holdingOwner;
            if (owner == null)
            {
                return;
            }
            string confirmText = "ConfirmAbandonItemDialog".CanTranslate()
                ? "ConfirmAbandonItemDialog".Translate(item.Label).ToString()
                : string.Format(SafeTranslate("GCF_Provisions_ConfirmAbandon", "Abandon {0}?"), item.Label);
            Find.WindowStack?.Add(Dialog_MessageBox.CreateConfirmation(confirmText, delegate
            {
                if (!item.Destroyed && owner.Contains(item))
                {
                    owner.Remove(item);
                    item.Destroy();
                }
            }, destructive: true));
        }

        private static void OpenCrewConsumeMenu(CompGiantCockpit cockpit, Thing item)
        {
            if (cockpit == null || item == null || item.Destroyed)
            {
                return;
            }

            IReadOnlyList<Pawn> crew = cockpit.BoardedCrew;
            var options = new List<FloatMenuOption>(crew.Count);
            for (int i = 0; i < crew.Count; i++)
            {
                Pawn member = crew[i];
                if (member == null || member.Dead)
                {
                    continue;
                }
                Pawn capturedMember = member;
                string foodStat = member.needs?.food != null
                    ? $" ({member.needs.food.CurLevelPercentage.ToStringPercent()})"
                    : string.Empty;
                if (GiantCrewProvisionsUtility.CanPawnManuallyConsume(member, item, out string reason))
                {
                    options.Add(new FloatMenuOption($"{member.LabelShortCap}{foodStat}", delegate
                    {
                        if (GiantCrewProvisionsUtility.TryManualConsume(capturedMember, item))
                        {
                            SoundDefOf.Tick_High?.PlayOneShotOnCamera();
                        }
                    }));
                }
                else
                {
                    string suffix = !string.IsNullOrEmpty(reason) ? $": {reason}" : string.Empty;
                    options.Add(new FloatMenuOption($"{member.LabelShortCap}{suffix}", null));
                }
            }

            if (options.Count > 0)
            {
                Find.WindowStack?.Add(new FloatMenu(options));
            }
        }

        internal static string SafeTranslate(string key, string fallback)
        {
            return LanguageDatabase.activeLanguage != null && key.CanTranslate()
                ? key.Translate().ToString()
                : fallback;
        }
    }

    public class Dialog_LoadGiantProvisions : Window
    {
        private readonly Pawn hostGiant;
        private readonly List<TransferableOneWay> transferables = new List<TransferableOneWay>();
        private TransferableOneWayWidget itemsWidget;

        public override Vector2 InitialSize => new Vector2(880f, 640f);

        public Dialog_LoadGiantProvisions(Pawn hostGiant)
        {
            this.hostGiant = hostGiant;
            forcePause = true;
            absorbInputAroundWindow = true;
            doCloseX = true;
            closeOnCancel = true;
            closeOnClickedOutside = false;
        }

        public override void PostOpen()
        {
            base.PostOpen();
            BuildTransferables();
        }

        private void BuildTransferables()
        {
            transferables.Clear();
            Map map = hostGiant?.Map;
            if (map == null)
            {
                return;
            }

            List<Thing> allHaulables = map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver);
            for (int i = 0; i < allHaulables.Count; i++)
            {
                Thing t = allHaulables[i];
                if (t == null || !t.Spawned || t.Destroyed || t is Pawn || t is Corpse)
                {
                    continue;
                }
                if (t.IsForbidden(Faction.OfPlayer) && !map.IsPlayerHome)
                {
                    continue;
                }
                if (!map.areaManager.Home[t.Position] && t.IsInAnyStorage() == false && t.IsForbidden(Faction.OfPlayer))
                {
                    continue;
                }
                TransferableOneWay existing = TransferableUtility.TransferableMatching(
                    t,
                    transferables,
                    TransferAsOneMode.PodsOrCaravanPacking);
                if (existing == null)
                {
                    existing = new TransferableOneWay();
                    transferables.Add(existing);
                }
                existing.things.Add(t);
            }

            itemsWidget = new TransferableOneWayWidget(
                transferables,
                null,
                null,
                string.Empty,
                drawMass: true,
                IgnorePawnsInventoryMode.IgnoreIfAssignedToUnload,
                includePawnsMassInMassUsage: false,
                availableMassGetter: () => Mathf.Max(0f, GiantCrewProvisionsUtility.GetGiantFreeSpaceKg(hostGiant) - CalculateSelectedMassKg()),
                extraHeaderSpace: 0f,
                ignoreSpawnedCorpseGearAndInventoryMass: true,
                tile: map.Tile,
                drawMarketValue: true,
                drawEquippedWeapon: false,
                drawNutritionEatenPerDay: false,
                drawMechEnergy: false,
                drawItemNutrition: true,
                drawForagedFoodPerDay: false,
                drawDaysUntilRot: true);
        }

        private float CalculateSelectedMassKg()
        {
            float sum = 0f;
            for (int i = 0; i < transferables.Count; i++)
            {
                TransferableOneWay tr = transferables[i];
                if (tr != null && tr.CountToTransfer > 0 && tr.HasAnyThing)
                {
                    sum += tr.CountToTransfer * tr.AnyThing.GetStatValue(StatDefOf.Mass);
                }
            }
            return sum;
        }

        public override void DoWindowContents(Rect inRect)
        {
            if (hostGiant == null || hostGiant.Destroyed || hostGiant.Dead || !hostGiant.Spawned)
            {
                Close();
                return;
            }

            float usedKg = GiantCrewProvisionsUtility.GetGiantInventoryMassKg(hostGiant);
            float selectedKg = CalculateSelectedMassKg();
            float maxKg = GiantCrewProvisionsUtility.GetGiantCargoCapacityKg(hostGiant);
            float totalAfterLoad = usedKg + selectedKg;

            Rect headerRect = new Rect(inRect.x, inRect.y, inRect.width, 32f);
            Text.Font = GameFont.Medium;
            Text.Anchor = TextAnchor.MiddleLeft;
            Widgets.Label(new Rect(headerRect.x, headerRect.y, headerRect.width * 0.55f, 32f), hostGiant.LabelShortCap);

            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.MiddleRight;
            GUI.color = totalAfterLoad > maxKg + GiantCrewProvisionsUtility.CargoMassToleranceKg ? ColorLibrary.RedReadable : Color.white;
            Widgets.Label(
                new Rect(headerRect.x + headerRect.width * 0.55f, headerRect.y, headerRect.width * 0.45f - 28f, 32f),
                $"{GiantProvisionsTabDrawer.SafeTranslate("Mass", "Mass")}: {totalAfterLoad:0.#} / {maxKg:0.#} kg");
            GUI.color = Color.white;
            Text.Anchor = TextAnchor.UpperLeft;

            float bottomHeight = 46f;
            float mainTop = headerRect.yMax + 8f;
            Rect widgetRect = new Rect(inRect.x, mainTop, inRect.width, inRect.height - mainTop - bottomHeight - 6f);
            if (itemsWidget != null)
            {
                Widgets.BeginGroup(widgetRect);
                try
                {
                    itemsWidget.OnGUI(widgetRect.AtZero());
                }
                finally
                {
                    Widgets.EndGroup();
                }
            }

            float btnWidth = 150f;
            float btnHeight = 38f;
            float centerX = inRect.x + inRect.width * 0.5f;
            Rect cancelRect = new Rect(centerX - btnWidth - 8f, inRect.yMax - btnHeight, btnWidth, btnHeight);
            Rect acceptRect = new Rect(centerX + 8f, inRect.yMax - btnHeight, btnWidth, btnHeight);

            if (Widgets.ButtonText(cancelRect, "CancelButton".Translate()))
            {
                Close();
                return;
            }

            if (Widgets.ButtonText(acceptRect, "AcceptButton".Translate()))
            {
                if (TryDispatchLoadJobs())
                {
                    SoundDefOf.Tick_High?.PlayOneShotOnCamera();
                    Close();
                }
            }
        }

        private bool TryDispatchLoadJobs()
        {
            float freeKg = GiantCrewProvisionsUtility.GetGiantFreeSpaceKg(hostGiant);
            float selectedKg = CalculateSelectedMassKg();
            if (selectedKg <= 0.0001f)
            {
                bool anyZeroMassSelected = false;
                for (int i = 0; i < transferables.Count; i++)
                {
                    if (transferables[i]?.CountToTransfer > 0)
                    {
                        anyZeroMassSelected = true;
                        break;
                    }
                }
                if (!anyZeroMassSelected)
                {
                    return true;
                }
            }

            if (selectedKg > freeKg + GiantCrewProvisionsUtility.CargoMassToleranceKg)
            {
                string msg = "TooBigTransportersMassUsage".CanTranslate()
                    ? "TooBigTransportersMassUsage".Translate().ToString()
                    : GiantProvisionsTabDrawer.SafeTranslate("GCF_Provisions_TooHeavy", "Too heavy");
                Messages.Message(msg, MessageTypeDefOf.RejectInput, historical: false);
                return false;
            }

            Map map = hostGiant.Map;
            if (map == null)
            {
                return false;
            }

            var haulers = new List<Pawn>();
            IReadOnlyList<Pawn> mapPawns = map.mapPawns?.FreeColonistsSpawned;
            if (mapPawns != null)
            {
                for (int i = 0; i < mapPawns.Count; i++)
                {
                    Pawn p = mapPawns[i];
                    if (p == null || p.Dead || p.Downed || p.InMentalState || p.carryTracker == null)
                    {
                        continue;
                    }
                    if (p.WorkTagIsDisabled(WorkTags.ManualDumb | WorkTags.Hauling))
                    {
                        continue;
                    }
                    if (!GiantHullInteractionUtility.CanPawnReachGiantHull(p, hostGiant))
                    {
                        continue;
                    }
                    haulers.Add(p);
                }
            }

            if (haulers.Count == 0)
            {
                string noHauler = GiantProvisionsTabDrawer.SafeTranslate(
                    "GCF_FloatMenu_NoEligibleColonists",
                    "No reachable colonist available");
                Messages.Message(noHauler, hostGiant, MessageTypeDefOf.RejectInput, historical: false);
                return false;
            }

            IntVec3 giantPos = hostGiant.Position;
            haulers.Sort((a, b) => (a.Position - giantPos).LengthHorizontalSquared.CompareTo((b.Position - giantPos).LengthHorizontalSquared));

            var haulerAssignedFirstJob = new HashSet<Pawn>();
            int cursor = 0;
            int dispatchedCount = 0;

            for (int i = 0; i < transferables.Count; i++)
            {
                TransferableOneWay tr = transferables[i];
                if (tr == null || tr.CountToTransfer <= 0 || tr.things == null)
                {
                    continue;
                }

                int remaining = tr.CountToTransfer;
                for (int t = 0; t < tr.things.Count && remaining > 0; t++)
                {
                    Thing item = tr.things[t];
                    if (item == null || !item.Spawned || item.Destroyed)
                    {
                        continue;
                    }

                    int takeFromStack = Mathf.Min(remaining, item.stackCount);
                    Pawn chosenHauler = null;
                    for (int attempt = 0; attempt < haulers.Count; attempt++)
                    {
                        Pawn candidate = haulers[(cursor + attempt) % haulers.Count];
                        if (candidate.CanReach(item, PathEndMode.ClosestTouch, Danger.Deadly))
                        {
                            chosenHauler = candidate;
                            cursor = (cursor + attempt + 1) % haulers.Count;
                            break;
                        }
                    }

                    if (chosenHauler == null)
                    {
                        continue;
                    }

                    item.SetForbidden(value: false, warnOnFail: false);
                    bool enqueue = haulerAssignedFirstJob.Contains(chosenHauler);
                    if (JobDriver_LoadGiantInventory.TryGiveLoadJob(chosenHauler, item, hostGiant, takeFromStack, enqueueIfBusy: enqueue))
                    {
                        haulerAssignedFirstJob.Add(chosenHauler);
                        remaining -= takeFromStack;
                        dispatchedCount++;
                    }
                }
            }

            return dispatchedCount > 0;
        }
    }
}
