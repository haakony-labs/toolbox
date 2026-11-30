using System.Drawing.Imaging;

namespace HaakonyToolbox.Clips;

internal static class ClipboardWriter
{
    /// <summary>Puts an image on the clipboard as a bitmap plus PNG (which keeps transparency for apps that read it).</summary>
    public static void SetImage(Bitmap image)
    {
        using var png = new MemoryStream();
        image.Save(png, ImageFormat.Png);
        var data = new DataObject();
        data.SetImage(image);
        data.SetData("PNG", false, new MemoryStream(png.ToArray()));
        Clipboard.SetDataObject(data, copy: true, retryTimes: 10, retryDelay: 50);
    }
}
