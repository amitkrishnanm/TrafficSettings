namespace TrafficSettings
{
    public delegate bool ActionRunnerDelegate(int actionMode, out string message);

    public static class TrafficBridge
    {
        private static ActionRunnerDelegate s_ActionRunner;

        public static bool IsAvailable => s_ActionRunner != null;

        public static void SetActionRunner(ActionRunnerDelegate runner)
        {
            s_ActionRunner = runner;
        }

        public static bool QueueCityWideAction(out string error)
        {
            if (s_ActionRunner == null)
            {
                error = "Traffic mod is still initializing. Please wait a moment and try again.";
                return false;
            }
            return s_ActionRunner(0, out error);
        }

        public static bool RestoreBuildingAndParkingAccess(out string message)
        {
            if (s_ActionRunner == null)
            {
                message = "Traffic mod is still initializing. Please wait a moment and try again.";
                return false;
            }
            return s_ActionRunner(1, out message);
        }

        public static bool DumpDiagnosticSnapshot(out string message)
        {
            if (s_ActionRunner == null)
            {
                message = "Traffic mod is still initializing. Please wait a moment and try again.";
                return false;
            }
            return s_ActionRunner(2, out message);
        }
    }
}
