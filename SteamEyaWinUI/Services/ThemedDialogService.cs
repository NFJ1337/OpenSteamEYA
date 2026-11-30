using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SteamEyaWinUI.Services;

/// <summary>
/// 将 ContentDialog 放主窗口的透明宿主中以内联方式显示，
/// 避免 PopupRoot 自带的灰色轻触关闭覆盖层，同时保留主页面。
/// </summary>
internal static class ThemedDialogService
{
    public static async Task<ContentDialogResult> ShowAsync(ContentDialog dialog)
    {
        var host = MainWindow.Instance?.ThemedDialogHost;
        if (host is null)
        {
            return await dialog.ShowAsync();
        }

        if (dialog.Parent is Panel oldParent)
        {
            oldParent.Children.Remove(dialog);
        }

        host.Children.Add(dialog);
        host.Visibility = Visibility.Visible;
        try
        {
            // 等内联宿主完成一次布局，再让 ContentDialog 选择 InPlace 呈现路径。
            await Task.Yield();
            return await dialog.ShowAsync(ContentDialogPlacement.InPlace);
        }
        finally
        {
            host.Children.Remove(dialog);
            if (host.Children.Count == 0)
            {
                host.Visibility = Visibility.Collapsed;
            }
        }
    }
}
