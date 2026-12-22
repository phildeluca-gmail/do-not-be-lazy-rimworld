using System.Collections.Generic;
using RimWorld;
using Verse;
using Verse.AI;
using DoNotBeLazy.Core;

namespace DoNotBeLazy.Components
{
    // Section 77: a pawn paused for Food that is changing clothes is not cut off. The
    // forced meal goes first in the pawn's vanilla job queue (pawn.jobs.jobQueue) and
    // starts when the clothes change ends, ahead of optional clothes changes and work
    // (ThinkNode_QueuedJob is consulted before the work givers). One per pawn, never
    // stacked. Identity is the job's loadID and the food Thing, never a Job reference
    // kept past the job's end (the pool reuses Job objects).
    public partial class SweepManager
    {
        private class QueuedMeal
        {
            public int LoadID;
            public Thing Food;
            public string Behind;
            public string OrderId;
            public float FoodBefore;
            public bool Started;
        }

        private readonly Dictionary<Pawn, QueuedMeal> queuedMeals = new Dictionary<Pawn, QueuedMeal>();

        // The jobs of a clothes change (the self-preservation jobs that are only that).
        private static bool IsClothesChange(Job job)
        {
            return job?.def != null && (job.def.defName == "Wear" || job.def.defName == "RemoveApparel");
        }

        // True when the meal is handled here (queued now, or already queued): the caller
        // then does not interrupt. False when no meal was found or the pawn is not on a
        // clothes change: the caller carries on as before (and logs its own decline).
        private bool TryQueueMealBehindClothes(Pawn pawn, Job curJob)
        {
            if (!IsClothesChange(curJob) || !pausedForNeed.ContainsKey(pawn) || pawn.jobs?.jobQueue == null)
            {
                return false;
            }
            if (queuedMeals.ContainsKey(pawn))
            {
                return true; // one at a time, never stacked
            }

            Job job = NeedMonitor.FindMealDroppingCargo(pawn, out int candidates, out float mood, out string decline, out string choice, out string dropped, null);
            if (job == null)
            {
                return false;
            }

            string behind = DescribeJob(curJob);
            job.playerForced = true;
            NoteModIssued(job);
            ourJob[pawn] = job;
            NoteOwnNeedJob(pawn, job);
            pawn.jobs.jobQueue.EnqueueFirst(job, JobTag.SatisfyingNeeds);
            string id = NextOrderId();
            queuedMeals[pawn] = new QueuedMeal
            {
                LoadID = job.loadID,
                Food = job.targetA.Thing,
                Behind = behind,
                OrderId = id,
                FoodBefore = pawn.needs?.food?.CurLevelPercentage ?? 0f
            };
            Logger.Order($"ORDER {id} issued: {pawn.LabelShort} forced meal Ingest {job.targetA} queued behind {behind} (keys: none - issued by the mod's own check, not a click)");
            Logger.Message($"{pawn.LabelShort}: forced meal queued behind {behind} - {job.targetA.Thing?.LabelShort ?? job.def.defName} (mood effect {mood:F0}, {candidates} candidates; {choice}){dropped}; the clothes change is not interrupted ({NeedMonitor.LevelsText(pawn)})");
            return true;
        }

        // Every tick while a meal is queued, and only then. Cheap reads, no scans.
        private void PollQueuedMeals()
        {
            if (queuedMeals.Count == 0)
            {
                return;
            }
            List<Pawn> pawns = null;
            foreach (Pawn p in queuedMeals.Keys)
            {
                (pawns ?? (pawns = new List<Pawn>())).Add(p);
            }
            foreach (Pawn pawn in pawns)
            {
                try { PollQueuedMeal(pawn, queuedMeals[pawn]); }
                catch (System.Exception ex)
                {
                    queuedMeals.Remove(pawn);
                    Logger.Warning($"{pawn.LabelShort}: queued meal check failed, forgotten: {ex}");
                }
            }
        }

        private void PollQueuedMeal(Pawn pawn, QueuedMeal qm)
        {
            Job cur = pawn.jobs?.curJob;
            if (cur != null && cur.loadID == qm.LoadID && cur.def == JobDefOf.Ingest)
            {
                // It started: log it once and write its ending when the driver ends it.
                qm.Started = true;
                Logger.Order($"ORDER {qm.OrderId} started: {pawn.LabelShort} Ingest {cur.targetA} (queued behind {qm.Behind})");
                Logger.Message($"{pawn.LabelShort}: queued forced meal started, after {qm.Behind}");
                AddMealEndLine(pawn, qm.Food, qm.FoodBefore, qm.OrderId);
                queuedMeals.Remove(pawn);
                return;
            }

            int index = -1;
            JobQueue queue = pawn.jobs?.jobQueue;
            for (int i = 0; queue != null && i < queue.Count; i++)
            {
                if (queue[i]?.job != null && queue[i].job.loadID == qm.LoadID && queue[i].job.def == JobDefOf.Ingest)
                {
                    index = i;
                    break;
                }
            }
            if (index < 0)
            {
                DropQueuedMeal(pawn, qm, $"it left the queue without starting (pawn is on {DescribeJob(cur)}; something cleared or replaced the queue)", false);
                return;
            }

            string why = null;
            if (!pausedForNeed.ContainsKey(pawn)) why = "the pause ended";
            else if (!activeSweeps.ContainsKey(pawn)) why = "the order was cancelled";
            else if (NeedMonitor.FoodSatisfied(pawn)) why = "Food is back above its threshold";
            else if (pawn.Dead || pawn.Downed || pawn.Drafted || pawn.InMentalState || !pawn.Spawned) why = "the pawn is " + (pawn.Dead ? "dead" : pawn.Downed ? "downed" : pawn.Drafted ? "drafted" : pawn.InMentalState ? "in a mental state" : "not on the map");
            else
            {
                string food = MealProblem(pawn, qm.Food);
                if (food != null) why = food;
            }
            if (why != null)
            {
                DropQueuedMeal(pawn, qm, why, true);
            }
        }

        private void DropQueuedMeal(Pawn pawn, QueuedMeal qm, string why, bool removeFromQueue)
        {
            JobQueue queue = pawn.jobs?.jobQueue;
            if (removeFromQueue && queue != null)
            {
                for (int i = 0; i < queue.Count; i++)
                {
                    if (queue[i]?.job != null && queue[i].job.loadID == qm.LoadID)
                    {
                        QueuedJob removed = queue.Extract(queue[i].job);
                        removed?.Cleanup(pawn, false);
                        break;
                    }
                }
            }
            if (ourJob.TryGetValue(pawn, out Job mine) && mine != null && mine.loadID == qm.LoadID)
            {
                ourJob.Remove(pawn);
            }
            queuedMeals.Remove(pawn);
            Logger.Order($"ORDER {qm.OrderId} ended (queued meal dropped before it started: {why}): {pawn.LabelShort} Ingest {qm.Food?.LabelShort}");
            Logger.Message($"{pawn.LabelShort}: queued forced meal dropped before it started - {why}");
        }

        // Null when the meal can still be eaten, else the exact reason it cannot.
        private static string MealProblem(Pawn pawn, Thing food)
        {
            if (food == null || food.Destroyed)
            {
                return "the meal is gone (destroyed or used up)";
            }
            if (pawn.inventory != null && pawn.inventory.innerContainer.Contains(food))
            {
                return null;
            }
            if (!food.Spawned)
            {
                return $"the meal is not in the pawn's inventory (held by {food.ParentHolder?.ToString() ?? "nothing"})";
            }
            if (food.IsForbidden(pawn))
            {
                return "the meal is forbidden";
            }
            if (!pawn.CanReserve(food))
            {
                Pawn other = pawn.Map?.reservationManager?.FirstRespectedReserver(food, pawn);
                return $"the meal is reserved by {other?.LabelShort ?? "someone else"}";
            }
            return null;
        }

        // Writes one line when the Ingest job just handed over ends, naming why as exactly
        // as the game state allows. Used for queued meals and for forced meals given at once.
        private void AddMealEndLine(Pawn pawn, Thing food, float foodBefore, string orderId)
        {
            JobDriver driver = pawn.jobs?.curDriver;
            if (driver == null)
            {
                return;
            }
            string name = pawn.LabelShort;
            string foodName = food?.LabelShort ?? "meal";
            driver.AddFinishAction(condition =>
            {
                string detail;
                if (pawn.Dead) detail = "pawn dead";
                else if (pawn.Downed) detail = "pawn downed";
                else if (pawn.InMentalState) detail = "pawn in a mental state";
                else if (pawn.Drafted) detail = "pawn drafted";
                else if (condition == JobCondition.Succeeded)
                {
                    detail = $"ate it, Food {foodBefore * 100f:F0}% to {(pawn.needs?.food?.CurLevelPercentage ?? 0f) * 100f:F0}%";
                }
                else
                {
                    detail = MealProblem(pawn, food) ?? $"{condition}; the meal is still there and not forbidden or reserved, so the cause is not known from game state";
                }
                if (orderId != null)
                {
                    Logger.Order($"ORDER {orderId} ended ({condition}: {detail}): {name} Ingest {foodName}");
                }
                Logger.Message($"{name}: forced meal of {foodName} ended {condition} - {detail}");
            });
        }
    }
}
