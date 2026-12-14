using System;
using System.IO;
using System.IO.Compression;
using System.Drawing;
using System.Drawing.Imaging;
using System.Text;

public static class GapScan {
  public static string Analyze(string zipPath, string entryName, int tol) {
    var sb = new StringBuilder();
    using (var z = ZipFile.OpenRead(zipPath)) {
      var e = z.GetEntry(entryName);
      if (e == null) { return "entry not found: " + entryName; }
      using (var ms = new MemoryStream()) {
        e.Open().CopyTo(ms);
        ms.Position = 0;
        using (var img = Image.FromStream(ms)) {
          int w = img.Width;
          int h = img.Height;
          using (var bd = new Bitmap(w, h, PixelFormat.Format24bppRgb)) {
            using (var g = Graphics.FromImage(bd)) { g.DrawImage(img, 0, 0, w, h); }
            var data = bd.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            int stride = data.Stride;
            byte[] px = new byte[stride * h];
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, px, 0, px.Length);
            bd.UnlockBits(data);

            bool[] uni = new bool[h];
            for (int y = 0; y < h; y++) {
              int rmin = 255, rmax = 0, gmin = 255, gmax = 0, bmin = 255, bmax = 0;
              int off = y * stride;
              for (int x = 0; x < w; x++) {
                byte b = px[off + x * 3 + 0];
                byte g = px[off + x * 3 + 1];
                byte r = px[off + x * 3 + 2];
                if (r < rmin) { rmin = r; }
                if (r > rmax) { rmax = r; }
                if (g < gmin) { gmin = g; }
                if (g > gmax) { gmax = g; }
                if (b < bmin) { bmin = b; }
                if (b > bmax) { bmax = b; }
              }
              uni[y] = (rmax - rmin <= tol) && (gmax - gmin <= tol) && (bmax - bmin <= tol);
            }

            int runStart = -1;
            int gaps = 0;
            for (int y = 0; y <= h; y++) {
              bool u = (y < h) && uni[y];
              if (u && runStart < 0) { runStart = y; }
              else if (!u && runStart >= 0) {
                int len = y - runStart;
                if (len >= 5) {
                  gaps++;
                  byte cb = px[runStart * stride + 0];
                  byte cg = px[runStart * stride + 1];
                  byte cr = px[runStart * stride + 2];
                  sb.AppendLine("    gap: y=" + runStart + ".." + (y - 1) + " len=" + len + " color=rgb(" + cr + "," + cg + "," + cb + ")");
                }
                runStart = -1;
              }
            }
            int uniCount = 0;
            for (int y = 0; y < h; y++) { if (uni[y]) { uniCount++; } }
            return entryName + " " + w + "x" + h + " tol=" + tol + " uniformRows=" + uniCount + "/" + h + " gaps(>=5px)=" + gaps + Environment.NewLine + sb.ToString();
          }
        }
      }
    }
  }

  public static string AnalyzeChapter(string zipPath, int tol) {
    var sb = new StringBuilder();
    int totalImgs = 0, withGaps = 0, totalGaps = 0, blackGaps = 0, whiteGaps = 0;
    using (var z = ZipFile.OpenRead(zipPath)) {
      foreach (var e in z.Entries) {
        var n = e.FullName.ToLowerInvariant();
        if (!(n.EndsWith(".jpg") || n.EndsWith(".jpeg") || n.EndsWith(".png"))) { continue; }
        string r = Analyze(zipPath, e.FullName, tol);
        var m = System.Text.RegularExpressions.Regex.Match(r, @"gaps\(>=5px\)=(\d+)");
        int g = m.Success ? int.Parse(m.Groups[1].Value) : 0;
        totalImgs++;
        if (g > 0) { withGaps++; totalGaps += g; }
        bool hasBlack = System.Text.RegularExpressions.Regex.IsMatch(r, @"gap: y=\d+\.\.\d+ len=\d+ color=rgb\([12]?\d,[12]?\d,[12]?\d\)");
        bool hasWhite = System.Text.RegularExpressions.Regex.IsMatch(r, @"color=rgb\(2[3-9]\d,2[3-9]\d,2[3-9]\d\)");
        if (g > 0) { if (hasBlack) { blackGaps++; } else if (hasWhite) { whiteGaps++; } }
        sb.AppendLine(e.FullName + " gaps=" + g + (hasBlack ? " (black)" : (hasWhite ? " (white)" : "")));
      }
    }
    string head = "=== " + zipPath + " tol=" + tol + " ===" + Environment.NewLine
      + "images=" + totalImgs + " withGaps=" + withGaps + " noGaps=" + (totalImgs - withGaps)
      + " totalGapCount=" + totalGaps + " avgGapsPerImg=" + (totalImgs > 0 ? (1.0 * totalGaps / totalImgs).ToString("F1") : "0")
      + " imagesWithBlackGaps=" + blackGaps + " imagesWithWhiteGaps=" + whiteGaps + Environment.NewLine;
    return head + sb.ToString();
  }
}
