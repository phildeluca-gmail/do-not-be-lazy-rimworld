using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;
using DoNotBeLazy.Components;
using DoNotBeLazy.Utility;
using DoNotBeLazy.Core;
// UnityEngine has its own Logger and this file needs UnityEngine for Vector3
using Logger = DoNotBeLazy.Core.Logger;

namespace DoNotBeLazy.Patches
{
    // Postfixes on the two float menu builders in FloatMenuMakerMap.
    // Confirmed against the actual game DLL for this version
    // (1.5.9214.33606) via reflection rather than guessed - there is no
    // GetOptions method on FloatMenuMakerMap in this build. The real
    // entry points are:
    //
    //   ChoicesAtFor(Vector3, Pawn, bool)        - exactly 1 pawn selected
    //   ChoicesAtForMultiSelect(Vector3, List<Pawn>)  - 2+ pawns selected
    //
    // Both are patched. The single-pawn one just wraps its pawn in a
    // one-element list and hands off to the same builder, so the
    // eligibility scan lives in exactly one place.
    //
    // clickPos is a world-space Vector3, not a cell or thing - vanilla
    // resolves it internally and we don't have access to that. We convert
    // to a cell ourselves and look at what's there to decide which
    // sweep-eligible WorkGiverDefs apply, rather than trying to pull a
    // WorkGiverDef back out of the FloatMenuOptions vanilla already built
    // (they don't carry one anywhere accessible).
    public static class FloatMenuPatch
    {
        // Hauling/Construction/Cleaning/Mining/Growing per architecture doc
        // section 2's examples. PlantCutting added separately from Growing -
        // cutting/chopping plants (PlantsCut) is its own WorkTypeDef, not
        // part of Growing, and was missing entirely (clicking an
        // already-marked-for-cutting plant did nothing). Workstation bills
        // aren't listed by name here - any WorkGiverDef whose Worker is
        // WorkGiver_DoBill qualifies regardless of WorkTypeDef, since
        // there's one per crafting station and hardcoding them all would
        // break against mod/DLC additions.
        private static readonly HashSet<string> SupportedWorkTypeDefNames = new HashSet<string>
        {
            "Hauling",
            "Construction",
            "Cleaning",
            "Mining",
            "Growing",
            "PlantCutting",
            // Art added 2026-11-18 ("Do those.") so PaintFloor (scanCells)
            // gets a sweep; also admits PaintBuilding and RemovePaint*.
            // Art bills (DoBill, sculpting) stay on the WorkGiver_DoBill
            // path in IsSweepEligible, which returns before this set.
            "Art",
            // Firefighting is a special case - FightFires is
            // directOrderable:false so IsSweepEligible short-circuits on
            // FireCompat.IsFirefighting before this set is ever consulted.
            // Listed anyway so the supported set reads as the real answer to
            // "what work types does this mod sweep".
            "Firefighter",
        };

        // CookFillHopper (workType Hauling, vanilla defName) matches on any
        // food item near a hopper that needs fuel - right-clicking food or
        // drugs was offering "* fill food hoppers", an obscure mechanic
        // nobody was asking for in that context. Everything else under
        // Hauling is still fine; this one def just doesn't belong.
        //
        // DeliverResourcesToFrames/Blueprints (workType Hauling) are exact
        // duplicates of ConstructDeliverResourcesToFrames/Blueprints
        // (workType Construction) - same giverClass, registered twice so
        // whichever work priority is higher governs it. Excluding the
        // Hauling-tagged copies specifically, by defName, rather than
        // deduping by giverClass generally: giverClass is NOT a safe
        // uniqueness key across the whole WorkGiverDef set - all ~19
        // workstation bill types (cooking, smithing, tailoring, art,
        // stonecutting, everything) share the single giverClass
        // WorkGiver_DoBill, so a giverClass-based dedup was silently
        // collapsing every workstation type down to just one. Fixed by
        // reverting to this narrow, explicit denylist instead.
        //
        // 2026-12-06: the two Hauling copies are NO LONGER excluded. A pawn
        // with Construction disabled but Hauling enabled (warcasket wearers)
        // is refused by the Construction copy yet accepted by the Hauling
        // copy, and the exclusion left such a selection with no deliver entry.
        // Both copies are offered and DropDuplicateLabels merges them into one
        // entry: pawns the Construction copy accepts keep it, the rest of the
        // selection that the Hauling copy accepts take the Hauling copy.
        private static readonly HashSet<string> ExcludedDefNames = new HashSet<string>
        {
            "CookFillHopper",
        };

        // Built once on first right-click instead of walking the whole
        // DefDatabase every time the menu opens. def.Worker instantiates the
        // worker, so doing it per click on a 200-def modlist is wasted work.
        private static List<WorkGiverDef> eligibleDefs;

        // ceiling on the greyed-out "why not" entries. Three is enough to
        // explain a click; thirty would be a wall of grey nobody reads.
        private const int MaxFeedbackOptions = 3;

        // Throttle for PawnExceptionCaught below - same shape as
        // SweepManager's per-pawn throttles (MapComponentTickExceptionQuietTicks
        // / GiveJobFailedQuietTicks). Added 2026-09-27 per user order: "yes,
        // fix the right-click menu gap too" (architecture doc section 22).
        // One right-click walks the same pawn through every eligible
        // WorkGiverDef, so an unthrottled log here would repeat once per def
        // rather than once per pawn per click. Internal, not private -
        // VehicleMenuPatch's AnyoneCanAct shares the same gap and reuses this
        // rather than keeping a second copy.
        private const int PawnExceptionQuietTicks = 250;
        private static readonly Dictionary<Pawn, int> pawnExceptionLogExpiry = new Dictionary<Pawn, int>();

        internal static void PawnExceptionCaught(Pawn pawn, string where, Exception ex)
        {
            int now = Find.TickManager.TicksGame;
            if (pawnExceptionLogExpiry.TryGetValue(pawn, out int expiry) && now < expiry)
            {
                return;
            }

            pawnExceptionLogExpiry[pawn] = now + PawnExceptionQuietTicks;
            Logger.Warning($"{Logger.Who(pawn)}: exception in {where} while building the float menu - {pawn.LabelShort} excluded from this option, rest of the group still considered: {ex}");
        }

        // 1 pawn selected
        [HarmonyPatch(typeof(FloatMenuMakerMap), nameof(FloatMenuMakerMap.ChoicesAtFor))]
        public static class SingleSelect
        {
            public static void Postfix(Vector3 clickPos, Pawn pawn, List<FloatMenuOption> __result)
            {
                if (pawn == null)
                {
                    return;
                }
                AddSweepOptions(clickPos, new List<Pawn> { pawn }, __result, false);
            }
        }

        // 2+ pawns selected
        [HarmonyPatch(typeof(FloatMenuMakerMap), nameof(FloatMenuMakerMap.ChoicesAtForMultiSelect))]
        public static class MultiSelect
        {
            public static void Postfix(Vector3 clickPos, List<Pawn> pawns, List<FloatMenuOption> __result)
            {
                AddSweepOptions(clickPos, pawns, __result, true);
            }
        }

        // Whole body is wrapped - an exception escaping a float menu postfix
        // takes the right-click menu down for every other mod in the chain
        // too (Achtung patches the same area). Better to silently lose our
        // * entries than to break the menu.
        //
        // internal rather than private: VehicleMenuPatch calls this from
        // Vehicle Framework's own menu constructor, which is the only way
        // any * option reaches a group right-click on a vehicle.
        internal static void AddSweepOptions(Vector3 clickPos, List<Pawn> pawns, List<FloatMenuOption> options, bool multiSelect)
        {
            if (pawns == null || pawns.Count == 0 || options == null)
            {
                return;
            }

            try
            {
                Build(clickPos, pawns, options, multiSelect);
            }
            catch (Exception e)
            {
                Logger.Error("float menu postfix blew up, skipping sweep options: " + e);
            }
        }

        private static void Build(Vector3 clickPos, List<Pawn> pawns, List<FloatMenuOption> options, bool multiSelect)
        {
            // A right-click on a drafted selection is a move order, not a
            // work order, and appending anything at all breaks it: vanilla
            // auto-executes a float menu whose options are all autoTakeable
            // (that is how a drafted right-click moves a pawn with no menu),
            // and our entries are never autoTakeable. Since CanSweep rejects
            // drafted pawns anyway, every entry we'd add here is a greyed-out
            // one - we were trading the move order for a line of grey text.
            //
            // All drafted, not any: a mixed selection still holds pawns that
            // can genuinely sweep, and vanilla wasn't going to auto-take for
            // that selection either.
            if (AllDrafted(pawns))
            {
                return;
            }

            // what vanilla had already put in the menu before we touched it.
            // If this is zero on the multi-select path, the menu was going to
            // be empty - and an empty multi-select menu is what lets the
            // squad move happen (TryMakeMultiSelectFloatMenu returns false).
            // Adding even one option suppresses that move, so if we do add
            // one we owe the player a way to move. See MoveHereOption.
            int vanillaOptionCount = options.Count;

            // don't trust pawns[0] to be spawned - caravan/world pawns can
            // sit in a selection and their Map is null
            Map map = null;
            foreach (Pawn p in pawns)
            {
                if (p != null && p.Spawned && p.Map != null)
                {
                    map = p.Map;
                    break;
                }
            }
            if (map == null)
            {
                return;
            }

            IntVec3 cell = clickPos.ToIntVec3();
            if (!cell.InBounds(map))
            {
                return;
            }

            // not early-returning when this is empty - scanCells defs (sow
            // crops) target the clicked cell itself, which is normally
            // empty by definition
            List<Thing> thingsHere = cell.GetThingList(map);

            // GrowerSow/GrowerHarvest are both scanCells (target the cell
            // itself, not a Thing on it) and neither checks for fire - a
            // burning farm tile with a scorched-but-still-mature plant on
            // it, or one already burnt down to bare ground, still passes
            // HasJobOnCell. So a burning cell still suppresses every other
            // sweep type rather than special-casing each WorkGiverDef.
            //
            // It used to bail on the whole click. Now it flips to
            // firefighting-only instead: "cannot group-select to put out
            // fires" was the exact thing that early return made impossible.
            bool fireHere = false;
            foreach (Thing thing in thingsHere)
            {
                if (thing is Fire)
                {
                    fireHere = true;
                    break;
                }
            }

            // disabled "here's why you can't" entries, collected as we go
            // and appended after the real options so they sort last
            var feedback = new List<FloatMenuOption>();
            // one record per * entry added by the loop below, for the duplicate-label pass after it
            var sweepEntries = new List<SweepEntry>();

            foreach (WorkGiverDef def in EligibleDefs())
            {
                // burning cell -> firefighting and nothing else; anywhere
                // else -> everything except firefighting, since there's no
                // fire to fight
                if (fireHere != FireCompat.IsFirefighting(def))
                {
                    continue;
                }

                // OPEN ITEM 5, closed 2026-09-05 on an explicit order.
                // Reported as: right-clicking a crematorium offers
                // "* operate on humanlikes" and "* operate on animals",
                // with no corpse anywhere near it.
                //
                // IsSweepEligible accepts ANY WorkGiver_DoBill regardless of
                // work type, deliberately - there is one per crafting
                // station and hardcoding them breaks against mods and DLC.
                // The cost is that DoBillsMedicalHumanOperation and
                // DoBillsMedicalAnimalOperation come along too, and every
                // test downstream asked only "is this thing a potential bill
                // giver", which a crematorium certainly is.
                //
                // WorkGiver_DoBill.ThingIsUsableBillGiver is vanilla's own
                // per-def answer - it reads fixedBillGiverDefs,
                // billGiversAllHumanlikes, billGiversAllHumanlikesCorpses
                // and the mechanoid flag. Verified public instance on
                // WorkGiver_DoBill in this build by reflection over
                // lib\Assembly-CSharp.dll, not remembered. A crematorium
                // fails it for the surgery defs and passes it for its own,
                // which is exactly the distinction that was missing.
                // Corpse-harvest fix, dnbl-architecture.md section 19,
                // ordered 2026-09-28 ("2 build all") - reverses the
                // 2026-08-17 "leave as-is" decision recorded there. A
                // DoBill def whose fixedBillGiverDefs names exactly one
                // ThingDef can only ever pass DefCanUseAnyBillGiverHere by
                // clicking that table; clicking a corpse now looks for a
                // usable instance of that one table within the sweep
                // radius instead, so it can still be offered.
                Thing corpseBillGiver = FindFixedBillGiverNearCorpse(def, thingsHere, cell, map);
                if (!DefCanUseAnyBillGiverHere(def, thingsHere) && corpseBillGiver == null)
                {
                    continue;
                }

                List<Pawn> eligiblePawns = EligiblePawns(pawns, map, def, out string removedNote);
                if (eligiblePawns.Count == 0)
                {
                    // used to just continue here, which is how "Hauling is
                    // priority 0" and "the pawn is drafted" came out as
                    // silent nothing - the whole point of the greyed-out
                    // entries was to stop that
                    if (CoveredByEnabledCopy(sweepEntries, def, false))
                    {
                        // 2026-12-06 (section 59a): an earlier def already
                        // offers this label enabled, and DropDuplicateLabels
                        // would drop this greyed copy anyway - it must not
                        // take one of the MaxFeedbackOptions slots first
                        NoteOptionOff(def, cell, pawns, "left off", "the same entry is already offered enabled by another def");
                    }
                    else if (WantsSomethingHere(def, thingsHere, fireHere) && feedback.Count >= MaxFeedbackOptions)
                    {
                        NoteOptionOff(def, cell, pawns, "left off", "too many greyed entries already shown (cap " + MaxFeedbackOptions + ")");
                    }
                    else if (feedback.Count < MaxFeedbackOptions && WantsSomethingHere(def, thingsHere, fireHere))
                    {
                        string why = FirstRefusal(pawns, map, def, out Pawn refused);

                        // Ordered 2026-09-05 alongside open item 5: do not
                        // draw a "why not" line for work the selection can
                        // NEVER do. A brawler will never do research and a
                        // pawn with Doctor disabled will never operate - no
                        // priority change alters either, so the line is pure
                        // noise on every right-click. An unassigned work
                        // type still gets its entry, because that one IS
                        // actionable. See PawnValidator.Hopeless.
                        if (why != null && !AllHopeless(pawns, map, def))
                        {
                            AddFeedback(feedback, sweepEntries, def, refused.LabelShort, why);
                            NoteOptionOff(def, cell, pawns, "greyed", refused.LabelShort + ": " + why);
                        }
                        else if (why != null)
                        {
                            NoteOptionOff(def, cell, pawns, "left off", "no selected pawn can ever do it (" + refused.LabelShort + ": " + why + ")");
                        }
                    }
                    continue;
                }

                var scanner = (WorkGiver_Scanner)def.Worker;

                // Try the corpse-harvest redirect first - same shape as
                // FindTargetWithJob's own DoBill check (JobFailReason
                // cleared, HasJobOnThing asked, forced:true) but against
                // the one Thing found near the corpse rather than walking
                // thingsHere. Falls through to the ordinary scan below
                // when there's no corpse here, no such def, or the table
                // found refuses everyone anyway.
                LocalTargetInfo target = corpseBillGiver != null
                    ? FindTargetOnFixedBillGiver(eligiblePawns, scanner, corpseBillGiver)
                    : LocalTargetInfo.Invalid;
                string failReason = null;
                Thing failThing = null;
                if (!target.IsValid)
                {
                    target = FindTargetWithJob(eligiblePawns, def, scanner, cell, thingsHere, out failReason, out failThing);
                }

                // MENU IS THE CELL, AND ONLY THE CELL. Ordered 2026-09-04:
                // "what appears in the menu should ONLY be the jobs in that
                // cell". Two radius probes used to run here and both are
                // gone:
                //
                // - THE FALLBACK (cleaning only, ordered 2026-08-30) added an
                //   entry the click had not earned - click a filthy floor,
                //   be offered the snow a few tiles over. Repealed by the
                //   same order: an unearned entry is exactly what "only the
                //   jobs in that cell" excludes.
                // - THE GATE (five work types, 2026-09-02) asked the radius
                //   whether an earned entry would find anything before
                //   offering it. That was the open item 6 fix.
                //
                // The known cost of removing the gate is that open item 6
                // comes back: `* Haul general things until done` can be
                // offered on a tile whose radius holds nothing, and the
                // sweep then starts and immediately finds nothing. The
                // 2026-09-03 log has that shape. Accepted deliberately in
                // exchange for a menu that costs one cell question per def
                // and says exactly what the cell can do.
                //
                // The full scan still happens, unchanged, at BeginSweep -
                // after the player picks an option, never before.
                if (!target.IsValid)
                {
                    if (failReason != null && CoveredByEnabledCopy(sweepEntries, def, false))
                    {
                        NoteOptionOff(def, cell, pawns, "left off", "the same entry is already offered enabled by another def: " + failReason);
                    }
                    else if (failReason != null && feedback.Count < MaxFeedbackOptions)
                    {
                        AddFeedback(feedback, sweepEntries, def, failThing?.LabelShort, failReason);
                        NoteOptionOff(def, cell, pawns, "greyed", (failThing?.LabelShort ?? "target") + ": " + failReason);
                    }
                    else if (failReason != null)
                    {
                        NoteOptionOff(def, cell, pawns, "left off", "too many greyed entries already shown (cap " + MaxFeedbackOptions + "): " + failReason);
                    }
                    else if (silentRefusalNote != null)
                    {
                        // Q54: no reason from vanilla; log it so the option
                        // never vanishes without a line.
                        NoteOptionOff(def, cell, pawns, "left off - vanilla refused silently", silentRefusalNote);
                    }
                    continue;
                }

                // Something under the cursor was refused even though the
                // sweep is on offer. Still reachable with the fallback gone:
                // FindTargetWithJob walks every thing on the cell and returns
                // the first that takes a job, so a second thing on the same
                // tile can have been refused on the way past. Say so anyway -
                // "I clicked the firefoam and they cleaned everything except
                // the firefoam" is exactly the report this is here to
                // prevent.
                if (failReason != null && feedback.Count < MaxFeedbackOptions && !CoveredByEnabledCopy(sweepEntries, def, true))
                {
                    AddFeedback(feedback, sweepEntries, def, failThing?.LabelShort, failReason);
                    NoteOptionOff(def, cell, pawns, "greyed (option itself is on offer)", (failThing?.LabelShort ?? "a thing here") + ": " + failReason);
                }

                // One WorkGiverDef can serve more than one player order -
                // PlantsCut is "cut plants" AND "chop wood" - and def.label
                // can only ever say one of them. Ask the clicked thing what
                // was actually ordered; PlantCompat returns null for
                // everything else, which is every other work type. This is
                // also the text CompDnblCargo.CompInspectStringExtra shows a
                // paused pawn ("Returns to: ...") - DescribeSweepOrder is the
                // one place this wording is built, so the two never drift.
                string orderKind = PlantCompat.LabelFor(target.Thing);
                string label = DescribeSweepOrder(def, orderKind);

                WorkGiverDef capturedDef = def;
                LocalTargetInfo capturedTarget = target;
                Map capturedMap = map;
                // The order's action takes the pawn list as a parameter so
                // DropDuplicateLabels can run it for a subset of pawns when
                // two copies of the same giver are merged into one entry
                // (2026-12-06, architecture doc section 59a).
                Action<List<Pawn>> runOrder = orderPawns =>
                    {
                        SweepManager mgr = capturedMap.GetComponent<SweepManager>();
                        if (mgr == null)
                        {
                            Logger.Warning("no SweepManager on map, sweep ignored");
                            return;
                        }

                        // Read here, and nowhere deeper - this lambda runs
                        // synchronously on the click, inside the same live
                        // GUI event vanilla's own queue-vs-replace check
                        // uses (Pawn_JobTracker.TryTakeOrderedJob).
                        // KeyBindingDefOf.QueueOrder.IsDownEvent answers
                        // false once that event is gone, which is true
                        // everywhere else BeginSweep's call chain runs (the
                        // tick pass, a job-ended callback). Verified
                        // 2026-09-20 against lib\Assembly-CSharp.dll.
                        // Architecture section 16.
                        //
                        // 2026-10-02: only the click's own event may say
                        // "queue". KeyBindingDef.IsDownEvent ends with
                        // `return IsDown`, which is Input.GetKey - the
                        // physical key, not this click - so a held or stuck
                        // Shift that the click event does not carry turned a
                        // plain click into a queued order (Panna's smelt
                        // order, 19:14:50, said "queued behind 1 order").
                        // Read the event alone, and write what was read.
                        //
                        // Reverted the same day: by the time this action
                        // runs the click event is already Used, so an
                        // event-only read can never see the key and every
                        // order became REPLACE. Vanilla's IsDownEvent falls
                        // back to the physical key (IsDown) for exactly
                        // this reason, so the decision is vanilla's own
                        // read again; the line below records both the event
                        // modifiers and the physical state so a disagreement
                        // (the Panna smelt order) is visible.
                        bool queueOrder = KeyBindingDefOf.QueueOrder.IsDownEvent;
                        string keys = Logger.Keys();
                        if (removedNote != null)
                        {
                            Logger.Message($"order click: * {capturedDef.defName}: {removedNote}");
                        }
                        Logger.Order($"order click: * {capturedDef.defName} on {capturedTarget} for {orderPawns.Count} pawn(s) - {keys}; "
                            + $"game's own read (IsDownEvent, includes the physical key) = {queueOrder}; decision: {(queueOrder ? "QUEUE behind each pawn's current order" : "REPLACE each pawn's current order")}");
                        SweepManager.LastClickKeys = keys;
                        try
                        {
                            mgr.BeginSweep(orderPawns, capturedTarget, capturedDef, queueOrder);
                        }
                        finally
                        {
                            SweepManager.LastClickKeys = null;
                        }
                    };
                List<Pawn> capturedPawns = eligiblePawns;
                var sweepOption = new FloatMenuOption("* " + label, () => runOrder(capturedPawns), MenuOptionPriority.Low);
                options.Add(sweepOption);
                sweepEntries.Add(new SweepEntry { Option = sweepOption, Def = def, Key = "* " + label, Enabled = true, Pawns = capturedPawns, Run = runOrder });
            }

            DropDuplicateLabels(sweepEntries, options, feedback, pawns, cell);
            options.AddRange(feedback);

            // eating off a burning tile is the same bad idea as everything
            // else on it
            if (!fireHere)
            {
                AddConsumeOption(pawns, map, thingsHere, options);
            }

            // We only owe a move order when we are the reason the menu is
            // opening at all. Single-select already gets vanilla's own
            // "Go here"; ChoicesAtForMultiSelect never builds one, so on that
            // path an empty-turned-non-empty list means we just swallowed the
            // player's squad move.
            if (multiSelect && vanillaOptionCount == 0 && options.Count > 0)
            {
                FloatMenuOption move = MoveHereOption(pawns, map, cell);
                if (move != null)
                {
                    options.Insert(0, move);
                }
            }
        }

        private static bool AllDrafted(List<Pawn> pawns)
        {
            foreach (Pawn p in pawns)
            {
                if (p != null && !p.Drafted)
                {
                    return false;
                }
            }

            return true;
        }

        // "Move here" for a multi-select menu that only exists because we put
        // something in it. Reproduces vanilla's squad move rather than
        // approximating it: BestOrderedGotoDestNear is the same destination
        // picker FloatMenuMakerMap.GotoLocationOption uses, and it is what
        // spreads a group across neighbouring cells instead of stacking them
        // all on the one that was clicked. PawnGotoAction is public static in
        // this build (checked by reflection on Assembly-CSharp, along with
        // BestOrderedGotoDestNear's three-argument shape).
        //
        // GoHere priority sorts this above our own Low entries, so the move
        // is the first thing in the menu - which is where a player who was
        // trying to move expects it.
        private static FloatMenuOption MoveHereOption(List<Pawn> pawns, Map map, IntVec3 cell)
        {
            // Resolved now rather than in the closure: an option offering a
            // move that no selected pawn can make is worse than no option.
            var movers = new List<Pawn>();
            foreach (Pawn p in pawns)
            {
                if (p == null || !p.Spawned || p.Map != map || p.Downed)
                {
                    continue;
                }

                // Wrapped 2026-09-27 - same gap as EligiblePawns etc.
                // (architecture doc section 22): CanReach is a real
                // pathfinding call and can throw on a bad map/mod
                // interaction, same risk class as the four named loops. On
                // exception this pawn just doesn't get a move order; the
                // rest of the group still does.
                try
                {
                    // Danger.Deadly to match vanilla's goto check - a manual
                    // move order is allowed to walk somewhere dangerous
                    if (p.CanReach(cell, PathEndMode.OnCell, Danger.Deadly))
                    {
                        movers.Add(p);
                    }
                }
                catch (Exception ex)
                {
                    PawnExceptionCaught(p, "MoveHereOption", ex);
                }
            }

            if (movers.Count == 0)
            {
                return null;
            }

            return new FloatMenuOption(
                "Move here",
                () =>
                {
                    foreach (Pawn p in movers)
                    {
                        // Wrapped 2026-09-27, same order and same gap as
                        // ConsumeAll (architecture doc section 22): an
                        // unhandled exception issuing one mover's goto used
                        // to abort the rest of the group's move order too.
                        // Not throttled - fires at most once per pawn per
                        // click, same as ConsumeAll's guard.
                        try
                        {
                            IntVec3 dest = RCellFinder.BestOrderedGotoDestNear(cell, p, null);
                            FloatMenuMakerMap.PawnGotoAction(cell, p, dest);
                        }
                        catch (Exception ex)
                        {
                            Logger.Warning($"{Logger.Who(p)}: exception issuing the move-here order - {p.LabelShort} skipped, rest of the group still tried: {ex}");
                        }
                    }
                },
                MenuOptionPriority.GoHere);
        }

        // The words the player sees for a sweep: "Cook simple meals until
        // done", "Chop wood until done", "Operate the scanner until it
        // finds something". orderKind is SweepOrder.OrderKind (null for
        // everything but a PlantCompat order) - the same value stored on
        // the order at BeginAreaSweep, so calling this again later with
        // order.OrderKind reproduces the exact text the menu entry showed.
        // Section 20: also used for the "Returns to:" inspect line on a
        // paused pawn, added 2026-09-27, so that line can never say
        // something the menu itself didn't offer.
        public static string DescribeSweepOrder(WorkGiverDef def, string orderKind)
        {
            string label = orderKind ?? (def.label.NullOrEmpty() ? def.defName : def.label.CapitalizeFirst());

            // "until done" is wrong for a scanner and would be read as
            // "until the scan bar fills" - there is no bar. The order
            // ends on a find, so the option says which ending it means.
            string ending = ScannerCompat.IsScannerWork(def)
                ? " until it finds something"
                : " until done";

            return label + ending;
        }

        // Greyed-out entry explaining why a sweep isn't on offer. Vanilla
        // does exactly this in AddJobGiverWorkOrders - a null action makes
        // the option unclickable, and Disabled greys it. Worth the noise:
        // "I ordered a haul and nothing happened" has cost two sessions
        // now, and both times the answer was a stockpile filter that
        // vanilla could have told us about all along.
        //
        // Reason text comes from JobFailReason, so it's the game's own
        // wording, already translated.
        // Q54, 2026-11-15, ordered ("q54 yes"): one log line each time a *
        // option is greyed or left off the menu, with the reason. The menu is
        // rebuilt many times per right-click, so a line is written once per
        // distinct (pawn set, cell, option, kind, reason) and then not again
        // for OptionOffQuietSeconds of real time; never per frame.
        private const float OptionOffQuietSeconds = 5f;
        private static readonly Dictionary<int, float> optionOffLogged = new Dictionary<int, float>();

        private static void NoteOptionOff(WorkGiverDef def, IntVec3 cell, List<Pawn> pawns, string kind, string reason)
        {
            try
            {
                // Cheap check first: an int key, nothing allocated when throttled.
                int key = def.shortHash;
                key = key * 31 + cell.x * 7919 + cell.z;
                key = key * 31 + kind.GetHashCode();
                key = key * 31 + reason.GetHashCode();
                int idSum = 0, idXor = 0;
                foreach (Pawn p in pawns)
                {
                    if (p != null) { idSum += p.thingIDNumber; idXor ^= p.thingIDNumber * 16777619; }
                }

                key = key * 31 + idSum;
                key = key * 31 + idXor;
                float now = UnityEngine.Time.realtimeSinceStartup;
                if (optionOffLogged.TryGetValue(key, out float until) && now < until)
                {
                    return;
                }

                if (optionOffLogged.Count > 200)
                {
                    optionOffLogged.Clear();
                }

                optionOffLogged[key] = now + OptionOffQuietSeconds;
                var names = new List<string>();
                foreach (Pawn p in pawns)
                {
                    if (p != null && names.Count < 6) names.Add(p.LabelShort);
                }

                Logger.Message($"menu: * {(def.label.NullOrEmpty() ? def.defName : def.label)} at {cell} {kind} for {pawns.Count} pawn(s) ({string.Join(", ", names.ToArray())}{(pawns.Count > names.Count ? ", ..." : "")}) - {reason}");
            }
            catch (Exception)
            {
            }
        }

        private class SweepEntry
        {
            public FloatMenuOption Option;
            public WorkGiverDef Def;
            public string Key;
            public bool Enabled;
            public bool Handled;
            public List<Pawn> Pawns;
            public Action<List<Pawn>> Run;
        }

        private static void AddFeedback(List<FloatMenuOption> feedback, List<SweepEntry> entries, WorkGiverDef def, string subject, string reason)
        {
            FloatMenuOption o = DisabledOption(def, subject, reason);
            feedback.Add(o);
            entries.Add(new SweepEntry { Option = o, Def = def, Key = "* " + (def.label.NullOrEmpty() ? def.defName : def.label.CapitalizeFirst()) + " until done", Enabled = false });
        }

        // 2026-11-25: two WorkGiverDefs from different mods can show the same
        // label on one click (Vanilla Expanded Framework's Art-work-type
        // "deliver resources to blueprints" next to vanilla's Construction
        // one; "Art" is supported for floor painting). Keep one def per label:
        // an enabled entry beats a greyed one, among enabled the first stays,
        // among greyed the def whose work type most selected pawns have.
        // Only OTHER defs are dropped - the kept def's own greyed "something
        // here was refused although the option is on offer" entry shares its
        // label by design and stays. No allocation unless a duplicate exists;
        // runs per menu build, the log goes through NoteOptionOff's throttle.
        private static void DropDuplicateLabels(List<SweepEntry> entries, List<FloatMenuOption> options, List<FloatMenuOption> feedback, List<Pawn> pawns, IntVec3 cell)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                SweepEntry first = entries[i];
                if (first.Handled)
                {
                    continue;
                }

                bool otherDef = false;
                for (int j = i + 1; j < entries.Count; j++)
                {
                    SweepEntry e = entries[j];
                    if (e.Key == first.Key)
                    {
                        e.Handled = true;
                        if (e.Def != first.Def) otherDef = true;
                    }
                }
                if (!otherDef)
                {
                    continue;
                }

                SweepEntry keep = null;
                for (int j = i; j < entries.Count; j++)
                {
                    SweepEntry e = entries[j];
                    if (e.Key != first.Key || !e.Enabled) continue;
                    // a Hauling-tagged copy is only the keeper when no other
                    // enabled copy exists (2026-12-06)
                    if (keep == null || (IsHaulingDef(keep.Def) && !IsHaulingDef(e.Def))) keep = e;
                }
                if (keep != null)
                {
                    MergeEnabledCopies(entries, keep, options, i);
                }
                if (keep == null)
                {
                    int best = -1;
                    for (int j = i; j < entries.Count; j++)
                    {
                        SweepEntry e = entries[j];
                        if (e.Key != first.Key) continue;
                        int have = 0;
                        foreach (Pawn p in pawns)
                        {
                            try
                            {
                                if (p?.workSettings != null && e.Def.workType != null && p.workSettings.WorkIsActive(e.Def.workType)) have++;
                            }
                            catch (Exception) { }
                        }
                        if (have > best) { best = have; keep = e; }
                    }
                }

                for (int j = i; j < entries.Count; j++)
                {
                    SweepEntry e = entries[j];
                    if (e.Key != first.Key || e.Def == keep.Def) continue;
                    options.Remove(e.Option);
                    feedback.Remove(e.Option);
                    NoteOptionOff(e.Def, cell, pawns, "dropped as duplicate label", e.Key + " also offered by " + keep.Def.defName + (keep.Enabled ? " (enabled)" : " (greyed)") + "; dropped " + e.Def.defName);
                }
            }
        }

        private static bool IsHaulingDef(WorkGiverDef def)
        {
            return def.workType != null && def.workType.defName == "Hauling";
        }

        // 2026-12-06 (section 59a). True when an enabled entry of ANOTHER def
        // with the label AddFeedback would give this def is already in the
        // list, and DropDuplicateLabels would keep that entry over this one.
        // Against a greyed def any enabled copy wins; when this def is itself
        // enabled (its "refused although on offer" entry), a non-Hauling copy
        // wins and a Hauling copy wins only over another Hauling copy, the
        // keeper rule in DropDuplicateLabels. Such an entry would be dropped later,
        // so it must not take a MaxFeedbackOptions slot now. Allocates one
        // string, and only on the greyed path.
        private static bool CoveredByEnabledCopy(List<SweepEntry> entries, WorkGiverDef def, bool defEnabled)
        {
            if (entries.Count == 0)
            {
                return false;
            }

            string key = "* " + (def.label.NullOrEmpty() ? def.defName : def.label.CapitalizeFirst()) + " until done";
            bool hauling = IsHaulingDef(def);
            foreach (SweepEntry e in entries)
            {
                if (e.Enabled && e.Def != def && e.Key == key && (!defEnabled || hauling || !IsHaulingDef(e.Def)))
                {
                    return true;
                }
            }

            return false;
        }

        // 2026-12-06 (architecture section 59a). Two enabled copies of one
        // order (Construction and Hauling "deliver resources", the Art copy)
        // may each accept pawns the other refuses. One entry is shown; pawns
        // the keeper accepts stay on the keeper, every other selected pawn
        // that another enabled copy accepts is ordered through that copy.
        // Each copy becomes its own sweep order on its own pawn subset - one
        // order holds one WorkGiverDef, so a mixed group is a few orders
        // started by the single click. Replaces keep.Option in place.
        private static void MergeEnabledCopies(List<SweepEntry> entries, SweepEntry keep, List<FloatMenuOption> options, int from)
        {
            List<KeyValuePair<SweepEntry, List<Pawn>>> extra = null;
            var claimed = new HashSet<Pawn>(keep.Pawns);
            for (int j = from; j < entries.Count; j++)
            {
                SweepEntry e = entries[j];
                if (e == keep || e.Key != keep.Key || !e.Enabled || e.Def == keep.Def || e.Pawns == null || e.Run == null)
                {
                    continue;
                }

                var subset = new List<Pawn>();
                foreach (Pawn p in e.Pawns)
                {
                    if (claimed.Add(p)) subset.Add(p);
                }

                if (subset.Count > 0)
                {
                    if (extra == null) extra = new List<KeyValuePair<SweepEntry, List<Pawn>>>();
                    extra.Add(new KeyValuePair<SweepEntry, List<Pawn>>(e, subset));
                }
            }

            if (extra == null || keep.Run == null)
            {
                return;
            }

            var parts = new List<KeyValuePair<WorkGiverDef, List<Pawn>>>();
            parts.Add(new KeyValuePair<WorkGiverDef, List<Pawn>>(keep.Def, keep.Pawns));
            foreach (var kv in extra)
            {
                parts.Add(new KeyValuePair<WorkGiverDef, List<Pawn>>(kv.Key.Def, kv.Value));
            }

            var runs = new List<Action<List<Pawn>>> { keep.Run };
            foreach (var kv in extra) runs.Add(kv.Key.Run);

            // one summary line per click, naming which copy each pawn uses
            string summary = null;
            try
            {
                var bits = new List<string>();
                foreach (var part in parts)
                {
                    var names = new List<string>();
                    foreach (Pawn p in part.Value) names.Add(p.LabelShort);
                    bits.Add(part.Key.defName + " (" + part.Key.workType?.defName + "): " + string.Join(", ", names.ToArray()));
                }

                summary = string.Join("; ", bits.ToArray());
            }
            catch (Exception)
            {
                summary = "(names unavailable)";
            }

            var partList = parts;
            var runList = runs;
            string label = keep.Key;
            var merged = new FloatMenuOption(
                label,
                () =>
                {
                    Logger.Order($"order click: {label} is a mixed group - one order per copy: {summary}");
                    for (int k = 0; k < partList.Count; k++)
                    {
                        try
                        {
                            runList[k](partList[k].Value);
                        }
                        catch (Exception ex)
                        {
                            Logger.Warning($"{label}: starting the {partList[k].Key.defName} part failed - the other parts are still started: {ex}");
                        }
                    }
                },
                MenuOptionPriority.Low);

            int idx = options.IndexOf(keep.Option);
            if (idx >= 0)
            {
                options[idx] = merged;
            }
            else
            {
                options.Add(merged);
            }

            keep.Option = merged;
        }

        private static FloatMenuOption DisabledOption(WorkGiverDef def, string subject, string reason)
        {
            string label = def.label.NullOrEmpty() ? def.defName : def.label.CapitalizeFirst();
            // subject is the thing that refused for target-side entries and
            // the pawn that refused for pawn-side ones
            string what = subject.NullOrEmpty() ? "" : subject + ": ";

            return new FloatMenuOption(
                "* " + label + " until done - " + what + reason,
                null,
                MenuOptionPriority.Low)
            {
                Disabled = true,
            };
        }

        // Eating/drugs aren't WorkGiver-based at all - there's no WorkGiverDef
        // for "ingest", it's a separate system (JobDefOf.Ingest), so this
        // doesn't go through SweepManager or the eligibleDefs loop above.
        // One dose/meal per eligible pawn, issued directly and immediately -
        // not an ongoing sweep. Mirrors what right-clicking "Eat/Smoke/Snort
        // X" does for a single pawn in vanilla, just fanned out to the whole
        // selection. Deliberately ignores Drafted (you can manually order a
        // drafted pawn to eat/take a combat drug in vanilla too) and doesn't
        // check hunger level (a manual order works regardless of need, same
        // as vanilla).
        //
        // When nobody selected qualifies, the option used to simply not be
        // drawn - "nobody here can eat this" and "the mod is broken" looked
        // identical, which cost half an hour on 2026-09-19. Ordered that
        // day, verbatim: "Yes, please show." Same mechanism and style as the
        // greyed sweep entries (architecture doc decision 4.1, 2026-09-13) -
        // see DisabledConsumeOption. Does NOT look inside a container or a
        // vehicle's cargo for something else to offer - rejected the same
        // day: "No this opens problems like loading a transport pod and
        // having things eat from the pod. Makes for confusing loads."
        // FindIngestibleThing still scans only the clicked cell.
        private static void AddConsumeOption(List<Pawn> pawns, Map map, List<Thing> thingsHere, List<FloatMenuOption> options)
        {
            Thing ingestible = FindIngestibleThing(thingsHere);
            if (ingestible == null)
            {
                return;
            }

            var canEat = new List<Pawn>();
            var refusalCounts = new Dictionary<string, int>();
            foreach (Pawn pawn in pawns)
            {
                if (pawn == null || pawn.Map != map)
                {
                    continue;
                }

                // Wrapped 2026-09-27, same order and same gap as
                // EligiblePawns above (architecture doc section 22). On
                // exception this pawn is left out of both the "can eat" list
                // and the refusal tally - the rest of the group is still
                // tallied and the Consume option still offered to them.
                string refusal;
                try
                {
                    refusal = ConsumeRefusalReason(pawn, ingestible);
                }
                catch (Exception ex)
                {
                    PawnExceptionCaught(pawn, "AddConsumeOption", ex);
                    continue;
                }

                if (refusal == null)
                {
                    canEat.Add(pawn);
                }
                else
                {
                    refusalCounts.TryGetValue(refusal, out int seen);
                    refusalCounts[refusal] = seen + 1;
                }
            }

            string commandFormat = ingestible.def.ingestible.ingestCommandString;
            string label = commandFormat.NullOrEmpty()
                ? "Consume " + ingestible.LabelShort
                : string.Format(commandFormat, ingestible.LabelShort);

            if (canEat.Count == 0)
            {
                options.Add(DisabledConsumeOption(label, SummarizeConsumeRefusal(refusalCounts, pawns.Count)));
                return;
            }

            Thing capturedThing = ingestible;
            options.Add(new FloatMenuOption(
                "* " + label,
                () => ConsumeAll(canEat, capturedThing),
                MenuOptionPriority.Low));
        }

        // The reason across the whole selection, when nobody can eat it: the
        // one reason if every pawn who has one shares it (the user's own
        // example - "everyone is a Teetotaler"), the most common one if a
        // clear majority share it, or the user's own catch-all - "nobody is
        // able" - when the reasons genuinely differ. Not asked to pick one
        // specific rule beyond that; this is the judgement call the order
        // asked for.
        private static string SummarizeConsumeRefusal(Dictionary<string, int> refusalCounts, int selectionCount)
        {
            if (refusalCounts.Count == 0)
            {
                return "nobody here is able to";
            }

            string best = null;
            int bestCount = 0;
            foreach (KeyValuePair<string, int> pair in refusalCounts)
            {
                if (pair.Value > bestCount)
                {
                    best = pair.Key;
                    bestCount = pair.Value;
                }
            }

            return bestCount * 2 > selectionCount ? best : "nobody here is able to";
        }

        // Same mechanism and style as DisabledOption above - architecture
        // doc decision 4.1: a null action plus Disabled = true greys the
        // entry, MenuOptionPriority.Low keeps it below any real option, and
        // the reason follows a dash. No WorkGiverDef here (Consume isn't a
        // WorkGiver order) and no "until done" - Consume is a one-shot
        // order, not an ongoing sweep, so that wording doesn't apply.
        private static FloatMenuOption DisabledConsumeOption(string label, string reason)
        {
            return new FloatMenuOption(
                "* " + label + " - " + reason,
                null,
                MenuOptionPriority.Low)
            {
                Disabled = true,
            };
        }

        private static Thing FindIngestibleThing(List<Thing> thingsHere)
        {
            foreach (Thing thing in thingsHere)
            {
                if (thing?.def?.ingestible != null && thing.def.ingestible.showIngestFloatOption)
                {
                    return thing;
                }
            }
            return null;
        }

        // Returns null when the pawn can consume the thing, otherwise the
        // reason why not, in the same plain-English style DisabledOption
        // already uses for the sweep options.
        //
        // Checked against RimWorld.FoodUtility.WillEat, decompiled from
        // lib\Assembly-CSharp.dll on 2026-09-19 rather than remembered: the
        // food-policy check
        // (foodRestriction.GetCurrentRespectedRestriction(pawn).Allows(thing))
        // is named here explicitly because it is the user's own example
        // wording ("the food policy forbids it"). Everything else WillEat
        // checks - species diet, preferability, baby restrictions, a royal
        // title's dining rules - is folded into one generic reason instead
        // of a reason each, since none of those were named and guessing
        // their wording risks being wrong.
        private static string ConsumeRefusalReason(Pawn pawn, Thing thing)
        {
            if (pawn.Dead)
            {
                return "is dead";
            }
            if (pawn.Downed)
            {
                return "is downed";
            }
            if (pawn.InMentalState)
            {
                return "is having a mental break";
            }
            if (pawn.RaceProps == null || !pawn.RaceProps.Humanlike)
            {
                return "can't eat";
            }

            // WillEat is a food-appetite check (preferability/nutrition) and
            // rejects pure drugs outright - a smokeleaf joint or wake-up
            // isn't "food", so every drug was failing this and only
            // unrelated Hauling-category options were left to show. Route
            // drugs through their own, much simpler check instead.
            if (thing.def.ingestible.drugCategory != DrugCategory.None)
            {
                // vanilla *does* let you force-feed a Teetotaler a drug (see
                // the "forced to take drugs" thought - it's allowed, just
                // gives a mood hit) but skip them here rather than force it
                bool isTeetotaler = pawn.story?.traits != null && pawn.story.traits.HasTrait(TraitDefOf.DrugDesire, -1);
                return isTeetotaler ? "is a Teetotaler" : null;
            }

            if (pawn.foodRestriction != null && !pawn.IsMutant && !pawn.DevelopmentalStage.Baby())
            {
                FoodPolicy respected = pawn.foodRestriction.GetCurrentRespectedRestriction(pawn);
                if (respected != null && !respected.Allows(thing))
                {
                    return "the food policy forbids it";
                }
            }

            return FoodUtility.WillEat(pawn, thing, pawn) ? null : "is unable to eat it";
        }

        // one dose each, taken directly from the clicked stack - not looped
        // like an area sweep, and not tracked by SweepManager (nothing to
        // interrupt or chain, the job either succeeds or it doesn't)
        private static void ConsumeAll(List<Pawn> pawns, Thing thing)
        {
            Logger.Order($"order click: Consume {thing.LabelShort} for {pawns.Count} pawn(s) - {Logger.Keys()}");
            foreach (Pawn pawn in pawns)
            {
                if (thing.Destroyed || thing.stackCount <= 0)
                {
                    break;
                }

                // Wrapped per-pawn 2026-09-27 per user order: "Don't end all
                // pawn's activities because one pawn stopped." TryTakeOrderedJob
                // can throw (SweepManager.GiveJob exists to catch the same
                // call reentrantly) - unguarded here, one pawn's exception
                // used to stop the rest of the group from being handed the
                // consume job too.
                try
                {
                    float nutrition = thing.GetStatValue(StatDefOf.Nutrition);
                    Job job = JobMaker.MakeJob(JobDefOf.Ingest, thing);
                    job.count = Mathf.Clamp(FoodUtility.WillIngestStackCountOf(pawn, thing.def, nutrition), 1, thing.stackCount);
                    pawn.jobs.TryTakeOrderedJob(job, JobTag.Misc);
                }
                catch (Exception ex)
                {
                    Logger.Warning($"{Logger.Who(pawn)}: exception starting the consume job on {thing.LabelShort} - {pawn.LabelShort} skipped, rest of the group still tried: {ex}");
                }
            }
        }

        private static List<WorkGiverDef> EligibleDefs()
        {
            if (eligibleDefs != null)
            {
                return eligibleDefs;
            }

            eligibleDefs = new List<WorkGiverDef>();
            foreach (WorkGiverDef def in DefDatabase<WorkGiverDef>.AllDefsListForReading)
            {
                // a broken mod def can throw straight out of the Worker
                // getter - don't let one bad def kill the whole list
                try
                {
                    if (IsSweepEligible(def))
                    {
                        eligibleDefs.Add(def);
                    }
                }
                catch (Exception e)
                {
                    Logger.Warning($"skipping WorkGiverDef {def?.defName}: {e.Message}");
                }
            }

            return eligibleDefs;
        }

        private static bool IsSweepEligible(WorkGiverDef def)
        {
            if (def == null || ExcludedDefNames.Contains(def.defName))
            {
                return false;
            }
            // Pick Up And Haul's own def would now open the same sweep the
            // vanilla haul entry does, so it is dropped rather than shown
            // twice. Only when PUAH is installed - see PuahCompat.
            if (PuahCompat.IsRedundantEntry(def))
            {
                return false;
            }
            // firefighting jumps the directOrderable check below - it's the
            // one non-orderable def we deliberately want, see FireCompat
            if (FireCompat.IsFirefighting(def))
            {
                return def.Worker is WorkGiver_Scanner;
            }
            // directOrderable defaults true and is only set false on defs
            // vanilla deliberately keeps out of the player's hands - e.g.
            // FightFires (emergency-only, auto-taken by any idle pawn
            // regardless of orders; that's why there's no vanilla "put out
            // fire" menu option either). Respecting this generally is safer
            // than denylisting each one we happen to trip over.
            if (!def.directOrderable)
            {
                return false;
            }
            if (!(def.Worker is WorkGiver_Scanner scanner))
            {
                return false;
            }
            if (scanner is WorkGiver_DoBill)
            {
                return true;
            }
            // The two scanners are workType Research, which is deliberately
            // not in the supported set - adding it would drag the research
            // bench in with them, and a research bench has no "until done"
            // to sweep toward. Matched by worker class instead, same as
            // WorkGiver_DoBill above. See ScannerCompat.
            if (ScannerCompat.IsScannerWork(def))
            {
                return true;
            }
            return def.workType != null && SupportedWorkTypeDefNames.Contains(def.workType.defName);
        }

        // 2026-12-06, order 159.3a (architecture section 62). Vanilla's own menu
        // pass runs inside ChoicesAtFor with FloatMenuMakerMap.makingFor set
        // to the pawn, and several WorkGivers write their JobFailReason only
        // then (WorkGiver_ConstructDeliverResources writes "missing
        // materials" only when makingFor == pawn). Our postfix runs after
        // ChoicesAtFor has put makingFor back to null, so every such refusal
        // looked silent.
        //
        // The yes/no answer still comes from the plain probe (makingFor
        // unset), because that is how the sweep itself asks (TaskScanner,
        // SweepManager JobOnThing). With makingFor set, vanilla answers a
        // different question: ResourceDeliverJobFor carries on past a missing
        // material and can find a job for a later one that the plain path
        // never reaches, WorkGiver_DoBill ignores its ingredient-search
        // cooldown, and NormalMaxDanger becomes Deadly. Offering the option
        // on that answer would start a sweep that finds nothing. So
        // makingFor is set only for a second probe, run only when the plain
        // one refused without any reason, to collect vanilla's reason. If
        // that second probe says yes, the pair is remembered for the silent
        // refusal line. The previous makingFor is put back in finally.
        private static bool ProbeHasJobOnThing(WorkGiver_Scanner scanner, Pawn pawn, Thing thing)
        {
            if (scanner.HasJobOnThing(pawn, thing, true))
            {
                return true;
            }

            if (JobFailReason.HaveReason || JobFailReason.Silent)
            {
                return false;
            }

            Pawn previous = FloatMenuMakerMap.makingFor;
            FloatMenuMakerMap.makingFor = pawn;
            try
            {
                if (scanner.HasJobOnThing(pawn, thing, true))
                {
                    // a job here would carry no reason; drop anything the
                    // yes path left behind
                    JobFailReason.Clear();
                    menuOnlyAccepts.Add(PairKey(thing, pawn));
                }
            }
            finally
            {
                FloatMenuMakerMap.makingFor = previous;
            }

            return false;
        }

        // Thing/pawn pairs the plain probe refused but the makingFor probe
        // accepted. Cleared at the start of each FindTargetWithJob. Main
        // thread only.
        private static readonly HashSet<long> menuOnlyAccepts = new HashSet<long>();

        private static long PairKey(Thing thing, Pawn pawn)
        {
            return ((long)thing.thingIDNumber << 32) | (uint)pawn.thingIDNumber;
        }

        // Q54: set by FindTargetWithJob when a scoped target was refused with
        // no JobFailReason; the menu builder logs it. Main thread only.
        private static string silentRefusalNote;

        // Explains a silent refusal: the thing, then for up to 6 of the pawns
        // that refused it, forbidden / CanReach / CanReserve. Runs once per
        // option per click, only on the path where the option would vanish.
        private static string DescribeSilentRefusal(Thing thing, List<Pawn> refusedBy)
        {
            try
            {
                var sb = new System.Text.StringBuilder();
                sb.Append("vanilla refused silently: ").Append(thing.LabelShort).Append(" (").Append(thing.GetType().Name).Append(")");

                if (thing is Blueprint bp)
                {
                    sb.Append(" needs ").Append(CostText(bp.TotalMaterialCost()));
                }
                else if (thing is Frame fr)
                {
                    sb.Append(" needs ").Append(CostText(fr.TotalMaterialCost()));
                    sb.Append("; frame IsCompleted=").Append(fr.IsCompleted());
                }

                sb.Append("; reservations on target: ").Append(DescribeReservations(thing));

                sb.Append("; refused by ").Append(refusedBy.Count).Append(" pawn(s)");
                int shown = 0;
                foreach (Pawn p in refusedBy)
                {
                    if (shown++ >= 6)
                    {
                        sb.Append("; ...");
                        break;
                    }

                    sb.Append("; ").Append(p.LabelShort)
                        .Append(" forbidden=").Append(thing.IsForbidden(p))
                        .Append(" canReach=").Append(p.CanReach(thing, PathEndMode.Touch, Danger.Deadly))
                        .Append(" canReserve=").Append(p.CanReserve(thing));

                    if (thing is Blueprint || thing is Frame)
                    {
                        Thing blocker = GenConstruct.FirstBlockingThing(thing, p);
                        sb.Append(" blockingThing=").Append(blocker == null ? "none" : blocker.LabelShort + " " + blocker.GetType().Name + " at " + blocker.Position);

                        if (p.Spawned)
                        {
                            sb.Append(" onlyHaulReservations=").Append(p.Map.reservationManager.OnlyReservationsForJobDef(thing, JobDefOf.HaulToContainer));
                        }

                        sb.Append(" ideoMembersCanBuild=").Append(p.Ideo == null ? "no ideo" : p.Ideo.MembersCanBuild(thing).ToString());
                    }

                    // ProbeHasJobOnThing: the plain probe refused; with
                    // makingFor set, vanilla's menu path either accepted
                    // (the plain path would find nothing to do) or refused
                    // too. Neither wrote a JobFailReason, or this refusal
                    // would have been greyed rather than logged here.
                    sb.Append(" menuPathAccepts=").Append(menuOnlyAccepts.Contains(PairKey(thing, p)));
                }

                sb.Append("; jobFailReason=none for every pawn listed");

                return sb.ToString();
            }
            catch (Exception ex)
            {
                return "vanilla refused silently (detail failed: " + ex.GetType().Name + ")";
            }
        }

        // Who holds a reservation on the target and with which job def.
        // Read-only walk of the map's reservation list; once per refusal
        // per click, never per tick.
        private static string DescribeReservations(Thing thing)
        {
            if (thing.Map == null)
            {
                return "no map";
            }

            var parts = new List<string>();
            foreach (ReservationManager.Reservation r in thing.Map.reservationManager.ReservationsReadOnly)
            {
                if (r.Target == thing)
                {
                    parts.Add((r.Claimant == null ? "null" : r.Claimant.LabelShort) + " (" + (r.Job == null ? "no job" : r.Job.def.defName) + ")");
                }
            }

            return parts.Count == 0 ? "none" : string.Join(", ", parts.ToArray());
        }

        private static string CostText(List<ThingDefCountClass> cost)
        {
            if (cost == null || cost.Count == 0)
            {
                return "nothing";
            }

            var parts = new List<string>();
            foreach (ThingDefCountClass c in cost)
            {
                parts.Add(c.count + " " + c.thingDef.defName);
            }

            return string.Join(", ", parts.ToArray());
        }

        // vanilla only shows the base option when some selected pawn can
        // actually do the job on the clicked target - mirror that here so
        // the * option only shows up where the normal one would have.
        // scanCells defs (e.g. GrowerSow - sow crops) have no Thing to
        // check: the target IS the clicked cell itself, empty or not, so
        // that branch runs regardless of what's in thingsHere.
        //
        // forced:true throughout - this is a manually-issued player order,
        // same as vanilla's own float-menu building. WorkGiver_GrowerSow's
        // JobOnCell threads forced straight into its reservation check
        // (ignoreOtherReservations), so leaving it false was silently
        // failing sow/harvest on perfectly valid cells.
        //
        // failReason/failThing come back set when no target was found but
        // some WorkGiver had something to say about why - that's what the
        // greyed-out feedback entries are built from. Only filled in for
        // the scanThings branch: a cell-scanned def refusing an ordinary
        // empty tile is the normal case, not an error worth reporting, and
        // "* Sow until done - not a growing zone" on every click of bare
        // ground would be pure noise.
        private static LocalTargetInfo FindTargetWithJob(List<Pawn> pawns, WorkGiverDef def, WorkGiver_Scanner scanner, IntVec3 cell, List<Thing> thingsHere, out string failReason, out Thing failThing)
        {
            failReason = null;
            failThing = null;
            silentRefusalNote = null;
            menuOnlyAccepts.Clear();

            if (def.scanCells)
            {
                foreach (Pawn pawn in pawns)
                {
                    try
                    {
                        // sow-only zone gates (allow sow, hydroponics power)
                        // that live in ExtraRequirements and never run here
                        if (!GrowerCompat.SowSettingsAllow(scanner, cell, pawn.Map))
                        {
                            continue;
                        }

                        // clears WorkGiver_Grower's shared static so the
                        // wanted plant is recomputed for the clicked cell -
                        // without it the menu shows or hides the option based
                        // on whatever unrelated scan ran last
                        GrowerCompat.ResetWantedPlantDef(scanner);

                        if (scanner.HasJobOnCell(pawn, cell, true))
                        {
                            return cell;
                        }
                    }
                    catch
                    {
                        // swallow - this def just doesn't offer a sweep here
                    }
                }
            }

            if (def.scanThings)
            {
                bool firefighting = FireCompat.IsFirefighting(def);
                ThingRequest req = scanner.PotentialWorkThingRequest;

                // Architecture section 13. A haul refused without any
                // reason (unreachable, cannot reserve) - kept aside and
                // only spoken if nobody gave a real reason or took the job.
                Thing silentHaulRefusal = null;
                Thing silentFirstThing = null;
                var silentPawns = new List<Pawn>();

                foreach (Thing thing in thingsHere)
                {
                    foreach (Pawn pawn in pawns)
                    {
                        // HasJobOnThing on a modded scanner can throw on odd
                        // targets - one bad def shouldn't eat the menu
                        try
                        {
                            // WorkGivers write their refusal into this
                            // static while answering - clear it first or we
                            // report whatever the previous def left behind
                            JobFailReason.Clear();

                            // firefighting goes through our own predicate,
                            // which is vanilla's minus the home-area gate
                            bool hasJob = firefighting
                                ? FireCompat.HasFireJob(pawn, thing, true)
                                : ProbeHasJobOnThing(scanner, pawn, thing);

                            if (hasJob)
                            {
                                failReason = null;
                                failThing = null;
                                return thing;
                            }

                            // req.Accepts is the scoping that keeps this
                            // sane - without it every def in the game gets
                            // to explain itself about every click. Vanilla
                            // scopes its own version the same way.
                            //
                            // WorkGiver_Haul has no thing request at all (it
                            // finds work through listerHaulables), so for a
                            // haul def HaulWantsThing stands in for it -
                            // otherwise "no empty place" was thrown away and
                            // a stored stack opened no menu. Section 13.
                            bool scoped = req.IsUndefined
                                ? HaulWantsThing(def, thing)
                                : req.Accepts(thing);

                            if (failReason == null
                                && JobFailReason.HaveReason
                                && !JobFailReason.Silent
                                && scoped)
                            {
                                failReason = JobFailReason.Reason;
                                failThing = thing;
                            }
                            else if (failReason == null && VehicleCompat.IsCargoLoadingWork(def) && VehicleCompat.IsVehicle(thing)
                                && VehicleCompat.CoveredByOthers(pawn, thing, true))
                            {
                                // section 83: VF writes no reason, the entry would just vanish
                                failReason = "others are already bringing everything it wants";
                                failThing = thing;
                            }
                            else if (failReason == null && FilthCompat.IsFilthCleaning(def))
                            {
                                // WorkGiver_CleanFilth writes no
                                // JobFailReason at all - it just returns
                                // false - so its two gates are invisible
                                // unless we name them ourselves. The
                                // home-area one is why firefoam sprayed
                                // outside the home area offers nothing to
                                // anybody, vanilla's own menu included.
                                failReason = FilthCompat.RefusalReason(thing);
                                if (failReason != null)
                                {
                                    failThing = thing;
                                }
                            }
                            else if (failReason == null && firefighting && thing is Fire)
                            {
                                // HasFireJob is ours, so nothing ever writes
                                // JobFailReason on this path - and fire
                                // suppresses every other option, so with no
                                // reason here the list comes back empty and
                                // the float menu never opens at all. Looks
                                // exactly like a dead right-click. Hardcoded
                                // because vanilla has no string for an option
                                // it never offers.
                                failReason = "unreachable, or already being dealt with";
                                failThing = thing;
                            }

                            // CanReach and CanReserve inside
                            // HaulAIUtility.PawnCanAutomaticallyHaulFast
                            // refuse without writing any reason. Remembered
                            // here, spoken after the loops only if nothing
                            // better turned up.
                            if (silentHaulRefusal == null
                                && req.IsUndefined
                                && scoped
                                && !JobFailReason.HaveReason
                                && !JobFailReason.Silent)
                            {
                                silentHaulRefusal = thing;
                            }

                            // Q54: remember the first scoped thing vanilla
                            // refused without a reason, and every pawn that
                            // refused it. Logged once per option per click.
                            if (scoped && !JobFailReason.HaveReason && !JobFailReason.Silent)
                            {
                                if (silentFirstThing == null)
                                {
                                    silentFirstThing = thing;
                                }

                                if (thing == silentFirstThing)
                                {
                                    silentPawns.Add(pawn);
                                }
                            }
                        }
                        catch
                        {
                            // swallow
                        }
                    }
                }

                // Reaching here means no pawn had a job on anything in the
                // cell. Hardcoded English, same as the firefighting line
                // above - the game has no string for a refusal it never
                // explains.
                if (failReason == null && silentHaulRefusal != null)
                {
                    failReason = "unreachable, or in use";
                    failThing = silentHaulRefusal;
                }

                // Q54: nothing gave a reason at all, so the option vanishes.
                // Build the one-line explanation for the caller to log.
                if (failReason == null && silentFirstThing != null)
                {
                    silentRefusalNote = DescribeSilentRefusal(silentFirstThing, silentPawns);
                }
            }

            return LocalTargetInfo.Invalid;
        }

        // Scoping for the pawn-side feedback. Without it every eligible def
        // in the game gets to complain about every click - the target-side
        // entries dodge that by only speaking when a WorkGiver actually
        // wrote a reason, and this is the same idea one step earlier.
        // Cell-scanned defs (sow) are left out for the same reason
        // FindTargetWithJob leaves them out: bare ground is the normal case,
        // not something worth explaining.
        private static bool WantsSomethingHere(WorkGiverDef def, List<Thing> thingsHere, bool fireHere)
        {
            // on a burning cell fire is all we offer, so "why can't they
            // fight it" is always the question the player is asking
            if (fireHere)
            {
                return true;
            }

            // A DoBill def's PotentialWorkThingRequest is the whole
            // PotentialBillGiver group, so it accepts a crematorium for the
            // surgery defs just as readily as for its own. Ask the def's own
            // question instead - this is the crematorium report.
            if (def.Worker is WorkGiver_DoBill)
            {
                return DefCanUseAnyBillGiverHere(def, thingsHere);
            }

            try
            {
                ThingRequest req = ((WorkGiver_Scanner)def.Worker).PotentialWorkThingRequest;
                if (req.IsUndefined)
                {
                    // WorkGiver_Haul never defines one - without this
                    // "is not assigned to hauling" was silent. Every other
                    // def with no request still says nothing. Section 13.
                    foreach (Thing thing in thingsHere)
                    {
                        if (HaulWantsThing(def, thing))
                        {
                            return true;
                        }
                    }
                    return false;
                }
                foreach (Thing thing in thingsHere)
                {
                    if (req.Accepts(thing) && NeedsRepairWork(def, thing))
                    {
                        return true;
                    }
                }
            }
            catch
            {
                // swallow - a def that can't say what it wants doesn't
                // get to explain itself either
            }

            return false;
        }

        // Repair and FixBrokenDownBuilding both request every Building, so
        // req.Accepts alone put "Repair damaged things" on an undamaged bed.
        // Pawn-independent parts of the vanilla checks only: both need a
        // Building whose def.building.repairable is set; Repair
        // (RepairUtility.PawnCanRepairEver/Now) also needs useHitPoints and
        // HitPoints below MaxHitPoints, Fix needs IsBrokenDown() (the
        // CompBreakdownable's BrokenDown). Faction, home area, reservation
        // and components are pawn-side and left to HasJobOnThing. Any
        // other def passes through. Architecture section 68.
        private static bool NeedsRepairWork(WorkGiverDef def, Thing thing)
        {
            WorkGiver worker = def.Worker;
            bool repairWork = worker is WorkGiver_Repair;
            bool fixWork = worker is WorkGiver_FixBrokenDownBuilding;
            if (!repairWork && !fixWork)
            {
                return true;
            }
            if (!(thing is Building building) || building.def.building == null || !building.def.building.repairable)
            {
                return false;
            }
            if (repairWork)
            {
                return thing.def.useHitPoints && thing.HitPoints < thing.MaxHitPoints;
            }
            return thing.IsBrokenDown();
        }

        // Does this haul def want this thing? Stands in for the thing
        // request WorkGiver_Haul never defines (it inherits the scanner's
        // Undefined one and finds work through listerHaulables instead).
        // False for every def that is not a haul def, so no other work type
        // gains a greyed line. Architecture section 13.
        //
        // The corpse split copies vanilla's own JobOnThing overrides, read
        // out of lib\Assembly-CSharp.dll: HaulGeneral returns null for a
        // Corpse and HaulCorpses returns null for anything else, both
        // without a reason. Those are the only two WorkGiver_Haul subclasses
        // in the assembly. Pick Up And Haul's worker derives HaulGeneral, so
        // it is covered without naming it.
        private static bool HaulWantsThing(WorkGiverDef def, Thing thing)
        {
            if (thing?.def == null || !(def?.Worker is WorkGiver_Haul worker))
            {
                return false;
            }

            // alwaysHaulable || designateHaulable - false for walls, plants,
            // pawns and filth
            if (!thing.def.EverHaulable)
            {
                return false;
            }

            if (worker is WorkGiver_HaulCorpses)
            {
                return thing is Corpse;
            }
            if (worker is WorkGiver_HaulGeneral)
            {
                return !(thing is Corpse);
            }

            return true;
        }

        // First pawn in the selection with something to say, not a tally of
        // all of them - a group is usually refused for one shared reason and
        // naming one of them is enough to explain the click.
        // True when every selected pawn is permanently incapable of this
        // work type. One pawn who could do it is enough to keep the entry -
        // the reason shown is still the first refusal, which is vanilla's
        // own habit in AddJobGiverWorkOrders.
        private static bool AllHopeless(List<Pawn> pawns, Map map, WorkGiverDef def)
        {
            bool any = false;
            foreach (Pawn pawn in pawns)
            {
                if (pawn == null || pawn.Map != map)
                {
                    continue;
                }

                // Wrapped 2026-09-27, same order and same gap as
                // EligiblePawns above (architecture doc section 22). A pawn
                // this throws for is left out of the verdict entirely -
                // neither counted toward "any" nor allowed to force a false
                // return - rather than losing the answer for the whole
                // group.
                bool hopeless;
                try
                {
                    hopeless = PawnValidator.Hopeless(pawn, def);
                }
                catch (Exception ex)
                {
                    PawnExceptionCaught(pawn, "AllHopeless/" + def.defName, ex);
                    continue;
                }

                any = true;
                if (!hopeless)
                {
                    return false;
                }
            }

            return any;
        }

        // For a WorkGiver_DoBill, can this def actually use anything on the
        // clicked cell as a bill giver? Non-DoBill defs are untouched -
        // scoping matters here, and the first cut of this gate applied to
        // every def and would have silently killed scanner sweeps (Phase 11):
        // the scanner defs are workType Research and a scanner is not an
        // IBillGiver at all.
        private static bool DefCanUseAnyBillGiverHere(WorkGiverDef def, List<Thing> thingsHere)
        {
            if (!(def.Worker is WorkGiver_DoBill bills) || thingsHere == null)
            {
                return true;
            }

            foreach (Thing t in thingsHere)
            {
                try
                {
                    if (bills.ThingIsUsableBillGiver(t))
                    {
                        return true;
                    }
                }
                catch
                {
                    // a def that throws on the question does not get to
                    // answer it - same habit as WantsSomethingHere
                }
            }

            return false;
        }

        // Corpse-harvest fix, dnbl-architecture.md section 19, ordered
        // 2026-09-28. Only engages for a DoBill def whose
        // fixedBillGiverDefs names exactly one ThingDef - the shape
        // Reclaim Reuse Recycle's own harvest-corpse WorkGiverDef has
        // (R3_TableHarvesting), though nothing here names that mod or any
        // other. Clicking a corpse can otherwise only ever yield
        // "* Consume" for it, because DefCanUseAnyBillGiverHere tests
        // ThingIsUsableBillGiver against what's on the clicked cell, and
        // the table is never on the same cell as the corpse - see the
        // 2026-08-17 finding this reverses. Search is by ThingDef via
        // listerThings, not a radial cell walk, since the one ThingDef we
        // want is already known. One Logger.Message on a match - once per
        // click this path actually resolves, never per candidate
        // examined or per def that finds nothing.
        private static Thing FindFixedBillGiverNearCorpse(WorkGiverDef def, List<Thing> thingsHere, IntVec3 cell, Map map)
        {
            if (!(def.Worker is WorkGiver_DoBill bills) || def.fixedBillGiverDefs == null
                || def.fixedBillGiverDefs.Count != 1 || thingsHere == null || map == null)
            {
                return null;
            }

            bool corpseHere = false;
            foreach (Thing t in thingsHere)
            {
                if (t is Corpse)
                {
                    corpseHere = true;
                    break;
                }
            }
            if (!corpseHere)
            {
                return null;
            }

            ThingDef giverDef = def.fixedBillGiverDefs[0];
            int radius = DoNotBeLazyMod.Settings.sweepRadius;
            float radiusSquared = radius * radius;

            foreach (Thing candidate in map.listerThings.ThingsOfDef(giverDef))
            {
                if (!candidate.Spawned || (candidate.Position - cell).LengthHorizontalSquared > radiusSquared)
                {
                    continue;
                }

                try
                {
                    if (bills.ThingIsUsableBillGiver(candidate))
                    {
                        Logger.Message($"corpse click at {cell}: {candidate.LabelShort} accepted as {def.defName}'s bill giver within {radius} tiles, offering the workstation sweep from the corpse");
                        return candidate;
                    }
                }
                catch
                {
                    // a def that throws on the question does not get to
                    // answer it - same habit as DefCanUseAnyBillGiverHere
                }
            }

            return null;
        }

        // The corpse-harvest redirect's own version of FindTargetWithJob's
        // DoBill check - same shape (JobFailReason cleared, HasJobOnThing
        // asked, forced:true) but against the single Thing
        // FindFixedBillGiverNearCorpse found, not a walk over thingsHere.
        private static LocalTargetInfo FindTargetOnFixedBillGiver(List<Pawn> pawns, WorkGiver_Scanner scanner, Thing billGiver)
        {
            foreach (Pawn pawn in pawns)
            {
                try
                {
                    JobFailReason.Clear();
                    if (ProbeHasJobOnThing(scanner, pawn, billGiver))
                    {
                        return billGiver;
                    }
                }
                catch
                {
                    // swallow - same habit as FindTargetWithJob
                }
            }

            return LocalTargetInfo.Invalid;
        }

        private static string FirstRefusal(List<Pawn> pawns, Map map, WorkGiverDef def, out Pawn who)
        {
            foreach (Pawn pawn in pawns)
            {
                if (pawn == null || pawn.Map != map)
                {
                    continue;
                }

                // Wrapped 2026-09-27, same order and same gap as
                // EligiblePawns above (architecture doc section 22). On
                // exception this pawn is skipped - it does not get to
                // explain the refusal, but the search for one who can still
                // continues over the rest of the group.
                string reason;
                try
                {
                    reason = PawnValidator.RefusalReason(pawn, def)
                        ?? (pawns.Count > 1 ? PawnValidator.GroupOrderBlock(pawn) : null);
                }
                catch (Exception ex)
                {
                    PawnExceptionCaught(pawn, "FirstRefusal/" + def.defName, ex);
                    continue;
                }

                if (reason != null)
                {
                    who = pawn;
                    return reason;
                }
            }

            who = null;
            return null;
        }

        // GroupOrderBlock, with a throw reported as a block so the menu and
        // SweepManager.BeginSweep agree.
        private static string GroupBlockOrThrow(Pawn pawn)
        {
            try { return PawnValidator.GroupOrderBlock(pawn); }
            catch (Exception ex)
            {
                PawnExceptionCaught(pawn, "GroupOrderBlock", ex);
                return "could not be checked";
            }
        }

        private static List<Pawn> EligiblePawns(List<Pawn> pawns, Map map, WorkGiverDef def, out string removedNote)
        {
            var result = new List<Pawn>();
            var removed = new List<string>();
            foreach (Pawn pawn in pawns)
            {
                // same map only - BeginSweep runs against one map's component
                if (pawn == null || pawn.Map != map)
                {
                    continue;
                }

                // Wrapped 2026-09-27 per user order: "yes, fix the
                // right-click menu gap too" (architecture doc section 22).
                // CanSweep used to be able to throw straight out of this
                // loop and take the WHOLE menu build down with it (Build is
                // caught only once, at the top) - one pawn's bad state was
                // dropping every * option for the whole selection, the exact
                // thing the group rule forbids. On exception this pawn is
                // treated as not eligible; the rest of the group is still
                // checked.
                try
                {
                    // Group rule, 2026-11-15: in a group an immobile pawn or one
                    // close to a mental break is left out so the others take the
                    // order. Sleepers are NOT left out (corrected 2026-11-19);
                    // the order wakes them.
                    // an exception inside the block check counts as blocked,
                    // the same as BeginSweep does
                    // block read once and reused for the reason, so a throwing
                    // GroupOrderBlock is not run (and logged) twice
                    string block = null;
                    if (PawnValidator.CanSweep(pawn, def)
                        && (pawns.Count < 2 || (block = GroupBlockOrThrow(pawn)) == null))
                    {
                        result.Add(pawn);
                    }
                    else
                    {
                        string why = PawnValidator.RefusalReason(pawn, def) ?? block;
                        removed.Add(pawn.LabelShort + " " + (why ?? "refused for an unknown reason"));
                    }
                }
                catch (Exception ex)
                {
                    PawnExceptionCaught(pawn, "EligiblePawns/" + def.defName, ex);
                    removed.Add(pawn.LabelShort + " check threw");
                }
            }
            // 2026-11-18: logged once, on the click, by the caller
            removedNote = removed.Count == 0 ? null
                : removed.Count + " of " + pawns.Count + " selected pawn(s) left out - " + string.Join("; ", removed.ToArray());
            return result;
        }
    }
}
