using System;
using System.Collections.Generic;
using System.Diagnostics;
using DoNotBeLazy.Components;
using DoNotBeLazy.Core;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace DoNotBeLazy.Patches
{
    // dnbl-architecture.md section 79. Applied by hand after PatchAll.
    public static class OperationReadyPatch
    {
        // A right-click menu is re-checked while it stays open, and one patient
        // can have several waiting operations: each line is written once.
        private static readonly HashSet<string> menuLines = new HashSet<string>();
        private static Game menuLinesGame;

        public static void TryPatch(Harmony harmony)
        {
            try
            {
                // Vanilla Bill_Medical.ShouldDoNow is only "not suspended". Every
                // bed, rescue, doctor and alert check for surgery reads it.
                harmony.Patch(AccessTools.DeclaredMethod(typeof(Bill_Medical), "ShouldDoNow"),
                    postfix: new HarmonyMethod(typeof(OperationReadyPatch), nameof(ShouldDoNowPostfix)));
                Logger.Always("Operation wait: Bill_Medical.ShouldDoNow patched.");
            }
            catch (Exception e)
            {
                Verse.Log.Warning("[DoNotBeLazy] Operation wait: ShouldDoNow patch failed: " + e);
                return;
            }

            try
            {
                // The bill's status line in the Bills tab. Bill_Medical does not
                // declare StatusString, so the getter patched is Bill's own and
                // the postfix leaves every other kind of bill alone.
                harmony.Patch(AccessTools.DeclaredPropertyGetter(typeof(Bill), "StatusString"),
                    postfix: new HarmonyMethod(typeof(OperationReadyPatch), nameof(StatusStringPostfix)));
                Logger.Always("Operation wait: Bill.StatusString patched.");
            }
            catch (Exception e)
            {
                Verse.Log.Warning("[DoNotBeLazy] Operation wait: status line patch failed: " + e);
            }
        }

        public static void ShouldDoNowPostfix(Bill_Medical __instance, ref bool __result)
        {
            if (!__result)
            {
                return;
            }

            try
            {
                var entry = OperationReadiness.Waiting(__instance);
                if (entry != null)
                {
                    __result = FloatMenuMakerMap.makingFor != null && MenuAnswer(__instance, entry);
                }
            }
            catch (Exception e)
            {
                OperationReadiness.LogException(e);
            }
        }

        // While a right-click menu is built the doctor's bill giver must show
        // the operation greyed with its reason. WorkGiver_DoBill.ShouldSkip
        // has to see "true" or the whole option is skipped. JobOnThing and
        // StartOrResumeBillJob see "false", and the reason set here is what
        // the menu prints. Every other caller gets "false" and no reason, so
        // the text stays off other options.
        private static bool MenuAnswer(Bill_Medical bill, OperationReadiness.Entry entry)
        {
            var trace = new StackTrace();
            for (int i = 0; i < trace.FrameCount; i++)
            {
                var method = Harmony.GetOriginalMethodFromStackframe(trace.GetFrame(i));
                if (method == null)
                {
                    continue;
                }

                string name = method.DeclaringType?.Name + "." + method.Name;
                if (!name.Contains("WorkGiver_DoBill"))
                {
                    continue;
                }

                if (name.Contains("ShouldSkip"))
                {
                    return true;
                }

                if (name.Contains("JobOnThing") || name.Contains("StartOrResumeBillJob"))
                {
                    JobFailReason.Is("waiting for " + entry.missing, bill.LabelCap);
                    string line = $"OPERATION-MENU: {entry.patient.LabelShort}: {bill.LabelCap} shown greyed to {FloatMenuMakerMap.makingFor.LabelShort} - waiting for {entry.missing}";
                    if (menuLinesGame != Current.Game)
                    {
                        menuLinesGame = Current.Game;
                        menuLines.Clear();
                    }

                    if (menuLines.Add(FloatMenuMakerMap.makingFor.thingIDNumber + "|" + entry.id + "|" + entry.missing))
                    {
                        Logger.Always(line);
                    }
                }

                return false;
            }

            return false;
        }

        public static void StatusStringPostfix(Bill __instance, ref string __result)
        {
            if (!(__instance is Bill_Medical bill) || bill.suspended)
            {
                return;
            }

            try
            {
                var entry = OperationReadiness.Waiting(bill);
                if (entry != null)
                {
                    __result = "waiting for " + entry.missing;
                }
            }
            catch (Exception e)
            {
                OperationReadiness.LogException(e);
            }
        }
    }
}
