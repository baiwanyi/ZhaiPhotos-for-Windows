/**
 * 缩略图展示控件（图库条目）。
 * 职责：按加载状态在骨架屏、缩略图、错误占位之间切换。
 * 复用约定：默认模板与视觉状态定义在同目录的 ThumbnailPresenter.xaml，由 App.xaml 合并为全局
 *          隐式样式；状态由 MediaItemViewModel 写入，本控件只读、不自行发起任何加载。
 * 关键约束：
 *   1. 模板中 ImageLayer（Border+ImageBrush）的 Source **不可用 {TemplateBinding}**——它是
 *      一次性求值，模板应用时缩略图尚未到位（Source 为 null），此后 Source 变更不会同步。
 *      缩略图是异步到达的，必须由代码在 Source 变更回调里写入（ApplyImageSource）。
 *   2. 切到图片终值不做任何门闩：State=Loaded 时位图已在服务层 await SetSourceAsync 完成后
 *      才赋值，必然可绘制，直接 GoToState(Loaded) 即可。曾用探针 Image 的 ImageOpened 作门闩，
 *      但虚拟化容器复用时该事件对内存缓存里已解码的同一 BitmapImage 不再触发，门闩永不结算，
 *      表现为二次打开目录全骨架、滚动后重新 realize 才出图。
 *   3. 虚拟化容器回收**不会重新应用模板**：Unloaded 停靠 Inactive，滚回时由 Loaded 事件按
 *      State 恢复终值；容器被复用到别的条目时由 DataContextChanged 清除跃迁记录。
 *   4. 视觉终值一律由状态的 Setters 保证，是唯一权威；重复应用同一状态不会有副作用。
 *   5. 占位层承载「失败」与「缺失」两种语义（后者为文件不存在）：二者共用 Failed 视觉状态，
 *      差异只在文本。FailedTitle / FailedDetail 同样**不可用 {TemplateBinding}**，
 *      理由与第 1 条相同；字号与最大行数按容器短边调整以适配 128 / 256 / 512 三档格子。
 */

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace ZhaiPhotos.Controls;

/// <summary>按加载状态展示骨架屏、缩略图或错误占位的控件。</summary>
public sealed class ThumbnailPresenter : Control
{
    /// <summary>模板中承载缩略图的 Image 名称，须与 ThumbnailPresenter.xaml 中的 x:Name 一致。</summary>
    private const string ImageLayerName = "ImageLayer";

    /// <summary>模板中用于停靠容器回收的视觉状态名，须与 ThumbnailPresenter.xaml 中的 x:Name 一致。</summary>
    private const string InactiveStateName = "Inactive";

    /// <summary>模板中骨架层的元素名，须与 ThumbnailPresenter.xaml 中的 x:Name 一致。</summary>
    private const string SkeletonLayerName = "SkeletonLayer";

    /// <summary>模板中占位层图标、标题与详情的元素名，须与 ThumbnailPresenter.xaml 中的 x:Name 一致。</summary>
    private const string FailedIconName = "FailedIcon";
    private const string FailedTitleTextName = "FailedTitleText";
    private const string FailedDetailTextName = "FailedDetailText";

    /// <summary>宽高比的合法区间，与 MediaItemViewModel.FromDimensions 的钳制范围保持一致。</summary>
    private const double MinAspectRatio = 0.25;

    private const double MaxAspectRatio = 4.0;

    /// <summary>标识 Source 依赖属性：已加载的缩略图。</summary>
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source),
        typeof(ImageSource),
        typeof(ThumbnailPresenter),
        new PropertyMetadata(null, OnSourceChanged));

    /// <summary>标识 State 依赖属性：当前加载状态，驱动视觉状态切换。</summary>
    public static readonly DependencyProperty StateProperty = DependencyProperty.Register(
        nameof(State),
        typeof(ThumbnailLoadState),
        typeof(ThumbnailPresenter),
        new PropertyMetadata(ThumbnailLoadState.Loading, OnStateChanged));

    /// <summary>标识 FailedGlyph 依赖属性：加载失败时显示的字形。</summary>
    public static readonly DependencyProperty FailedGlyphProperty = DependencyProperty.Register(
        nameof(FailedGlyph),
        typeof(string),
        typeof(ThumbnailPresenter),
        new PropertyMetadata("\uE91B"));

    /// <summary>标识 AspectRatio 依赖属性：图片宽高比，决定骨架层的形状。</summary>
    public static readonly DependencyProperty AspectRatioProperty = DependencyProperty.Register(
        nameof(AspectRatio),
        typeof(double),
        typeof(ThumbnailPresenter),
        new PropertyMetadata(1.0, OnSkeletonBoundsPropertyChanged));

    /// <summary>标识 Stretch 依赖属性：图片在容器内的缩放方式。</summary>
    public static readonly DependencyProperty StretchProperty = DependencyProperty.Register(
        nameof(Stretch),
        typeof(Stretch),
        typeof(ThumbnailPresenter),
        new PropertyMetadata(Stretch.Uniform, OnStretchChanged));

    /// <summary>标识 SkeletonFillsContainer 依赖属性：骨架层是否填满容器。</summary>
    public static readonly DependencyProperty SkeletonFillsContainerProperty = DependencyProperty.Register(
        nameof(SkeletonFillsContainer),
        typeof(bool),
        typeof(ThumbnailPresenter),
        new PropertyMetadata(false, OnSkeletonBoundsPropertyChanged));

    /// <summary>标识 FailedTitle 依赖属性：占位层标题（缺失态即文件名）。</summary>
    public static readonly DependencyProperty FailedTitleProperty = DependencyProperty.Register(
        nameof(FailedTitle),
        typeof(string),
        typeof(ThumbnailPresenter),
        new PropertyMetadata(string.Empty, OnFailedTextChanged));

    /// <summary>标识 FailedDetail 依赖属性：占位层详情（缺失态即完整路径）。</summary>
    public static readonly DependencyProperty FailedDetailProperty = DependencyProperty.Register(
        nameof(FailedDetail),
        typeof(string),
        typeof(ThumbnailPresenter),
        new PropertyMetadata(string.Empty, OnFailedTextChanged));

    private Border? _imageLayer;
    private Border? _skeletonLayer;
    private FontIcon? _failedIcon;
    private TextBlock? _failedTitleText;
    private TextBlock? _failedDetailText;

    /// <summary>上次已应用的状态，用于区分「状态跃迁」与「状态未变的重复应用」。</summary>
    private ThumbnailLoadState? _appliedState;



    /// <summary>初始化缩略图展示控件。</summary>
    public ThumbnailPresenter()
    {
        DefaultStyleKey = typeof(ThumbnailPresenter);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSizeChanged;
        DataContextChanged += OnDataContextChanged;
    }

    /// <summary>已加载的缩略图；为空时按 <see cref="State"/> 显示骨架屏或错误占位。</summary>
    public ImageSource? Source
    {
        get => (ImageSource?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    /// <summary>当前加载状态。</summary>
    public ThumbnailLoadState State
    {
        get => (ThumbnailLoadState)GetValue(StateProperty);
        set => SetValue(StateProperty, value);
    }

    /// <summary>加载失败时显示的字形；默认与图库空态一致的图片图标。</summary>
    public string FailedGlyph
    {
        get => (string)GetValue(FailedGlyphProperty);
        set => SetValue(FailedGlyphProperty, value);
    }

    /// <summary>图片宽高比（宽 / 高）；用于把骨架层裁成与图片相同的形状。</summary>
    public double AspectRatio
    {
        get => (double)GetValue(AspectRatioProperty);
        set => SetValue(AspectRatioProperty, value);
    }

    /// <summary>图片在容器内的缩放方式；默认 Uniform（等比缩放适配容器），
    /// 方形网格模式传 None——按图片当前尺寸原样显示、宽高双向居中，超出格子部分被裁剪。</summary>
    public Stretch Stretch
    {
        get => (Stretch)GetValue(StretchProperty);
        set => SetValue(StretchProperty, value);
    }

    /// <summary>骨架层是否填满容器；默认 false（按 AspectRatio 等比贴合）。
    /// 方形网格模式传 true——格子本身就是 1:1 布局单元，骨架应与格子同形，
    /// 若仍按图片宽高比裁剪，非正方形图片的骨架会缩成一条，与方形网格观感不符。</summary>
    public bool SkeletonFillsContainer
    {
        get => (bool)GetValue(SkeletonFillsContainerProperty);
        set => SetValue(SkeletonFillsContainerProperty, value);
    }

    /// <summary>占位层标题；缺失态传文件名，失败态可传提示语。</summary>
    public string FailedTitle
    {
        get => (string)GetValue(FailedTitleProperty);
        set => SetValue(FailedTitleProperty, value);
    }

    /// <summary>占位层详情；缺失态传完整路径。</summary>
    public string FailedDetail
    {
        get => (string)GetValue(FailedDetailProperty);
        set => SetValue(FailedDetailProperty, value);
    }

    /// <inheritdoc />
    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();

        // 绑定在模板应用前就已写入 State 与 Source，此处补一次同步，否则首帧会停在 Loading 且不显示图片。
        _imageLayer = GetTemplateChild(ImageLayerName) as Border;
        _skeletonLayer = GetTemplateChild(SkeletonLayerName) as Border;
        _failedIcon = GetTemplateChild(FailedIconName) as FontIcon;
        _failedTitleText = GetTemplateChild(FailedTitleTextName) as TextBlock;
        _failedDetailText = GetTemplateChild(FailedDetailTextName) as TextBlock;

        ApplyStretch();
        ApplyImageSource();
        UpdateSkeletonBounds();
        ApplyFailedText();
        ApplyVisualState();
    }

    private static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ThumbnailPresenter presenter)
        {
            presenter.ApplyImageSource();
        }
    }

    /// <summary>把缩略图写入显示层的 ImageBrush。</summary>
    /// <remarks>
    /// 模板不能用 TemplateBinding 绑定该属性，原因见文件头。State=Loaded 时位图已在服务层
    /// await SetSourceAsync 完成后才赋值，必然可绘制，无需再以探针 ImageOpened 作门闩。
    /// </remarks>
    private void ApplyImageSource()
    {
        if (_imageLayer?.Background is ImageBrush brush)
        {
            brush.ImageSource = Source;
        }
    }

    private static void OnSkeletonBoundsPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ThumbnailPresenter presenter)
        {
            presenter.UpdateSkeletonBounds();
        }
    }

    private static void OnStretchChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ThumbnailPresenter presenter)
        {
            presenter.ApplyStretch();
        }
    }

    private static void OnFailedTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ThumbnailPresenter presenter)
        {
            presenter.ApplyFailedText();
        }
    }

    /// <summary>把标题与详情写入模板元素，并按新内容重算字号与行数。</summary>
    /// <remarks>
    /// 不能用 {TemplateBinding}：模板应用与条目绑定求值的先后不确定，早于绑定求值时会停在空串，
    /// 此后文本变化也不会同步（Source 有同样的约束，故同样走代码写入）。
    /// </remarks>
    private void ApplyFailedText()
    {
        if (_failedTitleText is not null)
        {
            _failedTitleText.Text = FailedTitle;
        }

        if (_failedDetailText is not null)
        {
            _failedDetailText.Text = FailedDetail;
        }

        UpdateFailedDetailLayout();
    }

    /// <summary>按容器短边调整占位层的字号与文本行数：格子越小越紧凑。</summary>
    /// <remarks>
    /// 三档与缩略图档位（128 / 256 / 512）对齐：128 档方形格子的高度只够一行文本，
    /// 512 档等高行则能完整显示多行路径。MaxLines 配合 TextTrimming 让溢出以省略号收尾。
    /// </remarks>
    private void UpdateFailedDetailLayout()
    {
        if (_failedIcon is null || _failedTitleText is null || _failedDetailText is null)
        {
            return;
        }

        var shortest = Math.Min(ActualWidth, ActualHeight);

        var (iconSize, titleSize, detailSize, maxLines) = shortest switch
        {
            < 160 => (20.0, 11.0, 10.0, 1),
            < 300 => (28.0, 12.0, 11.0, 2),
            _ => (40.0, 13.0, 12.0, 4)
        };

        _failedIcon.FontSize = iconSize;
        _failedTitleText.FontSize = titleSize;
        _failedDetailText.FontSize = detailSize;
        _failedTitleText.MaxLines = maxLines;
        _failedDetailText.MaxLines = maxLines;
    }

    /// <summary>把缩放方式同步到图片层画刷。</summary>
    /// <remarks>
    /// 对齐方式必须显式设为双向居中：TileBrush 的 AlignmentX/AlignmentY 默认是 Left/Top，
    /// Stretch=None 时若不覆盖，图片会贴在格子左上角而非居中。
    /// Stretch=Uniform 时对齐属性本就不生效，同值设置无副作用。
    /// </remarks>
    private void ApplyStretch()
    {
        if (_imageLayer?.Background is ImageBrush brush)
        {
            brush.Stretch = Stretch;
            brush.AlignmentX = AlignmentX.Center;
            brush.AlignmentY = AlignmentY.Center;
        }
    }

    private static void OnStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ThumbnailPresenter presenter)
        {
            presenter.ApplyVisualState();
        }
    }

    /// <summary>计算骨架层尺寸：默认按图片渲染区域贴合，SkeletonFillsContainer 时交给容器驱动。</summary>
    /// <remarks>
    /// 默认算法与 <c>Image</c> 的 <c>Stretch="Uniform"</c> 一致：取容器内接的最大等比矩形并居中。
    /// 形状一旦不一致，正方形格子里的 3:2 图片旁会露出骨架灰边，观感即为抖动。
    /// <para>
    /// SkeletonFillsContainer 时清除 Width / Height（置 NaN），恢复模板的 Stretch / Stretch，
    /// 让骨架尺寸直接跟随容器。等高视图中容器由布局按宽高比分配，骨架比例因此与容器、图片
    /// 渲染区严格同源；写死像素会依赖 SizeChanged 回调时机，且容器复用时可能残留旧尺寸。
    /// </para>
    /// </remarks>
    private void UpdateSkeletonBounds()
    {
        if (_skeletonLayer is null)
        {
            return;
        }

        var availableWidth = ActualWidth;
        var availableHeight = ActualHeight;

        // 布局尚未测量时保持 Fill（拉伸填满），待 SizeChanged 到达后再修正。
        if (availableWidth <= 0 || availableHeight <= 0)
        {
            return;
        }

        if (SkeletonFillsContainer)
        {
            // 清除本地尺寸让模板的 Stretch / Stretch 生效：骨架跟随容器，比例与布局分配同源。
            // 不写死像素——否则宽高比异步变化后需等 SizeChanged 再校正一次，容器复用时还会残留旧尺寸。
            _skeletonLayer.Width = double.NaN;
            _skeletonLayer.Height = double.NaN;
            return;
        }

        var ratio = Math.Clamp(AspectRatio, MinAspectRatio, MaxAspectRatio);

        // 容器相对更宽时高度撑满，反之宽度撑满——此即 Uniform 的取值规则。
        var width = availableWidth / availableHeight > ratio
            ? availableHeight * ratio
            : availableWidth;

        _skeletonLayer.Width = width;
        _skeletonLayer.Height = width / ratio;
    }

    private void ApplyVisualState()
    {
        var name = State switch
        {
            ThumbnailLoadState.Loaded => nameof(ThumbnailLoadState.Loaded),

            // 文件不存在（Missing）与解码失败（Failed）共用 Failed 占位层，差异只在文本；
            // 落入默认分支会让失效文件永久停在 Loading 骨架屏，连路径提示都不显示。
            ThumbnailLoadState.Failed or ThumbnailLoadState.Missing => nameof(ThumbnailLoadState.Failed),
            _ => nameof(ThumbnailLoadState.Loading)
        };

        // 终值一律由状态自身的 Setters 应用，且无条件 GoToState——不依赖任何「跃迁历史」或
        // ImageOpened 门闩。State=Loaded 时位图已在 ThumbnailService 中 await SetSourceAsync
        // 完成后才赋值（见 MediaItemViewModel.OnThumbnailChanged），必然可绘制。
        //
        // 旧实现以「上一次是 Loading 且 ImageOpened 未触发」为由挂起切换，等 ImageOpened 补齐；
        // 但虚拟化容器复用时 DataContextChanged 会把 _imageOpened 清为 false，而探针 Image 指向
        // 的是内存缓存里已解码过的同一 BitmapImage 实例——WinUI 对已解码的同一实例不再触发
        // ImageOpened，门闩永不结算，图片层永远停在 Loading 骨架。表现即「首次打开正常、
        // 二次打开（缓存命中）全骨架、滚动后容器重新 realize 才出图」。
        _ = VisualStateManager.GoToState(this, name, false);
        _appliedState = State;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 虚拟化容器回收复用时不会重新应用模板，必须在此恢复终值，
        // 否则条目会停留在 Unloaded 时停靠的 Inactive 状态。
        // State 通常未变，ApplyVisualState 只会重设终值，可直接调用。
        ApplyVisualState();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 容器尺寸变化后须重算，否则骨架仍保持上一布局的形状。
        UpdateSkeletonBounds();
    }

    private void OnDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        // 虚拟化容器被回收复用到另一个条目：_appliedState 记录的是**上一个**条目的状态，
        // 若不清除，当上一个条目处于 Loading、新条目已 Loaded 时，会被误判为
        // 「骨架 → 图片」而重切终值，滚动时每张图都闪一次。
        // 置空表示「跃迁历史未知」，此后 State 的首次变化只设终值。
        _appliedState = null;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        // 停靠到静态的 Inactive 状态：容器已滚出视口，滚回时由 OnLoaded 按 State 恢复终值。
        // 不可停靠到 Loaded：那会让「已加载」与「已回收」两种语义混淆，滚回时无法恢复骨架屏。
        _ = VisualStateManager.GoToState(this, InactiveStateName, false);

        // 刻意不重置 _appliedState：滚回同一条目时 State 未变，不应重切终值，
        // 否则每次滚回都再切一次，表现为滚动时图片反复闪烁。
        // 容器被复用到**别的**条目时，由 DataContextChanged 负责清除。
    }
}
