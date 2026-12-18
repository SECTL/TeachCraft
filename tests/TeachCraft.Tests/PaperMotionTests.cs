using System.Reflection;
using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Media;
using Homework.App;

namespace TeachCraft.Tests;

/// <summary>
/// 纸墨动效回归护栏：验证临界阻尼弹簧无过冲、减弱动效 0ms 落位契约、
/// 窗口 allow-motion 同步与零定时污染、以及全仓已修复动效表面的防退化守卫。
/// </summary>
public sealed class PaperMotionTests
{
    private static readonly Assembly SharedHostAssembly = typeof(HomeworkWindow).Assembly;
    private static readonly XNamespace AvaloniaNs = "https://github.com/avaloniaui";
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    private sealed class MotionOverrideScope : IDisposable
    {
        private readonly MethodInfo _overrideMethod;

        public MotionOverrideScope(bool reduceMotion)
        {
            var prefType = SharedHostAssembly.GetType("TeachCraft.Shared.MotionPreference", throwOnError: true)!;
            _overrideMethod = prefType.GetMethod(
                "OverrideForDiagnostics",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
            _overrideMethod.Invoke(null, [reduceMotion]);
        }

        public void Dispose() => _overrideMethod.Invoke(null, [null]);
    }

    private static bool GetReduceMotion()
    {
        var prefType = SharedHostAssembly.GetType("TeachCraft.Shared.MotionPreference", throwOnError: true)!;
        return (bool)prefType.GetProperty("ReduceMotion", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
            .GetValue(null)!;
    }

    [Fact]
    public void PaperSpring1D_CriticallyDamped_SettlesWithoutOvershootAndRetargetsSmoothly()
    {
        var springType = SharedHostAssembly.GetType("TeachCraft.Shared.PaperSpring1D", throwOnError: true)!;
        var valueField = springType.GetField("Value")!;
        var velocityField = springType.GetField("Velocity")!;
        var targetField = springType.GetField("Target")!;
        var stepMethod = springType.GetMethod("Step")!;
        var snapMethod = springType.GetMethod("Snap")!;
        var isSettledMethod = springType.GetMethod("IsSettled")!;

        // 1. 正向运动：0 -> 1 无过冲且收敛归零速度
        var spring = Activator.CreateInstance(springType, 0.0)!;
        targetField.SetValue(spring, 1.0);

        const double dt = 1.0 / 60.0;
        var maxValue = 0.0;
        var settled = false;
        for (var i = 0; i < 180; i++)
        {
            settled = (bool)stepMethod.Invoke(spring, [dt, 0.16, 0.001, 0.01])!;
            var v = (double)valueField.GetValue(spring)!;
            if (v > maxValue) maxValue = v;
            if (settled) break;
        }

        Assert.True(settled);
        Assert.Equal(1.0, (double)valueField.GetValue(spring)!);
        Assert.Equal(0.0, (double)velocityField.GetValue(spring)!);
        Assert.True(maxValue <= 1.0 + 1e-6, $"Observed overshoot: max={maxValue}");

        // 2. 反向运动：1 -> 0 无下冲
        targetField.SetValue(spring, 0.0);
        var minValue = 1.0;
        settled = false;
        for (var i = 0; i < 180; i++)
        {
            settled = (bool)stepMethod.Invoke(spring, [dt, 0.16, 0.001, 0.01])!;
            var v = (double)valueField.GetValue(spring)!;
            if (v < minValue) minValue = v;
            if (settled) break;
        }

        Assert.True(settled);
        Assert.Equal(0.0, (double)valueField.GetValue(spring)!);
        Assert.Equal(0.0, (double)velocityField.GetValue(spring)!);
        Assert.True(minValue >= -1e-6, $"Observed undershoot: min={minValue}");

        // 3. 半途改目标继承速度、无跳变且顺利收敛
        targetField.SetValue(spring, 1.0);
        for (var i = 0; i < 3; i++)
            stepMethod.Invoke(spring, [dt, 0.16, 0.001, 0.01]);

        var midValue = (double)valueField.GetValue(spring)!;
        var midVelocity = (double)velocityField.GetValue(spring)!;
        Assert.True(midValue > 0 && midValue < 1.0);
        Assert.True(midVelocity > 0);

        targetField.SetValue(spring, 0.0);
        settled = false;
        for (var i = 0; i < 240; i++)
        {
            settled = (bool)stepMethod.Invoke(spring, [dt, 0.16, 0.001, 0.01])!;
            var v = (double)valueField.GetValue(spring)!;
            Assert.InRange(v, -1e-6, 1.0 + 1e-6);
            if (settled) break;
        }

        Assert.True(settled);
        Assert.Equal(0.0, (double)valueField.GetValue(spring)!);

        // 4. Snap 立即落位
        snapMethod.Invoke(spring, [0.42]);
        Assert.Equal(0.42, (double)valueField.GetValue(spring)!);
        Assert.Equal(0.42, (double)targetField.GetValue(spring)!);
        Assert.Equal(0.0, (double)velocityField.GetValue(spring)!);
        Assert.True((bool)isSettledMethod.Invoke(spring, [0.001, 0.01])!);
    }

    [Fact]
    public void MotionPreference_OverrideFiresChangedAndTogglesDeterministically()
    {
        var prefType = SharedHostAssembly.GetType("TeachCraft.Shared.MotionPreference", throwOnError: true)!;
        var changedEvent = prefType.GetEvent("Changed", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        var addMethod = changedEvent.GetAddMethod(nonPublic: true)!;
        var removeMethod = changedEvent.GetRemoveMethod(nonPublic: true)!;
        var count = 0;
        Action handler = () => count++;
        addMethod.Invoke(null, [handler]);

        try
        {
            using (new MotionOverrideScope(true))
            {
                Assert.True(GetReduceMotion());
            }

            using (new MotionOverrideScope(false))
            {
                Assert.False(GetReduceMotion());
            }

            Assert.True(count >= 4);
        }
        finally
        {
            removeMethod.Invoke(null, [handler]);
        }
    }

    [Fact]
    public void PaperSectionReveal_ReducedMotionSnapsVisibilityAndProgressImmediately()
    {
        var revealType = SharedHostAssembly.GetType("TeachCraft.Shared.PaperSectionReveal", throwOnError: true)!;
        var isExpandedProp = revealType.GetProperty("IsExpanded")!;
        var progressProp = revealType.GetProperty("Progress")!;
        var runningProp = revealType.GetProperty("IsRevealRunning")!;

        using var _ = new MotionOverrideScope(true);
        Assert.True(GetReduceMotion());

        var reveal = (Decorator)Activator.CreateInstance(revealType)!;
        reveal.Child = new Border { Width = 200, Height = 64 };

        isExpandedProp.SetValue(reveal, false);
        Assert.Equal(0.0, (double)progressProp.GetValue(reveal)!);
        Assert.False(reveal.IsVisible);
        Assert.False((bool)runningProp.GetValue(reveal)!);

        isExpandedProp.SetValue(reveal, true);
        Assert.Equal(1.0, (double)progressProp.GetValue(reveal)!);
        Assert.True(reveal.IsVisible);
        Assert.False((bool)runningProp.GetValue(reveal)!);
    }

    [Fact]
    public void PaperEntrance_ReducedMotionSnapsEnterSoftFadeAndPopOutImmediately()
    {
        var entranceType = SharedHostAssembly.GetType("TeachCraft.Shared.PaperEntrance", throwOnError: true)!;
        var runSlideFade = entranceType.GetMethod("RunSlideFade", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
        var runPopIn = entranceType.GetMethod("RunPopIn", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
        var runSoftFade = entranceType.GetMethod("RunSoftFade", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
        var runPopOut = entranceType.GetMethod("RunPopOut", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;

        using var _ = new MotionOverrideScope(true);
        Assert.True(GetReduceMotion());

        var target = new Border { Opacity = 0.2, Width = 120, Height = 40 };

        runSlideFade.Invoke(null, [target, 16.0, 8.0, 0.15]);
        Assert.Equal(1.0, target.Opacity);
        AssertRestTransform(target);

        target.Opacity = 0.1;
        runPopIn.Invoke(null, [target, 0.95, 0.0, 6.0, 0.15]);
        Assert.Equal(1.0, target.Opacity);
        AssertRestTransform(target);

        target.Opacity = 0.3;
        runSoftFade.Invoke(null, [target, 0.72, 0.13]);
        Assert.Equal(1.0, target.Opacity);

        var exited = false;
        runPopOut.Invoke(null, [target, 0.97, 4.0, 0.11, (Action)(() =>
        {
            exited = true;
            target.IsVisible = false;
        })]);
        Assert.True(exited);
        Assert.False(target.IsVisible);
        Assert.Equal(1.0, target.Opacity);
        AssertRestTransform(target);
    }

    [Fact]
    public void WindowMotion_HasAllowMotionSyncAndContainsZeroTimerTokens()
    {
        var windowMotion = RepoRoot.Read(Path.Combine("src", "Shared", "WindowMotion.cs"));
        Assert.Contains("allow-motion", windowMotion, StringComparison.Ordinal);
        Assert.Contains("MotionPreference.Changed += OnPreferenceChanged;", windowMotion, StringComparison.Ordinal);
        Assert.Contains("MotionPreference.Changed -= OnPreferenceChanged;", windowMotion, StringComparison.Ordinal);
        Assert.DoesNotContain("Timer", windowMotion, StringComparison.Ordinal);
        Assert.DoesNotContain("Task.Delay(", windowMotion, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("src/TeachCraft.App/Views/MainWindow.axaml.cs")]
    [InlineData("src/TeachCraft.App/Agent/AgentWindow.axaml.cs")]
    [InlineData("src/TeachCraft.App/Agent/AgentSettingsWindow.axaml.cs")]
    [InlineData("src/TeachCraft.App/Views/AccountWindow.axaml.cs")]
    [InlineData("src/TeachCraft.App/Views/UpdateChangelogWindow.axaml.cs")]
    [InlineData("src/TeachCraft.App/GlobalSummon/GlobalSummonSettingsWindow.axaml.cs")]
    [InlineData("src/TeachCraft.App/Agent/UnsavedChangesDialog.cs")]
    [InlineData("src/Shared/ConfirmDialog.cs")]
    [InlineData("src/GradeStrip.App/Views/MainWindow.axaml.cs")]
    [InlineData("src/SeatGrid.App/SeatGridWindow.axaml.cs")]
    [InlineData("src/SeatGrid.App/SeatPreviewWindow.axaml.cs")]
    [InlineData("src/SeatGrid.App/DeskStickerOptionsWindow.cs")]
    [InlineData("src/SeatGrid.App/SeatCanvasEditorWindow.cs")]
    [InlineData("src/SeatGrid.App/Cloud/RosterFieldSelectionWindow.cs")]
    [InlineData("src/SeatGrid.App/Cloud/SeatGridCloudWindow.cs")]
    [InlineData("src/ClassBlock.App/ClassBlockWindow.axaml.cs")]
    [InlineData("src/ClassBlock.App/TimetableTemplateEditorWindow.axaml.cs")]
    [InlineData("src/GradeWeave.App/GradeWeaveWindow.axaml.cs")]
    [InlineData("src/GradeWeave.App/AssignmentEditorWindow.axaml.cs")]
    [InlineData("src/GradeWeave.App/ExportOptionsWindow.axaml.cs")]
    [InlineData("src/GradeWeave.App/NewProjectWindow.axaml.cs")]
    [InlineData("src/GradeWeave.App/TimetableEditorWindow.axaml.cs")]
    [InlineData("src/GradeWeave.App/LessonEditorWindow.axaml.cs")]
    [InlineData("src/GradeWeave.App/ActivityEditorWindow.axaml.cs")]
    [InlineData("src/GradeWeave.App/ConflictCenterWindow.axaml.cs")]
    [InlineData("src/MeetRoster.App/MeetRosterWindow.axaml.cs")]
    [InlineData("src/MeetRoster.App/EventEditorWindow.axaml.cs")]
    [InlineData("src/MeetRoster.App/RosterPickWindow.axaml.cs")]
    [InlineData("src/MeetRoster.App/MeetExportOptionsWindow.axaml.cs")]
    [InlineData("src/Homework.App/HomeworkWindow.axaml.cs")]
    [InlineData("src/Homework.App/Agent/MasterAgentWindow.axaml.cs")]
    [InlineData("src/Homework.App/Grading/GradingTemplateWindow.axaml.cs")]
    [InlineData("src/Homework.App/Cloud/CloudArchiveWindow.axaml.cs")]
    [InlineData("src/Homework.App/Cloud/SharedRosterPickerWindow.axaml.cs")]
    [InlineData("src/Homework.App/ScanTaskWindow.axaml.cs")]
    [InlineData("src/Homework.App/ExportOptionsWindow.axaml.cs")]
    [InlineData("src/Homework.App/FillInTemplateWindow.axaml.cs")]
    [InlineData("src/Homework.App/RosterImportWindow.axaml.cs")]
    [InlineData("src/PaperCraft.App/PaperCraftWindow.axaml.cs")]
    [InlineData("src/PaperCraft.App/Agent/PaperCraftAgentWindow.axaml.cs")]
    [InlineData("src/FormLedger.App/FormLedgerWindow.axaml.cs")]
    [InlineData("src/FormLedger.App/RosterPasteWindow.axaml.cs")]
    [InlineData("src/RetryBook.App/RetryBookWindow.axaml.cs")]
    [InlineData("src/RetryBook.App/Agent/RetryBookAgentWindow.axaml.cs")]
    [InlineData("src/TeachCraft.Roster.App/RosterLibraryWindow.axaml.cs")]
    [InlineData("src/TeachCraft.Roster.App/RosterPickerWindow.axaml.cs")]
    [InlineData("src/TeachCraft.Roster.App/RosterSaveWindow.axaml.cs")]
    [InlineData("src/TeachCraft.Roster.App/RosterTextWindow.axaml.cs")]
    [InlineData("src/TeachCraft.Roster.App/RosterUpgradeWindow.axaml.cs")]
    public void ApplicationWindow_AttachesWindowMotion(string relativePath)
    {
        var code = RepoRoot.Read(relativePath.Replace('/', Path.DirectorySeparatorChar));
        var expected = relativePath.EndsWith("Dialog.cs", StringComparison.Ordinal)
            ? "WindowMotion.Attach(dialog);"
            : "WindowMotion.Attach(this);";
        Assert.Contains(expected, code, StringComparison.Ordinal);
    }

    [Fact]
    public void Stage4And5_FlyoutClocksAndGradeStripControls_RespectReduceMotion()
    {
        var seatGridCode = RepoRoot.Read(Path.Combine("src", "SeatGrid.App", "SeatGridWindow.axaml.cs"));
        Assert.Contains("_flyClock!.Restart();", seatGridCode, StringComparison.Ordinal);
        Assert.Contains("MotionPreference.ReduceMotion", seatGridCode, StringComparison.Ordinal);

        var gradeWeaveCode = RepoRoot.Read(Path.Combine("src", "GradeWeave.App", "GradeWeaveWindow.axaml.cs"));
        Assert.Contains("_flyClock!.Restart();", gradeWeaveCode, StringComparison.Ordinal);
        Assert.Contains("MotionPreference.ReduceMotion", gradeWeaveCode, StringComparison.Ordinal);

        var gradeStripXaml = RepoRoot.Read(Path.Combine("src", "GradeStrip.App", "Views", "MainWindow.axaml"));
        Assert.Contains("AnimateEntrance=\"False\"", gradeStripXaml, StringComparison.Ordinal);

        string[] controlFiles =
        [
            "CompareBar.cs",
            "MorphTextBlock.cs",
            "MultiExamTrendChart.cs",
            "PositionBar.cs",
            "TierBar.cs",
        ];
        foreach (var file in controlFiles)
        {
            var code = RepoRoot.Read(Path.Combine("src", "GradeStrip.App", "Controls", file));
            Assert.Contains("MotionPreference.ReduceMotion", code, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Stage3And6_OverlaysAndAgentWindows_GateTransitionsUnderAllowMotion()
    {
        var paletteXaml = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "Controls", "CommandPaletteOverlay.axaml"));
        var paletteCode = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "Controls", "CommandPaletteOverlay.axaml.cs"));
        Assert.DoesNotContain("DoubleTransition Property=\"Opacity\"", paletteXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("PlayEnter", paletteCode, StringComparison.Ordinal);

        var oobeXaml = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "Controls", "OobeOverlayView.axaml"));
        Assert.Contains("Window.allow-motion Border.oobe-progress-fill", oobeXaml, StringComparison.Ordinal);

        var agentMotion = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "Agent", "AgentMotion.cs"));
        Assert.Contains("MotionPreference.ReduceMotion", agentMotion, StringComparison.Ordinal);

        string[] xamlWindows =
        [
            "src/Homework.App/HomeworkWindow.axaml",
            "src/Homework.App/Agent/MasterAgentWindow.axaml",
            "src/PaperCraft.App/Agent/PaperCraftAgentWindow.axaml",
            "src/RetryBook.App/RetryBookWindow.axaml",
            "src/RetryBook.App/Agent/RetryBookAgentWindow.axaml",
        ];

        foreach (var relPath in xamlWindows)
        {
            var doc = XDocument.Parse(RepoRoot.Read(relPath.Replace('/', Path.DirectorySeparatorChar)));

            // 禁止内联 <Border.Transitions> 等绕过 Window.allow-motion 的写法
            Assert.DoesNotContain(doc.Descendants(), e =>
                e.Name.LocalName.EndsWith(".Transitions", StringComparison.Ordinal));

            // 每个设了 Transitions 的 Style，其 Selector 都必须带 allow-motion 门控
            foreach (var style in doc.Descendants(AvaloniaNs + "Style"))
            {
                var setsTransitions = style.Elements(AvaloniaNs + "Setter")
                    .Any(s => string.Equals(s.Attribute("Property")?.Value, "Transitions", StringComparison.Ordinal));
                if (setsTransitions)
                {
                    var selector = style.Attribute("Selector")?.Value ?? string.Empty;
                    Assert.Contains("allow-motion", selector, StringComparison.Ordinal);
                }
            }
        }
    }

    [Fact]
    public void PaperEntrance_CubicBezier0161031_MatchesLuminaliumCurveAndZeroOvershoot()
    {
        var entranceType = SharedHostAssembly.GetType("TeachCraft.Shared.PaperEntrance", throwOnError: true)!;
        var eval = entranceType.GetMethod("EvaluateCubicBezier", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;

        double Eval(double t) => (double)eval.Invoke(null, [t, 0.16, 1.0, 0.3, 1.0])!;

        Assert.Equal(0.0, Eval(0.0));
        Assert.Equal(1.0, Eval(1.0));

        var prev = 0.0;
        for (var i = 1; i <= 100; i++)
        {
            var y = Eval(i / 100.0);
            Assert.InRange(y, prev - 1e-9, 1.0 + 1e-9);
            prev = y;
        }

        // cubic-bezier(0.16, 1, 0.3, 1) 具备极快起步与丝滑长尾：25% 时间即推进 >72%，50% 时间 >92%
        Assert.True(Eval(0.25) > 0.72, $"Expected >0.72 at t=0.25, got {Eval(0.25)}");
        Assert.True(Eval(0.50) > 0.92, $"Expected >0.92 at t=0.50, got {Eval(0.50)}");
    }

    [Fact]
    public void PaperEntrance_RunStaggeredCascade_ReducedMotionPreservesChildStateAndIsCancelSafe()
    {
        var entranceType = SharedHostAssembly.GetType("TeachCraft.Shared.PaperEntrance", throwOnError: true)!;
        var runCascade = entranceType.GetMethod("RunStaggeredCascade", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
        var cancelCascade = entranceType.GetMethod("CancelCascade", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;

        using var _ = new MotionOverrideScope(true);
        Assert.True(GetReduceMotion());

        var first = new Border { Width = 120, Height = 28 };
        var second = new Border { Width = 120, Height = 28, Opacity = 0.7 };
        var hidden = new Border { Width = 120, Height = 28, IsVisible = false };
        var host = new StackPanel();
        host.Children.Add(first);
        host.Children.Add(second);
        host.Children.Add(hidden);

        runCascade.Invoke(null, [host, -20.0, 0.0, 40.0, 500.0, 15]);

        Assert.Equal(1.0, first.Opacity);
        Assert.Equal(0.7, second.Opacity);
        Assert.Null(first.RenderTransform);
        Assert.Null(second.RenderTransform);
        Assert.False(hidden.IsVisible);

        cancelCascade.Invoke(null, [host]);
        Assert.Equal(1.0, first.Opacity);
        Assert.Equal(0.7, second.Opacity);
    }

    [Theory]
    [InlineData("src/TeachCraft.App/Agent/AgentWindow.axaml.cs")]
    [InlineData("src/TeachCraft.App/Agent/AgentSettingsWindow.axaml.cs")]
    [InlineData("src/TeachCraft.App/Views/SettingsPageView.axaml.cs")]
    [InlineData("src/TeachCraft.App/Views/MainWindow.axaml.cs")]
    [InlineData("src/Homework.App/HomeworkWindow.axaml.cs")]
    [InlineData("src/Homework.App/Grading/GradingTemplateWindow.axaml.cs")]
    [InlineData("src/Homework.App/ScanTaskWindow.axaml.cs")]
    [InlineData("src/Homework.App/RosterImportWindow.axaml.cs")]
    [InlineData("src/SeatGrid.App/Cloud/SeatGridCloudWindow.cs")]
    [InlineData("src/GradeWeave.App/GradeWeaveWindow.axaml.cs")]
    [InlineData("src/MeetRoster.App/MeetRosterWindow.axaml.cs")]
    public void TabbedAndNavigatedPanels_UseStaggeredCascade(string relativePath)
    {
        var code = RepoRoot.Read(relativePath.Replace('/', Path.DirectorySeparatorChar));
        Assert.Contains("PaperEntrance.RunStaggeredCascade(", code, StringComparison.Ordinal);
    }

    [Fact]
    public void AllXamlFiles_NeverUseCrossAssemblyUsingForTeachCraftShared()
    {
        foreach (var (path, text) in RepoRoot.ReadAll("src", ".axaml"))
        {
            Assert.False(
                text.Contains("using:TeachCraft.Shared", StringComparison.Ordinal),
                $"XAML file '{path}' must use clr-namespace:TeachCraft.Shared so XamlX binds to its local assembly's internal PaperSectionReveal.");
        }
    }

    [Fact]
    public void AccountPanel_RosterListAndEmptyState_UsePaperSectionRevealWithoutDoubleVisibilityGate()
    {
        // 共享名单列表（HasRosters）与空态（!HasRosters）原来靠裸 IsVisible 一帧互换；
        // 现在两处各由一层 PaperSectionReveal 承担显隐，旧 IsVisible 绑定必须移除，否则双重门控会留空白或残留。
        var doc = XDocument.Parse(RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "Views", "AccountPanelView.axaml")));
        var reveals = doc.Descendants().Where(e => e.Name.LocalName == "PaperSectionReveal").ToList();

        var listReveal = Assert.Single(reveals, e => (string?)e.Attribute("IsExpanded") == "{Binding HasRosters}");
        Assert.Equal("0.16", (string?)listReveal.Attribute("ResponseSeconds"));
        Assert.Equal("4", (string?)listReveal.Attribute("SlideOffset"));
        var listChild = Assert.Single(listReveal.Elements());
        Assert.Equal("ItemsControl", listChild.Name.LocalName);
        Assert.Equal("{Binding Rosters}", (string?)listChild.Attribute("ItemsSource"));
        Assert.Null(listChild.Attribute("IsVisible"));

        var emptyReveal = Assert.Single(reveals, e => (string?)e.Attribute("IsExpanded") == "{Binding !HasRosters}");
        Assert.Equal("0.16", (string?)emptyReveal.Attribute("ResponseSeconds"));
        Assert.Equal("4", (string?)emptyReveal.Attribute("SlideOffset"));
        var emptyChild = Assert.Single(emptyReveal.Elements());
        Assert.Equal("Border", emptyChild.Name.LocalName);
        Assert.Contains("settings-tile", (string?)emptyChild.Attribute("Classes"));
        Assert.Null(emptyChild.Attribute("IsVisible"));

        // 旧裸 IsVisible 门控不得回来。
        Assert.DoesNotContain(doc.Descendants(), e => (string?)e.Attribute("IsVisible") == "{Binding HasRosters}");
        Assert.DoesNotContain(doc.Descendants(), e => (string?)e.Attribute("IsVisible") == "{Binding !HasRosters}");

        // 保存警告与字段同意提示保持原样（本轮不触碰）。
        var warningReveal = Assert.Single(reveals, e => (string?)e.Attribute("IsExpanded") == "{Binding HasSettingsSaveWarning}");
        Assert.Equal("0.17", (string?)warningReveal.Attribute("ResponseSeconds"));
        Assert.Equal("4", (string?)warningReveal.Attribute("SlideOffset"));
        var consentReveal = Assert.Single(reveals, e => (string?)e.Attribute("IsExpanded") == "{Binding ShowConsentPrompt}");
        Assert.Equal("0.17", (string?)consentReveal.Attribute("ResponseSeconds"));
        Assert.Equal("4", (string?)consentReveal.Attribute("SlideOffset"));
    }

    [Fact]
    public void Homework_HomeAndWorkspaceViews_UseViewTransitionWithoutChangingViewModelSwitching()
    {
        // 辑册首页与工作区同格互斥，原来裸 IsVisible 瞬切；现在两个 Grid 复用全局 180ms view-transition。
        // 样式在 App.axaml 受 Window.allow-motion 门控，HomeworkWindow 构造里的 WindowMotion.Attach 负责减弱动效 0ms 落位。
        var doc = XDocument.Parse(RepoRoot.Read(Path.Combine("src", "Homework.App", "HomeworkWindow.axaml")));
        var grids = doc.Descendants(AvaloniaNs + "Grid").ToList();

        var home = Assert.Single(grids, g => (string?)g.Attribute("IsVisible") == "{Binding IsHomeVisible}");
        Assert.Contains("view-transition", (string?)home.Attribute("Classes") ?? string.Empty, StringComparison.Ordinal);

        var workspace = Assert.Single(grids, g => (string?)g.Attribute("IsVisible") == "{Binding IsWorkspaceOpen}");
        Assert.Contains("view-transition", (string?)workspace.Attribute("Classes") ?? string.Empty, StringComparison.Ordinal);

        var code = RepoRoot.Read(Path.Combine("src", "Homework.App", "HomeworkWindow.axaml.cs"));
        Assert.Contains("WindowMotion.Attach(this);", code, StringComparison.Ordinal);

        // 全局 view-transition 样式仍在 App.axaml 且受 allow-motion 门控、时长 0.18s（限定在该样式块内断言，
        // 避免被 App.axaml 其它 0.18s 过渡掩盖）。
        var appDoc = XDocument.Parse(RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "App.axaml")));
        var viewTransition = Assert.Single(appDoc.Descendants(AvaloniaNs + "Style"),
            s => string.Equals(s.Attribute("Selector")?.Value,
                "Window.allow-motion :is(Control).view-transition[IsVisible=True]", StringComparison.Ordinal));
        var animation = Assert.Single(viewTransition.Descendants(AvaloniaNs + "Animation"));
        Assert.Equal("0:0:0.18", (string?)animation.Attribute("Duration"));
        Assert.Equal("CubicEaseOut", (string?)animation.Attribute("Easing"));
    }

    [Fact]
    public void PaperSectionReveal_ReducedMotion_TogglingBetweenSiblingsNeverLeavesBlankOrResidue()
    {
        // 对应账号页列表 / 空态：同一时刻只有一个 reveal 展开。减弱动效下两者必须 0ms 落位，
        // 展开的一侧 IsVisible=true 且 Progress=1、收起的一侧 IsVisible=false 且 Progress=0，不存在空白中间态。
        var revealType = SharedHostAssembly.GetType("TeachCraft.Shared.PaperSectionReveal", throwOnError: true)!;
        var isExpandedProp = revealType.GetProperty("IsExpanded")!;
        var progressProp = revealType.GetProperty("Progress")!;

        using var _ = new MotionOverrideScope(true);
        Assert.True(GetReduceMotion());

        var listReveal = (Decorator)Activator.CreateInstance(revealType)!;
        listReveal.Child = new Border { Width = 200, Height = 40 };
        var emptyReveal = (Decorator)Activator.CreateInstance(revealType)!;
        emptyReveal.Child = new Border { Width = 200, Height = 64 };

        isExpandedProp.SetValue(listReveal, false);
        isExpandedProp.SetValue(emptyReveal, true);
        Assert.False(listReveal.IsVisible);
        Assert.Equal(0.0, (double)progressProp.GetValue(listReveal)!);
        Assert.True(emptyReveal.IsVisible);
        Assert.Equal(1.0, (double)progressProp.GetValue(emptyReveal)!);

        // 刷新后拿到名单：列表瞬间显示，空态瞬间隐藏，没有一帧两空或两显。
        isExpandedProp.SetValue(emptyReveal, false);
        isExpandedProp.SetValue(listReveal, true);
        Assert.True(listReveal.IsVisible);
        Assert.Equal(1.0, (double)progressProp.GetValue(listReveal)!);
        Assert.False(emptyReveal.IsVisible);
        Assert.Equal(0.0, (double)progressProp.GetValue(emptyReveal)!);

        // 删除最后一份：回到空态。
        isExpandedProp.SetValue(listReveal, false);
        isExpandedProp.SetValue(emptyReveal, true);
        Assert.False(listReveal.IsVisible);
        Assert.True(emptyReveal.IsVisible);
    }

    [Fact]
    public void SeatGrid_ExamSummaryAndReturnButton_UseViewTransition_SeatGridStaysInstant()
    {
        // 进入考场后摘要 chip 与「返回日常座位」裸 IsVisible 瞬显；现在复用全局 view-transition（180ms CubicEaseOut Opacity 淡入）。
        // 只覆盖进入侧，退出侧瞬隐；座位网格不加任何过渡或动画类。
        var doc = XDocument.Parse(RepoRoot.Read(Path.Combine("src", "SeatGrid.App", "SeatGridWindow.axaml")));

        var examChip = Assert.Single(
            doc.Descendants(AvaloniaNs + "Border"),
            e => (string?)e.Attribute("IsVisible") == "{Binding IsExamMode}"
                 && e.Elements(AvaloniaNs + "TextBlock").Any(t => (string?)t.Attribute("Text") == "{Binding ExamSummary}"));
        Assert.Contains("view-transition", (string?)examChip.Attribute("Classes") ?? string.Empty, StringComparison.Ordinal);

        var leaveButton = Assert.Single(
            doc.Descendants(AvaloniaNs + "Button"),
            e => (string?)e.Attribute("Click") == "OnLeaveExam");
        Assert.Equal("{Binding IsExamMode}", (string?)leaveButton.Attribute("IsVisible"));
        Assert.Contains("view-transition", (string?)leaveButton.Attribute("Classes") ?? string.Empty, StringComparison.Ordinal);

        // 座位格 / 座位画布沿用即时渲染：不加 view-transition 类，也没有内联 Transitions / Animations 绕过 allow-motion。
        var chartHost = Assert.Single(doc.Descendants(), e => (string?)e.Attribute(XamlNs + "Name") == "SeatChartHost");
        Assert.DoesNotContain("view-transition", (string?)chartHost.Attribute("Classes") ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain(doc.Descendants(), e => e.Name.LocalName.EndsWith(".Transitions", StringComparison.Ordinal));
        Assert.DoesNotContain(doc.Descendants(), e => e.Name.LocalName.EndsWith(".Animations", StringComparison.Ordinal));

        var code = RepoRoot.Read(Path.Combine("src", "SeatGrid.App", "SeatGridWindow.axaml.cs"));
        Assert.Contains("WindowMotion.Attach(this);", code, StringComparison.Ordinal);

        // view-transition 全局样式定义在宿主 App.axaml（同进程加载）。
        var appXaml = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "App.axaml"));
        Assert.Contains("Window.allow-motion :is(Control).view-transition[IsVisible=True]", appXaml, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("src/SeatGrid.App/SeatGridWindow.axaml", "0:0:0.15")]
    [InlineData("src/MeetRoster.App/MeetRosterWindow.axaml", "0:0:0.18")]
    public void StatusDot_BrushTransitionIsAllowMotionGatedWithExactDuration(string relativePath, string expectedDuration)
    {
        // 与 ClassBlockWindow / GradeWeaveWindow 同构：状态点 Ellipse x:Name="StatusDot"，
        // 本窗口 Styles 内 Window.allow-motion Ellipse#StatusDot 只插值 Fill，无位移、无新 Easing。
        var doc = XDocument.Parse(RepoRoot.Read(relativePath.Replace('/', Path.DirectorySeparatorChar)));

        var dot = Assert.Single(doc.Descendants(AvaloniaNs + "Ellipse"),
            e => (string?)e.Attribute(XamlNs + "Name") == "StatusDot");
        Assert.Equal("{Binding StatusBrush}", (string?)dot.Attribute("Fill"));
        Assert.DoesNotContain(doc.Descendants(), e => e.Name.LocalName.EndsWith(".Transitions", StringComparison.Ordinal));
        Assert.DoesNotContain(doc.Descendants(), e => e.Name.LocalName.EndsWith(".Animations", StringComparison.Ordinal));

        var style = Assert.Single(doc.Descendants(AvaloniaNs + "Style"),
            s => string.Equals(s.Attribute("Selector")?.Value, "Window.allow-motion Ellipse#StatusDot", StringComparison.Ordinal));
        var transitions = Assert.Single(style.Elements(AvaloniaNs + "Setter"), s => (string?)s.Attribute("Property") == "Transitions")
            .Element(AvaloniaNs + "Transitions")!;
        var brush = Assert.Single(transitions.Elements(AvaloniaNs + "BrushTransition"));
        Assert.Equal("Fill", (string?)brush.Attribute("Property"));
        Assert.Equal(expectedDuration, (string?)brush.Attribute("Duration"));
        Assert.Single(transitions.Elements());

        // 只插值 Fill，不改 ViewModel 状态色写法（SetStatus 仍按 error/success 选画刷）。
        var vmPath = relativePath.Contains("SeatGrid", StringComparison.Ordinal)
            ? Path.Combine("src", "SeatGrid.App", "SeatGridViewModel.cs")
            : Path.Combine("src", "MeetRoster.App", "MeetRosterViewModel.cs");
        var viewModel = RepoRoot.Read(vmPath);
        Assert.Contains("StatusBrush = ", viewModel, StringComparison.Ordinal);
    }

    [Fact]
    public void AccountPanel_ConsentReveal_IsAlreadyCoveredAndMustNotStackSecondEntrance()
    {
        // 字段同意提示已由 PaperSectionReveal(ShowConsentPrompt, 0.17, 4) + OnConsentAcceptedChanged 覆盖。
        // 守护：不得再给同一提示叠第二套入场（IsVisible 切换 / Transitions / Animations）。
        var doc = XDocument.Parse(RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "Views", "AccountPanelView.axaml")));
        var reveals = doc.Descendants().Where(e => e.Name.LocalName == "PaperSectionReveal").ToList();

        var consentReveal = Assert.Single(reveals, e => (string?)e.Attribute("IsExpanded") == "{Binding ShowConsentPrompt}");
        Assert.Equal("0.17", (string?)consentReveal.Attribute("ResponseSeconds"));
        Assert.Equal("4", (string?)consentReveal.Attribute("SlideOffset"));

        // 同意提示子树内不得出现第二套显隐动画：没有 IsVisible 绑定、没有内联 Transitions / Animations。
        Assert.DoesNotContain(consentReveal.Descendants(), e => e.Attribute("IsVisible") is not null);
        Assert.DoesNotContain(consentReveal.Descendants(), e => e.Name.LocalName.EndsWith(".Transitions", StringComparison.Ordinal));
        Assert.DoesNotContain(consentReveal.Descendants(), e => e.Name.LocalName.EndsWith(".Animations", StringComparison.Ordinal));
        Assert.DoesNotContain(doc.Descendants(), e => e.Name.LocalName.EndsWith(".Transitions", StringComparison.Ordinal));
        Assert.DoesNotContain(doc.Descendants(), e => e.Name.LocalName.EndsWith(".Animations", StringComparison.Ordinal));

        // ViewModel 侧：同意状态变化驱动 ShowConsentPrompt，由 reveal 的 IsExpanded 承接显隐。
        var vm = RepoRoot.Read(Path.Combine("src", "TeachCraft.App", "ViewModels", "AccountViewModel.cs"));
        Assert.Contains("partial void OnConsentAcceptedChanged(bool value) => UpdateConsentPrompt();", vm, StringComparison.Ordinal);
        Assert.Contains("ShowConsentPrompt = !ConsentAccepted && IsConfigured;", vm, StringComparison.Ordinal);
    }

    [Fact]
    public void ScanTask_SingleIncomingRow_SlideFadeOnlyForRealizedTopRowOfSingleArrival()
    {
        // 单张收件到达时接收记录顶行短滑入（RunSlideFade 0,6,0.14）；批量导入与连发由 ViewModel 合并窗口压成至多一次。
        var xaml = RepoRoot.Read(Path.Combine("src", "Homework.App", "ScanTaskWindow.axaml"));
        var code = RepoRoot.Read(Path.Combine("src", "Homework.App", "ScanTaskWindow.axaml.cs"));
        var vm = RepoRoot.Read(Path.Combine("src", "Homework.App", "Scanning", "ScanTaskViewModel.cs"));

        Assert.Contains("<ItemsControl x:Name=\"ReceivedItems\" ItemsSource=\"{Binding ReceivedFiles}\">", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("WorkDetailsReveal", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("RunSlideFade", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Transitions", xaml, StringComparison.Ordinal);

        Assert.Contains("PaperEntrance.RunSlideFade(top, fromX: 0, fromY: 6, responseSeconds: 0.14);", code, StringComparison.Ordinal);
        Assert.Equal(1, code.Split("PaperEntrance.RunSlideFade(").Length - 1);
        Assert.Contains("ReceivedItems.ContainerFromIndex(0)", code, StringComparison.Ordinal);
        Assert.Contains("DispatcherPriority.Render", code, StringComparison.Ordinal);
        Assert.Contains("_viewModel.SingleIncomingRowAdded += OnSingleIncomingRowAdded;", code, StringComparison.Ordinal);
        Assert.Contains("_viewModel.SingleIncomingRowAdded -= OnSingleIncomingRowAdded;", code, StringComparison.Ordinal);
        Assert.Contains("WindowMotion.Attach(this);", code, StringComparison.Ordinal);

        // ViewModel：只有单条收件到达（ImportIncomingAsync）传 singleRowArrival: true；批量「导入现有文件」不传。
        Assert.Equal(1, vm.Split("singleRowArrival: true").Length - 1);
        var incomingStart = vm.IndexOf("public async Task ImportIncomingAsync(", StringComparison.Ordinal);
        var existingStart = vm.IndexOf("public async Task ImportExistingAsync(", incomingStart, StringComparison.Ordinal);
        var existingEnd = vm.IndexOf("public void AddIncomingFailure(", existingStart, StringComparison.Ordinal);
        Assert.True(incomingStart >= 0 && existingStart > incomingStart && existingEnd > existingStart);
        Assert.Contains("singleRowArrival: true", vm[incomingStart..existingStart], StringComparison.Ordinal);
        Assert.DoesNotContain("singleRowArrival", vm[existingStart..existingEnd], StringComparison.Ordinal);
        Assert.Contains("bool singleRowArrival = false)", vm, StringComparison.Ordinal);
        Assert.Contains("if (singleRowArrival && IsInboxMode)", vm, StringComparison.Ordinal);
        Assert.Contains("ShouldNotifyIncomingRow(nowSeconds, ref _lastIncomingRowAtSeconds)", vm, StringComparison.Ordinal);
    }

    private static void AssertRestTransform(Control target)
    {
        if (target.RenderTransform is null) return;
        if (target.RenderTransform is TranslateTransform tt)
        {
            Assert.Equal(0.0, tt.X);
            Assert.Equal(0.0, tt.Y);
            return;
        }
        if (target.RenderTransform is ScaleTransform st)
        {
            Assert.Equal(1.0, st.ScaleX);
            Assert.Equal(1.0, st.ScaleY);
            return;
        }
        if (target.RenderTransform is TransformGroup group)
        {
            foreach (var child in group.Children)
            {
                if (child is TranslateTransform gtt)
                {
                    Assert.Equal(0.0, gtt.X);
                    Assert.Equal(0.0, gtt.Y);
                }
                else if (child is ScaleTransform gst)
                {
                    Assert.Equal(1.0, gst.ScaleX);
                    Assert.Equal(1.0, gst.ScaleY);
                }
            }
        }
    }
}
