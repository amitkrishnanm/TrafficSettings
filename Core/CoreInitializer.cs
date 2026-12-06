using System;
using Game;
using Game.SceneFlow;
using Traffic.Systems.LaneConnections;
using Unity.Entities;

namespace TrafficSettings.Core
{
    public delegate bool ActionRunnerDelegate(int actionMode, out string message);

    public static class CoreInitializer
    {
        public static Func<bool> GetCleanCustomIntersections { get; private set; } = () => true;
        public static Func<bool> GetRemoveUnsafeOnNewIntersections { get; private set; } = () => true;
        public static Func<bool> GetPreserveDisabledTrafficLights { get; private set; } = () => true;

        public static void SetPreserveDisabledTrafficLights(Func<bool> getter)
        {
            if (getter != null) GetPreserveDisabledTrafficLights = getter;
        }
        public static Action<string> LogInfo { get; private set; } = Console.WriteLine;
        public static Action<string> LogWarn { get; private set; } = Console.WriteLine;
        public static Action<string> LogError { get; private set; } = Console.Error.WriteLine;
        public static Action<string> LogDiag { get; private set; } = msg => { };
        public static Action<string> ShowBusy { get; private set; } = msg => { };
        public static Action<int, string> ShowResult { get; private set; } = (kind, msg) => { };

        public static bool Initialize(
            UpdateSystem updateSystem,
            Func<bool> getCleanCustom,
            Func<bool> getRemoveUnsafe,
            Action<string> logInfo,
            Action<string> logWarn,
            Action<string> logError,
            Action<string> logDiag,
            Action<string> showBusy,
            Action<int, string> showResult,
            out ActionRunnerDelegate actionRunner)
        {
            if (getCleanCustom != null) GetCleanCustomIntersections = getCleanCustom;
            if (getRemoveUnsafe != null) GetRemoveUnsafeOnNewIntersections = getRemoveUnsafe;
            if (logInfo != null) LogInfo = logInfo;
            if (logWarn != null) LogWarn = logWarn;
            if (logError != null) LogError = logError;
            if (logDiag != null) LogDiag = logDiag;
            if (showBusy != null) ShowBusy = showBusy;
            if (showResult != null) ShowResult = showResult;

            if (updateSystem != null)
            {
                // Register each system once with UpdateBefore (UpdateAt + UpdateBefore would execute twice per frame)
                updateSystem.UpdateBefore<TrafficSettingsRefreshSystem, Game.Net.CompositionSelectSystem>(SystemUpdatePhase.Modification3);
                updateSystem.UpdateBefore<TrafficSettingsApplySystem, GenerateConnectorsSystem>(SystemUpdatePhase.Modification5);
            }

            actionRunner = RunAction;
            LogInfo("TrafficSettings.Core initialized into UpdateSystem (Modification3 & Modification5).");
            LogDiag("=== TrafficSettings.Diag session initialized ===");
            return true;
        }

        private static bool RunAction(int actionMode, out string message)
        {
            if (GameManager.instance == null || !GameManager.instance.gameMode.IsGame())
            {
                message = "Please load a city before running this action.";
                return false;
            }

            World world = World.DefaultGameObjectInjectionWorld;
            if (world == null)
            {
                message = "Game World is not available yet.";
                return false;
            }

            TrafficSettingsApplySystem system = world.GetExistingSystemManaged<TrafficSettingsApplySystem>();
            if (system == null)
            {
                message = "TrafficSettingsApplySystem is not available yet.";
                return false;
            }

            switch (actionMode)
            {
                case 1:
                    return system.RestoreBuildingAndParkingAccess(out message);
                case 2:
                    return system.DumpDiagnosticSnapshot(out message);
                default:
                    return system.QueueCityWideAction(out message);
            }
        }
    }
}
