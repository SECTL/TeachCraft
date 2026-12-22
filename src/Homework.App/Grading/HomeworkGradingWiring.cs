using System.Net.Http;
using Homework.Core.Grading;
using TeachCraft.Core.Updating;

namespace Homework.App.Grading
{
    /// <summary>
    /// 批改引擎的唯一装配点。App / 窗口侧只能经这里取引擎，不得自己 new HttpGradingEngine——
    /// 否则走查路径会漏掉「默认关闭」这道闸，一次截图就真去连模型了。
    /// </summary>
    public static class HomeworkGradingWiring
    {
        public const int DefaultTimeoutSeconds = HomeworkGradingSettings.DefaultTimeoutSeconds;
        public const int ReferenceTimeoutSeconds = 180;
        public const double DefaultTemperature = 0.2;

        public static IGradingEngine Create(
            bool isWalkthrough, HomeworkGradingSettings settings, HttpMessageHandler? handler = null)
        {
            ArgumentNullException.ThrowIfNull(settings);
            var timeout = settings.Normalized().TimeoutSeconds;
            return (IGradingEngine?)TryCreateHttpEngine(isWalkthrough, settings.Enabled, settings, handler, timeout)
                ?? new NoopGradingEngine();
        }

        /// <summary>
        /// AI 匹配读取器的唯一装配点：走查、开关关闭（AiMatchingEnabled）、
        /// 地址 / 模型 / 凭据任一缺失，一律返回恒空读数的 Noop——一次截图也不能真的去连模型。
        /// 与批改共用同一只引擎（HttpGradingEngine 同时实现读取口），不得在此之外自行构造。
        /// </summary>
        public static IRosterMatchReader CreateRosterReader(
            bool isWalkthrough, HomeworkGradingSettings settings, HttpMessageHandler? handler = null)
        {
            ArgumentNullException.ThrowIfNull(settings);
            var timeout = settings.Normalized().TimeoutSeconds;
            return (IRosterMatchReader?)TryCreateHttpEngine(isWalkthrough, settings.AiMatchingEnabled, settings, handler, timeout)
                ?? new NoopGradingEngine();
        }

        /// <summary>原卷/默写参考卷识读引擎唯一装配点：未开启 AI、走查模式或接口配置不全时恒返回 Noop（零网络请求）。</summary>
        public static IReferencePaperReader CreateReferencePaperReader(
            bool isWalkthrough, HomeworkGradingSettings settings, HttpMessageHandler? handler = null)
        {
            ArgumentNullException.ThrowIfNull(settings);
            var timeout = Math.Max(ReferenceTimeoutSeconds, settings.Normalized().TimeoutSeconds);
            return (IReferencePaperReader?)TryCreateHttpEngine(
                isWalkthrough, settings.Enabled, settings, handler, timeout)
                ?? new NoopGradingEngine();
        }

        /// <summary>AI 自动框选题目区域引擎唯一装配点：未开启 AI、走查模式或接口配置不全时恒返回 Noop（零网络请求）。</summary>
        public static IQuestionRegionDetector CreateRegionDetector(
            bool isWalkthrough, HomeworkGradingSettings settings, HttpMessageHandler? handler = null)
        {
            ArgumentNullException.ThrowIfNull(settings);
            var timeout = Math.Max(ReferenceTimeoutSeconds, settings.Normalized().TimeoutSeconds);
            return (IQuestionRegionDetector?)TryCreateHttpEngine(
                isWalkthrough, settings.Enabled, settings, handler, timeout)
                ?? new NoopGradingEngine();
        }

        /// <summary>默写/听写清单 AI 生成引擎唯一装配点：未开启 AI 或走查时返回 Noop（零网络请求）。</summary>
        public static IDictationGenerator CreateDictationGenerator(
            bool isWalkthrough, HomeworkGradingSettings settings, HttpMessageHandler? handler = null)
        {
            ArgumentNullException.ThrowIfNull(settings);
            var timeout = settings.Normalized().TimeoutSeconds;
            return (IDictationGenerator?)TryCreateHttpEngine(isWalkthrough, settings.Enabled, settings, handler, timeout)
                ?? new NoopGradingEngine();
        }

        private static HttpGradingEngine? TryCreateHttpEngine(
            bool isWalkthrough, bool gateEnabled, HomeworkGradingSettings settings,
            HttpMessageHandler? handler, int timeoutSeconds = DefaultTimeoutSeconds)
        {
            if (isWalkthrough
                || !gateEnabled
                || string.IsNullOrWhiteSpace(settings.BaseUrl)
                || string.IsNullOrWhiteSpace(settings.Model)
                || string.IsNullOrWhiteSpace(settings.ApiKey))
                return null;

            var options = new GradingEngineOptions(
                settings.BaseUrl, settings.Model, settings.ApiKey, settings.MaxEdge,
                timeoutSeconds, DefaultTemperature, settings.Effort);
            return new HttpGradingEngine(options, handler ?? SharedHandlers.Default);
        }

        /// <summary>
        /// 总控 Agent 对话客户端的唯一装配点：走查、批改与匹配开关同时关闭、或接口信息不完整时，
        /// 一律返回 <see cref="NoopMasterAgentLlmClient"/>（零网络请求）。
        /// </summary>
        public static IMasterAgentLlmClient CreateMasterAgent(
            bool isWalkthrough, HomeworkGradingSettings settings, HttpMessageHandler? handler = null)
        {
            ArgumentNullException.ThrowIfNull(settings);

            if (isWalkthrough
                || (!settings.Enabled && !settings.AiMatchingEnabled)
                || string.IsNullOrWhiteSpace(settings.BaseUrl)
                || string.IsNullOrWhiteSpace(settings.Model)
                || string.IsNullOrWhiteSpace(settings.ApiKey))
            {
                return new NoopMasterAgentLlmClient();
            }

            var timeout = Math.Max(120, settings.Normalized().TimeoutSeconds);
            var options = new GradingEngineOptions(
                settings.BaseUrl, settings.Model, settings.ApiKey, settings.MaxEdge,
                TimeoutSeconds: timeout, DefaultTemperature, settings.Effort);
            return new HttpMasterAgentLlmClient(options, handler ?? SharedHandlers.Default);
        }
    }
}
