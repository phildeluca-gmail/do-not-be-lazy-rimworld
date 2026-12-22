using System.Collections.Generic;
using Verse;
using Verse.AI;
using DoNotBeLazy.Core;

namespace DoNotBeLazy.Components
{
    // Section 81 (Q224.1-A, 2026-12-21): a player's order that had to wait in the
    // pawn's job queue (Shift-queued, or given while the job could not be cut off,
    // such as a drug) pauses the * order; the * order goes on, under the same ORDER
    // id, once nothing of the player's runs or waits. A player's order that cuts the
    // current job off at once still ends the * order: vanilla marks the job it cut
    // (playerInterruptedForced), checked first in Notify_JobEnded.
    // No Harmony patch; the pause record is the need pause's, so it is saved and
    // restored with it, and Job.jobGiver (which says "from the queue") is saved by
    // vanilla.
    public partial class SweepManager
    {
        private const string QueuedOrderPauseLabel = "Queued order";

        // The load id of the finalizer job of a queued player order, per pawn.
        // Vanilla starts it (book put away, baby put down) with playerForced
        // copied and no job giver. Only that one job is accepted: OrderArrest
        // starts a direct order with no giver too. Saved with the pawn's row.
        private readonly Dictionary<Pawn, int> queueFinalizers = new Dictionary<Pawn, int>();

        // A running player order that vanilla took from the job queue, or its finalizer.
        internal bool StartedFromQueue(Pawn pawn, Job job)
        {
            return job != null && job.playerForced && !IsModIssued(job)
                && (job.jobGiver is ThinkNode_QueuedJob
                    || IsFollowOnJob(job)
                    || (queueFinalizers.TryGetValue(pawn, out int id) && id == job.loadID));
        }

        // Called by JobTrackerPatch after each job end, before the end is handled.
        // Drops the record when that job was the finalizer, and records the new
        // job when the ended one was a queued order and this is its finalizer.
        internal void NoteQueueFinalizer(Pawn pawn, int endedLoadID, bool endedFromQueue)
        {
            if (queueFinalizers.TryGetValue(pawn, out int id) && id == endedLoadID)
            {
                queueFinalizers.Remove(pawn);
            }

            Job now = pawn.jobs?.curJob;
            if (activeSweeps.ContainsKey(pawn))
            {
                LogFollowOn(pawn, now);
            }
            if (endedFromQueue && now != null && now.playerForced && now.jobGiver == null
                && now.loadID != endedLoadID && !IsModIssued(now))
            {
                queueFinalizers[pawn] = now.loadID;
                Logger.Message($"{pawn.LabelShort}: {DescribeJob(now)} finishes the player's queued order; it counts as part of it");
            }

            // Section 81: the job now current may be the queued order starting.
            RestoreMarkAtStart(pawn);
        }

        // True while a player's order that had to wait is waiting or running;
        // player is that job.
        internal bool PlayersQueuedOrder(Pawn pawn, out Job player)
        {
            player = null;

            // Section 38 item 6: an unpaused order's own job still waits in the queue behind it.
            // IsModIssued checks the load id, so a pooled Job reused for the
            // player's order does not count as ours.
            if (!pausedForNeed.ContainsKey(pawn) && ourJob.TryGetValue(pawn, out Job mine) && mine != null && IsModIssued(mine) && JobIsQueued(pawn, mine))
            {
                return false;
            }

            Job current = pawn.jobs?.curJob;
            // Section 35: the job a held-bench order is already waiting on is
            // handled by that wait.
            if (StartedFromQueue(pawn, current)
                && !(awaitingCurrentJob.TryGetValue(pawn, out Job awaited) && ReferenceEquals(current, awaited)))
            {
                player = current;
                return true;
            }

            JobQueue queue = pawn.jobs?.jobQueue;
            for (int i = 0; queue != null && i < queue.Count; i++)
            {
                Job queued = queue[i]?.job;
                if (queued != null && queued.playerForced && !IsModIssued(queued))
                {
                    player = queued;
                    return true;
                }
            }

            // Q224.5-B: between follow-on jobs the order is still the player's.
            if (current != null && FollowOnWorkLive(pawn))
            {
                player = current;
                return true;
            }

            return false;
        }

        // Asked at a job end and by the tick pass: pause the order when the pawn
        // is off the order's own step and a player's queued order waits or runs.
        // While the order's own step is still running nothing changes.
        private bool TryPauseForPlayersOrder(Pawn pawn, SweepOrder order)
        {
            if (pausedForNeed.ContainsKey(pawn) || goneTargetHold.ContainsKey(pawn) || pawn.Drafted
                || IsModIssued(pawn.jobs?.curJob) || !PlayersQueuedOrder(pawn, out Job player))
            {
                return false;
            }

            PauseForPlayersOrder(pawn, order, player);
            return true;
        }

        // Ends no job and touches nothing of the player's. The order's own queued
        // steps are held as in a need pause; the retry clocks and return marks are
        // dropped so none of them hands out work over the player's order.
        private void PauseForPlayersOrder(Pawn pawn, SweepOrder order, Job player)
        {
            int startTick = Find.TickManager.TicksGame;
            HoldQueuedSteps(pawn);
            heldInterruptedJob.Remove(pawn);
            ourJob.Remove(pawn);
            workstationRetryAt.Remove(pawn);
            areaRetryAt.Remove(pawn);
            awaitingCurrentJob.Remove(pawn);
            vanillaRestInterruption.Remove(pawn);
            returnAfterAuto.Remove(pawn);
            scannerReturn.Remove(pawn);
            scannerReturnWatch.Remove(pawn);
            lastReportedForeignJob.Remove(pawn);
            pausedForNeed[pawn] = new PauseInfo
            {
                tick = startTick,
                need = QueuedOrderPauseLabel,
                lastForceCheckTick = startTick
            };
            queuedOrderHoldLogged[pawn] = player.loadID;
            if (pawn.mindState?.priorityWork.IsPrioritized == true)
            {
                followOnPawns.Add(pawn);
            }
            Logger.Message($"{pawn.LabelShort}: paused - the player's queued order {DescribeJob(player)} goes first; the {order.WorkGiverDef.defName} order is kept and goes on when it is done");
            Logger.Order($"ORDER {OrderIdFor(pawn)} paused: {pawn.LabelShort} (player's queued order {DescribeJob(player)} goes first)");
        }
    }
}
