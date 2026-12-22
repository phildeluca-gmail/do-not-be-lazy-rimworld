using System.Collections.Generic;
using RimWorld;
using Verse;

namespace DoNotBeLazy.Components
{
    // The "Always use" line of the bench info box (dnbl-architecture.md section 76).
    // Own file so it stays apart from SweepManager.AlwaysUse.cs. Drawn every frame:
    // reads stored state only, no pawn scan, no search, no logging.
    public partial class SweepManager
    {
        // Null when the flag is off, and null while a pawn holds the bench (current or queued
        // bench order, the same test BenchServed uses, without its side effects): order of
        // 2026-12-21, vanilla shows who reserves it. Else "Always use: nobody assigned" plus
        // the stored reason.
        public string AlwaysUseInspectLine(Thing bench)
        {
            if (!IsAlwaysUse(bench))
            {
                return null;
            }
            foreach (KeyValuePair<Pawn, SweepOrder> kv in activeSweeps)
            {
                if (kv.Value.WorkstationTarget == bench && AlwaysUseWorkerPresent(kv.Key))
                {
                    return null;
                }
            }
            foreach (KeyValuePair<Pawn, List<SweepOrder>> kv in queuedOrders)
            {
                if (AlwaysUseWorkerPresent(kv.Key) && kv.Value.Exists(o => o.WorkstationTarget == bench))
                {
                    return null;
                }
            }
            if (alwaysUseReason.TryGetValue(bench, out string reason) && !reason.NullOrEmpty())
            {
                return "Always use: nobody assigned (" + reason + ")";
            }
            return "Always use: nobody assigned";
        }
    }
}
