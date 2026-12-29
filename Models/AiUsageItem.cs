using System.Collections.ObjectModel;
using System.ComponentModel;
using AIUsageChecker.ViewModels;

namespace AIUsageChecker.Models;

public enum AntigravityCardMode
{
    Gemini = 0,
    External = 1
}

public class AiUsageItem : ViewModelBase
{
    private AiServiceType _serviceType;
    private string _displayName = "";
    private string _subTitle = "";
    private string _usageSourceText = "";
    private CliInfo _cliInfo = new();
    private UsageLimitInfo _primaryLimit = new();
    private UsageLimitInfo? _secondaryLimit;
    private ObservableCollection<UsageLimitInfo> _allLimits = new();
    private readonly ObservableCollection<UsageLimitGroup> _limitGroups = new();
    private readonly ObservableCollection<UsageLimitInfo> _usageBreakdown = new();
    private readonly ObservableCollection<ResetCreditInfo> _resetCredits = new();
    private int _resetCreditsAvailableCount;
    private string _earliestResetCreditExpireText = "";
    private int _displayOrder;
    private bool _isSelected;
    private DateTime _lastRefreshed = DateTime.Now;
    private bool _isDataLoaded;
    private bool _isWeeklyExhausted;
    private bool _isFiveHourExhausted;
    private bool _hasFiveHourLimit;
    private bool _isRecoveredGlowActive;
    private double? _prevPrimaryPercent;
    private double? _prevSecondaryPercent;
    private UsageLimitInfo? _externalFiveHourLimit;
    private UsageLimitInfo? _externalWeeklyLimit;
    private bool _hasExternalLimits;
    private AntigravityCardMode _cardMode = AntigravityCardMode.Gemini;
    private RelayCommand? _cycleCardModeCommand;
    private int _recommendationRank;
    private bool _isRecommendationReserveZone;
    private string _recommendationReason = "";
    private string _recommendationTargetLabel = "";
    private AntigravityCardMode? _recommendedAntigravityMode;
    private bool _isRecommendationModeActive;
    private bool _isSpeedMeterEnabled = true;
    private UsageSpeed? _mainSpeed;
    private UsageSpeed? _externalSpeed;

    public AiUsageItem()
    {
        _cliInfo.PropertyChanged += CliInfo_PropertyChanged;
        _limitGroups.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasLimitGroups));
        _usageBreakdown.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasUsageBreakdown));
        _resetCredits.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasResetCredits));
            OnPropertyChanged(nameof(ResetCreditsBadgeText));
        };
    }

    public bool IsDataLoaded
    {
        get => _isDataLoaded;
        set
        {
            if (SetProperty(ref _isDataLoaded, value)) NotifyEmptyFlagsChanged();
        }
    }

    public bool IsWeeklyExhausted
    {
        get => _isWeeklyExhausted;
        set => SetProperty(ref _isWeeklyExhausted, value);
    }

    public bool IsFiveHourExhausted
    {
        get => _isFiveHourExhausted;
        set => SetProperty(ref _isFiveHourExhausted, value);
    }

    public bool HasFiveHourLimit
    {
        get => _hasFiveHourLimit;
        set => SetProperty(ref _hasFiveHourLimit, value);
    }

    public bool IsRecoveredGlowActive
    {
        get => _isRecoveredGlowActive;
        set => SetProperty(ref _isRecoveredGlowActive, value);
    }

    public void DismissGlow()
    {
        if (IsRecoveredGlowActive)
        {
            IsRecoveredGlowActive = false;
        }
    }

    public void UpdateStatusAndCheckRecovery()
    {
        // データロード前、未契約時、未ログイン時、または表示が "--" の場合は警告枠（赤枠・黄色枠）や回復緑枠を表示しない
        if (!IsDataLoaded || !CliInfo.IsSubscribed || !CliInfo.IsLoggedIn || CardPrimaryLimit.CustomDisplayPercentText == "--")
        {
            IsWeeklyExhausted = false;
            IsFiveHourExhausted = false;
            IsRecoveredGlowActive = false;
            NotifyEmptyFlagsChanged();
            return;
        }

        UpdateWarningFlagsForCurrentMode();

        // 0% -> 100% 回復時のホタル点滅判定 (週次制限枯渇時はAIが利用不可のため回復緑枠は出さない)
        double currPrimary = PrimaryLimit.RemainingPercent;
        double? currSecondary = SecondaryLimit?.RemainingPercent;

        bool primaryRecovered = _prevPrimaryPercent.HasValue && _prevPrimaryPercent.Value <= 0.0 && currPrimary >= 100.0;
        bool secondaryRecovered = _prevSecondaryPercent.HasValue && _prevSecondaryPercent.Value <= 0.0 && (currSecondary.HasValue && currSecondary.Value >= 100.0);

        if ((primaryRecovered || secondaryRecovered) && !IsWeeklyExhausted)
        {
            IsRecoveredGlowActive = true;
        }
        else if (IsRecoveredGlowActive)
        {
            // 週次制限枯渇時、または使用によって100%未満になった場合は点滅解除
            if (IsWeeklyExhausted || currPrimary < 100.0 || (currSecondary.HasValue && currSecondary.Value < 100.0))
            {
                IsRecoveredGlowActive = false;
            }
        }

        // 前回のパーセントを保存
        _prevPrimaryPercent = currPrimary;
        _prevSecondaryPercent = currSecondary;
    }

    private void UpdateWarningFlagsForCurrentMode()
    {
        if (!IsDataLoaded || !CliInfo.IsSubscribed || !CliInfo.IsLoggedIn || CardPrimaryLimit.CustomDisplayPercentText == "--")
        {
            IsWeeklyExhausted = false;
            IsFiveHourExhausted = false;
            return;
        }

        var primary = CardPrimaryLimit;
        var secondary = CardSecondaryLimit;

        // 週次制限の枯渇判定 (CardSecondaryLimit または 週次制限のCardPrimaryLimit)
        bool weeklyExhausted = false;
        if (secondary != null && secondary.Title.Contains("週次"))
        {
            weeklyExhausted = secondary.RemainingPercent <= 0.0;
        }
        else if (primary.Title.Contains("週次") || ServiceType == AiServiceType.Grok)
        {
            weeklyExhausted = primary.RemainingPercent <= 0.0;
        }
        IsWeeklyExhausted = weeklyExhausted;

        // 5時間制限の有無および枯渇判定
        bool hasFiveHour = false;
        bool fiveHourExhausted = false;
        if (primary.Title.Contains("5時間"))
        {
            hasFiveHour = true;
            fiveHourExhausted = primary.RemainingPercent <= 0.0;
        }
        else if (secondary != null && secondary.Title.Contains("5時間"))
        {
            hasFiveHour = true;
            fiveHourExhausted = secondary.RemainingPercent <= 0.0;
        }
        HasFiveHourLimit = hasFiveHour;
        IsFiveHourExhausted = fiveHourExhausted;
        NotifyEmptyFlagsChanged();
    }

    public AiServiceType ServiceType
    {
        get => _serviceType;
        set => SetProperty(ref _serviceType, value);
    }

    public string DisplayName
    {
        get => _displayName;
        set
        {
            if (SetProperty(ref _displayName, value)) OnPropertyChanged(nameof(DockedToolTipText));
        }
    }

    public string SubTitle
    {
        get => _subTitle;
        set => SetProperty(ref _subTitle, value);
    }

    public string UsageSourceText
    {
        get => _usageSourceText;
        set
        {
            if (SetProperty(ref _usageSourceText, value)) OnPropertyChanged(nameof(HasUsageSource));
        }
    }

    public bool HasUsageSource => !string.IsNullOrEmpty(UsageSourceText);

    public CliInfo CliInfo
    {
        get => _cliInfo;
        set
        {
            if (ReferenceEquals(_cliInfo, value)) return;
            _cliInfo.PropertyChanged -= CliInfo_PropertyChanged;
            if (SetProperty(ref _cliInfo, value))
            {
                _cliInfo.PropertyChanged += CliInfo_PropertyChanged;
                NotifyEmptyFlagsChanged();
            }
        }
    }

    private void CliInfo_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CliInfo.IsLoggedIn) or nameof(CliInfo.IsSubscribed) or nameof(CliInfo.HasUsageError))
        {
            NotifyEmptyFlagsChanged();
        }
    }

    public UsageLimitInfo PrimaryLimit
    {
        get => _primaryLimit;
        set
        {
            if (SetProperty(ref _primaryLimit, value))
            {
                OnPropertyChanged(nameof(CardPrimaryLimit));
                NotifyEmptyFlagsChanged();
            }
        }
    }

    public UsageLimitInfo? SecondaryLimit
    {
        get => _secondaryLimit;
        set
        {
            if (SetProperty(ref _secondaryLimit, value))
            {
                OnPropertyChanged(nameof(CardSecondaryLimit));
                NotifyEmptyFlagsChanged();
            }
        }
    }

    public ObservableCollection<UsageLimitInfo> AllLimits
    {
        get => _allLimits;
        set => SetProperty(ref _allLimits, value);
    }

    /// <summary>
    /// 詳細画面でモデルグループごとに枠で囲んで表示するためのコレクション (Gemini Model / Claude &amp; GPT Model 等)。
    /// </summary>
    public ObservableCollection<UsageLimitGroup> LimitGroups => _limitGroups;

    public bool HasLimitGroups => _limitGroups.Count > 0;

    /// <summary>
    /// 外部モデル(Claude / GPT)の5時間制限。Antigravityカードの切替表示で使用する。
    /// </summary>
    public UsageLimitInfo? ExternalFiveHourLimit
    {
        get => _externalFiveHourLimit;
        set
        {
            if (SetProperty(ref _externalFiveHourLimit, value)) NotifyCardLimitsChanged();
        }
    }

    /// <summary>
    /// 外部モデル(Claude / GPT)の週次制限。Antigravityカードの切替表示で使用する。
    /// </summary>
    public UsageLimitInfo? ExternalWeeklyLimit
    {
        get => _externalWeeklyLimit;
        set
        {
            if (SetProperty(ref _externalWeeklyLimit, value)) NotifyCardLimitsChanged();
        }
    }

    /// <summary>
    /// 外部モデル枠(5時間・週次のどちらか)があるか。
    /// </summary>
    public bool HasExternalLimits
    {
        get => _hasExternalLimits;
        set
        {
            if (SetProperty(ref _hasExternalLimits, value))
            {
                OnPropertyChanged(nameof(HasCardModeSwitch));
                NotifyCardLimitsChanged();
            }
        }
    }

    /// <summary>
    /// カード上で表示対象切替ボタンを出せるか (外部モデル枠がある場合)。
    /// </summary>
    public bool HasCardModeSwitch => HasExternalLimits;

    /// <summary>
    /// カードで選択されている表示モード (既定: Gemini と External を切替)。
    /// </summary>
    public AntigravityCardMode CardMode
    {
        get => _cardMode;
        set
        {
            if (SetProperty(ref _cardMode, value))
            {
                NotifyCardLimitsChanged();
                UpdateWarningFlagsForCurrentMode();
            }
        }
    }

    /// <summary>
    /// 利用可能なデータに応じて実際にカードへ適用される表示モード。
    /// </summary>
    public AntigravityCardMode EffectiveCardMode => _cardMode switch
    {
        AntigravityCardMode.External when HasExternalLimits => AntigravityCardMode.External,
        _ => AntigravityCardMode.Gemini
    };

    /// <summary>
    /// カードに外部モデル枠を表示中か (互換用プロパティ)。
    /// </summary>
    public bool IsShowingExternal
    {
        get => EffectiveCardMode == AntigravityCardMode.External;
        set => CardMode = value
            ? AntigravityCardMode.External
            : AntigravityCardMode.Gemini;
    }

    public RelayCommand CycleCardModeCommand => _cycleCardModeCommand ??= new RelayCommand(CycleCardMode);

    /// <summary>
    /// Gemini (5h+週次) と Claude &amp; GPT (5h+週次) の表示対象を切り替える。
    /// </summary>
    public void CycleCardMode()
    {
        if (!HasExternalLimits) return;

        CardMode = EffectiveCardMode == AntigravityCardMode.Gemini
            ? AntigravityCardMode.External
            : AntigravityCardMode.Gemini;
    }

    /// <summary>カード上段(または単一枠)に表示する制限 (切替状態に応じて Gemini / 外部モデル)</summary>
    public UsageLimitInfo CardPrimaryLimit => EffectiveCardMode switch
    {
        AntigravityCardMode.External => (ExternalFiveHourLimit ?? ExternalWeeklyLimit)!,
        _ => PrimaryLimit
    };

    /// <summary>カード下段に表示する制限 (Gemini / 外部モデル時は週次制限)</summary>
    public UsageLimitInfo? CardSecondaryLimit => EffectiveCardMode switch
    {
        AntigravityCardMode.External => ExternalFiveHourLimit != null ? ExternalWeeklyLimit : null,
        _ => SecondaryLimit
    };

    /// <summary>
    /// ペースメーターを表示する設定か。メーターのないカードも同じ段で高さがそろうよう、全カード共通で切り替える。
    /// </summary>
    public bool IsSpeedMeterEnabled
    {
        get => _isSpeedMeterEnabled;
        set
        {
            if (SetProperty(ref _isSpeedMeterEnabled, value)) OnPropertyChanged(nameof(CardSpeed));
        }
    }

    /// <summary>カードに表示中の枠のペースメーター。設定でOFFの時や、未契約・未ログインなど残量がない間は null (非表示)</summary>
    public UsageSpeed? CardSpeed => !IsSpeedMeterEnabled ? null
        : EffectiveCardMode == AntigravityCardMode.External ? _externalSpeed : _mainSpeed;

    public void SetSpeeds(UsageSpeed? main, UsageSpeed? external)
    {
        if (_mainSpeed == main && _externalSpeed == external) return;
        _mainSpeed = main;
        _externalSpeed = external;
        OnPropertyChanged(nameof(CardSpeed));
    }

    /// <summary>切替ボタンに表示する現在の表示対象</summary>
    public string CardModeLabel => EffectiveCardMode switch
    {
        AntigravityCardMode.External => "外部",
        _ => "Gemini"
    };

    /// <summary>表示中の主制限（上段または単一枠）が完全に 0% のガス欠（EMPTY）状態か</summary>
    public bool IsCardPrimaryEmpty =>
        IsDataLoaded && CliInfo.IsSubscribed && CliInfo.IsLoggedIn && CardPrimaryLimit.IsEmpty;

    /// <summary>表示中の副制限（下段・週次制限）が完全に 0% のガス欠（EMPTY）状態か</summary>
    public bool IsCardSecondaryEmpty =>
        IsDataLoaded && CliInfo.IsSubscribed && CliInfo.IsLoggedIn && CardSecondaryLimit?.IsEmpty == true;

    /// <summary>表示中の枠のいずれかが完全に 0% か（給油警告灯の点灯判定用）</summary>
    public bool IsAnyCardLimitEmpty => IsCardPrimaryEmpty || IsCardSecondaryEmpty;

    /// <summary>
    /// サイド表示（縮小ドック）で円グラフとして表示する直近の制限枠。
    /// 5時間制限がある場合は5時間制限を優先し、ない場合は週次制限（いずれもなければ主制限）を返す。
    /// </summary>
    public UsageLimitInfo DockedLimit
    {
        get
        {
            var primary = CardPrimaryLimit;
            var secondary = CardSecondaryLimit;
            if (primary.Title.Contains("5時間")) return primary;
            if (secondary != null && secondary.Title.Contains("5時間")) return secondary;
            if (primary.Title.Contains("週次")) return primary;
            if (secondary != null && secondary.Title.Contains("週次")) return secondary;
            return primary;
        }
    }

    /// <summary>サイド表示で残量を表示できる有効な値があるか（未契約・未ログイン・取得前/エラーの "--" ではないか）</summary>
    public bool IsDockedLimitAvailable =>
        IsDataLoaded && CliInfo.IsLoggedIn && !string.Equals(DockedLimit.CustomDisplayPercentText, "--", StringComparison.Ordinal);

    /// <summary>サイド表示の対象枠が完全に 0% の枯渇（EMPTY）状態か</summary>
    public bool IsDockedLimitEmpty =>
        IsDataLoaded && CliInfo.IsSubscribed && CliInfo.IsLoggedIn && DockedLimit.IsEmpty;

    /// <summary>
    /// サイド表示の1行残量テキストに添える1文字種別。
    /// 5時間制限は既定のため省略し、週次・月次へのフォールバック時や外部枠表示時のみ表示する。
    /// </summary>
    public string DockedLimitPrefix
    {
        get
        {
            if (!IsDockedLimitAvailable) return "";
            if (EffectiveCardMode == AntigravityCardMode.External) return "外";
            if (DockedLimit.Title.Contains("5時間")) return "";
            if (DockedLimit.Title.Contains("週次")) return "週";
            if (ServiceType == AiServiceType.Copilot) return "月";
            return "";
        }
    }

    /// <summary>サイド表示で各サービスアイコンにマウスを重ねた時の詳細ツールチップ</summary>
    public string DockedToolTipText
    {
        get
        {
            var title = EffectiveCardMode == AntigravityCardMode.External ? $"{DisplayName} (外部)" : DisplayName;
            var lines = new List<string> { title };

            static string FormatLine(UsageLimitInfo limit)
            {
                var reset = string.IsNullOrWhiteSpace(limit.ResetTimeText) ? "" : $" ({limit.ResetTimeText})";
                return $"{limit.Title}: {limit.DisplayPercentString}{reset}";
            }

            var docked = DockedLimit;
            lines.Add(FormatLine(docked));

            var other = ReferenceEquals(docked, CardPrimaryLimit) ? CardSecondaryLimit : CardPrimaryLimit;
            if (other != null)
            {
                lines.Add(FormatLine(other));
            }

            lines.Add("");
            lines.Add("クリックで通常復帰 / 上下ドラッグで移動 / 右クリックでメニュー");
            return string.Join("\n", lines);
        }
    }

    private void NotifyEmptyFlagsChanged()
    {
        OnPropertyChanged(nameof(IsCardPrimaryEmpty));
        OnPropertyChanged(nameof(IsCardSecondaryEmpty));
        OnPropertyChanged(nameof(IsAnyCardLimitEmpty));
        NotifyDockedStateChanged();
    }

    private void NotifyDockedStateChanged()
    {
        OnPropertyChanged(nameof(DockedLimit));
        OnPropertyChanged(nameof(IsDockedLimitAvailable));
        OnPropertyChanged(nameof(IsDockedLimitEmpty));
        OnPropertyChanged(nameof(DockedLimitPrefix));
        OnPropertyChanged(nameof(DockedToolTipText));
    }

    private void NotifyCardLimitsChanged()
    {
        OnPropertyChanged(nameof(EffectiveCardMode));
        OnPropertyChanged(nameof(IsShowingExternal));
        OnPropertyChanged(nameof(CardPrimaryLimit));
        OnPropertyChanged(nameof(CardSecondaryLimit));
        OnPropertyChanged(nameof(CardSpeed));
        OnPropertyChanged(nameof(CardModeLabel));
        OnPropertyChanged(nameof(IsRecommendationBadgeVisible));
        NotifyEmptyFlagsChanged();
    }

    /// <summary>
    /// 主制限を消費した機能別の内訳。独立した利用制限ではないため、AllLimits とは分けて表示する。
    /// </summary>
    public ObservableCollection<UsageLimitInfo> UsageBreakdown => _usageBreakdown;

    public bool HasUsageBreakdown => UsageBreakdown.Count > 0;

    /// <summary>
    /// リセット権（リセットチケット）一覧
    /// </summary>
    public ObservableCollection<ResetCreditInfo> ResetCredits => _resetCredits;

    public int ResetCreditsAvailableCount
    {
        get => _resetCreditsAvailableCount;
        set
        {
            if (SetProperty(ref _resetCreditsAvailableCount, value))
            {
                OnPropertyChanged(nameof(HasResetCredits));
                OnPropertyChanged(nameof(ResetCreditsBadgeText));
            }
        }
    }

    public bool HasResetCredits => ResetCreditsAvailableCount > 0 || ResetCredits.Count > 0;

    public string ResetCreditsBadgeText => ResetCreditsAvailableCount > 0 
        ? $"{ResetCreditsAvailableCount}件 保有" 
        : "0件";

    public string EarliestResetCreditExpireText
    {
        get => _earliestResetCreditExpireText;
        set => SetProperty(ref _earliestResetCreditExpireText, value);
    }

    /// <summary>
    /// リセット権（リセットチケット）機能をサポートしているプロバイダかどうか (GPT/Codex等)
    /// </summary>
    public bool SupportsResetCredits => ServiceType == AiServiceType.GPT;

    /// <summary>
    /// おすすめ順位 (1=最優先おすすめ, 2=次点, 0=対象外または利用不可)
    /// </summary>
    public int RecommendationRank
    {
        get => _recommendationRank;
        set
        {
            if (SetProperty(ref _recommendationRank, value))
            {
                OnPropertyChanged(nameof(HasRecommendationRank));
                OnPropertyChanged(nameof(IsTopRecommended));
                OnPropertyChanged(nameof(IsRunnerUpRecommended));
                OnPropertyChanged(nameof(RecommendationBadgeText));
                OnPropertyChanged(nameof(IsRecommendationBadgeVisible));
                OnPropertyChanged(nameof(CardToolTipText));
            }
        }
    }

    public bool HasRecommendationRank => RecommendationRank > 0;

    /// <summary>
    /// おすすめモードが有効か (順位の有無に関係なく全カード共通)。
    /// 有効時は左上の順位バッジとロゴが重ならないよう、全カードの見出しをそろえて少し下げるために使う。
    /// </summary>
    public bool IsRecommendationModeActive
    {
        get => _isRecommendationModeActive;
        set => SetProperty(ref _isRecommendationModeActive, value);
    }
    public bool IsTopRecommended => RecommendationRank == 1;
    public bool IsRunnerUpRecommended => RecommendationRank == 2;
    public string RecommendationBadgeText => RecommendationRank > 0 ? RecommendationRank.ToString() : "";

    /// <summary>
    /// 順位バッジを表示するか。Antigravity のように表示枠を切り替えられるカードでは、
    /// 順位の根拠となった枠 (例: 外部) を表示している時だけバッジを出し、他の枠では隠す。
    /// </summary>
    public bool IsRecommendationBadgeVisible =>
        HasRecommendationRank
        && (RecommendedAntigravityMode == null || RecommendedAntigravityMode == EffectiveCardMode);

    /// <summary>
    /// 温存ライン以下に入っているため予備扱いになっているか
    /// </summary>
    public bool IsRecommendationReserveZone
    {
        get => _isRecommendationReserveZone;
        set
        {
            if (SetProperty(ref _isRecommendationReserveZone, value))
            {
                OnPropertyChanged(nameof(CardToolTipText));
            }
        }
    }

    /// <summary>
    /// おすすめ判定の理由テキスト（ツールチップ・案内用）
    /// </summary>
    public string RecommendationReason
    {
        get => _recommendationReason;
        set
        {
            if (SetProperty(ref _recommendationReason, value))
            {
                OnPropertyChanged(nameof(CardToolTipText));
            }
        }
    }

    /// <summary>
    /// Antigravity 等の場合におすすめ対象となった具体モデル枠名
    /// </summary>
    public string RecommendationTargetLabel
    {
        get => _recommendationTargetLabel;
        set
        {
            if (SetProperty(ref _recommendationTargetLabel, value))
            {
                OnPropertyChanged(nameof(CardToolTipText));
            }
        }
    }

    public AntigravityCardMode? RecommendedAntigravityMode
    {
        get => _recommendedAntigravityMode;
        set
        {
            if (SetProperty(ref _recommendedAntigravityMode, value))
            {
                OnPropertyChanged(nameof(IsRecommendationBadgeVisible));
            }
        }
    }

    public string CardToolTipText
    {
        get
        {
            const string baseHint = "クリックで詳細表示 / ドラッグで並べ替え";
            if (!HasRecommendationRank || string.IsNullOrWhiteSpace(RecommendationReason))
            {
                return baseHint;
            }
            var prefix = IsTopRecommended
                ? $"★ おすすめ 1位 ({RecommendationTargetLabel})"
                : $"おすすめ {RecommendationRank}位 ({RecommendationTargetLabel})";
            return $"{prefix}\n{RecommendationReason}\n\n{baseHint}";
        }
    }

    public void ClearRecommendation()
    {
        RecommendationRank = 0;
        IsRecommendationReserveZone = false;
        RecommendationReason = "";
        RecommendationTargetLabel = "";
        RecommendedAntigravityMode = null;
    }

    public int DisplayOrder
    {
        get => _displayOrder;
        set => SetProperty(ref _displayOrder, value);
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public DateTime LastRefreshed
    {
        get => _lastRefreshed;
        set => SetProperty(ref _lastRefreshed, value);
    }

    public string ThemeAccentColor
    {
        get => ServiceType switch
        {
            AiServiceType.GPT => "#10A37F",
            AiServiceType.Claude => "#DE8B59",
            AiServiceType.Gemini => "#74AFFF",
            AiServiceType.Grok => "#F3F4F6",
            AiServiceType.Copilot => "#D5D9DF",
            _ => "#22C55E"
        };
    }
}
