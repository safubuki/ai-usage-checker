using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AIUsageChecker.Models;

namespace AIUsageChecker.Controls;

/// <summary>
/// 自動車の速度計を模した半円メーター。針は使用ペース、白い▼はリセットまでにちょうど使い切る目安を示す。
/// 表示した時は、エンジン始動時のメーターのように針を一度振り切ってから今のペースに合わせる。
/// </summary>
public class SpeedGauge : FrameworkElement
{
    // 目盛りの色分けの境目 (0～100)。UsageSpeedMeter の「余裕あり / やや速い / 使いすぎ」の境目と同じ位置。
    private static readonly double Target = UsageGaugeScale.ToGauge(UsageGaugeScale.TargetRatio);
    private static readonly double FastStart = UsageGaugeScale.ToGauge(UsageGaugeScale.FastRatio);

    private const double ArcThickness = 3.0;
    private static readonly Color Green = Color.FromRgb(0x22, 0xC5, 0x5E);
    private static readonly Color Amber = Color.FromRgb(0xF5, 0x9E, 0x0B);
    private static readonly Color Red = Color.FromRgb(0xEF, 0x44, 0x44);
    private static readonly (double From, double To, Pen Dim, Pen Lit, Pen Glow)[] Zones =
    [
        Zone(0, Target, Green),
        Zone(Target, FastStart, Amber),
        Zone(FastStart, 100, Red)
    ];
    private static readonly Pen BezelPen = FrozenPen(Color.FromRgb(0x4B, 0x5B, 0x55), 0.8);
    private static readonly Pen MajorTickPen = FrozenPen(Color.FromRgb(0xB6, 0xC2, 0xBC), 1.0);
    private static readonly Pen MinorTickPen = FrozenPen(Color.FromRgb(0x5E, 0x6C, 0x66), 0.7);
    // 緑・黄の目盛りや赤い針と紛れないよう白にし、暗い縁取りで浮き立たせる。
    private static readonly Brush TargetBrush = FrozenBrush(Colors.White);
    private static readonly Pen TargetOutlinePen = FrozenPen(Color.FromRgb(0x0B, 0x12, 0x10), 1.2);
    private static readonly Pen NeedlePen = NeedleShape(Color.FromRgb(0xFF, 0x5A, 0x3C), 2.0);
    private static readonly Pen NeedleGlowPen = NeedleShape(Color.FromArgb(0x55, 0xFF, 0x5A, 0x3C), 5.0);
    private static readonly Pen RestingNeedlePen = NeedleShape(Color.FromRgb(0xA8, 0x4A, 0x3A), 2.0);

    public static readonly DependencyProperty SpeedProperty =
        DependencyProperty.Register(nameof(Speed), typeof(double), typeof(SpeedGauge),
            new PropertyMetadata(0.0, (d, e) => ((SpeedGauge)d).MoveNeedle((double)e.NewValue)));

    public static readonly DependencyProperty IsStandbyProperty =
        DependencyProperty.Register(nameof(IsStandby), typeof(bool), typeof(SpeedGauge),
            new PropertyMetadata(false, (d, _) => ((SpeedGauge)d).StartUp()));

    internal static readonly DependencyProperty NeedleProperty =
        DependencyProperty.Register("Needle", typeof(double), typeof(SpeedGauge),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>針の位置 (0～100)</summary>
    public double Speed
    {
        get => (double)GetValue(SpeedProperty);
        set => SetValue(SpeedProperty, value);
    }

    /// <summary>起動中の画面に覆われている間は true。針を0で待たせ、false になった時に始動の動きを見せる</summary>
    public bool IsStandby
    {
        get => (bool)GetValue(IsStandbyProperty);
        set => SetValue(IsStandbyProperty, value);
    }

    private AnimationClock? _startUpClock;

    public SpeedGauge() => IsVisibleChanged += (_, _) => StartUp();

    private void StartUp()
    {
        _startUpClock = null;
        // Windowsの設定でアニメーションを切っている場合は、大きな動きを見せない。
        if (!IsVisible || IsStandby || !SystemParameters.ClientAreaAnimation)
        {
            PlaceNeedle(IsStandby ? 0.0 : Speed);
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
        var sweep = new DoubleAnimationUsingKeyFrames
        {
            KeyFrames =
            {
                new DiscreteDoubleKeyFrame(0.0, TimeSpan.Zero),
                // 起動画面が薄れてから動き出す。
                new DiscreteDoubleKeyFrame(0.0, TimeSpan.FromMilliseconds(250)),
                new EasingDoubleKeyFrame(100.0, TimeSpan.FromMilliseconds(950), ease),
                new DiscreteDoubleKeyFrame(100.0, TimeSpan.FromMilliseconds(1050)),
                new EasingDoubleKeyFrame(Speed, TimeSpan.FromMilliseconds(1800), ease)
            }
        };
        var clock = sweep.CreateClock();
        _startUpClock = clock;
        clock.Completed += (_, _) =>
        {
            if (_startUpClock != clock) return;
            _startUpClock = null;
            // 動いている間に届いた新しいペースへ合わせる。
            if (Math.Abs((double)GetValue(NeedleProperty) - Speed) > 0.01) MoveNeedle(Speed);
        };
        ApplyAnimationClock(NeedleProperty, clock);
    }

    private void PlaceNeedle(double value)
    {
        BeginAnimation(NeedleProperty, null);
        SetValue(NeedleProperty, value);
    }

    private void MoveNeedle(double value)
    {
        if (IsStandby || _startUpClock != null) return;
        // 表示前は動きを見せる相手がいないため、すぐ目的の位置に置く。
        if (!IsVisible)
        {
            PlaceNeedle(value);
            return;
        }
        BeginAnimation(NeedleProperty, new DoubleAnimation(value, TimeSpan.FromMilliseconds(900))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }

    protected override void OnRender(DrawingContext dc)
    {
        // 中央に数字を重ねるため、針は外側だけに描く (車のデジタルメーターと同じ配置)。
        double radius = Math.Min(ActualWidth / 2.0, ActualHeight) - 1.0;
        if (radius <= 12) return;
        var center = new Point(ActualWidth / 2.0, ActualHeight - 0.5);
        double needle = Math.Clamp((double)GetValue(NeedleProperty), 0.0, 100.0);
        double arc = radius - 3.6;
        double inner = arc - ArcThickness / 2.0;

        DrawArc(dc, BezelPen, center, radius - 0.4, 0, 100);
        foreach (var (from, to, dim, lit, glow) in Zones)
        {
            // 区切りが見えるよう、色の境目をわずかに空ける。
            double start = from > 0 ? from + 0.9 : from;
            double end = to < 100 ? to - 0.9 : to;
            DrawArc(dc, dim, center, arc, start, end);
            if (needle <= start) continue;
            DrawArc(dc, glow, center, arc, start, Math.Min(needle, end));
            DrawArc(dc, lit, center, arc, start, Math.Min(needle, end));
        }

        for (int i = 0; i <= 20; i++)
        {
            bool isMajor = i % 5 == 0;
            dc.DrawLine(isMajor ? MajorTickPen : MinorTickPen,
                PointAt(center, inner - 1.0, i * 5), PointAt(center, inner - (isMajor ? 4.0 : 2.4), i * 5));
        }

        bool isMoving = needle > 0.5;
        double tip = arc + ArcThickness / 2.0, root = radius * 0.56;
        if (isMoving) dc.DrawLine(NeedleGlowPen, PointAt(center, root, needle), PointAt(center, tip, needle));
        dc.DrawLine(isMoving ? NeedlePen : RestingNeedlePen, PointAt(center, root, needle), PointAt(center, tip, needle));
        DrawTargetMarker(dc, center, arc + 0.2, radius + 3.2);
    }

    /// <summary>目盛りの外側から内向きに、目安の位置を指す三角形を描く。</summary>
    private static void DrawTargetMarker(DrawingContext dc, Point center, double tipRadius, double baseRadius)
    {
        const double halfWidth = 4.6; // 目盛り (0～100) 上での幅の半分
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(PointAt(center, tipRadius, Target), true, true);
            context.LineTo(PointAt(center, baseRadius, Target - halfWidth), true, true);
            context.LineTo(PointAt(center, baseRadius, Target + halfWidth), true, true);
        }
        geometry.Freeze();
        dc.DrawGeometry(null, TargetOutlinePen, geometry);
        dc.DrawGeometry(TargetBrush, null, geometry);
    }

    private static void DrawArc(DrawingContext dc, Pen pen, Point center, double radius, double from, double to)
    {
        if (to - from < 0.1) return;
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(PointAt(center, radius, from), false, false);
            context.ArcTo(PointAt(center, radius, to), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, false);
        }
        geometry.Freeze();
        dc.DrawGeometry(null, pen, geometry);
    }

    /// <summary>0 を左端、100 を右端とする半円上の位置</summary>
    private static Point PointAt(Point center, double radius, double value)
    {
        double angle = Math.PI * (1.0 + value / 100.0);
        return new Point(center.X + radius * Math.Cos(angle), center.Y + radius * Math.Sin(angle));
    }

    private static (double From, double To, Pen Dim, Pen Lit, Pen Glow) Zone(double from, double to, Color color) =>
        (from, to, FrozenPen(WithAlpha(color, 0x46), ArcThickness), FrozenPen(color, ArcThickness), FrozenPen(WithAlpha(color, 0x40), ArcThickness + 4.0));

    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    private static Pen NeedleShape(Color color, double thickness)
    {
        var pen = new Pen(FrozenBrush(color), thickness) { StartLineCap = PenLineCap.Triangle, EndLineCap = PenLineCap.Round };
        pen.Freeze();
        return pen;
    }

    private static Pen FrozenPen(Color color, double thickness)
    {
        var pen = new Pen(FrozenBrush(color), thickness);
        pen.Freeze();
        return pen;
    }

    private static Brush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
