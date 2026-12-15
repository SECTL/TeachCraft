namespace FormLedger.Core;

/// <summary>面向老师的可读失败：文案由抛出方给出，界面原样展示。</summary>
public sealed class FormLedgerException : Exception
{
    public FormLedgerException(string message) : base(message)
    {
    }

    public FormLedgerException(string message, Exception inner) : base(message, inner)
    {
    }

    public string UserFacingMessage => Message;
}
