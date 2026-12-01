using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CaptnzBoard.Data;

namespace CaptnzBoard.Services;

public sealed record ChemStencilInfo(string Id, string Label, string Category, double Width, double Height);

public static class ChemistryService
{
    public static readonly (string Label, string Ascii)[] ReactionConditions =
    [
        ("Δ", "Δ"),
        ("hν", "hν"),
        ("cat.", "cat."),
        ("H⁺ / H₂O", "H+ / H2O"),
        ("conc. H₂SO₄", "conc. H2SO4"),
        ("NaOH", "NaOH"),
    ];

    public static readonly IReadOnlyList<ChemStencilInfo> Stencils =
    [
        // Organic Rings & Bonds
        new("benzene-kekule", "Benzene (Kekulé)", "organic", 150, 150),
        new("benzene-ring", "Benzene (Ring)", "organic", 150, 150),
        new("cyclohexane", "Cyclohexane", "organic", 150, 150),
        new("chair", "Chair Conf.", "organic", 170, 120),
        new("boat", "Boat Conf.", "organic", 170, 120),
        new("cyclopentane", "Cyclopentane", "organic", 140, 140),
        new("cyclobutane", "Cyclobutane", "organic", 130, 130),
        new("cyclopropane", "Cyclopropane", "organic", 130, 120),
        new("wedge-bond", "Wedge Bond", "organic", 140, 70),
        new("dash-bond", "Dash Bond", "organic", 140, 70),
        new("zigzag-chain", "Carbon Chain", "organic", 220, 90),

        // Reaction Arrows
        new("arrow-forward", "Forward (→)", "arrows", 180, 64),
        new("arrow-equilibrium", "Equilibrium (⇌)", "arrows", 180, 68),
        new("arrow-resonance", "Resonance (↔)", "arrows", 180, 64),
        new("arrow-curly", "e⁻ Push (↷)", "arrows", 150, 110),

        // Lab Apparatus
        new("beaker", "Beaker", "lab", 150, 180),
        new("conical-flask", "Conical Flask", "lab", 160, 190),
        new("round-flask", "Round Flask", "lab", 150, 190),
        new("test-tube", "Test Tube", "lab", 90, 200),
        new("burette", "Burette", "lab", 96, 240),
        new("sep-funnel", "Sep. Funnel", "lab", 140, 230),

        // VSEPR & Orbitals
        new("vsepr-linear", "Linear 180°", "vsepr", 180, 76),
        new("vsepr-trigonal", "Trigonal 120°", "vsepr", 160, 150),
        new("vsepr-tetrahedral", "Tetrahedral", "vsepr", 170, 160),
        new("vsepr-octahedral", "Octahedral", "vsepr", 170, 170),
        new("orbital-s", "s Orbital", "vsepr", 120, 120),
        new("orbital-p", "p Orbital", "vsepr", 140, 110),
        new("orbital-d", "d Orbital", "vsepr", 130, 130),
    ];

    public enum RunKind { Normal, Sub, Sup, Arrow }
    public sealed record FormulaRun(RunKind Kind, string Text);

    public static List<FormulaRun> ParseFormula(string raw)
    {
        var input = (raw ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(input)) return [];

        string normalized = input
            .Replace("<-->", " ↔ ")
            .Replace("<=>", " ⇌ ")
            .Replace("<->", " ⇌ ")
            .Replace("->", " → ");

        var tokens = Regex.Split(normalized, @"(\s+)");
        var runs = new List<FormulaRun>();

        foreach (var tok in tokens)
        {
            if (string.IsNullOrEmpty(tok)) continue;
            if (string.IsNullOrWhiteSpace(tok))
            {
                runs.Add(new(RunKind.Normal, " "));
                continue;
            }
            if (tok is "→" or "⇌" or "↔")
            {
                runs.Add(new(RunKind.Arrow, tok));
                continue;
            }

            int i = 0;
            var leadMatch = Regex.Match(tok, @"^(\d+)(?=[A-Za-z(\[])");
            if (leadMatch.Success)
            {
                runs.Add(new(RunKind.Normal, leadMatch.Groups[1].Value));
                i = leadMatch.Groups[1].Length;
            }

            while (i < tok.Length)
            {
                char ch = tok[i];
                string rest = tok[i..];

                if (ch == '^')
                {
                    var supM = Regex.Match(tok[(i + 1)..], @"^([0-9]*[+-]|[+-]|[0-9]+)");
                    if (supM.Success)
                    {
                        runs.Add(new(RunKind.Sup, supM.Groups[1].Value));
                        i += 1 + supM.Groups[1].Length;
                        continue;
                    }
                }

                var chargeDigitsM = Regex.Match(rest, @"^(\d+[+-])$");
                if (chargeDigitsM.Success && i > 0)
                {
                    runs.Add(new(RunKind.Sup, chargeDigitsM.Groups[1].Value));
                    i += chargeDigitsM.Groups[1].Length;
                    continue;
                }

                if ((ch == '+' || ch == '-') && i == tok.Length - 1 && i > 0 &&
                    (char.IsLetterOrDigit(tok[i - 1]) || tok[i - 1] == ')' || tok[i - 1] == ']'))
                {
                    runs.Add(new(RunKind.Sup, ch.ToString()));
                    i += 1;
                    continue;
                }

                if (char.IsDigit(ch) && i > 0 &&
                    (char.IsLetter(tok[i - 1]) || tok[i - 1] == ')' || tok[i - 1] == ']'))
                {
                    var subM = Regex.Match(rest, @"^(\d+)");
                    if (subM.Success)
                    {
                        runs.Add(new(RunKind.Sub, subM.Groups[1].Value));
                        i += subM.Groups[1].Length;
                        continue;
                    }
                }

                runs.Add(new(RunKind.Normal, ch.ToString()));
                i += 1;
            }
        }

        var merged = new List<FormulaRun>();
        foreach (var r in runs)
        {
            if (merged.Count > 0 && merged[^1].Kind == r.Kind)
                merged[^1] = merged[^1] with { Text = merged[^1].Text + r.Text };
            else
                merged.Add(r);
        }
        return merged;
    }

    public static string FormatFormulaUnicode(string raw)
    {
        var runs = ParseFormula(raw);
        if (runs.Count == 0) return string.Empty;
        var sb = new StringBuilder();
        foreach (var r in runs)
        {
            if (r.Kind == RunKind.Sub)
            {
                foreach (char c in r.Text)
                    sb.Append(c is >= '0' and <= '9' ? (char)('₀' + (c - '0')) : c);
            }
            else if (r.Kind == RunKind.Sup)
            {
                foreach (char c in r.Text)
                {
                    sb.Append(c switch
                    {
                        '0' => '⁰', '1' => '¹', '2' => '²', '3' => '³', '4' => '⁴',
                        '5' => '⁵', '6' => '⁶', '7' => '⁷', '8' => '⁸', '9' => '⁹',
                        '+' => '⁺', '-' => '⁻',
                        _ => c
                    });
                }
            }
            else
            {
                sb.Append(r.Text);
            }
        }
        return sb.ToString();
    }

    public static (byte[] PngBytes, double Width, double Height) RenderFormulaPng(string raw, Color textColor, bool isDarkBg)
    {
        var runs = ParseFormula(raw);
        if (runs.Count == 0) return ([], 0, 0);

        var typeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        var formattedRuns = new List<(FormattedText Ft, RunKind Kind)>();
        double totalWidth = 0;

        foreach (var r in runs)
        {
            double size = r.Kind is RunKind.Sub or RunKind.Sup ? 18 : 26;
            var ft = new FormattedText(
                r.Text,
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                typeface,
                size,
                new SolidColorBrush(textColor),
                1.0);
            formattedRuns.Add((ft, r.Kind));
            totalWidth += ft.WidthIncludingTrailingWhitespace;
        }

        double w = Math.Max(120, Math.Ceiling(totalWidth + 44));
        double h = 64;

        var bytes = RenderVisualToPng(w, h, dc =>
        {
            var pillFill = isDarkBg ? Color.FromArgb(140, 15, 23, 42) : Color.FromArgb(225, 255, 255, 255);
            var pillStroke = isDarkBg ? Color.FromArgb(65, 255, 255, 255) : Color.FromArgb(40, 15, 23, 42);
            dc.DrawRoundedRectangle(
                new SolidColorBrush(pillFill),
                new Pen(new SolidColorBrush(pillStroke), 1.5),
                new Rect(2, 2, w - 4, h - 4), 10, 10);

            double x = (w - totalWidth) / 2.0;
            foreach (var (ft, kind) in formattedRuns)
            {
                double y = kind switch
                {
                    RunKind.Sub => 26,
                    RunKind.Sup => 11,
                    _ => 16
                };
                dc.DrawText(ft, new Point(x, y));
                x += ft.WidthIncludingTrailingWhitespace;
            }
        });

        return (bytes, w, h);
    }

    public static (byte[] PngBytes, double Width, double Height) RenderElementBadgePng(PeriodicElement el)
    {
        const double w = 180;
        const double h = 200;
        var catColor = PeriodicTableData.Categories.TryGetValue(el.Category, out var cat)
            ? cat.Color
            : Color.FromRgb(59, 130, 246);

        var bytes = RenderVisualToPng(w, h, dc =>
        {
            var bgBrush = new SolidColorBrush(Color.FromRgb(15, 23, 42));
            var catBrush = new SolidColorBrush(catColor);
            var headerBrush = new SolidColorBrush(Color.FromArgb(46, catColor.R, catColor.G, catColor.B));

            dc.DrawRoundedRectangle(bgBrush, new Pen(catBrush, 5), new Rect(4, 4, 172, 192), 16, 16);
            dc.DrawRoundedRectangle(headerBrush, null, new Rect(10, 10, 160, 32), 8, 8);

            var uiFont = new FontFamily("Segoe UI");
            var monoFont = new FontFamily("Consolas");

            var numFt = new FormattedText(el.Number.ToString(), CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(uiFont, FontStyles.Normal, FontWeights.ExtraBold, FontStretches.Normal), 18, catBrush, 1.0);
            dc.DrawText(numFt, new Point(18, 15));

            var massFt = new FormattedText(el.Mass, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(uiFont, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal), 14,
                new SolidColorBrush(Color.FromRgb(203, 213, 225)), 1.0);
            dc.DrawText(massFt, new Point(162 - massFt.Width, 17));

            var symFt = new FormattedText(el.Symbol, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(uiFont, FontStyles.Normal, FontWeights.ExtraBold, FontStretches.Normal), 58,
                new SolidColorBrush(Color.FromRgb(248, 250, 252)), 1.0);
            dc.DrawText(symFt, new Point((w - symFt.Width) / 2, 50));

            var nameFt = new FormattedText(el.Name, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(uiFont, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal), 16,
                new SolidColorBrush(Color.FromRgb(226, 232, 240)), 1.0);
            dc.DrawText(nameFt, new Point((w - nameFt.Width) / 2, 124));

            var cfgFt = new FormattedText(el.Config, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(monoFont, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal), 11.5,
                new SolidColorBrush(Color.FromRgb(148, 163, 184)), 1.0);
            dc.DrawText(cfgFt, new Point((w - cfgFt.Width) / 2, 158));
        });

        return (bytes, w, h);
    }

    public static (byte[] PngBytes, double Width, double Height) RenderStencilPng(string id, Color c)
    {
        var info = Stencils.FirstOrDefault(s => s.Id == id);
        if (info == null) return ([], 0, 0);

        var brush = new SolidColorBrush(c);
        var pen = new Pen(brush, 3.2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        var thinPen = new Pen(brush, 2.4) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        var dashedPen = new Pen(brush, 2.2) { DashStyle = DashStyles.Dash, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        var faintBrush = new SolidColorBrush(Color.FromArgb(45, c.R, c.G, c.B));
        var faintPen = new Pen(new SolidColorBrush(Color.FromArgb(115, c.R, c.G, c.B)), 1.3);

        var bytes = RenderVisualToPng(info.Width, info.Height, dc =>
        {
            switch (id)
            {
                case "benzene-kekule":
                    DrawPolygon(dc, null, pen, (75, 15), (127.5, 45), (127.5, 105), (75, 135), (22.5, 105), (22.5, 45));
                    dc.DrawLine(thinPen, new Point(75, 27.5), new Point(116.25, 51.25));
                    dc.DrawLine(thinPen, new Point(116.25, 98.75), new Point(75, 122.5));
                    dc.DrawLine(thinPen, new Point(33.75, 51.25), new Point(33.75, 98.75));
                    break;
                case "benzene-ring":
                    DrawPolygon(dc, null, pen, (75, 15), (127.5, 45), (127.5, 105), (75, 135), (22.5, 105), (22.5, 45));
                    dc.DrawEllipse(null, thinPen, new Point(75, 75), 30, 30);
                    break;
                case "cyclohexane":
                    DrawPolygon(dc, null, pen, (75, 15), (127.5, 45), (127.5, 105), (75, 135), (22.5, 105), (22.5, 45));
                    break;
                case "chair":
                    DrawPolyline(dc, pen, (17, 77), (58, 46), (112, 55), (153, 34), (116, 74), (63, 65), (17, 77));
                    break;
                case "boat":
                    DrawPolyline(dc, pen, (17, 41), (51, 82), (119, 82), (153, 41), (109, 60), (61, 60), (17, 41));
                    break;
                case "cyclopentane":
                    DrawPolygon(dc, null, pen, (70, 16), (121, 54), (101, 114), (39, 114), (19, 54));
                    break;
                case "cyclobutane":
                    dc.DrawRectangle(null, pen, new Rect(24, 24, 82, 82));
                    break;
                case "cyclopropane":
                    DrawPolygon(dc, null, pen, (65, 17), (110, 98), (20, 98));
                    break;
                case "wedge-bond":
                    DrawPolygon(dc, brush, null, (16, 35), (120, 18), (120, 52));
                    break;
                case "dash-bond":
                    for (int k = 0; k < 6; k++)
                    {
                        double x = 18 + k * 18;
                        double dy = 2 + k * 3;
                        dc.DrawLine(pen, new Point(x, 35 - dy), new Point(x, 35 + dy));
                    }
                    break;
                case "zigzag-chain":
                    DrawPolyline(dc, pen, (14, 62), (54, 26), (94, 62), (134, 26), (174, 62), (208, 28));
                    break;
                case "arrow-forward":
                    dc.DrawLine(pen, new Point(14, 32), new Point(160, 32));
                    DrawPolyline(dc, pen, (144, 18), (162, 32), (144, 46));
                    break;
                case "arrow-equilibrium":
                    DrawPolyline(dc, pen, (16, 26), (162, 26), (144, 14));
                    DrawPolyline(dc, pen, (162, 42), (16, 42), (34, 54));
                    break;
                case "arrow-resonance":
                    dc.DrawLine(pen, new Point(20, 32), new Point(160, 32));
                    DrawPolyline(dc, pen, (34, 18), (16, 32), (34, 46));
                    DrawPolyline(dc, pen, (146, 18), (164, 32), (146, 46));
                    break;
                case "arrow-curly":
                    DrawPath(dc, null, pen, "M 22,86 C 32,22 110,20 126,72");
                    DrawPolyline(dc, pen, (110, 64), (127, 76), (135, 57));
                    break;
                case "beaker":
                    DrawPath(dc, null, pen, "M 24,24 L 34,32 L 34,148 Q 34,160 46,160 L 108,160 Q 120,160 120,148 L 120,24");
                    dc.DrawLine(thinPen, new Point(34, 24), new Point(124, 24));
                    dc.DrawLine(thinPen, new Point(48, 62), new Point(68, 62));
                    dc.DrawLine(thinPen, new Point(48, 88), new Point(62, 88));
                    dc.DrawLine(thinPen, new Point(48, 114), new Point(68, 114));
                    dc.DrawLine(thinPen, new Point(48, 140), new Point(62, 140));
                    break;
                case "conical-flask":
                    DrawPath(dc, null, pen, "M 60,20 L 100,20 M 64,20 L 64,68 L 24,152 Q 20,164 34,164 L 126,164 Q 140,164 136,152 L 96,68 L 96,20");
                    dc.DrawLine(dashedPen, new Point(44, 126), new Point(116, 126));
                    break;
                case "round-flask":
                    dc.DrawLine(pen, new Point(56, 20), new Point(94, 20));
                    DrawPath(dc, null, pen, "M 62,20 L 62,72 A 48,48 0 1 0 88,72 L 88,20");
                    break;
                case "test-tube":
                    dc.DrawLine(pen, new Point(22, 22), new Point(68, 22));
                    DrawPath(dc, null, pen, "M 27,22 L 27,154 A 18,18 0 0 0 63,154 L 63,22");
                    dc.DrawLine(dashedPen, new Point(34, 96), new Point(56, 96));
                    break;
                case "burette":
                    dc.DrawLine(pen, new Point(32, 18), new Point(64, 18));
                    dc.DrawRectangle(null, pen, new Rect(38, 18, 20, 156));
                    for (int y = 48; y <= 152; y += 26)
                        dc.DrawLine(thinPen, new Point(38, y), new Point(y % 52 == 22 ? 52 : 48, y));
                    dc.DrawLine(pen, new Point(30, 188), new Point(66, 188));
                    dc.DrawEllipse(brush, null, new Point(48, 188), 6, 6);
                    DrawPath(dc, null, thinPen, "M 44,174 L 44,212 L 48,226 L 52,212 L 52,174");
                    break;
                case "sep-funnel":
                    DrawPath(dc, null, pen, "M 58,20 L 82,20 M 62,20 L 62,38 C 30,56 30,104 64,146 L 64,194 L 70,212 L 76,194 L 76,146 C 110,104 110,56 78,38 L 78,20");
                    dc.DrawLine(dashedPen, new Point(46, 96), new Point(94, 96));
                    dc.DrawLine(pen, new Point(52, 166), new Point(88, 166));
                    dc.DrawEllipse(brush, null, new Point(70, 166), 5, 5);
                    break;
                case "vsepr-linear":
                    dc.DrawLine(pen, new Point(34, 38), new Point(146, 38));
                    dc.DrawEllipse(brush, null, new Point(90, 38), 10, 10);
                    dc.DrawEllipse(null, thinPen, new Point(30, 38), 7, 7);
                    dc.DrawEllipse(null, thinPen, new Point(150, 38), 7, 7);
                    DrawLabel(dc, "180°", 90, 56, brush);
                    break;
                case "vsepr-trigonal":
                    dc.DrawLine(pen, new Point(80, 78), new Point(80, 24));
                    dc.DrawLine(pen, new Point(80, 78), new Point(32, 112));
                    dc.DrawLine(pen, new Point(80, 78), new Point(128, 112));
                    dc.DrawEllipse(brush, null, new Point(80, 78), 10, 10);
                    dc.DrawEllipse(null, thinPen, new Point(80, 20), 7, 7);
                    dc.DrawEllipse(null, thinPen, new Point(28, 116), 7, 7);
                    dc.DrawEllipse(null, thinPen, new Point(132, 116), 7, 7);
                    DrawLabel(dc, "120°", 80, 130, brush);
                    break;
                case "vsepr-tetrahedral":
                    dc.DrawLine(pen, new Point(85, 76), new Point(85, 22));
                    dc.DrawLine(pen, new Point(85, 76), new Point(32, 108));
                    DrawPolygon(dc, brush, null, (85, 76), (138, 104), (128, 118));
                    dc.DrawLine(dashedPen, new Point(85, 76), new Point(112, 132));
                    dc.DrawEllipse(brush, null, new Point(85, 76), 10, 10);
                    dc.DrawEllipse(null, thinPen, new Point(85, 18), 6.5, 6.5);
                    dc.DrawEllipse(null, thinPen, new Point(28, 112), 6.5, 6.5);
                    DrawLabel(dc, "109.5°", 85, 140, brush);
                    break;
                case "vsepr-octahedral":
                    dc.DrawLine(pen, new Point(85, 22), new Point(85, 144));
                    dc.DrawLine(pen, new Point(34, 62), new Point(136, 104));
                    dc.DrawLine(pen, new Point(136, 62), new Point(34, 104));
                    dc.DrawEllipse(brush, null, new Point(85, 83), 10, 10);
                    DrawLabel(dc, "90°", 85, 152, brush);
                    break;
                case "orbital-s":
                    dc.DrawLine(faintPen, new Point(14, 60), new Point(106, 60));
                    dc.DrawLine(faintPen, new Point(60, 14), new Point(60, 106));
                    dc.DrawEllipse(faintBrush, pen, new Point(60, 60), 32, 32);
                    break;
                case "orbital-p":
                    dc.DrawLine(faintPen, new Point(12, 55), new Point(128, 55));
                    dc.DrawLine(faintPen, new Point(70, 12), new Point(70, 98));
                    DrawPath(dc, faintBrush, thinPen, "M 70,55 C 46,25 18,28 18,55 C 18,82 46,85 70,55 Z");
                    DrawPath(dc, null, thinPen, "M 70,55 C 94,25 122,28 122,55 C 122,82 94,85 70,55 Z");
                    break;
                case "orbital-d":
                    dc.DrawLine(faintPen, new Point(12, 65), new Point(118, 65));
                    dc.DrawLine(faintPen, new Point(65, 12), new Point(65, 118));
                    DrawPath(dc, faintBrush, thinPen, "M 65,65 C 40,20 18,32 32,52 C 42,64 56,64 65,65 Z");
                    DrawPath(dc, faintBrush, thinPen, "M 65,65 C 90,110 112,98 98,78 C 88,66 74,66 65,65 Z");
                    DrawPath(dc, null, thinPen, "M 65,65 C 90,20 112,32 98,52 C 88,64 74,64 65,65 Z");
                    DrawPath(dc, null, thinPen, "M 65,65 C 40,110 18,98 32,78 C 42,66 56,66 65,65 Z");
                    break;
            }
        });

        return (bytes, info.Width, info.Height);
    }

    private static void DrawPolygon(DrawingContext dc, Brush? fill, Pen? pen, params (double X, double Y)[] pts)
    {
        if (pts.Length < 2) return;
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(new Point(pts[0].X, pts[0].Y), fill != null, true);
            for (int i = 1; i < pts.Length; i++)
                ctx.LineTo(new Point(pts[i].X, pts[i].Y), pen != null, false);
        }
        geo.Freeze();
        dc.DrawGeometry(fill, pen, geo);
    }

    private static void DrawPolyline(DrawingContext dc, Pen pen, params (double X, double Y)[] pts)
    {
        if (pts.Length < 2) return;
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(new Point(pts[0].X, pts[0].Y), false, false);
            for (int i = 1; i < pts.Length; i++)
                ctx.LineTo(new Point(pts[i].X, pts[i].Y), true, false);
        }
        geo.Freeze();
        dc.DrawGeometry(null, pen, geo);
    }

    private static void DrawPath(DrawingContext dc, Brush? fill, Pen? pen, string pathData)
    {
        var geo = Geometry.Parse(pathData);
        dc.DrawGeometry(fill, pen, geo);
    }

    private static void DrawLabel(DrawingContext dc, string text, double centerX, double topY, Brush brush)
    {
        var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
            11, brush, 1.0);
        dc.DrawText(ft, new Point(centerX - ft.Width / 2, topY));
    }

    private static byte[] RenderVisualToPng(double width, double height, Action<DrawingContext> drawAction)
    {
        const double scale = 2.0;
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(scale, scale));
            drawAction(dc);
        }
        var rtb = new RenderTargetBitmap((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale), 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }
}
