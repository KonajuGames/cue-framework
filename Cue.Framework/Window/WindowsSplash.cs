using System.Runtime.InteropServices;
using Brutal.Numerics;
using Cue.Framework.UI;

namespace Cue.Framework.Window;

/// <summary>
/// What a splash shows: the logo, the app's name in its colours as the title bar has it, a line under that (the
/// version), and what it's doing, all in <paramref name="Palette"/>'s colours.
/// </summary>
public sealed record SplashContent(
    Png.Image Logo,
    (string Text, float4 Color)[] Wordmark,
    string Subtitle,
    string Status,
    ThemePalette Palette
);

/// <summary>
/// A small window on Windows, shown the moment the app starts and gone once its own window is up, so there's
/// something to see while it gets going: the GPU and the sound cards can take a couple of seconds before the first
/// frame. It's drawn with Windows' own GDI on a thread of its own, needing nothing the app hasn't started yet, and
/// keeps animating however busy the app's thread is. Elsewhere, and if anything goes wrong making it, there's none.
/// </summary>
public static unsafe partial class WindowsSplash
{
    // Its size and layout, in the UI's units, scaled for the screen.
    const float WIDTH = 420, HEIGHT = 196;
    const float MARGIN = 36;
    const float LOGO = 80, LOGO_TOP = 36;
    const float WORDMARK_SIZE = 34, SUBTITLE_SIZE = 14, STATUS_SIZE = 13;
    const float BAR_HEIGHT = 3, BAR_FROM_BOTTOM = 24;

    /// <summary>
    /// How long the bar's moving part takes to cross, in seconds, and how much of the track it covers.
    /// </summary>
    const double SWEEP_SECONDS = 1.4;
    const float SWEEP_SHARE = 0.3f;

    const string CLASS_NAME = "CueSplash";
    const uint TIMER = 1, FRAME_MS = 16;

    // Set once each, across the two threads: the window once it's made, and whether it should go.
    static nint _window;
    static int _closed;
    static int _shown;

    // What's drawn, on the splash's thread only.
    static SplashContent? _content;
    static float _scale = 1;
    static nint _logoBitmap;
    static int _logoSize;
    static nint _wordmarkFont, _subtitleFont, _statusFont;
    static long _started;

    /// <summary>
    /// Puts the splash up, on Windows, unless it's been up already. <paramref name="content"/> is made on the splash's
    /// own thread, so reading the settings for the look, and decoding the logo, don't hold the app up.
    /// </summary>
    public static void Show(Func<SplashContent> content)
    {
        if (!OperatingSystem.IsWindows() || Interlocked.Exchange(ref _shown, 1) != 0)
            return;
        new Thread(() => Run(content)) { IsBackground = true, Name = "Splash" }.Start();
    }

    /// <summary>
    /// Takes the splash down, once the app's window is showing (or the app's failed). Doesn't wait for it to go, and
    /// does nothing if there's none.
    /// </summary>
    public static void Close()
    {
        Interlocked.Exchange(ref _closed, 1);
        var window = Volatile.Read(ref _window);
        if (window != 0)
            PostMessageW(window, WM_CLOSE, 0, 0);
    }

    static void Run(Func<SplashContent> content)
    {
        try
        {
            _content = content();
            if (Volatile.Read(ref _closed) != 0)
                return;
            // Sized for the screen it's on, whatever the app's own window later asks of Windows.
            SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
            var window = Create();
            if (window == 0)
                return;
            Interlocked.Exchange(ref _window, window);
            // Closed while it was being made: Close() saw no window to tell.
            if (Volatile.Read(ref _closed) != 0)
            {
                DestroyWindow(window);
                return;
            }
            ShowWindow(window, SW_SHOW);
            UpdateWindow(window);
            SetTimer(window, TIMER, FRAME_MS, 0);

            Message message;
            while (GetMessageW(&message, 0, 0, 0) > 0)
            {
                TranslateMessage(&message);
                DispatchMessageW(&message);
            }
        }
        catch (Exception e)
        {
            // Only a splash: the app carries on without it.
            ErrorLog.Write("showing the splash screen", e);
        }
        finally
        {
            Release();
        }
    }

    static nint Create()
    {
        var instance = GetModuleHandleW(null);
        fixed (char* className = CLASS_NAME)
        {
            var windowClass = new WindowClass
            {
                Size = (uint)sizeof(WindowClass),
                Procedure = &Procedure,
                Instance = instance,
                // The pointer with the hourglass beside it, as Windows shows for an app starting.
                Cursor = LoadCursorW(0, IDC_APPSTARTING),
                ClassName = className,
            };
            if (RegisterClassExW(&windowClass) == 0)
                return 0;

            // In the middle of the main screen, where the app's window opens.
            var monitor = MonitorFromPoint(default, MONITOR_DEFAULTTOPRIMARY);
            var info = new MonitorInfo { Size = (uint)sizeof(MonitorInfo) };
            GetMonitorInfoW(monitor, &info);
            _scale = GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out var dpi, out _) == 0 ? dpi / 96f : 1;
            var width = Px(WIDTH);
            var height = Px(HEIGHT);
            var x = info.Work.Left + (info.Work.Right - info.Work.Left - width) / 2;
            var y = info.Work.Top + (info.Work.Bottom - info.Work.Top - height) / 2;

            MakeResources();
            var title = string.Concat(_content!.Wordmark.Select(part => part.Text));
            fixed (char* name = title)
            {
                // A tool window, so it has no button on the taskbar of its own; the app's window brings that.
                var window = CreateWindowExW(WS_EX_TOOLWINDOW, className, name, WS_POPUP, x, y, width, height, 0, 0, instance, null);
                if (window == 0)
                    return 0;

                // Rounded corners and a border in the panels' colour, as Windows 11 draws its own; ignored before it.
                var corners = DWMWCP_ROUND;
                DwmSetWindowAttribute(window, DWMWA_WINDOW_CORNER_PREFERENCE, &corners, sizeof(int));
                var border = ColorRef(_content.Palette.PanelBorder);
                DwmSetWindowAttribute(window, DWMWA_BORDER_COLOR, &border, sizeof(uint));
                _started = Environment.TickCount64;
                return window;
            }
        }
    }

    static int Px(float units) => (int)MathF.Round(units * _scale);

    static void MakeResources()
    {
        _wordmarkFont = MakeFont(WORDMARK_SIZE, bold: true);
        _subtitleFont = MakeFont(SUBTITLE_SIZE, bold: false);
        _statusFont = MakeFont(STATUS_SIZE, bold: false);

        // The logo shrunk to its size here once, smoothly, rather than by GDI as it's drawn, which would be jagged.
        _logoSize = Px(LOGO);
        var pixels = Shrink(_content!.Logo, _logoSize);
        var header = new BitmapInfoHeader
        {
            Size = (uint)sizeof(BitmapInfoHeader),
            Width = _logoSize,
            Height = -_logoSize, // Top row first.
            Planes = 1,
            BitCount = 32,
        };
        void* bits;
        _logoBitmap = CreateDIBSection(0, &header, DIB_RGB_COLORS, &bits, 0, 0);
        if (_logoBitmap != 0)
            pixels.CopyTo(new Span<byte>(bits, pixels.Length));
    }

    static nint MakeFont(float size, bool bold)
    {
        fixed (char* face = "Segoe UI")
            return CreateFontW(-Px(size), 0, 0, 0, bold ? FW_BOLD : FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, face);
    }

    /// <summary>
    /// <paramref name="image"/> averaged down to <paramref name="size"/> pixels square, as the premultiplied blue,
    /// green, red and alpha GDI blends with.
    /// </summary>
    internal static byte[] Shrink(Png.Image image, int size)
    {
        var result = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
        {
            var top = y * image.Height / size;
            var bottom = Math.Max(top + 1, (y + 1) * image.Height / size);
            for (var x = 0; x < size; x++)
            {
                var left = x * image.Width / size;
                var right = Math.Max(left + 1, (x + 1) * image.Width / size);
                float r = 0, g = 0, b = 0, a = 0;
                for (var sy = top; sy < bottom; sy++)
                {
                    for (var sx = left; sx < right; sx++)
                    {
                        var o = (sy * image.Width + sx) * 4;
                        var alpha = image.Pixels[o + 3] / 255f;
                        r += image.Pixels[o] * alpha;
                        g += image.Pixels[o + 1] * alpha;
                        b += image.Pixels[o + 2] * alpha;
                        a += alpha;
                    }
                }
                var count = (bottom - top) * (right - left);
                var d = (y * size + x) * 4;
                result[d] = (byte)MathF.Round(b / count);
                result[d + 1] = (byte)MathF.Round(g / count);
                result[d + 2] = (byte)MathF.Round(r / count);
                result[d + 3] = (byte)MathF.Round(a / count * 255);
            }
        }
        return result;
    }

    [UnmanagedCallersOnly]
    static nint Procedure(nint window, uint message, nint wParam, nint lParam)
    {
        switch (message)
        {
            case WM_ERASEBKGND:
                // All drawn in WM_PAINT, so nothing flickers.
                return 1;
            case WM_PAINT:
                Paint(window);
                return 0;
            case WM_TIMER:
                InvalidateRect(window, null, 0);
                return 0;
            case WM_CLOSE:
                KillTimer(window, TIMER);
                DestroyWindow(window);
                return 0;
            case WM_DESTROY:
                PostQuitMessage(0);
                return 0;
        }
        return DefWindowProcW(window, message, wParam, lParam);
    }

    static void Paint(nint window)
    {
        PaintStruct paint;
        var screen = BeginPaint(window, &paint);
        try
        {
            if (_content is { } content)
            {
                Rect client;
                GetClientRect(window, &client);
                // Drawn off screen, then copied across whole.
                var dc = CreateCompatibleDC(screen);
                var bitmap = CreateCompatibleBitmap(screen, client.Right, client.Bottom);
                var oldBitmap = SelectObject(dc, bitmap);
                Draw(dc, client, content);
                BitBlt(screen, 0, 0, client.Right, client.Bottom, dc, 0, 0, SRCCOPY);
                SelectObject(dc, oldBitmap);
                DeleteObject(bitmap);
                DeleteDC(dc);
            }
        }
        finally
        {
            EndPaint(window, &paint);
        }
    }

    static void Draw(nint dc, Rect client, SplashContent content)
    {
        var palette = content.Palette;
        Fill(dc, client, palette.Background);
        // A border of its own too, for Windows 10, which draws none round a popup.
        Frame(dc, client, palette.PanelBorder);

        var logoX = Px(MARGIN);
        var logoY = Px(LOGO_TOP);
        if (_logoBitmap != 0)
        {
            var logoDc = CreateCompatibleDC(dc);
            var old = SelectObject(logoDc, _logoBitmap);
            AlphaBlend(dc, logoX, logoY, _logoSize, _logoSize, logoDc, 0, 0, _logoSize, _logoSize, BLEND_PREMULTIPLIED);
            SelectObject(logoDc, old);
            DeleteDC(logoDc);
        }

        SetBkMode(dc, TRANSPARENT);
        // The name and the version beside the logo, together centred on it.
        var textX = logoX + _logoSize + Px(20);
        var nameHeight = Measure(dc, _wordmarkFont, "Cp").Y;
        var subtitleHeight = Measure(dc, _subtitleFont, "Cp").Y;
        var textY = logoY + (_logoSize - nameHeight - subtitleHeight) / 2;
        var x = textX;
        foreach (var (text, color) in content.Wordmark)
            x += Text(dc, _wordmarkFont, text, x, textY, color);
        Text(dc, _subtitleFont, content.Subtitle, textX + Px(2), textY + nameHeight, palette.Muted);

        // What it's doing, above a bar with a stretch of the accent sweeping along it, so it's plainly at work.
        var barTop = client.Bottom - Px(BAR_FROM_BOTTOM) - Px(BAR_HEIGHT);
        var statusHeight = Measure(dc, _statusFont, content.Status).Y;
        Text(dc, _statusFont, content.Status, Px(MARGIN), barTop - Px(10) - statusHeight, palette.Muted);

        var trackLeft = Px(MARGIN);
        var trackRight = client.Right - Px(MARGIN);
        var track = new Rect { Left = trackLeft, Top = barTop, Right = trackRight, Bottom = barTop + Px(BAR_HEIGHT) };
        Fill(dc, track, Mix(palette.Background, palette.Ink, 0.05f * palette.InkStrength));
        var width = trackRight - trackLeft;
        var run = (int)(width * SWEEP_SHARE);
        var phase = (Environment.TickCount64 - _started) / 1000.0 / SWEEP_SECONDS % 1;
        // Eased, so it slows into each end rather than bouncing off it, and coming in from off the left.
        var eased = (float)(0.5 - Math.Cos(phase * Math.PI) / 2);
        var start = trackLeft - run + (int)((width + run) * eased);
        var sweep = track with { Left = Math.Max(trackLeft, start), Right = Math.Min(trackRight, start + run) };
        if (sweep.Right > sweep.Left)
            Fill(dc, sweep, palette.Accent);
    }

    static (int X, int Y) Measure(nint dc, nint font, string text)
    {
        var old = SelectObject(dc, font);
        Size size;
        fixed (char* chars = text)
            GetTextExtentPoint32W(dc, chars, text.Length, &size);
        SelectObject(dc, old);
        return (size.Width, size.Height);
    }

    /// <summary>
    /// Writes <paramref name="text"/> with its top left at (<paramref name="x"/>, <paramref name="y"/>); returns how
    /// wide it was.
    /// </summary>
    static int Text(nint dc, nint font, string text, int x, int y, float4 color)
    {
        var old = SelectObject(dc, font);
        SetTextColor(dc, ColorRef(color));
        Size size;
        fixed (char* chars = text)
        {
            TextOutW(dc, x, y, chars, text.Length);
            GetTextExtentPoint32W(dc, chars, text.Length, &size);
        }
        SelectObject(dc, old);
        return size.Width;
    }

    static void Fill(nint dc, Rect rect, float4 color)
    {
        var brush = CreateSolidBrush(ColorRef(color));
        FillRect(dc, &rect, brush);
        DeleteObject(brush);
    }

    static void Frame(nint dc, Rect rect, float4 color)
    {
        var brush = CreateSolidBrush(ColorRef(color));
        FrameRect(dc, &rect, brush);
        DeleteObject(brush);
    }

    /// <summary>
    /// <paramref name="over"/> laid over <paramref name="under"/> at <paramref name="amount"/>, as the app tints its
    /// panels, in linear light.
    /// </summary>
    static float4 Mix(float4 under, float4 over, float amount) => under + (over - under) * amount;

    /// <summary>
    /// The app's linear colours as the sRGB GDI draws in.
    /// </summary>
    internal static uint ColorRef(float4 color) =>
        ToSrgbByte(color.X) | (uint)ToSrgbByte(color.Y) << 8 | (uint)ToSrgbByte(color.Z) << 16;

    static byte ToSrgbByte(float linear)
    {
        var c = Math.Clamp(linear, 0, 1);
        var srgb = c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, 1 / 2.4f) - 0.055f;
        return (byte)MathF.Round(srgb * 255);
    }

    static void Release()
    {
        foreach (var handle in new[] { _logoBitmap, _wordmarkFont, _subtitleFont, _statusFont })
        {
            if (handle != 0)
                DeleteObject(handle);
        }
        _logoBitmap = _wordmarkFont = _subtitleFont = _statusFont = 0;
    }

    const uint WM_DESTROY = 0x0002, WM_PAINT = 0x000F, WM_CLOSE = 0x0010, WM_ERASEBKGND = 0x0014, WM_TIMER = 0x0113;
    const uint WS_POPUP = 0x80000000, WS_EX_TOOLWINDOW = 0x00000080;
    const int SW_SHOW = 5;
    const int IDC_APPSTARTING = 32650;
    const uint MONITOR_DEFAULTTOPRIMARY = 1;
    const int MDT_EFFECTIVE_DPI = 0;
    const nint DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = -4;
    const uint DWMWA_WINDOW_CORNER_PREFERENCE = 33, DWMWA_BORDER_COLOR = 34;
    const int DWMWCP_ROUND = 2;
    const int FW_NORMAL = 400, FW_BOLD = 700;
    const uint DEFAULT_CHARSET = 1, CLEARTYPE_QUALITY = 5;
    const int TRANSPARENT = 1;
    const uint SRCCOPY = 0x00CC0020;
    const uint DIB_RGB_COLORS = 0;

    // AC_SRC_OVER, no flags, fully opaque overall, and the source's own (premultiplied) alpha.
    const uint BLEND_PREMULTIPLIED = 255u << 16 | 1u << 24;

    [StructLayout(LayoutKind.Sequential)]
    struct WindowClass
    {
        public uint Size;
        public uint Style;
        public delegate* unmanaged<nint, uint, nint, nint, nint> Procedure;
        public int ClassExtra;
        public int WindowExtra;
        public nint Instance;
        public nint Icon;
        public nint Cursor;
        public nint Background;
        public char* MenuName;
        public char* ClassName;
        public nint SmallIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Size
    {
        public int Width, Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Point
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Message
    {
        public nint Window;
        public uint Id;
        public nint WParam;
        public nint LParam;
        public uint Time;
        public Point Point;
        public uint Private;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MonitorInfo
    {
        public uint Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PaintStruct
    {
        public nint Dc;
        public int Erase;
        public Rect Paint;
        public int Restore;
        public int IncUpdate;
        public fixed byte Reserved[32];
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandleW(string? name);

    [LibraryImport("user32.dll")]
    private static partial nint SetThreadDpiAwarenessContext(nint context);

    [LibraryImport("user32.dll")]
    private static partial ushort RegisterClassExW(WindowClass* windowClass);

    [LibraryImport("user32.dll")]
    private static partial nint CreateWindowExW(
        uint exStyle,
        char* className,
        char* windowName,
        uint style,
        int x,
        int y,
        int width,
        int height,
        nint parent,
        nint menu,
        nint instance,
        void* param
    );

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint window, int command);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UpdateWindow(nint window);

    [LibraryImport("user32.dll")]
    private static partial nuint SetTimer(nint window, nuint id, uint milliseconds, nint callback);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool KillTimer(nint window, nuint id);

    [LibraryImport("user32.dll")]
    private static partial int GetMessageW(Message* message, nint window, uint min, uint max);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TranslateMessage(Message* message);

    [LibraryImport("user32.dll")]
    private static partial nint DispatchMessageW(Message* message);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessageW(nint window, uint message, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    private static partial void PostQuitMessage(int exitCode);

    [LibraryImport("user32.dll")]
    private static partial nint DefWindowProcW(nint window, uint message, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    private static partial nint LoadCursorW(nint instance, nint name);

    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromPoint(Point point, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfoW(nint monitor, MonitorInfo* info);

    [LibraryImport("shcore.dll")]
    private static partial int GetDpiForMonitor(nint monitor, int type, out uint dpiX, out uint dpiY);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(nint window, uint attribute, void* value, int size);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InvalidateRect(nint window, Rect* rect, int erase);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetClientRect(nint window, Rect* rect);

    [LibraryImport("user32.dll")]
    private static partial nint BeginPaint(nint window, PaintStruct* paint);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EndPaint(nint window, PaintStruct* paint);

    [LibraryImport("user32.dll")]
    private static partial int FillRect(nint dc, Rect* rect, nint brush);

    [LibraryImport("user32.dll")]
    private static partial int FrameRect(nint dc, Rect* rect, nint brush);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateCompatibleDC(nint dc);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateCompatibleBitmap(nint dc, int width, int height);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateDIBSection(nint dc, BitmapInfoHeader* info, uint usage, void** bits, nint section, uint offset);

    [LibraryImport("gdi32.dll")]
    private static partial nint SelectObject(nint dc, nint obj);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(nint obj);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteDC(nint dc);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool BitBlt(nint dest, int x, int y, int width, int height, nint source, int sourceX, int sourceY, uint op);

    [LibraryImport("msimg32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AlphaBlend(
        nint dest,
        int x,
        int y,
        int width,
        int height,
        nint source,
        int sourceX,
        int sourceY,
        int sourceWidth,
        int sourceHeight,
        uint blend
    );

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateSolidBrush(uint color);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateFontW(
        int height,
        int width,
        int escapement,
        int orientation,
        int weight,
        uint italic,
        uint underline,
        uint strikeOut,
        uint charSet,
        uint outPrecision,
        uint clipPrecision,
        uint quality,
        uint pitchAndFamily,
        char* face
    );

    [LibraryImport("gdi32.dll")]
    private static partial int SetBkMode(nint dc, int mode);

    [LibraryImport("gdi32.dll")]
    private static partial uint SetTextColor(nint dc, uint color);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TextOutW(nint dc, int x, int y, char* text, int length);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTextExtentPoint32W(nint dc, char* text, int length, Size* size);
}
