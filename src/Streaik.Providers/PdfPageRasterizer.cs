using System.Drawing;
using System.Runtime.Versioning;
using PDFtoImage;
using PDFtoImage.Exceptions;
using SkiaSharp;

namespace Streaik.Providers;

internal static class PdfPageRasterizer
{
    private const int TargetDpi = 200, MaxSide = 3_000, MaxPixels = 6_000_000;

    internal static IEnumerable<byte[]> JpegPages(byte[] pdf, int pageLimit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!SupportsRendering)
            throw new ProviderRequestException("PDF rendering is unavailable on this server platform.", 501);
        IList<SizeF> sizes;
        try
        {
            var count = Conversion.GetPageCount(pdf);
            if (count < 1) throw new ProviderRequestException("The PDF has no pages.", 422);
            if (count > pageLimit) throw new ProviderRequestException("The OCR page limit has been exceeded.", 413);
            sizes = Conversion.GetPageSizes(pdf);
        }
        catch (PdfException) { throw UnreadablePdf(); }
        for (var page = 0; page < sizes.Count; page++)
        {
            ct.ThrowIfCancellationRequested();
            var size = sizes[page];
            if (!float.IsFinite(size.Width) || !float.IsFinite(size.Height) || size.Width <= 0 || size.Height <= 0)
                throw new ProviderRequestException("The PDF has an invalid page size.", 422);
            var scale = Math.Min(TargetDpi / 72d, Math.Min(MaxSide / (double)Math.Max(size.Width, size.Height),
                Math.Sqrt(MaxPixels / ((double)size.Width * size.Height))));
            var options = new RenderOptions(Width: Math.Max(1, (int)(size.Width * scale)), Height: Math.Max(1, (int)(size.Height * scale)));
            byte[] encoded;
            try
            {
                using var bitmap = Conversion.ToImage(pdf, page, options: options);
                using var jpeg = bitmap.Encode(SKEncodedImageFormat.Jpeg, 90)
                    ?? throw new ProviderRequestException("The PDF page could not be encoded as an image.", 422);
                encoded = jpeg.ToArray();
            }
            catch (PdfException) { throw UnreadablePdf(); }
            ct.ThrowIfCancellationRequested();
            yield return encoded;
        }
    }

    [SupportedOSPlatformGuard("windows")]
    [SupportedOSPlatformGuard("linux")]
    [SupportedOSPlatformGuard("macos")]
    private static bool SupportsRendering => OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    private static ProviderRequestException UnreadablePdf() => new("The PDF could not be rendered. Upload a valid, unencrypted PDF.", 422);
}
