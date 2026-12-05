namespace WhiteBoard.Client.Application.Input;

/// <summary>画布指针输入采样点；坐标是文档坐标，压感已归一化到 0..1。</summary>
public readonly record struct ProductInkPoint(float X, float Y, float Pressure);
