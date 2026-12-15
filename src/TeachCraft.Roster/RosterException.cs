namespace TeachCraft.Roster;

/// <summary>
/// 名单库的业务异常：消息本身就是给老师看的一句中文。
/// <see cref="UserFacingMessage"/> 让 <c>ErrorText.Describe</c> 原样透传，不把 CLR 原文抛到界面上。
/// </summary>
public sealed class RosterException : Exception
{
    public RosterException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }

    public string UserFacingMessage => Message;
}
