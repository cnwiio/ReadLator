using System;
using System.ComponentModel;
using Avalonia.Controls;
using NovelTranslator.App.ViewModels;

namespace NovelTranslator.App.Views;

public partial class SummaryWorkspaceView : UserControl
{
    private MainViewModel? _subscribedViewModel;

    public SummaryWorkspaceView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += (_, _) => SyncSplitGridWidths();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_subscribedViewModel != null)
        {
            _subscribedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _subscribedViewModel = null;
        }

        if (DataContext is MainViewModel vm)
        {
            _subscribedViewModel = vm;
            vm.PropertyChanged += OnViewModelPropertyChanged;
            SyncSplitGridWidths();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.IsOriginalPaneVisible) or nameof(MainViewModel.IsTranslatedPaneVisible))
        {
            SyncSplitGridWidths();
        }
    }

    private void SyncSplitGridWidths()
    {
        if (DataContext is not MainViewModel vm || SummarySplitGrid == null || SummarySplitGrid.ColumnDefinitions.Count < 3)
        {
            return;
        }

        SummarySplitGrid.ColumnDefinitions[0].Width = vm.OriginalColumnWidth;
        SummarySplitGrid.ColumnDefinitions[1].Width = vm.SplitterColumnWidth;
        SummarySplitGrid.ColumnDefinitions[2].Width = vm.TranslatedColumnWidth;
    }
}
