/**
 * 图片查看器代码后置——光标状态（partial）。
 * 职责：按缩放与拖拽状态切换图像区域指针：放大后显示张开手掌，按住拖拽时显示抓取手型，
 *      未放大或离开图像区域恢复系统默认；工具栏等非图像区域不受影响。
 * 复用约定：两张手型均来自 Assets 中的 .cur，经 Windows App SDK 官方 interop 转成 InputCursor，
 *          再通过图像宿主元素暴露的 ProtectedCursor 入口应用，避免窗口消息只作用于非客户区。
 * 关键约束：InputCursor 进程级缓存，LoadCursorFromFile 返回共享 HCURSOR 不销毁；
 *          元素级光标必须挂在图像宿主上，直接给页面设置会连带覆盖工具栏按钮的光标。
 */

using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace ZhaiPhotos.Views;

/// <summary>图片查看器的光标状态机。</summary>
public sealed partial class ImageViewerPage
{
    /// <summary>判断图像是否已放大的阈值，与主文件的拖动判定保持一致。</summary>
    private const double ZoomedThreshold = 1.001;

    private static InputCursor? _openCursor;
    private static InputCursor? _grabCursor;

    /// <summary>指针是否位于图像交互区内；离开且未拖拽时恢复系统默认光标。</summary>
    private bool _isPointerOverImage;

    /// <summary>指针进入图像区：记录状态并刷新光标。</summary>
    private void OnImageHostPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isPointerOverImage = true;
        UpdateCursor();
    }

    /// <summary>指针离开图像区：未拖拽时恢复系统默认光标。</summary>
    private void OnImageHostPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isPointerOverImage = false;
        UpdateCursor();
    }

    /// <summary>按当前缩放/拖拽状态刷新图像宿主的光标。</summary>
    private void UpdateCursor()
    {
        if (_isDragging)
        {
            ImageHost.PointerCursor = GetGrabCursor();
            return;
        }

        ImageHost.PointerCursor = _isPointerOverImage && ViewModel.Zoom > ZoomedThreshold
            ? GetOpenCursor()
            : null;
    }

    /// <summary>按需加载张开手掌光标；首次进入放大态时创建 InputCursor。</summary>
    private static InputCursor? GetOpenCursor() => _openCursor ??= LoadInputCursor("hand_open.cur");

    /// <summary>按需加载抓取光标；首次进入拖拽态时创建 InputCursor。</summary>
    private static InputCursor? GetGrabCursor() => _grabCursor ??= LoadInputCursor("hand_grab.cur");

    /// <summary>从输出目录读取 .cur，并转换为 WinUI 可用的 InputCursor。</summary>
    private static InputCursor? LoadInputCursor(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", fileName);
        return CreateInputCursor(LoadCursorFromFile(path));
    }

    /// <summary>通过 Windows App SDK 官方 interop 将 HCURSOR 包装为 InputCursor。</summary>
    private static InputCursor? CreateInputCursor(IntPtr cursor)
    {
        if (cursor == IntPtr.Zero)
        {
            return null;
        }

        const string classId = "Microsoft.UI.Input.InputCursor";
        Marshal.ThrowExceptionForHR(WindowsCreateString(classId, classId.Length, out var stringHandle));
        try
        {
            var iid = typeof(IActivationFactory).GUID;
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(stringHandle, iid, out var factory));
            if (factory is not IInputCursorStaticsInterop interop)
            {
                return null;
            }

            Marshal.ThrowExceptionForHR(interop.CreateFromHCursor(cursor, out var inputCursor));
            return inputCursor == IntPtr.Zero
                ? null
                : WinRT.MarshalInterface<InputCursor>.FromAbi(inputCursor);
        }
        finally
        {
            _ = WindowsDeleteString(stringHandle);
        }
    }

    [ComImport]
    [Guid("ac6f5065-90c4-46ce-beb7-05e138e54117")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IInputCursorStaticsInterop
    {
        void GetIids();
        void GetRuntimeClassName();
        void GetTrustLevel();

        [PreserveSig]
        int CreateFromHCursor(IntPtr cursor, out IntPtr inputCursor);
    }

    [ComImport]
    [Guid("00000035-0000-0000-c000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivationFactory
    {
        void GetIids();
        void GetRuntimeClassName();
        void GetTrustLevel();

        [PreserveSig]
        int ActivateInstance(out IntPtr instance);
    }

    [DllImport("api-ms-win-core-winrt-l1-1-0.dll")]
    private static extern int RoGetActivationFactory(
        IntPtr activatableClassId, [MarshalAs(UnmanagedType.LPStruct)] Guid iid, out IActivationFactory factory);

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(
        [MarshalAs(UnmanagedType.LPWStr)] string sourceString, int length, out IntPtr stringHandle);

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll")]
    private static extern int WindowsDeleteString(IntPtr stringHandle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadCursorFromFile(string fileName);
}

/// <summary>图像宿主：暴露 ProtectedCursor 入口，使光标只作用于图像交互区。</summary>
public sealed class CursorHostGrid : Grid
{
    /// <summary>当前元素光标；null 表示恢复系统默认。</summary>
    public InputCursor? PointerCursor
    {
        get => ProtectedCursor;
        set => ProtectedCursor = value;
    }
}
