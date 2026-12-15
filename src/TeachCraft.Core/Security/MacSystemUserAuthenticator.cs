using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace TeachCraft.Core.Security;

/// <summary>
/// macOS 原生身份验证器：
/// 1. 零第三方依赖，保持 net10.0 跨平台编译（非 macOS 入口即刻早退）；
/// 2. 通过 libobjc.A.dylib + LocalAuthentication.framework 调用 LAContext：
///    - 先以 LAPolicyDeviceOwnerAuthenticationWithBiometrics (1) 探测触控 ID / 面容 ID 能力；
///    - 实际解锁统一走 LAPolicyDeviceOwnerAuthentication (2)，由系统原生完成触控 ID / Apple Watch 验证并在不可用时自动回退至 macOS 登录密码；
/// 3. Objective-C reply Block 采用不可变全局块（_NSConcreteGlobalBlock + BLOCK_IS_GLOBAL | BLOCK_HAS_SIGNATURE），
///    兼容 arm64（Apple Silicon）与 x86_64（Intel），避免 Block_release 释放后悬空访问。
/// </summary>
public sealed class MacSystemUserAuthenticator : ISystemUserAuthenticator
{
    private const string LibObjC = "/usr/lib/libobjc.A.dylib";
    private const string LibSystem = "/usr/lib/libSystem.B.dylib";
    private const string LocalAuthenticationFrameworkPath =
        "/System/Library/Frameworks/LocalAuthentication.framework/LocalAuthentication";
    private const string FoundationFrameworkPath =
        "/System/Library/Frameworks/Foundation.framework/Foundation";

    // macOS <dlfcn.h>: #define RTLD_DEFAULT ((void *) -2)
    private static readonly nint RtldDefault = -2;

    // LAPolicy raw values (Apple LocalAuthentication)
    private const nint PolicyDeviceOwnerAuthWithBiometrics = 1;
    private const nint PolicyDeviceOwnerAuth = 2;

    // LABiometryType raw values
    public const nint BiometryTypeNone = 0;
    public const nint BiometryTypeTouchId = 1;
    public const nint BiometryTypeFaceId = 2;
    public const nint BiometryTypeOpticId = 4;

    // LAError raw codes
    public const nint ErrorAuthenticationFailed = -1;
    public const nint ErrorUserCancel = -2;
    public const nint ErrorUserFallback = -3;
    public const nint ErrorSystemCancel = -4;
    public const nint ErrorPasscodeNotSet = -5;
    public const nint ErrorBiometryNotAvailable = -6;
    public const nint ErrorBiometryNotEnrolled = -7;
    public const nint ErrorBiometryLockout = -8;
    public const nint ErrorAppCancel = -9;
    public const nint ErrorInvalidContext = -10;
    public const nint ErrorNotInteractive = -1004;

    // Clang Block ABI flags (libclosure Block_private.h)
    private const int BlockIsGlobal = 1 << 28;
    private const int BlockHasSignature = 1 << 30;
    private const int GlobalBlockWithSignatureFlags = BlockIsGlobal | BlockHasSignature;

    private static readonly int BlockCallIdByteOffset =
        Marshal.OffsetOf<BlockLiteral>(nameof(BlockLiteral.CallId)).ToInt32();

    public static int BlockLiteralSize => Marshal.SizeOf<BlockLiteral>();
    public static int BlockCallIdOffset => BlockCallIdByteOffset;
    public static int BlockDescriptorSize => Marshal.SizeOf<BlockDescriptorWithSignature>();
    public static int BlockSignatureOffset =>
        Marshal.OffsetOf<BlockDescriptorWithSignature>(nameof(BlockDescriptorWithSignature.Signature)).ToInt32();

    [StructLayout(LayoutKind.Sequential)]
    private struct BlockLiteral
    {
        public nint Isa;
        public int Flags;
        public int Reserved;
        public nint Invoke;
        public nint Descriptor;
        public long CallId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlockDescriptorWithSignature
    {
        public nuint Reserved;
        public nuint Size;
        public nint Signature;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void EvaluatePolicyReplyCallback(nint blockPtr, byte success, nint errorPtr);

    private sealed class PendingAuth
    {
        public PendingAuth(string methodLabel)
        {
            MethodLabel = methodLabel;
        }

        public string MethodLabel { get; }
        public TaskCompletionSource<SystemAuthResult> Tcs { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class MacNativeEnvironment
    {
        public required nint GlobalBlockIsa { get; init; }
        public required nint LaContextClass { get; init; }
        public required nint NsStringClass { get; init; }
        public required nint SelAlloc { get; init; }
        public required nint SelInit { get; init; }
        public required nint SelCanEvaluate { get; init; }
        public required nint SelEvaluate { get; init; }
        public required nint SelBiometryType { get; init; }
        public required nint SelInvalidate { get; init; }
        public required nint SelStringWithUtf8 { get; init; }
        public required nint SelCode { get; init; }
        public required nint DescriptorPtr { get; init; }
        public required nint ReplyCallbackPtr { get; init; }
    }

    // 静态持有原生回调委托，确保在进程生命周期内不被 GC 回收。
    private static readonly EvaluatePolicyReplyCallback ReplyCallbackInstance = OnEvaluatePolicyReply;
    private static readonly Lazy<MacNativeEnvironment?> NativeEnv = new(InitializeMacEnvironment);
    private static readonly ConcurrentDictionary<long, PendingAuth> PendingCalls = new();
    private static long _nextCallId;

    private readonly SemaphoreSlim _verifyGate = new(1, 1);

    public async Task<SystemAuthAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsMacOS())
            return SystemAuthAvailability.UnsupportedPlatform;

        return await Task.Run(ProbeAvailabilityCore, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SystemAuthResult> VerifyCurrentUserAsync(
        nint ownerWindowHandle,
        string promptMessage,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsMacOS())
            return SystemAuthResult.Unavailable(UnavailableSystemUserAuthenticator.UnsupportedMessage);

        if (cancellationToken.IsCancellationRequested)
            return SystemAuthResult.Cancelled("已取消 macOS 身份验证。");

        var reason = string.IsNullOrWhiteSpace(promptMessage)
            ? "解除知微只读保护并恢复编辑"
            : promptMessage.Trim();

        try
        {
            await _verifyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return SystemAuthResult.Cancelled("已取消 macOS 身份验证。");
        }

        try
        {
            return await VerifyWithLocalAuthenticationAsync(reason, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _verifyGate.Release();
        }
    }

    public static SystemAuthAvailability MapAvailabilityFailureCode(nint errorCode) => errorCode switch
    {
        ErrorPasscodeNotSet => SystemAuthAvailability.SystemPasscodeNotSet,
        ErrorBiometryLockout => SystemAuthAvailability.MacPasswordFallbackOnly,
        _ => SystemAuthAvailability.UnsupportedPlatform,
    };

    public static SystemAuthResult MapAuthErrorCode(nint errorCode) => errorCode switch
    {
        ErrorUserCancel or ErrorAppCancel =>
            SystemAuthResult.Cancelled("已取消 macOS 身份验证。"),
        ErrorSystemCancel =>
            SystemAuthResult.Cancelled("系统已中断本次身份验证，请重试。"),
        ErrorAuthenticationFailed =>
            SystemAuthResult.Failed("身份验证未通过，请确认指纹或登录密码后重试。"),
        ErrorPasscodeNotSet =>
            SystemAuthResult.Unavailable("当前 macOS 账户未设置登录密码，请先在系统设置中设置密码。"),
        ErrorBiometryLockout =>
            SystemAuthResult.Failed("生物识别已暂时锁定，请使用 macOS 登录密码验证。"),
        ErrorNotInteractive =>
            SystemAuthResult.Unavailable("当前环境无法弹出系统验证窗口，请将知微切到前台后重试。"),
        ErrorBiometryNotAvailable or ErrorBiometryNotEnrolled =>
            SystemAuthResult.Failed("当前无法使用生物识别，请改用 macOS 登录密码验证。"),
        ErrorInvalidContext =>
            SystemAuthResult.Cancelled("本次验证会话已失效，请重新触发验证。"),
        _ =>
            SystemAuthResult.Failed("macOS 身份验证未能完成，请重试。"),
    };

    public static string FormatBiometryMethodLabel(nint biometryType) => biometryType switch
    {
        BiometryTypeTouchId => "触控 ID / macOS 登录",
        BiometryTypeFaceId => "面容 ID / macOS 登录",
        BiometryTypeOpticId => "视控 ID / macOS 登录",
        _ => "macOS 登录密码",
    };

    private static SystemAuthAvailability ProbeAvailabilityCore()
    {
        var env = NativeEnv.Value;
        if (env is null)
            return SystemAuthAvailability.UnsupportedPlatform;

        var pool = ObjcAutoreleasePoolPush();
        try
        {
            var ctx = CreateLaContext(env);
            if (ctx == 0)
                return SystemAuthAvailability.UnsupportedPlatform;

            try
            {
                nint bioError = 0;
                if (ObjcMsgSendCanEvaluatePolicy(ctx, env.SelCanEvaluate, PolicyDeviceOwnerAuthWithBiometrics, ref bioError) != 0)
                    return SystemAuthAvailability.MacBiometryReady;

                nint ownerError = 0;
                if (ObjcMsgSendCanEvaluatePolicy(ctx, env.SelCanEvaluate, PolicyDeviceOwnerAuth, ref ownerError) != 0)
                    return SystemAuthAvailability.MacPasswordFallbackOnly;

                var code = ownerError != 0 ? ObjcMsgSendNInt(ownerError, env.SelCode) : 0;
                return MapAvailabilityFailureCode(code);
            }
            finally
            {
                ObjcRelease(ctx);
            }
        }
        catch (Exception)
        {
            return SystemAuthAvailability.UnsupportedPlatform;
        }
        finally
        {
            ObjcAutoreleasePoolPop(pool);
        }
    }

    private static async Task<SystemAuthResult> VerifyWithLocalAuthenticationAsync(
        string reason,
        CancellationToken cancellationToken)
    {
        var env = NativeEnv.Value;
        if (env is null)
            return SystemAuthResult.Unavailable("当前系统无法加载 macOS LocalAuthentication 验证框架。");

        nint ctx = 0;
        var ctxGate = new object();
        var ctxReleased = false;
        long callId = 0;
        PendingAuth? pending = null;

        try
        {
            string methodLabel;
            var prepPool = ObjcAutoreleasePoolPush();
            try
            {
                ctx = CreateLaContext(env);
                if (ctx == 0)
                    return SystemAuthResult.Unavailable("无法初始化 macOS 身份验证上下文。");

                nint bioError = 0;
                var bioReady = ObjcMsgSendCanEvaluatePolicy(
                    ctx, env.SelCanEvaluate, PolicyDeviceOwnerAuthWithBiometrics, ref bioError) != 0;
                var biometryType = bioReady ? ObjcMsgSendNInt(ctx, env.SelBiometryType) : BiometryTypeNone;
                methodLabel = FormatBiometryMethodLabel(biometryType);

                nint ownerError = 0;
                if (ObjcMsgSendCanEvaluatePolicy(ctx, env.SelCanEvaluate, PolicyDeviceOwnerAuth, ref ownerError) == 0)
                {
                    var code = ownerError != 0 ? ObjcMsgSendNInt(ownerError, env.SelCode) : 0;
                    return MapAuthErrorCode(code);
                }

                callId = Interlocked.Increment(ref _nextCallId);
                pending = new PendingAuth(methodLabel);
                PendingCalls[callId] = pending;

                // 分配 40 字节不可变全局块（不释放，彻底杜绝 LocalAuthentication 回调返回后执行 Block_release 时访问悬空内存）。
                var blockPtr = AllocateGlobalReplyBlock(env, callId);

                var utf8Reason = Marshal.StringToCoTaskMemUTF8(reason);
                try
                {
                    var nsReason = ObjcMsgSendPtrFromPtr(env.NsStringClass, env.SelStringWithUtf8, utf8Reason);
                    if (nsReason == 0)
                    {
                        PendingCalls.TryRemove(callId, out _);
                        return SystemAuthResult.Failed("无法创建 macOS 验证提示文案，请重试。");
                    }

                    ObjcMsgSendEvaluatePolicy(ctx, env.SelEvaluate, PolicyDeviceOwnerAuth, nsReason, blockPtr);
                }
                finally
                {
                    Marshal.FreeCoTaskMem(utf8Reason);
                }
            }
            finally
            {
                ObjcAutoreleasePoolPop(prepPool);
            }

            using var cancelReg = cancellationToken.Register(() =>
            {
                lock (ctxGate)
                {
                    if (!ctxReleased && ctx != 0)
                    {
                        try
                        {
                            ObjcMsgSendVoid(ctx, env.SelInvalidate);
                        }
                        catch (Exception)
                        {
                        }
                    }
                }
            });

            if (cancellationToken.CanBeCanceled)
            {
                using var cancelWaitCts = new CancellationTokenSource();
                var waitTask = pending.Tcs.Task;
                using var onCancel = cancellationToken.Register(() => cancelWaitCts.CancelAfter(TimeSpan.FromSeconds(3)));
                try
                {
                    return await waitTask.WaitAsync(cancelWaitCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    PendingCalls.TryRemove(callId, out _);
                    return SystemAuthResult.Cancelled("已取消 macOS 身份验证。");
                }
            }

            return await pending.Tcs.Task.ConfigureAwait(false);
        }
        catch (Exception)
        {
            if (callId != 0)
                PendingCalls.TryRemove(callId, out _);
            return SystemAuthResult.Failed("调用 macOS 身份验证时出现异常，请重试。");
        }
        finally
        {
            lock (ctxGate)
            {
                ctxReleased = true;
                if (ctx != 0)
                {
                    try
                    {
                        ObjcRelease(ctx);
                    }
                    catch (Exception)
                    {
                    }
                    ctx = 0;
                }
            }
        }
    }

    private static nint CreateLaContext(MacNativeEnvironment env)
    {
        var allocated = ObjcMsgSendPtr(env.LaContextClass, env.SelAlloc);
        if (allocated == 0)
            return 0;

        return ObjcMsgSendPtr(allocated, env.SelInit);
    }

    private static nint AllocateGlobalReplyBlock(MacNativeEnvironment env, long callId)
    {
        var literal = new BlockLiteral
        {
            Isa = env.GlobalBlockIsa,
            Flags = GlobalBlockWithSignatureFlags,
            Reserved = 0,
            Invoke = env.ReplyCallbackPtr,
            Descriptor = env.DescriptorPtr,
            CallId = callId,
        };

        var ptr = Marshal.AllocHGlobal(Marshal.SizeOf<BlockLiteral>());
        Marshal.StructureToPtr(literal, ptr, fDeleteOld: false);
        return ptr;
    }

    private static void OnEvaluatePolicyReply(nint blockPtr, byte success, nint errorPtr)
    {
        try
        {
            if (blockPtr == 0)
                return;

            var callId = Marshal.ReadInt64(blockPtr, BlockCallIdByteOffset);
            if (!PendingCalls.TryRemove(callId, out var pending))
                return;

            if (success != 0)
            {
                pending.Tcs.TrySetResult(
                    SystemAuthResult.Verified("macOS 身份验证已通过。", pending.MethodLabel));
                return;
            }

            nint errorCode = 0;
            if (errorPtr != 0 && NativeEnv.Value is { } env)
            {
                var pool = ObjcAutoreleasePoolPush();
                try
                {
                    errorCode = ObjcMsgSendNInt(errorPtr, env.SelCode);
                }
                finally
                {
                    ObjcAutoreleasePoolPop(pool);
                }
            }

            pending.Tcs.TrySetResult(MapAuthErrorCode(errorCode));
        }
        catch (Exception)
        {
            // 绝不允许托管异常跨越原生 Objective-C / libdispatch 回调边界。
        }
    }

    private static MacNativeEnvironment? InitializeMacEnvironment()
    {
        if (!OperatingSystem.IsMacOS())
            return null;

        try
        {
            NativeLibrary.TryLoad(FoundationFrameworkPath, out _);

            var laLoaded =
                NativeLibrary.TryLoad(LocalAuthenticationFrameworkPath, out _) ||
                NativeLibrary.TryLoad("LocalAuthentication.framework/LocalAuthentication", out _) ||
                NativeLibrary.TryLoad("LocalAuthentication", out _);
            if (!laLoaded)
                return null;

            var globalBlockIsa = ResolveGlobalBlockIsa();
            if (globalBlockIsa == 0)
                return null;

            var laContextClass = ObjcGetClass("LAContext");
            var nsStringClass = ObjcGetClass("NSString");
            if (laContextClass == 0 || nsStringClass == 0)
                return null;

            // arm64 下 ObjC BOOL 为 C99 bool ('B')，x86_64 下为 signed char ('c')。
            var signatureText = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? "v24@?0B8@16"
                : "v24@?0c8@16";

            var signaturePtr = Marshal.StringToHGlobalAnsi(signatureText);
            var descriptor = new BlockDescriptorWithSignature
            {
                Reserved = 0,
                Size = (nuint)Marshal.SizeOf<BlockLiteral>(),
                Signature = signaturePtr,
            };
            var descriptorPtr = Marshal.AllocHGlobal(Marshal.SizeOf<BlockDescriptorWithSignature>());
            Marshal.StructureToPtr(descriptor, descriptorPtr, fDeleteOld: false);

            var callbackPtr = Marshal.GetFunctionPointerForDelegate(ReplyCallbackInstance);

            return new MacNativeEnvironment
            {
                GlobalBlockIsa = globalBlockIsa,
                LaContextClass = laContextClass,
                NsStringClass = nsStringClass,
                SelAlloc = SelRegisterName("alloc"),
                SelInit = SelRegisterName("init"),
                SelCanEvaluate = SelRegisterName("canEvaluatePolicy:error:"),
                SelEvaluate = SelRegisterName("evaluatePolicy:localizedReason:reply:"),
                SelBiometryType = SelRegisterName("biometryType"),
                SelInvalidate = SelRegisterName("invalidate"),
                SelStringWithUtf8 = SelRegisterName("stringWithUTF8String:"),
                SelCode = SelRegisterName("code"),
                DescriptorPtr = descriptorPtr,
                ReplyCallbackPtr = callbackPtr,
            };
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static nint ResolveGlobalBlockIsa()
    {
        try
        {
            var viaDefault = DlSym(RtldDefault, "_NSConcreteGlobalBlock");
            if (viaDefault != 0)
                return viaDefault;
        }
        catch (Exception)
        {
        }

        if (NativeLibrary.TryLoad(LibSystem, out var libSystem)
            && NativeLibrary.TryGetExport(libSystem, "_NSConcreteGlobalBlock", out var sysExport)
            && sysExport != 0)
        {
            return sysExport;
        }

        if (NativeLibrary.TryLoad("/usr/lib/system/libsystem_blocks.dylib", out var libBlocks)
            && NativeLibrary.TryGetExport(libBlocks, "_NSConcreteGlobalBlock", out var blocksExport)
            && blocksExport != 0)
        {
            return blocksExport;
        }

        return 0;
    }

    [DllImport(LibSystem, EntryPoint = "dlsym", CharSet = CharSet.Ansi)]
    private static extern nint DlSym(nint handle, string symbol);

    [DllImport(LibObjC, EntryPoint = "objc_getClass", CharSet = CharSet.Ansi)]
    private static extern nint ObjcGetClass(string name);

    [DllImport(LibObjC, EntryPoint = "sel_registerName", CharSet = CharSet.Ansi)]
    private static extern nint SelRegisterName(string name);

    [DllImport(LibObjC, EntryPoint = "objc_autoreleasePoolPush")]
    private static extern nint ObjcAutoreleasePoolPush();

    [DllImport(LibObjC, EntryPoint = "objc_autoreleasePoolPop")]
    private static extern void ObjcAutoreleasePoolPop(nint pool);

    [DllImport(LibObjC, EntryPoint = "objc_release")]
    private static extern void ObjcRelease(nint obj);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern nint ObjcMsgSendPtr(nint receiver, nint selector);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern void ObjcMsgSendVoid(nint receiver, nint selector);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern nint ObjcMsgSendNInt(nint receiver, nint selector);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern nint ObjcMsgSendPtrFromPtr(nint receiver, nint selector, nint arg1);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern byte ObjcMsgSendCanEvaluatePolicy(
        nint receiver,
        nint selector,
        nint policy,
        ref nint error);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern void ObjcMsgSendEvaluatePolicy(
        nint receiver,
        nint selector,
        nint policy,
        nint localizedReason,
        nint replyBlock);
}
