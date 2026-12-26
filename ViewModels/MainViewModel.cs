using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Threading;
using AIUsageChecker.Models;
using AIUsageChecker.Services;

namespace AIUsageChecker.ViewModels;

public class MainViewModel : ViewModelBase
{
    private static readonly TimeSpan CliStatusRefreshInterval = TimeSpan.FromHours(6);
    // 取得が必要なAIがあるかを確認する間隔。確認だけなら通信もプロセス起動もしない。
    private static readonly TimeSpan RefreshCheckInterval = TimeSpan.FromSeconds(30);
    // 全AIのメーターが一斉に動き出すよう、起動画面は応答の遅いAntigravity (実測3.7～5.8秒) も待ってから閉じる。
    // 不調なAIがあっても、この時間で閉じて届いた分から見せる。
    private static readonly TimeSpan StartupOverlayLimit = TimeSpan.FromSeconds(8);

    private readonly CliManagerService _cliManager;
    private readonly UsageFetcherService _usageFetcher;
    private readonly SettingsService _settingsService;
    private readonly UsageHistoryService _usageHistory;
    private readonly UsageRefreshPlanner _refreshPlanner;
    private readonly DispatcherTimer _autoRefreshTimer;
    private readonly AiStartSignalListener _startSignalListener;

    /// <summary>サイド表示に載せる上段カードの最大件数</summary>
    public const int DockedItemCount = 3;

    private AppSettings _settings;
    private ObservableCollection<AiUsageItem> _items = new();
    private readonly ObservableCollection<AiUsageItem> _dockedItems = new();
    private AiUsageItem? _selectedItem;
    private bool _isDetailOpen;
    private bool _isAlwaysOnTop = true;
    private bool _isDocked;
    private bool _isRefreshing;
    private bool _isItemOperationRunning;
    private string _statusText = "準備完了";
    private readonly List<LogEntry> _allLogEntries = new();
    private ObservableCollection<LogEntry> _consoleLogs = new();
    private bool _isShowAllLogs;
    private int _visibleErrorCount;
    private bool _isStartupLoading = true;
    private DateTime _lastCliStatusRefreshUtc = DateTime.MinValue;
    private RecommendationSummary _recommendationSummary = new();
    private AiUsageItem? _recommendedItem;

    public bool IsStartupLoading
    {
        get => _isStartupLoading;
        set => SetProperty(ref _isStartupLoading, value);
    }

    public ObservableCollection<AiUsageItem> Items
    {
        get => _items;
        set
        {
            if (ReferenceEquals(_items, value)) return;
            _items.CollectionChanged -= Items_CollectionChanged;
            if (SetProperty(ref _items, value))
            {
                _items.CollectionChanged += Items_CollectionChanged;
                SyncDockedItems();
            }
        }
    }

    /// <summary>メイン画面の上段に並ぶ主要3件。ドラッグやボタンで並べ替えると自動追従する。</summary>
    public ObservableCollection<AiUsageItem> DockedItems => _dockedItems;

    private void Items_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        SyncDockedItems(_items, _dockedItems);
    }

    private void SyncDockedItems() => SyncDockedItems(_items, _dockedItems);

    internal static void SyncDockedItems(IEnumerable<AiUsageItem> source, ObservableCollection<AiUsageItem> target)
    {
        var desired = source.Take(DockedItemCount).ToList();
        if (target.SequenceEqual(desired)) return;

        target.Clear();
        foreach (var item in desired)
        {
            target.Add(item);
        }
    }

    public AiUsageItem? SelectedItem
    {
        get => _selectedItem;
        set
        {
            if (SetProperty(ref _selectedItem, value))
            {
                UpdateVisibleLogs();
            }
        }
    }

    public bool IsShowAllLogs
    {
        get => _isShowAllLogs;
        set
        {
            if (SetProperty(ref _isShowAllLogs, value))
            {
                UpdateVisibleLogs();
            }
        }
    }

    public bool IsDetailOpen
    {
        get => _isDetailOpen;
        set
        {
            if (SetProperty(ref _isDetailOpen, value))
            {
                if (value)
                {
                    _isShowAllLogs = false;
                    OnPropertyChanged(nameof(IsShowAllLogs));
                    UpdateVisibleLogs();
                }
            }
        }
    }

    public bool IsAlwaysOnTop
    {
        get => _isAlwaysOnTop;
        set => SetProperty(ref _isAlwaysOnTop, value);
    }

    public bool IsDocked
    {
        get => _isDocked;
        set => SetProperty(ref _isDocked, value);
    }

    public bool IsRefreshing
    {
        get => _isRefreshing;
        set => SetProperty(ref _isRefreshing, value);
    }

    public AppSettings Settings => _settings;
    public CliUpdateNotificationViewModel CliUpdates { get; }
    public RecommendationSettingsViewModel RecommendationSettingsVm { get; }

    public RecommendationSummary RecommendationSummary
    {
        get => _recommendationSummary;
        private set
        {
            if (SetProperty(ref _recommendationSummary, value))
            {
                OnPropertyChanged(nameof(IsRecommendationEnabled));
                OnPropertyChanged(nameof(RecommendationToggleMenuHeader));
                OnPropertyChanged(nameof(HasRecommendation));
                OnPropertyChanged(nameof(RecommendedHeadline));
                OnPropertyChanged(nameof(RecommendedReason));
                OnPropertyChanged(nameof(RecommendedRunnerUpText));
                OnPropertyChanged(nameof(RecommendedCardTitle));
                OnPropertyChanged(nameof(RecommendedSubBadge));
                OnPropertyChanged(nameof(HasRecommendedSubBadge));
                OnPropertyChanged(nameof(RecommendedQuotaSummary));
                OnPropertyChanged(nameof(RecommendedStatusNote));
                OnPropertyChanged(nameof(RecommendedNextCandidatesText));
                OnPropertyChanged(nameof(RecommendedCardToolTip));
                OnPropertyChanged(nameof(RecommendedQuotas));
                OnPropertyChanged(nameof(RecommendedStatusReason));
                OnPropertyChanged(nameof(RecommendedResetNote));
                OnPropertyChanged(nameof(RecommendedNextCandidates));
                OnPropertyChanged(nameof(IsRecommendationDetailVisible));
            }
        }
    }

    public AiUsageItem? RecommendedItem
    {
        get => _recommendedItem;
        private set => SetProperty(ref _recommendedItem, value);
    }

    public bool IsRecommendationEnabled => _settings.Recommendation.IsEnabled;
    public string RecommendationToggleMenuHeader => IsRecommendationEnabled
        ? "おすすめモードをオフにする"
        : "おすすめモードをオンにする";
    public bool HasRecommendation => RecommendationSummary.HasRecommendation;
    public string RecommendedHeadline => RecommendationSummary.BannerHeadline;
    public string RecommendedReason => RecommendationSummary.BannerReason;
    public string RecommendedRunnerUpText => RecommendationSummary.RunnerUpText;
    public string RecommendedCardTitle => RecommendationSummary.TopCardTitle;
    public string RecommendedSubBadge => RecommendationSummary.TopSubBadge;
    public bool HasRecommendedSubBadge => !string.IsNullOrEmpty(RecommendationSummary.TopSubBadge);
    public string RecommendedQuotaSummary => RecommendationSummary.TopQuotaSummary;
    public string RecommendedStatusNote => RecommendationSummary.TopStatusNote;
    public IReadOnlyList<RecommendationQuota> RecommendedQuotas => RecommendationSummary.TopCandidate?.Quotas ?? [];
    public string RecommendedStatusReason => RecommendationSummary.TopCandidate?.StatusReason ?? "";
    public string RecommendedResetNote => RecommendationSummary.TopCandidate?.ResetNote ?? "";
    public IReadOnlyList<RecommendationNextCandidate> RecommendedNextCandidates => RecommendationSummary.NextCandidates;

    public bool IsSpeedMeterEnabled => _settings.Recommendation.ShowSpeedMeter;
    public string SpeedMeterToggleMenuHeader => IsSpeedMeterEnabled ? "ペースメーターを隠す" : "ペースメーターを表示する";
    /// <summary>メーター表示でカードが高い時だけ、おすすめパネルも広げて残量バーと次点を詳しく出す</summary>
    public bool IsRecommendationDetailVisible => IsSpeedMeterEnabled && HasRecommendation;
    public string RecommendedNextCandidatesText => RecommendationSummary.NextCandidatesText;
    public string RecommendedCardToolTip
    {
        get
        {
            const string hint = "クリックでおすすめAIの詳細を開く（Antigravityは該当枠へ自動切替）";
            return string.IsNullOrEmpty(RecommendationSummary.HandoffText) ? hint : $"{RecommendationSummary.HandoffText}\n\n{hint}";
        }
    }

    public void SaveDockedTop(double top)
    {
        _settings.DockedTop = top;
        _settingsService.SaveSettings(_settings);
    }

    public void SaveMonitorDeviceName(string deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName)) return;
        if (string.Equals(_settings.MonitorDeviceName, deviceName, StringComparison.OrdinalIgnoreCase)) return;

        _settings.MonitorDeviceName = deviceName;
        _settingsService.SaveSettings(_settings);
    }

    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    public ObservableCollection<LogEntry> ConsoleLogs
    {
        get => _consoleLogs;
        set => SetProperty(ref _consoleLogs, value);
    }

    public int VisibleErrorCount
    {
        get => _visibleErrorCount;
        private set => SetProperty(ref _visibleErrorCount, value);
    }

    // コマンド
    public RelayCommand RefreshAllCommand { get; }
    public RelayCommand ShowCliUpdateNotificationCommand { get; }
    public RelayCommand<AiUsageItem> SelectItemCommand { get; }
    public RelayCommand CloseDetailCommand { get; }
    public RelayCommand<AiUsageItem> InstallCliCommand { get; }
    public RelayCommand<AiUsageItem> LoginCliCommand { get; }
    public RelayCommand<AiUsageItem> UpdateCliCommand { get; }
    public RelayCommand<AiUsageItem> CheckCliCommand { get; }
    public RelayCommand<AiUsageItem> RefreshUsageCommand { get; }
    public RelayCommand<AiUsageItem> MoveLeftCommand { get; }
    public RelayCommand<AiUsageItem> MoveRightCommand { get; }
    public RelayCommand ToggleDockCommand { get; }
    public RelayCommand ToggleAlwaysOnTopCommand { get; }
    public RelayCommand ShowFilteredLogsCommand { get; }
    public RelayCommand ShowAllLogsCommand { get; }
    public RelayCommand ClearLogsCommand { get; }
    public RelayCommand OpenRecommendationSettingsCommand { get; }
    public RelayCommand CloseRecommendationSettingsCommand { get; }
    public RelayCommand ToggleRecommendationEnabledCommand { get; }
    public RelayCommand ToggleSpeedMeterCommand { get; }
    public RelayCommand FocusRecommendedItemCommand { get; }

    public MainViewModel()
    {
        _cliManager = new CliManagerService();
        _usageFetcher = new UsageFetcherService();
        _settingsService = new SettingsService();
        _usageHistory = new UsageHistoryService();

        _cliManager.LogOutputReceived += AddLog;
        _usageFetcher.LogOutputReceived += AddLog;

        _settings = _settingsService.LoadSettings();
        _settings.Recommendation ??= new RecommendationSettings();
        _settings.Recommendation.EnsureDefaults();
        _isAlwaysOnTop = _settings.IsAlwaysOnTop;
        _isDocked = false; // 起動時は常にメイン画面を表示

        CliUpdates = new CliUpdateNotificationViewModel(_settings,
            () => _settingsService.SaveSettings(_settings), item => _cliManager.UpdateCliAsync(item.CliInfo),
            () => !IsRefreshing && !_isItemOperationRunning, text => StatusText = text,
            // 利用量は更新の成否に影響しないため、結果を先に知らせてから裏でまとめて取得し直す。
            updated => _ = RefreshAsync(updated.Select(x => x.ServiceType).ToList(), isSilent: true, checkCliStatus: false));

        RecommendationSettingsVm = new RecommendationSettingsViewModel(_settings.Recommendation, () =>
        {
            _settingsService.SaveSettings(_settings);
            UpdateRecommendations();
            OnPropertyChanged(nameof(IsSpeedMeterEnabled));
            OnPropertyChanged(nameof(SpeedMeterToggleMenuHeader));
            OnPropertyChanged(nameof(IsRecommendationDetailVisible));
        }, new AiStartHookInstaller());

        // コマンド初期化
        RefreshAllCommand = new RelayCommand(async () => await RefreshAllAsync(),
            () => !IsRefreshing && !_isItemOperationRunning && !CliUpdates.IsUpdating);
        ShowCliUpdateNotificationCommand = new RelayCommand(() =>
        {
            CloseDetail();
            CliUpdates.ShowAgain(Items);
        }, () => !IsStartupLoading && !IsDocked && !IsRefreshing && !_isItemOperationRunning &&
            !CliUpdates.IsUpdating && CliUpdateNotificationViewModel.HasAvailableUpdates(Items));
        SelectItemCommand = new RelayCommand<AiUsageItem>(item =>
        {
            if (item != null)
            {
                OpenDetail(item);
            }
        });
        CloseDetailCommand = new RelayCommand(CloseDetail);
        InstallCliCommand = new RelayCommand<AiUsageItem>(async item =>
            await RunItemOperationAsync(item, async current =>
            {
                await _cliManager.InstallCliAsync(current.CliInfo);
                current.CliInfo.IsBusy = true;
                await FetchAndRecordUsageAsync(current);
            }), CanRunItemOperation);
        LoginCliCommand = new RelayCommand<AiUsageItem>(async item =>
            await RunItemOperationAsync(item, async current =>
            {
                // 起動成功と認証完了は別。認証後は詳細の再取得で最新の状態を確認する。
                await _cliManager.LoginCliAsync(current.CliInfo);
            }), CanRunItemOperation);
        UpdateCliCommand = new RelayCommand<AiUsageItem>(async item =>
            await RunItemOperationAsync(item, async current =>
            {
                await _cliManager.UpdateCliAsync(current.CliInfo);
                current.CliInfo.IsBusy = true;
                await FetchAndRecordUsageAsync(current);
            }), CanRunItemOperation);
        CheckCliCommand = new RelayCommand<AiUsageItem>(async item =>
            await RunItemOperationAsync(item, async current =>
            {
                await _cliManager.CheckCliStatusAsync(current.CliInfo);
                current.CliInfo.IsBusy = true;
                await FetchAndRecordUsageAsync(current);
            }), CanRunItemOperation);
        RefreshUsageCommand = new RelayCommand<AiUsageItem>(async item =>
            await RunItemOperationAsync(item, FetchAndRecordUsageAsync), CanRunItemOperation);

        MoveLeftCommand = new RelayCommand<AiUsageItem>(MoveItemLeft);
        MoveRightCommand = new RelayCommand<AiUsageItem>(MoveItemRight);

        ToggleDockCommand = new RelayCommand(() =>
        {
            IsDocked = !IsDocked;
        });

        ToggleAlwaysOnTopCommand = new RelayCommand(() =>
        {
            IsAlwaysOnTop = !IsAlwaysOnTop;
            _settings.IsAlwaysOnTop = IsAlwaysOnTop;
            _settingsService.SaveSettings(_settings);
        });

        ShowFilteredLogsCommand = new RelayCommand(() =>
        {
            IsShowAllLogs = false;
            UpdateVisibleLogs();
        });
        ShowAllLogsCommand = new RelayCommand(() =>
        {
            IsShowAllLogs = true;
            UpdateVisibleLogs();
        });
        ClearLogsCommand = new RelayCommand(ClearLogs);
        OpenRecommendationSettingsCommand = new RelayCommand(() =>
        {
            CloseDetail();
            RecommendationSettingsVm.IsOpen = true;
        });
        CloseRecommendationSettingsCommand = new RelayCommand(() => RecommendationSettingsVm.IsOpen = false);
        ToggleRecommendationEnabledCommand = new RelayCommand(() =>
        {
            RecommendationSettingsVm.IsEnabled = !RecommendationSettingsVm.IsEnabled;
        });
        ToggleSpeedMeterCommand = new RelayCommand(() =>
        {
            RecommendationSettingsVm.ShowSpeedMeter = !RecommendationSettingsVm.ShowSpeedMeter;
        });
        FocusRecommendedItemCommand = new RelayCommand(FocusRecommendedItem);

        // 自動更新 (既定5分間隔: 取得が必要なAIだけをバックグラウンドでサイレント更新)
        _refreshPlanner = new UsageRefreshPlanner(TimeSpan.FromMinutes(Math.Max(1, _settings.AutoRefreshMinutes)));
        _autoRefreshTimer = new DispatcherTimer { Interval = RefreshCheckInterval };
        _autoRefreshTimer.Tick += async (_, _) => await AutoRefreshAsync();
        _autoRefreshTimer.Start();
        var dispatcher = Dispatcher.CurrentDispatcher;
        _startSignalListener = new AiStartSignalListener(service => dispatcher.InvokeAsync(() => OnWorkStarted(service)));
        dispatcher.InvokeAsync(RecommendationSettingsVm.ApplyStartHook, DispatcherPriority.ApplicationIdle);

        // データの初期化
        InitializeItems();
    }

    public void OpenDetail(AiUsageItem item)
    {
        if (item == null) return;
        RecommendationSettingsVm.IsOpen = false;
        item.DismissGlow();
        SelectedItem = item;
        IsShowAllLogs = false; // 詳細を開くときはそのサービス専用ログを初期表示
        IsDetailOpen = true;
        UpdateVisibleLogs();
    }

    public void CloseDetail()
    {
        IsDetailOpen = false;
        SelectedItem = null;
    }

    public void UpdateRecommendations()
    {
        var now = DateTime.Now;
        var paces = _usageHistory.GetProfiles(now);
        UpdateSpeedMeters(paces, now);
        var summary = AiRecommendationService.EvaluateAndApply(Items, _settings.Recommendation, now,
            paces, RecommendationSummary.TopCandidate?.TargetKey);
        RecommendedItem = summary.TopCandidate != null
            ? Items.FirstOrDefault(x => x.ServiceType == summary.TopCandidate.ServiceType)
            : null;

        // Antigravityカードの表示枠 (Gemini / 外部) はおすすめ枠が変わっても自動では切り替えない。
        // 気づかないうちに外部表示になり、Geminiが回復したと誤認するのを防ぐため、切替はユーザー操作に限る。
        RecommendationSummary = summary;
        RecommendationSettingsVm.UpdateWindowSummaries(Items);
    }

    private void UpdateSpeedMeters(IReadOnlyDictionary<RecommendationTargetKey, UsagePaceProfile> paces, DateTime now)
    {
        foreach (var item in Items)
        {
            item.IsSpeedMeterEnabled = IsSpeedMeterEnabled;
            UsageSpeedMeter.Apply(item, paces, now);
        }
    }

    private void FocusRecommendedItem()
    {
        var top = RecommendationSummary.TopCandidate;
        if (top == null) return;

        var targetItem = Items.FirstOrDefault(x => x.ServiceType == top.ServiceType);
        if (targetItem == null) return;

        if (targetItem.ServiceType == AiServiceType.Gemini && top.AntigravityMode.HasValue)
        {
            targetItem.CardMode = top.AntigravityMode.Value;
        }
        OpenDetail(targetItem);
    }

    private void AddLog(string log)
    {
        var serviceType = DetectServiceType(log);
        var entry = new LogEntry(log, serviceType);

        App.Current?.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            _allLogEntries.Insert(0, entry);
            LogEntry? expiredEntry = null;
            if (_allLogEntries.Count > 500)
            {
                expiredEntry = _allLogEntries[^1];
                _allLogEntries.RemoveAt(_allLogEntries.Count - 1);
            }

            // 詳細画面が開いているときのみUIコレクションを更新（起動時や通常時のUI負荷を完全排除）
            if (IsDetailOpen)
            {
                if (expiredEntry != null)
                {
                    ConsoleLogs.Remove(expiredEntry);
                }
                if (ShouldDisplayLog(entry))
                {
                    ConsoleLogs.Insert(0, entry);
                    if (ConsoleLogs.Count > 200)
                    {
                        ConsoleLogs.RemoveAt(ConsoleLogs.Count - 1);
                    }
                }
                VisibleErrorCount = ConsoleLogs.Count(x => x.IsError);
            }
        });
    }

    private void ClearLogs()
    {
        App.Current?.Dispatcher.Invoke(() =>
        {
            if (IsShowAllLogs || SelectedItem == null)
            {
                _allLogEntries.Clear();
            }
            else
            {
                _allLogEntries.RemoveAll(x => x.ServiceType == SelectedItem.ServiceType);
            }
            UpdateVisibleLogs();
        });
    }

    private void UpdateVisibleLogs()
    {
        App.Current?.Dispatcher.Invoke(() =>
        {
            ConsoleLogs.Clear();
            var matching = _allLogEntries
                .Where(ShouldDisplayLog)
                .Take(200);

            foreach (var entry in matching)
            {
                ConsoleLogs.Add(entry);
            }

            VisibleErrorCount = ConsoleLogs.Count(x => x.IsError);
        });
    }

    private bool ShouldDisplayLog(LogEntry entry)
    {
        if (IsShowAllLogs) return true;
        if (SelectedItem == null) return true;
        return entry.ServiceType == SelectedItem.ServiceType;
    }

    private static AiServiceType? DetectServiceType(string log)
    {
        if (string.IsNullOrWhiteSpace(log)) return null;

        // 本文中のモデル名（エラー文やパスなど）ではなく、先頭の発信元タグだけを見る。
        var taggedLog = Regex.Replace(log.TrimStart(), @"^\[\d{2}:\d{2}:\d{2}\]\s*", "");
        if (!taggedLog.StartsWith('[')) return null;
        var tagEnd = taggedLog.IndexOf(']');
        if (tagEnd < 0) return null;
        var tag = taggedLog[1..tagEnd];

        if (tag.StartsWith("Antigravity", StringComparison.OrdinalIgnoreCase) ||
            tag.StartsWith("Gemini", StringComparison.OrdinalIgnoreCase) ||
            tag.Equals("agy", StringComparison.OrdinalIgnoreCase))
            return AiServiceType.Gemini;

        if (tag.StartsWith("Codex", StringComparison.OrdinalIgnoreCase) ||
            tag.StartsWith("GPT", StringComparison.OrdinalIgnoreCase))
            return AiServiceType.GPT;

        if (tag.StartsWith("Claude", StringComparison.OrdinalIgnoreCase))
            return AiServiceType.Claude;

        if (tag.StartsWith("Grok", StringComparison.OrdinalIgnoreCase))
            return AiServiceType.Grok;

        if (tag.StartsWith("Copilot", StringComparison.OrdinalIgnoreCase))
            return AiServiceType.Copilot;

        return null;
    }

    private void InitializeItems()
    {
        Items = InitialCatalogFactory.CreateInitialServices(_settings.DisplayOrder);
        foreach (var item in Items) item.IsSpeedMeterEnabled = IsSpeedMeterEnabled;

        // 起動時に非同期でCLI確認とUsage更新、完了後にローディング画面をフェードアウト
        _ = RunStartupFetchAsync();
    }

    private async Task RunStartupFetchAsync()
    {
        try
        {
            // 初回描画とアニメーションが最優先で滑らかに開始されるための微小待機 (150ms)
            await Task.Delay(150);
            await Task.WhenAny(RefreshAllAsync(isSilent: false), Task.Delay(StartupOverlayLimit));
        }
        finally
        {
            // インジケーターバーの優雅な余韻と美しいフェードアウトのためのウェイト (800ms)
            await Task.Delay(800);
            IsStartupLoading = false;
        }
    }

    private void OnWorkStarted(AiServiceType service)
    {
        var now = DateTime.Now;
        _refreshPlanner.MarkWorkStarted(service, now);
        // 起動時の取得と重なると、そちらが飛ばされて起動画面がデータのないまま閉じてしまう。
        if (IsStartupLoading) return;
        // 前回の取得から時間がたっていれば、確認タイマーを待たずに取得する。
        if (_refreshPlanner.GetDue([service], [], now).Count > 0) _ = AutoRefreshAsync();
    }

    private async Task AutoRefreshAsync()
    {
        if (DateTime.UtcNow - _lastCliStatusRefreshUtc >= CliStatusRefreshInterval)
        {
            await RefreshAllAsync(isSilent: true);
            return;
        }

        // 次に使う可能性が高いおすすめ上位は、使い始めをすぐ反映できるよう通常の間隔を保つ。
        var likelyNext = RecommendationSummary.RankedCandidates.Select(x => x.ServiceType).Distinct().Take(2).ToList();
        var due = _refreshPlanner.GetDue(Items.Select(x => x.ServiceType), likelyNext, DateTime.Now);
        if (due.Count > 0)
        {
            await RefreshAsync(due, isSilent: true, checkCliStatus: false);
            return;
        }
        // 取得しない間も経過時間とともにペースは下がるため、手元の記録だけで計算し直す (通信なし)。
        var now = DateTime.Now;
        UpdateSpeedMeters(_usageHistory.GetProfiles(now), now);
    }

    public Task RefreshAllAsync(bool isSilent = false, bool checkCliStatus = true) =>
        RefreshAsync(Items.Select(x => x.ServiceType).ToList(), isSilent, checkCliStatus);

    private async Task RefreshAsync(IReadOnlyCollection<AiServiceType> services, bool isSilent, bool checkCliStatus)
    {
        if (IsRefreshing || _isItemOperationRunning || CliUpdates.IsUpdating) return;
        IsRefreshing = true;
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();

        if (!isSilent)
        {
            StatusText = "利用状況を取得中...";
        }

        try
        {
            // 取得とCLI確認はスレッドプールで並列に行い、届いたAIからUIスレッドで順に反映する。
            var items = Items.Where(x => services.Contains(x.ServiceType)).ToList();
            var fetched = new HashSet<AiUsageItem>();
            var checkedClis = new Dictionary<AiUsageItem, CliInfo>();

            void ApplyArrived(AiUsageItem item)
            {
                // CLI確認だけ先に終わっても、認証切れなどの判定は利用量の応答で決まるため、そろうまで反映しない。
                if (!fetched.Contains(item)) return;
                if (checkedClis.Remove(item, out var cli)) item.CliInfo.CopyFrom(cli);
                _usageFetcher.ApplyUsage(item);
            }

            await Task.WhenAll(
                FetchUsagesAsync(items, item => { fetched.Add(item); ApplyArrived(item); }),
                checkCliStatus
                    ? CheckCliStatusesAsync(items, (item, cli) => { checkedClis[item] = cli; ApplyArrived(item); })
                    : Task.CompletedTask);

            UpdateRecommendations();
            StatusText = $"同期完了: {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex)
        {
            if (!isSilent)
            {
                StatusText = $"更新エラー: {ex.Message}";
            }
        }
        finally
        {
            IsRefreshing = false;
            CliUpdates.Refresh(Items);
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
    }

    private async Task FetchUsagesAsync(IReadOnlyList<AiUsageItem> items, Action<AiUsageItem> onFetched)
    {
        var services = items.Select(x => x.ServiceType).ToList();
        _refreshPlanner.MarkStarted(services, DateTime.Now);
        await foreach (var service in _usageFetcher.FetchEachAsync(services))
        {
            var item = items.First(x => x.ServiceType == service);
            onFetched(item);
            RecordUsage(item);
        }
        _ = _usageHistory.SaveAsync();
    }

    private async Task CheckCliStatusesAsync(IReadOnlyList<AiUsageItem> items, Action<AiUsageItem, CliInfo> onChecked)
    {
        _lastCliStatusRefreshUtc = DateTime.UtcNow;
        var tasks = items.Select(item => Task.Run(async () =>
        {
            var tempCli = new CliInfo
            {
                Name = item.CliInfo.Name,
                CommandName = item.CliInfo.CommandName,
                PackageName = item.CliInfo.PackageName,
                UsageCheckCommand = item.CliInfo.UsageCheckCommand,
                IsSubscribed = item.CliInfo.IsSubscribed
            };
            await _cliManager.CheckCliStatusAsync(tempCli);
            return (Item: item, Cli: tempCli);
        })).ToList();
        await foreach (var completed in Task.WhenEach(tasks))
        {
            var (item, cli) = await completed;
            onChecked(item, cli);
        }
    }

    private async Task FetchAndRecordUsageAsync(AiUsageItem item)
    {
        _refreshPlanner.MarkStarted([item.ServiceType], DateTime.Now);
        await _usageFetcher.FetchUsageAsync(item);
        RecordUsage(item);
        _ = _usageHistory.SaveAsync();
    }

    private void RecordUsage(AiUsageItem item)
    {
        var now = DateTime.Now;
        _refreshPlanner.MarkFetched(item, now);
        _usageHistory.Record(item, now);
        // 応答の遅いAIを待たず、届いたAIからペースメーターも表示する。
        UsageSpeedMeter.Apply(item, _usageHistory.GetProfiles(now), now);
    }

    private bool CanRunItemOperation(AiUsageItem? item) =>
        item != null && !IsRefreshing && !_isItemOperationRunning && !CliUpdates.IsUpdating && !item.CliInfo.IsBusy;

    private async Task RunItemOperationAsync(AiUsageItem? item, Func<AiUsageItem, Task> operation)
    {
        if (!CanRunItemOperation(item)) return;
        var current = item!;
        _isItemOperationRunning = true;
        current.CliInfo.IsBusy = true;
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        try
        {
            await operation(current);
        }
        catch (Exception ex)
        {
            current.CliInfo.StatusMessage = $"操作エラー: {ex.Message}";
            AddLog($"[{current.CliInfo.Name}] 操作エラー: {ex.Message}");
        }
        finally
        {
            current.CliInfo.IsBusy = false;
            _isItemOperationRunning = false;
            UpdateRecommendations();
            CliUpdates.Refresh(Items);
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
    }

    private void MoveItemLeft(AiUsageItem? item)
    {
        if (item == null) return;
        int index = Items.IndexOf(item);
        if (index > 0)
        {
            Items.Move(index, index - 1);
            SaveCurrentOrder();
        }
    }

    private void MoveItemRight(AiUsageItem? item)
    {
        if (item == null) return;
        int index = Items.IndexOf(item);
        if (index < Items.Count - 1)
        {
            Items.Move(index, index + 1);
            SaveCurrentOrder();
        }
    }

    public void MoveItem(int oldIndex, int newIndex)
    {
        if (oldIndex >= 0 && oldIndex < Items.Count && newIndex >= 0 && newIndex < Items.Count && oldIndex != newIndex)
        {
            Items.Move(oldIndex, newIndex);
            SaveCurrentOrder();
        }
    }

    private void SaveCurrentOrder()
    {
        _settings.DisplayOrder = Items.Select(x => x.DisplayName).ToList();
        _settingsService.SaveSettings(_settings);
        UpdateRecommendations();
    }
}

public class LogEntry
{
    public string Message { get; }
    public AiServiceType? ServiceType { get; }
    public bool IsError { get; }

    private static readonly string[] ProblemTerms =
    {
        "エラー", "失敗", "例外", "タイムアウト", "警告", "見つかりません", "未検出",
        "未ログイン", "未インストール", "未認証", "未登録", "未契約", "要ログイン",
        "できません", "取得できなかった", "標準出力が空", "詳細解析スキップ", "再試行",
        "API応答: 4", "API応答: 5"
    };

    private static readonly Regex EnglishProblemPattern = new(
        @"\b(?:error|failed|failure|exception|timeout|timed out|warn(?:ing)?|not found|not installed|no such file|unauthorized|forbidden|denied|invalid|missing|unable to|could not|cannot|can't)\b|npm ERR!",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex StandardErrorTagPattern = new(
        @"^(?:\[\d{2}:\d{2}:\d{2}\]\s*)?\[[^\]]*\bstderr\]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public LogEntry(string message, AiServiceType? serviceType)
    {
        Message = message;
        ServiceType = serviceType;
        IsError = ProblemTerms.Any(term => message.Contains(term, StringComparison.OrdinalIgnoreCase)) ||
                  EnglishProblemPattern.IsMatch(message) ||
                  StandardErrorTagPattern.IsMatch(message);
    }
}
