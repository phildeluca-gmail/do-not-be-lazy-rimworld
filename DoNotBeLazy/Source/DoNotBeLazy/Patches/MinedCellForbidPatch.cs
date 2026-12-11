using System;
using DoNotBeLazy.Core;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace DoNotBeLazy.Patches
{
    // dnbl-architecture.md section 65 (Q64, ordered 2026-12-10). Prefix on
    // ForbidUtility.SetForbidden. Vanilla JobDriver_Mine, when a pawn that is
    // not the player's finishes a cell, forbids every thing on it (inside a
    // toil lambda, which cannot be patched by name). That also forbids the
    // player's blueprints and frames there. This prefix skips the forbid for
    // player-owned Blueprint and Frame things when a non-player pawn is on a
    // mining job (current driver is JobDriver_Mine, so a modded JobDef on
    // the same driver counts) targeting that cell, and writes one line.
    // Everything else is left to vanilla. Verified 2026-12-10: the forbid
    // runs after DestroyMined while the miner's job is still current, and
    // Thing.DeSpawn never resets positionInt, so targetA.Cell (PositionHeld)
    // is still the mined cell.
    [HarmonyPatch(typeof(ForbidUtility), nameof(ForbidUtility.SetForbidden))]
    internal static class MinedCellForbidPatch
    {
        private static bool errorLogged;

        private static bool Prefix(Thing t, bool value)
        {
            try
            {
                if (!value || t == null || !(t is Blueprint || t is Frame) || t.Faction != Faction.OfPlayer) return true;
                Map map = t.Map;
                if (map == null) return true;
                IntVec3 cell = t.Position;
                var pawns = map.mapPawns.AllPawnsSpawned;
                for (int i = 0; i < pawns.Count; i++)
                {
                    Pawn p = pawns[i];
                    Job job = p.jobs?.curJob;
                    if (job == null || !(p.jobs.curDriver is JobDriver_Mine) || p.Faction == Faction.OfPlayer) continue;
                    if (job.targetA.Cell != cell) continue;
                    if (LogFile.Available)
                    {
                        LogFile.Write("FBD ", "Kept unforbidden: " + t.LabelCap + " (" + t.ThingID + ") at " + cell
                            + ", mined by " + p.LabelShort + " (faction " + (p.Faction != null ? p.Faction.Name : "none")
                            + "), tick " + Find.TickManager.TicksGame);
                    }
                    return false;
                }
            }
            catch (Exception e)
            {
                // Once per session: this prefix sits on a hot path.
                if (!errorLogged)
                {
                    errorLogged = true;
                    Verse.Log.Warning("[DoNotBeLazy] MinedCellForbidPatch threw " + e.GetType().Name + ": " + e.Message + " (logged once; vanilla forbid ran)");
                }
            }
            return true;
        }
    }
}
