using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using static ZJie.Services.NativeMethods;

namespace ZJie.Services;

public static class ScreenCapture
{
    public static BitmapSource CaptureVirtualScreen(out int left, out int top, out int width, out int height)
    {
        left = GetSystemMetrics(SM_XVIRTUALSCREEN);
        top = GetSystemMetrics(SM_YVIRTUALSCREEN);
        width = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        height = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        if (width <= 0 || height <= 0)
        {
            left = 0;
            top = 0;
            width = Math.Max(1, GetSystemMetrics(SM_CXSCREEN));
            height = Math.Max(1, GetSystemMetrics(SM_CYSCREEN));
        }

        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = IntPtr.Zero;
        IntPtr bitmap = IntPtr.Zero;
        IntPtr oldObject = IntPtr.Zero;
        try
        {
            memDc = CreateCompatibleDC(screenDc);
            bitmap = CreateCompatibleBitmap(screenDc, width, height);
            oldObject = SelectObject(memDc, bitmap);
            if (!BitBlt(memDc, 0, 0, width, height, screenDc, left, top, SRCCOPY))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            var source = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        finally
        {
            if (oldObject != IntPtr.Zero) SelectObject(memDc, oldObject);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }
}
