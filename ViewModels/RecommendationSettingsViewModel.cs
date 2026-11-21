using System;
using System.Collections.ObjectModel;
using System.Linq;
using AIUsageChecker.Models;

namespace AIUsageChecker.ViewModels;

/// <summary>
/// 設定画面内の1行分（各AIモデルのON/OFFと優先度）
/// </summary>
public class RecommendationTargetItemViewModel : ViewModelBase
{
    private readonly RecommendationTargetConfig _config;
    private readonly Action _onChanged;

    public RecommendationTargetItemViewModel(RecommendationTargetConfig config, Action onChanged)
    {
        _config = config;
        _onChanged = onChanged;
        SetPriorityCommand = new RelayCommand<string>(SetPriorityByName);
    }

    public RecommendationTargetKey Key => _config.Key;
    public string DisplayName => RecommendationSettings.GetDisplayName(_config.Key);
    public string WindowSummary => RecommendationSettings.GetWindowSummary(_config.Key);

    public bool IsEnabled
    {
        get => _config.IsEnabled;
        set
        {
            if (_config.IsEnabled == value) return;
            _config.IsEnabled = value;
            OnPropertyChanged();
            _onChanged();
        }
    }

    public RecommendationPriority Priority
    {
        get => _config.Priority;
        set
        {
            if (_config.Priority == value) return;
            _config.Priority = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsHighPriority));
            OnPropertyChanged(nameof(IsMediumPriority));
            OnPropertyChanged(nameof(IsLowPriority));
            _onChanged();
        }
    }

    public bool IsHighPriority => Priority == RecommendationPriority.High;
    public bool IsMediumPriority => Priority == RecommendationPriority.Medium;
    public bool IsLowPriority => Priority == RecommendationPriority.Low;

    public RelayCommand<string> SetPriorityCommand { get; }

    private void SetPriorityByName(string? priorityName)
    {
        if (Enum.TryParse<RecommendationPriority>(priorityName, ignoreCase: true, out var parsed))
        {
            Priority = parsed;
        }
    }

    public void RefreshFromConfig()
    {
        OnPropertyChanged(nameof(IsEnabled));
        OnPropertyChanged(nameof(Priority));
        OnPropertyChanged(nameof(IsHighPriority));
        OnPropertyChanged(nameof(IsMediumPriority));
        OnPropertyChanged(nameof(IsLowPriority));
    }
}

/// <summary>
/// 最適AIおすすめ設定ポップアップ用 ViewModel
/// </summary>
public class RecommendationSettingsViewModel : ViewModelBase
{
    private readonly RecommendationSettings _settings;
    private readonly Action _onSettingsChanged;
    private bool _isOpen;

    public RecommendationSettingsViewModel(RecommendationSettings settings, Action onSettingsChanged)
    {
        _settings = settings;
        _settings.EnsureDefaults();
        _onSettingsChanged = onSettingsChanged;

        Targets = new ObservableCollection<RecommendationTargetItemViewModel>(
            _settings.Targets.Select(t => new RecommendationTargetItemViewModel(t, NotifyChanged)));

        IncreaseFiveHourReserveCommand = new RelayCommand(() => FiveHourReservePercent = Math.Min(35, FiveHourReservePercent + 5));
        DecreaseFiveHourReserveCommand = new RelayCommand(() => FiveHourReservePercent = Math.Max(0, FiveHourReservePercent - 5));
        IncreaseWeeklyReserveCommand = new RelayCommand(() => WeeklyReservePercent = Math.Min(35, WeeklyReservePercent + 5));
        DecreaseWeeklyReserveCommand = new RelayCommand(() => WeeklyReservePercent = Math.Max(0, WeeklyReservePercent - 5));
        ResetDefaultsCommand = new RelayCommand(ResetDefaults);
        CloseCommand = new RelayCommand(() => IsOpen = false);
    }

    public ObservableCollection<RecommendationTargetItemViewModel> Targets { get; }

    public bool IsOpen
    {
        get => _isOpen;
        set => SetProperty(ref _isOpen, value);
    }

    public bool IsEnabled
    {
        get => _settings.IsEnabled;
        set
        {
            if (_settings.IsEnabled == value) return;
            _settings.IsEnabled = value;
            OnPropertyChanged();
            NotifyChanged();
        }
    }

    public int FiveHourReservePercent
    {
        get => _settings.FiveHourReservePercent;
        set
        {
            var clamped = Math.Clamp(value, 0, 50);
            if (_settings.FiveHourReservePercent == clamped) return;
            _settings.FiveHourReservePercent = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(FiveHourReserveDisplay));
            NotifyChanged();
        }
    }

    public string FiveHourReserveDisplay => $"{FiveHourReservePercent}%";

    public int WeeklyReservePercent
    {
        get => _settings.WeeklyReservePercent;
        set
        {
            var clamped = Math.Clamp(value, 0, 50);
            if (_settings.WeeklyReservePercent == clamped) return;
            _settings.WeeklyReservePercent = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(WeeklyReserveDisplay));
            NotifyChanged();
        }
    }

    public string WeeklyReserveDisplay => $"{WeeklyReservePercent}%";

    public RelayCommand IncreaseFiveHourReserveCommand { get; }
    public RelayCommand DecreaseFiveHourReserveCommand { get; }
    public RelayCommand IncreaseWeeklyReserveCommand { get; }
    public RelayCommand DecreaseWeeklyReserveCommand { get; }
    public RelayCommand ResetDefaultsCommand { get; }
    public RelayCommand CloseCommand { get; }

    private void ResetDefaults()
    {
        _settings.IsEnabled = true;
        _settings.FiveHourReservePercent = 15;
        _settings.WeeklyReservePercent = 10;

        var defaults = RecommendationSettings.CreateDefaultTargets();
        for (int i = 0; i < _settings.Targets.Count && i < defaults.Count; i++)
        {
            _settings.Targets[i].IsEnabled = defaults[i].IsEnabled;
            _settings.Targets[i].Priority = defaults[i].Priority;
        }

        OnPropertyChanged(nameof(IsEnabled));
        OnPropertyChanged(nameof(FiveHourReservePercent));
        OnPropertyChanged(nameof(FiveHourReserveDisplay));
        OnPropertyChanged(nameof(WeeklyReservePercent));
        OnPropertyChanged(nameof(WeeklyReserveDisplay));
        foreach (var vm in Targets)
        {
            vm.RefreshFromConfig();
        }

        NotifyChanged();
    }

    private void NotifyChanged()
    {
        _onSettingsChanged();
    }
}
