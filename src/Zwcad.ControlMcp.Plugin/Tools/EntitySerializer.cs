using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ZwSoft.ZwCAD.DatabaseServices;
using ZwSoft.ZwCAD.Geometry;
using CadApplication = ZwSoft.ZwCAD.ApplicationServices.Application;

namespace Zwcad.ControlMcp.Plugin.Tools;

/// <summary>
/// Shared, read-only entity serializer used by both select_entities and
/// query_region. Runs entirely inside the caller's read transaction.
/// </summary>
internal static class EntitySerializer
{
    public static EntitySnapshot Create(
        Entity entity,
        Database database,
        Transaction transaction,
        bool includeGeometry,
        bool includeProperties,
        bool includeProxyGeometry = false)
    {
        var snapshot = new EntitySnapshot
        {
            Handle = entity.Handle.ToString(),
            Type = entity.GetRXClass().DxfName,
            Layer = entity.Layer,
            ColorIndex = entity.ColorIndex,
            Linetype = entity.Linetype,
            Visible = entity.Visible
        };

        if (TryGetExtents(entity, out var extents))
        {
            snapshot.BoundsWcs = ToBounds(extents);
        }

        if (includeProperties)
        {
            snapshot.Properties["lineweight"] = entity.LineWeight.ToString();
            snapshot.Properties["linetype_scale"] = Number(entity.LinetypeScale);
        }

        if (!includeGeometry)
        {
            return snapshot;
        }

        if (entity is ProxyEntity proxy)
        {
            snapshot.Properties["proxy"] = "true";
            snapshot.Properties["original_class_name"] =
                proxy.OriginalClassName ?? string.Empty;
            snapshot.Properties["application_description"] =
                proxy.ApplicationDescription ?? string.Empty;
            var proxyGraphicsSaved = IsProxyGraphicsSaved();
            if (!includeProxyGeometry)
            {
                snapshot.Properties["opaque_proxy"] =
                    (!proxyGraphicsSaved).ToString().ToLowerInvariant();
                return snapshot;
            }

            if (TryExplodeProxy(snapshot, entity))
            {
                return snapshot;
            }

            snapshot.Properties["opaque_proxy"] = "true";
            return snapshot;
        }

        switch (entity)
        {
            case Line line:
                snapshot.Vertices.Add(Point(line.StartPoint));
                snapshot.Vertices.Add(Point(line.EndPoint));
                snapshot.Properties["length"] = Number(line.Length);
                break;
            case Circle circle:
                snapshot.Properties["center"] = PointText(circle.Center);
                snapshot.Properties["radius"] = Number(circle.Radius);
                snapshot.Properties["normal"] = VectorText(circle.Normal);
                break;
            case Arc arc:
                snapshot.Properties["center"] = PointText(arc.Center);
                snapshot.Properties["radius"] = Number(arc.Radius);
                snapshot.Properties["start_angle"] = Number(arc.StartAngle);
                snapshot.Properties["end_angle"] = Number(arc.EndAngle);
                snapshot.Properties["length"] = Number(arc.Length);
                break;
            case Polyline polyline:
            {
                snapshot.Properties["closed"] = polyline.Closed.ToString();
                snapshot.Properties["length"] = Number(polyline.Length);
                snapshot.Properties["constant_width"] = Number(polyline.ConstantWidth);
                TryAddArea(snapshot, polyline);
                var bulges = new List<double>();
                var startWidths = new List<double>();
                var endWidths = new List<double>();
                for (var index = 0; index < polyline.NumberOfVertices; index++)
                {
                    snapshot.Vertices.Add(Point(polyline.GetPoint3dAt(index)));
                    bulges.Add(polyline.GetBulgeAt(index));
                    startWidths.Add(polyline.GetStartWidthAt(index));
                    endWidths.Add(polyline.GetEndWidthAt(index));
                }

                snapshot.Properties["bulges"] = RuntimeJsonWriter.Serialize(bulges);
                snapshot.Properties["start_widths"] = RuntimeJsonWriter.Serialize(startWidths);
                snapshot.Properties["end_widths"] = RuntimeJsonWriter.Serialize(endWidths);
                break;
            }
            case Dimension dimension:
                snapshot.Properties["measurement"] = Number(dimension.Measurement);
                snapshot.Properties["override_text"] = dimension.DimensionText ?? string.Empty;
                snapshot.Properties["dim_style"] = dimension.DimensionStyleName ?? string.Empty;
                try
                {
                    snapshot.Properties["text_position"] =
                        PointText(dimension.TextPosition);
                }
                catch
                {
                    // Some dimension subclasses use the default text position.
                }

                break;
            case MLeader mleader:
            {
                try
                {
                    var mtext = mleader.MText;
                    if (mtext != null)
                    {
                        snapshot.Properties["plain_text"] = mtext.Text ?? string.Empty;
                        snapshot.Properties["raw_contents"] = mtext.Contents ?? string.Empty;
                        snapshot.Properties["text_style"] = mtext.TextStyleName ?? string.Empty;
                        snapshot.Properties["text_height"] = Number(mtext.TextHeight);
                    }
                }
                catch
                {
                    // MLeader content may be a block or tolerance instead of text.
                }

                var leaders = new List<Dictionary<string, object?>>();
                try
                {
                    var leaderIndexes = mleader.GetLeaderIndexes();
                    if (leaderIndexes != null)
                    {
                        foreach (var leaderIndexValue in leaderIndexes)
                        {
                            var leaderIndex = Convert.ToInt32(
                                leaderIndexValue,
                                CultureInfo.InvariantCulture);
                            var lineIndexes = mleader.GetLeaderLineIndexes(leaderIndex);
                            if (lineIndexes == null)
                            {
                                continue;
                            }

                            foreach (var lineIndexValue in lineIndexes)
                            {
                                var lineIndex = Convert.ToInt32(
                                    lineIndexValue,
                                    CultureInfo.InvariantCulture);
                                var first = mleader.GetFirstVertex(lineIndex);
                                var last = mleader.GetLastVertex(lineIndex);
                                leaders.Add(new Dictionary<string, object?>
                                {
                                    ["leader_index"] = leaderIndex,
                                    ["line_index"] = lineIndex,
                                    ["start"] = Point(first),
                                    ["end"] = Point(last)
                                });
                            }
                        }
                    }
                }
                catch
                {
                    // Leader geometry is best-effort.
                }

                if (leaders.Count > 0)
                {
                    snapshot.Properties["leaders"] = RuntimeJsonWriter.Serialize(leaders);
                }

                break;
            }
            case Table table:
            {
                var rows = new List<List<string>>();
                try
                {
                    var rowCount = table.Rows.Count;
                    var columnCount = table.Columns.Count;
                    for (var row = 0; row < rowCount; row++)
                    {
                        var cells = new List<string>();
                        for (var column = 0; column < columnCount; column++)
                        {
                            string value;
                            try
                            {
                                value = table.TextString(row, column) ?? string.Empty;
                            }
                            catch
                            {
                                value = string.Empty;
                            }

                            cells.Add(value);
                        }

                        rows.Add(cells);
                    }
                }
                catch
                {
                    // Table access may fail on partially initialized tables.
                }

                snapshot.Properties["table_cells"] = RuntimeJsonWriter.Serialize(rows);
                try
                {
                    snapshot.Properties["table_style"] = table.TableStyleName ?? string.Empty;
                }
                catch
                {
                    // Ignore unavailable table style names.
                }

                break;
            }
            case DBText text:
                snapshot.Properties["text"] = text.TextString;
                snapshot.Properties["position"] = PointText(text.Position);
                snapshot.Properties["height"] = Number(text.Height);
                snapshot.Properties["rotation"] = Number(text.Rotation);
                snapshot.Properties["text_style"] = text.TextStyleName ?? string.Empty;
                break;
            case MText mtext:
                snapshot.Properties["plain_text"] = mtext.Text ?? string.Empty;
                snapshot.Properties["raw_contents"] = mtext.Contents ?? string.Empty;
                snapshot.Properties["text"] = mtext.Text ?? string.Empty;
                snapshot.Properties["location"] = PointText(mtext.Location);
                snapshot.Properties["text_height"] = Number(mtext.TextHeight);
                snapshot.Properties["rotation"] = Number(mtext.Rotation);
                snapshot.Properties["text_style"] = mtext.TextStyleName ?? string.Empty;
                AddTextStyleFont(snapshot, mtext.TextStyleName, database, transaction);
                break;
            case BlockReference block:
            {
                var blockName = block.Name;
                var isDynamic = false;
                try
                {
                    isDynamic = block.IsDynamicBlock;
                    var dynamicRecordId = block.DynamicBlockTableRecord;
                    if (!dynamicRecordId.IsNull)
                    {
                        var dynamicRecord = transaction.GetObject(
                            dynamicRecordId,
                            OpenMode.ForRead,
                            false) as BlockTableRecord;
                        if (dynamicRecord != null &&
                            !string.IsNullOrWhiteSpace(dynamicRecord.Name))
                        {
                            blockName = dynamicRecord.Name;
                        }
                    }
                }
                catch
                {
                    // Non-dynamic or unresolved blocks fall back to Name.
                }

                snapshot.Properties["block_name"] = blockName;
                snapshot.Properties["effective_block_name"] = block.Name;
                snapshot.Properties["is_dynamic"] = isDynamic.ToString();
                snapshot.Properties["position"] = PointText(block.Position);
                snapshot.Properties["rotation"] = Number(block.Rotation);
                snapshot.Properties["scale"] = block.ScaleFactors.ToString();

                var attributes = new List<Dictionary<string, object?>>();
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

                        attributes.Add(new Dictionary<string, object?>
                        {
                            ["tag"] = attribute.Tag,
                            ["text"] = attribute.TextString,
                            ["position"] = Point(attribute.Position),
                            ["height"] = attribute.Height,
                            ["rotation"] = attribute.Rotation
                        });
                    }
                }
                catch
                {
                    // Attribute enumeration is best-effort.
                }

                if (attributes.Count > 0)
                {
                    snapshot.Properties["attributes"] =
                        RuntimeJsonWriter.Serialize(attributes);
                }

                if (isDynamic)
                {
                    var dynamicProperties = new List<Dictionary<string, object?>>();
                    try
                    {
                        foreach (DynamicBlockReferenceProperty property in
                                 block.DynamicBlockReferencePropertyCollection)
                        {
                            dynamicProperties.Add(new Dictionary<string, object?>
                            {
                                ["name"] = property.PropertyName,
                                ["value"] = property.Value,
                                ["read_only"] = property.ReadOnly,
                                ["visible"] = property.VisibleInCurrentVisibilityState
                            });
                        }
                    }
                    catch
                    {
                        // Dynamic property enumeration is best-effort.
                    }

                    if (dynamicProperties.Count > 0)
                    {
                        snapshot.Properties["dynamic_properties"] =
                            RuntimeJsonWriter.Serialize(dynamicProperties);
                    }
                }

                AppendNestedBlockSummary(snapshot, block, transaction);
                break;
            }
        }

        return snapshot;
    }

    private static void AppendNestedBlockSummary(
        EntitySnapshot snapshot,
        BlockReference block,
        Transaction transaction)
    {
        try
        {
            var record = transaction.GetObject(
                block.BlockTableRecord,
                OpenMode.ForRead,
                false) as BlockTableRecord;
            if (record == null)
            {
                return;
            }

            snapshot.Properties["is_xref"] =
                record.IsFromExternalReference.ToString().ToLowerInvariant();
            var nested = new List<Dictionary<string, object?>>();
            var remaining = 100;
            CollectNestedEntities(
                record,
                block.BlockTransform,
                transaction,
                nested,
                ref remaining,
                0);
            if (nested.Count > 0)
            {
                snapshot.Properties["nested_entities"] =
                    RuntimeJsonWriter.Serialize(nested);
            }
        }
        catch
        {
            // Nested block walking is best-effort.
        }
    }

    private static void CollectNestedEntities(
        BlockTableRecord record,
        Matrix3d transform,
        Transaction transaction,
        List<Dictionary<string, object?>> output,
        ref int remaining,
        int depth)
    {
        if (depth > 2 || remaining <= 0)
        {
            return;
        }

        foreach (ObjectId id in record)
        {
            if (remaining <= 0)
            {
                break;
            }

            Entity? entity = null;
            try
            {
                entity = transaction.GetObject(id, OpenMode.ForRead, false) as Entity;
            }
            catch
            {
                continue;
            }

            if (entity == null)
            {
                continue;
            }

            if (entity is BlockReference nested && depth < 2)
            {
                try
                {
                    var nestedRecord = transaction.GetObject(
                        nested.BlockTableRecord,
                        OpenMode.ForRead,
                        false) as BlockTableRecord;
                    if (nestedRecord != null)
                    {
                        CollectNestedEntities(
                            nestedRecord,
                            nested.BlockTransform * transform,
                            transaction,
                            output,
                            ref remaining,
                            depth + 1);
                    }
                }
                catch
                {
                    // Skip unresolved nested references.
                }

                continue;
            }

            if (!TryGetExtents(entity, out var extents))
            {
                continue;
            }

            var bounds = TransformExtents(extents, transform);
            output.Add(new Dictionary<string, object?>
            {
                ["type"] = entity.GetRXClass().DxfName,
                ["layer"] = entity.Layer,
                ["handle"] = entity.Handle.ToString(),
                ["bounds_wcs"] = new Dictionary<string, object?>
                {
                    ["min"] = Point(bounds.MinPoint),
                    ["max"] = Point(bounds.MaxPoint)
                }
            });
            remaining--;
        }
    }

    private static Extents3d TransformExtents(Extents3d extents, Matrix3d transform)
    {
        var min = extents.MinPoint;
        var max = extents.MaxPoint;
        var corners = new[]
        {
            new Point3d(min.X, min.Y, min.Z),
            new Point3d(min.X, max.Y, min.Z),
            new Point3d(max.X, min.Y, min.Z),
            new Point3d(max.X, max.Y, max.Z)
        };
        var result = new Extents3d();
        for (var index = 0; index < corners.Length; index++)
        {
            var point = corners[index].TransformBy(transform);
            if (index == 0)
            {
                result = new Extents3d(point, point);
            }
            else
            {
                result.AddPoint(point);
            }
        }

        return result;
    }

    private static bool TryExplodeProxy(EntitySnapshot snapshot, Entity entity)
    {
        var collection = new DBObjectCollection();
        try
        {
            entity.Explode(collection);
            var items = new List<Dictionary<string, object?>>();
            foreach (DBObject item in collection)
            {
                if (items.Count >= 500)
                {
                    break;
                }

                if (item is Entity exploded)
                {
                    items.Add(DescribeExplodedEntity(exploded));
                }
            }

            if (items.Count == 0)
            {
                return false;
            }

            snapshot.Properties["exploded_geometry"] = RuntimeJsonWriter.Serialize(items);
            snapshot.Properties["exploded_count"] = items.Count.ToString(CultureInfo.InvariantCulture);
            snapshot.Properties["opaque_proxy"] = "false";
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            foreach (DBObject item in collection)
            {
                try
                {
                    item.Dispose();
                }
                catch
                {
                    // Best-effort cleanup of temporary exploded objects.
                }
            }
        }
    }

    private static Dictionary<string, object?> DescribeExplodedEntity(Entity entity)
    {
        var description = new Dictionary<string, object?>
        {
            ["type"] = entity.GetRXClass().DxfName,
            ["layer"] = entity.Layer
        };
        if (TryGetExtents(entity, out var extents))
        {
            description["bounds_wcs"] = new Dictionary<string, object?>
            {
                ["min"] = Point(extents.MinPoint),
                ["max"] = Point(extents.MaxPoint)
            };
        }

        switch (entity)
        {
            case Line line:
                description["start"] = Point(line.StartPoint);
                description["end"] = Point(line.EndPoint);
                break;
            case Arc arc:
                description["center"] = Point(arc.Center);
                description["radius"] = arc.Radius;
                description["start_angle"] = arc.StartAngle;
                description["end_angle"] = arc.EndAngle;
                break;
            case Circle circle:
                description["center"] = Point(circle.Center);
                description["radius"] = circle.Radius;
                break;
            case Polyline polyline:
            {
                var vertices = new List<double[]>();
                for (var index = 0; index < polyline.NumberOfVertices; index++)
                {
                    vertices.Add(Point(polyline.GetPoint3dAt(index)));
                }

                description["vertices"] = vertices;
                description["closed"] = polyline.Closed;
                break;
            }
            case DBText text:
                description["text"] = text.TextString;
                break;
            case MText mtext:
                description["text"] = mtext.Text ?? mtext.Contents;
                break;
        }

        return description;
    }

    private static bool IsProxyGraphicsSaved()
    {
        try
        {
            var value = Convert.ToString(
                CadApplication.GetSystemVariable("PROXYGRAPHICS"),
                CultureInfo.InvariantCulture);
            return value == "1";
        }
        catch
        {
            return true;
        }
    }

    private static void AddTextStyleFont(
        EntitySnapshot snapshot,
        string? styleName,
        Database database,
        Transaction transaction)
    {
        if (string.IsNullOrWhiteSpace(styleName))
        {
            return;
        }

        try
        {
            var styleTable = transaction.GetObject(
                database.TextStyleTableId,
                OpenMode.ForRead) as TextStyleTable;
            if (styleTable == null || !styleTable.Has(styleName!))
            {
                return;
            }

            var record = transaction.GetObject(
                styleTable[styleName!],
                OpenMode.ForRead) as TextStyleTableRecord;
            if (record == null)
            {
                return;
            }

            snapshot.Properties["font_file"] = record.FileName ?? string.Empty;
            snapshot.Properties["big_font_file"] = record.BigFontFileName ?? string.Empty;
        }
        catch
        {
            // Font details are best-effort.
        }
    }

    private static void TryAddArea(EntitySnapshot snapshot, Polyline polyline)
    {
        try
        {
            var area = polyline.Area;
            if (!double.IsNaN(area) && !double.IsInfinity(area))
            {
                snapshot.Properties["area"] = Number(area);
            }
        }
        catch
        {
            // Open polylines and malformed geometry may not expose an area.
        }
    }

    public static bool TryGetExtents(Entity entity, out Extents3d extents)
    {
        try
        {
            extents = entity.GeometricExtents;
            return true;
        }
        catch
        {
            extents = default;
            return false;
        }
    }

    public static BoundsSnapshot ToBounds(Extents3d extents) =>
        new BoundsSnapshot
        {
            Min = Point(extents.MinPoint),
            Max = Point(extents.MaxPoint)
        };

    public static double[] Point(Point3d point) => new[] { point.X, point.Y, point.Z };

    public static string PointText(Point3d point) =>
        string.Join(",", Point(point).Select(Number));

    private static string VectorText(Vector3d vector) =>
        string.Join(",", new[] { vector.X, vector.Y, vector.Z }.Select(Number));

    public static string Number(double value) =>
        value.ToString("G17", CultureInfo.InvariantCulture);
}