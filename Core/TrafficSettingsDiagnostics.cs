using System.Collections.Generic;
using System.Text;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using PathMethod = Game.Pathfind.PathMethod;
using Traffic.Components;
using Traffic.Components.LaneConnections;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace TrafficSettings.Core
{
    internal readonly struct SubLaneStats
    {
        public readonly int TotalCarSubLanes;
        public readonly int UnsafeCarSubLanes;
        public readonly int UTurnCarSubLanes;
        public readonly int SideUnsafeCarSubLanes;
        public readonly int TrackSubLanes;
        public readonly int BikeSubLanes;
        public readonly int UnsafeBikeSubLanes;
        public readonly int UTurnBikeSubLanes;

        public SubLaneStats(int totalCar, int unsafeCar, int uturnCar, int sideUnsafeCar, int track, int bike, int unsafeBike = 0, int uturnBike = 0)
        {
            TotalCarSubLanes = totalCar;
            UnsafeCarSubLanes = unsafeCar;
            UTurnCarSubLanes = uturnCar;
            SideUnsafeCarSubLanes = sideUnsafeCar;
            TrackSubLanes = track;
            BikeSubLanes = bike;
            UnsafeBikeSubLanes = unsafeBike;
            UTurnBikeSubLanes = uturnBike;
        }
    }

    internal static class TrafficSettingsDiagnostics
    {
        public static SubLaneStats InspectLiveSubLanes(EntityManager entityManager, Entity node)
        {
            if (!entityManager.Exists(node) || !entityManager.HasBuffer<Game.Net.SubLane>(node))
            {
                return default;
            }

            int totalCar = 0;
            int unsafeCar = 0;
            int uturnCar = 0;
            int sideUnsafeCar = 0;
            int track = 0;
            int bike = 0;
            int unsafeBike = 0;
            int uturnBike = 0;

            DynamicBuffer<Game.Net.SubLane> subLanes = entityManager.GetBuffer<Game.Net.SubLane>(node);
            for (int i = 0; i < subLanes.Length; i++)
            {
                Game.Net.SubLane sub = subLanes[i];
                if ((sub.m_PathMethods & PathMethod.Track) != 0)
                {
                    track++;
                }
                if ((sub.m_PathMethods & PathMethod.Bicycle) != 0)
                {
                    bike++;
                }

                if (entityManager.Exists(sub.m_SubLane) && entityManager.HasComponent<Game.Net.CarLane>(sub.m_SubLane))
                {
                    Game.Net.CarLane carLane = entityManager.GetComponentData<Game.Net.CarLane>(sub.m_SubLane);
                    bool isRoad = (sub.m_PathMethods & PathMethod.Road) != 0;
                    bool isBike = (sub.m_PathMethods & PathMethod.Bicycle) != 0;
                    bool isSideConnection = (carLane.m_Flags & CarLaneFlags.SideConnection) != 0;
                    bool isUnsafe = (carLane.m_Flags & CarLaneFlags.Unsafe) != 0;
                    bool isUTurn = (carLane.m_Flags & (CarLaneFlags.UTurnLeft | CarLaneFlags.UTurnRight)) != 0;

                    if (isRoad)
                    {
                        if (isSideConnection)
                        {
                            if (isUnsafe || isUTurn)
                            {
                                sideUnsafeCar++;
                            }
                        }
                        else
                        {
                            totalCar++;
                            if (isUnsafe)
                            {
                                unsafeCar++;
                            }
                            if (isUTurn)
                            {
                                uturnCar++;
                            }
                        }
                    }
                    else if (isBike && !isSideConnection)
                    {
                        if (isUnsafe)
                        {
                            unsafeBike++;
                        }
                        if (isUTurn)
                        {
                            uturnBike++;
                        }
                    }
                }
            }

            return new SubLaneStats(totalCar, unsafeCar, uturnCar, sideUnsafeCar, track, bike, unsafeBike, uturnBike);
        }

        public static string DescribeNodeFull(EntityManager entityManager, Entity node, Dictionary<Entity, int> sessionSigs = null)
        {
            if (!entityManager.Exists(node))
            {
                return $"node={FormatEntity(node)} MISSING";
            }

            var sb = new StringBuilder(256);
            sb.Append($"node={FormatEntity(node)}");

            if (entityManager.HasComponent<Node>(node))
            {
                float3 pos = entityManager.GetComponentData<Node>(node).m_Position;
                sb.Append($" pos=({pos.x:F1},{pos.y:F1},{pos.z:F1})");
            }

            bool deleted = entityManager.HasComponent<Deleted>(node);
            bool temp = entityManager.HasComponent<Game.Tools.Temp>(node);
            bool roundabout = entityManager.HasComponent<Roundabout>(node);
            bool owner = entityManager.HasComponent<Owner>(node);
            bool trafficLights = entityManager.HasComponent<TrafficLights>(node);
            bool autoManaged = entityManager.HasComponent<TrafficSettingsAutoManaged>(node);
            bool hasModConns = entityManager.HasComponent<ModifiedConnections>(node);
            int modLaneCount = entityManager.HasBuffer<ModifiedLaneConnections>(node)
                ? entityManager.GetBuffer<ModifiedLaneConnections>(node).Length
                : -1;
            bool isRealPublic = TrafficSettingsNodeSelection.IsRealPublicIntersection(entityManager, node);
            bool hasPending = entityManager.HasComponent<TrafficSettingsPendingEvaluation>(node);
            bool hasRefresh = entityManager.HasComponent<TrafficSettingsNeedsRefresh>(node);

            int savedHash = entityManager.HasComponent<TrafficSettingsKnownNode>(node)
                ? entityManager.GetComponentData<TrafficSettingsKnownNode>(node).TopologyHash
                : 0;
            bool hasKnown = entityManager.HasComponent<TrafficSettingsKnownNode>(node);
            int liveHash = TrafficSettingsNodeSelection.ComputeTopologyHash(entityManager, node);

            int liveSession = TrafficSettingsNodeSelection.ComputeSessionEdgeSignature(entityManager, node);
            int savedSession = 0;
            bool hasSession = sessionSigs != null && sessionSigs.TryGetValue(node, out savedSession);

            SubLaneStats lanes = InspectLiveSubLanes(entityManager, node);

            sb.Append($" flags=[realPublic={isRealPublic},rb={roundabout},owner={owner},tl={trafficLights},auto={autoManaged},modConns={hasModConns},modLanes={modLaneCount},pending={hasPending},refresh={hasRefresh},del={deleted},tmp={temp}]");
            sb.Append($" hash=[known={hasKnown},saved={savedHash},live={liveHash},match={hasKnown && savedHash == liveHash}]");
            sb.Append($" sess=[has={hasSession},saved={savedSession},live={liveSession},match={hasSession && savedSession == liveSession}]");
            sb.Append($" subLanes=[car={lanes.TotalCarSubLanes},unsafe={lanes.UnsafeCarSubLanes},uturn={lanes.UTurnCarSubLanes},side={lanes.SideUnsafeCarSubLanes},track={lanes.TrackSubLanes},bike={lanes.BikeSubLanes},unsafeBike={lanes.UnsafeBikeSubLanes},uturnBike={lanes.UTurnBikeSubLanes}]");
            sb.Append(" edges=[");
            AppendConnectedEdges(entityManager, node, sb);
            sb.Append(']');

            return sb.ToString();
        }

        public static string DescribeUnsafeDetails(EntityManager entityManager, Entity node)
        {
            if (!entityManager.Exists(node))
            {
                return string.Empty;
            }

            var sb = new StringBuilder(512);

            if (entityManager.HasBuffer<Game.Net.SubLane>(node))
            {
                DynamicBuffer<Game.Net.SubLane> subLanes = entityManager.GetBuffer<Game.Net.SubLane>(node);
                int printed = 0;
                sb.Append("unsafeSubLanes=[");
                for (int i = 0; i < subLanes.Length; i++)
                {
                    Entity subEntity = subLanes[i].m_SubLane;
                    if (!entityManager.Exists(subEntity) || !entityManager.HasComponent<Game.Net.CarLane>(subEntity))
                    {
                        continue;
                    }

                    Game.Net.CarLane car = entityManager.GetComponentData<Game.Net.CarLane>(subEntity);
                    if ((subLanes[i].m_PathMethods & (PathMethod.Road | PathMethod.Bicycle)) == 0 ||
                        (car.m_Flags & CarLaneFlags.SideConnection) != 0)
                    {
                        continue;
                    }

                    bool isUnsafe = (car.m_Flags & CarLaneFlags.Unsafe) != 0;
                    bool isUTurn = (car.m_Flags & (CarLaneFlags.UTurnLeft | CarLaneFlags.UTurnRight)) != 0;
                    if (!isUnsafe && !isUTurn)
                    {
                        continue;
                    }

                    if (printed > 0) sb.Append("; ");
                    if (printed >= 16)
                    {
                        sb.Append($"...(+more)");
                        break;
                    }

                    string startEnd = "";
                    if (entityManager.HasComponent<Lane>(subEntity))
                    {
                        Lane l = entityManager.GetComponentData<Lane>(subEntity);
                        startEnd = $" lane={l.m_StartNode.GetLaneIndex()}->{l.m_EndNode.GetLaneIndex()}";
                    }
                    sb.Append($"{FormatEntity(subEntity)}({subLanes[i].m_PathMethods},{car.m_Flags}{startEnd})");
                    printed++;
                }
                sb.Append(']');
            }

            if (entityManager.HasBuffer<ModifiedLaneConnections>(node))
            {
                DynamicBuffer<ModifiedLaneConnections> modLanes = entityManager.GetBuffer<ModifiedLaneConnections>(node);
                sb.Append(" modConns=[");
                for (int i = 0; i < modLanes.Length; i++)
                {
                    if (i > 0) sb.Append("; ");
                    ModifiedLaneConnections ml = modLanes[i];
                    Entity connEntity = ml.modifiedConnections;
                    if (connEntity != Entity.Null && entityManager.Exists(connEntity) && entityManager.HasBuffer<GeneratedConnection>(connEntity))
                    {
                        DynamicBuffer<GeneratedConnection> conns = entityManager.GetBuffer<GeneratedConnection>(connEntity);
                        int unsafeCount = 0;
                        for (int c = 0; c < conns.Length; c++)
                        {
                            if (conns[c].isUnsafe) unsafeCount++;
                        }
                        sb.Append($"e={FormatEntity(ml.edgeEntity)} lane={ml.laneIndex} count={conns.Length} unsafe={unsafeCount}");
                    }
                    else
                    {
                        sb.Append($"e={FormatEntity(ml.edgeEntity)} lane={ml.laneIndex} INVALID_BUF");
                    }
                }
                sb.Append(']');
            }

            return sb.ToString();
        }

        private static void AppendConnectedEdges(EntityManager entityManager, Entity node, StringBuilder sb)
        {
            if (!entityManager.HasBuffer<ConnectedEdge>(node))
            {
                return;
            }

            DynamicBuffer<ConnectedEdge> edges = entityManager.GetBuffer<ConnectedEdge>(node);
            for (int i = 0; i < edges.Length; i++)
            {
                if (i > 0) sb.Append("; ");
                Entity edgeEntity = edges[i].m_Edge;
                if (!entityManager.Exists(edgeEntity))
                {
                    sb.Append($"{FormatEntity(edgeEntity)}(MISSING)");
                    continue;
                }

                bool del = entityManager.HasComponent<Deleted>(edgeEntity);
                bool tmp = entityManager.HasComponent<Game.Tools.Temp>(edgeEntity);
                bool own = entityManager.HasComponent<Owner>(edgeEntity);
                bool upd = entityManager.HasComponent<Updated>(edgeEntity);
                bool isStart = entityManager.HasComponent<Edge>(edgeEntity) &&
                               entityManager.GetComponentData<Edge>(edgeEntity).m_Start == node;
                int prefabIdx = entityManager.HasComponent<PrefabRef>(edgeEntity)
                    ? entityManager.GetComponentData<PrefabRef>(edgeEntity).m_Prefab.Index
                    : 0;

                int car = 0;
                int bike = 0;
                int track = 0;
                int compIdx = 0;
                if (entityManager.HasComponent<Composition>(edgeEntity))
                {
                    Composition comp = entityManager.GetComponentData<Composition>(edgeEntity);
                    compIdx = comp.m_Edge.Index;
                    if (entityManager.HasBuffer<NetCompositionLane>(comp.m_Edge))
                    {
                        DynamicBuffer<NetCompositionLane> lanes = entityManager.GetBuffer<NetCompositionLane>(comp.m_Edge);
                        for (int l = 0; l < lanes.Length; l++)
                        {
                            LaneFlags flags = lanes[l].m_Flags;
                            if ((flags & (LaneFlags.Slave | LaneFlags.Master)) == LaneFlags.Slave) continue;
                            if ((flags & LaneFlags.Track) != 0) track++;
                            if ((flags & (LaneFlags.Road | LaneFlags.BicyclesOnly)) == LaneFlags.Road) car++;
                            else if ((flags & LaneFlags.BicyclesOnly) != 0) bike++;
                        }
                    }
                }

                sb.Append($"{FormatEntity(edgeEntity)}(pf={prefabIdx},cmp={compIdx},{(isStart ? "S" : "E")},own={own},upd={upd},c={car},b={bike},t={track}{(del ? ",DEL" : "")}{(tmp ? ",TMP" : "")})");
            }
        }

        public static string FormatEntity(Entity e) => $"{e.Index}:{e.Version}";

        public static int LogActiveDeadEndNotifications(EntityManager entityManager, Dictionary<Entity, int> sessionSigs = null, HashSet<Entity> deadEndNodes = null)
        {
            using EntityQuery configQuery = entityManager.CreateEntityQuery(ComponentType.ReadOnly<TrafficConfigurationData>());
            if (configQuery.IsEmptyIgnoreFilter)
            {
                return 0;
            }

            TrafficConfigurationData config = configQuery.GetSingleton<TrafficConfigurationData>();
            if (config.m_DeadEndNotification == Entity.Null)
            {
                return 0;
            }

            using EntityQuery laneQuery = entityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<Game.Net.CarLane>(),
                    ComponentType.ReadOnly<Game.Notifications.IconElement>(),
                },
                None = new[]
                {
                    ComponentType.ReadOnly<Deleted>(),
                    ComponentType.ReadOnly<Game.Tools.Temp>(),
                },
            });

            using NativeArray<Entity> lanes = laneQuery.ToEntityArray(Allocator.Temp);
            int totalDeadEnds = 0;
            int logged = 0;

            for (int i = 0; i < lanes.Length; i++)
            {
                Entity subLane = lanes[i];
                DynamicBuffer<Game.Notifications.IconElement> icons = entityManager.GetBuffer<Game.Notifications.IconElement>(subLane);
                for (int k = 0; k < icons.Length; k++)
                {
                    Entity iconEntity = icons[k].m_Icon;
                    if (!entityManager.Exists(iconEntity) ||
                        entityManager.HasComponent<Deleted>(iconEntity) ||
                        !entityManager.HasComponent<PrefabRef>(iconEntity) ||
                        entityManager.GetComponentData<PrefabRef>(iconEntity).m_Prefab != config.m_DeadEndNotification)
                    {
                        continue;
                    }

                    totalDeadEnds++;
                    if (logged >= 40 && deadEndNodes == null)
                    {
                        continue;
                    }

                    Entity ownerEdge = entityManager.HasComponent<Owner>(subLane)
                        ? entityManager.GetComponentData<Owner>(subLane).m_Owner
                        : Entity.Null;

                    RoadTypes roadTypes = RoadTypes.None;
                    if (entityManager.HasComponent<PrefabRef>(subLane))
                    {
                        Entity lanePrefab = entityManager.GetComponentData<PrefabRef>(subLane).m_Prefab;
                        if (entityManager.HasComponent<CarLaneData>(lanePrefab))
                        {
                            roadTypes = entityManager.GetComponentData<CarLaneData>(lanePrefab).m_RoadTypes;
                        }
                    }

                    string iconFlags = entityManager.HasComponent<Game.Notifications.Icon>(iconEntity)
                        ? entityManager.GetComponentData<Game.Notifications.Icon>(iconEntity).m_Flags.ToString()
                        : "none";

                    Entity targetNode = Entity.Null;
                    string deltaStr = "";
                    int subLaneIdx = -1;
                    if (entityManager.HasComponent<EdgeLane>(subLane) && ownerEdge != Entity.Null && entityManager.HasComponent<Edge>(ownerEdge))
                    {
                        EdgeLane edgeLane = entityManager.GetComponentData<EdgeLane>(subLane);
                        Edge edge = entityManager.GetComponentData<Edge>(ownerEdge);
                        bool isSecondary = entityManager.HasComponent<Game.Notifications.Icon>(iconEntity) &&
                                           (entityManager.GetComponentData<Game.Notifications.Icon>(iconEntity).m_Flags & Game.Notifications.IconFlags.SecondaryLocation) != 0;
                        float delta = isSecondary ? edgeLane.m_EdgeDelta.y : edgeLane.m_EdgeDelta.x;
                        deltaStr = $"delta={edgeLane.m_EdgeDelta.x:F2}->{edgeLane.m_EdgeDelta.y:F2}";
                        if (math.abs(delta) < 0.01f) targetNode = edge.m_Start;
                        else if (math.abs(delta - 1f) < 0.01f) targetNode = edge.m_End;

                        if (entityManager.HasComponent<Game.Net.Lane>(subLane))
                        {
                            Game.Net.Lane laneComp = entityManager.GetComponentData<Game.Net.Lane>(subLane);
                            subLaneIdx = (isSecondary ? laneComp.m_EndNode.GetLaneIndex() : laneComp.m_StartNode.GetLaneIndex()) & 0xFF;
                        }
                    }

                    if (deadEndNodes != null && targetNode != Entity.Null)
                    {
                        deadEndNodes.Add(targetNode);
                    }

                    if (logged >= 40)
                    {
                        continue;
                    }

                    logged++;
                    string nodeDesc = targetNode != Entity.Null
                        ? $"{DescribeNodeFull(entityManager, targetNode, sessionSigs)} {DescribeUnsafeDetails(entityManager, targetNode)}"
                        : "node=UNKNOWN";

                    CoreInitializer.LogDiag($"[DEAD_END_ICON] subLane={FormatEntity(subLane)} subIdx={subLaneIdx} edge={FormatEntity(ownerEdge)} roadTypes={roadTypes} iconFlags={iconFlags} {deltaStr} {nodeDesc}");
                    if (logged <= 10 && targetNode != Entity.Null)
                    {
                        LogDeadEndNodeBreakdown(entityManager, targetNode, ownerEdge, subLane);
                    }
                }
            }

            CoreInitializer.LogDiag($"[DEAD_END_SUMMARY] activeDeadEndIcons={totalDeadEnds}");
            return totalDeadEnds;
        }

        private static void LogDeadEndNodeBreakdown(EntityManager entityManager, Entity node, Entity deadEndEdge, Entity deadEndSubLane)
        {
            var sb = new StringBuilder(1024);
            sb.Append($"[DEAD_END_BREAKDOWN] node={FormatEntity(node)} deadEdge={FormatEntity(deadEndEdge)} deadSub={FormatEntity(deadEndSubLane)}");

            if (entityManager.HasComponent<Game.Net.Lane>(deadEndSubLane))
            {
                Game.Net.Lane dl = entityManager.GetComponentData<Game.Net.Lane>(deadEndSubLane);
                bool isMaster = entityManager.HasComponent<MasterLane>(deadEndSubLane);
                bool isSlave = entityManager.HasComponent<SlaveLane>(deadEndSubLane);
                CarLaneFlags cFlags = entityManager.HasComponent<Game.Net.CarLane>(deadEndSubLane)
                    ? entityManager.GetComponentData<Game.Net.CarLane>(deadEndSubLane).m_Flags
                    : 0;
                sb.Append($" deadLane=[start=({dl.m_StartNode.GetLaneIndex()}),mid=({dl.m_MiddleNode.GetLaneIndex()}),end=({dl.m_EndNode.GetLaneIndex()}),master={isMaster},slave={isSlave},flags={cFlags}]");
            }

            if (entityManager.HasComponent<Composition>(deadEndEdge))
            {
                Composition comp = entityManager.GetComponentData<Composition>(deadEndEdge);
                if (entityManager.HasBuffer<NetCompositionLane>(comp.m_Edge))
                {
                    DynamicBuffer<NetCompositionLane> compLanes = entityManager.GetBuffer<NetCompositionLane>(comp.m_Edge);
                    sb.Append(" compLanes=[");
                    for (int i = 0; i < compLanes.Length; i++)
                    {
                        NetCompositionLane cl = compLanes[i];
                        if ((cl.m_Flags & (LaneFlags.Road | LaneFlags.BicyclesOnly)) == 0) continue;
                        sb.Append($"i={cl.m_Index}(pos={i},cw={cl.m_Carriageway},grp={cl.m_Group},f={cl.m_Flags}); ");
                    }
                    sb.Append(']');
                }
            }

            if (entityManager.HasBuffer<ModifiedLaneConnections>(node))
            {
                DynamicBuffer<ModifiedLaneConnections> modLanes = entityManager.GetBuffer<ModifiedLaneConnections>(node);
                sb.Append(" genConns=[");
                for (int i = 0; i < modLanes.Length; i++)
                {
                    ModifiedLaneConnections ml = modLanes[i];
                    Entity ce = ml.modifiedConnections;
                    if (ce == Entity.Null || !entityManager.Exists(ce) || !entityManager.HasBuffer<GeneratedConnection>(ce)) continue;
                    DynamicBuffer<GeneratedConnection> conns = entityManager.GetBuffer<GeneratedConnection>(ce);
                    sb.Append($"({FormatEntity(ml.edgeEntity)}:{ml.laneIndex} cw={ml.carriagewayAndGroup.x},{ml.carriagewayAndGroup.y}=>[");
                    for (int c = 0; c < conns.Length; c++)
                    {
                        GeneratedConnection gc = conns[c];
                        if (c > 0) sb.Append(',');
                        sb.Append($"{FormatEntity(gc.targetEntity)}:{gc.laneIndexMap.y}(cw={gc.carriagewayAndGroupIndexMap.z},{gc.carriagewayAndGroupIndexMap.w},m={gc.method},u={gc.isUnsafe})");
                    }
                    sb.Append("]); ");
                }
                sb.Append(']');
            }

            if (entityManager.HasBuffer<Game.Net.SubLane>(node))
            {
                DynamicBuffer<Game.Net.SubLane> subLanes = entityManager.GetBuffer<Game.Net.SubLane>(node);
                sb.Append(" nodeSubLanes=[");
                for (int i = 0; i < subLanes.Length; i++)
                {
                    Entity se = subLanes[i].m_SubLane;
                    if (!entityManager.Exists(se) || !entityManager.HasComponent<Game.Net.CarLane>(se) || !entityManager.HasComponent<Game.Net.Lane>(se)) continue;
                    Game.Net.Lane nl = entityManager.GetComponentData<Game.Net.Lane>(se);
                    Game.Net.CarLane nc = entityManager.GetComponentData<Game.Net.CarLane>(se);
                    bool isMaster = entityManager.HasComponent<MasterLane>(se);
                    bool isSlave = entityManager.HasComponent<SlaveLane>(se);
                    if ((nc.m_Flags & CarLaneFlags.SideConnection) != 0) continue;
                    string srcEdge = "?";
                    string dstEdge = "?";
                    if (entityManager.HasBuffer<ConnectedEdge>(node))
                    {
                        DynamicBuffer<ConnectedEdge> ce = entityManager.GetBuffer<ConnectedEdge>(node);
                        for (int e = 0; e < ce.Length; e++)
                        {
                            var pn = new Game.Pathfind.PathNode(ce[e].m_Edge, 0);
                            if (pn.OwnerEquals(nl.m_StartNode)) srcEdge = FormatEntity(ce[e].m_Edge);
                            if (pn.OwnerEquals(nl.m_EndNode)) dstEdge = FormatEntity(ce[e].m_Edge);
                        }
                    }
                    sb.Append($"{srcEdge}:{nl.m_StartNode.GetLaneIndex()}->{dstEdge}:{nl.m_EndNode.GetLaneIndex()}(m={subLanes[i].m_PathMethods},M={isMaster},S={isSlave}); ");
                }
                sb.Append(']');
            }

            CoreInitializer.LogDiag(sb.ToString());
        }
    }
}
