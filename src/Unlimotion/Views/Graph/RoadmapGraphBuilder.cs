using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using Avalonia;
using Unlimotion.ViewModel;

namespace Unlimotion.Views.Graph;

internal sealed class RoadmapGraphBuildInput
{
    public RoadmapGraphBuildInput(
        IReadOnlyList<RoadmapGraphNodeInput> nodes,
        IReadOnlyList<RoadmapGraphConnectionInput> connections)
    {
        Nodes = nodes;
        Connections = connections;
    }

    public IReadOnlyList<RoadmapGraphNodeInput> Nodes { get; }

    public IReadOnlyList<RoadmapGraphConnectionInput> Connections { get; }
}

internal sealed class RoadmapGraphNodeInput
{
    public RoadmapGraphNodeInput(TaskItemViewModel taskItem, string id, double width)
    {
        TaskItem = taskItem;
        Id = id;
        Width = width;
    }

    public TaskItemViewModel TaskItem { get; }

    public string Id { get; }

    public double Width { get; }
}

internal sealed class RoadmapGraphConnectionInput
{
    public RoadmapGraphConnectionInput(
        RoadmapGraphNodeInput tail,
        RoadmapGraphNodeInput head,
        RoadmapConnectionKind kind)
    {
        Tail = tail;
        Head = head;
        Kind = kind;
    }

    public RoadmapGraphNodeInput Tail { get; }

    public RoadmapGraphNodeInput Head { get; }

    public RoadmapConnectionKind Kind { get; }
}

public static class RoadmapGraphBuilder
{
    private const double StartX = 24;
    private const double StartY = 24;
    private const double NodeSeparation = 10;
    private const double LayerSeparation = 140;
    private const double MinimumRowGap = RoadmapNode.Height + NodeSeparation;
    private const double DummyRowGap = NodeSeparation;
    private const double RowInertiaWeight = 0.2;
    private const double EstimatedTextCharacterWidth = 7.4;
    private const double NodeChromeWidth = 54;
    private const double RepeaterMarkerWidth = 24;
    private const double EmojiWidth = 24;
    private const int BlocksEdgeWeight = 20;
    private const int ContainsEdgeWeight = 5;
    private const int LayerOrderingPasses = 24;
    private const int AdjacentSwapPasses = 4;
    private const int LengthAwareSwapPasses = 4;
    private const int TreeBalancingPasses = 8;
    private const int RowRelaxationPasses = 16;
    private const int AlternativePathCacheMinOutgoing = 5;
    private const double EdgeLengthSwapTolerance = 0.5;

    public static RoadmapGraphProjection Build(
        ReadOnlyObservableCollection<TaskWrapperViewModel> roots,
        IReadOnlyDictionary<string, double>? measuredNodeWidths = null)
    {
        return Build(Capture(roots, measuredNodeWidths));
    }

    internal static RoadmapGraphBuildInput Capture(
        ReadOnlyObservableCollection<TaskWrapperViewModel> roots,
        IReadOnlyDictionary<string, double>? measuredNodeWidths = null)
    {
        var nodesByTask = new Dictionary<TaskItemViewModel, RoadmapGraphNodeInput>();
        var processed = new HashSet<TaskItemViewModel>();
        var queue = new Queue<TaskWrapperViewModel>();
        var connections = new List<RoadmapGraphConnectionInput>();
        var connectionKeys = new HashSet<string>();

        foreach (var root in roots)
        {
            queue.Enqueue(root);
            EnsureNode(root.TaskItem);
        }

        while (queue.TryDequeue(out var task))
        {
            var taskItem = task.TaskItem;
            EnsureNode(taskItem);

            if (!processed.Add(taskItem))
            {
                continue;
            }

            var subTasks = task.SubTasks.ToArray();
            var containsTaskIds = subTasks.Select(e => e.TaskItem.Id).ToArray();
            var blockedByIds = taskItem.BlockedBy.ToHashSet(StringComparer.Ordinal);

            foreach (var containsTask in subTasks)
            {
                var child = containsTask.TaskItem;
                EnsureNode(child);

                var childBlocks = child.Blocks.ToArray();
                var childBlocksAnotherChild = childBlocks.Any(item =>
                    containsTaskIds.Where(id => id != child.Id).Contains(item));
                var hasChildBlocksBlocker = childBlocks.Any(blockedByIds.Contains);

                if (!hasChildBlocksBlocker && !childBlocksAnotherChild)
                {
                    AddConnection(child, taskItem, RoadmapConnectionKind.Contains);
                }

                if (!processed.Contains(child))
                {
                    queue.Enqueue(containsTask);
                }
            }

            foreach (var blockedTask in taskItem.BlocksTasks.ToArray())
            {
                EnsureNode(blockedTask);
                AddConnection(taskItem, blockedTask, RoadmapConnectionKind.Blocks);
            }
        }

        return new RoadmapGraphBuildInput(nodesByTask.Values.ToList(), connections);

        RoadmapGraphNodeInput EnsureNode(TaskItemViewModel taskItem)
        {
            if (nodesByTask.TryGetValue(taskItem, out var node))
            {
                return node;
            }

            node = new RoadmapGraphNodeInput(
                taskItem,
                taskItem.Id,
                ResolveNodeWidth(taskItem));
            nodesByTask.Add(taskItem, node);
            return node;
        }

        double ResolveNodeWidth(TaskItemViewModel taskItem)
        {
            if (measuredNodeWidths != null &&
                measuredNodeWidths.TryGetValue(taskItem.Id, out var measuredWidth))
            {
                return measuredWidth;
            }

            return EstimateNodeWidth(taskItem);
        }

        void AddConnection(TaskItemViewModel tail, TaskItemViewModel head, RoadmapConnectionKind kind)
        {
            var key = $"{kind}:{tail.Id}->{head.Id}";
            if (connectionKeys.Add(key))
            {
                connections.Add(new RoadmapGraphConnectionInput(
                    EnsureNode(tail),
                    EnsureNode(head),
                    kind));
            }
        }
    }

    internal static RoadmapGraphProjection Build(
        RoadmapGraphBuildInput input,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var firstSeen = new Dictionary<RoadmapNode, int>();
        var nodesByInput = new Dictionary<RoadmapGraphNodeInput, RoadmapNode>();
        var nextSeenIndex = 0;

        foreach (var inputNode in input.Nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var node = new RoadmapNode(inputNode.TaskItem);
            node.SetMeasuredWidth(inputNode.Width);
            nodesByInput.Add(inputNode, node);
            firstSeen.Add(node, nextSeenIndex++);
        }

        progress?.Report(18);
        cancellationToken.ThrowIfCancellationRequested();

        var connections = input.Connections
            .Where(connection =>
                nodesByInput.ContainsKey(connection.Tail) &&
                nodesByInput.ContainsKey(connection.Head))
            .Select(connection => new ConnectionDefinition(
                nodesByInput[connection.Tail],
                nodesByInput[connection.Head],
                connection.Kind))
            .ToList();

        progress?.Report(28);
        cancellationToken.ThrowIfCancellationRequested();

        var acyclicConnections = RemoveCyclicConnections(
            nodesByInput.Values.ToList(),
            connections,
            firstSeen,
            cancellationToken);

        progress?.Report(36);
        cancellationToken.ThrowIfCancellationRequested();

        var visibleConnections = RemoveRedundantConnections(acyclicConnections, cancellationToken);

        progress?.Report(40);
        cancellationToken.ThrowIfCancellationRequested();

        var nodes = ApplyTableLayout(
            nodesByInput.Values,
            visibleConnections,
            firstSeen,
            progress,
            cancellationToken);

        progress?.Report(88);
        cancellationToken.ThrowIfCancellationRequested();

        return new RoadmapGraphProjection(
            nodes,
            visibleConnections
                .Select(connection => new RoadmapConnection(
                    connection.Tail,
                    connection.Head,
                    connection.Kind))
                .ToList());
    }

    private static IReadOnlyList<ConnectionDefinition> RemoveRedundantConnections(
        IReadOnlyList<ConnectionDefinition> connections,
        CancellationToken cancellationToken)
    {
        var outgoing = connections
            .GroupBy(connection => connection.Tail)
            .ToDictionary(group => group.Key, group => group.ToList());
        var alternativeHeadsByTail = new Dictionary<RoadmapNode, HashSet<RoadmapNode>>();

        return connections
            .Where(connection => !HasAlternativePath(connection))
            .ToList();

        bool HasAlternativePath(ConnectionDefinition candidate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!outgoing.TryGetValue(candidate.Tail, out var firstEdges))
            {
                return false;
            }

            if (firstEdges.Count < AlternativePathCacheMinOutgoing)
            {
                return HasAlternativePathWithEarlyExit(candidate, firstEdges);
            }

            return GetAlternativeHeads(candidate.Tail, firstEdges).Contains(candidate.Head);
        }

        bool HasAlternativePathWithEarlyExit(
            ConnectionDefinition candidate,
            IReadOnlyList<ConnectionDefinition> firstEdges)
        {
            var visited = new HashSet<RoadmapNode> { candidate.Tail };
            var queue = new Queue<RoadmapNode>();

            foreach (var edge in firstEdges)
            {
                if (edge.Equals(candidate) || edge.Head == candidate.Head)
                {
                    continue;
                }

                if (visited.Add(edge.Head))
                {
                    queue.Enqueue(edge.Head);
                }
            }

            while (queue.TryDequeue(out var task))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!outgoing.TryGetValue(task, out var edges))
                {
                    continue;
                }

                foreach (var edge in edges)
                {
                    if (edge.Equals(candidate))
                    {
                        continue;
                    }

                    if (edge.Head == candidate.Head)
                    {
                        return true;
                    }

                    if (visited.Add(edge.Head))
                    {
                        queue.Enqueue(edge.Head);
                    }
                }
            }

            return false;
        }

        HashSet<RoadmapNode> GetAlternativeHeads(
            RoadmapNode tail,
            IReadOnlyList<ConnectionDefinition> firstEdges)
        {
            if (alternativeHeadsByTail.TryGetValue(tail, out var cached))
            {
                return cached;
            }

            var alternativeHeads = new HashSet<RoadmapNode>();
            alternativeHeadsByTail[tail] = alternativeHeads;

            foreach (var firstHead in firstEdges.Select(edge => edge.Head).Distinct())
            {
                AddAlternativeHeadsReachableThrough(tail, firstHead, alternativeHeads);
            }

            return alternativeHeads;
        }

        void AddAlternativeHeadsReachableThrough(
            RoadmapNode tail,
            RoadmapNode firstHead,
            HashSet<RoadmapNode> alternativeHeads)
        {
            var visited = new HashSet<RoadmapNode> { tail, firstHead };
            var queue = new Queue<RoadmapNode>();
            queue.Enqueue(firstHead);

            while (queue.TryDequeue(out var task))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!outgoing.TryGetValue(task, out var edges))
                {
                    continue;
                }

                foreach (var edge in edges)
                {
                    if (edge.Head != firstHead)
                    {
                        alternativeHeads.Add(edge.Head);
                    }

                    if (visited.Add(edge.Head))
                    {
                        queue.Enqueue(edge.Head);
                    }
                }
            }
        }
    }

    private static IReadOnlyList<ConnectionDefinition> RemoveCyclicConnections(
        IReadOnlyList<RoadmapNode> nodes,
        IReadOnlyList<ConnectionDefinition> connections,
        IReadOnlyDictionary<RoadmapNode, int> firstSeen,
        CancellationToken cancellationToken)
    {
        if (nodes.Count == 0 || connections.Count == 0)
        {
            return connections;
        }

        var outgoing = nodes.ToDictionary(node => node, _ => new List<RoadmapNode>());
        var incoming = nodes.ToDictionary(node => node, _ => new List<RoadmapNode>());
        var hasSelfLoop = new HashSet<RoadmapNode>();

        foreach (var connection in connections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!outgoing.ContainsKey(connection.Tail) ||
                !incoming.ContainsKey(connection.Head))
            {
                continue;
            }

            if (connection.Tail == connection.Head)
            {
                hasSelfLoop.Add(connection.Tail);
                continue;
            }

            outgoing[connection.Tail].Add(connection.Head);
            incoming[connection.Head].Add(connection.Tail);
        }

        var finishOrder = BuildFinishOrder(nodes, outgoing, cancellationToken);
        var componentByNode = new Dictionary<RoadmapNode, int>();
        var componentSizes = new List<int>();

        foreach (var node in finishOrder.AsEnumerable().Reverse())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (componentByNode.ContainsKey(node))
            {
                continue;
            }

            var component = componentSizes.Count;
            var size = 0;
            var stack = new Stack<RoadmapNode>();
            stack.Push(node);
            componentByNode[node] = component;

            while (stack.TryPop(out var current))
            {
                cancellationToken.ThrowIfCancellationRequested();
                size++;

                foreach (var previous in incoming[current])
                {
                    if (componentByNode.ContainsKey(previous))
                    {
                        continue;
                    }

                    componentByNode[previous] = component;
                    stack.Push(previous);
                }
            }

            componentSizes.Add(size);
        }

        // A stable component-local order keeps useful cycle edges while guaranteeing acyclic left-to-right routing.
        return connections
            .Where(connection =>
                connection.Tail != connection.Head &&
                componentByNode.TryGetValue(connection.Tail, out var tailComponent) &&
                componentByNode.TryGetValue(connection.Head, out var headComponent) &&
                (tailComponent != headComponent ||
                 componentSizes[tailComponent] == 1 && !hasSelfLoop.Contains(connection.Tail) ||
                 IsForwardInsideComponent(connection)))
            .ToList();

        bool IsForwardInsideComponent(ConnectionDefinition connection)
        {
            return componentSizes[componentByNode[connection.Tail]] > 1 &&
                   firstSeen[connection.Tail] < firstSeen[connection.Head];
        }
    }

    private static List<RoadmapNode> BuildFinishOrder(
        IReadOnlyList<RoadmapNode> nodes,
        IReadOnlyDictionary<RoadmapNode, List<RoadmapNode>> outgoing,
        CancellationToken cancellationToken)
    {
        var visited = new HashSet<RoadmapNode>();
        var finishOrder = new List<RoadmapNode>(nodes.Count);

        foreach (var start in nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visited.Add(start))
            {
                continue;
            }

            var stack = new Stack<FinishOrderFrame>();
            stack.Push(new FinishOrderFrame(start, outgoing[start]));

            while (stack.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var frame = stack.Peek();

                if (frame.NextIndex >= frame.Outgoing.Count)
                {
                    stack.Pop();
                    finishOrder.Add(frame.Node);
                    continue;
                }

                var next = frame.Outgoing[frame.NextIndex++];
                if (visited.Add(next))
                {
                    stack.Push(new FinishOrderFrame(next, outgoing[next]));
                }
            }
        }

        return finishOrder;
    }

    private static List<RoadmapNode> ApplyTableLayout(
        IEnumerable<RoadmapNode> sourceNodes,
        IReadOnlyList<ConnectionDefinition> connections,
        IReadOnlyDictionary<RoadmapNode, int> firstSeen,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var nodes = sourceNodes.ToList();
        if (nodes.Count == 0)
        {
            progress?.Report(88);
            return nodes;
        }

        progress?.Report(42);
        cancellationToken.ThrowIfCancellationRequested();

        var columns = BuildTableColumns(nodes, connections, firstSeen, cancellationToken);
        progress?.Report(54);
        cancellationToken.ThrowIfCancellationRequested();

        var rows = BuildTableRows(nodes, connections, columns, firstSeen, cancellationToken);
        progress?.Report(70);
        cancellationToken.ThrowIfCancellationRequested();

        ApplyTableLocations(nodes, columns, rows, cancellationToken);
        progress?.Report(82);

        cancellationToken.ThrowIfCancellationRequested();
        return nodes
            .OrderBy(node => node.Location.X)
            .ThenBy(node => node.Location.Y)
            .ThenBy(node => firstSeen[node])
            .ToList();
    }

    private static Dictionary<RoadmapNode, int> BuildTableColumns(
        IReadOnlyList<RoadmapNode> nodes,
        IReadOnlyList<ConnectionDefinition> connections,
        IReadOnlyDictionary<RoadmapNode, int> firstSeen,
        CancellationToken cancellationToken)
    {
        var outgoing = nodes.ToDictionary(node => node, _ => new List<RoadmapNode>());
        var incoming = nodes.ToDictionary(node => node, _ => new List<RoadmapNode>());
        var connected = nodes.ToDictionary(node => node, _ => false);

        foreach (var connection in connections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (connection.Tail == connection.Head ||
                !outgoing.ContainsKey(connection.Tail) ||
                !outgoing.ContainsKey(connection.Head))
            {
                continue;
            }

            outgoing[connection.Tail].Add(connection.Head);
            incoming[connection.Head].Add(connection.Tail);
            connected[connection.Tail] = true;
            connected[connection.Head] = true;
        }

        var heightByNode = BuildRightDepths(
            nodes,
            outgoing,
            incoming,
            firstSeen,
            cancellationToken);

        var rightmostColumn = nodes
            .Where(node => connected[node])
            .Select(node => heightByNode[node])
            .DefaultIfEmpty(0)
            .Max();

        return nodes.ToDictionary(
            node => node,
            node => connected[node] ? rightmostColumn - heightByNode[node] : 0);
    }

    private static Dictionary<RoadmapNode, int> BuildTableRows(
        IReadOnlyList<RoadmapNode> nodes,
        IReadOnlyList<ConnectionDefinition> connections,
        IReadOnlyDictionary<RoadmapNode, int> columns,
        IReadOnlyDictionary<RoadmapNode, int> firstSeen,
        CancellationToken cancellationToken)
    {
        var incomingByHead = nodes.ToDictionary(node => node, _ => new List<ConnectionDefinition>());
        var outgoingCount = nodes.ToDictionary(node => node, _ => 0);
        var incomingCount = nodes.ToDictionary(node => node, _ => 0);

        foreach (var connection in connections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (connection.Tail == connection.Head ||
                !incomingByHead.ContainsKey(connection.Head) ||
                !incomingByHead.ContainsKey(connection.Tail))
            {
                continue;
            }

            incomingByHead[connection.Head].Add(connection);
            outgoingCount[connection.Tail]++;
            incomingCount[connection.Head]++;
        }

        var incomingDepth = BuildIncomingDepth(nodes, incomingByHead, cancellationToken);
        var orderedIncomingByHead = nodes.ToDictionary(
            node => node,
            node => GetOrderedIncomingConnections(node).ToList());
        var rowByNode = new Dictionary<RoadmapNode, int>();
        var occupiedRowsByColumn = new Dictionary<int, HashSet<int>>();
        var nextRow = 0;
        var traversalRoots = nodes
            .OrderBy(GetTraversalRank)
            .ThenByDescending(node => incomingDepth[node])
            .ThenBy(node => firstSeen[node])
            .ToArray();

        foreach (var root in traversalRoots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (rowByNode.ContainsKey(root))
            {
                continue;
            }

            PlaceBranch(root, nextRow);
        }

        return rowByNode;

        int GetTraversalRank(RoadmapNode node)
        {
            if (outgoingCount[node] == 0 && incomingCount[node] > 0)
            {
                return 0;
            }

            if (outgoingCount[node] > 0 || incomingCount[node] > 0)
            {
                return 1;
            }

            return 2;
        }

        void PlaceBranch(RoadmapNode node, int preferredRow)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (rowByNode.ContainsKey(node))
            {
                return;
            }

            var row = ReserveRow(node, preferredRow);
            var stack = new Stack<TableRowFrame>();
            stack.Push(new TableRowFrame(row, orderedIncomingByHead[node]));

            while (stack.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var frame = stack.Pop();

                while (frame.NextConnectionIndex < frame.Incoming.Count)
                {
                    var connection = frame.Incoming[frame.NextConnectionIndex++];
                    var predecessor = connection.Tail;
                    if (rowByNode.ContainsKey(predecessor))
                    {
                        continue;
                    }

                    var predecessorRow = frame.CurrentRowBranchUsed ? nextRow : frame.Row;
                    frame.CurrentRowBranchUsed = true;
                    stack.Push(frame);

                    var reservedRow = ReserveRow(predecessor, predecessorRow);
                    stack.Push(new TableRowFrame(
                        reservedRow,
                        orderedIncomingByHead[predecessor]));
                    break;
                }
            }
        }

        int ReserveRow(RoadmapNode node, int preferredRow)
        {
            var column = columns[node];
            if (!occupiedRowsByColumn.TryGetValue(column, out var occupiedRows))
            {
                occupiedRows = new HashSet<int>();
                occupiedRowsByColumn[column] = occupiedRows;
            }

            var row = Math.Max(0, preferredRow);
            while (occupiedRows.Contains(row))
            {
                row++;
            }

            occupiedRows.Add(row);
            rowByNode[node] = row;
            nextRow = Math.Max(nextRow, row + 1);
            return row;
        }

        IEnumerable<ConnectionDefinition> GetOrderedIncomingConnections(RoadmapNode node)
        {
            return incomingByHead[node]
                .Where(connection => columns[connection.Tail] < columns[connection.Head])
                .GroupBy(connection => connection.Tail)
                .Select(group => group
                    .OrderByDescending(connection => GetConnectionWeight(connection.Kind))
                    .ThenBy(connection => firstSeen[connection.Tail])
                    .First())
                .OrderByDescending(connection => incomingDepth[connection.Tail])
                .ThenByDescending(connection => GetConnectionWeight(connection.Kind))
                .ThenBy(connection => columns[connection.Tail])
                .ThenBy(connection => firstSeen[connection.Tail]);
        }
    }

    private static Dictionary<RoadmapNode, int> BuildIncomingDepth(
        IReadOnlyList<RoadmapNode> nodes,
        IReadOnlyDictionary<RoadmapNode, List<ConnectionDefinition>> incomingByHead,
        CancellationToken cancellationToken)
    {
        var depthByNode = nodes.ToDictionary(node => node, _ => 0);
        var outgoingByTail = nodes.ToDictionary(node => node, _ => new List<RoadmapNode>());
        var remainingIncoming = nodes.ToDictionary(node => node, _ => 0);

        foreach (var node in nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var connection in incomingByHead[node])
            {
                outgoingByTail[connection.Tail].Add(node);
                remainingIncoming[node]++;
            }
        }

        var queue = new Queue<RoadmapNode>(nodes
            .Where(node => remainingIncoming[node] == 0));

        while (queue.TryDequeue(out var node))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var head in outgoingByTail[node])
            {
                depthByNode[head] = Math.Max(depthByNode[head], depthByNode[node] + 1);
                remainingIncoming[head]--;
                if (remainingIncoming[head] == 0)
                {
                    queue.Enqueue(head);
                }
            }
        }

        return depthByNode;
    }

    private static Dictionary<RoadmapNode, int> BuildRightDepths(
        IReadOnlyList<RoadmapNode> nodes,
        IReadOnlyDictionary<RoadmapNode, List<RoadmapNode>> outgoing,
        IReadOnlyDictionary<RoadmapNode, List<RoadmapNode>> incoming,
        IReadOnlyDictionary<RoadmapNode, int> firstSeen,
        CancellationToken cancellationToken)
    {
        var depths = nodes.ToDictionary(node => node, _ => 0);
        var remainingOutgoing = nodes.ToDictionary(node => node, node => outgoing[node].Count);
        var queue = new Queue<RoadmapNode>(nodes
            .Where(node => remainingOutgoing[node] == 0)
            .OrderBy(node => firstSeen[node]));

        while (queue.TryDequeue(out var node))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var tail in incoming[node].OrderBy(item => firstSeen[item]))
            {
                depths[tail] = Math.Max(depths[tail], depths[node] + 1);
                remainingOutgoing[tail]--;
                if (remainingOutgoing[tail] == 0)
                {
                    queue.Enqueue(tail);
                }
            }
        }

        return depths;
    }

    private static void ApplyTableLocations(
        IReadOnlyList<RoadmapNode> nodes,
        IReadOnlyDictionary<RoadmapNode, int> columns,
        IReadOnlyDictionary<RoadmapNode, int> rows,
        CancellationToken cancellationToken)
    {
        foreach (var node in nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            node.SetConnectionWidth(RoadmapNode.MaxWidth);
            node.Location = new Avalonia.Point(
                StartX + columns[node] * (RoadmapNode.MaxWidth + LayerSeparation),
                StartY + rows[node] * MinimumRowGap);
        }
    }

    private static void ApplyRoadmapLocations(
        IReadOnlyList<RoadmapNode> nodes,
        IReadOnlyList<ConnectionDefinition> connections,
        IReadOnlyDictionary<RoadmapNode, int> firstSeen,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var layers = BuildFallbackLayers(nodes, connections, firstSeen, cancellationToken);
        var layoutGraph = BuildLayoutGraph(nodes, connections, layers, firstSeen, cancellationToken);
        OptimizeLayerOrder(layoutGraph.LayerOrder, layoutGraph.Edges, cancellationToken);
        var rows = BuildInitialRows(layoutGraph.LayerOrder);
        var visibleEdges = BuildVisibleLayoutEdges(connections, layoutGraph.VertexByNode, cancellationToken);

        RelaxRows(layoutGraph.LayerOrder, layoutGraph.Edges, rows, cancellationToken);
        rows = BalanceLayerOrderByNeighborRows(layoutGraph.LayerOrder, layoutGraph.Edges, rows, cancellationToken);
        if (visibleEdges.Count > 0)
        {
            var rowBalancingEdges = layoutGraph.Edges.Concat(visibleEdges).ToArray();
            rows = BalanceLayerOrderByNeighborRows(layoutGraph.LayerOrder, rowBalancingEdges, rows, cancellationToken);
            RelaxRows(layoutGraph.LayerOrder, visibleEdges, rows, cancellationToken);
        }

        NormalizeRows(rows);

        var layerOrder = layoutGraph.LayerOrder.ToDictionary(
            group => group.Key,
            group => group.Value
                .Where(vertex => vertex.Node != null)
                .Select(vertex => vertex.Node!)
                .ToList());
        var layerX = BuildLayerPositions(layerOrder);
        foreach (var node in nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var vertex = layoutGraph.VertexByNode[node];
            node.SetConnectionWidth(RoadmapNode.MaxWidth);
            node.Location = new Avalonia.Point(
                layerX[layers.GetValueOrDefault(node)],
                StartY + rows[vertex]);
        }
    }

    private static LayoutGraph BuildLayoutGraph(
        IReadOnlyList<RoadmapNode> nodes,
        IReadOnlyList<ConnectionDefinition> connections,
        IReadOnlyDictionary<RoadmapNode, int> layers,
        IReadOnlyDictionary<RoadmapNode, int> firstSeen,
        CancellationToken cancellationToken)
    {
        var nextStableIndex = 0;
        var vertexByNode = new Dictionary<RoadmapNode, LayoutVertex>();
        var layerOrder = new Dictionary<int, List<LayoutVertex>>();

        foreach (var node in nodes.OrderBy(node => firstSeen[node]))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var layer = layers.GetValueOrDefault(node);
            var vertex = new LayoutVertex(
                node,
                layer,
                node.Location.Y,
                nextStableIndex++);
            vertexByNode[node] = vertex;

            if (!layerOrder.TryGetValue(layer, out var layerVertices))
            {
                layerVertices = new List<LayoutVertex>();
                layerOrder[layer] = layerVertices;
            }

            layerVertices.Add(vertex);
        }

        foreach (var layer in layerOrder.Values)
        {
            layer.Sort((left, right) =>
            {
                var locationComparison = left.InitialY.CompareTo(right.InitialY);
                return locationComparison != 0
                    ? locationComparison
                    : left.StableIndex.CompareTo(right.StableIndex);
            });
        }

        var layoutEdges = new List<LayoutEdge>();
        foreach (var connection in connections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!vertexByNode.TryGetValue(connection.Tail, out var tail) ||
                !vertexByNode.TryGetValue(connection.Head, out var head) ||
                tail.Layer >= head.Layer)
            {
                continue;
            }

            var previous = tail;
            for (var layer = tail.Layer + 1; layer < head.Layer; layer++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var progress = (double)(layer - tail.Layer) / (head.Layer - tail.Layer);
                var dummy = new LayoutVertex(
                    null,
                    layer,
                    tail.InitialY + (head.InitialY - tail.InitialY) * progress,
                    nextStableIndex++);

                if (!layerOrder.TryGetValue(layer, out var layerVertices))
                {
                    layerVertices = new List<LayoutVertex>();
                    layerOrder[layer] = layerVertices;
                }

                layerVertices.Add(dummy);
                layoutEdges.Add(new LayoutEdge(previous, dummy, connection.Kind));
                previous = dummy;
            }

            layoutEdges.Add(new LayoutEdge(previous, head, connection.Kind));
        }

        foreach (var layer in layerOrder.Values)
        {
            layer.Sort((left, right) =>
            {
                var locationComparison = left.InitialY.CompareTo(right.InitialY);
                return locationComparison != 0
                    ? locationComparison
                    : left.StableIndex.CompareTo(right.StableIndex);
            });
        }

        return new LayoutGraph(layerOrder, vertexByNode, layoutEdges);
    }

    private static List<LayoutEdge> BuildVisibleLayoutEdges(
        IReadOnlyList<ConnectionDefinition> connections,
        IReadOnlyDictionary<RoadmapNode, LayoutVertex> vertexByNode,
        CancellationToken cancellationToken)
    {
        var visibleEdges = new List<LayoutEdge>();

        foreach (var connection in connections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!vertexByNode.TryGetValue(connection.Tail, out var tail) ||
                !vertexByNode.TryGetValue(connection.Head, out var head) ||
                tail.Layer >= head.Layer)
            {
                continue;
            }

            visibleEdges.Add(new LayoutEdge(tail, head, connection.Kind));
        }

        return visibleEdges;
    }

    private static Dictionary<LayoutVertex, double> BalanceLayerOrderByNeighborRows(
        Dictionary<int, List<LayoutVertex>> layerOrder,
        IReadOnlyList<LayoutEdge> connections,
        Dictionary<LayoutVertex, double> rows,
        CancellationToken cancellationToken)
    {
        if (layerOrder.Count < 2 || connections.Count == 0)
        {
            return rows;
        }

        var vertices = layerOrder.SelectMany(group => group.Value).ToList();
        var layersByVertex = layerOrder
            .SelectMany(group => group.Value.Select(vertex => new { Vertex = vertex, Layer = group.Key }))
            .ToDictionary(item => item.Vertex, item => item.Layer);
        var layoutConnections = connections
            .Where(connection =>
                connection.Tail != connection.Head &&
                layersByVertex.ContainsKey(connection.Tail) &&
                layersByVertex.ContainsKey(connection.Head) &&
                layersByVertex[connection.Tail] != layersByVertex[connection.Head])
            .ToList();

        if (layoutConnections.Count == 0)
        {
            return rows;
        }

        var connectionsByTask = layoutConnections
            .SelectMany(connection => new[]
            {
                new { Vertex = connection.Tail, Connection = connection },
                new { Vertex = connection.Head, Connection = connection }
            })
            .GroupBy(item => item.Vertex)
            .ToDictionary(
                group => group.Key,
                group => group.Select(item => item.Connection).Distinct().ToList());
        var orderedLayers = layerOrder.Keys.OrderBy(layer => layer).ToArray();
        var orderByVertex = BuildOrderByVertex(layerOrder);
        var currentCrossings = CountWeightedCrossings(layoutConnections, orderByVertex, cancellationToken);

        for (var pass = 0; pass < TreeBalancingPasses; pass++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var changed = false;
            changed |= BalanceSweep(orderedLayers.Skip(1), preferLowerLayers: true);
            changed |= BalanceSweep(orderedLayers.Reverse().Skip(1), preferLowerLayers: false);
            changed |= ImproveLayerOrderByEdgeLength(layerOrder, layoutConnections, rows, cancellationToken);

            if (!changed)
            {
                break;
            }

            rows = BuildInitialRows(layerOrder);
            RelaxRows(
                layerOrder,
                layoutConnections,
                rows,
                cancellationToken);
        }

        return rows;

        bool BalanceSweep(
            IEnumerable<int> layerIndexes,
            bool preferLowerLayers)
        {
            var changed = false;

            foreach (var layerIndex in layerIndexes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!layerOrder.TryGetValue(layerIndex, out var layer) || layer.Count < 2)
                {
                    continue;
                }

                var candidate = layer
                    .OrderBy(GetLayerConnectivityRank)
                    .ThenBy(node => GetDesiredNeighborRow(node, preferLowerLayers))
                    .ThenBy(node => rows[node])
                    .ThenBy(node => orderByVertex[node])
                    .ThenBy(node => node.StableIndex)
                    .ToList();

                if (HasSameOrder(layer, candidate))
                {
                    continue;
                }

                var original = layer.ToArray();
                layer.Clear();
                layer.AddRange(candidate);

                var candidateOrderByVertex = BuildOrderByVertex(layerOrder);
                var candidateCrossings = CountWeightedCrossings(
                    layoutConnections,
                    candidateOrderByVertex,
                    cancellationToken);
                if (candidateCrossings <= currentCrossings)
                {
                    currentCrossings = candidateCrossings;
                    orderByVertex = candidateOrderByVertex;
                    changed = true;
                    continue;
                }

                layer.Clear();
                layer.AddRange(original);
            }

            return changed;
        }

        double GetDesiredNeighborRow(
            LayoutVertex node,
            bool preferLowerLayers)
        {
            if (!connectionsByTask.TryGetValue(node, out var nodeConnections))
            {
                return rows[node];
            }

            var weightedRow = default(WeightedRow);
            var nodeLayer = layersByVertex[node];
            foreach (var connection in nodeConnections)
            {
                var neighbor = connection.Tail == node
                    ? connection.Head
                    : connection.Tail;
                var neighborLayer = layersByVertex[neighbor];

                if (preferLowerLayers != neighborLayer < nodeLayer)
                {
                    continue;
                }

                var weight = GetConnectionWeight(connection.Kind);
                weightedRow = new WeightedRow(
                    weightedRow.WeightedSum + rows[neighbor] * weight,
                    weightedRow.Weight + weight);
            }

            return weightedRow.Weight > 0 ? weightedRow.Value : rows[node];
        }

        int GetLayerConnectivityRank(LayoutVertex node)
        {
            return connectionsByTask.ContainsKey(node) ? 0 : 1;
        }
    }

    private static void OptimizeLayerOrder(
        Dictionary<int, List<LayoutVertex>> layerOrder,
        IReadOnlyList<LayoutEdge> connections,
        CancellationToken cancellationToken)
    {
        if (layerOrder.Count < 2 || connections.Count == 0)
        {
            return;
        }

        var vertices = layerOrder
            .SelectMany(group => group.Value)
            .ToHashSet();
        var layersByVertex = layerOrder
            .SelectMany(group => group.Value.Select(vertex => new { Vertex = vertex, Layer = group.Key }))
            .ToDictionary(item => item.Vertex, item => item.Layer);
        var layoutConnections = connections
            .Where(connection =>
                connection.Tail != connection.Head &&
                vertices.Contains(connection.Tail) &&
                vertices.Contains(connection.Head) &&
                layersByVertex[connection.Tail] != layersByVertex[connection.Head])
            .ToList();

        if (layoutConnections.Count == 0)
        {
            return;
        }

        var orderedLayers = layerOrder.Keys.OrderBy(layer => layer).ToArray();
        var orderByVertex = BuildOrderByVertex(layerOrder);

        for (var pass = 0; pass < LayerOrderingPasses; pass++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var layerIndex in orderedLayers.Skip(1))
            {
                ReorderLayerByNeighborBarycenter(
                    layerOrder[layerIndex],
                    layoutConnections,
                    layersByVertex,
                    orderByVertex,
                    preferLowerLayers: true,
                    cancellationToken);
                orderByVertex = BuildOrderByVertex(layerOrder);
            }

            foreach (var layerIndex in orderedLayers.Reverse().Skip(1))
            {
                cancellationToken.ThrowIfCancellationRequested();
                ReorderLayerByNeighborBarycenter(
                    layerOrder[layerIndex],
                    layoutConnections,
                    layersByVertex,
                    orderByVertex,
                    preferLowerLayers: false,
                    cancellationToken);
                orderByVertex = BuildOrderByVertex(layerOrder);
            }

            ApplyAdjacentCrossingSwaps(layerOrder, layoutConnections, orderByVertex, cancellationToken);
        }
    }

    private static Dictionary<LayoutVertex, int> BuildOrderByVertex(
        IReadOnlyDictionary<int, List<LayoutVertex>> layerOrder)
    {
        return layerOrder
            .SelectMany(group => group.Value.Select((vertex, index) => new { Vertex = vertex, Index = index }))
            .ToDictionary(item => item.Vertex, item => item.Index);
    }

    private static bool HasSameOrder(
        IReadOnlyList<LayoutVertex> first,
        IReadOnlyList<LayoutVertex> second)
    {
        if (first.Count != second.Count)
        {
            return false;
        }

        for (var index = 0; index < first.Count; index++)
        {
            if (first[index] != second[index])
            {
                return false;
            }
        }

        return true;
    }

    private static void ReorderLayerByNeighborBarycenter(
        List<LayoutVertex> layer,
        IReadOnlyList<LayoutEdge> connections,
        IReadOnlyDictionary<LayoutVertex, int> layersByVertex,
        IReadOnlyDictionary<LayoutVertex, int> orderByVertex,
        bool preferLowerLayers,
        CancellationToken cancellationToken)
    {
        if (layer.Count < 2)
        {
            return;
        }

        var desiredOrderByVertex = new Dictionary<LayoutVertex, WeightedOrder>();
        var currentLayer = layer.ToHashSet();

        foreach (var connection in connections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AddNeighbor(connection.Tail, connection.Head, connection.Kind);
            AddNeighbor(connection.Head, connection.Tail, connection.Kind);
        }

        layer.Sort((left, right) =>
        {
            var leftOrder = desiredOrderByVertex.TryGetValue(left, out var leftWeightedOrder)
                ? leftWeightedOrder.Value
                : orderByVertex[left];
            var rightOrder = desiredOrderByVertex.TryGetValue(right, out var rightWeightedOrder)
                ? rightWeightedOrder.Value
                : orderByVertex[right];
            var orderComparison = leftOrder.CompareTo(rightOrder);
            if (orderComparison != 0)
            {
                return orderComparison;
            }

            var currentOrderComparison = orderByVertex[left].CompareTo(orderByVertex[right]);
            return currentOrderComparison != 0
                ? currentOrderComparison
                : left.StableIndex.CompareTo(right.StableIndex);
        });

        void AddNeighbor(
            LayoutVertex vertex,
            LayoutVertex neighbor,
            RoadmapConnectionKind kind)
        {
            if (!currentLayer.Contains(vertex) ||
                !layersByVertex.TryGetValue(vertex, out var vertexLayer) ||
                !layersByVertex.TryGetValue(neighbor, out var neighborLayer))
            {
                return;
            }

            if (preferLowerLayers != neighborLayer < vertexLayer)
            {
                return;
            }

            var weight = GetConnectionWeight(kind);
            var weightedOrder = desiredOrderByVertex.GetValueOrDefault(vertex);
            desiredOrderByVertex[vertex] = new WeightedOrder(
                weightedOrder.WeightedSum + orderByVertex[neighbor] * weight,
                weightedOrder.Weight + weight);
        }
    }

    private static void ApplyAdjacentCrossingSwaps(
        IReadOnlyDictionary<int, List<LayoutVertex>> layerOrder,
        IReadOnlyList<LayoutEdge> connections,
        Dictionary<LayoutVertex, int> orderByVertex,
        CancellationToken cancellationToken)
    {
        var connectionsByVertex = connections
            .SelectMany(connection => new[]
            {
                new { Vertex = connection.Tail, Connection = connection },
                new { Vertex = connection.Head, Connection = connection }
            })
            .GroupBy(item => item.Vertex)
            .ToDictionary(
                group => group.Key,
                group => group.Select(item => item.Connection).Distinct().ToList());

        for (var pass = 0; pass < AdjacentSwapPasses; pass++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var improved = false;

            foreach (var layer in layerOrder.OrderBy(group => group.Key).Select(group => group.Value))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (layer.Count < 2)
                {
                    continue;
                }

                for (var index = 0; index < layer.Count - 1; index++)
                {
                    var first = layer[index];
                    var second = layer[index + 1];
                    var affectedConnections = GetAffectedConnections(first, second);
                    var before = CountAffectedCrossings(
                        affectedConnections,
                        connections,
                        orderByVertex,
                        cancellationToken);

                    layer[index] = second;
                    layer[index + 1] = first;
                    orderByVertex[first] = index + 1;
                    orderByVertex[second] = index;

                    var after = CountAffectedCrossings(
                        affectedConnections,
                        connections,
                        orderByVertex,
                        cancellationToken);
                    if (after < before)
                    {
                        improved = true;
                        continue;
                    }

                    layer[index] = first;
                    layer[index + 1] = second;
                    orderByVertex[first] = index;
                    orderByVertex[second] = index + 1;
                }
            }

            if (!improved)
            {
                return;
            }
        }

        List<LayoutEdge> GetAffectedConnections(
            LayoutVertex first,
            LayoutVertex second)
        {
            var affected = new HashSet<LayoutEdge>();
            if (connectionsByVertex.TryGetValue(first, out var firstConnections))
            {
                affected.UnionWith(firstConnections);
            }

            if (connectionsByVertex.TryGetValue(second, out var secondConnections))
            {
                affected.UnionWith(secondConnections);
            }

            return affected.ToList();
        }
    }

    private static bool ImproveLayerOrderByEdgeLength(
        IReadOnlyDictionary<int, List<LayoutVertex>> layerOrder,
        IReadOnlyList<LayoutEdge> connections,
        Dictionary<LayoutVertex, double> rows,
        CancellationToken cancellationToken)
    {
        if (connections.Count == 0)
        {
            return false;
        }

        var connectionsByVertex = connections
            .SelectMany(connection => new[]
            {
                new { Vertex = connection.Tail, Connection = connection },
                new { Vertex = connection.Head, Connection = connection }
            })
            .GroupBy(item => item.Vertex)
            .ToDictionary(
                group => group.Key,
                group => group.Select(item => item.Connection).Distinct().ToList());
        var orderByVertex = BuildOrderByVertex(layerOrder);
        var changed = false;

        for (var pass = 0; pass < LengthAwareSwapPasses; pass++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var improved = false;

            foreach (var layer in layerOrder.OrderBy(group => group.Key).Select(group => group.Value))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (layer.Count < 2)
                {
                    continue;
                }

                for (var index = 0; index < layer.Count - 1; index++)
                {
                    var first = layer[index];
                    var second = layer[index + 1];
                    var affectedConnections = GetAffectedConnections(first, second);
                    if (affectedConnections.Count == 0)
                    {
                        continue;
                    }

                    var firstRow = rows[first];
                    var secondRow = rows[second];
                    var beforeCrossings = CountAffectedCrossings(
                        affectedConnections,
                        connections,
                        orderByVertex,
                        cancellationToken);
                    var beforeLength = CountWeightedVerticalLength(
                        affectedConnections,
                        rows,
                        cancellationToken);

                    layer[index] = second;
                    layer[index + 1] = first;
                    orderByVertex[first] = index + 1;
                    orderByVertex[second] = index;
                    rows[first] = secondRow;
                    rows[second] = firstRow;

                    var afterCrossings = CountAffectedCrossings(
                        affectedConnections,
                        connections,
                        orderByVertex,
                        cancellationToken);
                    var afterLength = CountWeightedVerticalLength(
                        affectedConnections,
                        rows,
                        cancellationToken);
                    if (afterCrossings < beforeCrossings ||
                        afterCrossings == beforeCrossings &&
                        afterLength + EdgeLengthSwapTolerance < beforeLength)
                    {
                        improved = true;
                        changed = true;
                        continue;
                    }

                    layer[index] = first;
                    layer[index + 1] = second;
                    orderByVertex[first] = index;
                    orderByVertex[second] = index + 1;
                    rows[first] = firstRow;
                    rows[second] = secondRow;
                }
            }

            if (!improved)
            {
                break;
            }
        }

        return changed;

        List<LayoutEdge> GetAffectedConnections(
            LayoutVertex first,
            LayoutVertex second)
        {
            var affected = new HashSet<LayoutEdge>();
            if (connectionsByVertex.TryGetValue(first, out var firstConnections))
            {
                affected.UnionWith(firstConnections);
            }

            if (connectionsByVertex.TryGetValue(second, out var secondConnections))
            {
                affected.UnionWith(secondConnections);
            }

            return affected.ToList();
        }
    }

    private static double CountWeightedVerticalLength(
        IEnumerable<LayoutEdge> connections,
        IReadOnlyDictionary<LayoutVertex, double> rows,
        CancellationToken cancellationToken)
    {
        var length = 0d;
        var visited = new HashSet<LayoutEdge>();

        foreach (var connection in connections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visited.Add(connection) ||
                !rows.TryGetValue(connection.Tail, out var tailRow) ||
                !rows.TryGetValue(connection.Head, out var headRow))
            {
                continue;
            }

            length += Math.Abs(tailRow - headRow) * GetConnectionWeight(connection.Kind);
        }

        return length;
    }

    private static long CountAffectedCrossings(
        IReadOnlyList<LayoutEdge> affectedConnections,
        IReadOnlyList<LayoutEdge> allConnections,
        IReadOnlyDictionary<LayoutVertex, int> orderByVertex,
        CancellationToken cancellationToken)
    {
        long crossings = 0;

        foreach (var affectedConnection in affectedConnections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var connection in allConnections)
            {
                if (affectedConnection.Equals(connection) ||
                    !HasOrderCrossing(affectedConnection, connection, orderByVertex))
                {
                    continue;
                }

                crossings += GetConnectionWeight(affectedConnection.Kind) * GetConnectionWeight(connection.Kind);
            }
        }

        return crossings;
    }

    private static long CountWeightedCrossings(
        IReadOnlyList<LayoutEdge> connections,
        IReadOnlyDictionary<LayoutVertex, int> orderByVertex,
        CancellationToken cancellationToken)
    {
        long crossings = 0;

        for (var firstIndex = 0; firstIndex < connections.Count; firstIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (var secondIndex = firstIndex + 1; secondIndex < connections.Count; secondIndex++)
            {
                var first = connections[firstIndex];
                var second = connections[secondIndex];
                if (HasOrderCrossing(first, second, orderByVertex))
                {
                    crossings += GetConnectionWeight(first.Kind) * GetConnectionWeight(second.Kind);
                }
            }
        }

        return crossings;
    }

    private static bool HasOrderCrossing(
        LayoutEdge first,
        LayoutEdge second,
        IReadOnlyDictionary<LayoutVertex, int> orderByVertex)
    {
        if (first.Tail.Layer != second.Tail.Layer ||
            first.Head.Layer != second.Head.Layer)
        {
            return false;
        }

        var sourceOrder = orderByVertex[first.Tail].CompareTo(orderByVertex[second.Tail]);
        var targetOrder = orderByVertex[first.Head].CompareTo(orderByVertex[second.Head]);

        return sourceOrder != 0 &&
               targetOrder != 0 &&
               sourceOrder != targetOrder;
    }

    private static Dictionary<LayoutVertex, double> BuildInitialRows(
        IReadOnlyDictionary<int, List<LayoutVertex>> layerOrder)
    {
        var rows = new Dictionary<LayoutVertex, double>();

        foreach (var layer in layerOrder.Values)
        {
            var offsets = BuildRowOffsets(layer);
            for (var index = 0; index < layer.Count; index++)
            {
                rows[layer[index]] = offsets[index];
            }
        }

        return rows;
    }

    private static Dictionary<int, double> BuildLayerPositions(
        IReadOnlyDictionary<int, List<RoadmapNode>> layerOrder)
    {
        var positions = new Dictionary<int, double>();
        var maxLayer = layerOrder.Keys.DefaultIfEmpty(0).Max();
        var x = StartX;

        for (var layer = 0; layer <= maxLayer; layer++)
        {
            positions[layer] = x;
            x += RoadmapNode.MaxWidth + LayerSeparation;
        }

        return positions;
    }

    private static void RelaxRows(
        IReadOnlyDictionary<int, List<LayoutVertex>> layerOrder,
        IReadOnlyList<LayoutEdge> connections,
        Dictionary<LayoutVertex, double> rows,
        CancellationToken cancellationToken)
    {
        var vertices = layerOrder.SelectMany(group => group.Value).ToHashSet();
        var neighbors = vertices.ToDictionary(vertex => vertex, _ => new List<WeightedVertexNeighbor>());

        foreach (var connection in connections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!vertices.Contains(connection.Tail) ||
                !vertices.Contains(connection.Head))
            {
                continue;
            }

            var weight = GetConnectionWeight(connection.Kind);
            neighbors[connection.Tail].Add(new WeightedVertexNeighbor(connection.Head, weight));
            neighbors[connection.Head].Add(new WeightedVertexNeighbor(connection.Tail, weight));
        }

        if (connections.Count == 0 || layerOrder.Count < 2)
        {
            return;
        }

        var orderedLayers = layerOrder.Keys.OrderBy(layer => layer).ToArray();
        for (var pass = 0; pass < RowRelaxationPasses; pass++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var layer in orderedLayers)
            {
                RelaxLayer(layer);
            }

            foreach (var layer in orderedLayers.Reverse())
            {
                RelaxLayer(layer);
            }

            NormalizeRows(rows);
        }

        void RelaxLayer(int layerIndex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!layerOrder.TryGetValue(layerIndex, out var layer) || layer.Count == 0)
            {
                return;
            }

            var desiredRows = new double[layer.Count];
            var desiredWeights = new double[layer.Count];
            var rowOffsets = BuildRowOffsets(layer);

            for (var index = 0; index < layer.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var vertex = layer[index];
                var weightedRowSum = rows[vertex] * RowInertiaWeight;
                var totalWeight = RowInertiaWeight;

                foreach (var neighbor in neighbors[vertex])
                {
                    weightedRowSum += rows[neighbor.Vertex] * neighbor.Weight;
                    totalWeight += neighbor.Weight;
                }

                desiredRows[index] = weightedRowSum / totalWeight;
                desiredWeights[index] = totalWeight;
            }

            var adjustedRows = ProjectRowsPreservingOrder(
                desiredRows,
                desiredWeights,
                rowOffsets);

            for (var index = 0; index < layer.Count; index++)
            {
                rows[layer[index]] = adjustedRows[index];
            }
        }
    }

    private static double[] BuildRowOffsets(IReadOnlyList<LayoutVertex> layer)
    {
        if (layer.Count == 0)
        {
            return Array.Empty<double>();
        }

        var offsets = new double[layer.Count];
        double? previousRealOffset = layer[0].IsDummy ? null : 0;
        for (var index = 1; index < layer.Count; index++)
        {
            var current = layer[index];
            var compactGap = layer[index - 1].IsDummy || current.IsDummy
                ? DummyRowGap
                : MinimumRowGap;
            var offset = offsets[index - 1] + compactGap;

            if (!current.IsDummy)
            {
                if (previousRealOffset.HasValue)
                {
                    offset = Math.Max(offset, previousRealOffset.Value + MinimumRowGap);
                }

                previousRealOffset = offset;
            }

            offsets[index] = offset;
        }

        return offsets;
    }

    private static double[] ProjectRowsPreservingOrder(
        IReadOnlyList<double> desiredRows,
        IReadOnlyList<double> desiredWeights,
        IReadOnlyList<double> rowOffsets)
    {
        if (desiredRows.Count == 0)
        {
            return Array.Empty<double>();
        }

        var blocks = new List<RowBlock>();
        for (var index = 0; index < desiredRows.Count; index++)
        {
            blocks.Add(new RowBlock(
                index,
                index,
                Math.Max(desiredWeights[index], 0.0001),
                desiredRows[index] - rowOffsets[index]));

            while (blocks.Count >= 2 && blocks[^2].Value > blocks[^1].Value)
            {
                var current = blocks[^1];
                var previous = blocks[^2];
                var weight = previous.Weight + current.Weight;
                var value = (previous.Value * previous.Weight + current.Value * current.Weight) / weight;

                blocks[^2] = new RowBlock(previous.Start, current.End, weight, value);
                blocks.RemoveAt(blocks.Count - 1);
            }
        }

        var result = new double[desiredRows.Count];
        foreach (var block in blocks)
        {
            for (var index = block.Start; index <= block.End; index++)
            {
                result[index] = block.Value + rowOffsets[index];
            }
        }

        return result;
    }

    private static void NormalizeRows(Dictionary<LayoutVertex, double> rows)
    {
        if (rows.Count == 0)
        {
            return;
        }

        var minRow = rows.Values.Min();
        if (Math.Abs(minRow) < 0.0001)
        {
            return;
        }

        foreach (var node in rows.Keys.ToArray())
        {
            rows[node] -= minRow;
        }
    }

    private static void ApplyFallbackLayout(
        IReadOnlyList<RoadmapNode> nodes,
        IReadOnlyList<ConnectionDefinition> connections,
        IReadOnlyDictionary<RoadmapNode, int> firstSeen,
        CancellationToken cancellationToken)
    {
        var layers = BuildFallbackLayers(nodes, connections, firstSeen, cancellationToken);
        var rowsByLayer = nodes
            .GroupBy(node => layers.GetValueOrDefault(node))
            .ToDictionary(
                group => group.Key,
                group => group
                    .OrderBy(node => firstSeen[node])
                    .Select((node, index) => new { node, index })
                    .ToDictionary(item => item.node, item => item.index));

        foreach (var node in nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var layer = layers.GetValueOrDefault(node);
            var row = rowsByLayer[layer][node];
            node.SetConnectionWidth(RoadmapNode.MaxWidth);
            node.Location = new Avalonia.Point(
                StartX + layer * (RoadmapNode.MaxWidth + LayerSeparation),
                StartY + row * (RoadmapNode.Height + NodeSeparation));
        }
    }

    private static Dictionary<RoadmapNode, int> BuildFallbackLayers(
        IEnumerable<RoadmapNode> tasks,
        IEnumerable<ConnectionDefinition> connections,
        IReadOnlyDictionary<RoadmapNode, int> firstSeen,
        CancellationToken cancellationToken)
    {
        var nodes = tasks.ToList();
        var outgoing = nodes.ToDictionary(task => task, _ => new List<RoadmapNode>());
        var incomingCount = nodes.ToDictionary(task => task, _ => 0);
        var incoming = nodes.ToDictionary(task => task, _ => new List<RoadmapNode>());

        foreach (var connection in connections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (connection.Tail == connection.Head ||
                !outgoing.ContainsKey(connection.Tail) ||
                !incomingCount.ContainsKey(connection.Head) ||
                !incoming.ContainsKey(connection.Head))
            {
                continue;
            }

            outgoing[connection.Tail].Add(connection.Head);
            incoming[connection.Head].Add(connection.Tail);
            incomingCount[connection.Head]++;
        }

        return TryBuildGoalAnchoredLayers(
                   nodes,
                   outgoing,
                   incoming,
                   firstSeen,
                   cancellationToken)
               ?? BuildSourceAnchoredLayers(
                   nodes,
                   outgoing,
                   incomingCount,
                   firstSeen,
                   cancellationToken);
    }

    private static Dictionary<RoadmapNode, int>? TryBuildGoalAnchoredLayers(
        IReadOnlyList<RoadmapNode> nodes,
        IReadOnlyDictionary<RoadmapNode, List<RoadmapNode>> outgoing,
        IReadOnlyDictionary<RoadmapNode, List<RoadmapNode>> incoming,
        IReadOnlyDictionary<RoadmapNode, int> firstSeen,
        CancellationToken cancellationToken)
    {
        var connected = nodes
            .Where(task => outgoing[task].Count > 0 || incoming[task].Count > 0)
            .ToList();
        if (connected.Count == 0)
        {
            return nodes.ToDictionary(task => task, _ => 0);
        }

        var heights = nodes.ToDictionary(task => task, _ => 0);
        var remainingOutgoing = nodes.ToDictionary(task => task, task => outgoing[task].Count);
        var queue = new Queue<RoadmapNode>(connected
            .Where(task => remainingOutgoing[task] == 0)
            .OrderBy(task => firstSeen[task]));
        var processed = new HashSet<RoadmapNode>();

        while (queue.TryDequeue(out var task))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!processed.Add(task))
            {
                continue;
            }

            foreach (var tail in incoming[task].OrderBy(item => firstSeen[item]))
            {
                heights[tail] = Math.Max(heights[tail], heights[task] + 1);
                remainingOutgoing[tail]--;
                if (remainingOutgoing[tail] == 0)
                {
                    queue.Enqueue(tail);
                }
            }
        }

        if (processed.Count != connected.Count)
        {
            return null;
        }

        var maxHeight = connected.Max(task => heights[task]);
        return nodes.ToDictionary(
            task => task,
            task => outgoing[task].Count == 0 && incoming[task].Count == 0
                ? 0
                : maxHeight - heights[task]);
    }

    private static Dictionary<RoadmapNode, int> BuildSourceAnchoredLayers(
        IReadOnlyList<RoadmapNode> nodes,
        IReadOnlyDictionary<RoadmapNode, List<RoadmapNode>> outgoing,
        IReadOnlyDictionary<RoadmapNode, int> incomingCount,
        IReadOnlyDictionary<RoadmapNode, int> firstSeen,
        CancellationToken cancellationToken)
    {
        var layers = nodes.ToDictionary(task => task, _ => 0);
        var remainingIncoming = incomingCount.ToDictionary(item => item.Key, item => item.Value);
        var queue = new Queue<RoadmapNode>(nodes
            .Where(task => remainingIncoming[task] == 0)
            .OrderBy(task => firstSeen[task]));
        var processed = new HashSet<RoadmapNode>();

        while (queue.TryDequeue(out var task))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!processed.Add(task))
            {
                continue;
            }

            foreach (var head in outgoing[task].OrderBy(item => firstSeen[item]))
            {
                layers[head] = Math.Max(layers[head], layers[task] + 1);
                remainingIncoming[head]--;
                if (remainingIncoming[head] == 0)
                {
                    queue.Enqueue(head);
                }
            }
        }

        return layers;
    }

    private static double EstimateNodeWidth(TaskItemViewModel taskItem)
    {
        var title = taskItem.TitleWithoutEmoji ?? taskItem.OnlyTextTitle ?? taskItem.Title ?? string.Empty;
        var longestLineLength = title
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .DefaultIfEmpty(title)
            .Max(line => line.Length);
        var textWidth = Math.Min(300, longestLineLength * EstimatedTextCharacterWidth);
        var emojiWidth = taskItem.ParentEmojis.Count > 0
            ? Math.Min(ParentEmojiButtons.GraphViewport, ParentEmojiButtons.ButtonSize * taskItem.ParentEmojis.Count)
            : string.IsNullOrWhiteSpace(taskItem.GetAllEmoji) ? 0 : EmojiWidth;
        var repeaterWidth = taskItem.IsHaveRepeater ? RepeaterMarkerWidth : 0;

        return Math.Clamp(
            Math.Ceiling(NodeChromeWidth + emojiWidth + repeaterWidth + textWidth),
            RoadmapNode.MinWidth,
            RoadmapNode.MaxWidth);
    }

    private static int GetConnectionWeight(RoadmapConnectionKind kind)
    {
        return kind == RoadmapConnectionKind.Blocks ? BlocksEdgeWeight : ContainsEdgeWeight;
    }

    private readonly record struct ConnectionDefinition(
        RoadmapNode Tail,
        RoadmapNode Head,
        RoadmapConnectionKind Kind);

    private sealed class FinishOrderFrame
    {
        public FinishOrderFrame(
            RoadmapNode node,
            IReadOnlyList<RoadmapNode> outgoing)
        {
            Node = node;
            Outgoing = outgoing;
        }

        public RoadmapNode Node { get; }

        public IReadOnlyList<RoadmapNode> Outgoing { get; }

        public int NextIndex { get; set; }
    }

    private sealed class TableRowFrame
    {
        public TableRowFrame(
            int row,
            IReadOnlyList<ConnectionDefinition> incoming)
        {
            Row = row;
            Incoming = incoming;
        }

        public int Row { get; }

        public IReadOnlyList<ConnectionDefinition> Incoming { get; }

        public int NextConnectionIndex { get; set; }

        public bool CurrentRowBranchUsed { get; set; }
    }

    private sealed class LayoutVertex
    {
        public LayoutVertex(
            RoadmapNode? node,
            int layer,
            double initialY,
            int stableIndex)
        {
            Node = node;
            Layer = layer;
            InitialY = initialY;
            StableIndex = stableIndex;
        }

        public RoadmapNode? Node { get; }

        public int Layer { get; }

        public double InitialY { get; }

        public int StableIndex { get; }

        public bool IsDummy => Node == null;
    }

    private readonly record struct LayoutEdge(
        LayoutVertex Tail,
        LayoutVertex Head,
        RoadmapConnectionKind Kind);

    private readonly record struct LayoutGraph(
        Dictionary<int, List<LayoutVertex>> LayerOrder,
        Dictionary<RoadmapNode, LayoutVertex> VertexByNode,
        IReadOnlyList<LayoutEdge> Edges);

    private readonly record struct WeightedVertexNeighbor(
        LayoutVertex Vertex,
        int Weight);

    private readonly record struct WeightedOrder(
        double WeightedSum,
        double Weight)
    {
        public double Value => Weight <= 0 ? 0 : WeightedSum / Weight;
    }

    private readonly record struct WeightedRow(
        double WeightedSum,
        double Weight)
    {
        public double Value => Weight <= 0 ? 0 : WeightedSum / Weight;
    }

    private readonly record struct RowBlock(
        int Start,
        int End,
        double Weight,
        double Value);
}
