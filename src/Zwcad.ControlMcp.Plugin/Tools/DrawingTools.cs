using System;
using System.Collections.Generic;
using System.Linq;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.DatabaseServices;
using ZwSoft.ZwCAD.Geometry;

namespace Zwcad.ControlMcp.Plugin.Tools;

/// <summary>
/// draw_geometry_batch and edit_geometry_ops. Each call runs inside a single
/// transaction and inside one ZWMCPDISPATCH command invocation, so a single
/// Ctrl+Z reverts the whole batch.
/// </summary>
internal static class DrawingTools
{
    public static Dictionary<string, object?> DrawGeometryBatch(
        Document document,
        JsonArgs args,
        ToolContext context)
    {
        context.RequireWritable();
        var dryRun = args.GetBool("dry_run", false);
        var items = args.GetObjectList("entities");
        if (items.Count == 0)
        {
            throw new ToolException(
                "invalid_arguments",
                "'entities' must be a non-empty array.");
        }

        var db = document.Database;
        var created = new List<Dictionary<string, object?>>();
        using (var transaction = db.TransactionManager.StartTransaction())
        {
            if (dryRun)
            {
                foreach (var item in items)
                {
                    var layer = item.GetString("layer", "0") ?? "0";
                    context.EnsureLayerWritable(layer);
                    var type = (item.GetString("type", string.Empty) ?? string.Empty).ToLowerInvariant();
                    if (type != "line" && type != "polyline" && type != "circle" &&
                        type != "arc" && type != "hatch")
                    {
                        throw new ToolException(
                            "invalid_arguments",
                            $"Unsupported entity type '{type}'.");
                    }

                    created.Add(new Dictionary<string, object?>
                    {
                        ["type"] = type,
                        ["layer"] = layer,
                        ["status"] = "would_create"
                    });
                }
            }
            else
            {
                var modelSpace = (BlockTableRecord)transaction.GetObject(
                    db.CurrentSpaceId,
                    OpenMode.ForWrite);
                foreach (var item in items)
                {
                    var entity = BuildEntity(db, transaction, item, context);
                    modelSpace.AppendEntity(entity);
                    transaction.AddNewlyCreatedDBObject(entity, true);
                    created.Add(new Dictionary<string, object?>
                    {
                        ["handle"] = entity.Handle.ToString(),
                        ["type"] = entity.GetRXClass().DxfName,
                        ["layer"] = entity.Layer
                    });
                }

                transaction.Commit();
            }
        }

        return new Dictionary<string, object?>
        {
            ["kind"] = "operation_result",
            ["operation"] = "draw_geometry_batch",
            ["status"] = "completed",
            ["dry_run"] = dryRun,
            ["count"] = created.Count,
            ["created"] = created
        };
    }

    internal static Entity BuildEntity(
        Database database,
        Transaction transaction,
        JsonArgs item,
        ToolContext context)
    {
        var type = (item.GetString("type", string.Empty) ?? string.Empty).ToLowerInvariant();
        var layer = item.GetString("layer", "0") ?? "0";
        int? colorIndex = item.Has("color_index") ? item.GetInt("color_index", 7) : (int?)null;
        var linetype = item.GetString("linetype");
        int? lineweight = item.Has("lineweight") ? item.GetInt("lineweight") : (int?)null;
        context.EnsureLayer(database, transaction, layer, colorIndex, linetype, lineweight);

        Entity entity;
        switch (type)
        {
            case "line":
            {
                var line = new Line(ToPoint3d(item.RequirePoint("start")), ToPoint3d(item.RequirePoint("end")));
                entity = line;
                break;
            }
            case "polyline":
            {
                var points = item.GetPointList("vertices");
                if (points.Count == 0)
                {
                    points = item.GetPointList("points");
                }

                if (points.Count < 2)
                {
                    throw new ToolException(
                        "invalid_arguments",
                        "A polyline needs at least two vertices.");
                }

                var polyline = new Polyline();
                var bulges = item.GetDoubleList("bulges");
                var widths = item.GetDoubleList("widths");
                var constantWidth = item.GetDouble("constant_width", 0);
                var startWidth = item.GetDouble("start_width", 0);
                var endWidth = item.GetDouble("end_width", 0);
                for (var index = 0; index < points.Count; index++)
                {
                    var point = points[index];
                    var bulge = bulges.Count > index
                        ? bulges[index]
                        : point.Length > 2 ? point[2] : 0;
                    var width = widths.Count > index ? widths[index] : 0;
                    var sw = width > 0 ? width : constantWidth > 0 ? constantWidth : startWidth;
                    var ew = width > 0 ? width : constantWidth > 0 ? constantWidth : endWidth;
                    polyline.AddVertexAt(
                        index,
                        new Point2d(point[0], point[1]),
                        bulge,
                        sw,
                        ew);
                }

                polyline.Closed = item.GetBool("closed", false);
                if (item.Has("elevation"))
                {
                    polyline.Elevation = item.GetDouble("elevation", 0);
                }

                entity = polyline;
                break;
            }
            case "circle":
            {
                entity = new Circle(
                    ToPoint3d(item.RequirePoint("center")),
                    Vector3d.ZAxis,
                    item.GetDouble("radius"));
                break;
            }
            case "arc":
            {
                var center = ToPoint3d(item.RequirePoint("center"));
                var radius = item.GetDouble("radius");
                var startAngle = item.GetDouble("start_angle") * Math.PI / 180.0;
                var endAngle = item.GetDouble("end_angle") * Math.PI / 180.0;
                entity = new Arc(center, radius, startAngle, endAngle);
                break;
            }
            case "hatch":
            {
                var points = item.GetPointList("points");
                if (points.Count < 3)
                {
                    points = item.GetPointList("vertices");
                }

                if (points.Count < 3)
                {
                    throw new ToolException(
                        "invalid_arguments",
                        "A hatch loop needs at least three points.");
                }

                var hatch = new Hatch();
                hatch.SetHatchPattern(
                    HatchPatternType.PreDefined,
                    item.GetString("pattern", "ANSI31") ?? "ANSI31");
                hatch.PatternScale = item.GetDouble("pattern_scale", 1.0);
                hatch.PatternAngle = item.GetDouble("pattern_angle_deg", 0) * Math.PI / 180.0;
                var loopPoints = new Point2dCollection();
                var loopBulges = new DoubleCollection();
                foreach (var point in points)
                {
                    loopPoints.Add(new Point2d(point[0], point[1]));
                    loopBulges.Add(point.Length > 2 ? point[2] : 0);
                }

                hatch.AppendLoop(HatchLoopTypes.External, loopPoints, loopBulges);
                entity = hatch;
                break;
            }
            default:
                throw new ToolException(
                    "invalid_arguments",
                    $"Unsupported entity type '{type}'.");
        }

        entity.Layer = layer;
        if (colorIndex.HasValue)
        {
            entity.ColorIndex = colorIndex.Value;
        }

        if (!string.IsNullOrWhiteSpace(linetype))
        {
            entity.Linetype = linetype!;
        }

        if (lineweight.HasValue)
        {
            entity.LineWeight = (LineWeight)lineweight.Value;
        }

        return entity;
    }

    public static Dictionary<string, object?> EditGeometryOps(
        Document document,
        JsonArgs args,
        ToolContext context)
    {
        context.RequireWritable();
        var dryRun = args.GetBool("dry_run", false);
        var operations = args.GetObjectList("operations");
        if (operations.Count == 0)
        {
            throw new ToolException(
                "invalid_arguments",
                "'operations' must be a non-empty array.");
        }

        var db = document.Database;
        var affected = new List<Dictionary<string, object?>>();
        using (var transaction = db.TransactionManager.StartTransaction())
        {
            foreach (var operation in operations)
            {
                var name = operation.RequireString("op").ToLowerInvariant();
                var handles = operation.GetStringList("handles");
                if (handles.Count == 0)
                {
                    var single = operation.GetString("handle");
                    if (!string.IsNullOrWhiteSpace(single))
                    {
                        handles.Add(single!);
                    }
                }

                if (handles.Count == 0 && name != "fillet")
                {
                    throw new ToolException(
                        "invalid_arguments",
                        $"Operation '{name}' requires 'handles'.");
                }

                switch (name)
                {
                    case "move":
                        ApplyTransform(
                            db, transaction, handles, context, dryRun, affected, name,
                            entity => entity.TransformBy(Matrix3d.Displacement(
                                ToVector3d(operation.RequirePoint("displacement")))));
                        break;
                    case "rotate":
                        ApplyTransform(
                            db, transaction, handles, context, dryRun, affected, name,
                            entity => entity.TransformBy(Matrix3d.Rotation(
                                operation.GetDouble("angle_deg") * Math.PI / 180.0,
                                Vector3d.ZAxis,
                                ToPoint3d(operation.GetPoint("base") ?? new[] { 0.0, 0.0 }))));
                        break;
                    case "scale":
                        ApplyTransform(
                            db, transaction, handles, context, dryRun, affected, name,
                            entity => entity.TransformBy(Matrix3d.Scaling(
                                operation.GetDouble("scale", 1.0),
                                ToPoint3d(operation.GetPoint("base") ?? new[] { 0.0, 0.0 }))));
                        break;
                    case "delete":
                        ApplyTransform(
                            db, transaction, handles, context, dryRun, affected, name,
                            entity => entity.Erase());
                        break;
                    case "offset":
                        ApplyOffset(db, transaction, operation, handles, context, dryRun, affected);
                        break;
                    case "break":
                        ApplyBreak(db, transaction, operation, handles, context, dryRun, affected);
                        break;
                    case "fillet":
                        ApplyFillet(db, transaction, operation, handles, context, dryRun, affected);
                        break;
                    default:
                        throw new ToolException(
                            "invalid_arguments",
                            $"Unsupported edit operation '{name}'.");
                }
            }

            if (!dryRun)
            {
                transaction.Commit();
            }
        }

        return new Dictionary<string, object?>
        {
            ["kind"] = "operation_result",
            ["operation"] = "edit_geometry_ops",
            ["status"] = "completed",
            ["dry_run"] = dryRun,
            ["count"] = affected.Count,
            ["affected"] = affected
        };
    }

    private static void ApplyTransform(
        Database database,
        Transaction transaction,
        List<string> handles,
        ToolContext context,
        bool dryRun,
        List<Dictionary<string, object?>> affected,
        string operation,
        Action<Entity> action)
    {
        foreach (var handle in handles)
        {
            var id = ToolContext.ResolveHandle(database, handle);
            var entity = GetEntity(transaction, id, !dryRun);
            context.EnsureEntityWritable(entity);
            if (!dryRun)
            {
                action(entity);
            }

            affected.Add(Record(operation, entity, dryRun ? "would_apply" : "applied"));
        }
    }

    private static void ApplyOffset(
        Database database,
        Transaction transaction,
        JsonArgs operation,
        List<string> handles,
        ToolContext context,
        bool dryRun,
        List<Dictionary<string, object?>> affected)
    {
        var distance = operation.GetDouble("distance");
        if (Math.Abs(distance) < 1e-9)
        {
            throw new ToolException("invalid_arguments", "'distance' must not be zero.");
        }

        var targetLayer = operation.GetString("target_layer");
        if (!string.IsNullOrWhiteSpace(targetLayer))
        {
            context.EnsureLayerWritable(targetLayer);
        }

        foreach (var handle in handles)
        {
            var id = ToolContext.ResolveHandle(database, handle);
            var entity = GetEntity(transaction, id);
            context.EnsureEntityWritable(entity);
            if (!(entity is Curve curve))
            {
                throw new ToolException(
                    "unsupported_entity",
                    $"Entity {handle} is not a curve and cannot be offset.");
            }

            if (dryRun)
            {
                affected.Add(Record("offset", entity, "would_apply"));
                continue;
            }

            if (!string.IsNullOrWhiteSpace(targetLayer))
            {
                context.EnsureLayer(database, transaction, targetLayer);
            }

            var owner = (BlockTableRecord)transaction.GetObject(entity.OwnerId, OpenMode.ForWrite);
            var offsets = curve.GetOffsetCurves(distance);
            foreach (DBObject item in offsets)
            {
                if (!(item is Entity offsetEntity))
                {
                    continue;
                }

                offsetEntity.Layer = string.IsNullOrWhiteSpace(targetLayer)
                    ? entity.Layer
                    : targetLayer!;
                owner.AppendEntity(offsetEntity);
                transaction.AddNewlyCreatedDBObject(offsetEntity, true);
                affected.Add(Record("offset", offsetEntity, "created"));
            }
        }
    }

    private static void ApplyBreak(
        Database database,
        Transaction transaction,
        JsonArgs operation,
        List<string> handles,
        ToolContext context,
        bool dryRun,
        List<Dictionary<string, object?>> affected)
    {
        var points = operation.GetPointList("points");
        if (points.Count == 0)
        {
            throw new ToolException("invalid_arguments", "'points' is required for break.");
        }

        foreach (var handle in handles)
        {
            var id = ToolContext.ResolveHandle(database, handle);
            var entity = GetEntity(transaction, id, !dryRun);
            context.EnsureEntityWritable(entity);
            if (!(entity is Curve curve))
            {
                throw new ToolException(
                    "unsupported_entity",
                    $"Entity {handle} is not a curve and cannot be broken.");
            }

            if (dryRun)
            {
                affected.Add(Record("break", entity, "would_apply"));
                continue;
            }

            var splitPoints = new Point3dCollection();
            foreach (var point in points)
            {
                splitPoints.Add(ToPoint3d(point));
            }

            var parts = curve.GetSplitCurves(splitPoints);
            if (parts.Count == 0)
            {
                throw new ToolException(
                    "break_failed",
                    $"No split curve was produced for entity {handle}.");
            }

            var owner = (BlockTableRecord)transaction.GetObject(entity.OwnerId, OpenMode.ForWrite);
            var sourceLayer = entity.Layer;
            var createdHandles = new List<string>();
            foreach (DBObject part in parts)
            {
                if (!(part is Entity partEntity))
                {
                    continue;
                }

                partEntity.Layer = sourceLayer;
                owner.AppendEntity(partEntity);
                transaction.AddNewlyCreatedDBObject(partEntity, true);
                createdHandles.Add(partEntity.Handle.ToString());
            }

            entity.Erase();
            affected.Add(new Dictionary<string, object?>
            {
                ["op"] = "break",
                ["handle"] = handle,
                ["status"] = "applied",
                ["created_handles"] = createdHandles
            });
        }
    }

    private static void ApplyFillet(
        Database database,
        Transaction transaction,
        JsonArgs operation,
        List<string> handles,
        ToolContext context,
        bool dryRun,
        List<Dictionary<string, object?>> affected)
    {
        if (handles.Count != 2)
        {
            throw new ToolException(
                "invalid_arguments",
                "fillet requires exactly two line handles.");
        }

        var radius = operation.GetDouble("radius");
        if (radius <= 0)
        {
            throw new ToolException("invalid_arguments", "'radius' must be positive.");
        }

        var first = GetEntity(transaction, ToolContext.ResolveHandle(database, handles[0]), !dryRun) as Line;
        var second = GetEntity(transaction, ToolContext.ResolveHandle(database, handles[1]), !dryRun) as Line;
        if (first == null || second == null)
        {
            throw new ToolException(
                "unsupported_entity",
                "fillet currently supports two Line entities only.");
        }

        context.EnsureEntityWritable(first);
        context.EnsureEntityWritable(second);
        if (dryRun)
        {
            affected.Add(Record("fillet", first, "would_apply"));
            affected.Add(Record("fillet", second, "would_apply"));
            return;
        }

        var p1 = first.StartPoint;
        var p2 = first.EndPoint;
        var q1 = second.StartPoint;
        var q2 = second.EndPoint;
        var d1 = new Vector2d(p2.X - p1.X, p2.Y - p1.Y);
        var d2 = new Vector2d(q2.X - q1.X, q2.Y - q1.Y);
        var denom = d1.X * d2.Y - d1.Y * d2.X;
        if (Math.Abs(denom) < 1e-12)
        {
            throw new ToolException("fillet_failed", "Lines are parallel.");
        }

        var t = ((q1.X - p1.X) * d2.Y - (q1.Y - p1.Y) * d2.X) / denom;
        var ix = p1.X + d1.X * t;
        var iy = p1.Y + d1.Y * t;
        var intersection = new Point3d(ix, iy, p1.Z);
        var firstStartIsFar = p1.DistanceTo(intersection) >= p2.DistanceTo(intersection);
        var far1 = firstStartIsFar ? p1 : p2;
        var near1 = firstStartIsFar ? p2 : p1;
        var secondStartIsFar = q1.DistanceTo(intersection) >= q2.DistanceTo(intersection);
        var far2 = secondStartIsFar ? q1 : q2;
        var near2 = secondStartIsFar ? q2 : q1;
        var u1 = Normalize2d(far1.X - ix, far1.Y - iy);
        var u2 = Normalize2d(far2.X - ix, far2.Y - iy);
        var dot = Math.Max(-1.0, Math.Min(1.0, u1.X * u2.X + u1.Y * u2.Y));
        var theta = Math.Acos(dot);
        if (theta < 1e-6 || Math.Abs(theta - Math.PI) < 1e-6)
        {
            throw new ToolException("fillet_failed", "Lines are collinear.");
        }

        var tangentDistance = radius / Math.Tan(theta / 2.0);
        // Tangent points must fall before the far endpoint (measured from the
        // intersection); when the intersection is the corner endpoint itself,
        // the near-endpoint distance is zero and is NOT the limiting length.
        if (tangentDistance > far1.DistanceTo(intersection) ||
            tangentDistance > far2.DistanceTo(intersection))
        {
            throw new ToolException(
                "fillet_failed",
                "Fillet radius is too large for the given lines.");
        }

        var tangent1 = new Point3d(ix + u1.X * tangentDistance, iy + u1.Y * tangentDistance, p1.Z);
        var tangent2 = new Point3d(ix + u2.X * tangentDistance, iy + u2.Y * tangentDistance, p1.Z);
        var bisector = Normalize2d(u1.X + u2.X, u1.Y + u2.Y);
        var centerDistance = radius / Math.Sin(theta / 2.0);
        var center = new Point3d(
            ix + bisector.X * centerDistance,
            iy + bisector.Y * centerDistance,
            p1.Z);
        var angle1 = Math.Atan2(tangent1.Y - center.Y, tangent1.X - center.X);
        var angle2 = Math.Atan2(tangent2.Y - center.Y, tangent2.X - center.X);
        var cross = u1.X * u2.Y - u1.Y * u2.X;
        var arc = cross >= 0
            ? new Arc(center, radius, angle1, angle2)
            : new Arc(center, radius, angle2, angle1);
        arc.Layer = first.Layer;
        var owner = (BlockTableRecord)transaction.GetObject(first.OwnerId, OpenMode.ForWrite);
        owner.AppendEntity(arc);
        transaction.AddNewlyCreatedDBObject(arc, true);

        SetLineEndpoint(first, near1, tangent1);
        SetLineEndpoint(second, near2, tangent2);
        affected.Add(Record("fillet", first, "applied"));
        affected.Add(Record("fillet", second, "applied"));
        affected.Add(new Dictionary<string, object?>
        {
            ["op"] = "fillet",
            ["handle"] = arc.Handle.ToString(),
            ["status"] = "created"
        });
    }

    private static void SetLineEndpoint(Line line, Point3d oldPoint, Point3d newPoint)
    {
        if (line.StartPoint.DistanceTo(oldPoint) <= line.EndPoint.DistanceTo(oldPoint))
        {
            line.StartPoint = newPoint;
        }
        else
        {
            line.EndPoint = newPoint;
        }
    }

    private static Vector2d Normalize2d(double x, double y)
    {
        var length = Math.Sqrt(x * x + y * y);
        return length < 1e-12 ? new Vector2d(1, 0) : new Vector2d(x / length, y / length);
    }

    private static Entity GetEntity(Transaction transaction, ObjectId id, bool forWrite = false)
    {
        var entity = transaction.GetObject(
            id,
            forWrite ? OpenMode.ForWrite : OpenMode.ForRead,
            false) as Entity;
        if (entity == null)
        {
            throw new ToolException("unsupported_entity", "Object is not an entity.");
        }

        return entity;
    }

    private static Dictionary<string, object?> Record(
        string operation,
        Entity entity,
        string status) =>
        new Dictionary<string, object?>
        {
            ["op"] = operation,
            ["handle"] = entity.Handle.ToString(),
            ["type"] = entity.GetRXClass().DxfName,
            ["layer"] = entity.Layer,
            ["status"] = status
        };

    internal static Point3d ToPoint3d(double[] point) =>
        new Point3d(
            point[0],
            point.Length > 1 ? point[1] : 0,
            point.Length > 2 ? point[2] : 0);

    internal static Vector3d ToVector3d(double[] point) =>
        new Vector3d(
            point[0],
            point.Length > 1 ? point[1] : 0,
            point.Length > 2 ? point[2] : 0);
}