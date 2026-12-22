using AIUsageChecker.ViewModels;

namespace AIUsageChecker.Models;

public class UsageLimitInfo : ViewModelBase
{
    private string _title = "";
    private string _limitDescription = "";
    private double _remainingPercent = 100.0;
    private double _usedAmount;
    private double _totalLimit;
    private string _unit = "%";
    private string _segmentColor = "#3F9F75";
    private string _resetTimeText = "";
    private DateTime? _resetAt;
    private bool _isWarning;
    private bool _isCritical;

    public string Title
    {
        get => _title;
        set => SetProperty(ref _title, value);
    }

    public string LimitDescription
    {
        get => _limitDescription;
        set => SetProperty(ref _limitDescription, value);
    }

    public double RemainingPercent
    {
        get => _remainingPercent;
        set
        {
            if (SetProperty(ref _remainingPercent, Math.Clamp(value, 0.0, 100.0)))
            {
                OnPropertyChanged(nameof(RemainingPercentInt));
                OnPropertyChanged(nameof(DisplayPercentString));
                OnPropertyChanged(nameof(IsEmpty));
                UpdateStatusFlags();
            }
        }
    }

    public int RemainingPercentInt => (int)Math.Round(RemainingPercent);

    private string? _customDisplayPercentText;
    public string? CustomDisplayPercentText
    {
        get => _customDisplayPercentText;
        set
        {
            if (SetProperty(ref _customDisplayPercentText, value))
            {
                OnPropertyChanged(nameof(DisplayPercentString));
                OnPropertyChanged(nameof(IsEmpty));
            }
        }
    }

    public string DisplayPercentString => CustomDisplayPercentText ?? $"{RemainingPercentInt}%";

    /// <summary>
    /// 取得エラーなどの代替表示("--")ではなく、実際の残量が完全に 0% かどうか。
    /// </summary>
    public bool IsEmpty => string.IsNullOrEmpty(CustomDisplayPercentText) && RemainingPercent <= 0.0;

    public double UsedAmount
    {
        get => _usedAmount;
        set => SetProperty(ref _usedAmount, value);
    }

    public double TotalLimit
    {
        get => _totalLimit;
        set => SetProperty(ref _totalLimit, value);
    }

    public string Unit
    {
        get => _unit;
        set => SetProperty(ref _unit, value);
    }

    // 内訳の積み上げグラフと凡例で使う色
    public string SegmentColor
    {
        get => _segmentColor;
        set => SetProperty(ref _segmentColor, value);
    }

    public string ResetTimeText
    {
        get => _resetTimeText;
        set => SetProperty(ref _resetTimeText, value);
    }

    /// <summary>
    /// 次回リセットの正確なローカル日時（おすすめAIのペース配分計算用）
    /// </summary>
    public DateTime? ResetAt
    {
        get => _resetAt;
        set => SetProperty(ref _resetAt, value);
    }

    public bool IsWarning
    {
        get => _isWarning;
        set => SetProperty(ref _isWarning, value);
    }

    public bool IsCritical
    {
        get => _isCritical;
        set => SetProperty(ref _isCritical, value);
    }

    private void UpdateStatusFlags()
    {
        IsCritical = RemainingPercent <= 20.0;
        IsWarning = RemainingPercent > 20.0 && RemainingPercent <= 40.0;
    }

    public void RefreshDisplay()
    {
        OnPropertyChanged(nameof(RemainingPercent));
        OnPropertyChanged(nameof(RemainingPercentInt));
        OnPropertyChanged(nameof(DisplayPercentString));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ResetTimeText));
        OnPropertyChanged(nameof(Title));
        UpdateStatusFlags();
    }
}

public class UsageLimitGroup : ViewModelBase
{
    private string _groupTitle = "";
    private System.Collections.ObjectModel.ObservableCollection<UsageLimitInfo> _limits = new();

    public string GroupTitle
    {
        get => _groupTitle;
        set => SetProperty(ref _groupTitle, value);
    }

    public System.Collections.ObjectModel.ObservableCollection<UsageLimitInfo> Limits
    {
        get => _limits;
        set => SetProperty(ref _limits, value);
    }
}

