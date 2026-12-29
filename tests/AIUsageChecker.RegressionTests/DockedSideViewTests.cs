using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using AIUsageChecker.Controls;
using AIUsageChecker.Models;
using AIUsageChecker.Services;
using AIUsageChecker.ViewModels;

namespace AIUsageChecker.RegressionTests;

internal static class DockedSideViewTests
{
    public static IEnumerable<TestCase> GetCases()
    {
        yield return new("サイド表示: 5時間制限を優先し、なければ週次制限・主制限へフォールバック", SelectsDockedLimitByPriority);
        yield return new("サイド表示: Antigravityの枠切替や状態変化にラベル・ツールチップが追従", FollowsCardModeAndAvailability);
        yield return new("サイド表示: 上段3件の抽出と並べ替え追従が正しく動作", SyncsTopThreeItemsOnReorder);
    }

    private static Task SelectsDockedLimitByPriority()
    {
        // 1. 5時間＋週次 (GPT Plus) → 5時間制限を優先
        var gptPlus = PlanWindowTests.CreateItem(AiServiceType.GPT);
        gptPlus.IsDataLoaded = true;
        gptPlus.CliInfo.IsLoggedIn = true;
        gptPlus.CliInfo.IsSubscribed = true;
        gptPlus.PrimaryLimit.Title = "5時間制限";
        gptPlus.PrimaryLimit.RemainingPercent = 82;
        gptPlus.PrimaryLimit.CustomDisplayPercentText = null;
        gptPlus.PrimaryLimit.ResetTimeText = "15:00 リセット";
        gptPlus.SecondaryLimit!.Title = "週次制限";
        gptPlus.SecondaryLimit.RemainingPercent = 64;
        gptPlus.SecondaryLimit.CustomDisplayPercentText = null;
        gptPlus.SecondaryLimit.ResetTimeText = "12/30 09:00 リセット";
        gptPlus.UpdateStatusAndCheckRecovery();

        Check.True(ReferenceEquals(gptPlus.PrimaryLimit, gptPlus.DockedLimit), "5時間制限がある場合は5時間制限を選ぶ必要があります");
        Check.Equal("82%", gptPlus.DockedLimit.DisplayPercentString, "5時間制限の残量が一致しません");
        Check.Equal("", gptPlus.DockedLimitPrefix, "5時間制限は既定のため接頭辞を省略する必要があります");
        Check.True(gptPlus.IsDockedLimitAvailable, "取得済みの5時間制限が利用不可扱いになっています");
        Check.True(gptPlus.DockedToolTipText.Contains("5時間制限: 82%") && gptPlus.DockedToolTipText.Contains("週次制限: 64%"),
            $"ツールチップに両方の枠が含まれていません: {gptPlus.DockedToolTipText}");

        // 2. 5時間枠が Secondary 側にある場合でも 5時間制限を優先
        var swapped = PlanWindowTests.CreateItem(AiServiceType.GPT);
        swapped.IsDataLoaded = true;
        swapped.PrimaryLimit = new UsageLimitInfo { Title = "週次制限", RemainingPercent = 50 };
        swapped.SecondaryLimit = new UsageLimitInfo { Title = "5時間制限", RemainingPercent = 91 };
        swapped.UpdateStatusAndCheckRecovery();
        Check.True(ReferenceEquals(swapped.SecondaryLimit, swapped.DockedLimit), "副制限側にある5時間制限を優先できていません");

        // 3. 5時間制限なし・週次制限のみ (GPT Pro / Grok) → 週次制限を表示
        var grok = PlanWindowTests.CreateItem(AiServiceType.Grok);
        grok.IsDataLoaded = true;
        grok.PrimaryLimit.Title = "週次制限";
        grok.PrimaryLimit.RemainingPercent = 73;
        grok.PrimaryLimit.CustomDisplayPercentText = null;
        grok.PrimaryLimit.ResetTimeText = "12/29 21:53 リセット";
        grok.SecondaryLimit = null;
        grok.UpdateStatusAndCheckRecovery();

        Check.True(ReferenceEquals(grok.PrimaryLimit, grok.DockedLimit), "5時間制限がない場合は週次制限を選ぶ必要があります");
        Check.Equal("73%", grok.DockedLimit.DisplayPercentString, "週次制限の残量が一致しません");
        Check.Equal("週", grok.DockedLimitPrefix, "週次制限フォールバックの接頭辞が一致しません");

        // 4. 5時間も週次もない単一枠 (Copilot 月次) → 主制限へフォールバック
        var copilot = PlanWindowTests.CreateItem(AiServiceType.Copilot);
        copilot.IsDataLoaded = true;
        copilot.PrimaryLimit.Title = "プレミアム要求";
        copilot.PrimaryLimit.RemainingPercent = 96;
        copilot.PrimaryLimit.CustomDisplayPercentText = null;
        copilot.UpdateStatusAndCheckRecovery();

        Check.True(ReferenceEquals(copilot.PrimaryLimit, copilot.DockedLimit), "Copilotの主制限へフォールバックできていません");
        Check.Equal("月", copilot.DockedLimitPrefix, "Copilotの接頭辞が月ではありません");

        // 5. 未契約 (Claude) → 利用不可扱い、接頭辞なし
        var claude = PlanWindowTests.CreateItem(AiServiceType.Claude);
        claude.IsDataLoaded = true;
        claude.CliInfo.IsLoggedIn = true;
        claude.CliInfo.IsSubscribed = false;
        claude.PrimaryLimit.Title = "契約ステータス";
        claude.PrimaryLimit.RemainingPercent = 0;
        claude.PrimaryLimit.CustomDisplayPercentText = "--";
        claude.UpdateStatusAndCheckRecovery();

        Check.True(!claude.IsDockedLimitAvailable, "未契約(--)が利用可能扱いになっています");
        Check.True(!claude.IsDockedLimitEmpty, "未契約(--)が枯渇(EMPTY)扱いになっています");
        Check.Equal("", claude.DockedLimitPrefix, "未契約時は接頭辞を付けないでください");

        return Task.CompletedTask;
    }

    private static Task FollowsCardModeAndAvailability()
    {
        var agy = PlanWindowTests.CreateItem(AiServiceType.Gemini);
        agy.IsDataLoaded = true;
        agy.PrimaryLimit = new UsageLimitInfo { Title = "5時間制限", RemainingPercent = 88, ResetTimeText = "14:00 リセット" };
        agy.SecondaryLimit = new UsageLimitInfo { Title = "週次制限", RemainingPercent = 70, ResetTimeText = "12/31 12:00 リセット" };
        agy.ExternalFiveHourLimit = null;
        agy.ExternalWeeklyLimit = new UsageLimitInfo { Title = "週次制限 外部", RemainingPercent = 45, ResetTimeText = "12/31 12:00 リセット" };
        agy.HasExternalLimits = true;
        agy.UpdateStatusAndCheckRecovery();

        var notified = new List<string?>();
        agy.PropertyChanged += (_, e) => notified.Add(e.PropertyName);

        Check.Equal(("88%", ""), (agy.DockedLimit.DisplayPercentString, agy.DockedLimitPrefix), "Gemini枠のサイド表示が一致しません");

        agy.CycleCardMode();
        Check.True(notified.Contains(nameof(AiUsageItem.DockedLimit)), "枠切替時にDockedLimitが通知されていません");
        Check.Equal(("45%", "外"), (agy.DockedLimit.DisplayPercentString, agy.DockedLimitPrefix), "外部枠(週次のみ)のサイド表示が一致しません");
        Check.True(agy.DockedToolTipText.Contains("Antigravity (外部)"), $"外部枠のツールチップに枠名が反映されていません: {agy.DockedToolTipText}");

        agy.ExternalFiveHourLimit = new UsageLimitInfo { Title = "5時間制限 外部", RemainingPercent = 0, ResetTimeText = "16:00 リセット" };
        agy.UpdateStatusAndCheckRecovery();
        Check.Equal(("0%", "外", true), (agy.DockedLimit.DisplayPercentString, agy.DockedLimitPrefix, agy.IsDockedLimitEmpty),
            "外部枠に5時間制限(0%)がある場合のサイド表示が一致しません");

        agy.CliInfo.IsLoggedIn = false;
        Check.Equal((false, ""), (agy.IsDockedLimitAvailable, agy.DockedLimitPrefix),
            "未ログイン時のサイド表示状態が正しくありません");

        return Task.CompletedTask;
    }

    private static Task SyncsTopThreeItemsOnReorder()
    {
        var items = InitialCatalogFactory.CreateInitialServices(["GPT/Codex", "Antigravity", "Claude", "Grok", "Copilot"]);
        var docked = new ObservableCollection<AiUsageItem>();
        int changes = 0;
        docked.CollectionChanged += (_, _) => changes++;
        items.CollectionChanged += (_, _) => MainViewModel.SyncDockedItems(items, docked);

        MainViewModel.SyncDockedItems(items, docked);
        Check.True(docked.Select(x => x.ServiceType).SequenceEqual([AiServiceType.GPT, AiServiceType.Gemini, AiServiceType.Claude]),
            "初期の上段3件が一致しません");

        // 下段同士の入れ替えでは上段3件を再構築しない
        int beforeBottomSwap = changes;
        items.Move(3, 4);
        Check.Equal(beforeBottomSwap, changes, "下段同士の入れ替えでサイド表示コレクションが無駄に更新されました");

        // 下段の Grok を上段2番目へ移動すると即座に反映
        items.Move(4, 1);
        Check.True(docked.Select(x => x.ServiceType).SequenceEqual([AiServiceType.GPT, AiServiceType.Grok, AiServiceType.Gemini]),
            "下段から上段への移動がサイド表示へ反映されていません");

        return Task.CompletedTask;
    }

    internal static void RunOnStaThread()
    {
        // 実際の MainWindow.xaml をそのまま読み込むが、MainWindow のコンストラクター・実設定・CLI は使わない。
        var window = LoadMainWindowTemplate();
        try
        {
            var context = new DockedMainWindowContext();
            window.DataContext = context;
            var root = (FrameworkElement)window.Content;

            void Layout()
            {
                var size = new Size(MainWindow.DockedWindowWidth, MainWindow.DockedWindowHeight);
                root.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
                root.Measure(size);
                root.Arrange(new Rect(size));
                root.UpdateLayout();
                root.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
                root.UpdateLayout();
            }

            Layout();

            var normalBorder = (Border)window.FindName("NormalWidgetBorder");
            var dockedBorder = (Border)window.FindName("DockedWidgetBorder");
            var dockedItemsControl = (ItemsControl)window.FindName("DockedItemsControl");

            Check.Equal(Visibility.Collapsed, normalBorder.Visibility, "サイド表示中に通常ウィンドウが表示されています");
            Check.Equal(Visibility.Visible, dockedBorder.Visibility, "サイド表示バーが表示されていません");
            Check.Equal((MainWindow.DockedWindowWidth, MainWindow.DockedWindowHeight), (dockedBorder.ActualWidth, dockedBorder.ActualHeight),
                "サイド表示バーの寸法が MainWindow の定数と一致しません");
            Check.Equal(MainViewModel.DockedItemCount, dockedItemsControl.Items.Count,
                "サイド表示は上段の主要3件だけを表示する必要があります");

            var itemSurfaces = DetailViewChecks.Descendants<Border>(dockedItemsControl)
                .Where(border => border.Name == "DockedItemSurface").ToArray();
            Check.Equal(3, itemSurfaces.Length, "サイド表示の3スロットが描画されていません");

            var expectedOrder = new[]
            {
                (AiServiceType.GPT, 85d, "85%", 1.0, false),
                (AiServiceType.Gemini, 42d, "42%", 1.0, false),
                (AiServiceType.Grok, 72d, "週72%", 1.0, false)
            };
            AssertRenderedSlots(itemSurfaces, dockedBorder, expectedOrder, "通常上段3件 (GPT 5h / Antigravity 5h / Grok 週次)");
            SaveImage(dockedBorder, "docked-side-bar-main.png");

            // 下段の Claude(未契約) と GPT(枯渇0%)、Copilot(月次) を上段3件へ並べ替えると即座に追従する
            context.ReorderForStateChecks();
            Layout();

            itemSurfaces = DetailViewChecks.Descendants<Border>(dockedItemsControl)
                .Where(border => border.Name == "DockedItemSurface").ToArray();
            var expectedStates = new[]
            {
                (AiServiceType.GPT, 0d, "0%", 1.0, true),
                (AiServiceType.Claude, 0d, "--", 0.42, false),
                (AiServiceType.Copilot, 96d, "月96%", 1.0, false)
            };
            AssertRenderedSlots(itemSurfaces, dockedBorder, expectedStates, "状態変化・並べ替え後 (0%枯渇 / 未契約-- / 月次)");
            SaveImage(dockedBorder, "docked-side-bar-states.png");

            AssertRefreshMenu(dockedBorder, context);

            Console.WriteLine("成功: サイド表示UI: 上段3件のスリム表示(40x146)・円グラフ・中央アイコン・1行残量・並べ替え追従・寸法検証");
        }
        finally
        {
            window.Close();
        }
    }

    private static void AssertRefreshMenu(Border dockedBorder, DockedMainWindowContext context)
    {
        // メニューの接続と操作可否の再評価は描画より低い優先度で行われるため、そこまで処理を進める。
        void ProcessPending() => dockedBorder.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);

        var menu = dockedBorder.ContextMenu;
        Check.True(menu != null, "サイド表示バーに右クリックメニューがありません");
        menu!.PlacementTarget = dockedBorder;
        ProcessPending();

        var refresh = (MenuItem)menu.Items[0];
        Check.True(ReferenceEquals(refresh.Command, context.RefreshAllCommand), "右クリックの更新操作がViewModelに接続されていません");
        Check.Equal("今すぐ更新", (string)refresh.Header, "右クリックの更新項目の文言が一致しません");
        Check.True(refresh.IsEnabled, "待機中に右クリックから更新できません");
        var sharedTemplate = ((Style)Application.Current.FindResource(typeof(MenuItem))).Setters.OfType<Setter>()
            .Single(setter => setter.Property == Control.TemplateProperty).Value;
        Check.True(ReferenceEquals(sharedTemplate, refresh.Template), "右クリックの更新項目が共通のメニュースタイルを引き継いでいません");
        refresh.Command.Execute(null);
        Check.Equal(1, context.RefreshCount, "右クリックの更新操作が全体更新を呼びません");

        context.SetRefreshing(true);
        ProcessPending();
        Check.Equal("更新中...", (string)refresh.Header, "取得中であることが右クリックメニューに表示されません");
        Check.True(!refresh.IsEnabled, "取得中に右クリックから重ねて更新できます");

        context.SetRefreshing(false);
        ProcessPending();
        Check.Equal("今すぐ更新", (string)refresh.Header, "取得完了後に右クリックメニューの文言が戻りません");
        Check.True(refresh.IsEnabled, "取得完了後に右クリックから更新できません");
        Console.WriteLine("成功: サイド表示UI: 右クリックメニューからの手動更新・取得中の表示と二重操作の防止");
    }

    private static void AssertRenderedSlots(
        Border[] surfaces,
        FrameworkElement container,
        (AiServiceType Service, double Percent, string DisplayText, double LogoOpacity, bool ExpectEmptyRedTrack)[] expected,
        string scenario)
    {
        Check.Equal(expected.Length, surfaces.Length, $"{scenario}: 描画件数が一致しません");
        var emptyRedTrack = Color.FromArgb(0x78, 0xEF, 0x44, 0x44);

        for (int i = 0; i < expected.Length; i++)
        {
            var surface = surfaces[i];
            var item = (AiUsageItem)surface.DataContext;
            var exp = expected[i];
            Check.Equal(exp.Service, item.ServiceType, $"{scenario}: {i + 1}番目のサービスが上段の順序と一致しません");

            var ring = DetailViewChecks.Descendants<CircularProgressBar>(surface).Single(x => x.Name == "DockedLimitRing");
            var logo = DetailViewChecks.Descendants<ContentPresenter>(surface).Single(x => x.Name == "DockedServiceLogo");
            var pctText = DetailViewChecks.Descendants<TextBlock>(surface).Single(x => x.Name == "DockedPercentText");
            var renderedText = new TextRange(pctText.ContentStart, pctText.ContentEnd).Text;

            Check.Equal(exp.Percent, ring.Percentage, $"{scenario}: {item.DisplayName}の円グラフ割合が一致しません");
            Check.Equal(exp.DisplayText, renderedText, $"{scenario}: {item.DisplayName}の1行残量テキストが一致しません");
            Check.True(Math.Abs(logo.Opacity - exp.LogoOpacity) < 0.01,
                $"{scenario}: {item.DisplayName}のアイコン不透明度が期待と一致しません ({logo.Opacity:F2})");
            var trackColor = ((SolidColorBrush)ring.TrackBrush).Color;
            Check.Equal(exp.ExpectEmptyRedTrack, trackColor == emptyRedTrack,
                $"{scenario}: {item.DisplayName}の0%赤トラック表示が期待と一致しません");

            // 各スロットとテキストが 40x146 バーの内側に収まっていること
            var bounds = surface.TransformToAncestor(container).TransformBounds(new Rect(0, 0, surface.ActualWidth, surface.ActualHeight));
            Check.True(bounds.Left >= 0 && bounds.Right <= container.ActualWidth + 0.5 &&
                       bounds.Top >= 0 && bounds.Bottom <= container.ActualHeight + 0.5,
                $"{scenario}: {item.DisplayName}がサイドバー領域からはみ出しています ({bounds})");

            var textBounds = pctText.TransformToAncestor(surface).TransformBounds(new Rect(0, 0, pctText.ActualWidth, pctText.ActualHeight));
            Check.True(textBounds.Width <= surface.ActualWidth + 0.5 && textBounds.Bottom <= surface.ActualHeight + 0.5,
                $"{scenario}: {item.DisplayName}の文字がはみ出しています: '{renderedText}' ({textBounds})");
        }
    }

    private static Window LoadMainWindowTemplate()
    {
        var document = XDocument.Load(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../MainWindow.xaml")));
        var source = document.Root!;
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        source.Attribute(x + "Class")!.Remove();
        source.SetAttributeValue("Icon", "pack://application:,,,/AIUsageChecker;component/assets/app.ico");
        foreach (var attribute in source.Attributes().Where(attribute => attribute.IsNamespaceDeclaration))
            if (attribute.Value.StartsWith("clr-namespace:") && !attribute.Value.Contains(";assembly="))
                attribute.Value += ";assembly=AIUsageChecker";
        foreach (var element in source.DescendantsAndSelf())
        {
            if (element.Name.NamespaceName.StartsWith("clr-namespace:") && !element.Name.NamespaceName.Contains(";assembly="))
                element.Name = XName.Get(element.Name.LocalName, element.Name.NamespaceName + ";assembly=AIUsageChecker");
            foreach (var attribute in element.Attributes().Where(attribute =>
                         attribute.Name.LocalName is "Click" or "MouseLeftButtonDown" or "MouseLeftButtonUp" or "MouseMove").ToArray())
                attribute.Remove();
            if (element.Name.LocalName == "BitmapImage")
                element.SetAttributeValue("UriSource", "pack://application:,,,/AIUsageChecker;component/assets/icon-images.png");
        }
        using var reader = document.CreateReader();
        return (Window)XamlReader.Load(reader);
    }

    private static void SaveImage(FrameworkElement view, string filename)
    {
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(view.ActualWidth),
            (int)Math.Ceiling(view.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(view);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        var path = Path.Combine(AppContext.BaseDirectory, filename);
        using var stream = File.Create(path);
        encoder.Save(stream);
        Console.WriteLine($"サイド表示の描画確認: {path}");
    }

    private sealed class DockedMainWindowContext : ViewModelBase
    {
        public ObservableCollection<AiUsageItem> Items { get; }
        public ObservableCollection<AiUsageItem> DockedItems { get; } = new();
        public bool IsDocked => true;
        public bool IsAlwaysOnTop => false;
        public bool IsStartupLoading => false;
        public bool IsDetailOpen => false;
        public bool IsRecommendationEnabled => false;
        public bool IsSpeedMeterEnabled => true;
        public bool IsRecommendationDetailVisible => false;
        public string StatusText => "同期完了";
        public bool IsRefreshing { get; private set; }
        public int RefreshCount { get; private set; }
        public RelayCommand RefreshAllCommand { get; }
        public CliUpdateNotificationViewModel CliUpdates { get; }
        public RecommendationSettingsViewModel RecommendationSettingsVm { get; } = new(new RecommendationSettings(), () => { });

        public DockedMainWindowContext()
        {
            RefreshAllCommand = new RelayCommand(() => RefreshCount++, () => !IsRefreshing);
            CliUpdates = new CliUpdateNotificationViewModel(new AppSettings(), () => { },
                _ => Task.FromResult(true), () => true, _ => { }, _ => { });
            Items = InitialCatalogFactory.CreateInitialServices(["GPT/Codex", "Antigravity", "Grok", "Claude", "Copilot"]);
            Items.CollectionChanged += (_, _) => SyncDockedItems();

            ConfigureItem(AiServiceType.GPT, "5時間制限", 85, "15:00 リセット", "週次制限", 70, "12/30 09:00 リセット");
            ConfigureItem(AiServiceType.Gemini, "5時間制限", 42, "14:20 リセット", "週次制限", 65, "12/31 12:00 リセット");
            ConfigureItem(AiServiceType.Grok, "週次制限", 72, "12/29 21:53 リセット", null, 0, null);
            ConfigureItem(AiServiceType.Copilot, "プレミアム要求", 96, "01/01 09:00 リセット", null, 0, null);

            var claude = Items.Single(i => i.ServiceType == AiServiceType.Claude);
            claude.IsDataLoaded = true;
            claude.CliInfo.IsInstalled = true;
            claude.CliInfo.IsLoggedIn = true;
            claude.CliInfo.IsSubscribed = false;
            claude.CliInfo.IsBusy = false;
            claude.PrimaryLimit.Title = "契約ステータス";
            claude.PrimaryLimit.RemainingPercent = 0;
            claude.PrimaryLimit.CustomDisplayPercentText = "--";
            claude.PrimaryLimit.ResetTimeText = "未契約";
            claude.UpdateStatusAndCheckRecovery();

            SyncDockedItems();
        }

        public void SetRefreshing(bool value)
        {
            IsRefreshing = value;
            OnPropertyChanged(nameof(IsRefreshing));
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }

        public void ReorderForStateChecks()
        {
            var gpt = Items.Single(i => i.ServiceType == AiServiceType.GPT);
            gpt.PrimaryLimit.RemainingPercent = 0;
            gpt.UpdateStatusAndCheckRecovery();

            int claudeIndex = Items.IndexOf(Items.Single(i => i.ServiceType == AiServiceType.Claude));
            Items.Move(claudeIndex, 1);
            int copilotIndex = Items.IndexOf(Items.Single(i => i.ServiceType == AiServiceType.Copilot));
            Items.Move(copilotIndex, 2);
        }

        private void ConfigureItem(AiServiceType service, string primaryTitle, double primaryPct, string primaryReset,
            string? secondaryTitle, double secondaryPct, string? secondaryReset)
        {
            var item = Items.Single(i => i.ServiceType == service);
            item.IsDataLoaded = true;
            item.CliInfo.IsInstalled = true;
            item.CliInfo.IsLoggedIn = true;
            item.CliInfo.IsSubscribed = true;
            item.CliInfo.IsBusy = false;
            item.PrimaryLimit.Title = primaryTitle;
            item.PrimaryLimit.RemainingPercent = primaryPct;
            item.PrimaryLimit.CustomDisplayPercentText = null;
            item.PrimaryLimit.ResetTimeText = primaryReset;
            if (secondaryTitle != null)
            {
                item.SecondaryLimit ??= new UsageLimitInfo();
                item.SecondaryLimit.Title = secondaryTitle;
                item.SecondaryLimit.RemainingPercent = secondaryPct;
                item.SecondaryLimit.CustomDisplayPercentText = null;
                item.SecondaryLimit.ResetTimeText = secondaryReset ?? "";
            }
            else
            {
                item.SecondaryLimit = null;
            }
            item.UpdateStatusAndCheckRecovery();
        }

        private void SyncDockedItems() => MainViewModel.SyncDockedItems(Items, DockedItems);
    }
}
