using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using AIUsageChecker.Models;
using AIUsageChecker.Services;

namespace AIUsageChecker.ViewModels;

/// <summary>
/// 設定画面内の1行分（各AIモデルのON/OFFと優先度）
/// </summary>
public class RecommendationTargetItemViewModel : ViewModelBase
{
    private readonly RecommendationTargetConfig _config;
    private readonly Action _onChanged;
    private string _windowSummary;

    public RecommendationTargetItemViewModel(RecommendationTargetConfig config, Action onChanged)
    {
        _config = config;
        _windowSummary = RecommendationSettings.GetWindowSummary(config.Key);
        _onChanged = onChanged;
        SetPriorityCommand = new RelayCommand<string>(SetPriorityByName);
    }

    public RecommendationTargetKey Key => _config.Key;
    public string DisplayName => RecommendationSettings.GetDisplayName(_config.Key);

    /// <summary>「5h + 週次」のような枠の種類。同じAIでもプランによって違うため、取得した内容に合わせて変わる</summary>
    public string WindowSummary
    {
        get => _windowSummary;
        set => SetProperty(ref _windowSummary, value);
    }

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
    private readonly AiStartHookInstaller? _startHookInstaller;
    private IReadOnlyList<string> _startHookTools = [];
    private string _startHookProblem = "";
    private bool _isOpen;

    /// <param name="startHookInstaller">null なら、各AIツールの設定には触らない</param>
    public RecommendationSettingsViewModel(RecommendationSettings settings, Action onSettingsChanged, AiStartHookInstaller? startHookInstaller = null)
    {
        _settings = settings;
        _startHookInstaller = startHookInstaller;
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
        set
        {
            // 起動した後に、AIツールの追加や設定の変更をしていることがある。
            if (SetProperty(ref _isOpen, value) && value) ApplyStartHook();
        }
    }

    /// <summary>AIが動き始めた時に残量を取得するか。切り替えると、各AIツールの設定にもすぐ反映する。</summary>
    public bool IsStartHookEnabled
    {
        get => _settings.RefreshOnWorkStart ?? false;
        set
        {
            if (IsStartHookEnabled == value) return;
            _settings.RefreshOnWorkStart = value;
            ApplyStartHook();
            NotifyChanged();
        }
    }

    public string StartHookStatus
    {
        get
        {
            if (!IsStartHookEnabled || _startHookTools.Count == 0)
                return _startHookProblem.Length > 0 ? _startHookProblem : "各AIの設定に、作業の開始を知らせるフックを足します";
            string status = $"設定済み: {string.Join("・", _startHookTools)}";
            if (_startHookProblem.Length > 0) return $"{status}\n{_startHookProblem}";
            return _startHookTools.Contains("Codex") ? $"{status}\nCodexは、初回だけ /hooks で承認してください" : status;
        }
    }

    /// <summary>
    /// ON/OFFに合わせて、各AIツールの設定にフックを足す・取り除く。すでにそのとおりなら何も書き換えない。
    /// </summary>
    public void ApplyStartHook()
    {
        if (_startHookInstaller != null)
        {
            bool isInstalled = _startHookInstaller.GetInstalledTools().Count > 0;
            if (_settings.RefreshOnWorkStart == null && isInstalled)
            {
                // 選んだ記録がなくてもフックがあれば、以前ONにしたものとして引き継ぐ。
                _settings.RefreshOnWorkStart = true;
                NotifyChanged();
            }
            bool isEnabled = IsStartHookEnabled;
            var failed = isEnabled ? _startHookInstaller.Install() : isInstalled ? _startHookInstaller.Uninstall() : [];
            _startHookTools = _startHookInstaller.GetInstalledTools();
            _startHookProblem = failed.Count > 0
                ? $"{string.Join("・", failed)} は設定ファイルを{(isEnabled ? "変更" : "元に戻")}できませんでした"
                : isEnabled && _startHookTools.Count == 0 ? "対象のAIツールが見つかりません" : "";
        }
        OnPropertyChanged(nameof(IsStartHookEnabled));
        OnPropertyChanged(nameof(StartHookStatus));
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
        // RefreshOnWorkStart は、ほかのツールの設定まで変わらないようそのままにする。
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

    /// <summary>枠の種類の表示を、取得できた実際のプランに合わせる。取得できていないAIは変えない。</summary>
    public void UpdateWindowSummaries(IEnumerable<AiUsageItem> items)
    {
        foreach (var limits in items.Where(AiRecommendationService.IsItemEligible).SelectMany(AiRecommendationService.ExtractTargets))
        {
            string longTerm = limits.CycleDays >= 28.0 ? "月次" : "週次";
            var target = Targets.FirstOrDefault(x => x.Key == limits.TargetKey);
            if (target == null) continue;
            target.WindowSummary = limits.LongTermLimit == null ? "5hのみ"
                : limits.FiveHourLimit != null ? $"5h + {longTerm}"
                : limits.CycleDays >= 28.0 ? longTerm : $"{longTerm}のみ";
        }
    }

    private void NotifyChanged()
    {
        _onSettingsChanged();
    }
}
