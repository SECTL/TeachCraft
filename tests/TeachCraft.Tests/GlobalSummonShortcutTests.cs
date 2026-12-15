using TeachCraft.App.GlobalSummon;

namespace TeachCraft.Tests;

/// <summary>
/// 全局唤起的组合键解析与注册生命周期。
/// 全部用 Fake <see cref="IGlobalShortcutService"/>：注册、注销、冲突与平台降级
/// 都不需要真的去抢系统热键，也不会在测试机上留下任何注册。
/// </summary>
public sealed class GlobalSummonShortcutTests
{
    private static GlobalSummonController NewController(
        out FakeGlobalShortcutService shortcuts,
        out InMemoryGlobalSummonSettingsStore settings,
        bool isSupported = true,
        string? unsupportedReason = null)
    {
        shortcuts = new FakeGlobalShortcutService(
            isSupported: isSupported,
            unsupportedReason: unsupportedReason);
        settings = new InMemoryGlobalSummonSettingsStore();
        return new GlobalSummonController(
            shortcuts,
            settings,
            new AlwaysOpenGlobalSummonGuardSource());
    }

    // ----------------------------- 组合键 -----------------------------

    [Fact]
    public void SuggestedGesture_DoesNotForceTheInAppCtrlK()
    {
        var gesture = GlobalShortcutGesture.Default;

        // 建议值必须带修饰键，并且不是应用内面板占着的那个组合。
        Assert.True(gesture.Control);
        Assert.True(gesture.Shift);
        Assert.Equal("Ctrl + Shift + K", gesture.Display);
        Assert.NotEqual("Ctrl+K", gesture.Normalized);
    }

    [Theory]
    [InlineData("Ctrl + Shift + K")]
    [InlineData("ctrl+shift+k")]
    [InlineData("Ctrl＋Shift＋K")]
    [InlineData("控制 Shift K")]
    public void TryParse_AcceptsTheFormsTeachersActuallyType(string text)
    {
        Assert.True(GlobalShortcutGesture.TryParse(text, out var gesture, out var error), error);
        Assert.True(gesture.Control);
        Assert.True(gesture.Shift);
        Assert.Equal("K", gesture.KeyName);
        Assert.Equal("Ctrl+Shift+K", gesture.Normalized);
    }

    [Fact]
    public void TryParse_RejectsBareKeyBecauseItWouldStealTyping()
    {
        Assert.False(GlobalShortcutGesture.TryParse("K", out _, out var error));
        Assert.Contains("修饰键", error);
    }

    [Fact]
    public void TryParse_RejectsUnknownKeyAndTwoMainKeys()
    {
        Assert.False(GlobalShortcutGesture.TryParse("Ctrl+Shift+名字", out _, out var unknown));
        Assert.Contains("不认得按键", unknown);

        Assert.False(GlobalShortcutGesture.TryParse("Ctrl+K+Shift+J", out _, out var two));
        Assert.Contains("只能有一个主按键", two);
    }

    [Fact]
    public void TryParse_RejectsEmptyText()
    {
        Assert.False(GlobalShortcutGesture.TryParse("   ", out _, out var error));
        Assert.Contains("请填写组合键", error);
    }

    [Fact]
    public void ParseOrDefault_FallsBackToSuggestionOnGarbage()
    {
        Assert.Equal(GlobalShortcutGesture.Default.Normalized, GlobalShortcutGesture.ParseOrDefault("胡说八道").Normalized);
    }

    [Fact]
    public void KeyCodes_ExistForEverySupportedKey()
    {
        Assert.True(GlobalShortcutGesture.Default.TryGetKeyCodes(out var codes));
        Assert.True(codes.WindowsVirtualKey > 0);
        Assert.True(codes.MacVirtualKey > 0);
        Assert.True(codes.X11Keysym > 0);
    }

    // ----------------------------- 注册 / 注销 / 冲突 / 降级 -----------------------------

    [Fact]
    public void Enable_RegistersAndPersistsTheChosenGesture()
    {
        var controller = NewController(out var shortcuts, out var settings);

        var result = controller.TryEnable("Ctrl + Alt + K");

        Assert.True(result.Succeeded);
        Assert.True(controller.IsEnabled);
        Assert.True(shortcuts.IsRegistered);
        Assert.Equal("Ctrl+Alt+K", shortcuts.RegisteredGesture!.Normalized);
        Assert.True(settings.Load().Enabled);
        Assert.Equal("Ctrl+Alt+K", settings.Load().Gesture);
    }

    [Fact]
    public void Enable_WhenTheCombinationIsTaken_StaysOffAndSaysSo()
    {
        var controller = NewController(out var shortcuts, out var settings);
        shortcuts.NextRegistration = GlobalShortcutRegistration.Failed(
            GlobalShortcutFailure.Conflict,
            "组合键 Ctrl + Alt + K 已被其他程序占用，请换一个组合键。");

        var result = controller.TryEnable("Ctrl + Alt + K");

        Assert.False(result.Succeeded);
        Assert.Equal(GlobalShortcutFailure.Conflict, result.Failure);
        Assert.Contains("已被其他程序占用", result.Message);
        Assert.False(controller.IsEnabled);
        Assert.False(settings.Load().Enabled);
        // 明确提示，不静默降级：状态文案必须留着原因。
        Assert.Contains("已被其他程序占用", controller.StatusText);
    }

    [Fact]
    public void Enable_OnUnsupportedPlatform_NeverPretendsToSucceed()
    {
        var controller = NewController(
            out var shortcuts,
            out var settings,
            isSupported: false,
            unsupportedReason: "当前是 Wayland 会话，系统不允许普通应用注册全局热键；应用内 Ctrl+K 仍然可用。");

        var result = controller.TryEnable("Ctrl + Shift + K");

        Assert.False(result.Succeeded);
        Assert.Equal(GlobalShortcutFailure.PlatformUnsupported, result.Failure);
        Assert.Contains("Wayland", result.Message);
        Assert.False(controller.IsEnabled);
        Assert.False(shortcuts.IsRegistered);
        Assert.False(settings.Load().Enabled);
        Assert.Equal(0, shortcuts.RegisterCount);
    }

    [Fact]
    public void Enable_WithAnInvalidGesture_DoesNotTouchTheService()
    {
        var controller = NewController(out var shortcuts, out _);

        var result = controller.TryEnable("K");

        Assert.False(result.Succeeded);
        Assert.Equal(GlobalShortcutFailure.InvalidGesture, result.Failure);
        Assert.Equal(0, shortcuts.RegisterCount);
    }

    [Fact]
    public void Disable_UnregistersAndPersistsOff()
    {
        var controller = NewController(out var shortcuts, out var settings);
        controller.TryEnable("Ctrl + Shift + K");

        controller.Disable();

        Assert.False(controller.IsEnabled);
        Assert.False(shortcuts.IsRegistered);
        Assert.False(settings.Load().Enabled);
        // 组合键偏好留着：关掉再开不必重新输入。
        Assert.Equal("Ctrl+Shift+K", settings.Load().Gesture);
    }

    [Fact]
    public void Restore_RetriesTheStoredGestureAndReportsFailureWithoutLosingThePreference()
    {
        var shortcuts = new FakeGlobalShortcutService();
        var settings = new InMemoryGlobalSummonSettingsStore(
            new GlobalSummonSettings(true, "Ctrl+Shift+K"));
        shortcuts.NextRegistration = GlobalShortcutRegistration.Failed(
            GlobalShortcutFailure.Conflict,
            "组合键 Ctrl + Shift + K 已被其他程序占用，请换一个组合键。");
        var controller = new GlobalSummonController(
            shortcuts, settings, new AlwaysOpenGlobalSummonGuardSource());

        var result = controller.RestoreFromSettings();

        Assert.False(result.Succeeded);
        Assert.False(controller.IsEnabled);
        Assert.Contains("已被其他程序占用", controller.StatusText);
        // 磁盘上的偏好不悄悄改掉：老师下次可以换组合键，而不是发现开关自己关了。
        Assert.True(settings.Load().Enabled);
    }

    [Fact]
    public void Restore_WhenDisabled_DoesNotRegisterAnything()
    {
        var controller = NewController(out var shortcuts, out _);

        controller.RestoreFromSettings();

        Assert.False(controller.IsEnabled);
        Assert.Equal(0, shortcuts.RegisterCount);
    }

    [Fact]
    public void Dispose_UnregistersSoNoHotkeySurvivesTheProcess()
    {
        var controller = NewController(out var shortcuts, out _);
        controller.TryEnable("Ctrl + Shift + K");

        controller.Dispose();

        Assert.True(shortcuts.Disposed);
        Assert.False(shortcuts.IsRegistered);
    }

    [Fact]
    public void HotkeyPress_RaisesShortcutPressed()
    {
        var controller = NewController(out var shortcuts, out _);
        controller.TryEnable("Ctrl + Shift + K");

        var pressed = 0;
        controller.ShortcutPressed += (_, _) => pressed++;
        shortcuts.RaiseTriggered();

        Assert.Equal(1, pressed);
    }
}
