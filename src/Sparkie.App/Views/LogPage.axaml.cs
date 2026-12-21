using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Sparkie.App.ViewModels;

namespace Sparkie.App.Views;

public partial class LogPage : UserControl
{
    private const double BottomTolerance = 4.0;

    private LogPageViewModel? _viewModel;
    private ScrollViewer? _scrollViewer;
    private bool _isAutoScrolling;
    private int _copyVersion;

    public LogPage()
    {
        InitializeComponent();
        Entries.TemplateApplied += OnEntriesTemplateApplied;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachViewModel(DataContext as LogPageViewModel);
        AttachScrollViewer();
        if (_viewModel is { FollowLatest: true, HasVisibleLines: true })
        {
            ScrollToLatest();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DetachScrollViewer();
        AttachViewModel(null);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (this.IsAttachedToVisualTree())
        {
            AttachViewModel(DataContext as LogPageViewModel);
        }
    }

    private void AttachViewModel(LogPageViewModel? vm)
    {
        if (ReferenceEquals(_viewModel, vm))
        {
            return;
        }

        if (_viewModel is not null)
        {
            _viewModel.ScrollToLatestRequested -= OnScrollToLatestRequested;
        }

        _viewModel = vm;

        if (_viewModel is not null)
        {
            _viewModel.ScrollToLatestRequested += OnScrollToLatestRequested;
        }
    }

    private void OnEntriesTemplateApplied(object? sender, TemplateAppliedEventArgs e)
    {
        AttachScrollViewer();
        if (_viewModel is { FollowLatest: true, HasVisibleLines: true })
        {
            ScrollToLatest();
        }
    }

    private void AttachScrollViewer()
    {
        var viewer = Entries.Scroll as ScrollViewer
            ?? Entries.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (ReferenceEquals(_scrollViewer, viewer))
        {
            return;
        }

        DetachScrollViewer();
        _scrollViewer = viewer;
        if (_scrollViewer is not null)
        {
            _scrollViewer.PropertyChanged += OnScrollViewerPropertyChanged;
        }
    }

    private void DetachScrollViewer()
    {
        if (_scrollViewer is not null)
        {
            _scrollViewer.PropertyChanged -= OnScrollViewerPropertyChanged;
            _scrollViewer = null;
        }
    }

    private void OnScrollToLatestRequested() => ScrollToLatest();

    private void ScrollToLatest()
    {
        if (Entries.ItemCount == 0)
        {
            return;
        }

        AttachScrollViewer();
        _isAutoScrolling = true;
        try
        {
            Entries.ScrollIntoView(Entries.ItemCount - 1);
            _scrollViewer?.ScrollToEnd();
        }
        finally
        {
            _isAutoScrolling = false;
        }

        // Also scroll after layout passes finish measuring newly added rows.
        Dispatcher.UIThread.Post(() =>
        {
            if (!this.IsAttachedToVisualTree() || _viewModel is not { FollowLatest: true } || Entries.ItemCount == 0)
            {
                return;
            }

            AttachScrollViewer();
            _isAutoScrolling = true;
            try
            {
                Entries.ScrollIntoView(Entries.ItemCount - 1);
                _scrollViewer?.ScrollToEnd();
            }
            finally
            {
                _isAutoScrolling = false;
            }
        }, DispatcherPriority.Background);
    }

    private void OnScrollViewerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != ScrollViewer.OffsetProperty || _isAutoScrolling || _scrollViewer is null || _viewModel is null)
        {
            return;
        }

        var oldOffset = e.GetOldValue<Vector>();
        var newOffset = e.GetNewValue<Vector>();
        var deltaY = newOffset.Y - oldOffset.Y;
        if (Math.Abs(deltaY) < 0.5)
        {
            return;
        }

        var maxOffset = Math.Max(0, _scrollViewer.Extent.Height - _scrollViewer.Viewport.Height);
        var isAtBottom = maxOffset <= 1.0 || newOffset.Y >= maxOffset - BottomTolerance;

        if (deltaY < 0 && !isAtBottom && _viewModel.FollowLatest)
        {
            _viewModel.FollowLatest = false;
        }
        else if (deltaY > 0 && isAtBottom && !_viewModel.FollowLatest)
        {
            _viewModel.FollowLatest = true;
        }
    }

    private async void OnCopy(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not LogPageViewModel log || !log.HasVisibleLines || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
        {
            return;
        }

        var text = log.AllText();
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        try
        {
            await clipboard.SetTextAsync(text);
            var version = ++_copyVersion;
            CopyButton.Content = "Copied";
            await Task.Delay(1500);
            if (_copyVersion == version)
            {
                CopyButton.Content = "Copy";
            }
        }
        catch (Exception)
        {
            // Clipboard can be temporarily locked by another Windows process (CLIPBRD_E_CANT_OPEN).
            var version = ++_copyVersion;
            CopyButton.Content = "Copy failed";
            await Task.Delay(1500);
            if (_copyVersion == version)
            {
                CopyButton.Content = "Copy";
            }
        }
    }

    private async void OnCopySelectedRow(object? sender, RoutedEventArgs e)
    {
        await CopySelectedRowAsync();
    }

    private async void OnEntriesKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key != Key.C || !e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            return;
        }

        if (await CopySelectedRowAsync())
        {
            e.Handled = true;
        }
    }

    private async Task<bool> CopySelectedRowAsync()
    {
        if (Entries.SelectedItem is not LogLine line || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
        {
            return false;
        }

        try
        {
            await clipboard.SetTextAsync(line.ToString());
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
