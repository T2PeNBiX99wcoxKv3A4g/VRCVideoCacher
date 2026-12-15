using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VRCVideoCacher.ViewModels;

namespace VRCVideoCacher.Views;

public partial class LogViewerView : UserControl
{
    private ScrollViewer? _scrollViewer;
    private LogViewerViewModel? _viewModel;
    private int _scrollScheduled;

    public LogViewerView()
    {
        InitializeComponent();

        // Subscribe to collection changes for auto-scroll
        DataContextChanged += (_, _) =>
        {
            if (_viewModel != null)
                _viewModel.FilteredLogEntries.CollectionChanged -= OnLogEntriesChanged;
            _viewModel = DataContext as LogViewerViewModel;
            if (_viewModel != null)
                _viewModel.FilteredLogEntries.CollectionChanged += OnLogEntriesChanged;
        };

        Loaded += (_, _) =>
        {
            _scrollViewer ??= LogListBox.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();

            if (DataContext is LogViewerViewModel { AutoScroll: true })
                ScrollToBottomDeferred();
        };
    }

    private void OnLogEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (DataContext is LogViewerViewModel { AutoScroll: true } && e.Action == NotifyCollectionChangedAction.Add)
            ScrollToBottomDeferred();
    }

    private void ScrollToBottomButton(object? sender, RoutedEventArgs e) => ScrollToBottomDeferred();

    private void ScrollToBottomDeferred()
    {
        // Coalesce bursts of log lines into a single scroll pass.
        if (Interlocked.Exchange(ref _scrollScheduled, 1) != 0)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _scrollScheduled, 0);
            ScrollToBottom();
        }, DispatcherPriority.Render);
    }

    private void ScrollToBottom()
    {
        if (_scrollViewer == null) return;
        var maxOffset = Math.Max(0, _scrollViewer.Extent.Height - _scrollViewer.Viewport.Height);
        _scrollViewer.Offset = new(_scrollViewer.Offset.X, maxOffset);
    }
}