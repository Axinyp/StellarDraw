namespace WhiteBoard.Client.Application.Input;

/// <summary>界面可选的笔型；渲染语义与画布 DTO 的笔型一致。</summary>
public enum ProductPenKind
{
    /// <summary>普通画笔。</summary>
    Pen,

    /// <summary>荧光笔，显示时半透明。</summary>
    Highlighter,

    /// <summary>马克笔。</summary>
    Marker,
}
