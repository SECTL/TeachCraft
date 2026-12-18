namespace RetryBook.Core;

/// <summary>面向老师的可读失败：文案由抛出方给出，界面原样展示。</summary>
public sealed class RetryBookException : Exception
{
    public RetryBookException(string message) : base(message)
    {
    }

    public RetryBookException(string message, Exception inner) : base(message, inner)
    {
    }

    public string UserFacingMessage => Message;
}
