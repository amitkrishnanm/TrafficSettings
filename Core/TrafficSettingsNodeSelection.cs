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

        private readonly struct TargetLaneKey : IEquatable<TargetLaneKey>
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

            public FallbackRoadCandidate(int modLaneIndex, GeneratedConnection connection, float score)
            {
                ModLaneIndex = modLaneIndex;
                Connection = connection;
                Score = score;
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

        private static void AnalyzeMethodTrack(
            int connIndex,
            in GeneratedConnection conn,
            bool isUTurn,
            float score,
            TargetLaneKey targetKey,
            HashSet<TargetLaneKey> reachableTargetsBefore,
            List<FallbackRoadCandidate> targetCandidates,
            ref int safeNonUTurnCount,
            ref int unsafeNonUTurnCount,
            ref int uTurnCount,
            ref int bestUTurnIdx,
            ref float bestUTurnScore,
            Dictionary<TargetLaneKey, (int idx, float score)> bestUnsafeIdxByTarget)
        {
            if (!isUTurn || !conn.sourceEntity.Equals(conn.targetEntity))
            {
                reachableTargetsBefore.Add(targetKey);
                targetCandidates.Add(new FallbackRoadCandidate(-1, conn, score)); // caller replaces index
            }

            if (!isUTurn)
            {
                if (!conn.isUnsafe)
                {
                    safeNonUTurnCount++;
                }
                else
                {
                    unsafeNonUTurnCount++;
                    if (!bestUnsafeIdxByTarget.TryGetValue(targetKey, out var existing) || score > existing.score)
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
            Dictionary<int, HashSet<int>> laneKeepIndices,
            int laneIndexInBuffer)
        {
            if (safeNonUTurnCount == 0 && (unsafeNonUTurnCount > 0 || uTurnCount > 0))
            {
                var keepSet = new HashSet<int>();
                if (unsafeNonUTurnCount > 0)
                {
                    foreach (var kv in bestUnsafeIdxByTarget)
                    {
                        keepSet.Add(kv.Value.idx);
                    }
                    CoreInitializer.LogDiag($"[DEAD_END_PREVENTED] kind=SourceLane({methodLabel}) node={TrafficSettingsDiagnostics.FormatEntity(node)} edge={TrafficSettingsDiagnostics.FormatEntity(modLane.edgeEntity)} lane={modLane.laneIndex} keptTargets={keepSet.Count}");
                }
                else if (bestUTurnIdx >= 0)
                {
                    keepSet.Add(bestUTurnIdx);
                    CoreInitializer.LogDiag($"[DEAD_END_PREVENTED] kind=SoleUTurnLane({methodLabel}) node={TrafficSettingsDiagnostics.FormatEntity(node)} edge={TrafficSettingsDiagnostics.FormatEntity(modLane.edgeEntity)} lane={modLane.laneIndex}");
                }
                laneKeepIndices[laneIndexInBuffer] = keepSet;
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
                    GeneratedConnection cand = targetCandidates[c].Connection;
                    var candKey = new TargetLaneKey(cand.targetEntity, cand.laneIndexMap.y);
                    if (candKey.Equals(targetKey) && targetCandidates[c].Score > bestScore)
                    {
                        bestScore = targetCandidates[c].Score;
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
                restored.method = methodBit;
                restored.isUnsafe = false;

                bool merged = false;
                for (int k = 0; k < connections.Length; k++)
                {
                    GeneratedConnection existing = connections[k];
                    if (existing.sourceEntity == restored.sourceEntity &&
                        existing.targetEntity == restored.targetEntity &&
                        existing.laneIndexMap.Equals(restored.laneIndexMap))
                    {
                        existing.method |= methodBit;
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
                CoreInitializer.LogDiag($"[DEAD_END_PREVENTED] kind=TargetLane({methodLabel}) node={TrafficSettingsDiagnostics.FormatEntity(node)} src={TrafficSettingsDiagnostics.FormatEntity(restored.sourceEntity)} target={TrafficSettingsDiagnostics.FormatEntity(targetKey.Edge)} targetLane={targetKey.LaneIndex}");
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
                        }
                    }
                    continue;
                }

                int safeRoad = 0, unsafeRoad = 0, uTurnRoad = 0, bestUTurnRoadIdx = -1;
                float bestUTurnRoadScore = float.NegativeInfinity;
                var bestUnsafeRoadByTarget = new Dictionary<TargetLaneKey, (int idx, float score)>();

                int safeBike = 0, unsafeBike = 0, uTurnBike = 0, bestUTurnBikeIdx = -1;
                float bestUTurnBikeScore = float.NegativeInfinity;
                var bestUnsafeBikeByTarget = new Dictionary<TargetLaneKey, (int idx, float score)>();

                for (int j = 0; j < connections.Length; j++)
                {
                    GeneratedConnection conn = connections[j];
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

                    if (hasRoad)
                    {
                        int beforeCount = roadCandidates.Count;
                        AnalyzeMethodTrack(j, in conn, isUTurn, score, targetKey, reachableRoadBefore, roadCandidates,
                            ref safeRoad, ref unsafeRoad, ref uTurnRoad, ref bestUTurnRoadIdx, ref bestUTurnRoadScore, bestUnsafeRoadByTarget);
                        if (roadCandidates.Count > beforeCount)
                        {
                            roadCandidates[roadCandidates.Count - 1] = new FallbackRoadCandidate(i, conn, score);
                        }
                    }

                    if (hasBike)
                    {
                        int beforeCount = bikeCandidates.Count;
                        AnalyzeMethodTrack(j, in conn, isUTurn, score, targetKey, reachableBikeBefore, bikeCandidates,
                            ref safeBike, ref unsafeBike, ref uTurnBike, ref bestUTurnBikeIdx, ref bestUTurnBikeScore, bestUnsafeBikeByTarget);
                        if (bikeCandidates.Count > beforeCount)
                        {
                            bikeCandidates[bikeCandidates.Count - 1] = new FallbackRoadCandidate(i, conn, score);
                        }
                    }
                }

                BuildRule1KeepSet(node, in modLane, "Road", safeRoad, unsafeRoad, uTurnRoad, bestUTurnRoadIdx, bestUnsafeRoadByTarget, laneKeepRoadIndices, i);
                BuildRule1KeepSet(node, in modLane, "Bike", safeBike, unsafeBike, uTurnBike, bestUTurnBikeIdx, bestUnsafeBikeByTarget, laneKeepBikeIndices, i);
            }

            // Pass 2: Strip unsafe/U-turn Road and Bicycle permissions while respecting Rule 1 protections.
            for (int i = 0; i < modifiedLanes.Length; i++)
            {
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
                    bool keepRoad = hasRoad && ((!isUTurn && !conn.isUnsafe) || (keepRoadSet != null && keepRoadSet.Contains(j)));
                    bool keepBike = hasBike && ((!isUTurn && !conn.isUnsafe) || (keepBikeSet != null && keepBikeSet.Contains(j)));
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

                    var targetKey = new TargetLaneKey(conn.targetEntity, conn.laneIndexMap.y);
                    bool nonSameEdge = !isUTurn || !conn.sourceEntity.Equals(conn.targetEntity);
                    if (keepRoad && nonSameEdge)
                    {
                        reachableRoadAfter.Add(targetKey);
                    }
                    if (keepBike && nonSameEdge)
                    {
                        reachableBikeAfter.Add(targetKey);
                    }

                    bool newUnsafe = false;
                    if (newMethod != conn.method || conn.isUnsafe != newUnsafe)
                    {
                        conn.method = newMethod;
                        conn.isUnsafe = newUnsafe;
                        connections[j] = conn;
                        anyChanged = true;
                    }
                }
            }

            // Pass 3 (Rule 2): Ensure no previously reachable target Road or Bike lane loses all incoming connections.
            if (RestoreMissingTargetLanes(entityManager, node, "Road", PathMethod.Road, modifiedLanes, reachableRoadBefore, reachableRoadAfter, roadCandidates))
            {
                anyChanged = true;
            }
            if (RestoreMissingTargetLanes(entityManager, node, "Bike", PathMethod.Bicycle, modifiedLanes, reachableBikeBefore, reachableBikeAfter, bikeCandidates))
            {
                anyChanged = true;
            }

            if (isLaneEditable == null && anyChanged && !entityManager.HasComponent<Updated>(node))
            {
                entityManager.AddComponent<Updated>(node);
            }

            return anyChanged;
        }

        private readonly struct LaneDirectionCaps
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

        /// <summary>
        /// Repairs stale pre-patch ModifiedLaneConnections entries (pointing to incoming-only or
        /// method-incompatible target lanes) and releases dead-ended customized/auto-managed nodes
        /// so TrafficLaneSystem can regenerate valid live connections before Pass 3 cleans them.
        /// </summary>
        public static bool RepairStaleOverridesAndDeadEnds(
            EntityManager entityManager,
            Entity node,
            Entity deadEndIconPrefab,
            bool cleanCustom)
        {
            if (!entityManager.Exists(node) ||
                entityManager.HasComponent<Deleted>(node) ||
                !entityManager.HasBuffer<ModifiedLaneConnections>(node) ||
                !entityManager.HasBuffer<ConnectedEdge>(node))
            {
                return false;
            }

            bool isAuto = entityManager.HasComponent<TrafficSettingsAutoManaged>(node);
            if (!isAuto && !cleanCustom)
            {
                return false;
            }

            DynamicBuffer<ConnectedEdge> connectedEdges = entityManager.GetBuffer<ConnectedEdge>(node);
            var laneCapsByKey = new Dictionary<TargetLaneKey, LaneDirectionCaps>();
            var incomingCarSources = new List<TargetLaneKey>();
            var incomingBikeSources = new List<TargetLaneKey>();
            var nonTwowayOutgoingTargets = new List<(TargetLaneKey Key, bool SupportsCar, bool SupportsBike)>();
            bool hasIncomingLane = false;
            bool hasDeadEndIcon = false;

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

                if (!hasDeadEndIcon && EdgeHasDeadEndIconAtNode(entityManager, edgeEntity, isStart, deadEndIconPrefab))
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
                        if (supportsCar)
                        {
                            incomingCarSources.Add(laneKey);
                        }
                        if (supportsBike)
                        {
                            incomingBikeSources.Add(laneKey);
                        }
                    }

                    if (canBeTarget && !isTwoway && (supportsCar || supportsBike))
                    {
                        nonTwowayOutgoingTargets.Add((laneKey, supportsCar, supportsBike));
                    }

                    laneCapsByKey[laneKey] =
                        new LaneDirectionCaps(canBeSource, canBeTarget, supportsCar, supportsBike);
                }
            }

            DynamicBuffer<ModifiedLaneConnections> modLanes = entityManager.GetBuffer<ModifiedLaneConnections>(node);
            using NativeList<Entity> toDestroy = new NativeList<Entity>(Allocator.Temp);
            var modLaneKeys = new HashSet<TargetLaneKey>();
            var reachedCarCrossEdgeTargets = new HashSet<TargetLaneKey>();
            var reachedBikeCrossEdgeTargets = new HashSet<TargetLaneKey>();
            bool removedStaleLane = false;

            for (int m = modLanes.Length - 1; m >= 0; m--)
            {
                ModifiedLaneConnections modLane = modLanes[m];
                Entity connEntity = modLane.modifiedConnections;
                bool isStaleLane = false;

                if (connEntity != Entity.Null && entityManager.Exists(connEntity) && entityManager.HasBuffer<GeneratedConnection>(connEntity))
                {
                    DynamicBuffer<GeneratedConnection> conns = entityManager.GetBuffer<GeneratedConnection>(connEntity);
                    bool hasAnyVehicle = false;
                    bool hasAnyTrack = false;
                    for (int c = 0; c < conns.Length; c++)
                    {
                        GeneratedConnection gc = conns[c];
                        if ((gc.method & PathMethod.Track) != 0)
                        {
                            hasAnyTrack = true;
                        }
                        if ((gc.method & (PathMethod.Road | PathMethod.Bicycle)) == 0)
                        {
                            continue;
                        }

                        hasAnyVehicle = true;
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

                    if (!isStaleLane && hasAnyVehicle && !hasAnyTrack)
                    {
                        if (!laneCapsByKey.TryGetValue(new TargetLaneKey(modLane.edgeEntity, modLane.laneIndex), out var srcCaps) ||
                            !srcCaps.CanBeSource)
                        {
                            isStaleLane = true;
                        }
                    }

                    if (!isStaleLane)
                    {
                        modLaneKeys.Add(new TargetLaneKey(modLane.edgeEntity, modLane.laneIndex));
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
            var edgesWithIncomingLane = new HashSet<Entity>();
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

                bool isStart = entityManager.GetComponentData<Edge>(edgeEntity).m_Start == node;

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
                    LaneFlags flags = lanes[l].m_Flags;
                    if ((flags & (LaneFlags.Slave | LaneFlags.Master)) == LaneFlags.Slave)
                    {
                        continue;
                    }

                    if ((flags & LaneFlags.Road) == 0)
                    {
                        continue;
                    }

                    bool isTwoway = (flags & LaneFlags.Twoway) != 0;
                    bool isInvert = (flags & LaneFlags.Invert) != 0;
                    bool leavesNode = isTwoway || (isInvert ? !isStart : isStart);
                    bool entersNode = isTwoway || (isInvert ? isStart : !isStart);

                    if (leavesNode) outgoingGroups.Add(new TargetGroupKey(edgeEntity, lanes[l].m_Carriageway, lanes[l].m_Group));
                    if (entersNode) edgesWithIncomingLane.Add(edgeEntity);
                }
            }

            DynamicBuffer<ModifiedLaneConnections> modLanes = entityManager.GetBuffer<ModifiedLaneConnections>(node);
            var reachedTargetGroups = new HashSet<TargetGroupKey>();

            for (int i = 0; i < modLanes.Length; i++)
            {
                ModifiedLaneConnections modLane = modLanes[i];
                Entity connEntity = modLane.modifiedConnections;
                if (connEntity == Entity.Null || !entityManager.Exists(connEntity) || !entityManager.HasBuffer<GeneratedConnection>(connEntity))
                {
                    continue;
                }

                DynamicBuffer<GeneratedConnection> conns = entityManager.GetBuffer<GeneratedConnection>(connEntity);
                int vehicleCount = 0;
                for (int j = 0; j < conns.Length; j++)
                {
                    if ((conns[j].method & (PathMethod.Road | PathMethod.Bicycle)) != 0 && EntityManagerIsValidEdge(entityManager, conns[j].targetEntity))
                    {
                        vehicleCount++;
                        reachedTargetGroups.Add(new TargetGroupKey(conns[j].targetEntity, conns[j].carriagewayAndGroupIndexMap.z, conns[j].carriagewayAndGroupIndexMap.w));
                    }
                }

                // A managed lane with zero vehicle connections is a dead end if another outgoing edge exists
                if (vehicleCount == 0 && outgoingGroups.Count > 0)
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

            if (edgesWithIncomingLane.Count > 0)
            {
                foreach (TargetGroupKey outGroup in outgoingGroups)
                {
                    if (reachedTargetGroups.Contains(outGroup))
                    {
                        continue;
                    }

                    foreach (Entity inEdge in edgesWithIncomingLane)
                    {
                        if (inEdge != outGroup.Edge)
                        {
                            return true;
                        }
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
