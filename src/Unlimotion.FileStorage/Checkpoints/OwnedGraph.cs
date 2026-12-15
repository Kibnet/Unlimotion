using Newtonsoft.Json.Linq;
using Unlimotion.Domain;
using Unlimotion.TaskTree;

namespace Unlimotion.Storage.Checkpoints;

internal static class CheckpointOwnedGraph
{
    // Only fresh, unpublished Decode output; successful return transfers ownership.
    public static TaskGraphReadResult BuildOwnedGraph(TaskItem[] models, Dictionary<string,string> paths,
        int maxObjects = CacheCodec.MaxNodes, int maxTokenDepth = CacheCodec.MaxDepth)
    {
        var guard = new OwnershipGuard(maxObjects, maxTokenDepth);
        guard.Add(models, typeof(TaskItem[]));
        foreach (var task in models)
        {
            guard.Add(task, typeof(TaskItem));
            task.StatusHistory ??= []; task.CompletionCriteria ??= [];
            task.ContainsTasks ??= []; task.ParentTasks ??= []; task.BlocksTasks ??= []; task.BlockedByTasks ??= [];
            guard.Add(task.StatusHistory, typeof(List<TaskStatusHistoryEntry>));
            foreach (var entry in task.StatusHistory)
            {
                if (entry == null) continue;
                guard.Add(entry, typeof(TaskStatusHistoryEntry));guard.Extensions(entry.ExtensionData);
            }
            guard.Add(task.CompletionCriteria, typeof(List<TaskCompletionCriterion>));
            foreach (var item in task.CompletionCriteria)
            {
                if (item == null) continue;
                guard.Add(item, typeof(TaskCompletionCriterion));guard.Extensions(item.ExtensionData);
            }
            guard.Strings(task.ContainsTasks);guard.Strings(task.ParentTasks);guard.Strings(task.BlocksTasks);guard.Strings(task.BlockedByTasks);
            guard.Extensions(task.ExtensionData);
            if (task.Repeater is { } repeater)
            {
                guard.Add(repeater, typeof(RepeaterPattern));
                if (repeater.Pattern != null) guard.Add(repeater.Pattern, typeof(List<int>));
                guard.Extensions(repeater.ExtensionData);
            }
            if (task.AgentExecution is not { } execution) continue;
            guard.Add(execution, typeof(AgentExecutionRecord));
            execution.Questions ??= [];execution.PreviousAttempts ??= [];
            guard.Add(execution.Questions, typeof(List<AgentExecutionQuestion>));
            foreach (var item in execution.Questions) guard.Add(item, typeof(AgentExecutionQuestion));
            guard.Add(execution.PreviousAttempts, typeof(List<AgentExecutionAttempt>));
            foreach (var item in execution.PreviousAttempts) guard.Add(item, typeof(AgentExecutionAttempt));
            if (execution.Result is { } result)
            {
                guard.Add(result, typeof(AgentExecutionResult));result.Links ??= [];guard.Strings(result.Links);
            }
        }
        return new TaskGraphReadResult(models, paths, [], []);
    }
    sealed class OwnershipGuard(int maxObjects, int maxDepth)
    {
        readonly HashSet<object> seen = new(ReferenceEqualityComparer.Instance);
        public void Add(object? value, Type exactType)
        {
            CacheCodec.Check(value != null && value.GetType() == exactType, "Unsupported owned type/null");
            CacheCodec.Check(seen.Count < maxObjects, "Owned object limit");
            CacheCodec.Check(seen.Add(value!), "Mutable owning alias");
        }
        public void Strings(List<string> values) => Add(values, typeof(List<string>));
        public void Extensions(IDictionary<string,JToken>? values)
        {
            if (values == null) return;
            Add(values, typeof(Dictionary<string,JToken>));
            foreach (var value in values.Values) Token(value, 0);
        }
        void Token(JToken? token, int depth)
        {
            if (token == null) return;
            CacheCodec.Check(depth <= maxDepth, "Owned token depth");
            var type = token.GetType();
            CacheCodec.Check(type == typeof(JObject) || type == typeof(JArray) || type == typeof(JProperty)
                || type == typeof(JValue) || type == typeof(JRaw), "Unknown owned token type");
            Add(token, type);
            if (token is JContainer container)
            {
                foreach (var child in container.Children()) Token(child, depth + 1);
            }
            else if (token is JValue scalar)
            {
                if (scalar.Value is byte[] { Length: > 0 } bytes) Add(bytes, typeof(byte[]));
                // The unchanged codec whitelists all other supported immutable scalar types.
                else CacheCodec.Check(scalar.Value == null || scalar.Value is string or Uri
                    || scalar.Value.GetType().IsValueType || scalar.Value is byte[] { Length: 0 }, "Unknown mutable scalar");
            }
        }
    }
}
