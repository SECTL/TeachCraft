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
        public const int DefaultTimeoutSeconds = 60;
        public const double DefaultTemperature = 0.2;

        public static IGradingEngine Create(
            bool isWalkthrough, HomeworkGradingSettings settings, HttpMessageHandler? handler = null)
        {
            ArgumentNullException.ThrowIfNull(settings);

            // 走查、开关关闭、地址 / 模型 / 凭据任一缺失，一律不构造联网引擎。
            // 即使本机偏好写着 Enabled=true，一次截图也不能真的去连模型。
            if (isWalkthrough
                || !settings.Enabled
                || string.IsNullOrWhiteSpace(settings.BaseUrl)
                || string.IsNullOrWhiteSpace(settings.Model)
                || string.IsNullOrWhiteSpace(settings.ApiKey))
                return new NoopGradingEngine();

            var options = new GradingEngineOptions(
                settings.BaseUrl, settings.Model, settings.ApiKey, settings.MaxEdge,
                DefaultTimeoutSeconds, DefaultTemperature, settings.Effort);
            return new HttpGradingEngine(options, handler ?? SharedHandlers.Default);
        }

        /// <summary>
        /// AI 匹配读取器的唯一装配点：走查、开关关闭（AiMatchingEnabled）、
        /// 地址 / 模型 / 凭据任一缺失，一律返回恒空读数的 Noop——一次截图也不能真的去连模型。
        /// 与批改共用同一只引擎（HttpGradingEngine 同时实现两个读取口），不得在此之外自行构造。
        /// </summary>
        public static IRosterMatchReader CreateRosterReader(
            bool isWalkthrough, HomeworkGradingSettings settings, HttpMessageHandler? handler = null)
        {
            ArgumentNullException.ThrowIfNull(settings);

            if (isWalkthrough
                || !settings.AiMatchingEnabled
                || string.IsNullOrWhiteSpace(settings.BaseUrl)
                || string.IsNullOrWhiteSpace(settings.Model)
                || string.IsNullOrWhiteSpace(settings.ApiKey))
                return new NoopGradingEngine();

            var options = new GradingEngineOptions(
                settings.BaseUrl, settings.Model, settings.ApiKey, settings.MaxEdge,
                DefaultTimeoutSeconds, DefaultTemperature, settings.Effort);
            return new HttpGradingEngine(options, handler ?? SharedHandlers.Default);
        }
    }
}
