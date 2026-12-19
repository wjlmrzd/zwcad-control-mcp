using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.DatabaseServices;
using ZwSoft.ZwCAD.Geometry;

namespace Zwcad.ControlMcp.Plugin.Tools;

/// <summary>
/// scan_sheets: millisecond-level sheet index over model space and every
/// layout. Detects title-block attribute blocks and closed rectangles that
/// match standard A0-A4 (or extended) sheet proportions.
/// </summary>
internal static class SheetScanner
{
    private static readonly StandardSheet[] StandardSheets =
    {
        new StandardSheet("A0", 1189, 841),
        new StandardSheet("A1", 841, 594),
        new StandardSheet("A2", 594, 420),
        new StandardSheet("A3", 420, 297),
        new StandardSheet("A4", 297, 210)
    };

    private static readonly double[] ExtendedFactors = { 1.0, 1.25, 1.5, 2.0, 2.5, 3.0, 4.0 };

    private static readonly Regex TitleKeywords = new Regex(
        "图框|标题|图名|图号|比例|图签|设计|校对|审核|项目|TITLE|SHEET|DWG|SCALE|DATE",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex TitleTag = new Regex(
        "图名|名称|TITLE|NAME",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex NumberTag = new Regex(
        "图号|编号|DWG|NUMBER|NO\\b|SHEET",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ScaleTag = new Regex(
        "比例|SCALE",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static Dictionary<string, object?> Scan(
        Document document,
        Transaction transaction,
        JsonArgs args)
    {
        var frameLayers = new HashSet<string>(
            args.GetStringList("frame_layers"),
            StringComparer.OrdinalIgnoreCase);
        var patterns = args.GetStringList("title_block_patterns");
        var db = document.Database;
        var sheets = new List<SheetCandidate>();
        var spacesScanned = new List<string>();
        var areaCounter = 0;

        var blockTable = (BlockTable)transaction.GetObject(db.BlockTableId, OpenMode.ForRead);
        foreach (ObjectId recordId in blockTable)
        {
            var record = transaction.GetObject(recordId, OpenMode.ForRead) as BlockTableRecord;
            if (record == null || record.IsFromExternalReference)
            {
                continue;
            }

            string? spaceName = null;
            if (string.Equals(record.Name, "*Model_Space", StringComparison.OrdinalIgnoreCase))
            {
                spaceName = "Model";
            }
            else if (!string.IsNullOrWhiteSpace(record.Name) &&
                     record.Name.StartsWith("*Paper_Space", StringComparison.OrdinalIgnoreCase))
            {
                spaceName = ResolveLayoutName(transaction, record) ?? record.Name;
            }

            if (spaceName == null)
            {
                continue;
            }

            spacesScanned.Add(spaceName);
            var spaceOrder = spacesScanned.Count - 1;
            foreach (ObjectId entityId in record)
            {
                Entity? entity;
                try
                {
                    entity = transaction.GetObject(entityId, OpenMode.ForRead, false) as Entity;
                }
                catch
                {
                    continue;
                }

                if (entity == null)
                {
                    continue;
                }

                if (entity is BlockReference block)
                {
                    var candidate = TryBuildBlockSheet(
                        block,
                        transaction,
                        spaceName,
                        spaceOrder,
                        frameLayers,
                        patterns,
                        ref areaCounter);
                    if (candidate != null)
                    {
                        sheets.Add(candidate);
                    }
                }
                else if (entity is Polyline polyline && IsAxisAlignedRectangle(polyline))
                {
                    var candidate = TryBuildRectangleSheet(
                        polyline,
                        spaceName,
                        spaceOrder,
                        frameLayers,
                        ref areaCounter);
                    if (candidate != null)
                    {
                        sheets.Add(candidate);
                    }
                }
            }
        }

        var ordered = sheets
            .OrderBy(item => item.Order.SpaceOrder)
            .ThenByDescending(item => item.Order.MaxY)
            .ThenBy(item => item.Order.MinX)
            .ToList();
        for (var index = 0; index < ordered.Count; index++)
        {
            ordered[index].Data["sheet_id"] =
                $"sheet_{index + 1:000}";
        }

        return new Dictionary<string, object?>
        {
            ["kind"] = "sheet_index",
            ["count"] = ordered.Count,
            ["sheets"] = ordered.Select(item => item.Data).ToList(),
            ["spaces_scanned"] = spacesScanned,
            ["frame_layers"] = frameLayers.ToList(),
            ["title_block_patterns"] = patterns
        };
    }

    private static string? ResolveLayoutName(Transaction transaction, BlockTableRecord record)
    {
        try
        {
            var layoutId = record.LayoutId;
            if (layoutId.IsNull || layoutId.IsErased)
            {
                return null;
            }

            var layout = transaction.GetObject(layoutId, OpenMode.ForRead, false) as Layout;
            return layout?.LayoutName;
        }
        catch
        {
            return null;
        }
    }

    private static SheetCandidate? TryBuildBlockSheet(
        BlockReference block,
        Transaction transaction,
        string spaceName,
        int spaceOrder,
        HashSet<string> frameLayers,
        List<string> patterns,
        ref int counter)
    {
        var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (ObjectId attributeId in block.AttributeCollection)
            {
                if (attributeId.IsNull || attributeId.IsErased)
                {
                    continue;
                }

                var attribute = transaction.GetObject(
                    attributeId,
                    OpenMode.ForRead,
                    false) as AttributeReference;
                if (attribute == null)
                {
                    continue;
                }

                attributes[attribute.Tag ?? string.Empty] = attribute.TextString ?? string.Empty;
            }
        }
        catch
        {
            // Blocks without readable attributes still can match by name/layer.
        }

        var blockName = GetEffectiveBlockName(block, transaction);
        var layerMatched = frameLayers.Count > 0 && frameLayers.Contains(block.Layer);
        var patternMatched = patterns.Any(pattern =>
            ContainsIgnoreCase(blockName, pattern) ||
            ContainsIgnoreCase(block.Name, pattern));
        var heuristicMatched = patterns.Count == 0 && (
            TitleKeywords.IsMatch(blockName) ||
            attributes.Any(item =>
                TitleKeywords.IsMatch(item.Key) ||
                TitleKeywords.IsMatch(item.Value)));

        string? matchedBy = null;
        if (frameLayers.Count > 0 || patterns.Count > 0)
        {
            if (layerMatched && patternMatched)
            {
                matchedBy = "frame_layer+title_block_pattern";
            }
            else if (frameLayers.Count > 0 && frameLayers.Contains(block.Layer))
            {
                matchedBy = "frame_layer";
            }
            else if (patterns.Count > 0 && patternMatched)
            {
                matchedBy = "title_block_pattern";
            }
        }
        else if (heuristicMatched)
        {
            matchedBy = "heuristic";
        }

        if (matchedBy == null)
        {
            return null;
        }

        if (!EntitySerializer.TryGetExtents(block, out var extents))
        {
            return null;
        }

        counter++;
        var data = new Dictionary<string, object?>
        {
            ["source"] = "block",
            ["handle"] = block.Handle.ToString(),
            ["block_name"] = blockName,
            ["layer"] = block.Layer,
            ["space"] = spaceName,
            ["matched_by"] = matchedBy,
            ["extents"] = ExtentsDictionary(extents),
            ["title"] = ExtractValue(attributes, TitleTag),
            ["sheet_number"] = ExtractValue(attributes, NumberTag),
            ["scale"] = ExtractValue(attributes, ScaleTag),
            ["attributes"] = attributes
        };
        return new SheetCandidate
        {
            Data = data,
            Order = new SheetOrder(spaceOrder, extents.MaxPoint.Y, extents.MinPoint.X)
        };
    }

    private static SheetCandidate? TryBuildRectangleSheet(
        Polyline polyline,
        string spaceName,
        int spaceOrder,
        HashSet<string> frameLayers,
        ref int counter)
    {
        if (frameLayers.Count > 0 && !frameLayers.Contains(polyline.Layer))
        {
            return null;
        }

        if (!EntitySerializer.TryGetExtents(polyline, out var extents))
        {
            return null;
        }

        var width = extents.MaxPoint.X - extents.MinPoint.X;
        var height = extents.MaxPoint.Y - extents.MinPoint.Y;
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        var standard = RecognizeStandardSheet(width, height);
        if (standard == null)
        {
            return null;
        }

        counter++;
        var data = new Dictionary<string, object?>
        {
            ["source"] = "polyline_rectangle",
            ["handle"] = polyline.Handle.ToString(),
            ["layer"] = polyline.Layer,
            ["space"] = spaceName,
            ["matched_by"] = "sheet_proportion",
            ["sheet_standard"] = standard,
            ["width"] = EntitySerializer.Number(width),
            ["height"] = EntitySerializer.Number(height),
            ["extents"] = ExtentsDictionary(extents)
        };
        return new SheetCandidate
        {
            Data = data,
            Order = new SheetOrder(spaceOrder, extents.MaxPoint.Y, extents.MinPoint.X)
        };
    }

    private static string? RecognizeStandardSheet(double width, double height)
    {
        var longSide = Math.Max(width, height);
        var shortSide = Math.Min(width, height);
        if (shortSide <= 0)
        {
            return null;
        }

        // First try exact physical sizes (mm) and the common meter scaling.
        foreach (var sheet in StandardSheets)
        {
            foreach (var factor in new[] { 1.0, 0.001, 1000.0 })
            {
                var expectedLong = sheet.LongSide * factor;
                var expectedShort = sheet.ShortSide * factor;
                if (Math.Abs(longSide - expectedLong) <= expectedLong * 0.03 &&
                    Math.Abs(shortSide - expectedShort) <= expectedShort * 0.03)
                {
                    return sheet.Name;
                }
            }
        }

        // Fall back to aspect ratio (handles arbitrary drawing units), allowing
        // standard extended sheet lengths.
        var ratio = longSide / shortSide;
        foreach (var sheet in StandardSheets)
        {
            var baseRatio = sheet.LongSide / sheet.ShortSide;
            foreach (var factor in ExtendedFactors)
            {
                var expectedRatio = baseRatio * factor;
                if (Math.Abs(ratio - expectedRatio) <= expectedRatio * 0.03)
                {
                    return factor == 1.0
                        ? sheet.Name
                        : sheet.Name + "+";
                }
            }
        }

        return null;
    }

    private static bool IsAxisAlignedRectangle(Polyline polyline)
    {
        if (!polyline.Closed || polyline.NumberOfVertices < 4)
        {
            return false;
        }

        // Allow a repeated closing vertex.
        var distinct = new List<Point2d>();
        for (var index = 0; index < polyline.NumberOfVertices; index++)
        {
            var point = polyline.GetPoint2dAt(index);
            if (distinct.Count == 0 ||
                distinct[distinct.Count - 1].GetDistanceTo(point) > 1e-9)
            {
                distinct.Add(point);
            }
        }

        if (distinct.Count > 1 &&
            distinct[0].GetDistanceTo(distinct[distinct.Count - 1]) <= 1e-9)
        {
            distinct.RemoveAt(distinct.Count - 1);
        }

        if (distinct.Count != 4)
        {
            return false;
        }

        var xs = distinct.Select(item => Math.Round(item.X, 6)).Distinct().ToList();
        var ys = distinct.Select(item => Math.Round(item.Y, 6)).Distinct().ToList();
        return xs.Count == 2 && ys.Count == 2;
    }

    private static string GetEffectiveBlockName(BlockReference block, Transaction transaction)
    {
        try
        {
            var recordId = block.DynamicBlockTableRecord;
            if (!recordId.IsNull)
            {
                var record = transaction.GetObject(recordId, OpenMode.ForRead, false)
                    as BlockTableRecord;
                if (record != null && !string.IsNullOrWhiteSpace(record.Name))
                {
                    return record.Name;
                }
            }
        }
        catch
        {
            // Fall back to Name.
        }

        return block.Name ?? string.Empty;
    }

    private static string ExtractValue(Dictionary<string, string> attributes, Regex matcher)
    {
        foreach (var pair in attributes)
        {
            if (matcher.IsMatch(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
            {
                return pair.Value.Trim();
            }
        }

        return string.Empty;
    }

    private static bool ContainsIgnoreCase(string? text, string value) =>
        !string.IsNullOrWhiteSpace(text) &&
        text!.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;

    private static Dictionary<string, object?> ExtentsDictionary(Extents3d extents) =>
        new Dictionary<string, object?>
        {
            ["min_x"] = extents.MinPoint.X,
            ["min_y"] = extents.MinPoint.Y,
            ["min_z"] = extents.MinPoint.Z,
            ["max_x"] = extents.MaxPoint.X,
            ["max_y"] = extents.MaxPoint.Y,
            ["max_z"] = extents.MaxPoint.Z
        };

    private sealed class SheetCandidate
    {
        public Dictionary<string, object?> Data { get; set; } = new();
        public SheetOrder Order { get; set; }
    }

    private struct SheetOrder
    {
        public SheetOrder(int spaceOrder, double maxY, double minX)
        {
            SpaceOrder = spaceOrder;
            MaxY = maxY;
            MinX = minX;
        }

        public int SpaceOrder { get; }
        public double MaxY { get; }
        public double MinX { get; }
    }

    private sealed class StandardSheet
    {
        public StandardSheet(string name, double longSide, double shortSide)
        {
            Name = name;
            LongSide = longSide;
            ShortSide = shortSide;
        }

        public string Name { get; }
        public double LongSide { get; }
        public double ShortSide { get; }
    }
}