using System;
using DoNotBeLazy.Components;
using HarmonyLib;
using RimWorld;
using Verse;
using Logger = DoNotBeLazy.Core.Logger;

namespace DoNotBeLazy.Patches
{
    // Postfix on ThingWithComps.GetInspectString, where it is really declared:
    // Building and Building_WorkTable declare none, and the one subclass that
    // overrides it (Building_WorkTableAutonomous) calls base. Adds the "Always use"
    // line to the info box of a flagged bench. Applied by hand in its own try so a
    // failure cannot stop the other patches. The check is a type test first, so every
    // other thing returns at once. A bench type from another mod that overrides
    // GetInspectString without calling base would miss the line.
    // See dnbl-architecture.md section 76.
    public static class AlwaysUseInspectPatch
    {
        public static void TryPatch(Harmony harmony)
        {
            try
            {
                var target = AccessTools.DeclaredMethod(typeof(ThingWithComps), nameof(ThingWithComps.GetInspectString), Type.EmptyTypes);
                if (target == null)
                {
                    Logger.Warning("AlwaysUseInspectPatch: ThingWithComps.GetInspectString not found, no Always use line.");
                    return;
                }
                harmony.Patch(target, postfix: new HarmonyMethod(typeof(AlwaysUseInspectPatch), nameof(Postfix)));
                Logger.Message("AlwaysUseInspectPatch applied to ThingWithComps.GetInspectString.");
            }
            catch (Exception ex)
            {
                Logger.Warning("AlwaysUseInspectPatch failed to apply, the Always use line is off: " + ex);
            }
        }

        public static void Postfix(ThingWithComps __instance, ref string __result)
        {
            if (!(__instance is Building_WorkTable) || __instance.Map == null)
            {
                return;
            }
            try
            {
                string line = __instance.Map.GetComponent<SweepManager>()?.AlwaysUseInspectLine(__instance);
                if (line.NullOrEmpty())
                {
                    return;
                }
                __result = __result.NullOrEmpty() ? line : __result.TrimEnd('\n', '\r') + "\n" + line;
            }
            catch
            {
                // Drawn every frame: never throw, never log here.
            }
        }
    }
}
