using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using NovelTranslator.App.ViewModels;
using NovelTranslator.Core.Models;

namespace NovelTranslator.App.Views;

public partial class GlossaryWindow : Window
{
    private GlossaryViewModel? ViewModel => DataContext as GlossaryViewModel;
    private bool _isSyncingSelection;

    public GlossaryWindow()
    {
        InitializeComponent();
        GlossaryDataGrid.SelectionChanged += OnGlossarySelectionChanged;
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
    }

    public GlossaryWindow(GlossaryViewModel viewModel) : this()
    {
        DataContext = viewModel;
        viewModel.RequestClose = Close;
        viewModel.RequestConfirmDialog = msg => MainWindow.ShowConfirmDialogAsync(this, msg);
        viewModel.RequestClearGridSelection = () =>
        {
            _isSyncingSelection = true;
            try
            {
                GlossaryDataGrid.SelectedItems.Clear();
                GlossaryDataGrid.SelectedItem = null;
            }
            finally
            {
                _isSyncingSelection = false;
            }
        };
        Loaded += OnWindowLoaded;
    }

    private async void OnWindowLoaded(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not GlossaryViewModel viewModel) return;
        try
        {
            await viewModel.LoadEntriesAsync();
        }
        catch (Exception ex)
        {
            App.LogUnhandledException("GlossaryWindow.Loaded", ex);
            viewModel.StatusMessage = $"โหลดคำศัพท์ไม่สำเร็จ · {ex.Message}";
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        Loaded -= OnWindowLoaded;
        GlossaryDataGrid.SelectionChanged -= OnGlossarySelectionChanged;
        RemoveHandler(KeyDownEvent, OnWindowKeyDown);
        if (DataContext is GlossaryViewModel vm)
        {
            vm.RequestClose = null;
            vm.RequestConfirmDialog = null;
            vm.RequestClearGridSelection = null;
        }
        base.OnClosed(e);
    }

    private void OnGlossarySelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ViewModel == null || _isSyncingSelection) return;
        var selected = GlossaryDataGrid.SelectedItems?.OfType<GlossaryEntry>().ToList() ?? new List<GlossaryEntry>();
        ViewModel.SetSelectedEntries(selected);
    }

    private async void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
            return;
        }

        if (ViewModel == null) return;
        if (GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox)
        {
            return;
        }

        if (e.Key == Key.A && e.KeyModifiers == KeyModifiers.Control)
        {
            _isSyncingSelection = true;
            try
            {
                GlossaryDataGrid.SelectAll();
            }
            finally
            {
                _isSyncingSelection = false;
            }
            ViewModel.SetSelectedEntries(ViewModel.Entries.ToList());
            e.Handled = true;
        }
        else if (e.Key == Key.Delete && ViewModel.CanDeleteSelected)
        {
            e.Handled = true;
            try
            {
                await ViewModel.DeleteEntryAsync();
            }
            catch (Exception ex)
            {
                App.LogUnhandledException("GlossaryWindow.DeleteKey", ex);
                ViewModel.StatusMessage = $"ลบคำศัพท์ไม่สำเร็จ · {ex.Message}";
            }
        }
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

    private async void OnImportCsvClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel == null) return;
        try
        {
            var topLevel = GetTopLevel(this);
            if (topLevel == null) return;

            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "เลือกไฟล์ CSV สำหรับนำเข้า Glossary",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("CSV Files") { Patterns = new[] { "*.csv" } }
                }
            });

            if (files.Count > 0)
            {
                using var file = files[0];
                string? path = file.TryGetLocalPath();
                if (!string.IsNullOrWhiteSpace(path))
                {
                    await ViewModel.ImportCsvAsync(path);
                }
            }
        }
        catch (Exception ex)
        {
            App.LogUnhandledException("GlossaryWindow.ImportCsv", ex);
            ViewModel.StatusMessage = $"นำเข้า CSV ไม่สำเร็จ · {ex.Message}";
        }
    }

    private async void OnExportCsvClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel == null) return;
        try
        {
            var topLevel = GetTopLevel(this);
            if (topLevel == null) return;

            using var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "บันทึกไฟล์ Glossary CSV",
                DefaultExtension = "csv",
                SuggestedFileName = "glossary.csv",
                FileTypeChoices = new[]
                {
                    new FilePickerFileType("CSV Files") { Patterns = new[] { "*.csv" } }
                }
            });

            if (file != null)
            {
                string? path = file.TryGetLocalPath();
                if (!string.IsNullOrWhiteSpace(path))
                {
                    await ViewModel.ExportCsvAsync(path);
                }
            }
        }
        catch (Exception ex)
        {
            App.LogUnhandledException("GlossaryWindow.ExportCsv", ex);
            ViewModel.StatusMessage = $"ส่งออก CSV ไม่สำเร็จ · {ex.Message}";
        }
    }
}
