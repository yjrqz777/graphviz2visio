using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Graphviz2Visio.Core.Models;
using Graphviz2Visio.Core.Parsing;

namespace Graphviz2Visio.Core.Utils
{
    public sealed class PlainPanelSpec
    {
        public string PlainPath { get; set; }
        public string Title { get; set; }
        public int Level { get; set; } = 1;
    }

    /// <summary>
    /// Arranges multiple independent plain diagrams (L1..L4) onto a single large canvas plain file
    /// without cross-panel edges, placing each panel in its own column by level and stacking panels vertically.
    /// </summary>
    public static class PlainComposer
    {
        public const int MaxLevel = 4;

        private const double PanelPaddingX = 0.45;
        private const double PanelPaddingTop = 0.35;
        private const double PanelPaddingBottom = 0.35;
        private const double HeaderHeight = 0.42;
        private const double HeaderGap = 0.22;
        private const double ColumnGap = 0.85;
        private const double RowGap = 0.70;
        private const double MinPanelWidth = 2.60;

        public static GraphInfo Compose(IList<PlainPanelSpec> panels)
        {
            if (panels == null || panels.Count == 0)
                throw new ArgumentException("至少需要一个 plain 输入文件。", nameof(panels));

            var loaded = new List<LoadedPanel>();
            for (int index = 0; index < panels.Count; index++)
            {
                PlainPanelSpec spec = panels[index];
                if (spec == null || string.IsNullOrWhiteSpace(spec.PlainPath))
                    throw new ArgumentException("第 " + (index + 1) + " 个面板缺少 plain 路径。", nameof(panels));
                if (spec.Level < 1 || spec.Level > MaxLevel)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(panels),
                        "层级必须在 1 到 " + MaxLevel + " 之间，当前为: " + spec.Level);
                }

                GraphInfo graph = PlainParser.Parse(spec.PlainPath);
                string title = string.IsNullOrWhiteSpace(spec.Title)
                    ? Path.GetFileNameWithoutExtension(spec.PlainPath)
                    : spec.Title.Trim();

                Bounds contentBounds = MeasureGraph(graph);
                double contentWidth = Math.Max(0.8, contentBounds.Width);
                double contentHeight = Math.Max(0.6, contentBounds.Height);
                double panelWidth = Math.Max(MinPanelWidth, contentWidth + PanelPaddingX * 2.0);
                double panelHeight = PanelPaddingTop + HeaderHeight + HeaderGap + contentHeight + PanelPaddingBottom;

                loaded.Add(new LoadedPanel
                {
                    Index = index,
                    Spec = spec,
                    Title = title,
                    Graph = graph,
                    ContentBounds = contentBounds,
                    ContentWidth = contentWidth,
                    ContentHeight = contentHeight,
                    PanelWidth = panelWidth,
                    PanelHeight = panelHeight
                });
            }

            List<int> activeLevels = loaded
                .Select(item => item.Spec.Level)
                .Distinct()
                .OrderBy(level => level)
                .ToList();

            var columnWidths = new Dictionary<int, double>();
            var columnHeights = new Dictionary<int, double>();
            var columnPanels = new Dictionary<int, List<LoadedPanel>>();

            foreach (int level in activeLevels)
            {
                List<LoadedPanel> items = loaded.Where(item => item.Spec.Level == level).ToList();
                columnPanels[level] = items;
                double maxWidth = items.Max(item => item.PanelWidth);
                double totalHeight = items.Sum(item => item.PanelHeight) + RowGap * Math.Max(0, items.Count - 1);
                columnWidths[level] = maxWidth;
                columnHeights[level] = totalHeight;
            }

            double canvasHeight = columnHeights.Values.Max();
            double canvasWidth = activeLevels.Sum(level => columnWidths[level]) +
                                 ColumnGap * Math.Max(0, activeLevels.Count - 1);

            var composed = new GraphInfo
            {
                Scale = 1.0,
                Width = canvasWidth,
                Height = canvasHeight
            };

            double cursorX = 0.0;
            for (int colIndex = 0; colIndex < activeLevels.Count; colIndex++)
            {
                int level = activeLevels[colIndex];
                double colWidth = columnWidths[level];
                double cursorTopY = canvasHeight;

                foreach (LoadedPanel panel in columnPanels[level])
                {
                    double panelBottomY = cursorTopY - panel.PanelHeight;
                    double panelLeftX = cursorX;
                    double panelCenterX = panelLeftX + colWidth / 2.0;

                    LevelPalette palette = GetPalette(level);
                    string prefix = "p" + (panel.Index + 1).ToString(CultureInfo.InvariantCulture) + "_";

                    // Panel header bar placed cleanly above all flow nodes (no overlapping background box,
                    // so OrthogonalRouter and LayoutValidator never treat a container as an obstacle).
                    double headerCenterY = cursorTopY - PanelPaddingTop - HeaderHeight / 2.0;
                    composed.Nodes.Add(new NodeInfo
                    {
                        Id = prefix + "header",
                        Cx = panelCenterX,
                        Cy = headerCenterY,
                        W = colWidth,
                        H = HeaderHeight,
                        Label = FormatHeaderLabel(level, panel.Title),
                        Style = "filled,rounded",
                        Shape = "box",
                        Color = palette.HeaderBorder,
                        FillColor = palette.HeaderFill
                    });

                    // Place flow content horizontally centered under the header.
                    double contentTopY = cursorTopY - PanelPaddingTop - HeaderHeight - HeaderGap;
                    double contentBottomY = contentTopY - panel.ContentHeight;
                    double contentLeftX = panelLeftX + (colWidth - panel.ContentWidth) / 2.0;

                    double shiftX = contentLeftX - panel.ContentBounds.MinX;
                    double shiftY = contentBottomY - panel.ContentBounds.MinY;

                    var idMap = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (NodeInfo node in panel.Graph.Nodes)
                    {
                        string mappedId = prefix + node.Id;
                        idMap[node.Id] = mappedId;
                        composed.Nodes.Add(new NodeInfo
                        {
                            Id = mappedId,
                            Cx = node.Cx + shiftX,
                            Cy = node.Cy + shiftY,
                            W = node.W,
                            H = node.H,
                            Label = node.Label,
                            Style = node.Style,
                            Shape = node.Shape,
                            Color = node.Color,
                            FillColor = node.FillColor
                        });
                    }

                    foreach (EdgeInfo edge in panel.Graph.Edges)
                    {
                        string fromId;
                        string toId;
                        if (!idMap.TryGetValue(edge.From ?? string.Empty, out fromId))
                            fromId = prefix + (edge.From ?? string.Empty);
                        if (!idMap.TryGetValue(edge.To ?? string.Empty, out toId))
                            toId = prefix + (edge.To ?? string.Empty);

                        var shiftedEdge = new EdgeInfo
                        {
                            From = fromId,
                            To = toId,
                            Label = edge.Label,
                            LabelX = edge.LabelX + shiftX,
                            LabelY = edge.LabelY + shiftY,
                            Style = edge.Style,
                            Color = edge.Color
                        };

                        if (edge.Points != null)
                        {
                            foreach (Pt pt in edge.Points)
                                shiftedEdge.Points.Add(new Pt(pt.X + shiftX, pt.Y + shiftY));
                        }

                        composed.Edges.Add(shiftedEdge);
                    }

                    cursorTopY = panelBottomY - RowGap;
                }

                cursorX += colWidth + ColumnGap;
            }

            return composed;
        }

        public static void WritePlain(GraphInfo graph, string outputPath)
        {
            if (graph == null)
                throw new ArgumentNullException(nameof(graph));
            if (string.IsNullOrWhiteSpace(outputPath))
                throw new ArgumentException("输出路径不能为空。", nameof(outputPath));

            string fullPath = Path.GetFullPath(outputPath);
            string dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            var sb = new StringBuilder();
            sb.Append("graph ")
              .Append(Fmt(graph.Scale <= 0 ? 1.0 : graph.Scale)).Append(' ')
              .Append(Fmt(graph.Width)).Append(' ')
              .Append(Fmt(graph.Height)).AppendLine();

            foreach (NodeInfo node in graph.Nodes)
            {
                sb.Append("node ")
                  .Append(QuoteTokenIfNeeded(node.Id)).Append(' ')
                  .Append(Fmt(node.Cx)).Append(' ')
                  .Append(Fmt(node.Cy)).Append(' ')
                  .Append(Fmt(node.W)).Append(' ')
                  .Append(Fmt(node.H)).Append(' ')
                  .Append(QuoteString(EncodePlainText(node.Label ?? node.Id))).Append(' ')
                  .Append(QuoteTokenIfNeeded(string.IsNullOrWhiteSpace(node.Style) ? "filled" : node.Style)).Append(' ')
                  .Append(QuoteTokenIfNeeded(string.IsNullOrWhiteSpace(node.Shape) ? "box" : node.Shape)).Append(' ')
                  .Append(QuoteTokenIfNeeded(string.IsNullOrWhiteSpace(node.Color) ? "black" : node.Color)).Append(' ')
                  .Append(QuoteTokenIfNeeded(string.IsNullOrWhiteSpace(node.FillColor) ? "white" : node.FillColor))
                  .AppendLine();
            }

            foreach (EdgeInfo edge in graph.Edges)
            {
                int count = edge.Points == null ? 0 : edge.Points.Count;
                sb.Append("edge ")
                  .Append(QuoteTokenIfNeeded(edge.From)).Append(' ')
                  .Append(QuoteTokenIfNeeded(edge.To)).Append(' ')
                  .Append(count.ToString(CultureInfo.InvariantCulture));

                for (int i = 0; i < count; i++)
                {
                    sb.Append(' ').Append(Fmt(edge.Points[i].X))
                      .Append(' ').Append(Fmt(edge.Points[i].Y));
                }

                if (!string.IsNullOrWhiteSpace(edge.Label))
                {
                    sb.Append(' ').Append(QuoteString(EncodePlainText(edge.Label)))
                      .Append(' ').Append(Fmt(edge.LabelX))
                      .Append(' ').Append(Fmt(edge.LabelY));
                }

                sb.Append(' ').Append(QuoteTokenIfNeeded(string.IsNullOrWhiteSpace(edge.Style) ? "solid" : edge.Style))
                  .Append(' ').Append(QuoteTokenIfNeeded(string.IsNullOrWhiteSpace(edge.Color) ? "black" : edge.Color))
                  .AppendLine();
            }

            sb.AppendLine("stop");
            File.WriteAllText(fullPath, sb.ToString(), new UTF8Encoding(false));
        }

        private static string FormatHeaderLabel(int level, string title)
        {
            string tag = "[L" + level.ToString(CultureInfo.InvariantCulture) + "]";
            if (title.StartsWith("[L", StringComparison.OrdinalIgnoreCase) ||
                title.StartsWith("【L", StringComparison.OrdinalIgnoreCase))
            {
                return title;
            }

            return tag + " " + title;
        }

        private static Bounds MeasureGraph(GraphInfo graph)
        {
            double minX = double.PositiveInfinity;
            double minY = double.PositiveInfinity;
            double maxX = double.NegativeInfinity;
            double maxY = double.NegativeInfinity;

            foreach (NodeInfo node in graph.Nodes)
            {
                minX = Math.Min(minX, node.Cx - node.W / 2.0);
                minY = Math.Min(minY, node.Cy - node.H / 2.0);
                maxX = Math.Max(maxX, node.Cx + node.W / 2.0);
                maxY = Math.Max(maxY, node.Cy + node.H / 2.0);
            }

            foreach (EdgeInfo edge in graph.Edges)
            {
                if (edge.Points == null)
                    continue;
                foreach (Pt pt in edge.Points)
                {
                    minX = Math.Min(minX, pt.X);
                    minY = Math.Min(minY, pt.Y);
                    maxX = Math.Max(maxX, pt.X);
                    maxY = Math.Max(maxY, pt.Y);
                }
            }

            if (double.IsInfinity(minX))
                return new Bounds { MinX = 0, MinY = 0, MaxX = 1, MaxY = 1 };

            return new Bounds
            {
                MinX = minX,
                MinY = minY,
                MaxX = maxX,
                MaxY = maxY
            };
        }

        private static LevelPalette GetPalette(int level)
        {
            switch (level)
            {
                case 1:
                    return new LevelPalette("#C7DFF7", "#2F5E8E");
                case 2:
                    return new LevelPalette("#CBEAD6", "#2E6F49");
                case 3:
                    return new LevelPalette("#FBE5B0", "#8F6314");
                default:
                    return new LevelPalette("#E8D6F0", "#6B4380");
            }
        }

        private static string EncodePlainText(string text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            return text
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\r\n", "\\n")
                .Replace("\n", "\\n")
                .Replace("\r", "\\n");
        }

        private static string QuoteString(string value)
        {
            return "\"" + (value ?? string.Empty) + "\"";
        }

        private static string QuoteTokenIfNeeded(string token)
        {
            if (string.IsNullOrEmpty(token))
                return "\"\"";

            foreach (char ch in token)
            {
                if (char.IsWhiteSpace(ch) || ch == '"')
                    return QuoteString(EncodePlainText(token));
            }
            return token;
        }

        private static string Fmt(double value)
        {
            return value.ToString("0.####", CultureInfo.InvariantCulture);
        }

        private sealed class LoadedPanel
        {
            public int Index { get; set; }
            public PlainPanelSpec Spec { get; set; }
            public string Title { get; set; }
            public GraphInfo Graph { get; set; }
            public Bounds ContentBounds { get; set; }
            public double ContentWidth { get; set; }
            public double ContentHeight { get; set; }
            public double PanelWidth { get; set; }
            public double PanelHeight { get; set; }
        }

        private struct Bounds
        {
            public double MinX;
            public double MinY;
            public double MaxX;
            public double MaxY;
            public double Width => MaxX - MinX;
            public double Height => MaxY - MinY;
        }

        private readonly struct LevelPalette
        {
            public readonly string HeaderFill;
            public readonly string HeaderBorder;

            public LevelPalette(string headerFill, string headerBorder)
            {
                HeaderFill = headerFill;
                HeaderBorder = headerBorder;
            }
        }
    }
}
