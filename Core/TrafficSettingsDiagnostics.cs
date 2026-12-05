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

        public SubLaneStats(int totalCar, int unsafeCar, int uturnCar, int sideUnsafeCar, int track, int bike)
        {
            TotalCarSubLanes = totalCar;
            UnsafeCarSubLanes = unsafeCar;
            UTurnCarSubLanes = uturnCar;
            SideUnsafeCarSubLanes = sideUnsafeCar;
            TrackSubLanes = track;
            BikeSubLanes = bike;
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
                }
            }

            return new SubLaneStats(totalCar, unsafeCar, uturnCar, sideUnsafeCar, track, bike);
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
            sb.Append($" subLanes=[car={lanes.TotalCarSubLanes},unsafe={lanes.UnsafeCarSubLanes},uturn={lanes.UTurnCarSubLanes},side={lanes.SideUnsafeCarSubLanes},track={lanes.TrackSubLanes},bike={lanes.BikeSubLanes}]");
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
                    if ((subLanes[i].m_PathMethods & PathMethod.Road) == 0 ||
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
    }
}
