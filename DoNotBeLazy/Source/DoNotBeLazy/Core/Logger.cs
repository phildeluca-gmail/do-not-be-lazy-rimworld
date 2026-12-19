namespace DoNotBeLazy.Core
{
    // Named Logger (not Log) to avoid colliding with Verse.Log when both
    // namespaces are in scope.
    //
    // VerboseLogging is driven by the settings checkbox - set from
    // DoNotBeLazySettings on both ExposeData (load) and the toggle itself.
    // It sat hardcoded false from Phase 1 until 2026-08-16, which silently
    // made every Logger.Message call in the mod a no-op: several live
    // playtest logs showed zero DoNotBeLazy lines and were read as "nothing
    // fired" when the truth was "nothing could be printed".
    //
    // **Changed 2026-09-06: Message and Diag no longer touch Verse.Log at
    // all.** They write to this mod's own file - see Core/LogFile for the
    // reason, which is that `Verse.Log` silences the WHOLE GAME after 1000
    // messages and this mod is far and away the noisiest thing here. A
    // 3629-target CleanFilth sweep can no longer cost RimWorld its log.
    //
    // **The standing rule is unchanged and still applies.** "A log line that
    // can fire per target, per def or per click is a defect until proved
    // otherwise" was never really about the cap - it is about a trace nobody
    // can read. Writing 964 useless lines to our own file instead of
    // RimWorld's makes them cheaper, not useful.
    public static class Logger
    {
        public static bool VerboseLogging = false;

        // Separate switch from VerboseLogging on purpose - job-pipeline
        // diagnostics and the sweep trace answer different questions and
        // you rarely want both walls of text at once.
        public static bool JobDiagnostics = false;

        private const string Prefix = "[DoNotBeLazy] ";

        public static void Message(string text)
        {
            if (!VerboseLogging)
            {
                return;
            }

            if (LogFile.Available)
            {
                LogFile.Write("MSG ", text);
                return;
            }

            // The file could not be opened. Better to spend the cap than to
            // hand back an empty verbose session.
            Verse.Log.Message(Prefix + text);
        }

        // The exact input behind an order, ordered 2026-10-02: mouse button,
        // every modifier held, the event type the state was read from, and
        // the key bound to QueueOrder when it is not plain Shift. Read from
        // Event.current, so it only means something when called while the
        // click's own GUI event is live - a float menu option's action runs
        // synchronously inside it, a gizmo's action likewise. The event type
        // is part of the text so a wrong read is visible in the log.
        public static string Keys()
        {
            UnityEngine.Event e = UnityEngine.Event.current;
            if (e == null)
            {
                return "keys: no GUI event (not read inside a click)";
            }

            // Button and modifiers are read whatever the event type is.
            // By the time a float menu option's or a gizmo's action runs
            // the click event has been consumed (type Used, fixed
            // 2026-10-02 after the first version, which keyed off isMouse,
            // logged "no mouse button + no modifier" for every order).
            // Event.Use only changes the type; the button and modifier
            // fields are left in place.
            string button = e.type == UnityEngine.EventType.MouseDown || e.type == UnityEngine.EventType.MouseUp || e.type == UnityEngine.EventType.Used
                ? (e.button == 0 ? "left-click" : e.button == 1 ? "right-click" : e.button == 2 ? "middle-click" : "mouse button " + e.button)
                : "no mouse button";
            var mods = new System.Collections.Generic.List<string>();
            if (e.shift) mods.Add("Shift");
            if (e.control) mods.Add("Ctrl");
            if (e.alt) mods.Add("Alt");
            if (e.command) mods.Add("Cmd");

            string text = "keys: " + button + (mods.Count == 0 ? " + no modifier" : " + " + string.Join(" + ", mods.ToArray()))
                + " (event " + e.type + ")";

            var queueKey = RimWorld.KeyBindingDefOf.QueueOrder;
            if (Verse.KeyPrefs.KeyPrefsData.keyPrefs.TryGetValue(queueKey, out var binding))
            {
                bool plainShift = binding.keyBindingA == UnityEngine.KeyCode.LeftShift && binding.keyBindingB == UnityEngine.KeyCode.RightShift;
                if (!plainShift)
                {
                    text += "; QueueOrder is bound to " + binding.keyBindingA + "/" + binding.keyBindingB;
                }
            }

            text += "; QueueOrder key physically down: " + queueKey.IsDown;
            return text;
        }

        // Always-on, same "MSG " level as Message but never gated by VerboseLogging.
        // For the single per-game-load line the log watcher depends on.
        public static void Always(string text)
        {
            if (LogFile.Available)
            {
                LogFile.Write("MSG ", text);
                return;
            }

            Verse.Log.Message(Prefix + text);
        }

        // ORDER lines (2026-10-02) - the record of every order issued,
        // started and ended. Written whether or not verbose logging is on,
        // once per event, to the mod's own file.
        public static void Order(string text)
        {
            // The game tick is stamped on every line by LogFile.Write.
            if (LogFile.Available)
            {
                LogFile.Write("ORD ", text);
                return;
            }

            Verse.Log.Message(Prefix + text);
        }

        // Same prefix and the same file as everything else, so one extraction
        // still catches the lot - the pull-logs command splits them apart
        // afterwards. The level tag is what tells them apart inside the file.
        public static void Diag(string text)
        {
            if (!JobDiagnostics)
            {
                return;
            }

            if (LogFile.Available)
            {
                LogFile.Write("DIAG", text);
                return;
            }

            Verse.Log.Message(Prefix + text);
        }

        // Pawn name plus the map the pawn is on, "Porthos [Destroyed settlement]",
        // used at the head of every warning that names a pawn (2026-12-12 order:
        // "add the map name to warning lines") - the colony has many maps.
        // MapHeld is the map a pawn is on even when carried or in a container;
        // null means the pawn is off every map (caravan, world, dead and gone).
        // Map.Parent is the MapParent world object, whose LabelCap is the name
        // the player sees ("Citadel 1"); a map with no parent gets "map N".
        public static string Who(Verse.Pawn pawn)
        {
            if (pawn == null)
            {
                return "unknown pawn [no map]";
            }

            string where;
            try
            {
                Verse.Map map = pawn.MapHeld;
                where = map == null
                    ? "world"
                    : map.Parent == null ? "map " + map.Index : map.Parent.LabelCap.ToString();
            }
            catch (System.Exception)
            {
                where = "map unknown";
            }

            return pawn.LabelShort + " [" + where + "]";
        }

        // Warnings and errors go BOTH places: the file, so the mod's own log
        // is complete on its own and can be read without Player.log beside
        // it, and Verse.Log, because a broken mod has to be visible in-game.
        // There are few enough of these that the cap is not at risk.
        public static void Warning(string text)
        {
            LogFile.Write("WARN", text);
            Verse.Log.Warning(Prefix + text);
        }

        public static void Error(string text)
        {
            LogFile.Write("ERR ", text);
            Verse.Log.Error(Prefix + text);
        }
    }
}
