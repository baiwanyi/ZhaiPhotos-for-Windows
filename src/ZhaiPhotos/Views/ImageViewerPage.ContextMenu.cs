/**
 * 图片查看器代码后置——右键菜单（partial）。
 * 职责：图像交互区右键菜单的构建/弹出/事件挂解，以及复制、复制为路径、另存为、
 *      删除、幻灯片放映、打开方式等菜单动作。
 * 复用约定：菜单风格与图库条目右键一致（SymbolIcon + 分隔符 + 红色删除项）；
 *          删除、放映经 ViewModel 事件/命令委托外壳，本页不直接触碰图库索引；
 *          另存为复用 FileSavePicker（非打包友好）与 System.IO.File.Copy 复制原图。
 * 关键约束：MenuFlyout 每次弹出新建实例——共享单例再次 ShowAt 会因旧 XamlRoot 冲突抛
 *          E_INVALIDARG；Closed 里统一解绑 Click 防止重复订阅；右键不触发点击显隐工具栏。
 */

using System;
using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using ZhaiPhotos.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;

namespace ZhaiPhotos.Views;

/// <summary>图片查看器的右键菜单。</summary>
public sealed partial class ImageViewerPage
{
    /// <summary>在图像上右键：弹出上下文菜单（文件即当前条目）。</summary>
    private void OnImageRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (ViewModel.CurrentItem is null)
        {
            return;
        }

        // 每次弹出都构建全新实例：共享单例二次 ShowAt 会因旧 XamlRoot 冲突抛 E_INVALIDARG。
        var flyout = CreateContextMenu(ActualTheme);
        flyout.XamlRoot = XamlRoot;

        BindClick(flyout, "MenuCopy", OnCopyClick);
        BindClick(flyout, "MenuCopyPath", OnCopyPathClick);
        BindClick(flyout, "MenuSaveAs", OnSaveAsClick);
        BindClick(flyout, "MenuDelete", OnDeleteClick);
        BindClick(flyout, "MenuSlideShow", OnSlideShowClick);
        BindClick(flyout, "MenuOpenWith", OnOpenWithClick);

        // 幻灯片放映仅在多条目时有意义；单张时前后都不可切换，禁用该菜单项。
        if (!ViewModel.CanGoNext && !ViewModel.CanGoPrevious
            && flyout.Items.FirstOrDefault(i => i is MenuFlyoutItem { Name: "MenuSlideShow" }) is MenuFlyoutItem slideShow)
        {
            slideShow.IsEnabled = false;
        }

        flyout.Closed += OnContextMenuClosed;
        flyout.ShowAt(ImageHost, e.GetPosition(ImageHost));
        e.Handled = true;
    }

    /// <summary>按名称挂接菜单项 Click。</summary>
    private static void BindClick(MenuFlyout flyout, string name, RoutedEventHandler handler)
    {
        if (flyout.Items.FirstOrDefault(i => i is MenuFlyoutItem { Name: var n } && n == name) is MenuFlyoutItem item)
        {
            item.Click += handler;
        }
    }

    /// <summary>构建查看器右键菜单的全新实例。</summary>
    private static MenuFlyout CreateContextMenu(ElementTheme theme)
    {
        var flyout = new MenuFlyout
        {
            Items =
            {
                new MenuFlyoutItem { Name = "MenuCopy", Text = "复制", Icon = new SymbolIcon(Symbol.Copy) },
                new MenuFlyoutSeparator(),
                new MenuFlyoutItem { Name = "MenuSaveAs", Text = "另存为", Icon = new SymbolIcon(Symbol.Save), KeyboardAcceleratorTextOverride = "Ctrl+S" },
                new MenuFlyoutItem { Name = "MenuOpenWith", Text = "打开方式", Icon = new SymbolIcon(Symbol.OpenLocal) },
                new MenuFlyoutItem { Name = "MenuCopyPath", Text = "复制为路径", Icon = new SymbolIcon(Symbol.Link), KeyboardAcceleratorTextOverride = "Ctrl+Shift+C" },
                new MenuFlyoutSeparator(),
                new MenuFlyoutItem { Name = "MenuSlideShow", Text = "开始幻灯片放映", Icon = new FontIcon { Glyph = "\uE786" }, KeyboardAcceleratorTextOverride = "F5" },
            },
        };

        // 删除项：取主题键的删除色，并覆盖 hover/pressed 视觉状态保持红色。
        var deleteBrush = (SolidColorBrush)((ResourceDictionary)Application.Current.Resources.ThemeDictionaries[
            theme == ElementTheme.Dark ? "Dark" : "Default"])["ZhaiPhotosDeleteForeground"];
        var deleteItem = new MenuFlyoutItem
        {
            Name = "MenuDelete",
            Text = "删除",
            Icon = new SymbolIcon(Symbol.Delete),
            Foreground = deleteBrush,
        };
        deleteItem.Resources["MenuFlyoutItemForegroundPointerOver"] = deleteBrush;
        deleteItem.Resources["MenuFlyoutItemForegroundPressed"] = deleteBrush;
        flyout.Items.Add(deleteItem);

        return flyout;
    }

    /// <summary>菜单关闭时解绑全部 Click，避免下次弹出重复订阅。</summary>
    private void OnContextMenuClosed(object? sender, object e)
    {
        if (sender is not MenuFlyout flyout)
        {
            return;
        }

        flyout.Closed -= OnContextMenuClosed;

        foreach (var child in flyout.Items)
        {
            if (child is not MenuFlyoutItem item)
            {
                continue;
            }

            item.Click -= OnCopyClick;
            item.Click -= OnCopyPathClick;
            item.Click -= OnSaveAsClick;
            item.Click -= OnDeleteClick;
            item.Click -= OnSlideShowClick;
            item.Click -= OnOpenWithClick;
        }
    }

    /// <summary>复制：把当前文件作为 StorageItem 写入剪贴板。</summary>
    private async void OnCopyClick(object sender, RoutedEventArgs e)
    {
        var item = ViewModel.CurrentItem;

        if (item is null)
        {
            return;
        }

        try
        {
            var file = await StorageFile.GetFileFromPathAsync(item.Path);
            var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            package.SetStorageItems(new[] { file });
            Clipboard.SetContent(package);
        }
        catch (Exception ex) when (ex is FileNotFoundException or UnauthorizedAccessException)
        {
            // 文件可能已被外部删除/移动；静默失败会让用户以为复制成功。
            await ShowMenuErrorAsync("复制失败", ex.Message);
        }
    }

    /// <summary>复制为路径：把文件完整路径写入剪贴板文本。</summary>
    private void OnCopyPathClick(object sender, RoutedEventArgs e)
    {
        var path = ViewModel.CurrentItem?.Path;

        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
        package.SetText(path);
        Clipboard.SetContent(package);
    }

    /// <summary>另存为：选择目标路径后复制原图（不改动源文件）。</summary>
    private async void OnSaveAsClick(object sender, RoutedEventArgs e)
    {
        var item = ViewModel.CurrentItem;

        if (item is null || Owner is null)
        {
            return;
        }

        var picker = new FileSavePicker(Owner.AppWindow.Id)
        {
            SuggestedStartLocation = PickerLocationId.PicturesLibrary,
            SuggestedFileName = Path.GetFileNameWithoutExtension(item.FileName),
        };
        var extension = Path.GetExtension(item.FileName);

        if (extension.Length > 0)
        {
            picker.FileTypeChoices.Add(extension.TrimStart('.').ToUpperInvariant(), [extension]);
        }

        var target = await picker.PickSaveFileAsync();

        if (target is null)
        {
            return;
        }

        try
        {
            await Task.Run(() => File.Copy(item.Path, target.Path, overwrite: true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await ShowMenuErrorAsync("另存为失败", ex.Message);
        }
    }

    /// <summary>删除：委托 ViewModel 发事件，由外壳删文件与清索引。</summary>
    private void OnDeleteClick(object sender, RoutedEventArgs e) => ViewModel.RequestDelete();

    /// <summary>开始幻灯片放映：复用查看器移交命令。</summary>
    private void OnSlideShowClick(object sender, RoutedEventArgs e) => ViewModel.HandoffSlideShow();

    /// <summary>打开方式：平台无「打开方式」对话框 API，引导到系统默认应用设置。</summary>
    private async void OnOpenWithClick(object sender, RoutedEventArgs e)
    {
        await Launcher.LaunchUriAsync(new Uri("ms-settings:defaultapps"));
    }

    /// <summary>弹出错误提示对话框。</summary>
    private async Task ShowMenuErrorAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            CloseButtonText = "确定",
            DefaultButton = ContentDialogButton.Close,
            Content = message,
        };

        await DialogService.ShowAsync(dialog);
    }
}
