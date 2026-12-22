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
            NotifyPriorityFlags();
            _onChanged();
        }
    }

    public bool IsHighPriority => Priority == RecommendationPriority.High;
    public bool IsMediumHighPriority => Priority == RecommendationPriority.MediumHigh;
    public bool IsMediumPriority => Priority == RecommendationPriority.Medium;
    public bool IsMediumLowPriority => Priority == RecommendationPriority.MediumLow;
    public bool IsLowPriority => Priority == RecommendationPriority.Low;

    private void NotifyPriorityFlags()
    {
        OnPropertyChanged(nameof(IsHighPriority));
        OnPropertyChanged(nameof(IsMediumHighPriority));
        OnPropertyChanged(nameof(IsMediumPriority));
        OnPropertyChanged(nameof(IsMediumLowPriority));
        OnPropertyChanged(nameof(IsLowPriority));
    }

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
        NotifyPriorityFlags();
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
        SetPriorityWeightCommand = new RelayCommand<string>(name =>
        {
            if (Enum.TryParse<RecommendationPriorityWeight>(name, ignoreCase: true, out var parsed))
            {
                PriorityWeight = parsed;
            }
        });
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

    public bool ShowSpeedMeter
    {
        get => _settings.ShowSpeedMeter;
        set
        {
            if (_settings.ShowSpeedMeter == value) return;
            _settings.ShowSpeedMeter = value;
            OnPropertyChanged();
            NotifyChanged();
        }
    }

    public RecommendationPriorityWeight PriorityWeight
    {
        get => _settings.PriorityWeight;
        set
        {
            if (_settings.PriorityWeight == value) return;
            _settings.PriorityWeight = value;
            NotifyPriorityWeightChanged();
            NotifyChanged();
        }
    }

    public bool IsStrongPriorityWeight => PriorityWeight == RecommendationPriorityWeight.Strong;
    public bool IsMildPriorityWeight => PriorityWeight == RecommendationPriorityWeight.Mild;

    public string PriorityWeightDescription => PriorityWeight == RecommendationPriorityWeight.Mild
        ? "リセット日の近さも同じくらい考慮し満遍なく使う"
        : "高いAIから使い、使い過ぎた時だけ次へ交代";

    public RelayCommand<string> SetPriorityWeightCommand { get; }

    private void NotifyPriorityWeightChanged()
    {
        OnPropertyChanged(nameof(PriorityWeight));
        OnPropertyChanged(nameof(IsStrongPriorityWeight));
        OnPropertyChanged(nameof(IsMildPriorityWeight));
        OnPropertyChanged(nameof(PriorityWeightDescription));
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
        _settings.ShowSpeedMeter = true;
        _settings.PriorityWeight = RecommendationPriorityWeight.Strong;
        _settings.FiveHourReservePercent = 15;
        _settings.WeeklyReservePercent = 10;

        var defaults = RecommendationSettings.CreateDefaultTargets();
        for (int i = 0; i < _settings.Targets.Count && i < defaults.Count; i++)
        {
            _settings.Targets[i].IsEnabled = defaults[i].IsEnabled;
            _settings.Targets[i].Priority = defaults[i].Priority;
        }

        OnPropertyChanged(nameof(IsEnabled));
        OnPropertyChanged(nameof(ShowSpeedMeter));
        NotifyPriorityWeightChanged();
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
