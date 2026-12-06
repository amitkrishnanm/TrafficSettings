using System.Collections.Generic;
using Colossal;
using Colossal.IO.AssetDatabase;
using Game.Modding;
using Game.Settings;
using Game.UI;
using Game.UI.Localization;
using Unity.Entities;

namespace TrafficSettings
{
    [FileLocation(nameof(TrafficSettings))]
    [SettingsUIGroupOrder(kActionsGroup, kAutomationGroup, kAboutGroup)]
    [SettingsUIShowGroupName(kActionsGroup, kAutomationGroup, kAboutGroup)]
    public class Setting : ModSetting
    {
        public const string kSection = "Main";
        public const string kActionsGroup = "Actions";
        public const string kAutomationGroup = "Automation";
        public const string kAboutGroup = "About";

        public Setting(IMod mod) : base(mod)
        {
            SetDefaults();
        }

        // --- Actions ---

        [SettingsUIButton]
        [SettingsUIConfirmation]
        [SettingsUISection(kSection, kActionsGroup)]
        [SettingsUIDisableByCondition(typeof(Setting), nameof(IsBulkActionRunning))]
        public bool RemoveAllUnsafeConnections
        {
            set
            {
                if (value)
                {
                    QueueRemoveAllUnsafeConnections();
                }
            }
        }

        [SettingsUIButton]
        [SettingsUIConfirmation]
        [SettingsUISection(kSection, kActionsGroup)]
        [SettingsUIDisableByCondition(typeof(Setting), nameof(IsBulkActionRunning))]
        public bool RestoreRoadAccess
        {
            set
            {
                if (value)
                {
                    ExecuteRestoreRoadAccess();
                }
            }
        }

        [SettingsUIButton]
        [SettingsUISection(kSection, kActionsGroup)]
        [SettingsUIDisableByCondition(typeof(Setting), nameof(IsBulkActionRunning))]
        public bool LogDiagnosticSnapshot
        {
            set
            {
                if (value)
                {
                    ExecuteDiagnosticSnapshot();
                }
            }
        }

        [SettingsUISection(kSection, kActionsGroup)]
        [SettingsUIValueVersion(typeof(TrafficSettingsStatusState), nameof(TrafficSettingsStatusState.StateVersion))]
        public string Status => TrafficSettingsStatusState.Message;

        public bool IsBulkActionRunning => TrafficSettingsStatusState.IsBusy;

        // --- Automation ---

        [SettingsUISection(kSection, kAutomationGroup)]
        public bool RemoveUnsafeOnNewIntersections { get; set; } = true;

        [SettingsUISection(kSection, kAutomationGroup)]
        public bool CleanCustomIntersections { get; set; } = true;

        [SettingsUISection(kSection, kAutomationGroup)]
        public bool PreserveDisabledTrafficLights { get; set; } = true;

        // --- About ---

        [SettingsUISection(kSection, kAboutGroup)]
        public string Version => Mod.DisplayVersion;

        public override void SetDefaults()
        {
            RemoveUnsafeOnNewIntersections = true;
            CleanCustomIntersections = true;
            PreserveDisabledTrafficLights = true;
        }

        private static void QueueRemoveAllUnsafeConnections()
        {
            if (!TrafficBridge.IsAvailable)
            {
                if (!Mod.TryLoadCore())
                {
                    TrafficSettingsStatusState.ShowResult(TrafficSettingsStatusKind.Warning, "Traffic mod is not ready yet. Please ensure Traffic mod is enabled.");
                    return;
                }
            }

            if (!TrafficBridge.QueueCityWideAction(out string error))
            {
                TrafficSettingsStatusState.ShowResult(TrafficSettingsStatusKind.Warning, error ?? "Could not queue action.");
            }
        }

        private static void ExecuteRestoreRoadAccess()
        {
            if (!TrafficBridge.IsAvailable)
            {
                if (!Mod.TryLoadCore())
                {
                    TrafficSettingsStatusState.ShowResult(TrafficSettingsStatusKind.Warning, "Traffic mod is not ready yet. Please ensure Traffic mod is enabled.");
                    return;
                }
            }

            if (!TrafficBridge.RestoreBuildingAndParkingAccess(out string message))
            {
                TrafficSettingsStatusState.ShowResult(TrafficSettingsStatusKind.Warning, message ?? "Could not restore road access.");
            }
        }

        private static void ExecuteDiagnosticSnapshot()
        {
            if (!TrafficBridge.IsAvailable)
            {
                if (!Mod.TryLoadCore())
                {
                    TrafficSettingsStatusState.ShowResult(TrafficSettingsStatusKind.Warning, "Traffic mod is not ready yet. Please ensure Traffic mod is enabled.");
                    return;
                }
            }

            if (!TrafficBridge.DumpDiagnosticSnapshot(out string message))
            {
                TrafficSettingsStatusState.ShowResult(TrafficSettingsStatusKind.Warning, message ?? "Could not dump diagnostic snapshot.");
            }
        }
    }

    public class LocaleEN : IDictionarySource
    {
        private readonly Setting m_Setting;

        public LocaleEN(Setting setting)
        {
            m_Setting = setting;
        }

        public IEnumerable<KeyValuePair<string, string>> ReadEntries(IList<IDictionaryEntryError> errors, Dictionary<string, int> indexCounts)
        {
            return new Dictionary<string, string>
            {
                { m_Setting.GetSettingsLocaleID(), "Traffic Settings 2.0" },
                { m_Setting.GetOptionTabLocaleID(Setting.kSection), "General" },
                { m_Setting.GetOptionGroupLocaleID(Setting.kActionsGroup), "Actions" },
                { m_Setting.GetOptionGroupLocaleID(Setting.kAutomationGroup), "Automation & Safety" },
                { m_Setting.GetOptionGroupLocaleID(Setting.kAboutGroup), "About" },

                // Remove All Unsafe Connections
                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.RemoveAllUnsafeConnections)), "Remove All Unsafe Connections" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.RemoveAllUnsafeConnections)), "Scans all road intersections across the city and removes unsafe turns. Custom safe connections are fully preserved, and driveway access is automatically restored." },
                { m_Setting.GetOptionWarningLocaleID(nameof(Setting.RemoveAllUnsafeConnections)), "This will remove all unsafe turn connections across the city. Your custom safe lane connections will be preserved." },

                // Restore Road Access
                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.RestoreRoadAccess)), "Restore Building & Parking Access" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.RestoreRoadAccess)), "Clears accidental lane restrictions on 2-edge road segments, driveways, and parking lot entrances so vehicles can access all buildings and parking garages." },
                { m_Setting.GetOptionWarningLocaleID(nameof(Setting.RestoreRoadAccess)), "This restores driveway and straight-road segments to vanilla road flow, clearing the 'No road access' issue on buildings and parking lots." },

                // Log Diagnostic Snapshot
                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.LogDiagnosticSnapshot)), "Dump Unsafe Connections to Diag Log" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.LogDiagnosticSnapshot)), "Scans the city for any intersection currently carrying live Unsafe or U-turn car lanes and writes full details to Logs/TrafficSettings.Diag.log." },

                // Status
                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.Status)), "Status" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.Status)), "Current state or progress of lane connection operations." },

                // Automation
                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.RemoveUnsafeOnNewIntersections)), "Remove Unsafe on New Intersections" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.RemoveUnsafeOnNewIntersections)), "Automatically removes unsafe connections on newly created intersections when building roads. Driveways and straight roads are safely ignored." },

                // Clean Custom Intersections
                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.CleanCustomIntersections)), "Clean Customized Intersections" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.CleanCustomIntersections)), "Removes unsafe connections from intersections you manually customized, while keeping all your custom safe lane connections intact (never wipes or resets them)." },

                // Preserve Disabled Traffic Lights
                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.PreserveDisabledTrafficLights)), "Keep Disabled Traffic Lights Off" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.PreserveDisabledTrafficLights)), "Prevents Cities: Skylines II from re-enabling traffic lights you manually disabled when adjacent roads are upgraded, split, or reconnected." },

                // Version
                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.Version)), "Version" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.Version)), "Installed version of Traffic Settings 2.0." },
            };
        }

        public void Unload()
        {
        }
    }
}
