using GitX.Client;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace GitX.Desktop;

// ProtectedCursor is scoped to this hit target, including its transparent margins.
public sealed partial class HorizontalResizeHandle : Grid
{
    public HorizontalResizeHandle() => ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
}

public sealed partial class MainWindow
{
    private uint? branchDragPointer;
    private double branchDragStartX;
    private double branchDragStartWidth;
    private double? branchDragWidth;
    private bool branchSplitterHovered;

    private void WorkspacePanesSizeChanged(object sender, SizeChangedEventArgs args) => ApplyBranchDrawerWidth();

    private void ApplyBranchDrawerWidth()
    {
        double? preference = branchDragWidth ?? CurrentHistoryProject?.BranchDrawerWidth;
        double width = branchDrawerVisible ? Project.FitBranchDrawerWidth(preference, WorkspacePanes.ActualWidth) : 0;
        BranchDrawerColumn.Width = new GridLength(width);
    }

    private void WorkspaceContentSizeChanged(object sender, SizeChangedEventArgs args)
    {
        // Constrain the inner file lists as well, but keep the user's requested history width.
        double space = args.NewSize.Width - Project.SplitterWidth - Project.MinDiffWidth;
        ChangesFilesCol.MaxWidth = Math.Max(Project.MinChangesListWidth, space);
        CommitFilesCol.MaxWidth = Math.Max(Project.MinHistoryFileListWidth, space);
    }

    private void UpdateBranchGrip()
    {
        bool dragging = branchDragPointer != null;
        BranchSplitterGrip.Height = dragging ? 54 : branchSplitterHovered ? 42 : 28;
        BranchSplitterGrip.Width = dragging ? 4 : branchSplitterHovered ? 3.5 : 3;
        BranchSplitterGrip.Background = dragging ? GitXPalette.AccentBrush(IsDark)
            : branchSplitterHovered ? GitXPalette.TextSecondary(IsDark) : GitXPalette.BorderBrush(IsDark);
    }

    private void BranchSplitterEntered(object sender, PointerRoutedEventArgs args)
    {
        branchSplitterHovered = true;
        UpdateBranchGrip();
    }

    private void BranchSplitterExited(object sender, PointerRoutedEventArgs args)
    {
        branchSplitterHovered = false;
        UpdateBranchGrip();
    }

    private void BranchSplitterPressed(object sender, PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(WorkspacePanes);
        if (branchDragPointer != null || repo == null || !point.Properties.IsLeftButtonPressed
            || !BranchSplitter.CapturePointer(args.Pointer)) return;
        branchDragPointer = args.Pointer.PointerId;
        branchDragStartX = point.Position.X;
        branchDragStartWidth = BranchDrawerColumn.ActualWidth;
        UpdateBranchGrip();
        args.Handled = true;
    }

    private void BranchSplitterMoved(object sender, PointerRoutedEventArgs args)
    {
        if (branchDragPointer != args.Pointer.PointerId) return;
        double delta = args.GetCurrentPoint(WorkspacePanes).Position.X - branchDragStartX;
        if (branchDragWidth == null && Math.Abs(delta) < 1) return;
        branchDragWidth = Math.Max(Project.MinBranchDrawerWidth, Math.Round(branchDragStartWidth + delta));
        ApplyBranchDrawerWidth();
        args.Handled = true;
    }

    private void BranchSplitterReleased(object sender, PointerRoutedEventArgs args)
    {
        if (branchDragPointer != args.Pointer.PointerId) return;
        double width = BranchDrawerColumn.Width.Value;
        if (branchDragWidth != null && width != branchDragStartWidth && CurrentHistoryProject is Project project)
        {
            project.BranchDrawerWidth = width;
            Save();
        }
        CancelBranchDrag();
        args.Handled = true;
    }

    private void BranchSplitterCanceled(object sender, PointerRoutedEventArgs args)
    {
        if (branchDragPointer == args.Pointer.PointerId) CancelBranchDrag();
    }

    private void CancelBranchDrag()
    {
        if (branchDragPointer == null) return;
        branchDragPointer = null;
        branchDragWidth = null;
        BranchSplitter.ReleasePointerCaptures();
        UpdateBranchGrip();
        ApplyBranchDrawerWidth();
    }

    private void BranchSplitterDoubleTapped(object sender, DoubleTappedRoutedEventArgs args)
    {
        CancelBranchDrag();
        if (CurrentHistoryProject is Project project)
        {
            project.BranchDrawerWidth = null;
            Save();
            ApplyBranchDrawerWidth();
        }
        args.Handled = true;
    }
}
