using Lv6.Remark.Presentation.Services.Thumbnails;
using Lv6.Remark.Presentation.Theming;

namespace Lv6.Remark.Presentation.Views;

internal sealed partial class BrowserWindowThumbnailTile
{
    private void ApplyThumbnail(BitmapLease lease)
    {
        var duration = lease.IsNewlyDecoded ? Motion.Duration(Motion.Fade) : TimeSpan.Zero;
        Motion.SetTransitions(_image, TimeSpan.Zero);
        _image.Opacity = duration == TimeSpan.Zero ? 1 : 0;
        _image.Source = lease.Bitmap;
        Motion.SetTransitions(_image, duration, transform: false);
        _image.Opacity = 1;
    }
}
