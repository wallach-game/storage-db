using SkiaSharp;
using ZXing;
using ZXing.Common;

namespace StorageDb.Printing;

public enum CodeType { QrCode, DataMatrix }

public enum CutMode { EachLabel, EndOfJob, None }

/// <summary>
/// Physical label geometry in printer dots (203 dpi = 8 dots per mm).
/// LeftOffsetDots is where the label's left edge sits relative to dot 0 of the head,
/// so a narrow roll on a wide head can be positioned anywhere.
/// </summary>
public readonly record struct LabelSpec(
    int WidthDots, int HeightDots, int SideMarginDots, int GapDots, int LeftOffsetDots)
{
    public int RasterWidthDots => RoundUp8(LeftOffsetDots + WidthDots);   // FromMm keeps this within the head
    public int PitchDots => HeightDots + GapDots;
    public int ContentLeft => LeftOffsetDots + SideMarginDots;
    public int ContentRight => LeftOffsetDots + WidthDots - SideMarginDots;
    public int ContentWidth => Math.Max(1, ContentRight - ContentLeft);

    /// <summary>The head prints 72 mm; an 80 mm roll's extra width is just blank paper at the edges.</summary>
    public const double PrintableMm = 72;

    public static LabelSpec FromMm(double widthMm, double heightMm, double sideMm, double gapMm, double dotsPerMm, double leftMm)
    {
        static int Dots(double mm, double dpm) => Math.Max(0, (int)Math.Round(mm * dpm));
        // the raster must fit the head: a wider label is clipped to the printable area, the offset shrinks first
        int maxDots = Math.Max(8, (int)(PrintableMm * dotsPerMm) / 8 * 8);
        int width = Math.Min(maxDots, RoundUp8(Math.Max(8, Dots(widthMm, dotsPerMm))));
        int left = Math.Min(Dots(leftMm, dotsPerMm), maxDots - width);
        return new LabelSpec(
            width,
            Math.Max(8, Dots(heightMm, dotsPerMm)),
            Math.Min(Dots(sideMm, dotsPerMm), width / 4),
            Dots(gapMm, dotsPerMm),
            left);
    }

    private static int RoundUp8(int dots) => (dots + 7) / 8 * 8;
}

/// <summary>
/// Renders a sticker (code on the left, ID + name on the right) as a 1-bit image
/// and wraps it in ESC/POS raster commands.
/// </summary>
public static class Sticker
{
    public static SKBitmap Render(string id, string name, LabelSpec spec, CodeType codeType = CodeType.DataMatrix, int topCropDots = 0)
    {
        var matrix = Encode(id, codeType);
        int width = spec.RasterWidthDots, height = spec.HeightDots;
        int contentW = spec.ContentWidth;

        // topCropDots is the part of the label already past the head: keep the content in what is left
        int areaTop = Math.Clamp(topCropDots, 0, height - 1);
        int areaHeight = height - areaTop;

        // same proportions as the classic sticker: code most of the height (1 mm modules at most), text beside it
        int avail = Math.Max(8, areaHeight - 2 * Math.Min(spec.SideMarginDots, areaHeight / 8));
        int moduleDots = Math.Clamp((int)Math.Round(avail * 0.8 / Math.Max(1, matrix.Height)), 2, 8);
        while (matrix.Width * moduleDots > contentW * 0.45 && moduleDots > 2) moduleDots--;
        int codeW = matrix.Width * moduleDots, codeH = matrix.Height * moduleDots;

        int gap = Math.Max(4, (int)Math.Round(contentW * 0.03));
        int textX = spec.ContentLeft + codeW + gap;
        int textW = Math.Max(1, spec.ContentRight - textX);

        int idSize = Math.Clamp((int)Math.Round(avail * 0.30), 12, 40);
        using var idFont = new SKFont(SKTypeface.FromFamilyName("Arial", SKFontStyle.Bold), idSize);
        while (idSize > 12 && idFont.MeasureText(id) > textW) idFont.Size = --idSize;   // the ID must fit on one line
        int nameSize = Math.Max(10, (int)Math.Round(idSize * 0.8));
        int lineH = nameSize + Math.Max(2, nameSize / 5);
        using var nameFont = new SKFont(SKTypeface.FromFamilyName("Arial"), nameSize);

        int maxNameLines = Math.Max(1, (avail - idSize - 4) / lineH);
        var nameLines = Wrap(name, nameFont, textW, maxNameLines);

        var bmp = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.White);
        using var black = new SKPaint { Color = SKColors.Black, IsAntialias = false };

        int codeY = areaTop + (areaHeight - codeH) / 2;
        for (int y = 0; y < matrix.Height; y++)
            for (int x = 0; x < matrix.Width; x++)
                if (matrix[x, y])
                    canvas.DrawRect(spec.ContentLeft + x * moduleDots, codeY + y * moduleDots, moduleDots, moduleDots, black);

        int textH = idSize + 4 + nameLines.Count * lineH;
        float ty = areaTop + (areaHeight - textH) / 2f + idSize;
        canvas.DrawText(id, textX, ty, SKTextAlign.Left, idFont, black);
        foreach (var line in nameLines)
        {
            ty += lineH;
            canvas.DrawText(line, textX, ty, SKTextAlign.Left, nameFont, black);
        }
        return bmp;
    }

    private static readonly byte[] Init = [0x1B, 0x40];
    private static readonly byte[] FeedAndCut = [0x1D, 0x56, 0x42, 0x00];   // feed to cutter + partial cut
    private static readonly byte[] CutHere = [0x1D, 0x56, 0x01];            // partial cut, no feed

    /// <summary>
    /// Prints several stickers in one job. The gap between labels is reproduced in the
    /// raster, so consecutive labels stay aligned on a die-cut roll even though the
    /// printer has no gap sensor. EachLabel cuts every gap as it reaches the blade;
    /// that only works once the head-to-blade distance is known, otherwise it falls
    /// back to one cut at the end.
    /// </summary>
    public static byte[] BuildJob(IReadOnlyList<SKBitmap> stickers, LabelSpec spec, CutMode mode,
        double? cutterOffsetMm, double dotsPerMm, double topOffsetMm = 0)
    {
        var ms = new MemoryStream();
        ms.Write(Init);
        if (stickers.Count == 0) return ms.ToArray();

        int bytesPerRow = spec.RasterWidthDots / 8;
        int d = (int)Math.Round(topOffsetMm * dotsPerMm);   // signed: label top relative to the head
        int offset = (int)Math.Round((cutterOffsetMm ?? 0) * dotsPerMm);
        if (mode == CutMode.EachLabel && offset <= 0) mode = CutMode.EndOfJob;

        int pitch = spec.PitchDots;
        int totalRows = Math.Max(0, (stickers.Count - 1) * pitch + d + spec.HeightDots + spec.GapDots);
        var rows = new List<byte[]>(totalRows);
        for (int i = 0; i < totalRows; i++) rows.Add(new byte[bytesPerRow]);

        for (int k = 0; k < stickers.Count; k++)
        {
            int top = k * pitch + d;
            var labelRows = Rows(stickers[k]);
            for (int y = 0; y < labelRows.Count; y++)
            {
                int r = top + y;
                if (r >= 0 && r < rows.Count) rows[r] = labelRows[y];
            }
        }

        if (mode == CutMode.EachLabel)
        {
            int gapCentre = spec.HeightDots + spec.GapDots / 2;
            var cuts = new List<int>(stickers.Count);
            for (int k = 0; k < stickers.Count; k++)
                cuts.Add(Math.Max(0, k * pitch + d + gapCentre + offset));
            while (rows.Count < cuts[^1]) rows.Add(new byte[bytesPerRow]);

            int pos = 0;
            foreach (var cut in cuts)
            {
                if (cut <= pos) continue;
                WriteRaster(ms, rows, pos, cut, bytesPerRow);
                ms.Write(CutHere);
                pos = cut;
            }
            return ms.ToArray();
        }

        WriteRaster(ms, rows, 0, rows.Count, bytesPerRow);
        if (mode == CutMode.EndOfJob) ms.Write(FeedAndCut);
        else
        {
            // tear, never cut: bring the gap after the last label to the tear bar (about 15 mm until measured)
            int bar = offset > 0 ? offset : (int)Math.Round(15 * dotsPerMm);
            ClassicSticker.FeedTo(ms, bar - spec.GapDots / 2);
        }
        return ms.ToArray();
    }

    /// <summary>
    /// Ruler for measuring the head-to-blade distance and checking horizontal placement.
    /// The vertical labels are mm from the first printed row; the cut lands at the blade,
    /// so the mm number next to the cut is that distance.
    /// </summary>
    public static byte[] CalibrationJob(LabelSpec spec, double dotsPerMm)
    {
        var ms = new MemoryStream();
        ms.Write(Init);

        int width = spec.RasterWidthDots;
        int height = spec.HeightDots;
        int bytesPerRow = width / 8;
        int extra = Math.Max(1, (int)Math.Round(10 * dotsPerMm));
        int totalH = height + extra;

        using var bmp = new SKBitmap(width, totalH);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColors.White);
            using var black = new SKPaint { Color = SKColors.Black, IsAntialias = false };
            var font = new SKFont(SKTypeface.FromFamilyName("Arial", SKFontStyle.Bold), Math.Max(10, (int)Math.Round(dotsPerMm * 2.2)));

            int left = spec.ContentLeft, right = spec.ContentRight;
            int top = spec.SideMarginDots, bottom = height - spec.SideMarginDots;

            // row 0 is where the print head sits: line up the label's top edge with this
            canvas.DrawRect(left, 0, right - left, 3, black);
            canvas.DrawText("0 = head", left + 4, 16, SKTextAlign.Left, font, black);

            canvas.DrawRect(left, top, right - left, 2, black);
            canvas.DrawRect(left, bottom - 2, right - left, 2, black);
            canvas.DrawRect(left, top, 2, bottom - top, black);
            canvas.DrawRect(right - 2, top, 2, bottom - top, black);

            int tick = Math.Max(1, (int)Math.Round(dotsPerMm));
            for (int mm = 1; mm * dotsPerMm < totalH; mm++)
            {
                int y = (int)Math.Round(mm * dotsPerMm);
                int len = mm % 5 == 0 ? tick * 6 : tick * 2;
                canvas.DrawRect(left + 4, y, len, 1, black);
                if (mm % 5 == 0)
                    canvas.DrawText($"{mm}", left + 4 + len + 4, y + 8, SKTextAlign.Left, font, black);
            }

            for (int mm = 1; mm * dotsPerMm < width; mm++)
            {
                int x = (int)Math.Round(mm * dotsPerMm);
                int len = mm % 5 == 0 ? tick * 6 : tick * 2;
                canvas.DrawRect(x, top + 4, 1, len, black);
            }

            canvas.DrawText("cut = mm at blade", left + 6, totalH - 6, SKTextAlign.Left, font, black);
        }

        WriteRaster(ms, Rows(bmp), 0, bmp.Height, bytesPerRow);
        ms.Write(CutHere);
        ms.Write(FeedAndCut);
        return ms.ToArray();
    }

    public static byte[] FeedJob(double mm, double dotsPerMm)
    {
        var ms = new MemoryStream();
        ms.Write(Init);
        int dots = Math.Max(0, (int)Math.Round(mm * dotsPerMm));
        while (dots > 0)
        {
            int n = Math.Min(255, dots);
            ms.Write([0x1B, 0x4A, (byte)n]);   // ESC J n: print and feed n vertical motion units
            dots -= n;
        }
        return ms.ToArray();
    }

    public static byte[] CutJob()
    {
        var ms = new MemoryStream();
        ms.Write(Init);
        ms.Write(CutHere);
        return ms.ToArray();
    }

    /// <summary>ESC K n: print and reverse feed. Only works if the firmware implements it.</summary>
    public static byte[] ReverseFeedJob(double mm, double dotsPerMm)
    {
        var ms = new MemoryStream();
        ms.Write(Init);
        int dots = Math.Max(0, (int)Math.Round(mm * dotsPerMm));
        while (dots > 0)
        {
            int n = Math.Min(255, dots);
            ms.Write([0x1B, 0x4B, (byte)n]);
            dots -= n;
        }
        return ms.ToArray();
    }

    private static List<byte[]> Rows(SKBitmap bmp)
    {
        int bytesPerRow = (bmp.Width + 7) / 8;
        var rows = new List<byte[]>(bmp.Height);
        for (int y = 0; y < bmp.Height; y++)
        {
            var row = new byte[bytesPerRow];
            for (int x = 0; x < bmp.Width; x++)
            {
                var c = bmp.GetPixel(x, y);
                if (c.Red + c.Green + c.Blue < 384) row[x / 8] |= (byte)(0x80 >> (x % 8));
            }
            rows.Add(row);
        }
        return rows;
    }

    /// <summary>GS v 0 raster, in chunks so the printer's buffer is not overrun.</summary>
    private static void WriteRaster(Stream ms, List<byte[]> rows, int from, int to, int bytesPerRow)
    {
        const int chunk = 256;
        for (int start = from; start < to; start += chunk)
        {
            int h = Math.Min(chunk, to - start);
            ms.Write([0x1D, 0x76, 0x30, 0, (byte)(bytesPerRow % 256), (byte)(bytesPerRow / 256), (byte)(h % 256), (byte)(h / 256)]);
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
