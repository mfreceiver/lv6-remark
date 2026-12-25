using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Lv6.Remark.Presentation.Services;

/// <summary>
/// 读取系统为文件类型注册的原生图标（与资源管理器显示的文件图标同一来源）。
/// 非 Windows 系统、扩展名没有登记图标、图标不是 32 位带 alpha 的位图或读取失败时返回 null，由调用方改用内置的格式徽章。
/// Shell 调用在专用的单线程单元（STA）后台线程上执行，不占界面线程；结果按扩展名与像素尺寸缓存。
/// </summary>
internal static class NativeFileIcons
{
    private const uint FILE_ATTRIBUTE_NORMAL = 0x80;
    private const uint SHGFI_ICON = 0x100;
    private const uint SHGFI_SYSICONINDEX = 0x4000;
    private const uint SHGFI_USEFILEATTRIBUTES = 0x10;
    private const uint SHGFI_LARGEICON = 0x0;
    private const uint SHGFI_SMALLICON = 0x1;
    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;
    private const int SM_CXSMICON = 49;
    private const uint COINIT_APARTMENTTHREADED = 0x2;
    private const uint PM_REMOVE = 0x0001;

    private static readonly Dictionary<(string Extension, int Size), Task<Bitmap?>> Cache = [];

    private static readonly BlockingCollection<Work> Queue = new();

    private static readonly object Gate = new();

    private static Thread? _worker;

    private static int? _unknownIconIndex;

    private sealed record Work(string Path, int Size, TaskCompletionSource<Bitmap?> Completion);

    /// <summary>
    /// 取该文件类型的系统图标（按扩展名与像素尺寸缓存）。
    /// 已缓存时返回已完成的任务；否则先显示内置徽章，任务完成后再换上原生图标。
    /// 系统没有可用的图标时结果为 null。
    /// </summary>
    public static Task<Bitmap?> GetAsync(string path, int pixelSize)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Task.FromResult<Bitmap?>(null);
        }

        var key = (Path.GetExtension(path).ToLowerInvariant(), Math.Clamp(pixelSize, 8, 256));
        lock (Cache)
        {
            if (Cache.TryGetValue(key, out Task<Bitmap?>? cached))
            {
                return cached;
            }
        }

        var completion = new TaskCompletionSource<Bitmap?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (Gate)
        {
            lock (Cache)
            {
                if (Cache.TryGetValue(key, out Task<Bitmap?>? cached))
                {
                    return cached;
                }

                Cache[key] = completion.Task;
            }

            Queue.Add(new Work(path, key.Item2, completion));
            _worker ??= StartWorker();
        }

        return completion.Task;
    }

    private static Thread StartWorker()
    {
        var thread = new Thread(() =>
        {
            // Shell 接口要求线程已初始化 COM。S_OK 与 S_FALSE 都算成功（初始化由本线程完成时才在退出时配对）。
            int init = CoInitializeEx(0, COINIT_APARTMENTTHREADED);
            bool comReady = init >= 0;
            try
            {
                while (true)
                {
                    // 不阻塞枚举：带超时地取任务，间隙里抽空处理 Shell 发到本线程的消息。
                    if (!Queue.TryTake(out Work? work, 25))
                    {
                        if (Queue.IsCompleted)
                            break;

                        PumpMessages();
                        continue;
                    }

                    Bitmap? bitmap = null;
                    if (comReady)
                    {
                        try
                        {
                            bitmap = Render(work.Path, work.Size);
                        }
                        catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException
                            or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception
                            or ExternalException)
                        {
                            bitmap = null;
                        }
                    }

                    work.Completion.SetResult(bitmap);
                    PumpMessages();
                }
            }
            finally
            {
                if (init >= 0)
                {
                    CoUninitialize();
                }
            }
        })
        {
            IsBackground = true,
            Name = "文件类型图标",
        };
        if (OperatingSystem.IsWindows())
        {
            thread.SetApartmentState(ApartmentState.STA);
        }

        thread.Start();
        return thread;
    }

    /// <summary>单线程单元里让 Shell 的消息（例如图标提供程序内部的调用）得到处理。</summary>
    private static void PumpMessages()
    {
        while (PeekMessageW(out MSG message, 0, 0, 0, PM_REMOVE))
        {
            TranslateMessage(ref message);
            DispatchMessageW(ref message);
        }
    }

    /// <summary>
    /// 系统没有为这个扩展名登记图标时只会给出通用的“未知文件”白纸，不如内置徽章清楚，返回 null。
    /// </summary>
    private static bool HasRegisteredIcon(string path)
    {
        _unknownIconIndex ??= IconIndex(Path.Combine(Path.GetTempPath(), "icon-probe.lv6noicon"));
        return _unknownIconIndex is { } unknown && IconIndex(path) != unknown;
    }

    private static int IconIndex(string path)
    {
        var info = new SHFILEINFOW();
        nuint result = SHGetFileInfoW(path, FILE_ATTRIBUTE_NORMAL, ref info, (uint)Marshal.SizeOf<SHFILEINFOW>(),
            SHGFI_SYSICONINDEX | SHGFI_USEFILEATTRIBUTES);
        return result == 0 ? -1 : info.iIcon;
    }

    private static Bitmap? Render(string path, int size)
    {
        if (!HasRegisteredIcon(path))
        {
            return null;
        }

        // 小尺寸取系统小图标（通常 16px），其余取系统大图标（通常 32px，随系统缩放变大）。
        // 这里不再缩放：返回图标自带的像素，由显示它的控件缩放到实际尺寸。
        uint kind = size <= GetSystemMetrics(SM_CXSMICON) ? SHGFI_SMALLICON : SHGFI_LARGEICON;
        var info = new SHFILEINFOW();
        nuint result = SHGetFileInfoW(path, FILE_ATTRIBUTE_NORMAL, ref info, (uint)Marshal.SizeOf<SHFILEINFOW>(),
            SHGFI_ICON | SHGFI_USEFILEATTRIBUTES | kind);
        if (result == 0 || info.hIcon == 0)
        {
            return null;
        }

        try
        {
            return ToBitmap(info.hIcon);
        }
        finally
        {
            DestroyIcon(info.hIcon);
        }
    }

    /// <summary>
    /// 取出图标的彩色位图本身，像素就是资源管理器显示的样子。只有 32 位且带 alpha 的图标才能这样直接使用；
    /// 旧式图标（16／24 位色，或 alpha 全为 0、靠 AND/XOR 遮罩透明）的像素值取决于绘制时的背景，这里不去还原，返回 null。
    /// </summary>
    private static unsafe Bitmap? ToBitmap(nint icon)
    {
        nint color = 0, mask = 0;
        try
        {
            if (!GetIconInfo(icon, out ICONINFO info))
            {
                return null;
            }

            color = info.hbmColor;
            mask = info.hbmMask;
            if (color == 0 || GetObjectW(color, sizeof(BITMAP), out BITMAP bitmap) == 0)
            {
                return null;
            }

            if (bitmap.bmBitsPixel != 32 || bitmap.bmWidth <= 0 || bitmap.bmHeight <= 0)
            {
                return null;
            }

            int width = bitmap.bmWidth, height = bitmap.bmHeight;
            var pixels = new byte[checked(width * height * 4)];
            fixed (byte* target = pixels)
            {
                if (ReadColorBits(color, width, height, target) != height)
                {
                    return null;
                }
            }

            if (!HasAlpha(pixels))
            {
                return null;
            }

            Premultiply(pixels);
            fixed (byte* source = pixels)
            {
                return new WriteableBitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, (nint)source,
                    new PixelSize(width, height), new Vector(96, 96), width * 4);
            }
        }
        finally
        {
            if (mask != 0)
            {
                DeleteObject(mask);
            }

            if (color != 0)
            {
                DeleteObject(color);
            }
        }
    }

    /// <summary>把彩色位图读成自顶向下的 32bpp BGRA；返回读到的行数。</summary>
    private static unsafe int ReadColorBits(nint bitmap, int width, int height, byte* target)
    {
        var info = new BITMAPINFO
        {
            Header = new BITMAPINFOHEADER
            {
                biSize = (uint)sizeof(BITMAPINFOHEADER),
                biWidth = width,
                biHeight = -height,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = BI_RGB,
            },
        };

        nint dc = CreateCompatibleDC(0);
        if (dc == 0)
        {
            return 0;
        }

        try
        {
            return GetDIBits(dc, bitmap, 0, (uint)height, (nint)target, ref info, DIB_RGB_COLORS);
        }
        finally
        {
            DeleteDC(dc);
        }
    }

    /// <summary>
    /// alpha 通道是否有效：只要有一个非零的 alpha 字节，系统就按带 alpha 的图标绘制；
    /// 全为 0 说明透明度来自遮罩，像素颜色不能直接使用。这与资源管理器自己的判断一致。
    /// </summary>
    internal static bool HasAlpha(ReadOnlySpan<byte> bgra)
    {
        for (int i = 3; i < bgra.Length; i += 4)
        {
            if (bgra[i] != 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>图标资源里的颜色没有预乘；界面按预乘 alpha 合成，这里就地预乘（四舍五入），alpha 不变。</summary>
    internal static void Premultiply(Span<byte> bgra)
    {
        for (int i = 0; i + 3 < bgra.Length; i += 4)
        {
            int alpha = bgra[i + 3];
            if (alpha == 255)
            {
                continue;
            }

            bgra[i] = (byte)((bgra[i] * alpha + 127) / 255);
            bgra[i + 1] = (byte)((bgra[i + 1] * alpha + 127) / 255);
            bgra[i + 2] = (byte)((bgra[i + 2] * alpha + 127) / 255);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFOW
    {
        public nint hIcon;
        public int iIcon;
        public uint dwAttributes;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint hwnd;
        public uint message;
        public nint wParam;
        public nint lParam;
        public uint time;
        public POINT pt;
        public uint lPrivate;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public int fIcon;
        public uint xHotspot;
        public uint yHotspot;
        public nint hbmMask;
        public nint hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public nint bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RGBQUAD
    {
        public byte rgbBlue;
        public byte rgbGreen;
        public byte rgbRed;
        public byte rgbReserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER Header;
        public RGBQUAD Colors;
    }

    // 返回值是指针宽度的 DWORD_PTR（查询系统图像列表时就是图像列表句柄），x64 上不能用 int 接收。
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern nuint SHGetFileInfoW(string pszPath, uint dwFileAttributes, ref SHFILEINFOW psfi,
        uint cbFileInfo, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint hIcon);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetIconInfo(nint hIcon, out ICONINFO piconinfo);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PeekMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax,
        uint wRemoveMsg);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint DispatchMessageW(ref MSG lpMsg);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetObjectW(nint h, int c, out BITMAP pv);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(nint hdc, nint hbm, uint start, uint cLines, nint lpvBits, ref BITMAPINFO lpbmi,
        uint usage);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint hObject);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(nint reserved, uint coInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();
}
