using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace Unlimotion.Views;

public partial class GraphControl
{
    private readonly Dictionary<IPointer, Point> roadmapTouches = new();

    private void RoadmapTouchPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Pointer.Type != PointerType.Touch || roadmapDragInProgress ||
            e.Source is not Control source || !IsControlOrDescendantOf(source, RoadmapEditor))
            return;

        if (roadmapTouches.Count >= 2)
        {
            e.Handled = true;
            return;
        }

        // A single touch on a node still selects, edits or drags it. A second
        // contact before a drag starts takes over the gesture for navigation.
        if (roadmapTouches.Count == 0)
        {
            if (pendingRoadmapDrag is { Pointer.Type: PointerType.Touch } pending &&
                !ReferenceEquals(pending.Pointer, e.Pointer))
            {
                pendingRoadmapDrag = null;
                var position = pending.PressEvent.GetPosition(RoadmapEditor);
                pending.Pointer.Capture(RoadmapEditor);
                roadmapTouches[pending.Pointer] = position;
            }
            else if (!e.Pointer.IsPrimary || TryGetRoadmapTaskItem(source, out _))
                return;
        }

        var point = e.GetPosition(RoadmapEditor);
        e.Pointer.Capture(RoadmapEditor);
        roadmapTouches[e.Pointer] = point;
        e.Handled = true;
    }

    private bool TryMoveRoadmapTouch(PointerEventArgs e)
    {
        if (!roadmapTouches.TryGetValue(e.Pointer, out var previous)) return false;
        e.Handled = true;
        var current = e.GetPosition(RoadmapEditor);
        if (current == previous) return true;
        roadmapTouches[e.Pointer] = current;
        var zoom = RoadmapViewport.Zoom;
        var location = RoadmapViewport.Location;

        if (roadmapTouches.Count == 1)
        {
            RoadmapViewport.Location = location - (current - previous) / zoom;
            return true;
        }

        // Keep the content beneath the old midpoint under the new midpoint.
        // Use the effective zoom so hitting a limit does not introduce drift.
        var other = roadmapTouches.First(pair => !ReferenceEquals(pair.Key, e.Pointer)).Value;
        var before = (Vector)(previous - other);
        var after = (Vector)(current - other);
        if (before.Length < 1 || after.Length < 1) return true;
        var anchor = location + (Vector)(other + before / 2) / zoom;
        RoadmapViewport.Zoom = Math.Clamp(zoom * after.Length / before.Length,
            RoadmapEditor.MinViewportZoom, RoadmapEditor.MaxViewportZoom);
        RoadmapViewport.Location = anchor - (Vector)(other + after / 2) / RoadmapViewport.Zoom;
        return true;
    }

    private void CancelRoadmapTouches()
    {
        foreach (var pointer in roadmapTouches.Keys.ToArray())
            if (ReferenceEquals(pointer.Captured, RoadmapEditor)) pointer.Capture(null);
        roadmapTouches.Clear();
    }
}
