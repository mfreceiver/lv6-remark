#region License Information (GPL v3)

/*
    Lv6.Remark - The UI-agnostic Editor library for ShareX
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program; if not, write to the Free Software
    Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

    Optionally you can also view the license at <http://www.gnu.org/licenses/>.
*/

#endregion License Information (GPL v3)

using Avalonia;
using Avalonia.Controls;
using Lv6.Remark.Presentation.Theming;
using Avalonia.Interactivity;
using Lv6.Remark.Localization;
using System.Globalization;
using Lv6.Remark.Hosting;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.ViewModels;
using SkiaSharp;
using System.Runtime.InteropServices;

namespace Lv6.Remark.Presentation.Views;

/// <summary>宿主的独立图片编辑窗口。</summary>
public partial class EditorWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly Button NavigationBar;
    private bool _allowClose;

    public EditorWindow() : this(null)
    {
    }

    public EditorWindow(ImageEditorOptions? options) : this(options, applyTheme: true)
    {
    }

    internal EditorWindow(ImageEditorOptions? options, bool applyTheme, IToastService? toast = null)
    {
        InitializeComponent();
        NavigationBar = (Button)Resources["ReturnToBrowserButton"]!;
        if (EditorViewControl.FindControl<ContentControl>("BuiltInToolbarsHost")?.Content is EditorBuiltInToolbars toolbars)
            toolbars.NavigationContent = NavigationBar;

        Activated += (_, _) => MotionSettings.RefreshSystemPreference();
        SizeChanged += (_, e) => EditorViewControl.UpdateLayoutWidth(e.NewSize.Width);

        _viewModel = new MainViewModel(options, toast);
        _viewModel.ConfigureHistory(() => EditorViewControl.OpenHistoryAsync(this, _viewModel));
        DataContext = _viewModel;
        _viewModel.WindowTitle = ProductInfo.NameWithVersion;
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.ImageWidth) or nameof(MainViewModel.ImageHeight)
                or nameof(MainViewModel.ImageFilePath) or nameof(MainViewModel.Zoom) or nameof(MainViewModel.HasPreviewImage)
                or nameof(MainViewModel.LastSavedAt))
                RefreshImageStatus();
        };
        EditorViewControl.PropertyChanged += (_, e) =>
        {
            if (e.Property == EditorView.AnnotationCountProperty)
                RefreshImageStatus();
        };

        if (applyTheme)
        {
            if (options is not null)
                RequestedThemeVariant = options.GetThemeVariant();

            _viewModel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(MainViewModel.EditorUseSystemTheme) or nameof(MainViewModel.EditorTheme))
                    RequestedThemeVariant = _viewModel.Options.GetThemeVariant();
            };
        }

        _viewModel.CloseRequested += (s, e) =>
        {
            if (_navigationRequested is not null)
            {
                _ = RunUiActionAsync(RequestClosingAsync);
            }
            else
            {
                _ = RunUiActionAsync(async () =>
                {
                    if (await EditorViewControl.TryLeaveStandaloneAsync(SwitchReason.CloseEditor))
                        CloseAfterApproval();
                });
            }
        };
    }

    private void RefreshImageStatus()
    {
        ImageStatus.IsVisible = _viewModel.HasPreviewImage;
        if (!ImageStatus.IsVisible)
            return;
        string status = string.Format(Strings.EditorStatus_Image, _viewModel.ImageWidth, _viewModel.ImageHeight,
            _viewModel.Zoom);
        if (_viewModel.LastSavedAt is { } saved)
            status += " · " + string.Format(Strings.EditorStatus_Saved, saved.ToString("HH:mm", CultureInfo.InvariantCulture));
        ImageStatus.Text = status;
    }

    private void OnStatusZoomLevel(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string tag } &&
            double.TryParse(tag, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double zoom))
            _viewModel.Zoom = zoom;
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (_allowClose)
        {
            base.OnClosing(e);
            return;
        }

        e.Cancel = true;
        if (_navigationRequested is not null)
        {
            _ = RunUiActionAsync(RequestClosingAsync);
        }
        else
        {
            _viewModel.RequestClose(ignoreModal: true);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        this.FindControl<EditorView>("EditorViewControl")?.DisposeWorkspace();
        _viewModel.Dispose();
    }

    /// <summary>加载内存中的位图并将其所有权转交给编辑器。</summary>
    public void LoadImage(SKBitmap bitmap)
    {
        if (bitmap == null) return;

        try
        {
            LoadBitmapIntoEditor(bitmap);
        }
        catch (Exception ex)
        {
            EditorServices.ReportError(nameof(EditorWindow), "无法从位图加载图片。", ex);
        }
    }

    private void LoadBitmapIntoEditor(SKBitmap bitmap)
    {
        if (this.FindControl<EditorView>("EditorViewControl") is { } view)
        {
            view.LoadBitmapIntoEditor(_viewModel, bitmap, null);
        }
        else
        {
            bitmap.Dispose();
        }
    }

    /// <summary>
    /// Gets the current edited image as a SkiaSharp SKBitmap.
    /// </summary>
    public SKBitmap? GetResultBitmap()
    {
        var editorView = this.FindControl<EditorView>("EditorViewControl");
        return editorView?.GetSnapshot();
    }

    public SKBitmap? GetSourceBitmap()
    {
        var editorView = this.FindControl<EditorView>("EditorViewControl");
        return editorView?.GetSource();
    }

    /// <summary>
    /// Gets the encoded image data as a BMP byte array.
    /// Uses direct pixel copy (no compression) for maximum performance.
    /// </summary>
    public byte[]? GetResultBytes()
    {
        using var bitmap = GetResultBitmap();
        return bitmap != null ? EncodeBitmapAsBmp(bitmap) : null;
    }

    private static byte[] EncodeBitmapAsBmp(SKBitmap bitmap)
    {
        SKBitmap? converted = null;
        if (bitmap.ColorType != SKColorType.Bgra8888)
        {
            converted = new SKBitmap(bitmap.Width, bitmap.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            bitmap.CopyTo(converted, SKColorType.Bgra8888);
            bitmap = converted;
        }

        try
        {
            int w = bitmap.Width;
            int h = bitmap.Height;
            int pixelDataSize = w * h * 4;
            byte[] buf = new byte[54 + pixelDataSize];

            // BMP file header (14 bytes)
            buf[0] = 0x42; buf[1] = 0x4D;       // "BM"
            WriteLE32(buf, 2, 54 + pixelDataSize); // file size
            WriteLE32(buf, 10, 54);                // pixel data offset

            // BITMAPINFOHEADER (40 bytes)
            WriteLE32(buf, 14, 40);          // header size
            WriteLE32(buf, 18, w);            // width
            WriteLE32(buf, 22, -h);           // negative height = top-down
            WriteLE16(buf, 26, 1);            // color planes
            WriteLE16(buf, 28, 32);           // bits per pixel (BGRA)
            WriteLE32(buf, 34, pixelDataSize); // image size

            Marshal.Copy(bitmap.GetPixels(), buf, 54, pixelDataSize);
            return buf;
        }
        finally
        {
            converted?.Dispose();
        }
    }

    private static void WriteLE32(byte[] buf, int offset, int value)
    {
        buf[offset] = (byte)value;
        buf[offset + 1] = (byte)(value >> 8);
        buf[offset + 2] = (byte)(value >> 16);
        buf[offset + 3] = (byte)(value >> 24);
    }

    private static void WriteLE16(byte[] buf, int offset, int value)
    {
        buf[offset] = (byte)value;
        buf[offset + 1] = (byte)(value >> 8);
    }

    /// <summary>
    /// Gets the encoded image data in the specified format.
    /// Useful for interoperability with other frameworks (e.g. WinForms).
    /// </summary>
    public byte[]? GetSourceBytes(SKEncodedImageFormat format = SKEncodedImageFormat.Png, int quality = 100)
    {
        using var bitmap = GetSourceBitmap();
        if (bitmap == null) return null;

        using var data = bitmap.Encode(format, quality);
        return data.ToArray();
    }
}
