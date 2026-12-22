// using System.Collections.Generic;  // was for the EndingJobs dict, __state replaced it
using HarmonyLib;
using Verse;
using Verse.AI;
using DoNotBeLazy.Components;

namespace DoNotBeLazy.Patches
{
    // Postfix on Pawn_JobTracker.EndCurrentJob - the single point where a
    // sweep pawn's current task finishes. Every ended job is handed to
    // SweepManager.Notify_JobEnded, which owns the whole decision: resume a
    // paused pawn, chain to the next target, re-ask a workstation, or end
    // the sweep.
    //
    // Workstation continuation used to live here and was gated on
    // endedJob.def == JobDefOf.DoBill, re-asking the scanner for another job
    // on endedJob.targetA and returning before Notify_JobEnded saw it. That
    // gate is why bill sweeps stopped after a single bill (fixed
    // 2026-08-30): WorkGiver_DoBill.TryStartNewDoBillJob hands back a
    // HaulToCell rather than a DoBill whenever finished product is still on
    // the bench - the normal state right after a bill - so the haul-off's
    // end missed the branch and fell through to an unconditional
    // RemoveSweep. It now lives in SweepManager.AssignNextTask, which
    // re-asks order.WorkstationTarget whatever the pawn just finished, and
    // reaching it through Notify_JobEnded means the need-pause check runs
    // first (it did not before, so a bill sweep could out-argue a meal).
    //
    // curJob is cleared (and can already be replaced by a new job) partway
    // through EndCurrentJob's own body, so the Prefix captures it before
    // that happens and the Postfix reads it back via Harmony's __state.
    // Only its existence is read now - a null curJob means there was no job
    // to end and so nothing for a sweep to react to - but the capture is
    // still the only way to know that from a postfix.
    //
    // (was a static Dictionary<Pawn_JobTracker, Job> keyed on the instance -
    // EndCurrentJob nests, so an inner call overwrote and then removed the
    // outer call's entry and the outer postfix saw nothing. __state is
    // per-call so nesting is a non-issue, and nothing leaks if a postfix
    // never runs.)
    //
    // Depends on SweepManager (Phase 3), which must expose:
    //   bool TryGetActiveSweep(Pawn pawn, out SweepOrder order)
    //   void Notify_JobEnded(Pawn pawn, JobCondition condition, Job endedJob)
    //   void Notify_JobEndDiscarded(Pawn pawn, Job endedJob, JobCondition condition)
    [HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.EndCurrentJob))]
    public static class JobTrackerPatch
    {
        // What the Prefix captures. The Job reference alone is not enough:
        // EndCurrentJob returns the ended job to the pool (CleanupCurrentJob,
        // canReturnToPool true), and Job.Clear() resets playerForced and
        // playerInterruptedForced and nulls def. By the time the Postfix runs
        // the flag is always false and DescribeJob says "no job" - which is
        // why Notify_JobEnded's playerInterruptedForced check never fired in
        // a game, and a player-forced order (Be Lazy's Get Rec'd) did not end
        // a sweep. Verified 2026-10-02 by decompiling Pawn_JobTracker and
        // Job.Clear. The flag is read here, before the job is pooled.
        public struct EndedJobState
        {
            public Job job;
            public bool playerInterruptedForced;
            // section 44: name of the automatic fight/flee response this job was, read before the job is pooled
            public string automaticResponse;
            // 2026-11-18 logging standard: what a DoBill job was (bill, counts,
            // ingredient, product), read before the job is pooled.
            public string benchInfo;
            // 2026-12-19, section 74 review: is this the live job the order
            // handed out, its load id and its def. The Postfix cannot ask:
            // the job is pooled by then and vanilla's replacement job is
            // normally the SAME object (the pool is last in, first out).
            public bool wasOrderJob;
            // Section 81: the ended job was stamped as this mod's (need job, meal,
            // given-back job, order step), read before the job is pooled.
            public bool wasModIssued;
            // Section 81: the ended job was a player's queued order (or its
            // finalizer), read before the job is pooled.
            public bool wasFromQueue;
            public int loadID;
            public JobDef def;
            // 2026-12-19, section 75: what the order's job was and why it
            // ended, and set when another pawn made it pointless.
            public string endDetail;
            public string supersededBy;
        }

        [HarmonyPriority(Priority.First)]
        public static void Prefix(Pawn_JobTracker __instance, Pawn ___pawn, JobCondition condition, out EndedJobState __state)
        {
            Job cur = __instance.curJob;
            // 2026-11-23: job-loop history keeps how each job ended; read here
            // because the job is pooled (def nulled) by the Postfix.
            JobLoopWatch.Notify_JobEnding(___pawn, cur, condition);
            // Section 44: only a pawn holding an order needs the name; the
            // lookup is a dictionary read, the name is built after it.
            Pawn holder = ___pawn;
            SweepManager manager = holder?.Map?.GetComponent<SweepManager>();
            bool holdsOrder = manager != null && manager.TryGetActiveSweep(holder, out _);
            __state = new EndedJobState
            {
                job = cur,
                playerInterruptedForced = cur != null && cur.playerInterruptedForced,
                automaticResponse = holdsOrder ? SweepManager.AutomaticResponseName(cur) : null,
                benchInfo = holdsOrder ? SweepManager.BenchJobInfo(cur) : null,
                wasOrderJob = holdsOrder && manager.IsLiveOrderJob(holder, cur),
                wasModIssued = holdsOrder && SweepManager.IsModIssued(cur),
                wasFromQueue = holdsOrder && manager.StartedFromQueue(holder, cur),
                loadID = cur != null ? cur.loadID : -1,
                def = cur?.def
            };
            // Section 81: may give a held priority mark back before the next job is chosen.
            if (holdsOrder)
            {
                manager.NoteJobEnding(holder, cur, condition);
            }
            if (__state.wasOrderJob && condition != JobCondition.Succeeded && !SweepManager.IsBeingAssigned(holder))
            {
                __state.endDetail = SweepManager.DescribeOrderJobEnd(holder, cur, __instance.curDriver, condition, out __state.supersededBy);
            }
        }

        public static void Postfix(JobCondition condition, Pawn ___pawn, EndedJobState __state)
        {
            Job endedJob = __state.job;

            Pawn pawn = ___pawn;
            if (pawn == null || endedJob == null)
            {
                return;
            }

            Map map = pawn.Map;
            if (map == null)
            {
                return;
            }

            SweepManager sweepManager = map.GetComponent<SweepManager>();

            // Section 81: before anything reads the pawn's new job.
            sweepManager?.NoteQueueFinalizer(pawn, __state.loadID, __state.wasFromQueue);

            // cheap early-out: EndCurrentJob fires for every pawn on the map
            // and almost none of them are sweeping. Notify_JobEnded does the
            // same lookup, so this only saves the call.
            if (sweepManager == null || !sweepManager.TryGetActiveSweep(pawn, out _))
            {
                return;
            }

            // we're inside our own TryTakeOrderedJob - this job end is the
            // interrupt we caused, not the pawn finishing something. Acting
            // on it cancels the sweep we're in the middle of handing out.
            //
            // Narrowed 2026-09-19 from one static bool for the whole game to
            // one entry per pawn (SweepManager.IsBeingAssigned) - see the
            // Dictionary<Pawn, int> and comments in SweepManager.cs. Before
            // the narrowing this check ignored EVERY pawn's job ending while
            // ANY pawn was being handed a job, so the sweep went on believing
            // it held a pawn whose job was long over. That lost Pelican on
            // 2026-09-17 (39 pawns handed a packing order in one second) and
            // a tamed kangaroo on 2026-09-19, confirmed live. Now this only
            // swallows THIS pawn's own job ending, caused by THIS pawn's own
            // assignment - the case GiveJob, EndSweepAndJob and PauseForNeed
            // rely on. A different pawn's job ending during the same window
            // (for example, a player-forced job stealing its reservation and
            // ending its job with JobCondition.InterruptForced - verified
            // from the IL of ReservationManager.Reserve and
            // Pawn_JobTracker.TryTakeOrderedJob) now falls through to
            // Notify_JobEnded below, exactly as any other job ending does.
            // Architecture sections 14 and 15.
            //
            // The order of the checks moved for it: the sweep lookup happens
            // first now, so nothing at all is said about a pawn this mod does
            // not hold, which is almost every pawn on the map.
            if (SweepManager.IsBeingAssigned(pawn))
            {
                sweepManager.Notify_JobEndDiscarded(pawn, endedJob, condition);
                sweepManager.NoteEndedDuringHandOut(pawn, __state.loadID, condition);
                return;
            }

            // Section 81: vanilla's EndCurrentJob copies playerForced onto the finalizer
            // job of the job that ended (the haul that returns a read book, baby care)
            // and starts it with no job giver. A finalizer of a job this mod issued is
            // ours, not a player's order. Player orders always start from the queue
            // (ThinkNode_QueuedJob passes itself as the giver), so a null giver cannot
            // be one.
            Job nowOn = pawn.jobs?.curJob;
            if ((__state.wasModIssued || __state.wasOrderJob) && nowOn != null && nowOn.playerForced
                && nowOn.jobGiver == null && nowOn.loadID != __state.loadID && !SweepManager.IsModIssued(nowOn))
            {
                SweepManager.NoteModIssued(nowOn);
            }

            sweepManager.Notify_JobEnded(pawn, condition, endedJob, __state.playerInterruptedForced, __state.automaticResponse, __state.wasOrderJob, __state.loadID, __state.def, __state.endDetail, __state.supersededBy);
            if (__state.benchInfo != null) sweepManager.LogBenchJobEnd(pawn, condition, __state.benchInfo);
        }
    }
}
