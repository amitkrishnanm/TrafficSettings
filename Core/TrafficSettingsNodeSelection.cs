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
    internal static class TrafficSettingsNodeSelection
    {
        // Cosine of ~145 degrees: excludes acute ~35-45 deg forks/slip lanes while catching sharp reverse/U-turns.
        private const float UTurnDotThreshold = -0.82f;

        private static bool EvaluateUTurnGeometry(
            Entity sourceEdge,
            Entity targetEdge,
            Entity node,
            in Edge srcEdge,
            in Edge dstEdge,
            in Curve srcCurve,
            in Curve dstCurve)
        {
            if (sourceEdge.Equals(targetEdge))
            {
                return true;
            }

            bool srcEndsAtNode = srcEdge.m_End == node;
            bool srcStartsAtNode = srcEdge.m_Start == node;
            bool dstStartsAtNode = dstEdge.m_Start == node;
            bool dstEndsAtNode = dstEdge.m_End == node;

            if ((!srcEndsAtNode && !srcStartsAtNode) || (!dstStartsAtNode && !dstEndsAtNode))
            {
                return false;
            }

            float2 rawIn = srcEndsAtNode
                ? (srcCurve.m_Bezier.d.xz - srcCurve.m_Bezier.c.xz)
                : (srcCurve.m_Bezier.a.xz - srcCurve.m_Bezier.b.xz);

            if (math.lengthsq(rawIn) < 1e-6f)
            {
                rawIn = srcEndsAtNode
                    ? (srcCurve.m_Bezier.d.xz - srcCurve.m_Bezier.a.xz)
                    : (srcCurve.m_Bezier.a.xz - srcCurve.m_Bezier.d.xz);
            }

            float2 rawOut = dstStartsAtNode
                ? (dstCurve.m_Bezier.b.xz - dstCurve.m_Bezier.a.xz)
                : (dstCurve.m_Bezier.c.xz - dstCurve.m_Bezier.d.xz);

            if (math.lengthsq(rawOut) < 1e-6f)
            {
                rawOut = dstStartsAtNode
                    ? (dstCurve.m_Bezier.d.xz - dstCurve.m_Bezier.a.xz)
                    : (dstCurve.m_Bezier.a.xz - dstCurve.m_Bezier.d.xz);
            }

            if (math.lengthsq(rawIn) < 1e-6f || math.lengthsq(rawOut) < 1e-6f)
            {
                return false;
            }

            float2 dirIn = math.normalize(rawIn);
            float2 dirOut = math.normalize(rawOut);
            return math.dot(dirIn, dirOut) < UTurnDotThreshold;
        }

        public static bool IsUTurn(Entity sourceEdge, Entity targetEdge, Entity node, ComponentLookup<Edge> edgeData, ComponentLookup<Curve> curveData)
        {
            if (sourceEdge.Equals(targetEdge))
            {
                return true;
            }

            if (!edgeData.HasComponent(sourceEdge) || !edgeData.HasComponent(targetEdge) ||
                !curveData.HasComponent(sourceEdge) || !curveData.HasComponent(targetEdge))
            {
                return false;
            }

            return EvaluateUTurnGeometry(
                sourceEdge,
                targetEdge,
                node,
                edgeData[sourceEdge],
                edgeData[targetEdge],
                curveData[sourceEdge],
                curveData[targetEdge]);
        }

        public static bool IsUTurn(EntityManager entityManager, Entity sourceEdge, Entity targetEdge, Entity node)
        {
            if (sourceEdge.Equals(targetEdge))
            {
                return true;
            }

            if (!entityManager.Exists(sourceEdge) || !entityManager.Exists(targetEdge) ||
                !entityManager.HasComponent<Edge>(sourceEdge) || !entityManager.HasComponent<Edge>(targetEdge) ||
                !entityManager.HasComponent<Curve>(sourceEdge) || !entityManager.HasComponent<Curve>(targetEdge))
            {
                return false;
            }

            return EvaluateUTurnGeometry(
                sourceEdge,
                targetEdge,
                node,
                entityManager.GetComponentData<Edge>(sourceEdge),
                entityManager.GetComponentData<Edge>(targetEdge),
                entityManager.GetComponentData<Curve>(sourceEdge),
                entityManager.GetComponentData<Curve>(targetEdge));
        }

        /// <summary>
        /// Checks if a node is a real public street crossroads intersection (at least 3 public road edges).
        /// Excludes 2-edge straight/curved segments, building driveways, parking facility internal roads, and roundabouts.
        /// </summary>
        public static bool IsRealPublicIntersection(EntityManager entityManager, Entity node)
        {
            if (!entityManager.Exists(node) ||
                entityManager.HasComponent<Deleted>(node) ||
                entityManager.HasComponent<Game.Tools.Temp>(node) ||
                entityManager.HasComponent<Roundabout>(node) ||
                entityManager.HasComponent<Owner>(node) || // Internal building/lot node
                IsMoveableBridgeNode(entityManager, node) ||
                !entityManager.HasBuffer<ConnectedEdge>(node) ||
                !entityManager.HasBuffer<Game.Net.SubLane>(node))
            {
                return false;
            }

            DynamicBuffer<ConnectedEdge> connectedEdges = entityManager.GetBuffer<ConnectedEdge>(node);
            if (connectedEdges.Length < 3)
            {
                return false;
            }

            int publicRoadCount = 0;
            for (int i = 0; i < connectedEdges.Length; i++)
            {
                Entity edgeEntity = connectedEdges[i].m_Edge;
                if (!entityManager.Exists(edgeEntity) ||
                    entityManager.HasComponent<Deleted>(edgeEntity) ||
                    entityManager.HasComponent<Game.Tools.Temp>(edgeEntity) ||
                    entityManager.HasComponent<Owner>(edgeEntity)) // Building driveway / parking lot road
                {
                    continue;
                }

                if (IsPublicRoadEdge(entityManager, edgeEntity))
                {
                    publicRoadCount++;
                }
            }

            return publicRoadCount >= 3;
        }

        /// <summary>
        /// Determines if a node is a driveway or 2-edge road segment that has car lane restrictions
        /// that could block vehicle access to buildings or parking structures.
        /// Preserves Roundabouts, Moveable Bridges, 3+ way Owner asset junctions, and active track overrides.
        /// </summary>
        public static bool IsDrivewayOrSegmentWithOverrides(EntityManager entityManager, Entity node)
        {
            if (!entityManager.Exists(node) ||
                entityManager.HasComponent<Deleted>(node) ||
                entityManager.HasComponent<Game.Tools.Temp>(node) ||
                entityManager.HasComponent<Roundabout>(node) ||
                IsMoveableBridgeNode(entityManager, node) ||
                !HasCustomLaneOverrides(entityManager, node))
            {
                return false;
            }

            // Never wipe overrides that actually contain Track (tram/train/subway) connections
            if (HasTrackOverrides(entityManager, node))
            {
                return false;
            }

            if (IsRealPublicIntersection(entityManager, node))
            {
                return false;
            }

            if (!entityManager.HasBuffer<ConnectedEdge>(node))
            {
                return false;
            }

            DynamicBuffer<ConnectedEdge> connectedEdges = entityManager.GetBuffer<ConnectedEdge>(node);
            int activeEdgeCount = 0;
            int publicRoadCount = 0;
            bool hasOwnerDrivewayEdge = false;

            for (int i = 0; i < connectedEdges.Length; i++)
            {
                Entity edgeEntity = connectedEdges[i].m_Edge;
                if (!entityManager.Exists(edgeEntity) ||
                    entityManager.HasComponent<Deleted>(edgeEntity) ||
                    entityManager.HasComponent<Game.Tools.Temp>(edgeEntity))
                {
                    continue;
                }

                activeEdgeCount++;
                if (entityManager.HasComponent<Owner>(edgeEntity))
                {
                    hasOwnerDrivewayEdge = true;
                }
                else if (IsPublicRoadEdge(entityManager, edgeEntity))
                {
                    publicRoadCount++;
                }
            }

            // Preserve custom 3+ way internal asset intersections (e.g. station/interchange hubs without public roads)
            if (entityManager.HasComponent<Owner>(node) && activeEdgeCount >= 3)
            {
                return false;
            }

            // Target 1-edge/2-edge segments (including demolished 3-way road+tram junctions) and driveway junctions (< 3 public roads)
            return activeEdgeCount < 3 || (hasOwnerDrivewayEdge && publicRoadCount < 3);
        }

        public static bool HasCustomLaneOverrides(EntityManager entityManager, Entity node)
        {
            return entityManager.Exists(node) &&
                   (entityManager.HasBuffer<ModifiedLaneConnections>(node) || entityManager.HasComponent<ModifiedConnections>(node));
        }

        /// <summary>
        /// Computes an order-independent, save-stable structural signature of a node and its connected road branches
        /// (public road count, edge direction relative to node, road/upgrade/composition flags, width, offset,
        /// and per-lane flags/carriageway/group/lateral positions).
        /// Stable across mid-block edge splits, transit stop bay changes, network refreshes, and save/load,
        /// while changing when branches are added/removed, roads are upgraded/replaced, medians/lanes/directions change,
        /// or one-way directions flip.
        /// </summary>
        public static int ComputeTopologyHash(EntityManager entityManager, Entity node)
        {
            if (!entityManager.Exists(node) || !entityManager.HasBuffer<ConnectedEdge>(node))
            {
                return 0;
            }

            int nodeSig = 0;
            if (entityManager.HasComponent<Upgraded>(node))
            {
                Upgraded nodeUpgraded = entityManager.GetComponentData<Upgraded>(node);
                nodeSig = unchecked((nodeSig * 397) ^ (int)nodeUpgraded.m_Flags.m_General);
                nodeSig = unchecked((nodeSig * 397) ^ (int)nodeUpgraded.m_Flags.m_Left);
                nodeSig = unchecked((nodeSig * 397) ^ (int)nodeUpgraded.m_Flags.m_Right);
            }
            if (entityManager.HasComponent<TrafficLights>(node))
            {
                nodeSig = unchecked((nodeSig * 397) ^ (int)entityManager.GetComponentData<TrafficLights>(node).m_Flags);
            }

            DynamicBuffer<ConnectedEdge> connectedEdges = entityManager.GetBuffer<ConnectedEdge>(node);
            int acc = 0;
            int activeEdges = 0;
            int publicRoadEdges = 0;

            for (int i = 0; i < connectedEdges.Length; i++)
            {
                Entity edgeEntity = connectedEdges[i].m_Edge;
                if (!entityManager.Exists(edgeEntity) ||
                    entityManager.HasComponent<Deleted>(edgeEntity) ||
                    entityManager.HasComponent<Game.Tools.Temp>(edgeEntity))
                {
                    continue;
                }

                activeEdges++;
                bool isOwner = entityManager.HasComponent<Owner>(edgeEntity);
                bool isStart = entityManager.HasComponent<Edge>(edgeEntity) &&
                               entityManager.GetComponentData<Edge>(edgeEntity).m_Start == node;

                int carLaneCount = 0;
                int bikeLaneCount = 0;
                int trackLaneCount = 0;
                bool hasPublicRoad = false;
                int edgeMetaSig = 0;
                int laneLayoutSig = 0;

                if (entityManager.HasComponent<Road>(edgeEntity))
                {
                    edgeMetaSig = unchecked((edgeMetaSig * 397) ^ (int)entityManager.GetComponentData<Road>(edgeEntity).m_Flags);
                }

                if (entityManager.HasComponent<Upgraded>(edgeEntity))
                {
                    Upgraded upgraded = entityManager.GetComponentData<Upgraded>(edgeEntity);
                    edgeMetaSig = unchecked((edgeMetaSig * 397) ^ (int)upgraded.m_Flags.m_General);
                    edgeMetaSig = unchecked((edgeMetaSig * 397) ^ (int)upgraded.m_Flags.m_Left);
                    edgeMetaSig = unchecked((edgeMetaSig * 397) ^ (int)upgraded.m_Flags.m_Right);
                }

                if (entityManager.HasComponent<Composition>(edgeEntity))
                {
                    Composition comp = entityManager.GetComponentData<Composition>(edgeEntity);

                    if (entityManager.HasComponent<NetCompositionData>(comp.m_Edge))
                    {
                        NetCompositionData compData = entityManager.GetComponentData<NetCompositionData>(comp.m_Edge);
                        edgeMetaSig = unchecked((edgeMetaSig * 397) ^ (int)compData.m_Flags.m_General);
                        edgeMetaSig = unchecked((edgeMetaSig * 397) ^ (int)compData.m_Flags.m_Left);
                        edgeMetaSig = unchecked((edgeMetaSig * 397) ^ (int)compData.m_Flags.m_Right);
                        edgeMetaSig = unchecked((edgeMetaSig * 397) ^ (int)math.round(compData.m_Width * 100f));
                        edgeMetaSig = unchecked((edgeMetaSig * 397) ^ (int)math.round(compData.m_MiddleOffset * 100f));
                    }

                    Entity nodeEndCompEntity = isStart ? comp.m_StartNode : comp.m_EndNode;
                    if (entityManager.HasComponent<NetCompositionData>(nodeEndCompEntity))
                    {
                        NetCompositionData endCompData = entityManager.GetComponentData<NetCompositionData>(nodeEndCompEntity);
                        edgeMetaSig = unchecked((edgeMetaSig * 397) ^ (int)endCompData.m_Flags.m_General);
                        edgeMetaSig = unchecked((edgeMetaSig * 397) ^ (int)endCompData.m_Flags.m_Left);
                        edgeMetaSig = unchecked((edgeMetaSig * 397) ^ (int)endCompData.m_Flags.m_Right);
                    }

                    if (entityManager.HasBuffer<NetCompositionLane>(comp.m_Edge))
                    {
                        DynamicBuffer<NetCompositionLane> lanes = entityManager.GetBuffer<NetCompositionLane>(comp.m_Edge);
                        for (int l = 0; l < lanes.Length; l++)
                        {
                            NetCompositionLane lane = lanes[l];
                            LaneFlags flags = lane.m_Flags;
                            if ((flags & (LaneFlags.Slave | LaneFlags.Master)) == LaneFlags.Slave)
                            {
                                continue;
                            }

                            laneLayoutSig = unchecked((laneLayoutSig * 397) ^ (int)flags);
                            laneLayoutSig = unchecked((laneLayoutSig * 397) ^ lane.m_Carriageway);
                            laneLayoutSig = unchecked((laneLayoutSig * 397) ^ lane.m_Group);
                            laneLayoutSig = unchecked((laneLayoutSig * 397) ^ (int)math.round(lane.m_Position.x * 100f));

                            if ((flags & LaneFlags.Track) != 0)
                            {
                                trackLaneCount++;
                            }

                            if ((flags & (LaneFlags.Road | LaneFlags.BicyclesOnly)) == LaneFlags.Road)
                            {
                                carLaneCount++;
                                hasPublicRoad = true;
                            }
                            else if ((flags & LaneFlags.BicyclesOnly) != 0)
                            {
                                bikeLaneCount++;
                            }
                        }
                    }
                }

                if (!isOwner && hasPublicRoad)
                {
                    publicRoadEdges++;
                }

                int branchSig = (isOwner ? 1 : 0);
                branchSig = unchecked((branchSig * 397) ^ (isStart ? 1 : 0));
                branchSig = unchecked((branchSig * 397) ^ carLaneCount);
                branchSig = unchecked((branchSig * 397) ^ bikeLaneCount);
                branchSig = unchecked((branchSig * 397) ^ trackLaneCount);
                branchSig = unchecked((branchSig * 397) ^ edgeMetaSig);
                branchSig = unchecked((branchSig * 397) ^ laneLayoutSig);
                branchSig = unchecked(branchSig * 0x45d9f3b);
                branchSig ^= branchSig >> 16;
                acc = unchecked(acc + branchSig);
            }

            int result = unchecked((activeEdges * 397) ^ publicRoadEdges);
            result = unchecked((result * 397) ^ nodeSig);
            return unchecked((result * 397) ^ acc);
        }

        /// <summary>
        /// Computes an in-session, order-independent signature of the exact Edge entities and PrefabRefs
        /// connected to a node. Not persisted across save/load, allowing detection of same-layout road replacements
        /// where Traffic's SyncCustomLaneConnectionsSystem still wipes overrides on prefab change.
        /// </summary>
        public static int ComputeSessionEdgeSignature(EntityManager entityManager, Entity node)
        {
            if (!entityManager.Exists(node) || !entityManager.HasBuffer<ConnectedEdge>(node))
            {
                return 0;
            }

            DynamicBuffer<ConnectedEdge> connectedEdges = entityManager.GetBuffer<ConnectedEdge>(node);
            int acc = 0;
            int activeEdges = 0;

            for (int i = 0; i < connectedEdges.Length; i++)
            {
                Entity edgeEntity = connectedEdges[i].m_Edge;
                if (!entityManager.Exists(edgeEntity) ||
                    entityManager.HasComponent<Deleted>(edgeEntity) ||
                    entityManager.HasComponent<Game.Tools.Temp>(edgeEntity))
                {
                    continue;
                }

                activeEdges++;
                int prefabIndex = entityManager.HasComponent<PrefabRef>(edgeEntity)
                    ? entityManager.GetComponentData<PrefabRef>(edgeEntity).m_Prefab.Index
                    : 0;
                bool isStart = entityManager.HasComponent<Edge>(edgeEntity) &&
                               entityManager.GetComponentData<Edge>(edgeEntity).m_Start == node;

                int sig = edgeEntity.Index;
                sig = unchecked((sig * 397) ^ edgeEntity.Version);
                sig = unchecked((sig * 397) ^ prefabIndex);
                sig = unchecked((sig * 397) ^ (isStart ? 1 : 0));
                sig = unchecked(sig * 0x45d9f3b);
                sig ^= sig >> 16;
                acc = unchecked(acc + sig);
            }

            return unchecked((activeEdges * 397) ^ acc);
        }

        /// <summary>
        /// Removes unsafe connections and U-turns from a customized intersection,
        /// preserving all user-defined safe forward/turn connections and track movement intact.
        /// </summary>
        public static bool CleanCustomizedNodeUnsafe(EntityManager entityManager, Entity node)
        {
            if (!entityManager.Exists(node) || entityManager.HasComponent<Deleted>(node))
            {
                return false;
            }

            if (!entityManager.HasBuffer<ModifiedLaneConnections>(node))
            {
                if (entityManager.HasComponent<ModifiedConnections>(node))
                {
                    entityManager.RemoveComponent<ModifiedConnections>(node);
                }
                return false;
            }

            DynamicBuffer<ModifiedLaneConnections> modifiedLanes = entityManager.GetBuffer<ModifiedLaneConnections>(node);
            bool anyChanged = false;

            for (int i = modifiedLanes.Length - 1; i >= 0; i--)
            {
                Entity connEntity = modifiedLanes[i].modifiedConnections;
                if (connEntity == Entity.Null || !entityManager.Exists(connEntity) || !entityManager.HasBuffer<GeneratedConnection>(connEntity))
                {
                    continue;
                }

                DynamicBuffer<GeneratedConnection> connections = entityManager.GetBuffer<GeneratedConnection>(connEntity);

                for (int j = connections.Length - 1; j >= 0; j--)
                {
                    GeneratedConnection conn = connections[j];
                    bool invalidEdge = !EntityManagerIsValidEdge(entityManager, conn.sourceEntity) ||
                                       !EntityManagerIsValidEdge(entityManager, conn.targetEntity);

                    bool hasTrack = (conn.method & PathMethod.Track) != 0;
                    bool hasRoad = (conn.method & PathMethod.Road) != 0;

                    if (hasTrack && !hasRoad)
                    {
                        if (invalidEdge)
                        {
                            connections.RemoveAt(j);
                            anyChanged = true;
                        }
                        continue;
                    }

                    // Preserve bike-only connections (e.g. SharedCarBike -> Bike transitions)
                    if (!hasRoad && (conn.method & PathMethod.Bicycle) != 0 && !invalidEdge)
                    {
                        continue;
                    }

                    bool isUTurn = !invalidEdge && IsUTurn(entityManager, conn.sourceEntity, conn.targetEntity, node);
                    bool shouldStripRoad = invalidEdge || isUTurn || conn.isUnsafe;

                    if (!shouldStripRoad)
                    {
                        continue;
                    }

                    if (hasTrack && !invalidEdge)
                    {
                        // Shared Road + Track connection: remove Road/Bicycle car permissions while keeping Track
                        conn.method &= ~(PathMethod.Road | PathMethod.Bicycle);
                        conn.isUnsafe = false;
                        if (conn.method == default)
                        {
                            connections.RemoveAt(j);
                        }
                        else
                        {
                            connections[j] = conn;
                        }
                    }
                    else
                    {
                        connections.RemoveAt(j);
                    }
                    anyChanged = true;
                }
            }

            if (anyChanged && !entityManager.HasComponent<Updated>(node))
            {
                entityManager.AddComponent<Updated>(node);
            }

            return anyChanged;
        }

        /// <summary>
        /// Releases lane connection overrides from a node back to vanilla road simulation.
        /// Used to restore driveway and straight-road access for buildings and parking garages.
        /// </summary>
        public static bool ReleaseNodeToVanilla(EntityManager entityManager, Entity node)
        {
            if (!entityManager.Exists(node))
            {
                return false;
            }

            bool changed = false;
            using NativeList<Entity> toDestroy = new NativeList<Entity>(Allocator.Temp);

            if (entityManager.HasBuffer<ModifiedLaneConnections>(node))
            {
                DynamicBuffer<ModifiedLaneConnections> modifiedConnections = entityManager.GetBuffer<ModifiedLaneConnections>(node);
                for (int i = 0; i < modifiedConnections.Length; i++)
                {
                    Entity connEntity = modifiedConnections[i].modifiedConnections;
                    if (connEntity != Entity.Null && entityManager.Exists(connEntity))
                    {
                        toDestroy.Add(connEntity);
                    }
                }
                entityManager.RemoveComponent<ModifiedLaneConnections>(node);
                changed = true;
            }

            for (int i = 0; i < toDestroy.Length; i++)
            {
                if (entityManager.Exists(toDestroy[i]))
                {
                    entityManager.DestroyEntity(toDestroy[i]);
                }
            }

            if (entityManager.HasComponent<ModifiedConnections>(node))
            {
                entityManager.RemoveComponent<ModifiedConnections>(node);
                changed = true;
            }

            if (changed && !entityManager.HasComponent<Deleted>(node) && !entityManager.HasComponent<Updated>(node))
            {
                entityManager.AddComponent<Updated>(node);
            }

            return changed;
        }

        private static bool EntityManagerIsValidEdge(EntityManager entityManager, Entity edge)
        {
            return edge != Entity.Null &&
                   entityManager.Exists(edge) &&
                   !entityManager.HasComponent<Deleted>(edge);
        }

        private static bool HasTrackOverrides(EntityManager entityManager, Entity node)
        {
            if (!entityManager.HasBuffer<ModifiedLaneConnections>(node))
            {
                return false;
            }

            DynamicBuffer<ModifiedLaneConnections> modLanes = entityManager.GetBuffer<ModifiedLaneConnections>(node);
            for (int i = 0; i < modLanes.Length; i++)
            {
                Entity connEntity = modLanes[i].modifiedConnections;
                if (connEntity == Entity.Null || !entityManager.Exists(connEntity) || !entityManager.HasBuffer<GeneratedConnection>(connEntity))
                {
                    continue;
                }

                DynamicBuffer<GeneratedConnection> conns = entityManager.GetBuffer<GeneratedConnection>(connEntity);
                for (int j = 0; j < conns.Length; j++)
                {
                    if ((conns[j].method & PathMethod.Track) != 0)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool IsMoveableBridgeNode(EntityManager entityManager, Entity node)
        {
            if (!entityManager.HasComponent<TrafficLights>(node))
            {
                return false;
            }

            TrafficLights trafficLights = entityManager.GetComponentData<TrafficLights>(node);
            return (trafficLights.m_Flags & TrafficLightFlags.MoveableBridge) != 0;
        }

        private static bool IsPublicRoadEdge(EntityManager entityManager, Entity edgeEntity)
        {
            if (!entityManager.Exists(edgeEntity) || !entityManager.HasComponent<Composition>(edgeEntity))
            {
                return false;
            }

            Composition composition = entityManager.GetComponentData<Composition>(edgeEntity);
            if (!entityManager.HasBuffer<NetCompositionLane>(composition.m_Edge))
            {
                return false;
            }

            DynamicBuffer<NetCompositionLane> lanes = entityManager.GetBuffer<NetCompositionLane>(composition.m_Edge);
            for (int laneIndex = 0; laneIndex < lanes.Length; laneIndex++)
            {
                // Pure track/rail edges and dedicated bicycle paths do NOT count as public car road branches
                if ((lanes[laneIndex].m_Flags & (LaneFlags.Road | LaneFlags.BicyclesOnly)) == LaneFlags.Road)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Checks if a node or any of its connected edges carry track lanes (tram or train).
        /// </summary>
        public static bool HasTrackLanes(EntityManager entityManager, Entity node)
        {
            if (!entityManager.Exists(node))
            {
                return false;
            }

            if (entityManager.HasBuffer<Game.Net.SubLane>(node))
            {
                DynamicBuffer<Game.Net.SubLane> subLanes = entityManager.GetBuffer<Game.Net.SubLane>(node);
                for (int i = 0; i < subLanes.Length; i++)
                {
                    if ((subLanes[i].m_PathMethods & PathMethod.Track) != 0)
                    {
                        return true;
                    }
                }
            }

            if (entityManager.HasBuffer<ConnectedEdge>(node))
            {
                DynamicBuffer<ConnectedEdge> connectedEdges = entityManager.GetBuffer<ConnectedEdge>(node);
                for (int i = 0; i < connectedEdges.Length; i++)
                {
                    Entity edge = connectedEdges[i].m_Edge;
                    if (!entityManager.Exists(edge))
                    {
                        continue;
                    }

                    if (entityManager.HasBuffer<Game.Net.SubLane>(edge))
                    {
                        DynamicBuffer<Game.Net.SubLane> edgeLanes = entityManager.GetBuffer<Game.Net.SubLane>(edge);
                        for (int j = 0; j < edgeLanes.Length; j++)
                        {
                            if ((edgeLanes[j].m_PathMethods & PathMethod.Track) != 0)
                            {
                                return true;
                            }
                        }
                    }

                    if (entityManager.HasComponent<Composition>(edge))
                    {
                        Composition comp = entityManager.GetComponentData<Composition>(edge);
                        if (entityManager.HasBuffer<NetCompositionLane>(comp.m_Edge))
                        {
                            DynamicBuffer<NetCompositionLane> lanes = entityManager.GetBuffer<NetCompositionLane>(comp.m_Edge);
                            for (int k = 0; k < lanes.Length; k++)
                            {
                                if ((lanes[k].m_Flags & LaneFlags.Track) != 0)
                                {
                                    return true;
                                }
                            }
                        }
                    }
                }
            }

            return false;
        }
    }
}
