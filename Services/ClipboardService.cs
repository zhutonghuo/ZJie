using System.Runtime.InteropServices;
using System.Windows;

namespace ZJie.Services;

public static class ClipboardService
{
    public static void SetImageWithRetry(System.Windows.Media.Imaging.BitmapSource bitmap)
    {
        Exception? last = null;
        for (int i = 0; i < 16; i++)
        {
            try
            {
                Clipboard.SetImage(bitmap);
                return;
            }
            catch (Exception ex) when (ex is COMException or ExternalException)
            {
                last = ex;
                Thread.Sleep(30);
            }
        }
        throw last ?? new InvalidOperationException("剪贴板正被其他程序占用");
    }

    public static void SetTextWithRetry(string text)
    {
        Exception? last = null;
        for (int i = 0; i < 16; i++)
        {
            try
            {
                Clipboard.SetDataObject(text, true);
                return;
            }
            catch (Exception ex) when (ex is COMException or ExternalException)
            {
                last = ex;
                Thread.Sleep(30);
            }
        }
        throw last ?? new InvalidOperationException("剪贴板正被其他程序占用");
    }
}
