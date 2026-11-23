using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using NovelTranslator.App.ViewModels;

namespace NovelTranslator.App.Views;

public partial class SearchReplaceWindow : Window
{
    public SearchReplaceWindow()
    {
        InitializeComponent();
        KeyDown += OnWindowKeyDown;
    }

    public SearchReplaceWindow(SearchReplaceViewModel viewModel) : this()
    {
        DataContext = viewModel;
        viewModel.RequestClose = Close;
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        KeyDown -= OnWindowKeyDown;
        if (DataContext is SearchReplaceViewModel vm)
        {
            vm.RequestClose = null;
            vm.OnReplaceCompleted = null;
        }
        base.OnClosed(e);
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnCloseClicked(object? sender, RoutedEventArgs e)
    {
        Close();
    }
}
