using System.ComponentModel;
using System.Runtime.InteropServices;

namespace TeachCraft.Core.Security;

/// <summary>
/// Windows 原生身份验证器：
/// 1. 优先通过 WinRT COM Interop 调用 Windows.Security.Credentials.UI.UserConsentVerifier
///    （支持 Windows Hello 面部、指纹、PIN 与“更多选项”）；
/// 2. 未配置 Windows Hello 或设备不可用时，自动回退到 Win32 CredUIPromptForWindowsCredentialsW
///    + CredUnPackAuthenticationBufferW + LogonUserW，并校验与当前进程用户 SID 一致；
/// 3. 不新增 NuGet 依赖，保持 net10.0 跨平台编译（非 Windows 入口即刻早退）。
/// </summary>
public sealed class WindowsSystemUserAuthenticator : ISystemUserAuthenticator
{
    private const string UserConsentVerifierClassName = "Windows.Security.Credentials.UI.UserConsentVerifier";

    private static readonly Guid IidUserConsentVerifierStatics =
        new("af4f3f91-564c-4ddc-b8b5-973447627c65");

    private static readonly Guid IidUserConsentVerifierInterop =
        new("39e050c3-4e74-441a-8dc0-b81104df949c");

    private static readonly Guid IidAsyncInfo =
        new("00000036-0000-0000-c000-000000000046");

    private static readonly Guid IidAsyncOpVerificationResult =
        new("fd596ffd-2318-558f-9dbe-d21df43764a5");

    private const uint RoInitMultithreaded = 1;
    private const int RpcEChangedMode = unchecked((int)0x80010106);

    private const int AsyncStatusStarted = 0;
    private const int AsyncStatusCompleted = 1;
    private const int AsyncStatusCanceled = 2;

    private const int AvailabilityAvailable = 0;
    private const int AvailabilityDeviceNotPresent = 1;
    private const int AvailabilityNotConfiguredForUser = 2;
    private const int AvailabilityDisabledByPolicy = 3;
    private const int AvailabilityDeviceBusy = 4;

    private const int VerificationVerified = 0;
    private const int VerificationDeviceNotPresent = 1;
    private const int VerificationNotConfiguredForUser = 2;
    private const int VerificationDisabledByPolicy = 3;
    private const int VerificationDeviceBusy = 4;
    private const int VerificationRetriesExhausted = 5;
    private const int VerificationCanceled = 6;

    private const uint CredUiWinEnumerateCurrentUser = 0x00000200;
    private const int ErrorSuccess = 0;
    private const int ErrorInsufficientBuffer = 122;
    private const int ErrorCancelled = 1223;
    private const int ErrorLogonFailure = 1326;
    private const int ErrorAccountRestriction = 1327;
    private const int ErrorLogonTypeNotGranted = 1385;

    private const uint Logon32LogonInteractive = 2;
    private const uint Logon32LogonNetwork = 3;
    private const uint Logon32ProviderDefault = 0;
    private const uint TokenQuery = 0x0008;
    private const int TokenUserInfoClass = 1;

    public async Task<SystemAuthAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
            return SystemAuthAvailability.UnsupportedPlatform;

        return await Task.Run(() => ProbeAvailabilityCore(cancellationToken), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<SystemAuthResult> VerifyCurrentUserAsync(
        nint ownerWindowHandle,
        string promptMessage,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
            return SystemAuthResult.Unavailable(UnavailableSystemUserAuthenticator.UnsupportedMessage);

        var message = string.IsNullOrWhiteSpace(promptMessage)
            ? "请验证 Windows 身份以继续操作知微。"
            : promptMessage.Trim();

        var helloOutcome = await Task.Run(
                () => TryVerifyWithWindowsHello(ownerWindowHandle, message, cancellationToken),
                cancellationToken)
            .ConfigureAwait(false);

        if (helloOutcome.ShouldReturnDirectly)
            return helloOutcome.Result!;

        return await VerifyWithCredUiOnStaThreadAsync(message, cancellationToken).ConfigureAwait(false);
    }

    private static SystemAuthAvailability ProbeAvailabilityCore(CancellationToken cancellationToken)
    {
        var roHr = RoInitialize(RoInitMultithreaded);
        var shouldUninit = roHr is 0 or 1;
        if (roHr < 0 && roHr != RpcEChangedMode)
            return SystemAuthAvailability.WindowsCredentialFallbackOnly;

        IntPtr hClassName = IntPtr.Zero;
        IntPtr statics = IntPtr.Zero;
        IntPtr asyncOp = IntPtr.Zero;
        try
        {
            if (WindowsCreateString(UserConsentVerifierClassName, UserConsentVerifierClassName.Length, out hClassName) != 0)
                return SystemAuthAvailability.WindowsCredentialFallbackOnly;

            var iidStatics = IidUserConsentVerifierStatics;
            if (RoGetActivationFactory(hClassName, in iidStatics, out statics) != 0 || statics == IntPtr.Zero)
                return SystemAuthAvailability.WindowsCredentialFallbackOnly;

            var vtable = Marshal.ReadIntPtr(statics);
            var checkAvailability = Marshal.GetDelegateForFunctionPointer<CheckAvailabilityAsyncDelegate>(
                Marshal.ReadIntPtr(vtable, 6 * IntPtr.Size));

            if (checkAvailability(statics, out asyncOp) != 0 || asyncOp == IntPtr.Zero)
                return SystemAuthAvailability.WindowsCredentialFallbackOnly;

            if (!TryAwaitWinRtInt32Result(asyncOp, cancellationToken, out var status, out var availability, out _)
                || status != AsyncStatusCompleted)
            {
                return SystemAuthAvailability.WindowsCredentialFallbackOnly;
            }

            return availability switch
            {
                AvailabilityAvailable => SystemAuthAvailability.WindowsHelloReady,
                AvailabilityDisabledByPolicy => SystemAuthAvailability.DisabledByPolicy,
                AvailabilityDeviceNotPresent or AvailabilityNotConfiguredForUser or AvailabilityDeviceBusy
                    => SystemAuthAvailability.WindowsCredentialFallbackOnly,
                _ => SystemAuthAvailability.WindowsCredentialFallbackOnly,
            };
        }
        catch (Exception)
        {
            return SystemAuthAvailability.WindowsCredentialFallbackOnly;
        }
        finally
        {
            if (asyncOp != IntPtr.Zero) Marshal.Release(asyncOp);
            if (statics != IntPtr.Zero) Marshal.Release(statics);
            if (hClassName != IntPtr.Zero) WindowsDeleteString(hClassName);
            if (shouldUninit) RoUninitialize();
        }
    }

    private readonly record struct HelloAttempt(bool ShouldReturnDirectly, SystemAuthResult? Result);

    private static HelloAttempt TryVerifyWithWindowsHello(
        nint ownerWindowHandle,
        string promptMessage,
        CancellationToken cancellationToken)
    {
        var roHr = RoInitialize(RoInitMultithreaded);
        var shouldUninit = roHr is 0 or 1;
        if (roHr < 0 && roHr != RpcEChangedMode)
            return new HelloAttempt(false, null);

        IntPtr hClassName = IntPtr.Zero;
        IntPtr hPrompt = IntPtr.Zero;
        IntPtr statics = IntPtr.Zero;
        IntPtr interop = IntPtr.Zero;
        IntPtr asyncOp = IntPtr.Zero;
        try
        {
            if (WindowsCreateString(UserConsentVerifierClassName, UserConsentVerifierClassName.Length, out hClassName) != 0)
                return new HelloAttempt(false, null);
            if (WindowsCreateString(promptMessage, promptMessage.Length, out hPrompt) != 0)
                return new HelloAttempt(false, null);

            var iidStatics = IidUserConsentVerifierStatics;
            if (RoGetActivationFactory(hClassName, in iidStatics, out statics) != 0 || statics == IntPtr.Zero)
                return new HelloAttempt(false, null);

            var hr = -1;
            if (ownerWindowHandle != 0)
            {
                var iidInterop = IidUserConsentVerifierInterop;
                if (Marshal.QueryInterface(statics, in iidInterop, out interop) == 0 && interop != IntPtr.Zero)
                {
                    var interopVtable = Marshal.ReadIntPtr(interop);
                    var requestForWindow = Marshal.GetDelegateForFunctionPointer<RequestVerificationForWindowAsyncDelegate>(
                        Marshal.ReadIntPtr(interopVtable, 6 * IntPtr.Size));
                    var iidOp = IidAsyncOpVerificationResult;
                    hr = requestForWindow(interop, ownerWindowHandle, hPrompt, in iidOp, out asyncOp);
                }
            }

            if (hr != 0 || asyncOp == IntPtr.Zero)
            {
                if (asyncOp != IntPtr.Zero)
                {
                    Marshal.Release(asyncOp);
                    asyncOp = IntPtr.Zero;
                }

                var staticsVtable = Marshal.ReadIntPtr(statics);
                var requestGeneric = Marshal.GetDelegateForFunctionPointer<RequestVerificationAsyncDelegate>(
                    Marshal.ReadIntPtr(staticsVtable, 7 * IntPtr.Size));
                hr = requestGeneric(statics, hPrompt, out asyncOp);
            }

            if (hr != 0 || asyncOp == IntPtr.Zero)
                return new HelloAttempt(false, null);

            if (!TryAwaitWinRtInt32Result(asyncOp, cancellationToken, out var status, out var result, out var wasCanceled))
            {
                if (wasCanceled || status == AsyncStatusCanceled)
                    return new HelloAttempt(true, SystemAuthResult.Cancelled("已取消 Windows 身份验证。"));
                return new HelloAttempt(false, null);
            }

            return result switch
            {
                VerificationVerified => new HelloAttempt(true,
                    SystemAuthResult.Verified("Windows Hello 验证已通过。", "Windows Hello")),
                VerificationCanceled => new HelloAttempt(true,
                    SystemAuthResult.Cancelled("已取消 Windows Hello 验证。")),
                VerificationDeviceBusy => new HelloAttempt(true,
                    SystemAuthResult.Failed("生物识别或安全设备正忙，请稍后重试。")),
                VerificationRetriesExhausted => new HelloAttempt(true,
                    SystemAuthResult.Failed("连续验证失败次数过多，请稍后重试或改用系统密码。")),
                VerificationDeviceNotPresent or VerificationNotConfiguredForUser or VerificationDisabledByPolicy
                    => new HelloAttempt(false, null),
                _ => new HelloAttempt(false, null),
            };
        }
        catch (Exception)
        {
            return new HelloAttempt(false, null);
        }
        finally
        {
            if (asyncOp != IntPtr.Zero) Marshal.Release(asyncOp);
            if (interop != IntPtr.Zero) Marshal.Release(interop);
            if (statics != IntPtr.Zero) Marshal.Release(statics);
            if (hPrompt != IntPtr.Zero) WindowsDeleteString(hPrompt);
            if (hClassName != IntPtr.Zero) WindowsDeleteString(hClassName);
            if (shouldUninit) RoUninitialize();
        }
    }

    private static bool TryAwaitWinRtInt32Result(
        IntPtr asyncOp,
        CancellationToken cancellationToken,
        out int status,
        out int result,
        out bool wasCanceled)
    {
        status = AsyncStatusStarted;
        result = 0;
        wasCanceled = false;

        var iidAsyncInfo = IidAsyncInfo;
        if (Marshal.QueryInterface(asyncOp, in iidAsyncInfo, out var asyncInfo) != 0 || asyncInfo == IntPtr.Zero)
            return false;

        try
        {
            var infoVtable = Marshal.ReadIntPtr(asyncInfo);
            var getStatus = Marshal.GetDelegateForFunctionPointer<GetAsyncStatusDelegate>(
                Marshal.ReadIntPtr(infoVtable, 7 * IntPtr.Size));
            var cancelOp = Marshal.GetDelegateForFunctionPointer<AsyncInfoActionDelegate>(
                Marshal.ReadIntPtr(infoVtable, 9 * IntPtr.Size));
            var closeOp = Marshal.GetDelegateForFunctionPointer<AsyncInfoActionDelegate>(
                Marshal.ReadIntPtr(infoVtable, 10 * IntPtr.Size));

            try
            {
                while (true)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        cancelOp(asyncInfo);
                        wasCanceled = true;
                        return false;
                    }

                    if (getStatus(asyncInfo, out status) != 0)
                        return false;

                    if (status != AsyncStatusStarted)
                        break;

                    Thread.Sleep(25);
                }

                if (status == AsyncStatusCanceled)
                {
                    wasCanceled = true;
                    return false;
                }

                if (status != AsyncStatusCompleted)
                    return false;

                // 必须在 IAsyncInfo.Close() 之前读取 GetResults，否则返回 RO_E_CLOSED (0x80000013)。
                var opVtable = Marshal.ReadIntPtr(asyncOp);
                var getResults = Marshal.GetDelegateForFunctionPointer<GetResultsInt32Delegate>(
                    Marshal.ReadIntPtr(opVtable, 8 * IntPtr.Size));
                return getResults(asyncOp, out result) == 0;
            }
            finally
            {
                closeOp(asyncInfo);
            }
        }
        finally
        {
            Marshal.Release(asyncInfo);
        }
    }

    private static Task<SystemAuthResult> VerifyWithCredUiOnStaThreadAsync(
        string promptMessage,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
            return Task.FromResult(SystemAuthResult.Unavailable(UnavailableSystemUserAuthenticator.UnsupportedMessage));

        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult(SystemAuthResult.Cancelled("已取消 Windows 身份验证。"));

        var tcs = new TaskCompletionSource<SystemAuthResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                tcs.TrySetResult(VerifyWithCredUiCore(promptMessage));
            }
            catch (Exception)
            {
                tcs.TrySetResult(SystemAuthResult.Failed("无法调用 Windows 登录验证窗口，请重试。"));
            }
        })
        {
            IsBackground = true,
            Name = "TeachCraft-WindowsAuth",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private static SystemAuthResult VerifyWithCredUiCore(string promptMessage)
    {
        // 在独立 STA 线程调用 CredUIPromptForWindowsCredentialsW 时不传跨线程 hwndParent，
        // 避免跨线程所有权导致 ERROR_GEN_FAILURE，同时保持主窗口消息泵流畅响应。
        var info = new CredUiInfo
        {
            cbSize = Marshal.SizeOf<CredUiInfo>(),
            hwndParent = IntPtr.Zero,
            pszCaptionText = "知微 · 安全验证",
            pszMessageText = promptMessage,
            hbmBanner = IntPtr.Zero,
        };

        var outBuffer = IntPtr.Zero;
        uint outSize = 0;
        uint authPackage = 0;
        var save = false;

        try
        {
            var err = CredUIPromptForWindowsCredentialsW(
                ref info,
                0,
                ref authPackage,
                IntPtr.Zero,
                0,
                out outBuffer,
                out outSize,
                ref save,
                CredUiWinEnumerateCurrentUser);

            if (err == ErrorCancelled)
                return SystemAuthResult.Cancelled("已取消 Windows 身份验证。");

            if (err != ErrorSuccess || outBuffer == IntPtr.Zero || outSize == 0)
                return SystemAuthResult.Failed("Windows 身份验证未完成，请重试。");

            if (!TryUnpackCredentials(outBuffer, outSize, out var userName, out var domainName, out var passwordChars))
                return SystemAuthResult.Failed("当前凭证类型无法用于本地密码核验，请确认已设置 Windows PIN 或登录密码。");

            try
            {
                if (string.IsNullOrWhiteSpace(userName))
                    return SystemAuthResult.Failed("未能读取当前输入的用户账户，请重新输入。");

                var password = new string(passwordChars);
                var (effectiveUser, effectiveDomain) = ResolveUserAndDomain(userName, domainName);

                IntPtr logonToken = IntPtr.Zero;
                try
                {
                    var loggedOn = LogonUserW(
                        effectiveUser,
                        effectiveDomain,
                        password,
                        Logon32LogonInteractive,
                        Logon32ProviderDefault,
                        out logonToken);

                    var lastErr = loggedOn ? ErrorSuccess : Marshal.GetLastWin32Error();
                    if (!loggedOn && lastErr == ErrorLogonTypeNotGranted)
                    {
                        loggedOn = LogonUserW(
                            effectiveUser,
                            effectiveDomain,
                            password,
                            Logon32LogonNetwork,
                            Logon32ProviderDefault,
                            out logonToken);
                        lastErr = loggedOn ? ErrorSuccess : Marshal.GetLastWin32Error();
                    }

                    if (!loggedOn || logonToken == IntPtr.Zero)
                    {
                        return lastErr switch
                        {
                            ErrorAccountRestriction => SystemAuthResult.Unavailable(
                                "当前 Windows 账户未设置密码或受系统策略限制，请先在 Windows 设置中配置 PIN 或登录密码。"),
                            ErrorLogonFailure => SystemAuthResult.Failed("Windows 用户名或密码不正确，请重新验证。"),
                            _ => SystemAuthResult.Failed("Windows 凭据核验失败，请确认账户密码正确后重试。"),
                        };
                    }

                    if (!MatchesCurrentProcessUserSid(logonToken))
                        return SystemAuthResult.Failed("验证账户与当前登录的 Windows 用户不一致，无法解锁。");

                    return SystemAuthResult.Verified("Windows 账户密码验证已通过。", "Windows 凭据");
                }
                finally
                {
                    if (logonToken != IntPtr.Zero)
                        CloseHandle(logonToken);
                }
            }
            finally
            {
                Array.Clear(passwordChars);
            }
        }
        finally
        {
            if (outBuffer != IntPtr.Zero)
            {
                if (outSize > 0)
                    ZeroNativeBuffer(outBuffer, outSize);
                Marshal.FreeCoTaskMem(outBuffer);
            }
        }
    }

    private static bool TryUnpackCredentials(
        IntPtr authBuffer,
        uint authBufferSize,
        out string userName,
        out string domainName,
        out char[] passwordChars)
    {
        userName = string.Empty;
        domainName = string.Empty;
        passwordChars = Array.Empty<char>();

        uint userLen = 0;
        uint domainLen = 0;
        uint passLen = 0;

        CredUnPackAuthenticationBufferW(
            0,
            authBuffer,
            authBufferSize,
            null,
            ref userLen,
            null,
            ref domainLen,
            null,
            ref passLen);

        if (Marshal.GetLastWin32Error() != ErrorInsufficientBuffer && userLen == 0)
            return false;

        var userBuf = userLen > 0 ? new char[userLen] : Array.Empty<char>();
        var domainBuf = domainLen > 0 ? new char[domainLen] : Array.Empty<char>();
        var passBuf = passLen > 0 ? new char[passLen] : Array.Empty<char>();

        try
        {
            if (!CredUnPackAuthenticationBufferW(
                    0,
                    authBuffer,
                    authBufferSize,
                    userBuf.Length > 0 ? userBuf : null,
                    ref userLen,
                    domainBuf.Length > 0 ? domainBuf : null,
                    ref domainLen,
                    passBuf.Length > 0 ? passBuf : null,
                    ref passLen))
            {
                Array.Clear(passBuf);
                return false;
            }

            userName = TrimNullTerminated(userBuf);
            domainName = TrimNullTerminated(domainBuf);
            var trimmedPassLen = Array.IndexOf(passBuf, '\0');
            if (trimmedPassLen < 0) trimmedPassLen = passBuf.Length;
            passwordChars = new char[trimmedPassLen];
            Array.Copy(passBuf, passwordChars, trimmedPassLen);
            return true;
        }
        finally
        {
            Array.Clear(userBuf);
            Array.Clear(domainBuf);
            Array.Clear(passBuf);
        }
    }

    private static string TrimNullTerminated(char[] buffer)
    {
        if (buffer.Length == 0) return string.Empty;
        var nullIndex = Array.IndexOf(buffer, '\0');
        return nullIndex >= 0
            ? new string(buffer, 0, nullIndex)
            : new string(buffer);
    }

    private static (string User, string? Domain) ResolveUserAndDomain(string rawUser, string rawDomain)
    {
        var user = rawUser.Trim();
        var domain = rawDomain.Trim();

        if (string.IsNullOrEmpty(domain))
        {
            var slash = user.IndexOf('\\');
            if (slash > 0 && slash < user.Length - 1)
            {
                domain = user[..slash];
                user = user[(slash + 1)..];
            }
        }

        if (!string.IsNullOrEmpty(domain))
            return (user, domain);

        // UPN（如 teacher@outlook.com）在 LogonUserW 中域参数必须传 null。
        return user.Contains('@', StringComparison.Ordinal)
            ? (user, null)
            : (user, ".");
    }

    private static bool MatchesCurrentProcessUserSid(IntPtr logonToken)
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var currentToken) || currentToken == IntPtr.Zero)
            return false;

        IntPtr currentUserBuf = IntPtr.Zero;
        IntPtr logonUserBuf = IntPtr.Zero;
        try
        {
            if (!TryGetTokenUserSid(currentToken, out currentUserBuf, out var currentSid))
                return false;
            if (!TryGetTokenUserSid(logonToken, out logonUserBuf, out var logonSid))
                return false;

            return EqualSid(currentSid, logonSid);
        }
        finally
        {
            if (logonUserBuf != IntPtr.Zero) Marshal.FreeHGlobal(logonUserBuf);
            if (currentUserBuf != IntPtr.Zero) Marshal.FreeHGlobal(currentUserBuf);
            CloseHandle(currentToken);
        }
    }

    private static bool TryGetTokenUserSid(IntPtr token, out IntPtr buffer, out IntPtr sid)
    {
        buffer = IntPtr.Zero;
        sid = IntPtr.Zero;

        GetTokenInformation(token, TokenUserInfoClass, IntPtr.Zero, 0, out var length);
        if (length == 0) return false;

        buffer = Marshal.AllocHGlobal((int)length);
        if (!GetTokenInformation(token, TokenUserInfoClass, buffer, length, out _))
        {
            Marshal.FreeHGlobal(buffer);
            buffer = IntPtr.Zero;
            return false;
        }

        // TOKEN_USER 首字段是 SID_AND_ATTRIBUTES.Sid（指针）。
        sid = Marshal.ReadIntPtr(buffer);
        return sid != IntPtr.Zero;
    }

    private static void ZeroNativeBuffer(IntPtr ptr, uint size)
    {
        var count = checked((int)size);
        for (var i = 0; i < count; i++)
            Marshal.WriteByte(ptr, i, 0);
    }

    [DllImport("combase.dll")]
    private static extern int RoInitialize(uint initType);

    [DllImport("combase.dll")]
    private static extern void RoUninitialize();

    [DllImport("combase.dll")]
    private static extern int WindowsCreateString(
        [MarshalAs(UnmanagedType.LPWStr)] string sourceString,
        int length,
        out IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(
        IntPtr activatableClassId,
        in Guid iid,
        out IntPtr factory);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CheckAvailabilityAsyncDelegate(IntPtr self, out IntPtr asyncOp);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int RequestVerificationAsyncDelegate(IntPtr self, IntPtr message, out IntPtr asyncOp);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int RequestVerificationForWindowAsyncDelegate(
        IntPtr self,
        IntPtr appWindow,
        IntPtr message,
        in Guid riid,
        out IntPtr asyncOp);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetAsyncStatusDelegate(IntPtr self, out int status);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int AsyncInfoActionDelegate(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetResultsInt32Delegate(IntPtr self, out int result);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CredUiInfo
    {
        public int cbSize;
        public IntPtr hwndParent;
        public string? pszMessageText;
        public string? pszCaptionText;
        public IntPtr hbmBanner;
    }

    [DllImport("credui.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CredUIPromptForWindowsCredentialsW(
        ref CredUiInfo pUiInfo,
        int dwAuthError,
        ref uint pulAuthPackage,
        IntPtr pvInAuthBuffer,
        uint ulInAuthBufferSize,
        out IntPtr ppvOutAuthBuffer,
        out uint pulOutAuthBufferSize,
        [MarshalAs(UnmanagedType.Bool)] ref bool pfSave,
        uint dwFlags);

    [DllImport("credui.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredUnPackAuthenticationBufferW(
        uint dwFlags,
        IntPtr pAuthBuffer,
        uint cbAuthBuffer,
        [Out] char[]? pszUserName,
        ref uint pcchMaxUserName,
        [Out] char[]? pszDomainName,
        ref uint pcchMaxDomainName,
        [Out] char[]? pszPassword,
        ref uint pcchMaxPassword);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LogonUserW(
        string lpszUsername,
        string? lpszDomain,
        string lpszPassword,
        uint dwLogonType,
        uint dwLogonProvider,
        out IntPtr phToken);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(
        IntPtr processHandle,
        uint desiredAccess,
        out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle,
        int tokenInformationClass,
        IntPtr tokenInformation,
        uint tokenInformationLength,
        out uint returnLength);

    [DllImport("advapi32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EqualSid(IntPtr pSid1, IntPtr pSid2);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
