using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DogeDebugger.Core.Search;
using DogeDebugger.UI.ViewModels.Panels;

namespace DogeDebugger.UI.Views.Panels;

public partial class MemorySearchView
{
    private MemorySearchViewModel? _resultModel;
    private void ObserveResultViewport()
    {
        var current = IsLoaded && IsVisible ? DataContext as MemorySearchViewModel : null;
        if (ReferenceEquals(current, _resultModel)) return;
        _resultModel?.UnregisterResultViewport(this); _resultModel = current;
        current?.RegisterResultViewport(this, VisibleResultRows);
    }
    private IReadOnlyList<MemoryValueMatch> VisibleResultRows()
    {
        List<MemoryValueMatch> rows = [];
        if (!IsLoaded || !IsVisible || ResultsGrid.ActualHeight <= 0) return rows;
        void Visit(DependencyObject element)
        {
            if (element is DataGridRow container)
            {
                if (container.IsVisible && container.Item is MemoryValueMatch value)
                {
                    var bounds = container.TransformToAncestor(ResultsGrid).TransformBounds(new Rect(container.RenderSize));
                    if (bounds.Bottom > ResultsGrid.ColumnHeaderHeight && bounds.Top < ResultsGrid.ActualHeight) rows.Add(value);
                }
                return;
            }
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++) Visit(VisualTreeHelper.GetChild(element, i));
        }
        Visit(ResultsGrid); return rows;
    }
    private void OnResultViewportScroll(object sender, ScrollChangedEventArgs args)
    {
        if (args.VerticalChange != 0 || args.ViewportHeightChange != 0)
            _resultModel?.ResultViewportChanged(this);
    }
}
