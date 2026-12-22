using System.Collections.Generic;
using RimWorld;
using Verse;
using Verse.AI;
using DoNotBeLazy.Core;

namespace DoNotBeLazy.Components
{
    // Section 81 (Q224.5-B, 2026-12-21): a queued "Prioritize ..." order includes the
    // follow-on work vanilla does at that spot. TryTakeOrderedJobPrioritizedWork sets
    // mindState.priorityWork at the click, also for a queued order; JobGiver_Work
    // (emergency) then issues forced jobs, itself as giver, until it finds none and
    // clears the mark (30,000 ticks at most).
    public partial class SweepManager
    {
        // Q224.6, OPEN with the user. true: the queued order and its follow-on work go
        // before hunger and tiredness, as vanilla does. false: the need steps run.
        private static readonly bool QueuedWorkBeforeNeeds = true;

        // A mark set at the click, held off while the order's own step still runs, so
        // follow-on work cannot start before the queued job has run.
        private struct ParkedMark
        {
            public IntVec3 Cell;
            public WorkGiverDef Giver;
        }

        private readonly Dictionary<Pawn, ParkedMark> parkedMarks = new Dictionary<Pawn, ParkedMark>();

        // Pawns whose queued order left a live mark: the pause stays while it is live.
        private readonly HashSet<Pawn> followOnPawns = new HashSet<Pawn>();

        private readonly Dictionary<Pawn, int> followOnLogged = new Dictionary<Pawn, int>();

        // Only priorityWork makes JobGiver_Work hand out a forced job.
        private static bool IsFollowOnJob(Job job)
        {
            return job != null && job.playerForced && job.jobGiver is JobGiver_Work && !IsModIssued(job);
        }

        internal bool QueuedWorkGoesFirst(Pawn pawn)
        {
            return QueuedWorkBeforeNeeds && PlayersQueuedOrder(pawn, out _);
        }

        // A player order waiting in the queue itself.
        private static bool HasQueuedPlayerJob(Pawn pawn)
        {
            JobQueue queue = pawn.jobs?.jobQueue;
            for (int i = 0; queue != null && i < queue.Count; i++)
            {
                Job queued = queue[i]?.job;
                if (queued != null && queued.playerForced && !IsModIssued(queued))
                {
                    return true;
                }
            }

            return false;
        }

        // True while the queued order's follow-on work can still come. Ends with
        // vanilla's clear, its 30,000 tick expiry, or the pawn left wandering.
        private bool FollowOnWorkLive(Pawn pawn)
        {
            if (!followOnPawns.Contains(pawn))
            {
                return false;
            }

            PriorityWork mark = pawn.mindState?.priorityWork;
            if (mark == null || !mark.IsPrioritized)
            {
                followOnPawns.Remove(pawn);
                return false;
            }

            JobDef def = pawn.jobs?.curJob?.def;
            if ((def == JobDefOf.Wait_Wander || def == JobDefOf.GotoWander) && !HasQueuedPlayerJob(pawn))
            {
                mark.Clear();
                followOnPawns.Remove(pawn);
                return false;
            }

            return true;
        }

        // The 60-tick pass, for a pawn holding an order.
        private void ParkEarlyMark(Pawn pawn)
        {
            Job current = pawn.jobs?.curJob;
            bool queued = HasQueuedPlayerJob(pawn);
            if (parkedMarks.ContainsKey(pawn))
            {
                // the order it belongs to is gone (player cleared the queue)
                if (!queued && !StartedFromQueue(pawn, current))
                {
                    parkedMarks.Remove(pawn);
                    return;
                }

                // started without a job end (no postfix): give it back here
                if (StartedFromQueue(pawn, current))
                {
                    RestoreMarkAtStart(pawn);
                    return;
                }

                // a later click set a new mark: that one replaces the held one
                if (pawn.mindState?.priorityWork.IsPrioritized != true)
                {
                    return;
                }
                parkedMarks.Remove(pawn);
            }

            PriorityWork mark = pawn.mindState?.priorityWork;
            if (!queued || mark == null || !mark.IsPrioritized || StartedFromQueue(pawn, current) || followOnPawns.Contains(pawn))
            {
                return;
            }

            parkedMarks[pawn] = new ParkedMark { Cell = mark.Cell, Giver = mark.WorkGiver };
            mark.Clear();
            Logger.Message($"{pawn.LabelShort}: the queued order's follow-on work ({parkedMarks[pawn].Giver?.defName}) is held until that order has run");
        }

        private void RestoreParkedMark(Pawn pawn)
        {
            if (parkedMarks.TryGetValue(pawn, out ParkedMark parked))
            {
                parkedMarks.Remove(pawn);
                if (parked.Giver != null)
                {
                    pawn.mindState?.priorityWork.Set(parked.Cell, parked.Giver);
                }
            }
        }

        // A held mark goes back when the queued job starts, so that no way of ending
        // that job can lose it. A newer click's mark wins.
        private void RestoreMarkAtStart(Pawn pawn)
        {
            if (!parkedMarks.ContainsKey(pawn) || !StartedFromQueue(pawn, pawn.jobs?.curJob))
            {
                return;
            }

            if (pawn.mindState?.priorityWork.IsPrioritized == true)
            {
                parkedMarks.Remove(pawn);
            }
            else
            {
                RestoreParkedMark(pawn);
            }

            if (pawn.mindState?.priorityWork.IsPrioritized == true)
            {
                followOnPawns.Add(pawn);
            }
        }

        // JobTrackerPatch prefix, before vanilla picks the pawn's next job.
        internal void NoteJobEnding(Pawn pawn, Job job, JobCondition condition)
        {
            LogFollowOn(pawn, job);
            if (!StartedFromQueue(pawn, job))
            {
                return;
            }

            // InterruptForced: a draft, the clear button or a new order - nothing to
            // add; the mark was already given back when the job started.
            if (condition == JobCondition.InterruptForced)
            {
                return;
            }

            if (!HasQueuedPlayerJob(pawn))
            {
                RestoreParkedMark(pawn);
                if (pawn.mindState?.priorityWork.IsPrioritized == true)
                {
                    followOnPawns.Add(pawn);
                }
            }
        }

        // Once per follow-on job.
        private void LogFollowOn(Pawn pawn, Job job)
        {
            if (!IsFollowOnJob(job) || (followOnLogged.TryGetValue(pawn, out int seen) && seen == job.loadID))
            {
                return;
            }

            followOnLogged[pawn] = job.loadID;
            Logger.Message($"{pawn.LabelShort}: follow-on work of a prioritized order: {DescribeJob(job)}");
            Logger.Order($"ORDER {OrderIdFor(pawn)} paused: {pawn.LabelShort} (follow-on work {DescribeJob(job)})");
        }

        // The order goes on (or goes): a mark left over must not act later.
        internal void ClearFollowOnWork(Pawn pawn)
        {
            parkedMarks.Remove(pawn);
            followOnPawns.Remove(pawn);
            pawn.mindState?.priorityWork.Clear();
        }

        // A new * order starting now: an earlier click's mark must not act under it.
        private void ForgetOldMark(Pawn pawn)
        {
            if (!HasQueuedPlayerJob(pawn))
            {
                ClearFollowOnWork(pawn);
            }
        }

        // Only used when QueuedWorkBeforeNeeds is false: a need job would clear the
        // queue and cut a running player order, so both are set aside and put back.
        private List<QueuedJob> TakePlayerJobs(Pawn pawn)
        {
            var kept = new List<QueuedJob>();
            Job current = pawn.jobs?.curJob;
            if (StartedFromQueue(pawn, current))
            {
                kept.Add(new QueuedJob(current.Clone(), JobTag.Misc));
            }

            JobQueue queue = pawn.jobs?.jobQueue;
            for (int i = (queue?.Count ?? 0) - 1; i >= 0; i--)
            {
                Job queued = queue[i]?.job;
                if (queued != null && queued.playerForced && !IsModIssued(queued))
                {
                    kept.Insert(current != null && kept.Count > 0 && kept[0].job.loadID == current.loadID ? 1 : 0, queue.Extract(queued));
                }
            }

            return kept;
        }
    }
}
