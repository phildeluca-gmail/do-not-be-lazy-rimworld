using System;
using System.Collections.Generic;
using RimWorld;
using Verse;
using Verse.AI;
using DoNotBeLazy.Core;

namespace DoNotBeLazy.Components
{
    // Section 74 (2026-12-19): a target lost to another pawn is not a strike
    // against the order. See dnbl-architecture.md section 74 for the fault
    // (a * haul order ended with 119 items left after eight such losses).
    //
    // No new Harmony patch (JobTrackerPatch's Prefix hands over more of what it
    // already read). No LOCKED code is edited.
    public partial class SweepManager
    {
        // Losses in a row (no success in between) that are retargeted on the
        // spot. The third and later wait first. Two, because a retarget that
        // is itself lost in the same tick is the start of a steal storm, and
        // the chain inside one tick is thereby at most two re-hands.
        private const int FreeLossesBeforeBackoff = 2;

        // Wait after the third loss in a row, doubling each further loss up
        // to the limit: 60, 120, 240, 480, 600 ticks. The limit is the same
        // length as an area wait (AreaRetryTicks) so a backed-off pawn looks
        // again no later than any waiting pawn does.
        private const int LossBackoffBaseTicks = 60;
        private const int LossBackoffMaxTicks = 600;

        // How long a target this pawn lost is not offered to it again. The
        // holder normally finishes or drops it inside this.
        private const int LostTargetQuietTicks = 600;

        // Waits of AreaRetryTicks while the only work left is reserved by
        // other pawns: 25 x 600 = 15000 ticks, six in-game hours. The wait
        // that applies when nothing is reserved stays MaxAreaRetries.
        private const int MaxReservedRetries = 25;

        // Log throttle for loss and back-off lines, per pawn.
        private const int LossLogQuietTicks = 600;

        // Load id of the job lastAssignedTarget belongs to. An ended job with
        // another id (a cargo delivery, a job restored from a save) says
        // nothing about that target.
        private readonly Dictionary<Pawn, int> lastAssignedJobId = new Dictionary<Pawn, int>();

        // Tick of the first failure in the current run of real failures.
        private readonly Dictionary<Pawn, int> failureRunStart = new Dictionary<Pawn, int>();

        // Targets lost to another pawn, per pawn, with the tick until which
        // they are not offered again.
        private readonly Dictionary<Pawn, Dictionary<LocalTargetInfo, int>> lostTargets =
            new Dictionary<Pawn, Dictionary<LocalTargetInfo, int>>();

        // Losses in a row per pawn; cleared by any success and by the order ending.
        private readonly Dictionary<Pawn, int> lossStreak = new Dictionary<Pawn, int>();

        // Pawns waiting out a back-off, so the first hand-out afterwards can say so once.
        private readonly Dictionary<Pawn, int> backedOffAt = new Dictionary<Pawn, int>();

        // Load id and condition of the area job of this pawn that ended while
        // this mod was still handing it out (JobTrackerPatch throws those ends
        // away). RecoverJobLostAtStart reads how its job ended from here.
        private readonly Dictionary<Pawn, KeyValuePair<int, JobCondition>> endedAtStart =
            new Dictionary<Pawn, KeyValuePair<int, JobCondition>>();

        internal void NoteEndedDuringHandOut(Pawn pawn, int loadID, JobCondition condition)
        {
            // Ends nest: the job our hand-out replaced reports its end last.
            if (lastAssignedJobId.TryGetValue(pawn, out int sentId) && sentId == loadID)
            {
                endedAtStart[pawn] = new KeyValuePair<int, JobCondition>(loadID, condition);
            }
        }

        private struct LossLogInfo
        {
            public int nextLogTick;
            public int suppressed;
        }

        private readonly Dictionary<Pawn, LossLogInfo> lossLogs = new Dictionary<Pawn, LossLogInfo>();

        // Called where the order's own job is handed out (area path).
        private void NoteWorkJobHandedOut(Pawn pawn, Job job)
        {
            lastAssignedJobId[pawn] = job.loadID;
            if (backedOffAt.TryGetValue(pawn, out int since))
            {
                backedOffAt.Remove(pawn);
                int now = Find.TickManager.TicksGame;
                lossLogs.TryGetValue(pawn, out LossLogInfo info);
                if (now >= info.nextLogTick)
                {
                    Logger.Message($"{pawn.LabelShort}: back-off over after {now - since} ticks - taking work from the order again");
                    info.nextLogTick = now + LossLogQuietTicks;
                    lossLogs[pawn] = info; // suppressed is kept for the next loss line
                }
            }
        }

        // Called from RemoveSweep's cleanup list and anywhere the order's
        // state for a pawn is dropped.
        private void ClearLossState(Pawn pawn)
        {
            lastAssignedJobId.Remove(pawn);
            failureRunStart.Remove(pawn);
            lostTargets.Remove(pawn);
            lossStreak.Remove(pawn);
            backedOffAt.Remove(pawn);
            lossLogs.Remove(pawn);
            endedAtStart.Remove(pawn);
        }

        // The pawn's job right now is the very job this mod recorded in ourJob.
        // Three tests, because vanilla pools Job objects: the reference, the
        // forced flag (every job we give has it, vanilla's own never do) and
        // the issued mark, which is bound to the load id. Only true answers
        // before EndCurrentJob pools the job, so JobTrackerPatch asks it in
        // its Prefix.
        internal bool IsLiveOrderJob(Pawn pawn, Job job)
        {
            return job != null && job.playerForced
                && ourJob.TryGetValue(pawn, out Job mine) && ReferenceEquals(mine, job)
                && IsModIssued(job);
        }

        // ourJob also holds the meal, sleep, drug and recreation jobs given
        // for a need; those are not the order's work. Drops the recorded
        // target when the ended job is not the one that was sent to it.
        private bool IsOrderWorkJobEnd(Pawn pawn, int endedLoadID, JobDef endedDef)
        {
            if (endedDef == null || endedDef == JobDefOf.Ingest || endedDef == JobDefOf.LayDown || endedDef.joyKind != null)
            {
                return false;
            }

            if (!lastAssignedJobId.TryGetValue(pawn, out int sentId) || sentId != endedLoadID)
            {
                lastAssignedTarget.Remove(pawn);
            }

            return true;
        }

        // A need pause gives back a copy of the order's job under a new load
        // id; it is still the job for the recorded target.
        private void NoteGivenBackJob(Pawn pawn, Job job)
        {
            if (lastAssignedTarget.ContainsKey(pawn))
            {
                lastAssignedJobId[pawn] = job.loadID;
            }
        }

        // The player's own forced job is running or queued on this pawn. An
        // order must not hand out work over it: TryTakeOrderedJob clears the
        // pawn's job queue.
        private static bool PlayerJobWaiting(Pawn pawn)
        {
            Job cur = pawn.jobs?.curJob;
            if (cur != null && cur.playerForced && !IsModIssued(cur))
            {
                return true;
            }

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

        // A put-back target that answers "no job": has the pawn that took it
        // finished it? A haulable is done when it lies in its best storage;
        // otherwise storage may only be full or reserved for now. A blueprint
        // or frame may be waiting for material. Anything else (a sown cell, a
        // harvested plant) has no job because there is none left. Dropping is
        // never final: a rescan finds the target again if work returns.
        private static bool PutBackWorkDone(LocalTargetInfo target)
        {
            Thing thing = target.HasThing ? target.Thing : null;
            if (thing is IConstructible)
            {
                return false;
            }

            return thing == null || !thing.def.EverHaulable || thing.IsInValidBestStorage();
        }

        // The target is no longer a thing this pawn could work: destroyed,
        // despawned (carried off, or already in this pawn's own pack), or on
        // another map.
        private bool PooledTargetGone(Pawn pawn, LocalTargetInfo target)
        {
            if (!target.HasThing)
            {
                return false;
            }

            Thing thing = target.Thing;
            return thing == null || thing.Destroyed || !thing.Spawned || thing.Map != pawn.Map;
        }

        // Used by the pick loop in AssignNextTask.
        private bool IsRecentlyLost(Pawn pawn, LocalTargetInfo target, int now)
        {
            return lostTargets.TryGetValue(pawn, out var byTarget)
                && byTarget.TryGetValue(target, out int until)
                && now < until;
        }

        // Handles one ending of the order's own job that lost its target
        // (another pawn took it, it left the map, or it is in the pawn's pack).
        // Not a strike: consecutiveFailures and the per-target failure count
        // are left alone. The first FreeLossesBeforeBackoff losses in a row
        // retarget at once; after that the pawn waits, longer each time.
        private void HandleTargetLoss(Pawn pawn, SweepOrder order, JobCondition condition, JobDef endedDef, string endDetail = null)
        {
            // Section 75: a blueprint another pawn turned into a frame. Read
            // before the recorded target is taken off the pawn below.
            if (order.WorkGiverDef.Worker is Utility.WorkGiver_DnblBuild)
            {
                NoteBuildProgress(pawn, order);
            }

            // Drafted, downed, broken or off the map: that ended the job, not
            // another pawn. The target goes back; AssignNextTask pauses or
            // ends the order as it always did.
            if (pawn.Drafted || pawn.Downed || pawn.Dead || pawn.InMentalState || !pawn.Spawned || pawn.Map != map)
            {
                PutBackLostTarget(pawn, order, 0, out _);
                AssignNextTask(pawn, order);
                return;
            }

            // Vanilla has already started the player's own queued job.
            Job onNow = pawn.jobs?.curJob;
            if (onNow != null && onNow.playerForced && !IsModIssued(onNow))
            {
                PutBackLostTarget(pawn, order, 0, out _);
                ClearSweeps(pawn, $"the player gave this pawn a different order (now on {DescribeJob(onNow)} from {DescribeJobSource(onNow)})");
                return;
            }

            // Section 75: a delivery ended by force was ended from inside
            // another pawn's job start (EnrouteManager.InterruptEnroutePawns or
            // ReservationManager.Reserve). Handing out a new delivery in there
            // changes the lists vanilla is walking, so it always waits.
            bool wait = PlayerJobWaiting(pawn)
                || (condition == JobCondition.InterruptForced && endedDef == JobDefOf.HaulToContainer);
            LocalTargetInfo lost = NoteTargetLoss(pawn, order, condition.ToString(), endedDef, wait, out bool backedOff, endDetail);
            if (backedOff)
            {
                return;
            }

            AssignNextTask(pawn, order);

            if (activeSweeps.TryGetValue(pawn, out SweepOrder stillOn) && stillOn == order
                && !workstationRetryAt.ContainsKey(pawn) && !areaRetryAt.ContainsKey(pawn)
                && !pausedForNeed.ContainsKey(pawn))
            {
                string newWork = order.WorkstationTarget != null
                    ? order.WorkstationTarget.LabelShort
                    : lastAssignedTarget.TryGetValue(pawn, out LocalTargetInfo newTarget)
                        ? newTarget.ToString()
                        : "the next target";
                LogRetarget(pawn, order, lost, newWork);
            }
        }

        // Called right after an area job was handed out. A job end during our
        // own hand-out is thrown away by JobTrackerPatch, so a job stolen
        // while it was still starting left the pawn on vanilla work with
        // nothing but that work's end to bring it back. If the job is neither
        // running nor queued, the target goes back and the pawn asks again
        // after the back-off.
        private void RecoverJobLostAtStart(Pawn pawn, SweepOrder order, Job job)
        {
            if (!activeSweeps.TryGetValue(pawn, out SweepOrder on) || on != order
                || pausedForNeed.ContainsKey(pawn) || areaRetryAt.ContainsKey(pawn)
                || !lastAssignedJobId.TryGetValue(pawn, out int id))
            {
                return;
            }

            // Running, replaced by another forced job, or vanilla was already
            // doing this very job (TryTakeOrderedJob then keeps that one).
            Job cur = pawn.jobs?.curJob;
            if (cur != null && (cur.loadID == id || cur.playerForced
                || (job.loadID == id && cur.JobIsSameAs(pawn, job))))
            {
                return;
            }

            JobQueue queue = pawn.jobs?.jobQueue;
            for (int i = 0; queue != null && i < queue.Count; i++)
            {
                if (queue[i]?.job != null && queue[i].job.loadID == id)
                {
                    return;
                }
            }

            if (endedAtStart.TryGetValue(pawn, out KeyValuePair<int, JobCondition> end) && end.Key == id)
            {
                // Done on the spot (item and storage cell both within reach):
                // a success, not a loss. Vanilla's one-tick wait job ends next
                // and brings the pawn back for its next target.
                if (end.Value == JobCondition.Succeeded)
                {
                    consecutiveFailures.Remove(pawn);
                    lossStreak.Remove(pawn);
                    return;
                }

                // The job itself refused to start: a counted failure like any
                // other, or a target that always does this is offered forever.
                if (end.Value != JobCondition.InterruptForced
                    && !(lastAssignedTarget.TryGetValue(pawn, out LocalTargetInfo had) && PooledTargetGone(pawn, had)))
                {
                    FailJobAtStart(pawn, order, end.Value);
                    return;
                }
            }

            NoteTargetLoss(pawn, order, "ended while it was being started", null, true, out _);
        }

        // The counted failure path of Notify_JobEnded for a job that ended
        // during its own hand-out; waits before the next look, because the
        // caller is still inside AssignNextTask.
        private void FailJobAtStart(Pawn pawn, SweepOrder order, JobCondition condition)
        {
            LogJobFailure(pawn, order, condition, null);
            NoteTargetFailure(pawn, order, condition);

            consecutiveFailures.TryGetValue(pawn, out int failures);
            failures++;
            if (failures == 1)
            {
                failureRunStart[pawn] = Find.TickManager.TicksGame;
            }

            if (failures >= MaxConsecutiveFailures)
            {
                if (!SetAsideFailedTargets(pawn, order, condition, failures))
                {
                    RemoveSweep(pawn, $"{failures} sweep tasks failed in a row ({condition})");
                }

                return;
            }

            consecutiveFailures[pawn] = failures;
            areaRetryAt[pawn] = Find.TickManager.TicksGame + LossBackoffBaseTicks;
        }

        // Takes the recorded target off the pawn and, when it still exists and
        // is not forbidden, returns it to the pool once. quietTicks above zero
        // keeps it from being offered to this pawn for that long.
        private bool PutBackLostTarget(Pawn pawn, SweepOrder order, int quietTicks, out LocalTargetInfo lost)
        {
            bool hadTarget = lastAssignedTarget.TryGetValue(pawn, out lost);
            if (!hadTarget)
            {
                lost = LocalTargetInfo.Invalid; // the default is cell (0,0,0), which counts as valid
            }

            lastAssignedTarget.Remove(pawn);
            lastAssignedJobId.Remove(pawn);
            if (!hadTarget || PooledTargetGone(pawn, lost) || order.WorkstationTarget != null)
            {
                return hadTarget;
            }

            if (quietTicks > 0)
            {
                if (!lostTargets.TryGetValue(pawn, out var byTarget))
                {
                    byTarget = new Dictionary<LocalTargetInfo, int>();
                    lostTargets[pawn] = byTarget;
                }

                byTarget[lost] = Find.TickManager.TicksGame + quietTicks;
            }

            if (!(lost.HasThing && lost.Thing.IsForbidden(pawn)) && !IsRetired(order, lost))
            {
                order.PutBackAfterLoss.Add(lost);
                if (!order.SharedPool.Contains(lost))
                {
                    order.SharedPool.Add(lost);
                }
            }

            return true;
        }

        // The bookkeeping and the log line of one loss. Arms the back-off when
        // the losses in a row call for it, or always when mustWait is set.
        private LocalTargetInfo NoteTargetLoss(Pawn pawn, SweepOrder order, string how, JobDef endedDef, bool mustWait, out bool backedOff, string endDetail = null)
        {
            int now = Find.TickManager.TicksGame;
            string state = lastAssignedTarget.TryGetValue(pawn, out LocalTargetInfo had) ? DescribeTargetState(pawn, had) : "no pooled target";
            // Section 75: a frame stays open to this pawn. The hand-out already
            // leaves it out while others bring everything it lacks.
            bool delivery = endedDef == JobDefOf.HaulToContainer && order.WorkGiverDef.Worker is WorkGiver_Scanner worker && IsConstructionDelivery(worker);
            bool hadTarget = PutBackLostTarget(pawn, order, delivery ? 0 : LostTargetQuietTicks, out LocalTargetInfo lost);

            lossStreak.TryGetValue(pawn, out int streak);
            streak++;
            lossStreak[pawn] = streak;

            backedOff = mustWait || streak > FreeLossesBeforeBackoff;
            int wait = 0;
            if (backedOff)
            {
                // 60, 120, 240, 480, 600, 600 ...
                int doublings = Math.Max(0, Math.Min(streak - FreeLossesBeforeBackoff - 1, 8));
                wait = Math.Min(LossBackoffBaseTicks << doublings, LossBackoffMaxTicks);
                backedOffAt[pawn] = now;
                if (order.WorkstationTarget != null)
                {
                    workstationRetryAt[pawn] = now + wait;
                }
                else
                {
                    areaRetryAt[pawn] = now + wait;
                }
            }

            // one line per pawn per LossLogQuietTicks, the rest counted
            lossLogs.TryGetValue(pawn, out LossLogInfo info);
            if (now >= info.nextLogTick)
            {
                string folded = info.suppressed == 0
                    ? ""
                    : $" (and {info.suppressed} more loss{(info.suppressed == 1 ? "" : "es")} for this pawn since the last such line)";
                string what = (endedDef != null ? endedDef.defName + " " : "") + (hadTarget ? lost.ToString() : "");
                string next = backedOff
                    ? $"backing off {wait} ticks (loss {streak} in a row)"
                    : $"retargeting now (loss {streak} in a row)";
                Logger.Order($"ORDER {OrderIdFor(pawn)} target lost ({how}), not counted as a failure: {pawn.LabelShort} {what} on {order.WorkGiverDef.defName} - {state}; {next}{folded}" + (endDetail != null ? "; " + endDetail : ""));
                info.nextLogTick = now + LossLogQuietTicks;
                info.suppressed = 0;
            }
            else
            {
                info.suppressed++;
            }

            lossLogs[pawn] = info;
            return lost;
        }

        // MaxConsecutiveFailures real failures in a row on an area order. The
        // targets that failed in this run are retired for this pawn and it
        // looks again after an area wait, instead of the order ending with
        // work left. Every round retires at least one target of a finite pool
        // and retired targets are never offered again, so this ends by itself
        // with the usual "nothing left - N targets dropped" reason. False when
        // no failure could be tied to a target: the order then ends as before.
        private bool SetAsideFailedTargets(Pawn pawn, SweepOrder order, JobCondition condition, int failures)
        {
            if (order.WorkstationTarget != null
                || !order.PawnTargetFailures.TryGetValue(pawn, out var byTarget)
                || !failureRunStart.TryGetValue(pawn, out int since))
            {
                return false;
            }

            int setAside = 0;
            foreach (SweepOrder.TargetFailureInfo info in byTarget.Values)
            {
                if (info.LastTick >= since)
                {
                    info.Count = Math.Max(info.Count, MaxTargetFailures);
                    setAside++;
                }
            }

            if (setAside == 0)
            {
                return false;
            }

            consecutiveFailures.Remove(pawn);
            failureRunStart.Remove(pawn);
            areaRetryAt[pawn] = Find.TickManager.TicksGame + AreaRetryTicks;
            Logger.Order($"ORDER {OrderIdFor(pawn)} goes on after {failures} failures in a row ({condition}): {pawn.LabelShort} is no longer offered the {setAside} target{(setAside == 1 ? "" : "s")} that failed on {order.WorkGiverDef.defName}; looking again in {AreaRetryTicks} ticks");
            return true;
        }
    }
}
