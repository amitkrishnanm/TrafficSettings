using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Colossal.IO.AssetDatabase;
using Colossal.Logging;
using Game;
using Game.Modding;
using Game.SceneFlow;
using Game.Serialization;
using Unity.Entities;

namespace TrafficSettings
{
    public class Mod : IMod
    {
        public const string DisplayVersion = "2.0.0";
        public static ILog log = LogManager.GetLogger($"{nameof(TrafficSettings)}.{nameof(Mod)}").SetShowsErrorsInUI(false);
        public static ILog diagLog = LogManager.GetLogger($"{nameof(TrafficSettings)}.Diag").SetShowsErrorsInUI(false);
        public static Setting Settings { get; private set; }

        private static UpdateSystem s_UpdateSystem;
        private static Assembly s_CoreAssembly;
        private static bool s_CoreTypesRegistered;
        private static bool s_CoreLoaded;
        private static LocaleEN s_LocaleSource;
        private static readonly object s_InitLock = new object();

        public void OnLoad(UpdateSystem updateSystem)
        {
            log.Info(nameof(OnLoad));
            s_UpdateSystem = updateSystem;

            if (GameManager.instance.modManager.TryGetExecutableAsset(this, out var asset))
            {
                log.Info($"Current mod asset at {asset.path}");
            }

            // Register assembly resolver for embedded Core and Traffic mod
            AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;

            // Load persisted settings before registering in Options UI
            Settings = new Setting(this);
            AssetDatabase.global.LoadSettings(nameof(TrafficSettings), Settings, new Setting(this));
            s_LocaleSource = new LocaleEN(Settings);
            GameManager.instance.localizationManager.AddSource("en-US", s_LocaleSource);
            Settings.RegisterInOptionsUI();

            // Attempt immediate core load (if Traffic is already loaded and registered in ECS)
            if (!TryLoadCore())
            {
                log.Info("Traffic mod is not yet ready. Registering bootstrap system to initialize Core once Traffic finishes loading...");
                TrafficSettingsStatusState.ShowBusy("Waiting for Traffic mod...");
                updateSystem.UpdateAt<TrafficSettingsBootstrapSystem>(SystemUpdatePhase.Modification5);
            }
            else
            {
                log.Info("Traffic Settings 2.0 loaded and initialized successfully!");
            }
        }

        private static Assembly OnAssemblyResolve(object sender, ResolveEventArgs args)
        {
            try
            {
                var requestedName = new AssemblyName(args.Name).Name;
                if (requestedName == "TrafficSettings.Core" && s_CoreAssembly != null)
                {
                    return s_CoreAssembly;
                }

                if (requestedName == "Traffic")
                {
                    return AppDomain.CurrentDomain.GetAssemblies()
                        .FirstOrDefault(a => a.GetName().Name == "Traffic");
                }
            }
            catch
            {
                // Fall through to standard resolution
            }
            return null;
        }

        public static bool TryLoadCore()
        {
            if (s_CoreLoaded)
                return true;

            lock (s_InitLock)
            {
                if (s_CoreLoaded)
                    return true;

                var trafficAsm = AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => a.GetName().Name == "Traffic");

                if (trafficAsm == null)
                    return false;

                if (!IsTrafficEcsReady())
                    return false;

                try
                {
                    if (s_CoreAssembly == null)
                    {
                        var parentAsm = typeof(Mod).Assembly;
                        using (Stream stream = parentAsm.GetManifestResourceStream("TrafficSettings.Core.dll"))
                        {
                            if (stream == null)
                            {
                                log.Error("Embedded resource 'TrafficSettings.Core.dll' not found in TrafficSettings.dll!");
                                TrafficSettingsStatusState.ShowResult(TrafficSettingsStatusKind.Error, "Missing embedded core assembly");
                                return false;
                            }

                            byte[] buffer = ReadStreamFully(stream);
                            s_CoreAssembly = Assembly.Load(buffer);
                            log.Info($"Loaded embedded TrafficSettings.Core assembly ({buffer.Length} bytes).");
                        }
                    }

                    World world = World.DefaultGameObjectInjectionWorld;
                    if (world == null)
                    {
                        return false;
                    }

                    if (!s_CoreTypesRegistered)
                    {
                        TypeManager.InitializeAdditionalTypes(s_CoreAssembly);
                        world.GetExistingSystemManaged<SerializerSystem>()?.SetDirty();
                        s_CoreTypesRegistered = true;
                        log.Info("Registered TrafficSettings.Core ECS types with TypeManager and SerializerSystem.");
                    }

                    Type initType = s_CoreAssembly.GetType("TrafficSettings.Core.CoreInitializer");
                    if (initType == null)
                    {
                        log.Error("Failed to find CoreInitializer type in TrafficSettings.Core.");
                        TrafficSettingsStatusState.ShowResult(TrafficSettingsStatusKind.Error, "CoreInitializer missing");
                        return false;
                    }

                    MethodInfo initMethod = initType.GetMethod("Initialize", BindingFlags.Public | BindingFlags.Static);
                    if (initMethod == null)
                    {
                        log.Error("Failed to find Initialize method on CoreInitializer.");
                        TrafficSettingsStatusState.ShowResult(TrafficSettingsStatusKind.Error, "CoreInitializer.Initialize missing");
                        return false;
                    }

                    object[] parameters = new object[]
                    {
                        s_UpdateSystem,
                        (Func<bool>)(() => Settings?.CleanCustomIntersections ?? true),
                        (Func<bool>)(() => Settings?.RemoveUnsafeOnNewIntersections ?? true),
                        (Action<string>)LogInfo,
                        (Action<string>)LogWarning,
                        (Action<string>)LogError,
                        (Action<string>)LogDiag,
                        (Action<string>)TrafficSettingsStatusState.ShowBusy,
                        (Action<int, string>)((kind, msg) =>
                        {
                            if (kind == 1) TrafficSettingsStatusState.ShowBusy(msg);
                            else TrafficSettingsStatusState.ShowResult((TrafficSettingsStatusKind)kind, msg);
                        }),
                        null // out ActionRunnerDelegate
                    };

                    bool success = (bool)initMethod.Invoke(null, parameters);
                    if (success && parameters[9] != null)
                    {
                        MethodInfo setPreserveLightsMethod = initType.GetMethod("SetPreserveDisabledTrafficLights", BindingFlags.Public | BindingFlags.Static);
                        setPreserveLightsMethod?.Invoke(null, new object[] { (Func<bool>)(() => Settings?.PreserveDisabledTrafficLights ?? true) });

                        var runner = (Delegate)parameters[9];
                        TrafficBridge.SetActionRunner((int actionMode, out string message) =>
                        {
                            object[] runnerArgs = new object[] { actionMode, null };
                            bool res = (bool)runner.DynamicInvoke(runnerArgs);
                            message = (string)runnerArgs[1];
                            return res;
                        });

                        s_CoreLoaded = true;
                        log.Info("Traffic Settings 2.0 Core initialized into ECS successfully!");
                        TrafficSettingsStatusState.ShowResult(TrafficSettingsStatusKind.Success, "Ready");
                        return true;
                    }

                    log.Error("CoreInitializer.Initialize returned false or null runner.");
                    TrafficSettingsStatusState.ShowResult(TrafficSettingsStatusKind.Error, "Core initialization failed");
                    return false;
                }
                catch (Exception ex)
                {
                    log.Error(ex, "Failed to load or initialize TrafficSettings.Core");
                    TrafficSettingsStatusState.ShowResult(TrafficSettingsStatusKind.Error, $"Core init error: {ex.Message}");
                    return false;
                }
            }
        }

        private static bool IsTrafficEcsReady()
        {
            if (World.DefaultGameObjectInjectionWorld == null)
                return false;

            Type editIntersectionType = Type.GetType("Traffic.Components.EditIntersection, Traffic", throwOnError: false);
            if (editIntersectionType == null)
                return false;

            try
            {
                return TypeManager.GetTypeIndex(editIntersectionType) != TypeIndex.Null;
            }
            catch
            {
                return false;
            }
        }

        private static byte[] ReadStreamFully(Stream stream)
        {
            byte[] buffer = new byte[stream.Length];
            int totalRead = 0;
            while (totalRead < buffer.Length)
            {
                int read = stream.Read(buffer, totalRead, buffer.Length - totalRead);
                if (read == 0)
                    break;
                totalRead += read;
            }
            if (totalRead != buffer.Length)
            {
                Array.Resize(ref buffer, totalRead);
            }
            return buffer;
        }

        public void OnDispose()
        {
            log.Info(nameof(OnDispose));
            AppDomain.CurrentDomain.AssemblyResolve -= OnAssemblyResolve;

            if (s_LocaleSource != null)
            {
                GameManager.instance?.localizationManager?.RemoveSource("en-US", s_LocaleSource);
                s_LocaleSource = null;
            }

            if (Settings != null)
            {
                Settings.UnregisterInOptionsUI();
                Settings = null;
            }

            s_CoreLoaded = false;
            s_UpdateSystem = null;
            TrafficBridge.SetActionRunner(null);
            TrafficSettingsStatusState.Clear();
        }

        public static void LogInfo(string message) => log.Info(message);
        public static void LogWarning(string message) => log.Warn(message);
        public static void LogError(string message) => log.Error(message);
        public static void LogDiag(string message) => diagLog.Info(message);
    }

    public partial class TrafficSettingsBootstrapSystem : GameSystemBase
    {
        private int _retryFrames;

        protected override void OnUpdate()
        {
            if (Mod.TryLoadCore())
            {
                Enabled = false;
                return;
            }

            // Stop retrying once an error was explicitly surfaced by TryLoadCore
            if (TrafficSettingsStatusState.Kind == TrafficSettingsStatusKind.Error)
            {
                Enabled = false;
                return;
            }

            _retryFrames++;
            if (_retryFrames > 180)
            {
                Mod.LogWarning("Traffic mod was not detected after startup; disabling TrafficSettingsBootstrapSystem.");
                if (TrafficSettingsStatusState.Kind == TrafficSettingsStatusKind.Busy)
                {
                    TrafficSettingsStatusState.ShowResult(TrafficSettingsStatusKind.Warning, "Traffic mod not found");
                }
                Enabled = false;
            }
        }
    }
}
