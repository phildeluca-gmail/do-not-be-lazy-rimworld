using System.Collections.Generic;
using System.Linq;
using DoNotBeLazy.Components;
using DoNotBeLazy.Comps;
using DoNotBeLazy.Utility;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;
using Logger = DoNotBeLazy.Core.Logger;

namespace DoNotBeLazy.Jobs
{
    // Stuff-first hauling and loading - dnbl-architecture.md section 18.
    // Shaped like Pick Up And Haul's JobDriver_HaulToInventory /
    // JobDriver_UnloadYourHauledInventory pair - inspiration only, verified
    // by reading PUAH's own shipped source (Source/PickUpAndHaul/*.cs under
    // its Workshop item folder); no PUAH type or file is referenced here.
    // Written independently and simplified for v1: no Combat Extended or
    // Extended Storage compatibility, no per-cell capacity bookkeeping -
    // every destination is looked up fresh, one item at a time, at delivery
    // time, the same way PUAH's own unload driver does it.
    //
    // Two modes, set once by job.haulMode at creation:
    //   ToCellStorage - "storage" mode (HaulInterceptPatch, layer 2). Built
    //     from an ordinary vanilla HaulToCell/HaulToContainer job.
    //     Opportunistic items come from the map's listerHaulables; every
    //     item, primary included, gets its own destination via
    //     StoreUtility.TryFindBestBetterStorageFor at delivery time.
    //   ToContainer - "fixed destination" mode (SweepManager, vehicle
    //     packing). job.targetB is the persistent target (the vehicle) for
    //     the whole trip. Opportunistic items come from asking
    //     job.workGiverDef's own WorkGiver_Scanner for the same target
    //     again after each pickup - once an item is off the map, spawned
    //     is false, so the scanner's own candidate search naturally offers
    //     something else next time. This assumes the scanner filters its
    //     candidates on Spawned, the near-universal RimWorld WorkGiver
    //     convention; Vehicle Framework's own DLL is not in lib\ and this
    //     could not be verified against it directly - see dnbl-architecture.md
    //     section 18.
    public class JobDriver_StuffAndHaul : JobDriver
    {
        private const int MaxOpportunisticItems = 8;
        private const float MaxOpportunisticScanRange = 24f;

        // Independent backstop, unrelated to MaxOpportunisticItems and not
        // to be tied to it - a generous multiple so a normal trip (at most
        // MaxOpportunisticItems successful pickups, plus a handful of
        // refusals along the way) never comes close, while still capping
        // any future defect in the two exit gates below at a bounded number
        // of same-tick iterations rather than none at all. See
        // dnbl-architecture.md section 18, fixed 2026-09-22.
        private const int MaxLoopIterations = 50;

        private readonly List<Thing> carried = new List<Thing>();

        // Things refused this trip because taking them would overencumber
        // the pawn - keyed on Thing instance (reference equality, the same
        // assumption `carried.Contains` already makes in this file; Thing
        // is not seen to override Equals/GetHashCode). Once refused, an
        // item is never re-offered for the rest of the trip.
        private readonly HashSet<Thing> refused = new HashSet<Thing>();

        // Things left on the ground this trip because the vehicle's load
        // list no longer asks for them (section 23, item 6). Kept apart from
        // `refused` so the trip-end line does not call them overencumbering.
        private readonly HashSet<Thing> notWanted = new HashSet<Thing>();

        // Section 23, item 6. True when this trip loads a Vehicle Framework
        // vehicle's cargo hold (a PackVehicle order, VF members resolved);
        // false for upgrade materials and everything else, which keep the
        // vanilla container path. `fixedTarget` is the vehicle, kept because
        // job.targetB is rewritten when a stack goes to storage instead.
        private bool vehicleCargo;
        private LocalTargetInfo fixedTarget;
        // for VehicleClaims; null before the toils are built
        public Thing FixedTargetThing => fixedTarget.Thing;
        private bool vehicleReachChecked;

        // 2026-12-07, order "I want all such orders fixed, not just Lady's.
        // DNBL orders should carry over." Which toil list this job was built
        // with: 1 = deliver-what-is-in-the-pack (cargoOnly), 0 = a trip that
        // walks to and picks up targetA first, -1 = not known (a save made
        // before this build). Saved with the job. RimWorld rebuilds the toil
        // list on load (JobDriver.ExposeData calls SetupToils at
        // PostLoadInit, verified in lib\Assembly-CSharp.dll) and resumes at
        // the saved curToilIndex, so the list MUST come out the same shape.
        // It did not: IsCargoDeliveryJob reads "targetA is in the pack", and
        // mid-delivery targetA is in the hands. All seven leftover-cargo
        // deliveries saved at toil 4 (carry to cell) were rebuilt as the
        // pick-up list, resumed at its toil 4 and 5 (walk to targetA, which
        // is not spawned) and ended Incompletable one tick after the 18:47
        // load of 2026-12-07.
        private int cargoOnlyLayout = -1;

        // 2026-12-07 review: `carried` and `toStorage` are saved with the job
        // (by reference; the stacks are deep-saved in the pawn's pack or
        // hands). Rebuilding `carried` from CompDnblCargo after a load would
        // also claim kept cargo of an earlier interrupted trip that this trip
        // never picked up, and a fixed-destination trip would then try to put
        // it into its container. Only used across ExposeData/MakeNewToils.
        private List<Thing> savedCarried;
        private HashSet<Thing> savedToStorage;

        // True only while base.ExposeData rebuilds the toils at PostLoadInit,
        // so a job started by other code during PostLoadInit is not read as
        // a restored one.
        private bool rebuildingAfterLoad;

        // Stacks of this trip the vehicle will not take (no longer wanted,
        // or the vehicle cannot be reached). Still in `carried`; `deliver`
        // takes them to storage instead of carrying them on (review item 4).
        private readonly HashSet<Thing> toStorage = new HashSet<Thing>();

        private int opportunisticPicked;
        private int destinationsUsed;
        private int loopIterations;

        // The trip's original target, captured once in PickUpToil - used
        // only to key the zero-progress backstop below at trip end.
        private Thing primaryTarget;

        // Logged at most once per trip - see the Reserve skip below.
        private bool transporterReserveSkipLogged;

        // Backstop for the 2026-09-22 same-tick crash (dnbl-architecture.md
        // section 18) - independent of CanPickUpAtLeastOne below, which is
        // the actual fix for the case that crashed the game. A trip that
        // delivered nothing and picked up nothing must not be immediately
        // recreated for the same pawn/target pair, regardless of which of
        // the three construction points (HaulInterceptPatch,
        // TransporterInterceptPatch, SweepManager.WrapForVehicleStuffing)
        // built it or why the trip failed - so this table is shared by all
        // three rather than owned by one patch. Reference-keyed like
        // `refused` above; pruned lazily on lookup, so it never holds more
        // than one entry per colonist who has hit a zero-progress trip
        // recently.
        private static readonly Dictionary<Pawn, Dictionary<Thing, int>> zeroProgressExpiry
            = new Dictionary<Pawn, Dictionary<Thing, int>>();

        private const int ZeroProgressSuppressionTicks = 60;

        // Order 2026-10-06 (dnbl-architecture.md section 23): the hold applied
        // when the job was ended from outside its own toils is 30 seconds.
        // Kept separate so the normal trip ending stays at 60 ticks.
        private const int ExternalEndingSuppressionTicks = 1800;

        // Delivery-side backstop, added 2026-09-22 alongside the
        // HaulInterceptPatch fix for the three same-tick crashes that
        // night (dnbl-architecture.md section 18) - independent of that
        // fix, and holds even if some other path reaches the same
        // zero-progress state. Mirrors the fixed-destination gather loop's
        // MaxLoopIterations above: a generous multiple so a normal trip
        // (at most MaxOpportunisticItems + 1 deliveries) never comes
        // close, while still capping any future defect that re-enters
        // `deliver` without the carried set ever shrinking.
        private const int MaxStuckDeliveryAttempts = 50;
        private int stuckDeliveryAttempts;

        // Set by FinishTripAndEndJob so ReleaseAnyStuckCargo does not record
        // the same zero-progress suppression a second time.
        private bool zeroProgressRecorded;

        // Once-per-job guard: TryMakePreToilReservations runs twice for one
        // job (2026-11-11), which wrote "stuffing job started" twice.
        private bool startLogged;

        // Section 70 (2026-12-18): the fixed destination (transport pod,
        // vehicle) left the map mid-trip. Set once, by whichever of the
        // gather loop, `deliver` or SweepManager.TryEndGoneTargetOrder sees
        // it first, so the storage redirect and its line happen once per job.
        // deliverToil is the trip's `deliver` toil, kept so SweepManager can
        // send the trip there from outside the toils.
        private bool fixedTargetGoneNoted;
        private Toil deliverToil;

        // Item types skipped this trip because no storage accepts them (Q43).
        private readonly HashSet<ThingDef> noStorageLogged = new HashSet<ThingDef>();

        // Load-list entries this pawn has a VehicleClaims entry for, so
        // RefreshClaims can clear one whose stacks are all gone (seeded with
        // the primary target's entry when the job starts), and the vehicle
        // they belong to.
        private readonly HashSet<object> claimedKeys = new HashSet<object>();
        private Thing claimVehicle;

        // Progress measure for the backstop above - re-armed 2026-09-22
        // for the third same-night defect (dnbl-architecture.md section
        // 18). Was keyed on carried.Count, which also changes when a
        // reservation failure drops an item (see EndTripAfterReservationFailure
        // below), so a trip that dropped its whole inventory one item at a
        // time never tripped it - carried.Count kept shrinking while
        // nothing was ever delivered. destinationsUsed only increases on
        // an actual delivery, so it is the right measure of progress.
        private int lastDeliverEntryDestinationsUsed = -1;

        // Shared with every interception point so the capacity check that
        // decides whether to substitute a stuffing job can never disagree
        // with the one PickUpToil applies at delivery time - the actual fix
        // for the 2026-09-22 crash: a pawn who cannot carry even one unit
        // of the primary target must keep vanilla's own job (which hauls
        // via carryTracker, not inventory, and has no mass limit) rather
        // than being handed a stuffing job guaranteed to refuse it and end
        // having accomplished nothing.
        internal static bool CanPickUpAtLeastOne(Pawn pawn, Thing thing)
        {
            return pawn != null && thing != null && MassUtility.CountToPickUpUntilOverEncumbered(pawn, thing) > 0;
        }

        // Fixed 2026-09-24, dnbl-architecture.md section 18 (defect 2 of
        // two). Shared by all three substitution points (HaulInterceptPatch,
        // TransporterInterceptPatch, SweepManager.WrapForVehicleStuffing) for
        // the same reason CanPickUpAtLeastOne above is: TryMakePreToilReservations
        // (line ~161) only reserves job.targetA, so a stuffing job built for
        // an item another pawn already holds is guaranteed to fail its own
        // pre-toil reservation the instant it starts. Before this fix nothing
        // checked that in advance, so the job giver rebuilt the same doomed
        // stuffing job up to several times a second until the item freed up.
        // Checking first and
        // leaving vanilla's own job in place matches the CanPickUpAtLeastOne
        // guard beside it - never substitute a job we already know will fail.
        internal static bool CanReserveItem(Pawn pawn, Thing thing)
        {
            return pawn != null && thing != null && pawn.Map != null
                && pawn.Map.reservationManager.CanReserve(pawn, thing);
        }

        // Throttle for the "can't reserve, leaving vanilla's job" log line -
        // same tick-expiry shape as zeroProgressExpiry below, kept separate
        // because it answers a different question (can this pawn reserve the
        // item right now) and must not be confused with "did the last trip
        // make progress". Without this, the log line above would just
        // replace one per-rebuild spam with another.
        private static readonly Dictionary<Pawn, Dictionary<Thing, int>> reserveSkipLogExpiry
            = new Dictionary<Pawn, Dictionary<Thing, int>>();

        // Fixed 2026-09-24, dnbl-architecture.md section 18. Elliott's log
        // showed "would overencumber before even one unit" ~100 times a
        // second for the same component - CanPickUpAtLeastOne is re-checked
        // on every job-giver evaluation, not once per job start, so an
        // un-throttled line there is exactly the per-evaluation spam the
        // logging standard forbids. Own table, not reserveSkipLogExpiry
        // above - the two guards answer different questions for the same
        // pawn/target pair and must not suppress each other's first line.
        private const int SkipLogThrottleTicks = 250;

        internal static void LogReserveSkipThrottled(Pawn pawn, Thing thing, string message)
        {
            LogSkipThrottled(reserveSkipLogExpiry, pawn, thing, message);
        }

        // Shared by all three substitution points (HaulInterceptPatch,
        // TransporterInterceptPatch, SweepManager.WrapForVehicleStuffing).
        // 2026-10-30, user: "would overencumber should only report once per
        // pawn per order, why do anything else?" One click by one pawn had
        // written ~45 lines in a second (one per item def). Now one line per
        // pawn per ORDER id (SweepManager.CurrentOrderIdOrNull); the line
        // names the first item skipped and its numbers. With no order id
        // (a plain right-click haul or load, outside a sweep) there is no
        // order to key on, so the pawn gets one line per game hour.
        internal static void LogOverencumberSkipThrottled(Pawn pawn, Thing thing, string message)
        {
            if (pawn == null || thing == null || Find.TickManager == null)
            {
                return;
            }
            string orderId = SweepManager.CurrentOrderIdOrNull(pawn);
            int now = Find.TickManager.TicksGame;
            if (overencumberLogged.TryGetValue(pawn, out OverencumberMark mark))
            {
                if (orderId != null ? mark.orderId == orderId : (mark.orderId == null && now < mark.expiryTick))
                {
                    return;
                }
            }
            overencumberLogged[pawn] = new OverencumberMark { orderId = orderId, expiryTick = now + GenDate.TicksPerHour };
            Logger.Message(message + OverencumberNumbers(pawn, thing) + (orderId != null ? $" (first item skipped; no more reported for {orderId})" : " (first item skipped; no more reported for this pawn for an hour)"));
        }

        private struct OverencumberMark
        {
            public string orderId;
            public int expiryTick;
        }

        private static readonly Dictionary<Pawn, OverencumberMark> overencumberLogged
            = new Dictionary<Pawn, OverencumberMark>();

        // 2026-10-12: stuff-first hauling is for pawns who can fill an
        // inventory pack. Verified by reflection on lib\Assembly-CSharp.dll:
        // MassUtility.Capacity is 0 unless RaceProps.ToolUser or packAnimal,
        // and animals (husky, megasloth) logged capacity 0.0 hundreds of
        // times. Humanlike is the primary test (animals never stuff a pack,
        // even pack animals whose capacity is non-zero); Capacity <= 0 also
        // catches a humanlike with no carrying ability. Callers return before
        // any capacity check, so vanilla's own job is untouched.
        private static readonly HashSet<Pawn> ignoredPawnsLogged = new HashSet<Pawn>();

        // Called from the ItemLedger constructor, which RimWorld runs on every
        // game create or load: pawns of the previous game must not stay as keys,
        // and the once-per-session ignore line is per loaded game.
        internal static void ResetLogThrottles()
        {
            ignoredPawnsLogged.Clear();
            overencumberLogged.Clear();
        }

        internal static bool CanStuffPack(Pawn pawn)
        {
            if (pawn == null || pawn.RaceProps == null)
            {
                return false;
            }
            if (pawn.RaceProps.Humanlike && MassUtility.Capacity(pawn) > 0f)
            {
                return true;
            }
            if (ignoredPawnsLogged.Add(pawn))
            {
                Logger.Message($"{pawn.LabelShort}: stuff-first hauling ignores this pawn - " +
                    (pawn.RaceProps.Humanlike ? "carrying capacity is 0" : "not humanlike, animals cannot stuff a pack")
                    + "; vanilla's own haul job is left in place");
            }
            return false;
        }

        // 2026-10-11 (Bruise): the refusal line gave no numbers, so a pawn
        // the player saw at ~65 % could not be told apart from one truly full.
        // These are MassUtility's own figures - the same ones the check uses.
        private static string OverencumberNumbers(Pawn pawn, Thing thing)
        {
            try
            {
                return $" [capacity {MassUtility.Capacity(pawn):F1} kg, gear {MassUtility.GearMass(pawn):F1}, inventory {MassUtility.InventoryMass(pawn):F1}, free {MassUtility.FreeSpace(pawn):F1}, one unit {thing.GetStatValue(StatDefOf.Mass):F3} kg]";
            }
            catch (System.Exception)
            {
                return "";
            }
        }

        private static void LogSkipThrottled(Dictionary<Pawn, Dictionary<Thing, int>> expiryTable, Pawn pawn, Thing thing, string message)
        {
            if (pawn == null || thing == null)
            {
                return;
            }
            if (!expiryTable.TryGetValue(pawn, out Dictionary<Thing, int> byTarget))
            {
                byTarget = new Dictionary<Thing, int>();
                expiryTable[pawn] = byTarget;
            }
            if (byTarget.TryGetValue(thing, out int expiryTick) && Find.TickManager.TicksGame < expiryTick)
            {
                return;
            }
            byTarget[thing] = Find.TickManager.TicksGame + SkipLogThrottleTicks;
            Logger.Message(message);
        }

        internal static bool IsZeroProgressSuppressed(Pawn pawn, Thing target)
        {
            if (pawn == null || target == null
                || !zeroProgressExpiry.TryGetValue(pawn, out Dictionary<Thing, int> byTarget)
                || !byTarget.TryGetValue(target, out int expiryTick))
            {
                return false;
            }

            if (Find.TickManager.TicksGame >= expiryTick)
            {
                byTarget.Remove(target);
                if (byTarget.Count == 0)
                {
                    zeroProgressExpiry.Remove(pawn);
                }
                return false;
            }

            return true;
        }

        private static void RecordZeroProgress(Pawn pawn, Thing target, int ticks = ZeroProgressSuppressionTicks)
        {
            if (pawn == null || target == null)
            {
                return;
            }

            if (!zeroProgressExpiry.TryGetValue(pawn, out Dictionary<Thing, int> byTarget))
            {
                byTarget = new Dictionary<Thing, int>();
                zeroProgressExpiry[pawn] = byTarget;
            }

            byTarget[target] = Find.TickManager.TicksGame + ticks;
        }

        // 2026-10-06, dnbl-architecture.md section 23 (order 4.1). How full a
        // pawn is with things that are NOT DNBL cargo: gear plus inventory
        // mass, minus the mass of whatever CompDnblCargo has registered and
        // is still in the inventory, over carrying capacity. A pawn whose
        // own items fill the pack is refused every stuffing trip, so the
        // sweep drops it from a vehicle order instead of handing it the
        // same doomed job again. `heaviest` names the three heaviest
        // non-cargo inventory stacks for the log line.
        internal static float NonCargoEncumbrance(Pawn pawn, out string heaviest)
        {
            heaviest = "none";
            if (pawn?.inventory == null)
            {
                return 0f;
            }

            float capacity = MassUtility.Capacity(pawn);
            if (capacity <= 0f)
            {
                return 0f;
            }

            CompDnblCargo cargoComp = pawn.GetComp<CompDnblCargo>();
            float cargoMass = 0f;
            var stacks = new List<Thing>();
            foreach (Thing held in pawn.inventory.innerContainer)
            {
                if (cargoComp != null && cargoComp.IsCarrying(held))
                {
                    cargoMass += held.GetStatValue(StatDefOf.Mass) * held.stackCount;
                }
                else
                {
                    stacks.Add(held);
                }
            }

            heaviest = DescribeHeaviest(stacks);
            return (MassUtility.GearAndInventoryMass(pawn) - cargoMass) / capacity;
        }

        // Top three stacks by total mass, "Devilstrand x60 (9.0 kg), ...".
        internal static string DescribeHeaviest(List<Thing> stacks)
        {
            if (stacks == null || stacks.Count == 0)
            {
                return "none";
            }

            return string.Join(", ", stacks
                .OrderByDescending(t => t.GetStatValue(StatDefOf.Mass) * t.stackCount)
                .Take(3)
                .Select(t => $"{t.LabelNoCount} x{t.stackCount} ({t.GetStatValue(StatDefOf.Mass) * t.stackCount:F1} kg)"));
        }

        internal static string DescribeInventoryHeaviest(Pawn pawn)
        {
            return pawn?.inventory == null ? "none" : DescribeHeaviest(pawn.inventory.innerContainer.ToList());
        }

        private CompDnblCargo CargoComp => pawn.GetComp<CompDnblCargo>();

        // "Deliver what is already in my inventory" mode, added 2026-10-02
        // (change A): a stuffing job whose targetA is a Thing the pawn is
        // already holding in its inventory, in storage mode. The sweep
        // starts one for a passed-over pawn that is still loaded with DNBL
        // cargo (SweepManager.TryStartCargoDelivery). Uses the same deliver
        // toils as a normal trip; skips the walk to and pickup of a target,
        // and the opportunistic gather.
        internal static bool IsCargoDeliveryJob(Pawn pawn, Job job)
        {
            Thing held = job?.targetA.Thing;
            return job != null && job.haulMode == HaulMode.ToCellStorage && held != null
                && pawn?.inventory != null && pawn.inventory.innerContainer.Contains(held);
        }

        // True while this pawn's running stuffing job will deliver DNBL cargo:
        // a deliver-what-is-in-the-pack job on any of its toils (targetA moves
        // to the hands mid-delivery, so IsCargoDeliveryJob alone reads false
        // then), or a trip still holding stacks in `carried` (its deliver
        // loop drains them all; after a load `carried` is rebuilt).
        internal static bool IsCargoDeliveryRunning(Pawn pawn)
        {
            return pawn?.jobs?.curDriver is JobDriver_StuffAndHaul d && !d.ended
                && (d.cargoOnlyLayout == 1 || d.carried.Count > 0 || IsCargoDeliveryJob(pawn, d.job));
        }

        // A save made before cargoOnlyLayout existed: rebuild the same shape
        // from the job itself. A deliver-what-is-in-the-pack job is storage
        // mode, never gets a target queue (only GatherStorageCandidatesToil
        // sets one; the save writes it as IsNull="True"), and its targetA is
        // always held by the pawn - in the pack, or in the hands on the way
        // to storage. A pick-up trip without a queue has not reached the
        // gather toil yet, so its targetA is still on the map.
        private static bool LooksLikeSavedCargoDelivery(Pawn pawn, Job job)
        {
            Thing held = job?.targetA.Thing;
            return job != null && job.haulMode == HaulMode.ToCellStorage && job.targetQueueA == null && held != null
                && ((pawn?.inventory != null && pawn.inventory.innerContainer.Contains(held))
                    || (pawn?.carryTracker != null && pawn.carryTracker.innerContainer.Contains(held)));
        }

        public override void ExposeData()
        {
            // Read in LoadingVars and ResolvingCrossRefs, so both are set
            // before base.ExposeData's PostLoadInit pass calls SetupToils.
            // JobDriver.ExposeData (verified in lib\Assembly-CSharp.dll) calls
            // SetupToils -> MakeNewToils in its PostLoadInit pass; references
            // are resolved in the earlier ResolvingCrossRefs pass. A save
            // without these nodes leaves -1 / Invalid / null (no throw).
            Scribe_Values.Look(ref cargoOnlyLayout, "dnblCargoOnly", -1);
            Scribe_TargetInfo.Look(ref fixedTarget, "dnblFixedTarget");

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                savedCarried = carried.Count > 0 ? new List<Thing>(carried) : null;
                savedToStorage = toStorage.Count > 0 ? new HashSet<Thing>(toStorage) : null;
            }
            if (Scribe.mode != LoadSaveMode.Saving || savedCarried != null)
            {
                Scribe_Collections.Look(ref savedCarried, "dnblCarried", LookMode.Reference);
            }
            if (Scribe.mode != LoadSaveMode.Saving || savedToStorage != null)
            {
                Scribe_Collections.Look(ref savedToStorage, "dnblToStorage", LookMode.Reference);
            }
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                savedCarried = null;
                savedToStorage = null;
            }

            rebuildingAfterLoad = Scribe.mode == LoadSaveMode.PostLoadInit;
            try
            {
                base.ExposeData();
            }
            finally
            {
                rebuildingAfterLoad = false;
                if (Scribe.mode == LoadSaveMode.PostLoadInit)
                {
                    savedCarried = null;
                    savedToStorage = null;
                }
            }
        }

        public override bool TryMakePreToilReservations(bool errorOnFailed)
        {
            // targetA is in the pawn's own inventory - nothing to reserve.
            if (IsCargoDeliveryJob(pawn, job))
            {
                Logger.Message($"{pawn.LabelShort}: unloading stuffed cargo to storage, starting with {job.targetA.Thing.LabelCap}");
                return true;
            }

            bool reserved = pawn.Reserve(job.targetA, job, errorOnFailed: errorOnFailed);

            // The one line for this event, fixed 2026-09-27 (dnbl-architecture.md
            // section 18): every substitution point (HaulInterceptPatch,
            // TransporterInterceptPatch, SweepManager.WrapForVehicleStuffing)
            // used to log "stuffing job created..." itself, once per WorkGiver
            // candidate evaluation rather than once per job actually started -
            // Pelican logged ~70 distinct items in under 2 seconds. This runs
            // once, here, when the job starts for real. Storage mode
            // (haulMode == ToCellStorage) has no fixed destination yet - each
            // item's destination is looked up fresh at delivery time - so only
            // the fixed-destination mode names one.
            // The first of the two calls is made on a cached driver that is
            // never the pawn's current one (TryTakeOrderedJob); only the
            // call on the driver StartJob installs is the job starting.
            if (reserved && !startLogged && pawn.jobs?.curDriver == this)
            {
                startLogged = true;
                RecordStartClaim();
                string destination = job.haulMode == HaulMode.ToContainer && job.targetB.Thing != null
                    ? job.targetB.Thing.LabelShort
                    : "storage (destination chosen per item)";
                // Encumbrance and the three heaviest stacks added 2026-10-06
                // (order 4.4). One line per job start, so it is bounded by
                // how often a job is actually handed out.
                Logger.Message($"{pawn.LabelShort}: stuffing job started for {job.targetA.Thing?.LabelCap}, destination {destination} (encumbrance {MassUtility.EncumbrancePercent(pawn):P0}, heaviest in inventory: {DescribeInventoryHeaviest(pawn)})");
            }

            return reserved;
        }

        protected override IEnumerable<Toil> MakeNewToils()
        {
            bool fixedDestination = job.haulMode == HaulMode.ToContainer;

            // A game load rebuilds the toils (PostLoadInit) - see
            // cargoOnlyLayout. The saved shape wins; an older save is read
            // from the job. A fresh start decides as before.
            bool restoring = rebuildingAfterLoad;
            bool savedByThisBuild = restoring && cargoOnlyLayout >= 0;
            bool cargoOnly;
            string layoutFrom;
            if (restoring && cargoOnlyLayout >= 0)
            {
                cargoOnly = cargoOnlyLayout == 1;
                layoutFrom = "saved with the job";
            }
            else if (restoring)
            {
                cargoOnly = LooksLikeSavedCargoDelivery(pawn, job);
                layoutFrom = "read from the job (save made before this build)";
            }
            else
            {
                cargoOnly = IsCargoDeliveryJob(pawn, job);
                layoutFrom = null;
            }
            cargoOnlyLayout = cargoOnly ? 1 : 0;

            // The vehicle (fixed destination) is kept across a load: job.targetB
            // is rewritten to a storage cell while a stack goes to storage.
            if (!restoring || !fixedTarget.IsValid)
            {
                fixedTarget = job.targetB;
            }
            vehicleCargo = fixedDestination && VehicleCompat.IsCargoLoadingWork(job.workGiverDef)
                && VehicleCompat.IsVehicle(fixedTarget.Thing);

            // Stuck-cargo fix, dnbl-architecture.md section 19 (the
            // proposed fix recorded under section 18, "Open, not fixed
            // here - Elliott's inventory looked stuck at 100% full"),
            // ordered 2026-09-28 ("2 build all"). Every normal ending
            // (FinishDeliveryToil, DropAndSkip, EndTripAfterReservationFailure)
            // already drops and unregisters what it touches, so by the
            // time any of them calls EndJobWith, `carried` is already
            // empty. This is for every OTHER way the job can end - an
            // interrupt, an exception, a replacement job, anything
            // external - none of which run any toil in this driver.
            // AddFinishAction is the one hook Verse.AI.JobDriver calls on
            // every ending, success included, regardless of path
            // (verified public instance method on JobDriver against
            // lib\Assembly-CSharp.dll). Whatever is still in `carried`
            // when it fires is dropped near the pawn and unregistered from
            // CompDnblCargo here, so CargoDropGuardPatch stops blocking
            // vanilla's own JobGiver_DropUnusedInventory from it
            // afterward - Elliott's inventory sat at 100% full for the
            // rest of a session because nothing ever did this.
            AddFinishAction(ReleaseAnyStuckCargo);

            // A deliver-from-pack job always holds cargo when saved, so no
            // saved list there means a save from before the list was saved.
            if (savedByThisBuild && (savedCarried != null || !cargoOnly))
            {
                // Saved with the job: exactly this trip's stacks, kept only
                // while still in the pack or the hands. No ItemLedger.Ensure
                // during a load (see below).
                if (savedCarried != null)
                {
                    foreach (Thing held in savedCarried)
                    {
                        if (held != null && !held.Destroyed && !carried.Contains(held)
                            && (pawn.inventory.innerContainer.Contains(held)
                                || (pawn.carryTracker != null && pawn.carryTracker.innerContainer.Contains(held))))
                        {
                            carried.Add(held);
                        }
                    }
                }
                if (savedToStorage != null)
                {
                    foreach (Thing t in savedToStorage)
                    {
                        if (t != null && carried.Contains(t))
                        {
                            toStorage.Add(t);
                        }
                    }
                }

                // One line per job per load.
                Logger.Message($"{pawn.LabelShort}: stuffing job rebuilt after game load as a {(cargoOnly ? "deliver-from-pack" : (fixedDestination ? "fixed-destination" : "storage"))} trip ({layoutFrom}), resuming at toil {CurToilIndex}, {carried.Count} DNBL cargo stack(s) to deliver");
            }
            else if (cargoOnly || restoring)
            {
                // Everything DNBL registered as cargo and still in the
                // inventory; the pawn's own medicine, food, drugs and gear
                // are never in this set. For a save made before `carried`
                // was saved it is rebuilt the same way for every trip, and
                // also takes the stack in the hands, so the trip delivers
                // what it had picked up instead of ending with it still in
                // the pack (on such a save it can also take kept cargo of an
                // earlier trip). CompDnblCargo's set is resolved by now
                // (ResolvingCrossRefs runs for every object before any
                // PostLoadInit).
                CompDnblCargo cargoComp = CargoComp;
                if (cargoComp != null)
                {
                    foreach (Thing held in cargoComp.Carrying())
                    {
                        bool inPack = pawn.inventory.innerContainer.Contains(held);
                        bool inHands = restoring && pawn.carryTracker != null && pawn.carryTracker.innerContainer.Contains(held);
                        if ((inPack || inHands) && !carried.Contains(held))
                        {
                            // Not during a load: ItemLedger restores its saved
                            // entries in FinalizeInit, after this, and skips any
                            // item already known - Ensure here would replace
                            // the saved ITEM id with a new one. moveToCarry
                            // calls Ensure again once the game runs.
                            if (!restoring)
                            {
                                ItemLedger.Ensure(pawn, held);
                            }
                            carried.Add(held);
                        }
                    }
                }

                if (restoring)
                {
                    // One line per job per load.
                    Logger.Message($"{pawn.LabelShort}: stuffing job rebuilt after game load as a {(cargoOnly ? "deliver-from-pack" : (fixedDestination ? "fixed-destination" : "storage"))} trip ({layoutFrom}), resuming at toil {CurToilIndex}, {carried.Count} DNBL cargo stack(s) to deliver");
                }
            }

            if (!cargoOnly)
            {
                yield return Toils_Goto.GotoThing(TargetIndex.A, PathEndMode.ClosestTouch)
                    .FailOnDespawnedNullOrForbidden(TargetIndex.A);
                yield return PickUpToil(isPrimary: true);
            }

            // Section 83: claims are not saved, so a loaded trip claims its cargo
            // again here. ItemLedger's constructor has already cleared the table.
            if (restoring)
            {
                RefreshClaims();
            }

            // Pre-declared so every toil below can jump to one another
            // regardless of yield order - the same forward/backward jump
            // pattern vanilla's own JobDriver_HaulToCell and PUAH's drivers
            // use.
            Toil deliver = new Toil();
            deliverToil = deliver;
            Toil refreshClaims = RefreshClaimsToil();
            Toil moveToCarry = new Toil();
            Toil carryToCell = Toils_Haul.CarryHauledThingToCell(TargetIndex.B);
            Toil carryToContainer = Toils_Haul.CarryHauledThingToContainer();
            GuardCarriedThing(carryToCell);
            GuardCarriedThing(carryToContainer, needsTargetThing: true);
            Toil finishCell = FinishDeliveryToil(deliver);
            Toil finishContainer = FinishDeliveryToil(deliver);

            // Section 23, item 6: a Vehicle Framework vehicle is delivered to
            // straight from the inventory through VF's own call, not through
            // the carry tracker and vanilla's container toils, which it
            // refuses. Reached only by the jump in `deliver`.
            Toil gotoVehicle = Toils_Goto.GotoThing(TargetIndex.B, PathEndMode.Touch)
                .FailOnDespawnedNullOrForbidden(TargetIndex.B);

            ConfigureDeliverToil(deliver, moveToCarry, gotoVehicle, fixedDestination);
            ConfigureMoveToCarryToil(moveToCarry, deliver);

            if (cargoOnly)
            {
                // nothing to gather - straight to the deliver toils below
            }
            else if (fixedDestination)
            {
                Toil loopStart = new Toil();
                yield return loopStart;

                Toil askScanner = new Toil();
                askScanner.initAction = () =>
                {
                    // Hard backstop, checked before anything else: no
                    // defect in the gates below can spin this loop past
                    // MaxLoopIterations same-tick iterations.
                    loopIterations++;
                    if (loopIterations > MaxLoopIterations)
                    {
                        Logger.Message($"{pawn.LabelShort}: fixed-destination gather loop capped at {MaxLoopIterations} iterations, ending trip");
                        pawn.jobs.curDriver.JumpToToil(deliver);
                        return;
                    }

                    if (opportunisticPicked >= MaxOpportunisticItems)
                    {
                        Logger.Message($"{pawn.LabelShort}: opportunistic pickup cap ({MaxOpportunisticItems}) reached, ending gather");
                        pawn.jobs.curDriver.JumpToToil(deliver);
                        return;
                    }
                    if (MassUtility.EncumbrancePercent(pawn) >= 1f)
                    {
                        Logger.Message($"{pawn.LabelShort}: fully encumbered, ending gather");
                        pawn.jobs.curDriver.JumpToToil(deliver);
                        return;
                    }
                    if (!(job.workGiverDef?.Worker is WorkGiver_Scanner scanner)
                        || !(job.targetB.Thing is Thing persistentTarget))
                    {
                        pawn.jobs.curDriver.JumpToToil(deliver);
                        return;
                    }

                    // Section 39 item A (2026-11-07): a transport pod whose
                    // load list is broken made the vanilla scanner throw a
                    // NullReferenceException here (Darcey, Narda, ratro) and
                    // the pawn dropped what it carried. A pod that is gone,
                    // or any throw, ends the trip: what is carried goes to
                    // storage via deliver, the order's other queued jobs for
                    // this target are dropped, one line says why.
                    Job found = null;
                    string scannerFault = null;
                    if (!persistentTarget.Spawned || persistentTarget.Map != pawn.Map)
                    {
                        scannerFault = "the target is no longer spawned on this pawn's map";
                    }
                    else
                    {
                        try
                        {
                            found = scanner.JobOnThing(pawn, persistentTarget, true);
                        }
                        catch (System.Exception ex)
                        {
                            scannerFault = $"{job.workGiverDef.defName} threw {ex.GetType().Name}: {ex.Message}";
                        }
                    }
                    if (scannerFault != null)
                    {
                        int dropped = DropQueuedJobsFor(pawn, persistentTarget);
                        string faultLine = $"{Logger.Who(pawn)}: cannot look for more for {persistentTarget.LabelShort} ({scannerFault}) - taking {carried.Count} carried stack(s) to storage, dropped {dropped} queued job(s) for it, ending the trip";
                        // 2026-12-18 order: a target that is simply gone is an
                        // ordinary ending, written to our file only (no WARN
                        // tag, nothing in Player.log). A scanner that threw
                        // stays a warning.
                        if (scannerFault.StartsWith("the target is no longer spawned"))
                        {
                            Logger.Always(faultLine);
                        }
                        else
                        {
                            Logger.Warning(faultLine);
                        }
                        toStorage.UnionWith(carried);
                        fixedTargetGoneNoted = true;
                        // Review 2026-11-07: a thrown scanner means the target
                        // is broken for good; end the pawn's order on it so
                        // the next hand-out does not throw again. The carried
                        // stacks still go to storage via deliver.
                        // Ending it here would start the next queued order and
                        // end THIS job before delivery; it ends once the job has.
                        pawn.Map?.GetComponent<SweepManager>()?.EndOrderWhenJobEnds(pawn, job, $"cannot look for more for {persistentTarget.LabelShort}: {scannerFault}");
                        pawn.jobs.curDriver.JumpToToil(deliver);
                        return;
                    }
                    Thing foundThing = found?.targetA.Thing;
                    if (foundThing == null || foundThing == persistentTarget || carried.Contains(foundThing))
                    {
                        Logger.Message($"{pawn.LabelShort}: nothing more to gather, ending gather");
                        pawn.jobs.curDriver.JumpToToil(deliver);
                        return;
                    }
                    if (refused.Contains(foundThing) || notWanted.Contains(foundThing))
                    {
                        // The scanner's best remaining offer is something
                        // this trip already refused as overencumbering -
                        // the defect that crashed the game twice on
                        // 2026-09-22 (see dnbl-architecture.md section 18):
                        // re-offering a refused item forever, tripping
                        // neither exit gate. End the gather rather than
                        // retry it.
                        Logger.Message($"{pawn.LabelShort}: only already-refused items remain, ending gather");
                        pawn.jobs.curDriver.JumpToToil(deliver);
                        return;
                    }

                    // Fixed 2026-09-27, dnbl-architecture.md section 18 -
                    // same reservation gap as the storage-mode gather loop
                    // above, here for fixed-destination mode (vehicle
                    // packing, transport pods). The scanner's own
                    // JobOnThing never reserves foundThing for this pawn -
                    // its returned Job is discarded, never started, so its
                    // TryMakePreToilReservations never runs - so nothing
                    // held this item between being offered here and being
                    // picked up. Reserve it now; released in PickUpToil
                    // right after pickup. A failure is treated like an
                    // overencumber refusal: excluded from being re-offered,
                    // and the gather retries rather than ends, since the
                    // scanner may still have something else to offer.
                    if (!pawn.Map.reservationManager.Reserve(pawn, job, foundThing, errorOnFailed: false))
                    {
                        if (refused.Add(foundThing))
                        {
                            Logger.Message($"{pawn.LabelShort}: {foundThing.LabelCap} is already reserved, leaving it");
                        }
                        pawn.jobs.curDriver.JumpToToil(loopStart);
                        return;
                    }

                    job.SetTarget(TargetIndex.A, foundThing);
                    job.count = found.count > 0 ? found.count : foundThing.stackCount;
                };
                yield return askScanner;
                yield return Toils_Goto.GotoThing(TargetIndex.A, PathEndMode.ClosestTouch)
                    .FailOnDespawnedNullOrForbidden(TargetIndex.A);
                yield return PickUpToil(isPrimary: false);
                yield return Toils_Jump.Jump(loopStart);
            }
            else
            {
                yield return GatherStorageCandidatesToil();

                // Guard against an empty queue before the loop's first
                // extract: ExtractNextTargetFromQueue does nothing when the
                // queue is empty, which would otherwise leave
                // TargetIndex.A pointing at the already-picked-up (and so
                // already-despawned) primary target and send the pawn
                // walking back to it.
                Toil nextTarget = Toils_JobTransforms.ExtractNextTargetFromQueue(TargetIndex.A, false);
                yield return Toils_Jump.JumpIf(refreshClaims, () => job.targetQueueA.NullOrEmpty());
                yield return nextTarget;
                yield return Toils_Goto.GotoThing(TargetIndex.A, PathEndMode.ClosestTouch)
                    .FailOnDespawnedNullOrForbidden(TargetIndex.A);
                yield return PickUpToil(isPrimary: false);
                yield return Toils_Jump.JumpIf(nextTarget, () => !job.targetQueueA.NullOrEmpty());
            }

            yield return refreshClaims;
            yield return deliver;
            yield return moveToCarry;
            yield return Toils_Jump.JumpIf(carryToContainer, () => job.GetTarget(TargetIndex.B).HasThing);
            yield return carryToCell;
            yield return Toils_Haul.PlaceHauledThingInCell(TargetIndex.B, carryToCell, true);
            yield return finishCell;
            yield return carryToContainer;
            yield return Toils_Haul.DepositHauledThingInContainer(TargetIndex.B, TargetIndex.None);
            yield return finishContainer;
            // Never fallen into: finishContainer always jumps to `deliver`.
            // The 25-tick wait matches VF's own load job.
            yield return gotoVehicle;
            yield return Toils_General.Wait(25).WithProgressBarToilDelay(TargetIndex.B)
                .FailOnDespawnedNullOrForbidden(TargetIndex.B);
            yield return DeliverToVehicleToil(deliver);
        }

        // Picks up job's current TargetIndex.A (job.count, clamped live
        // against the pawn's remaining carry capacity) into pawn.inventory
        // - not carryTracker - and registers it as DNBL cargo. Used for the
        // primary target and for every opportunistic one alike.
        private Toil PickUpToil(bool isPrimary)
        {
            Toil toil = new Toil();
            toil.initAction = () =>
            {
                Thing thing = job.GetTarget(TargetIndex.A).Thing;
                if (thing == null || !thing.Spawned)
                {
                    return;
                }
                if (isPrimary)
                {
                    primaryTarget = thing;
                }
                if (Toils_Haul.ErrorCheckForCarry(pawn, thing))
                {
                    return;
                }

                // Q44(a), 2026-11-15, by order: never take an item another pawn
                // holds a reservation on. A forced job elsewhere can take our
                // reservation (ReservationManager.Reserve ends the holder's job
                // InterruptForced); if ours is gone, or another pawn also holds
                // one, leave the item.
                Pawn otherHolder = pawn.Map.reservationManager.FirstRespectedReserver(thing, pawn);
                if (!pawn.Map.reservationManager.ReservedBy(thing, pawn, job) || (otherHolder != null && otherHolder != pawn))
                {
                    if (refused.Add(thing))
                    {
                        Logger.Message($"{pawn.LabelShort}: {thing.LabelCap} is reserved by {(otherHolder != null && otherHolder != pawn ? otherHolder.LabelShort : "another pawn")}, leaving it");
                    }
                    return;
                }

                int want = Mathf.Min(job.count > 0 ? job.count : thing.stackCount, thing.stackCount);
                int can = MassUtility.CountToPickUpUntilOverEncumbered(pawn, thing);
                int take = Mathf.Min(want, can);

                // Section 23, item 6: never gather more for a vehicle than its
                // load list still asks for, counting what this trip already
                // holds for the same entry. Vehicle Framework's own count
                // (job.count) leaves this pawn's stuffed stacks out.
                if (take > 0 && vehicleCargo)
                {
                    int stillWanted = VehicleCompat.StillWanted(job.targetB.Thing, thing, carried);
                    int others = 0;
                    if (stillWanted >= 0)
                    {
                        // Units other pawns were handed or carry for this
                        // vehicle (VehicleClaims, section 45) or on VF load jobs (83).
                        others = VehicleCompat.OthersBringing(pawn, job.targetB.Thing, VehicleCompat.EntryKey(job.targetB.Thing, thing));
                        stillWanted = Mathf.Max(0, stillWanted - others);
                    }
                    if (stillWanted >= 0 && stillWanted < take)
                    {
                        if (stillWanted <= 0)
                        {
                            if (notWanted.Add(thing))
                            {
                                Logger.Message($"{pawn.LabelShort}: {job.targetB.Thing.LabelShort} wants no more {thing.def.label} beyond what this trip carries and what other pawns already carry to it ({others}), leaving {thing.LabelCap}");
                            }
                            if (pawn.Map.reservationManager.ReservedBy(thing, pawn, job))
                            {
                                pawn.Map.reservationManager.Release(thing, pawn, job);
                            }
                            return;
                        }
                        Logger.Message($"{pawn.LabelShort}: {job.targetB.Thing.LabelShort} still wants {stillWanted} {thing.def.label} (other pawns already carry {others}), taking {stillWanted} instead of {take}");
                        take = stillWanted;
                    }
                }

                if (take <= 0)
                {
                    // Once per item per trip, not once per loop iteration -
                    // this item is now in `refused` and the scanner will
                    // not be allowed to re-offer it for the rest of the
                    // trip (see askScanner). Guard the log too, in case
                    // something offers the same Thing again some other way.
                    if (refused.Add(thing))
                    {
                        LogOverencumberSkipThrottled(pawn, thing, $"{pawn.LabelShort}: {thing.LabelCap} would overencumber, leaving it");
                    }
                    // Same release as below - an opportunistic item reserved
                    // in GatherStorageCandidatesToil or the askScanner loop
                    // that turns out refused here must not stay reserved by
                    // this pawn for the rest of the trip; the job-end
                    // cleanup would release it eventually, but there is no
                    // reason to make some other pawn wait that long.
                    if (pawn.Map.reservationManager.ReservedBy(thing, pawn, job))
                    {
                        pawn.Map.reservationManager.Release(thing, pawn, job);
                    }
                    return;
                }

                Thing picked = thing.SplitOff(take);
                // No merge, 2026-10-09 (section 23, item 6): merging into a
                // stack already in the pack destroyed `picked`, which `carried`
                // and the cargo registry still pointed at, so the trip
                // delivered nothing. The pawn's own stacks also stay separate
                // from cargo this way.
                pawn.inventory.GetDirectlyHeldThings().TryAdd(picked, false);
                CargoComp?.Register(picked);
                carried.Add(picked);
                RefreshClaims();
                ItemLedger.Added(pawn, picked, SweepManager.CurrentOrderIdOrNull(pawn));
                if (!isPrimary)
                {
                    opportunisticPicked++;
                }

                // Fixed 2026-09-27, dnbl-architecture.md section 18.
                // Release whatever reservation covered this item - the
                // primary's own pre-toil reservation (TryMakePreToilReservations
                // above, on job.targetA before any toil ran), or the one
                // just taken on it in GatherStorageCandidatesToil or the
                // fixed-destination askScanner loop for an opportunistic
                // item. The item is off the map now (or reduced to
                // whatever's left of its stack); holding the reservation
                // any longer only blocks other pawns from the remainder for
                // no reason. Mirrors vanilla's own Toils_Haul.StartCarryThing,
                // which does the identical ReservedBy-guarded Release after
                // a partial pickup (verified by ildasm against
                // lib\Assembly-CSharp.dll).
                if (pawn.Map.reservationManager.ReservedBy(thing, pawn, job))
                {
                    pawn.Map.reservationManager.Release(thing, pawn, job);
                }

                Logger.Message($"{pawn.LabelShort} stuffed {picked.LabelCap} into inventory ({MassUtility.EncumbrancePercent(pawn):P0} full)");
            };
            return toil;
        }

        // Storage mode only. One-shot batch scan of the map's haulables,
        // nearest first from the pawn's current position (standing at the
        // primary item, having just picked it up) - PUAH's own outward-sort
        // is the model. Filtered through the same vanilla gate every
        // ordinary automatic haul uses, so nothing here second-guesses
        // vanilla about what is haulable.
        private Toil GatherStorageCandidatesToil()
        {
            Toil toil = new Toil();
            toil.initAction = () =>
            {
                // Held in locals, fixed 2026-10-02 - Bag, 18:58:20, a
                // NullReferenceException from this toil's initAction at the
                // reserve-then-add step (the installed build already had the
                // 2026-09-28 queue guard, so the fault was a different
                // dereference there: job, job.targetQueueA or pawn.Map
                // going null after ReservationManager.Reserve, which can
                // reenter vanilla's job machinery for a player-forced job).
                // Which of the three could not be told from the log. None is
                // re-read after Reserve now; the pawn's spawned state is
                // checked each pass instead.
                Job thisJob = job;
                Map map = pawn.Map;
                var queue = new List<LocalTargetInfo>();
                var counts = new List<int>();
                job.targetQueueA = queue;
                job.countQueue = counts;

                if (opportunisticPicked >= MaxOpportunisticItems || MassUtility.EncumbrancePercent(pawn) >= 1f)
                {
                    return;
                }

                IntVec3 origin = pawn.Position;
                var candidates = new List<Thing>(map.listerHaulables.ThingsPotentiallyNeedingHauling());
                candidates.Sort((a, b) =>
                    (a.Position - origin).LengthHorizontalSquared.CompareTo((b.Position - origin).LengthHorizontalSquared));

                float rangeSquared = MaxOpportunisticScanRange * MaxOpportunisticScanRange;
                int added = 0;
                foreach (Thing candidate in candidates)
                {
                    if (added >= MaxOpportunisticItems - opportunisticPicked || MassUtility.EncumbrancePercent(pawn) >= 1f)
                    {
                        break;
                    }
                    if (candidate == null || !pawn.Spawned || pawn.Map != map || thisJob == null)
                    {
                        Logger.Message($"{pawn.LabelShort}: stuffing gather stopped - the pawn or its job is no longer in place (pawn spawned {pawn.Spawned}, job {(thisJob == null ? "null" : "set")}), ending gather with what is already carried");
                        return;
                    }
                    if (carried.Contains(candidate))
                    {
                        continue;
                    }
                    if ((candidate.Position - origin).LengthHorizontalSquared > rangeSquared)
                    {
                        continue;
                    }
                    if (!HaulAIUtility.PawnCanAutomaticallyHaulFast(pawn, candidate, true))
                    {
                        continue;
                    }
                    if (MassUtility.WillBeOverEncumberedAfterPickingUp(pawn, candidate, 1))
                    {
                        continue;
                    }

                    // Q43, 2026-11-15, by order: skip an item no storage accepts - it
                    // would only be dropped at delivery and picked up again by the next
                    // trip. One log line per item type per trip.
                    if (!StoreUtility.TryFindBestBetterStorageFor(candidate, pawn, map, StoragePriority.Unstored, pawn.Faction, out IntVec3 _, out IHaulDestination _))
                    {
                        if (noStorageLogged.Add(candidate.def))
                        {
                            Logger.Message($"{pawn.LabelShort}: not picking up {candidate.def.label} on the way - no storage accepts it (one line per item type per trip)");
                        }
                        continue;
                    }

                    // Fixed 2026-09-27, dnbl-architecture.md section 18 -
                    // "X tried to start carry Y which isn't spawned" seen in
                    // Player.log for steel, corn, meat, cloth, silver and
                    // hay. PawnCanAutomaticallyHaulFast above only calls
                    // ReservationManager.CanReserve (verified by ildasm
                    // against lib\Assembly-CSharp.dll,
                    // Verse.AI.HaulAIUtility line 81) - a check, not a
                    // claim. Nothing held this candidate between this scan
                    // and its turn in the queue, so a vanilla hauler could
                    // reserve and start walking to the same item, and this
                    // pawn would still take it first when its turn came,
                    // despawning it out from under the other pawn's already
                    // running StartCarryThing toil
                    // (Verse.AI.Toils_Haul.ErrorCheckForCarry, verified by
                    // ildasm as the exact source of that log line). Reserve
                    // it now for the rest of this trip; released in
                    // PickUpToil right after the item is actually picked
                    // up. A failure here means another pawn won the race in
                    // the instant since the check above - skip the
                    // candidate, no error (errorOnFailed: false - CanReserve
                    // already filtered the ordinary case just above).
                    if (!map.reservationManager.Reserve(pawn, thisJob, candidate, errorOnFailed: false))
                    {
                        continue;
                    }

                    // Fixed 2026-09-28, dnbl-architecture.md section 18 -
                    // Clever's NullReferenceException. job.targetQueueA was
                    // set fresh at the top of this same initAction (above)
                    // but was found null again here, mid-loop - something
                    // else reset this Job's queues while this toil was
                    // still running (a concurrent job hand-out is the
                    // suspect; not confirmed). Rather than crash the toil,
                    // log and stop gathering - the primary item is already
                    // in `carried`/inventory, so the trip still delivers it;
                    // the queue-empty toils after this one already treat a
                    // null queue as empty via NullOrEmpty().
                    if (thisJob.targetQueueA == null || thisJob.countQueue == null)
                    {
                        Logger.Message($"{pawn.LabelShort}: stuffing job's target queue vanished mid-gather - job was likely replaced concurrently, ending gather with what is already carried");
                        return;
                    }

                    queue.Add(candidate);
                    counts.Add(candidate.stackCount);
                    added++;
                }
            };
            return toil;
        }

        // Picks the next carried item and its destination (fixed, for
        // vehicle packing, or recomputed per item via StoreUtility for
        // storage mode), reserves it, and jumps into the carry-and-deliver
        // toils. Ends the job once nothing is left to deliver.
        private void ConfigureDeliverToil(Toil deliver, Toil moveToCarry, Toil gotoVehicle, bool fixedDestination)
        {
            deliver.initAction = () =>
            {
                // Hard backstop, checked before anything else this toil
                // does: if `deliver` keeps being re-entered without an
                // actual delivery happening, something is looping without
                // progress - regardless of which path (fixed-destination
                // gather, a reservation failure, or anything else) is
                // driving the re-entry.
                if (destinationsUsed == lastDeliverEntryDestinationsUsed)
                {
                    stuckDeliveryAttempts++;
                    if (stuckDeliveryAttempts > MaxStuckDeliveryAttempts)
                    {
                        Logger.Message($"{pawn.LabelShort}: delivery capped at {MaxStuckDeliveryAttempts} attempts without a delivery succeeding, ending stuffing trip");
                        EndJobWith(JobCondition.Incompletable);
                        return;
                    }
                }
                else
                {
                    stuckDeliveryAttempts = 0;
                }
                lastDeliverEntryDestinationsUsed = destinationsUsed;

                carried.RemoveAll(t => t == null || t.Destroyed || !pawn.inventory.innerContainer.Contains(t));

                if (carried.Count == 0)
                {
                    FinishTripAndEndJob(JobCondition.Succeeded);
                    return;
                }

                // Section 70: the pod/vehicle left the map - everything
                // carried goes to storage instead of to the gone target.
                bool targetGone = fixedDestination && FixedTargetGone();
                if (targetGone)
                {
                    NoteFixedTargetGone("on the way to deliver");
                }

                Thing next = carried[0];
                LocalTargetInfo dest;

                bool toFixed = fixedDestination && !targetGone && !toStorage.Contains(next);
                if (toFixed)
                {
                    dest = fixedTarget;

                    // Section 23, item 6. No reservation (VF's own load job
                    // reserves only the item, so several pawns deliver at
                    // once) and no vanilla owner probe. Reach and forbidden
                    // are checked once per trip, not per stack.
                    if (vehicleCargo)
                    {
                        if (!vehicleReachChecked)
                        {
                            vehicleReachChecked = true;
                            bool reachable = pawn.CanReach(dest, PathEndMode.Touch, Danger.Deadly);
                            bool forbidden = dest.Thing.IsForbidden(pawn);
                            if (!reachable || forbidden)
                            {
                                Logger.Message($"{pawn.LabelShort}: delivery to {dest.Thing.LabelShort} will fail - reachable: {reachable}, forbidden: {forbidden}; taking {carried.Count} stack(s) to storage instead");
                                toStorage.UnionWith(carried);
                                pawn.jobs.curDriver.JumpToToil(deliver);
                                return;
                            }
                        }

                        string why = VehicleCompat.WhyNotWanted(dest.Thing, next);
                        if (why != null)
                        {
                            SendToStorage(next, $"{dest.Thing.LabelShort} will not take it: {why}");
                            pawn.jobs.curDriver.JumpToToil(deliver);
                            return;
                        }
                        job.SetTarget(TargetIndex.A, next);
                        job.SetTarget(TargetIndex.B, dest);
                        pawn.jobs.curDriver.JumpToToil(gotoVehicle);
                        return;
                    }
                }
                else if (StoreUtility.TryFindBestBetterStorageFor(next, pawn, pawn.Map, StoragePriority.Unstored, pawn.Faction, out IntVec3 cell, out IHaulDestination haulDestination))
                {
                    // Classify the destination the way vanilla does - fixed
                    // 2026-09-22, dnbl-architecture.md section 18. Verified
                    // against lib\Assembly-CSharp.dll: both of vanilla's own
                    // equivalent call sites, HaulAIUtility.HaulToStorageJob
                    // and Pawn_JobTracker's opportunistic-haul search, check
                    // ISlotGroupParent first for cell storage and only then
                    // treat a Thing as a container, and only when
                    // ThingOwnerUtility.TryGetInnerInteractableThingOwner
                    // (Verse, extension on Thing) returns non-null. A bare
                    // `is Thing` test is not enough: Building_Storage - a
                    // nutrient paste hopper, or an ordinary shelf - is a
                    // Thing and an ISlotGroupParent but not an IThingHolder,
                    // so it has no ThingOwner and must be delivered to as
                    // cell storage, never routed into
                    // Toils_Haul.DepositHauledThingInContainer, which can
                    // never succeed for it. This was the real cause of the
                    // 2026-09-22 crashes - the hopper case reached this line
                    // as a storage-mode delivery, not as a
                    // HaulToContainerJob call, which is why the hopper-def
                    // decline in HaulToContainerJobPatch.Postfix
                    // (Patches/HaulInterceptPatch.cs) never saw it.
                    if (haulDestination is ISlotGroupParent)
                    {
                        dest = cell;
                    }
                    else if (haulDestination is Thing containerThing && containerThing.TryGetInnerInteractableThingOwner() != null)
                    {
                        dest = containerThing;
                    }
                    else
                    {
                        // Mirrors vanilla's own Log.Error fallback in
                        // HaulToStorageJob for a haulDestination it can't
                        // classify either way - should not happen given the
                        // two checks above, but never silently misroute.
                        DropAndSkip(next, "destination could not be classified as cell or container storage");
                        pawn.jobs.curDriver.JumpToToil(deliver);
                        return;
                    }
                }
                else
                {
                    DropAndSkip(next, "no destination found for it");
                    pawn.jobs.curDriver.JumpToToil(deliver);
                    return;
                }

                // Fixed 2026-09-24, dnbl-architecture.md section 18 (defect 1
                // of two). Vanilla's own RimWorld.JobDriver_HaulToTransporter
                // never reserves the transporter/pod itself - verified by
                // ildasm against lib\Assembly-CSharp.dll: its
                // TryMakePreToilReservations only calls
                // ReservationUtility.ReserveAsManyAsPossible on the item
                // queues, and Notify_Starting only reserves the item
                // (job.targetA). Before this fix, this toil reserved `dest`
                // with the ordinary single-claimant reservation regardless of
                // what it was, so the first colonist to reach a transport pod
                // locked it and every other colonist loading the same pod
                // failed this Reserve call, dropped their cargo and ended
                // their trip. Skipping the reservation for a transporter
                // destination only - never for a vehicle or any other
                // destination, whose concurrency is unverified - matches
                // vanilla exactly. FinishDeliveryToil below already guards
                // its Release with ReservedBy, so nothing there needed to
                // change.
                bool isTransporterDestination = toFixed && dest.Thing != null
                    && dest.Thing.TryGetComp<CompTransporter>() != null;

                if (isTransporterDestination)
                {
                    if (!transporterReserveSkipLogged)
                    {
                        transporterReserveSkipLogged = true;
                        Logger.Message($"{pawn.LabelShort}: not reserving {dest.Thing.LabelShort} - matches vanilla transport pod loading, which reserves only the item");
                    }
                }
                else if (!pawn.Map.reservationManager.Reserve(pawn, job, dest))
                {
                    // A reservation failure ends the trip - fixed
                    // 2026-09-22, third defect that night (dnbl-architecture.md
                    // section 18). Before this fix the failing item was
                    // dropped and `deliver` was re-entered on the very same
                    // carried list, which tried the very same destination
                    // again for the next item: for a fixed-destination trip
                    // (job.targetB never changes) every remaining carried
                    // item failed the identical reservation, one drop line
                    // each - 288 lines across three pawns in two minutes
                    // live. The destination is not coming back this trip,
                    // so stop asking it.
                    EndTripAfterReservationFailure();
                    return;
                }

                // 2026-10-06 (dnbl-architecture.md section 23, 2.3 follow-up):
                // every fixed-destination job to the vehicle "Resupplier"
                // ended Incompletable after the item reached the carry
                // tracker, 286 jobs and no delivery. Vanilla's carry-to-
                // container toil fails the job when the destination's
                // ThingOwner will not accept the item, or the pather cannot
                // reach it. Say which, once per delivery attempt, only when
                // one of the two is true.
                if (toFixed && dest.Thing != null)
                {
                    ThingOwner destOwner = dest.Thing.TryGetInnerInteractableThingOwner();
                    bool accepts = destOwner != null && destOwner.CanAcceptAnyOf(next);
                    bool reachable = pawn.CanReach(dest, PathEndMode.Touch, Danger.Deadly);
                    if (!accepts || !reachable)
                    {
                        Logger.Message($"{pawn.LabelShort}: delivery to {dest.Thing.LabelShort} will fail - owner {(destOwner == null ? "none" : destOwner.GetType().Name)} accepts {next.LabelCap}: {accepts}, reachable: {reachable}, forbidden: {dest.Thing.IsForbidden(pawn)}");
                    }
                }

                job.SetTarget(TargetIndex.A, next);
                job.SetTarget(TargetIndex.B, dest);
                pawn.jobs.curDriver.JumpToToil(moveToCarry);
            };
        }

        private void DropAndSkip(Thing thing, string reason)
        {
            // Q43, 2026-11-15, by order: the label is read before the drop; a stack
            // that merges into one on the ground reads as the smaller count after it
            // (x100 was logged as x97).
            string labelBeforeDrop = thing.LabelCap;
            LeftoverCargo.NoteForcedDrop(pawn, job, thing, reason);
            pawn.inventory.innerContainer.TryDrop(thing, pawn.Position, pawn.Map, ThingPlaceMode.Near, out _);
            ItemLedger.Dropped(pawn, thing, reason, true);
            CargoComp?.Unregister(thing);
            carried.Remove(thing);
            Logger.Message($"{pawn.LabelShort}: {reason} - dropped {labelBeforeDrop} near itself");
        }

        // Section 70. True when this is a fixed-destination trip and its
        // destination (transport pod, vehicle) is destroyed, despawned or on
        // another map. A launched pod is Destroyed by CompLaunchable.TryLaunch.
        // A null target counts as gone: a pod destroyed before a save loads
        // back as no target at all.
        private bool FixedTargetGone()
        {
            Thing target = fixedTarget.Thing;
            return job != null && job.haulMode == HaulMode.ToContainer
                && (target == null || target.Destroyed || !target.Spawned || target.Map != pawn.Map);
        }

        // Section 70. Once per job: everything carried goes to storage, the
        // pawn's queued jobs for the gone target are dropped, and the order
        // ends when this job has (EndOrderWhenJobEnds, as the gather loop's
        // fault path does). One line.
        private void NoteFixedTargetGone(string where)
        {
            if (fixedTargetGoneNoted)
            {
                return;
            }
            fixedTargetGoneNoted = true;
            Thing gone = fixedTarget.Thing;
            toStorage.UnionWith(carried);
            // A null target must not match every queued job with no thing
            // target: only our own container trips that lost theirs.
            int dropped = gone == null ? DropQueuedTargetlessTrips(pawn) : DropQueuedJobsFor(pawn, gone);
            string label = gone?.LabelShort ?? "the target";
            Logger.Always($"{Logger.Who(pawn)}: {label} left the map ({where}) - taking {carried.Count} carried stack(s) to storage, dropped {dropped} queued job(s) for it, ending the trip");
            pawn.Map?.GetComponent<SweepManager>()?.EndOrderWhenJobEnds(pawn, job, $"target launched/left the map ({label})");
        }

        // Section 70, called by SweepManager.TryEndGoneTargetOrder from its
        // 60-tick pass. Sends the running trip straight to `deliver`, which
        // routes every carried stack to storage. Our cargo in the hands is
        // put back in the pack first so `deliver` keeps track of it. Returns
        // false when there is nothing to do (target still there, or already
        // handled).
        internal bool AbandonGoneFixedTarget()
        {
            if (ended || fixedTargetGoneNoted || deliverToil == null || !FixedTargetGone())
            {
                return false;
            }

            NoteFixedTargetGone("seen by the order's 60-tick check");

            Thing inHands = pawn.carryTracker?.CarriedThing;
            CompDnblCargo comp = CargoComp;
            if (inHands != null && comp != null && comp.IsCarrying(inHands) && pawn.inventory != null)
            {
                pawn.carryTracker.innerContainer.TryTransferToContainer(inHands, pawn.inventory.innerContainer, inHands.stackCount, false);
                if (pawn.inventory.innerContainer.Contains(inHands))
                {
                    if (!carried.Contains(inHands))
                    {
                        carried.Add(inHands);
                    }
                    toStorage.Add(inHands);
                }
            }

            JumpToToil(deliverToil);
            return true;
        }

        // Section 39 item A. Removes the pawn's queued jobs aimed at the
        // target (as A or B). Returns how many were removed.
        internal static int DropQueuedJobsFor(Pawn pawn, Thing target)
        {
            int removed = 0;
            if (pawn.jobs?.jobQueue == null)
            {
                return 0;
            }
            pawn.jobs.jobQueue.RemoveAll(pawn, j =>
            {
                bool hit = j != null && (j.targetA.Thing == target || j.targetB.Thing == target);
                if (hit) { removed++; }
                return hit;
            });
            return removed;
        }

        // Section 70. The same removal as DropQueuedJobsFor, for a target that
        // loaded as nothing: queued container trips of ours with no target.
        private static int DropQueuedTargetlessTrips(Pawn pawn)
        {
            int removed = 0;
            if (pawn.jobs?.jobQueue == null)
            {
                return 0;
            }
            pawn.jobs.jobQueue.RemoveAll(pawn, j =>
            {
                bool hit = j != null && j.def == DnblJobDefOf.StuffAndHaul
                    && j.haulMode == HaulMode.ToContainer && j.targetB.Thing == null;
                if (hit) { removed++; }
                return hit;
            });
            return removed;
        }

        // Section 23, item 6. A stack the vehicle will not take (no longer
        // wanted, or none of it went in) stays in `carried` but is marked
        // for storage: `deliver` then finds it a storage destination like a
        // storage-mode trip, so the pawn does not carry it on into the next
        // trip. With no storage it is dropped near the pawn (DropAndSkip).
        private void SendToStorage(Thing thing, string reason)
        {
            toStorage.Add(thing);
            RefreshClaims();
            Logger.Message($"{pawn.LabelShort}: not delivering {thing.LabelCap} to the vehicle - {reason}; taking it to storage");
        }

        // Section 23, item 6. Standing at the vehicle: hands the stack over
        // through VehicleCompat.DeliverToVehicle (VF's own AddOrTransfer and
        // load-list bookkeeping), then the same bookkeeping as
        // FinishDeliveryToil, and back to `deliver` for the next stack.
        private Toil DeliverToVehicleToil(Toil deliver)
        {
            Toil toil = new Toil();
            toil.initAction = () =>
            {
                Thing item = job.GetTarget(TargetIndex.A).Thing;
                Thing vehicle = job.GetTarget(TargetIndex.B).Thing;
                if (item == null || item.Destroyed || !pawn.inventory.innerContainer.Contains(item))
                {
                    // `deliver` prunes it from `carried`; nothing is held to keep.
                    CargoComp?.Unregister(item);
                    pawn.jobs.curDriver.JumpToToil(deliver);
                    return;
                }

                string vehicleLabel = vehicle?.LabelShort ?? "the vehicle";
                int asked = item.stackCount;
                int added = VehicleCompat.DeliverToVehicle(pawn, vehicle, item, out int pendingLeft, out string reason);
                if (added <= 0)
                {
                    SendToStorage(item, $"{vehicleLabel} took none: {reason}");
                    pawn.jobs.curDriver.JumpToToil(deliver);
                    return;
                }

                destinationsUsed++;
                ItemLedger.Delivered(pawn, item, added, vehicleLabel + " (vehicle cargo)");
                Logger.Message($"{pawn.LabelShort}: delivered {item.def.label} x{added} to {vehicleLabel}, {pendingLeft} still pending for it");
                if (pawn.inventory.innerContainer.Contains(item))
                {
                    // The rest stays in `carried`. If another entry (or the
                    // same one) still wants it, `deliver` offers it again
                    // straight away; if not, `deliver` sends it to storage.
                    Logger.Message($"{pawn.LabelShort}: {vehicleLabel} took {added} of {asked} {item.def.label}, {item.stackCount} left in the pack");
                }
                else
                {
                    carried.Remove(item);
                    CargoComp?.Unregister(item);
                }
                RefreshClaims();
                pawn.jobs.curDriver.JumpToToil(deliver);
            };
            return toil;
        }

        // Rebuilds this pawn's claims on the job's vehicle from what it holds
        // now: stacks still in the pack that are not headed for storage.
        // Units delivered, dropped or sent to storage stop counting.
        private void RefreshClaims()
        {
            // fixedTarget, not targetB: a trip on its way to storage has a cell there
            Thing vehicle = fixedTarget.Thing;
            if (!vehicleCargo || vehicle == null)
            {
                return;
            }
            claimVehicle = vehicle;
            var held = new Dictionary<object, int>();
            foreach (Thing t in carried)
            {
                if (t == null || t.Destroyed || toStorage.Contains(t) || pawn.inventory == null || !pawn.inventory.innerContainer.Contains(t))
                {
                    continue;
                }
                object key = VehicleCompat.EntryKey(vehicle, t);
                if (key != null)
                {
                    held[key] = (held.TryGetValue(key, out int n) ? n : 0) + t.stackCount;
                }
            }
            foreach (object key in claimedKeys.ToList())
            {
                if (!held.ContainsKey(key))
                {
                    VehicleClaims.Set(pawn, vehicle, key, 0);
                    claimedKeys.Remove(key);
                }
            }
            foreach (KeyValuePair<object, int> pair in held)
            {
                VehicleClaims.Set(pawn, vehicle, pair.Key, pair.Value);
                claimedKeys.Add(pair.Key);
            }
        }

        // The job really started (see TryMakePreToilReservations): record
        // this pawn's share of the primary target's entry as a claim and seed
        // claimedKeys with it, so a primary that is refused at pickup is
        // cleared by the next RefreshClaims.
        private void RecordStartClaim()
        {
            Thing vehicle = job?.targetB.Thing;
            Thing primary = job?.targetA.Thing;
            if (job == null || job.haulMode != HaulMode.ToContainer || primary == null || vehicle == null
                || !VehicleCompat.IsCargoLoadingWork(job.workGiverDef) || !VehicleCompat.IsVehicle(vehicle))
            {
                return;
            }
            object key = VehicleCompat.EntryKey(vehicle, primary);
            if (key == null)
            {
                return;
            }
            claimVehicle = vehicle;
            claimedKeys.Add(key);
            VehicleClaims.Set(pawn, vehicle, key, Mathf.Min(job.count > 0 ? job.count : primary.stackCount, primary.stackCount));
        }

        // Instant toil placed once, ahead of `deliver`: after a load a
        // resumed job already holds cargo, which must be claimed again.
        private Toil RefreshClaimsToil()
        {
            Toil toil = new Toil();
            toil.defaultCompleteMode = ToilCompleteMode.Instant;
            toil.initAction = RefreshClaims;
            return toil;
        }

        // Everything still in the pawn's inventory when a destination
        // reservation fails is dropped here, in one line - it cannot be
        // carried forever, and delivery has already proved it cannot be
        // placed this trip. One summary line with a count, not DropAndSkip
        // per stack, is the point of this method: the old per-item path is
        // exactly what produced 288 near-identical log lines in two
        // minutes on 2026-09-22.
        private void EndTripAfterReservationFailure()
        {
            int remaining = carried.Count;
            if (remaining > 0)
            {
                foreach (Thing thing in carried)
                {
                    LeftoverCargo.NoteForcedDrop(pawn, job, thing, "no destination could be reserved");
                    pawn.inventory.innerContainer.TryDrop(thing, pawn.Position, pawn.Map, ThingPlaceMode.Near, out _);
                    ItemLedger.Dropped(pawn, thing, "no destination could be reserved", true);
                    CargoComp?.Unregister(thing);
                }
                carried.Clear();
                Logger.Message($"{pawn.LabelShort}: could not reserve a destination - dropped {remaining} carried item(s) and ending stuffing trip");
            }
            FinishTripAndEndJob(JobCondition.Incompletable);
        }

        // Stuck-cargo fix, dnbl-architecture.md section 19 - the
        // AddFinishAction registered in MakeNewToils. Fires once, on every
        // way this job can end, after any of this driver's own toils have
        // already had their chance to drain `carried`. A no-op on the
        // normal endings, where it is already empty by now; the one path
        // this exists for is everything else (an interrupt, an exception,
        // a replacement job) that ends the job without running any of
        // them.
        private void ReleaseAnyStuckCargo(JobCondition condition)
        {
            // Over-fetch tally (section 45): whatever this pawn was handed or
            // carried for a vehicle stops counting the moment its job ends.
            int claimReleased = VehicleClaims.ReleasePawn(pawn, claimVehicle);
            if (claimReleased > 0)
            {
                Logger.Message($"{pawn.LabelShort}: stuffing job ended ({condition}), released its claim of {claimReleased} unit(s) on the vehicle's load");
            }

            // Order 4.2, 2026-10-06 (dnbl-architecture.md section 23): an
            // ending that did not go through FinishTripAndEndJob (an
            // Incompletable from outside the toils) used to record no
            // zero-progress suppression, so the same pawn was handed the same
            // job straight away. Same table, same duration.
            string suppressNote = "";
            // Only a failure ending counts: a player order, a draft or a need
            // interrupt is not the job failing, and must not hold back the
            // same order for 30 seconds.
            bool failed = condition == JobCondition.Incompletable || condition == JobCondition.Errored;
            if (failed && !zeroProgressRecorded && destinationsUsed == 0 && primaryTarget != null
                && cargoOnlyLayout != 1)
            {
                RecordZeroProgress(pawn, primaryTarget, ExternalEndingSuppressionTicks);
                zeroProgressRecorded = true;
                suppressNote = $"; delivered nothing - suppressing a same-target stuffing job for {ExternalEndingSuppressionTicks} ticks";
            }

            // Section 70 review: vanilla's pather or carry-to-container check
            // usually fails the trip within a tick of the launch, before the
            // 60-tick check sees it. Mark the order to end with this job (the
            // EndCurrentJob postfix runs after this finish action) and drop
            // the queued jobs for the gone target before the next job starts.
            bool targetGone = FixedTargetGone();
            if (targetGone && !fixedTargetGoneNoted && pawn.Spawned)
            {
                NoteFixedTargetGone("the trip failed on the way");
            }

            if (carried.Count == 0)
            {
                if (suppressNote.Length > 0)
                {
                    Logger.Message($"{pawn.LabelShort}: stuffing job ended ({condition}) with nothing carried{suppressNote}");
                }
                // Items of this pawn in the ledger can outlive `carried`
                // (replaced job, thrown-away job): say so on every ending.
                ItemLedger.JobEnded(pawn, job?.loadID ?? 0, condition.ToString());
                return;
            }

            List<Thing> stuck = new List<Thing>(carried);
            string names = string.Join(", ", stuck.Select(t => t.LabelCap));

            int toilIndex = CurToilIndex;
            string toil = HaveCurToil ? CurToilString : "none";

            // Fixed 2026-10-09 (section 23, item 6): drop first, unregister
            // only what was dropped or is no longer held. This used to
            // unregister first and drop only from the inventory, so a stack
            // in the carry tracker, or any stack the pawn could not drop,
            // stayed in the pawn unregistered, where nothing would ever take
            // it out again (~12 pawns kept 30-75 wood). A stack still held
            // stays registered for SweepManager.DropRegisteredCargoOnLeaving.
            // Q44(b), 2026-11-15, by order: on an interrupt the cargo in the pack
            // is kept (registered, so vanilla does not dump it) for the next job
            // to deliver; KeptCargo guarantees it still leaves the pack - sent to
            // storage after KeptCargo.DeliverAfterTicks, dropped after
            // KeptCargo.DropAfterTicks. Other endings drop at once as before.
            // Section 70 (2026-12-18): a trip whose pod/vehicle left the map
            // fails on vanilla's own checks (pather, carry-to-container) before
            // any toil of ours can redirect it. That is not a reason to drop the
            // cargo on the floor either: it is kept the same way, and our cargo
            // in the hands goes back into the pack first.
            bool keepForNextJob = (condition == JobCondition.InterruptForced || condition == JobCondition.InterruptOptional || targetGone)
                && pawn.Spawned && !pawn.Dead && !pawn.Downed;
            int dropped = 0;
            int kept = 0;
            int keptForLater = 0;
            foreach (Thing thing in stuck)
            {
                int stackBeforeDrop = thing.stackCount;
                bool inInventory = pawn.inventory != null && pawn.inventory.innerContainer.Contains(thing);
                bool inHands = pawn.carryTracker != null && pawn.carryTracker.innerContainer.Contains(thing);
                if (keepForNextJob && targetGone && inHands && pawn.inventory != null)
                {
                    pawn.carryTracker.innerContainer.TryTransferToContainer(thing, pawn.inventory.innerContainer, thing.stackCount, false);
                    inInventory = pawn.inventory.innerContainer.Contains(thing);
                    inHands = !inInventory && pawn.carryTracker.innerContainer.Contains(thing);
                }
                if (keepForNextJob && inInventory)
                {
                    keptForLater++;
                    continue;
                }
                if (inInventory || inHands)
                {
                    if (pawn.Spawned && pawn.Map != null)
                    {
                        if (inInventory)
                        {
                            pawn.inventory.innerContainer.TryDrop(thing, pawn.Position, pawn.Map, ThingPlaceMode.Near, out _);
                        }
                        else
                        {
                            pawn.carryTracker.TryDropCarriedThing(pawn.Position, ThingPlaceMode.Near, out _);
                        }
                    }
                    if ((pawn.inventory != null && pawn.inventory.innerContainer.Contains(thing))
                        || (pawn.carryTracker != null && pawn.carryTracker.innerContainer.Contains(thing)))
                    {
                        kept++;
                        continue;
                    }
                    dropped++;
                    // only a drop that really happened is batched; count taken before the drop, a merge empties the stack
                    LeftoverCargo.NoteForcedDrop(pawn, job, thing, "job ended: " + condition, stackBeforeDrop);
                    ItemLedger.Dropped(pawn, thing, $"stuffing job ended ({condition})", true);
                }
                CargoComp?.Unregister(thing);
            }
            carried.Clear();
            ItemLedger.JobEnded(pawn, job?.loadID ?? 0, condition.ToString());
            string keptLaterNote = "";
            if (keptForLater > 0)
            {
                KeptCargo.Keep(pawn, keptForLater, condition.ToString());
                keptLaterNote = ", kept " + keptForLater + " in the pack for the next job to deliver";
            }

            // Order 4.4, corrected 2026-10-11: where each item is NOW, read
            // after the drops. It used to be read before them, so a stack the
            // job then dropped was still reported "in inventory" (Pavel's bow).
            // A dropped stack that merged into another on the ground is no
            // longer this exact Thing, so it shows as "gone (merged or moved)".
            string where = string.Join(", ", stuck.Select(t =>
            {
                if (pawn.inventory != null && pawn.inventory.innerContainer.Contains(t))
                {
                    return t.LabelCap + " in inventory";
                }
                if (pawn.carryTracker != null && pawn.carryTracker.innerContainer.Contains(t))
                {
                    return t.LabelCap + " in carry tracker";
                }
                return t.Spawned ? t.LabelCap + " on the ground at " + t.Position : t.LabelCap + " gone (merged or moved)";
            }));

            string keptNote = kept == 0 ? "" : $", {kept} could not be dropped ({(pawn.Spawned ? "drop failed" : "pawn not spawned")}) and stay registered as DNBL cargo";
            Logger.Message($"{pawn.LabelShort}: stuffing job ended ({condition}) in toil {toilIndex} ({toil}) with {names} still undelivered - dropped {dropped} near itself{keptLaterNote}{keptNote}; item locations: {where}{suppressNote}");
        }

        // Shared trip-end logging and the zero-progress backstop - used by
        // both the ordinary "nothing left to carry" ending and the
        // reservation-failure ending above, so both go through the same
        // suppression check and the same one summary line.
        private void FinishTripAndEndJob(JobCondition condition)
        {
            // Zero-progress backstop - dnbl-architecture.md section 18.
            // Originally fixed 2026-09-22 for the same-tick crash, keyed on
            // destinationsUsed == 0 && opportunisticPicked == 0. Widened
            // the same night, third defect: a trip can pick up a full load
            // of eight items and still deliver none of them, if every
            // delivery fails to reserve a destination - opportunisticPicked
            // being nonzero proves the gather side worked, not that the
            // trip accomplished anything. The measure that matters is
            // whether anything was ever delivered.
            bool zeroProgress = destinationsUsed == 0;
            string suppressNote = "";
            if (zeroProgress && primaryTarget != null)
            {
                RecordZeroProgress(pawn, primaryTarget);
                zeroProgressRecorded = true;
                suppressNote = $" - suppressing a same-target stuffing job for {ZeroProgressSuppressionTicks} ticks";
            }

            // Refusal summary belongs on this line unconditionally, not
            // only when the trip comes back empty - the same trap named in
            // CLAUDE.md section 4 (2026-09-20): a count computed on every
            // run but logged only on failure records nothing about a
            // successful trip.
            Logger.Message($"{pawn.LabelShort}: stuffing trip ended - {destinationsUsed} item(s) delivered, {opportunisticPicked} picked up opportunistically, {refused.Count} refused as overencumbering{(notWanted.Count > 0 ? $", {notWanted.Count} left because the vehicle wanted no more" : "")}{suppressNote}");
            EndJobWith(condition);
        }

        // 2026-10-11 (dnbl-architecture.md section 23 follow-up): vanilla's
        // CarryHauledThingToCell fail condition passes
        // carryTracker.CarriedThing straight to IsValidStorageFor, which
        // throws NullReferenceException when the hands are empty (seen live:
        // a minified Steel mortar left the hands while Adorbs walked to the
        // cell, the exception was logged by RimWorld and the job ended
        // Errored). The container toil has the same shape. This end
        // condition is inserted at index 0 so it is evaluated before
        // vanilla's own: with nothing in the hands the job ends
        // Incompletable with a logged reason, and vanilla's condition is
        // never reached. Fires once, because it ends the job.
        // needsTargetThing (the container toil): vanilla reads
        // targetB.Thing.Destroyed unguarded, and a job loaded mid-carry whose
        // pod was destroyed before the save has no targetB thing.
        private void GuardCarriedThing(Toil toil, bool needsTargetThing = false)
        {
            toil.endConditions.Insert(0, () =>
            {
                Pawn actor = toil.actor;
                if (needsTargetThing && actor?.jobs?.curJob != null && actor.jobs.curJob.GetTarget(TargetIndex.B).Thing == null)
                {
                    Logger.Message($"{actor.LabelShort}: the destination container is gone while carrying to it; ending the stuffing trip");
                    return JobCondition.Incompletable;
                }
                if (actor == null || actor.carryTracker == null || actor.carryTracker.CarriedThing != null)
                {
                    return JobCondition.Ongoing;
                }
                Thing target = actor.jobs?.curJob?.GetTarget(TargetIndex.A).Thing;
                string where = target == null ? "no target"
                    : target.Destroyed ? "destroyed"
                    : target.Spawned ? $"spawned at {target.Position}"
                    : actor.inventory != null && actor.inventory.innerContainer.Contains(target) ? "in the inventory"
                    : $"held by {(target.ParentHolder == null ? "nothing" : target.ParentHolder.GetType().Name)}";
                ItemLedger.NoteSeen(target, "hands-empty guard: " + where);
                Logger.Message($"{actor.LabelShort}: hands are empty while carrying to the destination - {(target == null ? "the item" : target.LabelCap)} is {where}; ending the stuffing trip");
                return JobCondition.Incompletable;
            });
        }

        private void ConfigureMoveToCarryToil(Toil moveToCarry, Toil deliver)
        {
            moveToCarry.initAction = () =>
            {
                Thing thing = job.GetTarget(TargetIndex.A).Thing;
                if (thing == null || !pawn.inventory.innerContainer.Contains(thing))
                {
                    pawn.jobs.curDriver.JumpToToil(deliver);
                    return;
                }
                ItemLedger.Ensure(pawn, thing);
                // Review fix, 2026-10-09 (section 23, item 6): hands must be
                // empty first. Whatever blocks them is put away - our own
                // cargo back into the pack (no merge, still registered),
                // anything else dropped, as vanilla drops a carried thing
                // between jobs - so the stack below never merges into the
                // pawn's own carried material and is never the thing dropped.
                Thing blocking = pawn.carryTracker.CarriedThing;
                if (blocking != null)
                {
                    bool ours = CargoComp != null && CargoComp.IsCarrying(blocking);
                    if (ours)
                    {
                        pawn.carryTracker.innerContainer.TryTransferToContainer(blocking, pawn.inventory.innerContainer, blocking.stackCount, false);
                    }
                    if (pawn.carryTracker.innerContainer.Contains(blocking))
                    {
                        pawn.carryTracker.TryDropCarriedThing(pawn.Position, ThingPlaceMode.Near, out _);
                        if (ours && !pawn.carryTracker.innerContainer.Contains(blocking))
                        {
                            ItemLedger.Dropped(pawn, blocking, "hands had to be cleared", true);
                            CargoComp.Unregister(blocking);
                            carried.Remove(blocking);
                        }
                    }
                    else if (ours && !carried.Contains(blocking))
                    {
                        carried.Add(blocking);
                    }
                    Logger.Message($"{pawn.LabelShort}: hands held {blocking.LabelCap} ({(ours ? "DNBL cargo" : "not cargo")}) before lifting {thing.LabelCap} - {(pawn.inventory.innerContainer.Contains(blocking) ? "put back in the pack" : pawn.carryTracker.innerContainer.Contains(blocking) ? "could not be put down" : "dropped near itself")}");
                }

                pawn.inventory.innerContainer.TryTransferToContainer(thing, pawn.carryTracker.innerContainer, thing.stackCount, out _);

                // The transfer's own result is not trusted: a merge returns a
                // destroyed Thing. What matters is what is now in the hands.
                // Hands were empty, so that is only ever this stack, or part
                // of it when the stack exceeded what the hands can hold.
                Thing inHands = pawn.carryTracker.CarriedThing;
                if (inHands == null)
                {
                    // Nothing moved (hands still blocked, or refused).
                    // Dropped like any other stack this driver cannot
                    // deliver; kept registered only if even the drop fails.
                    pawn.inventory.innerContainer.TryDrop(thing, pawn.Position, pawn.Map, ThingPlaceMode.Near, out _);
                    ItemLedger.Dropped(pawn, thing, "could not lift it to the hands", true);
                    if (pawn.inventory.innerContainer.Contains(thing))
                    {
                        Logger.Message($"{pawn.LabelShort}: could not lift or drop {thing.LabelCap} - left in the pack as DNBL cargo");
                    }
                    else
                    {
                        CargoComp?.Unregister(thing);
                        Logger.Message($"{pawn.LabelShort}: could not lift {thing.LabelCap} out of the inventory to deliver it - dropped it near itself");
                    }
                    carried.Remove(thing);
                    pawn.jobs.curDriver.JumpToToil(deliver);
                    return;
                }
                if (inHands != thing)
                {
                    // A split: the rest stays in the pack, registered and in
                    // `carried`; the part in hands is tracked as well.
                    CargoComp?.Register(inHands);
                    ItemLedger.Split(thing, inHands);
                    if (!carried.Contains(inHands))
                    {
                        carried.Add(inHands);
                    }
                    if (thing.Destroyed || !pawn.inventory.innerContainer.Contains(thing))
                    {
                        CargoComp?.Unregister(thing);
                        carried.Remove(thing);
                    }
                }
                job.SetTarget(TargetIndex.A, inHands);
            };
        }

        // After a successful cell or container drop: release the
        // destination reservation, drop the bookkeeping for the delivered
        // item, and go ask for the next one.
        private Toil FinishDeliveryToil(Toil deliver)
        {
            Toil toil = new Toil();
            toil.initAction = () =>
            {
                Thing delivered = job.GetTarget(TargetIndex.A).Thing;
                if (delivered != null && pawn.Map.reservationManager.ReservedBy(job.targetB, pawn, job))
                {
                    pawn.Map.reservationManager.Release(job.targetB, pawn, job);
                }
                if (delivered != null)
                {
                    LocalTargetInfo destTarget = job.GetTarget(TargetIndex.B);
                    string where = destTarget.HasThing ? destTarget.Thing.LabelShort
                        : $"storage cell {destTarget.Cell}";
                    // Anything the placement left in the hands was not delivered.
                    int left = pawn.carryTracker?.CarriedThing == delivered ? delivered.stackCount : 0;
                    int total = ItemLedger.CountOf(delivered);
                    ItemLedger.Delivered(pawn, delivered, total - left, where);
                }
                carried.Remove(delivered);
                CargoComp?.Unregister(delivered);
                destinationsUsed++;
                pawn.jobs.curDriver.JumpToToil(deliver);
            };
            return toil;
        }
    }
}
