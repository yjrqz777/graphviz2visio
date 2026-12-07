using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Xml.Linq;
using Graphviz2Visio.Core.Models;
using Graphviz2Visio.Core.Validation;

namespace Graphviz2Visio.Vsdx.Validation
{
    public static class VsdxPackageValidator
    {
        private const double Epsilon = 0.001;
        private const int MaxIssues = 200;

        private static readonly XNamespace RelationshipNamespace =
            "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

        private static readonly XNamespace PackageRelationshipNamespace =
            "http://schemas.openxmlformats.org/package/2006/relationships";

        private static readonly XNamespace ContentTypeNamespace =
            "http://schemas.openxmlformats.org/package/2006/content-types";

        public static ValidationResult ValidateFile(string path)
        {
            return ValidateFile(path, null, null);
        }

        public static ValidationResult ValidateFile(
            string path,
            IList<string> expectedPageNames,
            IList<int> expectedEdgeCounts)
        {
            var result = new ValidationResult { Layer = "vsdx" };
            if (!File.Exists(path))
            {
                result.Add("vsdx.file.missing", "VSDX 文件不存在。");
                return result;
            }

            try
            {
                using ZipArchive archive = ZipFile.OpenRead(path);
                ValidateArchive(archive, expectedPageNames, expectedEdgeCounts, result);
            }
            catch (InvalidDataException ex)
            {
                result.Add("vsdx.package.invalid", "VSDX 压缩包无效: " + ex.Message);
            }
            catch (Exception ex)
            {
                result.Add("vsdx.read.failed", "无法读取 VSDX: " + ex.Message);
            }
            return result;
        }

        private static void ValidateArchive(
            ZipArchive archive,
            IList<string> expectedPageNames,
            IList<int> expectedEdgeCounts,
            ValidationResult result)
        {
            string[] requiredParts =
            {
                "[Content_Types].xml",
                "_rels/.rels",
                "visio/document.xml",
                "visio/_rels/document.xml.rels",
                "visio/pages/pages.xml",
                "visio/pages/_rels/pages.xml.rels"
            };

            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                if (!names.Add(entry.FullName))
                    result.Add("vsdx.entry.duplicate", "压缩包包含重复条目: " + entry.FullName);
            }

            foreach (string requiredPart in requiredParts)
            {
                if (!names.Contains(requiredPart))
                    result.Add("vsdx.part.missing", "缺少必需部件: " + requiredPart);
            }
            if (result.Issues.Count > 0)
                return;

            XDocument pagesDocument = LoadXml(archive, "visio/pages/pages.xml", result);
            XDocument relationshipsDocument = LoadXml(
                archive,
                "visio/pages/_rels/pages.xml.rels",
                result);
            XDocument contentTypesDocument = LoadXml(archive, "[Content_Types].xml", result);
            if (pagesDocument == null || relationshipsDocument == null || contentTypesDocument == null)
                return;

            XNamespace visio = pagesDocument.Root.Name.Namespace;
            List<XElement> pageElements = pagesDocument.Root.Elements(visio + "Page").ToList();
            Dictionary<string, string> pageTargets = relationshipsDocument.Root
                .Elements(PackageRelationshipNamespace + "Relationship")
                .ToDictionary(
                    element => (string)element.Attribute("Id") ?? string.Empty,
                    element => (string)element.Attribute("Target") ?? string.Empty,
                    StringComparer.Ordinal);

            if (expectedPageNames != null && pageElements.Count != expectedPageNames.Count)
            {
                result.Add(
                    "vsdx.page.count",
                    "页面数量不正确，期望 " + expectedPageNames.Count +
                    "，实际 " + pageElements.Count + "。");
            }

            var pageIds = new HashSet<string>(StringComparer.Ordinal);
            var pageNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int index = 0; index < pageElements.Count; index++)
            {
                XElement page = pageElements[index];
                string pageId = (string)page.Attribute("ID") ?? string.Empty;
                string pageName = (string)page.Attribute("Name") ?? string.Empty;
                if (!pageIds.Add(pageId))
                    result.Add("vsdx.page.id.duplicate", "页面 ID 重复: " + pageId);
                if (!pageNames.Add(pageName))
                    result.Add("vsdx.page.name.duplicate", "页面名称重复: " + pageName);

                if (expectedPageNames != null && index < expectedPageNames.Count &&
                    !string.Equals(pageName, expectedPageNames[index], StringComparison.Ordinal))
                {
                    result.Add(
                        "vsdx.page.name",
                        "页面名称不正确，期望 '" + expectedPageNames[index] +
                        "'，实际 '" + pageName + "'。");
                }

                XElement relation = page.Element(visio + "Rel");
                string relationId = relation == null
                    ? string.Empty
                    : (string)relation.Attribute(RelationshipNamespace + "id") ?? string.Empty;
                string target;
                if (!pageTargets.TryGetValue(relationId, out target))
                {
                    result.Add(
                        "vsdx.page.relationship",
                        "页面缺少有效关系: " + pageName);
                    continue;
                }

                string pagePart = "visio/pages/" + target.Replace('\\', '/');
                if (!names.Contains(pagePart))
                {
                    result.Add(
                        "vsdx.page.part.missing",
                        "页面 XML 不存在: " + pagePart);
                    continue;
                }

                int? expectedEdges = expectedEdgeCounts != null && index < expectedEdgeCounts.Count
                    ? expectedEdgeCounts[index]
                    : (int?)null;
                ValidatePage(archive, pagePart, pageName, expectedEdges, result);
                if (result.Issues.Count >= MaxIssues)
                    return;
            }

            ValidatePageContentTypes(contentTypesDocument, pageElements.Count, result);
        }

        private static void ValidatePage(
            ZipArchive archive,
            string pagePart,
            string pageName,
            int? expectedEdgeCount,
            ValidationResult result)
        {
            XDocument document = LoadXml(archive, pagePart, result);
            if (document == null)
                return;

            XNamespace visio = document.Root.Name.Namespace;
            List<XElement> shapes = document
                .Descendants(visio + "Shape")
                .ToList();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (XElement shape in shapes)
            {
                string id = (string)shape.Attribute("ID") ?? string.Empty;
                if (string.IsNullOrWhiteSpace(id) || !ids.Add(id))
                {
                    result.Add(
                        "vsdx.shape.id",
                        "页面 '" + pageName + "' 包含空白或重复的 Shape ID: " + id);
                }
            }

            List<XElement> edges = shapes
                .Where(shape => ((string)shape.Attribute("NameU") ?? string.Empty)
                    .StartsWith("Edge_", StringComparison.Ordinal))
                .ToList();
            List<XElement> nodes = shapes
                .Where(shape => ((string)shape.Attribute("NameU") ?? string.Empty)
                    .StartsWith("Node_", StringComparison.Ordinal))
                .ToList();
            if (expectedEdgeCount.HasValue && edges.Count != expectedEdgeCount.Value)
            {
                result.Add(
                    "vsdx.edge.count",
                    "页面 '" + pageName + "' 的逻辑边数量不正确，期望 " +
                    expectedEdgeCount.Value + "，实际 " + edges.Count + "。");
            }

            ValidateEdgeConnections(document.Root, visio, edges, nodes, pageName, result);
            ValidateConnectorRouting(visio, edges, pageName, result);
            ValidateConnectorText(visio, edges, pageName, result);

            foreach (XElement edge in edges)
            {
                ValidateEdgeGeometry(visio, edge, pageName, result);
                if (result.Issues.Count >= MaxIssues)
                    return;
            }
        }

        private static void ValidateEdgeConnections(
            XElement pageRoot,
            XNamespace visio,
            IList<XElement> edges,
            IList<XElement> nodes,
            string pageName,
            ValidationResult result)
        {
            XElement connectsElement = pageRoot.Element(visio + "Connects");
            if (connectsElement == null)
            {
                if (edges.Count > 0)
                    result.Add("vsdx.edge.connections.missing",
                        "页面 '" + pageName + "' 缺少 Connects，边无法粘附到节点。");
                return;
            }

            var nodeIds = new HashSet<string>(
                nodes.Select(node => (string)node.Attribute("ID") ?? string.Empty),
                StringComparer.Ordinal);
            List<XElement> connects = connectsElement.Elements(visio + "Connect").ToList();
            foreach (XElement edge in edges)
            {
                string edgeId = (string)edge.Attribute("ID") ?? string.Empty;
                string edgeName = (string)edge.Attribute("NameU") ?? string.Empty;
                List<XElement> endpointConnections = connects
                    .Where(connect => string.Equals(
                        (string)connect.Attribute("FromSheet"),
                        edgeId,
                        StringComparison.Ordinal))
                    .ToList();
                List<XElement> beginConnections = endpointConnections
                    .Where(connect => string.Equals(
                        (string)connect.Attribute("FromCell"),
                        "BeginX",
                        StringComparison.Ordinal))
                    .ToList();
                List<XElement> endConnections = endpointConnections
                    .Where(connect => string.Equals(
                        (string)connect.Attribute("FromCell"),
                        "EndX",
                        StringComparison.Ordinal))
                    .ToList();

                ValidateEndpointConnection(
                    beginConnections, nodeIds, edge, visio, "Begin", pageName, result);
                ValidateEndpointConnection(
                    endConnections, nodeIds, edge, visio, "End", pageName, result);

                if (endpointConnections.Count != 2)
                    result.Add("vsdx.edge.connections.count",
                        "页面 '" + pageName + "' 的边必须恰有两个节点粘附关系。",
                        edge: edgeName);
            }
        }

        private static void ValidateEndpointConnection(
            IList<XElement> connections,
            ISet<string> nodeIds,
            XElement edge,
            XNamespace visio,
            string endpoint,
            string pageName,
            ValidationResult result)
        {
            string edgeName = (string)edge.Attribute("NameU") ?? string.Empty;
            string endpointCell = endpoint + "X";
            if (connections.Count != 1)
            {
                result.Add("vsdx.edge.connection.endpoint",
                    "页面 '" + pageName + "' 的边端点缺少唯一的节点粘附关系: " + endpointCell,
                    edge: edgeName);
                return;
            }

            XElement connect = connections[0];
            string targetId = (string)connect.Attribute("ToSheet") ?? string.Empty;
            string toCell = (string)connect.Attribute("ToCell") ?? string.Empty;
            int toPart;
            bool parsedPart = int.TryParse(
                (string)connect.Attribute("ToPart"),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out toPart);
            bool validConnectionPoint = parsedPart &&
                toCell.StartsWith("Connections.X", StringComparison.Ordinal) &&
                toCell.Length > "Connections.X".Length &&
                toPart == 99 + int.Parse(
                    toCell.Substring("Connections.X".Length),
                    CultureInfo.InvariantCulture);

            if (!nodeIds.Contains(targetId) || !validConnectionPoint)
            {
                result.Add("vsdx.edge.connection.target",
                    "页面 '" + pageName + "' 的边端点没有粘附到有效节点。",
                    edge: edgeName);
            }

            if (!HasCellFormula(visio, edge, endpoint + "X", "PAR(PNT(") ||
                !HasCellFormula(visio, edge, endpoint + "Y", "PAR(PNT(") ||
                !HasCellFormula(visio, edge, endpoint + "X", "!Connections.X"))
            {
                result.Add("vsdx.edge.connection.formula",
                    "页面 '" + pageName + "' 的边端点没有粘附公式，移动节点时连线不会跟随。",
                    edge: edgeName);
            }

            string triggerCell = endpoint == "Begin" ? "BegTrigger" : "EndTrigger";
            if (!HasCellFormula(visio, edge, triggerCell, "Sheet." + targetId + "!EventXFMod"))
            {
                result.Add("vsdx.edge.connection.trigger",
                    "页面 '" + pageName + "' 的边缺少目标节点位置触发器: " + triggerCell,
                    edge: edgeName);
            }
        }

        private static bool HasCellFormula(
            XNamespace visio,
            XElement shape,
            string cellName,
            string expectedFragment)
        {
            XElement cell = shape
                .Elements(visio + "Cell")
                .FirstOrDefault(element => string.Equals(
                    (string)element.Attribute("N"),
                    cellName,
                    StringComparison.Ordinal));
            if (cell == null)
                return false;

            string formula = (string)cell.Attribute("F") ?? string.Empty;
            return formula.IndexOf(expectedFragment, StringComparison.OrdinalIgnoreCase) >= 0;
        }
        private static void ValidateConnectorRouting(
            XNamespace visio,
            IList<XElement> edges,
            string pageName,
            ValidationResult result)
        {
            foreach (XElement edge in edges)
            {
                string edgeName = (string)edge.Attribute("NameU") ?? string.Empty;

                XElement legacyLayout = edge
                    .Elements(visio + "Section")
                    .FirstOrDefault(section => string.Equals(
                        (string)section.Attribute("N"),
                        "ShapeLayout",
                        StringComparison.Ordinal));
                if (legacyLayout != null)
                {
                    result.Add("vsdx.edge.routing.section",
                        "页面 '" + pageName + "' 把路由配置写进了 ShapeLayout 节，Visio 不会读取。",
                        edge: edgeName);
                }

                double reroute;
                double routeStyle;
                if (!TryGetCell(edge, visio, "ConFixedCode", out reroute) ||
                    !TryGetCell(edge, visio, "ShapeRouteStyle", out routeStyle) ||
                    Math.Abs(reroute) >= Epsilon ||
                    Math.Abs(routeStyle - 1) >= Epsilon)
                {
                    result.Add("vsdx.edge.routing.glue",
                        "页面 '" + pageName + "' 的边未设置随节点移动自由重路由的直角连线。",
                        edge: edgeName);
                }
            }
        }
        private static void ValidateEdgeGeometry(
            XNamespace visio,
            XElement edge,
            string pageName,
            ValidationResult result)
        {
            string edgeName = (string)edge.Attribute("NameU") ?? string.Empty;
            double beginX;
            double beginY;
            double endX;
            double endY;
            double oneD;
            if (!TryGetCell(edge, visio, "OneD", out oneD) ||
                Math.Abs(oneD - 1) >= Epsilon ||
                !TryGetCell(edge, visio, "BeginX", out beginX) ||
                !TryGetCell(edge, visio, "BeginY", out beginY) ||
                !TryGetCell(edge, visio, "EndX", out endX) ||
                !TryGetCell(edge, visio, "EndY", out endY))
            {
                result.Add(
                    "vsdx.edge.not-1d",
                    "页面 '" + pageName + "' 的边不是有效一维 Shape。",
                    edge: edgeName);
                return;
            }

            XElement geometry = edge.Elements(visio + "Section")
                .FirstOrDefault(section =>
                    string.Equals((string)section.Attribute("N"), "Geometry", StringComparison.Ordinal));
            if (geometry == null)
            {
                result.Add(
                    "vsdx.edge.geometry.missing",
                    "边缺少 Geometry Section。",
                    edge: edgeName);
                return;
            }

            List<XElement> rows = geometry.Elements(visio + "Row").ToList();
            if (rows.Count < 2 ||
                !string.Equals((string)rows[0].Attribute("T"), "MoveTo", StringComparison.Ordinal))
            {
                result.Add(
                    "vsdx.edge.geometry.start",
                    "边必须以一个 MoveTo 开始并至少包含一个 LineTo。",
                    edge: edgeName);
                return;
            }

            if (rows.Skip(1).Any(row =>
                !string.Equals((string)row.Attribute("T"), "LineTo", StringComparison.Ordinal)))
            {
                result.Add(
                    "vsdx.edge.geometry.curve",
                    "边 Geometry 中只能包含 MoveTo 和 LineTo。",
                    edge: edgeName);
                return;
            }

            double angleCell;
            double angle = TryGetCell(edge, visio, "Angle", out angleCell)
                ? angleCell
                : Math.Atan2(endY - beginY, endX - beginX);
            double cos = Math.Cos(angle);
            double sin = Math.Sin(angle);
            var points = new List<Pt>();
            foreach (XElement row in rows)
            {
                double localX;
                double localY;
                if (!TryGetCell(row, visio, "X", out localX) ||
                    !TryGetCell(row, visio, "Y", out localY))
                {
                    result.Add(
                        "vsdx.edge.geometry.coordinate",
                        "边 Geometry 包含无效坐标。",
                        edge: edgeName);
                    return;
                }
                points.Add(new Pt(
                    beginX + localX * cos - localY * sin,
                    beginY + localX * sin + localY * cos));
            }

            if (!SamePoint(points[0], new Pt(beginX, beginY)) ||
                !SamePoint(points[points.Count - 1], new Pt(endX, endY)))
            {
                result.Add(
                    "vsdx.edge.geometry.endpoints",
                    "边 Geometry 的首尾点与一维 Shape 端点不一致。",
                    edge: edgeName);
            }

            for (int index = 0; index + 1 < points.Count; index++)
            {
                bool horizontal = Math.Abs(points[index].Y - points[index + 1].Y) < Epsilon;
                bool vertical = Math.Abs(points[index].X - points[index + 1].X) < Epsilon;
                if (horizontal && vertical)
                {
                    result.Add(
                        "vsdx.edge.zero-length",
                        "生成的边包含零长度线段。",
                        edge: edgeName);
                    break;
                }
                if (!horizontal && !vertical)
                {
                    result.Add(
                        "vsdx.edge.non-orthogonal",
                        "生成的边包含非水平、非垂直线段。",
                        edge: edgeName,
                        x: Math.Round(points[index + 1].X, 4),
                        y: Math.Round(points[index + 1].Y, 4));
                    break;
                }
            }

            double endArrow;
            bool inheritsArrow = edge.Attribute("Master") != null;
            if (!inheritsArrow &&
                (!TryGetCell(edge, visio, "EndArrow", out endArrow) || endArrow < Epsilon))
            {
                result.Add(
                    "vsdx.edge.arrow.missing",
                    "边缺少结束箭头。",
                    edge: edgeName);
            }
        }

        private static void ValidateConnectorText(
            XNamespace visio,
            IList<XElement> edges,
            string pageName,
            ValidationResult result)
        {
            foreach (XElement edge in edges)
            {
                string text = edge.Element(visio + "Text") == null
                    ? string.Empty
                    : edge.Element(visio + "Text").Value;
                if (string.IsNullOrWhiteSpace(text))
                    continue;

                bool hasPin =
                    edge.Elements(visio + "Cell").Any(cell =>
                        string.Equals((string)cell.Attribute("N"), "TxtPinX", StringComparison.Ordinal)) &&
                    edge.Elements(visio + "Cell").Any(cell =>
                        string.Equals((string)cell.Attribute("N"), "TxtPinY", StringComparison.Ordinal));
                if (!hasPin)
                {
                    result.Add("vsdx.edge.text.anchor",
                        "页面 '" + pageName + "' 的连线文字缺少定位单元格，文字会随连线缩放而漂移。",
                        edge: (string)edge.Attribute("NameU"));
                }
            }
        }
        private static bool SamePoint(Pt left, Pt right)
        {
            return Math.Abs(left.X - right.X) < Epsilon &&
                Math.Abs(left.Y - right.Y) < Epsilon;
        }

        private static void ValidatePageContentTypes(
            XDocument document,
            int pageCount,
            ValidationResult result)
        {
            var parts = new HashSet<string>(
                document.Root.Elements(ContentTypeNamespace + "Override")
                    .Where(element => string.Equals(
                        (string)element.Attribute("ContentType"),
                        "application/vnd.ms-visio.page+xml",
                        StringComparison.Ordinal))
                    .Select(element => (string)element.Attribute("PartName") ?? string.Empty),
                StringComparer.Ordinal);

            for (int index = 0; index < pageCount; index++)
            {
                string expected = "/visio/pages/page" +
                    (index + 1).ToString(CultureInfo.InvariantCulture) + ".xml";
                if (!parts.Contains(expected))
                    result.Add("vsdx.content-type.page", "页面缺少 Content Type: " + expected);
            }
        }

        private static bool TryGetCell(
            XElement parent,
            XNamespace visio,
            string name,
            out double value)
        {
            value = 0;
            XElement cell = parent.Elements(visio + "Cell")
                .FirstOrDefault(element => string.Equals(
                    (string)element.Attribute("N"),
                    name,
                    StringComparison.Ordinal));
            return cell != null && double.TryParse(
                (string)cell.Attribute("V"),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out value);
        }

        private static XDocument LoadXml(
            ZipArchive archive,
            string path,
            ValidationResult result)
        {
            ZipArchiveEntry entry = archive.GetEntry(path);
            if (entry == null)
            {
                result.Add("vsdx.part.missing", "缺少 XML 部件: " + path);
                return null;
            }

            try
            {
                using Stream stream = entry.Open();
                return XDocument.Load(stream);
            }
            catch (Exception ex)
            {
                result.Add("vsdx.xml.invalid", "XML 无效: " + path + ": " + ex.Message);
                return null;
            }
        }
    }
}
