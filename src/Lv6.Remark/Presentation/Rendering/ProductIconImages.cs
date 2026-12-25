using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Lv6.Remark.Presentation.Rendering;

internal static class ProductIconImages
{
    private static readonly Lazy<Bitmap> FtifImage = new(() => Load("file-ftif.png"));

    internal static Bitmap Ftif => FtifImage.Value;

    private static Bitmap Load(string name)
    {
        using var stream = AssetLoader.Open(new Uri($"avares://Lv6.Remark/Assets/{name}"));
        return Bitmap.DecodeToWidth(stream, 128);
    }
}
