using System.Windows.Media;
using WhiteBoard.Client.Application.Input;

namespace WhiteBoard.Client.ViewModels;

/// <summary>笔型下拉项。</summary>
public sealed record PenKindOption(ProductPenKind Kind, string DisplayName);

/// <summary>色板项；<see cref="Swatch"/> 为已冻结的画刷，供界面直接绑定。</summary>
public sealed record PenColorOption(string Name, Color Color)
{
    /// <summary>该颜色对应的冻结画刷。</summary>
    public SolidColorBrush Swatch { get; } = CreateFrozenBrush(Color);

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
