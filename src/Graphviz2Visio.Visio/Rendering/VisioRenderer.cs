using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Graphviz2Visio.Core.Models;
using Graphviz2Visio.Core.Parsing;
using Graphviz2Visio.Core.Utils;
using Graphviz2Visio.Core.Validation;
using Graphviz2Visio.Vsdx.Validation;

namespace Graphviz2Visio.Vsdx.Rendering
{
    public static partial class VsdxXmlRenderer
    {
        private const string TemplateResourceName =
            "Graphviz2Visio.Vsdx.Templates.base-easy.vsdx";

        private const string ConnectorMasterEntryResourceName =
            "Graphviz2Visio.Vsdx.Templates.connector-master.xml";

        private const string ConnectorMasterContentsResourceName =
            "Graphviz2Visio.Vsdx.Templates.connector-master-contents.xml";

        private const string MasterRelationshipType =
            "http://schemas.microsoft.com/visio/2010/relationships/master";

        private const string MastersRelationshipType =
            "http://schemas.microsoft.com/visio/2010/relationships/masters";

        private const string PageRelationshipType =
            "http://schemas.microsoft.com/visio/2010/relationships/page";

        private static readonly XNamespace RelationshipNamespace =
            "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

        private static readonly XNamespace PackageRelationshipNamespace =
            "http://schemas.openxmlformats.org/package/2006/relationships";

        private static readonly XNamespace ContentTypeNamespace =
            "http://schemas.openxmlformats.org/package/2006/content-types";

        public static void RenderPlainToVsdx(
            string plainPath,
            string outputVsdxPath)
        {
            RenderPlainFilesToVsdx(
                new[] { plainPath },
                outputVsdxPath,
                null);
        }

        public static void RenderPlainFilesToVsdx(
            IEnumerable<string> plainPaths,
            string outputVsdxPath,
            IEnumerable<string> requestedPageNames)
        {
            RenderPlainFilesToVsdx(plainPaths, outputVsdxPath, requestedPageNames, null);
        }

        public static void RenderPlainFilesToVsdx(
            IEnumerable<string> plainPaths,
            string outputVsdxPath,
            IEnumerable<string> requestedPageNames,
            PageLinkManifest linkManifest)
        {
            if (plainPaths == null)
                throw new ArgumentNullException(nameof(plainPaths));
            if (string.IsNullOrWhiteSpace(outputVsdxPath))
                throw new ArgumentException("Output path cannot be empty.", nameof(outputVsdxPath));

            List<string> paths = plainPaths.ToList();
            if (paths.Count == 0)
                throw new ArgumentException("At least one Plain file is required.", nameof(plainPaths));

            var pageNames = requestedPageNames == null
                ? paths.Select(Path.GetFileNameWithoutExtension).ToList()
                : requestedPageNames.Select(value => value == null ? null : value.Trim()).ToList();

            if (pageNames.Count != paths.Count)
                throw new ArgumentException("One page name is required for every Plain file.", nameof(requestedPageNames));
            ValidatePageNames(pageNames);

            var validPages = new HashSet<string>(pageNames, StringComparer.OrdinalIgnoreCase);
            var canonicalPageNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in pageNames)
                canonicalPageNames[name] = name;

            if (linkManifest != null)
                ValidateLinkManifest(linkManifest, validPages);

            var pages = new List<PreparedPage>();
            for (int index = 0; index < paths.Count; index++)
            {
                if (!File.Exists(paths[index]))
                    throw new FileNotFoundException("Plain file not found.", paths[index]);

                GraphInfo graph = PlainParser.Parse(paths[index]);
                RoutedLayout routed = RoutingPipeline.Prepare(graph);
                if (!routed.Passed)
                {
                    string details = string.Join(
                        "; ",
                        routed.Validation.Issues.Take(5).Select(issue =>
                            issue.Code + ": " + issue.Message));
                    throw new InvalidOperationException(
                        "Orthogonal routing validation failed for page '" +
                        pageNames[index] + "': " + details);
                }

                string parentPage = ResolveParentPage(linkManifest, pageNames[index], canonicalPageNames);
                Dictionary<string, HyperlinkTarget> nodeLinks = ResolveNodeHyperlinks(
                    graph,
                    pageNames[index],
                    linkManifest,
                    canonicalPageNames);

                pages.Add(PreparePage(graph, routed.Routes, pageNames[index], nodeLinks, parentPage));
            }

            WritePackage(outputVsdxPath, pages);
        }

        private static void WritePackage(
            string outputVsdxPath,
            IList<PreparedPage> pages)
        {
            string fullOutputPath = Path.GetFullPath(outputVsdxPath);
            string outputDirectory = Path.GetDirectoryName(fullOutputPath);
            if (!string.IsNullOrWhiteSpace(outputDirectory))
                Directory.CreateDirectory(outputDirectory);

            string temporaryPath = Path.Combine(
                outputDirectory ?? Directory.GetCurrentDirectory(),
                "." + Path.GetFileName(fullOutputPath) + "." +
                Guid.NewGuid().ToString("N") + ".tmp");

            try
            {
                CopyEmbeddedTemplate(temporaryPath);
                using (ZipArchive archive = ZipFile.Open(temporaryPath, ZipArchiveMode.Update))
                    PopulatePackage(archive, pages);

                ValidationResult validation = VsdxPackageValidator.ValidateFile(
                    temporaryPath,
                    pages.Select(page => page.PageName).ToList(),
                    pages.Select(page => page.Graph.Edges.Count).ToList());
                if (!validation.Passed)
                {
                    string details = string.Join(
                        "; ",
                        validation.Issues.Take(8).Select(issue =>
                            issue.Code + ": " + issue.Message));
                    throw new InvalidDataException("Generated VSDX validation failed: " + details);
                }

                File.Move(temporaryPath, fullOutputPath, true);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
        }

        private static void CopyEmbeddedTemplate(string destinationPath)
        {
            Assembly assembly = typeof(VsdxXmlRenderer).Assembly;
            using Stream template = assembly.GetManifestResourceStream(TemplateResourceName);
            if (template == null)
            {
                throw new InvalidOperationException(
                    "Embedded VSDX template was not found: " + TemplateResourceName);
            }

            using FileStream destination = File.Create(destinationPath);
            template.CopyTo(destination);
        }

        private static void PopulatePackage(
            ZipArchive archive,
            IList<PreparedPage> pages)
        {
            XDocument originalPages = LoadXml(archive, "visio/pages/pages.xml");
            XNamespace visio = originalPages.Root.Name.Namespace;
            XElement templatePage = originalPages.Root.Elements(visio + "Page").FirstOrDefault();
            if (templatePage == null)
                throw new InvalidDataException("The VSDX template has no Page element.");

            foreach (ZipArchiveEntry entry in archive.Entries
                .Where(entry => Regex.IsMatch(
                    entry.FullName,
                    @"^visio/pages/page\d+\.xml$",
                    RegexOptions.CultureInvariant))
                .ToList())
            {
                entry.Delete();
            }

            foreach (ZipArchiveEntry entry in archive.Entries
                .Where(entry => Regex.IsMatch(
                    entry.FullName,
                    @"^visio/pages/_rels/page\d+\.xml\.rels$",
                    RegexOptions.CultureInvariant))
                .ToList())
            {
                entry.Delete();
            }

            var generatedPageDocuments = new List<XDocument>();
            for (int index = 0; index < pages.Count; index++)
            {
                generatedPageDocuments.Add(BuildPageDocument(pages[index], visio));
                ReplaceXml(
                    archive,
                    "visio/pages/page" + (index + 1).ToString(CultureInfo.InvariantCulture) + ".xml",
                    generatedPageDocuments[index]);
            }

            ReplaceXml(
                archive,
                "visio/pages/pages.xml",
                BuildPagesDocument(originalPages, templatePage, pages, visio));
            ReplaceXml(
                archive,
                "visio/pages/_rels/pages.xml.rels",
                BuildPagesRelationships(pages.Count));

            XDocument contentTypes = LoadXml(archive, "[Content_Types].xml");
            UpdateContentTypes(contentTypes, pages.Count);
            ReplaceXml(archive, "[Content_Types].xml", contentTypes);

            UpdateApplicationProperties(archive, pages);
            UpdateCoreProperties(archive);
            UpdateWindows(archive, pages[0]);
            AddConnectorMaster(archive);
        }

        private static XDocument BuildPagesDocument(
            XDocument original,
            XElement templatePage,
            IList<PreparedPage> pages,
            XNamespace visio)
        {
            XElement root = new XElement(original.Root);
            root.RemoveNodes();

            for (int index = 0; index < pages.Count; index++)
            {
                PreparedPage pageInfo = pages[index];
                XElement page = new XElement(templatePage);
                page.SetAttributeValue("ID", index.ToString(CultureInfo.InvariantCulture));
                page.SetAttributeValue("NameU", "Page-" + (index + 1).ToString(CultureInfo.InvariantCulture));
                page.SetAttributeValue("Name", pageInfo.PageName);
                page.SetAttributeValue("ViewScale", "-1");
                page.SetAttributeValue("ViewCenterX", Format(pageInfo.PageWidth / 2.0));
                page.SetAttributeValue("ViewCenterY", Format(pageInfo.PageHeight / 2.0));

                XElement pageSheet = page.Element(visio + "PageSheet");
                if (pageSheet == null)
                {
                    pageSheet = new XElement(visio + "PageSheet");
                    page.AddFirst(pageSheet);
                }
                SetCell(pageSheet, visio, "PageWidth", pageInfo.PageWidth);
                SetCell(pageSheet, visio, "PageHeight", pageInfo.PageHeight);
                SetCell(pageSheet, visio, "DrawingSizeType", 0);
                SetCell(pageSheet, visio, "DrawingResizeType", 0);

                page.Elements(visio + "Rel").Remove();
                page.Add(new XElement(
                    visio + "Rel",
                    new XAttribute(
                        RelationshipNamespace + "id",
                        "rId" + (index + 1).ToString(CultureInfo.InvariantCulture))));
                root.Add(page);
            }

            return new XDocument(original.Declaration, root);
        }

        private static XDocument BuildPagesRelationships(int pageCount)
        {
            var root = new XElement(PackageRelationshipNamespace + "Relationships");
            for (int index = 0; index < pageCount; index++)
            {
                root.Add(new XElement(
                    PackageRelationshipNamespace + "Relationship",
                    new XAttribute("Id", "rId" + (index + 1).ToString(CultureInfo.InvariantCulture)),
                    new XAttribute("Type", PageRelationshipType),
                    new XAttribute("Target", "page" + (index + 1).ToString(CultureInfo.InvariantCulture) + ".xml")));
            }
            return NewDocument(root);
        }

        private static XDocument BuildPageDocument(
            PreparedPage page,
            XNamespace visio)
        {
            var root = new XElement(
                visio + "PageContents",
                new XAttribute(XNamespace.Xml + "space", "preserve"));
            var shapes = new XElement(visio + "Shapes");
            root.Add(shapes);

            int edgeCount = page.Graph.Edges.Count;
            var connectionPoints = new Dictionary<EdgeInfo, int[]>();
            var nodePoints = new Dictionary<string, List<Pt>>();
            var acceptedRoutes = new List<IList<Pt>>();
            for (int index = 0; index < page.Graph.Nodes.Count; index++)
                nodePoints[page.Graph.Nodes[index].Id] = StandardConnectionPoints(page.Graph.Nodes[index]);

            var nodeShapeIds = new Dictionary<string, int>(StringComparer.Ordinal);
            int firstNodeShapeId = edgeCount + 1;
            for (int index = 0; index < page.Graph.Nodes.Count; index++)
            {
                nodeShapeIds[page.Graph.Nodes[index].Id] = firstNodeShapeId + index;
            }

            for (int index = 0; index < edgeCount; index++)
            {
                EdgeInfo edge = page.Graph.Edges[index];
                List<Pt> route = page.Routes[edge]
                    .Select(point => Offset(point, page.OffsetX, page.OffsetY))
                    .ToList();

                int fromShapeId;
                int toShapeId;
                if (!nodeShapeIds.TryGetValue(edge.From ?? string.Empty, out fromShapeId) ||
                    !nodeShapeIds.TryGetValue(edge.To ?? string.Empty, out toShapeId))
                {
                    throw new InvalidDataException(
                        "Edge endpoints must resolve to node shapes before VSDX edges are written: " +
                        edge.From + " -> " + edge.To);
                }

                NodeInfo fromNode = page.NodesById[edge.From ?? string.Empty];
                NodeInfo toNode = page.NodesById[edge.To ?? string.Empty];
                route = AlignRoute(route, fromNode, toNode, page.OffsetX, page.OffsetY);
                int beginPoint = ResolveConnectionPoint(
                    fromNode, route[0], page.OffsetX, page.OffsetY);
                int endPoint = ResolveConnectionPoint(
                    toNode, route[route.Count - 1], page.OffsetX, page.OffsetY);
                route = SnapRouteEndpoint(route, fromNode, beginPoint, page.OffsetX, page.OffsetY, true);
                route = SnapRouteEndpoint(route, toNode, endPoint, page.OffsetX, page.OffsetY, false);
                connectionPoints[edge] = new[] { beginPoint, endPoint };

                shapes.Add(BuildEdgeShape(
                    visio,
                    index + 1,
                    index + 1,
                    edge,
                    route,
                    fromShapeId,
                    toShapeId,
                    beginPoint,
                    endPoint));
            }

            for (int index = 0; index < page.Graph.Nodes.Count; index++)
            {
                NodeInfo node = page.Graph.Nodes[index];
                HyperlinkTarget hyperlink = null;
                if (page.NodeLinks != null)
                    page.NodeLinks.TryGetValue(node.Id, out hyperlink);

                shapes.Add(BuildNodeShape(
                    visio,
                    nodeShapeIds[node.Id],
                    index + 1,
                    node,
                    page.OffsetX,
                    page.OffsetY,
                    nodePoints[node.Id],
                    hyperlink));
            }

            if (!string.IsNullOrWhiteSpace(page.ParentPageName))
            {
                int backShapeId = firstNodeShapeId + page.Graph.Nodes.Count;
                shapes.Add(BuildBackNavShape(
                    visio,
                    backShapeId,
                    page.PageHeight,
                    page.ParentPageName));
            }

            var connects = new XElement(visio + "Connects");
            for (int index = 0; index < edgeCount; index++)
            {
                EdgeInfo edge = page.Graph.Edges[index];
                int edgeShapeId = index + 1;
                int fromShapeId = nodeShapeIds[edge.From ?? string.Empty];
                int toShapeId = nodeShapeIds[edge.To ?? string.Empty];

                int[] edgePoints = connectionPoints[edge];
                connects.Add(BuildConnect(visio, edgeShapeId, "BeginX", 9, fromShapeId, edgePoints[0]));
                connects.Add(BuildConnect(visio, edgeShapeId, "EndX", 12, toShapeId, edgePoints[1]));
            }
            root.Add(connects);

            return NewDocument(root);
        }

        private static XElement BuildConnect(
            XNamespace visio,
            int edgeShapeId,
            string edgeCell,
            int edgePart,
            int nodeShapeId,
            int connectionPoint)
        {
            return new XElement(
                visio + "Connect",
                new XAttribute("FromSheet", edgeShapeId),
                new XAttribute("FromCell", edgeCell),
                new XAttribute("FromPart", edgePart),
                new XAttribute("ToSheet", nodeShapeId),
                new XAttribute("ToCell", "Connections.X" + connectionPoint.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("ToPart", 99 + connectionPoint));
        }

        private static XElement BuildEdgeShape(
            XNamespace visio,
            int shapeId,
            int edgeIndex,
            EdgeInfo edge,
            IList<Pt> route,
            int fromShapeId,
            int toShapeId,
            int beginPoint,
            int endPoint)
        {
            if (route.Count < 2)
                throw new InvalidDataException("A routed edge must contain at least two points.");

            Pt begin = route[0];
            Pt end = route[route.Count - 1];
            string fromSheet = "Sheet." + fromShapeId.ToString(CultureInfo.InvariantCulture);
            string toSheet = "Sheet." + toShapeId.ToString(CultureInfo.InvariantCulture);
            string beginFormula = ConnectionPointFormula(fromSheet, beginPoint);
            string endFormula = ConnectionPointFormula(toSheet, endPoint);

            var shape = new XElement(
                visio + "Shape",
                new XAttribute("ID", shapeId),
                new XAttribute("NameU", "Edge_" + edgeIndex.ToString("D4", CultureInfo.InvariantCulture)),
                new XAttribute("Name", "Edge_" + edgeIndex.ToString("D4", CultureInfo.InvariantCulture)),
                new XAttribute("Type", "Shape"),
                new XAttribute("Master", "1"),
                new XAttribute("LineStyle", "8"),
                new XAttribute("FillStyle", "8"),
                new XAttribute("TextStyle", "8"));

            // Dynamic connector shape sheet: the begin and end points are driven by
            // Visio walking glue, the transform cells are guarded formulas of the
            // endpoints, and the trigger cells make Visio recalculate when a glued
            // node moves. This is the cell set Visio itself writes for a connector
            // created with the Connector tool.
            shape.Add(
                Cell(visio, "OneD", "1"),
                Cell(visio, "BeginX", beginFormula, begin.X),
                Cell(visio, "BeginY", beginFormula, begin.Y),
                Cell(visio, "EndX", endFormula, end.X),
                Cell(visio, "EndY", endFormula, end.Y),
                Cell(visio, "PinX", "GUARD((BeginX+EndX)/2)", (begin.X + end.X) / 2.0),
                Cell(visio, "PinY", "GUARD((BeginY+EndY)/2)", (begin.Y + end.Y) / 2.0),
                Cell(visio, "Width", "GUARD(EndX-BeginX)", end.X - begin.X),
                Cell(visio, "Height", "GUARD(EndY-BeginY)", end.Y - begin.Y),
                Cell(visio, "LocPinX", "GUARD(Width*0.5)", (end.X - begin.X) / 2.0),
                Cell(visio, "LocPinY", "GUARD(Height*0.5)", (end.Y - begin.Y) / 2.0),
                Cell(visio, "Angle", "GUARD(0 deg)", 0),
                Cell(visio, "FlipX", "GUARD(FALSE)", 0),
                Cell(visio, "FlipY", "GUARD(FALSE)", 0),
                Cell(visio, "BegTrigger", "_XFTRIGGER(" + fromSheet + "!EventXFMod)", 2),
                Cell(visio, "EndTrigger", "_XFTRIGGER(" + toSheet + "!EventXFMod)", 2),
                Cell(visio, "ObjType", "2"),
                Cell(visio, "GlueType", "2"),
                Cell(visio, "WalkPreference", "0"),
                Cell(visio, "ShapePlowCode", "0"),
                Cell(visio, "ConFixedCode", "0"),
                Cell(visio, "ShapeRouteStyle", "1"),
                Cell(visio, "NoAlignBox", "1"),
                Cell(visio, "LineWeight", 0.018, "IN"),
                Cell(visio, "BeginArrow", "0"),
                Cell(visio, "EndArrow", "4"),
                Cell(visio, "BeginArrowSize", "2"),
                Cell(visio, "EndArrowSize", "2"));

            if (string.Equals(edge.Style, "dashed", StringComparison.OrdinalIgnoreCase))
                shape.Add(Cell(visio, "LinePattern", "2"));

            {
                Pt textAnchor = FindTextAnchor(route);
                double textPinX = textAnchor.X - begin.X;
                double textPinY = textAnchor.Y - begin.Y;
                const double textWidth = 0.26;
                const double textHeight = 0.2;
                shape.Add(
                    Cell(visio, "TxtPinX", "SETATREF(Controls.TextPosition)", textPinX),
                    Cell(visio, "TxtPinY", "SETATREF(Controls.TextPosition.Y)", textPinY),
                    Cell(visio, "TxtLocPinX", "TxtWidth*0.5", textWidth / 2.0),
                    Cell(visio, "TxtLocPinY", "TxtHeight*0.5", textHeight / 2.0),
                    Cell(visio, "TxtAngle", "GUARD(0 deg)", 0),
                    Cell(visio, "TxtWidth", "MAX(TEXTWIDTH(TheText),5*Char.Size)", textWidth),
                    Cell(visio, "TxtHeight", "TEXTHEIGHT(TheText,TxtWidth)", textHeight),
                    Cell(visio, "VerticalAlign", "1"),
                    Cell(visio, "TextBkgnd", "RGB(255,255,255)+1", 16),
                    Cell(visio, "TextBkgndTrans", "0%"));
                shape.Add(new XElement(
                    visio + "Section",
                    new XAttribute("N", "Control"),
                    new XElement(
                        visio + "Row",
                        new XAttribute("N", "TextPosition"),
                        Cell(visio, "X", textPinX),
                        Cell(visio, "Y", textPinY))));
                shape.Add(TextFormatting(visio, 8.0));
                shape.Add(ParagraphFormatting(visio));
            }


            var geometry = new XElement(
                visio + "Section",
                new XAttribute("N", "Geometry"),
                new XAttribute("IX", "0"),
                Cell(visio, "NoFill", "1"),
                Cell(visio, "NoLine", "0"),
                Cell(visio, "NoShow", "0"));

            // Geometry is expressed in the connector local frame, whose origin sits on
            // the begin point and whose axes stay page aligned because Angle is guarded
            // to zero. The first and last vertices are formulas of the endpoints so the
            // visible line keeps touching both nodes even before Visio reroutes it.
            for (int index = 0; index < route.Count; index++)
            {
                bool isFirst = index == 0;
                bool isLast = index == route.Count - 1;
                double localX = route[index].X - begin.X;
                double localY = route[index].Y - begin.Y;

                var row = new XElement(
                    visio + "Row",
                    new XAttribute("T", isFirst ? "MoveTo" : "LineTo"),
                    new XAttribute("IX", index + 1));

                if (isFirst)
                    row.Add(Cell(visio, "X", "0", 0.0), Cell(visio, "Y", "0", 0.0));
                else if (isLast)
                    row.Add(
                        Cell(visio, "X", "Width", localX),
                        Cell(visio, "Y", "Height", localY));
                else
                    row.Add(Cell(visio, "X", localX), Cell(visio, "Y", localY));

                geometry.Add(row);
            }

            shape.Add(geometry);

            if (!string.IsNullOrWhiteSpace(edge.Label))
                shape.Add(new XElement(visio + "Text", NormalizeText(edge.Label.Trim())));

            return shape;
        }

        private static Pt FindTextAnchor(IList<Pt> route)
        {
            int bestIndex = 0;
            double bestLength = -1.0;
            for (int index = 0; index + 1 < route.Count; index++)
            {
                double dx = route[index + 1].X - route[index].X;
                double dy = route[index + 1].Y - route[index].Y;
                double length = Math.Sqrt(dx * dx + dy * dy);
                if (length > bestLength)
                {
                    bestLength = length;
                    bestIndex = index;
                }
            }

            return new Pt(
                (route[bestIndex].X + route[bestIndex + 1].X) / 2.0,
                (route[bestIndex].Y + route[bestIndex + 1].Y) / 2.0);
        }
        private static int ResolveConnectionPoint(
            NodeInfo node,
            Pt point,
            double offsetX,
            double offsetY)
        {
            double centerX = node.Cx + offsetX;
            double centerY = node.Cy + offsetY;
            double dx = point.X - centerX;
            double dy = point.Y - centerY;
            double halfWidth = Math.Max(node.W / 2.0, 0.000001);
            double halfHeight = Math.Max(node.H / 2.0, 0.000001);

            if (Math.Abs(dy) / halfHeight >= Math.Abs(dx) / halfWidth)
                return dy >= 0 ? 1 : 2;

            return dx >= 0 ? 4 : 3;
        }

        private static Pt PortPoint(
            NodeInfo node,
            int connectionPoint,
            double offsetX,
            double offsetY)
        {
            double centerX = node.Cx + offsetX;
            double centerY = node.Cy + offsetY;
            switch (connectionPoint)
            {
                case 1:
                    return new Pt(centerX, centerY + node.H / 2.0);
                case 2:
                    return new Pt(centerX, centerY - node.H / 2.0);
                case 3:
                    return new Pt(centerX - node.W / 2.0, centerY);
                default:
                    return new Pt(centerX + node.W / 2.0, centerY);
            }
        }

        private static bool IsVerticalPort(int connectionPoint)
        {
            return connectionPoint == 1 || connectionPoint == 2;
        }

        private static bool SharesAxis(Pt first, Pt second)
        {
            return Math.Abs(first.X - second.X) < 0.0001 || Math.Abs(first.Y - second.Y) < 0.0001;
        }

        private static List<Pt> SnapRouteEndpoint(
            List<Pt> route,
            NodeInfo node,
            int connectionPoint,
            double offsetX,
            double offsetY,
            bool atStart)
        {
            if (route.Count < 2)
                return route;

            Pt target = PortPoint(node, connectionPoint, offsetX, offsetY);
            var result = new List<Pt>(route);
            if (atStart)
            {
                Pt next = result[1];
                result[0] = target;
                if (!SharesAxis(target, next))
                {
                    result.Insert(1, IsVerticalPort(connectionPoint)
                        ? new Pt(target.X, next.Y)
                        : new Pt(next.X, target.Y));
                }
            }
            else
            {
                int last = result.Count - 1;
                Pt previous = result[last - 1];
                result[last] = target;
                if (!SharesAxis(previous, target))
                {
                    result.Insert(last, IsVerticalPort(connectionPoint)
                        ? new Pt(target.X, previous.Y)
                        : new Pt(previous.X, target.Y));
                }
            }

            return RemoveDuplicatePoints(result);
        }

        private static List<Pt> RemoveDuplicatePoints(List<Pt> route)
        {
            var result = new List<Pt> { route[0] };
            for (int index = 1; index < route.Count; index++)
            {
                Pt previous = result[result.Count - 1];
                Pt current = route[index];
                if (Math.Abs(previous.X - current.X) > 0.0001 || Math.Abs(previous.Y - current.Y) > 0.0001)
                    result.Add(current);
            }

            return result;
        }

        private static string ConnectionPointFormula(string nodeSheet, int connectionPoint)
        {
            string index = connectionPoint.ToString(CultureInfo.InvariantCulture);
            return "PAR(PNT(" + nodeSheet + "!Connections.X" + index + "," +
                nodeSheet + "!Connections.Y" + index + "))";
        }

        private static XElement ConnectionsSection(
            XNamespace visio,
            double width,
            double height,
            IList<Pt> connectionPointList)
        {
            var section = new XElement(
                visio + "Section",
                new XAttribute("N", "Connection"),
                ConnectionRow(visio, 1, "Width*0.5", width / 2.0, "Height", height),
                ConnectionRow(visio, 2, "Width*0.5", width / 2.0, "0", 0.0),
                ConnectionRow(visio, 3, "0", 0.0, "Height*0.5", height / 2.0),
                ConnectionRow(visio, 4, "Width", width, "Height*0.5", height / 2.0));

            for (int index = 4; index < connectionPointList.Count; index++)
            {
                Pt point = connectionPointList[index];
                section.Add(ConnectionRow(
                    visio,
                    index + 1,
                    Format(point.X),
                    point.X,
                    Format(point.Y),
                    point.Y));
            }

            return section;
        }

        private static List<Pt> StandardConnectionPoints(NodeInfo node)
        {
            double width = Math.Max(node.W, 0.000001);
            double height = Math.Max(node.H, 0.000001);
            return new List<Pt>
            {
                new Pt(width / 2.0, height),
                new Pt(width / 2.0, 0.0),
                new Pt(0.0, height / 2.0),
                new Pt(width, height / 2.0)
            };
        }

        private static int RegisterConnectionPoint(
            IDictionary<string, List<Pt>> nodePoints,
            NodeInfo node,
            Pt pagePoint,
            double offsetX,
            double offsetY)
        {
            double localX = pagePoint.X - (node.Cx + offsetX - node.W / 2.0);
            double localY = pagePoint.Y - (node.Cy + offsetY - node.H / 2.0);
            List<Pt> points = nodePoints[node.Id];
            for (int index = 0; index < points.Count; index++)
            {
                if (Math.Abs(points[index].X - localX) < 0.000001 &&
                    Math.Abs(points[index].Y - localY) < 0.000001)
                {
                    return index + 1;
                }
            }

            points.Add(new Pt(localX, localY));
            return points.Count;
        }

        private static bool OverlapsOtherRoutes(
            IList<Pt> candidate,
            IEnumerable<IList<Pt>> existingRoutes,
            IList<IList<Pt>> acceptedRoutes)
        {
            if (acceptedRoutes != null)
            {
                foreach (IList<Pt> other in acceptedRoutes)
                {
                    if (SegmentsOverlap(candidate, other))
                        return true;
                }
            }

            if (existingRoutes != null)
            {
                foreach (IList<Pt> other in existingRoutes)
                {
                    if (SegmentsOverlap(candidate, other))
                        return true;
                }
            }

            return false;
        }

        private static bool SegmentsOverlap(IList<Pt> left, IList<Pt> right)
        {
            const double tolerance = 0.05;
            for (int i = 0; i + 1 < left.Count; i++)
            {
                for (int j = 0; j + 1 < right.Count; j++)
                {
                    Pt a = left[i];
                    Pt b = left[i + 1];
                    Pt c = right[j];
                    Pt d = right[j + 1];

                    bool verticalA = Math.Abs(a.X - b.X) < 0.0001;
                    bool verticalB = Math.Abs(c.X - d.X) < 0.0001;
                    if (verticalA && verticalB && Math.Abs(a.X - c.X) < tolerance)
                    {
                        double aLow = Math.Min(a.Y, b.Y);
                        double aHigh = Math.Max(a.Y, b.Y);
                        double bLow = Math.Min(c.Y, d.Y);
                        double bHigh = Math.Max(c.Y, d.Y);
                        if (Math.Min(aHigh, bHigh) - Math.Max(aLow, bLow) > tolerance)
                            return true;
                    }

                    bool horizontalA = Math.Abs(a.Y - b.Y) < 0.0001;
                    bool horizontalB = Math.Abs(c.Y - d.Y) < 0.0001;
                    if (horizontalA && horizontalB && Math.Abs(a.Y - c.Y) < tolerance)
                    {
                        double aLow = Math.Min(a.X, b.X);
                        double aHigh = Math.Max(a.X, b.X);
                        double bLow = Math.Min(c.X, d.X);
                        double bHigh = Math.Max(c.X, d.X);
                        if (Math.Min(aHigh, bHigh) - Math.Max(aLow, bLow) > tolerance)
                            return true;
                    }
                }
            }

            return false;
        }
        private static List<Pt> OptimizeRoute(
            List<Pt> route,
            NodeInfo fromNode,
            NodeInfo toNode,
            IList<NodeInfo> nodes,
            double offsetX,
            double offsetY,
            IEnumerable<IList<Pt>> existingRoutes,
            IList<IList<Pt>> acceptedRoutes)
        {
            if (string.Equals(fromNode.Id, toNode.Id, StringComparison.Ordinal))
                return AlignRoute(route, fromNode, toNode, offsetX, offsetY);

            const double margin = 0.18;
            double fromLeft = fromNode.Cx + offsetX - fromNode.W / 2.0;
            double fromRight = fromNode.Cx + offsetX + fromNode.W / 2.0;
            double fromBottom = fromNode.Cy + offsetY - fromNode.H / 2.0;
            double fromTop = fromNode.Cy + offsetY + fromNode.H / 2.0;
            double toLeft = toNode.Cx + offsetX - toNode.W / 2.0;
            double toRight = toNode.Cx + offsetX + toNode.W / 2.0;
            double toBottom = toNode.Cy + offsetY - toNode.H / 2.0;
            double toTop = toNode.Cy + offsetY + toNode.H / 2.0;

            double overlapLeft = Math.Max(fromLeft, toLeft);
            double overlapRight = Math.Min(fromRight, toRight);
            bool verticalPreference =
                Math.Abs(toNode.Cy - fromNode.Cy) >= Math.Abs(toNode.Cx - fromNode.Cx);

            if (verticalPreference && overlapRight - overlapLeft > 0.05)
            {
                double corridorX = Math.Min(
                    Math.Max(toNode.Cx + offsetX, overlapLeft + margin),
                    overlapRight - margin);
                double startY = toNode.Cy < fromNode.Cy ? fromBottom : fromTop;
                double endY = toNode.Cy < fromNode.Cy ? toTop : toBottom;

                if (!IsCorridorBlocked(nodes, fromNode, toNode, corridorX, startY, endY, margin, offsetX, offsetY))
                {
                    var verticalCandidate = new List<Pt>
                    {
                        new Pt(corridorX, startY),
                        new Pt(corridorX, endY)
                    };
                    if (!OverlapsOtherRoutes(verticalCandidate, existingRoutes, acceptedRoutes))
                        return verticalCandidate;
                }
            }

            double overlapBottom = Math.Max(fromBottom, toBottom);
            double overlapTop = Math.Min(fromTop, toTop);
            if (!verticalPreference && overlapTop - overlapBottom > 0.05)
            {
                double corridorY = Math.Min(
                    Math.Max(toNode.Cy + offsetY, overlapBottom + margin),
                    overlapTop - margin);
                double startX = toNode.Cx < fromNode.Cx ? fromLeft : fromRight;
                double endX = toNode.Cx < fromNode.Cx ? toRight : toLeft;

                if (!IsHorizontalCorridorBlocked(nodes, fromNode, toNode, corridorY, startX, endX, margin, offsetX, offsetY))
                {
                    var horizontalCandidate = new List<Pt>
                    {
                        new Pt(startX, corridorY),
                        new Pt(endX, corridorY)
                    };
                    if (!OverlapsOtherRoutes(horizontalCandidate, existingRoutes, acceptedRoutes))
                        return horizontalCandidate;
                }
            }

            return AlignRoute(route, fromNode, toNode, offsetX, offsetY);
        }

        private static bool IsCorridorBlocked(
            IList<NodeInfo> nodes,
            NodeInfo fromNode,
            NodeInfo toNode,
            double corridorX,
            double startY,
            double endY,
            double margin,
            double offsetX,
            double offsetY)
        {
            double lowY = Math.Min(startY, endY);
            double highY = Math.Max(startY, endY);
            foreach (NodeInfo node in nodes)
            {
                if (string.Equals(node.Id, fromNode.Id, StringComparison.Ordinal) ||
                    string.Equals(node.Id, toNode.Id, StringComparison.Ordinal))
                {
                    continue;
                }

                double nodeLeft = node.Cx - node.W / 2.0;
                double nodeRight = node.Cx + node.W / 2.0;
                double nodeBottom = node.Cy - node.H / 2.0;
                double nodeTop = node.Cy + node.H / 2.0;
                if (corridorX > nodeLeft - margin && corridorX < nodeRight + margin &&
                    highY > nodeBottom - margin && lowY < nodeTop + margin)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsHorizontalCorridorBlocked(
            IList<NodeInfo> nodes,
            NodeInfo fromNode,
            NodeInfo toNode,
            double corridorY,
            double startX,
            double endX,
            double margin,
            double offsetX,
            double offsetY)
        {
            double lowX = Math.Min(startX, endX);
            double highX = Math.Max(startX, endX);
            foreach (NodeInfo node in nodes)
            {
                if (string.Equals(node.Id, fromNode.Id, StringComparison.Ordinal) ||
                    string.Equals(node.Id, toNode.Id, StringComparison.Ordinal))
                {
                    continue;
                }

                double nodeLeft = node.Cx - node.W / 2.0;
                double nodeRight = node.Cx + node.W / 2.0;
                double nodeBottom = node.Cy - node.H / 2.0;
                double nodeTop = node.Cy + node.H / 2.0;
                if (corridorY > nodeBottom - margin && corridorY < nodeTop + margin &&
                    highX > nodeLeft - margin && lowX < nodeRight + margin)
                {
                    return true;
                }
            }

            return false;
        }
        private static List<Pt> AlignRoute(
            List<Pt> route,
            NodeInfo fromNode,
            NodeInfo toNode,
            double offsetX,
            double offsetY)
        {
            var working = new List<Pt>(route);
            working = SnapEndpoint(working, fromNode, offsetX, offsetY, true);
            working = SnapEndpoint(working, toNode, offsetX, offsetY, false);
            return working;
        }

        private static List<Pt> SnapEndpoint(
            List<Pt> route,
            NodeInfo node,
            double offsetX,
            double offsetY,
            bool atStart)
        {
            if (route.Count < 3)
                return route;

            double left = node.Cx + offsetX - node.W / 2.0;
            double right = node.Cx + offsetX + node.W / 2.0;
            double bottom = node.Cy + offsetY - node.H / 2.0;
            double top = node.Cy + offsetY + node.H / 2.0;

            int last = atStart ? 0 : route.Count - 1;
            int middle = atStart ? 1 : route.Count - 2;
            int outer = atStart ? 2 : route.Count - 3;

            Pt endpoint = route[last];
            Pt corner = route[middle];
            Pt anchor = route[outer];

            double firstLength = Math.Abs(endpoint.X - corner.X) + Math.Abs(endpoint.Y - corner.Y);
            double secondLength = Math.Abs(corner.X - anchor.X) + Math.Abs(corner.Y - anchor.Y);
            if (firstLength > 0.5 || secondLength > 0.6)
                return route;

            bool onHorizontalSeam = Math.Abs(endpoint.Y - top) < 0.02 || Math.Abs(endpoint.Y - bottom) < 0.02;
            bool onVerticalSeam = Math.Abs(endpoint.X - left) < 0.02 || Math.Abs(endpoint.X - right) < 0.02;

            var result = new List<Pt>(route);
            if (onHorizontalSeam && Math.Abs(endpoint.X - corner.X) < 0.0001)
            {
                double seamY = Math.Abs(endpoint.Y - top) < Math.Abs(endpoint.Y - bottom) ? top : bottom;
                if (anchor.X >= left - 0.0001 && anchor.X <= right + 0.0001)
                {
                    result.RemoveAt(atStart ? 0 : result.Count - 1);
                    result.RemoveAt(atStart ? 0 : result.Count - 1);
                    result.Insert(atStart ? 0 : result.Count, new Pt(anchor.X, seamY));
                }
            }
            else if (onVerticalSeam && Math.Abs(endpoint.Y - corner.Y) < 0.0001)
            {
                double seamX = Math.Abs(endpoint.X - left) < Math.Abs(endpoint.X - right) ? left : right;
                if (anchor.Y >= bottom - 0.0001 && anchor.Y <= top + 0.0001)
                {
                    result.RemoveAt(atStart ? 0 : result.Count - 1);
                    result.RemoveAt(atStart ? 0 : result.Count - 1);
                    result.Insert(atStart ? 0 : result.Count, new Pt(seamX, anchor.Y));
                }
            }

            return result;
        }


        private static XElement ConnectionRow(
            XNamespace visio,
            int index,
            string xFormula,
            double xValue,
            string yFormula,
            double yValue)
        {
            return new XElement(
                visio + "Row",
                new XAttribute("IX", (index - 1).ToString(CultureInfo.InvariantCulture)),
                Cell(visio, "X", xFormula, xValue, "IN"),
                Cell(visio, "Y", yFormula, yValue, "IN"),
                Cell(visio, "DirX", 0.0, "IN"),
                Cell(visio, "DirY", 0.0, "IN"),
                Cell(visio, "Type", "0"),
                Cell(visio, "AutoGen", "0"),
                Cell(visio, "Prompt", ""));
        }
        private static XElement BuildNodeShape(
            XNamespace visio,
            int shapeId,
            int nodeIndex,
            NodeInfo node,
            double offsetX,
            double offsetY,
            IList<Pt> connectionPointList,
            HyperlinkTarget hyperlink)
        {
            double centerX = node.Cx + offsetX;
            double centerY = node.Cy + offsetY;
            double width = Math.Max(node.W, 0.01);
            double height = Math.Max(node.H, 0.01);
            string shapeType = (node.Shape ?? "box").ToLowerInvariant();
            bool hasLink = hyperlink != null && !string.IsNullOrWhiteSpace(hyperlink.TargetPage);

            var shape = new XElement(
                visio + "Shape",
                new XAttribute("ID", shapeId),
                new XAttribute("NameU", "Node_" + nodeIndex.ToString("D4", CultureInfo.InvariantCulture)),
                new XAttribute("Name", "Node_" + nodeIndex.ToString("D4", CultureInfo.InvariantCulture)),
                new XAttribute("Type", "Shape"),
                new XAttribute("LineStyle", "7"),
                new XAttribute("FillStyle", "7"),
                new XAttribute("TextStyle", "7"));

            shape.Add(
                Cell(visio, "PinX", centerX),
                Cell(visio, "PinY", centerY),
                Cell(visio, "Width", width),
                Cell(visio, "Height", height),
                Cell(visio, "LocPinX", width / 2.0),
                Cell(visio, "LocPinY", height / 2.0),
                Cell(visio, "Angle", 0),
                Cell(visio, "LineColor", hasLink ? "#1F5FAD" : NormalizeVisioColor(node.Color, "#000000")),
                Cell(visio, "LineWeight", hasLink ? 0.028 : 0.018, "IN"),
                Cell(visio, "FillForegnd", ResolveNodeFillColor(node, shapeType)),
                Cell(visio, "FillPattern", "1"),
                Cell(visio, "VerticalAlign", "1"));

            if (shapeType == "ellipse" || shapeType == "oval")
                shape.Add(Cell(visio, "Rounding", height / 2.0, "IN"));
            else if ((node.Style ?? string.Empty).IndexOf("rounded", StringComparison.OrdinalIgnoreCase) >= 0)
                shape.Add(Cell(visio, "Rounding", 0.08, "IN"));

            shape.Add(TextFormatting(visio, 10.0));
            shape.Add(ParagraphFormatting(visio));
            shape.Add(shapeType == "diamond"
                ? DiamondGeometry(visio, width, height)
                : RectangleGeometry(visio, width, height));
            shape.Add(ConnectionsSection(visio, width, height, connectionPointList));
            if (hasLink)
            {
                string desc = string.IsNullOrWhiteSpace(hyperlink.Description)
                    ? "跳转到: " + hyperlink.TargetPage
                    : hyperlink.Description;
                shape.Add(HyperlinkSection(visio, hyperlink.TargetPage, desc));
            }

            string labelText = NormalizeText(node.Label ?? node.Id);
            if (hasLink && !labelText.Contains("↗", StringComparison.Ordinal))
                labelText = labelText + " ↗";

            shape.Add(new XElement(visio + "Text", labelText));
            return shape;
        }

        private static XElement BuildBackNavShape(
            XNamespace visio,
            int shapeId,
            double pageHeight,
            string parentPageName)
        {
            string label = "← 返回上级: " + parentPageName;
            double width = Math.Max(2.2, Math.Min(4.2, 0.9 + label.Length * 0.12));
            double height = 0.36;
            double centerX = 0.35 + width / 2.0;
            double centerY = pageHeight - 0.35 - height / 2.0;

            var shape = new XElement(
                visio + "Shape",
                new XAttribute("ID", shapeId),
                new XAttribute("NameU", "NavBack_0001"),
                new XAttribute("Name", "NavBack_0001"),
                new XAttribute("Type", "Shape"),
                new XAttribute("LineStyle", "7"),
                new XAttribute("FillStyle", "7"),
                new XAttribute("TextStyle", "7"));

            shape.Add(
                Cell(visio, "PinX", centerX),
                Cell(visio, "PinY", centerY),
                Cell(visio, "Width", width),
                Cell(visio, "Height", height),
                Cell(visio, "LocPinX", width / 2.0),
                Cell(visio, "LocPinY", height / 2.0),
                Cell(visio, "Angle", 0),
                Cell(visio, "LineColor", "#1F5FAD"),
                Cell(visio, "LineWeight", 0.022, "IN"),
                Cell(visio, "FillForegnd", "#EAF3FC"),
                Cell(visio, "FillPattern", "1"),
                Cell(visio, "Rounding", 0.08, "IN"),
                Cell(visio, "VerticalAlign", "1"));

            shape.Add(TextFormatting(visio, 9.0));
            shape.Add(ParagraphFormatting(visio));
            shape.Add(RectangleGeometry(visio, width, height));
            shape.Add(HyperlinkSection(visio, parentPageName, "返回上级页面: " + parentPageName));
            shape.Add(new XElement(visio + "Text", label));
            return shape;
        }

        private static XElement HyperlinkSection(
            XNamespace visio,
            string targetPageName,
            string description)
        {
            return new XElement(
                visio + "Section",
                new XAttribute("N", "Hyperlink"),
                new XElement(
                    visio + "Row",
                    new XAttribute("N", "Row_1"),
                    Cell(visio, "Description", description ?? string.Empty),
                    Cell(visio, "Address", string.Empty),
                    Cell(visio, "SubAddress", targetPageName ?? string.Empty),
                    Cell(visio, "ExtraInfo", string.Empty),
                    Cell(visio, "Frame", string.Empty),
                    Cell(visio, "NewWindow", "0"),
                    Cell(visio, "Default", "1"),
                    Cell(visio, "Invisible", "0")));
        }

        private static string ResolveNodeFillColor(NodeInfo node, string shapeType)
        {
            string requested = NormalizeVisioColor(node.FillColor, null);
            if (requested != null &&
                !string.Equals(requested, "#D9D9D9", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(requested, "#FFFFFF", StringComparison.OrdinalIgnoreCase))
                return requested;

            switch (shapeType)
            {
                case "diamond":
                    return "#FFE8A3";
                case "oval":
                case "ellipse":
                    return "#CDEBD5";
                case "parallelogram":
                    return "#D6EEF5";
                case "note":
                    return "#FCE8D5";
                default:
                    return "#DCEBFA";
            }
        }

        private static string NormalizeVisioColor(string color, string fallback)
        {
            if (string.IsNullOrWhiteSpace(color))
                return fallback;

            string value = color.Trim();
            if (value.Length == 4 && value[0] == '#')
                return "#" + value[1] + value[1] + value[2] + value[2] + value[3] + value[3];

            if (value.Length == 7 && value[0] == '#' &&
                value.Skip(1).All(Uri.IsHexDigit))
                return value.ToUpperInvariant();

            var named = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "black", "#000000" }, { "white", "#FFFFFF" },
                { "red", "#FF0000" }, { "green", "#008000" },
                { "blue", "#0000FF" }, { "yellow", "#FFFF00" },
                { "gray", "#808080" }, { "grey", "#808080" },
                { "lightgray", "#D3D3D3" }, { "lightgrey", "#D3D3D3" },
                { "orange", "#FFA500" }, { "purple", "#800080" }
            };
            string normalized;
            return named.TryGetValue(value, out normalized) ? normalized : fallback;
        }

        private static XElement BuildLabelShape(
            XNamespace visio,
            int shapeId,
            int edgeIndex,
            int edgeShapeId,
            Pt position,
            Pt offsetFromEdgePin,
            string text)
        {
            const double width = 0.32;
            const double height = 0.18;
            string edgeSheet = "Sheet." + edgeShapeId.ToString(CultureInfo.InvariantCulture);

            var shape = new XElement(
                visio + "Shape",
                new XAttribute("ID", shapeId),
                new XAttribute("NameU", "EdgeLabel_" + edgeIndex.ToString("D4", CultureInfo.InvariantCulture)),
                new XAttribute("Name", "EdgeLabel_" + edgeIndex.ToString("D4", CultureInfo.InvariantCulture)),
                new XAttribute("Type", "Shape"),
                new XAttribute("LineStyle", "0"),
                new XAttribute("FillStyle", "0"),
                new XAttribute("TextStyle", "7"));

            // The label is offset from the connector pin instead of the page, so the
            // Y/N text travels with the line when a node is moved.
            shape.Add(
                Cell(visio, "PinX",
                    "GUARD(" + edgeSheet + "!PinX" + FormatOffset(offsetFromEdgePin.X) + ")",
                    position.X),
                Cell(visio, "PinY",
                    "GUARD(" + edgeSheet + "!PinY" + FormatOffset(offsetFromEdgePin.Y) + ")",
                    position.Y),
                Cell(visio, "Width", width),
                Cell(visio, "Height", height),
                Cell(visio, "LocPinX", width / 2.0),
                Cell(visio, "LocPinY", height / 2.0),
                Cell(visio, "Angle", 0),
                Cell(visio, "LinePattern", "0"),
                Cell(visio, "FillForegnd", "#FFFFFF"),
                Cell(visio, "FillPattern", "1"),
                Cell(visio, "ObjType", "4"),
                Cell(visio, "VerticalAlign", "1"));
            shape.Add(TextFormatting(visio, 8.0));
            shape.Add(ParagraphFormatting(visio));
            shape.Add(RectangleGeometry(visio, width, height));
            shape.Add(new XElement(visio + "Text", NormalizeText(text)));
            return shape;
        }
        private static XElement RectangleGeometry(
            XNamespace visio,
            double width,
            double height)
        {
            return new XElement(
                visio + "Section",
                new XAttribute("N", "Geometry"),
                new XAttribute("IX", "0"),
                Row(visio, "MoveTo", 1, 0, 0),
                Row(visio, "LineTo", 2, width, 0),
                Row(visio, "LineTo", 3, width, height),
                Row(visio, "LineTo", 4, 0, height),
                Row(visio, "LineTo", 5, 0, 0));
        }

        private static XElement DiamondGeometry(
            XNamespace visio,
            double width,
            double height)
        {
            return new XElement(
                visio + "Section",
                new XAttribute("N", "Geometry"),
                new XAttribute("IX", "0"),
                Row(visio, "MoveTo", 1, width / 2.0, height),
                Row(visio, "LineTo", 2, width, height / 2.0),
                Row(visio, "LineTo", 3, width / 2.0, 0),
                Row(visio, "LineTo", 4, 0, height / 2.0),
                Row(visio, "LineTo", 5, width / 2.0, height));
        }

        private static XElement TextFormatting(XNamespace visio, double sizeInPoints)
        {
            return new XElement(
                visio + "Section",
                new XAttribute("N", "Character"),
                new XElement(
                    visio + "Row",
                    new XAttribute("IX", "0"),
                    Cell(visio, "Font", "0"),
                    Cell(visio, "Color", "#000000"),
                    Cell(visio, "Size", sizeInPoints / 72.0, "PT")));
        }

        private static XElement ParagraphFormatting(XNamespace visio)
        {
            return new XElement(
                visio + "Section",
                new XAttribute("N", "Paragraph"),
                new XElement(
                    visio + "Row",
                    new XAttribute("IX", "0"),
                    Cell(visio, "HorzAlign", "1"),
                    Cell(visio, "SpLine", "-1.2")));
        }

        private static XElement Row(
            XNamespace visio,
            string type,
            int index,
            double x,
            double y)
        {
            return new XElement(
                visio + "Row",
                new XAttribute("T", type),
                new XAttribute("IX", index),
                Cell(visio, "X", x),
                Cell(visio, "Y", y));
        }

        private static Pt FindLabelPosition(
            EdgeInfo edge,
            IList<Pt> route,
            double offsetX,
            double offsetY,
            IDictionary<string, NodeInfo> nodesById)
        {
            NodeInfo source;
            nodesById.TryGetValue(edge.From ?? string.Empty, out source);
            bool decision = source != null &&
                string.Equals(source.Shape, "diamond", StringComparison.OrdinalIgnoreCase);

            if (decision && route.Count >= 2)
            {
                Pt port = route[0];
                Pt next = route[1];
                double dx = next.X - port.X;
                double dy = next.Y - port.Y;
                if (Math.Abs(dx) >= Math.Abs(dy))
                    return new Pt(port.X + (dx >= 0 ? 0.24 : -0.24), port.Y + 0.14);
                return new Pt(port.X + 0.14, port.Y + (dy >= 0 ? 0.24 : -0.24));
            }

            double preferredX = edge.LabelX + offsetX;
            double preferredY = edge.LabelY + offsetY;
            int best = 0;
            double bestDistance = double.PositiveInfinity;
            for (int index = 0; index + 1 < route.Count; index++)
            {
                double middleX = (route[index].X + route[index + 1].X) / 2.0;
                double middleY = (route[index].Y + route[index + 1].Y) / 2.0;
                double dx = middleX - preferredX;
                double dy = middleY - preferredY;
                double distance = dx * dx + dy * dy;
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    best = index;
                }
            }

            Pt a = route[best];
            Pt b = route[best + 1];
            double x = (a.X + b.X) / 2.0;
            double y = (a.Y + b.Y) / 2.0;
            if (Math.Abs(a.Y - b.Y) < 0.001)
                y += 0.13;
            else
                x += 0.13;
            return new Pt(x, y);
        }

        private static void ValidateLinkManifest(
            PageLinkManifest manifest,
            HashSet<string> validPages)
        {
            if (manifest.Links != null)
            {
                foreach (PageLinkSpec spec in manifest.Links)
                {
                    if (spec == null)
                        continue;
                    if (string.IsNullOrWhiteSpace(spec.FromPage))
                        throw new ArgumentException("links 项缺少 fromPage。");
                    if (string.IsNullOrWhiteSpace(spec.TargetPage))
                        throw new ArgumentException("links 项缺少 targetPage。");
                    if (string.IsNullOrWhiteSpace(spec.NodeId) && string.IsNullOrWhiteSpace(spec.LabelContains))
                        throw new ArgumentException("links 项必须提供 nodeId 或 labelContains。");
                    if (!validPages.Contains(spec.FromPage.Trim()))
                        throw new ArgumentException("links.fromPage 未在 --page-name 中定义: " + spec.FromPage);
                    if (!validPages.Contains(spec.TargetPage.Trim()))
                        throw new ArgumentException("links.targetPage 未在 --page-name 中定义: " + spec.TargetPage);
                }
            }

            if (manifest.Parents != null)
            {
                foreach (KeyValuePair<string, string> pair in manifest.Parents)
                {
                    if (string.IsNullOrWhiteSpace(pair.Key) || string.IsNullOrWhiteSpace(pair.Value))
                        continue;
                    if (!validPages.Contains(pair.Key.Trim()))
                        throw new ArgumentException("parents 键未在 --page-name 中定义: " + pair.Key);
                    if (!validPages.Contains(pair.Value.Trim()))
                        throw new ArgumentException("parents 目标父页未在 --page-name 中定义: " + pair.Value);
                }
            }
        }

        private static string ResolveParentPage(
            PageLinkManifest manifest,
            string pageName,
            IDictionary<string, string> canonicalPageNames)
        {
            if (manifest == null || manifest.Parents == null)
                return null;

            foreach (KeyValuePair<string, string> pair in manifest.Parents)
            {
                if (string.Equals(pair.Key?.Trim(), pageName, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(pair.Value))
                {
                    string target = pair.Value.Trim();
                    return canonicalPageNames.TryGetValue(target, out string canonical) ? canonical : target;
                }
            }
            return null;
        }

        private static Dictionary<string, HyperlinkTarget> ResolveNodeHyperlinks(
            GraphInfo graph,
            string pageName,
            PageLinkManifest manifest,
            IDictionary<string, string> canonicalPageNames)
        {
            var result = new Dictionary<string, HyperlinkTarget>(StringComparer.Ordinal);
            if (manifest == null || manifest.Links == null || manifest.Links.Count == 0)
                return result;

            List<PageLinkSpec> pageSpecs = manifest.Links
                .Where(spec => spec != null &&
                    string.Equals(spec.FromPage?.Trim(), pageName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (pageSpecs.Count == 0)
                return result;

            foreach (PageLinkSpec spec in pageSpecs)
            {
                string targetKey = spec.TargetPage.Trim();
                string targetPage = canonicalPageNames.TryGetValue(targetKey, out string canonical)
                    ? canonical
                    : targetKey;
                var linkTarget = new HyperlinkTarget
                {
                    TargetPage = targetPage,
                    Description = spec.Description
                };

                if (!string.IsNullOrWhiteSpace(spec.NodeId))
                {
                    string wantedId = spec.NodeId.Trim();
                    foreach (NodeInfo node in graph.Nodes)
                    {
                        if (string.Equals(node.Id, wantedId, StringComparison.Ordinal) ||
                            (node.Id != null && node.Id.EndsWith("_" + wantedId, StringComparison.Ordinal)))
                        {
                            result[node.Id] = linkTarget;
                        }
                    }
                }
                else if (!string.IsNullOrWhiteSpace(spec.LabelContains))
                {
                    string needle = spec.LabelContains.Trim();
                    foreach (NodeInfo node in graph.Nodes)
                    {
                        string label = node.Label ?? string.Empty;
                        if (label.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0)
                            result[node.Id] = linkTarget;
                    }
                }
            }

            return result;
        }

        private static PreparedPage PreparePage(
            GraphInfo graph,
            Dictionary<EdgeInfo, List<Pt>> routes,
            string pageName,
            Dictionary<string, HyperlinkTarget> nodeLinks,
            string parentPageName)
        {
            const double margin = 1.0;
            double topMargin = string.IsNullOrWhiteSpace(parentPageName) ? margin : 1.15;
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

            foreach (List<Pt> route in routes.Values)
            {
                foreach (Pt point in route)
                {
                    minX = Math.Min(minX, point.X);
                    minY = Math.Min(minY, point.Y);
                    maxX = Math.Max(maxX, point.X);
                    maxY = Math.Max(maxY, point.Y);
                }
            }

            if (double.IsInfinity(minX))
            {
                minX = 0;
                minY = 0;
                maxX = 1;
                maxY = 1;
            }

            double contentWidth = maxX - minX;
            double contentHeight = maxY - minY;
            double pageWidth = Math.Max(8.27, contentWidth + margin * 2.0);
            double pageHeight = Math.Max(11.69, contentHeight + margin + topMargin);
            double offsetX = (pageWidth - contentWidth) / 2.0 - minX;
            double offsetY = string.IsNullOrWhiteSpace(parentPageName)
                ? (pageHeight - contentHeight) / 2.0 - minY
                : Math.Max(margin, (pageHeight - topMargin - contentHeight) / 2.0 + margin * 0.5) - minY;

            var nodesById = new Dictionary<string, NodeInfo>(StringComparer.Ordinal);
            foreach (NodeInfo node in graph.Nodes)
                nodesById[node.Id] = node;

            return new PreparedPage
            {
                Graph = graph,
                Routes = routes,
                NodesById = nodesById,
                NodeLinks = nodeLinks,
                ParentPageName = parentPageName,
                PageName = pageName,
                PageWidth = pageWidth,
                PageHeight = pageHeight,
                OffsetX = offsetX,
                OffsetY = offsetY
            };
        }

        private static void UpdateContentTypes(XDocument document, int pageCount)
        {
            document.Root.Elements(ContentTypeNamespace + "Override")
                .Where(element => Regex.IsMatch(
                    (string)element.Attribute("PartName") ?? string.Empty,
                    @"^/visio/pages/page\d+\.xml$",
                    RegexOptions.CultureInvariant))
                .Remove();

            for (int index = 0; index < pageCount; index++)
            {
                document.Root.Add(new XElement(
                    ContentTypeNamespace + "Override",
                    new XAttribute("PartName", "/visio/pages/page" +
                        (index + 1).ToString(CultureInfo.InvariantCulture) + ".xml"),
                    new XAttribute("ContentType", "application/vnd.ms-visio.page+xml")));
            }
        }

        private static void UpdateApplicationProperties(
            ZipArchive archive,
            IList<PreparedPage> pages)
        {
            const string path = "docProps/app.xml";
            ZipArchiveEntry entry = archive.GetEntry(path);
            if (entry == null)
                return;

            XDocument document = LoadXml(archive, path);
            XNamespace properties = document.Root.Name.Namespace;
            XNamespace variant = "http://schemas.openxmlformats.org/officeDocument/2006/docPropsVTypes";

            XElement template = document.Root.Element(properties + "Template");
            if (template != null)
                template.Value = string.Empty;

            XElement headingPairs = document.Root.Element(properties + "HeadingPairs");
            if (headingPairs != null)
            {
                headingPairs.ReplaceNodes(new XElement(
                    variant + "vector",
                    new XAttribute("size", "2"),
                    new XAttribute("baseType", "variant"),
                    new XElement(variant + "variant", new XElement(variant + "lpstr", "页")),
                    new XElement(variant + "variant", new XElement(variant + "i4", pages.Count))));
            }

            XElement titles = document.Root.Element(properties + "TitlesOfParts");
            if (titles != null)
            {
                titles.ReplaceNodes(new XElement(
                    variant + "vector",
                    new XAttribute("size", pages.Count),
                    new XAttribute("baseType", "lpstr"),
                    pages.Select(page => new XElement(variant + "lpstr", page.PageName))));
            }
            ReplaceXml(archive, path, document);
        }

        private static void UpdateCoreProperties(ZipArchive archive)
        {
            const string path = "docProps/core.xml";
            ZipArchiveEntry entry = archive.GetEntry(path);
            if (entry == null)
                return;

            XDocument document = LoadXml(archive, path);
            XNamespace core = "http://schemas.openxmlformats.org/package/2006/metadata/core-properties";
            XNamespace dc = "http://purl.org/dc/elements/1.1/";
            XNamespace dcterms = "http://purl.org/dc/terms/";

            XElement creator = document.Root.Element(dc + "creator");
            if (creator != null)
                creator.Value = string.Empty;
            document.Root.Element(core + "lastPrinted")?.Remove();

            XElement modified = document.Root.Element(dcterms + "modified");
            if (modified != null)
                modified.Value = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            ReplaceXml(archive, path, document);
        }

        private static void UpdateWindows(
            ZipArchive archive,
            PreparedPage firstPage)
        {
            const string path = "visio/windows.xml";
            ZipArchiveEntry entry = archive.GetEntry(path);
            if (entry == null)
                return;

            XDocument document = LoadXml(archive, path);
            List<XElement> windows = document.Descendants()
                .Where(element => element.Name.LocalName == "Window")
                .ToList();
            foreach (XElement window in windows
                .Where(element => !string.Equals(
                    (string)element.Attribute("WindowType"),
                    "Drawing",
                    StringComparison.Ordinal)))
                window.Remove();

            XElement drawingWindow = windows.FirstOrDefault(element => string.Equals(
                (string)element.Attribute("WindowType"),
                "Drawing",
                StringComparison.Ordinal));
            if (drawingWindow != null)
            {
                drawingWindow.SetAttributeValue("Page", "0");
                drawingWindow.SetAttributeValue("ViewScale", "-1");
                drawingWindow.SetAttributeValue("ViewCenterX", Format(firstPage.PageWidth / 2.0));
                drawingWindow.SetAttributeValue("ViewCenterY", Format(firstPage.PageHeight / 2.0));
            }
            ReplaceXml(archive, path, document);
        }

        private static void ValidatePageNames(IList<string> pageNames)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string pageName in pageNames)
            {
                if (string.IsNullOrWhiteSpace(pageName))
                    throw new ArgumentException("Page name cannot be empty.");
                if (pageName.IndexOfAny(new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }) >= 0)
                    throw new ArgumentException("Page name contains an invalid character: " + pageName);
                if (!names.Add(pageName))
                    throw new ArgumentException("Page names must be unique: " + pageName);
            }
        }

        private static void SetCell(
            XElement parent,
            XNamespace visio,
            string name,
            double value)
        {
            XElement cell = parent.Elements(visio + "Cell")
                .FirstOrDefault(element => string.Equals(
                    (string)element.Attribute("N"),
                    name,
                    StringComparison.Ordinal));
            if (cell == null)
            {
                cell = new XElement(visio + "Cell", new XAttribute("N", name));
                parent.Add(cell);
            }
            cell.SetAttributeValue("V", Format(value));
        }

        private static XElement Cell(
            XNamespace visio,
            string name,
            double value,
            string unit = null)
        {
            return Cell(visio, name, Format(value), unit);
        }

        private static XElement Cell(
            XNamespace visio,
            string name,
            string value,
            string unit = null)
        {
            var cell = new XElement(
                visio + "Cell",
                new XAttribute("N", name),
                new XAttribute("V", value));
            if (!string.IsNullOrWhiteSpace(unit))
                cell.SetAttributeValue("U", unit);
            return cell;
        }

        private static XDocument LoadXml(ZipArchive archive, string path)
        {
            ZipArchiveEntry entry = archive.GetEntry(path);
            if (entry == null)
                throw new InvalidDataException("VSDX part is missing: " + path);
            using Stream stream = entry.Open();
            return XDocument.Load(stream, LoadOptions.PreserveWhitespace);
        }

        private static void ReplaceXml(
            ZipArchive archive,
            string path,
            XDocument document)
        {
            archive.GetEntry(path)?.Delete();
            ZipArchiveEntry entry = archive.CreateEntry(path, CompressionLevel.Optimal);
            using Stream stream = entry.Open();
            using XmlWriter writer = XmlWriter.Create(stream, new XmlWriterSettings
            {
                Encoding = new UTF8Encoding(false),
                Indent = false,
                OmitXmlDeclaration = false,
                CloseOutput = false
            });
            document.Save(writer);
        }

        private static XElement Cell(
            XNamespace visio,
            string name,
            string formula,
            double value,
            string unit = null)
        {
            var cell = new XElement(
                visio + "Cell",
                new XAttribute("N", name),
                new XAttribute("F", formula),
                new XAttribute("V", Format(value)));
            if (!string.IsNullOrWhiteSpace(unit))
                cell.SetAttributeValue("U", unit);
            return cell;
        }

        private static string FormatOffset(double value)
        {
            if (Math.Abs(value) < 0.000001)
                return string.Empty;

            string magnitude = Format(Math.Round(Math.Abs(value), 5));
            return value > 0 ? " + " + magnitude : " - " + magnitude;
        }
        private static void AddConnectorMaster(ZipArchive archive)
        {
            string entry = StripXmlDeclaration(ReadEmbeddedText(ConnectorMasterEntryResourceName));
            string contents = StripXmlDeclaration(ReadEmbeddedText(ConnectorMasterContentsResourceName));

            entry = Regex.Replace(entry, "ID=\"2\"", "ID=\"1\"");
            entry = Regex.Replace(entry, "r:id=\"rId[0-9]+\"", "r:id=\"rId1\"");

            string mastersXml =
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
                "<Masters xmlns=\"http://schemas.microsoft.com/office/visio/2012/main\" " +
                "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" " +
                "xml:space=\"preserve\">" + entry + "</Masters>";

            string relsXml =
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"" + MasterRelationshipType + "\" Target=\"master1.xml\" />" +
                "</Relationships>";

            ReplaceXml(archive, "visio/masters/masters.xml", XDocument.Parse(mastersXml));
            ReplaceXml(archive, "visio/masters/master1.xml", XDocument.Parse(contents));
            ReplaceXml(archive, "visio/masters/_rels/masters.xml.rels", XDocument.Parse(relsXml));

            XDocument documentRelationships = LoadXml(archive, "visio/_rels/document.xml.rels");
            XNamespace rel = PackageRelationshipNamespace;
            bool linked = documentRelationships.Root
                .Elements(rel + "Relationship")
                .Any(element => string.Equals(
                    (string)element.Attribute("Type"),
                    MastersRelationshipType,
                    StringComparison.Ordinal));
            if (!linked)
            {
                var usedIds = new HashSet<string>(
                    documentRelationships.Root
                        .Elements(rel + "Relationship")
                        .Select(element => (string)element.Attribute("Id") ?? string.Empty),
                    StringComparer.Ordinal);
                string id = "rIdMasters";
                int suffix = 1;
                while (usedIds.Contains(id))
                {
                    suffix++;
                    id = "rIdMasters" + suffix.ToString(CultureInfo.InvariantCulture);
                }

                documentRelationships.Root.Add(new XElement(
                    rel + "Relationship",
                    new XAttribute("Id", id),
                    new XAttribute("Type", MastersRelationshipType),
                    new XAttribute("Target", "masters/masters.xml")));
            }
            ReplaceXml(archive, "visio/_rels/document.xml.rels", documentRelationships);

            XDocument contentTypes = LoadXml(archive, "[Content_Types].xml");
            XNamespace types = ContentTypeNamespace;
            AddContentTypeOverride(contentTypes, types, "/visio/masters/masters.xml", "application/vnd.ms-visio.masters+xml");
            AddContentTypeOverride(contentTypes, types, "/visio/masters/master1.xml", "application/vnd.ms-visio.master+xml");
            ReplaceXml(archive, "[Content_Types].xml", contentTypes);
        }

        private static void AddContentTypeOverride(
            XDocument document,
            XNamespace types,
            string partName,
            string contentType)
        {
            XElement existing = document.Root
                .Elements(types + "Override")
                .FirstOrDefault(element => string.Equals(
                    (string)element.Attribute("PartName"),
                    partName,
                    StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                existing.SetAttributeValue("ContentType", contentType);
                return;
            }

            document.Root.Add(new XElement(
                types + "Override",
                new XAttribute("PartName", partName),
                new XAttribute("ContentType", contentType)));
        }

        private static string StripXmlDeclaration(string xml)
        {
            if (string.IsNullOrWhiteSpace(xml))
                return xml;

            return Regex.Replace(xml, @"^\s*<\?xml[^>]*\?>", string.Empty).Trim();
        }
        private static string ReadEmbeddedText(string resourceName)
        {
            Assembly assembly = typeof(VsdxXmlRenderer).Assembly;
            using Stream stream = assembly.GetManifestResourceStream(resourceName);
            if (stream == null)
                throw new InvalidOperationException("Embedded resource was not found: " + resourceName);

            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        private static XDocument NewDocument(XElement root)
        {
            return new XDocument(
                new XDeclaration("1.0", "utf-8", null),
                root);
        }

        private static Pt Offset(Pt point, double offsetX, double offsetY)
        {
            return new Pt(point.X + offsetX, point.Y + offsetY);
        }

        private static string NormalizeText(string text)
        {
            return (text ?? string.Empty)
                .Replace("\r\n", "\n")
                .Replace("\r", "\n");
        }

        private static string Format(double value)
        {
            return value.ToString("0.###############", CultureInfo.InvariantCulture);
        }

        private sealed class HyperlinkTarget
        {
            public string TargetPage;
            public string Description;
        }

        private sealed class PreparedPage
        {
            public GraphInfo Graph;
            public Dictionary<EdgeInfo, List<Pt>> Routes;
            public Dictionary<string, NodeInfo> NodesById;
            public Dictionary<string, HyperlinkTarget> NodeLinks;
            public string ParentPageName;
            public string PageName;
            public double PageWidth;
            public double PageHeight;
            public double OffsetX;
            public double OffsetY;
        }
    }
}
