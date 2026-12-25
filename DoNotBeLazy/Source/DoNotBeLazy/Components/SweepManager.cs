using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;
using Verse.AI;
using Verse.AI.Group;
using DoNotBeLazy.Comps;
using DoNotBeLazy.Core;
using DoNotBeLazy.Jobs;
using DoNotBeLazy.Utility;

namespace DoNotBeLazy.Components
{
    // Holds everything needed to keep chaining a pawn through a sweep once
    // they've been assigned into one. WorkGiverDef stays fixed per order;
    // SharedPool is the live, shared candidate list for the whole sweep -
    // every pawn in the same sweep call (BeginSweep) points at the same
    // List instance, so claiming a target for one pawn removes it for
    // everyone else. Workstation orders get an empty pool - there is
    // nothing to fan out across, only one station - and WorkstationTarget
    // is the whole order: AssignNextTask re-asks that same station for the
    // next bill, for the haul-off it wants done first, and again when the
    // pawn comes back from a need-pause.
    public class SweepOrder
    {
        public WorkGiverDef WorkGiverDef { get; }
        public List<LocalTargetInfo> SharedPool { get; }
        public Thing WorkstationTarget { get; }

        // Where the pool was scanned from, kept so the order can build a
        // fresh one when a pawn runs out. Fires were the first case that
        // needed this - they spread, so a pool frozen at BeginSweep time is
        // stale almost immediately - but "until done" means more than "until
        // this list is empty" for every sweep type, and a pawn resuming from
        // a need-pause into a pool the others drained is the case that made
        // that obvious. So the Rescannable flag is gone and AssignNextTask
        // rescans for everything.
        public IntVec3 ScanCenter { get; }
        public int ScanRadius { get; }

        // Which ordering rule NextTargetIndex uses for this order: true
        // ranks by distance from ScanCenter, false by distance from the
        // requesting pawn. Read from settings once, at BeginAreaSweep, and
        // fixed for the life of the order - flipping the setting mid-sweep
        // deliberately doesn't re-order a sweep already under way. Inert on
        // workstation orders; their pool is empty and nothing ranks it.
        public bool CenterOut { get; }

        // The player's actual order, when the WorkGiver serves more than
        // one. Null on every sweep that needs no narrowing. Fixed at click
        // time and applied to the first scan AND to every rescan, or a
        // chop-wood sweep would quietly turn into a cut-plants sweep the
        // moment the pool ran dry. See PlantCompat.
        public Predicate<Thing> TargetFilter { get; }

        // Targets already put back in the pool once after the WorkGiver
        // answered with blocker-clearing work instead of the task itself.
        // Capped at one re-queue each: a cell that can never be satisfied
        // would otherwise hand out the same preparatory job forever.
        public HashSet<LocalTargetInfo> Requeued { get; } = new HashSet<LocalTargetInfo>();

        // Targets put back in the pool after another pawn took them
        // (section 74). That pawn normally finishes them, so a put-back
        // target that answers "no job" is checked for being done - see
        // SweepManager.PutBackWorkDone. Not saved, like the pool.
        public HashSet<LocalTargetInfo> PutBackAfterLoss { get; } = new HashSet<LocalTargetInfo>();

        // How many times each target has been handed out and come straight
        // back as a recoverable failure. Added 2026-09-07.
        //
        // WHY. A target is removed from the pool when its job is issued, so
        // one failure never repeated. The rescan put it back:
        // AssignNextTask rescans when a pawn runs the pool dry, and a
        // blueprint that cannot accept a delivery is found again every time,
        // handed out again, and fails again. On 2026-09-07 one wall
        // blueprint was issued FORTY times - 37 Incompletable, 1 Errored, 1
        // Succeeded - Inga took five different blueprints inside a single
        // tick, and four pawns tripped RimWorld's own "started 10 jobs in 10
        // ticks" guard. Colony-wide that session: 1386 Incompletable against
        // 4466 Succeeded.
        //
        // Order 163.1a, 2026-12-07: "Count failures per pawn; end line says
        // targets were dropped after failures." Counted per PAWN per target
        // now, not per order. On 2026-12-06 two pawns failed the same unbuilt
        // frame in the same ticks, the per-order cap of 3 was hit inside four
        // ticks, the frame left the pool for everyone and two orders ended
        // "nothing left" with the frame never built. A target is refused for
        // the pawn that failed it MaxTargetFailures times; it leaves the pool
        // for the whole order only when every pawn currently on the order has
        // failed it that often (Dropped, DroppedTargets). At most one failure
        // is counted per pawn per target per tick. Not saved (SweepOrder is
        // not scribed), so no save compatibility question.
        public Dictionary<Pawn, Dictionary<LocalTargetInfo, TargetFailureInfo>> PawnTargetFailures { get; }
            = new Dictionary<Pawn, Dictionary<LocalTargetInfo, TargetFailureInfo>>();

        // Targets retired for the whole order, in the order they were dropped.
        public HashSet<LocalTargetInfo> Dropped { get; } = new HashSet<LocalTargetInfo>();
        public List<LocalTargetInfo> DroppedTargets { get; } = new List<LocalTargetInfo>();

        public class TargetFailureInfo
        {
            public int Count;
            public int LastTick = -1;
        }

        // Scanner orders only: the highest daysWorkingSinceLastFinding seen
        // on this station so far. A find resets that field to zero, so the
        // number going down is the completion condition - see
        // ScannerCompat.FoundSomething. Inert on every other order type.
        public float MaxScanDays;

        // The player's order in words - PlantCompat.LabelFor of the clicked
        // thing - or null when the def serves only one order. Exists only so
        // a repeated click can be recognised as the same order: TargetFilter
        // cannot be compared, because PlantCompat.FilterFor builds a new
        // closure on every click. Added 2026-09-13, architecture section 12.
        public string OrderKind { get; }

        // Bench orders: Bill.GetUniqueLoadID() of the bill the order was
        // given for. Every job and resume is for this bill only. Null for
        // orders that are not bill orders, or until the first DoBill job is
        // known. Added 2026-11-07, architecture section 38.
        public string BillLoadId { get; set; }

        // Finish this orders only (section 55): the item being finished.
        // Vanilla's WorkGiver_DoBill resumes an unfinished item only for its
        // maker, so a resume after a pause would find nothing for any other
        // pawn; BillJobFor builds the finishing job itself while this is set
        // and the item is still on the map. Null on every other order.
        public UnfinishedThing FinishUft;

        // The area wait line is written at most once per order per
        // AreaRetryTicks, and the waits in between are counted rather than
        // written. Added 2026-09-13: 13 pawns on one pool wrote that line
        // about 130 times in five minutes. Architecture section 12.
        public int NextWaitLogTick;
        public int WaitsNotLogged;

        // * build orders only (section 58): ids of finished-with blueprints
        // and frames already written up, so a retry never repeats the line.
        public HashSet<int> BuildNoted { get; } = new HashSet<int>();

        public SweepOrder(WorkGiverDef workGiverDef, List<LocalTargetInfo> sharedPool, Thing workstationTarget = null,
            IntVec3 scanCenter = default(IntVec3), int scanRadius = 0, bool centerOut = true,
            Predicate<Thing> targetFilter = null, string orderKind = null)
        {
            WorkGiverDef = workGiverDef;
            SharedPool = sharedPool;
            WorkstationTarget = workstationTarget;
            ScanCenter = scanCenter;
            ScanRadius = scanRadius;
            CenterOut = centerOut;
            TargetFilter = targetFilter;
            OrderKind = orderKind;
        }
    }

    // MapComponent tracking active area sweeps. Job-to-job chaining is
    // event driven (JobTrackerPatch's postfix on EndCurrentJob calls
    // Notify_JobEnded when a sweep pawn's job wraps up) rather than
    // polled here - avoids reassigning on a delay and avoids doing the
    // same completion check twice. Tick() is only for the things nothing
    // else observes: a pawn going down, dying, drafting, or leaving the
    // map mid-sweep (architecture doc section 4 edge cases).
    //
    // Need interrupts pause rather than cancel (per explicit user request -
    // this reverses the original "don't auto-resume" design): NeedMonitor
    // calls PauseForNeed instead of RemoveSweep, and Notify_JobEnded checks
    // pausedForNeed first, so once the pawn's own eat/sleep/joy job wraps up
    // they're handed the next sweep task (or, for a workstation order, sent
    // back to the same station) automatically.
    //
    // Since 2026-10-12 (architecture section 26) open orders are saved and
    // restored on load: see ExposeData / FinalizeInit below. Before that
    // sweeps were cleared on load.
    public partial class SweepManager : MapComponent
    {
        private const int StateCheckIntervalTicks = 60;

        // A sweep survives individual targets failing (see Notify_JobEnded),
        // but not endlessly. Each failure re-enters AssignNextTask from
        // inside EndCurrentJob, so an unbounded retry is also unbounded
        // recursion if every target fails on the tick it's handed out. Eight
        // consecutive failures with no successful task in between reads as
        // "this sweep isn't going to work" rather than "unlucky target".
        private const int MaxConsecutiveFailures = 8;

        // How many recoverable failures one target may cost the sweep before
        // it is dropped for good. Added 2026-09-07; per pawn since order
        // 163.1a - see SweepOrder.PawnTargetFailures. Three rather than one because a
        // genuinely transient failure exists: a blueprint whose cell is
        // briefly occupied, a haul destination a teammate is standing on.
        // Three consecutive is not transient.
        private const int MaxTargetFailures = 3;

        // A pawn whose need never climbs back over the threshold - a mood
        // that just stays low - would otherwise hold a paused sweep, and its
        // share of the shared pool, forever. Half an in-game day.
        private const int MaxPauseTicks = 30000;

        // How long to leave a workstation order alone after the station had
        // no job to give. Vanilla parks a bill for
        // WorkGiver_DoBill.ReCheckFailedBillTicksRange (500-600 ticks,
        // confirmed as a static IntRange on that class in this build) after
        // any failed ingredient search, and a teammate standing on the stack
        // for a moment is enough to cause one - so the first null answer
        // usually means "ask again in ten seconds", not "this bench is
        // finished". Just past the top of that range; MaxConsecutiveFailures
        // caps it at eight tries, about eighty seconds.
        private const int WorkstationRetryTicks = 600;

        // The area equivalent, and the same reasoning one level out. A pool
        // full of targets whose destinations are all reserved by teammates
        // is the normal state of a group haul for a few seconds at a time -
        // WorkGiver_Haul answers null for every one of them until somebody
        // finishes a delivery and frees a cell. Ten seconds is roughly one
        // haul leg, so that is when it is worth asking again.
        private const int AreaRetryTicks = 600;

        // How soon a pawn whose job start threw is asked again - short, so
        // the reservation storm that caused it has settled but the pawn has
        // not wandered off. Added 2026-10-05.
        private const int GiveJobRetryTicks = 30;

        // ...but a stockpile that is genuinely full stays full, and each
        // retry walks the whole pool. Ten tries is about a hundred seconds
        // of patience before the sweep is called finished for that pawn.
        private const int MaxAreaRetries = 10;

        // How close two area orders' centres must be, in tiles, for a repeat
        // click to count as the same order. Added 2026-09-13 - see SameOrder.
        private const int DuplicateCentreTiles = 5;

        private readonly Dictionary<Pawn, SweepOrder> activeSweeps = new Dictionary<Pawn, SweepOrder>();

        // The orders waiting behind each pawn's active one, oldest first.
        // Added 2026-09-13 on the user's order that * orders queue rather
        // than replace each other - architecture section 12.
        //
        // A queue exists only while its pawn has an active order. Nothing is
        // queued for a pawn with no order - it starts instead - and every
        // path that removes the active order either starts the next one
        // (RemoveSweep) or drops the lot (ClearSweeps). That is why
        // NeedMonitor, JobTrackerPatch and the tick pass needed no change:
        // a pawn with a queue is always already in activeSweeps.
        private readonly Dictionary<Pawn, List<SweepOrder>> queuedOrders = new Dictionary<Pawn, List<SweepOrder>>();

        // Per-pawn, not per-order: a SweepOrder is shared across everyone in
        // a group sweep, and one pawn hitting bad targets shouldn't count
        // against the others. Reset on any successful task.
        private readonly Dictionary<Pawn, int> consecutiveFailures = new Dictionary<Pawn, int>();

        // Section 32. A vehicle order's null answer is not counted while a
        // teammate is loading the same vehicle or its pending cargo fell
        // since this pawn's last try. lastPendingSeen is that last reading
        // (per pawn, with the vehicle's id so a new order never compares
        // against an old vehicle). Uncounted tries are unlimited (user,
        // 2026-10-25, section 34 item 4.1): counting resumes on its own once
        // teammates stop loading and pending stops falling. uncountedLogAt
        // throttles the one explanatory line per order.
        private const int UncountedLogQuietTicks = 2400;
        private readonly Dictionary<Pawn, KeyValuePair<int, int>> lastPendingSeen = new Dictionary<Pawn, KeyValuePair<int, int>>();
        private readonly Dictionary<SweepOrder, int> uncountedLogAt = new Dictionary<SweepOrder, int>();

        // Section 35: throttle for the "bench held by another pawn" line.
        // Its own dictionary so it and the pending-cargo line above do not
        // silence each other. Dropped in EndOrder like uncountedLogAt.
        private readonly Dictionary<SweepOrder, int> heldBenchLogAt = new Dictionary<SweepOrder, int>();

        // The pooled target each pawn was last sent to. Notify_JobEnded is
        // handed a pawn and a JobCondition and nothing else, so without this
        // there is no way to charge a failure to the target that caused it.
        private readonly Dictionary<Pawn, LocalTargetInfo> lastAssignedTarget =
            new Dictionary<Pawn, LocalTargetInfo>();

        // pawns pulled out of their sweep job for a critical need but still
        // tracked in activeSweeps - NeedMonitor adds them here via
        // PauseForNeed instead of RemoveSweep, so the sweep can resume once
        // the need is actually dealt with. Value is the tick they were
        // paused on, for the MaxPauseTicks give-up.
        //
        // (was a HashSet, and resumption was "first job end after a pause
        // wins". That's the bug - see Notify_JobEnded.)
        // Tick the pause started, and which need caused it. Both travel
        // together in one entry on purpose: a second dictionary keyed by pawn
        // would have to be cleared at all seven sites that drop a pause, and
        // one missed site is a leak nobody would notice. Added 2026-09-07 -
        // see NeedMonitor.CriticalNeedLabel for why the need is recorded.
        private struct PauseInfo
        {
            public int tick;
            public string need;

            // Whether the long-pause line has already been emitted for this
            // pause. Added 2026-09-07 with the give-up removal: the check now
            // runs every StateCheckIntervalTicks for as long as the pause
            // lasts, and a line per check is exactly the shape the standing
            // rule forbids.
            public bool warned;

            // TryForceRestIfStuck's own throttle - added 2026-09-27. Set to
            // `tick` at pause start so the first attempt still waits out
            // ForceRestRetryTicks rather than firing on the very next
            // GameComponentTick, and advanced on every attempt after that
            // (successful or not) so a bed search runs at most once per
            // window instead of every 60 ticks.
            public int lastForceCheckTick;

            // One "no bed" decline logged per pause rather than one per
            // retry - same shape as `warned` above.
            public bool declineLogged;

            // Section 21 - one "still not eating" line per pause from
            // WarnIfFoodStuck, same shape as declineLogged above.
            public bool foodStuckWarned;

            // Section 21, added 2026-09-28 review fix: TryForceEatIfStuck's
            // own "no food could be forced" decline, logged once per pause
            // rather than once per retry - same shape as declineLogged
            // above, but the reason text travels with it so a change in
            // WHY still gets its own line, and a later successful retry
            // clears both (TryForceEatNow).
            public bool foodDeclineLogged;
            public string foodDeclineReason;

            // Added 2026-10-02. The last reason TryForceEatIfStuck returned
            // early, so each distinct reason is written once per pause and a
            // silent non-retry can be explained; and whether the "Food is
            // already satisfied" line has been written for this pause.
            public string earlyReturnReason;
            public bool foodSatisfiedLogged;

            // Added 2026-10-18 (Tamas: paused for Food while already on a
            // vanilla Ingest, then 90 s of silence and a warning that
            // claimed a forced job had failed). foodDeferredToVanilla: the
            // pause began with vanilla already feeding the pawn, so we never
            // forced a meal. foodForcedMeal: we did give a forced meal.
            // foodBusyLogged: TryForceEatIfStuck's "pawn is on another job"
            // line written for this pause. vanillaIngestEndLogged: how the
            // deferred vanilla Ingest ended, written once per pause.
            public bool foodDeferredToVanilla;
            public bool foodForcedMeal;
            public bool foodBusyLogged;
            public bool vanillaIngestEndLogged;

            // Section 27, 2026-10-19: watch on an Ingest job that is making no
            // progress. ingestWatchId and ingestLoggedId are Job.loadID (fresh
            // per JobMaker.MakeJob, verified). The window restarts whenever the
            // pawn's cell, the driver's toil index or Food changes, or the pawn
            // is moving. stalledFood is the most recent target given up on.
            public bool ingestWatching;
            public int ingestWatchId;
            public int ingestWatchSince;
            public float ingestWatchFood;
            public int ingestWatchToil;
            // Section 28: the smallest distance (cells, straight-line) to the
            // meal seen so far; the window restarts only when it shrinks.
            public float ingestWatchDist;
            // 2026-11-19 (Brinbustma): the driver's ticksLeftThisToil at the last
            // progress, and whether the pawn was walking then. See IngestMeasure.
            public int ingestWatchTicksLeft;
            public bool ingestWatchMoving;
            public int ingestLoggedId;
            public Thing stalledFood;

            // Change B, 2026-10-02: the "held by Recreation/mood only" line
            // has been written for this pause.
            public bool otherNeedLogged;

            // Change C: the last reason TryForceJoyIfStuck declined, so each
            // distinct reason is written once per pause.
            public string joyDeclineReason;

            // Change D: the last reason TryForceRestIfStuck returned at a
            // silent gate, written once per distinct reason per pause.
            public string restDeclineReason;

            // 2026-10-04 (Van: Food pause, Food satisfied, Rest 10% held it,
            // never sent to bed). The last tick TryForceRestIfStuck acted
            // while the pause was held by Rest but did not START on Rest; 0
            // means never. Separate from lastForceCheckTick, which is set to
            // the pause's start and would make a pawn that finished eating
            // wait out a whole ForceRestRetryTicks first. And the last busy
            // job already written down, once per distinct job def per pause.
            public int restHeldCheckTick;
            public string restBusyJob;

            // 2026-10-04: the same two for TryForceJoyIfStuck - the last tick
            // it acted on a pause that did not START on Recreation (0 means
            // never), and the last busy job already written down.
            public int joyHeldCheckTick;
            public string joyBusyJob;

            // Section 34 item 4.6: the same three for TryForceMoodIfStuck.
            public int moodCheckTick;
            public string moodDeclineReason;
            public string moodBusyJob;

            // Section 33 (2026-10-25): each need is served on its own. A need
            // with no available job (no food, no bed) is "blocked" until the
            // given tick, so the next need is served meanwhile; the block
            // ends when that need's own retry is due. eatHeldCheckTick is
            // the forced-meal retry clock for a pause that did not start on
            // Food. seenLow* remember that a need was under its threshold
            // during this pause, so the moment it recovers is logged once.
            public int foodBlockedUntil;
            public int restBlockedUntil;
            // 2026-11-25 (section 60): Recreation had no job, or was held behind a
            // protected job; a lower-ranked need then may go first.
            public int joyBlockedUntil;
            // loadID of the last DNBL-issued nap this pause cut short for a meal or
            // recreation, and the last rank decision written, so each is logged once.
            public int modCutJobId;
            public string rankYieldLogged;
            public string restYieldLogged;
            public int eatHeldCheckTick;
            public bool seenLowFood;
            public bool seenLowRest;
            // Q39, 2026-11-15: Rest was at or below its threshold at some point
            // in this pause (set at pause start and by NoteNeedsServed), so a
            // pawn asleep on a vanilla LayDown is left to wake on its own.
            public bool sawLowRest;
            // Q36, 2026-11-15: tick Food was last seen served in this pause
            // (0 while Food is low); the Rest WARN waits a while after it.
            public int foodServedTick;
            public bool seenLowJoy;

            // Section 33 fixes (2026-10-25): the meal, nap or recreation job
            // THIS pause issued (Job.loadID is fresh per MakeJob). The order
            // is not resumed while the pawn is still on it; the job's own
            // end is the bound. holdLoggedId: the job a hold line was
            // written for.
            public bool hasNeedJob;
            public int needJobId;
            public int holdLoggedId;

            // Consecutive forced meals of this pause that ended without
            // eating (unreachable, reservation lost). At 2 Food is blocked
            // until its retry is due so Rest and Recreation are served.
            public int foodMealFails;

            // Section 36: when Food or Rest first went unserved (0 = not),
            // and the last tick the long-unserved line was written.
            public int unservedSinceTick;
            public int unservedLogTick;

            // Section 54 (2026-11-17): the drug craving. cravingJob is the
            // drug job this pause issued (reference match at its end, as
            // ourJob does); cravingFails counts forced drugs in a row that
            // ended with the craving still at or below its setting.
            public Job cravingJob;
            public int cravingFails;
            public int cravingCheckTick;
            public bool seenLowCraving;
            public string cravingDeclineReason;
            public string cravingBusyJob;
        }

        // Section 33: a forced meal that ended without eating counts against
        // Food. Two in a row (unreachable, reservation lost) block Food until
        // its retry is due, so Rest and Recreation are not left waiting behind
        // it. A meal that succeeded resets the count.
        private void NoteMealAttemptEnded(Pawn pawn, JobCondition condition)
        {
            if (!pausedForNeed.TryGetValue(pawn, out PauseInfo paused))
            {
                return;
            }

            if (condition == JobCondition.Succeeded || NeedMonitor.FoodSatisfied(pawn))
            {
                paused.foodMealFails = 0;
                pausedForNeed[pawn] = paused;
                return;
            }

            paused.foodMealFails++;
            pausedForNeed[pawn] = paused;
            if (paused.foodMealFails < 2)
            {
                return;
            }

            BlockNeed(pawn, true, ForceEatRetryTicks);
            if (paused.foodMealFails == 2)
            {
                Logger.Message($"{pawn.LabelShort}: {paused.foodMealFails} forced meals in a row ended without eating - Food set aside until its next retry so Rest and Recreation are served ({NeedMonitor.LevelsText(pawn)})");
            }
        }

        // Records the job a force step just issued as this pause's own need job.
        private void NoteOwnNeedJob(Pawn pawn, Job job)
        {
            if (job != null && pausedForNeed.TryGetValue(pawn, out PauseInfo paused))
            {
                paused.hasNeedJob = true;
                paused.needJobId = job.loadID;
                pausedForNeed[pawn] = paused;
            }
        }

        // True while the pawn's current job is the meal, nap or recreation
        // job this pause issued. Other LayDowns (sick bed rest, Use Bedrolls)
        // and other recreation never count.
        private static bool IsOwnNeedJob(PauseInfo paused, Job job)
        {
            return paused.hasNeedJob && job != null && job.loadID == paused.needJobId;
        }

        // Section 33 fix 1/5: needs are satisfied but the order must wait for
        // this pause's own need job to end (resuming would interrupt it and
        // the pawn would flap). Logs once per job.
        private bool HoldForOwnNeedJob(Pawn pawn, PauseInfo paused)
        {
            // Q58, 2026-11-15: a drafted pawn never resumes; undrafting does.
            if (pawn.Drafted)
            {
                return true;
            }

            // 229.5b: the next order after a flagged-bench hand-over does not pull the pawn away
            if ((paused.need == HandOverPauseLabel || heldAfterHandOver.Contains(pawn)) && BusyElsewhere(pawn))
            {
                return true;
            }

            Job cur = pawn.jobs?.curJob;
            if (paused.need == "Power" && activeSweeps.TryGetValue(pawn, out SweepOrder powerOrder)
                && powerOrder.WorkstationTarget != null)
            {
                CompPowerTrader stationPower = powerOrder.WorkstationTarget.TryGetComp<CompPowerTrader>();
                if (stationPower != null && !stationPower.PowerOn && !powerOrder.WorkstationTarget.Destroyed)
                {
                    return true;
                }
            }

            if (!IsOwnNeedJob(paused, cur))
            {
                // Q39, 2026-11-15, by order: Rest rose past its threshold while
                // the pawn sleeps on a vanilla LayDown; the order waits until
                // the pawn wakes on its own.
                // Q169, 2026-12-08: any vanilla LayDown holds the resume too, not
                // only one that began with Rest low - schedule sleep may pause
                // a * order; the pause resumes it once the pawn is up.
                if (cur != null && cur.def == JobDefOf.LayDown && (paused.sawLowRest || IsVanillaLayDown(cur)))
                {
                    if (paused.holdLoggedId != cur.loadID)
                    {
                        paused.holdLoggedId = cur.loadID;
                        pausedForNeed[pawn] = paused;
                        Logger.Message($"{pawn.LabelShort}: Rest is above its threshold but the pawn is asleep ({DescribeJob(cur)} from {DescribeJobSource(cur)}); letting vanilla finish the sleep, the order resumes when the pawn wakes ({NeedMonitor.LevelsText(pawn)})");
                    }
                    return true;
                }
                return false;
            }

            if (paused.holdLoggedId != cur.loadID)
            {
                paused.holdLoggedId = cur.loadID;
                pausedForNeed[pawn] = paused;
                Logger.Message($"{pawn.LabelShort}: no need at or below its threshold, waiting for {DescribeJob(cur)} to finish before resuming ({NeedMonitor.LevelsText(pawn)})");
            }

            return true;
        }

        // What keeps a paused pawn paused, for log lines: the needs still
        // low, or the need job it is waiting on.
        private string HeldByText(Pawn pawn, PauseInfo paused)
        {
            string low = NeedMonitor.UnsatisfiedNeedsText(pawn);
            if (low.Length > 0)
            {
                return "now low: " + low;
            }

            Job cur = pawn.jobs?.curJob;
            return IsOwnNeedJob(paused, cur)
                ? $"waiting for {DescribeJob(cur)} to finish before resuming"
                : "no need low";
        }

        private readonly Dictionary<Pawn, PauseInfo> pausedForNeed = new Dictionary<Pawn, PauseInfo>();

        // Workstation orders whose station answered null, and the tick to ask
        // it again on. A workstation order has no pool, so nothing else would
        // ever bring the pawn back: before this existed the first null answer
        // ended the order outright, which is half of "they don't return to
        // the bench". While an entry is here the pawn is working for vanilla,
        // so Notify_JobEnded ignores their job ends - otherwise the next
        // thing they finished would re-ask the station immediately and burn
        // the whole retry budget in a few seconds.
        private readonly Dictionary<Pawn, int> workstationRetryAt = new Dictionary<Pawn, int>();

        // Area orders whose pool still holds targets but where every one of
        // them was refused for this pawn right now, and the tick to look
        // again on. This is the difference between "nothing left to do" and
        // "nothing I can do this second", which AssignNextTask used to
        // collapse into a single RemoveSweep - see the ending there. Same
        // shape as workstationRetryAt, and for the same reason: while an
        // entry is here the pawn is working for vanilla, so job ends are
        // ignored rather than burning the budget in a few seconds.
        private readonly Dictionary<Pawn, int> areaRetryAt = new Dictionary<Pawn, int>();

        // How many times in a row this pawn has found the pool inert.
        // Cleared by any successful assignment.
        private readonly Dictionary<Pawn, int> areaRetries = new Dictionary<Pawn, int>();

        // How long one pawn stays quiet after a line saying a job end was
        // thrown away because AssigningJob was set. 600 ticks, the same round
        // as AreaRetryTicks. Added 2026-09-18 - architecture section 15.
        private const int DiscardedEndQuietTicks = 600;

        // The last job this mod handed the pawn. Read by one thing only: the
        // tick check that asks whether something else has taken the pawn
        // over. A reference comparison against pawn.CurJob, which is exact
        // and costs nothing - the job object is never reused. Added
        // 2026-09-18 - architecture section 15.
        private readonly Dictionary<Pawn, Job> ourJob = new Dictionary<Pawn, Job>();

        // The last foreign (vanilla-driven, not player-forced) job named in
        // a "we still hold the order" line for this pawn, so the same job
        // running on for minutes writes one line and not one per 60-tick
        // poll. Re-added 2026-09-27, simplified from the 2026-09-18
        // MaxForeignJobReports/ForeignJobInfo pair (removed earlier the same
        // day, when the first version of this fix ended the sweep instead of
        // reporting it - reinstated once that fix was narrowed). See
        // TryReportForeignJob.
        private readonly Dictionary<Pawn, Job> lastReportedForeignJob = new Dictionary<Pawn, Job>();
        // 2026-12-08: pawns whose held order was taken over by vanilla's own
        // rest (LayDown from the timetable's Sleep slot, not our nap). The value
        // is the interrupting job's description for the resume line.
        private readonly Dictionary<Pawn, string> vanillaRestInterruption = new Dictionary<Pawn, string>();

        // Section 35: a shift-queued bench order whose bench another pawn
        // holds has no retry clock, so it waits for the pawn's current job to
        // end. The job it waits on is remembered here: TryReportForeignJob
        // must not read that job as a takeover (it may be player-forced), and
        // Notify_JobEnded hands the order its first job whenever that job
        // ends, however it ends. Cleared in EndOrder.
        private readonly Dictionary<Pawn, Job> awaitingCurrentJob = new Dictionary<Pawn, Job>();

        // Job ends thrown away because this pawn was being handed a job at
        // the moment its own prior job ended. The tick to write the next
        // line on, and how many were thrown away and not written since the
        // last one.
        private struct DiscardedEndInfo
        {
            public int nextLogTick;
            public int suppressed;
        }

        private readonly Dictionary<Pawn, DiscardedEndInfo> discardedEnds = new Dictionary<Pawn, DiscardedEndInfo>();

        // Pawns already given their one "passed over" line on the sweep
        // they are on now. Cleared in EndOrder. Added 2026-10-02 so a pawn
        // the sweep keeps finding nothing for (Timea, idle ten minutes with
        // no line at all) says why once, with the counts.
        private readonly HashSet<Pawn> passedOverLogged = new HashSet<Pawn>();

        // Change A, 2026-10-02: the tick before which a pawn is not sent to
        // unload its stuffed cargo again, and the pawns already told they
        // are overloaded with their own items. Both cleared in EndOrder.
        private const int CargoUnloadQuietTicks = 600;
        private readonly Dictionary<Pawn, int> cargoUnloadAt = new Dictionary<Pawn, int>();
        private readonly HashSet<Pawn> overloadedOwnItemsLogged = new HashSet<Pawn>();

        // A non-sweep job ending on a sweep pawn, deliberately left alone by
        // the ourJob gate in Notify_JobEnded. Same shape as DiscardedEndInfo
        // above - the tick to write the next line on, and how many were
        // left alone without a line since the last one. Added 2026-09-28,
        // section 22 ("bUILD IT").
        private const int NonSweepJobEndQuietTicks = 600;

        private struct NonSweepJobEndInfo
        {
            public int nextLogTick;
            public int suppressed;
        }

        private readonly Dictionary<Pawn, NonSweepJobEndInfo> nonSweepJobEnds = new Dictionary<Pawn, NonSweepJobEndInfo>();

        // How long one pawn stays quiet after a line saying its target was
        // taken by another job and it was retargeted to the next-closest
        // one. Same round number as DiscardedEndQuietTicks, for the same
        // reason - a pawn whose resource keeps getting stolen over a long
        // order would otherwise write one line per incident. Added
        // 2026-09-19 - architecture section 14, the open question answered.
        private const int RetargetQuietTicks = 600;

        // A retarget line already written for this pawn, and how many more
        // happened since - same shape as DiscardedEndInfo, for the same
        // reason.
        private struct RetargetInfo
        {
            public int nextLogTick;
            public int suppressed;
        }

        private readonly Dictionary<Pawn, RetargetInfo> retargets = new Dictionary<Pawn, RetargetInfo>();

        // TryTakeOrderedJob interrupts whatever the pawn is doing right now,
        // and that fires EndCurrentJob(InterruptForced) -> JobTrackerPatch's
        // postfix -> Notify_JobEnded -> RemoveSweep. So handing a pawn a
        // sweep job was cancelling the sweep that handed it out. Verified
        // against the DLL: TryTakeOrderedJob -> StartJob -> EndCurrentJob.
        // This lets JobTrackerPatch ignore the job end it caused itself.
        //
        // Narrowed from one static bool for the whole game to one entry per
        // pawn, 2026-09-19 - architecture section 14, "Seen while diagnosing,
        // not changed" and section 15. The old single flag silenced every
        // OTHER pawn's job ending too while any one pawn was being handed a
        // job, which is what lost a tamed kangaroo on 2026-09-19: it stayed
        // registered on a sweep order after its own job ended for an
        // unrelated reason, because the ignore window belonged to whichever
        // pawn was being assigned at that moment, not to the kangaroo.
        // Confirmed live the same day: a player-forced job (every sweep job
        // is one, see section 14) really does take another pawn's
        // reservation and end that pawn's current job with
        // JobCondition.InterruptForced - verified from the IL of
        // ReservationManager.Reserve and Pawn_JobTracker.TryTakeOrderedJob.
        // That ending is real and now reaches JobTrackerPatch's normal path
        // instead of being thrown away.
        //
        // The value is a depth, not a bool, so a pawn's own assignment can
        // nest - PauseForNeed can end a job while GiveJob is already
        // suppressing for the same pawn - without the inner call's finally
        // block clearing the outer call's suppression early. A pawn absent
        // from the dictionary, or present with 0, is not being assigned.
        private static readonly Dictionary<Pawn, int> assigningJobDepth = new Dictionary<Pawn, int>();

        // Read by JobTrackerPatch to decide whether THIS pawn's job ending
        // is the one this mod is causing right now, rather than some other
        // pawn's job ending for an unrelated reason during the same window.
        public static bool IsBeingAssigned(Pawn pawn)
        {
            return pawn != null && assigningJobDepth.TryGetValue(pawn, out int depth) && depth > 0;
        }

        // Marks pawn as "being assigned" for the duration of the caller's
        // try block. Always paired with EndAssigningJob in a finally, so the
        // marker is cleared even if the assignment throws - a leaked entry
        // would silence every future job ending for that pawn forever, which
        // is the same bug this change removes, just scoped to one pawn
        // instead of the whole map.
        private static void BeginAssigningJob(Pawn pawn)
        {
            assigningJobDepth.TryGetValue(pawn, out int depth);
            assigningJobDepth[pawn] = depth + 1;
        }

        private static void EndAssigningJob(Pawn pawn)
        {
            if (!assigningJobDepth.TryGetValue(pawn, out int depth))
            {
                return;
            }

            if (depth <= 1)
            {
                assigningJobDepth.Remove(pawn);
            }
            else
            {
                assigningJobDepth[pawn] = depth - 1;
            }
        }

        public SweepManager(Map map) : base(map)
        {
        }

        // ---- open orders survive a game load - architecture section 26 ----
        //
        // Ordered 2026-10-12: "Make sure the open orders get picked up again
        // when the game restarts." Saved: the distinct orders and, per pawn,
        // its active order, ORDER id and queue. Not saved, rebuilt: the
        // target pool (empty after load; AssignNextTask rescans an empty pool
        // from the saved centre and radius), retry and failure counts, and
        // pauses (NeedMonitor re-derives them from current needs).
        public class SavedOrder : IExposable
        {
            public WorkGiverDef workGiver;
            public bool hasStation;
            public Thing station;
            public IntVec3 center;
            public int radius;
            public bool centerOut = true;
            public string orderKind;
            public float maxScanDays;
            public string billLoadId;
            public UnfinishedThing finishUft;

            public void ExposeData()
            {
                Scribe_Values.Look(ref billLoadId, "billLoadId");
                if (Scribe.mode != LoadSaveMode.Saving || finishUft != null)
                {
                    Scribe_References.Look(ref finishUft, "finishUft");
                }
                Scribe_Defs.Look(ref workGiver, "workGiver");
                Scribe_Values.Look(ref hasStation, "hasStation", false);
                Scribe_References.Look(ref station, "station");
                Scribe_Values.Look(ref center, "center");
                Scribe_Values.Look(ref radius, "radius", 0);
                Scribe_Values.Look(ref centerOut, "centerOut", true);
                Scribe_Values.Look(ref orderKind, "orderKind");
                Scribe_Values.Look(ref maxScanDays, "maxScanDays", 0f);
            }
        }

        public class SavedPawn : IExposable
        {
            public Pawn pawn;
            public int active = -1;
            public string orderId;
            public bool started;
            public List<int> queued;
            // loadID of the job this mod last handed the pawn (ourJob), so a
            // restored pawn's forced job is only trusted when it is that job.
            public int ourJobId = -1;
            // Q38, 2026-11-15: defName of the last job this mod handed the pawn,
            // so after a load a queued job of the same type on a target the
            // order's scanner covers is recognised without re-testing the filth.
            public string ourJobDef;
            // Q36 review: queued steps held off the pawn's queue during a pause.
            public List<QueuedJob> heldSteps;
            // The need label of a pause held at save (null when not paused).
            // NeedMonitor re-pauses only on its own interval and only while
            // the need is still critical, so a pawn mid-meal could reach the
            // watchdog first with no pause and lose its order.
            public string pausedNeed;
            // Section 35 item 6: a shift-queued bench order was waiting on the
            // pawn's current job at save. A Job cannot be saved as a reference,
            // so only the fact is saved; the job the pawn is on after load is
            // the same one and is re-adopted as the awaited job.
            public bool awaitingCurrent;
            // 2026-12-07, order "Fix the order. I thought you were tagging all
            // dnbl orders so they could be picked up between saves/loads.":
            // loadIDs of the pawn's running and queued jobs that carried the
            // mod-issued stamp at save. Job.ExposeData saves loadID (verified in
            // lib\Assembly-CSharp.dll), so after a load the same jobs are
            // re-stamped exactly, whatever target slot holds the order's target.
            public List<int> issuedJobIds;
            // loadID of ourJob when it sat in the pawn's job queue at save
            // (ourJobId covers only the running job).
            public int ourQueuedJobId = -1;
            // Section 81: loadID of a queued player order's finalizer job (-1 none).
            public int queueFinalizerId = -1;
            // Section 81: follow-on work of a queued order still live, and a mark held off.
            public bool followOnWork;
            public IntVec3 parkedCell;
            public WorkGiverDef parkedGiver;
            // True on every row saved by a build that writes issuedJobIds.
            // Such a row is exact: only the tagged jobs are re-marked after
            // a load. The target-based guess (IsRestoredOwnStep) is for older
            // saves only - on a tagged save it would re-mark a job the
            // player queued on a target inside the order's area as the
            // order's own, and the order would outlive the player's order.
            public bool tagsSaved;
            // Q169, 2026-12-08: vanilla rest had taken the pawn off the order
            // and the order was waiting to take it back (vanillaRestInterruption).
            // Saved so a pawn already up at save, but not yet back on the
            // order, is still sent back after a load.
            public string restInterruptedBy;

            public void ExposeData()
            {
                Scribe_References.Look(ref pawn, "pawn");
                Scribe_Values.Look(ref pausedNeed, "pausedNeed");
                Scribe_Values.Look(ref ourJobId, "ourJobId", -1);
                Scribe_Values.Look(ref ourQueuedJobId, "ourQueuedJobId", -1);
                Scribe_Values.Look(ref queueFinalizerId, "queueFinalizerId", -1);
                Scribe_Values.Look(ref followOnWork, "followOnWork", false);
                if (Scribe.mode != LoadSaveMode.Saving || parkedGiver != null)
                {
                    Scribe_Values.Look(ref parkedCell, "parkedCell");
                    Scribe_Defs.Look(ref parkedGiver, "parkedGiver");
                }
                Scribe_Values.Look(ref tagsSaved, "tagsSaved", false);
                if (Scribe.mode != LoadSaveMode.Saving || (issuedJobIds != null && issuedJobIds.Count > 0))
                {
                    Scribe_Collections.Look(ref issuedJobIds, "issuedJobIds", LookMode.Value);
                }
                Scribe_Values.Look(ref ourJobDef, "ourJobDef");
                if (Scribe.mode != LoadSaveMode.Saving || (heldSteps != null && heldSteps.Count > 0))
                {
                    Scribe_Collections.Look(ref heldSteps, "heldSteps", LookMode.Deep);
                }
                Scribe_Values.Look(ref awaitingCurrent, "awaitingCurrent", false);
                Scribe_Values.Look(ref restInterruptedBy, "restInterruptedBy");
                Scribe_Values.Look(ref active, "active", -1);
                Scribe_Values.Look(ref orderId, "orderId");
                Scribe_Values.Look(ref started, "started", false);
                Scribe_Collections.Look(ref queued, "queued", LookMode.Value);
            }
        }

        // Read at PostLoadInit, consumed once by FinalizeInit.
        private List<SavedOrder> loadedOrders;
        private List<SavedPawn> loadedPawns;

        // Totals for the one game-wide load line (LeftoverCargo.LoadedGame); reset in its constructor.
        public static int LoadSummaryOrderRows;
        public static int LoadSummaryMaps;

        public override void ExposeData()
        {
            base.ExposeData();

            // The lists go straight into instance fields and are passed in every
            // pass: ExposeData runs once per pass and a local would be lost
            // between LoadingVars (where the list is built) and FinalizeInit.
            bool saving = Scribe.mode == LoadSaveMode.Saving;
            if (saving)
            {
                loadedOrders = new List<SavedOrder>();
                loadedPawns = new List<SavedPawn>();
                BuildSaveRows(loadedOrders, loadedPawns);
            }

            // nothing to write: leave the nodes out, as CompDnblCargo does
            if (!saving || loadedPawns.Count > 0)
            {
                Scribe_Collections.Look(ref loadedOrders, "dnblSweepOrders", LookMode.Deep);
                Scribe_Collections.Look(ref loadedPawns, "dnblSweepPawns", LookMode.Deep);
            }

            if (saving)
            {
                loadedOrders = null;
                loadedPawns = null;
            }

            ExposeAlwaysUse();
            ExposeBorrows();
        }

        private void BuildSaveRows(List<SavedOrder> orders, List<SavedPawn> rows)
        {
            var index = new Dictionary<SweepOrder, int>();
            foreach (KeyValuePair<Pawn, SweepOrder> kv in activeSweeps)
            {
                Pawn pawn = kv.Key;
                if (pawn == null || pawn.Destroyed || pawn.Discarded)
                {
                    continue;
                }

                var row = new SavedPawn
                {
                    pawn = pawn,
                    active = SavedIndex(kv.Value, index, orders),
                    started = orderStarted.Contains(pawn)
                };
                orderIds.TryGetValue(pawn, out row.orderId);
                if (pausedForNeed.TryGetValue(pawn, out PauseInfo pausedNow))
                {
                    row.pausedNeed = string.IsNullOrEmpty(pausedNow.need) ? "a need" : pausedNow.need;
                }
                if (ourJob.TryGetValue(pawn, out Job handedOut) && handedOut != null && ReferenceEquals(handedOut, pawn.jobs?.curJob))
                {
                    row.ourJobId = handedOut.loadID;
                }
                if (heldQueueSteps.TryGetValue(pawn, out List<QueuedJob> heldNow) && heldNow.Count > 0)
                {
                    row.heldSteps = heldNow;
                }
                if (ourJob.TryGetValue(pawn, out Job handedOutDef) && handedOutDef?.def != null)
                {
                    row.ourJobDef = handedOutDef.def.defName;
                    if (JobIsQueued(pawn, handedOutDef))
                    {
                        row.ourQueuedJobId = handedOutDef.loadID;
                    }
                }
                row.issuedJobIds = IssuedJobIds(pawn);
                row.tagsSaved = true;
                if (queueFinalizers.TryGetValue(pawn, out int finalizerId))
                {
                    row.queueFinalizerId = finalizerId;
                }
                row.followOnWork = followOnPawns.Contains(pawn);
                if (parkedMarks.TryGetValue(pawn, out ParkedMark parked))
                {
                    row.parkedCell = parked.Cell;
                    row.parkedGiver = parked.Giver;
                }
                if (vanillaRestInterruption.TryGetValue(pawn, out string restBy))
                {
                    row.restInterruptedBy = restBy;
                }
                if (awaitingCurrentJob.TryGetValue(pawn, out Job awaitedNow) && awaitedNow != null && ReferenceEquals(awaitedNow, pawn.jobs?.curJob))
                {
                    row.awaitingCurrent = true;
                }

                if (queuedOrders.TryGetValue(pawn, out List<SweepOrder> queue) && queue.Count > 0)
                {
                    row.queued = new List<int>();
                    foreach (SweepOrder queuedOrder in queue)
                    {
                        row.queued.Add(SavedIndex(queuedOrder, index, orders));
                    }
                }
                rows.Add(row);
            }
        }

        private static int SavedIndex(SweepOrder order, Dictionary<SweepOrder, int> index, List<SavedOrder> orders)
        {
            if (index.TryGetValue(order, out int at))
            {
                return at;
            }

            orders.Add(new SavedOrder
            {
                workGiver = order.WorkGiverDef,
                hasStation = order.WorkstationTarget != null,
                station = order.WorkstationTarget,
                center = order.ScanCenter,
                radius = order.ScanRadius,
                centerOut = order.CenterOut,
                orderKind = order.OrderKind,
                maxScanDays = order.MaxScanDays,
                billLoadId = order.BillLoadId,
                finishUft = order.FinishUft != null && !order.FinishUft.Destroyed ? order.FinishUft : null // carried counts: not spawned mid-carry
            });
            index[order] = orders.Count - 1;
            return orders.Count - 1;
        }

        // Why a saved order cannot be rebuilt, or null when it can; the
        // order itself comes out in `built`.
        private string RebuildOrder(SavedOrder saved, out SweepOrder built)
        {
            built = null;
            if (saved.workGiver == null)
            {
                return "its work type is no longer in the game";
            }
            if (!(saved.workGiver.Worker is WorkGiver_Scanner))
            {
                return "the WorkGiver is no longer a scanner";
            }

            if (saved.hasStation)
            {
                if (saved.station == null || saved.station.Destroyed)
                {
                    return "the station no longer exists";
                }
                if (saved.station.Map != map)
                {
                    return "the station is not on this map";
                }
                built = new SweepOrder(saved.workGiver, new List<LocalTargetInfo>(), saved.station);
                built.MaxScanDays = saved.maxScanDays;
                built.BillLoadId = saved.billLoadId;
                built.FinishUft = saved.finishUft;
                return null;
            }

            built = new SweepOrder(saved.workGiver, new List<LocalTargetInfo>(), null, saved.center, saved.radius,
                saved.centerOut, PlantCompat.FilterForKind(saved.orderKind), saved.orderKind);
            return null;
        }

        private static string SavedWhere(SavedOrder saved)
        {
            return saved.hasStation ? (saved.station?.LabelShort ?? "a station") : saved.center.ToString();
        }

        public override void FinalizeInit()
        {
            base.FinalizeInit();

            List<SavedOrder> table = loadedOrders;
            List<SavedPawn> rows = loadedPawns;
            loadedOrders = null;
            loadedPawns = null;
            if (rows == null || rows.Count == 0)
            {
                // nothing saved for this map: say nothing (new games and temporary maps land here); the game-wide line is in LeftoverCargo.LoadedGame
                return;
            }

            LoadSummaryOrderRows += rows.Count;
            LoadSummaryMaps++;
            Logger.Message($"Load: map {map?.uniqueID} read {rows.Count} saved pawn row(s) and {(table == null ? 0 : table.Count)} saved order(s); restoring");
            try
            {
                RestoreOrders(table ?? new List<SavedOrder>(), rows);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Restoring open orders after load threw {ex.GetType().Name}: {ex}");
            }

            try
            {
                ReadoptAwaitedJobs(rows);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Re-adopting awaited jobs after load threw {ex.GetType().Name}: {ex.Message}");
            }

            try
            {
                RestoreRestInterruptions(rows);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Restoring rest interruptions after load threw {ex.GetType().Name}: {ex.Message}");
            }

            try
            {
                RestoreBorrows();
            }
            catch (Exception ex)
            {
                Logger.Warning($"Restoring borrowed workers after load threw {ex.GetType().Name}: {ex.Message}");
            }

            try
            {
                StampRestoredJobs(rows);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Re-stamping restored jobs after load threw {ex.GetType().Name}: {ex.Message}");
            }
        }

        // Section 36 (2026-11-01). The mod-issued stamp (modIssuedJobs) lives
        // in memory only, so after a load no job carried it and
        // IsOwnOrderStep could not recognise the order's own step - the
        // kangaroo case. Runs after RestoreOrders (which is locked, H7) and
        // stamps, for each pawn whose order was restored:
        //  - the running job, when it is the one saved as ourJobId or when
        //    it passes the same test as a queued job (the running job may have
        //    come from the queue, so ourJobId was never saved for it);
        //  - each queued job that is player-forced, not a meal, nap, joy or
        //    emergency job, and either carries the order's own work giver or
        //    sits on a target that work giver's scanner accepts for this
        //    pawn (a vanilla Clean has no workGiverDef after load, so the
        //    target test is what recognises it). A right-click job queued
        //    behind a sweep on an unrelated target is left unstamped.
        // NeedMonitor's constructor (SafetyNet.Reset -> ResetModIssuedJobs)
        // runs when the game object is built, before any map's FinalizeInit,
        // so it cannot wipe these.
        private void StampRestoredJobs(List<SavedPawn> rows)
        {
            foreach (SavedPawn row in rows)
            {
                Pawn pawnRow = row?.pawn;
                if (pawnRow != null && row.queueFinalizerId >= 0)
                {
                    queueFinalizers[pawnRow] = row.queueFinalizerId;
                }
                if (pawnRow != null && row.followOnWork)
                {
                    followOnPawns.Add(pawnRow);
                }
                if (pawnRow != null && row.parkedGiver != null)
                {
                    parkedMarks[pawnRow] = new ParkedMark { Cell = row.parkedCell, Giver = row.parkedGiver };
                }
                if (pawnRow != null && row.pausedNeed != null && pausedForNeed.TryGetValue(pawnRow, out PauseInfo restoredPause))
                {
                    // Q39 review: a restored pause remembers that Rest was low.
                    restoredPause.sawLowRest = row.pausedNeed.StartsWith("Rest");
                    pausedForNeed[pawnRow] = restoredPause;
                    // Q36 review: held queued steps come back with the pause.
                    if (row.heldSteps != null && row.heldSteps.Count > 0)
                    {
                        heldQueueSteps[pawnRow] = new List<QueuedJob>(row.heldSteps.Where(q => q?.job != null));
                        foreach (QueuedJob restoredStep in heldQueueSteps[pawnRow])
                        {
                            NoteModIssued(restoredStep.job);
                        }
                    }
                }

                Pawn pawn = row?.pawn;
                if (pawn == null || pawn.jobs == null || !activeSweeps.TryGetValue(pawn, out SweepOrder order))
                {
                    continue;
                }

                int stampedQueued = 0;
                int byTag = 0;
                bool stampedRunning = false;
                Job current = pawn.jobs.curJob;
                WorkGiver_Scanner scanner = order.WorkGiverDef?.Worker as WorkGiver_Scanner;
                if (current != null && WasTaggedAtSave(row, current))
                {
                    NoteModIssued(current);
                    stampedRunning = true;
                    byTag++;
                }
                else if (current != null && ((current.playerForced && row.ourJobId >= 0 && current.loadID == row.ourJobId)
                    || (!row.tagsSaved && IsRestoredOwnStep(pawn, current, order, scanner, row.ourJobDef))))
                {
                    NoteModIssued(current);
                    stampedRunning = true;
                }

                // ourJob sitting in the queue at save (a forced job queued ahead
                // of it, M Tranca 2026-12-07): put it back, so TryReportForeignJob
                // reads the job ahead as queued ahead of the order, not a takeover.
                // Saves made before job tags were saved fall back to the first own step in
                // the queue when the running job is not the order's.
                Job queuedOurs = null;
                Job firstOwnQueued = null;
                JobQueue queue = pawn.jobs.jobQueue;
                for (int i = 0; queue != null && i < queue.Count; i++)
                {
                    Job queued = queue[i]?.job;
                    if (queued == null)
                    {
                        continue;
                    }

                    bool tagged = WasTaggedAtSave(row, queued);
                    if (tagged || (!row.tagsSaved && IsRestoredOwnStep(pawn, queued, order, scanner, row.ourJobDef)))
                    {
                        NoteModIssued(queued);
                        stampedQueued++;
                        if (tagged)
                        {
                            byTag++;
                        }
                        if (firstOwnQueued == null && IsOwnOrderStep(pawn, queued))
                        {
                            firstOwnQueued = queued;
                        }
                        if (row.ourQueuedJobId >= 0 && queued.loadID == row.ourQueuedJobId)
                        {
                            queuedOurs = queued;
                        }
                    }
                }

                if (queuedOurs == null && !row.tagsSaved && !stampedRunning)
                {
                    queuedOurs = firstOwnQueued;
                }
                bool queuedReadopted = false;
                if (queuedOurs != null && !(ourJob.TryGetValue(pawn, out Job ourNow) && ourNow != null))
                {
                    ourJob[pawn] = queuedOurs;
                    queuedReadopted = true;
                }

                Logger.Message($"{pawn.LabelShort}: after game load re-marked as this order's own steps: running job {(stampedRunning ? "yes" : "no")} ({DescribeJob(current)}), {stampedQueued} of {queue?.Count ?? 0} queued"
                    + (row.tagsSaved ? $" ({byTag} by the tag saved with the game)" : " (save made before job tags were saved: matched by target)")
                    + (queuedReadopted ? $"; the order's job is queued ({DescribeJob(queuedOurs)})" : ""));
            }
        }

        // The rule for "this restored job is the order's own step", used for
        // the running job and the queued ones alike: player-forced, not a
        // meal, nap, joy or emergency job, and either carrying the order's
        // work giver or on a target the order's scanner accepts for this pawn.
        // Q38, 2026-11-15, by order ("fix it but I still want the clean-before-job
        // to fire as per the mod which makes it happen"): the scanner re-test
        // below rejected Greedy's queued Clean right after a load (reserved or
        // not yet visible; not verified). A queued job whose type is the one
        // this mod last handed the pawn (ourJobDef) and whose target the
        // scanner's potential-work request accepts now counts as the order's
        // own without the re-test. Nothing is added to or removed from the
        // queue, so the other mod's clean-before-job steps run as before.
        private static bool IsRestoredOwnStep(Pawn pawn, Job job, SweepOrder order, WorkGiver_Scanner scanner, string ourJobDef)
        {
            if (job?.def == null || !job.playerForced || job.def == JobDefOf.Ingest
                || job.def == JobDefOf.LayDown || job.def.joyKind != null
                || (job.workGiverDef != null && job.workGiverDef.emergency))
            {
                return false;
            }

            if (job.workGiverDef != null && job.workGiverDef == order.WorkGiverDef)
            {
                return true;
            }
            if (scanner == null)
            {
                return false;
            }

            // 2026-12-07 (Lady DNBL-2242-540, Lee/Clever/Mabrei/Brinbustma
            // CleanFilth, M Tranca): the order's target is not always targetA.
            // A haul to a blueprint names it as targetB (HaulToContainer); a
            // vanilla Clean holds its filth in targetQueueA with targetA empty
            // (WorkGiver_CleanFilth.JobOnThing, verified in lib\Assembly-CSharp.dll).
            // Every slot is tested now: A, B, C and both target queues. Only a
            // target inside the order's own area counts (and, for a split order
            // such as chop wood or cut plants, one its filter accepts), so a
            // forced job on something elsewhere still ends the order. This is
            // the fallback for saves without issuedJobIds; those are exact.
            foreach (LocalTargetInfo t in JobTargets(job))
            {
                if (!InOrderScope(order, t))
                {
                    continue;
                }

                try
                {
                    if (order.WorkstationTarget != null && t.HasThing && t.Thing == order.WorkstationTarget)
                    {
                        return true;
                    }

                    bool retest = t.HasThing ? scanner.HasJobOnThing(pawn, t.Thing, true)
                        : scanner.HasJobOnCell(pawn, t.Cell, true);
                    if (retest)
                    {
                        return true;
                    }

                    if (ourJobDef != null && job.def.defName == ourJobDef
                        && (!t.HasThing || scanner.PotentialWorkThingRequest.Accepts(t.Thing)))
                    {
                        return true;
                    }
                }
                catch (Exception)
                {
                    // a vanilla worker refusing an odd target by throwing is a "no" for that slot
                }
            }

            return false;
        }

        // True when this job's loadID was saved as carrying the mod-issued stamp.
        private static bool WasTaggedAtSave(SavedPawn row, Job job)
        {
            return job != null && row?.issuedJobIds != null && row.issuedJobIds.Contains(job.loadID);
        }

        // loadIDs of the pawn's running and queued jobs this mod issued, for the save.
        private static List<int> IssuedJobIds(Pawn pawn)
        {
            List<int> ids = null;
            Job current = pawn.jobs?.curJob;
            if (IsModIssued(current))
            {
                ids = new List<int> { current.loadID };
            }

            JobQueue queue = pawn.jobs?.jobQueue;
            for (int i = 0; queue != null && i < queue.Count; i++)
            {
                Job queued = queue[i]?.job;
                if (IsModIssued(queued))
                {
                    (ids ?? (ids = new List<int>())).Add(queued.loadID);
                }
            }

            return ids;
        }

        // Every valid target the job names: A, B, C, then the two target queues.
        private static IEnumerable<LocalTargetInfo> JobTargets(Job job)
        {
            LocalTargetInfo[] slots = { job.targetA, job.targetB, job.targetC };
            foreach (LocalTargetInfo t in slots)
            {
                if (t.IsValid)
                {
                    yield return t;
                }
            }

            foreach (List<LocalTargetInfo> queue in new[] { job.targetQueueA, job.targetQueueB })
            {
                if (queue == null)
                {
                    continue;
                }
                foreach (LocalTargetInfo t in queue)
                {
                    if (t.IsValid)
                    {
                        yield return t;
                    }
                }
            }
        }

        // Inside the order's own reach: a station order covers anything (the
        // station and its bill decide); an area order covers ScanRadius around
        // ScanCenter (the same circle its pool and rescans are built from) and,
        // for a thing, its TargetFilter when it has one.
        private static bool InOrderScope(SweepOrder order, LocalTargetInfo t)
        {
            if (!t.IsValid || (t.HasThing && t.Thing.Destroyed))
            {
                return false;
            }
            if (order.WorkstationTarget != null)
            {
                return true;
            }
            if (t.HasThing && order.TargetFilter != null && !order.TargetFilter(t.Thing))
            {
                return false;
            }
            if (order.ScanRadius <= 0)
            {
                return true;
            }

            IntVec3 cell = t.HasThing ? t.Thing.PositionHeld : t.Cell;
            if (t.HasThing)
            {
                CellRect rect = t.Thing.Spawned ? t.Thing.OccupiedRect() : CellRect.SingleCell(cell);
                return rect.ClosestDistSquaredTo(order.ScanCenter) <= order.ScanRadius * order.ScanRadius;
            }
            return (cell - order.ScanCenter).LengthHorizontalSquared <= order.ScanRadius * order.ScanRadius;
        }

        // Section 35 item 6. Run after RestoreOrders (kept separate so that
        // locked method is untouched). A pawn saved while a shift-queued bench
        // order waited on its current job gets that job, as loaded, marked as
        // the awaited one again; without it TryReportForeignJob reads the
        // forced job as a takeover and ends the order.
        private void ReadoptAwaitedJobs(List<SavedPawn> rows)
        {
            foreach (SavedPawn row in rows)
            {
                Pawn pawn = row?.pawn;
                if (row == null || !row.awaitingCurrent || pawn == null || !activeSweeps.ContainsKey(pawn))
                {
                    continue;
                }

                Job current = pawn.jobs?.curJob;
                if (current == null)
                {
                    Logger.Message($"{pawn.LabelShort}: the queued order was waiting on the pawn's job at save, but the pawn has no job after load; not marked as waiting");
                    continue;
                }

                awaitingCurrentJob[pawn] = current;
                Logger.Message($"{pawn.LabelShort}: after game load the queued order is again waiting on {DescribeJob(current)}");
            }
        }

        // Q169: put back the "order waits for the pawn to get up" marks. A pawn
        // still lying down after load would be re-marked by TryReportForeignJob
        // anyway; this covers one already up at save.
        private void RestoreRestInterruptions(List<SavedPawn> rows)
        {
            foreach (SavedPawn row in rows)
            {
                Pawn pawn = row?.pawn;
                if (row?.restInterruptedBy == null || pawn == null || !activeSweeps.ContainsKey(pawn))
                {
                    continue;
                }

                vanillaRestInterruption[pawn] = row.restInterruptedBy;
                Logger.Message($"{pawn.LabelShort}: after game load the order again waits to take the pawn back after the interruption by {row.restInterruptedBy}");
            }
        }

        // LOCKED (dnbl H7) - passed 5x in play 2026-10-22; do not change without the user's explicit order.
        private void RestoreOrders(List<SavedOrder> table, List<SavedPawn> rows)
        {
            var built = new SweepOrder[table.Count];
            var whyNot = new string[table.Count];
            for (int i = 0; i < table.Count; i++)
            {
                whyNot[i] = table[i] == null ? "the saved order is unreadable" : RebuildOrder(table[i], out built[i]);
            }

            int resumed = 0, ended = 0;
            foreach (SavedPawn row in rows)
            {
                try
                {
                    if (RestoreRow(row, table, built, whyNot))
                    {
                        resumed++;
                    }
                    else
                    {
                        ended++;
                    }
                }
                catch (Exception ex)
                {
                    ended++;
                    Logger.Warning($"{row?.pawn?.LabelShort}: restoring this pawn's open order after load threw {ex.GetType().Name}: {ex.Message}");
                }
            }

            Logger.Message($"Open orders after game load: {resumed} resumed, {ended} ended ({rows.Count} saved)");
        }

        private bool RestoreRow(SavedPawn row, List<SavedOrder> table, SweepOrder[] built, string[] whyNot)
        {
            Pawn pawn = row.pawn;
            bool activeKnown = row.active >= 0 && row.active < table.Count && table[row.active] != null;
            SavedOrder savedActive = activeKnown ? table[row.active] : null;
            string id = row.orderId ?? NextOrderId();
            string name = pawn?.LabelShort ?? "(a pawn that no longer exists)";
            string kind = savedActive?.workGiver?.defName ?? "unknown";
            string where = savedActive != null ? SavedWhere(savedActive) : "?";
            int queuedCount = row.queued?.Count ?? 0;

            string gone = null;
            if (pawn == null || pawn.Destroyed || pawn.Discarded)
            {
                gone = "pawn gone";
            }
            else if (pawn.Dead)
            {
                gone = "pawn dead";
            }
            else if (!pawn.Spawned || pawn.Map != map)
            {
                gone = "pawn not on this map";
            }
            else if (!activeKnown)
            {
                gone = "the saved order is unreadable";
            }
            else if (whyNot[row.active] != null)
            {
                gone = whyNot[row.active];
            }

            if (gone != null)
            {
                Logger.Order($"ORDER {id} ended (game loaded: {gone}): {name} sweep {kind} {where}"
                    + (queuedCount > 0 ? $"; {queuedCount} queued order{(queuedCount == 1 ? "" : "s")} dropped" : ""));
                return false;
            }

            SweepOrder order = built[row.active];
            activeSweeps[pawn] = order;
            orderIds[pawn] = id;
            if (row.started)
            {
                orderStarted.Add(pawn);
            }
            else
            {
                orderStarted.Remove(pawn);
            }

            int queuedKept = 0;
            if (queuedCount > 0)
            {
                var queue = new List<SweepOrder>();
                foreach (int at in row.queued)
                {
                    if (at >= 0 && at < built.Length && built[at] != null)
                    {
                        queue.Add(built[at]);
                    }
                    else
                    {
                        string queuedWhy = at >= 0 && at < whyNot.Length ? whyNot[at] : "the saved order is unreadable";
                        Logger.Message($"{name}: a queued order was dropped after game load - {queuedWhy}");
                    }
                }
                queuedKept = queue.Count;
                if (queue.Count > 0)
                {
                    queuedOrders[pawn] = queue;
                }
            }

            // The job the pawn is on came back with the save. Trusted as ours
            // only when it is forced AND it is the very job this mod had
            // handed the pawn at save time (matched by saved load id). Any
            // other forced job is left unrecorded so TryReportForeignJob
            // reads it as the player taking over and clears the order.
            Job current = pawn.jobs?.curJob;
            if (current != null && current.playerForced && row.ourJobId >= 0 && current.loadID == row.ourJobId)
            {
                ourJob[pawn] = current;
            }

            // A pause held at save is put back as it was, for every order
            // kind, so the pawn's own eat/sleep/joy job is not read as a
            // takeover and the order resumes once the need is met.
            if (row.pausedNeed != null)
            {
                int nowTick = Find.TickManager?.TicksGame ?? 0;
                pausedForNeed[pawn] = new PauseInfo
                {
                    tick = nowTick,
                    need = row.pausedNeed,
                    lastForceCheckTick = nowTick
                };
            }

            Logger.Order($"ORDER {id} resumed: {name} after game load - sweep {kind} {where}"
                + (queuedKept > 0 ? $", {queuedKept} queued" : "")
                + (row.pausedNeed != null ? $", paused for {row.pausedNeed} (restored)" : "")
                + $"; pawn is on {DescribeJob(current)}");
            return true;
        }

        // Throttle for GiveJobFailedThrottled below - one line per pawn per
        // window rather than one per reentrant crash, same shape as
        // JobDriver_StuffAndHaul's skip-log tables. 2026-09-26.
        private const int GiveJobFailedQuietTicks = 250;
        private static readonly Dictionary<Pawn, int> giveJobFailedLogExpiry = new Dictionary<Pawn, int>();

        // Throttle for the missing-sweep-state warning below - same shape as
        // GiveJobFailedQuietTicks/giveJobFailedLogExpiry above, and caused by
        // the same class of reentrancy. Added 2026-09-27.
        private const int MissingSweepStateQuietTicks = 250;
        private static readonly Dictionary<Pawn, int> missingSweepStateLogExpiry = new Dictionary<Pawn, int>();

        // Tick on which each pawn's order was last removed from activeSweeps.
        // Lets the missing-sweep-state line tell the expected same-tick race
        // (order ended earlier this tick) from an entry lost without an
        // ending. Added 2026-11-18.
        private static readonly Dictionary<Pawn, int> lastSweepEndTick = new Dictionary<Pawn, int>();

        // Throttle for MapComponentTickThrottled below - same shape again.
        // Added 2026-09-27 per user order: "Don't end all pawn's activities
        // because one pawn stopped." Before this, an unhandled exception
        // anywhere in one pawn's turn through this loop (ClearSweeps,
        // TryResumeFromNeed, TryScannerWatchdog, TryWorkstationRetry,
        // TryAreaRetry, TryReportForeignJob) aborted the rest of THIS tick's
        // pass for every pawn still to come - the same silent-for-everyone-
        // else failure mode the missing-sweep-state guard above was written
        // for, just one level higher up the call stack.
        private const int MapComponentTickExceptionQuietTicks = 250;
        private static readonly Dictionary<Pawn, int> mapComponentTickExceptionLogExpiry = new Dictionary<Pawn, int>();

        private static void MapComponentTickExceptionThrottled(Pawn pawn, Exception ex)
        {
            int now = Find.TickManager.TicksGame;
            if (mapComponentTickExceptionLogExpiry.TryGetValue(pawn, out int expiry) && now < expiry)
            {
                return;
            }

            mapComponentTickExceptionLogExpiry[pawn] = now + MapComponentTickExceptionQuietTicks;
            Logger.Warning($"{Logger.Who(pawn)}: exception during this pawn's turn in the sweep tick pass - skipping {pawn.LabelShort} this tick and continuing with the rest of the pass: {ex}");
        }

        // Not throttled: unlike the tick-pass guard above, this fires at most
        // once per pawn per group-order click, never per tick, so there is no
        // message-cap risk. Added 2026-09-27, same order: a group order is
        // meant to drop the pawns who cannot and keep the pawns who can
        // (architecture doc section 9) - an unhandled exception asking one
        // pawn's own answer must not stop the rest of the group from being
        // asked in turn.
        private static void GroupOrderPawnExceptionCaught(Pawn pawn, string workGiverDefName, Exception ex)
        {
            Logger.Warning($"{Logger.Who(pawn)}: exception while asking for a job on {workGiverDefName} - {pawn.LabelShort} does not join this order, rest of the group is still asked: {ex}");
        }

        // Fixed 2026-09-26 - seen live at 21:53:48: Noob's own job ending
        // called vanilla's EnrouteManager.InterruptEnroutePawns (a
        // HaulToContainer job's destination container was full), which ended
        // a DIFFERENT pawn's job while Noob's own GiveJob call was still on
        // the stack (Job.TryMakePreToilReservations, called from inside
        // Pawn_JobTracker.TryTakeOrderedJob's own pre-check). Architecture
        // section 14 already accepts that an interrupted pawn reaches
        // Notify_JobEnded and gets reassigned reentrantly rather than being
        // thrown away - that part is by design. What is not by design: the
        // reassigned pawn's own StartJob then re-entered the SAME vanilla
        // enroute machinery a second time, and a NullReferenceException in
        // JobDriver_HaulToContainer.UpdateTracker (verified by decompiling
        // Assembly-CSharp.dll with ilspycmd - get_ThingToCarry reads
        // job.targetA fresh on every call, so a second read mid-reservation
        // found it gone) unwound uncaught through vanilla's own
        // EndCurrentJob and InterruptEnroutePawns and errored NOOB'S job -
        // an unrelated pawn three frames further up the same stack.
        // Pawn_JobTracker.StartJob has already set curJob/curDriver for the
        // reassigned pawn by the point it throws (verified: the assignment
        // at line ~291 precedes TryMakePreToilReservations at line ~296),
        // leaving that pawn on a job whose driver has no toils set up.
        // Nothing needs cleaning up for that by hand: JobDriver.DriverTick
        // finds CurToil null forever and ends the job with
        // JobCondition.Succeeded on its own very next tick, and
        // Notify_JobEnded picks the pawn back up normally from there.
        // Catching here, at the one place every sweep job is issued, keeps a
        // reentrant failure to the pawn it actually belongs to instead of
        // crashing whichever pawn's call chain it happened to unwind through.
        private static void GiveJobFailedThrottled(Pawn pawn, Job job, Exception ex)
        {
            int now = Find.TickManager.TicksGame;
            if (giveJobFailedLogExpiry.TryGetValue(pawn, out int expiry) && now < expiry)
            {
                return;
            }

            giveJobFailedLogExpiry[pawn] = now + GiveJobFailedQuietTicks;
            // Full exception now written to log instead of just the type name - 2026-09-26
            Logger.Warning($"{Logger.Who(pawn)}: declined {DescribeJob(job)} - exception starting it reentrantly: {ex.ToString()}; vanilla will end the half-started job on its own next tick and we'll pick {pawn.LabelShort} back up from there");
        }

        // every TryTakeOrderedJob in the mod goes through here - see
        // BeginAssigningJob / EndAssigningJob above
        //
        // appendBehindCurrentJob is TryTakeOrderedJob's own requestQueueing
        // parameter, passed through. Added 2026-09-21. Verified against
        // Pawn_JobTracker.TryTakeOrderedJob in this build by decompiling
        // Assembly-CSharp.dll: when requestQueueing is true and the pawn is
        // NOT idle, the method skips the branch that ends the pawn's current
        // job and instead calls jobQueue.EnqueueLast(job, tag) - the job is
        // appended behind the pawn's current job and whatever else is
        // already in its queue, and nothing is interrupted. When the pawn
        // IS idle (no current job, or an idle job), it starts the job right
        // away regardless of this flag - there is nothing to queue behind.
        //
        // Wrapped in a catch since 2026-09-26 - see GiveJobFailedThrottled
        // above. A reentrant call here (this pawn was interrupted by
        // vanilla's own job machinery while ANOTHER pawn was being handed a
        // job) can throw mid-StartJob; left uncaught it unwinds out through
        // vanilla's own call chain and errors an unrelated pawn's job.
        //
        // forcedKind (2026-10-02): non-null for a job that is its own order
        // rather than a step of a sweep - a forced meal, a forced rest - and
        // gives it its own ORDER lines. Null for a sweep step, which writes
        // the sweep order's "started" line the first time one is taken.
        //
        // Since 2026-10-05 it returns whether the job was taken, and sets
        // LastGiveJobThrew when TryTakeOrderedJob threw - see
        // AssignNextTask's recovery for why the caller needs to know.
        public static bool LastGiveJobThrew;
        public static string LastGiveJobExceptionType;

        // Consecutive GiveJob throws per pawn, cleared on a successful take.
        // After MaxGiveJobThrowsInARow the pawn is taken off its order.
        // Added 2026-10-05 on the coordinator's order.
        private const int MaxGiveJobThrowsInARow = 5;
        private static readonly Dictionary<Pawn, int> giveJobThrowStreak = new Dictionary<Pawn, int>();

        // Section 30 (2026-10-24): every job GiveJob hands out also carries
        // playerForced (TryTakeOrderedJob sets it unconditionally - see the
        // comment above TryReportForeignJob), so the flag alone cannot tell
        // the player's order from this mod's. The jobs this mod issued are
        // remembered here by reference and loadID (a pooled, reused Job gets
        // a new loadID) with the tick they were issued; entries older than
        // ModIssuedJobTicks are dropped when a new one is added.
        private const int ModIssuedJobTicks = 60000;
        private static readonly Dictionary<Job, KeyValuePair<int, int>> modIssuedJobs = new Dictionary<Job, KeyValuePair<int, int>>();

        public static bool IsModIssued(Job job)
        {
            return job != null
                && modIssuedJobs.TryGetValue(job, out KeyValuePair<int, int> stamp)
                && stamp.Key == job.loadID;
        }

        public static void ResetModIssuedJobs()
        {
            modIssuedJobs.Clear();
        }

        internal static void NoteModIssued(Job job) // internal 2026-11-15 for UnfinishedFinisher
        {
            int now = Find.TickManager.TicksGame;
            if (modIssuedJobs.Count > 64)
            {
                // 2026-12-07: a mark is never pruned while its job is still a
                // pawn's running or queued job - a queued order step can wait
                // longer than ModIssuedJobTicks, and an unmarked job is not
                // saved as the order's (IssuedJobIds) and reads as the
                // player's own after a load. A stale entry (the pooled Job
                // was reused under a new loadID) goes at once.
                List<Job> old = new List<Job>();
                foreach (KeyValuePair<Job, KeyValuePair<int, int>> entry in modIssuedJobs)
                {
                    if (entry.Key == null || entry.Value.Key != entry.Key.loadID || now - entry.Value.Value > ModIssuedJobTicks)
                    {
                        old.Add(entry.Key);
                    }
                }

                if (old.Count > 0)
                {
                    HashSet<Job> live = LivePlayerJobs();
                    old.RemoveAll(j => j != null && live.Contains(j) && modIssuedJobs[j].Key == j.loadID);
                }

                foreach (Job gone in old)
                {
                    modIssuedJobs.Remove(gone);
                }
            }

            modIssuedJobs[job] = new KeyValuePair<int, int>(job.loadID, now);
        }

        // Running and queued jobs of every player-faction pawn on every map.
        // Built only when NoteModIssued has marks old enough to prune.
        private static HashSet<Job> LivePlayerJobs()
        {
            var live = new HashSet<Job>();
            foreach (Map map in Find.Maps)
            {
                foreach (Pawn p in map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer))
                {
                    if (p.jobs == null)
                    {
                        continue;
                    }
                    if (p.jobs.curJob != null)
                    {
                        live.Add(p.jobs.curJob);
                    }
                    JobQueue queue = p.jobs.jobQueue;
                    for (int i = 0; queue != null && i < queue.Count; i++)
                    {
                        if (queue[i]?.job != null)
                        {
                            live.Add(queue[i].job);
                        }
                    }
                }
            }
            return live;
        }

        public static bool GiveJob(Pawn pawn, Job job, bool appendBehindCurrentJob = false, string forcedKind = null)
        {
            bool took = false;
            bool thisCallThrew = false;
            LastGiveJobThrew = false;
            // Diagnostic only (order "3.1", 2026-11-06): the pawn's state
            // just before the hand-off, for forced jobs. The job's def text and
            // loadID are saved now: a job that fails goes back to the pool and
            // can be reused, so the object cannot be trusted afterwards.
            string beforeState = forcedKind != null ? DescribeHandOffState(pawn) : null;
            string givenText = forcedKind != null ? DescribeJob(job) : null;
            int givenLoadID = job != null ? job.loadID : -1;
            // Section 46: the scan job we give carries no expiry. Vanilla's
            // JobOnThing sets expiryInterval 1500 with checkOverrideOnExpiry,
            // and each expiry re-runs the think tree, which swaps the pawn
            // onto ordinary work. Without it the scan runs until something
            // real ends it. Verified in Pawn_JobTracker.JobTrackerTick.
            if (job != null && job.def == JobDefOf.OperateScanner)
            {
                job.expiryInterval = -1;
                job.checkOverrideOnExpire = false;
            }
            BeginAssigningJob(pawn);
            try
            {
                took = pawn.jobs.TryTakeOrderedJob(job, JobTag.Misc, appendBehindCurrentJob);
            }
            catch (Exception ex)
            {
                thisCallThrew = true;
                LastGiveJobThrew = true;
                LastGiveJobExceptionType = ex.GetType().Name;
                GiveJobFailedThrottled(pawn, job, ex);
            }
            finally
            {
                EndAssigningJob(pawn);
            }

            if (took)
            {
                giveJobThrowStreak.Remove(pawn);
                // Section 74 review: a job that ended while it was being
                // started is pooled, and vanilla's replacement is normally
                // the same object under a new id. Never mark that one ours.
                if (job.loadID == givenLoadID)
                {
                    NoteModIssued(job);
                }
            }

            if (forcedKind != null)
            {
                TrackForcedOrder(pawn, forcedKind, job, took);
                LogHandOff(pawn, forcedKind, givenText, givenLoadID, took, thisCallThrew, beforeState);
            }
            else if (took && orderIds.TryGetValue(pawn, out string sweepOrderId) && orderStarted.Add(pawn))
            {
                Logger.Order($"ORDER {sweepOrderId} started: {pawn.LabelShort} {DescribeJob(job)} {job.targetA}");
            }

            return took;
        }

        // Order "3.1", 2026-11-06. Why is a forced job sometimes "accepted but
        // not running"? One line per forced hand-off, success or failure, so
        // the two can be compared. Members verified on Assembly-CSharp.dll:
        // Pawn_JobTracker.curJob / curDriver / jobQueue /
        // IsCurrentJobPlayerInterruptible(), JobQueue.Count,
        // JobDriver.PlayerInterruptable, Job.playerForced, Job.loadID,
        // JobDef.forceCompleteBeforeNextJob. Covers every forced job that
        // passes forcedKind, "unload stuffed cargo" included. Never throws.
        // The ORDER id is made inside TrackForcedOrder (locked) and is not
        // handed back, so the line cannot carry it; it follows that
        // method's "issued" line for the same pawn and job.
        private static string DescribeHandOffState(Pawn pawn)
        {
            try
            {
                Pawn_JobTracker jobs = pawn?.jobs;
                if (jobs == null) return "no job tracker";
                Job cur = jobs.curJob;
                string curText = cur == null ? "no current job" : $"current job {DescribeJob(cur)}, playerForced {cur.playerForced}, forceCompleteBeforeNextJob {cur.def != null && cur.def.forceCompleteBeforeNextJob}";
                string driverText = jobs.curDriver == null ? "no driver" : $"driver interruptable {jobs.curDriver.PlayerInterruptable}";
                int queued = jobs.jobQueue != null ? jobs.jobQueue.Count : -1;
                return $"{curText}, player-interruptible {jobs.IsCurrentJobPlayerInterruptible()}, {driverText}, {queued} in queue";
            }
            catch (Exception ex)
            {
                return "state unreadable (" + ex.GetType().Name + ")";
            }
        }

        private static void LogHandOff(Pawn pawn, string kind, string givenText, int givenLoadID, bool took, bool threw, string before)
        {
            try
            {
                Pawn_JobTracker jobs = pawn?.jobs;
                Job cur = jobs?.curJob;
                bool running = cur != null && givenLoadID != -1 && cur.loadID == givenLoadID;
                bool queuedNow = false;
                if (jobs?.jobQueue != null)
                {
                    for (int i = 0; i < jobs.jobQueue.Count; i++)
                    {
                        if (givenLoadID != -1 && jobs.jobQueue[i].job != null && jobs.jobQueue[i].job.loadID == givenLoadID) { queuedNow = true; break; }
                    }
                }

                Logger.Order($"HANDOFF {pawn?.LabelShort}: {kind} {givenText} - game {(threw ? "threw an exception" : took ? "accepted it" : "refused it")}, our job running now: {running}, our job in queue: {queuedNow}, our job id {givenLoadID}, pawn now on {DescribeJob(cur)} (job id {(cur != null ? cur.loadID.ToString() : "none")}); before the call: {before}");
            }
            catch (Exception ex)
            {
                Logger.Warning("hand-off diagnostic failed: " + ex.GetType().Name);
            }
        }

        // ORDER lines, ordered 2026-10-02 - one id per order per pawn, three
        // kinds of line a script can match:
        //   ORDER DNBL-n issued: <pawn> <order kind> <detail>
        //   ORDER DNBL-n started: <pawn> <job def> <target>
        //   ORDER DNBL-n ended (<reason>): <pawn> <detail>
        // A sweep order is issued when the pawn joins it (NoteOrderIssued),
        // started when the first sweep job is taken (GiveJob) and ended in
        // EndOrder, the one place every sweep ending passes through. Forced
        // meals, forced rests and Drop everything are orders of their own.
        // Each line fires once per order per pawn, never per tick or target.
        // LOCKED (dnbl H2) - passed 5x in play 2026-10-05; do not change without the user's explicit order.
        // Region: orderCounter / launchStamp through TrackForcedOrder (order id stamp and ORDER ended-with-reason lines).
        private static int orderCounter;
        private static readonly string launchStamp = DateTime.Now.ToString("HHmm");

        // The input behind the click that is starting orders right now, set
        // by FloatMenuPatch around BeginSweep so NoteOrderIssued can name
        // it. Null when an order starts without a click (a queued order
        // taking over, StartNextQueued).
        public static string LastClickKeys;

        private static readonly Dictionary<Pawn, string> orderIds = new Dictionary<Pawn, string>();
        private static readonly HashSet<Pawn> orderStarted = new HashSet<Pawn>();

        // The pawn's current sweep order id, or "DNBL-?" when it has none
        // (a pause with no sweep behind it should not happen).
        private static string OrderIdFor(Pawn pawn)
        {
            return orderIds.TryGetValue(pawn, out string id) ? id : "DNBL-?";
        }

        public static string NextOrderId()
        {
            // 2026-10-04: the counter restarts at 1 on every launch, so the
            // same id named different orders across sessions in one log. The
            // launch stamp (HHmm, no spaces) makes it unique: DNBL-2243-24.
            return "DNBL-" + launchStamp + "-" + (++orderCounter);
        }

        private static void NoteOrderIssued(Pawn pawn, SweepOrder order)
        {
            string id = NextOrderId();
            orderIds[pawn] = id;
            orderStarted.Remove(pawn);
            Logger.Order($"ORDER {id} issued: {pawn.LabelShort} sweep {order.WorkGiverDef.defName} {DescribeWhere(order)} ({LastClickKeys ?? "keys: none - a queued order taking over"})");
        }

        // The words for how a driver's job ended. Job.playerInterruptedForced
        // is still intact while JobDriver.Cleanup runs finish actions - the
        // job is only pooled (and cleared) afterwards.
        public static string DescribeEnding(Pawn pawn, JobCondition condition, Job job)
        {
            if (pawn.Dead) return "pawn dead";
            if (pawn.Downed) return "pawn downed";
            switch (condition)
            {
                case JobCondition.Succeeded:
                    return "finished";
                case JobCondition.InterruptForced:
                    return job != null && job.playerInterruptedForced ? "player gave a different order" : "interrupted by another job";
                case JobCondition.Incompletable:
                    return "target gone or unreachable";
                default:
                    return condition.ToString();
            }
        }

        // For a job that is an order by itself. Started and ended lines both
        // come from the pawn's own JobDriver: AddFinishAction is public and
        // JobDriver.Cleanup runs it for every ending with the condition, so
        // no patch is needed.
        public static void TrackForcedOrder(Pawn pawn, string kind, Job job, bool took)
        {
            string name = pawn.LabelShort;
            string def = job?.def?.defName ?? "no job";
            string target = job != null ? job.targetA.ToString() : "-";
            string id = NextOrderId();
            Logger.Order($"ORDER {id} issued: {name} {kind} {def} {target} (keys: none - issued by the mod's own check, not a click)");

            Job cur = pawn.jobs?.curJob;
            JobDriver driver = pawn.jobs?.curDriver;
            if (!took)
            {
                Logger.Order($"ORDER {id} ended (failed to start: the game refused the order): {name} {def} {target}");
                return;
            }

            if (cur == null || !ReferenceEquals(cur, job) || driver == null)
            {
                Logger.Order($"ORDER {id} ended (failed to start: accepted but not running, pawn is on {DescribeJob(cur)}): {name} {def} {target}");
                return;
            }

            Logger.Order($"ORDER {id} started: {name} {def} {target}");
            driver.AddFinishAction(condition =>
            {
                Logger.Order($"ORDER {id} ended ({DescribeEnding(pawn, condition, job)}): {name} {def} {target} ({condition})");
            });
        }

        // END LOCKED (dnbl H2)

        // The pawn's current sweep ORDER id for the item ledger, or null
        // when it has none (a plain haul with no order behind it). Added
        // 2026-10-11 beside, not inside, the locked region.
        public static string CurrentOrderIdOrNull(Pawn pawn)
        {
            return pawn != null && orderIds.TryGetValue(pawn, out string id) ? id : null;
        }

        // "DoBill Make_ComponentIndustrial", "HaulToCell", or "no job".
        //
        // job.def alone was what every assignment and job-ended line carried,
        // and for a bench order that is the word "DoBill" and nothing else -
        // which recipe the pawn was actually making was never written down.
        // On 2026-09-17 that was the one question the evening's log could not
        // answer. job.bill and Bill.recipe are both plain fields (read off
        // lib\Assembly-CSharp.dll, not remembered), so this cannot throw and
        // allocates only when there is a bill. Added 2026-09-18.
        internal static string DescribeJob(Job job)
        {
            if (job?.def == null)
            {
                return "no job";
            }

            RecipeDef recipe = job.bill?.recipe;
            return recipe == null ? job.def.defName : $"{job.def.defName} {recipe.defName}";
        }

        // "JobGiver_Work [Assembly-CSharp]" - the ThinkNode that issued a job
        // and the assembly that node came from, which is what names the mod
        // responsible when it is not vanilla. Same idea as JobSourcePatch,
        // read off Job.jobGiver, which is a plain ThinkNode field on Job.
        // Added 2026-09-18.
        private static string DescribeJobSource(Job job)
        {
            ThinkNode giver = job?.jobGiver;
            if (giver == null)
            {
                return job != null && job.playerForced ? "no job giver (player-forced)" : "no job giver";
            }

            Type type = giver.GetType();
            return $"{type.Name} [{type.Assembly.GetName().Name}]";
        }

        public override void MapComponentTick()
        {
            // Q180.1-A: before the early return - the order has just ended, so
            // activeSweeps may well be empty. Does nothing unless a watch is open.
            PollNextJobAfterOrder();

            // Section 73: flagged benches only; returns at once when none is flagged.
            PollAlwaysUse();

            // Section 77: meals queued behind a clothes change.
            PollQueuedMeals();

            if (activeSweeps.Count == 0 || Find.TickManager.TicksGame % StateCheckIntervalTicks != 0)
            {
                return;
            }

            // snapshot keys - RemoveSweep mutates activeSweeps mid-loop otherwise
            var pawns = new List<Pawn>(activeSweeps.Keys);
            foreach (Pawn pawn in pawns)
            {
                // Wrapped per-pawn 2026-09-27 per user order: "Don't end all
                // pawn's activities because one pawn stopped." Before this,
                // an exception anywhere below - ClearSweeps, TryResumeFromNeed,
                // the three retries, TryReportForeignJob - aborted the rest of
                // THIS tick's pass for every other swept pawn on the map, not
                // just the one that threw. See MapComponentTickExceptionThrottled
                // above.
                try
                {
                    if (pawn.Dead || pawn.Downed || pawn.InMentalState || pawn.Map != map)
                    {
                        // the pawn is out of the work, so its queued orders go
                        // too - architecture section 12, decision 4
                        ClearSweeps(pawn,
                            pawn.Dead ? "dead"
                            : pawn.Downed ? "downed"
                            : pawn.InMentalState ? "mental break"
                            : "left the map");
                        continue;
                    }

                    // Changed 2026-11-15 by order (Q58, "Yes"): drafting pauses
                    // the order instead of ending it; undrafting resumes it.
                    // Architecture section 52.
                    if (pawn.Drafted)
                    {
                        // vanilla's draft clears the mark; drop our copy too
                        parkedMarks.Remove(pawn);
                        followOnPawns.Remove(pawn);
                        if (!pausedForNeed.TryGetValue(pawn, out PauseInfo draftedPause))
                        {
                            PauseForDraft(pawn);
                        }
                        // Section 81: drafting clears the job queue (vanilla's
                        // Drafted setter), so the queued order is gone. Relabel
                        // so the resume line does not call it done.
                        else if (draftedPause.need == QueuedOrderPauseLabel && !PlayersQueuedOrder(pawn, out _))
                        {
                            draftedPause.need = DraftPauseLabel;
                            pausedForNeed[pawn] = draftedPause;
                            Logger.Order($"ORDER {OrderIdFor(pawn)} paused - drafted: {pawn.LabelShort} (the draft dropped the player's queued order)");
                        }

                        continue;
                    }

                    // scanner orders never arm a retry (their JobOnThing has no
                    // null path) and bench orders are never scanner work, so
                    // these two are exclusive - the watchdog just returns on
                    // anything that isn't a scanner.
                    // Resuming used to happen ONLY on a job end. A pawn whose
                    // need recovered without ending a job we would hear about -
                    // or whose replacement jobs all ended while still under
                    // threshold - sat paused with nothing left to prompt a
                    // second look. Polled here for the same reason the three
                    // retries below are: there is no event to hang it on.
                    // Crashed live 2026-09-27 09:30:39: activeSweeps[pawn] threw
                    // KeyNotFoundException (Dictionary.get_Item) here, taking
                    // down the rest of this tick's pass for every other swept
                    // pawn on the map. `pawns` is a snapshot of activeSweeps.Keys
                    // taken at the top of this call, so every entry existed at
                    // that instant - but an earlier pawn's own turn in THIS SAME
                    // pass can remove a LATER pawn's entry before its turn comes
                    // up: AssignNextTask -> GiveJob can reenter vanilla's own job
                    // machinery (the same reentrancy GiveJobFailedThrottled
                    // above exists for, 2026-09-26) and end a different pawn's
                    // job, which can reach RemoveSweep/ClearSweeps for that pawn
                    // through the ordinary (non-suppressed) path. No matching
                    // "sweep ended" line was found in the log for this crash,
                    // so the exact removal could not be pinned to a pawn or a
                    // call site from the log alone - guarded defensively rather
                    // than left to crash the rest of the pass.
                    if (!activeSweeps.TryGetValue(pawn, out SweepOrder activeOrder))
                    {
                        int now = Find.TickManager.TicksGame;
                        if (!missingSweepStateLogExpiry.TryGetValue(pawn, out int expiry) || now >= expiry)
                        {
                            missingSweepStateLogExpiry[pawn] = now + MissingSweepStateQuietTicks;
                            string vanishedMsg = $"{Logger.Who(pawn)}: sweep state vanished mid-tick (no activeSweeps entry left by the time this pass reached it) - skipping this pawn this tick rather than crash the rest of the pass";
                            // expected race when the order ended earlier this same tick
                            if (lastSweepEndTick.TryGetValue(pawn, out int endedTick) && endedTick == now)
                            {
                                Logger.Message(vanishedMsg + " (the order ended earlier this tick)");
                            }
                            else
                            {
                                Logger.Warning(vanishedMsg);
                            }
                        }

                        continue;
                    }

                    // Section 70 (2026-12-18): a transport pod launched mid-order.
                    if (TryEndGoneTargetOrder(pawn, activeOrder))
                    {
                        continue;
                    }

                    ParkEarlyMark(pawn);

                    // Section 81: before the resume and the retries, any of which
                    // could hand out work and clear the player's queued order.
                    if (TryPauseForPlayersOrder(pawn, activeOrder))
                    {
                        continue;
                    }

                    if (TryResumeFromNeed(pawn, activeOrder))
                    {
                        continue;
                    }

                    TryScannerWatchdog(pawn);
                    TryWorkstationRetry(pawn);
                    TryAreaRetry(pawn);
                    TryResumeIdle(pawn, activeOrder);
                    TryReturnAfterAutoResponse(pawn, activeOrder);

                    // last, because the three above can end the order or hand
                    // the pawn a fresh job in this same pass, and either answers
                    // the question this one asks
                    TryReportForeignJob(pawn);
                }
                catch (Exception ex)
                {
                    MapComponentTickExceptionThrottled(pawn, ex);
                }
            }
        }

        // End the sweep when a genuine external order has taken the pawn
        // over; report, without ending, when vanilla is merely driving the
        // pawn on its own. Added 2026-09-18 - architecture section 15.
        // Rewritten 2026-09-27 - architecture section 16.
        //
        // This is the case that cost the evening of 2026-09-17: Pelican was
        // on a "* fabricate things until done" order, stopped fabricating,
        // was handed flak jackets by vanilla instead, and the mod went on
        // believing it held him with not one line written about any of it.
        // The 2026-09-18 fix wrote the line but never ended the sweep, which
        // is a second, separate bug from the one that prompted it: a direct
        // player order to a swept pawn was reported as a takeover here and
        // then reclaimed anyway the next time any job of the pawn's ended,
        // because Notify_JobEnded's default for an unexplained job end is
        // "my own task finished, hand out the next one." Confirmed
        // 2026-09-27 against a live log: Kiriko and Bax both kept
        // re-registering on their HaulGeneral order after being given direct
        // orders, and the only thing that ever released a pawn all session
        // was a fresh sweep order replacing the old one outright (ClearSweeps'
        // own "replaced by a new ... order" path). Notify_JobEnded's
        // playerInterruptedForced check (2026-09-26) never once fired in
        // that log either - JobTrackerPatch's postfix discards an ended job
        // as self-caused whenever this mod is mid-hand-off for the same
        // pawn, and vanilla's TryTakeOrderedJob sets that same flag on ANY
        // job it replaces, including this mod's own - so the flag cannot
        // tell the two apart at that check.
        //
        // A first version of this fix (2026-09-27, same day) ended the
        // sweep on ANY curJob that was not the job this mod handed out. Too
        // broad - caught in review before being run in a game. Verified by
        // decompiling lib\Assembly-CSharp.dll: Pawn_JobTracker.StartJob, when
        // replacing an existing job, ends the old one through
        // CleanupCurrentJob directly (line ~269) rather than through
        // EndCurrentJob - so a job vanilla starts this way never touches this
        // mod's Harmony patch at all, and the pawn can be well into it long
        // before this 60-tick poll ever sees the mismatch. That path is how
        // a LOT of ordinary vanilla driving works: Verse.AI.Toils_Recipe.
        // FinishRecipeAndStartStoringProduct calls
        // actor.jobs.StartJob(HaulAIUtility.HaulToCellStorageJob(...), ...)
        // directly to haul a finished bill's product to the best stockpile
        // (line ~277) - every "make X until done" sweep would have ended
        // after its first product. Pawn_JobTracker.EndCurrentJob's own
        // opportunistic-job and Wait_MaintainPosture fallbacks (~408-420),
        // and CheckForJobOverride_NewTemp's higher-priority think-tree job
        // (~543, used for a fire, a hostile, self-preservation, a mental
        // break or a prison break - CLAUDE.md section 16's allowed
        // interrupts all arrive this way) all go through StartJob the same
        // way, as does TryFindAndStartJob picking the pawn's own next
        // ordinary job (eating, sleeping, joy).
        //
        // The discriminator: Verse.AI.Job.playerForced is set to true in
        // exactly one place in the whole decompiled assembly -
        // Pawn_JobTracker.TryTakeOrderedJob, line 858, unconditionally on
        // every call - and none of the StartJob-only paths above ever touch
        // it, so it stays false on whatever they hand the pawn. It survives
        // onto whatever job eventually runs even when the pawn was idle at
        // the moment of the order: TryTakeOrderedJob's own idle branch
        // enqueues the SAME Job object and starts it through
        // CheckForJobOverride_NewTemp -> StartJob, and StartJob never resets
        // the flag. This mod's own GiveJob goes through TryTakeOrderedJob
        // too and gets the flag as well, which is why it is not read alone -
        // only `playerForced && not the job this mod handed out` means a
        // genuine external order (the player's, or another mod's own
        // TryTakeOrderedJob call - Be Lazy's pending gizmo work would be
        // one). Checked before the paused/retry guards below, not after, so
        // a direct order given while this mod has let go of the pawn for a
        // moment - a need pause, a workstation retry, an area retry - still
        // ends the sweep instead of being missed until the gap closes.
        //
        // Why a tick check and not a hook on the job starting.
        // Pawn_JobTracker.EndCurrentJob calls TryFindAndStartJob inside its
        // own body, so vanilla has already started a replacement job by the
        // time this mod's postfix on EndCurrentJob runs and hands out the
        // next sweep job. Asking the question as the job starts would
        // therefore be true on every ordinary handover, which is once per
        // target. Asking it 60 ticks later asks it of a settled pawn, and
        // the answer is a real disagreement rather than a moment in the
        // handover.
        private void TryReportForeignJob(Pawn pawn)
        {
            if (!activeSweeps.TryGetValue(pawn, out SweepOrder order))
            {
                vanillaRestInterruption.Remove(pawn);
                return;
            }

            Job current = pawn.jobs?.curJob;
            ourJob.TryGetValue(pawn, out Job mine);

            // Section 35: the job a held-bench queued order is waiting on is
            // not a takeover. A different forced job given since is.
            if (current != null && awaitingCurrentJob.TryGetValue(pawn, out Job awaited) && ReferenceEquals(current, awaited))
            {
                return;
            }

            // Section 38 item 6: a job queued ahead of our still-queued order
            // runs first by design; it is not a takeover.
            if (current != null && current.playerForced && !ReferenceEquals(current, mine) && JobIsQueued(pawn, mine))
            {
                lastReportedForeignJob.TryGetValue(pawn, out Job seenAhead);
                if (!ReferenceEquals(seenAhead, current))
                {
                    lastReportedForeignJob[pawn] = current;
                    Logger.Message($"{pawn.LabelShort}: on {DescribeJob(current)} from {DescribeJobSource(current)}, a job queued ahead of the {order.WorkGiverDef.defName} order; the order stays and its job is still queued behind it");
                }
                return;
            }

            // 2026-11-15: a job this mod gave back after a need pause is forced but ours.
            if (current != null && current.playerForced && !ReferenceEquals(current, mine) && !IsModIssued(current))
            {
                // Section 81: it waited in the queue - pause, do not end.
                if (StartedFromQueue(pawn, current))
                {
                    if (!pausedForNeed.ContainsKey(pawn))
                    {
                        PauseForPlayersOrder(pawn, order, current);
                    }
                    return;
                }

                ClearSweeps(pawn, $"the player gave this pawn a different order (now on {DescribeJob(current)} from {DescribeJobSource(current)})");
                lastReportedForeignJob.Remove(pawn);
                return;
            }

            // A need pause, a workstation retry and an area retry all mean
            // vanilla is meant to be driving for now - not a takeover, and
            // already covered above if it turns out to be one. Scanner
            // orders are left to TryScannerWatchdog: a scanner job's
            // 1500-tick expiry swaps the Job object for an identical one
            // without the pawn moving, and the reference comparison below
            // would misread that as vanilla having taken over.
            if (pausedForNeed.ContainsKey(pawn)
                || workstationRetryAt.ContainsKey(pawn)
                || areaRetryAt.ContainsKey(pawn)
                || ScannerCompat.IsScannerWork(order.WorkGiverDef))
            {
                return;
            }

            if (TryReturnToOrderedBill(pawn, order, current))
            {
                return;
            }

            if (current != null && ReferenceEquals(current, mine))
            {
                lastReportedForeignJob.Remove(pawn);
                vanillaRestInterruption.Remove(pawn);
                return;
            }

            // 2026-12-08: vanilla's own LayDown (timetable Sleep slot, Rest above our
            // pause threshold) took the pawn off the order. Remember it; once the
            // pawn is up and free, hand the order's work back. Famous, art bench,
            // DNBL-2238-207: Toils_Recipe.DoRecipeWork calls CheckForJobOverride
            // every 1000 ticks on an unfinished-thing bill (verified in
            // lib\Assembly-CSharp.dll), JobGiver_GetRest scores 8 in a Sleep hour,
            // and the swap goes through StartJob -> CleanupCurrentJob, so no job
            // end of ours is ever heard. LayDown's toil never completes on its own
            // either (ToilCompleteMode.Never; it is replaced the same way when the
            // pawn wakes), so the pawn came back on vanilla work, never idle, and
            // nothing sent it back. Q169, 2026-12-08: sleep may pause a * order,
            // never end it.
            string restWait = null;
            if (vanillaRestInterruption.TryGetValue(pawn, out string interruptedBy))
            {
                restWait = RestResumeBlocker(pawn, current);
                if (restWait == null)
                {
                    vanillaRestInterruption.Remove(pawn);
                    lastReportedForeignJob.Remove(pawn);
                    Logger.Message($"{pawn.LabelShort}: the {order.WorkGiverDef.defName} order"
                        + (order.WorkstationTarget != null ? $" at {order.WorkstationTarget.LabelShort}" : "")
                        + $" resumes after the interruption by {interruptedBy}; pawn {(current == null ? "has no job" : "is on " + DescribeJob(current) + " from " + DescribeJobSource(current))}");
                    AssignNextTask(pawn, order, $"the interruption by {interruptedBy}", false, true);
                    return;
                }
            }

            // Vanilla driving the pawn on its own without an order behind
            // it - see the cases named above. Reported, not ended, same as
            // before this fix. One line per distinct foreign job, not one
            // per 60-tick poll: the same job running on for minutes writes
            // once.
            // 2026-12-08 review: "no job" counts as the same job too, so a pawn
            // left jobless (with jobs queued, which TryResumeIdle waits on) is
            // not reported every poll.
            if (lastReportedForeignJob.TryGetValue(pawn, out Job lastReported) && ReferenceEquals(current, lastReported))
            {
                return;
            }

            lastReportedForeignJob[pawn] = current;
            if (IsVanillaLayDown(current))
            {
                interruptedBy = $"{DescribeJob(current)} from {DescribeJobSource(current)}";
                vanillaRestInterruption[pawn] = interruptedBy;
                restWait = "the pawn is lying down";
            }
            string now = current == null
                ? "has no job at all"
                : $"is on {DescribeJob(current)} from {DescribeJobSource(current)}";
            Logger.Message($"{pawn.LabelShort}: we still hold the {order.WorkGiverDef.defName} order"
                + (order.WorkstationTarget != null ? $" at {order.WorkstationTarget.LabelShort}" : "")
                + $", but the pawn {now}"
                + (mine == null ? " - we have given it no job yet" : $" - the last job we gave was {DescribeJob(mine)}")
                + (restWait == null ? "" : $"; the order resumes after the interruption by {interruptedBy}, waiting because {restWait}"));
        }

        // Q169: vanilla's own lying down - not a nap this mod issued, not a
        // player order (Be Lazy's Go to Bed is forced and ends the order as a
        // player order does).
        internal static bool IsVanillaLayDown(Job job)
        {
            return job != null && job.def == JobDefOf.LayDown && !job.playerForced && !IsModIssued(job);
        }

        // Null when an order interrupted by vanilla rest may take the pawn back
        // now; otherwise why it waits. Waits while the pawn is down, lying
        // down, on a job a need pause also never cuts short (meal, drug, joy,
        // emergency, fight or flight, self-preservation), in a gathering, has
        // jobs queued (taking the order back would wipe them), has a need at
        // its threshold (NeedMonitor's pause owns that), or is in its Sleep
        // hour still able to fall asleep - vanilla would lay it down again at
        // the next override check, and pulling it to the order then is the
        // ping-pong Q169 rules out. Up on anything else, or idle, it resumes.
        private string RestResumeBlocker(Pawn pawn, Job current)
        {
            if (!pawn.Spawned || pawn.Drafted || pawn.Downed || pawn.InMentalState)
            {
                return "the pawn cannot work now";
            }
            if (IsVanillaLayDown(current))
            {
                return "the pawn is lying down";
            }
            if (current != null && IsProtectedFromNeedInterrupt(current, pawn))
            {
                return $"the pawn is on {DescribeJob(current)}";
            }
            if (pawn.GetLord() != null)
            {
                return "the pawn is in a gathering, ritual or other group activity";
            }
            if (pawn.jobs?.jobQueue != null && pawn.jobs.jobQueue.Count > 0)
            {
                return "the pawn has jobs queued";
            }
            // The pause trigger (mood margin 0), not NeedsSatisfied: that adds
            // ResumeMargin to mood, and a mood resting inside that margin
            // never starts a pause, so it would hold this resume forever. A
            // need at its trigger is paused by NeedMonitor, whose resume then
            // owns the order.
            if (NeedMonitor.CriticalNeedLabelFor(pawn) != null)
            {
                return "a need is at or below its threshold";
            }
            if (WouldSleepAgain(pawn))
            {
                return "it is the pawn's Sleep hour and it can still fall asleep";
            }
            return null;
        }

        // Mirrors JobGiver_GetRest.GetPriority's Sleep-hour case (priority 8)
        // for a humanlike: timetable Sleep, the canSleepTick passed and
        // RestUtility.CanFallAsleep (Rest under 0.75 by default, no recent
        // disturbance). Verified in lib\Assembly-CSharp.dll 2026-12-08.
        private static bool WouldSleepAgain(Pawn pawn)
        {
            return pawn.RaceProps.Humanlike && pawn.needs?.rest != null && pawn.mindState != null
                && pawn.timetable?.CurrentAssignment == TimeAssignmentDefOf.Sleep
                && Find.TickManager.TicksGame >= pawn.mindState.canSleepTick
                && RestUtility.CanFallAsleep(pawn);
        }

        // ---- section 38: a bench order stays on its own bill ----
        private const int StrayBillQuietTicks = 600;
        private static readonly Dictionary<Pawn, int> strayBillLogAt = new Dictionary<Pawn, int>();

        private static string BillIdOf(Job job)
        {
            return job != null && job.def == JobDefOf.DoBill && job.bill != null ? job.bill.GetUniqueLoadID() : null;
        }

        private static Bill FindBill(Thing station, string id)
        {
            if (id == null || !(station is IBillGiver giver) || giver.BillStack == null)
            {
                return null;
            }

            foreach (Bill bill in giver.BillStack.Bills)
            {
                if (bill.GetUniqueLoadID() == id)
                {
                    return bill;
                }
            }

            return null;
        }

        // JobOnThing for the order's bill only. WorkGiver_DoBill's bill
        // chooser is private and takes the first bill whose ShouldDoNow is
        // true; Bill_Production.ShouldDoNow is false while Bill.suspended, so
        // the other bills are suspended for this one synchronous call and
        // each is put back in the finally.
        private static Job BillJobFor(WorkGiver_Scanner scanner, Pawn pawn, SweepOrder order)
        {
            if (FinishPending(order))
            {
                return FinishUftJobFor(pawn, order);
            }

            if (order.BillLoadId == null || !(order.WorkstationTarget is IBillGiver giver) || giver.BillStack == null)
            {
                return scanner.JobOnThing(pawn, order.WorkstationTarget, true);
            }

            var saved = new List<KeyValuePair<Bill, bool>>();
            foreach (Bill bill in giver.BillStack.Bills)
            {
                saved.Add(new KeyValuePair<Bill, bool>(bill, bill.suspended));
            }

            try
            {
                foreach (KeyValuePair<Bill, bool> entry in saved)
                {
                    if (entry.Key.GetUniqueLoadID() != order.BillLoadId)
                    {
                        entry.Key.suspended = true;
                    }
                }

                return scanner.JobOnThing(pawn, order.WorkstationTarget, true);
            }
            finally
            {
                foreach (KeyValuePair<Bill, bool> entry in saved)
                {
                    entry.Key.suspended = entry.Value;
                }
            }
        }

        // Section 55: the item a Finish this order was given for is still on
        // the map, unfinished. A carried item counts (SpawnedOrAnyParentSpawned):
        // treating it as gone would let the bench fallback start a new item on
        // a one-off bill. FinishUftJobFor waits until it is set down.
        internal static bool FinishPending(SweepOrder order)
        {
            UnfinishedThing u = order?.FinishUft;
            return u != null && !u.Destroyed && u.SpawnedOrAnyParentSpawned;
        }

        // The job UnfinishedFinisher builds (vanilla's FinishUftJob shape) for
        // any pawn, not only the maker: clear the table first when it is
        // cluttered, else DoBill on the order's bill with the item as B.
        // Null when the bill is gone or suspended, or the item or table
        // cannot be reached or reserved now.
        private static Job FinishUftJobFor(Pawn pawn, SweepOrder order)
        {
            UnfinishedThing uft = order.FinishUft;
            Thing table = order.WorkstationTarget;
            if (!uft.Spawned)
            {
                return null;
            }

            if (!(FindBill(table, order.BillLoadId) is Bill_ProductionWithUft bill) || bill.DeletedOrDereferenced || bill.suspended
                || !(table is IBillGiver giver) || !giver.CurrentlyUsableForBills()
                || uft.IsForbidden(pawn) || !pawn.CanReserveAndReach(uft, PathEndMode.Touch, Danger.Deadly)
                || !pawn.CanReserveAndReach(table, PathEndMode.InteractionCell, Danger.Deadly))
            {
                return null;
            }

            Job haul = WorkGiverUtility.HaulStuffOffBillGiverJob(pawn, giver, uft);
            if (haul != null && haul.targetA.Thing != uft)
            {
                return haul;
            }

            Job job = JobMaker.MakeJob(JobDefOf.DoBill, table);
            job.bill = bill;
            job.targetQueueB = new List<LocalTargetInfo> { uft };
            job.countQueue = new List<int> { 1 };
            job.haulMode = HaulMode.ToCellNonStorage;
            return job;
        }

        // Section 80: which test in FinishUftJobFor refuses this pawn, in the same order
        // as that method. holder is set only when another pawn's reservation on the item
        // or the bench is the cause (the case a finish order waits out). Null when none
        // of the tests refuses (the null came from elsewhere).
        internal string FinishRefusalText(Pawn pawn, SweepOrder order, out Pawn holder)
        {
            holder = null;
            UnfinishedThing uft = order.FinishUft;
            Thing table = order.WorkstationTarget;
            if (uft == null || table == null)
            {
                return null;
            }
            if (!uft.Spawned)
            {
                return "the item is not on the ground (carried)";
            }
            if (!(FindBill(table, order.BillLoadId) is Bill_ProductionWithUft bill) || bill.DeletedOrDereferenced)
            {
                return "the ordered bill is gone";
            }
            if (bill.suspended)
            {
                return "the ordered bill is suspended";
            }
            if (!(table is IBillGiver giver) || !giver.CurrentlyUsableForBills())
            {
                return "the bench cannot be used for bills now";
            }
            if (uft.IsForbidden(pawn))
            {
                return "the item is forbidden";
            }
            if (!map.reservationManager.CanReserve(pawn, uft))
            {
                holder = map.reservationManager.FirstRespectedReserver(uft, pawn);
                return holder != null ? $"the item is reserved by {holder.LabelShort}" : "the item cannot be reserved";
            }
            if (!pawn.CanReach(uft, PathEndMode.Touch, Danger.Deadly))
            {
                return "the item cannot be reached";
            }
            if (!map.reservationManager.CanReserve(pawn, table))
            {
                holder = map.reservationManager.FirstRespectedReserver(table, pawn);
                return holder != null ? $"the bench is reserved by {holder.LabelShort}" : "the bench cannot be reserved";
            }
            if (!pawn.CanReach(table, PathEndMode.InteractionCell, Danger.Deadly))
            {
                return "the bench cannot be reached";
            }
            return null;
        }

        private static bool JobIsQueued(Pawn pawn, Job job)
        {
            JobQueue queue = pawn.jobs?.jobQueue;
            if (job == null || queue == null)
            {
                return false;
            }

            for (int i = 0; i < queue.Count; i++)
            {
                if (ReferenceEquals(queue[i].job, job))
                {
                    return true;
                }
            }

            return false;
        }

        // The pawn is on a DoBill job at the order's bench for another bill
        // (vanilla's JobGiver_Work took the bench's first bill after an
        // interruption): hand it the ordered bill's job instead. Silent when
        // the ordered bill has nothing startable now; the pawn is left alone.
        private bool TryReturnToOrderedBill(Pawn pawn, SweepOrder order, Job current)
        {
            if (order.BillLoadId == null || current == null || current.def != JobDefOf.DoBill || current.bill == null
                || current.targetA.Thing != order.WorkstationTarget
                || current.bill.GetUniqueLoadID() == order.BillLoadId)
            {
                return false;
            }

            // The ordered bill is waiting behind this job (section 12, decision
            // 7): do not interrupt the job and jump the queue.
            if ((ourJob.TryGetValue(pawn, out Job queuedMine) && JobIsQueued(pawn, queuedMine))
                || (awaitingCurrentJob.TryGetValue(pawn, out Job awaitedJob) && ReferenceEquals(awaitedJob, current)))
            {
                return false;
            }

            if (!(order.WorkGiverDef.Worker is WorkGiver_Scanner scanner) || BillJobFor(scanner, pawn, order) == null)
            {
                return false;
            }

            int now = Find.TickManager.TicksGame;
            if (!strayBillLogAt.TryGetValue(pawn, out int quietUntil) || now >= quietUntil)
            {
                strayBillLogAt[pawn] = now + StrayBillQuietTicks;
                Bill ordered = FindBill(order.WorkstationTarget, order.BillLoadId);
                Logger.Message($"{pawn.LabelShort}: on {DescribeJob(current)} from {DescribeJobSource(current)} at {order.WorkstationTarget.LabelShort}, not the ordered bill {ordered?.recipe?.defName}; interrupting it to return to the ordered bill");
            }

            AssignNextTask(pawn, order, "straying to another bill", false, true);
            return true;
        }

        // A job end was thrown away because this pawn's own assignment
        // caused it. Added 2026-09-18 - architecture section 15. Narrowed
        // 2026-09-19 - architecture section 14 - when AssigningJob became
        // per-pawn instead of one flag for the whole game.
        //
        // Before the narrowing, JobTrackerPatch called this for ANY pawn
        // whose job ended while this mod was handing ANY pawn a job, so the
        // text here used to have to say whether the job that ended belonged
        // to the pawn being assigned or to some other pawn caught in the
        // same window - that was the loss that cost a tamed kangaroo its
        // hauling order on 2026-09-19 (and Pelican's fabrication order on
        // 2026-09-17). Now JobTrackerPatch only calls this when the ended
        // job's own pawn is the one SweepManager.IsBeingAssigned says is
        // being handed a job right now, so it is always this pawn's own
        // assignment ending its own prior job - the legitimate case GiveJob,
        // EndSweepAndJob and PauseForNeed all rely on. A job ending for an
        // unrelated pawn no longer reaches here at all; it goes to
        // Notify_JobEnded like any other ending.
        //
        // Volume: nothing at all unless the pawn whose job ended is one we
        // hold, and then at most one line per pawn per DiscardedEndQuietTicks
        // - the ones in between are counted and the count rides on the next
        // line, the same way the area wait line collapses its repeats. This
        // should now be close to the number of assignments made, not the
        // number of pawns handed a job anywhere on the map at the same time.
        public void Notify_JobEndDiscarded(Pawn pawn, Job endedJob, JobCondition condition)
        {
            if (!activeSweeps.TryGetValue(pawn, out SweepOrder order))
            {
                return;
            }

            // Section 35 item 6: if the discarded end is the job a held-bench
            // queued order waited on, drop the marker (RimWorld pools Job
            // objects, so a stale reference could match an unrelated job
            // later). The order is not handed its first job here: the
            // assignment in progress is already giving the pawn one.
            if (awaitingCurrentJob.TryGetValue(pawn, out Job awaitedDiscarded) && endedJob != null
                && ReferenceEquals(endedJob, awaitedDiscarded))
            {
                awaitingCurrentJob.Remove(pawn);
                Logger.Message($"{pawn.LabelShort}: the job the queued {order.WorkGiverDef.defName} order waited on ended {condition} during our own assignment; no longer waiting on it");
            }

            // Section 39 review: same pooling risk for the deferred order end.
            // Our own hand-out ended the faulted job, so the pending end is
            // void; the 5-throw streak and the unspawned-station check bound
            // any repeat.
            if (endOrderAfterJob.TryGetValue(pawn, out KeyValuePair<Job, string> pendingDiscarded) && endedJob != null
                && ReferenceEquals(endedJob, pendingDiscarded.Key))
            {
                endOrderAfterJob.Remove(pawn);
                Logger.Message($"{pawn.LabelShort}: the faulted job whose order end was pending ended {condition} during our own assignment; pending end dropped ({pendingDiscarded.Value})");
            }

            int now = Find.TickManager.TicksGame;
            discardedEnds.TryGetValue(pawn, out DiscardedEndInfo info);
            if (now < info.nextLogTick)
            {
                info.suppressed++;
                discardedEnds[pawn] = info;
                return;
            }

            string alsoLost = info.suppressed == 0
                ? ""
                : $" (and {info.suppressed} more job end{(info.suppressed == 1 ? "" : "s")} of this pawn's thrown away since the last such line)";

            // 2026-12-08, wording only: the pawn's own idle job replaced by our
            // assignment is not a lost job end, and "THROWN AWAY" read as one.
            string idleName = endedJob?.def?.defName;
            bool idleEnded = endedJob == null
                || idleName == "Wait" || idleName == "Wait_Wander" || idleName == "GotoWander"
                || idleName == "Wait_MaintainPosture" || idleName == "Wait_SafeTemperature";
            string endText = idleEnded
                ? $"the pawn's own idle job ({(endedJob == null ? "none" : DescribeJob(endedJob))}) ended {condition} because our assignment replaced it"
                : $"job end {condition} on {DescribeJob(endedJob)} was THROWN AWAY";
            Logger.Message($"{pawn.LabelShort}: {endText}"
                + " - we were handing this pawn a job at the time"
                + $"; {pawn.LabelShort} is still registered on the {order.WorkGiverDef.defName} order"
                + (order.WorkstationTarget != null ? $" at {order.WorkstationTarget.LabelShort}" : "")
                + alsoLost);

            info.suppressed = 0;
            info.nextLogTick = now + DiscardedEndQuietTicks;
            discardedEnds[pawn] = info;
        }

        // The scanner equivalent of TryWorkstationRetry, and polled for the
        // same reason: there is no event to hang it on.
        // JobDriver_OperateScanner's work toil is ToilCompleteMode.Never, so
        // a scanner job does not end when the scan finds something - it does
        // not end at all - and the completion condition has to be watched
        // for rather than waited on. ScannerCompat carries the detail.
        //
        // Three endings, in the order worth checking:
        //   a find     - the ending the order was given for
        //   unusable   - power cut, roofed over, forbidden mid-scan
        //   pawn gone  - only dead/downed/drafted/mental ends the order; any other
        //                departure keeps it and marks a return (section 46)
        private void TryScannerWatchdog(Pawn pawn)
        {
            if (!activeSweeps.TryGetValue(pawn, out SweepOrder order)
                || !ScannerCompat.IsScannerWork(order.WorkGiverDef))
            {
                return;
            }

            // paused pawns are off eating or sleeping and are not expected
            // to be at the station - Notify_JobEnded owns the resume, same
            // as every other order type
            if (pausedForNeed.ContainsKey(pawn))
            {
                return;
            }

            CompScanner comp = ScannerCompat.ScannerOn(order.WorkstationTarget);
            if (comp == null || order.WorkstationTarget.Destroyed)
            {
                RemoveSweep(pawn, order.WorkstationTarget.Destroyed
                    ? "the scanner was destroyed"
                    : "the scanner is no longer a scanner");
                return;
            }

            if (ScannerCompat.FoundSomething(comp, ref order.MaxScanDays))
            {
                EndSweepAndJob(pawn, $"{order.WorkstationTarget.LabelShort} found something");
                return;
            }

            if (!ScannerCompat.CanUseNow(comp))
            {
                // Q40 review: a power loss pauses the order, also for a pawn away
                // from the scanner with a return mark.
                CompPowerTrader lostPower = order.WorkstationTarget.TryGetComp<CompPowerTrader>();
                if (lostPower != null && !lostPower.PowerOn)
                {
                    returnAfterAuto.Remove(pawn);
                    scannerReturn.Remove(pawn);
                    scannerReturnWatch.Remove(pawn);
                    if (!pausedForNeed.ContainsKey(pawn))
                    {
                        PauseForPower(pawn, order);
                    }
                    return;
                }

                // the job carries CanUseNow as its own fail condition, so it
                // is already dying - just stop owning the pawn
                RemoveSweep(pawn, $"{order.WorkstationTarget.LabelShort} can't be used now");
                return;
            }

            // Still on it? The 1500-tick expiry override swaps the job
            // object for an identical one without moving the pawn an inch,
            // and that is what Notify_JobEnded deliberately declines to
            // judge. This is the check it defers to.
            Job current = pawn.jobs?.curJob;
            if (current != null
                && current.def == JobDefOf.OperateScanner
                && current.targetA.Thing == order.WorkstationTarget)
            {
                TrySelfPreservationInterrupt(pawn, order);
                return;
            }

            // Section 46 (2026-11-11, Q37). The pawn is not on the scanner.
            // Vanilla's 1500-tick expiry re-runs the think tree (verified in
            // Pawn_JobTracker.JobTrackerTick: checkOverrideOnExpire ->
            // CheckForJobOverride), which may hand the pawn a meal, a bed,
            // recreation or ordinary work in place of the scan. None of that
            // is the order finishing, so the order is kept and the pawn is
            // sent back by TryReturnAfterAutoResponse.
            if (pawn.Dead || pawn.Downed || pawn.InMentalState || pawn.Drafted || !pawn.Spawned)
            {
                ClearSweeps(pawn, "the pawn can no longer work (dead, downed, drafted, in a mental state or off the map)");
                return;
            }

            // A shift-queued scanner job still waiting behind the pawn's
            // current job is the order working as designed, not a departure.
            JobQueue queue = pawn.jobs?.jobQueue;
            if (queue != null)
            {
                for (int i = 0; i < queue.Count; i++)
                {
                    Job queued = queue[i]?.job;
                    if (queued != null && queued.def == JobDefOf.OperateScanner && queued.targetA.Thing == order.WorkstationTarget)
                    {
                        return;
                    }
                }
            }

            // A job the player forced is a takeover: TryReportForeignJob
            // (next in the same pass) ends the order for it.
            if (current != null && current.playerForced)
            {
                return;
            }

            if (returnAfterAuto.ContainsKey(pawn))
            {
                return;
            }

            string left = current == null
                ? $"the {order.WorkstationTarget.LabelShort} scan job ending with the pawn on no job"
                : $"leaving {order.WorkstationTarget.LabelShort} for {DescribeJob(current)} from {DescribeJobSource(current)}";
            // Ordinary work is never interrupted: the pawn is sent back only
            // once that job has ended (TryReturnAfterAutoResponse compares
            // against the job recorded here). A need, emergency or
            // self-preservation job is waited out the same way.
            scannerReturn.Add(pawn);
            if (current != null)
            {
                scannerReturnWatch[pawn] = new KeyValuePair<Job, int>(current, current.loadID);
            }
            bool onNeed = current != null && (IsNeedOrEmergencyJob(current) || IsSelfPreservationJob(current) || AutomaticResponseName(current) != null);
            SetReturnMark(pawn, left, onNeed ? "the pawn is on a need, emergency or self-preservation job" : "the pawn is on ordinary work; sent back when that job ends");
        }

        // Section 46 review. The scan job has no expiry, so vanilla never
        // re-thinks a scanning pawn, and the two self-preservation givers
        // that sit in the main think tree would never get a turn: a serious
        // temperature injury (JobGiver_SeekSafeTemperature) and an injured
        // pawn needing a bed (JobGiver_PatientGoToBed). Every ScanSelfCheckTicks
        // the temperature conditions are checked here, using the same public
        // helpers; when met the scan job is ended and vanilla's think tree
        // starts the job. Medical rest is deliberately NOT mirrored: colonists
        // reach a bed through work-tab work givers, which forced work beats,
        // and JobGiver_PatientGoToBed is for prisoners, guests and the downed.
        // Hunger, tiredness and the timetable are not checked either (the
        // need thresholds own them). The return mark brings the pawn back.
        // Guard: if the job vanilla started is not a safe-temperature job, no
        // further interrupt for that pawn until the reason clears.
        private const int ScanSelfCheckTicks = 250;
        private const int ScanSelfLogQuietTicks = 2500;
        private readonly HashSet<Pawn> scanSelfBlocked = new HashSet<Pawn>();
        private readonly Dictionary<Pawn, int> scanSelfSkipped = new Dictionary<Pawn, int>();
        private readonly Dictionary<Pawn, int> scanSelfCheckAt = new Dictionary<Pawn, int>();
        private readonly Dictionary<Pawn, int> scanSelfLogAt = new Dictionary<Pawn, int>();

        private string SelfPreservationReason(Pawn pawn)
        {
            if (pawn.health?.hediffSet != null && pawn.health.hediffSet.HasTemperatureInjury(TemperatureInjuryStage.Serious))
            {
                FloatRange comfortable = pawn.ComfortableTemperatureRange();
                if (comfortable.Includes(pawn.AmbientTemperature))
                {
                    return "a serious temperature injury (vanilla would have it wait in safe temperature)";
                }

                Region region = JobGiver_SeekSafeTemperature.ClosestRegionWithinTemperatureRange(pawn.Position, pawn.MapHeld, pawn,
                    comfortable, TraverseParms.For(pawn), RegionType.Set_Passable, -1f);
                if (region != null)
                {
                    return "a serious temperature injury and a safe region to go to";
                }
            }

            return null;
        }

        private void TrySelfPreservationInterrupt(Pawn pawn, SweepOrder order)
        {
            int now = Find.TickManager.TicksGame;
            if (scanSelfCheckAt.TryGetValue(pawn, out int dueAt) && now < dueAt)
            {
                return;
            }
            scanSelfCheckAt[pawn] = now + ScanSelfCheckTicks;

            string why = SelfPreservationReason(pawn);
            if (why == null)
            {
                scanSelfBlocked.Remove(pawn);
                return;
            }

            if (scanSelfBlocked.Contains(pawn))
            {
                scanSelfSkipped.TryGetValue(pawn, out int skippedSoFar);
                scanSelfSkipped[pawn] = skippedSoFar + 1;
                return;
            }

            scanSelfSkipped.TryGetValue(pawn, out int skipped);
            if (!scanSelfLogAt.TryGetValue(pawn, out int logDue) || now >= logDue)
            {
                scanSelfLogAt[pawn] = now + ScanSelfLogQuietTicks;
                Logger.Message($"{pawn.LabelShort}: leaving the {order.WorkstationTarget.LabelShort} scan for self-preservation - {why}; the order is kept and the pawn returns afterwards"
                    + (skipped > 0 ? $" ({skipped} interrupt{(skipped == 1 ? "" : "s")} skipped since the last such line)" : ""));
                scanSelfSkipped[pawn] = 0;
            }

            // Ending the job lets vanilla's think tree pick the next one at
            // once. Same self-caused-job-end suppression as EndSweepAndJob.
            BeginAssigningJob(pawn);
            try
            {
                pawn.jobs.EndCurrentJob(JobCondition.InterruptForced);
            }
            finally
            {
                EndAssigningJob(pawn);
            }

            Job started = pawn.jobs?.curJob;
            string startedName = started?.def?.defName;
            if (startedName != "GotoSafeTemperature" && startedName != "Wait_SafeTemperature")
            {
                scanSelfBlocked.Add(pawn);
                Logger.Message($"{pawn.LabelShort}: vanilla started {DescribeJob(started)} instead of a safe-temperature job; no further scan interrupts for this pawn until the temperature reason clears");
            }
        }

        // Drop the order AND stop the pawn. RemoveSweep on its own only
        // forgets the order - it never touches the job - which is right
        // everywhere else, because everywhere else the job has already
        // ended. A scanner job never ends on its own, so a completed scanner
        // order that only called RemoveSweep would leave the pawn scanning a
        // finished order forever.
        //
        // Order matters since 2026-09-13: the next queued order is started
        // only AFTER the scanner job is ended. Starting it first, as a plain
        // RemoveSweep now would, hands the pawn the new order's first job and
        // then ends that job instead of the scan. Architecture section 12.
        private void EndSweepAndJob(Pawn pawn, string reason)
        {
            Thing station = activeSweeps.TryGetValue(pawn, out SweepOrder endingOrder) ? endingOrder.WorkstationTarget : null;
            EndOrder(pawn, reason);

            // Section 46: end the pawn's job only when it is the scan job. A
            // pawn away on a meal, a bed or other work when the find lands
            // keeps that job; only the order ends.
            Job nowJob = pawn.jobs?.curJob;
            if (nowJob != null && nowJob.def == JobDefOf.OperateScanner && (station == null || nowJob.targetA.Thing == station))
            {
                // same self-caused-job-end suppression as GiveJob and
                // PauseForNeed; without it JobTrackerPatch's postfix re-enters
                // on our own EndCurrentJob call
                BeginAssigningJob(pawn);
                try
                {
                    pawn.jobs.EndCurrentJob(JobCondition.Succeeded);
                }
                finally
                {
                    EndAssigningJob(pawn);
                }
            }

            StartNextQueued(pawn);
        }

        // The one piece of chaining that is not event-driven, and it has to
        // be: a workstation order waiting out a bill's ingredient cooldown
        // has no job of its own to end, so there is no event to hang it on.
        private void TryWorkstationRetry(Pawn pawn)
        {
            if (!workstationRetryAt.TryGetValue(pawn, out int dueAt))
            {
                return;
            }

            // a need outranks a retry, and the resume path in
            // Notify_JobEnded calls AssignNextTask itself, which re-arms the
            // retry if the station still has nothing. Holding both at once
            // deadlocks the pawn: Notify_JobEnded returns early while a retry
            // is pending, so the pause would never be cleared. Checked ahead
            // of the clock so the window is one tick pass, not ten seconds.
            if (pausedForNeed.ContainsKey(pawn))
            {
                workstationRetryAt.Remove(pawn);
                return;
            }

            if (Find.TickManager.TicksGame < dueAt || !activeSweeps.TryGetValue(pawn, out SweepOrder order))
            {
                return;
            }

            if (HoldRetryForVanillaRest(pawn, order) || PlayerJobWaiting(pawn))
            {
                return;
            }

            workstationRetryAt.Remove(pawn);
            Logger.Message($"{pawn.LabelShort}: asking {order.WorkstationTarget?.LabelShort} for work again ({order.WorkGiverDef.defName})");
            AssignNextTask(pawn, order);
        }

        // Q169, 2026-12-08: a retry that falls due while vanilla has the pawn
        // lying down waits (its clock is kept and re-checked every pass) until
        // the pawn is up, rather than pulling it out of bed. One line per
        // LayDown job.
        private readonly Dictionary<Pawn, int> retryRestLoggedJob = new Dictionary<Pawn, int>();

        private bool HoldRetryForVanillaRest(Pawn pawn, SweepOrder order)
        {
            Job cur = pawn.jobs?.curJob;
            if (!IsVanillaLayDown(cur))
            {
                return false;
            }

            if (!retryRestLoggedJob.TryGetValue(pawn, out int loggedId) || loggedId != cur.loadID)
            {
                retryRestLoggedJob[pawn] = cur.loadID;
                Logger.Message($"{pawn.LabelShort}: the {order.WorkGiverDef.defName} order's retry is due but the pawn is lying down ({DescribeJob(cur)} from {DescribeJobSource(cur)}); the order is kept and the retry runs once the pawn is up");
            }
            return true;
        }

        // The area-order twin of TryWorkstationRetry. Polled for the same
        // reason - the thing being waited on (a teammate freeing a storage
        // cell) fires no event we can hang off.
        private void TryAreaRetry(Pawn pawn)
        {
            if (!areaRetryAt.TryGetValue(pawn, out int dueAt))
            {
                return;
            }

            // a need outranks a retry, exactly as it does for a workstation:
            // holding both at once deadlocks the pawn, because
            // Notify_JobEnded returns early while a retry is pending and the
            // pause would never clear
            if (pausedForNeed.ContainsKey(pawn))
            {
                areaRetryAt.Remove(pawn);
                return;
            }

            if (Find.TickManager.TicksGame < dueAt || !activeSweeps.TryGetValue(pawn, out SweepOrder order))
            {
                return;
            }

            if (HoldRetryForVanillaRest(pawn, order) || PlayerJobWaiting(pawn))
            {
                return;
            }

            areaRetryAt.Remove(pawn);

            // The resume is named on whichever assignment line comes out of
            // this call, rather than getting a line of its own: an area wait
            // resumes up to MaxAreaRetries times per pawn per order, and a
            // line each is exactly the volume the wait line itself was cut
            // down from on 2026-09-13. Architecture section 15.
            AssignNextTask(pawn, order, "an area wait");
        }

        // Fallback resume for a pawn Notify_JobEnded's queue gate left
        // alone. Added 2026-09-28, section 22 ("bUILD IT"). That gate now
        // advances a non-sweep Succeeded job's ending immediately whenever
        // the pawn's own job queue is already empty - so most of the time
        // (a firefight, a social fight, any other job with nothing queued
        // behind it) the sweep is taken back the moment it ends, same as
        // before this fix existed. This only has work to do for the case
        // the gate leaves alone: a non-Succeeded ending, or one with the
        // queue still non-empty at the time - the sweep is not resumed
        // there and then, and needs this poll to notice once the pawn
        // finally goes idle with nothing left queued. Polled here for the
        // same reason TryWorkstationRetry and TryAreaRetry are: there is no
        // job-end event to hang a resume on for a pawn that is simply idle.
        //
        // Deliberately narrow. Idle means no job at all, or one of the same
        // IdleJobDefs TryForceRestIfStuck/TryForceEatIfStuck already treat
        // as idle, and never player-forced - a job the player gave by hand
        // is never overridden here, matching section 16. Only acts once the
        // pawn's own job QUEUE is empty too: a non-empty queue is already
        // being served by ThinkNode_QueuedJob ahead of any ordinary work
        // (the same fact section 22's Drop Everything fix relies on), so
        // touching the pawn before it drains would race that queue instead
        // of waiting for it. Left alone by design: a paused pawn
        // (TryResumeFromNeed owns it), a pawn already waiting out a
        // workstation or area retry (each re-arms itself on its own clock
        // if still inert), and scanner orders (the long-running scan job IS
        // the sweep; a departure from it is TryScannerWatchdog's to catch,
        // same exclusion TryReportForeignJob already makes).
        //
        // No extra throttle needed: AssignNextTask's own outcome - a job
        // issued, a retry armed, or the order ended - changes the pawn's
        // state on every call, so the next 60-tick poll either sees a pawn
        // that is no longer idle or is caught by one of the exclusions
        // above instead of repeating.
        private void TryResumeIdle(Pawn pawn, SweepOrder order)
        {
            if (pausedForNeed.ContainsKey(pawn) || workstationRetryAt.ContainsKey(pawn) || areaRetryAt.ContainsKey(pawn)
                || ScannerCompat.IsScannerWork(order.WorkGiverDef))
            {
                return;
            }

            Job curJob = pawn.jobs?.curJob;
            bool idle = curJob == null || (IdleJobDefs.Contains(curJob.def) && !curJob.playerForced);
            if (!idle || (pawn.jobs?.jobQueue != null && pawn.jobs.jobQueue.Count > 0))
            {
                return;
            }

            AssignNextTask(pawn, order, "its own job ending");
        }

        // ---- section 44: return to the order after an automatic fight or flee ----
        // Added 2026-11-10 ("26.1 yes 26.2 yes"). Which pawns have had an
        // automatic fight/flee job end without the order being resumed, and
        // what that job was. Cleared when the pawn is back on the order or
        // the order ends.
        private readonly Dictionary<Pawn, string> returnAfterAuto = new Dictionary<Pawn, string>();
        private readonly Dictionary<Pawn, int> returnLogAt = new Dictionary<Pawn, int>();
        private readonly Dictionary<Pawn, int> returnSuppressed = new Dictionary<Pawn, int>();
        private const int ReturnLogQuietTicks = 600;
        private readonly Dictionary<Pawn, int> returnMarkLogAt = new Dictionary<Pawn, int>();
        private readonly HashSet<Pawn> lordWaitLogged = new HashSet<Pawn>();
        // Pawns whose current mark had its "return pending" line written; the
        // matching drop line is then always written, so no pending is left unended.
        private readonly HashSet<Pawn> returnSetLogged = new HashSet<Pawn>();
        // Drops that have their own per-pawn throttle, with a count of the ones folded.
        private readonly Dictionary<Pawn, int> returnDropLogAt = new Dictionary<Pawn, int>();
        private readonly Dictionary<Pawn, int> returnDropSuppressed = new Dictionary<Pawn, int>();

        // Sets the return mark and logs it, throttled per pawn.
        private void SetReturnMark(Pawn pawn, string trigger, string reason)
        {
            bool isNew = !returnAfterAuto.ContainsKey(pawn);
            returnAfterAuto[pawn] = trigger;
            if (isNew)
            {
                lordWaitLogged.Remove(pawn);
            }
            int tick = Find.TickManager.TicksGame;
            if (returnMarkLogAt.TryGetValue(pawn, out int next) && tick < next)
            {
                return;
            }
            returnMarkLogAt[pawn] = tick + ReturnQuietFor(pawn);
            returnSetLogged.Add(pawn);
            Logger.Message($"{pawn.LabelShort}: ORDER {OrderIdFor(pawn)} return pending: after {trigger}, waiting because {reason}");
        }

        // Drops the return mark without a return and logs why. Always written
        // when the mark's pending line was written; otherwise throttled per
        // pawn on its own timer, with the folded drops counted.
        private void DropReturnMark(Pawn pawn, SweepOrder order, string trigger, string reason)
        {
            returnAfterAuto.Remove(pawn);
            lordWaitLogged.Remove(pawn);
            bool setWasLogged = returnSetLogged.Remove(pawn);
            int tick = Find.TickManager.TicksGame;
            returnDropSuppressed.TryGetValue(pawn, out int suppressed);
            if (!setWasLogged && returnDropLogAt.TryGetValue(pawn, out int next) && tick < next)
            {
                returnDropSuppressed[pawn] = suppressed + 1;
                scannerReturn.Remove(pawn);
                scannerReturnWatch.Remove(pawn);
                return;
            }
            returnDropLogAt[pawn] = tick + ReturnQuietFor(pawn);
            scannerReturn.Remove(pawn);
            scannerReturnWatch.Remove(pawn);
            returnDropSuppressed[pawn] = 0;
            string folded = suppressed == 0 ? "" : $" ({suppressed} more drop{(suppressed == 1 ? "" : "s")} since the last such line)";
            Logger.Message($"{pawn.LabelShort}: ORDER {OrderIdFor(pawn)} return dropped (after {trigger}): {reason}{folded}");
        }

        // Think-tree givers whose jobs are the pawn reacting on its own.
        // All verified present in lib\Assembly-CSharp.dll (RimWorld namespace).
        private static readonly HashSet<string> AutomaticResponseGivers = new HashSet<string>
        {
            "JobGiver_ReactToCloseMeleeThreat",
            "JobGiver_FleeDanger",
            "JobGiver_FleePotentialExplosion",
            "JobGiver_ConfigurableHostilityResponse",
            "JobGiver_ExtinguishSelf",
            "JobGiver_FleeFire",
            "JobGiver_FleeAllPawns",
            "JobGiver_FleeImmediateThreat",
            "JobGiver_FleeForDistance",
            "JobGiver_AnimalFlee"
        };

        private static readonly HashSet<JobDef> AutomaticResponseDefs = new HashSet<JobDef>
        {
            JobDefOf.Flee,
            JobDefOf.FleeAndCower,
            JobDefOf.FleeAndCowerShort,
            JobDefOf.ExtinguishSelf,
            JobDefOf.AttackMelee,
            JobDefOf.AttackStatic,
            JobDefOf.Wait_Combat
        };

        // Null unless the job is an automatic fight/flee response: never a
        // player-forced job, and either issued by one of the givers above or
        // one of the fight/flee defs. Called from the EndCurrentJob prefix,
        // before the job is pooled and cleared.
        public static string AutomaticResponseName(Job job)
        {
            if (job == null || job.def == null || job.playerForced)
            {
                return null;
            }

            string giver = job.jobGiver?.GetType().Name;
            if (giver != null && AutomaticResponseGivers.Contains(giver))
            {
                return $"{job.def.defName} from {giver}";
            }

            return AutomaticResponseDefs.Contains(job.def) ? job.def.defName : null;
        }

        // Section 46: pawns whose return mark came from leaving a scan, with
        // the job they left for. Scanner marks wait for that job to end (never
        // pull mid-job) and log on a longer throttle, so a repeating cycle
        // folds into one line.
        private readonly HashSet<Pawn> scannerReturn = new HashSet<Pawn>();
        private readonly Dictionary<Pawn, KeyValuePair<Job, int>> scannerReturnWatch = new Dictionary<Pawn, KeyValuePair<Job, int>>();
        private const int ScannerReturnLogQuietTicks = 6000;

        private int ReturnQuietFor(Pawn pawn)
        {
            return scannerReturn.Contains(pawn) ? ScannerReturnLogQuietTicks : ReturnLogQuietTicks;
        }

        // Jobs a pawn runs to look after itself; never cut short to go back to an order.
        private static readonly HashSet<string> SelfPreservationDefNames = new HashSet<string>
        {
            "GotoSafeTemperature",
            "Wait_SafeTemperature",
            "Lovin",
            "Wear",
            "RemoveApparel"
        };

        // 2026-11-15: the jobs a need pause must not end - vanilla need jobs,
        // emergency work (fire, doctoring, rescue, combat, fleeing), automatic
        // responses and self-preservation. Same test the return-to-order
        // check uses.
        public static bool IsProtectedFromNeedInterrupt(Job cur)
        {
            // 2026-11-17 (section 54): a pawn taking a drug is never cut off.
            return cur != null && (AutomaticResponseName(cur) != null || SafetyNet.IsEmergencyJob(cur) || IsNeedOrEmergencyJob(cur) || IsSelfPreservationJob(cur) || NeedMonitor.IsDrugIngest(cur));
        }

        // Q91.1, 2026-11-25 (section 60 b): same test, but emergency work (a
        // doctoring, firefighting, rescue or other emergency work giver job) is
        // not protected once Food, Rest or Recreation is NeedMonitor.
        // EmergencyCapPoints under its threshold. Combat, fleeing, need jobs,
        // self-preservation and a meal being carried to someone stay protected.
        public static bool IsProtectedFromNeedInterrupt(Job cur, Pawn pawn)
        {
            if (!IsProtectedFromNeedInterrupt(cur))
            {
                return false;
            }

            if (pawn == null || cur.def == null || AutomaticResponseName(cur) != null || IsSelfPreservationJob(cur)
                || NeedMonitor.IsDrugIngest(cur) || cur.def == JobDefOf.Ingest || cur.def == JobDefOf.LayDown
                || cur.def.joyKind != null || cur.def == JobDefOf.FeedPatient || cur.def == JobDefOf.DeliverFood)
            {
                return true;
            }

            WorkTypeDef workType = cur.workGiverDef?.workType;
            // The four defs cover the same work issued without a work giver
            // (think tree or another mod), which has no workGiverDef.
            bool emergencyWork = (cur.workGiverDef != null && cur.workGiverDef.emergency)
                || workType == WorkTypeDefOf.Doctor || workType == WorkTypeDefOf.Firefighter
                || cur.def == JobDefOf.BeatFire || cur.def == JobDefOf.ExtinguishFiresNearby
                || cur.def == JobDefOf.Rescue || cur.def == JobDefOf.TendPatient;
            return !(emergencyWork && NeedMonitor.EmergencyCapNeed(pawn) != null);
        }

        private static bool IsSelfPreservationJob(Job job)
        {
            return job?.def != null && SelfPreservationDefNames.Contains(job.def.defName);
        }

        // Sends a pawn that left its order back to it. Automatic fight/flee
        // (sections 44, 26.1/26.2) and, since section 46, a pawn that left a
        // scan. Waits while the pawn is fighting, fleeing, on emergency, need or
        // self-preservation work, while its job queue holds anything (never
        // wiped); a scanner mark also waits until the job the pawn left for has
        // ended. Stands down for a need pause, a retry wait or a player-forced job.
        private void TryReturnAfterAutoResponse(Pawn pawn, SweepOrder order)
        {
            if (!returnAfterAuto.TryGetValue(pawn, out string trigger))
            {
                return;
            }

            bool notActive = !activeSweeps.TryGetValue(pawn, out SweepOrder now) || now != order;
            if (notActive || pausedForNeed.ContainsKey(pawn) || workstationRetryAt.ContainsKey(pawn) || areaRetryAt.ContainsKey(pawn))
            {
                string why = notActive ? "the pawn is no longer on this order"
                    : pausedForNeed.ContainsKey(pawn) ? "a need pause is active"
                    : "a workstation/area retry is waiting";
                DropReturnMark(pawn, order, trigger, why);
                return;
            }

            // Section 39 owns the ending: the order is to end when its job
            // ends, so it must not be resumed here. Mark dropped.
            if (endOrderAfterJob.ContainsKey(pawn))
            {
                DropReturnMark(pawn, order, trigger, "the order is ending after its job");
                return;
            }

            // Order jobs are playerForced, so that test alone decides the drop; a
            // ReferenceEquals check against ourJob could match a pooled Job
            // object vanilla has reused. It only picks the wording of the line.
            Job cur = pawn.jobs?.curJob;
            if (cur != null && cur.playerForced)
            {
                bool backOnOrder = ourJob.TryGetValue(pawn, out Job ours) && ReferenceEquals(cur, ours);
                DropReturnMark(pawn, order, trigger, backOnOrder ? $"already back on the order ({DescribeJob(cur)})" : $"player-forced job {DescribeJob(cur)}");
                return;
            }

            if (cur != null && (AutomaticResponseName(cur) != null || SafetyNet.IsEmergencyJob(cur) || IsNeedOrEmergencyJob(cur) || IsSelfPreservationJob(cur)))
            {
                return;
            }

            // Section 46: a scan left for ordinary work waits until that job
            // has ended (a different job object, or a pooled one with a new loadID).
            if (cur != null && scannerReturnWatch.TryGetValue(pawn, out KeyValuePair<Job, int> watched)
                && ReferenceEquals(cur, watched.Key) && cur.loadID == watched.Value)
            {
                return;
            }

            // Rituals, gatherings, caravan forming: leave the pawn alone.
            Lord lord = pawn.GetLord();
            if (lord != null)
            {
                if (lordWaitLogged.Add(pawn))
                {
                    Logger.Message($"{pawn.LabelShort}: ORDER {OrderIdFor(pawn)} return pending after {trigger}, waiting for the lord ({lord.CurLordToil?.GetType().Name ?? "no toil"} / {lord.LordJob?.GetType().Name ?? "no lord job"}) to finish");
                }
                return;
            }

            // Attacker still adjacent and still a threat: the fight is not over.
            if (pawn.mindState != null && pawn.mindState.meleeThreat != null && pawn.mindState.MeleeThreatStillThreat)
            {
                return;
            }

            if (pawn.jobs?.jobQueue != null && pawn.jobs.jobQueue.Count > 0)
            {
                return;
            }

            returnAfterAuto.Remove(pawn);
            lordWaitLogged.Remove(pawn);
            // A logged "return pending" must always get its matching return line.
            bool setWasLogged = returnSetLogged.Remove(pawn);

            int tick = Find.TickManager.TicksGame;
            returnSuppressed.TryGetValue(pawn, out int suppressed);
            if (!setWasLogged && returnLogAt.TryGetValue(pawn, out int nextLog) && tick < nextLog)
            {
                returnSuppressed[pawn] = suppressed + 1;
            }
            else
            {
                string from = cur == null ? "no job" : $"{DescribeJob(cur)} from {DescribeJobSource(cur)}";
                string folded = suppressed == 0 ? "" : $" ({suppressed} more return{(suppressed == 1 ? "" : "s")} since the last such line)";
                Logger.Message($"{pawn.LabelShort}: ORDER {OrderIdFor(pawn)} returning to the {order.WorkGiverDef.defName} order after {trigger} ended; pulled from {from}{folded}");
                returnLogAt[pawn] = tick + ReturnQuietFor(pawn);
                returnSuppressed[pawn] = 0;
            }

            scannerReturn.Remove(pawn);
            scannerReturnWatch.Remove(pawn);
            AssignNextTask(pawn, order, $"{trigger} ending");
        }

        public bool TryGetActiveSweep(Pawn pawn, out SweepOrder order)
        {
            return activeSweeps.TryGetValue(pawn, out order);
        }

        // copy, not the live key collection - NeedMonitor calls RemoveSweep
        // while walking this and was throwing "collection was modified"
        public IEnumerable<Pawn> GetSweptPawns()
        {
            return new List<Pawn>(activeSweeps.Keys);
        }

        // EVERY ending goes through here and EVERY ending says why.
        //
        // Seven of the seventeen call sites used to pass through silently -
        // and they were, precisely, the unexpected ones. The expected
        // endings ("no bills left", "pool still inert", "nothing left within
        // radius") all logged; a pawn yanked out by an InterruptForced, or
        // failing CanSweep on the next assignment, left no trace at all.
        // That is backwards, and it cost a session on 2026-09-05: three
        // butchers stopped with animals still queued and the log had nothing
        // to say about any of them.
        //
        // The reason is mandatory rather than optional so the compiler finds
        // a missed site instead of a player finding it. One line per sweep
        // ENDING - not per target, per def or per click - so this does not
        // reopen the message-cap problem that has cost five sessions.
        //
        // Since 2026-09-13 this is the ending that MOVES ON: the order is
        // finished for this pawn, so its next queued order starts. The
        // ending that drops the whole queue is ClearSweeps. Architecture
        // section 12 lists which call site is which.
        // Section 32 state that lives alongside consecutiveFailures: forget
        // the last pending-cargo reading for this pawn.
        // (uncountedLogAt is keyed by order and is dropped in EndOrder.)
        private void ClearUncountedState(Pawn pawn)
        {
            lastPendingSeen.Remove(pawn);
        }

        // Review 2026-11-07 (section 39): ending an order from inside the
        // running StuffAndHaul job starts the next queued order on the spot,
        // which ends that very job before its carried stacks reach storage.
        // The toil records the ending here instead, jumps to its deliver
        // toil, and Notify_JobEnded performs RemoveSweep once THIS job has
        // ended - the reason is logged once, by EndOrder, as usual.
        private readonly Dictionary<Pawn, KeyValuePair<Job, string>> endOrderAfterJob = new Dictionary<Pawn, KeyValuePair<Job, string>>();

        public void EndOrderWhenJobEnds(Pawn pawn, Job runningJob, string reason)
        {
            if (!activeSweeps.ContainsKey(pawn))
            {
                return;
            }
            // Only the job we handed out: a StuffAndHaul job vanilla gave a
            // paused or retrying sweep pawn must not end the order.
            if (!ourJob.TryGetValue(pawn, out Job mineNow) || !ReferenceEquals(mineNow, runningJob))
            {
                Logger.Message($"{pawn.LabelShort}: not ending the order after a faulted trip - the job is not the one we handed out ({reason})");
                return;
            }
            endOrderAfterJob[pawn] = new KeyValuePair<Job, string>(runningJob, reason);
        }

        // Q180.1-A, 2026-12-12 (dnbl-architecture.md section 61). One line per
        // failed job on a sweep order, tied to the ORDER id: the end
        // condition and what the code can see of the target at that moment.
        // Bounded by the order itself - eight failures in a row end it, and
        // a success resets the count - so this is per event, not per target
        // evaluated. The job is already pooled here, so its def is the one read
        // in JobTrackerPatch's Prefix and the target is lastAssignedTarget.
        private void LogJobFailure(Pawn pawn, SweepOrder order, JobCondition condition, JobDef endedDef, string endDetail = null)
        {
            try
            {
                string id = OrderIdFor(pawn);
                if (!lastAssignedTarget.TryGetValue(pawn, out LocalTargetInfo target))
                {
                    Logger.Order($"ORDER {id} job failed ({condition}): {pawn.LabelShort} {endedDef?.defName} on {order.WorkGiverDef.defName} - no pooled target was recorded for it" + (endDetail != null ? "; " + endDetail : ""));
                    return;
                }

                consecutiveFailures.TryGetValue(pawn, out int soFar);
                Logger.Order($"ORDER {id} job failed ({condition}): {pawn.LabelShort} {endedDef?.defName} on {order.WorkGiverDef.defName}, target {target} - {DescribeTargetState(pawn, target)}; failure {soFar + 1} of {MaxConsecutiveFailures} in a row" + (endDetail != null ? "; " + endDetail : ""));
            }
            catch (Exception ex)
            {
                Logger.Warning($"Job failure log failed for {Logger.Who(pawn)}: {ex.Message}");
            }
        }

        // What the code can see of a target right now: gone, forbidden,
        // reserved by whom, reachable, and for a blueprint or frame what it
        // still needs. Read-only.
        private static string DescribeTargetState(Pawn pawn, LocalTargetInfo target)
        {
            Map map = pawn.Map;
            var parts = new List<string>();
            Thing thing = target.HasThing ? target.Thing : null;

            if (target.HasThing)
            {
                if (thing == null || thing.Destroyed)
                {
                    parts.Add("target destroyed or replaced");
                    if (thing != null && map != null && thing.Position.InBounds(map))
                    {
                        var here = new List<string>();
                        foreach (Thing t in map.thingGrid.ThingsListAt(thing.Position))
                        {
                            if (t is IConstructible)
                            {
                                here.Add(t.GetType().Name + " " + t.def.defName);
                            }
                        }
                        if (here.Count > 0)
                        {
                            parts.Add("now at its cell: " + string.Join(", ", here.ToArray()));
                        }
                    }
                    return string.Join("; ", parts.ToArray());
                }

                parts.Add(thing.Spawned ? "spawned" : "not spawned");
                parts.Add(thing.GetType().Name + " " + thing.def.defName);
            }
            else if (!target.IsValid)
            {
                return "no valid target";
            }
            else
            {
                parts.Add("cell target");
            }

            if (map == null || !pawn.Spawned)
            {
                parts.Add("pawn is not spawned on a map");
                return string.Join("; ", parts.ToArray());
            }

            // reservation and reach are asked on the pawn's map only
            if (thing != null && (!thing.Spawned || thing.Map != map))
            {
                parts.Add("not on the pawn's map");
                return string.Join("; ", parts.ToArray());
            }

            if (thing == null && !target.Cell.InBounds(map))
            {
                parts.Add("cell out of bounds");
                return string.Join("; ", parts.ToArray());
            }

            if (thing != null)
            {
                parts.Add(thing.IsForbidden(pawn) ? "forbidden to this pawn" : "not forbidden");
            }

            Pawn reserver = map.reservationManager.FirstRespectedReserver(target, pawn);
            parts.Add(reserver != null ? "reserved by " + reserver.LabelShort : "reserved by nobody else");
            parts.Add(map.reservationManager.CanReserve(pawn, target) ? "can reserve" : "cannot reserve");
            parts.Add(pawn.CanReach(target, PathEndMode.Touch, Danger.Deadly) ? "reachable" : "unreachable");

            if (thing is Frame frame)
            {
                parts.Add($"frame work left {frame.WorkLeft:0}");
            }
            else if (thing is Blueprint)
            {
                parts.Add("blueprint, not yet delivered to");
            }

            // IConstructible.TotalMaterialCost / ThingCountNeeded (verified by
            // reflection 2026-12-12): what the frame or blueprint still needs
            // delivered. Read-only.
            if (thing is IConstructible constructible)
            {
                var needs = new List<string>();
                List<ThingDefCountClass> cost = constructible.TotalMaterialCost();
                if (cost != null)
                {
                    foreach (ThingDefCountClass entry in cost)
                    {
                        if (entry?.thingDef == null) continue;
                        int need = constructible.ThingCountNeeded(entry.thingDef);
                        if (need > 0)
                        {
                            needs.Add($"{entry.thingDef.defName} {need}/{entry.count}");
                        }
                    }
                }
                parts.Add(needs.Count > 0 ? "materials still needed: " + string.Join(", ", needs.ToArray()) : "no materials still needed");
            }

            return string.Join("; ", parts.ToArray());
        }

        // Q180.1-A: the pawn's next job after an order ends, written once.
        // EndOrder cannot know it - the next job usually starts after the
        // order is gone - so the ending is remembered here and the first
        // tick that sees a different job writes the line.
        private struct AfterOrderWatch
        {
            public string OrderId;
            public int EndedTick;
            public int EndedJobLoadId;
            public string Reason;
        }

        private readonly Dictionary<Pawn, AfterOrderWatch> afterOrderWatch = new Dictionary<Pawn, AfterOrderWatch>();
        private const int AfterOrderWatchTicks = 300;

        private void WatchNextJobAfterOrder(Pawn pawn, string orderId, string reason)
        {
            // EndOrder can run while no game is ticking (load, teardown)
            if (Find.TickManager == null)
            {
                return;
            }

            Job current = pawn.jobs?.curJob;
            afterOrderWatch[pawn] = new AfterOrderWatch
            {
                OrderId = orderId,
                EndedTick = Find.TickManager.TicksGame,
                EndedJobLoadId = current != null ? current.loadID : -1,
                Reason = reason
            };
        }

        private void PollNextJobAfterOrder()
        {
            if (afterOrderWatch.Count == 0)
            {
                return;
            }

            List<Pawn> done = null;
            try
            {
                int now = Find.TickManager.TicksGame;
                foreach (KeyValuePair<Pawn, AfterOrderWatch> entry in afterOrderWatch)
                {
                    Pawn pawn = entry.Key;
                    AfterOrderWatch watch = entry.Value;
                    string line = null;

                    if (pawn == null || pawn.Dead || pawn.Destroyed)
                    {
                        line = "pawn gone";
                    }
                    else
                    {
                        Job job = pawn.jobs?.curJob;
                        if (job != null && job.def != null && job.loadID != watch.EndedJobLoadId)
                        {
                            line = $"{pawn.LabelShort} is now on {DescribeJob(job)}, target {job.targetA}, playerForced {job.playerForced}, from {DescribeJobSource(job)}, {now - watch.EndedTick} ticks after the order ended";
                        }
                        else if (now - watch.EndedTick >= AfterOrderWatchTicks)
                        {
                            line = $"{pawn.LabelShort} still on the job it had when the order ended, {AfterOrderWatchTicks} ticks later ({DescribeJob(job)})";
                        }
                    }

                    if (line != null)
                    {
                        Logger.Order($"ORDER {watch.OrderId} next job: {line}");
                        if (done == null) done = new List<Pawn>();
                        done.Add(pawn);
                    }
                }
            }
            catch (Exception ex)
            {
                // never let a log line break the tick: drop every watch
                Logger.Warning($"Next-job watch failed: {ex.Message}");
                afterOrderWatch.Clear();
                return;
            }

            if (done != null)
            {
                foreach (Pawn p in done)
                {
                    afterOrderWatch.Remove(p);
                }
            }
        }

        // Section 70, 2026-12-18 order: "I launched the pod. Clear the jobs
        // related to that." Polled from MapComponentTick every 60 ticks; a
        // few lookups per pawn. Two cases:
        // 1. The pawn is on the stuffing job we handed out and that job's
        //    fixed destination (transport pod or vehicle) is gone. Covers
        //    area orders too: a LoadTransporters * order is an area sweep with
        //    no WorkstationTarget, the pod is only the job's target. The
        //    driver sends what is carried to storage, drops the queued jobs
        //    for the target, and the order ends when that trip has ended.
        // 2. A vehicle order (WorkstationTarget) whose vehicle is gone, the
        //    pawn not on such a trip. Queued jobs and orders for it are
        //    dropped and the order ends now; a storage-delivery job of ours
        //    is let finish first. EndOrder keeps registered cargo for
        //    KeptCargo to send to storage (DropRegisteredCargoOnLeaving).
        // Returns true only on the pass that acted.
        private bool TryEndGoneTargetOrder(Pawn pawn, SweepOrder order)
        {
            ourJob.TryGetValue(pawn, out Job mine);
            Job cur = pawn.jobs?.curJob;
            bool onOurJob = mine != null && ReferenceEquals(cur, mine);

            if (onOurJob && pawn.jobs.curDriver is JobDriver_StuffAndHaul driver && driver.AbandonGoneFixedTarget())
            {
                return true;
            }

            Thing target = order.WorkstationTarget;
            if (target == null || !VehicleCompat.IsPersistentTargetWork(order.WorkGiverDef)
                || (!target.Destroyed && target.Spawned && target.Map == map)
                || endOrderAfterJob.ContainsKey(pawn))
            {
                return false;
            }

            // Section 71 (2026-12-18): already held behind a need pause.
            if (goneTargetHold.TryGetValue(pawn, out string heldReason))
            {
                return ServeGoneTargetHold(pawn, heldReason);
            }

            int droppedJobs = JobDriver_StuffAndHaul.DropQueuedJobsFor(pawn, target);
            int droppedOrders = 0;
            if (queuedOrders.TryGetValue(pawn, out List<SweepOrder> queue))
            {
                droppedOrders = queue.RemoveAll(o => ReferenceEquals(o.WorkstationTarget, target));
            }
            string reason = $"target launched/left the map ({target.LabelShort}), {droppedJobs} queued job(s) and {droppedOrders} queued order(s) for it dropped";

            // Section 71 (2026-12-18, Q200.1-A): the pawn is paused for a need
            // (or a draft). Ending the order now would start its next queued
            // order at once and cut the meal short, so the order is held and
            // the ending, with the next queued order, waits for the pause to
            // be served. The held order is never resumed toward the gone target:
            // this function runs before TryResumeFromNeed and answers true, and
            // Notify_JobEnded skips a held pawn.
            if (pausedForNeed.ContainsKey(pawn) && !onOurJob)
            {
                goneTargetHold[pawn] = reason;
                Logger.Message($"{pawn.LabelShort}: {target.LabelShort} left the map while the pawn is paused for {pausedForNeed[pawn].need}; the {order.WorkGiverDef.defName} order is held and ends, with the next queued order starting, once the pause is served");
                return true;
            }

            if (onOurJob && cur.def == DnblJobDefOf.StuffAndHaul)
            {
                // a delivery to storage: the order ends once it has
                EndOrderWhenJobEnds(pawn, mine, reason);
                return true;
            }

            RemoveSweep(pawn, reason);

            if (onOurJob && ReferenceEquals(pawn.jobs?.curJob, mine))
            {
                pawn.jobs.EndCurrentJob(JobCondition.InterruptForced, true);
            }
            return true;
        }

        // Section 71. Orders ended by a gone target but held while the pawn
        // is paused for a need; value is the ending reason.
        private readonly Dictionary<Pawn, string> goneTargetHold = new Dictionary<Pawn, string>();

        // Returns true: the pawn is skipped by the rest of the pass either way.
        private bool ServeGoneTargetHold(Pawn pawn, string reason)
        {
            // As TryResumeFromNeed: a player-forced job that is not ours means
            // the player took the pawn; the order and its queue end now.
            Job clicked = pawn.jobs?.curJob;
            // Section 81: not while a player's order that waited in the queue runs or waits.
            if (!pawn.Drafted && PlayersQueuedOrder(pawn, out _))
            {
                return true;
            }
            if (!pawn.Drafted && clicked != null && clicked.playerForced && !IsModIssued(clicked))
            {
                goneTargetHold.Remove(pawn);
                ClearSweeps(pawn, $"{reason}; the player gave this pawn a different order (now on {DescribeJob(clicked)}) during the held pause");
                return true;
            }

            if (pausedForNeed.TryGetValue(pawn, out PauseInfo paused)
                && paused.need != "Power"
                && (pawn.Drafted || !NeedMonitor.NeedsSatisfied(pawn) || HoldForOwnNeedJob(pawn, paused)))
            {
                return true;
            }

            goneTargetHold.Remove(pawn);
            Logger.Message($"{pawn.LabelShort}: the pause is served; releasing the held order ({reason})");
            RemoveSweep(pawn, reason);
            return true;
        }

        public void RemoveSweep(Pawn pawn, string reason)
        {
            EndOrder(pawn, reason);
            StartNextQueued(pawn);
        }

        // The pawn is out of action or something took it - dead, downed,
        // broken, drafted, off the map, or a job ended by an interrupt. The
        // active order ends and every queued order is dropped with it, in
        // the one ending line. Added 2026-09-13, architecture section 12,
        // decision 4.
        // 2026-11-18 (dnbl-architecture.md, mental break logging): one line
        // per break per pawn. A break is one MentalState object, so the
        // weak-keyed table remembers which break was already written and
        // every caller may call this every pass without repeating the line.
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Pawn, object> mentalBreakLogged
            = new System.Runtime.CompilerServices.ConditionalWeakTable<Pawn, object>();

        public static void LogMentalBreakOnce(Pawn pawn, string where)
        {
            try
            {
                MentalState state = pawn?.MentalState;
                if (state == null)
                {
                    return;
                }

                if (mentalBreakLogged.TryGetValue(pawn, out object seen) && ReferenceEquals(seen, state))
                {
                    return;
                }

                mentalBreakLogged.Remove(pawn);
                mentalBreakLogged.Add(pawn, state);

                Need_Food food = pawn.needs?.food;
                MentalBreaker breaker = pawn.mindState?.mentalBreaker;
                string hunger = food != null ? food.CurCategory.ToString() : "n/a";
                string foodPct = food != null ? food.CurLevelPercentage.ToString("P0") : "n/a";
                string restPct = pawn.needs?.rest != null ? pawn.needs.rest.CurLevelPercentage.ToString("P0") : "n/a";
                string joyPct = pawn.needs?.joy != null ? pawn.needs.joy.CurLevelPercentage.ToString("P0") : "n/a";
                string mood = pawn.needs?.mood != null ? pawn.needs.mood.CurLevel.ToString("P0") : "n/a";
                string thresholds = breaker != null
                    ? $"minor {breaker.BreakThresholdMinor:P0}, major {breaker.BreakThresholdMajor:P0}, extreme {breaker.BreakThresholdExtreme:P0}"
                    : "n/a";

                Logger.Message($"{pawn.LabelShort}: mental break {state.def?.defName ?? "unknown"} seen at {where} - Food {foodPct} ({hunger}), Rest {restPct}, Recreation {joyPct}, Mood {mood}, mood break thresholds {thresholds}");
            }
            catch (Exception ex)
            {
                Logger.Warning($"Mental break log failed for {Logger.Who(pawn)}: {ex.Message}");
            }
        }

        public void ClearSweeps(Pawn pawn, string reason)
        {
            if (pawn.InMentalState)
            {
                LogMentalBreakOnce(pawn, "the order ending (" + reason + ")");
            }

            int dropped = queuedOrders.TryGetValue(pawn, out List<SweepOrder> queue) ? queue.Count : 0;
            queuedOrders.Remove(pawn);

            EndOrder(pawn, dropped == 0
                ? reason
                : $"{reason}, {dropped} queued order{(dropped == 1 ? "" : "s")} dropped");
        }

        // Order 2.1, 2026-10-06 (dnbl-architecture.md section 23). Same
        // mechanism as JobDriver_StuffAndHaul.ReleaseAnyStuckCargo: unregister
        // and drop where the pawn stands. Runs from EndOrder, which every way
        // of leaving an order passes through, and only for vehicle orders.
        private static void DropRegisteredCargoOnLeaving(Pawn pawn, SweepOrder ending, string reason)
        {
            CompDnblCargo cargoComp = pawn.GetComp<CompDnblCargo>();
            if (cargoComp == null || pawn.inventory == null || !VehicleCompat.IsPersistentTargetWork(ending.WorkGiverDef))
            {
                return;
            }

            List<Thing> held = new List<Thing>();
            foreach (Thing thing in cargoComp.Carrying())
            {
                if (pawn.inventory.innerContainer.Contains(thing))
                {
                    held.Add(thing);
                }
            }

            if (held.Count == 0)
            {
                return;
            }

            // Section 70 (2026-12-18): the vehicle left the map. The cargo is
            // not dropped on the floor; KeptCargo sends it to storage (and
            // still drops it at its own deadline if that cannot happen).
            Thing target = ending.WorkstationTarget;
            if (target != null && (target.Destroyed || !target.Spawned || target.Map != pawn.Map)
                && pawn.Spawned && !pawn.Dead && !pawn.Downed)
            {
                KeptCargo.Keep(pawn, held.Count, $"order ended, {target.LabelShort} left the map");
                return;
            }

            string names = string.Join(", ", held.Select(t => t.LabelCap));
            int dropped = 0;
            foreach (Thing thing in held)
            {
                ItemLedger.Ensure(pawn, thing);
                cargoComp.Unregister(thing);
                if (pawn.Spawned && pawn.Map != null
                    && pawn.inventory.innerContainer.TryDrop(thing, pawn.Position, pawn.Map, ThingPlaceMode.Near, out _))
                {
                    dropped++;
                }
                ItemLedger.Dropped(pawn, thing, $"left the {ending.WorkGiverDef.defName} order ({reason})", true);
            }

            Logger.Message($"{pawn.LabelShort}: left the {ending.WorkGiverDef.defName} order ({reason}) still holding {names} - dropped {dropped} of {held.Count} stacks and unregistered them as DNBL cargo");
        }

        // What RemoveSweep did in full before 2026-09-13: forget the active
        // order and every piece of per-pawn state that goes with it. Touches
        // neither the job nor the queue.
        private void EndOrder(Pawn pawn, string reason)
        {
            // only speak if there was actually a sweep to end; RemoveSweep is
            // called defensively in places where there may be nothing to do
            if (activeSweeps.TryGetValue(pawn, out SweepOrder ending))
            {
                // Order 2.1, 2026-10-06: registered cargo never stays in a
                // pawn's pack when it leaves a vehicle order.
                DropRegisteredCargoOnLeaving(pawn, ending, reason);
                uncountedLogAt.Remove(ending);
                heldBenchLogAt.Remove(ending);
                alwaysUseFinishKept.Remove(ending);
                alwaysUseReleaseLater.Remove(pawn);

                // What the pawn is doing at the moment we let go of it, but
                // only when it is not the job we gave it. That is the whole
                // disagreement stated in one place: we are releasing a pawn
                // that vanilla has already been driving. Costs no extra line
                // and says nothing at all in the ordinary case. Added
                // 2026-09-18 - architecture section 15.
                Job current = pawn.jobs?.curJob;
                ourJob.TryGetValue(pawn, out Job mine);
                string doingNow = ReferenceEquals(current, mine)
                    ? ""
                    : $", the pawn is now on {DescribeJob(current)}";

                Logger.Message($"{pawn.LabelShort}: sweep ended - {reason} ({ending.WorkGiverDef.defName}){doingNow}");

                // Q180.1-A: watch for the pawn's next job (outside the locked region below)
                if (orderIds.TryGetValue(pawn, out string watchId))
                {
                    WatchNextJobAfterOrder(pawn, watchId, reason);
                }

                // Section 73: a flagged bench may have lost its worker (outside the locked region below)
                NoteAlwaysUseOrderEnd(pawn, ending, reason);

                // LOCKED (dnbl H2) - passed 5x in play 2026-10-05; do not change without the user's explicit order.
                if (orderIds.TryGetValue(pawn, out string endedId))
                {
                    string how = orderStarted.Contains(pawn) ? reason : "failed to start: " + reason;
                    Logger.Order($"ORDER {endedId} ended ({how}): {pawn.LabelShort} sweep {ending.WorkGiverDef.defName} {DescribeWhere(ending)}");
                    orderIds.Remove(pawn);
                    orderStarted.Remove(pawn);
                }
                // END LOCKED (dnbl H2)
            }

            if (activeSweeps.Remove(pawn) && Find.TickManager != null)
            {
                lastSweepEndTick[pawn] = Find.TickManager.TicksGame;
            }
            endOrderAfterJob.Remove(pawn);
            heldAfterHandOver.Remove(pawn);
            DiscardHeldSteps(pawn);
            pausedForNeed.Remove(pawn);
            // the player's order may still be ahead: give vanilla its mark back
            if (pawn.jobs != null && HasQueuedPlayerJob(pawn))
            {
                RestoreParkedMark(pawn);
            }
            parkedMarks.Remove(pawn);
            followOnPawns.Remove(pawn);
            goneTargetHold.Remove(pawn);
            consecutiveFailures.Remove(pawn);
            ClearUncountedState(pawn);
            lastAssignedTarget.Remove(pawn);
            ClearLossState(pawn);
            workstationRetryAt.Remove(pawn);
            areaRetryAt.Remove(pawn);
            areaRetries.Remove(pawn);
            ourJob.Remove(pawn);
            lastReportedForeignJob.Remove(pawn);
            vanillaRestInterruption.Remove(pawn);
            retryRestLoggedJob.Remove(pawn);
            awaitingCurrentJob.Remove(pawn);
            discardedEnds.Remove(pawn);
            retargets.Remove(pawn);
            nonSweepJobEnds.Remove(pawn);
            scanSelfCheckAt.Remove(pawn);
            scanSelfBlocked.Remove(pawn);
            scanSelfSkipped.Remove(pawn);
            returnAfterAuto.Remove(pawn);
            scannerReturn.Remove(pawn);
            scannerReturnWatch.Remove(pawn);
            returnMarkLogAt.Remove(pawn);
            returnSetLogged.Remove(pawn);
            returnDropLogAt.Remove(pawn);
            returnDropSuppressed.Remove(pawn);
            lordWaitLogged.Remove(pawn);
            returnLogAt.Remove(pawn);
            returnSuppressed.Remove(pawn);
            passedOverLogged.Remove(pawn);
            cargoUnloadAt.Remove(pawn);
            overloadedOwnItemsLogged.Remove(pawn);
        }

        // Put a pawn that can do a new order onto it. Added 2026-09-13,
        // architecture section 12. Given a shift/replace choice 2026-09-20,
        // architecture section 16 ("Queueing and replacing a forced order").
        //
        // Returns true when the pawn has no active order - the CALLER starts
        // it, through the code each entry point already had, so a fresh
        // start is unchanged. It also returns true when a non-shift click
        // just REPLACED the pawn's active order: ClearSweeps has already
        // ended that order and dropped the pawn's queue below, so the
        // caller's fresh-start code is exactly what should run for the new
        // order too. Otherwise returns false after either appending the
        // order to the pawn's queue or, when the pawn already has the same
        // order active or queued, doing nothing. `ahead` is how many orders
        // stand in front of it: -1 for a duplicate, 0 for a start or a
        // replace.
        //
        // queueOrder is the shift state captured at the click, not read
        // here - by the time this runs the click's GUI event may be long
        // gone. See BeginSweep.
        //
        // appendBehindCurrentJob answers a question this method used to
        // ignore: a pawn with no active DNBL order still has whatever
        // vanilla job it was already doing, and until 2026-09-21 that job
        // was force-interrupted even when the player held shift, because
        // this method returned "start now" without ever looking at
        // queueOrder. With the whole colony selected, most pawns are on an
        // ordinary job, so shift-click behaved exactly like a plain click.
        // The order still starts now - there is nothing of ours to queue it
        // behind - but when true, the caller must hand the FIRST job to
        // GiveJob with appendBehindCurrentJob so it queues behind the
        // pawn's current job (TryTakeOrderedJob's requestQueueing) instead
        // of interrupting it.
        private bool JoinOrQueue(Pawn pawn, SweepOrder order, bool queueOrder, out int ahead, out bool appendBehindCurrentJob)
        {
            ahead = 0;
            appendBehindCurrentJob = false;
            if (!activeSweeps.TryGetValue(pawn, out SweepOrder current))
            {
                appendBehindCurrentJob = queueOrder;
                return true;
            }

            if (SameOrder(current, order))
            {
                // A repeat of the pawn's own active order never restarts
                // it - merge by ignoring the repeat (section 12, decision
                // 5). Whether shift was held makes no difference: nothing
                // is being replaced, so a non-shift click has nothing to
                // destroy.
                ahead = -1;
                // 2026-11-07: a click never lifts a need pause. Log once per
                // click that it did not.
                if (pausedForNeed.TryGetValue(pawn, out PauseInfo heldPause))
                {
                    Logger.Message($"{pawn.LabelShort}: repeated click on {current.WorkGiverDef.defName} did not lift the pause ({heldPause.need}) - a repeat click never does");
                }

                return false;
            }

            if (!queueOrder)
            {
                // Settled 2026-09-20, section 16: a click without shift
                // ends this pawn's active order and destroys whatever it
                // had queued behind it, and the new order takes over now.
                // ClearSweeps touches only this pawn's own entries - the
                // old order's shared pool and every other pawn still on it
                // are untouched, so a group order loses only the one pawn
                // being redirected.
                ClearSweeps(pawn, $"replaced by a new {order.WorkGiverDef.defName} order");
                return true;
            }

            // Shift held - stack behind whatever the pawn is already
            // running or already has queued, a forced order and an
            // ordinary order alike (section 16, decisions 2 and 3).
            queuedOrders.TryGetValue(pawn, out List<SweepOrder> queue);
            if (queue != null)
            {
                foreach (SweepOrder queued in queue)
                {
                    if (SameOrder(queued, order))
                    {
                        ahead = -1;
                        return false;
                    }
                }
            }
            else
            {
                queue = new List<SweepOrder>();
                queuedOrders[pawn] = queue;
            }

            ahead = 1 + queue.Count;
            queue.Add(order);
            return false;
        }

        // A repeat click is the same order when it is the same WorkGiverDef
        // and either the same station or vehicle, or - for an area order -
        // the same player order with a centre within DuplicateCentreTiles.
        // Section 12, decision 5.
        private static bool SameOrder(SweepOrder a, SweepOrder b)
        {
            if (a.WorkGiverDef != b.WorkGiverDef)
            {
                return false;
            }

            if (a.WorkstationTarget != null || b.WorkstationTarget != null)
            {
                return a.WorkstationTarget == b.WorkstationTarget;
            }

            return a.OrderKind == b.OrderKind
                && (a.ScanCenter - b.ScanCenter).LengthHorizontalSquared <= DuplicateCentreTiles * DuplicateCentreTiles;
        }

        // Start the order at the front of this pawn's queue, if there is one.
        // Only ever called once the active order has gone.
        //
        // The start does what a fresh start does - clear leftover retry
        // state, and for a scanner re-read the station now - and then
        // applies the usual break rules before any work: a pawn already
        // under a need threshold joins paused, on its current job, exactly as
        // BeginAreaSweep does. Otherwise AssignNextTask, which is the
        // re-validation of a pool that may be long stale: it drops gone
        // targets, asks this pawn about the rest, rescans for this pawn when
        // nothing is left, and ends the order through its normal ending if
        // there is still nothing - which calls back in here for the order
        // after. Each step takes one order off the queue, so the depth is
        // bounded by the queue's length.
        // carry: the pause of a worker taken off a flagged bench (229.5b); the next order starts under it.
        private void StartNextQueued(Pawn pawn, PauseInfo? carry = null)
        {
            if (activeSweeps.ContainsKey(pawn) || !queuedOrders.TryGetValue(pawn, out List<SweepOrder> queue))
            {
                return;
            }

            SweepOrder next = queue[0];
            queue.RemoveAt(0);
            if (queue.Count == 0)
            {
                queuedOrders.Remove(pawn);
            }

            // one line per pawn per move - never per target or per tick
            Logger.Message($"{pawn.LabelShort}: starting queued order {next.WorkGiverDef.defName} at {DescribeWhere(next)}, {queue.Count} still queued");

            activeSweeps[pawn] = next;
            NoteOrderIssued(pawn, next);
            workstationRetryAt.Remove(pawn);
            areaRetryAt.Remove(pawn);
            areaRetries.Remove(pawn);
            consecutiveFailures.Remove(pawn);
            ClearLossState(pawn);
            ClearUncountedState(pawn);
            DiscardHeldSteps(pawn);
            pausedForNeed.Remove(pawn);

            // the same seeding BeginWorkstationSweep does, but read now: the
            // station may have been worked since this order was queued
            CompScanner scannerComp = ScannerCompat.ScannerOn(next.WorkstationTarget);
            if (scannerComp != null)
            {
                next.MaxScanDays = 0f;
                ScannerCompat.FoundSomething(scannerComp, ref next.MaxScanDays);
            }

            if (carry.HasValue)
            {
                heldAfterHandOver.Add(pawn); // also when the player's order pauses it below
            }

            // Section 81: a player's queued order is still ahead; the first job
            // would clear it.
            if (PlayersQueuedOrder(pawn, out Job ahead))
            {
                PauseForPlayersOrder(pawn, next, ahead);
                return;
            }

            if (carry.HasValue)
            {
                pausedForNeed[pawn] = carry.Value;
                Logger.Order($"ORDER {OrderIdFor(pawn)} paused: {pawn.LabelShort} ({carry.Value.need}, joined paused)");
                return;
            }

            string need = NeedMonitor.CriticalNeedLabelFor(pawn);
            if (need != null)
            {
                PauseForNeed(pawn, need, false);
                Logger.Message($"{pawn.LabelShort} joined the sweep paused: {need} ({next.WorkGiverDef.defName}) - left on its current job");
                return;
            }

            AssignNextTask(pawn, next);
        }

        private static string DescribeWhere(SweepOrder order)
        {
            return order.WorkstationTarget != null
                ? order.WorkstationTarget.LabelShort
                : order.ScanCenter.ToString();
        }

        // ", queued for 10 of 12 pawns behind 1-3 orders, 1 already had it",
        // or "" when nobody queued and nobody had it already. Folded into
        // each entry point's one summary line - section 12, Logging.
        private static string QueueSummary(int queued, int of, int minAhead, int maxAhead, int duplicates)
        {
            string text = "";
            if (queued > 0)
            {
                string behind = minAhead == maxAhead ? minAhead.ToString() : $"{minAhead}-{maxAhead}";
                text += $", queued for {queued} of {of} pawns behind {behind} order{(maxAhead == 1 ? "" : "s")}";
            }
            if (duplicates > 0)
            {
                text += $", {duplicates} already had it";
            }
            return text;
        }

        // Q36, 2026-11-15. Queued steps of a paused order (the order's own
        // stamped jobs: clean-before-job steps and the like) taken off the
        // pawn's queue for the length of the pause and given back when the
        // order resumes; dropped with a line when the pause ends any other way.
        private readonly Dictionary<Pawn, List<QueuedJob>> heldQueueSteps = new Dictionary<Pawn, List<QueuedJob>>();

        // Q40, 2026-11-15. The same pause record the needs use, with the need
        // "Power": HoldForOwnNeedJob keeps it paused while the station has no
        // power, then the ordinary resume path hands the pawn the order again.
        private void PauseForPower(Pawn pawn, SweepOrder order)
        {
            int startTick = Find.TickManager.TicksGame;
            HoldQueuedSteps(pawn);
            ourJob.Remove(pawn); // the job pool reuses Job objects, as in PauseForNeed
            pausedForNeed[pawn] = new PauseInfo
            {
                tick = startTick,
                need = "Power",
                lastForceCheckTick = startTick
            };
            Logger.Order($"ORDER {OrderIdFor(pawn)} paused: {pawn.LabelShort} (Power, {order.WorkstationTarget.LabelShort} lost power)");
            Logger.Message($"{pawn.LabelShort}: {order.WorkstationTarget.LabelShort} has no power - the {order.WorkGiverDef.defName} order is paused, not ended; the pawn does other work and is sent back when power returns");
        }

        private void HoldQueuedSteps(Pawn pawn)
        {
            JobQueue queue = pawn.jobs?.jobQueue;
            if (queue == null || queue.Count == 0)
            {
                return;
            }

            var taken = new List<QueuedJob>();
            for (int i = 0; i < queue.Count; i++)
            {
                QueuedJob qj = queue[i];
                if (qj?.job != null && IsOwnOrderStep(pawn, qj.job))
                {
                    taken.Add(qj);
                }
            }

            if (taken.Count == 0)
            {
                return;
            }

            foreach (QueuedJob qj in taken)
            {
                queue.Extract(qj.job);
            }

            heldQueueSteps[pawn] = taken;
            Logger.Message($"{pawn.LabelShort}: paused - holding {taken.Count} queued step(s) of the order ({string.Join(", ", taken.Select(q => DescribeJob(q.job)).ToArray())}) until the pause ends");
        }

        private List<QueuedJob> TakeHeldSteps(Pawn pawn)
        {
            if (heldQueueSteps.TryGetValue(pawn, out List<QueuedJob> held))
            {
                heldQueueSteps.Remove(pawn);
                return held;
            }

            return null;
        }

        private void GiveBackSteps(Pawn pawn, List<QueuedJob> held)
        {
            if (held == null || held.Count == 0)
            {
                return;
            }

            if (!pawn.Spawned || pawn.jobs == null || !activeSweeps.ContainsKey(pawn))
            {
                Logger.Message($"{pawn.LabelShort}: {held.Count} held queued step(s) not given back - the pawn no longer holds the order");
                ReleaseStepClaims(pawn, held);
                return;
            }

            foreach (QueuedJob qj in held)
            {
                pawn.jobs.jobQueue.EnqueueLast(qj.job, qj.tag);
            }

            Logger.Message($"{pawn.LabelShort}: gave back {held.Count} held queued step(s) after the need was served");
        }

        // JobQueue.Extract releases nothing: a dropped step would keep its bench or item reserved for good.
        private static void ReleaseStepClaims(Pawn pawn, List<QueuedJob> dropped)
        {
            foreach (QueuedJob qj in dropped)
            {
                if (qj?.job != null)
                {
                    pawn.ClearReservationsForJob(qj.job);
                }
            }
        }

        private void DiscardHeldSteps(Pawn pawn)
        {
            List<QueuedJob> held = TakeHeldSteps(pawn);
            if (held != null && held.Count > 0)
            {
                Logger.Message($"{pawn.LabelShort}: the pause ended without resuming - {held.Count} held queued step(s) dropped");
                ReleaseStepClaims(pawn, held);
            }

            Job interrupted = TakeInterruptedJob(pawn, out _);
            if (interrupted != null)
            {
                Logger.Message($"{pawn.LabelShort}: the pause ended without resuming - the paused job {DescribeJob(interrupted)} was dropped");
            }
        }

        // 2026-11-15, orders "Pull off: would rather pause than end when a
        // thresh is hit." and "56 pause any job." (Q56). The job a need pause
        // takes the pawn off is kept here and started again when the pause
        // resumes, instead of being thrown away. A COPY (Job.Clone) is kept:
        // ending a job returns the original to JobMaker's pool and
        // Job.Clear() wipes it (Pawn_JobTracker.TryTakeOrderedJob ends the old
        // job with canReturnToPool true), so the original cannot be trusted.
        // Verified against lib\Assembly-CSharp.dll: Job.Clone copies targets,
        // count, bill, workGiverDef and the other fields; the clone is given a
        // new loadID so it never matches a pooled job's id. Held in memory
        // only; a save/load mid-pause drops it and the order carries on with
        // its next task. One job per pawn: the first one wins.
        private struct InterruptedJob
        {
            public Job job;
            public bool wasOrderStep; // was a step of this pawn's own order
        }

        private readonly Dictionary<Pawn, InterruptedJob> heldInterruptedJob = new Dictionary<Pawn, InterruptedJob>();

        // The job to keep for resuming, or null when this one is not worth
        // keeping: no job, idle waiting, a protected job (the caller does not
        // interrupt those anyway) or the scanner job, which the order starts
        // again by itself.
        private Job SnapshotInterruptible(Pawn pawn, Job cur)
        {
            if (cur?.def == null || cur.def.isIdle || IdleJobDefs.Contains(cur.def)
                || cur.def == JobDefOf.OperateScanner || IsProtectedFromNeedInterrupt(cur))
            {
                return null;
            }

            // Vanilla resumes only suspendable jobs; restarting others halfway is not known to be safe.
            if (!cur.def.suspendable)
            {
                Logger.Message($"{pawn.LabelShort}: {DescribeJob(cur)} is not a suspendable job - it is not held; it ends as before" + (IsOwnOrderStep(pawn, cur) ? " and the order assigns its next task on resume" : ""));
                return null;
            }

            Job copy = cur.Clone();
            copy.loadID = Find.UniqueIDsManager.GetNextJobID();
            return copy;
        }

        private void StoreInterruptedJob(Pawn pawn, Job copy, bool wasOrderStep, string why)
        {
            if (copy == null)
            {
                return;
            }

            if (heldInterruptedJob.TryGetValue(pawn, out InterruptedJob already))
            {
                Logger.Message($"{pawn.LabelShort}: {why} - not holding {DescribeJob(copy)}, the pause already holds {DescribeJob(already.job)} to give back");
                return;
            }

            heldInterruptedJob[pawn] = new InterruptedJob { job = copy, wasOrderStep = wasOrderStep };
            Logger.Message($"{pawn.LabelShort}: {why} - paused {DescribeJob(copy)} (target {DescribeTarget(copy)}), it is given back once every need is above its threshold");
        }

        private Job TakeInterruptedJob(Pawn pawn, out bool wasOrderStep)
        {
            wasOrderStep = false;
            if (heldInterruptedJob.TryGetValue(pawn, out InterruptedJob held))
            {
                heldInterruptedJob.Remove(pawn);
                wasOrderStep = held.wasOrderStep;
                return held.job;
            }

            return null;
        }

        private static string DescribeTarget(Job job)
        {
            return job.targetA.Thing != null ? job.targetA.Thing.LabelShort : (job.targetA.IsValid ? job.targetA.Cell.ToString() : "none");
        }

        // Why the paused job cannot be started again, or null when it can.
        private static string InterruptedJobInvalidReason(Pawn pawn, Job job)
        {
            if (job.def == null) return "it has no job def";
            if (!pawn.Spawned || pawn.Map == null) return "the pawn is not on a map";
            if (job.bill != null && (job.bill.DeletedOrDereferenced || job.bill.suspended)) return "its bill was deleted or suspended";
            LocalTargetInfo[] targets = { job.targetA, job.targetB, job.targetC };
            foreach (LocalTargetInfo t in targets)
            {
                Thing thing = t.Thing;
                if (thing != null && (thing.Destroyed || (!thing.Spawned && thing.holdingOwner?.Owner != pawn.inventory && pawn.carryTracker?.CarriedThing != thing)))
                {
                    return "its target " + thing.LabelShort + " is gone";
                }

                if (thing != null && thing.Spawned && thing.Map != pawn.Map)
                {
                    return "its target " + thing.LabelShort + " is on another map";
                }
            }

            return null;
        }

        // The job a need pause interrupted, started again when the pause ends.
        // Falls back to the order's next task when there is nothing to give
        // back or it cannot be started. Logs either way.
        private void ResumeInterruptedOrAssign(Pawn pawn, SweepOrder order, Job held, bool wasOrderStep)
        {
            if (held != null)
            {
                string invalid = InterruptedJobInvalidReason(pawn, held);
                if (invalid == null && wasOrderStep
                    && (!FitDeliveryToOpenRoom(pawn, held) || !ReadyForSharedDelivery(pawn, held, false)))
                {
                    invalid = "other pawns are bringing what it was for"; // section 75
                }
                if (invalid != null)
                {
                    Logger.Message($"{pawn.LabelShort}: the paused job {DescribeJob(held)} is not given back - {invalid}; the order takes its next task");
                }
                else
                {
                    // Same rule as every other job this mod gives: recorded
                    // before GiveJob so the sweep reads it as ours.
                    if (wasOrderStep)
                    {
                        ourJob[pawn] = held;
                        NoteGivenBackJob(pawn, held);
                    }

                    if (GiveJob(pawn, held, false, null))
                    {
                        Logger.Message($"{pawn.LabelShort}: gave back the paused job {DescribeJob(held)} (target {DescribeTarget(held)}) - every need is above its threshold");
                        return;
                    }

                    if (wasOrderStep)
                    {
                        ourJob.Remove(pawn);
                    }

                    Logger.Message($"{pawn.LabelShort}: the paused job {DescribeJob(held)} could not be started again; the order takes its next task");
                }
            }

            AssignNextTask(pawn, order);
        }

        // The force steps (meal, rest, recreation, mood) hand the pawn a new
        // job; the job it was on is kept first and given back after the pause.
        private bool GiveNeedJob(Pawn pawn, Job job, string forcedKind)
        {
            Job cur = pawn.jobs?.curJob;
            Job copy = SnapshotInterruptible(pawn, cur);
            bool wasOrderStep = copy != null && IsOwnOrderStep(pawn, cur);
            int curLoadID = cur != null ? cur.loadID : -1;
            // 2026-11-25 (section 60 item 7): emergency work cut by the cap, named before the hand-off.
            string capCut = cur != null && IsProtectedFromNeedInterrupt(cur) && !IsProtectedFromNeedInterrupt(cur, pawn)
                ? $"{pawn.LabelShort}: pulled off emergency work {DescribeJob(cur)} for {forcedKind} - {NeedMonitor.EmergencyCapNeed(pawn)} is {NeedMonitor.EmergencyCapPoints * 100f:F0} points or more under its threshold (rule: emergency cap, section 60 b)"
                : null;
            List<QueuedJob> playerJobs = QueuedWorkBeforeNeeds ? null : TakePlayerJobs(pawn);
            // the player's running job goes back through the queue, not through our copy too
            if (playerJobs != null && StartedFromQueue(pawn, cur))
            {
                copy = null;
            }
            bool took = GiveJob(pawn, job, false, forcedKind);
            for (int i = 0; playerJobs != null && i < playerJobs.Count; i++)
            {
                // not cut (our job waits behind it): no second copy
                if (playerJobs[i].job.loadID != pawn.jobs.curJob?.loadID)
                {
                    pawn.jobs.jobQueue.EnqueueLast(playerJobs[i].job, playerJobs[i].tag);
                }
            }
            if (took && capCut != null && pawn.jobs?.curJob?.loadID != curLoadID)
            {
                Logger.Message(capCut);
            }
            // TryTakeOrderedJob queues the job behind a current job that cannot
            // be interrupted; then nothing was paused and nothing is kept.
            bool interrupted = copy != null && pawn.jobs?.curJob?.loadID != curLoadID;
            if (took && interrupted)
            {
                StoreInterruptedJob(pawn, copy, wasOrderStep, forcedKind);
            }

            return took;
        }

        public bool IsPaused(Pawn pawn)
        {
            return pausedForNeed.ContainsKey(pawn);
        }

        // 2026-11-15, order (B)/(C). True when the pawn's current job is a step
        // of its own * order. Used for the threshold-crossing log line.
        public bool IsOnOwnOrderJob(Pawn pawn)
        {
            return IsOwnOrderStep(pawn, pawn.jobs?.curJob);
        }

        // Section 33. Marks Food (food true) or Rest as having no available
        // job until its next retry is due (retryTicks plus slack for the 60
        // tick poll), so the force steps serve the next need meanwhile.
        private void BlockNeed(Pawn pawn, bool food, int retryTicks)
        {
            if (!pausedForNeed.TryGetValue(pawn, out PauseInfo paused))
            {
                return;
            }

            int until = Find.TickManager.TicksGame + retryTicks + 120;
            if (food) { paused.foodBlockedUntil = until; } else { paused.restBlockedUntil = until; }
            pausedForNeed[pawn] = paused;
        }

        // 2026-11-25 (section 60, Q91.2): Recreation has no available job now.
        private static bool JoyBlocked(PauseInfo paused)
        {
            return Find.TickManager.TicksGame < paused.joyBlockedUntil;
        }

        // The highest-ranked unmet need (NeedMonitor.RankedUnmetNeeds: most severe
        // first, ties Food, Recreation, Rest) that ranks ahead of self and has an
        // available job, or null when self is first. self may be a label that is
        // not unmet (Mood): then the first available unmet need is returned.
        private static string HigherRankedUnmet(Pawn pawn, PauseInfo paused, string self)
        {
            foreach (string label in NeedMonitor.RankedUnmetNeeds(pawn))
            {
                if (label == self)
                {
                    return null;
                }

                if ((label == "Food" && FoodBlocked(paused)) || (label == "Rest" && RestBlocked(paused)) || (label == "Recreation" && JoyBlocked(paused)))
                {
                    continue;
                }

                return label;
            }

            return null;
        }

        // Section 60 (c): a nap this mod itself handed out (GiveJob records every
        // such job, IsModIssued) is not a player order. A real player-forced
        // LayDown is not recorded there and stays protected.
        private static bool IsModIssuedNap(Job job)
        {
            return job != null && job.def == JobDefOf.LayDown && IsModIssued(job);
        }

        // One line per cut nap per pause: which need cut it, and that it was the mod's own.
        private void NoteModNapCut(Pawn pawn, Job nap, string byNeed)
        {
            if (!pausedForNeed.TryGetValue(pawn, out PauseInfo paused) || paused.modCutJobId == nap.loadID)
            {
                return;
            }

            paused.modCutJobId = nap.loadID;
            pausedForNeed[pawn] = paused;
            Logger.Message($"{pawn.LabelShort}: {byNeed} is at its threshold - the nap this mod itself sent ({DescribeJob(nap)}) is not a player order, so it may be interrupted for {byNeed} (rule: section 60 c, {NeedMonitor.LevelsText(pawn)})");
        }

        private static bool FoodBlocked(PauseInfo paused)
        {
            return Find.TickManager.TicksGame < paused.foodBlockedUntil;
        }

        private static bool RestBlocked(PauseInfo paused)
        {
            return Find.TickManager.TicksGame < paused.restBlockedUntil;
        }

        // Section 33, called by NeedMonitor every poll for a paused pawn.
        // One line when a need that was under its threshold during this pause
        // is back above it ("served"), naming the need still to serve or that
        // the order resumes. Nothing is written while nothing changes.
        public void NoteNeedsServed(Pawn pawn)
        {
            if (!pausedForNeed.TryGetValue(pawn, out PauseInfo paused))
            {
                return;
            }

            bool foodLow = !NeedMonitor.FoodSatisfied(pawn);
            bool restLow = !NeedMonitor.RestSatisfied(pawn);
            bool joyLow = !NeedMonitor.JoySatisfied(pawn);
            bool changed = false;
            var served = new List<string>();

            if (foodLow && !paused.seenLowFood) { paused.seenLowFood = true; changed = true; }
            else if (!foodLow && paused.seenLowFood) { paused.seenLowFood = false; paused.foodMealFails = 0; paused.foodServedTick = Find.TickManager.TicksGame; paused.rankYieldLogged = null; changed = true; served.Add("Food"); }
            if (foodLow && paused.foodServedTick != 0) { paused.foodServedTick = 0; changed = true; }
            if (restLow && !paused.sawLowRest) { paused.sawLowRest = true; changed = true; }
            if (restLow && !paused.seenLowRest) { paused.seenLowRest = true; changed = true; }
            else if (!restLow && paused.seenLowRest) { paused.seenLowRest = false; paused.restYieldLogged = null; changed = true; served.Add("Rest"); }
            if (joyLow && !paused.seenLowJoy) { paused.seenLowJoy = true; changed = true; }
            else if (!joyLow && paused.seenLowJoy) { paused.seenLowJoy = false; changed = true; served.Add("Recreation"); }
            bool cravingLow = NeedMonitor.LowCraving(pawn, true) != null;
            if (cravingLow && !paused.seenLowCraving) { paused.seenLowCraving = true; changed = true; }
            else if (!cravingLow && paused.seenLowCraving) { paused.seenLowCraving = false; paused.cravingFails = 0; changed = true; served.Add("Craving"); }

            if (!changed)
            {
                return;
            }

            pausedForNeed[pawn] = paused;
            if (served.Count == 0)
            {
                return;
            }

            string next = NeedMonitor.UnsatisfiedNeedsText(pawn);
            Job nowJob = pawn.jobs?.curJob;
            Logger.Message($"{pawn.LabelShort}: {string.Join(" and ", served.ToArray())} served (now: {NeedMonitor.LevelsText(pawn)}); "
                + (next.Length > 0 ? $"next need to serve: {next}"
                    : NeedMonitor.GatheringText(pawn) != null ? $"no need left at or below its threshold, but the {NeedMonitor.GatheringText(pawn)} holds the pause - the order stays paused until it ends"
                    : IsOwnNeedJob(paused, nowJob) ? $"waiting for {DescribeJob(nowJob)} to finish before resuming"
                    : "no need left at or below its threshold, the order resumes"));
        }

        // Called by NeedMonitor when a swept pawn's need goes critical.
        // Keeps the sweep order alive (does NOT RemoveSweep) so
        // Notify_JobEnded can resume it once the pawn's own need-driven job
        // (eat/sleep/joy, picked by vanilla AI once we let go) finishes on
        // its own. Uses the same self-caused-job-end suppression as
        // GiveJob - without it, this EndCurrentJob call would trip
        // JobTrackerPatch's postfix immediately and read as "sweep task
        // ended", removing the sweep before the pawn even gets to eat.
        // endCurrentJob distinguishes the two callers, and getting it wrong
        // froze pawns on 2026-09-07.
        //
        // NeedMonitor calls this MID-SWEEP: the pawn is running a job WE gave
        // it, and that job has to be ended or the pawn keeps hauling while
        // starving. True.
        //
        // BeginAreaSweep calls it at RECRUITMENT: the pawn has not been given
        // a sweep job at all, and pawn.jobs.curJob is whatever vanilla had it
        // doing - very possibly walking to a meal, which is exactly the thing
        // that would clear the pause. Ending it there cancels the cure. Both
        // m Bacon and Ildiko accepted a * order and then stood still, because
        // the order cancelled the job they were already on and the pause then
        // waited for a need that nothing was left to satisfy. False.
        public void PauseForNeed(Pawn pawn, string need, bool endCurrentJob = true)
        {
            if (!activeSweeps.ContainsKey(pawn))
            {
                return;
            }

            int startTick = Find.TickManager.TicksGame;
            pausedForNeed[pawn] = new PauseInfo
            {
                tick = startTick,
                need = need,
                lastForceCheckTick = startTick,
                sawLowRest = need != null && need.StartsWith("Rest")
            };

            // Q36, 2026-11-15, by order: the order's own queued steps wait
            // until the need is served. Taken off the queue before the current
            // job ends - ending it lets vanilla's queued-job step start the
            // next one in the same call, ahead of the pawn's rest.
            HoldQueuedSteps(pawn);
            heldInterruptedJob.Remove(pawn); // a left-over from an earlier pause is never given back

            // Change D, 2026-10-02: the need pause as an ORDER event on the
            // pawn's sweep order id, so an order that joined paused does not
            // read as lost. endCurrentJob false is the join-paused path; true
            // is NeedMonitor pausing a pawn mid-sweep. Logging only.
            Logger.Order($"ORDER {OrderIdFor(pawn)} paused: {pawn.LabelShort} ({need}, {(endCurrentJob ? "paused mid-sweep" : "joined paused")})");

            if (endCurrentJob && pawn.jobs?.curJob != null)
            {
                // 2026-11-15, orders "Pull off: would rather pause than end
                // when a thresh is hit." / Q56: keep the job being left so it
                // is given back; Food, Rest, Recreation and Mood pauses only.
                bool needPause = need != null && (need.StartsWith("Food") || need.StartsWith("Rest") || need.StartsWith("Recreation") || need.StartsWith("Mood") || need.StartsWith("Craving"));
                Job leaving = pawn.jobs.curJob;
                Job keep = needPause ? SnapshotInterruptible(pawn, leaving) : null;
                bool keepWasOrderStep = keep != null && IsOwnOrderStep(pawn, leaving);
                BeginAssigningJob(pawn);
                try
                {
                    pawn.jobs.EndCurrentJob(JobCondition.InterruptForced);
                    StoreInterruptedJob(pawn, keep, keepWasOrderStep, $"{need} at/below threshold");
                }
                finally
                {
                    EndAssigningJob(pawn);
                }

                // 2026-10-04: ourJob still held the sweep job just ended. The
                // job pool reuses Job objects, so a later vanilla Ingest could
                // be the same instance and Notify_JobEnded logged it as "forced
                // meal ended" although we never forced it (Van, 23:29:45).
                // TryForceEatNow below sets it again for a meal we do force.
                ourJob.Remove(pawn);
            }

            // Section 21 go-eat backstop, revised same day it was ordered:
            // "If a pawn pauses for food and doesn't eat, that is a
            // different problem. it should be sent for food as soon as it
            // pauses." No more waiting on NeedMonitor's poll - act here,
            // synchronously, the instant the pause is recorded.
            // Section 81: not over a player's order that waited in the queue; the
            // NeedMonitor poll sends the pawn once that order is done.
            bool playerFirst = QueuedWorkGoesFirst(pawn);
            if (need != null && need.StartsWith("Food") && !playerFirst)
            {
                TryForceEatNow(pawn);
            }

            // Section 54: a craving pause sends the pawn for its drug at once,
            // as a Food pause sends it for a meal.
            if (need != null && need.StartsWith("Craving") && !playerFirst)
            {
                TryForceCravingNow(pawn, false);
            }
        }

        // Section 54 (2026-11-17), verbatim order: "yes, build both I want
        // drug craving % slider in DNBL." A paused pawn whose chemical need
        // is at or below the Drug craving setting is handed a drug job. The
        // job comes from vanilla's own RimWorld.JobGiver_SatisfyChemicalNeed
        // through the public TryIssueJobPackage (its TryGiveJob is protected;
        // verified by reflection). That giver only fires at 10% or below, so
        // for a setting above that, its private FindDrugFor(Pawn,
        // Need_Chemical) is called by reflection and the job built the way
        // vanilla builds it (TakeFromOtherInventory, or DrugAIUtility.
        // IngestAndTakeToInventoryJob). The job is forced (GiveJob sets
        // playerForced) because a queued job outranks the think tree.
        private const int CravingRetryTicks = 2500;
        private static JobGiver_SatisfyChemicalNeed chemicalGiver;
        private static System.Reflection.MethodInfo findDrugForMethod;
        private static bool findDrugForMissing;

        private static Job FindDrugJob(Pawn pawn, Need_Chemical need, out string source)
        {
            source = "vanilla's JobGiver_SatisfyChemicalNeed";
            if (chemicalGiver == null)
            {
                chemicalGiver = new JobGiver_SatisfyChemicalNeed();
                chemicalGiver.ResolveReferences();
            }

            Job job = chemicalGiver.TryIssueJobPackage(pawn, default(JobIssueParams)).Job;
            if (job != null || need.CurLevelPercentage <= 0.1f)
            {
                return job;
            }

            // above the giver's own 10% trigger: ask its drug search directly
            source = "vanilla's drug search (FindDrugFor), the craving being above the giver's 10% trigger";
            if (findDrugForMissing)
            {
                return null;
            }

            if (findDrugForMethod == null)
            {
                // Signature verified 2026-11-17 in lib\Assembly-CSharp.dll:
                // private instance Thing FindDrugFor(Pawn, Need_Chemical).
                findDrugForMethod = typeof(JobGiver_SatisfyChemicalNeed).GetMethod("FindDrugFor",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
                    null, new[] { typeof(Pawn), typeof(Need_Chemical) }, null);
                if (findDrugForMethod == null)
                {
                    findDrugForMissing = true;
                    Logger.Warning("JobGiver_SatisfyChemicalNeed.FindDrugFor was not found by reflection - a craving above 10% cannot be served (logged once)");
                    return null;
                }
            }

            Thing drug;
            try
            {
                drug = findDrugForMethod.Invoke(chemicalGiver, new object[] { pawn, need }) as Thing;
            }
            catch (Exception ex)
            {
                Logger.Warning($"{Logger.Who(pawn)}: vanilla's drug search (FindDrugFor) threw {(ex.InnerException ?? ex).GetType().Name}: {(ex.InnerException ?? ex).Message} - no drug job given");
                return null;
            }

            if (drug == null)
            {
                return null;
            }

            Pawn holder = (drug.ParentHolder as Pawn_InventoryTracker)?.pawn;
            if (holder != null && holder != pawn)
            {
                Job take = JobMaker.MakeJob(JobDefOf.TakeFromOtherInventory, drug, holder);
                take.count = 1;
                return take;
            }

            return DrugAIUtility.IngestAndTakeToInventoryJob(drug, pawn, 1);
        }

        private bool TryForceCravingNow(Pawn pawn, bool isRetry)
        {
            if (!pausedForNeed.TryGetValue(pawn, out PauseInfo paused))
            {
                return false;
            }

            paused.cravingCheckTick = Find.TickManager.TicksGame;
            pausedForNeed[pawn] = paused;

            Need_Chemical need = NeedMonitor.LowCraving(pawn);
            if (need == null)
            {
                return false;
            }

            string tag = isRetry ? "retry: " : "";
            Job cur = pawn.jobs?.curJob;
            if (NeedMonitor.IsDrugIngest(cur))
            {
                if (paused.cravingBusyJob != "drug:" + cur.def.defName)
                {
                    paused.cravingBusyJob = "drug:" + cur.def.defName;
                    pausedForNeed[pawn] = paused;
                    Logger.Message($"{pawn.LabelShort}: paused for {NeedMonitor.DescribeCraving(need)} but already taking {cur.targetA.Thing?.LabelShort ?? "a drug"} ({DescribeJob(cur)} from {DescribeJobSource(cur)}) - leaving vanilla to finish it");
                }

                return false;
            }

            // Review 2026-11-17: never cut off a protected job (meal, sleep,
            // emergency, self-preservation) from the pause itself either; the
            // poll (TryForceCravingIfStuck) retries once it has ended.
            if (cur != null && IsProtectedFromNeedInterrupt(cur) && !IdleJobDefs.Contains(cur.def) && !IsOwnNeedJob(paused, cur))
            {
                if (paused.cravingBusyJob != cur.def.defName)
                {
                    paused.cravingBusyJob = cur.def.defName;
                    pausedForNeed[pawn] = paused;
                    Logger.Message($"{pawn.LabelShort}: {tag}paused for {NeedMonitor.DescribeCraving(need)} but the pawn is on {DescribeJob(cur)} - not interrupting, will retry when it ends ({NeedMonitor.LevelsText(pawn)})");
                }

                return false;
            }

            string decline = null;
            if (pawn.Downed) decline = "downed";
            else if (pawn.Drafted) decline = "drafted";
            else if (pawn.InMentalState) decline = "in a mental state";
            else if (pawn.IsWildMan()) decline = "a wild man";
            else if (pawn.roping != null && pawn.roping.IsRoped) decline = "roped";
            else
            {
                Lord lord = pawn.GetLord();
                if (lord != null && lord.CurLordToil != null && !lord.CurLordToil.AllowSatisfyLongNeeds)
                {
                    decline = $"under a lord whose current duty ({lord.CurLordToil.GetType().Name}) does not allow satisfying long needs";
                }
            }

            string source = null;
            Job drugJob = decline == null ? FindDrugJob(pawn, need, out source) : null;
            if (decline == null && drugJob == null)
            {
                decline = "no drug this pawn may take, reach and reserve (the game's drug search found none; drug policy, forbidden, unreachable or none on the map)";
            }

            if (drugJob == null)
            {
                // nothing to give: ignore the craving for a while so the order
                // is not held on a drug that is not there
                NeedMonitor.BlockCraving(pawn, CravingRetryTicks);
                if (paused.cravingDeclineReason != decline)
                {
                    paused.cravingDeclineReason = decline;
                    pausedForNeed[pawn] = paused;
                    Logger.Warning($"{Logger.Who(pawn)}: {tag}paused for {NeedMonitor.DescribeCraving(need)} but no drug could be given - {decline}; the craving is set aside for {CravingRetryTicks} ticks and the order resumes ({NeedMonitor.LevelsText(pawn)})");
                }

                return false;
            }

            string interrupted = cur == null ? "" : $" (interrupting {DescribeJob(cur)})";
            ourJob[pawn] = drugJob;
            if (!GiveNeedJob(pawn, drugJob, "forced drug"))
            {
                NeedMonitor.BlockCraving(pawn, CravingRetryTicks);
                Logger.Warning($"{Logger.Who(pawn)}: {tag}the game refused the drug job {DescribeJob(drugJob)} for {NeedMonitor.DescribeCraving(need)} - craving set aside for {CravingRetryTicks} ticks");
                return false;
            }

            NoteOwnNeedJob(pawn, drugJob);
            paused = pausedForNeed[pawn];
            paused.cravingJob = drugJob;
            paused.cravingDeclineReason = null;
            pausedForNeed[pawn] = paused;
            Logger.Message($"{pawn.LabelShort}: {tag}{NeedMonitor.DescribeCraving(need)} is at or below the drug craving setting ({DoNotBeLazyMod.Settings.drugCravingThreshold:P0}) - sent to {DescribeJob(drugJob)} on {drugJob.targetA.Thing?.LabelShort ?? "a target"} via {source}{interrupted}; the order stays paused until the craving is above the setting ({NeedMonitor.LevelsText(pawn)})");
            return true;
        }

        // The poll for a paused pawn: a craving still at or below its setting
        // gets a drug job unless the pawn is already taking one, is on a job
        // that must not be cut (meal, sleep, recreation, emergency) or is
        // between retries.
        public bool TryForceCravingIfStuck(Pawn pawn)
        {
            if (!pausedForNeed.TryGetValue(pawn, out PauseInfo paused) || NeedMonitor.LowCraving(pawn) == null)
            {
                return false;
            }

            Job cur = pawn.jobs?.curJob;
            if (cur != null && paused.hasNeedJob && IsOwnNeedJob(paused, cur))
            {
                return false;
            }

            if (cur != null && IsProtectedFromNeedInterrupt(cur) && !IdleJobDefs.Contains(cur.def))
            {
                if (!NeedMonitor.IsDrugIngest(cur) && paused.cravingBusyJob != cur.def.defName)
                {
                    paused.cravingBusyJob = cur.def.defName;
                    pausedForNeed[pawn] = paused;
                    Logger.Message($"{pawn.LabelShort}: paused, drug craving at or below its setting but the pawn is on {DescribeJob(cur)} - not interrupting, will retry when it ends ({NeedMonitor.LevelsText(pawn)})");
                }

                return false;
            }

            int now = Find.TickManager.TicksGame;
            if (paused.cravingCheckTick != 0 && now - paused.cravingCheckTick < ForceJoyRetryTicks)
            {
                return false;
            }

            return TryForceCravingNow(pawn, true);
        }

        // Section 54: the forced drug job ended. Says how, and whether the
        // craving is above its setting now. Two in a row that left it at or
        // below the setting set the craving aside so no more doses are given.
        private void NoteCravingJobEnded(Pawn pawn, JobCondition condition)
        {
            if (!pausedForNeed.TryGetValue(pawn, out PauseInfo paused))
            {
                return;
            }

            bool still = NeedMonitor.LowCraving(pawn, true) != null;
            // the job pool reuses Job objects, as in PauseForNeed: a later
            // vanilla Ingest must not match the ended drug job as "ours"
            if (ourJob.TryGetValue(pawn, out Job forced) && ReferenceEquals(forced, paused.cravingJob))
            {
                ourJob.Remove(pawn);
            }

            paused.cravingJob = null;
            paused.cravingFails = still ? paused.cravingFails + 1 : 0;
            pausedForNeed[pawn] = paused;
            Job now = pawn.jobs?.curJob;
            string nowText = now == null ? "nothing - pawn is idle" : $"{DescribeJob(now)} from {DescribeJobSource(now)}";
            Logger.Message($"{pawn.LabelShort}: forced drug ended {condition} - craving {(still ? "still at or below its setting" : "now above its setting")}, now on {nowText} ({NeedMonitor.LevelsText(pawn)})");
            if (still && paused.cravingFails >= 2)
            {
                NeedMonitor.BlockCraving(pawn, CravingRetryTicks);
                Logger.Message($"{pawn.LabelShort}: {paused.cravingFails} forced drugs in a row left the craving at or below its setting - craving set aside for {CravingRetryTicks} ticks so no more are given");
            }
        }

        // Section 21. Skips a pawn already on an Ingest job - EndCurrentJob
        // just above can itself hand the pawn a new job synchronously
        // (vanilla's think tree runs before EndCurrentJob returns), and if
        // that job is already Ingest, vanilla is already feeding this pawn
        // and there is nothing to override. Otherwise picks the
        // highest-mood food this pawn may eat (NeedMonitor.TryFindBestFoodJob)
        // and forces it - "best mood buff to lowest", the verbatim ask.
        // isRetry only changes the log wording - added 2026-09-28 for
        // TryForceEatIfStuck below, which calls back in here. Its own
        // gating already excludes an Ingest curJob before calling, so the
        // skip below only ever fires for the first, non-retry call from
        // PauseForNeed and so only ever needs to log once.
        //
        // Review 2026-09-28: Becky's food pause left no trail at all -
        // TryForceEatNow deferred to a vanilla Ingest job that later ended
        // without clearing Food, and this skip logged nothing, so the log
        // could not even show that a decision was made here. One line
        // fixes it.
        private void TryForceEatNow(Pawn pawn, bool isRetry = false, bool replaceIngest = false)
        {
            Job curJob = pawn.jobs?.curJob;
            if (!replaceIngest && curJob != null && curJob.def == JobDefOf.Ingest)
            {
                if (!isRetry)
                {
                    Logger.Message($"{pawn.LabelShort}: paused for Food but already on {DescribeJob(curJob)} - leaving vanilla to feed it");
                    if (pausedForNeed.TryGetValue(pawn, out PauseInfo deferred))
                    {
                        deferred.foodDeferredToVanilla = true;
                        pausedForNeed[pawn] = deferred;
                    }
                }
                return;
            }

            // Section 77: a clothes change is not cut off; the meal waits in the job queue.
            if (!replaceIngest && TryQueueMealBehindClothes(pawn, curJob))
            {
                return;
            }

            string tag = replaceIngest ? "replacing stalled Ingest: " : isRetry ? "retry: " : "";
            Thing skip = pausedForNeed.TryGetValue(pawn, out PauseInfo skipInfo) ? skipInfo.stalledFood : null;

            // Section 28: "Drop nothing except current job cargo". Only what
            // the current job holds in the hands (carryTracker), never the
            // inventory pack. Dropped once a meal is found (or when the
            // carried thing is the meal) - see FindMealDroppingCargo.
            Job job = NeedMonitor.FindMealDroppingCargo(pawn, out int candidateCount, out float moodEffect, out string declineReason, out string choiceNote, out string dropped, skip);
            if (job == null)
            {
                // Section 33: no food available must not hold up the next need.
                BlockNeed(pawn, true, ForceEatRetryTicks);
                LogFoodDecline(pawn, tag, declineReason, candidateCount);
                return;
            }

            // Recorded before GiveJob, same order every other call site
            // uses. Review finding 2026-09-27: GiveJob's TryTakeOrderedJob
            // always sets Job.playerForced, so without this,
            // TryReportForeignJob's periodic poll (its player-order check
            // runs BEFORE the pausedForNeed skip) reads a forced meal it
            // does not recognise as "ours" and ends the whole sweep with
            // "the player gave this pawn a different order."
            ourJob[pawn] = job;
            float foodBeforeMeal = pawn.needs?.food?.CurLevelPercentage ?? 0f;
            GiveNeedJob(pawn, job, "forced meal");
            NoteOwnNeedJob(pawn, job);
            Thing food = job.targetA.Thing;
            // Section 77: the ending of this meal with the exact reason, from the driver itself.
            if (pawn.jobs?.curJob != null && pawn.jobs.curJob.loadID == job.loadID && pawn.jobs.curJob.def == JobDefOf.Ingest)
            {
                AddMealEndLine(pawn, food, foodBeforeMeal, null);
            }
            Logger.Message($"{pawn.LabelShort}: {tag}forced to eat {food?.LabelShort ?? job.def.defName} (mood effect {moodEffect:F0}, {candidateCount} candidate{(candidateCount == 1 ? "" : "s")} considered; {choiceNote}){dropped} - sweep stays paused until Food is satisfied");

            // A forced meal succeeded - clear the decline suppression below
            // so a fresh decline later in the same pause (if the pawn gets
            // stuck again) is not silently swallowed as "already said."
            if (pausedForNeed.TryGetValue(pawn, out PauseInfo resumed))
            {
                resumed.foodDeclineLogged = false;
                resumed.foodDeclineReason = null;
                resumed.foodForcedMeal = true;
                pausedForNeed[pawn] = resumed;
            }
        }

        // Section 28. Drops the thing the pawn's current job is carrying, if
        // any, and returns a log fragment (" , dropped X at Y" or ""). The
        // inventory pack is never touched. A pawn mid-Ingest keeps its
        // meal; callers here never run for one except a stall replacement,
        // where the stalled meal going back on the map is wanted.
        // Pawn_CarryTracker.TryDropCarriedThing(IntVec3, ThingPlaceMode,
        // out Thing, Action) - verified by reflection 2026-10-22.
        internal static string DropCurrentJobCargo(Pawn pawn)
        {
            Thing carried = pawn.carryTracker?.CarriedThing;
            if (carried == null || carried is Pawn || !pawn.Spawned)
            {
                return "";
            }

            string label = carried.LabelShort;
            if (pawn.carryTracker.TryDropCarriedThing(pawn.Position, ThingPlaceMode.Near, out Thing _))
            {
                return $"; dropped the carried {label} at {pawn.Position} first";
            }

            return $"; could not drop the carried {label}";
        }

        // Section 28, the safety net's recreation job: vanilla's own giver,
        // the same call TryForceJoyIfStuck makes (that method is locked and
        // keeps its own copy of these lines).
        internal static Job FindVanillaJoyJob(Pawn pawn)
        {
            if (joyGiver == null)
            {
                joyGiver = new JobGiver_GetJoy();
                joyGiver.ResolveReferences();
            }

            Job job = joyGiver.TryIssueJobPackage(pawn, default(JobIssueParams)).Job;
            if (job != null)
            {
                job.ignoreJoyTimeAssignment = true;
            }

            return job;
        }

        // Review 2026-09-28: a pawn with no eligible food logged this
        // warning every ForceEatRetryTicks for as long as the pause
        // lasted. One line per pause per distinct reason now - same shape
        // as TryForceRestIfStuck's declineLogged, but keyed on the reason
        // text too, so a change in WHY (say, the one edible meal got
        // hauled away) still gets its own line instead of being swallowed
        // by the first decline.
        private void LogFoodDecline(Pawn pawn, string tag, string declineReason, int candidateCount)
        {
            if (pausedForNeed.TryGetValue(pawn, out PauseInfo paused))
            {
                if (paused.foodDeclineLogged && paused.foodDeclineReason == NeedMonitor.DeclineKey(declineReason))
                {
                    return;
                }

                paused.foodDeclineLogged = true;
                paused.foodDeclineReason = NeedMonitor.DeclineKey(declineReason);
                pausedForNeed[pawn] = paused;
            }

            Logger.Warning($"{Logger.Who(pawn)}: {tag}paused for Food but no food could be forced - {declineReason} ({candidateCount} candidates considered)");
        }

        // Section 21, revised 2026-09-28, verbatim "3,4 yes" (Lerb, forced
        // to eat at 21:34:15, went idle when the meal ended, vanilla chose
        // LayDown over another meal at 21:36:17, and Food sat at 0% until
        // this diagnostic fired at 2500 ticks - the one-shot rule below is
        // superseded): TryForceEatIfStuck now retries instead of only
        // diagnosing. This still fires as a last-resort line covering
        // whatever TryForceEatIfStuck's own retries did not catch.
        //
        // Original comment, now historical: "not another forced job every
        // check, which is the retry loop the ask explicitly ruled out."
        // That rule was for TryForceEatNow's own one-shot trigger; the
        // 2026-09-28 order deliberately adds a throttled retry alongside it.
        private const int WarnAfterMealTicks = 600; // Q36: no stuck-pause WARN within this long of a served meal
        private const int FoodStuckWarnTicks = 2500; // one in-game hour - same round number as ForceRestRetryTicks

        public void WarnIfFoodStuck(Pawn pawn)
        {
            if (!pausedForNeed.TryGetValue(pawn, out PauseInfo paused)
                || !paused.need.StartsWith("Food")
                || paused.foodStuckWarned)
            {
                return;
            }

            if (Find.TickManager.TicksGame - paused.tick < FoodStuckWarnTicks)
            {
                return;
            }

            Job curJob = pawn.jobs?.curJob;
            if (curJob != null && curJob.def == JobDefOf.Ingest)
            {
                return;
            }

            // Q63, ordered 2026-12-10 ("hold the Food/Mood WARN while the pawn
            // is in a vanilla eat/sleep/recreation job"): Food still low and
            // the pawn asleep or at recreation - hold the warning, checked
            // again on the next poll, so it is delayed, not lost.
            if (!NeedMonitor.FoodSatisfied(pawn) && IsVanillaNeedJob(curJob))
            {
                return;
            }

            // Q36, 2026-11-15, by order: wait before warning right after a meal;
            // the next need (Rest) has had no time to be served yet. Checked
            // again on the next poll, so the warning is delayed, not lost.
            if (paused.foodServedTick != 0 && Find.TickManager.TicksGame - paused.foodServedTick < WarnAfterMealTicks)
            {
                return;
            }

            paused.foodStuckWarned = true;
            pausedForNeed[pawn] = paused;

            // Current levels, not the need stored when the pause began
            // (2026-10-02): "Food 10%" in this line was the level at the
            // start of the pause and read as the current one.
            string held = NeedMonitor.UnsatisfiedNeedsText(pawn);
            if (NeedMonitor.FoodSatisfied(pawn))
            {
                // 2026-10-04: Abi was already in bed (LayDown from
                // JobGiver_GetRest) when this warned that Rest held the
                // pause - misleading, nothing was wrong. When the current
                // job already serves the need holding the pause (LayDown
                // for Rest; a job with joyKind set for Recreation), say so
                // in a plain line instead. Still logged once per pause
                // (foodStuckWarned is set above). Nothing is forced here;
                // TryForceRestIfStuck only acts on an idle pawn, so a
                // LayDown in progress is never replaced.
                // LOCKED (dnbl H3) - passed 5x in play 2026-10-05; do not change without the user's explicit order.
                // H3 was changed 2026-12-06 by order 160.1a (the not-served fallback below the END LOCKED line now names the current job and giver, and lying down for rest from a vanilla job giver with only Mood held is a plain message): needs a re-test.
                bool restHeld = !NeedMonitor.RestSatisfied(pawn);
                bool joyHeld = !NeedMonitor.JoySatisfied(pawn);
                bool resting = curJob != null && curJob.def == JobDefOf.LayDown;
                bool playing = curJob != null && curJob.def.joyKind != null;
                // 2026-10-04, "Not a nap, but the work yes": a pawn napping
                // is never interrupted for Recreation (TryForceJoyIfStuck
                // logs "not interrupting a nap"), so a LayDown while
                // Recreation holds the pause, alone or with Rest, is
                // acceptable too and must not warn.
                bool napAccepted = resting && joyHeld;
                if ((restHeld && resting && (!joyHeld || playing)) || (!restHeld && joyHeld && playing) || napAccepted)
                {
                    Logger.Message($"{pawn.LabelShort}: {FoodStuckWarnTicks} ticks into a Food pause, Food is now satisfied and the pause is held by: {held}; the pawn is already on {curJob.def.defName}, which serves it ({NeedMonitor.LevelsText(pawn)})");
                    return;
                }

                // Changed 2026-11-11 on the user's order Q34 ("go ahead"); changed again
                // 2026-11-15 by order ("Only count whatever vanilla does to raise mood"),
                // re-test H3. Mood counts as served only while the pawn is doing
                // something vanilla itself uses to raise mood. Verified 2026-11-15 from
                // Core ThoughtDefs XML and Assembly-CSharp reflection: (1) recreation -
                // ThoughtDef NeedJoy (ThoughtWorker_NeedJoy) gives +5/+10 mood at high
                // Joy, and every vanilla joy job sets JobDef.joyKind; (2) lying in a
                // bed - ThoughtDef NeedComfort has positive stages, Need_Comfort is
                // fed through PawnUtility.GainComfortFromThingIfPossible, and
                // SleptInBedroom/SleptInBarracks give room-based mood; (3) Lovin (JobDefOf.Lovin
                // exists in this build) raises mood in vanilla but has no joyKind, so it is named. NOT verified:
                // that this pawn's own comfort or room stage is positive right now (a
                // GUESS that a bed helps), and no sleep in itself raises mood - ThoughtDef
                // NeedRest is negative only. So sleeping on the ground does NOT count.
                // Changed 2026-11-15 by order (H3), re-test H3: "if mood low in either
                // case, should get a mood warning" - LayDown in a bed no longer counts as
                // serving Mood; sleep never does, bed or ground. Only joyKind and Lovin remain.
                // Once per pause (foodStuckWarned is set above). Nothing is forced.
                bool raisingMood = (curJob != null && curJob.def.joyKind != null)
                    || (curJob != null && curJob.def == JobDefOf.Lovin);
                if (!restHeld && !joyHeld && !NeedMonitor.MoodSatisfied(pawn) && raisingMood)
                {
                    Logger.Message($"{pawn.LabelShort}: {FoodStuckWarnTicks} ticks into a Food pause, Food is now satisfied and only Mood is still low ({held}); the pawn is on {curJob.def.defName}, which vanilla uses to raise mood ({NeedMonitor.LevelsText(pawn)})");
                    return;
                }
                // END LOCKED (dnbl H3)

                // 2026-11-23 order "3 yes 4 yes": a party or wedding holds the
                // pause by design; name it instead of an empty need.
                string gathering = NeedMonitor.GatheringText(pawn);
                if (held.Length == 0 && gathering != null)
                {
                    Logger.Message($"{pawn.LabelShort}: {FoodStuckWarnTicks} ticks into a Food pause, Food is satisfied and no need is under its threshold; the pause is held by the {gathering} the pawn is attending ({NeedMonitor.LevelsText(pawn)})");
                    return;
                }

                // Own nap or recreation job still running while the needs
                // recover: nothing is wrong, the order waits for it.
                if (IsOwnNeedJob(paused, curJob))
                {
                    Logger.Message($"{pawn.LabelShort}: {FoodStuckWarnTicks} ticks into a Food pause, Food is satisfied; waiting for {DescribeJob(curJob)} to finish before resuming ({NeedMonitor.LevelsText(pawn)})");
                    return;
                }

                if (held.Length == 0)
                {
                    Logger.Message($"{pawn.LabelShort}: {FoodStuckWarnTicks} ticks into a Food pause, Food is satisfied and no need is at or below its threshold, yet the pause is still held (on {(curJob != null ? curJob.def.defName : "no job")}; {NeedMonitor.LevelsText(pawn)})");
                    return;
                }

                // 2026-11-23 order "2 yes 3 yes" (B): emergency work (BeatFire for
                // InOut) is deliberately never interrupted - the same test as the
                // "not interrupting" branch in TryForceJoyIfStuck (not player-forced,
                // issued by a work giver, not IsOrdinaryWork). That is not a need
                // that failed to be served, so say what it is waiting on. Served
                // later: each job end re-checks NeedsSatisfied in Notify_JobEnded,
                // and the NeedMonitor poll calls TryForceJoyIfStuck again.
                if (curJob != null && !curJob.playerForced && curJob.workGiverDef != null && !IsOrdinaryWork(pawn, curJob))
                {
                    Logger.Message($"{pawn.LabelShort}: {FoodStuckWarnTicks} ticks into a Food pause, Food is satisfied and {held} is still at or below its threshold; the pawn is on emergency work ({DescribeJob(curJob)}, {curJob.workGiverDef.defName}) which is not interrupted - the need will be served when it ends ({NeedMonitor.LevelsText(pawn)})");
                    return;
                }

                // Section 33: Food no longer holds the pause and each need
                // under its threshold is served in turn, so this is a need
                // that was tried and could not be served - say which.
                // Order 160.1a, 2026-12-06: name what the pawn is doing and who gave it.
                string nowDoing = curJob == null ? "no job" : $"{DescribeJob(curJob)} from {DescribeJobSource(curJob)}";

                // Lying down for rest on a vanilla job giver (JobGiver_GetRest
                // gives LayDown) while only Mood is held: nothing failed, vanilla
                // is resting the pawn and Mood is not something sleep raises.
                // A plain line, not a warning.
                // A chemical craving is also in "held" and a nap does not serve
                // it, so a craving keeps the warning.
                bool onlyMoodHeld = !restHeld && !joyHeld && !NeedMonitor.MoodSatisfied(pawn)
                    && NeedMonitor.LowCraving(pawn) == null;
                bool vanillaLayDown = curJob != null && curJob.def == JobDefOf.LayDown
                    && curJob.jobGiver != null && curJob.jobGiver.GetType().Assembly == typeof(Pawn).Assembly;
                if (onlyMoodHeld && vanillaLayDown)
                {
                    Logger.Message($"{pawn.LabelShort}: {FoodStuckWarnTicks} ticks after a Food pause began Food is satisfied and only Mood is still at or below its threshold ({held}); the pawn is lying down for rest given by vanilla (now on: {nowDoing}), which does not raise Mood, so the pause waits ({NeedMonitor.LevelsText(pawn)})");
                    return;
                }

                // Q63, ordered 2026-12-10: Food is fine and Rest, Recreation or
                // Mood is still held, but the pawn is eating, sleeping or at
                // recreation - hold the warning rather than write it. The
                // once-per-pause flag is cleared so the next poll checks again
                // and the warning still fires if the need stays unserved after
                // the job ends.
                if (IsVanillaNeedJob(curJob))
                {
                    paused.foodStuckWarned = false;
                    pausedForNeed[pawn] = paused;
                    return;
                }

                Logger.Warning($"{Logger.Who(pawn)}: {FoodStuckWarnTicks} ticks after a Food pause began Food is satisfied, but {held} is still at or below its threshold and has not been served; now on: {nowDoing} ({NeedMonitor.LevelsText(pawn)})");
                ScreenNote(pawn, $"{pawn.LabelShort}: paused a long time - Food is fine, not yet served: {held}");
            }
            else
            {
                // Worded by what happened (2026-10-18): the old text always
                // said a forced Ingest "did not take", even when we never
                // forced one. Names the current job, who issued it and its
                // target so the next one is answerable from this line.
                string what = paused.foodForcedMeal
                    ? "the meal we forced did not take, or something replaced it"
                    : paused.foodDeferredToVanilla
                        ? "vanilla's own Ingest was left to feed it and it did not finish the job"
                        : "no meal was forced";
                string target = curJob?.targetA.Thing?.LabelShort ?? (curJob != null && curJob.targetA.IsValid ? curJob.targetA.Cell.ToString() : "none");
                string nowText = curJob == null ? "no job" : $"{DescribeJob(curJob)} from {DescribeJobSource(curJob)}, target {target}";
                Logger.Warning($"{Logger.Who(pawn)}: still paused and not eating {FoodStuckWarnTicks} ticks after the pause began - {what}. Now on: {nowText}. Levels: {NeedMonitor.LevelsText(pawn)}; still under threshold: {held}");
                ScreenNote(pawn, $"{pawn.LabelShort}: paused a long time and not eating - still under: {held}");
            }
        }

        // Section 21, added 2026-09-28 per user order, verbatim "3,4 yes":
        // "When a pawn paused for Food is idle (or on a non-player-forced
        // job that is not Ingest - use judgement, mirror
        // TryForceRestIfStuck's gating) and not eating, re-issue
        // TryForceEatNow, throttled to at most one attempt per a few
        // hundred ticks per pawn - same shape as TryForceRestIfStuck and
        // its ForceRestRetryTicks." Reason: Lerb's forced meal ended and
        // vanilla put him on LayDown (JobGiver_GetRest) rather than another
        // meal - not player-forced, not Ingest.
        //
        // Narrowed in review 2026-09-28, the same day: the first cut
        // treated ANY non-player-forced, non-Ingest job as eligible, which
        // also overrode firefighting, doctoring, rescuing, fleeing and a
        // lord's own duty jobs. Mirrors TryForceRestIfStuck properly now:
        // eligible only when the pawn is genuinely idle (no job, or one of
        // IdleJobDefs and not playerForced) or on a non-player-forced
        // JobDefOf.LayDown - the exact Lerb case, and the only non-idle
        // job worth overriding here. Never overrides a job the player gave
        // by hand, and never acts on a pawn that cannot meaningfully be
        // fed right now: downed, drafted, mid mental break, a wild man, or
        // roped - same exclusions TryForceRestIfStuck uses, verified
        // against Assembly-CSharp.dll's JobGiver_GetRest.TryGiveJob. Food's
        // own equivalent of that method's AllowRestingInBed check is
        // LordToil.AllowSatisfyLongNeeds (also read by GetPriority there),
        // so a lord whose toil disallows it is excluded too.
        //
        // Reuses PauseInfo.lastForceCheckTick for the throttle - a pause is
        // Food or Rest, never both, so the field is never shared between
        // two live timers. Called from NeedMonitor.GameComponentTick
        // alongside TryForceRestIfStuck and WarnIfFoodStuck.
        private const int ForceEatRetryTicks = 300; // a few in-game minutes

        public void TryForceEatIfStuck(Pawn pawn)
        {
            // Section 33 (2026-10-25, ordered "Fix it" over the lock): acts
            // for any pause, not only one that began on Food, whenever Food is
            // at or below its threshold. Food is the first need served.
            if (!pausedForNeed.TryGetValue(pawn, out PauseInfo paused))
            {
                return;
            }

            bool foodStart = paused.need.StartsWith("Food");
            if (!foodStart && NeedMonitor.FoodSatisfied(pawn))
            {
                return;
            }

            Job curJob = pawn.jobs?.curJob;
            CheckIngestStall(pawn, curJob);
            curJob = pawn.jobs?.curJob;
            if (!pausedForNeed.TryGetValue(pawn, out paused))
            {
                return;
            }

            bool idle = curJob == null || (IdleJobDefs.Contains(curJob.def) && !curJob.playerForced);
            // 2026-11-25 (section 60 c): a nap this mod itself sent is not a player order.
            bool onNonForcedRestJob = curJob != null && curJob.def == JobDefOf.LayDown && (!curJob.playerForced || IsModIssuedNap(curJob));
            if (onNonForcedRestJob && curJob.playerForced)
            {
                NoteModNapCut(pawn, curJob, "Food");
            }

            // 2026-11-25 (Q91.2): a need ranked ahead of Food that has a job goes first.
            // Food satisfied (a pause that began on Food) is not low: no yield line.
            string foodYield = (curJob != null && curJob.def == JobDefOf.Ingest) || NeedMonitor.FoodSatisfied(pawn) ? null : HigherRankedUnmet(pawn, paused, "Food");
            if (foodYield != null)
            {
                string yieldKey = "Food>" + foodYield;
                if (paused.rankYieldLogged != yieldKey)
                {
                    paused.rankYieldLogged = yieldKey;
                    pausedForNeed[pawn] = paused;
                    Logger.Message($"{pawn.LabelShort}: Food is low but {foodYield} ranks ahead of it (nearer a severe result) - serving {foodYield} first (rule: Q91.2, {NeedMonitor.LevelsText(pawn)})");
                }

                return;
            }

            // Section 33 fix 2-4: Food may also interrupt ordinary work (as
            // the rest and recreation steps do) and the recreation job this
            // pause issued. Never a player-forced or emergency job.
            bool ordinaryWork = IsOrdinaryWork(pawn, curJob);
            bool onOwnJoyJob = curJob != null && IsOwnNeedJob(paused, curJob) && curJob.def != JobDefOf.Ingest && curJob.def != JobDefOf.LayDown;
            // Section 77: a clothes change is not a blocker; the meal is queued behind it.
            bool onClothesChange = IsClothesChange(curJob);
            if (!idle && !onNonForcedRestJob && !ordinaryWork && !onOwnJoyJob && !onClothesChange)
            {
                // Food cannot be served now; let Rest and Recreation proceed.
                // Not while eating: nothing else may interrupt that anyway.
                if (curJob.def != JobDefOf.Ingest)
                {
                    BlockNeed(pawn, true, 0);
                    paused = pausedForNeed[pawn];
                }

                // 2026-10-18: this return was silent. Once per pause.
                if (!paused.foodBusyLogged)
                {
                    paused.foodBusyLogged = true;
                    pausedForNeed[pawn] = paused;
                    string busyTarget = curJob.targetA.Thing?.LabelShort ?? (curJob.targetA.IsValid ? curJob.targetA.Cell.ToString() : "none");
                    Logger.Message($"{pawn.LabelShort}: no forced-meal retry while serving Food (pause began on {paused.need}) - pawn is on {DescribeJob(curJob)}{(curJob.playerForced ? " (player-forced)" : "")} from {DescribeJobSource(curJob)}, target {busyTarget}, so it is not replaced ({NeedMonitor.LevelsText(pawn)})");
                }

                return;
            }

            // Change B: with Food already satisfied this method does nothing
            // but say so once. It must return BEFORE the throttle below,
            // which shares lastForceCheckTick with TryForceRestIfStuck's
            // longer window - advancing it here every 300 ticks would keep
            // that one from ever firing.
            if (NeedMonitor.FoodSatisfied(pawn))
            {
                if (!paused.foodSatisfiedLogged)
                {
                    paused.foodSatisfiedLogged = true;
                    pausedForNeed[pawn] = paused;
                    Logger.Message($"{pawn.LabelShort}: no forced meal - Food is back above its threshold ({NeedMonitor.LevelsText(pawn)})");
                }

                return;
            }

            int now = Find.TickManager.TicksGame;
            // A pause that began on another need has its own clock, so the
            // first meal try is at once; a Food pause keeps the old one.
            int lastEatCheck = foodStart ? paused.lastForceCheckTick : paused.eatHeldCheckTick;
            if (lastEatCheck != 0 && now - lastEatCheck < ForceEatRetryTicks)
            {
                return;
            }

            if (foodStart) { paused.lastForceCheckTick = now; }
            paused.eatHeldCheckTick = now;
            pausedForNeed[pawn] = paused;

            if (pawn.Downed || pawn.Drafted || pawn.InMentalState || pawn.IsWildMan())
            {
                LogEatRetrySkipped(pawn, pawn.Downed ? "downed" : pawn.Drafted ? "drafted" : pawn.InMentalState ? "in a mental state" : "a wild man");
                return;
            }

            if (pawn.roping != null && pawn.roping.IsRoped)
            {
                LogEatRetrySkipped(pawn, "roped");
                return;
            }

            Lord lord = pawn.GetLord();
            if (lord != null && lord.CurLordToil != null && !lord.CurLordToil.AllowSatisfyLongNeeds)
            {
                LogEatRetrySkipped(pawn, $"under a lord whose current duty ({lord.CurLordToil.GetType().Name}) does not allow satisfying long needs");
                return;
            }

            // (The current-Food check, 2026-10-02, now sits above the
            // throttle - see change B.)

            // One line per retry (already throttled to ForceEatRetryTicks).
            string eatInterrupted = idle || onNonForcedRestJob ? "" : onClothesChange ? $" (not interrupting {DescribeJob(curJob)}; the meal is queued behind it)" : $" (interrupting {(onOwnJoyJob ? "the recreation job this pause issued" : "ordinary work")}: {DescribeJob(curJob)})";
            Logger.Message($"{pawn.LabelShort}: retrying a forced meal - {NeedMonitor.LevelsText(pawn)}{eatInterrupted}");
            TryForceEatNow(pawn, isRetry: true);
        }

        // Section 27, 2026-10-19. A Food-paused pawn on an Ingest job that has
        // not raised Food for IngestStallTicks gets a forced meal of our own
        // instead. Called from TryForceEatIfStuck, so it runs at the
        // NeedMonitor interval and only for a paused pawn. Guess: 2000 ticks.
        private const int IngestStallTicks = 2000;

        // 2026-11-16 (user: "add the step and job id to the log"). Log text only.
        // JobDriver.toils (private List<Toil>), CurToilIndex, and Toil.debugName /
        // initAction / tickAction verified on Assembly-CSharp.dll. The toil is read
        // from the list by index, not via the protected CurToil getter, because that
        // getter calls Log.Error when the index is past the end (review 2026-11-16).
        // debugName is usually empty, so fall back to the delegate's method name.
        private static readonly System.Reflection.FieldInfo JobDriverToilsField =
            typeof(JobDriver).GetField("toils", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        private static string DescribeDriverStep(Pawn pawn)
        {
            try
            {
                JobDriver driver = pawn?.jobs?.curDriver;
                if (driver == null) return "no driver";
                System.Collections.IList list = JobDriverToilsField?.GetValue(driver) as System.Collections.IList;
                int count = list != null ? list.Count : -1;
                int index = driver.CurToilIndex;
                string name = "unknown";
                Toil t = list != null && index >= 0 && index < count ? list[index] as Toil : null;
                if (t != null)
                {
                    if (!string.IsNullOrEmpty(t.debugName))
                    {
                        name = t.debugName;
                    }
                    else
                    {
                        Delegate d = t.tickAction ?? t.initAction;
                        System.Reflection.MethodInfo m = d?.Method;
                        name = m == null ? "unnamed" : (m.DeclaringType?.FullName ?? "?") + "." + m.Name
                            + (ReferenceEquals(d, t.tickAction) ? " (tick)" : " (init)");
                    }
                }

                return $"toil {index} of {count} [{name}], driver {driver.GetType().FullName}";
            }
            catch (Exception ex)
            {
                return "step unreadable (" + ex.GetType().Name + ")";
            }
        }

        private void CheckIngestStall(Pawn pawn, Job curJob)
        {
            if (!pausedForNeed.TryGetValue(pawn, out PauseInfo paused))
            {
                return;
            }

            int now = Find.TickManager.TicksGame;
            if (curJob == null || curJob.def != JobDefOf.Ingest)
            {
                if (paused.ingestWatching)
                {
                    paused.ingestWatching = false;
                    pausedForNeed[pawn] = paused;
                }

                return;
            }

            // A player-ordered Ingest is never replaced, unless it is the
            // forced meal this mod gave (GiveJob also sets playerForced).
            if (curJob.playerForced
                && !(ourJob.TryGetValue(pawn, out Job mine) && mine != null && ReferenceEquals(mine, curJob) && mine.loadID == curJob.loadID))
            {
                paused.ingestWatching = false;
                pausedForNeed[pawn] = paused;
                return;
            }

            // Section 28 (2026-10-22): real progress only. Walking no longer
            // counts by itself - the pawn must be getting nearer the meal, or
            // Food rises, or the driver moves to its next toil (picked up,
            // started chewing). A pawn walking in circles or stuck against
            // something while "moving" now stalls.
            float food = pawn.needs?.food?.CurLevelPercentage ?? 1f;
            int toil = pawn.jobs?.curDriver?.CurToilIndex ?? -1;
            IngestMeasure(pawn, curJob, out float dist, out int ticksLeft, out bool moving);
            bool newJob = !paused.ingestWatching || paused.ingestWatchId != curJob.loadID;
            // Starting or stopping walking switches what the distance is
            // measured to, so it only re-bases the distance; it does not
            // restart the window, or a pawn flapping between walking and
            // standing would never be judged stalled.
            bool moveChanged = !newJob && moving != paused.ingestWatchMoving;
            bool closer = !newJob && !moveChanged && dist < paused.ingestWatchDist - 0.5f;
            bool chewing = !newJob && ticksLeft > 0 && paused.ingestWatchTicksLeft > 0 && ticksLeft < paused.ingestWatchTicksLeft;
            bool toilChanged = !newJob && paused.ingestWatchToil != toil;
            if (newJob
                || closer
                || chewing
                || toilChanged
                || food > paused.ingestWatchFood + 0.01f)
            {
                paused.ingestWatching = true;
                paused.ingestWatchId = curJob.loadID;
                paused.ingestWatchSince = now;
                paused.ingestWatchFood = food;
                paused.ingestWatchToil = toil;
                paused.ingestWatchTicksLeft = ticksLeft;
                paused.ingestWatchMoving = moving;
                paused.ingestWatchDist = newJob || closer || moveChanged || toilChanged ? dist : paused.ingestWatchDist;
                // 2026-11-16 (H1.1 order): real progress ends "judged stalled",
                // so TryForceRestIfStuck leaves a recovering meal alone. Also
                // cleared on a restarted watch, so a resumed job is not
                // "stalled" before a full window has run.
                paused.ingestLoggedId = 0;

                pausedForNeed[pawn] = paused;
                return;
            }

            if (moveChanged)
            {
                paused.ingestWatchMoving = moving;
                paused.ingestWatchDist = dist;
                pausedForNeed[pawn] = paused;
            }

            int watched = now - paused.ingestWatchSince;
            if (watched < IngestStallTicks)
            {
                return;
            }

            Thing stalledOn = curJob.targetA.Thing;
            if (stalledOn != null)
            {
                paused.stalledFood = stalledOn;
            }

            // Restart the window first, so a decline below is retried one
            // window later rather than every poll.
            paused.ingestWatchSince = now;

            // One stall line per job; the retry below still runs each window.
            if (paused.ingestLoggedId != curJob.loadID)
            {
                paused.ingestLoggedId = curJob.loadID;
                Logger.Message($"{pawn.LabelShort}: Ingest stalled - {watched} ticks without progress on {DescribeDriverStep(pawn)}, job id {curJob.loadID} {DescribeJob(curJob)} from {DescribeJobSource(curJob)}, target {stalledOn?.LabelShort ?? "none"}, pawn at {pawn.Position} ({(pawn.pather != null && pawn.pather.Moving ? "still moving" : "not moving")}), meal at {stalledOn?.Position.ToString() ?? "none"}, {paused.ingestWatchDist:F0} cells from it at best, Food has not risen ({NeedMonitor.LevelsText(pawn)}) - trying to force another meal");
            }

            pausedForNeed[pawn] = paused;

            // TryForceEatNow overwrites ourJob[pawn] before the old job ends,
            // so Notify_JobEnded never logs "forced meal ended" for it. When
            // the stalled job was our own forced meal, write its ending here,
            // but only if the call really replaced it (a decline leaves the
            // old meal running and is logged elsewhere).
            bool stalledWasOurs = ourJob.TryGetValue(pawn, out Job oldMine) && oldMine != null
                && ReferenceEquals(oldMine, curJob) && oldMine.loadID == curJob.loadID;

            TryForceEatNow(pawn, isRetry: true, replaceIngest: true);

            if (stalledWasOurs
                && (!ourJob.TryGetValue(pawn, out Job newMine) || newMine == null || !ReferenceEquals(newMine, oldMine)))
            {
                Logger.Message($"{pawn.LabelShort}: forced meal ended because it stalled ({watched} ticks, target {stalledOn?.LabelShort ?? "none"}) - replaced by another forced meal");
            }
        }

        // Review fix 2026-11-16 (H1.1 order): CheckIngestStall runs after
        // TryForceRestIfStuck in each poll, and not at all once Food is
        // satisfied on a pause that began on another need, so ingestLoggedId
        // alone can be stale. Re-check progress against the watch snapshot
        // here, with the same tests CheckIngestStall uses.
        private static bool IngestJudgedStalled(Pawn pawn, Job curJob, PauseInfo paused)
        {
            if (curJob == null || curJob.def != JobDefOf.Ingest || !paused.ingestWatching
                || paused.ingestWatchId != curJob.loadID || paused.ingestLoggedId != curJob.loadID)
            {
                return false;
            }

            float food = pawn.needs?.food?.CurLevelPercentage ?? 1f;
            int toil = pawn.jobs?.curDriver?.CurToilIndex ?? -1;
            IngestMeasure(pawn, curJob, out float dist, out int ticksLeft, out bool moving);
            return toil == paused.ingestWatchToil
                && food <= paused.ingestWatchFood + 0.01f
                && dist >= paused.ingestWatchDist - 0.5f
                && !(ticksLeft > 0 && paused.ingestWatchTicksLeft > 0 && ticksLeft < paused.ingestWatchTicksLeft)
                && moving == paused.ingestWatchMoving;
        }

        // 2026-11-19 (Brinbustma went from 8% to 0% Food while four forced meals
        // were each cut off after 2040 ticks). Two progress signals the stall
        // test could not see, both verified on Assembly-CSharp.dll:
        // 1. Toils_Ingest.ChewIngestible is a Delay toil of baseIngestTicks /
        //    EatingSpeed ticks; the toil index stays put, the pawn stands still
        //    and Food only rises in FinalizeIngest afterwards, so a slow eater
        //    looked stalled. The countdown is JobDriver.ticksLeftThisToil.
        // 2. While the pawn holds the meal (carried or in the pack) the target's
        //    cell is the pawn's own, so the distance to it was always 0 and
        //    could never shrink - e.g. while walking to a chew spot or to an
        //    extra meal (job.takeExtraIngestibles). While the pawn is walking
        //    the distance is now measured to where the pather is taking it.
        private static void IngestMeasure(Pawn pawn, Job curJob, out float dist, out int ticksLeft, out bool moving)
        {
            moving = pawn.pather != null && pawn.pather.Moving;
            ticksLeft = pawn.jobs?.curDriver?.ticksLeftThisToil ?? -1;
            if (moving && pawn.pather.Destination.IsValid)
            {
                dist = pawn.Position.DistanceTo(pawn.pather.Destination.Cell);
            }
            else
            {
                dist = curJob.targetA.IsValid ? pawn.Position.DistanceTo(curJob.targetA.Cell) : 0f;
            }
        }

        // Why TryForceEatIfStuck did not retry, once per distinct reason
        // per pause - added 2026-10-02 so a silent non-retry is explainable.
        private void LogEatRetrySkipped(Pawn pawn, string reason)
        {
            // Section 33: Food cannot be served now, so Rest and Recreation may be.
            BlockNeed(pawn, true, ForceEatRetryTicks);
            if (!pausedForNeed.TryGetValue(pawn, out PauseInfo paused) || paused.earlyReturnReason == reason)
            {
                return;
            }

            paused.earlyReturnReason = reason;
            pausedForNeed[pawn] = paused;
            Logger.Message($"{pawn.LabelShort}: no forced-meal retry while serving Food (pause began on {paused.need}) - pawn is {reason}");
            ScreenNote(pawn, $"{pawn.LabelShort}: not sent to eat - {reason}");
        }

        // Found live 2026-09-26/27: a pawn paused by PauseForNeed for Rest
        // does not always get sent to bed once we let go, and nothing here
        // was retrying - Lady stood on Wait_MaintainPosture for about 19
        // minutes (22:41:14 to 23:00:38) after a Rest pause, where two
        // earlier Rest pauses the same session had resolved themselves in
        // under 4 and about 18 minutes. Decompiled RimWorld.JobGiver_GetRest
        // (Assembly-CSharp.dll via ilspycmd): its GetPriority returns 0
        // whenever the pawn's current TimeAssignment is Work, no matter how
        // low Rest actually is - only Sleep, or Anything/Joy/Meditate below
        // their own curLevel cutoffs, ever let it fire. That check has
        // nothing to do with how depleted the need is, and it sits entirely
        // in GetPriority - TryGiveJob itself has no timetable check at all.
        // So PauseForNeed correctly hands the pawn back to vanilla
        // (verified against EndCurrentJob/TryFindAndStartJob: no leftover
        // job, queue or assignment lock), but vanilla can decline to act on
        // it for as long as the schedule says Work, and the pawn just sits
        // on whatever JobGiver_Idle keeps re-issuing.
        //
        // Called by NeedMonitor every CheckIntervalTicks for a pawn already
        // paused, instead of skipping it outright. Bypasses GetPriority's
        // schedule gate by asking RestUtility for a bed directly - the same
        // call JobGiver_GetRest itself makes once its priority clears - and
        // issuing LayDown by hand if one exists. restThreshold already
        // exists specifically because a forced job overrides the schedule
        // once; this is the same override applied a second time, on the
        // vanilla side, once ours has already let go.
        // Ground-sleeping is deliberately NOT replicated here -
        // TryFindGroundSleepSpotFor is private and this is a bed-first
        // safety net, not a full reimplementation; a pawn with no bed still
        // gets vanilla's own normal retries.
        //
        // Review finding 2026-09-27, fixed same day: the first cut acted on
        // ANY current job every 60 ticks, which would have interrupted
        // eating, firefighting, being doctored, another mod's own sleep job
        // (Use Bedrolls), or an order the player gave by hand - breaking
        // section 16 ("his own orders always interrupt") and fighting
        // vanilla's own higher-priority needs. Two gates added: only acts
        // when the pawn is genuinely idle (no job, or one of the
        // JobDefOf.Wait*/GotoWander shapes JobSourcePatch already treats as
        // idle - verified against Assembly-CSharp.dll that these are the
        // real JobDefOf names) and not player-forced; and only retries at
        // most once per ForceRestRetryTicks, so a bed search no longer runs
        // every single check while paused.
        private const int ForceRestRetryTicks = 2500; // one in-game hour

        private static readonly HashSet<JobDef> IdleJobDefs = new HashSet<JobDef>
        {
            JobDefOf.Wait,
            JobDefOf.Wait_MaintainPosture,
            JobDefOf.Wait_Wander,
            JobDefOf.GotoWander
        };

        // Change C, 2026-10-02 (Nora, 21:22: Food 97%, Rest 30%, Recreation
        // 14% - the pause held by Recreation alone and nothing sent her to
        // it). Mirrors TryForceRestIfStuck: acts only on a genuinely idle
        // pawn, only once Food and Rest are satisfied and Recreation is
        // under its resume threshold, at most once per ForceJoyRetryTicks,
        // and writes the reason once per pause whenever it declines.
        //
        // The job comes from vanilla's own selection, RimWorld.
        // JobGiver_GetJoy, called through the public TryIssueJobPackage
        // (verified by reflection: GetJoy's protected TryGiveJob has no
        // timetable check at all - the timetable gate is only in the think
        // tree's priority node, which this call bypasses). The giver's own
        // joyGiverChances map is built in ResolveReferences, so a private
        // instance is resolved once. Be Lazy's Get Rec'd solves the same
        // problem by ranking JoyGiverDefs itself; the same two facts are
        // used here without referencing that mod.
        //
        // job.ignoreJoyTimeAssignment is set because JoyUtility.
        // JoyTickCheckEnd otherwise ends the job the moment the timetable
        // says Work. GiveJob's TryTakeOrderedJob sets playerForced, which is
        // how the job beats the timetable; the cost is that vanilla's
        // JobDriver_Reading, seeing playerForced, runs a fixed 5000 ticks
        // instead of stopping when Recreation is full. Accepted: the pause
        // resumes the sweep as soon as Recreation is satisfied and that
        // order's next job replaces the reading.
        private const int ForceJoyRetryTicks = 600;
        private static JobGiver_GetJoy joyGiver;

        public bool TryForceJoyIfStuck(Pawn pawn)
        {
            if (!pausedForNeed.TryGetValue(pawn, out PauseInfo paused))
            {
                return false;
            }

            if (NeedMonitor.JoySatisfied(pawn))
            {
                return false;
            }

            // Recreation is the low one but something else comes first.
            // Logged (change D) once per distinct reason per pause; the
            // behaviour is the same as before - nothing is sent.
            // Section 33: a need with no available job (blocked) does not
            // hold Recreation back.
            // 2026-11-25 (Q91.2): the need nearest a severe result goes first;
            // ties Food, Recreation, Rest (NeedMonitor.RankedUnmetNeeds).
            string rankedFirst = HigherRankedUnmet(pawn, paused, "Recreation");
            if (rankedFirst != null)
            {
                string firstWhy = $"Recreation is low but {rankedFirst} ranks ahead of it (nearer a severe result) and is not satisfied yet - {rankedFirst} comes first";
                if (paused.joyDeclineReason != firstWhy)
                {
                    paused.joyDeclineReason = firstWhy;
                    pausedForNeed[pawn] = paused;
                    Logger.Message($"{pawn.LabelShort}: no recreation job sent - {firstWhy} ({NeedMonitor.LevelsText(pawn)})");
                    ScreenNote(pawn, $"{pawn.LabelShort}: not sent to recreation - {firstWhy}");
                }

                return false;
            }

            Job curJob = pawn.jobs?.curJob;
            bool idle = curJob == null || (IdleJobDefs.Contains(curJob.def) && !curJob.playerForced);

            // 2026-10-04 (Jazzy: Food pause, Recreation 13% held it after the
            // meal, never sent to recreation). Same rule as the rest force,
            // order: "Not a nap, but the work yes." A pawn on ordinary work
            // is pulled off it and sent to recreation. A nap (LayDown), a
            // meal, joy, a player order, emergency work or any non-work job
            // is left alone.
            // UNLOCKED 2026-11-25 by order (Q91.3), re-test H1/H1.1/H1.2 (sections 57/60):
            // a nap this mod itself issued is not a player order, so Recreation
            // may interrupt it (section 60 c).
            // changed 2026-11-15 by order (Q56), re-test H1: IsOrdinaryWork now means any unprotected job.
            bool modNap = IsModIssuedNap(curJob);
            bool ordinaryWork = IsOrdinaryWork(pawn, curJob) || modNap;
            if (modNap)
            {
                NoteModNapCut(pawn, curJob, "Recreation");
            }
            if (!idle && !ordinaryWork)
            {
                // 2026-11-25: held behind a job it cannot cut; Rest and Food may go first.
                if (curJob != null && curJob.def != JobDefOf.LayDown && curJob.def != JobDefOf.Ingest && curJob.def.joyKind == null)
                {
                    paused.joyBlockedUntil = Find.TickManager.TicksGame + ForceJoyRetryTicks + 120;
                    pausedForNeed[pawn] = paused;
                }

                if (curJob != null && curJob.def != JobDefOf.Ingest && curJob.def != JobDefOf.LayDown
                    && curJob.def.joyKind == null && paused.joyBusyJob != curJob.def.defName)
                {
                    paused.joyBusyJob = curJob.def.defName;
                    pausedForNeed[pawn] = paused;
                    Logger.Message($"{pawn.LabelShort}: paused (began on {paused.need}), Recreation holds it but the pawn is on {DescribeJob(curJob)}"
                        + (curJob.playerForced ? " (player-forced)" : curJob.workGiverDef != null ? $" (emergency work, {curJob.workGiverDef.defName})" : " (not a work job)")
                        + $" - not interrupting (now: {NeedMonitor.LevelsText(pawn)})");
                }
                // UNLOCKED 2026-11-25 by order (Q91.3), re-test H1/H1.1/H1.2: only a nap this
                // mod did not issue (a player's, vanilla's) is still left alone here.
                else if (curJob != null && curJob.def == JobDefOf.LayDown && paused.joyBusyJob != curJob.def.defName)
                {
                    paused.joyBusyJob = curJob.def.defName;
                    pausedForNeed[pawn] = paused;
                    Logger.Message($"{pawn.LabelShort}: paused (began on {paused.need}), Recreation holds it but the pawn is resting ({curJob.def.defName}) - not interrupting a nap (now: {NeedMonitor.LevelsText(pawn)})");
                }

                return false;
            }

            // A pause that started on another need checks at once the first
            // time Recreation holds it, then every ForceJoyRetryTicks; its
            // own timer is separate because lastForceCheckTick starts at the
            // pause's start. A Recreation pause keeps the old timer.
            bool joyStart = paused.need.StartsWith("Recreation");
            int now = Find.TickManager.TicksGame;
            int lastCheck = joyStart ? paused.lastForceCheckTick : paused.joyHeldCheckTick;
            if (lastCheck != 0 && now - lastCheck < ForceJoyRetryTicks)
            {
                return false;
            }

            paused.lastForceCheckTick = now;
            paused.joyHeldCheckTick = now;
            pausedForNeed[pawn] = paused;

            string decline = null;
            if (pawn.needs?.joy == null) decline = "has no recreation need";
            else if (pawn.Downed) decline = "downed";
            else if (pawn.Drafted) decline = "drafted";
            else if (pawn.InMentalState) decline = "in a mental state";
            else if (pawn.IsWildMan()) decline = "a wild man";
            else if (pawn.roping != null && pawn.roping.IsRoped) decline = "roped";
            else
            {
                Lord lord = pawn.GetLord();
                if (lord != null && lord.CurLordToil != null && !lord.CurLordToil.AllowSatisfyLongNeeds)
                {
                    decline = $"under a lord whose current duty ({lord.CurLordToil.GetType().Name}) does not allow satisfying long needs";
                }
            }

            Job joyJob = null;
            if (decline == null)
            {
                if (joyGiver == null)
                {
                    joyGiver = new JobGiver_GetJoy();
                    joyGiver.ResolveReferences();
                }

                joyJob = joyGiver.TryIssueJobPackage(pawn, default(JobIssueParams)).Job;
                if (joyJob == null)
                {
                    decline = $"vanilla's recreation giver found no job ({NeedMonitor.LevelsText(pawn)})";
                }
            }

            if (joyJob == null)
            {
                // 2026-11-25: no recreation job now, so a lower-ranked need may go first.
                paused.joyBlockedUntil = now + ForceJoyRetryTicks + 120;
                pausedForNeed[pawn] = paused;
                if (paused.joyDeclineReason != decline)
                {
                    paused.joyDeclineReason = decline;
                    pausedForNeed[pawn] = paused;
                    Logger.Message($"{pawn.LabelShort}: paused and held by Recreation, but no recreation job sent - {decline}");
                    ScreenNote(pawn, $"{pawn.LabelShort}: not sent to recreation - {decline}");
                }

                return false;
            }

            joyJob.ignoreJoyTimeAssignment = true;
            // UNLOCKED 2026-11-25 by order (Q91.3), re-test H1/H1.1/H1.2.
            string joyInterrupted = idle ? "" : $" (pausing {DescribeJob(curJob)}, given back after)";
            ourJob[pawn] = joyJob;
            GiveNeedJob(pawn, joyJob, "forced recreation");
            NoteOwnNeedJob(pawn, joyJob);
            Logger.Message($"{pawn.LabelShort}: paused and held by Recreation with nothing from vanilla - sent to {joyJob.def.defName} ({NeedMonitor.LevelsText(pawn)})" + joyInterrupted);
            return true;
        }

        // Section 34 item 4.6 (ordered 2026-10-25): mood at or below the mood
        // setting (plus the 5 point resume margin while paused) sends the
        // pawn to recreation, so a break is avoided and work time maximised.
        // Runs after Food, Rest and Recreation itself (when Recreation is
        // low TryForceJoyIfStuck serves it). Same job as the recreation
        // step: vanilla's JobGiver_GetJoy via FindVanillaJoyJob. Interrupts
        // ordinary work only - never a nap, a meal, a player-forced or an
        // emergency job, and nothing while the pawn is on the job this pause
        // already issued. Separate method: TryForceJoyIfStuck is locked.
        public bool TryForceMoodIfStuck(Pawn pawn)
        {
            if (!pausedForNeed.TryGetValue(pawn, out PauseInfo paused))
            {
                return false;
            }

            // Section 36 (2026-11-01, "fix it."): Food or Rest low and not
            // served for StuckNeedTicks is "stuck"; the long-stuck case is
            // logged (throttled) and, when mood is at the setting, recreation
            // is sent as an emergency instead of waiting behind them.
            bool stuck = NoteUnservedNeeds(pawn);
            paused = pausedForNeed[pawn];
            bool moodEmergency = stuck && !NeedMonitor.MoodSatisfied(pawn);

            if (NeedMonitor.MoodSatisfied(pawn) || (!NeedMonitor.JoySatisfied(pawn) && !moodEmergency))
            {
                return false;
            }

            // 2026-11-25 (Q76.5c): Mood is inside the buffer but recreation is
            // full enough that it cannot help, and Food and Rest are served: the
            // order stays paused and the pawn is left to vanilla. NeedMonitor.
            // NoteMoodFutileForOrder writes the one line per episode.
            if (!NeedMonitor.RecreationCanHelpMood(pawn))
            {
                return false;
            }

            bool foodFirst = !NeedMonitor.FoodSatisfied(pawn) && !FoodBlocked(paused);
            bool restFirst = !NeedMonitor.RestSatisfied(pawn) && !RestBlocked(paused);
            if ((foodFirst || restFirst) && !moodEmergency)
            {
                return false;
            }

            Job curJob = pawn.jobs?.curJob;
            bool idle = curJob == null || (IdleJobDefs.Contains(curJob.def) && !curJob.playerForced);
            // Section 36 item 3: in a mood emergency only a meal, nap,
            // recreation or emergency work holds the pawn; any other job
            // (unstamped, a vanilla Goto, a queued Clean) is interrupted.
            // 2026-11-15 by order ("Hungry pawn below 10% should go eat. Pause other jobs."): an order pawn is
            // interrupted off any job except a need job or emergency work, emergency or not.
            bool holdsPawn = !idle && IsProtectedFromNeedInterrupt(curJob, pawn); // 2026-11-15 (Q56): protected jobs only; 2026-11-25 emergency cap
            if (holdsPawn)
            {
                if (paused.moodBusyJob != curJob.def.defName)
                {
                    paused.moodBusyJob = curJob.def.defName;
                    pausedForNeed[pawn] = paused;
                    Logger.Message($"{pawn.LabelShort}: paused, Mood is at or below the mood setting but the pawn is on {DescribeJob(curJob)} - not interrupting (now: {NeedMonitor.LevelsText(pawn)})");
                }

                return false;
            }

            int now = Find.TickManager.TicksGame;
            if (paused.moodCheckTick != 0 && now - paused.moodCheckTick < ForceJoyRetryTicks)
            {
                return false;
            }

            paused.moodCheckTick = now;
            pausedForNeed[pawn] = paused;

            string decline = null;
            if (pawn.needs?.joy == null) decline = "has no recreation need";
            else if (pawn.Downed) decline = "downed";
            else if (pawn.Drafted) decline = "drafted";
            else if (pawn.InMentalState) decline = "in a mental state";
            else if (pawn.IsWildMan()) decline = "a wild man";
            else if (pawn.roping != null && pawn.roping.IsRoped) decline = "roped";
            else
            {
                Lord lord = pawn.GetLord();
                if (lord != null && lord.CurLordToil != null && !lord.CurLordToil.AllowSatisfyLongNeeds)
                {
                    decline = $"under a lord whose current duty ({lord.CurLordToil.GetType().Name}) does not allow satisfying long needs";
                }
            }

            Job joyJob = decline == null ? FindVanillaJoyJob(pawn) : null;
            if (decline == null && joyJob == null)
            {
                decline = "vanilla's recreation giver found no job";
            }

            if (joyJob == null)
            {
                if (paused.moodDeclineReason != decline)
                {
                    paused.moodDeclineReason = decline;
                    pausedForNeed[pawn] = paused;
                    Logger.Message($"{pawn.LabelShort}: paused and Mood is at or below the mood setting, but no recreation job sent - {decline} ({NeedMonitor.LevelsText(pawn)})");
                }

                return false;
            }

            string interrupted = idle ? "" : $" (interrupting {DescribeJob(curJob)})";
            string emergency = moodEmergency && (foodFirst || restFirst) ? " as an EMERGENCY - Food or Rest could not be served for a long time" : "";
            ourJob[pawn] = joyJob;
            GiveNeedJob(pawn, joyJob, "forced recreation for mood");
            NoteOwnNeedJob(pawn, joyJob);
            Logger.Message($"{pawn.LabelShort}: Mood is at or below its mood line ({NeedMonitor.EffectiveMoodThreshold(pawn, 0f):P0} = major break line + buffer) - sent to {joyJob.def.defName} to avoid a break{emergency} ({NeedMonitor.LevelsText(pawn)})" + interrupted);
            return true;
        }

        // Q63 (2026-12-10): a meal (Ingest of a non-drug), lying down, or any
        // job with JobDef.joyKind set (every vanilla recreation job).
        private static bool IsVanillaNeedJob(Job job)
        {
            return job?.def != null
                && ((job.def == JobDefOf.Ingest && !(job.targetA.Thing?.def?.IsDrug ?? false)) || job.def == JobDefOf.LayDown || job.def.joyKind != null);
        }

        private static bool IsNeedOrEmergencyJob(Job job)
        {
            return job?.def != null
                && ((job.def == JobDefOf.Ingest && !(job.targetA.Thing?.def?.IsDrug ?? false)) || job.def == JobDefOf.LayDown || job.def.joyKind != null
                    || (job.workGiverDef != null && job.workGiverDef.emergency));
        }

        // Section 36 (2026-11-01). Food or Rest low, not blocked, and the pawn
        // not on a need job this pause issued: the clock starts. When it has
        // run StuckNeedTicks, returns true and writes one line per
        // StuckNeedTicks naming the job in the way and who gave it, so a
        // starving paused pawn is visible in the log. Guess: 2500 ticks
        // (one game hour).
        private const int StuckNeedTicks = 2500;

        private bool NoteUnservedNeeds(Pawn pawn)
        {
            if (!pausedForNeed.TryGetValue(pawn, out PauseInfo paused))
            {
                return false;
            }

            bool foodLow = !NeedMonitor.FoodSatisfied(pawn);
            bool restLow = !NeedMonitor.RestSatisfied(pawn);
            Job curJob = pawn.jobs?.curJob;
            bool onOwnNeedJob = curJob != null && paused.hasNeedJob && IsOwnNeedJob(paused, curJob);
            // 2026-12-10 (Q63, answered yes): a vanilla job that serves the low
            // need holds the warning - a meal for Food, lying down for Rest.
            // Only Food and Rest start this clock (Recreation and Mood do not),
            // so a joy job needs no case here. The Food/Mood WARN itself is
            // WarnIfFoodStuck, held there for eat, sleep and recreation jobs.
            if (curJob?.def != null)
            {
                if (foodLow && curJob.def == JobDefOf.Ingest && !(curJob.targetA.Thing?.def?.IsDrug ?? false)) foodLow = false;
                if (restLow && curJob.def == JobDefOf.LayDown) restLow = false;
            }

            if ((!foodLow && !restLow) || onOwnNeedJob)
            {
                if (paused.unservedSinceTick != 0)
                {
                    paused.unservedSinceTick = 0;
                    pausedForNeed[pawn] = paused;
                }

                return false;
            }

            int now = Find.TickManager.TicksGame;
            if (paused.unservedSinceTick == 0)
            {
                paused.unservedSinceTick = now;
                pausedForNeed[pawn] = paused;
                return false;
            }

            if (now - paused.unservedSinceTick < StuckNeedTicks)
            {
                return false;
            }

            if (paused.unservedLogTick == 0 || now - paused.unservedLogTick >= StuckNeedTicks)
            {
                paused.unservedLogTick = now;
                pausedForNeed[pawn] = paused;
                string giver = curJob?.workGiverDef != null ? curJob.workGiverDef.defName : "none";
                Logger.Message($"{pawn.LabelShort}: paused (began on {paused.need}) and {NeedMonitor.UnsatisfiedNeedsText(pawn)} not served for {(now - paused.unservedSinceTick) / (float)StuckNeedTicks:0.0} game hours - blocked by {DescribeJob(curJob)} (work giver {giver}, from {(curJob == null ? "no job" : DescribeJobSource(curJob))}{(curJob != null && curJob.playerForced ? ", player-forced" : "")}{(IsOwnOrderStep(pawn, curJob) ? ", a step of this pawn's own order" : "")}) ({NeedMonitor.LevelsText(pawn)})");
            }

            return true;
        }

        // Change E, 2026-10-02 ("make the mod print that error to screen"):
        // the same text as the log line, short, on RimWorld's message feed
        // with the pawn as the look target so a click jumps to it. Verified
        // by reflection: Verse.Messages.Message(string, LookTargets,
        // MessageTypeDef, bool historical); a Pawn converts to LookTargets
        // (NameAndSkip in LoopGizmoPatch already passes one). Always called
        // beside a log line that is itself throttled to once per distinct
        // reason per pause, so the screen is not spammed. The log line stays.
        private static void ScreenNote(Pawn pawn, string text)
        {
            Messages.Message(text, pawn, MessageTypeDefOf.CautionInput, false);
        }

        private void LogRestSkipped(Pawn pawn, string reason, string shortReason = null)
        {
            // Section 33: Rest cannot be served now, so Recreation may be.
            BlockNeed(pawn, false, ForceRestRetryTicks);
            if (!pausedForNeed.TryGetValue(pawn, out PauseInfo paused) || paused.restDeclineReason == reason)
            {
                return;
            }

            paused.restDeclineReason = reason;
            pausedForNeed[pawn] = paused;
            Logger.Message($"{pawn.LabelShort}: no forced rest while paused - pawn is {reason} ({NeedMonitor.LevelsText(pawn)})");
            ScreenNote(pawn, $"{pawn.LabelShort}: not sent to bed - {shortReason ?? reason}");
        }

        // 2026-10-04: shared by the rest and recreation forces. Ordinary
        // vanilla work = a job that is not player-forced and came from a
        // non-emergency WorkGiver (Job.workGiverDef is set by JobGiver_Work).
        // Eating, sleeping, joy, lord duties, player orders and emergency
        // work (firefighting, doctoring, rescue) are not.
        // LOCKED (dnbl H1.1) - passed 5x in play 2026-10-05; do not change without the user's explicit order.
        // Whole method IsOrdinaryWork.
        // Changed 2026-11-01 by the user's order "fix it." (section 36; kangaroo
        // sat on the order's own queued Clean, judged "not a work job", and
        // starved). Added the pawn and a second way to qualify: the job is one
        // this mod handed out for the pawn's active sweep order (GiveJob
        // records it, IsModIssued) and is not a meal, nap, recreation or
        // emergency job. H1 must be re-tested.
        // Changed 2026-11-15 by the user's order "56 pause any job." (Q56):
        // changed 2026-11-15 by order (Q56), re-test H1. Any job that is not
        // protected (IsProtectedFromNeedInterrupt: emergencies, firefighting,
        // doctoring, combat, self-preservation, the vanilla need jobs) now
        // counts, so TakeInventory, Clean and the like are paused too; the
        // job is kept and given back (GiveNeedJob). Everything below the
        // early return is the previous test, kept for reference.
        // UNLOCKED 2026-11-25 by order (Q91.3), re-test H1/H1.1/H1.2: the test now
        // uses the pawn-aware IsProtectedFromNeedInterrupt (emergency cap, Q91.1).
        private bool IsOrdinaryWork(Pawn pawn, Job job)
        {
            if (job == null)
            {
                return false;
            }

            if (!IsProtectedFromNeedInterrupt(job, pawn))
            {
                return true;
            }

            if (!job.playerForced && job.workGiverDef != null && !job.workGiverDef.emergency)
            {
                return true;
            }

            return IsOwnOrderStep(pawn, job);
        }

        // Section 36: a step of the pawn's own sweep order. GiveJob stamps
        // every job it hands out, including one appended behind the current
        // job and started later from the queue by ThinkNode_QueuedJob (the
        // Job object is the same), so a Clean with no workGiverDef still
        // matches. Needs jobs (meal, nap, recreation) and emergency work are
        // excluded; a right-click order is not stamped, so it never matches.
        private bool IsOwnOrderStep(Pawn pawn, Job job)
        {
            return job?.def != null
                && activeSweeps.ContainsKey(pawn)
                && IsModIssued(job)
                && job.def != JobDefOf.Ingest
                && job.def != JobDefOf.LayDown
                && job.def.joyKind == null
                && !(job.workGiverDef != null && job.workGiverDef.emergency);
        }

        public bool TryForceRestIfStuck(Pawn pawn)
        {
            if (!pausedForNeed.TryGetValue(pawn, out PauseInfo paused))
            {
                return false;
            }

            // Change B, 2026-10-02 (Monkey: a Food pause, Food satisfied by
            // the meal, Rest what still held the pause - and this method
            // only ever acted on a pause that STARTED on Rest). Acts now on
            // a Rest pause as before, and also on any other pause once Rest
            // is the need under its resume threshold and Food is not (a
            // hungry pawn is fed first, by the forced-meal path). When only
            // Recreation or mood holds the pause the pawn is left to
            // vanilla, with one line per pause saying so.
            // Section 33 (2026-10-25, ordered "Fix it" over the lock): Rest is
            // served whenever it is at or below its threshold and Food is
            // either satisfied or has no available meal (blocked), whichever
            // need began the pause. Nothing is sent while Rest is above it.
            bool restStart = paused.need.StartsWith("Rest");
            bool restHolds = !NeedMonitor.RestSatisfied(pawn);
            bool foodOk = NeedMonitor.FoodSatisfied(pawn);
            // 2026-11-25 (Q91.2): Rest waits only for a need ranked ahead of it that has a job.
            string restYield = restHolds ? HigherRankedUnmet(pawn, paused, "Rest") : null;
            bool restTurn = restHolds && restYield == null;
            bool otherNeedCase = !restStart && restTurn;
            if (restYield != null && paused.restYieldLogged != restYield)
            {
                paused.restYieldLogged = restYield;
                pausedForNeed[pawn] = paused;
                Logger.Message($"{pawn.LabelShort}: Rest is low but {restYield} ranks ahead of it (nearer a severe result) - serving {restYield} first (rule: Q91.2, {NeedMonitor.LevelsText(pawn)})");
            }

            if (!restTurn)
            {
                if (foodOk && !restHolds && NeedMonitor.JoySatisfied(pawn) && !paused.otherNeedLogged)
                {
                    string held = NeedMonitor.UnsatisfiedNeedsText(pawn);
                    if (held.Length > 0)
                    {
                        paused.otherNeedLogged = true;
                        pausedForNeed[pawn] = paused;
                        Logger.Message($"{pawn.LabelShort}: paused for {paused.need}; Food, Rest and Recreation are above their thresholds and only {held} is still low; it is not sent to bed for it - the mood step sends it to recreation instead");
                    }
                }

                return false;
            }

            // Only act on a genuinely idle pawn - never a job the player
            // gave by hand (section 16), never anything else vanilla or
            // another mod is already running for it (eating, doctoring,
            // firefighting, Use Bedrolls' own sleep job).
            Job curJob = pawn.jobs?.curJob;
            bool idle = curJob == null || (IdleJobDefs.Contains(curJob.def) && !curJob.playerForced);

            // 2026-10-04 (Van, 23:27-23:29): once Food was satisfied the pause
            // was held by Rest alone, but vanilla's think tree hands a pawn
            // an ordinary work job (JobGiver_Work sets Job.workGiverDef -
            // verified in the decompile) in the same tick it would otherwise
            // idle, so the pawn was never sampled idle here and was never
            // sent to bed - the timetable said Work, so JobGiver_GetRest
            // declined. For the case where Rest is what holds the pause, a
            // non-forced job from an ordinary (non-emergency) WorkGiver
            // counts as interruptible too. Firefighting, doctoring and
            // rescue are emergency WorkGivers and are left alone, as is
            // anything the player ordered and anything that is not a work
            // job at all (eating, sleeping, joy, a lord's duty).
            // UNLOCKED 2026-11-25 by order (Q91.3), re-test H1/H1.1/H1.2.
            // changed 2026-11-15 by order (Q56), re-test H1: IsOrdinaryWork now means any unprotected job.
            // changed 2026-11-16 by order "Fix code H1.1.", re-test H1.1: an Ingest job that
            // CheckIngestStall has already judged stalled (same job id as ingestLoggedId, which
            // it clears again on real progress) also counts as interruptible, so Rest is no
            // longer left unserved behind a meal that is going nowhere. A healthy Ingest is
            // still protected.
            bool ordinaryJob = IsOrdinaryWork(pawn, curJob);
            bool stalledIngest = !ordinaryJob && IngestJudgedStalled(pawn, curJob, paused);
            bool ordinaryWork = ordinaryJob || stalledIngest;
            if (!idle && !ordinaryWork)
            {
                // 2026-11-25: held behind a job it cannot cut; Food and Recreation may go first.
                if (curJob != null && curJob.def != JobDefOf.LayDown && curJob.def != JobDefOf.Ingest && curJob.def.joyKind == null)
                {
                    paused.restBlockedUntil = Find.TickManager.TicksGame + ForceRestRetryTicks + 120;
                    pausedForNeed[pawn] = paused;
                }

                if (curJob != null && curJob.def != JobDefOf.LayDown
                    && curJob.def.joyKind == null && paused.restBusyJob != curJob.def.defName)
                {
                    paused.restBusyJob = curJob.def.defName;
                    pausedForNeed[pawn] = paused;
                    Logger.Message($"{pawn.LabelShort}: paused (began on {paused.need}), Rest holds it but the pawn is on {DescribeJob(curJob)}"
                        + (curJob.def == JobDefOf.Ingest ? " (protected job: a meal not judged stalled)" : curJob.playerForced ? " (player-forced)" : curJob.workGiverDef != null ? $" (emergency work, {curJob.workGiverDef.defName})" : " (not a work job)")
                        + $" - not interrupting (now: {NeedMonitor.LevelsText(pawn)})");
                }
                return false;
            }

            int now = Find.TickManager.TicksGame;
            int lastCheck = restStart ? paused.lastForceCheckTick : paused.restHeldCheckTick;
            if (lastCheck != 0 && now - lastCheck < ForceRestRetryTicks)
            {
                return false;
            }

            paused.lastForceCheckTick = now;
            paused.restHeldCheckTick = now;
            pausedForNeed[pawn] = paused;

            // Change D, 2026-10-02: each of these returns used to be silent
            // (koala, Rest 7%, a fire sweep: attempted at 22:27:38 and left
            // no reason). Same once-per-distinct-reason-per-pause pattern as
            // LogEatRetrySkipped. Behaviour is unchanged.
            if (pawn.needs?.rest == null)
            {
                LogRestSkipped(pawn, "has no rest need");
                return false;
            }

            if (RestUtility.DisturbancePreventsLyingDown(pawn))
            {
                LogRestSkipped(pawn, "RestUtility.DisturbancePreventsLyingDown is true (something nearby - a fire or a hostile - stops it lying down)", "something nearby (a fire or a hostile) stops it lying down");
                return false;
            }

            Lord lord = pawn.GetLord();
            if (lord != null && lord.CurLordToil != null && !lord.CurLordToil.AllowRestingInBed)
            {
                LogRestSkipped(pawn, $"under a lord whose current duty ({lord.CurLordToil.GetType().Name}) does not allow resting in bed");
                return false;
            }

            if (pawn.IsWildMan() || (pawn.InMentalState && !pawn.MentalState.AllowRestingInBed))
            {
                LogRestSkipped(pawn, pawn.IsWildMan() ? "a wild man" : "in a mental state that does not allow resting in bed");
                return false;
            }

            if (pawn.roping != null && pawn.roping.IsRoped)
            {
                LogRestSkipped(pawn, "roped");
                return false;
            }

            Building_Bed bed = RestUtility.FindBedFor(pawn);
            if (bed == null)
            {
                // Section 33: no bed must not hold up Recreation.
                BlockNeed(pawn, false, ForceRestRetryTicks);
                paused = pausedForNeed[pawn];
                if (!paused.declineLogged)
                {
                    paused.declineLogged = true;
                    pausedForNeed[pawn] = paused;
                    Logger.Message($"{pawn.LabelShort}: still idle and paused for {paused.need} but no bed available - leaving vanilla to keep trying");
                }
                return false;
            }

            // Recorded before GiveJob - same fault as TryForceEatNow, found
            // in review 2026-09-27: GiveJob's TryTakeOrderedJob always sets
            // Job.playerForced, so without this, TryReportForeignJob's
            // periodic poll reads the forced LayDown as a foreign order and
            // ends the sweep.
            // UNLOCKED 2026-11-25 by order (Q91.3), re-test H1/H1.1/H1.2.
            string interrupted = idle ? "" : stalledIngest ? $" (interrupting {DescribeJob(curJob)}, judged stalled; a meal is not given back)" : $" (pausing {DescribeJob(curJob)}, given back after)";
            Job layDown = JobMaker.MakeJob(JobDefOf.LayDown, bed);
            ourJob[pawn] = layDown;
            GiveNeedJob(pawn, layDown, "forced rest");
            NoteOwnNeedJob(pawn, layDown);
            Logger.Message($"{pawn.LabelShort}: still paused for {paused.need} with no rest job from vanilla - forced LayDown at {bed.LabelShort}"
                + (otherNeedCase ? $" (the pause started on another need; Rest is what holds it now - {NeedMonitor.LevelsText(pawn)})" : "")
                + interrupted);
            return true;
        }

        // Entry point from FloatMenuPatch. eligible pawns only - caller has
        // already run them through PawnValidator. Workstation WorkGivers
        // (WorkGiver_DoBill) get single-pawn best-of selection per
        // architecture doc 2; everything else fans the group out across
        // targets found within sweepRadius of clickedTarget.
        //
        // queueOrder is the queue-order key (shift) state at the moment of
        // the click, read by the caller inside its own FloatMenuOption
        // action - KeyBindingDefOf.QueueOrder.IsDownEvent only answers
        // correctly inside a live GUI event, which no longer exists by the
        // time a call reaches this deep. Section 16, settled 2026-09-20.
        public void BeginSweep(List<Pawn> eligiblePawns, LocalTargetInfo clickedTarget, WorkGiverDef workGiverDef, bool queueOrder)
        {
            if (map == null || eligiblePawns == null || eligiblePawns.Count == 0)
            {
                return;
            }

            // Group rule, ordered 2026-11-15 (architecture section 9 and its
            // 2026-11-15 addendum): in a group order a pawn who cannot move or is
            // close to a mental break is dropped and the rest take the order.
            // Corrected 2026-11-19: sleepers are NOT dropped, the order wakes them.
            // The menu already filters; this repeats it at the click because a
            // pawn can fall asleep while the menu is open. One log line per
            // order names who was dropped and why.
            if (eligiblePawns.Count > 1)
            {
                var able = new List<Pawn>();
                var droppedText = new List<string>();
                foreach (Pawn p in eligiblePawns)
                {
                    string block = null;
                    try { block = PawnValidator.GroupOrderBlock(p); }
                    catch (Exception ex) { GroupOrderPawnExceptionCaught(p, workGiverDef?.defName ?? "?", ex); block = "could not be checked"; }
                    if (block == null) { able.Add(p); }
                    else { droppedText.Add(p.LabelShort + " " + block); }
                }
                if (droppedText.Count > 0)
                {
                    Logger.Message($"BeginSweep {workGiverDef?.defName}: {able.Count} of {eligiblePawns.Count} pawns take the order, left out: {string.Join(", ", droppedText.ToArray())}");
                    eligiblePawns = able;
                    if (able.Count == 0)
                    {
                        return;
                    }
                }
            }

            // No PUAH redirect here any more (dnbl-architecture.md section
            // 18, decision 6) - DNBL stuffs inventory itself now, for a
            // general haul order same as any other, via
            // Patches/HaulInterceptPatch.cs postfixing the vanilla
            // HaulAIUtility methods this order's own WorkGiver calls.

            if (!(workGiverDef?.Worker is WorkGiver_Scanner scanner))
            {
                return;
            }

            // A bench and a scanner are each one station worked by one pawn,
            // so they take the workstation path rather than fanning a group
            // out across a radius. What differs is only the ending: a bench
            // runs out of bills, a scanner finds something. See ScannerCompat.
            if (scanner is WorkGiver_DoBill || ScannerCompat.IsScannerWork(workGiverDef))
            {
                BeginWorkstationSweep(eligiblePawns, clickedTarget.Thing, workGiverDef, scanner, queueOrder);
            }
            else if (VehicleCompat.IsPersistentTargetWork(workGiverDef))
            {
                // Same "keep coming back to this one thing" shape, but this
                // one takes the whole selection - see the method comment.
                BeginPersistentTargetSweep(eligiblePawns, clickedTarget.Thing, workGiverDef, scanner, queueOrder);
            }
            else
            {
                // Derived here rather than passed in: the clicked Thing is
                // the only place the player's actual order is recorded, and
                // this is the last point that still has it. Null for every
                // sweep that needs no narrowing.
                BeginAreaSweep(eligiblePawns, clickedTarget.Cell, workGiverDef, scanner,
                    PlantCompat.FilterFor(clickedTarget.Thing), PlantCompat.LabelFor(clickedTarget.Thing), queueOrder);
            }
        }

        // The routing rule above, asked as a question, because FloatMenuPatch
        // needs the same answer before it offers a radius probe: a
        // persistent-target order is one Thing, so a probe that hands back a
        // cell would build a menu entry that quietly does nothing.
        public static bool UsesPersistentTarget(WorkGiverDef def)
        {
            if (def == null || !(def.Worker is WorkGiver_Scanner scanner))
            {
                return false;
            }

            return scanner is WorkGiver_DoBill
                || ScannerCompat.IsScannerWork(def)
                || VehicleCompat.IsPersistentTargetWork(def);
        }

        // Vehicle packing, and anything else built on Vehicle Framework's
        // WorkGiver_CarryToVehicle. Structurally a workstation order - one
        // target, re-asked until it stops answering - with one deliberate
        // difference: the whole selection joins it, where a bench takes the
        // single best-ranked pawn.
        //
        // That difference is safe here and is not safe for a bench. Vehicle
        // Framework reserves per *item* inside FindThingToPack, and
        // CountLeftToPack subtracts what teammates are already carrying, so
        // parallel haulers divide the cargo between them instead of racing
        // for it. A bill, by contrast, is one pawn's job by design
        // (architecture doc section 2).
        //
        // The pawns share one SweepOrder, exactly as an area sweep does. Its
        // pool stays empty and unread; per-pawn retry and failure counts live
        // in SweepManager's own dictionaries, so one pawn giving up does not
        // touch the others.
        // Order 4.1, 2026-10-06 (dnbl-architecture.md section 23). A pawn whose
        // pack is nearly full of things that are not this order's cargo is
        // refused every stuffing trip ("would overencumber"), and used to be
        // handed the same job again and again (Barna, 2026-10-06 23:05-23:18).
        // Returns true when the pawn is too full to load a vehicle; the caller
        // then keeps it out of the order. Logs why and shows one on-screen
        // message. Called only where the pawn is about to join or continue a
        // vehicle order, and the pawn leaves the order straight after, so it
        // fires once per pawn per order.
        private static bool IsTooFullToLoad(Pawn pawn, WorkGiverDef workGiverDef, Thing target)
        {
            if (!DoNotBeLazyMod.Settings.stuffFirstHauling || pawn == null || target == null
                || !VehicleCompat.IsPersistentTargetWork(workGiverDef))
            {
                return false;
            }

            float percent = JobDriver_StuffAndHaul.NonCargoEncumbrance(pawn, out string heaviest);
            if (percent < DoNotBeLazyMod.Settings.tooFullThreshold)
            {
                return false;
            }

            Logger.Message($"{pawn.LabelShort}: too full of its own items to load {target.LabelShort} ({percent:P0} of capacity is not this order's cargo; heaviest: {heaviest}) - dropped from the {workGiverDef.defName} order, the rest of the group continues");
            // its pack is full of leftovers: have them delivered (section 25)
            LeftoverCargo.MarkDue(pawn);
            Messages.Message($"{pawn.LabelShort} is too full of {FirstHeaviestLabel(pawn)} to load {target.LabelShort} - dropped from the order",
                pawn, MessageTypeDefOf.CautionInput, false);
            return true;
        }

        // Label of the single heaviest non-cargo stack, for the on-screen text.
        private static string FirstHeaviestLabel(Pawn pawn)
        {
            CompDnblCargo cargoComp = pawn.GetComp<CompDnblCargo>();
            Thing top = null;
            float topMass = -1f;
            foreach (Thing held in pawn.inventory.innerContainer)
            {
                if (cargoComp != null && cargoComp.IsCarrying(held))
                {
                    continue;
                }
                float mass = held.GetStatValue(StatDefOf.Mass) * held.stackCount;
                if (mass > topMass)
                {
                    top = held;
                    topMass = mass;
                }
            }
            return top != null ? top.LabelNoCount : "its own gear";
        }

        // Section 45. The nearest free item of another load-list entry that
        // is still short after other pawns' claims; null when none.
        private static Thing FindAlternativeCargo(Pawn pawn, Thing vehicle, Thing primary, out int share)
        {
            share = 0;
            object primaryKey = VehicleCompat.EntryKey(vehicle, primary);
            Thing best = null;
            int bestShare = 0;
            float bestDist = float.MaxValue;
            // still wanted less others' loads is the same for every stack of a line
            var leftByLine = new Dictionary<object, int>();
            foreach (ThingDef def in VehicleCompat.WantedDefs(vehicle))
            {
                foreach (Thing t in pawn.Map.listerThings.ThingsOfDef(def))
                {
                    if (t == primary || !t.Spawned || t.IsForbidden(pawn) || t.def.category != ThingCategory.Item)
                    {
                        continue;
                    }
                    // distance first, the count below walks the loading pawns
                    float dist = (t.Position - pawn.Position).LengthHorizontalSquared;
                    if (dist >= bestDist)
                    {
                        continue;
                    }
                    object key = VehicleCompat.EntryKey(vehicle, t);
                    if (key == null || key == primaryKey)
                    {
                        continue;
                    }
                    if (!leftByLine.TryGetValue(key, out int left))
                    {
                        left = VehicleCompat.StillWanted(vehicle, t, new Thing[0]) - VehicleCompat.OthersBringing(pawn, vehicle, key);
                        leftByLine[key] = left;
                    }
                    if (left <= 0 || !pawn.CanReserveAndReach(t, PathEndMode.ClosestTouch, Danger.Deadly)
                        || !JobDriver_StuffAndHaul.CanPickUpAtLeastOne(pawn, t)
                        || !JobDriver_StuffAndHaul.CanReserveItem(pawn, t)
                        || JobDriver_StuffAndHaul.IsZeroProgressSuppressed(pawn, t))
                    {
                        continue;
                    }
                    best = t;
                    bestShare = Math.Min(left, t.stackCount);
                    bestDist = dist;
                }
            }
            share = bestShare;
            return best;
        }

        // Stuff-first hauling and loading (dnbl-architecture.md section 18).
        // Wraps a persistent-target job in DNBL's own stuffing job
        // (Jobs/JobDriver_StuffAndHaul, fixed-destination mode) when the
        // order is vehicle-packing work, so one trip carries several items
        // instead of one - the original reported symptom. Called from both
        // the first job a pawn gets (below) and every resumed one
        // (AssignNextTask); returns the raw job untouched for a bench or
        // scanner order, and for a vehicle order whose target does not
        // expose a ThingOwner to deliver into (see the driver's own
        // comment on why that check cannot be verified against Vehicle
        // Framework's DLL directly).
        private Job WrapForVehicleStuffing(Pawn pawn, Job rawJob, WorkGiverDef workGiverDef, Thing persistentTarget)
        {
            VehicleClaims.LastRefusedByClaims = false;
            // Section 83: Vehicle Framework's count includes others' loads (with
            // Bot Buddies' postfix also DNBL claims), so a covered vehicle answers no job here
            // and must not drop the pawn from the order (section 45).
            if (rawJob == null && VehicleCompat.IsCargoLoadingWork(workGiverDef) && VehicleCompat.IsVehicle(persistentTarget))
            {
                VehicleClaims.LastRefusedByClaims = VehicleCompat.CoveredByOthers(pawn, persistentTarget);
            }
            // Kill switch, dnbl-architecture.md section 18. Cheapest check
            // first - a static bool read, before touching the job.
            if (!DoNotBeLazyMod.Settings.stuffFirstHauling)
            {
                return rawJob;
            }

            if (rawJob == null || !VehicleCompat.IsPersistentTargetWork(workGiverDef))
            {
                return rawJob;
            }

            if (!(rawJob.targetA.Thing is Thing primary) || primary == persistentTarget)
            {
                return rawJob;
            }

            if (persistentTarget.TryGetInnerInteractableThingOwner() == null)
            {
                Logger.Message($"BeginSweep {workGiverDef.defName} at {persistentTarget.LabelShort}: target exposes no ThingOwner, stuffing skipped for this trip");
                return rawJob;
            }

            // Fixed 2026-09-22 - the same shape of same-tick crash fixed in
            // HaulInterceptPatch and TransporterInterceptPatch
            // (dnbl-architecture.md section 18). Same guard, same shared
            // calculation as the driver's own PickUpToil: a pawn who can't
            // carry even one unit of the primary target keeps the vehicle's
            // own raw job instead.
            if (!JobDriver_StuffAndHaul.CanStuffPack(pawn))
            {
                return rawJob;
            }

            if (!JobDriver_StuffAndHaul.CanPickUpAtLeastOne(pawn, primary))
            {
                // Throttled 2026-09-24 (dnbl-architecture.md section 18) -
                // same per-evaluation spam as the other two substitution
                // points' overencumber line.
                JobDriver_StuffAndHaul.LogOverencumberSkipThrottled(pawn, primary,
                    $"BeginSweep {workGiverDef.defName} at {persistentTarget.LabelShort}: {primary.LabelCap} would overencumber {pawn.LabelShort} before even one unit, stuffing skipped for this trip");
                return rawJob;
            }

            // Fixed 2026-09-24, dnbl-architecture.md section 18 (defect 2 of
            // two, shared with HaulInterceptPatch and
            // TransporterInterceptPatch). Without this, a stuffing job built
            // for an item another pawn already holds fails its own
            // TryMakePreToilReservations the instant it starts, and the job
            // giver rebuilds this exact job every call until the item frees
            // up. Leave the vehicle's own raw job in place instead, same idea
            // as CanPickUpAtLeastOne above.
            if (!JobDriver_StuffAndHaul.CanReserveItem(pawn, primary))
            {
                JobDriver_StuffAndHaul.LogReserveSkipThrottled(pawn, primary,
                    $"BeginSweep {workGiverDef.defName} at {persistentTarget.LabelShort}: {primary.LabelCap} is already reserved, stuffing skipped for this trip");
                return rawJob;
            }

            // Independent backstop, in case some other path still produces
            // a zero-progress trip for this pawn/target pair.
            if (JobDriver_StuffAndHaul.IsZeroProgressSuppressed(pawn, primary))
            {
                return rawJob;
            }

            int handOutCount = rawJob.count > 0 ? rawJob.count : primary.stackCount;

            // Over-fetch fix, section 45: Vehicle Framework's count ignores
            // what other pawns' stuffing jobs already carry to this vehicle,
            // so 26 pawns were each handed a 25 stack for a 50 request. Cut
            // this pawn's share by the units others hold, refuse it when
            // nothing is left, and record its share as a claim.
            bool claimsApply = VehicleCompat.IsCargoLoadingWork(workGiverDef) && VehicleCompat.IsVehicle(persistentTarget);
            if (claimsApply)
            {
                int wanted = VehicleCompat.StillWanted(persistentTarget, primary, new Thing[0]);
                if (wanted >= 0)
                {
                    int others = VehicleCompat.OthersBringing(pawn, persistentTarget, VehicleCompat.EntryKey(persistentTarget, primary));
                    int share = wanted - others;
                    if (share <= 0)
                    {
                        bool coveredByOthers = others > 0;
                        // Others already carry what this entry asks for. Look
                        // for another item the vehicle still wants before
                        // giving up; the claim is only recorded when the job
                        // really starts (JobDriver_StuffAndHaul).
                        Thing other = FindAlternativeCargo(pawn, persistentTarget, primary, out int otherShare);
                        if (other == null)
                        {
                            // Only a real refusal by others' claims is exempt
                            // from the failure count; an entry at 0 or
                            // unmatched is an ordinary no-job try.
                            VehicleClaims.LastRefusedByClaims = coveredByOthers;
                            JobDriver_StuffAndHaul.LogReserveSkipThrottled(pawn, primary,
                                $"BeginSweep {workGiverDef.defName} at {persistentTarget.LabelShort}: no stuffing job for {pawn.LabelShort} - {persistentTarget.LabelShort} wants {wanted} {primary.def.label} and other pawns already carry {others}; nothing else it wants is free");
                            return null;
                        }
                        Logger.Message($"BeginSweep {workGiverDef.defName} at {persistentTarget.LabelShort}: other pawns already carry the {primary.def.label} it wants ({others}), {pawn.LabelShort} is sent for {other.def.label} instead");
                        primary = other;
                        handOutCount = otherShare;
                    }
                    else if (share < handOutCount)
                    {
                        Logger.Message($"BeginSweep {workGiverDef.defName} at {persistentTarget.LabelShort}: {pawn.LabelShort}'s share of {primary.def.label} cut from {handOutCount} to {share} ({persistentTarget.LabelShort} wants {wanted}, other pawns already carry {others})");
                        handOutCount = share;
                    }
                }
            }

            Job stuffJob = JobMaker.MakeJob(DnblJobDefOf.StuffAndHaul, primary, persistentTarget);
            stuffJob.count = handOutCount;
            stuffJob.haulMode = HaulMode.ToContainer; // signal to the driver: fixed-destination mode
            stuffJob.workGiverDef = workGiverDef;
            stuffJob.playerForced = rawJob.playerForced;

            PuahCompat.WarnIfCoexisting();
            Logger.Message($"BeginSweep {workGiverDef.defName} at {persistentTarget.LabelShort}: stuffing job created for {primary.LabelCap}");

            return stuffJob;
        }

        private void BeginPersistentTargetSweep(List<Pawn> eligiblePawns, Thing target, WorkGiverDef workGiverDef, WorkGiver_Scanner scanner, bool queueOrder)
        {
            if (target == null)
            {
                return;
            }

            var order = new SweepOrder(workGiverDef, new List<LocalTargetInfo>(), target);
            int joined = 0;
            int joinedPaused = 0;

            // architecture section 12 - pawns already on an order queue this
            // one instead of starting it
            int queued = 0, duplicates = 0, minAhead = int.MaxValue, maxAhead = 0;

            foreach (Pawn pawn in eligiblePawns)
            {
                // Wrapped per-pawn 2026-09-27 per user order: "Don't end all
                // pawn's activities because one pawn stopped." An exception
                // asking this pawn's own answer must not stop the rest of the
                // group from being asked - see GroupOrderPawnExceptionCaught.
                try
                {
                    // Asked one pawn at a time, and the order matters: each
                    // GiveJob below puts a job in flight that the NEXT
                    // JobOnThing call can see, through
                    // TransferableCountHauledByOthersForPacking. So a pawn who
                    // gets null here is usually being told the cargo is already
                    // spoken for, which is the right answer rather than a
                    // failure - they simply do not join.
                    //
                    // Every pawn answers for itself, so this already keeps the
                    // pawns who can and drops the ones who cannot - checked
                    // 2026-09-13 against that rule, architecture doc section 9.
                    // Order 4.1: a pawn full of its own items does not join.
                    if (IsTooFullToLoad(pawn, workGiverDef, target))
                    {
                        continue;
                    }

                    Job job = WrapForVehicleStuffing(pawn, scanner.JobOnThing(pawn, target, true), workGiverDef, target);
                    // Section 45: a pawn refused only because other pawns
                    // already carry what the vehicle wants still joins the
                    // order, with no first job; it is asked again later.
                    bool waitingOnClaims = job == null && VehicleClaims.LastRefusedByClaims;
                    if (job == null && !waitingOnClaims)
                    {
                        Logger.Message($"BeginSweep {workGiverDef.defName}: no job on {target.LabelShort} for {pawn.LabelShort}, not joining");
                        continue;
                    }

                    // A pawn already on an order is not handed this job: the
                    // order goes on its queue, and it is asked again when its
                    // turn comes. Its answer here could not see the jobs of the
                    // pawns starting in this same loop, which costs nothing for
                    // that reason. Section 12, decision 7. Unless queueOrder is
                    // false, in which case this pawn's active order is replaced
                    // instead - section 16.
                    if (!JoinOrQueue(pawn, order, queueOrder, out int ahead, out bool appendBehindCurrentJob))
                    {
                        if (ahead < 0)
                        {
                            duplicates++;
                        }
                        else
                        {
                            queued++;
                            minAhead = Math.Min(minAhead, ahead);
                            maxAhead = Math.Max(maxAhead, ahead);
                        }
                        continue;
                    }

                    // a fresh assignment always clears leftover pause and retry
                    // state from a previous order
                    DiscardHeldSteps(pawn);
                    pausedForNeed.Remove(pawn);
                    workstationRetryAt.Remove(pawn);
                    areaRetryAt.Remove(pawn);
                    areaRetries.Remove(pawn);
                    consecutiveFailures.Remove(pawn);
                    ClearUncountedState(pawn);
                    if (!appendBehindCurrentJob) ForgetOldMark(pawn);
                    activeSweeps[pawn] = order;
                    NoteOrderIssued(pawn, order);
                    joined++;

                    // 2026-11-07, section 8: a pawn below a need threshold
                    // joins paused, exactly as in an area sweep. The job is
                    // not handed out; AssignNextTask re-asks after the need
                    // is served.
                    string needNow = NeedMonitor.CriticalNeedLabelFor(pawn);
                    if (needNow != null)
                    {
                        PauseForNeed(pawn, needNow, false);
                        Logger.Message($"{pawn.LabelShort} joined the sweep paused: {needNow} ({workGiverDef.defName}) - left on its current job");
                        joinedPaused++;
                        continue;
                    }

                    if (waitingOnClaims)
                    {
                        // Q49, 2026-11-15, by order: a pawn on a player-forced job of
                        // its own is not interrupted. The job is recorded as the one
                        // the order waits on (section 35), so the takeover check in
                        // TryReportForeignJob skips it, and no retry clock is set
                        // (a retry would replace the forced job). Notify_JobEnded
                        // hands the order its first job when that job ends.
                        Job forcedNow = pawn.jobs?.curJob;
                        if (forcedNow != null && forcedNow.playerForced && !IsModIssued(forcedNow))
                        {
                            awaitingCurrentJob[pawn] = forcedNow;
                            Logger.Message($"BeginSweep {workGiverDef.defName} at {target.LabelShort}: {pawn.LabelShort} joined without a first job and is on a player-forced {DescribeJob(forcedNow)} from {DescribeJobSource(forcedNow)}; that job is not ended, the order waits for it to finish");
                            continue;
                        }

                        workstationRetryAt[pawn] = Find.TickManager.TicksGame + WorkstationRetryTicks;
                        Logger.Message($"BeginSweep {workGiverDef.defName} at {target.LabelShort}: {pawn.LabelShort} joined without a first job - other pawns already carry what {target.LabelShort} wants, it is asked again shortly");
                        continue;
                    }

                    Logger.Message($"BeginSweep {workGiverDef.defName} at {target.LabelShort}: {pawn.LabelShort} joined, first job {DescribeJob(job)}"
                        + (appendBehindCurrentJob ? $" - queued behind {pawn.LabelShort}'s current job, not interrupting it" : ""));
                    ourJob[pawn] = job;
                    GiveJob(pawn, job, appendBehindCurrentJob);
                    if (!appendBehindCurrentJob) ForgetOldMark(pawn); // the queue is wiped now
                }
                catch (Exception ex)
                {
                    GroupOrderPawnExceptionCaught(pawn, workGiverDef.defName, ex);
                }
            }

            if (joined == 0 && queued == 0 && duplicates == 0)
            {
                Logger.Message($"BeginSweep {workGiverDef.defName}: no job on {target.LabelShort} for any of {eligiblePawns.Count} pawns, no sweep started");
                return;
            }

            Logger.Message($"BeginSweep {workGiverDef.defName} at {target.LabelShort}: {joined} of {eligiblePawns.Count} pawns joined"
                + QueueSummary(queued, eligiblePawns.Count, minAhead, maxAhead, duplicates));

            if (joinedPaused > 0)
            {
                ShowNeedPauseMessage(new TargetInfo(target), workGiverDef, joinedPaused);
            }
        }

        // One message per order, shown and logged, when at least one pawn
        // joined it paused for a need. Text ordered 2026-09-12; applied to
        // bench and vehicle orders 2026-11-07 (section 8).
        private void ShowNeedPauseMessage(TargetInfo look, WorkGiverDef workGiverDef, int joinedPaused)
        {
            const string text = "Some pawns are too hungry, tired, or overworked.";
            Logger.Message($"BeginSweep {workGiverDef.defName}: {joinedPaused} pawn(s) joined paused; message shown: \"{text}\"");
            Messages.Message(text, look, MessageTypeDefOf.RejectInput, false);
        }

        // Finish this (2026-11-17, architecture section 55): the job was already given
        // by UnfinishedFinisher; this makes it a * bench order on the table so the pawn
        // keeps at it, pauses for needs and returns like any bench order. Returns false
        // (and registers nothing) when the pawn already holds an order or the table has
        // no scanner WorkGiver.
        internal bool AdoptFinishOrder(Pawn pawn, Thing table, Bill bill, Job job, UnfinishedThing uft, bool manual)
        {
            if (pawn == null || table == null || activeSweeps.ContainsKey(pawn)) return false;
            WorkGiverDef wg = null;
            foreach (WorkGiverDef d in DefDatabase<WorkGiverDef>.AllDefsListForReading)
            {
                if (d.fixedBillGiverDefs != null && d.fixedBillGiverDefs.Contains(table.def) && d.Worker is WorkGiver_Scanner) { wg = d; break; }
            }
            if (wg == null) return false;
            var order = new SweepOrder(wg, new List<LocalTargetInfo>(), table);
            order.BillLoadId = bill?.GetUniqueLoadID();
            order.FinishUft = uft;
            DiscardHeldSteps(pawn);
            pausedForNeed.Remove(pawn);
            workstationRetryAt.Remove(pawn);
            ForgetOldMark(pawn);
            activeSweeps[pawn] = order;
            // The issued line names its source (NoteOrderIssued is LOCKED H2 and reads
            // LastClickKeys, which is null outside a click and would read "a queued order").
            string keysBefore = LastClickKeys;
            LastClickKeys = manual ? "Finish this button" : "automatic force-finish, no click";
            try { NoteOrderIssued(pawn, order); }
            finally { LastClickKeys = keysBefore; }
            // The job was already taken by the pawn (GiveJob never ran), so the order
            // has started: mark it, or its end would read "failed to start".
            Job running = pawn.jobs?.curJob;
            ourJob[pawn] = running != null && IsModIssued(running) ? running : job;
            if (orderIds.TryGetValue(pawn, out string finishId) && orderStarted.Add(pawn))
            {
                Job shown = ourJob[pawn];
                Logger.Order($"ORDER {finishId} started: {pawn.LabelShort} {DescribeJob(shown)} {shown.targetA}");
            }
            return true;
        }

        // Section 55: UnfinishedFinisher saw the item's product made. Ends the pawn's finish
        // order on that item (and only that one). True when an order was ended.
        internal bool EndFinishOrder(Pawn pawn, UnfinishedThing uft, string reason)
        {
            if (pawn == null || !activeSweeps.TryGetValue(pawn, out SweepOrder o) || o.FinishUft != uft) return false;
            RemoveSweep(pawn, reason);
            return true;
        }

        private void BeginWorkstationSweep(List<Pawn> eligiblePawns, Thing billGiver, WorkGiverDef workGiverDef, WorkGiver_Scanner scanner, bool queueOrder)
        {
            if (billGiver == null)
            {
                return;
            }

            // was: single PickBestWorkstationPawn call, then bail if
            // JobOnThing came back null. Problem is the best pawn can fail
            // for reasons that don't apply to the others (can't reach the
            // station, bill has a skill floor they miss) and the whole
            // command then silently did nothing. Rank them and take the
            // first that actually gets a job.
            //
            // One worker by design (architecture doc section 2), and each
            // ranked pawn is asked for itself, so one pawn's "no" never stops
            // the next being asked - checked 2026-09-13, section 9.
            List<Pawn> ranked = RankForWorkstation(eligiblePawns, workGiverDef);

            // 2026-11-07, section 8: a pawn below a need threshold cannot take
            // the bench now. Move such pawns behind every pawn that is not, so
            // one hungry pawn never holds up the bench; rank order is kept
            // within each part. Only when every pawn that can do the job is
            // below a threshold does the best-ranked of them join paused.
            // Skipped pawns are logged once, here.
            var fit = new List<Pawn>();
            var needy = new List<Pawn>();
            var needyText = new List<string>();
            foreach (Pawn p in ranked)
            {
                string lack = NeedMonitor.CriticalNeedLabelFor(p);
                if (lack == null) { fit.Add(p); }
                else { needy.Add(p); needyText.Add($"{p.LabelShort} ({lack})"); }
            }
            // A pawn that already holds this bench's order keeps its place in
            // the ranking, so the "already has it" check still stops a second
            // order going to a fit pawn on the same bench.
            bool benchAlreadyHeld = false;
            var heldProbe = new SweepOrder(workGiverDef, new List<LocalTargetInfo>(), billGiver);
            foreach (Pawn p in ranked)
            {
                if (activeSweeps.TryGetValue(p, out SweepOrder heldOrder) && SameOrder(heldOrder, heldProbe))
                {
                    benchAlreadyHeld = true;
                    break;
                }
                // A shift-click queues the order instead of making it active.
                if (queuedOrders.TryGetValue(p, out List<SweepOrder> heldQueue) && heldQueue.Exists(q => SameOrder(q, heldProbe)))
                {
                    benchAlreadyHeld = true;
                    break;
                }
            }
            if (!benchAlreadyHeld && needy.Count > 0 && fit.Count > 0)
            {
                Logger.Message($"BeginSweep {workGiverDef.defName} at {billGiver.LabelShort}: {needy.Count} pawn(s) below a need threshold ranked last: {string.Join(", ", needyText.ToArray())}");
                ranked = new List<Pawn>(fit);
                ranked.AddRange(needy);
            }

            foreach (Pawn pawn in ranked)
            {
                // Wrapped per-pawn 2026-09-27 per user order: "Don't end all
                // pawn's activities because one pawn stopped." The comment
                // above already promises "one pawn's no never stops the next
                // being asked" - an unhandled exception used to break that
                // promise exactly like a bad answer would. See
                // GroupOrderPawnExceptionCaught.
                try
                {
                    Job job = scanner.JobOnThing(pawn, billGiver, true);
                    if (job == null)
                    {
                        Logger.Message($"BeginSweep {workGiverDef.defName}: no job on {billGiver.LabelShort} for {pawn.LabelShort}, trying next");
                        continue;
                    }

                    // empty pool - see SweepOrder comment. billGiver is the
                    // order: every job after this one comes from AssignNextTask
                    // re-asking this same station.
                    var order = new SweepOrder(workGiverDef, new List<LocalTargetInfo>(), billGiver);
                    order.BillLoadId = BillIdOf(job);

                    // The best-ranked pawn with a job takes the order even when
                    // it is busy: the order queues behind what it is doing,
                    // rather than falling to a lower-ranked idle pawn - that
                    // would change section 2's selection rule. Section 12,
                    // decision 7. The scan counter is read when a queued order
                    // starts, not here. Unless queueOrder is false, in which
                    // case this pawn's active order is replaced instead, and
                    // JoinOrQueue returns true so the join code below runs -
                    // section 16.
                    if (!JoinOrQueue(pawn, order, queueOrder, out int ahead, out bool appendBehindCurrentJob))
                    {
                        Logger.Message(ahead < 0
                            ? $"BeginSweep {workGiverDef.defName} at {billGiver.LabelShort}: {pawn.LabelShort} of {ranked.Count} ranked already has it"
                            : $"BeginSweep {workGiverDef.defName} at {billGiver.LabelShort}: {pawn.LabelShort} of {ranked.Count} ranked, queued behind {ahead} order{(ahead == 1 ? "" : "s")}");
                        return;
                    }

                    // A fresh assignment always clears leftover pause and retry
                    // state from a previous order
                    DiscardHeldSteps(pawn);
                    pausedForNeed.Remove(pawn);
                    workstationRetryAt.Remove(pawn);

                    // Seed the scan high-water mark from wherever this station
                    // already stands. Starting at zero would read the first
                    // sample as a find on a scanner that has been worked before.
                    CompScanner scannerComp = ScannerCompat.ScannerOn(billGiver);
                    if (scannerComp != null)
                    {
                        order.MaxScanDays = 0f;
                        ScannerCompat.FoundSomething(scannerComp, ref order.MaxScanDays);
                    }

                    if (!appendBehindCurrentJob) ForgetOldMark(pawn);
                    activeSweeps[pawn] = order;
                    NoteOrderIssued(pawn, order);

                    // 2026-11-07, section 8: a pawn below a need threshold
                    // joins paused, exactly as in an area sweep; the station
                    // is re-asked after the need is served.
                    string needNow = NeedMonitor.CriticalNeedLabelFor(pawn);
                    if (needNow != null)
                    {
                        PauseForNeed(pawn, needNow, false);
                        Logger.Message($"{pawn.LabelShort} joined the sweep paused: {needNow} ({workGiverDef.defName}) - left on its current job");
                        ShowNeedPauseMessage(new TargetInfo(billGiver), workGiverDef, 1);
                        return;
                    }

                    // Section 33: the order stands, but a bench a teammate
                    // holds is not taken; the retry clock hands the job over
                    // once it is free.
                    if (WaitIfBenchHeldByOther(pawn, order, job, appendBehindCurrentJob))
                    {
                        areaRetryAt.Remove(pawn);
                        areaRetries.Remove(pawn);
                        return;
                    }

                    // whole workstation path used to emit nothing at all - a
                    // bill order's only trace was one "job ended" line with no
                    // context, which is why the 08-22 log couldn't say whether
                    // an order had even started. job.def matters here: DoBill
                    // means the bill itself, anything else means the WorkGiver
                    // wants a haul-off or a refuel first.
                    Logger.Message($"BeginSweep {workGiverDef.defName} at {billGiver.LabelShort}: {pawn.LabelShort} of {ranked.Count} ranked, first job {DescribeJob(job)}"
                        + (appendBehindCurrentJob ? $" - queued behind {pawn.LabelShort}'s current job, not interrupting it" : ""));
                    areaRetryAt.Remove(pawn);
                    areaRetries.Remove(pawn);
                    ourJob[pawn] = job;
                    GiveJob(pawn, job, appendBehindCurrentJob);
                    if (!appendBehindCurrentJob) ForgetOldMark(pawn); // the queue is wiped now
                    return;
                }
                catch (Exception ex)
                {
                    GroupOrderPawnExceptionCaught(pawn, workGiverDef.defName, ex);
                }
            }

            Logger.Message($"BeginSweep {workGiverDef.defName}: no job on {billGiver.LabelShort} for any of {ranked.Count} pawns, no sweep started");
        }

        // Skill level on the WorkGiver's work type first, WorkSpeedGlobal to
        // break ties, MoveSpeed after that. Doc calls out a specific stat
        // per trade (SmithingSpeed etc.) for the second tiebreak - using the
        // global stat here instead since resolving "the specific stat for
        // this work type" generically isn't a straight lookup. Good enough
        // for picking a winner in the common case; revisit if it matters.
        private static List<Pawn> RankForWorkstation(List<Pawn> eligiblePawns, WorkGiverDef workGiverDef)
        {
            SkillDef relevantSkill = null;
            if (workGiverDef.workType?.relevantSkills != null && workGiverDef.workType.relevantSkills.Count > 0)
            {
                relevantSkill = workGiverDef.workType.relevantSkills[0];
            }

            var ranked = new List<Pawn>(eligiblePawns);
            ranked.Sort((a, b) =>
            {
                int cmp = SkillLevelOf(b, relevantSkill).CompareTo(SkillLevelOf(a, relevantSkill));
                if (cmp != 0)
                {
                    return cmp;
                }
                cmp = b.GetStatValue(StatDefOf.WorkSpeedGlobal).CompareTo(a.GetStatValue(StatDefOf.WorkSpeedGlobal));
                if (cmp != 0)
                {
                    return cmp;
                }
                return b.GetStatValue(StatDefOf.MoveSpeed).CompareTo(a.GetStatValue(StatDefOf.MoveSpeed));
            });

            return ranked;
        }

        private static int SkillLevelOf(Pawn pawn, SkillDef skillDef)
        {
            if (skillDef == null || pawn.skills == null)
            {
                return 0;
            }
            SkillRecord record = pawn.skills.GetSkill(skillDef);
            return record == null || record.TotallyDisabled ? 0 : record.Level;
        }

        private void LogClickedConstructionVerdict(IntVec3 clickCell, int radius, WorkGiverDef def, List<Pawn> pawns, Predicate<Thing> filter, List<LocalTargetInfo> pool)
        {
            try
            {
                if (!clickCell.InBounds(map))
                {
                    return;
                }

                // copy: the cell's list can change under the checks
                var clicked = new List<Thing>();
                foreach (Thing t in map.thingGrid.ThingsListAt(clickCell))
                {
                    if (t is IConstructible)
                    {
                        clicked.Add(t);
                    }
                }

                foreach (Thing t in clicked)
                {
                    string verdict = TaskScanner.ExplainPoolVerdict(t, clickCell, radius, map, def, pawns, filter, pool);
                    Logger.Message($"BeginSweep {def.defName}: clicked {t.GetType().Name} {t.def.defName} at {t.Position} - {verdict}");
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Clicked-construction log failed: {ex.Message}");
            }
        }

        private void BeginAreaSweep(List<Pawn> eligiblePawns, IntVec3 clickCell, WorkGiverDef workGiverDef, WorkGiver_Scanner scanner, Predicate<Thing> targetFilter, string orderKind, bool queueOrder)
        {
            // THE RULE, in the user's words: "The group should drop the pawns
            // who cannot but keep the pawns who can do a certain thing."
            //
            // This used to build the pool off eligiblePawns[0] alone, on the
            // claim that the scan's checks "don't vary by which pawn asked".
            // They all do - allowed area, forbidden, reservation,
            // reachability, and the WorkGiver's own HasJobOn* for that pawn.
            // On 2026-09-13 "scan HaulToInventory r=50 ... for Abi: 0
            // targets" ended the order for the whole selection because Abi
            // alone found nothing.
            //
            // Now the pool is every target ANY eligible pawn can do, and
            // `able` is the pawns who can do at least one of them. Only they
            // join; the rest are left exactly as they were - not added, and
            // not struck off any order they were already on. Architecture doc
            // section 9, which also carries why this stays cheap at radius 50.
            int radius = DoNotBeLazyMod.Settings.sweepRadius;

            // read once, here, and stamped onto the order below - see
            // SweepOrder.CenterOut
            bool centerOut = DoNotBeLazyMod.Settings.centerOutOrder;
            List<LocalTargetInfo> pool = TaskScanner.FindTargetsForGroup(clickCell, radius, map, workGiverDef, eligiblePawns, out List<Pawn> able, 0, targetFilter);
            // Q180.1-A (2026-12-12): one line per clicked frame or blueprint
            // saying whether it is in the pool and, if not, the check that
            // rejected it. Once per order, never per candidate.
            LogClickedConstructionVerdict(clickCell, radius, workGiverDef, eligiblePawns, targetFilter, pool);

            if (pool.Count == 0)
            {
                // the clicked target had a job or the option wouldn't have
                // been offered, so an empty pool here means the radius scan
                // disagreed with the click - reservations, reachability,
                // allowed area. Silence on this used to look identical to
                // "the mod is broken"; the float menu is already gone by
                // now, so a message is the only channel left.
                Logger.Message($"BeginSweep {workGiverDef.defName}: scan found nothing any of {eligiblePawns.Count} pawns can do, no sweep started"
                    + (TaskScanner.LastDropReasons.Length > 0 ? $"; drop reasons (first failing check, most common) - {TaskScanner.LastDropReasons}" : ""));
                string what = workGiverDef.label.NullOrEmpty() ? workGiverDef.defName : workGiverDef.label.CapitalizeFirst();
                Messages.Message(
                    "* " + what + ": nothing to do within " + radius + " tiles.",
                    new TargetInfo(clickCell, map),
                    MessageTypeDefOf.RejectInput,
                    false);
                return;
            }

            // ONE line for the whole order: how many can, and who was left
            // out. The per-pawn scan line this replaces is gone - see
            // TaskScanner.FindTargetsForGroup.
            Logger.Message($"BeginSweep {workGiverDef.defName}: {pool.Count} targets, {able.Count} of {eligiblePawns.Count} pawns can do it, order {(centerOut ? "centre-out" : "pawn-nearest")}"
                + DroppedSummary(eligiblePawns, able));
            if (able.Count < eligiblePawns.Count && TaskScanner.LastDropReasons.Length > 0)
            {
                Logger.Message($"BeginSweep {workGiverDef.defName}: drop reasons (first failing check, most common) - {TaskScanner.LastDropReasons}");
            }

            // every area sweep rescans when a pawn runs the pool dry now, not
            // just fire
            var order = new SweepOrder(workGiverDef, pool, null, clickCell, radius, centerOut, targetFilter, orderKind);

            // was: break out of this loop the moment the pool emptied, which
            // is why "* haul until done" with 36 selected sent exactly one
            // pawn - a 1-target pool dropped the other 35 without a word.
            // AssignNextTask rescans now, so let every pawn ask; the ones
            // with genuinely nothing to do drop out there instead.

            // Counted so the player can be told once, after the loop, that
            // the order took pawns it could not start - see the message
            // below. Added 2026-09-12.
            int joinedPaused = 0;

            // architecture section 12 - pawns already on an order queue this
            // one instead of starting it
            int queued = 0, duplicates = 0, minAhead = int.MaxValue, maxAhead = 0;

            // `able`, not eligiblePawns: a pawn who can do nothing in this
            // pool is left out of the order
            foreach (Pawn pawn in able)
            {
                // Wrapped per-pawn 2026-09-27 per user order: "Don't end all
                // pawn's activities because one pawn stopped." This loop IS
                // the group order - an unhandled exception for one pawn must
                // not stop the rest of `able` from joining. See
                // GroupOrderPawnExceptionCaught.
                try
                {
                    // Was an unconditional activeSweeps[pawn] = order, which is
                    // how a rice haul 148 targets strong was thrown away by a
                    // corn haul 13 seconds later on 2026-09-13. A pawn already on
                    // an order keeps it, and this one waits behind it if the
                    // player held shift - or the order is replaced, and its
                    // queue destroyed, if not (section 16, settled 2026-09-20).
                    if (!JoinOrQueue(pawn, order, queueOrder, out int ahead, out bool appendBehindCurrentJob))
                    {
                        if (ahead < 0)
                        {
                            duplicates++;
                        }
                        else
                        {
                            queued++;
                            minAhead = Math.Min(minAhead, ahead);
                            maxAhead = Math.Max(maxAhead, ahead);
                        }
                        continue;
                    }

                    if (!appendBehindCurrentJob) ForgetOldMark(pawn);
                    activeSweeps[pawn] = order;
                    NoteOrderIssued(pawn, order);

                    // A fresh order clears leftover retry state from the pawn's
                    // previous one, as the other two entry points already did.
                    // Without it a pawn still waiting on an old areaRetryAt had
                    // the end of its first job on THIS order ignored by
                    // Notify_JobEnded, and carried the old try count in. Rare
                    // until 2026-09-13, when a pawn facing only reserved targets
                    // started waiting too - architecture doc section 10. The
                    // pause is not cleared here; the need check below decides it.
                    workstationRetryAt.Remove(pawn);
                    areaRetryAt.Remove(pawn);
                    areaRetries.Remove(pawn);
                    consecutiveFailures.Remove(pawn);
                    ClearUncountedState(pawn);

                    // A pawn already under threshold JOINS the sweep but does not
                    // start work - it is paused on the spot and picks the order
                    // up when the need is dealt with. Added 2026-09-07.
                    //
                    // This loop used to clear the pause unconditionally and
                    // assign immediately. Boom was paused on Rest 4% at 16:33,
                    // recruited by the next * haul at 16:38, and paused again one
                    // second later on Rest 1% - his rest fell while he hauled,
                    // because a new order simply forgot he was resting. Session
                    // total that day: 76 pauses against 30 resumes.
                    string need = NeedMonitor.CriticalNeedLabelFor(pawn);
                    if (need != null)
                    {
                        // false: leave the pawn on whatever it is already doing.
                        // See PauseForNeed for why ending it here froze pawns.
                        PauseForNeed(pawn, need, false);
                        Logger.Message($"{pawn.LabelShort} joined the sweep paused: {need} ({order.WorkGiverDef.defName}) - left on its current job");
                        joinedPaused++;
                        continue;
                    }

                    DiscardHeldSteps(pawn);
                    pausedForNeed.Remove(pawn);
                    AssignNextTask(pawn, order, null, appendBehindCurrentJob);
                    if (!appendBehindCurrentJob) ForgetOldMark(pawn); // the queue is wiped now
                }
                catch (Exception ex)
                {
                    GroupOrderPawnExceptionCaught(pawn, workGiverDef.defName, ex);
                }
            }

            // ONE line for the whole order when anybody queued it or already
            // had it - section 12, Logging
            if (queued > 0 || duplicates > 0)
            {
                Logger.Message($"BeginSweep {workGiverDef.defName}: {able.Count - queued - duplicates} started now"
                    + QueueSummary(queued, able.Count, minAhead, maxAhead, duplicates));
            }

            // ONE message for the whole order, never one per pawn. Added
            // 2026-09-12 on the user's words, which are the text verbatim: a
            // clear-snow order took 31 pawns that day and 16 of them never
            // moved, and the game said nothing at all - so an order that
            // looked accepted just did less than it should have, with no way
            // to tell that from a bug. Sixteen messages would be worse than
            // the silence, and naming or counting the pawns was not asked
            // for; the per-pawn log line above is where the names and the
            // needs live. Architecture doc section 8.
            //
            // Same shape as the empty-scan rejection above: RejectInput, a
            // look target on the clicked cell, not historical.
            if (joinedPaused > 0)
            {
                ShowNeedPauseMessage(new TargetInfo(clickCell, map), workGiverDef, joinedPaused);
            }
        }

        // ", dropped: Abi, Kuba", or "" when every eligible pawn can do
        // something in the pool. Names go in the one summary line rather than
        // a line each - a line per pawn per click is the shape the standing
        // logging rule forbids.
        private static string DroppedSummary(List<Pawn> eligiblePawns, List<Pawn> able)
        {
            if (able.Count >= eligiblePawns.Count)
            {
                return "";
            }

            var kept = new HashSet<Pawn>(able);
            var names = new List<string>();
            foreach (Pawn pawn in eligiblePawns)
            {
                if (pawn != null && !kept.Contains(pawn))
                {
                    names.Add(pawn.LabelShort);
                }
            }

            return names.Count == 0 ? "" : ", dropped: " + string.Join(", ", names.ToArray());
        }

        // endedJob is the job JobTrackerPatch's prefix captured before
        // EndCurrentJob cleared it. Optional only so an older call site
        // cannot fail to compile; JobTrackerPatch always passes it. Added
        // 2026-09-18: the line below named the ORDER's WorkGiverDef and
        // nothing about the job, so on 2026-09-17 a flak jacket job ending
        // was written as "job ended InterruptForced
        // (DoBillsFabricationBench)" and read as the fabrication order
        // ending. Architecture section 15.
        //
        // playerInterruptedForced is read by JobTrackerPatch's Prefix, before
        // EndCurrentJob pools the job and Job.Clear() wipes the flag - the
        // endedJob.playerInterruptedForced read below was always false by the
        // time it got here (fixed 2026-10-02, section 22).
        public void Notify_JobEnded(Pawn pawn, JobCondition condition, Job endedJob = null, bool playerInterruptedForced = false, string automaticResponse = null,
            bool wasOrderJob = false, int endedLoadID = -1, JobDef endedDef = null, string endDetail = null, string supersededBy = null)
        {
            if (!activeSweeps.TryGetValue(pawn, out SweepOrder order))
            {
                return;
            }

            // The player's own orders always interrupt - section 16, settled
            // 2026-09-19/20. Job.playerInterruptedForced is vanilla's own
            // marker, written only by Pawn_JobTracker.TryTakeOrderedJob's
            // replace-without-shift branch onto the OUTGOING job, so its
            // being true here means a direct player order just took this
            // pawn over - not a reservation steal, not our own hand-off (both
            // of those never set it). Checked here, first, unconditionally,
            // because every branch below this point can resume the sweep on
            // its own reasoning and none of them looked at this flag:
            // pausedForNeed resumes once needs are satisfied whatever job
            // satisfied them, and a plain Succeeded hands out the next task
            // whatever job succeeded. Fixed 2026-09-26 - a pawn already
            // registered as paused for a need (or merely between two of our
            // own hand-offs) whose player-forced order then ran to its own
            // end reached one of those branches first and got resumed onto
            // the very order the player had just taken it off of. The
            // wording matches TargetFailureIsRecoverable's own
            // InterruptForced case below, which this makes unreachable for
            // playerInterruptedForced true - that case still exists for the
            // condition itself to read correctly when this flag is false.
            if (playerInterruptedForced || (endedJob != null && endedJob.playerInterruptedForced))
            {
                // endedJob has been pooled by now (def null), so name what
                // the pawn is on instead.
                Job nowOn = pawn.jobs?.curJob;
                string nowText = nowOn == null
                    ? "no job"
                    : $"{DescribeJob(nowOn)} from {DescribeJobSource(nowOn)}";
                parkedMarks.Remove(pawn);
                ClearSweeps(pawn, $"the player gave this pawn a different order (now on {nowText})");
                return;
            }

            // Section 39 review: the order was marked to end when this job
            // ended (see EndOrderWhenJobEnds). The job is over and its
            // carried stacks have been delivered, so the ending - and the
            // next queued order - can run safely now.
            if (endOrderAfterJob.TryGetValue(pawn, out KeyValuePair<Job, string> pendingEnd)
                && endedJob != null && ReferenceEquals(endedJob, pendingEnd.Key))
            {
                endOrderAfterJob.Remove(pawn);
                // A pawn who can no longer work (drafted, mental break,
                // downed, off the map) ends the order the fatal way: no
                // next queued order is started for it.
                if (pawn.Dead || pawn.Downed || pawn.InMentalState || pawn.Drafted || !pawn.Spawned)
                {
                    ClearSweeps(pawn, pendingEnd.Value);
                    return;
                }
                RemoveSweep(pawn, pendingEnd.Value);
                return;
            }

            // Section 81 (Q224.1-A): a player's order waited in the queue. Pause
            // before anything here hands out work over it or counts a failure. A
            // pawn already paused goes through the pause branch below.
            if (TryPauseForPlayersOrder(pawn, order))
            {
                return;
            }

            // Section 35: the job a held-bench queued order was waiting on
            // has ended - any way it ended, since an interrupted job leaves
            // vanilla to pick other work and TryResumeIdle never fires. Hand
            // the order its first job when nothing else is queued.
            if (awaitingCurrentJob.TryGetValue(pawn, out Job awaitedJob) && endedJob != null
                && ReferenceEquals(endedJob, awaitedJob))
            {
                awaitingCurrentJob.Remove(pawn);
                if (!(pawn.jobs?.jobQueue != null && pawn.jobs.jobQueue.Count > 0))
                {
                    Logger.Message($"{pawn.LabelShort}: the job the queued {order.WorkGiverDef.defName} order waited on ended {condition}; handing the order its first job");
                    AssignNextTask(pawn, order);
                    return;
                }
            }

            // waiting out a workstation cooldown. Whatever just ended is
            // vanilla's work rather than ours, and TryWorkstationRetry owns
            // this pawn until the clock runs out.
            if (workstationRetryAt.ContainsKey(pawn))
            {
                return;
            }

            // same contract for an area order waiting out an inert pool -
            // TryAreaRetry owns this pawn until its clock runs out, and
            // whatever just ended was vanilla's work, not ours
            if (areaRetryAt.ContainsKey(pawn))
            {
                return;
            }

            // Section 71: held behind a need pause because its target left the
            // map; TryEndGoneTargetOrder releases it, never a resume here. A
            // held pawn still paused runs the meal/drug bookkeeping below first.
            if (goneTargetHold.ContainsKey(pawn) && !pausedForNeed.ContainsKey(pawn))
            {
                return;
            }

            if (pausedForNeed.TryGetValue(pawn, out PauseInfo paused))
            {
                // Section 21, added 2026-09-28 per the logging standard
                // (CLAUDE.md section 4): one line per forced meal ending,
                // never per tick, naming why it ended and what replaced it
                // if knowable - the record that was missing for Lerb, whose
                // forced Ingest ended unlogged and left no trail to LayDown.
                // Only fires for the job we ourselves forced. 2026-12-20: matched
                // by loadID and the def saved before the end. The ended Job is back
                // in the pool by now (def null, or reused), so testing its def
                // missed most endings and the two-failed-meals rule with them.
                ourJob.TryGetValue(pawn, out Job forcedJob);
                if (endedJob != null && paused.cravingJob != null && ReferenceEquals(endedJob, paused.cravingJob))
                {
                    // Section 54: the drug job this pause issued.
                    NoteCravingJobEnded(pawn, condition);
                    paused = pausedForNeed[pawn];
                }
                else if (endedDef == JobDefOf.Ingest
                    && ((paused.hasNeedJob && endedLoadID == paused.needJobId) || (endedJob != null && ReferenceEquals(endedJob, forcedJob))))
                {
                    Job replacement = pawn.jobs?.curJob;
                    string replacementText = replacement == null
                        ? "nothing - pawn is idle"
                        : $"{DescribeJob(replacement)} from {DescribeJobSource(replacement)}";
                    Logger.Message($"{pawn.LabelShort}: forced meal ended {condition} - now on {replacementText}");
                    NoteMealAttemptEnded(pawn, condition);
                    paused = pausedForNeed[pawn];
                }
                else if (endedDef == JobDefOf.Ingest && paused.need.StartsWith("Food")
                    && paused.foodDeferredToVanilla && !paused.vanillaIngestEndLogged)
                {
                    // 2026-10-18: the vanilla Ingest we deferred to ended while
                    // the pause still holds; once per pause, how and at what
                    // Food level.
                    paused.vanillaIngestEndLogged = true;
                    pausedForNeed[pawn] = paused;
                    Job after = pawn.jobs?.curJob;
                    string afterText = after == null ? "nothing - pawn is idle" : $"{DescribeJob(after)} from {DescribeJobSource(after)}";
                    Logger.Message($"{pawn.LabelShort}: vanilla Ingest we deferred to ended {condition} while still paused for Food - now on {afterText} ({NeedMonitor.LevelsText(pawn)})");
                }

                // Section 71: the hold, not a resume, ends this pause.
                if (goneTargetHold.ContainsKey(pawn))
                {
                    return;
                }

                // This is NOT a sweep task ending - the pawn is off dealing
                // with a need. Used to resume right here, on the first job
                // end after the pause, whatever that job was. Which is
                // wrong twice over: EndCurrentJob starts a replacement job
                // immediately, so the first thing to end is usually that
                // replacement rather than a meal, and the pawn got dragged
                // back mid-break; and once the flag was gone the next real
                // interrupt fell through to the InterruptForced branch
                // below and killed the sweep for good. That's the "takes a
                // break and never comes back" report.
                //
                // A job end is only a prompt to look again now.
                if (!NeedMonitor.NeedsSatisfied(pawn))
                {
                    // Used to RemoveSweep here once MaxPauseTicks elapsed, on
                    // the reasoning that a mood which never recovers would
                    // hold the pool forever. Ordered changed 2026-09-07: the
                    // sweep is meant to survive any number of need breaks and
                    // end only when the WORK is done, so a long pause is now
                    // reported once and waited out. A paused pawn holds no
                    // target - its own was consumed when its job was issued -
                    // so the pool is not actually hostage to it.
                    WarnOnLongPause(pawn, paused);
                    return;
                }

                if (HoldForOwnNeedJob(pawn, paused) || HoldForQueuedPlayerOrder(pawn, order))
                {
                    return;
                }

                if (TryHandBackToMaker(pawn, order))
                {
                    return;
                }

                List<QueuedJob> heldSteps = TakeHeldSteps(pawn);
                Job pausedJob = TakeInterruptedJob(pawn, out bool pausedWasOrderStep);
                pausedForNeed.Remove(pawn);
                LogResume(pawn, paused, order);
                ResumeInterruptedOrAssign(pawn, order, pausedJob, pausedWasOrderStep);
                GiveBackSteps(pawn, heldSteps);
                return;
            }

            // Section 54 (2026-11-17): a pawn not paused whose job just
            // ended with a drug craving at or below its setting is paused
            // here, before the order hands out its next task. Sheriff broke
            // on withdrawal because the next task started straight after
            // each job. The job the pawn is on now is left alone; the pause
            // sends it for its drug.
            if (condition == JobCondition.Succeeded && pawn.Spawned && !pawn.Drafted && !pawn.Downed && !pawn.InMentalState)
            {
                string cravingNow = NeedMonitor.CravingLabelFor(pawn);
                if (cravingNow != null)
                {
                    Logger.Message($"{pawn.LabelShort}: a job ended with {cravingNow} at or below the drug craving setting - pausing the order before its next task ({order.WorkGiverDef.defName})");
                    PauseForNeed(pawn, cravingNow, false);
                    return;
                }
            }

            // Fixed 2026-09-28, "bUILD IT" - Panna: Drop everything's first
            // queued drop finished, and this method handed her sweep its
            // next haul target through the Succeeded branch below - GiveJob
            // calls TryTakeOrderedJob with requestQueueing:false, which
            // clears a pawn's job queue, so the other 14 queued drops were
            // wiped before they ran.
            //
            // Revised the same day, review finding: gating the Succeeded
            // continuation on ourJob[pawn] alone was too strict. Vanilla's
            // think tree hands a pawn its next job in the same tick almost
            // every time something ends (usually JobGiver_Work), so the
            // pawn is hardly ever idle - TryResumeIdle below almost never
            // got a turn, and a sweep pawn who merely finished a firefight,
            // a social fight or any other job of its own sat doing ordinary
            // work forever instead of being taken back. What actually needs
            // protecting is not "was this job ours" but "would advancing
            // wipe something the player queued" - GiveJob's
            // requestQueueing:false only destroys pawn.jobs.jobQueue, so
            // that queue is the thing to check, not the job reference.
            //
            // The rule now: a non-sweep job ending with the pawn's queue
            // still holding something leaves the pawn alone (logged,
            // throttled) - advancing would wipe it, same as Panna. A
            // non-sweep job ending with the queue EMPTY is safe to advance
            // exactly as before this whole fix existed - falls through to
            // the ordinary Succeeded branch below. Once the queue drains
            // (its last entry ends), that ending is read with the queue
            // already empty, so the sweep takes the pawn back right there;
            // TryResumeIdle (MapComponentTick) stays as the fallback for a
            // pawn left idle with no job end to prompt this check at all.
            //
            // The retarget/failure path (TargetFailureIsRecoverable,
            // NoteTargetFailure, below) is NOT given the same relaxation:
            // it charges a failure to the sweep's own last target, and a
            // foreign job's non-Succeeded ending must never be read as that
            // target failing. So a non-sweep, non-Succeeded ending is
            // always left alone here, queue empty or not - only a
            // non-sweep Succeeded ending with an empty queue is allowed
            // through.
            ourJob.TryGetValue(pawn, out Job mine);
            // Section 74 review, 2026-12-19: asked in JobTrackerPatch's Prefix.
            // Was ReferenceEquals(endedJob, mine) here, which is also true for
            // a vanilla job that reuses the pooled object.
            bool isOurJob = endedJob != null && wasOrderJob;

            // A nested job end inside this same EndCurrentJob has already put
            // the pawn on the order's next job: nothing is left to do.
            Job onNow = pawn.jobs?.curJob;
            if (isOurJob && onNow != null && onNow.loadID != endedLoadID && IsLiveOrderJob(pawn, onNow))
            {
                return;
            }
            if (endedJob != null && !isOurJob)
            {
                bool queueHasWork = pawn.jobs?.jobQueue != null && pawn.jobs.jobQueue.Count > 0;
                bool safeToAdvance = !queueHasWork && condition == JobCondition.Succeeded;
                if (!safeToAdvance)
                {
                    LogNonSweepJobEnded(pawn, endedJob, condition);
                    // Section 44: an automatic fight/flee response ended and
                    // the gate above declined to advance. Remember it so the
                    // 60-tick poll sends the pawn back to the order once the
                    // fight or flight is over.
                    if (automaticResponse != null)
                    {
                        SetReturnMark(pawn, automaticResponse, $"the gate declined to advance after {DescribeJob(endedJob)} ended ({condition})");
                    }
                    return;
                }
                // Section 44: the ended job was an automatic response that
                // succeeded (one melee swing). If its attacker is still
                // there, do not hand out the next forced job at once; mark
                // the return and let the poll wait for the threat to pass.
                if (automaticResponse != null && pawn.mindState != null
                    && pawn.mindState.meleeThreat != null && pawn.mindState.MeleeThreatStillThreat)
                {
                    LogNonSweepJobEnded(pawn, endedJob, condition);
                    SetReturnMark(pawn, automaticResponse, "the attacker is still adjacent and a threat after the response succeeded");
                    return;
                }
                // Q169, 2026-12-08: a vanilla job ended (a meal, a haul in
                // the night) and EndCurrentJob's TryFindAndStartJob has
                // already laid the pawn down for vanilla's own sleep. Do not
                // pull it out of bed: the order is kept and
                // TryReportForeignJob hands it back once the pawn is up.
                // Scanner orders: no mark - TryReportForeignJob never reads it
                // for them; TryScannerWatchdog's return mark brings the pawn back.
                Job nowOnAfter = pawn.jobs?.curJob;
                if (IsVanillaLayDown(nowOnAfter))
                {
                    LogNonSweepJobEnded(pawn, endedJob, condition);
                    if (!vanillaRestInterruption.ContainsKey(pawn) && !ScannerCompat.IsScannerWork(order.WorkGiverDef))
                    {
                        vanillaRestInterruption[pawn] = $"{DescribeJob(nowOnAfter)} from {DescribeJobSource(nowOnAfter)}";
                    }
                    return;
                }
                // queue is empty and the job succeeded - falls through to
                // the same Succeeded handling below as a sweep-own job
                // would get, exactly as before this fix existed.
            }

            // Workstation orders used to end here unconditionally, on the
            // reasoning that JobTrackerPatch had already re-asked the bill
            // giver and come up empty. It hadn't: that continuation only
            // fired for a job whose def was DoBill, and the job that actually
            // ends a bill at a bench with product still on it is the
            // HaulToCell the WorkGiver asks for first. So every bill sweep
            // died on its first job end. They take the same path as
            // everything else now - AssignNextTask re-asks the station
            // instead of drawing from a pool.
            if (condition == JobCondition.Succeeded)
            {
                // Section 81: a player's order (a queued Be Lazy button, say) that is
                // already the current job is not handed the next task over its head;
                // TryReportForeignJob ends the order as for any player order.
                if (HoldForQueuedPlayerOrder(pawn, order))
                {
                    return;
                }
                consecutiveFailures.Remove(pawn);
                lossStreak.Remove(pawn);
                AssignNextTask(pawn, order);
                return;
            }

            // Used to end the sweep on any non-Succeeded condition, which
            // meant a single bad target killed an entire "until done" order
            // and the pawn silently wandered off to whatever vanilla's think
            // tree picked next. That's what made the GrowerSow plantDefToSow
            // bug look like "sowing does nothing" rather than "one cell got
            // skipped". A failed *target* is not a failed *sweep*: drop that
            // target and hand out the next one.
            // Scanner orders, and only scanner orders. Their vanilla job
            // carries expiryInterval 1500 with checkOverrideOnExpire, so
            // every 1500 ticks the think tree re-picks the same scanner as a
            // *different* Job instance, and the swap arrives here as
            // InterruptOptional while the pawn carries on scanning without
            // breaking stride. Treated as a departure, that would cap every
            // scanner order at roughly 25 seconds of play.
            //
            // It cannot be told apart from a real departure at this point:
            // the replacement job has not started yet, so pawn.CurJob is
            // still the one that just ended. TryScannerWatchdog looks 60
            // ticks later, when it has, and ends the sweep then if the pawn
            // really did walk off. InterruptForced no longer reaches this
            // check at all - see TargetFailureIsRecoverable, changed
            // 2026-09-19.
            if (condition == JobCondition.InterruptOptional
                && ScannerCompat.IsScannerWork(order.WorkGiverDef))
            {
                return;
            }

            if (!TargetFailureIsRecoverable(condition, endedJob))
            {
                // This is the site that ended legua's butcher sweep on
                // 2026-09-05 without a word. What is left here after
                // 2026-09-19 - InterruptOptional off a scanner, or Errored -
                // means something took the pawn or the job system itself
                // broke, and continuing would fight it or loop. Fatal is
                // right; silent was not.
                //
                // Since 2026-09-20, InterruptForced can also mean the player
                // gave this pawn a different order directly (rather than
                // through this mod's own menu, which JoinOrQueue already
                // handles before a job is touched) - endedJob.
                // playerInterruptedForced true, read by
                // TargetFailureIsRecoverable. Said plainly rather than as
                // the generic wording below, so the log reads as "the
                // player did this" and not as a fault.
                //
                // Drops the queue as well since 2026-09-13: a manual order
                // arrives as exactly this, and moving the pawn onto its next
                // queued order would fight whatever took it. Section 12,
                // decision 4.
                string reason = condition == JobCondition.InterruptForced
                    ? $"the player gave this pawn a different order (ended {DescribeJob(endedJob)})"
                    : $"job ended {condition} on {DescribeJob(endedJob)}";
                ClearSweeps(pawn, reason);
                return;
            }

            // The target this pawn was working on, captured before
            // NoteTargetFailure clears it - only meaningful for
            // InterruptForced, and only for as long as it takes to write the
            // dedicated retarget line below. lastAssignedTarget holds
            // nothing for a workstation or persistent-target order (they
            // have no pool), so endedJob.targetA is the fallback - usually
            // the station or the specific item the job was engaged with.
            LocalTargetInfo lostTarget = condition != JobCondition.InterruptForced
                ? LocalTargetInfo.Invalid
                : lastAssignedTarget.TryGetValue(pawn, out LocalTargetInfo pooled)
                    ? pooled
                    : endedJob?.targetA ?? LocalTargetInfo.Invalid;

            // Section 74 (2026-12-19). A foreign job never reaches this point
            // (the gate above returned). A meal, sleep or recreation job this
            // mod gave for a need is recorded in ourJob too, but is not the
            // order's work: its ending is no failure of the order. The 60-tick
            // poll takes the pawn back.
            if (!IsOrderWorkJobEnd(pawn, endedLoadID, endedDef))
            {
                LogNonSweepJobEnded(pawn, endedJob, condition);
                return;
            }

            // A target another pawn took, or one that left the map or is in
            // this pawn's pack: not a strike. Retarget, and back off when it
            // keeps happening. Real failures (Incompletable and the like) stay
            // on the counted path below.
            // Section 75: so is a delivery another pawn made pointless.
            if (condition == JobCondition.InterruptForced || supersededBy != null
                || (lastAssignedTarget.TryGetValue(pawn, out LocalTargetInfo maybeGone) && PooledTargetGone(pawn, maybeGone)))
            {
                HandleTargetLoss(pawn, order, condition, endedDef, endDetail);
                return;
            }

            // Q180.1-A (2026-12-12): one line per failed job, before
            // NoteTargetFailure clears the target. See LogJobFailure.
            LogJobFailure(pawn, order, condition, endedDef, endDetail);

            NoteTargetFailure(pawn, order, condition);

            consecutiveFailures.TryGetValue(pawn, out int failures);
            failures++;
            if (failures == 1)
            {
                failureRunStart[pawn] = Find.TickManager.TicksGame;
            }

            if (failures >= MaxConsecutiveFailures)
            {
                // Section 74 review: the targets that failed are dropped for
                // this pawn and it goes on with the rest.
                if (SetAsideFailedTargets(pawn, order, condition, failures))
                {
                    return;
                }

                RemoveSweep(pawn, condition == JobCondition.InterruptForced
                    ? $"{failures} sweep tasks in a row had their target taken by another job"
                    : $"{failures} sweep tasks failed in a row ({condition})");
                return;
            }

            consecutiveFailures[pawn] = failures;
            AssignNextTask(pawn, order);

            // One dedicated line per retarget, naming what was lost and
            // what replaced it - ordered 2026-09-19, architecture section
            // 14. Only written when AssignNextTask actually handed out a
            // fresh job on THIS SAME order: not when it ended the order
            // (RemoveSweep/ClearSweeps already said why, immediately
            // above), armed a retry wait (the wait line already says the
            // pawn is staying in the sweep), or paused the pawn for a need
            // (PauseForNeed already said so, and section 12's pause/resume
            // machinery is not to be fought here). Reaching this point with
            // condition InterruptForced is now guaranteed (2026-09-20) to be
            // a teammate's reservation steal, never a direct player order -
            // TargetFailureIsRecoverable already sent that case to
            // ClearSweeps above, so this is never mislabelled as a retarget.
            if (condition == JobCondition.InterruptForced
                && activeSweeps.TryGetValue(pawn, out SweepOrder stillOn) && stillOn == order
                && !workstationRetryAt.ContainsKey(pawn) && !areaRetryAt.ContainsKey(pawn)
                && !pausedForNeed.ContainsKey(pawn))
            {
                string newWork = order.WorkstationTarget != null
                    ? order.WorkstationTarget.LabelShort
                    : lastAssignedTarget.TryGetValue(pawn, out LocalTargetInfo newTarget)
                        ? newTarget.ToString()
                        : "the next target";

                LogRetarget(pawn, order, lostTarget, newWork);
            }
        }

        // The line for a non-sweep job ending on a sweep pawn where the
        // queue gate above declined to advance - either the job did not
        // succeed, or the pawn's own job queue still had something in it
        // that advancing would have wiped. Per the logging standard
        // (CLAUDE.md section 4): the sweep deliberately did not advance, and
        // that decision is worth one line naming the job, not silence.
        // Throttled the same shape as Notify_JobEndDiscarded and LogRetarget
        // - at most one line per pawn per NonSweepJobEndQuietTicks, with the
        // count in between folded into the next line - because a pawn
        // running a queue of small jobs (Drop Everything's one-stack-per-job
        // drops, for one) ends several of these in quick succession, and a
        // line each would be exactly the per-target volume the standing
        // rule forbids. Added 2026-09-28, section 22 ("bUILD IT").
        // 2026-11-18 (CLAUDE.md section 4): one line per DoBill job ended under a bench
        // order (also a finish order's job): how it ended, the bill and its count, the
        // ingredient and product, and what happens next. Read in the EndCurrentJob prefix
        // because the job is pooled by the postfix. Throttled per pawn.
        public static string BenchJobInfo(Job job)
        {
            try
            {
                if (job == null || job.def != JobDefOf.DoBill || job.bill == null) return null;
                Bill bill = job.bill;
                string counts = "";
                if (bill is Bill_Production bp)
                {
                    if (bp.repeatMode == BillRepeatModeDefOf.RepeatCount) counts = bp.repeatCount + " repeat(s) left";
                    else if (bp.repeatMode == BillRepeatModeDefOf.TargetCount)
                        counts = bp.recipe.WorkerCounter.CountProducts(bp) + " of target " + bp.targetCount;
                    else counts = "repeat forever";
                }
                string ingredient = "none";
                if (job.targetQueueB != null && job.targetQueueB.Count > 0 && job.targetQueueB[0].Thing != null)
                    ingredient = job.targetQueueB[0].Thing.LabelShort;
                string product = bill.recipe.products != null && bill.recipe.products.Count > 0 && bill.recipe.products[0].thingDef != null
                    ? bill.recipe.products[0].thingDef.label : "none";
                return "bill \"" + bill.recipe.label + "\" (" + counts + ") at " + (job.targetA.Thing?.LabelShort ?? "?")
                    + ", ingredient " + ingredient + ", product " + product;
            }
            catch (Exception) { return null; }
        }

        private readonly Dictionary<Pawn, int> benchEndNext = new Dictionary<Pawn, int>();
        private readonly Dictionary<Pawn, int> benchEndSuppressed = new Dictionary<Pawn, int>();
        private const int BenchEndQuietTicks = 300;

        public void LogBenchJobEnd(Pawn pawn, JobCondition condition, string info)
        {
            int now = Find.TickManager.TicksGame;
            if (benchEndNext.TryGetValue(pawn, out int next) && now < next)
            {
                benchEndSuppressed.TryGetValue(pawn, out int n);
                benchEndSuppressed[pawn] = n + 1;
                return;
            }
            benchEndNext[pawn] = now + BenchEndQuietTicks;
            benchEndSuppressed.TryGetValue(pawn, out int folded);
            benchEndSuppressed.Remove(pawn);

            string nextAction;
            if (!activeSweeps.TryGetValue(pawn, out SweepOrder still)) nextAction = "order ended";
            else if (pausedForNeed.ContainsKey(pawn)) nextAction = "order paused for a need";
            else if (workstationRetryAt.ContainsKey(pawn)) nextAction = "waiting " + WorkstationRetryTicks + " ticks for the bench, pawn left to vanilla";
            else
            {
                Job cur = pawn.jobs?.curJob;
                nextAction = ourJob.TryGetValue(pawn, out Job mine) && cur != null && ReferenceEquals(cur, mine)
                    ? "next job handed out: " + DescribeJob(cur)
                    : "no job handed out yet (now " + (cur == null ? "no job" : DescribeJob(cur)) + ")";
            }
            Logger.Message(pawn.LabelShort + ": bench job ended " + condition + " - " + info + "; " + nextAction
                + (folded > 0 ? " (and " + folded + " more bench job end(s) since the last such line)" : ""));
        }

        private void LogNonSweepJobEnded(Pawn pawn, Job endedJob, JobCondition condition)
        {
            int now = Find.TickManager.TicksGame;
            nonSweepJobEnds.TryGetValue(pawn, out NonSweepJobEndInfo info);
            if (now < info.nextLogTick)
            {
                info.suppressed++;
                nonSweepJobEnds[pawn] = info;
                return;
            }

            string alsoEnded = info.suppressed == 0
                ? ""
                : $" (and {info.suppressed} more non-sweep job end{(info.suppressed == 1 ? "" : "s")} left alone since the last such line)";

            Logger.Message($"{pawn.LabelShort}: {DescribeJob(endedJob)} ended {condition} - not the sweep's own job, left alone{alsoEnded}");

            info.suppressed = 0;
            info.nextLogTick = now + NonSweepJobEndQuietTicks;
            nonSweepJobEnds[pawn] = info;
        }

        // Throttled the same way Notify_JobEndDiscarded is: at most one line
        // per pawn per RetargetQuietTicks, with the count of retargets in
        // between carried onto the next line. Without this, a pawn whose
        // target keeps getting taken over a long-running order would write
        // one line per incident - the standing rule against a line per
        // target, per def or per click applies here too. Added 2026-09-19 -
        // architecture section 14.
        private void LogRetarget(Pawn pawn, SweepOrder order, LocalTargetInfo lost, string newWork)
        {
            int now = Find.TickManager.TicksGame;
            retargets.TryGetValue(pawn, out RetargetInfo info);
            if (now < info.nextLogTick)
            {
                info.suppressed++;
                retargets[pawn] = info;
                return;
            }

            string alsoLost = info.suppressed == 0
                ? ""
                : $" (and {info.suppressed} more retarget{(info.suppressed == 1 ? "" : "s")} for this pawn since the last such line)";

            Logger.Message($"{pawn.LabelShort}: {(lost.IsValid ? lost.ToString() : "its target")} was taken by another job"
                + $" - retargeted to {newWork} ({order.WorkGiverDef.defName}){alsoLost}");

            info.suppressed = 0;
            info.nextLogTick = now + RetargetQuietTicks;
            retargets[pawn] = info;
        }

        // Charge one recoverable failure to whatever target this pawn was
        // last sent to, and retire the target once it has cost the sweep
        // MaxTargetFailures. Added 2026-09-07 - see SweepOrder.PawnTargetFailures
        // for the forty-times blueprint that made it necessary. Per pawn
        // since order 163.1a: logged once when a pawn reaches the cap, and
        // once more if that retires the target for the whole order.
        //
        // Logged only on the retirement, never per failure: the per-target
        // line is exactly the shape the standing rule forbids, and the
        // failures themselves are already visible as "job ended
        // Incompletable".
        private void NoteTargetFailure(Pawn pawn, SweepOrder order, JobCondition condition)
        {
            if (!lastAssignedTarget.TryGetValue(pawn, out LocalTargetInfo target))
            {
                return;
            }

            lastAssignedTarget.Remove(pawn);

            if (!order.PawnTargetFailures.TryGetValue(pawn, out var byTarget))
            {
                byTarget = new Dictionary<LocalTargetInfo, SweepOrder.TargetFailureInfo>();
                order.PawnTargetFailures[pawn] = byTarget;
            }

            if (!byTarget.TryGetValue(target, out SweepOrder.TargetFailureInfo info))
            {
                info = new SweepOrder.TargetFailureInfo();
                byTarget[target] = info;
            }

            // order 163.1a: one failure per pawn per target per tick
            int nowTick = Find.TickManager.TicksGame;
            if (info.LastTick == nowTick)
            {
                return;
            }

            info.LastTick = nowTick;
            info.Count++;

            if (info.Count != MaxTargetFailures)
            {
                return;
            }

            Logger.Message($"{pawn.LabelShort}: {target} failed {info.Count} times for this pawn ({condition}) - no longer offered to it on the {order.WorkGiverDef.defName} order");

            // Dropped for the whole order only when every pawn on it has
            // failed it that often; otherwise it stays for the others. A
            // copy may already be sitting in the pool or be re-added by a
            // rescan, which is why the pool check below also looks.
            if (IsRetired(order, target))
            {
                order.SharedPool.Remove(target);
            }
        }

        // Order 163.1a. True once this pawn has failed this target
        // MaxTargetFailures times on this order.
        private static bool IsRetiredFor(SweepOrder order, Pawn pawn, LocalTargetInfo target)
        {
            return order.PawnTargetFailures.TryGetValue(pawn, out var byTarget)
                && byTarget.TryGetValue(target, out SweepOrder.TargetFailureInfo info)
                && info.Count >= MaxTargetFailures;
        }

        // Order 163.1a. A target is retired for the whole order once every
        // pawn currently on the order has failed it MaxTargetFailures times
        // (so a target nobody can do cannot be retried forever). Sticky: once
        // dropped it stays dropped, and is logged once.
        private bool IsRetired(SweepOrder order, LocalTargetInfo target)
        {
            if (order.Dropped.Contains(target))
            {
                return true;
            }

            // Nobody has failed anything yet: skip the walk over every
            // active pawn. This runs per pooled target and per rescan find.
            if (order.PawnTargetFailures.Count == 0)
            {
                return false;
            }

            bool any = false;
            foreach (KeyValuePair<Pawn, SweepOrder> entry in activeSweeps)
            {
                if (!ReferenceEquals(entry.Value, order))
                {
                    continue;
                }

                any = true;
                if (!IsRetiredFor(order, entry.Key, target))
                {
                    return false;
                }
            }

            if (!any)
            {
                return false;
            }

            order.Dropped.Add(target);
            order.DroppedTargets.Add(target);
            Logger.Message($"dropping {target} from the {order.WorkGiverDef.defName} pool - every pawn on the order failed it {MaxTargetFailures} times");
            return true;
        }

        // Order 163.1a. The tail added to a "nothing left" ending when
        // targets were dropped after repeated failures: those dropped for the
        // whole order plus those this pawn alone failed out of and that are
        // still in the pool (one a teammate has since finished was not
        // dropped, so it is not named).
        private static string DroppedAfterFailuresNote(SweepOrder order, Pawn pawn)
        {
            var all = new List<LocalTargetInfo>(order.DroppedTargets);
            if (order.PawnTargetFailures.TryGetValue(pawn, out var byTarget))
            {
                foreach (KeyValuePair<LocalTargetInfo, SweepOrder.TargetFailureInfo> entry in byTarget)
                {
                    if (entry.Value.Count >= MaxTargetFailures && !all.Contains(entry.Key)
                        && order.SharedPool.Contains(entry.Key))
                    {
                        all.Add(entry.Key);
                    }
                }
            }

            if (all.Count == 0)
            {
                return "";
            }

            const int shown = 3;
            string list = string.Join(", ", all.Take(shown).Select(t => t.ToString()));
            if (all.Count > shown)
            {
                list += $" and {all.Count - shown} more";
            }

            return $" - {all.Count} target{(all.Count == 1 ? "" : "s")} dropped after repeated failures: {list}";
        }

        // loadID of the last forced job whose origin TryResumeFromNeed logged,
        // per pawn, so the "queued by" line is written once per job, not once
        // per poll. loadID, not the Job reference: vanilla pools Job objects
        // (JobMaker.ReturnToPool), so a recycled instance could compare equal.
        private static readonly Dictionary<Pawn, int> pauseCheckLogged = new Dictionary<Pawn, int>();

        // Section 81 (Q224.1-A, 2026-12-21): while a player's order runs or waits
        // in the queue, a paused order is not resumed (the resume's GiveJob would
        // cut it off or clear the queue). Our own queued steps (mod-issued) never
        // hold. Logged once per job.
        private readonly Dictionary<Pawn, int> queuedOrderHoldLogged = new Dictionary<Pawn, int>();

        // A player-forced job that this mod did not issue and that is not the order's
        // own work (our steps, need jobs, meals and queued * steps are all stamped
        // by NoteModIssued).
        private static bool IsForeignPlayerJob(Job job, SweepOrder order)
        {
            return job != null && job.playerForced && !IsModIssued(job) && !IsPausedOrderOwnWork(job, order);
        }

        private bool HoldForQueuedPlayerOrder(Pawn pawn, SweepOrder order)
        {
            // The job before it ends, a one-tick Wait may run, then the player's
            // order starts: it is either the current job or still in the queue.
            Job held = pawn.jobs?.curJob;
            bool running = IsForeignPlayerJob(held, order) || StartedFromQueue(pawn, held);
            if (!running && !PlayersQueuedOrder(pawn, out held))
            {
                queuedOrderHoldLogged.Remove(pawn);
                return false;
            }

            // Section 81: follow-on work (LogFollowOn records it) and the gaps between
            // its jobs are no new player order: hold without a line.
            if (IsFollowOnJob(held) || (!running && !HasQueuedPlayerJob(pawn)))
            {
                return true;
            }

            if (!queuedOrderHoldLogged.TryGetValue(pawn, out int seen) || seen != held.loadID)
            {
                queuedOrderHoldLogged[pawn] = held.loadID;
                Logger.Message($"{pawn.LabelShort}: resume held - the player's order {DescribeJob(held)} is {(running ? "running" : "queued")}; it goes first");
                Logger.Order($"ORDER {OrderIdFor(pawn)} paused: {pawn.LabelShort} (still held, player's order {DescribeJob(held)} goes first)");
            }
            return true;
        }

        // A player-forced job with no mod-issued mark that still does the
        // paused order's work. Station order: the job's targetA is the order's
        // own station, and for a DoBill (targetA is the bench) the ordered bill
        // when the order names one; any other job there needs the order's
        // WorkGiverDef. Area order: the order's WorkGiverDef on a target inside
        // the order's scope (radius and TargetFilter, InOrderScope).
        private static bool IsPausedOrderOwnWork(Job job, SweepOrder order)
        {
            if (job == null || order == null)
            {
                return false;
            }

            if (order.WorkstationTarget != null)
            {
                if (job.targetA.Thing != order.WorkstationTarget)
                {
                    return false;
                }

                if (job.def == JobDefOf.DoBill)
                {
                    return order.BillLoadId == null
                        || (job.bill != null && job.bill.GetUniqueLoadID() == order.BillLoadId);
                }

                return job.workGiverDef != null && job.workGiverDef == order.WorkGiverDef;
            }

            return job.workGiverDef != null && job.workGiverDef == order.WorkGiverDef
                && InOrderScope(order, job.targetA);
        }

        // Poll a paused pawn and put it back on its order once the need it
        // stopped for is dealt with. Returns true when it acted, so the
        // caller skips the retries - a pawn that just resumed has a job.
        private bool TryResumeFromNeed(Pawn pawn, SweepOrder order)
        {
            if (!pausedForNeed.TryGetValue(pawn, out PauseInfo paused))
            {
                return false;
            }

            // Q58 review: a plain player click made after undraft, while the
            // draft pause is still held, is a different order, not a pause to
            // resume over. Mod-issued jobs (need jobs, the given-back job) pass.
            Job clicked = pawn.jobs?.curJob;
            // Section 81: an order that waited in the queue is not a takeover;
            // the hold below keeps the pause until it is done.
            if (!pawn.Drafted && clicked != null
                && clicked.playerForced && !IsModIssued(clicked) && !StartedFromQueue(pawn, clicked))
            {
                // 2026-12-12 (Q190, Hawk DNBL-1053-67): a forced job that does
                // the paused order's own work (its WorkGiverDef, or a bill at
                // its bench) is the order's, not a new player order. It came
                // out of the pawn's queue after the meal with no mod-issued
                // mark. Log once per job, then fall through and resume.
                bool ownWork = IsPausedOrderOwnWork(clicked, order);
                if (!pauseCheckLogged.TryGetValue(pawn, out int loggedJobId) || loggedJobId != clicked.loadID)
                {
                    pauseCheckLogged[pawn] = clicked.loadID;
                    Logger.Message($"{pawn.LabelShort}: during a pause on {order.WorkGiverDef.defName}, the player-forced job {DescribeJob(clicked)} was queued by: "
                        + (ownWork ? "matched order (the paused order's own work at its bench, bill or scope, no mod-issued mark) - order kept" : "foreign (not mod-issued, not this order's work) - order ends"));
                }

                if (!ownWork)
                {
                    pauseCheckLogged.Remove(pawn);
                    ClearSweeps(pawn, $"the player gave this pawn a different order (now on {DescribeJob(clicked)}) during a pause");
                    return true;
                }
            }

            if (!NeedMonitor.NeedsSatisfied(pawn))
            {
                WarnOnLongPause(pawn, paused);
                return true;
            }

            if (HoldForOwnNeedJob(pawn, paused) || HoldForQueuedPlayerOrder(pawn, order))
            {
                return true;
            }

            if (TryHandBackToMaker(pawn, order))
            {
                return true;
            }

            List<QueuedJob> heldSteps = TakeHeldSteps(pawn);
            Job pausedJob = TakeInterruptedJob(pawn, out bool pausedWasOrderStep);
            pausedForNeed.Remove(pawn);
            pauseCheckLogged.Remove(pawn);
            LogResume(pawn, paused, order);
            ResumeInterruptedOrAssign(pawn, order, pausedJob, pausedWasOrderStep);
            GiveBackSteps(pawn, heldSteps);
            return true;
        }

        // Resume lines. A pause that began on a draft says "resumed - undrafted".
        private void LogResume(Pawn pawn, PauseInfo paused, SweepOrder order)
        {
            heldAfterHandOver.Remove(pawn);
            ClearFollowOnWork(pawn);
            if (paused.need == DraftPauseLabel)
            {
                Logger.Message($"{pawn.LabelShort}: undrafted, resuming sweep ({order.WorkGiverDef.defName})");
                Logger.Order($"ORDER {OrderIdFor(pawn)} resumed - undrafted: {pawn.LabelShort} ({NeedMonitor.LevelsText(pawn)})");
                return;
            }

            if (paused.need == QueuedOrderPauseLabel)
            {
                queuedOrderHoldLogged.Remove(pawn);
                Logger.Message($"{pawn.LabelShort}: the player's queued order is done, resuming sweep ({order.WorkGiverDef.defName})");
                Logger.Order($"ORDER {OrderIdFor(pawn)} resumed - queued order done: {pawn.LabelShort} ({NeedMonitor.LevelsText(pawn)})");
                return;
            }

            Logger.Message($"{pawn.LabelShort}: no need at or below its threshold (pause began on {paused.need}), resuming sweep ({order.WorkGiverDef.defName})");
            Logger.Order($"ORDER {OrderIdFor(pawn)} resumed: {pawn.LabelShort} ({NeedMonitor.LevelsText(pawn)})");
        }

        // Q58, 2026-11-15, by order ("Yes"): drafting a pawn on a * order pauses
        // the order. The pause is a normal pausedForNeed entry labelled
        // "Drafted", so it is saved and restored like a need pause, the retries
        // skip it, and TryResumeFromNeed / Notify_JobEnded resume it once
        // HoldForOwnNeedJob stops holding (the pawn is undrafted and every need
        // is above its threshold). Drafting already cleared the job queue and
        // the current job, so nothing is kept to give back.
        private const string DraftPauseLabel = "Drafted";

        private void PauseForDraft(Pawn pawn)
        {
            int startTick = Find.TickManager.TicksGame;
            pausedForNeed[pawn] = new PauseInfo
            {
                tick = startTick,
                need = DraftPauseLabel,
                lastForceCheckTick = startTick
            };
            heldInterruptedJob.Remove(pawn);
            ourJob.Remove(pawn);
            workstationRetryAt.Remove(pawn);
            areaRetryAt.Remove(pawn);
            Logger.Message($"{pawn.LabelShort}: paused - drafted; the order is kept and resumes when the pawn is undrafted");
            Logger.Order($"ORDER {OrderIdFor(pawn)} paused - drafted: {pawn.LabelShort}");
        }

        // One line per pause, not one per check. A pause that outlives
        // MaxPauseTicks is worth knowing about - it is usually a mood that
        // will not climb - but it no longer ends the sweep, so it must not
        // fill the log while it waits.
        private void WarnOnLongPause(Pawn pawn, PauseInfo paused)
        {
            if (paused.warned || Find.TickManager.TicksGame - paused.tick <= MaxPauseTicks)
            {
                return;
            }

            paused.warned = true;
            pausedForNeed[pawn] = paused;
            Logger.Message($"{pawn.LabelShort}: still at or below threshold after {MaxPauseTicks} ticks (pause began on {paused.need}; {HeldByText(pawn, paused)}) - staying paused, sweep held");
        }

        // Split JobCondition into "that target didn't work out" (keep the
        // sweep, try the next one) and "something took this pawn away from
        // us" (stop - continuing would fight the player or the AI).
        //
        // InterruptForced moved into the recoverable set on 2026-09-19.
        // Verified from the IL, architecture section 14: every sweep job is
        // player-forced, and a player-forced job's own reservation can be
        // taken by ANOTHER player-forced job - ours or anyone else's -
        // which ends the holder's job with exactly this condition. The
        // user's words, answering the open question left at the end of
        // section 14: "If a resource needed to complete a job is consumed
        // by another job, the pawn should find the next closest resource of
        // that type and continue rather than abandon the job. This is
        // especially true of forced jobs." So this is no longer treated as
        // the player manually pulling the pawn away - it is coped with, the
        // same as any other target that stopped being workable. See
        // Notify_JobEnded for the dedicated retarget line this now writes.
        //
        // But InterruptForced is not ALWAYS a stolen target - a direct
        // player order replacing this pawn's job ends it with the identical
        // condition (section 16, "the hard part"). Verse.AI.
        // Job.playerInterruptedForced is vanilla's own way of telling them
        // apart. Verified 2026-09-20 by decompiling lib\Assembly-CSharp.dll
        // with ilspycmd (707,563 lines): Pawn_JobTracker.TryTakeOrderedJob's
        // replace-without-shift branch is the ONLY place in the whole
        // assembly that writes it - `curJob.playerInterruptedForced = true;`
        // on the pawn's OUTGOING job, immediately before
        // `curDriver.EndJobWith(JobCondition.InterruptForced)` ends it. The
        // reservation-steal path (ReservationManager.Reserve's player-forced
        // branch) ends the holder's job through
        // Pawn_JobTracker.EndCurrentOrQueuedJob -> EndCurrentJob directly and
        // never reads or writes the field. So false here (the common case)
        // means a teammate merely took the target - recoverable, same as
        // before. True means a direct player order took this pawn's job -
        // not recoverable, whether that order came through this mod's own
        // menu (JoinOrQueue's replace branch already handled that case
        // before a job was even touched, so this path is not reached for
        // it) or through anything else the player can do to a pawn -
        // matching the top-level rule that the player's own orders always
        // interrupt.
        //
        // InterruptOptional is left out on purpose: for a scanner order it
        // is handled two lines above (the 1500-tick expiry swap), and for
        // everything else it still means something else decided this pawn
        // should be doing something different - the same reasoning that
        // used to cover InterruptForced too. Errored means a genuine
        // exception in the job system, where retrying risks a loop rather
        // than a recovery.
        private static bool TargetFailureIsRecoverable(JobCondition condition, Job endedJob)
        {
            if (condition == JobCondition.InterruptForced)
            {
                return endedJob == null || !endedJob.playerInterruptedForced;
            }

            return condition == JobCondition.Incompletable       // target no longer workable
                || condition == JobCondition.QueuedNoLongerValid  // target invalidated before we got there
                || condition == JobCondition.ErroredPather;       // couldn't path to this one target
        }

        // resumedBecause names what the pawn is coming back from - "an area
        // wait" - and is folded into whichever assignment line this call
        // writes, so a resume costs no line of its own. Null on every call
        // that is a plain continuation. Added 2026-09-18, architecture
        // section 15. The need-pause resume and the workstation retry resume
        // already write their own line and do not use this.
        //
        // appendBehindCurrentJob is only ever true for a freshly joined
        // pawn's very first job on this order (BeginAreaSweep passes it
        // through from JoinOrQueue - see GiveJob). Every other caller
        // (a retry, a resume, a retarget after failure) defaults it false,
        // which is correct: by the time those run, this order's own prior
        // job on this pawn has already ended, so there is nothing of the
        // pawn's own to preserve. Added 2026-09-21.
        private void AssignNextTask(Pawn pawn, SweepOrder order, string resumedBecause = null, bool appendBehindCurrentJob = false, bool neverEndOrder = false)
        {
            string resumed = resumedBecause == null ? "" : $", resumed after {resumedBecause}";
            string queuedNote = appendBehindCurrentJob ? ", queued behind current job" : "";

            if (!(order.WorkGiverDef.Worker is WorkGiver_Scanner scanner))
            {
                RemoveSweep(pawn, "the WorkGiver is no longer a scanner");
                return;
            }

            // state can change between the tick check and here (downed by a
            // roof collapse mid-mining sweep is the obvious one)
            if (!PawnValidator.CanSweep(pawn, order.WorkGiverDef) || !pawn.Spawned || pawn.Map != map)
            {
                // RefusalReason gives the player's own wording - "is drafted",
                // "will never do butchering", "is not assigned to cooking".
                // Changed 2026-11-15 by order (Q58): a drafted pawn that is
                // otherwise fine is paused, not cleared.
                if (pawn.Drafted && pawn.Spawned && pawn.Map == map && !pawn.Dead && !pawn.Downed && !pawn.InMentalState)
                {
                    if (!pausedForNeed.ContainsKey(pawn))
                    {
                        PauseForDraft(pawn);
                    }

                    return;
                }

                string refusal = !pawn.Spawned || pawn.Map != map
                    ? "no longer on this map"
                    : PawnValidator.RefusalReason(pawn, order.WorkGiverDef) ?? "no longer eligible";

                // Two different things since 2026-09-13. A pawn that is gone,
                // down, broken or drafted is out of the work, and its queue
                // goes with the order. A pawn refused on work settings is
                // refused for THIS order's work type only, and the next
                // queued order may be one it can do. Section 12, decision 4.
                if (!pawn.Spawned || pawn.Map != map || pawn.Dead || pawn.Downed || pawn.InMentalState || pawn.Drafted)
                {
                    ClearSweeps(pawn, refusal);
                }
                else
                {
                    RemoveSweep(pawn, refusal);
                }
                return;
            }

            // 234.1b: a returned maker takes the bench between the replacement's jobs
            if (order.WorkstationTarget != null && !appendBehindCurrentJob && !neverEndOrder && TryHandBackToMaker(pawn, order))
            {
                return;
            }

            if (order.WorkstationTarget != null)
            {
                // resuming (or continuing) a workstation order - always the
                // same station, never a pool to draw from
                if (order.WorkstationTarget.Destroyed)
                {
                    RemoveSweep(pawn, "the station was destroyed");
                    return;
                }

                // Section 55 (2026-11-18): a finish order ends when its item is gone,
                // so the pawn is free; the vanilla haul of the product is a normal job.
                if (order.FinishUft != null && order.FinishUft.Destroyed)
                {
                    RemoveSweep(pawn, order.FinishUft.workLeft <= 0.5f
                        ? "finished (product made, by this pawn or another who took the item while it waited)"
                        : "the item was destroyed or cancelled before it was finished");
                    return;
                }

                // Section 39 review: the deferred end of a faulted trip is not
                // saved. After a load, a persistent target (transport pod)
                // that is no longer spawned ends the order here; a scanner
                // throw is bounded by the 5-throw streak below.
                if (VehicleCompat.IsPersistentTargetWork(order.WorkGiverDef)
                    && (!order.WorkstationTarget.Spawned || order.WorkstationTarget.Map != map))
                {
                    RemoveSweep(pawn, "the target is no longer spawned on this map");
                    return;
                }

                // WorkGiver_OperateScanner.JobOnThing has no null path - its
                // whole body is one JobMaker call - so the "station gave me
                // nothing, we are done" ending below is unreachable for a
                // scanner, and it would hand out jobs at an unpowered or
                // roofed-over machine forever. HasJobOnThing is the gate that
                // actually answers, and it is the same one the float menu
                // used to offer the order in the first place.
                if (ScannerCompat.IsScannerWork(order.WorkGiverDef)
                    && !scanner.HasJobOnThing(pawn, order.WorkstationTarget, true))
                {
                    // Q40, 2026-11-15, by order ("yes and pawn does other work while
                    // * order is paused"): a power loss pauses the order instead of
                    // ending it. The pawn is left to vanilla work; TryResumeFromNeed
                    // sends it back once the station has power again.
                    CompPowerTrader stationPower = order.WorkstationTarget.TryGetComp<CompPowerTrader>();
                    if (stationPower != null && !stationPower.PowerOn)
                    {
                        PauseForPower(pawn, order);
                        return;
                    }

                    RemoveSweep(pawn, $"{order.WorkstationTarget.LabelShort} can't be worked now");
                    return;
                }

                // whatever the pawn just finished, ask the station what it
                // wants next - the bill itself, the haul-off it insists on
                // first, or a refuel. The old code read a null here as the
                // end of the order; see WorkstationHadNoJob for why it
                // usually isn't one.
                // Order 4.1: a pawn that has filled up with its own items since
                // the order began leaves it, with the usual ORDER ended line.
                // neverEndOrder: the 60-tick stray-bill return must not end the
                // order from here; the pawn is left alone instead.
                if (neverEndOrder)
                {
                    // skipped: the check logs and messages on every call
                }
                else if (IsTooFullToLoad(pawn, order.WorkGiverDef, order.WorkstationTarget))
                {
                    RemoveSweep(pawn, $"too full of its own items to load {order.WorkstationTarget.LabelShort}");
                    return;
                }

                // Section 38: the ordered bill first; when it can no longer be
                // done (done, suspended, count reached, removed) the order
                // moves on to whatever the bench offers next and adopts that
                // bill as its current one.
                Job billJob = BillJobFor(scanner, pawn, order);
                if (billJob == null && order.BillLoadId != null && !FinishPending(order))
                {
                    billJob = scanner.JobOnThing(pawn, order.WorkstationTarget, true);
                }
                // Section 82: a parked bill is not proof that nothing can be done.
                if (billJob == null && order.WorkstationTarget is Building && !FinishPending(order))
                {
                    billJob = AskUnparked(scanner, pawn, order);
                }
                Job resumeJob = WrapForVehicleStuffing(pawn, billJob, order.WorkGiverDef, order.WorkstationTarget);
                if (resumeJob != null)
                {
                    string adopted = BillIdOf(billJob);
                    if (adopted != null)
                    {
                        order.BillLoadId = adopted;
                    }
                }
                // Section 82: no retries where no bill can be done.
                if (!neverEndOrder && TryReleaseNoBill(pawn, order, resumeJob))
                {
                    return;
                }
                if (resumeJob == null)
                {
                    WorkstationHadNoJob(pawn, order);
                    return;
                }

                // Section 33: do not take a bench a teammate holds.
                if (WaitIfBenchHeldByOther(pawn, order, resumeJob, false))
                {
                    return;
                }

                consecutiveFailures.Remove(pawn);
                ClearUncountedState(pawn);
                workstationRetryAt.Remove(pawn);

                // DescribeJob, not resumeJob.def.defName: for a bench order
                // the def is the word "DoBill" and the recipe is the thing
                // anyone reading this line wants. Architecture section 15.
                Logger.Message($"{pawn.LabelShort}: {DescribeJob(resumeJob)} at {order.WorkstationTarget.LabelShort} ({order.WorkGiverDef.defName}){resumed}{queuedNote}");
                ourJob[pawn] = resumeJob;
                bool given = GiveJob(pawn, resumeJob, appendBehindCurrentJob);

                // Review 2026-11-07, section 39: a job that throws while
                // starting (a transport pod with a broken load list: vanilla's
                // HaulToTransporter.Notify_Starting calls FindThingToLoad and
                // throws) was never counted on this path, so the order never
                // ended and every idle poll threw again. Same streak and
                // limit as the area path below.
                if (LastGiveJobThrew)
                {
                    LastGiveJobThrew = false;
                    giveJobThrowStreak.TryGetValue(pawn, out int benchStreak);
                    benchStreak++;
                    giveJobThrowStreak[pawn] = benchStreak;
                    if (benchStreak >= MaxGiveJobThrowsInARow)
                    {
                        giveJobThrowStreak.Remove(pawn);
                        Logger.Message($"{pawn.LabelShort}: starting the job at {order.WorkstationTarget.LabelShort} threw {benchStreak} times in a row - ending the {order.WorkGiverDef.defName} order");
                        RemoveSweep(pawn, $"job kept failing to start at {order.WorkstationTarget.LabelShort}: {LastGiveJobExceptionType}");
                    }
                    else
                    {
                        Logger.Message($"{pawn.LabelShort}: starting the job at {order.WorkstationTarget.LabelShort} threw (throw {benchStreak} of {MaxGiveJobThrowsInARow})");
                    }
                }
                // after the maker really has the job (234.1b); last, it gives other pawns jobs
                if (given)
                {
                    NoteMakerResumed(pawn, order);
                }
                return;
            }

            bool firefighting = FireCompat.IsFirefighting(order.WorkGiverDef);
            bool rescanned = false;

            // Section 58: follow a blueprint to its frame and note a finished one
            bool buildOrder = scanner is WorkGiver_DnblBuild;
            string buildNoJobReason = null;
            if (buildOrder)
            {
                NoteBuildProgress(pawn, order);
            }

            // Targets this pawn has already been refused for on THIS call.
            // They stay in the shared pool now (see the RemoveAt note below),
            // so without this we'd hand the same rejected target straight
            // back to the same pawn and spin.
            var refused = new HashSet<LocalTargetInfo>();

            // how many pooled targets answered null this call - reported once
            // at the end rather than one line per target, see below
            int noJobCount = 0;

            // Same treatment, and for the same reason. The refusal line below
            // used to name every skipped target and is O(pool x pawns) - and
            // unlike noJobCount it survived the 2026-09-03 fix, because at the
            // time HaulGeneral pooled few enough targets for it not to show.
            // Redirecting * haul orders to Pick Up And Haul on 2026-09-04
            // changed that: PUAH pools far more per pawn, one session emitted
            // 1101 [DoNotBeLazy] lines, and RimWorld's `Reached max messages
            // limit` cost the evidence for a player's own report.
            // FIFTH time. Counted by reason, reported once.
            var refusalCounts = new Dictionary<string, int>();

            // Section 75: why pooled targets answered null this call
            var noJobReasons = new NoJobReasons();
            bool deliveryOrder = IsConstructionDelivery(scanner);

            while (true)
            {
                // was: RemoveAt(i) up here, before asking for a job, so a
                // target that merely wasn't workable *by this pawn right
                // now* got destroyed for the whole group. With 9 pawns
                // hauling into one stockpile that's most of the pool - one
                // log had 37 discards against 32 assignments, and a meal one
                // pawn was refused was hauled fine by another a minute
                // later. Only claim a target once we actually have a job for
                // it; everything else is skipped, not consumed.
                int i = NextTargetIndex(order.ScanCenter, pawn.Position, order.SharedPool, refused, order.CenterOut);
                if (i < 0)
                {
                    // nothing left that this pawn hasn't already been refused.
                    // Rescan once per call: the pool is a snapshot from click
                    // time and a sweep runs for a long while, so work that
                    // appeared since - or that freed up while this pawn was
                    // paused for a need - is invisible otherwise. Used to be
                    // firefighting-only because fires spread. Turns out every
                    // sweep type needs it, most obviously a pawn coming back
                    // from a break into a pool the others already emptied.
                    if (rescanned)
                    {
                        break;
                    }

                    // One pawn, deliberately - the order's first scan asks
                    // the whole group, but this rescan runs because THIS
                    // pawn ran out. Targets only a teammate can do would not
                    // help it and would multiply the cost by the group; each
                    // teammate rescans for itself when it runs out.
                    // Architecture doc section 9.
                    rescanned = true;
                    AddNewTargets(order, TaskScanner.FindTargets(order.ScanCenter, order.ScanRadius, map, order.WorkGiverDef, pawn, 0, order.TargetFilter));
                    continue;
                }

                LocalTargetInfo target = order.SharedPool[i];

                // gone for good (hauled by someone else, mined out, filth
                // swept up by another pawn's batch job) vs merely not
                // available to this pawn this second (reserved, forbidden,
                // outside their allowed area, unreachable). Only the first
                // kind leaves the pool - conflating the two is what the
                // discard bug was.
                if (TargetIsGone(target) || IsRetired(order, target) || PaintWorkDone(order.WorkGiverDef, target))
                {
                    order.SharedPool.RemoveAt(i);
                    continue;
                }

                // Order 163.1a: this pawn has failed this target enough; it
                // stays in the pool for pawns that have not.
                if (IsRetiredFor(order, pawn, target))
                {
                    refusalCounts.TryGetValue("failed repeatedly by this pawn", out int seenFailed);
                    refusalCounts["failed repeatedly by this pawn"] = seenFailed + 1;
                    refused.Add(target);
                    continue;
                }

                // Section 74: a target this pawn just lost to another pawn is
                // not offered to it again for LostTargetQuietTicks.
                if (IsRecentlyLost(pawn, target, Find.TickManager.TicksGame))
                {
                    refusalCounts.TryGetValue("lost to another pawn a moment ago", out int seenLost);
                    refusalCounts["lost to another pawn a moment ago"] = seenLost + 1;
                    refused.Add(target);
                    continue;
                }

                string refusal = TargetRefusalReason(pawn, target, scanner, firefighting);
                if (refusal != null)
                {
                    // counted, NOT logged per target - see refusalCounts
                    refusalCounts.TryGetValue(refusal, out int seen);
                    refusalCounts[refusal] = seen + 1;
                    refused.Add(target);
                    continue;
                }

                // Section 75: everything it lacks is on its way. Asked before
                // the WorkGiver, whose forced answer ignores those pawns.
                if (deliveryOrder && target.HasThing && FullySuppliedByOthers(pawn, target.Thing))
                {
                    refusalCounts.TryGetValue(SuppliedByOthers, out int seenSupplied);
                    refusalCounts[SuppliedByOthers] = seenSupplied + 1;
                    refused.Add(target);
                    continue;
                }

                // must precede JobOnCell - this is the call that actually
                // bakes plantDefToSow into the job, so a stale value here is
                // what sends pawns to sow the wrong crop (or unzoned dirt)
                // and then fails them out on the walk over
                GrowerCompat.ResetWantedPlantDef(scanner);

                // Section 58: the vanilla construct workers say why they gave
                // no job (missing materials, reserved by, no path) only in
                // this static, so clear it first and keep the last one.
                // Every order since section 75: hauling says "no empty place".
                JobFailReason.Clear();

                // Section 75 review: a forced answer asks for the whole
                // amount, so with part of it on its way and little left in
                // stock it finds "no material" and stops there. Unforced
                // counts what is on its way. Asked first: the game keeps the
                // stock answer per material for the whole tick.
                Job job = deliveryOrder && target.HasThing && SomeMaterialOnTheWay(pawn, target.Thing)
                    ? scanner.JobOnThing(pawn, target.Thing, false) : null;
                if (job == null)
                {
                    JobFailReason.Clear();
                    job = target.HasThing ? scanner.JobOnThing(pawn, target.Thing, true) : scanner.JobOnCell(pawn, target.Cell, true);
                }

                // Section 75: take only what no other pawn is bringing.
                if (job != null && target.HasThing)
                {
                    job = DeliveryJobWithRoom(pawn, scanner, target.Thing, job, out bool supplied);
                    if (supplied)
                    {
                        refusalCounts.TryGetValue(SuppliedByOthers, out int seenSupplied);
                        refusalCounts[SuppliedByOthers] = seenSupplied + 1;
                        refused.Add(target);
                        continue;
                    }
                }

                if (job == null)
                {
                    // Section 74: the pawn that took this target finished it
                    if (order.PutBackAfterLoss.Contains(target) && PutBackWorkDone(target))
                    {
                        order.PutBackAfterLoss.Remove(target);
                        order.SharedPool.RemoveAt(i);
                        continue;
                    }

                    if (buildOrder && JobFailReason.HaveReason)
                    {
                        buildNoJobReason = JobFailReason.Reason;
                    }

                    // transient nearly every time - WorkGiver_Haul comes back
                    // null when every destination cell is reserved by a
                    // teammate. Leave it for whoever's free next.
                    //
                    // Counted, NOT logged per target. This line used to name
                    // every refusal and it is O(pool x pawns): one 359-target
                    // haul sweep emitted 964 lines, hit RimWorld's
                    // `Reached max messages limit`, and cost the session the
                    // evidence for the bug it was meant to help diagnose -
                    // the third time verbose logging has done that. The
                    // total is reported once, below, where it means
                    // something.
                    noJobCount++;
                    noJobReasons.Add(target);
                    refused.Add(target);
                    continue;
                }

                // Leave out every queued target another pawn has reserved,
                // BEFORE the job is issued. A sweep job is player-forced, and
                // ReservationManager.Reserve takes a player-forced job's
                // reservation from whoever holds it and ends that pawn's
                // whole job - silently, because it happens inside GiveJob
                // while AssigningJob is set. Seventeen pawns on one clean
                // order spent 2026-09-13 ending each other's jobs and never
                // cleaning the firefoam at the click. Architecture doc
                // section 14.
                int leftOut = DropQueuedTargetsReservedByOthers(pawn, job);
                if (leftOut > 0 && !job.targetA.IsValid && job.targetQueueA.Count == 0)
                {
                    // nothing left for this job to do - it would end
                    // Succeeded on its first toil. Treat the target as
                    // reserved, the same as TargetRefusalReason would.
                    refusalCounts.TryGetValue("reserved", out int seenReserved);
                    refusalCounts["reserved"] = seenReserved + 1;
                    refused.Add(target);
                    continue;
                }

                // Section 75: this pawn has no job yet and others are on their
                // way to the same container; look again at the next poll.
                if (!ReadyForSharedDelivery(pawn, job, appendBehindCurrentJob))
                {
                    areaRetryAt[pawn] = Find.TickManager.TicksGame + 1;
                    return;
                }

                order.SharedPool.RemoveAt(i);

                // plantDefToSow is the field the whole GrowerSow static-state
                // bug turned on, so name it explicitly - "which crop did we
                // actually tell them to plant, on which cell" is the single
                // most useful line in a sow trace
                // The cell and the two distances, added 2026-09-07. `target`
                // prints coordinates for a CELL target but only a label and
                // id for a THING target, so a tree-felling sweep left no
                // record of where anything was - and a report that jobs were
                // going to the pawn's own vicinity rather than the clicked
                // centre could be neither confirmed nor refuted from the log.
                // c= is distance from the order's scan centre, p= from the
                // pawn; under centre-out, c should climb as the sweep runs
                // and p should not.
                //
                // Cut on 2026-09-20 as one of two unthrottled lines, and
                // restored the same day - it was the only record of which
                // target a pawn was actually given, and losing it meant
                // "is she hauling farther out because the near stuff is
                // gone, or because something refused it" had no answer.
                // Fires once per job actually handed to a pawn, via the
                // return two statements below it - never once per candidate
                // looked at in the loop above.
                float fromCentre = (target.Cell - order.ScanCenter).LengthHorizontal;
                float fromPawn = (target.Cell - pawn.Position).LengthHorizontal;

                Logger.Message($"{pawn.LabelShort}: {DescribeJob(job)} on {target}"
                    + $" at {target.Cell} c={fromCentre:F0} p={fromPawn:F0}"
                    + $" for the {order.WorkGiverDef.defName} order"
                    + resumed
                    + queuedNote
                    + DescribeQueue(job)
                    + (leftOut > 0 ? $", {leftOut} reserved by others left out" : "")
                    + (order.CenterOut ? "" : " [pawn-nearest]")
                    + (job.plantDefToSow != null ? $" plant={job.plantDefToSow.defName}" : "")
                    + $" ({order.SharedPool.Count} left)"
                    // skips walked past on the way to this job, folded in
                    // rather than given a line of their own - otherwise the
                    // count is simply lost whenever the pawn does find work,
                    // which is most of the time
                    + RefusalSummary(refusalCounts));

                // WorkGiver answered "clear this blocker first" rather than
                // the work asked for (GrowerSow returns CutPlant/HaulAside).
                // Put the target back so the real work still happens once the
                // blocker's gone, instead of dropping the cell we just cleared.
                if (GrowerCompat.IsPreparatoryJob(job, target) && order.Requeued.Add(target))
                {
                    order.SharedPool.Add(target);
                }

                // The retry budget counts looks IN A ROW that found nothing.
                // It was documented that way from 2026-09-03 but never
                // cleared here, so it counted every wait in the whole sweep -
                // harmless while waiting was rare, and a pawn struck off
                // mid-sweep once reserved targets started waiting as well.
                // Architecture doc section 10.
                areaRetries.Remove(pawn);

                lastAssignedTarget[pawn] = target;
                ourJob[pawn] = job;
                NoteWorkJobHandedOut(pawn, job);
                GiveJob(pawn, job, appendBehindCurrentJob);

                // Added 2026-10-05. Seen 00:43:44 and 00:43:50 on a 12-pawn
                // ConstructDeliverResourcesToBlueprints order: handing Darcey
                // her job stole a reservation (every sweep job is
                // player-forced), the holder's reassignment reentrantly
                // stole one of Darcey's, and ReservationManager ended
                // Darcey's own half-started job - EndCurrentJob returned it
                // to the pool and Job.Clear emptied its targets - while her
                // own StartJob was still inside TryMakePreToilReservations,
                // which then threw (JobDriver_HaulToContainer.ThingToCarry,
                // targetA gone). That end was discarded by the IsBeingAssigned
                // guard, and the throw was caught in GiveJob, so nothing was
                // left to bring Darcey back: she went to DoBill and the
                // target she was given had left the pool. Put the target
                // back and ask again shortly, within the area-wait budget.
                if (LastGiveJobThrew)
                {
                    LastGiveJobThrew = false;
                    if (!IsRetired(order, target) && !order.SharedPool.Contains(target))
                    {
                        order.SharedPool.Add(target);
                    }

                    giveJobThrowStreak.TryGetValue(pawn, out int streak);
                    streak++;
                    giveJobThrowStreak[pawn] = streak;
                    if (streak >= MaxGiveJobThrowsInARow)
                    {
                        giveJobThrowStreak.Remove(pawn);
                        Logger.Message($"{pawn.LabelShort}: starting a job threw {streak} times in a row - taking the pawn off the {order.WorkGiverDef.defName} order, target {target} put back in the pool");
                        RemoveSweep(pawn, $"job kept failing to start: {LastGiveJobExceptionType}");
                    }
                    else
                    {
                        areaRetryAt[pawn] = Find.TickManager.TicksGame + GiveJobRetryTicks;
                        Logger.Message($"{pawn.LabelShort}: starting the job on {target} threw - target put back in the {order.WorkGiverDef.defName} pool, asking again in {GiveJobRetryTicks} ticks (throw {streak} of {MaxGiveJobThrowsInARow})");
                    }
                }
                else
                {
                    RecoverJobLostAtStart(pawn, order, job);
                }

                return;
            }

            // One line per call, naming each reason and how many targets it
            // accounted for - which is what the per-target version was
            // actually being read for anyway.
            //
            // Written only when the pawn is about to END its sweep since
            // 2026-09-13. On the wait path below the same summary rides on
            // the wait line, which is written at most once per order per
            // round - otherwise this line alone would still be one per pawn
            // per look. Section 12, Logging.
            // Change A, 2026-10-02. A pawn the sweep found nothing for that
            // is still carrying cargo DNBL itself stuffed into its inventory
            // is sent to deliver that cargo, then comes straight back to
            // this method when the delivery job ends. Only
            // CompDnblCargo-registered things, never the pawn's own items.
            if (TryStartCargoDelivery(pawn, order, noJobCount, refusalCounts))
            {
                return;
            }

            refusalCounts.TryGetValue("reserved", out int reservedCount);
            areaRetries.TryGetValue(pawn, out int tries);
            tries++;
            refusalCounts.TryGetValue("lost to another pawn a moment ago", out int lostCount);
            // Section 74: work reserved by other pawns, or lost to one a
            // moment ago, clears on its own; it earns the longer wait.
            // Section 75: so does a frame whose materials are on their way.
            refusalCounts.TryGetValue(SuppliedByOthers, out int suppliedCount);
            bool othersHold = reservedCount > 0 || lostCount > 0 || suppliedCount > 0;
            bool poolBusy = order.SharedPool.Count > 0 && (noJobCount > 0 || othersHold);
            bool willWait = poolBusy && (tries <= MaxAreaRetries || (othersHold && tries <= MaxReservedRetries));
            if (refusalCounts.Count > 0 && !willWait)
            {
                Logger.Message($"{pawn.LabelShort}: skipped{RefusalSummary(refusalCounts)} ({order.WorkGiverDef.defName})");
            }

            // TWO DIFFERENT ENDINGS, and collapsing them into one is the
            // bug this split fixes. The pool still holding targets means the
            // work is still there and this pawn simply cannot take any of it
            // *this second* - almost always because teammates have every
            // destination cell reserved. Striking the pawn off the sweep for
            // that is what produced "haul until done stopped and left things
            // in the radius that could be hauled": the pool survived, the
            // workers did not, and once every pawn had walked an inert pool
            // the order was over with hundreds of haulables still lying
            // there.
            //
            // The same distinction the target path already makes (see
            // TargetIsGone) - gone for good, versus not available right now -
            // finally applied to pawns as well.
            //
            // A target a teammate has RESERVED counts here too, since
            // 2026-09-13 - architecture doc section 10. It used to fall
            // through to "nothing left within N" below: 111 of the 132 such
            // endings in that day's log came straight after a skip line
            // whose only reason was "reserved". Pick Up And Haul reserves a
            // whole queue of stacks per job, so most of a group haul's pool
            // is reserved by someone for seconds at a time. CanReserve is
            // false here only when another pawn holds the target (the pawn
            // is spawned and TargetIsGone has already pruned the rest -
            // read in the decompiled ReservationManager), and that always
            // ends: the holder takes the thing, which despawns it and
            // TargetIsGone drops it next look, or lets it go. The other
            // refusals - forbidden, allowed area, unreachable - are about
            // this pawn and do not clear on their own, so they still end it.
            if (poolBusy)
            {
                if (willWait)
                {
                    areaRetries[pawn] = tries;
                    int now = Find.TickManager.TicksGame;
                    areaRetryAt[pawn] = now + AreaRetryTicks;

                    // Was one line per look, per pawn: about 130 in five
                    // minutes for 13 pawns on one pool on 2026-09-13. Now at
                    // most one per order per AreaRetryTicks - the first wait
                    // of a round writes it, the rest are counted and the
                    // count rides on the next line written. Only the log
                    // changes; every pawn still waits. Worded exactly as
                    // before up to the try count, so existing test entries
                    // still match. Section 12, Logging.
                    if (now < order.NextWaitLogTick)
                    {
                        order.WaitsNotLogged++;
                        LogPassedOverOnce(pawn, order, noJobCount, refusalCounts);
                        return;
                    }

                    // this pawn is named on the wait line below, which counts
                    // as its one explanation for this sweep
                    passedOverLogged.Add(pawn);

                    string waitingOn = reservedCount == 0
                        ? $"all {noJobCount} of {order.SharedPool.Count} pooled targets refused"
                        : $"{reservedCount} of {order.SharedPool.Count} pooled targets reserved by others, {noJobCount} refused";
                    if (suppliedCount > 0)
                    {
                        waitingOn += $", {suppliedCount} already being supplied by others";
                    }
                    string unlogged = order.WaitsNotLogged == 0
                        ? ""
                        : $" (and {order.WaitsNotLogged} more wait{(order.WaitsNotLogged == 1 ? "" : "s")} on this order since the last such line)";
                    Logger.Message($"{pawn.LabelShort}: {waitingOn} ({order.WorkGiverDef.defName}), staying in the sweep, looking again in {AreaRetryTicks} ticks (try {tries})"
                        + unlogged
                        + RefusalSummary(refusalCounts)
                        + (buildNoJobReason != null ? $"; last refusal: {buildNoJobReason}" : "")
                        + noJobReasons.Describe(pawn));

                    order.NextWaitLogTick = now + AreaRetryTicks;
                    order.WaitsNotLogged = 0;
                    return;
                }

                RemoveSweep(pawn, (othersHold
                        ? $"no target could be taken in {tries - 1} waits of {AreaRetryTicks} ticks (about {(tries - 1) * AreaRetryTicks / 2500} in-game hours); of {order.SharedPool.Count} left, {reservedCount + lostCount + suppliedCount} are held or supplied by other pawns"
                        : $"pool still inert after {tries - 1} tries ({order.SharedPool.Count} targets)")
                    + (buildNoJobReason != null ? $"; last refusal: {buildNoJobReason}" : "")
                    + noJobReasons.Describe(pawn));
                return;
            }

            // Pool's empty even after a rescan - or holds only targets this
            // pawn cannot take for a reason that does not clear on its own
            // (forbidden, unreachable, or, since order 163.1a, failed by this
            // pawn MaxTargetFailures times; those stay for teammates). This
            // pawn is done, and this is the real ending. Said nothing at all until now, so a sweep
            // ending looked exactly like a pawn wandering off for no reason;
            // seven pawns in the 08-22 log ended here with a bare
            // "job ended Succeeded" as their last line.
            // Order 163.1a: say so when targets were dropped after failures.
            RemoveSweep(pawn, $"nothing left within {order.ScanRadius} of {order.ScanCenter}" + DroppedAfterFailuresNote(order, pawn));
        }

        // Change A. Sends a passed-over pawn to storage with the cargo DNBL
        // registered in its inventory (CompDnblCargo). Vanilla's
        // UnloadYourInventory cannot be pointed at specific things -
        // JobDriver_UnloadYourInventory (decompiled) takes
        // pawn.inventory.FirstUnloadableThing while UnloadEverything is set,
        // which would also empty the pawn's own medicine and food - so the
        // existing stuffing delivery path is used, in its "cargo only" mode
        // (JobDriver_StuffAndHaul.IsCargoDeliveryJob). Returns true when a
        // delivery job was started; the caller then leaves the pawn
        // registered and un-waited, and the job's end (recorded in ourJob)
        // goes back through AssignNextTask. A pawn over capacity with no
        // DNBL cargo is left alone and says so once per sweep.
        private bool TryStartCargoDelivery(Pawn pawn, SweepOrder order, int noJobCount, Dictionary<string, int> refusalCounts)
        {
            CompDnblCargo cargoComp = pawn.GetComp<CompDnblCargo>();
            if (cargoComp == null || pawn.inventory == null)
            {
                return false;
            }

            Thing first = null;
            int stacks = 0;
            foreach (Thing held in cargoComp.Carrying())
            {
                if (pawn.inventory.innerContainer.Contains(held))
                {
                    stacks++;
                    if (first == null)
                    {
                        first = held;
                    }
                }
            }

            if (first == null)
            {
                bool over = MassUtility.GearAndInventoryMass(pawn) > MassUtility.Capacity(pawn);
                if (over && overloadedOwnItemsLogged.Add(pawn))
                {
                    Logger.Message($"{pawn.LabelShort}: overloaded with its own items ({MassUtility.GearAndInventoryMass(pawn):F1} of {MassUtility.Capacity(pawn):F1} kg) and no DNBL cargo - inventory left untouched, staying in the {order.WorkGiverDef.defName} sweep");
                }

                return false;
            }

            int now = Find.TickManager.TicksGame;
            if (cargoUnloadAt.TryGetValue(pawn, out int notBefore) && now < notBefore)
            {
                return false;
            }

            cargoUnloadAt[pawn] = now + CargoUnloadQuietTicks;

            Job job = JobMaker.MakeJob(DnblJobDefOf.StuffAndHaul, first);
            job.count = first.stackCount;
            job.haulMode = HaulMode.ToCellStorage;
            job.playerForced = true;

            Logger.Message($"{pawn.LabelShort}: passed over by the {order.WorkGiverDef.defName} sweep while carrying {stacks} stack(s) of stuffed cargo ({noJobCount} targets answered no job)"
                + RefusalSummary(refusalCounts) + " - sending it to storage to unload, then back to the sweep");

            // recorded before GiveJob, same as every forced job here, so
            // TryReportForeignJob does not read it as a player order
            ourJob[pawn] = job;
            GiveJob(pawn, job, false, "unload stuffed cargo");
            return true;
        }

        // One line per pawn per sweep saying why the sweep found it nothing
        // and left it on vanilla's own jobs: the refusal counts, how many
        // pooled targets answered "no job", and what the pawn is carrying
        // against what it can carry (an overloaded pawn is refused every
        // haul). The wait line is throttled per ORDER, so under a busy
        // sweep most pawns were passed over without a word. Added
        // 2026-10-02. MassUtility.GearAndInventoryMass and Capacity are
        // public statics in RimWorld.MassUtility.
        private void LogPassedOverOnce(Pawn pawn, SweepOrder order, int noJobCount, Dictionary<string, int> refusalCounts)
        {
            if (!passedOverLogged.Add(pawn))
            {
                return;
            }

            string load = "";
            try
            {
                int stacks = pawn.inventory?.innerContainer?.Count ?? 0;
                load = $"; carrying {MassUtility.GearAndInventoryMass(pawn):F1} of {MassUtility.Capacity(pawn):F1} kg ({stacks} inventory stack{(stacks == 1 ? "" : "s")})";
            }
            catch (Exception)
            {
                // load is context only - never let it stop the sweep
            }

            Logger.Message($"{pawn.LabelShort}: passed over by the {order.WorkGiverDef.defName} sweep - no job found among {order.SharedPool.Count} pooled targets, {noJobCount} answered no job"
                + RefusalSummary(refusalCounts)
                + load
                + " (staying in the sweep; one line per pawn per sweep)");
        }

        // " - skipped 52 reserved, 3 forbidden", or "" when nothing was
        // skipped. Reasons, not targets: a target name per skip is what blew
        // RimWorld's message cap five sessions running, and the reason is the
        // part anyone was ever reading.
        private static string RefusalSummary(Dictionary<string, int> counts)
        {
            if (counts == null || counts.Count == 0)
            {
                return "";
            }

            var parts = new List<string>();
            foreach (KeyValuePair<string, int> pair in counts)
            {
                parts.Add($"{pair.Value} {pair.Key}");
            }

            return " - skipped " + string.Join(", ", parts.ToArray());
        }

        // A workstation order has no pool to fall back on, so a null answer
        // from the station used to end it on the spot. Most nulls are
        // temporary - see WorkstationRetryTicks - so ask again shortly
        // instead, unless the bench genuinely has no work queued, which is
        // the ending "until the bills are done" is supposed to have.
        //
        // BillStack.AnyShouldDoNow is vanilla's own "is anything on this
        // bench worth doing" test (verified as a no-argument property in this
        // build). It accounts for suspended bills and for a repeat count
        // already met, and it is deliberately not affected by the ingredient
        // cooldown - which is exactly the distinction needed here.
        private void WorkstationHadNoJob(Pawn pawn, SweepOrder order)
        {
            string station = order.WorkstationTarget.LabelShort;

            if (VehicleCompat.IsPersistentTargetWork(order.WorkGiverDef))
            {
                // The vehicle equivalent of the bill test below: either the
                // cargo the player asked to have loaded is still outstanding,
                // or it is not. A null JobOnThing on top of an outstanding
                // manifest means the items are unreachable, forbidden, or
                // already in a teammate's arms - all worth another look
                // shortly rather than an ending.
                if (!VehicleCompat.WantsMoreCargo(order.WorkGiverDef, order.WorkstationTarget))
                {
                    RemoveSweep(pawn, $"nothing left to load at {station}");
                    return;
                }
            }
            else if (!(order.WorkstationTarget is IBillGiver billGiver)
                || billGiver.BillStack == null
                || (!billGiver.BillStack.AnyShouldDoNow && !FinishPending(order)))
            {
                RemoveSweep(pawn, $"no bills left at {station}");
                return;
            }

            // Section 78 (Q214.1-A, settled 2026-12-21): a bench with no power (its own,
            // or a solar flare, which makes CompPowerTrader.PowerOn false through
            // PowerNet) releases the pawn from the order. The try is not counted; the
            // bench remembers the order and PollPowerRelease assigns a pawn by the
            // always-use rules when power returns. The scanner power pause is separate.
            if (!VehicleCompat.IsPersistentTargetWork(order.WorkGiverDef)
                && order.WorkstationTarget is IBillGiver powerGiver
                && order.WorkstationTarget is Building_WorkTable powerBench
                && !powerBench.Destroyed && powerBench.Spawned
                && !powerBench.CanWorkWithoutPower
                && !powerGiver.CurrentlyUsableForBills())
            {
                CompPowerTrader benchPower = powerBench.TryGetComp<CompPowerTrader>();
                if (benchPower != null && !benchPower.PowerOn)
                {
                    ReleaseForPower(pawn, order, map.gameConditionManager.ElectricityDisabled(map)
                        ? "electricity cut by a game condition such as a solar flare" : "the bench has no power");
                    return;
                }
            }

            // Section 80: a finish order whose item or bench another pawn holds waits like
            // section 33 (unbounded, retry clock, one line per quiet period); not counted.
            if (!VehicleCompat.IsPersistentTargetWork(order.WorkGiverDef) && FinishPending(order))
            {
                string finishWhy = FinishRefusalText(pawn, order, out Pawn finishHolder);
                if (finishHolder != null)
                {
                    int waitNow = Find.TickManager.TicksGame;
                    workstationRetryAt[pawn] = waitNow + WorkstationRetryTicks;
                    if (!heldBenchLogAt.TryGetValue(order, out int waitQuiet) || waitNow >= waitQuiet)
                    {
                        heldBenchLogAt[order] = waitNow + UncountedLogQuietTicks;
                        Logger.Message($"{pawn.LabelShort}: finish order at {station} held back - {finishWhy}; try not counted, asking again in {WorkstationRetryTicks} ticks ({order.WorkGiverDef.defName})");
                    }
                    return;
                }
            }

            // Section 32. For vehicle loading, say why Vehicle Framework had
            // nothing for this pawn, and do not count the try as a failure
            // while the vehicle is visibly still being loaded.
            string refusal = null;
            string uncountedBecause = VehicleClaims.LastRefusedByClaims
                ? "other pawns already carry everything it still wants (section 45)" : null;
            if (VehicleCompat.IsCargoLoadingWork(order.WorkGiverDef) && VehicleCompat.IsVehicle(order.WorkstationTarget))
            {
                Thing vehicle = order.WorkstationTarget;

                int pendingNow = VehicleCompat.PendingCargoCount(vehicle);
                int others = VehicleCompat.OtherPawnsLoading(pawn, vehicle);
                bool fell = lastPendingSeen.TryGetValue(pawn, out KeyValuePair<int, int> seen)
                    && seen.Key == vehicle.thingIDNumber && pendingNow >= 0 && pendingNow < seen.Value;
                lastPendingSeen[pawn] = new KeyValuePair<int, int>(vehicle.thingIDNumber, pendingNow);

                if (uncountedBecause == null && (others > 0 || fell))
                {
                    uncountedBecause = others > 0
                        ? $"{others} other pawn(s) are loading it"
                        : "its pending cargo fell since the last try";
                }
            }

            if (uncountedBecause != null)
            {
                // The try is not counted, but the retry clock still runs.
                workstationRetryAt[pawn] = Find.TickManager.TicksGame + WorkstationRetryTicks;
                int now = Find.TickManager.TicksGame;
                if (!uncountedLogAt.TryGetValue(order, out int quietUntil) || now >= quietUntil)
                {
                    uncountedLogAt[order] = now + UncountedLogQuietTicks;
                    refusal = VehicleCompat.DescribeRefusal(pawn, order.WorkstationTarget);
                    Logger.Message($"{pawn.LabelShort}: no job at {station}, try not counted - {uncountedBecause}; {refusal}; asking again in {WorkstationRetryTicks} ticks");
                }
                return;
            }

            if (VehicleCompat.IsCargoLoadingWork(order.WorkGiverDef) && VehicleCompat.IsVehicle(order.WorkstationTarget))
            {
                refusal = VehicleCompat.DescribeRefusal(pawn, order.WorkstationTarget);
            }

            consecutiveFailures.TryGetValue(pawn, out int failures);
            failures++;
            if (failures >= MaxConsecutiveFailures)
            {
                // Logging only: why each bill and the bench gave this pawn no job (SweepManager.AlwaysUse.cs).
                string benchWhy = LogBenchGaveNoJob(pawn, order, $"the order ends, {failures} tries in a row gave no job");
                RemoveSweep(pawn, $"{station} gave no job {failures} times running" + (benchWhy != null ? ": " + benchWhy : "") + (refusal != null ? $" ({refusal})" : ""));
                return;
            }

            if (failures == 1)
            {
                LogBenchGaveNoJob(pawn, order, "first failed try of a run");
            }
            consecutiveFailures[pawn] = failures;
            workstationRetryAt[pawn] = Find.TickManager.TicksGame + WorkstationRetryTicks;
            Logger.Message($"{pawn.LabelShort}: no job at {station} (try {failures}), asking again in {WorkstationRetryTicks} ticks" + (refusal != null ? $" - {refusal}" : ""));
        }

        // A bench another pawn holds is not taken. Added 2026-10-30,
        // architecture doc section 33.
        //
        // WorkGiver_DoBill.JobOnThing passes `forced` to CanReserve as
        // ignoreOtherReservations, and ours is always forced, so a bench a
        // teammate is working comes back as a job anyway. Handing it over
        // makes ReservationManager.Reserve take the bench from the holder
        // and end its job with InterruptForced - and the holder's own next
        // forced DoBill takes it back. Two pawns on the same bench did this
        // every ~2 minutes and no bill ever finished. Ingredients are not
        // the problem: vanilla's finder already uses pawn.CanReserve(t) with
        // defaults, so it never picks a held stack.
        //
        // True when the job targets the order's bill bench and another pawn
        // holds that bench. The pawn then waits and asks again after
        // WorkstationRetryTicks; the try is not counted as a failure, so the
        // order does not end for it. An order has exactly one bench, so
        // there is no other bench of the order to try. One log line per
        // order per UncountedLogQuietTicks (own dictionary, heldBenchLogAt).
        //
        // queuedBehindCurrent: the order was shift-queued behind the pawn's
        // current job. No retry clock is set then - a retry would call
        // AssignNextTask with no append flag and GiveJob would replace the
        // pawn's current (possibly player-forced) job. Without the clock,
        // Notify_JobEnded hands the order its first job through
        // AssignNextTask when the current job succeeds with an empty queue,
        // as it does for any queued work; TryResumeIdle covers the rest.
        private bool WaitIfBenchHeldByOther(Pawn pawn, SweepOrder order, Job job, bool queuedBehindCurrent)
        {
            Thing bench = order.WorkstationTarget;
            if (!(bench is IBillGiver) || job == null || job.targetA.Thing != bench
                || map.reservationManager.CanReserve(pawn, bench))
            {
                return false;
            }

            int now = Find.TickManager.TicksGame;
            if (!queuedBehindCurrent)
            {
                workstationRetryAt[pawn] = now + WorkstationRetryTicks;
            }
            else if (pawn.jobs?.curJob != null)
            {
                awaitingCurrentJob[pawn] = pawn.jobs.curJob;
            }

            if (!heldBenchLogAt.TryGetValue(order, out int quietUntil) || now >= quietUntil)
            {
                heldBenchLogAt[order] = now + UncountedLogQuietTicks;
                Pawn holder = map.reservationManager.FirstRespectedReserver(bench, pawn);
                Logger.Message($"{pawn.LabelShort}: {DescribeJob(job)} at {bench.LabelShort} held back - "
                    + $"{(holder != null ? holder.LabelShort : "another pawn")} holds it; "
                    + (queuedBehindCurrent
                        ? $"queued behind the pawn's current job, which is not interrupted; asked again when it ends"
                        : $"asking again in {WorkstationRetryTicks} ticks")
                    + $" ({order.WorkGiverDef.defName})");
            }

            return true;
        }

        // The pool is built at sweep start as every target ANY pawn on the
        // order can do (2026-09-13, architecture doc section 9), so a target
        // in it may be one only a teammate can do. That is why the pawn is
        // asked here, and why a refusal leaves the target for someone else.
        // Everything re-checked here is something that can differ per pawn
        // (allowed area, reachability) or drift while the sweep runs (the
        // target getting destroyed, forbidden, reserved, or its zone's sow
        // toggle being switched off mid-sweep).
        // Returns null when the pawn can work this target, otherwise the
        // name of the check that said no.
        //
        // (was a bare bool. Refusals used to consume the target, so a wrong
        // one only cost you that target and nothing was traced; now they
        // leave it in the pool for someone else, and "nobody will take this
        // and no line says why" is a worse hole than the noise. Constant
        // strings - nothing allocates on the happy path.)
        private string TargetRefusalReason(Pawn pawn, LocalTargetInfo target, WorkGiver_Scanner scanner, bool firefighting)
        {
            Area allowed = pawn.playerSettings?.AreaRestrictionInPawnCurrentMap;

            // checked for both target kinds up front: a fire that starts
            // after the pool was built is exactly the case the scan-time
            // filter can't catch, and a sweep can run for a long while.
            // Obviously exempt when the fire is the point.
            if (!firefighting && TaskScanner.TargetIsBurning(target, map))
            {
                return "burning";
            }

            if (target.HasThing)
            {
                Thing thing = target.Thing;
                if (thing == null || thing.Destroyed || thing.Map != map)
                {
                    return "gone";
                }
                if (thing.IsForbidden(pawn))
                {
                    return "forbidden";
                }
                if (allowed != null && !allowed[thing.Position])
                {
                    return "outside allowed area";
                }
                if (!GrowerCompat.CanReachTarget(pawn, thing, scanner))
                {
                    return "unreachable";
                }
                return map.reservationManager.CanReserve(pawn, thing) ? null : "reserved";
            }

            // cell target (e.g. an empty tile waiting to be sown) - no
            // Thing to check Destroyed/forbidden on, just bounds + area +
            // sow gates + reachability + reservation
            IntVec3 cell = target.Cell;
            if (!cell.InBounds(map))
            {
                return "out of bounds";
            }
            if (allowed != null && !allowed[cell])
            {
                return "outside allowed area";
            }
            if (!GrowerCompat.SowSettingsAllow(scanner, cell, map))
            {
                return "sow settings";
            }
            if (!GrowerCompat.CanReachTarget(pawn, cell, scanner))
            {
                return "unreachable";
            }
            // PaintFloor's driver reserves on the Floor layer, and both floor
            // paint WorkGivers test that layer in HasJobOnCell; a null-layer
            // CanReserve does not see it (ReservationManager only counts a
            // reservation on the same layer). Added 2026-11-18.
            if ((scanner is WorkGiver_PaintFloor || scanner is WorkGiver_RemovePaintFloor)
                && !map.reservationManager.CanReserve(pawn, target, 1, -1, ReservationLayerDefOf.Floor))
            {
                return "reserved";
            }
            return map.reservationManager.CanReserve(pawn, target) ? null : "reserved";
        }

        // A paint target whose designation is gone is finished - painted or
        // cleared by a teammate's batch job, or undesignated by the player.
        // A cell or a building survives its work, so TargetIsGone never
        // prunes it, and vanilla's paint JobOnCell/JobOnThing add the asked
        // target without checking it: the stale entry became a job that
        // fetched dye and painted nothing. Added 2026-11-18, section 56.
        private bool PaintWorkDone(WorkGiverDef def, LocalTargetInfo target)
        {
            WorkGiver worker = def?.Worker;
            DesignationManager designations = map.designationManager;
            if (worker is WorkGiver_PaintFloor)
            {
                return !target.HasThing && designations.DesignationAt(target.Cell, DesignationDefOf.PaintFloor) == null;
            }
            if (worker is WorkGiver_RemovePaintFloor)
            {
                return !target.HasThing && designations.DesignationAt(target.Cell, DesignationDefOf.RemovePaintFloor) == null;
            }
            if (worker is WorkGiver_PaintBuilding)
            {
                return target.HasThing && designations.DesignationOn(target.Thing, DesignationDefOf.PaintBuilding) == null;
            }
            if (worker is WorkGiver_RemovePaintBuilding)
            {
                return target.HasThing && designations.DesignationOn(target.Thing, DesignationDefOf.RemovePaintBuilding) == null;
            }
            return false;
        }

        // Section 58. A * build pawn asking for its next task: if the target it
        // was last sent to has since been destroyed, say what became of it. A
        // blueprint that took a delivery is replaced by a Frame (a new Thing),
        // so the frame is put into the pool now rather than waiting for a
        // rescan; a frame that was finished is replaced by the building. One
        // line per such event - BuildNoted stops a retry repeating it.
        private void NoteBuildProgress(Pawn pawn, SweepOrder order)
        {
            try
            {
                if (!lastAssignedTarget.TryGetValue(pawn, out LocalTargetInfo last) || !last.HasThing)
                {
                    return;
                }

                Thing prev = last.Thing;
                if (prev == null || !prev.Destroyed || !order.BuildNoted.Add(prev.thingIDNumber))
                {
                    return;
                }

                IntVec3 pos = prev.Position;
                if (!pos.InBounds(map))
                {
                    return;
                }

                if (prev is Blueprint blueprint)
                {
                    Frame frame = null;
                    foreach (Thing th in pos.GetThingList(map))
                    {
                        if (th is Frame f && f.def.entityDefToBuild == blueprint.def.entityDefToBuild)
                        {
                            frame = f;
                            break;
                        }
                    }

                    if (frame == null)
                    {
                        Logger.Message($"{pawn.LabelShort}: * build - blueprint {prev.LabelShort} at {pos} is gone and no frame stands there (cancelled, or built with no frame stage)");
                        return;
                    }

                    AddNewTargets(order, new List<LocalTargetInfo> { frame });
                    Logger.Message($"{pawn.LabelShort}: * build - blueprint {prev.LabelShort} at {pos} became a frame, followed to {frame.LabelShort} ({order.SharedPool.Count} in the pool)");
                    return;
                }

                if (prev is Frame doneFrame)
                {
                    BuildableDef built = GenConstruct.BuiltDefOf(doneFrame.def);
                    bool standing = false;
                    if (built is TerrainDef terrain)
                    {
                        standing = map.terrainGrid.TerrainAt(pos) == terrain;
                    }
                    else
                    {
                        foreach (Thing th in pos.GetThingList(map))
                        {
                            if (th.def == built)
                            {
                                standing = true;
                                break;
                            }
                        }
                    }

                    Logger.Message(standing
                        ? $"{pawn.LabelShort}: * build - frame {prev.LabelShort} at {pos} is complete, {built?.label} stands"
                        : $"{pawn.LabelShort}: * build - frame {prev.LabelShort} at {pos} is gone without a {built?.label} standing (construction failed or was cancelled)");
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"{Logger.Who(pawn)}: * build progress note threw, ignored: {ex.Message}");
            }
        }

        // Only the target actually ceasing to exist. Everything else that
        // can stop a pawn working a target - reserved, forbidden, out of
        // area, unreachable, sow toggle flipped - can come back, and lives
        // in TargetRefusalReason instead. Split out when the pool stopped
        // being consumed on failure: something has to still prune the
        // corpses or a long sweep walks past dead entries forever.
        private bool TargetIsGone(LocalTargetInfo target)
        {
            if (!target.HasThing)
            {
                return !target.Cell.InBounds(map);
            }

            Thing thing = target.Thing;
            return thing == null || thing.Destroyed || !thing.Spawned || thing.Map != map;
        }

        // Rescans used to be append-only, which was safe when a target left
        // the pool the moment it was handed out. It isn't now - a rescan
        // finds everything still sitting there and would double it every
        // time. Only take what we don't already have.
        // (IsRetired is above, next to NoteTargetFailure - order 163.1a.)
        private void AddNewTargets(SweepOrder order, List<LocalTargetInfo> found)
        {
            if (found == null || found.Count == 0)
            {
                return;
            }

            var have = new HashSet<LocalTargetInfo>(order.SharedPool);
            foreach (LocalTargetInfo target in found)
            {
                // A retired target is found by every rescan for as long as it
                // exists, which is precisely how it got handed out forty
                // times. This is the gate that matters; the pool-walk check
                // is only there for a copy that slipped in earlier.
                if (IsRetired(order, target))
                {
                    continue;
                }

                if (have.Add(target))
                {
                    order.SharedPool.Add(target);
                }
            }
        }

        // Centre-out: the target nearest the cell the player clicked wins,
        // and the pawn's own position only separates targets that tie on
        // that. Was nearest-to-pawn until 2026-08-27, which meant a group
        // sweep dissolved into each pawn tidying whatever was under its own
        // feet and the pile the player actually pointed at got cleared
        // whenever. The pool empties in rings now.
        //
        // Ties are common rather than exotic - a radial scan produces plenty
        // of cells the same distance from centre - so the tie-break earns
        // its keep: it stops two pawns racing for the same ring cell when
        // one of them is standing next to a different one.
        //
        // Known cost, accepted deliberately (see architecture doc section 0,
        // TOP PRIORITY item A): a pawn can walk past a target beside them to
        // reach one closer to the click. sweepRadius bounds it - trivial at
        // the default 16, visible at the maximum 50.
        //
        // skip = targets this pawn has already been refused this call. -1
        // means the pool holds nothing left for them.
        // The only place sweep order is decided. centerOut ranks by distance
        // from the clicked cell (the pawn only breaks ties); otherwise it's
        // the pre-08-27 rule, nearest to the pawn, ignoring the click. Which
        // one applies is stamped on the order at click time - see
        // SweepOrder.CenterOut.
        //
        // Same loop for both rather than two: the pawn distance is needed in
        // either case, so the modes differ only in which value ranks and
        // which one is the tie-break.
        // What a multi-target job actually claimed, added 2026-09-07.
        //
        // Pick Up And Haul's HaulToInventory job does not carry one thing, it
        // fills the pawn's inventory from a QUEUE and then makes a single
        // delivery run. Our pool gives out one entry per assignment, so on
        // 2026-09-07 a 285-target haul sweep with 43 pawns fell by eleven
        // across fifty-six assignments and nothing in the log said why - the
        // other stacks were claimed inside the job, invisible to us, and then
        // skipped by everyone else as "reserved". Peak that session: 225 of
        // 285 targets reserved.
        //
        // Read off vanilla's own Job fields (targetQueueA / countQueue,
        // verified against lib\Assembly-CSharp.dll), so this names no Pick Up
        // And Haul type and stays a soft dependency - the same rule
        // PuahCompat, VehicleCompat and RimWarReader follow. Empty string for
        // an ordinary single-target job, so no other sweep gains a character.
        private static string DescribeQueue(Job job)
        {
            int queued = job?.targetQueueA?.Count ?? 0;
            if (queued == 0)
            {
                return "";
            }

            int total = 0;
            if (job.countQueue != null)
            {
                for (int i = 0; i < job.countQueue.Count; i++)
                {
                    total += job.countQueue[i];
                }
            }

            return total > 0
                ? $" +{queued} queued ({total} items)"
                : $" +{queued} queued";
        }

        // Removes from the job's target queue A every target another pawn has
        // reserved, and returns how many went. Added 2026-09-13, architecture
        // doc section 14.
        //
        // WHY. WorkGiver_CleanFilth.JobOnThing (and GrowerHarvest.JobOnCell)
        // fill the queue with forced: true, which their HasJobOn* passes to
        // CanReserve as ignoreOtherReservations - so a teammate's targets get
        // in. The driver then calls ReserveAsManyAsPossible over the queue,
        // and for a player-forced job Verse.AI.ReservationManager.Reserve
        // does not skip a held target: it takes it and calls
        // EndCurrentOrQueuedJob(InterruptForced) on the holder. Read in the
        // decompiled assembly, not remembered.
        //
        // Only a queue with no countQueue. Without counts the entries are
        // independent targets and any can go; with counts (Pick Up And Haul)
        // each target is paired with a count by index, and that driver was
        // not read. CanReserve with its defaults is exactly what
        // ReserveAsManyAsPossible reserves with, and it answers true for the
        // pawn's own reservations.
        private int DropQueuedTargetsReservedByOthers(Pawn pawn, Job job)
        {
            List<LocalTargetInfo> queue = job.targetQueueA;
            if (queue == null || queue.Count == 0)
            {
                return 0;
            }

            // PaintFloor and PaintBuilding carry one countQueue entry: the dye
            // to pick up, one per queued A target (vanilla JobOnCell/JobOnThing,
            // read 2026-11-18). Their JobOnCell/JobOnThing fill the queue with
            // forced: true, so teammates' targets get in exactly as above.
            // Drop those and lower the dye count to match. PaintFloor's driver
            // reserves on the Floor layer. Added 2026-11-18, section 56.
            if (job.def == JobDefOf.PaintFloor || job.def == JobDefOf.PaintBuilding)
            {
                ReservationLayerDef layer = job.def == JobDefOf.PaintFloor ? ReservationLayerDefOf.Floor : null;
                int had = queue.Count;
                queue.RemoveAll(queued => !map.reservationManager.CanReserve(pawn, queued, 1, -1, layer));
                int dropped = had - queue.Count;
                if (dropped > 0 && job.countQueue != null && job.countQueue.Count > 0)
                {
                    job.countQueue[0] = Math.Max(1, job.countQueue[0] - dropped);
                }
                return dropped;
            }

            if (job.countQueue != null && job.countQueue.Count > 0)
            {
                return 0;
            }

            int before = queue.Count;
            queue.RemoveAll(queued => !map.reservationManager.CanReserve(pawn, queued));
            return before - queue.Count;
        }

        private static int NextTargetIndex(IntVec3 center, IntVec3 pawnPos, List<LocalTargetInfo> pool, HashSet<LocalTargetInfo> skip, bool centerOut)
        {
            // LengthHorizontalSquared is int on IntVec3, so these compare
            // exactly and the tie-break branch is a real equality, not a
            // float one that never fires
            int best = -1;
            int bestPrimary = 0;
            int bestSecondary = 0;

            for (int i = 0; i < pool.Count; i++)
            {
                if (skip.Contains(pool[i]))
                {
                    continue;
                }

                IntVec3 cell = pool[i].Cell;
                int fromCenter = (cell - center).LengthHorizontalSquared;
                int fromPawn = (cell - pawnPos).LengthHorizontalSquared;

                int primary = centerOut ? fromCenter : fromPawn;
                int secondary = centerOut ? fromPawn : fromCenter;

                if (best < 0
                    || primary < bestPrimary
                    || (primary == bestPrimary && secondary < bestSecondary))
                {
                    best = i;
                    bestPrimary = primary;
                    bestSecondary = secondary;
                }
            }

            return best;
        }
    }
}
