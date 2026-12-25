using System;
using System.Collections.Generic;
using System.Reflection;
using DoNotBeLazy.Core;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace DoNotBeLazy.Components
{
    // Can a scheduled operation be done right now? dnbl-architecture.md
    // section 79 (Q218). One pass per map, at most every RefreshTicks, gives
    // each surgery bill an answer; Bill_Medical.ShouldDoNow then only looks it
    // up. Not a MapComponent on purpose: nothing here is saved.
    public static class OperationReadiness
    {
        private const int RefreshTicks = 250;

        public class Entry
        {
            public Bill_Medical bill;
            public Pawn patient;
            public Map map;
            public int id;
            public bool waiting;
            public string missing;      // "bionic leg, medicine"
            public Entry heldBy;        // the earlier-ordered bill that has the stock
            public bool doctorAsleep;   // only a doctor asleep or not yet up is missing: no alert (Q218.10-B)
        }

        private class MapState
        {
            public int tick;
            public bool failed;         // the last pass threw: "doable" until the next one
            public Dictionary<int, Entry> entries = new Dictionary<int, Entry>();
        }

        // What player pawns hold in their hands on the map of the current pass.
        // Packs are left out: a doctor cannot use what stays there, and
        // ItemLedger does not record whether a pack stack is bound for storage.
        private static readonly List<Thing> carried = new List<Thing>();

        private static readonly Dictionary<Map, MapState> states = new Dictionary<Map, MapState>();

        // Bills already logged as waiting, so each wait is logged once.
        private static readonly Dictionary<int, Entry> logged = new Dictionary<int, Entry>();

        private static Game game;
        private static bool computing;
        private static bool exceptionLogged;
        private static AccessTools.FieldRef<Bill, int> loadIdRef;
        private static bool loadIdRefTried;

        // The entry of a waiting bill, or null when the operation can be done
        // (or cannot be judged: patient not spawned, game not running).
        public static Entry Waiting(Bill_Medical bill)
        {
            if (computing || Current.ProgramState != ProgramState.Playing)
            {
                return null;
            }

            var patient = bill.billStack?.billGiver as Pawn;
            if (patient == null || !patient.Spawned)
            {
                return null;
            }

            int id = LoadId(bill);
            var state = Refresh(patient.Map, false);
            if (state.failed)
            {
                return null;
            }

            if (!state.entries.TryGetValue(id, out var entry))
            {
                // Added or unsuspended since the last pass.
                state = Refresh(patient.Map, true);
                if (!state.entries.TryGetValue(id, out entry))
                {
                    state.entries[id] = new Entry { bill = bill, patient = patient, map = patient.Map, id = id };
                    return null;
                }
            }

            return entry.waiting ? entry : null;
        }

        // Every waiting operation on every map, for the alert.
        public static void CollectWaiting(List<Entry> into)
        {
            into.Clear();
            if (Current.ProgramState != ProgramState.Playing)
            {
                return;
            }

            var maps = Find.Maps;
            for (int i = 0; i < maps.Count; i++)
            {
                foreach (var entry in Refresh(maps[i], false).entries.Values)
                {
                    if (entry.waiting && !entry.bill.deleted && !entry.bill.suspended
                        && entry.patient.Spawned && entry.patient.Map == maps[i])
                    {
                        into.Add(entry);
                    }
                }
            }

            into.Sort((a, b) => a.id.CompareTo(b.id));
        }

        private static MapState Refresh(Map map, bool force)
        {
            if (game != Current.Game)
            {
                game = Current.Game;
                states.Clear();
                logged.Clear();
            }

            int now = Find.TickManager.TicksGame;
            if (!states.TryGetValue(map, out var state))
            {
                state = new MapState();
                states[map] = state;
            }
            else if (!force && now - state.tick < RefreshTicks)
            {
                return state;
            }

            state.tick = now;
            state.failed = false;
            computing = true;
            try
            {
                Compute(map, state);
                LogChanges(map, state);
            }
            catch (Exception e)
            {
                // A false "missing" would strand a patient; no entry means vanilla.
                state.entries.Clear();
                state.failed = true;
                LogException(e);
            }
            finally
            {
                computing = false;
            }

            return state;
        }

        private static void Compute(Map map, MapState state)
        {
            state.entries.Clear();

            var bills = new List<Entry>();
            var pawns = map.mapPawns.AllPawnsSpawned;
            for (int i = 0; i < pawns.Count; i++)
            {
                var stack = pawns[i].health?.surgeryBills;
                if (stack == null)
                {
                    continue;
                }

                for (int j = 0; j < stack.Count; j++)
                {
                    if (stack[j] is Bill_Medical bill && !bill.suspended)
                    {
                        bills.Add(new Entry { bill = bill, patient = pawns[i], map = map, id = LoadId(bill) });
                    }
                }
            }

            if (bills.Count == 0)
            {
                return;
            }

            // First-ordered first: loadID rises with every bill created.
            bills.Sort((a, b) => a.id.CompareTo(b.id));

            // Player faction includes slaves. The doctor states are the ones of
            // WorkGiver_PatientGoToBedTreatment.AnyAvailableDoctorFor: drafted
            // or busy counts as present.
            var doctors = new List<Pawn>();
            var asleep = new List<Pawn>();   // would be doctors if awake
            var underWay = new Dictionary<Bill, Pawn>();
            var players = map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer);
            carried.Clear();
            for (int i = 0; i < players.Count; i++)
            {
                var p = players[i];
                // Stock being hauled has not gone anywhere.
                if (p.carryTracker?.CarriedThing != null)
                {
                    carried.Add(p.carryTracker.CarriedThing);
                }

                if (p.CurJob?.bill != null)
                {
                    underWay[p.CurJob.bill] = p;
                }

                if ((p.RaceProps.Humanlike || p.IsColonyMechPlayerControlled) && !p.Downed
                    && !p.InMentalState && !p.IsPrisoner && p.workSettings != null && p.workSettings.EverWork
                    && p.workSettings.WorkIsActive(WorkTypeDefOf.Doctor)
                    && p.health.capacities.CapableOf(PawnCapacityDefOf.Manipulation))
                {
                    if (p.Awake() && !p.InBed())
                    {
                        doctors.Add(p);
                    }
                    // Asleep, or just woken and still in bed, counts as asleep;
                    // in bed for medical rest is another reason, which getting
                    // up does not end.
                    else if (!HealthAIUtility.ShouldSeekMedicalRest(p))
                    {
                        asleep.Add(p);
                    }
                }
            }

            // Stock already spoken for, by def.
            var used = new Dictionary<ThingDef, int>();

            // Operations under way are never released, and what their doctor
            // is still fetching or has put down is not stock for anyone else.
            for (int i = 0; i < bills.Count; i++)
            {
                if (underWay.TryGetValue(bills[i].bill, out var doctor))
                {
                    state.entries[bills[i].id] = bills[i];
                    UseJobStock(doctor.CurJob, used);
                    var held = doctor.carryTracker?.CarriedThing;
                    if (held != null)
                    {
                        Use(used, held.def, held.stackCount);
                    }
                }
            }

            var takenBy = new Dictionary<ThingDef, Entry>();
            for (int i = 0; i < bills.Count; i++)
            {
                var entry = bills[i];
                if (state.entries.ContainsKey(entry.id))
                {
                    continue;
                }

                state.entries[entry.id] = entry;
                try
                {
                    Judge(map, entry, doctors, asleep, used, takenBy);
                }
                catch (Exception e)
                {
                    entry.waiting = false;
                    LogException(e);
                }
            }
        }

        private static void Judge(Map map, Entry entry, List<Pawn> doctors, List<Pawn> asleep, Dictionary<ThingDef, int> used, Dictionary<ThingDef, Entry> takenBy)
        {
            var bill = entry.bill;
            var recipe = bill.recipe;
            var missing = new List<string>();
            var take = new Dictionary<ThingDef, int>();
            bool shortOfStock = false;
            Entry holder = null;
            bool heldOnly = true;

            // Mixed-ingredient recipes and xenogerms are not read: taken as present.
            if (!recipe.allowMixingIngredients && bill.xenogerm == null)
            {
                var care = WorkGiver_DoBill.GetMedicalCareCategory(entry.patient);
                for (int i = 0; i < recipe.ingredients.Count; i++)
                {
                    var ingredient = recipe.ingredients[i];
                    bool found = false;
                    Entry ingredientHolder = null;
                    bool careForbids = false;
                    foreach (var def in ingredient.filter.AllowedThingDefs)
                    {
                        int need = recipe.ignoreIngredientCountTakeEntireStacks ? 1 : ingredient.CountRequiredOfFor(def, recipe, bill);
                        if (need < 1)
                        {
                            // A count of 0 with a base count above 0 (blood
                            // transfusion with no hemogen packs) means none
                            // are in stock, not that none are needed.
                            if (recipe.Worker.GetIngredientCount(ingredient, bill) <= 0f && ingredient.GetBaseCount() <= 0f)
                            {
                                found = true;   // the recipe does not need it
                                break;
                            }

                            need = 1;
                        }

                        if (def.IsMedicine && !care.AllowsMedicine(def))
                        {
                            used.TryGetValue(def, out int claimed);
                            careForbids |= Stock(map, bill, ingredient, def) - claimed >= need;
                            continue;
                        }

                        int stock = Stock(map, bill, ingredient, def);
                        used.TryGetValue(def, out int spoken);
                        take.TryGetValue(def, out int mine);
                        if (stock - spoken - mine >= need)
                        {
                            take[def] = mine + need;
                            found = true;
                            break;
                        }

                        if (stock >= need && takenBy.TryGetValue(def, out var earlier))
                        {
                            ingredientHolder = earlier;
                        }
                    }

                    if (!found)
                    {
                        shortOfStock = true;
                        missing.Add(careForbids && ingredientHolder == null ? "medicine (care setting forbids it)" : Name(ingredient));
                        if (ingredientHolder == null)
                        {
                            heldOnly = false;
                        }
                        else
                        {
                            holder = ingredientHolder;
                        }
                    }
                }
            }

            if (bill.uniqueRequiredIngredients != null)
            {
                foreach (var thing in bill.uniqueRequiredIngredients)
                {
                    if (thing.DestroyedOrNull() || thing.MapHeld != map || thing.IsForbidden(Faction.OfPlayer))
                    {
                        missing.Add(thing == null ? "chosen item" : thing.LabelNoCount);
                        heldOnly = false;
                    }
                }
            }

            if (!HasDoctor(entry, doctors))
            {
                entry.doctorAsleep = missing.Count == 0 && HasDoctor(entry, asleep);
                missing.Add(DoctorName(recipe, bill));
                heldOnly = false;
            }

            if (missing.Count > 0)
            {
                // A bill short on anything takes nothing, so a later one may
                // use the shared part or medicine (Q218.4-A).
                entry.waiting = true;
                entry.missing = string.Join(", ", missing.ToArray());
                entry.heldBy = shortOfStock && heldOnly ? holder : null;
                return;
            }

            foreach (var pair in take)
            {
                used.TryGetValue(pair.Key, out int spoken);
                used[pair.Key] = spoken + pair.Value;
                takenBy[pair.Key] = entry;
            }
        }

        // Spawned or in a player pawn's hands, allowed to the player and by the bill; reserved ones count.
        private static int Stock(Map map, Bill_Medical bill, IngredientCount ingredient, ThingDef def)
        {
            if (!ingredient.IsFixedIngredient && !bill.ingredientFilter.Allows(def))
            {
                return 0;
            }

            int count = 0;
            var things = map.listerThings.ThingsOfDef(def);
            for (int i = 0; i < things.Count; i++)
            {
                var thing = things[i];
                if (!thing.IsForbidden(Faction.OfPlayer) && ingredient.filter.Allows(thing) && bill.IsFixedOrAllowedIngredient(thing))
                {
                    count += thing.stackCount;
                }
            }

            for (int i = 0; i < carried.Count; i++)
            {
                var thing = carried[i];
                if (thing.def == def && !thing.IsForbidden(Faction.OfPlayer) && ingredient.filter.Allows(thing) && bill.IsFixedOrAllowedIngredient(thing))
                {
                    count += thing.stackCount;
                }
            }

            return count;
        }

        // A DoBill job keeps what it still has to fetch in targetQueueB (and the
        // one being fetched in targetB), and what it has put down in placedThings.
        // What the doctor carries for it is taken out by the caller.
        private static void UseJobStock(Job job, Dictionary<ThingDef, int> used)
        {
            var seen = new HashSet<Thing>();
            if (job.placedThings != null)
            {
                foreach (var placed in job.placedThings)
                {
                    if (placed.thing != null && placed.thing.Spawned && seen.Add(placed.thing))
                    {
                        Use(used, placed.thing.def, placed.Count);
                    }
                }
            }

            if (job.targetQueueB != null)
            {
                for (int i = 0; i < job.targetQueueB.Count; i++)
                {
                    var thing = job.targetQueueB[i].Thing;
                    if (thing != null && thing.Spawned && seen.Add(thing))
                    {
                        Use(used, thing.def, job.countQueue != null && i < job.countQueue.Count ? job.countQueue[i] : thing.stackCount);
                    }
                }
            }

            var current = job.targetB.Thing;
            if (current != null && current.Spawned && current.def.category == ThingCategory.Item && seen.Add(current))
            {
                Use(used, current.def, Math.Min(Math.Max(job.count, 1), current.stackCount));
            }
        }

        private static void Use(Dictionary<ThingDef, int> used, ThingDef def, int count)
        {
            used.TryGetValue(def, out int spoken);
            used[def] = spoken + count;
        }

        // 218.1-A: a doctor without the skill counts as no doctor.
        private static bool HasDoctor(Entry entry, List<Pawn> doctors)
        {
            var recipe = entry.bill.recipe;
            int minimum = SurgeryMinimum(recipe);
            for (int i = 0; i < doctors.Count; i++)
            {
                var d = doctors[i];
                if (d == entry.patient || !recipe.PawnSatisfiesSkillRequirements(d) || BelowSurgeryMinimum(d, minimum))
                {
                    continue;
                }

                if (recipe.workSkill != null && (d.skills != null || d.IsColonyMech))
                {
                    int level = d.skills != null ? d.skills.GetSkill(recipe.workSkill).Level : d.RaceProps.mechFixedSkillLevel;
                    if (level < entry.bill.allowedSkillRange.min)
                    {
                        continue;
                    }
                }

                if (d.CanReach(entry.patient, PathEndMode.Touch, Danger.Deadly))
                {
                    return true;
                }
            }

            return false;
        }

        private static string DoctorName(RecipeDef recipe, Bill_Medical bill)
        {
            var levels = new Dictionary<SkillDef, int>();
            if (recipe.skillRequirements != null)
            {
                foreach (var requirement in recipe.skillRequirements)
                {
                    AtLeast(levels, requirement.skill, requirement.minLevel);
                }
            }

            if (recipe.workSkill != null)
            {
                AtLeast(levels, recipe.workSkill, bill.allowedSkillRange.min);
            }

            AtLeast(levels, SkillDefOf.Medicine, SurgeryMinimum(recipe));

            var needs = new List<string>();
            foreach (var pair in levels)
            {
                needs.Add(pair.Key.skillLabel.CapitalizeFirst() + " " + pair.Value);
            }

            return needs.Count == 0 ? "doctor" : "doctor (" + string.Join(", ", needs.ToArray()) + ")";
        }

        private static void AtLeast(Dictionary<SkillDef, int> levels, SkillDef skill, int level)
        {
            levels.TryGetValue(skill, out int old);
            if (level > old)
            {
                levels[skill] = level;
            }
        }

        // Interface Improvements' "minimum surgery skill", optional and read by
        // reflection. Its own refusal is in Bill_Medical.PawnAllowedToStartAnew,
        // which is not called here: it raises ideology events and logs.
        private static bool surgeryMinimumResolved;
        private static FieldInfo iiSettings;
        private static FieldInfo iiMinimum;
        private static FieldInfo iiHooked;
        private static MethodInfo iiIsExempt;

        private static int SurgeryMinimum(RecipeDef recipe)
        {
            if (!surgeryMinimumResolved)
            {
                surgeryMinimumResolved = true;
                var mod = AccessTools.TypeByName("InterfaceChanges.Core.InterfaceChangesMod");
                var patch = AccessTools.TypeByName("InterfaceChanges.Patches.MinSurgerySkillPatch");
                if (mod != null && patch != null)
                {
                    iiSettings = AccessTools.Field(mod, "Settings");
                    iiMinimum = iiSettings == null ? null : AccessTools.Field(iiSettings.FieldType, "minSurgerySkill");
                    iiHooked = AccessTools.Field(patch, "hooked");
                    iiIsExempt = AccessTools.Method(patch, "IsExempt", new[] { typeof(RecipeDef) });
                    if (iiMinimum == null || iiHooked == null || iiIsExempt == null)
                    {
                        iiMinimum = null;
                        Verse.Log.Warning("[DoNotBeLazy] Operation wait: Interface Improvements' minimum surgery skill could not be read; it is not applied.");
                    }
                }
            }

            if (iiMinimum == null || !(bool)iiHooked.GetValue(null))
            {
                return 0;
            }

            var settings = iiSettings.GetValue(null);
            if (settings == null || (bool)iiIsExempt.Invoke(null, new object[] { recipe }))
            {
                return 0;
            }

            return (int)iiMinimum.GetValue(settings);
        }

        // As that mod compares it: a pawn with no skills who is not a mech is not refused.
        private static bool BelowSurgeryMinimum(Pawn pawn, int minimum)
        {
            if (minimum <= 0 || (pawn.skills == null && !pawn.IsColonyMech))
            {
                return false;
            }

            int level = pawn.skills != null ? pawn.skills.GetSkill(SkillDefOf.Medicine).Level : pawn.RaceProps.mechFixedSkillLevel;
            return level < minimum;
        }

        private static string Name(IngredientCount ingredient)
        {
            if (ingredient.IsFixedIngredient)
            {
                return ingredient.FixedIngredient.label;
            }

            foreach (var def in ingredient.filter.AllowedThingDefs)
            {
                if (def.IsMedicine)
                {
                    return "medicine";
                }
            }

            return ingredient.filter.Summary;
        }

        private static void LogChanges(Map map, MapState state)
        {
            foreach (var entry in state.entries.Values)
            {
                bool was = logged.TryGetValue(entry.id, out var before);
                if (entry.waiting)
                {
                    // Said again when the alert starts or stops applying.
                    if (!was || before.doctorAsleep != entry.doctorAsleep)
                    {
                        string asleepText = entry.doctorAsleep ? " (only a sleeping doctor is missing, no alert)" : "";
                        Logger.Always(entry.heldBy == null
                            ? $"OPERATION-WAIT: {Describe(entry)} waits - {entry.missing} missing; pawn goes about normally{asleepText}"
                            : $"OPERATION-HELD: {Describe(entry)} waits for the earlier-ordered {entry.heldBy.patient.LabelShort}: {entry.heldBy.bill.LabelCap} - {entry.missing}");
                    }

                    logged[entry.id] = entry;
                }
                else if (was)
                {
                    Logger.Always($"OPERATION-READY: {Describe(entry)} can be done again - was waiting for {logged[entry.id].missing}");
                    logged.Remove(entry.id);
                }
            }

            foreach (var key in new List<Map>(states.Keys))
            {
                if (!Find.Maps.Contains(key))
                {
                    states.Remove(key);
                }
            }

            List<Entry> ended = null;
            foreach (var old in logged.Values)
            {
                bool gone = !Find.Maps.Contains(old.map);
                if (gone || (old.map == map && !state.entries.ContainsKey(old.id)))
                {
                    (ended ?? (ended = new List<Entry>())).Add(old);
                }
            }

            if (ended == null)
            {
                return;
            }

            foreach (var old in ended)
            {
                string why = old.bill.deleted ? "bill deleted"
                    : old.patient.Dead ? "pawn died"
                    : !old.patient.Spawned || old.patient.Map != old.map ? "pawn left the map"
                    : old.bill.suspended ? "bill suspended"
                    : "bill no longer listed";
                Logger.Always($"OPERATION-END: {Describe(old)} no longer waiting - {why}");
                logged.Remove(old.id);
            }
        }

        // The label of a bill whose stack lost its pawn can throw.
        private static string Describe(Entry entry)
        {
            return $"{entry.patient.LabelShort} on {entry.map}: {entry.bill.recipe.label} (Bill {entry.id})";
        }

        private static int LoadId(Bill bill)
        {
            if (!loadIdRefTried)
            {
                loadIdRefTried = true;
                try
                {
                    loadIdRef = AccessTools.FieldRefAccess<Bill, int>("loadID");
                }
                catch (Exception e)
                {
                    LogException(e);
                }
            }

            if (loadIdRef != null)
            {
                return loadIdRef(bill);
            }

            string unique = bill.GetUniqueLoadID();
            return int.Parse(unique.Substring(unique.LastIndexOf('_') + 1));
        }

        public static void LogException(Exception e)
        {
            if (exceptionLogged)
            {
                return;
            }

            exceptionLogged = true;
            Verse.Log.Warning("[DoNotBeLazy] Operation check failed, taken as doable (logged once): " + e);
        }
    }
}
