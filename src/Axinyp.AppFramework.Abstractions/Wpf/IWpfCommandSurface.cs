using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Axinyp.AppFramework.Abstractions.Collaboration;

namespace Axinyp.AppFramework.Abstractions.Wpf;

/// <summary>把按键和 XAML 命令桥接到按标识路由的贡献目录，无需持有插件类型。</summary>
public interface IWpfCommandSurface
{
    /// <summary>在窗口 UI 线程挂接快捷键，关闭时自动脱离。手动释放也须在 UI 线程。</summary>
    IDisposable Attach(Window window);

    /// <summary>
    /// 把命令目录的单个位置投影到空的 ItemsControl。菜单生成 MenuItem，其余位置生成 Button。
    /// 后台变更调度到 UI 线程。窗口关闭自动撤销；手动释放须在 UI 线程。
    /// </summary>
    IDisposable Bind(Window owner, ItemsControl target, CommandPlacement placement, string? group = null);

    /// <summary>创建可用于菜单、工具栏和页面入口的适配器；每次执行重新按 ID 查询。</summary>
    ICommand CreateCommand(string id);

    /// <summary>从当前插件目录按所有者和资源键读取图标。无资源时返回 null，调用方释放流。</summary>
    Stream? OpenIcon(CommandContribution contribution);
}
