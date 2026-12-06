using System;
using System.Collections.Generic;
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

        private static bool TryGetApproachAndExitDirections(
            Entity sourceEdge,
            Entity targetEdge,
            Entity node,
            in Edge srcEdge,
            in Edge dstEdge,
            in Curve srcCurve,
            in Curve dstCurve,
            out float2 dirIn,
            out float2 dirOut)
        {
            dirIn = default;
            dirOut = default;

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

            dirIn = math.normalize(rawIn);
            dirOut = math.normalize(rawOut);
            return true;
        }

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

            if (!TryGetApproachAndExitDirections(sourceEdge, targetEdge, node, in srcEdge, in dstEdge, in srcCurve, in dstCurve, out float2 dirIn, out float2 dirOut))
            {
                return false;
            }

            return math.dot(dirIn, dirOut) < UTurnDotThreshold;
        }

        public static float ScoreRoadTransition(EntityManager entityManager, Entity node, in GeneratedConnection conn)
        {
            float alignment = 0f;
            if (!conn.sourceEntity.Equals(conn.targetEntity) &&
                entityManager.Exists(conn.sourceEntity) && entityManager.Exists(conn.targetEntity) &&
                entityManager.HasComponent<Edge>(conn.sourceEntity) && entityManager.HasComponent<Edge>(conn.targetEntity) &&
                entityManager.HasComponent<Curve>(conn.sourceEntity) && entityManager.HasComponent<Curve>(conn.targetEntity))
            {
                Edge srcEdge = entityManager.GetComponentData<Edge>(conn.sourceEntity);
                Edge dstEdge = entityManager.GetComponentData<Edge>(conn.targetEntity);
                Curve srcCurve = entityManager.GetComponentData<Curve>(conn.sourceEntity);
                Curve dstCurve = entityManager.GetComponentData<Curve>(conn.targetEntity);
                if (TryGetApproachAndExitDirections(conn.sourceEntity, conn.targetEntity, node, in srcEdge, in dstEdge, in srcCurve, in dstCurve, out float2 dirIn, out float2 dirOut))
                {
                    alignment = math.dot(dirIn, dirOut);
                }
            }
            else if (conn.sourceEntity.Equals(conn.targetEntity))
            {
                alignment = -1f;
            }

            // Tie-break by lateral lane alignment across the node (c0.x and -c1.x are in the same left-to-right order)
            float lateralDelta = math.abs(conn.lanePositionMap.c0.x + conn.lanePositionMap.c1.x);
            return alignment - 0.01f * lateralDelta;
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
        /// Checks if a node is a real public street crossroads intersection (at least 3 public road edges)
        /// or a 2-edge public road/highway transition (e.g. lane count expansion/merge or unsafe split).
        /// Excludes identical 2-edge mid-block road segments, building driveways, parking facility internal roads, and roundabouts.
        /// </summary>
        public static bool IsRealPublicIntersection(EntityManager entityManager, Entity node)
        {
            if (!entityManager.Exists(node) ||
                entityManager.HasComponent<Deleted>(node) ||
                entityManager.HasComponent<Game.Tools.Temp>(node) ||
                entityManager.HasComponent<Roundabout>(node) ||
                IsMoveableBridgeNode(entityManager, node) ||
                !entityManager.HasBuffer<ConnectedEdge>(node) ||
                !entityManager.HasBuffer<Game.Net.SubLane>(node))
            {
                return false;
            }

            bool hasOwnerNode = entityManager.HasComponent<Owner>(node);
            DynamicBuffer<ConnectedEdge> connectedEdges = entityManager.GetBuffer<ConnectedEdge>(node);
            if (connectedEdges.Length < 2)
            {
                return false;
            }

            int activeEdgeCount = 0;
            int publicRoadCount = 0;
            int publicTrackOnlyCount = 0;
            bool hasOwnerRoadEdge = false;
            bool hasOwnerTrackOnlyEdge = false;
            Entity firstPublicEdge = Entity.Null;
            Entity secondPublicEdge = Entity.Null;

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
                bool isRoadEdge = IsPublicRoadEdge(entityManager, edgeEntity);
                bool isTrackOnlyEdge = !isRoadEdge && IsTrackOnlyEdge(entityManager, edgeEntity);

                if (entityManager.HasComponent<Owner>(edgeEntity)) // Building driveway / parking lot / station edge
                {
                    if (isRoadEdge)
                    {
                        hasOwnerRoadEdge = true;
                    }
                    else if (isTrackOnlyEdge)
                    {
                        hasOwnerTrackOnlyEdge = true;
                    }
                    continue;
                }

                if (isRoadEdge)
                {
                    publicRoadCount++;
                    if (firstPublicEdge == Entity.Null)
                    {
                        firstPublicEdge = edgeEntity;
                    }
                    else if (secondPublicEdge == Entity.Null)
                    {
                        secondPublicEdge = edgeEntity;
                    }
                }
                else if (isTrackOnlyEdge)
                {
                    publicTrackOnlyCount++;
                }
            }

            // Internal building/parking nodes are excluded; only allow Owner boundary nodes where an in-between
            // road tram station/track asset connects strictly via pure track edges to >= 2 non-Owner public roads.
            if (hasOwnerNode)
            {
                return !hasOwnerRoadEdge && hasOwnerTrackOnlyEdge && publicRoadCount >= 2;
            }

            if (publicRoadCount >= 3)
            {
                return true;
            }

            // Two public roads meeting an unowned pure track branch (e.g. tram/rail junction onto street).
            if (publicRoadCount == 2 && !hasOwnerRoadEdge && (publicTrackOnlyCount > 0 || hasOwnerTrackOnlyEdge))
            {
                return true;
            }

            return activeEdgeCount == 2 &&
                   publicRoadCount == 2 &&
                   !hasOwnerRoadEdge &&
                   IsPublicTwoEdgeTransition(entityManager, node, firstPublicEdge, secondPublicEdge);
        }

        private static bool IsPublicTwoEdgeTransition(EntityManager entityManager, Entity node, Entity edgeA, Entity edgeB)
        {
            if (edgeA == Entity.Null || edgeB == Entity.Null ||
                !CountEdgeDirectionalLanes(entityManager, node, edgeA, out int inCarA, out int outCarA, out bool isHighwayA) ||
                !CountEdgeDirectionalLanes(entityManager, node, edgeB, out int inCarB, out int outCarB, out bool isHighwayB))
            {
                return false;
            }

            // Catch directional car lane expansions/merges (e.g. 3->4 or 4->3 highway transitions)
            // without pulling ordinary mid-block city street segments into lane overrides.
            if (inCarA != outCarB || inCarB != outCarA)
            {
                return true;
            }

            if (isHighwayA || isHighwayB)
            {
                if (HasNonSideUnsafeOrUTurnNodeSubLane(entityManager, node))
                {
                    return true;
                }

                // Preserve already-cleaned unequal-prefab highway transitions from being reverted to vanilla.
                if (entityManager.HasComponent<TrafficSettingsAutoManaged>(node) &&
                    HasDifferentPrefabOrComposition(entityManager, edgeA, edgeB, checkComposition: false))
                {
                    return true;
                }

                return false;
            }

            // Non-highway 2-edge road transitions with differing compositions/prefabs (e.g. in-between road tram
            // stations / median platform breaks) create real edge-to-edge Car U-turn/unsafe sublanes at the node.
            if (HasDifferentPrefabOrComposition(entityManager, edgeA, edgeB, checkComposition: true) &&
                (HasNonSideUnsafeOrUTurnNodeSubLane(entityManager, node, carOnly: true, excludeMiddleSegment: true) ||
                 entityManager.HasComponent<TrafficSettingsAutoManaged>(node)))
            {
                return true;
            }

            return false;
        }

        private static bool HasDifferentPrefabOrComposition(EntityManager entityManager, Entity edgeA, Entity edgeB, bool checkComposition)
        {
            if (entityManager.HasComponent<PrefabRef>(edgeA) &&
                entityManager.HasComponent<PrefabRef>(edgeB) &&
                entityManager.GetComponentData<PrefabRef>(edgeA).m_Prefab != entityManager.GetComponentData<PrefabRef>(edgeB).m_Prefab)
            {
                return true;
            }

            if (checkComposition &&
                entityManager.HasComponent<Composition>(edgeA) &&
                entityManager.HasComponent<Composition>(edgeB) &&
                entityManager.GetComponentData<Composition>(edgeA).m_Edge != entityManager.GetComponentData<Composition>(edgeB).m_Edge)
            {
                return true;
            }

            return false;
        }

        private static bool CountEdgeDirectionalLanes(
            EntityManager entityManager,
            Entity node,
            Entity edgeEntity,
            out int inCar,
            out int outCar,
            out bool isHighway)
        {
            inCar = 0;
            outCar = 0;
            isHighway = false;

            if (!entityManager.HasComponent<Edge>(edgeEntity) || !entityManager.HasComponent<Composition>(edgeEntity))
            {
                return false;
            }

            Edge edge = entityManager.GetComponentData<Edge>(edgeEntity);
            if (edge.m_Start != node && edge.m_End != node)
            {
                return false;
            }

            bool isEnd = edge.m_End == node;
            Composition comp = entityManager.GetComponentData<Composition>(edgeEntity);
            if (!entityManager.HasBuffer<NetCompositionLane>(comp.m_Edge))
            {
                return false;
            }

            if (entityManager.HasComponent<RoadComposition>(comp.m_Edge))
            {
                isHighway = (entityManager.GetComponentData<RoadComposition>(comp.m_Edge).m_Flags & Game.Prefabs.RoadFlags.UseHighwayRules) != 0;
            }

            DynamicBuffer<NetCompositionLane> lanes = entityManager.GetBuffer<NetCompositionLane>(comp.m_Edge);
            for (int i = 0; i < lanes.Length; i++)
            {
                NetCompositionLane cl = lanes[i];
                LaneFlags flags = cl.m_Flags;
                if ((flags & LaneFlags.Master) != 0 || (flags & LaneFlags.Road) == 0)
                {
                    continue;
                }

                bool isTwoway = (flags & LaneFlags.Twoway) != 0;
                bool isSourceDir = isEnd == ((flags & LaneFlags.Invert) == 0);
                bool disconnected = isSourceDir
                    ? (flags & LaneFlags.DisconnectedEnd) != 0
                    : (flags & LaneFlags.DisconnectedStart) != 0;
                if (disconnected)
                {
                    continue;
                }

                bool canBeSource = isTwoway || isSourceDir;
                bool canBeTarget = isTwoway || !isSourceDir;
                if ((flags & LaneFlags.BicyclesOnly) == 0)
                {
                    if (canBeSource) inCar++;
                    if (canBeTarget) outCar++;
                }
            }

            return true;
        }

        private static bool HasNonSideUnsafeOrUTurnNodeSubLane(
            EntityManager entityManager,
            Entity node,
            bool carOnly = false,
            bool excludeMiddleSegment = false)
        {
            if (!entityManager.HasBuffer<Game.Net.SubLane>(node))
            {
                return false;
            }

            PathMethod requiredMethod = carOnly ? PathMethod.Road : (PathMethod.Road | PathMethod.Bicycle);
            DynamicBuffer<Game.Net.SubLane> subLanes = entityManager.GetBuffer<Game.Net.SubLane>(node);
            for (int i = 0; i < subLanes.Length; i++)
            {
                Game.Net.SubLane sub = subLanes[i];
                if ((sub.m_PathMethods & requiredMethod) == 0 ||
                    !entityManager.Exists(sub.m_SubLane) ||
                    !entityManager.HasComponent<Game.Net.CarLane>(sub.m_SubLane))
                {
                    continue;
                }

                if (excludeMiddleSegment && entityManager.HasComponent<Lane>(sub.m_SubLane))
                {
                    Lane lane = entityManager.GetComponentData<Lane>(sub.m_SubLane);
                    int startSeg = (lane.m_StartNode.GetLaneIndex() >> 8) & 0xFF;
                    int endSeg = (lane.m_EndNode.GetLaneIndex() >> 8) & 0xFF;
                    if (startSeg == 1 || endSeg == 1)
                    {
                        continue;
                    }
                }

                CarLaneFlags carFlags = entityManager.GetComponentData<Game.Net.CarLane>(sub.m_SubLane).m_Flags;
                if ((carFlags & CarLaneFlags.SideConnection) == 0 &&
                    (carFlags & (CarLaneFlags.Unsafe | CarLaneFlags.UTurnLeft | CarLaneFlags.UTurnRight)) != 0)
                {
                    return true;
                }
            }

            return false;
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
        public static int ComputeTopologyHash(EntityManager entityManager, Entity node, bool includeNodeSignals = true)
        {
            if (!entityManager.Exists(node) || !entityManager.HasBuffer<ConnectedEdge>(node))
            {
                return 0;
            }

            int nodeSig = 0;
            if (includeNodeSignals)
            {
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

        private readonly struct TargetGroupKey : IEquatable<TargetGroupKey>
        {
            public readonly Entity Edge;
            public readonly int Carriageway;
            public readonly int Group;

            public TargetGroupKey(Entity edge, int carriageway, int group)
            {
                Edge = edge;
                Carriageway = carriageway;
                Group = group;
            }

            public bool Equals(TargetGroupKey other) =>
                Edge.Equals(other.Edge) && Carriageway == other.Carriageway && Group == other.Group;

            public override bool Equals(object obj) => obj is TargetGroupKey other && Equals(other);

            public override int GetHashCode()
            {
                int hash = Edge.GetHashCode();
                hash = unchecked((hash * 397) ^ Carriageway);
                return unchecked((hash * 397) ^ Group);
            }
        }

        internal readonly struct TargetLaneKey : IEquatable<TargetLaneKey>
        {
            public readonly Entity Edge;
            public readonly int LaneIndex;

            public TargetLaneKey(Entity edge, int laneIndex)
            {
                Edge = edge;
                LaneIndex = laneIndex;
            }

            public bool Equals(TargetLaneKey other) =>
                Edge.Equals(other.Edge) && LaneIndex == other.LaneIndex;

            public override bool Equals(object obj) => obj is TargetLaneKey other && Equals(other);

            public override int GetHashCode()
            {
                return unchecked((Edge.GetHashCode() * 397) ^ LaneIndex);
            }
        }

        private readonly struct FallbackRoadCandidate
        {
            public readonly int ModLaneIndex;
            public readonly GeneratedConnection Connection;
            public readonly float Score;
            public readonly bool PreserveBikeMethod;
            public readonly bool IsCrossTypeBikeMerge;

            public FallbackRoadCandidate(
                int modLaneIndex,
                GeneratedConnection connection,
                float score,
                bool preserveBikeMethod = false,
                bool isCrossTypeBikeMerge = false)
            {
                ModLaneIndex = modLaneIndex;
                Connection = connection;
                Score = score;
                PreserveBikeMethod = preserveBikeMethod;
                IsCrossTypeBikeMerge = isCrossTypeBikeMerge;
            }
        }

        /// <summary>
        /// Removes unsafe connections and U-turns from a customized intersection,
        /// preserving all user-defined safe forward/turn connections, track movement, and essential transitions
        /// so neither source lanes nor individual target lanes become dead ends.
        /// </summary>
        public static bool CleanCustomizedNodeUnsafe(EntityManager entityManager, Entity node)
        {
            return FilterNodeUnsafeAndUTurns(entityManager, node, isLaneEditable: null, stripInvalidEdges: true);
        }

        internal static bool IsCrossTypeBikeMerge(
            Dictionary<TargetLaneKey, LaneDirectionCaps> laneCapsByKey,
            in GeneratedConnection conn,
            out bool srcSupportsCar,
            out bool srcSupportsBike,
            out bool tgtSupportsCar,
            out bool tgtSupportsBike)
        {
            bool hasSrc = laneCapsByKey.TryGetValue(new TargetLaneKey(conn.sourceEntity, conn.laneIndexMap.x), out var srcCaps);
            bool hasTgt = laneCapsByKey.TryGetValue(new TargetLaneKey(conn.targetEntity, conn.laneIndexMap.y), out var tgtCaps);

            srcSupportsCar = !hasSrc || srcCaps.SupportsCar;
            srcSupportsBike = !hasSrc || srcCaps.SupportsBike;
            tgtSupportsCar = !hasTgt || tgtCaps.SupportsCar;
            tgtSupportsBike = !hasTgt || tgtCaps.SupportsBike;

            if (!hasSrc || !hasTgt)
            {
                return false;
            }

            bool srcBikeOnly = srcCaps.SupportsBike && !srcCaps.SupportsCar;
            bool tgtBikeOnly = tgtCaps.SupportsBike && !tgtCaps.SupportsCar;
            return (srcBikeOnly && tgtSupportsCar) || (srcSupportsCar && tgtBikeOnly);
        }

        internal static void CollectNodeLaneCaps(
            EntityManager entityManager,
            Entity node,
            Dictionary<TargetLaneKey, LaneDirectionCaps> laneCapsByKey)
        {
            CollectNodeLaneDirectionCaps(entityManager, node, Entity.Null, laneCapsByKey, null, null, null, out _, out _);
        }

        private static bool HasOtherUnreachedBikeOnlyTarget(
            Dictionary<TargetLaneKey, LaneDirectionCaps> laneCapsByKey,
            Entity excludedEdge,
            HashSet<TargetLaneKey> reachedBikeCrossEdgeTargets)
        {
            foreach (var kv in laneCapsByKey)
            {
                if (!kv.Key.Edge.Equals(excludedEdge) &&
                    kv.Value.CanBeTarget &&
                    kv.Value.SupportsBike &&
                    !kv.Value.SupportsCar &&
                    !reachedBikeCrossEdgeTargets.Contains(kv.Key))
                {
                    return true;
                }
            }

            return false;
        }

        private static void AnalyzeMethodTrack(
            int connIndex,
            in GeneratedConnection conn,
            bool isUTurn,
            bool isUnsafeForMethod,
            float score,
            TargetLaneKey targetKey,
            bool trackTargetReachability,
            HashSet<TargetLaneKey> reachableTargetsBefore,
            List<FallbackRoadCandidate> targetCandidates,
            ref int safeNonUTurnCount,
            ref int unsafeNonUTurnCount,
            ref int uTurnCount,
            ref int bestUTurnIdx,
            ref float bestUTurnScore,
            Dictionary<TargetLaneKey, (int idx, float score)> bestUnsafeIdxByTarget,
            ref bool addedCandidate)
        {
            addedCandidate = false;
            if (trackTargetReachability && (!isUTurn || !conn.sourceEntity.Equals(conn.targetEntity)))
            {
                reachableTargetsBefore.Add(targetKey);
                targetCandidates.Add(new FallbackRoadCandidate(-1, conn, score)); // caller replaces with full metadata
                addedCandidate = true;
            }

            if (!isUTurn)
            {
                if (!isUnsafeForMethod)
                {
                    safeNonUTurnCount++;
                }
                else
                {
                    unsafeNonUTurnCount++;
                    if (bestUnsafeIdxByTarget != null &&
                        (!bestUnsafeIdxByTarget.TryGetValue(targetKey, out var existing) || score > existing.score))
                    {
                        bestUnsafeIdxByTarget[targetKey] = (connIndex, score);
                    }
                }
            }
            else
            {
                uTurnCount++;
                if (score > bestUTurnScore)
                {
                    bestUTurnScore = score;
                    bestUTurnIdx = connIndex;
                }
            }
        }

        private static void BuildRule1KeepSet(
            Entity node,
            in ModifiedLaneConnections modLane,
            string methodLabel,
            int safeNonUTurnCount,
            int unsafeNonUTurnCount,
            int uTurnCount,
            int bestUTurnIdx,
            Dictionary<TargetLaneKey, (int idx, float score)> bestUnsafeIdxByTarget,
            int singleCrossFallbackIdx,
            Dictionary<int, HashSet<int>> laneKeepIndices,
            int laneIndexInBuffer)
        {
            if (safeNonUTurnCount == 0 && (unsafeNonUTurnCount > 0 || uTurnCount > 0))
            {
                var keepSet = new HashSet<int>();
                if (bestUnsafeIdxByTarget.Count > 0)
                {
                    foreach (var kv in bestUnsafeIdxByTarget)
                    {
                        keepSet.Add(kv.Value.idx);
                    }
                    CoreInitializer.LogDiag($"[DEAD_END_PREVENTED] kind=SourceLane({methodLabel}) node={TrafficSettingsDiagnostics.FormatEntity(node)} edge={TrafficSettingsDiagnostics.FormatEntity(modLane.edgeEntity)} lane={modLane.laneIndex} keptTargets={keepSet.Count}");
                }
                else if (singleCrossFallbackIdx >= 0)
                {
                    keepSet.Add(singleCrossFallbackIdx);
                    CoreInitializer.LogDiag($"[DEAD_END_PREVENTED] kind=SourceLaneFallback({methodLabel}) node={TrafficSettingsDiagnostics.FormatEntity(node)} edge={TrafficSettingsDiagnostics.FormatEntity(modLane.edgeEntity)} lane={modLane.laneIndex} keptTargets=1");
                }
                else if (bestUTurnIdx >= 0)
                {
                    keepSet.Add(bestUTurnIdx);
                    CoreInitializer.LogDiag($"[DEAD_END_PREVENTED] kind=SoleUTurnLane({methodLabel}) node={TrafficSettingsDiagnostics.FormatEntity(node)} edge={TrafficSettingsDiagnostics.FormatEntity(modLane.edgeEntity)} lane={modLane.laneIndex}");
                }

                if (keepSet.Count > 0)
                {
                    laneKeepIndices[laneIndexInBuffer] = keepSet;
                }
            }
        }

        private static bool RestoreMissingTargetLanes(
            EntityManager entityManager,
            Entity node,
            string methodLabel,
            PathMethod methodBit,
            DynamicBuffer<ModifiedLaneConnections> modifiedLanes,
            HashSet<TargetLaneKey> reachableTargetsBefore,
            HashSet<TargetLaneKey> reachableTargetsAfter,
            List<FallbackRoadCandidate> targetCandidates)
        {
            bool changed = false;
            foreach (TargetLaneKey targetKey in reachableTargetsBefore)
            {
                if (reachableTargetsAfter.Contains(targetKey))
                {
                    continue;
                }

                int bestIdx = -1;
                float bestScore = float.NegativeInfinity;
                for (int c = 0; c < targetCandidates.Count; c++)
                {
                    if (methodBit == PathMethod.Bicycle && targetCandidates[c].IsCrossTypeBikeMerge)
                    {
                        continue;
                    }

                    GeneratedConnection cand = targetCandidates[c].Connection;
                    var candKey = new TargetLaneKey(cand.targetEntity, cand.laneIndexMap.y);
                    if (!candKey.Equals(targetKey))
                    {
                        continue;
                    }

                    float score = targetCandidates[c].Score;
                    if (bestIdx < 0 || score > bestScore)
                    {
                        bestScore = score;
                        bestIdx = c;
                    }
                }

                if (bestIdx < 0)
                {
                    continue;
                }

                FallbackRoadCandidate best = targetCandidates[bestIdx];
                Entity connEntity = modifiedLanes[best.ModLaneIndex].modifiedConnections;
                if (connEntity == Entity.Null || !entityManager.Exists(connEntity) || !entityManager.HasBuffer<GeneratedConnection>(connEntity))
                {
                    continue;
                }

                DynamicBuffer<GeneratedConnection> connections = entityManager.GetBuffer<GeneratedConnection>(connEntity);
                GeneratedConnection restored = best.Connection;
                PathMethod restoredMethod = best.PreserveBikeMethod
                    ? (methodBit | (best.Connection.method & PathMethod.Bicycle))
                    : methodBit;
                restored.method = restoredMethod;
                restored.isUnsafe = false;

                bool merged = false;
                for (int k = 0; k < connections.Length; k++)
                {
                    GeneratedConnection existing = connections[k];
                    if (existing.sourceEntity == restored.sourceEntity &&
                        existing.targetEntity == restored.targetEntity &&
                        existing.laneIndexMap.Equals(restored.laneIndexMap))
                    {
                        existing.method |= restoredMethod;
                        existing.isUnsafe = false;
                        connections[k] = existing;
                        merged = true;
                        break;
                    }
                }

                if (!merged)
                {
                    connections.Add(restored);
                }

                reachableTargetsAfter.Add(targetKey);
                changed = true;
                CoreInitializer.LogDiag($"[DEAD_END_PREVENTED] kind=TargetLane({methodLabel}) node={TrafficSettingsDiagnostics.FormatEntity(node)} src={TrafficSettingsDiagnostics.FormatEntity(restored.sourceEntity)} target={TrafficSettingsDiagnostics.FormatEntity(targetKey.Edge)} targetLane={targetKey.LaneIndex} cross={best.IsCrossTypeBikeMerge}");
            }

            return changed;
        }

        /// <summary>
        /// Strips unsafe road and bicycle connections and U-turns across a node's ModifiedLaneConnections buffer
        /// while preventing dead ends on both source lanes (Rule 1) and outgoing target lane groups (Rule 2).
        /// Any preserved fallback connection has isUnsafe cleared so Traffic treats it as a clean safe lane.
        /// </summary>
        public static bool FilterNodeUnsafeAndUTurns(
            EntityManager entityManager,
            Entity node,
            Func<Entity, int, bool> isLaneEditable,
            bool stripInvalidEdges)
        {
            if (!entityManager.Exists(node) || entityManager.HasComponent<Deleted>(node))
            {
                return false;
            }

            if (!entityManager.HasBuffer<ModifiedLaneConnections>(node))
            {
                if (isLaneEditable == null && entityManager.HasComponent<ModifiedConnections>(node))
                {
                    entityManager.RemoveComponent<ModifiedConnections>(node);
                }
                return false;
            }

            var laneCapsByKey = new Dictionary<TargetLaneKey, LaneDirectionCaps>();
            CollectNodeLaneDirectionCaps(entityManager, node, Entity.Null, laneCapsByKey, null, null, null, out _, out _);

            DynamicBuffer<ModifiedLaneConnections> modifiedLanes = entityManager.GetBuffer<ModifiedLaneConnections>(node);
            bool anyChanged = false;

            var reachableRoadBefore = new HashSet<TargetLaneKey>();
            var reachableRoadAfter = new HashSet<TargetLaneKey>();
            var roadCandidates = new List<FallbackRoadCandidate>();
            var laneKeepRoadIndices = new Dictionary<int, HashSet<int>>();

            var reachableBikeBefore = new HashSet<TargetLaneKey>();
            var reachableBikeAfter = new HashSet<TargetLaneKey>();
            var bikeCandidates = new List<FallbackRoadCandidate>();
            var laneKeepBikeIndices = new Dictionary<int, HashSet<int>>();
            var bikeOnlyTargetsWithBikeInput = new HashSet<TargetLaneKey>();
            var bikeOnlyLaneHasBikeToBike = new HashSet<int>();
            var lanesToReleaseToVanilla = new HashSet<int>();

            // Pass 1: Analyze each lane and collect node-wide target-lane reachability + fallback candidates.
            for (int i = 0; i < modifiedLanes.Length; i++)
            {
                ModifiedLaneConnections modLane = modifiedLanes[i];
                Entity connEntity = modLane.modifiedConnections;
                if (connEntity == Entity.Null || !entityManager.Exists(connEntity) || !entityManager.HasBuffer<GeneratedConnection>(connEntity))
                {
                    continue;
                }

                bool editable = isLaneEditable == null || isLaneEditable(modLane.edgeEntity, modLane.laneIndex);
                DynamicBuffer<GeneratedConnection> connections = entityManager.GetBuffer<GeneratedConnection>(connEntity);

                if (!editable)
                {
                    for (int j = 0; j < connections.Length; j++)
                    {
                        GeneratedConnection conn = connections[j];
                        if (!EntityManagerIsValidEdge(entityManager, conn.targetEntity))
                        {
                            continue;
                        }
                        var targetKey = new TargetLaneKey(conn.targetEntity, conn.laneIndexMap.y);
                        if ((conn.method & PathMethod.Road) != 0)
                        {
                            reachableRoadBefore.Add(targetKey);
                            reachableRoadAfter.Add(targetKey);
                        }
                        if ((conn.method & PathMethod.Bicycle) != 0)
                        {
                            reachableBikeBefore.Add(targetKey);
                            reachableBikeAfter.Add(targetKey);
                            if (!IsCrossTypeBikeMerge(laneCapsByKey, in conn, out _, out _, out bool unedTgtCar, out bool unedTgtBike) &&
                                !unedTgtCar && unedTgtBike &&
                                !IsUTurn(entityManager, conn.sourceEntity, conn.targetEntity, node))
                            {
                                bikeOnlyTargetsWithBikeInput.Add(targetKey);
                            }
                        }
                    }
                    continue;
                }

                bool hasSrcCaps = laneCapsByKey.TryGetValue(new TargetLaneKey(modLane.edgeEntity, modLane.laneIndex), out var modSrcCaps);
                bool modSrcIsBikeOnly = hasSrcCaps && modSrcCaps.SupportsBike && !modSrcCaps.SupportsCar;

                bool hasBikeToBikeExit = false;
                if (modSrcIsBikeOnly)
                {
                    for (int j = 0; j < connections.Length; j++)
                    {
                        GeneratedConnection conn = connections[j];
                        if ((conn.method & PathMethod.Bicycle) != 0 &&
                            (!stripInvalidEdges || (EntityManagerIsValidEdge(entityManager, conn.sourceEntity) && EntityManagerIsValidEdge(entityManager, conn.targetEntity))) &&
                            !IsUTurn(entityManager, conn.sourceEntity, conn.targetEntity, node) &&
                            !IsCrossTypeBikeMerge(laneCapsByKey, in conn, out _, out _, out bool tgtCar, out bool tgtBike) &&
                            !tgtCar && tgtBike)
                        {
                            hasBikeToBikeExit = true;
                            bikeOnlyLaneHasBikeToBike.Add(i);
                            break;
                        }
                    }
                }

                int safeRoad = 0, unsafeRoad = 0, uTurnRoad = 0, bestUTurnRoadIdx = -1;
                float bestUTurnRoadScore = float.NegativeInfinity;
                var bestUnsafeRoadByTarget = new Dictionary<TargetLaneKey, (int idx, float score)>();

                int safeBike = 0, unsafeBike = 0, uTurnBike = 0, bestUTurnBikeIdx = -1;
                float bestUTurnBikeScore = float.NegativeInfinity;
                var bestNonCrossUnsafeBikeByTarget = new Dictionary<TargetLaneKey, (int idx, float score)>();
                bool hasAnyTrackOnLane = false;

                for (int j = 0; j < connections.Length; j++)
                {
                    GeneratedConnection conn = connections[j];
                    if ((conn.method & PathMethod.Track) != 0)
                    {
                        hasAnyTrackOnLane = true;
                    }

                    bool invalidEdge = stripInvalidEdges &&
                                       (!EntityManagerIsValidEdge(entityManager, conn.sourceEntity) ||
                                        !EntityManagerIsValidEdge(entityManager, conn.targetEntity));
                    if (invalidEdge)
                    {
                        continue;
                    }

                    bool hasRoad = (conn.method & PathMethod.Road) != 0;
                    bool hasBike = (conn.method & PathMethod.Bicycle) != 0;
                    if (!hasRoad && !hasBike)
                    {
                        continue;
                    }

                    bool isUTurn = IsUTurn(entityManager, conn.sourceEntity, conn.targetEntity, node);
                    float score = ScoreRoadTransition(entityManager, node, in conn);
                    var targetKey = new TargetLaneKey(conn.targetEntity, conn.laneIndexMap.y);
                    bool isCrossTypeBikeMerge = IsCrossTypeBikeMerge(
                        laneCapsByKey,
                        in conn,
                        out _,
                        out bool srcSupportsBike,
                        out bool tgtSupportsCar,
                        out bool tgtSupportsBike);

                    if (hasRoad)
                    {
                        bool addedRoadCand = false;
                        AnalyzeMethodTrack(j, in conn, isUTurn, conn.isUnsafe, score, targetKey, true, reachableRoadBefore, roadCandidates,
                            ref safeRoad, ref unsafeRoad, ref uTurnRoad, ref bestUTurnRoadIdx, ref bestUTurnRoadScore, bestUnsafeRoadByTarget, ref addedRoadCand);
                        if (addedRoadCand)
                        {
                            bool preserveBikeOnCar = hasBike && srcSupportsBike && tgtSupportsBike && !isCrossTypeBikeMerge;
                            roadCandidates[roadCandidates.Count - 1] = new FallbackRoadCandidate(i, conn, score, preserveBikeOnCar, false);
                        }
                    }

                    if (hasBike)
                    {
                        if (!isUTurn && !isCrossTypeBikeMerge && !tgtSupportsCar && tgtSupportsBike)
                        {
                            bikeOnlyTargetsWithBikeInput.Add(targetKey);
                        }

                        // If a BicyclesOnly lane has bike-to-bike exits, forbid cross-type bike merges;
                        // otherwise treat safe shared car+bike exits as valid so only unsafe/U-turn merges are stripped.
                        bool crossMergeBlocked = isCrossTypeBikeMerge && (!modSrcIsBikeOnly || hasBikeToBikeExit);
                        bool trackBikeTarget = !tgtSupportsCar && !isCrossTypeBikeMerge;
                        bool unsafeBikeForKeep = conn.isUnsafe || crossMergeBlocked;
                        bool addedBikeCand = false;
                        AnalyzeMethodTrack(
                            j,
                            in conn,
                            isUTurn,
                            unsafeBikeForKeep,
                            score,
                            targetKey,
                            trackBikeTarget,
                            reachableBikeBefore,
                            bikeCandidates,
                            ref safeBike,
                            ref unsafeBike,
                            ref uTurnBike,
                            ref bestUTurnBikeIdx,
                            ref bestUTurnBikeScore,
                            isCrossTypeBikeMerge ? null : bestNonCrossUnsafeBikeByTarget,
                            ref addedBikeCand);

                        if (addedBikeCand)
                        {
                            bikeCandidates[bikeCandidates.Count - 1] = new FallbackRoadCandidate(i, conn, score, false, isCrossTypeBikeMerge);
                        }
                    }
                }

                BuildRule1KeepSet(node, in modLane, "Road", safeRoad, unsafeRoad, uTurnRoad, bestUTurnRoadIdx, bestUnsafeRoadByTarget, -1, laneKeepRoadIndices, i);
                if (modSrcIsBikeOnly)
                {
                    // Never force a BicyclesOnly lane with zero bike-to-bike exits and zero safe shared exits into car lanes.
                    if (!hasBikeToBikeExit && safeBike == 0)
                    {
                        if (!hasAnyTrackOnLane)
                        {
                            lanesToReleaseToVanilla.Add(i);
                        }
                    }
                    else
                    {
                        BuildRule1KeepSet(node, in modLane, "Bike", safeBike, unsafeBike, uTurnBike, bestUTurnBikeIdx, bestNonCrossUnsafeBikeByTarget, -1, laneKeepBikeIndices, i);
                    }
                }
            }

            // Pass 2: Strip unsafe/U-turn Road permissions and unsafe/U-turn/cross-type Bike permissions while respecting Rule 1.
            for (int i = 0; i < modifiedLanes.Length; i++)
            {
                if (lanesToReleaseToVanilla.Contains(i))
                {
                    continue;
                }

                ModifiedLaneConnections modLane = modifiedLanes[i];
                Entity connEntity = modLane.modifiedConnections;
                if (connEntity == Entity.Null || !entityManager.Exists(connEntity) || !entityManager.HasBuffer<GeneratedConnection>(connEntity))
                {
                    continue;
                }

                if (isLaneEditable != null && !isLaneEditable(modLane.edgeEntity, modLane.laneIndex))
                {
                    continue;
                }

                bool hasSrcCaps = laneCapsByKey.TryGetValue(new TargetLaneKey(modLane.edgeEntity, modLane.laneIndex), out var modSrcCaps);
                bool modSrcIsBikeOnly = hasSrcCaps && modSrcCaps.SupportsBike && !modSrcCaps.SupportsCar;
                bool hasBikeToBikeExit = modSrcIsBikeOnly && bikeOnlyLaneHasBikeToBike.Contains(i);

                laneKeepRoadIndices.TryGetValue(i, out HashSet<int> keepRoadSet);
                laneKeepBikeIndices.TryGetValue(i, out HashSet<int> keepBikeSet);
                DynamicBuffer<GeneratedConnection> connections = entityManager.GetBuffer<GeneratedConnection>(connEntity);

                for (int j = connections.Length - 1; j >= 0; j--)
                {
                    GeneratedConnection conn = connections[j];
                    bool invalidEdge = stripInvalidEdges &&
                                       (!EntityManagerIsValidEdge(entityManager, conn.sourceEntity) ||
                                        !EntityManagerIsValidEdge(entityManager, conn.targetEntity));

                    if (invalidEdge)
                    {
                        connections.RemoveAt(j);
                        anyChanged = true;
                        continue;
                    }

                    bool hasTrack = (conn.method & PathMethod.Track) != 0;
                    bool hasRoad = (conn.method & PathMethod.Road) != 0;
                    bool hasBike = (conn.method & PathMethod.Bicycle) != 0;

                    if (!hasRoad && !hasBike)
                    {
                        continue;
                    }

                    bool isUTurn = IsUTurn(entityManager, conn.sourceEntity, conn.targetEntity, node);
                    var targetKey = new TargetLaneKey(conn.targetEntity, conn.laneIndexMap.y);
                    bool tgtSupportsCar = false;
                    bool tgtSupportsBike = false;
                    bool isCrossTypeBikeMerge = hasBike && IsCrossTypeBikeMerge(
                        laneCapsByKey,
                        in conn,
                        out _,
                        out _,
                        out tgtSupportsCar,
                        out tgtSupportsBike);
                    // Preserve safe Car+Bike->BicyclesOnly feeds only when no bike-to-bike input reaches that target;
                    // for isolated BicyclesOnly sources (no bike-to-bike exit), strip unsafe/U-turn but preserve safe exits.
                    bool preserveIsolatedCarToBike = hasBike && !isUTurn && !conn.isUnsafe && isCrossTypeBikeMerge &&
                                                     !tgtSupportsCar && tgtSupportsBike &&
                                                     !bikeOnlyTargetsWithBikeInput.Contains(targetKey);
                    bool allowIsolatedBikeExit = modSrcIsBikeOnly && !hasBikeToBikeExit && !isUTurn && !conn.isUnsafe;
                    bool keepRule1BikeWithRoadFallback = hasBike && keepRoadSet != null && keepRoadSet.Contains(j) &&
                                                         !isCrossTypeBikeMerge && tgtSupportsBike;

                    bool keepRoad = hasRoad && ((!isUTurn && !conn.isUnsafe) || (keepRoadSet != null && keepRoadSet.Contains(j)));
                    bool keepBike = hasBike && ((!isUTurn && !conn.isUnsafe && !isCrossTypeBikeMerge) ||
                                                preserveIsolatedCarToBike ||
                                                allowIsolatedBikeExit ||
                                                keepRule1BikeWithRoadFallback ||
                                                (keepBikeSet != null && keepBikeSet.Contains(j)));
                    bool keepTrack = hasTrack;

                    PathMethod newMethod = (keepRoad ? PathMethod.Road : default) |
                                           (keepBike ? PathMethod.Bicycle : default) |
                                           (keepTrack ? PathMethod.Track : default);

                    if (newMethod == default)
                    {
                        connections.RemoveAt(j);
                        anyChanged = true;
                        continue;
                    }

                    bool nonSameEdge = !isUTurn || !conn.sourceEntity.Equals(conn.targetEntity);
                    if (keepRoad && nonSameEdge)
                    {
                        reachableRoadAfter.Add(targetKey);
                    }
                    if (keepBike && nonSameEdge)
                    {
                        reachableBikeAfter.Add(targetKey);
                    }

                    const bool newUnsafe = false;
                    if (newMethod != conn.method || conn.isUnsafe != newUnsafe)
                    {
                        conn.method = newMethod;
                        conn.isUnsafe = newUnsafe;
                        connections[j] = conn;
                        anyChanged = true;
                    }
                }
            }

            // Pass 3 (Rule 2): Ensure no previously reachable target Road or BicyclesOnly lane loses all incoming connections.
            if (RestoreMissingTargetLanes(entityManager, node, "Road", PathMethod.Road, modifiedLanes, reachableRoadBefore, reachableRoadAfter, roadCandidates))
            {
                anyChanged = true;
            }
            if (RestoreMissingTargetLanes(entityManager, node, "Bike", PathMethod.Bicycle, modifiedLanes, reachableBikeBefore, reachableBikeAfter, bikeCandidates))
            {
                anyChanged = true;
            }

            // Release BicyclesOnly source lanes that have no bike-to-bike exits and no safe shared exits back to vanilla
            // rather than forcing a bike lane to merge into car lanes.
            if (lanesToReleaseToVanilla.Count > 0)
            {
                for (int i = modifiedLanes.Length - 1; i >= 0; i--)
                {
                    if (!lanesToReleaseToVanilla.Contains(i))
                    {
                        continue;
                    }

                    Entity connEntity = modifiedLanes[i].modifiedConnections;
                    if (EntityManagerExistsValid(entityManager, connEntity))
                    {
                        entityManager.DestroyEntity(connEntity);
                    }
                    modifiedLanes.RemoveAt(i);
                    anyChanged = true;
                }
            }

            if (modifiedLanes.Length == 0)
            {
                entityManager.RemoveComponent<ModifiedLaneConnections>(node);
                if (entityManager.HasComponent<ModifiedConnections>(node))
                {
                    entityManager.RemoveComponent<ModifiedConnections>(node);
                }
                if (entityManager.HasComponent<TrafficSettingsAutoManaged>(node))
                {
                    entityManager.RemoveComponent<TrafficSettingsAutoManaged>(node);
                }
                anyChanged = true;
            }

            if (isLaneEditable == null && anyChanged && !entityManager.HasComponent<Updated>(node))
            {
                entityManager.AddComponent<Updated>(node);
            }

            return anyChanged;
        }

        internal readonly struct LaneDirectionCaps
        {
            public readonly bool CanBeSource;
            public readonly bool CanBeTarget;
            public readonly bool SupportsCar;
            public readonly bool SupportsBike;

            public LaneDirectionCaps(bool canBeSource, bool canBeTarget, bool supportsCar, bool supportsBike)
            {
                CanBeSource = canBeSource;
                CanBeTarget = canBeTarget;
                SupportsCar = supportsCar;
                SupportsBike = supportsBike;
            }
        }

        private static bool EdgeHasDeadEndIconAtNode(EntityManager entityManager, Entity edgeEntity, bool isStart, Entity deadEndIconPrefab)
        {
            if (deadEndIconPrefab == Entity.Null || !entityManager.HasBuffer<Game.Net.SubLane>(edgeEntity))
            {
                return false;
            }

            float nodeDelta = isStart ? 0f : 1f;
            DynamicBuffer<Game.Net.SubLane> edgeSubLanes = entityManager.GetBuffer<Game.Net.SubLane>(edgeEntity);
            for (int s = 0; s < edgeSubLanes.Length; s++)
            {
                Entity subLane = edgeSubLanes[s].m_SubLane;
                if (!entityManager.HasBuffer<Game.Notifications.IconElement>(subLane) ||
                    !entityManager.HasComponent<EdgeLane>(subLane))
                {
                    continue;
                }

                EdgeLane edgeLane = entityManager.GetComponentData<EdgeLane>(subLane);
                DynamicBuffer<Game.Notifications.IconElement> icons = entityManager.GetBuffer<Game.Notifications.IconElement>(subLane);
                for (int k = 0; k < icons.Length; k++)
                {
                    Entity iconEntity = icons[k].m_Icon;
                    if (!entityManager.Exists(iconEntity) ||
                        entityManager.HasComponent<Deleted>(iconEntity) ||
                        !entityManager.HasComponent<PrefabRef>(iconEntity) ||
                        entityManager.GetComponentData<PrefabRef>(iconEntity).m_Prefab != deadEndIconPrefab)
                    {
                        continue;
                    }

                    bool isSecondary = entityManager.HasComponent<Game.Notifications.Icon>(iconEntity) &&
                                       (entityManager.GetComponentData<Game.Notifications.Icon>(iconEntity).m_Flags & Game.Notifications.IconFlags.SecondaryLocation) != 0;
                    float iconDelta = isSecondary ? edgeLane.m_EdgeDelta.y : edgeLane.m_EdgeDelta.x;
                    if (math.abs(iconDelta - nodeDelta) < 0.01f)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static void CollectNodeLaneDirectionCaps(
            EntityManager entityManager,
            Entity node,
            Entity deadEndIconPrefab,
            Dictionary<TargetLaneKey, LaneDirectionCaps> laneCapsByKey,
            List<TargetLaneKey> incomingCarSources,
            List<TargetLaneKey> incomingBikeSources,
            List<(TargetLaneKey Key, bool SupportsCar, bool SupportsBike)> nonTwowayOutgoingTargets,
            out bool hasIncomingLane,
            out bool hasDeadEndIcon)
        {
            hasIncomingLane = false;
            hasDeadEndIcon = false;
            if (!entityManager.HasBuffer<ConnectedEdge>(node))
            {
                return;
            }

            DynamicBuffer<ConnectedEdge> connectedEdges = entityManager.GetBuffer<ConnectedEdge>(node);
            for (int i = 0; i < connectedEdges.Length; i++)
            {
                Entity edgeEntity = connectedEdges[i].m_Edge;
                if (!EntityManagerIsValidEdge(entityManager, edgeEntity) ||
                    entityManager.HasComponent<Game.Tools.Temp>(edgeEntity) ||
                    entityManager.HasComponent<Owner>(edgeEntity) ||
                    !entityManager.HasComponent<Edge>(edgeEntity) ||
                    !entityManager.HasComponent<Composition>(edgeEntity))
                {
                    continue;
                }

                Edge edge = entityManager.GetComponentData<Edge>(edgeEntity);
                if (edge.m_Start != node && edge.m_End != node)
                {
                    continue;
                }

                bool isStart = edge.m_Start == node;
                bool isEnd = edge.m_End == node;

                if (deadEndIconPrefab != Entity.Null &&
                    !hasDeadEndIcon &&
                    EdgeHasDeadEndIconAtNode(entityManager, edgeEntity, isStart, deadEndIconPrefab))
                {
                    hasDeadEndIcon = true;
                }

                Composition comp = entityManager.GetComponentData<Composition>(edgeEntity);
                if (!entityManager.HasBuffer<NetCompositionLane>(comp.m_Edge))
                {
                    continue;
                }

                DynamicBuffer<NetCompositionLane> lanes = entityManager.GetBuffer<NetCompositionLane>(comp.m_Edge);
                for (int l = 0; l < lanes.Length; l++)
                {
                    NetCompositionLane cl = lanes[l];
                    LaneFlags flags = cl.m_Flags;
                    if ((flags & LaneFlags.Master) != 0 || (flags & LaneFlags.Road) == 0)
                    {
                        continue;
                    }

                    bool isTwoway = (flags & LaneFlags.Twoway) != 0;
                    bool isSourceDir = isEnd == ((flags & LaneFlags.Invert) == 0);
                    bool disconnected = isSourceDir
                        ? (flags & LaneFlags.DisconnectedEnd) != 0
                        : (flags & LaneFlags.DisconnectedStart) != 0;
                    if (disconnected)
                    {
                        continue;
                    }

                    bool canBeSource = isTwoway || isSourceDir;
                    bool canBeTarget = isTwoway || !isSourceDir;
                    bool isBicyclesOnly = (flags & LaneFlags.BicyclesOnly) != 0;
                    RoadTypes roadTypes = entityManager.HasComponent<CarLaneData>(cl.m_Lane)
                        ? entityManager.GetComponentData<CarLaneData>(cl.m_Lane).m_RoadTypes
                        : RoadTypes.None;
                    bool supportsCar = !isBicyclesOnly && (roadTypes & RoadTypes.Car) != 0;
                    bool supportsBike = (roadTypes & RoadTypes.Bicycle) != 0;

                    var laneKey = new TargetLaneKey(edgeEntity, cl.m_Index);
                    if (canBeSource && (supportsCar || supportsBike))
                    {
                        hasIncomingLane = true;
                        if (supportsCar) incomingCarSources?.Add(laneKey);
                        if (supportsBike && !supportsCar) incomingBikeSources?.Add(laneKey);
                    }

                    if (canBeTarget && !isTwoway && (supportsCar || supportsBike))
                    {
                        nonTwowayOutgoingTargets?.Add((laneKey, supportsCar, supportsBike));
                    }

                    laneCapsByKey[laneKey] = new LaneDirectionCaps(canBeSource, canBeTarget, supportsCar, supportsBike);
                }
            }
        }

        /// <summary>
        /// Repairs stale pre-patch ModifiedLaneConnections entries (pointing to incoming-only or
        /// method-incompatible target lanes) and releases dead-ended customized/auto-managed nodes
        /// so TrafficLaneSystem can regenerate valid live connections before Pass 3 cleans them.
        /// </summary>
        public static bool RepairStaleOverridesAndDeadEnds(
            EntityManager entityManager,
            Entity node,
            Entity deadEndIconPrefab,
            bool cleanCustom,
            bool allowCustomDeadEndRepair = false)
        {
            if (!entityManager.Exists(node) ||
                entityManager.HasComponent<Deleted>(node) ||
                !entityManager.HasBuffer<ModifiedLaneConnections>(node) ||
                !entityManager.HasBuffer<ConnectedEdge>(node))
            {
                return false;
            }

            bool isAuto = entityManager.HasComponent<TrafficSettingsAutoManaged>(node);
            if (!isAuto && !cleanCustom && !allowCustomDeadEndRepair)
            {
                return false;
            }

            var laneCapsByKey = new Dictionary<TargetLaneKey, LaneDirectionCaps>();
            var incomingCarSources = new List<TargetLaneKey>();
            var incomingBikeSources = new List<TargetLaneKey>();
            var nonTwowayOutgoingTargets = new List<(TargetLaneKey Key, bool SupportsCar, bool SupportsBike)>();
            CollectNodeLaneDirectionCaps(
                entityManager,
                node,
                deadEndIconPrefab,
                laneCapsByKey,
                incomingCarSources,
                incomingBikeSources,
                nonTwowayOutgoingTargets,
                out bool hasIncomingLane,
                out bool hasDeadEndIcon);

            DynamicBuffer<ModifiedLaneConnections> modLanes = entityManager.GetBuffer<ModifiedLaneConnections>(node);
            using NativeList<Entity> toDestroy = new NativeList<Entity>(Allocator.Temp);
            var modLaneKeys = new HashSet<TargetLaneKey>();
            var reachedCarCrossEdgeTargets = new HashSet<TargetLaneKey>();
            var reachedBikeCrossEdgeTargets = new HashSet<TargetLaneKey>();
            var bikeOnlyCrossCarSources = new HashSet<TargetLaneKey>();
            var bikeOnlyCrossBikeOnlySources = new HashSet<TargetLaneKey>();
            bool removedStaleLane = false;

            for (int m = modLanes.Length - 1; m >= 0; m--)
            {
                ModifiedLaneConnections modLane = modLanes[m];
                Entity connEntity = modLane.modifiedConnections;
                bool isStaleLane = false;

                if (!EntityManagerIsValidEdge(entityManager, modLane.edgeEntity) ||
                    connEntity == Entity.Null ||
                    !entityManager.Exists(connEntity) ||
                    entityManager.HasComponent<Deleted>(connEntity) ||
                    !entityManager.HasBuffer<GeneratedConnection>(connEntity))
                {
                    isStaleLane = true;
                }
                else
                {
                    DynamicBuffer<GeneratedConnection> conns = entityManager.GetBuffer<GeneratedConnection>(connEntity);
                    bool hasAnyTrack = false;
                    for (int c = 0; c < conns.Length; c++)
                    {
                        GeneratedConnection gc = conns[c];
                        if (!EntityManagerIsValidEdge(entityManager, gc.sourceEntity) ||
                            !EntityManagerIsValidEdge(entityManager, gc.targetEntity) ||
                            !gc.sourceEntity.Equals(modLane.edgeEntity))
                        {
                            isStaleLane = true;
                            break;
                        }

                        if ((gc.method & PathMethod.Track) != 0)
                        {
                            hasAnyTrack = true;
                        }
                        if ((gc.method & (PathMethod.Road | PathMethod.Bicycle)) == 0)
                        {
                            continue;
                        }

                        if (!laneCapsByKey.TryGetValue(new TargetLaneKey(gc.targetEntity, gc.laneIndexMap.y), out var tgtCaps) ||
                            !tgtCaps.CanBeTarget)
                        {
                            isStaleLane = true;
                            break;
                        }

                        if ((gc.method & PathMethod.Road) != 0 && !tgtCaps.SupportsCar)
                        {
                            isStaleLane = true;
                            break;
                        }

                        if ((gc.method & PathMethod.Bicycle) != 0 && !tgtCaps.SupportsBike)
                        {
                            isStaleLane = true;
                            break;
                        }
                    }

                    if (!isStaleLane && !hasAnyTrack)
                    {
                        if (!laneCapsByKey.TryGetValue(new TargetLaneKey(modLane.edgeEntity, modLane.laneIndex), out var srcCaps) ||
                            !srcCaps.CanBeSource)
                        {
                            isStaleLane = true;
                        }
                    }

                    if (!isStaleLane)
                    {
                        var srcKey = new TargetLaneKey(modLane.edgeEntity, modLane.laneIndex);
                        modLaneKeys.Add(srcKey);
                        bool srcIsBikeOnly = laneCapsByKey.TryGetValue(srcKey, out var modSrcCaps) &&
                                             modSrcCaps.CanBeSource &&
                                             modSrcCaps.SupportsBike &&
                                             !modSrcCaps.SupportsCar;

                        for (int c = 0; c < conns.Length; c++)
                        {
                            GeneratedConnection gc = conns[c];
                            if (gc.sourceEntity.Equals(gc.targetEntity))
                            {
                                continue;
                            }

                            var targetKey = new TargetLaneKey(gc.targetEntity, gc.laneIndexMap.y);
                            if ((gc.method & PathMethod.Road) != 0)
                            {
                                reachedCarCrossEdgeTargets.Add(targetKey);
                            }
                            if ((gc.method & PathMethod.Bicycle) != 0)
                            {
                                reachedBikeCrossEdgeTargets.Add(targetKey);
                                if (srcIsBikeOnly && laneCapsByKey.TryGetValue(targetKey, out var tgtCaps))
                                {
                                    if (tgtCaps.SupportsCar)
                                    {
                                        bikeOnlyCrossCarSources.Add(srcKey);
                                    }
                                    else if (tgtCaps.SupportsBike)
                                    {
                                        bikeOnlyCrossBikeOnlySources.Add(srcKey);
                                    }
                                }
                            }
                        }
                    }
                }

                if (isStaleLane)
                {
                    if (connEntity != Entity.Null && entityManager.Exists(connEntity))
                    {
                        toDestroy.Add(connEntity);
                    }
                    modLanes.RemoveAt(m);
                    removedStaleLane = true;
                }
            }

            for (int i = 0; i < toDestroy.Length; i++)
            {
                if (EntityManagerExistsValid(entityManager, toDestroy[i]))
                {
                    entityManager.DestroyEntity(toDestroy[i]);
                }
            }

            if (modLanes.Length == 0)
            {
                if (entityManager.HasBuffer<ModifiedLaneConnections>(node))
                {
                    entityManager.RemoveComponent<ModifiedLaneConnections>(node);
                }
                if (entityManager.HasComponent<ModifiedConnections>(node))
                {
                    entityManager.RemoveComponent<ModifiedConnections>(node);
                }
                if (entityManager.HasComponent<TrafficSettingsAutoManaged>(node))
                {
                    entityManager.RemoveComponent<TrafficSettingsAutoManaged>(node);
                }
                if (!entityManager.HasComponent<Updated>(node))
                {
                    entityManager.AddComponent<Updated>(node);
                }
                return true;
            }

            bool hasSeveredOutgoingLane = false;
            for (int i = 0; i < nonTwowayOutgoingTargets.Count; i++)
            {
                var outTarget = nonTwowayOutgoingTargets[i];
                if ((outTarget.SupportsCar &&
                     !reachedCarCrossEdgeTargets.Contains(outTarget.Key) &&
                     AreAllOtherSourcesCustomized(outTarget.Key.Edge, incomingCarSources, modLaneKeys)) ||
                    (!outTarget.SupportsCar &&
                     outTarget.SupportsBike &&
                     !reachedBikeCrossEdgeTargets.Contains(outTarget.Key) &&
                     AreAllOtherSourcesCustomized(outTarget.Key.Edge, incomingBikeSources, modLaneKeys)))
                {
                    hasSeveredOutgoingLane = true;
                    break;
                }
            }

            if (!hasSeveredOutgoingLane)
            {
                foreach (TargetLaneKey bikeSrcKey in bikeOnlyCrossCarSources)
                {
                    if (!bikeOnlyCrossBikeOnlySources.Contains(bikeSrcKey) &&
                        HasOtherUnreachedBikeOnlyTarget(laneCapsByKey, bikeSrcKey.Edge, reachedBikeCrossEdgeTargets))
                    {
                        hasSeveredOutgoingLane = true;
                        break;
                    }
                }
            }

            if ((hasDeadEndIcon && hasIncomingLane) || hasSeveredOutgoingLane || HasBrokenAutoManagedDeadEnd(entityManager, node, deadEndIconPrefab))
            {
                ReleaseNodeToVanilla(entityManager, node);
                if (entityManager.HasComponent<TrafficSettingsAutoManaged>(node))
                {
                    entityManager.RemoveComponent<TrafficSettingsAutoManaged>(node);
                }
                return true;
            }

            if (removedStaleLane && !entityManager.HasComponent<Updated>(node))
            {
                entityManager.AddComponent<Updated>(node);
            }

            return removedStaleLane;
        }

        private static bool AreAllOtherSourcesCustomized(
            Entity excludedEdge,
            List<TargetLaneKey> incomingSources,
            HashSet<TargetLaneKey> modLaneKeys)
        {
            bool hasOther = false;
            for (int i = 0; i < incomingSources.Count; i++)
            {
                TargetLaneKey src = incomingSources[i];
                if (src.Edge.Equals(excludedEdge))
                {
                    continue;
                }

                hasOther = true;
                if (!modLaneKeys.Contains(src))
                {
                    return false;
                }
            }

            return hasOther;
        }

        private static bool EntityManagerExistsValid(EntityManager entityManager, Entity entity) =>
            entity != Entity.Null && entityManager.Exists(entity) && !entityManager.HasComponent<Deleted>(entity);

        /// <summary>
        /// Checks whether a TrafficSettingsAutoManaged intersection has an empty vehicle-lane override,
        /// a severed outgoing road/bike lane group, or an active dead-end notification on a connected edge touching this node.
        /// </summary>
        public static bool HasBrokenAutoManagedDeadEnd(EntityManager entityManager, Entity node, Entity deadEndIconPrefab = default)
        {
            if (!entityManager.Exists(node) ||
                entityManager.HasComponent<Deleted>(node) ||
                !entityManager.HasComponent<TrafficSettingsAutoManaged>(node) ||
                !entityManager.HasBuffer<ModifiedLaneConnections>(node) ||
                !entityManager.HasBuffer<ConnectedEdge>(node))
            {
                return false;
            }

            DynamicBuffer<ConnectedEdge> connectedEdges = entityManager.GetBuffer<ConnectedEdge>(node);
            var incomingCarLanes = new List<TargetLaneKey>();
            var outgoingGroups = new HashSet<TargetGroupKey>();

            for (int i = 0; i < connectedEdges.Length; i++)
            {
                Entity edgeEntity = connectedEdges[i].m_Edge;
                if (!EntityManagerIsValidEdge(entityManager, edgeEntity) ||
                    entityManager.HasComponent<Game.Tools.Temp>(edgeEntity) ||
                    entityManager.HasComponent<Owner>(edgeEntity) ||
                    !entityManager.HasComponent<Edge>(edgeEntity) ||
                    !entityManager.HasComponent<Composition>(edgeEntity))
                {
                    continue;
                }

                Edge edge = entityManager.GetComponentData<Edge>(edgeEntity);
                bool isStart = edge.m_Start == node;
                bool isEnd = edge.m_End == node;

                if (EdgeHasDeadEndIconAtNode(entityManager, edgeEntity, isStart, deadEndIconPrefab))
                {
                    return true;
                }

                Composition comp = entityManager.GetComponentData<Composition>(edgeEntity);
                if (!entityManager.HasBuffer<NetCompositionLane>(comp.m_Edge))
                {
                    continue;
                }

                DynamicBuffer<NetCompositionLane> lanes = entityManager.GetBuffer<NetCompositionLane>(comp.m_Edge);
                for (int l = 0; l < lanes.Length; l++)
                {
                    NetCompositionLane cl = lanes[l];
                    LaneFlags flags = cl.m_Flags;
                    if ((flags & (LaneFlags.Road | LaneFlags.BicyclesOnly)) != LaneFlags.Road)
                    {
                        continue;
                    }

                    bool isTwoway = (flags & LaneFlags.Twoway) != 0;
                    bool isSourceDir = isEnd == ((flags & LaneFlags.Invert) == 0);
                    bool disconnected = isSourceDir
                        ? (flags & LaneFlags.DisconnectedEnd) != 0
                        : (flags & LaneFlags.DisconnectedStart) != 0;
                    if (disconnected)
                    {
                        continue;
                    }

                    bool entersNode = isTwoway || isSourceDir;
                    bool leavesNode = isTwoway || !isSourceDir;
                    bool isSlave = (flags & (LaneFlags.Slave | LaneFlags.Master)) == LaneFlags.Slave;

                    if (!isSlave && leavesNode)
                    {
                        outgoingGroups.Add(new TargetGroupKey(edgeEntity, cl.m_Carriageway, cl.m_Group));
                    }

                    if ((flags & LaneFlags.Master) == 0 && entersNode)
                    {
                        RoadTypes roadTypes = entityManager.HasComponent<CarLaneData>(cl.m_Lane)
                            ? entityManager.GetComponentData<CarLaneData>(cl.m_Lane).m_RoadTypes
                            : RoadTypes.Car;
                        if ((roadTypes & RoadTypes.Car) != 0)
                        {
                            incomingCarLanes.Add(new TargetLaneKey(edgeEntity, cl.m_Index));
                        }
                    }
                }
            }

            DynamicBuffer<ModifiedLaneConnections> modLanes = entityManager.GetBuffer<ModifiedLaneConnections>(node);
            var modLaneKeys = new HashSet<TargetLaneKey>();
            var reachedTargetGroups = new HashSet<TargetGroupKey>();

            for (int i = 0; i < modLanes.Length; i++)
            {
                ModifiedLaneConnections modLane = modLanes[i];
                modLaneKeys.Add(new TargetLaneKey(modLane.edgeEntity, modLane.laneIndex));
                Entity connEntity = modLane.modifiedConnections;
                if (connEntity == Entity.Null || !entityManager.Exists(connEntity) || !entityManager.HasBuffer<GeneratedConnection>(connEntity))
                {
                    continue;
                }

                DynamicBuffer<GeneratedConnection> conns = entityManager.GetBuffer<GeneratedConnection>(connEntity);
                int vehicleCount = 0;
                bool hasTrackConn = false;
                for (int j = 0; j < conns.Length; j++)
                {
                    if ((conns[j].method & PathMethod.Track) != 0)
                    {
                        hasTrackConn = true;
                    }
                    if ((conns[j].method & (PathMethod.Road | PathMethod.Bicycle)) != 0 && EntityManagerIsValidEdge(entityManager, conns[j].targetEntity))
                    {
                        vehicleCount++;
                        reachedTargetGroups.Add(new TargetGroupKey(conns[j].targetEntity, conns[j].carriagewayAndGroupIndexMap.z, conns[j].carriagewayAndGroupIndexMap.w));
                    }
                }

                // A managed non-track lane with zero vehicle connections is a dead end if another outgoing edge exists
                if (!hasTrackConn && vehicleCount == 0 && outgoingGroups.Count > 0)
                {
                    foreach (TargetGroupKey outGroup in outgoingGroups)
                    {
                        if (outGroup.Edge != modLane.edgeEntity)
                        {
                            return true;
                        }
                    }
                }
            }

            if (incomingCarLanes.Count > 0)
            {
                foreach (TargetGroupKey outGroup in outgoingGroups)
                {
                    if (reachedTargetGroups.Contains(outGroup))
                    {
                        continue;
                    }

                    if (AreAllOtherSourcesCustomized(outGroup.Edge, incomingCarLanes, modLaneKeys))
                    {
                        return true;
                    }
                }
            }

            return false;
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

        private static bool IsTrackOnlyEdge(EntityManager entityManager, Entity edgeEntity)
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
                if ((lanes[laneIndex].m_Flags & LaneFlags.Track) != 0)
                {
                    return true;
                }
            }

            return false;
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
