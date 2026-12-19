using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Unlimotion.ViewModel;

namespace Unlimotion.Views;

public partial class MainControl
{
    // Touch is implicitly captured by Avalonia. Leave the scroll recognizer in
    // charge until the platform's hold gesture has actually started.
    private sealed class TreeTouch(Control source, TreeView tree, TaskWrapperViewModel row,
        PointerPressedEventArgs press, Point start, bool title)
    {
        public Control Source { get; } = source;
        public TreeView Tree { get; } = tree;
        public TaskWrapperViewModel Row { get; } = row;
        public PointerPressedEventArgs Press { get; } = press;
        public Point Start { get; } = start;
        public bool Title { get; } = title;
        public bool Held { get; set; }
        public TreeViewItem? Target { get; set; }
        public TaskWrapperViewModel? TargetRow { get; set; }
    }

    private TreeTouch? _treeTouch;

    private void TrackTreeTouches()
    {
        AddHandler(PointerPressedEvent, BeginTreeTouch, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, MoveTreeTouch, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, EndTreeTouch, RoutingStrategies.Tunnel);
        Holding += HoldTreeTouch;
    }

    private void BeginTreeTouch(object? sender, PointerPressedEventArgs e)
    {
        if (e.Pointer.Type != PointerType.Touch) return;
        CancelTreeTouch();
        if (!e.Pointer.IsPrimary || e.Source is not Control source ||
            TryGetTaskTree(source) is not { } tree || !IsKnownMainTaskTree(tree) ||
            TryGetWrapper(source) is not { } row) return;

        var title = false;
        for (Control? node = source; node != null && node != tree; node = node.GetVisualParent() as Control)
        {
            if (node is Button or TextBox or TaskStatusPicker) return;
            if (node is TreeViewItem) break;
            title |= IsInlineTitleTextSource(node);
        }

        unchecked { _selectionRestoreVersion++; }
        _treeTouch = new TreeTouch(source, tree, row, e, e.GetPosition(this), title);
        source.PointerCaptureLost += TreeTouchCaptureLost;
        // Suppress selection on press, but allow ScrollGestureRecognizer to
        // observe this event. A tap is committed on release only.
        e.Handled = true;
    }

    private void TreeTouchCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_treeTouch?.Press.Pointer == e.Pointer) CancelTreeTouch();
    }

    private void CancelTreeTouch()
    {
        if (_treeTouch is not { } touch) return;
        _treeTouch = null;
        touch.Source.PointerCaptureLost -= TreeTouchCaptureLost;
        touch.Target?.Classes.Remove("TouchDropTarget");
    }

    private bool IsLiveTouch(TreeTouch touch) =>
        touch.Tree.IsEffectivelyVisible && touch.Source.IsAttachedToVisualTree() &&
        ReferenceEquals(TryGetWrapper(touch.Source), touch.Row) &&
        DataContext is MainWindowViewModel { Settings.IsSourceMutationBlocked: false };

    private void HoldTreeTouch(object? sender, HoldingRoutedEventArgs e)
    {
        if (e.PointerType != PointerType.Touch || e.HoldingState != HoldingState.Started ||
            _treeTouch is not { } touch || e.Source != touch.Source || !IsLiveTouch(touch)) return;

        e.Handled = true;
        touch.Held = true;
        ClearInlineTitleClickState();
        UpdateActiveTreeContext(touch.Tree);
        SelectSingleWrapper(touch.Tree, touch.Row);
    }

    private TreeViewItem? GetTouchTarget(TreeTouch touch, Point point)
    {
        if (this.InputHitTest(point) is not Control hit || TryGetTaskTree(hit) != touch.Tree) return null;
        var item = hit as TreeViewItem ?? hit.FindAncestorOfType<TreeViewItem>();
        return item?.DataContext is TaskWrapperViewModel target &&
            target.Id != touch.Row.Id && touch.Row.TaskItem.CanMoveInto(target.TaskItem) ? item : null;
    }

    private void MoveTreeTouch(object? sender, PointerEventArgs e)
    {
        if (_treeTouch is not { } touch || touch.Press.Pointer != e.Pointer) return;
        var point = e.GetPosition(this);
        if (!touch.Held)
        {
            if (HasExceededDragThreshold(touch.Start, point)) CancelTreeTouch();
            return;
        }

        e.PreventGestureRecognition();
        e.Handled = true;
        if (!IsLiveTouch(touch))
        {
            CancelTreeTouch();
            return;
        }
        var target = GetTouchTarget(touch, point);
        if (target == touch.Target) return;
        touch.Target?.Classes.Remove("TouchDropTarget");
        touch.Target = target;
        touch.TargetRow = target?.DataContext as TaskWrapperViewModel;
        target?.Classes.Add("TouchDropTarget");
    }

    private async void EndTreeTouch(object? sender, PointerReleasedEventArgs e)
    {
        if (_treeTouch is not { } touch || touch.Press.Pointer != e.Pointer) return;
        CancelTreeTouch();
        e.Handled = true;
        if (!IsLiveTouch(touch)) return;
        var point = e.GetPosition(this);
        if (!touch.Held)
        {
            if (HasExceededDragThreshold(touch.Start, point)) return;
            UpdateActiveTreeContext(touch.Tree);
            if (touch.Title)
                HandleInlineTitleClick(touch.Tree, touch.Row.TaskItem, touch.Row, touch.Press);
            else
                SelectSingleWrapper(touch.Tree, touch.Row);
            return;
        }

        e.PreventGestureRecognition();
        if (touch.Target == null || GetTouchTarget(touch, point) != touch.Target ||
            touch.Target.DataContext is not TaskWrapperViewModel target ||
            !ReferenceEquals(target, touch.TargetRow)) return;

        // Match a desktop drop with no modifiers. Never detach another parent.
        var items = new[] { new DragSourceOperationItem(touch.Row.TaskItem, null, touch.Row) };
        if (!CanApplyDrop(target.TaskItem, items, BatchDropOperationKind.CopyInto)) return;
        try
        {
            await ApplyDropAsync(target.TaskItem, items, BatchDropOperationKind.CopyInto);
        }
        catch (Exception ex)
        {
            ShowBatchDropError(ex.Message);
        }
    }
}
