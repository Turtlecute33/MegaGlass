// SPDX-License-Identifier: GPL-3.0-only
using System.Text;
using MegaGlass.Engine;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Xunit;

namespace MegaGlass.Tests;

/// The thumbnails and previews that uploads get (native/src/gfx_windows.cpp, through the SDK).
[Trait("Category", "Engine")]
public class GfxTests
{
    private static async Task<(uint Width, uint Height, Guid Codec)> Inspect(string path)
    {
        using var stream = await FileRandomAccessStream.OpenAsync(path, Windows.Storage.FileAccessMode.Read);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        return (decoder.PixelWidth, decoder.PixelHeight, decoder.DecoderInformation.CodecId);
    }

    private static MegaEngine AccountEngine(TempFolder root)
        => new(MegaEngine.EngineKind.Account, "gfx-" + Guid.NewGuid().ToString("N"), AppPaths.Ensure(root.File("engine")), 1,
               root.File("thumbnails"));

    [Fact]
    public async Task PhotosGetAJpegThumbnailAndPreview()
    {
        using var root = new TempFolder();
        var engine = AccountEngine(root);
        try
        {
            string photo = root.File("photo.png");
            await File.WriteAllBytesAsync(photo, await Images.Png(1600, 1200));
            string thumbnail = root.File("thumbnail.jpg"), preview = root.File("preview.jpg");
            Assert.True(await EngineQueue.Run(() => engine.CreateThumbnailNow(photo, thumbnail, preview: false)));
            Assert.True(await EngineQueue.Run(() => engine.CreateThumbnailNow(photo, preview, preview: true)));
            var small = await Inspect(thumbnail);
            Assert.Equal(BitmapDecoder.JpegDecoderId, small.Codec);
            // The SDK makes square thumbnails of 200 px, cropped from near the centre (src/gfx.cpp).
            Assert.Equal((200u, 200u), (small.Width, small.Height));
            var large = await Inspect(preview);
            Assert.Equal(1000u, Math.Max(large.Width, large.Height));
            Assert.True(await ThumbnailStore.IsValidAttribute(thumbnail, preview: false));
            Assert.True(await ThumbnailStore.IsValidAttribute(preview, preview: true));
        }
        finally { await engine.Destroy(); }
    }

    [Fact]
    public async Task PdfFirstPageBecomesThePicture()
    {
        using var root = new TempFolder();
        var engine = AccountEngine(root);
        try
        {
            string pdf = root.File("document.pdf");
            await File.WriteAllBytesAsync(pdf, MinimalPdf());
            string thumbnail = root.File("thumbnail.jpg");
            Assert.True(await EngineQueue.Run(() => engine.CreateThumbnailNow(pdf, thumbnail, preview: false)));
            Assert.True(await ThumbnailStore.IsValidAttribute(thumbnail, preview: false));
        }
        finally { await engine.Destroy(); }
    }

    [Fact]
    public async Task UnreadableFilesGetNoPicture()
    {
        using var root = new TempFolder();
        var engine = AccountEngine(root);
        try
        {
            string fake = root.File("fake.jpg");
            await File.WriteAllTextAsync(fake, "not an image");
            Assert.False(await EngineQueue.Run(() => engine.CreateThumbnailNow(fake, root.File("t.jpg"), preview: false)));
            string fakePdf = root.File("fake.pdf");
            await File.WriteAllTextAsync(fakePdf, "%PDF-1.4 broken");
            Assert.False(await EngineQueue.Run(() => engine.CreateThumbnailNow(fakePdf, root.File("p.jpg"), preview: false)));
        }
        finally { await engine.Destroy(); }
    }

    /// A one-page PDF with a red rectangle, with a correct cross-reference table.
    private static byte[] MinimalPdf()
    {
        string content = "1 0 0 rg 20 20 160 260 re f";
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 300] /Contents 4 0 R >>",
            $"<< /Length {content.Length} >>\nstream\n{content}\nendstream",
        ];
        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (int i = 0; i < objects.Length; i++)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(pdf.ToString()));
            pdf.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        int xref = Encoding.ASCII.GetByteCount(pdf.ToString());
        pdf.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (int offset in offsets) pdf.Append($"{offset:D10} 00000 n \n");
        pdf.Append($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }
}
