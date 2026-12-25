using System;
using System.Collections.Generic;
using RimWorld;
using Verse;
using Verse.AI;
using Verse.AI.Group;
using DoNotBeLazy.Core;

namespace DoNotBeLazy.Components
{
    // Section 73, order 229.5b (2026-12-23): "whenever a pawn is unable to work
    // here for any reason, including sleep, assign an eligible pawn." Grows the
    // 207.6-B drafted hand-over to every such case. Flagged benches only.
    public partial class SweepManager
    {
        // How long a holder may be seen off the bench's work, with no other reason
        // known (fire, rescue, fleeing, vanilla work), before they count as unable.
        // Sampled by the 250-tick poll; one sample at work starts the count again.
        private const int AlwaysUseAwayTicks = 600;

        // A queued order started for a worker taken off a bench: paused under this when the
        // worker is asleep, in a lord or on work that must not be cut. Saved as the pause label.
        private const string HandOverPauseLabel = "Busy elsewhere";
        // Also set when the old need pause is carried over. Not saved.
        private readonly HashSet<Pawn> heldAfterHandOver = new HashSet<Pawn>();

        // Finish this orders kept at a hand-over and not yet resumed (234.1b). Not saved: a
        // maker still unable after a load is found again by the next poll.
        private readonly HashSet<SweepOrder> alwaysUseFinishKept = new HashSet<SweepOrder>();

        // Replacement still hauling its product when the maker resumed: released once it is down.
        private readonly Dictionary<Pawn, Pawn> alwaysUseReleaseLater = new Dictionary<Pawn, Pawn>();

        // Not saved: rebuilt by the next poll.
        private readonly Dictionary<Pawn, KeyValuePair<SweepOrder, int>> alwaysUseAwaySince = new Dictionary<Pawn, KeyValuePair<SweepOrder, int>>();
        // Flagged bench whose holder is unable and not replaced: "Pelican is asleep".
        private readonly Dictionary<Thing, string> alwaysUseUnable = new Dictionary<Thing, string>();

        // On a step of the bench work right now. Reads only, the info line asks every frame.
        private bool AtBenchWork(Pawn pawn, Thing bench)
        {
            Job cur = pawn.jobs?.curJob;
            return cur != null && (IsOwnOrderStep(pawn, cur) || cur.targetA.Thing == bench
                // hauling the finished product is vanilla's own job
                || (cur.def == JobDefOf.HaulToCell && pawn.carryTracker?.CarriedThing != null));
        }

        // Why the pawn holding an active order on the bench cannot work there now,
        // or null. Dead, downed, mental and off the map are not holders at all.
        private string WorkerUnable(Pawn pawn, SweepOrder order)
        {
            // only the drafted case applies to a bench without the flag (section 78 asks too)
            if (!IsAlwaysUse(order.WorkstationTarget))
            {
                return pawn.Drafted ? "is drafted" : null;
            }

            string why = UnableState(pawn);
            // normal parts of the order: its own steps, retry gaps, waiting for the
            // bench or behind the current job
            if (why != null || AtBenchWork(pawn, order.WorkstationTarget) || workstationRetryAt.ContainsKey(pawn)
                || awaitingCurrentJob.ContainsKey(pawn)
                || (ourJob.TryGetValue(pawn, out Job mine) && mine != null && IsModIssued(mine) && JobIsQueued(pawn, mine)))
            {
                // a known state or work seen: the away count starts again
                alwaysUseAwaySince.Remove(pawn);
                return why;
            }
            int now = Find.TickManager.TicksGame;
            if (!alwaysUseAwaySince.TryGetValue(pawn, out KeyValuePair<SweepOrder, int> since) || since.Key != order)
            {
                alwaysUseAwaySince[pawn] = new KeyValuePair<SweepOrder, int>(order, now);
                return null;
            }
            return now - since.Value >= AlwaysUseAwayTicks ? "is busy with something else" : null;
        }

        private string UnableState(Pawn pawn)
        {
            if (pawn.Drafted)
            {
                return "is drafted";
            }
            // a Drafted pause on an undrafted pawn is resumed within a second
            if (pausedForNeed.TryGetValue(pawn, out PauseInfo paused) && paused.need != "Power" && paused.need != DraftPauseLabel)
            {
                if (!pawn.Awake())
                {
                    return "is asleep";
                }
                return paused.need == QueuedOrderPauseLabel ? "has an order of yours to do first" : "is paused for " + paused.need;
            }
            if (!pawn.Awake())
            {
                return "is asleep";
            }
            if (pawn.InBed())
            {
                return "is in bed";
            }
            return pawn.GetLord() != null ? "is in a caravan, ritual or gathering" : null;
        }

        // Starting another order now would pull the pawn out of this.
        private static bool BusyElsewhere(Pawn pawn)
        {
            return !pawn.Awake() || pawn.GetLord() != null || IsProtectedFromNeedInterrupt(pawn.jobs?.curJob, pawn);
        }

        // The order's own jobs not running yet: still in the pawn's queue, or held by a
        // pause. Both keep their reservations.
        private List<Job> WaitingJobs(Pawn pawn)
        {
            var jobs = new List<Job>();
            JobQueue queue = pawn.jobs?.jobQueue;
            for (int i = 0; queue != null && i < queue.Count; i++)
            {
                if (IsOwnOrderStep(pawn, queue[i].job))
                {
                    jobs.Add(queue[i].job);
                }
            }
            if (heldQueueSteps.TryGetValue(pawn, out List<QueuedJob> held))
            {
                foreach (QueuedJob qj in held)
                {
                    if (qj?.job != null)
                    {
                        jobs.Add(qj.job);
                    }
                }
            }
            return jobs;
        }

        // Frees what the unable holders' waiting jobs reserve (unfinished item, ingredients,
        // bench) so a replacement can be picked. RestoreClaims puts it back when nobody is.
        private List<ReservationManager.Reservation> LiftWaitingClaims(List<KeyValuePair<Pawn, string>> unable, Thing bench)
        {
            var lifted = new List<ReservationManager.Reservation>();
            foreach (KeyValuePair<Pawn, string> kv in unable)
            {
                if (!activeSweeps.TryGetValue(kv.Key, out SweepOrder o) || o.WorkstationTarget != bench)
                {
                    continue;
                }
                foreach (Job job in WaitingJobs(kv.Key))
                {
                    lifted.AddRange(map.reservationManager.ReservationsReadOnly.FindAll(r => r.Claimant == kv.Key && r.Job == job));
                    map.reservationManager.ReleaseClaimedBy(kv.Key, job);
                }
            }
            return lifted;
        }

        private void RestoreClaims(List<ReservationManager.Reservation> lifted)
        {
            foreach (ReservationManager.Reservation r in lifted)
            {
                // CanReserve first: Reserve with a forced job would throw another pawn off
                if (map.reservationManager.CanReserve(r.Claimant, r.Target, r.MaxPawns, r.StackCount, r.Layer))
                {
                    map.reservationManager.Reserve(r.Claimant, r.Job, r.Target, r.MaxPawns, r.StackCount, r.Layer, false);
                }
            }
        }

        // An unable holder of this flagged bench: their claim on the bench or an item does not count.
        private bool IsUnableHolder(Pawn pawn, Thing bench)
        {
            return pawn != null && IsAlwaysUse(bench) && activeSweeps.TryGetValue(pawn, out SweepOrder o)
                && o.WorkstationTarget == bench && WorkerUnable(pawn, o) != null;
        }

        // The previous worker's order ends only when newWorker holds the bench.
        // Their queued * orders stay; a queued order for this bench is never touched.
        private void HandBenchOver(Thing bench, List<KeyValuePair<Pawn, string>> unable, Pawn newWorker)
        {
            foreach (KeyValuePair<Pawn, string> kv in unable)
            {
                Pawn pawn = kv.Key;
                if (!activeSweeps.TryGetValue(pawn, out SweepOrder o) || o.WorkstationTarget != bench)
                {
                    continue;
                }

                // 234.1b: the replacement did not take the item, so the maker's Finish this stays
                if (IsAlwaysUse(bench) && FinishPending(o) && o.FinishUft.Creator == pawn)
                {
                    KeepFinishOrder(pawn, o, newWorker, kv.Value);
                    continue;
                }

                PauseInfo? carry = CarryFor(pawn);

                // held ones are released by EndOrder (DiscardHeldSteps)
                DropQueuedSteps(pawn);

                alwaysUseAwaySince.Remove(pawn);
                EndOrder(pawn, $"the pawn can no longer work at the bench ({kv.Value}), bench given to another pawn ({newWorker.LabelShort})");
                StartNextQueued(pawn, carry);
            }
        }

        // The pause the pawn's next queued order starts under, so it does not wake,
        // feed-interrupt or pull them away.
        private PauseInfo? CarryFor(Pawn pawn)
        {
            if (pausedForNeed.TryGetValue(pawn, out PauseInfo paused))
            {
                return paused;
            }
            if (!pawn.Drafted && (pawn.InBed() || BusyElsewhere(pawn)))
            {
                return HandOverPause();
            }
            return null;
        }

        private PauseInfo HandOverPause()
        {
            int now = Find.TickManager.TicksGame;
            return new PauseInfo { tick = now, need = HandOverPauseLabel, lastForceCheckTick = now, sawLowRest = true };
        }

        // The order's own jobs still in the pawn's queue, with what they reserve.
        private void DropQueuedSteps(Pawn pawn)
        {
            foreach (Job job in WaitingJobs(pawn))
            {
                if (JobIsQueued(pawn, job))
                {
                    pawn.jobs.jobQueue.Extract(job);
                    pawn.ClearReservationsForJob(job);
                }
            }
        }

        // 234.1b (2026-12-24): "order stays and resumes when the maker is back". The
        // maker's waiting and paused jobs are dropped, so on return the order asks the
        // bench afresh and waits like any finish order while another pawn holds it
        // (section 80); a given-back job would take the bench off the holder.
        private void KeepFinishOrder(Pawn pawn, SweepOrder order, Pawn newWorker, string why)
        {
            DropQueuedSteps(pawn);
            DiscardHeldSteps(pawn);
            // paused until able: the ordinary resume then asks the bench (a draft pauses by itself)
            if (!pawn.Drafted)
            {
                if (!pausedForNeed.ContainsKey(pawn))
                {
                    pausedForNeed[pawn] = HandOverPause();
                    ourJob.Remove(pawn);
                    workstationRetryAt.Remove(pawn);
                    awaitingCurrentJob.Remove(pawn);
                }
                heldAfterHandOver.Add(pawn);
            }
            if (alwaysUseFinishKept.Add(order))
            {
                Logger.Order($"ORDER {OrderIdFor(pawn)} kept: {pawn.LabelShort} ({why}) keeps the Finish this order for {order.FinishUft.LabelNoCount} at {BenchText(order.WorkstationTarget)}; {newWorker.LabelShort} works the bench's other bills and did not take the item");
            }
        }

        // UnfinishedFinisher: its time limit does not run for such an order.
        internal bool FinishWaitsForMaker(Pawn pawn, UnfinishedThing uft)
        {
            return activeSweeps.TryGetValue(pawn, out SweepOrder o) && o.FinishUft == uft && alwaysUseFinishKept.Contains(o)
                && IsAlwaysUse(o.WorkstationTarget);
        }

        // Asked when the replacement is about to get its next job, so nothing it is doing is
        // cut. True when a returned maker is waiting for this bench: the replacement's order
        // ends and the maker is given the finish job at once.
        private bool TryHandBackToMaker(Pawn pawn, SweepOrder order)
        {
            Thing bench = order.WorkstationTarget;
            if (alwaysUseReleaseLater.TryGetValue(pawn, out Pawn back))
            {
                ReleaseReplacement(pawn, back);
                return true; // still hauling: no new job either
            }
            if (alwaysUseFinishKept.Count == 0 || order.FinishUft != null || !IsAlwaysUse(bench))
            {
                return false;
            }
            Pawn maker = null;
            SweepOrder kept = null;
            foreach (KeyValuePair<Pawn, SweepOrder> kv in activeSweeps)
            {
                if (kv.Key != pawn && kv.Value.WorkstationTarget == bench && alwaysUseFinishKept.Contains(kv.Value)
                    && FinishPending(kv.Value) && !pausedForNeed.ContainsKey(kv.Key) && !BusyElsewhere(kv.Key)
                    && WorkerUnable(kv.Key, kv.Value) == null && !PlayersQueuedOrder(kv.Key, out _)
                    // nothing but the replacement's own claim may stand in the way
                    && (FinishRefusalText(kv.Key, kv.Value, out Pawn holder) == null || holder == pawn))
                {
                    maker = kv.Key;
                    kept = kv.Value;
                    break;
                }
            }
            if (maker == null)
            {
                return false;
            }

            // Vanilla picks the next job inside the job end; one started on this bench this
            // very tick has done nothing, and would keep the maker out.
            Job cur = pawn.jobs?.curJob;
            if (cur != null && !cur.playerForced && cur.targetA.Thing == bench && cur.startTick == Find.TickManager.TicksGame)
            {
                BeginAssigningJob(pawn);
                try
                {
                    pawn.jobs.EndCurrentJob(JobCondition.InterruptForced, false);
                }
                finally
                {
                    EndAssigningJob(pawn);
                }
            }
            // the maker's job first; NoteMakerResumed releases the replacement once it is
            // given, so the replacement's next order cannot take the bench before it
            workstationRetryAt.Remove(maker);
            // the replacement's waiting steps must not keep the item or ingredients from the maker
            var lifted = LiftWaitingClaims(new List<KeyValuePair<Pawn, string>> { new KeyValuePair<Pawn, string>(pawn, null) }, bench);
            bool given = false;
            try
            {
                AssignNextTask(maker, kept);
                given = alwaysUseReleaseLater.ContainsKey(pawn)
                    || !activeSweeps.TryGetValue(pawn, out SweepOrder now) || now != order;
            }
            finally
            {
                if (!given)
                {
                    RestoreClaims(lifted);
                }
            }
            return given;
        }

        private static bool HaulingProduct(Pawn pawn)
        {
            return pawn.CurJobDef == JobDefOf.HaulToCell && pawn.carryTracker?.CarriedThing != null;
        }

        private void ReleaseReplacement(Pawn pawn, Pawn maker)
        {
            if (!activeSweeps.TryGetValue(pawn, out SweepOrder order))
            {
                return;
            }
            // as CheckBorrowedWorkers: the product goes to storage first
            if (HaulingProduct(pawn))
            {
                alwaysUseReleaseLater[pawn] = maker;
                return;
            }
            PauseInfo? carry = CarryFor(pawn);
            DropQueuedSteps(pawn);
            alwaysUsePickTick.Remove(order.WorkstationTarget); // not a failed pick
            EndOrder(pawn, $"the maker is back for their unfinished item, bench given to another pawn ({maker.LabelShort})");
            StartNextQueued(pawn, carry);
        }

        private void CheckLaterReleases()
        {
            foreach (KeyValuePair<Pawn, Pawn> kv in new List<KeyValuePair<Pawn, Pawn>>(alwaysUseReleaseLater))
            {
                try
                {
                    ReleaseReplacement(kv.Key, kv.Value); // waits on while still hauling
                }
                catch (Exception ex)
                {
                    // dropped, so it neither repeats nor holds up the others
                    alwaysUseReleaseLater.Remove(kv.Key);
                    Logger.Warning($"ALWAYS-USE replacement release failed for {kv.Key?.LabelShort}: {ex}");
                }
            }
        }

        // The maker has a job on a kept order: it is an ordinary order again, the finish time
        // limit counts from now, and anyone else still holding the bench is released (their
        // current job is left alone).
        private void NoteMakerResumed(Pawn maker, SweepOrder order)
        {
            if (!alwaysUseFinishKept.Remove(order))
            {
                return;
            }
            UnfinishedFinisher.RestartLimit(order.FinishUft);
            Logger.Order($"ORDER {OrderIdFor(maker)} maker back: {maker.LabelShort} resumes the Finish this order for {order.FinishUft.LabelNoCount} at {BenchText(order.WorkstationTarget)}; its time limit counts from now");
            var others = new List<Pawn>();
            foreach (KeyValuePair<Pawn, SweepOrder> kv in activeSweeps)
            {
                if (kv.Key != maker && kv.Value.WorkstationTarget == order.WorkstationTarget && kv.Value.FinishUft == null)
                {
                    others.Add(kv.Key);
                }
            }
            foreach (Pawn other in others)
            {
                ReleaseReplacement(other, maker);
            }
        }

        private Pawn AbleHolder(Thing bench, List<KeyValuePair<Pawn, string>> unable)
        {
            foreach (KeyValuePair<Pawn, SweepOrder> kv in activeSweeps)
            {
                if (kv.Value.WorkstationTarget == bench && AlwaysUseWorkerPresent(kv.Key) && !unable.Exists(u => u.Key == kv.Key))
                {
                    return kv.Key;
                }
            }
            return null;
        }
    }
}
