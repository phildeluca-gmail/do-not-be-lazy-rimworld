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

        // 207.8-A. A maker taken off another * order to finish the unfinished item their
        // bill is bound to. The old order sits at the front of the pawn's queued orders
        // (the mod's existing queue, which is saved and loaded), so it starts again by
        // itself when the bench order ends. The record is saved too (ExposeBorrows).
        private class Borrow
        {
            public Thing Bench;
            public Bill Bill;
            public SweepOrder Held;   // null when the pawn had no active order, only queued ones
            public string HeldId;
            public bool AfterLoad;    // rebuilt from the save: the held order (if any) is only in the queue
        }
        // 207.8-B. Per bill: no new hand-over attempt before this tick after one found nobody.
        private readonly Dictionary<Bill, int> alwaysUseHandOverBackoff = new Dictionary<Bill, int>();
        // Last "nobody could take" line per bill, so it is written only when it changes.
        private readonly Dictionary<Bill, string> alwaysUseHandOverSaid = new Dictionary<Bill, string>();
        // Borrow records read from the save, turned into alwaysUseBorrowed in FinalizeInit.
        private List<Pawn> loadedBorrowPawns;
        private List<Thing> loadedBorrowBenches;
        private List<Bill> loadedBorrowBills;
        private readonly Dictionary<Pawn, Borrow> alwaysUseBorrowed = new Dictionary<Pawn, Borrow>();
        // Not before this tick may the same pawn be taken off an order for the same bench.
        private readonly Dictionary<Thing, KeyValuePair<Pawn, int>> alwaysUseBorrowNotBefore = new Dictionary<Thing, KeyValuePair<Pawn, int>>();

        // Section 78 (Q214.1-A). Saved. Benches whose * order was released because the bench
        // had no power. When power is back PollPowerRelease picks a pawn with the always-use
        // picker. A flagged bench is not listed: its own check serves it.
        private List<Thing> powerReleasedBenches = new List<Thing>();
        // Parallel to powerReleasedBenches (saved as dnblPowerReleasedFinish): the unfinished item of
        // a "Finish this" order that was released, or null for an ordinary bench order.
        private List<Thing> powerReleasedFinish = new List<Thing>();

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
            powerReleasedBenches.Clear();
            powerReleasedFinish.Clear();
        }

        private void ExposeAlwaysUse()
        {
            ExposePowerRelease();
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

        // ---- Section 78 (Q214.1-A, settled 2026-12-21): a bench without power releases its pawn ----
        // User: "I want the pawn to leave the table, go get something else. When the electricity
        // returns, the table should assign to a pawn as normal for the rules of assigning
        // always-use table jobs." The released pawn is free (its queued orders start). The bench
        // remembers the order, flagged or not, and PollPowerRelease picks with PickWorker.

        // Called from WorkstationHadNoJob when the bench has no power. The try is not counted.
        private void ReleaseForPower(Pawn pawn, SweepOrder order, string cause)
        {
            Thing bench = order.WorkstationTarget;
            bool flagged = IsAlwaysUse(bench);
            // A "Finish this" order comes back as a finish order for the same item, not as a bench order.
            Thing finish = order.FinishUft != null && !order.FinishUft.Destroyed ? order.FinishUft : null;
            bool added = false;
            if (!flagged && !PowerReleaseHas(bench, finish))
            {
                powerReleasedBenches.Add(bench);
                powerReleasedFinish.Add(finish);
                added = true;
            }
            Logger.Order($"POWER-RELEASE: {pawn.LabelShort} released from the {order.WorkGiverDef.defName} {(finish != null ? "finish order" : "order")} at {BenchText(bench)} - {cause}; "
                + (flagged ? "the bench is flagged always use, so its own check assigns a pawn when power returns"
                    : added ? (finish != null ? "the bench remembers the finish order and sends a pawn to finish the item when power returns"
                        : "the bench remembers the order and assigns a pawn by the always-use rules when power returns")
                    : "the bench already remembers the order"));
            consecutiveFailures.Remove(pawn);
            workstationRetryAt.Remove(pawn);
            // Not a failed pick: a flagged bench losing power soon after a pick must not back off (review 2026-12-21).
            alwaysUsePickTick.Remove(bench);
            RemoveSweep(pawn, $"{bench.LabelShort} has no power ({cause}); pawn released, the bench is assigned again when power returns");
        }

        private bool PowerReleaseHas(Thing bench, Thing finish)
        {
            for (int i = 0; i < powerReleasedBenches.Count; i++)
            {
                if (powerReleasedBenches[i] == bench && (i < powerReleasedFinish.Count ? powerReleasedFinish[i] : null) == finish)
                {
                    return true;
                }
            }
            return false;
        }

        // Every poll interval, only while a bench is remembered. Once per drop or assignment the
        // lines are written by the always-use code (assign, waiting) or here (dropped).
        private void PollPowerRelease()
        {
            if (powerReleasedBenches.Count == 0 || Find.TickManager.TicksGame % AlwaysUsePollTicks != 0)
            {
                return;
            }
            while (powerReleasedFinish.Count < powerReleasedBenches.Count)
            {
                powerReleasedFinish.Add(null);
            }
            for (int i = powerReleasedBenches.Count - 1; i >= 0; i--)
            {
                if (i >= powerReleasedBenches.Count)
                {
                    continue;
                }
                Thing bench = powerReleasedBenches[i];
                Thing finish = powerReleasedFinish[i];
                try
                {
                    string drop = PowerReleaseCheck(bench, finish);
                    if (drop != null)
                    {
                        powerReleasedBenches.RemoveAt(i);
                        powerReleasedFinish.RemoveAt(i);
                        if (bench != null && !IsAlwaysUse(bench) && !powerReleasedBenches.Contains(bench))
                        {
                            ForgetAlwaysUse(bench);
                        }
                        Logger.Order($"POWER-RELEASE dropped: {(bench == null ? "a bench that is gone" : BenchText(bench))}{(finish != null ? " (finish order)" : "")} - {drop}");
                    }
                }
                catch (Exception ex)
                {
                    // as the flagged path: wait before the next try, so a throwing check warns once per back-off
                    if (finish != null)
                    {
                        powerFinishBackoff[finish] = Find.TickManager.TicksGame + AlwaysUseBackoffTicks;
                    }
                    else if (bench != null)
                    {
                        alwaysUseBackoffUntil[bench] = Find.TickManager.TicksGame + AlwaysUseBackoffTicks;
                    }
                    Logger.Warning($"POWER-RELEASE check failed: {ex}");
                }
            }
        }

        // Returns the reason the memory is dropped, or null to keep it (still waiting for power,
        // or power is back and nobody was picked yet, in which case PickWorker said why once).
        private string PowerReleaseCheck(Thing bench, Thing finish)
        {
            if (bench == null || bench.Destroyed)
            {
                return "the bench was destroyed";
            }
            if (!bench.Spawned || bench.Map != map)
            {
                return "the bench was minified or is no longer on this map";
            }
            if (!(bench is IBillGiver giver) || giver.BillStack == null)
            {
                return "it is not a bill bench";
            }
            if (IsAlwaysUse(bench))
            {
                return "the bench is flagged always use, which assigns it from now on";
            }
            var uft = finish as UnfinishedThing;
            if (finish != null && (uft == null || uft.Destroyed || !uft.SpawnedOrAnyParentSpawned))
            {
                return "the unfinished item is gone";
            }
            if (uft != null && uft.workLeft <= 0.5f)
            {
                return "the unfinished item was finished";
            }
            if (finish == null && !giver.BillStack.AnyShouldDoNow)
            {
                return "no bill is due now (the bills are done)";
            }
            if (!CanBeWorkedOrRefuelled(bench, giver))
            {
                return null; // still no power (or broken, or no fuel): wait, no repeat line
            }
            int now = Find.TickManager.TicksGame;
            if (uft != null)
            {
                // Another order on the bench does not matter; only an order finishing this same item does.
                if (FinishOrderOn(uft))
                {
                    return "power is back and a pawn already holds a finish order on the item";
                }
                if (powerFinishBackoff.TryGetValue(uft, out int finishUntil) && now < finishUntil)
                {
                    return null; // its own back-off: never starves the bench's ordinary entry
                }
                powerFinishBackoff.Remove(uft);
                // Only pawns the always-use rules clear; manual: true lifts the idle-pawn rule of the
                // automatic mode and writes no line when nobody is found. An empty list would mean everyone.
                WorkGiverDef finishGiver = WorkGiverFor(bench);
                var free = new List<Pawn>();
                foreach (Pawn p in AlwaysUsePool())
                {
                    // Not a pawn eating, tending or otherwise protected: asked again on the next try.
                    Job busy = p.CurJob;
                    if (busy != null && (busy.def == JobDefOf.Ingest || IsProtectedFromNeedInterrupt(busy, p)))
                    {
                        continue;
                    }
                    if (finishGiver != null && AlwaysUseBlock(p, finishGiver) == null)
                    {
                        free.Add(p);
                    }
                }
                if (free.Count > 0 && UnfinishedFinisher.TryOrder(uft, free, true, out string why))
                {
                    return "power is back and a pawn was sent to finish the item (" + why + ")";
                }
                powerFinishBackoff[uft] = now + AlwaysUseBackoffTicks;
                return null;
            }
            var unable = new List<KeyValuePair<Pawn, string>>();
            if (BenchServed(bench, giver, unable))
            {
                return "power is back and another pawn already holds the bench with an order";
            }
            if (alwaysUseBackoffUntil.TryGetValue(bench, out int until) && now < until)
            {
                return null;
            }
            alwaysUseBackoffUntil.Remove(bench);
            PickWorker(bench, giver, "power returned after the bench's order was released");
            // a drafted holder's order ends once another pawn really holds the bench
            Pawn standIn = unable.Count > 0 ? AbleHolder(bench, unable) : null;
            if (standIn != null)
            {
                HandBenchOver(bench, unable, standIn);
            }
            if (BenchServed(bench, giver, new List<KeyValuePair<Pawn, string>>()))
            {
                return "power is back and a pawn was assigned (see the ALWAYS-USE assign line)";
            }
            return null;
        }

        // Own back-off of a remembered finish order (not saved), so a failing finish entry never
        // holds back the bench's ordinary entry.
        private readonly Dictionary<Thing, int> powerFinishBackoff = new Dictionary<Thing, int>();

        private bool FinishOrderOn(UnfinishedThing uft)
        {
            foreach (KeyValuePair<Pawn, SweepOrder> kv in activeSweeps)
            {
                if (kv.Value.FinishUft == uft)
                {
                    return true;
                }
            }
            foreach (KeyValuePair<Pawn, List<SweepOrder>> kv in queuedOrders)
            {
                if (kv.Value.Exists(o => o.FinishUft == uft))
                {
                    return true;
                }
            }
            return false;
        }

        // The work giver that serves this bench, found as AdoptFinishOrder finds it.
        private static WorkGiverDef WorkGiverFor(Thing bench)
        {
            foreach (WorkGiverDef d in DefDatabase<WorkGiverDef>.AllDefsListForReading)
            {
                if (d.fixedBillGiverDefs != null && d.fixedBillGiverDefs.Contains(bench.def) && d.Worker is WorkGiver_Scanner)
                {
                    return d;
                }
            }
            return null;
        }

        // True for a powered work table that cannot work without power and has none now.
        private static bool BenchHasNoPower(Thing bench)
        {
            return bench is Building_WorkTable wt && bench is IBillGiver giver && !bench.Destroyed && bench.Spawned
                && !wt.CanWorkWithoutPower && !giver.CurrentlyUsableForBills()
                && bench.TryGetComp<CompPowerTrader>() is CompPowerTrader power && !power.PowerOn;
        }

        private void ExposePowerRelease()
        {
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                while (powerReleasedFinish.Count < powerReleasedBenches.Count)
                {
                    powerReleasedFinish.Add(null);
                }
                // an item that is gone must not be saved as null, which would read as a whole-bench order
                for (int i = powerReleasedBenches.Count - 1; i >= 0; i--)
                {
                    Thing f = powerReleasedFinish[i];
                    if (powerReleasedBenches[i] == null || powerReleasedBenches[i].Destroyed || (f != null && f.Destroyed))
                    {
                        powerReleasedBenches.RemoveAt(i);
                        powerReleasedFinish.RemoveAt(i);
                    }
                }
                if (powerReleasedBenches.Count == 0)
                {
                    return; // no node, so old and new saves read alike
                }
            }
            Scribe_Collections.Look(ref powerReleasedBenches, "dnblPowerReleasedBenches", LookMode.Reference);
            Scribe_Collections.Look(ref powerReleasedFinish, "dnblPowerReleasedFinish", LookMode.Reference);
            if (powerReleasedBenches == null)
            {
                powerReleasedBenches = new List<Thing>();
            }
            if (powerReleasedFinish == null)
            {
                powerReleasedFinish = new List<Thing>(); // a save made before finish orders were remembered
            }
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                while (powerReleasedFinish.Count < powerReleasedBenches.Count)
                {
                    powerReleasedFinish.Add(null);
                }
                for (int i = powerReleasedBenches.Count - 1; i >= 0; i--)
                {
                    if (powerReleasedBenches[i] == null || powerReleasedBenches[i].Destroyed)
                    {
                        powerReleasedBenches.RemoveAt(i);
                        powerReleasedFinish.RemoveAt(i);
                    }
                }
                if (powerReleasedFinish.Count > powerReleasedBenches.Count)
                {
                    powerReleasedFinish.RemoveRange(powerReleasedBenches.Count, powerReleasedFinish.Count - powerReleasedBenches.Count);
                }
            }
        }

        private void PollAlwaysUse()
        {
            PollPowerRelease();
            if (alwaysUseReleaseLater.Count > 0 && Find.TickManager.TicksGame % 30 == 0)
            {
                try { CheckLaterReleases(); }
                catch (Exception ex) { Logger.Warning($"ALWAYS-USE replacement release failed: {ex}"); }
            }
            if (alwaysUseBorrowed.Count > 0 && Find.TickManager.TicksGame % 30 == 0)
            {
                try { CheckBorrowedWorkers(); }
                catch (Exception ex) { Logger.Warning($"ALWAYS-USE borrowed-worker check failed: {ex}"); }
            }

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

            // 229.5b: a holder who cannot work here now (collected in unable) does not
            // keep the bench, and is ended only once another pawn really holds it.
            var unable = new List<KeyValuePair<Pawn, string>>();
            // Section 82: complete bills hold nobody.
            if (!giver.BillStack.AnyShouldDoNow)
            {
                ReleaseWhenBillsDone(bench);
            }
            if (BenchServed(bench, giver, unable))
            {
                if (unable.Count > 0)
                {
                    Pawn able = AbleHolder(bench, unable);
                    if (able != null)
                    {
                        HandBenchOver(bench, unable, able);
                    }
                }
                alwaysUseUnable.Remove(bench);
                alwaysUseReason.Remove(bench);
                alwaysUseBillReason.Remove(bench);
                return;
            }
            if (unable.Count > 0)
            {
                alwaysUseUnable[bench] = unable[0].Key.LabelShort + " " + unable[0].Value;
            }
            else
            {
                alwaysUseUnable.Remove(bench);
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

            var lifted = LiftWaitingClaims(unable, bench);
            Pawn newWorker = null;
            try
            {
                PickWorker(bench, giver, unable.Count > 0 ? alwaysUseUnable[bench] : trigger);
                newWorker = unable.Count > 0 ? AbleHolder(bench, unable) : null;
            }
            finally
            {
                if (newWorker == null)
                {
                    RestoreClaims(lifted);
                }
            }
            if (newWorker != null)
            {
                foreach (KeyValuePair<Pawn, string> kv in unable)
                {
                    if (queuedOrders.TryGetValue(kv.Key, out List<SweepOrder> q) && q.Exists(o => o.WorkstationTarget == bench))
                    {
                        Logger.Order($"ALWAYS-USE queued order kept: {kv.Key.LabelShort}'s order for {BenchText(bench)} stays in the queue; {newWorker.LabelShort} works the bench now");
                    }
                }
                HandBenchOver(bench, unable, newWorker);
                alwaysUseUnable.Remove(bench);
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
            if (map.reservationManager.TryGetReserver(bench, Faction.OfPlayer, out Pawn holder) && !IsUnableHolder(holder, bench))
            {
                SetAlwaysUseReason(bench, "the bench is held by another pawn", $"held by {holder.LabelShort}");
                return;
            }

            List<Pawn> pool = AlwaysUsePool();

            // 207.8-B: a due bill's unfinished item whose maker cannot work it now goes to the
            // best-ranked free pawn with the skill (a maker who is free is picked by the normal pick).
            if (TryHandOverUnfinished(bench, giver, workGivers, pool, trigger))
            {
                return;
            }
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

            // 207.8-A: nobody got a job through the normal pick, so no other due bill can be
            // given to a free pawn. A bill bound to a busy maker's unfinished item may take them.
            if (TryBorrowBoundMaker(bench, giver, workGivers, pool, trigger))
            {
                return;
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
            LogDueBillReasons(bench, giver, workGivers, pool, true);
            SetAlwaysUseReason(bench, WhyNobodyGotAJob(bench), $"{asked} free pawn(s) asked, none got a job; passed over: {passedAll}");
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
                string block = AlwaysUseBlock(p, workGiver)
                    ?? (IsAlwaysUse(bench) && PlayersQueuedOrder(p, out _) ? "has a player's order waiting" : null);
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
            if (Find.TickManager == null)
            {
                return;
            }

            // 207.8-A: the borrowed worker's bench order ended, whatever the reason.
            if (alwaysUseBorrowed.TryGetValue(pawn, out Borrow borrow) && ReferenceEquals(ending.WorkstationTarget, borrow.Bench))
            {
                alwaysUseBorrowed.Remove(pawn);
                alwaysUseBorrowNotBefore[borrow.Bench] = new KeyValuePair<Pawn, int>(pawn, Find.TickManager.TicksGame + AlwaysUseBackoffTicks);
                bool resumes = borrow.Held != null && queuedOrders.TryGetValue(pawn, out List<SweepOrder> back) && back.Contains(borrow.Held);
                Logger.Order($"ALWAYS-USE given back: {pawn.LabelShort} leaves {BenchText(borrow.Bench)} ({reason}); "
                    + (borrow.AfterLoad ? "the order held before the save, if the pawn has one queued, starts again from the queue"
                    : borrow.Held == null ? "nothing was held" : resumes
                        ? $"the held {borrow.Held.WorkGiverDef.defName} order at {DescribeWhere(borrow.Held)} (was {borrow.HeldId}) starts again as a queued order"
                        : $"the held {borrow.Held.WorkGiverDef.defName} order at {DescribeWhere(borrow.Held)} (was {borrow.HeldId}) is dropped with the pawn's other queued orders"));
                if (reason.Contains("held order resumes"))
                {
                    return;
                }
            }
            if (!IsAlwaysUse(bench))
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
                else if (reason.Contains("no bill can be done"))
                {
                    // section 82: not the pawn's fault; only a release right after a pick makes the bench wait
                    if (quick)
                    {
                        alwaysUseBackoffUntil[bench] = now + AlwaysUseBackoffTicks;
                    }
                    next = quick ? $"the bench is looked at again in {AlwaysUseBackoffTicks} ticks" : "a worker is picked when a bill can be done";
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
        private string AlwaysUseBlock(Pawn pawn, WorkGiverDef workGiver, bool ignoreOrders = false)
        {
            if (!ignoreOrders && (activeSweeps.ContainsKey(pawn) || queuedOrders.ContainsKey(pawn)))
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

        // True when a holder can work the bench now. Holders who cannot are listed with why.
        private bool BenchServed(Thing bench, IBillGiver giver, List<KeyValuePair<Pawn, string>> unable)
        {
            Pawn able = null;
            SweepOrder held = null;
            foreach (KeyValuePair<Pawn, SweepOrder> kv in activeSweeps)
            {
                if (kv.Value.WorkstationTarget != bench || !AlwaysUseWorkerPresent(kv.Key))
                {
                    continue;
                }
                string why = WorkerUnable(kv.Key, kv.Value);
                if (why != null)
                {
                    unable.Add(new KeyValuePair<Pawn, string>(kv.Key, why));
                }
                else if (able == null)
                {
                    able = kv.Key;
                    held = kv.Value;
                }
            }
            if (able != null)
            {
                // The worker's own kind of bill is done and only bills of another
                // work type are due: it would wait out eight retries (about 4200
                // ticks) holding the bench. End it; the next poll picks for the rest.
                if (workstationRetryAt.ContainsKey(able) && !pausedForNeed.ContainsKey(able)
                    && held.FinishUft == null && held.WorkGiverDef.Worker is WorkGiver_DoBill
                    && giver.BillStack.AnyShouldDoNow && !HasDueBillFor(giver, held.WorkGiverDef))
                {
                    alwaysUsePickTick.Remove(bench); // not a failed pick
                    RemoveSweep(able, $"no {held.WorkGiverDef.workType?.defName} bills left at {bench.LabelShort}, the rest need another work type");
                }
                return true;
            }
            // only in a queue: on a flagged bench that pawn is busy with another order, so it serves nothing
            bool flagged = IsAlwaysUse(bench);
            foreach (KeyValuePair<Pawn, List<SweepOrder>> kv in queuedOrders)
            {
                if (kv.Value.Exists(o => o.WorkstationTarget == bench) && AlwaysUseWorkerPresent(kv.Key)
                    && !unable.Exists(u => u.Key == kv.Key))
                {
                    if (!flagged)
                    {
                        // section 78 on an unflagged bench: as before, unless drafted elsewhere
                        if (kv.Key.Drafted && activeSweeps.TryGetValue(kv.Key, out SweepOrder own) && own.WorkstationTarget != bench)
                        {
                            continue;
                        }
                        return true;
                    }
                    unable.Add(new KeyValuePair<Pawn, string>(kv.Key, "is busy with another order"));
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
            Logger.Order($"ALWAYS-USE waiting: {BenchText(bench)}: {reason}" + (detail == null ? "" : $" ({detail})")
                + (alwaysUseUnable.TryGetValue(bench, out string who) ? $"; {who} and keeps the order" : ""));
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
        private string WhyBillGotNoWorker(Thing bench, Bill bill, List<WorkGiverDef> workGivers, List<Pawn> pool, bool searchIngredients, ref string key, Pawn onlyPawn = null)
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
                if (onlyPawn != null)
                {
                    // Reasons for one ordered pawn: no pick policy, no borrow note.
                    return bound == onlyPawn
                        ? $"bound to {onlyPawn.LabelShort}'s own unfinished item, which {onlyPawn.LabelShort} could not take (reservation, forbidden or unreachable)"
                        : $"bound to {(bound == null ? "a missing pawn" : bound.LabelShort + "'s")} unfinished item, and only that maker may finish it";
                }
                string why = bound == null || bound.Dead ? "its worker is gone"
                    : bound.Drafted ? $"{bound.LabelShort} is drafted"
                    : AlwaysUseBlock(bound, wg) is string blocked ? $"{bound.LabelShort} {blocked}"
                    : $"{bound.LabelShort} could not take it (reservation, forbidden or unreachable)";
                string borrowNote = bound == null || bound.Dead ? "" : BorrowBlock(bound, wg, bench) is string nb
                    ? $"; {bound.LabelShort} cannot be taken off for it: {nb}" : $"; {bound.LabelShort} is taken off their order for it";
                return $"bound to {(bound == null ? "a missing pawn" : bound.LabelShort + "'s")} unfinished item, {why}{borrowNote}";
            }

            // Free pawns first; a bill with no free pawn is the bench line's reason.
            var free = new List<Pawn>();
            if (onlyPawn != null)
            {
                free.Add(onlyPawn); // the ordered pawn is asked about whatever the pick policy says
            }
            else
            {
                foreach (Pawn p in pool)
                {
                    if (AlwaysUseBlock(p, wg) == null)
                    {
                        free.Add(p);
                    }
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

        // Why vanilla's search rejected this ingredient: the same tests, one at a time, so
        // the line names the one that removed the last stack.
        private string WhyIngredientMissing(Thing bench, Bill bill, Pawn pawn, IngredientCount ing, out string kind)
        {
            string name = ing.Summary;
            bool unlimited = bill.ingredientSearchRadius >= 998f;
            float radiusSq = bill.ingredientSearchRadius * bill.ingredientSearchRadius;
            int matchesRecipe = 0, passesBillFilter = 0, inRadius = 0, notForbidden = 0, inArea = 0, unreserved = 0, reachable = 0;
            int reachableCount = 0;
            var rejectedDefs = new HashSet<string>();
            foreach (Thing t in map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver))
            {
                if (!t.Spawned || !ing.filter.Allows(t))
                {
                    continue;
                }
                matchesRecipe++;
                if (!bill.IsFixedOrAllowedIngredient(t))
                {
                    // the bill's own ingredient filter: allowed defs, hit points range, quality range
                    if (rejectedDefs.Count < 3) { rejectedDefs.Add(t.def.label); }
                    continue;
                }
                passesBillFilter++;
                if (!unlimited && (t.Position - bench.Position).LengthHorizontalSquared >= radiusSq) { continue; }
                inRadius++;
                if (t.IsForbidden(pawn))
                {
                    continue;
                }
                notForbidden++;
                unreserved++;
                inArea++;
                if (!pawn.CanReserve(t)) { unreserved--; continue; }
                if (!pawn.CanReach(t, PathEndMode.ClosestTouch, Danger.Deadly)) { continue; }
                reachable++;
                reachableCount += t.stackCount;
            }
            // IsForbidden covers both the forbid flag and the pawn's allowed area; say which.
            string radius = unlimited ? "anywhere" : $"within the bill's search radius ({bill.ingredientSearchRadius:0})";
            kind = matchesRecipe == 0 ? "none on the map" : passesBillFilter == 0 ? "rejected by the bill's filter" : inRadius == 0 ? "outside the radius"
                : notForbidden == 0 ? "forbidden or outside the allowed area" : unreserved == 0 ? "in use" : reachable == 0 ? "unreachable" : "not enough";
            if (matchesRecipe == 0) { return $"no {name} on the map"; }
            if (passesBillFilter == 0) { return $"{matchesRecipe} {name} on the map but the bill's own ingredient filter rejects all of them (allowed items, hit points or quality; e.g. {string.Join(", ", new List<string>(rejectedDefs).ToArray())})"; }
            if (inRadius == 0) { return $"no {name} {radius} ({passesBillFilter} passing the bill's filter elsewhere on the map)"; }
            if (notForbidden == 0) { return $"{inRadius} {name} {radius} but all are forbidden or outside {pawn.LabelShort}'s allowed area ({AreaText(pawn)})"; }
            if (unreserved == 0) { return $"{notForbidden} {name} {radius} but all are reserved by other pawns"; }
            if (reachable == 0) { return $"{unreserved} {name} {radius} but {pawn.LabelShort} cannot reach them"; }
            return $"only {reachableCount} usable of {ing.CountFor(bill.recipe):0} {name} {radius} (the rest forbidden, reserved or unreachable, or the mix is short)";
        }

        private static string AreaText(Pawn pawn)
        {
            Area a = pawn.playerSettings?.EffectiveAreaRestrictionInPawnCurrentMap;
            return a == null ? "unrestricted" : "restricted to " + a.Label;
        }

        // ---- 207.8-A: a bill bound to a busy maker's unfinished item ----
        // The one exception to "never a pawn on another * order": only the pawn the bill
        // is bound to (Bill_ProductionWithUft.BoundWorker), only for that bill.

        // Why this maker may not be taken off their order for this bench, or null.
        private string BorrowBlock(Pawn maker, WorkGiverDef wg, Thing bench)
        {
            if (maker == null || maker.Dead || maker.Map != map || !AlwaysUsePool().Contains(maker))
            {
                return "is not a free colonist or slave on this map";
            }
            if (!activeSweeps.ContainsKey(maker) && !queuedOrders.ContainsKey(maker))
            {
                return "is not on a * order";
            }
            if (alwaysUseBorrowed.ContainsKey(maker))
            {
                return "is already taken off an order for another bench";
            }
            string other = AlwaysUseBlock(maker, wg, true);
            if (other != null)
            {
                return other;
            }
            if (alwaysUseBorrowNotBefore.TryGetValue(bench, out KeyValuePair<Pawn, int> nb) && nb.Key == maker && Find.TickManager.TicksGame < nb.Value)
            {
                return "was just taken off an order for this bench";
            }
            if (activeSweeps.TryGetValue(maker, out SweepOrder cur))
            {
                if (cur.WorkstationTarget != null && IsAlwaysUse(cur.WorkstationTarget))
                {
                    return "is serving another flagged bench";
                }
                if (VehicleCompat.IsPersistentTargetWork(cur.WorkGiverDef))
                {
                    return "is on a vehicle order";
                }
            }
            return null;
        }

        private bool TryBorrowBoundMaker(Thing bench, IBillGiver giver, List<WorkGiverDef> workGivers, List<Pawn> pool, string trigger)
        {
            foreach (Bill bill in giver.BillStack.Bills)
            {
                if (!(bill is Bill_ProductionWithUft uftBill) || uftBill.BoundUft == null || !bill.ShouldDoNow())
                {
                    continue;
                }
                Pawn maker = uftBill.BoundWorker;
                WorkGiverDef wg = workGivers.Find(w => bill.recipe.requiredGiverWorkType == null || bill.recipe.requiredGiverWorkType == w.workType);
                if (maker == null || wg == null || BorrowBlock(maker, wg, bench) != null || !pool.Contains(maker))
                {
                    continue;
                }

                var scanner = (WorkGiver_Scanner)wg.Worker;
                int now = Find.TickManager.TicksGame;
                var bills = new List<Bill>(giver.BillStack.Bills);
                List<int> cooldowns = bills.ConvertAll(b => b.nextTickToSearchForIngredients);
                Job probe;
                try
                {
                    if (!maker.CanReach(bench, scanner.PathEndMode, maker.NormalMaxDanger()))
                    {
                        continue;
                    }
                    probe = JobForBillOnly(scanner, maker, bench, bills, bill);
                }
                finally
                {
                    for (int i = 0; i < bills.Count; i++) { bills[i].nextTickToSearchForIngredients = cooldowns[i]; }
                }
                if (probe == null || (probe.bill != null && probe.bill != bill))
                {
                    continue; // the maker cannot take this bill now (reserved, forbidden)
                }

                // Take the maker off: the old order ends (one ORDER ended line, reason says held),
                // goes back first in the queue, then the bench order starts like a click's.
                SweepOrder held = null;
                string heldId = null;
                if (activeSweeps.TryGetValue(maker, out held))
                {
                    heldId = OrderIdFor(maker);
                    EndOrder(maker, $"taken off for the bound item at {BenchText(bench)}, held and resumes after");
                    if (!queuedOrders.TryGetValue(maker, out List<SweepOrder> q))
                    {
                        q = new List<SweepOrder>();
                        queuedOrders[maker] = q;
                    }
                    q.Insert(0, held);
                }
                Logger.Order($"ALWAYS-USE take-off: {maker.LabelShort} "
                    + (held == null ? "(only queued orders, none active) " : $"off {heldId} ({held.WorkGiverDef.defName} {DescribeWhere(held)}) ")
                    + $"for the unfinished item bound to {maker.LabelShort} in bill {bill.Label} at {BenchText(bench)}, because {trigger} and no other due bill could be given to a free pawn; the old order is held at the front of the queue");

                string keysBefore = LastClickKeys;
                LastClickKeys = "always-use flag, bound maker, no click";
                try
                {
                    OnlyThisBill(bills, bill); // the maker was taken off for this item, not for another bill
                    BeginWorkstationSweep(new List<Pawn> { maker }, bench, wg, scanner, true);
                }
                finally
                {
                    LastClickKeys = keysBefore;
                    for (int i = 0; i < bills.Count; i++) { bills[i].nextTickToSearchForIngredients = cooldowns[i]; }
                }
                if (activeSweeps.TryGetValue(maker, out SweepOrder got) && got.WorkstationTarget == bench)
                {
                    bill.nextTickToSearchForIngredients = 0;
                    got.BillLoadId = bill.GetUniqueLoadID(); // also when the first job only clears or refuels the bench
                    alwaysUseBorrowed[maker] = new Borrow { Bench = bench, Bill = bill, Held = held, HeldId = heldId };
                    alwaysUseReason.Remove(bench);
                    return true;
                }
                // The bench order did not start: put the old one back at once.
                alwaysUseBorrowNotBefore[bench] = new KeyValuePair<Pawn, int>(maker, now + AlwaysUseBackoffTicks);
                if (held != null)
                {
                    StartNextQueued(maker);
                }
                Logger.Order($"ALWAYS-USE given back: {maker.LabelShort} could not start the bench order at {BenchText(bench)}; the held order starts again");
                return false;
            }
            return false;
        }

        // The bench order of a borrowed worker ends when the bound item is done; the pawn
        // does not stay on for other bills while an order is held.
        private void CheckBorrowedWorkers()
        {
            foreach (KeyValuePair<Pawn, Borrow> kv in new List<KeyValuePair<Pawn, Borrow>>(alwaysUseBorrowed))
            {
                Pawn pawn = kv.Key;
                Borrow b = kv.Value;
                if (!activeSweeps.TryGetValue(pawn, out SweepOrder order) || order.WorkstationTarget != b.Bench)
                {
                    alwaysUseBorrowed.Remove(pawn);
                    continue;
                }
                bool inStack = b.Bench is IBillGiver g && g.BillStack != null && g.BillStack.Bills.Contains(b.Bill);
                bool stillBound = inStack && b.Bill is Bill_ProductionWithUft u && u.BoundUft != null && u.BoundWorker == pawn;
                if (!stillBound)
                {
                    // Starting the held order replaces the pawn's job. Wait while it hauls the
                    // product to storage (FinishRecipeAndStartStoringProduct starts a HaulToCell;
                    // it would be dropped on the way) and while a need pause is served.
                    if (pausedForNeed.ContainsKey(pawn)
                        || (pawn.CurJobDef == JobDefOf.HaulToCell && pawn.carryTracker?.CarriedThing != null))
                    {
                        continue;
                    }
                    RemoveSweep(pawn, inStack ? "the bound item is finished, the held order resumes" : "the bound bill is gone, the held order resumes");
                }
            }
        }


        // ---- 207.8-B: an unfinished item whose maker cannot work it now ----
        // User, 2026-12-19: "The always use puts whoever is available on the bill when the
        // other person is no longer available to complete the bill ... the bench has someone
        // assigned, they finish it if they have the skill or move to the next."
        // Vanilla ties an item to its maker twice: UnfinishedThing.Creator (and the text copy
        // creatorName; the setter writes both), and Bill_ProductionWithUft.BoundUft, whose
        // BoundWorker is read from the item's Creator. WorkGiver_DoBill gives the finishing
        // job only to the Creator (ClosestUnfinishedThingForBill and FinishUftJob both test
        // Creator == pawn). So the one field moved is Creator; the item, its ingredients
        // list and workLeft stay on the item, and the bill's BoundUft link stays as it is
        // (the DoBill driver sets BoundBill itself when the job starts).

        // Vanilla skips a bill while TicksGame <= its ingredient search cooldown. So the
        // other bills are put on it, and this one taken off it: a failed search for a new
        // item says nothing about finishing a started one. Callers put the cooldowns back.
        private static void OnlyThisBill(List<Bill> bills, Bill only)
        {
            int now = Find.TickManager.TicksGame;
            foreach (Bill b in bills)
            {
                b.nextTickToSearchForIngredients = b == only ? 0 : now;
            }
        }

        // What the bench offers for this bill alone. A job without a bill clears the
        // bench (WorkGiverUtility.HaulStuffOffBillGiverJob) or refuels it first.
        private static Job JobForBillOnly(WorkGiver_Scanner scanner, Pawn pawn, Thing bench, List<Bill> bills, Bill bill)
        {
            OnlyThisBill(bills, bill);
            return scanner.JobOnThing(pawn, bench, true);
        }

        // A finish order (section 55) on this item, running, paused or queued. A drafted
        // pawn's does not count: the bench is given to another pawn then (207.6-B),
        // and so for any unable holder of this flagged bench (229.5b).
        private bool HeldByFinishOrder(UnfinishedThing uft, Thing bench)
        {
            foreach (KeyValuePair<Pawn, SweepOrder> kv in activeSweeps)
            {
                if (kv.Value.FinishUft == uft && !kv.Key.Drafted && !IsUnableHolder(kv.Key, bench))
                {
                    return true;
                }
            }
            foreach (KeyValuePair<Pawn, List<SweepOrder>> kv in queuedOrders)
            {
                if (kv.Value.Exists(o => o.FinishUft == uft))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool JobTouchesItem(Job job, UnfinishedThing uft, Bill bill)
        {
            if (job == null)
            {
                return false;
            }
            if (job.bill == bill && bill != null)
            {
                return true;
            }
            if (job.targetA.Thing == uft || job.targetB.Thing == uft || job.targetC.Thing == uft)
            {
                return true;
            }
            return job.targetQueueB != null && job.targetQueueB.Exists(t => t.Thing == uft);
        }

        // Why the maker is not available for this work now, or null when the normal pick may use them.
        private string MakerAway(Pawn maker, WorkGiverDef wg, List<Pawn> pool, Bill bill)
        {
            if (maker == null)
            {
                return "has no maker";
            }
            if (maker.Dead || !maker.Spawned || maker.Map != map)
            {
                return "is dead or not on this map";
            }
            if (!pool.Contains(maker))
            {
                return "is not a free colonist or slave on this map";
            }
            return AlwaysUseBlock(maker, wg) ?? (bill.PawnAllowedToStartAnew(maker) ? null : "is no longer allowed on the bill");
        }

        // Why the old maker still holds the item (working on it, queued, reserved), or null.
        private string MakerHolds(Pawn maker, UnfinishedThing uft, Bill bill, Thing bench)
        {
            if (JobTouchesItem(maker.CurJob, uft, bill))
            {
                return "is working on it now";
            }
            JobQueue queue = maker.jobs?.jobQueue;
            if (queue != null)
            {
                for (int i = 0; i < queue.Count; i++)
                {
                    // an unable holder's own waiting order jobs go when the order does
                    if (IsOwnOrderStep(maker, queue[i].job) && IsUnableHolder(maker, bench))
                    {
                        continue;
                    }
                    if (JobTouchesItem(queue[i].job, uft, bill))
                    {
                        return "has it queued as a job";
                    }
                }
            }
            if (queuedOrders.TryGetValue(maker, out List<SweepOrder> q) && q.Exists(o => o.WorkstationTarget == bench && (o.FinishUft == uft || !IsAlwaysUse(bench))))
            {
                return "has it queued as a * order";
            }
            List<ReservationManager.Reservation> reservations = map.reservationManager.ReservationsReadOnly;
            for (int i = 0; i < reservations.Count; i++)
            {
                if (reservations[i].Claimant == maker && reservations[i].Target.Thing == uft)
                {
                    return "has it reserved";
                }
            }
            return null;
        }

        // Items a due bill can finish: the bound one (vanilla lets nobody else take a bound
        // item) or, when the bill has none, the spawned items of its recipe that no bill holds.
        private List<UnfinishedThing> UnfinishedItemsFor(Bill_ProductionWithUft bill)
        {
            var items = new List<UnfinishedThing>();
            Pawn ignore = bill.BoundWorker; // reading it lets vanilla drop a link whose maker is gone
            if (bill.BoundUft != null)
            {
                if (bill.BoundUft.Spawned)
                {
                    items.Add(bill.BoundUft);
                }
                return items;
            }
            ThingDef def = bill.recipe?.unfinishedThingDef;
            if (def == null)
            {
                return items;
            }
            foreach (Thing t in map.listerThings.ThingsOfDef(def))
            {
                if (t is UnfinishedThing u && u.Spawned && u.Recipe == bill.recipe && u.Creator != null && u.BoundBill == null
                    && u.ingredients.TrueForAll(x => bill.IsFixedOrAllowedIngredient(x.def)))
                {
                    items.Add(u);
                }
            }
            return items;
        }

        private bool TryHandOverUnfinished(Thing bench, IBillGiver giver, List<WorkGiverDef> workGivers, List<Pawn> pool, string trigger)
        {
            int now = Find.TickManager.TicksGame;
            foreach (Bill bill in new List<Bill>(giver.BillStack.Bills))
            {
                if (!(bill is Bill_ProductionWithUft uftBill) || !bill.ShouldDoNow())
                {
                    continue;
                }
                if (alwaysUseHandOverBackoff.TryGetValue(bill, out int until) && now < until)
                {
                    continue;
                }
                WorkGiverDef wg = workGivers.Find(w => bill.recipe.requiredGiverWorkType == null || bill.recipe.requiredGiverWorkType == w.workType);
                if (wg == null)
                {
                    continue;
                }
                foreach (UnfinishedThing uft in UnfinishedItemsFor(uftBill))
                {
                    Pawn maker = uft.Creator;
                    string away = MakerAway(maker, wg, pool, bill);
                    if (maker == null || away == null || MakerHolds(maker, uft, bill, bench) != null || HeldByFinishOrder(uft, bench))
                    {
                        continue; // the maker is free (the normal pick gives them their own item) or still holds it
                    }
                    if (TryHandOver(bench, giver, uftBill, uft, wg, pool, maker, away, trigger, out bool asked))
                    {
                        alwaysUseHandOverBackoff.Remove(bill);
                        alwaysUseHandOverSaid.Remove(bill);
                        return true;
                    }
                    if (asked) // nobody free is not a refusal: look again at the next poll
                    {
                        alwaysUseHandOverBackoff[bill] = now + AlwaysUseBackoffTicks;
                    }
                }
            }
            return false;
        }

        private bool TryHandOver(Thing bench, IBillGiver giver, Bill_ProductionWithUft bill, UnfinishedThing uft, WorkGiverDef wg, List<Pawn> pool, Pawn maker, string away, string trigger, out bool asked)
        {
            var scanner = (WorkGiver_Scanner)wg.Worker;
            var candidates = new List<Pawn>();
            foreach (Pawn p in pool)
            {
                if (p != maker && AlwaysUseBlock(p, wg) == null && !(IsAlwaysUse(bench) && PlayersQueuedOrder(p, out _)))
                {
                    candidates.Add(p);
                }
            }
            asked = candidates.Count > 0;
            if (!asked)
            {
                return false;
            }
            List<Pawn> ranked = RankForWorkstation(candidates, wg);
            UnfinishedThing prevBound = bill.BoundUft;
            var bills = new List<Bill>(giver.BillStack.Bills);
            List<int> cooldowns = bills.ConvertAll(b => b.nextTickToSearchForIngredients);
            var lacking = new List<string>();

            foreach (Pawn pawn in ranked)
            {
                try
                {
                    // The bill's own conditions for a new pawn: skill, restriction to a named worker, slaves or mechs only.
                    SkillRequirement lack = bill.recipe.FirstSkillRequirementPawnDoesntSatisfy(pawn);
                    if (lack != null)
                    {
                        lacking.Add($"{pawn.LabelShort} (skill {lack.skill.defName} {lack.minLevel})");
                        continue;
                    }
                    if (!bill.PawnAllowedToStartAnew(pawn))
                    {
                        lacking.Add($"{pawn.LabelShort} (the bill does not allow them)");
                        continue;
                    }
                    if (uft.IsForbidden(pawn) || !pawn.CanReserve(uft) || !pawn.CanReach(uft, PathEndMode.Touch, pawn.NormalMaxDanger())
                        || !pawn.CanReach(bench, scanner.PathEndMode, pawn.NormalMaxDanger()))
                    {
                        lacking.Add($"{pawn.LabelShort} (cannot reach or reserve the item or bench)");
                        continue;
                    }

                    // Probe: the item is shown as the pawn's own only for this call and put back
                    // before it ends, so a probe leaves nothing changed (the bill's link and the
                    // ingredient search cooldowns are put back too).
                    Job probe = null;
                    uft.Creator = pawn;
                    try
                    {
                        probe = JobForBillOnly(scanner, pawn, bench, bills, bill);
                    }
                    finally
                    {
                        uft.Creator = maker;
                        if (bill.BoundUft != prevBound)
                        {
                            bill.SetBoundUft(prevBound);
                        }
                        for (int i = 0; i < bills.Count; i++) { bills[i].nextTickToSearchForIngredients = cooldowns[i]; }
                    }
                    if (probe == null || (probe.bill != null
                        && (probe.bill != bill || probe.targetQueueB == null || !probe.targetQueueB.Exists(t => t.Thing == uft))))
                    {
                        lacking.Add($"{pawn.LabelShort} (the bench would not give them this item)");
                        continue;
                    }

                    // The real hand-over, immediately before the pawn's bench order is made. If that
                    // order does not start, the item goes back to its maker.
                    float workLeft = uft.workLeft;
                    int cooldown = bill.nextTickToSearchForIngredients;
                    uft.Creator = pawn;
                    bill.nextTickToSearchForIngredients = 0;
                    string keysBefore = LastClickKeys;
                    LastClickKeys = "always-use flag, item hand-over, no click";
                    try
                    {
                        BeginWorkstationSweep(new List<Pawn> { pawn }, bench, wg, scanner, true);
                    }
                    finally
                    {
                        LastClickKeys = keysBefore;
                    }
                    if (activeSweeps.TryGetValue(pawn, out SweepOrder got) && got.WorkstationTarget == bench)
                    {
                        alwaysUsePickTick[bench] = Find.TickManager.TicksGame;
                        alwaysUseReason.Remove(bench);
                        Logger.Order($"ALWAYS-USE hand-over: {uft.LabelNoCount} ({uft.ThingID}, {workLeft:F0} work left, {uft.ingredients.Count} ingredient stack(s) kept) of bill {bill.Label} at {BenchText(bench)} "
                            + $"from {maker.LabelShort} to {pawn.LabelShort}; {maker.LabelShort} {away}; because {trigger}; changed: the item's creator only; skipped before them: {(lacking.Count == 0 ? "none" : string.Join(", ", lacking.ToArray()))}");
                        return true;
                    }
                    uft.Creator = maker;
                    bill.nextTickToSearchForIngredients = cooldown;
                    if (bill.BoundUft != prevBound)
                    {
                        bill.SetBoundUft(prevBound);
                    }
                    lacking.Add($"{pawn.LabelShort} (the bench order did not start)");
                }
                catch (Exception ex)
                {
                    // An order that did start keeps its item.
                    if (!activeSweeps.TryGetValue(pawn, out SweepOrder started) || started.WorkstationTarget != bench)
                    {
                        uft.Creator = maker;
                    }
                    GroupOrderPawnExceptionCaught(pawn, wg.defName, ex);
                }
            }
            string said = uft.ThingID + away + string.Join(", ", lacking.ToArray());
            if (alwaysUseHandOverSaid.TryGetValue(bill, out string before) && before == said)
            {
                return false;
            }
            alwaysUseHandOverSaid[bill] = said;
            Logger.Message($"ALWAYS-USE hand-over: nobody could take {uft.LabelNoCount} ({uft.ThingID}) of bill {bill.Label} at {BenchText(bench)} from {maker.LabelShort} ({maker.LabelShort} {away}); {(lacking.Count == 0 ? "no free pawn" : string.Join(", ", lacking.ToArray()))}");
            return false;
        }

        // Borrow records survive a save (pawn, bench and bill), so after a load the bench
        // order still ends with the item and the held order comes back.
        private void ExposeBorrows()
        {
            List<Pawn> pawns = null;
            List<Thing> benches = null;
            List<Bill> bills = null;
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                pawns = new List<Pawn>();
                benches = new List<Thing>();
                bills = new List<Bill>();
                foreach (KeyValuePair<Pawn, Borrow> kv in alwaysUseBorrowed)
                {
                    if (kv.Key != null && !kv.Key.Destroyed && kv.Value.Bench != null && !kv.Value.Bench.Destroyed && kv.Value.Bill != null && !kv.Value.Bill.DeletedOrDereferenced)
                    {
                        pawns.Add(kv.Key);
                        benches.Add(kv.Value.Bench);
                        bills.Add(kv.Value.Bill);
                    }
                }
                if (pawns.Count == 0)
                {
                    return;
                }
            }
            Scribe_Collections.Look(ref pawns, "dnblBorrowPawns", LookMode.Reference);
            Scribe_Collections.Look(ref benches, "dnblBorrowBenches", LookMode.Reference);
            Scribe_Collections.Look(ref bills, "dnblBorrowBills", LookMode.Reference);
            // Scribe hands a Reference list back in ResolvingCrossRefs only; by PostLoadInit
            // these locals are null again.
            if (Scribe.mode == LoadSaveMode.ResolvingCrossRefs && pawns != null && benches != null && bills != null)
            {
                loadedBorrowPawns = pawns;
                loadedBorrowBenches = benches;
                loadedBorrowBills = bills;
            }
        }

        // Called from FinalizeInit once the orders are back.
        private void RestoreBorrows()
        {
            if (loadedBorrowPawns == null)
            {
                return;
            }
            int n = Math.Min(loadedBorrowPawns.Count, Math.Min(loadedBorrowBenches.Count, loadedBorrowBills.Count));
            for (int i = 0; i < n; i++)
            {
                Pawn pawn = loadedBorrowPawns[i];
                Thing bench = loadedBorrowBenches[i];
                Bill bill = loadedBorrowBills[i];
                if (pawn == null || bench == null || bill == null || !activeSweeps.TryGetValue(pawn, out SweepOrder o) || o.WorkstationTarget != bench)
                {
                    continue;
                }
                alwaysUseBorrowed[pawn] = new Borrow { Bench = bench, Bill = bill, Held = null, HeldId = null, AfterLoad = true };
                Logger.Order($"ALWAYS-USE borrow restored after load: {pawn.LabelShort} at {BenchText(bench)} for bill {bill.Label}; the bench order ends when the bound item is done");
            }
            loadedBorrowPawns = null;
            loadedBorrowBenches = null;
            loadedBorrowBills = null;
        }


        // ---- Why a bench order got no job (2026-12-20) ----
        // User: the order ended "fabrication bench gave no job 8 times running" and the log did
        // not say why. Logging only: called from WorkstationHadNoJob on the first failed try of a
        // run and when the limit ends the order. Reads state only. It calls vanilla
        // WorkGiver_DoBill.TryFindBestBillIngredients (static; verified to write no bill field and
        // reserve nothing: the ingredient search cooldown is set in StartOrResumeBillJob, not
        // there) and clears JobFailReason, which only float menus read. Bill.BoundWorker, read
        // as vanilla reads it every frame, may drop a stale link to an unfinished item.

        // Names of game conditions on the map and the world (a solar flare is a map condition).
        private List<GameCondition> ActiveConditionsHere(out bool electricityOff)
        {
            var found = new List<GameCondition>();
            electricityOff = map.gameConditionManager.ElectricityDisabled(map);
            for (GameConditionManager m = map.gameConditionManager; m != null; m = m.Parent)
            {
                foreach (GameCondition c in m.ActiveConditions)
                {
                    if (!found.Contains(c))
                    {
                        found.Add(c);
                    }
                }
            }
            return found;
        }

        // The bench's own state. mainReason is the short text for an ending ("no power, solar flare"), null when usable.
        private string BenchStateText(Thing bench, IBillGiver giver, Pawn pawn, out string mainReason)
        {
            var problems = new List<string>();
            var notes = new List<string>();
            List<GameCondition> conditions = ActiveConditionsHere(out bool electricityOff);

            if (bench.Destroyed || !bench.Spawned)
            {
                problems.Add("destroyed or not on the map");
            }
            else
            {
                if (bench.IsBurning())
                {
                    problems.Add("on fire");
                }
                if (bench.IsForbidden(pawn))
                {
                    problems.Add("forbidden");
                }
                if (!giver.CurrentlyUsableForBills())
                {
                    int before = problems.Count;
                    bool needsPower = !(bench is Building_WorkTable wt) || !wt.CanWorkWithoutPower;
                    CompPowerTrader power = bench.TryGetComp<CompPowerTrader>();
                    if (needsPower && power != null && !power.PowerOn)
                    {
                        problems.Add("no power");
                        if (electricityOff)
                        {
                            foreach (GameCondition c in conditions)
                            {
                                if (c.ElectricityDisabled)
                                {
                                    problems.Add(c.Label);
                                }
                            }
                        }
                    }
                    CompFlickable flick = bench.TryGetComp<CompFlickable>();
                    if (flick != null && !flick.SwitchIsOn)
                    {
                        problems.Add("switched off");
                    }
                    CompBreakdownable breakdown = bench.TryGetComp<CompBreakdownable>();
                    if (breakdown != null && breakdown.BrokenDown)
                    {
                        problems.Add("broken down");
                    }
                    CompRefuelable fuel = bench.TryGetComp<CompRefuelable>();
                    if (fuel != null && !fuel.HasFuel)
                    {
                        problems.Add("out of fuel");
                    }
                    if (problems.Count == before)
                    {
                        problems.Add("unusable for bills (vanilla says no; the cause was not identified)");
                    }
                }
                try
                {
                    if (!pawn.CanReach(bench, PathEndMode.InteractionCell, Danger.Deadly))
                    {
                        problems.Add($"not reachable for {pawn.LabelShort}");
                    }
                }
                catch (Exception)
                {
                    notes.Add("reachability could not be checked");
                }
                var holders = new List<string>();
                List<ReservationManager.Reservation> reservations = map.reservationManager.ReservationsReadOnly;
                for (int i = 0; i < reservations.Count; i++)
                {
                    if (reservations[i].Target.Thing == bench && reservations[i].Claimant != pawn && !holders.Contains(reservations[i].Claimant.LabelShort))
                    {
                        holders.Add(reservations[i].Claimant.LabelShort);
                    }
                }
                if (holders.Count > 0)
                {
                    notes.Add("reserved by " + string.Join(", ", holders.ToArray()) + " (a * order's job reserves it past them, so this alone does not refuse)");
                }
            }

            mainReason = problems.Count == 0 ? null : string.Join(", ", problems.ToArray());
            var names = new List<string>();
            foreach (GameCondition c in conditions)
            {
                names.Add(c.LabelCap);
            }
            return (problems.Count == 0 ? "usable now" : "NOT usable or not takeable: " + mainReason)
                + (notes.Count == 0 ? "" : "; " + string.Join("; ", notes.ToArray()))
                + "; game conditions on this map: " + (names.Count == 0 ? "none" : string.Join(", ", names.ToArray()));
        }

        // Why a bill that is not due gives no job, from vanilla's own flags.
        private static string NotDueText(Bill bill)
        {
            if (bill.suspended)
            {
                return "suspended";
            }
            if (bill is Bill_Production p)
            {
                if (p.paused)
                {
                    return "paused (do-until limit reached or its stockpile condition)";
                }
                if (p.repeatMode == BillRepeatModeDefOf.RepeatCount)
                {
                    return p.repeatCount <= 0 ? "count reached (0 left to make)" : "not due now";
                }
                if (p.repeatMode == BillRepeatModeDefOf.TargetCount)
                {
                    return "target count already met";
                }
            }
            return "not due now (vanilla ShouldDoNow is false)";
        }

        // One bench line, then one line per bill, for the pawn holding the order. Returns the
        // bench's main reason for the ending text (null when the bench is fine).
        private string LogBenchGaveNoJob(Pawn pawn, SweepOrder order, string moment)
        {
            string mainReason = null;
            try
            {
                Thing bench = order.WorkstationTarget;
                string id = OrderIdFor(pawn);
                if (bench == null || !(bench is IBillGiver giver) || giver.BillStack == null)
                {
                    return null;
                }
                string benchText = $"{bench.LabelShort} at {bench.Position} [{(map?.Parent == null ? "map " + map?.Index : map.Parent.LabelCap.ToString())}]";
                if (FinishPending(order))
                {
                    // Section 80: a finish order is refused by FinishUftJobFor's own tests, not by the bill's pick rules.
                    string finishWhy = FinishRefusalText(pawn, order, out Pawn finishHolder)
                        ?? "no test in FinishUftJobFor refused it now (the bench's own job giver returned nothing)";
                    Logger.Order($"ORDER {id} no-job finish ({moment}): {pawn.LabelShort}, {benchText}: {finishWhy}");
                    return finishWhy;
                }
                string state;
                try { state = BenchStateText(bench, giver, pawn, out mainReason); }
                catch (Exception ex) { state = "state could not be worked out (" + ex.GetType().Name + ")"; }
                Logger.Order($"ORDER {id} no-job bench ({moment}): {pawn.LabelShort}, {benchText}: {state}");

                var workGivers = new List<WorkGiverDef> { order.WorkGiverDef };
                foreach (Bill bill in giver.BillStack.Bills)
                {
                    string reason;
                    string key = null;
                    try
                    {
                        if (bill.recipe.requiredGiverWorkType != null && bill.recipe.requiredGiverWorkType != order.WorkGiverDef.workType)
                        {
                            reason = $"belongs to work type {bill.recipe.requiredGiverWorkType.defName}, not this order's {order.WorkGiverDef.workType?.defName}";
                        }
                        else if (!bill.ShouldDoNow())
                        {
                            reason = NotDueText(bill);
                        }
                        else
                        {
                            reason = WhyBillGotNoWorker(bench, bill, workGivers, new List<Pawn> { pawn }, mainReason == null, ref key, pawn)
                                ?? (mainReason == null ? "reason could not be determined"
                                    : "due; the bench itself is the reason (ingredients not checked)");
                        }
                    }
                    catch (Exception ex)
                    {
                        reason = "reason could not be determined (" + ex.GetType().Name + ")";
                    }
                    Logger.Order($"ORDER {id} no-job bill ({moment}): {pawn.LabelShort}, {benchText}, bill {bill.Label}: {reason}");
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"no-job reasons failed for {pawn?.LabelShort}: {ex}");
            }
            return mainReason;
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
            alwaysUseUnable.Remove(bench);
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
