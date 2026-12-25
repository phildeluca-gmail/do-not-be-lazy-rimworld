using HarmonyLib;
using UnityEngine;
using Verse;

namespace DoNotBeLazy.Core
{
    // Mod entry point. RimWorld constructs one instance of this per load,
    // passing the ModContentPack. Applies Harmony patches and hosts the
    // in-game settings UI (Options > Mod Settings > Do Not Be Lazy).
    public class DoNotBeLazyMod : Mod
    {
        public const string HarmonyId = "phildeluca.donotbelazy";

        public static DoNotBeLazySettings Settings;

        public DoNotBeLazyMod(ModContentPack content) : base(content)
        {
            Settings = GetSettings<DoNotBeLazySettings>();

            var harmony = new Harmony(HarmonyId);
            harmony.PatchAll();

            // By hand, after PatchAll, because PatchAll cannot resolve a
            // type this assembly does not reference. No-op unless Vehicle
            // Framework is installed - see Patches/VehicleMenuPatch.
            Patches.VehicleMenuPatch.TryPatch(harmony);

            // Same reason, for Use Bedrolls. No-op unless that mod is
            // installed - see Patches/BedrollLoopPatch.
            Patches.BedrollLoopPatch.TryPatch(harmony);

            // dnbl-architecture.md section 76; hand-applied in its own try.
            Patches.AlwaysUseInspectPatch.TryPatch(harmony);

            // dnbl-architecture.md section 79; hand-applied, logs its own lines.
            Patches.OperationReadyPatch.TryPatch(harmony);

            Logger.Message("Harmony patches applied.");

            // Kill switch state, once at load - dnbl-architecture.md
            // section 18. Answers "was stuff-first hauling even on?" from
            // the log without asking the player, the same reason
            // verboseLogging's own no-op history is called out in section 4
            // of the coding guide.
            // LOCKED (dnbl H4) - passed 5x in play 2026-10-10; do not change without the user's explicit order.
            Logger.Message($"Stuff-first hauling: {(Settings.stuffFirstHauling ? "on" : "off")}; too-full threshold {Settings.tooFullThreshold:P0}.");
        }

        public override void DoSettingsWindowContents(Rect inRect)
        {
            Settings.DoWindowContents(inRect);
        }

        public override string SettingsCategory()
        {
            return "Ketjak's Do Not Be Lazy";
        }
    }
}
