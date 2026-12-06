using Game;
using Game.Common;
using Game.Net;
using Game.SceneFlow;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;

namespace TrafficSettings.Core
{
    public struct TrafficSettingsNeedsRefresh : IComponentData
    {
        public byte FramesRemaining;
    }

    public partial class TrafficSettingsRefreshSystem : GameSystemBase
    {
        private EntityQuery m_RefreshQuery;

        protected override void OnCreate()
        {
            base.OnCreate();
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

            RequireForUpdate(m_RefreshQuery);
        }

        protected override void OnUpdate()
        {
            if (GameManager.instance == null || GameManager.instance.isGameLoading || !GameManager.instance.gameMode.IsGame())
            {
                return;
            }

            using NativeArray<Entity> nodes = m_RefreshQuery.ToEntityArray(Allocator.Temp);
            using NativeList<Entity> edgesToDirty = new NativeList<Entity>(Allocator.Temp);
            using NativeList<Entity> nodesToDirty = new NativeList<Entity>(Allocator.Temp);
            using NativeList<Entity> completedNodes = new NativeList<Entity>(Allocator.Temp);

            // Pass 1: Read ConnectedEdge buffers without performing structural changes
            for (int i = 0; i < nodes.Length; i++)
            {
                Entity node = nodes[i];
                if (!EntityManager.Exists(node) || EntityManager.HasComponent<Deleted>(node))
                {
                    continue;
                }

                TrafficSettingsNeedsRefresh refresh = EntityManager.GetComponentData<TrafficSettingsNeedsRefresh>(node);
                if (refresh.FramesRemaining > 1)
                {
                    edgesToDirty.Add(node);
                    CollectExtendedNetwork(node, edgesToDirty, nodesToDirty);

                    refresh.FramesRemaining--;
                    EntityManager.SetComponentData(node, refresh);
                }
                else
                {
                    // Final settle frame: remove tag without re-adding Updated so ApplySystem does not re-trigger
                    completedNodes.Add(node);
                }
            }

            // Pass 2: Apply structural Updated / BatchesUpdated changes after buffer reads complete
            for (int i = 0; i < edgesToDirty.Length; i++)
            {
                Entity entity = edgesToDirty[i];
                if (EntityManager.Exists(entity) &&
                    !EntityManager.HasComponent<Deleted>(entity) &&
                    !EntityManager.HasComponent<Game.Tools.Temp>(entity))
                {
                    AddUpdatedIfMissing(entity);
                    AddBatchesUpdatedIfMissing(entity);
                }
            }

            for (int i = 0; i < nodesToDirty.Length; i++)
            {
                Entity neighbor = nodesToDirty[i];
                if (EntityManager.Exists(neighbor) &&
                    !EntityManager.HasComponent<Deleted>(neighbor) &&
                    !EntityManager.HasComponent<Game.Tools.Temp>(neighbor))
                {
                    AddUpdatedIfMissing(neighbor);
                }
            }

            for (int i = 0; i < completedNodes.Length; i++)
            {
                Entity node = completedNodes[i];
                if (EntityManager.Exists(node) && EntityManager.HasComponent<TrafficSettingsNeedsRefresh>(node))
                {
                    EntityManager.RemoveComponent<TrafficSettingsNeedsRefresh>(node);
                }
            }
        }

        private void AddUpdatedIfMissing(Entity entity)
        {
            if (!EntityManager.HasComponent<Updated>(entity))
            {
                EntityManager.AddComponent<Updated>(entity);
            }
        }

        private void AddBatchesUpdatedIfMissing(Entity entity)
        {
            if (!EntityManager.HasComponent<BatchesUpdated>(entity))
            {
                EntityManager.AddComponent<BatchesUpdated>(entity);
            }
        }

        private void CollectExtendedNetwork(Entity node, NativeList<Entity> edgesToDirty, NativeList<Entity> nodesToDirty)
        {
            if (!EntityManager.HasBuffer<ConnectedEdge>(node))
            {
                return;
            }

            DynamicBuffer<ConnectedEdge> connectedEdges = EntityManager.GetBuffer<ConnectedEdge>(node);
            for (int i = 0; i < connectedEdges.Length; i++)
            {
                Entity edgeEntity = connectedEdges[i].m_Edge;
                if (!EntityManager.Exists(edgeEntity) ||
                    EntityManager.HasComponent<Deleted>(edgeEntity) ||
                    EntityManager.HasComponent<Game.Tools.Temp>(edgeEntity) ||
                    !EntityManager.HasComponent<Edge>(edgeEntity))
                {
                    continue;
                }

                edgesToDirty.Add(edgeEntity);

                Edge edge = EntityManager.GetComponentData<Edge>(edgeEntity);
                Entity otherNode = edge.m_Start == node ? edge.m_End : edge.m_Start;
                if (otherNode != Entity.Null &&
                    otherNode != node &&
                    EntityManager.Exists(otherNode) &&
                    !EntityManager.HasComponent<Deleted>(otherNode) &&
                    !EntityManager.HasComponent<Game.Tools.Temp>(otherNode))
                {
                    nodesToDirty.Add(otherNode);
                }
            }
        }
    }
}
