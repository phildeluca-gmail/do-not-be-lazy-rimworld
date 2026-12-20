using System;
using System.Collections.Generic;
using RimWorld;
using Verse;
using Verse.AI;
using Verse.AI.Group;
using DoNotBeLazy.Core;
using DoNotBeLazy.Utility;

namespace DoNotBeLazy.Components
{
    // Section 73 (2026-12-19, built on 207.2-A, 207.3-A, 207.4-A, 207.5-B): a
    // bench flagged "always use" is kept supplied with a worker. The worker is
    // handed an ordinary * bench order through BeginWorkstationSweep, exactly
    // as a click would, so pausing, resuming, saving and the ORDER log lines
    // are that order's existing behaviour. The flag is a property of the bench,
    // not of the order, so it outlives any one worker's order.
    //
    // No Harmony patch: the checkbox is drawn by ResumeBillsPatch (the Bills
    // tab postfix that already exists). No LOCKED code is edited; NoteOrderIssued
    // (H2) is reached only through BeginWorkstationSweep.
    public partial class SweepManager
    {
        // How often each flagged bench is looked at. Nothing runs when none is flagged.
        // The benches are spread over the interval, one every AlwaysUseSlotTicks, so
        // several benches that cannot find a worker do not all search in the same tick.
        private const int AlwaysUsePollTicks = 250;
        private const int AlwaysUseSlotTicks = 10;

        // After a pick that found nobody to give a job (ingredients missing, every
        // pawn refused) or whose order failed at once, that bench is left alone this
        // long. Also how long a pawn the player sent elsewhere is not picked again.
        private const int AlwaysUseBackoffTicks = 2500;

        // An order that is gone this soon after the pick ended at once.
        private const int AlwaysUseQuickEndTicks = 600;

        // What a bill whose ingredients were not found waits before anyone searches
        // again: the middle of vanilla's 500-600 (WorkGiver_DoBill.ReCheckFailedBillTicksRange).
        private const int FailedIngredientSearchTicks = 550;

        private const int NoArea = -1;

        // Saved. Benches on this map flagged "always use", in the order flagged.
        private List<Thing> alwaysUseBenches = new List<Thing>();

        // Not saved: all of it is rebuilt by the next poll.
        private readonly Dictionary<Thing, int> alwaysUseBackoffUntil = new Dictionary<Thing, int>();
        private readonly Dictionary<Thing, string> alwaysUseReason = new Dictionary<Thing, string>();
        private readonly Dictionary<Thing, int> alwaysUsePickTick = new Dictionary<Thing, int>();
        // Pawns not picked before this tick: the player sent them off a flagged bench,
        // or their order there failed at once.
        private readonly Dictionary<Pawn, int> alwaysUseSkipUntil = new Dictionary<Pawn, int>();
        // Last reason logged per due bill of a flagged bench (without its counts and
        // the checked pawn's name), so a line is written only when the reason changes.
        private readonly Dictionary<Thing, Dictionary<Bill, string>> alwaysUseBillReason = new Dictionary<Thing, Dictionary<Bill, string>>();

        public bool IsAlwaysUse(Thing bench)
        {
            return bench != null && alwaysUseBenches.Contains(bench);
        }

        // Called by the Bills tab checkbox. Turning it on checks the bench at
        // once; turning it off only stops new picks, the current worker's
        // order carries on as a normal order.
        public void SetAlwaysUse(Thing bench, bool on)
        {
            if (bench == null || on == IsAlwaysUse(bench))
            {
                return;
            }

            if (on)
            {
                int due = (bench is IBillGiver giver && giver.BillStack != null) ? DueBillCount(giver) : 0;
                alwaysUseBenches.Add(bench);
                Logger.Order($"ALWAYS-USE on: {BenchText(bench)} (bills to do now: {due})");
                try { CheckAlwaysUseBench(bench, "flag turned on"); }
                catch (Exception ex) { Logger.Warning($"ALWAYS-USE check failed for {BenchText(bench)}: {ex}"); }
            }
            else
            {
                alwaysUseBenches.Remove(bench);
                ForgetAlwaysUse(bench);
                Logger.Order($"ALWAYS-USE off: {BenchText(bench)} (toggled by the player; the current worker's order carries on)");
            }
        }

        public override void MapRemoved()
        {
            base.MapRemoved();
            foreach (Thing bench in alwaysUseBenches)
            {
                if (bench != null)
                {
                    Logger.Order($"ALWAYS-USE off: {BenchText(bench)} (its map was removed)");
                }
            }
            alwaysUseBenches.Clear();
        }

        private void ExposeAlwaysUse()
        {
            bool saving = Scribe.mode == LoadSaveMode.Saving;
            if (saving)
            {
                alwaysUseBenches.RemoveAll(b => b == null || b.Destroyed);
                if (alwaysUseBenches.Count == 0)
                {
                    return; // no node, as for the order lists above
                }
            }

            // A save made before this feature has no node: Look leaves null.
            Scribe_Collections.Look(ref alwaysUseBenches, "dnblAlwaysUseBenches", LookMode.Reference);
            if (alwaysUseBenches == null)
            {
                alwaysUseBenches = new List<Thing>();
            }
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                alwaysUseBenches.RemoveAll(b => b == null || b.Destroyed);
            }
        }

        private void PollAlwaysUse()
        {
            int tick = Find.TickManager.TicksGame % AlwaysUsePollTicks;
            if (alwaysUseBenches.Count == 0 || tick % AlwaysUseSlotTicks != 0)
            {
                return;
            }

            const int slots = AlwaysUsePollTicks / AlwaysUseSlotTicks;
            // A check can drop its bench from the list; the one that moves into its
            // place waits for the next round.
            for (int i = tick / AlwaysUseSlotTicks; i < alwaysUseBenches.Count; i += slots)
            {
                // Nothing may escape: MapComponentTick serves every * order after this.
                try
                {
                    Thing bench = alwaysUseBenches[i];
                    try
                    {
                        CheckAlwaysUseBench(bench, "poll found no worker on the bench");
                    }
                    catch (Exception ex)
                    {
                        alwaysUseBackoffUntil[bench] = Find.TickManager.TicksGame + AlwaysUseBackoffTicks;
                        SetAlwaysUseReason(bench, "check threw " + ex.GetType().Name, ex.ToString());
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warning($"ALWAYS-USE poll failed: {ex}");
                }
            }
        }

        private void CheckAlwaysUseBench(Thing bench, string trigger)
        {
            if (bench == null || bench.Destroyed)
            {
                DropAlwaysUse(bench, "bench destroyed");
                return;
            }
            if (!bench.Spawned || bench.Map != map)
            {
                DropAlwaysUse(bench, "bench minified or no longer on this map");
                return;
            }
            if (!(bench is IBillGiver giver) || giver.BillStack == null)
            {
                DropAlwaysUse(bench, "it is not a bill bench");
                return;
            }

            // A worker's order counts even while it is paused (need, power) or retrying.
            // A drafted worker's does not (207.6-B): it is collected here and ended
            // only once another pawn really holds the bench.
            var draftedHolders = new List<Pawn>();
            if (BenchServed(bench, giver, draftedHolders))
            {
                alwaysUseReason.Remove(bench);
                alwaysUseBillReason.Remove(bench);
                return;
            }

            int now = Find.TickManager.TicksGame;

            // "Until bills are done": nothing due means idle, flag stays on.
            if (!giver.BillStack.AnyShouldDoNow)
            {
                SetAlwaysUseReason(bench, "no bill is due now; the flag stays on", null);
                return;
            }
            if (!CanBeWorkedOrRefuelled(bench, giver))
            {
                SetAlwaysUseReason(bench, "the bench cannot be used now (no power, broken down, or out of fuel with automatic refuelling off)", null);
                return;
            }
            if (alwaysUseBackoffUntil.TryGetValue(bench, out int until) && now < until)
            {
                return;
            }
            alwaysUseBackoffUntil.Remove(bench);

            PickWorker(bench, giver, trigger);
            if (draftedHolders.Count > 0)
            {
                HandBenchOver(bench, draftedHolders);
            }
        }

        // 207.6-B. The drafted worker's order is ended only when another pawn now holds
        // the bench. If nobody took it, the order stays paused and the pawn resumes
        // when undrafted. Applies to any order on a flagged bench, whoever gave it.
        private void HandBenchOver(Thing bench, List<Pawn> draftedHolders)
        {
            Pawn newWorker = null;
            foreach (KeyValuePair<Pawn, SweepOrder> kv in activeSweeps)
            {
                if (kv.Value.WorkstationTarget == bench && !draftedHolders.Contains(kv.Key) && AlwaysUseWorkerPresent(kv.Key) && !kv.Key.Drafted)
                {
                    newWorker = kv.Key;
                    break;
                }
            }
            if (newWorker == null)
            {
                return;
            }
            foreach (Pawn drafted in draftedHolders)
            {
                if (activeSweeps.TryGetValue(drafted, out SweepOrder o) && o.WorkstationTarget == bench)
                {
                    RemoveSweep(drafted, $"the pawn was drafted, bench given to another pawn ({newWorker.LabelShort})");
                }
            }
        }

        // User order 2026-12-19, "always include slaves": free colonists and the
        // colony's slaves on this map. FreeColonistsSpawned leaves out a pawn with a
        // HostFaction, so slaves are added from their own list; IsColonist is false for
        // a slave who is escaping or rebelling. A copy: vanilla reuses its result list.
        private List<Pawn> AlwaysUsePool()
        {
            var pool = new List<Pawn>(map.mapPawns.FreeColonistsSpawned);
            foreach (Pawn slave in map.mapPawns.SlavesOfColonySpawned)
            {
                if (slave.IsColonist && !pool.Contains(slave))
                {
                    pool.Add(slave);
                }
            }
            return pool;
        }

        private void PickWorker(Thing bench, IBillGiver giver, string trigger)
        {
            int now = Find.TickManager.TicksGame;

            // One bench can serve bills of several work types, each through its own
            // work giver (vanilla campfire: cooking, and hauling for burning things).
            List<WorkGiverDef> workGivers = DueWorkGivers(bench, giver);
            if (workGivers.Count == 0)
            {
                alwaysUseBackoffUntil[bench] = now + AlwaysUseBackoffTicks;
                SetAlwaysUseReason(bench, "no work giver serves the bills that are due", null);
                return;
            }

            // A bench another pawn holds is not taken (section 35).
            if (map.reservationManager.TryGetReserver(bench, Faction.OfPlayer, out Pawn holder))
            {
                SetAlwaysUseReason(bench, "the bench is held by another pawn", $"held by {holder.LabelShort}");
                return;
            }

            List<Pawn> pool = AlwaysUsePool();
            int asked = 0;
            var passedTexts = new List<string>();
            foreach (WorkGiverDef workGiver in workGivers)
            {
                if (TryPickWorker(bench, giver, workGiver, pool, trigger, out int candidates, out string passedText))
                {
                    return;
                }
                asked += candidates;
                passedTexts.Add($"{workGiver.defName}: {passedText}");
            }

            string passedAll = string.Join("; ", passedTexts.ToArray());
            if (asked == 0)
            {
                // Per-bill reasons only when the bench's own reason changed (no ingredient search without a free pawn).
                if (SetAlwaysUseReason(bench, "nobody is free and able to work it", $"{pool.Count} colonists and slaves, passed over: {passedAll}"))
                {
                    LogDueBillReasons(bench, giver, workGivers, pool, false);
                }
                return;
            }
            alwaysUseBackoffUntil[bench] = now + AlwaysUseBackoffTicks;
            SetAlwaysUseReason(bench, "no free pawn was given a job on the bench (ingredients or fuel missing, a bill's pawn, slave or skill limit, or unreachable)", $"{asked} free pawn(s) asked, none got a job; passed over: {passedAll}");
            LogDueBillReasons(bench, giver, workGivers, pool, true);
        }

        // One work giver of the bench: rank the free pawns, ask each quietly, and give
        // the first with a job an ordinary * bench order. True when one took it.
        private bool TryPickWorker(Thing bench, IBillGiver giver, WorkGiverDef workGiver, List<Pawn> pool, string trigger, out int candidateCount, out string passedText)
        {
            int now = Find.TickManager.TicksGame;
            var scanner = (WorkGiver_Scanner)workGiver.Worker;

            var candidates = new List<Pawn>();
            var passed = new Dictionary<string, int>();
            foreach (Pawn p in pool)
            {
                string block = AlwaysUseBlock(p, workGiver);
                if (block == null)
                {
                    candidates.Add(p);
                }
                else
                {
                    passed.TryGetValue(block, out int n);
                    passed[block] = n + 1;
                }
            }
            candidateCount = candidates.Count;
            passedText = passed.Count == 0 ? "none" : string.Join(", ", ToCountText(passed));
            if (candidates.Count == 0)
            {
                return false;
            }

            // 207.1 choice among the eligible, builder's choice: the one best at the work
            // type's skill, then work speed, then move speed (RankForWorkstation, as a click ranks).
            List<Pawn> ranked = RankForWorkstation(candidates, workGiver);
            SkillDef skill = workGiver.workType?.relevantSkills != null && workGiver.workType.relevantSkills.Count > 0
                ? workGiver.workType.relevantSkills[0] : null;

            // A failed ingredient search puts the bill on a 500-600 tick cooldown for
            // EVERY pawn (Bill.nextTickToSearchForIngredients), so one pawn whose allowed
            // area has no ingredients would answer for the whole colony. The cooldowns
            // are lifted for each pawn and set again at the end. The search starts at the
            // bench, so pawns with the same allowed area get the same answer: one full
            // search per bill and area, and none once an unrestricted pawn found nothing.
            var bills = new List<Bill>(giver.BillStack.Bills);
            List<int> cooldowns = bills.ConvertAll(b => b.nextTickToSearchForIngredients);
            var failedSearches = new HashSet<KeyValuePair<int, Bill>>();
            var failedBills = new HashSet<Bill>();
            var noFuelAreas = new HashSet<int>();
            CompRefuelable fuel = bench.TryGetComp<CompRefuelable>();
            bool needsFuel = fuel != null && !fuel.HasFuel;
            Bill takenBill = null;
            bool throwLogged = false;

            string keysBefore = LastClickKeys;
            LastClickKeys = "always-use flag, no click";
            try
            {
                for (int i = 0; i < ranked.Count; i++)
                {
                    Pawn pawn = ranked[i];
                    try
                    {
                        // JobOnThing does not ask whether the pawn can reach the bench.
                        if (!pawn.CanReach(bench, scanner.PathEndMode, pawn.NormalMaxDanger()))
                        {
                            continue;
                        }

                        int area = pawn.playerSettings?.EffectiveAreaRestrictionInPawnCurrentMap?.ID ?? NoArea;
                        if (needsFuel && (noFuelAreas.Contains(area) || noFuelAreas.Contains(NoArea)))
                        {
                            continue;
                        }
                        foreach (Bill bill in bills)
                        {
                            bool known = (failedSearches.Contains(new KeyValuePair<int, Bill>(area, bill))
                                || failedSearches.Contains(new KeyValuePair<int, Bill>(NoArea, bill))) && !HasOwnUnfinished(pawn, bill);
                            bill.nextTickToSearchForIngredients = known ? now : 0; // skipped while TicksGame <= this
                        }

                        // Quiet probe first: BeginWorkstationSweep logs a line for every
                        // pawn it tries, which would be a line per pawn here.
                        Job job = scanner.JobOnThing(pawn, bench, true);
                        foreach (Bill bill in bills)
                        {
                            if (bill.nextTickToSearchForIngredients > now)
                            {
                                failedSearches.Add(new KeyValuePair<int, Bill>(area, bill));
                                failedBills.Add(bill);
                            }
                        }
                        if (job == null)
                        {
                            if (needsFuel)
                            {
                                noFuelAreas.Add(area);
                            }
                            continue;
                        }

                        Bill offered = job.bill;
                        BeginWorkstationSweep(new List<Pawn> { pawn }, bench, workGiver, scanner, true);
                        if (activeSweeps.TryGetValue(pawn, out SweepOrder got) && got.WorkstationTarget == bench)
                        {
                            takenBill = offered;
                            alwaysUsePickTick[bench] = now;
                            alwaysUseReason.Remove(bench);
                            Logger.Order($"ALWAYS-USE assign: {pawn.LabelShort} to {BenchText(bench)} because {trigger}; ranked {i + 1} of {ranked.Count} by {(skill == null ? "work speed" : skill.defName + " " + SkillLevelOf(pawn, skill))}; passed over: {passedText}");
                            return true;
                        }
                    }
                    catch (Exception ex)
                    {
                        // one warning per attempt: a bench that throws throws for every pawn
                        if (!throwLogged)
                        {
                            throwLogged = true;
                            GroupOrderPawnExceptionCaught(pawn, workGiver.defName, ex);
                        }
                    }
                }
            }
            finally
            {
                LastClickKeys = keysBefore;
                for (int i = 0; i < bills.Count; i++)
                {
                    bills[i].nextTickToSearchForIngredients = bills[i] == takenBill ? 0
                        : failedBills.Contains(bills[i]) ? now + FailedIngredientSearchTicks : cooldowns[i];
                }
            }
            return false;
        }

        // An unfinished item of this pawn's own needs no ingredients, so a search that
        // failed for others says nothing about this pawn.
        private bool HasOwnUnfinished(Pawn pawn, Bill bill)
        {
            ThingDef unfinished = bill.recipe?.unfinishedThingDef;
            return unfinished != null && map.listerThings.ThingsOfDef(unfinished)
                .Exists(t => t is UnfinishedThing u && u.Creator == pawn && u.Recipe == bill.recipe);
        }

        // Called from EndOrder for every order that ends. Says why a flagged bench lost
        // its worker and decides what the next poll may do: normally pick at once; a pawn
        // the player sent elsewhere is passed over for a while so another one is picked;
        // an order that failed right after the pick makes the bench wait.
        private void NoteAlwaysUseOrderEnd(Pawn pawn, SweepOrder ending, string reason)
        {
            Thing bench = ending.WorkstationTarget;
            if (Find.TickManager == null || !IsAlwaysUse(bench))
            {
                return;
            }

            try
            {
                int now = Find.TickManager.TicksGame;
                if (reason.Contains("bench given to another pawn"))
                {
                    // 207.6-B hand-over: the new worker's pick time stays; this pawn may be picked again once undrafted.
                    Logger.Order($"ALWAYS-USE worker gone: {pawn.LabelShort} from {BenchText(bench)} ({reason}); the new worker keeps the bench, {pawn.LabelShort} can be picked again like any other pawn");
                    return;
                }
                bool quick = alwaysUsePickTick.TryGetValue(bench, out int pickedAt) && now - pickedAt < AlwaysUseQuickEndTicks;
                alwaysUsePickTick.Remove(bench);

                string next = "a worker is picked again when a bill is due";
                if (reason.Contains("the player gave this pawn a different order") || reason.Contains("replaced by a new") || reason.Contains("drop everything pressed"))
                {
                    alwaysUseSkipUntil[pawn] = now + AlwaysUseBackoffTicks;
                    next = $"another worker is picked when a bill is due, not {pawn.LabelShort} for {AlwaysUseBackoffTicks} ticks";
                }
                else if (quick && PawnValidator.CanSweep(pawn, ending.WorkGiverDef) && pawn.Map == map
                    && bench is IBillGiver giver && giver.BillStack != null && giver.BillStack.AnyShouldDoNow)
                {
                    // the pawn can still work and a bill is still due: the order failed
                    alwaysUseBackoffUntil[bench] = now + AlwaysUseBackoffTicks;
                    alwaysUseSkipUntil[pawn] = now + 2 * AlwaysUseBackoffTicks;
                    next = $"it failed right after the pick, so the bench waits {AlwaysUseBackoffTicks} ticks and then another worker is tried";
                }
                Logger.Order($"ALWAYS-USE worker gone: {pawn.LabelShort} from {BenchText(bench)} ({reason}); {next}");
            }
            catch (Exception ex)
            {
                Logger.Warning($"ALWAYS-USE end note failed: {ex}");
            }
        }

        // Why this colonist or slave is not picked, or null. The checks are the mod's existing
        // ones (PawnValidator, NeedMonitor); only "on a * order", asleep and
        // player-forced are written here.
        private string AlwaysUseBlock(Pawn pawn, WorkGiverDef workGiver)
        {
            if (activeSweeps.ContainsKey(pawn) || queuedOrders.ContainsKey(pawn))
            {
                return "on another * order"; // 207.3-A
            }
            if (alwaysUseSkipUntil.TryGetValue(pawn, out int skipUntil))
            {
                if (Find.TickManager.TicksGame < skipUntil)
                {
                    return "was just sent elsewhere by the player or just failed at a flagged bench";
                }
                alwaysUseSkipUntil.Remove(pawn);
            }
            string refusal = PawnValidator.RefusalReason(pawn, workGiver);
            if (refusal != null)
            {
                return refusal;
            }
            string groupBlock = PawnValidator.GroupOrderBlock(pawn);
            if (groupBlock != null)
            {
                return groupBlock;
            }
            string need = NeedMonitor.CriticalNeedLabelFor(pawn);
            if (need != null)
            {
                return "is below a need threshold";
            }
            if (!pawn.Awake())
            {
                return "is asleep"; // a sleeper is not woken to fill a bench
            }
            // The order would queue behind these and hold the bench idle until they end.
            if (pawn.InBed())
            {
                return "is in bed";
            }
            if (pawn.GetLord() != null)
            {
                return "is in a caravan, ritual or gathering";
            }
            Job cur = pawn.jobs?.curJob;
            if (cur != null && cur.playerForced && !IsModIssued(cur))
            {
                return "is on a player-forced job";
            }
            return null;
        }

        private bool BenchServed(Thing bench, IBillGiver giver, List<Pawn> draftedHolders)
        {
            foreach (KeyValuePair<Pawn, SweepOrder> kv in activeSweeps)
            {
                if (kv.Value.WorkstationTarget == bench && AlwaysUseWorkerPresent(kv.Key))
                {
                    if (kv.Key.Drafted)
                    {
                        draftedHolders.Add(kv.Key);
                        continue;
                    }
                    // The worker's own kind of bill is done and only bills of another
                    // work type are due: it would wait out eight retries (about 4200
                    // ticks) holding the bench. End it; the next poll picks for the rest.
                    if (workstationRetryAt.ContainsKey(kv.Key) && !pausedForNeed.ContainsKey(kv.Key)
                        && kv.Value.FinishUft == null && kv.Value.WorkGiverDef.Worker is WorkGiver_DoBill
                        && giver.BillStack.AnyShouldDoNow && !HasDueBillFor(giver, kv.Value.WorkGiverDef))
                    {
                        alwaysUsePickTick.Remove(bench); // not a failed pick
                        RemoveSweep(kv.Key, $"no {kv.Value.WorkGiverDef.workType?.defName} bills left at {bench.LabelShort}, the rest need another work type");
                    }
                    return true; // at once: activeSweeps may just have changed
                }
            }
            foreach (KeyValuePair<Pawn, List<SweepOrder>> kv in queuedOrders)
            {
                if (kv.Value.Exists(o => o.WorkstationTarget == bench) && AlwaysUseWorkerPresent(kv.Key))
                {
                    if (kv.Key.Drafted && activeSweeps.TryGetValue(kv.Key, out SweepOrder own) && own.WorkstationTarget != bench)
                    {
                        continue; // drafted pawn holding the bench only in its queue: not handed over, not served
                    }
                    return true;
                }
            }
            return false;
        }

        // A worker already out of action is cleared by the tick pass within a second.
        private bool AlwaysUseWorkerPresent(Pawn pawn)
        {
            return pawn != null && !pawn.Dead && !pawn.Downed && !pawn.InMentalState && pawn.Map == map;
        }

        // Out of fuel still counts as workable: the bench order's first job is then the
        // refuel, unless the player switched automatic refuelling off.
        private static bool CanBeWorkedOrRefuelled(Thing bench, IBillGiver giver)
        {
            if (giver.CurrentlyUsableForBills())
            {
                return true;
            }
            CompRefuelable fuel = bench.TryGetComp<CompRefuelable>();
            return fuel != null && !fuel.HasFuel && fuel.allowAutoRefuel && giver.UsableForBillsAfterFueling();
        }

        // Every work giver that serves this bench (found as AdoptFinishOrder finds it)
        // and has a due bill of its work type.
        private static List<WorkGiverDef> DueWorkGivers(Thing bench, IBillGiver giver)
        {
            var found = new List<WorkGiverDef>();
            foreach (WorkGiverDef d in DefDatabase<WorkGiverDef>.AllDefsListForReading)
            {
                if (d.fixedBillGiverDefs != null && d.fixedBillGiverDefs.Contains(bench.def) && d.Worker is WorkGiver_Scanner && HasDueBillFor(giver, d))
                {
                    found.Add(d);
                }
            }
            return found;
        }

        // The work type test is WorkGiver_DoBill.StartOrResumeBillJob's own.
        private static bool HasDueBillFor(IBillGiver giver, WorkGiverDef workGiver)
        {
            foreach (Bill bill in giver.BillStack.Bills)
            {
                if ((bill.recipe.requiredGiverWorkType == null || bill.recipe.requiredGiverWorkType == workGiver.workType) && bill.ShouldDoNow())
                {
                    return true;
                }
            }
            return false;
        }

        private static int DueBillCount(IBillGiver giver)
        {
            int n = 0;
            foreach (Bill bill in giver.BillStack.Bills)
            {
                if (bill.ShouldDoNow())
                {
                    n++;
                }
            }
            return n;
        }

        // One line each time the reason changes; cleared when the bench is served again.
        // True when the reason changed and a line was written.
        private bool SetAlwaysUseReason(Thing bench, string reason, string detail)
        {
            if (alwaysUseReason.TryGetValue(bench, out string old) && old == reason)
            {
                return false;
            }
            alwaysUseReason[bench] = reason;
            Logger.Order($"ALWAYS-USE waiting: {BenchText(bench)}: {reason}" + (detail == null ? "" : $" ({detail})"));
            return true;
        }

        // ---- Why a due bill got no worker (user order 2026-12-19) ----
        // Runs only on the failing check, and writes a line per due bill only when that
        // bill's reason differs from the one last written for it. Vanilla's own results
        // are used where they exist: Bill.PawnAllowedToStartAnew sets JobFailReason,
        // RecipeDef.FirstSkillRequirementPawnDoesntSatisfy and AvailableNow give the
        // skill and research, Bill_ProductionWithUft gives the bound worker, and
        // WorkGiver_DoBill's own (private) TryFindBestBillIngredients gives the missing
        // ingredients, which are then sorted into the reasons it rejects a thing for.
        private static readonly System.Reflection.MethodInfo FindBillIngredients =
            typeof(WorkGiver_DoBill).GetMethod("TryFindBestBillIngredients",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);

        private void LogDueBillReasons(Thing bench, IBillGiver giver, List<WorkGiverDef> workGivers, List<Pawn> pool, bool searchIngredients)
        {
            try
            {
                if (!alwaysUseBillReason.TryGetValue(bench, out Dictionary<Bill, string> last))
                {
                    last = new Dictionary<Bill, string>();
                    alwaysUseBillReason[bench] = last;
                }
                var due = new List<Bill>();
                foreach (Bill bill in giver.BillStack.Bills)
                {
                    if (bill.ShouldDoNow())
                    {
                        due.Add(bill);
                    }
                }
                foreach (Bill gone in new List<Bill>(last.Keys))
                {
                    if (!due.Contains(gone))
                    {
                        last.Remove(gone);
                    }
                }
                foreach (Bill bill in due)
                {
                    string reason;
                    string key = null;
                    try { reason = WhyBillGotNoWorker(bench, bill, workGivers, pool, searchIngredients, ref key); }
                    catch (Exception ex) { reason = "could not be worked out (" + ex.GetType().Name + ")"; }
                    key = key ?? reason;
                    if (reason == null || (last.TryGetValue(bill, out string old) && old == key))
                    {
                        continue;
                    }
                    last[bill] = key;
                    Logger.Order($"ALWAYS-USE bill: {BenchText(bench)}: {bill.Label}: {reason}");
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"ALWAYS-USE bill reasons failed for {BenchText(bench)}: {ex}");
            }
        }

        // key: the reason without stack counts, pawn counts and the checked pawn's name,
        // which differ on nearly every check; left null when the reason has none.
        private string WhyBillGotNoWorker(Thing bench, Bill bill, List<WorkGiverDef> workGivers, List<Pawn> pool, bool searchIngredients, ref string key)
        {
            WorkGiverDef wg = workGivers.Find(w => bill.recipe.requiredGiverWorkType == null || bill.recipe.requiredGiverWorkType == w.workType);
            if (wg == null)
            {
                return "no work giver of this bench serves the bill's work type";
            }
            if (!bill.recipe.AvailableNow)
            {
                var missing = new List<string>();
                if (bill.recipe.researchPrerequisite != null && !bill.recipe.researchPrerequisite.IsFinished) { missing.Add(bill.recipe.researchPrerequisite.LabelCap); }
                if (bill.recipe.researchPrerequisites != null)
                {
                    foreach (ResearchProjectDef r in bill.recipe.researchPrerequisites)
                    {
                        if (!r.IsFinished) { missing.Add(r.LabelCap); }
                    }
                }
                return "research missing: " + (missing.Count == 0 ? "the recipe is not available yet" : string.Join(", ", missing.ToArray()));
            }
            if (bill is Bill_ProductionWithUft uftBill && uftBill.BoundUft != null)
            {
                Pawn bound = uftBill.BoundWorker;
                string why = bound == null || bound.Dead ? "its worker is gone"
                    : bound.Drafted ? $"{bound.LabelShort} is drafted"
                    : AlwaysUseBlock(bound, wg) is string blocked ? $"{bound.LabelShort} {blocked}"
                    : $"{bound.LabelShort} could not take it (reservation, forbidden or unreachable)";
                return $"bound to {(bound == null ? "a missing pawn" : bound.LabelShort + "'s")} unfinished item, {why}";
            }

            // Free pawns first; a bill with no free pawn is the bench line's reason.
            var free = new List<Pawn>();
            foreach (Pawn p in pool)
            {
                if (AlwaysUseBlock(p, wg) == null)
                {
                    free.Add(p);
                }
            }
            if (free.Count == 0)
            {
                return "no free pawn can take it (see the waiting line above for who was passed over and why)";
            }

            // Vanilla's own per-pawn checks, one count per distinct reason.
            var reasons = new Dictionary<string, int>();
            Pawn probe = null;
            foreach (Pawn p in free)
            {
                string no = null;
                JobFailReason.Clear();
                if (!bill.PawnAllowedToStartAnew(p))
                {
                    no = JobFailReason.HaveReason ? JobFailReason.Reason
                        : bill.PawnRestriction != null ? $"bill restricted to {bill.PawnRestriction.LabelShort}"
                        : bill.SlavesOnly ? "bill restricted to slaves" : "bill restricted to another kind of pawn";
                }
                else
                {
                    SkillRequirement req = bill.recipe.FirstSkillRequirementPawnDoesntSatisfy(p);
                    if (req != null)
                    {
                        no = $"skill missing: needs {req.skill.label} {req.minLevel}";
                    }
                }
                JobFailReason.Clear();
                if (no == null)
                {
                    if (probe == null) { probe = p; }
                }
                else
                {
                    reasons.TryGetValue(no, out int n);
                    reasons[no] = n + 1;
                }
            }
            if (probe == null)
            {
                var kinds = new List<string>(reasons.Keys);
                kinds.Sort(StringComparer.Ordinal);
                key = "no free pawn may do it: " + string.Join(", ", kinds.ToArray());
                return $"none of {free.Count} free pawn(s) may do it: " + string.Join(", ", new List<string>(ToCountText(reasons)).ToArray());
            }
            if (!searchIngredients || FindBillIngredients == null)
            {
                return null; // nothing certain to say without the search
            }

            var chosen = new List<ThingCount>();
            var missingIngs = new List<IngredientCount>();
            object[] args = { bill, probe, bench, chosen, missingIngs };
            bool found = (bool)FindBillIngredients.Invoke(null, args);
            if (found)
            {
                key = "ingredients exist but no job";
                return $"ingredients exist but {probe.LabelShort} still got no job (the bench, a spot at it or an item was reserved, or forbidden)";
            }
            var parts = new List<string>();
            key = "ingredients missing";
            foreach (IngredientCount ing in missingIngs)
            {
                parts.Add(WhyIngredientMissing(bench, bill, probe, ing, out string kind));
                key += $"; {ing.Summary}: {kind}";
            }
            if (parts.Count == 0)
            {
                parts.Add("vanilla found no usable ingredients");
            }
            return string.Join("; ", parts.ToArray()) + $" (checked as {probe.LabelShort}, {free.Count} free pawn(s))";
        }

        // Why vanilla's search rejected this ingredient: the same tests, one at a time.
        private string WhyIngredientMissing(Thing bench, Bill bill, Pawn pawn, IngredientCount ing, out string kind)
        {
            string name = ing.Summary;
            bool unlimited = bill.ingredientSearchRadius >= 998f;
            float radiusSq = bill.ingredientSearchRadius * bill.ingredientSearchRadius;
            int onMap = 0, inRadius = 0, notForbidden = 0, unreserved = 0, reachable = 0;
            foreach (Thing t in map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver))
            {
                if (!t.Spawned || !ing.filter.Allows(t) || !bill.IsFixedOrAllowedIngredient(t))
                {
                    continue;
                }
                onMap++;
                if (!unlimited && (t.Position - bench.Position).LengthHorizontalSquared >= radiusSq) { continue; }
                inRadius++;
                if (t.IsForbidden(pawn)) { continue; }
                notForbidden++;
                if (!pawn.CanReserve(t)) { continue; }
                unreserved++;
                if (!pawn.CanReach(t, PathEndMode.ClosestTouch, Danger.Deadly)) { continue; }
                reachable++;
            }
            string radius = unlimited ? "anywhere" : $"within the bill's search radius ({bill.ingredientSearchRadius:0})";
            kind = onMap == 0 ? "none on the map" : inRadius == 0 ? "outside the radius" : notForbidden == 0 ? "forbidden"
                : unreserved == 0 ? "in use" : reachable == 0 ? "unreachable" : "not enough";
            if (onMap == 0) { return $"no {name} on the map"; }
            if (inRadius == 0) { return $"no {name} {radius} ({onMap} elsewhere on the map)"; }
            if (notForbidden == 0) { return $"{inRadius} {name} {radius} but forbidden or outside {pawn.LabelShort}'s allowed area"; }
            if (unreserved == 0) { return $"{notForbidden} {name} {radius} but in use by other pawns"; }
            if (reachable == 0) { return $"{unreserved} {name} {radius} but {pawn.LabelShort} cannot reach them"; }
            return $"not enough {name} {radius} ({reachable} usable stack(s) found, the count or mix is short)";
        }

        private void DropAlwaysUse(Thing bench, string why)
        {
            alwaysUseBenches.Remove(bench);
            if (bench != null)
            {
                ForgetAlwaysUse(bench);
            }
            Logger.Order($"ALWAYS-USE off: {(bench == null ? "a bench that is gone" : BenchText(bench))} ({why})");
        }

        private void ForgetAlwaysUse(Thing bench)
        {
            alwaysUseBackoffUntil.Remove(bench);
            alwaysUseReason.Remove(bench);
            alwaysUseBillReason.Remove(bench);
            alwaysUsePickTick.Remove(bench);
        }

        private string BenchText(Thing bench)
        {
            string where = map?.Parent == null ? "map " + map?.Index : map.Parent.LabelCap.ToString();
            return $"{bench.LabelShort} at {bench.Position} [{where}]";
        }

        private static IEnumerable<string> ToCountText(Dictionary<string, int> counts)
        {
            foreach (KeyValuePair<string, int> kv in counts)
            {
                yield return $"{kv.Value} {kv.Key}";
            }
        }
    }
}
