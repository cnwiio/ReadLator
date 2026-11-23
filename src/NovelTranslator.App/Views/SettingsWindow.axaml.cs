using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using NovelTranslator.App.ViewModels;

namespace NovelTranslator.App.Views;

public sealed class NumericDecimalConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value switch
        {
            decimal m => (decimal?)m,
            int i => (decimal?)i,
            float f when float.IsFinite(f) => (decimal?)System.Convert.ToDecimal(f),
            double d when double.IsFinite(d) => (decimal?)System.Convert.ToDecimal(d),
            _ => (decimal?)0m
        };
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not decimal dec)
        {
            return BindingOperations.DoNothing;
        }

        if (targetType == typeof(int) || targetType == typeof(int?))
        {
            return (int)Math.Round(dec);
        }
        if (targetType == typeof(float) || targetType == typeof(float?))
        {
            return (float)dec;
        }
        if (targetType == typeof(double) || targetType == typeof(double?))
        {
            return (double)dec;
        }
        return dec;
    }
}

public partial class SettingsWindow : Window
{
    private SettingsViewModel? ViewModel => DataContext as SettingsViewModel;

    public SettingsWindow()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnWindowPointerPressed, RoutingStrategies.Tunnel);
    }

    public SettingsWindow(SettingsViewModel viewModel) : this()
    {
        DataContext = viewModel;
        viewModel.RequestClose = Close;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        ApplyCategoryTemplate(viewModel.SelectedCategoryIndex);
    }

    private void OnWindowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        App.HandleOutsideTextBoxPointerPressed(this, e);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.SelectedCategoryIndex) && ViewModel != null)
        {
            ApplyCategoryTemplate(ViewModel.SelectedCategoryIndex);
        }
    }

    private void ApplyCategoryTemplate(int categoryIndex)
    {
        if (CategoryContentHost == null) return;
        string key = $"CategoryTemplate{Math.Clamp(categoryIndex, 0, 3)}";
        if (this.TryFindResource(key, out var res) && res is IDataTemplate template)
        {
            CategoryContentHost.ContentTemplate = template;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        RemoveHandler(KeyDownEvent, OnWindowKeyDown);
        RemoveHandler(PointerPressedEvent, OnWindowPointerPressed);
        if (ViewModel != null)
        {
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            ViewModel.CancelPendingModelRefresh();
            ViewModel.RequestClose = null;
        }
        base.OnClosed(e);
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (ViewModel == null) return;

        if (string.IsNullOrEmpty(ViewModel.RecordingAction))
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
            else if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None &&
                     GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox focused &&
                     !focused.AcceptsReturn)
            {
                // หาก Dropdown ของ ComboBox กำลังเปิดอยู่ ให้ตัว ComboBox รับ Enter เพื่อยืนยันรายการก่อน
                var openCombo = focused.GetVisualAncestors().OfType<ComboBox>().FirstOrDefault(c => c.IsDropDownOpen);
                if (openCombo != null)
                {
                    return;
                }

                App.DeselectAndUnfocusTextBox(this, focused);
                ViewModel.CommitTypedModelNames();
                e.Handled = true;
            }
            return;
        }

        // หากกด Escape ให้ยกเลิกการบันทึก
        if (e.Key == Key.Escape)
        {
            ViewModel.RecordingAction = null;
            e.Handled = true;
            return;
        }

        // ข้ามหากกดเฉพาะปุ่ม Modifier เดี่ยวๆ (Ctrl, Alt, Shift, Meta)
        if (IsModifierKey(e.Key))
        {
            return;
        }

        string gestureStr = BuildKeyGestureString(e.KeyModifiers, e.Key);
        if (!string.IsNullOrEmpty(gestureStr))
        {
            ViewModel.SetShortcut(ViewModel.RecordingAction, gestureStr);
            e.Handled = true;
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

    private static bool IsModifierKey(Key key)
    {
        return key is Key.LeftCtrl or Key.RightCtrl
                   or Key.LeftAlt or Key.RightAlt
                   or Key.LeftShift or Key.RightShift
                   or Key.LWin or Key.RWin;
    }

    internal static string BuildKeyGestureString(KeyModifiers modifiers, Key key)
    {
        bool hasModifier = (modifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift)) != 0;
        bool isFunctionKey = key is >= Key.F1 and <= Key.F12;
        if (!hasModifier && !isFunctionKey)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        if ((modifiers & KeyModifiers.Control) != 0) sb.Append("Ctrl+");
        if ((modifiers & KeyModifiers.Alt) != 0) sb.Append("Alt+");
        if ((modifiers & KeyModifiers.Shift) != 0) sb.Append("Shift+");

        string keyName = FormatKeyName(key);
        if (string.IsNullOrEmpty(keyName)) return string.Empty;

        sb.Append(keyName);
        return sb.ToString();
    }

    private static string FormatKeyName(Key key)
    {
        return key switch
        {
            Key.Return => "Enter",
            Key.Back => "Backspace",
            Key.D0 => "0",
            Key.D1 => "1",
            Key.D2 => "2",
            Key.D3 => "3",
            Key.D4 => "4",
            Key.D5 => "5",
            Key.D6 => "6",
            Key.D7 => "7",
            Key.D8 => "8",
            Key.D9 => "9",
            _ => key.ToString()
        };
    }

    private void OnCancelClicked(object? sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OnModelComboBoxLostFocus(object? sender, RoutedEventArgs e)
    {
        ViewModel?.CommitTypedModelNames();
    }

    private async void OnUploadFontClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel == null) return;
        try
        {
            var topLevel = GetTopLevel(this);
            if (topLevel == null) return;

            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "เลือกไฟล์ฟอนต์ (.ttf หรือ .otf)",
                AllowMultiple = true,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("Font Files") { Patterns = new[] { "*.ttf", "*.otf" } }
                }
            });

            var paths = new List<string>();
            foreach (var file in files)
            {
                try
                {
                    string? path = file.TryGetLocalPath();
                    if (!string.IsNullOrWhiteSpace(path))
                    {
                        paths.Add(path);
                    }
                }
                finally
                {
                    file.Dispose();
                }
            }

            if (paths.Count > 0)
            {
                await ViewModel.AddCustomFontsFromFilesAsync(paths);
            }
        }
        catch (Exception ex)
        {
            App.LogUnhandledException("SettingsWindow.UploadFont", ex);
        }
    }
}
