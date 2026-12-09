using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Platform.Storage;
using ClassIsland.AISmartClass.Controls;
using ClassIsland.AISmartClass.Models;
using ClassIsland.AISmartClass.Services;
using ClassIsland.AISmartClass.Services.Assistant;
using ClassIsland.AISmartClass.Services.NotificationProviders;
using FluentAvalonia.UI.Controls;

namespace ClassIsland.AISmartClass.Views;

public partial class WelcomeWizard : Window
{
    private int _currentStep;
    private string _chosenPath = "";
    private ApiProviderPreset? _selectedPreset;
    private bool _customMode;
    private bool _platformListInitialized;
    private bool _completionNotified;
    private bool _reminderSettingsInitialized;
    private bool _pluginListInitialized;
    private bool _personaSelectorInitialized;
    private string _featureScope = WelcomeFeatureScope.Full;
    private (bool Master, bool BeforeSchool, bool BeforeClass, bool AfterSchool, bool ClassChange, bool MusicIsland) _reminderDefaults;
    private const string WizardCustomPersonaId = "__custom__";
    private SmartClassNotifierSettings _welcomeReminderSettings = new();
    private DispatcherTimer? _welcomeAnimationTimer;
    private readonly WizardContentEntrance _contentEntrance = new();
    private readonly WizardPageTransition _transition = new();
    private DispatcherTimer? _completionAnimationTimer;
    private AISettings _settings = new();
    private ToastHostControl? _toast;

    // 图片识别不支持提醒：整个向导只弹一次，避免反复打断
    private bool _visionWarned;
    private TaskCompletionSource<bool>? _visionWarningCompletion;

    // DeepSeek 官方联网：开关随接口地址出现，回填时避免把设置写脏
    private bool _syncingDeepSeekWeb;

    // 导航防抖：上次导航时间，200ms 内的重复点击被忽略
    private DateTime _lastNavigateTime = DateTime.MinValue;
    private const int NavigateDebounceMs = 200;

    private static readonly List<string> StepNames = new() { "开始", "功能预览", "接入 AI", "填写配置", "语气与角色", "功能选择", "贴心提醒", "完成" };

    // 按钮动画：颜色瞬时切换（无 BrushTransition 避免闪烁），代码仅处理缩放
    private readonly List<Button> _animatedButtons = new();
    private readonly Dictionary<Button, ScaleTransform> _buttonTransforms = new();
    private readonly Dictionary<Button, DispatcherTimer> _buttonTimers = new();
    private const double PressScale = 0.98;

    // 封面打字机效果：逐字输出 "AIIsland"，打完后光标闪烁
    private const string HeroTitleText = "AIIsland";
    private const double TypingStartDelay = 620;      // 等 logo 入场稳定后再开始敲字
    private const double TypingCharInterval = 105;    // 每个字符间隔
    private const int HeroTitleLength = 8;            // "AIIsland".Length，const 表达式不能用 .Length
    private const double TypingEndDelay = TypingStartDelay + TypingCharInterval * HeroTitleLength;
    private const double CaretBlinkPeriod = 1100;     // 光标一次明暗完整周期

    public event Action<AISettings>? WizardCompleted;
    private readonly AssistantWelcomeStartup? _startupWelcome;
    private CancellationTokenSource? _agentOffer;
    private bool _agentIntroductionAvailable;
    private Action<AISettings>? _saveModelSetup;

    internal void EnableAgentIntroduction()
    {
        _agentIntroductionAvailable = true;
        UpdateButtons();
    }

    public WelcomeWizard()
    {
        InitializeComponent();
        _toast = this.FindControl<ToastHostControl>("Toast");
        WireVisionStatus();
        WireDeepSeekWebOption();
        BuildStepIndicator();
        NavigateTo(1);
    }

    internal WelcomeWizard(AssistantWelcomeStartup startupWelcome) : this() => _startupWelcome = startupWelcome;

    internal WelcomeWizard(AssistantWelcomeStartup startupWelcome, AISettings existingSettings)
        : this(existingSettings) => _startupWelcome = startupWelcome;

    /// <summary>右下角轻提示，与设置页保持一致。</summary>
    private void ShowToast(string message, ToastKind kind = ToastKind.Info, int? durationMs = null)
        => _toast?.Show(message, kind, durationMs);

    internal void ShowSaveFailure()
    {
        _completionNotified = false;
        ShowToast("无法保存欢迎向导设置，请检查配置目录后重试。", ToastKind.Error);
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        RegisterButtonAnimations(this);
    }

    private void RegisterButtonAnimations(Visual root)
    {
        if (root is Button btn && !_animatedButtons.Contains(btn))
        {
            _animatedButtons.Add(btn);
            var st = new ScaleTransform(1.0, 1.0);
            _buttonTransforms[btn] = st;
            btn.RenderTransform = st;
            btn.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);

            btn.PointerPressed += (_, _) => AnimateScale(btn, PressScale);
            btn.PointerReleased += (_, _) => AnimateScale(btn, 1.0);
            btn.PointerExited += (_, _) => AnimateScale(btn, 1.0);
            btn.PointerCaptureLost += (_, _) => AnimateScale(btn, 1.0);
        }
        foreach (var child in root.GetVisualChildren())
            RegisterButtonAnimations(child);
    }

    private void AnimateScale(Button btn, double target)
    {
        // 取消上一个未完成的 timer，避免多个 timer 同时写 ScaleTransform
        if (_buttonTimers.TryGetValue(btn, out var oldTimer))
        {
            oldTimer.Stop();
            _buttonTimers.Remove(btn);
        }

        if (!_buttonTransforms.TryGetValue(btn, out var st))
        {
            st = new ScaleTransform(1.0, 1.0);
            _buttonTransforms[btn] = st;
            btn.RenderTransform = st;
        }

        var cur = st.ScaleX;
        if (Math.Abs(cur - target) < 0.001) return;

        var steps = 5;
        var elapsed = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _buttonTimers[btn] = timer;

        timer.Tick += (_, _) =>
        {
            elapsed++;
            var t = (double)elapsed / steps;
            t = t * t * (3 - 2 * t);
            var s = cur + (target - cur) * t;
            // 修改现有对象的属性，不创建新 ScaleTransform（避免渲染闪烁）
            st.ScaleX = s;
            st.ScaleY = s;
            if (elapsed >= steps)
            {
                timer.Stop();
                _buttonTimers.Remove(btn);
            }
        };
        timer.Start();
    }

    public WelcomeWizard(AISettings existingSettings) : this()
    {
        _settings = existingSettings;
        ManualEndpointBox.Text = existingSettings.Endpoint;
        ManualModelBox.Text = existingSettings.Model;
        ManualKeyBox.Text = existingSettings.ApiKey;
        RecommendedEndpointBox.Text = existingSettings.Endpoint;
        RecommendedModelBox.Text = existingSettings.Model;
        RecommendedKeyBox.Text = existingSettings.ApiKey;
    }

    internal static WelcomeWizard ForModelSetup(AISettings draft, Action<AISettings> save)
    {
        var wizard = new WelcomeWizard(draft) { Title = "为岛上助手接入 AI", _saveModelSetup = save };
        wizard.PathOfflineBtn.IsVisible = false;
        wizard.NavigateTo(3);
        return wizard;
    }

    private void StartWelcomeAnimation()
    {
        StopWelcomeAnimation();

        var riseItems = new (Control Control, double Delay, double Distance)[]
        {
            (HeroTitleRow, TypingStartDelay - 120, 14),
            (HeroSubtitle, TypingEndDelay + 60, 16)
        };

        HeroTitle.Text = string.Empty;
        HeroCaret.Opacity = 0;

        foreach (var item in riseItems)
        {
            item.Control.Opacity = 0;
            item.Control.RenderTransform = new TranslateTransform(0, item.Distance);
        }

        HeroVisual.Opacity = 0;
        HeroVisual.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
        var visualScale = new ScaleTransform(0.82, 0.82);
        HeroVisual.RenderTransform = visualScale;

        var characterOffset = new TranslateTransform(0, 14);
        HeroCharacter.RenderTransform = characterOffset;

        var startedAt = Environment.TickCount64;
        _welcomeAnimationTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _welcomeAnimationTimer.Tick += (_, _) =>
        {
            var elapsed = Environment.TickCount64 - startedAt;

            foreach (var item in riseItems)
            {
                var progress = EaseOutCubic(Progress(elapsed, item.Delay, 420));
                item.Control.Opacity = progress;
                if (item.Control.RenderTransform is TranslateTransform transform)
                    transform.Y = item.Distance * (1 - progress);
            }

            var visualProgress = Progress(elapsed, 40, 620);
            var visualEase = EaseOutBack(visualProgress);
            HeroVisual.Opacity = EaseOutCubic(visualProgress);
            visualScale.ScaleX = visualScale.ScaleY = 0.82 + 0.18 * visualEase;

            // 图标仅做一次入场上移，入场结束后固定不动
            characterOffset.Y = 14 * (1 - visualEase);

            UpdateTypewriter(elapsed);
        };
        _welcomeAnimationTimer.Start();
    }

    /// <summary>
    /// 按经过时间推进封面标题的打字机效果。
    /// 打字阶段：光标常亮并跟着字符走；打完后：光标进入平滑闪烁。
    /// </summary>
    private void UpdateTypewriter(long elapsed)
    {
        if (elapsed < TypingStartDelay)
        {
            HeroTitle.Text = string.Empty;
            // 敲字前先让光标露出来，暗示"马上要打字了"
            HeroCaret.Opacity = EaseOutCubic(Progress(elapsed, TypingStartDelay - 260, 240));
            return;
        }

        var typed = (int)Math.Floor((elapsed - TypingStartDelay) / TypingCharInterval) + 1;
        typed = Math.Clamp(typed, 0, HeroTitleText.Length);

        if (HeroTitle.Text?.Length != typed)
            HeroTitle.Text = HeroTitleText[..typed];

        if (typed < HeroTitleText.Length)
        {
            HeroCaret.Opacity = 1;
            return;
        }

        // 打完了，光标转入闪烁。用 sin 做平滑呼吸而不是硬切换，视觉上更贵一点
        var since = elapsed - TypingEndDelay;
        var wave = (Math.Sin(since / CaretBlinkPeriod * Math.PI * 2) + 1) / 2;
        HeroCaret.Opacity = 0.12 + wave * 0.88;
    }

    private void StopWelcomeAnimation()
    {
        _welcomeAnimationTimer?.Stop();
        _welcomeAnimationTimer = null;

        // 中断时把标题补全，避免停在残缺状态
        HeroTitle.Text = HeroTitleText;
        HeroCaret.Opacity = 1;
    }

    private static double Progress(long elapsed, double delay, double duration)
        => Math.Clamp((elapsed - delay) / duration, 0, 1);

    private static double EaseOutCubic(double value)
        => 1 - Math.Pow(1 - value, 3);

    private static double EaseOutBack(double value)
    {
        const double overshoot = 1.70158;
        var shifted = value - 1;
        return 1 + (overshoot + 1) * Math.Pow(shifted, 3) + overshoot * Math.Pow(shifted, 2);
    }

    /// <summary>
    /// 完成页图标的收尾动画：光环由小到大铺开，图标带回弹落位，之后维持极轻的呼吸感。
    /// </summary>
    private void StartCompletionAnimation()
    {
        StopCompletionAnimation();

        DonePanel.RenderTransformOrigin = DoneHalo.RenderTransformOrigin =
            DoneIcon.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);

        var haloScale = new ScaleTransform(0.6, 0.6);
        var iconScale = new ScaleTransform(0.7, 0.7);
        DoneHalo.RenderTransform = haloScale;
        DoneIcon.RenderTransform = iconScale;
        DoneHalo.Opacity = 0;
        DoneIcon.Opacity = 0;

        var startedAt = Environment.TickCount64;
        _completionAnimationTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _completionAnimationTimer.Tick += (_, _) =>
        {
            var elapsed = Environment.TickCount64 - startedAt;

            var haloProgress = Progress(elapsed, 40, 480);
            DoneHalo.Opacity = EaseOutCubic(haloProgress);
            haloScale.ScaleX = haloScale.ScaleY = 0.6 + 0.4 * EaseOutBack(haloProgress);

            var iconProgress = Progress(elapsed, 140, 520);
            DoneIcon.Opacity = EaseOutCubic(iconProgress);

            if (elapsed < 900)
            {
                iconScale.ScaleX = iconScale.ScaleY = 0.7 + 0.3 * EaseOutBack(iconProgress);
            }
            else
            {
                var phase = (elapsed - 900) / 1000.0;
                var breathe = Math.Sin(phase * Math.PI * 2 / 3.4);
                iconScale.ScaleX = iconScale.ScaleY = 1 + breathe * 0.014;
                haloScale.ScaleX = haloScale.ScaleY = 1 - breathe * 0.01;
            }
        };
        _completionAnimationTimer.Start();
    }

    private void StopCompletionAnimation()
    {
        _completionAnimationTimer?.Stop();
        _completionAnimationTimer = null;
    }

    private void BuildStepIndicator()
    {
        for (var i = 0; i < StepNames.Count; i++)
        {
            var idx = i;
            var number = i + 1;

            if (i > 0)
            {
                var connector = new Border
                {
                    Width = 24, Height = 1,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    Tag = $"connector-{i}"
                };
                connector.Classes.Add("step-connector");
                StepIndicator.Children.Add(connector);
            }

            var numberText = new TextBlock
            {
                Text = number.ToString(), FontSize = 12, FontWeight = FontWeight.SemiBold,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            numberText.Classes.Add("step-number");

            var dot = new Border
            {
                Width = 24, Height = 24, CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(2),
                Child = numberText,
                Tag = number
            };
            dot.Classes.Add("step-dot");
            ToolTip.SetTip(dot, StepNames[idx]);
            StepIndicator.Children.Add(dot);
        }
    }

    private void UpdateStepIndicator(int step)
    {
        foreach (var child in StepIndicator.Children)
        {
            if (child is Border connector && connector.Tag is string connectorTag &&
                connectorTag.StartsWith("connector-") &&
                int.TryParse(connectorTag[10..], out var connectorStep))
            {
                connector.Classes.Set("completed", connectorStep < step);
                continue;
            }

            if (child is not Border dot || dot.Tag is not int n) continue;
            var numberText = dot.Child as TextBlock;

            dot.Classes.Remove("completed");
            dot.Classes.Remove("current");
            numberText?.Classes.Remove("completed");
            numberText?.Classes.Remove("current");

            if (n < step)
            {
                dot.Classes.Add("completed");
                numberText?.Classes.Add("completed");
            }
            else if (n == step)
            {
                dot.Classes.Add("current");
                numberText?.Classes.Add("current");
            }
        }

        StepIndicator.IsVisible = step > 1;
        StepLabel.IsVisible = step > 1;
        StepLabel.Text = $"{StepNames[step - 1]}  ·  第 {step} 步，共 {StepNames.Count} 步";
    }

    private Border? GetPage(int step)
    {
        return step switch
        {
            1 => Page1,
            2 => Page2,
            3 => Page3,
            4 => _chosenPath switch
            {
                "manual" => Page4Manual,
                "recommended" => Page4Recommended,
                _ => Page4Recommended
            },
            5 => PagePreferences,
            6 => PageFeatureScope,
            7 => PagePluginAuth,
            8 => Page5,
            _ => null
        };
    }

    /// <summary>
    /// 所有页面控件列表（用于导航时统一隐藏）。
    /// </summary>
    private IEnumerable<Border> AllPages => new[]
    {
        Page1, Page2, Page3, Page4Manual, Page4Recommended, PagePreferences, PageFeatureScope, PagePluginAuth, Page5
    };

    private void NavigateTo(int step, bool forward = true)
    {
        _contentEntrance.Stop();
        if (step != 6) StopCompletionAnimation();

        // ★ 中断旧动画：Stop timer + 把所有页面归零
        // 这样旧动画的中间状态不会残留，新动画从干净状态开始
        if (_transition.IsRunning)
        {
            _transition.Finish();
            foreach (var p in AllPages)
            {
                p.IsVisible = false;
                p.IsHitTestVisible = true;
                p.Opacity = 0;
                p.RenderTransform = null;
            }
        }

        var oldPage = GetPage(_currentStep);
        var newPage = GetPage(step);

        _currentStep = step;
        UpdateStepIndicator(step);
        UpdateButtons();

        PageScrollViewer.Offset = Vector.Zero;

        if (newPage == null) return;

        // 先完成插件检测和动态控件创建，再开始页面过渡，避免动画期间发生布局重排。
        if (step == 6) ApplyFeatureScope();
        if (step == 7) UpdatePluginAuthSelection();
        // 推荐平台列表同理：先填数据把高度定下来，动画期间不再变尺寸。
        if (step == 4 && _chosenPath == "recommended") PopulatePlatformList();

        // 确保 oldPage 处于完全可见状态（动画中断或异常状态修复）
        if (oldPage != null && oldPage != newPage)
        {
            if (!oldPage.IsVisible || oldPage.Opacity < 0.99)
            {
                oldPage.IsVisible = true;
                oldPage.Opacity = 1;
                oldPage.RenderTransform = null;
            }
            _transition.Start(oldPage, newPage, forward);
        }
        else
        {
            // 同一页面或无 oldPage，直接显示
            foreach (var p in AllPages)
            {
                p.IsVisible = false;
                p.Opacity = 0;
                p.RenderTransform = null;
            }
            newPage.IsVisible = true;
            newPage.Opacity = 1;
            newPage.RenderTransform = null;
        }

        if (step == 1)
            StartWelcomeAnimation();
        else
        {
            StopWelcomeAnimation();
            _contentEntrance.Start(newPage.Child);
        }
        if (step == 3) UpdatePathSelection();
        if (step == 4) UpdateVisionStatus();
        if (step == 5)
        {
            UpdateToneSelection();
            InitializePersonaSelector();
        }
        if (step == 8)
        {
            BuildCompletePage();
            StartCompletionAnimation();
        }
    }

    private void UpdateButtons()
    {
        var isLast = _currentStep == StepNames.Count;
        var isFirst = _currentStep == 1;
        var isApiStep = _currentStep == 4;

        AgentIntroductionButton.IsVisible = isLast && _agentIntroductionAvailable;
        if (_saveModelSetup != null)
        {
            StepIndicator.IsVisible = false;
            StepLabel.Text = isApiStep ? "填写模型配置" : "选择接入方式";
            PrevBtn.IsVisible = isApiStep;
            SkipBtn.IsVisible = false;
            NextBtn.IsVisible = isApiStep;
            NextBtn.Content = "保存并返回";
            return;
        }

        PrevBtn.IsVisible = !isFirst;
        SkipBtn.IsVisible = isApiStep || _currentStep is 5 or 6 or 7;
        NextBtn.IsVisible = !(_currentStep == 3);
        NextBtn.Content = isLast
            ? "开始使用"
            : isFirst
                ? "开始设置"
                : isApiStep || _currentStep is 5 or 7
                    ? "保存并继续"
                    : "下一步";
    }

    // ---- 事件 ----

    /// <summary>防抖检查：距上次导航不足 200ms 则忽略点击。</summary>
    private bool IsDebounced => (DateTime.Now - _lastNavigateTime).TotalMilliseconds < NavigateDebounceMs;

    private void OnPathManualClicked(object? sender, RoutedEventArgs e)
    {
        if (IsDebounced) return;
        _lastNavigateTime = DateTime.Now;
        _chosenPath = "manual";
        UpdatePathSelection();
        NavigateTo(4);
    }

    private void OnPathRecommendedClicked(object? sender, RoutedEventArgs e)
    {
        if (IsDebounced) return;
        _lastNavigateTime = DateTime.Now;
        _chosenPath = "recommended";
        UpdatePathSelection();
        NavigateTo(4);
    }

    private void OnPathOfflineClicked(object? sender, RoutedEventArgs e)
    {
        if (IsDebounced) return;
        _lastNavigateTime = DateTime.Now;
        _chosenPath = "offline";
        UpdatePathSelection();
        SaveWizardBasics();
        NavigateTo(5);
    }

    /// <summary>同步第 3 页四个配置方式卡片的选中态，便于用户退回时看到上次的选择。</summary>
    private void UpdatePathSelection()
    {
        SetSelectedState(PathRecommendedBtn, _chosenPath == "recommended");
        SetSelectedState(PathManualBtn, _chosenPath == "manual");
        SetSelectedState(PathImportBtn, _chosenPath == "import");
        SetSelectedState(PathOfflineBtn, _chosenPath == "offline");
    }

    private async void OnPathImportClicked(object? sender, RoutedEventArgs e)
    {
        if (IsDebounced) return;
        _lastNavigateTime = DateTime.Now;

        try
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "导入已有配置",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("JSON 文件") { Patterns = new[] { "*.json" } }
                }
            });

            if (files.Count == 0) return;

            await using var stream = await files[0].OpenReadAsync();
            using var reader = new System.IO.StreamReader(stream, System.Text.Encoding.UTF8);
            var json = await reader.ReadToEndAsync();
            if (string.IsNullOrWhiteSpace(json))
            {
                ShowToast("选中的文件是空的，请选择有效的配置文件", ToastKind.Error);
                return;
            }

            AISettings? imported;
            try
            {
                imported = System.Text.Json.JsonSerializer.Deserialize<AISettings>(json,
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            }
            catch (System.Text.Json.JsonException)
            {
                ShowToast("选中的文件不是有效的 AIIsland 配置文件", ToastKind.Error);
                return;
            }

            if (imported == null)
            {
                ShowToast("配置文件为空或格式不正确", ToastKind.Error);
                return;
            }

            if (_saveModelSetup != null)
            {
                var oldSettings = _settings;
                _settings = imported;
                _chosenPath = "import";
                if (!SaveModelSetup()) _settings = oldSettings;
                return;
            }

            _settings = imported;
            _chosenPath = "import";
            UpdatePathSelection();
            SaveWizardBasics();

            // 同步到手动/推荐输入框，便于用户继续编辑
            ManualEndpointBox.Text = _settings.Endpoint;
            ManualModelBox.Text = _settings.Model;
            ManualKeyBox.Text = _settings.ApiKey;
            RecommendedEndpointBox.Text = _settings.Endpoint;
            RecommendedModelBox.Text = _settings.Model;
            RecommendedKeyBox.Text = _settings.ApiKey;

            NavigateTo(5);
            ShowToast("已导入配置", ToastKind.Success);
        }
        catch (Exception ex)
        {
            // 用户选错文件属于可预期的操作失误，记警告即可，不必上报为错误
            Logger.Warn($"欢迎向导导入配置失败: {ex.Message}");
            ShowToast($"导入失败：{ex.Message}", ToastKind.Error);
        }
    }

    private void OnPrevClicked(object? sender, RoutedEventArgs e)
    {
        if (IsDebounced) return;
        _lastNavigateTime = DateTime.Now;
        if (_currentStep <= 1) return;
        if (_currentStep == 7)
        {
            NavigateTo(6, false);
            return;
        }
        if (_currentStep == 6)
        {
            NavigateTo(5, false);
            return;
        }
        if (_currentStep == 5 && (_chosenPath == "offline" || _chosenPath == "import"))
        {
            NavigateTo(3, false);
            return;
        }
        if (_currentStep == 5 && (_chosenPath == "manual" || _chosenPath == "recommended"))
        {
            NavigateTo(4, false);
            return;
        }
        if (_currentStep == 4)
        {
            NavigateTo(3, false);
            return;
        }
        NavigateTo(_currentStep - 1, false);
    }

    private async void OnNextClicked(object? sender, RoutedEventArgs e)
    {
        if (IsDebounced || _agentOffer != null) return;
        _lastNavigateTime = DateTime.Now;
        if (_currentStep == 3)
        {
            if (_chosenPath == "offline" || _chosenPath == "import")
            {
                SaveWizardBasics();
                NavigateTo(5);
            }
            else if (_chosenPath == "manual" || _chosenPath == "recommended")
            {
                NavigateTo(4);
            }
            else
            {
                ShowToast("请先选择一种配置方式", ToastKind.Error);
            }
            return;
        }

        if (_currentStep == 4)
        {
            if (_chosenPath == "manual")
            {
                _settings.Endpoint = ManualEndpointBox.Text?.Trim() ?? "";
                _settings.ApiKey = ManualKeyBox.Text?.Trim() ?? "";
                _settings.Model = ManualModelBox.Text?.Trim() ?? "";
            }
            else if (_chosenPath == "recommended")
            {
                _settings.Endpoint = RecommendedEndpointBox.Text?.Trim() ?? "";
                _settings.ApiKey = RecommendedKeyBox.Text?.Trim() ?? "";
                _settings.Model = RecommendedModelBox.Text?.Trim() ?? "";
            }
            // 换成了其他平台就不该继续带着 DeepSeek 官方联网，避免设置页出现无效开关
            if (!IsDeepSeekEndpoint(_settings.Endpoint)) _settings.EnableDeepSeekSearchFallback = false;
            if (_saveModelSetup != null)
            {
                SaveModelSetup();
                return;
            }
            SaveWizardBasics();

            // 模型明确不支持图片时先提醒一次，再进入下一步（用户确认后才继续）
            try
            {
                await MaybeWarnUnsupportedVisionAsync();
            }
            catch (Exception ex)
            {
                Logger.Error($"[欢迎向导] 图片识别提醒失败: {ex.Message}");
            }

            NavigateTo(5);
            return;
        }

        if (_currentStep == 5)
        {
            SaveWizardBasics();
            NavigateTo(6);
            return;
        }

        if (_currentStep == 6)
        {
            ApplyFeatureScope();
            NavigateTo(7);
            return;
        }

        if (_currentStep == 7)
        {
            SavePluginAuthSettings();
            NavigateTo(8);
            return;
        }

        if (_currentStep == 8)
        {
            if (!_completionNotified)
            {
                BuildCompletePage();
                if (!_completionNotified) return;
            }
            var openAgent = _startupWelcome is { HasSeenAgent: false } && await AskToOpenAgentAsync();
            if (IsVisible) FinishWelcome(openAgent);
            return;
        }

        if (_currentStep < StepNames.Count)
            NavigateTo(_currentStep + 1);
    }

    private void OnSkipClicked(object? sender, RoutedEventArgs e)
    {
        if (IsDebounced) return;
        _lastNavigateTime = DateTime.Now;
        if (_currentStep == 3)
        {
            _chosenPath = "offline";
            SaveWizardBasics();
            NavigateTo(5);
        }
        else if (_currentStep == 4)
        {
            SaveWizardBasics();
            NavigateTo(5);
        }
        else if (_currentStep == 5)
        {
            SaveWizardBasics();
            NavigateTo(6);
        }
        else if (_currentStep == 6)
        {
            _featureScope = WelcomeFeatureScope.Full;
            ApplyFeatureScope();
            NavigateTo(7);
        }
        else if (_currentStep == 7)
        {
            SavePluginAuthSettings();
            NavigateTo(8);
        }
    }

    private void OnCustomToggleClicked(object? sender, RoutedEventArgs e)
    {
        _customMode = !_customMode;
        CustomToggleBtn.Content = _customMode
            ? "- 已启用自定义，请手动填写地址和模型"
            : "+ 自定义（本地部署 / API 中转站）";

        if (_customMode)
        {
            _selectedPreset = null;
            PlatformListBox.SelectedIndex = -1;
            RecommendedEndpointBox.Text = "";
            RecommendedModelBox.Text = "";
            ShowToast("已切换到自定义模式", ToastKind.Info);
        }
    }

    private void OnOpenConsoleClicked(object? sender, RoutedEventArgs e)
    {
        var url = _selectedPreset?.ConsoleUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            ShowToast(_customMode
                ? "自定义模式没有固定注册链接，请打开你的本地部署或中转站后台"
                : "请先选择一个平台", ToastKind.Error);
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ShowToast($"无法打开链接：{ex.Message}", ToastKind.Error);
        }
    }

    // ---- 推荐平台列表 ----

    private void PopulatePlatformList()
    {
        if (!_platformListInitialized)
        {
            PlatformListBox.ItemsSource = ApiProviderPreset.All;
            PlatformListBox.SelectionChanged += OnPlatformSelected;
            _platformListInitialized = true;
        }

        if (_selectedPreset == null && !_customMode)
            PlatformListBox.SelectedIndex = -1;
    }

    private void OnPlatformSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (PlatformListBox.SelectedItem is ApiProviderPreset preset)
        {
            _selectedPreset = preset;
            _customMode = false;
            CustomToggleBtn.Content = "+ 自定义（本地部署 / API 中转站）";
            RecommendedEndpointBox.Text = preset.Endpoint;
            RecommendedModelBox.Text = preset.Model;
        }
    }

    private async void OnManualFetchModelsClicked(object? sender, RoutedEventArgs e)
    {
        await FetchModelsAsync(ManualEndpointBox, ManualKeyBox, ManualModelBox,
            _toast, ManualFetchModelsBtn);
    }

    private async void OnRecommendedFetchModelsClicked(object? sender, RoutedEventArgs e)
    {
        await FetchModelsAsync(RecommendedEndpointBox, RecommendedKeyBox, RecommendedModelBox,
            _toast, RecommendedFetchModelsBtn);
    }

    /// <summary>读取当前填写地址的模型列表，并在按钮下方弹出选择列表。</summary>
    private async System.Threading.Tasks.Task FetchModelsAsync(
        TextBox endpointBox, TextBox keyBox, TextBox modelBox,
        ToastHostControl? toast, Button? button)
    {
        var endpoint = endpointBox.Text?.Trim() ?? "";
        var apiKey = keyBox.Text?.Trim() ?? "";
        if (endpoint.Length == 0)
        {
            toast?.Show("请先填写 API 地址", ToastKind.Error);
            return;
        }

        if (apiKey.Length == 0)
        {
            toast?.Show("请先填写 API Key", ToastKind.Error);
            return;
        }

        var originalContent = button?.Content;
        if (button != null) BusyContent.Begin(button, 14);

        toast?.Show("正在读取模型列表...", ToastKind.Info, 0);

        try
        {
            var result = await ModelListFetcher.FetchAsync(endpoint, apiKey);
            if (!result.Success)
            {
                toast?.Show(result.Error ?? "没有可用的模型", ToastKind.Error);
                return;
            }

            toast?.Show($"获取到 {result.Models.Count} 个模型，请在列表中选择", ToastKind.Success);
            if (button != null)
                ShowModelPicker(result.Models, button, modelBox, toast);
        }
        catch (Exception ex)
        {
            Logger.Error($"[欢迎向导] 获取模型列表失败: {ex}");
            toast?.Show($"获取模型失败：{ex.Message}", ToastKind.Error);
        }
        finally
        {
            if (button != null)
                BusyContent.End(button, originalContent);
        }
    }

    private static void ShowModelPicker(
        IReadOnlyList<string> models, Button anchor, TextBox modelBox, ToastHostControl? toast)
    {
        var list = new ListBox
        {
            ItemsSource = models,
            MaxHeight = 280,
            MinWidth = 240
        };

        var panel = new StackPanel { Spacing = 8, Width = 280 };
        panel.Children.Add(new TextBlock
        {
            Text = $"共 {models.Count} 个模型，点击填入",
            FontSize = 12,
            Opacity = 0.72
        });
        panel.Children.Add(new ScrollViewer { Content = list, MaxHeight = 280 });

        var flyout = new Avalonia.Controls.Flyout
        {
            Content = panel,
            Placement = PlacementMode.BottomEdgeAlignedRight
        };

        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedItem is not string model) return;
            modelBox.Text = model;
            toast?.Show($"已选择模型：{model}", ToastKind.Success);
            flyout.Hide();
        };

        flyout.ShowAt(anchor);
    }

    // ---- API 连接测试 ----

    private async void OnManualTestClicked(object? sender, RoutedEventArgs e)
    {
        await RunTest(
            ManualEndpointBox.Text?.Trim() ?? "",
            ManualKeyBox.Text?.Trim() ?? "",
            ManualModelBox.Text?.Trim() ?? "",
            ManualTestBtn);
    }

    private async void OnManualReminderTestClicked(object? sender, RoutedEventArgs e)
    {
        await RunAiTest(
            ManualEndpointBox.Text?.Trim() ?? "",
            ManualKeyBox.Text?.Trim() ?? "",
            ManualModelBox.Text?.Trim() ?? "",
            "reminder",
            _toast,
            ManualReminderTestBtn, ManualTestBtn, ManualSummaryTestBtn);
    }

    private async void OnManualBeforeSchoolTestClicked(object? sender, RoutedEventArgs e)
    {
        await RunAiTest(
            ManualEndpointBox.Text?.Trim() ?? "",
            ManualKeyBox.Text?.Trim() ?? "",
            ManualModelBox.Text?.Trim() ?? "",
            "before-school",
            _toast,
            ManualBeforeSchoolTestBtn, ManualTestBtn, ManualReminderTestBtn, ManualSummaryTestBtn);
    }

    private async void OnManualSummaryTestClicked(object? sender, RoutedEventArgs e)
    {
        await RunAiTest(
            ManualEndpointBox.Text?.Trim() ?? "",
            ManualKeyBox.Text?.Trim() ?? "",
            ManualModelBox.Text?.Trim() ?? "",
            "summary",
            _toast,
            ManualSummaryTestBtn, ManualTestBtn, ManualReminderTestBtn);
    }

    private async void OnRecommendedTestClicked(object? sender, RoutedEventArgs e)
    {
        await RunTest(
            RecommendedEndpointBox.Text?.Trim() ?? "",
            RecommendedKeyBox.Text?.Trim() ?? "",
            RecommendedModelBox.Text?.Trim() ?? "",
            RecommendedTestBtn);
    }

    private async void OnRecommendedReminderTestClicked(object? sender, RoutedEventArgs e)
    {
        await RunAiTest(
            RecommendedEndpointBox.Text?.Trim() ?? "",
            RecommendedKeyBox.Text?.Trim() ?? "",
            RecommendedModelBox.Text?.Trim() ?? "",
            "reminder",
            _toast,
            RecommendedReminderTestBtn, RecommendedTestBtn, RecommendedSummaryTestBtn);
    }

    private async void OnRecommendedBeforeSchoolTestClicked(object? sender, RoutedEventArgs e)
    {
        await RunAiTest(
            RecommendedEndpointBox.Text?.Trim() ?? "",
            RecommendedKeyBox.Text?.Trim() ?? "",
            RecommendedModelBox.Text?.Trim() ?? "",
            "before-school",
            _toast,
            RecommendedBeforeSchoolTestBtn, RecommendedTestBtn, RecommendedReminderTestBtn, RecommendedSummaryTestBtn);
    }

    private async void OnRecommendedSummaryTestClicked(object? sender, RoutedEventArgs e)
    {
        await RunAiTest(
            RecommendedEndpointBox.Text?.Trim() ?? "",
            RecommendedKeyBox.Text?.Trim() ?? "",
            RecommendedModelBox.Text?.Trim() ?? "",
            "summary",
            _toast,
            RecommendedSummaryTestBtn, RecommendedTestBtn, RecommendedReminderTestBtn);
    }

    /// <summary>
    /// 测试 API 连接。连接成功后顺手确认图片识别能力，避免用户以为能识图却用不了。
    /// </summary>
    private async Task RunTest(
        string endpoint, string apiKey, string model, Button? testButton)
    {
        if (testButton != null) testButton.IsEnabled = false;
        ShowToast("正在测试连接...", ToastKind.Info, 0);

        try
        {
            var result = await ApiConnectionTester.FullTestAsync(endpoint, apiKey, model);
            if (!result.Success)
            {
                ShowToast(result.Message, ToastKind.Error);
                return;
            }

            ShowToast("连接正常，正在确认图片识别能力...", ToastKind.Info, 0);

            // 让检测结论与当前填写的地址、模型保持一致（「下一步」还会再写一次）
            _settings.Endpoint = endpoint;
            _settings.ApiKey = apiKey;
            _settings.Model = model;

            var probe = await VisionCapabilityService.DetectAsync(endpoint, apiKey, model);
            if (probe.IsConclusion)
                VisionCapabilityService.ApplyDetection(_settings, probe.Support, endpoint, model);
            UpdateVisionStatus();

            ShowToast(
                $"{result.Message}\n{probe.Message}",
                probe.Support == VisionSupport.Unsupported ? ToastKind.Error : ToastKind.Success);

            if (probe.Support == VisionSupport.Unsupported)
                await ShowVisionWarningAsync(verified: true, model);
        }
        catch (Exception ex)
        {
            Logger.Error($"[欢迎向导] 连接测试失败: {ex.Message}");
            ShowToast($"测试失败：{ex.Message}", ToastKind.Error);
        }
        finally
        {
            if (testButton != null) testButton.IsEnabled = true;
        }
    }

    private static async System.Threading.Tasks.Task RunAiTest(
        string endpoint, string apiKey, string model,
        string testType,
        ToastHostControl? toast, Button? activeButton,
        params Button?[] siblingButtons)
    {
        if (activeButton != null) activeButton.IsEnabled = false;
        foreach (var b in siblingButtons)
            if (b != null) b.IsEnabled = false;

        toast?.Show(testType switch
        {
            "before-school" => "正在测试智能每日简报...",
            "reminder" => "正在测试课间贴心提醒...",
            _ => "正在测试放学贴心总结..."
        }, ToastKind.Info, 0);

        try
        {
            // 先用临时配置跑一次测试调用
            var svc = Plugin.GetAIService();
            if (svc == null)
            {
                toast?.Show("AI 服务未初始化，请先保存配置", ToastKind.Error);
                return;
            }

            // 临时切换为向导中填写的配置进行测试
            var savedEndpoint = svc.Endpoint;
            var savedKey = svc.ApiKey;
            var savedModel = svc.Model;
            try
            {
                svc.Endpoint = endpoint;
                svc.ApiKey = apiKey;
                svc.Model = model;

                if (testType is "before-school" or "reminder")
                {
                    var context = Plugin.SmartClassNotifierInstance == null
                        ? null
                        : await Plugin.SmartClassNotifierInstance.BuildThoughtfulContextAsync(
                            testType == "before-school" ? ThoughtfulScene.DailyBriefing : ThoughtfulScene.BreakStart);
                    var reminder = testType == "before-school"
                        ? await svc.GenerateDailyBriefing(new List<string> { "第1节：语文", "第2节：数学" }, throwOnError: true, context: context)
                        : await svc.GenerateBeforeClassReminder("数学", "英语", throwOnError: true, context: context);
                    toast?.Show(testType == "before-school"
                        ? $"智能每日简报测试成功！\n{reminder}"
                        : $"课间贴心提醒测试成功！\n{reminder}", ToastKind.Success);
                }
                else
                {
                    var context = Plugin.SmartClassNotifierInstance == null
                        ? null
                        : await Plugin.SmartClassNotifierInstance.BuildThoughtfulContextAsync(ThoughtfulScene.AfterSchool);
                    var summary = await svc.GenerateDailySummary(
                        new List<string> { "语文", "数学", "英语", "物理", "体育", "化学" },
                        throwOnError: true,
                        context: context);
                    toast?.Show($"放学贴心总结测试成功！\n{summary}", ToastKind.Success);
                }
            }
            finally
            {
                svc.Endpoint = savedEndpoint;
                svc.ApiKey = savedKey;
                svc.Model = savedModel;
            }
        }
        catch (Exception ex)
        {
            toast?.Show($"测试失败: {ex.Message}", ToastKind.Error);
        }
        finally
        {
            if (activeButton != null) activeButton.IsEnabled = true;
            foreach (var b in siblingButtons)
                if (b != null) b.IsEnabled = true;
        }
    }

    // ---- DeepSeek 官方联网 ----

    /// <summary>
    /// 只有 DeepSeek 官方接口才提供官方搜索与抓取，开关跟着地址出现或隐藏。
    /// 两页共用一个设置，切到其他平台时不再显示，也不会在下一步悄悄带上。
    /// </summary>
    private void WireDeepSeekWebOption()
    {
        ManualDeepSeekWebSwitch.TemplateApplied += OnDeepSeekSwitchTemplateApplied;
        RecommendedDeepSeekWebSwitch.TemplateApplied += OnDeepSeekSwitchTemplateApplied;
        ManualEndpointBox.TextChanged += (_, _) => UpdateDeepSeekWebOption();
        RecommendedEndpointBox.TextChanged += (_, _) => UpdateDeepSeekWebOption();
        UpdateDeepSeekWebOption();
    }

    private static void OnDeepSeekSwitchTemplateApplied(object? sender, TemplateAppliedEventArgs e)
    {
        // Hidden configuration pages can apply the switch template after Loaded.
        if (sender is ToggleSwitch toggle && e.NameScope.Find<Panel>("PART_MovingKnobs") is { } knobs)
            knobs.Transitions = toggle.KnobTransitions;
    }

    private void UpdateDeepSeekWebOption()
    {
        var manual = IsDeepSeekEndpoint(ManualEndpointBox.Text);
        var recommended = IsDeepSeekEndpoint(RecommendedEndpointBox.Text);
        ManualDeepSeekWebPanel.IsVisible = manual;
        RecommendedDeepSeekWebPanel.IsVisible = recommended;

        _syncingDeepSeekWeb = true;
        try
        {
            ManualDeepSeekWebSwitch.IsChecked = manual && _settings.EnableDeepSeekSearchFallback;
            RecommendedDeepSeekWebSwitch.IsChecked = recommended && _settings.EnableDeepSeekSearchFallback;
        }
        finally { _syncingDeepSeekWeb = false; }
    }

    private void OnDeepSeekWebToggled(object? sender, RoutedEventArgs e)
    {
        if (_syncingDeepSeekWeb || sender is not ToggleSwitch toggle) return;
        _settings.EnableDeepSeekSearchFallback = toggle.IsChecked == true;
        UpdateDeepSeekWebOption();
    }

    /// <summary>与 DeepSeek 工具提供者一致：只认 api.deepseek.com 的 HTTPS 地址。</summary>
    private static bool IsDeepSeekEndpoint(string? endpoint)
        => Uri.TryCreate(endpoint?.Trim(), UriKind.Absolute, out var uri)
           && uri.Scheme == Uri.UriSchemeHttps
           && uri.Host.Equals("api.deepseek.com", StringComparison.OrdinalIgnoreCase);

    // ---- 图片识别能力 ----

    /// <summary>模型或地址变化时刷新两页的图片识别徽章。</summary>
    private void WireVisionStatus()
    {
        ManualEndpointBox.TextChanged += (_, _) => UpdateVisionStatus();
        ManualModelBox.TextChanged += (_, _) => UpdateVisionStatus();
        RecommendedEndpointBox.TextChanged += (_, _) => UpdateVisionStatus();
        RecommendedModelBox.TextChanged += (_, _) => UpdateVisionStatus();
        UpdateVisionStatus();
    }

    /// <summary>按两页分别填写的接口地址与模型刷新徽章与说明。</summary>
    private void UpdateVisionStatus()
    {
        var manual = VisionCapabilityService.Evaluate(
            ManualEndpointBox.Text, ManualModelBox.Text,
            _settings.VisionSupport, _settings.VisionSupportSignature);
        var manualDetail = VisionCapabilityService.DescribeSupportDetail(manual);
        VisionBadgeHelper.Apply(ManualVisionBadge, ManualVisionText, manual);
        ManualVisionHint.Text = VisionCapabilityService.DescribeSupportShort(manual);
        ToolTip.SetTip(ManualVisionBadge, manualDetail);
        ToolTip.SetTip(ManualVisionHint, manualDetail);

        var recommended = VisionCapabilityService.Evaluate(
            RecommendedEndpointBox.Text, RecommendedModelBox.Text,
            _settings.VisionSupport, _settings.VisionSupportSignature);
        var recommendedDetail = VisionCapabilityService.DescribeSupportDetail(recommended);
        VisionBadgeHelper.Apply(RecommendedVisionBadge, RecommendedVisionText, recommended);
        RecommendedVisionHint.Text = VisionCapabilityService.DescribeSupportShort(recommended);
        ToolTip.SetTip(RecommendedVisionBadge, recommendedDetail);
        ToolTip.SetTip(RecommendedVisionHint, recommendedDetail);
    }

    private async void OnManualVisionDetectClicked(object? sender, RoutedEventArgs e)
        => await DetectVisionAsync(manual: true);
    private async void OnRecommendedVisionDetectClicked(object? sender, RoutedEventArgs e)
        => await DetectVisionAsync(manual: false);

    /// <summary>向接口发一张测试图片，确认当前填写的模型能不能识别图片。</summary>
    private async Task DetectVisionAsync(bool manual)
    {
        var endpoint = (manual ? ManualEndpointBox.Text : RecommendedEndpointBox.Text)?.Trim() ?? "";
        var apiKey = (manual ? ManualKeyBox.Text : RecommendedKeyBox.Text)?.Trim() ?? "";
        var model = (manual ? ManualModelBox.Text : RecommendedModelBox.Text)?.Trim() ?? "";
        var button = manual ? ManualVisionDetectBtn : RecommendedVisionDetectBtn;

        var validation = ApiConnectionTester.ValidateFields(endpoint, apiKey, model);
        if (!validation.Success)
        {
            ShowToast(validation.Message, ToastKind.Error);
            return;
        }

        var originalContent = button.Content;
        BusyContent.Begin(button, 12);
        ShowToast("正在检测图片识别能力...", ToastKind.Info, 0);

        try
        {
            // 检测结论绑定当前填写的地址与模型，步骤 4 的「下一步」也会做同样的写入
            _settings.Endpoint = endpoint;
            _settings.ApiKey = apiKey;
            _settings.Model = model;

            var result = await VisionCapabilityService.DetectAsync(endpoint, apiKey, model);
            if (result.IsConclusion)
                VisionCapabilityService.ApplyDetection(_settings, result.Support, endpoint, model);

            UpdateVisionStatus();
            ShowToast(result.Message, result.Support switch
            {
                VisionSupport.Supported => ToastKind.Success,
                VisionSupport.Unsupported => ToastKind.Error,
                _ => ToastKind.Info
            });

            if (result.Support == VisionSupport.Unsupported)
                await ShowVisionWarningAsync(verified: true, model);
        }
        catch (Exception ex)
        {
            Logger.Error($"[欢迎向导] 检测图片识别能力失败: {ex.Message}");
            ShowToast($"检测失败：{ex.Message}", ToastKind.Error);
        }
        finally
        {
            BusyContent.End(button, originalContent);
        }
    }

    /// <summary>离开配置步骤前，如果模型明确不支持图片识别就弹窗提醒一次。</summary>
    private async Task MaybeWarnUnsupportedVisionAsync()
    {
        var manual = _chosenPath == "manual";
        var endpoint = manual ? ManualEndpointBox.Text : RecommendedEndpointBox.Text;
        var model = manual ? ManualModelBox.Text : RecommendedModelBox.Text;

        var info = VisionCapabilityService.Evaluate(
            endpoint, model, _settings.VisionSupport, _settings.VisionSupportSignature);
        if (info.Support != VisionSupport.Unsupported) return;

        await ShowVisionWarningAsync(info.IsVerified, model ?? "");
    }

    /// <summary>显示图片识别提示弹窗，并等待用户点「我知道了」。整轮向导只弹一次。</summary>
    private async Task ShowVisionWarningAsync(bool verified, string model)
    {
        if (_visionWarned) return;
        _visionWarned = true;

        var name = string.IsNullOrWhiteSpace(model) ? "当前模型" : $"「{model.Trim()}」";
        VisionWarningTitle.Text = verified ? "当前模型不支持识别图片" : "当前模型可能不支持识别图片";
        VisionWarningBody.Text = verified
            ? $"{name} 已确认只能处理文字，AIIsland 的图片识别功能将不可用：外部插件调用图片识别会直接失败。\n\n" +
              "如果之后要识别图片（例如拍照识别作业），可以在设置页换用名称里带 vl / vision 的视觉模型。现在也可以继续完成设置。"
            : $"{name} 从名称看不像视觉模型，图片识别可能不可用。\n\n" +
              "可以点「检测」发一张测试图片确认，或换用名称里带 vl / vision 的模型。现在也可以继续完成设置。";

        VisionWarningOverlay.IsVisible = true;
        _visionWarningCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await _visionWarningCompletion.Task;
    }

    private void OnVisionWarningOkClicked(object? sender, RoutedEventArgs e)
    {
        VisionWarningOverlay.IsVisible = false;
        var completion = _visionWarningCompletion;
        _visionWarningCompletion = null;
        completion?.TrySetResult(true);
    }

    // ---- 保存与完成 ----

    private void SaveWizardBasics()
    {
        _settings.WizardCompleted = true;
        _settings.SetupMode = string.IsNullOrWhiteSpace(_chosenPath) ? "offline" : _chosenPath;
    }

    private bool SaveModelSetup()
    {
        var validation = ApiConnectionTester.ValidateFields(_settings.Endpoint, _settings.ApiKey, _settings.Model);
        if (!validation.Success)
        {
            ShowToast(validation.Message, ToastKind.Error);
            return false;
        }
        if (!Uri.TryCreate(_settings.Endpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("http" or "https")
            || string.IsNullOrWhiteSpace(endpoint.Host))
        {
            ShowToast("请填写有效的 HTTP 或 HTTPS 接口地址", ToastKind.Error);
            return false;
        }
        try
        {
            if (!IsDeepSeekEndpoint(_settings.Endpoint)) _settings.EnableDeepSeekSearchFallback = false;
            _settings.SetupMode = _chosenPath;
            _saveModelSetup?.Invoke(_settings);
            Close();
            return true;
        }
        catch (Exception ex)
        {
            Logger.Info($"保存 Agent 模型配置失败: {ex.GetType().Name}");
            ShowToast("无法保存模型配置，请检查配置目录权限。", ToastKind.Error);
            return false;
        }
    }

    private void OnAgentIntroductionClicked(object? sender, RoutedEventArgs e)
    {
        if (!_agentIntroductionAvailable) return;
        FinishWelcome(openAgent: true);
    }

    private async Task<bool> AskToOpenAgentAsync()
    {
        using var offer = new CancellationTokenSource();
        _agentOffer = offer;
        try
        {
            var dialog = new ContentDialog
            {
                Title = "要打开岛上助手欢迎向导吗？",
                Content = AssistantUiDialogs.MessageContent("了解岛上助手的功能，并练习常用快捷键。稍后也可以在 Agent 设置中打开向导。"),
                PrimaryButtonText = "打开 Agent 欢迎向导",
                CloseButtonText = "稍后再说",
                DefaultButton = ContentDialogButton.Close
            };
            return await AssistantUiDialogs.ShowAsync(this, dialog, offer.Token) == ContentDialogResult.Primary
                && !offer.IsCancellationRequested;
        }
        catch (Exception ex)
        {
            Logger.Info($"无法显示 Agent 欢迎向导确认: {ex.GetType().Name}");
            return false;
        }
        finally { _agentOffer = null; }
    }

    private void FinishWelcome(bool openAgent)
    {
        Close();
        if (!openAgent) return;
        Dispatcher.UIThread.Post(() =>
        {
            try { AgentWelcomeWizard.Open(); }
            catch (Exception ex) { Logger.Error($"无法打开 Agent 指南: {ex.GetType().Name}"); }
        });
    }

    // ---- 偏好设置：语气风格 ----

    private void OnToneLivelyClicked(object? sender, RoutedEventArgs e)
    {
        _settings.ToneStyle = 0;
        UpdateToneSelection();
    }

    private void OnToneNormalClicked(object? sender, RoutedEventArgs e)
    {
        _settings.ToneStyle = 1;
        UpdateToneSelection();
    }

    private void OnToneSeriousClicked(object? sender, RoutedEventArgs e)
    {
        _settings.ToneStyle = 2;
        UpdateToneSelection();
    }

    private void UpdateToneSelection()
    {
        SetSelectedState(ToneLivelyBtn, _settings.ToneStyle == 0);
        SetSelectedState(ToneNormalBtn, _settings.ToneStyle == 1);
        SetSelectedState(ToneSeriousBtn, _settings.ToneStyle == 2);
    }

    // ---- 偏好设置：角色语气（可选） ----

    /// <summary>
    /// 初始化角色下拉。选项只填一次，每次进入本步骤都按当前设置回填选中项，
    /// 这样「导入配置」把整份设置换掉之后也能正确反映。
    /// </summary>
    private void InitializePersonaSelector()
    {
        if (!_personaSelectorInitialized)
        {
            _personaSelectorInitialized = true;

            WizardPersonaComboBox.Items.Add(new ComboBoxItem { Tag = "", Content = "不使用角色（默认）" });
            foreach (var preset in PersonaCatalog.BuiltInPersonas)
                WizardPersonaComboBox.Items.Add(new ComboBoxItem { Tag = preset.Id, Content = preset.Name });
            WizardPersonaComboBox.Items.Add(new ComboBoxItem { Tag = WizardCustomPersonaId, Content = "自定义角色（自己写）" });

            WizardPersonaComboBox.SelectionChanged += (_, _) => ApplyPersonaSelectionToSettings();
            WizardPersonaCustomBox.TextChanged += (_, _) =>
                _settings.CustomPersona = WizardPersonaCustomBox.Text ?? "";
        }

        WizardPersonaCustomBox.Text = _settings.CustomPersona ?? "";
        SelectWizardPersonaItem(_settings.PersonaEnabled
            ? (string.IsNullOrWhiteSpace(_settings.PersonaPresetId) ? WizardCustomPersonaId : _settings.PersonaPresetId)
            : "");

        // 设置里存着未知角色 Id 时，下拉会落空，回落到「不使用角色」避免控件空白。
        if (WizardPersonaComboBox.SelectedIndex < 0 && WizardPersonaComboBox.Items.Count > 0)
            WizardPersonaComboBox.SelectedIndex = 0;

        UpdatePersonaCustomPanelVisible();
    }

    private void SelectWizardPersonaItem(string id)
    {
        for (var i = 0; i < WizardPersonaComboBox.Items.Count; i++)
        {
            if (WizardPersonaComboBox.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag?.ToString(), id, StringComparison.Ordinal))
            {
                WizardPersonaComboBox.SelectedIndex = i;
                return;
            }
        }
    }

    /// <summary>把下拉选中项写回设置：空 Tag = 不使用角色，自定义 Tag = 启用但由文本框提供设定。</summary>
    private void ApplyPersonaSelectionToSettings()
    {
        var tag = (WizardPersonaComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";

        if (tag == WizardCustomPersonaId)
        {
            _settings.PersonaEnabled = true;
            _settings.PersonaPresetId = "";
        }
        else if (tag.Length == 0)
        {
            _settings.PersonaEnabled = false;
            _settings.PersonaPresetId = "";
        }
        else
        {
            _settings.PersonaEnabled = true;
            _settings.PersonaPresetId = tag;
        }

        UpdatePersonaCustomPanelVisible();
    }

    private void UpdatePersonaCustomPanelVisible()
    {
        var isCustom = (WizardPersonaComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() == WizardCustomPersonaId;
        WizardPersonaCustomPanel.IsVisible = isCustom;
    }

    /// <summary>「AI 生成」按钮：打开角色设定生成向导，结果回填到自定义设定文本框。</summary>
    private async void OnWizardPersonaGenerateClicked(object? sender, RoutedEventArgs e)
    {
        if (Plugin.GetAIService() == null)
        {
            WizardPersonaHint.Text = "AI 服务还没就绪，先完成前面的接入步骤再试；也可以在这里手动填写设定。";
            return;
        }

        var wizard = new PersonaWizardDialog(WizardPersonaCustomBox.Text);
        await wizard.ShowDialog(this);

        if (!wizard.Confirmed || string.IsNullOrWhiteSpace(wizard.Result))
            return;

        WizardPersonaCustomBox.Text = wizard.Result;
        _settings.CustomPersona = wizard.Result;
        WizardPersonaHint.Text = "已生成，可以继续修改，或直接进入下一步。";
    }

    // ---- 插件授权管理 ----

    private void UpdatePluginAuthSelection()
    {
        InitializeReminderSettings();
        ApplyFeatureScope();
        if (_pluginListInitialized) return;
        _pluginListInitialized = true;
        DetectAvailablePlugins();
    }

    private void InitializeReminderSettings()
    {
        if (_reminderSettingsInitialized) return;
        _reminderSettingsInitialized = true;
        _welcomeReminderSettings = Plugin.SmartClassNotifierInstance?.Settings ?? new SmartClassNotifierSettings();

        WizardEnableThoughtfulReminderCheckBox.IsChecked = _welcomeReminderSettings.EnableThoughtfulReminder;
        WizardBeforeSchoolCheckBox.IsChecked = _welcomeReminderSettings.EnableBeforeSchoolReminder;
        WizardBreakStartCheckBox.IsChecked = _welcomeReminderSettings.EnableBeforeClassReminder;
        WizardAfterSchoolCheckBox.IsChecked = _welcomeReminderSettings.EnableAfterSchoolSummary;
        WizardClassChangeCheckBox.IsChecked = _welcomeReminderSettings.EnableClassChangeAlert;
        WizardWeatherCheckBox.IsChecked = _welcomeReminderSettings.EnableWeatherReminder;
        WizardTemperatureCheckBox.IsChecked = _welcomeReminderSettings.EnableTemperatureReminder;
        WizardWeatherAlertCheckBox.IsChecked = _welcomeReminderSettings.EnableWeatherAlertReminder;
        WizardMusicCheckBox.IsChecked = _welcomeReminderSettings.EnableMusicReminder;
        WizardMusicIslandCheckBox.IsChecked = _welcomeReminderSettings.EnableMusicIsland;
        WizardCustomReminderCheckBox.IsChecked = _welcomeReminderSettings.EnableCustomReminder;
        WizardHolidayCheckBox.IsChecked = _welcomeReminderSettings.EnableDailyBriefingHoliday;
        WizardNewsCheckBox.IsChecked = _welcomeReminderSettings.EnableDailyBriefingNews;
        EnablePluginIntegrationCheckBox.IsChecked = _welcomeReminderSettings.EnableExternalPluginIntegration ||
                                                     !_welcomeReminderSettings.PluginAuthorizationConfirmed;

        // 记住用户原有配置：切回「全量功能」时恢复这些勾选，而不是一律打开。
        _reminderDefaults = (WizardEnableThoughtfulReminderCheckBox.IsChecked == true,
            WizardBeforeSchoolCheckBox.IsChecked == true, WizardBreakStartCheckBox.IsChecked == true,
            WizardAfterSchoolCheckBox.IsChecked == true, WizardClassChangeCheckBox.IsChecked == true,
            WizardMusicIslandCheckBox.IsChecked == true);
    }

    /// <summary>「仅 Agent」关闭全部自动提醒时机；「全量功能」恢复进入向导时的勾选。</summary>
    private void ApplyFeatureScope()
    {
        SetSelectedState(FeatureAgentBtn, _featureScope == "agent");
        SetSelectedState(FeatureFullBtn, _featureScope != "agent");
        if (!_reminderSettingsInitialized)
        {
            FeatureScopeHint.Text = _featureScope == "agent"
                ? "将关闭贴心提醒和所有提醒时机。"
                : "保留贴心提醒，具体时机可在下一步调整。";
            return;
        }

        var agentOnly = WelcomeFeatureScope.IsAgentOnly(_featureScope);
        WizardEnableThoughtfulReminderCheckBox.IsEnabled = !agentOnly;
        WizardBeforeSchoolCheckBox.IsEnabled = !agentOnly;
        WizardBreakStartCheckBox.IsEnabled = !agentOnly;
        WizardAfterSchoolCheckBox.IsEnabled = !agentOnly;
        WizardClassChangeCheckBox.IsEnabled = !agentOnly;
        WizardMusicIslandCheckBox.IsEnabled = !agentOnly;
        WizardEnableThoughtfulReminderCheckBox.IsChecked = !agentOnly && _reminderDefaults.Master;
        WizardBeforeSchoolCheckBox.IsChecked = !agentOnly && _reminderDefaults.BeforeSchool;
        WizardBreakStartCheckBox.IsChecked = !agentOnly && _reminderDefaults.BeforeClass;
        WizardAfterSchoolCheckBox.IsChecked = !agentOnly && _reminderDefaults.AfterSchool;
        WizardClassChangeCheckBox.IsChecked = !agentOnly && _reminderDefaults.ClassChange;
        WizardMusicIslandCheckBox.IsChecked = !agentOnly && _reminderDefaults.MusicIsland;
        FeatureScopeHint.Text = agentOnly
            ? "已关闭贴心提醒和全部提醒时机；下一步仍可手动重新开启。"
            : "保留贴心提醒；具体时机可在下一步调整。";
    }

    private void OnFeatureAgentClicked(object? sender, RoutedEventArgs e)
    {
        _featureScope = WelcomeFeatureScope.AgentOnly;
        ApplyFeatureScope();
    }

    private void OnFeatureFullClicked(object? sender, RoutedEventArgs e)
    {
        _featureScope = WelcomeFeatureScope.Full;
        ApplyFeatureScope();
    }

    private void DetectAvailablePlugins()
    {
        AvailablePluginsPanel.Children.Clear();
        var detectedPlugins = PluginIntegrationService.GetInstalledPlugins();

        if (detectedPlugins.Count == 0)
        {
            NoPluginsHint.IsVisible = true;
            EnablePluginIntegrationCheckBox.IsEnabled = false;
            EnablePluginIntegrationCheckBox.IsChecked = false;
            return;
        }

        NoPluginsHint.IsVisible = false;
        EnablePluginIntegrationCheckBox.IsEnabled = true;

        var savedIds = Plugin.SmartClassNotifierInstance?.Settings.AuthorizedPluginIds;
        foreach (var plugin in detectedPlugins)
        {
            var checkBox = new CheckBox
            {
                Content = new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = plugin.Name,
                            FontSize = 13.5,
                            FontWeight = FontWeight.SemiBold,
                            Classes = { "plugin-auth-name" }
                        },
                        new TextBlock
                        {
                            Text = plugin.Description,
                            FontSize = 12,
                            Classes = { "plugin-auth-description" }
                        }
                    }
                },
                IsChecked = savedIds == null || savedIds.Count == 0 || savedIds.Contains(plugin.Id),
                Tag = plugin.Id
            };
            AvailablePluginsPanel.Children.Add(checkBox);
        }
    }

    private void SavePluginAuthSettings()
    {
        _welcomeReminderSettings.EnableThoughtfulReminder = WizardEnableThoughtfulReminderCheckBox.IsChecked == true;
        _welcomeReminderSettings.EnableBeforeSchoolReminder = WizardBeforeSchoolCheckBox.IsChecked == true;
        _welcomeReminderSettings.EnableBeforeClassReminder = WizardBreakStartCheckBox.IsChecked == true;
        _welcomeReminderSettings.EnableAfterSchoolSummary = WizardAfterSchoolCheckBox.IsChecked == true;
        _welcomeReminderSettings.EnableClassChangeAlert = WizardClassChangeCheckBox.IsChecked == true;
        _welcomeReminderSettings.EnableWeatherReminder = WizardWeatherCheckBox.IsChecked == true;
        _welcomeReminderSettings.EnableTemperatureReminder = WizardTemperatureCheckBox.IsChecked == true;
        _welcomeReminderSettings.EnableWeatherAlertReminder = WizardWeatherAlertCheckBox.IsChecked == true;
        _welcomeReminderSettings.EnableMusicReminder = WizardMusicCheckBox.IsChecked == true;
        _welcomeReminderSettings.EnableMusicIsland = WizardMusicIslandCheckBox.IsChecked == true;
        // 「仅 Agent」是硬约束：即使有人在下一步重新勾选，也按功能范围关闭全部自动提醒。
        WelcomeFeatureScope.Apply(_welcomeReminderSettings, _featureScope);
        _welcomeReminderSettings.EnableCustomReminder = WizardCustomReminderCheckBox.IsChecked == true;
        _welcomeReminderSettings.EnableDailyBriefingHoliday = WizardHolidayCheckBox.IsChecked == true;
        _welcomeReminderSettings.EnableDailyBriefingNews = WizardNewsCheckBox.IsChecked == true;
        Plugin.ApplyWelcomeReminderSettings(_welcomeReminderSettings);

        var selectedIds = AvailablePluginsPanel.Children
            .OfType<CheckBox>()
            .Where(checkBox => checkBox.IsChecked == true && checkBox.Tag is string)
            .Select(checkBox => (string)checkBox.Tag!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var enabled = EnablePluginIntegrationCheckBox.IsChecked == true && selectedIds.Count > 0;
        _welcomeReminderSettings.AuthorizedPluginIds = enabled
            ? selectedIds
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _welcomeReminderSettings.EnableExternalPluginIntegration = enabled;
        _welcomeReminderSettings.PluginAuthorizationConfirmed = AvailablePluginsPanel.Children.Count > 0;
        Plugin.ApplyExternalPluginAuthorization(
            enabled,
            enabled ? selectedIds : Array.Empty<string>(),
            confirmed: _welcomeReminderSettings.PluginAuthorizationConfirmed);
    }

    private static void SetSelectedState(Button button, bool isSelected)
    {
        if (isSelected)
            button.Classes.Add("selected");
        else
            button.Classes.Remove("selected");
    }

    // ---- 完成页 ----

    private void BuildCompletePage()
    {
        ChecklistPanel.Children.Clear();
        AddCheckItem("AI 连接", string.IsNullOrWhiteSpace(_settings.ApiKey) ? "未连接（离线模式）" : "已连接");
        AddCheckItem("接入方式", _settings.SetupMode switch
        {
            "manual" => "自己填写",
            "recommended" => _customMode ? "自定义接口" : _selectedPreset?.Name ?? "推荐平台",
            "import" => "导入已有配置",
            _ => "暂未接入"
        });
        if (!string.IsNullOrWhiteSpace(_settings.Endpoint))
            AddCheckItem("接口地址", _settings.Endpoint);
        if (!string.IsNullOrWhiteSpace(_settings.Model))
            AddCheckItem("使用模型", _settings.Model);
        if (IsDeepSeekEndpoint(_settings.Endpoint))
            AddCheckItem("官方联网", _settings.EnableDeepSeekSearchFallback ? "已开启搜索与抓取" : "未开启");
        AddCheckItem("图片识别", string.IsNullOrWhiteSpace(_settings.ApiKey)
            ? "未配置"
            : VisionCapabilityService.DescribeSupportLabel(VisionCapabilityService.Evaluate(_settings)));
        AddCheckItem("说话语气", _settings.ToneStyle switch { 0 => "活泼", 1 => "标准", 2 => "严肃", _ => "标准" });
        AddCheckItem("角色语气", _settings.PersonaEnabled
            ? (string.IsNullOrWhiteSpace(_settings.PersonaPresetId)
                ? "自定义角色"
                : PersonaCatalog.FindPreset(_settings.PersonaPresetId)?.Name ?? "自定义角色")
            : "未启用");

        var notifierSettings = Plugin.SmartClassNotifierInstance?.Settings ?? _welcomeReminderSettings;
        var pluginAuthStatus = notifierSettings.EnableExternalPluginIntegration
            ? $"已授权 {notifierSettings.AuthorizedPluginIds.Count} 个插件"
            : notifierSettings.PluginAuthorizationConfirmed ? "未启用" : "未检测到可授权插件";
        AddCheckItem("插件集成", pluginAuthStatus);

        CompleteSubtitle.Text = string.IsNullOrWhiteSpace(_settings.ApiKey)
            ? "当前为离线模式，将使用本地预设文案。接入 Key 后可启用 AI 功能。"
            : "从下一节课开始，它会在相应的时间自动提醒。无需额外操作。";

        if (!_completionNotified)
        {
            _completionNotified = true;
            WizardCompleted?.Invoke(_settings);
        }
    }

    private void AddCheckItem(string label, string value)
    {
        var labelText = new TextBlock
        {
            Text = label,
            FontSize = 13,
            [DockPanel.DockProperty] = Dock.Left,
            Width = 96
        };
        labelText.Classes.Add("check-label");

        var valueText = new TextBlock
        {
            Text = value,
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        valueText.Classes.Add("check-value");

        ChecklistPanel.Children.Add(new DockPanel
        {
            Margin = new Thickness(0, 6),
            Children = { labelText, valueText }
        });
    }

    protected override void OnClosed(EventArgs e)
    {
        _agentOffer?.Cancel();
        // 关窗时释放可能仍在等待的提醒弹窗，避免导航流程挂起
        _visionWarningCompletion?.TrySetResult(false);
        _visionWarningCompletion = null;

        StopWelcomeAnimation();
        _contentEntrance.Stop();
        StopCompletionAnimation();
        _transition.Finish();
        foreach (var t in _buttonTimers.Values)
            t.Stop();
        _buttonTimers.Clear();
        base.OnClosed(e);
    }
}
