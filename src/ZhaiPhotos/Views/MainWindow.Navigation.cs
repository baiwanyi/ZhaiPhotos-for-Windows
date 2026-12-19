/**
 * 主窗口代码后置——导航（partial）。
 * 职责：NavigationView 分组展开交互（点行只导航、点箭头才折叠）、导航项选中分派
 *      （根目标 / 媒体文件夹 / 子目录 / 分类 / 收藏分组）、页面装载、搜索输入下发、
 *      设置页跳转，以及扫描源目录失效时的导航守卫与回落；片段沉浸态由本文件统一切换：
 *      内容区上移覆盖标题栏行，隐藏搜索与设置，品牌区与左栏保留；左栏折叠由工具条按钮
 *      切换 IsPaneOpen，品牌层宽度随折叠状态联动。
 * 复用约定：页面实例与视图模型均由依赖注入提供；过滤条件一律委托 GalleryViewModel 的
 *          Apply* 方法，本文件不写查询；扫描源与子目录共用 ShowMediaFolderAsync 一条装载链路，
 *          目录存在性判定与左栏子项灰显共用同一口径。
 * 关键约束：回调内同步改 NavigationViewItem.IsExpanded 会重入控件展开逻辑并使进程
 *          fail-fast——改写一律经 TryEnqueue 延后一拍；ItemInvoked 无法区分点行与点箭头，
 *          只能按 PointerPressed 落点判定（箭头在行右端约 44px 内）；
 *          目录失效回落只在「正在浏览该目录」时触发，且必须经 SelectedItem 走正常导航路径，
 *          否则左栏高亮会与实际视图不一致；子目录过滤同样含其全部下级目录。
 */

using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using ZhaiPhotos.Core.Models;
using ZhaiPhotos.ViewModels;

namespace ZhaiPhotos.Views;

/// <summary>主窗口的导航交互与跳转。</summary>
public sealed partial class MainWindow
{
    /// <summary>图库行右侧展开箭头的可点宽度：箭头位于行右端，此为自右边缘起算的命中范围。</summary>
    private const double GalleryChevronHitWidth = 44;

    private NavigationTarget _currentTarget = NavigationTarget.AllPhotos;

    /// <summary>左栏展开状态：工具条折叠按钮改写 NavigationView.IsPaneOpen 后由此同步品牌层布局。</summary>
    private bool _isPaneOpen = true;

    /// <summary>片段沉浸态：内容区上移覆盖标题栏行，隐藏搜索与设置，品牌区与左栏保留。</summary>
    private bool _isShortClipImmersive;

    /// <summary>导航事件是否已可处理：首屏统一加载开始前为 false，避免构造期选中项触发重复加载。</summary>
    private bool _isNavigationReady;

    /// <summary>准备启动默认的收藏夹目标状态；页面装载、左栏选中与展开留到窗口首帧后再执行。</summary>
    /// <remarks>选中与展开 NavigationViewItem、装载图库页都会触发模板与页面首次布局；
    ///          放进构造期会把窗口首帧拖后成黑屏，故统一由 <see cref="LoadInitialGalleryAsync"/> 在首帧后执行。</remarks>
    private void PrepareInitialFavoritesNavigation()
    {
        _isNavigationReady = false;
        _currentTarget = NavigationTarget.Favorites;
        NotifyTargetChanged();
        OnPropertyChanged(nameof(SearchPlaceholder));
    }

    /// <summary>启动首屏统一入口：确定收藏夹筛选并等待首屏第一页加载完成。</summary>
    /// <remarks>与 <see cref="PrepareInitialFavoritesNavigation"/> 分离：带文件激活时本方法延后到媒体打开完毕再执行，
    ///          期间导航事件保持忽略，避免后台首屏加载与媒体打开抢线程。</remarks>
    private async Task LoadInitialGalleryAsync()
    {
        try
        {
            // 首帧呈现后才装载图库页与左栏选中/展开态：这些都会触发页面与导航模板的首次布局，
            // 推迟到遮罩已显示的 200ms 之后，避免窗口出现时先黑屏等首帧。
            // 按 Tag 定位，避免依赖菜单项排列顺序；初始化就绪前选中事件一律忽略。
            NavigationViewControl.SelectedItem =
                FindNavItem(NavigationViewControl.MenuItems, "Favorites") ?? NavigationViewControl.MenuItems[0];
            ExpandFavoriteGroups();

            _isNavigationReady = true;
            _currentTarget = NavigationTarget.Favorites;
            NotifyTargetChanged();
            ApplyCurrentPage(NavigationTarget.Favorites);

            // 旧收藏迁移在后台执行：收藏首屏查询前等待完成，避免读到迁移前的空收藏。
            await App.LegacyFavoritesMigrationTask;
            await _gallery.ApplyNavigationFilterAsync(null, onlyFavorites: true);
        }
        finally
        {
            _isInitialGallerySettled = true;
            TryStartPostStartupMaintenance();
        }
    }

    /// <summary>当前按分类过滤的主键；刷新分类完成后据此重放过滤，非分类过滤上下文为 null。</summary>
    private long? _activeCategoryFilter;

    /// <summary>当前按目录过滤的路径（扫描源或其子目录）；目录失效时据此回落到图库根，非文件夹上下文为 null。</summary>
    private string? _activeMediaFolderPath;

    /// <summary>图库分组的展开状态：只由右侧展开箭头改变，点行本身导航时不改。</summary>
    private bool _isGalleryExpanded = true;

    /// <summary>图库分组最近一次展开/折叠之前的状态：点行触发的切换要按它还原。</summary>
    private bool _isGalleryExpandedBeforeToggle = true;

    /// <summary>程序自行改写图库展开状态期间为 true：区别于用户点箭头，不记入 _isGalleryExpanded。</summary>
    private bool _isSyncingGalleryExpansion;

    /// <summary>本次点击落在图库行本身而非右侧箭头上：其引发的展开/折叠需要撤销。</summary>
    private bool _isGalleryContentClick;

    /// <summary>本次按下落在图库行右侧的展开箭头区：允许切换展开，且不算「点行」。</summary>
    private bool _isGalleryChevronClick;

    /// <summary>有分组被展开：转交判定，仅图库分组且非点行引发时才记为设定状态。</summary>
    private void OnNavigationItemExpanding(
        NavigationView sender,
        NavigationViewItemExpandingEventArgs args) =>
        TrackGalleryExpansion(args.ExpandingItemContainer, true);

    /// <summary>有分组被折叠：转交判定，仅图库分组且非点行引发时才记为设定状态。</summary>
    private void OnNavigationItemCollapsed(
        NavigationView sender,
        NavigationViewItemCollapsedEventArgs args) =>
        TrackGalleryExpansion(args.CollapsedItemContainer, false);

    /// <summary>工具条折叠按钮：点击即同步品牌区文字与宽度，与左栏标题同步隐藏，不等折叠动画结束。</summary>
    private void OnPaneToggleClick(object sender, RoutedEventArgs e)
    {
        _isPaneOpen = !_isPaneOpen;
        NotifyPaneLayoutChanged();
        NavigationViewControl.IsPaneOpen = _isPaneOpen;
    }

    /// <summary>左栏展开完成：同步非按钮触发的展开状态并重注册标题栏 Passthrough。</summary>
    private void OnPaneOpened(NavigationView sender, object args)
    {
        _isPaneOpen = true;
        NotifyPaneLayoutChanged();
    }

    /// <summary>左栏折叠完成：同步非按钮触发的折叠状态并重注册标题栏 Passthrough。</summary>
    private void OnPaneClosed(NavigationView sender, object args)
    {
        _isPaneOpen = false;
        NotifyPaneLayoutChanged();
    }

    /// <summary>左栏折叠态变化时统一刷新品牌绑定属性与标题栏命中区域。</summary>
    private void NotifyPaneLayoutChanged()
    {
        OnPropertyChanged(nameof(IsNavigationCollapsed));
        OnPropertyChanged(nameof(BrandTextVisibility));
        OnPropertyChanged(nameof(BrandLayerWidth));
        OnPropertyChanged(nameof(PaneTopSpacing));
        OnPropertyChanged(nameof(PaneToggleMargin));
        OnPropertyChanged(nameof(PaneToggleText));

        DispatcherQueue.TryEnqueue(() => UpdateTitleBarPassthrough());
    }

    /// <summary>
    /// 图库子项列表空白处的右键：弹出图库行的「添加文件夹」菜单。
    /// 命中具体导航项时不接管——图库行自身有 ContextFlyout，扫描源 / 子目录项有各自的右键菜单。
    /// </summary>
    private void OnNavigationRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        var point = e.GetPosition(NavigationViewControl);

        // 只处理图库行以下的空白：其上方是其它分组，不应弹出添加文件夹。
        var galleryTop = GalleryNavItem
            .TransformToVisual(NavigationViewControl)
            .TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
        var galleryBottom = galleryTop + GalleryNavItem.ActualHeight;

        if (point.Y < galleryBottom || point.X > GalleryNavItem.ActualWidth)
        {
            return;
        }

        // 命中任意导航项时交给该项自己的菜单处理。
        var elements = VisualTreeHelper.FindElementsInHostCoordinates(point, NavigationViewControl);

        foreach (var element in elements)
        {
            if (element is NavigationViewItem)
            {
                return;
            }
        }

        if (GalleryNavItem.ContextFlyout is MenuFlyout menu)
        {
            menu.ShowAt(NavigationViewControl, point);
        }
    }

    /// <summary>记录本次按下是否落在图库行右侧的展开箭头区，供展开切换判定来源。</summary>
    /// <param name="sender">事件源。</param>
    /// <param name="e">指针事件参数。</param>
    private void OnGalleryPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var position = e.GetCurrentPoint(GalleryNavItem).Position;
        _isGalleryChevronClick = GalleryNavItem.ActualWidth - position.X <= GalleryChevronHitWidth;
    }

    /// <summary>记录图库分组的展开/折叠；点行本身引发的切换当场撤销，只保留箭头设定的状态。</summary>
    /// <param name="container">发生展开/折叠的项容器。</param>
    /// <param name="expanded">true 为展开，false 为折叠。</param>
    private void TrackGalleryExpansion(object? container, bool expanded)
    {
        if (_isSyncingGalleryExpansion || !ReferenceEquals(container, GalleryNavItem))
        {
            return;
        }

        // 点行引发的切换（标记由 ItemInvoked 置起，切换可能在其前也可能在其后）：
        // 立刻撤销回切换前的状态；点箭头引发的切换走下面的记录分支。
        if (_isGalleryContentClick && !_isGalleryChevronClick)
        {
            _isGalleryContentClick = false;
            RestoreGalleryExpansion(!expanded);
            return;
        }

        _isGalleryExpandedBeforeToggle = _isGalleryExpanded;
        _isGalleryExpanded = expanded;
    }

    /// <summary>
    /// 点击图库行本身只导航到图库：控件默认会把「点内容」也当作展开/折叠切换，
    /// 这里把切换撤销回原状态。
    /// </summary>
    /// <param name="sender">导航控件。</param>
    /// <param name="args">调用参数，含被点击项的容器。</param>
    private void OnNavigationItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        // 从图库页内片段播放点左栏导航：先卸载内嵌播放器，避免 ShortPage 同时挂在两处。
        if (_galleryPage is not null)
        {
            ExitGalleryShortClip();
        }

        if (!ReferenceEquals(args.InvokedItemContainer, GalleryNavItem) || _isGalleryChevronClick)
        {
            return;
        }

        // 切换可能已经发生，也可能紧随其后，两条路径都要覆盖：先按当前状态还原一次，
        // 再把标记留到切换回调中消费；标记在下一个消息清除，避免污染后续交互。
        _isGalleryContentClick = true;
        RestoreGalleryExpansion(_isGalleryExpandedBeforeToggle);

        Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().TryEnqueue(
            () => _isGalleryContentClick = false);
    }

    /// <summary>把图库分组的展开状态改回指定值；状态已是该值时不重算子项。</summary>
    /// <param name="expanded">true 为展开，false 为折叠。</param>
    private void RestoreGalleryExpansion(bool expanded)
    {
        if (GalleryNavItem.IsExpanded == expanded)
        {
            return;
        }

        // 关键约束：改写必须延到下一个消息。展开/折叠是控件处理点击时同步推进的，
        // 在回调内改 IsExpanded 会重入其展开逻辑并使进程 fail-fast 退出（无托管异常、无日志）。
        Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().TryEnqueue(() =>
        {
            _isSyncingGalleryExpansion = true;
            _isGalleryExpanded = expanded;
            GalleryNavItem.IsExpanded = expanded;
            _isSyncingGalleryExpansion = false;
        });
    }

    private void OnNavigationSelectionChanged(
        NavigationView sender,
        NavigationViewSelectionChangedEventArgs args)
    {
        if (!_isNavigationReady)
        {
            return;
        }

        if (args.SelectedItem is not NavigationViewItem { Tag: string tag })
        {
            return;
        }

        // 左栏动态子项：按文件夹或分类过滤图库，导航上下文保持图库语义。
        if (tag.StartsWith(MediaFolderTagPrefix, StringComparison.Ordinal))
        {
            if (long.TryParse(tag.AsSpan(MediaFolderTagPrefix.Length), out var folderId))
            {
                _ = SelectMediaFolderAsync(folderId);
            }

            return;
        }

        // 子目录项：Tag 前缀之后即完整路径，直接按该目录过滤，无需再回查扫描源集合。
        if (tag.StartsWith(MediaSubFolderTagPrefix, StringComparison.Ordinal))
        {
            _ = SelectMediaSubFolderAsync(tag[MediaSubFolderTagPrefix.Length..]);
            return;
        }

        if (tag.StartsWith(CategoryTagPrefix, StringComparison.Ordinal))
        {
            if (long.TryParse(tag.AsSpan(CategoryTagPrefix.Length), out var categoryId))
            {
                SelectCategory(categoryId);
            }

            return;
        }

        if (tag.StartsWith(FavoriteGroupTagPrefix, StringComparison.Ordinal))
        {
            SelectFavoriteGroup(tag);
            return;
        }

        if (!Enum.TryParse<NavigationTarget>(tag, out var target))
        {
            return;
        }

        NavigateToTarget(target);
    }

    /// <summary>切换到指定导航目标：关闭查看器、重置分类过滤、装载目标页并触发目标专属初始化。</summary>
    /// <param name="target">目标页面。</param>
    private void NavigateToTarget(NavigationTarget target)
    {
        // 切换导航时必须关闭查看器，否则会停留在查看状态却显示导航页。
        CloseViewerIfVisible();

        _activeCategoryFilter = null;
        _activeMediaFolderPath = null;
        _currentTarget = target;
        NotifyTargetChanged();
        ApplyCurrentPage(target);
        OnPropertyChanged(nameof(SearchPlaceholder));

        // Videos 不在此下发筛选：该目标已由 ShortPage 承载，向图库视图模型下发
        // “仅视频”只会让结果落在当前不可见的页面上，且回到图库时还要再重置一次。
        switch (target)
        {
            case NavigationTarget.AllPhotos:
                _ = _gallery.ApplyNavigationFilterAsync(null, onlyFavorites: false);
                break;

            case NavigationTarget.Favorites:
                _ = _gallery.ApplyNavigationFilterAsync(null, onlyFavorites: true);
                ExpandFavoriteGroups();
                break;

            case NavigationTarget.Settings:
                _ = GetSettingsPage().InitializeAsync();
                break;
        }
    }

    /// <summary>准备图库页内片段播放：把当前列表的视频注入短片页，返回待挂载的页面。</summary>
    /// <param name="items">当前图库列表中的视频条目。</param>
    internal ShortPage PrepareGalleryShortClip(IReadOnlyList<MediaItem> items)
    {
        ExitGalleryShortClip();

        var shortPage = GetShortPage();
        shortPage.ViewModel.ApplySettings(_shell.Settings);
        shortPage.ViewModel.SetInjectedPlaylist(items);
        ApplyShortClipImmersive(true);
        return shortPage;
    }

    /// <summary>退出图库页内片段播放：卸载播放器、清除注入候选并恢复常态外壳。</summary>
    internal void ExitGalleryShortClip()
    {
        ApplyShortClipImmersive(false);

        if (_galleryPage is null)
        {
            return;
        }

        _galleryPage.DetachShortClip();

        if (_shortPage is not null)
        {
            _shortPage.ViewModel.ClearInjectedPlaylist();
        }
    }

    /// <summary>
    /// 切换片段沉浸外壳：折叠右栏工具条行并去掉内容卡片圆角与描边，画面顶到窗口上沿。
    /// 左栏品牌区与导航项、系统窗口按钮均不落在内容卡片内，故自然保留可见。
    /// </summary>
    /// <param name="enabled">true 为进入沉浸播放，false 为恢复常态。</param>
    private void ApplyShortClipImmersive(bool enabled)
    {
        if (_isShortClipImmersive == enabled)
        {
            return;
        }

        _isShortClipImmersive = enabled;

        // 工具条与页面内容分居两行：折叠工具条行即可让内容顶到窗口上沿，
        // 卡片的上边距沿用常态的 -1 压住左栏分隔线，不再需要整体上移补偿标题栏。
        ShellToolBarRow.Height = enabled ? new GridLength(0) : new GridLength(48);
        ShellToolBar.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        ContentCard.CornerRadius = enabled ? new CornerRadius(0) : new CornerRadius(18, 0, 0, 18);

        // 舞台为纯黑，系统按钮配色须随之切换；返回按钮落入标题栏行，放行区也要重算。
        UpdateCaptionButtonColors();
        SchedulePassthroughRefresh();
    }

    /// <summary>选中图库文件夹子项：切到图库页并按该文件夹过滤；可选从第一项开始幻灯片放映。</summary>
    private async Task SelectMediaFolderAsync(long folderId, bool startSlideShow = false)
    {
        var folder = _settings.Folders.FirstOrDefault(f => f.Folder.Id == folderId);

        if (folder is null)
        {
            return;
        }

        // 目录已失效时不进入：左栏该项已禁用，此处兜住经右键菜单 / 快捷键等旁路进入的情形。
        if (!Directory.Exists(folder.Path))
        {
            await ShowInfoDialogAsync($"文件夹不存在或不可访问：\n\n{folder.Path}");
            return;
        }

        await ShowMediaFolderAsync(folder.Path, folder.DisplayName, startSlideShow);
    }

    /// <summary>选中扫描源下的子目录项：切到图库页并按该子目录过滤（含其全部下级目录）。</summary>
    /// <param name="path">子目录完整路径，取自导航项 Tag。</param>
    private async Task SelectMediaSubFolderAsync(string path)
    {
        var directory = new DirectoryInfo(path);

        // 目录已失效时不进入：左栏树下次重建会移除该项，此处兜住重建前的残留点击。
        if (!directory.Exists)
        {
            await ShowInfoDialogAsync($"文件夹不存在或不可访问：\n\n{path}");
            return;
        }

        await ShowMediaFolderAsync(path, directory.Name);
    }

    /// <summary>按指定目录过滤图库并装载页面；可选以当前结果从第一项开始幻灯片放映。</summary>
    /// <param name="path">目录完整路径。</param>
    /// <param name="displayName">目录显示名，用于页头标题。</param>
    /// <param name="startSlideShow">是否在过滤完成后直接开始放映。</param>
    private async Task ShowMediaFolderAsync(string path, string displayName, bool startSlideShow = false)
    {
        CloseViewerIfVisible();
        _activeCategoryFilter = null;
        _activeMediaFolderPath = path;
        _currentTarget = NavigationTarget.AllPhotos;
        NotifyTargetChanged();
        ShowPage(GetGalleryPage());
        OnPropertyChanged(nameof(SearchPlaceholder));

        await _gallery.ApplyMediaFolderFilterAsync(path, displayName);

        if (!startSlideShow)
        {
            return;
        }

        // 过滤完成后第一页数据已就绪，直接以图库当前列表为播放列表打开放映窗口。
        var first = _gallery.Items.FirstOrDefault();

        if (first is null)
        {
            await ShowInfoDialogAsync("该文件夹暂无可放映的媒体。");
            return;
        }

        await OpenSlideShowAsync(_gallery.Items, first);
    }

    /// <summary>正在浏览的扫描源已不可用时回落到图库根，避免停留在必然为空的过滤视图上。</summary>
    /// <param name="unavailablePaths">本轮探测判定为不可用的目录集合（大小写不敏感）。</param>
    private void FallbackIfActiveFolderUnavailable(HashSet<string> unavailablePaths)
    {
        if (_activeMediaFolderPath is not { } path || !unavailablePaths.Contains(path))
        {
            return;
        }

        _activeMediaFolderPath = null;

        // 走 SelectedItem 而非直接 NavigateToTarget：左栏高亮与视图状态一并同步。
        // 已停在图库根时赋同值不触发导航事件，此时直接导航。
        if (ReferenceEquals(NavigationViewControl.SelectedItem, GalleryNavItem))
        {
            NavigateToTarget(NavigationTarget.AllPhotos);
        }
        else
        {
            NavigationViewControl.SelectedItem = GalleryNavItem;
        }
    }

    /// <summary>选中分类子项：切到图库页并按该分类过滤。</summary>
    private void SelectCategory(long categoryId)
    {
        var category = _categories.Categories.FirstOrDefault(c => c.Id == categoryId);

        if (category is null)
        {
            return;
        }

        CloseViewerIfVisible();
        _activeCategoryFilter = categoryId;
        _activeMediaFolderPath = null;
        _currentTarget = NavigationTarget.AllPhotos;
        NotifyTargetChanged();
        ShowPage(GetGalleryPage());
        OnPropertyChanged(nameof(SearchPlaceholder));
        _ = _gallery.ApplyCategoryFilterAsync(categoryId, category.Name);
    }

    /// <summary>选中收藏分组子项：切到图库页并按该分组过滤；主键为 0 时取「未分组」的收藏条目。</summary>
    /// <param name="tag">子项标记，形如 favgroup:3。</param>
    private void SelectFavoriteGroup(string tag)
    {
        if (!long.TryParse(tag.AsSpan(FavoriteGroupTagPrefix.Length), out var groupId))
        {
            return;
        }

        var name = groupId == UngroupedGroupId
            ? UngroupedGroupName
            : _favoriteGroups.Groups.FirstOrDefault(g => g.Id == groupId)?.Name;

        // 分组已被删除（子项尚未重建）时回落到收藏夹根视图，避免停在空标题上。
        if (name is null)
        {
            NavigateToTarget(NavigationTarget.Favorites);
            return;
        }

        CloseViewerIfVisible();
        _activeCategoryFilter = null;
        _activeMediaFolderPath = null;
        _currentTarget = NavigationTarget.Favorites;
        NotifyTargetChanged();
        ShowPage(GetGalleryPage());
        OnPropertyChanged(nameof(SearchPlaceholder));

        _ = groupId == UngroupedGroupId
            ? _gallery.ApplyUngroupedFavoritesFilterAsync(name)
            : _gallery.ApplyFavoriteGroupFilterAsync(groupId, name);
    }

    /// <summary>进入收藏内容后展开分组子项。</summary>
    /// <remarks>改写一律延后一拍：展开/折叠由控件在处理点击时同步推进，
    ///          在导航回调内直接改 IsExpanded 会重入其展开逻辑并使进程 fail-fast。</remarks>
    private void ExpandFavoriteGroups() =>
        Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().TryEnqueue(() =>
        {
            if (!FavoritesNavItem.IsExpanded)
            {
                FavoritesNavItem.IsExpanded = true;
            }
        });

    /// <summary>把页面装载到内容宿主；内容已是目标页时跳过，避免重复挂载触发整页重建（切换文件夹卡顿的成因之一）。</summary>
    private void ShowPage(Page page)
    {
        if (!ReferenceEquals(PageHost.Content, page))
        {
            PageHost.Content = page;
        }

        // 片段导航页整幅画面铺满内容区，采用与图库页内播放相同的沉浸外壳。
        // 图库页内播放不经过本方法（短片页挂在 GalleryPage 内部），两条路径互不干扰。
        ApplyShortClipImmersive(page is ShortPage);
    }

    /// <summary>把当前导航目标对应的页面实例装载到内容宿主。</summary>
    private void ApplyCurrentPage(NavigationTarget target)
    {
        switch (target)
        {
            case NavigationTarget.Settings:
                ShowPage(GetSettingsPage());
                break;

            case NavigationTarget.Videos:
                ShowPage(GetShortPage());
                break;

            case NavigationTarget.Favorites:
            case NavigationTarget.AllPhotos:
                ShowPage(GetGalleryPage());
                break;
        }
    }

    /// <summary>标题栏「设置」按钮：跳转设置页。</summary>
    private void OnSettingsClick(object sender, RoutedEventArgs e) => NavigateToSettings();

    /// <summary>跳转设置页：设置页没有左栏导航项，直接切换目标；已在该页时忽略。</summary>
    private void NavigateToSettings()
    {
        if (_currentTarget is NavigationTarget.Settings)
        {
            return;
        }

        // 必须清掉左栏选中态：否则高亮仍停留在上一项，用户再点该项时 SelectedItem 未变化、
        // 不会触发导航，就再也回不到图库。
        NavigationViewControl.SelectedItem = null;
        NavigateToTarget(NavigationTarget.Settings);
    }

    private async void OnSearchTextChanged(
        AutoSuggestBox sender,
        AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput)
        {
            return;
        }

        await _shell.OnSearchTextChangedAsync(sender.Text);
    }

    private async void OnSearchSubmitted(
        AutoSuggestBox sender,
        AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        await _gallery.ApplySearchAsync(sender.Text);
    }
}
