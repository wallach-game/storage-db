using SkiaSharp;
using ZXing;
using ZXing.Common;

namespace StorageDb.Printing;


/// <summary>
/// The original sticker (continuous roll, sized to its content, cut after each one).
/// Renders a sticker (code on the left, ID + name on the right) as a 1-bit image
/// and wraps it in ESC/POS raster commands. 203 dpi = 8 dots per mm.
/// </summary>
public static class ClassicSticker
{
    public const int PrintWidthDots = 576;   // 72 mm printable area
    private const int Margin = 6;
    private const int VMargin = 16;   // 2 mm blank above and below
    private const int Gap = 12;
    private const int IdSize = 30, NameSize = 24;

    public static SKBitmap Render(string id, string name, CodeType codeType = CodeType.DataMatrix, int moduleDots = 4)
    {
        var matrix = Encode(id, codeType);
        int codeW = matrix.Width * moduleDots, codeH = matrix.Height * moduleDots;

        var idFont = new SKFont(SKTypeface.FromFamilyName("Arial", SKFontStyle.Bold), IdSize);
        var nameFont = new SKFont(SKTypeface.FromFamilyName("Arial"), NameSize);
        int textX = Margin + codeW + Gap;
        var nameLines = Wrap(name, nameFont, PrintWidthDots - textX - Margin, maxLines: 1);

        // ID line + one name line, sized to sit beside the code
        int textH = IdSize + 4 + NameSize;
        // generous top/bottom blank: the cut lands in the middle of it, so a cutter offset that is off
        // by a millimetre or two no longer slices through the code
        int height = Math.Max(codeH, textH) + 2 * VMargin;

        var bmp = new SKBitmap(PrintWidthDots, height);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.White);
        using var black = new SKPaint { Color = SKColors.Black, IsAntialias = false };

        int codeY = (height - codeH) / 2;
        for (int y = 0; y < matrix.Height; y++)
            for (int x = 0; x < matrix.Width; x++)
                if (matrix[x, y])
                    canvas.DrawRect(Margin + x * moduleDots, codeY + y * moduleDots, moduleDots, moduleDots, black);

        float ty = (height - textH) / 2f + IdSize - 6;
        canvas.DrawText(id, textX, ty, SKTextAlign.Left, idFont, black);
        foreach (var line in nameLines)
        {
            ty += NameSize + 6;
            canvas.DrawText(line, textX, ty, SKTextAlign.Left, nameFont, black);
        }
        return bmp;
    }

    private const int BytesPerRow = PrintWidthDots / 8;
    private static readonly byte[] Init = [0x1B, 0x40];
    private static readonly byte[] FeedAndCut = [0x1D, 0x56, 0x42, 0x00];   // feed to cutter + partial cut
    private static readonly byte[] CutHere = [0x1D, 0x56, 0x01];            // partial cut, no feed

    public static byte[] ToEscPos(SKBitmap bmp, bool cut = true)
    {
        var ms = new MemoryStream();
        ms.Write(Init);
        WriteRaster(ms, Rows(bmp), 0, bmp.Height);
        if (cut) ms.Write(FeedAndCut);
        return ms.ToArray();
    }

    /// <summary>
    /// Prints several stickers in one job. Without a cutter offset every sticker is fed
    /// to the cutter and cut (blank lead on each). With the head-to-cutter distance known,
    /// printing continues and each cut is issued once that sticker's end reaches the cutter,
    /// so only the first sticker of the batch has the blank lead.
    /// </summary>
    public static byte[] BuildJob(IReadOnlyList<SKBitmap> stickers, double? cutterOffsetMm, CutMode mode = CutMode.EachLabel)
    {
        var ms = new MemoryStream();
        ms.Write(Init);
        if (stickers.Count == 0) return ms.ToArray();
        if (mode != CutMode.EachLabel)
        {
            // back to back with a small blank strip to tear or cut along; no cut command unless "cut once at the end"
            var all = new List<byte[]>();
            foreach (var s in stickers)
            {
                all.AddRange(Rows(s));
                for (int i = 0; i < TearGapDots; i++) all.Add(new byte[BytesPerRow]);
            }
            WriteRaster(ms, all, 0, all.Count);
            if (mode == CutMode.EndOfJob) ms.Write(FeedAndCut);
            else FeedTo(ms, (cutterOffsetMm is > 0 ? (int)Math.Round(cutterOffsetMm.Value * 8) : DefaultTearFeedDots) - TearGapDots / 2);
            return ms.ToArray();
        }
        if (cutterOffsetMm is not > 0)
        {
            foreach (var s in stickers)
            {
                WriteRaster(ms, Rows(s), 0, s.Height);
                ms.Write(FeedAndCut);
            }
            return ms.ToArray();
        }

        int offset = (int)Math.Round(cutterOffsetMm.Value * 8);
        var rows = new List<byte[]>();
        var cuts = new List<int>();
        foreach (var s in stickers)
        {
            rows.AddRange(Rows(s));
            cuts.Add(rows.Count + offset);
        }
        while (rows.Count < cuts[^1]) rows.Add(new byte[BytesPerRow]);   // blank feed for the last one

        int pos = 0;
        foreach (var cut in cuts)
        {
            WriteRaster(ms, rows, pos, cut);
            ms.Write(CutHere);
            pos = cut;
        }
        return ms.ToArray();
    }

    private const int TearGapDots = 3 * 8;            // 3 mm blank between stickers when not cutting each one
    private const int DefaultTearFeedDots = 15 * 8;   // head-to-tear-bar guess until the distance is measured

    /// <summary>ESC J: feed n dots without printing or cutting.</summary>
    internal static void FeedTo(Stream ms, int dots)
    {
        for (; dots > 0; dots -= 255) ms.Write([0x1B, 0x4A, (byte)Math.Min(255, dots)]);
    }

    /// <summary>Ruler for measuring head-to-cutter distance; labels = mm from the last printed row.</summary>
    public static byte[] CalibrationJob()
    {
        const int mm = 8, totalMm = 40;
        using var bmp = new SKBitmap(PrintWidthDots, totalMm * mm);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColors.White);
            using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = false };
            var font = new SKFont(SKTypeface.FromFamilyName("Arial", SKFontStyle.Bold), 22);
            for (int d = totalMm; d >= 1; d--)
            {
                int y = (totalMm - d) * mm;
                int len = d % 5 == 0 ? 160 : 60;
                canvas.DrawRect(0, y, len, 2, paint);
                canvas.DrawRect(PrintWidthDots - len, y, len, 2, paint);
                if (d % 5 == 0 || d is >= 6 and <= 20)
                    canvas.DrawText($"{d} mm", 180, y + 8, SKTextAlign.Left, font, paint);
            }
        }
        var ms = new MemoryStream();
        ms.Write(Init);
        WriteRaster(ms, Rows(bmp), 0, bmp.Height);
        ms.Write(CutHere);      // cut lands at the head-to-cutter distance
        ms.Write(FeedAndCut);   // eject the rest
        return ms.ToArray();
    }

    private static List<byte[]> Rows(SKBitmap bmp)
    {
        var rows = new List<byte[]>(bmp.Height);
        for (int y = 0; y < bmp.Height; y++)
        {
            var row = new byte[BytesPerRow];
            for (int x = 0; x < Math.Min(bmp.Width, PrintWidthDots); x++)
            {
                var c = bmp.GetPixel(x, y);
                if (c.Red + c.Green + c.Blue < 384) row[x / 8] |= (byte)(0x80 >> (x % 8));
            }
            rows.Add(row);
        }
        return rows;
    }

    /// <summary>GS v 0 raster, in chunks so the printer's buffer is not overrun.</summary>
    private static void WriteRaster(Stream ms, List<byte[]> rows, int from, int to)
    {
        const int chunk = 256;
        for (int start = from; start < to; start += chunk)
        {
            int h = Math.Min(chunk, to - start);
            ms.Write([0x1D, 0x76, 0x30, 0, BytesPerRow % 256, BytesPerRow / 256, (byte)(h % 256), (byte)(h / 256)]);
            for (int y = start; y < start + h; y++) ms.Write(rows[y]);
        }
    }

    private static BitMatrix Encode(string content, CodeType type)
    {
        var hints = new Dictionary<EncodeHintType, object> { [EncodeHintType.MARGIN] = 0 };
        if (type == CodeType.DataMatrix)
            hints[EncodeHintType.DATA_MATRIX_SHAPE] = ZXing.Datamatrix.Encoder.SymbolShapeHint.FORCE_SQUARE;
        var format = type == CodeType.QrCode ? BarcodeFormat.QR_CODE : BarcodeFormat.DATA_MATRIX;
        return new MultiFormatWriter().encode(content, format, 0, 0, hints);
    }

    private static List<string> Wrap(string text, SKFont font, float maxWidth, int maxLines)
    {
        var lines = new List<string>();
        var current = "";
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = current.Length == 0 ? word : current + " " + word;
            if (font.MeasureText(candidate) <= maxWidth || current.Length == 0) current = candidate;
            else { lines.Add(current); current = word; }
        }
        if (current.Length > 0) lines.Add(current);
        if (lines.Count > maxLines)
        {
            lines = lines.Take(maxLines).ToList();
            lines[^1] += "…";
        }
        return lines;
    }
}
