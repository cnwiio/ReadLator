using System;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NovelTranslator.Core.Models;

namespace NovelTranslator.App.ViewModels;

public partial class ParagraphPairViewModel : ObservableObject
{
    [ObservableProperty]
    private int _index;

    [ObservableProperty]
    private string _sourceText = string.Empty;

    [ObservableProperty]
    private string _translatedText = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RetranslateCommand))]
    private bool _isRetranslating;

    public ObservableCollection<GlossaryEntry> MatchedGlossary { get; } = new();

    public Func<ParagraphPairViewModel, Task>? OnRetranslateRequested { get; set; }
    public Action<ParagraphPairViewModel>? OnContentChanged { get; set; }
    public Action<ParagraphPairViewModel, bool>? OnContentFieldChanged { get; set; }

    partial void OnSourceTextChanged(string value)
    {
        OnContentFieldChanged?.Invoke(this, true);
        OnContentChanged?.Invoke(this);
    }

    partial void OnTranslatedTextChanged(string value)
    {
        OnContentFieldChanged?.Invoke(this, false);
        OnContentChanged?.Invoke(this);
    }

    private bool CanRetranslate() => !IsRetranslating;

    [RelayCommand(CanExecute = nameof(CanRetranslate))]
    public async Task RetranslateAsync()
    {
        if (IsRetranslating || OnRetranslateRequested == null) return;
        IsRetranslating = true;
        try
        {
            await OnRetranslateRequested.Invoke(this);
        }
        finally
        {
            IsRetranslating = false;
        }
    }
}
