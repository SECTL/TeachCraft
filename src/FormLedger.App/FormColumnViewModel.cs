using CommunityToolkit.Mvvm.ComponentModel;
using FormLedger.Core.Models;

namespace FormLedger.App;

/// <summary>
/// 列清单里的一行：改表头、改宽度、删除。改完立刻通知视图模型重建表格。
/// </summary>
public sealed class FormColumnViewModel : ObservableObject
{
    private readonly Action _changed;
    private string _header;
    private double _width;

    public FormColumnViewModel(FormColumn column, Action changed)
    {
        Column = column;
        _changed = changed;
        _header = column.Header;
        _width = column.Width;
    }

    public FormColumn Column { get; }

    public string Key => Column.Key;

    public bool CanRemove => Column.Removable;

    public string KindLabel => Column.Kind switch
    {
        FormColumnKind.Index => "序号",
        FormColumnKind.RowLabel => "行标签",
        FormColumnKind.RosterField => "名单字段",
        FormColumnKind.Blank => "空白",
        FormColumnKind.Date => "日期列",
        FormColumnKind.Period => "序号列",
        _ => string.Empty,
    };

    public string Header
    {
        get => _header;
        set
        {
            if (SetProperty(ref _header, value)) _changed();
        }
    }

    /// <summary>相对宽度，同时是 Excel 的列宽。界面用 NumericUpDown 编辑，故为 decimal?。</summary>
    public decimal? Width
    {
        get => _width > 0 ? (decimal)_width : null;
        set
        {
            var width = value is > 0 ? (double)value.Value : 0;
            if (SetProperty(ref _width, width)) _changed();
        }
    }

    /// <summary>表头留空时沿用原来的表头——表格里不能出现一列没有名字的列。</summary>
    public FormColumn ToColumn()
    {
        var header = _header.Trim();
        return Column with
        {
            Header = header.Length == 0 ? Column.Header : header,
            Width = _width > 0 ? _width : Column.Width,
        };
    }
}
