using System;
using System.Collections.Generic;
using RimWorld;
using Verse;
using Verse.AI;
using DoNotBeLazy.Comps;
using DoNotBeLazy.Core;
using DoNotBeLazy.Utility;

namespace DoNotBeLazy.Components
{
    // Section 82 (2026-12-21): a bench order whose bills cannot be done ends at once
    // instead of waiting out the retries. A bench flagged "always use" is held by
    // nobody then (also when another pawn holds it); the section 73 pick, which
    // probes JobOnThing first, assigns again when a bill can be done. A plain *
    // order ends only when every due bill is proven impossible; nothing asks again.
    public partial class SweepManager
    {
        // Vanilla skips a bill for 500-600 ticks after a failed ingredient search,
        // forced or not (WorkGiver_DoBill.StartOrResumeBillJob), so a null answer
        // is asked again once with those cooldowns lifted before it is believed.
        private static Job AskUnparked(WorkGiver_Scanner scanner, Pawn pawn, SweepOrder order)
        {
            if (!(order.WorkstationTarget is IBillGiver giver) || giver.BillStack == null)
            {
                return null;
            }

            var bills = new List<Bill>(giver.BillStack.Bills);
            List<int> cooldowns = bills.ConvertAll(b => b.nextTickToSearchForIngredients);
            foreach (Bill bill in bills)
            {
                bill.nextTickToSearchForIngredients = 0;
            }

            Job job = null;
            try
            {
                job = BillJobFor(scanner, pawn, order) ?? scanner.JobOnThing(pawn, order.WorkstationTarget, true);
            }
            finally
            {
                for (int i = 0; i < bills.Count; i++)
                {
                    // keep vanilla's new cooldown where this search failed
                    if (bills[i] != job?.bill && bills[i].nextTickToSearchForIngredients == 0)
                    {
                        bills[i].nextTickToSearchForIngredients = cooldowns[i];
                    }
                }
            }
            return job;
        }

        // The pawn got no job (job null) or the bench is held by another pawn. True
        // when the order was ended. "No bills left", a bench without power (section
        // 78), finish orders (section 80), vehicles and scanners keep their own
        // handling; so does a plain order on a held bench (Q229.2, open).
        private bool TryReleaseNoBill(Pawn pawn, SweepOrder order, Job job)
        {
            Thing bench = order.WorkstationTarget;
            if (FinishPending(order) || VehicleCompat.IsPersistentTargetWork(order.WorkGiverDef)
                || !(bench is Building) || !(bench is IBillGiver giver) || giver.BillStack == null
                || !giver.BillStack.AnyShouldDoNow || BenchHasNoPower(bench))
            {
                return false;
            }

            bool flagged = IsAlwaysUse(bench);
            bool held = !map.reservationManager.CanReserve(pawn, bench);
            if (job != null ? !flagged || !held || job.targetA.Thing != bench : !flagged && held)
            {
                return false;
            }

            string why;
            string kinds;
            try
            {
                if (held)
                {
                    Pawn holder = map.reservationManager.FirstRespectedReserver(bench, pawn);
                    why = kinds = "the bench is held by " + (holder != null ? holder.LabelShort : "another pawn");
                }
                else if (!JudgeBills(pawn, order, bench, giver, out why, out kinds) && !flagged)
                {
                    return false; // not proven: the retries go on as before
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"no-bill check failed for {pawn.LabelShort} at {BenchText(bench)}: {ex}");
                return false;
            }

            if (flagged)
            {
                alwaysUseReason[bench] = "no bill can be done: " + kinds;
            }
            consecutiveFailures.Remove(pawn);
            workstationRetryAt.Remove(pawn);
            RemoveSweep(pawn, $"no bill can be done at {bench.LabelShort}: {why}");
            return true;
        }

        // Why this pawn can do none of the due bills, asked of the bills and the bench
        // themselves. False when something may pass by itself or the cause is unknown:
        // a needed stack or the unfinished item reserved by another pawn, ingredients
        // there but still no job, a fire. Once per check of a pawn that got no job.
        private bool JudgeBills(Pawn pawn, SweepOrder order, Thing bench, IBillGiver giver, out string why, out string kinds)
        {
            BenchStateText(bench, giver, pawn, out string benchReason);
            if (benchReason != null)
            {
                why = kinds = benchReason;
                CompRefuelable fuel = bench.TryGetComp<CompRefuelable>();
                return !benchReason.Contains("on fire") && !benchReason.Contains("not identified")
                    && !(fuel != null && !fuel.HasFuel && ReservedByOther(pawn, t => fuel.Props.fuelFilter.Allows(t)));
            }

            bool proven = true;
            var workGivers = new List<WorkGiverDef> { order.WorkGiverDef };
            var one = new List<Pawn> { pawn };
            var byKind = new Dictionary<string, List<string>>();
            foreach (Bill bill in giver.BillStack.Bills)
            {
                if (!bill.ShouldDoNow() || (bill.recipe.requiredGiverWorkType != null && bill.recipe.requiredGiverWorkType != order.WorkGiverDef.workType))
                {
                    continue;
                }
                string key = null;
                string reason = WhyBillGotNoWorker(bench, bill, workGivers, one, true, ref key, pawn);
                string kind = ShortBillReason(key ?? reason) ?? "reason not known";
                if (reason == null || (key ?? reason).StartsWith("ingredients exist"))
                {
                    proven = false;
                }
                else if (bill is Bill_ProductionWithUft u && u.BoundUft != null)
                {
                    UnfinishedThing item = u.BoundUft;
                    // carried or packed: it will be put down again
                    proven &= item.Spawned
                        ? item.IsForbidden(pawn) || pawn.CanReserve(item)
                        : !item.SpawnedOrAnyParentSpawned;
                }
                else if ((key ?? reason).StartsWith("ingredients missing"))
                {
                    float radiusSq = bill.ingredientSearchRadius * bill.ingredientSearchRadius;
                    proven &= !ReservedByOther(pawn, t => bill.IsFixedOrAllowedIngredient(t)
                        && bill.recipe.ingredients.Exists(i => i.filter.Allows(t))
                        && (bill.ingredientSearchRadius >= 998f || (t.PositionHeld - bench.Position).LengthHorizontalSquared < radiusSq));
                }
                if (!byKind.TryGetValue(kind, out List<string> names))
                {
                    byKind[kind] = names = new List<string>();
                }
                string name = bill.recipe.ProducedThingDef?.label ?? bill.Label;
                if (names.Count < 3 && !names.Contains(name))
                {
                    names.Add(name);
                }
            }

            if (byKind.Count == 0)
            {
                why = kinds = "the bills left need another work type";
                return true;
            }
            var parts = new List<string>();
            foreach (KeyValuePair<string, List<string>> kv in byKind)
            {
                parts.Add($"{kv.Key} for {string.Join(", ", kv.Value.ToArray())}");
            }
            why = string.Join("; ", parts.ToArray());
            var sorted = new List<string>(byKind.Keys);
            sorted.Sort(StringComparer.Ordinal);
            kinds = string.Join(", ", sorted.ToArray());
            return proven;
        }

        // True when a matching stack is busy and may come free: reserved by another
        // pawn, in any pawn's hands, or in a pack it will be put down from.
        private bool ReservedByOther(Pawn pawn, Predicate<Thing> wanted)
        {
            foreach (Thing t in map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver))
            {
                if (t.Spawned && wanted(t) && !t.IsForbidden(pawn) && !pawn.CanReserve(t))
                {
                    return true;
                }
            }
            foreach (Pawn other in map.mapPawns.AllPawnsSpawned)
            {
                Thing inHands = other.carryTracker?.CarriedThing;
                if (inHands != null && wanted(inHands))
                {
                    return true;
                }
                if (PackedToPutDown(other, wanted))
                {
                    return true;
                }
            }
            return false;
        }

        // Pack stacks that go back on the map: this mod's hauling cargo, Pick Up And
        // Haul's tagged stacks (read by name, no reference), or a pack being emptied.
        // Food, drugs and medicine a pawn keeps for itself do not count.
        private static bool PackedToPutDown(Pawn pawn, Predicate<Thing> wanted)
        {
            ThingOwner pack = pawn.inventory?.innerContainer;
            if (pack == null || pack.Count == 0)
            {
                return false;
            }
            CompDnblCargo cargo = pawn.GetComp<CompDnblCargo>();
            HashSet<Thing> puah = null;
            foreach (ThingComp comp in pawn.AllComps)
            {
                if (comp.GetType().Name == "CompHauledToInventory")
                {
                    puah = comp.GetType().GetMethod("GetHashSet")?.Invoke(comp, null) as HashSet<Thing>;
                }
            }
            foreach (Thing t in pack)
            {
                if ((pawn.inventory.UnloadEverything || (cargo != null && cargo.IsCarrying(t)) || (puah != null && puah.Contains(t)))
                    && wanted(t))
                {
                    return true;
                }
            }
            return false;
        }

        private static string ShortBillReason(string key)
        {
            if (key == null)
            {
                return null;
            }
            if (key.StartsWith("ingredients missing")) { return "no material"; }
            if (key.StartsWith("ingredients exist")) { return "material or a spot at the bench is reserved, forbidden or unreachable"; }
            if (key.StartsWith("bound to")) { return "an unfinished item waits for its maker"; }
            if (key.StartsWith("research missing")) { return "research missing"; }
            if (key.StartsWith("no free pawn may") || key.StartsWith("skill missing") || key.StartsWith("bill restricted")) { return "skill or bill restriction"; }
            return key;
        }

        // The bench line's reason when free pawns were asked and none got a job.
        private string WhyNobodyGotAJob(Thing bench)
        {
            CompRefuelable fuel = bench.TryGetComp<CompRefuelable>();
            if (fuel != null && !fuel.HasFuel)
            {
                return "no bill can be done: no fuel for the bench";
            }
            var found = new List<string>();
            if (alwaysUseBillReason.TryGetValue(bench, out Dictionary<Bill, string> last))
            {
                foreach (string key in last.Values)
                {
                    string text = ShortBillReason(key);
                    if (text != null && !found.Contains(text))
                    {
                        found.Add(text);
                    }
                }
            }
            found.Sort(StringComparer.Ordinal);
            return "no bill can be done: " + (found.Count > 0 ? string.Join(", ", found.ToArray()) : "no free pawn was given a job (bench or item unreachable or reserved)");
        }

        // From a flagged bench's poll: the bills are complete, so a pawn that is paused
        // or not yet on the bench lets go now instead of when it next asks. A pawn on
        // its bench job, or hauling the product, ends by itself.
        private void ReleaseWhenBillsDone(Thing bench)
        {
            List<Pawn> done = null;
            foreach (KeyValuePair<Pawn, SweepOrder> kv in activeSweeps)
            {
                Pawn pawn = kv.Key;
                if (kv.Value.WorkstationTarget != bench || FinishPending(kv.Value) || alwaysUseBorrowed.ContainsKey(pawn)
                    || (!pausedForNeed.ContainsKey(pawn) && IsOwnOrderStep(pawn, pawn.jobs?.curJob))
                    || (pawn.CurJobDef == JobDefOf.HaulToCell && pawn.carryTracker?.CarriedThing != null)
                    // ending it now would start the queued order and wake a resting pawn
                    || (pausedForNeed.ContainsKey(pawn) && !pawn.Drafted && queuedOrders.ContainsKey(pawn)))
                {
                    continue;
                }
                (done ?? (done = new List<Pawn>())).Add(pawn);
            }
            for (int i = 0; done != null && i < done.Count; i++)
            {
                alwaysUsePickTick.Remove(bench); // not a failed pick
                RemoveSweep(done[i], $"no bills left at {bench.LabelShort}");
            }
        }
    }
}
