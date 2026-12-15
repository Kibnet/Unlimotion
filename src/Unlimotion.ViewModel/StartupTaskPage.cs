using System;
using System.Collections.Generic;
using System.Linq;
using Unlimotion.Domain;
using DomainTaskStatus = Unlimotion.Domain.TaskStatus;

namespace Unlimotion.ViewModel;

// Capture view preferences on the UI thread. Only detached, cached data is read on the worker.
internal sealed class StartupTaskPage(string sortId, IEnumerable<DomainTaskStatus> visibleStatuses)
{
    internal const int Size = 48;
    internal const int BatchSize = 64;
    // Incremental additions preserve the selected row while the next page arrives.
    internal const int ResetThreshold = BatchSize + 1;
    private readonly HashSet<DomainTaskStatus> statuses = visibleStatuses.ToHashSet();

    internal TaskItem[] Select(TaskTree.TaskGraphReadResult graph)
    {
        if (graph.Tasks.Count <= Size) return graph.Tasks.ToArray();

        var roots = graph.Tasks.Where(t => t.ParentTasks.Count == 0 && statuses.Contains(t.Status));
        var page = Order(roots).Take(Size).ToList();
        if (page.Count == 0) return graph.Tasks.ToArray();

        // Include a bounded number of immediate relations so expanding the first
        // roots is useful even while the rest of a large graph is being built.
        var seen = page.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var root in page.ToArray())
        {
            foreach (var id in root.ContainsTasks.Concat(root.BlocksTasks).Concat(root.BlockedByTasks))
            {
                if (page.Count == Size * 2) return page.ToArray();
                if (graph.TasksById.TryGetValue(id, out var linked) && seen.Add(id))
                    page.Add(linked);
            }
        }
        return page.ToArray();
    }

    private IEnumerable<TaskItem> Order(IEnumerable<TaskItem> roots)
    {
        if (sortId == "comfort")
            return roots.OrderBy(t => t.CompletedDateTime).ThenBy(t => t.ArchiveDateTime)
                .ThenBy(t => t.UnlockedDateTime).ThenBy(t => t.CreatedDateTime).ThenBy(t => t.UpdatedDateTime);

        var descending = sortId.EndsWith("-descending", StringComparison.Ordinal);
        IOrderedEnumerable<TaskItem> Sort<T>(Func<TaskItem, T> key) =>
            // DynamicData places nulls first in both directions.
            descending ? roots.OrderBy(t => key(t) is not null).ThenByDescending(key) : roots.OrderBy(key);

        return sortId switch
        {
            "emoji" => Sort(t => EmojiTextHelper.ExtractEmoji(t.Title)),
            "created-ascending" or "created-descending" => Sort(t => t.CreatedDateTime),
            "updated-ascending" or "updated-descending" => Sort(t => t.UpdatedDateTime),
            "unlocked-ascending" or "unlocked-descending" => Sort(t => t.UnlockedDateTime),
            "archive-ascending" or "archive-descending" => Sort(t => t.ArchiveDateTime),
            "completed-ascending" or "completed-descending" => Sort(t => t.CompletedDateTime),
            "status-ascending" or "status-descending" => Sort(t => t.Status.WorkflowOrder()),
            "is-can-be-completed-ascending" or "is-can-be-completed-descending" => Sort(t => t.IsCanBeCompleted),
            "title-ascending" or "title-descending" => Sort(t => EmojiTextHelper.RemoveEmoji(t.Title)),
            "importance-ascending" or "importance-descending" => Sort(t => t.Importance),
            "planned-begin-ascending" or "planned-begin-descending" => Sort(t => t.PlannedBeginDateTime?.LocalDateTime),
            "planned-duration-ascending" or "planned-duration-descending" => Sort(t => t.PlannedDuration),
            "planned-finish-ascending" or "planned-finish-descending" => Sort(t => t.PlannedEndDateTime?.LocalDateTime),
            _ => roots
        };
    }
}
