using System;
using System.Collections.Generic;
using System.Reflection;
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.SceneFlow;
using PathMethod = Game.Pathfind.PathMethod;
using Game.Tools;
using Traffic.CommonData;
using Traffic.Components;
using Traffic.Components.LaneConnections;
using Traffic.Systems;
using Traffic.Tools;
using Traffic.UISystems;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using TrafficLaneConnection = Traffic.Components.LaneConnections.LaneConnection;

namespace TrafficSettings.Core
{
    public struct TrafficSettingsBatchEdit : IComponentData { }

    public struct TrafficSettingsAutoManaged : IComponentData, IEmptySerializable { }

    public struct TrafficSettingsKeepLightsRemoved : IComponentData, IEmptySerializable { }

    public struct TrafficSettingsKnownNode : IComponentData, ISerializable
    {
        public int TopologyHash;

        public void Serialize<TWriter>(TWriter writer) where TWriter : IWriter
        {
            writer.Write(TopologyHash);
        }

        public void Deserialize<TReader>(TReader reader) where TReader : IReader
        {
            reader.Read(out TopologyHash);
        }
    }

    public struct TrafficSettingsPendingEvaluation : IComponentData
    {
        public byte FramesRemaining;
        public byte WasNewlyCreated;
    }

    public partial class TrafficSettingsApplySystem : GameSystemBase
    {
        private const int BatchSize = 8;
        private const int ConnectorWaitTimeoutFrames = 15;
        private const byte SettleFrames = 3;

        private static readonly FieldInfo s_FakePrefabRefField = typeof(ModDefaultsSystem)
            .GetField("FakePrefabRef", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);

        private EntityQuery m_NodeQuery;
        private EntityQuery m_UnknownNodeQuery;
        private EntityQuery m_UpdatedNodeQuery;
        private EntityQuery m_UpdatedEdgeQuery;
        private EntityQuery m_PendingQuery;
        private EntityQuery m_RefreshQuery;
        private EntityQuery m_ExternalEditQuery;
        private EntityQuery m_KeepLightsCheckQuery;

        private readonly List<Entity> m_PendingNodes = new List<Entity>();
        private readonly List<Entity> m_BatchNodes = new List<Entity>();
        private readonly List<Entity> m_BatchEditEntities = new List<Entity>();
        private readonly Dictionary<Entity, (int TopoHash, int SessionSig)> m_BatchStartSignatures = new Dictionary<Entity, (int, int)>();
        private readonly HashSet<Entity> m_ActiveExternalEditNodes = new HashSet<Entity>();
        private readonly HashSet<Entity> m_ManualClearedVanillaNodes = new HashSet<Entity>();
        private readonly Dictionary<Entity, int> m_SessionEdgeSignatures = new Dictionary<Entity, int>();
        private readonly Dictionary<Entity, int> m_EdgeBranchHashes = new Dictionary<Entity, int>();
        private readonly Dictionary<Entity, int> m_DeadEndRetryCounts = new Dictionary<Entity, int>();
        private readonly HashSet<Entity> m_UpdatedCandidateSet = new HashSet<Entity>();
        private readonly List<Entity> m_UpdatedCandidateList = new List<Entity>();
        private readonly Dictionary<Entity, string> m_UpdatedTriggerSource = new Dictionary<Entity, string>();
        private readonly Dictionary<Entity, int> m_VerifyAfterApplyFrames = new Dictionary<Entity, int>();
        private readonly List<Entity> m_VerifyWorkList = new List<Entity>();

        private BulkPhase m_Phase = BulkPhase.None;
        private int m_PhaseWaitFrames;
        private int m_BulkInitialWaitFrames;
        private int m_PostBulkDeadEndCheckFrames;
        private int m_TotalNodesToProcess;
        private int m_ProcessedNodes;
        private int m_RestoredAccessCount;
        private int m_CleanedCustomCount;
        private bool m_IsBulkRunning;
        private bool m_CanRetryDeadEndsAfterBulk;
        private bool m_IsGameModeActive;
        private bool m_IsLoading;
        private int m_JustLoadedFrames;
        private bool m_HasSeenInitialPass;

        private enum BulkPhase
        {
            None,
            WaitingForConnectors,
            Applying,
        }

        protected override void OnCreate()
        {
            base.OnCreate();

            m_NodeQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<Node>(),
                    ComponentType.ReadOnly<ConnectedEdge>(),
                },
                None = new[]
                {
                    ComponentType.ReadOnly<Deleted>(),
                    ComponentType.ReadOnly<Game.Tools.Temp>(),
                },
            });

            m_UnknownNodeQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<Node>(),
                    ComponentType.ReadOnly<ConnectedEdge>(),
                },
                None = new[]
                {
                    ComponentType.ReadOnly<Deleted>(),
                    ComponentType.ReadOnly<Game.Tools.Temp>(),
                    ComponentType.ReadOnly<TrafficSettingsKnownNode>(),
                },
            });

            m_UpdatedNodeQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<Node>(),
                    ComponentType.ReadOnly<ConnectedEdge>(),
                    ComponentType.ReadOnly<Updated>(),
                },
                None = new[]
                {
                    ComponentType.ReadOnly<Deleted>(),
                    ComponentType.ReadOnly<Game.Tools.Temp>(),
                    ComponentType.ReadOnly<TrafficSettingsPendingEvaluation>(),
                    ComponentType.ReadOnly<TrafficSettingsNeedsRefresh>(),
                },
            });

            m_UpdatedEdgeQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<Edge>(),
                    ComponentType.ReadOnly<Updated>(),
                },
                None = new[]
                {
                    ComponentType.ReadOnly<Deleted>(),
                    ComponentType.ReadOnly<Game.Tools.Temp>(),
                },
            });

            m_PendingQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<Node>(),
                    ComponentType.ReadOnly<TrafficSettingsPendingEvaluation>(),
                },
                None = new[]
                {
                    ComponentType.ReadOnly<Deleted>(),
                    ComponentType.ReadOnly<Game.Tools.Temp>(),
                },
            });

            m_RefreshQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<Node>(),
                    ComponentType.ReadOnly<TrafficSettingsNeedsRefresh>(),
                },
                None = new[]
                {
                    ComponentType.ReadOnly<Deleted>(),
                    ComponentType.ReadOnly<Game.Tools.Temp>(),
                },
            });

            m_ExternalEditQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<EditIntersection>(),
                    ComponentType.ReadOnly<EditLaneConnections>(),
                },
                None = new[]
                {
                    ComponentType.ReadOnly<TrafficSettingsBatchEdit>(),
                    ComponentType.ReadOnly<Deleted>(),
                    ComponentType.ReadOnly<Game.Tools.Temp>(),
                },
            });

            m_KeepLightsCheckQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<Node>(),
                    ComponentType.ReadOnly<TrafficSettingsKeepLightsRemoved>(),
                    ComponentType.ReadOnly<TrafficLights>(),
                },
                None = new[]
                {
                    ComponentType.ReadOnly<Deleted>(),
                    ComponentType.ReadOnly<Game.Tools.Temp>(),
                },
            });

            m_IsLoading = GameManager.instance != null && GameManager.instance.isGameLoading;
            m_IsGameModeActive = GameManager.instance != null && !m_IsLoading && GameManager.instance.gameMode.IsGame();
        }

        public bool QueueCityWideAction(out string error)
        {
            error = null;
            if (GameManager.instance == null || !GameManager.instance.gameMode.IsGame())
            {
                error = "Please load a city before running this action.";
                return false;
            }

            if (m_IsBulkRunning || m_Phase != BulkPhase.None || m_BatchEditEntities.Count > 0 || m_PendingNodes.Count > 0)
            {
                error = "A lane connection operation is already running. Please wait.";
                return false;
            }

            if (!m_ExternalEditQuery.IsEmptyIgnoreFilter)
            {
                error = "Traffic Lane Connector tool is currently editing an intersection. Please close it first.";
                return false;
            }

            if (!TryGetFakePrefabRef(out _))
            {
                error = "Traffic mod is still initializing. Please wait a moment and try again.";
                return false;
            }

            m_PendingNodes.Clear();
            m_ManualClearedVanillaNodes.Clear();
            m_DeadEndRetryCounts.Clear();
            m_RestoredAccessCount = 0;
            m_CleanedCustomCount = 0;
            m_BulkInitialWaitFrames = 0;
            m_PostBulkDeadEndCheckFrames = 0;
            m_CanRetryDeadEndsAfterBulk = true;

            bool cleanCustom = CoreInitializer.GetCleanCustomIntersections?.Invoke() ?? true;

            using NativeArray<Entity> nodes = m_NodeQuery.ToEntityArray(Allocator.Temp);

            // Pass 1: Release straight road segments or driveways that were incorrectly locked,
            // restoring vehicle access to all buildings and parking structures.
            for (int i = 0; i < nodes.Length; i++)
            {
                Entity node = nodes[i];
                if (TrafficSettingsNodeSelection.IsDrivewayOrSegmentWithOverrides(EntityManager, node))
                {
                    if (TrafficSettingsNodeSelection.ReleaseNodeToVanilla(EntityManager, node))
                    {
                        if (EntityManager.HasComponent<TrafficSettingsAutoManaged>(node))
                        {
                            EntityManager.RemoveComponent<TrafficSettingsAutoManaged>(node);
                        }
                        SetKnownNode(node, TrafficSettingsNodeSelection.ComputeTopologyHash(EntityManager, node));
                        ScheduleNetworkRefresh(node);
                        m_RestoredAccessCount++;
                    }
                }
            }

            // Pass 1b: Strip stale pre-patch ModifiedLaneConnections (wrong direction or BicyclesOnly target)
            // and release dead-ended or severed intersections so TrafficLaneSystem rebuilds valid live connections before Pass 3.
            Entity deadEndIconPrefab = GetDeadEndIconPrefab();

            var repairedStaleNodes = new HashSet<Entity>();
            for (int i = 0; i < nodes.Length; i++)
            {
                Entity node = nodes[i];
                if (TrafficSettingsNodeSelection.IsRealPublicIntersection(EntityManager, node) &&
                    TrafficSettingsNodeSelection.RepairStaleOverridesAndDeadEnds(EntityManager, node, deadEndIconPrefab, cleanCustom))
                {
                    SetKnownNode(node, TrafficSettingsNodeSelection.ComputeTopologyHash(EntityManager, node));
                    ScheduleNetworkRefresh(node);
                    repairedStaleNodes.Add(node);
                }
            }
            if (repairedStaleNodes.Count > 0)
            {
                m_BulkInitialWaitFrames = 4;
                CoreInitializer.LogInfo($"Repaired/released {repairedStaleNodes.Count} stale or dead-end intersections for safe rebuild.");
                CoreInitializer.LogDiag($"[STALE_REPAIR] repairedNodes={repairedStaleNodes.Count}");
            }

            // Pass 2: Clean unsafe connections from existing customized real intersections,
            // preserving all safe custom connections.
            if (cleanCustom)
            {
                for (int i = 0; i < nodes.Length; i++)
                {
                    Entity node = nodes[i];
                    if (!repairedStaleNodes.Contains(node) &&
                        TrafficSettingsNodeSelection.IsRealPublicIntersection(EntityManager, node) &&
                        TrafficSettingsNodeSelection.HasCustomLaneOverrides(EntityManager, node))
                    {
                        if (TrafficSettingsNodeSelection.CleanCustomizedNodeUnsafe(EntityManager, node))
                        {
                            SetKnownNode(node, TrafficSettingsNodeSelection.ComputeTopologyHash(EntityManager, node));
                            ScheduleNetworkRefresh(node);
                            m_CleanedCustomCount++;
                        }
                    }
                }
            }

            // Pass 3: Queue un-customized real public intersections, freshly repaired stale intersections,
            // AND partial customized intersections that still carry live non-SideConnection unsafe/U-turn sublanes.
            for (int i = 0; i < nodes.Length; i++)
            {
                Entity node = nodes[i];
                if (!TrafficSettingsNodeSelection.IsRealPublicIntersection(EntityManager, node))
                {
                    continue;
                }

                bool hasCustom = TrafficSettingsNodeSelection.HasCustomLaneOverrides(EntityManager, node);
                if (!hasCustom || repairedStaleNodes.Contains(node))
                {
                    m_PendingNodes.Add(node);
                }
                else if (cleanCustom)
                {
                    SubLaneStats stats = TrafficSettingsDiagnostics.InspectLiveSubLanes(EntityManager, node);
                    if (stats.UnsafeCarSubLanes > 0 || stats.UTurnCarSubLanes > 0 ||
                        stats.UnsafeBikeSubLanes > 0 || stats.UTurnBikeSubLanes > 0)
                    {
                        m_PendingNodes.Add(node);
                    }
                }
            }

            if (m_PendingNodes.Count == 0)
            {
                string msg = $"Done! Cleaned {m_CleanedCustomCount} customized intersections. Restored road access on {m_RestoredAccessCount} driveway/road segments.";
                CoreInitializer.ShowResult(2, msg);
                CoreInitializer.LogInfo(msg);
                return true;
            }

            m_IsBulkRunning = true;
            m_TotalNodesToProcess = m_PendingNodes.Count;
            m_ProcessedNodes = 0;
            m_Phase = BulkPhase.None;
            m_PhaseWaitFrames = 0;

            CoreInitializer.ShowBusy($"Cleaning unsafe connections (0 / {m_TotalNodesToProcess})...");
            CoreInitializer.LogInfo($"Queued {m_TotalNodesToProcess} real intersections. Cleaned {m_CleanedCustomCount} custom intersections, restored access on {m_RestoredAccessCount} driveways/segments.");
            return true;
        }

        public bool RestoreBuildingAndParkingAccess(out string message)
        {
            if (GameManager.instance == null || !GameManager.instance.gameMode.IsGame())
            {
                message = "Please load a city before running this action.";
                return false;
            }

            if (m_IsBulkRunning || m_Phase != BulkPhase.None || m_BatchEditEntities.Count > 0 || m_PendingNodes.Count > 0)
            {
                message = "A lane connection operation is currently running. Please wait.";
                return false;
            }

            int count = 0;
            using NativeArray<Entity> nodes = m_NodeQuery.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < nodes.Length; i++)
            {
                Entity node = nodes[i];
                if (TrafficSettingsNodeSelection.IsDrivewayOrSegmentWithOverrides(EntityManager, node))
                {
                    if (TrafficSettingsNodeSelection.ReleaseNodeToVanilla(EntityManager, node))
                    {
                        if (EntityManager.HasComponent<TrafficSettingsAutoManaged>(node))
                        {
                            EntityManager.RemoveComponent<TrafficSettingsAutoManaged>(node);
                        }
                        SetKnownNode(node, TrafficSettingsNodeSelection.ComputeTopologyHash(EntityManager, node));
                        ScheduleNetworkRefresh(node);
                        count++;
                    }
                }
            }

            message = $"Restored full road access on {count} driveways and road segments.";
            CoreInitializer.ShowResult(2, message);
            CoreInitializer.LogInfo(message);
            return true;
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);

            m_IsLoading = true;
            m_IsGameModeActive = false;
            ResetPipelineState();
        }

        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);

            m_IsLoading = false;
            ResetPipelineState();
            m_IsGameModeActive = mode.IsGame();

            if (!m_IsGameModeActive)
            {
                return;
            }

            m_JustLoadedFrames = 6;
            m_HasSeenInitialPass = true;

            // Baseline all existing nodes (topology hash + session edge signature) right after load without modifying them
            BaselineAllNodes("OnGameLoadingComplete");
        }

        public bool DumpDiagnosticSnapshot(out string message)
        {
            if (GameManager.instance == null || !GameManager.instance.gameMode.IsGame())
            {
                message = "Please load a city before running diagnostics.";
                return false;
            }

            using NativeArray<Entity> nodes = m_NodeQuery.ToEntityArray(Allocator.Temp);
            int totalRealPublic = 0;
            int totalWithUnsafe = 0;
            int realPublicWithUnsafe = 0;
            int autoManagedWithUnsafe = 0;
            int customWithUnsafe = 0;
            int vanillaRealPublicWithUnsafe = 0;
            int detailedLogged = 0;

            CoreInitializer.LogDiag($"[SNAPSHOT_BEGIN] totalNodes={nodes.Length} pendingList={m_PendingNodes.Count} batchList={m_BatchNodes.Count} phase={m_Phase} isBulk={m_IsBulkRunning} verifyWatch={m_VerifyAfterApplyFrames.Count}");

            for (int i = 0; i < nodes.Length; i++)
            {
                Entity node = nodes[i];
                bool isRealPublic = TrafficSettingsNodeSelection.IsRealPublicIntersection(EntityManager, node);
                if (isRealPublic) totalRealPublic++;

                SubLaneStats stats = TrafficSettingsDiagnostics.InspectLiveSubLanes(EntityManager, node);
                if (stats.UnsafeCarSubLanes == 0 && stats.UTurnCarSubLanes == 0 &&
                    stats.UnsafeBikeSubLanes == 0 && stats.UTurnBikeSubLanes == 0)
                {
                    continue;
                }

                totalWithUnsafe++;
                bool autoManaged = EntityManager.HasComponent<TrafficSettingsAutoManaged>(node);
                bool hasCustom = TrafficSettingsNodeSelection.HasCustomLaneOverrides(EntityManager, node);
                if (isRealPublic)
                {
                    realPublicWithUnsafe++;
                    if (autoManaged) autoManagedWithUnsafe++;
                    else if (hasCustom) customWithUnsafe++;
                    else vanillaRealPublicWithUnsafe++;
                }

                if (detailedLogged < 100 && isRealPublic)
                {
                    detailedLogged++;
                    CoreInitializer.LogDiag($"[SNAPSHOT_NODE] {TrafficSettingsDiagnostics.DescribeNodeFull(EntityManager, node, m_SessionEdgeSignatures)} {TrafficSettingsDiagnostics.DescribeUnsafeDetails(EntityManager, node)}");
                }
            }

            message = $"Diag snapshot logged: {realPublicWithUnsafe} real public intersections have unsafe/U-turn lanes (totalUnsafeNodes={totalWithUnsafe}, auto={autoManagedWithUnsafe}, custom={customWithUnsafe}, vanilla={vanillaRealPublicWithUnsafe}).";
            CoreInitializer.LogDiag($"[SNAPSHOT_END] totalRealPublic={totalRealPublic} {message}");
            TrafficSettingsDiagnostics.LogActiveDeadEndNotifications(EntityManager, m_SessionEdgeSignatures);
            CoreInitializer.ShowResult(2, message);
            CoreInitializer.LogInfo(message);
            return true;
        }

        protected override void OnUpdate()
        {
            if (GameManager.instance == null ||
                GameManager.instance.isGameLoading ||
                m_IsLoading ||
                !GameManager.instance.gameMode.IsGame())
            {
                m_IsGameModeActive = false;
                return;
            }

            m_IsGameModeActive = true;

            if (!TryGetFakePrefabRef(out Entity fakePrefabRef))
            {
                return;
            }

            // Track intersections opened in Traffic's Lane Connector tool so we don't overwrite them,
            // and cancel any in-flight batch EditIntersection entities immediately so GenerateConnectorsSystem
            // never collides with duplicate (node, edge, laneIndex) connectors.
            if (!m_ExternalEditQuery.IsEmptyIgnoreFilter)
            {
                var editedSet = new HashSet<Entity>();
                using NativeArray<EditIntersection> edits = m_ExternalEditQuery.ToComponentDataArray<EditIntersection>(Allocator.Temp);
                for (int i = 0; i < edits.Length; i++)
                {
                    Entity editedNode = edits[i].node;
                    if (editedNode != Entity.Null && EntityManager.Exists(editedNode))
                    {
                        editedSet.Add(editedNode);
                        if (m_ActiveExternalEditNodes.Add(editedNode))
                        {
                            CoreInitializer.LogDiag($"[EXTERNAL_TOOL_OPEN] {TrafficSettingsDiagnostics.DescribeNodeFull(EntityManager, editedNode, m_SessionEdgeSignatures)}");
                        }
                    }
                }

                if (m_BatchEditEntities.Count > 0 || m_BatchNodes.Count > 0 || editedSet.Count > 0)
                {
                    CancelInFlightBatch(editedSet, requeueRemaining: true);
                }
                return;
            }

            // Once Traffic's Lane Connector tool closes, check which inspected nodes now have overrides
            if (m_ActiveExternalEditNodes.Count > 0)
            {
                foreach (Entity editedNode in m_ActiveExternalEditNodes)
                {
                    if (!EntityManager.Exists(editedNode) || EntityManager.HasComponent<Deleted>(editedNode))
                    {
                        continue;
                    }

                    bool hasCustom = TrafficSettingsNodeSelection.HasCustomLaneOverrides(EntityManager, editedNode);
                    bool removedAuto = false;
                    if (hasCustom)
                    {
                        m_ManualClearedVanillaNodes.Remove(editedNode);
                        if (EntityManager.HasComponent<TrafficSettingsAutoManaged>(editedNode))
                        {
                            EntityManager.RemoveComponent<TrafficSettingsAutoManaged>(editedNode);
                            removedAuto = true;
                        }
                    }
                    else
                    {
                        m_ManualClearedVanillaNodes.Add(editedNode);
                    }

                    SetKnownNode(editedNode, TrafficSettingsNodeSelection.ComputeTopologyHash(EntityManager, editedNode));
                    CoreInitializer.LogDiag($"[EXTERNAL_TOOL_CLOSE] removedAuto={removedAuto} {TrafficSettingsDiagnostics.DescribeNodeFull(EntityManager, editedNode, m_SessionEdgeSignatures)}");
                }
                m_ActiveExternalEditNodes.Clear();
            }

            // During the initial save/map load settle frames, record all existing nodes without modifying them.
            if (m_JustLoadedFrames > 0)
            {
                m_JustLoadedFrames--;
                MarkUnknownNodesAsKnown();
                MarkUpdatedNodesAsKnown();
                return;
            }

            // Mid-session attach fallback (if Core initialized after game load completed): baseline all existing nodes once
            if (!m_HasSeenInitialPass)
            {
                if (m_NodeQuery.IsEmptyIgnoreFilter)
                {
                    return;
                }

                m_HasSeenInitialPass = true;
                BaselineAllNodes("MidSessionAttach");
                return;
            }

            // 1. Collect Updated node candidates once and preserve disabled traffic lights across road edits
            CollectUpdatedCandidateNodes();
            CheckTrafficLightPreservation();

            // 2. Tick delayed post-apply verification checks
            TickPostApplyVerifications();

            if (m_PostBulkDeadEndCheckFrames > 0)
            {
                m_PostBulkDeadEndCheckFrames--;
                if (m_PostBulkDeadEndCheckFrames == 0)
                {
                    var deadEndNodes = new HashSet<Entity>();
                    int deadEndCount = TrafficSettingsDiagnostics.LogActiveDeadEndNotifications(EntityManager, m_SessionEdgeSignatures, deadEndNodes);
                    if (deadEndCount > 0 && m_CanRetryDeadEndsAfterBulk)
                    {
                        m_CanRetryDeadEndsAfterBulk = false;
                        TryQueueDeadEndRecovery(deadEndNodes);
                    }
                }
            }

            // 3. Automated monitoring for new or structurally changed intersections
            UpdateNewIntersectionsMonitoring();

            // 2. Process active bulk / queued actions
            if (m_IsBulkRunning || m_PendingNodes.Count > 0 || m_Phase != BulkPhase.None)
            {
                UpdateBatchPipeline(fakePrefabRef);
            }
        }

        private void ResetPipelineState()
        {
            for (int i = 0; i < m_BatchEditEntities.Count; i++)
            {
                CleanupEditEntity(m_BatchEditEntities[i]);
            }

            m_PendingNodes.Clear();
            m_BatchNodes.Clear();
            m_BatchEditEntities.Clear();
            m_BatchStartSignatures.Clear();
            m_ActiveExternalEditNodes.Clear();
            m_ManualClearedVanillaNodes.Clear();
            m_SessionEdgeSignatures.Clear();
            m_EdgeBranchHashes.Clear();
            m_DeadEndRetryCounts.Clear();
            m_UpdatedCandidateSet.Clear();
            m_UpdatedCandidateList.Clear();
            m_UpdatedTriggerSource.Clear();
            m_VerifyAfterApplyFrames.Clear();
            m_VerifyWorkList.Clear();
            m_Phase = BulkPhase.None;
            m_PhaseWaitFrames = 0;
            m_BulkInitialWaitFrames = 0;
            m_PostBulkDeadEndCheckFrames = 0;
            m_JustLoadedFrames = 0;
            m_TotalNodesToProcess = 0;
            m_ProcessedNodes = 0;
            m_RestoredAccessCount = 0;
            m_CleanedCustomCount = 0;
            m_CanRetryDeadEndsAfterBulk = false;
            m_HasSeenInitialPass = false;

            if (!m_PendingQuery.IsEmptyIgnoreFilter)
            {
                EntityManager.RemoveComponent<TrafficSettingsPendingEvaluation>(m_PendingQuery);
            }
            if (!m_RefreshQuery.IsEmptyIgnoreFilter)
            {
                EntityManager.RemoveComponent<TrafficSettingsNeedsRefresh>(m_RefreshQuery);
            }

            if (m_IsBulkRunning)
            {
                m_IsBulkRunning = false;
                CoreInitializer.ShowResult(2, "Ready");
            }
        }

        private void CancelInFlightBatch(HashSet<Entity> excludeNodes, bool requeueRemaining)
        {
            for (int i = 0; i < m_BatchEditEntities.Count; i++)
            {
                CleanupEditEntity(m_BatchEditEntities[i]);
            }

            if (requeueRemaining)
            {
                for (int i = m_BatchNodes.Count - 1; i >= 0; i--)
                {
                    Entity batchNode = m_BatchNodes[i];
                    if (excludeNodes != null && excludeNodes.Contains(batchNode))
                    {
                        continue;
                    }

                    if (EntityManager.Exists(batchNode) &&
                        !EntityManager.HasComponent<Deleted>(batchNode) &&
                        !m_PendingNodes.Contains(batchNode))
                    {
                        m_PendingNodes.Insert(0, batchNode);
                    }
                }
            }

            if (excludeNodes != null)
            {
                foreach (Entity ex in excludeNodes)
                {
                    m_PendingNodes.RemoveAll(n => n == ex);
                    m_BatchStartSignatures.Remove(ex);
                    if (EntityManager.Exists(ex) && EntityManager.HasComponent<TrafficSettingsPendingEvaluation>(ex))
                    {
                        EntityManager.RemoveComponent<TrafficSettingsPendingEvaluation>(ex);
                    }
                }
            }

            m_BatchNodes.Clear();
            m_BatchEditEntities.Clear();
            m_BatchStartSignatures.Clear();
            m_Phase = BulkPhase.None;
            m_PhaseWaitFrames = 0;
        }

        private void UpdateBatchPipeline(Entity fakePrefabRef)
        {
            if (m_BulkInitialWaitFrames > 0)
            {
                m_BulkInitialWaitFrames--;
                return;
            }

            switch (m_Phase)
            {
                case BulkPhase.None:
                    StartNextBatch();
                    break;

                case BulkPhase.WaitingForConnectors:
                    CheckConnectorsReady();
                    break;

                case BulkPhase.Applying:
                    ApplyCurrentBatch(fakePrefabRef);
                    break;
            }
        }

        private void StartNextBatch()
        {
            m_BatchNodes.Clear();
            m_BatchEditEntities.Clear();
            m_PhaseWaitFrames = 0;

            int countToTake = math.min(BatchSize, m_PendingNodes.Count);
            if (countToTake == 0)
            {
                FinishBulkAction();
                return;
            }

            for (int i = 0; i < countToTake; i++)
            {
                Entity node = m_PendingNodes[i];
                if (!EntityManager.Exists(node) ||
                    EntityManager.HasComponent<Deleted>(node) ||
                    !TrafficSettingsNodeSelection.IsRealPublicIntersection(EntityManager, node))
                {
                    if (m_IsBulkRunning)
                    {
                        m_ProcessedNodes++;
                    }
                    continue;
                }

                Entity editEntity = EntityManager.CreateEntity();
                EntityManager.AddComponent<TrafficSettingsBatchEdit>(editEntity);
                EntityManager.AddComponentData(editEntity, new EditIntersection { node = node });
                EntityManager.AddComponent<EditLaneConnections>(editEntity);
                EntityManager.AddComponent<Updated>(editEntity);

                m_BatchNodes.Add(node);
                m_BatchEditEntities.Add(editEntity);
                m_BatchStartSignatures[node] = (
                    TrafficSettingsNodeSelection.ComputeTopologyHash(EntityManager, node),
                    TrafficSettingsNodeSelection.ComputeSessionEdgeSignature(EntityManager, node));
            }

            m_PendingNodes.RemoveRange(0, countToTake);

            if (m_BatchEditEntities.Count == 0)
            {
                if (m_PendingNodes.Count == 0)
                {
                    FinishBulkAction();
                }
                return;
            }

            m_Phase = BulkPhase.WaitingForConnectors;
        }

        private void ApplyNodeConnectionsDirectly(
            Entity node,
            Entity fakePrefabRef,
            Dictionary<LaneKey, (Entity ConnectorEntity, Connector Connector)> uniqueSourceConnectors,
            HashSet<LaneKey> unmanagedLanes,
            HashSet<LaneKey> existingCustomLanes,
            bool cleanCustomEnabled)
        {
            var existingByKey = new Dictionary<LaneKey, ModifiedLaneConnections>();
            var obsoleteConnEntities = new List<Entity>();

            if (EntityManager.HasBuffer<ModifiedLaneConnections>(node))
            {
                DynamicBuffer<ModifiedLaneConnections> existingBuffer = EntityManager.GetBuffer<ModifiedLaneConnections>(node);
                for (int i = 0; i < existingBuffer.Length; i++)
                {
                    ModifiedLaneConnections item = existingBuffer[i];
                    var key = new LaneKey(item.edgeEntity, item.laneIndex);
                    if (!existingByKey.ContainsKey(key))
                    {
                        existingByKey[key] = item;
                    }
                    else if (item.modifiedConnections != Entity.Null && EntityManager.Exists(item.modifiedConnections))
                    {
                        obsoleteConnEntities.Add(item.modifiedConnections);
                    }
                }
            }

            var newModLanes = new List<ModifiedLaneConnections>(uniqueSourceConnectors.Count);
            var visitedConns = new HashSet<Entity>();

            foreach (var kv in uniqueSourceConnectors)
            {
                LaneKey laneKey = kv.Key;
                Entity connectorEntity = kv.Value.ConnectorEntity;
                Connector connector = kv.Value.Connector;

                if (existingByKey.TryGetValue(laneKey, out ModifiedLaneConnections existingMod))
                {
                    existingByKey.Remove(laneKey);

                    if (unmanagedLanes.Contains(laneKey))
                    {
                        if (existingMod.modifiedConnections != Entity.Null && EntityManager.Exists(existingMod.modifiedConnections))
                        {
                            obsoleteConnEntities.Add(existingMod.modifiedConnections);
                        }
                        continue;
                    }

                    if (existingMod.modifiedConnections != Entity.Null &&
                        EntityManager.Exists(existingMod.modifiedConnections) &&
                        EntityManager.HasBuffer<GeneratedConnection>(existingMod.modifiedConnections))
                    {
                        newModLanes.Add(existingMod);
                        continue;
                    }
                }

                if (unmanagedLanes.Contains(laneKey))
                {
                    continue;
                }

                Entity connBufEntity = EntityManager.CreateEntity();
                EntityManager.AddComponentData(connBufEntity, new DataOwner(connector.node));
                EntityManager.AddComponentData(connBufEntity, new PrefabRef(fakePrefabRef));
                DynamicBuffer<GeneratedConnection> genConns = EntityManager.AddBuffer<GeneratedConnection>(connBufEntity);

                if (EntityManager.HasBuffer<TrafficLaneConnection>(connectorEntity))
                {
                    visitedConns.Clear();
                    using NativeArray<TrafficLaneConnection> laneConns =
                        EntityManager.GetBuffer<TrafficLaneConnection>(connectorEntity).ToNativeArray(Allocator.Temp);
                    for (int lc = 0; lc < laneConns.Length; lc++)
                    {
                        Entity connEntity = laneConns[lc].connection;
                        if (connEntity == Entity.Null ||
                            !visitedConns.Add(connEntity) ||
                            !EntityManager.Exists(connEntity) ||
                            !EntityManager.HasBuffer<Connection>(connEntity))
                        {
                            continue;
                        }

                        DynamicBuffer<Connection> conns = EntityManager.GetBuffer<Connection>(connEntity);
                        for (int c = 0; c < conns.Length; c++)
                        {
                            Connection conn = conns[c];
                            if (!conn.sourceEdge.Equals(conn.targetEdge))
                            {
                                genConns.Add(new GeneratedConnection
                                {
                                    sourceEntity = conn.sourceEdge,
                                    targetEntity = conn.targetEdge,
                                    laneIndexMap = new int2(connector.laneIndex, conn.targetNode.GetLaneIndex() & 0xFF),
                                    lanePositionMap = conn.lanePositionMap,
                                    carriagewayAndGroupIndexMap = conn.laneCarriagewayWithGroupIndexMap,
                                    method = conn.method,
                                    isUnsafe = conn.isUnsafe,
                                });
                            }
                        }
                    }
                }

                newModLanes.Add(new ModifiedLaneConnections
                {
                    edgeEntity = connector.edge,
                    laneIndex = connector.laneIndex,
                    lanePosition = connector.lanePosition,
                    carriagewayAndGroup = connector.carriagewayAndGroupIndex,
                    modifiedConnections = connBufEntity,
                });
            }

            foreach (var leftover in existingByKey)
            {
                bool keepManual = !cleanCustomEnabled && existingCustomLanes.Contains(leftover.Key);
                Entity connEnt = leftover.Value.modifiedConnections;
                if (keepManual && connEnt != Entity.Null && EntityManager.Exists(connEnt) && EntityManager.HasBuffer<GeneratedConnection>(connEnt))
                {
                    newModLanes.Add(leftover.Value);
                }
                else if (connEnt != Entity.Null && EntityManager.Exists(connEnt))
                {
                    obsoleteConnEntities.Add(connEnt);
                }
            }

            for (int i = 0; i < obsoleteConnEntities.Count; i++)
            {
                Entity obs = obsoleteConnEntities[i];
                if (EntityManager.Exists(obs) && !EntityManager.HasComponent<Deleted>(obs))
                {
                    EntityManager.AddComponentData(obs, default(Deleted));
                }
            }

            if (newModLanes.Count > 0)
            {
                DynamicBuffer<ModifiedLaneConnections> modBuf = EntityManager.HasBuffer<ModifiedLaneConnections>(node)
                    ? EntityManager.GetBuffer<ModifiedLaneConnections>(node)
                    : EntityManager.AddBuffer<ModifiedLaneConnections>(node);
                modBuf.ResizeUninitialized(newModLanes.Count);
                for (int i = 0; i < newModLanes.Count; i++)
                {
                    modBuf[i] = newModLanes[i];
                }

                if (!EntityManager.HasComponent<ModifiedConnections>(node))
                {
                    EntityManager.AddComponentData(node, default(ModifiedConnections));
                }
            }
            else if (EntityManager.HasBuffer<ModifiedLaneConnections>(node))
            {
                EntityManager.RemoveComponent<ModifiedLaneConnections>(node);
                if (EntityManager.HasComponent<ModifiedConnections>(node))
                {
                    EntityManager.RemoveComponent<ModifiedConnections>(node);
                }
            }

            if (!EntityManager.HasComponent<Updated>(node))
            {
                EntityManager.AddComponentData(node, default(Updated));
            }
        }

        private void CheckConnectorsReady()
        {
            m_PhaseWaitFrames++;

            bool allReady = true;
            for (int i = 0; i < m_BatchEditEntities.Count; i++)
            {
                Entity editEntity = m_BatchEditEntities[i];
                if (!EntityManager.Exists(editEntity) || !EntityManager.HasBuffer<ConnectorElement>(editEntity))
                {
                    allReady = false;
                    break;
                }
            }

            if (allReady)
            {
                m_Phase = BulkPhase.Applying;
                return;
            }

            if (m_PhaseWaitFrames >= ConnectorWaitTimeoutFrames)
            {
                CoreInitializer.LogDiag($"[BATCH_CONNECTOR_TIMEOUT] timedOutCount={m_BatchEditEntities.Count}");
                CancelInFlightBatch(null, requeueRemaining: false);
                if (m_PendingNodes.Count == 0)
                {
                    FinishBulkAction();
                }
            }
        }

        private readonly struct LaneKey : IEquatable<LaneKey>
        {
            public readonly Entity Edge;
            public readonly int LaneIndex;

            public LaneKey(Entity edge, int laneIndex)
            {
                Edge = edge;
                LaneIndex = laneIndex;
            }

            public bool Equals(LaneKey other) => Edge.Equals(other.Edge) && LaneIndex == other.LaneIndex;
            public override bool Equals(object obj) => obj is LaneKey other && Equals(other);
            public override int GetHashCode() => unchecked((Edge.GetHashCode() * 397) ^ LaneIndex);
        }

        private void ApplyCurrentBatch(Entity fakePrefabRef)
        {
            CompleteDependency();

            for (int i = 0; i < m_BatchEditEntities.Count; i++)
            {
                Entity editEntity = m_BatchEditEntities[i];
                Entity node = m_BatchNodes[i];

                if (!EntityManager.Exists(editEntity) ||
                    !EntityManager.Exists(node) ||
                    EntityManager.HasComponent<Deleted>(node) ||
                    !EntityManager.HasBuffer<ConnectorElement>(editEntity) ||
                    !TrafficSettingsNodeSelection.IsRealPublicIntersection(EntityManager, node))
                {
                    m_BatchStartSignatures.Remove(node);
                    if (EntityManager.Exists(node) && !EntityManager.HasComponent<Deleted>(node))
                    {
                        SetKnownNode(node, TrafficSettingsNodeSelection.ComputeTopologyHash(EntityManager, node));
                    }
                    CleanupEditEntity(editEntity);
                    if (m_IsBulkRunning)
                    {
                        m_ProcessedNodes++;
                    }
                    continue;
                }

                int batchNowHash = TrafficSettingsNodeSelection.ComputeTopologyHash(EntityManager, node);
                int batchNowSess = TrafficSettingsNodeSelection.ComputeSessionEdgeSignature(EntityManager, node);
                if (m_BatchStartSignatures.TryGetValue(node, out var startSigs) &&
                    (startSigs.TopoHash != batchNowHash || startSigs.SessionSig != batchNowSess))
                {
                    m_BatchStartSignatures.Remove(node);
                    CleanupEditEntity(editEntity);
                    SetKnownNode(node, batchNowHash);
                    if (!EntityManager.HasComponent<TrafficSettingsPendingEvaluation>(node))
                    {
                        EntityManager.AddComponentData(node, new TrafficSettingsPendingEvaluation
                        {
                            FramesRemaining = SettleFrames,
                            WasNewlyCreated = 0,
                        });
                    }
                    if (m_IsBulkRunning)
                    {
                        m_ProcessedNodes++;
                    }
                    CoreInitializer.LogDiag($"[BATCH_ABORT_STALE] node={TrafficSettingsDiagnostics.FormatEntity(node)} old=({startSigs.TopoHash},{startSigs.SessionSig}) now=({batchNowHash},{batchNowSess})");
                    continue;
                }
                m_BatchStartSignatures.Remove(node);

                // Acquire fresh lookups per node iteration (Playback/DestroyEntity below mutate archetype state)
                var edgeData = GetComponentLookup<Edge>(true);
                var curveData = GetComponentLookup<Curve>(true);
                var deletedData = GetComponentLookup<Deleted>(true);
                var ownerData = GetComponentLookup<Owner>(true);
                var connectorData = GetComponentLookup<Connector>(true);
                var connectionsBuffer = GetBufferLookup<Connection>(true);
                var connectorElementBuffer = GetBufferLookup<ConnectorElement>(true);
                var modifiedConnectionBuffer = GetBufferLookup<ModifiedLaneConnections>(true);
                var generatedConnectionBuffer = GetBufferLookup<GeneratedConnection>(true);
                var connectedEdgeBuffer = GetBufferLookup<ConnectedEdge>(true);
                var laneConnectionsBuffer = GetBufferLookup<TrafficLaneConnection>(false);

                    bool wasAlreadyCustomized = TrafficSettingsNodeSelection.HasCustomLaneOverrides(EntityManager, node) &&
                                                !EntityManager.HasComponent<TrafficSettingsAutoManaged>(node);

                    // Build lookup of which lanes already have custom overrides (for preserving manual lanes
                    // while still cleaning newly joined road lanes at an existing customized intersection).
                    var existingCustomLanes = new HashSet<LaneKey>();
                    if (wasAlreadyCustomized && modifiedConnectionBuffer.HasBuffer(node))
                    {
                        DynamicBuffer<ModifiedLaneConnections> existingMods = modifiedConnectionBuffer[node];
                        for (int emIdx = 0; emIdx < existingMods.Length; emIdx++)
                        {
                            existingCustomLanes.Add(new LaneKey(existingMods[emIdx].edgeEntity, existingMods[emIdx].laneIndex));
                        }
                    }

                    // Pre-scan connectors:
                    // 1. Identify lanes to leave vanilla (pure track lanes, pure bike lanes, Owner driveway edges).
                    // 2. Save track connections for shared Road+Track lanes.
                    // 3. Detect whether the intersection actually has any removable unsafe turns or U-turns.
                    var unmanagedLanes = new HashSet<LaneKey>();
                    var originalTrackConnections = new Dictionary<LaneKey, List<GeneratedConnection>>();
                    bool hasAnyRemovableConnection = false;
                    bool cleanCustomEnabled = CoreInitializer.GetCleanCustomIntersections?.Invoke() ?? true;
                    int sourceLaneCount = 0;
                    int unmanagedOwnerCount = 0;
                    int unmanagedPureTrackCount = 0;
                    int unmanagedPureBikeCount = 0;
                    int unmanagedTrackOnlyConnCount = 0;
                    int sawUnsafeConnCount = 0;
                    int sawUTurnConnCount = 0;

                    var laneCapsByKey = new Dictionary<TrafficSettingsNodeSelection.TargetLaneKey, TrafficSettingsNodeSelection.LaneDirectionCaps>();
                    TrafficSettingsNodeSelection.CollectNodeLaneCaps(EntityManager, node, laneCapsByKey);
                    var bikeOnlySourcesWithBikeToBike = new HashSet<LaneKey>();
                    var bikeOnlySourcesWithSafeSharedExit = new HashSet<LaneKey>();
                    var bikeOnlyTargetsWithBikeInput = new HashSet<TrafficSettingsNodeSelection.TargetLaneKey>();

                    // Deduplicate Source vs TwoWay connectors cleanly: GenerateConnectorsSystem creates
                    // one ConnectorType.TwoWay from source positions (first, with outgoing Connection buffers)
                    // and a second ConnectorType.TwoWay from target positions.
                    var uniqueSourceConnectors = new Dictionary<LaneKey, (Entity ConnectorEntity, Connector Connector)>();
                    DynamicBuffer<ConnectorElement> connectorElements = connectorElementBuffer[editEntity];
                    int connTotalCount = connectorElements.Length;
                    for (int cIdx = 0; cIdx < connectorElements.Length; cIdx++)
                    {
                        Entity connectorEntity = connectorElements[cIdx].entity;
                        if (!connectorData.HasComponent(connectorEntity))
                        {
                            continue;
                        }

                        Connector connector = connectorData[connectorEntity];
                        if ((connector.connectorType != ConnectorType.Source && connector.connectorType != ConnectorType.TwoWay) ||
                            !laneConnectionsBuffer.HasBuffer(connectorEntity))
                        {
                            continue;
                        }

                        var key = new LaneKey(connector.edge, connector.laneIndex);
                        if (!uniqueSourceConnectors.TryGetValue(key, out var existingEntry))
                        {
                            uniqueSourceConnectors[key] = (connectorEntity, connector);
                        }
                        else if (laneConnectionsBuffer[existingEntry.ConnectorEntity].Length == 0 &&
                                 laneConnectionsBuffer[connectorEntity].Length > 0)
                        {
                            uniqueSourceConnectors[key] = (connectorEntity, connector);
                        }
                    }

                    foreach (var kv in uniqueSourceConnectors)
                    {
                        Entity connectorEntity = kv.Value.ConnectorEntity;
                        Connector connector = kv.Value.Connector;

                        var srcTargetKey = new TrafficSettingsNodeSelection.TargetLaneKey(connector.edge, connector.laneIndex);
                        if (!laneCapsByKey.TryGetValue(srcTargetKey, out var srcCaps) || srcCaps.SupportsCar || !srcCaps.SupportsBike)
                        {
                            continue;
                        }

                        LaneKey srcLaneKey = kv.Key;
                        DynamicBuffer<TrafficLaneConnection> laneConns = laneConnectionsBuffer[connectorEntity];
                        for (int lc = 0; lc < laneConns.Length; lc++)
                        {
                            Entity connEntity = laneConns[lc].connection;
                            if (!connectionsBuffer.HasBuffer(connEntity))
                            {
                                continue;
                            }

                            DynamicBuffer<Connection> conns = connectionsBuffer[connEntity];
                            for (int c = 0; c < conns.Length; c++)
                            {
                                Connection conn = conns[c];
                                if ((conn.method & PathMethod.Bicycle) == 0 ||
                                    TrafficSettingsNodeSelection.IsUTurn(conn.sourceEdge, conn.targetEdge, node, edgeData, curveData))
                                {
                                    continue;
                                }

                                var tgtKey = new TrafficSettingsNodeSelection.TargetLaneKey(conn.targetEdge, conn.targetNode.GetLaneIndex() & 0xFF);
                                if (laneCapsByKey.TryGetValue(tgtKey, out var tgtCaps) && !tgtCaps.SupportsCar && tgtCaps.SupportsBike)
                                {
                                    bikeOnlySourcesWithBikeToBike.Add(srcLaneKey);
                                    bikeOnlyTargetsWithBikeInput.Add(tgtKey);
                                }
                                else if (!conn.isUnsafe)
                                {
                                    bikeOnlySourcesWithSafeSharedExit.Add(srcLaneKey);
                                }
                            }
                        }
                    }

                    foreach (var kv in uniqueSourceConnectors)
                    {
                        Entity connectorEntity = kv.Value.ConnectorEntity;
                        Connector connector = kv.Value.Connector;

                        sourceLaneCount++;
                        LaneKey laneKey = kv.Key;

                        // Leave Owner driveway edges, pure track lanes, and isolated BicyclesOnly lanes that have
                        // neither bike-to-bike exits nor safe shared exits unmanaged (never force BicyclesOnly->Car merges).
                        bool isOwnerEdge = ownerData.HasComponent(connector.edge);
                        bool isPureTrackGroup = (connector.vehicleGroup & VehicleGroup.TrackGroup) != 0 &&
                                                (connector.vehicleGroup & (VehicleGroup.Car | VehicleGroup.Bike | VehicleGroup.Highway)) == 0;
                        bool hasSrcCaps = laneCapsByKey.TryGetValue(
                            new TrafficSettingsNodeSelection.TargetLaneKey(connector.edge, connector.laneIndex),
                            out var laneCaps);
                        bool isBikeOnlySource = hasSrcCaps && !laneCaps.SupportsCar && laneCaps.SupportsBike;
                        bool isBikeOnlyWithBikeToBike = isBikeOnlySource && bikeOnlySourcesWithBikeToBike.Contains(laneKey);
                        bool isPureCrossUnsafeBikeOnly = isBikeOnlySource &&
                                                         !isBikeOnlyWithBikeToBike &&
                                                         !bikeOnlySourcesWithSafeSharedExit.Contains(laneKey);

                        if ((isOwnerEdge || isPureTrackGroup || isPureCrossUnsafeBikeOnly) && !existingCustomLanes.Contains(laneKey))
                        {
                            if (isOwnerEdge) unmanagedOwnerCount++;
                            if (isPureTrackGroup) unmanagedPureTrackCount++;
                            if (isPureCrossUnsafeBikeOnly) unmanagedPureBikeCount++;
                            unmanagedLanes.Add(laneKey);
                            continue;
                        }

                        if (!laneConnectionsBuffer.HasBuffer(connectorEntity))
                        {
                            continue;
                        }

                        bool isExistingManualLane = existingCustomLanes.Contains(laneKey);
                        DynamicBuffer<TrafficLaneConnection> laneConns = laneConnectionsBuffer[connectorEntity];
                        bool hasOnlyTrackConns = laneConns.Length > 0;
                        int nonUTurnVehicleCount = 0;
                        int unsafeNonUTurnVehicleCount = 0;
                        int uTurnVehicleCount = 0;

                        for (int lc = 0; lc < laneConns.Length; lc++)
                        {
                            Entity connEntity = laneConns[lc].connection;
                            if (!connectionsBuffer.HasBuffer(connEntity))
                            {
                                continue;
                            }

                            DynamicBuffer<Connection> conns = connectionsBuffer[connEntity];
                            for (int c = 0; c < conns.Length; c++)
                            {
                                Connection conn = conns[c];
                                bool hasTrack = (conn.method & PathMethod.Track) != 0;
                                bool hasRoad = (conn.method & PathMethod.Road) != 0;
                                bool hasVehicle = (conn.method & (PathMethod.Road | PathMethod.Bicycle)) != 0;

                                if (!hasTrack || hasVehicle)
                                {
                                    hasOnlyTrackConns = false;
                                }

                                bool isUTurn = hasVehicle && TrafficSettingsNodeSelection.IsUTurn(conn.sourceEdge, conn.targetEdge, node, edgeData, curveData);
                                if (hasVehicle && conn.isUnsafe) sawUnsafeConnCount++;
                                if (isUTurn) sawUTurnConnCount++;
                                if (hasVehicle)
                                {
                                    if (isUTurn)
                                    {
                                        uTurnVehicleCount++;
                                    }
                                    else
                                    {
                                        nonUTurnVehicleCount++;
                                        var tgtKey = new TrafficSettingsNodeSelection.TargetLaneKey(conn.targetEdge, conn.targetNode.GetLaneIndex() & 0xFF);
                                        if (conn.isUnsafe)
                                        {
                                            unsafeNonUTurnVehicleCount++;
                                        }
                                        else if (isBikeOnlyWithBikeToBike &&
                                                 (conn.method & PathMethod.Bicycle) != 0 &&
                                                 laneCapsByKey.TryGetValue(tgtKey, out var tgtCaps) &&
                                                 tgtCaps.SupportsCar)
                                        {
                                            // Safe cross-type merge from a BicyclesOnly lane onto a car lane when bike-to-bike exists.
                                            unsafeNonUTurnVehicleCount++;
                                        }
                                        else if (hasSrcCaps &&
                                                 laneCaps.SupportsCar &&
                                                 (conn.method & PathMethod.Bicycle) != 0 &&
                                                 bikeOnlyTargetsWithBikeInput.Contains(tgtKey))
                                        {
                                            // Cross-type Car+Bike -> BicyclesOnly merge into a target already served bike-to-bike.
                                            unsafeNonUTurnVehicleCount++;
                                        }
                                    }
                                }

                                if (hasTrack)
                                {
                                    // Preserve track connections for shared Road+Track lanes; if unsafe/U-turn for vehicles,
                                    // strip Road/Bicycle permissions here so only Track remains.
                                    PathMethod trackMethod = hasVehicle && (isUTurn || conn.isUnsafe)
                                        ? (conn.method & PathMethod.Track)
                                        : conn.method;

                                    if (trackMethod != default)
                                    {
                                        if (!originalTrackConnections.TryGetValue(laneKey, out var list))
                                        {
                                            list = new List<GeneratedConnection>();
                                            originalTrackConnections[laneKey] = list;
                                        }

                                        list.Add(new GeneratedConnection
                                        {
                                            sourceEntity = conn.sourceEdge,
                                            targetEntity = conn.targetEdge,
                                            laneIndexMap = new int2(connector.laneIndex, conn.targetNode.GetLaneIndex() & 0xFF),
                                            lanePositionMap = conn.lanePositionMap,
                                            carriagewayAndGroupIndexMap = conn.laneCarriagewayWithGroupIndexMap,
                                            method = trackMethod,
                                            isUnsafe = hasRoad && !isUTurn && conn.isUnsafe,
                                        });
                                    }
                                }
                            }
                        }

                        if (hasOnlyTrackConns && originalTrackConnections.ContainsKey(laneKey))
                        {
                            unmanagedTrackOnlyConnCount++;
                            unmanagedLanes.Add(laneKey);
                        }
                        else if ((nonUTurnVehicleCount == 0 && uTurnVehicleCount > 0) ||
                                 (nonUTurnVehicleCount == 0 && uTurnVehicleCount == 0 && !originalTrackConnections.ContainsKey(laneKey)))
                        {
                            // Cul-de-sac / converging one-ways / empty source lanes: leave vanilla so RemoveUTurns never writes an empty override
                            unmanagedLanes.Add(laneKey);
                        }
                        else if ((unsafeNonUTurnVehicleCount > 0 || (uTurnVehicleCount > 0 && nonUTurnVehicleCount > 0)) &&
                                 (!isExistingManualLane || cleanCustomEnabled))
                        {
                            hasAnyRemovableConnection = true;
                        }
                    }

                    // Skip writing ModifiedConnections / ModifiedLaneConnections completely when the intersection
                    // already has zero removable U-turns / unsafe turns (prevents savegame bloat).
                    if (!hasAnyRemovableConnection)
                    {
                        if (!wasAlreadyCustomized && EntityManager.HasComponent<TrafficSettingsAutoManaged>(node))
                        {
                            EntityManager.RemoveComponent<TrafficSettingsAutoManaged>(node);
                        }
                        SetKnownNode(node, TrafficSettingsNodeSelection.ComputeTopologyHash(EntityManager, node));
                        SubLaneStats preStats = TrafficSettingsDiagnostics.InspectLiveSubLanes(EntityManager, node);
                        if (!m_IsBulkRunning || preStats.UnsafeCarSubLanes > 0 || preStats.UTurnCarSubLanes > 0 ||
                            preStats.UnsafeBikeSubLanes > 0 || preStats.UTurnBikeSubLanes > 0)
                        {
                            CoreInitializer.LogDiag($"[BATCH_SKIP_NONE_REMOVABLE] bulk={m_IsBulkRunning} wasCustom={wasAlreadyCustomized} src={sourceLaneCount} connTotal={connTotalCount} unmg(own={unmanagedOwnerCount},trk={unmanagedPureTrackCount},bik={unmanagedPureBikeCount},trkOnly={unmanagedTrackOnlyConnCount}) sawUnsafe={sawUnsafeConnCount} sawUTurn={sawUTurnConnCount} {TrafficSettingsDiagnostics.DescribeNodeFull(EntityManager, node, m_SessionEdgeSignatures)}");
                            if (preStats.UnsafeCarSubLanes > 0 || preStats.UTurnCarSubLanes > 0 ||
                                preStats.UnsafeBikeSubLanes > 0 || preStats.UTurnBikeSubLanes > 0)
                            {
                                SchedulePostApplyVerify(node);
                            }
                        }
                        CleanupEditEntity(editEntity);
                        m_ProcessedNodes++;
                        continue;
                    }

                // Direct single-pass builder (replaces LaneConnectorToolSystem.ApplyLaneConnectionsActionJob):
                // - Handles BOTH ConnectorType.Source AND ConnectorType.TwoWay lanes uniformly
                // - Skips creating throwaway entities for unmanagedLanes upfront
                // - Marks ONLY node + its connected edges Updated (no neighbor-intersection Updated cascades)
                ApplyNodeConnectionsDirectly(
                    node,
                    fakePrefabRef,
                    uniqueSourceConnectors,
                    unmanagedLanes,
                    existingCustomLanes,
                    cleanCustomEnabled);

                // Post-processing:
                // 1. Strip unsafe road/bicycle connections and geometric U-turns (splitting Road+Track to Track-only).
                // 2. Restore preserved track connections on shared Road+Track lanes.
                // 3. Preserve empty connection buffers on managed lanes so Traffic forbids illegal/unsafe turns.
                if (EntityManager.HasBuffer<ModifiedLaneConnections>(node))
                {
                    // Strip unsafe road connections and U-turns while preventing dead ends on source lanes and target edges
                    TrafficSettingsNodeSelection.FilterNodeUnsafeAndUTurns(
                        EntityManager,
                        node,
                        (edge, laneIdx) => cleanCustomEnabled || !existingCustomLanes.Contains(new LaneKey(edge, laneIdx)),
                        stripInvalidEdges: true);

                    DynamicBuffer<ModifiedLaneConnections> modLanes = EntityManager.GetBuffer<ModifiedLaneConnections>(node);
                    for (int m = modLanes.Length - 1; m >= 0; m--)
                    {
                        ModifiedLaneConnections modLane = modLanes[m];
                        LaneKey laneKey = new LaneKey(modLane.edgeEntity, modLane.laneIndex);
                        Entity connEntity = modLane.modifiedConnections;

                        if (connEntity == Entity.Null || !EntityManager.Exists(connEntity) || !EntityManager.HasBuffer<GeneratedConnection>(connEntity))
                        {
                            continue;
                        }

                        DynamicBuffer<GeneratedConnection> genConns = EntityManager.GetBuffer<GeneratedConnection>(connEntity);
                        bool skipUnsafeOnExistingCustomLane = existingCustomLanes.Contains(laneKey) && !cleanCustomEnabled;

                        // Restore any tram/track connections on shared Road+Track lanes
                        if (originalTrackConnections.TryGetValue(laneKey, out var trackList))
                        {
                            for (int t = 0; t < trackList.Count; t++)
                            {
                                GeneratedConnection trackConn = trackList[t];
                                if ((trackConn.method & PathMethod.Road) != 0 && trackConn.isUnsafe && !skipUnsafeOnExistingCustomLane)
                                {
                                    trackConn.method &= ~(PathMethod.Road | PathMethod.Bicycle);
                                    trackConn.isUnsafe = false;
                                }

                                if (trackConn.method == default)
                                {
                                    continue;
                                }

                                bool exists = false;
                                for (int g = 0; g < genConns.Length; g++)
                                {
                                    if (genConns[g].sourceEntity == trackConn.sourceEntity &&
                                        genConns[g].targetEntity == trackConn.targetEntity &&
                                        genConns[g].laneIndexMap.Equals(trackConn.laneIndexMap))
                                    {
                                        exists = true;
                                        break;
                                    }
                                }
                                if (!exists)
                                {
                                    genConns.Add(trackConn);
                                }
                            }
                        }
                    }

                    bool hasRemainingModLanes = modLanes.Length > 0;

                    if (!hasRemainingModLanes)
                    {
                        EntityManager.RemoveComponent<ModifiedLaneConnections>(node);
                        if (EntityManager.HasComponent<ModifiedConnections>(node))
                        {
                            EntityManager.RemoveComponent<ModifiedConnections>(node);
                        }
                        if (EntityManager.HasComponent<TrafficSettingsAutoManaged>(node))
                        {
                            EntityManager.RemoveComponent<TrafficSettingsAutoManaged>(node);
                        }
                    }
                    else if (!wasAlreadyCustomized && !EntityManager.HasComponent<TrafficSettingsAutoManaged>(node))
                    {
                        EntityManager.AddComponent<TrafficSettingsAutoManaged>(node);
                    }
                }

                SetKnownNode(node, TrafficSettingsNodeSelection.ComputeTopologyHash(EntityManager, node));
                ScheduleNetworkRefresh(node);
                SchedulePostApplyVerify(node);
                CleanupEditEntity(editEntity);
                m_ProcessedNodes++;
                if (!m_IsBulkRunning)
                {
                    CoreInitializer.LogInfo($"Auto-cleaned unsafe connections on intersection {node}.");
                    CoreInitializer.LogDiag($"[BATCH_APPLIED] wasCustom={wasAlreadyCustomized} cleanCustom={cleanCustomEnabled} src={sourceLaneCount} connTotal={connTotalCount} unmg(own={unmanagedOwnerCount},trk={unmanagedPureTrackCount},bik={unmanagedPureBikeCount},trkOnly={unmanagedTrackOnlyConnCount}) sawUnsafe={sawUnsafeConnCount} sawUTurn={sawUTurnConnCount} {TrafficSettingsDiagnostics.DescribeNodeFull(EntityManager, node, m_SessionEdgeSignatures)}");
                }
            }

            m_BatchNodes.Clear();
            m_BatchEditEntities.Clear();
            m_Phase = BulkPhase.None;

            if (m_IsBulkRunning)
            {
                CoreInitializer.ShowBusy($"Cleaning unsafe connections ({m_ProcessedNodes} / {m_TotalNodesToProcess})...");
            }

            if (m_PendingNodes.Count == 0)
            {
                FinishBulkAction();
            }
        }

        private void FinishBulkAction()
        {
            if (m_IsBulkRunning)
            {
                m_IsBulkRunning = false;
                string msg = $"Cleaned {m_ProcessedNodes} intersections and {m_CleanedCustomCount} custom intersections. Restored {m_RestoredAccessCount} driveway accesses.";
                CoreInitializer.ShowResult(2, msg);
                CoreInitializer.LogInfo(msg);
                m_PostBulkDeadEndCheckFrames = 10;
            }

            m_PendingNodes.Clear();
            m_BatchNodes.Clear();
            m_BatchEditEntities.Clear();
            m_Phase = BulkPhase.None;
            m_PhaseWaitFrames = 0;
            m_BulkInitialWaitFrames = 0;
            m_TotalNodesToProcess = 0;
            m_ProcessedNodes = 0;
            m_RestoredAccessCount = 0;
            m_CleanedCustomCount = 0;
        }

        private Entity GetDeadEndIconPrefab()
        {
            using EntityQuery trafficCfgQuery = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<TrafficConfigurationData>());
            return !trafficCfgQuery.IsEmptyIgnoreFilter
                ? trafficCfgQuery.GetSingleton<TrafficConfigurationData>().m_DeadEndNotification
                : Entity.Null;
        }

        private void TryQueueDeadEndRecovery(HashSet<Entity> deadEndNodes)
        {
            if (deadEndNodes == null || deadEndNodes.Count == 0 || m_IsBulkRunning)
            {
                return;
            }

            Entity deadEndIconPrefab = GetDeadEndIconPrefab();
            bool cleanCustom = CoreInitializer.GetCleanCustomIntersections?.Invoke() ?? true;
            int recoveredCount = 0;

            foreach (Entity node in deadEndNodes)
            {
                if (TrafficSettingsNodeSelection.IsRealPublicIntersection(EntityManager, node) &&
                    TrafficSettingsNodeSelection.RepairStaleOverridesAndDeadEnds(EntityManager, node, deadEndIconPrefab, cleanCustom))
                {
                    SetKnownNode(node, TrafficSettingsNodeSelection.ComputeTopologyHash(EntityManager, node));
                    ScheduleNetworkRefresh(node);
                    EnqueuePendingNode(node);
                    recoveredCount++;
                }
            }

            if (recoveredCount > 0)
            {
                m_BulkInitialWaitFrames = 4;
                m_IsBulkRunning = true;
                m_TotalNodesToProcess = m_PendingNodes.Count;
                m_ProcessedNodes = 0;
                m_Phase = BulkPhase.None;
                m_PhaseWaitFrames = 0;
                CoreInitializer.LogInfo($"Rebuilding {recoveredCount} intersections that reported dead-end notifications.");
                CoreInitializer.LogDiag($"[DEAD_END_RECOVERY] recoveredNodes={recoveredCount}");
            }
        }

        private void SetKnownNode(Entity node, int topologyHash)
        {
            if (!EntityManager.Exists(node) || EntityManager.HasComponent<Deleted>(node))
            {
                return;
            }

            var known = new TrafficSettingsKnownNode { TopologyHash = topologyHash };
            if (EntityManager.HasComponent<TrafficSettingsKnownNode>(node))
            {
                EntityManager.SetComponentData(node, known);
            }
            else
            {
                EntityManager.AddComponentData(node, known);
            }

            m_SessionEdgeSignatures[node] = TrafficSettingsNodeSelection.ComputeSessionEdgeSignature(EntityManager, node);
            m_EdgeBranchHashes[node] = TrafficSettingsNodeSelection.ComputeTopologyHash(EntityManager, node, includeNodeSignals: false);
        }

        private void EnqueuePendingNode(Entity node)
        {
            if (!m_PendingNodes.Contains(node) && !m_BatchNodes.Contains(node))
            {
                m_PendingNodes.Add(node);
            }
        }

        private void SchedulePostApplyVerify(Entity node)
        {
            if (EntityManager.Exists(node) && !EntityManager.HasComponent<Deleted>(node))
            {
                m_VerifyAfterApplyFrames[node] = 5;
            }
        }

        private void TickPostApplyVerifications()
        {
            if (m_VerifyAfterApplyFrames.Count == 0)
            {
                return;
            }

            m_VerifyWorkList.Clear();
            foreach (var kv in m_VerifyAfterApplyFrames)
            {
                m_VerifyWorkList.Add(kv.Key);
            }

            for (int i = 0; i < m_VerifyWorkList.Count; i++)
            {
                Entity node = m_VerifyWorkList[i];
                if (!EntityManager.Exists(node) || EntityManager.HasComponent<Deleted>(node))
                {
                    m_VerifyAfterApplyFrames.Remove(node);
                    continue;
                }

                // Wait until refresh / pending settle is complete before reading live SubLanes
                if (EntityManager.HasComponent<TrafficSettingsNeedsRefresh>(node) ||
                    EntityManager.HasComponent<TrafficSettingsPendingEvaluation>(node) ||
                    m_PendingNodes.Contains(node) ||
                    m_BatchNodes.Contains(node))
                {
                    continue;
                }

                int remaining = m_VerifyAfterApplyFrames[node];
                if (remaining > 1)
                {
                    m_VerifyAfterApplyFrames[node] = remaining - 1;
                    continue;
                }

                m_VerifyAfterApplyFrames.Remove(node);

                if (TrafficSettingsNodeSelection.HasCustomLaneOverrides(EntityManager, node) &&
                    TrafficSettingsNodeSelection.RepairStaleOverridesAndDeadEnds(EntityManager, node, GetDeadEndIconPrefab(), cleanCustom: true, allowCustomDeadEndRepair: true))
                {
                    SetKnownNode(node, TrafficSettingsNodeSelection.ComputeTopologyHash(EntityManager, node));
                    ScheduleNetworkRefresh(node);
                    m_DeadEndRetryCounts.TryGetValue(node, out int retries);
                    bool autoRemoveNew = CoreInitializer.GetRemoveUnsafeOnNewIntersections?.Invoke() ?? true;
                    if (retries < 1 && autoRemoveNew && !m_ManualClearedVanillaNodes.Contains(node) &&
                        TrafficSettingsNodeSelection.IsRealPublicIntersection(EntityManager, node) &&
                        !EntityManager.HasComponent<TrafficSettingsPendingEvaluation>(node))
                    {
                        m_DeadEndRetryCounts[node] = retries + 1;
                        EntityManager.AddComponentData(node, new TrafficSettingsPendingEvaluation
                        {
                            FramesRemaining = 4,
                            WasNewlyCreated = 0,
                        });
                    }
                    CoreInitializer.LogDiag($"[POST_APPLY_DEAD_END_RECOVERED] retry={retries < 1} {TrafficSettingsDiagnostics.DescribeNodeFull(EntityManager, node, m_SessionEdgeSignatures)}");
                    continue;
                }

                SubLaneStats stats = TrafficSettingsDiagnostics.InspectLiveSubLanes(EntityManager, node);
                if (stats.UnsafeCarSubLanes > 0 || stats.UTurnCarSubLanes > 0 ||
                    stats.UnsafeBikeSubLanes > 0 || stats.UTurnBikeSubLanes > 0)
                {
                    CoreInitializer.LogDiag($"[POST_APPLY_STILL_UNSAFE] {TrafficSettingsDiagnostics.DescribeNodeFull(EntityManager, node, m_SessionEdgeSignatures)} {TrafficSettingsDiagnostics.DescribeUnsafeDetails(EntityManager, node)}");
                }
                else
                {
                    CoreInitializer.LogDiag($"[POST_APPLY_VERIFIED_CLEAN] node={TrafficSettingsDiagnostics.FormatEntity(node)} carSubLanes={stats.TotalCarSubLanes} track={stats.TrackSubLanes} bike={stats.BikeSubLanes}");
                }
            }
        }

        private void BaselineAllNodes(string reason)
        {
            if (m_NodeQuery.IsEmptyIgnoreFilter)
            {
                return;
            }

            using NativeArray<Entity> allNodes = m_NodeQuery.ToEntityArray(Allocator.Temp);
            using NativeList<Entity> orphanedAutoNodes = new NativeList<Entity>(Allocator.Temp);
            using NativeList<Entity> lightRemovedBaselineNodes = new NativeList<Entity>(Allocator.Temp);
            int autoCount = 0;
            int customCount = 0;
            int existingUnsafeRealPublic = 0;
            for (int i = 0; i < allNodes.Length; i++)
            {
                Entity node = allNodes[i];
                bool hasCustom = TrafficSettingsNodeSelection.HasCustomLaneOverrides(EntityManager, node);
                bool hasAuto = EntityManager.HasComponent<TrafficSettingsAutoManaged>(node);
                if (hasAuto && !hasCustom && reason == "OnGameLoadingComplete")
                {
                    orphanedAutoNodes.Add(node);
                    hasAuto = false;
                }

                if (!EntityManager.HasComponent<TrafficLights>(node) &&
                    HasRemoveTrafficLightsFlag(node) &&
                    !EntityManager.HasComponent<TrafficSettingsKeepLightsRemoved>(node))
                {
                    lightRemovedBaselineNodes.Add(node);
                }

                int hash = TrafficSettingsNodeSelection.ComputeTopologyHash(EntityManager, node);
                SetKnownNode(node, hash);

                if (hasAuto) autoCount++;
                if (hasCustom) customCount++;
                if (TrafficSettingsNodeSelection.IsRealPublicIntersection(EntityManager, node))
                {
                    SubLaneStats stats = TrafficSettingsDiagnostics.InspectLiveSubLanes(EntityManager, node);
                    if (stats.UnsafeCarSubLanes > 0 || stats.UTurnCarSubLanes > 0)
                    {
                        existingUnsafeRealPublic++;
                    }
                }
            }

            for (int i = 0; i < lightRemovedBaselineNodes.Length; i++)
            {
                Entity lightNode = lightRemovedBaselineNodes[i];
                if (EntityManager.Exists(lightNode) && !EntityManager.HasComponent<TrafficSettingsKeepLightsRemoved>(lightNode))
                {
                    EntityManager.AddComponent<TrafficSettingsKeepLightsRemoved>(lightNode);
                }
            }

            for (int i = 0; i < orphanedAutoNodes.Length; i++)
            {
                Entity orphan = orphanedAutoNodes[i];
                if (EntityManager.Exists(orphan) && EntityManager.HasComponent<TrafficSettingsAutoManaged>(orphan))
                {
                    EntityManager.RemoveComponent<TrafficSettingsAutoManaged>(orphan);
                }
            }

            CoreInitializer.LogDiag($"[BASELINE] reason={reason} totalNodes={allNodes.Length} autoManaged={autoCount} withOverrides={customCount} existingUnsafeRealPublic={existingUnsafeRealPublic}");
        }

        private void MarkUnknownNodesAsKnown()
        {
            if (m_UnknownNodeQuery.IsEmptyIgnoreFilter)
            {
                return;
            }

            using NativeArray<Entity> unknownNodes = m_UnknownNodeQuery.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < unknownNodes.Length; i++)
            {
                Entity node = unknownNodes[i];
                int hash = TrafficSettingsNodeSelection.ComputeTopologyHash(EntityManager, node);
                SetKnownNode(node, hash);
            }
        }

        private void CollectUpdatedCandidateNodes()
        {
            m_UpdatedCandidateSet.Clear();
            m_UpdatedCandidateList.Clear();
            m_UpdatedTriggerSource.Clear();

            if (m_UpdatedNodeQuery.IsEmptyIgnoreFilter && m_UpdatedEdgeQuery.IsEmptyIgnoreFilter)
            {
                return;
            }

            if (!m_UpdatedNodeQuery.IsEmptyIgnoreFilter)
            {
                using NativeArray<Entity> nodes = m_UpdatedNodeQuery.ToEntityArray(Allocator.Temp);
                for (int i = 0; i < nodes.Length; i++)
                {
                    Entity node = nodes[i];
                    m_UpdatedTriggerSource[node] = "Node";
                    if (m_UpdatedCandidateSet.Add(node))
                    {
                        m_UpdatedCandidateList.Add(node);
                    }
                }
            }

            if (!m_UpdatedEdgeQuery.IsEmptyIgnoreFilter)
            {
                using NativeArray<Entity> edges = m_UpdatedEdgeQuery.ToEntityArray(Allocator.Temp);
                for (int i = 0; i < edges.Length; i++)
                {
                    Entity edgeEntity = edges[i];
                    if (!EntityManager.Exists(edgeEntity) || !EntityManager.HasComponent<Edge>(edgeEntity))
                    {
                        continue;
                    }

                    Edge edge = EntityManager.GetComponentData<Edge>(edgeEntity);
                    TryAddUpdatedCandidateNode(edge.m_Start, edgeEntity);
                    TryAddUpdatedCandidateNode(edge.m_End, edgeEntity);

                    if (EntityManager.HasBuffer<ConnectedNode>(edgeEntity))
                    {
                        DynamicBuffer<ConnectedNode> connectedNodes = EntityManager.GetBuffer<ConnectedNode>(edgeEntity);
                        for (int n = 0; n < connectedNodes.Length; n++)
                        {
                            TryAddUpdatedCandidateNode(connectedNodes[n].m_Node, edgeEntity);
                        }
                    }
                }
            }
        }

        private void TryAddUpdatedCandidateNode(Entity node, Entity triggerEdge)
        {
            if (node == Entity.Null ||
                !EntityManager.Exists(node) ||
                EntityManager.HasComponent<Deleted>(node) ||
                EntityManager.HasComponent<Game.Tools.Temp>(node) ||
                EntityManager.HasComponent<TrafficSettingsPendingEvaluation>(node) ||
                EntityManager.HasComponent<TrafficSettingsNeedsRefresh>(node) ||
                !EntityManager.HasComponent<Node>(node) ||
                !EntityManager.HasBuffer<ConnectedEdge>(node))
            {
                return;
            }

            if (m_UpdatedTriggerSource.TryGetValue(node, out string existingSource))
            {
                if (existingSource == "Node")
                {
                    m_UpdatedTriggerSource[node] = $"Node+Edge({TrafficSettingsDiagnostics.FormatEntity(triggerEdge)})";
                }
            }
            else
            {
                m_UpdatedTriggerSource[node] = $"Edge({TrafficSettingsDiagnostics.FormatEntity(triggerEdge)})";
            }

            if (m_UpdatedCandidateSet.Add(node))
            {
                m_UpdatedCandidateList.Add(node);
            }
        }

        private bool HasUpdatedConnectedEdge(Entity node)
        {
            if (!EntityManager.Exists(node) || !EntityManager.HasBuffer<ConnectedEdge>(node))
            {
                return false;
            }

            DynamicBuffer<ConnectedEdge> edges = EntityManager.GetBuffer<ConnectedEdge>(node);
            for (int i = 0; i < edges.Length; i++)
            {
                Entity edge = edges[i].m_Edge;
                if (EntityManager.Exists(edge) &&
                    !EntityManager.HasComponent<Deleted>(edge) &&
                    !EntityManager.HasComponent<Game.Tools.Temp>(edge) &&
                    EntityManager.HasComponent<Updated>(edge))
                {
                    return true;
                }
            }
            return false;
        }

        private void MarkUpdatedNodesAsKnown()
        {
            CollectUpdatedCandidateNodes();
            for (int i = 0; i < m_UpdatedCandidateList.Count; i++)
            {
                Entity node = m_UpdatedCandidateList[i];
                int hash = TrafficSettingsNodeSelection.ComputeTopologyHash(EntityManager, node);
                SetKnownNode(node, hash);
            }
        }

        private bool HasRemoveTrafficLightsFlag(Entity node)
        {
            return EntityManager.HasComponent<Upgraded>(node) &&
                   (EntityManager.GetComponentData<Upgraded>(node).m_Flags.m_General & CompositionFlags.General.RemoveTrafficLights) != 0;
        }

        private bool HasAllWayStopFlag(Entity node)
        {
            return EntityManager.HasComponent<Upgraded>(node) &&
                   (EntityManager.GetComponentData<Upgraded>(node).m_Flags.m_General & CompositionFlags.General.AllWayStop) != 0;
        }

        private void CheckTrafficLightPreservation()
        {
            bool preserveLights = CoreInitializer.GetPreserveDisabledTrafficLights?.Invoke() ?? true;

            for (int i = 0; i < m_UpdatedCandidateList.Count; i++)
            {
                Entity node = m_UpdatedCandidateList[i];
                if (!EntityManager.Exists(node) || EntityManager.HasComponent<Deleted>(node))
                {
                    continue;
                }

                if (HasAllWayStopFlag(node))
                {
                    if (EntityManager.HasComponent<TrafficSettingsKeepLightsRemoved>(node))
                    {
                        EntityManager.RemoveComponent<TrafficSettingsKeepLightsRemoved>(node);
                    }
                    continue;
                }

                if (!EntityManager.HasComponent<TrafficLights>(node) && HasRemoveTrafficLightsFlag(node))
                {
                    if (!EntityManager.HasComponent<TrafficSettingsKeepLightsRemoved>(node))
                    {
                        EntityManager.AddComponent<TrafficSettingsKeepLightsRemoved>(node);
                    }
                }
            }

            if (m_KeepLightsCheckQuery.IsEmptyIgnoreFilter)
            {
                return;
            }

            using NativeArray<Entity> flaggedNodes = m_KeepLightsCheckQuery.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < flaggedNodes.Length; i++)
            {
                Entity node = flaggedNodes[i];
                if (!EntityManager.Exists(node) || EntityManager.HasComponent<Deleted>(node))
                {
                    continue;
                }

                if (!preserveLights || HasAllWayStopFlag(node))
                {
                    EntityManager.RemoveComponent<TrafficSettingsKeepLightsRemoved>(node);
                    continue;
                }

                int liveBranchHash = TrafficSettingsNodeSelection.ComputeTopologyHash(EntityManager, node, includeNodeSignals: false);
                int liveSessionSig = TrafficSettingsNodeSelection.ComputeSessionEdgeSignature(EntityManager, node);
                bool roadChanged = !m_EdgeBranchHashes.TryGetValue(node, out int prevBranchHash) ||
                                   prevBranchHash != liveBranchHash ||
                                   !m_SessionEdgeSignatures.TryGetValue(node, out int prevSess) ||
                                   prevSess != liveSessionSig;

                if (!roadChanged && !HasRemoveTrafficLightsFlag(node))
                {
                    // Zero road branches/prefabs changed: player manually re-enabled Traffic Lights via upgrade tool.
                    EntityManager.RemoveComponent<TrafficSettingsKeepLightsRemoved>(node);
                    CoreInitializer.LogDiag($"[TL_MANUAL_ENABLE] node={TrafficSettingsDiagnostics.FormatEntity(node)}");
                    continue;
                }

                Upgraded upgraded = EntityManager.HasComponent<Upgraded>(node)
                    ? EntityManager.GetComponentData<Upgraded>(node)
                    : default;
                upgraded.m_Flags.m_General |= CompositionFlags.General.RemoveTrafficLights;
                if (EntityManager.HasComponent<Upgraded>(node))
                {
                    EntityManager.SetComponentData(node, upgraded);
                }
                else
                {
                    EntityManager.AddComponentData(node, upgraded);
                }

                EntityManager.RemoveComponent<TrafficLights>(node);
                ScheduleNetworkRefresh(node);
                SetKnownNode(node, TrafficSettingsNodeSelection.ComputeTopologyHash(EntityManager, node));
                CoreInitializer.LogInfo($"Preserved disabled traffic lights on intersection {node}.");
                CoreInitializer.LogDiag($"[TL_PRESERVED_RESTORED] roadChg={roadChanged} {TrafficSettingsDiagnostics.DescribeNodeFull(EntityManager, node, m_SessionEdgeSignatures)}");
            }
        }

        private void UpdateNewIntersectionsMonitoring()
        {
            bool autoRemoveNew = CoreInitializer.GetRemoveUnsafeOnNewIntersections?.Invoke() ?? true;

            // Check newly created nodes or existing nodes whose road branch/lane/prefab topology changed
            if (autoRemoveNew && m_UpdatedCandidateList.Count > 0)
            {
                for (int i = 0; i < m_UpdatedCandidateList.Count; i++)
                {
                    Entity node = m_UpdatedCandidateList[i];
                    if (EntityManager.HasComponent<TrafficSettingsNeedsRefresh>(node) ||
                        EntityManager.HasComponent<TrafficSettingsPendingEvaluation>(node))
                    {
                        continue;
                    }

                    string trigger = m_UpdatedTriggerSource.TryGetValue(node, out string src) ? src : "Unknown";
                    int currentHash = TrafficSettingsNodeSelection.ComputeTopologyHash(EntityManager, node);
                    int currentSessionSig = TrafficSettingsNodeSelection.ComputeSessionEdgeSignature(EntityManager, node);
                    bool wasKnown = EntityManager.HasComponent<TrafficSettingsKnownNode>(node);
                    int oldHash = wasKnown ? EntityManager.GetComponentData<TrafficSettingsKnownNode>(node).TopologyHash : 0;
                    bool topologyChanged = !wasKnown || oldHash != currentHash;
                    bool hasPrevSession = m_SessionEdgeSignatures.TryGetValue(node, out int prevSessionSig);
                    bool sessionEdgesChanged = !hasPrevSession || prevSessionSig != currentSessionSig;
                    bool autoManagedDesynced = EntityManager.HasComponent<TrafficSettingsAutoManaged>(node) &&
                                               !TrafficSettingsNodeSelection.HasCustomLaneOverrides(EntityManager, node);

                    if (topologyChanged || sessionEdgesChanged)
                    {
                        m_ManualClearedVanillaNodes.Remove(node);
                        m_DeadEndRetryCounts.Remove(node);
                    }

                    if (wasKnown && !topologyChanged && !sessionEdgesChanged && !autoManagedDesynced)
                    {
                        if (!TrafficSettingsNodeSelection.HasCustomLaneOverrides(EntityManager, node) &&
                            TrafficSettingsNodeSelection.IsRealPublicIntersection(EntityManager, node))
                        {
                            SubLaneStats skipStats = TrafficSettingsDiagnostics.InspectLiveSubLanes(EntityManager, node);
                            if (skipStats.UnsafeCarSubLanes > 0 || skipStats.UTurnCarSubLanes > 0)
                            {
                                m_DeadEndRetryCounts.TryGetValue(node, out int retries);
                                if (retries == 0 && !m_ManualClearedVanillaNodes.Contains(node))
                                {
                                    CoreInitializer.LogDiag($"[QUEUE_EVAL_UNSAFE] trigger={trigger} {TrafficSettingsDiagnostics.DescribeNodeFull(EntityManager, node, m_SessionEdgeSignatures)}");
                                    SetKnownNode(node, currentHash);
                                    EntityManager.AddComponentData(node, new TrafficSettingsPendingEvaluation
                                    {
                                        FramesRemaining = SettleFrames,
                                        WasNewlyCreated = 0,
                                    });
                                }
                                else
                                {
                                    CoreInitializer.LogDiag($"[SKIP_WITH_UNSAFE] trigger={trigger} retries={retries} manualClear={m_ManualClearedVanillaNodes.Contains(node)} {TrafficSettingsDiagnostics.DescribeNodeFull(EntityManager, node, m_SessionEdgeSignatures)}");
                                }
                            }
                        }
                        continue;
                    }

                    bool isRealPublic = TrafficSettingsNodeSelection.IsRealPublicIntersection(EntityManager, node);
                    if (isRealPublic)
                    {
                        CoreInitializer.LogDiag($"[QUEUE_EVAL] trigger={trigger} wasKnown={wasKnown} topoChg={topologyChanged}({oldHash}->{currentHash}) sessChg={sessionEdgesChanged}({prevSessionSig}->{currentSessionSig}) autoDesync={autoManagedDesynced} {TrafficSettingsDiagnostics.DescribeNodeFull(EntityManager, node, m_SessionEdgeSignatures)}");
                        SetKnownNode(node, currentHash);
                        EntityManager.AddComponentData(node, new TrafficSettingsPendingEvaluation
                        {
                            FramesRemaining = SettleFrames,
                            WasNewlyCreated = (byte)(wasKnown ? 0 : 1),
                        });
                    }
                    else if (EntityManager.HasComponent<TrafficSettingsAutoManaged>(node))
                    {
                        CoreInitializer.LogDiag($"[QUEUE_DOWNGRADE] trigger={trigger} {TrafficSettingsDiagnostics.DescribeNodeFull(EntityManager, node, m_SessionEdgeSignatures)}");
                        SetKnownNode(node, currentHash);
                        // Auto-managed intersection was downgraded (e.g. side street demolished -> 2-edge segment):
                        // queue evaluation so stale overrides are released cleanly.
                        EntityManager.AddComponentData(node, new TrafficSettingsPendingEvaluation
                        {
                            FramesRemaining = SettleFrames,
                            WasNewlyCreated = 0,
                        });
                    }
                    else
                    {
                        SetKnownNode(node, currentHash);
                        SubLaneStats nonPublicStats = TrafficSettingsDiagnostics.InspectLiveSubLanes(EntityManager, node);
                        if ((nonPublicStats.UnsafeCarSubLanes > 0 || nonPublicStats.UTurnCarSubLanes > 0) &&
                            EntityManager.HasBuffer<ConnectedEdge>(node) &&
                            EntityManager.GetBuffer<ConnectedEdge>(node).Length >= 3)
                        {
                            CoreInitializer.LogDiag($"[IGNORED_NON_PUBLIC_WITH_UNSAFE] trigger={trigger} {TrafficSettingsDiagnostics.DescribeNodeFull(EntityManager, node, m_SessionEdgeSignatures)}");
                        }
                    }
                }
            }

            // Always tick pending evaluations (even if the toggle was turned off mid-flight)
            if (!m_PendingQuery.IsEmptyIgnoreFilter)
            {
                using NativeArray<Entity> pendingNodes = m_PendingQuery.ToEntityArray(Allocator.Temp);

                for (int i = 0; i < pendingNodes.Length; i++)
                {
                    Entity node = pendingNodes[i];
                    if (!EntityManager.Exists(node) || EntityManager.HasComponent<Deleted>(node))
                    {
                        continue;
                    }

                    TrafficSettingsPendingEvaluation pending = EntityManager.GetComponentData<TrafficSettingsPendingEvaluation>(node);

                    // If the player edited or replaced a road at this node again before it settled, reset the settle timer
                    if (EntityManager.HasComponent<Updated>(node) || HasUpdatedConnectedEdge(node))
                    {
                        int updatedHash = TrafficSettingsNodeSelection.ComputeTopologyHash(EntityManager, node);
                        int updatedSessionSig = TrafficSettingsNodeSelection.ComputeSessionEdgeSignature(EntityManager, node);
                        bool hashChanged = !EntityManager.HasComponent<TrafficSettingsKnownNode>(node) ||
                                           EntityManager.GetComponentData<TrafficSettingsKnownNode>(node).TopologyHash != updatedHash;
                        bool sessionChanged = !m_SessionEdgeSignatures.TryGetValue(node, out int prevSessionSig) ||
                                              prevSessionSig != updatedSessionSig;

                        if (hashChanged || sessionChanged)
                        {
                            CoreInitializer.LogDiag($"[PENDING_RESET] hashChg={hashChanged} sessChg={sessionChanged} {TrafficSettingsDiagnostics.DescribeNodeFull(EntityManager, node, m_SessionEdgeSignatures)}");
                            SetKnownNode(node, updatedHash);
                            pending.FramesRemaining = SettleFrames;
                            EntityManager.SetComponentData(node, pending);
                            continue;
                        }
                    }

                    if (pending.FramesRemaining > 1)
                    {
                        pending.FramesRemaining--;
                        EntityManager.SetComponentData(node, pending);
                        continue;
                    }

                    bool wasNewlyCreated = pending.WasNewlyCreated != 0;
                    EntityManager.RemoveComponent<TrafficSettingsPendingEvaluation>(node);
                    SetKnownNode(node, TrafficSettingsNodeSelection.ComputeTopologyHash(EntityManager, node));

                    if (!autoRemoveNew)
                    {
                        CoreInitializer.LogDiag($"[SETTLE_ABORT_DISABLED] node={TrafficSettingsDiagnostics.FormatEntity(node)}");
                        continue;
                    }

                    if (TrafficSettingsNodeSelection.IsRealPublicIntersection(EntityManager, node))
                    {
                        if (EntityManager.HasComponent<TrafficSettingsAutoManaged>(node))
                        {
                            CoreInitializer.LogDiag($"[SETTLE_FIRE] branch=AutoManagedRelease wasNew={wasNewlyCreated} {TrafficSettingsDiagnostics.DescribeNodeFull(EntityManager, node, m_SessionEdgeSignatures)}");
                            // Auto-managed intersection whose branch/lane topology changed: release stale overrides
                            // and wait 2 frames so LaneSystem (Modification4) rebuilds full vanilla SubLanes across
                            // all branches BEFORE StartNextBatch triggers GenerateConnectorsSystem!
                            TrafficSettingsNodeSelection.ReleaseNodeToVanilla(EntityManager, node);
                            EntityManager.RemoveComponent<TrafficSettingsAutoManaged>(node);
                            ScheduleNetworkRefresh(node);
                            EntityManager.AddComponentData(node, new TrafficSettingsPendingEvaluation
                            {
                                FramesRemaining = 2,
                                WasNewlyCreated = 0,
                            });
                        }
                        else if (TrafficSettingsNodeSelection.HasCustomLaneOverrides(EntityManager, node))
                        {
                            // If replacing/editing a road severed outgoing lanes or created a dead-end on a customized node,
                            // repair/release it first and wait for LaneSystem to rebuild valid SubLanes before re-cleaning.
                            if (TrafficSettingsNodeSelection.RepairStaleOverridesAndDeadEnds(EntityManager, node, GetDeadEndIconPrefab(), cleanCustom: true, allowCustomDeadEndRepair: true))
                            {
                                CoreInitializer.LogDiag($"[SETTLE_FIRE] branch=CustomDeadEndRepair wasNew={wasNewlyCreated} {TrafficSettingsDiagnostics.DescribeNodeFull(EntityManager, node, m_SessionEdgeSignatures)}");
                                ScheduleNetworkRefresh(node);
                                EntityManager.AddComponentData(node, new TrafficSettingsPendingEvaluation
                                {
                                    FramesRemaining = 2,
                                    WasNewlyCreated = 0,
                                });
                            }
                            else
                            {
                                // Customized intersection:
                                // - If newly placed with overrides and CleanCustomIntersections is enabled, clean existing entries.
                                // - If an existing customized intersection had a new branch joined to it, enqueue it so
                                //   ApplyCurrentBatch adds safe non-U-turn overrides ONLY for the newly joined road lanes
                                //   while preserving the player's existing custom lane connections.
                                bool cleanCustom = CoreInitializer.GetCleanCustomIntersections?.Invoke() ?? true;
                                CoreInitializer.LogDiag($"[SETTLE_FIRE] branch=Custom{(wasNewlyCreated && cleanCustom ? "CleanInPlace" : "EnqueuePartial")} wasNew={wasNewlyCreated} cleanCustom={cleanCustom} {TrafficSettingsDiagnostics.DescribeNodeFull(EntityManager, node, m_SessionEdgeSignatures)}");
                                if (wasNewlyCreated && cleanCustom)
                                {
                                    if (TrafficSettingsNodeSelection.CleanCustomizedNodeUnsafe(EntityManager, node))
                                    {
                                        ScheduleNetworkRefresh(node);
                                        SchedulePostApplyVerify(node);
                                    }
                                }
                                else
                                {
                                    EnqueuePendingNode(node);
                                }
                            }
                        }
                        else
                        {
                            CoreInitializer.LogDiag($"[SETTLE_FIRE] branch=PlainEnqueue wasNew={wasNewlyCreated} {TrafficSettingsDiagnostics.DescribeNodeFull(EntityManager, node, m_SessionEdgeSignatures)}");
                            EnqueuePendingNode(node);
                        }
                    }
                    else if (EntityManager.HasComponent<TrafficSettingsAutoManaged>(node))
                    {
                        CoreInitializer.LogDiag($"[SETTLE_FIRE] branch=DowngradeRelease {TrafficSettingsDiagnostics.DescribeNodeFull(EntityManager, node, m_SessionEdgeSignatures)}");
                        // Auto-managed intersection downgraded to a 2-edge segment / dead-end: release overrides
                        if (TrafficSettingsNodeSelection.ReleaseNodeToVanilla(EntityManager, node))
                        {
                            ScheduleNetworkRefresh(node);
                        }
                        EntityManager.RemoveComponent<TrafficSettingsAutoManaged>(node);
                    }
                    else
                    {
                        SubLaneStats settleNonPub = TrafficSettingsDiagnostics.InspectLiveSubLanes(EntityManager, node);
                        if (settleNonPub.UnsafeCarSubLanes > 0 || settleNonPub.UTurnCarSubLanes > 0)
                        {
                            CoreInitializer.LogDiag($"[SETTLE_SKIP_NON_PUBLIC] {TrafficSettingsDiagnostics.DescribeNodeFull(EntityManager, node, m_SessionEdgeSignatures)}");
                        }
                    }
                }
            }
        }

        private void CleanupEditEntity(Entity editEntity)
        {
            if (editEntity == Entity.Null || !EntityManager.Exists(editEntity))
            {
                return;
            }

            using NativeList<Entity> toDestroy = new NativeList<Entity>(Allocator.Temp);
            if (EntityManager.HasBuffer<ConnectorElement>(editEntity))
            {
                DynamicBuffer<ConnectorElement> connectorElements = EntityManager.GetBuffer<ConnectorElement>(editEntity);
                for (int i = 0; i < connectorElements.Length; i++)
                {
                    Entity connector = connectorElements[i].entity;
                    if (!EntityManager.Exists(connector))
                    {
                        continue;
                    }

                    if (EntityManager.HasBuffer<TrafficLaneConnection>(connector))
                    {
                        DynamicBuffer<TrafficLaneConnection> laneConnections = EntityManager.GetBuffer<TrafficLaneConnection>(connector);
                        for (int j = 0; j < laneConnections.Length; j++)
                        {
                            Entity conn = laneConnections[j].connection;
                            if (conn != Entity.Null && EntityManager.Exists(conn))
                            {
                                toDestroy.Add(conn);
                            }
                        }
                    }

                    toDestroy.Add(connector);
                }
            }

            for (int i = 0; i < toDestroy.Length; i++)
            {
                if (EntityManager.Exists(toDestroy[i]))
                {
                    EntityManager.DestroyEntity(toDestroy[i]);
                }
            }

            if (EntityManager.Exists(editEntity))
            {
                EntityManager.DestroyEntity(editEntity);
            }
        }

        private void ScheduleNetworkRefresh(Entity node)
        {
            if (!EntityManager.Exists(node) || EntityManager.HasComponent<Deleted>(node))
            {
                return;
            }

            // 2 frames: frame 1 marks node+edges+neighbors dirty; frame 2 clears tag without re-dirtying
            TrafficSettingsNeedsRefresh refresh = new TrafficSettingsNeedsRefresh { FramesRemaining = 2 };
            if (EntityManager.HasComponent<TrafficSettingsNeedsRefresh>(node))
            {
                EntityManager.SetComponentData(node, refresh);
            }
            else
            {
                EntityManager.AddComponentData(node, refresh);
            }

            if (!EntityManager.HasComponent<Updated>(node))
            {
                EntityManager.AddComponent<Updated>(node);
            }
        }

        private static bool TryGetFakePrefabRef(out Entity fakePrefabRef)
        {
            fakePrefabRef = Entity.Null;
            if (s_FakePrefabRefField != null)
            {
                object val = s_FakePrefabRefField.GetValue(null);
                if (val is Entity entity && entity != Entity.Null)
                {
                    fakePrefabRef = entity;
                    return true;
                }
            }
            return false;
        }
    }
}
