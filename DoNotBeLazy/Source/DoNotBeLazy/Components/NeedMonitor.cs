using System;
using System.Collections.Generic;
using RimWorld;
using Verse;
using Verse.AI;
using Verse.AI.Group;
using DoNotBeLazy.Core;

namespace DoNotBeLazy.Components
{
    // GameComponent: every 60 ticks, checks pawns currently in an active
    // sweep for critical needs. Hunger, recreation, mood and sleep each have their own
    // threshold (hungerThreshold, recreationThreshold, moodThreshold,
    // restThreshold; hunger and recreation were one slider until 2026-10-22,
    // section 28), because 5% of either is not "getting low" - it is a
    // mental break and a collapse respectively. Sleep was split out
    // 2026-09-06 after a pawn ran fourteen LoadVehicle jobs under 10% rest.
    //
    // A swept pawn is on a FORCED job, and a forced job does not let the
    // vanilla think tree send them to bed. This class is the only thing that
    // will, which is why its thresholds have to be generous rather than
    // last-ditch.
    // If any is critical, the pawn's forced job is ended so vanilla AI takes
    // over - EndCurrentJob defaults to startNewJob:true, so the pawn's
    // normal think tree picks a new job immediately, which for hunger/rest/
    // joy already means "go address it" without us issuing anything
    // explicit. Mood doesn't have a single fix-it job in vanilla; letting
    // the think tree take over is the only lever there too.
    //
    // The sweep itself is paused, not cancelled (SweepManager.PauseForNeed,
    // not RemoveSweep) - per explicit user request, once the pawn's own
    // need-driven job finishes on its own they resume the last-ordered
    // work. This reverses the original design (see architecture doc
    // section 2 history), which cancelled outright to avoid interrupt
    // loops.
    //
    // "resumption only happens on a real job-end event, not a repeated need
    // check, so the interrupt loop can't come back" - that was the old
    // comment here and it was wrong. EndCurrentJob starts a replacement job
    // immediately, so the very next job end is usually that replacement,
    // not the pawn eating. SweepManager resumed on it, we re-paused 60
    // ticks later, and the pawn never got a meal. Worse, once the pause
    // flag was spent the next genuine interrupt read as "something took
    // this pawn" and killed the sweep outright - the reported "they take a
    // break and never come back". Now the job end is only a trigger to
    // re-check: SweepManager asks NeedsSatisfied below and stays paused
    // until it's actually true.
    //
    // RimWorld auto-instantiates every non-abstract GameComponent subclass
    // with a (Game) constructor when a game is created/loaded, so this
    // needs no manual registration.
    public class NeedMonitor : GameComponent
    {
        private const int CheckIntervalTicks = 60;

        // LOCKED (dnbl H1) changed by the user's explicit order, 2026-10-25
        // ("each need should be seperate. come out of one go to next. Not one
        // continual thing", then "Fix it."; dnbl-architecture.md section 33).
        // The 5 point margin above every threshold is gone for food, rest and
        // recreation: a pause ends when no need is at or below its own
        // threshold, and a rest or recreation job already under way is allowed
        // to finish (NeedsSatisfied) so the lack of a margin cannot thrash.
        // Mood is not served by anything here, so it keeps the margin.
        // UNLOCKED 2026-11-25 by order (Q91.3), re-test H1/H1.1/H1.2: sections 57
        // and 60. The mood line is now each pawn's own major break line plus
        // the mood buffer (EffectiveMoodThreshold), and mood holds a pause
        // whether or not recreation can help it. The margin itself is unchanged.
        // 5 percentage points of CurLevelPercentage.
        public const float ResumeMargin = 0.05f;

        public NeedMonitor(Game game)
        {
            // Section 28 review 2026-10-22: the safety net keeps static state
            // (pass tick, quiet timers, Pawn keys). A new or loaded game
            // constructs this component, so start it clean.
            SafetyNet.Reset();
            moodFutileLogged.Clear();
            cravingBlockedUntil.Clear();
            lowNeedLogged.Clear();
            gatheringRetryAt.Clear();
        }

        // Throttle for GameComponentTickExceptionThrottled below - one line
        // per pawn per window rather than one per tick, same shape as
        // SweepManager's GiveJobFailedLogExpiry/missingSweepStateLogExpiry.
        // Added 2026-09-27 per user order: "Don't end all pawn's activities
        // because one pawn stopped."
        private const int GameComponentTickExceptionQuietTicks = 250;
        private static readonly Dictionary<Pawn, int> gameComponentTickExceptionLogExpiry = new Dictionary<Pawn, int>();

        private static void GameComponentTickExceptionThrottled(Pawn pawn, Exception ex)
        {
            int now = Find.TickManager.TicksGame;
            if (gameComponentTickExceptionLogExpiry.TryGetValue(pawn, out int expiry) && now < expiry)
            {
                return;
            }

            gameComponentTickExceptionLogExpiry[pawn] = now + GameComponentTickExceptionQuietTicks;
            Logger.Warning($"{Logger.Who(pawn)}: exception during this pawn's need check - skipping {pawn.LabelShort} this tick and continuing with the rest of the pass: {ex}");
        }

        public override void GameComponentTick()
        {
            if (Find.TickManager.TicksGame % CheckIntervalTicks != 0)
            {
                return;
            }

            // ends the ORDER lines of any Drop everything whose queue has
            // run out, 2026-10-02
            DoNotBeLazy.Patches.LoopGizmoPatch.PollDropOrders();

            float hungerThreshold = DoNotBeLazyMod.Settings.safetyHungerThreshold;
            float recreationThreshold = DoNotBeLazyMod.Settings.safetyRecreationThreshold;
            float moodThreshold = 0f; // 2026-11-25: margin above each pawn's mood line (CriticalNeedLabel); 0 to pause
            float restThreshold = DoNotBeLazyMod.Settings.safetySleepThreshold;

            // Section 28: colonists not on a * order, at most once per
            // SafetyNet.PassIntervalTicks.
            SafetyNet.Run();

            var sweptIds = new HashSet<string>();
            foreach (Map map in Find.Maps)
            {
                SweepManager sweepManager = map.GetComponent<SweepManager>();
                if (sweepManager == null)
                {
                    continue;
                }

                foreach (Pawn pawn in sweepManager.GetSweptPawns())
                {
                    sweptIds.Add(pawn.ThingID);
                    // Wrapped per-pawn 2026-09-27 per user order: "Don't end
                    // all pawn's activities because one pawn stopped." An
                    // exception checking one pawn's needs used to abort the
                    // rest of this tick's pass for every other swept pawn on
                    // every map - see GameComponentTickExceptionThrottled
                    // above.
                    try
                    {
                        // Section 34 decision: one line per episode when mood
                        // is low but recreation cannot help.
                        NoteMoodFutileForOrder(pawn);

                        // already pending on a need from an earlier tick -
                        // don't re-pause every 60 ticks while they sleep it off.
                        // Still worth polling rather than skipping outright:
                        // TryForceRestIfStuck catches the case, found live
                        // 2026-09-26/27, where a Rest pause hands the pawn back
                        // to vanilla and vanilla's own JobGiver_GetRest declines
                        // anyway because the timetable says Work - see its
                        // comment in SweepManager.
                        // 2026-11-15, order (B): one line per threshold crossing.
                        NoteThresholdCrossings(pawn, sweepManager);

                        // Q58, 2026-11-15: a drafted pawn is left alone; its order
                        // is paused by SweepManager and resumes on undraft.
                        if (pawn.Drafted)
                        {
                            continue;
                        }

                        if (sweepManager.IsPaused(pawn))
                        {
                            // Section 33: one line when a need is served.
                            sweepManager.NoteNeedsServed(pawn);
                            // Section 81: the player's queued order goes first;
                            // every force step below would cut it off or clear it.
                            if (sweepManager.QueuedWorkGoesFirst(pawn))
                            {
                                continue;
                            }
                            sweepManager.TryForceRestIfStuck(pawn);
                            // Section 21, added 2026-09-28: retries a stuck
                            // Food pause the same way TryForceRestIfStuck
                            // retries a stuck Rest pause - see its comment
                            // in SweepManager.
                            sweepManager.TryForceEatIfStuck(pawn);
                            // Change C, 2026-10-02: Recreation holding a
                            // pause is sent to recreation the way Rest is
                            // sent to bed.
                            sweepManager.TryForceJoyIfStuck(pawn);
                            // Section 34 item 4.6: mood at or below the mood
                            // setting is sent to recreation after food,
                            // rest and recreation itself.
                            sweepManager.TryForceMoodIfStuck(pawn);
                            // 2026-11-17: a drug craving at or below its setting
                            // is sent for its drug (section 54).
                            sweepManager.TryForceCravingIfStuck(pawn);
                            sweepManager.WarnIfFoodStuck(pawn);
                            continue;
                        }

                        if (!NeedIsCritical(pawn, hungerThreshold, recreationThreshold, moodThreshold, restThreshold))
                        {
                            // Section 39: a wedding or party calling this
                            // pawn releases it from the order; the order
                            // resumes once the gathering is over.
                            TryPauseForGathering(pawn, sweepManager);
                            continue;
                        }

                        // 2026-11-15: a drafted, downed, mad or unspawned pawn is not newly paused or interrupted.
                        if (pawn.Drafted || pawn.Downed || pawn.InMentalState || !pawn.Spawned)
                        {
                            // 2026-11-18: once per break, with the need levels.
                            if (pawn.InMentalState)
                            {
                                SweepManager.LogMentalBreakOnce(pawn, "the need monitor skipping a critical need");
                            }

                            continue;
                        }

                        string need = CriticalNeedLabel(pawn, hungerThreshold, recreationThreshold, moodThreshold, restThreshold);
                        // 2026-11-15, order (C): "Hungry pawn below 10% should go
                        // eat. Pause other jobs." Any job is ended except vanilla's
                        // own need jobs (eat, sleep, recreation), which finish by
                        // vanilla's rules. Changed the same day ("would rather pause
                        // than end", Q56): the job is paused, kept by
                        // SweepManager.PauseForNeed and given back on resume.
                        Job running = pawn.jobs?.curJob;
                        // Q91.1, 2026-11-25: emergency work is no longer exempt once a
                        // need (not mood) is EmergencyCapPoints under its threshold.
                        string capNeed = EmergencyCapNeed(pawn);
                        bool needJob = SweepManager.IsProtectedFromNeedInterrupt(running, pawn);
                        if (running != null && capNeed != null && !needJob && SweepManager.IsProtectedFromNeedInterrupt(running))
                        {
                            Logger.Message($"{pawn.LabelShort}: pulled off emergency work {running.def.defName} - {capNeed} is {EmergencyCapPoints * 100f:F0} points or more under its threshold (rule: emergency cap, section 60 b)");
                        }

                        if (running != null)
                        {
                            Logger.Message($"{pawn.LabelShort}: {need} below threshold - " + (needJob ? $"not interrupting {running.def.defName} (a need, emergency or self-preservation job)" : $"pausing {running.def.defName}, given back once needs are served (on a * order job: {(sweepManager.IsOnOwnOrderJob(pawn) ? "yes" : "no")})"));
                        }

                        sweepManager.PauseForNeed(pawn, need, !needJob);

                        Logger.Message($"{pawn.LabelShort} paused from sweep: {need} at/below threshold. Will resume once addressed.");
                    }
                    catch (Exception ex)
                    {
                        GameComponentTickExceptionThrottled(pawn, ex);
                    }
                }
            }

            // Drop threshold-log keys of pawns that left every order (or died
            // or despawned) so the set cannot grow without bound.
            if (lowNeedLogged.Count > 0)
            {
                lowNeedLogged.RemoveWhere(k => !sweptIds.Contains(k.Substring(0, k.IndexOf('|'))));
            }
        }

        // 2026-11-15, order (B), "make log when pawn reaches threshold": one
        // line when a swept pawn's need first goes to or below its own
        // threshold, not repeated until it has risen above it again.
        private static readonly HashSet<string> lowNeedLogged = new HashSet<string>();

        private static void NoteThresholdCrossings(Pawn pawn, SweepManager sweepManager)
        {
            var s = DoNotBeLazyMod.Settings;
            Pawn_NeedsTracker n = pawn.needs;
            if (n == null || s == null)
            {
                return;
            }

            CheckCrossing(pawn, sweepManager, "Food", n.food, s.safetyHungerThreshold, true);
            CheckCrossing(pawn, sweepManager, "Rest", n.rest, s.safetySleepThreshold, true);
            CheckCrossing(pawn, sweepManager, "Recreation", n.joy, s.safetyRecreationThreshold, true);
            CheckCrossing(pawn, sweepManager, "Mood", n.mood, EffectiveMoodThreshold(pawn, s.moodBuffer), false);
        }

        private static void CheckCrossing(Pawn pawn, SweepManager sweepManager, string label, Need need, float threshold, bool zeroIsOff)
        {
            string key = pawn.ThingID + "|" + label;
            if (!NeedIsCritical(need, threshold, zeroIsOff))
            {
                lowNeedLogged.Remove(key);
                return;
            }

            if (!lowNeedLogged.Add(key))
            {
                return;
            }

            Job cur = pawn.jobs?.curJob;
            string rule = label == "Mood" ? $" (rule: mood buffer - major break line {MajorBreakLine(pawn):P0} + buffer {DoNotBeLazyMod.Settings.moodBuffer:P0}; Food {FmtPct(NeedLevel(pawn, 0))}, Rest {FmtPct(NeedLevel(pawn, 1))}, Recreation {FmtPct(NeedLevel(pawn, 2))})" : " (rule: per-need threshold)";
            Logger.Message($"{pawn.LabelShort}: {label} reached its threshold{rule} - {need.CurLevelPercentage:P0} at/below {threshold:P0}; current job {(cur == null ? "none" : cur.def.defName)}; on a * order: yes, current job is {(sweepManager.IsOnOwnOrderJob(pawn) ? "the order's job" : "not the order's job")}");
        }

        // Section 39 (2026-11-07): "Add to interrupt conditions wedding and
        // party, but they go back to forced order like all other
        // interruptions." Vanilla's ThinkNode_JoinVoluntarilyJoinableLord
        // only runs when the think tree does, and a pawn on a forced job
        // never reaches it, so the pawn would never be called. When an
        // invited gathering lord exists this pause ends the current job
        // (PauseForNeed, label "Gathering"); EndCurrentJob runs the think
        // tree, which joins the lord. NeedsSatisfied then holds the pause
        // while the pawn is in a gathering lord.
        private const int GatheringRetryTicks = 2500;
        private static readonly Dictionary<Pawn, int> gatheringRetryAt = new Dictionary<Pawn, int>();

        private static bool IsGatheringLordJob(LordJob lordJob)
        {
            // LordJob_Ritual (verified in Assembly-CSharp.dll 2026-11-07) derives
            // from LordJob_Joinable_Gathering, as do LordJob_Joinable_Speech,
            // _Party and _Concert, so Ideology rituals and speeches are
            // covered by the first test. LordJob_BestowingCeremony derives
            // from LordJob_Ritual. LordJob_PsychicRitual derives straight from
            // LordJob and is not joinable; pawns are placed in it, so it only
            // counts for InGathering. All live in the same assembly: a
            // missing DLC leaves the types present and the lords never exist.
            return lordJob is LordJob_Joinable_Gathering || lordJob is LordJob_Joinable_MarriageCeremony
                || lordJob is LordJob_PsychicRitual;
        }

        private static string GatheringKind(LordJob lordJob)
        {
            if (lordJob is LordJob_Joinable_MarriageCeremony)
            {
                return "wedding";
            }
            if (lordJob is LordJob_Joinable_Speech)
            {
                return "speech";
            }
            if (lordJob is LordJob_PsychicRitual)
            {
                return "psychic ritual";
            }
            return lordJob is LordJob_Ritual ? "ritual" : "party";
        }

        // True while the pawn belongs to a party/gathering or wedding lord.
        public static bool InGathering(Pawn pawn)
        {
            Lord lord = pawn?.GetLord();
            return lord != null && IsGatheringLordJob(lord.LordJob);
        }

        // Plain-English name of the gathering the pawn is in ("party", "wedding"),
        // or null when not in one. Used by the pause log lines (2026-11-23 order
        // "3 yes 4 yes": an order stays paused through a party, and the log says so).
        public static string GatheringText(Pawn pawn)
        {
            Lord lord = pawn?.GetLord();
            return lord != null && IsGatheringLordJob(lord.LordJob) ? GatheringKind(lord.LordJob) : null;
        }

        // The lord (party or wedding) that wants this pawn and that it is
        // not yet in, or null. VoluntaryJoinPriorityFor is vanilla's own
        // invitation test (faction, forbidden spot, about to end, blocking
        // hediffs, fiance/guest rules); VoluntaryJoinDutyHookFor is non-None
        // when the lord's current toil takes joiners.
        private static Lord FindCallingGathering(Pawn pawn)
        {
            if (pawn.Map?.lordManager == null || pawn.Drafted || pawn.Downed)
            {
                return null;
            }

            // Review 2026-11-07. Mirror what the think tree needs before it
            // reaches ThinkNode_JoinVoluntarilyJoinableLord (Humanlike.xml):
            // a pawn already in another lord only changes lord when the other
            // lord is itself voluntarily joinable (the node returns early
            // otherwise), a queued job (ThinkNode_QueuedJob) and a starving
            // pawn (JobGiver_GetFood, 'only if starving') come first, and a
            // mental state outranks everything. Emergency work (JobGiver_Work
            // emergency) also comes first but is not cheaply testable here;
            // the retry throttle bounds that case.
            Lord current = pawn.GetLord();
            if (current != null)
            {
                return null;
            }
            if (pawn.InMentalState || (pawn.jobs?.jobQueue != null && pawn.jobs.jobQueue.Count > 0))
            {
                return null;
            }
            if (pawn.needs?.food != null && pawn.needs.food.CurCategory >= HungerCategory.Starving)
            {
                return null;
            }

            List<Lord> lords = pawn.Map.lordManager.lords;
            for (int i = 0; i < lords.Count; i++)
            {
                Lord lord = lords[i];
                if (!(lord.LordJob is LordJob_VoluntarilyJoinable joinable) || !IsGatheringLordJob(lord.LordJob)
                    || lord.CurLordToil == null || lord.ownedPawns.Contains(pawn))
                {
                    continue;
                }

                if (lord.CurLordToil.VoluntaryJoinDutyHookFor(pawn) != ThinkTreeDutyHook.None
                    && joinable.VoluntaryJoinPriorityFor(pawn) > 0f)
                {
                    return lord;
                }
            }

            return null;
        }

        private static void TryPauseForGathering(Pawn pawn, SweepManager sweepManager)
        {
            if (pawn.Map == null || !pawn.Spawned)
            {
                return;
            }

            // Review 2026-11-07: a pawn already inside the gathering lord (the
            // organizer is in the party lord from its creation, ritual
            // participants are placed in theirs) never goes through the
            // think-tree join, so it stayed on our job. Pause it now; the
            // caller only reaches here for a pawn that is not yet paused, and
            // NeedsSatisfied holds the pause while InGathering.
            if (InGathering(pawn))
            {
                Lord inLord = pawn.GetLord();
                Logger.Message($"{pawn.LabelShort}: is part of a {GatheringKind(inLord.LordJob)} ({inLord.LordJob.GetType().Name}) - pausing the order, it resumes when the gathering is over");
                sweepManager.PauseForNeed(pawn, "Gathering (" + GatheringKind(inLord.LordJob) + ")");
                return;
            }

            int now = Find.TickManager.TicksGame;
            if (gatheringRetryAt.TryGetValue(pawn, out int retryAt) && now < retryAt)
            {
                return;
            }

            Lord lord = FindCallingGathering(pawn);
            if (lord == null)
            {
                return;
            }

            // Throttle: if the think tree gives the pawn something else and it
            // never joins, do not pause again for GatheringRetryTicks.
            gatheringRetryAt[pawn] = now + GatheringRetryTicks;
            string kind = GatheringKind(lord.LordJob);
            Logger.Message($"{pawn.LabelShort}: a {kind} ({lord.LordJob.GetType().Name}) is calling this pawn - pausing the order to attend, it resumes when the gathering is over");
            sweepManager.PauseForNeed(pawn, "Gathering (" + kind + ")");
        }

        // Each need has its own threshold. Rest was split out 2026-09-06 - see
        // the comment on DoNotBeLazySettings.safetySleepThreshold; hunger and
        // recreation were split 2026-10-22 (section 28).
        private static bool NeedIsCritical(Pawn pawn, float hungerThreshold, float recreationThreshold, float moodThreshold, float restThreshold)
        {
            return CriticalNeedLabel(pawn, hungerThreshold, recreationThreshold, moodThreshold, restThreshold) != null;
        }

        // Which need pushed the pawn under, and how far under it is.
        //
        // Added 2026-09-07 because the pause line said only "need at/below
        // threshold". A Jazzy report - assigned a deconstruct, pulled out one
        // second later, twice running - could not be answered from the log at
        // all: nothing said whether it was food, rest, joy or mood, so there
        // was no way to tell a working pause from a stuck one. The name is
        // the whole diagnostic value of the line.
        //
        // Order matters only for the report: food first because it is the
        // most common and the most actionable. Returns null when nothing is
        // under, which is what NeedIsCritical above tests.
        public static string CriticalNeedLabel(Pawn pawn, float hungerThreshold, float recreationThreshold, float moodThreshold, float restThreshold)
        {
            if (NeedIsCritical(pawn?.needs?.food, hungerThreshold))
            {
                return Describe("Food", pawn.needs.food);
            }

            // 2026-11-17: a drug craving at or below its own setting.
            Need_Chemical craving = LowCraving(pawn);
            if (craving != null)
            {
                return DescribeCraving(craving);
            }

            if (NeedIsCritical(pawn?.needs?.rest, restThreshold))
            {
                return Describe("Rest", pawn.needs.rest);
            }

            if (NeedIsCritical(pawn?.needs?.joy, recreationThreshold))
            {
                return Describe("Recreation", pawn.needs.joy);
            }

            // 2026-11-25 (Q76.5c): mood inside the buffer counts whether or not
            // recreation can help; with every other need high the pawn idles.
            // moodThreshold is the margin above the pawn's own mood line: 0 to
            // pause, ResumeMargin from NeedsSatisfied (the lines differ per pawn).
            if (NeedIsCritical(pawn?.needs?.mood, EffectiveMoodThreshold(pawn, 0f) + moodThreshold, false))
            {
                return Describe("Mood", pawn.needs.mood);
            }

            return null;
        }

        // 2026-11-17, order "yes, build both I want drug craving % slider in
        // DNBL." (dnbl-architecture.md section 54). Sheriff broke on psychite
        // withdrawal while on a queued sweep order: vanilla's
        // JobGiver_SatisfyChemicalNeed (priority 9.25) only runs when the
        // think tree does, and a queued job comes first. The lowest
        // Need_Chemical of the pawn at or below the setting, or null.
        // Need_Chemical is verified in lib\Assembly-CSharp.dll: CurCategory
        // Withdrawal at or below 1%, Desire at or below 10%; the need exists
        // only while the matching Hediff_Addiction does (AddictionHediff).
        // Need_Chemical_Any (Ideology) is a plain Need and is not counted.
        // blocked: after a pause found no drug the craving is ignored for
        // CravingBlockTicks so the order is not held on a drug that is not
        // there; ignoreBlock reads the raw level (for the "served" lines).
        public const int CravingBlockTicks = 2500;
        private static readonly Dictionary<Pawn, int> cravingBlockedUntil = new Dictionary<Pawn, int>();

        public static Need_Chemical LowCraving(Pawn pawn, bool ignoreBlock = false)
        {
            float threshold = DoNotBeLazyMod.Settings != null ? DoNotBeLazyMod.Settings.drugCravingThreshold : 0f;
            List<Need> all = pawn?.needs?.AllNeeds;
            if (threshold <= 0f || all == null)
            {
                return null;
            }

            Need_Chemical worst = null;
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i] is Need_Chemical chem && chem.CurLevelPercentage <= threshold
                    && (worst == null || chem.CurLevel < worst.CurLevel) && chem.AddictionHediff != null)
                {
                    worst = chem;
                }
            }

            if (worst == null)
            {
                cravingBlockedUntil.Remove(pawn);
                return null;
            }

            if (!ignoreBlock && cravingBlockedUntil.TryGetValue(pawn, out int until) && Find.TickManager.TicksGame < until)
            {
                return null;
            }

            return worst;
        }

        public static void BlockCraving(Pawn pawn, int ticks)
        {
            cravingBlockedUntil[pawn] = Find.TickManager.TicksGame + ticks + 120;
        }

        public static string DescribeCraving(Need_Chemical need)
        {
            return Describe("Craving (" + (need.def.label ?? need.def.defName) + ")", need);
        }

        // The craving label alone, for a caller that wants no other need.
        public static string CravingLabelFor(Pawn pawn)
        {
            Need_Chemical craving = LowCraving(pawn);
            return craving == null ? null : DescribeCraving(craving);
        }

        // True when the job is an Ingest of a drug (a ThingDef with
        // IsDrug, which is true for a psychite tea and a beer alike).
        public static bool IsDrugIngest(Job job)
        {
            return job?.def == JobDefOf.Ingest && (job.targetA.Thing?.def?.IsDrug ?? false);
        }

        // The four levels at once, for the line written at each forced-meal
        // retry. Added 2026-10-02 - a pause records only the need that
        // started it, and that is not what keeps the pawn paused.
        public static string LevelsText(Pawn pawn)
        {
            Pawn_NeedsTracker needs = pawn?.needs;
            if (needs == null)
            {
                return "no needs";
            }

            return (needs.food != null ? Describe("Food", needs.food) : "Food n/a")
                + ", " + (needs.rest != null ? Describe("Rest", needs.rest) : "Rest n/a")
                + ", " + (needs.joy != null ? Describe("Recreation", needs.joy) : "Recreation n/a")
                + ", " + (needs.mood != null ? Describe("Mood", needs.mood) : "Mood n/a")
                + (LowCraving(pawn, true) is Need_Chemical craving ? ", " + DescribeCraving(craving) : "");
        }

        // Every need still under its resume threshold - what actually keeps
        // a paused pawn paused (NeedsSatisfied tests all four, not just the
        // one the pause started on). "" when none is.
        public static string UnsatisfiedNeedsText(Pawn pawn)
        {
            Pawn_NeedsTracker needs = pawn?.needs;
            if (needs == null)
            {
                return "";
            }

            float hungerThreshold = ResumeAt(DoNotBeLazyMod.Settings.safetyHungerThreshold);
            float recreationThreshold = ResumeAt(DoNotBeLazyMod.Settings.safetyRecreationThreshold);
            float moodThreshold = EffectiveMoodThreshold(pawn, 0f) + ResumeMargin;
            float restThreshold = ResumeAt(DoNotBeLazyMod.Settings.safetySleepThreshold);

            var parts = new System.Collections.Generic.List<string>();
            if (NeedIsCritical(needs.food, hungerThreshold)) parts.Add(Describe("Food", needs.food));
            if (NeedIsCritical(needs.rest, restThreshold)) parts.Add(Describe("Rest", needs.rest));
            if (NeedIsCritical(needs.joy, recreationThreshold)) parts.Add(Describe("Recreation", needs.joy));
            if (NeedIsCritical(needs.mood, moodThreshold, false)) parts.Add(Describe("Mood", needs.mood));
            Need_Chemical craving = LowCraving(pawn);
            if (craving != null) parts.Add(DescribeCraving(craving));
            return string.Join(", ", parts.ToArray());
        }

        // Recreation alone, against the same resume threshold NeedsSatisfied
        // uses. Change C.
        public static bool JoySatisfied(Pawn pawn)
        {
            Need joy = pawn?.needs?.joy;
            return joy == null || !NeedIsCritical(joy, ResumeAt(DoNotBeLazyMod.Settings.safetyRecreationThreshold));
        }

        // Rest alone, against the same resume threshold NeedsSatisfied uses.
        // Added 2026-10-02 (change B).
        public static bool RestSatisfied(Pawn pawn)
        {
            Need rest = pawn?.needs?.rest;
            return rest == null || !NeedIsCritical(rest, ResumeAt(DoNotBeLazyMod.Settings.safetySleepThreshold));
        }

        // Food alone, against the same resume threshold NeedsSatisfied uses.
        public static bool FoodSatisfied(Pawn pawn)
        {
            Need food = pawn?.needs?.food;
            return food == null || !NeedIsCritical(food, ResumeAt(DoNotBeLazyMod.Settings.safetyHungerThreshold));
        }

        // 2026-10-30, user: "The mood percentage should be a slider, and the
        // mood rules should use that setting." True when the pawn's mood is
        // at or below its mood line (major break line + DoNotBeLazySettings.moodBuffer).
        // Replaces MoodAtMajorBreak / MajorBreakLevel, which read the pawn's
        // own BreakThresholdMajor.
        public static bool MoodAtSetting(Pawn pawn)
        {
            Need mood = pawn?.needs?.mood;
            return mood != null && mood.CurLevelPercentage <= EffectiveMoodThreshold(pawn, 0f);
        }

        // The mood level the order path pauses on: the mood setting only.
        // 2026-10-27, user: "10%." (answering whether Mood should use only
        // the setting). Was max(setting, major break level) under item 4.6.
        // 2026-11-25, sections 57/60 (Q76.2/76.3 "just the buffer to major",
        // "buffer is 5% to start"): the pawn's own major break line plus the
        // mood buffer setting. moodSetting is ignored (kept so callers need no
        // change). Verified by reflection on lib\Assembly-CSharp.dll:
        // Verse.AI.MentalBreaker.BreakThresholdMajor is a public float property.
        public static float EffectiveMoodThreshold(Pawn pawn, float moodSetting)
        {
            return MajorBreakLine(pawn) + (DoNotBeLazyMod.Settings != null ? DoNotBeLazyMod.Settings.moodBuffer : 0.05f);
        }

        // The pawn's major mental break line, 0 to 1 (0 when it has no mental breaker).
        public static float MajorBreakLine(Pawn pawn)
        {
            MentalBreaker breaker = pawn?.mindState?.mentalBreaker;
            return breaker != null ? breaker.BreakThresholdMajor : 0f;
        }

        private static string FmtPct(float f)
        {
            return f < 0f ? "n/a" : f.ToString("P0");
        }

        // 0 food, 1 rest, 2 joy level, or -1 when the pawn lacks the need.
        private static float NeedLevel(Pawn pawn, int which)
        {
            Need n = which == 0 ? (Need)pawn?.needs?.food : which == 1 ? (Need)pawn?.needs?.rest : (Need)pawn?.needs?.joy;
            return n == null ? -1f : n.CurLevelPercentage;
        }

        // Q91.1 (2026-11-25, "no": low mood alone does not pull a pawn off
        // emergency work): emergency work is left only when Food, Rest or
        // Recreation is this far under its own threshold. Mood is not counted.
        public const float EmergencyCapPoints = 0.05f;

        // "Rest 3%" for the first need under the cap, or null.
        public static string EmergencyCapNeed(Pawn pawn)
        {
            var s = DoNotBeLazyMod.Settings;
            Pawn_NeedsTracker n = pawn?.needs;
            if (n == null || s == null)
            {
                return null;
            }

            if (UnderCap(n.food, s.safetyHungerThreshold)) return Describe("Food", n.food);
            if (UnderCap(n.rest, s.safetySleepThreshold)) return Describe("Rest", n.rest);
            if (UnderCap(n.joy, s.safetyRecreationThreshold)) return Describe("Recreation", n.joy);
            return null;
        }

        private static bool UnderCap(Need need, float threshold)
        {
            return need != null && threshold > 0f && need.CurLevelPercentage <= threshold - EmergencyCapPoints;
        }

        // Q91.2 (2026-11-25): "the order from most to least likely to break
        // with a severe result. If the same, food, rec, sleep in that order."
        // Built as: each need's current vanilla mood-thought penalty (points;
        // section 57 item 1.4, verified 2026-11-18): Food Hungry -6,
        // UrgentlyHungry -12, Starving -20 to -44 by malnutrition stage; Rest below 28% -6,
        // below 14% -12, below 1% -18 (exhausted); Recreation below 30% -5,
        // below 15% -10, below 1% -20. Larger penalty = nearer a severe
        // break or collapse = served first. Ties: Food, Recreation, Rest.
        private static int SeverityPenalty(string label, Pawn pawn)
        {
            Pawn_NeedsTracker n = pawn.needs;
            if (label == "Food")
            {
                switch (n.food.CurCategory)
                {
                    // ThoughtWorker_NeedFood: stage 2 + Malnutrition's stage index,
                    // -20/-26/-32/-38/-44 (Thoughts_Situation_Needs.xml, re-verified 2026-11-25).
                    case HungerCategory.Starving: return 20 + 6 * (pawn.health?.hediffSet?.GetFirstHediffOfDef(HediffDefOf.Malnutrition)?.CurStageIndex ?? 0);
                    case HungerCategory.UrgentlyHungry: return 12;
                    case HungerCategory.Hungry: return 6;
                    default: return 0;
                }
            }

            float p = label == "Rest" ? n.rest.CurLevelPercentage : n.joy.CurLevelPercentage;
            if (label == "Rest")
            {
                return p < 0.01f ? 18 : p < 0.14f ? 12 : p < 0.28f ? 6 : 0;
            }

            return p < 0.01f ? 20 : p < 0.15f ? 10 : p < 0.30f ? 5 : 0;
        }

        // Food, Rest and Recreation that are at or below their resume
        // threshold, most severe first (see SeverityPenalty).
        public static List<string> RankedUnmetNeeds(Pawn pawn)
        {
            var result = new List<string>(3);
            if (pawn?.needs == null)
            {
                return result;
            }

            // tie order: Food, Recreation, Rest
            if (pawn.needs.food != null && !FoodSatisfied(pawn)) result.Add("Food");
            if (pawn.needs.joy != null && !JoySatisfied(pawn)) result.Add("Recreation");
            if (pawn.needs.rest != null && !RestSatisfied(pawn)) result.Add("Rest");
            // stable insertion sort, descending penalty
            for (int i = 1; i < result.Count; i++)
            {
                string cur = result[i];
                int pen = SeverityPenalty(cur, pawn);
                int j = i - 1;
                while (j >= 0 && SeverityPenalty(result[j], pawn) < pen)
                {
                    result[j + 1] = result[j];
                    j--;
                }

                result[j + 1] = cur;
            }

            return result;
        }

        // Mood alone, against the resume level (threshold plus ResumeMargin,
        // item 4.2 of section 34).
        public static bool MoodSatisfied(Pawn pawn)
        {
            Need mood = pawn?.needs?.mood;
            return mood == null || !NeedIsCritical(mood, EffectiveMoodThreshold(pawn, 0f) + ResumeMargin, false);
        }

        // Section 34, manager's decision 2026-10-25 (pending user
        // confirmation): recreation is the only thing this mod uses to serve
        // mood, so it can help only while Recreation has room. At or above
        // this level mood is treated as served, or a pawn whose mood is low
        // for other reasons (pain, ideology) would loop on recreation and
        // never work - against the user's aim "to maximize work time".
        public const float RecreationFullLevel = 0.90f;

        // False when the pawn has no Recreation need or it is at or above
        // RecreationFullLevel.
        public static bool RecreationCanHelpMood(Pawn pawn)
        {
            Need joy = pawn?.needs?.joy;
            return joy != null && joy.CurLevelPercentage < RecreationFullLevel;
        }

        // Pawns already told, this episode, that recreation cannot help
        // their mood. Cleared when the mood is no longer at the threshold.
        private static readonly HashSet<Pawn> moodFutileLogged = new HashSet<Pawn>();

        // Order path: once per low-mood episode, says why a pawn whose mood
        // is at its threshold is not paused or held for mood.
        public static void NoteMoodFutileForOrder(Pawn pawn)
        {
            Need mood = pawn?.needs?.mood;
            if (mood == null || pawn.needs.joy == null || DoNotBeLazyMod.Settings == null)
            {
                return;
            }

            // 2026-11-25 review: the episode ends only above the resume level
            // (line + ResumeMargin), so mood hovering at the line logs once.
            float line = EffectiveMoodThreshold(pawn, 0f);
            if (!NeedIsCritical(mood, line + ResumeMargin, false))
            {
                moodFutileLogged.Remove(pawn);
                return;
            }

            if (!NeedIsCritical(mood, line, false))
            {
                return;
            }

            if (RecreationCanHelpMood(pawn))
            {
                moodFutileLogged.Remove(pawn);
                return;
            }

            if (moodFutileLogged.Add(pawn))
            {
                Logger.Message($"{pawn.LabelShort}: Mood {mood.CurLevelPercentage:P0} is at or below its mood threshold but Recreation is already {pawn.needs.joy.CurLevelPercentage:P0} - recreation cannot help - the order stays paused and the pawn is left to vanilla until Mood is above {EffectiveMoodThreshold(pawn, 0f) + ResumeMargin:P0} (rule: mood buffer, Q76.5c)");
            }
        }

        // "Food 14%" - the level is what says whether a pause was marginal or
        // desperate, and it costs one call to read.
        private static string Describe(string label, Need need)
        {
            return label + " " + (need.CurLevelPercentage * 100f).ToString("F0") + "%";
        }

        // The same question GameComponentTick asks, but for a caller that
        // does not have the thresholds to hand - BeginAreaSweep, deciding
        // whether a pawn it is about to recruit is already under.
        //
        // Added 2026-09-07. Before it, sweep recruitment tested drafted,
        // capable and work-type and nothing else, so a new * order pulled in
        // a pawn at Rest 1% and set them hauling.
        public static string CriticalNeedLabelFor(Pawn pawn)
        {
            if (pawn?.needs == null || DoNotBeLazyMod.Settings == null)
            {
                return null;
            }

            return CriticalNeedLabel(pawn,
                DoNotBeLazyMod.Settings.safetyHungerThreshold,
                DoNotBeLazyMod.Settings.safetyRecreationThreshold,
                0f,
                DoNotBeLazyMod.Settings.safetySleepThreshold);
        }

        // Names ("Food", "Rest", "Recreation", "Mood") of every need now at or
        // below its pause threshold - the same tests as CriticalNeedLabel, but
        // all of them rather than the first. Used by SweepManager's repeat-click
        // exemption (section 34 item 4.5) so it covers only the needs that were
        // critical when the player clicked. Added 2026-11-07.
        public static System.Collections.Generic.HashSet<string> CriticalNeedNamesFor(Pawn pawn)
        {
            var names = new System.Collections.Generic.HashSet<string>();
            if (pawn?.needs == null || DoNotBeLazyMod.Settings == null)
            {
                return names;
            }

            var s = DoNotBeLazyMod.Settings;
            if (NeedIsCritical(pawn.needs.food, s.safetyHungerThreshold)) names.Add("Food");
            if (NeedIsCritical(pawn.needs.rest, s.safetySleepThreshold)) names.Add("Rest");
            if (NeedIsCritical(pawn.needs.joy, s.safetyRecreationThreshold)) names.Add("Recreation");
            if (NeedIsCritical(pawn.needs.mood, EffectiveMoodThreshold(pawn, s.moodBuffer), false)) names.Add("Mood");
            if (LowCraving(pawn) != null) names.Add("Craving");
            return names;
        }

        // What SweepManager asks before resuming a paused pawn. Same four
        // needs, thresholds raised by ResumeMargin - see the comment on it.
        public static bool NeedsSatisfied(Pawn pawn)
        {
            if (pawn?.needs == null)
            {
                return true;
            }

            float hungerThreshold = ResumeAt(DoNotBeLazyMod.Settings.safetyHungerThreshold);
            float recreationThreshold = ResumeAt(DoNotBeLazyMod.Settings.safetyRecreationThreshold);
            float moodThreshold = ResumeMargin; // margin above the pawn's mood line (CriticalNeedLabel)
            float restThreshold = ResumeAt(DoNotBeLazyMod.Settings.safetySleepThreshold);

            if (NeedIsCritical(pawn, hungerThreshold, recreationThreshold, moodThreshold, restThreshold))
            {
                return false;
            }

            // Section 39: attending a wedding or party holds the pause.
            if (InGathering(pawn))
            {
                return false;
            }

            // Section 33 fix: the hold for a nap or recreation job this pause
            // issued lives in SweepManager (HoldForOwnNeedJob), not here; any
            // other LayDown (sick bed rest, Use Bedrolls) does not hold.
            return true;
        }

        // Section 30 (2026-10-24): one threshold per need, the safety* settings,
        // for the order path and the safety net alike. A threshold of 0 means
        // that need is switched off on both paths (the safety net's Low() has
        // always read it so); ResumeAt keeps 0 at 0 so a switched-off need is
        // never "unsatisfied" either.
        // zeroIsOff is false for mood only: its 0 still means "pause at 0%".
        private static bool NeedIsCritical(Need need, float threshold, bool zeroIsOff = true)
        {
            return need != null && (threshold > 0f || !zeroIsOff) && need.CurLevelPercentage <= threshold;
        }

        // Section 33 (2026-10-25): the resume level is the threshold itself.
        // Kept as a method so 0 (need switched off) still reads as never low.
        private static float ResumeAt(float threshold)
        {
            return threshold;
        }

        // Section 21, go-eat backstop - built 2026-09-27. Verbatim ask:
        // "Best mood buff to lowest." Called by SweepManager the instant a
        // pawn is paused for Food (revised the same day - see the section 21
        // note - not on a delay), so this has to pick a candidate on its own
        // rather than lean on FoodUtility.TryFindBestFoodSourceFor, which
        // picks by FoodOptimality (nutrition and distance), not by mood.
        //
        // Bounded on purpose - this runs once per pause, never per tick:
        // candidates come from Verse.ThingListGroupHelper's own maintained
        // list for ThingRequestGroup.FoodSourceNotPlantOrTree (confirmed by
        // decompile that this group already includes
        // Building_NutrientPasteDispenser, so dispensers are covered without
        // extra code) plus the pawn's own inventory - never a raw map scan.
        // Predator-hunt and harvest-a-plant food sources are deliberately
        // NOT replicated (out of scope for a hunger backstop); pack-animal
        // inventory is also skipped for the same reason.
        //
        // Verified against lib\Assembly-CSharp.dll:
        // - FoodUtility.WillEat(Thing) covers food policy (Pawn_FoodRestrictionTracker),
        //   ideology venerated-animal and royal title gates. Ordinary ideology
        //   moral reactions (AteHumanMeat, AteNonCannibalFood, etc.) are not a
        //   block - they show up as thoughts, which is exactly what
        //   FoodUtility.MoodFromIngesting sums, so the mood-based pick already
        //   steers away from them on its own.
        // - Forbidden: Thing.IsForbidden(Pawn) (RimWorld.ForbidUtility).
        // - Reachable + reservable: Pawn.CanReserveAndReach(LocalTargetInfo,
        //   PathEndMode, Danger) (Verse.AI.ReservationUtility) for a map item;
        //   a nutrient paste dispenser is checked by hand the same way
        //   FoodUtility.BestFoodSourceOnMap's own validator does (power,
        //   feedstock, InteractionCell reachable) since it is not reserved
        //   the normal way.
        // - Freshness: CompRottable.Stage != RotStage.Fresh is excluded -
        //   FoodUtility.IsNotFresh()/IsDessicated() are private helpers this
        //   build does not expose, so the rot stage is read directly instead.
        // - Job: JobDefOf.Ingest via JobMaker.MakeJob, count from
        //   FoodUtility.WillIngestStackCountOf(pawn, foodDef,
        //   FoodUtility.GetNutrition(...)) - the same two calls
        //   RimWorld.JobGiver_GetFood itself makes. Social propriety
        //   (Thing.IsSociallyProper, prisoners eating apart from colonists) is
        //   NOT checked - out of scope; note it if this ever reaches a
        //   prisoner.
        //
        // Mood is FoodUtility.MoodFromIngesting(pawn, candidate, foodDef) -
        // itself just ThoughtsFromIngesting(...).Sum(t => t.thought.stages[0].baseMoodEffect),
        // read verbatim off FoodUtility.cs. Within the best tier present,
        // highest mood wins; a tie (most often two plain meals with no
        // thoughts at all, both 0) goes to whichever is nearer.
        // Section 28: the near pick looks within 16 cells, straight-line.
        public const int NearMealCells = 16;

        // Section 28 tiers: 0 meal (cooked, not nutrient paste), 1 acceptable
        // raw (non-meal food whose eating carries no mood penalty), 2 nutrient
        // paste (the meal or the dispenser), 3 raw with a mood penalty.
        // Verified by reflection on lib\Assembly-CSharp.dll: FoodPreferability
        // runs ... RawTasty, MealTerrible, MealAwful, MealSimple, MealFine,
        // MealLavish; ThingDefOf.MealNutrientPaste is a ThingDef, not a preference.
        private static int FoodTier(Thing candidate, ThingDef def, float mood)
        {
            FoodPreferability pref = def.ingestible?.preferability ?? FoodPreferability.Undefined;
            if (candidate is Building_NutrientPasteDispenser || def == ThingDefOf.MealNutrientPaste)
            {
                return 2;
            }

            // Insect jelly (ordered 2026-10-22): a meal when this pawn's mood
            // effect from eating it is 0 or more, otherwise raw with penalty.
            if (def == ThingDefOf.InsectJelly)
            {
                return mood >= 0f ? 0 : 3;
            }

            if (pref >= FoodPreferability.MealTerrible)
            {
                return 0;
            }

            // Below RawBad (DesperateOnly etc., admitted only when Starving): last tier.
            if (pref < FoodPreferability.RawBad)
            {
                return 3;
            }

            return mood >= 0f ? 1 : 3;
        }

        private static string FoodTierName(int tier)
        {
            switch (tier)
            {
                case 0: return "meal";
                case 1: return "acceptable raw";
                case 2: return "nutrient paste";
                default: return "raw with penalty";
            }
        }

        // The decline reason without its live "(left out: ...)" counts, for
        // deduplicating decline log lines (the counts still print).
        public static string DeclineKey(string reason)
        {
            int i = reason?.IndexOf(" (left out: ") ?? -1;
            if (i < 0) { return reason; }
            int j = reason.IndexOf(')', i);
            return j < 0 ? reason.Substring(0, i) : reason.Substring(0, i) + reason.Substring(j + 1);
        }

        // 2026-11-21, by order ("Build it"): what a food decline line says
        // about where and what was searched. Runs only on a decline. No ')'
        // may appear in the text: DeclineKey cuts at the first one after
        // "(left out: " and the live counts here must stay inside that cut.
        private static string DeclineSearched(Pawn pawn)
        {
            try
            {
                Map map = pawn.Map;
                int inv = pawn.inventory?.innerContainer?.Count ?? 0;
                int lister = map.listerThings.ThingsInGroup(ThingRequestGroup.FoodSourceNotPlantOrTree).Count;
                // Player-named labels may hold ')', which would end DeclineKey's cut early.
                string parent = (map.Parent?.LabelCap ?? "no parent").Replace(')', ']');
                string policy = (pawn.foodRestriction?.CurrentFoodPolicy?.label ?? "none").Replace(')', ']');
                return $"searched {inv + lister} things = {inv} carried + {lister} on map; map #{Find.Maps.IndexOf(map)} id {map.uniqueID} \"{parent}\", {(map.IsPlayerHome ? "player home" : "not a player home")}; food policy \"{policy}\"";
            }
            catch (Exception ex)
            {
                return "map details unavailable: " + ex.GetType().Name;
            }
        }

        // Where a pawn with no map is: caravan, inside a vehicle, carried.
        private static string DeclineWhere(Pawn pawn)
        {
            try
            {
                // Not holder.ToString(): WorldObject's carries "(tile=N)",
                // which changes as a caravan moves and would make every
                // line a new dedupe key in DeclineKey's callers.
                IThingHolder holder = pawn.ParentHolder;
                string name = holder is RimWorld.Planet.WorldObject wo ? " " + wo.LabelCap
                    : holder is Thing t ? " " + t.LabelShort : "";
                return " [holder: " + (holder == null ? "none" : holder.GetType().Name + name) + "; food policy \"" + (pawn.foodRestriction?.CurrentFoodPolicy?.label ?? "none") + "\"]";
            }
            catch (Exception ex)
            {
                return " [holder unavailable: " + ex.GetType().Name + "]";
            }
        }

        private enum FoodFilterResult { Ok, Rejected, Corpse, Drug, BelowFloor, Rotting, Forbidden }

        // The filter shared by the meal search (Consider) and the carried-food
        // check in FindMealDroppingCargo, so a carried item is dropped only if
        // the search would accept it. Order matches vanilla's: corpse/drug,
        // preferability floor, WillEat/forbidden, rot stage.
        private static FoodFilterResult FoodFilter(Pawn pawn, Thing candidate, ThingDef def, bool desperate, FoodPreferability minPref)
        {
            if (def == null || !def.IsNutritionGivingIngestible)
            {
                return FoodFilterResult.Rejected;
            }

            // Never drugs or corpses, whatever the hunger (vanilla's
            // allowDrug / allowCorpse are caller choices; ours are false).
            if (candidate is Corpse) { return FoodFilterResult.Corpse; }
            if (def.IsDrug) { return FoodFilterResult.Drug; }

            // A dispenser's own def has no ingestible; vanilla asks WillEat
            // about the paste it dispenses instead.
            bool isDispenser = candidate is Building_NutrientPasteDispenser;
            FoodPreferability pref = isDispenser
                ? ThingDefOf.MealNutrientPaste.ingestible.preferability
                : def.ingestible.preferability;
            if (pref < minPref)
            {
                return FoodFilterResult.BelowFloor;
            }

            bool willEat = isDispenser
                ? pawn.WillEat(ThingDefOf.MealNutrientPaste, pawn)
                : pawn.WillEat(candidate, pawn);
            if (!willEat)
            {
                return FoodFilterResult.Rejected;
            }

            if (candidate.IsForbidden(pawn))
            {
                return FoodFilterResult.Forbidden;
            }

            CompRottable rot = candidate.TryGetComp<CompRottable>();
            // Vanilla: Dessicated always refused; other rot stages only
            // refused when the pawn is not desperate (Starving).
            if (rot != null
                && (rot.Stage == RotStage.Dessicated || (rot.Stage != RotStage.Fresh && !desperate)))
            {
                return FoodFilterResult.Rotting;
            }

            return FoodFilterResult.Ok;
        }

        public static Job TryFindBestFoodJob(Pawn pawn, out int candidateCount, out float bestMoodEffect, out string declineReason, out string choiceNote, Thing skip = null)
        {
            candidateCount = 0;
            bestMoodEffect = 0f;
            declineReason = null;
            choiceNote = null;

            if (pawn?.needs?.food == null || pawn.Map == null)
            {
                declineReason = "no food need, or not spawned on a map" + DeclineWhere(pawn);
                return null;
            }

            Thing bestThing = null;
            ThingDef bestDef = null;
            float bestScore = float.NegativeInfinity;
            int bestDistance = int.MaxValue;
            int candidates = 0;

            // Section 28 food choice (tiers ordered 2026-10-22): the best
            // (lowest-numbered) tier present anywhere on the map wins, so a
            // meal 40 cells away beats rice 15 cells away. Only within that
            // tier does distance apply: candidates within NearMealCells, best
            // mood then nearest; none within range, best mood then nearest
            // map-wide. Straight-line squared cell distance (no pathing per
            // candidate); inventory food is distance 0, so always near.
            const int TierCount = 4;
            Thing[] nearThing = new Thing[TierCount];
            ThingDef[] nearDef = new ThingDef[TierCount];
            float[] nearMood = new float[TierCount];
            int[] nearDist = new int[TierCount];
            Thing[] anyThing = new Thing[TierCount];
            ThingDef[] anyDef = new ThingDef[TierCount];
            float[] anyMood = new float[TierCount];
            int[] anyDist = new int[TierCount];
            int bestTier = int.MaxValue;
            int skipped = 0;
            int leftCorpses = 0;
            int leftDrugs = 0;
            int leftBelowFloor = 0;
            int leftRotting = 0;
            // Q45, 2026-11-15, by order: the other skip reasons are counted too.
            int leftRejected = 0;      // will not eat, or no ingestible def
            int leftForbidden = 0;     // pawn would eat it but it is forbidden to them
            int leftNotIngestible = 0; // not ingestible right now
            int leftUnreachable = 0;   // cannot reserve or reach (dispenser: foreign, unpowered, empty, blocked or unreachable)

            // Vanilla FoodUtility.BestFoodSourceOnMap floor: a Starving pawn is
            // "desperate" (floor DesperateOnly); otherwise the floor is RawBad,
            // which drops DesperateOnly and DesperateOnlyForHumanlikes (corpses,
            // chocolate, hay, etc). Vanilla's MealAwful floor
            // for a merely Hungry pawn is NOT used: it would remove every raw
            // food, and raw food is tiers 1 and 3 of section 28.
            bool desperate = pawn.needs.food.CurCategory == HungerCategory.Starving;
            FoodPreferability minPref = desperate ? FoodPreferability.DesperateOnly : FoodPreferability.RawBad;

            void Consider(Thing candidate, bool inInventory)
            {
                // Section 27: targets a vanilla Ingest stalled on.
                if (skip != null && skip == candidate)
                {
                    skipped++;
                    return;
                }

                ThingDef def = FoodUtility.GetFinalIngestibleDef(candidate);
                switch (FoodFilter(pawn, candidate, def, desperate, minPref))
                {
                    case FoodFilterResult.Corpse: leftCorpses++; return;
                    case FoodFilterResult.Drug: leftDrugs++; return;
                    case FoodFilterResult.BelowFloor: leftBelowFloor++; return;
                    case FoodFilterResult.Rotting: leftRotting++; return;
                    case FoodFilterResult.Rejected: leftRejected++; return;
                    case FoodFilterResult.Forbidden: leftForbidden++; return;
                }

                if (inInventory)
                {
                    if (!candidate.IngestibleNow)
                    {
                        leftNotIngestible++;
                        return;
                    }
                }
                else if (candidate is Building_NutrientPasteDispenser dispenser)
                {
                    if ((dispenser.Faction != pawn.Faction && dispenser.Faction != pawn.HostFaction)
                        || dispenser.powerComp == null || !dispenser.powerComp.PowerOn
                        || !dispenser.HasEnoughFeedstockInHoppers()
                        || !dispenser.InteractionCell.Standable(dispenser.Map)
                        || !pawn.CanReach(dispenser.InteractionCell, PathEndMode.OnCell, Danger.Some))
                    {
                        leftUnreachable++;
                        return;
                    }
                }
                else
                {
                    if (!candidate.IngestibleNow)
                    {
                        leftNotIngestible++;
                        return;
                    }

                    if (!pawn.CanReserveAndReach(candidate, PathEndMode.ClosestTouch, Danger.Some))
                    {
                        leftUnreachable++;
                        return;
                    }
                }

                candidates++;
                float mood = FoodUtility.MoodFromIngesting(pawn, candidate, def);
                int distance = inInventory ? 0 : (pawn.Position - candidate.Position).LengthHorizontalSquared;
                int tier = FoodTier(candidate, def, mood);
                if (anyThing[tier] == null
                    || mood > anyMood[tier]
                    || (mood == anyMood[tier] && distance < anyDist[tier]))
                {
                    anyThing[tier] = candidate;
                    anyDef[tier] = def;
                    anyMood[tier] = mood;
                    anyDist[tier] = distance;
                }

                if (distance > NearMealCells * NearMealCells)
                {
                    return;
                }

                if (nearThing[tier] == null
                    || mood > nearMood[tier]
                    || (mood == nearMood[tier] && distance < nearDist[tier]))
                {
                    nearThing[tier] = candidate;
                    nearDef[tier] = def;
                    nearMood[tier] = mood;
                    nearDist[tier] = distance;
                }
            }

            if (pawn.inventory?.innerContainer != null)
            {
                foreach (Thing item in pawn.inventory.innerContainer)
                {
                    Consider(item, true);
                }
            }

            foreach (Thing thing in pawn.Map.listerThings.ThingsMatching(ThingRequest.ForGroup(ThingRequestGroup.FoodSourceNotPlantOrTree)))
            {
                Consider(thing, false);
            }

            candidateCount = candidates;

            bool fellBackToBestTier = false;
            for (int t = 0; t < TierCount; t++)
            {
                if (anyThing[t] == null) { continue; }
                bestTier = t;
                if (nearThing[t] != null)
                {
                    bestThing = nearThing[t];
                    bestDef = nearDef[t];
                    bestScore = nearMood[t];
                    bestDistance = nearDist[t];
                }
                else
                {
                    bestThing = anyThing[t];
                    bestDef = anyDef[t];
                    bestScore = anyMood[t];
                    bestDistance = anyDist[t];
                    fellBackToBestTier = true;
                }
                break;
            }

            if (bestThing == null)
            {
                declineReason = candidates == 0
                    ? "no food this pawn will eat, reach or reserve"
                    : "no viable candidate scored";
                if (skipped > 0)
                {
                    declineReason += $" ({skipped} stalled target(s) skipped)";
                }
                declineReason += $" (left out: {leftCorpses} corpses, {leftDrugs} drugs, {leftBelowFloor} below floor, {leftRotting} rotting, {leftRejected} will not eat or have no food value, {leftForbidden} forbidden, {leftNotIngestible} not ingestible now, {leftUnreachable} cannot reserve or reach; {DeclineSearched(pawn)})";
                return null;
            }

            bestMoodEffect = bestScore;
            bool carried = bestThing.holdingOwner != null && bestThing.holdingOwner == pawn.inventory?.innerContainer;
            choiceNote = $"pawn at {pawn.Position}, food at {(carried ? "own inventory" : bestThing.Position.ToString())}"
                + (carried ? "" : $" ({Math.Sqrt(bestDistance):F0} cells straight-line)")
                + (fellBackToBestTier ? $", best tier on the map, none of it within {NearMealCells} cells so best mood, then nearest map-wide" : $", best tier on the map, then within {NearMealCells} cells best mood, then nearest")
                + ", tier: " + FoodTierName(bestTier);
            float nutrition = FoodUtility.GetNutrition(pawn, bestThing, bestDef);
            Job job = JobMaker.MakeJob(JobDefOf.Ingest, bestThing);
            job.count = FoodUtility.WillIngestStackCountOf(pawn, bestDef, nutrition);
            return job;
        }

        // True when the meal search would accept this carried item.
        private static bool CarriedFoodAcceptable(Pawn pawn, Thing carried)
        {
            bool desperate = pawn.needs?.food != null && pawn.needs.food.CurCategory == HungerCategory.Starving;
            FoodPreferability minPref = desperate ? FoodPreferability.DesperateOnly : FoodPreferability.RawBad;
            return FoodFilter(pawn, carried, FoodUtility.GetFinalIngestibleDef(carried), desperate, minPref) == FoodFilterResult.Ok;
        }

        // Section 28 (review 2026-10-22). The meal search both the order
        // pause and the safety net use. Differences from TryFindBestFoodJob:
        // (1) what the pawn is carrying is dropped only once a meal is found,
        // or when the carried thing is itself edible and the first search
        // found nothing (then it is searched again so the dropped meal is a
        // candidate); a carried Pawn is never dropped. (2) if the skipped
        // stalled meal was the only food, the search runs again without the
        // skip rather than leaving the pawn to starve.
        public static Job FindMealDroppingCargo(Pawn pawn, out int candidateCount, out float bestMoodEffect, out string declineReason, out string choiceNote, out string dropped, Thing skip = null)
        {
            dropped = "";

            // A warden or doctor carrying a meal to someone else: that meal
            // is never ours to drop or eat (section 28, doctoring exempt).
            JobDef curDef = pawn.jobs?.curJob?.def;
            if (curDef == JobDefOf.FeedPatient || curDef == JobDefOf.DeliverFood)
            {
                candidateCount = 0;
                bestMoodEffect = 0f;
                choiceNote = null;
                declineReason = "carrying a meal to someone else (" + curDef.defName + ")";
                return null;
            }

            Job job = TryFindBestFoodJob(pawn, out candidateCount, out bestMoodEffect, out declineReason, out choiceNote, skip);
            string retryNote = "";
            if (job == null && skip != null)
            {
                job = TryFindBestFoodJob(pawn, out candidateCount, out bestMoodEffect, out declineReason, out choiceNote);
                if (job != null)
                {
                    retryNote = "; the stalled meal was the only food, so it was tried again";
                }
            }

            Thing carried = pawn.carryTracker?.CarriedThing;
            if (carried != null && !(carried is Pawn))
            {
                if (job != null)
                {
                    dropped = SweepManager.DropCurrentJobCargo(pawn);
                }
                else if (carried.IngestibleNow && CarriedFoodAcceptable(pawn, carried))
                {
                    // the carried item is food itself; put it on the ground
                    // so the search can see it
                    dropped = SweepManager.DropCurrentJobCargo(pawn);
                    job = TryFindBestFoodJob(pawn, out candidateCount, out bestMoodEffect, out declineReason, out choiceNote);
                }
            }

            if (job != null && retryNote.Length > 0)
            {
                choiceNote += retryNote;
            }

            // cargo was put down but no meal job came of it: say so
            if (job == null && dropped.Length > 0)
            {
                declineReason += dropped;
            }

            return job;
        }

        // 2026-11-16, order B: the safety net's fallback when mood is at the
        // setting but Recreation is full. Same candidate sources and filter as
        // TryFindBestFoodJob (inventory plus the map's food list, FoodFilter,
        // reserve and reach), restricted to ready-made food with preferability
        // MealFine or better (fine and lavish meals, and modded meals ranked
        // there); never the nutrient paste dispenser. Highest mood effect
        // wins, then nearest (straight-line). Carried cargo is put down only
        // once a meal is found. Verified in lib\Assembly-CSharp.dll: with Food
        // full, WillIngestStackCountOf still returns at least 1 and
        // GetMaxAmountToPickup does not look at the need, so the Ingest job
        // can be made and taken.
        public static Job FindFineMealJob(Pawn pawn, out int candidateCount, out float bestMoodEffect, out string declineReason, out string choiceNote, out string dropped)
        {
            candidateCount = 0;
            bestMoodEffect = 0f;
            declineReason = null;
            choiceNote = null;
            dropped = "";
            if (pawn?.needs?.food == null || pawn.Map == null)
            {
                declineReason = "no food need, or not spawned on a map" + DeclineWhere(pawn);
                return null;
            }

            JobDef curDef = pawn.jobs?.curJob?.def;
            if (curDef == JobDefOf.FeedPatient || curDef == JobDefOf.DeliverFood)
            {
                declineReason = "carrying a meal to someone else (" + curDef.defName + ")";
                return null;
            }

            Thing bestThing = null;
            ThingDef bestDef = null;
            float bestMood = float.NegativeInfinity;
            int bestDist = int.MaxValue;
            int candidates = 0, leftNotFine = 0, leftFiltered = 0, leftNotIngestible = 0, leftUnreachable = 0, leftNoGain = 0;
            bool desperate = pawn.needs.food.CurCategory == HungerCategory.Starving;
            FoodPreferability minPref = desperate ? FoodPreferability.DesperateOnly : FoodPreferability.RawBad;

            void Consider(Thing candidate, bool inInventory)
            {
                ThingDef def = FoodUtility.GetFinalIngestibleDef(candidate);
                if (def == null || candidate is Building_NutrientPasteDispenser || def.ingestible == null
                    || def.ingestible.preferability < FoodPreferability.MealFine)
                {
                    leftNotFine++;
                    return;
                }

                if (FoodFilter(pawn, candidate, def, desperate, minPref) != FoodFilterResult.Ok)
                {
                    leftFiltered++;
                    return;
                }

                if (!candidate.IngestibleNow)
                {
                    leftNotIngestible++;
                    return;
                }

                if (!inInventory && !pawn.CanReserveAndReach(candidate, PathEndMode.ClosestTouch, Danger.Some))
                {
                    leftUnreachable++;
                    return;
                }

                // Mood gained now, not MoodFromIngesting: a meal thought the
                // pawn already holds does not stack (stackLimit 1) and fine and
                // lavish replace each other, so without this the pawn is sent
                // to eat again after every quiet spell while mood stays low.
                float mood = MoodGainFromIngesting(pawn, candidate, def);
                if (mood <= 0f)
                {
                    leftNoGain++;
                    return;
                }

                candidates++;
                int dist = inInventory ? 0 : (pawn.Position - candidate.Position).LengthHorizontalSquared;
                if (bestThing == null || mood > bestMood || (mood == bestMood && dist < bestDist))
                {
                    bestThing = candidate;
                    bestDef = def;
                    bestMood = mood;
                    bestDist = dist;
                }
            }

            if (pawn.inventory?.innerContainer != null)
            {
                foreach (Thing item in pawn.inventory.innerContainer)
                {
                    Consider(item, true);
                }
            }

            foreach (Thing thing in pawn.Map.listerThings.ThingsMatching(ThingRequest.ForGroup(ThingRequestGroup.FoodSourceNotPlantOrTree)))
            {
                Consider(thing, false);
            }

            candidateCount = candidates;
            if (bestThing == null)
            {
                declineReason = (candidates == 0 ? "no fine or lavish meal this pawn will eat, reach, reserve or gain mood from now" : "no viable fine meal scored")
                    + $" (left out: {leftNotFine} not fine or lavish, {leftFiltered} will not eat, forbidden or rotting, {leftNotIngestible} not ingestible now, {leftUnreachable} cannot reserve or reach, {leftNoGain} no mood gain now; {DeclineSearched(pawn)})";
                return null;
            }

            bestMoodEffect = bestMood;
            bool carriedMeal = bestThing.holdingOwner != null && bestThing.holdingOwner == pawn.inventory?.innerContainer;
            choiceNote = $"pawn at {pawn.Position}, meal at {(carriedMeal ? "own inventory" : bestThing.Position.ToString())}"
                + (carriedMeal ? "" : $" ({Math.Sqrt(bestDist):F0} cells straight-line)") + ", best mood effect then nearest";
            Thing carried = pawn.carryTracker?.CarriedThing;
            if (carried != null && !(carried is Pawn))
            {
                dropped = SweepManager.DropCurrentJobCargo(pawn);
            }

            Job job = JobMaker.MakeJob(JobDefOf.Ingest, bestThing);
            job.count = FoodUtility.WillIngestStackCountOf(pawn, bestDef, FoodUtility.GetNutrition(pawn, bestThing, bestDef));
            return job;
        }

        // FindFineMealJob's score: the mood the pawn would gain now. A thought
        // already held as a memory adds nothing (stackLimit 1), and a held
        // memory the new thought replaces (AteFineMeal and AteLavishMeal
        // replace each other) is subtracted. Verified in lib\Assembly-CSharp.dll:
        // MemoryThoughtHandler.TryGainMemory removes replaceThoughts.
        // ThoughtsFromIngesting returns a shared static list, read at once.
        private static float MoodGainFromIngesting(Pawn pawn, Thing candidate, ThingDef def)
        {
            MemoryThoughtHandler memories = pawn.needs?.mood?.thoughts?.memories;
            float gain = 0f;
            foreach (FoodUtility.ThoughtFromIngesting t in FoodUtility.ThoughtsFromIngesting(pawn, candidate, def))
            {
                ThoughtDef thought = t.thought;
                if (thought?.stages == null || thought.stages.Count == 0 || thought.stages[0] == null)
                {
                    continue;
                }

                float add = thought.stages[0].baseMoodEffect;
                if (memories != null)
                {
                    if (thought.stackLimit <= 1 && memories.GetFirstMemoryOfDef(thought) != null)
                    {
                        add = 0f;
                    }
                    else if (thought.replaceThoughts != null)
                    {
                        foreach (ThoughtDef replaced in thought.replaceThoughts)
                        {
                            if (replaced?.stages != null && replaced.stages.Count > 0 && replaced.stages[0] != null && memories.GetFirstMemoryOfDef(replaced) != null)
                            {
                                add -= replaced.stages[0].baseMoodEffect;
                            }
                        }
                    }
                }

                gain += add;
            }

            return gain;
        }
    }
}
