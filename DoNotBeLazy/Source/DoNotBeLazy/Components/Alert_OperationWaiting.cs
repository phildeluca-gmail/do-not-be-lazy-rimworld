using System.Collections.Generic;
using System.Text;
using RimWorld;
using Verse;

namespace DoNotBeLazy.Components
{
    // "Operation waiting for <part>" (Q218.6-B). The game builds one instance
    // of every Alert subclass by itself, so no patch is needed.
    public class Alert_OperationWaiting : Alert
    {
        private readonly List<OperationReadiness.Entry> waiting = new List<OperationReadiness.Entry>();
        private readonly List<Pawn> culprits = new List<Pawn>();

        public override AlertReport GetReport()
        {
            OperationReadiness.CollectWaiting(waiting);
            waiting.RemoveAll(entry => entry.doctorAsleep);
            culprits.Clear();
            foreach (var entry in waiting)
            {
                if (!culprits.Contains(entry.patient))
                {
                    culprits.Add(entry.patient);
                }
            }

            return AlertReport.CulpritsAre(culprits);
        }

        public override string GetLabel()
        {
            var items = new List<string>();
            foreach (var entry in waiting)
            {
                foreach (var item in entry.missing.Split(new[] { ", " }, System.StringSplitOptions.None))
                {
                    if (!items.Contains(item))
                    {
                        items.Add(item);
                    }
                }
            }

            return "Operation waiting for " + string.Join(", ", items.ToArray());
        }

        public override TaggedString GetExplanation()
        {
            var text = new StringBuilder("These operations are waiting. The patients go about normally until then.\n");
            foreach (var entry in waiting)
            {
                text.Append("\n  - " + entry.patient.LabelShort + ": " + entry.bill.LabelCap + " - waiting for " + entry.missing);
            }

            return text.ToString();
        }
    }
}
