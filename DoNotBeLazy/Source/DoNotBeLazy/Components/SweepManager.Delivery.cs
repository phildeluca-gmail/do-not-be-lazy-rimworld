using System;
using System.Collections.Generic;
using RimWorld;
using Verse;
using Verse.AI;
using DoNotBeLazy.Core;
using DoNotBeLazy.Utility;

namespace DoNotBeLazy.Components
{
    // Section 75 (2026-12-19): * build and * deliver pawns took each other's
    // deliveries. See dnbl-architecture.md section 75 for the proof.
    //
    // JobDriver_HaulToContainer.UpdateTracker, for a player-forced job whose
    // container has no room left once every pawn on its way there is counted,
    // calls EnrouteManager.InterruptEnroutePawns: every other pawn on its way
    // has its targetB set to null (its job ends Incompletable on its next
    // tick) or, with more containers queued, its job ended on the spot. Every
    // order job is player-forced, and a forced WorkGiver answer counts what
    // the frame lacks without the pawns already bringing it. So each hand-out
    // ended a teammate's job, whose replacement ended the next one's.
    //
    // No new Harmony patch, no LOCKED code edited.
    public partial class SweepManager
    {
        // Refusal text counted in refusalCounts; AssignNextTask treats it like
        // "reserved": it clears on its own, so the pawn waits.
        private const string SuppliedByOthers = "already being supplied by other pawns";

        private static bool IsConstructionDelivery(WorkGiver_Scanner scanner)
        {
            return scanner is WorkGiver_DnblBuild || scanner is WorkGiver_ConstructDeliverResources;
        }

        // Asked before the WorkGiver, which searches the map for material. True
        // when the blueprint or frame lacks something and other pawns are
        // already bringing all of it. Two dictionary reads per material.
        private static bool FullySuppliedByOthers(Pawn pawn, Thing thing)
        {
            if (!(thing is IConstructible needer) || !(thing is IHaulEnroute container) || !thing.Spawned)
            {
                return false;
            }

            bool lacksAny = false;
            foreach (ThingDefCountClass cost in needer.TotalMaterialCost())
            {
                if (container.SpaceRemainingFor(cost.thingDef) <= 0)
                {
                    continue;
                }

                if (container.GetSpaceRemainingWithEnroute(cost.thingDef, pawn) > 0)
                {
                    return false;
                }

                lacksAny = true;
            }

            return lacksAny;
        }

        // Other pawns are bringing at least one material to this blueprint or
        // frame. Checked in this order: an install blueprint is no
        // IHaulEnroute, and TotalMaterialCost logs an error on one.
        private static bool SomeMaterialOnTheWay(Pawn pawn, Thing thing)
        {
            return thing is IConstructible needer && thing is IHaulEnroute && thing.Spawned
                && needer.TotalMaterialCost().Exists(cost => OthersOnTheWay(pawn, thing, cost.thingDef));
        }

        // Makes a delivery job take only what nobody else is bringing. False
        // when its own container has no room left for that material: starting
        // it would end the jobs of the pawns on their way there.
        private static bool FitDeliveryToOpenRoom(Pawn pawn, Job job)
        {
            if (job == null || job.def != JobDefOf.HaulToContainer || !(job.targetA.Thing is Thing material))
            {
                return true;
            }

            ThingDef def = material.def;
            Thing first = job.targetB.Thing;
            Thing main = job.targetC.Thing != first ? job.targetC.Thing : null;
            int room = 0;
            bool counted = false;

            for (int i = 0; i < 2; i++)
            {
                Thing thing = i == 0 ? first : main;
                if (!(thing is IHaulEnroute container) || !thing.Spawned)
                {
                    continue;
                }

                int open = container.GetSpaceRemainingWithEnroute(def, pawn);
                if (open <= 0 && container.SpaceRemainingFor(def) > 0)
                {
                    return false;
                }

                room += open;
                counted = true;
            }

            if (job.targetQueueB != null)
            {
                job.targetQueueB.RemoveAll(t => t.Thing is IHaulEnroute c && t.Thing.Spawned
                    && c.GetSpaceRemainingWithEnroute(def, pawn) <= 0);
                foreach (LocalTargetInfo t in job.targetQueueB)
                {
                    if (t.Thing is IHaulEnroute c && t.Thing.Spawned)
                    {
                        room += c.GetSpaceRemainingWithEnroute(def, pawn);
                    }
                }
            }

            if (counted && room > 0 && job.count > room)
            {
                job.count = room;
            }

            return true;
        }

        // The order's job for a construction target, or null with supplied
        // true when everything it lacks is on its way. A forced answer is
        // always for the FIRST material the frame lacks, so when that one is
        // covered the WorkGiver is asked once more unforced, which counts the
        // pawns on their way and reaches the next material.
        private static Job DeliveryJobWithRoom(Pawn pawn, WorkGiver_Scanner scanner, Thing target, Job job, out bool supplied)
        {
            supplied = false;
            if (FitDeliveryToOpenRoom(pawn, job))
            {
                return job;
            }

            Job other = IsConstructionDelivery(scanner) ? scanner.JobOnThing(pawn, target, false) : null;
            if (other != null && FitDeliveryToOpenRoom(pawn, other))
            {
                return other;
            }

            supplied = true;
            return null;
        }

        private static bool OthersOnTheWay(Pawn pawn, Thing thing, ThingDef def)
        {
            return thing is IHaulEnroute container && thing.Spawned
                && container.Map.enrouteManager.GetEnroute(container, def, pawn) > 0;
        }

        private static bool AnyOthersOnTheWay(Pawn pawn, Job job)
        {
            if (job == null || job.def != JobDefOf.HaulToContainer || !(job.targetA.Thing is Thing material))
            {
                return false;
            }

            if (OthersOnTheWay(pawn, job.targetB.Thing, material.def) || OthersOnTheWay(pawn, job.targetC.Thing, material.def))
            {
                return true;
            }

            return job.targetQueueB != null && job.targetQueueB.Exists(t => OthersOnTheWay(pawn, t.Thing, material.def));
        }

        // TryTakeOrderedJob writes the new job's amounts down before it ends
        // the old job, and writes them again when the job starts. What the
        // pawn itself is down for would then count as room already taken and
        // end the other pawns' jobs. Two cases:
        // - The pawn is on a delivery: its own amounts are released here. The
        //   hand-out ends that job anyway.
        // - The pawn has no job at all: nothing clears the first writing
        //   before the second, so the hand-out waits until it has one. False.
        private static bool ReadyForSharedDelivery(Pawn pawn, Job job, bool appendBehindCurrentJob)
        {
            if (!AnyOthersOnTheWay(pawn, job))
            {
                return true;
            }

            if (pawn.jobs.curJob == null)
            {
                return false;
            }

            if (!appendBehindCurrentJob && pawn.jobs.curJob.def == JobDefOf.HaulToContainer)
            {
                pawn.Map.enrouteManager.ReleaseAllClaimedBy(pawn);
            }

            return true;
        }

        // ---- why an order job ended ----

        // Called from JobTrackerPatch's Prefix for the order's own job when it
        // did not succeed: the job and its driver are still whole. supersededBy
        // is set when another pawn did or took what the job was for; that is a
        // lost target (section 74), never a failure of this pawn.
        public static string DescribeOrderJobEnd(Pawn pawn, Job job, JobDriver driver, JobCondition condition, out string supersededBy)
        {
            supersededBy = null;
            try
            {
                string why;
                if (job.def == JobDefOf.HaulToContainer)
                {
                    supersededBy = condition == JobCondition.Incompletable || condition == JobCondition.QueuedNoLongerValid
                        ? DeliverySupersededBy(pawn, job) : null;
                    why = supersededBy ?? (condition == JobCondition.InterruptForced
                        ? "another player-forced job took its container or material"
                        : "no cause seen in its targets");
                }
                else if (job.def == JobDefOf.FinishFrame)
                {
                    why = FinishFrameFault(pawn, job);
                }
                else
                {
                    return $"job {job.def.defName} id {job.loadID}, A={job.targetA}";
                }

                return $"job {job.def.defName} id {job.loadID}, A={job.targetA} B={job.targetB} C={job.targetC}, count {job.count}, "
                    + $"{job.targetQueueA?.Count ?? 0} more stacks, {job.targetQueueB?.Count ?? 0} more containers, "
                    + $"ran {Find.TickManager.TicksGame - job.startTick} ticks, step {driver?.CurToilIndex ?? -1}; cause: {why}";
            }
            catch (Exception ex)
            {
                return "details unreadable (" + ex.GetType().Name + ")";
            }
        }

        private static string DeliverySupersededBy(Pawn pawn, Job job)
        {
            Thing container = job.targetB.Thing;
            if (container == null)
            {
                // only ThingCountTracker.InterruptEnroutePawns empties it
                return "another player-forced delivery took this one's place";
            }

            if (container.Destroyed || !container.Spawned)
            {
                return "its blueprint or frame was replaced, finished or removed";
            }

            Thing carried = pawn.carryTracker?.CarriedThing;
            ThingDef def = job.targetA.Thing?.def ?? carried?.def;
            if (def != null && container is IConstructible && container is IHaulEnroute enroute && enroute.SpaceRemainingFor(def) <= 0)
            {
                return "other pawns have already supplied it";
            }

            Thing material = job.targetA.Thing;
            if (material == null || material.Destroyed || (!material.Spawned && material != carried))
            {
                return "its material was used or carried off";
            }

            if (job.targetQueueA != null)
            {
                foreach (LocalTargetInfo t in job.targetQueueA)
                {
                    if (t.Thing == null || t.Thing.Destroyed || !t.Thing.Spawned
                        || pawn.Map.reservationManager.FirstRespectedReserver(t, pawn) != null)
                    {
                        return "another pawn took one of its material stacks";
                    }
                }
            }

            return null;
        }

        private static string FinishFrameFault(Pawn pawn, Job job)
        {
            Thing frame = job.targetA.Thing;
            if (frame == null || frame.Destroyed || !frame.Spawned)
            {
                return "the frame is gone";
            }

            if (frame.IsForbidden(pawn))
            {
                return "the frame is forbidden";
            }

            Thing blocking = GenConstruct.FirstBlockingThing(frame, pawn);
            if (blocking != null)
            {
                return "blocked by " + blocking.LabelShort;
            }

            JobFailReason.Clear();
            if (!GenConstruct.CanConstruct(frame, pawn))
            {
                string reason = JobFailReason.HaveReason ? JobFailReason.Reason : "no reason given";
                Pawn holder = pawn.Map.reservationManager.FirstRespectedReserver(frame, pawn);
                JobFailReason.Clear();
                return "the game says this pawn cannot build it: " + reason + (holder != null ? ", reserved by " + holder.LabelShort : "");
            }

            // Smarter Construction fails this job on ticks divisible by 50
            // when it judges the pawn stuck (Patch_PawnsGettingStuck, decompiled).
            return "none of the game's own conditions"
                + (Find.TickManager.TicksGame % 50 == 0 ? "; tick divisible by 50, when Smarter Construction checks for stuck pawns" : "");
        }

        // ---- why pooled targets answered "no job" ----

        // Collected during one AssignNextTask call, written only on the
        // throttled wait line and on the ending.
        private sealed class NoJobReasons
        {
            private const int MaxSilent = 3;
            private readonly Dictionary<string, int> counts = new Dictionary<string, int>();
            private readonly List<LocalTargetInfo> silent = new List<LocalTargetInfo>();

            public void Add(LocalTargetInfo target)
            {
                string reason = JobFailReason.HaveReason ? JobFailReason.Reason : "no reason given by the game";
                if (!JobFailReason.HaveReason && silent.Count < MaxSilent)
                {
                    silent.Add(target);
                }

                counts.TryGetValue(reason, out int n);
                counts[reason] = n + 1;
            }

            public string Describe(Pawn pawn)
            {
                if (counts.Count == 0)
                {
                    return "";
                }

                var parts = new List<string>();
                foreach (KeyValuePair<string, int> pair in counts)
                {
                    parts.Add($"{pair.Value} x {pair.Key}");
                }

                foreach (LocalTargetInfo target in silent)
                {
                    parts.Add(target + " " + SilentRefusal(pawn, target));
                }

                return "; no job because: " + string.Join(", ", parts.ToArray());
            }
        }

        private static string SilentRefusal(Pawn pawn, LocalTargetInfo target)
        {
            try
            {
                Thing thing = target.Thing;
                if (thing == null || !thing.Spawned)
                {
                    return "(not an item on the map)";
                }

                if (!thing.def.EverHaulable)
                {
                    return "(" + DescribeTargetState(pawn, target) + ")";
                }

                if (thing.IsInValidBestStorage())
                {
                    return "(already in its best storage)";
                }

                return StoreUtility.TryFindBestBetterStorageFor(thing, pawn, pawn.Map, StoreUtility.CurrentStoragePriorityOf(thing), pawn.Faction, out _, out _)
                    ? "(storage is free for it; " + DescribeTargetState(pawn, target) + ")"
                    : "(no free storage accepts it)";
            }
            catch (Exception ex)
            {
                return "(state unreadable: " + ex.GetType().Name + ")";
            }
        }
    }
}
